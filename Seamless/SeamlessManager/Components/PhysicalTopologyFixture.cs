using Node=Seamless.Management.Components.物理構成ビュー.資源ノード;

namespace Seamless.Management.Components;

public sealed class PhysicalTopologyFixture{
    private sealed record Group(string Name,int Cores,int Threads,int L2Members,int L3MiB);
    private static readonly DateTimeOffset SampleTime=new(2026,1,1,0,0,0,TimeSpan.Zero);
    internal static readonly PhysicalTopologyFixture[] All=[
        new("最小構成 · 1 コア",1,[new("均質",1,1,1,0)]),
        new("均質 · 4 コア・共有 L3",1,[new("均質",4,2,1,8)]),
        new("Intel 型 · 28 論理 CPU",1,[new("P",8,2,1,0),new("E",12,1,4,0)],sharedL3:30),
        new("AMD X3D 型 · 非対称 2 CCD",1,[new("CCD 0",8,2,1,32),new("CCD 1",8,2,1,96)]),
        new("Apple M1 型 · 4P＋4E",1,[new("P クラスタ",4,1,4,0),new("E クラスタ",4,1,4,0)]),
        new("Intel Core Ultra 型 · タイル",1,[new("Compute P",4,2,1,0),new("Compute E",4,1,4,0),new("SoC LP-E",2,1,2,0)],sharedL3:16,tiles:true),
        new("AMD EPYC 型 · 1 ソケット・2 NUMA",2,[new("CCD 0",4,2,1,16),new("CCD 1",4,2,1,16),new("CCD 2",4,2,1,16),new("CCD 3",4,2,1,16)]),
        new("大規模 · 80 論理 CPU（計測可能 8）",2,[new("区画 0",20,2,1,24),new("区画 1",20,2,1,24)],limited:true),
        new("OS 報告の欠落 · 容量と接続が不明",0,[new("均質",4,1,1,4)],missing:true)
    ];

    internal string Name{get;}
    internal ResourceLane[] Cores{get;}
    internal ResourceLane[] Caches{get;}
    internal string[] Processors{get;}
    internal int NumaCount{get;}
    internal Node[][] Resources{get;}
    internal IReadOnlyDictionary<string,PhysicalCacheProbeReading[]> CacheSamples{get;}
    internal キャッシュ構成図.経路測定[] Routes{get;}
    private readonly Dictionary<string,int> CpuGroups=new(StringComparer.Ordinal);

    private PhysicalTopologyFixture(string name,int numaCount,Group[] groups,int sharedL3=0,bool tiles=false,bool limited=false,bool missing=false){
        this.Name=name;
        this.NumaCount=numaCount;
        var cores=new List<ResourceLane>();
        var caches=new List<ResourceLane>();
        var clusterNodes=new List<Node>();
        var memberships=new Dictionary<string,int>(StringComparer.Ordinal);
        var nextCpu=0;
        for(var groupIndex=0;groupIndex<groups.Length;groupIndex++){
            var group=groups[groupIndex];
            var members=new List<ResourceLane>();
            for(var i=0;i<group.Cores;i++){
                var number=cores.Count;
                var processors=new List<string>();
                for(var thread=0;thread<group.Threads;thread++){
                    processors.Add($"{nextCpu/64},{nextCpu%64}");
                    this.CpuGroups.Add(processors[^1],groupIndex);
                    nextCpu++;
                }
                var lane=Lane($"core:{number}",$"{group.Name} {i}","PhysicalCore",processors);
                members.Add(lane);
                cores.Add(lane);
                memberships.Add(lane.Id,groupIndex);
                caches.Add(Lane($"l1i:{number}","L1 命令","SharedCache",processors,32*1024));
                caches.Add(Lane($"l1d:{number}","L1 データ","SharedCache",processors,48*1024));
            }
            foreach(var partition in members.Chunk(group.L2Members)){
                caches.Add(Lane($"l2:{partition[0].Id}","L2 統合","SharedCache",partition.SelectMany(Cpus),group.L2Members*512*1024));
            }
            if(group.L3MiB>0){
                caches.Add(Lane($"l3:{groupIndex}","L3 統合","SharedCache",members.SelectMany(Cpus),missing?null:group.L3MiB*1024*1024));
            }
            if(groups.Length>1){
                var parent=tiles?groupIndex==2?"soc":"compute":numaCount>1?$"numa:{groupIndex*numaCount/groups.Length}":"pci:cpu";
                clusterNodes.Add(new($"group:{groupIndex}",group.Name,"合成",parent,所属コア:[..members.Select(core=>core.Id)]));
            }
        }
        if(sharedL3>0){
            var members=tiles?cores.Where(core=>memberships[core.Id]!=2):cores;
            caches.Add(Lane("l3:shared","L3 統合","SharedCache",members.SelectMany(Cpus),sharedL3*1024*1024));
        }
        this.Cores=[..cores];
        this.Caches=[..caches];
        var cpuList=cores.SelectMany(Cpus).ToArray();
        this.Processors=limited?[..cpuList.Take(4),..cpuList.TakeLast(4)]:cpuList;
        var allowed=this.Processors.ToHashSet(StringComparer.Ordinal);
        var package=new Node("pci:cpu","CPU パッケージ","合成");
        Node[] intermediate=tiles?[new("compute","Compute タイル","CPU",package.ID),new("soc","SoC タイル","低消費電力 E",package.ID),
            new("gpu","GPU タイル","GPU",package.ID),new("io","I/O タイル","I/O",package.ID)]:
            [..Enumerable.Range(0,numaCount).Select(i=>new Node($"numa:{i}",$"NUMA {i}","合成",package.ID))];
        this.Resources=[[package],intermediate,[..clusterNodes],
            [..Enumerable.Range(0,numaCount).Select(i=>new Node($"dram:{i}",$"DRAM {i}","合成",$"numa:{i}",16L<<30))]];
        this.CacheSamples=caches.ToDictionary(cache=>cache.Id,cache=>Samples(cache,allowed),StringComparer.Ordinal);
        var available=cores.Where(core=>Cpus(core).Any(allowed.Contains)).ToArray();
        this.Routes=[..from source in available from destination in available
            where source!=destination
            let same=memberships[source.Id]==memberships[destination.Id]
            let route=new PhysicalCoreMeasurement(Cpus(source).First(allowed.Contains),Cpus(destination).First(allowed.Contains),
                same?42:108,(same?28:11)*1e9,SampleTime)
            select new キャッシュ構成図.経路測定(source.Id,destination.Id,route)];
    }

