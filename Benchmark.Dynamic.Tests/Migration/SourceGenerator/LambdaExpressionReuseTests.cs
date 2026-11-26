using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Seamless.FLinq;

namespace Test.SourceGenerator;

[LinqIntercept(false)]
public sealed class LambdaExpressionReuseTests{
    [Theory]
    [InlineData("x*x+x*x",1)]
    [InlineData("((x*x))+(x * x)",1)]
    [InlineData("(x*x+x*x).NoHoist",1)]
    [InlineData("(x*x).NoReuse+x*x",2)]
    [InlineData("x*x+(x*x).NoReuse",2)]
    [InlineData("(x*x).NoReuse+(x*x).NoReuse",2)]
    [InlineData("(x*x+x*x).NoReuse.NoHoist",2)]
    public void IntegerMultiplicationUsesTheRequestedEvaluationCount(string expression,int expectedCount){
        var source=$$"""
            using System.Linq;
            using Seamless.FLinq;
            using Seamless.Linq;
            namespace Sample;
            public sealed class Container{
                public static int[] Run(int[] values)=>Project(values);
                [LinqIntercept(true)]
                private static int[] Project(int[] values)=>values.Select(x=>{{expression}}).ToArray();
            }
            """;
        var (compilation,generated)=ExecutableGeneration.Generate(source,"LambdaExpressionReuseProbe",1);
        ExecutableGeneration.Run(compilation,"Sample.Container",type=>{
            var method=type.GetMethod("Run")!;
            Assert.Equal(new[]{0,8,18},(int[])method.Invoke(null,[new[]{0,2,3}])!);
            Assert.Empty((int[])method.Invoke(null,[Array.Empty<int>()])!);
            Assert.Equal(new[]{50},(int[])method.Invoke(null,[new[]{5}])!);
            return true;
        });
        var root=CSharpSyntaxTree.ParseText(generated).GetRoot();
        var projections=root.DescendantNodes().OfType<EqualsValueClauseSyntax>()
            .Select(value=>value.Value.DescendantNodesAndSelf().Count(node=>node.IsKind(SyntaxKind.MultiplyExpression)))
            .Where(count=>count!=0).ToArray();
        Assert.NotEmpty(projections);
        Assert.All(projections,count=>Assert.Equal(expectedCount,count));
    }

    [Fact]
    public void EquivalentIntegerAdditionIsSavedAfterTheEarlierCall(){
        const string source="""
            using System.Linq;
            using Seamless.FLinq;
            using Seamless.Linq;
            namespace Sample;
            public sealed class Container{
                public static int Calls;
                [LinqIntercept(false)]
                public static int Before(int x){Calls++;return x;}
                public static int[] Run(int[] values)=>Project(values);
                [LinqIntercept(true)]
                private static int[] Project(int[] values)=>values.Select(x=>Before(x).NoHoist+(x+1)*(x + 1)).ToArray();
            }
            """;
        var (compilation,generated)=ExecutableGeneration.Generate(source,"LambdaExpressionEvaluationOrder",1);
        ExecutableGeneration.Run(compilation,"Sample.Container",type=>{
            Assert.Equal(new[]{11,19},(int[])type.GetMethod("Run")!.Invoke(null,[new[]{2,3}])!);
            Assert.Equal(2,type.GetField("Calls")!.GetValue(null));
            return true;
        });
        var expressions=CSharpSyntaxTree.ParseText(generated).GetRoot().DescendantNodes().OfType<EqualsValueClauseSyntax>()
            .Where(value=>value.Value.DescendantNodesAndSelf().Any(node=>node.IsKind(SyntaxKind.MultiplyExpression))).ToArray();
        Assert.NotEmpty(expressions);
        foreach(var expression in expressions){
            var call=Assert.Single(expression.DescendantNodes().OfType<InvocationExpressionSyntax>());
            var binding=Assert.Single(expression.DescendantNodes().OfType<IsPatternExpressionSyntax>());
            Assert.True(call.SpanStart<binding.SpanStart);
            Assert.Single(binding.Expression.DescendantNodesAndSelf(),node=>node.IsKind(SyntaxKind.AddExpression));
        }
    }

