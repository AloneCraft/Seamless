using System.Runtime.InteropServices;
using System.Text.Json;

namespace Seamless.Management.Server;

internal sealed record GenerationPromotion(string Id,string PendingPath,string FinalPath){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviousPath{get;init;}
}
internal sealed record RetiredDatabaseEntry(string Id,string Path);
internal sealed record DatabasePlacement(string Name,string RelativePath,long Version,Definition? Definition,string ArtifactHash,string? Error);

public sealed partial class ManagementStore{
    private readonly Dictionary<string,string> placementErrors=new(StringComparer.Ordinal);
    private DatabasePlacement[] unregisteredPlacements=[];
    private readonly HashSet<string> displacedPlacements=new(StringComparer.Ordinal);
    internal bool IsDisplacedPlacement(DefinitionVersion version)=>this.displacedPlacements.Contains(version.Definition.Id);
    internal IEnumerable<DatabasePlacement> UnregisteredPlacements=>this.unregisteredPlacements;

    internal static bool TryNamedGeneration(string relative,out string name,out string version){
        if(relative.Split(['/', '\\']) is ["generations",var entry,var folder]&&ManagementPlacement.IsEntryName(entry)){
            name=entry;
            version=folder;
            return true;
        }
        name=version="";
        return false;
    }

    internal static bool IsPublishedDatabasePath(DefinitionVersion version)=>
        TryNamedGeneration(version.StoragePath,out _,out var folder)&&
        ManagementPlacement.TryVersionDirectory(folder,out var number)&&number==version.Version;

    internal void RequirePlacement(DefinitionVersion version){
        if(version.Definition.Kind!=DefinitionKind.Database){return;}
        if(!IsPublishedDatabasePath(version)){throw new ManagementException("Unsupported","旧形式の公開DBは開けません。"+version.StoragePath);}
        lock(this.gate){
            if(this.placementErrors.TryGetValue(version.Definition.Id,out var error)){throw new ManagementException("RecoveryRequired",error);}
            if(this.Read<GenerationPromotion>("generationPromotion",version.Definition.Id) is not null){
                throw new ManagementException("RecoveryRequired","公開世代の確定が中断しました。管理サーバーを再起動してください。");
            }
        }
    }

    internal void WritePublication(PreparedDefinition prepared,Action write,Action? beforePromotion=null){
        if(prepared.PendingPath is null){this.Write(write);return;}
        lock(this.gate){
            var id=prepared.Definition.Id;
            if(this.Read<GenerationPromotion>("generationPromotion",id) is not null){
                throw new ManagementException("RecoveryRequired","中断した公開の確定には管理サーバーの再起動が必要です。");
            }
            var prior=this.Read<DefinitionVersion>("active",id);
            _=TryNamedGeneration(prepared.StoragePath,out var nextEntry,out _);
            var retired=prior is not null&&TryNamedGeneration(prior.StoragePath,out var previousEntry,out _)&&previousEntry!=nextEntry?previousEntry:null;
            var promotion=new GenerationPromotion(id,prepared.PendingPath,prepared.StoragePath){PreviousPath=prior?.StoragePath};
            this.Write(()=>{
                write();
                this.Put("generationPromotion",id,promotion);
                if(retired is not null){this.RetireDatabasePlacement(prior!);}
            });
            beforePromotion?.Invoke();
            this.CompletePromotion(promotion);
        }
    }

    internal void RetireDatabasePlacement(DefinitionVersion version){
        if(TryNamedGeneration(version.StoragePath,out var entry,out _)){
            this.Put("retiredEntry",entry,new RetiredDatabaseEntry(version.Definition.Id,version.StoragePath));
        }
    }

