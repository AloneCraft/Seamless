namespace Seamless.Management;

/// <summary>
/// 外部DB への接続。<paramref name="ConnectionString"/> にはパスワードを入れない(入っていれば断る)。
/// パスワードは <paramref name="Password"/> で渡すか、Manager の機械の Windows 資格情報マネージャーに保存したものを使う。
/// <paramref name="SavePassword"/> が true なら、渡したパスワードを資格情報マネージャーに保存する(外部DBの決定2：保存するかは毎回選ぶ)。
/// </summary>
public sealed record ExternalConnectionRequest(string Provider,string ConnectionString,string? Password=null,bool SavePassword=false);
/// <summary>つないだ結果。<paramref name="Databases"/> はその接続で見える利用者の DB。<paramref name="PasswordSaved"/> は資格情報マネージャーに保存があるか。</summary>
public sealed record ExternalConnectionInfo(string Provider,string Server,string? UserName,bool IntegratedSecurity,string[] Databases,bool PasswordSaved);

/// <summary>外部DBを取り込む前の下見を要求する。</summary>
public sealed record ExternalImportPreviewRequest(ExternalConnectionRequest Connection,string SourceDatabase,string TargetDatabase){
    /// <summary>初回確認と再確認を区別する進捗照会用の操作 ID。</summary>
    public Guid? ProgressId{get;init;}
}
/// <summary>表1つと行数。</summary>
public sealed record ExternalTableSummary(string Schema,string Name,long Rows);
/// <summary>ビュー1つと扱い。<paramref name="State"/> は Translated(C# のビューに訳した)・NotImported(取り込まない)。</summary>
public sealed record ExternalViewSummary(string Schema,string Name,string State);
/// <summary>取り込むルーチンの種類、元定義の取得可否、生成 C# の実行可否。</summary>
public sealed record ExternalRoutineSummary(string Schema,string Name,string Kind,bool HasSqlDefinition,bool HasExecutableCSharp);
/// <summary>回避策の候補(<c>CompatibilityWorkaround</c> と同じ中身)。</summary>
public sealed record ExternalWorkaround(string Code,string Description,string? Draft=null);
/// <summary>元の DB と同じ動きにならない所(<c>CompatibilityIssue</c> と同じ中身)。<paramref name="Kind"/> はオブジェクトの種類の名前。</summary>
public sealed record ExternalCompatibilityIssue(string Kind,string Schema,string Name,string? Column,string Code,string Difference,ExternalWorkaround[] Workarounds);
/// <summary>
/// 下見の結果。<paramref name="Token"/> は生成物の指紋(下見の後に元の DB の形が変われば取り込みを止める)。
/// <paramref name="TargetExists"/> が true なら、取り込みは「置き換える」を選ばないと進めない。
/// <paramref name="Files"/>・<paramref name="SourceBytes"/> は生成した C# の件数と大きさ(DB 定義の上限は256件・4MB)。
/// </summary>
public sealed record ExternalImportPreview(string Token,string SourceDatabase,string TargetDatabase,bool TargetExists,ExternalTableSummary[] Tables,ExternalViewSummary[] Views,ExternalCompatibilityIssue[] Issues,int Files,long SourceBytes){
    public ExternalRoutineSummary[] Routines{get;init;}=[];
    /// <summary>確認が正常終了した時点の工程と実測時間。</summary>
    public OperationProgress? Timeline{get;init;}
}
/// <summary>
/// 取り込みの要求。<paramref name="PreviewToken"/> は下見の印。<paramref name="ProjectDirectory"/> を指定すると公開後に空のフォルダーへプロジェクトも作る。
/// </summary>
public sealed record ExternalImportRequest(ExternalImportPreviewRequest Preview,string PreviewToken,string? ProjectDirectory,bool ReplaceExisting,Guid OperationId){
    public bool SchemaOnly{get;init;}
    public bool DraftOnly{get;init;}
    public bool AllowPartialImport{get;init;}
}
/// <summary>取り込みの最後の報告。<paramref name="Backup"/> は置き換えたときの古い世代の場所。<paramref name="ProjectPath"/> は書いたプロジェクトの .csproj。</summary>
public sealed record ExternalImportReport(string Database,string DefinitionId,long Version,ExternalTableSummary[] Tables,ExternalViewSummary[] Views,ExternalCompatibilityIssue[] Issues,string? Backup,string? ProjectPath){
    public long? DraftRevision{get;init;}
    public ExternalRoutineSummary[] Routines{get;init;}=[];
    public ImportForeignKeyViolation[] DisabledForeignKeys{get;init;}=[];
}
/// <summary>
/// 取り込みの進み具合。<paramref name="State"/> は Running・Succeeded・Failed・Cancelled。<paramref name="Phase"/> は段階
/// (Reading・Generating・Building・Loading・Publishing・WritingProject・Done)。<paramref name="Table"/> と <paramref name="Rows"/> は入れている表と、その表の入れた行数。
/// </summary>
public sealed record ExternalTransferStatus(Guid OperationId,string State,string Phase,string? Table,long Rows,long TotalRows,string? Error,ExternalImportReport? Report){
    /// <summary>同じ取り込みで実際に観測した工程の進捗。</summary>
    public OperationProgress? Timeline{get;init;}
    /// <summary>同じ取り込み条件で直近に成功した再オープン工程の実測時間。標本がなければ null。</summary>
    public long? MeasuredReopeningMilliseconds{get;init;}
    public ImportForeignKeyViolation[] Violations{get;init;}=[];
    /// <summary>現在の段階で全表を通じて処理した行数。計数できない段階では null。</summary>
    public long? ProcessedRows{get;init;}
    /// <summary>全体の完了作業数。作業数を通知しないホストでは null。</summary>
    public int? WorkCompleted{get;init;}
    /// <summary>判明している全体の作業数。追加作業が分かった時点で更新する。</summary>
    public int? WorkTotal{get;init;}
}
public sealed record ImportForeignKeyViolation(string Schema,string Table,string Name,long Rows);
public enum ImportDecision{Pause,KeepRows,SchemaOnly,DisableViolations}
public sealed record ExternalImportDecision(Guid OperationId,ImportDecision Decision);

/// <summary>
/// 外部DB(今は SQL Server だけ)との取り込み・書き出し。接続文字列とパスワードを扱うので、OS の所有者を確かめた接続だけが使う(対応の印 OwnerExternalTransferV1)。
/// 設計：Document/refactoring-designs/20261117-外部DBとファイルの取り込みと書き出し.md。
/// </summary>
public interface IManagementTransferOperations{
    Task<ExternalConnectionInfo> ConnectExternalAsync(ExternalConnectionRequest request,CancellationToken cancellationToken=default);
    Task<ExternalImportPreview> PreviewExternalImportAsync(ExternalImportPreviewRequest request,CancellationToken cancellationToken=default);
    Task<ExternalTransferStatus> StartExternalImportAsync(ExternalImportRequest request,CancellationToken cancellationToken=default);
    Task<ExternalTransferStatus> ExternalTransferStatusAsync(Guid operationId,CancellationToken cancellationToken=default);
    Task DecideExternalImportAsync(ExternalImportDecision decision,CancellationToken cancellationToken=default)=>
        Task.FromException(new ManagementException("Unsupported","この接続は途中までの取り込みに対応していません。"));
    Task<ExternalTransferStatus> CancelExternalImportAsync(Guid operationId,CancellationToken cancellationToken=default)=>
        Task.FromException<ExternalTransferStatus>(new ManagementException("Unsupported","この接続は取り込みの中止に対応していません。"));
}
