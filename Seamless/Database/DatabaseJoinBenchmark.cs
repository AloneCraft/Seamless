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
}

public sealed record DatabaseJoinBenchmarkResult(long Rows,DatabaseJoinBenchmarkTrial[] Trials){
    internal DatabaseJoinBenchmarkCalibration? DedicatedCalibration{get;init;}
    internal DatabaseJoinStorageEvidence[]? StorageObservations{get;init;}
    internal ResidentJoinKernelProfile? ResidentKernel{get;init;}
    internal JoinLookupStageObservation[]? LookupStageObservations{get;init;}
    internal DatabaseJoinCalibrationVerification? Verification{get;init;}
    internal DatabaseCalibrationPosition? Position{get;init;}
    internal int ReusedSteadyTrials{get;init;}
}
internal sealed record DatabaseJoinCalibrationCheckpoint(DatabaseCalibrationPosition Position,ImportedJoinCalibrationInput Input,
    long? PreferenceRevision,double DelayPercent,long AvailableMemoryBytes,long ReservedBytes,long HashLookupPayloadBytes,
    long Rows,byte[] ResultDigest,DatabaseJoinBenchmarkTrial[] Trials);
internal sealed record DatabaseJoinCalibrationVerification(Guid BaselineExecutionId,Guid SelectedExecutionId,
    ImportedJoinLookupRoute ActualRoute,long Rows,string ResultDigest,long? PreferenceRevision);
internal sealed class DatabaseJoinResultMismatchException():Exception("The view results differ in values, occurrences, or order.");
internal sealed record DatabaseJoinBenchmarkCalibration(double ElapsedMilliseconds,DatabaseJoinBenchmarkTrial[] Trials,
    ImportedJoinCostCalibration? Profile,string? UnavailableReason);
internal sealed record DatabaseJoinStorageEvidence(Guid ExecutionId,ImportedJoinComparisonMode Mode,ImportedJoinLookupRoute Route,
    int? OperatorId,QueryStorageReadSummary Reads);

/// <summary>同じ公開クエリの読み取り時点を全試行で共有し、一箇所の結合方式を比較する。</summary>
public static class DatabaseJoinBenchmark{
    private const int SteadyTrials=6;
    private static readonly ImportedJoinComparisonMode[] modes=[ImportedJoinComparisonMode.Hash,ImportedJoinComparisonMode.PrimaryKey,ImportedJoinComparisonMode.Automatic];

    public static DatabaseJoinBenchmarkResult Run(DatabaseQuery query,DatabaseContainer database,string site,
        Func<object?,ReadOnlyMemory<byte>> encodeRow,CancellationToken cancellation=default)=>
        RunCore(query,database,site,encodeRow,false,cancellation);

    /// <summary>同じDBインスタンスの同じデータに対し、固定方式を実測して通常実行の費用判断に登録する。</summary>
    public static DatabaseJoinBenchmarkResult Calibrate(DatabaseQuery query,DatabaseContainer database,string site,
        Func<object?,ReadOnlyMemory<byte>> encodeRow,CancellationToken cancellation=default)=>
        RunCore(query,database,site,encodeRow,true,cancellation);

    internal static DatabaseJoinBenchmarkResult MeasurePublishedTypedComposite(DatabaseQuery query,DatabaseContainer database,string site,
        Func<object?,ReadOnlyMemory<byte>> encodeRow,CancellationToken cancellation,DatabaseJoinCalibrationCheckpoint? resume=null,
        Action<DatabaseJoinCalibrationCheckpoint?>? reportCheckpoint=null)=>
        RunCore(query,database,site,encodeRow,true,cancellation,verifyPublished:true,resume:resume,reportCheckpoint:reportCheckpoint);

    internal static DatabaseJoinBenchmarkResult CompareDedicatedCalibration(DatabaseQuery query,DatabaseContainer database,string site,
        Func<object?,ReadOnlyMemory<byte>> encodeRow,CancellationToken cancellation)=>
        RunCore(query,database,site,encodeRow,false,cancellation,compareDedicated:true);

