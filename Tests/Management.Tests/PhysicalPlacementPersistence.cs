using Seamless.Execution;
using Seamless.Management;
using Seamless.Management.Server;
using System.Text.Json;

namespace Management.Tests;

public sealed class PhysicalPlacementPersistence{
    [Fact]
    public void MoveLoadKeepsSharedDisksOnceAndDoesNotInventMissingCounters(){
        var read=new ResourceLane("read","Disk read","Storage","Host","ReadBytesPerSecond","BytesPerSecond",PhysicalResourceId:"shared");
        var write=read with{Id="write",Metric="WriteBytesPerSecond"};
        var other=read with{Id="other",PhysicalResourceId="unrelated"};
        var reading=new ResourceHeatReading([read,write,other],
            [new("host:cpu",1,2,25,25),new("read",1,2,0,null),new("write",2,2,99,null),new("other",1,2,123,null)],[]);
        var started=DateTimeOffset.UtcNow;
        var result=StoreMoveLoadCapture.Summarize(reading,started,started.AddSeconds(1),
            new HashSet<string>{"shared","source-only"},new HashSet<string>{"shared"});
        Assert.Equal(25,result.HostCpuPercent);
        Assert.True(result.SourceDisksIdentified);
        Assert.True(result.DestinationDisksIdentified);
        Assert.Equal(2,result.Disks.Length);
        var disk=Assert.Single(result.Disks,device=>device.Device=="shared");
        Assert.True(disk.Source&&disk.Destination);
        Assert.Equal(0,disk.ReadBytesPerSecond);
        Assert.Null(disk.WriteBytesPerSecond);
        Assert.Null(Assert.Single(result.Disks,device=>device.Device=="source-only").ReadBytesPerSecond);
        var restored=ManagementJson.Read<PhysicalStoreMoveLoad>(JsonSerializer.SerializeToElement(result,ManagementJson.Options));
        Assert.Equal(result,restored);
        Assert.Equal(result.GetHashCode(),restored.GetHashCode());
    }

    [Fact]
    public async Task PhysicalTableAnalysisLeavesTheCatalogAvailableUntilPlacementIsCommitted(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"physical-catalog-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var admin=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        var reading=await store.ObservePhysicalHostAsync(_=>{
            Assert.False(Monitor.IsEntered(store.Gate));
            var catalog=service.Databases(admin);
            Assert.Contains(catalog.Items,item=>item.IsSystem);
            return ()=>{
                Assert.True(Monitor.IsEntered(store.Gate));
                return [];
            };
        },()=>service.AuthorizeQueryTrace(admin),CancellationToken.None);
        Assert.NotNull(reading.PlacementFingerprint);
    }

    [Fact]
    public Task RemoteManagerUsesHostAuthorizationAndCommitsItsObservation()=>ManagementTransport.WithServerCertificate(async certificate=>{
        var parent=Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")??Path.GetTempPath();
        var root=Path.Combine(Path.GetFullPath(parent),"remote-physical-"+Guid.NewGuid().ToString("N"));
        try{
            string? fingerprint;
            using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
            using(var service=new Seamless.Management.Server.ManagementService(store))
            await using(var server=new Seamless.Management.Server.ManagementServer(service,certificate,new(System.Net.IPAddress.Loopback,0))){
                var admin=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
                service.ChangeUser(admin,new("viewer","ViewerPassword-123",[new("SomeDb",ManagementPermission.View)]));
                server.Start();
                using var client=new ManagementClient("localhost",server.Port,certificate);
                await client.LoginAsync("viewer","ViewerPassword-123");
                Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(()=>client.ReadPhysicalHostAsync())).Code);
                Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(()=>client.SavePhysicalPlacementMeasurementsAsync(new("invalid",[])))).Code);
                Assert.Null(store.QueryPlacement.Current);
                await client.LoginAsync("admin","TestPassword-123");
                fingerprint=(await client.ReadPhysicalHostAsync()).PlacementFingerprint;
                Assert.NotNull(fingerprint);
                Assert.NotNull(store.QueryPlacement.Current);
                Assert.True(await client.SavePhysicalPlacementMeasurementsAsync(new(fingerprint,[])));
            }
            using var reopened=new ManagementStore(root);
            Assert.Equal(fingerprint,reopened.Read<PhysicalPlacementObservation>("physicalHost","current")?.Fingerprint);
            Assert.NotNull(reopened.QueryPlacement.Current);
        }finally{if(Directory.Exists(root)){Directory.Delete(root,true);}}
    });

    [Fact]
    public void CommittedObservationsAndMeasurementsSurviveReopeningAndExpireOnChange(){
        var parent=Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")??Path.GetTempPath();
        var root=Path.Combine(Path.GetFullPath(parent),"physical-placement-"+Guid.NewGuid().ToString("N"));
        var input=Path.Combine(root,"input");
        var output=Path.Combine(root,"output");
        var now=DateTimeOffset.UtcNow;
        var reading=new PhysicalHostReading(now,now,[],[],[],[],[]);
        var paths=new QueryPlacementPath[]{
            new(input,"source",["disk-a"],null,0),new(output,"target",["disk-b"],output,1L<<30)
        };
        var changed=new QueryPlacementPath[]{paths[0],paths[1] with{Disks=["disk-c"]}};
        try{
            string fingerprint;
            using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123")){
                fingerprint=store.SavePhysicalObservation(reading,paths).PlacementFingerprint!;
                var evidence=new PhysicalPlacementMeasurement("GroupBy","distinct-prefix","source","target",40960,true,32768,now,5,200,150);
                store.SavePhysicalMeasurements(new(fingerprint,[evidence]));
                var previous=store.QueryPlacement.Current;
                Assert.Equal(output,Select(store));
                Assert.Throws<IOException>(()=>store.SavePhysicalObservation(reading,changed,()=>{
                    Assert.Same(previous,store.QueryPlacement.Current);
                    throw new IOException("injected before commit");
                }));
                Assert.Same(previous,store.QueryPlacement.Current);
            }
            using(var store=new ManagementStore(root)){
                Assert.Equal(output,Select(store));
                var refreshed=store.SavePhysicalObservation(reading with{Finished=now.AddMinutes(1)},[paths[0],paths[1] with{AvailableBytes=1L<<29}]);
                Assert.Equal(fingerprint,refreshed.PlacementFingerprint);
                Assert.Equal(output,Select(store));
                var oldSnapshot=store.QueryPlacement.Current!;
                Assert.NotEqual(fingerprint,store.SavePhysicalObservation(reading,changed).PlacementFingerprint);
                Assert.Null(Select(store));
                Assert.Equal(output,oldSnapshot.Select(input,input,"GroupBy","distinct-prefix",40960,true,32768,1L<<20));
                Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>store.SavePhysicalMeasurements(new(fingerprint,[]))).Code);
            }
            using(var store=new ManagementStore(root)){
                Assert.Null(Select(store));
                store.SavePhysicalObservation(reading,paths);
                Assert.Null(Select(store));
            }
        }finally{if(Directory.Exists(root)){Directory.Delete(root,true);}}

        string? Select(ManagementStore store)=>store.QueryPlacement.Current?.Select(input,input,"GroupBy","distinct-prefix",40960,true,32768,1L<<20);
    }
}
