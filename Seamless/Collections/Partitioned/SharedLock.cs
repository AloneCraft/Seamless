using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
namespace Seamless.Collections.Partitioned;
/// <summary>錠を待った回数と時間の合計。</summary>
public readonly record struct LockWaits(long Count,TimeSpan Time);
/// <summary>コアごとに分けて数える値。隣の値と同じキャッシュラインに載らない。</summary>
[StructLayout(LayoutKind.Explicit,Size=128)]internal struct PaddedLong{
    [FieldOffset(64)]public long Value;
}
/// <summary>
/// 読む人は何人でも、書く人は1人だけ入れる錠。入ったスレッドが出る。
/// 読む人の数はコアごとに分けて数えるので、読む人どうしは同じ場所を書き合わない。
/// </summary>
/// <remarks>
/// 書く人が待ち始めたら、新しく来た読む人は待つ。書く人が出るときは、待っていた読む人を全員入れてから次の書く人に渡すので、どちらも待たされ続けない。
/// </remarks>
internal sealed class SharedLock{
    /// <summary>寝て待つ前に確かめる回数。短い使用区間なら、この間に空く。</summary>
    private const int Spins=300;
    /// <summary>コアごとの、読んでいる人の数。</summary>
    private readonly PaddedLong[] slots=new PaddedLong[BitOperations.RoundUpToPowerOf2((uint)Environment.ProcessorCount)];
    private readonly object writers=new();
    private readonly object gate=new();
    private readonly object drained=new();
    /// <summary>書く人が使っているか、読む人が出るのを待っていれば1。</summary>
    private int closed;
    /// <summary>書く人が寝て待っていれば1。読む人は、このときだけ起こす。</summary>
    private int asleep;
    private int waitingReaders;
    private long turn;
    private long waits;
    private long waitedTicks;
    /// <summary><see cref="EnterRead"/> が返す番号の数。</summary>
    internal int Slots=>this.slots.Length;
    internal LockWaits Waits=>new(Interlocked.Read(ref this.waits),Stopwatch.GetElapsedTime(0,Interlocked.Read(ref this.waitedTicks)));
    /// <returns>出るときに渡す番号。途中で別のコアに移っても、同じ場所から減らす。</returns>
    internal int EnterRead(){
        if(this.TryEnterRead(out var slot)){
            return slot;
        }else{
            return this.WaitToRead();
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private bool TryEnterRead(out int slot){
        slot=Thread.GetCurrentProcessorId()&(this.slots.Length-1);
        Interlocked.Increment(ref this.slots[slot].Value);
        if(Volatile.Read(ref this.closed)==0){
            return true;
        }else{
            this.ExitRead(slot);
            return false;
        }
    }
    private int WaitToRead(){
        var start=Stopwatch.GetTimestamp();
        for(var i=0;i<Spins;i++){
            Thread.SpinWait(1);
            if(Volatile.Read(ref this.closed)==0&&this.TryEnterRead(out var slot)){
                this.Waited(start);
                return slot;
            }else{
            }
        }
        lock(this.gate){
            if(this.closed==0){
                Interlocked.Increment(ref this.slots[0].Value);
            }else{
                // 書く人が出るときに、待っている人の分を数えておいてくれる
                this.waitingReaders++;
                for(var before=this.turn;this.turn==before;){
                    Monitor.Wait(this.gate);
                }
            }
        }
        this.Waited(start);
        return 0;
    }
    internal void ExitRead(int slot){
        Interlocked.Decrement(ref this.slots[slot].Value);
        if(Volatile.Read(ref this.asleep)!=0){
            lock(this.drained){
                Monitor.PulseAll(this.drained);
            }
        }else{
        }
    }
    internal void EnterWrite(){
        var start=0L;
        if(!Monitor.TryEnter(this.writers)){
            start=Stopwatch.GetTimestamp();
            Monitor.Enter(this.writers);
        }else{
        }
        this.Shut();
        if(!this.IsDrained()){
            if(start==0){
                start=Stopwatch.GetTimestamp();
            }else{
            }
            for(var i=0;i<Spins&&!this.IsDrained();i++){
                Thread.SpinWait(1);
            }
            if(!this.IsDrained()){
                lock(this.drained){
                    // 読む人は、数を減らしてから印を見る。ここは、印を付けてから数を見る
                    Interlocked.Exchange(ref this.asleep,1);
                    while(!this.IsDrained()){
                        Monitor.Wait(this.drained);
                    }
                    this.asleep=0;
                }
            }else{
            }
        }else{
        }
        if(start!=0){
            this.Waited(start);
        }else{
        }
    }
    /// <summary>書く人が使っているか、待っているか。</summary>
    internal bool IsClosed=>Volatile.Read(ref this.closed)!=0;
    /// <summary>このスレッドが、書く側で持っているか。</summary>
    internal bool IsHeldForWrite=>Monitor.IsEntered(this.writers);
    /// <summary>ほかの人が使っていれば、待たずに false。もう持っているスレッドが呼んではいけない。</summary>
    internal bool TryEnterWrite(){
        if(!Monitor.TryEnter(this.writers)){
            return false;
        }else{
        }
        if(!this.IsDrained()){
            Monitor.Exit(this.writers);
            return false;
        }else{
        }
        this.Shut();
        if(this.IsDrained()){
            return true;
        }else{
            this.ExitWrite();
            return false;
        }
    }
    /// <summary>新しい人を止めて、使っている人が出るのを少しだけ待つ。出なければ、取らずに false。もう持っているスレッドが呼んではいけない。</summary>
    internal bool TryEnterWrite(int milliseconds){
        if(!Monitor.TryEnter(this.writers,milliseconds)){
            return false;
        }else{
        }
        this.Shut();
        var start=Stopwatch.GetTimestamp();
        while(!this.IsDrained()){
            if(Stopwatch.GetElapsedTime(start).TotalMilliseconds>=milliseconds){
                this.ExitWrite();
                return false;
            }else{
                Thread.Yield();
            }
        }
        return true;
    }
    internal void ExitWrite(){
        lock(this.gate){
            if(this.waitingReaders!=0){
                Interlocked.Add(ref this.slots[0].Value,this.waitingReaders);
                this.waitingReaders=0;
                this.turn++;
                Monitor.PulseAll(this.gate);
            }else{
            }
            Volatile.Write(ref this.closed,0);
        }
        Monitor.Exit(this.writers);
    }
    private void Shut(){
        lock(this.gate){
            // 読む人は、数を増やしてから印を見る。ここは、印を付けてから数を見る。どちらかは必ず相手に気づく
            Interlocked.Exchange(ref this.closed,1);
        }
    }
    private bool IsDrained(){
        foreach(ref var slot in this.slots.AsSpan()){
            if(Volatile.Read(ref slot.Value)!=0){
                return false;
            }else{
            }
        }
        return true;
    }
    private void Waited(long start){
        Interlocked.Increment(ref this.waits);
        Interlocked.Add(ref this.waitedTicks,Stopwatch.GetTimestamp()-start);
    }
}
/// <summary>1つのスレッドが同時に始められる使用区間を1つにする。2つ目を許すと、互いに待ち続けることがある。</summary>
internal static class ThreadUsage{
    [ThreadStatic]private static object? current;
    internal static void Begin(object usage){
        Check();
        current=usage;
    }
    internal static void Check(){
        if(current is not null){
            throw new InvalidOperationException("This thread is already using a shared table. Finish that use before starting another, or enumerate through the object it returned.");
        }else{
        }
    }
    internal static void CheckOwner(object usage){
        if(current!=usage){
            throw new InvalidOperationException("A shared table must be released by the thread that started using it.");
        }else{
        }
    }
    internal static void End()=>current=null;
}
