using System.Security.Cryptography;

namespace Seamless.Management.Server;

public sealed partial class ManagementService{
    private sealed record DatabaseRow(string DatabaseId,string Name,long PublishedVersion,string Status);
    private sealed record DraftRow(string DatabaseId,string Owner,long BaseVersion,long DraftRevision,string Change,DateTimeOffset SavedAt);
    private sealed record LocationRow(string DatabaseId,long PublishedVersion,string Role,string LogicalPath,string? ResolvedPath,string LinkKind,string Status);
    private sealed record StorageStatusRow(string Name,string Status,string Found,string Reason,string Action);
    private sealed record ObjectRow(string Schema,string Name,string Kind,string ReturnType);
    private sealed record PermissionRow(string User,string Scope,string Permissions,bool Disabled);
    private sealed class ViewSet<T>(IEnumerable<T> rows):HashSet<T>(rows),global::Seamless.Collections.ISet<T>;

    private static NativeCatalog.Item SystemView<T>(string name)=>new(new(
        new(name,name,"","SystemView",typeof(T).Name,null),
        RuntimeValueJson.Columns(typeof(T)),[],[],null,new("",0,"",null,0,0,false)));

    private static IEnumerable<NativeCatalog.Item> SystemViews(){
        yield return SystemView<DatabaseRow>("Databases");
        yield return SystemView<DraftRow>("Draft");
        yield return SystemView<LocationRow>("StorageLocation");
        yield return SystemView<StorageStatusRow>("StorageStatus");
    }

    private static IEnumerable<NativeCatalog.Item> DatabaseMetadata(UserAccount actor,DefinitionVersion version){
        var source=new CatalogSource(version.Definition.Id,version.Version,version.ArtifactHash,null,0,0,false);
        foreach(var entry in DatabaseSystemObjects.Visible(Can(actor,"*",ManagementPermission.Manage),Can(actor,version.Database,ManagementPermission.Manage))){
            var shape=entry.Id switch{
                DatabaseSystemObjects.Info=>typeof(DatabaseRow),
                DatabaseSystemObjects.Objects=>typeof(ObjectRow),
                DatabaseSystemObjects.Location=>typeof(LocationRow),
                DatabaseSystemObjects.Permissions=>typeof(PermissionRow),
                _=>throw new InvalidOperationException(entry.Id)
            };
            yield return new(new(entry,RuntimeValueJson.Columns(shape),[],[],
                entry.Kind=="SystemProperty"?shape.Name:null,source));
        }
    }

    private IEnumerable<DefinitionVersion> PlacedDatabases(UserAccount actor)=>this.Records<DefinitionVersion>("active")
        .Where(item=>item.Definition.Kind==DefinitionKind.Database&&!this.store.IsDisplacedPlacement(item)&&Can(actor,item.Database,ManagementPermission.View)&&
            ManagementPlacement.HasDatabaseEntry(this.store.Root,item))
        .OrderBy(item=>item.Database,StringComparer.Ordinal).ThenBy(item=>item.Definition.Id,StringComparer.Ordinal);

    private DraftRow DescribeDraft(Draft draft){
        var change=draft.DatabaseChange is{Delete:true}?"Delete":draft.BaseVersion==0?"Create":
            draft.DatabaseChange?.NewName is not null?"Rename":"Edit";
        return new(draft.Definition.Id,draft.Owner,draft.BaseVersion,draft.Revision,change,draft.SavedAt);
    }

    private global::Seamless.Collections.ISet<DraftRow> ReadDraftFiles(UserAccount actor)=>new ViewSet<DraftRow>(
        this.store.DraftHeaders().Where(draft=>draft.Definition.Kind==DefinitionKind.Database&&
            ManagementStore.Normalize(draft.Owner)==ManagementStore.Normalize(actor.Name)&&
            Can(actor,this.store.CurrentDatabase(draft.Definition),ManagementPermission.Edit))
            .Select(draft=>this.store.ReadDraft(draft.Owner,draft.Definition.Id)!).Where(this.store.HasDraftChanges).Select(this.DescribeDraft));

