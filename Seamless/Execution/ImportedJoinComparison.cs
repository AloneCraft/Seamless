using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using Seamless.Linq;
using Seamless.Transactions;

namespace Seamless.Execution;

internal readonly record struct ImportedJoinCalibrationInput(long OuterRows,long InnerRows,ulong OuterResidency,ulong InnerResidency,
    long StoreRevision,int LogicalProcessors,long MemoryLimitBytes);
internal sealed record ImportedJoinCostCalibration(ImportedJoinCalibrationInput Input,double HashMilliseconds,double PrimaryKeyMilliseconds,string ComparisonId,
    DateTimeOffset MeasuredAt){
    public TypedCompositeJoinCalibration? TypedComposite{get;init;}
    public long? VerifiedPreferenceRevision{get;init;}
}
internal sealed record TypedCompositeJoinCalibration(double ReservedMilliseconds,long ReservedBytes,long HashLookupPayloadBytes);
internal sealed record ScopedImportedJoinCalibration(ImportedJoinCostCalibration Profile,TransactionScope Scope,Assembly Assembly);


[EditorBrowsable(EditorBrowsableState.Never)]
public enum ImportedJoinComparisonMode{Automatic,Hash,PrimaryKey,DedicatedCalibration,ReservedHash,ResidentModel,ReservedHashInt32}

