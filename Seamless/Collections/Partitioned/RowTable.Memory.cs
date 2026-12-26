using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Seamless.Execution;
namespace Seamless.Collections.Partitioned;
internal sealed unsafe partial class RowTable<TKey,TRow,TItem,TStrategy>{
    private bool HasRoom(long bytes)=>this.budget.AvailableMemoryBytes>=bytes;
    /// <summary>メモリを空ける。ファイルを使えないか、索引などの手放せないものだけで上限に達したら例外。</summary>
    private void MakeRoom(long bytes,long spare){
        var need=checked(bytes+spare);
        if(!this.TryMakeRoom(need)){
            throw new ResourceLimitException(ResourceLimitKind.Memory,need,this.budget.MemoryLimitBytes);
        }else{
        }
    }
    private bool TryMakeRoom(long need){
        if(this.budget.AvailableMemoryBytes>=need){
            return true;
        }else{
        }
        if(this.spill is not null){
            // 1塊ごとに空けると毎回ここへ来るので、少し多めに空ける
            var goal=need+Math.Min(this.budget.MemoryLimitBytes/16,16L*BlockBytes);
            // 1周目は最近使った印を消すだけで飛ばし、3周目は書きかけの塊も移す
            for(var round=0;round<3;round++){
                for(var turn=0;turn<=PartitionCount*(1+this.cleared.Count);turn++){
                    if(this.Evict(goal,round==2)){
                        return true;
                    }else{
                    }
                }
            }
        }else{
        }
        return this.budget.AvailableMemoryBytes>=need;
    }
    /// <summary>1つの区画を続きから見て、使っていない塊をファイルへ移す。足りたら true。</summary>
    private bool Evict(long goal,bool current){
        Partition p;
        if(this.evictPartition<PartitionCount){
            p=this.partitions[this.evictPartition];
        }else{
            p=this.cleared[this.evictPartition/PartitionCount-1][this.evictPartition%PartitionCount];
        }
        for(;this.evictBlock<p.Top;this.evictBlock++){
            ref var block=ref p.Blocks[this.evictBlock];
            if(block.Memory==null||block.Pinned){
                continue;
            }else if(block.Hot){
                block.Hot=false;
            }else if(this.evictBlock==p.Current&&!current){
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
        block.File=this.spill!.Write(block.Memory,block.Used,block.Size);
        NativeMemory.AlignedFree(block.Memory);
        block.Memory=null;
        if(p.Current==number){
            p.Current=0;
        }else{
        }
        this.memory.Resize(this.memory.Bytes-block.Size);
        // 全件を消した後の区画は、いまの表に含めない
        if(this.partitions[p.Number]==p){
            this.spilledBytes+=block.Used-block.DeadBytes;
        }else{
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
    private void Close(Cursor cursor){
        this.cursors.Remove(cursor);
        // 残っている中でいちばん古い時点より前の行は、もう誰も読まない
        long oldest;
        if(this.cursors.Count==0){
            oldest=long.MaxValue;
        }else{
            oldest=this.cursors[0].Snapshot;
            if(oldest<cursor.Snapshot){
                return;
            }else{
            }
        }
        foreach(var p in this.partitions){
            if(p.Olds is not null){
                this.Trim(p,oldest);
                if(this.cursors.Count==0){
                    this.CompactIfNeeded(p);
                }else{
                }
            }else{
            }
        }
        if(this.cursors.Count==0){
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
        foreach(var (address,newest) in p.Olds!){
            if(newest.Until<oldest){
                p.Olds.Remove(address);
                for(var old=newest;old is not null;old=old.Older){
                    released+=old.Charged;
                }
                if(newest.Bytes is null){
                    this.Kill(p,address,newest.Size);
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
        if(p.Olds.Count==0){
            p.Olds=null;
        }else{
        }
        this.memory.Resize(this.memory.Bytes-released);
    }
    // ---- 片付け ----
    private void FreeAll(Partition[] all){
        foreach(var p in all){
            if(p.Olds is not null){
                var released=0L;
                foreach(var newest in p.Olds.Values){
                    for(var old=newest;old is not null;old=old.Older){
                        released+=old.Charged;
                    }
                }
                p.Olds=null;
                this.memory.Resize(this.memory.Bytes-released);
            }else{
            }
            for(var number=1;number<p.Top;number++){
                ref var block=ref p.Blocks[number];
                if(block.Size!=0){
                    if(block.File>=0){
                        this.spill!.Free(block.File,block.Size);
                    }else{
                    }
                    this.FreeMemory(ref block);
                    block=new(){Born=long.MaxValue};
                }else{
                }
            }
            this.FreeIndex(p);
        }
        this.loadedPartition=null;
    }
    private void FreeIndex(Partition p){
        if(p.Index!=null){
            NativeMemory.AlignedFree(p.Index);
            p.Index=null;
            this.memory.Resize(this.memory.Bytes-(p.Mask+1L)*8);
            this.indexBytes-=(p.Mask+1L)*8;
        }else{
        }
    }
    public void Dispose(){
        if(this.IsDisposed){
            return;
        }else{
        }
        this.IsDisposed=true;
        if(this.partitions is not null){
            this.FreeAll(this.partitions);
        }else{
        }
        foreach(var partitions in this.cleared){
            this.FreeAll(partitions);
        }
        NativeMemory.AlignedFree(this.loaded);
        NativeMemory.AlignedFree(this.work);
        this.loaded=null;
        this.work=null;
        this.spill?.Dispose();
        this.memory.Dispose();
        this.owner?.Unregister(this);
    }
    // 作り口が永続ストアを断るので、保存と読み込みは呼ばれない
    string IStoreComponent.Save()=>throw new NotSupportedException("Partitioned collections cannot be saved yet.");
    void IStoreComponent.Load(string state)=>throw new NotSupportedException("Partitioned collections cannot be reopened yet.");
    void IStoreComponent.Flush()=>throw new NotSupportedException("Partitioned collections cannot be saved yet.");
}
