using InlineDataAttribute=Benchmark.Dynamic.Worker.RegressionDataAttribute;
using Seamless.Collections;
using Seamless.Collections.Partitioned;
using FactAttribute=Benchmark.Dynamic.Worker.RegressionContractAttribute;
using TheoryAttribute=Benchmark.Dynamic.Worker.RegressionContractAttribute;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

using Seamless.FLinq;
using Seamless.FLinq.Generator;

namespace Test.SourceGenerator;

[LinqIntercept(false)]
public sealed partial class OptimizationFixedPointTests{
    private const string FixedPointSource="""
        using System.Linq;
        using Seamless.FLinq;
        namespace Sample;
        public sealed class Container{
            [LinqIntercept(
                true,
                Optimizations=LinqOptimizations.All,
                ConvergenceMode=LinqConvergenceMode.GlobalFixedPoint,
                EmitOptimizationTrace=true)]
            private static bool Query(int[] source)=>source
                .Select(static value=>value)
                .Select(static value=>value)
                .Select(static value=>value)
                .Select(static value=>value)
                .Select(static value=>value)
                .Select(static value=>value)
                .Select(static value=>value)
                .Select(static value=>value)
                .Select(static value=>value)
                .Select(static value=>value)
                .Where(static value=>value>0)
                .Count()>0&&source.Where(static value=>value<100).Count()>0;
            public bool Run(int[] source)=>Query(source);
        }
        """;

    private const string PipelineSource="""
        using System.Linq;
        using Seamless.FLinq;
        namespace Sample;
        public sealed class Container{
            [LinqIntercept(
                true,
                Optimizations=LinqOptimizations.PipelineFusion|LinqOptimizations.PredicatePushdown|LinqOptimizations.ProjectionMerge,
                ConvergenceMode=LinqConvergenceMode.GlobalFixedPoint,
                EmitOptimizationTrace=true)]
            private static int[] Query(int[] source)=>source
                .Distinct()
                .Reverse()
                .Reverse()
                .Distinct()
                .ToArray();
            public int[] Run(int[] source)=>Query(source);
        }
        """;

    private const string OptimizedSource="""
        using System.Linq;
        using Seamless.FLinq;
        namespace Sample;
        public sealed class Container{
            [LinqIntercept(
                true,
                Optimizations=LinqOptimizations.All,
                ConvergenceMode=LinqConvergenceMode.GlobalFixedPoint,
                EmitOptimizationTrace=true)]
            private static int[] Query(int[] source)=>source
                .Where(static value=>value>0)
                .ToArray();
            public int[] Run(int[] source)=>Query(source);
        }
        """;

    private const string LegacySource="""
        using System.Linq;
        using Seamless.FLinq;
        namespace Sample;
        public sealed class Container{
            [LinqIntercept(true,Optimizations=LinqOptimizations.All)]
            private static int Query(int[] source)=>source
                .Select(static value=>value)
                .Count();
            public int Run(int[] source)=>Query(source);
        }
        """;

