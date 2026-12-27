using System.Collections.Immutable;
using System.Globalization;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.Compilation;

/// <summary>製品によって、書けるかどうかが違う形。</summary>
internal enum SqlFeature{Rollup,Join,SetOperation,Limit,SqlAggregate,ScalarCall}

/// <summary>
/// 意味の並びを、1つの製品の SQL に書く。1つの定義ごとに新しく作る(書いている途中の状態を持つため)。
/// ここには、どの製品でも同じ組み立て方だけを置く。書けない形は <see cref="NotSupportedException"/> で断る。
/// </summary>
internal abstract class SqlWriter{
    /// <param name="types">列と関数の SQL の型。式の型が要る製品だけが使う。</param>
    internal static SqlWriter Create(SqlVendor vendor,NativeTypeSource? types=null)=>vendor switch{
        SqlVendor.SqlServer=>new SqlServer.SqlServerWriter(source:types),
        SqlVendor.MySql=>new MySql.MySqlWriter(types),
        SqlVendor.PostgreSql=>new PostgreSql.PostgreSqlWriter(types??new(null,new("","",[],[]))),
        SqlVendor.Oracle=>new Oracle.OracleWriter(types??new(null,new("","",[],[]))),
        _=>throw new ArgumentOutOfRangeException(nameof(vendor))
    };

