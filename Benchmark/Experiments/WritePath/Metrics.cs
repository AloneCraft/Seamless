using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Seamless.Execution;
namespace WritePath;
/// <summary>1区間の、時間と量。ディスクの数は、そのドライブを使う全部のプログラムの合計。</summary>
internal readonly record struct Cost(double Milliseconds,double Cpu,double AllocatedKb,double WrittenKb,double DiskKb,double DiskWrites,double DiskBusy,double[] Phases,long LogBytes,long Syncs,int Collections,long Compiled);
internal static partial class Metrics{
    internal static readonly string[] Names=["確かめる","書き出す","組にする","読み直す","書く","確定する","待つ","反映する"];
    [StructLayout(LayoutKind.Sequential)]private struct IoCounters{internal ulong ReadOperations,WriteOperations,OtherOperations,ReadBytes,WriteBytes,OtherBytes;}
    [LibraryImport("kernel32.dll")][return:MarshalAs(UnmanagedType.Bool)]private static partial bool GetProcessIoCounters(nint process,out IoCounters counters);
    [LibraryImport("kernel32.dll",EntryPoint="CreateFileW",StringMarshalling=StringMarshalling.Utf16,SetLastError=true)]
    private static partial SafeFileHandle Open(string name,uint access,uint share,nint security,uint creation,uint flags,nint template);
    [LibraryImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool DeviceIoControl(SafeFileHandle device,uint code,void* input,int inputLength,void* output,int outputLength,out int returned,nint overlapped);
    /// <summary>ドライブが起動してから、読んだ量、書いた量、読んだ回数、書いた回数、書くのにかかった時間(ms)。</summary>
    internal static unsafe (long Read,long Written,long Reads,long Writes,double WriteTime) Disk(string path){
        using var volume=Open(@"\\.\"+Path.GetPathRoot(Path.GetFullPath(path))!.TrimEnd('\\','/'),0,3,0,3,0,0);
        var values=stackalloc long[16];
        if(volume.IsInvalid||!DeviceIoControl(volume,0x70020,null,0,values,128,out _,0)){
            throw new IOException("ディスクの量を取れません。",Marshal.GetLastPInvokeError());
        }else{
        }
        // DISK_PERFORMANCE: BytesRead, BytesWritten, ReadTime, WriteTime, IdleTime, ReadCount(4), WriteCount(4)
        return (values[0],values[1],((int*)values)[10],((int*)values)[11],values[3]/10000.0);
    }
    /// <summary>控えを使わない開き方で開くと、ほかに開いている人がいなければ、OS はそのファイルの控えを捨てる。</summary>
    internal static void Forget(string directory){
        foreach(var file in Directory.EnumerateFiles(directory,"*",SearchOption.AllDirectories)){
            using var handle=Open(file,0x80000000,7,0,3,0x20000000,0);
        }
    }
    internal static Cost Measure(string root,Func<(long Bytes,long Syncs)> log,Action run,bool collect=true){
        if(collect){
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }else{
        }
        using var process=Process.GetCurrentProcess();
        GetProcessIoCounters(process.Handle,out var before);
        var disk=Disk(root);
        var (bytes,syncs)=log();
        var phases=new double[Trial.Phases];
        for(var i=0;i<phases.Length;i++){phases[i]=Trial.Milliseconds(i);}
        var allocated=GC.GetTotalAllocatedBytes(true);
        var collections=GC.CollectionCount(0);
        var compiled=System.Runtime.JitInfo.GetCompiledMethodCount();
        var cpu=process.TotalProcessorTime;
        var start=Stopwatch.GetTimestamp();
        run();
        var elapsed=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        process.Refresh();
        cpu=process.TotalProcessorTime-cpu;
        allocated=GC.GetTotalAllocatedBytes(true)-allocated;
        for(var i=0;i<phases.Length;i++){phases[i]=Trial.Milliseconds(i)-phases[i];}
        GetProcessIoCounters(process.Handle,out var after);
        var end=Disk(root);
        var (lastBytes,lastSyncs)=log();
        return new(elapsed,cpu.TotalMilliseconds,allocated/1024.0,(after.WriteBytes-before.WriteBytes)/1024.0,(end.Written-disk.Written)/1024.0,end.Writes-disk.Writes,end.WriteTime-disk.WriteTime,phases,lastBytes-bytes,lastSyncs-syncs,GC.CollectionCount(0)-collections,System.Runtime.JitInfo.GetCompiledMethodCount()-compiled);
    }
    internal static double Middle(IEnumerable<double> values){
        var all=values.Order().ToArray();
        if(all.Length%2==1){
            return all[all.Length/2];
        }else{
            return (all[all.Length/2-1]+all[all.Length/2])/2;
        }
    }
    /// <summary>遅いほうの1%の境目。</summary>
    internal static double Slow(IEnumerable<double> values){
        var all=values.Order().ToArray();
        return all[Math.Min(all.Length-1,(int)Math.Ceiling(all.Length*0.99)-1)];
    }
}
