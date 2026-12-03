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
    private sealed record Condition(long StoreRevision,int LogicalProcessors,long MemoryLimitBytes);
    private sealed record Profile(Condition Input,string Id,DateTimeOffset MeasuredAt,double AfterViewMilliseconds,double BeforeJoinMilliseconds);
    private sealed class Profiles{
        internal ImmutableDictionary<string,Profile> Items=ImmutableDictionary<string,Profile>.Empty.WithComparers(StringComparer.Ordinal);
    }
    private sealed class Trial(DatabaseContainer database,string site,bool beforeJoin){
        internal readonly DatabaseContainer Database=database;
        internal readonly string Site=site;
        internal readonly bool BeforeJoin=beforeJoin;
        internal Condition? Input;
        internal bool? ActualBeforeJoin;
    }
    private static readonly ConditionalWeakTable<DatabaseContainer,Profiles> profiles=new();
    private static readonly AsyncLocal<Trial?> trial=new();

    private static Condition? GetCondition(DatabaseContainer database,TransactionScope scope)=>
        scope.IsReadOnly&&ReferenceEquals(scope.QueryMemoryBudget,database.ExecutionResources.Budget)
        &&scope.ImportedJoinStoreRevision!=long.MaxValue&&scope.ImportedJoinMemoryLimit>0
        ?new(scope.ImportedJoinStoreRevision,Environment.ProcessorCount,scope.ImportedJoinMemoryLimit):null;

    /// <summary>生成された読み取り入口で、校正と同じ条件にある場合にだけ結合前の評価を選ぶ。</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static bool Choose(DatabaseContainer database,TransactionScope scope,string site){
        var sample=trial.Value;
        Profile? profile=null;
        string reason;
        bool beforeJoin=false;
        if(sample is not null&&ReferenceEquals(sample.Database,database)&&sample.Site==site){
            var input=GetCondition(database,scope);
            beforeJoin=input is not null&&sample.BeforeJoin&&SqlServer.Functions.SqlTemporal.DefaultDateTimeValid;
            sample.Input=input;
            sample.ActualBeforeJoin=beforeJoin;
            reason=beforeJoin?"FixedEarlyPredicate":sample.BeforeJoin?"EarlyPredicateIneligible":"FixedLatePredicate";
        }else if(!profiles.TryGetValue(database,out var stored)||!Volatile.Read(ref stored.Items).TryGetValue(site,out profile)){
            reason="NoMatchingPredicateCalibration";
        }else if(GetCondition(database,scope)!=profile.Input){
            reason="PredicateCalibrationInputChanged";
        }else if(!SqlServer.Functions.SqlTemporal.DefaultDateTimeValid){
            reason="DefaultDateTimeNotValidated";
        }else{
            beforeJoin=true;
            reason="MeasuredEarlyPredicate";
        }
        if(QueryProfiler.Current is {} profiler){
            var actual=beforeJoin?"BeforeJoin":"AfterView";
            profiler.RecordDecision(new("ExpandedViewPredicate",site,actual,reason,[
                new("BeforeJoin",beforeJoin?"Selected":"Excluded",reason),
                new("AfterView",beforeJoin?"Available":"Selected",reason)
            ]){
                SelectedRoute=actual,CalibrationId=profile?.Id,CalibrationMeasuredAt=profile?.MeasuredAt,
                ComparedRoutes=profile is null?null:["AfterView","BeforeJoin"],
                Calibration=profile is null?null:[
                    new("AfterView",profile.AfterViewMilliseconds,"ms","FixedMeasuredMedian"),
                    new("BeforeJoin",profile.BeforeJoinMilliseconds,"ms","FixedMeasuredMedian"),
                    new("LogicalProcessors",profile.Input.LogicalProcessors,"workers","ExecutionEnvironment"),
                    new("MemoryLimit",profile.Input.MemoryLimitBytes,"bytes","ExecutionBudget")
                ]
            });
        }
        return beforeJoin;
    }

    /// <summary>同じ公開ビューとスナップショットで比較し、両順・両ブロックで短縮した場合に登録する。</summary>
    public static ExpandedViewPredicateCalibrationResult Calibrate(DatabaseQuery query,DatabaseContainer database,
        Func<object?,ReadOnlyMemory<byte>> encodeRow,CancellationToken cancellation=default){
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(encodeRow);
        if(query.Kind!=global::Seamless.Database.System.DatabaseObjectKind.View||query.OpenStageSession is not {} open){
            throw new NotSupportedException("This query does not provide a comparable published view.");
        }
        if(trial.Value is not null||QueryProfiler.Current is not null
            ||database.Options.GatewayProfile is not null||database.Options.TransactionHistory is not null||database.Options.PreparedTransactionWal){
            throw new NotSupportedException("Calibration requires an unprofiled current-value read snapshot.");
        }

        _=SqlServer.Functions.SqlSession.Default;
        using var session=open(database,cancellation);
        Condition? measured=null;
        (long Rows,byte[] Digest)? expected=null;
        List<ExpandedViewPredicateTrial> trials=[];
        for(var block=0;block<2;block++){
            for(var iteration=0;iteration<=8;iteration++){
                var first=(block+iteration)%2!=0;
                Run(first,block,iteration);
                Run(!first,block,iteration);
            }
        }

        var steady=trials.Where(item=>item.Iteration!=0).ToArray();
        var earlier=Median(steady.Where(item=>item.BeforeJoin).Select(item=>item.Milliseconds));
        var later=Median(steady.Where(item=>!item.BeforeJoin).Select(item=>item.Milliseconds));
        var wins=earlier<later&&steady.GroupBy(row=>row.Block).All(block=>
            block.GroupBy(row=>row.Iteration).GroupBy(pair=>pair.First().BeforeJoin).All(order=>
                Median(order.Select(pair=>pair.Single(row=>row.BeforeJoin).Milliseconds-pair.Single(row=>!row.BeforeJoin).Milliseconds))<0));
        if(wins&&measured is {} condition){
            var store=profiles.GetValue(database,static _=>new());
            var profile=new Profile(condition,trials[0].ExecutionId.ToString("D"),DateTimeOffset.UtcNow,later,earlier);
            ImmutableInterlocked.AddOrUpdate(ref store.Items,query.Name,profile,(_,_)=>profile);
        }
        else if(measured is {} tested&&profiles.TryGetValue(database,out var stored)){
            while(true){
                var prior=Volatile.Read(ref stored.Items);
                if(!prior.TryGetValue(query.Name,out var profile)||profile.Input!=tested){break;}
                if(ReferenceEquals(Interlocked.CompareExchange(ref stored.Items,prior.Remove(query.Name),prior),prior)){break;}
            }
        }
        return new(expected!.Value.Rows,wins,trials.ToArray());

        void Run(bool early,int block,int iteration){
            cancellation.ThrowIfCancellationRequested();
            var sample=new Trial(database,query.Name,early);
            trial.Value=sample;
            try{
                using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                Span<byte> length=stackalloc byte[sizeof(int)];
                long rows=0,verificationTicks=0;
                var started=Stopwatch.GetTimestamp();
                if(session.ExecuteFinal([]) is not IEnumerable result){throw new InvalidOperationException("The view did not return rows.");}
                foreach(var row in SqlServer.Functions.SqlProjection.ReadSqlRows(result)){
                    cancellation.ThrowIfCancellationRequested();
                    var verificationStarted=Stopwatch.GetTimestamp();
                    var bytes=encodeRow(row).Span;
                    BinaryPrimitives.WriteInt32LittleEndian(length,bytes.Length);
                    digest.AppendData(length);
                    digest.AppendData(bytes);
                    verificationTicks+=Stopwatch.GetTimestamp()-verificationStarted;
                    rows++;
                }
                var elapsed=Stopwatch.GetTimestamp()-started-verificationTicks;
                if(sample.Input is not {} input||sample.ActualBeforeJoin!=early){
                    throw new NotSupportedException("The requested expanded view predicate branch was not reached.");
                }
                if(measured is {} previous&&previous!=input){throw new InvalidOperationException("Predicate calibration input changed.");}
                measured=input;
                var hash=digest.GetHashAndReset();
                if(expected is {} prior&&(prior.Rows!=rows||!prior.Digest.AsSpan().SequenceEqual(hash))){
                    throw new InvalidDataException("The expanded view predicate changed the values, occurrences or order.");
                }
                expected??=(rows,hash);
                trials.Add(new(Guid.NewGuid(),early,block,iteration,Stopwatch.GetElapsedTime(0,elapsed).TotalMilliseconds));
            }finally{trial.Value=null;}
        }
    }

    private static double Median(IEnumerable<double> samples){
        var sorted=samples.Order().ToArray();
        return (sorted[(sorted.Length-1)/2]+sorted[sorted.Length/2])/2;
    }
}
