using System.Diagnostics;
using Seamless.Collections.Tsavorite;

using Tsavorite.core;

namespace Test.Seamless.Integrate;

public abstract class HashSetStorageBoundaryTests<TKey>(ITestOutputHelper output)
    where TKey : IEquatable<TKey> {
    private const int DataSize = 96;
    private readonly ITestOutputHelper output = output;

    protected abstract string TestClassName { get; }
    protected abstract TKey MakeKey(int i);
    protected abstract HashSetStore<TKey> CreateStore(IDevice logDevice,IDevice objDevice,string? checkpointDir = null,bool recovery = false,Guid token = default);

    private string TestDir(string methodName) =>
        TestPath.Directory(this.TestClassName,methodName);

    [Fact]
    public void FlushAndEvict後も検索が正しい() {
        var storeDir = this.TestDir(nameof(this.FlushAndEvict後も検索が正しい));
        Directory.CreateDirectory(storeDir);

        try {
            using var logDevice = global::Tsavorite.core.Devices.CreateLogDevice(Path.Combine(storeDir,"log"),deleteOnClose: false);
            using var objDevice = global::Tsavorite.core.Devices.CreateLogDevice(Path.Combine(storeDir,"obj"),deleteOnClose: false);
            using var store = this.CreateStore(logDevice,objDevice);
            using var set = store.Create();

            for(var i = 0;i<DataSize;i++) {
                Assert.True(set.Add(this.MakeKey(i)));
            }

            this.AssertContainsAll(set,DataSize);
            store.Store.Log.FlushAndEvict(wait: true);
            set.Refresh();

            this.AssertContainsAll(set,DataSize);
            this.output.WriteLine($"Verified {DataSize} hash set keys across storage flush/evict.");
        } finally {
            try { Directory.Delete(storeDir,true); } catch { }
        }
    }

    [Fact]
    public void DoubleBufferedScanReportsRealStorageReads() {
        var storeDir = this.TestDir(nameof(this.DoubleBufferedScanReportsRealStorageReads));
        Directory.CreateDirectory(storeDir);
        try {
            using var logDevice = global::Tsavorite.core.Devices.CreateLogDevice(Path.Combine(storeDir,"log"),deleteOnClose: false);
            using var objDevice = global::Tsavorite.core.Devices.CreateLogDevice(Path.Combine(storeDir,"obj"),deleteOnClose: false);
            using var store = this.CreateStore(logDevice,objDevice);
            using var set = store.Create();
            for(var i = 0;i<DataSize;i++) {
                Assert.True(set.Add(this.MakeKey(i)));
            }
            var log = store.Store.Log;
            log.FlushAndEvict(wait: true);
            Assert.True(log.HeadAddress > log.BeginAddress);

            using var parent = new Activity(nameof(this.DoubleBufferedScanReportsRealStorageReads)).SetIdFormat(ActivityIdFormat.W3C).Start();
            var scans = new List<Activity>();
            using var listener = new ActivityListener {
                ShouldListenTo = static source => source.Name == "Tsavorite.ScanPageTimeline",
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                    options.Parent == parent.Context ? ActivitySamplingResult.AllData : ActivitySamplingResult.None,
                ActivityStopped = scans.Add
            };
            ActivitySource.AddActivityListener(listener);
            var rows = 0;
            using(var iterator = log.Scan(log.BeginAddress,log.TailAddress,DiskScanBufferingMode.DoublePageBuffering)) {
                while(iterator.GetNext()) {
                    ++rows;
                }
            }
            Assert.Equal(DataSize,rows);
            var scan = Assert.Single(scans);
            Assert.Equal(0L,scan.GetTagItem("events.dropped"));
            var entries = scan.Events.ToArray();
            var requests = entries.Where(static entry => entry.Name == "ReadRequested").ToArray();
            Assert.NotEmpty(requests);
            foreach(var request in requests) {
                var page = ReadTag(request,"page");
                var frame = ReadTag(request,"frame");
                Assert.Equal(page % 2,frame);
                Assert.IsType<bool>(request.Tags.Single(tag => tag.Key == "read.ahead").Value);
                var completed = Assert.Single(entries,entry => entry.Name == "ReadCompleted" && ReadTag(entry,"page") == page);
                Assert.Equal(frame,ReadTag(completed,"frame"));
                Assert.True(ReadTag(request,"timestamp") <= ReadTag(completed,"timestamp"));
            }
            Assert.Contains(entries,static entry => entry.Name is "DemandReady" or "DemandPending");
            Assert.All(entries.Where(static entry => entry.Name == "WaitCompleted"),static wait =>
                Assert.True(ReadTag(wait,"timestamp") <= ReadTag(wait,"end.timestamp")));
        } finally {
            try { Directory.Delete(storeDir,true); } catch { }
        }
    }

    private static long ReadTag(ActivityEvent entry,string name) => (long)entry.Tags.Single(tag => tag.Key == name).Value!;

    [Theory]
    [InlineData(null,"ReadCompleted","WaitCompleted")]
    [InlineData("prefetch","ReadCompleted","WaitCompleted")]
    [InlineData("error","ReadFailed","WaitCancelled")]
    [InlineData("cancel","ReadCancelled","WaitCancelled")]
    public async Task DoubleBufferedScanReportsConsumerWait(string? failure,string readOutcome,string waitOutcome) {
        var storeDir = this.TestDir(nameof(this.DoubleBufferedScanReportsConsumerWait)+(failure??"success"));
        Directory.CreateDirectory(storeDir);
        var timeout = TimeSpan.FromSeconds(15);
        try {
            using var logDevice = new HoldFirstReadDevice(global::Tsavorite.core.Devices.CreateLogDevice(Path.Combine(storeDir,"log")));
            using var objDevice = global::Tsavorite.core.Devices.CreateLogDevice(Path.Combine(storeDir,"obj"));
            using var store = this.CreateStore(logDevice,objDevice);
            using var set = store.Create();
            var prefetch = failure=="prefetch";
            var expectedRows = prefetch ? DataSize : 1;
            for(var index = 0;index<expectedRows;index++) {
                Assert.True(set.Add(this.MakeKey(index)));
            }
            var log = store.Store.Log;
            log.FlushAndEvict(wait: true);
            Assert.True(log.HeadAddress > log.BeginAddress);
            logDevice.Armed = true;

            using var parent = new Activity(nameof(this.DoubleBufferedScanReportsConsumerWait)).SetIdFormat(ActivityIdFormat.W3C).Start();
            var scan = new TaskCompletionSource<Activity>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var listener = new ActivityListener {
                ShouldListenTo = static source => source.Name == "Tsavorite.ScanPageTimeline",
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                    options.Parent == parent.Context ? ActivitySamplingResult.AllData : ActivitySamplingResult.None,
                ActivityStopped = activity => scan.TrySetResult(activity)
            };
            ActivitySource.AddActivityListener(listener);
            var stopped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var consumer = new Thread(() => {
                Exception? observed = null;
                try {
                    using var iterator = log.Scan(log.BeginAddress,log.TailAddress,DiskScanBufferingMode.DoublePageBuffering);
                    var rows = 0;
                    while(iterator.GetNext()) {
                        ++rows;
                    }
                    Assert.Equal(expectedRows,rows);
                } catch(Exception error) {
                    observed = error;
                }
                stopped.TrySetResult(observed);
            }) { IsBackground = true };

            consumer.Start();
            var release = await logDevice.Pending.Task.WaitAsync(timeout);
            bool blocked;
            try {
                blocked = SpinWait.SpinUntil(
                    () => consumer.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin)||stopped.Task.IsCompleted,
                    timeout);
                if(prefetch) {
                    await logDevice.FollowingRead.Task.WaitAsync(timeout);
                }
            } finally {
                release(failure switch {
                    "error" => new IOException("test read failure"),
                    "cancel" => new OperationCanceledException("test read cancellation"),
                    _ => null
                });
            }
            var observedError = await stopped.Task.WaitAsync(timeout);
            Assert.True(blocked);
            if(failure is null||prefetch) {
                Assert.Null(observedError);
            } else {
                Assert.IsAssignableFrom<OperationCanceledException>(observedError);
            }
            var events = (await scan.Task.WaitAsync(timeout)).Events.ToArray();
            var requested = events.First(static entry => entry.Name == "ReadRequested");
            var firstPage = ReadTag(requested,"page");
            var demand = Assert.Single(events,entry => entry.Name == "DemandPending"&&ReadTag(entry,"page")==firstPage);
            var read = Assert.Single(events,entry => entry.Name == readOutcome&&ReadTag(entry,"page")==firstPage);
            var wait = Assert.Single(events,entry => entry.Name == waitOutcome&&ReadTag(entry,"page")==firstPage);
            Assert.True(ReadTag(requested,"timestamp")<=ReadTag(demand,"timestamp"));
            Assert.True(ReadTag(demand,"timestamp")<=ReadTag(wait,"timestamp"));
            Assert.True(ReadTag(wait,"timestamp")<ReadTag(read,"timestamp"));
            Assert.True(ReadTag(read,"timestamp")<=ReadTag(wait,"end.timestamp"));
            if(prefetch) {
                var ahead = Assert.Single(events,entry => entry.Name == "ReadRequested"&&ReadTag(entry,"page")==firstPage+1);
                Assert.True(Assert.IsType<bool>(ahead.Tags.Single(tag => tag.Key == "read.ahead").Value));
                var ready = Assert.Single(events,entry => entry.Name == "DemandReady"&&ReadTag(entry,"page")==firstPage+1);
                var completed = Assert.Single(events,entry => entry.Name == "ReadCompleted"&&ReadTag(entry,"page")==firstPage+1);
                Assert.True(ReadTag(completed,"timestamp")<ReadTag(ready,"timestamp"));
                Assert.DoesNotContain(events,entry => entry.Name.StartsWith("Wait",StringComparison.Ordinal)&&ReadTag(entry,"page")==firstPage+1);
            }
        } finally {
            try { Directory.Delete(storeDir,true); } catch { }
        }
    }

    private sealed class HoldFirstReadDevice(IDevice inner):StorageDeviceBase(inner.FileName,inner.SectorSize,inner.Capacity) {
        private int held;
        internal bool Armed { get; set; }
        internal TaskCompletionSource<Action<Exception?>> Pending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource FollowingRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void Initialize(long segmentSize,LightEpoch epoch = null!,bool omitSegmentIdFromFilename = false) {
            base.Initialize(segmentSize,epoch,omitSegmentIdFromFilename);
            inner.Initialize(segmentSize,epoch,omitSegmentIdFromFilename);
        }
        public override void ReadAsync(int segmentId,ulong sourceAddress,IntPtr destinationAddress,uint readLength,DeviceIOCompletionCallback callback,object context) {
            if(!this.Armed) {
                inner.ReadAsync(segmentId,sourceAddress,destinationAddress,readLength,callback,context);
                return;
            }
            if(Interlocked.Exchange(ref this.held,1)==0) {
                this.Pending.TrySetResult(failure => {
                    if(failure is not null) {
                        callback(1,0,context,failure);
                    } else {
                        inner.ReadAsync(segmentId,sourceAddress,destinationAddress,readLength,callback,context);
                    }
                });
                return;
            }
            inner.ReadAsync(segmentId,sourceAddress,destinationAddress,readLength,(error,bytes,state,exception) => {
                callback(error,bytes,state,exception);
                this.FollowingRead.TrySetResult();
            },context);
        }
        public override void WriteAsync(IntPtr sourceAddress,int segmentId,ulong destinationAddress,uint numBytesToWrite,DeviceIOCompletionCallback callback,object context) =>
            inner.WriteAsync(sourceAddress,segmentId,destinationAddress,numBytesToWrite,callback,context);
        public override void RemoveSegmentAsync(int segment,AsyncCallback callback,IAsyncResult result) => inner.RemoveSegmentAsync(segment,callback,result);
        public override bool TryComplete() => inner.TryComplete();
        public override void Dispose() => inner.Dispose();
    }

    [Fact]
    public void Checkpoint復元後も検索が正しい() {
        var storeDir     = this.TestDir(nameof(this.Checkpoint復元後も検索が正しい));
        var checkpointDir= Path.Combine(storeDir,"checkpoint");
        Directory.CreateDirectory(storeDir);
        Directory.CreateDirectory(checkpointDir);

        Guid token;
        using(var logDevice = global::Tsavorite.core.Devices.CreateLogDevice(Path.Combine(storeDir,"log"),deleteOnClose: false))
        using(var objDevice = global::Tsavorite.core.Devices.CreateLogDevice(Path.Combine(storeDir,"obj"),deleteOnClose: false))
        using(var store = this.CreateStore(logDevice,objDevice,checkpointDir))
        using(var set = store.Create()) {
            for(var i = 0;i<DataSize;i++) {
                set.Add(this.MakeKey(i));
            }

            store.Store.Log.FlushAndEvict(wait: true);
            token=store.Save();
        }

        using(var logDevice = global::Tsavorite.core.Devices.CreateLogDevice(Path.Combine(storeDir,"log"),deleteOnClose: false))
        using(var objDevice = global::Tsavorite.core.Devices.CreateLogDevice(Path.Combine(storeDir,"obj"),deleteOnClose: false))
        using(var store = this.CreateStore(logDevice,objDevice,checkpointDir,recovery: true,token: token)) {
            store.Load(token);
            using var set = store.Create();
            this.AssertContainsAll(set,DataSize);
        }

        this.output.WriteLine($"Verified {DataSize} hash set keys after checkpoint restore.");
        try { Directory.Delete(storeDir,true); } catch { }
    }

    private void AssertContainsAll(IHashSet<TKey> set,int count) {
        Assert.Equal(count,set.Count);
        for(var i = 0;i<count;i++) {
            Assert.True(set.Contains(this.MakeKey(i)),$"Key {this.MakeKey(i)} was not found.");
        }
    }

}

[Collection("IntegrateTests")]
public sealed class HashSet(ITestOutputHelper output):HashSetStorageBoundaryTests<string>(output) {
    protected override string TestClassName => "Test.Seamless.Integrate.HashSet";
    protected override string MakeKey(int i) => $"hashset_key_{i:D6}_"+new string('a',50);

    protected override HashSetStore<string> CreateStore(IDevice logDevice,IDevice objDevice,string? checkpointDir = null,bool recovery = false,Guid token = default) {
        var factory = Store.Create(CheckpointDir: checkpointDir);

        if(recovery) {
            factory=factory.WithRecoveryIndexSize(token,64);
        }

        return factory.Create<string>(logDevice,objDevice,new global::Seamless.Collections.Serializers.MemoryPack());
    }
}

