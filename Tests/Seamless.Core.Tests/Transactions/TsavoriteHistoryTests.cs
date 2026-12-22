using System.Diagnostics;
using Seamless.Collections.Tsavorite;
using Seamless.Execution;
using Store=Seamless.Execution.Store;
namespace Seamless.Transactions.Tests;

public sealed partial class TsavoriteHistoryTests{
    private static readonly TsavoriteTuning Tuning=new(){IndexSize=64,PageSize=4096,SegmentSize=1<<16,LogMemorySize=1<<16};
    [Fact]
    public void OverflowNumaSamplingUsesItsOwnBoundAndPreservesRows(){
        const int rows=512;
        using var owner=Store.CreateMemory();
        var table=owner.CreateTsavoriteHistory("numa-overflow",Tuning with{Growth=new Seamless.Execution.Growth.Policy<Seamless.Execution.Growth.Fixed>()});
        using var region=table.BeginParallel();
        using var access=region.Create();
        for(var value=1;value<=rows;value++){
            // 連番の上位ビットを分散し、同じ主バケット内で異なる索引タグを作る。
            var key=unchecked((ulong)value*0x9e3779b97f4a7c15UL);
            access.AppendCommittedVersion(BitConverter.GetBytes(key),BitConverter.GetBytes((long)value),1,false);
        }
        Assert.Equal(1,table.Store.IndexSize);
        using(var index=table.Store.OpenIndexChainCursor()){
            var heads=0;
            while(index.MoveNext(out _,out _,out _)){heads++;}
            Assert.Equal(rows,heads);
        }
        var samples=new Seamless.Collections.Tsavorite.Scans.IndexedScanNumaSamples();
        using(var snapshot=access.OpenSnapshot(1)){
            var sum=new Sum();
            Assert.True(snapshot.IterateNextRange(ref sum,samples));
            Assert.False(snapshot.IterateNextRange(ref sum,samples));
            Assert.Equal(rows,sum.Count);
            Assert.Equal((long)rows*(rows+1)/2,sum.Value);
        }
        using var activity=new System.Diagnostics.Activity("Overflow observations");
        samples.SetTags(activity);
        Assert.Equal(64,activity.GetTagItem("scan.log_numa.sampled_reads"));
        Assert.Equal(64,activity.GetTagItem("scan.overflow_numa.sampled_buckets"));
        var unknown=Assert.IsType<int>(activity.GetTagItem("scan.overflow_numa.unknown_buckets"));
        Assert.InRange(unknown,0,64);
        if(NumaScanPlacement.AllowedWindowsProcessors()!=0){
            Assert.True(unknown<64);
            Assert.Matches(@"\d+=\d+",Assert.IsType<string>(activity.GetTagItem("scan.overflow_numa.node_samples")));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IndexedRecordSourceDistinguishesResidentPagesFromDiskFrames(bool evict){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,Guid.NewGuid().ToString("N"));
        using var owner=Store.Open(root);
        var table=owner.CreateTsavoriteHistory("numa-log-source",Tuning);
        using(var access=table.Create()){
            access.AppendCommittedVersion(BitConverter.GetBytes(1),BitConverter.GetBytes(180L),1,false);
        }
        if(evict){table.Store.Log.FlushAndEvict(true);}
        if(NumaScanPlacement.AllowedWindowsProcessors()!=0){
            using var region=table.BeginParallel();
            using var access=region.Create();
            using var snapshot=access.OpenSnapshot(1);
            var samples=new Seamless.Collections.Tsavorite.Scans.IndexedScanNumaSamples(trackReadSource:true);
            var sum=new Sum();
            Assert.True(snapshot.IterateNextRange(ref sum,samples));
            Assert.Equal(1,sum.Count);
            Assert.Equal(180,sum.Value);
            Assert.Equal(!evict,samples.HasObservedMemoryOnly);
        }
        using var index=table.Store.OpenIndexChainCursor();
        Assert.True(index.MoveNext(out _,out _,out var address));
        using var log=table.Store.OpenIndexedRecordReader();
        Assert.True(log.TryReadIndexedRecord(address,out var node));
        if(evict){Assert.Equal(-2,node);}
        else if(NumaScanPlacement.AllowedWindowsProcessors()!=0){Assert.InRange(node,0,63);}
        else{Assert.InRange(node,-1,63);}
        Assert.Equal(BitConverter.GetBytes(1),log.Key.ToArray());
    }

    [Fact]
    public void IndexedPageTimelineDistinguishesPrefetchAndAuxiliaryReaders(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,Guid.NewGuid().ToString("N"));
        using var owner=Store.Open(root);
        var table=owner.CreateTsavoriteHistory("indexed-timeline",Tuning);
        using(var access=table.Create()){
            var payload=new byte[1024];
            for(var key=0;key<16;key++){access.AppendCommittedVersion(BitConverter.GetBytes(key),payload,1,false);}
        }
        var log=table.Store.Log;
        log.FlushAndEvict(wait:true);
        var pages=new Dictionary<long,long>();
        using(var index=table.Store.OpenIndexChainCursor()){
            while(index.MoveNext(out _,out _,out var address)){
                if(address<log.HeadAddress){pages.TryAdd(address/log.PageSizeBytes,address);}
            }
        }
        Assert.True(pages.Count>=2);
        var addresses=pages.Values.Take(2).ToArray();

        using var parent=new Activity(nameof(IndexedPageTimelineDistinguishesPrefetchAndAuxiliaryReaders)).SetIdFormat(ActivityIdFormat.W3C).Start();
        var scans=new List<Activity>();
        using var listener=new ActivityListener{
            ShouldListenTo=static source=>source.Name=="Tsavorite.ScanPageTimeline",
            Sample=(ref ActivityCreationOptions<ActivityContext> options)=>options.Parent==parent.Context
                ?ActivitySamplingResult.AllData:ActivitySamplingResult.None,
            ActivityStopped=scans.Add
        };
        ActivitySource.AddActivityListener(listener);
        using(var timeline=Assert.IsType<global::Tsavorite.core.IndexedScanPageTimeline>(global::Tsavorite.core.IndexedScanPageTimeline.Create())){
            using var primary=table.Store.OpenIndexedRecordReader(timeline,0);
            using var spare=table.Store.OpenIndexedRecordReader(timeline,1);
            using var auxiliary=table.Store.OpenIndexedRecordReader(timeline,2);
            Assert.True(spare.TryPrefetchPageContaining(addresses[1]));
            Assert.True(primary.TryReadIndexedRecord(addresses[0]));
            timeline.RecordEmission();
            Assert.True(auxiliary.TryReadIndexedRecord(addresses[0]));
            Assert.True(spare.TryReadIndexedRecord(addresses[1]));
            timeline.RecordEmission();
        }
        var scan=Assert.Single(scans);
        Assert.Equal("IndexedScan",scan.OperationName);
        Assert.Equal(2L,scan.GetTagItem("records.emitted"));
        Assert.Equal(2,Assert.IsType<long[]>(scan.GetTagItem("records.emission.timestamps")).Length);
        var requests=scan.Events.Where(entry=>entry.Name=="ReadRequested").OrderBy(entry=>Tag(entry,"frame")).ToArray();
        Assert.Equal(new long[]{0,1,2},requests.Select(entry=>(long)Tag(entry,"frame")!));
        Assert.Equal(new[]{false,true,false},requests.Select(entry=>(bool)Tag(entry,"read.ahead")!));
        foreach(var request in requests){
            var completion=Assert.Single(scan.Events,entry=>entry.Name=="ReadCompleted"
                &&Equals(Tag(entry,"frame"),Tag(request,"frame"))&&Equals(Tag(entry,"page"),Tag(request,"page")));
            Assert.True((long)Tag(request,"timestamp")!<=(long)Tag(completion,"timestamp")!);
        }

        static object? Tag(ActivityEvent entry,string name)=>entry.Tags.Single(tag=>tag.Key==name).Value;
    }

