using FactAttribute=Benchmark.Dynamic.Worker.RegressionContractAttribute;

namespace Test.SourceGenerator;

public sealed class SelectManyConcreteListTests {
    [Fact]
    public void 直接作ったリストは具体型で列挙し派生型の列挙契約も保つ() {
        const string source = """
            using System;
            using System.Collections;
            using System.Collections.Generic;
            using System.Linq;
            using Seamless.FLinq;

            namespace Sample;

            public sealed class DerivedList : List<int>, IEnumerable<int> {
                IEnumerator<int> IEnumerable<int>.GetEnumerator() {
                    yield return 90;
                    yield return 91;
                }
                IEnumerator IEnumerable.GetEnumerator() => ((IEnumerable<int>)this).GetEnumerator();
            }

            public sealed class Sink {
                public readonly List<int> Values = new();
                public void Consume<T>(T value) => this.Values.Add((int)(object)value!);
            }

            public sealed class Probe {
                public static IEnumerable<int> Source() {
                    yield return 1;
                    yield return 3;
                }

                public sealed class Optimized {
                    [LinqIntercept(true)]
                    public static IEnumerable<int> Lazy() => Source().SelectMany(x => new List<int> { x, x, x + 1 }).Where(y => y != 99);

                    [LinqIntercept(true)]
                    public static void Direct(Sink sink) => sink.Consume(Source().SelectMany(x => new List<int> { x, x + 1 }).Where(y => y != 99));

                    [LinqIntercept(true)]
                    public static IEnumerable<int> Derived(List<int> values) => Source().SelectMany(_ => values).Where(y => y != 99);
                }

                public static string Run() {
                    using var early = Optimized.Lazy().GetEnumerator();
                    if(!early.MoveNext() || early.Current != 1) throw new InvalidOperationException();
                    var sink = new Sink();
                    Optimized.Direct(sink);
                    return string.Join(",", Optimized.Lazy()) + "|" + string.Join(",", sink.Values) + "|" + string.Join(",", Optimized.Derived(new DerivedList()));
                }
            }
            """;

        var (compilation,generated) = ExecutableGeneration.Generate(source,"SelectManyConcreteListProbe",2);
        var actual = ExecutableGeneration.Run(compilation,"Sample.Probe",probe => (string)probe.GetMethod("Run")!.Invoke(null,null)!);
        Assert.Equal("1,1,2,3,3,4|1,2,3,4|90,91,90,91",actual);
        // 遅延入口の列挙子フィールドと、消費融合で使う具体型の foreach の両方を確認する。
        Assert.True(System.Text.RegularExpressions.Regex.IsMatch(generated,@"List<(?:int|global::System.Int32)>\.Enumerator"));
        Assert.True(System.Text.RegularExpressions.Regex.IsMatch(generated,@"foreach\s*\([^\r\n]+in\s*\(global::System.Collections.Generic.List<(?:int|global::System.Int32)>\)"));
    }
}

