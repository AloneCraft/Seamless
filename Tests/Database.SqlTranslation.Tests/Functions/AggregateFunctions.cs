using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Seamless.Linq.Analyzers;
using F=Seamless.Database.SqlServer.Functions.AggregateFunctions;
using static Database.SqlServer.Functions.Tests.SqlServerOracle;
namespace Database.SqlServer.Functions.Tests;
public sealed class AggregateFunctions{
    private static string Over(string aggregate,string values)=>$"(SELECT {aggregate} FROM (VALUES {values}) v(x))";
    [Fact]
    public async Task SqlAggregateAndRecursiveProjectionAcceptUnorderedRows(){
        const string source="""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using Seamless.Database.SqlServer.Functions;
            using Sets=Seamless.Collections;
            class C{
                int? Sum(Sets.ISet<int?> source)=>AggregateFunctions.Sum(source.Select(value=>value));
                IEnumerable<object?[]> Cte(Sets.ISet<int?> source)=>SqlRecursiveCte.Project(source,
                    frontier=>Seamless.Linq.Set.SelectMany(source,left=>frontier,(left,right)=>left??right),
                    rows=>Seamless.Linq.Set.SelectMany(rows,left=>source.Select(right=>new object?[]{left,right})),0);
                int Other(Func<Sets.ISet<int?>,IEnumerable<int?>> callback)=>0;
                int Escapes()=>Other(rows=>rows);
                int? First(Sets.ISet<int?> source)=>source.First();
            }
            """;
        var references=((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path=>MetadataReference.CreateFromFile(path));
        var compilation=CSharpCompilation.Create("SqlSequenceBoundaries",
            [CSharpSyntaxTree.ParseText(source)],references,new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,nullableContextOptions:NullableContextOptions.Enable));
        Assert.DoesNotContain(compilation.GetDiagnostics(),item=>item.Severity==DiagnosticSeverity.Error);
        var diagnostics=await compilation.WithAnalyzers([new UnorderedEnumerableAnalyzer()]).GetAnalyzerDiagnosticsAsync();
        var lost=Assert.Single(diagnostics,item=>item.Id=="SEAMLINQ002");
        Assert.Contains("rows=>rows",lost.Location.SourceTree!.GetText().Lines.GetLineFromPosition(lost.Location.SourceSpan.Start).ToString());
        Assert.Single(diagnostics,item=>item.Id=="SEAMLINQ001");
    }
    [SqlServerFact,Trait("Category","SqlServer")]public void MatchesSqlServer(){
        Check(
            (Over("SUM(x)","(1),(2),(NULL)"),()=>F.Sum(new int?[]{1,2,null})),
            (Over("SUM(x)","(CAST(NULL AS int))"),()=>F.Sum(new int?[]{null})),
            (Over("SUM(x)","(2147483647),(1)"),()=>F.Sum(new int?[]{int.MaxValue,1})),
            (Over("AVG(x)","(1),(2)"),()=>F.Avg(new int?[]{1,2})),
            (Over("AVG(x)","(-1),(-2)"),()=>F.Avg(new int?[]{-1,-2})),
            (Over("AVG(x)","(CAST(1 AS decimal(10,2))),(CAST(2 AS decimal(10,2)))"),()=>F.Avg(new decimal?[]{1m,2m},2)),
            (Over("AVG(x)","(CAST(1 AS decimal(10,2))),(CAST(1 AS decimal(10,2))),(CAST(2 AS decimal(10,2)))"),()=>F.Avg(new decimal?[]{1m,1m,2m},2)),
            (Over("STRING_AGG(x,',')","('a'),(NULL),('b')"),()=>F.StringAgg(new[]{"a",null,"b"},",")),
            (Over("STRING_AGG(x,',')","(CAST(NULL AS varchar(10)))"),()=>F.StringAgg(new string?[]{null},","))
        );
    }
}
