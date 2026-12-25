using System.Collections.Immutable;
using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.PostgreSql;

// 照合して書く文(MERGE)を書く。PostgreSQL の MERGE は、一意の値の入れ替えと、同じ行を2回消すことができないので使わない。
// 1つの SQL の中で、書く値を全部求めてから、消す、直す、足すの順に書く。どれも書く前の行を読み、外部キーは最後に調べる。
internal sealed partial class PostgreSqlWriter{
    private const string mergeSource="\"@@source\"";
    private const string mergeItem="\"@@s\"";
    private const string mergeRule="\"@@rule\"";
    private const string mergeTwice="\"@@twice\"";

    private Action Merge(NativeProcedureMerge merge){
        var (schema,table)=(merge.Schema,merge.Table);
        var name=schema+"."+table;
        if(schema.Length==0){throw new NotSupportedException("手続きの中だけの表への MERGE は、まだ PostgreSQL の形で書けません。 "+table);}
        if(this.Triggered.Contains((schema,table))){throw new NotSupportedException("トリガーのある表への MERGE は、トリガーの動く順が違うため、まだ PostgreSQL の形で書けません。 "+name);}
        if(merge.Source.RecursiveCte is not null){throw new NotSupportedException("自分自身を使う WITH を相手にする MERGE は、まだ PostgreSQL の形で書けません。 "+name);}
        if(merge.Rules.Any(static rule=>rule.Action=="Insert"&&rule.Columns.IsEmpty)){throw new NotSupportedException("列を書かずに行を足す MERGE は、まだ PostgreSQL の形で書けません。 "+name);}
        string[] key=[..this.Table(schema,table).PrimaryKey];
        if(key.Length==0){throw new NotSupportedException("主キーの無い表への MERGE は、まだ PostgreSQL の形で書けません。 "+name);}
        // 相手の行は、1回だけ読む。
        var found=this.types.Query(merge.Source);
        var select=this.Query(merge.Source,out var names);
        SqlTypeDescriptor[] kinds=[..names.Select(column=>found.GetValueOrDefault(column)??throw new NotSupportedException("MERGE の相手の列の型が決まりません。 "+column))];
        if(kinds.Any(SqlTypeRules.IsNull)){
            // 型の無い NULL は、PostgreSQL では文字になる。
            select="SELECT "+string.Join(",",names.Select((column,index)=>"a."+this.Quote(column)+(SqlTypeRules.IsNull(kinds[index])?"::integer":"")))+" FROM ("+select+") AS a";
        }
        for(var index=0;index<names.Length;index++){
            this.types.Variables[MergeVariable(names[index])]=SqlTypeRules.IsNull(kinds[index])?SqlTypeRules.Int:kinds[index];
            this.parameters[MergeVariable(names[index])]=mergeItem+"."+this.Quote(names[index]);
        }
        var on=ReadItem(merge.On);
        NativeMergeRule[] rules=[..merge.Rules.Select(static rule=>rule with{Test=rule.Test is{} test?ReadItem(test):null,Values=[..rule.Values.Select(ReadItem)]})];
        this.TableRow(schema,table,[on,..rules.Select(static rule=>rule.Test).OfType<NativeExpression>(),..rules.SelectMany(static rule=>rule.Values)]);
        var (matches,target)=(this.Expression(on,"q"),this.Relation(schema,table));

        (int Number,NativeMergeRule Rule)[] all=[..rules.Select(static (rule,index)=>(index+1,rule))];
        var matched=Array.FindAll(all,static item=>item.Rule is{Row:true,Item:true});
        var left=Array.FindAll(all,static item=>item.Rule is{Row:true,Item:false});
        var inserts=Array.FindAll(all,static item=>!item.Rule.Row);
        var (updates,deletes)=(Numbers("Update"),Numbers("Delete"));
        string[] changed=[..rules.Where(static rule=>rule.Action=="Update").SelectMany(static rule=>rule.Columns).Distinct(StringComparer.Ordinal)];
        // PostgreSQL は一意の決まりを1行ごとに調べる。直した行を全部消してから入れれば、値を入れ替えてもぶつからない。
        var rewrites=changed.Any(column=>source.IsUnique(schema,table,column));
        var definition=this.TableDefinition(schema,table);
        if(rewrites){changed=this.RewrittenColumns(schema,table,definition,changed);}

        List<string> parts=[mergeSource+"("+this.ColumnList(names)+") AS MATERIALIZED ("+select+")"];
        var existing=string.Concat(key.Select((column,index)=>",q."+this.Quote(column)+" AS "+Key(index)));
        // 書き終えるまで、選んだ行をほかの接続に書き換えさせない。
        string Existing((int Number,NativeMergeRule Rule)[] group,string from,string where)=>"SELECT "+mergeRule+".n"+existing
            +string.Concat(changed.Select((column,index)=>","+this.Chosen(schema,table,group,column,"q."+this.Quote(column))+" AS "+Value(index)))
            +from+this.Choose(group)+" WHERE "+where+mergeRule+".n IS NOT NULL FOR UPDATE OF q";
        List<string> read=[];
        if(matched.Length!=0){read.Add(Existing(matched," FROM "+target+" AS q JOIN "+mergeSource+" AS "+mergeItem+" ON "+matches,""));}
        if(left.Length!=0){read.Add(Existing(left," FROM "+target+" AS q","NOT EXISTS (SELECT FROM "+mergeSource+" AS "+mergeItem+" WHERE "+matches+") AND "));}
        const string old="\"@@old\"";
        if(read.Count==1){parts.Add(old+" AS MATERIALIZED ("+read[0]+")");}
        else if(read.Count==2){
            parts.AddRange(["\"@@matched\" AS MATERIALIZED ("+read[0]+")","\"@@left\" AS MATERIALIZED ("+read[1]+")",old+" AS MATERIALIZED (SELECT * FROM \"@@matched\" UNION ALL SELECT * FROM \"@@left\")"]);
        }
        // 1つの行を2回以上選び、その中に直す決まりがあれば、値が同じでもエラーになる。2回とも消すなら、1行と数える。
        var repeats=matched.Any(static item=>item.Rule.Action=="Update");
        var once="";
        if(repeats){
            parts.Add(mergeTwice+" AS MATERIALIZED (SELECT FROM "+old+" GROUP BY "+string.Join(",",key.Select(static (_,index)=>Key(index)))+" HAVING count(*)>1 AND bool_or(n IN ("+updates+")))");
            once=" AND NOT EXISTS (SELECT FROM "+mergeTwice+")";
        }
        var same=string.Join(" AND ",key.Select((column,index)=>"q."+this.Quote(column)+"=m."+Key(index)));
        List<string> counted=[];
        var after="";
        var removed=string.Join(",",new[]{deletes,rewrites?updates:""}.Where(static text=>text.Length!=0));
        if(removed.Length!=0){
            this.Write(parts,counted,"\"@@deleted\"","DELETE FROM "+target+" AS q USING "+old+" AS m WHERE "+same+" AND m.n IN ("+removed+")"+once);
            // 消し終えてから足す。
            after=" AND (SELECT count(*) FROM \"@@deleted\")>=0";
        }
        if(rewrites){
            // 消した行と同じ行なので、数えない。
            var numbers=definition!.Columns.Any(static column=>column.IsIdentity)?" OVERRIDING SYSTEM VALUE":"";
            this.Write(parts,null,"\"@@moved\"","INSERT INTO "+target+" ("+this.ColumnList(changed)+")"+numbers+" SELECT "+string.Join(",",changed.Select(static (_,index)=>"m."+Value(index)))+" FROM "+old+" AS m WHERE m.n IN ("+updates+")"+once+after);
        }
        else if(updates.Length!=0){
            this.Write(parts,counted,"\"@@updated\"","UPDATE "+target+" AS q SET "+string.Join(",",changed.Select((column,index)=>this.Quote(column)+"=m."+Value(index)))+" FROM "+old+" AS m WHERE "+same+" AND m.n IN ("+updates+")"+once);
        }
        for(var index=0;index<inserts.Length;index++){
            var (number,rule)=inserts[index];
            var added=FormattableString.Invariant($"\"@@new{number}\"");
            parts.Add(added+" AS MATERIALIZED (SELECT "+string.Join(",",rule.Columns.Select((column,at)=>this.MergeValue(schema,table,rule,at)+" AS "+Value(at)))+" FROM "+mergeSource+" AS "+mergeItem+this.Choose(inserts)
                +" WHERE NOT EXISTS (SELECT FROM "+target+" AS q WHERE "+matches+") AND "+mergeRule+".n="+number.ToString(CultureInfo.InvariantCulture)+")");
            this.Write(parts,counted,FormattableString.Invariant($"\"@@added{number}\""),"INSERT INTO "+target+" ("+this.ColumnList(rule.Columns)+") SELECT "+string.Join(",",rule.Columns.Select(static (_,at)=>"m."+Value(at)))+" FROM "+added+" AS m WHERE true"+once+after);
        }
        this.Declare(rowCount+" integer;");
        this.Line("WITH "+string.Join(",\n"+this.Spaces(1),parts));
        this.Line("SELECT "+string.Join("+",counted.Select(static written=>"(SELECT count(*) FROM "+written+")"))+(repeats?",EXISTS (SELECT FROM "+mergeTwice+")":"")+" INTO "+rowCount+(repeats?","+mergeTwice:"")+";");
        if(repeats){
            this.Declare(mergeTwice+" boolean;");
            this.Line("IF "+mergeTwice+" THEN "+Failure(8672,"MERGE が、同じ行を2回以上書き換えようとしました。 "+name)+" END IF;");
        }
        if(inserts.Length!=0){
            if(definition?.Columns.Any(static column=>column.IsIdentity)!=false){this.lostIdentity="番号の列のある表へ MERGE で行を足しています。 "+name;}
            else{
                this.IdentityLine(identity+":=NULL;");
                this.knowsIdentity=true;
            }
        }
        // 行数は、いつも上の文が数えている。
        return this.After();

        string Numbers(string action)=>string.Join(",",all.Where(item=>item.Rule.Action==action).Select(static item=>item.Number));
        static string Key(int index)=>FormattableString.Invariant($"k{index+1}");
        static string Value(int index)=>FormattableString.Invariant($"v{index+1}");
    }
    private void Write(List<string> parts,List<string>? counted,string name,string statement){
        parts.Add(name+" AS ("+statement+" RETURNING 1)");
        counted?.Add(name);
    }
    // 同じ種類の決まりは、上から見て、最初に合った1つだけが当たる。
    private string Choose((int Number,NativeMergeRule Rule)[] group)=>" CROSS JOIN LATERAL (SELECT CASE"
        +string.Concat(group.Select(item=>" WHEN "+(item.Rule.Test is{} test?this.Expression(test,"q"):"true")+" THEN "+item.Number.ToString(CultureInfo.InvariantCulture)))+" END AS n) AS "+mergeRule;
    private string MergeValue(string schema,string table,NativeMergeRule rule,int index)=>this.Stored(rule.Values[index],this.Expression(rule.Values[index],"q"),this.ColumnType(schema,table,rule.Columns[index]));
    // 当たった決まりがその列を書かなければ、元の値のまま。ほかの決まりの値は計算しない。
    private string Chosen(string schema,string table,(int Number,NativeMergeRule Rule)[] group,string column,string current){
        var written=Array.FindAll(group,item=>item.Rule.Action=="Update"&&item.Rule.Columns.Contains(column));
        return written.Length==0?current:"CASE "+mergeRule+".n"+string.Concat(written.Select(item=>FormattableString.Invariant($" WHEN {item.Number} THEN ")+this.MergeValue(schema,table,item.Rule,item.Rule.Columns.IndexOf(column))))+" ELSE "+current+" END";
    }
    // 消して入れ直すと、参照する側の行も一緒に消えたり変わったりする形は、ここで断る。それが無ければ、外部キーは文の終わりに調べるので、残った値だけで決まる。
    private string[] RewrittenColumns(string schema,string table,TableCatalog? definition,string[] changed){
        var name=schema+"."+table;
        if(definition is null){throw new NotSupportedException("一意の列を変える MERGE は、表の決まりが分からないため、PostgreSQL の形で書けません。 "+name);}
        foreach(var foreign in source.Catalog!.Schemas.SelectMany(static owner=>owner.Tables).SelectMany(static child=>child.ForeignKeys)){
            if(foreign.ReferencedSchema!=schema||foreign.ReferencedTable!=table||foreign.IsDisabled){continue;}
            if(foreign.DeleteAction!="NO_ACTION"||foreign.UpdateAction!="NO_ACTION"&&foreign.Columns.Any(pair=>changed.Contains(pair.ReferencedColumn))){
                throw new NotSupportedException("一意の列を変え、参照する側の行も一緒に消えるか変わることのある MERGE は、まだ PostgreSQL の形で書けません。 "+foreign.Name);
            }
        }
        return [..definition.Columns.Where(static column=>column.ComputedDefinition is null).Select(static column=>column.Name)];
    }

