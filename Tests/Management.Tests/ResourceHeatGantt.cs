using System.Net;
using Seamless.Management;

namespace Management.Tests;

public sealed class ResourceHeatGantt{
    [Fact]public void ZeroAndUnavailableStatesHaveDifferentValuesAndValidation(){
        var trace=Trace();trace.Validate();Assert.Equal(0,trace.Samples[0].Value);Assert.Equal(0,trace.Samples[0].Percent);
        Assert.Null(trace.Samples[1].Value);Assert.Equal("Missing",trace.Samples[1].State);
        Assert.Throws<InvalidDataException>(()=>(trace with{Samples=[trace.Samples[1] with{Value=0}]}).Validate());
        Assert.Throws<InvalidDataException>(()=>(trace with{Samples=[trace.Samples[0] with{Percent=double.NaN}]}).Validate());
        Assert.Throws<InvalidDataException>(()=>(trace with{Samples=[trace.Samples[0] with{Value=double.PositiveInfinity}]}).Validate());
        Assert.Throws<InvalidDataException>(()=>(trace with{Lanes=[trace.Lanes[0] with{PercentBasis=null}],Samples=[trace.Samples[0]]}).Validate());
        (trace with{Lanes=[trace.Lanes[0] with{Label=new('x',4096)}],Samples=[]}).Validate();
        Assert.Throws<InvalidDataException>(()=>(trace with{Lanes=[trace.Lanes[0] with{Label=new('x',4097)}],Samples=[]}).Validate());
    }

    private static ResourceHeatTrace Trace(Guid? execution=null){
        var id=execution??Guid.NewGuid();
        return new(id,"definition","Query",1,new('A',64),true,new("os-clock",1000,1000,DateTimeOffset.UnixEpoch),[
            new("logical-0","Logical CPU 0","CPU","Host","CpuBusy","Percent",PhysicalResourceId:"cpu0",PercentBasis:new("One logical processor",1,"LogicalProcessor","OS accounting")),
            new("process-memory","Process working set","Memory","Process","WorkingSet","Bytes")
        ],[
            new("logical-0",1000,1100,0,0),new("logical-0",1100,1200,null,null,"Missing","Unknown",MissingReason:"CounterUnavailable"),
            new("process-memory",1050,1050,1024,null,Aggregation:"Instant")
        ],TimeSpan.FromMilliseconds(100),0,[]);
    }
}
