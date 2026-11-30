using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.FLinq.Generator;

public sealed partial class FLinqIncrementalGenerator {
    private static string? InstrumentStageJoin(string expression,bool normalized=false){
        var syntax=SyntaxFactory.ParseExpression(expression);
        var calls=syntax.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
            .Where(call=>call.Expression is MemberAccessExpressionSyntax{ Name.Identifier.ValueText:"Join" } access
                &&(access.Expression.ToString()=="global::System.Linq.Enumerable"||!normalized&&access.Expression.ToString()!="Enumerable")).ToArray();
        if(calls.Length==0){return null;}
        return syntax.ReplaceNodes(calls,static (_,visited)=>{
            var access=(MemberAccessExpressionSyntax)visited.Expression;
            var receiver=access.Expression.ToString();
            var method=SyntaxFactory.ParseExpression("global::Seamless.Linq.JoinStageMeasurement."+access.Name);
            var arguments=visited.ArgumentList.Arguments;
            if(receiver is not ("global::System.Linq.Enumerable" or "System.Linq.Enumerable")){
                arguments=arguments.Insert(0,SyntaxFactory.Argument(access.Expression));
            }
            return visited.WithExpression(method).WithArgumentList(visited.ArgumentList.WithArguments(arguments));
        }).ToFullString();
    }
    private static bool TryRenderOptimizationStageExpression(
        ExpressionSyntax expression,SemanticModel model,INamedTypeSymbol containingType,out string result) {
        result=string.Empty;
        // 生成クラスへ移動しても実行契約を保てる、同期の式本体を先に扱う。
        if(expression.DescendantNodesAndSelf().Any(static node=>node is QueryExpressionSyntax or ThisExpressionSyntax or BaseExpressionSyntax or AwaitExpressionSyntax)){
            return false;
        }
        foreach(var invocation in expression.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()){
            if(model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method
                ||(method.ReducedFrom??method).ContainingType.ToDisplayString()!="System.Linq.Enumerable"){
                return false;
            }
        }
        var accessors=new List<string>();
        result=RenderExpressionForGeneratedMethod(expression,model,containingType,accessors);
        return accessors.Count==0;
    }

    internal static string SerializeStageTrace(OptimizationTraceDocument trace,string? original,string? logical,string? pipeline,string finalBody,
        ExecutionPlanDocument? finalPlan,GeneratedPlanRange[]? finalRanges=null)=>
        NetStandardJson.Serialize(new{
            trace.SchemaVersion,trace.MethodKey,trace.Events,trace.LayerTerminations,trace.Summary,
            Stages=new{Original=original,AfterLogicalOptimization=logical,AfterPipelineOptimization=pipeline,Final=finalBody},
            StageGraphs=new{
                Original=OptimizationStageGraphs.FromCode(original),
                AfterLogicalOptimization=OptimizationStageGraphs.FromCode(logical),
                AfterPipelineOptimization=OptimizationStageGraphs.FromCode(pipeline),
                Final=OptimizationStageGraphs.FromPlan(finalPlan,finalBody,finalRanges)
            }
        });

