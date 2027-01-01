using System.Text.Json;
namespace Seamless.Management.Server;
public static partial class Program{
    /// <summary>両 IDE の共通の画面が、管理の接続口へそのまま渡せる操作。パスワード・ソース・公開を扱う操作は含めない。</summary>
    private static readonly HashSet<string> IdeCallOperations=new(StringComparer.Ordinal){
        "info","serverSettings","saveServerSettings","serverHealth","recoveryGuide",
        "userProfiles","editUserProfile","authorizationDatabases","authorizationDatabase","authorizationScope","authorizationScopeChange","authorizationChange","authorizationOperation",
        "auditEvents","auditSummaries","auditDelivery","auditReadBuffer","history",
        "catalogDatabases","catalogSchemas","catalogObjects","catalogQueries","catalogDetails","catalogPublishedDetails","catalogSource","functions","functionDetails","definitionInfo",
        "plans","queryPlans","executeAdHocQuery","assistAdHocQuery","executeObject","executeFunction","queryTrace","watchQueryTrace","queryExecutionHistory",
        "queryResourceHeat","readPhysicalHost","measurePhysicalCores","measurePhysicalCache","measurePhysicalMemory","measurePhysicalDisk","measurePhysicalPairSmoke","surveyPhysicalInterference","savePhysicalPlacementMeasurements",
        "startStoreMove","readStoreMoves","storePlacementComparison","readDatabaseCalibrationSettings","saveDatabaseCalibrationSettings",
        "databaseBackups","saveDatabaseBackupSchedule","saveDatabaseRehearsalSchedule","databaseBackupOperation"
    };
    private static async Task<IdeBridgeResponse> CallManagementAsync(IdeBridgeRequest request,string serverRoot,CancellationToken cancellation){
        var operation=request.Params?.GetProperty("operation").GetString()??"";
        if(!IdeCallOperations.Contains(operation)){throw new ManagementException("Unsupported","画面から使えない操作です: "+operation);}
        object payload=new{};
        if(request.Params!.Value.TryGetProperty("payload",out var given)){payload=given;}
        async Task<IdeBridgeResponse> SendAsync(string pipe){
            using var client=ManagementClient.ForLocalPipe(pipe);
            return new(request.Id,true,await client.CallAsync<JsonElement>(operation,"system",payload,cancellation).ConfigureAwait(false));
        }
        if(ReadValidatedLocalConnection(serverRoot) is{} connection){return await SendAsync(connection.GetPipeEndpoint()).ConfigureAwait(false);}
        RequireOpenable(request.Target);
        if(!Directory.Exists(serverRoot)||ManagementStore.CanInitialize(serverRoot)){throw new ManagementException("NotFound","開発用の DB はまだありません。F5 で起動してください。");}
        // 開発用が止まっている間は、この要求の間だけ開く。
        using var store=new ManagementStore(serverRoot);
        using var service=new ManagementService(store,null,startAuditWorker:false);
        await using var server=ManagementServer.ForLocalOwner(service);
        server.Start();
        string? unixPath=null;
        if(!OperatingSystem.IsWindows()){unixPath=LocalServerConnection.PipeEndpointFor(server.PipeName!);}
        return await SendAsync(LocalServerConnection.ResolvePipeEndpoint(server.PipeName!,unixPath)!).ConfigureAwait(false);
    }
}