/// <summary>一度の公開クエリの比較実行にだけ適用する、取り込み結合一箇所の方式指定。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ImportedJoinComparison:IDisposable{
    private const string PointSwitch="Seamless.FLinq.CompareImportedJoinPrimaryKey";
    private static readonly AsyncLocal<ImportedJoinComparison?> current=new();
    private readonly string site;
    private readonly ImportedJoinComparisonMode mode;
    private readonly bool measureCalibrationInput;
    private readonly ScopedImportedJoinCalibration? dedicatedCalibration;
    private readonly ResidentJoinKernelProfile? residentKernelProfile;
    private readonly bool measureLookupBuild;
    private readonly bool useTypedCompositeProbe;
    private long lookupBuildStarted,lookupBuildBeforeBytes;
    private (long Ticks,long ThreadAllocatedBytes,int Builds) lookupBuild;
    private long? lookupArrayPayloadBytes;
    private int observed=-1,disposed;
    private int observedOperatorId=int.MinValue;

    private ImportedJoinComparison(string site,ImportedJoinComparisonMode mode,bool measureCalibrationInput,
        ScopedImportedJoinCalibration? dedicatedCalibration,ResidentJoinKernelProfile? residentKernelProfile,bool measureLookupBuild,bool useTypedCompositeProbe){
        this.site=site;
        this.mode=mode;
        this.measureCalibrationInput=measureCalibrationInput;
        this.dedicatedCalibration=dedicatedCalibration;
        this.residentKernelProfile=residentKernelProfile;
        this.measureLookupBuild=measureLookupBuild;
        this.useTypedCompositeProbe=useTypedCompositeProbe;
    }

    public static ImportedJoinComparison Begin(string site,ImportedJoinComparisonMode mode)=>Begin(site,mode,false);
    internal static ImportedJoinComparison Begin(string site,ImportedJoinComparisonMode mode,bool measureCalibrationInput,
        ScopedImportedJoinCalibration? dedicatedCalibration=null,ResidentJoinKernelProfile? residentKernelProfile=null,bool measureLookupBuild=false,
        bool useTypedCompositeProbe=false){
        ArgumentException.ThrowIfNullOrWhiteSpace(site);
        if(site.Length>128){throw new ArgumentOutOfRangeException(nameof(site));}
        if(!Enum.IsDefined(mode)||(mode==ImportedJoinComparisonMode.DedicatedCalibration)!=(dedicatedCalibration is not null)
            ||(mode==ImportedJoinComparisonMode.ResidentModel)!=(residentKernelProfile is not null)){
            throw new ArgumentOutOfRangeException(nameof(mode));
        }
        if(current.Value is {} held&&Volatile.Read(ref held.disposed)==0){throw new InvalidOperationException("A join comparison is already active in this execution.");}
        var comparison=new ImportedJoinComparison(site,mode,measureCalibrationInput,dedicatedCalibration,residentKernelProfile,measureLookupBuild,useTypedCompositeProbe);
        current.Value=comparison;
        return comparison;
    }

    public ImportedJoinLookupRoute? ActualRoute{
        get{
            var route=Volatile.Read(ref this.observed);
            return route<0?null:(ImportedJoinLookupRoute)route;
        }
    }
    internal int? ActualOperatorId{
        get{
            var id=Volatile.Read(ref this.observedOperatorId);
            return id<0?null:id;
        }
    }

    public static bool IsPrimaryKeyEnabled(string site){
        var comparison=ForSite(site);
        if(comparison?.mode==ImportedJoinComparisonMode.PrimaryKey){return true;}
        if(comparison?.mode==ImportedJoinComparisonMode.Hash){return false;}
        return AppContext.TryGetSwitch(PointSwitch,out var enabled)&&enabled;
    }

    internal ImportedJoinCalibrationInput? CalibrationInput{get;private set;}
    internal TransactionScope? CalibrationScope{get;private set;}
    internal Assembly? CalibrationAssembly{get;private set;}
    internal long? ReservedHashBytes{get;private set;}
    internal ResidentJoinDecision? ResidentDecision{get;private set;}
    internal (long Ticks,long ThreadAllocatedBytes,int Builds) LookupBuild=>this.lookupBuildStarted==0?this.lookupBuild:default;
    internal long? LookupArrayPayloadBytes=>this.lookupBuildStarted==0?this.lookupArrayPayloadBytes:null;
    internal bool UsedTypedCompositeProbe{get;private set;}
    internal bool TypedCompositeProbeAvailable{get;private set;}
    /// <summary>生成された結合が、明示的な比較指定に限り型付き探索キーを使う。</summary>
    public static bool TrySelectTypedCompositeProbe(string site){
        if(ForSite(site) is not{} comparison){return false;}
        comparison.TypedCompositeProbeAvailable=true;
        comparison.UsedTypedCompositeProbe=comparison.useTypedCompositeProbe;
        return comparison.UsedTypedCompositeProbe;
    }
    public static bool IsReservedHashRequested(string site)=>ForSite(site)?.mode==ImportedJoinComparisonMode.ReservedHash;
    public static bool IsReservedInt32HashRequested(string site)=>ForSite(site)?.mode==ImportedJoinComparisonMode.ReservedHashInt32;
    public static bool IsResidentModelRequested(string site)=>ForSite(site)?.mode==ImportedJoinComparisonMode.ResidentModel;
    internal static void RecordReservedHashBytes(string site,long bytes){
        if(ForSite(site) is{mode:ImportedJoinComparisonMode.ReservedHash or ImportedJoinComparisonMode.ResidentModel or ImportedJoinComparisonMode.ReservedHashInt32} comparison){
            comparison.ReservedHashBytes=bytes;
        }
    }
    internal static ResidentJoinDecision ChooseResident(string site,ImportedJoinCalibrationInput? input,bool? nullLiftedKey,bool supportsInt32Hash){
        if(ForSite(site) is not{residentKernelProfile:{} profile} comparison){
            throw new InvalidOperationException("A resident kernel profile was not attached to the comparison.");
        }
        return comparison.ResidentDecision=profile.Decide(input,nullLiftedKey,supportsInt32Hash);
    }
    internal static ResidentJoinDecision? ReadResidentDecision(string site)=>ForSite(site)?.ResidentDecision;
    internal static bool ShouldReadCalibrationInput(string site)=>ForSite(site)?.measureCalibrationInput==true;
    internal static void ObserveCalibrationInput(string site,ImportedJoinCalibrationInput? input,TransactionScope scope,Assembly assembly){
        if(ForSite(site) is{measureCalibrationInput:true} comparison){
            comparison.CalibrationInput=input;
            comparison.CalibrationScope=scope;
            comparison.CalibrationAssembly=assembly;
        }
    }

    internal static ImportedJoinCostCalibration? DedicatedCalibration(string site,TransactionScope scope,Assembly assembly)=>
        ForSite(site)?.dedicatedCalibration is{} calibration&&ReferenceEquals(calibration.Scope,scope)
            &&ReferenceEquals(calibration.Assembly,assembly)?calibration.Profile:null;

    public static ImportedJoinLookupRoute SelectRoute(string site,ImportedJoinComparisonMode? pin,bool eligible)=>
        SelectRoute(site,pin,eligible,null,null);

    internal static ImportedJoinLookupRoute SelectRoute(string site,ImportedJoinComparisonMode? pin,bool eligible,
        ImportedJoinCostCalibration? calibration,ImportedJoinCalibrationInput? input,bool typedCompositeEligible=false,double delayPercent=0,
        long? preferenceRevision=null){
        var comparison=ForSite(site);
        if(comparison?.mode==ImportedJoinComparisonMode.Hash){return ImportedJoinLookupRoute.HashSwitchDisabled;}
        if(comparison?.mode!=ImportedJoinComparisonMode.PrimaryKey){
            if(pin==ImportedJoinComparisonMode.Hash){return ImportedJoinLookupRoute.HashPinned;}
            if(pin==ImportedJoinComparisonMode.PrimaryKey){
                return eligible?ImportedJoinLookupRoute.PrimaryKeyPinned:ImportedJoinLookupRoute.HashPinIneligible;
            }
        }
        if(comparison?.mode!=ImportedJoinComparisonMode.PrimaryKey&&calibration is not null){
            if(!eligible||input is null||input.Value!=calibration.Input||
                calibration.VerifiedPreferenceRevision is{} verified&&verified!=(preferenceRevision??0)){
                return ImportedJoinLookupRoute.HashCalibrationMismatch;
            }
            if(calibration.TypedComposite is{} typed){
                if(!typedCompositeEligible||!IsMeasuredTime(calibration.HashMilliseconds)||!IsMeasuredTime(calibration.PrimaryKeyMilliseconds)||
                    !IsMeasuredTime(typed.ReservedMilliseconds)||typed.ReservedBytes<=0||typed.HashLookupPayloadBytes<=0){
                    return ImportedJoinLookupRoute.HashCalibrationMismatch;
                }
                if(comparison is null||comparison.mode is ImportedJoinComparisonMode.Automatic or ImportedJoinComparisonMode.DedicatedCalibration){
                    var fastest=Math.Min(typed.ReservedMilliseconds,Math.Min(calibration.HashMilliseconds,calibration.PrimaryKeyMilliseconds));
                    if(DelayPercent(calibration.PrimaryKeyMilliseconds,fastest)<=delayPercent){return ImportedJoinLookupRoute.PrimaryKeyTypedCalibrated;}
                    if(typed.ReservedMilliseconds==fastest&&typed.ReservedMilliseconds<calibration.HashMilliseconds||
                        typed.ReservedBytes<typed.HashLookupPayloadBytes&&DelayPercent(typed.ReservedMilliseconds,fastest)<=delayPercent){
                        return ImportedJoinLookupRoute.HashReservedTypedCalibrated;
                    }
                    return ImportedJoinLookupRoute.HashCalibrated;
                }
            }
            if(calibration.PrimaryKeyMilliseconds<calibration.HashMilliseconds){return ImportedJoinLookupRoute.PrimaryKeyCalibrated;}
            return ImportedJoinLookupRoute.HashCalibrated;
        }
        if(!IsPrimaryKeyEnabled(site)){return ImportedJoinLookupRoute.HashSwitchDisabled;}
        return eligible?ImportedJoinLookupRoute.PrimaryKey:ImportedJoinLookupRoute.HashReadOnlyCanonicalUnavailable;
    }

    private static bool IsMeasuredTime(double value)=>double.IsFinite(value)&&value>0;
    internal static double DelayPercent(double value,double fastest)=>(value/fastest-1)*100;

    internal static ImportedJoinLookupRoute Observe(string site,ImportedJoinLookupRoute route,int? operatorId){
        var comparison=ForSite(site);
        if(comparison is null){return route;}
        if(comparison.mode==ImportedJoinComparisonMode.ResidentModel&&comparison.ResidentDecision is null){
            throw new InvalidOperationException("The selected join did not reach the resident cost model.");
        }
        if(comparison.mode==ImportedJoinComparisonMode.ReservedHash&&route is not(ImportedJoinLookupRoute.HashReserved
            or ImportedJoinLookupRoute.PrimaryKeyHashReservationDenied or ImportedJoinLookupRoute.PrimaryKeyHashWorkspaceUnavailable
            or ImportedJoinLookupRoute.EmptyRight)){
            throw new InvalidOperationException("The selected join did not support the reserved hash comparison.");
        }
        if(comparison.mode==ImportedJoinComparisonMode.ReservedHashInt32&&route is not(ImportedJoinLookupRoute.HashReservedInt32
            or ImportedJoinLookupRoute.PrimaryKeyInt32HashReservationDenied or ImportedJoinLookupRoute.PrimaryKeyInt32HashWorkspaceUnavailable
            or ImportedJoinLookupRoute.EmptyRight)){
            throw new InvalidOperationException("The selected join did not support the reserved Int32 hash comparison.");
        }
        if(comparison.mode==ImportedJoinComparisonMode.PrimaryKey&&route is not(ImportedJoinLookupRoute.PrimaryKey or ImportedJoinLookupRoute.EmptyRight)){
            throw new InvalidOperationException("The selected join is not eligible for primary-key lookup in this read session.");
        }
        if(comparison.mode==ImportedJoinComparisonMode.Hash){
            if(route!=ImportedJoinLookupRoute.HashSwitchDisabled){throw new InvalidOperationException("The selected join did not use its hash lookup.");}
            route=ImportedJoinLookupRoute.HashComparison;
        }
        var prior=Interlocked.CompareExchange(ref comparison.observed,(int)route,-1);
        if(prior!=-1&&prior!=(int)route){throw new InvalidOperationException("The selected join used different routes in the same execution.");}
        var id=operatorId.GetValueOrDefault(-1);
        var priorId=Interlocked.CompareExchange(ref comparison.observedOperatorId,id,int.MinValue);
        if(priorId!=int.MinValue&&priorId!=id){throw new InvalidOperationException("The selected join used different operator identities in the same execution.");}
        if(comparison.measureLookupBuild&&route is ImportedJoinLookupRoute.HashComparison or ImportedJoinLookupRoute.HashReserved or ImportedJoinLookupRoute.HashReservedInt32){
            if(comparison.lookupBuildStarted==0){
                comparison.lookupBuildBeforeBytes=GC.GetAllocatedBytesForCurrentThread();
                comparison.lookupBuildStarted=Stopwatch.GetTimestamp();
            }else{
                // 旧生成コードなどで完了点がない場合は、間隔を推定せず診断だけ欠測にする。
                comparison.lookupBuildStarted=-1;
            }
        }
        return route;
    }

    /// <summary>生成コードの対象演算で探索表の構築を終えた時点を、明示的な診断試行に記録する。</summary>
    public static void RecordLookupBuildComplete(string site)=>CompleteLookupBuild(site);

    /// <summary>構築完了に加え、従来の探索表が保持する配列の要素領域を明示的な診断試行に記録する。</summary>
    public static void RecordLookupBuildComplete<TKey,TElement>(string site,in ContiguousLookupBuilder<TKey,TElement> lookup){
        if(CompleteLookupBuild(site) is{} comparison){
            comparison.RecordArrayPayloadBytes(lookup.PreparedArrayPayloadBytes);
        }
    }

    /// <summary>構築完了に加え、予約付き探索表が保持する配列の要素領域を明示的な診断試行に記録する。</summary>
    public static void RecordLookupBuildComplete<TKey,TElement>(string site,ReservedPrimaryKeyLookup<TKey,TElement> lookup)where TKey:notnull{
        if(CompleteLookupBuild(site) is{} comparison){
            comparison.RecordArrayPayloadBytes(lookup.ArrayPayloadBytes);
        }
    }

    private void RecordArrayPayloadBytes(long bytes){
        this.lookupArrayPayloadBytes=Math.Max(this.lookupArrayPayloadBytes.GetValueOrDefault(),bytes);
    }

    private static ImportedJoinComparison? CompleteLookupBuild(string site){
        if(ForSite(site) is not{measureLookupBuild:true,lookupBuildStarted:>0} comparison){return null;}
        var duration=Stopwatch.GetTimestamp()-comparison.lookupBuildStarted;
        var allocated=GC.GetAllocatedBytesForCurrentThread()-comparison.lookupBuildBeforeBytes;
        var previous=comparison.lookupBuild;
        comparison.lookupBuild=(previous.Ticks+duration,previous.ThreadAllocatedBytes+allocated,previous.Builds+1);
        comparison.lookupBuildStarted=0;
        return comparison;
    }

    private static ImportedJoinComparison? ForSite(string site){
        var comparison=current.Value;
        return comparison is not null&&Volatile.Read(ref comparison.disposed)==0&&comparison.site==site?comparison:null;
    }

    public void Dispose(){
        if(Interlocked.Exchange(ref this.disposed,1)==0&&ReferenceEquals(current.Value,this)){current.Value=null;}
    }
}
