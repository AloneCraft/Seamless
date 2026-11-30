using Seamless.Management.Components;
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

    [Fact]
    public void L3StartsWithRepresentativesAndEveryMemberGetsASampleEvenWithoutACapacityBoundary(){
        var cores=new[]{Lane("core:0","コア 0","0,0"),Lane("core:1","コア 1","0,1")};
        var l2=Lane("l2","L2 統合","0,0;0,1",1024*1024);
        var l3=Lane("l3","L3 統合","0,0;0,1",8*1024*1024);
        var probe=new キャッシュ計測(cores,[l2,l3],["0,0","0,1"]);
        Assert.Equal("l3",probe.次?.キャッシュID);
        while(probe.次 is {} slot){
            var request=slot.要求;
            var value=new PhysicalCacheProbeReading(request.Processor,request.Bytes,request.Instructions,
                request.PressureProcessor,request.PressureBytes,10,new(DateTimeOffset.UnixEpoch,1,500,request.Bytes,1,5),"Measured"){EffectiveBytesPerSecond=5e9};
            probe.記録(slot,value);
        }
        Assert.Equal(new[]{"0,0","0,1"},probe.性能一覧().Where(row=>row.キャッシュID=="l2").Select(row=>row.実測!.Processor));
        Assert.All(probe.推定()["l2"].試料!,sample=>Assert.Equal("0,0",sample.Processor));
        var l3Samples=probe.OS構成の実測()["l3"];
        Assert.Null(probe.推定()["l3"].境界);
        Assert.Contains(l3Samples,sample=>sample.Processor=="0,1"&&sample.PressureProcessor is null&&sample.Bytes==4*1024*1024);
        var concurrent=l3Samples.First(sample=>sample.PressureProcessor=="0,1");
        Assert.Contains(l3Samples,sample=>sample.Processor==concurrent.Processor&&sample.Bytes==concurrent.Bytes&&sample.PressureProcessor is null);
    }

    [Theory]
    [InlineData(true,false,false,true)]
    [InlineData(false,false,false,false)]
    [InlineData(true,true,false,false)]
    [InlineData(true,false,true,false)]
    public void CacheRequiresStableSamplesAndEachPhysicalCoreBeforeClaimingHostWideSharing(bool allowSecondCore,bool provisional,bool wideOnly,bool hostWide){
        var cores=new[]{
            Lane("core:0","コア 0","0,0;0,1"),
            Lane("core:1","コア 1","0,2")
        };
        var cache=Lane("l3","L3 統合","0,0;0,1;0,2",8*1024*1024);
        string[] allowed=allowSecondCore?["0,0","0,1","0,2"]:["0,0","0,1"];
        var probe=new キャッシュ計測(cores,[cache],allowed);
        while(probe.次 is {} slot){
            var request=slot.要求;
            var latency=request.PressureProcessor is null
                ?(request.Bytes<(wideOnly?12:8)*1024*1024?12:40)
                :(request.PressureBytes<4*1024*1024?12:40);
            probe.記録(slot,new(request.Processor,request.Bytes,request.Instructions,request.PressureProcessor,
                request.PressureBytes,latency,new(DateTimeOffset.UnixEpoch,1,500,request.Bytes,1,5,provisional),"Measured"));
            if(probe.済み==8){
                Assert.False(probe.代表が残るか);
                Assert.Equal(new[]{"core:0"},probe.推定()["l3"].接続コア);
            }
        }
        var estimate=probe.推定()["l3"];
        Assert.Equal(hostWide,estimate.根拠.Contains("全コア共有候補",StringComparison.Ordinal));
        Assert.Equal(hostWide?2:1,estimate.接続コア.Length);
        Assert.Equal(!hostWide,estimate.暫定か);
    }

    [Fact]
    public void SyntheticTopologiesKeepReportedProcessorsAndMeasurementsConsistent(){
        Assert.Equal(new[]{1,8,28,32,8,14,32,80,4},PhysicalTopologyFixture.All.Select(fixture=>
            fixture.Cores.Sum(core=>core.Topology!["Processors"].Split(';').Length)));
        foreach(var fixture in PhysicalTopologyFixture.All){
            var allowed=fixture.Processors.ToHashSet(StringComparer.Ordinal);
            foreach(var samples in fixture.CacheSamples.Values){
                Assert.All(samples,sample=>{
                    Assert.Contains(sample.Processor,allowed);
                    if(sample.PressureProcessor is {} peer){
                        Assert.Contains(peer,allowed);
                        Assert.Contains(samples,baseline=>baseline.Processor==sample.Processor&&baseline.Bytes==sample.Bytes&&baseline.PressureProcessor is null);
                    }
                });
            }
            Assert.All(fixture.Routes,route=>{
                Assert.Contains(route.Result.SourceProcessor,allowed);
                Assert.Contains(route.Result.DestinationProcessor,allowed);
            });
        }
        Assert.Empty(PhysicalTopologyFixture.All[0].Routes);
        Assert.Equal(8,PhysicalTopologyFixture.All[7].Processors.Length);
        Assert.Contains(PhysicalTopologyFixture.All[7].Processors,cpu=>cpu.StartsWith("1,",StringComparison.Ordinal));
    }

    private static ResourceLane Lane(string id,string label,string processors,int capacity=0)=>
        new(id,label,"Topology","Host","Topology","None",Topology:new(){["Processors"]=processors,["CacheSize"]=capacity.ToString()});

    [Fact]
    public void DistinguishesRingFromMeshAndKeepsFourNodeCycleAmbiguous(){
        Assert.Equal("リング",コア間経路図.接続形状(Graph(6,[(0,1),(1,2),(2,3),(3,4),(4,5),(5,0)])));
        var mesh=コア間経路図.接続形状(Graph(6,[(0,1),(1,2),(3,4),(4,5),(0,3),(1,4),(2,5)]));
        Assert.Contains(mesh!,new[]{"メッシュ 2×3","メッシュ 3×2"});
        Assert.Null(コア間経路図.接続形状(Graph(4,[(0,1),(1,2),(2,3),(3,0)])));
        Assert.Null(コア間経路図.接続形状(Graph(6,[(0,1),(1,2),(2,0),(3,4),(4,5),(5,3)])));
    }

    private static HashSet<int>[] Graph(int count,(int Source,int Destination)[] edges){
        var neighbors=Enumerable.Range(0,count).Select(_=>new HashSet<int>()).ToArray();
        foreach(var (source,destination) in edges){
            neighbors[source].Add(destination);
            neighbors[destination].Add(source);
        }
        return neighbors;
    }
}
