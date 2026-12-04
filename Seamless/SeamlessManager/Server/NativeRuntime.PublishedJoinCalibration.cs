using System.Collections.Concurrent;
using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Execution;

namespace Seamless.Management.Server;

public sealed partial class ManagementService{
    internal Task<公開結合校正試行?> 公開結合校正を実行する(string 定義ID,string オブジェクトID,TimeSpan 上限,
        CancellationToken 取消トークン=default,Action<結合校正チェックポイント,CancellationToken>? 定常試行の進捗を受け取る=null)=>
        this.runtime.公開結合校正を実行する(定義ID,オブジェクトID,上限,取消トークン,定常試行の進捗を受け取る:定常試行の進捗を受け取る);
    internal void 公開結合校正ワーカーを開始する()=>this.runtime.公開結合校正ワーカーを開始する();
}

internal sealed partial class NativeRuntime{
    private 公開結合校正ワーカー? 公開結合校正の実行担当;
    private readonly ConcurrentDictionary<string,bool> 公開DBの自動校正設定=new(StringComparer.Ordinal);
    private readonly Dictionary<string,(公開校正予約 Reservation,公開校正対象[] Targets)> 公開結合校正対象一覧=new(StringComparer.Ordinal);

    internal void 公開結合校正ワーカーを開始する(){
        this.公開結合校正の実行担当??=new(this.store,this.公開結合校正の対象を探す,
            (対象,制限,取消)=>this.公開結合校正を実行する(対象.DefinitionId,対象.ObjectId,制限,取消,対象));
    }

    internal bool 公開時の自動校正を使うか(string 定義ID)=>this.公開DBの自動校正設定.GetValueOrDefault(定義ID,true);

    internal void 公開時の自動校正を設定する(string 定義ID,bool 自動校正か){
        this.公開DBの自動校正設定[定義ID]=自動校正か;
        if(this.databases.TryGetValue(定義ID,out var DBインスタンス)){DBインスタンス.Database.管理側の校正モードを設定する(自動校正か);}
        if(自動校正か){this.store.公開校正の開始を通知する(定義ID);}
    }

    private void 手動の公開校正を保存する(DefinitionVersion 公開版,DatabaseQuery 対象クエリ,DatabaseContainer 対象DB,
        ExecutionPlanDocument[] 計画一覧,DatabaseViewCalibrationResult 結果,DateTimeOffset 開始時刻){
        if(this.store.公開校正の予約を読む(公開版.Definition.Id) is not{} メモリ予約||
            メモリ予約.Version!=公開版.Version||メモリ予約.ArtifactHash!=公開版.ArtifactHash){return;}
        var 校正候補箇所=対象クエリ.GetCalibrationSites?.Invoke();
        var 対象一覧=公開校正対象.校正できる結合を探す(公開版,対象クエリ.Name,計画一覧)
            .Where(対象=>校正候補箇所 is null||校正候補箇所.Any(演算箇所=>演算箇所.OperatorId==対象.OperatorId&&演算箇所.Site==対象.Site)).ToArray();
        var 実行環境=公開結合校正の実行環境.現在の環境を取得する();
        var 先行試行=new List<公開結合校正の先行結果>();
        foreach(var 対象 in 対象一覧){
            var 項目=結果.Operators.SingleOrDefault(値=>値.OperatorId==対象.OperatorId);
            if(項目 is null){break;}
            if(項目.UnavailableReason=="ResultMismatch"){
                this.store.公開結合校正の試行を保存する(メモリ予約,new(項目.RunId,対象,公開結合校正の状態.結果不一致,
                    開始時刻,null,実行環境,null,null,項目.UnavailableReason){Round=先行試行.Count+1,EarlierComparisons=先行試行.ToArray()});
                break;
            }
            if(項目 is not{CalibrationId:not null,Comparison:{専用校正の計測結果:{} 計測記録,照合の結果:{} 検証結果,計測時の校正位置:{} 校正位置}}){
                先行試行.Add(校正の根拠を読む(対象DB,対象.Site));
                continue;
            }
            var 試行記録=new 公開結合校正試行(項目.RunId,対象,公開結合校正の状態.検証済み,
                開始時刻,校正位置,実行環境,計測記録,検証結果,null){
                Round=先行試行.Count+1,EarlierComparisons=先行試行.ToArray(),ReusedSteadyTrials=項目.Comparison.再利用した定常試行数
            };
            if(!this.store.公開結合校正の試行を保存する(メモリ予約,試行記録)){break;}
            先行試行.Add(校正の根拠を読む(対象DB,対象.Site));
        }
    }

