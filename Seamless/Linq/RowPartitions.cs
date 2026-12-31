using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Seamless.Execution;
namespace Seamless.Linq;
/// <summary>
/// 途中結果の行を、いくつかの組に分けて1本の一時ファイルに書く。組ごとに置き場を持ち、一杯になった順に続けて書くので、
/// 書くときも、組を1つずつ読むときも、まとまった量をまっすぐ読み書きする。組の中の行は、足した順に返る。1つのスレッドからだけ使う。
/// </summary>
internal sealed class RowPartitions<T>:IDisposable{
    private const int LargestChunk=1<<18;
    private const int SmallestChunk=1<<12;
    private readonly ExecutionScope scope;
    private readonly global::Seamless.Execution.Codecs.IAdapter<T> codec;
    private readonly TemporaryFile file;
    private readonly int chunk;
    private readonly OwnedBuffer?[] buffers;
    private readonly int[] used;
    private readonly List<(long At,int Length)>[] places;
    /// <summary>塊をまたぐ行を、組み立てる所。</summary>
    private OwnedBuffer? whole;
    private long end;
    private bool disposed;
    internal RowPartitions(ExecutionScope scope,int count){
        this.scope=scope;
        this.codec=scope.Codecs.GetOriginal<T>();
        // 置き場の全部で、空いているメモリの4分の1まで
        this.chunk=(int)Math.Clamp(scope.Budget.AvailableMemoryBytes/4/count,SmallestChunk,LargestChunk)&-SmallestChunk;
        this.buffers=new OwnedBuffer?[count];
        this.used=new int[count];
        this.places=new List<(long,int)>[count];
        for(var i=0;i<count;i++){
            this.places[i]=[];
        }
        this.file=scope.CreateTemporaryFile();
        try{
            scope.Own(this);
        }catch{
            this.Dispose();
            throw;
        }
    }
    internal int Count=>this.places.Length;
    internal void Add(int part,T row){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        this.scope.ThrowIfUnavailable();
        var length=this.codec.GetEncodedLength(row);
        var buffer=this.buffers[part]??=this.scope.Rent(this.chunk);
        var used=this.used[part];
        if(this.chunk-used>=4+length){
            this.Encode(row,buffer.Memory.Span.Slice(used,4+length));
            this.used[part]=used+4+length;
            return;
        }else{
        }
        var bytes=this.Whole(checked(4+length));
        this.Encode(row,bytes);
        while(!bytes.IsEmpty){
            if(this.used[part]==this.chunk){
                this.Write(part);
            }else{
            }
            var some=bytes[..Math.Min(bytes.Length,this.chunk-this.used[part])];
            some.CopyTo(buffer.Memory.Span[this.used[part]..]);
            this.used[part]+=some.Length;
            bytes=bytes[some.Length..];
        }
    }
    private void Encode(T row,Span<byte> to){
        to.Clear();
        MemoryMarshal.Write(to,to.Length-4);
        this.codec.Encode(row,to[4..]);
    }
    private Span<byte> Whole(int length){
        if(this.whole is null||this.whole.Memory.Length<length){
            this.whole?.Dispose();
            this.whole=null;
            this.whole=this.scope.Rent(length);
        }else{
        }
        return this.whole.Memory.Span[..length];
    }
    private void Write(int part){
        if(this.used[part]==0){
            return;
        }else{
        }
        this.file.Position=this.end;
        this.file.Write(this.buffers[part]!.Memory.Span[..this.used[part]]);
        this.places[part].Add((this.end,this.used[part]));
        this.end+=this.used[part];
        this.used[part]=0;
    }
    /// <summary>1つの組を書き終えた。残りを書いて、置き場を返す。</summary>
    internal void Finish(int part){
        this.Write(part);
        this.buffers[part]?.Dispose();
        this.buffers[part]=null;
    }
    /// <summary>全部の組を書き終えた。</summary>
    internal void Finish(){
        for(var i=0;i<this.Count;i++){
            this.Finish(i);
        }
    }
    internal Reader Read(int part)=>new(this,this.places[part]);
    public void Dispose(){
        if(this.disposed){
            return;
        }else{
        }
        this.disposed=true;
        try{
            this.file.Dispose();
        }finally{
            foreach(var buffer in this.buffers){
                buffer?.Dispose();
            }
            this.whole?.Dispose();
            this.scope.Release(this);
        }
    }
    /// <summary>1つの組を、足した順に読む。</summary>
    internal sealed class Reader(RowPartitions<T> owner,List<(long At,int Length)> places):IDisposable{
        private OwnedBuffer? buffer;
        private int next;
        private int at;
        private int length;
        internal T Current{get;private set;}=default!;
        internal bool MoveNext(){
            ObjectDisposedException.ThrowIf(owner.disposed,owner);
            owner.scope.ThrowIfUnavailable();
            if(this.at==this.length&&!this.Load()){
                this.Current=default!;
                return false;
            }else{
            }
            var rest=this.buffer!.Memory.Span[this.at..this.length];
            if(rest.Length>=4){
                var size=MemoryMarshal.Read<int>(rest);
                if(rest.Length-4>=size){
                    this.at+=4+size;
                    this.Current=owner.codec.Decode(rest.Slice(4,size));
                    return true;
                }else{
                }
            }else{
            }
            Span<byte> head=stackalloc byte[4];
            this.Copy(head);
            var bytes=owner.Whole(MemoryMarshal.Read<int>(head));
            this.Copy(bytes);
            this.Current=owner.codec.Decode(bytes);
            return true;
        }
        private void Copy(Span<byte> to){
            while(!to.IsEmpty){
                if(this.at==this.length&&!this.Load()){
                    throw new System.IO.EndOfStreamException("The temporary file ends before the row it should hold.");
                }else{
                }
                var some=this.buffer!.Memory.Span[this.at..this.length];
                some=some[..Math.Min(some.Length,to.Length)];
                some.CopyTo(to);
                this.at+=some.Length;
                to=to[some.Length..];
            }
        }
        private bool Load(){
            if(this.next==places.Count){
                return false;
            }else{
            }
            this.buffer??=owner.scope.Rent(owner.chunk);
            var (from,length)=places[this.next];
            this.next++;
            owner.file.Position=from;
            owner.file.ReadExactly(this.buffer.Memory.Span[..length]);
            this.at=0;
            this.length=length;
            return true;
        }
        public void Dispose()=>this.buffer?.Dispose();
    }
}
