using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Seamless.Database;
namespace Seamless.Management.Server;
/// <summary>実行中の Server が、IDE からの状態照会と停止に答えるための情報。</summary>
internal sealed record RunningApplication(bool Development,Action Stop);
/// <summary>稼働中の Server の状態。起動時の引数は、版を切り替えた後に同じ条件で起動するために使う。</summary>
internal sealed record ApplicationState(string[] Arguments,string WorkingDirectory,bool Development);
internal sealed record ApplicationChange(string Base,string Bundle,string[] Changes,DiscardedData[] Discarded,Dictionary<string,long> Rows);
public sealed partial class ManagementService{
    /// <summary>起動時の候補を保存する専用の所有者。Manager や VS Code の対話的な下書きとは分ける。</summary>
    private const string ApplicationOwner="local-owner";
    internal RunningApplication? Application{get;set;}
    private RunningApplication RequireApplication()=>this.Application??throw new ManagementException("Unsupported","この Server は、この操作に対応していません。");
    /// <summary>停止の要求に答える。返事を送り終えてから、停止を始める。</summary>
    /// <remarks>停止を始めると管理用の接続口が閉じ、送りかけの返事は取り消される。相手が先に切れて返事を送れなくても、受け付けた停止は行う。</remarks>
    internal async Task StopApplicationAsync(Func<ApplicationState,Task> reply){
        var application=this.RequireApplication();
        var state=new ApplicationState(Environment.GetCommandLineArgs().Skip(1).ToArray(),Environment.CurrentDirectory,application.Development);
        try{await reply(state).ConfigureAwait(false);}
        finally{application.Stop();}
    }
    internal byte[] CopyApplication(JsonElement payload,CancellationToken cancellation){
        this.RequireApplication();
        var destination=payload.GetProperty("destination").GetString();
        if(string.IsNullOrEmpty(destination)||!Path.IsPathFullyQualified(destination)||Directory.Exists(destination)){
            throw new ManagementException("InvalidRequest","写しの保存先には、まだ無いフォルダーを指定してください。");
        }
        using var key=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        this.runtime.CreateOnlineBackup(this.ApplicationVersion().Definition.Id,Guid.NewGuid(),destination,key,cancellation);
        return key.ExportSubjectPublicKeyInfo();
    }
    private DefinitionVersion? FindApplicationVersion(){
        var databases=this.store.PlacementRecords<DefinitionVersion>("active").Where(item=>item.Definition.Kind==DefinitionKind.Database).ToArray();
        if(databases.Length>1){throw new ManagementException("Conflict","管理領域に DB が複数あります。1つのソリューションで使える DB は1つです。");}
        return databases.SingleOrDefault();
    }
    private DefinitionVersion ApplicationVersion()=>this.FindApplicationVersion()??throw new ManagementException("NotFound","管理領域に DB がありません。");
    internal DatabaseContainer OpenProductionDatabase(Type type){
        var active=this.ApplicationVersion();
        if(!this.runtime.IsBuiltFrom(active,type.Assembly)){
            throw new ManagementException("BuildMismatch","Server と運用用 DB の版が一致しません。同じ版のフォルダーにある Server と Store を使ってください。");
        }
        return this.runtime.OpenApplication(active,type);
    }
    internal Dictionary<string,long> ReadRowCounts()=>this.runtime.CountRows(this.ApplicationVersion());
    internal async Task<DatabaseContainer> OpenDevelopmentDatabaseAsync(DevelopmentProjects projects,Type type,CancellationToken cancellation){
        // Seamless や利用者の部品を更新しても、前の版の行を読めるようにする。違いがあれば必ず新しい版を作る。
        this.runtime.AcceptHostUpdate=true;
        var active=this.FindApplicationVersion();
        if(active is null||!this.runtime.IsBuiltFrom(active,type.Assembly)){
            var input=await ReadApplicationInputAsync(projects,type,cancellation).ConfigureAwait(false);
            try{active=this.PublishApplication(input,projects,type,active,true,cancellation);}
            catch(ManagementException error)when(active is not null&&error.Code is "MigrationRequired" or "MigrationFailed" or "Validation"){
                throw new ManagementException(error.Code,"開発用 DB の行を新しい定義へ移せません。元の行は残っています。"+Environment.NewLine+error.Message+Environment.NewLine+
                    "定義を直して起動し直すか、開発用 DB を作り直してください。");
            }
        }
        var database=this.runtime.OpenApplication(active,type);
        this.runtime.RemoveSupersededGenerations(active,cancellation);
        return database;
    }
    /// <summary>運用用の写しを、実行中の Server と同じ DLL の版へ移す。</summary>
    internal Dictionary<string,long> MigrateApplication(SolutionSources.SolutionInput input,DevelopmentProjects projects,Type type,byte[] code,CancellationToken cancellation){
        this.runtime.AcceptHostUpdate=true;
        this.runtime.MigrationCode=code;
        var active=this.PublishApplication(input,projects,type,this.FindApplicationVersion(),false,cancellation);
        this.runtime.RemoveSupersededGenerations(active,cancellation);
        return this.runtime.CountRows(active);
    }
    internal ApplicationChange PlanApplication(SolutionSources.SolutionInput input,DevelopmentProjects projects,Type type,byte[] code,CancellationToken cancellation){
        this.runtime.AcceptHostUpdate=true;
        this.runtime.MigrationCode=code;
        var active=this.FindApplicationVersion();
        var (database,definition)=ReadApplication(input,projects,type,active);
        var version=active?.Version??0;
        var build=SourceBuildArtifactInspector.Inspect(DevelopmentContext(input,definition with{Source=input.Source},version),database.AssemblyPath,cancellation);
        if(active is null){return new("",build.BundleHash,["新しい DB を作ります。"],[],[]);}
        var derived=this.runtime.DeriveMigration(active,type,development:false);
        return new(active.Definition.Id+"/"+active.ArtifactHash,build.BundleHash,this.runtime.DescribeApplicationChange(active,type,derived.Definition),derived.Discarded,this.runtime.CountRows(active));
    }
    internal static Task<SolutionSources.SolutionInput> ReadApplicationInputAsync(DevelopmentProjects projects,Type type,CancellationToken cancellation)=>
        SolutionSources.ReadSolutionInputAsync(new(projects.SchemaProject,"net10.0"){Configuration=projects.ReadConfiguration(type.Assembly)},cancellation);
    private (DevelopmentDatabase Database,Definition Definition) ReadApplication(SolutionSources.SolutionInput input,DevelopmentProjects projects,Type type,DefinitionVersion? active){
        var original=this.ApplicationDefinition(projects.Name,type.FullName!,active);
        return (new(input,original,type.Assembly.Location),original);
    }
    /// <summary>実行中の Server の DB の定義。最初の公開が途中で止まっていたら、残った下書きと同じ DB として続ける。</summary>
    internal Definition ApplicationDefinition(string name,string type,DefinitionVersion? active)=>
        (active?.Definition??new Definition(this.store.FindUnpublishedDatabase(ApplicationOwner,name)??"db-"+Guid.NewGuid().ToString("N"),name,DefinitionKind.Database,type,"",new("project",[],[])))
            with{EntryType=type,IsSqlImport=false,Migration=null};
    /// <summary>実行中の Server と同じ DLL を、この管理領域の新しい版にする。既存の行は新しい形へ移す。</summary>
    private DefinitionVersion PublishApplication(SolutionSources.SolutionInput input,DevelopmentProjects projects,Type type,DefinitionVersion? active,bool development,CancellationToken cancellation){
        var (database,definition)=ReadApplication(input,projects,type,active);
        this.StartDevelopmentDatabase(database,cancellation,type,development);
        return this.store.Read<DefinitionVersion>("active",definition.Id)!;
    }
}
internal sealed partial class NativeRuntime{
    /// <summary>公開中の版が、実行中の DLL と同じビルドから作られたかを調べる。</summary>
    internal bool IsBuiltFrom(DefinitionVersion version,Assembly assembly){
        var (_,manifest)=this.ReadPublishedPlacement(version);
        return manifest.ImportedBuild is{} build&&build.ModuleVersionId==assembly.ManifestModule.ModuleVersionId&&
            build.AssemblySha256==SolutionSources.HashSourceFile(assembly.Location)&&
            SourceBuildArtifactStore.HostCompatibilityError(build,new(StringComparer.OrdinalIgnoreCase)) is null;
    }
    internal string[] DescribeApplicationChange(DefinitionVersion active,Type after,MigrationDefinition? migration)=>
        TypedMigration.Describe(this.OpenExclusive(active).Database.GetType(),after,migration);
    /// <summary>実行中のプログラムの型で DB を開く。業務の処理と管理の操作は同じ DB を使う。</summary>
    internal DatabaseContainer OpenApplication(DefinitionVersion version,Type type){
        if(version.Definition.EntryType!=type.FullName){throw new ManagementException("Conflict","公開中の DB と Server の型が一致しません。再ビルドしてください。");}
        // 監査記録を運ぶ処理も同じログを開く。閉じてから開き直すまで割り込ませない。
        var gate=this.Gate("db:"+version.Definition.Id);
        gate.Wait();
        try{
            if(this.databases.TryRemove(version.Definition.Id,out var previous)){previous.Dispose();}
            return this.Open(version,type).Database;
        }finally{gate.Release();}
    }
    internal Dictionary<string,long> CountRows(DefinitionVersion version){
        var database=this.OpenExclusive(version).Database;
        using var read=database.BeginReadSession();
        return DatabaseTableDeclaration.Read(database.GetType()).ToDictionary(table=>table.Path,table=>TypedMigration.CountRows(database,table),StringComparer.Ordinal);
    }
    /// <summary>行を次の版へ移し終えた古い版と、公開しなかった作りかけの版を消す。未配送の監査記録は先に転記する。</summary>
    internal void RemoveSupersededGenerations(DefinitionVersion active,CancellationToken cancellation){
        var current=this.Full(active.StoragePath);
        var parent=Path.GetDirectoryName(current)!;
        ManagedFiles.CheckLinks(parent);
        var gate=this.Gate("db:"+active.Definition.Id);
        gate.Wait(cancellation);
        try{
            var old=Directory.EnumerateDirectories(parent).Where(path=>ManagementPlacement.TryVersionDirectory(Path.GetFileName(path),out var number)&&number<active.Version&&path!=current).ToArray();
            if(old.Length>0){this.DrainDatabaseDeletionAudit(active.Definition.Id,old.Select(path=>Path.GetRelativePath(this.store.Root,path)).ToArray(),cancellation);}
            // 公開の途中で止められた候補。確定の記録がある物は、復旧に使うので残す。
            var unfinished=this.store.Read<GenerationPromotion>("generationPromotion",active.Definition.Id) is null
                ?Directory.EnumerateDirectories(parent).Where(path=>ManagementPlacement.IsPendingDirectory(Path.GetFileName(path))).ToArray():[];
            foreach(var path in old.Concat(unfinished)){
                ManagedFiles.CheckLinks(path);
                Directory.Delete(path,true);
            }
        }finally{gate.Release();}
    }
}
