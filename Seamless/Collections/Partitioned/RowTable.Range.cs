using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
namespace Seamless.Collections.Partitioned;
/// <remarks>
/// ハッシュの範囲の錠での、1行ずつの操作。表には「使用中」の印だけを付け、行の範囲の錠と、区画の帳簿の短い錠で守る。
/// バイトを写すだけの固定長の行は、範囲の錠を取らずに読み、読み終えてから誰も書いていないことを確かめる。
/// 索引を広げる、詰め直す、塊をファイルへ移す、列挙を始めるなどのまれな処理は、表全体を押さえて、表の錠と同じ処理で行う。
/// だから、使用中の印を持っている間は、索引と塊が手放されることも、開いている列挙が増えることもない。
/// </remarks>
internal sealed unsafe partial class RowTable<TKey,TRow,TItem,TStrategy,TLock>{
    /// <summary>1回の操作でファイルを読み直す回数。これを超えたら、表全体を押さえる。</summary>
    private const int RangeTries=4;
    /// <summary>範囲の番号のうち、区画の番号で決まらない部分のビット数。</summary>
    private static readonly int RangeBits=BitOperations.Log2((uint)Math.Max(TLock.Ranges,PartitionCount))-BitOperations.Log2(PartitionCount);
    private readonly RangeLocks? ranges;
    /// <summary>区画の帳簿の短い錠。範囲の錠を持っている人だけが取る。</summary>
    private readonly PaddedLong[] ledgers;
    /// <summary>表全体を押さえている人がいる間だけ true。</summary>
    private bool whole;
    private enum Step{Done,LoadFile,MakeRoom,Whole}
    private enum Change{Add,Put,Remove,Update}
    /// <summary>
    /// 範囲の番号。区画の番号と、混ぜた数の上のビットから作る。索引の枠には上の16ビットがあるので、枠の印が同じ行は必ず同じ範囲になる。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static int RangeOf(ulong hash)=>(int)(hash&(PartitionCount-1))<<RangeBits|(int)(hash>>1>>(63-RangeBits));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static bool UsesRanges(Usage u)=>TLock.Ranges!=0&&!u.Whole;
    // ---- 表全体を押さえる ----
    /// <summary>表全体を押さえたい人がいれば、行の操作の切れ目で譲る。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private void Refresh(Usage u){
        if(this.gate!.IsClosed||!u.IsInside){
            u.Leave();
            u.Return();
        }else{
        }
    }
    /// <summary>使用中の印を外し、表全体を押さえる。</summary>
    private void EnterWhole(Usage u){
        u.Leave();
        this.EnterGate();
        if(this.IsDisposed){
            // 待っている間に破棄された
            this.ExitGate();
            throw new ObjectDisposedException(this.GetType().Name);
        }else{
        }
        u.Whole=true;
        this.FinishFlush();
        this.ApplySave();
    }
    private void ExitWhole(Usage u){
        try{
            this.PlanFlush(u);
        }finally{
            u.Whole=false;
            this.ExitGate();
        }
        // 書き出すと決めた塊は、ほかの錠を待つ前に書く
        u.WriteOut();
        this.FreeBuffers(u);
        u.Return();
    }
    private void EnterGate(){
        this.gate!.EnterWrite();
        this.whole=true;
    }
    private void ExitGate(){
        this.whole=false;
        this.gate!.ExitWrite();
    }
    /// <summary>場所を空けておく。ほかの人がもう書き出している途中なら、何もしない。</summary>
    private void MakeRoomAside(Usage u){
        if(Volatile.Read(ref this.flush) is {IsWritten:false}){
            return;
        }else{
        }
        this.EnterWhole(u);
        this.grown=true;
        this.ExitWhole(u);
    }
    /// <summary>不要な行がたまった区画を片付ける。</summary>
    private void Sweep(Usage u,int number){
        this.EnterWhole(u);
        try{
            var p=this.partitions[number];
            if(this.cursors.Count==0){
                for(var block=1;block<p.Top;block++){
                    if(p.Blocks[block] is {Size:not 0,Spilling:false} each&&each.DeadBytes==each.Used){
                        this.FreeBlock(p,block);
                    }else{
                    }
                }
                this.CompactIfNeeded(u,p);
                this.ShrinkIndexIfNeeded(u,p);
            }else{
            }
            if(p.Count<p.NextShrink){
                // いまは縮められなかった。行がもっと減るまで、このために表全体を押さえない
                p.NextShrink=Math.Max(1,p.Count/2);
            }else{
            }
            // 大きな表で、何も片付かないのに何度も表全体を押さえないようにする
            p.NextSweep=p.DeadBytes+Math.Max(BlockBytes,p.LiveBytes/8);
        }finally{
            this.ExitWhole(u);
        }
    }
    /// <summary>ほかの人が変えていない時点の件数。</summary>
    internal long GetCount(Usage u){
        if(!UsesRanges(u)){
            return this.Count;
        }else{
        }
        this.EnterWhole(u);
        try{
            return this.Count;
        }finally{
            this.ExitWhole(u);
        }
    }
    // ---- 帳簿 ----
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private void EnterLedger(Partition p){
        if(Interlocked.CompareExchange(ref this.ledgers[p.Number].Value,1,0)!=0){
            this.WaitForLedger(p);
        }else{
        }
    }
    private void WaitForLedger(Partition p){
        var spinner=new SpinWait();
        do{
            spinner.SpinOnce(-1);
        }while(Interlocked.CompareExchange(ref this.ledgers[p.Number].Value,1,0)!=0);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private void ExitLedger(Partition p)=>Volatile.Write(ref this.ledgers[p.Number].Value,0);
    /// <summary>空いているメモリだけで新しい塊を作る。足りなければ false。帳簿の錠を持って呼ぶ。</summary>
    private bool TryNewBlock(Partition p,int rowSize,out int number){
        number=0;
        if(rowSize>BlockBytes){
            return false;
        }else{
        }
        var size=NewBlockSize(p,rowSize);
        if(!this.HasRoom(BlockCost(size)+SpareBytes)||!this.memory.TryAdd(BlockCost(size))){
            return false;
        }else{
            number=this.CreateBlock(p,size,rowSize);
            return true;
        }
    }
    // ---- 探す ----
    /// <summary>キーの行を探す。ファイルの行を読まないと決められなければ、読まずにその場所を返す。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private Step Probe(Usage u,Partition p,ulong hash,ref TKey key,scoped ReadOnlySpan<byte> bytes,out bool found,out int slot,out long address,out byte* row){
        found=false;
        slot=-1;
        address=0;
        row=null;
        if(p.Index==null){
            return Step.Done;
        }else{
        }
        var tag=hash&~AddressMask;
        var i=(int)(hash>>6)&p.Mask;
        while(true){
            var entry=Volatile.Read(ref p.Index[i]);
            if(entry<=Removed){
                if(slot<0){
                    slot=i;
                }else{
                }
                if(entry==0){
                    return Step.Done;
                }else{
                }
            }else if((entry&~AddressMask)==tag){
                address=(long)(entry&AddressMask);
                ref var block=ref p.Blocks[(int)(address>>16)];
                if(block.Memory!=null){
                    if(!block.Hot){
                        block.Hot=true;
                    }else{
                    }
                    row=block.Memory+(address&0xFFFF)*8;
                }else if(u.LoadedBlock==p.Ids[(int)(address>>16)]&&u.LoadedOffset==(int)(address&0xFFFF)*8){
                    row=u.Loaded;
                }else{
                    return Step.LoadFile;
                }
                if(Matches(row,ref key,bytes)){
                    slot=i;
                    found=true;
                    return Step.Done;
                }else{
                }
            }else{
            }
            i=(i+1)&p.Mask;
        }
    }
    private bool TryReadByRange<TReader>(Usage u,ref TKey key,ulong hash,scoped ReadOnlySpan<byte> bytes,ref TReader reader) where TReader:struct,IRowReader,allows ref struct{
        var range=RangeOf(hash);
        for(var tries=0;tries<=RangeTries;tries++){
            this.Refresh(u);
            var p=this.partitions[hash&(PartitionCount-1)];
            bool found;
            long address;
            byte* at;
            Step step;
            // バイトを写すだけの固定長の行は、書いている途中を読んでも値が混ざるだけなので、錠を取らずに読み、後から確かめる。塊は使用中の印が守る。
            // 変換の要る行では、混ざった値を日時などに直せずに例外になるので、錠を取って読む
            var peeked=false;
            if(TStrategy.IsCopied&&this.ranges!.TryPeek(range,out var seen)){
                step=this.Probe(u,p,hash,ref key,bytes,out found,out _,out address,out at);
                if(found){
                    reader.Read(at);
                }else{
                }
                peeked=this.ranges.IsUnchanged(range,seen);
            }else{
                step=Step.Whole;
                found=false;
                address=0;
                at=null;
            }
            if(!peeked){
                this.ranges!.EnterRead(range);
                try{
                    step=this.Probe(u,p,hash,ref key,bytes,out found,out _,out address,out at);
                    if(found){
                        reader.Read(at);
                    }else{
                    }
                }finally{
                    this.ranges.ExitRead(range);
                }
            }else{
            }
            if(step==Step.LoadFile){
                // 使用中の印があるので、錠を離しても塊は手放されない。ファイルの行は書き換わらない
                if(!this.TryPrepare(u,false)){
                    break;
                }else{
                }
                this.Load(u,p,address,ref p.Blocks[(int)(address>>16)]);
            }else{
                if(found&&at==u.Loaded){
                    this.PromoteByRange(u,p,range,hash,address,at);
                }else{
                }
                return found;
            }
        }
        this.EnterWhole(u);
        try{
            return this.TryRead(u,ref key,hash,bytes,ref reader);
        }finally{
            this.ExitWhole(u);
        }
    }
    /// <summary>読む錠を離してから、書く側の錠を取り直し、索引がまだ同じ行を指していればメモリへ戻す。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]private void PromoteByRange(Usage u,Partition p,int range,ulong hash,long address,byte* row){
        var number=(int)(address>>16);
        if(IsKeptWhole(ref p.Blocks[number])){
            if(CountRead(ref p.Blocks[number])){
                var id=p.Ids[number];
                u.Leave();
                try{
                    this.LoadAside(p,number,id);
                }finally{
                    u.Return();
                }
            }else{
            }
            return;
        }else{
        }
        var size=SizeOf(row);
        if(this.cursors.Count!=0||size>BlockBytes){
            return;
        }else{
        }
        var room=true;
        this.ranges!.EnterWrite(range);
        this.EnterLedger(p);
        try{
            var slot=FindEntry(p,hash,address);
            if(slot>=0){
                var to=this.Append(p,size,SpareBytes,out var copied);
                if(to==null){
                    room=false;
                }else{
                    Unsafe.CopyBlockUnaligned(to,row,(uint)(size-Unused(row)));
                    this.Replace(u,p,slot,hash,address,copied,size);
                }
            }else{
            }
        }finally{
            this.ExitLedger(p);
            this.ranges.ExitWrite(range);
        }
        if(!room){
            this.MakeRoomAside(u);
        }else if(p.DeadBytes>=p.NextSweep){
            this.Sweep(u,p.Number);
        }else{
        }
    }
    // ---- 書く ----
    /// <returns>足した、書き換えた、消した行があるか。Put では、新しく足したか。</returns>
    private bool ChangeByRange<TSource>(Usage u,Change change,ref TKey key,ulong hash,scoped ReadOnlySpan<byte> bytes,ref TRow row,scoped ReadOnlySpan<byte> rest,ColumnSet<TRow>? columns,bool read,out TRow removed) where TSource:struct,IRowSource{
        var range=RangeOf(hash);
        var asked=false;
        for(var tries=0;tries<=RangeTries;tries++){
            this.Refresh(u);
            var p=this.partitions[hash&(PartitionCount-1)];
            var result=false;
            long address;
            Step step;
            removed=default!;
            this.ranges!.EnterWrite(range);
            try{
                step=this.Probe(u,p,hash,ref key,bytes,out var found,out var slot,out address,out var at);
                if(step!=Step.Done){
                }else if(!found){
                    if(change is Change.Add or Change.Put){
                        step=this.InsertByRange<TSource>(p,slot,hash,ref key,bytes,ref row,rest);
                        result=true;
                    }else{
                    }
                }else if(change==Change.Add){
                }else if(change==Change.Remove){
                    if(read){
                        removed=Read(at);
                    }else{
                    }
                    this.RemoveByRange(u,p,slot,address,SizeOf(at));
                    result=true;
                }else{
                    step=this.OverwriteByRange(u,p,slot,hash,address,at,ref key,bytes,ref row,columns);
                    result=change==Change.Update;
                }
            }finally{
                this.ranges.ExitWrite(range);
            }
            if(step==Step.Done){
                if(p.DeadBytes>=p.NextSweep||change==Change.Remove&&result&&p.Count<p.NextShrink){
                    this.Sweep(u,p.Number);
                }else{
                }
                return result;
            }else if(step==Step.LoadFile&&this.TryPrepare(u,false)){
                this.Load(u,p,address,ref p.Blocks[(int)(address>>16)]);
            }else if(step==Step.MakeRoom&&!asked){
                asked=true;
                this.MakeRoomAside(u);
            }else{
                break;
            }
        }
        this.EnterWhole(u);
        try{
            removed=default!;
            return change switch{
                Change.Add=>this.Add<TSource>(u,ref key,hash,bytes,ref row,rest),
                Change.Put=>this.Put(u,key,row),
                Change.Update=>this.Update(u,key,row,columns!),
                _=>this.Remove(u,key,read,out removed),
            };
        }finally{
            this.ExitWhole(u);
        }
    }
    private Step InsertByRange<TSource>(Partition p,int slot,ulong hash,ref TKey key,scoped ReadOnlySpan<byte> bytes,ref TRow row,scoped ReadOnlySpan<byte> rest) where TSource:struct,IRowSource{
        this.EnterLedger(p);
        try{
            if(slot<0||(long)(p.UsedSlots+1)*4>(p.Mask+1L)*3){
                return Step.Whole;
            }else{
            }
            // 同じ区画のほかの範囲の人が、先にこの枠を使ったかもしれない。前の枠は全部埋まっているので、続きから探す
            while(p.Index[slot]>Removed){
                slot=(slot+1)&p.Mask;
            }
            if(this.Insert<TSource>(p,slot,hash,ref key,bytes,ref row,rest)){
                return Step.Done;
            }else{
                return Step.MakeRoom;
            }
        }finally{
            this.ExitLedger(p);
        }
    }
    /// <summary>枠は空きに戻さない。戻すと、同時に探している人が続きの枠を見落とす。</summary>
    private void RemoveByRange(Usage u,Partition p,int slot,long address,int size){
        this.EnterLedger(p);
        try{
            Volatile.Write(ref p.Index[slot],Removed);
            p.Count--;
            this.End(u,p,address,size);
        }finally{
            this.ExitLedger(p);
        }
    }
    private Step OverwriteByRange(Usage u,Partition p,int slot,ulong hash,long address,byte* at,ref TKey key,scoped ReadOnlySpan<byte> bytes,ref TRow row,ColumnSet<TRow>? columns){
        if(TStrategy.Size!=0&&this.cursors.Count==0&&IsWritable(ref p.Blocks[(int)(address>>16)])){
            // 帳簿は変わらない
            if(columns is null){
                TStrategy.Write(ref *at,ref key,ref row);
            }else{
                columns.Write(ref row,ref *(at+TStrategy.RowAt));
            }
            return Step.Done;
        }else{
        }
        this.EnterLedger(p);
        try{
            bool done;
            if(columns is null){
                done=this.Overwrite(u,p,slot,hash,address,at,ref key,bytes,ref row);
            }else{
                done=this.OverwriteColumns(u,p,slot,hash,address,at,ref key,bytes,ref row,columns);
            }
            if(done){
                return Step.Done;
            }else{
                return Step.MakeRoom;
            }
        }finally{
            this.ExitLedger(p);
        }
    }
}
