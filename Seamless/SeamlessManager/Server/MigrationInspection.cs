using System.Globalization;
using Seamless.Database;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Rdbms;
using Seamless.Database.Transfer;
using Seamless.Execution;
namespace Seamless.Management.Server;
/// <summary>移行の前に「検査だけ」をした結果。何も変えていない。</summary>
/// <param name="Reasons">この版では直接開けない理由。空なら、移さなくても開ける。</param>
/// <param name="Blocks">このままでは移せない理由。1つでもあれば、先に片付ける。</param>
/// <param name="Notes">検査で分からなかったこと。</param>
/// <param name="Tables">表ごとの行数。読めなかったら null で、理由は <paramref name="Notes"/> に入る。</param>
/// <param name="Computed">計算して保存した列を、この版で計算し直した結果。</param>
/// <param name="Queries">移すときに作り直す登録クエリ。</param>
/// <param name="RequiredBytes">管理領域のある場所に要る空き。退避、検証用コピー、新しい世代の3つ分と、ビルドの作業場所の見積もり。</param>
/// <param name="AvailableBytes">管理領域のある場所の、今の空き。</param>
internal sealed record MigrationReport(string Database,string[] Reasons,string[] Blocks,string[] Notes,MigrationTable[]? Tables,
    ComputedColumnResult[] Computed,string[] Queries,long RequiredBytes,long AvailableBytes);