    private TableRows ReadSystemRows(UserAccount user,TableRowsRequest request,CancellationToken cancellation){
        if(request.Limit is <1 or >500||request.Key is not null||request.Cursor is{Offset:<1}){throw new ManagementException("InvalidRequest","システムビューのページ指定が不正です。");}
        lock(this.store.Gate){
            var actor=this.CurrentActor(user);
            if(request.Database==SystemDatabaseId){
                Require(actor,"*",ManagementPermission.Manage);
                return request.Table switch{
                    "Databases"=>Page(new ViewSet<DatabaseRow>(this.PlacedDatabases(actor).Select(version=>new DatabaseRow(
                        version.Definition.Id,version.Database,version.Version,this.runtime.PlacementError(version)??"Available"))
                        .Concat(this.store.UnregisteredPlacements.Select(item=>new DatabaseRow(item.Definition?.Id??"",item.Name,item.Version,item.Error!)))),0),
                    "Draft"=>Page(this.ReadDraftFiles(actor),0),
                    "StorageLocation"=>Page(new ViewSet<LocationRow>(this.PlacedDatabases(actor).SelectMany(this.Locations)),0),
                    "StorageStatus"=>Page(new ViewSet<StorageStatusRow>(this.StorageStatus(actor,cancellation)),0),
                    _=>throw new ManagementException("NotFound","システムビューがありません。")
                };
            }
            var database=this.store.DatabaseDefinition(request.Database);
            Require(actor,database.Database,ManagementPermission.View);
            switch(DatabaseSystemObjects.CanonicalId(request.Table)){
                case DatabaseSystemObjects.Info:
                    return Page(new ViewSet<DatabaseRow>([new(database.Definition.Id,database.Database,database.Version,
                        Can(actor,"*",ManagementPermission.Manage)?this.runtime.PlacementError(database)??"Available":"Published")]),database.Version);
                case DatabaseSystemObjects.Location:
                    Require(actor,"*",ManagementPermission.Manage);
                    return Page(new ViewSet<LocationRow>(this.Locations(database)),database.Version);
                case DatabaseSystemObjects.Permissions:
                    Require(actor,database.Database,ManagementPermission.Manage);
                    return Page(new ViewSet<PermissionRow>(this.Records<UserAccount>("user").OrderBy(account=>account.Name,StringComparer.Ordinal)
                        .SelectMany(account=>account.Grants.Where(grant=>grant.Database==database.Database||grant.Database=="*")
                            .Select(grant=>new PermissionRow(account.Name,grant.Database,grant.Permissions.ToString(),account.Disabled)))),database.Version);
                case DatabaseSystemObjects.Objects:
                    return this.CatalogRead(actor,new("db:"+database.Definition.Id,""),(_,items)=>Page(
                        new ViewSet<ObjectRow>(items.Select(item=>new ObjectRow(
                            item.Details.Object.Schema,item.Details.Object.Name,item.Details.Object.Kind,ReturnType(item)))),database.Version));
                default:
                    throw new ManagementException("NotFound","システムビューがありません。");
            }
        }

        static string ReturnType(NativeCatalog.Item item){
            var details=item.Details;
            if(details.Object.Kind is not("View" or "TableFunction" or "SystemView")){return details.ReturnType??details.Object.RecordType;}
            if(item.AllowsDuplicates){return "IEnumerable<"+details.Object.RecordType+">";}
            return "ISet<"+details.Object.RecordType+">";
        }

        TableRows Page<T>(global::Seamless.Collections.ISet<T> rows,long version){
            if(request.ExpectedVersion is{} expected&&expected!=version){throw new ManagementException("CatalogChanged","システムビューの公開版が変わりました。");}
            return NativeRuntime.ReadRows(rows,new(Json,Json,static row=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(row,ManagementJson.Options))),
                RuntimeValueJson.Columns(typeof(T)),[]),null,request,version,cancellation);
            static JsonElement Json(T row)=>JsonSerializer.SerializeToElement(row,ManagementJson.Options);
        }
    }

    private IEnumerable<StorageStatusRow> StorageStatus(UserAccount actor,CancellationToken cancellation){
        var root=Path.Combine(this.store.Root,"generations");
        var names=OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
        var active=this.Records<DefinitionVersion>("active").Where(item=>item.Definition.Kind==DefinitionKind.Database).ToArray();
        var owners=active.ToDictionary(item=>item.Definition.Id,StringComparer.Ordinal);
        var byFolder=active.ToLookup(item=>ManagementStore.TryNamedGeneration(item.StoragePath,out var entry,out _)?entry:item.Database,names);
        var hostHashes=new Dictionary<string,string>(StringComparer.Ordinal);
        var entries=new HashSet<string>(byFolder.Select(group=>group.Key),names);
        SourceWorkspace.CheckLinks(root);
        try{
            foreach(var path in Directory.EnumerateFileSystemEntries(root)){
                cancellation.ThrowIfCancellationRequested();
                var name=Path.GetFileName(path);
                var shortcut=OperatingSystem.IsWindows()&&name.EndsWith(".lnk",StringComparison.OrdinalIgnoreCase);
                if(shortcut){name=name[..^4];}
                if(ManagementPlacement.IsEntryName(name)&&(shortcut||new DirectoryInfo(path).LinkTarget is not null||
                    (File.GetAttributes(path)&FileAttributes.Directory)!=0)){entries.Add(name);}
            }
        }catch(DirectoryNotFoundException){}
        foreach(var name in entries.Order(names)){
            cancellation.ThrowIfCancellationRequested();
            var logical=Path.Combine(root,name);
            var registrations=byFolder[name].ToArray();
            var found=new List<string>{logical};
            var generations=new List<DatabasePlacement>();
            var storageIssues=new Dictionary<string,string>(names);
            string? accessError=null;
            var other=new List<string>();
            var hasPrevious=false;
            try{
                var resolved=ManagementPlacement.DirectoryPath(logical,allowShortcut:true);
                if(resolved!=logical){found.Add("実際の保存先 "+resolved);}
                foreach(var folder in Directory.EnumerateFileSystemEntries(resolved).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal)){
                    cancellation.ThrowIfCancellationRequested();
                    if(!ManagementPlacement.TryVersionDirectory(folder,out var version)){other.Add(folder);continue;}
                    var directory=Path.Combine(resolved,folder);
                    var placement=ManagementStore.ReadPlacement(directory,name,Path.Combine("generations",name,folder),version);
                    var id=placement.Definition?.Id;
                    var storageIssue=placement.Error;
                    if(storageIssue is null){
                        try{storageIssue=ManagementPlacement.PublishedStorageIssue(directory);}
                        catch(Exception error)when(ManagementStore.IsPlacementFailure(error)){storageIssue=error.Message;}
                    }
                    if(storageIssue is not null){storageIssues.Add(placement.RelativePath,storageIssue);}
                    var owner=id is null?null:owners.GetValueOrDefault(id);
                    var historical=this.store.IsPreviousEntry(placement,owner);
                    if(historical){hasPrevious=true;}else{generations.Add(placement);}
                    found.Add(folder+" / 公開版 v"+version+(id is null?"":" / DB ID "+id)+
                        (historical?" / 改名前の世代（現在のDB "+owner!.Database+"）":"")+
                        (storageIssue is null?" / マニフェスト・WAL の存在・ストアの管理情報を確認。全レコードの整合性は未検証。":" / "+storageIssue));
                }
                // GUID だけでは DB の入口と区別できない。登録クエリの成果物を確認できたときだけ除外する。
                if(registrations.Length==0&&!hasPrevious&&generations.Count==0&&Guid.TryParseExact(name,"N",out _)&&
                    SourceBuildArtifactStore.ContainsOnlyQueryArtifacts(resolved,other)){continue;}
            }catch(Exception error)when(ManagementStore.IsPlacementFailure(error)){accessError=error.Message;}
            if(other.Count>0){found.Add("公開世代以外の項目 ("+other.Count+") "+string.Join("、",other.Take(30))+(other.Count>30?" …":""));}
            var retired=generations.Select(placement=>placement.Definition is{} definition?
                (Placement:placement,Key:this.store.Read<string>("retiredDatabase",definition.Id)):(Placement:placement,Key:null))
                .Where(item=>item.Key is not null&&this.store.Read<DeletedDatabase>("deletedDatabase",item.Key) is{} archive&&
                    archive.Database.Definition.Id==item.Placement.Definition!.Id).ToArray();
            foreach(var group in retired.GroupBy(item=>item.Key,StringComparer.Ordinal)){
                var key=group.Key!;
                var archive=this.store.Read<DeletedDatabase>("deletedDatabase",key)!;
                var history=this.DeletionHistory(archive.Database,cancellation);
                found.Add("削除確定 v"+archive.Database.Version+" / DB ID "+archive.Database.Definition.Id+
                    (history is null?" / 日時の記録を確認できません":" / "+history.At.ToString("O")));
                if(archive.NoBackup){found.Add("バックアップなしで削除しています。");continue;}
                try{
                    var backup=Path.Combine(ManagementPlacement.DirectoryPath(Path.Combine(this.store.Root,"backups"),allowShortcut:true),key,"database");
                    var metadata=Path.Combine(backup,"definition-version.json");
                    SourceWorkspace.CheckLinks(metadata);
                    using var file=File.OpenRead(metadata);
                    if(file.Length>64L<<20){throw new InvalidDataException("バックアップの記録が大きすぎます。");}
                    var saved=JsonSerializer.Deserialize<DefinitionVersion>(file,ManagementJson.Options);
                    if(saved is null||saved.Definition.Id!=archive.Database.Definition.Id||saved.Version!=archive.Database.Version||saved.ArtifactHash!=archive.Database.ArtifactHash){
                        throw new InvalidDataException("バックアップの記録が削除前の公開版と一致しません。");
                    }
                    ManagementPlacement.CheckData(backup);
                    found.Add("バックアップ "+backup);
                    found.Add("復元手順  管理サーバーを停止し、restore-deleted-database --root \""+this.store.Root+"\" --operation-id "+key+" を使用します。");
                }catch(Exception error)when(ManagementStore.IsPlacementFailure(error)){found.Add("バックアップを確認できません。 "+error.Message);}
            }
            foreach(var registered in registrations){
                found.Add("公開登録 v"+registered.Version+" / DB ID "+registered.Definition.Id+" / "+registered.StoragePath);
            }
            if(registrations.Length!=0){
                var placementErrors=new List<string>();
                var hostErrors=new List<string>();
                var permissionErrors=new List<string>();
                var openErrors=new List<string>();
                foreach(var registered in registrations){
                    var availability=this.runtime.DescribeAvailability(registered,hostHashes);
                    if(availability.Placement is{} error){placementErrors.Add(error);continue;}
                    if(this.store.IsDisplacedPlacement(registered)){placementErrors.Add("同じ入口に別の公開登録があります。");continue;}
                    if(storageIssues.TryGetValue(registered.StoragePath,out var issue)){placementErrors.Add(issue);continue;}
                    if(availability.Host is{} hostError){hostErrors.Add(hostError);}
                    if(!Can(actor,registered.Database,ManagementPermission.View)){permissionErrors.Add(registered.Database+" の閲覧権限がありません。");}
                    if(this.runtime.LastDatabaseReadError(registered) is{} lastError){openErrors.Add(lastError);}
                }
                if(placementErrors.Count!=0){yield return Row("公開登録あり・保存先に問題",string.Join("\n",placementErrors),"表示された保存先、マニフェスト、リンクの接続先とサーバー実行ユーザーの権限を確認してください。");}
                else if(permissionErrors.Count!=0){yield return Row("公開登録あり・閲覧権限なし",string.Join("\n",permissionErrors),"対象 DB の閲覧権限を確認してください。");}
                else if(hostErrors.Count!=0){yield return Row("共有 DLL 不一致",string.Join("\n",hostErrors),"互換ホストを用意するか、既存のデータ保持再ビルドの条件を確認してください。");}
                else if(openErrors.Count!=0){yield return Row("DB の読み取りでエラー",string.Join("\n",openErrors),"エラーに出ている対象ファイルと、復元に使えるバックアップを確認してください。");}
                else{
                    var unmatched=generations.FirstOrDefault(placement=>!retired.Any(item=>item.Placement==placement)&&
                        (placement.Definition is not{} definition||!registrations.Any(registered=>registered.Definition.Id==definition.Id)||
                            !this.store.MatchesStoredGeneration(placement)));
                    yield return unmatched is not null
                        ?Row("公開世代あり・登録未確認","管理記録と照合できない世代があります。"+unmatched.RelativePath,
                            "削除せず、DB ID、版、保存先、成果物のハッシュを管理記録と照合してください。")
                        :Row("公開登録あり","現在の公開登録と保存先を照合しました。","世代ごとのファイルの読み取り結果を確認してください。");
                }
            }
            else if(accessError is not null){yield return Row("保存先の読み取りエラー",accessError,"リンクの接続先とサーバー実行ユーザーの権限を確認してください。");}
            else if(hasPrevious&&generations.Count==0){
                yield return Row("改名前の世代","別の入口で公開中のDBの過去世代です。","履歴と監査で参照するため、保存先を保全してください。");
            }
            else if(retired.Length!=0&&retired.Length==generations.Count){
                var status="削除済み・データ残存";
                var reason="公開登録は削除済みです。保存先に世代ファイルとデータが残っています。";
                if(generations.All(placement=>storageIssues.ContainsKey(placement.RelativePath))){
                    status="削除済み・データ未確認";
                    reason="公開登録は削除済みです。世代ファイルはありますが、データの保存状態は上記の問題により確認できませんでした。";
                }
                yield return Row(status,reason,"復元する場合は、上記のバックアップと復元手順を確認してください。バックアップを確認できない場合は、残存ファイルを保全してください。\n整理する場合は、別の DB やストアがこの保存先を参照していないことと、必要なバックアップを保存済みであることを確認してから、サーバー上でフォルダーを退避してください。");
            }
            else if(generations.Count!=0){yield return Row("公開世代あり・登録未確認","現在の公開登録との対応を確認できませんでした。","DB ID・世代の読み取り結果・管理 DB の公開登録を確認してください。");}
            else if(other.Count==0){yield return Row("空フォルダー",name+" フォルダーがあります。中にファイルやサブフォルダーはありません。","今後使う保存先なら保管してください。不要なら、使用予定や参照がないことを確認し、サーバー上で空フォルダーを整理してください。");}
            else{yield return Row("公開世代なし",name+" フォルダーに公開世代以外の項目があります。","上記の内訳と本来の公開世代の保存先を確認してください。");}

            StorageStatusRow Row(string status,string reason,string action)=>new(name,status,string.Join("\n",found),reason,action);
        }
    }

    private HistoryEntry? DeletionHistory(DefinitionVersion version,CancellationToken cancellation){
        HistoryEntry? found=null;
        long cursor=0;
        while(true){
            var page=this.store.History(cursor,100,entry=>entry.Action=="DatabaseDeleted"&&entry.DefinitionId==version.Definition.Id&&entry.Version==version.Version,cancellation);
            found=page.Items.LastOrDefault()??found;
            if(!page.HasMore){return found;}
            cursor=page.NextCursor;
        }
    }

    private IEnumerable<LocationRow> Locations(DefinitionVersion version){
        var logical=Path.Combine(this.store.Root,version.StoragePath);
        var error=this.runtime.PlacementError(version);
        if(error is not null){yield return new(version.Definition.Id,version.Version,"Generation",logical,null,"",error);yield break;}
        var generation=ManagementPlacement.GenerationPath(this.store.Root,version.StoragePath);
        yield return Location("Generation",logical,generation);
        var data=ManagementPlacement.DirectoryPath(Path.Combine(generation,"data"));
        yield return Location("Data",Path.Combine(logical,"data"),data);
        foreach(var role in new[]{"store-v2","wal-v2"}){
            yield return Location(role,Path.Combine(logical,"data",role),ManagementPlacement.DirectoryPath(Path.Combine(data,role)));
        }
        var layout=TableStorage.Read(generation);
        if(layout is not null){
            foreach(var (location,path) in TableStorage.EffectiveLocations(generation,layout).OrderBy(item=>item.Location.Table,StringComparer.Ordinal)){
                yield return Location("Table:"+location.Table,location.Root,path);
            }
        }
        LocationRow Location(string role,string path,string target)=>new(version.Definition.Id,version.Version,role,path,target,path==target?"Directory":"Link",Directory.Exists(target)?"Available":"Missing");
    }
}
