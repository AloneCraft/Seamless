using System.Collections.Immutable;
using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.Oracle;

// 照合して書く文(MERGE)を書く。
// 書く行と値を、先に全部求める。その後で、行の番地(ROWID)で突き合わせる1つの MERGE で書く。照合に使う列も書き換えられ、一意の値も入れ替えられる。
// Oracle の MERGE は、足す、直す、消すを切り替えるたびに外部キーを調べる。文の終わりに調べる SQL Server と結果の変わる行は、実行したときに見つけて止める。
internal sealed partial class OracleWriter{
    private const string mergeRow="\"@@row\"",mergeRule="\"@@rule\"",mergeFound="\"@@found\"",mergeTimes="\"@@times\"",mergeTime="\"@@time\"",mergeUpdates="\"@@updates\"",merged="\"@@merged\"";
    // 相手の列を、型の決まった変数に置き換えた文。書いた後で、文の流れを調べるときに使う。
    private readonly Dictionary<NativeProcedureMerge,NativeProcedureMerge> merges=new(ReferenceEqualityComparer.Instance);

    private Action Merge(NativeProcedureMerge merge){
        var (schema,table)=(merge.Schema,merge.Table);
        var name=schema.Length==0?table:schema+"."+table;
        if(this.Triggered.Contains((schema,table))){throw new NotSupportedException("トリガーのある表への MERGE は、トリガーの動く順が違うため、Oracle の形で書けません。 "+name);}
        if(merge.Source.RecursiveCte is not null){throw new NotSupportedException("自分自身を使う WITH を相手にする MERGE は、まだ Oracle の形で書けません。 "+name);}
        var target=this.Table(schema,table);
        var known=source.Catalog?.Schemas.FirstOrDefault(item=>item.Name==schema)?.Tables.FirstOrDefault(item=>item.Name==table);
        var number=known?.Columns.FirstOrDefault(static column=>column.IsIdentity)?.Name??this.numbered.GetValueOrDefault(table)?.Column;
        NativeMergeRule[] adding=[..merge.Rules.Where(static rule=>!rule.Row)];
        var added=adding.FirstOrDefault()?.Columns??[];
        if(adding.Length!=0){
            if(added.IsEmpty){throw new NotSupportedException("列を書かずに行を足す MERGE は、まだ Oracle の形で書けません。 "+name);}
            if(adding.Any(rule=>!rule.Columns.SequenceEqual(added))){throw new NotSupportedException("行を足す決まりごとに、書く列が違う MERGE は、Oracle の形で書けません。 "+name);}
            if(this.numbered.ContainsKey(table)){throw new NotSupportedException("番号の列がある一時表か表変数へ行を足す MERGE は、まだ Oracle の形で書けません。 "+name);}
            if(number is not null&&added.Contains(number)){throw new NotSupportedException("番号の列へ値を書く MERGE は、Oracle の形で書けません。 "+name);}
            if(number is not null&&adding.Length!=merge.Rules.Length){throw new NotSupportedException("番号の列がある表へ、行を足し、ほかの行を直すか消す MERGE は、Oracle の形で書けません。Oracle では、直した行の分も番号が進みます。 "+name);}
            this.RefuseLostColumns(target,known,added);
        }

        // 相手の列は、書く表の列と名前が重ならないようにする。
        var types=this.types.Query(merge.Source);
        var states=this.states.Query(merge.Source);
        var select=this.Query(merge.Source,out var names);
        var prefix=FormattableString.Invariant($"@@item{this.merges.Count+1}.");
        var items=new List<string>{"1 AS "+mergeFound};
        for(var index=0;index<names.Length;index++){
            var type=types.GetValueOrDefault(names[index])??throw new NotSupportedException("MERGE の相手の列の型が決まりません。 "+names[index]);
            var empty=SqlTypeRules.IsNull(type);
            var column=this.Quote(FormattableString.Invariant($"@@s{index+1}"));
            items.Add((empty?"CAST(NULL AS NUMBER(10))":"a."+this.Quote(names[index]))+" AS "+column);
            this.types.Variables[prefix+names[index]]=empty?SqlTypeRules.Int:type;
            this.states.Parameters[prefix+names[index]]=states[names[index]];
            this.parameters[prefix+names[index]]="s."+column;
        }
        var read=merge with{On=Read(merge.On),Rules=[..merge.Rules.Select(rule=>rule with{Test=rule.Test is{} test?Read(test):null,Values=[..rule.Values.Select(Read)]})]};
        this.merges[merge]=read;
        this.TableRow(schema,table,[read.On,..read.Rules.Select(static rule=>rule.Test).OfType<NativeExpression>(),..read.Rules.SelectMany(static rule=>rule.Values)]);

        (int Number,NativeMergeRule Rule)[] rules=[..read.Rules.Select(static (rule,index)=>(index+1,rule))];
        var (updates,deletes,inserts)=(Numbers("Update"),Numbers("Delete"),Numbers("Insert"));
        var changed=rules.Where(static item=>item.Rule.Action=="Update").SelectMany(static item=>item.Rule.Columns).Distinct(StringComparer.Ordinal).ToArray();
        string[] values=[..changed.Union(added,StringComparer.Ordinal)];
        var conflicts=this.MergeConflicts(schema,table,read,known,changed,updates,deletes,inserts);
        // ほかの接続が変えた行を読み直させるには、読んだ列を、書く文の中でも読む必要がある。
        string[] seen=[..this.ColumnsRead(read,target).Union(conflicts.SelectMany(static item=>item.Old),StringComparer.Ordinal)];
        var parts=new List<string>{"q.ROWID AS "+mergeRow,"r."+mergeRule};
        parts.AddRange(values.Select((column,index)=>this.Chosen(schema,table,rules,column)+" AS "+Value(index)));
        parts.AddRange(seen.Select((column,index)=>"q."+this.Quote(column)+" AS "+Old(index)));
        List<string> checks=[];
        // 1つの行を2回以上選び、その中に直す決まりがあれば、値が同じでもエラーになる。2回とも消すなら、1行と数える。
        if(rules.Any(static item=>item.Rule is{Row:true,Item:true})){
            parts.Add("ROW_NUMBER() OVER (PARTITION BY q.ROWID ORDER BY NULL) AS "+mergeTime);
            checks.Add("(m."+mergeRow+" IS NULL OR m."+mergeTime+"=1)");
            if(updates.Length!=0){
                parts.Add("COUNT(*) OVER (PARTITION BY q.ROWID) AS "+mergeTimes);
                parts.Add("MAX(CASE WHEN r."+mergeRule+" IN ("+updates+") THEN 1 ELSE 0 END) OVER (PARTITION BY q.ROWID) AS "+mergeUpdates);
                checks.Add("(CASE WHEN m."+mergeRow+" IS NOT NULL AND m."+mergeTimes+">1 AND m."+mergeUpdates+"=1 THEN "+this.Support("merged_twice","0")+" ELSE 1 END)=1");
            }
        }
        if(conflicts.Count!=0){
            checks.Add("(CASE WHEN "+string.Join(" OR ",conflicts.Select(item=>"EXISTS (SELECT 1 FROM "+merged+" a JOIN "+merged+" b ON "+item.Write(column=>Old(Array.IndexOf(seen,column)),column=>Value(Array.IndexOf(values,column)))+")"))+" THEN "+this.Support("merge_order","0")+" ELSE 1 END)=1");
        }
        var join=(adding.Length!=0,rules.Any(static item=>item.Rule is{Row:true,Item:false})) switch{(false,false)=>" JOIN ",(true,false)=>" LEFT JOIN ",(false,true)=>" RIGHT JOIN ",_=>" FULL JOIN "};
        var relation=this.Relation(schema,table);
        this.Line("MERGE INTO "+relation+" t USING (");
        this.Line("    WITH "+merged+" AS (SELECT "+string.Join(",",parts));
        this.Line("        FROM (SELECT "+string.Join(",",items)+" FROM ("+select+") a) s"+join+relation+" q ON "+this.Expression(read.On,"q"));
        // 上から見て、最初に合った1つだけが当たる。
        this.Line("        CROSS JOIN LATERAL (SELECT CASE"+string.Concat(rules.Select(item=>" WHEN "+Present(item.Rule)+(item.Rule.Test is{} test?" AND "+this.Condition(()=>this.Expression(test,"q")):"")+" THEN "+item.Number.ToString(CultureInfo.InvariantCulture)))+" END AS "+mergeRule+" FROM dual) r");
        this.Line("        WHERE r."+mergeRule+" IS NOT NULL)");
        this.Line("    SELECT m.* FROM "+merged+" m"+(checks.Count==0?"":" WHERE "+string.Join(" AND ",checks)));
        this.Line(") m ON (t.ROWID=m."+mergeRow+")");
        if(updates.Length!=0||deletes.Length!=0){
            // Oracle の MERGE は、直した行だけを消せる。
            var set=changed.Length==0?Kept() is var kept?this.Quote(kept)+"=t."+this.Quote(kept):"":string.Join(",",changed.Select((column,index)=>this.Quote(column)+"=m."+Value(index)));
            var same=seen.Select((column,index)=>(Column:column,Index:index)).Select(item=>{
                var (now,old)=("t."+this.Quote(item.Column),"m."+Old(item.Index));
                return "("+(IsLarge(this.ColumnType(schema,table,item.Column))?"DBMS_LOB.COMPARE("+now+","+old+")=0":now+"="+old)+" OR "+now+" IS NULL AND "+old+" IS NULL)";
            }).ToArray();
            this.Line("WHEN MATCHED THEN UPDATE SET "+set+(same.Length==0?"":" WHERE "+string.Join(" AND ",same))+(deletes.Length==0?"":" DELETE WHERE m."+mergeRule+" IN ("+deletes+")"));
        }
        if(adding.Length!=0){this.Line("WHEN NOT MATCHED THEN INSERT ("+this.ColumnList(added)+") VALUES ("+string.Join(",",added.Select(column=>"m."+Value(Array.IndexOf(values,column))))+")");}
        this.body[^1]+=";";
        var counts=this.AfterWrite();
        if(adding.Length!=0){
            if(number is not null){this.lostIdentity="番号の列のある表へ MERGE で行を足しています。 "+name;}
            else if(schema.Length!=0&&known is null){this.lostIdentity="番号の列があるか分かりません。 "+name;}
            else{this.IdentityLine(identity+":=NULL;");}
            this.SettleIdentity();
        }
        return counts;

        NativeExpression Read(NativeExpression expression)=>NativeExpressionMap.Map(expression,(value,_)=>
            value is NativeSqlOperator{Operator:NativeProcedureMerge.Item,Operands:[NativeConstantExpression{Value:string column}]}?new NativeParameterExpression(prefix+column):null);
        string Numbers(string action)=>string.Join(",",rules.Where(item=>item.Rule.Action==action).Select(static item=>item.Number));
        static string Present(NativeMergeRule rule)=>(rule.Row,rule.Item) switch{
            (true,true)=>"q.ROWID IS NOT NULL AND s."+mergeFound+"=1",
            (true,false)=>"q.ROWID IS NOT NULL AND s."+mergeFound+" IS NULL",
            _=>"q.ROWID IS NULL"
        };
        // 消すだけの MERGE で、同じ値を書き直す列。キーに使う列を書くと、参照する側の表まで待たせることがある。
        string Kept(){
            var free=target.Columns.Select(static column=>column.Name).Where(column=>column!=number&&known?.Columns.Any(item=>item.Name==column&&item.ComputedDefinition is not null)!=true).ToArray();
            return free.FirstOrDefault(column=>!source.IsUnique(schema,table,column)&&known?.ForeignKeys.Any(key=>key.Columns.Any(pair=>pair.Column==column))!=true&&!IsLarge(this.ColumnType(schema,table,column)))
                ??free.FirstOrDefault()??throw new NotSupportedException("番号の列だけの表の行を消す MERGE は、まだ Oracle の形で書けません。 "+name);
        }
    }
    private static string Value(int index)=>FormattableString.Invariant($"\"@@v{index+1}\"");
    private static string Old(int index)=>FormattableString.Invariant($"\"@@o{index+1}\"");
    // 当たった決まりがその列を書かなければ、元の値のまま。ほかの決まりの値は計算しない。
    private string Chosen(string schema,string table,(int Number,NativeMergeRule Rule)[] rules,string column){
        var type=this.ColumnType(schema,table,column);
        return "CASE r."+mergeRule+string.Concat(rules.Where(item=>item.Rule.Columns.Contains(column)).Select(item=>{
            var value=item.Rule.Values[item.Rule.Columns.IndexOf(column)];
            var text=this.Stored(schema,table,column,value,this.Expression(value,"q"));
            // 選ぶ値の型を、列の型にそろえる。
            if(text=="NULL"&&!IsLarge(type)){text="CAST(NULL AS "+Type(type)+")";}
            else if(!SqlTypeRules.IsString(type)&&!SqlTypeRules.IsBinary(type)){text=this.Typed(text,type);}
            return FormattableString.Invariant($" WHEN {item.Number} THEN ")+text;
        }))+" ELSE q."+this.Quote(column)+" END";
    }
    // どの行をどう書くかを決めるために読む、書く表の列。
    private IEnumerable<string> ColumnsRead(NativeProcedureMerge merge,NativeTable table){
        var found=new HashSet<string>(StringComparer.Ordinal);
        foreach(var expression in merge.Rules.SelectMany(static rule=>rule.Test is{} test?rule.Values.Add(test):rule.Values).Append(merge.On)){
            _=NativeExpressionMap.Map(expression,(value,depth)=>{
                if(value is NativeColumnExpression column&&column.OuterDepth==depth){found.Add(column.Name);}
                return null;
            });
        }
        return table.Columns.Select(static column=>column.Name).Where(found.Contains);
    }

