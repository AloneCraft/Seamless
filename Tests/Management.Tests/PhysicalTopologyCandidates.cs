using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

public sealed class PhysicalTopologyCandidates{
    [Theory]
    [InlineData(7,21)]
    [InlineData(28,378)]
    public void BaselineRoundsCoverEveryPairWithoutReusingACpuInARound(int count,int expected){
        var cpus=Enumerable.Range(0,count).Select(i=>$"0,{i}").ToArray();
        var rounds=PhysicalInterferenceSurvey.Rounds(cpus).ToArray();
        Assert.All(rounds,round=>Assert.Equal(round.Length*2,round.SelectMany(pair=>new[]{pair.Source,pair.Destination}).Distinct().Count()));
        Assert.Equal(expected,rounds.SelectMany(round=>round).Select(pair=>string.Join(';',new[]{pair.Source,pair.Destination}.Order())).Distinct().Count());
    }

    [Fact]
    public void InterferenceUsesMatchedBaselinesAndKeepsBothDirectionsOfImpact(){
        var root=Path.Combine(Path.GetTempPath(),"interference-"+Guid.NewGuid().ToString("N"));
        string[] cpus=["0,0","0,1","0,2","0,3"];
        var first=new PhysicalInterferenceRoute(cpus[0],cpus[1]);
        var second=new PhysicalInterferenceRoute(cpus[2],cpus[3]);
        var comparison=Guid.NewGuid();
        PhysicalInterferenceSample Sample(PhysicalInterferenceRoute route,PhysicalInterferenceRoute? concurrent,double bandwidth,double latency,Guid? id)=>
            new(route,concurrent,DateTimeOffset.UnixEpoch,4096,16384,10,bandwidth,latency,1,100){Comparison=id};
        PhysicalInterferenceSample[] samples=[
            Sample(first,null,1200,1,null),Sample(second,null,400,1,null),
            Sample(first,null,12,10,comparison),Sample(second,null,4,15,comparison),
            Sample(first,second,9,12,comparison),Sample(second,first,4,15,comparison)
        ];
        var identity=System.Text.Encoding.UTF8.GetBytes("v2|fixture|"+string.Join(';',cpus));
        var directory=Directory.CreateDirectory(Path.Combine(root,"physical-interference"));
        var name=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(identity))+".json";
        File.WriteAllText(Path.Combine(directory.FullName,name),System.Text.Json.JsonSerializer.Serialize(new{samples,profiles=Array.Empty<PhysicalInterferenceCpuProfile>()},new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        var report=new PhysicalInterferenceSurvey(root,"fixture",cpus);
        var impact=Assert.Single(report.Run(new(0,first.Source,first.Destination),null,default).Estimates,item=>item.Measured);
        var reverse=Assert.Single(report.Run(new(0,second.Source,second.Destination),null,default).Estimates,item=>item.Measured);
        Assert.Equal(0.25,impact.BandwidthLoss);
        Assert.Equal(0.20,impact.LatencyIncrease!.Value,8);
        Assert.Equal(0d,reverse.BandwidthLoss);
    }

    [Theory]
    [InlineData(4,3)]
    [InlineData(8,210)]
    [InlineData(28,61425)]
    public void PairSmokeEnumeratesEveryDisjointPairingOnce(int processors,int total){
        var cases=PhysicalCoreProbe.PairSmokeCases(processors).ToArray();
        Assert.Equal(total,cases.Length);
        Assert.Equal(total,cases.Distinct().Count());
        Assert.All(cases,item=>Assert.Equal(4,new[]{item.A,item.B,item.C,item.D}.Distinct().Count()));
    }

    [Fact]
    public async Task OwnerPipeRoutesPhysicalProbeRequestsToTheirValidators(){
        if(!OperatingSystem.IsWindows()){return;}
        var tests=Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")??Path.GetTempPath();
        var root=Path.Combine(tests,"physical-probe-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store);
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var smoke=await Assert.ThrowsAsync<ManagementException>(()=>client.MeasurePhysicalPairSmokeAsync(new([],0,1),limit.Token));
        var cache=await Assert.ThrowsAsync<ManagementException>(()=>client.MeasurePhysicalCacheAsync(new("0,0",0),limit.Token));
        Assert.Equal(PhysicalCoreProbe.AllowedProcessors().Length==0?"Unsupported":"InvalidRequest",smoke.Code);
        Assert.Equal(System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture==System.Runtime.InteropServices.Architecture.X64
            ?"InvalidRequest":"Unsupported",cache.Code);
    }

}
