using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Seamless.Database.Transfer;
namespace Seamless.Management.Server;
/// <summary>移行の命令の結果。</summary>
/// <param name="Databases">移した DB と、その新しい版。</param>
/// <param name="Notes">移さなかった物。</param>
/// <param name="Next">次に行うこと。</param>
internal sealed record MigrationResult(MigrationState State,string Source,string Destination,string[] Databases,string[] Notes,string Next);
/// <summary>
/// 別の .NET や保存形式で書いた管理領域を、隣の新しい管理領域へまるごと移す。古い管理領域は読むだけで、何も書かない。
/// 管理情報（利用者、定義、履歴）も Seamless の DB なので、利用者の DB と同じように、書いた版の旧ホストに読ませて受け取る。
/// 旧ホストが開くのは古い管理領域の写しだけ。開くと、変更記録を当てたり末尾を直したりして、ファイルが変わるため。
/// 設計：Document/refactoring-designs/20261226-版が変わったときのDBの移行.md の5章「管理領域ごとの移行」
/// </summary>
internal static class DatabaseMigration{
    /// <summary>旧ホストの命令。写しの中の仕事を終わらせ、変更記録を当て終えて閉じる。</summary>
    internal const string SettleCommand="settle-management-for-migration";
    /// <summary>旧ホストの命令。管理情報の行をパイプで返す。</summary>
    internal const string ExportCommand="export-management-for-migration";
    /// <summary>動いた記録など、.NET に縛られる診断の履歴。移さずに、新しい側で最初から取る。</summary>
    private static readonly string[] Diagnostics=["execution-history-tsavorite-v1","query-trace-tsavorite-v1","resource-heat-v1"];
    /// <summary>新しい管理領域へ写さない物。管理情報と世代は、別に移す。</summary>
    private static readonly string[] Excluded=["system","generations","backups","temporary","removed-generations","management.lock",LocalManagerConnection.FileName,MigrationRecord.FileName,..Diagnostics];
    private static readonly EnumerationOptions AllFiles=new(){RecurseSubdirectories=false,AttributesToSkip=0,IgnoreInaccessible=false};
    /// <param name="destination">新しい管理領域。まだないか、空のフォルダー。前に途中で止まった同じ移行の物なら、消して最初からやり直す。</param>
    /// <param name="verifier">古い版の .NET と依存 DLL で動く実行ファイル。</param>
    /// <param name="progress">進みを知らせる先。</param>
    internal static MigrationResult Run(string root,string destination,string verifier,Action<string> progress,CancellationToken cancellation,TimeSpan? idleLimit=null){
        root=Full(root);
        destination=Full(destination);
        verifier=Path.GetFullPath(verifier);
        var work=destination+".work";
        if(ManagementPlacement.Overlaps(root,destination)||ManagementPlacement.Overlaps(root,work)){
            throw new ArgumentException("新しい管理領域は、古い管理領域の外に指定してください。");
        }else if(!File.Exists(verifier)){
            throw new FileNotFoundException("旧ホストの実行ファイルがありません。",verifier);
        }else{
        }
        using var owner=Program.LockOffline(root);
        CheckSource(root);
        var created=!Directory.Exists(destination);
        Prepare(root,destination,work);
        CheckSpace(root,destination);
        progress("古い管理領域のファイルを調べる");
        var record=new MigrationRecord(MigrationState.Building,root,work,Fingerprint(root),DateTimeOffset.UtcNow,[]);
        Directory.CreateDirectory(destination);
        // 作業の写しを作る前に、作りかけの印と写しの場所を残す。途中で落ちても、次に消してよい物が分かる
        _=record.Write(destination);
        try{
            var (databases,notes)=Build(record,destination,verifier,idleLimit??SourceHost.DefaultIdleLimit,progress,cancellation);
            progress("作業用の写しを消す");
            DeleteDirectory(work);
            if(Fingerprint(root)!=record.Fingerprint){
                throw new IOException("移している間に、古い管理領域のファイルが変わりました。");
            }else{
            }
            _=(record with{State=MigrationState.Checking,Notes=notes}).Write(destination);
            return new(MigrationState.Checking,root,destination,databases,notes,
                "新しい管理領域でサーバーを起動し、読み取りだけで主な画面を確かめてください。よければサーバーを止め、switch-database-migration で切り替えます。やめるなら revert-database-migration を実行します。");
        }catch(Exception error){
            try{
                Discard(destination,work,created);
            }catch(Exception cleanup) when(cleanup is IOException or UnauthorizedAccessException){
                throw new AggregateException("移行に失敗し、作りかけの新しい管理領域も消せませんでした。古い管理領域は変わっていません。原因を直して同じ命令を実行すると、最初からやり直します。",error,cleanup);
            }
            throw;
        }
    }
    private static (string[] Databases,string[] Notes) Build(MigrationRecord record,string destination,string verifier,TimeSpan idleLimit,Action<string> progress,CancellationToken cancellation){
        var (root,work)=(record.Source,record.Work);
        progress("作業用の写しを作る");
        Program.CopyLocked(root,work,cancellation);
        progress("旧ホストで写しの変更記録を当て、監査記録を転記する");
        var instance=SourceHost.ReadOutput(verifier,[SettleCommand,"--root",work],idleLimit,cancellation);
        if(!Guid.TryParseExact(instance,"N",out _)){
            throw new InvalidDataException("旧ホストの答えが、管理領域の識別番号ではありません。この版の移行に対応した旧ホストを指定してください。答え: "+instance);
        }else{
        }
        using var owner=ManagementStore.OpenExclusiveLock(destination);
        progress("管理情報を移して照合する");
        using(var rows=new RowTransfer(new RowPipe(()=>SourceHost.Connect(verifier,[ExportCommand,"--root",work],idleLimit,cancellation)),SystemReceipt(instance))){
            using(var system=new ManagementAuditDatabase(ManagementStore.DatabaseOptions(destination))){
                rows.Import(system,cancellation);
            }
            using(var system=new ManagementAuditDatabase(ManagementStore.DatabaseOptions(destination))){
                rows.Verify(system,cancellation);
            }
        }
        progress("定義と下書きを写す");
        CopyFiles(work,destination,cancellation);
        var notes=new List<string>();
        foreach(var name in new[]{"backups","removed-generations"}){
            if(HasFiles(Path.Combine(root,name))){
                notes.Add($"{name} は移していません。古い管理領域に残っています。");
            }else{
            }
        }
        if(Diagnostics.Any(name=>HasFiles(Path.Combine(root,name)))){
            notes.Add("実行の履歴などの診断の記録は移していません。新しい側で最初から取ります。");
        }else{
        }
        var databases=new List<string>();
        using(var store=ManagementStore.OpenForMigration(destination,owner)){
            store.LoadDatabasePlacement();
            RetireOldRecords(store,notes);
            var active=store.PlacementRecords<DefinitionVersion>("active").Where(static item=>item.Definition.Kind==DefinitionKind.Database).ToArray();
            foreach(var version in active){
                cancellation.ThrowIfCancellationRequested();
                if(!store.IsPresentDatabase(version)){
                    notes.Add($"DB {version.Database} は、古い管理領域に世代のフォルダーがないので、移していません。");
                    continue;
                }else{
                }
                progress($"DB {version.Database} を移して照合する（{databases.Count+1} / {active.Length}）");
                MigrationInspection.RequireSettled(Path.Combine(work,version.StoragePath,"data"));
                var receipt=EmptyDatabaseRebuild.Receipt(store.InstanceId,version.Definition.Id,version.Version,version.ArtifactHash);
                using var rows=HostRebuildRows.Open(verifier,work,receipt,version.Definition.Id,version.Version,version.ArtifactHash,idleLimit,cancellation);
                var operation=EmptyDatabaseRebuild.Republish(store,version,rows,null,
                    ()=>_=EmptyDatabaseRebuild.Active(store,version.Definition.Id,version.Version,version.ArtifactHash),cancellation);
                databases.Add($"{version.Database} v{operation.PublishedVersion}");
            }
            if(active.Any(static version=>version.Version>1)){
                notes.Add("DB の行は、公開中の版だけを移しました。前の版の行は、古い管理領域に残っています。");
            }else{
            }
        }
        progress("新しい管理領域を開き直して確かめる");
        using(var store=ManagementStore.OpenForMigration(destination,owner)){
            store.LoadDatabasePlacement();
            using var runtime=new NativeRuntime(store,startAuditWorker:false);
            runtime.CheckDatabases(cancellation);
        }
        return ([..databases],[..notes]);
    }
    /// <summary>古い側にしかない行や変更記録を指している管理情報を、終わった物として閉じる。</summary>
    private static void RetireOldRecords(ManagementStore store,List<string> notes){
        var origins=store.PlacementRecords<AuditOrigin>("auditOrigin").Where(static origin=>!origin.Drained).ToArray();
        foreach(var origin in origins){
            if(origin.AcknowledgedLsn is null||origin.AcknowledgedLsn<origin.DurableLsn){
                throw new ManagementException("RecoveryRequired",$"監査ログへの転記が終わっていない世代があります。DB: {origin.Database}、場所: {origin.StoragePath}。");
            }else{
            }
        }
        var validations=store.PlacementRecords<ValidationDatabase>("validation").Where(static validation=>!validation.Deleted).ToArray();
        if(origins.Length==0&&validations.Length==0){
            return;
        }else{
        }
        store.Write(()=>{
            foreach(var origin in origins){
                store.Put("auditOrigin",origin.WalId.ToString("N"),origin with{Drained=true});
            }
            foreach(var validation in validations){
                store.Put("validation",validation.Id,validation with{Deleted=true});
            }
        });
        if(validations.Length!=0){
            notes.Add($"検証用の DB {validations.Length} 件は移していません。要るときは作り直してください。");
        }else{
        }
    }
    /// <summary>旧ホストの側。写しを開いて、途中の仕事がないことを確かめ、変更記録を当て終えて閉じる。</summary>
    /// <returns>管理領域の識別番号。</returns>
    internal static string Settle(string root,CancellationToken cancellation){
        using var owner=Program.LockOffline(root);
        using var store=new ManagementStore(root,owner,true);
        store.LoadDatabasePlacement();
        var unfinished=ManagementService.FindUnfinished(store);
        if(unfinished.Length!=0){
            throw new ManagementException("Conflict","終わっていない仕事があるので移せません。元の版のサーバーを起動して、終わらせてから正しく止めてください。"+string.Join(" ",unfinished));
        }else{
        }
        using var runtime=new NativeRuntime(store,startAuditWorker:false);
        runtime.Settle(cancellation);
        return store.InstanceId.ToString("N");
    }
    /// <summary>旧ホストの側。管理情報の行を、頼まれた表ごとに返す。</summary>
    internal static void ServeSystem(string root,Stream requests,Stream output){
        using var owner=Program.LockOffline(root);
        string instance;
        using(var store=new ManagementStore(root,owner,true)){
            instance=store.InstanceId.ToString("N");
        }
        using var system=new ManagementAuditDatabase(ManagementStore.DatabaseOptions(Path.GetFullPath(root)));
        RowPipe.Serve(system,SystemReceipt(instance),requests,output);
    }
    private static string SystemReceipt(string instance)=>"system "+instance;
    /// <summary>新しい管理領域に切り替える。サーバーは、どちらも止めておく。</summary>
    /// <param name="config">管理領域の場所を書き換える起動設定ファイル。null なら、起動の指定は利用者が変える。</param>
    internal static MigrationResult Switch(string destination,string? config){
        destination=Full(destination);
        using var owner=Program.LockOffline(destination);
        var record=Require(destination);
        if(record.State is not (MigrationState.Checking or MigrationState.Switched)){
            throw new ManagementException("Conflict",$"切り替えられるのは、確認中の管理領域だけです。今の状態: {record.State}。");
        }else{
        }
        using var source=Program.LockOffline(record.Source);
        if(record.State==MigrationState.Checking&&Fingerprint(record.Source)!=record.Fingerprint){
            throw new ManagementException("Conflict","移した後に、古い管理領域が変わりました。このまま切り替えると、その変更が失われます。revert-database-migration で取り消してから、移行をやり直してください。");
        }else{
        }
        if(config is not null){
            config=Full(config);
            if(ManagementPlacement.Overlaps(record.Source,config)){
                throw new ArgumentException($"起動設定ファイルが古い管理領域の中にあります。外へ移してから切り替えてください。場所: {config}");
            }else if(record.Config is not null&&record.Config!=config){
                throw new ArgumentException($"前の切り替えと、起動設定ファイルが違います。前の指定: {record.Config}");
            }else{
            }
            // 起動設定を書き換えた直後に落ちても取り消せるように、先に場所を残す
            record=(record with{Config=config}).Write(destination);
            Redirect(config,record.Source,destination);
        }else{
        }
        if(record.State==MigrationState.Checking){
            // ここで落ちても、新しい側は読み取りだけなので、どちらにも食い違いは生まれない
            record=(record with{State=MigrationState.Switched}).Write(destination);
        }else{
        }
        var next="サーバーを起動してください。";
        if(record.Config is null){
            next="起動の指定（--root など）を新しい管理領域に変えて、サーバーを起動してください。";
        }else{
        }
        return new(record.State,record.Source,destination,[],record.Notes,
            next+"すぐに新しいバックアップを取り、古い管理領域は決めた日数だけ残してください。要らなくなったら delete-migrated-source で消します。");
    }
    /// <summary>移行を取り消し、古い管理領域に戻す。</summary>
    /// <param name="discardsChanges">切り替えた後の新しい側の変更を捨ててよいか。</param>
    internal static MigrationResult Revert(string destination,bool discardsChanges){
        destination=Full(destination);
        using var owner=Program.LockOffline(destination);
        var record=Require(destination);
        if(record.State==MigrationState.Building){
            throw new ManagementException("Conflict","移行の途中なので、取り消す物はありません。古い管理領域は、そのまま使えます。");
        }else if(record.State is MigrationState.SourceDeleting or MigrationState.SourceDeleted){
            throw new ManagementException("Conflict","古い管理領域を消した後なので、取り消せません。");
        }else if(record.State==MigrationState.Switched&&record.UsedAt is {} used&&!discardsChanges){
            throw new ManagementException("Conflict",$"切り替えた後、{used.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz",CultureInfo.InvariantCulture)} から新しい側を書き込める状態で使っています。取り消すと、それからの変更が失われます。捨ててよければ --discard-new-changes を付けてください。");
        }else{
        }
        using var source=Program.LockOffline(record.Source);
        // 先に新しい側を閉じる。両方に書ける時間を作らない
        record=(record with{State=MigrationState.Reverted}).Write(destination);
        if(record.Config is {} config){
            Redirect(config,destination,record.Source);
        }else{
        }
        return new(record.State,record.Source,destination,[],[],"古い版のサーバーを、古い管理領域で起動してください。新しい管理領域はもう開けません。フォルダーごと消してかまいません。");
    }
    /// <summary>切り替えた後に、古い管理領域を消す。バックアップは残す。</summary>
    internal static MigrationResult DeleteSource(string destination,CancellationToken cancellation){
        destination=Full(destination);
        using var owner=Program.LockOffline(destination);
        var record=Require(destination);
        var backups=Path.Combine(record.Source,"backups");
        if(record.State==MigrationState.Switched){
            using(Program.LockOffline(record.Source)){
                if(Fingerprint(record.Source)!=record.Fingerprint){
                    throw new ManagementException("Conflict","移した後に、古い管理領域が変わっています。移していない変更があるかもしれないので、消しません。");
                }else{
                }
            }
            // 消す前に、新しい側の全部の DB が開けることを確かめる
            using(var store=ManagementStore.OpenForMigration(destination,owner)){
                store.LoadDatabasePlacement();
                using var runtime=new NativeRuntime(store,startAuditWorker:false);
                runtime.CheckDatabases(cancellation);
            }
            cancellation.ThrowIfCancellationRequested();
            record=(record with{State=MigrationState.SourceDeleting}).Write(destination);
        }else if(record.State is not (MigrationState.SourceDeleting or MigrationState.SourceDeleted)){
            throw new ManagementException("Conflict",$"古い管理領域を消せるのは、切り替えた後だけです。今の状態: {record.State}。");
        }else{
        }
        if(record.State==MigrationState.SourceDeleting){
            DeleteSourceFiles(record.Source);
            record=(record with{State=MigrationState.SourceDeleted}).Write(destination);
        }else{
        }
        string[] notes=[];
        if(Directory.Exists(backups)){
            notes=[$"バックアップは残しました。古い版でだけ復元できます。場所: {backups}"];
        }else{
        }
        return new(record.State,record.Source,destination,[],notes,"移行は終わりました。");
    }
    private static void DeleteSourceFiles(string source){
        if(!Directory.Exists(source)){
            return;
        }else{
        }
        SourceWorkspace.CheckLinks(source);
        using(ManagementStore.OpenExclusiveLock(source)){
            // 途中で止まっても、壊れた管理領域として開かれないように、管理情報から消す
            DeleteDirectory(Path.Combine(source,"system"));
            foreach(var entry in new DirectoryInfo(source).EnumerateFileSystemInfos().Where(static entry=>entry.Name is not ("backups" or "management.lock")).ToArray()){
                DeleteEntry(entry);
            }
        }
        File.Delete(Path.Combine(source,"management.lock"));
        if(!Directory.EnumerateFileSystemEntries(source).Any()){
            Directory.Delete(source);
        }else{
        }
    }
    private static MigrationRecord Require(string destination)=>MigrationRecord.Read(destination)??
        throw new ManagementException("NotFound",$"移行で作った管理領域ではありません。migrate-database の --destination に指定した場所を指定してください。場所: {destination}");
    private static string Full(string path){
        path=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        SourceWorkspace.CheckLinks(path);
        return path;
    }
    /// <summary>まるごと移せる形かを確かめる。</summary>
    private static void CheckSource(string root){
        if(MigrationRecord.Read(root) is {State:not (MigrationState.Switched or MigrationState.SourceDeleting or MigrationState.SourceDeleted)} record){
            throw new ManagementException("Conflict",$"移行が終わっていない管理領域は、移せません。今の状態: {record.State}。");
        }else if(File.Exists(Path.Combine(root,"table-storage.json"))){
            throw new ManagementException("Unsupported","表ごとに別の保存先を使う管理領域は、まだ移せません。設定: "+Path.Combine(root,"table-storage.json"));
        }else{
        }
        foreach(var entry in Entries(root)){
            if((entry.Attributes&FileAttributes.ReparsePoint)!=0||Path.GetDirectoryName(entry.FullName)==Path.Combine(root,"generations")&&entry.Name.EndsWith(".lnk",StringComparison.OrdinalIgnoreCase)){
                throw new ManagementException("Unsupported","リンクで管理領域の外に置いた物があるので、まだ移せません。中へ戻してから移してください。場所: "+entry.FullName);
            }else if(entry.Name==TableStorage.LayoutFile){
                throw new ManagementException("Unsupported","表ごとに別の保存先を使う DB は、まだ移せません。場所: "+Path.GetDirectoryName(entry.FullName));
            }else{
            }
        }
    }
    /// <summary>行き先を空にする。前に途中で止まった同じ移行の物だけを消す。</summary>
    private static void Prepare(string root,string destination,string work){
        if(MigrationRecord.Read(destination) is {} previous){
            if(previous.State!=MigrationState.Building){
                throw new IOException($"新しい管理領域の場所に、前に移した管理領域があります。別の場所を指定してください。状態: {previous.State}、場所: {destination}");
            }else if(previous.Source!=root||previous.Work!=work){
                throw new IOException($"新しい管理領域の場所に、別の管理領域からの作りかけがあります。別の場所を指定してください。元: {previous.Source}");
            }else{
                Discard(destination,work,deletesDestination:false);
            }
        }else if(File.Exists(destination)||Directory.Exists(destination)&&Directory.EnumerateFileSystemEntries(destination).Any()){
            throw new IOException($"新しい管理領域の場所に、すでにファイルがあります。まだないフォルダーを指定してください。場所: {destination}");
        }else{
        }
        if(Path.Exists(work)){
            throw new IOException($"作業用の写しの場所に、すでに何かあります。別の --destination を指定してください。場所: {work}");
        }else{
        }
    }
    /// <summary>作りかけの新しい管理領域と写しを消す。印は最後に消すので、途中で止まってもやり直せる。</summary>
    private static void Discard(string destination,string work,bool deletesDestination){
        DeleteDirectory(work);
        foreach(var entry in new DirectoryInfo(destination).EnumerateFileSystemInfos().Where(static entry=>entry.Name!=MigrationRecord.FileName).ToArray()){
            DeleteEntry(entry);
        }
        File.Delete(Path.Combine(destination,MigrationRecord.FileName));
        if(deletesDestination){
            Directory.Delete(destination);
        }else{
        }
    }
    private static void DeleteDirectory(string path){
        SourceWorkspace.CheckLinks(path);
        if(Directory.Exists(path)){
            Directory.Delete(path,recursive:true);
        }else{
        }
    }
    private static void DeleteEntry(FileSystemInfo entry){
        if(entry is DirectoryInfo directory&&(entry.Attributes&FileAttributes.ReparsePoint)==0){
            directory.Delete(recursive:true);
        }else{
            entry.Delete();
        }
    }
    private static void CheckSpace(string root,string destination){
        var files=Entries(root).OfType<FileInfo>().ToArray();
        var backups=Path.Combine(root,"backups")+Path.DirectorySeparatorChar;
        // 作業用の写しと、バックアップを除いた新しい管理領域の2つ分と、DB を作り直すビルドの作業場所(1つずつ使って消す)
        var required=checked(files.Sum(static file=>file.Length)+files.Where(file=>!file.FullName.StartsWith(backups,StringComparison.Ordinal)).Sum(static file=>file.Length)+
            DraftSdkBuilder.WorkspaceBytes());
        var available=MigrationInspection.AvailableBytes(destination);
        if(available<required){
            throw new IOException($"空きが足りません。必要: {MigrationInspection.Bytes(required)}、今の空き: {MigrationInspection.Bytes(available)}。何も作っていません。");
        }else{
        }
    }
    /// <summary>ファイルの一覧（場所、長さ、更新時刻）の値。中身は読まない。</summary>
    internal static string Fingerprint(string root){
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach(var file in Entries(root).OfType<FileInfo>().OrderBy(static file=>file.FullName,StringComparer.Ordinal)){
            hash.AppendData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture,$"{Path.GetRelativePath(root,file.FullName)}\0{file.Length}\0{file.LastWriteTimeUtc.Ticks}\0")));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    /// <summary>管理領域の中の全部の物。錠と、ビルドの作業場所は除く。リンクの先はたどらない。</summary>
    private static IEnumerable<FileSystemInfo> Entries(string root){
        var directories=new Queue<DirectoryInfo>([new(root)]);
        while(directories.TryDequeue(out var directory)){
            foreach(var entry in directory.EnumerateFileSystemInfos("*",AllFiles)){
                if(directory.FullName==root&&(entry.Name=="management.lock"||ManagementStore.IsBuildWorkEntry(entry.Name))){
                    continue;
                }else{
                }
                yield return entry;
                if(entry is DirectoryInfo child&&(entry.Attributes&FileAttributes.ReparsePoint)==0){
                    directories.Enqueue(child);
                }else{
                }
            }
        }
    }
    private static bool HasFiles(string directory)=>Directory.Exists(directory)&&Directory.EnumerateFiles(directory,"*",SearchOption.AllDirectories).Any();
    private static void CopyFiles(string work,string destination,CancellationToken cancellation){
        foreach(var entry in new DirectoryInfo(work).EnumerateFileSystemInfos()){
            if(Excluded.Contains(entry.Name)||ManagementStore.IsBuildWorkEntry(entry.Name)){
                continue;
            }else{
                Copy(entry,Path.Combine(destination,entry.Name),keepsRows:true,cancellation);
            }
        }
        var generations=new DirectoryInfo(Path.Combine(work,"generations"));
        if(generations.Exists){
            Copy(generations,Path.Combine(destination,"generations"),keepsRows:false,cancellation);
        }else{
        }
    }
    /// <param name="keepsRows">世代の行と変更記録も写すか。写さないときは、世代を見分ける印と保存の目録だけを残す。</param>
    private static void Copy(FileSystemInfo entry,string target,bool keepsRows,CancellationToken cancellation){
        cancellation.ThrowIfCancellationRequested();
        if(entry is not DirectoryInfo directory){
            File.Copy(entry.FullName,target,overwrite:false);
            return;
        }else{
        }
        Directory.CreateDirectory(target);
        // 世代の data は、manifest.json と同じフォルダーにある
        var isGeneration=!keepsRows&&File.Exists(Path.Combine(directory.FullName,"manifest.json"));
        foreach(var child in directory.EnumerateFileSystemInfos()){
            if(isGeneration&&child.Name=="data"){
                CopyDataShell(child.FullName,Path.Combine(target,child.Name));
            }else if(!keepsRows&&!isGeneration&&ManagementPlacement.IsPendingDirectory(child.Name)){
                // 公開しなかった候補。写しても使われない
                continue;
            }else{
                Copy(child,Path.Combine(target,child.Name),keepsRows||isGeneration,cancellation);
            }
        }
    }
    private static void CopyDataShell(string source,string target){
        foreach(var (directory,files) in new (string,string[])[]{
            ("",[ManagementPlacement.PlacementIdentity]),("store-v2",[ManagementPlacement.PlacementIdentity,"store.json"]),("wal-v2",[ManagementPlacement.PlacementIdentity])}){
            Directory.CreateDirectory(Path.Combine(target,directory));
            foreach(var file in files){
                var from=Path.Combine(source,directory,file);
                if(File.Exists(from)){
                    File.Copy(from,Path.Combine(target,directory,file),overwrite:false);
                }else{
                }
            }
        }
    }
    /// <summary>起動設定ファイルの、<paramref name="from"/> の中を指す場所を <paramref name="to"/> に書き換える。ほかの項目は変えない。</summary>
    private static void Redirect(string config,string from,string to){
        var current=ManagementLaunchConfiguration.Read(config);
        var root=Path.TrimEndingDirectorySeparator(current.Root);
        if(root!=from&&root!=to){
            throw new ManagementException("Conflict",$"起動設定の管理領域が、移行の対象と違います。設定: {current.Root}、対象: {from}");
        }else{
        }
        var json=JsonNode.Parse(File.ReadAllText(config))!.AsObject();
        foreach(var (name,path) in new[]{(nameof(ManagementLaunchConfiguration.Root),root),(nameof(ManagementLaunchConfiguration.Certificate),current.Certificate)}){
            var relative=Path.GetRelativePath(from,path);
            if(Path.IsPathRooted(relative)||relative==".."||relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal)){
                continue;
            }else{
            }
            var next=Path.GetFullPath(relative,to);
            if(!Path.Exists(next)){
                throw new FileNotFoundException("起動設定が指すファイルが、切り替え先にありません。",next);
            }else{
                json[json.Single(item=>item.Key.Equals(name,StringComparison.OrdinalIgnoreCase)).Key]=next;
            }
        }
        // 管理領域と証明書の場所を、1回の置き換えで切り替える
        SourceWorkspace.Atomic(config,json.ToJsonString(new(){WriteIndented=true,Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}));
    }
}
