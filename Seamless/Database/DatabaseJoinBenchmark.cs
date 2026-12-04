using System.Buffers.Binary;
using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using Seamless.Execution;
using Seamless.Transactions;

namespace Seamless.Database;

public sealed record DatabaseJoinBenchmarkTrial(Guid ExecutionId,ImportedJoinComparisonMode Mode,ImportedJoinLookupRoute Route,
    int Iteration,double Milliseconds,long ThreadAllocatedBytes){
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? OperatorId{get;init;}
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? ReservedMemoryBytes{get;init;}
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ResidentJoinDecision? ResidentDecision{get;init;}
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? TypedCompositeProbe{get;init;}
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? PeakBudgetMemoryBytes{get;init;}
}

public sealed record DatabaseJoinBenchmarkResult(long Rows,DatabaseJoinBenchmarkTrial[] Trials){
    internal 結合校正の計測結果? 専用校正の計測結果{get;init;}
    internal 結合のストレージ観測記録[]? ストレージの観測記録{get;init;}
    internal ResidentJoinKernelProfile? 常駐結合の基礎計測結果{get;init;}
    internal JoinLookupStageObservation[]? 探索段階の観測記録{get;init;}
    internal 結合校正の検証結果? 照合の結果{get;init;}
    internal DB校正位置? 計測時の校正位置{get;init;}
    internal int 再利用した定常試行数{get;init;}
}
internal sealed record 結合校正チェックポイント(DB校正位置 Position,取り込み結合校正入力 Input,
    long? PreferenceRevision,double DelayPercent,long AvailableMemoryBytes,long ReservedBytes,long HashLookupPayloadBytes,
    long Rows,byte[] ResultDigest,DatabaseJoinBenchmarkTrial[] Trials);
internal sealed record 結合校正の検証結果(Guid BaselineExecutionId,Guid SelectedExecutionId,
    ImportedJoinLookupRoute ActualRoute,long Rows,string ResultDigest,long? PreferenceRevision);
internal sealed class 結合の結果不一致例外():Exception("The view results differ in values, occurrences, or order.");
internal sealed record 結合校正の計測結果(double ElapsedMilliseconds,DatabaseJoinBenchmarkTrial[] Trials,
    取り込み結合費用校正? Profile,string? UnavailableReason);
internal sealed record 結合のストレージ観測記録(Guid 実行ID,ImportedJoinComparisonMode 比較方式,ImportedJoinLookupRoute 実経路,
    int? 演算ID,QueryStorageReadSummary 読取の観測結果){
    public JoinStorageTable[]? 外側のストア一覧{get;init;}
    public JoinStorageTable[]? 内側のストア一覧{get;init;}
}

/// <summary>同じ公開クエリの読み取り時点を全試行で共有し、一箇所の結合方式を比較する。</summary>
public static class DatabaseJoinBenchmark{
    private const int 定常試行数=6;
    private static readonly ImportedJoinComparisonMode[] 比較する結合方式一覧=[ImportedJoinComparisonMode.Hash,ImportedJoinComparisonMode.PrimaryKey,ImportedJoinComparisonMode.Automatic];

    public static DatabaseJoinBenchmarkResult Run(DatabaseQuery query,DatabaseContainer database,string site,
        Func<object?,ReadOnlyMemory<byte>> encodeRow,CancellationToken cancellation=default)=>
        結合方式を計測する(query,database,site,encodeRow,false,cancellation);

    /// <summary>同じDBインスタンスの同じデータに対し、固定方式を実測して通常実行の費用判断に登録する。</summary>
    public static DatabaseJoinBenchmarkResult Calibrate(DatabaseQuery query,DatabaseContainer database,string site,
        Func<object?,ReadOnlyMemory<byte>> encodeRow,CancellationToken cancellation=default)=>
        結合方式を計測する(query,database,site,encodeRow,true,cancellation);

    internal static DatabaseJoinBenchmarkResult DBインスタンスの校正値を測定する(DatabaseQuery 対象クエリ,DatabaseContainer 対象DB,string 演算箇所,
        CancellationToken 取消トークン,結合校正チェックポイント? 再開する試行,Action<結合校正チェックポイント?> 指定したチェックポイントを通知する,string[]? ストレージ範囲=null)=>
        結合方式を計測する(対象クエリ,対象DB,演算箇所,CalibrationRowEncoding.Encode,true,取消トークン,公開版で検証するか:true,
            再開するチェックポイント:再開する試行,チェックポイントを通知する:指定したチェックポイントを通知する,依存ストレージの範囲:ストレージ範囲);

    internal static DatabaseJoinBenchmarkResult 専用校正を比較する(DatabaseQuery 対象クエリ,DatabaseContainer 対象DB,string 演算箇所,
        Func<object?,ReadOnlyMemory<byte>> 行を符号化する,CancellationToken 取消トークン)=>
        結合方式を計測する(対象クエリ,対象DB,演算箇所,行を符号化する,false,取消トークン,専用校正を比較するか:true);

    internal static DatabaseJoinBenchmarkResult 予約付きハッシュを比較する(DatabaseQuery 対象クエリ,DatabaseContainer 対象DB,string 演算箇所,
        Func<object?,ReadOnlyMemory<byte>> 行を符号化する,CancellationToken 取消トークン)=>
        結合方式を計測する(対象クエリ,対象DB,演算箇所,行を符号化する,false,取消トークン,専用校正を比較するか:true,予約付きハッシュを比較するか:true);

