using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Seamless.Management.Server;

internal static class WindowsBackupLocks{
    internal sealed record Owner(int Pid,string? Name,long? StartedUtcTicks);
    internal sealed record PathObservation(string Path,int DeleteError,int OpenError,int QueryStatus,Owner[] Owners);
    internal sealed record Observation(DateTimeOffset FailedAtUtc,string Staging,string Destination,int RenameError,PathObservation[] Paths,bool Incomplete);

    internal static Observation Capture(DateTimeOffset failedAt,string staging,string destination,int error){
        var paths=new List<PathObservation>();
        var elapsed=Stopwatch.StartNew();
        var incomplete=false;
        try{
            var options=new EnumerationOptions{AttributesToSkip=FileAttributes.ReparsePoint,IgnoreInaccessible=false};
            var manifest=Directory.EnumerateFiles(staging,"manifest.json",options).FirstOrDefault();
            if(manifest is not null){paths.Add(ReadPath(manifest));}
            options.RecurseSubdirectories=true;
            foreach(var path in Directory.EnumerateFileSystemEntries(staging,"*",options).Prepend(staging)){
                if(string.Equals(path,manifest,StringComparison.Ordinal)){continue;}
                if(paths.Count>=1024||elapsed.ElapsedMilliseconds>=750){incomplete=true;break;}
                paths.Add(ReadPath(path));
            }
        }catch(Exception exception)when(exception is IOException or UnauthorizedAccessException){incomplete=true;}
        return new(failedAt,staging,destination,error,paths.Where(item=>item.Owners.Length>0||item.DeleteError!=0||item.OpenError!=0||item.QueryStatus!=0).ToArray(),incomplete);
    }

    internal static PathObservation ReadPath(string path){
        if(!OperatingSystem.IsWindows()){throw new PlatformNotSupportedException("Windows専用です。");}
        const uint readAttributes=0x80,delete=0x10000,shareAll=7,openExisting=3,backupSemantics=0x02000000,openReparsePoint=0x00200000;
        using var file=CreateFile(path,readAttributes,shareAll,0,openExisting,backupSemantics|openReparsePoint,0);
        var openError=file.IsInvalid?Marshal.GetLastPInvokeError():0;
        using var deleteProbe=CreateFile(path,delete,shareAll,0,openExisting,backupSemantics|openReparsePoint,0);
        var deleteError=deleteProbe.IsInvalid?Marshal.GetLastPInvokeError():0;
        if(file.IsInvalid){return new(path,deleteError,openError,0,[]);}
        var buffer=Marshal.AllocHGlobal(65536);
        try{
            // FileProcessIdsUsingFileInformation は対象を開いているPIDを返す。各ハンドルの共有フラグは返さない。
            var status=NtQueryInformationFile(file,out _,buffer,65536,47);
            if(status!=0){return new(path,deleteError,0,status,[]);}
            var count=Marshal.ReadInt32(buffer);
            if(count<0||count>=65536/IntPtr.Size){return new(path,deleteError,0,unchecked((int)0xC0000004),[]);}
            var owners=new List<Owner>();
            for(var i=1;i<=count;i++){
                var pid=Marshal.ReadIntPtr(buffer,i*IntPtr.Size).ToInt64();
                if(pid>0&&pid<=int.MaxValue&&pid!=Environment.ProcessId){owners.Add(Describe((int)pid));}
            }
            return new(path,deleteError,0,0,owners.ToArray());
        }finally{Marshal.FreeHGlobal(buffer);}
    }

    private static Owner Describe(int pid){
        try{
            using var process=Process.GetProcessById(pid);
            return new(pid,process.ProcessName,process.StartTime.ToUniversalTime().Ticks);
        }catch(Exception error)when(error is ArgumentException or InvalidOperationException or Win32Exception){return new(pid,null,null);}
    }

    internal static bool RequestClose(string path,int pid,long startedUtcTicks){
        path=Path.GetFullPath(path);
        SourceWorkspace.CheckLinks(path);
        if(pid<=0||pid==Environment.ProcessId||!IsStagingPath(path)){
            throw new ArgumentException("対象のバックアップ一時パスとプロセスを指定してください。");
        }
        using var process=Process.GetProcessById(pid);
        using var caller=Process.GetCurrentProcess();
        if(process.SessionId!=caller.SessionId||process.StartTime.ToUniversalTime().Ticks!=startedUtcTicks){
            throw new InvalidOperationException("プロセスのセッションまたは開始時刻が一致しません。");
        }
        var current=ReadPath(path);
        if(current.DeleteError!=32||!current.Owners.Any(owner=>owner.Pid==pid&&owner.StartedUtcTicks==startedUtcTicks)){
            throw new InvalidOperationException("指定プロセスの使用と削除共有違反を再確認できませんでした。");
        }
        if(process.ProcessName.Equals("explorer",StringComparison.OrdinalIgnoreCase)){
            throw new InvalidOperationException("エクスプローラーで、記録されたパスを開いているウィンドウを閉じてください。");
        }
        return process.CloseMainWindow();
    }

    private static bool IsStagingPath(string path){
        while(true){
            var name=Path.GetFileName(path);
            if(name.StartsWith(".backup-",StringComparison.Ordinal)&&name.EndsWith(".pending",StringComparison.Ordinal)&&
                Guid.TryParseExact(name.AsSpan(8,name.Length-16),"N",out _)){return true;}
            if(Path.GetDirectoryName(path) is not{} parent){return false;}
            path=parent;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock{internal nint Status;internal nuint Information;}

    [DllImport("kernel32.dll",EntryPoint="CreateFileW",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]
    private static extern SafeFileHandle CreateFile(string path,uint access,uint share,nint security,uint disposition,uint flags,nint template);

    [DllImport("ntdll.dll",ExactSpelling=true)]
    private static extern int NtQueryInformationFile(SafeFileHandle file,out IoStatusBlock result,nint buffer,uint size,int informationClass);
}
