using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Seamless.Management;
using Designer=Seamless.Management.DatabaseDesigner;

namespace Management.Tests;

public sealed class ViewPlanSourcePresentation{

    [Fact]
    public void FinalDisplayFollowsOnlyBoundGeneratedDeclarations(){
        var root=Plan("Root","root","ReadView();",[new("view","View","View()")]);
        var view=Plan("View()","view","ReadNested();",[new("nested","Nested","Nested()")]) with{StandaloneView=true};
        var nested=Plan("Nested()","nested","return ReadTable();",[]) with{StandaloneView=true};
        var unrelated=Plan("Nested(int)","unrelated","return DifferentOverload();",[]) with{StandaloneView=true};
        var selection=new QueryPlanSelection("Root",[],[root]){UnexpandedSourcePlan=root};

        var result=Designer.ExpandFinalQueryDisplay(selection,[root],[view,nested,unrelated]);
        var text=result.UnexpandedSourcePlan!.Nodes[0].Properties[Designer.DisplayFinalBody];
        Assert.Contains("ReadView();",text);
        Assert.Contains("ReadNested();",text);
        Assert.Contains("return ReadTable();",text);
        Assert.DoesNotContain("DifferentOverload",text);
        Assert.Equal("ReadView();",root.GeneratedCode!.BodyText);
        Assert.False(root.Nodes[0].Properties.ContainsKey(Designer.DisplayFinalBody));

        static global::Seamless.Management.ExecutionPlanDocument Plan(string method,string id,string body,GeneratedSourceCall[] calls)=>
            new(2,method,"test","","",[new("root","SourceOperator",method,[],null,null,0,0,new())],JsonSerializer.SerializeToElement(new{})){
                GeneratedCode=new("Unknown",method,null,body,[],[],[],[]){Expansion=new(id,[body],calls,true)}
            };
    }
    public class Reads:DispatchProxy{
        public QueryPlanResult Result=null!;
        protected override object? Invoke(MethodInfo? method,object?[]? args){
            if(method!.Name==nameof(IManagementOperations.QueryTraceAsync)){return Task.FromException<QueryTracePage>(new ManagementException("Unsupported","trace unavailable"));}
            Assert.Equal(nameof(IManagementOperations.QueryPlansAsync),method!.Name);
            return Task.FromResult(this.Result);
        }
    }
}
