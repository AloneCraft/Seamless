using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Threading;

namespace Seamless.FLinq.Generator;

public sealed partial class FLinqIncrementalGenerator{
    // DB 生成器の名前付き入口だけに接続し、利用者のメンバーと一般の傍受には手を加えない。
    private static string? BuildStandaloneView(MethodDeclarationSyntax declaration,SemanticModel model,CancellationToken cancellation){
        if(!declaration.Identifier.ValueText.StartsWith("ReadQuery",StringComparison.Ordinal)||
            declaration.ExpressionBody?.Expression is not {} readExpression||
            model.GetDeclaredSymbol(declaration,cancellation) is not{Parameters.Length:>0} method){return null;}
        var referenced=model.GetSymbolInfo(readExpression,cancellation).Symbol;
        var isFunction=readExpression is InvocationExpressionSyntax;
        var query=referenced switch{
            IPropertySymbol{GetMethod:{} getter} when !isFunction=>getter,
            IMethodSymbol function when isFunction=>function.ReducedFrom??function,
            _=>null
        };
        if(query is null||!LinqRewrite判定(query,model.Compilation)){return null;}
        var analysis=LinqExpressionAnalyzer.Analyze(method,model.Compilation);
        if(!analysis.HasEnumerableCall){return null;}
        var helper=method.ContainingType;
        var entryName=method.Name.Substring("Read".Length);
        var entry=helper.GetMembers("Final"+entryName).OfType<IMethodSymbol>().SingleOrDefault()
            ??helper.GetMembers(entryName).OfType<IMethodSymbol>().SingleOrDefault();
        var invocation=entry?.DeclaringSyntaxReferences.SingleOrDefault()?.GetSyntax(cancellation).DescendantNodes()
            .OfType<InvocationExpressionSyntax>().SingleOrDefault(call=>call.Expression is IdentifierNameSyntax name&&name.Identifier.ValueText==method.Name);
        if(invocation is null){return null;}
        var parameter=method.Parameters[0];
        var reader=parameter.Type.ToDisplayString(完全修飾形式);
        var configuration=LinqConfigurationResolver.Resolve(query,model.Compilation) with{EmitOptimizationTrace=true};
        var parameters=method.Parameters.Select(item=>new InterceptParameterSpec(item.Name,item.Type.ToDisplayString(完全修飾形式))).ToArray();
        var target=new Linq傍受対象型(method.Name,entryName,"",method,method,invocation,helper,model,
            parameters,configuration,analysis,isLocalMethodInterception:true){StandaloneView=query};
        if(!AnonymousTupleRegistry.IsSafeTarget(target,out _)){return null;}
        var state=new GenerationState(target);
        var fragments=new LinqFragmentBuilder(new GenerationPipeline(state));
        if(!fragments.TryBuild(target,out var helpers,out var body,state.EmittedUnsafeAccessors)||state.GeneratedFragments.Count==0){return null;}
        // 生成した補助処理も含め、未展開の例外を含む入口は公開ビューに取り付けない。
        const string unsupported="global::Seamless.Linq.GeneratedCodeHelpers.UnsupportedLinqExpansion(";
        if(body.IndexOf(unsupported,StringComparison.Ordinal)>=0||helpers.IndexOf(unsupported,StringComparison.Ordinal)>=0){return null;}
        cancellation.ThrowIfCancellationRequested();
        body=QueryProbeMarkers.Strip(body);
        // 取り込んだ生成入口のオフセットは利用者ファイルの位置ではない。
        state.PlanOrigins.Clear();
        var attributes=new StringBuilder();
        var plans=new List<ExecutionPlanDraft>();
        ExecutionPlanWriter.Append(attributes,target,state,body,plans,out _);
        if(plans.Count==0){return null;}
        var builder=new StringBuilder("#nullable enable annotations\n#nullable disable warnings\nusing global::System.Linq;\nusing global::Seamless.Linq;\n");
        var ns=helper.ContainingNamespace.IsGlobalNamespace?"":helper.ContainingNamespace.ToDisplayString(完全修飾形式).Replace("global::","");
        if(ns.Length>0){builder.AppendLine("namespace "+ns+"{");}
        var implementation=helper.Name+"_"+method.Name;
        builder.AppendLine($"internal static partial class {helper.Name}{{");
        var readArguments=string.Join(",",method.Parameters.Select(item=>item.Name));
        if(isFunction){
            builder.AppendLine($"    static partial void Optimize{entryName}({target.InterceptorParameterList},ref object? result,ref bool optimized){{result={implementation}.Read({readArguments});optimized=true;}}");
        }else{
            builder.AppendLine($"    static partial void Optimize{entryName}({reader} reader,ref {target.ReturnTypeName}? rows)=>rows={implementation}.Read(reader);");
        }
        if(helper.GetMembers("Capture"+entryName).Length!=0){
            builder.AppendLine($"    static partial void Capture{entryName}(ref string? source)=>source={Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(body,true)};");
        }
        builder.AppendLine("}");
        builder.AppendLine($"file static class {implementation}{{");
        builder.AppendLine(QueryProbeMarkers.Strip(helpers));
        builder.Append(attributes);
        builder.AppendLine($"    internal static {target.ReturnTypeName} Read({target.InterceptorParameterList}){{");
        builder.AppendLine(body);
        builder.AppendLine("    }");
        builder.AppendLine("}");
        if(ns.Length>0){builder.AppendLine("}");}
        var source=builder.ToString();
        var tree=CSharpSyntaxTree.ParseText(source,(CSharpParseOptions)declaration.SyntaxTree.Options,
            path:declaration.SyntaxTree.FilePath+"."+method.Name+".FLinq.g.cs",cancellationToken:cancellation);
        var generated=model.Compilation.AddSyntaxTrees(tree).GetSemanticModel(tree);
        if(generated.GetDiagnostics(cancellationToken:cancellation).Any(item=>item.Severity==DiagnosticSeverity.Error)){return null;}
        var logical=BuildStandaloneStageExpression(model,declaration,helper,target,state,entryName,reader,ns,isFunction,"Logical",
            state.LogicalStageExpression,state.LogicalStageMethods,cancellation);
        var pipeline=BuildStandaloneStageExpression(model,declaration,helper,target,state,entryName,reader,ns,isFunction,"Pipeline",
            state.PipelineStageExpression,null,cancellation);
        var stageTrace=string.Empty;
        if(helper.GetMembers("CaptureStages"+entryName).Length!=0){
            var trace=state.Trace!.CreateDocument();
            var original=(query.AssociatedSymbol??query).DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellation).ToString();
            var logicalCode=logical.Length==0?null:$"return {state.LogicalStageExpression};";
            var pipelineCode=pipeline.Length==0?null:$"return {state.PipelineStageExpression};";
            var plan=plans[0].Document;
            var json=SerializeStageTrace(trace,original,logicalCode,pipelineCode,body,plan);
            plans[0]=plans[0] with{StageTrace=new(trace,original,logicalCode,pipelineCode,body,plan,json)};
            var traceBuilder=new StringBuilder();
            if(ns.Length>0){traceBuilder.AppendLine($"namespace {ns}{{");}
            traceBuilder.AppendLine($"internal static partial class {helper.Name}{{");
            traceBuilder.AppendLine($"    static partial void CaptureStages{entryName}(ref string? trace)=>trace={Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(json,true)};");
            traceBuilder.AppendLine("}");
            if(ns.Length>0){traceBuilder.AppendLine("}");}
            stageTrace=traceBuilder.ToString();
        }
        var measuredOriginal=BuildStandaloneStageExpression(model,declaration,helper,target,state,entryName,reader,ns,true,"MeasureOriginal",
            state.OriginalJoinStageExpression,null,cancellation);
        var measuredLogical=BuildStandaloneStageExpression(model,declaration,helper,target,state,entryName,reader,ns,true,"MeasureLogical",
            logical.Length==0?null:InstrumentStageJoin(state.LogicalStageExpression!),null,cancellation);
        var measuredPipeline=BuildStandaloneStageExpression(model,declaration,helper,target,state,entryName,reader,ns,true,"MeasurePipeline",
            pipeline.Length==0?null:InstrumentStageJoin(state.PipelineStageExpression!,normalized:true),null,cancellation);
        return GeneratedControlFlowCapture.Complete(source+logical+pipeline+stageTrace+measuredOriginal+measuredLogical+measuredPipeline,[target],plans.ToArray());
    }

    private static string BuildStandaloneStageExpression(SemanticModel model,MethodDeclarationSyntax declaration,
        INamedTypeSymbol helper,Linq傍受対象型 target,GenerationState state,string entryName,string reader,string ns,
        bool isFunction,string stage,string? expression,string[]? bindings,CancellationToken cancellation){
        if(expression is null||helper.GetMembers("Bind"+stage+entryName).Length==0){return string.Empty;}
        var source=new StringBuilder();
        if(ns.Length>0){source.AppendLine($"namespace {ns}{{");}
        source.AppendLine($"internal static partial class {helper.Name}{{");
        var stageName=stage+entryName;
        if(isFunction){
            var arguments=string.Concat(target.Method.Parameters.Skip(1).Select((parameter,index)=>
                $",({parameter.Type.ToDisplayString(完全修飾形式)})arguments[{index}]!"));
            source.AppendLine($"    static partial void Bind{stage}{entryName}({reader} reader,ref global::System.Func<object?[],object?>? execute)=>execute=arguments=>{stageName}(reader{arguments});");
        }else{
            source.AppendLine($"    static partial void Bind{stage}{entryName}({reader} reader,ref global::System.Func<object?>? execute)=>execute=()=>{stageName}(reader);");
        }
        source.AppendLine($"    internal static {target.ReturnTypeName} {stageName}({target.InterceptorParameterList}){{");
        foreach(var change in state.Trace!.CreateDocument().Events){
            if(stage=="MeasureOriginal"||(stage is "Logical" or "MeasureLogical")&&change.Layer!=OptimizationLayer.Syntax){continue;}
            source.AppendLine($"        // {change.RuleId}");
            source.AppendLine("        // 前 "+GeneratedExecutionAnnotations.Clean(change.Before));
            source.AppendLine("        // 後 "+GeneratedExecutionAnnotations.Clean(change.After));
        }
        source.AppendLine($"        return {expression};");
        source.AppendLine("    }");
        source.AppendLine("}");
        if(ns.Length>0){source.AppendLine("}");}

        var tree=CSharpSyntaxTree.ParseText("#nullable enable\nusing global::System.Linq;\nusing global::Seamless.Linq;\n"+source,
            (CSharpParseOptions)declaration.SyntaxTree.Options,cancellationToken:cancellation);
        var generated=model.Compilation.AddSyntaxTrees(tree).GetSemanticModel(tree);
        if(generated.GetDiagnostics(cancellationToken:cancellation).Any(item=>item.Severity==DiagnosticSeverity.Error)){return string.Empty;}
        var body=tree.GetRoot(cancellation).DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(method=>method.Identifier.ValueText==stageName).Body!;
        return (bindings is null||bindings.SequenceEqual(GetStandaloneStageMethodBindings(body,generated),StringComparer.Ordinal))
            ?"\n"+source.ToString():string.Empty;
    }

    private static string[] GetStandaloneStageMethodBindings(SyntaxNode node,SemanticModel model)=>
        node.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
            .Select(invocation=>model.GetSymbolInfo(invocation).Symbol as IMethodSymbol)
            .Select(method=>(method?.ReducedFrom??method)?.OriginalDefinition.ToDisplayString(完全修飾形式)??string.Empty)
            .ToArray();
}
