using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Seamless.Management;
using Seamless.Management.Components;
using Designer=Seamless.Management.DatabaseDesigner;
namespace Management.Tests;
public sealed class QueryDisplayTests{
    private static (global::Seamless.Management.ExecutionPlanDocument Plan,string Source) Expand(string expression){
        var code=$$$$"""
            namespace Sample;
            public class Database{public interface IReader{int Number{get;}}}
            public static class Queries{
                extension(Database.IReader q){
                    public long F(long x,int y){var a=x-y;return a;}
                    public long F(string x,int y)=>999;
                    public long G(int a)=>q.F(y:q.Number,x:a);
                    public long Loop(int a)=>a==0?0:q.Loop(a-1);
                    public long Entry{get{var a=12;return {{{{expression}}}};}}
                }
            }
            """;
        var database=new Definition("d","Sample",DefinitionKind.Database,"Sample.Database","",new("v1",[new("Db.cs",code)],[]));
        var compilation=Designer.Compilation(database);
        var selection=Designer.ExpandQueryDisplay(database,database,"Entry",compilation,compilation,compilation.AssemblyName!,[],new("Entry",[],[]));
        return (Assert.IsType<global::Seamless.Management.ExecutionPlanDocument>(selection.UnexpandedSourcePlan),code);
    }
    [Fact]
    public void NestedOverloadKeepsArgumentOrderConversionsAndScopes(){
        var (plan,source)=Expand("q.G(a++)");
        var text=plan.Nodes[0].Properties[Designer.DisplayBody];
        Assert.DoesNotContain("999",text);
        Assert.Contains("a_1",text);
        Assert.Contains("a_2",text);
        Assert.Single(text.Split("a++").Skip(1));
        Assert.Contains("q_1.Number, a_1",text);
        Assert.Null(plan.GeneratedCode);
        Assert.False(plan.Nodes[0].Properties.ContainsKey(Designer.DisplayGenerated));
        var syntax=CSharpSyntaxTree.ParseText(source.Replace("public long Entry{get{var a=12;return q.G(a++);}}",text));
        var errors=CSharpCompilation.Create("Display",[syntax],global::Seamless.Management.SourceEditor.PlatformReferences(),new(OutputKind.DynamicallyLinkedLibrary))
            .GetDiagnostics().Where(d=>d.Severity==DiagnosticSeverity.Error);
        Assert.Empty(errors);
        var document=計画コード表示.展開コード(plan,text);
        var call=Assert.Single(plan.Nodes,node=>node.Label=="F");
        var range=Assert.Single(document.範囲,item=>item.ID==call.Id);
        var selected=document.本文.Substring(range.開始,range.長さ);
        Assert.Contains("a_2",selected);
        Assert.DoesNotContain("a++",selected);
        Assert.Equal(call.Id,document.範囲.Where(item=>item.開始<=range.開始&&range.開始<item.開始+item.長さ).MinBy(item=>item.長さ)!.ID);
    }
    [Fact]
    public void CycleEndsAtTheBoundReference(){
        var (plan,_)=Expand("q.Loop(a)");
        Assert.Single(plan.Nodes,node=>node.Label.Contains("再帰参照",StringComparison.Ordinal));
        Assert.Contains("再帰参照",plan.Nodes[0].Properties[Designer.DisplayBody]);
        Assert.True(plan.Nodes.Length<6);
    }
}