    internal string[] CheckDatabaseDeletionPlacements(DefinitionVersion version,bool reportProgress=false){
        this.RequirePlacement(version);
        if(!TryNamedGeneration(version.StoragePath,out var currentEntry,out var current)){
            throw new IOException("削除対象の公開世代を特定できません。"+version.StoragePath);
        }
        var names=OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
        var entries=new HashSet<string>(names){currentEntry};
        foreach(var historical in this.PlacementRecords<DefinitionVersion>("version")){
            if(historical.Definition.Id==version.Definition.Id&&TryNamedGeneration(historical.StoragePath,out var entry,out _)){entries.Add(entry);}
        }
        var otherEntries=this.PlacementRecords<DefinitionVersion>("active")
            .Where(published=>published.Definition.Kind==DefinitionKind.Database&&published.Definition.Id!=version.Definition.Id)
            .Select(published=>TryNamedGeneration(published.StoragePath,out var entry,out _)?entry:null)
            .OfType<string>().ToHashSet(names);
        // 公開の作業フォルダーを元の場所に保全するため、公開世代ごとに退避する。
        var owned=new List<string>();
        if(reportProgress){OperationProgressBoard.SetTotal(entries.Count,"placements");}
        foreach(var entry in entries.OrderBy(entry=>entry,names)){
            var directory=this.DatabaseGenerationSource(entry);
            _=ManagementPlacement.DirectoryPath(directory);
            if(names.Equals(entry,currentEntry)&&!Directory.Exists(Path.Combine(directory,current))){
                throw new IOException("削除対象の公開世代がありません。"+directory);
            }
            if(!Directory.Exists(directory)){
                if(reportProgress){OperationProgressBoard.Add(1);}
                continue;
            }
            if(otherEntries.Contains(entry)){throw new IOException("別の公開DBがこの世代フォルダーを使用しています。"+directory);}
            foreach(var path in Directory.EnumerateFileSystemEntries(directory)){
                var folder=Path.GetFileName(path);
                if(folder.StartsWith(".pending-",StringComparison.Ordinal)&&Guid.TryParseExact(folder.AsSpan(9),"N",out _)&&
                    GenerationRemovalDirectoryExists(path)){
                    continue;
                }
                if(!ManagementPlacement.TryVersionDirectory(folder,out var number)){
                    throw new IOException("DBの所有を確認できない項目が残っているため削除できません。"+path);
                }
                var relative=Path.Combine("generations",entry,folder);
                var placement=ReadPlacement(path,entry,relative,number);
                if(placement.Definition?.Id!=version.Definition.Id||
                    names.Equals(entry,currentEntry)&&names.Equals(folder,current)&&placement.ArtifactHash!=version.ArtifactHash){
                    throw new IOException("DBの所有を確認できない項目が残っているため削除できません。"+path);
                }
                owned.Add(relative);
            }
            if(reportProgress){OperationProgressBoard.Add(1);}
        }
        return owned.Order(names).ToArray();
    }

    internal void StageDatabaseGenerationRemoval(DatabaseGenerationRemoval removal){
        var staged=this.DatabaseGenerationRemovalPath(removal);
        var sources=removal.GenerationPaths.Select(this.DatabaseGenerationRemovalSource).ToArray();
        if(Path.Exists(staged)){throw new IOException("世代の退避先が使用されています。"+staged);}
        Directory.CreateDirectory(staged);
        this.Write(()=>this.Put("databaseGenerationRemoval",removal.OperationId.ToString("N"),removal));
        try{
            for(var index=0;index<sources.Length;index++){
                Directory.Move(sources[index],StagedGenerationPath(staged,index));
                OperationProgressBoard.Add(1);
            }
        }
        catch{this.RecoverDatabaseGenerationRemoval(removal);throw;}
    }

