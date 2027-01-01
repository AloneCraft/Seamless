namespace Seamless.Management;

/// <summary>画面が共用する管理操作。実行先の所有権と認証は各実行形態が管理する。</summary>
public interface IManagementOperations{
    /// <summary>接続先のサーバープロセスにデバッガーが接続中かを取得する。</summary>
    Task<bool> IsDebuggerAttachedAsync(CancellationToken cancellationToken=default)=>
        throw new ManagementException("Unsupported","この接続先はデバッガーの接続状態の取得に対応していません。");
    Task<DatabaseCalibrationSettings> ReadCalibrationSettingsAsync(string databaseId,CancellationToken cancellationToken=default)=>
        Task.FromException<DatabaseCalibrationSettings>(new ManagementException("Unsupported","この接続は DB の省メモリ設定に対応していません。"));
    Task<DatabaseCalibrationSettings> SaveCalibrationSettingsAsync(DatabaseCalibrationSettingsEdit edit,CancellationToken cancellationToken=default)=>
        Task.FromException<DatabaseCalibrationSettings>(new ManagementException("Unsupported","この接続は DB の省メモリ設定に対応していません。"));
    Task<ServerHealthSnapshot> ServerHealthAsync(CancellationToken cancellationToken=default)=>
        throw new ManagementException("Unsupported","この接続先は資源監視に対応していません。");
    Task<GatewaySchemaDraft> GatewaySchemaDraftAsync(GatewaySchemaDraftRequest request,CancellationToken cancellationToken=default)=>throw new ManagementException("Unsupported","この接続は Gateway の下書きに対応していません。");
    Task<CatalogPage<CatalogSchema>> SchemasAsync(CatalogRequest request,CancellationToken cancellationToken=default)=>Task.FromException<CatalogPage<CatalogSchema>>(new ManagementException("Unsupported","この接続は公開スキーマ一覧に対応していません。"));
    Task<CatalogObjectDetails> GetObjectDetailsAsync(CatalogRequest request,CancellationToken cancellationToken=default)=>Task.FromException<CatalogObjectDetails>(new ManagementException("Unsupported","この接続は公開オブジェクト詳細に対応していません。"));
    Task<CatalogPage<FunctionSummary>> FunctionsAsync(CatalogRequest request,CancellationToken cancellationToken=default)=>Task.FromException<CatalogPage<FunctionSummary>>(new ManagementException("Unsupported","この接続は共通関数一覧に対応していません。"));
    Task<FunctionDetails> GetFunctionDetailsAsync(FunctionTarget target,CancellationToken cancellationToken=default)=>Task.FromException<FunctionDetails>(new ManagementException("Unsupported","この接続は共通関数の詳細に対応していません。"));
    Task<ObjectExecutionResult> ExecuteFunctionAsync(FunctionExecutionRequest request,CancellationToken cancellationToken=default)=>Task.FromException<ObjectExecutionResult>(new ManagementException("Unsupported","この接続は共通関数の実行に対応していません。"));
    Task<QueryTracePage> QueryTraceAsync(QueryTraceQuery query,CancellationToken cancellationToken=default)=>Task.FromException<QueryTracePage>(new ManagementException("Unsupported","この接続はクエリトレースに対応していません。"));
    Task<PhysicalCoreMeasurement> MeasurePhysicalCoresAsync(PhysicalCorePair pair,CancellationToken cancellationToken=default)=>Task.FromException<PhysicalCoreMeasurement>(new ManagementException("Unsupported","この接続はコア間計測に対応していません。"));
    Task<PhysicalPairSmokeResult> MeasurePhysicalPairSmokeAsync(PhysicalPairSmokeRequest request,CancellationToken cancellationToken=default)=>Task.FromException<PhysicalPairSmokeResult>(new ManagementException("Unsupported","この接続は2ペアの動作確認に対応していません。"));
    Task<PhysicalInterferenceReport> SurveyPhysicalInterferenceAsync(PhysicalInterferenceRequest request,CancellationToken cancellationToken=default)=>Task.FromException<PhysicalInterferenceReport>(new ManagementException("Unsupported","この接続は干渉計測に対応していません。"));
    Task<PhysicalCacheProbeReading> MeasurePhysicalCacheAsync(PhysicalCacheProbeRequest request,CancellationToken cancellationToken=default)=>Task.FromException<PhysicalCacheProbeReading>(new ManagementException("Unsupported","この接続はキャッシュ計測に対応していません。"));
    Task<PhysicalMemoryProbeReading> MeasurePhysicalMemoryAsync(PhysicalMemoryProbeRequest request,CancellationToken cancellationToken=default)=>Task.FromException<PhysicalMemoryProbeReading>(new ManagementException("Unsupported","この接続はメモリの計測に対応していません。"));
    Task<PhysicalDiskProbeReading> MeasurePhysicalDiskAsync(PhysicalDiskProbeRequest request,CancellationToken cancellationToken=default)=>Task.FromException<PhysicalDiskProbeReading>(new ManagementException("Unsupported","この接続はディスクの計測に対応していません。"));
    Task<PhysicalHostReading> ReadPhysicalHostAsync(CancellationToken cancellationToken=default)=>Task.FromException<PhysicalHostReading>(new ManagementException("Unsupported","この接続は物理構成に対応していません。"));
    Task<PhysicalStoreMoveStatus> StartStoreMoveAsync(PhysicalStoreMoveRequest request,CancellationToken cancellationToken=default)=>Task.FromException<PhysicalStoreMoveStatus>(new ManagementException("Unsupported","この接続はストア移動に対応していません。"));
    Task<PhysicalStoreMoveStatus[]> ReadStoreMovesAsync(CancellationToken cancellationToken=default)=>Task.FromException<PhysicalStoreMoveStatus[]>(new ManagementException("Unsupported","この接続はストア移動に対応していません。"));
    Task<PhysicalStorePlacementComparison?> StorePlacementComparisonAsync(PhysicalStorePlacementRequest request,CancellationToken cancellationToken=default)=>
        Task.FromException<PhysicalStorePlacementComparison?>(new ManagementException("Unsupported","この接続はストア配置の比較に対応していません。"));
    Task<ResourceHeatReadResult> QueryResourceHeatAsync(ResourceHeatQuery query,CancellationToken cancellationToken=default)=>Task.FromException<ResourceHeatReadResult>(new ManagementException("Unsupported","この接続は資源履歴に対応していません。"));
    Task<QueryTraceWatchResult> WatchQueryTraceAsync(QueryTraceWatchQuery query,CancellationToken cancellationToken=default)=>Task.FromException<QueryTraceWatchResult>(new ManagementException("Unsupported","この接続はクエリトレース通知に対応していません。"));
    Task<QueryExecutionHistoryPage> QueryExecutionHistoryAsync(QueryExecutionHistoryQuery query,CancellationToken cancellationToken=default)=>Task.FromException<QueryExecutionHistoryPage>(new ManagementException("Unsupported","この接続は実績履歴に対応していません。"));
    Task<AuthorizationScopeInfo> AuthorizationScopeAsync(AuthorizationScopeQuery query,CancellationToken cancellationToken=default)=>Task.FromException<AuthorizationScopeInfo>(new ManagementException("Unsupported","サーバー全体のロール管理に対応していません。"));
    Task<AuthorizationChangeResult> ChangeAuthorizationScopeAsync(AuthorizationScopeEdit edit,CancellationToken cancellationToken=default)=>Task.FromException<AuthorizationChangeResult>(new ManagementException("Unsupported","サーバー全体のロール管理に対応していません。"));
    Task<DatabaseAuthorizationList> AuthorizationDatabasesAsync(DatabaseAuthorizationListQuery query,CancellationToken cancellationToken=default)=>Task.FromException<DatabaseAuthorizationList>(new ManagementException("Unsupported","共通ロール管理に対応していません。"));
    Task<DatabaseAuthorizationInfo> DatabaseAuthorizationAsync(DatabaseAuthorizationQuery query,CancellationToken cancellationToken=default)=>Task.FromException<DatabaseAuthorizationInfo>(new ManagementException("Unsupported","共通ロール管理に対応していません。"));
    Task<AuthorizationChangeResult> ChangeDatabaseAuthorizationAsync(DatabaseAuthorizationEdit edit,CancellationToken cancellationToken=default)=>Task.FromException<AuthorizationChangeResult>(new ManagementException("Unsupported","共通ロール管理に対応していません。"));
    Task<AuthorizationChangeResult> AuthorizationChangeResultAsync(Guid operationId,CancellationToken cancellationToken=default)=>Task.FromException<AuthorizationChangeResult>(new ManagementException("Unsupported","共通ロール管理に対応していません。"));
    Task<ServerInfo> InfoAsync(CancellationToken cancellationToken=default);
    Task<CatalogPage<CatalogDatabase>> DatabasesAsync(long cursor=0,string versionToken="",CancellationToken cancellationToken=default);
    Task<Page<DraftSummary>> UnpublishedDatabasesAsync(long cursor=0,CancellationToken cancellationToken=default)=>
        Task.FromException<Page<DraftSummary>>(new ManagementException("Unsupported","この接続は未公開DBの一覧に対応していません。"));
    Task<CatalogDatabase> RenameDatabaseAsync(RenameDatabaseRequest request,CancellationToken cancellationToken=default)=>
        Task.FromException<CatalogDatabase>(new ManagementException("Unsupported","この接続はDB名変更に対応していません。"));
    Task<CatalogPage<CatalogObject>> ObjectsAsync(CatalogRequest request,CancellationToken cancellationToken=default);
    Task<CatalogPage<DefinitionSummary>> QueriesAsync(CatalogRequest request,CancellationToken cancellationToken=default)=>
        Task.FromException<CatalogPage<DefinitionSummary>>(new ManagementException("Unsupported","この接続は公開クエリ一覧に対応していません。"));
    Task<Draft> GetDraftAsync(string id,CancellationToken cancellationToken=default);
    Task<Draft?> FindDraftAsync(string id,CancellationToken cancellationToken=default)=>
        Task.FromException<Draft?>(new ManagementException("Unsupported","この接続は個人下書きの任意照会に対応していません。"));
    Task<DefinitionVersion> GetDefinitionAsync(string id,CancellationToken cancellationToken=default);
    Task<Draft> SaveDraftAsync(SaveDraftRequest request,CancellationToken cancellationToken=default);
    Task<BuildResult> BuildAsync(DraftKey key,CancellationToken cancellationToken=default);
    Task<ValidationDatabase> CreateValidationDraftAsync(DraftKey key,CancellationToken cancellationToken=default);
    Task DropValidationAsync(string id,CancellationToken cancellationToken=default);
    Task<ChangePreview> PreviewAsync(DraftKey key,CancellationToken cancellationToken=default);
    Task<bool> CancelConfirmationAsync(DraftKey key,CancellationToken cancellationToken=default)=>Task.FromResult(false);
    Task<bool> DiscardUnpublishedDatabaseAsync(DraftKey key,CancellationToken cancellationToken=default)=>
        Task.FromException<bool>(new ManagementException("Unsupported","この接続は未公開DBの下書き破棄に対応していません。"));
    Task<OperationInfo> ApplyAsync(ApplyRequest request,CancellationToken cancellationToken=default);
    Task<OperationInfo> GetOperationAsync(Guid id,CancellationToken cancellationToken=default);
    /// <summary>実行中の適用の進み具合。他の操作の順番待ちをせずに答える。対応しない接続や、実行中でない操作は null。</summary>
    Task<OperationProgress?> ReadOperationProgressAsync(Guid id,CancellationToken cancellationToken=default)=>Task.FromResult<OperationProgress?>(null);
    Task<TableRows> ReadRowsAsync(TableRowsRequest request,CancellationToken cancellationToken=default);
    Task<AdHocQueryResult> ExecuteAdHocQueryAsync(AdHocQueryRequest request,CancellationToken cancellationToken=default)=>
        Task.FromException<AdHocQueryResult>(new ManagementException("Unsupported","この接続はC#クエリに対応していません。"));
    Task<AdHocQueryAssistResult> AssistAdHocQueryAsync(AdHocQueryAssistRequest request,CancellationToken cancellationToken=default)=>
        Task.FromException<AdHocQueryAssistResult>(new ManagementException("Unsupported","この接続はクエリの補完に対応していません。"));
    Task<ObjectExecutionResult> ExecuteObjectAsync(ObjectExecutionRequest request,CancellationToken cancellationToken=default)=>
        Task.FromException<ObjectExecutionResult>(new ManagementException("Unsupported","この接続はオブジェクト実行に対応していません。"));
    Task<TableRowCommit> CommitRowsAsync(TableRowBatch batch,CancellationToken cancellationToken=default);
    Task<ExecutionPlanDocument[]> PlansAsync(string definitionId,CancellationToken cancellationToken=default);
    Task<QueryPlanResult> QueryPlansAsync(QueryPlanRequest request,CancellationToken cancellationToken=default)=>
        Task.FromException<QueryPlanResult>(new ManagementException("Unsupported","この接続は対象別の実行計画に対応していません。"));
    /// <summary>復元の手順とプロンプト(対応機能 RecoveryGuideV1)。管理領域の場所と中断した移行はサーバーが調べる。</summary>
    Task<RecoveryGuideDocument> RecoveryGuideAsync(RecoveryScenario scenario,CancellationToken cancellationToken=default)=>
        Task.FromException<RecoveryGuideDocument>(new ManagementException("Unsupported","この接続は復元の手順の表示に対応していません。"));
    Task<ServerSettingsSnapshot> ServerSettingsAsync(CancellationToken cancellationToken=default)=>
        Task.FromException<ServerSettingsSnapshot>(new ManagementException("Unsupported","このホストは管理サーバー設定に対応していません。"));
    Task<DatabaseBackupOverview> DatabaseBackupsAsync(string definitionId,CancellationToken cancellationToken=default)=>
        Task.FromException<DatabaseBackupOverview>(new ManagementException("Unsupported","この接続ではバックアップを表示できません。"));
    Task<DatabaseBackupScheduling> SaveDatabaseBackupScheduleAsync(DatabaseBackupSchedulingEdit edit,CancellationToken cancellationToken=default)=>
        Task.FromException<DatabaseBackupScheduling>(new ManagementException("Unsupported","この接続では定期バックアップを設定できません。"));
    Task<DatabaseBackupStatus> CreateDatabaseBackupAsync(CreateDatabaseBackupRequest request,CancellationToken cancellationToken=default)=>
        Task.FromException<DatabaseBackupStatus>(new ManagementException("Unsupported","この接続ではバックアップを開始できません。"));
    Task<byte[]> ExportDatabaseBackupRecoveryKeyAsync(CancellationToken cancellationToken=default)=>
        Task.FromException<byte[]>(new ManagementException("Unsupported","この接続では復旧用の確認ファイルを取得できません。"));
    Task<ServerSettingsSnapshot> SaveServerSettingsAsync(ServerSettingsEdit request,CancellationToken cancellationToken=default)=>
        Task.FromException<ServerSettingsSnapshot>(new ManagementException("Unsupported","このホストは管理サーバー設定の保存に対応していません。"));
    Task<Page<UserProfile>> UserProfilesAsync(long cursor=0,CancellationToken cancellationToken=default)=>
        Task.FromException<Page<UserProfile>>(new ManagementException("Unsupported","この接続は利用者管理に対応していません。"));
    Task<UserProfile> EditUserProfileAsync(UserProfileEdit request,CancellationToken cancellationToken=default)=>
        Task.FromException<UserProfile>(new ManagementException("Unsupported","この接続は利用者編集に対応していません。"));
    Task<AuditPage> AuditEventsAsync(AuditQuery query,CancellationToken cancellationToken=default)=>
        Task.FromException<AuditPage>(new ManagementException("Unsupported","この接続は監査検索に対応していません。"));
    Task<AuditReadPage> ReadSummariesAsync(AuditQuery query,CancellationToken cancellationToken=default)=>
        Task.FromException<AuditReadPage>(new ManagementException("Unsupported","この接続は参照集計に対応していません。"));
    Task<AuditDeliveryPage> AuditDeliveryStatusAsync(long cursor=0,CancellationToken cancellationToken=default)=>
        Task.FromException<AuditDeliveryPage>(new ManagementException("Unsupported","この接続は監査転記状態に対応していません。"));
    Task<AuditReadBufferStatus> ReadAuditStatusAsync(CancellationToken cancellationToken=default)=>
        Task.FromException<AuditReadBufferStatus>(new ManagementException("Unsupported","この接続は参照監査の記録状態に対応していません。"));
}

/// <summary>接続先の監視値。欠測中も最後に確定した警告水準を保持する。</summary>
public sealed record ServerHealthMetric(string Id,string Kind,string Target,double? Percent,long? FreeBytes,string Severity,long Transition);
public sealed record ServerHealthSnapshot(Guid MonitorId,ServerHealthMetric[] Metrics);
