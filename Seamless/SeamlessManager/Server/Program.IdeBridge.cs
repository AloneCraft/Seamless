using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
namespace Seamless.Management.Server;
public static partial class Program{
    private const int IdeBridgeProtocolVersion=1;
    private sealed record IdeBridgeRequest(string? Id,string? Method,JsonElement? Params);
    private sealed record IdeBridgeResponse(string? Id,bool Ok,object? Result=null,string? ErrorCode=null,string? Message=null);
    private sealed record IdeBridgePingResult(int ProtocolVersion,string Platform,int ProcessId);
    private sealed record IdeBridgeStatusResult(string SolutionRoot,string ServerRoot,bool Running,bool HasStore,int? ProcessId,Guid? InstanceId,string? PipeName);
    private sealed record IdeBridgeDefinitionParams(string? Id);
    private sealed record IdeBridgeExportParams(DatabaseExportRequest? Request,string? PreviewToken,bool ConfirmOmissions=false,string? OutputPath=null);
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
        while(await Console.In.ReadLineAsync().ConfigureAwait(false) is{} line){
            if(string.IsNullOrWhiteSpace(line)){continue;}
            IdeBridgeResponse response;
            string? requestId=null;
            try{
                var request=JsonSerializer.Deserialize<IdeBridgeRequest>(line,ManagementJson.Options);
                if(request is null||string.IsNullOrWhiteSpace(request.Method)){
                    response=new(null,false,ErrorCode:"InvalidRequest",Message:"要求JSONにmethodが必要です。");
                }else{
                    requestId=request.Id;
                    response=await DispatchIdeBridgeRequestAsync(request,solutionArg,rootArg,CancellationToken.None).ConfigureAwait(false);
                }
            }catch(ManagementException error){
                response=new(requestId,false,ErrorCode:error.Code,Message:error.Message);
            }catch(JsonException error){
                response=new(requestId,false,ErrorCode:"InvalidRequest",Message:"要求JSONを解析できません: "+error.Message);
            }catch(Exception error){
                response=new(requestId,false,ErrorCode:"Error",Message:error.Message);
            }
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(response,ManagementJson.Options)).ConfigureAwait(false);
            await Console.Out.FlushAsync().ConfigureAwait(false);
        }
        return 0;
    }
    private static async Task<IdeBridgeResponse> DispatchIdeBridgeRequestAsync(IdeBridgeRequest request,string? solutionArg,string? rootArg,CancellationToken cancellation){
        if(request.Method=="ping"){
            return new(request.Id,true,new IdeBridgePingResult(IdeBridgeProtocolVersion,RuntimeInformation.OSDescription,Environment.ProcessId));
        }
        var (solutionRoot,serverRoot)=ResolveIdeBridgeSolution(solutionArg,rootArg);
        if(request.Method=="pendingRestores"){return new(request.Id,true,IdeRestore.Pending(solutionRoot,serverRoot));}
        if(request.Method=="prepareRestore"&&request.Params is{} restore){
            return new(request.Id,true,IdeRestore.Prepare(solutionRoot,restore.GetProperty("backup").GetString()!,restore.GetProperty("trustedKey").GetString()!,cancellation));
        }
        if(request.Method=="reviewRestore"&&request.Params is{} review){
            return new(request.Id,true,new{folder=IdeRestore.Review(solutionRoot,review.GetProperty("id").GetGuid())});
        }
        if(request.Method=="switchRestore"&&request.Params is{} change&&change.GetProperty("confirmed").GetBoolean()){
            return new(request.Id,true,new{folder=IdeRestore.Switch(solutionRoot,serverRoot,change.GetProperty("id").GetGuid())});
        }
        if(request.Method is "externalConnect" or "previewSchema" or "importSchema"){
            try{
                return await ImportIdeSchemaAsync(request,solutionRoot,cancellation).ConfigureAwait(false);
            }catch(OperationCanceledException){throw;}
            catch(ManagementException error){
                return new(request.Id,false,ErrorCode:error.Code,Message:"接続設定、取込先の空の構成、下見の内容を確認してください。");
            }catch(Exception){
                return new(request.Id,false,ErrorCode:"ImportFailed",Message:"SQL Server への接続またはスキーマの取込に失敗しました。");
            }
        }
        if(request.Method=="status"){
            var endpoint=ReadValidatedLocalConnection(serverRoot);
            var hasStore=Directory.Exists(serverRoot)&&!ManagementStore.CanInitialize(serverRoot);
            if(endpoint is null){
                return new(request.Id,true,new IdeBridgeStatusResult(solutionRoot,serverRoot,false,hasStore,null,null,null));
            }
            return new(request.Id,true,new IdeBridgeStatusResult(solutionRoot,serverRoot,true,hasStore,endpoint.Pid,endpoint.InstanceId,endpoint.PipeName));
        }
        if(request.Method is "info" or "databases" or "definition" or "schemas" or "objects" or "functions" or "objectDetails" or "readRows" or "commitRows" or "backups" or "createBackup" or "backupRecoveryKey" or "executeAdHocQuery" or "executeObject" or "executeFunction" or "apply" or "operation" or "operationProgress" or "serverHealth" or "previewExport" or "export"){
            return await WithIdeOperationsAsync(serverRoot,async operations=>{
                if(request.Method=="info"){
                    return new IdeBridgeResponse(request.Id,true,await operations.InfoAsync(cancellation).ConfigureAwait(false));
                }
                if(request.Method=="databases"){
                    return new IdeBridgeResponse(request.Id,true,await operations.DatabasesAsync(cancellationToken:cancellation).ConfigureAwait(false));
                }
                if(request.Method=="previewExport"){
                    var exportRequest=request.Params.HasValue?request.Params.Value.Deserialize<DatabaseExportRequest>(ManagementJson.Options):null;
                    if(exportRequest is null||string.IsNullOrWhiteSpace(exportRequest.Database)||string.IsNullOrWhiteSpace(exportRequest.DefinitionId)){
                        throw new ManagementException("InvalidRequest","previewExport には params.database と params.definitionId が必要です。");
                    }
                    var preview=operations switch{
                        ManagementClient local=>await local.CallAsync<DatabaseExportPreview>("previewExport","",exportRequest,cancellation).ConfigureAwait(false),
                        IManagementExportOperations exports=>await exports.PreviewExportAsync(exportRequest,cancellation).ConfigureAwait(false),
                        _=>throw new ManagementException("Unsupported","この接続は外部DBエクスポートのプレビューに対応していません。")
                    };
                    return new IdeBridgeResponse(request.Id,true,preview);
                }
                if(request.Method=="export"){
                    if(operations is not IManagementExportOperations exports){
                        throw new ManagementException("Unsupported","この接続は外部DBエクスポートに対応していません。");
                    }
                    var exportParams=request.Params.HasValue?request.Params.Value.Deserialize<IdeBridgeExportParams>(ManagementJson.Options):null;
                    if(exportParams?.Request is null||string.IsNullOrWhiteSpace(exportParams.PreviewToken)){
                        throw new ManagementException("InvalidRequest","export には params.request と params.previewToken が必要です。");
                    }
                    var exported=await exports.ExportAsync(exportParams.Request,exportParams.PreviewToken,exportParams.ConfirmOmissions,cancellation).ConfigureAwait(false);
                    string? writtenPath=null;
                    if(exported.Script is not null){
                        await using(exported.Script){
                            if(!string.IsNullOrWhiteSpace(exportParams.OutputPath)){
                                writtenPath=Path.GetFullPath(exportParams.OutputPath);
                                Directory.CreateDirectory(Path.GetDirectoryName(writtenPath)!);
                                await using var output=File.Create(writtenPath);
                                await exported.Script.CopyToAsync(output,cancellation).ConfigureAwait(false);
                            }
                        }
                    }
                    return new IdeBridgeResponse(request.Id,true,new{rows=exported.Rows,scriptPath=writtenPath});
                }
                if(request.Method=="serverHealth"){
                    return new IdeBridgeResponse(request.Id,true,await operations.ServerHealthAsync(cancellation).ConfigureAwait(false));
                }
                if(request.Method=="backupRecoveryKey"){
                    return new IdeBridgeResponse(request.Id,true,await operations.ExportDatabaseBackupRecoveryKeyAsync(cancellation).ConfigureAwait(false));
                }
                if(request.Method=="apply"){
                    var applyRequest=request.Params.HasValue?request.Params.Value.Deserialize<ApplyRequest>(ManagementJson.Options):null;
                    if(applyRequest is null||string.IsNullOrWhiteSpace(applyRequest.Id)||applyRequest.OperationId==Guid.Empty){
                        throw new ManagementException("InvalidRequest","apply には params.id と params.operationId が必要です。");
                    }
                    return new IdeBridgeResponse(request.Id,true,await operations.ApplyAsync(applyRequest,cancellation).ConfigureAwait(false));
                }
                if(request.Method is "operation" or "operationProgress"){
                    var opParams=request.Params.HasValue?request.Params.Value.Deserialize<IdeBridgeDefinitionParams>(ManagementJson.Options):null;
                    if(!Guid.TryParse(opParams?.Id,out var operationId)||operationId==Guid.Empty){
                        throw new ManagementException("InvalidRequest",request.Method+" には params.id (GUID) が必要です。");
                    }
                    if(request.Method=="operation"){
                        return new IdeBridgeResponse(request.Id,true,await operations.GetOperationAsync(operationId,cancellation).ConfigureAwait(false));
                    }
                    return new IdeBridgeResponse(request.Id,true,await operations.ReadOperationProgressAsync(operationId,cancellation).ConfigureAwait(false));
                }
                if(request.Method=="executeAdHocQuery"){
                    var queryRequest=request.Params.HasValue?request.Params.Value.Deserialize<AdHocQueryRequest>(ManagementJson.Options):null;
                    if(queryRequest is null||string.IsNullOrWhiteSpace(queryRequest.Database)||queryRequest.Code is null){
                        throw new ManagementException("InvalidRequest","executeAdHocQuery には params.database と params.code が必要です。");
                    }
                    return new IdeBridgeResponse(request.Id,true,await operations.ExecuteAdHocQueryAsync(queryRequest,cancellation).ConfigureAwait(false));
                }
                if(request.Method=="executeObject"){
                    var objectRequest=request.Params.HasValue?request.Params.Value.Deserialize<ObjectExecutionRequest>(ManagementJson.Options):null;
                    if(objectRequest is null||string.IsNullOrWhiteSpace(objectRequest.Database)){
                        throw new ManagementException("InvalidRequest","executeObject には params.database が必要です。");
                    }
                    return new IdeBridgeResponse(request.Id,true,await operations.ExecuteObjectAsync(objectRequest,cancellation).ConfigureAwait(false));
                }
                if(request.Method=="executeFunction"){
                    var functionRequest=request.Params.HasValue?request.Params.Value.Deserialize<FunctionExecutionRequest>(ManagementJson.Options):null;
                    if(functionRequest is null||functionRequest.Target is null){
                        throw new ManagementException("InvalidRequest","executeFunction には params.target が必要です。");
                    }
                    return new IdeBridgeResponse(request.Id,true,await operations.ExecuteFunctionAsync(functionRequest,cancellation).ConfigureAwait(false));
                }
                if(request.Method=="backups"){
                    var backupParams=request.Params.HasValue?request.Params.Value.Deserialize<IdeBridgeDefinitionParams>(ManagementJson.Options):null;
                    if(string.IsNullOrWhiteSpace(backupParams?.Id)){
                        throw new ManagementException("InvalidRequest","backups には params.id (definitionId) が必要です。");
                    }
                    return new IdeBridgeResponse(request.Id,true,await operations.DatabaseBackupsAsync(backupParams.Id,cancellation).ConfigureAwait(false));
                }
                if(request.Method=="createBackup"){
                    var backupRequest=request.Params.HasValue?request.Params.Value.Deserialize<CreateDatabaseBackupRequest>(ManagementJson.Options):null;
                    if(backupRequest is null||string.IsNullOrWhiteSpace(backupRequest.DefinitionId)||backupRequest.OperationId==Guid.Empty){
                        throw new ManagementException("InvalidRequest","createBackup には params.definitionId と params.operationId が必要です。");
                    }
                    return new IdeBridgeResponse(request.Id,true,await operations.CreateDatabaseBackupAsync(backupRequest,cancellation).ConfigureAwait(false));
                }
                if(request.Method=="readRows"){
                    var rowsRequest=request.Params.HasValue?request.Params.Value.Deserialize<TableRowsRequest>(ManagementJson.Options):null;
                    if(rowsRequest is null||string.IsNullOrWhiteSpace(rowsRequest.Database)||string.IsNullOrWhiteSpace(rowsRequest.Table)){
                        throw new ManagementException("InvalidRequest","readRows には params.database と params.table が必要です。");
                    }
                    return new IdeBridgeResponse(request.Id,true,await operations.ReadRowsAsync(rowsRequest,cancellation).ConfigureAwait(false));
                }
                if(request.Method=="commitRows"){
                    var batch=request.Params.HasValue?request.Params.Value.Deserialize<TableRowBatch>(ManagementJson.Options):null;
                    if(batch is null||string.IsNullOrWhiteSpace(batch.Database)||batch.Changes is null){
                        throw new ManagementException("InvalidRequest","commitRows には params.database と params.changes が必要です。");
                    }
                    return new IdeBridgeResponse(request.Id,true,await operations.CommitRowsAsync(batch,cancellation).ConfigureAwait(false));
                }
                if(request.Method is "schemas" or "objects" or "functions" or "objectDetails"){
                    var catalogRequest=request.Params.HasValue?request.Params.Value.Deserialize<CatalogRequest>(ManagementJson.Options):null;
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
                var definitionParams=request.Params.HasValue?request.Params.Value.Deserialize<IdeBridgeDefinitionParams>(ManagementJson.Options):null;
                if(string.IsNullOrWhiteSpace(definitionParams?.Id)){
                    throw new ManagementException("InvalidRequest","definition には params.id が必要です。");
                }
                return new IdeBridgeResponse(request.Id,true,await operations.GetDefinitionAsync(definitionParams.Id,cancellation).ConfigureAwait(false));
            },cancellation).ConfigureAwait(false);
        }
        return new(request.Id,false,ErrorCode:"Unsupported",Message:"未対応の要求です: "+request.Method);
    }
    private sealed record IdeSchemaRequest(ExternalConnectionRequest Connection,string SourceDatabase,string? PreviewToken,bool IncludeRows=false);
    private static async Task<IdeBridgeResponse> ImportIdeSchemaAsync(IdeBridgeRequest request,string root,CancellationToken token){
        var transfer=new ExternalTransferService(null,null,new WindowsCredentialStore());
        if(request.Method=="externalConnect"){
            var connection=request.Params?.Deserialize<ExternalConnectionRequest>(ManagementJson.Options);
            if(connection is null||connection.SavePassword){throw new ManagementException("InvalidRequest","接続を指定してください。");}
            return new(request.Id,true,await transfer.ConnectAsync(connection,token).ConfigureAwait(false));
        }
        var input=request.Params?.Deserialize<IdeSchemaRequest>(ManagementJson.Options);
        if(input?.Connection is null||input.Connection.SavePassword){throw new ManagementException("InvalidRequest","接続を指定してください。");}
        var name=Path.GetFileNameWithoutExtension(Directory.GetFiles(root,"*.slnx").Single());
        var schema=Path.Combine(root,name+".Schema");
        var destination=Path.Combine(schema,"Imported.cs");
        void CheckEmpty(){
            SourceWorkspace.CheckLinks(destination);
            var path=Path.Combine(schema,"EmptyDatabase.cs");
            SourceWorkspace.CheckLinks(path);
            var expected="namespace "+name+".Schema;\npublic sealed partial class ApplicationDatabase(Seamless.Database.DatabaseContainerOptions options):Seamless.Database.DatabaseContainer(options);";
            if(Directory.GetFiles(schema,"*.cs").Length!=2||!File.Exists(path)||File.Exists(destination)
                ||!File.Exists(Path.Combine(schema,"Schema.cs"))||File.ReadAllText(path).ReplaceLineEndings("\n").Trim()!=expected){
                throw new ManagementException("Conflict","空の構成が必要です。");
            }
        }
        CheckEmpty();
        var (preview,source)=await transfer.PrepareIdeSchemaAsync(new(input.Connection,input.SourceDatabase,name),token).ConfigureAwait(false);
        if(request.Method=="previewSchema"){return new(request.Id,true,preview);}
        if(preview.Token!=input.PreviewToken){throw new ManagementException("Conflict","再確認が必要です。");}
        CheckEmpty();
        var temp=destination+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            await File.WriteAllTextAsync(temp,source,token).ConfigureAwait(false);
            if(!input.IncludeRows){File.Move(temp,destination);}
            else{
                var target=Path.Combine(root,".seamless","test");
                SourceWorkspace.CheckLinks(target);
                if(Directory.Exists(target)||File.Exists(target)){throw new ManagementException("Conflict","管理領域が既にあります。");}
                var id=Guid.NewGuid();
                var stage=Path.Combine(root,".seamless","import-"+id.ToString("N"));
                var marker=Path.Combine(schema,"Imported.assembly");
                string assembly;
                using(var store=ManagementStore.Initialize(stage,"local-owner",Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))))
                using(var service=new ManagementService(store,null,startAuditWorker:false)){
                    File.WriteAllText(Path.Combine(stage,"README.txt"),
                        "SeamlessDB の外部 DB 取込領域です。test に移動済みの場合は使用中のデータを含むため削除禁止です。import- で始まる作業フォルダーは、取込の終了と失敗を確認し、必要なデータを保管した後に限りフォルダー全体を削除できます。");
                    var importer=new ExternalTransferService(service,null,new WindowsCredentialStore());
                    var owner=LocalOwnerIdentity.Capture().Account();
                    var status=importer.Start(owner,new(new(input.Connection,input.SourceDatabase,name),preview.Token,null,false,id));
                    using var cancel=token.Register(()=>importer.Cancel(owner,id));
                    while(status.State=="Running"){
                        await Task.Delay(100,CancellationToken.None).ConfigureAwait(false);
                        status=importer.Status(id);
                    }
                    if(status.State!="Succeeded"){throw new ManagementException(status.State,"行の取込が完了しませんでした。");}
                    var published=store.DatabaseDefinition(name);
                    var module=Path.Combine(ManagementPlacement.GenerationPath(stage,published.StoragePath),"module.dll");
                    var identity=System.Reflection.AssemblyName.GetAssemblyName(module);
                    assembly="Seamless.Managed_"+published.Definition.Source.Hash()[..24];
                    if(identity.Name!=assembly||identity.Version!=new Version(0,0,0,0)){
                        throw new InvalidDataException("取込版のアセンブリを確認できません。");
                    }
                    if(!source.EndsWith(published.Definition.Source.Files.Single().Text,StringComparison.Ordinal)){
                        throw new ManagementException("Conflict","公開版と下見の定義が一致しません。");
                    }
                }
                CheckEmpty();
                token.ThrowIfCancellationRequested();
                using(var file=new FileStream(marker,FileMode.CreateNew,FileAccess.Write)){file.Write(System.Text.Encoding.UTF8.GetBytes(assembly));}
                try{
                    Directory.Move(stage,target);
                    try{File.Move(temp,destination);}
                    catch{Directory.Move(target,stage);throw;}
                }catch{File.Delete(marker);throw;}
            }
        }finally{File.Delete(temp);}
        return new(request.Id,true,new{file="Imported.cs"});
    }
    private static (string SolutionRoot,string ServerRoot) ResolveIdeBridgeSolution(string? solutionArg,string? rootArg){
        if(string.IsNullOrWhiteSpace(solutionArg)){
            throw new ManagementException("SolutionRequired","DB操作には対象の開発ソリューションを開く必要があります。");
        }
        var solution=Path.GetFullPath(solutionArg);
        if(!Directory.Exists(solution)){
            throw new ManagementException("NotFound","指定されたソリューションフォルダーが見つかりません。");
        }
        var isNewLayout=File.Exists(Path.Combine(solution,"Schema","Schema.csproj"))||File.Exists(Path.Combine(solution,"SeamlessDbApp.Schema","SeamlessDbApp.Schema.csproj"))||
            Directory.EnumerateFiles(solution,"*.slnx").Any(file=>{
                var name=Path.GetFileNameWithoutExtension(file);
                return name.Length>0&&new[]{"Schema","Server","Client","Migration"}.All(role=>{
                    var project=name+"."+role;
                    return File.Exists(Path.Combine(solution,project,project+".csproj"));
                });
            });
        var isLegacyLayout=File.Exists(Path.Combine(solution,"Server","Seamless.Database.targets"));
        if(!isNewLayout&&!isLegacyLayout){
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
    /// <summary>稼働中は既存Serverへパイプ接続し、停止中で管理領域が存在するときだけ一時的に管理ホストを開く(D8)。</summary>
    private static async Task<T> WithIdeOperationsAsync<T>(string serverRoot,Func<IManagementOperations,Task<T>> action,CancellationToken cancellation){
        var endpoint=ReadValidatedLocalConnection(serverRoot);
        if(endpoint is not null){
            var pipe=endpoint.GetPipeEndpoint()??throw new ManagementException("Unavailable","ローカル所有者の接続パイプが利用できません。");
            using var client=ManagementClient.ForLocalPipe(pipe);
            return await action(client).ConfigureAwait(false);
        }
        if(!Directory.Exists(serverRoot)||ManagementStore.CanInitialize(serverRoot)){
            throw new ManagementException("NotFound","対象のローカルServerが起動しておらず、管理領域も見つかりません。");
        }
        using var host=InProcessManagementHost.Open(serverRoot);
        return await action(host).ConfigureAwait(false);
    }
}
