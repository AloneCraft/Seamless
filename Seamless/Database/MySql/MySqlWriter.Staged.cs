using System.Collections.Immutable;
using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.MySql;

// 書く値を先に全部求めてから、まとめて書く。MERGE と、1行ずつ書くと答えの変わる UPDATE と DELETE に使う。
internal sealed partial class MySqlWriter{
    // 1つでも失敗したら全部を戻すための印の名前と、この文だけの取引を始めたかの印。
    private const string writing="`seamless__write`";
    private const string alone="`@@alone`";
    // 一意の値を書き直す間だけ止める、外部キーの検査の元の設定。
    private const string keyChecks="`@@checks`";
    private const string ruleColumn="`@@rule`";
    private int staged;
    /// <summary>書く行の決まり。From は、行を選ぶ「 FROM … WHERE …」。書き換える前の行の別名は q。</summary>
    private sealed record StagedRule(string Action,ImmutableArray<string> Columns,string[] Values,string From);

    /// <summary>
    /// 全部の行の値を一時表に求めてから、消す、直す、足すの順に書く。値は、どれも書く前の行から求まる。
    /// SQL Server の1つの文と同じく、途中で失敗したら、この文が書いた物を全部戻す。
    /// </summary>
    /// <param name="prepare">取引を始めた後、値を求める前に書く文。</param>
    /// <param name="repeats">1つの行が、2回以上選ばれることがあるか。</param>
    /// <param name="replaces">足す行のキーが、消す行のキーと同じになることがあるか。参照されている列を渡す。</param>
    private Action Staged(string schema,string table,IReadOnlyList<StagedRule> rules,Action? prepare=null,bool repeats=false,Func<string[],bool>? replaces=null){
        if(this.Fired.ContainsKey((schema,table))){throw new NotSupportedException("トリガーのある表へ、MERGE か、先に全部の値を求めてから書く UPDATE か DELETE で書いています。MySQL では何回かに分けて書くので、トリガーの動く順と回数が変わります。 "+schema+"."+table);}
        var target=this.Relation(schema,table);
        string[] key=[..this.Table(schema,table).PrimaryKey];
        if(key.Length==0){throw new NotSupportedException("主キーの無い表へ、先に全部の値を求めてから書く文は、MySQL の形で書けません。 "+schema+"."+table);}
        string Numbers(string action)=>string.Join(",",Enumerable.Range(1,rules.Count).Where(number=>rules[number-1].Action==action));
        var (deletes,updates)=(Numbers("Delete"),Numbers("Update"));
        string[] changed=[..rules.Where(static rule=>rule.Action=="Update").SelectMany(static rule=>rule.Columns).Distinct(StringComparer.Ordinal)];
        var rewrites=changed.Any(column=>this.source.IsUnique(schema,table,column));
        if(rewrites){this.RefuseRewrite(schema,table,changed);}
        var (checks,late)=this.LateChecks(schema,table,changed,key,deletes.Length!=0,replaces);
        if(rules.Any(static rule=>rule.Action=="Insert")){this.RefuseIdentity(schema,table,rules.Where(static rule=>rule.Action=="Insert").SelectMany(static rule=>rule.Columns));}

        string[] written=[..rules.SelectMany(static rule=>rule.Columns).Distinct(StringComparer.Ordinal)];
        static string Key(int index)=>FormattableString.Invariant($"`@@k{index+1}`");
        string Value(string column)=>FormattableString.Invariant($"`@@v{Array.IndexOf(written,column)+1}`");
        string ColumnText(string column)=>MySqlSchemaScript.ColumnType(this.ColumnType(schema,table,column));
        var stage=this.WorkRelation(FormattableString.Invariant($"@@write{++this.staged}"));
        this.mirrors[stage]="CREATE TEMPORARY TABLE "+stage+" ("+ruleColumn+" int NOT NULL"+string.Concat(key.Select((column,index)=>","+Key(index)+" "+ColumnText(column)))
            +string.Concat(written.Select(column=>","+Value(column)+" "+ColumnText(column)))+") ENGINE=InnoDB DEFAULT CHARACTER SET utf8mb4;";
        var same=" JOIN "+stage+" AS m ON "+string.Join(" AND ",key.Select((column,index)=>"q."+this.Quote(column)+"=m."+Key(index)));

        // 取引の中でなければ、この文だけの取引にする。
        this.Declare("DECLARE "+alone+" int;");
        if(rewrites||late){
            this.Declare("DECLARE "+keyChecks+" int;");
            this.Line("SET "+keyChecks+"=@@foreign_key_checks;");
        }
        this.Lines("SET "+alone+"=0;","BEGIN DECLARE EXIT HANDLER FOR 1305 SET "+alone+"=1; SAVEPOINT "+writing+"; RELEASE SAVEPOINT "+writing+"; END;",
            "IF "+alone+"=1 THEN SET TRANSACTION ISOLATION LEVEL READ COMMITTED; START TRANSACTION; ELSE SAVEPOINT "+writing+"; END IF;","BEGIN");
        this.indent++;
        // 取引がもう取り消されていれば、印も無い。元のエラーを返す。
        this.Line("DECLARE EXIT HANDLER FOR SQLEXCEPTION BEGIN "+(rewrites||late?"SET foreign_key_checks="+keyChecks+"; ":"")+"IF "+alone+"=1 THEN ROLLBACK; ELSE BEGIN DECLARE CONTINUE HANDLER FOR 1305 BEGIN END; ROLLBACK TO SAVEPOINT "+writing+"; END; END IF; RESIGNAL; END;");
        prepare?.Invoke();
        this.Line("DELETE FROM "+stage+";");
        for(var index=0;index<rules.Count;index++){
            var (rule,existing)=(rules[index],rules[index].Action!="Insert");
            string[] into=[ruleColumn,..existing?key.Select((_,at)=>Key(at)):[],..rule.Columns.Select(Value)];
            string[] from=[(index+1).ToString(CultureInfo.InvariantCulture),..existing?key.Select(column=>"q."+this.Quote(column)):[],..rule.Values];
            // 書き終えるまで、選んだ行をほかの接続に書き換えさせない。
            this.Line("INSERT INTO "+stage+" ("+string.Join(",",into)+") SELECT "+string.Join(",",from)+rule.From+(existing?" FOR UPDATE OF q":"")+";");
        }
        if(repeats&&updates.Length!=0){
            this.Line("IF EXISTS(SELECT 1 FROM "+stage+" WHERE "+Key(0)+" IS NOT NULL GROUP BY "+string.Join(",",key.Select((_,index)=>Key(index)))+" HAVING COUNT(*)>1 AND MAX("+ruleColumn+" IN ("+updates+"))=1) "
                +"THEN SIGNAL SQLSTATE '21000' SET MYSQL_ERRNO=8672,MESSAGE_TEXT='MERGE が、同じ行を2回以上書き換えようとしました。'; END IF;");
        }
        if(deletes.Length!=0){
            if(late){this.Line("SET foreign_key_checks=0;");}
            this.Line("DELETE q FROM "+target+" AS q"+same+" WHERE m."+ruleColumn+" IN ("+deletes+");");
            if(late){this.Line("SET foreign_key_checks="+keyChecks+";");}
        }
        if(rewrites){this.Rewrite(schema,table,rules,same,updates,Value);}
        else{
            for(var index=0;index<rules.Count;index++){
                if(rules[index].Action!="Update"){continue;}
                this.Line("UPDATE "+target+" AS q"+same+" SET "+string.Join(",",rules[index].Columns.Select(column=>"q."+this.Quote(column)+"=m."+Value(column)))+" WHERE m."+ruleColumn+"="+(index+1).ToString(CultureInfo.InvariantCulture)+";");
            }
        }
        for(var index=0;index<rules.Count;index++){
            if(rules[index].Action!="Insert"){continue;}
            this.Line("INSERT INTO "+target+" ("+this.ColumnList(rules[index].Columns)+") SELECT "+string.Join(",",rules[index].Columns.Select(column=>"m."+Value(column)))+" FROM "+stage+" AS m WHERE m."+ruleColumn+"="+(index+1).ToString(CultureInfo.InvariantCulture)+";");
        }
        this.Lines([..checks]);
        this.indent--;
        this.Lines("END;","IF "+alone+"=1 THEN COMMIT; ELSE RELEASE SAVEPOINT "+writing+"; END IF;");
        var (end,spaces)=(this.body.Count,new string(' ',this.indent*4));
        // 同じ行を2回消しても、1行と数える。
        var count=deletes.Length==0?"COUNT(*)":"COUNT(DISTINCT CASE WHEN "+ruleColumn+" IN ("+deletes+") THEN "+Key(0)+" END"+string.Concat(key.Skip(1).Select((_,index)=>","+Key(index+1)))+")+COALESCE(SUM("+ruleColumn+" NOT IN ("+deletes+")),0)";
        return this.After(()=>this.body.Insert(end,spaces+"SET "+rowCount+"=(SELECT "+count+" FROM "+stage+");"));
    }
    private void RefuseIdentity(string schema,string table,IEnumerable<string> columns){
        if(this.TableDefinition(schema,table)?.Columns.Any(column=>column.IsIdentity&&columns.Contains(column.Name))==true){
            // NULL を入れると、MySQL はエラーにしないで、新しい番号を付ける。
            throw new NotSupportedException("番号を自動で付ける列へ値を書く手続きは、MySQL の形で書けません。 "+schema+"."+table);
        }
    }

