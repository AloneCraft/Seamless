using System.Text.Json;

namespace Seamless.Management;

public sealed partial class ManagementClient:IGatewaySqlProcedureHistoryOperations{
    Task<bool> IManagementOperations.IsDebuggerAttachedAsync(CancellationToken cancellationToken)=>
        this.CallAsync<bool>("debuggerAttached","",new{},cancellationToken);
    public Task<ServerHealthSnapshot> ServerHealthAsync(CancellationToken cancellationToken=default)=>
        this.CallAsync<ServerHealthSnapshot>("serverHealth","*",new{},cancellationToken);
    Task<SqlProcedureExecution[]> IGatewaySqlProcedureHistoryOperations.ReadSqlProcedureHistoryAsync(GatewaySqlProcedureHistoryRequest request,CancellationToken cancellationToken)=>
        this.CallAsync<SqlProcedureExecution[]>("gatewaySqlProcedureHistory","system",request,cancellationToken);
    Task<bool> IGatewaySqlProcedureHistoryOperations.SetSqlHistoryReaderAsync(GatewaySqlHistoryReaderChange request,CancellationToken cancellationToken)=>
        this.CallAsync<bool>("gatewaySetSqlHistoryReader","system",request,cancellationToken);
    public Task<GatewaySchemaDraft> GatewaySchemaDraftAsync(GatewaySchemaDraftRequest request,CancellationToken cancellationToken=default)=>
        this.CallAsync<GatewaySchemaDraft>("gatewaySchemaDraft","",request,cancellationToken);
    public Task<CatalogPage<CatalogSchema>> SchemasAsync(CatalogRequest request,CancellationToken cancellationToken=default)=>this.CallAsync<CatalogPage<CatalogSchema>>("catalogSchemas","",request,cancellationToken);
    public Task<CatalogObjectDetails> GetObjectDetailsAsync(CatalogRequest request,CancellationToken cancellationToken=default)=>this.CallAsync<CatalogObjectDetails>("catalogPublishedDetails","",request,cancellationToken);
    public Task<QueryTracePage> QueryTraceAsync(QueryTraceQuery query,CancellationToken cancellationToken=default)=>this.CallAsync<QueryTracePage>("queryTrace","system",query,cancellationToken);
    public Task<PhysicalCoreMeasurement> MeasurePhysicalCoresAsync(PhysicalCorePair pair,CancellationToken cancellationToken=default)=>this.CallAsync<PhysicalCoreMeasurement>("measurePhysicalCores","system",pair,cancellationToken);
    public Task<PhysicalPairSmokeResult> MeasurePhysicalPairSmokeAsync(PhysicalPairSmokeRequest request,CancellationToken cancellationToken=default)=>this.CallAsync<PhysicalPairSmokeResult>("measurePhysicalPairSmoke","system",request,cancellationToken);
    public Task<PhysicalInterferenceReport> SurveyPhysicalInterferenceAsync(PhysicalInterferenceRequest request,CancellationToken cancellationToken=default)=>this.CallAsync<PhysicalInterferenceReport>("surveyPhysicalInterference","system",request,cancellationToken);
    public Task<PhysicalCacheProbeReading> MeasurePhysicalCacheAsync(PhysicalCacheProbeRequest request,CancellationToken cancellationToken=default)=>this.CallAsync<PhysicalCacheProbeReading>("measurePhysicalCache","system",request,cancellationToken);
    public Task<PhysicalMemoryProbeReading> MeasurePhysicalMemoryAsync(PhysicalMemoryProbeRequest request,CancellationToken cancellationToken=default)=>this.CallAsync<PhysicalMemoryProbeReading>("measurePhysicalMemory","system",request,cancellationToken);
    public Task<PhysicalDiskProbeReading> MeasurePhysicalDiskAsync(PhysicalDiskProbeRequest request,CancellationToken cancellationToken=default)=>this.CallAsync<PhysicalDiskProbeReading>("measurePhysicalDisk","system",request,cancellationToken);
    public Task<PhysicalHostReading> ReadPhysicalHostAsync(CancellationToken cancellationToken=default)=>this.CallAsync<PhysicalHostReading>("readPhysicalHost","system",new {},cancellationToken);
    public Task<PhysicalStoreMoveStatus> StartStoreMoveAsync(PhysicalStoreMoveRequest request,CancellationToken cancellationToken=default)=>this.CallAsync<PhysicalStoreMoveStatus>("startStoreMove","system",request,cancellationToken);
    public Task<PhysicalStoreMoveStatus[]> ReadStoreMovesAsync(CancellationToken cancellationToken=default)=>this.CallAsync<PhysicalStoreMoveStatus[]>("readStoreMoves","system",new{},cancellationToken);
    public async Task<PhysicalStorePlacementComparison?> StorePlacementComparisonAsync(PhysicalStorePlacementRequest request,CancellationToken cancellationToken=default)=>
        (await this.CallAsync<PhysicalStorePlacementResponse>("storePlacementComparison","system",request,cancellationToken).ConfigureAwait(false)).Comparison;
    /// <summary>確定済みの物理構成に対応する配置の比較結果を管理DBに登録する。</summary>
    public Task<bool> SavePhysicalPlacementMeasurementsAsync(PhysicalPlacementMeasurements measurements,CancellationToken cancellationToken=default)=>
        this.CallAsync<bool>("savePhysicalPlacementMeasurements","system",measurements,cancellationToken);
    public Task<ResourceHeatReadResult> QueryResourceHeatAsync(ResourceHeatQuery query,CancellationToken cancellationToken=default)=>this.CallAsync<ResourceHeatReadResult>("queryResourceHeat","system",query,cancellationToken);
    public Task<QueryTraceWatchResult> WatchQueryTraceAsync(QueryTraceWatchQuery query,CancellationToken cancellationToken=default)=>this.CallAsync<QueryTraceWatchResult>("watchQueryTrace","system",query,cancellationToken);
    public Task<QueryExecutionHistoryPage> QueryExecutionHistoryAsync(QueryExecutionHistoryQuery query,CancellationToken cancellationToken=default)=>this.CallAsync<QueryExecutionHistoryPage>("queryExecutionHistory","system",query,cancellationToken);
    public Task<RecoveryGuideDocument> RecoveryGuideAsync(RecoveryScenario scenario,CancellationToken cancellationToken=default)=>
        this.CallAsync<RecoveryGuideDocument>("recoveryGuide","*",new RecoveryGuideRequest(scenario),cancellationToken);
    public Task<ServerSettingsSnapshot> ServerSettingsAsync(CancellationToken cancellationToken=default)=>
        this.CallAsync<ServerSettingsSnapshot>("serverSettings","*",new{},cancellationToken);
    public Task<DatabaseCalibrationSettings> ReadCalibrationSettingsAsync(string databaseId,CancellationToken cancellationToken=default)=>
        this.CallAsync<DatabaseCalibrationSettings>("readDatabaseCalibrationSettings","",databaseId,cancellationToken);
    public Task<DatabaseCalibrationSettings> SaveCalibrationSettingsAsync(DatabaseCalibrationSettingsEdit edit,CancellationToken cancellationToken=default)=>
        this.CallAsync<DatabaseCalibrationSettings>("saveDatabaseCalibrationSettings","",edit,cancellationToken);
    public Task<DatabaseBackupOverview> DatabaseBackupsAsync(string definitionId,CancellationToken cancellationToken=default)=>
        this.CallAsync<DatabaseBackupOverview>("databaseBackups","",definitionId,cancellationToken);
    public Task<DatabaseBackupScheduling> SaveDatabaseBackupScheduleAsync(DatabaseBackupSchedulingEdit edit,CancellationToken cancellationToken=default)=>
        this.CallAsync<DatabaseBackupScheduling>(edit.Rehearsal?"saveDatabaseRehearsalSchedule":"saveDatabaseBackupSchedule","",edit,cancellationToken);
    public Task<DatabaseBackupStatus> CreateDatabaseBackupAsync(CreateDatabaseBackupRequest request,CancellationToken cancellationToken=default)=>
        this.CallAsync<DatabaseBackupStatus>("createDatabaseBackup","",request,cancellationToken);
    public Task<byte[]> ExportDatabaseBackupRecoveryKeyAsync(CancellationToken cancellationToken=default)=>
        this.CallAsync<byte[]>("databaseBackupRecoveryKey","*",new{},cancellationToken);
    public Task<ServerSettingsSnapshot> SaveServerSettingsAsync(ServerSettingsEdit request,CancellationToken cancellationToken=default)=>
        this.CallAsync<ServerSettingsSnapshot>("saveServerSettings","*",request,cancellationToken);
    public Task<Page<UserProfile>> UserProfilesAsync(long cursor=0,CancellationToken cancellationToken=default)=>
        this.CallAsync<Page<UserProfile>>("userProfiles","*",new{cursor},cancellationToken);
    public Task<UserProfile> EditUserProfileAsync(UserProfileEdit request,CancellationToken cancellationToken=default)=>
        this.CallAsync<UserProfile>("editUserProfile","*",request.Freeze(),cancellationToken);
    public Task<CatalogDatabase> RenameDatabaseAsync(RenameDatabaseRequest request,CancellationToken cancellationToken=default)=>
        this.CallAsync<CatalogDatabase>("renameDatabase",request.ExpectedName,request,cancellationToken);
    public Task<Page<DraftSummary>> UnpublishedDatabasesAsync(long cursor=0,CancellationToken cancellationToken=default)=>
        this.CallAsync<Page<DraftSummary>>("unpublishedDatabases","",new{cursor},cancellationToken);
    public Task<CatalogPage<CatalogObject>> ObjectsAsync(CatalogRequest request,CancellationToken cancellationToken=default)=>
        this.CallAsync<CatalogPage<CatalogObject>>("catalogObjects","",request,cancellationToken);
    public Task<Draft> GetDraftAsync(string id,CancellationToken cancellationToken=default)=>
        this.CallAsync<Draft>("draft","",new{id},cancellationToken);
    public async Task<Draft?> FindDraftAsync(string id,CancellationToken cancellationToken=default)=>
        (await this.CallAsync<DraftLookup>("findDraft","",new{id},cancellationToken).ConfigureAwait(false)).Draft;
    public Task<DefinitionVersion> GetDefinitionAsync(string id,CancellationToken cancellationToken=default)=>
        this.CallAsync<DefinitionVersion>("definition","",new{id},cancellationToken);
    public Task<Draft> SaveDraftAsync(SaveDraftRequest request,CancellationToken cancellationToken=default){
        var frozen=request with{Definition=request.Definition.Freeze()};
        return this.CallAsync<Draft>("saveDraft",frozen.Definition.Database,frozen,cancellationToken);
    }
    public Task<BuildResult> BuildAsync(DraftKey key,CancellationToken cancellationToken=default)=>
        this.CallAsync<BuildResult>("build","",key,cancellationToken);
    public Task<ValidationDatabase> CreateValidationDraftAsync(DraftKey key,CancellationToken cancellationToken=default)=>
        this.CallAsync<ValidationDatabase>("validation","",new{id=key.Id,draftRevision=key.Revision,bundleHash=key.BundleHash},cancellationToken);
    public Task DropValidationAsync(string id,CancellationToken cancellationToken=default)=>
        this.CallAsync<JsonElement>("dropValidation","",new{id},cancellationToken);
    public Task<ChangePreview> PreviewAsync(DraftKey key,CancellationToken cancellationToken=default)=>
        this.CallAsync<ChangePreview>("preview","",key,cancellationToken);
    public Task<bool> CancelConfirmationAsync(DraftKey key,CancellationToken cancellationToken=default)=>
        this.CallAsync<bool>("cancelConfirmation","",key,cancellationToken);
    public Task<bool> DiscardUnpublishedDatabaseAsync(DraftKey key,CancellationToken cancellationToken=default)=>
        this.CallAsync<bool>("discardUnpublishedDatabase","",key,cancellationToken);
    public Task<OperationInfo> ApplyAsync(ApplyRequest request,CancellationToken cancellationToken=default)=>
        this.CallAsync<OperationInfo>("apply","",request,cancellationToken);
    public Task<OperationInfo> GetOperationAsync(Guid id,CancellationToken cancellationToken=default)=>
        this.CallAsync<OperationInfo>("operation","",id,cancellationToken);
    public async Task<OperationProgress?> ReadOperationProgressAsync(Guid id,CancellationToken cancellationToken=default)=>
        (await this.CallAsync<OperationProgressResponse>("operationProgress","",id,cancellationToken).ConfigureAwait(false)).Progress;
    public Task<CatalogPage<FunctionSummary>> FunctionsAsync(CatalogRequest request,CancellationToken cancellationToken=default)=>this.CallAsync<CatalogPage<FunctionSummary>>("functions","",request,cancellationToken);
    public Task<FunctionDetails> GetFunctionDetailsAsync(FunctionTarget target,CancellationToken cancellationToken=default)=>this.CallAsync<FunctionDetails>("functionDetails","",target,cancellationToken);
    public Task<ObjectExecutionResult> ExecuteFunctionAsync(FunctionExecutionRequest request,CancellationToken cancellationToken=default)=>this.CallAsync<ObjectExecutionResult>("executeFunction","",request.Freeze(),cancellationToken);
    public Task<AdHocQueryResult> ExecuteAdHocQueryAsync(AdHocQueryRequest request,CancellationToken cancellationToken=default)=>
        this.CallAsync<AdHocQueryResult>("executeAdHocQuery",request.Database,request,cancellationToken);
    public Task<AdHocQueryAssistResult> AssistAdHocQueryAsync(AdHocQueryAssistRequest request,CancellationToken cancellationToken=default)=>
        this.CallAsync<AdHocQueryAssistResult>("assistAdHocQuery",request.Database,request,cancellationToken);
    public Task<ObjectExecutionResult> ExecuteObjectAsync(ObjectExecutionRequest request,CancellationToken cancellationToken=default)=>
        this.CallAsync<ObjectExecutionResult>(request.SqlText is null?"executeObject":"executeSql",request.Database,request,cancellationToken);
    public Task<TableRows> ReadRowsAsync(TableRowsRequest request,CancellationToken cancellationToken=default)=>
        this.CallAsync<TableRows>("readRows",request.Database,request,cancellationToken);
    public Task<TableRowCommit> CommitRowsAsync(TableRowBatch batch,CancellationToken cancellationToken=default)=>
        this.CallAsync<TableRowCommit>("commitRows",batch.Database,batch,cancellationToken);
    public async Task<ExecutionPlanDocument[]> PlansAsync(string definitionId,CancellationToken cancellationToken=default)=>
        (await this.CallAsync<BuildResult>("plans","",new{id=definitionId},cancellationToken).ConfigureAwait(false)).Plans;
    public Task<QueryPlanResult> QueryPlansAsync(QueryPlanRequest request,CancellationToken cancellationToken=default)=>
        this.CallAsync<QueryPlanResult>("queryPlans","",request,cancellationToken);
    public Task<CatalogPage<DefinitionSummary>> QueriesAsync(CatalogRequest request,CancellationToken cancellationToken=default)=>
        this.CallAsync<CatalogPage<DefinitionSummary>>("catalogQueries","",request,cancellationToken);
}
