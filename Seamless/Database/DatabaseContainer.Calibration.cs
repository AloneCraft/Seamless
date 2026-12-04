using System.Collections.Immutable;
using System.Diagnostics;
using System.Threading.Channels;
using Seamless.Database.Gateway.Hosting;

namespace Seamless.Database;

public abstract partial class DatabaseContainer{
    private readonly 校正制御 生成クエリの校正制御;
    internal Action<int,CancellationToken>? 校正の進捗を通知する{get;set;}

    /// <summary>生成されたインスタンス API に校正モードを公開する。</summary>
    protected CalibrationMode GeneratedCalibrationMode{
        get=>this.生成クエリの校正制御.校正方式;
        set=>this.生成クエリの校正制御.校正方式=value;
    }

    /// <summary>生成されたビュー定義とその展開済み計画を校正する。</summary>
    protected DatabaseViewCalibrationResult CalibrateGeneratedView(DatabaseQuery 対象クエリ){
        return this.公開ビューを校正する(対象クエリ,default);
    }

    internal DatabaseViewCalibrationResult 公開ビューを校正する(DatabaseQuery 対象クエリ,CancellationToken 取消トークン,
        (int OperatorId,string Site)[]? 校正候補一覧=null){
        this.EnsureAvailable();
        this.取引中の校正を拒否する();
        return this.生成クエリの校正制御.校正する(対象クエリ,校正候補一覧??対象クエリ.GetCalibrationSites?.Invoke()??[],取消トークン);
    }

    private void 取引中の校正を拒否する(){
        if(this.ambientReadSession.Value is not null||this.ambientTransaction.Value is not null||this.sharedCoordinator?.HasCurrentTransaction==true){
            throw new InvalidOperationException("Finish the current transaction or read session before calibrating a view.");
        }
    }

    internal IDisposable? 前景処理を開始する(){
        if(this.Options.TransactionHistory is not null||this.Options.PreparedTransactionWal||this.Options.GatewayProfile is not null){return null;}
        return this.生成クエリの校正制御.前景処理を開始する();
    }
    internal void 管理側の校正モードを設定する(bool 自動校正か)=>this.生成クエリの校正制御.方式を設定する(
        自動校正か?CalibrationMode.AutomaticWhenIdle:CalibrationMode.Manual,外部で開始を調整するか:true);
    internal 前景クエリの活動.校正リース? 管理側の校正を開始できるか()=>this.生成クエリの校正制御.自動校正を開始できるか();
    internal IDisposable 管理側の校正処理に入る()=>this.生成クエリの校正制御.校正処理に入る();

    private readonly Guid メモリDBの校正識別子=Guid.NewGuid();

    internal DB校正位置? DBインスタンスの校正位置を読む(string[]? 依存ストレージ範囲=null){
        if(this.Options.StorageMode==DatabaseStorageMode.Memory&&this.Options.GatewayProfile is null&&
            this.sharedCoordinator is{SupportsTableAdmission:true} 取引調整器&&(取引調整器.HasCurrentTransaction||this.HasPlainReadSnapshot)){
            return new(this.メモリDBの校正識別子,取引調整器.DataRevision,"");
        }
        return this.ReadCalibrationPosition(依存ストレージ範囲);
    }

    internal static bool 校正の検証条件と一致するか(DatabaseJoinBenchmarkResult 計測結果,int 演算ID,
        DB校正位置? 比較時の校正位置,long? 設定版)=>計測結果.照合の結果 is{} 検証結果&&計測結果.専用校正の計測結果?.Profile is not null&&
        比較時の校正位置 is not null&&比較時の校正位置==計測結果.計測時の校正位置&&計測結果.Trials.All(試行=>試行.OperatorId==演算ID)&&
        (設定版??0)==(検証結果.PreferenceRevision??0);

    internal bool 結合校正を公開できるか(string 演算箇所,結合校正の計測結果 計測結果,結合校正の検証結果 検証結果,
        DB校正位置 比較時の校正位置,string[]? 依存ストレージ範囲){
        if(計測結果.Profile is not{} 校正値||(this.実行時の校正設定?.設定版??0)!=(検証結果.PreferenceRevision??0)||
            校正値.Input.LogicalProcessors!=Environment.ProcessorCount||校正値.Input.MemoryLimitBytes!=this.ExecutionResources.Budget.MemoryLimitBytes){
            return false;
        }
        this.ExecutionResources.Budget.結合校正を公開する(this.GetType().Assembly,演算箇所,校正値 with{
            Input=校正値.Input with{StoreRevision=this.ReadStoreRevision},VerifiedPreferenceRevision=検証結果.PreferenceRevision??0,
            StorageScope=比較時の校正位置.StorageScopeFingerprint is null?null:依存ストレージ範囲?.ToImmutableHashSet(StringComparer.Ordinal)
        });
        return true;
    }

