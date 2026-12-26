using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Linq;
namespace Seamless.Database.Query;
internal sealed partial class QueryBinder{
    private readonly ISqlCatalog catalog;
    internal bool DiagnoseGroupBy{get;init;}
    internal List<(int Offset,int Length)>? GroupByNodes{get;private set;}
    internal 整数グループ集計校正? 整数グループ集計の校正{get;init;}
    internal 整数存在判定戦略? 存在判定の方式比較{get;init;}
    internal 整数存在判定校正? 整数存在判定の校正{get;init;}
    internal Action<整数存在判定戦略.方式の観測結果>? 存在判定の判断を記録する{get;init;}
    private readonly string database;
    private readonly IReadOnlyList<SqlParameter>parameters;
    private readonly HashSet<SqlObjectName>viewStack;
    private readonly Dictionary<string,string>xmlNamespaces=new(StringComparer.Ordinal);
    private readonly Dictionary<string,BoundQuery>ctes=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<SqlObjectName,RoutineBinding>routineBindings;
    private readonly bool specializeProjection;
    private readonly Func<string,CompiledSqlProjection.ProjectBoundRows>? compileProjectionCode;
    internal QueryBinder(ISqlCatalog catalog,string database,IReadOnlyList<SqlParameter>parameters,HashSet<SqlObjectName>?viewStack=null,Dictionary<SqlObjectName,RoutineBinding>?routineBindings=null,bool specializeProjection=false,
        Func<string,CompiledSqlProjection.ProjectBoundRows>? compileProjectionCode=null){
        this.catalog=catalog;this.database=database;this.parameters=parameters;this.viewStack=viewStack??[];this.routineBindings=routineBindings??[];
        this.specializeProjection=specializeProjection;this.compileProjectionCode=compileProjectionCode;
    }
    internal BoundQuery BindStatement(TSqlStatement statement,bool compileProjection=false,Action<string,string?>? observe=null){
        if(statement is not SelectStatement select){throw Unsupported(statement);}
        if(select.Into is not null||select.On is not null||select.ComputeClauses.Count>0||select.OptimizerHints.Count>0){throw Unsupported(select);}
        if(select.WithCtesAndXmlNamespaces is{} with){
            if(with.ChangeTrackingContext is not null){throw Unsupported(with);}
            if(with.XmlNamespaces is{} namespaces){foreach(var entry in namespaces.XmlNamespacesElements){string prefix="";if(entry is XmlNamespacesAliasElement alias){prefix=alias.Identifier.Value;}else if(entry is not XmlNamespacesDefaultElement){throw Unsupported(entry);}this.xmlNamespaces.Add(prefix,entry.String.Value);}}
            foreach(var cte in with.CommonTableExpressions){var query=this.BindQuery(cte.QueryExpression,[]);if(cte.Columns.Count>0){query=Rename(query,cte.Columns);}this.ctes.Add(cte.ExpressionName.Value,query);}
        }
        return this.BindQuery(select.QueryExpression,[],compileProjection,observe,root:true);
    }
    private BoundQuery BindQuery(QueryExpression expression,IReadOnlyList<BindingColumn>outer,bool compileProjection=false,Action<string,string?>? observe=null,bool root=false){
        if(expression is QueryParenthesisExpression parenthesis){return this.BindQuery(parenthesis.QueryExpression,outer,compileProjection,observe);}
        if(expression is BinaryQueryExpression binary){return this.BindUnion(binary,outer,compileProjection,observe);}
        if(expression is not QuerySpecification query){throw Unsupported(expression);}
        if(query.ForClause is not null){throw Unsupported(query);}
        BoundSource source=new([],(_,_)=>OneRow());
        if(query.FromClause is{} from&&from.TableReferences.Count>0){
            source=this.BindTable(from.TableReferences[0],outer);
            for(var index=1;index<from.TableReferences.Count;index++){
                var right=this.BindTable(from.TableReferences[index],outer);
                var left=source;
                if(query.WhereClause is{} whereJoin){
                    var keys=this.JoinKeys(whereJoin.SearchCondition,left,right,[],localColumnsOnly:true);
                    if(keys.Left.Length>0){
                        // 結合で候補を絞った後も、WHERE 全体はここで得た行に対して評価する。
                        source=new(left.Columns.Concat(right.Columns).ToArray(),
                            (execution,outerRow)=>MergeJoin(execution,outerRow,left,right,keys.Left,keys.Right,static _=>true,false));
                        continue;
                    }
                }
                source=Cross(left,right);
            }
        }
        var 集計の対応付け=new List<AggregateBinding>();
        Func<EvalFrame,bool?>?述語=null;
        if(query.WhereClause is{} 絞り込み条件){
            述語=this.BindBoolean(絞り込み条件.SearchCondition,source.Columns,outer,null);
            source=this.BindEqualityIndex(source,絞り込み条件.SearchCondition,outer);
            if(!compileProjection&&this.存在判定の方式比較 is{} 方式比較&&絞り込み条件.SearchCondition is InPredicate 存在判定&&存在判定.StartOffset==方式比較.述語の位置){
                source=this.整数存在判定を結び付ける(source,存在判定,述語,方式比較);
                述語=null;
            }else if(root&&!compileProjection&&this.整数存在判定の校正 is{} 校正値&&絞り込み条件.SearchCondition is InPredicate 定数一覧
                &&source.存在判定のストア条件と一致するか is not null&&query.TopRowFilter is null&&query.OffsetClause is null&&query.OrderByClause is null
                &&query.GroupByClause is null&&query.HavingClause is null&&query.UniqueRowFilter!=UniqueRowFilter.Distinct
                &&query.SelectElements.All(要素=>要素 is SelectScalarExpression{Expression:ColumnReferenceExpression} or SelectStarExpression)){
                var 自動方式=new 整数存在判定戦略(定数一覧.StartOffset,整数存在判定戦略.方式.Automatic,this.存在判定の判断を記録する){校正値=校正値};
                source=this.整数存在判定を結び付ける(source,定数一覧,述語,自動方式,測定済みストアが必要か:true);
                述語=null;
            }
        }
        var 集計式一覧=new List<BoundScalar>();
        if(query.GroupByClause is{} group){
            if(group.All||group.GroupByOption!=GroupByOption.None){throw Unsupported(group);}
            foreach(var spec in group.GroupingSpecifications){if(spec is not ExpressionGroupingSpecification item){throw Unsupported(spec);}集計式一覧.Add(this.BindScalar(item.Expression,source.Columns,outer,null));}
        }
        var projections=new List<BoundScalar>();var columns=new List<SqlColumn>();
        var windows=new List<SqlWindowGroup>();
        var windowCount=0;
        foreach(var element in query.SelectElements){
            if(element is SelectStarExpression star){
                var qualifier=star.Qualifier?.Identifiers.LastOrDefault()?.Value;
                var count=0;
                for(var index=0;index<source.Columns.Count;index++){var item=source.Columns[index];if(item.Column.IsSqlUnsupported||qualifier is not null&&!Equal(qualifier,item.Qualifier)){continue;}item.MarkRead?.Invoke();var position=index;projections.Add(new(item.Column.Type,item.Column.IsNullable,f=>f.Row[position],item.Column));columns.Add(item.Column with{Ordinal=columns.Count});count++;}
                if(count==0){throw new SqlQueryException("Star qualifier does not resolve.",4104);}
            }else if(element is SelectScalarExpression scalar){
                var value=scalar.Expression is FunctionCall{OverClause:not null} function
                    ?this.BindWindow(function,query.WindowClause,source.Columns,outer,windows,ref windowCount)
                    :this.BindScalar(scalar.Expression,source.Columns,outer,集計の対応付け);
                var name=scalar.ColumnName?.Value??value.Origin?.Name??"";
                projections.Add(value);columns.Add(new(name,value.Type,value.Nullable,value.Origin?.Source,columns.Count){IsComputedFloatingPoint=IsFloating(value.Type)&&value.IsComputedFloatingPoint});
            }else{throw Unsupported(element);}
        }
        Func<EvalFrame,bool?>?having=null;
        if(query.HavingClause is{} havingClause){having=this.BindBoolean(havingClause.SearchCondition,source.Columns,outer,集計の対応付け);}
        var order=new List<(BoundScalar Value,bool Descending)>();
        if(query.OrderByClause is{} orderBy){foreach(var item in orderBy.OrderByElements){
            BoundScalar value;
            if(item.Expression is IntegerLiteral ordinal){var position=int.Parse(ordinal.Value,global::System.Globalization.CultureInfo.InvariantCulture)-1;if(position<0||position>=projections.Count){throw new SqlQueryException("ORDER BY position outside select list.",108);}value=projections[position];}
            else if(item.Expression is ColumnReferenceExpression reference&&reference.MultiPartIdentifier.Identifiers.Count==1&&columns.FindIndex(x=>Equal(x.Name,reference.MultiPartIdentifier.Identifiers[0].Value)) is var aliasIndex&&aliasIndex>=0){value=projections[aliasIndex];}
            else{value=this.BindScalar(item.Expression,source.Columns,outer,集計の対応付け);}
            order.Add((value,item.SortOrder==SortOrder.Descending));
        }}
        BoundScalar?top=null;
        if(query.TopRowFilter is{} topClause){if(topClause.Percent||topClause.WithTies){throw Unsupported(topClause);}top=this.BindScalar(topClause.Expression,[],outer,null);}
        BoundScalar? offset=null;
        BoundScalar? fetch=null;
        if(query.OffsetClause is{} page){
            if(top is not null||order.Count==0){throw new SqlQueryException("OFFSET requires ORDER BY and cannot be combined with TOP.",10741);}
            offset=this.BindScalar(page.OffsetExpression,[],outer,null);
            if(page.FetchExpression is{} count){fetch=this.BindScalar(count,[],outer,null);}
        }
        var grouped=集計式一覧.Count>0||集計の対応付け.Count>0||having is not null;
        if(windows.Count>0&&grouped){throw Unsupported(query);}
        if(grouped){
            if(query.SelectElements.Any(x=>x is SelectStarExpression)){throw new SqlQueryException("A grouped SELECT requires explicit projection columns.",40515);}
            var groupSql=new HashSet<string>(query.GroupByClause?.GroupingSpecifications.OfType<ExpressionGroupingSpecification>().Select(x=>GroupText(x.Expression))??[],StringComparer.Ordinal);
            foreach(var scalar in query.SelectElements.OfType<SelectScalarExpression>()){ValidateGrouping(scalar.Expression,groupSql);}
            if(query.HavingClause is{} groupHaving){ValidateGrouping(groupHaving.SearchCondition,groupSql);}
            if(query.OrderByClause is{} groupedOrder){foreach(var item in groupedOrder.OrderByElements){if(item.Expression is IntegerLiteral){continue;}if(item.Expression is ColumnReferenceExpression reference&&reference.MultiPartIdentifier.Identifiers.Count==1&&columns.Any(x=>Equal(x.Name,reference.MultiPartIdentifier.Identifiers[0].Value))){continue;}ValidateGrouping(item.Expression,groupSql);}}
        }
        var captured=source;
        var hasCompiledFilter=述語 is not null&&windows.Count==0;
        var compiled=compileProjection&&!grouped
            ?this.specializeProjection?CompiledSqlProjection.ForBound(hasCompiledFilter,projections,order.Select(item=>item.Value).ToArray(),this.compileProjectionCode)
                :CompiledSqlProjection.For(hasCompiledFilter,observe)
            :null;
        var groupSite=this.DiagnoseGroupBy&&query.GroupByClause is{} clause
            ?clause.StartOffset.ToString(global::System.Globalization.CultureInfo.InvariantCulture):null;
        if(groupSite is not null&&query.GroupByClause is{} groupClause){(this.GroupByNodes??=[]).Add((groupClause.StartOffset,groupClause.FragmentLength));}
        var groupDomain=groupSite is not null&&集計式一覧.Count==1&&集計式一覧[0].Type==SqlType.Int
            ?this.ProveGroupByDomain(query,captured,集計式一覧[0]):null;
        var profileEligible=root&&groupDomain.HasValue&&order.Count==1&&!order[0].Descending
            &&ReferenceEquals(order[0].Value.Origin,集計式一覧[0].Origin)&&query.SelectElements.Count==2
            &&query.UniqueRowFilter==UniqueRowFilter.NotSpecified&&having is null&&top is null&&offset is null
            &&query.GroupByClause!.GroupingSpecifications is [ExpressionGroupingSpecification{Expression:ColumnReferenceExpression}]
            &&集計の対応付け is [{Name:"COUNT_BIG",Value:null,Distinct:false}];
        var 直接キー列=profileEligible&&集計式一覧[0].Origin is{} 参照元
            ?Array.FindIndex(captured.Columns.ToArray(),列=>ReferenceEquals(列.Column,参照元)):-1;
        // 集計の途中の値だけを持てばよいなら、元の行を並べない。
        var 行を持たない集計=集計式一覧.Count>0&&SqlGroups.CanRead(集計の対応付け);
        var コンパイル済みの集計=compileProjection&&grouped&&!行を持たない集計?CompiledSqlGrouping.For(observe):null;
        var 値の読取処理一覧=compiled is null?[]:projections.Select(static 項目=>項目.Value).ToArray();
        var sortReaders=compiled is null?[]:order.Select(static item=>item.Value.Value).ToArray();
        var existence=述語 is null&&!grouped&&top is null&&offset is null&&order.Count==0
            &&query.UniqueRowFilter==UniqueRowFilter.NotSpecified
            &&query.SelectElements.All(element=>element is SelectStarExpression or SelectScalarExpression{Expression:IntegerLiteral})
            ?captured.HasRows:null;
        return new(columns,Rows){GeneratedCSharp=コンパイル済みの集計 is null?compiled?.Source:CompiledSqlGrouping.Source,HasRows=existence};
        IEnumerable<object?[]>Rows(QueryExecution execution,object?[]?outerRow){
            var rows=captured.Rows(execution,outerRow);
            if(述語 is not null&&(compiled is null||windows.Count>0)){rows=rows.Where(row=>述語(new(row,outerRow,execution))==true);}
            if(windows.Count>0){
                rows=InitializeWindowRows(rows,windowCount);
                foreach(var window in windows){rows=window.Execute(rows,execution,outerRow);}
            }
            IEnumerable<(object?[] Values,object?[] Keys)>projected;
            if(compiled is not null){
                var frames=rows.Select(row=>new EvalFrame(row,outerRow,execution));
                projected=compiled.Execute(frames,windows.Count==0?述語:null,値の読取処理一覧,sortReaders);
            }
            else if(grouped){projected=GroupRows(rows,execution,outerRow);}
            else{projected=Project(rows,execution,outerRow);}
            if(query.UniqueRowFilter==UniqueRowFilter.Distinct){
                projected=DistinctRows(projected,execution,columns.Select(x=>x.Type).ToArray());
            }
            long remaining=long.MaxValue;
            if(top is not null){var limit=top.Value(new([],outerRow,execution));if(limit is null){throw new SqlQueryException("TOP cannot be NULL.",1014);}remaining=(long)SqlValues.ConvertTo(limit,SqlType.BigInt)!;if(remaining<0){throw new SqlQueryException("TOP cannot be negative.",1014);}}
            var frame=new EvalFrame([],outerRow,execution);
            var skip=offset is null?0:PageCount(offset,frame,"OFFSET",0,10742);
            if(fetch is not null){remaining=PageCount(fetch,frame,"FETCH",1,10744);}
            if(order.Count>0){
                projected=SqlBoundedOperators.Sort(execution,projected,x=>x.Keys,new SqlRowComparer(order.Select(x=>x.Descending).ToArray(),order.Select(x=>x.Value.Type).ToArray()),FirstRows(skip,remaining));
            }
            using var result=projected.GetEnumerator();
            while(skip>0&&result.MoveNext()){skip--;execution.Scope.ThrowIfUnavailable();}
            if(skip>0){yield break;}
            while(remaining>0&&result.MoveNext()){remaining--;execution.Scope.ThrowIfUnavailable();yield return result.Current.Values;}
        }
        IEnumerable<(object?[],object?[])>Project(IEnumerable<object?[]>rows,QueryExecution execution,object?[]?outerRow){
            foreach(var row in rows){if(ProjectFrame(new(row,outerRow,execution)) is{} result){yield return result;}}
        }
        (object?[],object?[])?ProjectFrame(EvalFrame frame){
            if(having is not null&&having(frame)!=true)
                return null;
            return(projections.Select(x=>x.Value(frame)).ToArray(),order.Select(x=>x.Value.Value(frame)).ToArray());
        }
        IEnumerable<(object?[],object?[])>GroupRows(IEnumerable<object?[]>rows,QueryExecution execution,object?[]?outerRow){
            var 比較器=new SqlRowComparer(types:集計式一覧.Select(左の値=>左の値.Type).ToArray());
            if(groupSite is not null&&global::Seamless.Execution.QueryProfiler.Current is{} 実行プロファイラー){
                var 既知の入力行数=captured.ReadKnownRowCount?.Invoke();
                var 校正設定=captured.DB校正設定を読む?.Invoke();
                var 校正=this.整数グループ集計の校正;
                var 基準方式="Sort";
                if(行を持たない集計){基準方式="GroupStates";}
                var 診断理由=校正 is null?"MissingCalibration":直接キー列<0?"RangeProofUnavailable":
                    校正.適用できない理由を取得する(groupDomain,既知の入力行数,captured.グループ集計のストア条件,execution.Scope,校正設定?.許容遅延率??0);
                var 選択方式=診断理由 is null?"DirectHash":基準方式;
                if(診断理由 is null){
                    try{using var 事前予約=execution.Scope.Budget.ReserveMemory(校正!.PeakQueryReservationBytes);}
                    catch(global::Seamless.Execution.ResourceLimitException){診断理由="ReservationRejectedBeforeInput";}
                }
                var 実行方式=診断理由 is null?"DirectHash":基準方式;
                var 診断詳細=診断理由??"GroupByCalibrationMatched";
                var 証明した上限=groupDomain is long 値域&&既知の入力行数 is long 件数?Math.Min(件数,値域):groupDomain??既知の入力行数;
                var 根拠=groupDomain is null?"ProvenSnapshotRowCount":既知の入力行数 is null?"ProvenGroupKeyRange":"ProvenUpperBound";
                global::Seamless.Execution.OptimizationDecisionValue[]? 校正指標=証明した上限 is long 上限
                    ?[new("GroupsUpperBound",上限,"groups",根拠)]:null;
                global::Seamless.Execution.OptimizationDecisionCandidate[] 候補一覧=選択方式==実行方式
                    ?[new(実行方式,"Selected",診断詳細)]
                    :[new(選択方式,"Excluded",診断詳細),new(実行方式,"Executed",診断詳細)];
                実行プロファイラー.RecordDecision(new("SqlGroupBy",groupSite,実行方式,診断詳細,候補一覧){
                    SelectedRoute=選択方式,CalibrationId=校正?.CalibrationId,CalibrationPolicyRevision=校正設定?.設定版,Calibration=校正指標
                });
                if(実行方式=="DirectHash")
                    return SqlCountGroups.ReadDirectHash(直接キー列,rows,execution,outerRow,比較器,集計の対応付け,ProjectFrame);
            }
            if(行を持たない集計){
                return SqlGroups.Read(rows,execution,outerRow,ReadKey,集計式一覧.Select(static 項目=>項目.Type).ToArray(),集計の対応付け,ProjectFrame);
            }
            var ordered=集計式一覧.Count==0?rows:SqlBoundedOperators.Sort(execution,rows,row=>ReadKey(new(row,outerRow,execution)),比較器);
            var frames=ordered.Select(row=>new EvalFrame(row,outerRow,execution));
            var emptyFrame=new EvalFrame(new object?[captured.Columns.Count],outerRow,execution);
            return コンパイル済みの集計 is not null
                ?コンパイル済みの集計(frames,集計式一覧.Count==0?null:ReadKey,比較器.Compare,Begin,emptyFrame,
                    static (state,frame)=>state.Add(frame),Finish,ProjectFrame)
                :GroupInterpreted();

            object?[] ReadKey(EvalFrame frame){
                var key=new object?[集計式一覧.Count];
                for(var index=0;index<key.Length;index++){key[index]=集計式一覧[index].Value(frame);}
                return key;
            }
            AggregateState[] Begin()=>集計の対応付け.Select(binding=>new AggregateState(binding,execution.Scope,execution.Options)).ToArray();
            static EvalFrame Finish(EvalFrame first,AggregateState[] states)=>first with{Aggregates=states.Select(state=>state.Finish()).ToArray()};
            IEnumerable<(object?[],object?[])>GroupInterpreted(){
                object?[]? key=null;
                var first=emptyFrame;
                AggregateState[]? states=null;
                try{
                    foreach(var frame in frames){
                        var next=ReadKey(frame);
                        if(states is not null&&比較器.Compare(key,next)!=0&&Complete() is{} result){yield return result;}
                        if(states is null){key=next;first=frame;states=Begin();}
                        foreach(var state in states){state.Add(frame);}
                    }
                    if(states is null&&集計式一覧.Count==0){states=Begin();}
                    if(states is not null&&Complete() is{} last){yield return last;}
                }finally{Release();}

                (object?[],object?[])?Complete(){
                    EvalFrame frame;
                    try{frame=Finish(first,states!);}
                    finally{Release();}
                    return ProjectFrame(frame);
                }
                void Release(){
                    if(states is null){return;}
                    foreach(var state in states){state.Dispose();}
                    states=null;
                }
            }
        }
    }
    private long? ProveGroupByDomain(QuerySpecification query,BoundSource source,BoundScalar key){
        if(source.ReadKnownRowCount is null||query.FromClause?.TableReferences is not [NamedTableReference]
            ||key.Origin?.Source is null||query.WhereClause?.SearchCondition is not BooleanTernaryExpression{
                TernaryExpressionType:BooleanTernaryExpressionType.Between,FirstExpression:ColumnReferenceExpression tested} range){
            return null;
        }
        if(!ReferenceEquals(key.Origin,this.BindScalar(tested,source.Columns,[],null).Origin)
            ||!Int32Boundary(range.SecondExpression,out var lower)||!Int32Boundary(range.ThirdExpression,out var upper)){
            return null;
        }
        return Math.Max(0,(long)upper-lower+1);
    }

