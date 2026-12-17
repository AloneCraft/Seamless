using System.Text.Json;
using System.Reflection;
using Seamless.Management;
using Seamless.Management.Components;
using Seamless.Management.Server;
using Service=Seamless.Management.Server.ManagementService;
using Designer=Seamless.Management.DatabaseDesigner;
using Document=Seamless.Management.Components.文書状態;

namespace Management.Tests;

[Collection("AuditStorage")]
public sealed class DatabaseRename{
    private static string Root()=>Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"rename-"+Guid.NewGuid().ToString("N"));
    private static UserAccount Admin()=>new("admin","",[new("*",ManagementPermission.All)]);
    private static RenameDatabaseRequest Request(string name="After")=>new("db:db","Before",name,Guid.NewGuid());
    [Fact]public void RenamePreservesTheArtifactAndMovesPermissionsAndPendingQueries(){
        var root=Root();var request=Request(" After ");
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new Service(store,null,startAuditWorker:false)){
            var user=Admin();
            NativeWorkflow.Publish(service,user,Designer.Empty("db","Before"));
            var before=service.GetDefinition(user,"db");
            service.ChangeUser(user,new("editor","EditorPassword-123",[new("Before",ManagementPermission.View|ManagementPermission.Edit)]));
            var pending=service.SaveDraft(user,new(new("pending","Before",DefinitionKind.Query,"Query","Run",new("1",[new("query.cs","public static class Query{}")],[])),0,0));
            var oldToken=service.Databases(user).VersionToken;
            var result=service.RenameDatabase(user,request);
            Assert.Equal("After",result.Name);Assert.Equal(before.Definition.Id,result.DefinitionId);
            var after=service.GetDefinition(user,"db");Assert.Equal("After",after.Database);Assert.Equal(before.Definition.Hash(),after.Definition.Hash());Assert.Equal(before.ArtifactHash,after.ArtifactHash);Assert.Equal(before.StoragePath,after.StoragePath);
            Assert.NotEqual(oldToken,service.Databases(user).VersionToken);
            Assert.Equal(result,service.RenameDatabase(user,request));
            Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.RenameDatabase(user,request with{Name="Other"})).Code);
            var editor=service.Authenticate(service.Login(new("editor","EditorPassword-123")).Token);
            Assert.Equal("After",Assert.Single(service.Databases(editor).Items).Name);Assert.Equal("After",Assert.Single(editor.Grants).Database);
            var changed=service.GetDraft(user,pending.Definition.Id);Assert.Equal(pending.Revision+1,changed.Revision);Assert.Equal("After",changed.Definition.Database);
        }
        using(var store=new ManagementStore(root))using(var service=new Service(store,null,startAuditWorker:false)){
            Assert.Equal("After",service.GetDefinition(Admin(),"db").Database);Assert.Equal("After",service.RenameDatabase(Admin(),request).Name);
        }
    }
    [Fact]public void CatalogReadsUseCurrentGrantsAfterRenameRevocationAndDisable(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var admin=Admin();
        NativeWorkflow.Publish(service,admin,Designer.Empty("db","Before"));
        service.ChangeUser(admin,new("reader","ReaderPassword-123",[new("Before",ManagementPermission.View)]));
        var reader=service.Authenticate(service.Login(new("reader","ReaderPassword-123")).Token);
        service.RenameDatabase(admin,Request());
        Assert.Equal("After",Assert.Single(service.Databases(reader).Items).Name);
        Assert.Empty(service.Queries(reader,new("db:db")).Items);
        Assert.Empty(service.Functions(reader,new("db:db")).Items);
        var current=service.Authenticate(service.Login(new("reader","ReaderPassword-123")).Token);
        service.ChangeUser(admin,new("reader",null,[]));
        Assert.Empty(service.Databases(current).Items);
        Assert.Equal("Permission",Assert.Throws<ManagementException>(()=>service.Queries(current,new("db:db"))).Code);
        Assert.Equal("Permission",Assert.Throws<ManagementException>(()=>service.Functions(current,new("db:db"))).Code);
        service.ChangeUser(admin,new("reader",null,[],true));
        Assert.Equal("Authentication",Assert.Throws<ManagementException>(()=>service.Databases(current)).Code);
        Assert.Equal("Authentication",Assert.Throws<ManagementException>(()=>service.Queries(current,new("db:db"))).Code);
        Assert.Equal("Authentication",Assert.Throws<ManagementException>(()=>service.Functions(current,new("db:db"))).Code);
    }
    [Fact]public void SavingMultiFileQueryPreservesUnexpectedExternalTextUntilResolved(){
        var root=Root();
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var admin=Admin();
        NativeWorkflow.Publish(service,admin,Designer.Empty("db","Before"));
        var query=new Definition("pending","Before",DefinitionKind.Query,"Query","Run",
            new("1",[new("query.cs","public static class Query{}"),new("helper.cs","class Helper{}")],[]));
        var saved=service.SaveDraft(admin,new(query,0,0));
        var path=Assert.Single(Directory.EnumerateFiles(Path.Combine(root,"drafts",".queries"),"Draft.cs",SearchOption.AllDirectories));
        var original=File.ReadAllBytes(path);
        File.AppendAllText(path,"// 別のエディタで追記");
        var external=File.ReadAllBytes(path);
        var failure=Record.Exception(()=>service.SaveDraft(admin,new(query,saved.Revision,0)));
        Assert.Equal(external,File.ReadAllBytes(path));
        Assert.Equal("Conflict",Assert.IsType<ManagementException>(failure).Code);
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.GetDraft(admin,query.Id)).Code);
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>store.SaveDraftFile(saved)).Code);
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>store.DeleteDraftFile(admin.Name,query.Id)).Code);
        Assert.Equal(external,File.ReadAllBytes(path));
        Assert.Equal("After",service.RenameDatabase(admin,Request()).Name);
        Assert.Equal(external,File.ReadAllBytes(path));
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.GetDraft(admin,query.Id)).Code);
        File.WriteAllBytes(path,original);
        var renamed=service.GetDraft(admin,query.Id);
        Assert.Equal("After",renamed.Definition.Database);
        Assert.Equal(saved.Revision+1,renamed.Revision);
        Assert.Equal(query.Source.Hash(),renamed.Definition.Source.Hash());
    }

    [Fact]public void RenamePreservesExternallySavedQueryTextForEachOwner(){
        var root=Root();
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var admin=Admin();
        NativeWorkflow.Publish(service,admin,Designer.Empty("db","Before"));
        service.ChangeUser(admin,new("editor","EditorPassword-123",[new("Before",ManagementPermission.View|ManagementPermission.Edit)]));
        UserAccount Editor()=>service.Authenticate(service.Login(new("editor","EditorPassword-123")).Token);
        const string body="public static class Query{}";
        var query=new Definition("pending","Before",DefinitionKind.Query,"Query","Run",new("1",[new("query.cs",body)],[]));
        var first=service.SaveDraft(admin,new(query,0,0));
        var path=Assert.Single(Directory.EnumerateFiles(Path.Combine(root,"drafts",".queries"),"Draft.cs",SearchOption.AllDirectories));
        var second=service.SaveDraft(Editor(),new(query,0,0));
        const string appended="\n// 外部で保存";
        File.AppendAllText(path,appended);
        var request=Request();
        var result=service.RenameDatabase(admin,request);
        Assert.Equal(result,service.RenameDatabase(admin,request));
        var changed=service.GetDraft(admin,query.Id);
        var other=service.GetDraft(Editor(),query.Id);
        Assert.Equal("After",changed.Definition.Database);
        Assert.Equal("After",other.Definition.Database);
        Assert.Equal(body+appended,Assert.Single(changed.Definition.Source.Files).Text);
        Assert.Equal(body,Assert.Single(other.Definition.Source.Files).Text);
        Assert.Equal(first.Revision+2,changed.Revision);
        Assert.Equal(second.Revision+1,other.Revision);
    }

    [Theory,InlineData(false),InlineData(true)]
    public void SwappingEntrancesKeepsEachUnpublishedQueryWithItsDatabaseAcrossRestarts(bool interrupted){
        var root=Root();
        var user=Admin();
        var drafts=new List<Draft>();
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new Service(store,null,startAuditWorker:false)){
            foreach(var name in new[]{"North","South"}){
                NativeWorkflow.Publish(service,user,Designer.Empty("db-"+name,name));
                var query=new Definition("pending-"+name,name,DefinitionKind.Query,"Query","Run",
                    new("1",[new("query.cs","public static class Query{} // "+name)],[]));
                drafts.Add(service.SaveDraft(user,new(query,0,0)));
            }
            service.ChangeUser(user,new("editor","EditorPassword-123",[new("North",ManagementPermission.View|ManagementPermission.Edit)]));
        }
        // 停止中に入口を入れ替え、本体DLLの出力は次の起動で再生成する。
        var entries=Path.Combine(root,"generations");
        Directory.Move(Path.Combine(entries,"North"),Path.Combine(entries,"tmp"));
        Directory.Move(Path.Combine(entries,"South"),Path.Combine(entries,"North"));
        Directory.Move(Path.Combine(entries,"tmp"),Path.Combine(entries,"South"));
        Directory.Move(Path.Combine(root,"generate"),Path.Combine(root,"before-swap"));
        var original=Assert.Single(Directory.EnumerateFiles(Path.Combine(root,"drafts",".queries"),"Draft.cs",SearchOption.AllDirectories),
            path=>File.ReadAllText(path).EndsWith("// North",StringComparison.Ordinal));
        var before=File.ReadAllBytes(original);
        if(interrupted){
            using(var opened=new ManagementStore(root))using(var service=new Service(opened,null,startAuditWorker:false)){
                Assert.Equal("South",service.GetDefinition(user,"db-North").Database);
            }
            // カタログの確定後に、片方のファイルだけが更新されずに残った状態。
            File.WriteAllBytes(original,before);
        }
        for(var restart=0;restart<2;restart++){
            using var store=new ManagementStore(root);
            using var service=new Service(store,null,startAuditWorker:false);
            var editor=service.Authenticate(service.Login(new("editor","EditorPassword-123")).Token);
            var accessible=Assert.Single(service.Databases(editor).Items);
            Assert.Equal("db-North",accessible.DefinitionId);
            Assert.Equal("South",accessible.Name);
            Assert.Null(accessible.PlacementError);
            foreach(var prior in drafts){
                var name=prior.Definition.Database=="North"?"South":"North";
                Assert.Equal(name,service.GetDefinition(user,"db-"+prior.Definition.Database).Database);
                var listed=Assert.Single(service.Drafts(user).Items,item=>item.Definition.Id==prior.Definition.Id);
                Assert.Equal(name,listed.Definition.Database);
                Assert.Equal(prior.Revision+1,listed.Revision);
                var current=service.GetDraft(user,prior.Definition.Id);
                Assert.Equal(name,current.Definition.Database);
                Assert.Equal(prior.Revision+1,current.Revision);
                Assert.Equal(prior.Definition.Source.Hash(),current.Definition.Source.Hash());
            }
        }
    }
    [Fact]public void PendingQueryStaysWithDeletedDatabaseUntilItsRestore(){
        var root=Root();
        var admin=Admin();
        var original=Designer.Empty("db","Before");
        var pending=new Definition("pending","Before",DefinitionKind.Query,"Query","Run",new("1",[new("query.cs","public static class Query{}")],[]));
        var deletion=Guid.NewGuid();
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new Service(store,null,startAuditWorker:false)){
            NativeWorkflow.Publish(service,admin,original);
            NativeWorkflow.Publish(service,admin,Designer.Empty("replacement","Other"));
            service.SaveDraft(admin,new(pending,0,0));
            var removal=service.SaveDraft(admin,new(original,service.FindDraft(admin,original.Id)?.Revision??0,1){DatabaseChange=new("Before",Delete:true)});
            var preview=service.Preview(admin,new(original.Id,removal.Revision));
            var result=service.Apply(admin,new(original.Id,removal.Revision,preview.Token,deletion,true));
            Assert.True(result.State==OperationState.Succeeded,result.Error);
            service.RenameDatabase(admin,new("db:replacement","Other","Before",Guid.NewGuid()));
            Assert.DoesNotContain(service.Drafts(admin).Items,item=>item.Definition.Id==pending.Id);
            Assert.Equal("NotFound",Assert.Throws<ManagementException>(()=>service.GetDraft(admin,pending.Id)).Code);
            service.RenameDatabase(admin,new("db:replacement","Before","Other",Guid.NewGuid()));
        }
        RestoreDeletedDatabase.Run(root,deletion,CancellationToken.None);
        using var restored=new ManagementStore(root);
        using var reopened=new Service(restored,null,startAuditWorker:false);
        var draft=reopened.GetDraft(admin,pending.Id);
        Assert.Equal(pending.Hash(),draft.Definition.Hash());
        Assert.Equal(1,draft.Revision);
    }

    [Fact]public void ConflictPermissionReservedNameAndCancellationLeaveTheCatalogUnchanged(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,Admin(),Designer.Empty("db","Before"));
        NativeWorkflow.Publish(service,Admin(),Designer.Empty("other","Taken"));
        var user=Admin();var token=service.Databases(user).VersionToken;
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.RenameDatabase(user,Request("Taken"))).Code);
        Assert.Equal("NotFound",Assert.Throws<ManagementException>(()=>service.RenameDatabase(user,Request() with{DatabaseId="db:missing"})).Code);
        foreach(var name in new[]{"system","SYSTEM","*","bad\nname"}){Assert.Equal("Validation",Assert.Throws<ManagementException>(()=>service.RenameDatabase(user,Request(name))).Code);}
        Assert.Equal("InvalidRequest",Assert.Throws<ManagementException>(()=>service.RenameDatabase(user,Request("  "))).Code);
        Assert.Equal("Permission",Assert.Throws<ManagementException>(()=>service.RenameDatabase(new("viewer","",[new("Before",ManagementPermission.View)]),Request())).Code);
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.RenameDatabase(user,Request() with{ExpectedName="stale"})).Code);
        using var cancelled=new CancellationTokenSource();cancelled.Cancel();Assert.Throws<OperationCanceledException>(()=>service.RenameDatabase(user,Request(),cancelled.Token));
        Assert.Equal(token,service.Databases(user).VersionToken);Assert.Equal("Before",service.GetDefinition(user,"db").Database);
        service.ChangeUser(user,new("future","FuturePassword-123",[new("Future",ManagementPermission.View)]));
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.RenameDatabase(user,Request("Future"))).Code);
    }
    [Fact]public void AFailedTransactionRollsBackEveryChangedRecordAndCanBeRetried(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,Admin(),Designer.Empty("db","Before"));
        service.ChangeUser(Admin(),new("reader","ReaderPassword-123",[new("Before",ManagementPermission.View)]));
        var token=service.Databases(Admin()).VersionToken;var request=Request();service.RenameCheckpoint=()=>throw new IOException("injected before commit");
        Assert.Throws<IOException>(()=>service.RenameDatabase(Admin(),request));Assert.Equal("Before",service.GetDefinition(Admin(),"db").Database);
        Assert.Equal("Before",Assert.Single(store.Read<UserAccount>("user","READER")?.Grants??store.Read<UserAccount>("user","reader")!.Grants).Database);
        Assert.Equal(token,service.Databases(Admin()).VersionToken);
        service.RenameCheckpoint=null;Assert.Equal("After",service.RenameDatabase(Admin(),request).Name);
    }
    [Fact]public async Task ConcurrentRenamesUseTheExpectedNameAsACompareAndSwap(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,Admin(),Designer.Empty("db","Before"));
        async Task<string> Rename(string name)=>await Task.Run(()=>{try{return service.RenameDatabase(Admin(),Request(name)).Name;}catch(ManagementException error){return error.Code;}});
        var results=await Task.WhenAll(Rename("First"),Rename("Second"));Assert.Single(results,result=>result=="Conflict");
        Assert.Contains(service.GetDefinition(Admin(),"db").Database,new[]{"First","Second"});
    }
    [Fact]public void ReusingAnOldNameDoesNotTransferThePreviousDatabasesHistoryPermissions(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");using var service=new Service(store,null,startAuditWorker:false);
        var admin=Admin();
        NativeWorkflow.Publish(service,admin,Designer.Empty("db","Before"));
        NativeWorkflow.Publish(service,admin,Designer.Empty("replacement","Replacement"));
        store.Write(()=>store.AddHistory("admin","Before","LegacyHistory","db",1));
        var original=Assert.Single(service.History(admin).Items,entry=>entry.Action=="LegacyHistory");
        store.Write(()=>store.Put("history",original.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture),original with{DatabaseDefinitionId=null}));
        service.ChangeUser(admin,new("reader","ReaderPassword-123",[new("Before",ManagementPermission.View)]));
        service.RenameDatabase(admin,Request());
        service.RenameDatabase(admin,new("db:replacement","Replacement","Before",Guid.NewGuid()));
        Assert.Equal("replacement",store.FindDatabase("Before")!.Definition.Id);
        var reader=service.Authenticate(service.Login(new("reader","ReaderPassword-123")).Token);
        Assert.Contains(service.History(reader).Items,entry=>entry.Sequence==original.Sequence);
        var other=new UserAccount("other","",[new("Before",ManagementPermission.View)]);
        Assert.DoesNotContain(service.History(other).Items,entry=>entry.Sequence==original.Sequence);
    }
    [Theory][InlineData(true)][InlineData(false)]
    public async Task RowsQueriesAndLaterPublicationUseTheRenamedDatabaseAfterRestart(bool deleteOriginal){
        var root=Root();
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))using(var service=new Service(store,null,startAuditWorker:false)){
            var user=Admin();NativeWorkflow.Publish(service,user,NativeWorkflow.Database());
            var query=new Definition("sum","Native",DefinitionKind.Query,"Model.Query","Run",new("1",[new("query.cs","using System.Linq;using Seamless.Management.Server;namespace Model;public static class Query{public static int Run(ManagementExecutionContext context)=>context.GetDatabase<Db>().Rows.Sum(row=>row.Value);}")],[]));
            NativeWorkflow.Publish(service,user,query);
            await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,Value=7}))]));
            // 旧名の第2版が残っていても、新しいDBの第1版を再起動後に選ぶ。
            if(!deleteOriginal){
                var original=service.GetDefinition(user,"db");
                NativeWorkflow.Publish(service,user,original.Definition with{Source=original.Definition.Source with{Revision="2"}},1,1);
            }
            var before=service.GetDefinition(user,"db");service.RenameDatabase(user,new("db:db","Native","Renamed",Guid.NewGuid()));
            Assert.Equal(before.ArtifactHash,service.GetDefinition(user,"db").ArtifactHash);
            Assert.Single((await service.ReadRowsAsync(user,new("Renamed","Rows"))).Rows);
            Assert.Equal("NotFound",(await Assert.ThrowsAsync<ManagementException>(()=>service.ReadRowsAsync(user,new("Native","Rows")))).Code);
            Assert.Equal(7,Assert.Single(service.Execute(user,new("sum",null,ManagementJson.Element(new{})),CancellationToken.None)).Value.GetInt32());
            NativeWorkflow.Publish(service,user,before.Definition with{Source=before.Definition.Source with{Revision="3"}},before.Version,before.Version);
            Assert.Equal("Renamed",service.GetDefinition(user,"db").Database);Assert.Equal("Renamed",service.GetDefinition(user,"sum").Database);
            var prior=(await service.ReadRowsAsync(user,new("system","StorageStatus"))).Rows;
            var oldEntry=Assert.Single(prior,row=>row.Values.GetProperty("name").GetString()=="Native").Values;
            Assert.Equal("改名前の世代",oldEntry.GetProperty("status").GetString());
            Assert.Contains("Renamed",oldEntry.GetProperty("found").GetString());
            var next=NativeWorkflow.Database() with{Id="new-db"};
            var draft=service.SaveDraft(user,new(next,0,0));
            var preview=service.Preview(user,new(next.Id,draft.Revision));
            var unknown=Path.Combine(root,"generations","Native","unowned.txt");
            File.WriteAllText(unknown,"keep");
            var blocked=service.Apply(user,new(next.Id,draft.Revision,preview.Token,Guid.NewGuid()));
            Assert.Equal(OperationState.Failed,blocked.State);
            Assert.Equal("keep",File.ReadAllText(unknown));
            File.Delete(unknown);
            NativeWorkflow.Publish(service,user,next,draft.Revision);
            Assert.Empty((await service.ReadRowsAsync(user,new("Native","Rows"))).Rows);Assert.Single((await service.ReadRowsAsync(user,new("Renamed","Rows"))).Rows);
        }
        Guid deletion;
        using(var store=new ManagementStore(root))using(var service=new Service(store,null,startAuditWorker:false)){
            var renamed=service.GetDefinition(Admin(),"db");
            var replacement=service.GetDefinition(Admin(),"new-db");
            Assert.Equal("Native",replacement.Database);
            var storage=(await service.ReadRowsAsync(Admin(),new("system","StorageStatus"))).Rows
                .ToDictionary(row=>row.Values.GetProperty("name").GetString()!,row=>row.Values.GetProperty("status").GetString());
            Assert.Equal("公開登録あり",storage["Native"]);
            Assert.Equal("公開登録あり",storage["Renamed"]);
            Assert.Equal(2,storage.Count);
            Assert.Empty((await service.ReadRowsAsync(Admin(),new("Native","Rows"))).Rows);
            var originalPaths=store.CheckDatabaseDeletionPlacements(renamed);
            Assert.Equal(renamed.Version,originalPaths.LongLength);
            Assert.Contains(renamed.StoragePath,originalPaths);
            Assert.DoesNotContain(replacement.StoragePath,originalPaths);
            Assert.Equal(replacement.StoragePath,Assert.Single(store.CheckDatabaseDeletionPlacements(replacement)));
            Assert.Single((await service.ReadRowsAsync(Admin(),new("Renamed","Rows"))).Rows);
            Assert.Equal(7,Assert.Single(service.Execute(Admin(),new("sum",null,ManagementJson.Element(new{})),CancellationToken.None)).Value.GetInt32());
            var target=deleteOriginal?renamed:replacement;
            var user=Admin();
            var draft=service.SaveDraft(user,new(target.Definition,service.FindDraft(user,target.Definition.Id)?.Revision??0,target.Version){DatabaseChange=new(target.Database,Delete:true)});
            var preview=service.Preview(user,new(target.Definition.Id,draft.Revision));
            var result=service.Apply(user,new(target.Definition.Id,draft.Revision,preview.Token,Guid.NewGuid(),true));
            Assert.True(result.State==OperationState.Succeeded,result.Error);
            Assert.NotNull(result.BackupPath);
            deletion=result.Id;
        }
        using(var store=new ManagementStore(root))using(var service=new Service(store,null,startAuditWorker:false)){
            Assert.Null(store.FindDatabase(deleteOriginal?"Renamed":"Native"));
            if(deleteOriginal){
                Assert.Empty((await service.ReadRowsAsync(Admin(),new("Native","Rows"))).Rows);
            }else{
                Assert.Single((await service.ReadRowsAsync(Admin(),new("Renamed","Rows"))).Rows);
                Assert.Equal(7,Assert.Single(service.Execute(Admin(),new("sum",null,ManagementJson.Element(new{})),CancellationToken.None)).Value.GetInt32());
            }
        }
        var restored=RestoreDeletedDatabase.Run(root,deletion,CancellationToken.None);
        Assert.Equal(deleteOriginal?"db":"new-db",restored.Definition.Id);
        using(var store=new ManagementStore(root))using(var service=new Service(store,null,startAuditWorker:false)){
            Assert.Empty((await service.ReadRowsAsync(Admin(),new("Native","Rows"))).Rows);
            Assert.Single((await service.ReadRowsAsync(Admin(),new("Renamed","Rows"))).Rows);
            Assert.Equal(7,Assert.Single(service.Execute(Admin(),new("sum",null,ManagementJson.Element(new{})),CancellationToken.None)).Value.GetInt32());
        }
    }
    [Fact]public async Task OwnerPipeCarriesTheRenameOperation(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,Admin(),Designer.Empty("db","Before"));
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);server.Start();using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        var request=Request();Assert.Equal("After",(await client.RenameDatabaseAsync(request)).Name);Assert.Equal("After",(await client.RenameDatabaseAsync(request)).Name);
    }
    [Fact]public async Task ReusingANameAfterAuthorizationCannotRedirectARequestToAnotherDatabase(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");using var service=new Service(store,null,startAuditWorker:false);
        var admin=Admin();var definition=NativeWorkflow.Database();
        NativeWorkflow.Publish(service,admin,definition with{Database="Before"});
        NativeWorkflow.Publish(service,admin,definition with{Id="replacement",Database="Replacement"});
        await service.CommitRowsAsync(admin,new("Replacement",1,Guid.NewGuid(),[new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,Value=7}))]));
        service.ChangeUser(admin,new("reader","ReaderPassword-123",[new("Before",ManagementPermission.View|ManagementPermission.ReadRows)]));
        var reader=service.Authenticate(service.Login(new("reader","ReaderPassword-123")).Token);
        service.AfterRowAuthorization=()=>{
            service.RenameDatabase(admin,Request());
            service.RenameDatabase(admin,new("db:replacement","Replacement","Before",Guid.NewGuid()));
            Assert.Equal("replacement",store.FindDatabase("Before")!.Definition.Id);
        };
        Assert.Equal("Conflict",(await Assert.ThrowsAsync<ManagementException>(()=>service.ReadRowsAsync(reader,new("Before","Rows")))).Code);
        Assert.Equal("After",Assert.Single(store.Read<UserAccount>("user","READER")!.Grants).Database);
    }
    [Fact]public void OlderVersionJsonUsesItsArtifactDatabaseAsTheCurrentName(){
        var definition=Designer.Empty("legacy","Legacy");
        var json=JsonSerializer.Serialize(new{definition,version=1,owner="admin",createdAt=DateTimeOffset.UtcNow},ManagementJson.Options);
        Assert.Equal("Legacy",JsonSerializer.Deserialize<DefinitionVersion>(json,ManagementJson.Options)!.Database);
    }
    [Fact]public void TrustedInProcessOwnerIsIndependentOfAnApplicationAccountWithTheSameName(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,Admin(),Designer.Empty("db","Before"));
        service.ChangeUser(Admin(),new("owner","OwnerPassword-123",[new("Before",ManagementPermission.View)],true));
        var owner=new UserAccount("owner","",[new("*",ManagementPermission.All)]);
        Assert.Equal("After",service.RenameDatabase(owner,Request()).Name);
    }
    [Theory,InlineData("Final"),InlineData("before")]public async Task InProcessSynchronousAndAsyncOperationsShareTheRenameContract(string finalName){
        var root=Root();
        var final=new RenameDatabaseRequest("db:db","After",finalName,Guid.NewGuid());
        CatalogDatabase renamed;
        using(var host=InProcessManagementHost.Create(root)){
            host.Invoke((service,owner)=>NativeWorkflow.Publish(service,owner,Designer.Empty("db","Before")));
            Assert.Equal("After",host.RenameDatabase(Request()).Name);
            renamed=await host.RenameDatabaseAsync(final);
            Assert.Equal(finalName,renamed.Name);
            Assert.Equal(renamed,Assert.Single(host.Databases().Items,item=>!item.IsSystem));
        }
        using var store=new ManagementStore(root);using var service=new Service(store,null,startAuditWorker:false);
        var owner=LocalOwnerIdentity.Capture().Account();
        Assert.Equal(renamed,Assert.Single(service.Databases(owner).Items,item=>!item.IsSystem));
        Assert.Equal(renamed,service.RenameDatabase(owner,final));
    }
    [Fact]public async Task F2OpensTheDatabaseNameInputAndKeepsItEditableAfterAConflict(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");using var service=new Service(store,null,startAuditWorker:false);
        var owner=LocalOwnerIdentity.Capture().Account();
        Publish("db","Before");
        Publish("other","Taken");
        void Publish(string id,string name){
            var draft=service.SaveDraft(owner,new(Designer.EmptyManagedDatabase(id,name),0,0){DatabaseChange=new(null)});
            var preview=service.Preview(owner,new(id,draft.Revision));
            Assert.True(preview.CanApply,string.Join("\n",preview.Diagnostics.Select(item=>item.Message)));
            var result=service.Apply(owner,new(id,draft.Revision,preview.Token,Guid.NewGuid()));
            Assert.True(result.State==OperationState.Succeeded,result.Error);
        }
        await using var operations=new ConcurrentManagementOperations(service);await using var component=new 管理ワークスペース();
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
        component.GetType().GetProperty("管理操作",flags)!.SetValue(component,operations);
        component.GetType().GetProperty("利用者",flags)!.SetValue(component,new UserInfo("admin",[new("*",ManagementPermission.All)],false));
        Task Invoke(string method,params object?[] values)=>(Task)component.GetType().GetMethod(method,flags)!.Invoke(component,values)!;
        object? Field(string name)=>component.GetType().GetField(name,flags)!.GetValue(component);
        await Invoke("初期カタログを読むAsync");
        await Invoke("初回未公開DBを読むAsync");
        var database=service.Databases(Admin()).Items.Single(item=>item.Id=="db:db");
        var row=new 対象操作ホスト();
        row.GetType().GetProperty("名前変更時")!.SetValue(row,Microsoft.AspNetCore.Components.EventCallback.Factory.Create(new object(),
            ()=>Invoke("DB名前変更開始時Async",database)));
        await(Task)row.GetType().GetMethod("キー押下時Async",flags)!.Invoke(row,[new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs{Key="F2"}])!;
        Assert.Equal("db:db",Field("DB名前変更ID"));
        component.GetType().GetMethod("DB名前変更取消時",flags)!.Invoke(component,null);Assert.Null(Field("DB名前変更ID"));
        await Invoke("DB名前変更開始時Async",database);
        await Invoke("DB名前変更確定時Async","Taken");Assert.Equal("db:db",Field("DB名前変更ID"));Assert.True((bool)Field("エラーか")!);
        await Invoke("DB名前変更確定時Async","After");Assert.Null(Field("DB名前変更ID"));
        var catalog=Assert.Single((CatalogDatabase[])Field("DB一覧")!,item=>item.Id=="db:db");
        Assert.Equal("Before",catalog.Name);
        Assert.Equal("After",component.GetType().GetMethod("DB表示名",flags)!.Invoke(component,[catalog]));
        var documents=(Dictionary<string,Document>)Field("文書一覧")!;
        Assert.Equal(new DatabaseDraftChange("Before","After"),documents["db:db"].DB変更);
        Assert.Equal("Before",Assert.Single(service.Databases(Admin()).Items,item=>item.Id=="db:db").Name);
    }
}
