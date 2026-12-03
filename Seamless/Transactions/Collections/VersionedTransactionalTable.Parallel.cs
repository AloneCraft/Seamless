using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Seamless.Collections.Iteration;
using Seamless.Collections.Tsavorite;
using Seamless.Collections.Tsavorite.Scans;
using Seamless.Execution;
using Tsavorite.core;
namespace Seamless.Transactions.Collections;

public sealed partial class VersionedTransactionalTable<TKey,TRecord> where TKey:notnull{
    private readonly NumaCountPolicy? numaCountPolicy;

    internal long GetLongCount(TransactionScope scope,QueryScanInput? input=null)=>
        scope.Use<long,Changes,(bool ReadOnly,QueryScanInput? Input)>(this,(scope.IsReadOnly,input),static(changes,request)=>{
            var strategy=new TableCountStrategy<TRecord>();
            changes.RunParallel(ref strategy,compare:false,candidateFirst:false,adaptiveCount:request.ReadOnly,input:request.Input);
            return strategy.Value;
        });

    internal NumaScanComparison<TStrategy>? CompareNumaScans<TStrategy>(TransactionScope scope,TStrategy seed,bool candidateFirst,int? candidateWorkers=null)
        where TStrategy:struct,IParallelStrategy<TStrategy,TRecord>{
        if(!scope.IsReadOnly){throw new InvalidOperationException("NUMA scan comparison requires a read-only transaction.");}
        if(candidateWorkers is{} workers){ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workers);}
        return scope.Use<NumaScanComparison<TStrategy>?,Changes,(TStrategy Seed,bool CandidateFirst,int? CandidateWorkers)>(this,(seed,candidateFirst,candidateWorkers),
            static(changes,input)=>changes.RunParallel(ref input.Seed,compare:true,candidateFirst:input.CandidateFirst,candidateWorkers:input.CandidateWorkers));
    }

    private sealed partial class Changes{
        public void IterateParallel<TStrategy>(ref TStrategy strategy,QueryScanInput? input=null) where TStrategy:struct,IParallelStrategy<TStrategy,TRecord>{
            this.RunParallel(ref strategy,compare:false,candidateFirst:false,input:input);
        }

        internal NumaScanComparison<TStrategy>? RunParallel<TStrategy>(ref TStrategy strategy,bool compare,bool candidateFirst,bool adaptiveCount=false,
            int? candidateWorkers=null,QueryScanInput? input=null)
            where TStrategy:struct,IParallelStrategy<TStrategy,TRecord>{
            this.context.ThrowIfUnavailable();
            var scheduler=CpuScheduler.Shared;
            var numa=this.table.resources.NumaScanPlacement;
            if(compare&&numa is null){return null;}
            // 私有変更の退避索引はworker間で共有しない。通常のscope操作もworkerから呼ばない。
            if(!this.changes.IsEmpty||scheduler.IsExecuting||this.table.resources.MaximumQueryWorkers==1){
                if(!compare){this.Iterate(ref strategy,input);}
                return null;
            }
            this.context.ObserveTableRead(this.table);
            using var working=this.table.resources.Budget.ReserveMemory(checked(this.table.data.PageBytes*4));
            using var access=this.table.Access();using var scan=access.OpenSnapshot(this.context.ReadVersion);
            var count=Math.Min(this.table.resources.MaximumQueryWorkers,Math.Min(scheduler.Usage.Capacity,scan.AvailablePartitions));
            if(numa is not null){count=Math.Min(count,numa.Capacity);}
            // worker数に比例した予約だけを取り、全行の配列や全rangeのqueueは作らない。
            ResourceReservation? reservation=null;
            while(count>1){
                try{reservation=this.table.resources.Budget.ReserveMemory(checked(count*(this.table.data.PageBytes*4+Unsafe.SizeOf<TStrategy>()+1024L)));break;}
                catch(ResourceLimitException error)when(error.Kind==ResourceLimitKind.Memory){count/=2;}
            }
            if(count<=1){
                if(!compare){scan.Dispose();access.Dispose();working.Dispose();this.Iterate(ref strategy,input);}
                return null;
            }
            using var workerMemory=reservation!;
            using var replay=input is {} target?new WorkerScanReplay(target):null;
            if(compare){
                if(candidateWorkers>count){return null;}
                return Compare(ref strategy,numa!.Assign(candidateWorkers??count),candidateFirst);
            }
            if(adaptiveCount&&this.table.numaCountPolicy is{} policy&&this.table.resources.AdaptiveNumaCountPlacement is{} adaptive&&
                adaptive.Capacity>=count&&!this.table.resources.Codecs.HasCustomCodecs&&
                this.table.data.MaximumCommittedVersion is var tableVersion&&this.context.ReadVersion>=tableVersion){
                var shape=new NumaCountPolicy.Shape(tableVersion,scan.LogHeadAddress,scan.AvailablePartitions,count);
                var choice=policy.Select(shape,scheduler.Usage.Outstanding==0);
                if(choice.ShapeReverted){RecordDecision(new(NumaCountPolicy.Outcome.ShapeChanged,true));}
                try{
                    if(choice.Plan==NumaCountPolicy.Plan.Candidate){
                        var masks=choice.Masks!;
                        this.RunParallelWorkers(ref strategy,scan,masks.Length,masks,replay:replay);
                        RecordPlacement("NumaPinned","PreviouslyAdopted",masks.Length,choice.Calibration,compared:false);
                        return null;
                    }
                    if(choice.Plan==NumaCountPolicy.Plan.ObserveSource){
                        if(HasObservedIndexLocation()){
                            var samples=new IndexedScanNumaSamples(trackReadSource:true);
                            this.RunParallelWorkers(ref strategy,scan,count,null,sourceSamples:samples,replay:replay);
                            if(scan.LogHeadAddress!=shape.LogHead){RecordDecision(policy.Reject(choice,NumaCountPolicy.Outcome.LogHeadChanged));}
                            else if(samples.MayHaveReadFromDisk){RecordDecision(policy.Reject(choice,NumaCountPolicy.Outcome.DiskReadPossible));}
                            else{
                                var masks=samples.HasObservedMemoryOnly?
                                    adaptive.Assign(count,samples.MemoryNodeSamples,samples.SampledReads,choice.PreferReduced):null;
                                RecordDecision(policy.ObserveSource(choice,masks),candidateWorkers:masks?.Length);
                            }
                            return null;
                        }
                        RecordDecision(policy.Reject(choice,NumaCountPolicy.Outcome.IndexLocationUnavailable));
                    }
                    if(choice.Plan==NumaCountPolicy.Plan.Compare){
                        var observation=Compare(ref strategy,choice.Masks!,choice.CandidateFirst,measureOnly:true);
                        var decision=policy.Observe(choice,EqualityComparer<TStrategy>.Default.Equals(observation.Baseline,observation.Candidate),
                            observation.BaselineElapsed,observation.CandidateElapsed,scan.LogHeadAddress==shape.LogHead);
                        RecordDecision(decision,observation.CandidateWorkers,observation);
                        RecordPlacement("Unpinned",decision.Outcome.ToString(),observation.CandidateWorkers,
                            new(observation.BaselineElapsed,observation.CandidateElapsed),compared:true);
                        strategy=observation.Baseline;
                        return null;
                    }
                }catch(NumaPlacementUnavailableException){
                    replay?.Discard();
                    RecordDecision(policy.Reject(choice,NumaCountPolicy.Outcome.PlacementUnavailable),choice.Masks?.Length);
                    scan.RewindParallelRanges();
                }catch{
                    if(choice.Plan is NumaCountPolicy.Plan.ObserveSource or NumaCountPolicy.Plan.Compare){policy.Reject(choice);}
                    throw;
                }

                void RecordPlacement(string actual,string reason,int workers,NumaCountPolicy.Calibration? calibration,bool compared){
                    if(QueryProfiler.Current is not{} profiler){return;}
                    var evidence=compared?"DirectMeasurement":"PriorMeasurement";
                    profiler.RecordDecision(new("NumaCountPlacement",null,actual,reason,[
                        new("Unpinned",compared?"Selected":"Available",compared?"ReturnBaselineDuringComparison":"EligibleBaseline"),
                        new("NumaPinned",compared?"Compared":"Selected",reason)
                    ]){
                        Partition=this.table.Partition,TableId=this.table.TableId,ReadVersion=this.context.ReadVersion,
                        ComparedRoutes=compared?["Unpinned","NumaPinned"]:null,
                        Calibration=calibration is{} measured?[
                            new("BaselineElapsed",measured.Baseline.TotalMilliseconds,"ms",evidence),
                            new("CandidateElapsed",measured.Candidate.TotalMilliseconds,"ms",evidence),
                            new("BaselineWorkers",count,"workers","ExecutionShape"),
                            new("CandidateWorkers",workers,"workers","ExecutionShape")
                        ]:null
                    });
                }

                void RecordDecision(NumaCountPolicy.Decision decision,int? candidateWorkers=null,NumaScanComparison<TStrategy>? comparison=null){
                    using var activity=ParallelScanActivities.NumaCount.StartActivity("NUMA count decision");
                    if(activity is not{IsAllDataRequested:true}){return;}
                    activity.SetTag("numa.count.outcome",decision.Outcome.ToString());
                    activity.SetTag("numa.count.reverted",decision.Reverted);
                    activity.SetTag("numa.count.wins",decision.Wins);
                    activity.SetTag("numa.count.partition",this.table.Partition);
                    activity.SetTag("numa.count.table_id",this.table.TableId);
                    activity.SetTag("numa.count.baseline_workers",count);
                    if(candidateWorkers is{} workers){activity.SetTag("numa.count.candidate_workers",workers);}
                    if(comparison is{} measured){
                        activity.SetTag("numa.count.candidate_first",choice.CandidateFirst);
                        activity.SetTag("numa.count.baseline_ms",measured.BaselineElapsed.TotalMilliseconds);
                        activity.SetTag("numa.count.candidate_ms",measured.CandidateElapsed.TotalMilliseconds);
                    }
                }
            }
            this.RunParallelWorkers(ref strategy,scan,count,numa?.Assign(count),replay:replay);
            return null;

            bool HasObservedIndexLocation(){
                Span<int> nodes=stackalloc int[8];
                if(!scan.TrySamplePrimaryNuma(nodes,out var sampled,out _)){return false;}
                foreach(var node in nodes[..sampled]){if(node>=0){return true;}}
                return false;
            }

            NumaScanComparison<TStrategy> Compare(ref TStrategy seed,nuint[] masks,bool first,bool measureOnly=false){
                var baseline=seed;
                var candidate=seed;
                TimeSpan baselineTime,candidateTime;
                if(first){
                    candidateTime=Measure(ref candidate,masks);
                    scan.RewindParallelRanges();
                    baselineTime=Measure(ref baseline,null);
                }else{
                    baselineTime=Measure(ref baseline,null);
                    scan.RewindParallelRanges();
                    candidateTime=Measure(ref candidate,masks);
                }
                return new(this.context.ReadVersion,count,masks.Length,baseline,candidate,baselineTime,candidateTime);

                TimeSpan Measure(ref TStrategy value,nuint[]? placement){
                    var start=Stopwatch.GetTimestamp();
                    // 比較で比較元を返す間は、その走査の記録を結果と対応させる。
                    this.RunParallelWorkers(ref value,scan,placement?.Length??count,placement,measureOnly,
                        replay:placement is null?replay:null);
                    return Stopwatch.GetElapsedTime(start);
                }
            }
        }

        private void RunParallelWorkers<TStrategy>(ref TStrategy strategy,HistorySnapshotCursor scan,int count,nuint[]? masks,
            bool measureOnly=false,IndexedScanNumaSamples? sourceSamples=null,WorkerScanReplay? replay=null)
            where TStrategy:struct,IParallelStrategy<TStrategy,TRecord>{
            var scheduler=CpuScheduler.Shared;
            using var observation=ParallelScanActivities.Source.StartActivity("Parallel snapshot scan");
            var numaSamples=sourceSamples;
            if(observation is{IsAllDataRequested:true}){
                observation.SetTag("scan.workers",count);
                observation.SetTag("scan.numa_candidate",masks is not null);
                if(!measureOnly){
                    SamplePrimaryIndex(scan,observation);
                    numaSamples??=new();
                }
            }
            using var stop=CancellationTokenSource.CreateLinkedTokenSource(this.table.resources.CancellationToken);
            var timelines=replay?.Open(count);
            var tasks=new Task<TStrategy>[count];var seed=strategy;
            ExceptionDispatchInfo? failure=null,placementFailure=null;
            var started=0;
            try{
                for(;started<count;started++){
                    var worker=started;
                    tasks[started]=Task.Run(async()=>{
                        try{
                            var partial=TStrategy.CreatePartial(in seed);var overlay=new ParallelOverlay<TStrategy>(this,partial,stop.Token);
                            bool IterateRange(){
                                this.context.ThrowIfUnavailable();stop.Token.ThrowIfCancellationRequested();
                                return scan.IterateNextRange(ref overlay,numaSamples,workerTimeline:timelines?[worker]);
                            }
                            Func<bool> iterate=IterateRange;
                            bool RunRange(){
                                if(masks is null){return iterate();}
                                return NumaScanPlacement.RunOnNode(masks[worker],iterate);
                            }
                            Func<bool> run=RunRange;
                            while(await scheduler.RunAsync(run,stop.Token).ConfigureAwait(false)){
                                await Task.Yield();
                            }
                            return overlay.Strategy;
                        }catch(NumaPlacementUnavailableException error){
                            Interlocked.CompareExchange(ref placementFailure,ExceptionDispatchInfo.Capture(error),null);
                            stop.Cancel();
                            throw;
                        }catch(Exception error){
                            if(error is not OperationCanceledException||!stop.IsCancellationRequested){
                                Interlocked.CompareExchange(ref failure,ExceptionDispatchInfo.Capture(error),null);
                            }
                            stop.Cancel();
                            throw;
                        }
                    });
                }
            }catch{
                stop.Cancel();
                try{Task.WhenAll(tasks.Take(started)).GetAwaiter().GetResult();}catch{}
                throw;
            }
            TStrategy[] parts;
            try{parts=Task.WhenAll(tasks).GetAwaiter().GetResult();}
            catch{failure?.Throw();placementFailure?.Throw();throw;}
            this.context.ThrowIfUnavailable();
            foreach(var part in parts){TStrategy.Merge(ref strategy,in part);}
            if(observation is{IsAllDataRequested:true}&&!measureOnly){numaSamples?.SetTags(observation);}
            // usingの走査保護・native参照・予約は全workerが停止した後に返す。
        }

        private sealed class WorkerScanReplay(QueryScanInput input):IDisposable{
            private IndexedScanPageTimeline?[]? timelines;

            internal IndexedScanPageTimeline?[] Open(int count){
                Debug.Assert(this.timelines is null);
                using var binding=input.Open();
                var opened=new IndexedScanPageTimeline?[count];
                this.timelines=opened;
                for(var worker=0;worker<count;worker++){opened[worker]=IndexedScanPageTimeline.Create(worker+1);}
                return opened;
            }

            internal void Discard(){
                if(this.timelines is {} opened){
                    this.timelines=null;
                    foreach(var timeline in opened){timeline?.Discard();}
                }
            }

            public void Dispose(){
                if(this.timelines is {} opened){
                    this.timelines=null;
                    foreach(var timeline in opened){timeline?.Dispose();}
                }
            }
        }
        private static void SamplePrimaryIndex(HistorySnapshotCursor scan,Activity observation){
            Span<int> nodes=stackalloc int[64];
            var started=Stopwatch.GetTimestamp();
            var available=scan.TrySamplePrimaryNuma(nodes,out var sampled,out var total);
            observation.SetTag("scan.index_numa.probe_ms",Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if(!available){
                observation.SetTag("scan.index_numa.available",false);
                return;
            }
            var histogram=new int[64];
            var resident=0;
            foreach(var node in nodes[..sampled]){
                if(node>=0){histogram[node]++;resident++;}
            }
            observation.SetTag("scan.index_numa.available",true);
            observation.SetTag("scan.index_numa.total_pages",total);
            observation.SetTag("scan.index_numa.sampled_pages",sampled);
            observation.SetTag("scan.index_numa.observed_pages",resident);
            observation.SetTag("scan.index_numa.node_samples",string.Join(',',Enumerable.Range(0,histogram.Length).Where(node=>histogram[node]>0)
                .Select(node=>FormattableString.Invariant($"{node}={histogram[node]}"))));
        }
        private struct ParallelOverlay<TStrategy>(Changes owner,TStrategy strategy,CancellationToken cancellation):IHistoryStrategy<ParallelOverlay<TStrategy>> where TStrategy:struct,IParallelStrategy<TStrategy,TRecord>{
            private readonly Changes owner=owner;
            private readonly CancellationToken cancellation=cancellation;
            internal TStrategy Strategy=strategy;
            public static bool Invoke(ref ParallelOverlay<TStrategy> self,ReadOnlySpan<byte> key,ReadOnlySpan<byte> row,long version,bool deleted){
                self.owner.context.ThrowIfUnavailable();self.cancellation.ThrowIfCancellationRequested();if(deleted){return true;}
                var value=self.owner.table.DecodeStoreRow(row);
                if(!TStrategy.Invoke(ref self.Strategy,value)){throw new InvalidOperationException("A parallel full-scan strategy must not request early termination.");}
                self.owner.context.ThrowIfUnavailable();self.cancellation.ThrowIfCancellationRequested();return true;
            }
        }
    }
}

internal readonly record struct NumaScanComparison<TStrategy>(long ReadVersion,int Workers,int CandidateWorkers,TStrategy Baseline,TStrategy Candidate,
    TimeSpan BaselineElapsed,TimeSpan CandidateElapsed);

internal record struct TableCountStrategy<TRecord>:IParallelStrategy<TableCountStrategy<TRecord>,TRecord>{
    internal long Value;
    public static bool Invoke(ref TableCountStrategy<TRecord> self,TRecord row){self.Value=checked(self.Value+1);return true;}
    public static TableCountStrategy<TRecord> CreatePartial(in TableCountStrategy<TRecord> seed)=>new();
    public static void Merge(ref TableCountStrategy<TRecord> result,in TableCountStrategy<TRecord> partial)=>result.Value=checked(result.Value+partial.Value);
}

internal static class ParallelScanActivities{
    internal static readonly ActivitySource Source=new("Seamless.ParallelScan");
    internal static readonly ActivitySource NumaCount=new("Seamless.NumaCount");
}
