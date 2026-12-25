using System.IO.Hashing;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
namespace PartitionedTable;

/// <summary>一度だけ書いて、確定後は変えないデータファイル。開いている読み手がいても消せる。</summary>
internal sealed class DataFile{
    private const int HeaderBytes=32,BufferBytes=1<<20;
    private readonly SafeFileHandle handle;
    private byte[]? buffer;
    private int buffered;
    internal string Name{get;}
    internal string FullPath{get;}
    internal long Length{get;private set;}
    private DataFile(string path,SafeFileHandle handle,long length,bool writing){
        this.FullPath=path;this.Name=Path.GetFileName(path);this.handle=handle;this.Length=length;if(writing){this.buffer=new byte[BufferBytes];}
    }
    private static byte[] Header(Guid owner){
        var header=new byte[HeaderBytes];"SPTDATA1"u8.CopyTo(header);owner.TryWriteBytes(header.AsSpan(8));BitConverter.TryWriteBytes(header.AsSpan(24),XxHash3.HashToUInt64(header.AsSpan(0,24)));return header;
    }
    internal static DataFile Create(string path,Guid owner){
        var file=new DataFile(path,File.OpenHandle(path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.ReadWrite|FileShare.Delete),0,true);file.Append(Header(owner));return file;
    }
    internal static DataFile Open(string path,Guid owner,long length){
        var handle=File.OpenHandle(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        try{
            if(RandomAccess.GetLength(handle)!=length){throw new InvalidDataException("A data file has an unexpected length: "+path);}
            var file=new DataFile(path,handle,length,false);var header=new byte[HeaderBytes];file.Read(0,header);
            if(!header.AsSpan().SequenceEqual(Header(owner))){throw new InvalidDataException("A data file belongs to another store: "+path);}
            return file;
        }catch{handle.Dispose();throw;}
    }
    internal long Append(ReadOnlySpan<byte> bytes){
        var buffer=this.buffer??throw new InvalidOperationException("The data file is already sealed.");var offset=this.Length;
        this.Length+=bytes.Length;
        while(!bytes.IsEmpty){
            if(this.buffered==buffer.Length){this.WriteBuffer();}
            var count=Math.Min(bytes.Length,buffer.Length-this.buffered);bytes[..count].CopyTo(buffer.AsSpan(this.buffered));this.buffered+=count;bytes=bytes[count..];
        }
        return offset;
    }
    private void WriteBuffer(){RandomAccess.Write(this.handle,this.buffer.AsSpan(0,this.buffered),this.written);this.written+=this.buffered;this.buffered=0;}
    private long written;
    internal void Seal(){this.WriteBuffer();RandomAccess.FlushToDisk(this.handle);this.buffer=null;}
    internal void Read(long offset,Span<byte> bytes){
        while(!bytes.IsEmpty){var count=RandomAccess.Read(this.handle,bytes,offset);if(count==0){throw new InvalidDataException("A data file is truncated: "+this.Name);}bytes=bytes[count..];offset+=count;}
    }
    internal void Close()=>this.handle.Dispose();
}
internal sealed record ManifestChunk(int Partition,int Rows,StoredChunk Stored);
internal sealed record Manifest(Guid Owner,string Layout,int Partitions,long Version,long Lsn,long NextFile,IReadOnlyList<ManifestChunk> Chunks);
/// <summary>データファイルの一覧。書き終えたファイルだけを載せ、差し替えた時点で保存が確定する。</summary>
internal static class ManifestFile{
    internal const string Name="table.manifest";
    private static readonly byte[] magic="SPTLIST1"u8.ToArray();
    /// <summary>途中で止まる試験のための観測点。</summary>
    internal static Action<string>? Step{get;set;}
    internal static void Write(string directory,Manifest manifest){
        using var memory=new MemoryStream();using var writer=new BinaryWriter(memory,Encoding.UTF8);
        writer.Write(magic);writer.Write(manifest.Owner.ToByteArray());writer.Write(manifest.Layout);writer.Write(manifest.Partitions);writer.Write(manifest.Version);writer.Write(manifest.Lsn);writer.Write(manifest.NextFile);
        var files=new List<DataFile>();var numbers=new Dictionary<DataFile,int>();
        int Number(DataFile file){if(!numbers.TryGetValue(file,out var number)){number=files.Count;files.Add(file);numbers.Add(file,number);}return number;}
        foreach(var chunk in manifest.Chunks){Number(chunk.Stored.File);if(chunk.Stored.Dead is{} dead){Number(dead.File);}}
        writer.Write(files.Count);foreach(var file in files){writer.Write(file.Name);writer.Write(file.Length);}
        writer.Write(manifest.Chunks.Count);
        foreach(var chunk in manifest.Chunks){
            var stored=chunk.Stored;writer.Write(chunk.Partition);writer.Write(chunk.Rows);writer.Write(Number(stored.File));writer.Write(stored.Offset);writer.Write(stored.Length);writer.Write(stored.HeaderHash);
            writer.Write(stored.Dead is not null);
            if(stored.Dead is{} dead){writer.Write(Number(dead.File));writer.Write(dead.Offset);writer.Write(dead.Length);writer.Write(dead.Hash);writer.Write(dead.Count);}
        }
        writer.Flush();writer.Write(XxHash3.HashToUInt64(memory.GetBuffer().AsSpan(0,(int)memory.Length)));writer.Flush();
        var path=Path.Combine(directory,Name);var temporary=path+".new";
        using(var stream=new FileStream(temporary,FileMode.Create,FileAccess.Write,FileShare.None)){stream.Write(memory.GetBuffer().AsSpan(0,(int)memory.Length));stream.Flush(true);}
        Step?.Invoke("manifest-written");
        File.Move(temporary,path,true);Step?.Invoke("manifest-renamed");FlushDirectory(directory);
    }
    internal static Manifest? Read(string directory){
        var path=Path.Combine(directory,Name);if(!File.Exists(path)){return null;}
        var bytes=File.ReadAllBytes(path);
        if(bytes.Length<magic.Length+8||BitConverter.ToUInt64(bytes.AsSpan(bytes.Length-8))!=XxHash3.HashToUInt64(bytes.AsSpan(0,bytes.Length-8))){throw new InvalidDataException("The table manifest does not match its checksum.");}
        using var reader=new BinaryReader(new MemoryStream(bytes,0,bytes.Length-8),Encoding.UTF8);
        if(!reader.ReadBytes(magic.Length).AsSpan().SequenceEqual(magic)){throw new InvalidDataException("The table manifest has an unknown format.");}
        var owner=new Guid(reader.ReadBytes(16));var layout=reader.ReadString();var partitions=reader.ReadInt32();var version=reader.ReadInt64();var lsn=reader.ReadInt64();var next=reader.ReadInt64();
        var files=new DataFile[reader.ReadInt32()];var opened=0;
        try{
            for(;opened<files.Length;opened++){
                var name=reader.ReadString();var length=reader.ReadInt64();if(Path.GetFileName(name)!=name){throw new InvalidDataException("A data file name leaves the store directory.");}
                files[opened]=DataFile.Open(Path.Combine(directory,name),owner,length);
            }
            var chunks=new ManifestChunk[reader.ReadInt32()];
            for(var index=0;index<chunks.Length;index++){
                var partition=reader.ReadInt32();var rows=reader.ReadInt32();var file=files[reader.ReadInt32()];var offset=reader.ReadInt64();var length=reader.ReadInt32();var hash=reader.ReadUInt64();StoredDead? dead=null;
                if(reader.ReadBoolean()){dead=new(files[reader.ReadInt32()],reader.ReadInt64(),reader.ReadInt32(),reader.ReadUInt64(),reader.ReadInt32());}
                chunks[index]=new(partition,rows,new(file,offset,length,hash,dead));
            }
            return new(owner,layout,partitions,version,lsn,next,chunks);
        }catch{for(var index=0;index<opened;index++){files[index].Close();}throw;}
    }
    /// <summary>名前の差し替えとファイルの追加を、電源断のあとにも残す。Windows ではファイル自体の同期で足りるものとして扱う。</summary>
    internal static void FlushDirectory(string directory){
        if(OperatingSystem.IsWindows()){return;}
        var descriptor=open(directory,0);if(descriptor<0){throw new IOException("Cannot open the store directory for synchronization.",Marshal.GetLastPInvokeError());}
        try{if(fsync(descriptor)!=0){throw new IOException("Cannot synchronize the store directory.",Marshal.GetLastPInvokeError());}}finally{_=close(descriptor);}
    }
    [DllImport("libc",SetLastError=true)]private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)]string path,int flags);
    [DllImport("libc",SetLastError=true)]private static extern int fsync(int descriptor);
    [DllImport("libc",SetLastError=true)]private static extern int close(int descriptor);
}