    [Fact]
    public void BoundariesPreserveShortCircuitAssignmentsAndObjectIdentity(){
        const string source="""
            using System.Linq;
            using Seamless.FLinq;
            using Seamless.Linq;
            namespace Sample;
            public sealed class Container{
                public static int Calls;
                [LinqIntercept(false)]
                public static int Mark(int x){Calls++;return x;}
                public static bool[] RunShort(int[] values)=>Short(values);
                [LinqIntercept(true)]
                private static bool[] Short(int[] values)=>values.Select(x=>x<0&&Mark(x).NoReuse>0).ToArray();
                public static int[] RunAssign(int[] values)=>Assign(values);
                [LinqIntercept(true)]
                private static int[] Assign(int[] values)=>values.Select(x=>x*x+(x=3)+x*x).ToArray();
                public static bool[] RunObjects(int[] values)=>Objects(values);
                [LinqIntercept(true)]
                private static bool[] Objects(int[] values)=>values.Select(x=>object.ReferenceEquals(new object(),new object())).ToArray();
            }
            """;
        var (compilation,_)=ExecutableGeneration.Generate(source,"LambdaExpressionReuseBoundaries",3);
        ExecutableGeneration.Run(compilation,"Sample.Container",type=>{
            Assert.Equal(new[]{false,false},(bool[])type.GetMethod("RunShort")!.Invoke(null,[new[]{0,1}])!);
            Assert.Equal(0,type.GetField("Calls")!.GetValue(null));
            Assert.Equal(new[]{16,28},(int[])type.GetMethod("RunAssign")!.Invoke(null,[new[]{2,4}])!);
            Assert.Equal(new[]{false,false},(bool[])type.GetMethod("RunObjects")!.Invoke(null,[new[]{2,4}])!);
            return true;
        });
    }

    [Fact]
    public void UserDefinedPropertiesWithTheSameNamesAreEvaluated(){
        const string source="""
            using System.Linq;
            using Seamless.FLinq;
            using Seamless.Linq;
            namespace Sample;
            public sealed class Container{
                public readonly record struct Row(int Value){
                    public int NoHoist=>Value+10;
                    public int NoReuse=>Value+20;
                }
                public static int[] Run(int[] values)=>Project(System.Array.ConvertAll(values,x=>new Row(x)));
                [LinqIntercept(true)]
                private static int[] Project(Row[] rows)=>rows.Select(r=>r.NoHoist+r.NoReuse).ToArray();
            }
            """;
        var (compilation,_)=ExecutableGeneration.Generate(source,"UserEvaluationPropertyNames",1);
        ExecutableGeneration.Run(compilation,"Sample.Container",type=>{
            Assert.Equal(new[]{34,36},(int[])type.GetMethod("Run")!.Invoke(null,[new[]{2,3}])!);
            return true;
        });
    }