    [Fact]
    public void FixedPointRunnerStopsDeterministically(){
        const string probeSource="""
            using Seamless.FLinq.Generator;
            public static class Probe{
                private static FixedPointRoundResult<int> Next(int state,int round){
                    _=round;
                    if(state>=12){
                        return FixedPointRoundResult<int>.Unchanged(state);
                    }
                    return FixedPointRoundResult<int>.ChangedState(state+1);
                }
                public static string Run(){
                    var fixedPoint=FixedPointRunner.Run(
                        0,
                        Next,
                        static state=>state.ToString());
                    var cycle=FixedPointRunner.Run(
                        false,
                        static (state,_)=>FixedPointRoundResult<bool>.ChangedState(!state),
                        static state=>state.ToString());
                    var limit=FixedPointRunner.Run(
                        0,
                        static (state,_)=>FixedPointRoundResult<int>.ChangedState(state+1),
                        static state=>state.ToString(),
                        maximumRounds:10);
                    var rebind=FixedPointRunner.Run(
                        0,
                        static (state,_)=>FixedPointRoundResult<int>.RebindFailure(state),
                        static state=>state.ToString());
                    return $"{fixedPoint.Termination}:{fixedPoint.RoundCount}:{fixedPoint.State}|{cycle.Termination}:{cycle.RoundCount}|{limit.Termination}:{limit.RoundCount}|{rebind.Termination}:{rebind.State}";
                }
            }
            """;
        var compilation=GeneratorTestHelpers.CreateCompilation([("Probe.cs",probeSource)])
            .WithAssemblyName("Benchmark.Dynamic.Tests")
            .AddReferences(MetadataReference.CreateFromFile(typeof(FLinqIncrementalGenerator).Assembly.Location));
        using var pe=new MemoryStream();
        var emit=compilation.Emit(pe);
        Assert.True(emit.Success,string.Join(Environment.NewLine,emit.Diagnostics));
        pe.Position=0;
        var loadContext=new global::System.Runtime.Loader.AssemblyLoadContext("FixedPointRunnerProbe",isCollectible:true);
        try{
            var assembly=loadContext.LoadFromStream(pe);
            var value=(string)assembly.GetType("Probe")!.GetMethod("Run")!.Invoke(null,null)!;
            Assert.Equal("FixedPoint:13:12|CycleDetected:2|IterationLimit:10|RebindFailed:0",value);
        }finally{
            loadContext.Unload();
        }
    }
    [Fact]
    public void GlobalFixedPoint(){
        var result=Generate(FixedPointSource);
        Assert.Empty(result.Errors);
        Assert.Single(result.Traces);
        using var document=JsonDocument.Parse(result.Traces[0]);
        var root=document.RootElement;
        Assert.Equal(1,root.GetProperty("SchemaVersion").GetInt32());
        Assert.True(root.GetProperty("Summary").GetProperty("ReachedFixedPoint").GetBoolean());
        Assert.True(root.GetProperty("Summary").GetProperty("RewriteCount").GetInt32()>0);
        Assert.True(root.GetProperty("Summary").GetProperty("MaxRewriteDepth").GetInt32()>=2);
        Assert.True(root.GetProperty("Summary").GetProperty("RevisitedAfterRewrite").GetBoolean());
        Assert.True(root.GetProperty("Summary").GetProperty("LeftSubtreeOptimized").GetBoolean());
        Assert.True(root.GetProperty("Summary").GetProperty("RightSubtreeOptimized").GetBoolean());
        Assert.Contains("Algebraic.CountComparisonToAny",root.GetProperty("Summary").GetProperty("AppliedRuleNames").EnumerateArray().Select(static rule=>rule.GetString()));
        Assert.Contains(
            root.GetProperty("LayerTerminations").EnumerateArray(),
            static termination=>termination.GetProperty("Layer").GetString()=="Syntax"
                &&termination.GetProperty("Termination").GetString()=="FixedPoint");
    }

    [Fact]
    public void PipelineGlobalFixedPoint(){
        var result=Generate(PipelineSource);
        Assert.Empty(result.Errors);
        Assert.Single(result.Traces);
        using var document=JsonDocument.Parse(result.Traces[0]);
        var pipelineTerminations=document.RootElement
            .GetProperty("LayerTerminations")
            .EnumerateArray()
            .Where(static termination=>termination.GetProperty("Layer").GetString()=="Pipeline")
            .ToArray();
        Assert.NotEmpty(pipelineTerminations);
        // 失敗したときは記録全体を出し、どの段がどの周で書き換わったかを見られるようにする。
        Assert.True(
            pipelineTerminations.Any(static termination=>termination.GetProperty("RoundCount").GetInt32()>=2
                &&termination.GetProperty("Termination").GetString()=="FixedPoint"),
            result.Traces[0]);
        var reverse=Assert.Single(document.RootElement.GetProperty("Events").EnumerateArray(),
            static traceEvent=>traceEvent.GetProperty("RuleId").GetString()=="Pipeline.Reverse");
        var change=reverse.GetProperty("GraphChange");
        var edge=Assert.Single(change.GetProperty("Reconnections").EnumerateArray());
        var nodes=change.GetProperty("After").GetProperty("Nodes").EnumerateArray().ToArray();
        var from=Assert.Single(nodes,node=>node.GetProperty("Id").GetString()==edge.GetProperty("From").GetString());
        var to=Assert.Single(nodes,node=>node.GetProperty("Id").GetString()==edge.GetProperty("To").GetString());
        Assert.Equal("Distinct",from.GetProperty("Label").GetString());
        Assert.Equal("Distinct",to.GetProperty("Label").GetString());
        Assert.Equal(from.GetProperty("Id").GetString(),Assert.Single(to.GetProperty("Inputs").EnumerateArray()).GetString());
    }