    // ---- 一意の値の書き直し ----
    // MySQL は一意の決まりを1行ごとに調べるので、入れ替えるだけの UPDATE でもエラーになる。直した行を作っておき、元の行を消してから入れる。
    // その間は、ほかの表から参照されている行も消せるように、外部キーの検査を止める。止めている間に調べられない物は、ここで断るか、自分で調べる。
    private void RefuseRewrite(string schema,string table,string[] changed){
        if(this.TableDefinition(schema,table) is not{} definition){throw new NotSupportedException("一意の列を行ごとに違う値へ変える UPDATE は、表の決まりが分からないため、MySQL の形で書けません。 "+schema+"."+table);}
        this.RefuseSelfReference(schema,table);
        if(definition.ForeignKeys.Any(foreign=>foreign.Columns.Any(pair=>changed.Contains(pair.Column)))){
            throw new NotSupportedException("一意の列と、ほかの表を参照する列を一緒に変える文は、まだ MySQL の形で書けません。 "+schema+"."+table);
        }
    }
    /// <summary>
    /// 書き終えてから、参照されていた値が残っているかを調べる文。SQL Server は文の終わりに調べるので、消したキーを同じ文で足し直せる。
    /// Late は、消すときにも、外部キーの検査を止めるか。
    /// </summary>
    private (List<string> Checks,bool Late) LateChecks(string schema,string table,string[] changed,string[] key,bool deletes,Func<string[],bool>? replaces){
        (string Owner,string Child,ForeignKeyCatalog Key)[] incoming=[..this.source.Catalog?.Schemas.SelectMany(static owner=>owner.Tables.SelectMany(child=>child.ForeignKeys.Select(foreign=>(owner.Name,child.Name,foreign))))
            .Where(item=>item.foreign.ReferencedSchema==schema&&item.foreign.ReferencedTable==table&&!item.foreign.IsDisabled)??[]];
        static string[] Referenced(ForeignKeyCatalog foreign)=>[..foreign.Columns.Select(static pair=>pair.ReferencedColumn)];
        bool Moved(ForeignKeyCatalog foreign)=>Referenced(foreign).Any(changed.Contains);
        var checks=new List<string>();
        var late=deletes&&incoming.Any(item=>item.Key.DeleteAction=="NO_ACTION"&&(Moved(item.Key)||replaces?.Invoke(Referenced(item.Key))==true));
        foreach(var (owner,child,foreign) in incoming){
            var (referenced,moved)=(Referenced(foreign),Moved(foreign));
            // 消すときの検査を止めたら、どの外部キーも自分で調べる。
            if(!moved&&!late){continue;}
            if(moved&&foreign.UpdateAction!="NO_ACTION"){throw new NotSupportedException("ほかの表から参照されている値を変え、参照する側も一緒に変わる文は、まだ MySQL の形で書けません。 "+owner+"."+child);}
            if(referenced.Length!=key.Length||key.Except(referenced).Any()){throw new NotSupportedException("ほかの表から参照されている、主キーでない値を変えるか、消して足し直すことがある文は、まだ MySQL の形で書けません。 "+owner+"."+child);}
            checks.Add("IF EXISTS(SELECT 1 FROM "+this.WorkRelation(FormattableString.Invariant($"@@write{this.staged+1}"))+" AS m JOIN "+this.Relation(owner,child)+" AS c ON "
                +string.Join(" AND ",foreign.Columns.Select(pair=>FormattableString.Invariant($"c.{this.Quote(pair.Column)}=m.`@@k{Array.IndexOf(key,pair.ReferencedColumn)+1}`")))
                +" WHERE NOT EXISTS(SELECT 1 FROM "+this.Relation(schema,table)+" AS q WHERE "+string.Join(" AND ",foreign.Columns.Select(pair=>"q."+this.Quote(pair.ReferencedColumn)+"=c."+this.Quote(pair.Column)))
                // 取引の途中でも、ほかの接続が確定した今の行を読む。
                +") FOR SHARE OF c) THEN SIGNAL SQLSTATE '23000' SET MYSQL_ERRNO=1451,MESSAGE_TEXT='ほかの表から参照されている値は、消したり変えたりできません。'; END IF;");
        }
        if(late&&incoming.FirstOrDefault(static item=>item.Key.DeleteAction!="NO_ACTION") is{Child:{} other}){
            // 検査を止めると、参照する側の行を一緒に消したり変えたりする動きも止まる。
            throw new NotSupportedException("参照されている行を消して、同じキーの行を足すことがあり、参照する側の行も一緒に変わる文は、まだ MySQL の形で書けません。 "+other);
        }
        return (checks,late);
    }
    private void Rewrite(string schema,string table,IReadOnlyList<StagedRule> rules,string same,string updates,Func<string,string> value){
        var target=this.Relation(schema,table);
        string[] columns=[..this.TableDefinition(schema,table)!.Columns.Where(static column=>column.ComputedDefinition is null).Select(static column=>column.Name)];
        var (rows,list)=(this.WorkRelation(FormattableString.Invariant($"@@rows{this.staged}")),this.ColumnList(columns));
        this.mirrors[rows]="CREATE TEMPORARY TABLE "+rows+" AS SELECT "+list+" FROM "+target+" LIMIT 0;";
        this.Line("DELETE FROM "+rows+";");
        for(var index=0;index<rules.Count;index++){
            if(rules[index].Action!="Update"){continue;}
            this.Line("INSERT INTO "+rows+" ("+list+") SELECT "+string.Join(",",columns.Select(column=>rules[index].Columns.Contains(column)?"m."+value(column):"q."+this.Quote(column)))+" FROM "+target+" AS q"+same+" WHERE m."+ruleColumn+"="+(index+1).ToString(CultureInfo.InvariantCulture)+";");
        }
        this.Lines("SET foreign_key_checks=0;","DELETE q FROM "+target+" AS q"+same+" WHERE m."+ruleColumn+" IN ("+updates+");","INSERT INTO "+target+" ("+list+") SELECT "+list+" FROM "+rows+";","SET foreign_key_checks="+keyChecks+";");
    }