    [Fact]
    public void MemberEvaluationUsesTheOptOutMarksAndPreservesUnevaluatedBranches(){
        const string source="""
            using System.Linq;
            using Seamless.FLinq;
            using Seamless.Linq;
            namespace Sample;
            public sealed class Container{
                public static int Calls;
                public static int Read(int value){Calls++;return value+10;}
                public static int Constant=>Read(10);
                public sealed record Row(int Value){
                    public int Result=>Read(Value);
                }
                public static int[] Run(int mode,int[] values)=>mode switch{
                    0=>RepeatedCall(values),1=>RepeatedGetter(System.Array.ConvertAll(values,x=>new Row(x))),
                    2=>Separate(values),3=>Hoisted(values),4=>Protected(values),5=>ShortCircuit(values),
                    6=>Root(values),7=>SeparateArguments(values),8=>ProtectedGetter(values),_=>UnmarkedSibling(values)
                };
                [LinqIntercept(true)]
                private static int[] RepeatedCall(int[] values)=>values.Select(x=>Read(x).NoHoist+Read(x)).ToArray();
                [LinqIntercept(true)]
                private static int[] RepeatedGetter(Row[] values)=>values.Select(x=>x.Result+x.Result).ToArray();
                [LinqIntercept(true)]
                private static int[] Separate(int[] values)=>values.Select(x=>Read(x).NoReuse+Read(x)).ToArray();
                [LinqIntercept(true)]
                private static int[] Hoisted(int[] values)=>values.Select(x=>x+Constant).ToArray();
                [LinqIntercept(true)]
                private static int[] Protected(int[] values)=>values.Select(x=>x+Constant.NoHoist).ToArray();
                [LinqIntercept(true)]
                private static int[] ShortCircuit(int[] values)=>values.Select(x=>x<0 ? Read(10) : x).ToArray();
                [LinqIntercept(true)]
                private static int[] Root(int[] values)=>values.Select(x=>Read(10)).ToArray();
                [LinqIntercept(true)]
                private static int[] SeparateArguments(int[] values)=>values.Select(x=>Read(x)+Read(x+1)).ToArray();
                [LinqIntercept(true)]
                private static int[] ProtectedGetter(int[] values)=>values.Select(x=>Constant.NoReuse+x+Constant.NoReuse).ToArray();
                [LinqIntercept(true)]
                private static int[] UnmarkedSibling(int[] values)=>values.Select(x=>x+Constant.NoHoist+Read(10)).ToArray();
            }
            """;
        var (compilation,generated)=ExecutableGeneration.Generate(source,"MemberEvaluationProbe",10);
        Assert.Contains("global::System.Lazy<int>",generated);
        ExecutableGeneration.Run(compilation,"Sample.Container",type=>{
            var run=type.GetMethod("Run")!;
            var calls=type.GetField("Calls")!;
            void AssertRun(int mode,int[] input,int[] expected,int expectedCalls){
                calls.SetValue(null,0);
                Assert.Equal(expected,(int[])run.Invoke(null,[mode,input])!);
                Assert.Equal(expectedCalls,calls.GetValue(null));
            }
            AssertRun(0,[1,2],[22,24],2);
            AssertRun(1,[1,2],[22,24],2);
            AssertRun(2,[1,2],[22,24],4);
            AssertRun(3,[1,2],[21,22],1);
            AssertRun(4,[1,2],[21,22],2);
            AssertRun(5,[1,2],[1,2],0);
            AssertRun(5,[-1,1,-2],[20,1,20],1);
            AssertRun(6,[],[],0);
            AssertRun(6,[1,2],[20,20],1);
            AssertRun(7,[1,2],[23,25],4);
            AssertRun(8,[1,2],[41,42],4);
            AssertRun(9,[1,2],[41,42],3);
            return true;
        });
    }

    [Fact]
    public void AttributeOptionsInheritSeparatelyAndKeepExpressionMarks(){
        const string source="""
            using System.Linq;
            using Seamless.FLinq;
            using Seamless.Linq;
            [assembly: LinqIntercept(Expand=false,Reuse=false,Hoist=false)]
            namespace Sample;
            public sealed class Container{
                public static int Reads,Offsets;
                public static int Read(int value){Reads++;return value+10;}
                public static int Offset(){Offsets++;return 20;}
                public static int Run(int mode,int[] values)=>mode switch{
                    0=>AssemblyOff(values),1=>AssemblyOptions(values),2=>Outer.Calculate(values),
                    3=>Outer.Inner.Calculate(values),4=>Outer.Inner.DisableReuse(values),
                    5=>Outer.Inner.DisableHoist(values),6=>Outer.Inner.DisableExpansion(values),
                    7=>Outer.Inner.Marked(values),8=>SuppressedCaller(values),
                    9=>Outer.Inner.PreserveRepeatedMarkedExpression(values),10=>LegacyOverride(values),
                    11=>Outer.Inner.DisabledLambda(values),12=>WithoutOptimization.Calculate(values),
                    _=>WithoutOptimization.OverrideDefaults(values)
                };
                [LinqIntercept(Reuse=true,Hoist=true)]
                private static int AssemblyOff(int[] values)=>values.Sum(x=>Read(x)+Read(x)+Offset());
                [LinqIntercept(Expand=true)]
                private static int AssemblyOptions(int[] values)=>values.Sum(x=>Read(x)+Read(x)+Offset());
                [LinqIntercept(Expand=false)]
                private static int SuppressedCaller(int[] values)=>Outer.Inner.Calculate(values);
                [LinqIntercept(false,Expand=true,Reuse=true)]
                private static int LegacyOverride(int[] values)=>values.Sum(x=>Read(x)+Read(x)+Offset());
                [LinqIntercept(Expand=true,Optimizations=LinqOptimizations.None)]
                public sealed class WithoutOptimization{
                    public static int Calculate(int[] values)=>values.Sum(x=>Read(x)+Read(x)+Offset());
                    [LinqIntercept(Reuse=true,Hoist=true)]
                    public static int OverrideDefaults(int[] values)=>values.Sum(x=>Read(x)+Read(x)+Offset());
                }
                [LinqIntercept(Expand=true,Reuse=true)]
                public sealed class Outer{
                    public static int Calculate(int[] values)=>values.Sum(x=>Read(x)+Read(x)+Offset());
                    [LinqIntercept(Hoist=true)]
                    public sealed class Inner{
                        [LinqIntercept]
                        public static int Calculate(int[] values)=>values.Sum(x=>Read(x)+Read(x)+Offset());
                        [LinqIntercept(Reuse=false)]
                        public static int DisableReuse(int[] values)=>values.Sum(x=>Read(x)+Read(x)+Offset());
                        [LinqIntercept(Hoist=false)]
                        public static int DisableHoist(int[] values)=>values.Sum(x=>Read(x)+Read(x)+Offset());
                        [LinqIntercept(Expand=false)]
                        public static int DisableExpansion(int[] values)=>values.Sum(x=>Read(x)+Read(x)+Offset());
                        public static int Marked(int[] values)=>values.Sum(x=>Read(x).NoReuse+Read(x)+Offset().NoHoist);
                        public static int PreserveRepeatedMarkedExpression(int[] values)=>values.Sum(x=>Read(x)+Read(x)+Offset().NoHoist);
                        public static int DisabledLambda(int[] values)=>
                            values.Sum([LinqIntercept(Expand=false)] (int x)=>Read(x)+Read(x)+Offset());
                    }
                }
            }
            """;
        var (compilation,_)=ExecutableGeneration.Generate(source,"LinqInterceptEvaluationOptionsProbe",11);
        ExecutableGeneration.Run(compilation,"Sample.Container",type=>{
            var run=type.GetMethod("Run")!;
            var reads=type.GetField("Reads")!;
            var offsets=type.GetField("Offsets")!;
            var counts=new (int Reads,int Offsets)[]{(4,2),(4,2),(2,2),(2,1),(4,1),(2,2),(4,2),(4,2),(4,2),(2,2),(2,2),(4,2),(4,2),(2,1)};
            for(var mode=0;mode<counts.Length;mode++){
                reads.SetValue(null,0);
                offsets.SetValue(null,0);
                Assert.Equal(86,run.Invoke(null,[mode,new[]{1,2}]));
                Assert.Equal(counts[mode].Reads,reads.GetValue(null));
                Assert.Equal(counts[mode].Offsets,offsets.GetValue(null));
            }
            return true;
        });
    }