    internal abstract string Quote(string name);
    internal abstract string Relation(string schema,string name);
    internal abstract string Type(string type,int? capacity=null);
    internal abstract string Literal(object? value);
    /// <summary>表より先に作るスキーマの文。要らない製品では無し。</summary>
    internal virtual IEnumerable<string> Schemas(IEnumerable<string> names)=>[];
    /// <summary>statements より先に実行する文。書いた文の中で使う補助の物を作る。</summary>
    internal virtual IReadOnlyList<string> Prerequisites(IEnumerable<string> statements)=>[];
    /// <summary>書いた手続きが使う表の型と、その作成文。手続きより先に作る。</summary>
    internal virtual IReadOnlyList<(string Schema,string Sql)> TableTypes=>[];
    /// <summary>ビュー・関数・手続きの定義。製品によっては、1つの定義が複数の文になる。queries は同じ DB の定義の全部。</summary>
    internal virtual IReadOnlyList<string> Object(NativeQueryDefinition definition,IEnumerable<NativeQueryDefinition> queries){
        if(SqlServer.SqlServerWriter.Dedicated(definition,queries) is not null||definition.TableFunction is not null){
            throw new NotSupportedException("SQL Server にしか無い機能を使うため、ほかの製品の SQL には書けません。");
        }
        return this.Routine(definition,this.SelectOf(definition));
    }
    /// <summary>1つの問い合わせでできた定義の、その問い合わせ。文を1つずつ実行する定義では空。</summary>
    internal virtual string SelectOf(NativeQueryDefinition definition)=>definition.ProcedurePrints.IsDefault&&definition.ProcedureStatements.IsDefault?this.Query(definition.Query):"";
    internal abstract IReadOnlyList<string> Routine(NativeQueryDefinition definition,string select);
    internal abstract IReadOnlyList<string> Scalar(NativeScalarFunction function);
    private protected abstract bool Supports(SqlFeature feature);
    private protected abstract string Parameter(string name);
    /// <summary>先頭の行だけを取る書き方。SELECT のすぐ後ろに書く文と、最後に書く文。</summary>
    private protected abstract (string Before,string After) RowLimit(string count,bool percent);
    private protected abstract string Conversion(NativeSqlConversion conversion,string? qualifier);
    private protected abstract string Operator(NativeSqlOperator expression,string? qualifier);
    /// <summary>PostgreSQL の文の流れとしてだけ読めた関数と手続きは、PostgreSQL の書き手だけが書ける。</summary>
    internal void RequireForm(NativePlpgsql? program){
        if(program is{IsOnlyForm:true}&&!this.WritesPostgreSql){
            throw new NotSupportedException((program.Reason is{} reason?reason+" ":"")+"この本体の文(エラーを受ける区間、行の繰り返し、結果の行を足す文など)は、PostgreSQL の文としてだけ読めます。この製品では、同じ動きになるとは限りません。");
        }
    }
    /// <summary>PostgreSQL の決まりで計算する関数を書けるか。</summary>
    private protected virtual bool WritesPostgreSql=>false;
    /// <summary>decimal(38,19) の掛け算を、途中で小数の桁を減らさずに計算するか。</summary>
    private protected virtual bool WritesOpenMultiply=>false;
    /// <summary>文字の比べ方の決まりを、比べる両側へ付ける。書けない決まりは断る。</summary>
    private protected abstract void Compare(NativeBinaryExpression binary,ref string left,ref string right);
    /// <summary>
    /// datetime と datetime2 の比較を、値をそのまま比べる製品で書いてよいことを確かめる。
    /// SQL Server の datetime は 1/300 秒ごとで、.003 と見える値は .00333… として datetime2 と比べる。ほかの製品には、見えたとおりの値しか無い。
    /// </summary>
    private protected static void RequireSameDigits(NativeExpression left,SqlTypeDescriptor first,NativeExpression right,SqlTypeDescriptor second){
        if((first.Name,second.Name) is ("datetime","datetime2") or ("datetime2","datetime")&&!Steady(left)&&!Steady(right)){
            throw new NotSupportedException("datetime と datetime2 の比較は、桁の扱いが違うため書けません。");
        }

        // 1/100 秒の倍数との前後は、見えない桁があっても変わらない。現在の日時は、読むたびに変わるので、見えない桁に意味が無い。
        static bool Steady(NativeExpression expression)=>expression switch{
            NativeSqlConversion{Operand:NativeConstantExpression{Value:string text}}=>DateTime.TryParseExact(text,["yyyyMMdd","yyyy-MM-dd","yyyy-MM-ddTHH:mm:ss.FFFFFFF"],CultureInfo.InvariantCulture,DateTimeStyles.None,out var moment)
                &&moment.Ticks%(TimeSpan.TicksPerMillisecond*10)==0,
            NativeSqlOperator{Operator:"GetDate"}=>true,
            NativeSqlOperator{Operator:"Function",Operands:[NativeConstantExpression{Value:string name},..]}=>name is "GETDATE" or "GETUTCDATE" or "CURRENT_TIMESTAMP" or "SYSDATETIME" or "SYSUTCDATETIME",
            _=>false
        };
    }
    /// <summary>等しい・等しくないの比較を、1つの演算子では書けないときの書き方。無ければ null。</summary>
    private protected virtual string? Equal(NativeBinaryExpression binary,string left,string right)=>null;
    /// <summary>問い合わせを書き始める。</summary>
    private protected virtual void Enter(NativeQuery query){}
    /// <summary>手続きが1行ずつ使う行を書き始める。</summary>
    private protected virtual void Enter(NativeProcedureRows rows){}
    /// <summary>空白や大文字・小文字も含めて、同じ文字かどうか。どちらも NULL ではない。</summary>
    private protected abstract string SameText(string left,string right);
    /// <summary>並べ替えと射影を、入れ子にしない1つの SELECT に書くか。</summary>
    private protected virtual bool FlattensSelect=>true;
    private protected virtual string As(string alias)=>" AS "+alias;
    /// <summary>NULL を一番小さい値として並べるために、足りない指定。</summary>
    private protected virtual string NullOrder(bool descending)=>"";
    private protected virtual string CountFunction(bool big)=>"COUNT";
    private protected virtual string AggregateFunction(string function)=>function;
    /// <summary>集約。operand は集める値で、行を数えるときは無い。text はその書き方。</summary>
    private protected virtual string Aggregate(string function,NativeExpression? operand,string text,bool distinct)=>function+"("+(distinct?"DISTINCT ":"")+text+")"+this.Over;
    /// <summary>集約の関数の後ろに書く OVER。OVER の無い集約では空。</summary>
    private protected string Over{get;private set;}="";
    /// <summary>OVER を使う関数。</summary>
    private protected virtual string Window(NativeWindowFunction window,string? qualifier){
        var over=" OVER ("+string.Join(" ",new[]{
            window.Partition.IsEmpty?"":"PARTITION BY "+string.Join(",",window.Partition.Select(key=>this.PartitionKey(key,qualifier))),
            window.Order.IsEmpty?"":"ORDER BY "+string.Join(",",window.Order.Select(key=>this.OrderKey(key.Expression,qualifier)+(key.Descending?" DESC":"")+this.NullOrder(key.Descending))),
            window.Frame switch{
                // 範囲を書かなければ、組の最初から、今の行と同じ順位の行まで。
                null or{Rows:false,First:null,Last:0}=>"",
                {} frame=>(frame.Rows?"ROWS":"RANGE")+" BETWEEN "+Edge(frame.First,"UNBOUNDED PRECEDING")+" AND "+Edge(frame.Last,"UNBOUNDED FOLLOWING")
            }
        }.Where(static part=>part.Length!=0))+")";
        string Operand(int index)=>this.Expression(window.Operands[index],qualifier);
        switch(window.Function){
            case "ROW_NUMBER" or "RANK" or "DENSE_RANK":return window.Function+"()"+over;
            case "LAG" or "LEAD":{
                var missing=Peeled(window.Operands[1]) is NativeConstantExpression{Value:null}?null:this.WindowDefault(window,Operand(1));
                return window.Function+"("+Operand(0)+(window.Offset==1&&missing is null?"":","+window.Offset.ToString(CultureInfo.InvariantCulture))+(missing is null?"":","+missing)+")"+over;
            }
            case "COUNT" or "COUNT_BIG" or "SUM" or "AVG" or "MIN" or "MAX":{
                var text=window.Operands.IsEmpty?"*":Operand(0);
                this.Over=over;
                try{return this.Aggregate(this.AggregateFunction(window.Function),window.Operands.FirstOrDefault(),text,distinct:false);}finally{this.Over="";}
            }
            default:throw new NotSupportedException("OVER を使う関数を解決できません。 "+window.Function);
        }

        static NativeExpression Peeled(NativeExpression value){
            while(value is NativeSqlConversion conversion){value=conversion.Operand;}
            return value;
        }
        static string Edge(int? edge,string end)=>edge switch{null=>end,0=>"CURRENT ROW",<0 and var before=>(-(long)before).ToString(CultureInfo.InvariantCulture)+" PRECEDING",
            {} after=>after.ToString(CultureInfo.InvariantCulture)+" FOLLOWING"};
    }
    /// <summary>LAG と LEAD で、読む行が無いときの値。</summary>
    private protected virtual string WindowDefault(NativeWindowFunction window,string text)=>text;
    /// <summary>OVER で組に分けるキー。</summary>
    private protected virtual string PartitionKey(NativeExpression key,string? qualifier)=>this.Expression(key,qualifier);
    /// <summary>選ぶ列の値の仕上げ。text は、その式の書き方。</summary>
    private protected virtual string Item(NativeExpression expression,string text)=>text;
    /// <summary>結合のキーが等しいという条件。</summary>
    private protected virtual string KeyEquals(NativeJoinKey key,string left,string right)=>left+" = "+right;
    /// <summary>GROUP BY に書くキー。</summary>
    private protected virtual string GroupKey(NativeExpression key)=>this.Expression(key);
    /// <summary>ROLLUP の中に書くキー。</summary>
    private protected virtual string RollupKey(NativeExpression key)=>this.GroupKey(key);
    /// <summary>まとめた結果(射影と HAVING)の式。</summary>
    private protected virtual string GroupValue(NativeExpression expression,NativeGroup? group)=>this.Expression(GroupProjection(expression,group));
    /// <summary>並べ替えのキー。向きは含めない。</summary>
    private protected virtual string OrderKey(NativeExpression expression,string? qualifier=null)=>this.Expression(expression,qualifier);
    /// <summary>最後に付ける並べ替え。</summary>
    private protected virtual string Ordered(string sql,string[] columns,IReadOnlyList<NativeOrdering> orders)=>sql+this.Order(orders);
    /// <summary>重複を除く指定を、SELECT に続けて書けず、外側に分けて書くか。</summary>
    private protected virtual bool SeparatesDistinct(NativeDistinct distinct)=>false;
    private protected virtual string Distinct(NativeDistinct distinct,string sql,string[] columns)=>"SELECT DISTINCT "+this.ColumnList(columns)+" FROM ("+sql+")"+this.As(this.RowAlias("q"));
    private protected virtual string SetOperation(NativeSetOperation set,string left,string right,string[] columns)=>left+set.Operator switch{
        "Union"=>" UNION ","Concat"=>" UNION ALL ","Intersect"=>" INTERSECT ","Except"=>" EXCEPT ",
        _=>throw new NotSupportedException("集合演算を解決できません。")
    }+right;
    private protected virtual string SystemTime(NativeExpression time)=>throw new NotSupportedException("FOR SYSTEM_TIME AS OF は SQL Server の OWNER 手続きでのみ復元できます。");
    private protected virtual (string Sql,string[] Columns) XmlApply(string sql,string[] columns,ImmutableArray<NativeQueryStage> stages,ref int index)=>
        throw new NotSupportedException("この XML APPLY は SQL に復元できません。");