    // ---- MERGE ----
    private Action Merge(NativeProcedureMerge merge){
        if(merge.Schema.Length==0){throw new NotSupportedException("手続きの中だけの表への MERGE は、まだ MySQL の形で書けません。 "+merge.Table);}
        if(merge.Rules.Any(static rule=>rule.Action=="Insert"&&rule.Columns.IsEmpty)){throw new NotSupportedException("列を書かずに行を足す MERGE は、まだ MySQL の形で書けません。 "+merge.Table);}
        if(merge.Rules.Any(static rule=>rule.Action!="Update")){this.RefuseSelfReference(merge.Schema,merge.Table);}
        // 相手の行は1回だけ読む。
        var rows=this.Limited(new(merge.Source,[]));
        var found=this.types.Query(rows.Source);
        string[] names=[..found.Keys];
        rows=rows with{Items=[..names.Select(static name=>new NativeColumnExpression(name))]};
        SqlTypeDescriptor[] types=[..names.Select(name=>found[name] is{} type?SqlTypeRules.IsNull(type)?SqlTypeRules.Int:type:throw new NotSupportedException("MERGE の相手の列の型が決まりません。 "+name))];
        var select=this.RowsSql(rows,types,[..types.Select(static _=>"")],(expression,text,type)=>this.ConvertValue(expression,text,this.types.Get(expression),type),limits:false);
        var source=this.WorkRelation(FormattableString.Invariant($"@@source{this.staged+1}"));
        // 長い文字の列をいくつも並べると、1行の大きさの上限を超える。
        this.mirrors[source]="CREATE TEMPORARY TABLE "+source+" ("+string.Join(",",names.Select((name,index)=>this.Quote(name)+" "+MySqlSchemaScript.ColumnType(SqlTypeRules.IsString(types[index])&&types[index].Length>255?types[index] with{Length=-1}:types[index])))
            +") ENGINE=InnoDB DEFAULT CHARACTER SET utf8mb4;";
        for(var index=0;index<names.Length;index++){
            this.types.Variables[ItemVariable(names[index])]=types[index];
            this.parameters[ItemVariable(names[index])]="s."+this.Quote(names[index]);
        }
        var on=ReadItem(merge.On);
        NativeMergeRule[] rules=[..merge.Rules.Select(static rule=>rule with{Test=rule.Test is{} test?ReadItem(test):null,Values=[..rule.Values.Select(ReadItem)]})];
        this.TableRow(merge.Schema,merge.Table,[on,..rules.Select(static rule=>rule.Test).OfType<NativeExpression>(),..rules.SelectMany(static rule=>rule.Values)]);
        var (matches,target)=(this.Expression(on,"q"),this.Relation(merge.Schema,merge.Table));
        var written=new List<StagedRule>();
        for(var index=0;index<rules.Length;index++){
            var rule=rules[index];
            // 同じ種類の決まりは、先に書いた物から1つだけが当たる。
            string[] tests=[..rules.Take(index).Where(earlier=>earlier.Row==rule.Row&&earlier.Item==rule.Item&&earlier.Test is not null).Select(earlier=>"("+this.Expression(earlier.Test!,"q")+") IS NOT TRUE"),
                ..rule.Test is{} test?["("+this.Expression(test,"q")+")"]:Array.Empty<string>()];
            string[] filters=[..rule switch{{Row:false}=>["NOT EXISTS(SELECT 1 FROM "+target+" AS q WHERE "+matches+")"],{Item:false}=>["NOT EXISTS(SELECT 1 FROM "+source+" AS s WHERE "+matches+")"],_=>Array.Empty<string>()},..tests];
            written.Add(new(rule.Action,rule.Columns,[..rule.Values.Select((value,at)=>this.Stored(value,this.Expression(value,"q"),this.ColumnType(merge.Schema,merge.Table,rule.Columns[at])))],
                rule switch{{Row:false}=>" FROM "+source+" AS s",{Item:false}=>" FROM "+target+" AS q",_=>" FROM "+target+" AS q JOIN "+source+" AS s ON "+matches}+(filters.Length==0?"":" WHERE "+string.Join(" AND ",filters))));
        }
        return this.Staged(merge.Schema,merge.Table,written,()=>this.Lines("DELETE FROM "+source+";",
            "INSERT "+(rows.Source.RecursiveCte is{} cte?RecursionLimit(cte):"")+"INTO "+source+" ("+this.ColumnList(names)+") "+select+";"),repeats:rules.Any(static rule=>rule is{Row:true,Item:true}),
            replaces:keys=>this.ReplacesKeys(merge,on,rules,keys));
    }
    // 足す行のキーが、突き合わせに使った値そのものなら、同じキーの行は元の表に無い。
    private bool ReplacesKeys(NativeProcedureMerge merge,NativeExpression on,NativeMergeRule[] rules,string[] keys){
        return rules.Where(static rule=>rule.Action=="Insert").Any(rule=>!OnlyKeys(on,rule));

        bool OnlyKeys(NativeExpression expression,NativeMergeRule rule)=>expression switch{
            NativeBinaryExpression{Operator:"&&"} both=>OnlyKeys(both.Left,rule)&&OnlyKeys(both.Right,rule),
            NativeBinaryExpression{Operator:"==" or "="} equal=>Inserted(equal.Left,equal.Right,rule)||Inserted(equal.Right,equal.Left,rule),
            _=>false
        };
        bool Inserted(NativeExpression column,NativeExpression value,NativeMergeRule rule)=>column is NativeColumnExpression{OuterDepth:0} found&&keys.Contains(found.Name)
            &&rule.Columns.IndexOf(found.Name) is>=0 and var at&&rule.Values[at] is NativeParameterExpression item&&item==value&&this.types.Get(item) is var type&&this.ColumnType(merge.Schema,merge.Table,found.Name) is var stored&&type.Name==stored.Name&&type.Scale==stored.Scale;
    }
    private static string ItemVariable(string column)=>"@@item."+column;
    // 相手の行の列は、型の決まった変数として読む。
    private static NativeExpression ReadItem(NativeExpression expression)=>expression switch{
        NativeSqlOperator{Operator:NativeProcedureMerge.Item,Operands:[NativeConstantExpression{Value:string column}]}=>new NativeParameterExpression(ItemVariable(column)),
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