    [Fact]
    public void TraceIsDeterministicAndOptimizedInputIsIdempotent(){
        var first=Generate(FixedPointSource);
        var second=Generate(FixedPointSource);
        Assert.Empty(first.Errors);
        Assert.Empty(second.Errors);
        Assert.Equal(first.Traces,second.Traces);

        var optimized=Generate(OptimizedSource);
        Assert.Empty(optimized.Errors);
        Assert.Single(optimized.Traces);
        using var document=JsonDocument.Parse(optimized.Traces[0]);
        var summary=document.RootElement.GetProperty("Summary");
        Assert.Equal(0,summary.GetProperty("RewriteCount").GetInt32());
        Assert.True(summary.GetProperty("ReachedFixedPoint").GetBoolean());
    }

    [Fact]
    public void LegacyModeDoesNotEmitOptimizationTrace(){
        var result=Generate(LegacySource);

        Assert.Empty(result.Errors);
        Assert.Empty(result.Traces);
    }

    [Theory]
    [InlineData("Legacy")]
    [InlineData("GlobalFixedPoint")]
    public void OptimizationStagesCanBeInvokedIndependently(string convergenceMode){
        var source=$$"""
            using System.Linq;
            using Seamless.FLinq;
            namespace Sample;
            public sealed class Container{
                [LinqIntercept(true, Optimizations=LinqOptimizations.All, ConvergenceMode=LinqConvergenceMode.{{convergenceMode}}, EmitOptimizationStages=true)]
                private static int[] Query(int[] source)=>source
                    .Select(static value=>value)
                    .Where(static value=>value>0)
                    .Where(static value=>value<10)
                    .ToArray();
                public int[] Run(int[] source)=>Query(source);
            }
            """;
        var generated=Generate(source);
        Assert.Empty(generated.Errors);
        Assert.Contains("Pipeline.Where",Assert.Single(generated.Traces));

        var compilation=GenerateExecutable(source);
        var baseline=GenerateExecutable(source.Replace(", EmitOptimizationStages=true","",StringComparison.Ordinal));
        var finalBody=InterceptedBody(compilation);
        Assert.True(SyntaxFactory.AreEquivalent(InterceptedBody(baseline),finalBody));
        string[] stageNames=["Original","AfterLogicalOptimization","AfterPipelineOptimization","Final"];
        var stageMethods=compilation.SyntaxTrees.SelectMany(tree=>tree.GetRoot().DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>())
            .Where(method=>stageNames.Contains(method.Identifier.ValueText)).ToDictionary(method=>method.Identifier.ValueText);
        const string removalRule="Algebraic.IdentitySelectRemoval",fusionRule="Pipeline.Where";
        Assert.DoesNotContain(removalRule,stageMethods["Original"].Body!.ToFullString());
        var logicalBody=stageMethods["AfterLogicalOptimization"].Body!.ToFullString();
        Assert.Contains(removalRule,logicalBody);
        Assert.DoesNotContain(fusionRule,logicalBody);
        var pipelineBody=stageMethods["AfterPipelineOptimization"].Body!.ToFullString();
        Assert.Contains(removalRule,pipelineBody);
        Assert.Contains(fusionRule,pipelineBody);
        Assert.Contains("&&",pipelineBody);
        var finalStageBody=stageMethods["Final"].Body!.ToFullString();
        Assert.Contains(removalRule,finalStageBody);
        Assert.Contains(fusionRule,finalStageBody);

        using var pe=new MemoryStream();
        using var pdb=new MemoryStream();
        var emit=compilation.Emit(pe,pdbStream:pdb,options:new EmitOptions(debugInformationFormat:DebugInformationFormat.PortablePdb));
        Assert.True(emit.Success,string.Join(Environment.NewLine,emit.Diagnostics));
        pdb.Position=0;
        using(var image=new PEReader(new MemoryStream(pe.ToArray())))
        using(var symbols=MetadataReaderProvider.FromPortablePdbStream(pdb)){
            var definitions=image.GetMetadataReader();
            var debug=symbols.GetMetadataReader();
            var stepType=Assert.Single(definitions.TypeDefinitions
                .Select(definitions.GetTypeDefinition),type=>definitions.GetString(type.Name).EndsWith("_Steps",StringComparison.Ordinal));
            foreach(var stageName in stageNames){
                var method=Assert.Single(stepType.GetMethods(),handle=>definitions.GetString(definitions.GetMethodDefinition(handle).Name)==stageName);
                var detail=debug.GetMethodDebugInformation(method.ToDebugInformationHandle());
                var point=detail.GetSequencePoints().First(point=>!point.IsHidden);
                var document=debug.GetDocument(point.Document.IsNil?detail.Document:point.Document);
                Assert.EndsWith(".g.cs",debug.GetString(document.Name),StringComparison.Ordinal);
            }
        }
        pe.Position=0;
        var context=new global::System.Runtime.Loader.AssemblyLoadContext(convergenceMode+"OptimizationStages",isCollectible:true);
        try{
            var assembly=context.LoadFromStream(pe);
            var stages=Assert.Single(assembly.GetTypes(),type=>type.Name.EndsWith("_Steps",StringComparison.Ordinal));
            var exported=Assert.IsType<string>(stages.GetField("OptimizationTraceJson")?.GetRawConstantValue());
            using var trace=JsonDocument.Parse(exported);
            var events=trace.RootElement.GetProperty("Events").EnumerateArray().ToArray();
            var deletion=Assert.Single(events,step=>step.GetProperty("RuleId").GetString()==removalRule);
            Assert.Contains(deletion.GetProperty("GraphChange").GetProperty("Links").EnumerateArray(),
                link=>link.GetProperty("Kind").GetString()=="Removed");
            var fusion=Assert.Single(events,step=>step.GetProperty("RuleId").GetString()==fusionRule);
            Assert.Equal(2,fusion.GetProperty("GraphChange").GetProperty("Links").EnumerateArray()
                .Count(link=>link.GetProperty("Kind").GetString()=="Fused"));
            foreach(var name in stageNames){
                Assert.False(string.IsNullOrWhiteSpace(trace.RootElement.GetProperty("Stages").GetProperty(name).GetString()));
                Assert.NotEmpty(trace.RootElement.GetProperty("StageGraphs").GetProperty(name).GetProperty("Nodes").EnumerateArray());
            }
            Assert.Contains("&&",trace.RootElement.GetProperty("Stages").GetProperty("AfterPipelineOptimization").GetString());
            int[] values=[10,4,-1,4,0,7];
            foreach(var name in stageNames){
                var stage=stages.GetMethod(name);
                Assert.NotNull(stage);
                Assert.Equal(new[]{4,4,7},(int[])stage.Invoke(null,[values])!);
                Assert.Empty((int[])stage.Invoke(null,[Array.Empty<int>()])!);
            }
        }finally{
            context.Unload();
        }

        static Microsoft.CodeAnalysis.CSharp.Syntax.BlockSyntax InterceptedBody(CSharpCompilation compilation)=>
            compilation.SyntaxTrees.SelectMany(tree=>tree.GetRoot().DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>())
                .Single(method=>method.Identifier.ValueText.StartsWith("OptimizedLinq_",StringComparison.Ordinal)
                    &&method.AttributeLists.ToString().Contains("InterceptsLocation",StringComparison.Ordinal)).Body!;
    }