    internal static DatabaseJoinBenchmarkResult 常駐結合モデルを比較する(DatabaseQuery 対象クエリ,DatabaseContainer 対象DB,string 演算箇所,
        Func<object?,ReadOnlyMemory<byte>> 行を符号化する,CancellationToken 取消トークン)=>
        結合方式を計測する(対象クエリ,対象DB,演算箇所,行を符号化する,false,取消トークン,専用校正を比較するか:true,予約付きハッシュを比較するか:true,常駐モデルを比較するか:true);

    internal static DatabaseJoinBenchmarkResult 整数の予約付きハッシュを比較する(DatabaseQuery 対象クエリ,DatabaseContainer 対象DB,string 演算箇所,
        Func<object?,ReadOnlyMemory<byte>> 行を符号化する,bool 指定した常駐モデルを比較するか,CancellationToken 取消トークン,ResidentJoinKernelProfile? 常駐結合の基礎値=null)=>
        結合方式を計測する(対象クエリ,対象DB,演算箇所,行を符号化する,false,取消トークン,専用校正を比較するか:true,
            予約付きハッシュを比較するか:true,常駐モデルを比較するか:指定した常駐モデルを比較するか,整数予約付きハッシュを比較するか:true,既存の常駐基礎校正:常駐結合の基礎値);

    internal static bool 引数なしの結果を比較できるか(DatabaseQuery 対象クエリ)=>
        対象クエリ.Parameters.Count==0&&対象クエリ.OpenStageSession is not null&&対象クエリ.Kind is
            global::Seamless.Database.System.DatabaseObjectKind.View or global::Seamless.Database.System.DatabaseObjectKind.TableFunction;

