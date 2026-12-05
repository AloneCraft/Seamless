using System.Buffers.Binary;
using System.Collections;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Seamless.Execution;
using Seamless.Transactions;

namespace Seamless.Database;

public sealed record ExpandedViewPredicateTrial(Guid ExecutionId,bool BeforeJoin,int Block,int Iteration,double Milliseconds);
public sealed record ExpandedViewPredicateCalibrationResult(long Rows,bool Published,ExpandedViewPredicateTrial[] Trials);

/// <summary>Measures and selects the two equivalent plans generated for an imported view predicate.</summary>
public static class ExpandedViewPredicateCalibration{
    private sealed record 校正条件(long ストア世代,int 論理CPU数,long メモリ上限);
    private sealed record 校正結果(校正条件 入力条件,string 比較ID,DateTimeOffset 計測時刻,double ビュー適用後の時間,double 結合前の時間);
    private sealed class 校正結果一覧{
        internal ImmutableDictionary<string,校正結果> 演算ごとの校正=ImmutableDictionary<string,校正結果>.Empty.WithComparers(StringComparer.Ordinal);
    }
    private sealed class 比較試行(DatabaseContainer DB,string 対象箇所,bool 先に評価するか){
        internal readonly DatabaseContainer 対象DB=DB;
        internal readonly string 演算箇所=対象箇所;
        internal readonly bool 結合前に評価するか=先に評価するか;
        internal 校正条件? 入力条件;
        internal bool? 実際に結合前に評価したか;
    }
    private static readonly ConditionalWeakTable<DatabaseContainer,校正結果一覧> DB別の校正結果=new();
    private static readonly AsyncLocal<比較試行?> 実行中の比較試行=new();

    private static 校正条件? 校正条件を取得する(DatabaseContainer 対象DB,TransactionScope 読取スコープ)=>
        読取スコープ.IsReadOnly&&ReferenceEquals(読取スコープ.QueryMemoryBudget,対象DB.ExecutionResources.Budget)
        &&読取スコープ.取り込み結合のストア世代!=long.MaxValue&&読取スコープ.取り込み結合のメモリ上限>0
        ?new(読取スコープ.取り込み結合のストア世代,Environment.ProcessorCount,読取スコープ.取り込み結合のメモリ上限):null;

