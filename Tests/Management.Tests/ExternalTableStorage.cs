using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Seamless.Management;
using Seamless.Management.Server;
using Service=Seamless.Management.Server.ManagementService;
using RpcServer=Seamless.Management.Server.ManagementServer;

namespace Management.Tests;

public sealed partial class ExternalTableStorage(Xunit.Abstractions.ITestOutputHelper output){
    internal static async Task<int> ComparePlacementsAcrossVolumesAsync(string work,string candidateVolume,int moveRows=0,bool requireDeviceReads=false){
        ArgumentOutOfRangeException.ThrowIfNegative(moveRows);
        work=Path.GetFullPath(work);
        var sourceVolume=Path.GetPathRoot(work)!;
        if(Path.Exists(work)||candidateVolume!=Path.GetPathRoot(candidateVolume)||string.Equals(sourceVolume,candidateVolume,StringComparison.OrdinalIgnoreCase)){
            throw new ArgumentException("未使用の作業領域と、それとは別の候補ボリュームを指定してください。");
        }
        var left=global::Seamless.Execution.PhysicalDiskIdentity.Resolve(sourceVolume,stable:true);
        var right=global::Seamless.Execution.PhysicalDiskIdentity.Resolve(candidateVolume,stable:true);
        Assert.NotNull(left);
        Assert.NotNull(right);
        Assert.Empty(left.Intersect(right,StringComparer.Ordinal));
        var previous=Environment.GetEnvironmentVariable("SEAMLESS_PLACEMENT_VOLUMES");
        var rowCount=moveRows==0?3:moveRows;
        Environment.SetEnvironmentVariable("SEAMLESS_PLACEMENT_VOLUMES",sourceVolume+";"+candidateVolume);
        try{
            await ManagementTransport.WithServerCertificate(async certificate=>{
                var root=Path.Combine(work,"management");
                PhysicalStorePlacementRequest request;
                PhysicalStorePlacementComparison compared;
                using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123")){
                    Configure(root,("Rows",Path.Combine(work,"source")));
                    using var service=new Service(store);
                    await using var server=new RpcServer(service,certificate,new(System.Net.IPAddress.Loopback,0));
                    var admin=User(service);
                    service.ChangeUser(admin,new("viewer","ViewerPassword-123",[new("Native",ManagementPermission.View)]));
                    var definition=NativeWorkflow.Database();
                    if(requireDeviceReads){
                        var schema=Assert.Single(definition.Source.Files);
                        const string valueColumn="public partial int Value{get;}";
                        Assert.Contains(valueColumn,schema.Text);
                        var text=schema.Text.Replace(valueColumn,valueColumn+"public partial string Payload{get;}",StringComparison.Ordinal);
                        definition=definition with{Source=definition.Source with{Files=[schema with{Text=text}]}};
                    }
                    NativeWorkflow.Publish(service,admin,definition);
                    var version=service.GetDefinition(admin,"db");
                    foreach(var chunk in Enumerable.Range(1,rowCount).Chunk(requireDeviceReads?16:256)){
                        var inserted=await service.CommitRowsAsync(admin,new("Native",version.Version,Guid.NewGuid(),
                            chunk.Select(id=>requireDeviceReads
                                ?new TableRowChange("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=id,Value=id*10,Payload=PlacementPayload(id)}))
                                :Insert("Rows",id,id*10)).ToArray()));
                        Assert.Equal(chunk.Length,inserted.ChangedRows);
                    }
                    server.Start();
                    using var client=new ManagementClient("localhost",server.Port,certificate);
                    await client.LoginAsync("admin","TestPassword-123");
                    var observed=await client.ReadPhysicalHostAsync();
                    Assert.True(observed.StorePlacementComparisonSupported);
                    var source=Assert.Single(observed.Stores,location=>location.DatabaseName=="Native"&&location.Role=="Table:Rows");
                    Assert.True(source.Dedicated);
                    Assert.Equal(sourceVolume,source.Volume);
                    var target=Assert.Single(observed.Volumes,item=>item.Root==candidateVolume);
                    Assert.True(target.PlacementAllowed);
                    request=new(source.DatabaseId,"Rows",version.Version,source.Path,candidateVolume,target.PlacementIdentity!,observed.PlacementFingerprint!){
                        CaptureReadDiagnostics=moveRows!=0
                    };
                    Assert.Null(await client.StorePlacementComparisonAsync(request));
                    Assert.Equal("Conflict",(await Assert.ThrowsAsync<ManagementException>(()=>client.StorePlacementComparisonAsync(
                        request with{PublishedVersion=version.Version+1,Run=true}))).Code);
                    await client.LoginAsync("viewer","ViewerPassword-123");
                    Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(()=>client.StorePlacementComparisonAsync(request))).Code);
                    await client.LoginAsync("admin","TestPassword-123");
                    compared=Assert.IsType<PhysicalStorePlacementComparison>(await client.StorePlacementComparisonAsync(request with{Run=true}));
                    Assert.Equal(rowCount,compared.Rows);
                    Assert.Equal(14,compared.Trials.Length);
                    Assert.Equal(sourceVolume,compared.SourceVolume);
                    Assert.Equal(candidateVolume,compared.CandidateVolume);
                    if(moveRows==0){
                        Assert.Null(compared.ReadDiagnostics);
                        Assert.All(compared.Trials,trial=>{
                            Assert.Null(trial.ProcessCpuMilliseconds);
                            Assert.Null(trial.ThreadAllocatedBytes);
                            Assert.Null(trial.PeakReservedMemoryBytes);
                        });
                    }
                    else{
                        var reads=Assert.IsType<PhysicalStorePlacementReadDiagnostics>(compared.ReadDiagnostics);
                        CheckReads(reads.Source);
                        CheckReads(reads.Candidate);
                        Assert.All(compared.Trials,trial=>{
                            Assert.True(Assert.IsType<long>(trial.ThreadAllocatedBytes)>0);
                            Assert.True(Assert.IsType<long>(trial.PeakReservedMemoryBytes)>0);
                            if(OperatingSystem.IsWindows()||OperatingSystem.IsLinux()){
                                var cpu=Assert.IsType<double>(trial.ProcessCpuMilliseconds);
                                Assert.True(double.IsFinite(cpu)&&cpu>=0);
                            }else{Assert.Null(trial.ProcessCpuMilliseconds);}
                        });
                        if(requireDeviceReads){
                            CheckDeviceReads(reads.Source,left);
                            CheckDeviceReads(reads.Candidate,right);
                            Console.WriteLine($"placement-read-diagnostics comparison={compared.Id:D} source-requests={reads.Source.Groups.Sum(group=>group.Requests)} source-bytes={reads.Source.Groups.Sum(group=>group.CompletedBytes)} candidate-requests={reads.Candidate.Groups.Sum(group=>group.Requests)} candidate-bytes={reads.Candidate.Groups.Sum(group=>group.CompletedBytes)}");
                        }
                        Assert.Null(await client.StorePlacementComparisonAsync(request with{CaptureReadDiagnostics=false}));
                    }
                    var generation=Path.Combine(root,version.StoragePath);
                    var layout=TableStorage.Read(generation)!;
                    Assert.Equal(source.Path,TableStorage.OpenDirectories(generation,layout.Id)!["Rows"]);
                }
                using(var store=new ManagementStore(root))
                using(var service=new Service(store))
                await using(var server=new RpcServer(service,certificate,new(System.Net.IPAddress.Loopback,0))){
                    server.Start();
                    using var client=new ManagementClient("localhost",server.Port,certificate);
                    await client.LoginAsync("admin","TestPassword-123");
                    var reopened=Assert.IsType<PhysicalStorePlacementComparison>(await client.StorePlacementComparisonAsync(request));
                    Assert.Equal(compared.Id,reopened.Id);
                    Assert.Equal(compared.Trials,reopened.Trials);
                    Assert.Equal(JsonSerializer.Serialize(compared.ReadDiagnostics,ManagementJson.Options),
                        JsonSerializer.Serialize(reopened.ReadDiagnostics,ManagementJson.Options));
                    using var beforeTimeout=new CancellationTokenSource(TimeSpan.FromMinutes(3));
                    var before=await ReadAll(client,request.PublishedVersion,requireDeviceReads,beforeTimeout.Token);
                    var expected=Enumerable.Range(1,rowCount).Select(id=>(Id:id,Value:id*10)).ToArray();
                    Assert.Equal(expected,before);
                    if(moveRows==0){
                        Console.WriteLine(JsonSerializer.Serialize(reopened,ManagementJson.Options));
                        return;
                    }
                    var moveRequest=new PhysicalStoreMoveRequest(Guid.NewGuid(),request.DatabaseId,request.Table,
                        request.SourcePath,request.CandidateVolume,request.CandidateIdentity);
                    using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3));
                    var started=Stopwatch.GetTimestamp();
                    Assert.Equal("Pending",(await client.StartStoreMoveAsync(moveRequest,timeout.Token)).State);
                    PhysicalStoreMoveStatus moved;
                    while(true){
                        moved=Assert.Single(await client.ReadStoreMovesAsync(timeout.Token),item=>item.Id==moveRequest.Id);
                        if(moved.State is "Succeeded" or "Failed"){break;}
                        await Task.Delay(25,timeout.Token);
                    }
                    var confirmedMilliseconds=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    Assert.True(moved.State=="Succeeded",moved.Error);
                    Assert.Equal(request.PublishedVersion,moved.PublishedVersion);
                    var measurement=Assert.IsType<PhysicalStoreMoveMeasurement>(moved.Measurement);
                    Assert.Equal(rowCount,measurement.InitialRows);
                    Assert.Equal(0,measurement.WalChanges);
                    while(true){
                        var reclaim=store.Read<JsonElement>("retiredStoreReclaim",moved.Id.ToString("N"));
                        if(reclaim.ValueKind==JsonValueKind.Object&&reclaim.GetProperty("completed").GetBoolean()){break;}
                        await Task.Delay(25,timeout.Token);
                    }
                    var reclaimedMilliseconds=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    Assert.False(Directory.Exists(request.SourcePath));
                    Assert.Equal(candidateVolume,Path.GetPathRoot(moved.DestinationPath));
                    using var afterTimeout=new CancellationTokenSource(TimeSpan.FromMinutes(3));
                    var after=await ReadAll(client,request.PublishedVersion,requireDeviceReads,afterTimeout.Token);
                    Assert.Equal(expected,after);
                    var resultSha256=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                        JsonSerializer.SerializeToUtf8Bytes(after.Select(row=>new{row.Id,row.Value}))));
                    Console.WriteLine(JsonSerializer.Serialize(new{Comparison=reopened,Move=moved,ConfirmedMilliseconds=confirmedMilliseconds,
                        ReclaimedMilliseconds=reclaimedMilliseconds,ResultSha256=resultSha256,Rows=after.Length},ManagementJson.Options));
                }
            });
            return 0;
        }finally{Environment.SetEnvironmentVariable("SEAMLESS_PLACEMENT_VOLUMES",previous);}

        static void CheckReads(global::Seamless.Execution.QueryStorageReadSummary reads){
            Assert.NotNull(reads.RuntimeIdentity);
            Assert.Equal(0,reads.Pending);
            Assert.All(reads.Groups,group=>{
                Assert.Equal(group.Requests,group.Completed);
                Assert.Equal(0,group.Failed);
                Assert.Equal(group.Completed*group.RequestBytes,group.CompletedBytes);
                Assert.True(double.IsFinite(group.CompletionMilliseconds)&&group.CompletionMilliseconds>=0);
            });
        }

        static void CheckDeviceReads(global::Seamless.Execution.QueryStorageReadSummary reads,IReadOnlySet<string> physicalDevices){
            Assert.NotEmpty(reads.Groups);
            Assert.All(reads.Groups,group=>{
                Assert.True(group.CompletedBytes>0);
                Assert.True(physicalDevices.SetEquals(Assert.IsType<string[]>(group.PhysicalDeviceIds)));
            });
        }

        static string PlacementPayload(int id)=>new((char)('a'+id%26),32*1024);

        static async Task<(int Id,int Value)[]> ReadAll(ManagementClient client,long version,bool verifyPayload,CancellationToken cancellation){
            var rows=new List<(int Id,int Value)>();
            TableRowCursor? cursor=null;
            do{
                // 継続ページで既読行を再照合するため、幅広い行も4 MiBの応答枠に収まる範囲でまとめて読む。
                var page=await client.ReadRowsAsync(new("Native","Rows",verifyPayload?120:256,version){Cursor=cursor},cancellation);
                Assert.Equal(version,page.Version);
                foreach(var row in page.Rows){
                    var id=row.Values.GetProperty("id").GetInt32();
                    if(verifyPayload){Assert.Equal(PlacementPayload(id),row.Values.GetProperty("payload").GetString());}
                    rows.Add((id,row.Values.GetProperty("value").GetInt32()));
                }
                cursor=page.NextCursor;
                Assert.Equal(page.HasMore,cursor is not null);
            }while(cursor is not null);
            return rows.OrderBy(row=>row.Id).ToArray();
        }
    }

    internal static async Task<int> BrowserStoreMoveAsync(string work,string volume,string node,string edge,string script,string stage){
        if(stage is not ("copying" or "published" or "reclaim-detached" or "reclaim-deleted" or "reclaim-superseded")){
            throw new ArgumentException("停止段階を確認してください。");
        }
        var published=stage!="copying";
        var superseded=stage=="reclaim-superseded";
        var reclaimInterrupted=stage is "reclaim-detached" or "reclaim-deleted" or "reclaim-superseded";
        work=Path.GetFullPath(work);
        if(!Path.IsPathFullyQualified(volume)||!volume.Equals(Path.GetPathRoot(volume),StringComparison.OrdinalIgnoreCase)||
            string.Equals(Path.GetPathRoot(work),volume,StringComparison.OrdinalIgnoreCase)||Path.Exists(work)){
            throw new ArgumentException("未使用の作業領域と、それと異なる宛先ボリュームを指定してください。");
        }
        Environment.SetEnvironmentVariable("SEAMLESS_PLACEMENT_VOLUMES",volume);
        Directory.CreateDirectory(work);
        var root=Path.Combine(work,"management");
        var launch=Path.Combine(work,"launch.txt");
        var ready=Path.Combine(work,"ready.json");
        DefinitionVersion version;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123")){
            Configure(root,("Rows",Path.Combine(work,"source")));
            using var service=new Service(store);
            var admin=User(service);
            NativeWorkflow.Publish(service,admin,NativeWorkflow.Database());
            version=service.GetDefinition(admin,"db");
            Assert.Equal(1,(await service.CommitRowsAsync(admin,new("Native",version.Version,Guid.NewGuid(),[Insert("Rows",1,10)]))).ChangedRows);
        }
        var generation=Path.Combine(root,version.StoragePath);
        var layout=TableStorage.Read(generation)!;
        var source=TableStorage.OpenDirectories(generation,layout.Id)!["Rows"];
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var hostStart=new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")??"dotnet"){
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true
        };
        foreach(var arg in new[]{typeof(CrashProbe).Assembly.Location,"--browser-store-move-host",root,work,stage}){hostStart.ArgumentList.Add(arg);}
        PhysicalStoreMoveStatus interrupted;
        using(var host=Process.Start(hostStart)!){
            var errors=host.StandardError.ReadToEndAsync();
            try{
                await UntilFileAsync(launch);
                deadline.CancelAfter(TimeSpan.FromMinutes(4));
                var browserStart=new ProcessStartInfo(node){UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true};
                foreach(var arg in new[]{script,launch,work,edge,volume,published?"published":"copying"}){browserStart.ArgumentList.Add(arg);}
                using var browser=Process.Start(browserStart)!;
                var browserErrors=browser.StandardError.ReadToEndAsync();
                try{await browser.WaitForExitAsync(deadline.Token);}
                finally{StopOwned(browser);}
                Assert.True(browser.ExitCode==0,await browserErrors);
                deadline.CancelAfter(TimeSpan.FromMinutes(4));
                await UntilFileAsync(ready);
                var checkpoint=JsonSerializer.Deserialize<JsonElement>(StartupFile.Read(ready)!,ManagementJson.Options);
                Assert.Equal(host.Id,checkpoint.GetProperty("pid").GetInt32());
                ProcessStartTime.AssertSame(host.StartTime.ToUniversalTime(),checkpoint.GetProperty("created").GetDateTime());
                if(checkpoint.TryGetProperty("error",out var error)){Assert.Fail(error.GetString()!);}
                interrupted=checkpoint.GetProperty("status").Deserialize<PhysicalStoreMoveStatus>(ManagementJson.Options)!;
                if(reclaimInterrupted){Assert.Equal(stage,checkpoint.GetProperty("phase").GetString());}
            }finally{StopOwned(host);File.Delete(launch);}

            async Task UntilFileAsync(string path){
                while(!File.Exists(path)){
                    if(host.HasExited){Assert.Fail("試験サーバーが通知前に終了しました。"+await errors);}
                    await Task.Delay(50,deadline.Token);
                }
            }
        }
        Assert.Equal(published?"Succeeded":"Copying",interrupted.State);
        Assert.Equal(source,interrupted.SourcePath);
        Assert.Equal(volume,Path.GetPathRoot(interrupted.DestinationPath));
        var beforeRestart=TableStorage.OpenDirectories(generation,layout.Id)!["Rows"];
        Assert.Equal(published?interrupted.DestinationPath:source,beforeRestart);
        var destination=Assert.IsType<string>(interrupted.DestinationPath);
        var transferManifest=Path.Combine(Path.GetDirectoryName(destination)!,"transfer-work","store.json");
        string? preservedManifestHash=null;
        if(published){
            preservedManifestHash=ManifestHash();
            Environment.SetEnvironmentVariable("SEAMLESS_PLACEMENT_VOLUMES",null);
        }
        using var reopened=new ManagementStore(root);
        var receipt=reopened.Read<JsonElement>("storeMoveRequest",interrupted.Id.ToString("N"));
        var receiptBeforeRestart=receipt.GetProperty("status").GetProperty("state").GetString();
        Assert.Equal(reclaimInterrupted?"Succeeded":"Pending",receiptBeforeRestart);
        var sourceAllocation=Path.GetDirectoryName(source)!;
        var retired=sourceAllocation+".retired-"+interrupted.Id.ToString("N");
        if(reclaimInterrupted){
            var reclaim=reopened.Read<JsonElement>("retiredStoreReclaim",interrupted.Id.ToString("N"));
            Assert.False(reclaim.GetProperty("completed").GetBoolean());
            Assert.Equal(superseded,Directory.Exists(sourceAllocation));
            Assert.Equal(stage=="reclaim-detached",Directory.Exists(retired));
            if(stage=="reclaim-detached"){
                Assert.True(File.Exists(Path.Combine(retired,"owner.txt")));
                Assert.True(Directory.Exists(Path.Combine(retired,"data")));
            }
        }
        using var recovered=new Service(reopened);
        using var recoveryDeadline=new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var recoveryToken=recoveryDeadline.Token;
        var user=User(recovered);
        var current=recovered.GetDefinition(user,"db");
        Assert.Equal(version.Version+(superseded?1:0),current.Version);
        PhysicalStoreMoveStatus completed;
        if(superseded){
            completed=receipt.GetProperty("status").Deserialize<PhysicalStoreMoveStatus>(ManagementJson.Options)!;
        }else{
            while(true){
                recoveryToken.ThrowIfCancellationRequested();
                completed=Assert.Single(recovered.ReadStoreMoves(user,recoveryToken),move=>move.Id==interrupted.Id);
                if(completed.State is "Succeeded" or "Failed"){break;}
                await Task.Delay(100,recoveryToken);
            }
        }
        Assert.True(completed.State=="Succeeded",completed.Error);
        Assert.Equal(interrupted.DestinationPath,completed.DestinationPath);
        if(stage=="published"){
            Assert.NotNull(interrupted.Measurement);
            Assert.Null(completed.Measurement);
        }else{
            var measurement=Assert.IsType<PhysicalStoreMoveMeasurement>(completed.Measurement);
            Assert.True(measurement.InitialRows>0);
            Assert.True(measurement.InitialPayloadBytes>0);
            Assert.InRange(measurement.LongestWritePauseMilliseconds,0d,measurement.WritePauseMilliseconds);
            if(reclaimInterrupted){Assert.Equal(interrupted.Measurement,measurement);}
        }
        Assert.Equal(completed.DestinationPath,TableStorage.OpenDirectories(generation,layout.Id)!["Rows"]);
        string? afterManifestHash=null;
        if(published){
            afterManifestHash=ManifestHash();
            Assert.Equal(preservedManifestHash,afterManifestHash);
        }
        while(true){
            recoveryToken.ThrowIfCancellationRequested();
            var reclaim=reopened.Read<JsonElement>("retiredStoreReclaim",interrupted.Id.ToString("N"));
            if(reclaim.ValueKind==JsonValueKind.Object&&reclaim.GetProperty("completed").GetBoolean()){break;}
            await Task.Delay(100,recoveryToken);
        }
        Assert.False(Directory.Exists(sourceAllocation));
        Assert.False(Directory.Exists(retired));
        var rows=await recovered.ReadRowsAsync(user,new("Native","Rows"),recoveryToken);
        var values=rows.Rows.Select(row=>row.Values.GetProperty("value").GetInt32()).Order().ToArray();
        Assert.Equal(published?new[]{10,11,12}:new[]{10,11},values);
        var currentGeneration=Path.Combine(root,current.StoragePath);
        var currentStores=TableStorage.OpenDirectories(currentGeneration,TableStorage.Read(currentGeneration)!.Id)!;
        Assert.True(Directory.Exists(currentStores["Rows"]));
        if(superseded){
            Assert.Equal(volume,Path.GetPathRoot(currentStores["Rows"]));
            Assert.NotEqual(completed.DestinationPath,currentStores["Rows"]);
        }
        await File.WriteAllTextAsync(Path.Combine(work,"recovered.json"),JsonSerializer.Serialize(new{
            stage,interrupted,receiptBeforeRestart,beforeRestart,completed,values,preservedManifestHash,afterManifestHash,
            activeVersion=current.Version,activeStore=currentStores["Rows"],sourceReclaimed=true
        },ManagementJson.Options));
        return 0;

        string ManifestHash()=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(transferManifest)));
    }

    internal static async Task<int> HoldBrowserStoreMoveAsync(string root,string work,string stage){
        using var store=new ManagementStore(root);
        using var service=new Service(store);
        var admin=User(service);
        service.StoreMoveCheckpoint=status=>{
            if(status.State=="Copying"){
                Commit(2,11);
                if(stage=="copying"){Hold(status,stage);return;}
                var release=Path.Combine(work,"release-copy");
                var started=Stopwatch.StartNew();
                while(!File.Exists(release)){
                    if(started.Elapsed>TimeSpan.FromMinutes(2)){throw new TimeoutException("ブラウザーがコピーの続行を通知しませんでした。");}
                    Thread.Sleep(50);
                }
            }else if(stage!="copying"&&status.State=="Succeeded"){
                Commit(3,12);
                if(stage=="published"){Hold(status,stage);}
            }
        };
        service.StoreReclaimCheckpoint=(id,phase)=>{
            if(phase==StoreReclaimPhase.Starting&&stage=="reclaim-superseded"){
                try{
                    var current=service.GetDefinition(admin,"db");
                    var revision=service.FindDraft(admin,"db")?.Revision??current.AppliedDraftRevision??0;
                    NativeWorkflow.Publish(service,admin,WithSchema(NativeWorkflow.Database()),revision,current.Version);
                }catch(Exception error){
                    using var process=Process.GetCurrentProcess();
                    SourceWorkspace.Atomic(Path.Combine(work,"ready.json"),JsonSerializer.Serialize(new{
                        Pid=process.Id,Created=process.StartTime.ToUniversalTime(),Error=error.ToString()
                    },ManagementJson.Options));
                    throw;
                }
            }
            if((phase==StoreReclaimPhase.Starting&&stage=="reclaim-superseded")||
                (phase==StoreReclaimPhase.Detached&&stage=="reclaim-detached")||(phase==StoreReclaimPhase.Deleted&&stage=="reclaim-deleted")){
                var receipt=store.Read<JsonElement>("storeMoveRequest",id.ToString("N"));
                Hold(receipt.GetProperty("status").Deserialize<PhysicalStoreMoveStatus>(ManagementJson.Options)!,stage);
            }
        };
        await using var operations=new ConcurrentManagementOperations(service);
        var settings=new ManagementServerSettings();
        service.AttachServerSettings(new(settings,settings,[],"",null,0));
        await Task.Delay(Timeout.Infinite);
        return 0;

        void Commit(int id,int value){
            var version=service.GetDefinition(admin,"db").Version;
            var updated=service.CommitRowsAsync(admin,new("Native",version,Guid.NewGuid(),[Insert("Rows",id,value)])).GetAwaiter().GetResult();
            if(updated.ChangedRows!=1){throw new InvalidDataException("移動試験の書き込みを確定できませんでした。");}
        }

        void Hold(PhysicalStoreMoveStatus status,string phase){
            using var process=Process.GetCurrentProcess();
            SourceWorkspace.Atomic(Path.Combine(work,"ready.json"),JsonSerializer.Serialize(new{
                Pid=process.Id,Created=process.StartTime.ToUniversalTime(),status,phase
            },ManagementJson.Options));
            Thread.Sleep(Timeout.Infinite);
        }
    }

    private static void StopOwned(Process process){
        if(!process.HasExited){process.Kill(entireProcessTree:true);}
        if(!process.WaitForExit(15_000)){throw new TimeoutException("試験プロセスの終了を確認できませんでした。");}
    }

    [Theory]
    [InlineData("Allocated",false)]
    [InlineData("Copying",false)]
    [InlineData("CatchingUp",false)]
    [InlineData("ReadyForCutover",false)]
    [InlineData("Installed",true)]
    public async Task OnlineStoreMoveRecoversCommittedRowsAfterProcessExit(string stage,bool installed){
        var root=Path.Combine(Path.GetTempPath(),"store-move-crash-"+Guid.NewGuid().ToString("N"));
        var management=Path.Combine(root,"management");
        var destination=Path.Combine(root,"destination");
        var marker=Path.Combine(root,"ready");
        var id=Guid.NewGuid();
        try{
            DefinitionVersion version;
            using(var store=ManagementStore.Initialize(management,"admin","TestPassword-123")){
                Configure(management,("Rows",Path.Combine(root,"original")));
                using var service=new Service(store);
                var user=User(service);
                NativeWorkflow.Publish(service,user,WithSchema(NativeWorkflow.Database()));
                version=service.GetDefinition(user,"db");
                var rows=await service.CommitRowsAsync(user,new("Native",version.Version,Guid.NewGuid(),[Insert("Rows",1,10),Insert("Sales.Orders",1,20)]));
                Assert.Equal(2,rows.ChangedRows);
            }
            var generation=Path.Combine(management,version.StoragePath);
            var layout=TableStorage.Read(generation)!;
            var original=TableStorage.OpenDirectories(generation,layout.Id)!["Rows"];
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var start=new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")??"dotnet"){
                UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true
            };
            foreach(var arg in new[]{typeof(CrashProbe).Assembly.Location,"--online-store-move-crash",root,id.ToString("D"),stage,marker}){
                start.ArgumentList.Add(arg);
            }
            using(var process=Process.Start(start)!){
                var stderr=process.StandardError.ReadToEndAsync();
                try{
                    while(!File.Exists(marker)){
                        if(process.HasExited){Assert.Fail("移動が停止位置に届く前に子プロセスが終了しました。"+await stderr);}
                        await Task.Delay(50,deadline.Token);
                    }
                    var ready=JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(marker));
                    Assert.Equal(process.Id,ready.GetProperty("Pid").GetInt32());
                    ProcessStartTime.AssertSame(process.StartTime.ToUniversalTime(),ready.GetProperty("Created").GetDateTime());
                }finally{
                    if(!process.HasExited){process.Kill(entireProcessTree:true);}
                    Assert.True(process.WaitForExit(15_000),"移動プロセスの終了を確認できませんでした。");
                }
            }

            var abandoned=Path.Combine(destination,"seamless-"+id.ToString("N"),"data");
            Assert.True(Directory.Exists(abandoned));
            Assert.Equal(installed,TableStorage.IsMovePublished(generation,layout,"Rows",destination,id));
            Assert.Equal(installed?abandoned:original,TableStorage.OpenDirectories(generation,layout.Id)!["Rows"]);
            using var reopened=new ManagementStore(management);
            reopened.LoadDatabasePlacement();
            using var runtime=new NativeRuntime(reopened,startAuditWorker:false);
            await AssertCommittedAsync();
            var replayed=false;
            Assert.Equal(abandoned,await runtime.RunStoreMoveAsync(version,"Rows",original,destination,id,true,()=>{},(_,_)=>Task.CompletedTask,
                (_,phase)=>replayed|=phase==global::Seamless.Database.StoreTransferPhase.Copying,deadline.Token));
            Assert.Equal(!installed,replayed);
            Assert.True(TableStorage.IsMovePublished(generation,layout,"Rows",destination,id));
            await AssertCommittedAsync();

            async Task AssertCommittedAsync(){
                var rows=await runtime.ReadRowsAsync(new("Native","Rows"),"db",deadline.Token);
                var orders=await runtime.ReadRowsAsync(new("Native","Sales.Orders"),"db",deadline.Token);
                Assert.Equal(new[]{10,11},rows.Rows.Select(row=>row.Values.GetProperty("value").GetInt32()).Order().ToArray());
                Assert.Equal(new[]{20,21},orders.Rows.Select(row=>row.Values.GetProperty("value").GetInt32()).Order().ToArray());
            }
        }finally{if(Directory.Exists(root)){Directory.Delete(root,true);}}
    }

    internal static async Task<int> StopDuringOnlineMoveAsync(string root,Guid id,string stage,string marker){
        var management=Path.Combine(root,"management");
        var destination=Path.Combine(root,"destination");
        using var store=new ManagementStore(management);
        UserAccount actor;
        DefinitionVersion version;
        using(var service=new Service(store)){actor=User(service);version=service.GetDefinition(actor,"db");}
        var generation=Path.Combine(management,version.StoragePath);
        var layout=TableStorage.Read(generation)!;
        var source=TableStorage.OpenDirectories(generation,layout.Id)!["Rows"];
        using var runtime=new NativeRuntime(store,startAuditWorker:false);
        var written=false;
        await runtime.RunStoreMoveAsync(version,"Rows",source,destination,id,false,()=>{},(_,_)=>Task.CompletedTask,(_,phase)=>{
            var writtenAt=stage;
            if(stage is "ReadyForCutover" or "Installed"){writtenAt="CatchingUp";}
            if(!written&&phase.ToString()==writtenAt){
                written=true;
                var commit=runtime.CommitRowsAsync(new("Native",version.Version,Guid.NewGuid(),[Insert("Rows",2,11),Insert("Sales.Orders",2,21)]),"db",actor,default).GetAwaiter().GetResult();
                if(commit.ChangedRows!=2){throw new InvalidDataException("移動中の取引を確定できませんでした。");}
            }
            if(written&&phase.ToString()==stage){Stop();}
        },default);
        if(stage=="Installed"&&written){Stop();}
        return 2;

        void Stop(){
            using var current=Process.GetCurrentProcess();
            File.WriteAllText(marker+".tmp",JsonSerializer.Serialize(new{Pid=current.Id,Created=current.StartTime.ToUniversalTime()}));
            File.Move(marker+".tmp",marker);
            Thread.Sleep(Timeout.Infinite);
        }
    }

    [Fact]
    public async Task ManagementRuntimeInstallsAStoreMoveAndRecognizesAnAlreadyPublishedRequest(){
        var root=Path.Combine(Path.GetTempPath(),"managed-store-move-"+Guid.NewGuid().ToString("N"));
        var management=Path.Combine(root,"management");
        var original=Path.Combine(root,"original");
        var destination=Path.Combine(root,"destination");
        try{
            using var store=ManagementStore.Initialize(management,"admin","TestPassword-123");
            Configure(management,("Rows",original));
            DefinitionVersion version;
            using(var service=new Service(store)){
                var user=User(service);
                NativeWorkflow.Publish(service,user,NativeWorkflow.Database());
                version=service.GetDefinition(user,"db");
                var publishedGeneration=Path.Combine(management,version.StoragePath);
                var publishedLayout=TableStorage.Read(publishedGeneration)!;
                var publishedSource=TableStorage.OpenDirectories(publishedGeneration,publishedLayout.Id)!["Rows"];
                var request=new PhysicalStoreMoveRequest(Guid.NewGuid(),"db","Rows",original,"forbidden-volume","forbidden-identity");
                Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.StartStoreMove(user,request)).Code);
                Assert.Equal("Permission",Assert.Throws<ManagementException>(()=>service.StartStoreMove(user,request with{SourcePath=publishedSource})).Code);
                Assert.Empty(service.ReadStoreMoves(user));
                var inserted=await service.CommitRowsAsync(user,new("Native",version.Version,Guid.NewGuid(),[Insert("Rows",1,10)]));
                Assert.Equal(1,inserted.ChangedRows);
            }
            var generation=Path.Combine(management,version.StoragePath);
            var layout=TableStorage.Read(generation)!;
            var source=TableStorage.OpenDirectories(generation,layout.Id)!["Rows"];
            var id=Guid.NewGuid();
            using(var runtime=new NativeRuntime(store,startAuditWorker:false)){
                var stages=new List<global::Seamless.Database.StoreTransferPhase>();
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var fromRuntime=await runtime.RunStoreMoveAsync(version,"Rows",source,destination,id,false,()=>{},(_,_)=>Task.CompletedTask,
                    (_,phase)=>stages.Add(phase),deadline.Token);
                Assert.Contains(global::Seamless.Database.StoreTransferPhase.Copying,stages);
                Assert.Contains(global::Seamless.Database.StoreTransferPhase.CatchingUp,stages);
                var recovered=await runtime.RunStoreMoveAsync(version,"Rows",source,destination,id,true,
                    ()=>throw new InvalidOperationException("Already published"),(_,_)=>throw new InvalidOperationException("Already published"),
                    (_,_)=>throw new InvalidOperationException("Already published"),deadline.Token);
                Assert.Equal(fromRuntime,recovered);
                Assert.True(TableStorage.IsMovePublished(generation,layout,"Rows",destination,id));
            }
            using var reopened=new Service(store);
            var rows=await reopened.ReadRowsAsync(User(reopened),new("Native","Rows"));
            Assert.Equal(10,Assert.Single(rows.Rows).Values.GetProperty("value").GetInt32());
        }finally{if(Directory.Exists(root)){Directory.Delete(root,true);}}
    }

    [Fact]
    public async Task OnlineStoreMoveDefersForAnActiveWriterAndInstallsItsCommittedUpdate(){
        var root=Path.Combine(Path.GetTempPath(),"online-store-move-"+Guid.NewGuid().ToString("N"));
        var original=Directory.CreateDirectory(Path.Combine(root,"original")).FullName;
        var destination=Directory.CreateDirectory(Path.Combine(root,"destination")).FullName;
        var options=global::Seamless.Database.DatabaseContainerOptions.OnStorage(Path.Combine(root,"db")) with{
            SharedStoreOptions=new(){ComponentDirectories=new Dictionary<string,string>{{"Rows",original}}},
            RecordSerialization=global::Seamless.Database.DatabaseRecordSerialization.CanonicalV1,
            IndexSize=64,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20
        };
        try{
            using var db=new CopyDatabase(options);
            using(var seed=db.BeginTransaction()){
                db.Rows.Insert(new(1,10));
                seed.Commit();
            }
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var allowCatchUp=new ManualResetEventSlim();
            using var moveContext=new Activity("Test store placement").Start();
            var timings=new System.Collections.Concurrent.ConcurrentQueue<(string Outcome,double Paused,double Waited,double? FollowUp,double? Publish)>();
            using var listener=new ActivityListener{
                ShouldListenTo=source=>source.Name=="Seamless.StoreMove",
                Sample=(ref ActivityCreationOptions<ActivityContext> _)=>ActivitySamplingResult.AllData,
                ActivityStopped=activity=>{
                    if(activity.ParentId==moveContext.Id&&activity.GetTagItem("store.move.outcome") is string outcome&&
                        activity.GetTagItem("store.move.write_pause.ms") is double paused&&activity.GetTagItem("store.move.wait_for_writer.ms") is double waited){
                        timings.Enqueue((outcome,paused,waited,activity.GetTagItem("store.move.wal_followup.ms") as double?,activity.GetTagItem("store.move.publish.ms") as double?));
                    }
                }
            };
            ActivitySource.AddActivityListener(listener);
            var copied=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var deferred=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var preparedPath=Path.Combine(root,"db","store-v2",global::Seamless.Execution.Store.PreparedPlacementFileName);
            byte[]? stagedManifest=null;
            var ready=0;
            var moving=Task.Run(()=>((global::Seamless.Database.IOnlineStoreTable)db.Rows).MoveStoreAsync(Path.Combine(root,"work"),destination,phase=>{
                if(phase==global::Seamless.Database.StoreTransferPhase.CatchingUp&&copied.TrySetResult()){
                    allowCatchUp.Wait(deadline.Token);
                }
                if(phase==global::Seamless.Database.StoreTransferPhase.ReadyForCutover){
                    var candidate=File.ReadAllBytes(preparedPath);
                    if(stagedManifest is not null){Assert.Equal(stagedManifest,candidate);}
                    stagedManifest=candidate;
                    ready++;
                }
                if(phase==global::Seamless.Database.StoreTransferPhase.WaitingForCutover){deferred.TrySetResult();}
            },deadline.Token));
            try{
                await copied.Task.WaitAsync(deadline.Token);
                using(var writer=db.BeginTransaction()){
                    db.Rows[1]=new(1,11);
                    allowCatchUp.Set();
                    await deferred.Task.WaitAsync(deadline.Token);
                    Assert.False(moving.IsCompleted);
                    writer.Commit();
                }
                var measurement=await moving.WaitAsync(deadline.Token);
                Assert.True(ready>=2);
                Assert.Equal(1L,measurement.InitialRows);
                var key=1;
                var value=new CopyRow(1,10);
                var keyBytes=global::Seamless.Execution.Codecs.CanonicalSerializer<int>.Serialize(ref key).Length;
                var valueBytes=global::Seamless.Execution.Codecs.CanonicalSerializer<CopyRow>.Serialize(ref value).Length;
                Assert.Equal((long)keyBytes+valueBytes,measurement.InitialPayloadBytes);
                Assert.Equal(1L,measurement.WalChanges);
                Assert.True(measurement.WalPayloadBytes>0);
                Assert.Equal(timings.Count,measurement.CutoverAttempts);
                Assert.Equal(timings.Sum(timing=>timing.Paused),measurement.WritePauseMilliseconds);
                Assert.Equal(timings.Max(timing=>timing.Paused),measurement.LongestWritePauseMilliseconds);
                Assert.InRange(measurement.InitialCopyMilliseconds,0d,measurement.TransferMilliseconds);
                Assert.Equal(new CopyRow(1,11),db.Rows[1]);
                var paths=global::Seamless.Execution.Store.ReadPublishedComponentDirectories(Path.Combine(root,"db","store-v2"));
                Assert.Equal(destination,paths["Rows"]);
                Assert.Contains(timings,timing=>timing.Outcome=="Deferred"&&timing.Paused==0&&timing.Waited>0&&timing.FollowUp is null&&timing.Publish is null);
                Assert.Contains(timings,timing=>timing.Outcome=="Published"&&timing.Paused>0&&timing.FollowUp is not null&&timing.Publish is not null);
                foreach(var timing in timings){
                    output.WriteLine($"{timing.Outcome}: paused={timing.Paused:F3} ms, wait={timing.Waited:F3} ms, WAL={timing.FollowUp:F3} ms, publish={timing.Publish:F3} ms");
                }
            }finally{
                if(!moving.IsCompleted){deadline.Cancel();allowCatchUp.Set();}
                try{await moving;}catch(OperationCanceledException) when(deadline.IsCancellationRequested){}
            }
        }finally{if(Directory.Exists(root)){Directory.Delete(root,true);}}
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task OnlineStoreMoveReplaysOneLateTargetCommitAndDefersForMore(int lateTargetCommits){
        var root=Path.Combine(Path.GetTempPath(),"store-move-late-wal-"+Guid.NewGuid().ToString("N"));
        var original=Directory.CreateDirectory(Path.Combine(root,"original")).FullName;
        var destination=Directory.CreateDirectory(Path.Combine(root,"destination")).FullName;
        var options=global::Seamless.Database.DatabaseContainerOptions.OnStorage(Path.Combine(root,"db")) with{
            SharedStoreOptions=new(){ComponentDirectories=new Dictionary<string,string>{{"Rows",original}}},
            RecordSerialization=global::Seamless.Database.DatabaseRecordSerialization.CanonicalV1,
            IndexSize=64,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20
        };
        try{
            var attempts=new List<(string Outcome,bool Pending,bool Buffered)>();
            int otherValue;
            using(var db=new CopyDatabase(options){DiscardOnDispose=true}){
                using(var seed=db.BeginTransaction()){
                    db.Rows.Insert(new(1,10));
                    db.Other.Insert(new(1,20));
                    seed.Commit();
                }
                using var context=new Activity("Commit after store move catch-up").Start();
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var notifications=Channel.CreateUnbounded<MoveNotification<int>>();
                void CommitLateWrites(){
                    using(var writer=db.BeginTransaction()){
                        if(attempts.Count==0){db.Rows[1]=new(1,11);}
                        db.Other[1]=new(1,21+attempts.Count);
                        writer.Commit();
                    }
                    if(attempts.Count==0&&lateTargetCommits==2){
                        using var second=db.BeginTransaction();
                        db.Rows[1]=new(1,12);
                        second.Commit();
                    }
                }
                using var listener=new ActivityListener{
                    ShouldListenTo=source=>source.Name=="Seamless.StoreMove",
                    Sample=(ref ActivityCreationOptions<ActivityContext> _)=>ActivitySamplingResult.AllData,
                    ActivityStarted=activity=>{
                        if(activity.ParentId==context.Id){NotifyMove(notifications.Writer,0,deadline.Token);}
                    },
                    ActivityStopped=activity=>{
                        if(activity.ParentId==context.Id&&activity.GetTagItem("store.move.outcome") is string outcome){
                            attempts.Add((outcome,activity.GetTagItem("store.move.wal_pending") is true,
                                activity.GetTagItem("store.move.buffered_commit_applied") is true));
                        }
                    }
                };
                ActivitySource.AddActivityListener(listener);
                await MoveWithObserver(notifications,_=>CommitLateWrites(),
                    ()=>((global::Seamless.Database.IOnlineStoreTable)db.Rows).MoveStoreAsync(Path.Combine(root,"work"),destination,_=>{},deadline.Token));
                if(lateTargetCommits==1){Assert.True(attempts[0].Buffered);}
                else{Assert.Equal(("Deferred",true,false),attempts[0]);}
                Assert.Equal("Published",attempts[^1].Outcome);
                Assert.False(attempts[^1].Pending);
                otherValue=20+attempts.Count;
                Assert.Equal(new CopyRow(1,10+lateTargetCommits),db.Rows[1]);
                Assert.Equal(new CopyRow(1,otherValue),db.Other[1]);
            }
            using var reopened=new CopyDatabase(options);
            Assert.Equal(new CopyRow(1,10+lateTargetCommits),reopened.Rows[1]);
            Assert.Equal(new CopyRow(1,otherValue),reopened.Other[1]);
        }finally{if(Directory.Exists(root)){Directory.Delete(root,true);}}
    }

    [Fact]
    public void PreparedPlacementCanDeferAtPublicationAndReuseTheSameManifest(){
        var root=Path.Combine(Path.GetTempPath(),"placement-deadline-"+Guid.NewGuid().ToString("N"));
        var durable=Path.Combine(root,"db");
        var original=Directory.CreateDirectory(Path.Combine(root,"original")).FullName;
        var destination=Directory.CreateDirectory(Path.Combine(root,"destination")).FullName;
        try{
            using var store=global::Seamless.Execution.Store.Open(durable,options:new(){
                ComponentDirectories=new Dictionary<string,string>{{"Rows",original}}
            });
            store.Register(new PlacementState("Rows"));
            store.Register(new PlacementState("Metadata"));
            var current=store.Save();
            using var prepared=Assert.IsType<global::Seamless.Execution.Store.PreparedPlacement>(
                store.PrepareComponentPlacement(current,"Rows",destination,"destination-state","Metadata","destination-metadata"));
            var temporary=Path.Combine(durable,global::Seamless.Execution.Store.PreparedPlacementFileName);
            Assert.False(prepared.TryPublish(null,out _,()=>false));
            Assert.Equal(current,store.CurrentCheckpoint);
            Assert.Empty(global::Seamless.Execution.Store.ReadPublishedComponentDirectories(durable));
            Assert.True(File.Exists(temporary));
            Assert.True(prepared.TryPublish(null,out _,()=>true));
            Assert.Equal(destination,global::Seamless.Execution.Store.ReadPublishedComponentDirectories(durable)["Rows"]);
        }finally{if(Directory.Exists(root)){Directory.Delete(root,true);}}
    }

    private sealed class PlacementState(string name):global::Seamless.Execution.IStoreComponent{
        public string Name=>name;
        public string Save()=>"original-state";
        public void Flush(){}
        public void Load(string state){}
        public void Dispose(){}
    }

    [Fact]
    public async Task OnlineStoreMoveRestagesAfterTheDatabaseCheckpointChanges(){
        var root=Path.Combine(Path.GetTempPath(),"store-move-checkpoint-race-"+Guid.NewGuid().ToString("N"));
        var original=Directory.CreateDirectory(Path.Combine(root,"original")).FullName;
        var destination=Directory.CreateDirectory(Path.Combine(root,"destination")).FullName;
        var options=global::Seamless.Database.DatabaseContainerOptions.OnStorage(Path.Combine(root,"db")) with{
            SharedStoreOptions=new(){ComponentDirectories=new Dictionary<string,string>{{"Rows",original}}},
            RecordSerialization=global::Seamless.Database.DatabaseRecordSerialization.CanonicalV1,
            IndexSize=64,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20
        };
        var store=Path.Combine(root,"db","store-v2");
        try{
            var prepared=0;
            var deferred=false;
            using(var db=new CopyDatabase(options)){
                using(var seed=db.BeginTransaction()){
                    db.Rows.Insert(new(1,10));
                    db.Other.Insert(new(1,20));
                    seed.Commit();
                }
                await db.CheckpointTransactionsAsync();
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var notifications=Channel.CreateUnbounded<MoveNotification<global::Seamless.Database.StoreTransferPhase>>();
                void ObservePhase(global::Seamless.Database.StoreTransferPhase phase){
                    if(phase==global::Seamless.Database.StoreTransferPhase.WaitingForCutover){
                        deferred=true;
                        Assert.Empty(global::Seamless.Execution.Store.ReadPublishedComponentDirectories(store));
                    }
                    if(phase!=global::Seamless.Database.StoreTransferPhase.ReadyForCutover||++prepared!=1){return;}
                    Assert.True(File.Exists(Path.Combine(store,global::Seamless.Execution.Store.PreparedPlacementFileName)));
                    using(var update=db.BeginTransaction()){
                        db.Rows[1]=new(1,11);
                        db.Other[1]=new(1,21);
                        update.Commit();
                    }
                    db.CheckpointTransactionsAsync().AsTask().GetAwaiter().GetResult();
                }
                await MoveWithObserver(notifications,ObservePhase,()=>((global::Seamless.Database.IOnlineStoreTable)db.Rows).MoveStoreAsync(
                    Path.Combine(root,"work"),destination,phase=>NotifyMove(notifications.Writer,phase,deadline.Token),deadline.Token));
                Assert.True(deferred);
                Assert.True(prepared>=2);
                Assert.Equal(destination,global::Seamless.Execution.Store.ReadPublishedComponentDirectories(store)["Rows"]);
                db.DiscardOnDispose=true;
            }
            using var reopened=new CopyDatabase(options);
            Assert.Equal(new CopyRow(1,11),reopened.Rows[1]);
            Assert.Equal(new CopyRow(1,21),reopened.Other[1]);
        }finally{if(Directory.Exists(root)){Directory.Delete(root,true);}}
    }

    // 外部の進捗通知には段階と完了信号だけを渡す。DB操作は試験側の独立した処理フローで行う。
    private sealed record MoveNotification<T>(T Value,TaskCompletionSource Completion);

    private static void NotifyMove<T>(ChannelWriter<MoveNotification<T>> notifications,T value,CancellationToken cancellationToken){
        var completion=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if(!notifications.TryWrite(new(value,completion))){throw new InvalidOperationException("The move observer has stopped.");}
        completion.Task.WaitAsync(cancellationToken).GetAwaiter().GetResult();
    }

    private static async Task MoveWithObserver<T>(Channel<MoveNotification<T>> notifications,Action<T> observe,Func<Task> move){
        var worker=ObserveAsync();
        try{await move();}
        finally{notifications.Writer.TryComplete();await worker;}

        async Task ObserveAsync(){
            await foreach(var item in notifications.Reader.ReadAllAsync().ConfigureAwait(false)){
                try{observe(item.Value);item.Completion.SetResult();}
                catch(Exception error){item.Completion.SetException(error);}
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LiveStoreSwitchKeepsAnOpenReaderOnTheOriginalAndWritesToTheReplacement(bool planned){
        var root=Path.Combine(Path.GetTempPath(),"live-dedicated-transfer-"+Guid.NewGuid().ToString("N"));
        var generation=Directory.CreateDirectory(Path.Combine(root,"generation")).FullName;
        var initialRoot=Path.Combine(root,"original");
        var id=TableStorage.Allocate(generation,new Dictionary<string,string>{{"Rows",initialRoot}});
        var layout=TableStorage.Read(generation)!;
        var original=TableStorage.OpenDirectories(generation,id)!["Rows"];
        var targetRoot=Path.Combine(root,"moved");
        var allocation=Guid.NewGuid();
        var destination=TableStorage.AllocateMove(layout,"Rows",targetRoot,allocation);
        var options=global::Seamless.Database.DatabaseContainerOptions.OnStorage(Path.Combine(generation,"data")) with{
            SharedStoreOptions=new(){ComponentDirectories=new Dictionary<string,string>{{"Rows",original}}},
            RecordSerialization=global::Seamless.Database.DatabaseRecordSerialization.CanonicalV1,
            IndexSize=64,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20
        };
        try{
            Assert.False(TableStorage.IsMovePublished(generation,layout,"Rows",targetRoot,allocation));
            var abandonedId=Guid.NewGuid();
            var abandoned=TableStorage.AllocateMove(layout,"Rows",targetRoot,abandonedId);
            Assert.Throws<ManagementException>(()=>TableStorage.AllocateMove(layout,"Rows",targetRoot,abandonedId));
            Assert.Throws<ManagementException>(()=>TableStorage.DiscardUnpublishedMove(generation,layout with{Id=Guid.NewGuid()},"Rows",targetRoot,abandonedId));
            Assert.True(Directory.Exists(abandoned));
            TableStorage.DiscardUnpublishedMove(generation,layout,"Rows",targetRoot,abandonedId);
            Assert.False(Directory.Exists(abandoned));
            using(var db=new CopyDatabase(options)){
                using(var transaction=db.BeginTransaction()){
                    db.Rows.Insert(new(1,10));
                    transaction.Commit();
                }
                var assembly=db.GetType().Assembly;
                var budget=db.ExecutionResources.Budget;
                long previousRevision;
                using(db.BeginReadSession()){previousRevision=db.ReadStoreRevision;}
                var profile=new global::Seamless.Execution.取り込み結合費用校正(
                    new(1,1,0,0,previousRevision,Environment.ProcessorCount,budget.MemoryLimitBytes),1,2,"old",DateTimeOffset.UtcNow);
                budget.結合校正を公開する(assembly,"affected",profile with{StorageScope=ImmutableHashSet.Create("Rows")});
                budget.結合校正を公開する(assembly,"unrelated",profile with{ComparisonId="keep",StorageScope=ImmutableHashSet.Create("OtherRows")});
                budget.結合校正を公開する(assembly,"unknown",profile);
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var stage=global::Seamless.Execution.Store.Open(Path.Combine(root,"staging"),
                    options:new(){ComponentDirectories=new Dictionary<string,string>{{"Rows",destination}}});
                var installed=false;
                try{
                    using var transfer=db.PrepareStoreTransfer(db.Rows,stage,deadline.Token);
                    transfer.CopyInitialRows(deadline.Token);
                    transfer.SaveDestination();
                    var reading=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var verifyOld=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var newReaderEntered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var releaseNewReader=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    Task? newReader=null;
                    var originalRows=db.Rows.StorageIdentity;
                    var reader=Task.Run(async()=>{
                        if(planned){
                            await using var read=await db.BeginRowsReader(deadline.Token);
                            await Observe(()=>db.GetTransactionCollection<int,CopyRow>(read,db.Rows)[1]);
                            Assert.Equal(previousRevision,read.取り込み結合校正を取得する("affected",assembly)?.Input.StoreRevision);
                            Assert.Equal(previousRevision,read.取り込み結合校正を取得する("unrelated",assembly)?.Input.StoreRevision);
                            Assert.Equal(previousRevision,read.取り込み結合校正を取得する("unknown",assembly)?.Input.StoreRevision);
                        }else{
                            using var read=db.BeginReadSession(deadline.Token);
                            await Observe(()=>db.Rows[1]);
                        }

                        async Task Observe(Func<CopyRow> read){
                            DatabaseAssertions.Same(originalRows,db.Rows.StorageIdentity);
                            reading.SetResult();
                            await verifyOld.Task.WaitAsync(deadline.Token);
                            DatabaseAssertions.Same(originalRows,db.Rows.StorageIdentity);
                            Assert.Equal(new CopyRow(1,10),read());
                        }
                    });
                    try{
                        await reading.Task.WaitAsync(deadline.Token);
                        while(!(installed=await transfer.TryInstallAsync(deadline.Token))){}
                        Assert.False(db.Rows.WaitForRetiredStores().IsCompleted);
                        var current=Assert.IsType<global::Seamless.Execution.ResourceBudget.結合校正のスナップショット>(budget.公開済み結合校正);
                        var retained=Assert.Single(current.箇所別の校正値);
                        Assert.Equal("unrelated",retained.Key);
                        Assert.Equal("keep",retained.Value.ComparisonId);
                        Assert.Equal(previousRevision+1,retained.Value.Input.StoreRevision);
                        if(planned){
                            newReader=Task.Run(async()=>{
                                await using var read=await db.BeginRowsReader(deadline.Token);
                                DatabaseAssertions.NotSame(originalRows,db.Rows.StorageIdentity);
                                Assert.Null(read.取り込み結合校正を取得する("affected",assembly));
                                Assert.Null(read.取り込み結合校正を取得する("unknown",assembly));
                                Assert.Equal(retained.Value,read.取り込み結合校正を取得する("unrelated",assembly));
                                newReaderEntered.SetResult();
                                await releaseNewReader.Task.WaitAsync(deadline.Token);
                                Assert.Equal(new CopyRow(1,10),db.GetTransactionCollection<int,CopyRow>(read,db.Rows)[1]);
                            });
                            await newReaderEntered.Task.WaitAsync(deadline.Token);
                        }
                        verifyOld.SetResult();
                        await reader.WaitAsync(deadline.Token);
                        await db.Rows.WaitForRetiredStores().WaitAsync(deadline.Token);
                        if(planned){
                            Assert.Throws<ManagementException>(()=>TableStorage.DetachRetiredAllocation(generation,layout,"Rows",destination,allocation));
                            var nested=Directory.CreateDirectory(Path.Combine(original,"nested"));
                            File.WriteAllText(Path.Combine(nested.FullName,"owner.txt"),"another allocation");
                            Assert.Throws<ManagementException>(()=>TableStorage.DetachRetiredAllocation(generation,layout,"Rows",original,allocation));
                            Assert.True(Directory.Exists(original));
                            nested.Delete(true);
                            var retired=Assert.IsType<string>(TableStorage.DetachRetiredAllocation(generation,layout,"Rows",original,allocation));
                            Assert.False(Directory.Exists(original));
                            Assert.Equal(retired,TableStorage.DetachRetiredAllocation(generation,layout,"Rows",original,allocation));
                            Assert.Throws<ManagementException>(()=>TableStorage.DeleteRetiredAllocation(retired,Guid.NewGuid(),"Rows",original,allocation,default));
                            TableStorage.DeleteRetiredAllocation(retired,layout.Id,"Rows",original,allocation,deadline.Token);
                            Assert.False(Directory.Exists(retired));
                            Assert.Null(TableStorage.DetachRetiredAllocation(generation,layout,"Rows",original,allocation));
                        }else{Directory.Move(original,Path.Combine(root,"old"));}
                    }finally{
                        verifyOld.TrySetResult();
                        releaseNewReader.TrySetResult();
                        await reader;
                        if(newReader is not null){await newReader;}
                    }
                    DatabaseAssertions.NotSame(originalRows,db.Rows.StorageIdentity);
                }finally{if(!installed){stage.Dispose();}}
                using(var transaction=db.BeginTransaction()){
                    db.Rows[1]=new(1,20);
                    transaction.Commit();
                }
                await db.CheckpointTransactionsAsync();
                Assert.Equal(new CopyRow(1,20),db.Rows[1]);
            }
            Assert.True(TableStorage.IsMovePublished(generation,layout,"Rows",targetRoot,allocation));
            TableStorage.DiscardUnpublishedMove(generation,layout,"Rows",targetRoot,allocation);
            var active=TableStorage.OpenDirectories(generation,id)!;
            Assert.Equal(destination,active["Rows"]);
            Assert.Equal(Path.Combine(root,"moved"),TableStorage.RelocatedRoots(generation,layout)["Rows"]);
            Assert.Throws<ManagementException>(()=>TableStorage.EffectiveLocations(generation,layout with{Id=Guid.NewGuid()}));
            using(var reopened=new CopyDatabase(options with{SharedStoreOptions=new(){ComponentDirectories=active}})){
                Assert.Equal(new CopyRow(1,20),reopened.Rows[1]);
            }
            var backup=Path.Combine(root,"backup");
            var preparedPlacement=Path.Combine("data","store-v2",global::Seamless.Execution.Store.PreparedPlacementFileName);
            File.Copy(Path.Combine(generation,"data","store-v2","store.json"),Path.Combine(generation,preparedPlacement));
            NativeRuntime.CopyGenerationDirectory(generation,backup,default);
            Assert.False(File.Exists(Path.Combine(backup,preparedPlacement)));
            Assert.True(TableStorage.Read(backup)!.Bundled);
            var portable=TableStorage.OpenDirectories(backup,id)!;
            Assert.StartsWith(backup+Path.DirectorySeparatorChar,portable["Rows"]);
            Directory.Move(destination,Path.Combine(root,"detached"));
            using var restored=new CopyDatabase(options with{
                StorageDirectory=Path.Combine(backup,"data"),
                SharedStoreOptions=new(){ComponentDirectories=portable}
            });
            Assert.Equal(new CopyRow(1,20),restored.Rows[1]);
        }finally{if(Directory.Exists(root)){Directory.Delete(root,true);}}
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StagedStoreReopensWithTheIndexedCopyAndCommittedChanges(bool publish){
        var root=Path.Combine(Path.GetTempPath(),"dedicated-transfer-"+Guid.NewGuid().ToString("N"));
        var original=Directory.CreateDirectory(Path.Combine(root,"original")).FullName;
        var destination=Path.Combine(root,"staging");
        const string tableName="Rows";
        var options=global::Seamless.Database.DatabaseContainerOptions.OnStorage(Path.Combine(root,"db")) with{
            SharedStoreOptions=new(){ComponentDirectories=new Dictionary<string,string>{{tableName,original}}},
            RecordSerialization=global::Seamless.Database.DatabaseRecordSerialization.CanonicalV1,
            IndexSize=64,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20
        };
        try{
            using(var db=new CopyDatabase(options){DiscardOnDispose=true}){
                using(var transaction=db.BeginTransaction()){
                    db.Rows.Insert(new(1,10));
                    db.Rows.Insert(new(2,20));
                    transaction.Commit();
                }
                using(var stage=global::Seamless.Execution.Store.Open(destination))
                using(var transfer=db.PrepareStoreTransfer(db.Rows,stage,default)){
                    var baseline=transfer.AppliedThrough;
                    using(var transaction=db.BeginTransaction()){
                        db.Rows[1]=new(1,11);
                        db.Rows.Delete(2);
                        db.Rows.Insert(new(3,33));
                        db.Other.Insert(new(99,99));
                        transaction.Commit();
                    }
                    transfer.CopyInitialRows(default);
                    while(transfer.ApplyNextChanges(default)){}
                    var checkpoint=transfer.SaveDestination();
                    Assert.True(checkpoint.AppliedThrough>baseline);
                    Assert.NotEmpty(checkpoint.ComponentState);
                    using(var transaction=db.BeginTransaction()){
                        db.Rows[3]=new(3,34);
                        transaction.Commit();
                    }
                    long cutover=0;
                    using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    while(!await transfer.TryFinishCatchUpAsync(lsn=>{
                        cutover=lsn;
                        DatabaseAssertions.Throws<InvalidDataException>(()=>db.PublishStorePlacement(tableName,checkpoint with{WalId=Guid.NewGuid()},lsn));
                        if(publish){db.PublishStorePlacement(tableName,checkpoint,lsn);}
                    },deadline.Token)){}
                    Assert.True(cutover>checkpoint.AppliedThrough);
                }
            }
            using(var reopened=global::Seamless.Execution.Store.Open(destination)){
                using var table=global::Seamless.Collections.Partitioned.StoreExtensions.CreateTable<int,CopyRow,KeyValuePair<int,CopyRow>,global::Seamless.Collections.Partitioned.CodecRow<int,CopyRow,global::Seamless.Database.SqlServer.Functions.SqlServerUdtBinary.StoreSerializer<int>,global::Seamless.Database.SqlServer.Functions.SqlServerUdtBinary.StoreSerializer<CopyRow>>,global::Seamless.Collections.Partitioned.SingleUser>(
                    reopened,tableName,0,global::Seamless.Collections.Partitioned.PrefetchMode.Auto,usesCodecs:true);
                var copied=new Dictionary<int,CopyRow>();
                using(var rows=table.GetSnapshotEnumerator()){
                    while(rows.MoveNext()){
                        copied.Add(rows.Current.Key,rows.Current.Value);
                    }
                }
                Assert.Equal(2,copied.Count);
                Assert.Equal(new CopyRow(1,11),copied[1]);
                Assert.False(copied.ContainsKey(2));
                Assert.Equal(new CopyRow(3,33),copied[3]);
                Assert.False(copied.ContainsKey(99));
            }
            var removed=publish?original:destination;
            Directory.Move(removed,Path.Combine(root,"unused"));
            for(var attempt=0;attempt<2;attempt++){
                using var recovered=new CopyDatabase(options);
                Assert.Equal(2,recovered.Rows.LongCount);
                Assert.Equal(new CopyRow(1,11),recovered.Rows[1]);
                Assert.False(recovered.Rows.ContainsKey(2));
                Assert.Equal(new CopyRow(3,34),recovered.Rows[3]);
                Assert.Equal(new CopyRow(99,99),recovered.Other[99]);
            }
        }finally{if(Directory.Exists(root)){Directory.Delete(root,true);}}
    }

    internal readonly record struct CopyRow(int Id,int Value);
    internal sealed class CopyDatabase(global::Seamless.Database.DatabaseContainerOptions options):global::Seamless.Database.DatabaseContainer(options){
        internal ValueTask<global::Seamless.Transactions.TransactionScope> BeginRowsReader(CancellationToken cancellationToken)=>
            this.BeginPlannedTransactionScopeAsync(["Rows"],[],cancellationToken);
        internal ValueTask<global::Seamless.Transactions.TransactionScope> BeginLoadScope(string table,bool write,CancellationToken cancellationToken)=>
            this.BeginPlannedTransactionScopeAsync([table],write?[table]:[],cancellationToken);
        public global::Seamless.Database.StoredTable<int,CopyRow> Rows=>
            (global::Seamless.Database.StoredTable<int,CopyRow>)this.Table<int,CopyRow>(static row=>row.Id);
        public global::Seamless.Database.StoredTable<int,CopyRow> Other=>
            (global::Seamless.Database.StoredTable<int,CopyRow>)this.Table<int,CopyRow>(static row=>row.Id);
        protected override void EnsureTransactionSchema(){_ = this.Rows;_ = this.Other;}
    }
    [Fact]
    public async Task NewTablePlacementSurvivesWalRecoveryAndPortableBackup(){
        var name="table-storage-"+Guid.NewGuid().ToString("N");
        var work=Path.GetFullPath(Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,name));
        var separate=Environment.GetEnvironmentVariable("SEAMLESS_TABLE_STORAGE_TEST_ROOT");
        var secondary=separate is null?work:Path.GetFullPath(Path.Combine(separate,name));
        if(separate is not null){Assert.NotEqual(Path.GetPathRoot(work),Path.GetPathRoot(secondary));}
        var root=Path.Combine(work,"management");
        var external=Path.Combine(secondary,"tables","Orders");
        var ordinary=NativeWorkflow.Database();
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new Service(store)){
            NativeWorkflow.Publish(service,User(service),ordinary);
        }

        Configure(root,("Rows",external));
        using(var store=new ManagementStore(root))
        using(var service=new Service(store)){
            var user=User(service);
            var draft=service.SaveDraft(user,new(ordinary,1,1));
            var preview=service.Preview(user,new(ordinary.Id,draft.Revision));
            Assert.False(preview.CanApply);
            Assert.Contains(preview.Diagnostics,item=>item.Code=="TableStorage"&&item.Message.Contains("Rows",StringComparison.Ordinal));
            Assert.False(Directory.Exists(external));
        }

        Configure(root,("Sales.Orders",external));
        var expanded=WithSchema(ordinary);
        string generation;
        using(var store=new ManagementStore(root))
        using(var service=new Service(store)){
            var user=User(service);
            NativeWorkflow.Publish(service,user,expanded,2,1);
            var published=service.GetDefinition(user,expanded.Id);
            generation=Path.Combine(root,published.StoragePath);
            var layout=Assert.IsType<TableStorageLayout>(TableStorage.Read(generation));
            Assert.False(layout.Bundled);
            Assert.Equal("Sales.Orders",Assert.Single(layout.Locations).Table);
            Assert.Equal(external,Assert.Single(layout.Locations).Root);
            Assert.True(Directory.Exists(Path.Combine(generation,"data","wal-v2")));
        }

        await RunCrashProbe(root);
        using(var store=new ManagementStore(root))
        using(var service=new Service(store)){
            var user=User(service);
            await AssertRows(service,user);
            await Assert.ThrowsAnyAsync<Exception>(()=>service.CommitRowsAsync(user,new("Native",2,Guid.NewGuid(),[
                Insert("Sales.Orders",2,202),Insert("Rows",1,99)])));
            await AssertRows(service,user);
        }
        Assert.True(Directory.Exists(Path.Combine(generation,"data","store-v2","data","Rows")));
        Assert.False(Directory.Exists(Path.Combine(generation,"data","store-v2","data","Sales.Orders")));
        Assert.NotEmpty(Directory.EnumerateFiles(external,"*",SearchOption.AllDirectories));

        var backup=Path.Combine(secondary,"backup");
        var restored=Path.Combine(secondary,"restored");
        var stagedPlacement=Path.Combine(generation,"data","store-v2",global::Seamless.Execution.Store.PreparedPlacementFileName);
        File.Copy(Path.Combine(generation,"data","store-v2","store.json"),stagedPlacement);
        Seamless.Management.Server.Program.CopyOffline(root,backup);
        Assert.False(File.Exists(Path.Combine(backup,Path.GetRelativePath(root,stagedPlacement))));
        Seamless.Management.Server.Program.CopyOffline(backup,restored);
        var deletion=Guid.NewGuid();
        using(var store=new ManagementStore(root))
        using(var service=new Service(store)){
            var user=User(service);
            var draft=service.SaveDraft(user,new(expanded,0,2){DatabaseChange=new("Native",Delete:true)});
            var preview=service.Preview(user,new(expanded.Id,draft.Revision));
            Assert.True(preview.CanApply);
            var outcome=service.Apply(user,new(expanded.Id,draft.Revision,preview.Token,deletion,true));
            Assert.True(outcome.State==OperationState.Succeeded,outcome.Error);
            Assert.True(TableStorage.Read(Path.Combine(outcome.BackupPath!,"database"))!.Bundled);
        }
        Directory.Move(external,Path.Combine(secondary,"original-external-storage"));
        Assert.False(Directory.Exists(generation));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(root,"generations")));
        using(var store=new ManagementStore(restored))
        using(var service=new Service(store)){
            var user=User(service);
            var published=service.GetDefinition(user,expanded.Id);
            Assert.True(TableStorage.Read(Path.Combine(restored,published.StoragePath))!.Bundled);
            await AssertRows(service,user);
            var next=expanded with{Source=expanded.Source with{Revision="3"}};
            NativeWorkflow.Publish(service,user,next,version:2);
            var republished=service.GetDefinition(user,expanded.Id);
            var layout=TableStorage.Read(Path.Combine(restored,republished.StoragePath))!;
            Assert.False(layout.Bundled);
            Assert.Equal(external,Assert.Single(layout.Locations).Root);
            await AssertRows(service,user);
        }
        Assert.Equal(3,RestoreDeletedDatabase.Run(root,deletion,CancellationToken.None).Version);
        using(var store=new ManagementStore(root))
        using(var service=new Service(store)){
            await AssertRows(service,User(service));
        }
    }

    private static Definition WithSchema(Definition original){
        var source=original.Source.Files[0];
        var text=source.Text.Replace("public Table<Keys.Row,Tables.Row> Rows","public Sales Sales=>new(this);public Table<Keys.Row,Tables.Row> Rows",StringComparison.Ordinal)
            .Replace("namespace Tables{","public sealed partial class Sales(DatabaseContainer db):DatabaseSchema(db){public Table<Keys.Row,Tables.Row> Orders=>this.Table<Keys.Row,Tables.Row>(row=>new(row.Id));}\nnamespace Tables{",StringComparison.Ordinal);
        return original with{Source=original.Source with{Revision="2",Files=[source with{Text=text}]}};
    }

    private static void Configure(string root,params (string Table,string Directory)[] tables)=>
        File.WriteAllText(Path.Combine(root,"table-storage.json"),JsonSerializer.Serialize(new{Native=tables.ToDictionary(item=>item.Table,item=>item.Directory,StringComparer.Ordinal)}));

    private static UserAccount User(Service service)=>service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
    private static TableRowChange Insert(string table,int id,int value)=>new(table,TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=id,Value=value}));

    private static async Task AssertRows(Service service,UserAccount user){
        Assert.Equal(10,Assert.Single((await service.ReadRowsAsync(user,new("Native","Rows"))).Rows).Values.GetProperty("value").GetInt32());
        Assert.Equal(20,Assert.Single((await service.ReadRowsAsync(user,new("Native","Sales.Orders"))).Rows).Values.GetProperty("value").GetInt32());
    }

    private static async Task RunCrashProbe(string root){
        var start=new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")??"dotnet"){
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true
        };
        foreach(var argument in new[]{typeof(CrashProbe).Assembly.Location,"--external-table-storage-crash",root}){start.ArgumentList.Add(argument);}
        using var process=Process.Start(start)!;
        var stdout=process.StandardOutput.ReadToEndAsync();
        var stderr=process.StandardError.ReadToEndAsync();
        using var limit=new CancellationTokenSource(TimeSpan.FromMinutes(1));
        try{await process.WaitForExitAsync(limit.Token);}
        finally{if(!process.HasExited){process.Kill(entireProcessTree:true);await process.WaitForExitAsync();}}
        Assert.True(process.ExitCode==137,await stderr);
        Assert.Contains("transaction committed",await stdout);
    }

    internal static async Task<int> CrashAfterCommit(string root){
        using var store=new ManagementStore(root);
        using var service=new Service(store);
        var result=await service.CommitRowsAsync(User(service),new("Native",2,Guid.NewGuid(),[Insert("Rows",1,10),Insert("Sales.Orders",1,20)]));
        if(result.ChangedRows!=2){return 3;}
        Console.WriteLine("transaction committed");
        Console.Out.Flush();
        Environment.Exit(137);
        return 137;
    }
}