    private sealed class 校正制御:IDisposable{
        private static readonly TimeSpan 一周の制限時間=TimeSpan.FromSeconds(60);
        private readonly DatabaseContainer 対象DB;
        private readonly 前景クエリの活動 校正活動=new();
        private readonly AsyncLocal<bool> 校正中か=new();
        private readonly object 状態の排他制御=new();
        private readonly CancellationTokenSource 停止要求=new();
        private readonly Channel<bool> 校正待ち通知=Channel.CreateBounded<bool>(new BoundedChannelOptions(1){SingleReader=true,FullMode=BoundedChannelFullMode.DropWrite});
        // 全てのアクセスは DB インスタンスの校正リースを取得した処理が行う。
        private readonly Dictionary<string,(DB校正位置 Position,long? Preference,bool Adopted)> 完了済み校正=new(StringComparer.Ordinal);
        private readonly Dictionary<string,結合校正チェックポイント> 試行のチェックポイント=new(StringComparer.Ordinal);
        private readonly Dictionary<string,DatabaseOperatorCalibrationResult> 不一致の結果=new(StringComparer.Ordinal);
        private readonly Dictionary<DatabaseQuery,TaskCompletionSource<DatabaseViewCalibrationResult>> 手動校正要求=new();
        private Task? 自動校正の処理;
        private int 校正モード値;
        private bool 破棄済みか;

        internal 校正制御(DatabaseContainer 対象DB){
            this.対象DB=対象DB;
            this.校正活動.前景処理の終了通知+=this.校正の開始を通知する;
        }

        internal CalibrationMode 校正方式{
            get=>(CalibrationMode)Volatile.Read(ref this.校正モード値);
            set=>this.方式を設定する(value,外部で開始を調整するか:false);
        }

        internal void 方式を設定する(CalibrationMode 指定した方式,bool 外部で開始を調整するか){
            if(!Enum.IsDefined(指定した方式)){throw new ArgumentOutOfRangeException("value");}
            lock(this.状態の排他制御){
                ObjectDisposedException.ThrowIf(this.破棄済みか,this.対象DB);
                if(this.校正方式==指定した方式){return;}
                Volatile.Write(ref this.校正モード値,(int)指定した方式);
                if(指定した方式==CalibrationMode.Manual){this.校正活動.校正を中断する();return;}
                if(外部で開始を調整するか){return;}
                if(this.自動校正の処理 is null){
                    using(ExecutionContext.SuppressFlow()){this.自動校正の処理=Task.Run(this.自動校正を実行する);}
                }
                this.校正の開始を通知する();
            }
        }

        internal IDisposable? 前景処理を開始する()=>this.校正中か.Value?null:this.校正活動.前景クエリを始める();
        internal 前景クエリの活動.校正リース? 自動校正を開始できるか(){
            lock(this.状態の排他制御){
                if(this.破棄済みか||this.校正方式!=CalibrationMode.AutomaticWhenIdle){return null;}
                return this.校正活動.校正を開始できるか();
            }
        }
        internal IDisposable 校正処理に入る(){
            this.校正中か.Value=true;
            return new 校正中の印(this.校正中か);
        }
        private sealed class 校正中の印(AsyncLocal<bool> 校正中の状態):IDisposable{public void Dispose()=>校正中の状態.Value=false;}

        private void 校正の開始を通知する(){
            if(this.校正方式==CalibrationMode.AutomaticWhenIdle){this.校正待ち通知.Writer.TryWrite(true);}
        }

