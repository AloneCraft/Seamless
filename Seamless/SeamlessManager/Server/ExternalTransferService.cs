using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Data.SqlClient;
using Seamless.Database;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Seamless.Security;

namespace Seamless.Management.Server;

/// <summary>
/// 外部DB(今は SQL Server だけ。決定1)からの取り込み。接続・下見・取り込み(裏で動かし、進み具合を見に行く)。
/// 取り込みは、生成した C# を DB 定義にして公開し、その新しい世代へ SQL Server の行を入れる(<see cref="ManagementService.ApplyExternalImport"/>)。
/// 生成した C# は公開定義に保持する。保存先を指定した既存クライアントにはプロジェクトも作る。
/// 設計：Document/refactoring-designs/20261117-外部DBとファイルの取り込みと書き出し.md の「Manager の取り込み」。
/// </summary>
internal sealed partial class ExternalTransferService(ManagementService? service,SourceProjectService? sourceProjects,IExternalCredentialStore credentials,Action<ExternalTransferStatus>? onProgress=null){
    private readonly OperationProgressBoard previews=new();
    internal const string SqlServerProvider="SqlServer";
    internal async Task<(ExternalImportPreview Preview,string Source)> PrepareIdeSchemaAsync(ExternalImportPreviewRequest request,CancellationToken token){
        var prepared=await this.PrepareAsync(request,token).ConfigureAwait(false);
        var generated=prepared.Generated;
        return(prepared.Preview(false),"global using ApplicationDatabase=global::"+generated.TypeFullName+";\n"+generated.Files.Single().Content);
    }
    private readonly ConcurrentDictionary<Guid,ExternalTransferStatus> operations=new();
    private readonly ConcurrentDictionary<Guid,ImportCancellation> cancellations=new();
    private readonly ConcurrentDictionary<Guid,GatewayImport> gatewayImports=new();
    private sealed record ReopeningKey(string Actor,string Server,string Database,bool SchemaOnly,bool Capture);
    private sealed record ReopeningSample(ReopeningKey Key,long Milliseconds);
    private ReopeningSample? lastReopening;

    private long? ReopeningEstimate(ReopeningKey key){
        var sample=Volatile.Read(ref this.lastReopening);
        return sample?.Key==key?sample.Milliseconds:null;
    }

    private void RecordReopening(ReopeningKey key,ExternalTransferStatus status){
        var steps=status.Timeline?.Steps;
        if(steps is null||steps.Any(step=>step.Name is "Paused" or "ForeignKeyViolations")){return;}
        var step=steps.LastOrDefault(step=>step.Name=="Reopening"&&step.FinishedAt is not null);
        if(step?.StartedAt is not{} start||step.FinishedAt is not{} finish||finish<=start){return;}
        Volatile.Write(ref this.lastReopening,new(key,(long)Math.Ceiling((finish-start).TotalMilliseconds)));
    }


    private sealed class ImportCancellation(string? owner=null):IDisposable{
        internal readonly long TimelineStart=System.Diagnostics.Stopwatch.GetTimestamp();
        private readonly Lock gate=new();
        private readonly CancellationTokenSource source=new();
        private bool disposed;
        private bool acceptingPause;
        private bool paused;
        private bool decidingViolations;
        private long lastObservation;
        private TaskCompletionSource<ImportDecision>? pending;
        internal void BeginCapture(){lock(this.gate){this.acceptingPause=true;}}
        internal bool Paused{get{lock(this.gate){return this.paused;}}}
        internal bool EndCapture(){lock(this.gate){this.acceptingPause=false;return this.paused;}}
        internal void Observe()=>Interlocked.Exchange(ref this.lastObservation,Environment.TickCount64);
        internal async Task<ImportDecision> WaitForDecision(bool violations,CancellationToken token){
            Task<ImportDecision> choice;
            lock(this.gate){
                this.Observe();
                this.decidingViolations=violations;
                this.pending=new(TaskCreationOptions.RunContinuationsAsynchronously);
                choice=this.pending.Task;
            }
            const long abandonedAfter=15*60*1000;
            while(true){
                var remaining=abandonedAfter-(Environment.TickCount64-Interlocked.Read(ref this.lastObservation));
                if(remaining<=0){throw new OperationCanceledException("中断した取り込みの画面との接続が失われたため、取り込みを破棄しました。",token);}
                try{return await choice.WaitAsync(TimeSpan.FromMilliseconds(remaining),token).ConfigureAwait(false);}
                catch(TimeoutException){token.ThrowIfCancellationRequested();}
            }
        }
        internal void Decide(ImportDecision decision){
            lock(this.gate){
                if(decision==ImportDecision.Pause&&this.acceptingPause){this.paused=true;return;}
                if(this.pending is{} choice&&(decision==ImportDecision.SchemaOnly||decision==(this.decidingViolations?ImportDecision.DisableViolations:ImportDecision.KeepRows))&&choice.TrySetResult(decision)){
                    this.pending=null;
                    return;
                }
                throw new ManagementException("Conflict","取り込みの段階が変わりました。現在の進み具合を確認してください。");
            }
        }
        internal string? Owner=>owner;
        internal CancellationToken Token=>this.source.Token;
        internal void Request(){
            lock(this.gate){
                if(!this.disposed){this.source.Cancel();}
            }
        }
        public void Dispose(){
            lock(this.gate){
                this.disposed=true;
                this.source.Dispose();
            }
        }
    }

    private sealed class GatewayImport(SecuritySubjectId subject,ExternalTransferStatus status){
        internal readonly SecuritySubjectId Subject=subject;
        internal readonly TaskCompletionSource Completed=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ImportCancellation Cancellation=new();
        internal ExternalTransferStatus Status=status;
    }