internal sealed record MigrationTable(string Name,RowTransferKind Kind,long Rows);
/// <summary>
/// 移行の理由、行数、必要な空き、扱えない型、計算列の違いを調べる。管理領域は写すだけで、開くのは写しだけ。写しは終わりに消す。
/// 設計：Document/refactoring-designs/20261226-版が変わったときのDBの移行.md の5章
/// </summary>
internal static class MigrationInspection{
    private const string AuditConsumer="audit-v1";
    private const string CopyName="copy";
    private const string VerifierCopyName="verifier";
    /// <param name="work">写しを置く、まだないフォルダー。</param>
    /// <param name="verifier">この版で直接開けないときに、古い依存 DLL で行を読む実行ファイル。なければ、開けない DB の行は調べない。</param>
    internal static MigrationReport Inspect(string root,string id,long version,string artifact,string work,string? verifier,CancellationToken cancellation,TimeSpan? idleLimit=null){
        root=Path.GetFullPath(root);
        work=Path.GetFullPath(work);
        SourceWorkspace.CheckLinks(root);
        SourceWorkspace.CheckLinks(work);
        if(Directory.Exists(work)||File.Exists(work)){
            throw new IOException($"写しの置き場がすでにあります。まだないフォルダーを指定してください。場所: {work}");
        }else if(verifier is not null&&!File.Exists(verifier)){
            throw new FileNotFoundException("旧ホストの検証用実行ファイルがありません。",verifier);
        }else{
        }
        // 検査の写しの分を引かないように、写す前に測る
        var available=AvailableBytes(root);
        try{
            Directory.CreateDirectory(work);
            using(Program.LockOffline(root)){
                Program.CopyLocked(root,Path.Combine(work,CopyName),cancellation);
                if(verifier is not null){
                    // 旧ホストは管理領域を排他で開くので、別の写しを渡す
                    Program.CopyLocked(root,Path.Combine(work,VerifierCopyName),cancellation);
                }else{
                }
            }
            return InspectCopy(available,id,version,artifact,work,verifier,idleLimit??SourceHost.DefaultIdleLimit,cancellation);
        }finally{
            // この命令が作った写しだけを消す
            if(Directory.Exists(work)){
                SourceWorkspace.CheckLinks(work);
                Directory.Delete(work,recursive:true);
            }else{
            }
        }
    }
    private static MigrationReport InspectCopy(long available,string id,long version,string artifact,string work,string? verifier,TimeSpan idleLimit,CancellationToken cancellation){
        var copy=Path.Combine(work,CopyName);
        var rootBytes=new DirectoryInfo(copy).EnumerateFiles("*",SearchOption.AllDirectories).Sum(static file=>file.Length);
        var systemReasons=DatabaseContainer.FindMigrationReasons(Path.Combine(copy,"system"));
        if(systemReasons.Length!=0){
            // 対象の DB の場所も定義も管理情報にあるので、ここから先は調べられない
            return new(id,[..systemReasons.Select(static reason=>"管理情報 "+reason)],["管理情報をこの版で開けないので、DB を1つだけ移すことはできません。migrate-database で管理領域をまるごと移してください。古い管理領域は変えないので、やってみて確かめられます。"],
                ["管理情報を開けないので、DB の行と型は調べていません。"],null,[],[],checked(rootBytes*3),available);
        }else{
        }
        var blocks=new List<string>();
        var notes=new List<string>();
        var reasons=new List<string>();
        MigrationTable[]? tables=null;
        ComputedColumnResult[] computed=[];
        using var owner=Program.LockOffline(copy);
        DefinitionVersion active;
        string receipt;
        string[] queries;
        long generationBytes;
        using(var store=new ManagementStore(copy,owner,true)){
            active=EmptyDatabaseRebuild.Active(store,id,version,artifact);
            receipt=EmptyDatabaseRebuild.Receipt(store.InstanceId,id,version,artifact);
            if(EmptyDatabaseRebuild.HasUnsettledOperation(store,active)){
                blocks.Add("結果が決まっていない操作があります。サーバーを起動して、操作の結果を確かめてください。");
            }else{
            }
            queries=EmptyDatabaseRebuild.Queries(store,active);
            var data=Path.Combine(store.Root,active.StoragePath,"data");
            blocks.AddRange(FindUnsettled(data));
            reasons.AddRange(DatabaseContainer.FindMigrationReasons(data));
            var builder=new DraftSdkBuilder(store.SdkBuildWorkRoot,store.SourceBuilds,store.UsesDefaultBuildWorkRoot);
            using var runtime=new NativeRuntime(store,startAuditWorker:false){SdkBuilder=builder};
            var (placement,host)=runtime.DescribeAvailability(active,new(StringComparer.Ordinal));
            if(placement is not null){
                blocks.Add(placement);
            }else{
            }
            if(host is not null){
                reasons.Add(host);
            }else{
            }
            generationBytes=runtime.MeasureGeneration(active);
            using var compiled=builder.Build(active.Definition,cancellation);
            blocks.AddRange(compiled.Result.Diagnostics.Concat(runtime.ValidateDependents(active.Definition,compiled,cancellationToken:cancellation))
                .Where(static item=>item.Severity=="Error").Select(static item=>$"この版でビルドできません。{item.Code}: {item.Message}"));
            if(compiled.AssemblyBytes.Length!=0){
                using var next=new DatabaseInstance(active.Definition,Path.Combine(work,"next","data"),compiled.Retain());
                next.Open(scratch:true);
                blocks.AddRange(RowTransfer.FindUnsupported(next.Database.GetType()));
                using var current=OpenCurrent();
                if(blocks.Count!=0){
                    notes.Add("移せない理由があるので、行数と計算列は調べていません。");
                }else if(current is not null){
                    Compare(new RowTransfer(new RowPipe(()=>RowPipe.Connect(current.Database,receipt)),receipt),next.Database);
                }else if(verifier is null){
                    notes.Add("この版では開けず、--verifier の指定もないので、行数と計算列は調べていません。");
                }else{
                    Compare(HostRebuildRows.Open(verifier,Path.Combine(work,VerifierCopyName),receipt,id,version,artifact,idleLimit,cancellation),next.Database);
                }
            }else{
            }
            DatabaseInstance? OpenCurrent(){
                if(blocks.Count!=0||reasons.Count!=0){
                    return null;
                }else{
                }
                var instance=new DatabaseInstance(active.Definition,data,runtime.ReadArtifact(active));
                try{
                    instance.Open();
                    return instance;
                }catch(InvalidDataException error){
                    // 版の番号が同じでも、開くときに見本で確かめて、値の形が違えば断る
                    instance.Dispose();
                    reasons.Add(error.Message);
                    return null;
                }catch{
                    instance.Dispose();
                    throw;
                }
            }
        }
        var required=checked(rootBytes*2+generationBytes+DraftSdkBuilder.WorkspaceBytes());
        if(available<required){
            blocks.Add($"空きが足りません。必要: {Bytes(required)}、今の空き: {Bytes(available)}。");
        }else{
        }
        return new(active.Database,[..reasons],[..blocks],[..notes],tables,computed,queries,required,available);
        void Compare(RowTransfer source,DatabaseContainer next){
            using var rows=source;
            tables=[..rows.Tables.Select(static table=>new MigrationTable(table.Name,table.Kind,table.Rows))];
            computed=rows.CompareComputed(next,ConfigureComputed,cancellation);
            rows.Finish();
        }
    }
    /// <summary>計算列の式を、この版で計算できるようにする。できなければ、その理由を返す。</summary>
    internal static string? ConfigureComputed(DatabaseContainer database){
        var catalog=SeamlessCatalogReader.Read(database.GetType()).Catalog;
        try{
            var adapter=new InProcessDatabaseAdapter(database);
            var registry=new DatabaseRegistry();
            registry.Register(catalog.Name,adapter);
            // DB の型に直接書いた表は、目録では dbo、受け口では名前のないスキーマになるので、受け口に合わせる
            var named=adapter.GenerationTableMetadata.Select(static table=>(table.SchemaName,table.TableName)).ToHashSet();
            var schemas=new List<SchemaCatalog>();
            foreach(var schema in catalog.Schemas){
                schemas.Add(schema with{Tables=[..schema.Tables.Where(table=>named.Contains((schema.Name,table.Name)))]});
                schemas.Add(new("",[..schema.Tables.Where(table=>!named.Contains((schema.Name,table.Name)))]));
            }
            adapter.ConfigureComputed(catalog with{Schemas=schemas},registry);
            return null;
        }catch(Exception error) when(error is NotSupportedException or InvalidOperationException or KeyNotFoundException){
            return "計算式を、この版で計算できる形にできません。"+error.Message;
        }
    }
    /// <summary>この場所があるドライブの、今の空き。</summary>
    internal static long AvailableBytes(string path)=>DriveInfo.GetDrives().Where(drive=>QueryPlacementSnapshot.ContainsPath(Path.TrimEndingDirectorySeparator(drive.Name),path))
        .MaxBy(static drive=>drive.Name.Length)!.AvailableFreeSpace;
    internal static string Bytes(long value)=>value.ToString("N0",CultureInfo.InvariantCulture)+" バイト";
    /// <summary>移す前に片付けるべき、変更記録の残り。空なら、正しく閉じている。</summary>
    private static IEnumerable<string> FindUnsettled(string data){
        var changes=DatabaseContainer.ReadStoredChanges(data,AuditConsumer);
        if(changes.Undecided!=0){
            yield return $"結果が決まっていない取引が {changes.Undecided} 件あります。";
        }else{
        }
        if(changes.Unapplied!=0){
            yield return $"当て終えていない変更記録が {changes.Unapplied} 件あります。元の版のサーバーを一度起動して、正しく止めてください。";
        }else{
        }
        if(changes.Unsent!=0){
            yield return $"未送信の監査記録が {changes.Unsent} 件あります。元の版のサーバーを起動して、監査ログへの転記が終わってから止めてください。";
        }else{
        }
    }
    internal static void RequireSettled(string data){
        if(string.Join(" ",FindUnsettled(data)) is {Length:>0} problems){
            throw new ManagementException("RecoveryRequired",problems);
        }else{
        }
    }
}