    [Fact]
    public void SamplesPrimaryIndexNumaWithoutAdvancingTheSnapshot(){
        using var owner=Store.CreateMemory();
        var table=owner.CreateTsavoriteHistory("numa-placement",Tuning with{IndexSize=128<<10});
        using var region=table.BeginParallel();
        using var access=region.Create();
        var key=BitConverter.GetBytes(9);
        access.AppendCommittedVersion(key,BitConverter.GetBytes(180L),1,false);
        //まだ触れていないページは配置が決まらず -1 になる。ないキーを引いて索引の全体に触れておく。
        for(var i=0;i<4096;i++){Assert.Null(access.ReadRecord(BitConverter.GetBytes(1000+i)));}
        using var snapshot=access.OpenSnapshot(1);
        Span<int> nodes=stackalloc int[4];
        var available=snapshot.TrySamplePrimaryNuma(nodes,out var sampled,out var total);
        if(OperatingSystem.IsWindows()&&Environment.Is64BitProcess&&NumaScanPlacement.AllowedWindowsProcessors()!=0){
            Assert.True(available);
            Assert.Equal(nodes.Length,sampled);
            Assert.True(total>sampled);
            Assert.Contains(nodes.ToArray(),node=>node>=0);
            Assert.All(nodes.ToArray(),node=>Assert.InRange(node,-1,63));
        }
        Assert.Equal(key,Assert.Single(snapshot.ReadBatch(2)).Key);
    }

