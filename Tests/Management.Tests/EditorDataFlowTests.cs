using Seamless.Management;
using Seamless.Management.Components;

namespace Management.Tests;

public sealed class EditorDataFlowTests{
    [Fact]
    public void ConditionalCandidatesMeetBeforeAnUnconditionalCopy(){
        const string code="""
            static class C {
                static void M(int a,int b,bool flag){
                    int x=a;
                    if(flag) x=b;
                    int y=x;
                    Use(y);
                }
                static void Use(long n){}
            }
            """;
        var result=Read(code);
        var read=code.IndexOf("y=x",StringComparison.Ordinal)+2;
        var candidates=result.Where(edge=>edge.先.開始==read&&edge.候補か).ToArray();
        Assert.Equal(2,candidates.Length);
        Assert.All(candidates,edge=>Assert.Equal("x",code.Substring(edge.元.開始,edge.元.長さ)));
        Assert.Contains(result,edge=>edge.元.開始==read&&edge.先.開始==read-2&&!edge.候補か);
        Assert.Contains(result,edge=>edge.元.開始==read-2&&edge.先.開始==code.IndexOf("Use(y)",StringComparison.Ordinal)+4&&!edge.候補か);
    }

    [Fact]
    public void AnArrayWriteWithAnUncertainIndexKeepsBothCandidates(){
        const string code="""
            static class C {
                static int M(int[] items,int i,int j){
                    int before=items[i];
                    items[j]=10;
                    return items[i];
                }
            }
            """;
        var result=Read(code);
        var read=code.LastIndexOf("items[i]",StringComparison.Ordinal);
        var candidates=result.Where(edge=>edge.先.開始==read&&edge.候補か).ToArray();
        Assert.Equal(2,candidates.Length);
        Assert.Contains(candidates,edge=>edge.理由?.Contains("異なる",StringComparison.Ordinal)==true);
        Assert.Contains(candidates,edge=>edge.理由?.Contains("一致",StringComparison.Ordinal)==true);
        Assert.Contains(result,edge=>edge.参照か&&edge.先.開始==read);
    }

    [Fact]
    public void ReachingDefinitionsIncludeTheNextLoopIteration(){
        const string code="""
            static class C {
                static void M(bool repeat,int initial){
                    int x=initial;
                    while(repeat){
                        Use(x);
                        x=2;
                    }
                }
                static void Use(int value){}
            }
            """;
        var read=code.IndexOf("Use(x)",StringComparison.Ordinal)+4;
        var candidates=Read(code).Where(edge=>edge.先.開始==read&&edge.候補か).ToArray();
        Assert.Contains(candidates,edge=>edge.元.開始<read);
        Assert.Contains(candidates,edge=>edge.元.開始>read);
    }

    private static データフロー解析.接続[] Read(string code)=>
        データフロー解析.読む(new SourceSnapshot("test",[new("C.cs",code)],[]),CancellationToken.None);

    [Fact]
    public void ArrayReadConditionIdentifiesBothIndexExpressions(){
        const string code="static class C { static int M(int[] items,int i,int j){ int a=items[i]; return items[j]; } }";
        Assert.Contains(Read(code),edge=>edge.候補か&&edge.理由?.StartsWith("i == j",StringComparison.Ordinal)==true);
    }

    [Fact]
    public void CallsAcrossFilesHaveTheirOwnArgumentsAndReturnEdges(){
        const string caller="partial class C { int M(int a,int b){ int x=Echo(a); int y=Echo(b); return x; } }";
        const string callee="partial class C { static int Echo(int number)=>number; }";
        var snapshot=new SourceSnapshot("test",[new("Caller.cs",caller),new("Callee.cs",callee)],[]);
        var cross=データフロー解析.読む(snapshot,CancellationToken.None).Where(edge=>edge.元.パス!=edge.先.パス).ToArray();
        Assert.Equal(4,cross.Length);
        Assert.Equal(2,cross.Count(edge=>edge.呼出し入口か));
        Assert.Equal(2,cross.Select(edge=>edge.呼出しID).Distinct().Count());
    }

    [Fact]
    public void AMethodWithMultipleReturnsShowsEachCandidate(){
        const string code="static class C { static int Pick(bool b,int a,int c){ if(b) return a; return c; } static int Use(bool flag){ var n=Pick(flag,1,2); return n; } }";
        var call=code.IndexOf("Pick(flag",StringComparison.Ordinal);
        var candidates=Read(code).Where(edge=>edge.先.開始==call&&edge.候補か).ToArray();
        Assert.Equal(2,candidates.Length);
        Assert.Equal(new[]{"a","c"},candidates.Select(edge=>code.Substring(edge.元.開始,edge.元.長さ)).Order().ToArray());
    }
}
