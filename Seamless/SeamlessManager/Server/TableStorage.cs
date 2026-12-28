using System.Text.Json;
using Seamless.Database;
using ExecutionStore=Seamless.Execution.Store;

namespace Seamless.Management.Server;

internal sealed record TableStorageLocation(string Table,string Root,Guid Allocation);

internal sealed record TableStorageLayout(Guid Id,bool Bundled,TableStorageLocation[] Locations);

internal sealed class TableStorage{
    internal const string LayoutFile="table-storage-layout.json";
    private const string BundleDirectory="external-tables";
    private const string OwnerFile="owner.txt";
    private static readonly StringComparer PathComparer=OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
    private readonly Dictionary<string,Dictionary<string,string>> configured=new(StringComparer.Ordinal);

    internal TableStorage(string managementRoot){
        var path=Path.Combine(managementRoot,"table-storage.json");
        if(!File.Exists(path)){return;}
        SourceWorkspace.CheckLinks(path);
        using var file=File.OpenRead(path);
        CheckSize(file);
        using var json=JsonDocument.Parse(file);
        if(json.RootElement.ValueKind!=JsonValueKind.Object){throw Invalid(path,"DB名をキーにしたJSONオブジェクトを指定してください。");}
        foreach(var database in json.RootElement.EnumerateObject()){
            if(database.Value.ValueKind!=JsonValueKind.Object){throw Invalid(path,"テーブル名をキーにしたJSONオブジェクトを指定してください。"+database.Name);}
            var tables=new Dictionary<string,string>(StringComparer.Ordinal);
            if(!this.configured.TryAdd(database.Name,tables)){throw Invalid(path,"DB名が重複しています。"+database.Name);}
            foreach(var table in database.Value.EnumerateObject()){
                var root=table.Value.ValueKind==JsonValueKind.String?table.Value.GetString():null;
                if(string.IsNullOrWhiteSpace(table.Name)||string.IsNullOrWhiteSpace(root)||!Path.IsPathFullyQualified(root)){
                    throw Invalid(path,"DB・テーブルと絶対パスを指定してください。"+database.Name+"."+table.Name);
                }
                root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                if(Overlaps(root,managementRoot)||this.configured.Values.SelectMany(set=>set.Values).Any(other=>Overlaps(root,other))){
                    throw Invalid(path,"テーブルの保存先は管理領域および他のテーブルから分けてください。"+database.Name+"."+table.Name+" "+root);
                }
                if(!tables.TryAdd(table.Name,root)){throw Invalid(path,"テーブル名が重複しています。"+database.Name+"."+table.Name);}
            }
        }
    }

    internal Dictionary<string,string> Plan(string database,Definition definition,Type type,Type? previousType,TableStorageLayout? previous,
        IReadOnlyDictionary<string,string>? relocatedRoots=null){
        var result=new Dictionary<string,string>(StringComparer.Ordinal);
        this.configured.TryGetValue(database,out var settings);
        if(settings is null&&previous is null){return result;}
        var existing=previousType is null?new HashSet<string>(StringComparer.Ordinal):
            DatabaseTableDeclaration.Read(previousType).Select(table=>table.Path).ToHashSet(StringComparer.Ordinal);
        foreach(var table in DatabaseTableDeclaration.Read(type)){
            var name=table.Path;
            var oldName=definition.Migration?.Tables.FirstOrDefault(mapping=>mapping.Target==name)?.Source??name;
            var prior=previous?.Locations.FirstOrDefault(location=>location.Table==oldName)?.Root;
            var effective=relocatedRoots?.GetValueOrDefault(oldName)??prior;
            var configuredRoot=settings?.GetValueOrDefault(name);
            var added=definition.Migration?.NewTables?.Contains(name,StringComparer.Ordinal)==true||!existing.Contains(oldName);
            if(!added&&configuredRoot is not null&&!PathComparer.Equals(prior,configuredRoot)&&!PathComparer.Equals(effective,configuredRoot)){
                throw new ManagementException("TableStorage","公開済みテーブルの保存先は変更できません。"+database+"."+name+" "+configuredRoot);
            }
            var root=added?configuredRoot:effective;
            if(root is not null){result.Add(name,root);}
        }
        return result;
    }

    internal bool HasConfiguration(string database)=>this.configured.TryGetValue(database,out var tables)&&tables.Count>0;

