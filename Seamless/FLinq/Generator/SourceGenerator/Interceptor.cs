using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
// #define FLinq_ENUMERATOR_MODE  // コメントを外すと常に Enumerator struct 方式になる（フラットループ無効化）
using Microsoft.CodeAnalysis.Text;
namespace Seamless.FLinq.Generator;

[Generator]
public sealed partial class FLinqIncrementalGenerator:IIncrementalGenerator {
    private static readonly DiagnosticDescriptor ViewInliningSkipped=new("FLINQ011","ビューまたは関数の本体を取り込めません",
        "{0} の最適化を見送りました。{1}","Seamless.FLinq",DiagnosticSeverity.Info,true);
    private static readonly DiagnosticDescriptor NavigationOutsideQuery=new("FLINQ010","外部キーの読み取り元を特定できません",
        "{0}","Seamless.FLinq",DiagnosticSeverity.Error,true);
    private static void CheckNavigation(SourceProductionContext context,Compilation analysis,Compilation input,bool enabled,int level){
        var names=new HashSet<string>(StringComparer.Ordinal);
        foreach(var tree in analysis.SyntaxTrees.Except(input.SyntaxTrees)){
            if(!tree.FilePath.EndsWith(".Container.g.cs",StringComparison.Ordinal)){continue;}
            foreach(var property in tree.GetRoot(context.CancellationToken).DescendantNodes().OfType<PropertyDeclarationSyntax>()){
                if(property.Parent is ExtensionBlockDeclarationSyntax&&property.AttributeLists.Count!=0){names.Add(property.Identifier.ValueText);}
            }
        }
        if(names.Count==0){return;}
        foreach(var tree in input.SyntaxTrees){
            SemanticModel? model=null;
            foreach(var access in tree.GetRoot(context.CancellationToken).DescendantNodes().OfType<SimpleNameSyntax>()){
                if(!names.Contains(access.Identifier.ValueText)){continue;}
                model??=analysis.GetSemanticModel(tree);
                if(model.GetSymbolInfo(access,context.CancellationToken).Symbol is not IPropertySymbol property||MemberBodyInlining.NavigationHelper(property) is null){continue;}
                var declaration=access.Ancestors().FirstOrDefault(node=>node is MethodDeclarationSyntax or PropertyDeclarationSyntax);
                var message=!enabled||level!=3?"外部キーの拡張プロパティには FLinq の最終段階での展開が必要です。"
                    :access.Parent is not MemberAccessExpressionSyntax||declaration is null||model.GetDeclaredSymbol(declaration,context.CancellationToken) is not{} owner||!MemberBodyInlining.IsDatabaseQueryMember(owner)
                    ?"外部キーの拡張プロパティは IReader のビュー・関数の中で行を指定して使用してください。":null;
                if(message is not null){context.ReportDiagnostic(Diagnostic.Create(NavigationOutsideQuery,access.GetLocation(),message));}
            }
        }
    }
    private const string InterceptsLocationAttributeSource = """
        #nullable enable
        namespace System.Runtime.CompilerServices {
            [global::System.AttributeUsage(global::System.AttributeTargets.Method,AllowMultiple=true)]
            internal sealed class InterceptsLocationAttribute : global::System.Attribute {
                public InterceptsLocationAttribute(int version,string data){
                    this.Version=version;
                    this.Data=data;
                }
                public int Version { get; }
                public string Data { get; }
            }
        }
        """;