    private 公開校正対象[] 公開結合校正の対象を探す(string 定義ID,CancellationToken 取消トークン)=>
        this.WithDatabaseIdentity(定義ID,取消トークン,()=>{
            if(!this.公開時の自動校正を使うか(定義ID)||this.store.公開校正の予約を読む(定義ID) is not{} メモリ予約||
                this.store.Read<DefinitionVersion>("active",定義ID) is not{} 版||メモリ予約.Version!=版.Version||
                メモリ予約.ArtifactHash!=版.ArtifactHash)
                return [];
            if(this.公開結合校正対象一覧.TryGetValue(定義ID,out var 取得済み対象)&&取得済み対象.Reservation==メモリ予約)
                return 取得済み対象.Targets;
            // 成果物の計画で候補を絞る。実データを開くのは個々の試行の中で行う。
            using var 公開成果物=this.ReadArtifact(版);
            var 計画一覧=公開成果物.Result.Plans;
            var 校正対象一覧=校正対象を探す();
            this.公開結合校正対象一覧[定義ID]=(メモリ予約,校正対象一覧);
            return 校正対象一覧;

            公開校正対象[] 校正対象を探す(){
                if(!計画一覧.Any(計画=>計画.Nodes.Any(ノード=>ノード.Properties.GetValueOrDefault("OptimizationDecision.TypedCompositeCalibration")=="ReadSnapshot"||
                    ノード.Properties.GetValueOrDefault("OptimizationDecision.Calibration")=="ReadSnapshot")))
                    return [];
                var 読み込みコンテキスト=new ManagedLoadContext(imported:公開成果物.ImportedBuild);
                try{
                    using var アセンブリイメージ=new MemoryStream(公開成果物.AssemblyBytes,false);
                    var 項目記録=読み込みコンテキスト.LoadFromStream(アセンブリイメージ).GetType(版.Definition.EntryType,true)!;
                    if(DatabaseTableDeclaration.ReadDirectSets(項目記録).Any())
                        return [];
                    return NativeCatalog.Read(項目記録,版).Where(項目=>項目.Details.Parameters.Length==0
                            &&項目.Details.Object.Kind is "View" or "TableFunction").Select(項目=>項目.Details.Object.Id)
                        .Order(StringComparer.Ordinal).SelectMany(オブジェクトID=>公開校正対象.校正できる結合を探す(版,オブジェクトID,計画一覧)).ToArray();
                }finally{読み込みコンテキスト.Unload();}
            }
        });

