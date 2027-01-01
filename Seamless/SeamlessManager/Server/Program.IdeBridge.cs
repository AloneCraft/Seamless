using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
namespace Seamless.Management.Server;
public static partial class Program{
    private const int IdeBridgeProtocolVersion=1;
    private sealed record IdeBridgeRequest(string? Id,string? Method,JsonElement? Params,string? Target=null){
        internal T? Read<T>() where T:class{
            if(this.Params is{} given){return ManagementJson.ReadRequest<T>(given);}
            return null;
        }
    }
    private sealed record IdeBridgeResponse(string? Id,bool Ok,object? Result=null,string? ErrorCode=null,string? Message=null);
    private sealed record IdeBridgePingResult(int ProtocolVersion,string Platform,int ProcessId);
    private sealed record IdeBridgeStatusResult(string SolutionRoot,string ServerRoot,bool Running,bool HasStore,int? ProcessId,Guid? InstanceId,string? PipeName);
    private sealed record IdeBridgeDefinitionParams(string? Id);
    private sealed record SqlSyntaxRequest(string Text);
    internal sealed record SqlSyntaxError(int Start,int Length,int Line,int Column,string Message);
    internal static SqlSyntaxError[] CheckSqlSyntax(string text){
        using var reader=new StringReader(text);
        _=new Microsoft.SqlServer.TransactSql.ScriptDom.TSql170Parser(true).Parse(reader,out var errors);
        return errors.Select(error=>{
            var offset=Math.Clamp(error.Offset,0,text.Length);
            return new SqlSyntaxError(offset,offset==text.Length?0:char.IsSurrogatePair(text,offset)?2:1,error.Line,error.Column,error.Message);
        }).ToArray();
    }
    private sealed record IdeCreateRequest(string Name,string Sample);
    private sealed record IdeSourceLocationRequest(string ObjectId,string? Column=null,Dictionary<string,string>? Documents=null);
    /// <summary>VS Code拡張から共通.NET管理基盤(ManagementClient/LocalServerConnection)を呼ぶための薄いstdio JSON-Lines窓口。</summary>
    private static async Task<int> RunIdeBridgeAsync(string[] args){
        string? solutionArg=null;
        string? rootArg=null;
        for(var i=1;i<args.Length;i+=2){
            if(i+1>=args.Length||args[i] is not("--solution" or "--root")){
                throw new ArgumentException("ide-management-bridge [--solution <開発ソリューションのフォルダー>] [--root <管理領域>]");
            }
            if(args[i]=="--solution"){
                if(solutionArg is not null){throw new ArgumentException("--solution が重複しています。");}
                solutionArg=args[i+1];
            }else{
                if(rootArg is not null){throw new ArgumentException("--root が重複しています。");}
                rootArg=args[i+1];
            }
        }
        var utf8=new UTF8Encoding(false);
        Console.InputEncoding=utf8;
        Console.OutputEncoding=utf8;
        // 要求は届いた順に1件ずつ処理する。取り消しだけは、処理中でも受け付ける。
        var pending=new System.Collections.Concurrent.ConcurrentDictionary<string,CancellationTokenSource>(StringComparer.Ordinal);
        using var output=new SemaphoreSlim(1);
        async Task WriteAsync(object message,JsonSerializerOptions? options=null){
            await output.WaitAsync().ConfigureAwait(false);
            try{
                await Console.Out.WriteLineAsync(JsonSerializer.Serialize(message,options??ManagementJson.Options)).ConfigureAwait(false);
                await Console.Out.FlushAsync().ConfigureAwait(false);
            }finally{output.Release();}
        }
        async Task RunAsync(Task previous,IdeBridgeRequest request,CancellationTokenSource cancel){
            await previous.ConfigureAwait(false);
            IdeBridgeResponse response;
            try{
                cancel.Token.ThrowIfCancellationRequested();
                response=await DispatchIdeBridgeRequestAsync(request,solutionArg,rootArg,
                    text=>WriteAsync(new{id=request.Id,progress=text}).GetAwaiter().GetResult(),cancel.Token).ConfigureAwait(false);
            }catch(OperationCanceledException){response=new(request.Id,false,ErrorCode:"Cancelled",Message:"中止しました。");}
            catch(ManagementException error){response=new(request.Id,false,ErrorCode:error.Code,Message:error.Message);}
            catch(Exception error){response=new(request.Id,false,ErrorCode:"Error",Message:error.Message);}
            pending.TryRemove(request.Id??"",out _);
            // 行と実行結果の値は、画面で桁が変わらない形にする。
            var values=request.Method is "readRows" or "executeObject" or "executeFunction" or "executeAdHocQuery";
            await WriteAsync(response,values?ExactNumberJson.Options:null).ConfigureAwait(false);
        }
        var last=Task.CompletedTask;
        while(await Console.In.ReadLineAsync().ConfigureAwait(false) is{} line){
            if(string.IsNullOrWhiteSpace(line)){continue;}
            IdeBridgeRequest? request;
            try{request=JsonSerializer.Deserialize<IdeBridgeRequest>(line,ManagementJson.Options);}
            catch(JsonException error){
                await WriteAsync(new IdeBridgeResponse(null,false,ErrorCode:"InvalidRequest",Message:"要求JSONを解析できません: "+error.Message)).ConfigureAwait(false);
                continue;
            }
            if(request is null||string.IsNullOrWhiteSpace(request.Method)){
                await WriteAsync(new IdeBridgeResponse(null,false,ErrorCode:"InvalidRequest",Message:"要求JSONにmethodが必要です。")).ConfigureAwait(false);
                continue;
            }
            if(request.Method=="cancel"){
                var target=request.Params is{} parameters&&parameters.TryGetProperty("id",out var id)?id.GetString():null;
                var found=pending.TryGetValue(target??"",out var running);
                running?.Cancel();
                await WriteAsync(new IdeBridgeResponse(request.Id,true,new{cancelled=found})).ConfigureAwait(false);
                continue;
            }
            // 取り込みの状況と判断は、走っている取り込みの後ろに並ぶと届かないので、中止と同じくすぐに答える。
            if(request.Method is "externalImportStatus" or "externalImportDecision"){
                IdeBridgeResponse answer;
                try{answer=ControlImport(request);}
                catch(ManagementException error){answer=new(request.Id,false,ErrorCode:error.Code,Message:error.Message);}
                await WriteAsync(answer).ConfigureAwait(false);
                continue;
            }
            var source=new CancellationTokenSource();
            pending[request.Id??""]=source;
            last=RunAsync(last,request,source);
        }
        await last.ConfigureAwait(false);
        StoppedStore.Release();
        return 0;
    }
    private static async Task<IdeBridgeResponse> DispatchIdeBridgeRequestAsync(IdeBridgeRequest request,string? solutionArg,string? rootArg,Action<string> progress,CancellationToken cancellation){
        if(request.Method=="ping"){
            return new(request.Id,true,new IdeBridgePingResult(IdeBridgeProtocolVersion,RuntimeInformation.OSDescription,Environment.ProcessId));
        }
        if(request.Method=="externalConnect"){
            // 取り込み元を選んでから同じ名前のソリューションを作れるように、ソリューションが無くても一覧を返す。
            return await ConnectExternalAsync(request,cancellation).ConfigureAwait(false);
        }
        // 画面で選べる製品。取り込みと書き出しの両方ができる製品だけを返す。
        if(request.Method=="externalVendors"){return new(request.Id,true,ExternalVendor.All.Select(static vendor=>new{id=vendor.Id,name=vendor.Name}));}
        // この2つは、SeamlessDB をまだ作っていないソリューションやフォルダーでも使う。
        if(request.Method=="checkSqlSyntax"){
            var text=request.Read<SqlSyntaxRequest>()?.Text;
            if(string.IsNullOrWhiteSpace(text)){throw new ManagementException("InvalidRequest","SQL を指定してください。");}
            return new(request.Id,true,CheckSqlSyntax(text));
        }
        if(request.Method=="workspaceStatus"){return new(request.Id,true,SolutionScaffold.Inspect(OpenedFolder(solutionArg)));}
        if(request.Method=="createSolution"){
            var create=request.Read<IdeCreateRequest>()??throw new ManagementException("InvalidRequest","作る内容を指定してください。");
            return new(request.Id,true,new{database=await SolutionScaffold.CreateAsync(OpenedFolder(solutionArg),create.Name,create.Sample,cancellation).ConfigureAwait(false)});
        }
        var (solutionRoot,serverRoot)=ResolveIdeBridgeSolution(solutionArg,rootArg);
        // 読むだけの要求のほかは、管理領域を自分で開いたり、作り直したりする。
        if(!StoppedStore.CanKeep(request.Method)){StoppedStore.Release();}
        if(request.Target is "production"){
            var generations=new SolutionGenerations(solutionRoot);
            serverRoot=generations.StoreOf(generations.Current??throw new ManagementException("NotFound","運用用の版がまだありません。"));
        }else if(request.Target is not(null or "development")){
            throw new ManagementException("InvalidRequest","対象には production または development を指定してください。");
        }
        if(request.Method is "applicationStatus" or "discardInterruptedImport" or "previewRelease" or "createMigrations" or "applyRelease" or "cloneDevelopment" or "resetDevelopment" or "startProduction" or "stopProduction" or "generations" or "restoreGeneration" or "schemaDiagram" or "previewSchemaBuffers" or "editSchemaDiagram"){
            var projects=DevelopmentProjects.Read(solutionRoot)??throw new ManagementException("Unsupported","4 プロジェクトのソリューションで使える操作です。");
            return new(request.Id,true,await RunSolutionOperationAsync(request,projects,progress,cancellation).ConfigureAwait(false));
        }
        if(request.Method=="sourceChanges"){
            var projects=DevelopmentProjects.Read(solutionRoot)??throw new ManagementException("Unsupported","4 プロジェクトのソリューションで使える操作です。");
            // 止まっている開発用は、読む間だけ開く。比べる間まで開いたままにすると、F5 の起動を待たせる。
            var running=await WithIdeOperationsAsync(serverRoot,request.Target,async operations=>{
                var database=(await operations.DatabasesAsync(cancellationToken:cancellation).ConfigureAwait(false)).Items.Single(static item=>!item.IsSystem&&!string.IsNullOrEmpty(item.DefinitionId));
                return await operations.GetDefinitionAsync(database.DefinitionId,cancellation).ConfigureAwait(false);
            },cancellation).ConfigureAwait(false);
            return new(request.Id,true,await SourceChanges.ReadAsync(projects,running.Definition,cancellation).ConfigureAwait(false));
        }
        if(request.Method=="sourceLocation"){
            var projects=DevelopmentProjects.Read(solutionRoot)??throw new ManagementException("Unsupported","4 プロジェクトのソリューションで使える操作です。");
            var wanted=request.Read<IdeSourceLocationRequest>()??throw new ManagementException("InvalidRequest","開く物を指定してください。");
            return new(request.Id,true,await SourceLocations.FindAsync(projects,wanted.ObjectId,cancellation,wanted.Column,wanted.Documents).ConfigureAwait(false));
        }
        if(request.Method=="call"){return await CallManagementAsync(request,serverRoot,cancellation).ConfigureAwait(false);}
        if(request.Method=="pendingRestores"){return new(request.Id,true,IdeRestore.Pending(solutionRoot,serverRoot));}
        if(request.Method=="prepareRestore"&&request.Params is{} restore){
            return new(request.Id,true,IdeRestore.Prepare(solutionRoot,restore.GetProperty("backup").GetString()!,restore.GetProperty("trustedKey").GetString()!,cancellation));
        }
        if(request.Method=="reviewRestore"&&request.Params is{} review){
            return new(request.Id,true,new{folder=IdeRestore.Review(solutionRoot,review.GetProperty("id").GetGuid())});
        }
        if(request.Method=="switchRestore"&&request.Params is{} change&&change.GetProperty("confirmed").GetBoolean()){
            return new(request.Id,true,new{folder=IdeRestore.Switch(solutionRoot,serverRoot,change.GetProperty("id").GetGuid(),request.Target=="production")});
        }
        if(request.Method is "previewSchema" or "importSchema"){
            return await ImportIdeSchemaAsync(request,solutionRoot,progress,cancellation).ConfigureAwait(false);
        }
        if(request.Method=="status"){
            var endpoint=ReadValidatedLocalConnection(serverRoot);
            var hasStore=Directory.Exists(serverRoot)&&!ManagementStore.CanInitialize(serverRoot);
            if(endpoint is null){
                return new(request.Id,true,new IdeBridgeStatusResult(solutionRoot,serverRoot,false,hasStore,null,null,null));
            }
            return new(request.Id,true,new IdeBridgeStatusResult(solutionRoot,serverRoot,true,hasStore,endpoint.Pid,endpoint.InstanceId,endpoint.PipeName));
        }
        if(request.Method is "info" or "databases" or "definition" or "schemas" or "objects" or "functions" or "objectDetails" or "readRows" or "commitRows" or "backups" or "createBackup" or "backupRecoveryKey" or "executeAdHocQuery" or "assistAdHocQuery" or "executeObject" or "executeFunction" or "apply" or "operation" or "operationProgress" or "serverHealth" or "previewExport" or "export"){
            return await WithIdeOperationsAsync(serverRoot,request.Target,async operations=>{
                if(request.Method=="info"){
                    return new IdeBridgeResponse(request.Id,true,await operations.InfoAsync(cancellation).ConfigureAwait(false));
                }
                if(request.Method=="databases"){
                    return new IdeBridgeResponse(request.Id,true,await operations.DatabasesAsync(cancellationToken:cancellation).ConfigureAwait(false));
                }
                if(request.Method=="previewExport"){
                    var exportRequest=request.Read<DatabaseExportRequest>();
                    if(exportRequest is null||string.IsNullOrWhiteSpace(exportRequest.Database)||string.IsNullOrWhiteSpace(exportRequest.DefinitionId)){
                        throw new ManagementException("InvalidRequest","previewExport には params.database と params.definitionId が必要です。");
                    }
                    return new IdeBridgeResponse(request.Id,true,await Exporting(operations).CallAsync<DatabaseExportPreview>("previewExport","",exportRequest,cancellation).ConfigureAwait(false));
                }
                if(request.Method=="export"){
                    var command=request.Read<DatabaseExportCommand>();
                    if(command?.Request is null||string.IsNullOrWhiteSpace(command.PreviewToken)){
                        throw new ManagementException("InvalidRequest","export には params.request と params.previewToken が必要です。");
                    }
                    return new IdeBridgeResponse(request.Id,true,await Exporting(operations).CallAsync<DatabaseExportOutput>("export","",command,cancellation).ConfigureAwait(false));
                }
                if(request.Method=="serverHealth"){
                    return new IdeBridgeResponse(request.Id,true,await operations.ServerHealthAsync(cancellation).ConfigureAwait(false));
                }
                if(request.Method=="backupRecoveryKey"){
                    return new IdeBridgeResponse(request.Id,true,await operations.ExportDatabaseBackupRecoveryKeyAsync(cancellation).ConfigureAwait(false));
                }
                if(request.Method=="apply"){
                    var applyRequest=request.Read<ApplyRequest>();
                    if(applyRequest is null||string.IsNullOrWhiteSpace(applyRequest.Id)||applyRequest.OperationId==Guid.Empty){
                        throw new ManagementException("InvalidRequest","apply には params.id と params.operationId が必要です。");
                    }
                    return new IdeBridgeResponse(request.Id,true,await operations.ApplyAsync(applyRequest,cancellation).ConfigureAwait(false));
                }
                if(request.Method is "operation" or "operationProgress"){
                    var opParams=request.Read<IdeBridgeDefinitionParams>();
                    if(!Guid.TryParse(opParams?.Id,out var operationId)||operationId==Guid.Empty){
                        throw new ManagementException("InvalidRequest",request.Method+" には params.id (GUID) が必要です。");
                    }
                    if(request.Method=="operation"){
                        return new IdeBridgeResponse(request.Id,true,await operations.GetOperationAsync(operationId,cancellation).ConfigureAwait(false));
                    }
                    return new IdeBridgeResponse(request.Id,true,await operations.ReadOperationProgressAsync(operationId,cancellation).ConfigureAwait(false));
                }
                if(request.Method=="executeAdHocQuery"){
                    var queryRequest=request.Read<AdHocQueryRequest>();
                    if(queryRequest is null||string.IsNullOrWhiteSpace(queryRequest.Database)||queryRequest.Code is null){
                        throw new ManagementException("InvalidRequest","executeAdHocQuery には params.database と params.code が必要です。");
                    }
                    return new IdeBridgeResponse(request.Id,true,await operations.ExecuteAdHocQueryAsync(queryRequest,cancellation).ConfigureAwait(false));
                }
                if(request.Method=="assistAdHocQuery"){
                    var assistRequest=request.Read<AdHocQueryAssistRequest>();
                    if(assistRequest is null||string.IsNullOrWhiteSpace(assistRequest.Database)||assistRequest.Code is null){
                        throw new ManagementException("InvalidRequest","assistAdHocQuery には params.database と params.code が必要です。");
                    }
                    return new IdeBridgeResponse(request.Id,true,await operations.AssistAdHocQueryAsync(assistRequest,cancellation).ConfigureAwait(false));
                }
                if(request.Method=="executeObject"){
                    var objectRequest=request.Read<ObjectExecutionRequest>();
                    if(objectRequest is null||string.IsNullOrWhiteSpace(objectRequest.Database)){
                        throw new ManagementException("InvalidRequest","executeObject には params.database が必要です。");
                    }
                    return new IdeBridgeResponse(request.Id,true,await operations.ExecuteObjectAsync(objectRequest,cancellation).ConfigureAwait(false));
                }
                if(request.Method=="executeFunction"){
                    var functionRequest=request.Read<FunctionExecutionRequest>();
                    if(functionRequest is null||functionRequest.Target is null){
                        throw new ManagementException("InvalidRequest","executeFunction には params.target が必要です。");
                    }
                    return new IdeBridgeResponse(request.Id,true,await operations.ExecuteFunctionAsync(functionRequest,cancellation).ConfigureAwait(false));
                }
                if(request.Method=="backups"){
                    var backupParams=request.Read<IdeBridgeDefinitionParams>();
                    if(string.IsNullOrWhiteSpace(backupParams?.Id)){
                        throw new ManagementException("InvalidRequest","backups には params.id (definitionId) が必要です。");
                    }
                    return new IdeBridgeResponse(request.Id,true,await operations.DatabaseBackupsAsync(backupParams.Id,cancellation).ConfigureAwait(false));
                }
                if(request.Method=="createBackup"){
                    var backupRequest=request.Read<CreateDatabaseBackupRequest>();
                    if(backupRequest is null||string.IsNullOrWhiteSpace(backupRequest.DefinitionId)||backupRequest.OperationId==Guid.Empty){
                        throw new ManagementException("InvalidRequest","createBackup には params.definitionId と params.operationId が必要です。");
                    }
                    return new IdeBridgeResponse(request.Id,true,await operations.CreateDatabaseBackupAsync(backupRequest,cancellation).ConfigureAwait(false));
                }
                if(request.Method=="readRows"){
                    var rowsRequest=request.Read<TableRowsRequest>();
                    if(rowsRequest is null||string.IsNullOrWhiteSpace(rowsRequest.Database)||string.IsNullOrWhiteSpace(rowsRequest.Table)){
                        throw new ManagementException("InvalidRequest","readRows には params.database と params.table が必要です。");
                    }
                    return new IdeBridgeResponse(request.Id,true,await operations.ReadRowsAsync(rowsRequest,cancellation).ConfigureAwait(false));
                }
                if(request.Method=="commitRows"){
                    var batch=request.Read<TableRowBatch>();
                    if(batch is null||string.IsNullOrWhiteSpace(batch.Database)||batch.Changes is null){
                        throw new ManagementException("InvalidRequest","commitRows には params.database と params.changes が必要です。");
                    }
                    return new IdeBridgeResponse(request.Id,true,await operations.CommitRowsAsync(batch,cancellation).ConfigureAwait(false));
                }
                if(request.Method is "schemas" or "objects" or "functions" or "objectDetails"){
                    var catalogRequest=request.Read<CatalogRequest>();
                    if(catalogRequest is null||string.IsNullOrWhiteSpace(catalogRequest.DatabaseId)){
                        throw new ManagementException("InvalidRequest",request.Method+" には params.databaseId が必要です。");
                    }
                    if(request.Method=="schemas"){
                        return new IdeBridgeResponse(request.Id,true,await operations.SchemasAsync(catalogRequest,cancellation).ConfigureAwait(false));
                    }
                    if(request.Method=="objects"){
                        return new IdeBridgeResponse(request.Id,true,await operations.ObjectsAsync(catalogRequest,cancellation).ConfigureAwait(false));
                    }
                    if(request.Method=="functions"){
                        return new IdeBridgeResponse(request.Id,true,await operations.FunctionsAsync(catalogRequest,cancellation).ConfigureAwait(false));
                    }
                    return new IdeBridgeResponse(request.Id,true,await operations.GetObjectDetailsAsync(catalogRequest,cancellation).ConfigureAwait(false));
                }
                var definitionParams=request.Read<IdeBridgeDefinitionParams>();
                if(string.IsNullOrWhiteSpace(definitionParams?.Id)){
                    throw new ManagementException("InvalidRequest","definition には params.id が必要です。");
                }
                return new IdeBridgeResponse(request.Id,true,await operations.GetDefinitionAsync(definitionParams.Id,cancellation).ConfigureAwait(false));
            },cancellation).ConfigureAwait(false);
        }
        return new(request.Id,false,ErrorCode:"Unsupported",Message:"未対応の要求です: "+request.Method);
    }
    /// <summary>行を取り込んでいる間だけある。判断を渡せば伝え、今の状況を返す。</summary>
    private static volatile Func<ImportDecision?,ExternalTransferStatus>? activeImport;
    private sealed record IdeImportDecision(ImportDecision Decision);
    private static IdeBridgeResponse ControlImport(IdeBridgeRequest request){
        var import=activeImport;
        if(request.Method=="externalImportStatus"){return new(request.Id,true,import?.Invoke(null));}
        var decision=request.Read<IdeImportDecision>()??throw new ManagementException("InvalidRequest","params.decision を指定してください。");
        if(import is null){throw new ManagementException("Conflict","取り込みは動いていません。");}
        return new(request.Id,true,import(decision.Decision));
    }
    private sealed record IdeSchemaRequest(ExternalConnectionRequest Connection,string SourceDatabase,string? PreviewToken,bool IncludeRows=false);
    private sealed record IdeStoreStatus(bool Exists,bool Running,int? ProcessId,int? Generation);
    private static IdeStoreStatus ReadStoreStatus(string root,int? generation){
        var connection=LocalManagerConnection.Read(root);
        return new(Directory.Exists(root)&&!ManagementStore.CanInitialize(root),connection is not null,connection?.Pid,generation);
    }
    private static async Task<object> RunSolutionOperationAsync(IdeBridgeRequest request,DevelopmentProjects projects,Action<string> progress,CancellationToken cancellation){
        var generations=new SolutionGenerations(projects.Root);
        var confirmed=request.Params is{} parameters&&parameters.TryGetProperty("confirmed",out var answer)&&answer.ValueKind==JsonValueKind.True;
        switch(request.Method){
            case "previewRelease":
                progress("Release 構成でビルドしています。");
                await SolutionCommands.BuildAsync(projects,"Release",cancellation).ConfigureAwait(false);
                return (await SolutionCommands.RunServerAsync(projects,"Release","preview",null,null,progress,cancellation).ConfigureAwait(false)).Plan!;
            case "createMigrations":
                progress("Release 構成でビルドしています。");
                await SolutionCommands.BuildAsync(projects,"Release",cancellation).ConfigureAwait(false);
                try{await SolutionCommands.RunServerAsync(projects,"Release","preview",null,null,progress,cancellation).ConfigureAwait(false);}
                catch(MigrationRequiredException required){return MigrationSource.Create(projects,required.Drafts);}
                return Array.Empty<string>();
            case "applyRelease":
                var approval=request.Params?.GetProperty("approval").GetString();
                if(string.IsNullOrWhiteSpace(approval)){throw new ManagementException("ApprovalRequired","変更内容を確認してから公開してください。");}
                return await SolutionCommands.RunServerAsync(projects,"Release","apply",approval,null,progress,cancellation).ConfigureAwait(false);
            case "cloneDevelopment" when confirmed:return await SolutionCommands.CloneAsync(projects,progress,cancellation).ConfigureAwait(false);
            case "resetDevelopment" when confirmed:
                SolutionCommands.ResetDevelopment(projects);
                break;
            case "startProduction":
                await ProductionProcess.StartAsync(generations.PathOf(generations.Current??throw new ManagementException("NotFound","運用用の版がまだありません。")),[],null,cancellation).ConfigureAwait(false);
                break;
            case "stopProduction" when confirmed:
                await ProductionProcess.StopAsync(generations.StoreOf(generations.Current??throw new ManagementException("NotFound","運用用の版がまだありません。")),cancellation).ConfigureAwait(false);
                break;
            case "generations":return GenerationFiles.List(generations);
            case "restoreGeneration" when confirmed:
                // current は、確認画面に出した現行の版。確認の後に変わっていたら戻さない。
                return await GenerationFiles.RestoreAsync(projects,request.Params!.Value.GetProperty("generation").GetInt32(),
                    request.Params.Value.GetProperty("current").GetInt32(),progress,cancellation).ConfigureAwait(false);
            case "previewSchemaBuffers":
                return await SchemaRelations.PreviewAsync(projects,request.Read<SchemaBufferRequest>()
                    ??throw new ManagementException("InvalidRequest","ソースの内容が必要です。"),cancellation).ConfigureAwait(false);
            case "schemaDiagram":return await SchemaRelations.ReadAsync(projects,cancellation).ConfigureAwait(false);
            case "editSchemaDiagram":
                return await SchemaRelations.EditAsync(projects,request.Read<SchemaDiagramEdit>()
                    ??throw new ManagementException("InvalidRequest","関係図の変更を指定してください。"),cancellation).ConfigureAwait(false);
            case "applicationStatus":break;
            case "discardInterruptedImport" when confirmed:InterruptedImport.Discard(projects);break;
            default:throw new ManagementException("ConfirmationRequired","この操作には確認が必要です。");
        }
        var current=generations.Current;
        return new{database=projects.Name,candidate=generations.Candidate,emptySchema=IsEmptySchema(projects),interruptedImport=InterruptedImport.Find(projects),development=ReadStoreStatus(projects.DevelopmentStore,null),
            production=current is{} number?ReadStoreStatus(generations.StoreOf(number),number):null};
    }
    // 取り込めるのは、テンプレートの空の構成 (EmptyDatabase.cs と Schema.cs だけ) のまま変えていないソリューションだけ。
    internal static bool IsEmptySchema(DevelopmentProjects projects){
        var schema=projects.SchemaDirectory;
        var path=Path.Combine(schema,"EmptyDatabase.cs");
        if(Directory.GetFiles(schema,"*.cs").Length!=2||!File.Exists(path)||!File.Exists(Path.Combine(schema,"Schema.cs"))){return false;}
        // Visual Studio は、テンプレートから作ったファイルの空白と名前空間の書き方を、利用者の設定に整え直す。
        var text=string.Concat(File.ReadAllText(path).Where(letter=>!char.IsWhiteSpace(letter)));
        // Schema.cs に表を書き始めたソリューションは、取り込みで上書きしない。
        if(HasDeclaredRow(File.ReadAllText(Path.Combine(schema,"Schema.cs")))){return false;}
        var scope="namespace"+projects.Name+".Schema";
        const string type="publicsealedpartialclassApplicationDatabase(Seamless.Database.DatabaseContainerOptionsoptions):Seamless.Database.DatabaseContainer(options);";
        return text==scope+";"+type||text==scope+"{"+type+"}";
    }
    // 表・ビュー用の行の型は struct で書く。テンプレートの空の Schema.cs には struct がない。
    private static bool HasDeclaredRow(string text)=>Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(text).GetRoot().DescendantNodes()
        .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.StructDeclarationSyntax>().Any();
    private static async Task<IdeBridgeResponse> ConnectExternalAsync(IdeBridgeRequest request,CancellationToken token){
        var connection=request.Read<ExternalConnectionRequest>();
        if(connection is null||connection.SavePassword){throw new ManagementException("InvalidRequest","接続を指定してください。");}
        return new(request.Id,true,await new ExternalTransferService(null,null,new WindowsCredentialStore()).ConnectAsync(connection,token).ConfigureAwait(false));
    }
    private static async Task<IdeBridgeResponse> ImportIdeSchemaAsync(IdeBridgeRequest request,string root,Action<string> progress,CancellationToken token){
        var transfer=new ExternalTransferService(null,null,new WindowsCredentialStore());
        var input=request.Read<IdeSchemaRequest>();
        if(input?.Connection is null||input.Connection.SavePassword){throw new ManagementException("InvalidRequest","接続を指定してください。");}
        var projects=DevelopmentProjects.Read(root)??throw new ManagementException("InvalidRequest","4 プロジェクトのソリューションが必要です。");
        var name=projects.Name;
        var schema=projects.SchemaDirectory;
        var destination=Path.Combine(schema,"Imported.cs");
        void CheckEmpty(){
            SourceWorkspace.CheckLinks(destination);
            SourceWorkspace.CheckLinks(Path.Combine(schema,"EmptyDatabase.cs"));
            if(!IsEmptySchema(projects)){throw new ManagementException("Conflict","取り込み先は、作ったばかりの空の構成でなければなりません。表の定義をまだ書いていないソリューションを開いてください。");}
        }
        CheckEmpty();
        var (preview,source)=await transfer.PrepareIdeSchemaAsync(new(input.Connection,input.SourceDatabase,name),token).ConfigureAwait(false);
        if(request.Method=="previewSchema"){return new(request.Id,true,preview);}
        if(preview.Token!=input.PreviewToken){throw new ManagementException("Conflict","確かめた後に元の DB の形が変わりました。取り込む内容をもう一度確かめてください。");}
        CheckEmpty();
        var temp=destination+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            await File.WriteAllTextAsync(temp,source,token).ConfigureAwait(false);
            if(!input.IncludeRows){File.Move(temp,destination);}
            else{
                var target=projects.DevelopmentStore;
                SourceWorkspace.CheckLinks(target);
                using var running=InterruptedImport.Lock(projects);
                if(Directory.Exists(target)||File.Exists(target)||new SolutionGenerations(root).Current is not null){throw new ManagementException("Conflict","行を入れる場所に、もう DB があります。行を取り込めるのは、まだ DB を作っていないソリューションだけです。");}
                var id=Guid.NewGuid();
                var stage=Path.Combine(root,".seamless","import-"+id.ToString("N"));
                using(var store=ManagementStore.Initialize(stage,"local-owner",Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))))
                using(var service=new ManagementService(store,null,startAuditWorker:false)){
                    File.WriteAllText(Path.Combine(stage,"README.txt"),
                        "SeamlessDB の外部 DB 取込領域です。取込の間だけ使います。取込が終わったか失敗したことを確認した後は、このフォルダー全体を削除できます。");
                    var importer=new ExternalTransferService(service,null,new WindowsCredentialStore());
                    var owner=LocalOwnerIdentity.Capture().Account();
                    // 途中で止めて、そこまでの行を取り込めるようにする。
                    var status=importer.Start(owner,new ExternalImportRequest(new(input.Connection,input.SourceDatabase,name),preview.Token,null,false,id){AllowPartialImport=true});
                    using var cancel=token.Register(()=>importer.Cancel(owner,id));
                    var reported="";
                    activeImport=decision=>{
                        if(decision is{} chosen){importer.Decide(owner,new(id,chosen));}
                        return importer.Status(id);
                    };
                    try{
                        while(status.State=="Running"){
                            var state=status.Table is null?"取り込みを準備しています。":status.Table+" を取り込んでいます（全体 "+status.Rows+"/"+status.TotalRows+" 行）。";
                            if(state!=reported){progress(reported=state);}
                            await Task.Delay(100,CancellationToken.None).ConfigureAwait(false);
                            status=importer.Status(id);
                        }
                    }finally{activeImport=null;}
                    if(status.State!="Succeeded"){throw new ManagementException(status.State,status.Error is{} reason?"行を取り込めませんでした: "+reason:"行の取り込みを途中で止めました。");}
                    var published=store.DatabaseDefinition(name);
                    if(status.Report?.DisabledForeignKeys.Length>0){
                        // 外部キーを無効にして取り込むと定義が変わるので、公開した定義を書き出す。
                        await File.WriteAllTextAsync(temp,source[..(source.IndexOf('\n')+1)]+published.Definition.Source.Files.Single().Text,token).ConfigureAwait(false);
                    }else if(!source.EndsWith(published.Definition.Source.Files.Single().Text,StringComparison.Ordinal)){
                        throw new ManagementException("Conflict","取り込んだ DB の定義が、確かめた内容と違います。取り込む内容をもう一度確かめてください。");
                    }
                }
                CheckEmpty();
                token.ThrowIfCancellationRequested();
                File.Move(temp,destination);
                try{await SolutionCommands.PlaceImportAsync(projects,stage,progress,token).ConfigureAwait(false);}
                catch(Exception error){
                    File.Delete(destination);
                    if(error is ManagementException){throw new ManagementException("PlacementFailed","取り込んだ DB を運用用と開発用に置けませんでした。取り込み前の状態に戻しました。"+Environment.NewLine+error.Message);}
                    throw;
                }finally{await WorkFolder.RemoveAsync(stage).ConfigureAwait(false);}
            }
        }finally{File.Delete(temp);}
        return new(request.Id,true,new{file="Imported.cs"});
    }
    private static string OpenedFolder(string? solutionArg){
        if(string.IsNullOrWhiteSpace(solutionArg)){
            throw new ManagementException("SolutionRequired","DB操作には対象の開発ソリューションを開く必要があります。");
        }
        var solution=Path.GetFullPath(solutionArg);
        if(!Directory.Exists(solution)){
            throw new ManagementException("NotFound","指定されたソリューションフォルダーが見つかりません。");
        }
        return solution;
    }
    private static (string SolutionRoot,string ServerRoot) ResolveIdeBridgeSolution(string? solutionArg,string? rootArg){
        var solution=OpenedFolder(solutionArg);
        var isLegacyLayout=File.Exists(Path.Combine(solution,"Server","Seamless.Database.targets"));
        if(DevelopmentProjects.Read(solution) is null&&!isLegacyLayout){
            throw new ManagementException("InvalidRequest","SeamlessDBの開発ソリューションを指定してください。");
        }
        var serverRoot=string.IsNullOrWhiteSpace(rootArg)?Path.Combine(solution,".seamless","test"):Path.GetFullPath(rootArg,solution);
        return(solution,serverRoot);
    }
    private static LocalManagerConnection? ReadValidatedLocalConnection(string serverRoot){
        SourceWorkspace.CheckLinks(Path.Combine(serverRoot,LocalServerConnection.FileName));
        SourceWorkspace.CheckLinks(Path.Combine(serverRoot,LocalManagerConnection.FileName));
        var local=LocalManagerConnection.Read(serverRoot);
        if(local is not null){return local;}
        var endpoint=LocalServerConnection.Read(serverRoot);
        if(endpoint is null){return null;}
        if(endpoint.PipeName is null){throw new ManagementException("Unavailable","管理パイプが見つかりません。");}
        return new(endpoint.InstanceId,endpoint.PipeName,endpoint.Pid,endpoint.CreationUtc){UnixPipePath=endpoint.UnixPipePath};
    }
    /// <summary>運用用の保存先は、その版の Server だけが開く。今の道具で開くと、形を書き換えることがある。</summary>
    private static void RequireOpenable(string? target){
        if(target is "production"){throw new ManagementException("Stopped","運用用の Server は停止しています。起動してから操作してください。");}
    }
    /// <summary>ビューや関数の C# の本文は、その DB の Server にだけ入っている。止まっている DB をこの道具で開いても、書き出せない。</summary>
    private static ManagementClient Exporting(IManagementOperations operations)=>
        operations as ManagementClient??throw new ManagementException("Stopped","開発用の Server は停止しています。書き出すには、先に開発用を起動してください。");
    /// <summary>稼働中は既存Serverへパイプ接続し、停止中で管理領域が存在するときだけ一時的に管理ホストを開く(D8)。</summary>
    private static async Task<T> WithIdeOperationsAsync<T>(string serverRoot,string? target,Func<IManagementOperations,Task<T>> action,CancellationToken cancellation){
        var endpoint=ReadValidatedLocalConnection(serverRoot);
        if(endpoint is not null){
            var pipe=endpoint.GetPipeEndpoint()??throw new ManagementException("Unavailable","ローカル所有者の接続パイプが利用できません。");
            using var client=ManagementClient.ForLocalPipe(pipe);
            return await action(client).ConfigureAwait(false);
        }
        RequireOpenable(target);
        if(!Directory.Exists(serverRoot)||ManagementStore.CanInitialize(serverRoot)){
            throw new ManagementException("NotFound","対象のローカルServerが起動しておらず、管理領域も見つかりません。");
        }
        try{return await StoppedStore.UseAsync(serverRoot,action,cancellation).ConfigureAwait(false);}
        catch(IOException)when(ReadValidatedLocalConnection(serverRoot) is not null){
            // 開くのを待つ間に Server が起動した。そちらへつなぐ。
            return await WithIdeOperationsAsync(serverRoot,target,action,cancellation).ConfigureAwait(false);
        }
    }
}
