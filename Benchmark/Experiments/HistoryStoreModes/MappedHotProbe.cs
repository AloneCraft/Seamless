using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Tsavorite.core;
namespace HistoryStoreModes;
internal static unsafe class MappedHotProbe{
    private const int RowBytes=64;
    private const int Rounds=5;
    private const int Warmups=2;
    private const int Batches=7;
    private enum Strategy{Native,Buffered,Mapped}
    private sealed record Sample(int Bytes,string Strategy,int Round,int Batch,double UpdateMicroseconds,double PersistMicroseconds,double TotalMicroseconds,int DeviceWriteBytes);
    internal static void Run(string root,string report){
        if(!OperatingSystem.IsWindows()){throw new PlatformNotSupportedException("The native control is the Windows Tsavorite device.");}
        Directory.CreateDirectory(root);
        if(Directory.EnumerateFileSystemEntries(root).Any()){throw new IOException("Use a fresh fixture directory.");}
        var samples=new List<Sample>();
        var verification=new List<object>();
        foreach(var bytes in new[]{4096,4<<20}){
            string? expectedHash=null;
            for(var round=0;round<Rounds;round++){
                for(var position=0;position<3;position++){
                    var strategy=(Strategy)((position+round)%3);
                    var directory=Path.Combine(root,$"{bytes}-{round}-{strategy}");
                    Directory.CreateDirectory(directory);
                    var path=Path.Combine(directory,"hot");
                    using(var page=new HotPage(path,bytes,strategy)){
                        for(var batch=0;batch<Warmups+Batches;batch++){
                            var started=Stopwatch.GetTimestamp();
                            Update(page.Pointer,bytes,batch+1);
                            var updated=Stopwatch.GetTimestamp();
                            page.Persist();
                            var durable=Stopwatch.GetTimestamp();
                            if(batch>=Warmups){samples.Add(new(bytes,strategy.ToString(),round,batch-Warmups,Microseconds(started,updated),Microseconds(updated,durable),Microseconds(started,durable),strategy==Strategy.Mapped?0:bytes));}
                        }
                    }
                    var fileName=strategy==Strategy.Native?path+".0":path;
                    var actual=File.ReadAllBytes(fileName);
                    Verify(actual,bytes);
                    var hash=Convert.ToHexString(SHA256.HashData(actual));
                    expectedHash??=hash;
                    if(expectedHash!=hash){throw new InvalidDataException("Persisted bytes differ between strategies.");}
                    verification.Add(new{Bytes=bytes,Strategy=strategy.ToString(),Round=round,Sha256=hash});
                    Console.WriteLine($"Passed {bytes} bytes, round {round}, {strategy}");
                }
            }
        }
        File.WriteAllText(report,JsonSerializer.Serialize(new{
            Scope="Fixed-size one-segment microbenchmark of resident row updates; native control uses Tsavorite Windows LocalStorageDevice. No live HybridLog allocator, index, WAL, transactions or fault injection.",
            Durability="One durable file sync after every batch in every strategy; mapped view flush then file-handle flush; file is preallocated and preseeded before timing. Full file is reopened and checked afterward.",
            NativeBuffering="Disabled",Runtime=RuntimeInformation.FrameworkDescription,Affinity=Process.GetCurrentProcess().ProcessorAffinity.ToInt64(),
            RowBytes,Rounds,Warmups,Batches,Samples=samples,Verification=verification},new JsonSerializerOptions{WriteIndented=true}));
    }
    private static void Update(nint start,int bytes,int generation){
        for(var index=0;index<bytes/RowBytes;index++){
            var row=(long*)(start+index*RowBytes);
            row[1]=(long)generation*1_000_003+index;
        }
    }
    private static void Initialize(nint start,int bytes){
        for(var index=0;index<bytes/RowBytes;index++){
            var row=(long*)(start+index*RowBytes);
            for(var word=0;word<RowBytes/sizeof(long);word++){row[word]=(long)index*31+word;}
        }
    }
    private static void Verify(byte[] actual,int bytes){
        if(actual.Length!=bytes){throw new InvalidDataException("File length differs.");}
        var words=MemoryMarshal.Cast<byte,long>(actual.AsSpan());
        for(var index=0;index<bytes/RowBytes;index++){
            for(var word=0;word<RowBytes/sizeof(long);word++){
                var expected=word==1?(Warmups+Batches)*1_000_003L+index:(long)index*31+word;
                if(words[index*(RowBytes/sizeof(long))+word]!=expected){throw new InvalidDataException($"Persisted row {index} word {word} differs.");}
            }
        }
    }
    private static double Microseconds(long start,long end)=>Stopwatch.GetElapsedTime(start,end).TotalMicroseconds;
    private sealed class HotPage:IDisposable{
        private readonly Strategy strategy;
        private readonly int bytes;
        private readonly Microsoft.Win32.SafeHandles.SafeFileHandle file;
        private readonly LocalStorageDevice? device;
        private readonly MemoryMappedFile? mapping;
        private readonly MemoryMappedViewAccessor? view;
        private readonly ManualResetEventSlim? completed;
        private readonly DeviceIOCompletionCallback? completion;
        private uint error,transferred;
        private Exception? ioError;
        internal nint Pointer{get;}
        internal HotPage(string path,int bytes,Strategy strategy){
            this.strategy=strategy;
            this.bytes=bytes;
            var fileName=strategy==Strategy.Native?path+".0":path;
            using(var stream=new FileStream(fileName,FileMode.CreateNew,FileAccess.Write,FileShare.ReadWrite|FileShare.Delete)){stream.SetLength(bytes);stream.Flush(true);}
            this.file=File.OpenHandle(fileName,FileMode.Open,FileAccess.ReadWrite,FileShare.ReadWrite|FileShare.Delete);
            if(strategy==Strategy.Mapped){
                this.mapping=MemoryMappedFile.CreateFromFile(this.file,null,bytes,MemoryMappedFileAccess.ReadWrite,HandleInheritability.None,leaveOpen:true);
                this.view=this.mapping.CreateViewAccessor(0,bytes,MemoryMappedFileAccess.ReadWrite);
                byte* pointer=null;
                this.view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
                this.Pointer=(nint)(pointer+this.view.PointerOffset);
            }else{
                if(strategy==Strategy.Native){
                    this.device=new LocalStorageDevice(path,disableFileBuffering:true,recoverDevice:true,useIoCompletionPort:false,readOnly:false,logger:null);
                    this.device.Initialize(bytes);
                    this.completed=new ManualResetEventSlim();
                    this.completion=this.OnWrite;
                }
                var alignment=Math.Max(4096u,this.device?.SectorSize??0u);
                this.Pointer=(nint)NativeMemory.AlignedAlloc((nuint)bytes,alignment);
                if(this.Pointer==0){throw new OutOfMemoryException();}
            }
            Initialize(this.Pointer,bytes);
            this.Persist();
        }
        private void OnWrite(uint error,uint transferred,object context,Exception failure){
            this.error=error;
            this.transferred=transferred;
            this.ioError=failure;
            this.completed!.Set();
        }
        internal void Persist(){
            switch(this.strategy){
                case Strategy.Native:
                    this.completed!.Reset();
                    this.device!.WriteAsync(this.Pointer,0,0,(uint)this.bytes,this.completion!,this);
                    this.completed.Wait();
                    if(this.error!=0||this.transferred!=this.bytes){throw new IOException($"Native write failed ({this.error}, {this.transferred}).",this.ioError);}
                    break;
                case Strategy.Buffered:
                    RandomAccess.Write(this.file,new ReadOnlySpan<byte>((void*)this.Pointer,this.bytes),0);
                    break;
                case Strategy.Mapped:
                    this.view!.Flush();
                    break;
            }
            RandomAccess.FlushToDisk(this.file);
        }
        public void Dispose(){
            if(this.view is not null){this.view.SafeMemoryMappedViewHandle.ReleasePointer();this.view.Dispose();this.mapping!.Dispose();}
            else{NativeMemory.AlignedFree((void*)this.Pointer);}
            this.device?.Dispose();
            this.completed?.Dispose();
            this.file.Dispose();
        }
    }
}