    [Fact]
    public void AssemblyOptionsInvalidateIncrementalGenerationInOtherFiles(){
        const string options="using Seamless.FLinq; [assembly: LinqIntercept(Reuse=true,Hoist=true)]";
        const string queries="""
            using System.Linq;
            namespace Sample;
            public sealed class Container{
                public static int Fixed()=>11;
                public static int Run(int[] values)=>Project(values);
                private static int Project(int[] values)=>values.Sum(x=>x*x+x*x+Fixed());
            }
            """;
        var compilation=GeneratorTestHelpers.CreateCompilation([("Options.cs",options),("Queries.cs",queries)]);
        var driver=GeneratorTestHelpers.CreateDriver().RunGenerators(compilation);
        static string Generated(GeneratorDriver value)=>string.Concat(value.GetRunResult().Results.SelectMany(
            result=>result.GeneratedSources).Select(source=>source.SourceText.ToString()));
        Assert.Contains("is var reused",Generated(driver));
        Assert.Contains("new global::System.Lazy<int>",Generated(driver));

        var before=compilation.SyntaxTrees.Single(tree=>tree.FilePath=="Options.cs");
        var after=CSharpSyntaxTree.ParseText(
            options.Replace("true","false",StringComparison.Ordinal),(CSharpParseOptions)before.Options,before.FilePath);
        driver=driver.RunGenerators(compilation.ReplaceSyntaxTree(before,after));
        Assert.Contains("OptimizedLinq_Project",Generated(driver));
        Assert.DoesNotContain("is var reused",Generated(driver));
        Assert.DoesNotContain("new global::System.Lazy<int>",Generated(driver));

        var disabled=CSharpSyntaxTree.ParseText("using Seamless.FLinq; [assembly: LinqIntercept(Optimizations=LinqOptimizations.None)]",
            (CSharpParseOptions)before.Options,before.FilePath);
        driver=driver.RunGenerators(compilation.ReplaceSyntaxTree(before,disabled));
        Assert.Contains("OptimizedLinq_Project",Generated(driver));
        Assert.DoesNotContain("is var reused",Generated(driver));
        Assert.DoesNotContain("new global::System.Lazy<int>",Generated(driver));
    }
}