    internal void RecoverDatabaseGenerationRemoval(DatabaseGenerationRemoval removal,bool reportProgress=false){
        var staged=this.DatabaseGenerationRemovalPath(removal);
        var sources=removal.GenerationPaths.Select(this.DatabaseGenerationRemovalSource).ToArray();
        var key=removal.OperationId.ToString("N");
        if(this.Read<DefinitionVersion>("active",removal.DatabaseId) is not null){
            for(var index=0;index<sources.Length;index++){
                var source=sources[index];
                var saved=StagedGenerationPath(staged,index);
                if(GenerationRemovalDirectoryExists(saved)){Directory.Move(saved,source);}
                if(!GenerationRemovalDirectoryExists(source)){throw new IOException("削除を取り消したDBの世代フォルダーがありません。"+source);}
            }
            if(GenerationRemovalDirectoryExists(staged)){Directory.Delete(staged);}
            this.Write(()=>this.Put<DatabaseGenerationRemoval?>("databaseGenerationRemoval",key,null));
            return;
        }
        if(this.Read<string>("retiredDatabase",removal.DatabaseId)!=key||this.Read<OperationInfo>("operation",key) is not{} operation||
            this.Read<DeletedDatabase>("deletedDatabase",key) is not{} deleted||deleted.NoBackup!=(operation.BackupPath is null)){
            throw new InvalidDataException("世代の削除記録が管理DBと一致しません。"+staged);
        }
        var names=OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
        if(GenerationRemovalDirectoryExists(staged)){
            if(deleted.NoBackup){
                if(!removal.AssemblyRetired){
                    var published=this.DatabaseGenerationRemovalSource(deleted.Database.StoragePath);
                    var index=Array.FindIndex(sources,source=>names.Equals(source,published));
                    if(index<0){throw new InvalidDataException("退避したDB世代が削除記録にありません。"+staged);}
                    var generation=StagedGenerationPath(staged,index);
                    SourceWorkspace.CheckLinks(generation);
                    this.RetirePublishedDatabaseAssembly(deleted.Database.StoragePath,null,generation);
                    this.Write(()=>this.Put("databaseGenerationRemoval",key,removal with{AssemblyRetired=true}));
                }
            }else{
                this.CheckDatabaseDeletionBackup(deleted,key);
            }
            var generations=Enumerable.Range(0,sources.Length).Select(index=>StagedGenerationPath(staged,index))
                .Where(GenerationRemovalDirectoryExists).ToArray();
            DeleteStagedGenerations(generations,reportProgress);
            Directory.Delete(staged);
        }
        foreach(var parent in sources.Select(Path.GetDirectoryName).OfType<string>().Distinct(names)){
            if(GenerationRemovalDirectoryExists(parent)&&!Directory.EnumerateFileSystemEntries(parent).Any()){
                Directory.Delete(parent);
            }
        }
        if(this.FindDatabase(operation.Database) is null){this.SetDeletionMarker(operation.Database,false);}
        this.DeleteDraftFile(operation.Owner,removal.DatabaseId);
        this.Write(()=>{
            this.Put<DatabaseGenerationRemoval?>("databaseGenerationRemoval",key,null);
            this.Put("operation",key,operation with{State=OperationState.Succeeded,Error=null});
        });
    }

    internal static void DeleteStagedGenerations(IReadOnlyList<string> generations,bool reportProgress=false){
        long total=0;
        using(reportProgress?OperationProgressBoard.Step("削除項目を数える",total:generations.Count,unit:"generations"):null){
            foreach(var generation in generations){
                total+=EnumerateGenerationEntries(generation).LongCount();
                if(reportProgress){OperationProgressBoard.Add(1);}
            }
        }
        using var deleting=reportProgress?OperationProgressBoard.Step("世代フォルダーを削除する",heavy:true):null;
        OperationProgressBoard.SetTotal(total,"entries");
        var entries=generations.SelectMany(EnumerateGenerationEntries);
        foreach(var entry in entries){
            if(entry.IsDirectory){Directory.Delete(entry.Path);}
            else{File.Delete(entry.Path);}
            OperationProgressBoard.Add(1);
        }
    }

    private static IEnumerable<(string Path,bool IsDirectory)> EnumerateGenerationEntries(string directory){
        foreach(var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos()){
            var attributes=entry.Attributes;
            var isDirectory=(attributes&FileAttributes.Directory)!=0;
            if(isDirectory&&(attributes&FileAttributes.ReparsePoint)==0){
                foreach(var child in EnumerateGenerationEntries(entry.FullName)){yield return child;}
            }else{
                yield return (entry.FullName,isDirectory);
            }
        }
        yield return (directory,true);
    }

    private void CheckDatabaseDeletionBackup(DeletedDatabase deleted,string key){
        var backupRoot=ManagementPlacement.DirectoryPath(Path.Combine(this.Root,"backups"),allowShortcut:true);
        var backup=Path.Combine(backupRoot,key,"database");
        var metadata=Path.Combine(backup,"definition-version.json");
        SourceWorkspace.CheckLinks(metadata);
        using(var input=File.OpenRead(metadata)){
            var saved=JsonSerializer.Deserialize<DefinitionVersion>(input,ManagementJson.Options);
            if(saved is null||saved.Definition?.Id!=deleted.Database.Definition.Id||saved.Version!=deleted.Database.Version||saved.ArtifactHash!=deleted.Database.ArtifactHash){
                throw new InvalidDataException("バックアップのDB世代が削除記録と一致しません。"+metadata);
            }
        }
        ManagementPlacement.CheckData(backup);
        this.RetirePublishedDatabaseAssembly(deleted.Database.StoragePath,null,backup);
    }

