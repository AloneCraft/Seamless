using Seamless.Execution;
using ExecutionStore=Seamless.Execution.Store;
using IntSet=Seamless.Collections.Tsavorite.HashSet<int>;
using Seamless.Linq;
using Seamless.TestKit;
using Enumerable=System.Linq.Enumerable;
using Scope=Seamless.Execution.ExecutionScope;
using DiskSet=System.Collections.Generic.HashSet<string>;
namespace Execution.Tests;
public sealed class ScopedQuery(Xunit.Abstractions.ITestOutputHelper output){
    [Fact]public void BufferedRowsSpillAndCanBeEnumeratedAgainBeforeDisposal(){
        using var scope=new Scope(new(){MemoryLimitBytes=4096,TemporaryStorageLimitBytes=1<<20});
        var expected=Enumerable.ToArray(Enumerable.Range(0,256));
        using var rows=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<int>(scope);
        foreach(var row in expected){rows.Append(row);}
        rows.Seal();
        Assert.True(scope.Budget.TemporaryStorageBytes>0);
        Assert.Equal(expected.Length,rows.LongCount);
        Assert.Equal(expected,Enumerable.ToArray(rows));
        Assert.Equal(expected,Enumerable.ToArray(rows));
        Assert.Equal(expected[^1],rows[expected.Length-1]);
        using var retained=rows.GetEnumerator();
        Assert.True(retained.MoveNext());
        rows.Dispose();
        Assert.Throws<ObjectDisposedException>(()=>retained.MoveNext());
        Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
    }

    [Fact]public void BufferedRowsOwnMutableValuesDuringCaptureAndRead(){
        using var scope=new Scope(new(){MemoryLimitBytes=32768,TemporaryStorageLimitBytes=1<<20});
        using var rows=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<byte[]>(scope);
        byte[] row=[1,2,3];
        rows.Append(row);
        row[0]=255;
        rows.Seal();
        Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
        var first=Assert.Single(rows);
        Assert.Equal(new byte[]{1,2,3},first);
        first[1]=255;
        Assert.Equal(new byte[]{1,2,3},Assert.Single(rows));
    }