    internal IEnumerable<(string Workload,PhysicalInterferenceEstimate Result)> 干渉例(PhysicalCoreMeasurement sample){
        var sourceGroup=this.CpuGroups[sample.SourceProcessor];
        var destinationGroup=this.CpuGroups[sample.DestinationProcessor];
        var candidates=this.Routes.Select(route=>route.Result).Where(peer=>
            peer.SourceProcessor!=sample.SourceProcessor&&peer.SourceProcessor!=sample.DestinationProcessor&&
            peer.DestinationProcessor!=sample.SourceProcessor&&peer.DestinationProcessor!=sample.DestinationProcessor);
        var sameGroups=candidates.FirstOrDefault(peer=>
            this.CpuGroups[peer.SourceProcessor]==sourceGroup&&this.CpuGroups[peer.DestinationProcessor]==destinationGroup)
            ??candidates.FirstOrDefault(peer=>OverlapsGroup(peer.SourceProcessor)||OverlapsGroup(peer.DestinationProcessor));
        if(sameGroups is not null){yield return ("同じグループを使う通信",Estimate(sameGroups,.30,.40));}
        var separate=candidates.FirstOrDefault(peer=>!OverlapsGroup(peer.SourceProcessor)&&!OverlapsGroup(peer.DestinationProcessor));
        if(separate is not null){
            yield return ("別グループ内の通信",Estimate(separate,.06,.08));
            if(this.NumaCount==1){yield return ("同じ DRAM 領域を読み出す",Estimate(separate,.35,.47));}
        }

        bool OverlapsGroup(string cpu)=>this.CpuGroups[cpu]==sourceGroup||this.CpuGroups[cpu]==destinationGroup;
        PhysicalInterferenceEstimate Estimate(PhysicalCoreMeasurement peer,double loss,double delay)=>new(
            new(sample.SourceProcessor,sample.DestinationProcessor),new(peer.SourceProcessor,peer.DestinationProcessor),loss,delay,3,false);
    }

    private static ResourceLane Lane(string id,string label,string kind,IEnumerable<string> cpus,int? capacity=null){
        var topology=new Dictionary<string,string>(StringComparer.Ordinal){["Processors"]=string.Join(';',cpus)};
        if(capacity is {} bytes){topology.Add("CacheSize",bytes.ToString(System.Globalization.CultureInfo.InvariantCulture));}
        return new(id,label,kind,"Host","Topology","None",Topology:topology);
    }

    private static string[] Cpus(ResourceLane lane)=>lane.Topology!["Processors"].Split(';',StringSplitOptions.RemoveEmptyEntries);

    private static PhysicalCacheProbeReading[] Samples(ResourceLane cache,HashSet<string> allowed){
        var cpus=Cpus(cache).Where(allowed.Contains).ToArray();
        if(cpus.Length==0){return [];}
        var capacity=int.TryParse(cache.Topology!.GetValueOrDefault("CacheSize"),out var bytes)?bytes:4*1024*1024;
        var instructions=cache.Label=="L1 命令";
        var latency=cache.Label.StartsWith("L1 ",StringComparison.Ordinal)?1.2:cache.Label=="L2 統合"?4.6:16.5;
        var samples=new List<PhysicalCacheProbeReading>();
        for(var i=0;i<cpus.Length;i++){
            var variation=1+i*.035;
            foreach(var footprint in new[]{capacity/2,capacity*3/4,capacity*5/4}){
                var factor=footprint>capacity?2.4:1;
                samples.Add(Reading(cpus[i],footprint,null,0,latency*factor*variation,40e9/factor/variation));
            }
        }
        if(cpus.Length>=2){
            samples.Add(Reading(cpus[0],capacity/2,cpus[^1],capacity*3/4,latency*1.32,28e9));
        }
        return [..samples];

        PhysicalCacheProbeReading Reading(string cpu,int size,string? peer,int pressure,double delay,double bandwidth)=>
            new(cpu,size,instructions,peer,pressure,delay,new(SampleTime,8,400,size,3,null),"Measured"){
                EffectiveBytesPerSecond=bandwidth,AccessBytes=size
            };
    }
}