    private string DatabaseGenerationRemovalPath(DatabaseGenerationRemoval removal){
        if(removal.GenerationPaths is not{Length:>0}||removal.OperationId==Guid.Empty){throw new InvalidDataException("世代の削除先が不正です。");}
        var staged=Path.Combine(this.Root,"removed-generations",removal.OperationId.ToString("N"));
        SourceWorkspace.CheckLinks(staged);
        return staged;
    }

    private static string StagedGenerationPath(string staged,int index)=>
        Path.Combine(staged,index.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static bool GenerationRemovalDirectoryExists(string path){
        FileAttributes attributes;
        try{attributes=File.GetAttributes(path);}
        catch(FileNotFoundException){return false;}
        catch(DirectoryNotFoundException){return false;}
        if((attributes&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=FileAttributes.Directory){
            throw new IOException("世代の退避・削除に通常のフォルダーが必要です。"+path);
        }
        return true;
    }

    private string DatabaseGenerationSource(string entry){
        if(!ManagementPlacement.IsEntryName(entry)){throw new InvalidDataException("世代の削除元が不正です。");}
        var source=Path.Combine(this.Root,"generations",entry);
        SourceWorkspace.CheckLinks(source);
        return source;
    }

    private string DatabaseGenerationRemovalSource(string relative){
        if(!TryNamedGeneration(relative,out var entry,out var folder)||!ManagementPlacement.TryVersionDirectory(folder,out _)){
            throw new InvalidDataException("世代の削除元が不正です。"+relative);
        }
        var source=Path.Combine(this.DatabaseGenerationSource(entry),folder);
        SourceWorkspace.CheckLinks(source);
        return source;
    }

    internal bool IsRetiredGeneration(string directory,string name,string path,long version,string nextId)=>
        ReadPlacement(directory,name,path,version).Definition is{} previous&&previous.Id!=nextId&&
        this.Read<string>("retiredDatabase",previous.Id) is not null;

    private void CompletePromotion(GenerationPromotion promotion){
        if(!TryNamedGeneration(promotion.FinalPath,out var entry,out var folder)||!ManagementPlacement.TryVersionDirectory(folder,out var version)||
            !TryNamedGeneration(promotion.PendingPath,out var temporaryEntry,out var temporary)||entry!=temporaryEntry||
            !temporary.StartsWith(".pending-",StringComparison.Ordinal)||!Guid.TryParseExact(temporary[9..],"N",out _)){
            throw new InvalidDataException("公開世代の確定先が不正です。");
        }
        var source=ManagementPlacement.GenerationPath(this.Root,promotion.PendingPath);
        var destination=ManagementPlacement.GenerationPath(this.Root,promotion.FinalPath);
        var active=this.Read<DefinitionVersion>("active",promotion.Id);
        if(active is null||active.StoragePath!=promotion.FinalPath||active.Version!=version){
            throw new InvalidDataException("確定待ちの公開世代が管理取引と一致しません。");
        }
        var sourceExists=Directory.Exists(source);
        if(sourceExists==Directory.Exists(destination)){throw new IOException("確定待ちの公開世代の配置が不正です。"+source+" / "+destination);}
        var prepared=ReadPlacement(sourceExists?source:destination,active.Database,promotion.FinalPath,version);
        if(prepared.Error is not null||prepared.Definition?.Id!=promotion.Id||prepared.ArtifactHash!=active.ArtifactHash){
            throw new InvalidDataException(prepared.Error??"確定待ちの公開世代の識別情報が一致しません。");
        }
        var assemblyDirectory=this.PublishDatabaseAssembly(entry,sourceExists?source:destination);
        if(sourceExists){Directory.Move(source,destination);}
        if(promotion.PreviousPath is{} previous){this.RetirePublishedDatabaseAssembly(previous,assemblyDirectory);}
        this.Write(()=>{
            this.Put<GenerationPromotion?>("generationPromotion",promotion.Id,null);
            this.公開校正を予約する(active);
        });
        this.公開校正の開始を通知する(promotion.Id);
    }

    internal static DatabasePlacement ReadPlacement(string directory,string name,string relative,long version){
        try{
            SourceWorkspace.CheckLinks(directory);
            var path=Path.Combine(directory,"manifest.json");SourceWorkspace.CheckLinks(path);
            using var input=File.OpenRead(path);
            if(input.Length>64L<<20){throw new InvalidDataException("公開世代の記録が大きすぎます。");}
            var manifest=JsonSerializer.Deserialize<ArtifactManifest>(input,ManagementJson.Options);
            if(manifest is null||manifest.Definition?.Kind!=DefinitionKind.Database||string.IsNullOrWhiteSpace(manifest.Definition.Id)||
                string.IsNullOrWhiteSpace(manifest.Definition.EntryType)||manifest.Definition.Source?.Files is null||
                manifest.PublishedVersion!=version||manifest.Sha256 is not {Length:64}||!manifest.Sha256.All(char.IsAsciiHexDigit)){
                throw new InvalidDataException("公開世代の記録が不正です。");
            }
            var definition=manifest.ReadDefinition(directory);
            string? error=null;
            try{ManagementPlacement.CheckData(directory);}
            catch(Exception failure) when(IsPlacementFailure(failure)){error=failure.Message;}
            return new(name,relative,version,definition,manifest.Sha256,error);
        }catch(Exception failure) when(IsPlacementFailure(failure)){
            return new(name,relative,version,null,"","公開世代を読み取れません。"+directory+" "+failure.Message);
        }
    }

    internal static bool IsPlacementFailure(Exception error)=>error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or COMException or ManagementException or ArgumentException;

    internal IEnumerable<T> PlacementRecords<T>(string kind){
        foreach(var subject in this.CatalogSubjects(kind)){
            if(this.Read<T>(kind,subject) is{} item){yield return item;}
        }
    }

    internal void LoadDatabasePlacement(){
        lock(this.gate){
            this.placementErrors.Clear();
            this.displacedPlacements.Clear();
            this.unregisteredPlacements=[];
            foreach(var removal in this.PlacementRecords<DatabaseGenerationRemoval>("databaseGenerationRemoval").ToArray()){
                try{this.RecoverDatabaseGenerationRemoval(removal);}
                catch(Exception error) when(IsPlacementFailure(error)){
                    var key=removal.OperationId.ToString("N");
                    if(this.Read<OperationInfo>("operation",key) is{} operation){
                        this.Write(()=>this.Put("operation",key,operation with{State=OperationState.Failed,Error="世代の削除を完了できません。"+error.Message}));
                    }
                    if(this.Read<DefinitionVersion>("active",removal.DatabaseId) is not null){this.placementErrors[removal.DatabaseId]=error.Message;}
                }
            }
            foreach(var pending in this.PlacementRecords<GenerationPromotion>("generationPromotion").ToArray()){
                try{this.CompletePromotion(pending);}
                catch(Exception error) when(IsPlacementFailure(error)){this.placementErrors[pending.Id]=error.Message;}
            }
            var records=this.PlacementRecords<DefinitionVersion>("active").ToArray();
            var databases=records.Where(item=>item.Definition.Kind==DefinitionKind.Database).ToDictionary(item=>item.Definition.Id,StringComparer.Ordinal);
            var names=OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
            var byName=databases.Values.Where(IsPublishedDatabasePath).ToLookup(item=>{
                _=TryNamedGeneration(item.StoragePath,out var entry,out _);
                return entry;
            },names);
            var root=Path.Combine(this.Root,"generations");
            if(!Directory.Exists(root)){return;}
            SourceWorkspace.CheckLinks(root);
            var entries=Directory.EnumerateFileSystemEntries(root).Select(path=>{
                var name=Path.GetFileName(path);
                return OperatingSystem.IsWindows()&&name.EndsWith(".lnk",StringComparison.OrdinalIgnoreCase)?name[..^4]:name;
            }).Where(ManagementPlacement.IsEntryName).Distinct(names);
            var placements=new List<DatabasePlacement>();
            foreach(var entry in entries){
                var logical=Path.Combine(root,entry);
                var relative=Path.Combine("generations",entry);
                try{
                    var directory=ManagementPlacement.DirectoryPath(logical,allowShortcut:true);
                    var generations=Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName)
                        .Select(folder=>(Folder:folder!,Version:ManagementPlacement.TryVersionDirectory(folder!,out var number)?number:0))
                        .Where(item=>item.Version>0).OrderByDescending(item=>item.Version).ToArray();
                    if(generations.Length==0){
                        if(byName[entry].Any(item=>TryNamedGeneration(item.StoragePath,out _,out var folder)&&ManagementPlacement.TryVersionDirectory(folder,out _))){
                            placements.Add(new(entry,relative,0,null,"","公開世代がありません。"+logical));
                        }
                        continue;
                    }
                    foreach(var generation in generations){
                        var placement=ReadPlacement(Path.Combine(directory,generation.Folder),entry,Path.Combine(relative,generation.Folder),generation.Version);
                        if(placement.Definition is{} definition){
                            if(this.Read<string>("retiredDatabase",definition.Id) is not null){continue;}
                            if(this.Read<RetiredDatabaseEntry>("retiredEntry",entry)==new RetiredDatabaseEntry(definition.Id,placement.RelativePath)){break;}
                        }
                        placements.Add(placement);break;
                    }
                }catch(Exception error) when(IsPlacementFailure(error)){
                    placements.Add(new(entry,relative,0,null,"",error.Message));
                }
            }
            var duplicates=placements.Where(item=>item.Definition is not null).ToLookup(item=>item.Definition!.Id,StringComparer.Ordinal);
            var namesTaken=placements.Select(item=>item.Name).ToHashSet(names);
            var unmatched=new List<DatabasePlacement>();
            var changes=new List<(DefinitionVersion? Before,DefinitionVersion After)>();
            var selected=new HashSet<string>(StringComparer.Ordinal);
            foreach(var placement in placements){
                var id=placement.Definition?.Id;
                DefinitionVersion? before=null;
                if(id is not null){databases.TryGetValue(id,out before);}
                var error=placement.Error;
                if(before is not null&&!IsPublishedDatabasePath(before)){
                    error="旧形式のDBの管理記録が残っています。新しい管理領域を使用してください。"+placement.RelativePath;
                }
                if(id is not null&&duplicates[id].Count()>1){
                    error="同じDB IDの入口が複数あります。"+string.Join(" / ",duplicates[id].Select(item=>item.RelativePath));
                }
                if(error is not null){
                    if(before is not null){this.placementErrors[before.Definition.Id]=error;}
                    foreach(var prior in byName[placement.Name]){this.placementErrors[prior.Definition.Id]=error;}
                    if(!byName[placement.Name].Any()){unmatched.Add(placement with{Error=error});}
                    continue;
                }
                if(id is null||this.placementErrors.ContainsKey(id)){continue;}
                try{
                    var generation=ManagementPlacement.GenerationPath(this.Root,placement.RelativePath);
                    _=this.PublishDatabaseAssembly(placement.Name,generation);
                }catch(Exception failure)when(IsPlacementFailure(failure)){
                    this.placementErrors[id]=failure.Message;
                    unmatched.Add(placement with{Error=failure.Message});
                    continue;
                }
                selected.Add(id);
                var stored=this.Read<DefinitionVersion>("version",id+":"+placement.Version);
                // 同じ公開世代を再検出したときは、名前変更APIで確定したカタログ名を維持する。
                var name=before is not null&&before.StoragePath==placement.RelativePath&&before.Version==placement.Version&&
                    before.ArtifactHash==placement.ArtifactHash&&(names.Equals(before.Database,placement.Name)||!namesTaken.Contains(before.Database))?before.Database:placement.Name;
                var after=new DefinitionVersion(placement.Definition!,placement.Version,stored?.Owner??before?.Owner??"",
                    stored?.CreatedAt??before?.CreatedAt??DateTimeOffset.UtcNow,placement.ArtifactHash,placement.RelativePath){Database=name,AppliedDraftRevision=stored?.AppliedDraftRevision};
                if(before is null||before.StoragePath!=after.StoragePath||before.Database!=after.Database||
                    before.Version!=after.Version||before.ArtifactHash!=after.ArtifactHash||before.Definition.Hash()!=after.Definition.Hash()){
                    changes.Add((before,after));
                }
            }
            var acceptedNames=placements.Where(item=>item.Definition is{} definition&&selected.Contains(definition.Id))
                .Select(item=>item.Name).ToHashSet(names);
            foreach(var item in databases.Values){
                if(selected.Contains(item.Definition.Id)||!TryNamedGeneration(item.StoragePath,out var entry,out _)||!namesTaken.Contains(entry)){continue;}
                this.placementErrors.TryAdd(item.Definition.Id,"入口を使用する公開DBが変わりました。"+Path.Combine(root,entry));
                if(acceptedNames.Contains(entry)){this.displacedPlacements.Add(item.Definition.Id);}
            }
            this.ApplyPlacementChanges(changes,records,names);
            foreach(var change in changes){
                if(change.Before is not{} old){continue;}
                if(old.Database!=change.After.Database){this.RenameUnpublishedQueryDrafts(old.Database,change.After.Database);}
                if(TryNamedGeneration(old.StoragePath,out var previousEntry,out _)
                    &&TryNamedGeneration(change.After.StoragePath,out var currentEntry,out _)
                    &&!names.Equals(previousEntry,currentEntry)){
                    try{
                        var generation=ManagementPlacement.GenerationPath(this.Root,change.After.StoragePath);
                        var manifest=ReadDatabaseAssemblyManifest(generation);
                        if(manifest.PublishDatabaseAssembly){
                            this.RetirePublishedDatabaseAssembly(old.StoragePath,this.AssemblyRoot(currentEntry,manifest),generation);
                        }
                    }catch(Exception failure)when(IsPlacementFailure(failure)){
                        this.placementErrors[change.After.Definition.Id]=failure.Message;
                    }
                }
            }
            this.unregisteredPlacements=unmatched.ToArray();
        }
    }

    private void ApplyPlacementChanges(List<(DefinitionVersion? Before,DefinitionVersion After)> changes,DefinitionVersion[] records,StringComparer names){
        if(changes.Count==0){return;}
        var renames=changes.Where(change=>change.Before is{} before&&before.Database!=change.After.Database)
            .ToDictionary(change=>change.Before!.Database,change=>change.After.Database,names);
        var claimed=changes.Select(change=>change.After.Database).ToHashSet(names);
        var historicalPaths=changes.Where(change=>change.Before is{} before&&TryNamedGeneration(before.StoragePath,out var entry,out _)&&
            TryNamedGeneration(change.After.StoragePath,out var next,out _)&&entry!=next)
            .ToDictionary(change=>change.After.Definition.Id,change=>change.After.StoragePath,StringComparer.Ordinal);
        // 既存の名前指定の権限は、以前の公開記録のDB IDから今回の入口へ一括で結び直す。
        // 未関連の名前指定の権限が、新しく発見したDBに適用されることを防ぐ。
        this.Write(()=>{
            foreach(var account in this.PlacementRecords<UserAccount>("user").ToArray()){
                var grants=account.Grants.Where(grant=>grant.Database=="*"||renames.ContainsKey(grant.Database)||!claimed.Contains(grant.Database)||
                    changes.Any(change=>change.Before is{} before&&names.Equals(before.Database,grant.Database)&&names.Equals(before.Database,change.After.Database)))
                    .Select(grant=>renames.TryGetValue(grant.Database,out var renamed)?grant with{Database=renamed}:grant).ToArray();
                if(!grants.SequenceEqual(account.Grants)){this.Put("user",Normalize(account.Name),account with{Grants=grants});}
            }
            foreach(var query in records.Where(item=>item.Definition.Kind==DefinitionKind.Query)){
                if(renames.TryGetValue(query.Database,out var name)){this.Put("active",query.Definition.Id,query with{Database=name});}
            }
            foreach(var origin in this.PlacementRecords<AuditOrigin>("auditOrigin").ToArray()){
                var relocated=Relocate(origin.DefinitionId,origin.StoragePath);
                if(relocated!=origin.StoragePath){this.Put("auditOrigin",origin.WalId.ToString("N"),origin with{StoragePath=relocated});}
            }
            foreach(var version in this.PlacementRecords<DefinitionVersion>("version").ToArray()){
                var relocated=Relocate(version.Definition.Id,version.StoragePath);
                if(relocated!=version.StoragePath){this.Put("version",version.Definition.Id+":"+version.Version,version with{StoragePath=relocated});}
            }
            foreach(var (_,after) in changes){
                this.Put("version",after.Definition.Id+":"+after.Version,after);
                this.Put("active",after.Definition.Id,after);
            }
        });
        string Relocate(string id,string relative){
            if(historicalPaths.TryGetValue(id,out var next)&&TryNamedGeneration(next,out var entry,out _)&&
                TryNamedGeneration(relative,out var oldEntry,out var folder)&&
                changes.Any(change=>change.After.Definition.Id==id&&change.Before is{} before&&
                    TryNamedGeneration(before.StoragePath,out var priorEntry,out _)&&oldEntry==priorEntry)){
                return Path.Combine("generations",entry,folder);
            }
            return relative;
        }
    }
}
