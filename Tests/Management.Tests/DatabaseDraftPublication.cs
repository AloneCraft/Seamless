using Seamless.Management;
using Seamless.Management.Server;
using System.Text.Json;
using Designer=Seamless.Management.DatabaseDesigner;
using HostService=Seamless.Management.Server.ManagementService;

namespace Management.Tests;

public sealed class DatabaseDraftPublication{
    private static string Root()=>Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
    private static UserAccount Admin(HostService service)=>service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
    private static ApplyRequest Request(ChangePreview preview,bool confirm=false)=>new(preview.Id,preview.DraftRevision,preview.Token,Guid.NewGuid(),confirm);

    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task DeletionRequiresTheRecordedPathAndHashForEveryGeneration(bool changedHash){
        var root=Root();
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new HostService(store);
        var admin=Admin(service);
        var definition=NativeWorkflow.Database();
        NativeWorkflow.Publish(service,admin,definition);
        var first=service.GetDefinition(admin,definition.Id);
        NativeWorkflow.Publish(service,admin,first.Definition with{Source=first.Definition.Source with{Revision="2"}},1,1);
        var current=service.GetDefinition(admin,definition.Id);
        var draft=service.SaveDraft(admin,new(current.Definition,2,current.Version){DatabaseChange=new("Native",Delete:true)});
        var preview=service.Preview(admin,new(definition.Id,draft.Revision));
        var original=Path.Combine(root,first.StoragePath);
        var suspect=changedHash?original:original+"-"+Guid.NewGuid().ToString("N");
        var manifest=File.ReadAllBytes(Path.Combine(original,"manifest.json"));
        if(changedHash){
            var saved=JsonSerializer.Deserialize<ArtifactManifest>(manifest,ManagementJson.Options)!;
            File.WriteAllBytes(Path.Combine(original,"manifest.json"),JsonSerializer.SerializeToUtf8Bytes(saved with{Sha256=new string('A',64)},ManagementJson.Options));
        }else{
            ManagementPlacement.SealData(suspect);
            File.WriteAllBytes(Path.Combine(suspect,"manifest.json"),manifest);
        }
        var keep=Path.Combine(suspect,"keep.txt");
        File.WriteAllText(keep,"unconfirmed");
        var rows=(await service.ReadRowsAsync(admin,new("system","StorageStatus"))).Rows;
        var result=service.Apply(admin,Request(preview,true) with{SkipDatabaseBackup=true});
        Assert.Equal(OperationState.Failed,result.State);
        Assert.Contains(suspect,result.Error);
        Assert.Equal("unconfirmed",File.ReadAllText(keep));
        Assert.Equal(current.StoragePath,service.GetDefinition(admin,definition.Id).StoragePath);
        var diagnostic=Assert.Single(rows,row=>row.Values.GetProperty("name").GetString()=="Native").Values;
        Assert.Equal("公開世代あり・登録未確認",diagnostic.GetProperty("status").GetString());
        Assert.Contains(Path.GetFileName(suspect),diagnostic.GetProperty("reason").GetString());
    }