    [Fact]public void DiskLookupKeepsAllFilesIncludingIndexGrowthInTheSelectedRoot(){
        var parent=Path.Combine(Path.GetTempPath(),"spill-placement-"+Guid.NewGuid().ToString("N"));
        var normal=Path.Combine(parent,"normal");
        var alternate=Path.Combine(parent,"alternate");
        Directory.CreateDirectory(parent);
        try{
            using(var scope=new Scope(new(){TemporaryDirectory=normal})){
                using var normalFile=scope.CreateTemporaryFile();
                using var lookup=new DiskLookup<int,int>(scope,null,alternate);
                for(var i=0;i<300;i++){lookup.Add(i,i);}
                var groups=Enumerable.ToArray(lookup.Groups());
                Assert.Equal(Enumerable.Range(0,300),groups.Select(group=>group.Key));
                Assert.All(groups,group=>Assert.Equal(group.Key,Assert.Single(group)));
                Assert.Single(Directory.GetFiles(normal,"*.tmp",SearchOption.AllDirectories));
                // 索引と中身の2本
                Assert.Equal(2,Directory.GetFiles(alternate,"*.tmp",SearchOption.AllDirectories).Length);
            }
            Assert.Empty(Directory.EnumerateFileSystemEntries(normal));
            Assert.Empty(Directory.EnumerateFileSystemEntries(alternate));
        }finally{
            if(Directory.Exists(normal)){Directory.Delete(normal);}
            if(Directory.Exists(alternate)){Directory.Delete(alternate);}
            Directory.Delete(parent);
        }
    }
    [Fact]public async Task PlacementSnapshotControlsNewGroupBySpillsAndSharedWhereStores(){
        const int count=2048;
        const long memory=32768,disk=32L<<20;
        var root=Path.Combine(Path.GetTempPath(),"query-placement-"+Guid.NewGuid().ToString("N"));
        var normal=Path.Combine(root,"normal");
        var alternate=Path.Combine(root,"alternate");
        var whereDefault=Path.Combine(Path.GetTempPath(),"Seamless","Store");
        var placement=new QueryPlacementState();
        var host=new Seamless.Execution.ResourceBudget(512L<<20,8L<<30);
        host.AttachQueryPlacement(placement);
        var calibration=new QueryPlacementCalibration(new(2026,12,1,0,0,0,TimeSpan.Zero),6,200,150);
        using var profiler=QueryProfiler.Begin();
        try{
            using var input=ExecutionStore.CreateTemporary(temporaryDirectory:Path.Combine(root,"input"),parentBudget:host);
            using var source=input.CreateTsavoriteHashSet<int>("items",new(){IndexSize=8192,PageSize=4096,SegmentSize=1048576,LogMemorySize=1048576},count);
            using var rows=source.Create();
            for(var i=0;i<count;i++){rows.Add(i);}
            source.Store.Log.FlushAndEvict(true);
            var limits=new StoreLimits();
            placement.Publish(new([
                new(input.DirectoryPath!,"local",["disk-a"],null,0),
                new(normal,"local",["disk-a"],null,0),
                new(whereDefault,"local",["disk-a"],null,0),
                new(alternate,"remote",["disk-b"],alternate,long.MaxValue)
            ],[
                new("GroupBy","distinct-prefix","local","remote",count,true,memory){Calibration=calibration},
                new("SharedWhere","probe","local","remote",count,true,limits.MemoryBytes),
                new("SharedWhere","x > 512|checked(x + 1)|x * 2","local","remote",count,true,limits.MemoryBytes){Calibration=calibration}
            ]));
            using(var scope=new Scope(new(){TemporaryDirectory=normal,MemoryLimitBytes=memory,TemporaryStorageLimitBytes=disk,ParentBudget=host})){
                var selected=0;
                var groups=Enumerable.ToArray(scope.Query(rows).GroupBy(value=>{selected++;return value;},value=>value));
                Assert.Equal(count,selected);
                Assert.Equal(count,groups.Length);
                Assert.InRange(scope.Budget.PeakMemoryBytes,1,memory);
                Assert.InRange(scope.Budget.PeakTemporaryStorageBytes,1,disk);
                Assert.Equal(2,Directory.GetFiles(alternate,"*.tmp",SearchOption.AllDirectories).Length);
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
                Assert.Equal(2,Directory.EnumerateFileSystemEntries(alternate,"*",SearchOption.AllDirectories).Count(path=>path.EndsWith(".tmp",StringComparison.Ordinal)));
                Assert.All(groups,group=>Assert.Equal(group.Key,Assert.Single(group)));
                Assert.Equal(count,Enumerable.Count(Enumerable.Distinct(Enumerable.SelectMany(groups,group=>group))));
            }
            Assert.Empty(Directory.EnumerateFileSystemEntries(alternate));
            using(var nextScope=new Scope(new(){TemporaryDirectory=normal,MemoryLimitBytes=memory,TemporaryStorageLimitBytes=disk,ParentBudget=host})){
                Assert.Equal(count,Enumerable.Count(nextScope.Query(rows).GroupBy(value=>value)));
                Assert.Equal(2,Directory.GetFiles(normal,"*.tmp",SearchOption.AllDirectories).Length);
            }
            var snapshot=Assert.IsType<OptimizationDecisionSnapshot>(profiler.Complete().OptimizationDecisions);
            Assert.Equal(0,snapshot.DroppedDecisions);
            Assert.Collection(snapshot.Decisions,
                decision=>Check(decision,"GroupBySpillPlacement","SeparateVolume",true),
                decision=>Check(decision,"SharedWhereStorePlacement","SeparateVolume",true),
                decision=>Check(decision,"SharedWhereStorePlacement","SeparateVolume",false),
                decision=>Check(decision,"SharedWhereStorePlacement","DefaultWorkDirectory",false),
                decision=>Check(decision,"GroupBySpillPlacement","DefaultWorkDirectory",false));
            output.WriteLine(System.Text.Json.JsonSerializer.Serialize(snapshot,new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        }finally{if(Directory.Exists(root)){Directory.Delete(root,true);}}

        void Check(OptimizationDecision decision,string kind,string actual,bool measured){
            Assert.Equal(kind,decision.Kind);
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

    [Fact]public void Query(){
        using var scope=new Scope();
        var query=from number in scope.Query(Enumerable.Range(0,20)) where number%2==0 select number*3;
        AssertQuery.MatchesWithZeroFallback(()=>query.LongCount(), 10L);
        AssertQuery.MatchesWithZeroFallback(()=>query.First(), 0);
        using(var iterator=query.GetEnumerator()){
            Assert.True(iterator.MoveNext());
            Assert.Throws<InvalidOperationException>(()=>query.Count());
        }
        AssertQuery.MatchesWithZeroFallback(()=>query.Count(), 10);
        scope.Dispose();
        Assert.Throws<ObjectDisposedException>(()=>query.Count());
    }
    [Fact]public void GroupBy(){
        foreach(var limit in new[]{32768L,16L*1024*1024}){
            using var scope=new Scope(new(){MemoryLimitBytes=limit,TemporaryStorageLimitBytes=16*1024*1024});
            var input=Enumerable.Range(0,4000).Select(x=>new{Key=x%5,Value=x});
            var groups=System.Linq.Enumerable.ToArray(scope.Query(input).GroupBy(x=>x.Key,x=>x.Value));
            Assert.Equal([0,1,2,3,4],groups.Select(x=>x.Key));
            foreach(var group in groups){Assert.Equal(Enumerable.Range(0,4000).Where(x=>x%5==group.Key),group);}
            Assert.InRange(scope.Budget.PeakMemoryBytes,1,limit);
            if(limit==32768){Assert.True(scope.Budget.PeakTemporaryStorageBytes>0);}
            else{Assert.Equal(0,scope.Budget.PeakTemporaryStorageBytes);}
            scope.Dispose();
            Assert.Throws<ObjectDisposedException>(()=>System.Linq.Enumerable.Count(groups[0]));
        }
        {
            using var scope=new Scope(new(){MemoryLimitBytes=32768});
            var groups=System.Linq.Enumerable.ToArray(scope.Query(Enumerable.Range(0,256)).GroupBy(x=>x,x=>x,new CollisionComparer()));
            Assert.Equal(256,groups.Length);
            for(var i=0;i<groups.Length;i++){Assert.Equal(i,groups[i].Key);Assert.Equal(i,Assert.Single(groups[i]));}
        }
    }
    [Fact]public void Join(){
        using var scope=new Scope(new(){MemoryLimitBytes=32768});
        var outer=Enumerable.Range(0,40).ToArray();var inner=Enumerable.Range(0,2000).ToArray();
        var expected=outer.Join(inner,x=>x%5,x=>x%5,(x,y)=>(x,y));
        AssertQuery.MatchesSequenceWithZeroFallback(()=>scope.Query(outer).Join(inner,x=>x%5,x=>x%5,(x,y)=>(x,y)), expected);
        Assert.Equal(0,scope.Budget.MemoryBytes);
        Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
    }
    [Fact]public void DiskGroupByPreservesOrderAfterGrowthAndInterleavedReads(){
        using var scope=new Scope(new(){MemoryLimitBytes=32768});
        var input=Enumerable.Range(0,1200).Select(i=>(
            Key:i<300?i:(i%3==0?0:i%173),Value:i%7)).ToArray();
        var expected=Enumerable.ToArray(Enumerable.GroupBy(input,x=>x.Key,x=>x.Value));
        var actual=Enumerable.ToArray(scope.Query(input).GroupBy(x=>x.Key,x=>x.Value));
        Assert.True(scope.Budget.PeakTemporaryStorageBytes>2048);
        Assert.Equal(expected.Select(g=>g.Key),actual.Select(g=>g.Key));
        using(var first=actual[0].GetEnumerator())
        using(var second=actual[1].GetEnumerator()){
            foreach(var pair in expected[0].Zip(expected[1])){
                Assert.True(first.MoveNext());
                Assert.True(second.MoveNext());
                Assert.Equal(pair.First,first.Current);
                Assert.Equal(pair.Second,second.Current);
            }
        }
        for(var i=0;i<actual.Length;i++){Assert.Equal<int>(expected[i],actual[i]);}
        scope.Dispose();
        Assert.Equal(0,scope.Budget.MemoryBytes);
        Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
    }
    [Fact]public void DiskGroupByKeepsTheFirstRepresentativeAcrossHashCollisions(){
        using var scope=new Scope(new(){MemoryLimitBytes=8192});
        var comparer=new GroupKeyCollisionComparer();
        var input=Enumerable.Range(0,420).Select(i=>(
            Key:i%13==0?null:(i%2==0?"key-":"KEY-")+(i%29),Value:i%5)).ToArray();
        var expected=Enumerable.ToArray(Enumerable.GroupBy(input,x=>x.Key,x=>x.Value,comparer));
        var query=scope.Query(input).GroupBy(x=>x.Key,x=>x.Value,comparer);
        IGrouping<string?,int> first;
        using(var cursor=query.GetEnumerator()){
            Assert.True(cursor.MoveNext());
            first=cursor.Current;
        }
        Assert.True(scope.Budget.PeakTemporaryStorageBytes>2048);
        Assert.Equal(expected[0].Key,first.Key);
        Assert.Equal<int>(expected[0],first);
        var actual=Enumerable.ToArray(query);
        Assert.Equal(expected.Select(g=>g.Key),actual.Select(g=>g.Key));
        for(var i=0;i<actual.Length;i++){Assert.Equal<int>(expected[i],actual[i]);}
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DiskGroupByReleasesReservationsWhenBuildFails(bool diskBudget){
        using var scope=new Scope(new(){MemoryLimitBytes=8192,TemporaryStorageLimitBytes=diskBudget?8192:1048576});
        var query=scope.Query(Enumerable.Range(0,500)).GroupBy(i=>i%4,i=>!diskBudget&&i==400?throw new FormatException():i);
        if(diskBudget){
            Assert.Equal(ResourceLimitKind.TemporaryStorage,Assert.Throws<ResourceLimitException>(()=>Enumerable.ToArray(query)).Kind);
        }else{
            Assert.Throws<FormatException>(()=>Enumerable.ToArray(query));
        }
        Assert.True(scope.Budget.PeakTemporaryStorageBytes>=2048);
        Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
        Assert.Equal(0,scope.Budget.MemoryBytes);
    }
    [Fact]public void DiskGroupByReleasesReservationsWhenTemporaryDirectoryCannotBeOpened(){
        var file=Path.Combine(Path.GetTempPath(),"disklookup-test-"+Guid.NewGuid().ToString("N"));
        File.WriteAllText(file,"");
        try{
            using var scope=new Scope(new(){MemoryLimitBytes=8192,TemporaryDirectory=file});
            var query=scope.Query(Enumerable.Range(0,500)).GroupBy(i=>i%4);
            Assert.ThrowsAny<IOException>(()=>Enumerable.ToArray(query));
            Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
            Assert.Equal(0,scope.Budget.MemoryBytes);
        }finally{File.Delete(file);}
    }
    private sealed class GroupKeyCollisionComparer:IEqualityComparer<string?>{
        public bool Equals(string? left,string? right)=>StringComparer.OrdinalIgnoreCase.Equals(left,right);
        public int GetHashCode(string? value)=>0;
    }
    [Fact]public void Distinct(){
        {
            using var scope=new Scope(new(){MemoryLimitBytes=32768});
            var input=new[]{0f,BitConverter.Int32BitsToSingle(unchecked((int)0x80000000)),0f};
            Assert.Equal(1,scope.Query(input).Distinct().Count());
            Assert.Equal(1,scope.Query(input).Distinct(EqualityComparer<float>.Default).Count());
        }
        {
            using var scope=new Scope(new(){MemoryLimitBytes=32768});
            string?[] input=[null,"A","a",null,"A"];
            Assert.Equal(new string?[]{null,"A","a"},scope.Query(input).Distinct());
            Assert.Equal(new string?[]{null,"A"},scope.Query(input).Distinct(StringComparer.OrdinalIgnoreCase));
            Assert.Equal([2,4],scope.Query(new[]{1,2,2,3,4}).Intersect(new[]{2,4}));
            Assert.Equal([1,3],scope.Query(new[]{1,2,2,3,4}).Except(new[]{2,4}));
        }
        {
            using var scope=new Scope(new(){MemoryLimitBytes=32768});
            var objects=new[]{new object(),new object()};
            Assert.Equal(2,scope.Query(objects).Distinct(ReferenceEqualityComparer.Instance).Count());
        }
    }
    [Fact]public void ScopedNormalizedEquality_DoesNotChangeFLinqSystemEquality(){
        var input=new[]{0f,BitConverter.Int32BitsToSingle(unchecked((int)0x80000000)),0f};
        AssertQuery.MatchesWithZeroFallback(()=>FLinqDistinctCount(input), 1);
        using var scope=new Scope(new(){MemoryLimitBytes=32768});
        Assert.Equal(1,scope.Query(input).Distinct().Count());
    }
    [global::Seamless.FLinq.LinqIntercept(true)]
    private static int FLinqDistinctCount(float[] input)=>input.Distinct().Count();
    /// <summary>比較器を省いた各演算は、等しい値を同じキーにし、結果には最初に出た元の値を返す。途中で退避する量でも同じ。</summary>
    [Theory]
    [InlineData(64<<20,false)]
    [InlineData(8192,false)]
    [InlineData(64<<20,true)]
    [InlineData(32<<10,true)]
    [global::Seamless.FLinq.LinqIntercept(false)]
    public void NormalizedKeysReturnTheFirstOriginalValues(int memory,bool graph){
        using var scope=new Scope(new(){MemoryLimitBytes=memory,TemporaryStorageLimitBytes=64<<20});
        if(graph){
            scope.Codecs.UseRecordGraphSerialization(scope.Budget);
        }else{
        }
        var first=Enumerable.ToArray(Enumerable.Select(Enumerable.Range(0,600),static i=>i+0.00m));
        var second=Enumerable.ToArray(Enumerable.Select(Enumerable.Range(0,600),static i=>(decimal)i));
        var expected=Enumerable.ToArray(Enumerable.Select(first,Shape));
        Assert.Equal(expected,Enumerable.Select(Enumerable.ToArray(scope.Query(first).Concat(second).GroupBy(static x=>x)),static group=>Shape(group.Key)));
        Assert.Equal(expected,Enumerable.Select(Enumerable.ToArray(scope.Query(first).Concat(second).Distinct()),Shape));
        Assert.Equal(expected,Enumerable.Select(Enumerable.ToArray(scope.Query(first).Union(second)),Shape));
        Assert.Equal(expected,Enumerable.Select(Enumerable.ToArray(scope.Query(first).Intersect(second)),Shape));
        Assert.Empty(Enumerable.ToArray(scope.Query(first).Except(second)));
        var joined=Enumerable.ToArray(scope.Query(second).Join(first,static x=>x,static x=>x,static (outer,inner)=>Shape(outer)+"/"+Shape(inner)));
        Assert.Equal(Enumerable.Zip(second,first,static (outer,inner)=>Shape(outer)+"/"+Shape(inner)),joined);
        // 比較器を渡しても、組の要素、並べ替えた行、保存した途中結果も、元の値のまま
        Assert.Equal(expected,Enumerable.Select(Enumerable.ToArray(scope.Query(first).Concat(second).GroupBy(static x=>x,EqualityComparer<decimal>.Default)),static group=>Shape(group.Key)));
        Assert.Equal(Enumerable.Zip(first,second,static (x,y)=>Shape(x)+"/"+Shape(y)),
            Enumerable.Select(Enumerable.ToArray(scope.Query(first).Concat(second).GroupBy(static x=>x)),static group=>string.Join("/",Enumerable.Select(group,Shape))));
        Assert.Equal(expected,Enumerable.Select(Enumerable.ToArray(scope.Query(Enumerable.Reverse(first)).OrderBy(static x=>x)),Shape));
        // 少ない上限では、実際にファイルへ移っている
        Assert.Equal(memory<1<<20,scope.Budget.PeakTemporaryStorageBytes>0);
        using(var stored=scope.Query(first).ToStorage()){
            Assert.Equal(expected,Enumerable.Select(stored,Shape));
        }
        static string Shape(decimal value)=>string.Join(",",decimal.GetBits(value));
    }

    [Fact]public void ToStorage(){
        using var scope=new Scope(new(){MemoryLimitBytes=32768});
        using var storage=scope.Query(Enumerable.Range(0,10000)).Select(x=>x*2).ToStorage();
        Assert.Equal(10000,storage.LongCount);
        Assert.Equal(Enumerable.Range(0,10000).Select(x=>x*2),storage);
        Assert.Throws<ResourceLimitException>(()=>scope.Query(Enumerable.Range(0,10000)).ToArray());
        Assert.InRange(scope.Budget.PeakMemoryBytes,1,32768);
    }
    [Fact]public void Where(){
        using var cancellation=new CancellationTokenSource();
        using var scope=new Scope(new(){CancellationToken=cancellation.Token});
        var query=scope.Query(Enumerable.Range(0,1000)).Where(x=>{if(x==42){cancellation.Cancel();}return false;});
        Assert.Throws<OperationCanceledException>(()=>query.Count());
    }
    private sealed class CollisionComparer:IEqualityComparer<int>{
        public bool Equals(int x,int y)=>x==y;
        public int GetHashCode(int value)=>0;
    }
    [Fact]public void OrderBy(){
        {
            using var scope=new Scope(new(){MemoryLimitBytes=32768,TemporaryStorageLimitBytes=32*1024*1024});
            var input=Enumerable.Range(0,1000).Select(i=>new{Key=i%7,Position=i}).ToArray();
            var query=scope.Query(input).OrderBy(x=>x.Key).ThenByDescending(x=>x.Position%3);
            Assert.Equal(input.OrderBy(x=>x.Key).ThenByDescending(x=>x.Position%3),System.Linq.Enumerable.ToArray(query));
            Assert.True(scope.Budget.PeakTemporaryStorageBytes>0);
            Assert.InRange(scope.Budget.PeakMemoryBytes,1,32768);
            Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
            Assert.Equal(0,scope.Budget.MemoryBytes);
        }
        {
            using var scope=new Scope(new(){MemoryLimitBytes=32768});
            var calls=0;
            var query=scope.Query(Enumerable.Range(0,1000)).OrderBy(x=>{calls++;return-x;});
            using(var iterator=query.GetEnumerator()){Assert.True(iterator.MoveNext());Assert.Equal(999,iterator.Current);}
            Assert.Equal(1000,calls);
            Assert.Equal(0,scope.Budget.MemoryBytes);
            Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
        }
    }
}
