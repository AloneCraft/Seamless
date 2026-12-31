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
using Seamless.Collections.Partitioned;
using Seamless.Execution;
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
            var data=this.table.Access();
            var available=(int)Math.Clamp(data.LatestCount,1,256);
            var count=Math.Min(this.table.resources.MaximumQueryWorkers,Math.Min(scheduler.Usage.Capacity,available));
            if(numa is not null){count=Math.Min(count,numa.Capacity);}
            // worker数に比例した予約だけを取り、全行の配列や全rangeのqueueは作らない。
            ResourceReservation? reservation=null;
            while(count>1){
                try{reservation=this.table.resources.Budget.ReserveMemory(checked(count*(this.table.data.PageBytes*4+Unsafe.SizeOf<TStrategy>()+1024L)));break;}
                catch(ResourceLimitException error)when(error.Kind==ResourceLimitKind.Memory){count/=2;}
            }
            if(count<=1){
                if(!compare){working.Dispose();this.Iterate(ref strategy,input);}
                return null;
            }
            using var workerMemory=reservation!;
            if(compare){
                if(candidateWorkers>count){return null;}
                return Compare(ref strategy,numa!.Assign(candidateWorkers??count),candidateFirst);
            }
            if(adaptiveCount&&this.table.numaCountPolicy is{} policy&&this.table.resources.AdaptiveNumaCountPlacement is{} adaptive&&
                adaptive.Capacity>=count&&!this.table.resources.Codecs.HasCustomCodecs&&
                this.table.data.MaximumCommittedVersion is var tableVersion&&this.context.ReadVersion>=tableVersion){
                var shape=new NumaCountPolicy.Shape(tableVersion,0,available,count);
                var choice=policy.Select(shape,scheduler.Usage.Outstanding==0);
                if(choice.ShapeReverted){RecordDecision(new(NumaCountPolicy.Outcome.ShapeChanged,true));}
                try{
                    if(choice.Plan==NumaCountPolicy.Plan.Candidate){
                        var masks=choice.Masks!;
                        this.RunParallelWorkers(ref strategy,masks.Length,masks,input:input);
                        RecordPlacement("NumaPinned","PreviouslyAdopted",masks.Length,choice.Calibration,compared:false);
                        return null;
                    }
                    if(choice.Plan==NumaCountPolicy.Plan.ObserveSource){
                        // 索引の置き場所は調べないので、固定する配置は選ばない
                        RecordDecision(policy.Reject(choice,NumaCountPolicy.Outcome.IndexLocationUnavailable));
                    }
                    if(choice.Plan==NumaCountPolicy.Plan.Compare){
                        var observation=Compare(ref strategy,choice.Masks!,choice.CandidateFirst,measureOnly:true);
                        var decision=policy.Observe(choice,EqualityComparer<TStrategy>.Default.Equals(observation.Baseline,observation.Candidate),
                            observation.BaselineElapsed,observation.CandidateElapsed,true);
                        RecordDecision(decision,observation.CandidateWorkers,observation);
                        RecordPlacement("Unpinned",decision.Outcome.ToString(),observation.CandidateWorkers,
                            new(observation.BaselineElapsed,observation.CandidateElapsed),compared:true);
                        strategy=observation.Baseline;
                        return null;
                    }
                }catch(NumaPlacementUnavailableException){
                    RecordDecision(policy.Reject(choice,NumaCountPolicy.Outcome.PlacementUnavailable),choice.Masks?.Length);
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
            this.RunParallelWorkers(ref strategy,count,numa?.Assign(count),input:input);
            return null;

            NumaScanComparison<TStrategy> Compare(ref TStrategy seed,nuint[] masks,bool first,bool measureOnly=false){
                var baseline=seed;
                var candidate=seed;
                TimeSpan baselineTime,candidateTime;
                if(first){
                    candidateTime=Measure(ref candidate,masks);
                    baselineTime=Measure(ref baseline,null);
                }else{
                    baselineTime=Measure(ref baseline,null);
                    candidateTime=Measure(ref candidate,masks);
                }
                return new(this.context.ReadVersion,count,masks.Length,baseline,candidate,baselineTime,candidateTime);

                TimeSpan Measure(ref TStrategy value,nuint[]? placement){
                    var start=Stopwatch.GetTimestamp();
                    // 比較で比較元を返す間は、その読み取りの記録を結果と対応させる
                    this.RunParallelWorkers(ref value,placement?.Length??count,placement,measureOnly,placement is null?input:null);
                    return Stopwatch.GetElapsedTime(start);
                }
            }
        }

        private void RunParallelWorkers<TStrategy>(ref TStrategy strategy,int count,nuint[]? masks,bool measureOnly=false,QueryScanInput? input=null)
            where TStrategy:struct,IParallelStrategy<TStrategy,TRecord>{
            var scheduler=CpuScheduler.Shared;
            using var observation=ParallelScanActivities.Source.StartActivity("Parallel snapshot scan");
            if(observation is{IsAllDataRequested:true}&&!measureOnly){
                observation.SetTag("scan.workers",count);
                observation.SetTag("scan.numa_candidate",masks is not null);
            }
            using var stop=CancellationTokenSource.CreateLinkedTokenSource(this.table.resources.CancellationToken);
            // 同じ時点から、区画を分けて読む
            IEnumerator<KeyValuePair<byte[],byte[]>>[]? items=null;
            IEnumerator<global::Seamless.Collections.Partitioned.BorrowedRow>[]? borrowed=null;
            if(Trial.Borrow){borrowed=this.table.Access().OpenBorrowedParts(count);}else{items=this.table.Access().OpenParts(count);}
            IDisposable[] parts=borrowed is null?items!:borrowed;
            var tasks=new Task<TStrategy>[parts.Length];var seed=strategy;
            var timelines=new ScanTimeline?[parts.Length];
            if(input is not null){
                for(var worker=0;worker<timelines.Length;worker++){timelines[worker]=ScanTimeline.Create(input,worker+1);}
            }
            ExceptionDispatchInfo? failure=null,placementFailure=null;
            var started=0;
            try{
                try{
                    for(;started<parts.Length;started++){
                        var worker=started;
                        tasks[started]=Task.Run(async()=>{
                            try{
                                var partial=TStrategy.CreatePartial(in seed);var overlay=new ParallelOverlay<TStrategy>(this,partial,stop.Token,timelines[worker]);
                                var part=items?[worker];var direct=borrowed?[worker];
                                bool IterateRange(){
                                    this.context.ThrowIfUnavailable();stop.Token.ThrowIfCancellationRequested();
                                    for(var row=0;row<RowsPerTurn;row++){
                                        if(direct is not null){
                                            if(!direct.MoveNext()){return false;}
                                            overlay.Visit(direct.Current);continue;
                                        }
                                        if(!part!.MoveNext()){return false;}
                                        overlay.Visit(part.Current);
                                    }
                                    return true;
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
                TStrategy[] results;
                try{results=Task.WhenAll(tasks).GetAwaiter().GetResult();}
                catch{failure?.Throw();placementFailure?.Throw();throw;}
                this.context.ThrowIfUnavailable();
                foreach(var result in results){TStrategy.Merge(ref strategy,in result);}
                foreach(var timeline in timelines){timeline?.Dispose();}
            }finally{
                // 全workerが止まった後に返す
                foreach(var part in parts){part.Dispose();}
                // 失敗してやり直す読み取りの記録は出さない
                foreach(var timeline in timelines){timeline?.Discard();}
            }
        }
        private const int RowsPerTurn=1024;

        private struct ParallelOverlay<TStrategy>(Changes owner,TStrategy strategy,CancellationToken cancellation,ScanTimeline? timeline):IHistoryStrategy<ParallelOverlay<TStrategy>> where TStrategy:struct,IParallelStrategy<TStrategy,TRecord>{
            private readonly Changes owner=owner;
            private readonly CancellationToken cancellation=cancellation;
            private readonly ScanTimeline? timeline=timeline;
            internal TStrategy Strategy=strategy;
            internal void Visit(global::Seamless.Collections.Partitioned.BorrowedRow item){
                this.owner.context.ThrowIfUnavailable();this.cancellation.ThrowIfCancellationRequested();
                this.owner.table.data.InvokeBorrowed(ref this,this.owner.context.ReadVersion,item);
                this.owner.context.ThrowIfUnavailable();this.cancellation.ThrowIfCancellationRequested();
            }
            public static bool Invoke(ref ParallelOverlay<TStrategy> self,ReadOnlySpan<byte> key,ReadOnlySpan<byte> row,long version,bool deleted){
                if(deleted){return true;}
                self.timeline?.Emit();
                if(!TStrategy.Invoke(ref self.Strategy,self.owner.table.DecodeStoreRow(row))){throw new InvalidOperationException("A parallel full-scan strategy must not request early termination.");}
                return true;
            }
            internal void Visit(KeyValuePair<byte[],byte[]> item){
                this.owner.context.ThrowIfUnavailable();this.cancellation.ThrowIfCancellationRequested();
                if(this.owner.table.data.VisibleRecord(item,this.owner.context.ReadVersion) is not{Deleted:false} record){return;}
                this.timeline?.Emit();
                var value=this.owner.table.DecodeStoreRow(record.Row);
                if(!TStrategy.Invoke(ref this.Strategy,value)){throw new InvalidOperationException("A parallel full-scan strategy must not request early termination.");}
                this.owner.context.ThrowIfUnavailable();this.cancellation.ThrowIfCancellationRequested();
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