    [Fact]
    public void GlobalFixedPointPreservesMeaning(){
        var compilation=GenerateExecutable(FixedPointSource);
        using var pe=new MemoryStream();
        var emit=compilation.Emit(pe);
        Assert.True(emit.Success,string.Join(Environment.NewLine,emit.Diagnostics));
        pe.Position=0;
        var loadContext=new global::System.Runtime.Loader.AssemblyLoadContext(
            "GlobalFixedPointMeaningProbe",
            isCollectible:true);
        try{
            var assembly=loadContext.LoadFromStream(pe);
            var container=Activator.CreateInstance(assembly.GetType("Sample.Container")!)!;
            var run=container.GetType().GetMethod("Run")!;
            int[][] samples=[[],[-4,-1,0],[1],[1,101],[101,200],[1,2,3,99]];
            foreach(var sample in samples){
                var expected=sample.Where(static value=>value>0).Any()
                    &&sample.Where(static value=>value<100).Any();
                var actual=(bool)run.Invoke(container,[sample])!;
                Assert.Equal(expected,actual);
            }
        }finally{
            loadContext.Unload();
        }
    }

    private static GenerationResult Generate(string source){
        var compilation=GeneratorTestHelpers.CreateCompilation([("Container.cs",source)]);
        GeneratorDriver driver=GeneratorTestHelpers.CreateDriver();
        driver=driver.RunGeneratorsAndUpdateCompilation(compilation,out var outputCompilation,out var generatorDiagnostics);
        var runResult=driver.GetRunResult();
        var generated=runResult.Results
            .SelectMany(static result=>result.GeneratedSources)
            .Select(static source=>source.SourceText.ToString())
            .ToArray();
        var errors=generatorDiagnostics
            .Concat(outputCompilation.GetDiagnostics())
            .Where(static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error)
            .Where(static diagnostic=>diagnostic.Id!="CS9137")
            .ToArray();
        var traces=generated
            .SelectMany(static text=>TraceLine().Matches(text).Select(static match=>match.Groups[1].Value))
            .Select(static encoded=>Encoding.UTF8.GetString(Convert.FromBase64String(encoded)))
            .ToArray();
        return new(errors,traces);
    }

