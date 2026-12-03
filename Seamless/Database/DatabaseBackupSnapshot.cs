using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Seamless.Database;

internal sealed class DatabaseBackupSnapshot(long position,DateTimeOffset savedAt):IDisposable{
    private const string PinDirectoryPrefix=".backup-pin-";
    private readonly List<PinnedFile> files=[];
    private readonly List<string> directories=[];
    private bool disposed;

    internal long Position{get;}=position;
    internal DateTimeOffset SavedAt{get;}=savedAt;

    internal string PinDirectory(string source,string relative,Predicate<string> exclude,CancellationToken cancellation){
        var parent=Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(source))
            ??throw new IOException("バックアップ元に親フォルダーが必要です。");
        var path=Path.Combine(parent,PinDirectoryPrefix+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        this.directories.Add(path);
        this.PinDirectoryContents(source,relative,path,exclude,cancellation);
        return path;
    }

    private void PinDirectoryContents(string source,string relative,string directory,Predicate<string> exclude,CancellationToken cancellation){
        foreach(var path in Directory.EnumerateFileSystemEntries(source)){
            cancellation.ThrowIfCancellationRequested();
            if(exclude(path)){continue;}
            var target=Path.Combine(relative,Path.GetFileName(path));
            var attributes=File.GetAttributes(path);
            if((attributes&FileAttributes.ReparsePoint)!=0){
                throw new IOException("バックアップ対象に未対応のリンクがあります。"+path);
            }
            if((attributes&FileAttributes.Directory)!=0){
                var name=Path.GetFileName(path);
                if(name.StartsWith(PinDirectoryPrefix,StringComparison.Ordinal)&&Guid.TryParseExact(name.AsSpan(PinDirectoryPrefix.Length),"N",out _)){continue;}
                this.PinDirectoryContents(path,target,directory,exclude,cancellation);
            }else{
                this.PinFile(path,target,directory);
            }
        }
    }

    internal void PinFile(string path,string relative,string directory){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        // 実行側が同じ名前を置き換えられるよう、読取ハンドルは作成元の名前から開かない。
        var alias=Path.Combine(directory,this.files.Count.ToString(global::System.Globalization.CultureInfo.InvariantCulture));
        CreateLink(alias,path);
        FileStream? input=null;
        try{
            input=new(alias,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete,1,FileOptions.SequentialScan);
            var length=input.Length;
            byte[] tail=[];
            var name=Path.GetFileName(path);
            var extension=Path.GetExtension(name);
            // 次のログ書出しでは、前回の末尾と同じセクターが書き直されることがある。
            if((name.StartsWith("hlog.",StringComparison.Ordinal)||name.StartsWith("gen",StringComparison.Ordinal)&&name.Contains("-hlog.",StringComparison.Ordinal))
                &&extension.Length>1&&extension.AsSpan(1).IndexOfAnyExceptInRange('0','9')<0){
                tail=new byte[(int)Math.Min(length,65536)];
                input.Position=length-tail.Length;
                input.ReadExactly(tail);
            }
            this.files.Add(new(relative,alias,input,length,tail));
        }catch{
            input?.Dispose();
            DeletePin(alias,false);
            throw;
        }
    }

    internal void CopyTo(string destination,CancellationToken cancellation){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        cancellation.ThrowIfCancellationRequested();
        Directory.CreateDirectory(destination);
        var buffer=ArrayPool<byte>.Shared.Rent(256*1024);
        try{
            foreach(var file in this.files){
                cancellation.ThrowIfCancellationRequested();
                var target=Path.Combine(destination,file.Relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var output=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                var remaining=file.Length-file.Tail.Length;
                file.Input.Position=0;
                while(remaining>0){
                    cancellation.ThrowIfCancellationRequested();
                    var batch=buffer.AsSpan(0,(int)Math.Min(remaining,buffer.Length));
                    file.Input.ReadExactly(batch);
                    output.Write(batch);
                    remaining-=batch.Length;
                }
                output.Write(file.Tail);
                output.Flush(flushToDisk:true);
            }
        }finally{
            ArrayPool<byte>.Shared.Return(buffer,clearArray:true);
        }
    }

    public void Dispose(){
        if(this.disposed){return;}
        this.disposed=true;
        foreach(var file in this.files){
            file.Input.Dispose();
            DeletePin(file.Alias,false);
        }
        foreach(var directory in this.directories){DeletePin(directory,true);}
        this.files.Clear();
        this.directories.Clear();
    }

    private static void DeletePin(string path,bool directory){
        try{
            if(directory){Directory.Delete(path);}
            else{File.Delete(path);}
        }catch(DirectoryNotFoundException){}catch(IOException){
            global::System.Diagnostics.Trace.TraceWarning("バックアップの固定用ファイルを片付けられませんでした。"+path);
        }catch(UnauthorizedAccessException){
            global::System.Diagnostics.Trace.TraceWarning("バックアップの固定用ファイルを片付けられませんでした。"+path);
        }
    }

    private static void CreateLink(string alias,string source){
        bool created;
        if(OperatingSystem.IsWindows()){
            created=CreateHardLinkW(WindowsPath(alias),WindowsPath(source),IntPtr.Zero);
        }else{
            created=UnixLink(source,alias)==0;
        }
        if(!created){
            throw new IOException("バックアップ元に固定用のハードリンクを作れません。"+source,new Win32Exception(Marshal.GetLastPInvokeError()));
        }
    }

    private static string WindowsPath(string path){
        path=Path.GetFullPath(path);
        if(path.StartsWith(@"\\?\",StringComparison.Ordinal)){return path;}
        if(path.StartsWith(@"\\",StringComparison.Ordinal)){return @"\\?\UNC\"+path[2..];}
        return @"\\?\"+path;
    }

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string newPath,string existingPath,IntPtr security);

    [DllImport("libc",EntryPoint="link",CharSet=CharSet.Ansi,ExactSpelling=true,SetLastError=true)]
    private static extern int UnixLink(string existingPath,string newPath);

    private sealed record PinnedFile(string Relative,string Alias,FileStream Input,long Length,byte[] Tail);
}