    [Fact]public async Task RecreatedUnpublishedDraftRejectsSaveFromTheOldWindow(){
        var root=Root();var owner=LocalOwnerIdentity.Capture().Account();
        var definition=Designer.EmptyManagedDatabase("pending","PendingDb");
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new HostService(store);
        var first=service.SaveDraft(owner,new(definition,0,0){DatabaseChange=new(null)});
        await using var workspace=new Seamless.Management.Components.管理ワークスペース();
        var document=new Seamless.Management.Components.文書状態(new("db:pending","PendingDb","pending",0,"",false),null,first);
        document.下書き定義を変更(Designer.AddSchema(first.Definition,"MyWindow"));
        var method=workspace.GetType().GetMethod("保管要求",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
        var request=(SaveDraftRequest)method.Invoke(workspace,[document])!;
        var sent=ManagementJson.Read<SaveDraftRequest>(ManagementJson.Element(request));
        Assert.True(service.DiscardUnpublishedDatabase(owner,first.DiscardKey()));
        var replacement=service.SaveDraft(owner,new(Designer.AddSchema(definition,"OtherWindow"),0,0){DatabaseChange=new(null)});
        Assert.Equal(first.Revision,replacement.Revision);
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.SaveDraft(owner,sent)).Code);
        Assert.Equal(replacement.Definition.Hash(),service.GetDraft(owner,definition.Id).Definition.Hash());
        Assert.True(document.下書き版を照合(replacement));
        Assert.Same(replacement,document.競合した下書き);
        document.競合した下書きの版を採用(replacement);
        var reviewed=(SaveDraftRequest)method.Invoke(workspace,[document])!;
        Assert.Equal(document.定義.Hash(),service.SaveDraft(owner,reviewed).Definition.Hash());
    }

    [Fact]public void RecreatedUnpublishedDraftRejectsDiscardConfirmedForDifferentContent(){
        var root=Root();var owner=LocalOwnerIdentity.Capture().Account();
        var definition=Designer.EmptyManagedDatabase("pending","PendingDb");
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new HostService(store);
        var first=service.SaveDraft(owner,new(definition,0,0){DatabaseChange=new(null)});
        var confirmed=ManagementJson.Read<DraftKey>(ManagementJson.Element(first.DiscardKey()));
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.DiscardUnpublishedDatabase(owner,new(definition.Id,first.Revision))).Code);
        Assert.True(service.DiscardUnpublishedDatabase(owner,confirmed));
        var replacement=service.SaveDraft(owner,new(Designer.AddSchema(definition,"OtherWindow"),0,0){DatabaseChange=new(null)});
        Assert.Equal(first.Revision,replacement.Revision);
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.DiscardUnpublishedDatabase(owner,confirmed)).Code);
        Assert.Equal(replacement.Definition.Hash(),service.GetDraft(owner,definition.Id).Definition.Hash());
    }

    [Fact]
    public void DeletingPublishedImportPreservesTheUnpublishedDraftWithTheSameName(){
        var root=Root();
        var owner=LocalOwnerIdentity.Capture().Account();
        var imported=Designer.EmptyManagedDatabase("published-db","db") with{IsSqlImport=true};
        var other=imported with{Id="unpublished-db"};
        var path=Path.Combine(root,"drafts","db","db.cs");
        var marker=Path.Combine(root,"drafts","db.delete");
        string original;
        long revision;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new HostService(store)){
            NativeWorkflow.Publish(service,owner,imported);
            var published=service.GetDefinition(owner,imported.Id);
            store.SaveDraftFile(new(other,owner.Name,1,0,DateTimeOffset.UtcNow){DatabaseChange=new(null)},local:true);
            original=File.ReadAllText(path);
            var deletion=service.SaveDraft(owner,new(published.Definition,0,published.Version){DatabaseChange=new("db",Delete:true)});
            revision=deletion.Revision;
            Assert.Equal(original,File.ReadAllText(path));
            Assert.Equal(0,new FileInfo(marker).Length);
        }
        using(var store=new ManagementStore(root))
        using(var service=new HostService(store)){
            var pending=service.GetDraft(owner,imported.Id,revision);
            Assert.True(pending.DatabaseChange?.Delete);
            var cancelled=service.SaveDraft(owner,new(pending.Definition,revision,pending.BaseVersion){ClearDatabaseChange=true});
            Assert.Equal(0,cancelled.Revision);
            Assert.False(File.Exists(marker));
            Assert.Equal(original,File.ReadAllText(path));
            var deletion=service.SaveDraft(owner,new(pending.Definition,0,pending.BaseVersion){DatabaseChange=new("db",Delete:true)});
            var preview=service.Preview(owner,new(imported.Id,deletion.Revision));
            Assert.True(preview.CanApply);
            var applied=service.Apply(owner,Request(preview,true));
            Assert.True(applied.State==OperationState.Succeeded,applied.Error);
            Assert.False(File.Exists(marker));
            Assert.Equal(original,File.ReadAllText(path));
            Assert.Equal(other.Id,Assert.Single(service.UnpublishedDatabases(owner).Items).Definition.Id);
        }
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task PublicationBlockedByNullKeepsTheDraftAndThePublishedVersion(bool explicitExpression){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new HostService(store);
        var user=Admin(service);
        var original=NativeWorkflow.Database();
        var source=original.Source.Files[0];
        var nullable=original with{Source=original.Source with{Files=[source with{Text=source.Text.Replace("int Value","int? Value",StringComparison.Ordinal)}]}};
        NativeWorkflow.Publish(service,user,nullable);
        await service.CommitRowsAsync(user,new(original.Database,1,Guid.NewGuid(),[
            new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,Value=(int?)null}))
        ]));

        if(explicitExpression){original=original with{Migration=new(1,[new("Rows","Rows",[new("Value","Value","row.Value")],[])],[])};}
        var draft=service.SaveDraft(user,new(original,1,1));
        var preview=service.Preview(user,new(original.Id,draft.Revision));
        Assert.True(preview.CanApply,string.Join("\n",preview.Diagnostics.Select(item=>item.Message)));
        var failed=service.Apply(user,Request(preview,true));
        Assert.Equal(OperationState.Failed,failed.State);
        Assert.Contains("NULL が残っているため公開できません: Rows.Value",failed.Error);
        Assert.Equal(1,service.GetDefinition(user,original.Id).Version);
        Assert.Equal(draft.Revision,service.GetDraft(user,original.Id).Revision);
        Assert.Equal(original.Source.Hash(),service.GetDraft(user,original.Id).Definition.Source.Hash());
        var row=Assert.Single((await service.ReadRowsAsync(user,new(original.Database,"Rows"))).Rows);
        Assert.Equal(JsonValueKind.Null,row.Values.GetProperty("value").ValueKind);
    }

    [Fact]
    public void DeletingLastDatabaseRemovesAllItsGenerationsBeforeRecreatingIt(){
        var root=Root();
        var owner=LocalOwnerIdentity.Capture().Account();
        var original=Designer.EmptyManagedDatabase("db-"+Guid.NewGuid().ToString("N"),"SameName");
        var replacement=Designer.EmptyManagedDatabase("db-"+Guid.NewGuid().ToString("N"),"SameName");
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new HostService(store)){
            DefinitionVersion Publish(Definition definition,long basis){
                var saved=service.SaveDraft(owner,new(definition,0,basis){DatabaseChange=basis==0?new(null):null});
                var preview=service.Preview(owner,new(definition.Id,saved.Revision));
                var result=service.Apply(owner,Request(preview));
                Assert.True(result.State==OperationState.Succeeded,result.Error);
                return service.GetDefinition(owner,definition.Id);
            }
            var firstPath=Publish(original,0).StoragePath;
            var second=Publish(Designer.AddSchema(original,"Added"),1);
            var deletion=service.SaveDraft(owner,new(second.Definition,0,2){DatabaseChange=new("SameName",Delete:true)});
            var preview=service.Preview(owner,new(original.Id,deletion.Revision));
            var blocked=Request(preview,true);
            var unrelated=Path.Combine(root,"generations","SameName","keep.txt");
            service.PublicationCheckpoint=(stage,id)=>{
                if(stage=="Prepared"&&id==blocked.OperationId){File.WriteAllText(unrelated,"keep");}
            };
            var failure=service.Apply(owner,blocked);
            Assert.Equal(OperationState.Failed,failure.State);
            Assert.Contains(unrelated,failure.Error);
            Assert.Equal("keep",File.ReadAllText(unrelated));
            Assert.Contains(service.Databases(owner).Items,item=>item.DefinitionId==original.Id);
            Assert.True(File.Exists(Path.Combine(failure.BackupPath!,"database","definition-version.json")));
            File.Delete(unrelated);

            var interrupted=Request(preview,true);
            service.PublicationCheckpoint=(stage,id)=>{
                if(stage=="DeletionStaged"&&id==interrupted.OperationId){throw new IOException("interrupted before commit");}
            };
            Assert.Equal(OperationState.Failed,service.Apply(owner,interrupted).State);
            Assert.Contains(service.Databases(owner).Items,item=>item.DefinitionId==original.Id);
            Assert.True(Directory.Exists(Path.Combine(root,firstPath)));
            Assert.True(Directory.Exists(Path.Combine(root,second.StoragePath)));

            var deleted=service.Apply(owner,Request(preview,true));
            Assert.True(deleted.State==OperationState.Succeeded,deleted.Error);
            Assert.True(File.Exists(Path.Combine(deleted.BackupPath!,"database","definition-version.json")));
            Assert.DoesNotContain(service.Databases(owner).Items,item=>!item.IsSystem);
            Assert.False(Directory.Exists(Path.Combine(root,firstPath)));
            Assert.False(Directory.Exists(Path.Combine(root,second.StoragePath)));
            Assert.Empty(Directory.EnumerateDirectories(Path.Combine(root,"generations")));
            Assert.Equal(1,Publish(replacement,0).Version);
        }
        using(var store=new ManagementStore(root))
        using(var service=new HostService(store)){
            var published=service.GetDefinition(owner,replacement.Id);
            Assert.Equal(1,published.Version);
            Assert.Equal(replacement.Id,Assert.Single(service.Databases(owner).Items,item=>item.Name=="SameName").DefinitionId);
        }
    }

    [Fact]
    public async Task DeletingDatabasePreservesAnUnpublishedGenerationAndAllowsSameNameRecreation(){
        var root=Root();
        var definition=NativeWorkflow.Database();
        var generation=Path.Combine(root,"generations","Native","v000001");
        var pending=Path.Combine(Path.GetDirectoryName(generation)!,".pending-"+Guid.NewGuid().ToString("N"));
        var pendingManifest=Path.Combine(pending,"manifest.json");
        string unpublished;
        ApplyRequest committed;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new HostService(store)){
            var admin=Admin(service);
            NativeWorkflow.Publish(service,admin,definition);
            var manifest=JsonSerializer.Deserialize<ArtifactManifest>(File.ReadAllText(Path.Combine(generation,"manifest.json")),ManagementJson.Options)!;
            unpublished=JsonSerializer.Serialize(manifest with{Definition=manifest.Definition with{Id="unpublished-db"}},ManagementJson.Options);
            Directory.CreateDirectory(pending);
            File.WriteAllText(pendingManifest,unpublished);

            var draft=service.SaveDraft(admin,new(definition,0,1){DatabaseChange=new("Native",Delete:true)});
            var preview=service.Preview(admin,new(definition.Id,draft.Revision));
            var interrupted=Request(preview,true) with{SkipDatabaseBackup=true};
            service.PublicationCheckpoint=(stage,id)=>{
                if(stage!="DeletionStaged"||id!=interrupted.OperationId){return;}
                Assert.False(Directory.Exists(generation));
                Assert.Equal(unpublished,File.ReadAllText(pendingManifest));
                throw new IOException("interrupted before commit");
            };
            var rolledBack=service.Apply(admin,interrupted);
            Assert.Equal(OperationState.Failed,rolledBack.State);
            Assert.Contains("interrupted before commit",rolledBack.Error);
            Assert.True(Directory.Exists(generation));
            Assert.Equal(definition.Id,store.FindDatabase("Native")!.Definition.Id);

            committed=Request(preview,true) with{SkipDatabaseBackup=true};
            service.PublicationCheckpoint=(stage,id)=>{
                if(stage=="DeletionCommitted"&&id==committed.OperationId){throw new IOException("interrupted after commit");}
            };
            var stopped=service.Apply(admin,committed);
            Assert.Equal(OperationState.Failed,stopped.State);
            Assert.Contains("interrupted after commit",stopped.Error);
            Assert.False(Directory.Exists(generation));
            Assert.Equal(unpublished,File.ReadAllText(pendingManifest));
        }
        using(var store=new ManagementStore(root))
        using(var service=new HostService(store)){
            var admin=Admin(service);
            Assert.Equal(OperationState.Succeeded,service.GetOperation(admin,committed.OperationId).State);
            Assert.DoesNotContain(service.Databases(admin).Items,item=>item.Name=="Native");
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(root,"removed-generations")));
            Assert.Equal(unpublished,File.ReadAllText(pendingManifest));
            var diagnostic=Assert.Single((await service.ReadRowsAsync(admin,new("system","StorageStatus"))).Rows).Values;
            Assert.Contains(Path.GetFileName(pending),diagnostic.ToString());

            var recreated=definition with{Id="recreated-db"};
            NativeWorkflow.Publish(service,admin,recreated);
            Assert.Equal(recreated.Id,store.FindDatabase("Native")!.Definition.Id);
            Assert.True(Directory.Exists(generation));
            Assert.Equal(unpublished,File.ReadAllText(pendingManifest));
        }
    }

    [Fact]
    public void ReopeningRestoresStagedGenerationBeforeTheDeletionCommits(){
        var root=Root();
        var definition=NativeWorkflow.Database();
        string generation;
        string pending;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123")){
            using(var service=new HostService(store)){
                NativeWorkflow.Publish(service,Admin(service),definition);
            }
            var published=store.FindDatabase("Native")!;
            generation=Path.Combine(root,published.StoragePath);
            pending=Path.Combine(Path.GetDirectoryName(generation)!,".pending-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(pending);
            var paths=store.CheckDatabaseDeletionPlacements(published);
            store.StageDatabaseGenerationRemoval(new(Guid.NewGuid(),definition.Id,paths));
            Assert.False(Directory.Exists(generation));
            Assert.True(Directory.Exists(pending));
        }
        using(var store=new ManagementStore(root))
        using(var service=new HostService(store)){
            Assert.Equal(definition.Id,store.FindDatabase("Native")!.Definition.Id);
            Assert.True(File.Exists(Path.Combine(generation,"manifest.json")));
            Assert.True(Directory.Exists(pending));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(root,"removed-generations")));
        }
    }

    [Fact]
    public void ReopeningCompletesGenerationRemovalAfterTheDeletionCommits(){
        var root=Root();
        var definition=NativeWorkflow.Database();
        ApplyRequest request;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new HostService(store)){
            var admin=Admin(service);
            NativeWorkflow.Publish(service,admin,definition);
            var draft=service.SaveDraft(admin,new(definition,0,1){DatabaseChange=new("Native",Delete:true)});
            request=Request(service.Preview(admin,new(definition.Id,draft.Revision)),true);
            service.PublicationCheckpoint=(stage,id)=>{
                if(stage=="DeletionCommitted"&&id==request.OperationId){throw new IOException("interrupted after commit");}
            };
            Assert.Equal(OperationState.Failed,service.Apply(admin,request).State);
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(root,"generations","Native")));
            Assert.Single(Directory.EnumerateDirectories(Path.Combine(root,"removed-generations")));
        }
        var backup=Path.Combine(root,"backups",request.OperationId.ToString("N"));
        var heldBackup=Path.Combine(root,"held-backup");
        Directory.Move(backup,heldBackup);
        using(var store=new ManagementStore(root))
        using(var service=new HostService(store)){
            Assert.Equal(OperationState.Failed,service.GetOperation(Admin(service),request.OperationId).State);
            Assert.Single(Directory.EnumerateDirectories(Path.Combine(root,"removed-generations")));
        }
        Directory.Move(heldBackup,backup);
        using(var store=new ManagementStore(root))
        using(var service=new HostService(store)){
            var admin=Admin(service);
            var operation=service.GetOperation(admin,request.OperationId);
            Assert.Equal(OperationState.Succeeded,operation.State);
            Assert.True(File.Exists(Path.Combine(operation.BackupPath!,"database","definition-version.json")));
            Assert.DoesNotContain(service.Databases(admin).Items,item=>!item.IsSystem);
            Assert.Empty(Directory.EnumerateDirectories(Path.Combine(root,"generations")));
            Assert.Empty(Directory.EnumerateDirectories(Path.Combine(root,"removed-generations")));
        }
    }

    [Fact]
    public async Task ReopenedTableRenameMovesSavedRowsAndKeepsTheCopyEmpty(){
        var root=Root();
        var owner=LocalOwnerIdentity.Capture().Account();
        var definition=Designer.EmptyManagedDatabase("db-"+Guid.NewGuid().ToString("N"),"db0");
        definition=Designer.Apply(definition,new("Parent","",[new("Id","int",true)],[]));
        definition=Designer.Apply(definition,new("Child","",[new("Id","int",true),new("ParentId","int",false)],[]));
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new HostService(store){UseSdkBuilds=true}){
            var saved=service.SaveDraft(owner,new(definition,0,0){DatabaseChange=new(null)});
            var first=service.Preview(owner,new(definition.Id,saved.Revision));
            Assert.True(first.CanApply,string.Join("\n",first.Diagnostics.Select(item=>item.Message)));
            Assert.Equal(OperationState.Succeeded,service.Apply(owner,Request(first) with{BundleHash=first.BundleHash}).State);
            await service.CommitRowsAsync(owner,new("db0",1,Guid.NewGuid(),[
                new("Parent",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1})),
                new("Child",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=2,ParentId=1}))]));
            var published=service.GetDefinition(owner,definition.Id).Definition with{Migration=null};
            var child=Designer.Read(published,"Child");
            var draft=Designer.Apply(published,child with{Name="Child0",ForeignKeys=[new("FK_Child_Parent","Parent",["ParentId"],["Id"])]});
            draft=Designer.CopyTable(draft,"Child0","Child1");
            draft=Designer.CopyTable(draft,"Parent","Parent_Copy");
            var parentCopy=Designer.Read(draft,"Parent_Copy");
            Assert.False(parentCopy.UsesRelation);
            draft=Designer.Apply(draft,parentCopy with{UsesRelation=true});
            service.SaveDraft(owner,new(draft,0,1));
        }
        using(var store=new ManagementStore(root))
        using(var service=new HostService(store){UseSdkBuilds=true}){
            var draft=service.GetDraft(owner,definition.Id);
            Assert.True(Designer.Read(draft.Definition,"Parent_Copy").UsesRelation);
            var before=service.GetDefinition(owner,definition.Id);
            Assert.Equal(1,before.Version);
            Assert.DoesNotContain("Parent_Copy",Designer.Tables(before.Definition));
            Assert.False(Designer.Read(before.Definition,"Parent").UsesRelation);
            Assert.Equal(1,Assert.Single((await service.ReadRowsAsync(owner,new("db0","Parent"))).Rows).Values.GetProperty("id").GetInt32());
            // 再起動後に関係を編集しても、移行元は公開版の Child のままにする。
            var child=Designer.Read(draft.Definition,"Child0");
            var changed=Designer.Apply(draft.Definition,child with{ForeignKeys=[child.ForeignKeys.Single() with{Name="FK_Child0_Parent"}]});
            var saved=service.SaveDraft(owner,new(changed,draft.Revision,1));
            var preview=service.Preview(owner,new(definition.Id,saved.Revision));
            Assert.True(preview.CanApply,string.Join("\n",preview.Diagnostics.Select(item=>item.Message)));
            Assert.Contains(preview.Changes,change=>change.Contains("Child → Child0",StringComparison.Ordinal));
            Assert.Equal(OperationState.Succeeded,service.Apply(owner,Request(preview) with{BundleHash=preview.BundleHash}).State);
            var rows=await service.ReadRowsAsync(owner,new("db0","Child0"));
            Assert.Equal(2,Assert.Single(rows.Rows).Values.GetProperty("id").GetInt32());
            Assert.Empty((await service.ReadRowsAsync(owner,new("db0","Child1"))).Rows);
            var after=service.GetDefinition(owner,definition.Id);
            Assert.Equal(2,after.Version);
            Assert.False(Designer.Read(after.Definition,"Parent").UsesRelation);
            Assert.True(Designer.Read(after.Definition,"Parent_Copy").UsesRelation);
            Assert.Equal(1,Assert.Single((await service.ReadRowsAsync(owner,new("db0","Parent"))).Rows).Values.GetProperty("id").GetInt32());
            Assert.Empty((await service.ReadRowsAsync(owner,new("db0","Parent_Copy"))).Rows);
        }
    }

    [Fact]
    public void PlainDatabaseDraftAndDeletionMarkerRestoreThePendingRenameAfterRestart(){
        var root=Root();
        var owner=LocalOwnerIdentity.Capture().Account();
        var definition=Designer.EmptyManagedDatabase("db-"+Guid.NewGuid().ToString("N"),"OriginalDb");
        var draftFile=Path.Combine(root,"drafts","OriginalDb","OriginalDb.cs");
        var marker=Path.Combine(root,"drafts","OriginalDb.delete");
        var pending=Designer.EmptyManagedDatabase("db-"+Guid.NewGuid().ToString("N"),"PendingDb") with{IsSqlImport=true};
        string source;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new HostService(store){UseSdkBuilds=true}){
            var saved=service.SaveDraft(owner,new(definition,0,0){DatabaseChange=new(null)});
            var preview=service.Preview(owner,new(definition.Id,saved.Revision));
            var applied=service.Apply(owner,Request(preview) with{BundleHash=preview.BundleHash});
            Assert.Equal(OperationState.Succeeded,applied.State);
            var published=service.GetDefinition(owner,definition.Id);
            Assert.Equal(published.Definition.Source.Files[0].Text,File.ReadAllText(service.ManagedSourcePath(owner,definition.Id)));
            Assert.Empty(service.Drafts(owner).Items);
            Assert.False(service.EndManagedSourceEditing(owner,definition.Id));
            var deletion=service.SaveDraft(owner,new(published.Definition,0,1){DatabaseChange=new("OriginalDb",Delete:true)});
            Assert.Equal(0,new FileInfo(marker).Length);
            Assert.False(File.Exists(draftFile));
            var cancelled=service.SaveDraft(owner,new(published.Definition,deletion.Revision,1){ClearDatabaseChange=true});
            Assert.Null(service.FindDraft(owner,definition.Id));
            Assert.False(File.Exists(marker));
            var renamed=service.SaveDraft(owner,new(published.Definition,cancelled.Revision,1){DatabaseChange=new("OriginalDb","RenamedDb")});
            source=File.ReadAllText(draftFile);
            Assert.StartsWith("namespace RenamedDb",source);
            service.SaveDraft(owner,new(renamed.Definition,renamed.Revision,1){
                DatabaseChange=new("OriginalDb",Delete:true){NameBeforeDeletion="RenamedDb"}
            });
            Assert.Equal(source,File.ReadAllText(draftFile));
            service.SaveExternalImportDraft(owner,pending);
            Assert.StartsWith("// Seamless draft: ",File.ReadAllText(Path.Combine(root,"drafts","PendingDb","PendingDb.cs")));
        }
        using(var store=new ManagementStore(root))
        using(var service=new HostService(store)){
            Assert.True(service.Databases(owner).Items.Single(item=>item.Name=="OriginalDb").DeletionPending);
            var deleted=service.GetDraft(owner,definition.Id);
            Assert.True(deleted.DatabaseChange?.Delete);
            Assert.Equal("RenamedDb",deleted.DatabaseChange!.NameBeforeDeletion);
            var restored=service.SaveDraft(owner,new(deleted.Definition,deleted.Revision,1){DatabaseChange=new("OriginalDb","RenamedDb")});
            Assert.False(File.Exists(marker));
            Assert.Equal(source,File.ReadAllText(draftFile));
            Assert.Equal("RenamedDb",restored.DatabaseChange?.NewName);
            var unopened=Assert.Single(service.UnpublishedDatabases(owner).Items);
            Assert.Throws<ManagementException>(()=>service.DiscardUnpublishedDatabase(owner,new(unopened.Definition.Id,0)));
            Assert.True(service.DiscardUnpublishedDatabase(owner,service.GetDraft(owner,unopened.Definition.Id,unopened.Revision).DiscardKey()));
            Assert.False(File.Exists(Path.Combine(root,"drafts","PendingDb","PendingDb.cs")));
            Assert.Empty(service.UnpublishedDatabases(owner).Items);
            Assert.True(service.DiscardUnpublishedDatabase(owner,new(unopened.Definition.Id,0)));
            var next=Designer.EmptyManagedDatabase("replacement","PendingDb");
            Assert.Equal(next.Id,service.SaveDraft(owner,new(next,0,0){DatabaseChange=new(null)}).Definition.Id);
        }
    }

    [Fact]
    public void MissingPublishedEntryDoesNotReserveItsNameAndAnUnpublishedRenameMovesItsFile(){
        var root=Root();
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new HostService(store);
        var owner=LocalOwnerIdentity.Capture().Account();
        var old=Designer.EmptyManagedDatabase("old","db0");
        store.Write(()=>store.Put("active",old.Id,new DefinitionVersion(old,1,owner.Name,DateTimeOffset.UtcNow,
            StoragePath:Path.Combine("generations","db0","v000001"))));
        var fresh=Designer.EmptyManagedDatabase("fresh","db0");
        var saved=service.SaveDraft(owner,new(fresh,0,0){DatabaseChange=new(null)});
        Assert.NotNull(service.GetDraft(owner,fresh.Id));
        Assert.Null(store.FindDatabase("db0"));
        var renamed=Designer.PrepareManagedDatabase(fresh,"db00") with{Database="db00"};
        var final=service.SaveDraft(owner,new(renamed,saved.Revision,0));
        Assert.False(Directory.Exists(Path.Combine(root,"drafts","db0")));
        Assert.Equal(Path.Combine(root,"drafts","db00","db00.cs"),Assert.Single(Directory.GetFiles(Path.Combine(root,"drafts","db00"))));
        Assert.Equal(fresh.Id,final.Definition.Id);
    }

    [Fact]
    public void PublishedDraftStaysAtTheSamePathUntilExternalEditingEnds(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"external-editor-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store);
        var owner=LocalOwnerIdentity.Capture().Account();
        var definition=NativeWorkflow.Database();
        NativeWorkflow.Publish(service,owner,definition);
        Assert.Null(service.FindDraft(owner,definition.Id));
        var path=service.ManagedSourcePath(owner,definition.Id);
        var original=service.GetDraft(owner,definition.Id).Definition.Source.Files[0].Text;
        File.AppendAllText(path,"\n// first save\n");
        var draft=service.GetDraft(owner,definition.Id);
        var preview=service.Preview(owner,new(definition.Id,draft.Revision));
        Assert.True(preview.CanApply,string.Join("\n",preview.Diagnostics.Select(item=>item.Message)));
        var applied=service.Apply(owner,new(definition.Id,draft.Revision,preview.Token,Guid.NewGuid()));
        Assert.Equal(OperationState.Succeeded,applied.State);
        Assert.Equal(2,service.GetDraft(owner,definition.Id).BaseVersion);
        Assert.Equal(original+"\n// first save\n",service.GetDraft(owner,definition.Id).Definition.Source.Files[0].Text);
        File.AppendAllText(path,"// second save\n");
        Assert.Contains("// second save",service.GetDraft(owner,definition.Id).Definition.Source.Files[0].Text);
        File.WriteAllText(path,File.ReadLines(path).First()+"\n"+original+"\n// first save\n");
        Assert.False(service.EndManagedSourceEditing(owner,definition.Id));
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
        Assert.False(Directory.Exists(Path.Combine(root,"editor-sources")));
    }

    [Fact]public void QueryRenameHistoryIsPrivateToTheDraftAndClearsOnPublication(){
        var root=Root();
        var original=Designer.ApplyQuery(Designer.Empty("query-draft","QueryDraft"),new("ById","",DatabaseQueryKind.ScalarFunction,[],[new("id","int")],"int","return default;"));
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new HostService(store)){
            var owner=Admin(service);
            NativeWorkflow.Publish(service,owner,original);
            var edited=Designer.ApplyQuery(Designer.RemoveQuery(original,"ById"),new("ByKey","",DatabaseQueryKind.ScalarFunction,[],[new("key","long")],"int","return default;"));
            var state=new Seamless.Management.Components.文書状態(new("db:query-draft","QueryDraft","query-draft",1,"",false),
                service.GetDefinition(owner,original.Id),null);
            state.定義=edited;
            state.問い合わせ改名を記録("ById","ByKey");
            var current=Assert.Single(state.オブジェクト);
            state.問い合わせ列の改名を記録(current,true,"id","key");
            var saved=service.SaveDraft(owner,new(edited,1,1,1){QueryRenames=state.保管する問い合わせ改名});
            Assert.Equal(2,saved.QueryRenames!.Length);
            Assert.Equal(1,service.GetDefinition(owner,original.Id).Version);
        }
        using(var store=new ManagementStore(root))
        using(var service=new HostService(store)){
            var owner=Admin(service);
            var draft=service.FindDraft(owner,original.Id)!;
            var published=service.GetDefinition(owner,original.Id);
            var state=new Seamless.Management.Components.文書状態(new("db:query-draft","QueryDraft","query-draft",1,"",false),published,draft);
            var current=Assert.Single(state.オブジェクト);
            Assert.Equal("ById",state.公開時の項目(current)?.Name);
            Assert.Equal("id",state.公開時の問い合わせ列(current,true,"key"));
            Assert.Empty(state.削除したオブジェクト());
            var preview=service.Preview(owner,new(original.Id,draft.Revision));
            Assert.True(preview.CanApply);
            Assert.Equal(OperationState.Succeeded,service.Apply(owner,Request(preview)).State);
            Assert.Null(service.FindDraft(owner,original.Id)?.QueryRenames);
        }
    }

    [Fact]public void ReopenedTreeUsesThePublishedNameForRenamedAndDeletedTablesUntilApply(){
        var published=Designer.Empty("db","DraftTree");
        published=Designer.Apply(published,new("First","",[new("Id","int",true)],[]));
        published=Designer.Apply(published,new("Second","",[new("Id","int",true)],[])) with{Migration=null};
        var renamed=Designer.Apply(published,Designer.Read(published,"First") with{Name="Renamed",OriginalPath="First"});
        var edited=Designer.Remove(renamed,"Second");
        var document=new Seamless.Management.Components.文書状態(new("db:db","DraftTree","db",1,"",false),
            new(published,1,"owner",DateTimeOffset.UtcNow),new(edited,"owner",1,1,DateTimeOffset.UtcNow));
        var row=Assert.Single(document.オブジェクト);
        Assert.Equal("First",document.公開時の項目(row)?.Name);
        Assert.Equal("Second",Assert.Single(document.削除したオブジェクト()).Name);
        document.公開完了(2);
        Assert.Equal("Renamed",document.公開時の項目(row)?.Name);
        Assert.Empty(document.削除したオブジェクト());
    }

    [Fact]public async Task PrivateNewDatabaseDraftSurvivesRestartAndPublishesItsFirstTableTogether(){
        var root=Root();
        var definition=NativeWorkflow.Database();
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new HostService(store)){
            var user=Admin(service);
            service.ChangeUser(user,new("other","TestPassword-123",[new("*",ManagementPermission.All)]));
            var other=service.Authenticate(service.Login(new("other","TestPassword-123")).Token);
            var draft=service.SaveDraft(user,new(definition,0,0,0){DatabaseChange=new(null)});
            Assert.Equal(0,draft.BaseVersion);
            Assert.Empty(service.UnpublishedDatabases(other).Items);
            Assert.DoesNotContain(service.Databases(user).Items,item=>!item.IsSystem);
            Assert.False(Directory.Exists(Path.Combine(root,"generations")));
        }
        using(var store=new ManagementStore(root))
        using(var service=new HostService(store)){
            var user=Admin(service);
            Assert.Equal(definition.Id,Assert.Single(service.UnpublishedDatabases(user).Items).Definition.Id);
            var draft=service.GetDraft(user,definition.Id);
            var preview=service.Preview(user,new(definition.Id,draft.Revision));
            Assert.True(preview.CanApply);
            Assert.Equal(definition.Source.Files.Select(file=>new SourceFileChange(file.Path,null,file.Text)),preview.SourceChanges);
            Assert.DoesNotContain(preview.Changes,change=>change.Contains(definition.Source.Files[0].Text,StringComparison.Ordinal));
            var request=Request(preview);
            var applied=service.Apply(user,request);
            Assert.Equal(OperationState.Succeeded,applied.State);
            Assert.Equal(1,applied.PublishedVersion);
            Assert.Equal(applied,service.Apply(user,request));
            Assert.Empty(service.UnpublishedDatabases(user).Items);
            Assert.Equal(1,(await service.ReadRowsAsync(user,new("Native","Rows"))).Version);
        }
    }

    [Fact]public async Task RenameAndSchemaPublishAtomicallyAndKeepTheDraftAfterFailure(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new HostService(store);var user=Admin(service);
        var definition=NativeWorkflow.Database();
        NativeWorkflow.Publish(service,user,definition);
        await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,Value=42}))]));
        service.ChangeUser(user,new("reader","TestPassword-123",[new("Native",ManagementPermission.View|ManagementPermission.ReadRows)]));
        var source=definition.Source with{Revision="2",Files=definition.Source.Files.Select(file=>file with{
            Text=file.Text.Replace("public Table<Keys.Row,Tables.Row> Rows=>","public Table<Keys.Row,Tables.Row> Other=>this.Table<Keys.Row,Tables.Row>(row=>new(row.Id)); public Table<Keys.Row,Tables.Row> Rows=>",StringComparison.Ordinal)
        }).ToArray()};
        var draft=service.SaveDraft(user,new(definition with{Source=source},1,1,1){DatabaseChange=new("Native","Renamed")});
        var preview=service.Preview(user,new(definition.Id,draft.Revision));Assert.True(preview.CanApply);
        Assert.Contains(preview.Changes,change=>change.Contains("Native → Renamed",StringComparison.Ordinal));
        var changedSource=Assert.Single(preview.SourceChanges);
        Assert.Equal(definition.Source.Files.Single(file=>file.Path==changedSource.Path).Text,changedSource.Before);
        Assert.Equal(source.Files.Single(file=>file.Path==changedSource.Path).Text,changedSource.After);
        Assert.Equal("Native",Assert.Single(service.Databases(user).Items,item=>!item.IsSystem).Name);
        service.RenameCheckpoint=()=>throw new IOException("publication interrupted");
        var failed=service.Apply(user,Request(preview));
        Assert.Equal(OperationState.Failed,failed.State);
        Assert.Null(failed.PublishedVersion);
        Assert.Equal("Native",Assert.Single(service.Databases(user).Items,item=>!item.IsSystem).Name);
        Assert.Equal(1,service.GetDefinition(user,definition.Id).Version);
        Assert.Equal("Renamed",service.GetDraft(user,definition.Id).DatabaseChange?.NewName);
        service.RenameCheckpoint=null;
        Assert.Equal(OperationState.Succeeded,service.Apply(user,Request(preview)).State);
        var reader=service.Authenticate(service.Login(new("reader","TestPassword-123")).Token);
        Assert.Equal("Renamed",Assert.Single(service.Databases(reader).Items,item=>!item.IsSystem).Name);
        Assert.Equal(42,Assert.Single((await service.ReadRowsAsync(reader,new("Renamed","Rows"))).Rows).Values.GetProperty("value").GetInt32());
        Assert.Empty((await service.ReadRowsAsync(reader,new("Renamed","Other"))).Rows);
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task DeletingWithoutBackupRequiresConfirmationAndRemovesTheDatabase(bool interrupted){
        var root=Root();
        var definition=NativeWorkflow.Database();
        ApplyRequest request;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new HostService(store)){
            var admin=Admin(service);
            NativeWorkflow.Publish(service,admin,definition);
            await service.CommitRowsAsync(admin,new("Native",1,Guid.NewGuid(),[
                new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,Value=81}))
            ]));
            var ordinaryDraft=service.SaveDraft(admin,new(definition,0,1));
            var ordinaryPreview=service.Preview(admin,new(definition.Id,ordinaryDraft.Revision));
            Assert.Equal("InvalidRequest",Assert.Throws<ManagementException>(()=>service.Apply(admin,
                Request(ordinaryPreview,true) with{SkipDatabaseBackup=true})).Code);

            var draft=service.SaveDraft(admin,new(definition,ordinaryDraft.Revision,1){DatabaseChange=new("Native",Delete:true)});
            var preview=service.Preview(admin,new(definition.Id,draft.Revision));
            var unconfirmed=Request(preview) with{SkipDatabaseBackup=true};
            Assert.Equal("BackupRequired",Assert.Throws<ManagementException>(()=>service.Apply(admin,unconfirmed)).Code);
            Assert.NotNull(store.FindDatabase("Native"));
            request=Request(preview,true) with{SkipDatabaseBackup=true};
            if(interrupted){
                service.PublicationCheckpoint=(stage,id)=>{
                    if(stage=="DeletionCommitted"&&id==request.OperationId){throw new IOException("interrupted after commit");}
                };
            }
            var deletion=service.Apply(admin,request);
            Assert.Equal(interrupted?OperationState.Failed:OperationState.Succeeded,deletion.State);
            Assert.Null(deletion.BackupPath);
            Assert.False(Directory.Exists(Path.Combine(root,"backups",request.OperationId.ToString("N"))));
        }
        using(var store=new ManagementStore(root))
        using(var service=new HostService(store)){
            var admin=Admin(service);
            Assert.Null(store.FindDatabase("Native"));
            Assert.False(Directory.Exists(Path.Combine(root,"removed-generations",request.OperationId.ToString("N"))));
            var result=service.GetOperation(admin,request.OperationId);
            Assert.Equal(OperationState.Succeeded,result.State);
            Assert.Equal(result,service.Apply(admin,request));
            Assert.Empty(service.RecoveryGuide(admin,RecoveryScenario.RestoreFromBackup).Backups);
        }
        Assert.Equal("NotFound",Assert.Throws<ManagementException>(()=>RestoreDeletedDatabase.Run(root,request.OperationId,CancellationToken.None)).Code);
    }

    [Fact]public async Task DeletionRequiresConfirmationAndACompleteBackupAndCanBeRestored(){
        var root=Root();var definition=NativeWorkflow.Database();Guid deletion;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new HostService(store)){
            var admin=Admin(service);NativeWorkflow.Publish(service,admin,definition);
            await service.CommitRowsAsync(admin,new("Native",1,Guid.NewGuid(),[new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,Value=81}))]));
            service.ChangeUser(admin,new("operator","TestPassword-123",[new("Native",ManagementPermission.All)]));
            var user=service.Authenticate(service.Login(new("operator","TestPassword-123")).Token);
            var draft=service.SaveDraft(user,new(definition,0,1,1){DatabaseChange=new("Native",Delete:true)});
            draft=service.SaveDraft(user,new(definition,draft.Revision,1));
            Assert.True(draft.DatabaseChange?.Delete);
            draft=service.SaveDraft(user,new(definition,draft.Revision,1){ClearDatabaseChange=true});
            Assert.Null(draft.DatabaseChange);
            draft=service.SaveDraft(user,new(definition,draft.Revision,1){DatabaseChange=new("Native",Delete:true)});
            var preview=service.Preview(user,new(definition.Id,draft.Revision));
            Assert.True(preview.CanApply);Assert.True(preview.RequiresBackup);
            Assert.Equal("BackupRequired",Assert.Throws<ManagementException>(()=>service.Apply(user,Request(preview))).Code);
            var blocked=Request(preview,true);
            Directory.CreateDirectory(Path.Combine(root,"backups",blocked.OperationId.ToString("N")));
            Assert.Equal(OperationState.Failed,service.Apply(user,blocked).State);
            Assert.NotNull(store.FindDatabase("Native"));
            var request=Request(preview,true);deletion=request.OperationId;
            var deleted=service.Apply(user,request);
            Assert.Equal(OperationState.Succeeded,deleted.State);
            var refreshedUser=service.Authenticate(service.Login(new("operator","TestPassword-123")).Token);
            Assert.Empty(refreshedUser.Grants);
            Assert.Equal(deleted,service.Apply(refreshedUser,request));
            Assert.Equal(deleted,service.GetOperation(refreshedUser,deletion));
            Assert.True(File.Exists(Path.Combine(deleted.BackupPath!,"database","definition-version.json")));
            var backup=Assert.Single(service.RecoveryGuide(admin,RecoveryScenario.RestoreFromBackup).Backups);
            Assert.Equal(new RecoveryBackupLocation("Native",deleted.StartedAt,deleted.BackupPath!),backup);
            Assert.Throws<ManagementException>(()=>service.RecoveryGuide(refreshedUser,RecoveryScenario.RestoreFromBackup));
            Assert.DoesNotContain(service.Databases(user).Items,item=>!item.IsSystem);
            Assert.Empty(service.UnpublishedDatabases(user).Items);
        }
        var restored=RestoreDeletedDatabase.Run(root,deletion,CancellationToken.None);
        Assert.Equal(definition.Id,restored.Definition.Id);Assert.Equal(2,restored.Version);
        using(var store=new ManagementStore(root))
        using(var service=new HostService(store)){
            Assert.Single(service.RecoveryGuide(Admin(service),RecoveryScenario.RestoreFromBackup).Backups);
            var user=service.Authenticate(service.Login(new("operator","TestPassword-123")).Token);
            var page=await service.ReadRowsAsync(user,new("Native","Rows"));
            Assert.Equal(81,Assert.Single(page.Rows).Values.GetProperty("value").GetInt32());
        }
    }
}
