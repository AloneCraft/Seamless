using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Linq;
namespace Seamless.Database.Query;
internal sealed partial class QueryBinder{
    private readonly ISqlCatalog catalog;
    internal bool DiagnoseGroupBy{get;init;}
    internal List<(int Offset,int Length)>? GroupByNodes{get;private set;}
    internal SqlGroupByProfile? GroupByProfile{get;init;}
    internal IntegerMembershipStrategy? MembershipComparison{get;init;}
    internal IntegerMembershipProfile? MembershipProfile{get;init;}
    internal Action<IntegerMembershipStrategy.Observation>? ObserveMembershipDecision{get;init;}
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
        var aggregateBindings=new List<AggregateBinding>();
        Func<EvalFrame,bool?>?predicate=null;
        if(query.WhereClause is{} where){
            predicate=this.BindBoolean(where.SearchCondition,source.Columns,outer,null);
            source=this.BindEqualityIndex(source,where.SearchCondition,outer);
            if(!compileProjection&&this.MembershipComparison is{} comparison&&where.SearchCondition is InPredicate membership&&membership.StartOffset==comparison.PredicateOffset){
                source=this.BindIntegerMembershipComparison(source,membership,predicate,comparison);
                predicate=null;
            }else if(root&&!compileProjection&&this.MembershipProfile is{} profile&&where.SearchCondition is InPredicate literals
                &&source.MatchesMembershipStore is not null&&query.TopRowFilter is null&&query.OffsetClause is null&&query.OrderByClause is null
                &&query.GroupByClause is null&&query.HavingClause is null&&query.UniqueRowFilter!=UniqueRowFilter.Distinct
                &&query.SelectElements.All(element=>element is SelectScalarExpression{Expression:ColumnReferenceExpression} or SelectStarExpression)){
                var automatic=new IntegerMembershipStrategy(literals.StartOffset,IntegerMembershipStrategy.Route.Automatic,this.ObserveMembershipDecision){Profile=profile};
                source=this.BindIntegerMembershipComparison(source,literals,predicate,automatic,requireMeasuredStore:true);
                predicate=null;
            }
        }
        var groupExpressions=new List<BoundScalar>();
        if(query.GroupByClause is{} group){
            if(group.All||group.GroupByOption!=GroupByOption.None){throw Unsupported(group);}
            foreach(var spec in group.GroupingSpecifications){if(spec is not ExpressionGroupingSpecification item){throw Unsupported(spec);}groupExpressions.Add(this.BindScalar(item.Expression,source.Columns,outer,null));}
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
                    :this.BindScalar(scalar.Expression,source.Columns,outer,aggregateBindings);
                var name=scalar.ColumnName?.Value??value.Origin?.Name??"";
                projections.Add(value);columns.Add(new(name,value.Type,value.Nullable,value.Origin?.Source,columns.Count){IsComputedFloatingPoint=IsFloating(value.Type)&&value.IsComputedFloatingPoint});
            }else{throw Unsupported(element);}
        }
        Func<EvalFrame,bool?>?having=null;
        if(query.HavingClause is{} havingClause){having=this.BindBoolean(havingClause.SearchCondition,source.Columns,outer,aggregateBindings);}
        var order=new List<(BoundScalar Value,bool Descending)>();
        if(query.OrderByClause is{} orderBy){foreach(var item in orderBy.OrderByElements){
            BoundScalar value;
            if(item.Expression is IntegerLiteral ordinal){var position=int.Parse(ordinal.Value,global::System.Globalization.CultureInfo.InvariantCulture)-1;if(position<0||position>=projections.Count){throw new SqlQueryException("ORDER BY position outside select list.",108);}value=projections[position];}
            else if(item.Expression is ColumnReferenceExpression reference&&reference.MultiPartIdentifier.Identifiers.Count==1&&columns.FindIndex(x=>Equal(x.Name,reference.MultiPartIdentifier.Identifiers[0].Value)) is var aliasIndex&&aliasIndex>=0){value=projections[aliasIndex];}
            else{value=this.BindScalar(item.Expression,source.Columns,outer,aggregateBindings);}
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
        var grouped=groupExpressions.Count>0||aggregateBindings.Count>0||having is not null;
        if(windows.Count>0&&grouped){throw Unsupported(query);}
        if(grouped){
            if(query.SelectElements.Any(x=>x is SelectStarExpression)){throw new SqlQueryException("A grouped SELECT requires explicit projection columns.",40515);}
            var groupSql=new HashSet<string>(query.GroupByClause?.GroupingSpecifications.OfType<ExpressionGroupingSpecification>().Select(x=>GroupText(x.Expression))??[],StringComparer.Ordinal);
            foreach(var scalar in query.SelectElements.OfType<SelectScalarExpression>()){ValidateGrouping(scalar.Expression,groupSql);}
            if(query.HavingClause is{} groupHaving){ValidateGrouping(groupHaving.SearchCondition,groupSql);}
            if(query.OrderByClause is{} groupedOrder){foreach(var item in groupedOrder.OrderByElements){if(item.Expression is IntegerLiteral){continue;}if(item.Expression is ColumnReferenceExpression reference&&reference.MultiPartIdentifier.Identifiers.Count==1&&columns.Any(x=>Equal(x.Name,reference.MultiPartIdentifier.Identifiers[0].Value))){continue;}ValidateGrouping(item.Expression,groupSql);}}
        }
        var captured=source;
        var hasCompiledFilter=predicate is not null&&windows.Count==0;
        var compiled=compileProjection&&!grouped
            ?this.specializeProjection?CompiledSqlProjection.ForBound(hasCompiledFilter,projections,order.Select(item=>item.Value).ToArray(),this.compileProjectionCode)
                :CompiledSqlProjection.For(hasCompiledFilter,observe)
            :null;
        // 単純なキー列と行件数だけなら、元の行を並べずキー別に数えられる。
        var compactCounts=groupExpressions.Count>0&&aggregateBindings.Count>0&&
            query.GroupByClause!.GroupingSpecifications.All(item=>item is ExpressionGroupingSpecification{Expression:ColumnReferenceExpression})&&
            aggregateBindings.All(item=>item is {Name:"COUNT" or "COUNT_BIG", Value:null, Distinct:false});
        var groupSite=this.DiagnoseGroupBy&&query.GroupByClause is{} clause
            ?clause.StartOffset.ToString(global::System.Globalization.CultureInfo.InvariantCulture):null;
        if(groupSite is not null&&query.GroupByClause is{} groupClause){(this.GroupByNodes??=[]).Add((groupClause.StartOffset,groupClause.FragmentLength));}
        var groupDomain=groupSite is not null&&groupExpressions.Count==1&&groupExpressions[0].Type==SqlType.Int
            ?this.ProveGroupByDomain(query,captured,groupExpressions[0]):null;
        var profileEligible=root&&groupDomain.HasValue&&compactCounts&&order.Count==1&&!order[0].Descending
            &&ReferenceEquals(order[0].Value.Origin,groupExpressions[0].Origin)&&query.SelectElements.Count==2
            &&query.UniqueRowFilter==UniqueRowFilter.NotSpecified&&having is null&&top is null&&offset is null
            &&aggregateBindings.Count==1&&aggregateBindings[0].Name=="COUNT_BIG";
        var directKey=profileEligible&&groupExpressions[0].Origin is{} origin
            ?Array.FindIndex(captured.Columns.ToArray(),column=>ReferenceEquals(column.Column,origin)):-1;
        var compiledGroup=compileProjection&&grouped&&!compactCounts?CompiledSqlGrouping.For(observe):null;
        var valueReaders=compiled is null?[]:projections.Select(static item=>item.Value).ToArray();
        var sortReaders=compiled is null?[]:order.Select(static item=>item.Value.Value).ToArray();
        var existence=predicate is null&&!grouped&&top is null&&offset is null&&order.Count==0
            &&query.UniqueRowFilter==UniqueRowFilter.NotSpecified
            &&query.SelectElements.All(element=>element is SelectStarExpression or SelectScalarExpression{Expression:IntegerLiteral})
            ?captured.HasRows:null;
        return new(columns,Rows){GeneratedCSharp=compiledGroup is null?compiled?.Source:CompiledSqlGrouping.Source,HasRows=existence};
        IEnumerable<object?[]>Rows(QueryExecution execution,object?[]?outerRow){
            var rows=captured.Rows(execution,outerRow);
            if(predicate is not null&&(compiled is null||windows.Count>0)){rows=rows.Where(row=>predicate(new(row,outerRow,execution))==true);}
            if(windows.Count>0){
                rows=InitializeWindowRows(rows,windowCount);
                foreach(var window in windows){rows=window.Execute(rows,execution,outerRow);}
            }
            IEnumerable<(object?[] Values,object?[] Keys)>projected;
            if(compiled is not null){
                var frames=rows.Select(row=>new EvalFrame(row,outerRow,execution));
                projected=compiled.Execute(frames,windows.Count==0?predicate:null,valueReaders,sortReaders);
            }
            else if(grouped){projected=GroupRows(rows,execution,outerRow);}
            else{projected=Project(rows,execution,outerRow);}
            if(query.UniqueRowFilter==UniqueRowFilter.Distinct){
                projected=DistinctRows(projected,execution,columns.Select(x=>x.Type).ToArray());
            }
            if(order.Count>0){
                projected=SqlBoundedOperators.Sort(execution,projected,x=>x.Keys,new SqlRowComparer(order.Select(x=>x.Descending).ToArray(),order.Select(x=>x.Value.Type).ToArray()));
            }
            long remaining=long.MaxValue;
            if(top is not null){var limit=top.Value(new([],outerRow,execution));if(limit is null){throw new SqlQueryException("TOP cannot be NULL.",1014);}remaining=(long)SqlValues.ConvertTo(limit,SqlType.BigInt)!;if(remaining<0){throw new SqlQueryException("TOP cannot be negative.",1014);}}
            var frame=new EvalFrame([],outerRow,execution);
            var skip=offset is null?0:PageCount(offset,frame,"OFFSET",0,10742);
            if(fetch is not null){remaining=PageCount(fetch,frame,"FETCH",1,10744);}
            using var result=projected.GetEnumerator();
            while(skip>0&&result.MoveNext()){skip--;execution.Scope.ThrowIfUnavailable();}
            if(skip>0){yield break;}
            while(remaining>0&&result.MoveNext()){remaining--;execution.Scope.ThrowIfUnavailable();yield return result.Current.Values;}
        }
        IEnumerable<(object?[],object?[])>Project(IEnumerable<object?[]>rows,QueryExecution execution,object?[]?outerRow){
            foreach(var row in rows){if(ProjectFrame(new(row,outerRow,execution)) is{} result){yield return result;}}
        }
        (object?[],object?[])?ProjectFrame(EvalFrame frame){
            if(having is not null&&having(frame)!=true){return null;}
            return(projections.Select(x=>x.Value(frame)).ToArray(),order.Select(x=>x.Value.Value(frame)).ToArray());
        }
        IEnumerable<(object?[],object?[])>GroupRows(IEnumerable<object?[]>rows,QueryExecution execution,object?[]?outerRow){
            var comparer=new SqlRowComparer(types:groupExpressions.Select(x=>x.Type).ToArray());
            if(groupSite is not null&&global::Seamless.Execution.QueryProfiler.Current is{} profiler){
                var known=captured.ReadKnownRowCount?.Invoke();
                var preference=captured.ReadCalibrationPreference?.Invoke();
                var profile=this.GroupByProfile;
                var baseline=compactCounts?"Tree":"Sort";
                var reason=profile is null?"MissingCalibration":directKey<0?"RangeProofUnavailable":
                    profile.RejectReason(groupDomain,known,captured.GroupByStore,execution.Scope,preference?.MaximumLowMemoryDelayPercent??0);
                var selected=reason is null?"DirectHash":baseline;
                if(reason is null){
                    try{using var preliminary=execution.Scope.Budget.ReserveMemory(profile!.PeakQueryReservationBytes);}
                    catch(global::Seamless.Execution.ResourceLimitException){reason="ReservationRejectedBeforeInput";}
                }
                var actual=reason is null?"DirectHash":baseline;
                var detail=reason??"GroupByCalibrationMatched";
                var upperBound=groupDomain is long domain&&known is long count?Math.Min(count,domain):groupDomain??known;
                var evidence=groupDomain is null?"ProvenSnapshotRowCount":known is null?"ProvenGroupKeyRange":"ProvenUpperBound";
                global::Seamless.Execution.OptimizationDecisionValue[]? metrics=upperBound is long upper
                    ?[new("GroupsUpperBound",upper,"groups",evidence)]:null;
                global::Seamless.Execution.OptimizationDecisionCandidate[] candidates=selected==actual
                    ?[new(actual,"Selected",detail)]
                    :[new(selected,"Excluded",detail),new(actual,"Executed",detail)];
                profiler.RecordDecision(new("SqlGroupBy",groupSite,actual,detail,candidates){
                    SelectedRoute=selected,CalibrationId=profile?.CalibrationId,CalibrationPolicyRevision=preference?.Revision,Calibration=metrics
                });
                if(actual=="DirectHash"){return SqlCountGroups.ReadDirectHash(directKey,rows,execution,outerRow,comparer,aggregateBindings,ProjectFrame);}
            }
            if(compactCounts){
                return SqlCountGroups.Read(rows,execution,outerRow,ReadKey,comparer,aggregateBindings,ProjectFrame);
            }
            var ordered=groupExpressions.Count==0?rows:SqlBoundedOperators.Sort(execution,rows,row=>ReadKey(new(row,outerRow,execution)),comparer);
            var frames=ordered.Select(row=>new EvalFrame(row,outerRow,execution));
            var emptyFrame=new EvalFrame(new object?[captured.Columns.Count],outerRow,execution);
            return compiledGroup is not null
                ?compiledGroup(frames,groupExpressions.Count==0?null:ReadKey,comparer.Compare,Begin,emptyFrame,
                    static (state,frame)=>state.Add(frame),Finish,ProjectFrame)
                :GroupInterpreted();

            object?[] ReadKey(EvalFrame frame)=>groupExpressions.Select(x=>x.Value(frame)).ToArray();
            AggregateState[] Begin()=>aggregateBindings.Select(binding=>new AggregateState(binding,execution.Scope,execution.Options)).ToArray();
            static EvalFrame Finish(EvalFrame first,AggregateState[] states)=>first with{Aggregates=states.Select(state=>state.Finish()).ToArray()};
            IEnumerable<(object?[],object?[])>GroupInterpreted(){
                object?[]? key=null;
                var first=emptyFrame;
                AggregateState[]? states=null;
                try{
                    foreach(var frame in frames){
                        var next=ReadKey(frame);
                        if(states is not null&&comparer.Compare(key,next)!=0&&Complete() is{} result){yield return result;}
                        if(states is null){key=next;first=frame;states=Begin();}
                        foreach(var state in states){state.Add(frame);}
                    }
                    if(states is null&&groupExpressions.Count==0){states=Begin();}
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
                    FindEqualityIndex=definition.FindEqualityIndex,ReadKnownRowCount=definition.ReadKnownRowCount,
                    MatchesMembershipStore=definition.MatchesMembershipStore,ReadCalibrationPreference=definition.ReadCalibrationPreference,GroupByStore=definition.GroupByStore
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
                values[index]=SqlValues.ConvertTo(arguments[index].Value(frame),parameter.Type,true);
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