    [Fact]
    public void CopiesPreserveValuesAndLogicalDeletionKeepsTheHistoryHead(){
        using var owner=Store.CreateMemory();var table=owner.CreateTsavoriteHistory("accounts",Tuning);
        using var region=table.BeginParallel();using var access=region.Create();var key=BitConverter.GetBytes(1);
        access.AppendCommittedVersion(key,BitConverter.GetBytes(100L),1,false);var original=access.ReadRecord(key)!.Value;
        access.AppendCommittedVersion(key,BitConverter.GetBytes(90L),2,false);
        access.AppendCommittedVersion(key,[],3,true);
        access.AppendCommittedVersion(key,BitConverter.GetBytes(200L),4,false);
        Assert.Equal(100,BitConverter.ToInt64(access.ReadVisibleRecord(key,1)!.Value.Row));
        Assert.Equal(90,BitConverter.ToInt64(access.ReadVisibleRecord(key,2)!.Value.Row));
        Assert.True(access.ReadVisibleRecord(key,3)!.Value.Deleted);
        Assert.Equal(200,BitConverter.ToInt64(access.ReadVisibleRecord(key,4)!.Value.Row));
        Assert.Equal(original.Address,access.ReadVisibleRecord(key,1)!.Value.Address);
        original.Row[0]=0;Assert.Equal(100,BitConverter.ToInt64(access.ReadRecordAtAddress(original.Address).Row));
    }

    [Fact]
    public void IndexSnapshotAtEarlierVersionKeepsRowsUpdatedOrDeletedLater(){
        using var owner=Store.CreateMemory();
        var table=owner.CreateTsavoriteHistory("visible",Tuning);
        using var region=table.BeginParallel();
        using var access=region.Create();
        access.AppendCommittedVersion([1],[10],1,false);
        access.AppendCommittedVersion([2],[20],1,false);
        const long fixedVersion=1;
        access.AppendCommittedVersion([1],[11],2,false);
        access.AppendCommittedVersion([2],[],2,true);
        access.AppendCommittedVersion([3],[30],2,false);

        using var snapshot=access.OpenSnapshot(fixedVersion);
        var first=Assert.Single(snapshot.ReadBatch(1));
        var second=Assert.Single(snapshot.ReadBatch(1));
        Assert.Empty(snapshot.ReadBatch(1));
        Assert.Equal(new byte[]{1,2},new[]{first.Key[0],second.Key[0]}.Order());
        Assert.Equal(new byte[]{10,20},new[]{first.Row[0],second.Row[0]}.Order());
        Assert.All(new[]{first,second},row=>{Assert.Equal(fixedVersion,row.CommitVersion);Assert.False(row.Deleted);});
    }

    [Fact]
    public void CollidingKeysAreSkippedWhileWalkingTheNativeHashChain(){
        using var owner=Store.CreateMemory();var table=owner.CreateTsavoriteHistory("collisions",Tuning);
        using var region=table.BeginParallel();using var access=region.Create();
        for(var key=0;key<128;key++){access.AppendCommittedVersion(BitConverter.GetBytes(key),BitConverter.GetBytes((long)key),1,false);}
        for(var key=0;key<128;key++){access.AppendCommittedVersion(BitConverter.GetBytes(key),BitConverter.GetBytes((long)key+1000),2,false);}
        for(var key=0;key<128;key++){
            var value=access.ReadVisibleRecord(BitConverter.GetBytes(key),1)!.Value;
            Assert.Equal(key,BitConverter.ToInt32(value.Key));Assert.Equal(key,BitConverter.ToInt64(value.Row));Assert.Equal(1,value.CommitVersion);
        }
        Assert.Null(access.ReadVisibleRecord(BitConverter.GetBytes(200),1));
    }