    private static void WriteOptimizationStageMethods(StringBuilder builder,Linq傍受対象型 target,GenerationState state,string finalBody,
        List<ExecutionPlanDraft> plans,int previousPlanCount){
        var method=target.Method;
        if(!target.OptimizeLinq||!method.IsStatic||method.ReturnsVoid||method.ReturnsByRef||method.ReturnsByRefReadonly
            ||method.Parameters.Any(static parameter=>parameter.RefKind!=RefKind.None)){
            builder.AppendLine("    // [段階別実行] 未対応。戻り値を持つ static メソッドを対象とします。");
            return;
        }
        var original=string.Empty;
        var canRender=!method.IsAsync
            &&method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is MethodDeclarationSyntax{ExpressionBody.Expression:var expression}
            &&TryRenderOptimizationStageExpression(expression,target.SemanticModel.Compilation.GetSemanticModel(expression.SyntaxTree),target.EnclosingType,out original)
            &&state.LogicalStageExpression is not null;

        var trace=state.Trace!.CreateDocument();
        builder.AppendLine($"    internal static class {target.MethodName}_Steps {{");
        var finalPlan=plans.Count>previousPlanCount?plans[plans.Count-1].Document:null;
        var originalCode=canRender?$"return {original};":null;
        var logicalCode=canRender?$"return {state.LogicalStageExpression};":null;
        var pipelineCode=canRender&&state.PipelineStageExpression is {} stage?$"return {stage};":null;
        var json=SerializeStageTrace(trace,originalCode,logicalCode,pipelineCode,finalBody,finalPlan);
        if(finalPlan is not null){
            plans[plans.Count-1]=plans[plans.Count-1] with{StageTrace=new(trace,originalCode,logicalCode,pipelineCode,finalBody,finalPlan,json)};
        }
        var traceJson=Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(json,true);
        builder.AppendLine($"        public const string OptimizationTraceJson = {traceJson};");
        if(canRender){
            Write("Original",original,false);
            WriteMeasured("Original",original,false);
            Write("AfterLogicalOptimization",state.LogicalStageExpression!,true);
            WriteMeasured("AfterLogicalOptimization",state.LogicalStageExpression!,true);
        }
        if(canRender&&state.PipelineStageExpression is { } normalized){
            Write("AfterPipelineOptimization",normalized,true);
            WriteMeasured("AfterPipelineOptimization",normalized,true,normalized:true);
        }else{
            builder.AppendLine("        // [段階別実行] AfterPipelineOptimization はこのクエリ形状では未対応。");
        }
        var arguments=string.Join(", ",method.Parameters.Select(static parameter=>"@"+parameter.Name));
        Write("Final",$"{target.MethodName}{target.MethodTypeParameterList}({arguments})",true);
        builder.AppendLine("    }");

        void WriteMeasured(string stage,string expression,bool includeChanges,bool normalized=false){
            var entry="Measure"+stage;
            if(finalPlan is not null&&InstrumentStageWhere(target,finalPlan,stage,expression) is {} filter){
                builder.AppendLine($"        internal const string {entry}PlanJson = {filter.PlanLiteral};");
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

    private static (string Body,string PlanLiteral)? InstrumentStageWhere(Linq傍受対象型 target,ExecutionPlanDocument finalPlan,string stage,string expression){
        // 標準 LINQ の終端呼び出しの中で同期に評価する述語だけを測る。
        if(finalPlan.CallSite is not {} site||!QueryProfileSource.Available(target)||
            target.SemanticModel.Compilation.GetTypeByMetadataName("Seamless.Execution.RegionProbe")?.GetMembers("WhereInput").Length is not >0){return null;}
        var code=$"return {expression};";
        if(OptimizationStageGraphs.FromCode(code) is not {Complete:true,Nodes:var graph}||
            graph.Length<3||graph[0].Kind!="Input"||graph[graph.Length-1].Label is not ("ToArray" or "Sum")){
            return null;
        }
        var operators=graph.Skip(1).Take(graph.Length-2).ToArray();
        if(operators.Any(node=>node.Label is not ("Where" or "Select"))){return null;}
        var filters=operators.Where(node=>node.Label=="Where").ToArray();
        if(filters.Length is <1 or >4){return null;}
        if(SyntaxFactory.ParseStatement(code) is not ReturnStatementSyntax{Expression:{} syntax}||syntax.ContainsDiagnostics){return null;}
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
        var predicates=new Dictionary<LambdaExpressionSyntax,int>();
        for(var index=0;index<filters.Length;index++){
            var call=syntax.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().FirstOrDefault(invocation=>
                invocation.Expression is MemberAccessExpressionSyntax member&&member.Name.SpanStart==filters[index].Start);
            var predicate=call?.ArgumentList.Arguments.LastOrDefault()?.Expression;
            if(predicate is not SimpleLambdaExpressionSyntax{ExpressionBody:not null,Modifiers.Count:0} lambda){return null;}
            predicates.Add(lambda,index);
        }
        var measured=syntax.ReplaceNodes(predicates.Keys,(original,rewritten)=>{
            var passed=Name("__wherePassed");
            return rewritten.WithBody(SyntaxFactory.ParseStatement(
                $"{{{probe}.WhereInput({predicates[original]});bool {passed}={rewritten.ExpressionBody};{probe}.Where({predicates[original]},{passed});return {passed};}}"));
        });
        static string Literal(string text)=>Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(text,true);
        var bodyHash=ExecutionPlanWriter.Hash(measured.ToFullString());
        var nodes=graph.Select(node=>new ExecutionPlanNode(node.Id,node.Kind=="Input"?"EnumeratedInput":"PipelineStage",node.Label,node.Inputs,
            null,null,node.Start??0,node.Length??0,new()){Layer="Selected"}).ToArray();
        var plan=finalPlan with{
            MethodKey=stageMethod,GeneratedBodyHash=bodyHash,Nodes=nodes,
            Edges=nodes.SelectMany(node=>node.Inputs.Select(input=>new ExecutionPlanEdge(input,node.Id,"SelectedReference","source"))).ToArray(),
            Trace=new OptimizationTraceCollector(stageMethod).CreateDocument(),GeneratedCode=null,ProfiledGeneratedCode=null
        };
        var metadata=$"new global::Seamless.Execution.QueryProfileTarget({Literal(stageMethod)},{Literal(plan.SourceHash)},{Literal(bodyHash)},"+
            $"new global::Seamless.Execution.QueryProfileCallSite({Literal(site.Path)},{site.Start},{site.Length},{Literal(site.Caller)}),{Literal(nodes[nodes.Length-1].Id)})";
        var ids=string.Join(",",filters.Select(node=>Literal(node.Id)));
        var body=$$"""
                        var {{profiler}}=global::Seamless.Execution.QueryProfiler.Current;
                        if({{profiler}} is null){return {{expression}};}
                        using var {{region}}={{profiler}}.Enter({{metadata}},false,false,new string[]{ {{ids}} });
                        var {{probe}}=new global::Seamless.Execution.RegionProbe({{region}});
                        try{
                            {{target.ReturnTypeName}} {{value}}={{measured}};
                            {{region}}.Succeeded();
                            return {{value}};
                        }catch(global::System.Exception {{error}}){
                            {{region}}.Fail({{error}});
                            throw;
                        }
            """;
        return (body,Literal(NetStandardJson.Serialize(plan)));
    }
}
