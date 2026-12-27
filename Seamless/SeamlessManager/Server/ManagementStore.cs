using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MemoryPack;
using Microsoft.AspNetCore.Identity;
using Seamless.Database;

namespace Seamless.Management.Server;

[MemoryPackable]public partial record struct ManagementKey(Guid Id);
[MemoryPackable]public partial record struct ManagementRecord(Guid Id,string Kind,string Subject,string Json,int ChunkCount=0,int JsonLength=0,string PayloadHash="");
internal class ManagementDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
    internal Table<ManagementKey,ManagementRecord> Entries=>this.Table<ManagementKey,ManagementRecord>(row=>new(row.Id));
    protected override void EnsureTransactionSchema(){_=this.Entries;}
    protected override string TransactionCatalogIdentity=>"SeamlessManagementV1|"+this.TransactionCodecIdentity<ManagementKey,ManagementRecord>("Entries");
}
internal sealed record StoreHeader(int Format,Guid InstanceId,long HistorySequence,long Revision,long? CatalogRevision=null);
internal sealed record CatalogCounter(long Sequence);
internal sealed record CatalogItem(string Subject);

/// <summary>管理データはSeamlessの取引テーブルに保存。ファイルは明示初期化の印だけを持つ。</summary>
public sealed partial class ManagementStore:IDisposable{
    private const int ChunkCharacters=64*1024;
    private const int MaximumJsonCharacters=64*1024*1024;
    private readonly ManagementDatabase database;
    private readonly NumaCountDecisionHistory numaCountDecisions;
    private readonly FileStream owner;
    private readonly object gate=new();
    private long authorizationEpoch;
    private bool authorizationPending;
    private int writeDepth;
    private StoreHeader header;
    internal object Gate=>this.gate;
    internal global::Seamless.Execution.ResourceBudget ResourceBudget=>this.database.ExecutionResources.Budget;
    public string Root{get;}
    public Guid InstanceId=>this.header.InstanceId;
    public long Revision=>this.header.Revision;
    internal long CatalogRevision=>this.header.CatalogRevision??this.header.Revision;
    internal long AuthorizationEpoch=>Volatile.Read(ref this.authorizationEpoch);
    internal bool WriteInProgress=>this.writeDepth>0;
    private const int StorageFormat=6;
    public int Format=>StorageFormat;
    public bool HasAudit=>true;
    internal Type SystemCatalogType=>typeof(ManagementAuditDatabase);
    private bool leaveOwnerOpen;
    internal static bool CanInitialize(string root)=>IsEmptyForInitialization(root,ownsLock:false);
    private static bool IsEmptyForInitialization(string root,bool ownsLock)=>!Directory.Exists(root)||!Directory.EnumerateFileSystemEntries(root).Any(entry=>
        !IsBuildWorkEntry(Path.GetFileName(entry))&&!(ownsLock&&Path.GetFileName(entry)=="management.lock"));
    internal static void RequireStorage(string root){
        var system=Path.Combine(root,"system");
        var wal=Path.Combine(system,"wal-prepared-v1");
        if(!File.Exists(Path.Combine(system,"store-v2","store.json"))||!Directory.Exists(wal)||!Directory.EnumerateFiles(wal,"segment-*.wal").Any()){
            throw new ManagementException("RecoveryRequired","システムDBまたは取引ログがありません。空の領域を初期化するか、バックアップから復旧してください。");
        }
    }
    public static ManagementStore Initialize(string root,string admin,string password){
        ValidateAccountName(admin);if(password.Length<12){throw new ManagementException("Validation","初期パスワードは12文字以上にしてください。");}
        root=Path.GetFullPath(root);
        if(!CanInitialize(root)){throw new ManagementException("Conflict","初期化先はビルド作業先以外が空の専用ディレクトリにしてください。");}
        Directory.CreateDirectory(root);
        var store=new ManagementStore(root,true);
        try{var user=new UserAccount(admin,"",[new("*",ManagementPermission.All)]);user=user with{PasswordHash=new PasswordHasher<UserAccount>().HashPassword(user,password)};store.Write(()=>store.Put("user",Normalize(admin),user));return store;}
        catch{store.Dispose();throw;}
    }
    internal static bool IsBuildWorkEntry(string name)=>name.Equals("Temp",StringComparison.OrdinalIgnoreCase)||
        name.Equals("Temp.link",StringComparison.OrdinalIgnoreCase)||
        OperatingSystem.IsWindows()&&name.Equals("Temp.lnk",StringComparison.OrdinalIgnoreCase);
    // 管理領域の錠を排他で開く。別のサーバーや開発用の配置処理(Deploy-DevelopmentServer.ps1)がつかんでいるときは、
    // 英語のままの例外ではなく、何を止めればよいかを日本語で伝える。錠の場所は引用符で囲んで残す(診断が文から拾う)。
    internal static FileStream OpenExclusiveLock(string root){
        var path=Path.Combine(root,"management.lock");
        try{return new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);}
        catch(IOException error)when(error is not DirectoryNotFoundException and not PathTooLongException){
            // 型は IOException のまま、元の HResult(共有違反 0x80070020 など)を引き継いで呼び出し側の判定を変えない。
            throw new IOException($"管理領域を排他取得できません('{path}')。同じ管理領域を使う別のサーバーか、開発用サーバーの配置処理が動いています。終了してから実行してください。",error.HResult);
        }
    }
    /// <summary>
    /// 停止中の DB は、IDE の画面が表の一覧などを読む間だけ錠をつかむ。その間に起動しても落ちないように、放すのを待つ。
    /// 動いている Server がつかんでいるときは、待っても放さないのですぐに断る。
    /// </summary>
    internal static async Task<FileStream> WaitForExclusiveLockAsync(string root,TimeSpan limit,CancellationToken cancellation){
        var started=Stopwatch.GetTimestamp();
        for(;;){
            try{return OpenExclusiveLock(root);}
            catch(IOException)when(Directory.Exists(root)&&Stopwatch.GetElapsedTime(started)<limit&&LocalManagerConnection.Read(root) is null){}
            await Task.Delay(50,cancellation).ConfigureAwait(false);
        }
    }
    public ManagementStore(string root):this(root,false){}
    internal ManagementStore(string root,FileStream exclusiveOwner):this(root,false,exclusiveOwner){}
    internal ManagementStore(string root,FileStream exclusiveOwner,bool leaveOwnerOpen):this(root,false,exclusiveOwner){this.leaveOwnerOpen=leaveOwnerOpen;}
    /// <summary>移行の命令だけが、作っている途中の管理領域を開く。</summary>
    internal static ManagementStore OpenForMigration(string root,FileStream exclusiveOwner)=>
        new(root,false,exclusiveOwner,migrating:true){leaveOwnerOpen=true};
    /// <summary>管理情報の DB の開き方。</summary>
    internal static DatabaseContainerOptions DatabaseOptions(string root){
        var auditSizes=new DatabaseTableStorageOptions{IndexSize=1024,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20};
        return DatabaseContainerOptions.OnStorage(Path.Combine(root,"system")) with{
            PreparedTransactionWal=true,TransactionMemoryLimit=256L<<20,IndexSize=1024,PageSize=1<<20,SegmentSize=1<<24,MemorySize=1<<24,
            TemporaryDirectory=Path.Combine(root,"temporary"),MaximumQueryWorkers=Math.Min(8,Environment.ProcessorCount),
            TableStorage=ManagementAuditDatabase.TableNames.ToDictionary(static name=>name,_=>auditSizes,StringComparer.Ordinal)
        };
    }
    /// <summary>書き込みを断る理由。移行の後の「読み取りだけの確認」の間だけ入る。</summary>
    internal string? WriteRefusal{get;}
    private ManagementStore(string root,bool initializing,FileStream? exclusiveOwner=null,bool migrating=false){
        this.Root=Path.GetFullPath(root);
        this.BuildWorkRoot=ResolveBuildWorkRoot(this.Root);
        if(!initializing&&!Directory.Exists(this.Root)){RequireStorage(this.Root);}
        this.owner=exclusiveOwner??OpenExclusiveLock(this.Root);
        ManagementDatabase? opened=null;
        try{
            if(initializing){
                if(!IsEmptyForInitialization(this.Root,ownsLock:true)){throw new ManagementException("Conflict","初期化先はビルド作業先以外が空の専用ディレクトリにしてください。");}
            }else if(!migrating){
                this.WriteRefusal=MigrationRecord.CheckOpen(this.Root);
                RequireStorage(this.Root);
            }else{
                RequireStorage(this.Root);
            }
            opened=new ManagementAuditDatabase(DatabaseOptions(this.Root));
            this.database=opened;_=this.database.Entries;
            var saved=this.Read<StoreHeader>("header","instance");
            if(saved is null&&!initializing){throw new ManagementException("RecoveryRequired","管理ヘッダーがありません。バックアップから復旧してください。");}
            if(saved is not null&&saved.Format!=StorageFormat){throw new ManagementException("RecoveryRequired","管理DBの保存方式に対応していません。");}
            this.header=saved??new(StorageFormat,Guid.NewGuid(),0,0);
            this.PruneEmptyDraftDirectories();
            this.RecoverSourceBuilds();
            this.RestoreQueryPlacement();
            this.numaCountDecisions=new();
            if(!initializing&&!migrating){
                MigrationRecord.MarkUsed(this.Root);
            }else{
            }
        }catch(Exception error){try{opened?.Dispose();}catch(Exception cleanup){throw new AggregateException("管理DBの初期化と資源解放に失敗しました。",error,cleanup);}finally{this.owner.Dispose();}throw;}
    }
    internal string CurrentDatabase(Definition definition)=>this.Read<DefinitionVersion>("active",definition.Id)?.Database??definition.Database;
    internal DefinitionVersion DatabaseDefinition(string name)=>this.FindDatabase(name)??throw new ManagementException("NotFound","先にDB定義を適用してください: "+name);
    internal DefinitionVersion? FindDatabase(string name){
        lock(this.gate){
            var cursor=0L;
            do{
                var page=this.List<DefinitionVersion>("active",cursor,predicate:version=>version.Definition.Kind==DefinitionKind.Database&&string.Equals(version.Database,name,StringComparison.OrdinalIgnoreCase)&&this.IsPresentDatabase(version));
                if(page.Items.Length>0){return page.Items[0];}
                if(!page.HasMore){break;}cursor=page.NextCursor;
            }while(true);
            return null;
        }
    }
    internal bool IsPresentDatabase(DefinitionVersion version)=>
        !this.IsDisplacedPlacement(version)&&ManagementPlacement.HasDatabaseEntry(this.Root,version);

    internal void DetachMissingDatabases(string name,string replacementId){
        foreach(var entry in this.PlacementRecords<DefinitionVersion>("active").Where(item=>
            item.Definition.Kind==DefinitionKind.Database&&item.Definition.Id!=replacementId&&
            string.Equals(item.Database,name,StringComparison.OrdinalIgnoreCase)&&!this.IsPresentDatabase(item)).ToArray()){
            this.Put<DefinitionVersion?>("active",entry.Definition.Id,null);
        }
    }

    public T? Read<T>(string kind,string subject){
        lock(this.gate){if(!this.database.Entries.TryGetValue(new(Key(kind,subject)),out var row)){return default;}if(row.Kind!=kind||row.Subject!=subject){throw new InvalidDataException("管理キーが衝突しています。");}var json=row.Json;
            if(row.ChunkCount>0){if(row.JsonLength<1||row.JsonLength>MaximumJsonCharacters||row.ChunkCount!=(row.JsonLength+ChunkCharacters-1)/ChunkCharacters){throw new InvalidDataException("管理データの長さが不正です。");}var builder=new StringBuilder(row.JsonLength);
                for(var index=0;index<row.ChunkCount;index++){var part=ChunkSubject(kind,subject,index);if(!this.database.Entries.TryGetValue(new(Key("chunk",part)),out var chunk)||chunk.Kind!="chunk"||chunk.Subject!=part){throw new InvalidDataException("管理データのチャンクがありません。");}builder.Append(chunk.Json);}
                json=builder.ToString();if(json.Length!=row.JsonLength||PayloadHash(json)!=row.PayloadHash){throw new InvalidDataException("管理データのチャンクが一致しません。");}
            }
            return JsonSerializer.Deserialize<T>(json,ManagementJson.Options);
        }
    }
    internal void Put<T>(string kind,string subject,T value){
        if(this.WriteRefusal is {} refusal&&kind is not "header" and not "history" and not "catalog" and not "catalogHeader" and not "auditOrigin"){
            throw new ManagementException("ReadOnly",refusal);
        }else{
        }
        if(kind=="authorization"&&subject=="active"){this.header=this.header with{CatalogRevision=checked(this.CatalogRevision+1)};this.authorizationPending=true;}
        if(kind is "active" or "user"){this.header=this.header with{CatalogRevision=checked(this.CatalogRevision+1)};}
        var key=new ManagementKey(Key(kind,subject));var exists=this.database.Entries.TryGetValue(key,out var previous);if(exists&&(previous.Kind!=kind||previous.Subject!=subject)){throw new InvalidDataException("管理キーが衝突しています。");}
        this.RegisterCatalogSubject(kind,subject,exists);
        var json=JsonSerializer.Serialize(value,ManagementJson.Options);if(json.Length>MaximumJsonCharacters){throw new ManagementException("Limit","管理データの容量上限を超えています。");}var count=0;var hash="";var inline=json;
        if(json.Length>ChunkCharacters){count=(json.Length+ChunkCharacters-1)/ChunkCharacters;hash=PayloadHash(json);inline="";
            for(var index=0;index<count;index++){var part=ChunkSubject(kind,subject,index);var chunkKey=new ManagementKey(Key("chunk",part));if(this.database.Entries.TryGetValue(chunkKey,out var existing)&&(existing.Kind!="chunk"||existing.Subject!=part)){throw new InvalidDataException("管理キーが衝突しています。");}this.database.Entries.SetStorageRow(chunkKey,new(chunkKey.Id,"chunk",part,json.Substring(index*ChunkCharacters,Math.Min(ChunkCharacters,json.Length-index*ChunkCharacters))));}
        }
        for(var index=count;index<previous.ChunkCount;index++){_=this.database.Entries.Remove(new ManagementKey(Key("chunk",ChunkSubject(kind,subject,index))));}
        this.database.Entries.SetStorageRow(key,new(key.Id,kind,subject,inline,count,json.Length,hash));
    }
    private static string ChunkSubject(string kind,string subject,int index)=>kind+"\0"+subject+"\0"+index.ToString(System.Globalization.CultureInfo.InvariantCulture);
    private static string PayloadHash(string json)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    internal void Write(Action action){
        lock(this.gate){var previous=this.header;var previousAuthorization=this.authorizationEpoch;var previousPending=this.authorizationPending;var outer=this.writeDepth==0;var commitStarted=false;var nextAuthorization=previousAuthorization;using var transaction=this.database.BeginTransaction();this.writeDepth++;if(outer){this.authorizationPending=false;}
            try{
                this.header=this.header with{CatalogRevision=this.CatalogRevision};action();if(transaction.IsRollbackOnly){throw new ManagementException("TransactionAborted","管理DBの取引は取消状態のため確定できません。");}this.header=this.header with{Revision=checked(this.header.Revision+1)};this.Put("header","instance",this.header);if(outer&&this.authorizationPending){nextAuthorization=checked(previousAuthorization+1);}
                // Commitは確定要求だけを記録する。WALの確定・反映を行うDisposeの完了を待つ。
                transaction.Commit();commitStarted=true;transaction.Dispose();if(outer){Volatile.Write(ref this.authorizationEpoch,nextAuthorization);this.authorizationPending=previousPending;}
            }
            catch{var invalidate=commitStarted&&this.authorizationPending;this.header=previous;this.authorizationPending=previousPending;if(invalidate){Volatile.Write(ref this.authorizationEpoch,nextAuthorization);}else{Volatile.Write(ref this.authorizationEpoch,previousAuthorization);}throw;}
            finally{this.writeDepth--;}
        }
    }
    internal void AddHistory(string user,string db,string action,string id,long version,string? databaseDefinitionId=null){
        this.header=this.header with{HistorySequence=checked(this.header.HistorySequence+1)};
        var entry=new HistoryEntry(this.header.HistorySequence,user,db,action,id,version,DateTimeOffset.UtcNow){DatabaseDefinitionId=databaseDefinitionId??this.FindDatabase(db)?.Definition.Id};this.Put("history",this.header.HistorySequence.ToString(System.Globalization.CultureInfo.InvariantCulture),entry);this.AppendHistoryAudit(entry);
    }
    private void RegisterCatalogSubject(string kind,string subject,bool exists){
        if(!exists&&kind is not "header" and not "history" and not "catalog" and not "catalogHeader"){
            var counter=this.Read<CatalogCounter>("catalogHeader",kind)??new(0);counter=counter with{Sequence=checked(counter.Sequence+1)};this.Put("catalogHeader",kind,counter);this.Put("catalog",kind+":"+counter.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture),new CatalogItem(subject));
        }
    }
    private IEnumerable<string> CatalogSubjects(string kind,CancellationToken cancellation=default){
        var last=this.Read<CatalogCounter>("catalogHeader",kind)?.Sequence??0;
        if(last<0){throw new InvalidDataException("管理カタログの件数が不正です。");}
        for(var index=1L;index<=last;index++){cancellation.ThrowIfCancellationRequested();var entry=this.Read<CatalogItem>("catalog",kind+":"+index.ToString(System.Globalization.CultureInfo.InvariantCulture));if(entry is not null){yield return entry.Subject;}if(index==last){break;}}
    }
    public Page<T> List<T>(string kind,long cursor=0,int limit=100,Func<T,bool>? predicate=null)=>this.SelectPage(kind,cursor,limit,predicate,static item=>item);
    internal Page<TResult> SelectPage<T,TResult>(string kind,long cursor,int limit,Func<T,bool>? predicate,Func<T,TResult> projection,int maximumScanned=int.MaxValue){
        if(cursor<0||limit is <1 or >200){throw new ManagementException("InvalidRequest","ページ指定が不正です。");}
        lock(this.gate){var items=new List<TResult>();var sequence=cursor;var last=this.Read<CatalogCounter>("catalogHeader",kind)?.Sequence??0;using var read=this.database.BeginReadSession();
            while(sequence<last&&items.Count<limit&&sequence-cursor<maximumScanned){sequence++;var entry=this.Read<CatalogItem>("catalog",kind+":"+sequence.ToString(System.Globalization.CultureInfo.InvariantCulture));if(entry is null){continue;}var item=this.Read<T>(kind,entry.Subject);if(item is not null&&(predicate is null||predicate(item))){items.Add(projection(item));}}
            return new(items.ToArray(),sequence,sequence<last);
        }
    }
    public Page<HistoryEntry> History(long cursor,int limit,Func<HistoryEntry,bool> predicate)=>this.History(cursor,limit,predicate,CancellationToken.None);
    internal Page<HistoryEntry> History(long cursor,int limit,Func<HistoryEntry,bool> predicate,CancellationToken cancellationToken){
        if(cursor<0||limit is <1 or >200){throw new ManagementException("InvalidRequest","ページ指定が不正です。");}
        cancellationToken.ThrowIfCancellationRequested();
        lock(this.gate){var items=new List<HistoryEntry>();var sequence=cursor;
            while(sequence<this.header.HistorySequence&&items.Count<limit){cancellationToken.ThrowIfCancellationRequested();sequence++;var entry=this.Read<HistoryEntry>("history",sequence.ToString(System.Globalization.CultureInfo.InvariantCulture));if(entry is not null&&predicate(entry)){items.Add(entry);}}
            cancellationToken.ThrowIfCancellationRequested();
            return new(items.ToArray(),sequence,sequence<this.header.HistorySequence);
        }
    }
    public void Dispose(){this.numaCountDecisions.Dispose();try{this.database.Dispose();}finally{try{this.SourceBuilds.Stop();}finally{if(!this.leaveOwnerOpen){this.owner.Dispose();}}}}
    internal static string Normalize(string name)=>name.Normalize(NormalizationForm.FormC).ToUpperInvariant();
    internal static void ValidateAccountName(string name){if(name.Length is <1 or >64||name.Any(character=>!char.IsLetterOrDigit(character)&&character is not '_' and not '-' and not '.')){throw new ManagementException("Validation","利用者名が不正です。");}}
    internal static Guid Key(string kind,string subject)=>new(SHA256.HashData(Encoding.UTF8.GetBytes(kind+"\0"+subject)).AsSpan(0,16));
}
