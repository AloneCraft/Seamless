using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Seamless.Execution;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// メモリマップした一時ファイルに置く索引の置き場。閉じるとファイルは消える。大きめのファイルから順に切り分け、返された場所は同じ大きさの索引に使い回す。
/// 使った量はディスクの上限で数える。OS がファイルの中身を載せるのに使うメモリは、ストアのメモリの上限では数えられない。
/// 1つのスレッドからだけ使う。
/// </summary>
internal sealed unsafe class MappedIndexFile:IDisposable{
    internal const string Prefix="index-";
    private const int PageBytes=1<<12;
    private const long FirstFileBytes=1L<<18;
    private const long LargestStep=1L<<24;
    private sealed class Section(SafeFileHandle handle,MemoryMappedFile map,MemoryMappedViewAccessor view):IDisposable{
        public void Dispose(){
            // 消すファイルなので、書き切るのを待たない。先に外しておくと、view を閉じるときの書き出しが起きない
            view.SafeMemoryMappedViewHandle.ReleasePointer();
            view.SafeMemoryMappedViewHandle.Dispose();
            view.Dispose();
            map.Dispose();
            handle.Dispose();
        }
    }
    private readonly string directory;
    private readonly ResourceReservation disk;
    private readonly List<Section> sections=[];
    private readonly System.Collections.Generic.Dictionary<long,Stack<nint>> free=[];
    /// <summary>ほかの表のファイルと見分けるための番号。</summary>
    private readonly string id=Guid.NewGuid().ToString("N");
    private byte* next;
    private long left;
    private long fileBytes;
    internal MappedIndexFile(string directory,ResourceReservation disk){
        this.directory=directory;
        this.disk=disk;
    }
    /// <summary>中身が0の場所を取る。</summary>
    /// <param name="bytes">2のべき乗。</param>
    internal nint Allocate(long bytes){
        if(this.free.TryGetValue(bytes,out var places)&&places.TryPop(out var place)){
            NativeMemory.Clear((void*)place,(nuint)bytes);
            return place;
        }else{
        }
        var skip=this.SkipFor(bytes);
        if(this.left<skip+bytes){
            this.Open(bytes);
            skip=0;
        }else{
        }
        var at=this.next+skip;
        this.next=at+bytes;
        this.left-=skip+bytes;
        return (nint)at;
    }
    /// <summary>ページより大きい索引はページの先頭から、小さい索引は自分の大きさの倍数の位置から始める。そのために空ける量。</summary>
    private long SkipFor(long bytes){
        var align=Math.Min(bytes,PageBytes);
        return (align-((long)this.next&(align-1)))&(align-1);
    }
    /// <summary>ファイルを足さずに、この大きさの場所を取れるか。</summary>
    internal bool HasRoom(long bytes)=>this.free.TryGetValue(bytes,out var places)&&places.Count!=0||this.left>=this.SkipFor(bytes)+bytes;
    /// <summary>この置き場が作ったファイルか。</summary>
    internal bool Owns(string path)=>Path.GetFileName(path).StartsWith(Prefix+this.id,StringComparison.Ordinal);
    internal void Free(nint place,long bytes){
        if(!this.free.TryGetValue(bytes,out var places)){
            places=new();
            this.free.Add(bytes,places);
        }else{
        }
        places.Push(place);
    }
    /// <summary>次のファイルを開く。使っている量に合わせて大きくし、ファイルの数を増やさない。</summary>
    private void Open(long bytes){
        var size=Math.Max(Math.Max(bytes,PageBytes),Math.Clamp(this.fileBytes,FirstFileBytes,LargestStep));
        this.disk.Resize(checked(this.fileBytes+size));
        SafeFileHandle? handle=null;
        MemoryMappedFile? map=null;
        MemoryMappedViewAccessor? view=null;
        byte* start=null;
        try{
            // ディスクの場所を先に取る。取らずに書くと、ディスクが一杯のときに、例外にならずプログラムごと落ちる
            handle=File.OpenHandle(Path.Combine(this.directory,Prefix+this.id+"-"+Guid.NewGuid().ToString("N")+".tmp"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,FileOptions.DeleteOnClose,size);
            map=MemoryMappedFile.CreateFromFile(handle,null,size,MemoryMappedFileAccess.ReadWrite,HandleInheritability.None,true);
            view=map.CreateViewAccessor(0,size,MemoryMappedFileAccess.ReadWrite);
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref start);
            start+=view.PointerOffset;
        }catch{
            view?.Dispose();
            map?.Dispose();
            handle?.Dispose();
            this.disk.Resize(this.fileBytes);
            throw;
        }
        this.sections.Add(new(handle,map,view));
        this.fileBytes+=size;
        this.next=start;
        this.left=size;
    }
    public void Dispose(){
        foreach(var section in this.sections){
            section.Dispose();
        }
        this.sections.Clear();
        this.free.Clear();
        this.left=0;
        this.disk.Dispose();
    }
}
