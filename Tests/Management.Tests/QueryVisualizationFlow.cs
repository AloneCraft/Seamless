using System.Text.Json;
using System.Net;
using Seamless.Management;
using Plan=Seamless.Management.ExecutionPlanDocument;

namespace Management.Tests;

public sealed class QueryVisualizationFlow{
    [Fact]public void QuantitiesKeepLargeAndFractionalEstimatesExactAndRejectNoncanonicalOrObservedFractions(){
        foreach(var text in new[]{"0","1","0.5","1.25",new string('9',256),"0."+new string('0',253)+"1"}){
            var quantity=new FlowQuantity(text,"Estimated","OperatorOutput",true);quantity.Validate();Assert.Equal(text,quantity.DecimalValue);
        }
        foreach(var text in new[]{"","00","01","1.0","0.0",".5","1.","1e6","-1","+1","1,000",new string('9',257),"NaN","1..1"}){
            Assert.Throws<InvalidDataException>(()=>new FlowQuantity(text,"Estimated","OperatorOutput",true).Validate());
        }
        Assert.Throws<InvalidDataException>(()=>new FlowQuantity("0.5","Observed","OperatorOutput",true).Validate());
        FlowQuantity.Unknown().Validate();new FlowQuantity("0","Observed","OperatorOutput",true).Validate();
        Assert.Throws<InvalidDataException>(()=>new FlowQuantity("0","Unknown","OperatorOutput",false,"NotCollected").Validate());
        Assert.Throws<InvalidDataException>(()=>new FlowQuantity("1","Observed","OperatorOutput",true,ByteFormat:"Utf8").Validate());
    }
    [Fact]public void ProjectionIncludesOnlyOriginalFlowAndKeepsSharedNodesAndUnknownQuantities(){
        var data=Fixture();Assert.Equal(4,data.Ports.Count(port=>port.Direction=="Output"));Assert.Equal(3,data.Links.Length);
        Assert.Empty(data.PortQuantities);Assert.Empty(data.LinkQuantities);Assert.All(data.Links,link=>Assert.Equal("LogicalReference",link.Relation));
        Assert.Single(data.Ports,port=>port.Node.NodeId=="a"&&port.Direction=="Output");
        var shared=data with{Links=[..data.Links,new("shared","out:a","in:result:0","ReuseReference")]};shared.Validate();
        Assert.Throws<InvalidDataException>(()=>(data with{Identity=data.Identity with{PlanKey=new('F',64)}}).Validate());
        var foreign=data.Ports[0] with{Node=new("other",data.Ports[0].Node.NodeId)};
        Assert.Throws<InvalidDataException>(()=>(data with{Ports=[foreign,..data.Ports.Skip(1)]}).Validate());
    }
    [Fact]public void DifferentExecutionsAndClockRangesAreRejected(){
        var id=Guid.NewGuid();var data=Fixture(id);
        var clock=new VisualizationClock("execution-relative:"+id.ToString("N"),id,TimeSpan.TicksPerSecond,"ExecutionRelativeDerived");
        var interval=new VisualizationInterval("whole",id,"query",null,clock.Id,"query","Query",0,10,"QueryInclusive");
        var observed=data with{Clocks=[clock],Intervals=[interval]};observed.Validate();
        Assert.Throws<InvalidDataException>(()=>(observed with{Intervals=[interval with{ExecutionId=Guid.NewGuid()}]}).Validate());
        Assert.Throws<InvalidDataException>(()=>(observed with{Intervals=[interval with{EndTicks=-1}]}).Validate());
        Assert.Throws<InvalidDataException>(()=>(observed with{Events=[new("first",id,"query",null,"missing","query",0,"FirstOutput")]}).Validate());
    }
    internal static QueryVisualizationData Fixture(Guid? execution=null){
        ExecutionPlanNode Node(string id)=>new(id,"SourceOperator",id,[],null,null,0,0,[]){Layer="Original"};
        var plan=new Plan(2,"Queries.Run()","test",new('A',64),new('B',64),[Node("a") with{Kind="SourceInput"},Node("b") with{Kind="SourceInput"},Node("join"),Node("result"),new("expression","Expression","Equal",[],null,null,0,0,[])],JsonSerializer.SerializeToElement(new{})){
            Edges=[new("a","join","OriginalDataFlow","left"),new("b","join","OriginalDataFlow","right"),new("join","result","OriginalDataFlow"),new("expression","join","ExpressionDependency"),new("a","join","SelectedReference"),new("join","expression","SourceMapping")]
        };
        var target=new QueryPlanResult("db",1,new('C',64),new('D',64),false,new("query",[plan.MethodKey],[plan]));
        return QueryVisualizationData.FromPlan(target,plan,execution);
    }
}
