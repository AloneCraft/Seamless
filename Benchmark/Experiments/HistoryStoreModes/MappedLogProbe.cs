using System.Diagnostics;
using System.Collections.Concurrent;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Seamless.Collections;
using Seamless.Collections.Serializers;
using Tsavorite.core;
namespace HistoryStoreModes;
internal static class MappedLogProbe{
    private const int SegmentBytes=1<<20;
    private const int Rows=96_000;
    private const int LookupCount=2_048;
    private const int Rounds=3;
    [StructLayout(LayoutKind.Sequential)]
    private struct ProbeRow:IRecord<int>{
        public int Id;
        public long Value,Padding1,Padding2,Padding3;
        public int Key{readonly get=>this.Id;init=>this.Id=value;}
    }
    internal static void Run(string root,string report){
        Directory.CreateDirectory(root);
        if(Directory.EnumerateFileSystemEntries(root).Any()){throw new IOException("Use a fresh fixture directory.");}
        _=RunCase(root,"warmup",false,true);
        _=RunCase(root,"warmup-mapped",true,false);
        var samples=new List<Sample>();
        for(var round=0;round<Rounds;round++){
            foreach(var scan in new[]{true,false}){
                var first=(round&1)!=0;
                foreach(var mapped in new[]{first,!first}){
                    var name=$"{round}-{(scan?"scan":"lookup")}-{(mapped?"mapped":"native")}";
                    samples.AddRange(RunCase(root,name,mapped,scan));
                    Console.WriteLine(name);
                }
            }
        }
        foreach(var shape in samples.GroupBy(sample=>(sample.Workload,sample.Cache))){
            if(shape.Select(sample=>(sample.Count,sample.Checksum)).Distinct().Count()!=1){throw new InvalidDataException("Readers disagree.");}
        }
        var writes=new List<WriteSample>();
        for(var round=0;round<Rounds;round++){
            var first=(round&1)!=0;
            foreach(var mapWrites in new[]{first,!first}){
                writes.Add(MeasureWrite(root,round,mapWrites));
            }
        }
        if(writes.Select(sample=>sample.SealedPrefixSha256).Distinct().Count()!=1){throw new InvalidDataException("Native and mapped writers produced different sealed bytes.");}
        File.WriteAllText(report,JsonSerializer.Serialize(new{
            Rows,LookupCount,Rounds,SegmentBytes,WorkingSetMeaning="Capacity of file cache not controlled. First pass is unprimed after unbuffered fixture writes; repeated pass follows identical reads. Native control uses the same unbuffered Windows device throughout.",
            Scope="Real Tsavorite Set and its physical log scan or indexed point lookup. Fixed prefix of retired test segments; mapped reads copy once into the same Tsavorite destination buffer. Writes use the original device in both arms.",
            Runtime=RuntimeInformation.FrameworkDescription,Affinity=Process.GetCurrentProcess().ProcessorAffinity.ToInt64(),
            WriteScope="Isolated append-only fixture. Both writers time insert, Tsavorite flush/evict and explicit file flushing at batch end; no crash or checkpoint test. Sealed bytes and native lookups are checked after the timer.",
            Samples=samples,Writes=writes},new JsonSerializerOptions{WriteIndented=true}));
    }
    private static Sample[] RunCase(string root,string name,bool mapped,bool scan){
        var directory=Path.Combine(root,name);
        Directory.CreateDirectory(directory);
        var logPath=Path.Combine(directory,"hlog");
        using var device=new ReadStrategyDevice(logPath,mapped);
        using var store=Seamless.Collections.Tsavorite.Store.Create(IndexSize:1<<20,PageSize:1<<14,SegmentSize:SegmentBytes,MemorySize:1<<18).CreateSet<int,ProbeRow>(device,new NullDevice());
        using var rows=store.Create();
        for(var index=0;index<Rows;index++){
            if(!rows.Add(new ProbeRow{Id=index,Value=Value(index),Padding1=index,Padding2=2L*index,Padding3=3L*index})){throw new InvalidDataException("Seed insert failed.");}
        }
        var log=store.Store.Log;
        log.FlushAndEvict(wait:true);
        var end=3L*SegmentBytes;
        if(log.HeadAddress<end||log.FlushedUntilAddress<end||log.TailAddress<=end){throw new InvalidDataException("The chosen prefix must be flushed, evicted and below the last segment.");}
        device.SealPrefix(3);
        var cold=Measure("first-pass");
        var warm=Measure("repeat-pass");
        return[cold,warm];
        Sample Measure(string cache){
            var beforeHits=device.MappedReads;
            var beforeNative=device.NativeReads;
            var started=Stopwatch.GetTimestamp();
            long checksum=0;
            var count=0;
            if(scan){
                using var iterator=log.Scan(log.BeginAddress,end,DiskScanBufferingMode.DoublePageBuffering);
                while(iterator.GetNext()){
                    var row=Auto<ProbeRow>.Deserialize(iterator.ValueSpan);
                    if(row.Id!=count||row.Value!=Value(row.Id)){throw new InvalidDataException("Sequential row differs from seed.");}
                    checksum+=row.Value;
                    count++;
                }
            }else{
                for(var index=0;index<LookupCount;index++){
                    var id=(index*761+13)%32_768;
                    if(!rows.TryGetValue(id,out var row)||row.Id!=id||row.Value!=Value(id)){throw new InvalidDataException("Lookup differs from seed.");}
                    checksum+=row.Value;
                    count++;
                }
            }
            var milliseconds=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var hits=device.MappedReads-beforeHits;
            var native=device.NativeReads-beforeNative;
            if(count==0||mapped&&hits==0||!mapped&&native==0){throw new InvalidDataException("The requested device path did not execute.");}
            return new(name,scan?"sequential":"random",cache,mapped?"mapped":"native",count,checksum,milliseconds,hits,native,log.HeadAddress,log.TailAddress);
        }
    }
    private static WriteSample MeasureWrite(string root,int round,bool mapped){
        var name=$"{round}-write-{(mapped?"mapped":"native")}";
        var directory=Path.Combine(root,name);
        Directory.CreateDirectory(directory);
        using var device=new ReadStrategyDevice(Path.Combine(directory,"hlog"),false,mapped);
        using var store=Seamless.Collections.Tsavorite.Store.Create(IndexSize:1<<20,PageSize:1<<14,SegmentSize:SegmentBytes,MemorySize:1<<18).CreateSet<int,ProbeRow>(device,new NullDevice());
        using var rows=store.Create();
        var started=Stopwatch.GetTimestamp();
        for(var index=0;index<Rows;index++){
            if(!rows.Add(new ProbeRow{Id=index,Value=Value(index),Padding1=index,Padding2=2L*index,Padding3=3L*index})){throw new InvalidDataException("Seed insert failed.");}
        }
        var insertMilliseconds=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        store.Store.Log.FlushAndEvict(wait:true);
        device.FinishBatch();
        var totalMilliseconds=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        for(var i=0;i<LookupCount;i++){
            var id=(i*761+13)%Rows;
            if(!rows.TryGetValue(id,out var row)||row.Id!=id||row.Value!=Value(id)){throw new InvalidDataException("Native reread differs after write batch.");}
        }
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer=new byte[64<<10];
        for(var index=0;index<3;index++){
            using var file=new FileStream(Path.Combine(directory,"hlog."+index),FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            for(var offset=0;offset<SegmentBytes;offset+=buffer.Length){file.ReadExactly(buffer);hash.AppendData(buffer);}
        }
        if(mapped&&device.MappedWrites==0){throw new InvalidDataException("The mapped write strategy was never called.");}
        Console.WriteLine(name);
        return new(name,mapped?"mapped":"native",insertMilliseconds,totalMilliseconds,device.MappedWrites,Convert.ToHexString(hash.GetHashAndReset()));
    }
    private static long Value(int id)=>31L*id+7;
    private sealed record Sample(string Case,string Workload,string Cache,string Strategy,int Count,long Checksum,double Milliseconds,long MappedReads,long NativeReads,long Head,long Tail);
    private sealed record WriteSample(string Case,string Strategy,double InsertMilliseconds,double TotalMilliseconds,long MappedWrites,string SealedPrefixSha256);
    private sealed class ReadStrategyDevice:LocalStorageDevice{
        private readonly string path;
        private readonly bool mapped,mapWrites;
        private readonly ConcurrentDictionary<int,Lazy<SegmentView>> writeViews=new();
        private SegmentView[] views=[];
        private int sealedCount;
        private long mappedReads,nativeReads,mappedWrites;
        private bool batchFinished;
        internal ReadStrategyDevice(string path,bool mapped,bool mapWrites=false):base(path,initialLogFileHandles:null,useIoCompletionPort:false){this.path=path;this.mapped=mapped;this.mapWrites=mapWrites;}
        internal long MappedReads=>Interlocked.Read(ref this.mappedReads);
        internal long NativeReads=>Interlocked.Read(ref this.nativeReads);
        internal long MappedWrites=>Interlocked.Read(ref this.mappedWrites);
        internal void SealPrefix(int count){
            if(this.sealedCount!=0){throw new InvalidOperationException("Prefix already sealed.");}
            if(this.mapped){
                var opened=new List<SegmentView>(count);
                try{
                    for(var index=0;index<count;index++){opened.Add(new SegmentView(this.path+"."+index));}
                    this.views=opened.ToArray();
                }catch{foreach(var item in opened){item.Dispose();}throw;}
            }
            this.sealedCount=count;
        }
        public override void ReadAsync(int segmentId,ulong sourceAddress,IntPtr destinationAddress,uint length,DeviceIOCompletionCallback callback,object context){
            if((uint)segmentId<(uint)this.views.Length){
                this.views[segmentId].Read(sourceAddress,destinationAddress,length);
                Interlocked.Increment(ref this.mappedReads);
                callback(0,length,context,null!);
                return;
            }
            Interlocked.Increment(ref this.nativeReads);
            base.ReadAsync(segmentId,sourceAddress,destinationAddress,length,callback,context);
        }
        public override void WriteAsync(IntPtr sourceAddress,int segmentId,ulong destinationAddress,uint length,DeviceIOCompletionCallback callback,object context){
            if(this.batchFinished||segmentId<this.sealedCount){throw new InvalidOperationException("A sealed segment cannot be rewritten in this experiment.");}
            if(this.mapWrites){
                var view=this.writeViews.GetOrAdd(segmentId,static(id,root)=>new Lazy<SegmentView>(()=>new SegmentView(root+"."+id,writable:true)),this.path).Value;
                view.Write(sourceAddress,destinationAddress,length);
                Interlocked.Increment(ref this.mappedWrites);
                callback(0,length,context,null!);
                return;
            }
            base.WriteAsync(sourceAddress,segmentId,destinationAddress,length,callback,context);
        }
        internal void FinishBatch(){
            foreach(var item in this.writeViews.Values){item.Value.Flush();}
            foreach(var segment in Directory.EnumerateFiles(Path.GetDirectoryName(this.path)!,Path.GetFileName(this.path)+".*")){
                using var handle=File.OpenHandle(segment,FileMode.Open,FileAccess.Write,FileShare.ReadWrite|FileShare.Delete);
                RandomAccess.FlushToDisk(handle);
            }
            this.batchFinished=true;
        }
        public override void Dispose(){
            foreach(var view in this.views){view.Dispose();}
            this.views=[];
            foreach(var item in this.writeViews.Values){if(item.IsValueCreated){item.Value.Dispose();}}
            this.writeViews.Clear();
            base.Dispose();
        }
    }
    private sealed unsafe class SegmentView:IDisposable{
        private readonly MemoryMappedFile file;
        private readonly MemoryMappedViewAccessor view;
        private byte* start;
        internal SegmentView(string path,bool writable=false){
            // The writable variant is exclusively for a fresh experimental segment.
            var access=writable?MemoryMappedFileAccess.ReadWrite:MemoryMappedFileAccess.Read;
            var stream=new FileStream(path,writable?FileMode.CreateNew:FileMode.Open,writable?FileAccess.ReadWrite:FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            try{this.file=MemoryMappedFile.CreateFromFile(stream,null,writable?SegmentBytes:0,access,HandleInheritability.None,leaveOpen:false);}
            catch{stream.Dispose();throw;}
            try{this.view=this.file.CreateViewAccessor(0,0,access);}
            catch{this.file.Dispose();throw;}
            byte* pointer=null;
            try{this.view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);}
            catch{this.view.Dispose();this.file.Dispose();throw;}
            this.start=pointer+this.view.PointerOffset;
        }
        internal void Read(ulong offset,IntPtr destination,uint bytes){
            this.CheckRange(offset,bytes);
            Buffer.MemoryCopy(this.start+(nint)offset,(void*)destination,bytes,bytes);
        }
        internal void Write(IntPtr source,ulong offset,uint bytes){
            this.CheckRange(offset,bytes);
            Buffer.MemoryCopy((void*)source,this.start+(nint)offset,bytes,bytes);
        }
        internal void Flush()=>this.view.Flush();
        private void CheckRange(ulong offset,uint bytes){
            var capacity=(ulong)this.view.Capacity;
            if(offset>capacity||bytes>capacity-offset){throw new EndOfStreamException("Access outside segment.");}
        }
        public void Dispose(){
            this.view.SafeMemoryMappedViewHandle.ReleasePointer();
            this.view.Dispose();
            this.file.Dispose();
        }
    }
}
