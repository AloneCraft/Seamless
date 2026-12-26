using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Seamless.Execution;
namespace Seamless.Collections.Partitioned;
internal sealed unsafe partial class RowTable<TKey,TRow,TItem,TStrategy,TLock>{
    /// <summary>1つの使用区間で、後からメモリへ戻すために覚えておく行の、合計の上限。</summary>
    private const int RememberBytes=BlockBytes;
    /// <summary>メモリへ戻せなかった行がこの数になったら、待ってでも戻す。</summary>
    private const int MissedRows=1024;
    private int missedRows;
    /// <summary>表を使い始めてから使い終わるまでの、その人だけの状態。読む人どうしが同じ置き場を使わないようにする。</summary>
    internal sealed class Usage{
        /// <summary>このスレッドが次に使うもの。短い使用区間のたびに作ると、ごみ集めで全員が止まる。</summary>
        [ThreadStatic]private static Usage? spare;
        /// <summary>表を変えてよいか。錠なしの表では、いつも変えてよい。</summary>
        public bool Writes;
        public int Slot;
        /// <summary>ファイルから読んだ1行。</summary>
        public byte* Loaded;
        public int LoadedCapacity;
        public long LoadedBlock;
        public int LoadedOffset;
        /// <summary>ファイルから読んだ塊。</summary>
        public byte* Work;
        public int WorkCapacity;
        /// <summary>ファイルから行や塊を読んだ回数。</summary>
        public long FileReads;
        public readonly List<LookupStep> Steps=[];
        /// <summary>予算から借りた量と、そのうちまだ使っていない量。</summary>
        public long Charged;
        public long Spare;
        /// <summary>覚えた行を写す場所の分も、借りてあるか。</summary>
        public bool CanRemember;
        public readonly List<LiveCursor> Cursors=[];
        public byte[]? Remembered;
        public int RememberedBytes;
        public readonly List<(ulong Hash,long Address,long Block,int At)> Rows=[];
        internal static Usage Rent(bool writes){
            var u=spare??new();
            spare=null;
            u.Writes=writes;
            return u;
        }
        /// <summary>置き場は、もう返してある。閉じ忘れた列挙が残るものは使い回さない。</summary>
        internal void GiveBack(){
            if(this.Cursors.Count==0){
                this.LoadedCapacity=0;
                this.LoadedBlock=0;
                this.WorkCapacity=0;
                this.FileReads=0;
                this.Steps.Clear();
                spare=this;
            }else{
            }
        }
    }
    /// <summary>
    /// 読む人が返した予算を、錠の番号ごとに残しておき、同じ番号の次の人が使う。予算の錠は全員で共通なので、使用区間のたびに取ると混み合う。
    /// 行を置く場所が足りなくなったら回収する。
    /// </summary>
    private readonly PaddedLong[] lent;
    /// <summary>複数の人が使う表の錠。錠なしの表では null。</summary>
    private readonly SharedLock? gate;
    /// <summary>錠なしの表を使っている人。同時に1人だけ。</summary>
    private Usage? single;
    internal LockWaits Waits=>this.gate!.Waits;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static bool CanMove(Usage u)=>!TLock.IsShared||u.Writes;
    // ---- 使い始めと使い終わり ----
    /// <summary>錠なしの表を使い始める。同時に1人だけ。</summary>
    internal Usage Acquire(){
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        if(this.single is not null){
            throw new InvalidOperationException("The store already has an open collection. Dispose it before creating another.");
        }else{
            return this.single=Usage.Rent(true);
        }
    }
    internal Usage BeginRead(){
        var u=Usage.Rent(false);
        ThreadUsage.Begin(u);
        try{
            this.EnterRead(u,false);
            return u;
        }catch{
            this.memory.Return(u.Charged);
            ThreadUsage.End();
            throw;
        }
    }
    internal Usage BeginWrite(){
        var u=Usage.Rent(true);
        ThreadUsage.Begin(u);
        this.gate!.EnterWrite();
        try{
            ObjectDisposedException.ThrowIf(this.IsDisposed,this);
            this.FinishFlush();
            return u;
        }catch{
            this.gate.ExitWrite();
            ThreadUsage.End();
            throw;
        }
    }
    /// <summary>
    /// 読む側の錠を取る。読む人は場所を空けられないので、ファイルを読むのに要る分を先に借りてから入る。
    /// </summary>
    /// <param name="block">塊を必ず1つ借りる。false なら、ファイルに行があるときだけ借りる。</param>
    private void EnterRead(Usage u,bool block){
        while(true){
            u.Slot=this.gate!.EnterRead();
            long need;
            try{
                ObjectDisposedException.ThrowIf(this.IsDisposed,this);
                if(block){
                    need=this.largestBlock;
                }else if(this.spilledBytes==0){
                    need=0;
                }else if(TStrategy.Size!=0){
                    need=this.largestBlock+Round(TStrategy.Size);
                }else{
                    need=this.largestBlock*2L;
                }
                if(need!=0&&u.Charged==0){
                    u.Charged=Interlocked.Exchange(ref this.lent[u.Slot].Value,0);
                }else{
                }
                if(need<=u.Charged||this.memory.TryAdd(need-u.Charged)){
                    u.Charged=Math.Max(u.Charged,need);
                    u.Spare=need;
                    u.CanRemember=u.Charged>=need+RememberBytes;
                    return;
                }else{
                }
            }catch{
                this.gate.ExitRead(u.Slot);
                throw;
            }
            this.gate.ExitRead(u.Slot);
            this.gate.EnterWrite();
            try{
                ObjectDisposedException.ThrowIf(this.IsDisposed,this);
                this.MakeRoom(need-u.Charged,0);
                this.memory.Add(need-u.Charged);
                u.Charged=need;
            }finally{
                this.gate.ExitWrite();
            }
        }
    }
    /// <summary>使い始めたスレッドでなければ例外。</summary>
    internal void CheckOwner(Usage u){
        if(TLock.IsShared){
            ThreadUsage.CheckOwner(u);
        }else{
        }
    }
    internal void End(Usage u){
        if(TLock.IsShared){
            FlushJob? job=null;
            if(u.Writes){
                try{
                    foreach(var cursor in u.Cursors){
                        cursor.Abandon();
                        if(this.Forget(cursor)){
                            this.Settle(u);
                        }else{
                        }
                    }
                    job=this.PlanFlush();
                }finally{
                    this.gate!.ExitWrite();
                    ThreadUsage.End();
                }
            }else{
                foreach(var cursor in u.Cursors){
                    cursor.Abandon();
                }
                this.gate!.ExitRead(u.Slot);
                ThreadUsage.End();
            }
            try{
                if(u.Rows.Count!=0){
                    this.PromoteRemembered(u);
                }else{
                }
                if(job is not null){
                    this.Flush(job);
                }else{
                }
            }finally{
                this.FreeBuffers(u);
                u.GiveBack();
            }
        }else{
            foreach(var cursor in u.Cursors.ToArray()){
                cursor.Dispose();
                cursor.Abandon();
            }
            this.FreeBuffers(u);
            u.GiveBack();
            this.single=null;
        }
    }
    private void FreeBuffers(Usage u){
        NativeMemory.AlignedFree(u.Loaded);
        NativeMemory.AlignedFree(u.Work);
        u.Loaded=null;
        u.Work=null;
        if(u.Remembered is not null){
            ArrayPool<byte>.Shared.Return(u.Remembered);
            u.Remembered=null;
            u.RememberedBytes=0;
            u.Rows.Clear();
        }else{
        }
        if(u.Charged!=0){
            // 大きな塊や全件読みのために多く借りた分は、手元に残さない
            if(u.Writes||u.Charged>this.largestBlock*2L+RememberBytes||Interlocked.CompareExchange(ref this.lent[u.Slot].Value,u.Charged,0)!=0){
                this.memory.Return(u.Charged);
            }else{
            }
            u.Charged=0;
            u.Spare=0;
        }else{
        }
    }
    // ---- 作業用のメモリ ----
    /// <summary>作業用のメモリを予算から借りる。表を変えてよい人は、足りなければ塊をファイルへ移して空ける。</summary>
    private void Take(Usage u,long bytes,long spare){
        var more=bytes-u.Spare;
        if(more>0){
            if(CanMove(u)){
                this.MakeRoom(more,spare);
            }else{
            }
            this.memory.Add(more);
            u.Charged+=more;
            u.Spare=0;
        }else{
            u.Spare-=bytes;
        }
    }
    private void Give(Usage u,long bytes){
        if(CanMove(u)){
            this.memory.Return(bytes);
            u.Charged-=bytes;
        }else{
            // 読む人は場所を空けられないので、返さずに次に使う
            u.Spare+=bytes;
        }
    }
    private void Grow(Usage u,ref byte* buffer,ref int capacity,int size){
        if(size>capacity){
            NativeMemory.AlignedFree(buffer);
            buffer=null;
            var before=capacity;
            capacity=0;
            this.Give(u,before);
            this.Take(u,size,0);
            buffer=(byte*)NativeMemory.AlignedAlloc((nuint)size,64);
            capacity=size;
        }else{
        }
    }
    // ---- 読んだ行をメモリへ戻す ----
    [MethodImpl(MethodImplOptions.NoInlining)]private void MoveOrRemember(Usage u,Partition p,int slot,ulong hash,long address,byte* row){
        if(CanMove(u)){
            this.Promote(u,p,slot,hash,address,row);
        }else{
            this.Remember(u,hash,address,p.Ids[(int)(address>>16)],row);
        }
    }
    /// <summary>読む使用区間で読んだファイルの行を写しておき、錠を離した後にメモリへ戻す。</summary>
    private void Remember(Usage u,ulong hash,long address,long block,byte* row){
        var size=SizeOf(row);
        if(size>RememberBytes-u.RememberedBytes){
            return;
        }else{
        }
        if(u.Remembered is null){
            if(!u.CanRemember){
                if(!this.memory.TryAdd(RememberBytes)){
                    return;
                }else{
                }
                u.Charged+=RememberBytes;
            }else{
            }
            u.Remembered=ArrayPool<byte>.Shared.Rent(RememberBytes);
        }else{
        }
        new ReadOnlySpan<byte>(row,size-Unused(row)).CopyTo(u.Remembered.AsSpan(u.RememberedBytes));
        u.Rows.Add((hash,address,block,u.RememberedBytes));
        u.RememberedBytes+=size;
    }
    /// <summary>
    /// 覚えておいた行をメモリへ戻す。ほかの人が使っていれば、待たずにやめる。次に読んだ人がまた覚える。
    /// 読む人が途切れないと、いつまでも戻せずにファイルを読み続けるので、戻せなかった行がたまったら1回だけ待つ。
    /// </summary>
    private void PromoteRemembered(Usage u){
        if(this.gate!.TryEnterWrite()){
        }else if(Interlocked.Add(ref this.missedRows,u.Rows.Count)>=MissedRows){
            this.gate.EnterWrite();
        }else{
            return;
        }
        this.missedRows=0;
        try{
            if(this.IsDisposed){
                return;
            }else{
            }
            // ここから先は書く人として動く
            u.Writes=true;
            fixed(byte* rows=u.Remembered){
                foreach(var (hash,address,id,at) in u.Rows){
                    var p=this.partitions[hash&(PartitionCount-1)];
                    var number=(int)(address>>16);
                    // ファイルの行は書き換わらない。同じ塊が残っていて、索引がまだ指していれば、写した中身は今の行と同じ
                    if(number<p.Top&&p.Ids[number]==id&&FindEntry(p,hash,address) is var slot and >=0){
                        this.Promote(u,p,slot,hash,address,rows+at);
                    }else{
                    }
                }
            }
        }finally{
            u.Writes=false;
            this.gate.ExitWrite();
        }
    }
    /// <summary>コアごとに残した予算を返す。</summary>
    private void TakeBack(){
        foreach(ref var each in this.lent.AsSpan()){
            this.memory.Return(Interlocked.Exchange(ref each.Value,0));
        }
    }
    private static int FindEntry(Partition p,ulong hash,long address){
        if(p.Index==null){
            return -1;
        }else{
        }
        var entry=hash&~AddressMask|(ulong)address;
        for(var i=(int)(hash>>6)&p.Mask;p.Index[i]!=0;i=(i+1)&p.Mask){
            if(p.Index[i]==entry){
                return i;
            }else{
            }
        }
        return -1;
    }
}
