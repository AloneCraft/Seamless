using System;
using System.Diagnostics;
using System.Threading;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// ハッシュの範囲ごとの錠。1つの行の操作の間だけ持ち、ファイルの読み書きや、表の錠を待つ間は持たない。同時に2つは持たない。
/// 読む人は何人でも、書く人は1人。待っている書く人がいれば、新しく来た読む人は待つ。
/// </summary>
internal sealed class RangeLocks{
    private const long Waiting=1L<<30;
    private const long Writer=1L<<31;
    /// <summary>上の32ビットは、書く人が終わるたびに1つ増える番号。</summary>
    private const long Turn=1L<<32;
    private const long Users=Turn-1;
    /// <summary>これより多い範囲では、隣の錠と同じキャッシュラインに載せる。たくさんあれば、隣どうしを同時に使うことは少ない。</summary>
    private const int Bytes=1<<17;
    /// <summary>下の30ビットは読んでいる人の数。</summary>
    private readonly long[] states;
    private readonly int stride;
    private long waits;
    private long waitedTicks;
    internal RangeLocks(int count){
        this.stride=Math.Clamp(Bytes/8/count,1,16);
        this.states=new long[(count+1)*this.stride];
    }
    internal LockWaits Waits=>new(Interlocked.Read(ref this.waits),Stopwatch.GetElapsedTime(0,Interlocked.Read(ref this.waitedTicks)));
    private ref long State(int range)=>ref this.states[(range+1)*this.stride-1];
    internal void EnterRead(int range){
        ref var state=ref this.State(range);
        var seen=Volatile.Read(ref state);
        if((seen&(Writer|Waiting))!=0||Interlocked.CompareExchange(ref state,seen+1,seen)!=seen){
            this.WaitToRead(ref state);
        }else{
        }
    }
    internal void ExitRead(int range)=>Interlocked.Decrement(ref this.State(range));
    /// <summary>
    /// 錠を取らずに読み始める。読み終えたら <see cref="IsUnchanged"/> で確かめ、違っていれば読んだ内容を捨てる。書いている人がいれば false。
    /// </summary>
    internal bool TryPeek(int range,out long seen){
        seen=Volatile.Read(ref this.State(range))&~(Writer-1);
        return (seen&Writer)==0;
    }
    /// <summary>読み始めてから、誰も書いていないか。</summary>
    internal bool IsUnchanged(int range,long seen){
        Volatile.ReadBarrier();
        return (this.State(range)&~(Writer-1))==seen;
    }
    internal void EnterWrite(int range){
        ref var state=ref this.State(range);
        var seen=Volatile.Read(ref state);
        if((seen&Users)!=0||Interlocked.CompareExchange(ref state,seen|Writer,seen)!=seen){
            this.WaitToWrite(ref state);
        }else{
        }
    }
    /// <summary>待っている人が付けた印は残す。</summary>
    internal void ExitWrite(int range)=>Interlocked.Add(ref this.State(range),Turn-Writer);
    private void WaitToRead(ref long state){
        var start=Stopwatch.GetTimestamp();
        var spinner=new SpinWait();
        while(true){
            var seen=Volatile.Read(ref state);
            if((seen&(Writer|Waiting))==0){
                if(Interlocked.CompareExchange(ref state,seen+1,seen)==seen){
                    break;
                }else{
                }
            }else{
                // 相手は1行を扱う間しか持たないので、寝ずに譲りながら待つ
                spinner.SpinOnce(-1);
            }
        }
        this.Waited(start);
    }
    private void WaitToWrite(ref long state){
        var start=Stopwatch.GetTimestamp();
        var spinner=new SpinWait();
        while(true){
            var seen=Volatile.Read(ref state);
            if((seen&Users&~Waiting)==0){
                if(Interlocked.CompareExchange(ref state,seen&~Users|Writer,seen)==seen){
                    break;
                }else{
                }
            }else{
                if((seen&Waiting)==0){
                    Interlocked.CompareExchange(ref state,seen|Waiting,seen);
                }else{
                }
                spinner.SpinOnce(-1);
            }
        }
        this.Waited(start);
    }
    private void Waited(long start){
        Interlocked.Increment(ref this.waits);
        Interlocked.Add(ref this.waitedTicks,Stopwatch.GetTimestamp()-start);
    }
}