    internal static Guid? Allocate(string generation,IReadOnlyDictionary<string,string> placements){
        if(placements.Count==0){return null;}
        var id=Guid.NewGuid();
        var locations=new List<TableStorageLocation>();
        foreach(var (table,root) in placements.OrderBy(item=>item.Key,StringComparer.Ordinal)){
            locations.Add(AllocateLocation(id,table,root));
        }
        SourceWorkspace.Atomic(Path.Combine(generation,LayoutFile),JsonSerializer.Serialize(new TableStorageLayout(id,false,locations.ToArray()),ManagementJson.Options));
        return id;
    }

    private static TableStorageLocation AllocateLocation(Guid layoutId,string table,string root,Guid? allocationId=null){
        var location=MoveLocation(table,root,allocationId??Guid.NewGuid());
        var allocation=AllocationPath(location);
        var staging=Path.Combine(location.Root,".store-allocation-"+Guid.NewGuid().ToString("N"));
        var stagedOwner=Path.Combine(staging,OwnerFile);
        var stagedData=Path.Combine(staging,"data");
        var created=false;
        try{
            SourceWorkspace.CheckLinks(allocation);
            SourceWorkspace.CheckLinks(staging);
            if(Path.Exists(allocation)||Path.Exists(staging)){throw new IOException("保存先の割り当てが既に存在します。");}
            Directory.CreateDirectory(staging);
            created=true;
            using(var owner=new FileStream(stagedOwner,FileMode.CreateNew,FileAccess.Write,FileShare.Read)){
                using var writer=new StreamWriter(owner,leaveOpen:true);writer.Write(Owner(layoutId,location));writer.Flush();owner.Flush(true);
            }
            Directory.CreateDirectory(stagedData);
            Directory.Move(staging,allocation);
            created=false;
            return location;
        }catch(Exception error) when(error is IOException or UnauthorizedAccessException){
            throw Invalid(root,"テーブル「"+table+"」の保存先を準備できません。"+error.Message);
        }finally{
            if(created){
                try{
                    SourceWorkspace.CheckLinks(staging);
                    if(Directory.Exists(stagedData)){Directory.Delete(stagedData);}
                    File.Delete(stagedOwner);
                    Directory.Delete(staging);
                }catch(Exception error) when(error is IOException or UnauthorizedAccessException){
                    // 予期しない内容がある作業領域を再帰削除せず、割り当て失敗を返す。
                }
            }
        }
    }

    internal static string AllocateMove(TableStorageLayout layout,string table,string root,Guid? allocationId=null){
        if(!layout.Locations.Any(location=>location.Table==table)){throw Invalid(root,"専用ストアがないテーブルです。"+table);}
        return Path.Combine(AllocationPath(AllocateLocation(layout.Id,table,root,allocationId)),"data");
    }

