using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Seamless.Collections;
namespace Seamless.Execution;
/// <summary>
/// 保存場所・寿命・メモリとディスクの上限を持つ共通ストア。
/// エンジン(Partitioned / Persisted)は拡張メソッドでこのストアからデータ本体を作り、<see cref="Register{T}"/> で子資源として登録する。
/// 永続ストアは <see cref="Save"/> を呼んだ時点だけが確定し、破棄しただけでは確定しない。
/// </summary>
public sealed class Store:IDisposable{
    private static readonly ActivitySource CheckpointActivities=new("Seamless.Checkpoint.Store");
    internal const string FormatName="seamless-store-v1";
    private const string ManifestFileName="store.json";
    internal const string PreparedPlacementFileName=ManifestFileName+".placement.tmp";
    private const string LockFileName="store.lock";
    private const string DataDirectoryName="data";
    private readonly object gate=new();
    private readonly SemaphoreSlim placementPreparation=new(1);
    private readonly List<IStoreComponent> components=[];
    // まだ開いていない(登録していない)子資源の名前。保存のとき、前の保存の状態をそのまま引き継ぐ(使う表だけを開くため、2026-11-16)。
    private readonly HashSet<string> unopened=new(StringComparer.Ordinal);
    // 子資源の名前と、データのフォルダーの名前。
    private readonly Dictionary<string,string> folders=new(StringComparer.Ordinal);
    private readonly List<Checkpoint> checkpoints;
    // 開いたときに読んだ、保存の形の記録。まだ保存がなければ null。保存のたびに今の版を足す。
    private SavedFormat? saved;
    // 開いた子資源の、今の版での行の形。
    private readonly Dictionary<string,RowShape> rows=new(StringComparer.Ordinal);
    private readonly FileStream? lockStream;
    private FileStream? manifestReadLease;
    private readonly string? directoryPath;
    // 読むだけの入口で開いたとき、元の保存のフォルダー。directoryPath は、破棄で消す写し。
    private readonly string? readingFrom;
    private Checkpoint? current;
    private bool disposed;
    private ExecutionScope? parentOwner;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string,ProfileResolution> profiles=new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string,Growth.Event> growthDecisions=new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentQueue<Growth.Event> growthEvents=new();
    private Store(StoreKind kind,string? directoryPath,StoreLimits? limits,FileStream? lockStream,Manifest? manifest,StoreOptions? options=null,ResourceBudget? parentBudget=null,string? readingFrom=null){
        this.Kind=kind;
        this.directoryPath=directoryPath;
        this.readingFrom=readingFrom;
        this.Limits=limits??new();
        this.Options=options??new();
        this.Budget=parentBudget?.CreateChild(this.Limits.MemoryBytes,this.Limits.DiskBytes)??new(this.Limits.MemoryBytes,this.Limits.DiskBytes);
        this.lockStream=lockStream;
        this.saved=manifest?.Saved;
        this.checkpoints=manifest?.Checkpoints??[];
        if(this.checkpoints.Count>0){
            this.current=this.checkpoints[^1];
        }
    }
    /// <summary>一時ストアを作る。フォルダは <paramref name="temporaryDirectory"/>(省略時は %TEMP%/Seamless/Store)の下に作り、破棄で全削除する。</summary>
    public static Store CreateTemporary(StoreLimits? limits=null,string? temporaryDirectory=null,StoreOptions? options=null,ResourceBudget? parentBudget=null){
        var lease=CreateOwnedDirectory(TemporaryRoot(temporaryDirectory),out var directory);
        try{
            return new(StoreKind.Temporary,directory,limits,lease,null,options,parentBudget);
        }catch{
            OwnedDirectory.Delete(directory,lease);
            throw;
        }
    }
    private static string TemporaryRoot(string? temporaryDirectory){
        if(string.IsNullOrWhiteSpace(temporaryDirectory)){
            return Path.Combine(Path.GetTempPath(),"Seamless","Store");
        }else{
            return Path.GetFullPath(temporaryDirectory);
        }
    }
    /// <summary>破棄で消すフォルダーを作り、持ち主の錠を返す。異常終了で残ったものは <see cref="TemporaryResourceRecovery"/> が消す。</summary>
    private static FileStream CreateOwnedDirectory(string root,out string directory){
        var id="store-"+Guid.NewGuid().ToString("N");
        directory=Path.Combine(root,id);
        Directory.CreateDirectory(directory);
        FileStream? lease=null;
        try{
            lease=new(Path.Combine(directory,"owner.lock"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.Delete);
            File.WriteAllText(Path.Combine(directory,"owner.json"),JsonSerializer.Serialize(new{Format=FormatName,Id=id,ProcessId=Environment.ProcessId,CreatedAt=DateTimeOffset.UtcNow}));
            return lease;
        }catch{
            lease?.Dispose();
            Directory.Delete(directory,true);
            throw;
        }
    }

    /// <summary>FLinq が展開した共通 Where の作業ストアを、実行ホストの計測済み配置で開く。</summary>
    public static Store CreateTemporaryForSharedWhere<T>(IEnumerable<T> source,string queryShape){
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(queryShape);
        var limits=new StoreLimits();
        var storage=source as IQueryStorageSource;
        QuerySpillPlacementChoice placement=new(null,"SharedWhereCalibrationIneligible");
        if(typeof(T)==typeof(int)){
            placement=QuerySpillPlacement.SelectPlacement(storage,storage?.StorageBudget,QuerySpillPlacement.SharedWhere,queryShape,
                Path.Combine(Path.GetTempPath(),"Seamless","Store"),limits.MemoryBytes,limits.DiskBytes);
        }
        var store=CreateTemporary(limits:limits,temporaryDirectory:placement.Directory,parentBudget:storage?.StorageBudget);
        try{
            QuerySpillPlacement.RecordOpened("SharedWhereStorePlacement",placement);
            return store;
        }catch{store.Dispose();throw;}
    }
    /// <summary>
    /// 永続ストアを開く。フォルダが無ければ作る。開いている間は排他ロックを持ち、同じフォルダを二重に開くと <see cref="IOException"/>。
    /// 違う大きい版の .NET で保存したものは、ファイルを変えずに <see cref="InvalidDataException"/>。
    /// </summary>
    public static Store Open(string directory,StoreLimits? limits=null,StoreOptions? options=null,ResourceBudget? parentBudget=null){
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var fullPath=Path.GetFullPath(directory);
        // ロックのファイルを作る前に、開いてよい版かを確かめる。ロックを取った後に、もう1度読む
        _=ReadManifest(fullPath);
        Directory.CreateDirectory(fullPath);
        var lease=new FileStream(Path.Combine(fullPath,LockFileName),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        try{
            return new(StoreKind.Persistent,fullPath,limits,lease,ReadManifest(fullPath),options,parentBudget);
        }catch{
            lease.Dispose();
            throw;
        }
    }
    /// <summary>
    /// 既存のロックとマニフェストを必須として開く読取復旧用の入口。欠損した保存先を新規ストアとして作らない。
    /// マニフェストの読取handleを破棄まで保持するため、書込・Saveを行う用途では<see cref="Open"/>を使用する。
    /// </summary>
    public static Store OpenExisting(string directory,StoreLimits? limits=null,StoreOptions? options=null,ResourceBudget? parentBudget=null){
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var fullPath=Path.GetFullPath(directory);
        var lease=new FileStream(Path.Combine(fullPath,LockFileName),FileMode.Open,FileAccess.ReadWrite,FileShare.None);
        FileStream? manifestFile=null;
        try{
            // Windowsでは開いている間のマニフェスト削除・差替えも防ぐ。Linuxのunlinkはこの共有指定では防げない。
            manifestFile=new(Path.Combine(fullPath,ManifestFileName),FileMode.Open,FileAccess.Read,FileShare.Read);
            var manifest=JsonSerializer.Deserialize<Manifest>(manifestFile);
            return new(StoreKind.Persistent,fullPath,limits,lease,CheckManifest(manifest,Path.Combine(fullPath,ManifestFileName)),options,parentBudget){manifestReadLease=manifestFile};
        }catch{manifestFile?.Dispose();lease.Dispose();throw;}
    }
    /// <summary>
    /// 違う大きい版の .NET で保存したものも含めて、最後に保存した時点の行を読むための入口。データの移行と救出だけで使う。
    /// 最後の保存のファイルを一時フォルダーへ写し、写しを開く。元のフォルダーには何も書かず、写している間は、ほかのプログラムに開かせない。写しは破棄で消す。
    /// 保存形式の番号と行の形の違いは、<see cref="Open"/> と同じく断る。見本で確かめられない子資源の名前は <see cref="Unverified"/> に入れる。
    /// 保存はできない。DB の取引の記録（WAL）は当てないので、最後の保存より後の取引の行は入らない。
    /// 行は列挙で読む。Persisted の作業用の集合をキーで引く処理は、.NET の <c>GetHashCode</c> に頼るので、違う版では見つからないことがある。
    /// </summary>
    /// <param name="temporaryDirectory">写しを置く場所。元の保存と同じ大きさの空きが要る。写しの大きさは <paramref name="limits"/> では調べない。省略時は %TEMP%/Seamless/Store。</param>
    internal static Store OpenForReading(string directory,StoreLimits? limits=null,string? temporaryDirectory=null,StoreOptions? options=null,ResourceBudget? parentBudget=null){
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var source=Path.GetFullPath(directory);
        var lockPath=Path.Combine(source,LockFileName);
        FileStream? sourceLock;
        try{
            sourceLock=new(lockPath,FileMode.Open,FileAccess.Read,FileShare.None);
        }catch(FileNotFoundException){
            // バックアップの写しには、錠のファイルがない。作ると元のフォルダーが変わるので、作らずに読む
            sourceLock=null;
        }
        using(sourceLock){
            if(ReadManifest(source,ignoresDotnet:true) is not {Checkpoints:[..,{} latest]} manifest){
                throw new InvalidDataException($"保存の目録がないか、保存が1つもありません。場所: {source}");
            }else{
            }
            var folders=FindComponentFolders(source,latest,options);
            var root=TemporaryRoot(temporaryDirectory);
            foreach(var folder in folders.Values.Prepend(source)){
                if(!Path.GetRelativePath(folder,root).StartsWith("..",StringComparison.Ordinal)&&!Path.IsPathFullyQualified(Path.GetRelativePath(folder,root))){
                    throw new ArgumentException($"写しを置く場所が、元の保存の中にあります。元の保存: {folder}、写しを置く場所: {root}",nameof(temporaryDirectory));
                }else{
                }
            }
            var lease=CreateOwnedDirectory(root,out var copy);
            try{
                var data=Path.Combine(copy,DataDirectoryName);
                foreach(var (name,folder) in folders){
                    CopyFolder(folder,Path.Combine(data,ComponentDirectory.Resolve(data,name)));
                }
                if(sourceLock is null&&File.Exists(lockPath)){
                    throw new IOException($"写している間に、ほかのプログラムがこの保存を開きました。場所: {source}");
                }else{
                }
                return new(StoreKind.Persistent,copy,limits,lease,manifest with{Checkpoints=[latest with{ComponentDirectories=null}]},(options??new()) with{ComponentDirectories=null},parentBudget,source);
            }catch{
                OwnedDirectory.Delete(copy,lease);
                throw;
            }
        }
    }
    /// <summary>保存した子資源の名前と、ファイルのあるフォルダー。目録に入る状態だけで、ファイルを持たない子資源は入れない。</summary>
    private static Dictionary<string,string> FindComponentFolders(string source,Checkpoint checkpoint,StoreOptions? options){
        var data=Path.Combine(source,DataDirectoryName);
        var folders=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var name in checkpoint.Components.Keys){
            string? external=null;
            if(checkpoint.ComponentDirectories?.TryGetValue(name,out external)==true||options?.ComponentDirectories?.TryGetValue(name,out external)==true){
                if(external is null||!Path.IsPathFullyQualified(external)||!Directory.Exists(external)){
                    throw new DirectoryNotFoundException($"'{name}' の保存したファイルのフォルダーがありません。場所: {external}");
                }else{
                    folders.Add(name,external);
                }
            }else if(Path.Combine(data,ComponentDirectory.Resolve(data,name)) is var folder&&Directory.Exists(folder)){
                folders.Add(name,folder);
            }else{
                // ファイルを使う子資源なら、作るときに GetComponentDirectory が断る
            }
        }
        return folders;
    }
    private static void CopyFolder(string from,string to){
        Directory.CreateDirectory(to);
        foreach(var file in Directory.EnumerateFiles(from)){
            var copied=Path.Combine(to,Path.GetFileName(file));
            File.Copy(file,copied);
            // 読み取り専用のファイルも、写しは書ける形で開く
            File.SetAttributes(copied,FileAttributes.Normal);
        }
        foreach(var child in Directory.EnumerateDirectories(from)){
            CopyFolder(child,Path.Combine(to,Path.GetFileName(child)));
        }
    }
    /// <summary>最後の保存にある子資源のうち、行の形の記録がないか、読み戻せない見本があり、違う版で正しく読めるかを確かめられないものの名前。</summary>
    internal IReadOnlyList<string> Unverified{
        get{
            lock(this.gate){
                return [..(this.current?.Components.Keys??Enumerable.Empty<string>()).Where(name=>this.saved?.Rows.GetValueOrDefault(name)?.SamplesAreComplete!=true)];
            }
        }
    }
    /// <summary>
    /// 子資源が保存した型の名前が、今の型の名前と同じか。型の名前には .NET の DLL の版が入るので、読むだけの入口（<see cref="OpenForReading"/>）では、その版の違いを止めない。
    /// </summary>
    internal bool IsSameType(string? saved,string current){
        if(this.readingFrom is null||saved is null){
            return saved==current;
        }else{
            return PersistedTypeIdentity.IsSameExceptDotnet(saved,current);
        }
    }
    /// <summary>ディスクを使わないストアを作る。保存はできない。</summary>
    public static Store CreateMemory(StoreLimits? limits=null,StoreOptions? options=null,ResourceBudget? parentBudget=null)=>new(StoreKind.Memory,null,limits,null,null,options,parentBudget);
    internal static Store CreateWork(ExecutionScope owner,StoreLimits limits,string temporaryDirectory,StoreOptions? options){
        var store=CreateTemporary(limits,temporaryDirectory,options,owner.Budget);
        store.parentOwner=owner;
        try{owner.Own(store);return store;}
        catch{store.Dispose();throw;}
    }
    public StoreOptions Options{get;}
    public IReadOnlyDictionary<string,ProfileResolution> ResolvedProfiles=>new Dictionary<string,ProfileResolution>(this.profiles,StringComparer.Ordinal);
    public IReadOnlyList<Growth.Event> GrowthEvents=>this.growthEvents.ToArray();
    public IReadOnlyDictionary<string,Growth.Event> GrowthDecisions=>new Dictionary<string,Growth.Event>(this.growthDecisions,StringComparer.Ordinal);
    public ProfileResolution ResolveProfile(string component,string backend,string elementType,long expectedCount=0,ProfileSettings? explicitSettings=null,Growth.Policy? explicitGrowth=null,string io="BackendDefault"){
        ArgumentException.ThrowIfNullOrWhiteSpace(component);
        var resolution=ProfileResolver.Resolve(this.Options.Profile,
            new(backend,this.Kind,elementType,expectedCount,this.Options.Workload,this.Options.Environment,io,StorageKey:ProfileEnvironment.Storage(this.directoryPath)),
            this.Limits,explicitSettings,this.Options.Profiles,explicitGrowth??this.Options.ExplicitGrowth);
        this.profiles[component]=resolution;
        return resolution;
    }
    public Growth.Policy GetGrowth(string component){
        if(this.Options.ExplicitGrowth is not null){return this.Options.ExplicitGrowth;}
        if(this.profiles.TryGetValue(component,out var profile)&&profile.Growth is not null){
            return Growth.Policy.FromDescriptor(profile.Growth)??throw new InvalidOperationException("The resolved growth strategy is unavailable.");
        }
        return this.Options.Growth;
    }
    public ProfileSettings GetCurrentSettings(string component){
        var settings=this.profiles[component].Settings;
        foreach(var entry in this.growthEvents.Where(entry=>entry.Component==component||entry.Component==component+".log")){
            if(entry.Context.Resource==Growth.Resource.Index){settings=settings with{IndexBytes=entry.Decision.TargetBytes};}
            if(entry.Context.Resource==Growth.Resource.LogMemory){settings=settings with{LogMemoryBytes=entry.Decision.TargetBytes};}
        }
        return settings;
    }
    public void RecordGrowthDecision(string component,Growth.Context context,Growth.Decision decision,double? elapsedNanoseconds=null){
        var entry=new Growth.Event(component,DateTimeOffset.UtcNow,context,decision,elapsedNanoseconds);
        this.growthDecisions[component]=entry;
        if(decision.Status==Growth.Status.Grow){this.growthEvents.Enqueue(entry);}
    }
    public StoreKind Kind{get;}
    /// <summary>ストアのフォルダ。メモリストアでは null。</summary>
    public string? DirectoryPath=>this.directoryPath;
    public StoreLimits Limits{get;}
    /// <summary>子資源がメモリとディスクを予約する予算。上限はストアの上限と同じ。</summary>
    public ResourceBudget Budget{get;}
    /// <summary>直近に保存または復元した保存番号。開き直した直後は最新の保存番号。</summary>
    public Guid? CurrentCheckpoint{
        get{
            lock(this.gate){
                return this.current?.Token;
            }
        }
    }
    public IReadOnlyList<Guid> Checkpoints{
        get{
            lock(this.gate){
                return [..this.checkpoints.Select(static checkpoint=>checkpoint.Token)];
            }
        }
    }
    /// <summary>子資源が使うフォルダを返す(無ければ作る)。メモリストアでは <see cref="InvalidOperationException"/>。</summary>
    public string GetComponentDirectory(string name)=>this.GetComponentDirectory(name,false);
    /// <param name="mustExist">保存した子資源を開くとき。フォルダがなければ、作らずに <see cref="InvalidDataException"/>。</param>
    internal string GetComponentDirectory(string name,bool mustExist){
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock(this.gate){
            ObjectDisposedException.ThrowIf(this.disposed,this);
            if(this.directoryPath is null){
                throw new InvalidOperationException("A memory store has no directory.");
            }
            if(this.readingFrom is not null&&this.current?.Components.ContainsKey(name)!=true){
                throw new InvalidDataException($"この保存に '{name}' はありません。場所: {this.readingFrom}");
            }else{
            }
            string? external=null;
            var relocated=this.current?.ComponentDirectories?.TryGetValue(name,out external)==true;
            if(relocated){
                if(external is null||!Path.IsPathFullyQualified(external)||this.Options.ComponentDirectories?.ContainsKey(name)!=true){
                    throw new InvalidDataException($"The saved placement for '{name}' is invalid.");
                }
            }
            if(relocated||this.Options.ComponentDirectories?.TryGetValue(name,out external)==true){
                if(external is null||!Directory.Exists(external)){throw new DirectoryNotFoundException($"The storage directory for table '{name}' is missing: {external}");}
                return external;
            }
            var parent=Path.Combine(this.directoryPath,DataDirectoryName);
            if(!this.folders.TryGetValue(name,out var folder)){this.folders.Add(name,folder=ComponentDirectory.Resolve(parent,name));}
            var path=Path.Combine(parent,folder);
            if(!mustExist&&this.readingFrom is null){
                Directory.CreateDirectory(path);
            }else if(!Directory.Exists(path)){
                throw new InvalidDataException($"'{name}' の保存したファイルのフォルダーがありません。場所: {this.readingFrom??path}");
            }else{
            }
            return path;
        }
    }
    /// <summary>
    /// 子資源を登録する。現在の保存番号にその名前の状態があれば、登録時に <see cref="IStoreComponent.Load"/> へ渡す。
    /// 登録した子資源はストアの破棄で破棄される。
    /// </summary>
    public T Register<T>(T component) where T:IStoreComponent{
        ArgumentNullException.ThrowIfNull(component);
        ArgumentException.ThrowIfNullOrWhiteSpace(component.Name);
        lock(this.gate){
            ObjectDisposedException.ThrowIf(this.disposed,this);
            foreach(var registered in this.components){
                if(string.Equals(registered.Name,component.Name,StringComparison.Ordinal)){
                    throw new ArgumentException($"A component named '{component.Name}' is already registered.",nameof(component));
                }
            }
            this.components.Add(component);
            try{
                if(this.current is not null&&this.current.Components.TryGetValue(component.Name,out var state)){
                    component.Load(state);
                }
            }catch{
                this.components.Remove(component);
                throw;
            }
            return component;
        }
    }
    /// <summary>
    /// 子資源の行の形を知らせる。保存済みなら、保存したときと同じ形かを確かめ、違えば <see cref="InvalidDataException"/>。
    /// 子資源のファイルに触る前に呼ぶ。知らせた形は、次の保存の目録に入る。
    /// </summary>
    internal void CheckRows(string name,RowShape shape){
        lock(this.gate){
            ObjectDisposedException.ThrowIf(this.disposed,this);
            if(this.current?.Components.ContainsKey(name)==true&&this.saved is not null){
                this.saved.CheckRows(name,shape,this.readingFrom??this.directoryPath!);
            }else{
            }
            this.rows[name]=shape;
        }
    }
    /// <summary>
    /// ストアを開かずに、開いてよい版かを確かめる。保存がなければ何もしない。ファイルには触らない。
    /// 記録にない版の .NET、CPU、ライブラリで動いているときは、<paramref name="shapeOf"/> が形を返す表の見本も全部確かめる。
    /// </summary>
    internal static void CheckSaved(string directory,Func<string,RowShape?> shapeOf){
        if(ReadManifest(directory) is not {Saved: {KnowsCurrentVersions:false} saved,Checkpoints:[..,{} latest]}){
            return;
        }else{
        }
        foreach(var name in latest.Components.Keys){
            if(saved.Rows.ContainsKey(name)&&shapeOf(name) is {} shape){
                saved.CheckRows(name,shape,directory);
            }else{
            }
        }
    }
    /// <summary>
    /// ストアを開かずに、版の記録にある版で動いていても、最新の保存の全部の表の見本を確かめる。大きい版と保存形式の番号の違いは <see cref="CheckSaved"/> と同じく止める。
    /// 戻り値は、見本では確かめられない子資源の名前。通してよいかは、呼ぶ側が決める。ファイルには触らない。
    /// </summary>
    internal static List<string> CheckSamples(string directory,Func<string,RowShape?> shapeOf){
        if(ReadManifest(directory) is not {Saved: {} saved,Checkpoints:[..,{} latest]}){
            throw new InvalidDataException($"保存の目録がないか、保存が1つもありません。場所: {directory}");
        }else{
        }
        var unknown=new List<string>();
        foreach(var name in latest.Components.Keys){
            if(saved.Rows.TryGetValue(name,out var rows)&&shapeOf(name) is {} shape){
                saved.CheckRows(name,shape,directory);
                if(!rows.SamplesAreComplete){
                    unknown.Add(name);
                }else{
                }
            }else{
                unknown.Add(name);
            }
        }
        return unknown;
    }
    /// <summary>フォルダーの中にある全部のストアが、開いてよい版かを確かめる。ファイルには触らない。</summary>
    internal static void CheckSavedUnder(string root){
        if(!Directory.Exists(root)){
            return;
        }else{
        }
        // リンクの先は、この保存先の持ち物ではない
        var options=new EnumerationOptions{RecurseSubdirectories=true,IgnoreInaccessible=false,AttributesToSkip=FileAttributes.ReparsePoint};
        foreach(var path in Directory.EnumerateFiles(root,ManifestFileName,options)){
            _=ReadManifest(Path.GetDirectoryName(path)!);
        }
    }
    /// <summary>次に書く形の記録。どの保存にも残っていない名前の形は外す。</summary>
    private SavedFormat NextFormat(List<Checkpoint> next){
        var kept=new Dictionary<string,RowShape>(StringComparer.Ordinal);
        foreach(var name in next.SelectMany(static checkpoint=>checkpoint.Components.Keys).Distinct(StringComparer.Ordinal)){
            if(this.rows.TryGetValue(name,out var shape)||this.saved?.Rows.TryGetValue(name,out shape)==true){
                kept.Add(name,shape);
            }else{
            }
        }
        return SavedFormat.Create(this.saved,kept);
    }
    /// <summary>
    /// 子資源の登録を外す(破棄はしない)。子資源は自分が破棄されるときにこれを呼ぶ。
    /// 外した子資源は以後の保存に含まれない。
    /// </summary>
    public bool Unregister(IStoreComponent component){
        ArgumentNullException.ThrowIfNull(component);
        lock(this.gate){
            return this.components.Remove(component);
        }
    }
    /// <summary>
    /// まだ開いていない子資源の名前を知らせる。登録していない間の保存では、その名前の前の保存の状態をそのまま新しい保存へ引き継ぐ
    /// (データのファイルには触らない)。知らせていない名前は、今までどおり登録していなければ保存から外れる(消した表など)。
    /// 設計：Document/refactoring-designs/20261116-使う表だけを開く.md の手順2。
    /// </summary>
    public void KeepUnopened(IEnumerable<string> names){
        ArgumentNullException.ThrowIfNull(names);
        lock(this.gate){
            ObjectDisposedException.ThrowIf(this.disposed,this);
            foreach(var name in names){ArgumentException.ThrowIfNullOrWhiteSpace(name);this.unopened.Add(name);}
        }
    }
    /// <summary>
    /// 現在の保存番号にある、その名前の子資源の状態を返す。
    /// エンジンが登録前に構成(索引の大きさなど)を決めるために使う。登録時の <see cref="IStoreComponent.Load"/> には同じ状態が渡される。
    /// </summary>
    public bool TryGetSavedState(string name,[System.Diagnostics.CodeAnalysis.NotNullWhen(true)]out string? state)=>
        this.TryGetSavedState(name,out state,out _);

    internal bool TryGetSavedState(string name,[System.Diagnostics.CodeAnalysis.NotNullWhen(true)]out string? state,out Guid checkpoint){
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock(this.gate){
            ObjectDisposedException.ThrowIf(this.disposed,this);
            if(this.current is not null&&this.current.Components.TryGetValue(name,out var saved)){
                state=saved;
                checkpoint=this.current.Token;
                return true;
            }
            state=null;
            checkpoint=default;
            return false;
        }
    }
    // 配置と保存状態が別々に公開されると、再起動時に別のストアの保存番号を開いてしまう。
    internal PreparedPlacement? PrepareComponentPlacement(Guid expectedCheckpoint,string name,string directory,string componentState,
        string metadataName,string metadataState){
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(metadataName);
        ArgumentException.ThrowIfNullOrWhiteSpace(componentState);
        ArgumentException.ThrowIfNullOrWhiteSpace(metadataState);
        if(name==metadataName||!Path.IsPathFullyQualified(directory)||!Directory.Exists(directory)){
            throw new ArgumentException("A dedicated component directory must exist.",nameof(directory));
        }
        if(!this.placementPreparation.Wait(0)){return null;}
        var prepared=false;
        try{
            Checkpoint baseline,checkpoint;
            SavedFormat format;
            lock(this.gate){
                ObjectDisposedException.ThrowIf(this.disposed,this);
                if(this.Kind!=StoreKind.Persistent||this.readingFrom is not null||this.current is not{} current||this.manifestReadLease is not null||
                    this.Options.ComponentDirectories?.ContainsKey(name)!=true||!current.Components.ContainsKey(metadataName)){
                    throw new InvalidOperationException("Publishing a placement requires an existing dedicated component and durable metadata.");
                }
                if(current.Token!=expectedCheckpoint){return null;}
                baseline=current;
                var paths=baseline.ComponentDirectories is{} saved?new Dictionary<string,string>(saved,StringComparer.Ordinal):new(StringComparer.Ordinal);
                paths[name]=Path.GetFullPath(directory);
                var states=new Dictionary<string,string>(baseline.Components,StringComparer.Ordinal){
                    [name]=componentState,[metadataName]=metadataState
                };
                checkpoint=new(Guid.NewGuid(),DateTimeOffset.UtcNow,states){ComponentDirectories=paths};
                format=this.NextFormat([checkpoint]);
            }
            // 通常の保存と別の一時名を使い、プロセス停止後も次の移動で同じ一ファイルを再利用する。
            var temporary=Path.Combine(this.directoryPath!,PreparedPlacementFileName);
            using(CheckpointActivities.StartActivity("Prepare placement manifest")){
                WriteManifestContents(temporary,format,[checkpoint],durable:true);
            }
            var placement=new PreparedPlacement(this,name,baseline,checkpoint,format,temporary);
            prepared=true;
            return placement;
        }finally{if(!prepared){this.placementPreparation.Release();}}
    }

    internal sealed class PreparedPlacement(Store owner,string name,Checkpoint baseline,Checkpoint checkpoint,SavedFormat format,string temporary):IDisposable{
        private int disposed;

        internal bool TryPublish(IStoreComponent? liveComponent,out IStoreComponent? previous,Func<bool>? canPublish=null){
            ObjectDisposedException.ThrowIf(this.disposed!=0,this);
            previous=null;
            if(!Monitor.TryEnter(owner.gate)){return false;}
            try{
                ObjectDisposedException.ThrowIf(owner.disposed,owner);
                if(!ReferenceEquals(owner.current,baseline)){return false;}
                var index=liveComponent is null?-1:owner.components.FindIndex(item=>item.Name==name);
                if(liveComponent is not null&&(liveComponent.Name!=name||index<0)){
                    throw new InvalidOperationException("The running component must be registered before switching its placement.");
                }
                if(canPublish is not null&&!canPublish()){return false;}
                ReplaceManifest(temporary,Path.Combine(owner.directoryPath!,ManifestFileName));
                owner.checkpoints.Clear();
                owner.checkpoints.Add(checkpoint);
                owner.current=checkpoint;
                owner.saved=format;
                if(index>=0){
                    previous=owner.components[index];
                    owner.components[index]=liveComponent!;
                }
                return true;
            }finally{Monitor.Exit(owner.gate);}
        }

        public void Dispose(){
            if(Interlocked.Exchange(ref this.disposed,1)==0){owner.placementPreparation.Release();}
        }
    }
    /// <summary>登録済みの全子資源の状態を保存し、保存番号を返す。メモリストアでは <see cref="NotSupportedException"/>。</summary>
    public Guid Save()=>this.WithTables(this.SaveCore);
    /// <summary>
    /// 複数の人が使う表を全部押さえてから、ストアの錠を取って処理する。表の錠を後から取ると、表を使いながらストアを呼ぶ人と、互いに待ち続けることがある。
    /// </summary>
    private T WithTables<T>(Func<Seamless.Collections.Partitioned.HeldTables,T> action){
        while(true){
            IStoreComponent[] before;
            lock(this.gate){
                ObjectDisposedException.ThrowIf(this.disposed,this);
                before=[..this.components];
            }
            using var tables=Seamless.Collections.Partitioned.HeldTables.Enter(before);
            lock(this.gate){
                // 押さえている間に表が増えていたら、やり直す
                if(tables.Covers(this.components)){
                    return action(tables);
                }else{
                }
            }
        }
    }
    /// <param name="tables">押さえた表の錠。保存する内容が決まったら離す。残りの書き込みの間、表を使う人は待たない。</param>
    private Guid SaveCore(Seamless.Collections.Partitioned.HeldTables tables){
        lock(this.gate){
            ObjectDisposedException.ThrowIf(this.disposed,this);
            if(this.directoryPath is null){
                throw new NotSupportedException("A memory store cannot be saved.");
            }
            if(this.readingFrom is not null){
                throw new NotSupportedException($"読むだけの入口で開いた保存には、保存できません。場所: {this.readingFrom}");
            }else{
            }
            var stepped=this.components.OfType<Seamless.Collections.Partitioned.ISteppedSave>().ToArray();
            var published=false;
            try{
                return this.SaveCore(tables,stepped,ref published);
            }finally{
                this.FinishSave(stepped,published);
            }
        }
    }
    private Guid SaveCore(Seamless.Collections.Partitioned.HeldTables tables,Seamless.Collections.Partitioned.ISteppedSave[] stepped,ref bool published){
        var states=new Dictionary<string,string>(StringComparer.Ordinal);
        using(var snapshots=CheckpointActivities.StartActivity("Write snapshots")){
            foreach(var table in stepped){
                table.Prepare();
            }
            foreach(var table in stepped){
                table.Capture();
            }
            var ordinal=0;
            // ほかの子資源は、表の錠を持っている間に保存する。表と一緒に変えた内容も、同じ時点のものになる
            foreach(var component in this.components.OrderBy(static component=>component is Seamless.Collections.Partitioned.ISteppedSave)){
                if(component is Seamless.Collections.Partitioned.ISteppedSave){
                    tables.Dispose();
                }else{
                }
                using var componentSnapshot=snapshots?.Source.StartActivity("Write component snapshot");
                componentSnapshot?.SetTag("store.component.ordinal",ordinal);
                ordinal++;
                states.Add(component.Name,component.Save());
            }
            // 開いていない子資源は、前の保存の状態を引き継ぐ(開かずに保存しても、その子資源のデータを失わない)。
            if(this.current is not null){
                foreach(var name in this.unopened){
                    if(!states.ContainsKey(name)&&this.current.Components.TryGetValue(name,out var kept)){states.Add(name,kept);}
                }
            }
        }
        // 一時ストアは破棄で全削除され、開き直せないので、ディスクへの確実な書き出しは永続ストアだけで行う。
        var durable=this.Kind==StoreKind.Persistent;
        if(durable){
            using var flush=CheckpointActivities.StartActivity("Flush store data");
            // 確定点はマニフェストなので、指す先のデータを先に確実にする。全子資源を保存し終えてからまとめて書き出す。
            var ordinal=0;
            foreach(var component in this.components){
                using var componentFlush=flush?.Source.StartActivity("Flush component data");
                componentFlush?.SetTag("store.component.ordinal",ordinal);
                ordinal++;
                component.Flush();
            }
        }
        var checkpoint=new Checkpoint(Guid.NewGuid(),DateTimeOffset.UtcNow,states){ComponentDirectories=this.current?.ComponentDirectories};
        // 詰め直しなどで前の保存のデータが要らなくなった(消える)子資源があれば、前の保存は記録に残さない。
        // 残すと、記録は戻れるように見えるのに、実際にはデータが無い。
        var dropOlder=false;
        foreach(var component in this.components){
            if(component.InvalidatesOlderSaves){
                dropOlder=true;
            }
        }
        List<Checkpoint> next;
        if(dropOlder){
            next=[checkpoint];
        }else{
            next=[..this.checkpoints,checkpoint];
        }
        var format=this.NextFormat(next);
        // 書けなければ、記録も子資源の状態も変えずに例外にする(後始末は確定してからにする)。
        using(CheckpointActivities.StartActivity("Publish store manifest")){
            WriteManifest(this.directoryPath!,format,next,durable);
        }
        published=true;
        this.checkpoints.Clear();
        this.checkpoints.AddRange(next);
        this.current=checkpoint;
        this.saved=format;
        using(CheckpointActivities.StartActivity("Finalize store save")){
            foreach(var component in this.components){
                component.SaveCommitted();
            }
        }
        return checkpoint.Token;
    }
    /// <summary>保存が終わったことを、全部の表に知らせる。1つが例外になっても、残りにも知らせる。</summary>
    private void FinishSave(Seamless.Collections.Partitioned.ISteppedSave[] stepped,bool published){
        List<Exception>? errors=null;
        foreach(var table in stepped){
            try{
                table.Finish(published);
            }catch(Exception error){
                (errors??=[]).Add(error);
            }
        }
        if(errors is not null){
            throw new AggregateException("The tables could not finish the save.",errors);
        }else{
        }
    }
    /// <summary>最新の保存状態を、登録済みの子資源へ渡す。</summary>
    public void Load()=>this.WithTables(_=>{
        ObjectDisposedException.ThrowIf(this.disposed,this);
        if(this.checkpoints.Count==0){
            throw new InvalidOperationException("The store has no checkpoint.");
        }else{
        }
        this.LoadCore(this.checkpoints[^1]);
        return true;
    });
    /// <summary>
    /// 指定した保存番号の状態を、登録済みの子資源へ渡す。その保存に含まれない子資源には何もしない。
    /// 子資源の復元は、それより新しい保存のデータを切り詰めたり巻き戻したりして無効にするので、新しい保存は記録(マニフェスト)から外す。
    /// 外した保存番号では、以後 <see cref="Load(Guid)"/> できない。
    /// </summary>
    public void Load(Guid token)=>this.WithTables(_=>{
        this.LoadToken(token);
        return true;
    });
    private void LoadToken(Guid token){
        lock(this.gate){
            ObjectDisposedException.ThrowIf(this.disposed,this);
            var index=this.checkpoints.FindIndex(checkpoint=>checkpoint.Token==token);
            if(index<0){
                throw new ArgumentException($"Checkpoint '{token}' does not exist.",nameof(token));
            }
            // 読み込めない保存へ戻して新しい保存だけを失うことがないよう、記録を変える前に、全子資源が読み込めるか確かめる。
            var target=this.checkpoints[index];
            foreach(var component in this.components){
                if(target.Components.TryGetValue(component.Name,out var targetState)){
                    component.ValidateLoad(targetState);
                }
            }
            var newer=this.checkpoints.GetRange(index+1,this.checkpoints.Count-index-1);
            if(newer.Count>0){
                // 子資源を戻す前に外す。戻す途中で落ちても、開き直せば指定した保存へ戻る(逆順だと、無効な新しい保存を指したまま残る)。
                this.checkpoints.RemoveRange(index+1,newer.Count);
                if(this.directoryPath is not null){
                    try{
                        var format=this.NextFormat(this.checkpoints);
                        WriteManifest(this.directoryPath,format,this.checkpoints,this.Kind==StoreKind.Persistent);
                        this.saved=format;
                    }catch{
                        this.checkpoints.AddRange(newer);
                        throw;
                    }
                }
            }
            this.LoadCore(this.checkpoints[index]);
        }
    }
    private void LoadCore(Checkpoint checkpoint){
        foreach(var component in this.components){
            if(checkpoint.Components.TryGetValue(component.Name,out var state)){
                component.Load(state);
            }
        }
        this.current=checkpoint;
    }
    /// <summary>破棄するときに、フォルダーを全部消すか。</summary>
    private bool OwnsDirectory=>this.Kind==StoreKind.Temporary||this.readingFrom is not null;
    /// <summary>登録済みの子資源を破棄する。保存はしない。一時ストアはフォルダを全削除する。</summary>
    public void Dispose(){
        try{
        lock(this.gate){
            if(this.disposed){
                return;
            }
            this.disposed=true;
            List<Exception>? errors=null;
            for(var index=this.components.Count-1;index>=0;index--){
                try{
                    this.components[index].Dispose();
                }catch(Exception error){
                    (errors??=[]).Add(error);
                }
            }
            this.components.Clear();
            try{
                this.manifestReadLease?.Dispose();
            }catch(Exception error){
                (errors??=[]).Add(error);
            }
            if(this.OwnsDirectory&&this.directoryPath is not null&&this.lockStream is not null){
                // 一時ストアはロックを持ったまま中身を消す(回収側に途中で取られないように)。
                try{
                    OwnedDirectory.Delete(this.directoryPath,this.lockStream);
                }catch(Exception error){
                    (errors??=[]).Add(error);
                }
            }else{
                try{
                    this.lockStream?.Dispose();
                }catch(Exception error){
                    (errors??=[]).Add(error);
                }
                if(this.OwnsDirectory&&this.directoryPath is not null){
                    try{
                        OwnedDirectory.Delete(this.directoryPath);
                    }catch(Exception error){
                        (errors??=[]).Add(error);
                    }
                }
            }
            if(errors is not null){
                throw new AggregateException("Store cleanup failed.",errors);
            }
        }
        }finally{
            // 親は子のDisposeを呼ぶため、Storeのロックを解放してから所有参照を外す。
            Interlocked.Exchange(ref this.parentOwner,null)?.Release(this);
        }
    }
    /// <summary>目録を読み、開いてよい版かを確かめる。目録がなければ null。</summary>
    private static Manifest? ReadManifest(string directory,bool ignoresDotnet=false){
        var path=Path.Combine(directory,ManifestFileName);
        try{
            using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            using var reader=new StreamReader(stream);
            var manifest=JsonSerializer.Deserialize<Manifest>(reader.ReadToEnd());
            return CheckManifest(manifest,path,ignoresDotnet);
        }catch(FileNotFoundException){
            return null;
        }catch(DirectoryNotFoundException){
            return null;
        }
    }
    /// <summary>
    /// 開けない版の保存も含めて、版の記録と、最後の保存の子資源の状態を読む。保存がなければ null。版の違いは止めず、呼ぶ側が調べる。
    /// </summary>
    internal static (SavedFormat? Saved,IReadOnlyDictionary<string,string> Components)? ReadSavedState(string directory){
        var path=Path.Combine(directory,ManifestFileName);
        if(!File.Exists(path)){
            return null;
        }else{
        }
        try{
            var manifest=JsonSerializer.Deserialize<Manifest>(File.ReadAllBytes(path));
            if(manifest is null||manifest.Format!=FormatName||manifest.Checkpoints is null){
                throw new InvalidDataException($"'{path}' is not a Seamless store manifest.");
            }else{
                return (manifest.Saved,manifest.Checkpoints.LastOrDefault()?.Components??new(StringComparer.Ordinal));
            }
        }catch(JsonException error){
            throw new InvalidDataException($"保存の目録を読めません。場所: {path}",error);
        }
    }
    private static Manifest CheckManifest(Manifest? manifest,string path,bool ignoresDotnet=false){
        if(manifest is null||manifest.Format!=FormatName||manifest.Checkpoints is null){
            throw new InvalidDataException($"'{path}' is not a Seamless store manifest.");
        }else{
            _=SavedFormat.Check(manifest.Saved,path,ignoresDotnet);
            return manifest;
        }
    }
    internal static IReadOnlyDictionary<string,string> ReadPublishedComponentDirectories(string directory)=>
        ReadManifest(directory)?.Checkpoints.LastOrDefault()?.ComponentDirectories??new Dictionary<string,string>(StringComparer.Ordinal);

    internal static void UseBundledComponentDirectories(string directory,IReadOnlyDictionary<string,string> expected){
        if(expected.Count==0){return;}
        var manifest=ReadManifest(directory);
        var checkpoints=manifest?.Checkpoints??[];
        if(checkpoints.Count==0||checkpoints.Any(checkpoint=>checkpoint.ComponentDirectories is not{} paths||
            paths.Count!=expected.Count||expected.Any(pair=>!paths.TryGetValue(pair.Key,out var path)||path!=pair.Value))){
            throw new InvalidDataException("The copied store manifest does not match the bundled directories.");
        }
        WriteManifest(directory,manifest!.Saved!,checkpoints.Select(checkpoint=>checkpoint with{ComponentDirectories=null}).ToList(),durable:true);
    }
    private static void WriteManifest(string directory,SavedFormat saved,List<Checkpoint> checkpoints,bool durable){
        var path=Path.Combine(directory,ManifestFileName);
        var temporary=path+".tmp";
        WriteManifestContents(temporary,saved,checkpoints,durable);
        ReplaceManifest(temporary,path);
    }

    private static void WriteManifestContents(string temporary,SavedFormat saved,List<Checkpoint> checkpoints,bool durable){
        var bytes=new UTF8Encoding(false).GetBytes(JsonSerializer.Serialize(new Manifest(FormatName,saved,checkpoints)));
        using(var stream=new FileStream(temporary,FileMode.Create,FileAccess.Write,FileShare.None)){
            stream.Write(bytes);
            if(durable){
                // 名前を変えたマニフェストの中身が、電源断のあとに空で見えないようにする。
                using var sync=CheckpointActivities.StartActivity("Sync store manifest");
                stream.Flush(true);
            }
        }
    }

    private static void ReplaceManifest(string temporary,string path){
        using(CheckpointActivities.StartActivity("Replace store manifest")){
            File.Move(temporary,path,overwrite:true);
        }
    }
    internal sealed record Checkpoint(Guid Token,DateTimeOffset CreatedAt,Dictionary<string,string> Components){
        [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string,string>? ComponentDirectories{get;init;}
    }
    private sealed record Manifest(string Format,SavedFormat? Saved,List<Checkpoint> Checkpoints);
}
