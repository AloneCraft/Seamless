using Seamless.Execution;
using Seamless.Linq;
using Enumerable=System.Linq.Enumerable;

namespace Seamless.Core.Tests;

public sealed class QueryIntermediateTests(Xunit.Abstractions.ITestOutputHelper output){
    [Fact]
    public void ScopedSetsPreserveFirstRepresentativesWithCollidingKeysAndSpill(){
        var first=Enumerable.Concat(Enumerable.Repeat(11,300),Enumerable.Range(0,180)).ToArray();
        var second=Enumerable.Range(90,160).ToArray();
        var comparer=new CollisionComparer();
        using var scope=new ExecutionScope(new(){MemoryLimitBytes=32768,TemporaryStorageLimitBytes=16<<20});
        Assert.Equal(Enumerable.Except(first,second,comparer),scope.Query(first).Except(second,comparer));
        Assert.Equal(Enumerable.Intersect(first,second,comparer),scope.Query(first).Intersect(second,comparer));
        Assert.Equal(Enumerable.DistinctBy(first,value=>value,comparer),scope.Query(first).DistinctBy(value=>value,comparer));
        Assert.True(scope.Budget.TemporaryWrittenBytes>0);
        Assert.Equal(0,scope.Budget.MemoryBytes);
        Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
    }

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
            placement.Publish(new(paths,[new("GroupBy","distinct-prefix","local","remote",count,true,memory)]));
            Compare(normal,"DefaultWorkDirectory","NoMatchingPlacementCalibration",null);
            placement.Publish(new(paths,[sortRule]));
            using(var profiler=QueryProfiler.Begin())
            using(var scope=new ExecutionScope(new(){ParentBudget=budget,MemoryLimitBytes=memory,
                TemporaryStorageLimitBytes=storage,TemporaryDirectory=normal})){
                Assert.Equal(new[]{1,2},scope.Query(input).Where(x=>x<3).OrderBy(x=>x).ToArray());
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

        void Compare(string directory,string route,string reason,QueryPlacementCalibration? usedCalibration){
            using var profiler=QueryProfiler.Begin();
            using var scope=new ExecutionScope(new(){ParentBudget=budget,MemoryLimitBytes=memory,
                TemporaryStorageLimitBytes=storage,TemporaryDirectory=normal});
            using(var rows=scope.Query(input).OrderBy(x=>x).GetEnumerator()){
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

    private sealed class CollisionComparer:IEqualityComparer<int>{
        public bool Equals(int x,int y)=>x==y;
        public int GetHashCode(int value)=>value%8;
    }
}