    private static CSharpCompilation GenerateExecutable(string source){
        var parseOptions=new CSharpParseOptions(LanguageVersion.Preview)
            .WithFeatures([
                new("InterceptorsPreview","true"),
                new("InterceptorsNamespaces","Intercept"),
                new("InterceptorsPreviewNamespaces","Intercept"),
            ]);
        var compilation=GeneratorTestHelpers.CreateCompilation([("Container.cs",source)])
            .WithAssemblyName("GlobalFixedPointMeaningProbe");
        var originalTree=compilation.SyntaxTrees.Single();
        var executableTree=CSharpSyntaxTree.ParseText(source,parseOptions,path:"Container.cs",encoding:Encoding.UTF8);
        compilation=compilation.ReplaceSyntaxTree(originalTree,executableTree);
        GeneratorDriver driver=CSharpGeneratorDriver.Create(
            [new FLinqIncrementalGenerator().AsSourceGenerator()],
            parseOptions:parseOptions,
            driverOptions:new GeneratorDriverOptions(
                IncrementalGeneratorOutputKind.None,
                trackIncrementalGeneratorSteps:false));
        driver=driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out var outputCompilation,
            out var generatorDiagnostics);
        var errors=generatorDiagnostics
            .Concat(outputCompilation.GetDiagnostics())
            .Where(static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error)
            .ToArray();
        Assert.Empty(errors);
        return (CSharpCompilation)outputCompilation;
    }

    [GeneratedRegex(@"// FLinqOptimizationTrace:([A-Za-z0-9+/=]+)")]
    private static partial Regex TraceLine();

    private sealed record GenerationResult(Diagnostic[] Errors,string[] Traces);
}