        internal DatabaseViewCalibrationResult 校正する(DatabaseQuery 対象クエリ,(int OperatorId,string Site)[] 校正候補一覧,CancellationToken 取消トークン){
            if(校正候補一覧.Length==0){return new([]);}
            取消トークン.ThrowIfCancellationRequested();
            CancellationTokenSource? 要求の有効期間=null;
            TaskCompletionSource<DatabaseViewCalibrationResult> 一時保存先;
            lock(this.状態の排他制御){
                ObjectDisposedException.ThrowIf(this.破棄済みか,this.対象DB);
                if(!this.手動校正要求.TryGetValue(対象クエリ,out 一時保存先!)){
                    一時保存先=new(TaskCreationOptions.RunContinuationsAsynchronously);
                    要求の有効期間=CancellationTokenSource.CreateLinkedTokenSource(取消トークン,this.停止要求.Token);
                    this.手動校正要求.Add(対象クエリ,一時保存先);
                }
            }
            if(要求の有効期間 is not null){
                using var 有効期間=要求の有効期間;
                try{
                    // 明示要求は進行中の自動試行を中断し、後始末の完了後に計測を開始する。
                    using var 要求=this.校正活動.前景クエリを始める();
                    一時保存先.TrySetResult(this.手動校正する(対象クエリ,校正候補一覧,有効期間.Token).GetAwaiter().GetResult());
                }catch(OperationCanceledException){一時保存先.TrySetCanceled(有効期間.Token);}
                catch(Exception 例外){一時保存先.TrySetException(例外);}
                finally{lock(this.状態の排他制御){this.手動校正要求.Remove(対象クエリ);}}
            }
            return 一時保存先.Task.WaitAsync(取消トークン).GetAwaiter().GetResult();
        }

        private readonly SemaphoreSlim 手動校正の排他制御=new(1,1);

        private async Task<DatabaseViewCalibrationResult> 手動校正する(DatabaseQuery 対象クエリ,(int OperatorId,string Site)[] 校正候補一覧,
            CancellationToken 取消トークン){
            await this.手動校正の排他制御.WaitAsync(取消トークン).ConfigureAwait(false);
            try{
                await this.校正活動.校正の終了を待つ(取消トークン).ConfigureAwait(false);
                this.校正中か.Value=true;
                var 結果一覧=new List<DatabaseOperatorCalibrationResult>(校正候補一覧.Length);
                foreach(var 候補 in 校正候補一覧){
                    using var 試行=CancellationTokenSource.CreateLinkedTokenSource(取消トークン);
                    試行.CancelAfter(一周の制限時間);
                    try{結果一覧.Add(this.校正値を測定する(対象クエリ,候補,試行.Token));}
                    catch(OperationCanceledException) when(!取消トークン.IsCancellationRequested){結果一覧.Add(new(候補.OperatorId,Guid.Empty,null,"TimeLimit",null));break;}
                    if(結果一覧[^1].UnavailableReason=="ResultMismatch"){break;}
                }
                return new(結果一覧.ToArray());
            }finally{this.校正中か.Value=false;this.手動校正の排他制御.Release();}
        }

        private async Task 自動校正を実行する(){
            var 取消=this.停止要求.Token;
            try{
                await foreach(var _ in this.校正待ち通知.Reader.ReadAllAsync(取消).ConfigureAwait(false)){
                    if(this.校正方式!=CalibrationMode.AutomaticWhenIdle){continue;}
                    var クエリ一覧=this.対象DB.Queries.Select(クエリ=>(Query:クエリ,Sites:クエリ.GetCalibrationSites?.Invoke()??[]))
                        .Where(項目=>項目.Sites.Length!=0).ToArray();
                    var 周回数=クエリ一覧.Select(項目=>項目.Sites.Length).DefaultIfEmpty().Max();
                    var 停止したクエリ一覧=new HashSet<DatabaseQuery>();
                    for(var 周回番号=0;周回番号<周回数;周回番号++){
                        foreach(var 項目 in クエリ一覧){
                            if(周回番号>=項目.Sites.Length||停止したクエリ一覧.Contains(項目.Query)){continue;}
                            await this.校正活動.前景処理が終わるまで待つ(取消).ConfigureAwait(false);
                            if(this.校正方式!=CalibrationMode.AutomaticWhenIdle){break;}
                            var リース=this.自動校正を開始できるか();
                            if(リース is null){this.校正の開始を通知する();break;}
                            await using var 枠=リース;
                            using var 試行=CancellationTokenSource.CreateLinkedTokenSource(取消,リース.中断トークン);
                            試行.CancelAfter(一周の制限時間);
                            var 候補=項目.Sites[周回番号];
                            this.校正中か.Value=true;
                            try{
                                using(var 読取処理=this.対象DB.BeginReadSession(試行.Token)){
                                    var 校正位置=this.対象DB.DBインスタンスの校正位置を読む();
                                    if(校正位置 is not null&&this.完了済み校正.TryGetValue(候補.Site,out var 直前の値)&&
                                        直前の値.Position==校正位置&&直前の値.Preference==this.対象DB.実行時の校正設定?.設定版&&
                                        (!直前の値.Adopted||this.対象DB.ExecutionResources.Budget.公開済み結合校正?.箇所別の校正値.ContainsKey(候補.Site)==true)){
                                        continue;
                                    }
                                }
                                if(this.校正値を測定する(項目.Query,候補,試行.Token).UnavailableReason=="ResultMismatch"){停止したクエリ一覧.Add(項目.Query);}
                            }catch(OperationCanceledException) when(!取消.IsCancellationRequested){停止したクエリ一覧.Add(項目.Query);}
                            catch(Exception 例外) when(!取消.IsCancellationRequested){
                                停止したクエリ一覧.Add(項目.Query);
                                Trace.TraceError("Database calibration failed for {0}: {1}",項目.Query.Name,例外);
                            }finally{this.校正中か.Value=false;}
                        }
                    }
                }
            }catch(OperationCanceledException) when(取消.IsCancellationRequested){}
        }