    private static TableStorageLocation MoveLocation(string table,string root,Guid allocation){
        if(allocation==Guid.Empty){throw Invalid(root,"ストア移動の割り当て ID が不正です。");}
        return new(table,Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)),allocation);
    }

    internal static bool IsMovePublished(string generation,TableStorageLayout layout,string table,string root,Guid allocation){
        var location=MoveLocation(table,root,allocation);
        if(!ReadPublishedPaths(generation).TryGetValue(table,out var path)||
            !PathComparer.Equals(path,Path.Combine(AllocationPath(location),"data"))){return false;}
        _=DataPath(generation,layout with{Bundled=false},location);
        return true;
    }

    internal static bool IsOwnedExternalAllocation(string path)=>TryExternalLocation("",path,out _);

    internal static string? DetachRetiredAllocation(string generation,TableStorageLayout layout,string table,string source,Guid request,
        string? activeGeneration=null,IReadOnlyCollection<string>? activeStores=null){
        if(!TryExternalLocation(table,source,out var location)||request==Guid.Empty){throw Invalid(source,"回収する専用割り当てが不正です。");}
        var original=AllocationPath(location!);
        var retired=original+".retired-"+request.ToString("N");
        var paths=ReadPublishedPaths(generation);
        if(!paths.ContainsKey(table)||ProtectedGeneration(generation)||EffectiveLocations(generation,layout,paths).Any(item=>ProtectedPath(item.Path))||
            activeGeneration is not null&&ProtectedGeneration(activeGeneration)||activeStores is not null&&activeStores.Any(ProtectedPath)){
            throw Invalid(source,"現在使用中のストアは回収できません。");
        }
        SourceWorkspace.CheckLinks(original);
        SourceWorkspace.CheckLinks(retired);
        if(Directory.Exists(retired)){
            if(Path.Exists(original)){throw Invalid(source,"元の割り当てと回収中の割り当てが同時に存在します。");}
            CheckRetiredContents(retired,Owner(layout.Id,location!),allowEmpty:true);
            return retired;
        }
        if(Path.Exists(retired)){throw Invalid(retired,"回収用の名前に別のファイルがあります。");}
        if(!Path.Exists(original)){return null;}
        CheckRetiredContents(original,Owner(layout.Id,location!),allowEmpty:false);
        Directory.Move(original,retired);
        return retired;

        bool ProtectedGeneration(string path)=>ManagementPlacement.OverlapsGeneration(path,original)||ManagementPlacement.OverlapsGeneration(path,retired);
        bool ProtectedPath(string path)=>ManagementPlacement.Overlaps(path,original)||ManagementPlacement.Overlaps(path,retired);
    }

    internal static void DeleteRetiredAllocation(string retired,Guid layoutId,string table,string source,Guid request,CancellationToken cancellation){
        if(!TryExternalLocation(table,source,out var location)||request==Guid.Empty||
            !PathComparer.Equals(retired,AllocationPath(location!)+".retired-"+request.ToString("N"))){throw Invalid(source,"回収する専用割り当てが不正です。");}
        var owner=Path.Combine(retired,OwnerFile);
        CheckRetiredContents(retired,Owner(layoutId,location!),allowEmpty:true);
        foreach(var entry in Directory.EnumerateFileSystemEntries(retired)){
            cancellation.ThrowIfCancellationRequested();
            if(PathComparer.Equals(owner,entry)){continue;}
            if(Directory.Exists(entry)){Directory.Delete(entry,recursive:true);}else{File.Delete(entry);}
        }
        File.Delete(owner);
        Directory.Delete(retired);
    }

    private static void CheckRetiredContents(string directory,string expectedOwner,bool allowEmpty){
        SourceWorkspace.CheckLinks(directory);
        var owner=Path.Combine(directory,OwnerFile);
        SourceWorkspace.CheckLinks(owner);
        if(allowEmpty&&!File.Exists(owner)&&!Directory.EnumerateFileSystemEntries(directory).Any()){return;}
        if(!File.Exists(owner)||new FileInfo(owner).Length>4096||File.ReadAllText(owner)!=expectedOwner){throw Invalid(directory,"旧割り当ての所有記録が一致しません。");}
        var pending=new Stack<string>();
        pending.Push(directory);
        while(pending.TryPop(out var current)){
            foreach(var entry in Directory.EnumerateFileSystemEntries(current)){
                var attributes=File.GetAttributes(entry);
                if((attributes&FileAttributes.ReparsePoint)!=0){throw Invalid(entry,"回収対象にリンクがあります。");}
                if(!PathComparer.Equals(current,directory)&&PathComparer.Equals(Path.GetFileName(entry),OwnerFile)){
                    throw Invalid(entry,"回収対象に別の割り当ての所有記録があります。");
                }
                if((attributes&FileAttributes.Directory)!=0){pending.Push(entry);}
            }
        }
    }

    private static bool TryExternalLocation(string table,string path,out TableStorageLocation? location){
        location=null;
        if(!Path.IsPathFullyQualified(path)||!PathComparer.Equals(Path.GetFileName(path),"data")){return false;}
        var parent=Path.GetDirectoryName(path);
        var leaf=Path.GetFileName(parent);
        var root=Path.GetDirectoryName(parent);
        if(root is null||leaf is null||!leaf.StartsWith("seamless-",StringComparison.Ordinal)||!Guid.TryParseExact(leaf[9..],"N",out var id)||id==Guid.Empty){return false;}
        location=new(table,root,id);
        return PathComparer.Equals(path,Path.Combine(AllocationPath(location),"data"));
    }

    // 呼び出し側が公開世代を保持し、同じ表に対する配置確定と直列化する。
    internal static void DiscardUnpublishedMove(string generation,TableStorageLayout layout,string table,string root,Guid allocation){
        var location=MoveLocation(table,root,allocation);
        var directory=AllocationPath(location);
        SourceWorkspace.CheckLinks(directory);
        if(!Directory.Exists(directory)||IsMovePublished(generation,layout,table,root,allocation)){return;}
        var owner=Path.Combine(directory,OwnerFile);
        SourceWorkspace.CheckLinks(owner);
        if(!File.Exists(owner)||new FileInfo(owner).Length>4096||File.ReadAllText(owner)!=Owner(layout.Id,location)){
            throw Invalid(directory,"途中のストアの所有を確認できません。");
        }
        var pending=new Stack<string>();
        pending.Push(directory);
        while(pending.TryPop(out var current)){
            foreach(var entry in Directory.EnumerateFileSystemEntries(current)){
                var attributes=File.GetAttributes(entry);
                if((attributes&FileAttributes.ReparsePoint)!=0){throw Invalid(entry,"移動途中の領域にリンクがあります。");}
                if((attributes&FileAttributes.Directory)!=0){pending.Push(entry);}
            }
        }
        Directory.Delete(directory,recursive:true);
    }

    internal static TableStorageLayout? Read(string generation){
        var path=Path.Combine(generation,LayoutFile);
        if(!File.Exists(path)){return null;}
        SourceWorkspace.CheckLinks(path);
        using var file=File.OpenRead(path);
        CheckSize(file);
        var layout=JsonSerializer.Deserialize<TableStorageLayout>(file,ManagementJson.Options);
        if(layout is null||layout.Id==Guid.Empty||layout.Locations is not {Length:>0} entries||entries.Any(entry=>entry is null||string.IsNullOrWhiteSpace(entry.Table)||
            string.IsNullOrWhiteSpace(entry.Root)||!Path.IsPathFullyQualified(entry.Root)||entry.Allocation==Guid.Empty)||
            entries.Select(entry=>entry.Table).Distinct(StringComparer.Ordinal).Count()!=entries.Length||
            entries.Select(entry=>entry.Allocation).Distinct().Count()!=entries.Length){
            throw Invalid(path,"公開世代のテーブル別保存先が不正です。");
        }
        return layout;
    }

    internal static Dictionary<string,string>? OpenDirectories(string generation,Guid? expected){
        var layout=Read(generation);
        CheckIdentity(generation,layout,expected);
        return layout is null?null:EffectiveLocations(generation,layout).ToDictionary(item=>item.Location.Table,item=>item.Path,StringComparer.Ordinal);
    }

    internal static (TableStorageLocation Location,string Path)[] EffectiveLocations(string generation,TableStorageLayout layout)=>
        EffectiveLocations(generation,layout,ReadPublishedPaths(generation));

    private static (TableStorageLocation Location,string Path)[] EffectiveLocations(string generation,TableStorageLayout layout,IReadOnlyDictionary<string,string> paths){
        var replacements=ResolveRelocatedLocations(generation,layout,paths);
        return layout.Locations.Select(location=>replacements.TryGetValue(location.Table,out var relocated)
            ?(relocated,DataPath(generation,layout with{Bundled=false},relocated))
            :(location,DataPath(generation,layout,location))).ToArray();
    }

    internal static Dictionary<string,string> RelocatedRoots(string generation,TableStorageLayout layout){
        var relocated=ResolveRelocatedLocations(generation,layout,ReadPublishedPaths(generation));
        var externalLayout=layout with{Bundled=false};
        foreach(var location in relocated.Values){_=DataPath(generation,externalLayout,location);}
        return relocated.ToDictionary(pair=>pair.Key,pair=>pair.Value.Root,StringComparer.Ordinal);
    }

    private static IReadOnlyDictionary<string,string> ReadPublishedPaths(string generation){
        var directory=SharedStoreDirectory(generation);
        SourceWorkspace.CheckLinks(Path.Combine(directory,"store.json"));
        return ExecutionStore.ReadPublishedComponentDirectories(directory);
    }

    private static string SharedStoreDirectory(string generation)=>
        ManagementPlacement.DirectoryPath(Path.Combine(ManagementPlacement.DirectoryPath(Path.Combine(generation,"data")),"store-v2"));

    private static Dictionary<string,TableStorageLocation> ResolveRelocatedLocations(string generation,TableStorageLayout layout,IReadOnlyDictionary<string,string> paths){
        var result=new Dictionary<string,TableStorageLocation>(StringComparer.Ordinal);
        foreach(var (table,path) in paths){
            if(path is null||!Path.IsPathFullyQualified(path)||!layout.Locations.Any(location=>location.Table==table)){
                throw Invalid(generation,"確定済みの保存先が公開世代と一致しません。"+table);
            }
            var allocation=Path.GetDirectoryName(path);
            var leaf=Path.GetFileName(allocation);
            var root=allocation is null?null:Path.GetDirectoryName(allocation);
            if(root is null||!PathComparer.Equals(Path.GetFileName(path),"data")||leaf is null||
                !leaf.StartsWith("seamless-",StringComparison.Ordinal)||!Guid.TryParseExact(leaf[9..],"N",out var id)||id==Guid.Empty){
                throw Invalid(generation,"確定済みの保存先の割り当てが不正です。"+table);
            }
            result.Add(table,new(table,root,id));
        }
        return result;
    }

    internal static void Bundle(string source,string destination,CancellationToken cancellation){
        var layout=Read(source);
        var manifestPath=Path.Combine(source,"manifest.json");
        if(File.Exists(manifestPath)){
            SourceWorkspace.CheckLinks(manifestPath);
            using var file=File.OpenRead(manifestPath);
            if(file.Length>64L<<20){throw Invalid(manifestPath,"公開世代の記録が大きすぎます。");}
            using var manifest=JsonDocument.Parse(file);
            var expected=manifest.RootElement.TryGetProperty("tableStorageId",out var value)?value.GetGuid():(Guid?)null;
            CheckIdentity(source,layout,expected);
        }
        if(layout is null){return;}
        var paths=ReadPublishedPaths(source);
        var locations=EffectiveLocations(source,layout,paths);
        if(layout.Bundled&&paths.Count==0){return;}
        foreach(var (location,from) in locations){
            if(layout.Bundled&&!paths.ContainsKey(location.Table)){continue;}
            var to=BundlePath(destination,location);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            NativeRuntime.CopyGenerationDirectory(from,to,cancellation,bundleTables:false);
        }
        ExecutionStore.UseBundledComponentDirectories(SharedStoreDirectory(destination),paths);
        SourceWorkspace.Atomic(Path.Combine(destination,LayoutFile),JsonSerializer.Serialize(
            layout with{Bundled=true,Locations=locations.Select(item=>item.Location).ToArray()},ManagementJson.Options));
    }

    private static string DataPath(string generation,TableStorageLayout layout,TableStorageLocation location){
        var path=layout.Bundled?BundlePath(generation,location):Path.Combine(AllocationPath(location),"data");
        try{
            SourceWorkspace.CheckLinks(path);
            if(!Directory.Exists(path)){throw new DirectoryNotFoundException(path);}
            if(!layout.Bundled){
                var owner=Path.Combine(AllocationPath(location),OwnerFile);
                SourceWorkspace.CheckLinks(owner);
                if(new FileInfo(owner).Length>4096||File.ReadAllText(owner)!=Owner(layout.Id,location)){throw new InvalidDataException("所有記録が一致しません。");}
            }
            return path;
        }catch(Exception error) when(error is IOException or InvalidDataException or UnauthorizedAccessException){
            throw Invalid(path,"テーブル「"+location.Table+"」の保存先を開けません。"+error.Message);
        }
    }

    private static string AllocationPath(TableStorageLocation location)=>Path.Combine(location.Root,"seamless-"+location.Allocation.ToString("N"));
    private static string BundlePath(string generation,TableStorageLocation location)=>Path.Combine(generation,BundleDirectory,location.Allocation.ToString("N"));
    private static string Owner(Guid id,TableStorageLocation location)=>id.ToString("N")+"\n"+location.Allocation.ToString("N")+"\n"+location.Table;
    private static void CheckIdentity(string generation,TableStorageLayout? layout,Guid? expected){
        if(layout?.Id!=expected){throw Invalid(generation,"公開世代のテーブル別保存先の記録が一致しません。");}
    }
    private static bool Overlaps(string first,string second)=>Contains(first,second)||Contains(second,first);
    private static bool Contains(string root,string path){
        var relative=Path.GetRelativePath(root,path);
        return !Path.IsPathRooted(relative)&&relative!=".."&&!relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal);
    }
    private static void CheckSize(FileStream file){if(file.Length>4L<<20){throw Invalid(file.Name,"テーブル別保存先の記録が大きすぎます。");}}
    private static ManagementException Invalid(string path,string message)=>new("TableStorage",message+" ["+path+"]");
}
