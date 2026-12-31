using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Seamless.Execution;
namespace Seamless.Collections.Partitioned;
internal sealed unsafe partial class RowTable<TKey,TRow,TItem,TStrategy,TLock>{
    private bool HasRoom(long bytes)=>this.budget.AvailableMemoryBytes>=bytes;
    /// <summary>
    /// メモリを借りる。足りなければ、塊をファイルへ移して空ける。空けた場所を、借りる前にほかの表の人が使ったら、もう一度空ける。
    /// ファイルを使えないか、索引などの手放せないものだけで上限に達したら例外。
    /// </summary>
    private void Borrow(long bytes,long spare){
        var need=checked(bytes+spare);
        if(this.placement==IndexPlacement.MoveWhenFull){
            // 行より先に、大きくなりすぎた索引を移す。索引だけでメモリが埋まると、行を1つ引くたびに塊を出し入れすることになる
            while(this.IsIndexLarge(0)&&!this.HasRoom(need)&&this.TryMoveIndex()){
            }
        }else{
        }
        do{
            if(this.TryMakeRoom(need)||this.placement==IndexPlacement.MoveWhenFull&&this.TryMoveIndex()){
            }else{
                throw new ResourceLimitException(ResourceLimitKind.Memory,need,this.budget.MemoryLimitBytes);
            }
        }while(!this.memory.TryAdd(bytes));
    }
    /// <summary>メモリにある索引が、上限の半分を超えるか。</summary>
    /// <param name="more">これから足す量。</param>
    private bool IsIndexLarge(long more)=>this.indexBytes-this.mappedIndexBytes+more>this.budget.MemoryLimitBytes/2;
    /// <summary>読んだ行を置く場所を空ける。ディスクの上限に達していて空けられなければ false。読むこと自体は、置く場所がなくてもできる。</summary>
    private bool TryMakeRoomToRead(long need){
        if(this.HasRoom(need)){
            return true;
        }else if(this.files is {} file&&!file.HasRoom(BlockBytes)){
            // 溢れた行を1つ読むたびに、失敗すると分かっている移動を試さない
            return false;
        }else{
        }
        try{
            return this.TryMakeRoom(need);
        }catch(ResourceLimitException e) when(e.Kind==ResourceLimitKind.TemporaryStorage){
            return false;
        }
    }
    private bool TryMakeRoom(long need){
        if(this.budget.AvailableMemoryBytes>=need){
            return true;
        }else{
        }
        if(TLock.IsShared){
            this.TakeBack();
            // 書き出している途中の塊が、もうすぐ空く
            this.CompleteFlush();
            if(this.budget.AvailableMemoryBytes>=need){
                return true;
            }else{
            }
            // 保存している途中の塊は、保存が終わると書き直さずに手放せる
            this.CompleteSave(false);
        }else{
        }
        if(this.sharers is not null&&this.Largest() is var largest&&largest!=this&&this.EvictOther(largest,need,0)){
            return true;
        }else{
        }
        this.EvictOwn(need);
        for(var round=0;this.budget.AvailableMemoryBytes<need;round++){
            // この表には、もう移せる行がない。ほかの表の使用区間が終わるのを、少しだけ待つ
            if(this.sharers is null||round==EvictRounds){
                return false;
            }else{
            }
            foreach(var other in this.sharers){
                if(other!=this&&this.EvictOther(other,need,1)){
                    return true;
                }else{
                }
            }
        }
        return true;
    }
    /// <summary>同じコンテナーの中で、いちばん多くの行をメモリに置いている表。</summary>
    private IMemorySharer Largest(){
        IMemorySharer largest=this;
        foreach(var other in this.sharers!){
            if(other.MovableBytes>largest.MovableBytes){
                largest=other;
            }else{
            }
        }
        return largest;
    }
    /// <summary>ほかの表の行をファイルへ移す。この表の錠を持ったままなので、相手の錠はいつまでも待たない。</summary>
    private bool EvictOther(IMemorySharer other,long need,int milliseconds){
        if(other.Gate==this.gate||other.Gate!.IsHeldForWrite){
            other.Evict(need);
        }else if(milliseconds==0&&other.Gate.TryEnterWrite()||milliseconds!=0&&other.Gate.TryEnterWrite(milliseconds)){
            try{
                other.Evict(need);
            }finally{
                other.Gate.ExitWrite();
            }
        }else{
        }
        return this.budget.AvailableMemoryBytes>=need;
    }
    /// <summary>ほかの表の錠を試す回数。</summary>
    private const int EvictRounds=20;
    SharedLock? IMemorySharer.Gate=>this.gate;
    bool IMemorySharer.UsesRanges=>TLock.Ranges!=0;
    long IMemorySharer.MovableBytes=>this.LiveBytes-this.spilledBytes;
    void IMemorySharer.Evict(long need){
        if(!this.IsDisposed){
            this.CompleteFlush();
            if(!this.HasRoom(need)){
                this.CompleteSave(false);
                this.EvictOwn(need);
            }else{
            }
        }else{
        }
    }
    void IMemorySharer.Relieve(){
        FlushJob? job;
        this.gate!.EnterWrite();
        try{
            if(this.IsDisposed){
                return;
            }else{
            }
            this.FinishFlush();
            job=this.PlanFlush();
        }finally{
            this.gate.ExitWrite();
        }
        if(job is not null){
            this.Flush(job);
        }else{
        }
    }
    private void EvictOwn(long need){
        if(this.files is not null){
            // 1塊ごとに空けると毎回ここへ来るので、少し多めに空ける
            var goal=need+Math.Min(this.budget.MemoryLimitBytes/16,16L*BlockBytes);
            // 1周目は最近使った印を消すだけで飛ばし、3周目は書きかけの塊も移す
            for(var round=0;round<3;round++){
                for(var turn=0;turn<=PartitionCount*(1+this.cleared.Count);turn++){
                    if(this.Evict(goal,round)){
                        return;
                    }else{
                    }
                }
            }
        }else{
        }
    }
    /// <summary>1つの区画を続きから見て、使っていない塊をファイルへ移す。足りたら true。</summary>
    /// <param name="round">何周目か。最後の周だけ、書きかけの塊も移し、一時ファイルを使えなければ例外にする。</param>
    private bool Evict(long goal,int round){
        Partition p;
        if(this.evictPartition<PartitionCount){
            p=this.partitions[this.evictPartition];
        }else{
            p=this.cleared[this.evictPartition/PartitionCount-1][this.evictPartition%PartitionCount];
        }
        for(;this.evictBlock<p.Top;this.evictBlock++){
            ref var block=ref p.Blocks[this.evictBlock];
            if(block.Memory==null||block.Pinned||block.Spilling){
                continue;
            }else if(block.Hot){
                block.Hot=false;
            }else if(this.evictBlock==p.Current&&round!=2){
                continue;
            }else if(block.File<0&&round!=2&&!this.files!.HasRoom(block.Size)){
                // 書かずに手放せる、保存済みの塊を先に探す
                continue;
            }else{
                this.Spill(p,this.evictBlock);
                if(this.budget.AvailableMemoryBytes>=goal){
                    return true;
                }else{
                }
            }
        }
        this.evictBlock=0;
        this.evictPartition=(this.evictPartition+1)%(PartitionCount*(1+this.cleared.Count));
        return false;
    }
    private void Spill(Partition p,int number){
        ref var block=ref p.Blocks[number];
        if(block.File>=0){
            // 同じ中身がもうファイルにある
            this.MoveOut(p,number,block.File);
            return;
        }else{
        }
        var start=0L;
        if(TLock.IsShared){
            start=Stopwatch.GetTimestamp();
        }else{
        }
        var file=this.files!.Write(new(block.Memory,block.Used),block.Size);
        if(TLock.IsShared){
            this.CountHeldFile(start);
        }else{
        }
        this.MoveOut(p,number,file);
    }
    /// <summary>塊の場所をファイルに切り替え、メモリを手放す。</summary>
    private void MoveOut(Partition p,int number,long file){
        ref var block=ref p.Blocks[number];
        block.File=file;
        NativeMemory.AlignedFree(block.Memory);
        block.Memory=null;
        block.Reads=0;
        if(p.Current==number){
            p.Current=0;
        }else{
        }
        this.memory.Add(-block.Size);
        // 全件を消した後の区画は、いまの表に含めない
        if(this.partitions[p.Number]==p){
            this.spilledBytes+=block.Used-block.DeadBytes;
        }else{
        }
    }
    private long heldFiles;
    private long heldFileTicks;
    /// <summary>表の錠を持ったままファイルを読み書きした回数と時間。読む側の錠を持って読んだ分も含む。範囲の錠で、使用中の印だけを持って読んだ分は含まない。</summary>
    internal LockWaits HeldFiles=>new(Interlocked.Read(ref this.heldFiles),Stopwatch.GetElapsedTime(0,Interlocked.Read(ref this.heldFileTicks)));
    private void CountHeldFile(long start){
        Interlocked.Increment(ref this.heldFiles);
        Interlocked.Add(ref this.heldFileTicks,Stopwatch.GetTimestamp()-start);
    }
    /// <summary>使用区間の中でファイルを読む。</summary>
    private void ReadFile(Usage u,Span<byte> data,long file){
        if(!TLock.IsShared||UsesRanges(u)){
            this.files!.Read(data,file);
        }else{
            var start=Stopwatch.GetTimestamp();
            this.files!.Read(data,file);
            this.CountHeldFile(start);
        }
    }
    // ---- 読み始めた時点 ----
    /// <summary>開いている列挙のどれかが、この行をこれから読むか。</summary>
    private bool WillBeRead(Partition p,long address){
        foreach(var cursor in this.cursors){
            if(cursor.WillRead(p,(int)(address>>16),(int)(address&0xFFFF)<<3)){
                return true;
            }else{
            }
        }
        return false;
    }
    /// <summary>列挙を一覧から外す。</summary>
    /// <returns>片付ける行があるかもしれないか。もっと古い列挙が残っていれば、残した行はまだ全部使う。</returns>
    private bool Forget(Cursor cursor)=>this.cursors.Remove(cursor)&&(this.cursors.Count==0||this.cursors[0].Snapshot>cursor.Snapshot);
    /// <summary>外した列挙のためだけに残していた行を、全区画で片付ける。</summary>
    private void Settle(Usage u){
        foreach(var p in this.partitions){
            this.Settle(u,p);
        }
        this.FreeCleared();
    }
    private void Settle(Usage u,Partition p){
        if(p.OldCount==0){
            this.ShrinkIndexIfNeeded(u,p);
            return;
        }else{
        }
        // 残っている中でいちばん古い時点より前の行は、もう誰も読まない
        var oldest=long.MaxValue;
        if(this.cursors.Count!=0){
            oldest=this.cursors[0].Snapshot;
        }else{
        }
        this.Trim(p,oldest);
        if(this.cursors.Count==0){
            this.CompactIfNeeded(u,p);
            this.ShrinkIndexIfNeeded(u,p);
        }else{
        }
    }
    private void FreeCleared(){
        if(this.cursors.Count==0&&this.cleared.Count!=0){
            foreach(var partitions in this.cleared){
                this.FreeAll(partitions);
            }
            this.cleared.Clear();
            this.evictPartition=0;
            this.evictBlock=0;
        }else{
        }
    }
    private void Trim(Partition p,long oldest){
        var released=0L;
        var all=p.Olds!;
        for(var number=0;number<all.Length;number++){
            if(all[number] is not {} olds){
                continue;
            }else{
            }
            foreach(var (offset,newest) in olds){
                if(newest.Until<oldest){
                    olds.Remove(offset);
                    p.OldCount--;
                    for(var old=newest;old is not null;old=old.Older){
                        released+=old.Charged;
                    }
                    if(newest.Bytes is null){
                        this.Kill(p,(long)number<<16|(uint)offset,newest.Size);
                    }else{
                    }
                }else{
                    var keep=newest;
                    while(keep.Older is not null&&keep.Older.Until>=oldest){
                        keep=keep.Older;
                    }
                    for(var old=keep.Older;old is not null;old=old.Older){
                        released+=old.Charged;
                    }
                    keep.Older=null;
                }
            }
            if(olds.Count==0){
                all[number]=null;
            }else{
            }
        }
        if(p.OldCount==0){
            p.Olds=null;
        }else{
        }
        this.memory.Add(-released);
    }
    private static long ChargedOf(System.Collections.Generic.Dictionary<int,Old> olds){
        var charged=0L;
        foreach(var newest in olds.Values){
            for(var old=newest;old is not null;old=old.Older){
                charged+=old.Charged;
            }
        }
        return charged;
    }
    // ---- 片付け ----
    private void FreeAll(Partition[] all){
        this.CompleteFlush();
        this.CompleteSave(true);
        foreach(var p in all){
            if(p.Olds is not null){
                foreach(var olds in p.Olds){
                    if(olds is not null){
                        this.memory.Add(-ChargedOf(olds));
                    }else{
                    }
                }
                p.Olds=null;
                p.OldCount=0;
            }else{
            }
            for(var number=1;number<p.Top;number++){
                ref var block=ref p.Blocks[number];
                if(block.Size!=0){
                    if(block.File>=0){
                        this.files!.Free(block.File,block.Size);
                    }else{
                    }
                    this.FreeMemory(ref block);
                    block=new(){Born=long.MaxValue};
                }else{
                }
            }
            this.FreeIndex(p);
        }
    }
    private void FreeIndex(Partition p){
        if(p.Index!=null){
            this.ReleaseIndex(p.Index,(p.Mask+1L)*8,p.IsIndexMapped);
            p.Index=null;
        }else{
        }
    }
    public void Dispose(){
        if(this.IsDisposed){
            return;
        }else{
        }
        if(TLock.IsShared){
            ThreadUsage.Check();
            this.gate!.EnterWrite();
            try{
                if(!this.IsDisposed){
                    this.Free();
                }else{
                }
            }finally{
                this.gate.ExitWrite();
            }
        }else{
            this.Free();
        }
        this.owner?.Unregister(this);
    }
    private void Free(){
        this.CompleteSave(true);
        this.IsDisposed=true;
        if(this.partitions is not null){
            this.FreeAll(this.partitions);
        }else{
        }
        foreach(var partitions in this.cleared){
            this.FreeAll(partitions);
        }
        this.saved?.Dispose();
        this.files?.Dispose();
        this.indexFile?.Dispose();
        this.memory.Dispose();
    }
}
