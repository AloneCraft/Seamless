using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.FLinq.Generator;

public sealed partial class FLinqIncrementalGenerator {
    private static string? InstrumentStageJoin(string expression,bool normalized=false){
        var syntax=SyntaxFactory.ParseExpression(expression);
        var calls=StageJoinCalls(syntax,normalized).ToArray();
        return calls.Length==0?null:syntax.ReplaceNodes(calls,(original,visited)=>InstrumentJoinCall(original,visited)).ToFullString();
    }

    private static IEnumerable<InvocationExpressionSyntax> StageJoinCalls(ExpressionSyntax syntax,bool normalized)=>
        syntax.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
            .Where(call=>call.Expression is MemberAccessExpressionSyntax{ Name.Identifier.ValueText:"Join" } access
                &&(access.Expression.ToString()=="global::System.Linq.Enumerable"||!normalized&&access.Expression.ToString()!="Enumerable"));

    private static InvocationExpressionSyntax InstrumentJoinCall(InvocationExpressionSyntax original,InvocationExpressionSyntax visited,string? observe=null){
        var access=(MemberAccessExpressionSyntax)visited.Expression;
        var receiver=access.Expression.ToString();
        var entry=observe is null?"JoinAt":"JoinAtObserved";
        var method=SyntaxFactory.ParseExpression("global::Seamless.Linq.JoinStageMeasurement."+entry+access.Name.ToString().Substring("Join".Length));
        var arguments=visited.ArgumentList.Arguments;
        if(receiver is not ("global::System.Linq.Enumerable" or "System.Linq.Enumerable")){
            arguments=arguments.Insert(0,SyntaxFactory.Argument(access.Expression));
        }
        var site=SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression,
            SyntaxFactory.Literal("expression:"+original.SpanStart.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        if(observe is not null){arguments=arguments.Insert(0,SyntaxFactory.Argument(SyntaxFactory.ParseExpression(observe)));}
        return visited.WithExpression(method).WithArgumentList(visited.ArgumentList.WithArguments(arguments.Insert(0,SyntaxFactory.Argument(site))));
    }
    private static InvocationExpressionSyntax? StandaloneStageProjection(ExpressionSyntax expression,SemanticModel model){
        if(StripParentheses(expression) is InvocationExpressionSyntax projection
            &&projection.ArgumentList.Arguments.Count==2
            &&projection.ArgumentList.Arguments.All(static argument=>argument.NameColon is null)
            &&StripParentheses(projection.ArgumentList.Arguments[0].Expression) is InvocationExpressionSyntax
            &&model.GetSymbolInfo(projection).Symbol is IMethodSymbol method&&SetCallLowering.IsSqlProjection(method)){
            return projection;
        }
        return null;
    }

    private static string? WrapNormalizedStageProjection(string renderedProjection,string normalizedRows){
        var expression=SyntaxFactory.ParseExpression(renderedProjection);
        var rows=SyntaxFactory.ParseExpression(normalizedRows);
        if(expression.ContainsDiagnostics||rows.ContainsDiagnostics
            ||StripParentheses(expression) is not InvocationExpressionSyntax projection
            ||projection.ArgumentList.Arguments.Count!=2){
            return null;
        }
        // 集合の一意性と SQL の重複行の読み取りを担う射影境界を残す。
        return expression.ReplaceNode(projection.ArgumentList.Arguments[0].Expression,rows).ToFullString();
    }

    private static bool TryRenderOptimizationStageExpression(
        ExpressionSyntax expression,SemanticModel model,INamedTypeSymbol containingType,out string result,InvocationExpressionSyntax? projection=null,bool verifyBindings=false) {
        result=string.Empty;
        // 生成クラスへ移動しても実行契約を保てる、同期の式本体を先に扱う。
        if(expression.DescendantNodesAndSelf().Any(static node=>node is QueryExpressionSyntax or ThisExpressionSyntax or BaseExpressionSyntax or AwaitExpressionSyntax)){
            return false;
        }
        foreach(var invocation in expression.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()){
            if(model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method
                ||!verifyBindings&&!ReferenceEquals(invocation,projection)&&(method.ReducedFrom??method).ContainingType.ToDisplayString()!="System.Linq.Enumerable"){
                return false;
            }
        }
        var accessors=new List<string>();
        result=RenderExpressionForGeneratedMethod(expression,model,containingType,accessors);
        if(accessors.Count!=0){return false;}
        if(result.IndexOf("Any",StringComparison.Ordinal)>=0){
            // 投影の計測点を識別できるよう、束縛済みの拡張呼び出しを明示する。
            var rendered=SyntaxFactory.ParseExpression(result);
            var sourceCalls=ProjectionProbeCalls(expression).ToArray();
            var renderedCalls=ProjectionProbeCalls(rendered).ToArray();
            if(sourceCalls.Length==renderedCalls.Length){
                var reduced=renderedCalls.Where((call,index)=>call.ArgumentList.Arguments.Count==sourceCalls[index].ArgumentList.Arguments.Count
                    &&((MemberAccessExpressionSyntax)call.Expression).Name.Identifier.ValueText
                        ==((MemberAccessExpressionSyntax)sourceCalls[index].Expression).Name.Identifier.ValueText
                    &&model.GetSymbolInfo(sourceCalls[index]).Symbol is IMethodSymbol {ReducedFrom:{} method}
                    &&method.Parameters.Length==call.ArgumentList.Arguments.Count+1).ToArray();
                result=rendered.ReplaceNodes(reduced,(_,rewritten)=>{
                    var member=(MemberAccessExpressionSyntax)rewritten.Expression;
                    return rewritten.WithExpression(SyntaxFactory.ParseExpression("global::System.Linq.Enumerable."+member.Name))
                        .WithArgumentList(rewritten.ArgumentList.WithArguments(
                            rewritten.ArgumentList.Arguments.Insert(0,SyntaxFactory.Argument(member.Expression))));
                }).ToFullString();
            }
        }
        return true;

        static IEnumerable<InvocationExpressionSyntax> ProjectionProbeCalls(ExpressionSyntax syntax)=>
            syntax.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
                .Where(call=>call.Expression is MemberAccessExpressionSyntax access&&access.Name.Identifier.ValueText switch{
                    "Any"=>call.ArgumentList.Arguments.Count is 0 or 1,
                    "Where"=>call.ArgumentList.Arguments.Count==1&&call.Parent is MemberAccessExpressionSyntax
                        {Name.Identifier.ValueText:"Any",Parent:InvocationExpressionSyntax any}
                        &&any.ArgumentList.Arguments.Count==0&&call.Ancestors().Any(node=>node is LambdaExpressionSyntax),
                    _=>false
                });
    }

    private static Dictionary<string,string>? GetRenderedStageSelectTypes(ExpressionSyntax source,SemanticModel model,string rendered){
        if(rendered.IndexOf("Select",StringComparison.Ordinal)<0
            ||OptimizationStageGraphs.FromExpression(source) is not{Complete:true,Nodes:var sourceNodes}
            ||OptimizationStageGraphs.FromCode("return "+rendered+";") is not{Complete:true,Nodes:var renderedNodes}
            ||sourceNodes.Length!=renderedNodes.Length){return null;}
        var sourceCalls=source.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
            .Where(call=>call.Expression is MemberAccessExpressionSyntax{ Name.Identifier.ValueText:"Select" })
            .ToDictionary(call=>((MemberAccessExpressionSyntax)call.Expression).Name.SpanStart);
        var result=new Dictionary<string,string>(StringComparer.Ordinal);
        for(var index=0;index<sourceNodes.Length;index++){
            var original=sourceNodes[index];
            var emitted=renderedNodes[index];
            // 型名や引数の文字位置は生成時に変わる。両方の演算と入力が一致した位置だけを対応付ける。
            if(original.Kind!=emitted.Kind||original.Label!=emitted.Label
                ||!original.Inputs.SequenceEqual(emitted.Inputs,StringComparer.Ordinal)){return null;}
            if(original.Label!="Select"||original.Start is not int start||!sourceCalls.TryGetValue(start,out var call)
                ||model.GetSymbolInfo(call).Symbol is not IMethodSymbol{TypeArguments.Length:2} method
                ||(method.ReducedFrom??method).ContainingType.ToDisplayString()!="System.Linq.Enumerable"
                ||method.TypeArguments.Any(type=>type.TypeKind==TypeKind.Dynamic)){continue;}
            var resultType=method.TypeArguments[1];
            if(resultType.TypeKind!=TypeKind.Error&&!GenerationPipeline.ContainsAnonymousType(resultType)){
                result.Add(emitted.Id,resultType.ToDisplayString(完全修飾形式));
            }
        }
        return result;
    }

    internal static string SerializeStageTrace(OptimizationTraceDocument trace,string? original,string? logical,string? pipeline,string finalBody,
        ExecutionPlanDocument? finalPlan,GeneratedPlanRange[]? finalRanges=null,Dictionary<string,ExecutionPlanDocument>? stageProfiles=null,Dictionary<string,string>? measuredStages=null){
        var originalGraph=OptimizationStageGraphs.FromCode(original,includeProjectionValues:true);
        var finalGraph=OptimizationStageGraphs.FromPlan(finalPlan,finalBody,finalRanges);
        if(originalGraph?.Nodes.Any(node=>node.Kind=="LogicalBinary")==true&&finalGraph?.Nodes.Any(node=>node.Kind=="LogicalBinary")!=true){
            finalGraph=(finalGraph??new OptimizationStageGraph([],false)) with{LogicalOperandMappingUnavailable=true};
        }
        return NetStandardJson.Serialize(new{
            trace.SchemaVersion,trace.MethodKey,trace.Events,trace.LayerTerminations,trace.Summary,
            StageProfiles=stageProfiles,
            MeasuredStages=measuredStages,
            Stages=new{Original=original,AfterLogicalOptimization=logical,AfterPipelineOptimization=pipeline,Final=finalBody},
            StageGraphs=new{
                Original=originalGraph,
                AfterLogicalOptimization=OptimizationStageGraphs.FromCode(logical,includeProjectionValues:true),
                AfterPipelineOptimization=OptimizationStageGraphs.FromCode(pipeline,includeProjectionValues:true),
                Final=finalGraph
            }
        });
    }

    private static void WriteOptimizationStageMethods(StringBuilder builder,Linq傍受対象型 target,GenerationState state,string finalBody,string markedBody,
        string markedHelpers,List<ExecutionPlanDraft> plans,int previousPlanCount,ExecutionProfileBinding? binding){
        var method=target.Method;
        if(!target.OptimizeLinq||!method.IsStatic||method.ReturnsVoid||method.ReturnsByRef||method.ReturnsByRefReadonly
            ||method.Parameters.Any(static parameter=>parameter.RefKind!=RefKind.None)){
            builder.AppendLine("    // [段階別実行] 未対応。戻り値を持つ static メソッドを対象とします。");
            return;
        }
        var original=string.Empty;
        var originalExpression=(method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as MethodDeclarationSyntax)?.ExpressionBody?.Expression;
        var originalModel=originalExpression is null?null:target.SemanticModel.Compilation.GetSemanticModel(originalExpression.SyntaxTree);
        var canRender=!method.IsAsync
            &&originalExpression is not null
            &&TryRenderOptimizationStageExpression(originalExpression,originalModel!,target.EnclosingType,out original)
            &&state.LogicalStageExpression is not null;
        var finishWithStage=canRender&&originalModel!.GetTypeInfo(originalExpression!).Type?.OriginalDefinition.SpecialType==SpecialType.System_Collections_Generic_IEnumerable_T;

        var trace=state.Trace!.CreateDocument();
        builder.AppendLine($"    internal static class {target.MethodName}_Steps {{");
        var finalPlan=plans.Count>previousPlanCount?plans[plans.Count-1].Document:null;
        var originalCode=canRender?$"return {original};":null;
        var logicalCode=canRender?$"return {state.LogicalStageExpression};":null;
        var pipelineCode=canRender&&state.PipelineStageExpression is {} stage?$"return {stage};":null;
        var stageProfiles=new Dictionary<string,ExecutionPlanDocument>(StringComparer.Ordinal);
        if(canRender){
            Write("Original",original,false);
            WriteMeasured("Original",original,false,selectTypes:GetRenderedStageSelectTypes(originalExpression!,originalModel!,original));
            Write("AfterLogicalOptimization",state.LogicalStageExpression!,true);
            WriteMeasured("AfterLogicalOptimization",state.LogicalStageExpression!,true,selectTypes:state.LogicalStageSelectTypes);
        }
        if(canRender&&state.PipelineStageExpression is { } normalized){
            Write("AfterPipelineOptimization",normalized,true);
            WriteMeasured("AfterPipelineOptimization",normalized,true,normalized:true);
        }else{
            builder.AppendLine("        // [段階別実行] AfterPipelineOptimization はこのクエリ形状では未対応。");
        }
        var arguments=string.Join(", ",method.Parameters.Select(static parameter=>"@"+parameter.Name));
        Write("Final",$"{target.MethodName}{target.MethodTypeParameterList}({arguments})",true);
        var measuredScan=InstrumentStageScan(target,markedBody,finalPlan);
        var markedMeasureBody=measuredScan??markedBody;
        if(finalPlan is not null&&QueryProfileSource.InstrumentFinalStage(target,state,binding,markedMeasureBody,markedHelpers) is{} measuredHelper){
            builder.AppendLine(measuredHelper.Helpers);
            Write("MeasureFinal",measuredHelper.Body,true,bodyIsStatements:true);
            plans[plans.Count-1]=plans[plans.Count-1] with{ProfiledMethodName="MeasureFinal",ProfiledContainerName=target.MethodName+"_Steps"};
        }else if(finalPlan is not null&&QueryProfileSource.InstrumentSelectManyInnerWhere(target,binding,markedMeasureBody) is {} measuredInner){
            Write("MeasureFinal",measuredInner,true,bodyIsStatements:true);
            plans[plans.Count-1]=plans[plans.Count-1] with{ProfiledMethodName="MeasureFinal",ProfiledContainerName=target.MethodName+"_Steps"};
        }else if(QueryProfileSource.InstrumentFinalCount(target,binding,markedMeasureBody) is {} measuredCount){
            Write("MeasureFinal",measuredCount,true,bodyIsStatements:true);
            plans[plans.Count-1]=plans[plans.Count-1] with{ProfiledMethodName="MeasureFinal",ProfiledContainerName=target.MethodName+"_Steps"};
        }else if(measuredScan is not null){
            Write("MeasureFinal",QueryProbeMarkers.Strip(measuredScan),true,bodyIsStatements:true);
        }
        var profiles=stageProfiles.Count==0?null:stageProfiles;
        var json=SerializeStageTrace(trace,originalCode,logicalCode,pipelineCode,finalBody,finalPlan,stageProfiles:profiles);
        if(finalPlan is not null){
            plans[plans.Count-1]=plans[plans.Count-1] with{StageTrace=new(trace,originalCode,logicalCode,pipelineCode,finalBody,finalPlan,json,profiles)};
        }
        var traceJson=Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(json,true);
        builder.AppendLine($"        public const string OptimizationTraceJson = {traceJson};");
        builder.AppendLine("    }");

        void WriteMeasured(string stage,string expression,bool includeChanges,bool normalized=false,IReadOnlyDictionary<string,string>? selectTypes=null){
            var entry="Measure"+stage;
            if(finalPlan is not null&&InstrumentStageOperators(target,finalPlan,stage,expression,finishWithStage,normalized,selectTypes) is {} filter){
                stageProfiles.Add(stage,filter.Plan);
                builder.AppendLine($"        internal const string {entry}PlanJson = {Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(NetStandardJson.Serialize(filter.Plan),true)};");
                Write(entry,filter.Body,includeChanges,bodyIsStatements:true);
            }else if(InstrumentStageJoin(expression,normalized) is {} measuredJoin){
                Write(entry,measuredJoin,includeChanges);
            }
        }

        void Write(string stage,string body,bool includeChanges,bool bodyIsStatements=false){
            builder.AppendLine($"        public static {target.ReturnTypeName} {stage}{target.MethodTypeParameterList}({target.InterceptorParameterList}){target.TypeParameterConstraintClause} {{");
            builder.AppendLine("            #region FLinq 最適化履歴");
            builder.AppendLine("            // 元の式 "+GeneratedExecutionAnnotations.Clean(original));
            if(includeChanges){
                foreach(var step in trace.Events){
                    if(stage is "AfterLogicalOptimization" or "MeasureAfterLogicalOptimization"&&step.Layer!=OptimizationLayer.Syntax){continue;}
                    builder.AppendLine($"            // {step.Sequence} {step.RuleId}");
                    builder.AppendLine("            // 前 "+GeneratedExecutionAnnotations.Clean(step.Before));
                    builder.AppendLine("            // 後 "+GeneratedExecutionAnnotations.Clean(step.After));
                }
            }
            builder.AppendLine("            #endregion");
            builder.AppendLine(bodyIsStatements?body:$"            return {body};");
            builder.AppendLine("        }");
        }
    }

    private static string? InstrumentStageScan(Linq傍受対象型 target,string markedBody,ExecutionPlanDocument? plan){
        if(target.Method.IsAsync||plan?.CallSite is not {} site
            ||target.SemanticModel.Compilation.GetTypeByMetadataName("Seamless.Execution.QueryScanInput") is null){return null;}
        var receivers=plan.Nodes.Where(node=>node.Properties.ContainsKey("GeneratedScanReceiverMarker"))
            .ToLookup(node=>node.Properties["GeneratedScanReceiverMarker"],StringComparer.Ordinal);
        if(receivers.Count==0){return null;}
        if(SyntaxFactory.ParseStatement("{"+markedBody+"}") is not BlockSyntax block||block.ContainsDiagnostics){return null;}
        static string Literal(string value)=>Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value,true);
        var location=$"new global::Seamless.Execution.QueryProfileCallSite({Literal(site.Path)},{site.Start},{site.Length},{Literal(site.Caller)})";
        var compilation=target.SemanticModel.Compilation;
        var transactionRows=compilation.GetTypeByMetadataName("Seamless.Transactions.Collections.TransactionRows`2");
        var databaseRows=compilation.GetTypeByMetadataName("Seamless.Database.DatabaseRows`2");
        var replacements=new Dictionary<ExpressionSyntax,(string Method,ArgumentSyntax Input)>();
        foreach(var scans in PlanSourceLocation.ScanSites(block).GroupBy(scan=>scan.Marker,StringComparer.Ordinal)){
            var sources=scans.Take(2).ToArray();
            var matches=receivers[scans.Key].Take(2).ToArray();
            if(sources.Length!=1||matches.Length!=1){continue;}
            var source=sources[0].Source;
            var measured=source switch{
                InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Iterate"}}=>"IterateMeasured",
                InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax{Name.Identifier.ValueText:"IterateParallel"}}
                    when transactionRows?.GetMembers("IterateParallelMeasured").Length>0=>"IterateParallelMeasured",
                InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax{Name.Identifier.ValueText:"GetLongCount"}}
                    when databaseRows?.GetMembers("GetLongCountMeasured").Length>0=>"GetLongCountMeasured",
                IdentifierNameSyntax when transactionRows?.GetMembers("EnumerateMeasured").Length>0=>"EnumerateMeasured",
                _=>null
            };
            if(measured is null){continue;}
            var metadata=$"new global::Seamless.Execution.QueryProfileTarget({Literal(plan.MethodKey)},{Literal(plan.SourceHash)},{Literal(plan.GeneratedBodyHash)},{location},{Literal(matches[0].Id)})";
            replacements.Add(source,(measured,SyntaxFactory.Argument(SyntaxFactory.ParseExpression($"new global::Seamless.Execution.QueryScanInput({metadata})"))));
        }
        if(replacements.Count==0){return null;}
        var rewritten=block.ReplaceNodes(replacements.Keys,(original,current)=>{
            var (method,input)=replacements[original];
            if(current is InvocationExpressionSyntax call&&call.Expression is MemberAccessExpressionSyntax access){
                return call.WithExpression(access.WithName(SyntaxFactory.IdentifierName(method)))
                    .WithArgumentList(call.ArgumentList.AddArguments(input));
            }
            var enumerate=SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,current.WithoutTrivia(),
                SyntaxFactory.IdentifierName(method));
            return SyntaxFactory.InvocationExpression(enumerate,SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(input)))
                .WithTriviaFrom(current);
        });
        return string.Concat(rewritten.Statements.Select(statement=>statement.ToFullString()));
    }

    private static (string Body,ExecutionPlanDocument Plan,string? ResultProbe)? InstrumentStageOperators(Linq傍受対象型 target,ExecutionPlanDocument finalPlan,string stage,
        string expression,bool finishWithStage=false,bool normalized=false,IReadOnlyDictionary<string,string>? selectTypes=null){
        // 遅延列や名前付きクエリでは、結果の消費が終わるまで計測区間を保つ。
        var probeContract=target.SemanticModel.Compilation.GetTypeByMetadataName("Seamless.Execution.RegionProbe");
        if(finalPlan.CallSite is not {} site||!QueryProfileSource.Available(target)||probeContract is null
            ||probeContract.GetMembers("WhereInput").Length==0){return null;}
        var whereTransfer=probeContract.GetMembers("WhereInput").OfType<IMethodSymbol>().Any(method=>method.Parameters.Length==2
            &&method.Parameters[1].Type.SpecialType==SpecialType.System_String);
        var stagePorts=target.SemanticModel.Compilation.GetTypeByMetadataName("Seamless.Execution.QueryProfiler")?.GetMembers("EnterStage").Length is >0;
        if(finishWithStage&&!stagePorts){return null;}
        const string returnPrefix="return ";
        var code=returnPrefix+expression+";";
        if(OptimizationStageGraphs.FromCode(code) is not {Complete:true,Nodes:var graph}||
            graph.Length<2||graph[0].Kind!="Input"
            ||!finishWithStage&&graph[graph.Length-1].Label is not ("ToArray" or "ToList" or "Sum" or "Count" or "LongCount")){
            return null;
        }
        var operators=graph.Where(node=>node.Kind=="Operator").ToArray();
        if(operators[operators.Length-1].Label is "ToArray" or "ToList" or "Sum" or "Count" or "LongCount"){operators=operators.Take(operators.Length-1).ToArray();}
        if(operators.Any(node=>node.Label is not ("Where" or "Select" or "SelectMany" or "Distinct" or "Join"
            or "Take" or "Skip" or "TakeWhile" or "SkipWhile" or "TakeLast" or "SkipLast" or "Reverse"
            or "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending"
            or "ProjectRows" or "AsEnumerable" or "Append" or "Prepend" or "Cast" or "OfType" or "Contains" or "MinBy" or "MaxBy"))){return null;}
        var filters=operators.Where(node=>node.Label=="Where").ToList();
        if(filters.Count>4){return null;}
        var syntax=SyntaxFactory.ParseExpression(expression);
        if(syntax.ContainsDiagnostics){return null;}
        var terminal=graph[graph.Length-1];
        var supportsValues=stagePorts&&QueryProfileSource.SupportsOperatorValues(target.SemanticModel.Compilation);
        LambdaExpressionSyntax? countPredicate=null;
        if(supportsValues&&terminal.Label is ("Count" or "LongCount")&&terminal.Inputs.Length==1
            &&StripParentheses(syntax) is InvocationExpressionSyntax terminalCall
            &&terminalCall.ArgumentList.Arguments.LastOrDefault()?.Expression is LambdaExpressionSyntax{ExpressionBody:not null,Modifiers.Count:0} terminalLambda
            &&SingleParameter(terminalLambda) is not null){
            countPredicate=terminalLambda;
        }
        if(!finishWithStage&&graph.Length<3&&countPredicate is null){return null;}
        var joinNodes=operators.Where(node=>node.Label=="Join"&&node.Start.HasValue).ToDictionary(node=>node.Start!.Value);
        var joins=StageJoinCalls(syntax,normalized)
            .Where(call=>joinNodes.ContainsKey(((MemberAccessExpressionSyntax)call.Expression).Name.SpanStart+returnPrefix.Length)).ToArray();
        if(joins.Length!=joinNodes.Count){return null;}
        var names=new HashSet<string>(syntax.DescendantTokens().Where(token=>token.IsKind(SyntaxKind.IdentifierToken)).Select(token=>token.ValueText),
            StringComparer.Ordinal);
        names.UnionWith(target.Method.Parameters.Select(parameter=>parameter.Name));
        names.UnionWith(target.Method.TypeParameters.Select(parameter=>parameter.Name));
        string Name(string prefix){
            var name=prefix;
            for(var i=1;!names.Add(name);i++){name=prefix+i;}
            return name;
        }
        var stageMethod=finalPlan.MethodKey+" ["+stage+"]";
        if(stageMethod.Length>4096||site.Path.Length is 0 or >4096||site.Caller.Length is 0 or >4096){return null;}
        var profiler=Name("__stageProfiler");
        var region=Name("__stageRegion");
        var probe=Name("__stageProbe");
        var value=Name("__stageValue");
        var error=Name("__stageError");
        var predicates=new Dictionary<LambdaExpressionSyntax,(int Index,string Parameter)>();
        for(var index=0;index<filters.Count;index++){
            var call=syntax.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().FirstOrDefault(invocation=>
                invocation.Expression is MemberAccessExpressionSyntax member&&member.Name.SpanStart+returnPrefix.Length==filters[index].Start);
            var predicate=call?.ArgumentList.Arguments.LastOrDefault()?.Expression;
            if(predicate is not LambdaExpressionSyntax{Modifiers.Count:0} lambda){return null;}
            var parameter=SingleParameter(lambda);
            if(parameter is null){return null;}
            predicates.Add(lambda,(index,parameter));
        }
        var valueProbe=probeContract.GetMembers("Where").OfType<IMethodSymbol>().Any(method=>method.Arity==1);
        var selectors=new Dictionary<LambdaExpressionSyntax,(OptimizationStageNode Node,string Parameter,TypeSyntax ResultType)>();
        if((normalized||selectTypes is {Count:>0})&&supportsValues){
            var selectNodes=operators.Where(node=>node.Label=="Select"&&node.Start.HasValue).ToDictionary(node=>node.Start!.Value);
            foreach(var call in syntax.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()){
                if(call.Expression is not MemberAccessExpressionSyntax access
                    ||!selectNodes.TryGetValue(access.Name.SpanStart+returnPrefix.Length,out var node)
                    ||call.ArgumentList.Arguments.LastOrDefault()?.Expression is not LambdaExpressionSyntax{ExpressionBody:not null,Modifiers.Count:0} lambda
                    ||SingleParameter(lambda) is not{} parameter){continue;}
                TypeSyntax? resultType=null;
                if(normalized&&access.Expression.ToString()=="global::System.Linq.Enumerable"
                    &&access.Name is GenericNameSyntax{TypeArgumentList.Arguments.Count:2} generic&&call.ArgumentList.Arguments.Count==2
                    &&!generic.TypeArgumentList.Arguments.Any(type=>type is IdentifierNameSyntax{Identifier.Text:"dynamic"})){
                    resultType=generic.TypeArgumentList.Arguments[1];
                }else if(selectTypes?.TryGetValue(node.Id,out var name)==true){
                    resultType=SyntaxFactory.ParseTypeName(name);
                }
                if(resultType is not null&&!resultType.ContainsDiagnostics){
                    selectors.Add(lambda,(node,parameter,resultType));
                }
            }
        }
        var joinTransfer=stagePorts&&joinNodes.Count>0
            &&target.SemanticModel.Compilation.GetTypeByMetadataName("Seamless.Linq.JoinStageMeasurement")?.GetMembers("JoinAtObserved").Length is >0;
        var nestedAny=new Dictionary<InvocationExpressionSyntax,(OptimizationStageNode Node,string? Branch)>();
        var nestedWhere=new Dictionary<int,(string Source,string Any)>();
        var profileGraph=graph;
        if(supportsValues
            &&OptimizationStageGraphs.FromCode(code,includeProjectionValues:true) is {Complete:true,Nodes:var projectionGraph}){
            var outerIds=new HashSet<string>(graph.Select(node=>node.Id),StringComparer.Ordinal);
            var projectionNodes=projectionGraph.ToDictionary(node=>node.Id,StringComparer.Ordinal);
            var nestedNodes=projectionGraph.Where(node=>node.Label=="Any"&&node.Start.HasValue&&!outerIds.Contains(node.Id)
                &&node.Inputs.Length==1)
                .ToDictionary(node=>node.Start!.Value);
            foreach(var call in syntax.DescendantNodes().OfType<InvocationExpressionSyntax>()){
                if(call.Expression is not MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Any"} access
                    ||access.Expression.ToString()!="global::System.Linq.Enumerable"
                    ||call.ArgumentList.Arguments.Any(argument=>argument.NameColon is not null)
                    ||!nestedNodes.TryGetValue(access.Name.SpanStart+returnPrefix.Length,out var node)){continue;}
                var input=projectionNodes[node.Inputs[0]];
                var arguments=call.ArgumentList.Arguments;
                if(arguments.Count==2){
                    if(input.Kind!="Input"
                        ||arguments[1].Expression is not LambdaExpressionSyntax{ExpressionBody:not null,Modifiers.Count:0} predicate
                        ||SingleParameter(predicate) is null){continue;}
                }else{
                    if(!whereTransfer||arguments.Count!=1||filters.Count==4||input.Label!="Where"||input.Inputs.Length!=1
                        ||projectionNodes[input.Inputs[0]].Kind!="Input"
                        ||StripParentheses(arguments[0].Expression) is not InvocationExpressionSyntax where
                        ||where.Expression is not MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Where"} whereAccess
                        ||whereAccess.Expression.ToString()!="global::System.Linq.Enumerable"||where.ArgumentList.Arguments.Count!=2
                        ||whereAccess.Name.SpanStart+returnPrefix.Length!=input.Start
                        ||where.ArgumentList.Arguments[1].Expression is not LambdaExpressionSyntax{ExpressionBody:not null,Modifiers.Count:0} filter
                        ||SingleParameter(filter) is not {} parameter
                        ||predicates.ContainsKey(filter)){continue;}
                    predicates.Add(filter,(filters.Count,parameter));
                    nestedWhere.Add(filters.Count,(input.Inputs[0],node.Id));
                    filters.Add(input);
                }
                var condition=projectionGraph.FirstOrDefault(candidate=>candidate.Kind=="Conditional"&&candidate.Inputs.Length==2
                    &&candidate.Inputs.Contains(node.Id,StringComparer.Ordinal));
                nestedAny.Add(call,(node,condition is null?null:condition.Inputs[0]==node.Id?"True":"False"));
            }
            if(nestedAny.Count>0){profileGraph=projectionGraph;}
        }
        if(filters.Count==0&&selectors.Count==0&&!joinTransfer&&countPredicate is null&&nestedAny.Count==0){return null;}
        OptimizationStageNode JoinNode(InvocationExpressionSyntax call)=>
            joinNodes[((MemberAccessExpressionSyntax)call.Expression).Name.SpanStart+returnPrefix.Length];
        // 名前付きクエリは計測の有無で同じメソッドに束縛されることを検証する。
        var joinOnly=joins.Length==0?expression:syntax.ReplaceNodes(joins,(original,visited)=>
            InstrumentJoinCall(original,visited,joinTransfer&&JoinNode(original).Inputs.Length==2?"null":null)).ToFullString();
        var sampledNodes=new HashSet<string>(selectors.Values.Select(selector=>selector.Node.Id),StringComparer.Ordinal);
        if(countPredicate is not null){sampledNodes.Add(terminal.Id);}
        var measuredSources=new HashSet<string>(sampledNodes,StringComparer.Ordinal);
        measuredSources.UnionWith(filters.Select(filter=>filter.Id));
        if(joinTransfer){measuredSources.UnionWith(joinNodes.Values.Where(node=>node.Inputs.Length==2).Select(node=>node.Id));}
        var inputNodes=new HashSet<string>(graph.Where(node=>node.Kind=="Input").Select(node=>node.Id),StringComparer.Ordinal);
        string? MeasuredUpstream(OptimizationStageNode node)=>
            node.Inputs.Length==1&&measuredSources.Contains(node.Inputs[0])?Literal(node.Inputs[0]):null;
        string? ObserveJoin(OptimizationStageNode node){
            if(!joinTransfer||node.Inputs.Length!=2){return null;}
            var port=Name("__joinPort");
            var targetNode=Literal(node.Id);
            const string portKind="global::Seamless.Linq.JoinStageMeasurement.PortKind";
            return $"{port}=>{{switch({port}){{case {portKind}.Left:{Input(node.Inputs[0])}break;"
                +$"case {portKind}.Right:{Input(node.Inputs[1])}break;"
                +$"case {portKind}.Output:{probe}.Flow({targetNode},true,null);break;}}}}";

            string Input(string source){
                var sourceNode=Literal(source);
                // Join が入力そのものを進めたときだけソースの送出を記録する。
                var direct=inputNodes.Contains(source);
                var upstream=direct||measuredSources.Contains(source)?sourceNode:"null";
                return (direct?$"{probe}.Flow({sourceNode},true,null);":"")+$"{probe}.Flow({targetNode},false,{upstream});";
            }
        }
        // 元の式の位置を使い、複数の計測を挿入しても結合の識別子を保つ。
        var anyMethod=Name("__stageAny");
        var observed=predicates.Keys.Cast<SyntaxNode>().Concat(selectors.Keys).Concat(joins).Concat(nestedAny.Keys);
        if(countPredicate is not null){observed=observed.Append(countPredicate);}
        var measured=syntax.ReplaceNodes(observed,(original,rewritten)=>{
            if(original is InvocationExpressionSyntax invocation){
                var current=(InvocationExpressionSyntax)rewritten;
                if(!nestedAny.TryGetValue(invocation,out var any)){
                    return InstrumentJoinCall(invocation,current,ObserveJoin(JoinNode(invocation)));
                }
                var nodeId=Literal(any.Node.Id);
                var observedCall=current;
                if(current.ArgumentList.Arguments.Count==2){
                    var predicate=(LambdaExpressionSyntax)current.ArgumentList.Arguments[1].Expression;
                    var sourceId=Literal(any.Node.Inputs[0]);
                    var input=$"{probe}.Flow({sourceId},true,null);{probe}.Flow({nodeId},false,{sourceId},{SingleParameter(predicate)});";
                    var result=StripParentheses(predicate.ExpressionBody!) is ThrowExpressionSyntax thrown
                        ?$"throw {thrown.Expression};":$"return {predicate.ExpressionBody};";
                    observedCall=current.ReplaceNode(predicate,predicate.WithBody(SyntaxFactory.ParseStatement($"{{{input}{result}}}")));
                }
                return SyntaxFactory.ParseExpression($"{anyMethod}({observedCall},{nodeId})").WithTriviaFrom(current);
            }
            var lambda=(LambdaExpressionSyntax)rewritten;
            if(ReferenceEquals(original,countPredicate)){
                var upstream=MeasuredUpstream(terminal);
                var input=string.Empty;
                if(inputNodes.Contains(terminal.Inputs[0])){
                    upstream=Literal(terminal.Inputs[0]);
                    input=$"{probe}.Flow({upstream},true,null);";
                }
                input+=$"{probe}.Flow({Literal(terminal.Id)},false,{upstream??"null"},{SingleParameter(lambda)});";
                var predicateBody=lambda.ExpressionBody!;
                if(StripParentheses(predicateBody) is ThrowExpressionSyntax thrown){
                    return lambda.WithBody(SyntaxFactory.ParseStatement($"{{{input}throw {thrown.Expression};}}"));
                }
                return lambda.WithBody(SyntaxFactory.ParseStatement($"{{{input}return {predicateBody};}}"));
            }
            if(selectors.TryGetValue((LambdaExpressionSyntax)original,out var selector)){
                var node=Literal(selector.Node.Id);
                var upstream=MeasuredUpstream(selector.Node)??"null";
                var input=$"{probe}.Flow({node},false,{upstream},{selector.Parameter});";
                if(StripParentheses(lambda.ExpressionBody!) is ThrowExpressionSyntax thrown){
                    return lambda.WithBody(SyntaxFactory.ParseStatement($"{{{input}throw {thrown.Expression};}}"));
                }
                var selected=Name("__selectValue");
                return lambda.WithBody(SyntaxFactory.ParseStatement(
                    $"{{{input}"
                    +$"{selector.ResultType} {selected}={lambda.ExpressionBody};"
                    +$"{probe}.Flow({node},true,null,{selected});return {selected};}}"));
            }
            var passed=Name("__wherePassed");
            var (index,parameter)=predicates[(LambdaExpressionSyntax)original];
            // 述語の呼び出しは値の受け渡しを示す。途中の未計測演算を越える辺や判定の成功は推定しない。
            var whereUpstream=whereTransfer?MeasuredUpstream(filters[index]):null;
            var sourceOutput=string.Empty;
            var transfer=string.Empty;
            if(nestedWhere.TryGetValue(index,out var nested)){
                whereUpstream=Literal(nested.Source);
                sourceOutput=$"{probe}.Flow({whereUpstream},true,null);";
                // 引数なしの Any が直に消費する Where では、通過した行だけが次の入力になる。
                transfer=$"if({passed}){{{probe}.Flow({Literal(nested.Any)},false,{Literal(filters[index].Id)},{parameter});}}";
            }
            var upstreamArgument=whereUpstream is null?"":","+whereUpstream;
            var sample=valueProbe?","+parameter:"";
            var begin=$"{sourceOutput}{probe}.WhereInput({index}{upstreamArgument});";
            if(lambda.Block is{} predicateBlock){
                // 述語の後処理が正常に終わったときだけ判定を確定する。
                var end=Name("__whereCompleted");
                if(valueProbe){
                    var sampleName=Name("__whereInputValue");
                    begin+=$"var {sampleName}={parameter};";
                    sample=","+sampleName;
                }
                var returns=predicateBlock.DescendantNodes(node=>node is not(AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
                    .OfType<ReturnStatementSyntax>();
                var rewrittenBlock=predicateBlock.ReplaceNodes(returns,(_,statement)=>
                    SyntaxFactory.ParseStatement($"{{{passed}=({statement.Expression});goto {end};}}").WithTriviaFrom(statement));
                return lambda.WithBody(SyntaxFactory.ParseStatement(
                    $"{{{begin}bool {passed};{rewrittenBlock}{end}:;{probe}.Where({index},{passed}{sample});return {passed};}}"));
            }
            if(StripParentheses(lambda.ExpressionBody!) is ThrowExpressionSyntax thrownPredicate){
                return lambda.WithBody(SyntaxFactory.ParseStatement($"{{{begin}throw {thrownPredicate.Expression};}}"));
            }
            return lambda.WithBody(SyntaxFactory.ParseStatement(
                $"{{{begin}bool {passed}={lambda.ExpressionBody};{probe}.Where({index},{passed}{sample});{transfer}return {passed};}}"));
        });
        static string Literal(string text)=>Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(text,true);
        static string? SingleParameter(LambdaExpressionSyntax lambda)=>lambda switch{
            SimpleLambdaExpressionSyntax simple=>simple.Parameter.Identifier.Text,
            ParenthesizedLambdaExpressionSyntax parenthesized when parenthesized.ParameterList.Parameters.Count==1
                =>parenthesized.ParameterList.Parameters[0].Identifier.Text,
            _=>null
        };
        var bodyHash=ExecutionPlanWriter.Hash(measured.ToFullString());
        var branches=nestedAny.Values.ToDictionary(item=>item.Node.Id,item=>item.Branch,StringComparer.Ordinal);
        sampledNodes.UnionWith(branches.Keys);
        var nodes=profileGraph.Select(node=>{
            var properties=new Dictionary<string,string>();
            if(sampledNodes.Contains(node.Id)){properties.Add("GeneratedOperatorValueFlow","True");}
            if(branches.TryGetValue(node.Id,out var branch)&&branch is not null){properties.Add("GeneratedProjectionBranch",branch);}
            if(branches.ContainsKey(node.Id)&&profileGraph.FirstOrDefault(parent=>parent.Kind=="LogicalBinary"&&parent.Inputs.Contains(node.Id,StringComparer.Ordinal)) is {} logical){
                properties.Add("GeneratedProjectionOperand",logical.Inputs[0]==node.Id?"Left":"Right");
            }
            return new ExecutionPlanNode(node.Id,node.Kind=="Input"?"EnumeratedInput":"PipelineStage",node.Label,node.Inputs,
                null,null,node.Start??0,node.Length??0,properties){Layer="Selected"};
        }).ToArray();
        var plan=finalPlan with{
            MethodKey=stageMethod,GeneratedBodyHash=bodyHash,Nodes=nodes,
            Edges=nodes.SelectMany(node=>node.Inputs.Select((input,index)=>new ExecutionPlanEdge(input,node.Id,"SelectedReference",
                node.Label=="Join"&&node.Inputs.Length==2?(index==0?"outer":"inner"):"source"))).ToArray(),
            Trace=new OptimizationTraceCollector(stageMethod).CreateDocument(),GeneratedCode=null,ProfiledGeneratedCode=null
        };
        var metadata=$"new global::Seamless.Execution.QueryProfileTarget({Literal(stageMethod)},{Literal(plan.SourceHash)},{Literal(bodyHash)},"+
            $"new global::Seamless.Execution.QueryProfileCallSite({Literal(site.Path)},{site.Start},{site.Length},{Literal(site.Caller)}),{Literal(nodes[nodes.Length-1].Id)})";
        var ids="new string[]{ "+string.Join(",",filters.Select(node=>Literal(node.Id)))+" }";
        // 先行する Where の記録で Select の先頭イベントが埋もれないよう、ポート単位で確保する。
        var enter=stagePorts?$"{profiler}.EnterStage({metadata},{ids})":$"{profiler}.Enter({metadata},false,false,{ids})";
        var anyNode=Name("__stageAnyNode");
        var anyMatched=Name("__stageAnyMatched");
        var anyHelper=nestedAny.Count==0?string.Empty:$$"""
            bool {{anyMethod}}(bool {{anyMatched}},string {{anyNode}}){
                {{probe}}.Flow({{anyNode}},true,null,{{anyMatched}});
                return {{anyMatched}};
            }
            """;
        if(finishWithStage&&countPredicate is null){
            return ($$"""
                var {{profiler}}=global::Seamless.Execution.QueryProfiler.Current;
                if({{profiler}} is null){return {{joinOnly}};}
                var {{probe}}=new global::Seamless.Execution.RegionProbe({{enter}});
                {{anyHelper}}
                return {{measured}};
                """,plan,nestedAny.Count==0?null:anyMethod);
        }
        var observeResult=countPredicate is null?"":$"{probe}.Flow({Literal(terminal.Id)},true,null,{value});";
        var body=$$"""
                        var {{profiler}}=global::Seamless.Execution.QueryProfiler.Current;
                        if({{profiler}} is null){return {{joinOnly}};}
                        using var {{region}}={{enter}};
                        var {{probe}}=new global::Seamless.Execution.RegionProbe({{region}});
                        {{anyHelper}}
                        try{
                            {{target.ReturnTypeName}} {{value}}={{measured}};
                            {{observeResult}}
                            {{region}}.Succeeded();
                            return {{value}};
                        }catch(global::System.Exception {{error}}){
                            {{region}}.Fail({{error}});
                            throw;
                        }
            """;
        return (body,plan,nestedAny.Count==0?null:anyMethod);
    }
}