    private static bool Int32Boundary(ScalarExpression expression,out int value){
        if(expression is Literal positive&&(positive is IntegerLiteral or NumericLiteral)){
            return int.TryParse(positive.Value,global::System.Globalization.NumberStyles.None,
                global::System.Globalization.CultureInfo.InvariantCulture,out value);
        }
        if(expression is UnaryExpression{UnaryExpressionType:UnaryExpressionType.Negative,Expression:Literal magnitude}&&(magnitude is IntegerLiteral or NumericLiteral)){
            return int.TryParse("-"+magnitude.Value,global::System.Globalization.NumberStyles.AllowLeadingSign,
                global::System.Globalization.CultureInfo.InvariantCulture,out value);
        }
        value=0;
        return false;
    }
    /// <summary>飛ばす行と返す行の合計。どちらかに上限がなければ、上限なし。</summary>
    private static long FirstRows(long skip,long remaining){
        if(remaining>=long.MaxValue-skip){
            return long.MaxValue;
        }else{
            return skip+remaining;
        }
    }
    private static long PageCount(BoundScalar expression,EvalFrame frame,string clause,long minimum,int error){
        var value=SqlValues.ConvertTo(expression.Value(frame),SqlType.BigInt);
        if(value is not long count||count<minimum){
            throw new SqlQueryException(clause+" has an invalid row count.",error);
        }
        return count;
    }
    private static IEnumerable<(object?[],object?[])>DistinctRows(IEnumerable<(object?[] Values,object?[] Keys)>rows,QueryExecution execution,SqlType[]types){
        object?[]?previous=null;var hasPrevious=false;
        foreach(var item in SqlBoundedOperators.Sort(execution,rows,x=>x.Values,new SqlRowComparer(types:types))){if(!hasPrevious||new SqlRowComparer(types:types).Compare(previous,item.Values)!=0){yield return item;previous=item.Values;hasPrevious=true;}}
    }
    private BoundQuery BindUnion(BinaryQueryExpression binary,IReadOnlyList<BindingColumn>outer,bool compileProjection,Action<string,string?>? observe){
        if(binary.BinaryQueryExpressionType!=BinaryQueryExpressionType.Union||binary.OrderByClause is not null||binary.OffsetClause is not null){throw Unsupported(binary);}
        var left=this.BindQuery(binary.FirstQueryExpression,outer);var right=this.BindQuery(binary.SecondQueryExpression,outer);
        if(left.Columns.Count!=right.Columns.Count){throw new SqlQueryException("UNION column count differs.",205);}
        var columns=left.Columns.Select((column,index)=>{var other=right.Columns[index];var type=SqlValues.CommonType([column.Type,other.Type]);var computed=IsFloating(type)&&(column.Type.IsUntypedNull||FloatingConversion(type,column.Type,column.IsComputedFloatingPoint))&&(other.Type.IsUntypedNull||FloatingConversion(type,other.Type,other.IsComputedFloatingPoint));return column with{Type=type,IsNullable=column.IsNullable||other.IsNullable,IsComputedFloatingPoint=computed};}).ToArray();var types=columns.Select(column=>column.Type).ToArray();var comparer=new SqlRowComparer(types:types);
        var compiled=compileProjection?CompiledSqlUnion.For(observe):null;
        return new(columns,Rows){GeneratedCSharp=compiled is null?null:CompiledSqlUnion.Source};
        IEnumerable<object?[]> Rows(QueryExecution execution,object?[]? outerRow){
            if(binary.All&&execution.SequentialTemporaryFiles is null){return ReuseAcrossBranches(execution,outerRow);}
            return Combine(execution,outerRow,null);
        }

        IEnumerable<object?[]> ReuseAcrossBranches(QueryExecution execution,object?[]? outerRow){
            using var files=new global::Seamless.Execution.SequentialTemporaryFiles(execution.Scope);
            var branch=execution with{SequentialTemporaryFiles=files};
            foreach(var row in Combine(branch,outerRow,files)){yield return row;}
        }

        IEnumerable<object?[]> Combine(QueryExecution execution,object?[]? outerRow,global::Seamless.Execution.SequentialTemporaryFiles? files){
            var first=left.Rows(execution,outerRow);
            var second=files is null?right.Rows(execution,outerRow):files.ReadRight(()=>right.Rows(execution,outerRow));
            return compiled is null?UnionInterpreted():compiled(first,second,types.Length,ConvertValue,binary.All?null:Sort,comparer.Compare);

            IEnumerable<object?[]> Sort(IEnumerable<object?[]> values)=>SqlBoundedOperators.Sort(execution,values,static row=>row,comparer);
            IEnumerable<object?[]> UnionInterpreted(){
                var rows=ConvertRows(first).Concat(ConvertRows(second));
                if(binary.All){foreach(var row in rows){yield return row;}}
                else{object?[]? previous=null;foreach(var row in Sort(rows)){if(previous is null||comparer.Compare(previous,row)!=0){yield return row;previous=row;}}}
            }
        }
        object? ConvertValue(object? value,int index)=>SqlValues.ConvertTo(value,types[index],true);
        IEnumerable<object?[]>ConvertRows(IEnumerable<object?[]>rows){foreach(var row in rows){var values=new object?[types.Length];for(var index=0;index<types.Length;index++){values[index]=ConvertValue(row[index],index);}yield return values;}}
    }
    private BoundSource BindTable(TableReference table,IReadOnlyList<BindingColumn>outer){
        switch(table){
            case NamedTableReference named:{
                if(named.TableHints.Count>0||named.TableSampleClause is not null||named.TemporalClause is not null||named.ForPath){throw Unsupported(named);}
                var name=this.ResolveName(named.SchemaObject);
                var alias=named.Alias?.Value??name.Name;
                if(named.SchemaObject.Identifiers.Count==1&&this.ctes.TryGetValue(name.Name,out var cte)){return new(cte.Columns.Select(x=>new BindingColumn(x,alias)).ToArray(),cte.Rows);}
                var definition=this.catalog.SchemaResolution.Find(name,named.SchemaObject.SchemaIdentifier is not null,this.catalog.FindTable,out name)??throw new SqlQueryException("Invalid object name '"+name+"'.",208);
                name=definition.Name;
                if(definition.NativeViewRows is{} nativeView){
                    return new(definition.Columns.Select(column=>new BindingColumn(column with{Source=name},alias)).ToArray(),
                        (execution,_)=>nativeView(execution.Scope));
                }
                if(definition.ViewDefinition is{} view){
                    if(!this.viewStack.Add(name)){throw new SqlQueryException("Recursive view dependency: "+name,4429);}
                    try{
                        var parsed=SqlQueryEngine.Parse(view);
                        SelectStatement select;
                        if(parsed is CreateViewStatement create){select=create.SelectStatement;}else if(parsed is AlterViewStatement alter){select=alter.SelectStatement;}else if(parsed is SelectStatement direct){select=direct;}else{throw Unsupported(parsed);}
                        var binder=new QueryBinder(this.catalog,name.Database,this.parameters,this.viewStack,this.routineBindings);
                        using var definitionScope=this.catalog.EnterDefinition(name,SqlDefinitionKind.View);
                        var query=binder.BindStatement(select);
                        if(query.Columns.Count!=definition.Columns.Count){throw new SqlQueryException("View column count differs from metadata: "+name,4502);}
                        return new(definition.Columns.Select((column,index)=>new BindingColumn(column with{Source=name,IsComputedFloatingPoint=IsFloating(column.Type)&&query.Columns[index].IsComputedFloatingPoint},alias)).ToArray(),query.Rows);
                    }finally{this.viewStack.Remove(name);}
                }
                if(definition.ProjectedRows is{} projectedRows){
                    var used=new HashSet<int>();
                    var columns=definition.Columns.Select((column,index)=>new BindingColumn(column with{Source=name,IsComputedFloatingPoint=false},alias){
                        MarkRead=()=>{
                            used.Add(index);
                            definition.ObserveColumnBinding?.Invoke(definition.Columns[index] with{Source=name});
                        }
                    }).ToArray();
                    return new(columns,(execution,_)=>projectedRows(used,execution.Scope));
                }
                var read=definition.Rows??throw new SqlQueryException("No row source for "+name);
                return new(definition.Columns.Select(x=>new BindingColumn(x with{Source=name,IsComputedFloatingPoint=false},alias)).ToArray(),(execution,_)=>Read(execution)){
                    FindEqualityIndex=definition.FindEqualityIndex,CompositeEqualityIndexes=definition.CompositeEqualityIndexes,ReadKnownRowCount=definition.ReadKnownRowCount,
                    存在判定のストア条件と一致するか=definition.存在判定のストア条件と一致するか,DB校正設定を読む=definition.DB校正設定を読む,グループ集計のストア条件=definition.グループ集計のストア条件
                };
                IEnumerable<object?[]>Read(QueryExecution execution){foreach(var row in read(execution.Scope.CancellationToken)){execution.Scope.ThrowIfUnavailable();if(row.Length!=definition.Columns.Count){throw new SqlQueryException("Row column count differs from metadata: "+name);}yield return row;}}
            }
            case SchemaObjectFunctionTableReference function when Equal(function.SchemaObject.BaseIdentifier.Value,"nodes"):return this.BindXmlNodes(function,outer);
            case SchemaObjectFunctionTableReference function:return this.BindTableRoutine(function,outer);
            case PivotedTableReference pivot:return this.BindPivot(pivot,outer);
            case QueryDerivedTable derived:{var query=this.BindQuery(derived.QueryExpression,outer);if(derived.Columns.Count>0){query=Rename(query,derived.Columns);}return new(query.Columns.Select(x=>new BindingColumn(x,derived.Alias.Value)).ToArray(),query.Rows);}
            case JoinParenthesisTableReference parenthesis:return this.BindTable(parenthesis.Join,outer);
            case QualifiedJoin join:{
                if(join.QualifiedJoinType is not(QualifiedJoinType.Inner or QualifiedJoinType.LeftOuter or QualifiedJoinType.RightOuter)||join.JoinHint!=JoinHint.None){throw Unsupported(join);}
                var left=this.BindTable(join.FirstTableReference,outer);var right=this.BindTable(join.SecondTableReference,outer);var columns=left.Columns.Concat(right.Columns).ToArray();
                var condition=this.BindBoolean(join.SearchCondition,columns,outer,null);
                if(join.QualifiedJoinType==QualifiedJoinType.LeftOuter){for(var index=left.Columns.Count;index<columns.Length;index++){columns[index]=columns[index] with{Column=columns[index].Column with{IsNullable=true}};}}
                if(join.QualifiedJoinType==QualifiedJoinType.RightOuter){
                    for(var index=0;index<left.Columns.Count;index++){columns[index]=columns[index] with{Column=columns[index].Column with{IsNullable=true}};}
                    var rightKeys=this.JoinKeys(join.SearchCondition,left,right,outer);
                    return new(columns,(execution,outerRow)=>RightRows(execution,outerRow));
                    IEnumerable<object?[]>RightRows(QueryExecution execution,object?[]?outerRow){
                        if(rightKeys.Left.Length>0){foreach(var row in MergeJoin(execution,outerRow,right,left,rightKeys.Right,rightKeys.Left,frame=>condition(frame with{Row=Reorder(frame.Row)}),true)){yield return Reorder(row);}}
                        else{foreach(var last in right.Rows(execution,outerRow)){var matched=false;foreach(var first in left.Rows(execution,outerRow)){var row=first.Concat(last).ToArray();if(condition(new(row,outerRow,execution))==true){matched=true;yield return row;}}if(!matched){yield return new object?[left.Columns.Count].Concat(last).ToArray();}}}
                    }
                    object?[]Reorder(object?[]row)=>row.Skip(right.Columns.Count).Concat(row.Take(right.Columns.Count)).ToArray();
                }
                var keys=this.JoinKeys(join.SearchCondition,left,right,outer);
                if(keys.Left.Length>0){return new(columns,(execution,outerRow)=>MergeJoin(execution,outerRow,left,right,keys.Left,keys.Right,condition,join.QualifiedJoinType==QualifiedJoinType.LeftOuter));}
                return new(columns,(execution,outerRow)=>Rows(execution,outerRow));
                IEnumerable<object?[]>Rows(QueryExecution execution,object?[]?outerRow){foreach(var first in left.Rows(execution,outerRow)){var matched=false;foreach(var second in right.Rows(execution,outerRow)){execution.Scope.ThrowIfUnavailable();var row=first.Concat(second).ToArray();if(condition(new(row,outerRow,execution))==true){matched=true;yield return row;}}if(!matched&&join.QualifiedJoinType==QualifiedJoinType.LeftOuter){yield return first.Concat(new object?[right.Columns.Count]).ToArray();}}}
            }
            case UnqualifiedJoin join:{
                var left=this.BindTable(join.FirstTableReference,outer);
                if(join.UnqualifiedJoinType==UnqualifiedJoinType.CrossJoin){return Cross(left,this.BindTable(join.SecondTableReference,outer));}
                if(join.UnqualifiedJoinType is not(UnqualifiedJoinType.CrossApply or UnqualifiedJoinType.OuterApply)){throw Unsupported(join);}
                var right=this.BindTable(join.SecondTableReference,left.Columns);
                var columns=left.Columns.Concat(right.Columns).ToArray();if(join.UnqualifiedJoinType==UnqualifiedJoinType.OuterApply){for(var index=left.Columns.Count;index<columns.Length;index++){columns[index]=columns[index] with{Column=columns[index].Column with{IsNullable=true}};}}
                return new(columns,(execution,outerRow)=>Rows(execution,outerRow));
                IEnumerable<object?[]>Rows(QueryExecution execution,object?[]?outerRow){foreach(var first in left.Rows(execution,outerRow)){var matched=false;foreach(var second in right.Rows(execution,first)){matched=true;yield return first.Concat(second).ToArray();}if(!matched&&join.UnqualifiedJoinType==UnqualifiedJoinType.OuterApply){yield return first.Concat(new object?[right.Columns.Count]).ToArray();}}}
            }
            default:throw Unsupported(table);
        }
    }
    private BoundSource BindTableRoutine(SchemaObjectFunctionTableReference function,IReadOnlyList<BindingColumn> outer){
        var name=this.ResolveName(function.SchemaObject);
        var routine=this.catalog.SchemaResolution.Find(name,function.SchemaObject.SchemaIdentifier is not null,this.catalog.FindTableRoutine,out name)
            ??throw new SqlQueryException("Invalid object name '"+name+"'.",208);
        if(function.Parameters.Count!=routine.Parameters.Count){throw new SqlQueryException("Routine argument count differs: "+name,313);}
        if(function.Columns.Count!=0&&function.Columns.Count!=routine.Columns.Count){throw new SqlQueryException("Column alias count differs.",8159);}
        var alias=function.Alias?.Value??name.Name;
        var columns=routine.Columns.Select((column,index)=>new BindingColumn(column with{
            Source=name,Name=function.Columns.Count==0?column.Name:function.Columns[index].Value
        },alias)).ToArray();
        var arguments=function.Parameters.Select(parameter=>this.BindScalar(parameter,[],outer,null)).ToArray();
        return new(columns,(execution,outerRow)=>routine.Invoke(Arguments(execution,outerRow),execution.Scope)){
            HasRows=routine.HasRows is{} hasRows?(execution,outerRow)=>hasRows(Arguments(execution,outerRow),execution.Scope):null
        };
        object?[] Arguments(QueryExecution execution,object?[]? outerRow){
            execution.Scope.ThrowIfUnavailable();
            var frame=new EvalFrame([],outerRow,execution);
            var values=new object?[arguments.Length];
            for(var index=0;index<values.Length;index++){
                var parameter=routine.Parameters[index];
                values[index]=SqlValues.ConvertTo(arguments[index].Value(frame),arguments[index].Type,parameter.Type,true);
                if(values[index] is null&&!parameter.IsNullable){throw new SqlQueryException("NULL cannot be passed to generated routine parameter: "+parameter.Name,515);}
            }
            return values;
        }
    }
    private SqlObjectName ResolveName(SchemaObjectName name){if(name.ServerIdentifier is not null){throw Unsupported(name);}return new(name.DatabaseIdentifier?.Value??this.database,name.SchemaIdentifier?.Value??"",name.BaseIdentifier.Value);}
    private static BoundQuery Rename(BoundQuery query,IList<Identifier>names){if(query.Columns.Count!=names.Count){throw new SqlQueryException("Column alias count differs.",8159);}return query with{Columns=query.Columns.Select((x,i)=>x with{Name=names[i].Value}).ToArray()};}
    private static BoundSource Cross(BoundSource left,BoundSource right){return new(left.Columns.Concat(right.Columns).ToArray(),(execution,outer)=>Rows(execution,outer));IEnumerable<object?[]>Rows(QueryExecution execution,object?[]?outer){foreach(var first in left.Rows(execution,outer)){foreach(var second in right.Rows(execution,outer)){execution.Scope.ThrowIfUnavailable();yield return first.Concat(second).ToArray();}}}}
    private static IEnumerable<object?[]>OneRow(){yield return [];}
    private static string GroupText(TSqlFragment fragment){
        var tokens=new List<string>();for(var index=fragment.FirstTokenIndex;index<=fragment.LastTokenIndex;index++){var token=fragment.ScriptTokenStream[index];if(token.TokenType is TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment){continue;}var value=token.Text;if(token.TokenType==TSqlTokenType.QuotedIdentifier){value=Identifier.DecodeIdentifier(value,out _).ToUpperInvariant();}else if(token.TokenType==TSqlTokenType.Identifier){value=value.ToUpperInvariant();}if(!value.StartsWith("'",StringComparison.Ordinal)&&!value.StartsWith("N'",StringComparison.OrdinalIgnoreCase)){value=value.ToUpperInvariant();}tokens.Add(value);}return string.Join("|",tokens);
    }
    private static string Text(TSqlFragment fragment){var generator=new Sql170ScriptGenerator();generator.GenerateScript(fragment,out var value);return value;}
    private static bool Equal(string?left,string?right)=>string.Equals(left,right,StringComparison.OrdinalIgnoreCase);
    internal static SqlQueryException Unsupported(TSqlFragment fragment)=>new("Unsupported SQL construct: "+fragment.GetType().Name+" at line "+fragment.StartLine,40515,fragment.StartLine);
    private static void ValidateGrouping(TSqlFragment fragment,HashSet<string>groups){
        if(fragment is ScalarExpression scalar&&groups.Contains(GroupText(scalar))){return;}
        if(fragment is FunctionCall function&&IsAggregate(function.FunctionName.Value)){return;}
        if(fragment is ColumnReferenceExpression){throw new SqlQueryException("Column must occur in GROUP BY or an aggregate.",8120);}
        foreach(var property in fragment.GetType().GetProperties()){if(property.Name is "ScriptTokenStream"||property.GetIndexParameters().Length!=0){continue;}if(property.GetValue(fragment) is TSqlFragment child){ValidateGrouping(child,groups);}else if(property.GetValue(fragment) is global::System.Collections.IEnumerable items){foreach(var item in items){if(item is TSqlFragment descendant){ValidateGrouping(descendant,groups);}}}}
    }
}





