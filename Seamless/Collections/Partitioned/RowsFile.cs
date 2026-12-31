using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Hashing;
using Microsoft.Win32.SafeHandles;
using Seamless.Execution;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// 保存した塊を続けて置くファイル。先頭に、印、形式の番号、表の番号、ファイルの番号を置く。書き終えたファイルは書き換えない。
/// </summary>
internal sealed class RowsFile:IDisposable{
    internal const int HeaderBytes=48;
    private static ReadOnlySpan<byte> Mark=>"SeamRows"u8;
    private readonly string path;
    private readonly ResourceReservation disk;
    private SafeFileHandle? handle;
    private bool writable;
    internal long Number{get;}
    /// <summary>書いた量。次の塊を置く位置でもある。</summary>
    internal long Length{get;private set;}
    /// <summary>この表の中での場所の番号の始まり。<see cref="BlockFiles"/> が決める。</summary>
    internal long Base{get;set;}
    /// <summary>このファイルを指している塊と、読んでいる途中の人の数。<see cref="BlockFiles"/> の錠で守る。</summary>
    internal int Users{get;set;}
    private RowsFile(string path,long number,ResourceBudget budget){
        this.path=path;
        this.Number=number;
        this.disk=budget.ReserveTemporaryStorage(0);
    }
    /// <summary>新しいファイルを作る。同じ名前のファイルがあれば例外。</summary>
    internal static RowsFile Create(string path,Guid table,long number,ResourceBudget budget){
        var file=new RowsFile(path,number,budget);
        try{
            file.disk.Add(HeaderBytes);
            file.handle=File.OpenHandle(path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.Read|FileShare.Delete);
            file.writable=true;
            RandomAccess.Write(file.handle,HeaderOf(table,number),0);
            file.Length=HeaderBytes;
            return file;
        }catch{
            file.Abandon();
            throw;
        }
    }
    /// <summary>保存したファイルを読むために開く。長さと先頭が一覧と違えば例外。塊の中身は、読む人が確かめる。</summary>
    internal static RowsFile Open(string path,Guid table,long number,long length,ResourceBudget budget){
        var file=new RowsFile(path,number,budget);
        try{
            file.handle=File.OpenHandle(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete,FileOptions.RandomAccess);
            var found=RandomAccess.GetLength(file.handle);
            if(found!=length){
                throw SavedTable.Broken(path,$"長さは {length} バイトのはずですが、{found} バイトです。");
            }else{
            }
            file.Length=length;
            Span<byte> header=stackalloc byte[HeaderBytes];
            file.Read(header,0);
            if(!header[..Mark.Length].SequenceEqual(Mark)){
                throw SavedTable.Broken(path,"先頭の印が違います。");
            }else if(BinaryPrimitives.ReadInt32LittleEndian(header[8..]) is var format and not SavedTable.Format){
                throw SavedTable.WrongFormat(path,format);
            }else if(!header.SequenceEqual(HeaderOf(table,number))){
                throw SavedTable.Broken(path,"表の番号かファイルの番号が違います。");
            }else{
            }
            file.disk.Add(length);
            lock(Trial.Files){Trial.Files.Add(new(file));}
            return file;
        }catch(Exception error) when(error is FileNotFoundException or DirectoryNotFoundException){
            file.Dispose();
            throw SavedTable.Missing(path,error);
        }catch{
            file.Dispose();
            throw;
        }
    }
    private static byte[] HeaderOf(Guid table,long number){
        var header=new byte[HeaderBytes];
        Mark.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8),SavedTable.Format);
        table.TryWriteBytes(header.AsSpan(16));
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(32),number);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(40),XxHash3.HashToUInt64(header.AsSpan(0,40)));
        return header;
    }
    /// <returns>書いた位置。</returns>
    internal long Append(ReadOnlySpan<byte> data){
        this.disk.Add(data.Length);
        var at=this.Length;
        RandomAccess.Write(this.handle!,data,at);
        this.Length=at+data.Length;
        return at;
    }
    private bool closedForTrial;
    internal void CloseForTrial(){
        if(this.handle is {IsClosed:false}){this.handle.Dispose();this.closedForTrial=true;}
    }
    internal void OpenForTrial(){
        if(this.closedForTrial){this.handle=File.OpenHandle(this.path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete,FileOptions.RandomAccess);this.closedForTrial=false;}
    }
    internal void Read(Span<byte> to,long at){
        var start=System.Diagnostics.Stopwatch.GetTimestamp();
        this.ReadCore(to,at);
        System.Threading.Interlocked.Add(ref Trial.ReadTicks,System.Diagnostics.Stopwatch.GetTimestamp()-start);
    }
    private void ReadCore(Span<byte> to,long at){
        while(!to.IsEmpty){
            var read=RandomAccess.Read(this.handle!,to,at);
            if(read==0){
                throw SavedTable.Broken(this.path,"途中で終わっています。");
            }else{
            }
            to=to[read..];
            at+=read;
        }
    }
    /// <summary>電源が落ちても残るように書き出す。</summary>
    internal void Sync()=>RandomAccess.FlushToDisk(this.handle!);
    /// <summary>
    /// 書き終えた後は、読むだけの形で開き直す。Windows では、書ける形で開いたままにすると、ほかのプログラムが普通の読み方で開けない。
    /// </summary>
    internal void Seal(){
        if(this.writable){
            // 開けなければ前のまま使えるように、新しく開いてから前のものを閉じる
            var read=File.OpenHandle(this.path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete,FileOptions.RandomAccess);
            this.handle!.Dispose();
            this.handle=read;
            this.writable=false;
        }else{
        }
    }
    /// <summary>閉じて消す。ほかのプログラムが開いていて消せなければ false。</summary>
    internal bool TryDelete(){
        this.handle?.Dispose();
        if(SavedTable.TryDelete(this.path)){
            this.disk.Dispose();
            return true;
        }else{
            return false;
        }
    }
    /// <summary>作りかけのファイルを片付ける。ここで消せなくても一覧にはないので、後の片付けで消える。</summary>
    private void Abandon(){
        if(this.handle is not null){
            this.TryDelete();
        }else{
        }
        this.Dispose();
    }
    public void Dispose(){
        this.handle?.Dispose();
        this.disk.Dispose();
    }
}
