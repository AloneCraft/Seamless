using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;

namespace Seamless.Management.Server;

internal sealed record ManagementSession(string User,DateTimeOffset ExpiresAt,string CredentialHash);

public sealed partial class ManagementService:IDisposable{
    /// <summary>取込版の開発 Server と所有者用管理パイプで同一の DB を共有する。寿命はサービスが管理する。</summary>
    public T OpenDevelopmentDatabase<T>(string database,string importedSource) where T:global::Seamless.Database.DatabaseContainer{
        var version=this.store.DatabaseDefinition(database);
        var source=version.Definition.Source.Files.Single().Text;
        if(importedSource.ReplaceLineEndings("\n")!=("global using ApplicationDatabase=global::"+version.Definition.EntryType+";\n"+source).ReplaceLineEndings("\n")){
            throw new ManagementException("Conflict","取込済みの定義と開発ソリューションが一致しません。");
        }
        return (T)this.runtime.OpenDevelopment(version,typeof(T));
    }
    internal global::Seamless.Execution.ExecutionScope CreateTransportResources()=>new(new(){
        ParentBudget=this.store.ResourceBudget,MemoryLimitBytes=this.store.ResourceBudget.MemoryLimitBytes,TemporaryStorageLimitBytes=0,
        TemporaryDirectory=Path.Combine(this.store.Root,"temporary","ipc")
    });
    private readonly ManagementStore store;
    internal global::Seamless.Database.Gateway.Hosting.前景クエリの活動 前景クエリの活動状態=>this.store.前景クエリの活動状態;
    private readonly NativeRuntime runtime;
    private readonly ConcurrentDictionary<string,ManagementSession> sessions=new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string,(int Failures,DateTimeOffset Until)> failures=new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid,CancellationTokenSource> running=new();
    private readonly OperationProgressBoard progress=new();
    private readonly PasswordHasher<UserAccount> hasher=new();
    private bool disposed;
    internal CancellationToken PreviewStopping{get;set;}
    internal Action<string,Guid>? PublicationCheckpoint{get;set;}
    internal Action? BeforeQueryAdmission{get=>this.runtime.BeforeQueryAdmission;set=>this.runtime.BeforeQueryAdmission=value;}
    internal Action? BeforeQueryExecution{get=>this.runtime.BeforeQueryExecution;set=>this.runtime.BeforeQueryExecution=value;}
    internal Action? AfterQueryRow{get=>this.runtime.AfterQueryRow;set=>this.runtime.AfterQueryRow=value;}
    internal WeakReference? LastQueryContext=>this.runtime.LastQueryContext;
    public ManagementService(ManagementStore store):this(store,null){}
    /// <summary>DB 定義の下書きを dotnet SDK でビルドする(11/12 の決定)。製品の入口で有効にする。無効なら内蔵のコンパイル(試験の既定)。</summary>
    public bool UseSdkBuilds{get=>this.runtime.SdkBuilder is not null;set{this.runtime.SdkBuilder=value?this.runtime.SdkBuilder??new DraftSdkBuilder(this.store.SdkBuildWorkRoot,this.store.SourceBuilds,this.store.UsesDefaultBuildWorkRoot):null;}}
    internal DraftSdkBuilder? SdkBuilder=>this.runtime.SdkBuilder;
    public ManagementService(ManagementStore store,ReadAuditOptions? readAudit):this(store,readAudit,true){}
    internal ManagementService(ManagementStore store,ReadAuditOptions? readAudit,bool startAuditWorker,bool startReadAuditWorker=true){readAudit?.Validate();this.store=store;store.LoadDatabasePlacement();this.runtime=new(store,startAuditWorker);this.InitializeExecutionHistory();this.RecoverSolutionPublications();if(readAudit is not null){this.readAuditBuffer=new(readAudit,(id,rows,cancellation)=>{cancellation.ThrowIfCancellationRequested();this.ReadAuditPersisting?.Invoke(Environment.CurrentManagedThreadId);store.ApplyReadSummaryBatch(id,rows);return ValueTask.CompletedTask;},startWorker:startReadAuditWorker,flushOnDispose:startReadAuditWorker);this.runtime.ReadCompleted=sample=>{var ticks=sample.At.UtcTicks;var start=ticks-ticks%readAudit.Window.Ticks;this.readAuditBuffer.Record(new(new(start,TimeSpan.Zero),new(start+readAudit.Window.Ticks,TimeSpan.Zero),store.InstanceId,sample.SubjectId,sample.Database,sample.QueryId,sample.CodeVersion,null));};}this.RecoverStoreMoves();this.StartBackupRecovery();}
    internal const string DebuggerStatusCapability="DebuggerStatusV1";
    public ServerInfo Info{get{string[] capabilities=[DebuggerStatusCapability,"RecoveryGuideV1","NativeManagementV1","StaticPlanV1","PersonalDrafts","ValidationDatabase","ExplicitApply","DefinitionInfoV1","ProtectedSourceV1","NativeCatalogV1","NativeForeignKeysV1","SchemaMigrationsV1","TablePublicationV1","TableRowsV1","UserProfilesV1","DatabaseAuthorizationV1","AuthorizationScopesV1","DatabaseRenameV1","DatabaseDraftV1","DraftPublishedVersionGuardV1","QueryTraceV1","CommonFunctionsV1","ResourceHeatV1","ResourceHeatHistoryV1"];if(this.SdkBuilder is not null){capabilities=[..capabilities,"DatabaseSdkConfirmationV1","DatabaseSnapshotPreviewV1","DatabaseSnapshotPlansV1"];}if(this.serverSettingsHost is not null){capabilities=[..capabilities,"ServerSettingsV1"];}capabilities=[..capabilities,"AuditSearchV1","AuditDeliveryV1","AuditReadMethodsV1","AuditReadBufferV1","OnlineDatabaseBackupV1"];if(this.DevelopmentCalibrationComparison){capabilities=[..capabilities,DevelopmentCalibrationComparisonCapability];}return new(this.store.InstanceId,"1",System.Runtime.InteropServices.RuntimeInformation.OSDescription,capabilities){EnvironmentName=this.environmentName};}}
    internal const string DevelopmentCalibrationComparisonCapability="DevelopmentCalibrationComparisonV1";
    internal bool DevelopmentCalibrationComparison{get;set;}
    private string? environmentName;
    /// <summary>画面に出す環境名。起動設定から渡す値で、管理領域には保存しない。</summary>
    public string? EnvironmentName{get=>this.environmentName;set=>this.environmentName=ManagementLaunchConfiguration.NormalizeEnvironmentName(value);}
    public LoginResult Login(LoginRequest request){
        ObjectDisposedException.ThrowIf(this.disposed,this);ManagementStore.ValidateAccountName(request.Name);
        var name=ManagementStore.Normalize(request.Name);var now=DateTimeOffset.UtcNow;
        foreach(var session in this.sessions){if(session.Value.ExpiresAt<=now){this.sessions.TryRemove(session.Key,out _);}}
        foreach(var entry in this.failures){if(entry.Value.Until.AddMinutes(5)<=now){this.failures.TryRemove(entry.Key,out _);}}
        if(this.sessions.Count>=1024||this.failures.Count>=1024&&!this.failures.ContainsKey(name)){throw new ManagementException("RateLimited","接続数の上限です。");}
        if(this.failures.TryGetValue(name,out var failure)&&failure.Until>now){throw new ManagementException("RateLimited","ログインの再試行をしばらく待ってください。");}
        var user=this.store.Read<UserAccount>("user",name);
        if(user is null||user.Disabled||this.hasher.VerifyHashedPassword(user,user.PasswordHash,request.Password)==PasswordVerificationResult.Failed){
            var count=failure.Failures+1;var until=now;if(count>=5){until=now.AddMinutes(5);count=0;}this.failures[name]=(count,until);throw new ManagementException("Authentication","利用者名またはパスワードを確認してください。");
        }
        this.failures.TryRemove(name,out _);var token=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));var expires=now.AddMinutes(30);
        this.sessions[TokenHash(token)]=new(name,expires,user.PasswordHash);return new(token,expires,new(user.Name,user.Grants,user.Disabled));
    }
    public UserAccount Authenticate(string? token){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        if(token is null||!this.sessions.TryGetValue(TokenHash(token),out var session)||session.ExpiresAt<=DateTimeOffset.UtcNow){throw new ManagementException("Authentication","ログインが必要です。");}
        var user=this.store.Read<UserAccount>("user",session.User);if(user is null||user.Disabled||user.PasswordHash!=session.CredentialHash){throw new ManagementException("Authentication","利用者またはセッションが無効です。再度ログインしてください。");}return user;
    }
    internal UserAccount AuthenticateLocal(string name){
        ObjectDisposedException.ThrowIf(this.disposed,this);ManagementStore.ValidateAccountName(name);
        var user=this.store.Read<UserAccount>("user",ManagementStore.Normalize(name));if(user is null||user.Disabled){throw new ManagementException("Authentication","ローカル接続用の利用者が登録されていないか、無効です。起動設定のLocalUserを確認してください。");}return user;
    }
    public static bool Can(UserAccount user,string database,ManagementPermission permission)=>user.Grants.Any(grant=>(grant.Database==database||grant.Database=="*")&&(grant.Permissions&permission)==permission);
    private static void Require(UserAccount user,string database,ManagementPermission permission){if(!Can(user,database,permission)){throw new ManagementException("Permission","このDBに対する操作権限がありません。");}}
    private UserAccount CurrentActor(UserAccount user){
        // 組み込み・OS所有者IPCの主体は、同名のアプリ利用者とは独立した権限を持つ。
        var actor=user;
        if(user.PasswordHash.Length>0){actor=this.store.Read<UserAccount>("user",ManagementStore.Normalize(user.Name))??throw new ManagementException("Authentication","利用者が存在しません。");}
        if(actor.Disabled){throw new ManagementException("Authentication","利用者が無効です。");}
        return actor;
    }
    public Page<UserInfo> Users(UserAccount user,long cursor=0){Require(user,"*",ManagementPermission.Manage);var page=this.store.List<UserAccount>("user",cursor);return new(page.Items.Select(item=>new UserInfo(item.Name,item.Grants,item.Disabled)).ToArray(),page.NextCursor,page.HasMore);}
    public void ChangeUser(UserAccount actor,ChangeUserRequest change){
        Require(actor,"*",ManagementPermission.Manage);ManagementStore.ValidateAccountName(change.Name);var key=ManagementStore.Normalize(change.Name);
        if(change.Grants.Any(grant=>string.IsNullOrWhiteSpace(grant.Database)||(grant.Permissions&~ManagementPermission.All)!=0)){throw new ManagementException("Validation","権限指定が不正です。");}
        if(key==ManagementStore.Normalize(actor.Name)&&(change.Disabled||!change.Grants.Any(grant=>grant.Database=="*"&&(grant.Permissions&ManagementPermission.Manage)!=0))){throw new ManagementException("Validation","自身の管理権限を解除する操作は受け付けません。");}
        lock(this.store.Gate){var previous=this.store.Read<UserAccount>("user",key);var updated=new UserAccount(change.Name,previous?.PasswordHash??"",change.Grants,change.Disabled);
            if(change.Password is not null){if(change.Password.Length<12){throw new ManagementException("Validation","パスワードは12文字以上にしてください。");}updated=updated with{PasswordHash=this.hasher.HashPassword(updated,change.Password)};}
            if(updated.PasswordHash.Length==0){throw new ManagementException("Validation","新しい利用者にはパスワードが必要です。");}
            this.store.Write(()=>{this.store.Put("user",key,updated);this.store.AddHistory(actor.Name,"*","UserChanged",change.Name,0);});
            if(change.Password is not null||change.Disabled){foreach(var session in this.sessions){if(ManagementStore.Normalize(session.Value.User)==key){this.sessions.TryRemove(session.Key,out _);}}}
        }
    }
    public void ChangePassword(UserAccount actor,ChangePasswordRequest change){
        Require(actor,"*",ManagementPermission.Manage);ManagementStore.ValidateAccountName(change.Name);
        lock(this.store.Gate){var account=this.store.Read<UserAccount>("user",ManagementStore.Normalize(change.Name))??throw new ManagementException("NotFound","利用者が存在しません。");this.ChangeUser(actor,new(account.Name,change.Password,account.Grants,account.Disabled));}
    }
    public Draft SaveDraft(UserAccount user,SaveDraftRequest request){
        var definition=request.Definition.Freeze();ValidateDefinition(definition);Require(user,this.store.CurrentDatabase(definition),ManagementPermission.Edit);
        lock(this.store.Gate){
            var actor=this.CurrentActor(user);
            Require(actor,this.store.CurrentDatabase(definition),ManagementPermission.Edit);
            var previous=this.FindDraft(actor,definition.Id);
            var active=this.store.Read<DefinitionVersion>("active",definition.Id);
            var draft=this.PrepareDraft(actor,request,definition,previous,active);
            definition=draft.Definition;
            var change=draft.DatabaseChange;
            var previousHash=PrimarySourceHash(previous?.Definition);
            var local=IsManagedSourceOwner(actor);
            // ソース変更を伴わない削除予定は、既存の削除マーカーで保存できる。
            if(!local||active is null||!this.store.CanSaveDatabaseDeletionMarkerOnly(draft,active)){
                this.store.SaveDraftFile(draft,local,replaceHash:previousHash);
            }
            if(definition.Kind==DefinitionKind.Database){
                var entry=active?.Database??definition.Database;
                if(change is{Delete:true}||this.store.HasDeletionMarker(entry)){this.store.SetDeletionMarker(entry,change is{Delete:true});}
                if(change is null&&active is not null&&this.store.ReadDraft(user.Name,definition.Id) is null){draft=draft with{Revision=0};}
            }
            var subject=DraftSubject(user.Name,definition.Id);
            this.ReleaseConfirmation(subject);
            this.ReleaseSnapshotConfirmations(subject);
            this.ReleaseImportedBuild(subject);
            this.store.Write(()=>{
                if(active is null&&definition.Kind==DefinitionKind.Database){this.store.DetachMissingDatabases(definition.Database,definition.Id);}
                this.store.AddHistory(user.Name,this.store.CurrentDatabase(definition),"DraftSaved",definition.Id,draft.Revision);
            });
            return draft;
        }
    }
    private Draft PrepareDraft(UserAccount actor,SaveDraftRequest request,Definition definition,Draft? previous,DefinitionVersion? active){
        var justPublished=previous is null&&active?.Owner==actor.Name&&active.Version==request.BaseVersion&&
            active.AppliedDraftRevision==request.ExpectedRevision;
        if(!justPublished&&((previous?.Revision??0)!=request.ExpectedRevision||
            request.ExpectedDraft is{} expected&&(previous is null||!expected.Matches(previous)))){
            throw new ManagementException("Conflict","下書きの版が変わりました。");
        }
        if(request.ExpectedPublishedVersion is{} version&&((active?.Version??0)!=version||request.BaseVersion!=version)){
            throw new ManagementException("Conflict","確認後に稼働版が変わりました。差分を開き直してください。");
        }
        if(active is null&&definition.Kind==DefinitionKind.Database&&definition.Database.Equals("system",StringComparison.OrdinalIgnoreCase)){throw new ManagementException("Validation","systemはシステムDB名です。");}
        if(active is not null&&(active.Definition.Database!=definition.Database||active.Definition.Kind!=definition.Kind)){throw new ManagementException("Conflict","既存の定義のDB・種類は変更できません。");}
        if(definition.Kind==DefinitionKind.Database&&this.store.List<DefinitionVersion>("active",predicate:item=>item.Definition.Kind==DefinitionKind.Database&&string.Equals(item.Database,this.store.CurrentDatabase(definition),StringComparison.OrdinalIgnoreCase)&&item.Definition.Id!=definition.Id&&this.store.IsPresentDatabase(item)).Items.Length>0){throw new ManagementException("Conflict","このDBには既に別のDB定義があります。");}
        if(request.ClearDatabaseChange&&request.DatabaseChange is not null){throw new ManagementException("InvalidRequest","DBの変更指定が重複しています。");}
        var change=request.ClearDatabaseChange?null:request.DatabaseChange??previous?.DatabaseChange;
        if(previous?.DatabaseChange?.RelationalSource is{} origin&&change?.RelationalSource!=origin){
            throw new ManagementException("Conflict","関係代数の変換元を変えるには、公開版から下書きを作り直してください。");
        }
        // 未公開の DB ファイルは読み込み時も新規作成として扱う。初回の再読込で版を進めない。
        var plain=ManagementStore.IsPlainDatabase(definition);
        if(plain){
            if(active is null){change??=new(null);}
            if(IsManagedSourceOwner(actor)){ManagedDatabaseFiles.SortExtras(definition.Source.Files.AsSpan(1));}
        }
        this.CheckDatabaseDraft(actor,definition,change,active);
        if(active is not null&&this.store.HasDeletionMarker(active.Database)&&change is not{Delete:true}){
            Require(actor,active.Database,ManagementPermission.Manage);
        }
        if(plain&&(change?.NewName??change?.NameBeforeDeletion) is{} name){
            definition=DatabaseDesigner.PrepareManagedDatabase(definition,name);
        }
        var renames=request.QueryRenames;
        if(renames is null&&previous?.QueryRenames is not null&&previous.BaseVersion==request.BaseVersion&&previous.Definition.Hash()==definition.Hash()){
            renames=previous.QueryRenames;
        }
        return new Draft(definition,actor.Name,checked(Math.Max(request.ExpectedRevision,active?.AppliedDraftRevision??0)+1),request.BaseVersion,DateTimeOffset.UtcNow){
            DatabaseChange=change,QueryRenames=CheckedQueryRenames(definition,request.BaseVersion,renames)
        };
    }
    private static QueryDraftRename[]? CheckedQueryRenames(Definition definition,long baseVersion,QueryDraftRename[]? renames){
        if(renames is null||renames.Length==0){return null;}
        if(definition.Kind!=DefinitionKind.Database||baseVersion<=0||renames.Length>16384||
            renames.Any(row=>row is null||!Enum.IsDefined(row.Part)||!ValidName(row.Query)||!ValidName(row.Before)||!ValidName(row.After)||
                row.Before==row.After||row.Part==QueryDraftRenamePart.Query&&row.Query!=row.After)||
            renames.Select(row=>(row.Query,row.Part,row.After)).Distinct().Count()!=renames.Length||
            renames.Select(row=>(row.Query,row.Part,row.Before)).Distinct().Count()!=renames.Length){
            throw new ManagementException("InvalidRequest","下書きのビュー・関数の改名記録が不正です。");
        }
        return renames.ToArray();

        static bool ValidName(string text)=>!string.IsNullOrWhiteSpace(text)&&text.Length<=2048&&!text.Any(char.IsControl);
    }
    public Draft? FindDraft(UserAccount user,string id)=>this.FindDraft(user,id,refresh:true);
    private Draft? FindDraft(UserAccount user,string id,bool refresh){
        lock(this.store.Gate){
            var draft=this.store.ReadDraft(user.Name,id,refresh,(definition,active)=>{
                if(definition is not null){Require(user,this.store.CurrentDatabase(definition),ManagementPermission.Edit);}
                else if(active is not null){Require(user,active.Database,ManagementPermission.Edit);}
            });
            var subject=DraftSubject(user.Name,id);
            if(this.store.ConfirmedSourceBuilds.TryGetValue(subject,out var confirmed)&&confirmed.Build.DraftRevision!=draft?.Revision){this.ReleaseConfirmation(subject);}
            if(this.store.ImportedSourceBuilds.TryGetValue(subject,out var imported)&&imported.Build.DraftRevision!=draft?.Revision){this.ReleaseImportedBuild(subject);}
            return draft;
        }
    }
    public Draft GetDraft(UserAccount user,string id,long? revision=null){
        var draft=this.FindDraft(user,id)??throw new ManagementException("NotFound","個人の下書きがありません。");
        if(revision.HasValue&&draft.Revision!=revision){throw new ManagementException("Conflict","下書きの版が変わっています。");}return draft;
    }
    public Page<DefinitionSummary> Definitions(UserAccount user,long cursor=0)=>this.store.SelectPage<DefinitionVersion,DefinitionSummary>("active",cursor,100,item=>Can(user,this.store.CurrentDatabase(item.Definition),ManagementPermission.View),item=>new(new(item.Definition.Id,this.store.CurrentDatabase(item.Definition),item.Definition.Kind,item.Definition.EntryType,item.Definition.EntryMember,item.Definition.WritesData),item.Version,item.Owner,item.CreatedAt,item.ArtifactHash));
    public Page<DraftSummary> Drafts(UserAccount user,long cursor=0)=>this.DraftPage(cursor,item=>ManagementStore.Normalize(item.Owner)==ManagementStore.Normalize(user.Name)&&Can(user,this.store.CurrentDatabase(item.Definition),ManagementPermission.Edit)&&
        (item.Definition.Kind!=DefinitionKind.Database||this.store.HasDraftChanges(item)),
        item=>new(new(item.Definition.Id,this.store.CurrentDatabase(item.Definition),item.Definition.Kind,item.Definition.EntryType,item.Definition.EntryMember,item.Definition.WritesData),item.Revision,item.BaseVersion,item.SavedAt));
    private Page<DraftSummary> DraftPage(long cursor,Func<Draft,bool> filter,Func<Draft,DraftSummary> convert){
        if(cursor is <0 or >int.MaxValue){throw new ManagementException("InvalidRequest","下書き一覧のカーソルが不正です。");}
        lock(this.store.Gate){
            var items=this.store.DraftHeaders().Where(filter).OrderBy(draft=>DraftSubject(draft.Owner,draft.Definition.Id),StringComparer.Ordinal)
                .Skip((int)cursor).Take(101).Select(convert).ToArray();
            return new(items.Take(100).ToArray(),cursor+Math.Min(100,items.Length),items.Length>100);
        }
    }

    public DefinitionVersion GetDefinition(UserAccount user,string id){var definition=this.Published(id);RequireSource(user,definition);return definition;}
    public BuildResult Build(UserAccount user,DraftKey key){using var use=this.SourceBuilds.Use();var draft=this.GetDraft(user,key.Id,key.Revision);Require(user,this.store.CurrentDatabase(draft.Definition),ManagementPermission.Validate);using var compiled=this.ReadDraftBuild(user,draft,key);return compiled.Result;}
    public AnalysisResult Analyze(UserAccount user,Definition definition){ValidateDefinition(definition);Require(user,this.store.CurrentDatabase(definition),ManagementPermission.Edit|ManagementPermission.Validate);return this.runtime.Analyze(definition);}
    public DefinitionVersion Version(UserAccount user,string id,long version){var value=this.store.Read<DefinitionVersion>("version",id+":"+version)??throw new ManagementException("NotFound","指定した版がありません。");RequireSource(user,value);return value;}
    internal void RequestStop(){foreach(var item in this.running.Values){item.Cancel();}}
    public ChangePreview Preview(UserAccount user,DraftKey key,CancellationToken cancellationToken=default){
        using var linked=cancellationToken.CanBeCanceled&&this.PreviewStopping.CanBeCanceled
            ?CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,this.PreviewStopping):null;
        var stopping=linked?.Token??(cancellationToken.CanBeCanceled?cancellationToken:this.PreviewStopping);
        stopping.ThrowIfCancellationRequested();
        if(key.Snapshot is{} snapshot){return this.PreviewSnapshot(user,key,snapshot,stopping);}
        var draft=this.GetDraft(user,key.Id,key.Revision);Require(user,this.store.CurrentDatabase(draft.Definition),ManagementPermission.Apply);
        var active=this.store.Read<DefinitionVersion>("active",key.Id);
        Definition candidate;
        try{candidate=key.BundleHash is null?this.DatabasePublicationCandidate(draft):draft.Definition;}
        catch(ManagementException error){return new("",key.Id,draft.Revision,active?.Version??0,[],[],false,[new(error.Code,error.Message)]);}
        return this.PreviewPublication(user,draft,active,candidate,null,key.BundleHash,cancellationToken:stopping);
    }
    private Definition DatabasePublicationCandidate(Draft draft){
        var definition=draft.Definition;
        if(this.SdkBuilder is null||definition.Kind!=DefinitionKind.Database||draft.DatabaseChange is {Delete:true}||this.LinkedSolution(definition.Id) is not null){return definition;}
        if(draft.DatabaseChange is null&&(!definition.Id.StartsWith("db-",StringComparison.Ordinal)||!Guid.TryParseExact(definition.Id.AsSpan(3),"N",out _))){return definition;}
        if(ExternalTransferService.IsImportedDefinition(definition)){
            return ExternalTransferService.PrepareImportedDefinition(definition);
        }
        if(!definition.EntryType.EndsWith("."+DatabaseDesigner.ContainerClassName,StringComparison.Ordinal)){return definition;}
        var name=draft.DatabaseChange?.NewName??this.store.CurrentDatabase(definition);
        return DatabaseDesigner.PrepareManagedDatabase(definition,name);
    }
    public TableChangePreview PreviewTable(UserAccount user,TableDraftKey key){
        if(key.Draft is null||string.IsNullOrWhiteSpace(key.Table)){throw new ManagementException("InvalidRequest","下書きと対象の表を指定してください。");}
        var draft=this.GetDraft(user,key.Draft.Id,key.Draft.Revision);
        if(draft.DatabaseChange is not null){throw new ManagementException("InvalidRequest","DBの変更はまとめて適用してください。");}
        Require(user,this.store.CurrentDatabase(draft.Definition),ManagementPermission.Apply);
        RequireTableSourcePreview(key.Draft.BundleHash);
        var active=this.store.Read<DefinitionVersion>("active",draft.Definition.Id);
        var plan=PrepareTable(draft,active,key.Table);
        return new(this.PreviewPublication(user,draft,active,plan.Candidate,key.Table),plan.Tables);
    }
    private static TablePublication PrepareTable(Draft draft,DefinitionVersion? active,string table){
        if(active is null||active.Version!=draft.BaseVersion){throw new ManagementException("Conflict","稼働版を確認し、下書きの基準版を更新してください。");}
        return DatabaseDesigner.PrepareTablePublication(active.Definition,draft.Definition,table);
    }
    private ChangePreview PreviewPublication(UserAccount user,Draft draft,DefinitionVersion? active,Definition candidate,string? table,string? bundleHash=null,Action<ConfirmedPublicationBuild?>? snapshot=null,ConfirmedPublicationBuild? snapshotBuild=null,CancellationToken cancellationToken=default){
        cancellationToken.ThrowIfCancellationRequested();
        using var use=this.SourceBuilds.Use();
        this.CheckDatabaseDraft(this.CurrentActor(user),draft.Definition,draft.DatabaseChange,active);
        SolutionPublication? solution;
        try{
            solution=this.PrepareSolutionPublication(draft,candidate,Guid.Empty);
            if(solution is not null&&table is not null){throw new ManagementException("Unsupported","定義プロジェクトの変更はDB全体に適用してください。");}
            if(solution is not null&&this.SdkBuilder is null){throw new ManagementException("Unsupported","定義プロジェクトの検証にはSDKが必要です。");}
        }catch(ManagementException error){
            return new("",candidate.Id,draft.Revision,active?.Version??0,[],[],false,[new(error.Code,error.Message)]);
        }
        if(draft.DatabaseChange is{Delete:true}){return this.PreviewDatabaseDeletion(draft,active!);}
        var buildForConfirmation=table is null&&bundleHash is null&&candidate.Kind==DefinitionKind.Database?this.SdkBuilder:null;
        // 登録クエリの SDK 成果物は確認時の DB に束縛される。ビルド中の世代交代も検出する。
        var confirmQuery=candidate.Kind==DefinitionKind.Query&&this.SdkBuilder is not null&&bundleHash is null&&snapshotBuild is null;
        var databaseBeforeBuild=confirmQuery?this.runtime.Dependencies(candidate):null;
        if((buildForConfirmation is not null||confirmQuery)&&snapshot is null){lock(this.store.Gate){this.ReleaseConfirmation(DraftSubject(user.Name,draft.Definition.Id));}}
        var confirmed=snapshotBuild??(table is null&&bundleHash is not null?this.FindConfirmedPublicationBuild(user,draft,candidate):null);
        // 利用者が再度検証した場合は、その時点の登録クエリで確認し直す。
        if(snapshotBuild is null&&confirmed is{FromImport:true}){confirmed=null;}
        var reuseConfirmation=confirmed is not null&&confirmed.Build.BundleHash==bundleHash;
        using var build=reuseConfirmation
            ?confirmed!.Open(this.SourceBuilds)
            :buildForConfirmation is null
            ?this.ReadDraftBuild(user,draft with{Definition=candidate},new(draft.Definition.Id,draft.Revision){BundleHash=bundleHash})
            :solution is not null
            ?buildForConfirmation.BuildSolution(candidate,solution.Link,draft.Revision,draft.BaseVersion,cancellationToken)
            :buildForConfirmation.Build(candidate,cancellationToken,draftRevision:draft.Revision,baseVersion:draft.BaseVersion,includeGenerated:true);
        cancellationToken.ThrowIfCancellationRequested();
        if(buildForConfirmation is not null&&build.ImportedBuild is{} inspected){
            bundleHash=inspected.Build.BundleHash;
        }
        string[] changes;DiagnosticInfo? migrationError=null;
        try{changes=this.runtime.DescribeChanges(active,candidate,build,draft.DatabaseChange?.NewName);}catch(ManagementException error){
            changes=[];var message=error.Message;
            if(error.Code=="BuildMismatch"&&active is not null){
                if(message.StartsWith("現在のホストの共有依存DLL",StringComparison.Ordinal)){
                    var dll=message[(message.LastIndexOf(':')+1)..].Trim();
                    message="公開版 v"+active.Version+" が使う "+dll+".dll が、現在のサーバーのものと異なります。保存済みの行を引き継ぐには、管理者が公開版を復旧してから下書きを適用してください。";
                }else{
                    message="保存済みの行を引き継ぐために公開版 v"+active.Version+" を開く必要があります。管理者に公開版の復旧を依頼してください。詳細: "+message;
                }
            }
            migrationError=new(error.Code,message);
        }
        var dependencies=this.runtime.Dependencies(candidate);var version=active?.Version??0;
        // IDE の DLL も依存クエリと一緒に確定する。適用では検証時の組を使い、版とハッシュを再照合する。
        var fromImport=buildForConfirmation is null&&!reuseConfirmation&&table is null&&bundleHash is not null&&this.SdkBuilder is not null&&
            candidate.Kind==DefinitionKind.Database&&build.ImportedBuild is not null;
        var queryBuilds=buildForConfirmation is not null||fromImport?new List<ConfirmedQueryBuild>():null;
        var diagnostics=build.Result.Diagnostics.ToList();
        if(!reuseConfirmation){diagnostics.AddRange(this.runtime.ValidateDependents(candidate,build,queryBuilds,cancellationToken));}
        cancellationToken.ThrowIfCancellationRequested();
        if(migrationError is not null){diagnostics.Add(migrationError);}
        if(version!=draft.BaseVersion){diagnostics.Add(new("Conflict","共有版が進んでいます。差分を確認し基準版を更新してください。"));}
        if(databaseBeforeBuild is not null&&!databaseBeforeBuild.SequenceEqual(dependencies)){
            diagnostics.Add(new("Conflict","ビルド中に参照先のDBが更新されました。変更をもう一度確認してください。"));
        }
        var confirmedQueries=reuseConfirmation&&candidate.Kind==DefinitionKind.Database?confirmed!.Queries:queryBuilds?.ToArray();
        if(confirmedQueries is not null&&build.ImportedBuild is not null&&
            !dependencies.Order(StringComparer.Ordinal).SequenceEqual(confirmedQueries.Select(query=>query.Id+"@"+query.Version).Order(StringComparer.Ordinal))){
            diagnostics.Add(new("Conflict","登録クエリの版が変わりました。変更をもう一度確認してください。"));
        }
        var actualBundle=build.ImportedBuild?.Build.BundleHash;
        ValidationResult? snapshotValidation=null;
        if(buildForConfirmation is not null&&diagnostics.All(item=>item.Severity!="Error")){
            Require(user,this.store.CurrentDatabase(draft.Definition),ManagementPermission.Validate);
            try{
                using var validationBuild=build.Retain();
                if(snapshot is not null){
                    this.runtime.ValidateSnapshot(candidate,validationBuild);
                    snapshotValidation=new(candidate.Id,candidate.Hash(),draft.Revision,user.Name,"",true,null,DateTimeOffset.UtcNow){BundleHash=actualBundle};
                }else{
                    var checkedDatabase=this.runtime.CreateValidation(draft with{Definition=candidate},user.Name,validationBuild);
                    try{this.RecordValidation(user,candidate,draft.Revision,checkedDatabase.Id,true,null,actualBundle);}
                    finally{this.runtime.DropValidation(checkedDatabase.Id,user);}
                }
            }catch(ManagementException error){diagnostics.Add(new(error.Code,error.Message));}
        }
        var validation=snapshotValidation??this.store.Read<ValidationResult>("lastValidation",DraftSubject(user.Name,draft.Definition.Id));if(validation is null||validation.DefinitionHash!=candidate.Hash()||validation.DraftRevision!=draft.Revision||validation.BundleHash!=actualBundle){validation=null;diagnostics.Add(new("ValidationNotRun","この適用候補の検証結果はまだありません。",Severity:"Warning"));}else if(!validation.Passed){diagnostics.Add(new("ValidationFailed","直近の検証は失敗しています: "+validation.Error,Severity:"Warning"));}
        var intent=draft.Definition.Hash()+"\n"+draft.Revision+"\n"+version+"\n"+string.Join("\n",dependencies);
        foreach(var change in changes.Where(change=>change.StartsWith("テーブルの保存先 ",StringComparison.Ordinal))){
            intent+="\nTableStorageV1\n"+change;
        }
        if(draft.DatabaseChange is{} databaseChange){
            intent+="\nDatabaseDraftV1\n"+System.Text.Json.JsonSerializer.Serialize(databaseChange,ManagementJson.Options);
            if(databaseChange.NewName is{} name){changes=[ $"DB名を変更: {databaseChange.ExpectedName} → {name}", ..changes ];}
        }
        if(table is not null){intent+="\nTablePublicationV1\n"+table+"\n"+candidate.Hash();}
        if(actualBundle is not null){intent+="\nSourceBuildV1\n"+actualBundle;}
        if(solution is not null){intent+="\nSolutionProjectV1\n"+SolutionInputHash(solution.Link);}
        if(confirmedQueries is not null){
            intent+="\n"+string.Join("\n",confirmedQueries.OrderBy(query=>query.Id,StringComparer.Ordinal).Select(query=>query.Build.BundleHash));
        }
        if((queryBuilds is not null||confirmQuery)&&build.ImportedBuild is{} captured&&diagnostics.All(item=>item.Severity!="Error")){
            var capturedBuild=confirmQuery
                ?new ConfirmedPublicationBuild(captured.Build with{DraftRevision=draft.Revision,BaseVersion=draft.BaseVersion},[]){Audit=build.AuditMetadata}
                :new ConfirmedPublicationBuild(captured.Build,confirmedQueries!,fromImport);
            if(snapshot is null){this.BindConfirmedPublicationBuild(user,draft,capturedBuild);}
            else{snapshot(capturedBuild);}
        }
        else if(snapshot is not null&&diagnostics.All(item=>item.Severity!="Error")){snapshot(null);}
        var token=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(intent)));
        return new(token,draft.Definition.Id,draft.Revision,version,changes,dependencies,diagnostics.All(item=>item.Severity!="Error"),diagnostics.ToArray(),validation,candidate.Migration?.HasDataLoss==true){BundleHash=bundleHash,SourceChanges=DescribeSourceChanges(active?.Definition.Source,candidate.Source),GeneratedSources=build.GeneratedSources};
    }
    private static SourceFileChange[] DescribeSourceChanges(SourceSnapshot? before,SourceSnapshot after){
        var previous=(before?.Files??[]).ToDictionary(file=>file.Path,file=>file.Text,StringComparer.Ordinal);
        var changes=new List<SourceFileChange>();
        foreach(var file in after.Files){
            previous.Remove(file.Path,out var oldText);
            if(oldText!=file.Text){changes.Add(new(file.Path,oldText,file.Text));}
        }
        changes.AddRange(previous.Select(file=>new SourceFileChange(file.Key,file.Value,null)));
        return changes.ToArray();
    }
    // 複数ファイルと条件定義を一緒に保存する下書きは全体が管理コメント内にあり、本文を持たない。
    private static string? PrimarySourceHash(Definition? definition)=>definition is null?null:
        ManagementStore.IsPlainDatabase(definition)?ManagementStore.DraftHash(definition.Source.Files[0].Text):
        definition.Source.Files is [var only]?ManagementStore.DraftHash(only.Text):null;
    public OperationInfo Apply(UserAccount user,ApplyRequest request)=>this.ApplyPublication(user,request,null);
    public OperationInfo ApplyTable(UserAccount user,ApplyTableRequest request){
        if(request.Apply is null||string.IsNullOrWhiteSpace(request.Table)){throw new ManagementException("InvalidRequest","適用要求と対象の表を指定してください。");}
        return this.ApplyPublication(user,request.Apply,request.Table);
    }
    private OperationInfo ApplyPublication(UserAccount user,ApplyRequest request,string? table,CancellationToken cancellationToken=default,Action? verifyInputs=null){
        using var use=this.SourceBuilds.Use();
        var payload=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(request,ManagementJson.Options);
        if(table is not null){payload=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new ApplyTableRequest(request,table),ManagementJson.Options);}
        var intent=Convert.ToHexString(SHA256.HashData(payload));
        if(this.ExistingApply(user,request.OperationId,intent) is{} existing){return existing;}
        using var progressScope=this.progress.Begin(request.OperationId,user.Name);
        var checking=OperationProgressBoard.Step("下書きと変更影響を確認");
        if(request.Snapshot is{} snapshot){this.SaveConfirmedSnapshot(user,request,snapshot);}
        var draft=this.GetDraft(user,request.Id,request.DraftRevision);Require(user,this.store.CurrentDatabase(draft.Definition),ManagementPermission.Apply);
        var baseline=this.store.Read<DefinitionVersion>("active",request.Id);
        if(request.SkipDatabaseBackup&&draft.DatabaseChange is not{Delete:true}){
            throw new ManagementException("InvalidRequest","バックアップなしで適用できるのはDB全体を削除するときだけです。");
        }
        TablePublication? plan=null;
        if(table is not null){
            if(draft.DatabaseChange is not null){throw new ManagementException("InvalidRequest","DBの変更はまとめて適用してください。");}
            RequireTableSourcePreview(request.BundleHash);plan=PrepareTable(draft,baseline,table);
        }
        var externalBuild=request.BundleHash is not null&&this.FindImportedSourceBuild(user,draft)?.Build.BundleHash==request.BundleHash;
        var candidate=plan?.Candidate??(externalBuild?draft.Definition:this.DatabasePublicationCandidate(draft));
        var bundleHash=request.BundleHash;
        var confirmed=table is null?this.FindConfirmedPublicationBuild(user,draft,candidate):null;
        if(confirmed is{FromImport:true}&&!externalBuild){confirmed=null;}
        if(table is null&&bundleHash is not null&&confirmed?.Build.BundleHash!=bundleHash&&(!externalBuild||this.SdkBuilder is not null)){
            throw new ManagementException("Conflict","確認用の成果物がありません。変更をもう一度確認してください。");
        }
        if(table is null&&bundleHash is null&&this.SdkBuilder is not null&&(candidate.Kind is DefinitionKind.Database or DefinitionKind.Query)&&draft.DatabaseChange is not{Delete:true}){
            if(confirmed is null){throw new ManagementException("Conflict","変更影響を再確認してください。");}
            bundleHash=confirmed.Build.BundleHash;
        }
        var preview=this.PreviewPublication(user,draft,baseline,candidate,table,bundleHash,snapshotBuild:confirmed);
        if(!preview.CanApply||preview.Token!=request.PreviewToken){throw new ManagementException("Conflict","変更影響を再確認してください。");}
        checking.Dispose();
        if(preview.RequiresBackup&&!request.ConfirmDataLoss){throw new ManagementException("BackupRequired","データ削除の明示確認が必要です。");}
        string? backup=null;if(preview.RequiresBackup&&!request.SkipDatabaseBackup){backup=Path.Combine(this.store.Root,"backups",request.OperationId.ToString("N"));}
        var operation=new OperationInfo(request.OperationId,user.Name,this.store.CurrentDatabase(draft.Definition),request.Id,OperationState.Running,null,null,DateTimeOffset.UtcNow,intent,backup);
        using var cancellation=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);if(!this.running.TryAdd(operation.Id,cancellation)){throw new ManagementException("Conflict","同じ操作が実行中です。");}
        CompiledSource? selected=null;
        var registered=false;
        try{
            lock(this.store.Gate){
                if(this.ExistingApply(user,request.OperationId,intent) is{} completed){return completed;}
                this.store.Write(()=>this.store.Put("operation",operation.Id.ToString("N"),operation));
                registered=true;
            }
            if(draft.DatabaseChange is{Delete:true}){
                operation=this.DeleteDatabase(user,draft,baseline!,preview,operation,cancellation.Token);
                return operation;
            }
            if(bundleHash is not null){
                selected=confirmed?.Build.BundleHash==bundleHash
                    ?confirmed!.Open(this.SourceBuilds)
                    :this.ReadDraftBuild(user,draft,new(request.Id,request.DraftRevision){BundleHash=bundleHash});
            }
            this.runtime.Publish(candidate,cancellation.Token,publication=>{
                this.PublicationCheckpoint?.Invoke("Prepared",operation.Id);cancellation.Token.ThrowIfCancellationRequested();
                if(verifyInputs is not null){verifyInputs();}
                else if(externalBuild){this.VerifyReleaseBuild(user,draft,bundleHash!,cancellation.Token);}
                lock(this.store.Gate){var latest=this.GetDraft(user,request.Id,request.DraftRevision);var active=this.store.Read<DefinitionVersion>("active",request.Id);
                    var actor=this.CurrentActor(user);Require(actor,this.store.CurrentDatabase(draft.Definition),ManagementPermission.Apply);
                    this.CheckDatabaseDraft(actor,latest.Definition,latest.DatabaseChange,active);
                    if(latest.Definition.Hash()!=draft.Definition.Hash()||latest.DatabaseChange!=draft.DatabaseChange||(active?.Version??0)!=preview.CurrentVersion){throw new ManagementException("Conflict","適用準備中に定義が更新されました。");}
                    if(bundleHash is not null){
                        var currentBundle=confirmed?.Build.BundleHash==bundleHash
                            ?this.FindConfirmedPublicationBuild(user,latest,candidate)?.Build.BundleHash
                            :this.GetImportedSourceBuild(user,new(request.Id,request.DraftRevision)).Build.BundleHash;
                        if(currentBundle!=bundleHash){throw new ManagementException("Conflict","適用準備中に選択済み成果物が変更されています。");}
                    }
                    if(draft.Definition.Kind==DefinitionKind.Database&&this.store.List<DefinitionVersion>("active",predicate:item=>item.Definition.Kind==DefinitionKind.Database&&string.Equals(item.Database,publication.Primary.Database,StringComparison.OrdinalIgnoreCase)&&item.Definition.Id!=draft.Definition.Id&&this.store.IsPresentDatabase(item)).Items.Length>0){throw new ManagementException("Conflict","同じDBに別の定義が公開されました。");}
                    if(!this.runtime.Dependencies(candidate).Order(StringComparer.Ordinal).SequenceEqual(preview.Dependencies.Order(StringComparer.Ordinal))){throw new ManagementException("Conflict","依存する定義の版が変更されています。");}
                    foreach(var dependent in publication.Dependents){if(this.store.Read<DefinitionVersion>("active",dependent.Definition.Id)?.Version!=dependent.ExpectedVersion){throw new ManagementException("Conflict","依存する問い合わせが更新されました。");}}
                    var name=draft.DatabaseChange?.NewName??publication.Primary.Database;
                    var solution=this.PrepareSolutionPublication(latest,candidate,operation.Id);
                    var version=new DefinitionVersion(candidate,checked(preview.CurrentVersion+1),user.Name,DateTimeOffset.UtcNow,publication.Primary.ArtifactHash,publication.Primary.StoragePath){Database=name,AppliedDraftRevision=draft.Revision};
                    var finished=operation with{State=OperationState.Succeeded,PublishedVersion=version.Version,Database=name};
                    this.store.WritePublication(publication.Primary,()=>{
                        if(active is not null&&draft.DatabaseChange?.NewName is{} newName&&newName!=active.Database){
                            this.WriteDatabaseName(active,newName,cancellation.Token);
                            this.RenameCheckpoint?.Invoke();
                            this.store.AddHistory(user.Name,newName,"DatabaseRenamed",request.Id,version.Version);
                        }
                        if(publication.Primary.AuditOrigin is{} origin){this.store.Put("auditOrigin",origin.WalId.ToString("N"),origin);}
                        foreach(var dependent in publication.Dependents){var rebuilt=new DefinitionVersion(dependent.Definition,checked(dependent.ExpectedVersion+1),user.Name,DateTimeOffset.UtcNow,dependent.ArtifactHash,dependent.StoragePath){Database=name};this.store.Put("version",rebuilt.Definition.Id+":"+rebuilt.Version,rebuilt);this.store.Put("active",rebuilt.Definition.Id,rebuilt);this.store.AddHistory(user.Name,rebuilt.Database,"Rebuilt",rebuilt.Definition.Id,rebuilt.Version);}
                        this.store.Put("version",request.Id+":"+version.Version,version);this.store.Put("active",request.Id,version);this.store.Put("operation",finished.Id.ToString("N"),finished);this.store.AddHistory(user.Name,name,"Applied",request.Id,version.Version);
                        if(solution is not null){this.store.Put(SolutionPublicationKind,request.Id,solution);}
                    },()=>this.PublicationCheckpoint?.Invoke("PromotionPending",operation.Id));
                    var remaining=draft with{
                        Definition=plan?.RemainingDraft??(candidate with{Migration=null}),
                        BaseVersion=version.Version,SavedAt=version.CreatedAt,DatabaseChange=null,QueryRenames=null,
                        Revision=plan is null?draft.Revision:checked(draft.Revision+1)
                    };
                    this.store.FinishPublishedDraft(remaining,local:IsManagedSourceOwner(actor),
                        confirmedSourceHash:PrimarySourceHash(draft.Definition));
                    if(active is not null&&draft.DatabaseChange?.NewName is not null){this.store.RenameUnpublishedQueryDrafts(active.Database,name);}
                    operation=finished;
                    this.PublicationCheckpoint?.Invoke("Committed",operation.Id);
                    if(solution is not null){operation=this.FinishSolutionPublication(solution);}
                }
            },backup,selected:selected,confirmedQueries:confirmed?.Build.BundleHash==bundleHash?confirmed?.Queries:null,placementDatabase:draft.DatabaseChange?.NewName,publishedEvent:true);
        }catch(Exception error) when(registered){
            var durable=this.store.Read<OperationInfo>("operation",operation.Id.ToString("N"));
            if(durable?.State==OperationState.Succeeded){operation=durable;}
            else{var state=OperationState.Failed;if(error is OperationCanceledException){state=OperationState.Cancelled;}operation=operation with{State=state,Error=error.GetBaseException().Message};this.store.Write(()=>this.store.Put("operation",operation.Id.ToString("N"),operation));}
        }
        finally{
            selected?.Dispose();this.running.TryRemove(operation.Id,out _);
            if(operation.State==OperationState.Succeeded){
                this.ReleaseSourceBuilds(request.Id,preview.CurrentVersion);
            }else if(operation.State==OperationState.Cancelled){
                lock(this.store.Gate){
                    var subject=DraftSubject(user.Name,request.Id);
                    if(this.store.ConfirmedSourceBuilds.TryGetValue(subject,out var current)&&ReferenceEquals(current,confirmed)){
                        this.ReleaseConfirmation(subject);
                    }
                }
            }
        }
        if(table is null&&operation.State==OperationState.Succeeded){this.AlignDevelopmentPublication(user,draft,operation);}
        return operation;
    }
    private OperationInfo? ExistingApply(UserAccount user,Guid id,string intent){
        var operation=this.store.Read<OperationInfo>("operation",id.ToString("N"));
        if(operation is null){return null;}
        if(!OwnDatabaseDeletionReceipt(user,operation)){Require(user,operation.Database,ManagementPermission.Apply);}
        if(operation.Owner!=user.Name||operation.IntentHash!=intent){throw new ManagementException("Conflict","操作IDは別の要求に使用されています。");}
        return operation;
    }
    private bool OwnDatabaseDeletionReceipt(UserAccount user,OperationInfo operation)=>
        operation.Owner==user.Name&&
        this.store.Read<DeletedDatabase>("deletedDatabase",operation.Id.ToString("N")) is not null&&
        this.CurrentActor(user).Name==operation.Owner;

    public OperationInfo GetOperation(UserAccount user,Guid id){
        var operation=this.store.Read<OperationInfo>("operation",id.ToString("N"))??throw new ManagementException("NotFound","操作がありません。");
        if(!this.OwnDatabaseDeletionReceipt(user,operation)){Require(user,operation.Database,ManagementPermission.View);}
        if(operation.Owner!=user.Name&&!Can(user,operation.Database,ManagementPermission.Manage)){throw new ManagementException("Permission","他の利用者の操作です。");}
        if(operation.State==OperationState.Succeeded&&!this.running.ContainsKey(id)){
            lock(this.store.Gate){
                if(this.store.Read<SolutionPublication>(SolutionPublicationKind,operation.DefinitionId) is{} pending&&pending.OperationId==id){
                    return this.FinishSolutionPublication(pending);
                }
            }
        }
        if(operation.State==OperationState.Running&&!this.running.ContainsKey(id)){operation=operation with{State=OperationState.OutcomeUnknown,Error="再起動前の操作です。公開済みの版と履歴を確認してください。"};this.store.Write(()=>this.store.Put("operation",id.ToString("N"),operation));}return operation;
    }
    /// <summary>実行中の適用の進み具合。管理DBを読まない(store.Gate の順番待ちをしない)ので、適用の最中でも答えられる。</summary>
    public OperationProgress? ReadOperationProgress(UserAccount user,Guid id)=>this.progress.Read(id,user.Name);
    public void Cancel(UserAccount user,Guid id){var operation=this.GetOperation(user,id);Require(user,operation.Database,ManagementPermission.Apply);if(this.running.TryGetValue(id,out var source)){source.Cancel();}}
    public ValidationDatabase CreateValidation(UserAccount user,string databaseDefinitionId){var definition=this.Published(databaseDefinitionId);Require(user,definition.Database,ManagementPermission.View);Require(user,definition.Database,ManagementPermission.Validate);return this.runtime.CreateValidation(definition,user.Name);}
    public ValidationDatabase CreateValidationDraft(UserAccount user,DraftKey key){using var use=this.SourceBuilds.Use();var draft=this.GetDraft(user,key.Id,key.Revision);Require(user,this.store.CurrentDatabase(draft.Definition),ManagementPermission.Validate);using var compiled=this.ReadDraftBuild(user,draft,key);var validation=this.runtime.CreateValidation(draft,user.Name,compiled);this.RecordValidation(user,draft.Definition,key.Revision,validation.Id,true,null,validation.BundleHash);return validation;}
    public BuildResult Plans(UserAccount user,string id){
        var result=this.runtime.PublishedPlans(this.GetDefinition(user,id));
        return result with{Plans=result.Plans.Select(plan=>plan with{GeneratedCode=null,ProfiledGeneratedCode=null,StageCodeJson=null}).ToArray()};
    }
    public AnalysisResult AnalyzePublished(UserAccount user,string id)=>this.runtime.Analyze(this.GetDefinition(user,id).Definition);
    public void Seed(UserAccount user,SeedRequest request){this.runtime.Seed(request,user);}
    public void SeedBatch(UserAccount user,SeedBatchRequest request){this.runtime.SeedBatch(request,user);}
    public Page<ValidationDatabase> Validations(UserAccount user,long cursor=0)=>this.store.List<ValidationDatabase>("validation",cursor,predicate:item=>!item.Deleted&&ManagementStore.Normalize(item.Owner)==ManagementStore.Normalize(user.Name)&&Can(user,item.Database,ManagementPermission.Validate));
    public void DropValidation(UserAccount user,string id)=>this.runtime.DropValidation(id,user);
    public IEnumerable<ExecutionRow> Execute(UserAccount user,ExecuteRequest request,CancellationToken cancellationToken){
        return this.Execute(user,request,cancellationToken,null);
    }
    internal IEnumerable<ExecutionRow> Execute(UserAccount user,ExecuteRequest request,CancellationToken cancellationToken,Action? beforeCompletion){
        Definition definition;if(request.DraftRevision.HasValue){var draft=this.GetDraft(user,request.Id,request.DraftRevision);Require(user,this.store.CurrentDatabase(draft.Definition),ManagementPermission.Validate);if(request.ValidationDatabaseId is null){throw new ManagementException("Validation","下書きは検証DBで実行してください。");}definition=draft.Definition;}
        else{var published=this.store.Read<DefinitionVersion>("active",request.Id)??throw new ManagementException("NotFound","公開された問い合わせがありません。");Require(user,published.Database,ManagementPermission.Execute);definition=published.Definition;}
        return this.ExecuteCore(definition,request,user,cancellationToken,beforeCompletion);
    }
    private IEnumerable<ExecutionRow> ExecuteCore(Definition definition,ExecuteRequest request,UserAccount user,CancellationToken cancellationToken,Action? beforeCompletion){
        using var iterator=this.runtime.Execute(definition,request,user,cancellationToken,beforeCompletion).GetEnumerator();
        while(true){bool more;try{more=iterator.MoveNext();}catch(Exception error){if(request.ValidationDatabaseId is not null&&request.DraftRevision.HasValue){this.RecordValidation(user,definition,request.DraftRevision.Value,request.ValidationDatabaseId,false,error.Message);}throw;}if(!more){break;}yield return iterator.Current;}
        if(request.ValidationDatabaseId is not null&&request.DraftRevision.HasValue){this.RecordValidation(user,definition,request.DraftRevision.Value,request.ValidationDatabaseId,true,null);}
    }
    private void RecordValidation(UserAccount user,Definition definition,long revision,string validation,bool passed,string? error,string? bundleHash=null){var result=new ValidationResult(definition.Id,definition.Hash(),revision,user.Name,validation,passed,error,DateTimeOffset.UtcNow){BundleHash=bundleHash};this.store.Write(()=>{this.store.Put("lastValidation",DraftSubject(user.Name,definition.Id),result);var action="ValidationFailed";if(passed){action="ValidationPassed";}var database=this.store.Read<ValidationDatabase>("validation",validation)?.Database??this.store.CurrentDatabase(definition);this.store.AddHistory(user.Name,database,action,definition.Id,revision);});}
    public Page<HistoryEntry> History(UserAccount user,long cursor=0)=>this.store.History(cursor,100,entry=>{
        if(entry.DatabaseDefinitionId is null){return Can(user,entry.Database,ManagementPermission.View);}
        var database=this.store.Read<DefinitionVersion>("active",entry.DatabaseDefinitionId);
        if(database is null){return Can(user,"*",ManagementPermission.View);}
        return Can(user,database.Database,ManagementPermission.View);
    });
    public void Dispose(){if(this.disposed){return;}this.disposed=true;this.serverHealth.Dispose();foreach(var item in this.running.Values){item.Cancel();}try{try{this.StopBackupRecovery();}finally{try{this.StopStoreMoveWorkers();}finally{this.runtime.Dispose();}}}finally{try{this.DisposeCommonAuthorization();}finally{try{if(this.readAuditBuffer is not null){this.readAuditBuffer.DisposeAsync().AsTask().GetAwaiter().GetResult();}}finally{this.DisposeExecutionHistoryAsync().AsTask().GetAwaiter().GetResult();}}}}
    private static string DraftSubject(string owner,string id)=>ManagementStore.Normalize(owner)+":"+id;
    private static string TokenHash(string token)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    private static void ValidateDefinition(Definition definition){if(string.IsNullOrWhiteSpace(definition.Id)||definition.Id.Length>128||string.IsNullOrWhiteSpace(definition.Database)||definition.Database.Length>128||definition.Id.Any(char.IsControl)||definition.Database.Any(char.IsControl)){throw new ManagementException("Validation","定義ID・DB名が不正です。");}SourceEditor.Validate(definition.Source);}
}
