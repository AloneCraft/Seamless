using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Threading;

namespace Seamless.FLinq.Generator;

public sealed partial class FLinqIncrementalGenerator{
    // DB 生成器の名前付き入口だけに接続する。利用者のプロパティや通常の傍受は変更しない。
    private static string? BuildStandaloneView(MethodDeclarationSyntax declaration,SemanticModel model,CancellationToken cancellation){
        if(!declaration.Identifier.ValueText.StartsWith("ReadQuery",StringComparison.Ordinal)||
            declaration.ExpressionBody?.Expression is not MemberAccessExpressionSyntax access||
            model.GetSymbolInfo(access,cancellation).Symbol is not IPropertySymbol{GetMethod:{} getter}||
            model.GetDeclaredSymbol(declaration,cancellation) is not{Parameters.Length:1} method||
            !LinqRewrite判定(getter,model.Compilation)){return null;}
        var analysis=LinqExpressionAnalyzer.Analyze(method,model.Compilation);
        if(!analysis.HasEnumerableCall){return null;}
        var helper=method.ContainingType;
        var entryName=method.Name.Substring("Read".Length);
        var entry=helper.GetMembers(entryName).OfType<IMethodSymbol>().SingleOrDefault();
        var invocation=entry?.DeclaringSyntaxReferences.SingleOrDefault()?.GetSyntax(cancellation).DescendantNodes()
            .OfType<InvocationExpressionSyntax>().SingleOrDefault(call=>call.Expression is IdentifierNameSyntax name&&name.Identifier.ValueText==method.Name);
        if(invocation is null){return null;}
        var parameter=method.Parameters[0];
        var reader=parameter.Type.ToDisplayString(完全修飾形式);
        var target=new Linq傍受対象型(method.Name,entryName,"",method,method,invocation,helper,model,
            [new InterceptParameterSpec(parameter.Name,reader)],LinqConfigurationResolver.Resolve(getter,model.Compilation),analysis,
            isLocalMethodInterception:true){StandaloneView=getter};
        if(!AnonymousTupleRegistry.IsSafeTarget(target,out _)){return null;}
        var state=new GenerationState(target);
        var fragments=new LinqFragmentBuilder(new GenerationPipeline(state));
        if(!fragments.TryBuild(target,out var helpers,out var body,state.EmittedUnsafeAccessors)||state.GeneratedFragments.Count==0){return null;}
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
        builder.AppendLine($"    static partial void Optimize{entryName}({reader} reader,ref {target.ReturnTypeName}? rows)=>rows={implementation}.Read(reader);");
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
        return GeneratedControlFlowCapture.Complete(source,[target],plans.ToArray());
    }
}