    private const string LinqRewriteAttributesSource = """
        #nullable enable
        namespace Seamless.FLinq {
            [global::System.AttributeUsage(global::System.AttributeTargets.Method,AllowMultiple=false)]
            internal sealed class ExecutionPlanAttribute:global::System.Attribute{
                public ExecutionPlanAttribute(int schemaVersion,string data){this.SchemaVersion=schemaVersion;this.Data=data;}
                public int SchemaVersion{get;}
                public string Data{get;}
            }
            [global::System.Flags]
            internal enum LinqOptimizations {
                None=0,
                Rewrite=1,
                PipelineFusion=2,
                PredicatePushdown=4,
                ProjectionMerge=8,
                All=Rewrite|PipelineFusion|PredicatePushdown|ProjectionMerge,
            }
            internal enum LinqConvergenceMode {
                Legacy=0,
                GlobalFixedPoint=1,
            }
            [global::System.Flags]
            internal enum LinqInstrumentation {
                None = 0,
                Counter = 1,
            }
            [global::System.AttributeUsage(global::System.AttributeTargets.Assembly|global::System.AttributeTargets.Class|global::System.AttributeTargets.Method|global::System.AttributeTargets.Field,AllowMultiple=false)]
            internal sealed class LinqInterceptAttribute : global::System.Attribute {
                public LinqInterceptAttribute(){}
                public LinqInterceptAttribute(bool optimizeLinq){
                    this.Expand=optimizeLinq;
                }
                public LinqInterceptAttribute(bool optimizeLinq,LinqInstrumentation instrumentation):this(optimizeLinq){
                    this.Instrumentation=instrumentation;
                }
                public bool OptimizeLinq => this.Expand;
                public bool Intercept => this.Expand;
                public bool Expand { get; set; } = true;
                public bool Reuse { get; set; } = true;
                public bool Hoist { get; set; } = true;
                public LinqInstrumentation Instrumentation { get; set; }
                public LinqOptimizations Optimizations { get; set; } = LinqOptimizations.All;
                public LinqConvergenceMode ConvergenceMode { get; set; } = LinqConvergenceMode.Legacy;
                public bool EmitOptimizationTrace { get; set; }
                public bool EmitOptimizationStages { get; set; }
            }
        }
        """;

    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var generationEnabled=context.AnalyzerConfigOptionsProvider.Select(static(options,_)=>
            !options.GlobalOptions.TryGetValue("build_property.SeamlessFLinqGeneration",out var enabled)||!string.Equals(enabled,"false",StringComparison.OrdinalIgnoreCase));
        var optimizationLevel=context.AnalyzerConfigOptionsProvider.Select(static(options,_)=>
            global::Shared.Database.Generation.DatabaseContainerGeneration.OptimizationLevel(options.GlobalOptions));
        var finalGeneration=generationEnabled.Combine(optimizationLevel).Select(static(input,_)=>input.Left&&input.Right==3);
        // `.rel`(関係代数言語)は DB の生成器が C# のビュー・関数へ訳す。解析用のコンパイルにも渡し、訳した本体を取り込めるようにする。
        var relationalTexts=context.AdditionalTextsProvider.Where(static text=>global::Shared.Database.Generation.DatabaseContainerGeneration.IsRelationalFile(text.Path)).Collect();
        var relationalOptimization=context.AnalyzerConfigOptionsProvider.Select(static (options,_)=>
            global::Shared.Database.Generation.DatabaseContainerGeneration.RelationalOptimizationEnabled(options.GlobalOptions));
        var analysisCompilation=context.CompilationProvider.Combine(relationalTexts.Combine(relationalOptimization)).Select(static (input,cancellationToken)=>
            global::Shared.Database.Generation.DatabaseAnalysisCompilation.Create(input.Left,input.Right.Left,input.Right.Right,cancellationToken));
        RegisterNativeApi(context,analysisCompilation);
        var declaredJoinKeys=context.SyntaxProvider.CreateSyntaxProvider(
            static(node,_)=>node is InvocationExpressionSyntax{Parent:ArrowExpressionClauseSyntax{Parent:PropertyDeclarationSyntax}},
            static(syntaxContext,cancellationToken)=>GenerationPipeline.RenderDeclaredJoinKey(syntaxContext.SemanticModel,(InvocationExpressionSyntax)syntaxContext.Node,cancellationToken))
            .Where(static source=>source is not null)
            .Combine(finalGeneration).Where(static input=>input.Right).Select(static(input,_)=>input.Left);
        context.RegisterSourceOutput(declaredJoinKeys,static(productionContext,source)=>
            productionContext.AddSource(source!.Value.Name+".g.cs",SourceText.From(QueryProbeMarkers.Strip(source.Value.Source),Encoding.UTF8)));
        var transactionBegins=context.SyntaxProvider.CreateSyntaxProvider(
            static(node,_)=>node is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax{Name.Identifier.ValueText:"BeginTransactionAsync"}},
            static(syntaxContext,_)=>(InvocationExpressionSyntax)syntaxContext.Node)
            .Combine(finalGeneration).Where(static input=>input.Right).Select(static(input,_)=>input.Left)
            .Combine(analysisCompilation)
            .Select(static(input,cancellationToken)=>DatabaseTransactionAccessAnalysis.ReadOnlyInterceptor(input.Right.GetSemanticModel(input.Left.SyntaxTree),input.Left,cancellationToken))
            .Where(static source=>source is not null);
        context.RegisterSourceOutput(transactionBegins.Collect(),static(productionContext,sources)=>{
            var index=0;foreach(var source in sources){productionContext.AddSource("DatabaseTransactionBegin"+index+".g.cs",SourceText.From(GeneratedExecutionAnnotations.Apply(QueryProbeMarkers.Strip(source!)),Encoding.UTF8));index++;}
        });
        var discoveryResults = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node,_) => node is InvocationExpressionSyntax,
                static (syntaxContext,_) => (InvocationExpressionSyntax)syntaxContext.Node)
            .Combine(generationEnabled).Where(static input=>input.Right).Select(static(input,_)=>input.Left)
            .Combine(analysisCompilation)
            .Select(static (input,cancellationToken)=>LinqTargetDiscoveryService.Discover(
                input.Right.GetSemanticModel(input.Left.SyntaxTree),input.Left,cancellationToken))
            .Where(static result => result is not null)
            .Select(static (result,_) => result!);
        var interceptTargets = discoveryResults
            .Where(static result => result.Target is not null)
            .Select(static (result,_) => result.Target!)
            .Combine(optimizationLevel)
            // 通常の物理コードへの置換は Final に限る。関係代入には必須の書き換えがある。
            .Select(static(input,cancellation)=>input.Right==3||ContainsRelationalAssignment(input.Left.Method,input.Left.SemanticModel.Compilation,cancellation)?input.Left:null)
            .Where(static target=>target is not null)
            .Select(static(target,_)=>target!);
        var discoveryDiagnostics = discoveryResults
            .Where(static result => result.Diagnostic is not null)
            .Select(static (result,_) => result.Diagnostic!);

        context.RegisterPostInitializationOutput(static productionContext => {
            productionContext.AddSource("InterceptsLocationAttribute.g.cs",AttributeSource(InterceptsLocationAttributeSource));
            productionContext.AddSource("LinqRewriteAttributes.g.cs",AttributeSource(LinqRewriteAttributesSource));
            static SourceText AttributeSource(string source){
                var body="#if !SEAMLESS_FLINQ_GENERATION_DISABLED\n"+source.Replace("\r\n","\n")+"\n#endif";
                return SourceText.From(body,Encoding.UTF8);
            }
        });
        // 診断の位置が解析用のコンパイルにしか無い構文木を指すときは、報告できる位置に直す(ReportableDiagnostics)。
        var treePaths=context.CompilationProvider.Select(static (compilation,_)=>CompilationTreePaths.Of(compilation));
        context.RegisterSourceOutput(discoveryDiagnostics.Combine(treePaths),static (productionContext,input) =>
            productionContext.ReportDiagnostic(ReportableDiagnostics.Adjust(input.Left,input.Right)));
        var relationBatches=context.SyntaxProvider.CreateSyntaxProvider(
            static(node,_)=>node is SimpleNameSyntax{Identifier.ValueText:"AssignRelations"},
            static(syntax,_) => (SimpleNameSyntax)syntax.Node).Combine(analysisCompilation);
        context.RegisterSourceOutput(relationBatches.Collect().Combine(interceptTargets.Collect()),static(productionContext,input)=>{
            if(input.Left.IsDefaultOrEmpty){return;}
            var methods=new HashSet<(SyntaxTree Tree,int Start)>();
            foreach(var target in input.Right){
                if(target.IsLocalMethodInterception&&target.OptimizeLinq&&target.Method.DeclaringSyntaxReferences.FirstOrDefault() is{} declaration){
                    methods.Add((declaration.SyntaxTree,declaration.Span.Start));
                }
            }
            foreach(var (name,analysis) in input.Left){
                var model=analysis.GetSemanticModel(name.SyntaxTree);
                ExpressionSyntax reference=name.Parent switch{
                    MemberAccessExpressionSyntax access when access.Name==name=>access,
                    MemberBindingExpressionSyntax binding when binding.Name==name=>binding,
                    _=>name
                };
                string? problem=null;
                var location=reference.GetLocation();
                if(reference.Parent is InvocationExpressionSyntax call&&call.Expression==reference){
                    if(!RelationalAssignmentLowering.IsAssignRelations(call,model)){continue;}
                    location=call.GetLocation();
                    if(RelationalAssignmentLowering.HasConditionalReceiver(call)){
                        problem="AssignRelations を条件付きアクセスで呼び出すことはできません。";
                    }else if(RelationalAssignmentLowering.LowerBatch(call,model) is null){
                        problem="AssignRelations には、書き込み可能な Relation と関係式を指定する名前付き匿名型初期化式を渡してください。";
                    }else if(call.FirstAncestorOrSelf<MethodDeclarationSyntax>() is not{} syntax||!methods.Contains((syntax.SyntaxTree,syntax.SpanStart))){
                        problem="AssignRelations は FLinq が展開するメソッドの本体で呼び出してください。";
                    }
                }else{
                    if(reference.FirstAncestorOrSelf<InvocationExpressionSyntax>() is {Expression:IdentifierNameSyntax{Identifier.ValueText:"nameof"}} enclosing&&
                        model.GetOperation(enclosing) is INameOfOperation){continue;}
                    var method=model.GetSymbolInfo(reference).Symbol as IMethodSymbol;
                    if(method is null&&model.GetOperation(reference) is IMethodReferenceOperation methodReference){method=methodReference.Method;}
                    if(!RelationalAssignmentLowering.IsAssignRelations(method)){continue;}
                    problem="AssignRelations はデリゲートを経由せず、FLinq が展開するメソッドの本体で直接呼び出してください。";
                }
                if(problem is not null){productionContext.ReportDiagnostic(Diagnostic.Create(RelationalAssignmentLowering.InvalidBatch,location,problem));}
            }
        });
        context.RegisterSourceOutput(analysisCompilation.Combine(context.CompilationProvider).Combine(generationEnabled.Combine(optimizationLevel)),
            static (生成コンテキスト,入力)=>{
                var (解析結果,元の入力)=入力.Left;
                CheckNavigation(生成コンテキスト,解析結果,元の入力,入力.Right.Left,入力.Right.Right);
                if(!入力.Right.Left)
                    return;
                var 位置=0;
                var 校正ソース一覧=new List<単独クエリ校正ソース>();
                foreach(var 構文木 in 解析結果.SyntaxTrees.Except(元の入力.SyntaxTrees)){
                    if(!構文木.FilePath.EndsWith(".Queries.g.cs",StringComparison.Ordinal)){continue;}
                    foreach(var 宣言 in 構文木.GetRoot(生成コンテキスト.CancellationToken).DescendantNodes().OfType<MethodDeclarationSyntax>()){
                        var (対象の宣言,モデル)=KeepOneQuery(宣言,解析結果,生成コンテキスト.CancellationToken);
                        var 入力元=BuildStandaloneView(対象の宣言,モデル,生成コンテキスト.CancellationToken,out var 校正ソース,入力.Right.Right,生成コンテキスト);
                        if(入力元 is not null){生成コンテキスト.AddSource("StandaloneView"+位置+++".g.cs",SourceText.From(入力元,Encoding.UTF8));}
                        if(校正ソース is not null){校正ソース一覧.Add(校正ソース);}
                    }
                }
                foreach(var グループ in 校正ソース一覧.GroupBy(static ソース=>ソース.ソース名,StringComparer.OrdinalIgnoreCase)){
                    var 複数あるか=グループ.Count()>1;
                    foreach(var 校正ソース in グループ){
                        var ソース名=複数あるか?校正ソース.判定型.Substring("global::".Length).Replace('.','/')+".g.cs":校正ソース.ソース名;
                        生成コンテキスト.AddSource(ソース名,校正ソース.本文);
                    }
                }
            });
        context.RegisterSourceOutput(interceptTargets.Collect(),static (productionContext,interceptTargets) => {
            foreach(var error in OperatorRegistry.ValidationErrors) {
                productionContext.ReportDiagnostic(Diagnostic.Create(RegistryConsistencyDescriptor,Location.None,error));
            }
        });

        // コード生成: ファイル単位で独立してキャッシュされる
        var perFileGroups = interceptTargets
            .Collect()
            .SelectMany(static (targets,_) => targets
                .Distinct(LinqInterceptTargetComparer.Instance)
                .GroupBy(static t => t.SourcePath,StringComparer.Ordinal)
                .Select(static g => new PerFileInterceptGroup(g.Key,g.ToImmutableArray())));

        context.RegisterSourceOutput(perFileGroups.Combine(treePaths),static (productionContext,input) => {
            var (group,trees)=input;
            var renderResult = GeneratedSourceRenderer.Render(new GeneratedSourceRenderModel(group.Targets));
            var source = renderResult.Source;
            var traceDocuments = renderResult.TraceDocuments;
            var hintName=インターセプターHintName取得(group.SourcePath);
            if(source.Length>0) {
                productionContext.AddSource(hintName,SourceText.From(source,Encoding.UTF8));
            }
            if(traceDocuments.Length>0){
                var traceHintName=hintName.EndsWith(".g.cs",StringComparison.Ordinal)
                    ?hintName.Substring(0,hintName.Length-5)+".OptimizationTrace.g.cs"
                    :hintName+".OptimizationTrace.g.cs";
                productionContext.AddSource(traceHintName,SourceText.From(OptimizationTraceCollector.RenderSource(traceDocuments),Encoding.UTF8));
            }
            foreach(var diagnostic in renderResult.Diagnostics) {
                productionContext.ReportDiagnostic(ReportableDiagnostics.Adjust(diagnostic,trees));
            }
        });
    }
}
