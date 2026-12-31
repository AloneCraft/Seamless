using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// 全件の列挙が、ファイルで隣り合う塊をまとめて読む置き場。片方を使っている間に、もう片方を別のスレッドで読む。
/// 読む量と、先に読む数は Benchmark/Experiments/FileReadAhead の測定で決めた。
/// </summary>
internal sealed class FileWindow:IDisposable{
    /// <summary>1回に読む量の上限。</summary>
    internal const int LargestRead=1<<20;
    /// <summary>これより狭い置き場では、まとめても速くならない。</summary>
    internal const int SmallestRead=2*RowBlocks.BlockBytes;
    /// <summary>間がこれ以下なら、飛ばさずに続けて読む。</summary>
    private const int Gap=RowBlocks.BlockBytes;
    /// <summary>まとめて読む1回分。</summary>
    internal sealed class Part{
        private const int Idle=0;
        private const int Waiting=1;
        private const int Reading=2;
        private readonly BlockFiles files;
        private readonly byte[] buffer;
        private readonly List<long> held=[];
        private readonly object done=new();
        private long start;
        private int length;
        /// <summary>頼んだ読み取りを、頼まれたスレッドと使う人の、早いほうが行う。使う人が、空いているスレッドを待ち続けることはない。</summary>
        private int state;
        private Exception? error;
        internal Part(BlockFiles files,int capacity){
            this.files=files;
            this.buffer=GC.AllocateUninitializedArray<byte>(capacity,true);
        }
        internal int Count=>this.held.Count;
        /// <summary>続きの塊なら足して、<see cref="Release"/> を呼ぶまで場所を手放さない。</summary>
        /// <param name="at">置き場の中の位置。</param>
        internal bool TryAdd(long file,int used,out int at){
            at=0;
            if(this.held.Count!=0){
                var from=file-this.start;
                // ファイルが違えば、番号が大きく離れる
                if(from<this.length||from>this.length+Gap||from+used>this.buffer.Length){
                    return false;
                }else{
                }
                at=(int)from;
            }else if(used>this.buffer.Length){
                return false;
            }else{
                this.start=file;
            }
            this.files.Hold(file);
            this.held.Add(file);
            this.length=at+used;
            return true;
        }
        /// <summary>読み取りを、別のスレッドに頼む。</summary>
        internal void ReadAside(){
            Volatile.Write(ref this.state,Waiting);
            ThreadPool.QueueUserWorkItem(static part=>part.TryRead(),this,false);
        }
        /// <summary>頼んだ読み取りの終わりを待つ。まだ始まっていなければ、自分で読む。</summary>
        internal unsafe byte* Wait(){
            // 使う人が止まっている時間。自分で読んだ分も含む
            var start=System.Diagnostics.Stopwatch.GetTimestamp();
            if(!this.TryRead()){
                this.WaitForOther();
            }else{
            }
            Interlocked.Add(ref global::Seamless.Execution.Trial.WaitTicks,System.Diagnostics.Stopwatch.GetTimestamp()-start);
            if(this.error is {} error){
                this.error=null;
                ExceptionDispatchInfo.Capture(error).Throw();
            }else{
            }
            return this.Start;
        }
        internal unsafe byte* ReadNow(){
            var start=System.Diagnostics.Stopwatch.GetTimestamp();
            this.Read();
            Interlocked.Add(ref global::Seamless.Execution.Trial.WaitTicks,System.Diagnostics.Stopwatch.GetTimestamp()-start);
            return this.Start;
        }
        private unsafe byte* Start=>(byte*)Marshal.UnsafeAddrOfPinnedArrayElement(this.buffer,0);
        private void Read()=>this.files.Read(this.buffer.AsSpan(0,this.length),this.start);
        /// <returns>自分が読んだら true。ほかの人が読んでいるか、読み終えていれば false。</returns>
        private bool TryRead(){
            if(Interlocked.CompareExchange(ref this.state,Reading,Waiting)!=Waiting){
                return false;
            }else{
            }
            try{
                this.Read();
            }catch(Exception error){
                this.error=error;
            }
            lock(this.done){
                this.state=Idle;
                Monitor.PulseAll(this.done);
            }
            return true;
        }
        private void WaitForOther(){
            lock(this.done){
                while(this.state==Reading){
                    Monitor.Wait(this.done);
                }
            }
        }
        /// <summary>使い終えた。頼んだだけで始まっていない読み取りは、やめる。</summary>
        internal void Release(){
            if(Interlocked.CompareExchange(ref this.state,Idle,Waiting)!=Waiting){
                this.WaitForOther();
            }else{
            }
            this.error=null;
            foreach(var file in this.held){
                this.files.Release(file);
            }
            this.held.Clear();
            this.length=0;
        }
    }
    internal Part Current{get;private set;}
    internal Part Next{get;private set;}
    internal FileWindow(BlockFiles files,int capacity){
        this.Current=new(files,capacity);
        this.Next=new(files,capacity);
    }
    internal void Swap()=>(this.Current,this.Next)=(this.Next,this.Current);
    public void Dispose(){
        this.Current.Release();
        this.Next.Release();
    }
}
