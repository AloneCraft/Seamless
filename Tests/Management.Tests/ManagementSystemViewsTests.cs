using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

[Collection(SourceBuildBudgetCollection.Name)]
public sealed class ManagementSystemViewsTests{
    [Fact]
    public async Task StorageStatusReportsWalCorruptionObservedWhenOpeningAPublishedDatabase(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"storage-wal-"+Guid.NewGuid().ToString("N"));
        string walSegment;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new global::Seamless.Management.Server.ManagementService(store)){
            var admin=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
            NativeWorkflow.Publish(service,admin,NativeWorkflow.Database());
            await service.CommitRowsAsync(admin,new("Native",1,Guid.NewGuid(),[
                new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=7,Value=35}))]));
            var row=Assert.Single((await service.ReadRowsAsync(admin,new("Native","Rows"))).Rows);
            Assert.Equal(35,row.Values.GetProperty("value").GetInt32());
            var version=service.GetDefinition(admin,"db");
            var directory=Path.Combine(root,version.StoragePath,"data","wal-v2");
            walSegment=Directory.EnumerateFiles(directory,"segment-*.wal").Order(StringComparer.Ordinal).First();
        }

        using(var file=new FileStream(walSegment,FileMode.Open,FileAccess.ReadWrite,FileShare.None)){
            Assert.True(file.Length>=4096);
            var original=file.ReadByte();
            Assert.InRange(original,0,255);
            file.Position=0;
            file.WriteByte((byte)(original^1));
        }
        var corrupted=File.ReadAllBytes(walSegment);
        using var reopened=new ManagementStore(root);
        using var reader=new global::Seamless.Management.Server.ManagementService(reopened);
        var actor=reader.Authenticate(reader.Login(new("admin","TestPassword-123")).Token);
        var error=await Assert.ThrowsAnyAsync<Exception>(()=>reader.ReadRowsAsync(actor,new("Native","Rows")));
        Assert.Contains("WAL segment format/catalog/CRC mismatch",error.GetBaseException().Message);
        var diagnostic=Assert.Single((await reader.ReadRowsAsync(actor,new("system","StorageStatus"))).Rows).Values;
        Assert.Equal("DB の読み取りでエラー",diagnostic.GetProperty("status").GetString());
        Assert.Contains("取引ログ (WAL) のヘッダーが不一致",diagnostic.GetProperty("reason").GetString());
        Assert.Contains("WAL segment format/catalog/CRC mismatch",diagnostic.GetProperty("reason").GetString());
        Assert.Equal(corrupted,File.ReadAllBytes(walSegment));
    }

    [Fact]
    public void PublishedRowCodecDistinguishesAnInvalidBooleanFromAnInvalidStringLength(){
        var boolean=true;
        var fixedBytes=global::Seamless.Execution.Codecs.CanonicalSerializer<bool>.Serialize(ref boolean).ToArray();
        Assert.True(global::Seamless.Execution.Codecs.CanonicalSerializer<bool>.Deserialize(fixedBytes));
        fixedBytes[^1]=2;
        Assert.Equal("Invalid Boolean.",Assert.Throws<InvalidDataException>(()=>
            global::Seamless.Execution.Codecs.CanonicalSerializer<bool>.Deserialize(fixedBytes)).Message);

        var value="A";
        var variableBytes=global::Seamless.Execution.Codecs.CanonicalSerializer<string>.Serialize(ref value).ToArray();
        Assert.Equal(value,global::Seamless.Execution.Codecs.CanonicalSerializer<string>.Deserialize(variableBytes));
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(variableBytes.AsSpan(variableBytes.Length-6,4),int.MaxValue);
        Assert.Equal("Invalid string length.",Assert.Throws<InvalidDataException>(()=>
            global::Seamless.Execution.Codecs.CanonicalSerializer<string>.Deserialize(variableBytes)).Message);
    }

    [Fact]
    public async Task StorageStatusReportsObservedFailuresWithoutRegisteringOrRepairingFolders(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"storage-status-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new global::Seamless.Management.Server.ManagementService(store);
        var admin=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        service.ChangeUser(admin,new("viewer","ViewerPassword-123",[new("Published",ManagementPermission.View)]));
        var viewer=service.Authenticate(service.Login(new("viewer","ViewerPassword-123")).Token);
        var folders=Path.Combine(root,"generations");
        Directory.CreateDirectory(Path.Combine(folders,"Empty"));
        var notes=Directory.CreateDirectory(Path.Combine(folders,"Notes"));
        File.WriteAllText(Path.Combine(notes.FullName,"readme.txt"),"retained");
        var mixed=Guid.NewGuid().ToString("N");
        var mixedPath=Directory.CreateDirectory(Path.Combine(folders,mixed)).FullName;
        var query=new Definition("sum","Native",DefinitionKind.Query,"Model.Query","Run",new("1",[new("query.cs","public class Query{}")],[]));
        File.WriteAllText(Path.Combine(mixedPath,"module.dll"),"module");
        File.WriteAllBytes(Path.Combine(mixedPath,"manifest.json"),System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new ArtifactManifest(query,new string('B',64),null),ManagementJson.Options));
        File.WriteAllText(Path.Combine(mixedPath,"keep.txt"),"keep");
        var unknown=Guid.NewGuid().ToString("N");
        var unknownPath=Directory.CreateDirectory(Path.Combine(folders,unknown)).FullName;
        File.WriteAllText(Path.Combine(unknownPath,"module.dll"),"keep");
        File.WriteAllText(Path.Combine(unknownPath,"manifest.json"),"{");
        var deleted=Generation("Deleted",hasWal:true);
        var incomplete=Generation("DeletedIncomplete",hasWal:false);
        var orphan=Generation("Unregistered",hasWal:true);
        var missingWal=Generation("Published",hasWal:false);
        var invalidStore=Generation("InvalidStore",hasWal:true);
        var invalidStoreJson=Path.Combine(root,invalidStore.StoragePath,"data","store-v2","store.json");
        File.WriteAllText(invalidStoreJson,"{");
        var missingManifest=Generation("MissingManifest",hasWal:true);
        File.Delete(Path.Combine(root,missingManifest.StoragePath,"manifest.json"));
        var operation=Guid.NewGuid().ToString("N");
        store.Write(()=>{
            store.Put("active",missingWal.Definition.Id,missingWal);
            store.Put("active",invalidStore.Definition.Id,invalidStore);
            store.Put("active",missingManifest.Definition.Id,missingManifest);
            store.AddHistory(admin.Name,deleted.Database,"DatabaseDeleted",deleted.Definition.Id,deleted.Version);
            store.Put("retiredDatabase",deleted.Definition.Id,operation);
            store.Put("deletedDatabase",operation,new DeletedDatabase(deleted,[],new()));
            var incompleteOperation=Guid.NewGuid().ToString("N");
            store.Put("retiredDatabase",incomplete.Definition.Id,incompleteOperation);
            store.Put("deletedDatabase",incompleteOperation,new DeletedDatabase(incomplete,[],new()));
        });
        var backup=Path.Combine(root,"backups",operation,"database");
        ManagementPlacement.SealData(backup);
        File.WriteAllBytes(Path.Combine(backup,"definition-version.json"),System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(deleted,ManagementJson.Options));

        Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(()=>service.ReadRowsAsync(viewer,new("system","StorageStatus")))).Code);
        var initial=await service.ReadRowsAsync(admin,new("system","StorageStatus",2));
        Assert.True(initial.HasMore);
        var next=await service.ReadRowsAsync(admin,new("system","StorageStatus",25){Cursor=initial.NextCursor});
        var rows=initial.Rows.Concat(next.Rows).ToDictionary(row=>row.Values.GetProperty("name").GetString()!,row=>row.Values);
        Assert.Equal("公開世代なし",Value(mixed,"status"));
        Assert.Contains("keep.txt",Value(mixed,"found"));
        Assert.Equal("保存先の読み取りエラー",Value(unknown,"status"));
        Assert.Equal("keep",File.ReadAllText(Path.Combine(unknownPath,"module.dll")));
        Assert.Equal("空フォルダー",Value("Empty","status"));
        Assert.Contains("中にファイルやサブフォルダーはありません",Value("Empty","reason"));
        Assert.Contains("空フォルダーを整理",Value("Empty","action"));
        Assert.Contains("readme.txt",Value("Notes","found"));
        Assert.Equal("公開世代なし",Value("Notes","status"));
        Assert.Equal("削除済み・データ残存",Value("Deleted","status"));
        Assert.Contains("削除確定 v1",Value("Deleted","found"));
        Assert.Contains("restore-deleted-database",Value("Deleted","found"));
        Assert.Contains(operation,Value("Deleted","found"));
        Assert.Contains("フォルダーを退避",Value("Deleted","action"));
        Assert.Equal("削除済み・データ未確認",Value("DeletedIncomplete","status"));
        Assert.Contains("バックアップを確認できません",Value("DeletedIncomplete","found"));
        Assert.DoesNotContain("restore-deleted-database",Value("DeletedIncomplete","found"));
        Assert.Equal("公開世代あり・登録未確認",Value("Unregistered","status"));
        Assert.Contains(orphan.Definition.Id,Value("Unregistered","found"));
        Assert.Equal("公開登録あり・保存先に問題",Value("Published","status"));
        Assert.Contains("取引ログ (WAL) がありません",Value("Published","reason"));
        Assert.Contains("ストアの管理情報を解釈できません",Value("InvalidStore","reason"));
        Assert.Contains("manifest.json",Value("MissingManifest","reason"));
        Assert.Equal("{",File.ReadAllText(invalidStoreJson));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(root,missingWal.StoragePath,"data","wal-v2"),"segment-*.wal"));
        Assert.Null(store.Read<DefinitionVersion>("active",orphan.Definition.Id));

        string Value(string name,string property)=>rows[name].GetProperty(property).GetString()!;
        DefinitionVersion Generation(string name,bool hasWal){
            var relative=Path.Combine("generations",name,"v000001");
            var path=Path.Combine(root,relative);
            ManagementPlacement.SealData(path);
            var definition=global::Seamless.Management.DatabaseDesigner.Empty("db-"+name,name);
            var version=new DefinitionVersion(definition,1,admin.Name,DateTimeOffset.UtcNow,new string('A',64),relative){Database=name};
            var manifest=new ArtifactManifest(definition,version.ArtifactHash,null){PublishedVersion=1};
            File.WriteAllBytes(Path.Combine(path,"manifest.json"),System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(manifest,ManagementJson.Options));
            File.WriteAllText(Path.Combine(path,"data","store-v2","store.json"),System.Text.Json.JsonSerializer.Serialize(new{Format="seamless-store-v1",Saved=global::Seamless.Execution.SavedFormat.Create(null,[]),Checkpoints=Array.Empty<object>()}));
            if(hasWal){File.WriteAllBytes(Path.Combine(path,"data","wal-v2","segment-00000000000000000000.wal"),[0]);}
            return version;
        }
    }

    [Fact]
    public async Task SavedLegacyDraftIsNotLoadedOrRecreated(){
        var work=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"legacy-draft-"+Guid.NewGuid().ToString("N"));
        var definition=global::Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("legacy","Legacy");
        var draft=new Draft(definition,"admin",4,0,DateTimeOffset.UtcNow){DatabaseChange=new(null)};
        using(var store=ManagementStore.Initialize(work,"admin","TestPassword-123")){
            store.Write(()=>store.Put("draft",ManagementStore.Normalize(draft.Owner)+":"+definition.Id,draft));
        }
        Assert.False(Directory.Exists(Path.Combine(work,"drafts")));
        using var reopened=new ManagementStore(work);
        using var service=new global::Seamless.Management.Server.ManagementService(reopened);
        var admin=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        Assert.Empty((await service.ReadRowsAsync(admin,new("system","Draft"))).Rows);
        Assert.Null(service.FindDraft(admin,definition.Id));
        Assert.False(Directory.Exists(Path.Combine(work,"drafts")));
    }

    [Fact]
    public async Task MovingTheDraftFolderAsideDoesNotRecreateTheOldRecord(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"file-draft-"+Guid.NewGuid().ToString("N"));
        var definition=global::Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("file-draft","LiveDraft");
        var orphan=global::Seamless.Management.DatabaseDesigner.Empty("obsolete","44");
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123")){
            store.Write(()=>{
                store.Put("draft","ADMIN:"+definition.Id,new Draft(definition,"admin",1,0,DateTimeOffset.UtcNow){DatabaseChange=new(null)});
                store.Put("draft","ADMIN:"+orphan.Id,new Draft(orphan,"admin",1,0,DateTimeOffset.UtcNow));
            });
            store.SaveDraftFile(new Draft(definition,"admin",1,0,DateTimeOffset.UtcNow){DatabaseChange=new(null)});
        }
        Directory.Move(Path.Combine(root,"drafts","LiveDraft"),Path.Combine(root,"archived-draft"));
        using var reopened=new ManagementStore(root);
        using var service=new global::Seamless.Management.Server.ManagementService(reopened);
        var admin=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        Assert.Null(service.FindDraft(admin,definition.Id));
        Assert.Empty(service.UnpublishedDatabases(admin).Items);
        Assert.Empty((await service.ReadRowsAsync(admin,new("system","Draft"))).Rows);
        Assert.False(Directory.Exists(Path.Combine(root,"drafts","LiveDraft")));
        Assert.False(Directory.Exists(Path.Combine(root,"drafts","44")));
    }

    [Fact]
    public async Task LinkedDatabasePublishesAndRestoresARecordProperty(){
        var suffix="system-views-"+Guid.NewGuid().ToString("N");
        var work=Path.GetFullPath(Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,suffix));
        var external=Path.GetFullPath(Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TABLE_STORAGE_TEST_ROOT")??work,suffix));
        var root=Path.Combine(work,"management");
        var backup=Path.Combine(work,"backup");
        var restored=Path.Combine(work,"restored");
        var databasePath=Path.Combine(external,"Reports");
        Directory.CreateDirectory(databasePath);
        var definition=global::Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("reports","Reports");
        definition=global::Seamless.Management.DatabaseDesigner.Apply(definition,new("Rows","",[new("Id","int",true)],[]));
        definition=global::Seamless.Management.DatabaseDesigner.ApplyQuery(definition,new("Info","",DatabaseQueryKind.Property,[new("Count","int",false)],[],"int","return new(42);"));
        var item=Assert.Single(global::Seamless.Management.DatabaseDesigner.Objects(definition),row=>row.Kind=="Property");
        var design=global::Seamless.Management.DatabaseDesigner.ReadObjectDefinition(definition,item);
        var column=Assert.Single(design.Columns);
        var edited=global::Seamless.Management.DatabaseDesigner.ApplyObjectStructure(definition,design,[column with{Type="long"}],[],design.ReturnType);
        Assert.True(edited.Succeeded,string.Join("\n",edited.Diagnostics.Select(error=>error.Message)));
        definition=edited.Definition!;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new global::Seamless.Management.Server.ManagementService(store){UseSdkBuilds=true}){
            var admin=Admin(service);
            var drafts=await service.ReadRowsAsync(admin,new("system","Draft"));
            Assert.Empty(drafts.Rows);
            var draft=service.SaveDraft(admin,new(definition,0,0){DatabaseChange=new(null)});
            Assert.Single((await service.ReadRowsAsync(admin,new("system","Draft"))).Rows);
            Assert.Single(Directory.GetFiles(Path.Combine(root,"drafts","Reports","users"),"Reports.cs",SearchOption.AllDirectories));
            Directory.CreateDirectory(Path.Combine(root,"generations"));
            ManagementPlacement.CreateDirectoryLink(Path.Combine(root,"generations","Reports"),databasePath);
            var preview=service.Preview(admin,new(definition.Id,draft.Revision));
            Assert.True(preview.CanApply,string.Join("\n",preview.Diagnostics.Select(error=>error.Message)));
            var applied=service.Apply(admin,new(definition.Id,draft.Revision,preview.Token,Guid.NewGuid()){BundleHash=preview.BundleHash});
            Assert.True(applied.State==OperationState.Succeeded,applied.Error);
            Assert.Empty((await service.ReadRowsAsync(admin,new("system","Draft"))).Rows);
            await service.CommitRowsAsync(admin,new("Reports",1,Guid.NewGuid(),[new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=9}))]));
        }
        await Verify(root);
        Program.CopyOffline(root,backup);
        Directory.Move(databasePath,databasePath+"-offline");
        Program.CopyOffline(backup,restored);
        await Verify(restored);
        Directory.Move(databasePath+"-offline",databasePath);

        static UserAccount Admin(global::Seamless.Management.Server.ManagementService service)=>service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        static async Task Verify(string path){
            using var store=new ManagementStore(path);
            using var service=new global::Seamless.Management.Server.ManagementService(store);
            var admin=Admin(service);
            Assert.Single((await service.ReadRowsAsync(admin,new("system","Databases"))).Rows);
            Assert.NotEmpty((await service.ReadRowsAsync(admin,new("system","StorageLocation"))).Rows);
            var objects=await service.ReadRowsAsync(admin,new("Reports","DatabaseObjects"));
            Assert.Contains(objects.Rows,row=>row.Values.GetProperty("kind").GetString()=="Property");
            var value=await service.ExecuteObjectAsync(admin,new("Reports","Info",[]));
            Assert.Equal(42L,Assert.Single(value.Rows).GetProperty("count").GetInt64());
            Assert.Equal(9,Assert.Single((await service.ReadRowsAsync(admin,new("Reports","Rows"))).Rows).Values.GetProperty("id").GetInt32());
        }
    }
}