    private static string MergeVariable(string column)=>"@@item."+column;
    // 相手の行の列は、型の決まった変数として読む。
    private static NativeExpression ReadItem(NativeExpression expression)=>expression switch{
        NativeSqlOperator{Operator:NativeProcedureMerge.Item,Operands:[NativeConstantExpression{Value:string column}]}=>new NativeParameterExpression(MergeVariable(column)),
        NativeSqlOperator operation=>operation with{Operands=[..operation.Operands.Select(ReadItem)]},
        NativeBinaryExpression binary=>binary with{Left=ReadItem(binary.Left),Right=ReadItem(binary.Right)},
        NativeUnaryExpression unary=>unary with{Operand=ReadItem(unary.Operand)},
        NativeSqlConversion conversion=>conversion with{Operand=ReadItem(conversion.Operand)},
        NativeGroupedAggregate{Operand:{} operand} aggregate=>aggregate with{Operand=ReadItem(operand)},
        NativeScalarCall call=>call with{Arguments=[..call.Arguments.Select(ReadItem)]},
        NativeScalarQuery scalar=>new NativeScalarQuery(ReadItem(scalar.Query)),
        NativeLocalExpression local=>new NativeLocalExpression(ReadItem(local.Expression)),
        _=>expression
    };
    private static NativeQuery ReadItem(NativeQuery query)=>query with{Stages=[..query.Stages.Select(static stage=>stage switch{
        NativeFilter filter=>new NativeFilter(ReadItem(filter.Predicate)),
        NativeSelect select=>new NativeSelect([..select.Columns.Select(static column=>column with{Expression=ReadItem(column.Expression)})]),
        NativeOrder order=>order with{Ordering=order.Ordering with{Expression=ReadItem(order.Ordering.Expression)}},
        NativeLimit limit=>limit with{Count=ReadItem(limit.Count),Order=[..limit.Order.Select(static key=>key with{Expression=ReadItem(key.Expression)})]},
        NativeAggregate{Expression:{} operand} aggregate=>aggregate with{Expression=ReadItem(operand)},
        NativeGroup group=>group with{Keys=[..group.Keys.Select(ReadItem)]},
        NativeSetOperation set=>set with{Right=ReadItem(set.Right)},
        NativeJoin join=>join with{Right=ReadItem(join.Right),Keys=[..join.Keys.Select(static key=>new NativeJoinKey(ReadItem(key.Left),ReadItem(key.Right)))],On=join.On is{} on?ReadItem(on):null},
        _=>stage
    })]};
}
