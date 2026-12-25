using Seamless.Database;
using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

public sealed class NativeRowEditingTests{
    [Fact]
    public async Task RehearsalStartupWritesOnlyForUnfinishedWorkEvenWithoutASchedule(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var now=DateTimeOffset.UtcNow;
        var revision=store.Revision;
        await service.ProcessScheduledRehearsalsAsync(now,true,CancellationToken.None);
        Assert.Equal(revision,store.Revision);

        var id=Guid.NewGuid();
        var running=new DatabaseBackupRehearsalStatus(id,OperationState.Running,false,now,now,null,null,null,null,false,false,[],null,null);
        store.Write(()=>store.Put("databaseRehearsal",id.ToString("N"),new StoredRehearsal("sample",running)));
        await service.ProcessScheduledRehearsalsAsync(now,true,CancellationToken.None);
        var entry=Assert.Single(store.PlacementRecords<StoredRehearsal>("databaseRehearsal"));
        Assert.Equal(OperationState.Cancelled,entry.Status.State);
        Assert.NotNull(entry.Status.CompletedAt);
        revision=store.Revision;
        await service.ProcessScheduledRehearsalsAsync(now,true,CancellationToken.None);
        Assert.Equal(revision,store.Revision);
    }

    [Fact]
    public async Task ScheduledRehearsalAppearsInManagerHistoryForTheSelectedBackup(){
        var definition=NativeWorkflow.Database();
        var real=Environment.GetEnvironmentVariable("SEAMLESS_TEST_REAL_REHEARSAL")=="1";
        var root=Root();
        Guid chosen;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new Seamless.Management.Server.ManagementService(store)){
            var owner=Admin(service);
            NativeWorkflow.Publish(service,owner,definition);
            var version=service.GetDefinition(owner,definition.Id);
            await service.CommitRowsAsync(owner,new("Native",version.Version,Guid.NewGuid(),[Insert("Rows",new{Id=1,Value=10})]));
            var old=service.CreateDatabaseBackup(owner,new(definition.Id,Guid.NewGuid()),CancellationToken.None);
            var latest=service.CreateDatabaseBackup(owner,new(definition.Id,Guid.NewGuid()),CancellationToken.None);
            Assert.Equal(OperationState.Succeeded,old.State);
            Assert.Equal(OperationState.Succeeded,latest.State);
            Assert.DoesNotContain(latest.Manifest!.Files,item=>item.Path.Contains("/.backup-pin-",StringComparison.Ordinal));
            chosen=latest.Id;
            if(!real){
                service.RunRehearsalForTest=(input,_,cancellation)=>{
                    using var key=DatabaseBackupArchive.ReadRecoveryKey(Path.Combine(input,"recovery.der"));
                    var manifest=DatabaseBackupArchive.Verify(Path.Combine(input,"backup"),key,null,cancellation);
                    Assert.Equal(chosen,manifest.Id);
                    var guest=new DatabaseBackupRehearsalResult("Passed","SL-BACKUP-VM",DateTimeOffset.UtcNow,manifest.Id,
                        manifest.SavedAt,true,true,[new("Rows",1)],null);
                    return Task.FromResult(new RehearsalVmReport("restore",guest.Machine,"Passed",0,0,0,guest,null));
                };
            }
            await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
            server.Start();
            using var client=ManagementClient.ForLocalPipe(server.PipeName!);
            var due=DateTimeOffset.UtcNow.AddSeconds(40);
            var schedule=new DatabaseBackupSchedule("UTC",TimeOnly.FromDateTime(due.UtcDateTime),[due.DayOfWeek]);
            var saved=await client.SaveDatabaseBackupScheduleAsync(new(definition.Id,0,schedule){Rehearsal=true});
            Assert.Equal(1,saved.Revision);
            Assert.Null((await client.DatabaseBackupsAsync(definition.Id)).Scheduling!.Schedule);
            if(!real){await service.ProcessScheduledRehearsalsAsync(due.AddSeconds(1),false,CancellationToken.None);}
            using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(real?20:1));
            DatabaseBackupRehearsalStatus? item;
            do{
                var overview=await client.DatabaseBackupsAsync(definition.Id,deadline.Token);
                item=overview.Rehearsals.FirstOrDefault();
                if(item is null||item.State==OperationState.Running){await Task.Delay(2000,deadline.Token);}
            }while(item is null||item.State==OperationState.Running);
            Assert.True(item.State==OperationState.Succeeded,item.Reason??item.CleanupError);
            Assert.Equal(latest.Id,item.BackupId);
            Assert.Equal(latest.Manifest!.SavedAt,item.SavedAt);
            Assert.True(item.FilesVerified);
            Assert.True(item.Opened);
            Assert.Null(item.CleanupError);
            Assert.Equal(new DatabaseBackupRehearsalTable("Rows",1),Assert.Single(item.Tables));
            var history=(await client.DatabaseBackupsAsync(definition.Id)).Rehearsals;
            if(real&&Environment.GetEnvironmentVariable("SEAMLESS_TEST_REHEARSAL_EVIDENCE") is{} evidence){
                File.WriteAllText(evidence,System.Text.Json.JsonSerializer.Serialize(new{Root=root,History=history},ManagementJson.Options));
            }
            if(!real){
                await service.ProcessScheduledRehearsalsAsync(due.AddSeconds(1),false,CancellationToken.None);
                Assert.Single((await client.DatabaseBackupsAsync(definition.Id)).Rehearsals);
                await service.ProcessScheduledRehearsalsAsync(due.AddDays(7).AddSeconds(1),true,CancellationToken.None);
                Assert.True((await client.DatabaseBackupsAsync(definition.Id)).Rehearsals[0].Skipped);
            }
        }
        using(var store=new ManagementStore(root))
        using(var service=new Seamless.Management.Server.ManagementService(store)){
            var overview=service.DatabaseBackups(Admin(service),definition.Id);
            Assert.Contains(overview.Rehearsals,item=>item.BackupId==chosen&&item.State==OperationState.Succeeded);
        }
    }

    [Fact]
    public void RehearsalReportWithDifferentIdentityOrRemainingCopyCannotPass(){
        var id=Guid.NewGuid();
        var now=DateTimeOffset.UtcNow;
        var scheduled=new DatabaseBackupRehearsalStatus(Guid.NewGuid(),OperationState.Running,false,now,now,null,id,now,null,false,false,[],null,null);
        var guest=new DatabaseBackupRehearsalResult("Passed","SL-BACKUP-VM",now,Guid.NewGuid(),now,true,true,[new("Rows",1)],null);
        var report=new RehearsalVmReport("restore",guest.Machine,"Passed",0,0,0,guest,null);
        Assert.Equal(OperationState.Failed,Seamless.Management.Server.ManagementService.ApplyRehearsalReport(scheduled,report).State);
        report=report with{Result=guest with{BackupId=id},RemainingScratchDirectories=1};
        var incomplete=Seamless.Management.Server.ManagementService.ApplyRehearsalReport(scheduled,report);
        Assert.Equal(OperationState.Failed,incomplete.State);
        Assert.NotNull(incomplete.CleanupError);
    }

    [Fact]
    public void RecoveryRehearsalRejectsAnUnselectedHostBeforeOpeningTheBackup(){
        var scratch=Root();
        var result=DatabaseBackupRehearsal.Run(Path.Combine(scratch,"missing-backup"),Path.Combine(scratch,"missing-key"),
            scratch,"other-"+Guid.NewGuid().ToString("N"),CancellationToken.None);
        Assert.Equal("Skipped",result.State);
        Assert.False(result.FilesVerified);
        Assert.False(result.Opened);
        Assert.False(Directory.Exists(scratch));
    }

    [Fact]
    public void ScheduledBackupUsesTheConfiguredLocalDayAcrossClockChanges(){
        var schedule=new DatabaseBackupSchedule("America/New_York",new(2,30),[DayOfWeek.Sunday]);
        var spring=NativeBackupOccurrences(schedule,new(2026,3,8,6,0,0,TimeSpan.Zero),new(2026,3,8,8,0,0,TimeSpan.Zero));
        Assert.True(spring.MissingLocalTime);
        Assert.Equal(new DateTimeOffset(2026,3,8,7,0,0,TimeSpan.Zero),spring.At);

        schedule=schedule with{LocalTime=new(1,30)};
        var autumn=NativeBackupOccurrences(schedule,new(2026,11,1,4,0,0,TimeSpan.Zero),new(2026,11,1,8,0,0,TimeSpan.Zero));
        Assert.False(autumn.MissingLocalTime);
        Assert.Equal(new DateTimeOffset(2026,11,1,5,30,0,TimeSpan.Zero),autumn.At);

        static DatabaseBackupOccurrence NativeBackupOccurrences(DatabaseBackupSchedule settings,DateTimeOffset start,DateTimeOffset end)=>
            Assert.Single(Seamless.Management.Server.ManagementService.BackupOccurrences(settings,start,end));
    }

    [Fact]
    public async Task SignedOnlineBackupCanBeRestoredWithoutTheSourceManagementStore(){
        var sourceRoot=Root();
        var restoredRoot=Root();
        var operationId=Guid.NewGuid();
        var definition=NativeWorkflow.Database();
        DatabaseBackupOperation operation;
        byte[] recoveryKey;
        Guid sourceServer;
        Draft savedDraft;
        var schedule=new DatabaseBackupSchedule("UTC",new(3,30),[DateTime.UtcNow.AddDays(2).DayOfWeek]);
        using(var store=ManagementStore.Initialize(sourceRoot,"admin","TestPassword-123"))
        using(var service=new Seamless.Management.Server.ManagementService(store)){
            var user=Admin(service);
            sourceServer=store.InstanceId;
            NativeWorkflow.Publish(service,user,definition);
            var version=service.GetDefinition(user,definition.Id);
            await service.CommitRowsAsync(user,new("Native",version.Version,Guid.NewGuid(),[Insert("Rows",new{Id=1,Value=10})]));
            var currentDraft=service.FindDraft(user,definition.Id);
            var draftSource=definition.Source.Files.Single();
            var draftDefinition=definition with{Source=definition.Source with{Revision="saved-before-backup",
                Files=[draftSource with{Text=draftSource.Text+"\n// preserved draft\n"}]}};
            savedDraft=service.SaveDraft(user,new(draftDefinition,currentDraft?.Revision??0,version.Version));
            await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
            server.Start();
            using var client=ManagementClient.ForLocalPipe(server.PipeName!);
            var savedSchedule=await client.SaveDatabaseBackupScheduleAsync(new(definition.Id,0,schedule));
            Assert.Equal(1,savedSchedule.Revision);
            Assert.True(savedSchedule.Next>DateTimeOffset.UtcNow);
            var request=new CreateDatabaseBackupRequest(definition.Id,operationId);
            using var resumeBackup=new ManualResetEventSlim();
            var pinned=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            service.AfterBackupPointPinned=()=>{
                pinned.TrySetResult();
                if(!resumeBackup.Wait(TimeSpan.FromMinutes(2))){throw new TimeoutException("The backup checkpoint test was not released.");}
            };
            var pending=client.CreateDatabaseBackupAsync(request);
            try{
                await pinned.Task.WaitAsync(TimeSpan.FromMinutes(2));
                var overlapping=service.CreateDatabaseBackup(user,new(definition.Id,Guid.NewGuid()),CancellationToken.None);
                Assert.Equal(operationId,overlapping.Id);
                Assert.Equal(OperationState.Running,overlapping.State);
                await service.CommitRowsAsync(user,new("Native",version.Version,Guid.NewGuid(),[Insert("Rows",new{Id=2,Value=20})]));
                var next=draftDefinition with{Source=draftDefinition.Source with{Revision="published-after-backup"}};
                NativeWorkflow.Publish(service,user,next,savedDraft.Revision,version.Version);
                Assert.Equal(version.Version+1,service.GetDefinition(user,definition.Id).Version);
            }finally{resumeBackup.Set();}
            var backup=await pending;
            Assert.Equal(OperationState.Succeeded,backup.State);
            operation=Assert.IsType<DatabaseBackupOperation>(store.Read<DatabaseBackupOperation>("databaseBackupOperation",backup.Id.ToString("N")));
            Assert.Equal(OperationState.Succeeded,operation.State);
            Assert.Equal(version.Version,operation.Manifest!.PublishedVersion);
            var repeated=await client.CreateDatabaseBackupAsync(request);
            Assert.Equal(operation.Destination,repeated.Destination);
            Assert.Equal(operation.Manifest!.SavedAt,repeated.SavedAt);
            Assert.Equal(repeated,(await client.DatabaseBackupsAsync(definition.Id)).LastCompleted);
            recoveryKey=await client.ExportDatabaseBackupRecoveryKeyAsync();
            File.WriteAllBytes(Path.Combine(sourceRoot,"test-backup-recovery.der"),recoveryKey);
        }
        using(var store=new ManagementStore(sourceRoot)){
            var interrupted=operation with{State=OperationState.Running,Manifest=null};
            var missed=DateTimeOffset.UtcNow.AddMinutes(-15);
            var scheduling=store.Read<StoredDatabaseBackupSchedule>("databaseBackupSchedule",definition.Id)!;
            store.Write(()=>{
                store.Put("databaseBackupOperation",operationId.ToString("N"),interrupted);
                store.Put("databaseBackupSchedule",definition.Id,scheduling with{
                    CheckedThrough=missed.AddMinutes(-1),
                    Schedule=new("UTC",TimeOnly.FromDateTime(missed.UtcDateTime),[missed.DayOfWeek])
                });
            });
            using var service=new Seamless.Management.Server.ManagementService(store);
            var user=Admin(service);
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var recovered=service.ReadDatabaseBackup(user,operationId);
            while(recovered.State==OperationState.Running){
                await Task.Delay(20,timeout.Token);
                recovered=service.ReadDatabaseBackup(user,operationId);
            }
            Assert.Equal(OperationState.Succeeded,recovered.State);
            Assert.Equal(operation.Destination,recovered.Destination);
            Assert.Equal(operation.Manifest!.SavedAt,recovered.Manifest!.SavedAt);
            var overview=service.DatabaseBackups(user,definition.Id);
            while(overview.Latest?.Skipped!=true){
                await Task.Delay(20,timeout.Token);
                overview=service.DatabaseBackups(user,definition.Id);
            }
            Assert.Equal(missed,overview.Latest.ScheduledAt);
            Assert.Equal(operationId,overview.LastCompleted!.Id);
        }

        var solution=Root();
        var candidate=IdeRestore.Prepare(solution,operation.Destination,Path.Combine(sourceRoot,"test-backup-recovery.der"),CancellationToken.None);
        var ready=Path.Combine(solution,".seamless","restore","ready",candidate.Id.ToString("N"));
        Assert.Contains("削除しない",File.ReadAllText(Path.Combine(ready,"README.txt")));
        var review=IdeRestore.Review(solution,candidate.Id);
        Assert.False(Directory.Exists(ready));
        Assert.Contains("削除できます",File.ReadAllText(Path.Combine(review,"README.txt")));
        using(var copy=new ManagementStore(Path.Combine(review,"store")))
        using(var service=new Seamless.Management.Server.ManagementService(copy,null,startAuditWorker:false)){
            var rows=await service.ReadRowsAsync(LocalOwnerIdentity.Capture().Account(),new("Native","Rows"));
            Assert.Equal(10,Assert.Single(rows.Rows).Values.GetProperty("value").GetInt32());
        }
        using(var store=ManagementStore.Initialize(restoredRoot,"admin","TestPassword-123"))
        using(var runtime=new NativeRuntime(store,startAuditWorker:false)){
            Assert.NotEqual(sourceServer,store.InstanceId);
            using var wrongKey=System.Security.Cryptography.ECDsa.Create();
            Assert.Throws<InvalidDataException>(()=>runtime.RestoreOnlineBackup(operation.Destination,wrongKey,"admin",CancellationToken.None));
            using var trustedKey=System.Security.Cryptography.ECDsa.Create();
            trustedKey.ImportSubjectPublicKeyInfo(recoveryKey,out _);
            var metadata=Path.Combine(operation.Destination,"registration.json");
            var original=File.ReadAllBytes(metadata);
            File.AppendAllText(metadata," ");
            try{
                Assert.Throws<InvalidDataException>(()=>runtime.RestoreOnlineBackup(operation.Destination,trustedKey,"admin",CancellationToken.None));
                Assert.Null(store.FindDatabase("Native"));
            }finally{File.WriteAllBytes(metadata,original);}
            var tableReads=new List<DatabaseBackupReadCheck>();
            var opened=false;
            var restored=runtime.RestoreOnlineBackup(operation.Destination,trustedKey,"admin",CancellationToken.None,
                tableRead:tableReads.Add,databaseOpened:()=>opened=true);
            Assert.True(opened);
            Assert.Equal(1,Assert.Single(tableReads,item=>item.Table=="Rows").SampledRows);
            Assert.Equal(schedule.TimeZoneId,store.Read<DatabaseBackupSchedule>("restoredBackupSchedule",operationId.ToString("N"))!.TimeZoneId);
            Assert.Equal(operation.Manifest!.ArtifactHash,restored.ArtifactHash);
            Assert.Equal(operation.Manifest.PublishedVersion,restored.Version);
            Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>
                runtime.RestoreOnlineBackup(operation.Destination,trustedKey,"admin",CancellationToken.None)).Code);
        }
        using(var store=new ManagementStore(restoredRoot))
        using(var service=new Seamless.Management.Server.ManagementService(store)){
            var user=Admin(service);
            var page=await service.ReadRowsAsync(user,new("Native","Rows"));
            var row=Assert.Single(page.Rows);
            Assert.Equal(1,row.Values.GetProperty("id").GetInt32());
            Assert.Equal(10,row.Values.GetProperty("value").GetInt32());
            var draft=Assert.IsType<Draft>(service.FindDraft(user,definition.Id));
            Assert.Equal(savedDraft.BaseVersion,draft.BaseVersion);
            Assert.Equal(savedDraft.Definition.Source.Hash(),draft.Definition.Source.Hash());
        }

        var switchInfo=IdeRestore.Prepare(solution,operation.Destination,Path.Combine(sourceRoot,"test-backup-recovery.der"),CancellationToken.None);
        async Task Interrupt(string phase){
            var start=new System.Diagnostics.ProcessStartInfo("dotnet"){UseShellExecute=false,CreateNoWindow=true};
            foreach(var arg in new[]{typeof(TestProcessEntryPoint).Assembly.Location,"--restore-interruption",solution,sourceRoot,switchInfo.Id.ToString(),phase}){
                start.ArgumentList.Add(arg);
            }
            using var process=System.Diagnostics.Process.Start(start)!;
            using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try{await process.WaitForExitAsync(deadline.Token);}
            finally{if(!process.HasExited){process.Kill(entireProcessTree:true);await process.WaitForExitAsync();}}
            Assert.NotEqual(0,process.ExitCode);
            Assert.True(Directory.Exists(Path.Combine(solution,".seamless","restore","switching",switchInfo.Id.ToString("N"))));
        }
        await Interrupt("staged");
        Assert.Equal(switchInfo,Assert.Single(IdeRestore.Pending(solution,sourceRoot)));
        using(var original=new ManagementStore(sourceRoot)){Assert.Equal(2,original.DatabaseDefinition("Native").Version);}
        await Interrupt("committed");
        Assert.Empty(IdeRestore.Pending(solution,sourceRoot));
        Assert.Empty(IdeRestore.Pending(solution,sourceRoot));
        var note="README-restore-"+switchInfo.Id.ToString("N")+".txt";
        var receipt=Path.Combine(solution,".seamless","restore","switched",switchInfo.Id.ToString("N"));
        var guidance=File.ReadAllText(Path.Combine(receipt,"README.txt"));
        Assert.Contains("削除できます",guidance);
        Assert.Contains("switching 内にある間は削除禁止",guidance);
        foreach(var generation in new[]{"v000002","v000003"}){
            Assert.Contains(generation,guidance);
            Assert.Contains("手動で削除しない",File.ReadAllText(Path.Combine(sourceRoot,"generations","Native",generation,note)));
        }
        using(var switchedStore=new ManagementStore(sourceRoot))
        using(var switchedService=new Seamless.Management.Server.ManagementService(switchedStore,null,startAuditWorker:false)){
            var results=await switchedService.ReadRowsAsync(Admin(switchedService),new("Native","Rows"));
            Assert.Equal(10,Assert.Single(results.Rows).Values.GetProperty("value").GetInt32());
        }
        var reusedRoot=Root();
        using(var store=ManagementStore.Initialize(reusedRoot,"admin","TestPassword-123"))
        using(var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false)){
            var user=Admin(service);
            var old=NativeWorkflow.Database() with{Id="old"};
            NativeWorkflow.Publish(service,user,old);
            await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[Insert("Rows",new{Id=2,Value=20})]));
            service.RenameDatabase(user,new("db:old","Native","Renamed",Guid.NewGuid()));
            NativeWorkflow.Publish(service,user,old with{Source=old.Source with{Revision="2"}},1,1);
        }
        using(var store=new ManagementStore(reusedRoot))
        using(var runtime=new NativeRuntime(store,startAuditWorker:false)){
            using var trustedKey=System.Security.Cryptography.ECDsa.Create();
            trustedKey.ImportSubjectPublicKeyInfo(recoveryKey,out _);
            var entry=Path.Combine(reusedRoot,"generations","Native");
            var unknown=Path.Combine(entry,"unowned.txt");
            var conflict=Assert.Throws<ManagementException>(()=>runtime.RestoreOnlineBackup(
                operation.Destination,trustedKey,"admin",CancellationToken.None,databaseOpened:()=>File.WriteAllText(unknown,"keep")));
            Assert.Equal("Conflict",conflict.Code);
            Assert.True(File.Exists(unknown),conflict.Message);
            Assert.Equal("keep",File.ReadAllText(unknown));
            Assert.Empty(Directory.EnumerateDirectories(entry,".pending-*"));
            Assert.Null(store.FindDatabase("Native"));
            File.Delete(unknown);
            var restored=runtime.RestoreOnlineBackup(operation.Destination,trustedKey,"admin",CancellationToken.None);
            Assert.Equal(definition.Id,restored.Definition.Id);
        }
        using(var store=new ManagementStore(reusedRoot))
        using(var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false)){
            var user=Admin(service);
            var previous=await service.ReadRowsAsync(user,new("Renamed","Rows"));
            var current=await service.ReadRowsAsync(user,new("Native","Rows"));
            Assert.Equal(20,Assert.Single(previous.Rows).Values.GetProperty("value").GetInt32());
            Assert.Equal(10,Assert.Single(current.Rows).Values.GetProperty("value").GetInt32());
        }
    }

    [Fact]
    public async Task ManagerEditsRuntimeRowsUsingPublishedSchemaAndRejectsStaleEdits(){
        var root=Root();
        var template=NativeWorkflow.Database();
        var source=template.Source.Files.Single();
        var definition=template with{Source=template.Source with{Files=[source with{
            Text=source.Text.Replace("DatabaseContainer(options)",
                "global::Seamless.Database.Query.RuntimeSqlDatabaseContainer(options, \"manager-runtime-rows\")",StringComparison.Ordinal)
        }]}};
        using(var denied=new RuntimeCompiler().Compile(definition.Source with{Files=[definition.Source.Files.Single() with{
            Text=definition.Source.Files.Single().Text.Replace("public Table<Keys.Row,Tables.Row> Rows",
                "public void Disallowed(){RuntimeSql.BeginTransaction();} public Table<Keys.Row,Tables.Row> Rows",StringComparison.Ordinal)
        }]})){
            Assert.Empty(denied.AssemblyBytes);
            Assert.Contains(denied.Result.Diagnostics,issue=>issue.Code=="ManagementCodePolicy");
        }
        DefinitionVersion version;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new Seamless.Management.Server.ManagementService(store)){
            var user=Admin(service);
            NativeWorkflow.Publish(service,user,definition);
            version=service.GetDefinition(user,definition.Id);
            Assert.Equal(version.ArtifactHash,PublishedAssemblyHash());
        }
        ChangeRuntime(catalog=>{
            catalog.CreateTable("dbo","Scores",[new("Id","int",false,IsPrimaryKey:true),new("SQL Label","nvarchar",true,Length:32)]);
            catalog.InsertRow("dbo","Scores",[7,"original"]);
        });

        TableRowChange earlier;
        using(var store=new ManagementStore(root))
        using(var service=new Seamless.Management.Server.ManagementService(store)){
            var user=Admin(service);
            var databases=service.Databases(user);
            var database=Assert.Single(databases.Items,item=>item.Name=="Native");
            var table=Assert.Single(service.Objects(user,new(database.Id,databases.VersionToken)).Items,item=>item.Name=="Scores");
            var metadata=service.PublishedObjectDetails(user,new(database.Id,databases.VersionToken,ObjectId:table.Id));
            Assert.Equal(["Id","SQL Label"],metadata.Columns.Select(column=>column.Name));
            Assert.True(metadata.Columns[1].IsNullable);
            Assert.Equal("Id",Assert.Single(metadata.KeyMembers).Name);
            var page=await service.ReadRowsAsync(user,new("Native",table.Id));
            Assert.NotNull(page.RuntimeSchemaRevision);
            var row=Assert.Single(page.Rows);
            var changed=RuntimeEdit(table.Id,row,page.RuntimeSchemaRevision,7,"");
            earlier=changed;
            await service.CommitRowsAsync(user,new("Native",version.Version,Guid.NewGuid(),[changed,Insert("Rows",new{Id=1,Value=10})]));
            Assert.Equal("",(await Current(service,user,table.Id)).Values.GetProperty("SQL Label").GetString());
            Assert.Single((await service.ReadRowsAsync(user,new("Native","Rows"))).Rows);
            Assert.Equal("RowConflict",(await Assert.ThrowsAsync<ManagementException>(()=>
                service.CommitRowsAsync(user,new("Native",version.Version,Guid.NewGuid(),[earlier])))).Code);
            var fresh=await Current(service,user,table.Id);
            var invalid=RuntimeEdit(table.Id,fresh,page.RuntimeSchemaRevision,"bad","broken");
            Assert.Equal("Validation",(await Assert.ThrowsAsync<ManagementException>(()=>
                service.CommitRowsAsync(user,new("Native",version.Version,Guid.NewGuid(),[invalid,Insert("Rows",new{Id=2,Value=20})])))).Code);
            Assert.Single((await service.ReadRowsAsync(user,new("Native","Rows"))).Rows);
            var insert=new TableRowChange(table.Id,TableRowChangeKind.Insert,Values:ManagementJson.Element(
                new Dictionary<string,object?>{["Id"]="0008",["SQL Label"]="delete me"})){RuntimeSchemaRevision=page.RuntimeSchemaRevision};
            await service.CommitRowsAsync(user,new("Native",version.Version,Guid.NewGuid(),[insert]));
            var inserted=Assert.Single((await service.ReadRowsAsync(user,new("Native",table.Id))).Rows,
                item=>item.Values.GetProperty("Id").GetInt32()==8);
            var deletion=new TableRowChange(table.Id,TableRowChangeKind.Delete,inserted.Key,inserted.Stamp){RuntimeSchemaRevision=page.RuntimeSchemaRevision};
            await service.CommitRowsAsync(user,new("Native",version.Version,Guid.NewGuid(),[deletion]));
            Assert.Equal(7,(await Current(service,user,table.Id)).Values.GetProperty("Id").GetInt32());
            earlier=RuntimeEdit(table.Id,fresh,page.RuntimeSchemaRevision,7,null);
        }

        ChangeRuntime(catalog=>catalog.AddNullableColumn("dbo","Scores",new("Qty","int",true)));
        var backup=Path.Combine(root,"backups","runtime-rows");
        using(var store=new ManagementStore(root))
        using(var runtime=new NativeRuntime(store,startAuditWorker:false)){
            runtime.BackupGeneration(version,backup,CancellationToken.None);
            var archivedData=Path.Combine(backup,"data");
            Assert.True(File.Exists(Path.Combine(archivedData,"dbo.Scores.dll")));
            Assert.False(Directory.Exists(Path.Combine(archivedData,"staging")));
            Assert.False(Directory.Exists(Path.Combine(archivedData,"generations")));
            using var restored=new DatabaseInstance(version.Definition,archivedData,runtime.ReadArtifact(version));
            restored.Open();
            var runtimeCatalog=((Seamless.Database.Query.RuntimeSqlDatabaseContainer)restored.Database).RuntimeSql;
            var restoredRow=Assert.Single(runtimeCatalog.ReadRows("dbo","Scores",runtimeCatalog.SchemaRevision));
            Assert.Equal(earlier.Key!.Value.GetInt64(),restoredRow.RowId);
            Assert.Equal(new object?[]{7,"",null},restoredRow.Values);
        }
        using(var store=new ManagementStore(root))
        using(var service=new Seamless.Management.Server.ManagementService(store)){
            var user=Admin(service);
            Assert.Equal("SchemaMismatch",(await Assert.ThrowsAsync<ManagementException>(()=>
                service.CommitRowsAsync(user,new("Native",version.Version,Guid.NewGuid(),[earlier])))).Code);
            var latest=await service.ReadRowsAsync(user,new("Native",earlier.Table));
            Assert.NotEqual(earlier.RuntimeSchemaRevision,latest.RuntimeSchemaRevision);
            var edit=RuntimeEdit(earlier.Table,Assert.Single(latest.Rows),latest.RuntimeSchemaRevision,7,null);
            await service.CommitRowsAsync(user,new("Native",version.Version,Guid.NewGuid(),[edit]));
            var saved=await Current(service,user,earlier.Table);
            Assert.Equal(System.Text.Json.JsonValueKind.Null,saved.Values.GetProperty("SQL Label").ValueKind);
            Assert.Equal(System.Text.Json.JsonValueKind.Null,saved.Values.GetProperty("Qty").ValueKind);
            NativeWorkflow.Publish(service,user,definition with{Source=definition.Source with{Revision="2"}},1,version.Version);
            Assert.Equal(service.GetDefinition(user,definition.Id).ArtifactHash,PublishedAssemblyHash());
            var carried=await service.ReadRowsAsync(user,new("Native",earlier.Table));
            Assert.Equal(latest.RuntimeSchemaRevision,carried.RuntimeSchemaRevision);
            Assert.Equal(saved.Key.GetInt64(),Assert.Single(carried.Rows).Key.GetInt64());
            Assert.Equal(System.Text.Json.JsonValueKind.Null,carried.Rows[0].Values.GetProperty("SQL Label").ValueKind);
        }

        string PublishedAssemblyHash()=>Convert.ToHexString(global::System.Security.Cryptography.SHA256.HashData(
            File.ReadAllBytes(Path.Combine(root,"generate","Native","Database.dll"))));

        void ChangeRuntime(Action<Seamless.Database.Query.RuntimeSqlCatalog> change){
            using var store=new ManagementStore(root);
            using var runtime=new NativeRuntime(store,startAuditWorker:false);
            using var instance=new DatabaseInstance(version.Definition,
                Path.Combine(ManagementPlacement.GenerationPath(root,version.StoragePath),"data"),runtime.ReadArtifact(version));
            instance.Open();
            var catalog=((Seamless.Database.Query.RuntimeSqlDatabaseContainer)instance.Database).RuntimeSql;
            using var transaction=catalog.BeginTransaction();
            change(catalog);
            transaction.Commit();
        }

        static async Task<TableRowSnapshot> Current(Seamless.Management.Server.ManagementService service,UserAccount user,string table)=>
            Assert.Single((await service.ReadRowsAsync(user,new("Native",table))).Rows);
        static TableRowChange RuntimeEdit(string table,TableRowSnapshot row,long? revision,object id,string? label)=>
            new(table,TableRowChangeKind.Replace,row.Key,row.Stamp,ManagementJson.Element(
                new Dictionary<string,object?>{["Id"]=id,["SQL Label"]=label})){RuntimeSchemaRevision=revision};
    }

    [Fact]public async Task PagesCoverEveryRowOnceAndRejectChangedPrefixes(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"paging-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store);
        var user=Admin(service);var definition=NativeWorkflow.Database();
        definition=definition with{Source=definition.Source with{Files=definition.Source.Files.Select(file=>file with{Text=file.Text.Replace("public Table<Keys.Row,Tables.Row> Rows=>","public Table<Keys.Row,Tables.Row> Empty=>this.Table<Keys.Row,Tables.Row>(row=>new(row.Id));public Table<Keys.Row,Tables.Row> Rows=>")}).ToArray()}};
        NativeWorkflow.Publish(service,user,definition);
        var empty=await service.ReadRowsAsync(user,new("Native","Rows"));
        Assert.Empty(empty.Rows);Assert.False(empty.HasMore);Assert.Null(empty.NextCursor);
        Assert.Contains(empty.KeyMembers,column=>column.Name=="id");Assert.Equal(2,empty.Columns!.Length);
        await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),Enumerable.Range(1,205).Select(id=>Insert("Rows",new{Id=id,Value=id*10})).ToArray()));
        var page=await service.ReadRowsAsync(user,new("Native","Rows"));
        var initial=page;var rows=page.Rows.ToList();Assert.Equal(100,page.Rows.Length);
        while(page.HasMore){
            Assert.NotNull(page.NextCursor);
            var request=new TableRowsRequest("Native","Rows",100,page.Version){Cursor=page.NextCursor};
            request=ManagementJson.Read<TableRowsRequest>(ManagementJson.Element(request));
            page=await service.ReadRowsAsync(user,request);rows.AddRange(page.Rows);
        }
        Assert.Null(page.NextCursor);Assert.Equal(5,page.Rows.Length);
        Assert.Equal(Enumerable.Range(1,205),rows.Select(row=>row.Key.GetProperty("id").GetInt32()).Order());
        var exact=await service.ReadRowsAsync(user,new("Native","Rows",Key:rows[0].Key));
        Assert.Single(exact.Rows);Assert.False(exact.HasMore);Assert.Null(exact.NextCursor);
        var selected=rows[0];await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[
            new("Rows",TableRowChangeKind.Replace,selected.Key,selected.Stamp,ManagementJson.Element(new{Id=selected.Key.GetProperty("id").GetInt32(),Value=-1}))]));
        var error=await Assert.ThrowsAsync<ManagementException>(()=>service.ReadRowsAsync(user,new("Native","Rows",ExpectedVersion:1){Cursor=initial.NextCursor}));
        Assert.Equal("RowConflict",error.Code);
        var refreshed=await service.ReadRowsAsync(user,new("Native","Rows"));Assert.Equal(100,refreshed.Rows.Length);
        Assert.Equal("InvalidRequest",(await Assert.ThrowsAsync<ManagementException>(()=>service.ReadRowsAsync(user,new("Native","Rows"){Cursor=new(1,"bad")}))).Code);
    }
    [Fact]public async Task CyclesCommitAsOneBatchAndOrphansRollBackEveryTable(){
        var root=Root();
        var definition=new Definition("relations","Relations",DefinitionKind.Database,"Relations.Db","",new("1",[new("relations.cs",NativeRelations.Source)],[]));
        definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("Nodes","Graph",[new("Id","int",true),new("Parent","int",false)],
            [new("Self","Graph.Nodes",["Parent"],["Id"])]));
        var committed=Guid.NewGuid();
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new Seamless.Management.Server.ManagementService(store)){
            var user=Admin(service);
            NativeWorkflow.Publish(service,user,definition);
            var batch=new TableRowBatch("Relations",1,committed,[
                Insert("As",new{Id=1,Other=2}),Insert("Bs",new{Id=2,Other=1}),
                Insert("Graph.Nodes",new{Id=3,Parent=4}),Insert("Graph.Nodes",new{Id=4,Parent=3})
            ]);
            var result=await service.CommitRowsAsync(user,batch);
            Assert.Equal(4,result.ChangedRows);
            Assert.Equal(committed,result.OperationId);
            await Assert.ThrowsAsync<ForeignKeyViolationException>(()=>service.CommitRowsAsync(user,new("Relations",1,Guid.NewGuid(),[
                Insert("Graph.Nodes",new{Id=5,Parent=5}),Insert("As",new{Id=6,Other=999})
            ])));
            Assert.Empty((await service.ReadRowsAsync(user,new("Relations","Graph.Nodes",Key:ManagementJson.Element(new{Id=5})))).Rows);
            var page=await service.ReadRowsAsync(user,new("Relations","Graph.Nodes",Limit:1));
            Assert.Single(page.Rows);
            Assert.True(page.HasMore);
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(20));
            AuditEvent[] events;
            do{
                events=service.AuditEvents(user,new(Database:"Relations",Action:AuditAction.DataChange)).Items;
                if(events.Length==0){await Task.Delay(50,deadline.Token);}
            }while(events.Length==0);
            Assert.Equal(committed,Assert.Single(events).OperationId);
        }
        using(var store=new ManagementStore(root))
        using(var service=new Seamless.Management.Server.ManagementService(store)){
            var user=Admin(service);
            var first=Assert.Single((await service.ReadRowsAsync(user,new("Relations","As"))).Rows);
            var second=Assert.Single((await service.ReadRowsAsync(user,new("Relations","Bs"))).Rows);
            await service.CommitRowsAsync(user,new("Relations",1,Guid.NewGuid(),[
                new("As",TableRowChangeKind.Delete,first.Key,first.Stamp),new("Bs",TableRowChangeKind.Delete,second.Key,second.Stamp)
            ]));
            Assert.Empty((await service.ReadRowsAsync(user,new("Relations","As"))).Rows);
            Assert.Empty((await service.ReadRowsAsync(user,new("Relations","Bs"))).Rows);
            Assert.Equal(2,(await service.ReadRowsAsync(user,new("Relations","Graph.Nodes"))).Rows.Length);
        }
    }

    [Fact]public async Task SqlValueTypesAreShownAndEditedAsTheirValues(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store);
        var user=Admin(service);
        var template=NativeWorkflow.Database();
        var source=template.Source.Files.Single();
        NativeWorkflow.Publish(service,user,template with{Source=template.Source with{Files=[source with{Text="""
            using Seamless.Collections;
            using Seamless.Database;
            using Seamless.Database.SqlServer.Types;
            namespace Model{
                internal static partial class DatabaseGenerator;
                public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options){
                    public Table<Keys.Row,Tables.Row> Rows=>this.Table<Keys.Row,Tables.Row>(row=>new(row.Code));
                }
                namespace Tables{
                    public partial struct Row{
                        [Key][System.ComponentModel.DataAnnotations.MaxLength(16)]public partial string Code{get;}
                        public partial Money Amount{get;}
                        public partial SmallMoney? Fee{get;}
                        public partial SqlXmlValue? Note{get;}
                        public partial Bit Active{get;}
                    }
                }
            }
            """}]}});
        await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[
            Insert("Rows",new{Code="JP",Amount=1234.5678m,Fee=(decimal?)null,Note="<a>1</a>",Active=true}),
            Insert("Rows",new{Code="US",Amount=-1m,Fee=2.5m,Note=(string?)null,Active=false})
        ]));
        var row=await Read("JP");
        Assert.Equal(1234.5678m,row.Values.GetProperty("amount").GetDecimal());
        Assert.Equal(System.Text.Json.JsonValueKind.Null,row.Values.GetProperty("fee").ValueKind);
        Assert.Equal("<a>1</a>",row.Values.GetProperty("note").GetString());
        Assert.True(row.Values.GetProperty("active").GetBoolean());
        await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[new("Rows",TableRowChangeKind.Replace,row.Key,row.Stamp,
            ManagementJson.Element(new{Code="JP",Amount=0.0001m,Fee=3m,Note="<b/>",Active=false}))]));
        row=await Read("JP");
        Assert.Equal((0.0001m,3m,"<b/>",false),(row.Values.GetProperty("amount").GetDecimal(),row.Values.GetProperty("fee").GetDecimal(),
            row.Values.GetProperty("note").GetString(),row.Values.GetProperty("active").GetBoolean()));
        var other=await Read("US");
        Assert.Equal((-1m,2.5m),(other.Values.GetProperty("amount").GetDecimal(),other.Values.GetProperty("fee").GetDecimal()));
        Assert.Equal("Validation",(await Assert.ThrowsAsync<ManagementException>(()=>service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[
            Insert("Rows",new{Code="12345678901234567",Amount=1m,Fee=1m,Note="<a/>",Active=true})])))).Code);
        await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[new("Rows",TableRowChangeKind.Delete,row.Key,row.Stamp)]));
        Assert.Equal("US",Assert.Single((await service.ReadRowsAsync(user,new("Native","Rows"))).Rows).Key.GetProperty("code").GetString());

        async Task<TableRowSnapshot> Read(string code)=>
            Assert.Single((await service.ReadRowsAsync(user,new("Native","Rows"))).Rows,item=>item.Key.GetProperty("code").GetString()==code);
    }

    [Fact]public async Task StaleRowsAndGenerationsCannotOverwriteCurrentData(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store);
        var user=Admin(service);
        var definition=NativeWorkflow.Database();
        NativeWorkflow.Publish(service,user,definition);
        await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[
            Insert("Rows",new{Id=1,Value=10}),Insert("Rows",new{Id=2,Value=20})
        ]));
        var first=await Read(1);
        var second=await Read(2);
        await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[
            new("Rows",TableRowChangeKind.Replace,first.Key,first.Stamp,ManagementJson.Element(new{Id=2,Value=11})),
            new("Rows",TableRowChangeKind.Replace,second.Key,second.Stamp,ManagementJson.Element(new{Id=1,Value=22}))
        ]));
        Assert.Equal(22,(await Read(1)).Values.GetProperty("value").GetInt32());
        Assert.Equal("RowConflict",(await Assert.ThrowsAsync<ManagementException>(()=>service.CommitRowsAsync(user,
            new("Native",1,Guid.NewGuid(),[new("Rows",TableRowChangeKind.Delete,first.Key,first.Stamp)])))).Code);

        first=await Read(1);
        second=await Read(2);
        var mixed=await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[
            Insert("Rows",new{Id=2,Value=202}),
            new("Rows",TableRowChangeKind.Replace,second.Key,second.Stamp,ManagementJson.Element(new{Id=1,Value=101})),
            new("Rows",TableRowChangeKind.Delete,first.Key,first.Stamp)
        ]));
        Assert.Equal(3,mixed.ChangedRows);
        Assert.Equal(101,(await Read(1)).Values.GetProperty("value").GetInt32());
        Assert.Equal(202,(await Read(2)).Values.GetProperty("value").GetInt32());

        NativeWorkflow.Publish(service,user,definition with{Source=definition.Source with{Revision="next"}},1,1);
        Assert.Equal("SchemaMismatch",(await Assert.ThrowsAsync<ManagementException>(()=>service.CommitRowsAsync(user,
            new("Native",1,Guid.NewGuid(),[Insert("Rows",new{Id=3,Value=30})])))).Code);
        Assert.Equal(2,(await service.ReadRowsAsync(user,new("Native","Rows"))).Rows.Length);

        async Task<TableRowSnapshot> Read(int id)=>Assert.Single((await service.ReadRowsAsync(user,new("Native","Rows",Key:ManagementJson.Element(new{Id=id})))).Rows);
    }

    [Fact]public async Task PublishedRowAccessRequiresPermissionsAndExcludesSystemData(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store);
        var admin=Admin(service);
        NativeWorkflow.Publish(service,admin,NativeWorkflow.Database());
        var viewer=new UserAccount("viewer","",[new("Native",ManagementPermission.View|ManagementPermission.Execute|ManagementPermission.Edit)]);
        var reader=viewer with{Grants=[new("Native",ManagementPermission.View|ManagementPermission.ReadRows)]};
        Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(async()=>await service.ReadRowsAsync(viewer,new("Native","Rows")))).Code);
        Assert.Empty((await service.ReadRowsAsync(reader,new("Native","Rows"))).Rows);
        Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(async()=>await service.CommitRowsAsync(reader,
            new("Native",1,Guid.NewGuid(),[Insert("Rows",new{Id=1,Value=1})])))).Code);
        Assert.Equal("NotFound",(await Assert.ThrowsAsync<ManagementException>(async()=>await service.ReadRowsAsync(admin,new("system","Entries")))).Code);
        var legacyAdministrator=admin with{Grants=[new("*",(ManagementPermission)63)]};
        Assert.Empty((await service.ReadRowsAsync(legacyAdministrator,new("Native","Rows"))).Rows);
    }

    // 取引を通さない表(Set<T>)も目録に出し、行の一覧と編集ができる。衝突は値の比較だけで見つけ、取引で書く表と一緒には保存できない。
    // 行の型は固定長の値だけにする(Manager の内蔵のコンパイルは MemoryPack の生成器を使わず、Set<T> の既定の符号化が文字列を含む行を扱えない。段階7の SDK のビルドで解く)。
    [Fact]public async Task DirectSetRowsAreListedAndEditedWithValueComparison(){
        var root=Root();
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store);
        var user=Admin(service);var definition=NativeWorkflow.Database();
        var text=definition.Source.Files[0].Text
            .Replace("public Table<Keys.Row,Tables.Row> Rows=>","public Set<int,Logs.Entry> Logs=>this.Set<int,Logs.Entry>();public Set<string> Tags=>this.Set<string>();public Table<Keys.Row,Tables.Row> Rows=>")
            .Replace("namespace Tables{","namespace Logs{public readonly record struct Entry(int Key,long Amount):Seamless.Collections.IRecord<int>;} namespace Tables{");
        NativeWorkflow.Publish(service,user,definition with{Source=definition.Source with{Files=[new("schema.cs",text)]}});
        var databases=service.Databases(user);var db=databases.Items.Single(item=>!item.IsSystem);
        var objects=service.Objects(user,new(db.Id,databases.VersionToken)).Items;
        Assert.Contains(objects,item=>item.Name=="Logs"&&item.Kind=="Set");Assert.Contains(objects,item=>item.Name=="Tags"&&item.Kind=="Set");
        await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),Enumerable.Range(1,150).Select(id=>Insert("Logs",new{Key=id,Amount=id*10L})).ToArray()));
        var page=await service.ReadRowsAsync(user,new("Native","Logs"));
        Assert.True(page.ValueComparisonOnly);Assert.Equal(100,page.Rows.Length);Assert.True(page.HasMore);
        var all=page.Rows.ToList();
        while(page.HasMore){page=await service.ReadRowsAsync(user,new TableRowsRequest("Native","Logs",100,page.Version){Cursor=page.NextCursor});all.AddRange(page.Rows);}
        Assert.Equal(Enumerable.Range(1,150),all.Select(row=>row.Key.GetInt32()).Order());
        var first=all.Single(row=>row.Key.GetInt32()==1);
        await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[new("Logs",TableRowChangeKind.Replace,first.Key,first.Stamp,ManagementJson.Element(new{Key=1,Amount=-1L}))]));
        var exact=await service.ReadRowsAsync(user,new("Native","Logs",Key:first.Key));Assert.Equal(-1L,Assert.Single(exact.Rows).Values.GetProperty("amount").GetInt64());
        // 読んだ後に値が変わった行は、値の比較で衝突になる。
        Assert.Equal("RowConflict",(await Assert.ThrowsAsync<ManagementException>(()=>service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[new("Logs",TableRowChangeKind.Delete,first.Key,first.Stamp)])))).Code);
        // 取引で書く表と一緒には保存できない(取り消せる書き込みと取り消せない書き込みを混ぜない)。
        Assert.Equal("InvalidRequest",(await Assert.ThrowsAsync<ManagementException>(()=>service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[Insert("Logs",new{Key=500,Amount=5L}),Insert("Rows",new{Id=500,Value=1})])))).Code);
        Assert.Empty((await service.ReadRowsAsync(user,new("Native","Logs",Key:ManagementJson.Element(500)))).Rows);
        // どちらも取引を通さない表でも、複数表を一括で取り消すことはできない。
        var direct=Insert("Logs",new{Key=500,Amount=5L});
        var tag=Insert("Tags","batch");
        foreach(var pair in new[]{new[]{direct,tag},new[]{tag,direct}}){
            var invalid=await Assert.ThrowsAsync<ManagementException>(()=>service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),pair)));
            Assert.Equal("InvalidRequest",invalid.Code);
        }
        Assert.Empty((await service.ReadRowsAsync(user,new("Native","Logs",Key:ManagementJson.Element(500)))).Rows);
        Assert.Empty((await service.ReadRowsAsync(user,new("Native","Tags"))).Rows);
        // キー無しの表は行そのものがキー。
        await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[Insert("Tags",(object)"a"),Insert("Tags",(object)"b")]));
        var tags=await service.ReadRowsAsync(user,new("Native","Tags"));Assert.True(tags.ValueComparisonOnly);Assert.Equal(new[]{"a","b"},tags.Rows.Select(row=>row.Key.GetString()).Order());
        var a=tags.Rows.Single(row=>row.Key.GetString()=="a");
        await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[new("Tags",TableRowChangeKind.Delete,a.Key,a.Stamp)]));
        Assert.Equal(new[]{"b"},(await service.ReadRowsAsync(user,new("Native","Tags"))).Rows.Select(row=>row.Key.GetString()));
        // 公開し直す(新しい保存先へ写す)と、取引を通さない表の行も写る。
        NativeWorkflow.Publish(service,user,definition with{Source=definition.Source with{Revision="2",Files=[new("schema.cs",text)]}},1,1);
        Assert.Equal(150,(await service.ReadRowsAsync(user,new("Native","Logs",Limit:1000))).Rows.Length);
        Assert.Equal(new[]{"b"},(await service.ReadRowsAsync(user,new("Native","Tags"))).Rows.Select(row=>row.Key.GetString()));
    }
    private static TableRowChange Insert(string table,object values)=>new(table,TableRowChangeKind.Insert,Values:ManagementJson.Element(values));
    private static UserAccount Admin(Seamless.Management.Server.ManagementService service)=>service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
    private static string Root()=>Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
}
