using Seamless.Collections.Partitioned;
using Seamless.Execution;
using Seamless.Linq;
using Enumerable=System.Linq.Enumerable;
using ExecutionStore=Seamless.Execution.Store;
using IntSet=Seamless.Collections.Partitioned.HashSet<int>;

namespace Seamless.Core.Tests;

public sealed class QueryIntermediateTests(Xunit.Abstractions.ITestOutputHelper output){
    [Fact]
    public void OrderByUsesMatchingSortMeasurementOnlyWhenRunsAreWritten(){
        const int count=1024;
        const long memory=32768,storage=16<<20;
        var root=Path.Combine(Path.GetTempPath(),"order-placement-"+Guid.NewGuid().ToString("N"));
        var normal=Path.Combine(root,"normal");
        var alternate=Path.Combine(root,"alternate");
        var inputPath=Path.Combine(root,"input");
        var budget=new ResourceBudget(128L<<10,storage);
        var placement=new QueryPlacementState();
        budget.AttachQueryPlacement(placement);
        var input=new ObservedInput(inputPath,budget,count);
        var paths=new QueryPlacementPath[]{
            new(inputPath,"local",["disk-a"],null,0),
            new(normal,"local",["disk-a"],null,0),
            new(alternate,"remote",["disk-b"],alternate,long.MaxValue)
        };
        var measurement=new QueryPlacementCalibration(new(2026,12,1,0,0,0,TimeSpan.Zero),6,200,150);
        var sortRule=new QueryPlacementRule(QuerySpillPlacement.OrderBy,QuerySpillPlacement.MergeRuns,"local","remote",count,true,memory){
            Calibration=measurement
        };
        try{
            placement.Publish(new(paths,[new(QuerySpillPlacement.SharedWhere,"probe","local","remote",count,true,memory)]));
            Compare(normal,"DefaultWorkDirectory","NoMatchingPlacementCalibration",null);
            placement.Publish(new(paths,[sortRule]));
            using(var profiler=QueryProfiler.Begin())
            using(var scope=new ExecutionScope(new(){ParentBudget=budget,MemoryLimitBytes=memory,
                TemporaryStorageLimitBytes=storage,TemporaryDirectory=normal})){
                Assert.Equal(new[]{1,2},Enumerable.ToArray(Sort(scope,Enumerable.Where(input,x=>x<3))));
                Assert.Equal(0,scope.Budget.TemporaryWrittenBytes);
                Assert.False(Directory.Exists(alternate));
                Assert.Null(profiler.Complete().OptimizationDecisions);
            }
            Compare(alternate,"SeparateVolume","MatchedPlacementCalibration",measurement);
            paths[2]=paths[2] with{AvailableBytes=storage-1};
            placement.Publish(new(paths,[sortRule]));
            Compare(normal,"DefaultWorkDirectory","CalibratedVolumeUnavailable",measurement);
            Assert.Equal(4,input.Enumerations);
        }finally{
            if(Directory.Exists(alternate)){Directory.Delete(alternate);}
            if(Directory.Exists(normal)){Directory.Delete(normal);}
            if(Directory.Exists(root)){Directory.Delete(root);}
        }

        IEnumerable<int> Sort(ExecutionScope scope,IEnumerable<int> rows)=>ExternalSort<int,int>.Sort(scope,rows,x=>x,Comparer<int>.Default,input);
        void Compare(string directory,string route,string reason,QueryPlacementCalibration? usedCalibration){
            using var profiler=QueryProfiler.Begin();
            using var scope=new ExecutionScope(new(){ParentBudget=budget,MemoryLimitBytes=memory,
                TemporaryStorageLimitBytes=storage,TemporaryDirectory=normal});
            using(var rows=Sort(scope,input).GetEnumerator()){
                Assert.True(rows.MoveNext());
                Assert.Equal(1,rows.Current);
                Assert.Single(Directory.GetFiles(directory,"*.tmp",SearchOption.AllDirectories));
                Assert.True(scope.Budget.TemporaryReadBytes>0);
                Assert.True(scope.Budget.TemporaryWrittenBytes>0);
                for(var expected=2;expected<=count;expected++){Assert.True(rows.MoveNext());Assert.Equal(expected,rows.Current);}
                Assert.False(rows.MoveNext());
            }
            Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
            Assert.Equal(0,scope.Budget.MemoryBytes);
            var snapshot=Assert.IsType<OptimizationDecisionSnapshot>(profiler.Complete().OptimizationDecisions);
            var decision=Assert.Single(snapshot.Decisions);
            Assert.Equal("OrderBySpillPlacement",decision.Kind);
            Assert.Equal(route,decision.ActualRoute);
            Assert.Equal(reason,decision.Reason);
            Assert.Equal(route,Assert.Single(decision.Candidates,candidate=>candidate.Status=="Selected").Route);
            Assert.Equal("local",decision.SourceVolume);
            Assert.Equal(directory==alternate?"remote":"local",decision.ActualVolume);
            Assert.Equal(usedCalibration?.MeasuredAt,decision.CalibrationMeasuredAt);
            Assert.Null(decision.ComparedRoutes);
            if(usedCalibration is{} calibration){
                Assert.Equal("remote",decision.CandidateVolume);
                Assert.Contains(new OptimizationDecisionValue("DefaultPlacementElapsed",calibration.DefaultMilliseconds,"ms","PriorMeasurement"),decision.Calibration!);
                Assert.Contains(new OptimizationDecisionValue("AlternatePlacementElapsed",calibration.AlternateMilliseconds,"ms","PriorMeasurement"),decision.Calibration!);
            }else{Assert.Null(decision.Calibration);Assert.Null(decision.CandidateVolume);}
            output.WriteLine(System.Text.Json.JsonSerializer.Serialize(snapshot,new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        }
    }

    [Fact]
    public async Task SharedWhereUsesMatchingMeasurementForNewStores(){
        const int count=2048;
        var root=Path.Combine(Path.GetTempPath(),"query-placement-"+Guid.NewGuid().ToString("N"));
        var alternate=Path.Combine(root,"alternate");
        var whereDefault=Path.Combine(Path.GetTempPath(),"Seamless","Store");
        var placement=new QueryPlacementState();
        var host=new ResourceBudget(512L<<20,8L<<30);
        host.AttachQueryPlacement(placement);
        var calibration=new QueryPlacementCalibration(new(2026,12,1,0,0,0,TimeSpan.Zero),6,200,150);
        using var profiler=QueryProfiler.Begin();
        try{
            using var input=ExecutionStore.CreateTemporary(temporaryDirectory:Path.Combine(root,"input"),parentBudget:host);
            using var source=input.CreatePartitionedHashSet<int>("items",count);
            using var rows=source.Create();
            for(var i=0;i<count;i++){rows.Add(i);}
            var limits=new StoreLimits();
            placement.Publish(new([
                new(input.DirectoryPath!,"local",["disk-a"],null,0),
                new(whereDefault,"local",["disk-a"],null,0),
                new(alternate,"remote",["disk-b"],alternate,long.MaxValue)
            ],[
                new("SharedWhere","probe","local","remote",count,false,limits.MemoryBytes),
                new("SharedWhere","x > 512|checked(x + 1)|x * 2","local","remote",count,false,limits.MemoryBytes){Calibration=calibration}
            ]));
            Directory.CreateDirectory(alternate);
            using(var watcher=new FileSystemWatcher(alternate,"store-*"){NotifyFilter=NotifyFilters.DirectoryName}){
                var created=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                watcher.Created+=(_,eventArgs)=>created.TrySetResult(eventArgs.FullPath);
                watcher.EnableRaisingEvents=true;
                var (left,right)=this.BufferedSharedWhere(rows);
                Assert.Equal(Enumerable.Range(514,count-513),Enumerable.Order(left));
                Assert.Equal(Enumerable.Select(Enumerable.Range(513,count-513),value=>value*2),Enumerable.Order(right));
                var generatedDirectory=await created.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(Directory.Exists(generatedDirectory));
            }
            using(var work=ExecutionStore.CreateTemporaryForSharedWhere(rows,"probe")){
                Assert.Same(((IQueryStorageSource)rows).StorageBudget,work.Budget.Parent);
                var original=work.DirectoryPath!;
                Assert.Equal(alternate,Path.GetDirectoryName(original));
                placement.Publish(new([],[]));
                Assert.True(Directory.Exists(original));
                using var next=ExecutionStore.CreateTemporaryForSharedWhere(rows,"probe");
                Assert.Equal(whereDefault,Path.GetDirectoryName(next.DirectoryPath));
            }
            Assert.Empty(Directory.EnumerateFileSystemEntries(alternate));
            var snapshot=Assert.IsType<OptimizationDecisionSnapshot>(profiler.Complete().OptimizationDecisions);
            Assert.Equal(0,snapshot.DroppedDecisions);
            Assert.Collection(snapshot.Decisions,
                decision=>Check(decision,"SeparateVolume",true),
                decision=>Check(decision,"SeparateVolume",false),
                decision=>Check(decision,"DefaultWorkDirectory",false));
            output.WriteLine(System.Text.Json.JsonSerializer.Serialize(snapshot,new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        }finally{if(Directory.Exists(root)){Directory.Delete(root,true);}}

        void Check(OptimizationDecision decision,string actual,bool measured){
            Assert.Equal("SharedWhereStorePlacement",decision.Kind);
            Assert.Equal(actual,decision.ActualRoute);
            Assert.Equal(actual,Assert.Single(decision.Candidates,candidate=>candidate.Status=="Selected").Route);
            if(actual=="SeparateVolume"){
                Assert.Equal("remote",decision.ActualVolume);
                Assert.Equal("MatchedPlacementCalibration",decision.Reason);
            }else{
                Assert.Equal("NoPlacementCalibration",decision.Reason);
                Assert.Equal("SeparateVolume",Assert.Single(decision.Candidates,candidate=>candidate.Status=="Excluded").Route);
            }
            if(measured){
                Assert.Equal(calibration.MeasuredAt,decision.CalibrationMeasuredAt);
                Assert.Contains(new OptimizationDecisionValue("AlternatePlacementElapsed",150,"ms","PriorMeasurement"),decision.Calibration!);
            }else{Assert.Null(decision.Calibration);}
        }
    }

    [Seamless.FLinq.LinqIntercept(true)]
    private (int[],int[]) BufferedSharedWhere(IntSet values){
        var left=values.Where(x=>x>512).Select(x=>checked(x+1)).ToArray();
        var right=values.Where(x=>x>512).Select(x=>x*2).ToArray();
        return (left,right);
    }

    private sealed class ObservedInput(string path,ResourceBudget budget,int count):IEnumerable<int>,IQueryStorageSource{
        public string StorageDirectory=>path;
        public ResourceBudget StorageBudget=>budget;
        internal int Enumerations{get;private set;}
        public bool TryGetStorageWorkload(out long rows,out bool evicted){
            rows=count;evicted=true;return true;
        }
        public IEnumerator<int> GetEnumerator(){
            this.Enumerations++;
            for(var value=count;value>0;value--){yield return value;}
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()=>this.GetEnumerator();
    }
}