    internal async Task<公開結合校正試行?> 公開結合校正を実行する(string 定義ID,string オブジェクトID,TimeSpan 制限時間,
        CancellationToken 取消トークン,公開校正対象? 自動実行の指定=null,Action<結合校正チェックポイント,CancellationToken>? 定常試行の進捗を受け取る=null){
        if(制限時間<=TimeSpan.Zero){throw new ArgumentOutOfRangeException("limit");}
        取消トークン.ThrowIfCancellationRequested();
        if(自動実行の指定 is not null&&!this.公開時の自動校正を使うか(定義ID)){return null;}
        if(this.store.公開校正の予約を読む(定義ID) is not{} メモリ予約)
            return null;
        await using var 校正活動=this.store.前景クエリの活動状態.校正を開始できるか();
        if(校正活動 is null)
            return null;
        using var 試行=CancellationTokenSource.CreateLinkedTokenSource(校正活動.中断トークン,取消トークン);
        試行.CancelAfter(制限時間);
        var 排他制御=this.Gate("db:"+定義ID);
        var 取得できたか=false;
        公開校正対象? 対象=null;
        var 周回番号=1;
        公開結合校正の先行結果[] 先行比較=[];
        公開結合校正の先行結果[] 固定指定一覧=[];
        結合校正チェックポイント? 途中経過=null;
        公開結合校正試行? 中断した試行=null;
        公開結合校正試行? 再開元=null;
        string[]? 対象ストレージ範囲=null;
        var 実行ID=Guid.NewGuid();
        var 開始時刻=DateTimeOffset.UtcNow;
        var 実行環境=公開結合校正の実行環境.現在の環境を取得する();
        try{
            await 排他制御.WaitAsync(試行.Token).ConfigureAwait(false);
            取得できたか=true;
            if(this.store.公開校正の予約を読む(定義ID)!=メモリ予約||
                this.store.Read<DefinitionVersion>("active",定義ID) is not{} 版||版.Version!=メモリ予約.Version||
                版.ArtifactHash!=メモリ予約.ArtifactHash)
                return null;
            this.RequireNoStoreMove(定義ID);
            var DBインスタンス=this.Open(版);
            var データベース=DBインスタンス.Database;
            await using var DB校正活動=自動実行の指定 is null?null:データベース.管理側の校正を開始できるか();
            if(自動実行の指定 is not null&&DB校正活動 is null){return null;}
            using var DB校正の取消=DB校正活動?.中断トークン.Register(()=>_ =試行.CancelAsync());
            using var DB校正の実行=データベース.管理側の校正処理に入る();
            if(DatabaseTableDeclaration.ReadDirectSets(データベース.GetType()).Any())
                return null;
            var クエリ=データベース.Queries.SingleOrDefault(比較する項目=>比較する項目.Name==オブジェクトID);
            if(クエリ is null||!DatabaseJoinBenchmark.引数なしの結果を比較できるか(クエリ))
                return null;
            var 校正対象一覧=公開校正対象.校正できる結合を探す(版,オブジェクトID,DBインスタンス.Compiled.Result.Plans);
            var 位置=自動実行の指定 is null?0:Array.IndexOf(校正対象一覧,自動実行の指定);
            if(位置<0||位置>=校正対象一覧.Length)
                return null;
            対象=校正対象一覧[位置];
            周回番号=位置+1;
            先行比較=校正対象一覧.Take(位置).Select(比較する項目=>校正の根拠を読む(データベース,比較する項目.Site)).ToArray();
            var 以前の値=this.store.公開結合校正の試行を読む(対象);
            if(以前の値?.State==公開結合校正の状態.結果不一致)
                return 以前の値;
            対象ストレージ範囲=以前の値?.StorageScope??PublishedSqlObjects.ReadCalibrationStorageScope(データベース.GetType(),クエリ,試行.Token);
            using(var 読取処理=データベース.BeginReadSession(試行.Token)){
                if(以前の値 is not null&&以前の値.Round==周回番号&&以前の値.EarlierComparisons.SequenceEqual(先行比較)&&
                    検証済み校正を公開する(データベース,以前の値,データベース.ReadCalibrationPosition(対象ストレージ範囲),実行環境))
                    return 以前の値;
            }
            foreach(var 項目 in 校正対象一覧.Skip(位置)){データベース.ExecutionResources.Budget.結合校正を失効させる(項目.Site);}
            if(データベース.ExecutionResources.Budget.結合方式の固定指定 is{} 有効な固定指定&&ReferenceEquals(有効な固定指定.公開アセンブリ,データベース.GetType().Assembly)){
                固定指定一覧=有効な固定指定.箇所別の方式.OrderBy(試行の組=>試行の組.Key,StringComparer.Ordinal)
                    .Select(試行の組=>new 公開結合校正の先行結果(試行の組.Key,null,試行の組.Value)).ToArray();
            }
            結合校正チェックポイント? 再開用の記録=null;
            if(this.store.再開できる公開結合校正を読む(対象) is{State:公開結合校正の状態.中断} 直前の値&&
                直前の値.Round==周回番号&&直前の値.Environment==実行環境&&直前の値.EarlierComparisons.SequenceEqual(先行比較)&&
                直前の値.CheckpointPins.SequenceEqual(固定指定一覧)){
                再開元=直前の値;
                再開用の記録=直前の値.Checkpoint;
            }
            var 計測済み=DatabaseJoinBenchmark.DBインスタンスの校正値を測定する(クエリ,データベース,対象.Site,試行.Token,再開用の記録,比較する途中経過=>{
                途中経過=比較する途中経過;
                if(比較する途中経過 is not null){定常試行の進捗を受け取る?.Invoke(比較する途中経過,試行.Token);}
            },対象ストレージ範囲);
            試行.Token.ThrowIfCancellationRequested();
            using var 検証用読取=データベース.BeginReadSession(試行.Token);
            var 校正位置=データベース.ReadCalibrationPosition(対象ストレージ範囲);
            var 計測結果=計測済み.専用校正の計測結果;
            var 検証条件が一致したか=対象.OperatorId is{} 演算ID&&DatabaseContainer.校正の検証条件と一致するか(
                計測済み,演算ID,校正位置,データベース.実行時の校正設定?.設定版);
            Guid? 再開元の実行ID=null;
            if(計測済み.再利用した定常試行数>0){再開元の実行ID=再開元?.RunId;}
            var 結果=new 公開結合校正試行(実行ID,対象,検証条件が一致したか?公開結合校正の状態.検証済み:公開結合校正の状態.保留,
                開始時刻,計測済み.計測時の校正位置,実行環境,計測結果,計測済み.照合の結果,検証条件が一致したか?null:計測結果?.UnavailableReason??"ReadConditionsChanged"){
                Round=周回番号,StorageScope=対象ストレージ範囲,EarlierComparisons=先行比較,ReusedSteadyTrials=計測済み.再利用した定常試行数,ResumedFromRunId=再開元の実行ID
            };
            試行.Token.ThrowIfCancellationRequested();
            if(!this.store.公開結合校正の試行を保存する(メモリ予約,結果))
                return null;
            if(検証条件が一致したか){検証済み校正を公開する(データベース,結果,校正位置,実行環境);}
            return 結果;
        }catch(結合の結果不一致例外) when(対象 is not null){
            var 結果=new 公開結合校正試行(実行ID,対象,公開結合校正の状態.結果不一致,開始時刻,null,
                実行環境,null,null,"ResultMismatch"){Round=周回番号,EarlierComparisons=先行比較};
            this.store.公開結合校正の試行を保存する(メモリ予約,結果);
            if(this.databases.TryGetValue(定義ID,out var 現在値)){
                現在値.Database.ExecutionResources.Budget.結合校正を失効させる(対象.Site);
            }
            return 結果;
        }catch(OperationCanceledException) when(試行.IsCancellationRequested){
            if(対象 is not null){
                var 理由="TimeLimit";
                if(取消トークン.IsCancellationRequested){理由="Cancelled";}
                else if(校正活動.中断トークン.IsCancellationRequested){理由="ForegroundQuery";}
                var 再利用した試行数=0;
                Guid? 再開元の実行ID=null;
                if(再開元?.Checkpoint?.Trials is{Length:>0} 古い試行&&途中経過?.Trials is{Length:>0} 新しい試行&&
                    古い試行[0].ExecutionId==新しい試行[0].ExecutionId){
                    再利用した試行数=古い試行.Length;
                    再開元の実行ID=再開元.RunId;
                }
                中断した試行=new(実行ID,対象,公開結合校正の状態.中断,開始時刻,途中経過?.Position,実行環境,null,null,理由){
                    Round=周回番号,StorageScope=対象ストレージ範囲,EarlierComparisons=先行比較,CheckpointPins=固定指定一覧,Checkpoint=途中経過,
                    ReusedSteadyTrials=再利用した試行数,ResumedFromRunId=再開元の実行ID
                };
            }
            取消トークン.ThrowIfCancellationRequested();
            return 中断した試行;
        }finally{
            if(取得できたか){排他制御.Release();}
            if(中断した試行 is not null){this.store.公開結合校正の試行を保存する(メモリ予約,中断した試行);}
        }

    }

