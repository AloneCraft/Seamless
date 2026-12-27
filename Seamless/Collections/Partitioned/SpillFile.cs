using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Win32.SafeHandles;
using Seamless.Execution;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// メモリの上限から溢れた塊の置き場。一時ファイルなので、閉じると消える。
/// 書いた塊は書き換えない。塊の行がすべて不要になったら、その場所を同じ大きさの別の塊に使う。
/// 複数のスレッドから使ってよい。錠は空き場所を選ぶ間だけ持ち、読み書きの間は持たない。
/// </summary>
internal sealed class SpillFile:IDisposable{
    private struct Pin{
        public int Readers;
        /// <summary>読んでいる間に不要になった塊の大きさ。0なら、まだ使っている。</summary>
        public int Freed;
    }
    /// <summary>試験のとき、読み書きの直前に割り込んで、ほかの人の処理と順番を入れ替える。</summary>
    internal static Action? BeforeAccess{get;set;}
    private readonly object gate=new();
    private readonly ResourceBudget budget;
    private readonly ResourceReservation disk;
    internal const string Prefix="spill-";
    private readonly System.Collections.Generic.Dictionary<int,Stack<long>> free=[];
    private readonly System.Collections.Generic.Dictionary<long,Pin> pins=[];
    private SafeFileHandle? handle;
    private long end;
    internal string Path{get;}
    internal SpillFile(string directory,ResourceBudget budget){
        this.Path=System.IO.Path.Combine(directory,Prefix+Guid.NewGuid().ToString("N")+".tmp");
        this.budget=budget;
        this.disk=budget.ReserveTemporaryStorage(0);
    }
    /// <param name="size">塊の大きさ。中身がこれより短くても、場所はこの大きさで取る。</param>
    internal long Write(ReadOnlySpan<byte> data,int size){
        var at=this.Allocate(size);
        try{
            BeforeAccess?.Invoke();
            RandomAccess.Write(this.handle!,data,at);
        }catch{
            this.Free(at,size);
            throw;
        }
        return at;
    }
    /// <summary>この大きさの塊を、上限を超えずに書けるか。</summary>
    internal bool HasRoom(int size){
        lock(this.gate){
            return this.free.TryGetValue(size,out var places)&&places.Count!=0||this.budget.AvailableTemporaryStorageBytes>=size;
        }
    }
    private long Allocate(int size){
        lock(this.gate){
            this.handle??=File.OpenHandle(this.Path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,FileOptions.DeleteOnClose|FileOptions.RandomAccess);
            if(this.free.TryGetValue(size,out var places)&&places.TryPop(out var at)){
                return at;
            }else{
                at=this.end;
                this.disk.Resize(checked(this.end+size));
                this.end+=size;
                return at;
            }
        }
    }
    internal void Read(Span<byte> to,long at){
        BeforeAccess?.Invoke();
        while(!to.IsEmpty){
            var read=RandomAccess.Read(this.handle!,to,at);
            if(read==0){
                throw new EndOfStreamException("The spill file ends before the row it should hold.");
            }
            to=to[read..];
            at+=read;
        }
    }
    /// <summary>表の錠を離した後も塊を読めるように、<see cref="Release"/> を呼ぶまで場所を使い回さない。</summary>
    internal void Hold(long at){
        lock(this.gate){
            this.pins.TryGetValue(at,out var pin);
            pin.Readers++;
            this.pins[at]=pin;
        }
    }
    internal void Release(long at){
        lock(this.gate){
            var pin=this.pins[at];
            pin.Readers--;
            if(pin.Readers!=0){
                this.pins[at]=pin;
            }else{
                this.pins.Remove(at);
                if(pin.Freed!=0){
                    this.Push(at,pin.Freed);
                }else{
                }
            }
        }
    }
    internal void Free(long at,int size){
        lock(this.gate){
            if(this.pins.TryGetValue(at,out var pin)){
                pin.Freed=size;
                this.pins[at]=pin;
            }else{
                this.Push(at,size);
            }
        }
    }
    private void Push(long at,int size){
        if(!this.free.TryGetValue(size,out var places)){
            places=new();
            this.free.Add(size,places);
        }else{
        }
        places.Push(at);
    }
    public void Dispose(){
        this.handle?.Dispose();
        this.disk.Dispose();
    }
}