    /// <summary>生成された読み取り入口で、校正と同じ条件にある場合にだけ結合前の評価を選ぶ。</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static bool Choose(DatabaseContainer database,TransactionScope scope,string site){
        var 比較試行=実行中の比較試行.Value;
        校正結果? 校正=null;
        string 理由;
        bool 結合前に処理するか=false;
        if(比較試行 is not null&&ReferenceEquals(比較試行.対象DB,database)&&比較試行.演算箇所==site){
            var 校正入力=校正条件を取得する(database,scope);
            結合前に処理するか=校正入力 is not null&&比較試行.結合前に評価するか&&SqlServer.Functions.SqlTemporal.DefaultDateTimeValid;
            比較試行.入力条件=校正入力;
            比較試行.実際に結合前に評価したか=結合前に処理するか;
            理由=結合前に処理するか?"FixedEarlyPredicate":比較試行.結合前に評価するか?"EarlyPredicateIneligible":"FixedLatePredicate";
        }else if(!DB別の校正結果.TryGetValue(database,out var 保存済み一覧)||!Volatile.Read(ref 保存済み一覧.演算ごとの校正).TryGetValue(site,out 校正)){
            理由="NoMatchingPredicateCalibration";
        }else if(校正条件を取得する(database,scope)!=校正.入力条件){
            理由="PredicateCalibrationInputChanged";
        }else if(!SqlServer.Functions.SqlTemporal.DefaultDateTimeValid){
            理由="DefaultDateTimeNotValidated";
        }else{
            結合前に処理するか=true;
            理由="MeasuredEarlyPredicate";
        }
        if(QueryProfiler.Current is{} 実行プロファイラー){
            var 実際の結果=結合前に処理するか?"BeforeJoin":"AfterView";
            実行プロファイラー.RecordDecision(new("ExpandedViewPredicate",site,実際の結果,理由,[
                new("BeforeJoin",結合前に処理するか?"Selected":"Excluded",理由),
                new("AfterView",結合前に処理するか?"Available":"Selected",理由)
            ]){
                SelectedRoute=実際の結果,CalibrationId=校正?.比較ID,CalibrationMeasuredAt=校正?.計測時刻,
                ComparedRoutes=校正 is null?null:["AfterView","BeforeJoin"],
                Calibration=校正 is null?null:[
                    new("AfterView",校正.ビュー適用後の時間,"ms","FixedMeasuredMedian"),
                    new("BeforeJoin",校正.結合前の時間,"ms","FixedMeasuredMedian"),
                    new("LogicalProcessors",校正.入力条件.論理CPU数,"workers","ExecutionEnvironment"),
                    new("MemoryLimit",校正.入力条件.メモリ上限,"bytes","ExecutionBudget")
                ]
            });
        }
        return 結合前に処理するか;
    }

    /// <summary>同じ公開ビューとスナップショットで比較し、両順・両ブロックで短縮した場合に登録する。</summary>
    public static ExpandedViewPredicateCalibrationResult Calibrate(DatabaseQuery query,DatabaseContainer database,
        Func<object?,ReadOnlyMemory<byte>> encodeRow,CancellationToken cancellation=default)=>
        Calibrate(query,database,encodeRow,null,cancellation);

    internal static ExpandedViewPredicateCalibrationResult Calibrate(DatabaseQuery クエリ,DatabaseContainer database,
        Func<object?,ReadOnlyMemory<byte>> 行を符号化する,Func<bool,int,int,double>? 固定試行時間,CancellationToken 取消トークン=default){
        var 対象DB=database;
        ArgumentNullException.ThrowIfNull(クエリ,"query");
        ArgumentNullException.ThrowIfNull(対象DB,"database");
        ArgumentNullException.ThrowIfNull(行を符号化する,"encodeRow");
        if(クエリ.Kind!=global::Seamless.Database.System.DatabaseObjectKind.View||クエリ.OpenStageSession is not{} 読取を開く){
            throw new NotSupportedException("This query does not provide a comparable published view.");
        }
        if(実行中の比較試行.Value is not null||QueryProfiler.Current is not null
            ||対象DB.Options.GatewayProfile is not null||対象DB.Options.TransactionHistory is not null||対象DB.Options.PreparedTransactionWal){
            throw new NotSupportedException("Calibration requires an unprofiled current-value read snapshot.");
        }

        _=SqlServer.Functions.SqlSession.Default;
        using var セッション=読取を開く(対象DB,取消トークン);
        校正条件? 計測条件=null;
        (long Rows,byte[] Digest)? 期待結果=null;
        List<ExpandedViewPredicateTrial> 試行一覧=[];
        for(var ブロック=0;ブロック<2;ブロック++){
            for(var 反復番号=0;反復番号<=8;反復番号++){
                var 先頭=(ブロック+反復番号)%2!=0;
                試行を実行する(先頭,ブロック,反復番号);
                試行を実行する(!先頭,ブロック,反復番号);
            }
        }

        var 結合前評価が速いか=校正を反映する(対象DB,クエリ.Name,計測条件,試行一覧);
        return new(期待結果!.Value.Rows,結合前評価が速いか,試行一覧.ToArray());

        void 試行を実行する(bool 結合前に評価するか,int ブロック番号,int 反復番号){
            取消トークン.ThrowIfCancellationRequested();
            var 比較試行=new 比較試行(対象DB,クエリ.Name,結合前に評価するか);
            実行中の比較試行.Value=比較試行;
            try{
                using var ハッシュ値=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                Span<byte> 長さ=stackalloc byte[sizeof(int)];
                long 結果行数=0,結果照合の経過時間=0;
                var 開始時刻=Stopwatch.GetTimestamp();
                if(セッション.ExecuteFinal([]) is not IEnumerable 結果){throw new InvalidOperationException("The view did not return rows.");}
                foreach(var 行 in SqlServer.Functions.SqlProjection.ReadSqlRows(結果)){
                    取消トークン.ThrowIfCancellationRequested();
                    var 結果照合開始時刻=Stopwatch.GetTimestamp();
                    var バイト数=行を符号化する(行).Span;
                    BinaryPrimitives.WriteInt32LittleEndian(長さ,バイト数.Length);
                    ハッシュ値.AppendData(長さ);
                    ハッシュ値.AppendData(バイト数);
                    結果照合の経過時間+=Stopwatch.GetTimestamp()-結果照合開始時刻;
                    結果行数++;
                }
                var 経過時間=Stopwatch.GetTimestamp()-開始時刻-結果照合の経過時間;
                if(比較試行.入力条件 is not{} 校正入力||比較試行.実際に結合前に評価したか!=結合前に評価するか){
                    throw new NotSupportedException("The requested expanded view predicate branch was not reached.");
                }
                if(計測条件 is{} 直前の値&&直前の値!=校正入力){throw new InvalidOperationException("Predicate calibration input changed.");}
                計測条件=校正入力;
                var ハッシュ=ハッシュ値.GetHashAndReset();
                if(期待結果 is{} 以前の値&&(以前の値.Rows!=結果行数||!以前の値.Digest.AsSpan().SequenceEqual(ハッシュ))){
                    throw new InvalidDataException("The expanded view predicate changed the values, occurrences or order.");
                }
                期待結果??=(結果行数,ハッシュ);
                試行一覧.Add(new(Guid.NewGuid(),結合前に評価するか,ブロック番号,反復番号,
                    固定試行時間?.Invoke(結合前に評価するか,ブロック番号,反復番号)??Stopwatch.GetElapsedTime(0,経過時間).TotalMilliseconds));
            }finally{実行中の比較試行.Value=null;}
        }
    }

    private static bool 校正を反映する(DatabaseContainer 対象DB,string 演算箇所,校正条件? 計測条件,List<ExpandedViewPredicateTrial> 試行一覧){
        var 定常試行=試行一覧.Where(項目=>項目.Iteration!=0).ToArray();
        var 結合前の時間=中央値を取得する(定常試行.Where(項目=>項目.BeforeJoin).Select(項目=>項目.Milliseconds));
        var ビュー適用後の時間=中央値を取得する(定常試行.Where(項目=>!項目.BeforeJoin).Select(項目=>項目.Milliseconds));
        var 結合前評価が速いか=結合前の時間<ビュー適用後の時間&&定常試行.GroupBy(行=>行.Block).All(ブロック=>
            ブロック.GroupBy(行=>行.Iteration).GroupBy(試行の組=>試行の組.First().BeforeJoin).All(順序=>
                中央値を取得する(順序.Select(試行の組=>試行の組.Single(行=>行.BeforeJoin).Milliseconds-試行の組.Single(行=>!行.BeforeJoin).Milliseconds))<0));
        if(計測条件 is{} 条件){
            登録を更新する(対象DB,演算箇所,条件,結合前評価が速いか?new 校正結果(条件,試行一覧[0].ExecutionId.ToString("D"),DateTimeOffset.UtcNow,ビュー適用後の時間,結合前の時間):null);
        }
        return 結合前評価が速いか;
    }

    /// <summary>
    /// 計測を経ずに固定の校正値を登録する(試験用)。計測と同じ規則で、結合前の時間がビュー適用後より短いときだけ登録し、そうでなければ同じ条件の登録を消す。
    /// 入力条件(データの版・メモリ上限)は呼び出し側が与える。CPU 数は実行環境の値を使う。
    /// </summary>
    internal static bool 固定の校正値を登録する(DatabaseContainer 対象DB,string 演算箇所,long ストア世代,long メモリ上限,
        double ビュー適用後の時間,double 結合前の時間,string 比較ID,DateTimeOffset 計測時刻){
        var 条件=new 校正条件(ストア世代,Environment.ProcessorCount,メモリ上限);
        var 結合前評価が速いか=結合前の時間<ビュー適用後の時間;
        登録を更新する(対象DB,演算箇所,条件,結合前評価が速いか?new 校正結果(条件,比較ID,計測時刻,ビュー適用後の時間,結合前の時間):null);
        return 結合前評価が速いか;
    }

    // 校正値があれば登録し、無ければ同じ入力条件の登録を消す。
    private static void 登録を更新する(DatabaseContainer 対象DB,string 演算箇所,校正条件 条件,校正結果? 校正){
        if(校正 is not null){
            var ストア=DB別の校正結果.GetValue(対象DB,static _=>new());
            ImmutableInterlocked.AddOrUpdate(ref ストア.演算ごとの校正,演算箇所,校正,(_,_)=>校正);
            return;
        }
        if(!DB別の校正結果.TryGetValue(対象DB,out var 保存済み一覧)){return;}
        while(true){
            var 以前の値=Volatile.Read(ref 保存済み一覧.演算ごとの校正);
            if(!以前の値.TryGetValue(演算箇所,out var 保存済み)||保存済み.入力条件!=条件){break;}
            if(ReferenceEquals(Interlocked.CompareExchange(ref 保存済み一覧.演算ごとの校正,以前の値.Remove(演算箇所),以前の値),以前の値)){break;}
        }
    }

    private static double 中央値を取得する(IEnumerable<double> 標本一覧){
        var 整列済み=標本一覧.Order().ToArray();
        return (整列済み[(整列済み.Length-1)/2]+整列済み[整列済み.Length/2])/2;
    }
}