        private DatabaseOperatorCalibrationResult 校正値を測定する(DatabaseQuery 対象クエリ,(int OperatorId,string Site) 校正候補,CancellationToken 取消トークン){
            if(this.不一致の結果.TryGetValue(校正候補.Site,out var 不一致)){return 不一致;}
            var 実行ID=Guid.NewGuid();
            Trace.TraceInformation("Database calibration started: {0} {1} {2}",実行ID,対象クエリ.Name,校正候補.OperatorId);
            try{
                var 結果=DatabaseJoinBenchmark.DBインスタンスの校正値を測定する(対象クエリ,this.対象DB,校正候補.Site,取消トークン,
                    this.試行のチェックポイント.GetValueOrDefault(校正候補.Site),チェックポイント=>{
                        if(チェックポイント is null){this.試行のチェックポイント.Remove(校正候補.Site);}
                        else{
                            this.試行のチェックポイント[校正候補.Site]=チェックポイント;
                            this.対象DB.校正の進捗を通知する?.Invoke(チェックポイント.Trials.Length,取消トークン);
                        }
                    });
                取消トークン.ThrowIfCancellationRequested();
                using var 読取処理=this.対象DB.BeginReadSession(取消トークン);
                var 校正位置=this.対象DB.DBインスタンスの校正位置を読む();
                var 更新版=this.対象DB.実行時の校正設定?.設定版;
                var 識別子=校正の検証条件と一致するか(結果,校正候補.OperatorId,校正位置,更新版)&&
                    this.対象DB.結合校正を公開できるか(校正候補.Site,結果.専用校正の計測結果!,結果.照合の結果!,校正位置!,null)
                    ?結果.専用校正の計測結果!.Profile!.ComparisonId:null;
                if(校正位置 is not null){this.完了済み校正[校正候補.Site]=(校正位置,更新版,識別子 is not null);}
                this.試行のチェックポイント.Remove(校正候補.Site);
                Trace.TraceInformation("Database calibration completed: {0} {1} reused={2}",実行ID,識別子,結果.再利用した定常試行数);
                return new(校正候補.OperatorId,実行ID,識別子,識別子 is null?結果.専用校正の計測結果?.UnavailableReason??"ReadConditionsChanged":null,結果);
            }catch(結合の結果不一致例外){
                this.試行のチェックポイント.Remove(校正候補.Site);
                this.対象DB.ExecutionResources.Budget.結合校正を失効させる(校正候補.Site);
                var 却下した結果=new DatabaseOperatorCalibrationResult(校正候補.OperatorId,実行ID,null,"ResultMismatch",null);
                this.不一致の結果.Add(校正候補.Site,却下した結果);
                return 却下した結果;
            }catch(OperationCanceledException) when(取消トークン.IsCancellationRequested){
                Trace.TraceInformation("Database calibration interrupted: {0}",実行ID);
                throw;
            }
        }

        public void Dispose(){
            Task? 一時保存先;
            lock(this.状態の排他制御){
                if(this.破棄済みか){return;}
                this.破棄済みか=true;
                this.校正活動.前景処理の終了通知-=this.校正の開始を通知する;
                this.校正待ち通知.Writer.TryComplete();
                一時保存先=this.自動校正の処理;
            }
            this.停止要求.Cancel();
            try{
                一時保存先?.GetAwaiter().GetResult();
                this.手動校正の排他制御.Wait();
            }finally{this.停止要求.Dispose();}
        }
    }
}