    internal static DatabaseJoinBenchmarkResult CompareReservedHash(DatabaseQuery query,DatabaseContainer database,string site,
        Func<object?,ReadOnlyMemory<byte>> encodeRow,CancellationToken cancellation)=>
        RunCore(query,database,site,encodeRow,false,cancellation,compareDedicated:true,includeReservedHash:true);

    internal static DatabaseJoinBenchmarkResult CompareResidentModel(DatabaseQuery query,DatabaseContainer database,string site,
        Func<object?,ReadOnlyMemory<byte>> encodeRow,CancellationToken cancellation)=>
        RunCore(query,database,site,encodeRow,false,cancellation,compareDedicated:true,includeReservedHash:true,includeResidentModel:true);

    internal static DatabaseJoinBenchmarkResult CompareReservedHashInt32(DatabaseQuery query,DatabaseContainer database,string site,
        Func<object?,ReadOnlyMemory<byte>> encodeRow,bool includeResidentModel,CancellationToken cancellation,ResidentJoinKernelProfile? residentBasis=null)=>
        RunCore(query,database,site,encodeRow,false,cancellation,compareDedicated:true,
            includeReservedHash:true,includeResidentModel:includeResidentModel,includeReservedHashInt32:true,residentBasis:residentBasis);

    private static DatabaseJoinBenchmarkResult RunCore(DatabaseQuery query,DatabaseContainer database,string site,
        Func<object?,ReadOnlyMemory<byte>> encodeRow,bool calibrate,CancellationToken cancellation,bool compareDedicated=false,
        bool includeReservedHash=false,bool includeResidentModel=false,bool includeReservedHashInt32=false,ResidentJoinKernelProfile? residentBasis=null,
        bool verifyPublished=false,DatabaseJoinCalibrationCheckpoint? resume=null,Action<DatabaseJoinCalibrationCheckpoint?>? reportCheckpoint=null){
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(site);
        ArgumentNullException.ThrowIfNull(encodeRow);
        if(query.Kind!=global::Seamless.Database.System.DatabaseObjectKind.View||query.OpenStageSession is not {} open){
            throw new NotSupportedException("This query does not provide a comparable published view.");
        }
        if(QueryProfiler.Current is not null){throw new InvalidOperationException("Join benchmarks require detailed profiling to be disabled.");}
        cancellation.ThrowIfCancellationRequested();
        if((calibrate||compareDedicated)&&(database.Options.GatewayProfile is not null||database.Options.TransactionHistory is not null
            ||database.Options.PreparedTransactionWal)){
            throw new NotSupportedException("Calibration requires a current-value read snapshot.");
        }
        ResidentJoinKernelProfile? residentKernel=null;
        if(includeResidentModel){residentKernel=residentBasis??ResidentJoinKernelBenchmark.MeasureAsync(cancellation).GetAwaiter().GetResult();}
        using var session=open(database,cancellation);
        var calibrationPosition=verifyPublished?database.ReadCalibrationPosition():null;
        ImportedJoinCalibrationInput? calibrationInput=null;
        TransactionScope? trainingScope=null;
        Assembly? trainingAssembly=null;
        var calibrationInputChanged=false;
        var trials=new List<DatabaseJoinBenchmarkTrial>(modes.Length*(SteadyTrials+1));
        (long Rows,byte[] Digest)? expected=null;
        ScopedImportedJoinCalibration? dedicated=null;
        DatabaseJoinBenchmarkCalibration? calibrationEvidence=null;
        List<DatabaseJoinStorageEvidence>? storageObservations=compareDedicated?[]:null;
        List<JoinLookupStageObservation>? lookupStageObservations=null;
        if(compareDedicated){
            var calibrationStarted=Stopwatch.GetTimestamp();
            for(var i=0;i<=SteadyTrials;i++){
                var first=i%2==0?ImportedJoinComparisonMode.Hash:ImportedJoinComparisonMode.PrimaryKey;
                var second=first==ImportedJoinComparisonMode.Hash?ImportedJoinComparisonMode.PrimaryKey:ImportedJoinComparisonMode.Hash;
                RunTrial(first,i,measureInput:true);
                RunTrial(second,i,measureInput:true);
            }
            string? unavailable=null;
            if(calibrationInputChanged||calibrationInput is not{} input||trainingScope is null||trainingAssembly is null){
                unavailable="SnapshotWorkloadUnavailable";
            }else{
                var hash=Median(trials.Where(trial=>trial.Iteration!=0&&trial.Mode==ImportedJoinComparisonMode.Hash).Select(trial=>trial.Milliseconds));
                var point=Median(trials.Where(trial=>trial.Iteration!=0&&trial.Mode==ImportedJoinComparisonMode.PrimaryKey).Select(trial=>trial.Milliseconds));
                if(!double.IsFinite(hash)||!double.IsFinite(point)||hash<=0||point<=0){
                    unavailable="NoPositiveSteadyTiming";
                }else{
                    dedicated=new(new(input,hash,point,trials[0].ExecutionId.ToString("D"),DateTimeOffset.UtcNow),trainingScope,trainingAssembly);
                }
            }
            calibrationEvidence=new(Stopwatch.GetElapsedTime(calibrationStarted).TotalMilliseconds,trials.ToArray(),dedicated?.Profile,unavailable);
            trials.Clear();
        }
        if(calibrate){
            var calibrationStarted=Stopwatch.GetTimestamp();
            for(var block=0;block<2;block++){
                for(var i=0;i<=8;i++){
                    var first=(block+i)%2==0?ImportedJoinComparisonMode.Hash:ImportedJoinComparisonMode.PrimaryKey;
                    var second=first==ImportedJoinComparisonMode.Hash?ImportedJoinComparisonMode.PrimaryKey:ImportedJoinComparisonMode.Hash;
                    var iteration=i==0?0:block*8+i;
                    var firstTrial=RunTrial(first,iteration,measureInput:true);
                    var secondTrial=RunTrial(second,iteration,measureInput:true);
                    if(block==0&&i==0&&(firstTrial.TypedCompositeProbeAvailable||secondTrial.TypedCompositeProbeAvailable)&&
                        !calibrationInputChanged&&calibrationInput is{OuterResidency:(ulong)QueryStorageResidency.Resident,InnerResidency:(ulong)QueryStorageResidency.Resident}){
                        return CalibrateTypedComposite(calibrationStarted);
                    }
                    if(verifyPublished){
                        var measured=trials.ToArray();
                        return new(expected!.Value.Rows,measured){
                            DedicatedCalibration=new(Stopwatch.GetElapsedTime(calibrationStarted).TotalMilliseconds,measured,null,"TypedCompositeWorkloadUnavailable"),
                            Position=calibrationPosition
                        };
                    }
                }
            }
            if(!calibrationInputChanged&&calibrationInput is{} input){
                var primaryWins=WinsInBothOrders(ImportedJoinComparisonMode.PrimaryKey);
                var hashWins=WinsInBothOrders(ImportedJoinComparisonMode.Hash);
                if(primaryWins||hashWins){
                    var hash=Median(trials.Where(t=>t.Iteration!=0&&t.Mode==ImportedJoinComparisonMode.Hash).Select(t=>t.Milliseconds));
                    var point=Median(trials.Where(t=>t.Iteration!=0&&t.Mode==ImportedJoinComparisonMode.PrimaryKey).Select(t=>t.Milliseconds));
                    if(double.IsFinite(hash)&&double.IsFinite(point)&&hash>0&&point>0&&(point<hash)==primaryWins){
                        database.ExecutionResources.Budget.PublishJoinCalibration(database.GetType().Assembly,site,
                            new(input,hash,point,trials[0].ExecutionId.ToString("D"),DateTimeOffset.UtcNow));
                    }
                }
            }
            return new(expected!.Value.Rows,trials.ToArray());
        }
        var comparedModes=dedicated is null?modes:[..modes,ImportedJoinComparisonMode.DedicatedCalibration];
        if(includeReservedHash){comparedModes=[..comparedModes,ImportedJoinComparisonMode.ReservedHash];}
        if(includeReservedHashInt32){comparedModes=[..comparedModes,ImportedJoinComparisonMode.ReservedHashInt32];}
        if(includeResidentModel){comparedModes=[..comparedModes,ImportedJoinComparisonMode.ResidentModel];}
        foreach(var mode in comparedModes){RunTrial(mode,0);}
        for(var i=0;i<comparedModes.Length*2;i++){
            // 存在判定の校正と同様に、全順列で各方式が各位置を2回通る。
            for(var j=0;j<comparedModes.Length;j++){
                var position=(i/2+(i%2==0?j:comparedModes.Length-j))%comparedModes.Length;
                RunTrial(comparedModes[position],i+1);
            }
        }
        if(storageObservations is not null){
            foreach(var mode in comparedModes){RunTrial(mode,0,captureStorage:true);}
        }
        if(includeReservedHash&&calibrationInput is{OuterResidency:(ulong)QueryStorageResidency.Resident,InnerResidency:(ulong)QueryStorageResidency.Resident}
            &&!calibrationInputChanged){
            lookupStageObservations=[];
            ImportedJoinComparisonMode[] stageModes=[ImportedJoinComparisonMode.Hash,ImportedJoinComparisonMode.ReservedHash,ImportedJoinComparisonMode.PrimaryKey];
            if(includeReservedHashInt32){stageModes=[..stageModes,ImportedJoinComparisonMode.ReservedHashInt32];}
            for(var iteration=0;iteration<=SteadyTrials;iteration++){
                var step=1;
                if(iteration%2!=0){step=stageModes.Length-1;}
                for(var position=0;position<stageModes.Length;position++){
                    var mode=stageModes[(iteration+position*step)%stageModes.Length];
                    RunTrial(mode,iteration,captureLookupBuild:true);
                }
            }
        }
        return new(expected!.Value.Rows,trials.ToArray()){
            DedicatedCalibration=calibrationEvidence,StorageObservations=storageObservations?.ToArray(),ResidentKernel=residentKernel,
            LookupStageObservations=lookupStageObservations?.ToArray()
        };

        DatabaseJoinBenchmarkResult CalibrateTypedComposite(long started){
            lookupStageObservations=[];
            // 配列保持量の診断を、速度の比較とは別の実行に分ける。
            var hashDiagnostic=RunTrial(ImportedJoinComparisonMode.Hash,0,measureInput:true,captureLookupBuild:true);
            var reserveWarm=RunTrial(ImportedJoinComparisonMode.ReservedHash,0,measureInput:true,typedComposite:true);
            var pointWarm=RunTrial(ImportedJoinComparisonMode.PrimaryKey,0,measureInput:true,typedComposite:true);
            ImportedJoinCostCalibration? profile=null;
            string? unavailable;
            var reusedSteadyTrials=0;
            if(reserveWarm.ActualRoute!=ImportedJoinLookupRoute.HashReserved||!reserveWarm.UsedTypedCompositeProbe||
                !pointWarm.UsedTypedCompositeProbe||reserveWarm.ReservedHashBytes is not>0||hashDiagnostic.LookupArrayPayloadBytes is not>0){
                unavailable="TypedCompositeWorkloadUnavailable";
            }else{
                const int modesPerIteration=3;
                var totalSteady=SteadyTrials*modesPerIteration;
                var steadyOffset=trials.Count;
                DatabaseJoinCalibrationCheckpoint? current=null;
                if(verifyPublished&&!calibrationInputChanged&&calibrationPosition is{} position&&calibrationInput is{} warmInput
                    &&trainingScope is not null){
                    var policy=trainingScope.ImportedJoinCalibrationPolicy;
                    current=new(position,warmInput,policy.Revision,policy.DelayPercent,database.ExecutionResources.Budget.AvailableMemoryBytes,
                        reserveWarm.ReservedHashBytes.Value,hashDiagnostic.LookupArrayPayloadBytes.Value,expected!.Value.Rows,expected.Value.Digest,[]);
                    if(resume is{} saved&&saved.Position==current.Position&&
                        (saved.Input with{StoreRevision=current.Input.StoreRevision})==current.Input&&
                        saved.PreferenceRevision==current.PreferenceRevision&&saved.DelayPercent==current.DelayPercent&&
                        saved.AvailableMemoryBytes==current.AvailableMemoryBytes&&saved.ReservedBytes==current.ReservedBytes&&
                        saved.HashLookupPayloadBytes==current.HashLookupPayloadBytes&&saved.Rows==current.Rows&&
                        saved.ResultDigest.AsSpan().SequenceEqual(current.ResultDigest)&&ValidPrefix(saved.Trials,reserveWarm.ActualOperatorId)){
                        reusedSteadyTrials=saved.Trials.Length;
                        trials.AddRange(saved.Trials);
                    }
                }
                var keptRoutes=true;
                for(var step=reusedSteadyTrials;step<totalSteady;step++){
                    var iteration=step/modesPerIteration+1;
                    var mode=TypedMode(iteration,step%modesPerIteration);
                    RunTrial(mode,iteration,measureInput:true,typedComposite:mode!=ImportedJoinComparisonMode.Hash);
                    if(!MatchesFixedRoute(trials[^1],reserveWarm.ReservedHashBytes.Value)||calibrationInputChanged||
                        current is not null&&database.ExecutionResources.Budget.AvailableMemoryBytes!=current.AvailableMemoryBytes){
                        keptRoutes=false;
                        reportCheckpoint?.Invoke(null);
                        break;
                    }
                    if(current is not null){reportCheckpoint?.Invoke(current with{Trials=trials.Skip(steadyOffset).ToArray()});}
                }
                unavailable="TypedCompositeWorkloadChanged";
                if(keptRoutes&&!calibrationInputChanged&&calibrationInput is{} input&&trainingAssembly is not null){
                    var hash=MeasuredMedian(ImportedJoinComparisonMode.Hash);
                    var point=MeasuredMedian(ImportedJoinComparisonMode.PrimaryKey);
                    var reserved=MeasuredMedian(ImportedJoinComparisonMode.ReservedHash);
                    unavailable="NoPositiveSteadyTiming";
                    if(double.IsFinite(hash)&&hash>0&&double.IsFinite(point)&&point>0&&double.IsFinite(reserved)&&reserved>0){
                        profile=new(input,hash,point,trials.First(trial=>trial.Iteration>0).ExecutionId.ToString("D"),DateTimeOffset.UtcNow){
                            TypedComposite=new(reserved,reserveWarm.ReservedHashBytes.Value,hashDiagnostic.LookupArrayPayloadBytes.Value)
                        };
                        if(!verifyPublished){database.ExecutionResources.Budget.PublishJoinCalibration(trainingAssembly,site,profile);}
                        unavailable=null;
                    }
                }
            }
            var measured=trials.ToArray();
            var rows=expected!.Value.Rows;
            var elapsed=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            DatabaseJoinCalibrationVerification? verification=null;
            if(verifyPublished&&profile is not null&&trainingScope is not null&&trainingAssembly is not null){
                dedicated=new(profile,trainingScope,trainingAssembly);
                expected=null;
                RunTrial(ImportedJoinComparisonMode.Hash,0);
                var selectedTrial=RunTrial(ImportedJoinComparisonMode.DedicatedCalibration,0);
                if(selectedTrial.ActualRoute is ImportedJoinLookupRoute.HashCalibrated or ImportedJoinLookupRoute.PrimaryKeyTypedCalibrated
                    or ImportedJoinLookupRoute.HashReservedTypedCalibrated){
                    verification=new(trials[^2].ExecutionId,trials[^1].ExecutionId,selectedTrial.ActualRoute.Value,expected!.Value.Rows,
                        Convert.ToHexString(expected.Value.Digest),trainingScope.ImportedJoinCalibrationPolicy.Revision);
                }else{unavailable=selectedTrial.ActualRoute.ToString();}
            }
            return new(rows,measured){
                DedicatedCalibration=new(elapsed,measured,profile,unavailable),LookupStageObservations=lookupStageObservations.ToArray(),
                Verification=verification,Position=calibrationPosition,ReusedSteadyTrials=reusedSteadyTrials
            };

            double MeasuredMedian(ImportedJoinComparisonMode mode)=>
                Median(trials.Where(trial=>trial.Iteration>0&&trial.Mode==mode).Select(trial=>trial.Milliseconds));

            bool ValidPrefix(DatabaseJoinBenchmarkTrial[] saved,int? operatorId){
                if(saved.Length==0||saved.Length>SteadyTrials*3||operatorId is null){return false;}
                var ids=new HashSet<Guid>();
                for(var i=0;i<saved.Length;i++){
                    var item=saved[i];
                    var iteration=i/3+1;
                    if(item.Iteration!=iteration||item.Mode!=TypedMode(iteration,i%3)||item.OperatorId!=operatorId||
                        item.ExecutionId==Guid.Empty||!ids.Add(item.ExecutionId)||!double.IsFinite(item.Milliseconds)||item.Milliseconds<0||
                        !MatchesFixedRoute(item,reserveWarm.ReservedHashBytes.Value)){return false;}
                }
                return true;
            }

            static ImportedJoinComparisonMode TypedMode(int iteration,int position){
                var rotation=(iteration-1)/2;
                var stride=1;
                if(iteration%2==0){stride=2;}
                return ((rotation+position*stride)%3) switch{
                    0=>ImportedJoinComparisonMode.Hash,
                    1=>ImportedJoinComparisonMode.PrimaryKey,
                    _=>ImportedJoinComparisonMode.ReservedHash
                };
            }

            static bool MatchesFixedRoute(DatabaseJoinBenchmarkTrial trial,long reservedBytes)=>trial.Mode switch{
                ImportedJoinComparisonMode.Hash=>trial.Route==ImportedJoinLookupRoute.HashComparison,
                ImportedJoinComparisonMode.PrimaryKey=>trial.Route==ImportedJoinLookupRoute.PrimaryKey&&trial.TypedCompositeProbe==true,
                ImportedJoinComparisonMode.ReservedHash=>trial.Route==ImportedJoinLookupRoute.HashReserved&&trial.TypedCompositeProbe==true&&
                    trial.ReservedMemoryBytes==reservedBytes,
                _=>false
            };
        }

        bool WinsInBothOrders(ImportedJoinComparisonMode winner){
            var steady=trials.Where(t=>t.Iteration!=0).GroupBy(t=>t.Iteration).ToArray();
            foreach(var block in steady.Chunk(8)){
                foreach(var order in block.GroupBy(pair=>pair.First().Mode)){
                    if(Median(order.Select(pair=>pair.Single(t=>t.Mode==winner).Milliseconds
                        -pair.Single(t=>t.Mode!=winner).Milliseconds))>=0){return false;}
                }
            }
            return true;
        }
        static double Median(IEnumerable<double> samples){
            var sorted=samples.Order().ToArray();
            return (sorted[(sorted.Length-1)/2]+sorted[sorted.Length/2])/2;
        }

        ImportedJoinComparison RunTrial(ImportedJoinComparisonMode mode,int iteration,bool measureInput=false,bool captureStorage=false,
            bool captureLookupBuild=false,bool typedComposite=false){
            cancellation.ThrowIfCancellationRequested();
            using var comparison=ImportedJoinComparison.Begin(site,mode,measureInput,mode==ImportedJoinComparisonMode.DedicatedCalibration?dedicated:null,
                mode==ImportedJoinComparisonMode.ResidentModel?residentKernel:null,captureLookupBuild,typedComposite);
            using var storage=captureStorage?QueryStorageReadProbe.Begin():null;
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> length=stackalloc byte[sizeof(int)];
            long rows=0,verificationTicks=0,verificationBytes=0;
            var executionId=Guid.NewGuid();
            var before=GC.GetAllocatedBytesForCurrentThread();
            var started=Stopwatch.GetTimestamp();
            long? firstRowTicks=null;
            if(session.ExecuteFinal([]) is not IEnumerable result){throw new InvalidOperationException("The view did not return a sequence.");}
            var enumerator=SqlServer.Functions.SqlProjection.ReadSqlRows(result).GetEnumerator();
            using(enumerator as IDisposable){
                if(enumerator.MoveNext()){
                    if(captureLookupBuild){firstRowTicks=Stopwatch.GetTimestamp()-started;}
                    do{
                        var row=enumerator.Current;
                        cancellation.ThrowIfCancellationRequested();
                        var verifyStarted=Stopwatch.GetTimestamp();
                        var verifyBefore=GC.GetAllocatedBytesForCurrentThread();
                        var encoded=encodeRow(row);
                        BinaryPrimitives.WriteInt32LittleEndian(length,encoded.Length);
                        hash.AppendData(length);
                        hash.AppendData(encoded.Span);
                        verificationBytes+=GC.GetAllocatedBytesForCurrentThread()-verifyBefore;
                        verificationTicks+=Stopwatch.GetTimestamp()-verifyStarted;
                        rows++;
                    }while(enumerator.MoveNext());
                }
            }
            var elapsedTicks=Stopwatch.GetTimestamp()-started-verificationTicks;
            var allocated=GC.GetAllocatedBytesForCurrentThread()-before-verificationBytes;
            cancellation.ThrowIfCancellationRequested();
            if(comparison.ActualRoute is not {} route){throw new InvalidOperationException("The selected join was not reached.");}
            if(mode==ImportedJoinComparisonMode.DedicatedCalibration&&!verifyPublished
                &&route is not(ImportedJoinLookupRoute.HashCalibrated or ImportedJoinLookupRoute.PrimaryKeyCalibrated or ImportedJoinLookupRoute.HashCalibrationMismatch)){
                throw new InvalidOperationException("The dedicated join calibration did not reach the selected read session.");
            }
            if(measureInput){
                if(comparison.CalibrationInput is not{} input||input is{OuterRows:0} or {InnerRows:0}){
                    calibrationInputChanged=true;
                }else if(calibrationInput is{} priorInput&&(priorInput!=input||(compareDedicated||calibrate)&&
                    (!ReferenceEquals(trainingScope,comparison.CalibrationScope)||!ReferenceEquals(trainingAssembly,comparison.CalibrationAssembly)))){
                    calibrationInputChanged=true;
                }else{
                    calibrationInput=input;
                    trainingScope=comparison.CalibrationScope;
                    trainingAssembly=comparison.CalibrationAssembly;
                }
            }
            var digest=hash.GetHashAndReset();
            if(expected is {} prior&&(prior.Rows!=rows||!prior.Digest.AsSpan().SequenceEqual(digest))){
                if(verifyPublished){throw new DatabaseJoinResultMismatchException();}
                throw new InvalidDataException("The view results differ in values, occurrences, or order.");
            }
            expected??=(rows,digest);
            if(storage is not null){
                storageObservations!.Add(new(executionId,mode,route,comparison.ActualOperatorId,storage.Snapshot()));
            }else if(captureLookupBuild){
                var (buildTicks,buildBytes,builds)=comparison.LookupBuild;
                double? buildMilliseconds=null;
                long? buildAllocatedBytes=null;
                var buildStatus="NotApplicable";
                if(route is ImportedJoinLookupRoute.HashComparison or ImportedJoinLookupRoute.HashReserved or ImportedJoinLookupRoute.HashReservedInt32){
                    buildStatus="NotObserved";
                    if(builds>0){
                        buildStatus="Measured";
                        buildMilliseconds=Milliseconds(buildTicks);
                        buildAllocatedBytes=buildBytes;
                    }
                }
                double? firstRowMilliseconds=null;
                if(firstRowTicks is{} ticks){firstRowMilliseconds=Milliseconds(ticks);}
                lookupStageObservations!.Add(new(executionId,comparison.ActualOperatorId,mode.ToString(),route.ToString(),iteration,rows,
                    Milliseconds(elapsedTicks),firstRowMilliseconds,allocated,comparison.ReservedHashBytes,buildStatus,builds,buildMilliseconds,buildAllocatedBytes){
                    LookupArrayPayloadBytes=comparison.LookupArrayPayloadBytes
                });
            }else{
                trials.Add(new(executionId,mode,route,iteration,Milliseconds(elapsedTicks),allocated){
                    OperatorId=comparison.ActualOperatorId,ReservedMemoryBytes=comparison.ReservedHashBytes,ResidentDecision=comparison.ResidentDecision,
                    TypedCompositeProbe=typedComposite?comparison.UsedTypedCompositeProbe:null
                });
            }
            return comparison;
            static double Milliseconds(long ticks)=>Stopwatch.GetElapsedTime(0,ticks).TotalMilliseconds;
        }
    }
}
