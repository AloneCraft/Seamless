using Microsoft.SqlServer.TransactSql.ScriptDom;
namespace Seamless.Database.SqlTranslation;
/// <summary>
/// 構文木(ScriptDom)を、目録の列と型へ解決した中間表現(Bound*)にする。
/// 対応しない構文は <see cref="TranslationUnsupportedException"/> で、その位置と構文名を伝える。
/// </summary>
internal sealed partial class SqlBinder(TranslationCatalog catalog,string xmlNamespaces="",IReadOnlyDictionary<string,BoundExpression>? variables=null,bool useDefaultSession=true,
    IReadOnlyDictionary<string,BoundExpression>? procedureFunctions=null,bool useDefaultCalendarSettings=false,bool useAuthenticatedRoutineSession=false){
    private readonly TranslationCatalog catalog=catalog;
    private readonly IReadOnlyDictionary<string,BoundExpression>? variables=variables;
    private readonly bool useDefaultSession=useDefaultSession;
    private readonly bool useDefaultCalendarSettings=useDefaultCalendarSettings;
    private readonly bool useAuthenticatedRoutineSession=useAuthenticatedRoutineSession;
    internal bool AllowSqlServerRestoreAsOf{get;init;}
    /// <summary>副問い合わせや派生表の中の TOP、変数や割合の TOP を訳すか。</summary>
    internal bool AllowTop{get;init;}
    /// <summary>OUTPUT で読む inserted の列。ここに無い列は、更新前の値のまま。null なら OUTPUT の外。</summary>
    internal IReadOnlyDictionary<string,(ScalarExpression Value,SqlTypeDescriptor Type)>? WrittenColumns{get;set;}
    /// <summary>時刻の関数に渡す、いまの文の状態を表す式。null なら、時刻の関数は既定の設定で読む。</summary>
    internal string? StatementSession{get;init;}
    /// <summary>手続きの中だけの表を、@ か # の付いた名前から探す。使えない名前なら例外にする。</summary>
    internal Func<string,TableReference,(CatalogRelation Relation,string Source)>? WorkTable{get;init;}
    /// <summary>手続きの NEXT VALUE FOR を式にする。null なら使えない。</summary>
    internal Func<NextValueForExpression,BoundExpression>? Sequence{get;init;}
    private CatalogRelation? recursiveRelation;
    private string? recursiveSource;
    // WITH で付けた名前と、いま見える数。再帰の名前は、自分より前の名前からは見えない。
    private IList<CommonTableExpression> named=[];
    private int visible;
    private int recursiveIndex=-1;
    /// <summary>WITH XMLNAMESPACES を XQuery の先頭の宣言にしたもの。xml のメソッドの XQuery の前に足す。</summary>
    private readonly string xmlNamespaces=xmlNamespaces;
    public List<TranslationDiagnostic> Warnings{get;}=[];
    // ---- 問い合わせ ----
    public BoundQuery BindQuery(QueryExpression query,BoundScope? outer,bool allowSetOrderBy=false){
        switch(query){
            case QuerySpecification specification:
                return this.BindSpecification(specification,outer);
            case QueryParenthesisExpression parenthesis:
                return this.BindQuery(parenthesis.QueryExpression,outer);
            case BinaryQueryExpression binary:{
                if(binary.OrderByClause is not null&&!allowSetOrderBy||binary.OffsetClause is not null||binary.ForClause is not null){
                    throw Unsupported(binary,"SQLT030","集合演算の ORDER BY・OFFSET");
                }
                var left=this.BindQuery(binary.FirstQueryExpression,outer);
                var right=this.BindQuery(binary.SecondQueryExpression,outer);
                if(left.Items.Count!=right.Items.Count){
                    throw Unsupported(binary,"SQLT031","列の数が違う集合演算");
                }
                var operation=binary.BinaryQueryExpressionType switch{
                    BinaryQueryExpressionType.Union=>SetOperation.Union,
                    BinaryQueryExpressionType.Intersect=>SetOperation.Intersect,
                    BinaryQueryExpressionType.Except=>SetOperation.Except,
                    _=>throw Unsupported(binary,"SQLT032",binary.BinaryQueryExpressionType.ToString())
                };
                return new BoundSetQuery(left,right,operation,binary.All);
            }
            default:
                throw Unsupported(query,"SQLT001",query.GetType().Name);
        }
    }
    internal (BoundQuery Query,(int Column,bool Descending)[] Order,int ResultColumns,int? Top) BindProcedureResult(QueryExpression query){
        QuerySpecification? wrapper=null;
        if(query is QuerySpecification{TopRowFilter:null,UniqueRowFilter:not UniqueRowFilter.Distinct,
            WhereClause:null,GroupByClause:null,HavingClause:null,WindowClause:null,OffsetClause:null,ForClause:null,
            OrderByClause:{} outerOrder,FromClause.TableReferences:[QueryDerivedTable{Columns.Count:0,
                QueryExpression:QuerySpecification{TopRowFilter:not null,OrderByClause:{} innerOrder} limited}]}
            outer&&SameOrder(outerOrder,innerOrder)){
            query=limited;
            wrapper=outer;
        }
        int? top=null;
        BoundTop? limitedRows=null;
        if(this.AllowTop&&query is QuerySpecification{TopRowFilter:{} rows} limitedQuery
            &&(rows.Percent||Unwrap(rows.Expression) is not IntegerLiteral constant||!int.TryParse(constant.Value,out _))){
            CheckTop(limitedQuery);
            limitedRows=this.BindTop(rows,null);
        }else if(query is QuerySpecification{TopRowFilter:{} filter}){
            var limit=Unwrap(filter.Expression);
            if(query.OrderByClause is null&&!this.AllowTop||filter.Percent||filter.WithTies||
                limit is not IntegerLiteral literal||!int.TryParse(literal.Value,out var count)||count<0){
                throw Unsupported(filter,"SQLT033","ORDER BY 付きの整数定数 TOP");
            }
            top=count;
        }
        var bound=query is QuerySpecification specification
            ?this.Unify(this.BindSpecification(specification,null,allowOrderBy:true,allowRollup:true,allowTop:top.HasValue||limitedRows is not null))
            :this.Unify(this.BindQuery(query,null,allowSetOrderBy:true));
        var resultColumns=bound.Items.Count;
        if(wrapper is not null&&wrapper.SelectElements is not [SelectStarExpression{Qualifier:null}]
            &&(wrapper.SelectElements.Count!=resultColumns||wrapper.SelectElements.Where((column,index)=>column is not
                SelectScalarExpression{ColumnName:null,Expression:ColumnReferenceExpression{MultiPartIdentifier.Identifiers:[var name]}}
                ||name.Value!=bound.Items[index].Name).Any())){
            throw Unsupported(wrapper,"SQLT033","TOP の派生表から列を変更して投影する SELECT");
        }
        if(limitedRows is not null){((BoundSelect)bound).Top=limitedRows;}
        if(query.OrderByClause is not{} order){return(this.SettleWindows(bound,query),[],resultColumns,top);}
        var keys=order.OrderByElements.Select(element=>{
            var column=FindColumn(element.Expression);
            var type=bound.Items[column].Expression.Type;
            if(SqlTypeRules.IsString(type)&&type.Collation is{} collation&&!Query.SqlValues.IsSupportedCollation(collation)){
                throw Unsupported(element,"SQLT030",$"ORDER BY の照合順序 {collation}");
            }
            return(column,element.SortOrder==SortOrder.Descending);
        }).ToArray();
        if(limitedRows is not null){((BoundSelect)bound).Top=limitedRows with{Order=[..keys.Select(key=>(bound.Items[key.column].Expression,key.Item2))]};}
        return(this.SettleWindows(bound,query),keys,resultColumns,top);

        int FindColumn(ScalarExpression expression){
            if(expression is PrimaryExpression{Collation:not null}){throw Unsupported(expression,"SQLT030","結果の並べ替えの COLLATE");}
            if(expression is IntegerLiteral ordinal&&int.TryParse(ordinal.Value,out var number)&&number>=1&&number<=resultColumns){
                return number-1;
            }
            if(expression is ColumnReferenceExpression{MultiPartIdentifier.Identifiers:[var alias]}){
                var collation=SqlServer.Functions.SqlCollation.Get(this.catalog.DatabaseCollation);
                var named=Enumerable.Range(0,resultColumns).Where(index=>collation.Compare(bound.Items[index].Name,alias.Value)==0).Take(2).ToArray();
                if(named is [var only]){return only;}
                if(named.Length>1){throw Unsupported(expression,"SQLT030","ORDER BY の列名が曖昧");}
            }
            if(bound is not BoundSelect select||query is not QuerySpecification original){
                throw Unsupported(expression,"SQLT030","集合演算の結果列にない ORDER BY");
            }
            var column=expression is ColumnReferenceExpression?this.BindScalar(expression,select.Scope,false) as BoundColumn:null;
            if(column is not null){
                for(var index=0;index<select.Items.Count;index++){
                    if(select.Items[index].Expression==column){return index;}
                }
            }
            if(original.SelectElements.Count==resultColumns){
                var generator=new Sql170ScriptGenerator();
                generator.GenerateScript(expression,out var orderedExpression);
                for(var index=0;index<original.SelectElements.Count;index++){
                    if(original.SelectElements[index] is not SelectScalarExpression item){continue;}
                    generator.GenerateScript(item.Expression,out var projectedExpression);
                    if(orderedExpression==projectedExpression){return index;}
                }
            }
            if(!select.Distinct&&!select.HasAggregates&&select.GroupBy.Count==0){
                var key=column??this.WithWindows(select.Scope,()=>this.BindScalar(expression,select.Scope,false));
                var suffix=select.Items.Count;
                string name;
                do{name="__seamless_order_"+(suffix++).ToString(global::System.Globalization.CultureInfo.InvariantCulture);}
                while(select.Items.Any(item=>string.Equals(item.Name,name,StringComparison.OrdinalIgnoreCase)));
                select.SelectItems.Add(new(name,key));
                return select.Items.Count-1;
            }
            throw Unsupported(expression,"SQLT030","結果列にない ORDER BY");
        }
        static bool SameOrder(OrderByClause outer,OrderByClause inner){
            var generator=new Sql170ScriptGenerator();
            generator.GenerateScript(outer,out var first);
            generator.GenerateScript(inner,out var second);
            return first==second;
        }
    }
    internal (BoundSelect Anchor,BoundSelect Step,SqlTypeDescriptor[] Types) BindRecursiveCte(CommonTableExpression cte,string input,string output){
        if(cte.QueryExpression is not BinaryQueryExpression{BinaryQueryExpressionType:BinaryQueryExpressionType.Union,All:true,
            OrderByClause:null,OffsetClause:null,ForClause:null,FirstQueryExpression:QuerySpecification anchor,SecondQueryExpression:QuerySpecification step}){
            throw Unsupported(cte,"SQLT004","再帰 CTE の UNION ALL");
        }
        var anchorReferences=new CteReferenceCounter(cte.ExpressionName.Value);
        anchor.Accept(anchorReferences);
        if(anchorReferences.Count!=0){throw Unsupported(anchor,"SQLT004","再帰 CTE の開始項の自己参照");}
        var references=new CteReferenceCounter(cte.ExpressionName.Value);
        step.Accept(references);
        if(references.Count!=1||references.HasOuterJoin){throw Unsupported(step,"SQLT004","再帰項の自己参照または外部結合");}
        var start=this.BindSpecification(anchor,null);
        var items=start.Items;
        var names=cte.Columns.Count==0?items.Select(item=>item.Name).ToArray():cte.Columns.Select(column=>column.Value).ToArray();
        if(names.Length!=items.Count||names.Any(string.IsNullOrEmpty)||names.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=items.Count){
            throw Unsupported(cte,"SQLT004","再帰 CTE の列名");
        }
        SqlTypeDescriptor[] types=[..items.Select(item=>SqlTypeRules.IsNull(item.Expression.Type)?SqlTypeRules.Int:item.Expression.Type)];
        this.Retype(start,[..types]);
        this.recursiveRelation=new("",cte.ExpressionName.Value,"",CSharpEmitter.TupleType(types),[..names.Select((name,index)=>new CatalogColumn(name,$"Item{index+1}",types[index],true))]){InternalValues=true};
        foreach(var (column,index) in this.recursiveRelation.Columns.Select(static (column,index)=>(column,index))){
            if(SqlTypeRules.IsString(column.Type)){this.derivedLabels[column]=this.Label(start,index);}
        }
        this.recursiveSource=input;
        this.visible=this.recursiveIndex+1;
        var recursive=this.BindSpecification(step,null);
        if(recursive.Distinct||recursive.HasAggregates||recursive.GroupBy.Count!=0||recursive.Having is not null
            ||!BoundTree.RowsUnder(recursive.From).Any(row=>row.LocalSource==input&&!row.Nullable)
            ||recursive.Items.Any(static item=>BoundTree.Windows(item.Expression).Any())
            ||!recursive.Items.Select(item=>item.Expression.Type).SequenceEqual(types)){
            throw Unsupported(step,"SQLT004","再帰項の列型、結合、集約または OVER");
        }
        this.recursiveSource=output;
        return(start,recursive,types);
    }
    // ---- WITH で付けた名前 ----
    /// <summary>
    /// 1つの文の間だけ、WITH の名前を使えるようにする。再帰でない名前は、使う場所ごとに派生表として読む。
    /// 自分自身を使う名前があれば、その開始項と再帰項を返す。
    /// </summary>
    internal NamedRecursion? UseNames(WithCtesAndXmlNamespaces with,Func<string,string> variable){
        this.ForgetNames();
        if(with.XmlNamespaces is not null||with.ChangeTrackingContext is not null){throw Unsupported(with,"SQLT004","WITH XMLNAMESPACES・CHANGE_TRACKING_CONTEXT");}
        this.named=with.CommonTableExpressions;
        NamedRecursion? recursion=null;
        for(var index=0;index<this.named.Count;index++){
            var references=new CteReferenceCounter(this.named[index].ExpressionName.Value);
            this.named[index].QueryExpression.Accept(references);
            if(references.Count==0){continue;}
            if(recursion is not null){throw Unsupported(this.named[index],"SQLT004","1つの WITH に再帰が2つ以上ある形");}
            var (input,output)=(variable("frontier"),variable("rows"));
            (this.recursiveIndex,this.visible)=(index,index);
            var (anchor,step,types)=this.BindRecursiveCte(this.named[index],input,output);
            recursion=new(anchor,step,types,input,output);
        }
        this.visible=this.named.Count;
        return recursion;
    }
    internal void ForgetNames(){
        this.named=[];
        this.visible=0;
        this.recursiveIndex=-1;
        this.recursiveRelation=null;
        this.recursiveSource=null;
    }
    /// <summary>いま見える WITH の名前の番号。無ければ -1。</summary>
    internal int NamedQuery(SchemaObjectName name){
        if(name.Identifiers.Count!=1){return -1;}
        for(var index=this.visible-1;index>=0;index--){
            if(string.Equals(this.named[index].ExpressionName.Value,name.BaseIdentifier.Value,StringComparison.OrdinalIgnoreCase)){return index;}
        }
        return -1;
    }
    internal CommonTableExpression? NamedDefinition(SchemaObjectName name)=>this.NamedQuery(name) is>=0 and var index?this.named[index]:null;
    private BoundFrom BindNamedQuery(NamedTableReference reference,int index,BoundScope scope){
        if(reference.TemporalClause is not null||reference.TableSampleClause is not null){throw Unsupported(reference,"SQLT004","WITH の名前に付けた FOR SYSTEM_TIME・TABLESAMPLE");}
        var definition=this.named[index];
        var before=this.visible;
        // 中の問い合わせからは、前に書いた名前だけが見える。
        this.visible=index;
        try{
            var query=this.Unify(this.BindQuery(definition.QueryExpression,null),false);
            var names=definition.Columns.Count==0?null:definition.Columns.Select(static column=>column.Value).ToList();
            return this.Derived(query,reference.Alias?.Value??definition.ExpressionName.Value,names,scope,reference);
        }finally{this.visible=before;}
    }
    private sealed class CteReferenceCounter(string name):TSqlFragmentVisitor{
        public int Count{get;private set;}
        public bool HasOuterJoin{get;private set;}
        public override void ExplicitVisit(NamedTableReference node){
            var target=node.SchemaObject;
            if(target.Identifiers.Count==1&&string.Equals(target.BaseIdentifier.Value,name,StringComparison.OrdinalIgnoreCase)){this.Count++;}
        }
        public override void ExplicitVisit(QualifiedJoin node){
            if(node.QualifiedJoinType!=QualifiedJoinType.Inner){this.HasOuterJoin=true;}
            base.ExplicitVisit(node);
        }
    }
    private static ScalarExpression Unwrap(ScalarExpression expression){
        while(expression is ParenthesisExpression parenthesis){expression=parenthesis.Expression;}
        return expression;
    }
    private static void CheckTop(QuerySpecification query){
        if(query.TopRowFilter.WithTies){throw Unsupported(query.TopRowFilter,"SQLT033","TOP … WITH TIES");}
        if(query.GroupByClause is not null||query.HavingClause is not null||query.UniqueRowFilter==UniqueRowFilter.Distinct){
            throw Unsupported(query.TopRowFilter,"SQLT033","GROUP BY・DISTINCT と一緒の TOP");
        }
    }
    private BoundTop BindTop(TopRowFilter filter,BoundScope? outer)=>
        new(this.Convert(this.BindScalar(filter.Expression,new BoundScope(outer),false),filter.Percent?SqlTypeRules.Float:SqlTypeRules.BigInt,filter),filter.Percent,[]);
    private BoundSelect BindSpecification(QuerySpecification query,BoundScope? outer,bool allowOrderBy=false,bool allowRollup=false,bool allowTop=false){
        BoundTop? top=null;
        if(query.TopRowFilter is not null&&!allowTop){
            if(!this.AllowTop){throw Unsupported(query.TopRowFilter,"SQLT033","TOP");}
            CheckTop(query);
            top=this.BindTop(query.TopRowFilter,outer);
        }
        if(!allowOrderBy&&top is null&&query.OrderByClause is not null||query.OffsetClause is not null){
            throw Unsupported(query,"SQLT030","ORDER BY・OFFSET");
        }
        if(query.ForClause is not null){
            throw Unsupported(query.ForClause,"SQLT034","FOR XML・FOR JSON");
        }
        if(query.WindowClause is not null){throw Unsupported(query.WindowClause,"SQLT091","WINDOW 句。OVER の中に直接書けば変換できる");}
        var scope=new BoundScope(outer);
        BoundFrom? from=null;
        var joins=new List<(BoundJoinFrom Join,BooleanExpression Condition)>();
        foreach(var reference in query.FromClause?.TableReferences??[]){
            var next=this.BindTableReference(reference,scope,joins);
            if(from is null){
                from=next;
            }else{
                from=new BoundJoinFrom(from,next,JoinKind.Cross);
            }
        }
        from??=new BoundUnitFrom();
        BoundTree.AssignPaths(from,[],false);
        // 結合の条件は、FROM の表をすべて範囲に加えてから束縛する。
        foreach(var (join,condition) in joins){
            join.Condition=this.BindBoolean(condition,scope,false);
        }
        var select=new BoundSelect(scope,from){Distinct=query.UniqueRowFilter==UniqueRowFilter.Distinct};
        if(query.WhereClause is{} where){
            if(where.Cursor is not null){
                throw Unsupported(where,"SQLT036","WHERE CURRENT OF");
            }
            select.Where=BoundTree.PushDownJoinConditions(this.BindBoolean(where.SearchCondition,scope,false),from,scope);
        }
        if(query.GroupByClause is{} groupBy){
            if(groupBy.All||groupBy.GroupByOption is not (GroupByOption.None or GroupByOption.Rollup)){
                throw Unsupported(groupBy,"SQLT037","GROUP BY ALL・ROLLUP・CUBE");
            }
            var rollup=groupBy.GroupByOption==GroupByOption.Rollup;
            var specifications=groupBy.GroupingSpecifications;
            if(groupBy.GroupByOption==GroupByOption.None&&specifications is [RollupGroupingSpecification grouping]){
                rollup=true;
                specifications=grouping.Arguments;
            }
            foreach(var specification in specifications){
                if(specification is not ExpressionGroupingSpecification expression){
                    throw Unsupported(specification,"SQLT037",specification.GetType().Name);
                }
                var key=this.BindScalar(expression.Expression,scope,false);
                this.CollationOf(expression,key);
                select.GroupBy.Add(key);
            }
            if(rollup){
                if(!allowRollup){throw Unsupported(groupBy,"SQLT037","ROLLUP のビュー・副問い合わせへの変換");}
                if(select.GroupBy.Count==0||select.GroupBy.Any(static key=>key is not BoundColumn)||select.GroupBy.Distinct().Count()!=select.GroupBy.Count){
                    throw Unsupported(groupBy,"SQLT037","ROLLUP には互いに異なる列を指定してください。");
                }
                if(query.UniqueRowFilter==UniqueRowFilter.Distinct||query.HavingClause is not null){
                    throw Unsupported(groupBy,"SQLT037","ROLLUP と DISTINCT・HAVING の組み合わせ");
                }
                scope.RollupKeys=select.GroupBy;
            }
        }
        var aggregateAllowed=true;
        foreach(var element in query.SelectElements){
            switch(element){
                case SelectStarExpression star:
                    foreach(var row in this.StarRows(star,scope)){
                        foreach(var column in row.Relation.Columns){
                            select.SelectItems.Add(new(column.Name,new BoundColumn(row,column)));
                        }
                    }
                    break;
                case SelectScalarExpression scalar:{
                    var bound=this.WithWindows(scope,()=>this.BindScalar(scalar.Expression,scope,aggregateAllowed));
                    var name=scalar.ColumnName?.Value;
                    if(name is null&&scalar.Expression is ColumnReferenceExpression reference){
                        name=reference.MultiPartIdentifier.Identifiers[^1].Value;
                    }
                    if(select.Distinct){this.CollationOf(scalar,bound);}
                    select.SelectItems.Add(new(name??"",bound));
                    break;
                }
                default:
                    throw Unsupported(element,"SQLT001",element.GetType().Name);
            }
        }
        if(query.HavingClause is{} having){
            select.Having=this.BindBoolean(having.SearchCondition,scope,true);
        }
        select.HasAggregates=select.SelectItems.Any(static item=>BoundTree.ContainsAggregate(item.Expression))||select.Having is not null&&BoundTree.ContainsAggregate(select.Having);
        if(select.GroupBy.Count>0||select.HasAggregates){
            // SQL Server の 8120。
            if(BoundTree.Ungrouped(select) is{} item){
                throw new TranslationUnsupportedException("SQLT040",$"列 {item.Name} は集約にも GROUP BY にも含まれていない(本物ではエラー 8120)。",0,0);
            }
        }
        if(top is not null){
            if(select.HasAggregates){throw Unsupported(query,"SQLT033","集約と一緒の TOP");}
            select.Top=top with{Order=[..(query.OrderByClause?.OrderByElements??[]).Select(element=>(OrderKey(element.Expression),element.SortOrder==SortOrder.Descending))]};
        }
        // 並べ替えと行の数が後から決まる問い合わせでは、決まってから整える。
        return allowOrderBy?select:this.SettleWindows(select,query);

        BoundExpression OrderKey(ScalarExpression expression){
            BoundExpression key;
            // 結果の列に付けた名前は、表の列より先に見る。
            if(expression is IntegerLiteral ordinal&&int.TryParse(ordinal.Value,out var number)&&number>=1&&number<=select.SelectItems.Count){key=select.SelectItems[number-1].Expression;}
            else if(expression is ColumnReferenceExpression{Collation:null,MultiPartIdentifier.Identifiers:[var alias]}
                &&select.SelectItems.Where(item=>item.Name.Equals(alias.Value,StringComparison.OrdinalIgnoreCase)).Take(2).ToArray() is [var named]){key=named.Expression;}
            else{key=this.WithWindows(scope,()=>this.BindScalar(expression,scope,false));}
            if(SqlTypeRules.IsString(key.Type)&&key.Type.Collation is{} collation&&!Query.SqlValues.IsSupportedCollation(collation)){
                throw Unsupported(expression,"SQLT030",$"ORDER BY の照合順序 {collation}");
            }
            return key;
        }
    }
    // ---- FROM ----
    private BoundFrom BindTableReference(TableReference reference,BoundScope scope,List<(BoundJoinFrom Join,BooleanExpression Condition)> joins){
        BoundTableFrom Work((CatalogRelation Relation,string Source) table,Identifier? alias){
            var row=new RowBinding(scope,alias?.Value??table.Relation.Name,table.Relation,table.Source);
            scope.Rows.Add(row);
            return new(row);
        }
        switch(reference){
            case VariableTableReference variable when this.WorkTable is{} find:return Work(find(variable.Variable.Name,variable),variable.Alias);
            case NamedTableReference named:{
                var name=named.SchemaObject;
                if(name.ServerIdentifier is not null||name.DatabaseIdentifier is not null){
                    throw Unsupported(named,"SQLT050","別のデータベース・サーバーの表(再現不可。模擬は段階3)");
                }
                if(this.WorkTable is{} temporary&&name.BaseIdentifier.Value.StartsWith('#')){
                    if(named.TemporalClause is not null||named.TableSampleClause is not null){throw Unsupported(named,"SQLT050","一時表のこの指定");}
                    return Work(temporary(name.BaseIdentifier.Value,named),named.Alias);
                }
                var written=this.NamedQuery(name);
                if(written>=0&&written!=this.recursiveIndex){return this.BindNamedQuery(named,written,scope);}
                // NOLOCK などの表のヒントは結果を変えないので読み飛ばす。
                var schema=name.SchemaIdentifier?.Value??this.catalog.DefaultSchema;
                var local=name.Identifiers.Count==1&&this.visible>this.recursiveIndex&&this.recursiveRelation is{} cte&&string.Equals(cte.Name,name.BaseIdentifier.Value,StringComparison.OrdinalIgnoreCase)?cte:null;
                var relation=local??this.catalog.Find(schema,name.BaseIdentifier.Value)
                    ??throw new TranslationUnsupportedException("SQLT051",$"表かビュー {schema}.{name.BaseIdentifier.Value} が目録に無い(本物ではエラー 208)。",named.StartLine,named.StartColumn);
                BoundExpression? asOf=null;
                if(named.TemporalClause is{} temporal){
                    if(!this.AllowSqlServerRestoreAsOf||!relation.HasSystemVersioning||
                        temporal is not {TemporalClauseType:TemporalClauseType.AsOf,StartTime:VariableReference timestamp}){
                        throw Unsupported(temporal,"SQLT132","FOR SYSTEM_TIME の履歴参照");
                    }
                    asOf=this.BindScalar(timestamp,scope,aggregateAllowed:false);
                    if(asOf.Type.Name!="datetime2"){throw Unsupported(timestamp,"SQLT132","AS OF の日時引数は datetime2 が必要です。");}
                }
                var row=new RowBinding(scope,named.Alias?.Value??relation.Name,relation,local is null?null:this.recursiveSource);
                scope.Rows.Add(row);
                return new BoundTableFrom(row){AsOf=asOf};
            }
            case QualifiedJoin join:{
                var left=this.BindTableReference(join.FirstTableReference,scope,joins);
                var right=this.BindTableReference(join.SecondTableReference,scope,joins);
                BoundJoinFrom bound;
                switch(join.QualifiedJoinType){
                    case QualifiedJoinType.Inner:
                        bound=new BoundJoinFrom(left,right,JoinKind.Inner);
                        break;
                    case QualifiedJoinType.LeftOuter:
                        bound=new BoundJoinFrom(left,right,JoinKind.Left);
                        break;
                    case QualifiedJoinType.RightOuter:
                        // 右外部結合は、左右を入れ替えた左外部結合と同じ。
                        bound=new BoundJoinFrom(right,left,JoinKind.Left);
                        break;
                    default:
                        throw Unsupported(join,"SQLT052","FULL JOIN");
                }
                // 結合ヒント(LOOP・HASH など)は結果を変えないので読み飛ばす。
                joins.Add((bound,join.SearchCondition));
                return bound;
            }
            case UnqualifiedJoin unqualified:{
                if(unqualified.UnqualifiedJoinType is UnqualifiedJoinType.CrossApply or UnqualifiedJoinType.OuterApply){
                    return this.BindApply(unqualified,scope,joins);
                }
                if(unqualified.UnqualifiedJoinType!=UnqualifiedJoinType.CrossJoin){
                    throw Unsupported(unqualified,"SQLT053",unqualified.UnqualifiedJoinType.ToString());
                }
                var left=this.BindTableReference(unqualified.FirstTableReference,scope,joins);
                var right=this.BindTableReference(unqualified.SecondTableReference,scope,joins);
                return new BoundJoinFrom(left,right,JoinKind.Cross);
            }
            case QueryDerivedTable derived:{
                // 派生表は、外側の問い合わせの範囲(相関)だけを見る。同じ FROM のほかの表は見えない。
                var query=this.Unify(this.BindQuery(derived.QueryExpression,scope.Outer),false);
                IList<string>? names=null;
                if(derived.Columns.Count>0){
                    names=derived.Columns.Select(static column=>column.Value).ToList();
                }
                return this.Derived(query,derived.Alias?.Value??"",names,scope,derived);
            }
            case InlineDerivedTable values:{
                // VALUES の行は、1行ずつの SELECT を UNION ALL でつないだ物と同じ。列の型のそろえ方も同じ。
                var rows=values.RowValues.Select(static row=>{
                    var query=new QuerySpecification();
                    foreach(var value in row.ColumnValues){query.SelectElements.Add(new SelectScalarExpression{Expression=value});}
                    return (QueryExpression)query;
                }).Aggregate(static (first,second)=>new BinaryQueryExpression{BinaryQueryExpressionType=BinaryQueryExpressionType.Union,All=true,FirstQueryExpression=first,SecondQueryExpression=second});
                return this.Derived(this.Unify(this.BindQuery(rows,scope.Outer),false),values.Alias?.Value??"",[..values.Columns.Select(static column=>column.Value)],scope,values);
            }
            case PivotedTableReference pivot:
                return this.BindPivot(pivot,scope);
            case JoinParenthesisTableReference parenthesis:
                return this.BindTableReference(parenthesis.Join,scope,joins);
            default:
                throw Unsupported(reference,"SQLT054",reference.GetType().Name);
        }
    }
    private IEnumerable<RowBinding> StarRows(SelectStarExpression star,BoundScope scope){
        if(star.Qualifier is null){
            return scope.Rows;
        }
        var alias=star.Qualifier.Identifiers[^1].Value;
        var rows=scope.Rows.Where(row=>row.Alias.Equals(alias,StringComparison.OrdinalIgnoreCase)).ToArray();
        if(rows.Length==0){
            throw new TranslationUnsupportedException("SQLT055",$"別名 {alias} が FROM に無い(本物ではエラー 4104)。",star.StartLine,star.StartColumn);
        }
        return rows;
    }
    // ---- APPLY ----
    /// <summary>
    /// CROSS APPLY・OUTER APPLY。右側は、左の列の xml に対する nodes() だけを扱う(サンプルDBのビューの使い方)。
    /// OUTER APPLY は、節が1つも無い左の行を、右を NULL にして残す。
    /// </summary>
    private BoundFrom BindApply(UnqualifiedJoin apply,BoundScope scope,List<(BoundJoinFrom Join,BooleanExpression Condition)> joins){
        var left=this.BindTableReference(apply.FirstTableReference,scope,joins);
        if(apply.SecondTableReference is not SchemaObjectFunctionTableReference function
            ||!function.SchemaObject.BaseIdentifier.Value.Equals("nodes",StringComparison.OrdinalIgnoreCase)
            ||function.Parameters.Count!=1||function.Parameters[0] is not StringLiteral query||function.Columns.Count!=1){
            throw Unsupported(apply.SecondTableReference,"SQLT059","xml の nodes() でない APPLY");
        }
        // 列の参照は、nodes の前の名前(別名.列 または 列)。
        var parts=new MultiPartIdentifier();
        foreach(var identifier in function.SchemaObject.Identifiers.Take(function.SchemaObject.Identifiers.Count-1)){
            parts.Identifiers.Add(identifier);
        }
        var source=this.ResolveColumn(new ColumnReferenceExpression{MultiPartIdentifier=parts},scope);
        if(source.Type.Name is not("xml" or "xmlnode")){
            throw Unsupported(function,"SQLT059",$"{source.Type.Name} の nodes()");
        }
        var column=new CatalogColumn(function.Columns[0].Value,"Item1",SqlTypeRules.XmlNode,true);
        var relation=new CatalogRelation("",function.Alias?.Value??"",$"",$"global::System.ValueTuple<{SqlTypeRules.ClrType(SqlTypeRules.XmlNode)}>",[column]){InternalValues=true};
        var row=new RowBinding(scope,function.Alias?.Value??"",relation);
        scope.Rows.Add(row);
        var kind=JoinKind.Cross;
        if(apply.UnqualifiedJoinType==UnqualifiedJoinType.OuterApply){
            kind=JoinKind.Left;
        }
        return new BoundJoinFrom(left,new BoundNodesFrom(row,source,this.xmlNamespaces+query.Value),kind);
    }
    // ---- 派生表 ----
    /// <summary>問い合わせを、FROM の1つの表(行は値のタプル)にする。</summary>
    private BoundDerivedFrom Derived(BoundQuery query,string alias,IList<string>? names,BoundScope scope,TSqlFragment at){
        var items=query.Items;
        if(names is not null&&names.Count!=items.Count){
            throw new TranslationUnsupportedException("SQLT056","派生表の列の名前の数が、SELECT の列の数と違う(本物ではエラー 8158)。",at.StartLine,at.StartColumn);
        }
        var types=new List<SqlTypeDescriptor>();
        var columns=new List<CatalogColumn>();
        for(var index=0;index<items.Count;index++){
            var type=items[index].Expression.Type;
            if(SqlTypeRules.IsNull(type)){
                type=SqlTypeRules.Int;
            }
            var name=names?[index]??items[index].Name;
            if(name.Length==0){
                throw new TranslationUnsupportedException("SQLT057",$"派生表の{index+1}番目の列に名前が無い(本物ではエラー 8155)。",at.StartLine,at.StartColumn);
            }
            types.Add(type);
            var column=new CatalogColumn(name,$"Item{index+1}",type,true);
            if(SqlTypeRules.IsString(type)){this.derivedLabels[column]=this.Label(query,index);}
            columns.Add(column);
        }
        var relation=new CatalogRelation("",alias,"",CSharpEmitter.TupleType(types),columns){InternalValues=true};
        var row=new RowBinding(scope,alias,relation);
        scope.Rows.Add(row);
        return new BoundDerivedFrom(row,query,types);
    }
    /// <summary>集合演算の左右の列の型を、共通の型へそろえる。一番外側の問い合わせなら、結果の列の照合順序も確かめる。</summary>
    internal BoundQuery Unify(BoundQuery query,bool outermost=true){
        if(outermost){this.CheckResultCollations(query);}
        if(query is not BoundSetQuery set){
            return query;
        }
        var left=this.Unify(set.Left,false);
        var right=this.Unify(set.Right,false);
        var types=left.Items.Zip(right.Items,static (a,b)=>SqlTypeRules.Common(a.Expression.Type,b.Expression.Type)).ToList();
        for(var index=0;index<types.Count;index++){
            if(!SqlTypeRules.IsString(types[index])){continue;}
            var label=this.Combine([this.Label(left,index),this.Label(right,index)]);
            // UNION ALL は行を比べないので、派生表の中なら、外側で COLLATE を書くまで決まらなくてもよい。
            if(label.Strength==CollationStrength.Conflict&&!set.All){
                throw new TranslationUnsupportedException("SQLT079",$"未対応: 集合演算の{index+1}番目の列の照合順序の競合(本物ではエラー 468)",0,0);
            }
            types[index]=types[index] with{Collation=label.Name??this.catalog.DatabaseCollation};
        }
        return new BoundSetQuery(this.Retype(left,types),this.Retype(right,types),set.Operation,set.All);
    }
    private BoundQuery Retype(BoundQuery query,List<SqlTypeDescriptor> types){
        switch(query){
            case BoundSelect select:
                for(var index=0;index<select.SelectItems.Count;index++){
                    var item=select.SelectItems[index];
                    var value=this.Convert(item.Expression,types[index],new SelectStatement());
                    if(SqlTypeRules.IsString(value.Type)&&value.Type.Collation!=types[index].Collation){
                        // 左右の行を同じ照合順序で比べる。
                        value=new BoundConvert(value,value.Type with{Collation=types[index].Collation},-1);
                    }
                    select.SelectItems[index]=item with{Expression=value};
                }
                return select;
            case BoundSetQuery set:
                return new BoundSetQuery(this.Retype(set.Left,types),this.Retype(set.Right,types),set.Operation,set.All);
            default:
                return query;
        }
    }
    // ---- PIVOT ----
    /// <summary>
    /// PIVOT を、本物と同じ意味の GROUP BY に書き換えて派生表にする。
    /// 元の表の列のうち、集める列と並べ替える列を除いたものでまとめ、IN の値ごとに 集約(CASE WHEN 並べ替える列 = 値 THEN 集める列 END) を列にする。
    /// </summary>
    private BoundDerivedFrom BindPivot(PivotedTableReference pivot,BoundScope scope){
        if(pivot.ValueColumns.Count!=1){
            throw Unsupported(pivot,"SQLT058","列が1つでない PIVOT");
        }
        var inner=new BoundScope(scope.Outer);
        var joins=new List<(BoundJoinFrom Join,BooleanExpression Condition)>();
        var source=this.BindTableReference(pivot.TableReference,inner,joins);
        BoundTree.AssignPaths(source,[],false);
        foreach(var (join,condition) in joins){
            join.Condition=this.BindBoolean(condition,inner,false);
        }
        var select=new BoundSelect(inner,source);
        if(this.ResolveColumn(pivot.PivotColumn,inner) is not BoundColumn pivotColumn||this.ResolveColumn(pivot.ValueColumns[0],inner) is not BoundColumn valueColumn){
            throw Unsupported(pivot,"SQLT058","PIVOT の列");
        }
        foreach(var row in inner.Rows){
            foreach(var column in row.Relation.Columns){
                if(row==pivotColumn.Row&&column==pivotColumn.Column||row==valueColumn.Row&&column==valueColumn.Column){
                    continue;
                }
                var bound=new BoundColumn(row,column);
                select.GroupBy.Add(bound);
                select.SelectItems.Add(new(column.Name,bound));
            }
        }
        var aggregate=pivot.AggregateFunctionIdentifier.Identifiers[^1].Value.ToUpperInvariant();
        foreach(var value in pivot.InColumns){
            var when=this.Compare("Equal",pivotColumn,this.LiteralOf(value.Value,pivotColumn.Type,value),value);
            var @case=new BoundCase([(when,(BoundExpression)valueColumn)],null,valueColumn.Type);
            select.SelectItems.Add(new(value.Value,this.Aggregate(aggregate,@case,false,pivot)));
        }
        select.HasAggregates=true;
        return this.Derived(select,pivot.Alias?.Value??"",null,scope,pivot);
    }
    // PIVOT の IN の値(識別子として書く)を、並べ替える列の型のリテラルにする。
    private BoundExpression LiteralOf(string text,SqlTypeDescriptor type,TSqlFragment at){
        BoundExpression literal;
        if(SqlTypeRules.IsInteger(type)){
            literal=IntegerLiteralOf(text,false);
        }else if(SqlTypeRules.IsNumeric(type)){
            literal=DecimalLiteralOf(text,false);
        }else{
            literal=new BoundLiteral(CSharpNames.String(text),SqlTypeRules.NVarChar(Math.Max(1,text.Length),this.catalog.DatabaseCollation));
        }
        return this.Convert(literal,type,at,0,true);
    }
    internal static TranslationUnsupportedException Unsupported(TSqlFragment fragment,string code,string what)=>new(code,$"未対応: {what}",fragment.StartLine,fragment.StartColumn);
}
/// <summary>WITH の中の、自分自身を使う名前。Input は直前の段の行、Output は全部の行を表す変数。</summary>
internal sealed record NamedRecursion(BoundSelect Anchor,BoundSelect Step,SqlTypeDescriptor[] Types,string Input,string Output);
