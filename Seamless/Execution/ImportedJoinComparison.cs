using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using Seamless.Linq;
using Seamless.Transactions;

namespace Seamless.Execution;

[EditorBrowsable(EditorBrowsableState.Never)]
public enum ImportedJoinComparisonMode{Automatic,Hash,PrimaryKey,DedicatedCalibration,ReservedHash,ResidentModel,ReservedHashInt32}

/// <summary>一度の公開クエリの比較実行にだけ適用する、取り込み結合一箇所の方式指定。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ImportedJoinComparison:IDisposable{
    private const string 主キー探索の切替名="Seamless.FLinq.CompareImportedJoinPrimaryKey";
    private static readonly AsyncLocal<ImportedJoinComparison?> 現在の比較=new();
    private readonly string 比較対象の演算箇所;
    private readonly ImportedJoinComparisonMode 比較方式;
    private readonly bool 校正入力を記録するか;
    private readonly 読取スコープ付き結合校正? 専用校正;
    private readonly ResidentJoinKernelProfile? 常駐結合の基礎校正;
    private readonly bool 探索表構築を計測するか;
    private readonly bool 型付き複合キー探索を使うか;
    private readonly bool ストレージ入力を記録するか;
    private bool ストレージ入力を記録したか;
    private long 探索表構築の開始時刻,探索表構築前の割り当てバイト数;
    private (long Ticks,long ThreadAllocatedBytes,int Builds) 探索表構築の計測値;
    private long? 探索表配列のバイト数;
    private int 観測済みの経路=-1,破棄状態;
    private int 観測済みの演算ID=int.MinValue;

    private ImportedJoinComparison(string 比較対象の演算箇所,ImportedJoinComparisonMode 比較方式,bool 校正入力を取得するか,
        読取スコープ付き結合校正? 専用校正値,ResidentJoinKernelProfile? 常駐結合の基礎校正,bool 探索表構築を計測するか,bool 型付き複合キー探索を使うか,
        bool ストレージ入力を記録するか){
        this.比較対象の演算箇所=比較対象の演算箇所;
        this.比較方式=比較方式;
        this.校正入力を記録するか=校正入力を取得するか;
        this.専用校正=専用校正値;
        this.常駐結合の基礎校正=常駐結合の基礎校正;
        this.探索表構築を計測するか=探索表構築を計測するか;
        this.型付き複合キー探索を使うか=型付き複合キー探索を使うか;
        this.ストレージ入力を記録するか=ストレージ入力を記録するか;
    }

    public static ImportedJoinComparison Begin(string site,ImportedJoinComparisonMode mode)=>比較計測を開始する(site,mode,false);
    internal static ImportedJoinComparison 比較計測を開始する(string 演算箇所,ImportedJoinComparisonMode 比較する方式,bool 校正入力を計測するか,
        読取スコープ付き結合校正? 専用校正値=null,ResidentJoinKernelProfile? 常駐結合の校正=null,bool 探索表構築を計測するか=false,
        bool 型付き複合キー探索を使うか=false,bool ストレージ入力を記録するか=false){
        ArgumentException.ThrowIfNullOrWhiteSpace(演算箇所,"site");
        if(演算箇所.Length>128){throw new ArgumentOutOfRangeException("site");}
        if(!Enum.IsDefined(比較する方式)||(比較する方式==ImportedJoinComparisonMode.DedicatedCalibration)!=(専用校正値 is not null)
            ||(比較する方式==ImportedJoinComparisonMode.ResidentModel)!=(常駐結合の校正 is not null)){
            throw new ArgumentOutOfRangeException("mode");
        }
        if(現在の比較.Value is{} 実行中の比較&&Volatile.Read(ref 実行中の比較.破棄状態)==0){throw new InvalidOperationException("A join comparison is already active in this execution.");}
        var 対象の比較=new ImportedJoinComparison(演算箇所,比較する方式,校正入力を計測するか,専用校正値,常駐結合の校正,探索表構築を計測するか,
            型付き複合キー探索を使うか,ストレージ入力を記録するか);
        現在の比較.Value=対象の比較;
        return 対象の比較;
    }

    public ImportedJoinLookupRoute? ActualRoute{
        get{
            var 経路=Volatile.Read(ref this.観測済みの経路);
            return 経路<0?null:(ImportedJoinLookupRoute)経路;
        }
    }
    internal int? 実行した演算ID{
        get{
            var 識別子=Volatile.Read(ref this.観測済みの演算ID);
            return 識別子<0?null:識別子;
        }
    }

    public static bool IsPrimaryKeyEnabled(string site){
        var 対象の比較=演算箇所の比較を取得する(site);
        if(対象の比較?.比較方式==ImportedJoinComparisonMode.PrimaryKey){return true;}
        if(対象の比較?.比較方式==ImportedJoinComparisonMode.Hash){return false;}
        return AppContext.TryGetSwitch(主キー探索の切替名,out var 有効か)&&有効か;
    }

    internal 取り込み結合校正入力? 校正入力{get;private set;}
    internal (JoinStorageTableId[]? Outer,JoinStorageTableId[]? Inner) 入力側のストア一覧{get;private set;}
    internal TransactionScope? 校正の読取スコープ{get;private set;}
    internal Assembly? 校正対象アセンブリ{get;private set;}
    internal long? 予約付きハッシュの予約バイト数{get;private set;}
    internal ResidentJoinDecision? 常駐結合の判断{get;private set;}
    internal (long Ticks,long ThreadAllocatedBytes,int Builds) 探索表構築の観測=>this.探索表構築の開始時刻==0?this.探索表構築の計測値:default;
    internal long? 探索表配列の実体バイト数=>this.探索表構築の開始時刻==0?this.探索表配列のバイト数:null;
    internal bool 型付き複合キー探索を使ったか{get;private set;}
    internal bool 型付き複合キー探索を使えたか{get;private set;}
    /// <summary>生成された結合が、明示的な比較指定に限り型付き探索キーを使う。</summary>
    public static bool TrySelectTypedCompositeProbe(string site){
        if(演算箇所の比較を取得する(site) is not{} 対象の比較){return false;}
        対象の比較.型付き複合キー探索を使えたか=true;
        対象の比較.型付き複合キー探索を使ったか=対象の比較.型付き複合キー探索を使うか;
        return 対象の比較.型付き複合キー探索を使ったか;
    }
    public static bool IsReservedHashRequested(string site)=>演算箇所の比較を取得する(site)?.比較方式==ImportedJoinComparisonMode.ReservedHash;
    public static bool IsReservedInt32HashRequested(string site)=>演算箇所の比較を取得する(site)?.比較方式==ImportedJoinComparisonMode.ReservedHashInt32;
    public static bool IsResidentModelRequested(string site)=>演算箇所の比較を取得する(site)?.比較方式==ImportedJoinComparisonMode.ResidentModel;
    internal static void 予約付きハッシュのバイト数を記録する(string 演算箇所,long バイト数){
        if(演算箇所の比較を取得する(演算箇所) is{比較方式:ImportedJoinComparisonMode.ReservedHash or ImportedJoinComparisonMode.ResidentModel or ImportedJoinComparisonMode.ReservedHashInt32} 対象の比較){
            対象の比較.予約付きハッシュの予約バイト数=バイト数;
        }
    }
    internal static ResidentJoinDecision 常駐結合方式を選択する(string 演算箇所,取り込み結合校正入力? 校正入力,bool? NULL許容キーか,bool 整数ハッシュを使用できるか){
        if(演算箇所の比較を取得する(演算箇所) is not{常駐結合の基礎校正:{} 校正} 比較){
            throw new InvalidOperationException("A resident kernel profile was not attached to the comparison.");
        }
        return 比較.常駐結合の判断=校正.方式を選択する(校正入力,NULL許容キーか,整数ハッシュを使用できるか);
    }
    internal static ResidentJoinDecision? 常駐結合の判断を読む(string 演算箇所)=>演算箇所の比較を取得する(演算箇所)?.常駐結合の判断;
    internal static bool 校正入力を取得するか(string 演算箇所)=>演算箇所の比較を取得する(演算箇所)?.校正入力を記録するか==true;
    internal static void 校正入力を記録する(string 演算箇所,取り込み結合校正入力? 校正入力,TransactionScope 読取スコープ,Assembly 対象アセンブリ,
        in StrategySelectionInput 入力条件){
        if(演算箇所の比較を取得する(演算箇所) is not{} 比較){return;}
        if(比較.校正入力を記録するか){
            比較.校正入力=校正入力;
            比較.校正の読取スコープ=読取スコープ;
            比較.校正対象アセンブリ=対象アセンブリ;
        }
        if(比較.ストレージ入力を記録するか){比較.ストレージ入力を記録する(入力条件.校正対象ストアを取得する(読取スコープ));}
    }

    private void ストレージ入力を記録する((JoinStorageTableId[]? Outer,JoinStorageTableId[]? Inner) 入力一覧){
        if(!this.ストレージ入力を記録したか){
            this.入力側のストア一覧=入力一覧;
            this.ストレージ入力を記録したか=true;
            return;
        }
        var (外側入力,内側入力)=this.入力側のストア一覧;
        if(!外側入力.AsSpan().SequenceEqual(入力一覧.Outer)){外側入力=null;}
        if(!内側入力.AsSpan().SequenceEqual(入力一覧.Inner)){内側入力=null;}
        this.入力側のストア一覧=(外側入力,内側入力);
    }

    internal static 取り込み結合費用校正? 専用校正を取得する(string 演算箇所,TransactionScope 読取スコープ,Assembly 対象アセンブリ)=>
        演算箇所の比較を取得する(演算箇所)?.専用校正 is{} 校正&&ReferenceEquals(校正.読取スコープ,読取スコープ)
            &&ReferenceEquals(校正.公開アセンブリ,対象アセンブリ)?校正.校正値:null;

    public static ImportedJoinLookupRoute SelectRoute(string site,ImportedJoinComparisonMode? pin,bool eligible)=>
        方式を選択する(null,new(site,pin,eligible));

    internal static ImportedJoinLookupRoute 方式を選択する(取り込み結合費用校正? 校正,
        in 取り込み結合の方式選択入力 選択入力){
        var 主キー探索が可能か=選択入力.主キー探索が可能か;
        var 比較=演算箇所の比較を取得する(選択入力.演算箇所);
        if(比較?.比較方式==ImportedJoinComparisonMode.Hash)
            return ImportedJoinLookupRoute.HashSwitchDisabled;
        if(比較?.比較方式!=ImportedJoinComparisonMode.PrimaryKey){
            if(選択入力.固定方式==ImportedJoinComparisonMode.Hash)
                return ImportedJoinLookupRoute.HashPinned;
            if(選択入力.固定方式==ImportedJoinComparisonMode.PrimaryKey){
                return 主キー探索が可能か?ImportedJoinLookupRoute.PrimaryKeyPinned:ImportedJoinLookupRoute.HashPinIneligible;
            }
        }
        if(比較?.比較方式!=ImportedJoinComparisonMode.PrimaryKey&&校正 is not null){
            if(!主キー探索が可能か||選択入力.校正入力!=校正.Input||
                校正.VerifiedPreferenceRevision is{} 検証済み設定版&&検証済み設定版!=(選択入力.設定版??0)){
                return ImportedJoinLookupRoute.HashCalibrationMismatch;
            }
            if(校正.TypedComposite is{} 複合キー校正){
                if(!選択入力.型付き複合キーを使用できるか||!予約付きハッシュ戦略.校正を使用できるか(校正,複合キー校正)){
                    return ImportedJoinLookupRoute.HashCalibrationMismatch;
                }
                if(比較 is null||比較.比較方式 is ImportedJoinComparisonMode.Automatic or ImportedJoinComparisonMode.DedicatedCalibration){
                    return 予約付きハッシュ戦略.方式を選択する(校正,複合キー校正,選択入力.許容遅延率);
                }
            }
            if(校正.PrimaryKeyMilliseconds<校正.HashMilliseconds)
                return 校正.HashPeakBudgetMemoryBytes<校正.PrimaryKeyPeakBudgetMemoryBytes&&
                    相対遅延率を求める(校正.HashMilliseconds,校正.PrimaryKeyMilliseconds)<=選択入力.許容遅延率
                        ?ImportedJoinLookupRoute.HashCalibrated:ImportedJoinLookupRoute.PrimaryKeyCalibrated;
            if(校正.PrimaryKeyPeakBudgetMemoryBytes<校正.HashPeakBudgetMemoryBytes&&
                相対遅延率を求める(校正.PrimaryKeyMilliseconds,校正.HashMilliseconds)<=選択入力.許容遅延率)
                return ImportedJoinLookupRoute.PrimaryKeyCalibrated;
            return ImportedJoinLookupRoute.HashCalibrated;
        }
        if(!IsPrimaryKeyEnabled(選択入力.演算箇所))
            return ImportedJoinLookupRoute.HashSwitchDisabled;
        return 主キー探索が可能か?ImportedJoinLookupRoute.PrimaryKey:ImportedJoinLookupRoute.HashReadOnlyCanonicalUnavailable;
    }

    internal static double 相対遅延率を求める(double 比較対象時間,double 最速時間)=>(比較対象時間/最速時間-1)*100;

    internal static ImportedJoinLookupRoute 実行した経路を記録する(string 演算箇所,ImportedJoinLookupRoute 経路,int? 演算ID){
        var 対象の比較=演算箇所の比較を取得する(演算箇所);
        if(対象の比較 is null){return 経路;}
        if(対象の比較.比較方式==ImportedJoinComparisonMode.ResidentModel&&対象の比較.常駐結合の判断 is null){
            throw new InvalidOperationException("The selected join did not reach the resident cost model.");
        }
        if(対象の比較.比較方式==ImportedJoinComparisonMode.ReservedHash&&経路 is not(ImportedJoinLookupRoute.HashReserved
            or ImportedJoinLookupRoute.PrimaryKeyHashReservationDenied or ImportedJoinLookupRoute.PrimaryKeyHashWorkspaceUnavailable
            or ImportedJoinLookupRoute.EmptyRight)){
            throw new InvalidOperationException("The selected join did not support the reserved hash comparison.");
        }
        if(対象の比較.比較方式==ImportedJoinComparisonMode.ReservedHashInt32&&経路 is not(ImportedJoinLookupRoute.HashReservedInt32
            or ImportedJoinLookupRoute.PrimaryKeyInt32HashReservationDenied or ImportedJoinLookupRoute.PrimaryKeyInt32HashWorkspaceUnavailable
            or ImportedJoinLookupRoute.EmptyRight)){
            throw new InvalidOperationException("The selected join did not support the reserved Int32 hash comparison.");
        }
        if(対象の比較.比較方式==ImportedJoinComparisonMode.PrimaryKey&&経路 is not(ImportedJoinLookupRoute.PrimaryKey or ImportedJoinLookupRoute.EmptyRight)){
            throw new InvalidOperationException("The selected join is not eligible for primary-key lookup in this read session.");
        }
        if(対象の比較.比較方式==ImportedJoinComparisonMode.Hash){
            if(経路!=ImportedJoinLookupRoute.HashSwitchDisabled){throw new InvalidOperationException("The selected join did not use its hash lookup.");}
            経路=ImportedJoinLookupRoute.HashComparison;
        }
        var 以前の値=Interlocked.CompareExchange(ref 対象の比較.観測済みの経路,(int)経路,-1);
        if(以前の値!=-1&&以前の値!=(int)経路){throw new InvalidOperationException("The selected join used different routes in the same execution.");}
        var 識別子=演算ID.GetValueOrDefault(-1);
        var 前回の識別子=Interlocked.CompareExchange(ref 対象の比較.観測済みの演算ID,識別子,int.MinValue);
        if(前回の識別子!=int.MinValue&&前回の識別子!=識別子){throw new InvalidOperationException("The selected join used different operator identities in the same execution.");}
        if(対象の比較.探索表構築を計測するか&&経路 is ImportedJoinLookupRoute.HashComparison or ImportedJoinLookupRoute.HashReserved or ImportedJoinLookupRoute.HashReservedInt32){
            if(対象の比較.探索表構築の開始時刻==0){
                対象の比較.探索表構築前の割り当てバイト数=GC.GetAllocatedBytesForCurrentThread();
                対象の比較.探索表構築の開始時刻=Stopwatch.GetTimestamp();
            }else{
                // 旧生成コードなどで完了点がない場合は、間隔を推定せず診断だけ欠測にする。
                対象の比較.探索表構築の開始時刻=-1;
            }
        }
        return 経路;
    }

    /// <summary>生成コードの対象演算で探索表の構築を終えた時点を、明示的な診断試行に記録する。</summary>
    public static void RecordLookupBuildComplete(string site)=>探索表構築の計測を終える(site);

    /// <summary>構築完了に加え、従来の探索表が保持する配列の要素領域を明示的な診断試行に記録する。</summary>
    public static void RecordLookupBuildComplete<TKey,TElement>(string site,in ContiguousLookupBuilder<TKey,TElement> lookup){
        if(探索表構築の計測を終える(site) is{} 対象の比較){
            対象の比較.配列の使用量を記録する(lookup.PreparedArrayPayloadBytes);
        }
    }

    /// <summary>構築完了に加え、予約付き探索表が保持する配列の要素領域を明示的な診断試行に記録する。</summary>
    public static void RecordLookupBuildComplete<TKey,TElement>(string site,ReservedPrimaryKeyLookup<TKey,TElement> lookup)where TKey:notnull{
        if(探索表構築の計測を終える(site) is{} 対象の比較){
            対象の比較.配列の使用量を記録する(lookup.ArrayPayloadBytes);
        }
    }

    private void 配列の使用量を記録する(long バイト数){
        this.探索表配列のバイト数=Math.Max(this.探索表配列のバイト数.GetValueOrDefault(),バイト数);
    }

    private static ImportedJoinComparison? 探索表構築の計測を終える(string 演算箇所){
        if(演算箇所の比較を取得する(演算箇所) is not{探索表構築を計測するか:true,探索表構築の開始時刻:>0} 対象の比較){return null;}
        var 所要時間=Stopwatch.GetTimestamp()-対象の比較.探索表構築の開始時刻;
        var 割り当て量=GC.GetAllocatedBytesForCurrentThread()-対象の比較.探索表構築前の割り当てバイト数;
        var 直前の値=対象の比較.探索表構築の計測値;
        対象の比較.探索表構築の計測値=(直前の値.Ticks+所要時間,直前の値.ThreadAllocatedBytes+割り当て量,直前の値.Builds+1);
        対象の比較.探索表構築の開始時刻=0;
        return 対象の比較;
    }

    private static ImportedJoinComparison? 演算箇所の比較を取得する(string 演算箇所){
        var 対象の比較=現在の比較.Value;
        return 対象の比較 is not null&&Volatile.Read(ref 対象の比較.破棄状態)==0&&対象の比較.比較対象の演算箇所==演算箇所?対象の比較:null;
    }

    public void Dispose(){
        if(Interlocked.Exchange(ref this.破棄状態,1)==0&&ReferenceEquals(現在の比較.Value,this)){現在の比較.Value=null;}
    }
}
