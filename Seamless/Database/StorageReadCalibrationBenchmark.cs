using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Seamless.Collections;
using Seamless.Execution;
using global::Tsavorite.core;

namespace Seamless.Database;

/// <summary>費用モデルの基礎値として、既存の直接読取経路で順次・ランダム読取を計測する。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class StorageReadCalibrationBenchmark{
    private const int PageBytes=4096;
    private const int LargeRequestBytes=65536;
    private const int Requests=1024;
    private const int SteadyPairs=6;
    private const int Seed=7417;

    public sealed record Result(int SchemaVersion,Guid ComparisonId,DateTimeOffset StartedAt,DateTimeOffset FinishedAt,
        string Measurement,string RuntimeIdentity,Guid BenchmarkModuleId,string ProbeDirectory,string[]? PhysicalDeviceIds,
        string OperatingSystem,string Architecture,int LogicalProcessors,long FileBytes,int QueueDepth,int Seed,
        string FileCache,string DeviceCache,Trial[] Trials,UnitCost[] SteadyCosts){
        public string? DeviceType{get;init;}
        public uint? DeviceSectorBytes{get;init;}
        public string? IssueSchedule{get;init;}
    }

    public sealed record Trial(Guid ExecutionId,int Pair,StorageAccessPattern Pattern,int RequestBytes,
        long ReadRequests,long ReadBytes,double ElapsedMilliseconds,double IoCallMilliseconds,
        double MedianIoCallMilliseconds,double P95IoCallMilliseconds,double BytesPerSecond){
        public int RequestedQueueDepth{get;init;}=1;
        public int PeakInFlight{get;init;}=1;
    }

    public sealed record UnitCost(StorageAccessPattern Pattern,int RequestBytes,int SteadyTrials,
        double MedianIoCallMillisecondsPerRequest,double MinimumIoCallMillisecondsPerRequest,double MaximumIoCallMillisecondsPerRequest,
        double MedianBytesPerSecond){
        public int RequestedQueueDepth{get;init;}=1;
        public int MinimumPeakInFlight{get;init;}=1;
        public int MaximumPeakInFlight{get;init;}=1;
    }

    public static Result Measure(string directory,CancellationToken cancellation=default)=>MeasureCore(directory,false,cancellation);

    /// <summary>通常のファイル保存テーブルと同じTsavoriteのログデバイスを計測する。</summary>
    public static Result MeasureTsavorite(string directory,CancellationToken cancellation=default)=>MeasureCore(directory,true,cancellation);

    private static Result MeasureCore(string directory,bool tsavorite,CancellationToken cancellation){
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if(!OperatingSystem.IsWindows()){
            throw new PlatformNotSupportedException("The OS file cache bypass is available on Windows.");
        }
        var full=Path.GetFullPath(directory);
        if(!Directory.Exists(full)){throw new DirectoryNotFoundException("The storage benchmark requires an existing scratch directory.");}
        cancellation.ThrowIfCancellationRequested();
        var disks=PhysicalDiskIdentity.Resolve(full,stable:true)?.Order(StringComparer.Ordinal).ToArray();
        var started=DateTimeOffset.UtcNow;
        var comparisonId=Guid.NewGuid();
        var path=Path.Combine(full,"seamless-storage-calibration-"+comparisonId.ToString("N")+".bin");
        var fileBytes=LargeRequestBytes*Requests;
        var tagBytes=tsavorite?512:PageBytes;
        var expectedTags=new ulong[fileBytes/tagBytes];
        var buffer=new byte[LargeRequestBytes];
        var data=new Random(Seed);
        var offsets=Enumerable.Range(0,Requests).ToArray();
        var randomOffsets=new int[Requests];
        var ioTicks=new long[Requests];
        var trials=new List<Trial>();
        string? deviceType=null;
        uint? sectorBytes=null;
        var ownFile=false;
        try{
            using(var writer=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,LargeRequestBytes,FileOptions.SequentialScan)){
                ownFile=true;
                for(var offset=0;offset<fileBytes;offset+=buffer.Length){
                    cancellation.ThrowIfCancellationRequested();
                    data.NextBytes(buffer);
                    for(var page=0;page<buffer.Length;page+=tagBytes){
                        expectedTags[(offset+page)/tagBytes]=Tag(buffer.AsSpan(page,tagBytes));
                    }
                    writer.Write(buffer);
                }
                writer.Flush(flushToDisk:true);
            }
            if(tsavorite){
                using var device=Devices.CreateLogDevice(path,readOnly:true);
                if(device is not LocalStorageDevice||device.SectorSize==0||512%device.SectorSize!=0){
                    throw new NotSupportedException("The default Tsavorite device does not support aligned native 512-byte reads.");
                }
                deviceType=device.GetType().Name;
                sectorBytes=device.SectorSize;
                device.Initialize(-1,omitSegmentIdFromFilename:true);
                using var reader=new TsavoriteBatchReader(device);
                RunSeries([512,1024,PageBytes],2,(requestBytes,depth,pair,pattern,blocks,startOffset)=>
                    RunTsavorite(reader,requestBytes,depth,pair,pattern,blocks,startOffset));
            }else{
                var tuning=new StorageTuning(FileAccess.Read,StorageAccessPattern.Auto,StorageBufferingMode.Unbuffered,
                    StorageBufferSizeStrategy.Explicit,LargeRequestBytes);
                using var stream=new NativeUnbufferedStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,tuning);
                RunSeries([PageBytes,LargeRequestBytes],1,(requestBytes,_,pair,pattern,blocks,startOffset)=>
                    RunPersisted(stream,requestBytes,pair,pattern,blocks,startOffset));
            }
            var costs=trials.Where(trial=>trial.Pair>0).GroupBy(trial=>(trial.Pattern,trial.RequestBytes,trial.RequestedQueueDepth)).Select(group=>{
                var io=group.Select(trial=>trial.IoCallMilliseconds/trial.ReadRequests).Order().ToArray();
                var rates=group.Select(trial=>trial.BytesPerSecond).Order().ToArray();
                return new UnitCost(group.Key.Pattern,group.Key.RequestBytes,io.Length,Median(io),io[0],io[^1],Median(rates)){
                    RequestedQueueDepth=group.Key.RequestedQueueDepth,MinimumPeakInFlight=group.Min(trial=>trial.PeakInFlight),
                    MaximumPeakInFlight=group.Max(trial=>trial.PeakInFlight)
                };
            }).ToArray();
            return new(1,comparisonId,started,DateTimeOffset.UtcNow,tsavorite?"TsavoriteDefaultNativeRead":"PersistedUnbufferedRead",
                ProfileEvidence.Current.LibraryVersion,typeof(StorageReadCalibrationBenchmark).Module.ModuleVersionId,full,disks,
                RuntimeInformation.OSDescription,RuntimeInformation.ProcessArchitecture.ToString(),Environment.ProcessorCount,
                fileBytes,tsavorite?2:1,Seed,"Bypassed","Unknown",trials.ToArray(),costs){
                    DeviceType=deviceType,DeviceSectorBytes=sectorBytes,IssueSchedule=tsavorite?"WaitForBatch":"Blocking"
                };
        }finally{
            if(ownFile){File.Delete(path);}
        }

        void RunSeries(int[] sizes,int maxDepth,Action<int,int,int,StorageAccessPattern,int[],int> read){
            var order=new Random(Seed+1);
            foreach(var requestBytes in sizes){
                for(var pair=0;pair<=SteadyPairs;pair++){
                    var windowBytes=requestBytes*Requests;
                    var startOffset=(pair%(fileBytes/windowBytes))*windowBytes;
                    offsets.CopyTo(randomOffsets,0);
                    order.Shuffle(randomOffsets.AsSpan());
                    for(var step=0;step<maxDepth;step++){
                        var depth=pair%2==0?1+step:maxDepth-step;
                        if(pair%2==1){
                            read(requestBytes,depth,pair,StorageAccessPattern.Random,randomOffsets,startOffset);
                            read(requestBytes,depth,pair,StorageAccessPattern.Sequential,offsets,startOffset);
                        }else{
                            read(requestBytes,depth,pair,StorageAccessPattern.Sequential,offsets,startOffset);
                            read(requestBytes,depth,pair,StorageAccessPattern.Random,randomOffsets,startOffset);
                        }
                    }
                }
            }
        }

        void RunPersisted(NativeUnbufferedStream stream,int requestBytes,int pair,StorageAccessPattern pattern,int[] blocks,int startOffset){
            var counters=new WorkKeyComparisonCounters();
            var previous=WorkKeyComparison.Counters;
            long start=0,end=0;
            try{
                WorkKeyComparison.Counters=counters;
                start=Stopwatch.GetTimestamp();
                for(var index=0;index<blocks.Length;index++){
                    cancellation.ThrowIfCancellationRequested();
                    var offset=startOffset+blocks[index]*requestBytes;
                    var before=counters.DirectReadTicks;
                    if(stream.ReadAt(offset,buffer.AsSpan(0,requestBytes))!=requestBytes){
                        throw new InvalidDataException("The storage benchmark returned a short read.");
                    }
                    ioTicks[index]=counters.DirectReadTicks-before;
                    Verify(buffer.AsSpan(0,requestBytes),offset);
                }
                end=Stopwatch.GetTimestamp();
            }finally{
                WorkKeyComparison.Counters=previous;
            }
            if(counters.DirectReadRequests!=blocks.Length||counters.DirectReadBytes!=(long)blocks.Length*requestBytes){
                throw new NotSupportedException("The requested storage block size does not match the direct I/O alignment.");
            }
            Record(requestBytes,1,1,pair,pattern,counters.DirectReadBytes,Stopwatch.GetElapsedTime(start,end));
        }

        void RunTsavorite(TsavoriteBatchReader reader,int requestBytes,int depth,int pair,StorageAccessPattern pattern,int[] blocks,int startOffset){
            reader.ResetPeak();
            long bytes=0;
            var start=Stopwatch.GetTimestamp();
            for(var index=0;index<blocks.Length;index+=depth){
                cancellation.ThrowIfCancellationRequested();
                var issued=0;
                try{
                    for(;issued<depth;issued++){
                        reader.Issue(issued,startOffset+blocks[index+issued]*requestBytes,requestBytes);
                    }
                }finally{
                    // 取消や発行失敗時も、完了通知が済むまで読み込み先を返さない。
                    for(var slot=0;slot<issued;slot++){reader.Wait(slot);}
                }
                for(var slot=0;slot<issued;slot++){
                    var completed=reader.GetCompleted(slot,requestBytes);
                    ioTicks[index+slot]=completed.Ticks;
                    bytes+=completed.Bytes;
                    Verify(reader.Buffer(slot,requestBytes),startOffset+blocks[index+slot]*requestBytes);
                }
            }
            Record(requestBytes,depth,reader.Peak,pair,pattern,bytes,Stopwatch.GetElapsedTime(start));
        }

        void Verify(ReadOnlySpan<byte> content,int offset){
            for(var page=0;page<content.Length;page+=tagBytes){
                if(Tag(content.Slice(page,tagBytes))!=expectedTags[(offset+page)/tagBytes]){
                    throw new InvalidDataException("Sequential and random storage reads did not return the prepared data.");
                }
            }
        }

        void Record(int requestBytes,int depth,int peak,int pair,StorageAccessPattern pattern,long bytes,TimeSpan elapsed){
            var ticks=ioTicks.Sum();
            if(elapsed<=TimeSpan.Zero||ticks<=0){throw new InvalidOperationException("The direct read time is unavailable.");}
            Array.Sort(ioTicks);
            var medianTicks=(ioTicks[(ioTicks.Length-1)/2]+ioTicks[ioTicks.Length/2])/2.0;
            var p95Ticks=ioTicks[(ioTicks.Length*95+99)/100-1];
            trials.Add(new(Guid.NewGuid(),pair,pattern,requestBytes,Requests,bytes,elapsed.TotalMilliseconds,Milliseconds(ticks),
                Milliseconds(medianTicks),Milliseconds(p95Ticks),bytes/elapsed.TotalSeconds){RequestedQueueDepth=depth,PeakInFlight=peak});
        }
    }

    private static ulong Tag(ReadOnlySpan<byte> page)=>
        BinaryPrimitives.ReadUInt64LittleEndian(page)^BinaryPrimitives.ReadUInt64LittleEndian(page[^sizeof(ulong)..]);

    private static double Milliseconds(double ticks)=>ticks*1000/Stopwatch.Frequency;
    private static double Median(double[] sorted)=>(sorted[(sorted.Length-1)/2]+sorted[sorted.Length/2])/2;

    private sealed unsafe class TsavoriteBatchReader:IDisposable{
        private readonly IDevice device;
        private readonly Slot[] slots;
        private readonly byte* buffer;
        private int pending;
        private int peak;

        internal TsavoriteBatchReader(IDevice device){
            this.device=device;
            this.slots=[new(this),new(this)];
            // 512 Bの読取でも、渡すメモリの先頭はファイルの物理整列に合わせる。
            this.buffer=(byte*)NativeMemory.AlignedAlloc(2*PageBytes,PageBytes);
            if(this.buffer is null){throw new OutOfMemoryException();}
        }

        internal int Peak=>Volatile.Read(ref this.peak);
        internal void ResetPeak()=>Volatile.Write(ref this.peak,0);
        internal void Issue(int index,int offset,int length){
            var slot=this.slots[index];
            slot.Started=Stopwatch.GetTimestamp();
            var outstanding=Interlocked.Increment(ref this.pending);
            if(outstanding>this.Peak){Volatile.Write(ref this.peak,outstanding);}
            try{
                this.device.ReadAsync((ulong)offset,(IntPtr)(this.buffer+index*PageBytes),(uint)length,Complete,slot);
            }catch{
                Interlocked.Decrement(ref this.pending);
                throw;
            }
        }

        internal void Wait(int index)=>this.slots[index].Ready.Wait();

        internal (long Ticks,uint Bytes) GetCompleted(int index,int expectedBytes){
            var slot=this.slots[index];
            if(slot.Error!=0||slot.Exception is not null){throw new IOException($"Tsavorite read failed ({slot.Error}).",slot.Exception);}
            if(slot.Bytes!=expectedBytes){throw new InvalidDataException("The Tsavorite device reported a short read.");}
            return (slot.CompletedTicks,slot.Bytes);
        }

        internal ReadOnlySpan<byte> Buffer(int index,int length)=>new(this.buffer+index*PageBytes,length);

        public void Dispose(){
            NativeMemory.AlignedFree(this.buffer);
            foreach(var slot in this.slots){slot.Ready.Dispose();}
        }

        private static void Complete(uint error,uint bytes,object context,Exception exception){
            var slot=(Slot)context;
            slot.CompletedTicks=Stopwatch.GetTimestamp()-slot.Started;
            slot.Error=error;
            slot.Bytes=bytes;
            slot.Exception=exception;
            Interlocked.Decrement(ref slot.Owner.pending);
            slot.Ready.Release();
        }

        private sealed class Slot(TsavoriteBatchReader owner){
            internal readonly TsavoriteBatchReader Owner=owner;
            internal readonly SemaphoreSlim Ready=new(0,1);
            internal long Started,CompletedTicks;
            internal uint Error,Bytes;
            internal Exception? Exception;
        }
    }
}