    public async Task<ExternalConnectionInfo> ConnectAsync(ExternalConnectionRequest request,CancellationToken cancellationToken){
        var (connection,builder)=this.Resolve(request);
        await using var sql=new SqlConnection(new SqlConnectionStringBuilder(connection){InitialCatalog="master"}.ConnectionString);
        await sql.OpenAsync(cancellationToken).ConfigureAwait(false);
        var databases=new List<string>();
        await using(var command=new SqlCommand("SELECT name FROM sys.databases WHERE database_id>4 AND state=0 AND HAS_DBACCESS(name)=1 ORDER BY name;",sql))
        await using(var reader=await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false)){
            while(await reader.ReadAsync(cancellationToken).ConfigureAwait(false)){databases.Add(reader.GetString(0));}
        }
        // 接続できてから保存する(打ち間違えたパスワードを残さない)。
        if(request.SavePassword&&!builder.IntegratedSecurity&&request.Password is{} password){credentials.Write(Target(builder),builder.UserID,password);}
        var saved=!builder.IntegratedSecurity&&credentials.Read(Target(builder)) is not null;
        return new(SqlServerProvider,builder.DataSource,builder.IntegratedSecurity?null:builder.UserID,builder.IntegratedSecurity,databases.ToArray(),saved);
    }

    public Task<ExternalImportPreview> PreviewAsync(UserAccount user,ExternalImportPreviewRequest request,CancellationToken cancellationToken)=>
        this.PreviewWithProgressAsync(request,user.Name,()=>service!.FindDatabaseDefinition(user,request.TargetDatabase) is not null,cancellationToken);

    internal ExternalTransferStatus? PreviewStatus(Guid id,string owner){
        var progress=this.previews.Read(id,owner);
        return progress is null?null:new(id,"Running",progress.Current?.Name??"Reading",null,0,0,null,null){Timeline=progress};
    }

    private async Task<ExternalImportPreview> PreviewWithProgressAsync(ExternalImportPreviewRequest request,string owner,Func<bool> targetExists,
        CancellationToken cancellationToken,bool gateway=false){
        var id=request.ProgressId.GetValueOrDefault();
        using var scope=id==Guid.Empty?null:this.previews.Begin(id,owner,
            ["表定義を確認","ビュー定義を確認","制約とルーチンを確認","型と権限を確認","取り込み用の C# を生成",
                "生成した C# を確認","行数の目安を取得","取り込み内容をまとめる"]);
        IDisposable? stage=null;
        void Report(string name){
            stage?.Dispose();
            stage=OperationProgressBoard.Step(name);
        }
        try{
            var prepared=await this.PrepareAsync(request,cancellationToken,gateway,previewPhase:scope is null?null:Report).ConfigureAwait(false);
            var result=prepared.Preview(targetExists());
            stage?.Dispose();
            stage=null;
            return scope is null?result:result with{Timeline=this.previews.Read(id,owner)};
        }finally{stage?.Dispose();}
    }

    public ExternalTransferStatus Start(UserAccount user,ExternalImportRequest request){
        ArgumentNullException.ThrowIfNull(request);
        if(request.DraftOnly&&(!request.SchemaOnly||request.ReplaceExisting||request.AllowPartialImport||!string.IsNullOrWhiteSpace(request.ProjectDirectory))){
            throw new ManagementException("InvalidRequest","下書きには新規 DB の定義のみ取り込めます。");
        }
        if(request.OperationId==Guid.Empty){throw new ManagementException("InvalidRequest","操作IDを指定してください。");}
        string? directory=null;
        if(!string.IsNullOrWhiteSpace(request.ProjectDirectory)){
            if(sourceProjects is null){throw new ManagementException("Unsupported","この接続では DB のソースのプロジェクトを書けません。");}
            directory=Path.GetFullPath(request.ProjectDirectory);
            if(Directory.Exists(directory)&&Directory.EnumerateFileSystemEntries(directory).Any()){throw new ManagementException("Conflict","空のプロジェクト保存先を指定してください。");}
        }
        // 接続とパスワードを、裏で動かす前に確かめる(パスワードは要求の中だけに持ち、記録に残さない)。
        var (_,builder)=this.Resolve(request.Preview.Connection);
        var reopening=new ReopeningKey(user.Name,builder.DataSource,request.Preview.SourceDatabase,request.SchemaOnly,request.AllowPartialImport);
        var status=StartStatus(request) with{MeasuredReopeningMilliseconds=this.ReopeningEstimate(reopening)};
        if(!this.operations.TryAdd(request.OperationId,status)){throw new ManagementException("Conflict","操作IDは別の要求に使用されています。");}
        var cancellation=new ImportCancellation(user.Name);
        if(request.AllowPartialImport&&!request.SchemaOnly){cancellation.BeginCapture();}
        this.cancellations[request.OperationId]=cancellation;
        _=Task.Run(()=>this.RunImportAsync(user,request,directory,cancellation,reopening));
        return status;
    }

    public ExternalTransferStatus Status(Guid operationId){
        if(this.cancellations.TryGetValue(operationId,out var control)){control.Observe();}
        return this.operations.TryGetValue(operationId,out var status)?ObservedStatus(status,control):throw new ManagementException("NotFound","取り込みの操作がありません(Manager を起動し直すと進み具合は消えます。DB の履歴を確かめてください)。");
    }

    internal ExternalTransferStatus Cancel(UserAccount user,Guid id){
        if(this.cancellations.TryGetValue(id,out var cancellation)){
            if(cancellation.Owner!=user.Name){throw new ManagementException("NotFound","取り込みの操作がありません。");}
            cancellation.Request();
        }
        return this.Status(id);
    }
    internal bool Decide(UserAccount user,ExternalImportDecision decision){
        if(!this.cancellations.TryGetValue(decision.OperationId,out var control)||control.Owner!=user.Name){throw new ManagementException("NotFound","取り込みの操作がありません。");}
        control.Decide(decision.Decision);
        return true;
    }
    internal bool DecideGateway(SecuritySubjectId subject,ExternalImportDecision decision){
        this.GatewayStatus(decision.OperationId,subject);
        this.gatewayImports[decision.OperationId].Cancellation.Decide(decision.Decision);
        return true;
    }

    private static async Task<(Prepared Prepared,bool SchemaOnly)> CaptureAsync(Prepared prepared,SqlServerImportSource source,ImportCancellation control,Action<Func<ExternalTransferStatus,ExternalTransferStatus>> update,bool gateway,CancellationToken token){
        control.BeginCapture();
        update(current=>BeginCountedPhase(current,"Capturing",prepared.Generated.Tables.Count,"tables"));
        var scanned=0;
        source.StageForImport(prepared.Catalog,()=>control.Paused,(name,count)=>update(current=>current with{Table=name,Rows=count,ProcessedRows=source.CapturedRows}),token,table=>{
            scanned++;
            update(current=>CompleteWork(current) with{Table=table});
        });
        if(!control.EndCapture()){return (prepared,false);}
        return await ChoosePrefixAsync(prepared,source,control,update,gateway,token,skippedCaptureTables:prepared.Tables.Length-scanned).ConfigureAwait(false);
    }
    private static async Task<(Prepared Prepared,bool SchemaOnly)> ChoosePrefixAsync(Prepared prepared,SqlServerImportSource source,ImportCancellation control,Action<Func<ExternalTransferStatus,ExternalTransferStatus>> update,bool gateway,CancellationToken token,int? attemptStart=null,int skippedCaptureTables=0){
        async Task<ImportDecision> Choose(ImportForeignKeyViolation[] violations,int? restoredWork=null,int skippedTables=0){
            var decision=control.WaitForDecision(violations.Length>0,token);
            update(current=>current with{
                Phase=violations.Length==0?"Paused":"ForeignKeyViolations",Table=null,Rows=0,TotalRows=source.CapturedRows,Violations=violations,
                WorkCompleted=restoredWork??current.WorkCompleted,WorkTotal=current.WorkTotal-skippedTables
            });
            return await decision.ConfigureAwait(false);
        }
        if(await Choose([],attemptStart,skippedCaptureTables).ConfigureAwait(false)==ImportDecision.SchemaOnly){return (prepared,true);}
        var keys=prepared.Catalog.Schemas.Sum(schema=>schema.Tables.Sum(table=>table.ForeignKeys.Count(key=>!key.IsDisabled)));
        update(current=>BeginCountedPhase(current,"Validating",keys,"constraints") with{WorkTotal=current.WorkTotal+keys});
        var failures=new List<ImportForeignKeyViolation>();
        foreach(var schema in prepared.Catalog.Schemas){
            foreach(var table in schema.Tables){
                foreach(var key in table.ForeignKeys.Where(key=>!key.IsDisabled)){
                    var count=source.MissingReferences(schema.Name,table.Name,key,token);
                    if(count>0){failures.Add(new(schema.Name,table.Name,key.Name,count));}
                    update(current=>CompleteWork(current) with{Table=schema.Name+"."+table.Name});
                }
            }
        }
        if(failures.Count==0){return (prepared,false);}
        if(await Choose(failures.ToArray()).ConfigureAwait(false)==ImportDecision.SchemaOnly){return (prepared,true);}
        var catalog=DisableViolations(prepared.Catalog,failures);
        var generated=GenerateImportedSource(catalog,gateway);
        return (prepared with{Catalog=catalog,Generated=generated},false);
    }
    internal static DatabaseCatalog DisableViolations(DatabaseCatalog catalog,IEnumerable<ImportForeignKeyViolation> failures){
        var disabled=failures.Select(item=>(item.Schema,item.Table,item.Name)).ToHashSet();
        return catalog with{Schemas=catalog.Schemas.Select(schema=>schema with{
            Tables=schema.Tables.Select(table=>table with{
                ForeignKeys=table.ForeignKeys.Select(key=>disabled.Contains((schema.Name,table.Name,key.Name))?key with{IsDisabled=true,IsNotTrusted=true}:key).ToArray()
            }).ToArray()
        }).ToArray()};
    }
    private static SqlServerImportSource OpenCapture(Prepared prepared,CancellationToken token){
        var settings=new SqlConnectionStringBuilder(prepared.ConnectionString){Pooling=false};
        return new(settings.ConnectionString,prepared.Generated.Tables,consistentRead:true,cancellationToken:token);
    }
    private sealed class ImportRows(SqlServerImportSource source,bool ownsSource,Action<string,long,bool> progress):IDatabaseImportSource,IDisposable{
        internal SqlServerImportSource Source=>source;
        public IEnumerable<TRow> ReadTable<TRow>(Seamless.Database.System.Keys.DatabaseObject key){
            long count=0;
            foreach(var row in source.ReadTable<TRow>(key)){
                yield return row;
                if(++count%4096==0){progress(key.Name,count,false);}
            }
            progress(key.Name,count,true);
        }
        public void Dispose(){if(ownsSource){source.Dispose();}}
    }

    private async Task RunImportAsync(UserAccount user,ExternalImportRequest request,string? directory,ImportCancellation cancellation,ReopeningKey reopening){
        var id=request.OperationId;
        var token=cancellation.Token;
        var timelineStart=cancellation.TimelineStart;
        void Set(Func<ExternalTransferStatus,ExternalTransferStatus> change){
            var status=this.operations.AddOrUpdate(id,_=>throw new InvalidOperationException(),(_,current)=>Track(current,change(current),timelineStart));
            onProgress?.Invoke(status);
        }
        var previousObserver=DraftSdkBuilder.ProgressObserver.Value;
        DraftSdkBuilder.ProgressObserver.Value=observation=>Set(current=>WithBuildObservation(current,observation));
        try{
            var prepared=await this.PrepareAsync(request.Preview,token,phase:phase=>Set(current=>current with{Phase=phase})).ConfigureAwait(false);
            if(prepared.Generated.SchemaFingerprint!=request.PreviewToken){throw new ManagementException("Conflict","下見の後に元の DB の形が変わりました。下見をやり直してください。");}
            Definition SourceDefinition(DefinitionVersion? active)=>new(active?.Definition.Id??"db-"+id.ToString("N"),active?.Definition.Database??request.Preview.TargetDatabase,DefinitionKind.Database,
                prepared.Generated.TypeFullName,"",
                new SourceSnapshot("import-"+prepared.Generated.SchemaFingerprint[..16].ToLowerInvariant(),prepared.Generated.Files.Select(static file=>new SourceFile(file.RelativePath,file.Content)).ToArray(),[])){
                    IsSqlImport=true
                };
            if(request.DraftOnly){
                token.ThrowIfCancellationRequested();
                var draft=service!.SaveExternalImportDraft(user,SourceDefinition(null));
                var draftReport=new ExternalImportReport(draft.Definition.Database,draft.Definition.Id,0,prepared.Tables,prepared.Views,prepared.Issues,null,null){
                    DraftRevision=draft.Revision,Routines=prepared.Routines
                };
                Set(current=>FinishedStatus(current,draftReport));
                return;
            }
            var unsupportedFormulas=prepared.Issues.Where(issue=>issue.Code=="COMPUTED_GETTER_NOT_TRANSLATED")
                .Select(issue=>$"{issue.Schema}.{issue.Name}.{issue.Column}").ToArray();
            if(unsupportedFormulas.Length>0){
                throw new ManagementException("Unsupported","C# に変換できない計算列があります: "+string.Join("、",unsupportedFormulas));
            }
            var existing=service!.FindDatabaseDefinition(user,request.Preview.TargetDatabase);
            if(existing is not null&&!request.ReplaceExisting){throw new ManagementException("Conflict","同じ名前の DB があります。置き換えるかどうかを選んでください。");}
            Set(current=>PreparedStatus(current,request,prepared,directory is not null));
            using var captured=request.AllowPartialImport&&!request.SchemaOnly?OpenCapture(prepared,token):null;
            var schemaOnly=request.SchemaOnly;
            if(captured is not null){(prepared,schemaOnly)=await CaptureAsync(prepared,captured,cancellation,Set,false,token).ConfigureAwait(false);}
            if(!request.SchemaOnly&&schemaOnly){Set(current=>WithoutDataWork(current,prepared.Generated.Tables.Count));}
            var interruptible=captured is not null&&!cancellation.Paused&&!schemaOnly;
            if(interruptible){
                cancellation.BeginCapture();
                captured!.InterruptCapturedReadWhen(()=>cancellation.Paused);
            }
            var attempt=id;
            Definition definition;
            OperationInfo operation;
            var counts=new Dictionary<string,long>(StringComparer.Ordinal);
            int? attemptStart=null;
            while(true){
                definition=SourceDefinition(existing);
                var total=schemaOnly?0:captured?.CapturedRows??prepared.Tables.Sum(static table=>table.Rows);
                Set(current=>{
                    attemptStart=current.WorkCompleted;
                    return schemaOnly?current:BeginCountedPhase(current,interruptible?"SizingInterruptible":"Sizing",prepared.Generated.Tables.Count,"tables") with{Table=null};
                });
                var sizing=schemaOnly?new Dictionary<string,DatabaseTableStorageOptions>():await MeasureTableStorageAsync(prepared,
                    table=>Set(current=>CompleteWork(current) with{Table=table}),token).ConfigureAwait(false);
                Set(current=>current with{Phase="WaitingToBuild",Table=null,Rows=0,TotalRows=total,ProcessedRows=null});
                var progress=new Progress(value=>Set(current=>CompleteWork(current,value.Completed?1:0) with{
                    Table=value.Table,Rows=value.Rows,ProcessedRows=RowsAcrossTables(current,value.Table,value.Rows)
                }));
                operation=service.ApplyExternalImport(user,definition,attempt,existing is not null,sizing,(instance,loadToken)=>{
                    Set(current=>CompleteWork(current));
                    if(schemaOnly){
                        using var snapshot=instance.Database.BeginUnpublishedSnapshot();
                        snapshot.Complete();
                        return;
                    }
                    Set(current=>BeginCountedPhase(current,interruptible?"LoadingInterruptible":"Loading",
                        captured is null?prepared.Generated.Tables.Count:total,captured is null?"tables":"rows") with{ProcessedRows=0});
                    using var direct=captured is null?new SqlServerImportSource(prepared.ConnectionString,prepared.Generated.Tables,consistentRead:true,cancellationToken:loadToken):null;
                    var source=captured??direct!;
                    var loaded=GeneratedDatabaseLoader.Load(instance.Database,prepared.Generated.Tables,source,progress,loadToken);
                    foreach(var schema in prepared.Catalog.Schemas){
                        foreach(var table in schema.Tables){
                            foreach(var column in table.Columns){
                                if(column.IsIdentity&&column.InitialIdentityValue is{} last){
                                    instance.Database.SetImportedIdentityInitialValue(schema.Name,table.Name,column.Name,last);
                                }
                            }
                        }
                    }
                    direct?.Complete();
                    // 入れた件数を、新しい世代の表で数え直して確かめてから公開する(決定7)。
                    Set(current=>BeginCountedPhase(current,"Verifying",loaded.Count,"tables") with{Table=null});
                    foreach(var (name,count) in loaded){
                        loadToken.ThrowIfCancellationRequested();
                        var stored=CountRows(instance.Database,name);
                        if(stored!=count||source.RowsReadByTable.GetValueOrDefault(name,-1)!=count){throw new InvalidDataException($"表 {name} の件数が合いません。読んだ {source.RowsReadByTable.GetValueOrDefault(name,-1)} 件、入れた {count} 件、数え直し {stored} 件。");}
                        counts[name]=count;
                        Set(current=>CompleteWork(current) with{Table=name});
                    }
                    if(interruptible&&cancellation.EndCapture()){throw new OperationCanceledException("取り込みを中断しました。");}
                },token,existing?.Version??0,phase=>Set(current=>current with{
                    Phase=BuildPhase(phase,interruptible),Table=null
                }));
                if(operation.State!=OperationState.Cancelled||!interruptible||!cancellation.EndCapture()||token.IsCancellationRequested){break;}
                captured!.KeepReadPrefix(token);
                (prepared,schemaOnly)=await ChoosePrefixAsync(prepared,captured,cancellation,Set,false,token,attemptStart).ConfigureAwait(false);
                if(schemaOnly){Set(current=>WithoutDataWork(current,prepared.Generated.Tables.Count));}
                interruptible=false;
                counts.Clear();
                attempt=Guid.NewGuid();
            }
            if(operation.State==OperationState.Cancelled){throw new OperationCanceledException(operation.Error,token);}
            if(operation.State!=OperationState.Succeeded){throw new ManagementException("ImportFailed",operation.Error??"取り込みが公開されませんでした。");}
            var published=service.GetDefinition(user,definition.Id);
            string? projectPath=null;
            if(directory is not null){
                Set(current=>CompleteWork(current) with{Phase="WritingProject"});
                var project=await sourceProjects!.CreateSourceProjectAsync(new(directory,published.Definition.Database,new DefinitionExport(published.Definition,published.Version,0)),CancellationToken.None).ConfigureAwait(false);
                projectPath=project.ProjectPath;
            }
            var tables=prepared.Generated.Tables.Select(table=>new ExternalTableSummary(table.SourceSchema,table.SourceTable,counts.GetValueOrDefault(table.ObjectName))).ToArray();
            var report=new ExternalImportReport(published.Definition.Database,published.Definition.Id,published.Version,tables,prepared.Views,prepared.Issues,operation.BackupPath,projectPath){Routines=prepared.Routines,DisabledForeignKeys=schemaOnly?[]:this.Status(id).Violations};
            this.RecordReopening(reopening,this.operations[id]);
            Set(current=>FinishedStatus(current,report));
        }catch(Exception error){
            Set(current=>WithImportError(current,error,token));
        }finally{
            DraftSdkBuilder.ProgressObserver.Value=previousObserver;
            this.cancellations.TryRemove(id,out _);
            cancellation.Dispose();
        }
    }

    internal async Task<ExternalImportPreview> PreviewGatewayAsync(GatewayTransactionManager transactions,AuthorizationLease operation,
        ExternalImportPreviewRequest request,CancellationToken token){
        operation.Demand(operation.Snapshot.ServerId,SecurityPermission.CreateDatabase);
        return await this.PreviewWithProgressAsync(request,PreviewOwner(operation.Snapshot.Subject),
            ()=>transactions.PublishedCatalog().Any(db=>db.Name.Equals(request.TargetDatabase,StringComparison.OrdinalIgnoreCase)),token,gateway:true).ConfigureAwait(false);
    }
    internal static string PreviewOwner(SecuritySubjectId subject)=>subject.AuthorityId.ToString("N")+":"+subject.Value;

    internal async Task<ExternalImportReport> ImportGatewayAsync(GatewayTransactionManager transactions,AuthorizationLease operation,
        ExternalImportRequest request,CancellationToken token){
        operation.Demand(operation.Snapshot.ServerId,SecurityPermission.CreateDatabase);
        if(request.DraftOnly||request.ReplaceExisting||!string.IsNullOrWhiteSpace(request.ProjectDirectory)){
            throw new ManagementException("Unsupported","この Gateway への取り込みは新規 DB の公開に対応しています。");
        }
        using var cancellation=CancellationTokenSource.CreateLinkedTokenSource(token,operation.CancellationToken);
        this.gatewayImports.TryGetValue(request.OperationId,out var entry);
        var prepared=await this.PrepareAsync(request.Preview,cancellation.Token,gateway:true,phase:phase=>Set(current=>current with{Phase=phase})).ConfigureAwait(false);
        if(prepared.Generated.SchemaFingerprint!=request.PreviewToken){
            throw new ManagementException("Conflict","下見の後に元の DB の形が変わりました。下見をやり直してください。");
        }
        var capture=request.AllowPartialImport&&!request.SchemaOnly;
        if(capture&&entry is null){
            throw new ManagementException("InvalidRequest","途中までの取り込みには操作IDの登録が必要です。");
        }
        using var captured=capture?OpenCapture(prepared,cancellation.Token):null;
        void Set(Func<ExternalTransferStatus,ExternalTransferStatus> change){
            if(entry is null){return;}
            var before=Volatile.Read(ref entry.Status);
            var status=Track(before,change(before),entry.Cancellation.TimelineStart);
            Volatile.Write(ref entry.Status,status);
            onProgress?.Invoke(status);
        }
        Set(current=>PreparedStatus(current,request,prepared,false));
        var schemaOnly=request.SchemaOnly;
        if(captured is not null){
            (prepared,schemaOnly)=await CaptureAsync(prepared,captured,entry!.Cancellation,Set,true,cancellation.Token).ConfigureAwait(false);
        }
        if(!request.SchemaOnly&&schemaOnly){Set(current=>WithoutDataWork(current,prepared.Generated.Tables.Count));}
        var interruptible=captured is not null&&!entry!.Cancellation.Paused&&!schemaOnly;
        if(interruptible){
            entry!.Cancellation.BeginCapture();
            captured!.InterruptCapturedReadWhen(()=>entry.Cancellation.Paused);
        }
        int? attemptStart=null;
        try{return await PublishAsync().ConfigureAwait(false);}
        catch(OperationCanceledException)when(interruptible&&!cancellation.IsCancellationRequested&&entry!.Cancellation.EndCapture()){
            captured!.KeepReadPrefix(cancellation.Token);
            (prepared,schemaOnly)=await ChoosePrefixAsync(prepared,captured,entry!.Cancellation,Set,true,cancellation.Token,attemptStart).ConfigureAwait(false);
            if(schemaOnly){Set(current=>WithoutDataWork(current,prepared.Generated.Tables.Count));}
            interruptible=false;
            return await PublishAsync().ConfigureAwait(false);
        }
        async Task<ExternalImportReport> PublishAsync(){
            Set(current=>{
                attemptStart=current.WorkCompleted;
                var sizing=schemaOnly?current with{Phase="WaitingToBuild"}:
                    BeginCountedPhase(current,interruptible?"SizingInterruptible":"Sizing",prepared.Generated.Tables.Count,"tables");
                return sizing with{Table=null,Rows=0,TotalRows=schemaOnly?0:captured?.CapturedRows??0,ProcessedRows=null};
            });
            void ReportPhase(string phase)=>Set(current=>current with{
                Phase=BuildPhase(phase,interruptible),Table=null
            });
            if(schemaOnly){
                var empty=await transactions.CreateDatabaseAsync(prepared.Catalog,operation,operation.Snapshot.ServerId,cancellationToken:cancellation.Token,importPhase:ReportPhase).ConfigureAwait(false);
                Set(current=>CompleteWork(current));
                var emptyTables=empty.Generated.Tables.Select(table=>new ExternalTableSummary(table.SourceSchema,table.SourceTable,0)).ToArray();
                return new(empty.Name,GatewayManagementCatalog.Id(empty),empty.Epoch,emptyTables,prepared.Views,prepared.Issues,null,null){Routines=prepared.Routines};
            }
            var measured=await MeasureTableStorageAsync(prepared,
                table=>Set(current=>CompleteWork(current) with{Table=table}),cancellation.Token).ConfigureAwait(false);
            ReportPhase("WaitingToBuild");
            var sizing=prepared.Generated.Tables.ToDictionary(static table=>(table.SourceSchema,table.SourceTable),table=>measured[table.ObjectName]);
            var counts=new Dictionary<string,long>(StringComparer.Ordinal);
            var published=await transactions.CreateDatabaseAsync(prepared.Catalog,operation,operation.Snapshot.ServerId,
                (_,generated)=>{
                    Set(current=>BeginCountedPhase(CompleteWork(current),interruptible?"LoadingInterruptible":"Loading",
                        captured is null?generated.Tables.Count:current.TotalRows,captured is null?"tables":"rows") with{ProcessedRows=0});
                    var source=captured??new SqlServerImportSource(prepared.ConnectionString,generated.Tables,consistentRead:true,cancellationToken:cancellation.Token);
                    return new ImportRows(source,captured is null,(table,rows,completed)=>Set(current=>CompleteWork(current,completed?1:0) with{
                        Table=table,Rows=rows,ProcessedRows=RowsAcrossTables(current,table,rows)
                    }));
                },cancellation.Token,
                (generated,initial,storedCounts)=>{
                    Set(current=>BeginCountedPhase(current,"Verifying",generated.Tables.Count,"tables") with{Table=null});
                    var source=((ImportRows)initial).Source;
                    foreach(var table in generated.Tables){
                        cancellation.Token.ThrowIfCancellationRequested();
                        if(!storedCounts.TryGetValue(table.ObjectName,out var stored)){throw new InvalidDataException($"表 {table.ObjectName} の保存済み件数がありません。");}
                        if(!source.RowsReadByTable.TryGetValue(table.ObjectName,out var read)||stored!=read){
                            throw new InvalidDataException($"表 {table.ObjectName} の件数が合いません。読んだ {read} 件、数え直し {stored} 件。");
                        }
                        counts.Add(table.ObjectName,stored);
                        Set(current=>CompleteWork(current) with{Table=table.ObjectName});
                    }
                    if(captured is null){source.Complete();}
                    if(interruptible&&entry!.Cancellation.EndCapture()){throw new OperationCanceledException("取り込みを中断しました。");}
                },tableSizing:sizing,importPhase:ReportPhase).ConfigureAwait(false);
            var tables=published.Generated.Tables.Select(table=>new ExternalTableSummary(table.SourceSchema,table.SourceTable,counts[table.ObjectName])).ToArray();
            return new(published.Name,GatewayManagementCatalog.Id(published),published.Epoch,tables,prepared.Views,prepared.Issues,null,null){Routines=prepared.Routines,DisabledForeignKeys=entry?.Status.Violations??[]};
        }
    }

    internal ExternalTransferStatus StartGateway(GatewayTransactionManager transactions,AuthorizationLease operation,ExternalImportRequest request){
        operation.Demand(operation.Snapshot.ServerId,SecurityPermission.CreateDatabase);
        ArgumentNullException.ThrowIfNull(request);
        if(request.OperationId==Guid.Empty){throw new ManagementException("InvalidRequest","操作IDを指定してください。");}
        var (_,builder)=this.Resolve(request.Preview.Connection);
        var reopening=new ReopeningKey(operation.Snapshot.Subject.ToString(),builder.DataSource,request.Preview.SourceDatabase,request.SchemaOnly,request.AllowPartialImport);
        var status=StartStatus(request) with{MeasuredReopeningMilliseconds=this.ReopeningEstimate(reopening)};
        var entry=new GatewayImport(operation.Snapshot.Subject,status);
        if(request.AllowPartialImport&&!request.SchemaOnly){entry.Cancellation.BeginCapture();}
        if(!this.gatewayImports.TryAdd(request.OperationId,entry)){
            entry.Cancellation.Dispose();
            throw new ManagementException("Conflict","操作IDは別の要求に使用されています。");
        }
        _=Task.Run(RunAsync);
        return status;
        async Task RunAsync(){
            using(operation){
                try{
                    var report=await this.ImportGatewayAsync(transactions,operation,request,entry.Cancellation.Token).ConfigureAwait(false);
                    var before=Volatile.Read(ref entry.Status);
                    this.RecordReopening(reopening,before);
                    Volatile.Write(ref entry.Status,Track(before,FinishedStatus(before,report),entry.Cancellation.TimelineStart));
                }catch(Exception error){
                    var before=Volatile.Read(ref entry.Status);
                    Volatile.Write(ref entry.Status,Track(before,WithImportError(before,error,entry.Cancellation.Token),entry.Cancellation.TimelineStart));
                }finally{entry.Cancellation.Dispose();entry.Completed.TrySetResult();}
            }
        }
    }
    internal ExternalTransferStatus GatewayStatus(Guid id,SecuritySubjectId subject){
        if(!this.gatewayImports.TryGetValue(id,out var entry)||entry.Subject!=subject){
            throw new ManagementException("NotFound","取り込みの操作がありません。");
        }
        entry.Cancellation.Observe();
        return ObservedStatus(Volatile.Read(ref entry.Status),entry.Cancellation);
    }
    internal ExternalTransferStatus CancelGateway(Guid id,SecuritySubjectId subject){
        var status=this.GatewayStatus(id,subject);
        if(status.State=="Running"){this.gatewayImports[id].Cancellation.Request();}
        return status;
    }
    internal Task WaitForGatewayImportsAsync()=>Task.WhenAll(this.gatewayImports.Values.Select(static entry=>entry.Completed.Task));

    private static ExternalTransferStatus WithImportError(ExternalTransferStatus status,Exception error,CancellationToken token){
        var cause=error.GetBaseException();
        // SQL Server のコマンド取消は、取消を要求していても SqlException で返る場合がある。
        if(token.IsCancellationRequested&&cause is SqlException){return status with{State="Cancelled",Error=null};}
        return status with{State=error is OperationCanceledException?"Cancelled":"Failed",Error=cause.Message};
    }

    private static long CountRows(Seamless.Database.DatabaseContainer database,string path){
        object current=database;
        foreach(var segment in path.Split('.')){current=current.GetType().GetProperty(segment,BindingFlags.Instance|BindingFlags.Public)!.GetValue(current)!;}
        var property=current.GetType().GetProperty("LongCount",BindingFlags.Instance|BindingFlags.Public)??throw new MissingMemberException(current.GetType().FullName,"LongCount");
        return Convert.ToInt64(property.GetValue(current),System.Globalization.CultureInfo.InvariantCulture);
    }

    private static long RowsAcrossTables(ExternalTransferStatus current,string table,long rows)=>
        checked((current.ProcessedRows??0)+rows-(current.Table==table?current.Rows:0));

    private static string BuildPhase(string phase,bool interruptible)=>
        interruptible&&phase is ("WaitingToBuild" or "PreparingBuild" or "Building" or "InspectingBuild" or "PreparingStorage")
            ?phase+"Interruptible":phase;

    private static ExternalTransferStatus StartStatus(ExternalImportRequest request){
        var now=DateTimeOffset.UtcNow;
        return new(request.OperationId,"Running","Reading",null,0,0,null,null){
            WorkCompleted=0,Timeline=new(request.OperationId,now,now,[new("Reading",false,0,0,null,now,null)])
        };
    }

    private static ExternalTransferStatus BeginCountedPhase(ExternalTransferStatus status,string phase,long total,string unit){
        if(status.Timeline is not{} timeline){return status with{Phase=phase};}
        return status with{Phase=phase,Timeline=timeline with{Steps=[..timeline.Steps,new(phase,false,0,total,unit,null,null){TotalIsKnown=true}]}};
    }

    // 工程の切り替えや件数の通知がない間も、照会時点までの実測時間を返す。
    private static ExternalTransferStatus ObservedStatus(ExternalTransferStatus status,ImportCancellation? control){
        if(control is null||status.State!="Running"||status.Phase is "Paused" or "ForeignKeyViolations"||status.Timeline is not{} timeline){return status;}
        var now=timeline.StartedAt+System.Diagnostics.Stopwatch.GetElapsedTime(control.TimelineStart);
        return now>timeline.At?status with{Timeline=timeline with{At=now}}:status;
    }

    private static ExternalTransferStatus Track(ExternalTransferStatus before,ExternalTransferStatus status,long start){
        if(before.Timeline is not{} timeline){return status;}
        var now=timeline.StartedAt+System.Diagnostics.Stopwatch.GetElapsedTime(start);
        if(now<timeline.At){now=timeline.At;}
        var steps=status.Timeline?.Steps??timeline.Steps;
        var previous=steps[^1];
        var running=status.State=="Running";
        if(running&&status.Phase!=before.Phase){
            var next=steps.Length>timeline.Steps.Length?previous:new OperationProgressStep(status.Phase,false,0,0,null,null,null);
            steps=[..timeline.Steps[..^1],timeline.Steps[^1] with{FinishedAt=now},next with{StartedAt=now}];
        }else if(!running){
            steps=[..steps[..^1],previous with{FinishedAt=now}];
        }else if(previous.UnitName=="rows"&&status.ProcessedRows is long rows&&status.Phase is ("Loading" or "LoadingInterruptible")){
            steps=[..steps[..^1],previous with{DoneUnits=rows}];
        }else if(previous.UnitName is "tables" or "constraints" && status.WorkCompleted is int done&&before.WorkCompleted is int prior&&done>prior){
            steps=[..steps[..^1],previous with{DoneUnits=previous.DoneUnits+done-prior}];
        }
        return status with{Timeline=timeline with{At=now,Steps=steps}};
    }

    private static ExternalTransferStatus WithBuildObservation(ExternalTransferStatus status,DraftSdkBuilder.BuildObservation observation){
        if(status.Timeline is not{} timeline){return status;}
        var stage=timeline.Steps[^1];
        return status with{Timeline=timeline with{Steps=[..timeline.Steps[..^1],
            stage with{DoneUnits=observation.Completed??0,TotalUnits=observation.Total??0,UnitName=observation.Unit,
                TotalIsKnown=observation.Completed.HasValue&&observation.Total.HasValue}]}};
    }

    private static ExternalTransferStatus PreparedStatus(ExternalTransferStatus current,ExternalImportRequest request,Prepared prepared,bool writingProject){
        var definitionWork=prepared.Tables.Length+prepared.Views.Length+prepared.Routines.Length+prepared.Issues.Length;
        return current with{
            WorkCompleted=1+definitionWork,
            WorkTotal=PlannedImportWork(definitionWork,prepared.Tables.Length,request.SchemaOnly,request.AllowPartialImport,writingProject)
        };
    }
    internal static int PlannedImportWork(int definitionWork,int tables,bool schemaOnly,bool capture,bool writingProject){
        // 準備・ビルド・公開と、表ごとの領域計測・行の取り込み・件数照合を数える。
        var work=3+definitionWork;
        if(!schemaOnly){work+=tables*3;if(capture){work+=tables;}}
        if(writingProject){work++;}
        return work;
    }
    private static ExternalTransferStatus WithoutDataWork(ExternalTransferStatus current,int tables)=>current with{
        Phase="WaitingToBuild",Table=null,Rows=0,TotalRows=0,ProcessedRows=null,WorkTotal=current.WorkTotal-3*tables
    };
    private static ExternalTransferStatus CompleteWork(ExternalTransferStatus current,int count=1)=>current with{WorkCompleted=current.WorkCompleted+count};
    private static ExternalTransferStatus FinishedStatus(ExternalTransferStatus current,ExternalImportReport report)=>
        CompleteWork(current) with{State="Succeeded",Phase="Done",Table=null,Report=report};

    private sealed class Progress(Action<GeneratedTableLoadProgress> report):IProgress<GeneratedTableLoadProgress>{
        public void Report(GeneratedTableLoadProgress value)=>report(value);
    }

    private sealed record Prepared(string ConnectionString,DatabaseCatalog Catalog,GeneratedDatabase Generated,ExternalImportPreviewRequest Request,ExternalTableSummary[] Tables,ExternalViewSummary[] Views,ExternalRoutineSummary[] Routines,ExternalCompatibilityIssue[] Issues){
        public ExternalImportPreview Preview(bool targetExists)=>new(this.Generated.SchemaFingerprint,this.Request.SourceDatabase,this.Request.TargetDatabase,targetExists,this.Tables,this.Views,this.Issues,
            this.Generated.Files.Count,this.Generated.Files.Sum(static file=>(long)file.Content.Length)){Routines=this.Routines};
    }

    private static async Task<Dictionary<string,DatabaseTableStorageOptions>> MeasureTableStorageAsync(Prepared prepared,Action<string> tableMeasured,CancellationToken cancellationToken){
        var measured=await SqlServerImportSizer.MeasureTablesAsync(prepared.ConnectionString,prepared.Generated.Tables,tableMeasured,cancellationToken).ConfigureAwait(false);
        return measured.ToDictionary(static pair=>pair.Key,static pair=>new DatabaseTableStorageOptions{
            IndexSize=pair.Value.IndexSize,PageSize=pair.Value.PageSize,SegmentSize=pair.Value.SegmentSize,MemorySize=pair.Value.MemorySize
        },StringComparer.Ordinal);
    }

    // 元の DB を読み、ビューを訳す指定で C# を生成する。行数は SQL Server の目安(sys.partitions)。件数は取り込みで数え直す。
    private async Task<Prepared> PrepareAsync(ExternalImportPreviewRequest request,CancellationToken cancellationToken,bool gateway=false,Action<string>? phase=null,
        Action<string>? previewPhase=null){
        ArgumentNullException.ThrowIfNull(request);
        if(string.IsNullOrWhiteSpace(request.SourceDatabase)){throw new ManagementException("InvalidRequest","取り込む元の DB を選んでください。");}
        if(string.IsNullOrWhiteSpace(request.TargetDatabase)||request.TargetDatabase.Length>128||request.TargetDatabase.Any(char.IsControl)){throw new ManagementException("InvalidRequest","取り込み先の DB の名前が不正です。");}
        var (connection,_)=this.Resolve(request.Connection);
        var source=new SqlConnectionStringBuilder(connection){InitialCatalog=request.SourceDatabase}.ConnectionString;
        var catalog=await new SqlServerCatalogReader(source).ReadForTransferAsync(cancellationToken,previewPhase).ConfigureAwait(false);
        var target=gateway?GatewayCatalog(catalog,request.TargetDatabase):catalog;
        phase?.Invoke("Generating");
        previewPhase?.Invoke("取り込み用の C# を生成");
        var generated=GenerateImportedSource(target,gateway);
        previewPhase?.Invoke("生成した C# を確認");
        try{SourceEditor.Validate(new SourceSnapshot("preview",generated.Files.Select(static file=>new SourceFile(file.RelativePath,file.Content)).ToArray(),[]));}
        catch(ManagementException error){throw new ManagementException("Limit","生成した C# が DB 定義の上限(256ファイル・4MB)を超えます: "+generated.Files.Count+" ファイル。"+error.Message);}
        var rows=new Dictionary<(string,string),long>();
        previewPhase?.Invoke("行数の目安を取得");
        await using(var sql=new SqlConnection(source)){
            await sql.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command=new SqlCommand("SELECT s.name,o.name,SUM(p.rows) FROM sys.objects AS o INNER JOIN sys.schemas AS s ON s.schema_id=o.schema_id INNER JOIN sys.partitions AS p ON p.object_id=o.object_id AND p.index_id IN (0,1) WHERE o.type='U' GROUP BY s.name,o.name;",sql);
            await using var reader=await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while(await reader.ReadAsync(cancellationToken).ConfigureAwait(false)){rows[(reader.GetString(0),reader.GetString(1))]=reader.GetInt64(2);}
        }
        previewPhase?.Invoke("取り込み内容をまとめる");
        var tables=generated.Tables.Select(table=>new ExternalTableSummary(table.SourceSchema,table.SourceTable,rows.GetValueOrDefault((table.SourceSchema,table.SourceTable)))).ToArray();
        var translated=generated.Views.Select(static view=>(view.SourceSchema,view.SourceName)).ToHashSet();
        var views=catalog.Schemas.SelectMany(schema=>schema.Views.Select(view=>new ExternalViewSummary(schema.Name,view.Name,
            translated.Contains((schema.Name,view.Name))?"Translated":"NotImported"))).ToArray();
        if(gateway){
            target=target with{Schemas=target.Schemas.Select(schema=>new SchemaCatalog(schema.Name,schema.Tables,
                schema.Views.Where(view=>translated.Contains((schema.Name,view.Name))).ToArray(),schema.Routines)).ToArray()};
        }
        var gatewayProcedures=gateway?catalog.Schemas.SelectMany(static schema=>schema.Routines)
            .Where(static routine=>SqlServerKeyedUpdateProcedure.ReadGateway(routine) is not null)
            .Select(static routine=>(routine.SchemaName,routine.Name)).ToHashSet():[];
        var executable=generated.Routines.Where(static routine=>!routine.IsStub&&!routine.SqlServerRestoreOnly)
            .Select(static routine=>(routine.SourceSchemaName,routine.SourceName)).ToHashSet();
        var routines=catalog.Schemas.SelectMany(static schema=>schema.Routines)
            .Select(routine=>new ExternalRoutineSummary(routine.SchemaName,routine.Name,routine.Kind.ToString(),
                routine.Definition is not null,executable.Contains((routine.SchemaName,routine.Name)))).ToArray();
        var issues=generated.Compatibility.Where(issue=>issue.Code!="ROUTINE_SQL_SERVER_RESTORE"||!gatewayProcedures.Contains((issue.Schema,issue.Name)))
            .Select(static issue=>new ExternalCompatibilityIssue(issue.Kind.ToString(),issue.Schema,issue.Name,issue.Column,issue.Code,issue.Difference,
            issue.Workarounds.Select(static workaround=>new ExternalWorkaround(workaround.Code,workaround.Description,workaround.Draft)).ToArray())).ToArray();
        return new(source,target,generated,request,tables,views,routines,issues);
    }

    private static GeneratedDatabase GenerateImportedSource(DatabaseCatalog catalog,bool gateway){
        return gateway
            ?CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(catalog,preserveSqlRows:true,executableViews:true,runtimeSql:false,collectible:true))
            :CSharpDatabaseGenerator.GenerateManagedImport(catalog,
                new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
    }

    internal static bool IsSplitImportedDefinition(Definition definition)=>definition.Source.Files.Length>1&&IsImportedDefinition(definition);

    internal static bool IsImportedDefinition(Definition definition)=>definition.Kind==DefinitionKind.Database&&definition.IsSqlImport;

    internal static ObjectDefinitionPart[] ReadDatabaseSourceForDisplay(Definition definition)=>
        DatabaseDesigner.ReadStructureClassParts(PrepareImportedDefinition(definition),null);

    internal static ObjectDefinitionPart CombineCSharpProjection(string id,IReadOnlyList<ObjectDefinitionPart> parts){
        var files=parts.Select(part=>new Seamless.Database.Rdbms.GeneratedSourceFile(part.Path,part.Text)).ToArray();
        var text=CSharpDatabaseGenerator.CombineImportedFiles(files);
        return new(id,"File",id+".cs",0,text.Length,text);
    }

    internal static Definition PrepareImportedDefinition(Definition definition){
        if(!IsImportedDefinition(definition)){return definition;}
        if(definition.Source.Files is [var file]){
            var formatted=CSharpDatabaseGenerator.FormatGeneratedSource(file.Text,allowIncomplete:true);
            return formatted==file.Text?definition:definition with{Source=definition.Source with{Files=[file with{Text=formatted}]}};
        }
        try{
            var files=definition.Source.Files.Select(file=>new Seamless.Database.Rdbms.GeneratedSourceFile(file.Path,file.Text)).ToArray();
            var content=CSharpDatabaseGenerator.CombineImportedFiles(files);
            var name=definition.EntryType[..definition.EntryType.IndexOf('.')];
            return definition with{Source=definition.Source with{Files=[new(name+".cs",content)]}};
        }catch(InvalidOperationException error){
            throw new ManagementException("Validation",error.Message);
        }
    }

    internal static DatabaseCatalog GatewayCatalog(DatabaseCatalog source,string target){
        // SQL Server 取り込みの Bit ラッパーはスタンドアロン向け。Gateway の bit は SQL DDL と同じ bool で保存する。
        static DatabaseType Type(DatabaseType type)=>type.SqlTypeName=="bit"&&type.RuntimeType==typeof(global::Seamless.Database.SqlServer.Types.Bit)
            ?type with{Kind=DatabaseTypeKind.Boolean,RuntimeType=null}:type;
        static ColumnCatalog[] Columns(IEnumerable<ColumnCatalog> columns)=>columns.Select(column=>column with{Type=Type(column.Type)}).ToArray();
        return source with{Name=target,Schemas=source.Schemas.Select(schema=>new SchemaCatalog(schema.Name,
            schema.Tables.Select(table=>new TableCatalog(table.Name,Columns(table.Columns),table.PrimaryKey,table.UniqueKeys,table.ForeignKeys,table.CheckConstraints,table.Triggers){
                CreateDate=table.CreateDate,SecondaryIndexes=table.SecondaryIndexes,TemporalPeriod=table.TemporalPeriod,AdditionalIndexes=table.AdditionalIndexes,MemoryOptimized=table.MemoryOptimized
            }).ToArray(),
            schema.Views.Select(view=>view with{Columns=Columns(view.Columns)}).ToArray(),
            schema.Routines.Select(routine=>routine with{
                ReturnType=routine.ReturnType is{} returns?Type(returns):null,
                Parameters=routine.Parameters.Select(parameter=>parameter with{Type=Type(parameter.Type)}).ToArray(),
                ResultColumns=Columns(routine.ResultColumns)
            }).ToArray())).ToArray()};
    }

    // 接続文字列を確かめ、パスワードを足す。パスワードは接続文字列に入れさせない(履歴に残るため。決定2)。
    private (string ConnectionString,SqlConnectionStringBuilder Builder) Resolve(ExternalConnectionRequest request){
        ArgumentNullException.ThrowIfNull(request);
        if(!string.Equals(request.Provider,SqlServerProvider,StringComparison.Ordinal)){throw new ManagementException("Unsupported","対応している製品は SQL Server だけです。");}
        SqlConnectionStringBuilder builder;
        try{builder=new(request.ConnectionString);}catch(Exception error) when(error is ArgumentException or FormatException or KeyNotFoundException){throw new ManagementException("InvalidRequest","接続文字列を読めません: "+error.Message);}
        if(builder.Password.Length>0){throw new ManagementException("InvalidRequest","パスワードは接続文字列に入れず、パスワードの欄に入れてください。");}
        if(string.IsNullOrWhiteSpace(builder.DataSource)){throw new ManagementException("InvalidRequest","接続文字列にサーバー(Server)がありません。");}
        if(builder.IntegratedSecurity){return (builder.ConnectionString,builder);}
        if(string.IsNullOrEmpty(builder.UserID)){throw new ManagementException("InvalidRequest","接続文字列に利用者(User ID)がないか、Windows 認証(Integrated Security=True)を指定してください。");}
        var password=request.Password??credentials.Read(Target(builder))??throw new ManagementException("Credential","パスワードを入れてください(資格情報マネージャーに保存がありません)。");
        var withPassword=new SqlConnectionStringBuilder(builder.ConnectionString){Password=password};
        return (withPassword.ConnectionString,builder);
    }

    private static string Target(SqlConnectionStringBuilder builder)=>"Seamless.Manager/SqlServer/"+builder.DataSource+"/"+builder.UserID;
}
