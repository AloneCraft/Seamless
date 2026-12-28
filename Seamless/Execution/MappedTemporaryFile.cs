using System;
using System.IO;
using System.IO.MemoryMappedFiles;
namespace Seamless.Execution;
/// <summary>
/// 続けて伸びる一時ファイルを、メモリと同じように読み書きする。大きさはディスクの上限で数え、閉じると消える。
/// OS がファイルの中身を載せるのに使うメモリは、実行のメモリの上限では数えられない。
/// 伸ばすと先頭の場所が変わるので、伸ばす前に取った場所は使えない。1つのスレッドからだけ使う。
/// </summary>
internal sealed unsafe class MappedTemporaryFile:IDisposable{
    private const long LargestStep=1L<<24;
    private readonly ExecutionScope scope;
    private readonly TemporaryFile file;
    private readonly ResourceBudget budget;
    private MemoryMappedFile? map;
    private MemoryMappedViewAccessor? view;
    /// <param name="file">空の一時ファイル。これを閉じるときに一緒に閉じる。</param>
    /// <param name="bytes">最初の大きさ。中身は0。</param>
    internal MappedTemporaryFile(ExecutionScope scope,TemporaryFile file,long bytes){
        this.scope=scope;
        this.budget=scope.Budget;
        this.file=file;
        try{
            this.Extend(bytes,bytes);
            scope.Own(this);
        }catch{
            this.Dispose();
            throw;
        }
    }
    internal byte* Start{get;private set;}
    internal long Capacity{get;private set;}
    /// <summary>少なくともこの大きさにする。伸ばす回数が増えすぎないように、上限に余裕があれば倍にする。</summary>
    internal void EnsureCapacity(long bytes){
        if(bytes>this.Capacity){
            this.Extend(bytes,Math.Max(bytes,this.Capacity+Math.Min(this.Capacity,LargestStep)));
        }else{
        }
    }
    private void Extend(long least,long most){
        while(!this.file.TryAllocate(most)){
            if(most==least){
                throw new ResourceLimitException(ResourceLimitKind.TemporaryStorage,least-this.Capacity,this.budget.TemporaryStorageLimitBytes);
            }else{
                most=Math.Max(least,this.Capacity+(most-this.Capacity)/2);
            }
        }
        var map=MemoryMappedFile.CreateFromFile(this.file.Handle,null,most,MemoryMappedFileAccess.ReadWrite,HandleInheritability.None,true);
        MemoryMappedViewAccessor view;
        try{
            view=map.CreateViewAccessor(0,most,MemoryMappedFileAccess.ReadWrite);
        }catch{
            map.Dispose();
            throw;
        }
        this.Unmap();
        this.map=map;
        this.view=view;
        byte* start=null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref start);
        this.Start=start+view.PointerOffset;
        this.Capacity=most;
    }
    private void Unmap(){
        if(this.view is null){
            return;
        }else{
        }
        this.Start=null;
        // 消すファイルなので、書き切るのを待たない。先に外しておくと、view を閉じるときの書き出しが起きない
        this.view.SafeMemoryMappedViewHandle.ReleasePointer();
        this.view.SafeMemoryMappedViewHandle.Dispose();
        this.view.Dispose();
        this.map!.Dispose();
        this.view=null;
    }
    public void Dispose(){
        try{
            this.Unmap();
        }finally{
            this.file.Dispose();
            this.scope.Release(this);
        }
    }
}