    private void 公開結合校正を復元する(DefinitionVersion 公開版,DatabaseContainer 対象DB){
        var 試行履歴=this.store.公開結合校正の試行一覧を読む(公開版);
        if(試行履歴.Length==0)
            return;
        var 実行環境=公開結合校正の実行環境.現在の環境を取得する();
        using var 読取処理=対象DB.BeginReadSession();
        var 位置一覧=new Dictionary<(string ObjectId,string? ScopeFingerprint),DB校正位置?>();
        foreach(var 試行記録 in 試行履歴.OrderBy(項目=>項目.Round)){
            if(試行記録.State!=公開結合校正の状態.検証済み||試行記録.Environment!=実行環境){continue;}
            var キー=(試行記録.Target.ObjectId,試行記録.Position?.StorageScopeFingerprint);
            if(!位置一覧.TryGetValue(キー,out var 校正位置)){
                校正位置=対象DB.ReadCalibrationPosition(試行記録.StorageScope);
                位置一覧.Add(キー,校正位置);
            }
            検証済み校正を公開する(対象DB,試行記録,校正位置,実行環境);
        }
    }

    private static bool 検証済み校正を公開する(DatabaseContainer 対象DB,公開結合校正試行 校正試行,
        DB校正位置? 位置,公開結合校正の実行環境 実行環境){
        if(校正試行.State!=公開結合校正の状態.検証済み||位置 is null||位置!=校正試行.Position||実行環境!=校正試行.Environment||
            校正試行.Verification is not{} 検証結果||校正試行.Timing is not{Profile:not null} 校正値||
            校正試行.EarlierComparisons.Any(項目=>項目!=校正の根拠を読む(対象DB,項目.Site)))
            return false;
        return 対象DB.結合校正を公開できるか(校正試行.Target.Site,校正値,検証結果,位置,校正試行.StorageScope);
    }

    private static 公開結合校正の先行結果 校正の根拠を読む(DatabaseContainer 対象DB,string 演算箇所){
        var 予算=対象DB.ExecutionResources.Budget;
        var アセンブリ=対象DB.GetType().Assembly;
        var 方式比較=予算.公開済み結合校正 is{} 校正一覧&&ReferenceEquals(校正一覧.公開アセンブリ,アセンブリ)
            ?校正一覧.箇所別の校正値.GetValueOrDefault(演算箇所)?.ComparisonId:null;
        ImportedJoinComparisonMode? 固定指定=null;
        if(予算.結合方式の固定指定 is{} 固定指定一覧&&ReferenceEquals(固定指定一覧.公開アセンブリ,アセンブリ)&&固定指定一覧.箇所別の方式.TryGetValue(演算箇所,out var 方式)){固定指定=方式;}
        return new(演算箇所,方式比較,固定指定);
    }
}