    private readonly List<string> outerRows=[];
    // 外側の行の列に、表ごとの別名を付けているときの、列の書き方。
    private readonly List<Dictionary<string,string>?> outerColumns=[];
    private protected Dictionary<string,string>? appliedColumns;
    private protected string RecursiveCteName=>this.Quote("__seamless_cte");
    // 表の列は必ず囲み文字を付けて書くので、別名の後ろを見れば、その行を読むかが分かる。
    private protected bool ReadsRow(string sql,string row)=>sql.Contains(row+"."+this.Quote("x")[..1],StringComparison.Ordinal);
    // 表を読まない SELECT の仮の行(列は Value だけ)を読むか。列の名前に付ける AS は除く。
    private bool ReadsSingleton(string sql){
        var column=this.Quote("Value");
        for(var index=sql.IndexOf(column,StringComparison.Ordinal);index>=0;index=sql.IndexOf(column,index+1,StringComparison.Ordinal)){
            if(!sql.AsSpan(0,index).EndsWith("AS ",StringComparison.Ordinal)){return true;}
        }
        return false;
    }
    private protected string RowAlias(string name)=>this.outerRows.Count==0?name:name+this.outerRows.Count.ToString(CultureInfo.InvariantCulture);
    private protected string ColumnList(IEnumerable<string> columns)=>string.Join(",",columns.Select(this.Quote));
    internal string Query(NativeQuery query)=>this.Query(query,out _);
    private protected string Query(NativeQuery query,out string[] columns){
        this.Enter(query);
        string sql;
        // 表を読む部分から射影までは、入れ子にしない1つの SELECT に書く。後ろの並べ替えなどは、その外側に付ける。
        var done=query.Stages.Length;
        while(done>0&&query.Stages[done-1] is NativeOrder or NativeTake or NativeLimit or NativeSetOperation or NativeAggregate){done--;}
        if(this.Flat(query,out columns) is{} whole){return whole;}
        // 重複を除く集合演算の前では、重複を除かなくてよい。
        var inner=done>0&&done<query.Stages.Length&&query.Stages[done] is NativeSetOperation{Operator:not "Concat"}&&query.Stages[done-1] is NativeDistinct?done-1:done;
        var flat=done<query.Stages.Length&&query.VisibleResultColumns is null?this.Flat(query with{Stages=query.Stages[..inner]},out columns):null;
        if(flat is null){done=0;}
        if(flat is not null){sql=flat;}
        else if(query.Singleton is{} singleton){
            columns=["Value"];
            sql="SELECT "+this.Literal(singleton)+" AS "+this.Quote("Value");
        }else if(!query.RecursiveSourceColumns.IsDefault){
            columns=query.RecursiveSourceColumns.ToArray();
            sql="SELECT "+this.ColumnList(columns)+" FROM "+this.RecursiveCteName;
        }else if(query.Table is{} table){
            columns=table.Columns.Select(static column=>column.Name).ToArray();
            sql="SELECT "+this.ColumnList(columns)+" FROM "+this.Relation(table.Schema,table.Name);
            if(query.SystemTimeAsOf is{} asOf){
                sql+=this.SystemTime(asOf);
            }
        }else{
            throw new NotSupportedException("SQL の問い合わせ元を解決できません。");
        }
        var orders=new List<NativeOrdering>();
        var row=this.RowAlias("q");
        NativeGroup? grouping=null;
        var having="";
        for(var index=done;index<query.Stages.Length;index++){
            var stage=query.Stages[index];
            if(grouping is not null&&stage is not(NativeSelect or NativeFilter)){
                throw new NotSupportedException("グループ化とその結果の射影の間に未対応の演算があります。");
            }
            switch(stage){
                case NativeFilter filter when grouping is not null:
                    having+=(having.Length==0?" HAVING ":" AND ")+this.GroupValue(filter.Predicate,grouping);
                    break;
                case NativeFilter filter:sql="SELECT "+this.ColumnList(columns)+" FROM ("+sql+")"+this.As(row)+" WHERE "+this.Expression(filter.Predicate);break;
                case NativeSelect select:
                    if(orders.Any(o=>o.Expression is not NativeColumnExpression c||!select.Columns.Any(p=>p.Name==c.Name&&p.Expression==c))){throw new NotSupportedException("Projection removes an ordering key; order-preserving projection is not implemented.");}
                    sql="SELECT "+string.Join(",",select.Columns.Select(c=>this.Item(c.Expression,this.GroupValue(c.Expression,grouping))+" AS "+this.Quote(c.Name)))+" FROM ("+sql+")"+this.As(row);
                    if(grouping is not null){
                        var keys=string.Join(",",grouping.Keys.Select(key=>grouping.Rollup?this.RollupKey(key):this.GroupKey(key)));
                        if(grouping.Rollup&&!this.Supports(SqlFeature.Rollup)){throw new NotSupportedException("ROLLUP の SQL Server 以外への変換は未対応です。");}
                        sql+=" GROUP BY "+(grouping.Rollup?"ROLLUP ("+keys+")":keys);
                        sql+=having;
                        having="";
                        grouping=null;
                    }
                    break;
                case NativeGroup group:
                    if(orders.Count!=0){throw new NotSupportedException("順序付きのグループ化は書き出せません。");}
                    grouping=group;
                    break;
                case NativeJoin join:
                    if(!this.Supports(SqlFeature.Join)||orders.Count!=0||join.Right.Stages.Any(static stage=>stage is NativeOrder)){
                        throw new NotSupportedException("順序付き結合は書き出せません。");
                    }
                    var rhs=this.Query(join.Right,out var rightColumns);
                    var leftColumns=columns;
                    var leftAlias=this.RowAlias("l");
                    var rightAlias=this.RowAlias("r");
                    var projection=leftColumns.Select(column=>leftAlias+"."+this.Quote(column)+" AS "+this.Quote("Item1."+column))
                        .Concat(rightColumns.Select(column=>rightAlias+"."+this.Quote(column)+" AS "+this.Quote("Item2."+column)));
                    var predicate=join.Keys.Select(key=>this.KeyEquals(key,this.Expression(key.Left,leftAlias),this.Expression(key.Right,rightAlias)));
                    var conditions=predicate.ToList();
                    if(join.On is{} extra){
                        var enclosing=this.appliedColumns;
                        this.appliedColumns=leftColumns.Select(column=>KeyValuePair.Create("Item1."+column,leftAlias+"."+this.Quote(column)))
                            .Concat(rightColumns.Select(column=>KeyValuePair.Create("Item2."+column,rightAlias+"."+this.Quote(column)))).ToDictionary(StringComparer.Ordinal);
                        try{conditions.Add(this.Expression(extra));}finally{this.appliedColumns=enclosing;}
                    }
                    var joinType=conditions.Count==0?" CROSS JOIN ":join.IsLeft?" LEFT JOIN ":" INNER JOIN ";
                    var on=conditions.Count==0?"":" ON "+string.Join(" AND ",conditions);
                    sql="SELECT "+string.Join(",",projection)+" FROM ("+sql+")"+this.As(leftAlias)+joinType+"("+rhs+")"+this.As(rightAlias)+on;
                    columns=leftColumns.Select(static column=>"Item1."+column).Concat(rightColumns.Select(static column=>"Item2."+column)).ToArray();
                    break;
                case NativeXmlApply:
                    if(orders.Count!=0){throw new NotSupportedException("この XML APPLY は SQL に復元できません。");}
                    (sql,columns)=this.XmlApply(sql,columns,query.Stages,ref index);
                    break;
                case NativeSetOperation set:
                    if(!this.Supports(SqlFeature.SetOperation)||orders.Count!=0||set.Right.Stages.Any(static stage=>stage is NativeOrder)){
                        throw new NotSupportedException("順序付きの集合演算は書き出せません。");
                    }
                    var other=set.Operator!="Concat"&&set.Right.Stages.LastOrDefault() is NativeDistinct?set.Right with{Stages=set.Right.Stages[..^1]}:set.Right;
                    var right=this.Query(other,out var rhsColumns);
                    if(!columns.SequenceEqual(rhsColumns,StringComparer.Ordinal)){
                        throw new NotSupportedException("集合演算の出力列が一致しません。");
                    }
                    if(this.EndsWithLimit(query.Stages[..index])){sql=Alone(sql,columns);}
                    // 集合演算は、括弧が無いと左から順に(INTERSECT は先に)計算される。
                    if(this.EndsWithLimit(other.Stages)||other.Stages.LastOrDefault() is NativeSetOperation nested&&(nested.Operator!=set.Operator||set.Operator=="Except")){right=Alone(right,columns);}
                    sql=this.SetOperation(set,sql,right,columns);

                    string Alone(string part,string[] names)=>"SELECT "+this.ColumnList(names)+" FROM ("+part+")"+this.As(row);
                    // 最後の演算なら、そのまま結果になる。
                    if(index<query.Stages.Length-1||query.VisibleResultColumns is not null){sql="SELECT "+this.ColumnList(columns)+" FROM ("+sql+")"+this.As(row);}
                    break;
                case NativeOrder order:
                    if(!order.ThenBy){orders.Clear();}else if(orders.Count==0){throw new NotSupportedException("ThenBy requires an ordering.");}
                    orders.Add(order.Ordering);break;
                case NativeTake take:
                    if(orders.Count==0){throw new NotSupportedException("Take requires an explicit ordering for reproducible SQL selection.");}
                    var selected=this.ColumnList(columns);
                    var taken=this.RowLimit(take.Count.ToString(CultureInfo.InvariantCulture),percent:false);
                    sql="SELECT "+taken.Before+selected+" FROM ("+sql+")"+this.As(row)+this.Order(orders)+taken.After;
                    sql="SELECT "+selected+" FROM ("+sql+")"+this.As("limited");
                    break;
                case NativeLimit limit:
                    if(!this.Supports(SqlFeature.Limit)||orders.Count!=0){throw new NotSupportedException("先頭の行だけを取る指定は、この形では書き出せません。");}
                    var kept=this.RowLimit(this.Expression(limit.Count),limit.Percent);
                    sql="SELECT "+kept.Before+this.ColumnList(columns)+" FROM ("+sql+")"+this.As(row)+this.Order(limit.Order)+kept.After;
                    break;
                case NativeDistinct distinct:
                    if(orders.Count>0){throw new NotSupportedException("Distinct over an ordered sequence requires a stable-distinct implementation.");}
                    sql=this.Distinct(distinct,sql,columns);break;
                case NativeAggregate aggregate:
                    var operand="*";if(aggregate.Expression is not null){operand=this.Expression(aggregate.Expression);}
                    var operation=aggregate.Operator.ToUpperInvariant();
                    if(operation is "COUNT" or "LONGCOUNT"){
                        if(aggregate.Expression is not null){throw new NotSupportedException("Count predicates require a preceding filter.");}
                        operation=this.CountFunction(aggregate.Operator=="LongCount");
                    }else if(operation is "SQLAVG" or "SQLMIN" or "SQLMAX" or "SQLSUM"&&this.Supports(SqlFeature.SqlAggregate)&&aggregate.Expression is not null){
                        operation=operation[3..];
                    }
                    else if(operation is not "SUM"){throw new NotSupportedException("The empty-sequence and numeric semantics for "+aggregate.Operator+" are not implemented.");}
                    var value=this.Aggregate(operation,aggregate.Expression,operand,distinct:false);
                    if(aggregate.Operator.Equals("Sum",StringComparison.OrdinalIgnoreCase)){value="COALESCE("+value+",0)";}
                    sql="SELECT "+value+" AS "+this.Quote("Value")+" FROM ("+sql+")"+this.As(row);orders.Clear();break;
                default:throw new NotSupportedException("Unknown native query stage.");
            }
            if(stage is NativeSelect selectStage){columns=selectStage.Columns.Select(static column=>column.Name).ToArray();}
            if(stage is NativeAggregate){columns=["Value"];}
        }
        if(grouping is not null){throw new NotSupportedException("グループ化の結果の射影がありません。");}
        if(query.VisibleResultColumns is{} count&&count<columns.Length){
            columns=columns[..count];
            sql="SELECT "+this.ColumnList(columns)+" FROM ("+sql+")"+this.As(row);
        }
        return this.Ordered(sql,columns,orders);
    }
    // 先頭の行だけを取る指定が最後に書かれて、集合演算の相手や全体にも効いてしまうか。
    private bool EndsWithLimit(ImmutableArray<NativeQueryStage> stages){
        var end=stages.Length;
        if(end>0&&stages[end-1] is NativeSelect){end--;}
        return end>0&&stages[end-1] is NativeLimit limit&&(!limit.Order.IsEmpty||this.RowLimit("1",limit.Percent).After.Length!=0);
    }
    private protected string? Flat(NativeQuery query,out string[] columns){
        columns=[];
        var stages=query.Stages;
        if(!this.FlattensSelect||query.SystemTimeAsOf is not null||query.RecursiveCte is not null||!query.RecursiveSourceColumns.IsDefault||query.VisibleResultColumns is not null
            ||stages.Any(static stage=>stage is NativeXmlApply)){return null;}
        var end=stages.Length;
        var distinct=end>0&&stages[end-1] is NativeDistinct;
        if(distinct){end--;}
        var select=end>0?stages[end-1] as NativeSelect:null;
        if(select is not null){end--;}
        // 集約と OVER は、先頭だけを取った後の行を見る。1つの SELECT に書くと、集約した後の行から先頭を取ってしまう。
        var aggregates=select is not null&&select.Columns.Any(static column=>PublishedSqlObjects.HasAggregate(column.Expression)||PublishedSqlObjects.HasWindow(column.Expression));
        var limit=end>0&&!distinct&&!aggregates?stages[end-1] as NativeLimit:null;
        if(limit is not null){end--;}
        var last=end;
        while(last>0&&stages[last-1] is NativeFilter){last--;}
        var group=select is not null&&limit is null&&last>0?stages[last-1] as NativeGroup:null;
        var having=group is null?[]:stages[last..end];
        if(group is not null){end=last-1;}
        var start=end;
        while(start>0&&stages[start-1] is NativeFilter or NativeJoin){start--;}
        var source=query with{Stages=stages[..start]};
        if(start==stages.Length||source.Stages.Any(static stage=>stage is NativeOrder)){return null;}
        var enclosing=this.appliedColumns;
        try{
            var row=this.RowAlias("q");
            var filters=new List<string>();
            string from;
            string[] names;
            var singleton=false;
            if(this.Joined(query with{Stages=stages[..end]},filters) is{} joined){(from,names)=(" FROM "+joined,[..this.appliedColumns!.Keys]);}
            else{
                this.appliedColumns=null;
                filters.Clear();
                if(stages[start..end].Any(static stage=>stage is NativeJoin)){return null;}
                singleton=source is{Singleton:not null,Stages.IsEmpty:true};
                if(source is{Table:{} table,Stages.IsEmpty:true}){(from,names)=(" FROM "+this.Relation(table.Schema,table.Name),table.Columns.Select(static column=>column.Name).ToArray());}
                else{from=" FROM ("+this.Query(source,out names)+")";}
                filters.AddRange(stages[start..end].Cast<NativeFilter>().Select(filter=>this.Expression(filter.Predicate)));
            }
            var items=(select is null?names.Select(static name=>new NativeProjection(name,new NativeColumnExpression(name))):select.Columns)
                .Select(column=>(column.Name,column.Expression,Value:column.Expression is NativeColumnExpression{OuterDepth:0},Raw:this.GroupValue(column.Expression,group)))
                .Select(item=>(item.Name,item.Value,item.Raw,Text:this.Item(item.Expression,item.Raw))).ToArray();
            // 同じ名前の列をそのまま返すときは、名前を付けない。
            var list=string.Join(",",items.Select(item=>item.Value&&(item.Text==this.Quote(item.Name)||item.Text.EndsWith("."+this.Quote(item.Name),StringComparison.Ordinal))
                ?item.Text:item.Text+" AS "+this.Quote(item.Name)));
            var tail=filters.Count==0?"":" WHERE "+string.Join(" AND ",filters);
            if(group is not null){
                var keys=string.Join(",",group.Keys.Select(key=>group.Rollup?this.RollupKey(key):this.GroupKey(key)));
                // まとめたキーが全部出ていれば、同じ行は2つ出ない。
                if(!group.Rollup&&group.Keys.All(key=>this.GroupValue(key,group) is var text&&items.Any(item=>item.Raw==text))){distinct=false;}
                tail+=" GROUP BY "+(group.Rollup?"ROLLUP ("+keys+")":keys);
                if(!having.IsEmpty){tail+=" HAVING "+string.Join(" AND ",having.Cast<NativeFilter>().Select(filter=>this.GroupValue(filter.Predicate,group)));}
            }
            var (before,after)=("","");
            if(limit is not null){
                (before,after)=this.RowLimit(this.Expression(limit.Count),limit.Percent);
                // 名前だけを書くと、同じ名前の結果の列の方で並ぶ。
                if(!limit.Order.IsEmpty){tail+=" ORDER BY "+string.Join(",",limit.Order.Select(key=>this.OrderKey(key.Expression,this.appliedColumns is null?row:null)+(key.Descending?" DESC":"")+this.NullOrder(key.Descending)));}
            }
            // 表を読まない SELECT は、値が仮の行を見ていなければ、FROM が要らない。
            if(singleton&&select is not null&&group is null&&!this.ReadsSingleton(list+tail)){from="";}
            // 表の別名は、副問い合わせや並べ替えが見るときと、入れ子の SELECT だけに要る。
            else if(this.appliedColumns is null&&(from.EndsWith(')')||this.ReadsRow(list+tail,row))){from+=this.As(row);}
            columns=items.Select(static item=>item.Name).ToArray();
            var separate=distinct&&this.SeparatesDistinct((NativeDistinct)stages[^1]);
            var sql="SELECT "+(distinct&&!separate?"DISTINCT ":"")+before+list+from+tail+after;
            return separate?this.Distinct((NativeDistinct)stages[^1],sql,columns):sql;
        }finally{this.appliedColumns=enclosing;}
    }
    private static NativeExpression GroupProjection(NativeExpression expression,NativeGroup? group){
        if(group is not null){
            foreach(var key in group.Keys){
                if(key is NativeSqlOperator{Operator:"GroupCollation",Operands:[var operand,_]}&&operand==expression){return key;}
            }
        }
        return expression;
    }
    private protected string Order(IEnumerable<NativeOrdering>orders){
        var items=orders.Select(o=>{var direction=" ASC";if(o.Descending){direction=" DESC";}return this.OrderKey(o.Expression)+direction+this.NullOrder(o.Descending);}).ToArray();
        if(items.Length==0){return "";}return " ORDER BY "+string.Join(",",items);
    }
    private protected string Where(NativeExpression? predicate)=>predicate is null?"":" WHERE "+this.Expression(predicate);
    // 行ごとの値と、その行を読む FROM・WHERE・ORDER BY。names は結果の列の名前で、代入や書き込みでは空。
    private protected (string[] Items,string From) Rows(NativeProcedureRows rows,string[] names){
        this.Enter(rows);
        var source=rows.Source;
        var enclosing=this.appliedColumns;
        try{
            var filters=new List<string>();
            string from;
            if(this.Joined(source,filters) is{} joined){
                from=" FROM "+joined;
            }else{
                this.appliedColumns=null;
                filters.Clear();
                from=" FROM ("+this.Query(source)+")"+this.As("q");
                if(source.SystemTimeAsOf is null&&source.RecursiveCte is null&&source.RecursiveSourceColumns.IsDefault&&source.Stages.All(static stage=>stage is NativeFilter)){
                    var predicates=source.Stages.OfType<NativeFilter>().Select(filter=>this.Expression(filter.Predicate)).ToArray();
                    // 表を読まない SELECT は、値が仮の行を見ていなければ、FROM が要らない。
                    if(source.Table is not null||source.Singleton.HasValue&&!rows.Items.Select(item=>this.Expression(item)).Concat(predicates)
                        .Any(this.ReadsSingleton)){
                        from=source.Table is{} table?" FROM "+this.Relation(table.Schema,table.Name)+this.As("q"):"";
                        filters.AddRange(predicates);
                    }
                }
            }
            var items=rows.Items.Select(item=>this.Expression(item)).ToArray();
            if(filters.Count!=0){from+=" WHERE "+string.Join(" AND ",filters);}
            if(rows.Order.IsEmpty){return(items,from);}
            return(items,from+" ORDER BY "+string.Join(",",rows.Order.Select(key=>Key(key.Column)+(key.Descending?" DESC":"")+this.NullOrder(key.Descending))));

            // 列の名前だけを書くと、同じ名前の結果の列の方で並ぶ。結果の列は結果の名前で、ほかは表の別名を付けて書く。
            string Key(int index)=>index>=names.Length?this.Expression(rows.Items[index],this.appliedColumns is null?"q":null)
                :names[index].Length!=0&&names.Count(name=>name.Equals(names[index],StringComparison.OrdinalIgnoreCase))==1?this.Quote(names[index])
                :(index+1).ToString(CultureInfo.InvariantCulture);
        }finally{this.appliedColumns=enclosing;}
    }
    /// <summary>表の結合を、入れ子にせずに書く。列の書き方は <see cref="appliedColumns"/> に入れる。この形で書けなければ null。</summary>
    private protected string? Joined(NativeQuery source,List<string> filters){
        var start=source.Stages.Length;
        while(start>0&&source.Stages[start-1] is NativeFilter or NativeJoin){start--;}
        if(!source.Stages.Skip(start).Any(static stage=>stage is NativeJoin)){return null;}
        var tables=0;
        if(Leaf(source with{Stages=source.Stages[..start]}) is not{} first){return null;}
        var (text,columns)=first;
        foreach(var stage in source.Stages.Skip(start)){
            this.appliedColumns=columns;
            if(stage is not NativeJoin join){
                filters.Add(this.Expression(((NativeFilter)stage).Predicate));
                continue;
            }
            var lefts=join.Keys.Select(key=>this.Expression(key.Left)).ToArray();
            var end=join.Right.Stages.Length;
            while(end>0&&join.Right.Stages[end-1] is NativeFilter){end--;}
            if(Leaf(join.Right with{Stages=join.Right.Stages[..end]}) is not{} right){return null;}
            this.appliedColumns=right.Columns;
            var conditions=join.Keys.Select((key,index)=>this.KeyEquals(key,lefts[index],this.Expression(key.Right))).ToList();
            // 外部結合では、右側の絞り込みを WHERE に出すと、相手の無い行まで消える。
            (join.IsLeft?conditions:filters).AddRange(join.Right.Stages.Skip(end).Cast<NativeFilter>().Select(filter=>this.Expression(filter.Predicate)));
            if(join.On is{} extra){
                this.appliedColumns=Paired(columns,right.Columns);
                conditions.Add(this.Expression(extra));
            }
            if(join.IsLeft&&conditions.Count==0){return null;}
            text+=(join.IsLeft?" LEFT JOIN ":conditions.Count==0?" CROSS JOIN ":" INNER JOIN ")+right.Text+(conditions.Count==0?"":" ON "+string.Join(" AND ",conditions));
            columns=Paired(columns,right.Columns);
        }
        this.appliedColumns=columns;
        return text;

        static Dictionary<string,string> Paired(Dictionary<string,string> first,Dictionary<string,string> second)=>first.Select(static pair=>KeyValuePair.Create("Item1."+pair.Key,pair.Value))
            .Concat(second.Select(static pair=>KeyValuePair.Create("Item2."+pair.Key,pair.Value))).ToDictionary(StringComparer.Ordinal);

        (string Text,Dictionary<string,string> Columns)? Leaf(NativeQuery query){
            if(query.RecursiveCte is not null||!query.RecursiveSourceColumns.IsDefault||query.VisibleResultColumns is not null||query.Stages.Any(static stage=>stage is NativeOrder)){return null;}
            this.appliedColumns=null;
            var alias=this.RowAlias("t"+(++tables).ToString(CultureInfo.InvariantCulture)+(this.outerRows.Count==0?"":"_"));
            string text;
            IEnumerable<string> names;
            if(query is{Table:{} table,SystemTimeAsOf:null,Stages.IsEmpty:true}){(text,names)=(this.Relation(table.Schema,table.Name),table.Columns.Select(static column=>column.Name));}
            else{
                text="("+this.Query(query,out var read)+")";
                names=read;
            }
            return(text+this.As(alias),names.ToDictionary(static name=>name,name=>alias+"."+this.Quote(name),StringComparer.Ordinal));
        }
    }
    /// <summary>ビューの定義。並べ替えの付いたビューは断る。</summary>
    private protected string View(string name,NativeQueryDefinition definition,string select)=>
        definition.Query.Stages.Any(static stage=>stage is NativeOrder)?throw new NotSupportedException("ビューの行順序を保証できません。"):"CREATE VIEW "+name+" AS "+select+";";
    private protected virtual string Expression(NativeExpression expression,string? qualifier=null){
        switch(expression){
            case NativeColumnExpression column:
                if(column.OuterDepth==0&&qualifier is null&&this.appliedColumns?.TryGetValue(column.Name,out var applied)==true){return applied;}
                if(column.OuterDepth!=0){
                    if(column.OuterDepth<1||column.OuterDepth>this.outerRows.Count){
                        throw new NotSupportedException("相関副問い合わせの外側の行を SQL で参照できません。");
                    }
                    if(this.outerColumns[^column.OuterDepth]?.TryGetValue(column.Name,out var outer)==true){return outer;}
                    qualifier=this.outerRows[^column.OuterDepth];
                }
                return (qualifier is null?"":qualifier+".")+this.Quote(column.Name);
            case NativeParameterExpression parameter:
                return this.Parameter(parameter.Name);
            case NativeConstantExpression constant:return this.Literal(constant.Value);
            case NativeUnaryExpression unary:
                var operation=unary.Operator;if(operation=="!"){operation="NOT ";}
                var unaryText=this.Expression(unary.Operand,qualifier);
                // -- は注釈になるので、負の数の前には空白を置く。
                return "("+operation+(operation=="-"&&unaryText.StartsWith('-')?" ":"")+unaryText+")";
            case NativeBinaryExpression binary:return this.Binary(binary,qualifier);
            case NativeGroupedAggregate grouped:
                var function=grouped.Function is "COUNT" or "COUNT_BIG" or "SUM" or "AVG" or "MIN" or "MAX"?grouped.Function
                    :throw new NotSupportedException("集約関数を解決できません。");
                var operand=grouped.Operand is{} value?this.Expression(value,qualifier):"*";
                return this.Aggregate(this.AggregateFunction(function),grouped.Operand,operand,grouped.IsDistinct);
            case NativeWindowFunction window:return this.Window(window,qualifier);
            case NativeSqlConversion conversion:return this.Conversion(conversion,qualifier);
            case NativeSqlOperator sqlOperator:
                if(!this.WritesPostgreSql&&sqlOperator.Operator.StartsWith(NativeSqlOperator.PostgreSql,StringComparison.Ordinal)){
                    throw new NotSupportedException("PostgreSQL の決まりで計算する関数です。この製品では、同じ答えになるとは限りません。 "+sqlOperator.Operator);
                }
                if(!this.WritesOpenMultiply&&sqlOperator.Operator==NativeSqlOperator.OpenMultiply){
                    throw new NotSupportedException("桁の決まりの無い数(decimal(38,19))の掛け算は、この製品では小数の桁が丸められます。SqlArithmetic.Fit で残す桁を書いてください。");
                }
                return this.Operator(sqlOperator,qualifier);
            case NativeScalarQuery scalar:
                this.outerRows.Add(qualifier??this.RowAlias("q"));
                var enclosing=this.appliedColumns;
                this.outerColumns.Add(enclosing);
                this.appliedColumns=null;
                try{return "("+this.Query(scalar.Query)+")";}finally{
                    this.appliedColumns=enclosing;
                    this.outerColumns.RemoveAt(this.outerColumns.Count-1);
                    this.outerRows.RemoveAt(this.outerRows.Count-1);
                }
            case NativeScalarCall call when this.Supports(SqlFeature.ScalarCall):
                return this.Relation(call.Schema,call.Name)+"("+string.Join(",",call.Arguments.Select(argument=>this.Expression(argument,qualifier)))+")";
            default:throw new NotSupportedException("Unknown native expression.");
        }
    }
    private protected string Binary(NativeBinaryExpression binary,string? qualifier){
        var left=this.Expression(binary.Left,qualifier);var right=this.Expression(binary.Right,qualifier);
        if(this.Equal(binary,left,right) is{} compared){return compared;}
        this.Compare(binary,ref left,ref right);
        if(!binary.UsesSqlNullSemantics&&(binary.Left is NativeConstantExpression{Value:null}||binary.Right is NativeConstantExpression{Value:null})){
            var operand=left;if(binary.Left is NativeConstantExpression{Value:null}){operand=right;}
            if(binary.Operator=="=="){return "("+operand+" IS NULL)";}if(binary.Operator=="!="){return "("+operand+" IS NOT NULL)";}
        }
        if(binary.OrdinalText){
            var same=this.SameText(left,right);
            var equal="(("+left+" IS NULL AND "+right+" IS NULL) OR ("+left+" IS NOT NULL AND "+right+" IS NOT NULL AND "+same+"))";
            if(binary.Operator=="!="){return "(NOT "+equal+")";}return equal;
        }
        if(binary.Operator is "+" or "-" or "*" or "/"){throw new NotSupportedException("Native arithmetic overflow and division semantics require a backend implementation.");}
        var operation=binary.Operator switch{"=="=>"=","!="=>"<>","&&"=>"AND","||"=>"OR",_=>binary.Operator};
        return "("+left+" "+operation+" "+right+")";
    }
}