    [Fact]
    public void ReclamationRejectsLiveAccessorsAndInvalidatesOldAddressTokens(){
        using var owner=Store.CreateMemory();var table=owner.CreateTsavoriteHistory("generation",Tuning);HistoryAddress old;
        using(var access=table.Create()){
            access.AppendCommittedVersion(BitConverter.GetBytes(1),BitConverter.GetBytes(100L),1,false);old=access.ReadRecord(BitConverter.GetBytes(1))!.Value.Address;
            Assert.Throws<InvalidOperationException>(()=>table.Reclaim());
        }
        table.Reclaim();using var current=table.Create();
        Assert.Throws<InvalidOperationException>(()=>current.ReadRecordAtAddress(old));
        Assert.Equal(100,BitConverter.ToInt64(current.ReadRecord(BitConverter.GetBytes(1))!.Value.Row));
    }

    [Fact]
    public async Task SnapshotBatchesProtectStructureWithoutRetainingANativeEpochAcrossAwait(){
        using var owner=Store.CreateMemory();var table=owner.CreateTsavoriteHistory("batches",Tuning);
        using var region=table.BeginParallel();using var access=region.Create();
        for(var key=0;key<128;key++){access.AppendCommittedVersion(BitConverter.GetBytes(key),BitConverter.GetBytes((long)key),1,false);}
        using var snapshot=access.OpenSnapshot(1);var rows=new List<HistoryRecord>();rows.AddRange(snapshot.ReadBatch(16));
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var update=Task.Run(()=>{using var writer=region.Create();started.SetResult();for(var key=0;key<128;key++){writer.AppendCommittedVersion(BitConverter.GetBytes(key),BitConverter.GetBytes((long)key+1000),2,false);}});
        try{
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));Assert.False(update.IsCompleted);
            while(true){var batch=snapshot.ReadBatch(16);if(batch.Count==0){break;}rows.AddRange(batch);}
        }finally{snapshot.Dispose();await update.WaitAsync(TimeSpan.FromSeconds(5));}
        Assert.Equal(128,rows.Count);Assert.Equal(128,rows.Select(static row=>BitConverter.ToInt32(row.Key)).Distinct().Count());
        Assert.All(rows,static row=>Assert.Equal(BitConverter.ToInt32(row.Key),BitConverter.ToInt64(row.Row)));
        using var after=region.Create();var sum=new Sum();after.IterateRecords(ref sum,1);Assert.Equal(128,sum.Count);Assert.Equal(8128,sum.Value);
    }

    [Fact]
    public void DiskSnapshotBatchesReturnEachVisibleRecordOnceAcrossOldVersionsAndDeletions(){
        const int count=517;
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,Guid.NewGuid().ToString("N"));
        using var owner=Store.Open(root);
        var table=owner.CreateTsavoriteHistory("disk-batches",Tuning);
        using var region=table.BeginParallel();
        using var access=region.Create();
        for(var key=0;key<count;key++){
            access.AppendCommittedVersion(BitConverter.GetBytes(key),BitConverter.GetBytes((long)key),1,false);
        }
        for(var key=0;key<count;key+=2){
            if(key%4==0){
                access.AppendCommittedVersion(BitConverter.GetBytes(key),[],2,true);
            }else{
                access.AppendCommittedVersion(BitConverter.GetBytes(key),BitConverter.GetBytes((long)key+count),2,false);
            }
        }
        access.AppendCommittedVersion(BitConverter.GetBytes(count),BitConverter.GetBytes((long)count),2,false);
        table.Store.Log.FlushAndEvict(true);

        using var snapshot=access.OpenSnapshot(1);
        var keys=new global::System.Collections.Generic.HashSet<int>();
        while(true){
            var rows=snapshot.ReadBatch(17);
            if(rows.Count==0){break;}
            Assert.InRange(rows.Count,1,17);
            foreach(var row in rows){
                var key=BitConverter.ToInt32(row.Key);
                Assert.InRange(key,0,count-1);
                Assert.True(keys.Add(key));
                Assert.False(row.Deleted);
                Assert.Equal(1,row.CommitVersion);
                Assert.Equal(key,BitConverter.ToInt64(row.Row));
            }
        }
        Assert.Equal(count,keys.Count);
        Assert.Empty(snapshot.ReadBatch(17));
    }

    [Fact]
    public void DiskSnapshotStreamsMoreDataThanFitsInTheStoreMemoryLimit(){
        const int count=4096;
        const int memoryBytes=10*1024*1024;
        const int batchSize=7;
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,Guid.NewGuid().ToString("N"));
        using var owner=Store.Open(root,new StoreLimits{MemoryBytes=memoryBytes});
        var table=owner.CreateTsavoriteHistory("bounded-snapshot",Tuning with{IndexSize=256*1024,LogMemorySize=64*1024});
        using var region=table.BeginParallel();
        using var access=region.Create();
        var payload=new byte[3072];
        for(var key=0;key<count;key++){
            BitConverter.TryWriteBytes(payload,key);
            access.AppendCommittedVersion(BitConverter.GetBytes(key),payload,1,false);
        }
        var log=table.Store.Log;
        log.FlushAndEvict(true);
        Assert.Equal(log.TailAddress,log.HeadAddress);
        Assert.True(log.TailAddress-log.BeginAddress>memoryBytes);

        using var snapshot=access.OpenSnapshot(1);
        var seen=new System.Collections.BitArray(count);
        var total=0;
        while(true){
            var rows=snapshot.ReadBatch(batchSize);
            if(rows.Count==0){break;}
            Assert.InRange(rows.Count,1,batchSize);
            foreach(var row in rows){
                var key=BitConverter.ToInt32(row.Key);
                Assert.InRange(key,0,count-1);
                Assert.False(seen[key]);
                Assert.Equal(key,BitConverter.ToInt32(row.Row));
                Assert.Equal(payload.Length,row.Row.Length);
                seen[key]=true;
                total++;
            }
        }
        Assert.Equal(count,total);
        Assert.InRange(owner.Budget.PeakMemoryBytes,1,memoryBytes);
    }

    [Fact]
    public void DiskReadsReopenWithTheSameFormatAndRejectOrdinaryOrDifferentSchemaProfiles(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,Guid.NewGuid().ToString("N"));
        using(var owner=Store.Open(root)){
            var table=owner.CreateTsavoriteHistory("disk",Tuning,"accounts-codec");
            using(var access=table.Create()){
                for(var version=1;version<=8;version++){access.AppendCommittedVersion(BitConverter.GetBytes(1),BitConverter.GetBytes((long)version),version,false);}
                table.Store.Log.FlushAndEvict(true);
                Assert.Equal(2,BitConverter.ToInt64(access.ReadVisibleRecord(BitConverter.GetBytes(1),2)!.Value.Row));
                access.AppendCommittedVersion(BitConverter.GetBytes(1),[],9,true);
            }
            table.Reclaim();owner.Save();Assert.Equal(9,table.MaximumCommittedVersion);
            using var empty=table.Create();Assert.Null(empty.ReadRecord(BitConverter.GetBytes(1)));
        }
        using(var owner=Store.Open(root)){
            Assert.Throws<InvalidDataException>(()=>owner.CreateTsavorite<int,long>("disk",Tuning));
            Assert.Throws<InvalidDataException>(()=>owner.CreateTsavoriteHistory("disk",Tuning,"different-codec"));
            var table=owner.CreateTsavoriteHistory("disk",Tuning,"accounts-codec");Assert.Equal(9,table.MaximumCommittedVersion);
            using var access=table.Create();Assert.Null(access.ReadRecord(BitConverter.GetBytes(1)));
        }
    }

    private struct Sum:IHistoryStrategy<Sum>{
        internal int Count;internal long Value;
        public static bool Invoke(ref Sum self,ReadOnlySpan<byte> key,ReadOnlySpan<byte> row,long version,bool deleted){if(!deleted){self.Count++;self.Value+=BitConverter.ToInt64(row);}return true;}
    }
    [Fact]
    public void AFixedMemoryRingRejectsAppendBeforeOverwritingRetainedHistory(){
        using var owner=Store.CreateMemory();var table=owner.CreateTsavoriteHistory("fixed-ring",Tuning with{Growth=new Seamless.Execution.Growth.Policy<Seamless.Execution.Growth.Fixed>()});
        using var region=table.BeginParallel();using var access=region.Create();var key=BitConverter.GetBytes(1);
        access.AppendCommittedVersion(key,BitConverter.GetBytes(100L),1,false);var original=access.ReadRecord(key)!.Value;var rejected=false;
        for(var version=2;version<=5000;version++){
            try{access.AppendCommittedVersion(key,BitConverter.GetBytes((long)version),version,false);}
            catch(ResourceLimitException){rejected=true;break;}
        }
        Assert.True(rejected);var retained=access.ReadVisibleRecord(key,1)!.Value;
        Assert.Equal(100,BitConverter.ToInt64(retained.Row));Assert.Equal(original.Address,retained.Address);
    }
}
