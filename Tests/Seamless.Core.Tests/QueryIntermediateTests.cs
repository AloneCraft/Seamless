using Seamless.Execution;
using Seamless.Linq;
using Enumerable=System.Linq.Enumerable;

namespace Seamless.Core.Tests;

public sealed class QueryIntermediateTests{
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
        try{
            placement.Publish(new(paths,[new("GroupBy","distinct-prefix","local","remote",count,true,memory)]));
            Compare(normal);
            placement.Publish(new(paths,[new(QuerySpillPlacement.OrderBy,QuerySpillPlacement.MergeRuns,"local","remote",count,true,memory)]));
            using(var scope=new ExecutionScope(new(){ParentBudget=budget,MemoryLimitBytes=memory,
                TemporaryStorageLimitBytes=storage,TemporaryDirectory=normal})){
                Assert.Equal(new[]{1,2},scope.Query(input).Where(x=>x<3).OrderBy(x=>x).ToArray());
                Assert.Equal(0,scope.Budget.TemporaryWrittenBytes);
                Assert.False(Directory.Exists(alternate));
            }
            Compare(alternate);
            Assert.Equal(3,input.Enumerations);
        }finally{
            if(Directory.Exists(alternate)){Directory.Delete(alternate);}
            if(Directory.Exists(normal)){Directory.Delete(normal);}
            if(Directory.Exists(root)){Directory.Delete(root);}
        }

        void Compare(string expected){
            using var scope=new ExecutionScope(new(){ParentBudget=budget,MemoryLimitBytes=memory,
                TemporaryStorageLimitBytes=storage,TemporaryDirectory=normal});
            using(var rows=scope.Query(input).OrderBy(x=>x).GetEnumerator()){
                Assert.True(rows.MoveNext());
                Assert.Equal(1,rows.Current);
                Assert.Single(Directory.GetFiles(expected,"*.tmp",SearchOption.AllDirectories));
                Assert.True(scope.Budget.TemporaryReadBytes>0);
                Assert.True(scope.Budget.TemporaryWrittenBytes>0);
            }
            Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
            Assert.Equal(0,scope.Budget.MemoryBytes);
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
