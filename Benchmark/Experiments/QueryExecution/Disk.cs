using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
/// <summary>OS の控えを捨てることと、ディスクが実際に読んだ量を数えること。</summary>
internal static partial class Disk{
    private const uint NoBuffering=0x20000000;
    [LibraryImport("kernel32.dll",EntryPoint="CreateFileW",StringMarshalling=StringMarshalling.Utf16,SetLastError=true)]
    private static partial SafeFileHandle Open(string name,uint access,uint share,nint security,uint creation,uint flags,nint template);
    [LibraryImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool DeviceIoControl(SafeFileHandle device,uint code,void* input,int inputLength,void* output,int outputLength,out int returned,nint overlapped);
    /// <summary>控えを使わない開き方で開くと、ほかに開いている人がいなければ、OS はそのファイルの控えを捨てる。</summary>
    internal static void Forget(string directory){
        foreach(var file in Directory.EnumerateFiles(directory,"*",SearchOption.AllDirectories)){
            using var handle=Open(file,0x80000000,7,0,3,NoBuffering,0);
        }
    }
    /// <summary>ドライブが起動してから読んだバイト数。</summary>
    internal static unsafe long Read(string path){
        using var volume=Open(@"\\.\"+Path.GetPathRoot(path)!.TrimEnd('\\','/'),0,3,0,3,0,0);
        var values=stackalloc long[16];
        if(volume.IsInvalid||!DeviceIoControl(volume,0x70020,null,0,values,128,out _,0)){
            throw new IOException("ディスクの読み取り量を取れません。",Marshal.GetLastPInvokeError());
        }else{
        }
        return values[0];
    }
    /// <summary>全部のファイルを、先頭から1MBずつ1本で読むだけ。計算はしない。</summary>
    internal static object ReadAll(string directory){
        var buffer=GC.AllocateUninitializedArray<byte>(1<<20,true);
        var total=0L;
        foreach(var file in new DirectoryInfo(directory).EnumerateFiles("*",SearchOption.AllDirectories).Where(static file=>file.Length>=1<<20)){
            using var handle=File.OpenHandle(file.FullName,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            for(var at=0L;;){
                var read=RandomAccess.Read(handle,buffer,at);
                if(read==0){
                    break;
                }else{
                    at+=read;
                    total+=read;
                }
            }
        }
        return total;
    }
}