    private static DatabaseJoinBenchmarkResult 結合方式を計測する(DatabaseQuery 対象クエリ,DatabaseContainer 対象DB,string 結合箇所,
        Func<object?,ReadOnlyMemory<byte>> 行の符号化処理,bool 校正値を登録するか,CancellationToken 取消トークン,bool 専用校正を比較するか=false,
        bool 予約付きハッシュを比較するか=false,bool 常駐モデルを比較するか=false,bool 整数予約付きハッシュを比較するか=false,ResidentJoinKernelProfile? 既存の常駐基礎校正=null,
        bool 公開版で検証するか=false,結合校正チェックポイント? 再開するチェックポイント=null,Action<結合校正チェックポイント?>? チェックポイントを通知する=null,
        string[]? 依存ストレージの範囲=null){
        ArgumentNullException.ThrowIfNull(対象クエリ,"query");
        ArgumentNullException.ThrowIfNull(対象DB,"database");
        ArgumentException.ThrowIfNullOrWhiteSpace(結合箇所,"site");
        ArgumentNullException.ThrowIfNull(行の符号化処理,"encodeRow");
        if(!引数なしの結果を比較できるか(対象クエリ)||対象クエリ.OpenStageSession is not{} 読取を開く){
            throw new NotSupportedException("This query does not provide a comparable view or parameterless table function.");
        }
        if(QueryProfiler.Current is not null){throw new InvalidOperationException("Join benchmarks require detailed profiling to be disabled.");}
        取消トークン.ThrowIfCancellationRequested();
        if((校正値を登録するか||専用校正を比較するか)&&(対象DB.Options.GatewayProfile is not null||対象DB.Options.TransactionHistory is not null
            ||対象DB.Options.PreparedTransactionWal)){
            throw new NotSupportedException("Calibration requires a current-value read snapshot.");
        }
        ResidentJoinKernelProfile? 常駐結合の基礎計測=null;
        if(常駐モデルを比較するか){常駐結合の基礎計測=既存の常駐基礎校正??常駐結合の基礎計測器.基礎単価を測定する(取消トークン).GetAwaiter().GetResult();}
        using var セッション=読取を開く(対象DB,取消トークン);
        var 校正位置=公開版で検証するか?対象DB.DBインスタンスの校正位置を読む(依存ストレージの範囲):null;
        取り込み結合校正入力? 校正入力=null;
        TransactionScope? 計測スコープ=null;
        Assembly? 計測対象アセンブリ=null;
        var 校正入力が変化したか=false;
        var 試行一覧=new List<DatabaseJoinBenchmarkTrial>(比較する結合方式一覧.Length*(定常試行数+1));
        (long Rows,byte[] Digest)? 照合用の全行=null;
        読取スコープ付き結合校正? 専用校正=null;
        結合校正の計測結果? 校正証跡=null;
        List<結合のストレージ観測記録>? ストレージの観測記録=専用校正を比較するか?[]:null;
        List<JoinLookupStageObservation>? 探索段階の観測記録=null;
        if(専用校正を比較するか){
            var 校正開始時刻=Stopwatch.GetTimestamp();
            for(var 試行番号=0;試行番号<=定常試行数;試行番号++){
                var 先頭=試行番号%2==0?ImportedJoinComparisonMode.Hash:ImportedJoinComparisonMode.PrimaryKey;
                var 二番目=先頭==ImportedJoinComparisonMode.Hash?ImportedJoinComparisonMode.PrimaryKey:ImportedJoinComparisonMode.Hash;
                結合を試行する(先頭,試行番号,校正入力を計測するか:true);
                結合を試行する(二番目,試行番号,校正入力を計測するか:true);
            }
            string? 利用できない理由=null;
            if(校正入力が変化したか||校正入力 is not{} 試行の校正入力||計測スコープ is null||計測対象アセンブリ is null){
                利用できない理由="SnapshotWorkloadUnavailable";
            }else{
                var ハッシュ=中央値を取得する(試行一覧.Where(試行=>試行.Iteration!=0&&試行.Mode==ImportedJoinComparisonMode.Hash).Select(試行=>試行.Milliseconds));
                var 主キー探索=中央値を取得する(試行一覧.Where(試行=>試行.Iteration!=0&&試行.Mode==ImportedJoinComparisonMode.PrimaryKey).Select(試行=>試行.Milliseconds));
                if(!double.IsFinite(ハッシュ)||!double.IsFinite(主キー探索)||ハッシュ<=0||主キー探索<=0){
                    利用できない理由="NoPositiveSteadyTiming";
                }else{
                    専用校正=new(new(試行の校正入力,ハッシュ,主キー探索,試行一覧[0].ExecutionId.ToString("D"),DateTimeOffset.UtcNow),計測スコープ,計測対象アセンブリ);
                }
            }
            校正証跡=new(Stopwatch.GetElapsedTime(校正開始時刻).TotalMilliseconds,試行一覧.ToArray(),専用校正?.校正値,利用できない理由);
            試行一覧.Clear();
        }
        if(校正値を登録するか){
            var 校正開始時刻=Stopwatch.GetTimestamp();
            for(var ブロック=0;ブロック<2;ブロック++){
                for(var 試行番号=0;試行番号<=8;試行番号++){
                    var 先頭=(ブロック+試行番号)%2==0?ImportedJoinComparisonMode.Hash:ImportedJoinComparisonMode.PrimaryKey;
                    var 二番目=先頭==ImportedJoinComparisonMode.Hash?ImportedJoinComparisonMode.PrimaryKey:ImportedJoinComparisonMode.Hash;
                    var 反復番号=試行番号==0?0:ブロック*8+試行番号;
                    var 先に実行した試行=結合を試行する(先頭,反復番号,校正入力を計測するか:true);
                    var 後で実行した試行=結合を試行する(二番目,反復番号,校正入力を計測するか:true);
                    if(ブロック==0&&試行番号==0&&(先に実行した試行.型付き複合キー探索を使えたか||後で実行した試行.型付き複合キー探索を使えたか)&&
                        !校正入力が変化したか&&校正入力 is{OuterResidency:(ulong)QueryStorageResidency.Resident,InnerResidency:(ulong)QueryStorageResidency.Resident}){
                        return 型付き複合キーを校正する(校正開始時刻);
                    }
                    if(公開版で検証するか){return 通常の結合校正を検証する(校正開始時刻);}
                }
            }
            if(!校正入力が変化したか&&校正入力 is{} 試行の校正入力){
                var 主キー探索が速いか=両方の実行順で速いか(ImportedJoinComparisonMode.PrimaryKey);
                var ハッシュが速いか=両方の実行順で速いか(ImportedJoinComparisonMode.Hash);
                if(主キー探索が速いか||ハッシュが速いか){
                    var ハッシュ=中央値を取得する(試行一覧.Where(対象型=>対象型.Iteration!=0&&対象型.Mode==ImportedJoinComparisonMode.Hash).Select(対象型=>対象型.Milliseconds));
                    var 主キー探索=中央値を取得する(試行一覧.Where(対象型=>対象型.Iteration!=0&&対象型.Mode==ImportedJoinComparisonMode.PrimaryKey).Select(対象型=>対象型.Milliseconds));
                    if(double.IsFinite(ハッシュ)&&double.IsFinite(主キー探索)&&ハッシュ>0&&主キー探索>0&&(主キー探索<ハッシュ)==主キー探索が速いか){
                        対象DB.ExecutionResources.Budget.結合校正を公開する(対象DB.GetType().Assembly,結合箇所,
                            new(試行の校正入力,ハッシュ,主キー探索,試行一覧[0].ExecutionId.ToString("D"),DateTimeOffset.UtcNow));
                    }
                }
            }
            return new(照合用の全行!.Value.Rows,試行一覧.ToArray());
        }
        var 比較方式一覧=専用校正 is null?比較する結合方式一覧:[..比較する結合方式一覧,ImportedJoinComparisonMode.DedicatedCalibration];
        if(予約付きハッシュを比較するか){比較方式一覧=[..比較方式一覧,ImportedJoinComparisonMode.ReservedHash];}
        if(整数予約付きハッシュを比較するか){比較方式一覧=[..比較方式一覧,ImportedJoinComparisonMode.ReservedHashInt32];}
        if(常駐モデルを比較するか){比較方式一覧=[..比較方式一覧,ImportedJoinComparisonMode.ResidentModel];}
        foreach(var 方式 in 比較方式一覧){結合を試行する(方式,0);}
        for(var 試行番号=0;試行番号<比較方式一覧.Length*2;試行番号++){
            // 存在判定の校正と同様に、全順列で各方式が各位置を2回通る。
            for(var 順番=0;順番<比較方式一覧.Length;順番++){
                var 方式の開始位置=(試行番号/2+(試行番号%2==0?順番:比較方式一覧.Length-順番))%比較方式一覧.Length;
                結合を試行する(比較方式一覧[方式の開始位置],試行番号+1);
            }
        }
        if(ストレージの観測記録 is not null){
            foreach(var 方式 in 比較方式一覧){結合を試行する(方式,0,ストレージを観測するか:true);}
        }
        if(予約付きハッシュを比較するか&&校正入力 is{OuterResidency:(ulong)QueryStorageResidency.Resident,InnerResidency:(ulong)QueryStorageResidency.Resident}
            &&!校正入力が変化したか){
            探索段階の観測記録=[];
            ImportedJoinComparisonMode[] 段階ごとの方式=[ImportedJoinComparisonMode.Hash,ImportedJoinComparisonMode.ReservedHash,ImportedJoinComparisonMode.PrimaryKey];
            if(整数予約付きハッシュを比較するか){段階ごとの方式=[..段階ごとの方式,ImportedJoinComparisonMode.ReservedHashInt32];}
            for(var 反復番号=0;反復番号<=定常試行数;反復番号++){
                var 手順番号=1;
                if(反復番号%2!=0){手順番号=段階ごとの方式.Length-1;}
                for(var 方式の開始位置=0;方式の開始位置<段階ごとの方式.Length;方式の開始位置++){
                    var 方式=段階ごとの方式[(反復番号+方式の開始位置*手順番号)%段階ごとの方式.Length];
                    結合を試行する(方式,反復番号,探索表構築を計測するか:true);
                }
            }
        }
        return new(照合用の全行!.Value.Rows,試行一覧.ToArray()){
            専用校正の計測結果=校正証跡,ストレージの観測記録=ストレージの観測記録?.ToArray(),常駐結合の基礎計測結果=常駐結合の基礎計測,
            探索段階の観測記録=探索段階の観測記録?.ToArray()
        };

        DatabaseJoinBenchmarkResult 通常の結合校正を検証する(long 観測した開始時刻){
            var 照合した行数=照合用の全行!.Value.Rows;
            var ハッシュ値=照合用の全行.Value.Digest;
            if(校正入力が変化したか||校正入力 is not{} 観測した試行の校正入力||計測スコープ is null||計測対象アセンブリ is null||校正位置 is null||
                試行一覧[0].OperatorId is not{} 演算ID||試行一覧.Where((比較する試行,位置)=>!試行が再利用の条件に一致するか(比較する試行,位置,0,演算ID)).Any()){
                return 比較結果を組み立てる("GeneralCalibrationUnavailable",null,null,0);
            }
            var 観測した適用方針=計測スコープ.取り込み結合の校正設定;
            var 空き容量=対象DB.ExecutionResources.Budget.AvailableMemoryBytes;
            var チェックポイント=new 結合校正チェックポイント(校正位置,観測した試行の校正入力,観測した適用方針.設定版,観測した適用方針.許容遅延率,空き容量,0,0,照合した行数,ハッシュ値,[]);
            var 再利用数=0;
            if(再開するチェックポイント is{} 観測した前回の校正入力&&観測した前回の校正入力 with{Trials=チェックポイント.Trials,ResultDigest=チェックポイント.ResultDigest}==チェックポイント&&
                観測した前回の校正入力.ResultDigest.AsSpan().SequenceEqual(ハッシュ値)&&観測した前回の校正入力.Trials.Length<=定常試行数*2&&
                観測した前回の校正入力.Trials.Select(比較する試行=>比較する試行.ExecutionId).Distinct().Count()==観測した前回の校正入力.Trials.Length&&
                !観測した前回の校正入力.Trials.Where((比較する試行,位置)=>!試行が再利用の条件に一致するか(比較する試行,位置%2,位置/2+1,演算ID)).Any()){
                試行一覧.AddRange(観測した前回の校正入力.Trials);
                再利用数=観測した前回の校正入力.Trials.Length;
            }
            for(var 位置=再利用数;位置<定常試行数*2;位置++){
                var 観測した反復番号=位置/2+1;
                結合を試行する(反復順に応じた方式を選択する(位置%2,観測した反復番号),観測した反復番号,校正入力を計測するか:true);
                if(校正入力が変化したか||空き容量!=対象DB.ExecutionResources.Budget.AvailableMemoryBytes||
                    !試行が再利用の条件に一致するか(試行一覧[^1],位置%2,観測した反復番号,演算ID)){
                    チェックポイントを通知する?.Invoke(null);
                    return 比較結果を組み立てる("GeneralCalibrationWorkloadChanged",null,null,再利用数);
                }
                チェックポイントを通知する?.Invoke(チェックポイント with{Trials=試行一覧.Skip(2).ToArray()});
            }
            var 観測したハッシュ=方式ごとの時間の中央値を取得する(ImportedJoinComparisonMode.Hash);
            var 主キー探索の時間=方式ごとの時間の中央値を取得する(ImportedJoinComparisonMode.PrimaryKey);
            if(!double.IsFinite(観測したハッシュ)||観測したハッシュ<=0||!double.IsFinite(主キー探索の時間)||主キー探索の時間<=0){
                return 比較結果を組み立てる("NoPositiveSteadyTiming",null,null,再利用数);
            }
            var ハッシュ方式のピーク=方式ごとのメモリピークを取得する(ImportedJoinComparisonMode.Hash);
            var 主キー探索のピーク=方式ごとのメモリピークを取得する(ImportedJoinComparisonMode.PrimaryKey);
            var 観測した採用候補の校正=new 取り込み結合費用校正(観測した試行の校正入力,観測したハッシュ,主キー探索の時間,試行一覧[2].ExecutionId.ToString("D"),DateTimeOffset.UtcNow){
                HashPeakBudgetMemoryBytes=ハッシュ方式のピーク,PrimaryKeyPeakBudgetMemoryBytes=主キー探索のピーク
            };
            var 固定方式の試行一覧=試行一覧.ToArray();
            専用校正=new(観測した採用候補の校正,計測スコープ,計測対象アセンブリ);
            照合用の全行=null;
            結合を試行する(ImportedJoinComparisonMode.Hash,0);
            var 選んだ方式=結合を試行する(ImportedJoinComparisonMode.DedicatedCalibration,0);
            if(選んだ方式.実行した演算ID!=演算ID||選んだ方式.ActualRoute is not(ImportedJoinLookupRoute.HashCalibrated or ImportedJoinLookupRoute.PrimaryKeyCalibrated)){
                return 比較結果を組み立てる("GeneralCalibrationNotVerified",null,null,再利用数,固定方式の試行一覧);
            }
            var 照合済みの結果=new 結合校正の検証結果(試行一覧[^2].ExecutionId,試行一覧[^1].ExecutionId,選んだ方式.ActualRoute.Value,
                照合用の全行!.Value.Rows,Convert.ToHexString(照合用の全行.Value.Digest),観測した適用方針.設定版);
            return 比較結果を組み立てる(null,観測した採用候補の校正,照合済みの結果,再利用数,固定方式の試行一覧);

            DatabaseJoinBenchmarkResult 比較結果を組み立てる(string? 理由,取り込み結合費用校正? 返却する校正値,結合校正の検証結果? 観測した照合済みの結果,int 観測した再利用数,
                DatabaseJoinBenchmarkTrial[]? 返却する試行一覧=null){
                返却する試行一覧??=試行一覧.ToArray();
                return new(照合した行数,返却する試行一覧){専用校正の計測結果=new(Stopwatch.GetElapsedTime(観測した開始時刻).TotalMilliseconds,返却する試行一覧,返却する校正値,理由),
                    照合の結果=観測した照合済みの結果,計測時の校正位置=校正位置,再利用した定常試行数=観測した再利用数};
            }
            double 方式ごとの時間の中央値を取得する(ImportedJoinComparisonMode 観測した方式)=>中央値を取得する(試行一覧.Where(比較する試行=>比較する試行.Iteration>0&&比較する試行.Mode==観測した方式).Select(比較する試行=>比較する試行.Milliseconds));
            long? 方式ごとのメモリピークを取得する(ImportedJoinComparisonMode 観測した方式)=>試行一覧.Where(比較する試行=>比較する試行.Iteration>0&&比較する試行.Mode==観測した方式).Max(比較する試行=>比較する試行.PeakBudgetMemoryBytes);
            static ImportedJoinComparisonMode 反復順に応じた方式を選択する(int 方式の順番,int 試行の反復番号)=>(方式の順番+試行の反復番号)%2==0?ImportedJoinComparisonMode.Hash:ImportedJoinComparisonMode.PrimaryKey;
            static bool 試行が再利用の条件に一致するか(DatabaseJoinBenchmarkTrial 観測した試行,int 方式の順番,int 試行の反復番号,int 識別子)=>観測した試行.OperatorId==識別子&&観測した試行.ExecutionId!=Guid.Empty&&
                観測した試行.Iteration==試行の反復番号&&観測した試行.Mode==反復順に応じた方式を選択する(方式の順番,試行の反復番号)&&double.IsFinite(観測した試行.Milliseconds)&&観測した試行.Milliseconds>=0&&
                観測した試行.Route==(観測した試行.Mode==ImportedJoinComparisonMode.Hash?ImportedJoinLookupRoute.HashComparison:ImportedJoinLookupRoute.PrimaryKey);
        }

        DatabaseJoinBenchmarkResult 型付き複合キーを校正する(long 観測した開始時刻){
            探索段階の観測記録=[];
            // 配列保持量の診断を、速度の比較とは別の実行に分ける。
            var ハッシュの診断=結合を試行する(ImportedJoinComparisonMode.Hash,0,校正入力を計測するか:true,探索表構築を計測するか:true);
            var 予約方式の予熱=結合を試行する(ImportedJoinComparisonMode.ReservedHash,0,校正入力を計測するか:true,型付き複合キーか:true);
            var 主キー探索の予熱=結合を試行する(ImportedJoinComparisonMode.PrimaryKey,0,校正入力を計測するか:true,型付き複合キーか:true);
            取り込み結合費用校正? 採用候補の校正=null;
            string? 利用できない理由;
            var 再利用した定常試行数=0;
            if(予約方式の予熱.ActualRoute!=ImportedJoinLookupRoute.HashReserved||!予約方式の予熱.型付き複合キー探索を使ったか||
                !主キー探索の予熱.型付き複合キー探索を使ったか||予約方式の予熱.予約付きハッシュの予約バイト数 is not>0||ハッシュの診断.探索表配列の実体バイト数 is not>0){
                利用できない理由="TypedCompositeWorkloadUnavailable";
            }else{
                const int 反復ごとの方式数=3;
                var 定常試行の総数=定常試行数*反復ごとの方式数;
                var 定常試行の開始位置=試行一覧.Count;
                結合校正チェックポイント? 現在値=null;
                if(公開版で検証するか&&!校正入力が変化したか&&校正位置 is{} 方式の開始位置&&校正入力 is{} 予熱時の入力
                    &&計測スコープ is not null){
                    var 適用方針=計測スコープ.取り込み結合の校正設定;
                    現在値=new(方式の開始位置,予熱時の入力,適用方針.設定版,適用方針.許容遅延率,対象DB.ExecutionResources.Budget.AvailableMemoryBytes,
                        予約方式の予熱.予約付きハッシュの予約バイト数.Value,ハッシュの診断.探索表配列の実体バイト数.Value,照合用の全行!.Value.Rows,照合用の全行.Value.Digest,[]);
                    // 再起動で付帯領域の使用量が変わっても、両方で同じ作業領域を確保できるなら比較条件を保てる。
                    var 作業領域のバイト数=Math.Max(現在値.ReservedBytes,現在値.HashLookupPayloadBytes);
                    if(再開するチェックポイント is{} 保存済み設定&&保存済み設定.Position==現在値.Position&&
                        (保存済み設定.Input with{StoreRevision=現在値.Input.StoreRevision})==現在値.Input&&
                        保存済み設定.PreferenceRevision==現在値.PreferenceRevision&&保存済み設定.DelayPercent==現在値.DelayPercent&&
                        保存済み設定.ReservedBytes==現在値.ReservedBytes&&保存済み設定.HashLookupPayloadBytes==現在値.HashLookupPayloadBytes&&
                        (保存済み設定.AvailableMemoryBytes==現在値.AvailableMemoryBytes||
                            Math.Min(保存済み設定.AvailableMemoryBytes,現在値.AvailableMemoryBytes)>=作業領域のバイト数)&&
                        保存済み設定.Rows==現在値.Rows&&
                        保存済み設定.ResultDigest.AsSpan().SequenceEqual(現在値.ResultDigest)&&保存済みの先行試行が有効か(保存済み設定.Trials,予約方式の予熱.実行した演算ID)){
                        再利用した定常試行数=保存済み設定.Trials.Length;
                        試行一覧.AddRange(保存済み設定.Trials);
                    }
                }
                var 固定経路を維持したか=true;
                for(var 手順番号=再利用した定常試行数;手順番号<定常試行の総数;手順番号++){
                    var 反復番号=手順番号/反復ごとの方式数+1;
                    var 方式=型付き結合の比較方式を取得する(反復番号,手順番号%反復ごとの方式数);
                    結合を試行する(方式,反復番号,校正入力を計測するか:true,型付き複合キーか:方式!=ImportedJoinComparisonMode.Hash);
                    if(!指定した固定経路と一致するか(試行一覧[^1],予約方式の予熱.予約付きハッシュの予約バイト数.Value)||校正入力が変化したか||
                        現在値 is not null&&対象DB.ExecutionResources.Budget.AvailableMemoryBytes!=現在値.AvailableMemoryBytes){
                        固定経路を維持したか=false;
                        チェックポイントを通知する?.Invoke(null);
                        break;
                    }
                    if(現在値 is not null){チェックポイントを通知する?.Invoke(現在値 with{Trials=試行一覧.Skip(定常試行の開始位置).ToArray()});}
                }
                利用できない理由="TypedCompositeWorkloadChanged";
                if(固定経路を維持したか&&!校正入力が変化したか&&校正入力 is{} 試行の校正入力&&計測対象アセンブリ is not null){
                    var ハッシュ=実測時間の中央値を求める(ImportedJoinComparisonMode.Hash);
                    var 主キー探索=実測時間の中央値を求める(ImportedJoinComparisonMode.PrimaryKey);
                    var 予約方式=実測時間の中央値を求める(ImportedJoinComparisonMode.ReservedHash);
                    利用できない理由="NoPositiveSteadyTiming";
                    if(double.IsFinite(ハッシュ)&&ハッシュ>0&&double.IsFinite(主キー探索)&&主キー探索>0&&double.IsFinite(予約方式)&&予約方式>0){
                        採用候補の校正=new(試行の校正入力,ハッシュ,主キー探索,試行一覧.First(試行=>試行.Iteration>0).ExecutionId.ToString("D"),DateTimeOffset.UtcNow){
                            TypedComposite=new(予約方式,予約方式の予熱.予約付きハッシュの予約バイト数.Value,ハッシュの診断.探索表配列の実体バイト数.Value)
                        };
                        if(!公開版で検証するか){対象DB.ExecutionResources.Budget.結合校正を公開する(計測対象アセンブリ,結合箇所,採用候補の校正);}
                        利用できない理由=null;
                    }
                }
            }
            var 計測済み=試行一覧.ToArray();
            var 行一覧=照合用の全行!.Value.Rows;
            var 経過時間=Stopwatch.GetElapsedTime(観測した開始時刻).TotalMilliseconds;
            結合校正の検証結果? 検証結果=null;
            if(公開版で検証するか&&採用候補の校正 is not null&&計測スコープ is not null&&計測対象アセンブリ is not null){
                専用校正=new(採用候補の校正,計測スコープ,計測対象アセンブリ);
                照合用の全行=null;
                結合を試行する(ImportedJoinComparisonMode.Hash,0);
                var 選択方式の試行=結合を試行する(ImportedJoinComparisonMode.DedicatedCalibration,0);
                if(選択方式の試行.ActualRoute is ImportedJoinLookupRoute.HashCalibrated or ImportedJoinLookupRoute.PrimaryKeyTypedCalibrated
                    or ImportedJoinLookupRoute.HashReservedTypedCalibrated){
                    検証結果=new(試行一覧[^2].ExecutionId,試行一覧[^1].ExecutionId,選択方式の試行.ActualRoute.Value,照合用の全行!.Value.Rows,
                        Convert.ToHexString(照合用の全行.Value.Digest),計測スコープ.取り込み結合の校正設定.設定版);
                }else{利用できない理由=選択方式の試行.ActualRoute.ToString();}
            }
            return new(行一覧,計測済み){
                専用校正の計測結果=new(経過時間,計測済み,採用候補の校正,利用できない理由),探索段階の観測記録=探索段階の観測記録.ToArray(),
                照合の結果=検証結果,計測時の校正位置=校正位置,再利用した定常試行数=再利用した定常試行数
            };

            double 実測時間の中央値を求める(ImportedJoinComparisonMode 観測した方式)=>
                中央値を取得する(試行一覧.Where(試行=>試行.Iteration>0&&試行.Mode==観測した方式).Select(試行=>試行.Milliseconds));

            bool 保存済みの先行試行が有効か(DatabaseJoinBenchmarkTrial[] 観測した保存済み設定,int? 観測した演算ID){
                if(観測した保存済み設定.Length==0||観測した保存済み設定.Length>定常試行数*3||観測した演算ID is null)
                    return false;
                var 識別子一覧=new HashSet<Guid>();
                for(var 試行番号=0;試行番号<観測した保存済み設定.Length;試行番号++){
                    var 項目=観測した保存済み設定[試行番号];
                    var 反復番号=試行番号/3+1;
                    if(項目.Iteration!=反復番号||項目.Mode!=型付き結合の比較方式を取得する(反復番号,試行番号%3)||項目.OperatorId!=観測した演算ID||
                        項目.ExecutionId==Guid.Empty||!識別子一覧.Add(項目.ExecutionId)||!double.IsFinite(項目.Milliseconds)||項目.Milliseconds<0||
                        !指定した固定経路と一致するか(項目,予約方式の予熱.予約付きハッシュの予約バイト数.Value))
                        return false;
                }
                return true;
            }

            static ImportedJoinComparisonMode 型付き結合の比較方式を取得する(int 試行の反復番号,int 方式の順番){
                var 実行順の回転=(試行の反復番号-1)/2;
                var 読み飛ばし幅=1;
                if(試行の反復番号%2==0){読み飛ばし幅=2;}
                return ((実行順の回転+方式の順番*読み飛ばし幅)%3) switch{
                    0=>ImportedJoinComparisonMode.Hash,
                    1=>ImportedJoinComparisonMode.PrimaryKey,
                    _=>ImportedJoinComparisonMode.ReservedHash
                };
            }

            static bool 指定した固定経路と一致するか(DatabaseJoinBenchmarkTrial 観測した試行,long 予約バイト数)=>観測した試行.Mode switch{
                ImportedJoinComparisonMode.Hash=>観測した試行.Route==ImportedJoinLookupRoute.HashComparison,
                ImportedJoinComparisonMode.PrimaryKey=>観測した試行.Route==ImportedJoinLookupRoute.PrimaryKey&&観測した試行.TypedCompositeProbe==true,
                ImportedJoinComparisonMode.ReservedHash=>観測した試行.Route==ImportedJoinLookupRoute.HashReserved&&観測した試行.TypedCompositeProbe==true&&
                    観測した試行.ReservedMemoryBytes==予約バイト数,
                _=>false
            };
        }

        bool 両方の実行順で速いか(ImportedJoinComparisonMode 選択した候補){
            var 定常試行=試行一覧.Where(対象型=>対象型.Iteration!=0).GroupBy(対象型=>対象型.Iteration).ToArray();
            foreach(var ブロック in 定常試行.Chunk(8)){
                foreach(var 順序 in ブロック.GroupBy(試行の組=>試行の組.First().Mode)){
                    if(中央値を取得する(順序.Select(試行の組=>試行の組.Single(対象型=>対象型.Mode==選択した候補).Milliseconds
                        -試行の組.Single(対象型=>対象型.Mode!=選択した候補).Milliseconds))>=0)
                        return false;
                }
            }
            return true;
        }
        static double 中央値を取得する(IEnumerable<double> 標本一覧){
            var 整列済み=標本一覧.Order().ToArray();
            return (整列済み[(整列済み.Length-1)/2]+整列済み[整列済み.Length/2])/2;
        }

        ImportedJoinComparison 結合を試行する(ImportedJoinComparisonMode 観測した方式,int 試行の反復番号,bool 校正入力を計測するか=false,bool ストレージを観測するか=false,
            bool 探索表構築を計測するか=false,bool 型付き複合キーか=false){
            取消トークン.ThrowIfCancellationRequested();
            using var 方式比較=ImportedJoinComparison.比較計測を開始する(結合箇所,観測した方式,校正入力を計測するか,観測した方式==ImportedJoinComparisonMode.DedicatedCalibration?専用校正:null,
                観測した方式==ImportedJoinComparisonMode.ResidentModel?常駐結合の基礎計測:null,探索表構築を計測するか,型付き複合キーか,ストレージを観測するか);
            using var ストレージ=ストレージを観測するか?QueryStorageReadProbe.Begin():null;
            using var ハッシュ=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> 長さ=stackalloc byte[sizeof(int)];
            long 照合した行数=0,照合時間の刻み=0,照合したバイト数=0;
            var クエリ実行ID=Guid.NewGuid();
            using var メモリピーク=公開版で検証するか?対象DB.ExecutionResources.Budget.ObserveMemoryPeak():null;
            var 変更前=GC.GetAllocatedBytesForCurrentThread();
            var 開始時刻=Stopwatch.GetTimestamp();
            long? 初行までの刻み=null;
            if(セッション.ExecuteFinal([]) is not IEnumerable 結果){throw new InvalidOperationException("The query did not return a sequence.");}
            var 列挙子=SqlServer.Functions.SqlProjection.ReadSqlRows(結果).GetEnumerator();
            using(列挙子 as IDisposable){
                if(列挙子.MoveNext()){
                    if(探索表構築を計測するか){初行までの刻み=Stopwatch.GetTimestamp()-開始時刻;}
                    do{
                        var 行=列挙子.Current;
                        取消トークン.ThrowIfCancellationRequested();
                        var 照合を開始した時刻=Stopwatch.GetTimestamp();
                        var 結合前評価を検証するか=GC.GetAllocatedBytesForCurrentThread();
                        var 符号化済みの値=行の符号化処理(行);
                        BinaryPrimitives.WriteInt32LittleEndian(長さ,符号化済みの値.Length);
                        ハッシュ.AppendData(長さ);
                        ハッシュ.AppendData(符号化済みの値.Span);
                        照合したバイト数+=GC.GetAllocatedBytesForCurrentThread()-結合前評価を検証するか;
                        照合時間の刻み+=Stopwatch.GetTimestamp()-照合を開始した時刻;
                        照合した行数++;
                    }while(列挙子.MoveNext());
                }
            }
            var 経過時間の刻み=Stopwatch.GetTimestamp()-開始時刻-照合時間の刻み;
            var 割り当て量=GC.GetAllocatedBytesForCurrentThread()-変更前-照合したバイト数;
            取消トークン.ThrowIfCancellationRequested();
            if(方式比較.ActualRoute is not{} 経路){throw new InvalidOperationException("The selected join was not reached.");}
            if(観測した方式==ImportedJoinComparisonMode.DedicatedCalibration&&!公開版で検証するか
                &&経路 is not(ImportedJoinLookupRoute.HashCalibrated or ImportedJoinLookupRoute.PrimaryKeyCalibrated or ImportedJoinLookupRoute.HashCalibrationMismatch)){
                throw new InvalidOperationException("The dedicated join calibration did not reach the selected read session.");
            }
            if(校正入力を計測するか){
                if(方式比較.校正入力 is not{} 試行の校正入力||試行の校正入力 is{OuterRows:0} or{InnerRows:0}){
                    校正入力が変化したか=true;
                }else if(校正入力 is{} 前回の入力&&(前回の入力!=試行の校正入力||(専用校正を比較するか||校正値を登録するか)&&
                    (!ReferenceEquals(計測スコープ,方式比較.校正の読取スコープ)||!ReferenceEquals(計測対象アセンブリ,方式比較.校正対象アセンブリ)))){
                    校正入力が変化したか=true;
                }else{
                    校正入力=試行の校正入力;
                    計測スコープ=方式比較.校正の読取スコープ;
                    計測対象アセンブリ=方式比較.校正対象アセンブリ;
                }
            }
            var ハッシュ値=ハッシュ.GetHashAndReset();
            if(照合用の全行 is{} 前回の校正入力&&(前回の校正入力.Rows!=照合した行数||!前回の校正入力.Digest.AsSpan().SequenceEqual(ハッシュ値))){
                if(公開版で検証するか){throw new 結合の結果不一致例外();}
                throw new InvalidDataException("The view results differ in values, occurrences, or order.");
            }
            照合用の全行??=(照合した行数,ハッシュ値);
            if(ストレージ is not null){
                ストレージの観測記録!.Add(new(クエリ実行ID,観測した方式,経路,方式比較.実行した演算ID,ストレージ.Snapshot()){
                    外側のストア一覧=対象DB.DescribeJoinStorageTables(方式比較.入力側のストア一覧.Outer),
                    内側のストア一覧=対象DB.DescribeJoinStorageTables(方式比較.入力側のストア一覧.Inner)
                });
            }else if(探索表構築を計測するか){
                var (構築時間の刻み,構築バイト数,構築回数)=方式比較.探索表構築の観測;
                double? 構築時間ミリ秒=null;
                long? 構築の割り当て量=null;
                var 構築の状態="NotApplicable";
                if(経路 is ImportedJoinLookupRoute.HashComparison or ImportedJoinLookupRoute.HashReserved or ImportedJoinLookupRoute.HashReservedInt32){
                    構築の状態="NotObserved";
                    if(構築回数>0){
                        構築の状態="Measured";
                        構築時間ミリ秒=ミリ秒に換算する(構築時間の刻み);
                        構築の割り当て量=構築バイト数;
                    }
                }
                double? 初行までのミリ秒=null;
                if(初行までの刻み is{} 経過刻み){初行までのミリ秒=ミリ秒に換算する(経過刻み);}
                探索段階の観測記録!.Add(new(クエリ実行ID,方式比較.実行した演算ID,観測した方式.ToString(),経路.ToString(),試行の反復番号,照合した行数,
                    ミリ秒に換算する(経過時間の刻み),初行までのミリ秒,割り当て量,方式比較.予約付きハッシュの予約バイト数,構築の状態,構築回数,構築時間ミリ秒,構築の割り当て量){
                    LookupArrayPayloadBytes=方式比較.探索表配列の実体バイト数
                });
            }else{
                試行一覧.Add(new(クエリ実行ID,観測した方式,経路,試行の反復番号,ミリ秒に換算する(経過時間の刻み),割り当て量){
                    OperatorId=方式比較.実行した演算ID,ReservedMemoryBytes=方式比較.予約付きハッシュの予約バイト数,ResidentDecision=方式比較.常駐結合の判断,
                    TypedCompositeProbe=型付き複合キーか?方式比較.型付き複合キー探索を使ったか:null,PeakBudgetMemoryBytes=メモリピーク?.PeakBytes
                });
            }
            return 方式比較;
            static double ミリ秒に換算する(long 観測した経過刻み)=>Stopwatch.GetElapsedTime(0,観測した経過刻み).TotalMilliseconds;
        }
    }
}
