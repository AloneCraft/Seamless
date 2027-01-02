using InlineDataAttribute=Benchmark.Dynamic.Worker.RegressionDataAttribute;
using TheoryAttribute=Benchmark.Dynamic.Worker.RegressionContractAttribute;
using Seamless.FLinq;

namespace Test.SourceGenerator;

/// <summary>
/// foreach の列挙対象にある LINQ を展開すること。一覧に集めず1件ずつ取り出し、読む順序・途中終了・破棄は System.Linq と同じにする。
/// </summary>
[LinqIntercept(false)]
public sealed class ForEachQueryExpansionTests {
    private const string Members = """
                public static void Where(Log l){foreach(var x in new[]{3,1,2}.Where(v=>v>1))l.Add(x);}
                public static void OrderBy(Log l){foreach(var x in new[]{3,1,2}.OrderBy(v=>v)){l.Add(x);}}
                public static void Break(Log l){foreach(var x in Log.Read(l,5).Where(v=>v%2==1)){l.Add(x);if(x==3)break;}}
                public static void Continue(Log l){foreach(var x in Log.Read(l,4).Where(v=>v>1)){if(x==3)continue;l.Add(x);}}
                public static void Return(Log l){foreach(var x in Log.Read(l,5).Select(v=>v*2)){l.Add(x);if(x==4)return;}}
                public static void Throw(Log l){foreach(var x in Log.Read(l,3).Where(v=>v>0)){l.Add(x);if(x==2)throw new FormatException();}}
                public static void Captured(Log l){var min=0;foreach(var x in new[]{1,5,2,7}.Where(v=>v>min)){min=x;l.Add(x);}}
                public static void Closure(Log l){var f=new List<Func<int>>();foreach(var x in new[]{1,2}.Select(v=>v*3)){f.Add(()=>x);}foreach(var g in f){l.Add(g());}}
                public static void Widen(Log l){foreach(long x in new[]{1,2}.Where(v=>v>1)){l.Add(x);}}
                public static void Cast(Log l){foreach(string x in new object[]{"a",1}.Where(v=>v!=null)){l.Add(x);}}
                public static void Anonymous(Log l){foreach(var x in new[]{1,2}.Select(v=>new{A=v,B=v*2})){l.Add(x.A+x.B);}}
                public static void QuerySyntax(Log l){foreach(var x in from v in new[]{3,1,2} where v>1 select v+1){l.Add(x);}}
                public static void Nested(Log l){foreach(var x in new[]{1,2}.Select(v=>v)){foreach(var y in new[]{10,20}.Where(w=>w>x*10)){l.Add(x+y);}}}
                public static void Conditional(Log l){var c=l.Values.Count==0;foreach(var x in c?new[]{1,2}.Where(v=>v>1):Log.Read(l,2)){l.Add(x);}}
                public static void Materialized(Log l){foreach(var x in new[]{3,1,2}.Where(v=>v>1).ToArray()){l.Add(x);}}
        """;
    private const string Source = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using Seamless.FLinq;
        namespace Sample;
        public sealed class Log {
            public readonly List<string> Values=new();
            public void Add(object value)=>this.Values.Add(value.ToString()!);
            [LinqIntercept(false)]
            public static IEnumerable<int> Read(Log l,int count){try{for(var i=1;i<=count;i++){l.Add("read"+i);yield return i;}}finally{l.Add("dispose");}}
        }
        public sealed class Probe {
            public static string Run(Type type,string name){
                var log=new Log();
                try{type.GetMethod(name)!.Invoke(null,[log]);}catch(System.Reflection.TargetInvocationException e){log.Add(e.InnerException!.GetType().Name);}
                return string.Join(",",log.Values);
            }
            public static string RunFLinq(string name)=>Run(typeof(Entry),name);
            public static string RunLinq(string name)=>Run(typeof(L),name);
        }
        """;

    private static string BuildSource() {
        // 差し替えは呼び出し側で起きるため、名前ごとの呼び出し口を置き、反射ではそこを呼ぶ。
        var entries=string.Concat(global::System.Text.RegularExpressions.Regex.Matches(Members,@"void (\w+)\(Log")
            .Select(static match=>$"public static void {match.Groups[1].Value}(Log l)=>F.{match.Groups[1].Value}(l);\n"));
        return $$"""
            {{Source}}
            [LinqIntercept(true)] public sealed class F{
            {{Members}}
            }
            [LinqIntercept(false)] public sealed class Entry{
            {{entries}}
            }
            [LinqIntercept(false)] public sealed class L{
            {{Members}}
            }
            """;
    }

    [Theory]
    [InlineData("Where")]
    [InlineData("OrderBy")]
    [InlineData("Break")]
    [InlineData("Continue")]
    [InlineData("Return")]
    [InlineData("Throw")]
    [InlineData("Captured")]
    [InlineData("Closure")]
    [InlineData("Widen")]
    [InlineData("Cast")]
    [InlineData("Anonymous")]
    [InlineData("QuerySyntax")]
    [InlineData("Nested")]
    [InlineData("Conditional")]
    [InlineData("Materialized")]
    public void System_Linqと同じ順序で読み同じ結果になる(string name) {
        var (compilation,generated)=ExecutableGeneration.Generate(BuildSource(),"ForEachQueryExpansionProbe",15);
        var (actual,expected)=ExecutableGeneration.Run(compilation,"Sample.Probe",probe=>(
            (string)probe.GetMethod("RunFLinq")!.Invoke(null,[name])!,
            (string)probe.GetMethod("RunLinq")!.Invoke(null,[name])!));
        Assert.Equal(expected,actual);
        Assert.DoesNotContain("UnsupportedLinqExpansion",generated);
    }
}
