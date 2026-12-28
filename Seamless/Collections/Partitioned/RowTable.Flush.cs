using System;
using System.IO;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Seamless.Execution;
namespace Seamless.Collections.Partitioned;
internal sealed unsafe partial class RowTable<TKey,TRow,TItem,TStrategy,TLock>{
    /// <summary>1回にファイルへ移す塊の数。</summary>
    private const int FlushBlocks=16;
    /// <summary>
    /// 錠を持たずにファイルへ書く塊の組。書く人が錠を離す前に選んで印を付け、離した後に書き、次に錠を取った人がメモリを手放す。
    /// 印の付いた塊は、読めるが、書き換えも手放しもしない。
    /// </summary>
    internal sealed class FlushJob{
        public readonly List<(Partition Partition,int Number,nint Memory,int Used,int Size)> Blocks=[];
        public readonly List<long> Files=[];
        private readonly ManualResetEventSlim written=new();
        public bool IsWritten=>this.written.IsSet;
        public void SetWritten()=>this.written.Set();
        public void Wait()=>this.written.Wait();
    }
    /// <summary>前に空けたときから、新しい塊を作ったか。</summary>
    private bool grown;
    /// <summary>書いている途中か、書き終えてまだメモリを手放していない組。</summary>
    private FlushJob? flush;
    /// <summary>次の人が錠を持ったままファイルへ書かずに済むように、残りが少なければ場所を空けておく。</summary>
    private void PlanFlush(Usage u){
        if(!this.grown||this.budget.AvailableMemoryBytes>=SpareBytes+this.FlushBytes/2){
            return;
        }else{
        }
        this.grown=false;
        // 自分の行だけを移すと、行の少ない表が場所を取れなくなる。同じコンテナーの中で、いちばん多く使っている表から空ける
        IMemorySharer largest=this;
        if(this.sharers is not null){
            largest=this.Largest();
        }else{
        }
        if(largest==this){
            u.Job=this.PlanFlush();
        }else{
            u.Relieves=largest;
        }
    }
    /// <summary>1度に空ける量。</summary>
    private long FlushBytes=>Math.Min(this.budget.MemoryLimitBytes/16,(long)FlushBlocks*BlockBytes);
    /// <summary>ファイルへ移す塊を選んで、印を付ける。</summary>
    private FlushJob? PlanFlush(){
        if(this.files is null||this.flush is not null){
            return null;
        }else{
        }
        var extra=this.FlushBytes;
        var available=this.budget.AvailableMemoryBytes;
        if(available>=SpareBytes+extra/2){
            return null;
        }else{
        }
        var goal=SpareBytes+extra-available;
        var job=new FlushJob();
        var partitions=PartitionCount*(1+this.cleared.Count);
        for(var turn=0;turn<=partitions*2;turn++){
            Partition p;
            if(this.evictPartition<PartitionCount){
                p=this.partitions[this.evictPartition];
            }else{
                p=this.cleared[this.evictPartition/PartitionCount-1][this.evictPartition%PartitionCount];
            }
            for(;this.evictBlock<p.Top;this.evictBlock++){
                if(goal<=0||job.Blocks.Count==FlushBlocks){
                    return this.StartFlush(job);
                }else{
                }
                ref var block=ref p.Blocks[this.evictBlock];
                if(block.Memory==null||block.Spilling||this.evictBlock==p.Current){
                    continue;
                }else if(block.Hot){
                    block.Hot=false;
                }else if(block.File>=0){
                    // 同じ中身がもうファイルにあるので、書かずに手放せる
                    goal-=block.Size;
                    this.MoveOut(p,this.evictBlock,block.File);
                }else{
                    block.Spilling=true;
                    goal-=block.Size;
                    job.Blocks.Add((p,this.evictBlock,(nint)block.Memory,block.Used,block.Size));
                }
            }
            this.evictBlock=0;
            this.evictPartition=(this.evictPartition+1)%partitions;
        }
        return this.StartFlush(job);
    }
    private FlushJob? StartFlush(FlushJob job){
        if(job.Blocks.Count==0){
            return null;
        }else{
            this.flush=job;
            return job;
        }
    }
    /// <summary>選んだ塊を、錠を持たずにファイルへ書く。</summary>
    private void Flush(FlushJob job){
        try{
            foreach(var (_,_,memory,used,size) in job.Blocks){
                job.Files.Add(this.files!.Write(new((void*)memory,used),size));
            }
        }catch(Exception e) when(e is IOException or ResourceLimitException){
            // 使用区間はもう終わっていて、行は失われていない。書けなかった塊はメモリに残り、次に場所が足りなくなった人が例外を受け取る
        }finally{
            job.SetWritten();
        }
        if(this.gate!.TryEnterWrite()){
            try{
                this.FinishFlush();
            }finally{
                this.gate.ExitWrite();
            }
        }else{
        }
    }
    /// <summary>書き終えた塊のメモリを手放す。まだ書いている途中なら、何もしない。</summary>
    private void FinishFlush(){
        if(this.flush is not {IsWritten:true} job){
            return;
        }else{
        }
        this.flush=null;
        for(var i=0;i<job.Blocks.Count;i++){
            var (p,number,_,_,_)=job.Blocks[i];
            p.Blocks[number].Spilling=false;
            if(i<job.Files.Count){
                this.MoveOut(p,number,job.Files[i]);
            }else{
            }
            if(p.Blocks[number].DeadBytes==p.Blocks[number].Used){
                this.FreeBlock(p,number);
            }else{
            }
        }
    }
    /// <summary>書いている途中なら、書き終わるのを待ってから手放す。書いている人は表の錠を持たないので、互いに待つことはない。</summary>
    private void CompleteFlush(){
        if(TLock.IsShared&&this.flush is {} job){
            job.Wait();
            this.FinishFlush();
        }else{
        }
    }
}