    // ---- 外部キー ----
    /// <summary>SQL Server は通すのに、Oracle は書く順によって外部キーのエラーにする、2つの行の組。</summary>
    /// <param name="First">キーを無くすか、新しく持つ行の決まり。</param>
    /// <param name="Second">その組になる行の決まり。</param>
    /// <param name="Pairs">2つの行の、同じ値の列。</param>
    /// <param name="Reads">1つ目の行の、書く前の値を比べるか。そうでなければ、書いた後の値。</param>
    /// <param name="Holder">1つ目の行の、書く前のキーを指す行が、この表にあるときだけ当てはまる。</param>
    /// <param name="Itself">自分を指す行を除くための、2つ目の行の列の組。</param>
    private sealed record MergeConflict(string First,string Second,IReadOnlyList<(string First,string Second)> Pairs,bool Reads,Func<Func<string,string>,string>? Holder=null,IReadOnlyList<(string Key,string Column)>? Itself=null){
        internal IEnumerable<string> Old=>this.Reads?this.Pairs.Select(static pair=>pair.First):[];
        internal string Write(Func<string,string> old,Func<string,string> value)=>"a."+mergeRule+" IN ("+this.First+") AND b."+mergeRule+" IN ("+this.Second+") AND "
            +string.Join(" AND ",this.Pairs.Select(pair=>"a."+(this.Reads?old:value)(pair.First)+"=b."+value(pair.Second)))
            +(this.Holder is{} holder?" AND "+holder(column=>"a."+old(column)):"")
            +(this.Itself is{} itself?" AND NOT ("+string.Join(" AND ",itself.Select(pair=>"DECODE(b."+value(pair.Key)+",b."+value(pair.Column)+",1,0)=1"))+")":"");
    }
    private List<MergeConflict> MergeConflicts(string schema,string table,NativeProcedureMerge merge,TableCatalog? known,string[] changed,string updates,string deletes,string inserts){
        var result=new List<MergeConflict>();
        if(schema.Length==0){return result;}
        var added=merge.Rules.FirstOrDefault(static rule=>!rule.Row)?.Columns??[];
        foreach(var (owner,holder,key) in (source.Catalog?.Schemas??[]).SelectMany(static owner=>owner.Tables.SelectMany(holder=>holder.ForeignKeys.Select(key=>(owner.Name,holder.Name,key))))){
            if(key.IsDisabled||key.ReferencedSchema!=schema||key.ReferencedTable!=table){continue;}
            string[] parent=[..key.Columns.Select(static pair=>pair.ReferencedColumn)];
            string[] child=[..key.Columns.Select(static pair=>pair.Column)];
            var moves=updates.Length!=0&&parent.Any(changed.Contains);
            var gives=inserts.Length!=0&&parent.All(added.Contains);
            if(inserts.Length!=0&&!gives){
                // 書かないキーの列は、番号か NULL か、決まった既定値になる。決まった既定値だけは、消した値と重なりうる。
                if(parent.Where(column=>!added.Contains(column)).All(column=>known?.Columns.FirstOrDefault(item=>item.Name==column)?.DefaultDefinition is not null)){
                    throw new NotSupportedException("ほかの表から参照されているキーを、既定値で足す MERGE は、まだ Oracle の形で書けません。 "+key.Name);
                }
            }
            // 指されているキーを消して足し直すと、指す行を見て止まるか、指す行まで一緒に変わる。足すキーは、照合の条件から、元の表に無いと分かることが多い。
            var fresh=IsFresh(merge,parent);
            (string,string)[] taken=[..parent.Select(static column=>(column,column))];
            var relation=this.Relation(owner,holder);
            string Holds(Func<string,string> old)=>"EXISTS (SELECT 1 FROM "+relation+" c WHERE "+string.Join(" AND ",key.Columns.Select(pair=>"c."+this.Quote(pair.Column)+"="+old(pair.ReferencedColumn)))+")";
            if(deletes.Length!=0){
                if(gives&&!fresh){result.Add(new(deletes,inserts,taken,true,Holds));}
                if(moves){result.Add(new(deletes,updates,Written(taken),true,Holds));}
            }
            if(moves&&gives&&!fresh){result.Add(new(updates,inserts,taken,true,Holds));}
            if(owner!=schema||holder!=table){continue;}
            // 同じ文で足すかキーを変えた行を指す行は、親が先に書かれたときだけ通る。
            var points=updates.Length!=0&&child.Any(changed.Contains);
            var follows=inserts.Length!=0&&child.All(added.Contains);
            (string,string)[] pointed=[..key.Columns.Select(static pair=>(pair.ReferencedColumn,pair.Column))];
            if(gives&&follows){result.Add(new(inserts,inserts,pointed,false,Itself:pointed));}
            if(gives&&points){result.Add(new(inserts,updates,Written(pointed),false));}
            if(moves&&follows){result.Add(new(updates,inserts,Written(pointed),false));}
        }
        return result;

        // 書いた後の値で比べる列は、書く値の並びに無ければならない。
        (string,string)[] Written((string First,string Second)[] pairs)=>pairs.All(pair=>IsWritten(pair.Second)&&IsWritten(pair.First))?pairs
            :throw new NotSupportedException("ほかの列と組になって参照されているキーの、一部だけを変える MERGE は、まだ Oracle の形で書けません。 "+schema+"."+table);
        bool IsWritten(string column)=>changed.Contains(column)||added.Contains(column);
    }
    // 照合の条件が、足す行のキーと同じ値の等号だけでできているか。そうなら、足す行のキーは、元の表に無い。
    private static bool IsFresh(NativeProcedureMerge merge,string[] key){
        List<NativeExpression> conditions=[merge.On];
        for(var index=0;index<conditions.Count;index++){
            while(conditions[index] is NativeBinaryExpression{Operator:"&&"} both){
                conditions[index]=both.Left;
                conditions.Add(both.Right);
            }
        }
        var matched=new Dictionary<string,NativeExpression>(StringComparer.Ordinal);
        foreach(var condition in conditions){
            if(condition is not NativeBinaryExpression{Operator:"=="} equal){return false;}
            var (column,value)=equal.Left is NativeColumnExpression{OuterDepth:0} left?(left,equal.Right):(equal.Right as NativeColumnExpression,equal.Left);
            if(column is not{OuterDepth:0}||value is not NativeParameterExpression||!key.Contains(column.Name)||!matched.TryAdd(column.Name,value)){return false;}
        }
        return merge.Rules.Where(static rule=>!rule.Row).All(rule=>matched.All(pair=>rule.Columns.IndexOf(pair.Key) is>=0 and var index&&NativeExpressionMap.Same(rule.Values[index],pair.Value)));
    }
}
