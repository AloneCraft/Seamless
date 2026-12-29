/** 計測で記録された名前と、画面に出す文。知らない名前は、記録されたまま表示する。 */
export const 種類 = {
    IntegerMembership: '整数リストの照合方式',
    SqlGroupBy: 'GROUP BY',
    JoinLookup: '結合の照合方式',
    HistoryScan: '版付き表の走査方式',
    NumaCountPlacement: 'NUMA 件数取得のワーカー配置',
    OrderBySpillPlacement: '外部ソートの退避先',
    GroupBySpillPlacement: 'グループ化の退避先',
    SharedWhereStorePlacement: '共有フィルターの作業領域'
};
export const 方式 = {
    'IntegerMembership:Hash': 'ハッシュ照合',
    Linear: '線形照合',
    'SqlGroupBy:DirectHash': '直接ハッシュ',
    'SqlGroupBy:Tree': 'ツリー集計',
    'SqlGroupBy:Sort': '並べ替え集計',
    SqlPredicate: '通常の IN 判定',
    Hash: 'ハッシュ結合',
    PrimaryKey: '主キー探索',
    PrimaryKeyTyped: '型付き主キー探索',
    ReservedHashTyped: '型付き予約付きハッシュ結合',
    ReservedHash: '予約付きハッシュ結合',
    ReservedHashInt32: '整数キーの予約付きハッシュ結合',
    EmptyRight: '右入力が空なので終了',
    InitialLog: '初期ログ順',
    HashIndex: 'ハッシュ索引順',
    Unpinned: 'ワーカーの配置固定なし',
    NumaPinned: 'NUMA ノードにワーカーを固定',
    DefaultWorkDirectory: '既定の作業領域',
    SeparateVolume: '入力とディスクを共有しない作業領域'
};
export const 状態 = {
    Selected: '選択',
    Available: '適格・未選択',
    Excluded: '除外',
    Compared: '比較で実行',
    Executed: '実行'
};
export const 理由 = {
    WithinLowMemoryDelayTolerance: '設定された許容範囲に収まるため、省メモリ方式を選びました。',
    GroupByCalibrationMatched: '読み取り条件と作業メモリが、試験用の校正条件を満たしました。',
    MeasuredFixedMedian: '条件に合う固定対照の計測結果から方式を選びました。',
    MissingCalibration: '今回の条件で利用できる校正がありません。',
    CalibrationMismatch: '今回の条件で利用できる校正がありません。',
    CalibrationExpired: '今回の条件で利用できる校正がありません。',
    StoreShapeMismatch: '表の保存方式が校正データの適用条件と一致しません。',
    UnknownOuterRows: '今回の読み取りで照合する行数を取得できませんでした。',
    SnapshotRowCountUnavailable: '表の行数を取得できなかったため、校正値を使いませんでした。',
    ReservationRejectedBeforeInput: '入力を読む前に作業メモリを予約できませんでした。',
    ReservationDenied: '作業メモリの予約ができなかったため、線形照合を使いました。',
    ExceedsDelayTolerance: '最速の固定方式に対し、DB 設定の許容遅延率を超えています。',
    WorkspaceSavingNotProven: '計測した作業領域から、省メモリ効果を確認できませんでした。',
    MeasuredAlternative: '同じ条件で計測済みの候補です。',
    HashCalibrated: '校正値に基づき、ハッシュ結合を実行しました。',
    PrimaryKeyCalibrated: '校正値に基づき、主キー探索を実行しました。',
    HashReserved: '作業メモリを先に予約して、ハッシュ結合を実行しました。',
    HashReservedInt32: '作業メモリを先に予約して、整数キーのハッシュ結合を実行しました。',
    PrimaryKeyHashReservationDenied: 'ハッシュ結合の作業メモリを予約できなかったため、主キー探索を実行しました。',
    PrimaryKeyHashWorkspaceUnavailable: 'ハッシュ結合に必要な作業領域を使用できなかったため、主キー探索を実行しました。',
    PrimaryKeyInt32HashReservationDenied: '整数キーのハッシュ結合の作業メモリを予約できなかったため、主キー探索を実行しました。',
    PrimaryKeyInt32HashWorkspaceUnavailable: '整数キーのハッシュ結合に必要な作業領域を使用できなかったため、主キー探索を実行しました。',
    PrimaryKeyResidentModel: '基礎測定からの見積もりで、主キー探索を選びました。',
    HashResidentModel: '基礎測定からの見積もりで、ハッシュ結合を選びました。',
    HashResidentModelUnavailable: '基礎測定から見積もれなかったため、通常のハッシュ結合を実行しました。',
    PrimaryKeyTypedCalibrated: '校正値に基づき、型付き主キー探索を実行しました。',
    HashReservedTypedCalibrated: '校正値に基づき、型付き予約付きハッシュ結合を実行しました。',
    PrimaryKeyTypedHashReservationDenied: 'ハッシュ結合の作業メモリを予約できなかったため、型付き主キー探索を実行しました。',
    PrimaryKeyTypedHashWorkspaceUnavailable: 'ハッシュ結合に必要な作業領域を使用できなかったため、型付き主キー探索を実行しました。',
    HashCalibrationMismatch: '読取条件が校正の適用範囲から外れたため、通常のハッシュ結合を実行しました。',
    PrimaryKey: '結合キーの一致を主キーで直接調べました。',
    EmptyRight: '右側に行がなく、照合が不要でした。',
    HashSwitchDisabled: '主キー探索の比較設定が無効です。',
    HashComparison: '今回の比較でハッシュ結合を指定しました。',
    HashPinned: '通常実行の設定でハッシュ結合を固定しています。',
    PrimaryKeyPinned: '通常実行の設定で主キー探索を固定しています。',
    EmptyRightPinned: '通常実行の設定で主キー探索を固定しています。',
    HashPinIneligible: 'この読み取りでは主キー探索の固定条件を満たさないため、通常の選択を使いました。',
    HashReadOnlyCanonicalUnavailable: 'この読み取り取引では主キー探索の適用条件を満たしません。',
    EligibleButPointLookupSelected: 'ハッシュ結合も可能で、今回は主キー探索を選びました。',
    UniqueInitialLogOnDevice: '対象の初期ログから、読み取り版の行を直接取得できます。',
    InitialLogNotMarked: '初期ログの範囲が記録されていません。',
    ReadVersionBeforeInitialLog: '読み取り版が初期ロードの版より古い状態です。',
    InitialLogChanged: 'ログの世代または範囲が初期ロード時から変わっています。',
    LogResident: '対象の初期ログはメモリに常駐しています。',
    EligibleButInitialLogSelected: 'ハッシュ索引順も可能で、今回は初期ログ順を選びました。',
    NoImprovement: '今回の比較では配置固定による短縮がありませんでした。',
    Learning: '採用の判定に必要な比較結果を集めています。',
    ReturnBaselineDuringComparison: '比較中は配置固定なしの結果を返します。',
    PreviouslyAdopted: '同じ実行条件で以前採用した配置です。',
    EligibleBaseline: '配置固定なしでも実行できます。',
    MatchedPlacementCalibration: '同じ実行条件で校正した退避先に、一時ファイルを開きました。',
    EligibleDefaultWorkDirectory: '既定の作業領域も候補です。',
    InputStorageUnknown: '入力の保存場所または読み取り条件を取得できませんでした。',
    NoPlacementCalibration: '利用できる退避先の校正記録がありません。',
    NoMatchingPlacementCalibration: '今回の実行条件に合う校正記録がありません。',
    SourcePlacementUnverified: '入力と既定の作業領域が同じディスクにあることを確認できませんでした。',
    CalibratedVolumeUnavailable: '校正済みの候補に、今回使える独立したディスク領域がありません。',
    GroupByCalibrationIneligible: 'キー型、値型、比較方法、または退避までにできたグループの条件が校正対象から外れています。',
    SharedWhereCalibrationIneligible: '共有フィルターの入力型が校正対象から外れています。'
};
export const 校正項目 = {
    BaselineElapsed: '固定なしの経過時間',
    CandidateElapsed: '固定ありの経過時間',
    BaselineWorkers: '固定なしのワーカー数',
    CandidateWorkers: '固定ありのワーカー数',
    DefaultPlacementElapsed: '既定の作業領域での経過時間',
    AlternatePlacementElapsed: '候補の作業領域での経過時間',
    PlacementTrials: '校正試行数',
    MaximumLowMemoryDelayPercent: '省メモリ方式の許容遅延率',
    LinearRelativeToHashPercent: '線形照合の速度差（対ハッシュ）',
    LeftInputRows: '照合する行数',
    RightInputValues: 'リストの値の数',
    LinearElapsed: '線形照合の経過時間',
    HashElapsed: 'ハッシュ照合の経過時間',
    RequestedMemory: '作業メモリの要求量',
    ReservedMemory: '作業メモリの予約量',
    InputRows: '入力行数',
    GroupsUpperBound: 'グループ数の上限',
    MemoryLimit: '作業メモリ上限',
    BeforeJoin: '結合までの時間',
    AfterView: '結合より後の時間',
    Hash: 'ハッシュ結合の時間',
    PrimaryKey: '主キー探索の時間',
    ReservedHashTyped: '型付き予約付きハッシュ結合の時間',
    HashLookupPayloadBytes: 'ハッシュ表の大きさ',
    ReservedBytes: '予約したメモリ',
    ReservedHashBytes: 'ハッシュ結合が予約したメモリ',
    LogicalProcessors: '使える論理 CPU',
    StoreRevision: '保存先の版',
    OuterRows: '左の行数',
    InnerRows: '右の行数',
    OuterResidentInputs: '左: 全部がメモリ上にある表',
    OuterPartiallyResidentInputs: '左: 一部がメモリ上にある表',
    OuterEvictedInputs: '左: メモリ上にない表',
    InnerResidentInputs: '右: 全部がメモリ上にある表',
    InnerPartiallyResidentInputs: '右: 一部がメモリ上にある表',
    InnerEvictedInputs: '右: メモリ上にない表',
    OrdinaryHashAllHit: 'ハッシュ結合（全部一致）',
    OrdinaryHashAllMiss: 'ハッシュ結合（一致なし）',
    ReservedHashAllHit: '予約付きハッシュ結合（全部一致）',
    ReservedHashAllMiss: '予約付きハッシュ結合（一致なし）',
    ReservedInt32HashAllHit: '整数キーの予約付きハッシュ結合（全部一致）',
    ReservedInt32HashAllMiss: '整数キーの予約付きハッシュ結合（一致なし）',
    PrimaryKeyAllHit: '主キー探索（全部一致）',
    PrimaryKeyAllMiss: '主キー探索（一致なし）'
};
export const 根拠 = {
    DirectMeasurement: '今回の比較実測',
    PriorMeasurement: '採用時の実測',
    ExecutionShape: '実行条件',
    DerivedFromPriorMeasurement: '以前の実測から算出',
    Configured: 'DB 設定',
    DatabaseSetting: 'DB 設定',
    Observed: '今回の観測',
    ProvenGroupKeyRange: 'SQL で指定されたキーの範囲',
    ProvenSnapshotRowCount: '読み取り時点の表の行数',
    ProvenUpperBound: '読み取り時点の行数とキー範囲から求めた上限',
    SameReadSnapshot: '同じ読み取り時点の値',
    FixedMeasuredMedian: '方式を固定した計測の中央値',
    Estimated: '見積もり',
    ExecutionEnvironment: '実行環境',
    ExecutionBudget: '実行に割り当てた上限',
    ActualReservation: '実際に予約した量',
    LookupArrayPayloadAtBuildCompletion: '表を作り終えた時点の大きさ'
};
export const 単位 = {
    workers: 'ワーカー',
    rows: '行',
    groups: 'グループ',
    trials: '試行',
    tables: '表',
    values: '個',
    bytes: 'バイト',
    revision: ''
};
export const 段階名 = ['元の式', '式の最適化後', '処理のまとめ後', '最終'];
export const 段階キー = ['Original', 'AfterLogicalOptimization', 'AfterPipelineOptimization', 'Final'];
export const 層名 = { Original: '元の式', Selected: '選ばれた処理', OriginalExpression: '式の中身', Optimization: '最適化の記録', GeneratedControl: '生成コードの流れ' };
export const 結果名 = { Succeeded: '成功', Failed: '失敗', Cancelled: '中止', OutcomeUnknown: '不明' };
export const 比較方式 = { Automatic: '自動で選択', Hash: 'ハッシュ結合', PrimaryKey: '主キー探索', ReservedHash: '予約付きハッシュ結合', ReservedHashInt32: '整数キーの予約付きハッシュ結合', ResidentModel: '常駐モデル', DedicatedCalibration: '専用校正' };
/** 校正の応答では、比べた方式と経路がサーバーの列挙の番号で届く。並びは C# の宣言と同じ。 */
export const 比較方式の番号 = ['Automatic', 'Hash', 'PrimaryKey', 'DedicatedCalibration', 'ReservedHash', 'ResidentModel', 'ReservedHashInt32'];
export const 経路の番号 = ['HashSwitchDisabled', 'HashReadOnlyCanonicalUnavailable', 'PrimaryKey', 'EmptyRight', 'HashComparison', 'HashPinned', 'PrimaryKeyPinned', 'EmptyRightPinned', 'HashPinIneligible', 'HashCalibrationMismatch', 'HashCalibrated', 'PrimaryKeyCalibrated', 'HashReserved', 'PrimaryKeyHashReservationDenied', 'PrimaryKeyHashWorkspaceUnavailable', 'PrimaryKeyResidentModel', 'HashResidentModelUnavailable', 'HashResidentModel', 'HashReservedInt32', 'PrimaryKeyInt32HashReservationDenied', 'PrimaryKeyInt32HashWorkspaceUnavailable', 'HashReservedTypedCalibrated', 'PrimaryKeyTypedCalibrated', 'PrimaryKeyTypedHashReservationDenied', 'PrimaryKeyTypedHashWorkspaceUnavailable'];
export const 校正できない理由 = {
    TimeLimit: '制限時間の中で測り終わりませんでした。',
    ResultMismatch: '方式によって結果の行が変わったため、使いませんでした。',
    ReadConditionsChanged: '測っている間に、表の行か設定が変わりました。',
    SnapshotWorkloadUnavailable: '結合が読む行数か、メモリ上にある量を取得できませんでした。',
    NoPositiveSteadyTiming: '2回目以降の時間を測れませんでした。',
    GeneralCalibrationUnavailable: 'この結合は校正の対象外です。',
    GeneralCalibrationWorkloadChanged: '測っている間に、結合が読む行数が変わりました。',
    TypedCompositeWorkloadUnavailable: '複数列のキーの結合が読む行数を取得できませんでした。',
    TypedCompositeWorkloadChanged: '測っている間に、複数列のキーの結合が読む行数が変わりました。'
};
export const 常駐の状態 = {
    EstimatedSelection: '見積もりで選択',
    HitScenariosDisagree: '一致する割合で速い方式が変わるため、選べません',
    SnapshotWorkloadUnavailable: '読む行数を取得できません',
    NonResidentInput: 'メモリ上にない行があります',
    KernelConditionsMismatch: '基礎測定と実行環境が違います',
    JoinKeyShapeUnavailable: '結合キーの型を取得できません',
    InnerRowsOutsideMeasuredRange: '右の行数が基礎測定の範囲外です',
    OrdinaryHashBasisUnavailable: 'ハッシュ結合の基礎測定がありません',
    Int32HashBasisUnavailable: '整数キーのハッシュ結合の基礎測定がありません'
};
/** NUMA ノードへワーカーを固定するかどうかの判断。 */
export const 固定の判断 = {
    CandidateReady: '候補を作りました',
    CandidateChanged: '候補を変えました',
    Learning: '評価中',
    Adopted: '採用',
    Retained: '採用を継続',
    InsufficientImprovement: '短縮の幅が不足',
    NoImprovement: '固定なしより速くない',
    ResultMismatch: '件数が不一致',
    InvalidTiming: '時間を測れない',
    ShapeChanged: '表か走査の条件が変化',
    LogHeadChanged: 'ログの退避の境目が変化',
    SourceUnavailable: '主ログの場所を確認できない',
    DiskReadPossible: 'ディスクから読む可能性がある',
    IndexLocationUnavailable: '索引の場所を取得できない',
    PlacementUnavailable: 'CPU を割り当てられない',
    Stale: '古い判断を破棄'
};
export const 保存先の中身 = { 'store-v2': '共有のデータ', 'wal-v2': '変更の記録 (WAL)', Generation: '公開版のフォルダー', Data: 'DB のフォルダー' };
export const 資源の範囲 = { Host: 'PC 全体', Process: 'Server のプロセス', Query: 'この実行の分', Node: '処理ごと' };
export const 欠測の状態 = { Unsupported: 'この PC では未対応', Missing: '取得できません', Gap: '記録の抜け', NoData: '値なし' };
export const 値の根拠 = { Observed: '観測', Correlated: '時刻から対応づけ', Estimated: '推定', Unknown: '不明' };
export const 記録の保存 = { Queued: '保存待ち', Saved: '保存済み', Dropped: '記録を破棄しました', Failed: '保存できませんでした', Unavailable: '保存先を使えません' };
const 診断の文 = [
    ['ResponseOnly:', 'この記録は、実行の応答だけにあります。'],
    ['Host and process counters', 'PC とプロセスの値には、同時に動いた別の処理も含まれます。'],
    ['Collection overhead', '記録そのものにかかった時間も、経過時間に含みます。'],
    ['NotImplemented: PCIe', 'PCIe の使用率、NUMA の帯域、CPU の性能カウンターは集めていません。'],
    ['Topology describes', '構成は、この OS から見えるものです。仮想の装置は、実物の装置と違うことがあります。'],
    ['SampleLimit:', '件数の上限に達した後の値は省きました。'],
    ['ResponseLimit:', '応答の大きさの上限に合わせて、資源の記録を省きました。'],
    ['GlobalMemoryStatusEx unavailable', 'メモリの使用量を取得できませんでした。'],
    ['Host CPU, disk and NUMA counters are unsupported', 'この OS では、CPU・ディスク・NUMA の使用量を取得できません。'],
    ['NIC counter unavailable', 'ネットワークの使用量を取得できませんでした。'],
    ['Resource lane collection limit reached', '資源の数が上限に達したため、残りを省きました。']
];
/** 収集の診断を文にする。知らない診断は、記録されたまま出す。 */
export const 診断を文に = 診断 => 診断の文.find(([頭]) => 診断.startsWith(頭))?.[1] ?? 診断;
export const 区間名 = { DatabaseGate: '順番待ち', VersionBinding: '版の確認', Preparation: '準備', Execution: '実行', Materialization: '結果の取り出し' };
export const 区切り名 = { Started: '開始', GateAcquired: '順番が来た', IdentityBound: '版が決まった', FirstOutput: '最初の行', Sample: '途中', Completed: '終了' };
/** 記録された名前を文にする。無ければ名前のまま返す。 */
export const 文にする = (表, 名, 種類の名) => 表[種類の名 + ':' + 名] ?? 表[名] ?? 名;
