using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Seamless.Management.Server;

internal static partial class PhysicalCoreProbe{
    private const int DiskProbeBytes=256<<20;
    private const long DiskProbeReserve=2L<<30;
    private const int MinimumDiskProbeBytes=32<<20;
    private const int DiskBlockBytes=1<<20;
    private const int DiskPageBytes=4096;
    private static readonly TimeSpan DiskPhase=TimeSpan.FromSeconds(1.5);

    /// <summary>一時ファイルを作って読み、連続で読む速さと、ばらばらの場所を1つずつ読む時間を測る。ファイルは閉じたときに OS が消す。</summary>
    internal static unsafe PhysicalDiskProbeReading MeasureDisk(PhysicalDiskProbeRequest request,CancellationToken cancellation){
        if(!OperatingSystem.IsWindows()){throw new ManagementException("Unsupported","ディスクの計測は Windows に対応しています。");}
        var drive=DriveInfo.GetDrives().FirstOrDefault(drive=>drive.DriveType==DriveType.Fixed&&string.Equals(drive.Name,request.Volume,StringComparison.OrdinalIgnoreCase)&&drive.IsReady)
            ??throw new ManagementException("InvalidRequest","この PC の固定ディスクのボリュームを選んでください。");
        var temporary=Path.GetTempPath();
        var directory=Path.Combine(temporary.StartsWith(drive.Name,StringComparison.OrdinalIgnoreCase)?temporary:drive.Name,"Seamless","DiskProbe");
        PhysicalDiskProbeReading Result(string state,double? load=null)=>new(drive.Name,directory,DiskProbeBytes,state,load);
        if(drive.AvailableFreeSpace<DiskProbeReserve+DiskProbeBytes){return Result("NoSpace");}
        if(!request.Run){return Result("Ready");}
        var load=ReadHostLoad(cancellation);
        if(request.LowLoadOnly&&IsBusy(load)){return Result("HostLoad",load);}
        try{
            if(!HostSlot.Value.WaitOne(0)){throw new ManagementException("Busy","このホストでは別の物理計測が実行中です。");}
        }catch(AbandonedMutexException){}
        var created=new Stack<string>();
        void* block=null;
        try{
            for(var path=directory;!Directory.Exists(path);path=Path.GetDirectoryName(path)!){created.Push(path);}
            Directory.CreateDirectory(directory);
            // Windows の一時保存を通すとメモリの速さになるので、通さずに読み書きする。
            const FileOptions unbuffered=(FileOptions)0x20000000;
            using var file=File.OpenHandle(Path.Combine(directory,Guid.NewGuid().ToString("N")+".tmp"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,
                FileOptions.DeleteOnClose|FileOptions.WriteThrough|unbuffered,DiskProbeBytes);
            block=NativeMemory.AlignedAlloc(DiskBlockBytes,DiskPageBytes);
            var buffer=new Span<byte>(block,DiskBlockBytes);
            // 遅いディスクや混んでいるディスクでは、書く量を減らして数秒で終わらせる。
            var written=0;
            for(var began=Stopwatch.GetTimestamp();written<DiskProbeBytes&&(written<MinimumDiskProbeBytes||Stopwatch.GetElapsedTime(began)<DiskPhase);written+=DiskBlockBytes){
                cancellation.ThrowIfCancellationRequested();
                // 同じ中身を縮めて書くディスクがあるので、毎回違う値を書く。
                Random.Shared.NextBytes(buffer);
                RandomAccess.Write(file,buffer,written);
            }
            const int sequentialSamples=8;
            var speeds=new List<double>();
            var length=written/DiskBlockBytes/sequentialSamples*DiskBlockBytes;
            var reading=Stopwatch.GetTimestamp();
            for(var sample=0;sample<sequentialSamples&&(sample<ProbeSamples||Stopwatch.GetElapsedTime(reading)<DiskPhase);sample++){
                var start=Stopwatch.GetTimestamp();
                for(var offset=0;offset<length;offset+=DiskBlockBytes){
                    cancellation.ThrowIfCancellationRequested();
                    Read(file,buffer,(long)sample*length+offset);
                }
                speeds.Add(length/Stopwatch.GetElapsedTime(start).TotalSeconds);
            }
            var random=new Random(7);
            var page=buffer[..DiskPageBytes];
            var times=new List<double>();
            var batch=0;
            for(var began=Stopwatch.GetTimestamp();batch<ProbeSamples||batch<64&&Stopwatch.GetElapsedTime(began)<DiskPhase;batch++){
                const int reads=16;
                cancellation.ThrowIfCancellationRequested();
                var start=Stopwatch.GetTimestamp();
                for(var read=0;read<reads;read++){Read(file,page,(long)random.Next(written/DiskPageBytes)*DiskPageBytes);}
                times.Add(Stopwatch.GetElapsedTime(start).TotalNanoseconds/reads);
            }
            return Result("Measured",load) with{Bytes=written,SequentialBytesPerSecond=Summarize([..speeds]),RandomNanoseconds=Summarize([..times]),ObservedAt=DateTimeOffset.UtcNow};
        }catch(UnauthorizedAccessException){
            throw new ManagementException("Unavailable",directory+" に書く権限がないため、測れません。");
        }catch(IOException error){
            throw new ManagementException("Unavailable",drive.Name+" を測れません。 "+error.Message);
        }finally{
            NativeMemory.AlignedFree(block);
            // 作ったフォルダーだけを、内側から消す。ほかの処理が使い始めていれば残す。
            foreach(var path in created.Reverse()){
                try{Directory.Delete(path);}catch(IOException){break;}catch(UnauthorizedAccessException){break;}
            }
            HostSlot.Value.ReleaseMutex();
        }

        static void Read(Microsoft.Win32.SafeHandles.SafeFileHandle file,Span<byte> buffer,long offset){
            if(RandomAccess.Read(file,buffer,offset)!=buffer.Length){throw new IOException("一時ファイルを最後まで読めません。");}
        }
    }
}
