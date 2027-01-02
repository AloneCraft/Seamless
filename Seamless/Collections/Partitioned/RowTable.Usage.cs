using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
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
    internal sealed class Usage:TableUse{
        /// <summary>このスレッドが次に使うもの。短い使用区間のたびに作ると、ごみ集めで全員が止まる。</summary>
        [ThreadStatic]private static Usage? spare;
        private RowTable<TKey,TRow,TItem,TStrategy,TLock> table=null!;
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
        /// <summary><see cref="Charged"/> が、表が先に確保した読み取りの置き場から来ているか。</summary>
        public bool FromScanReserve;
        /// <summary>覚えた行を写す場所の分も、借りてあるか。</summary>
        public bool CanRemember;
        /// <summary>錠を離した後にファイルへ書く塊。</summary>
        public FlushJob? Job;
        /// <summary>錠を離した後に場所を空けてもらう、同じコンテナーの表。</summary>
        public IMemorySharer? Relieves;
        /// <summary>予算から借りた量のうち、読む準備で決めた分。</summary>
        public long Prepared;
        public readonly List<Cursor> Cursors=[];
        public byte[]? Remembered;
        public int RememberedBytes;
        public readonly List<(ulong Hash,long Address,long Block,int At)> Rows=[];
        /// <summary>錠を離した後にメモリへ写す、保存したファイルの塊。</summary>
        public readonly List<(Partition Partition,int Number,long Id)> Loads=[];
        /// <param name="whole">範囲の錠の表を、全体で押さえるか。ほかの錠では、書くかどうかで決まる。</param>
        internal static Usage Rent(RowTable<TKey,TRow,TItem,TStrategy,TLock> table,bool writes,bool whole){
            var u=spare??new();
            spare=null;
            u.table=table;
            u.Gate=table.gate;
            u.Writes=writes;
            if(TLock.Ranges!=0){
                u.Whole=whole;
            }else{
                u.Whole=writes;
            }
            u.IsInside=false;
            u.Companions=null;
            u.Group=null;
            return u;
        }
        internal override bool TryPrepare()=>this.table.TryPrepare(this,false);
        internal override void Reserve()=>this.table.Reserve(this,false);
        internal override void StartWriting()=>this.table.StartWriting(this);
        internal override void Cancel()=>this.table.Cancel(this);
        internal override void Close()=>this.table.Close(this);
        internal override void WriteOut(){
            if(this.Job is {} job){
                this.Job=null;
                this.table.Flush(job);
            }else{
            }
        }
        internal override void Finish()=>this.table.Finish(this);
        /// <summary>置き場は、もう返してある。</summary>
        internal void GiveBack(){
            this.FileReads=0;
            this.Steps.Clear();
            this.table=null!;
            this.Gate=null;
            spare=this;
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
    internal LockWaits Waits{
        get{
            if(this.gate is null){
                return default;
            }else if(this.ranges is null){
                return this.gate.Waits;
            }else{
                var (count,time)=this.ranges.Waits;
                return new(this.gate.Waits.Count+count,this.gate.Waits.Time+time);
            }
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static bool CanMove(Usage u)=>!TLock.IsShared||u.Whole;
    // ---- 使い始めと使い終わり ----
    /// <summary>この表だけの使用区間を始める。</summary>
    internal Usage Begin(bool writes,bool whole=false){
        var u=Usage.Rent(this,writes,whole);
        TableUse use=u;
        if(TLock.IsShared){
            ThreadUsage.Begin(u);
        }else{
        }
        try{
            if(TLock.IsShared&&!u.Whole){
                var shared=this.gate!;
                // 単独の表は複数表の走査を省く。予算不足の場合だけ書込側で場所を空ける。
                while(true){
                    u.Slot=shared.EnterRead();
                    try{
                        if(u.TryPrepare()){
                            u.IsInside=true;
                            break;
                        }
                    }finally{
                        if(!u.IsInside){shared.ExitRead(u.Slot);}
                    }
                    shared.EnterWrite();
                    try{u.Reserve();}finally{shared.ExitWrite();}
                }
            }else{
                TableUse.Enter(new(in use));
            }
            return u;
        }catch{
            u.Cancel();
            if(TLock.IsShared){
                ThreadUsage.End();
            }else{
            }
            throw;
        }
    }
    internal void End(Usage u){
        TableUse use=u;
        try{
            if(TLock.IsShared&&!u.Whole){
                try{u.Close();}finally{u.Leave();}
            }else{
                TableUse.Exit(new(in use));
            }
        }finally{
            if(TLock.IsShared){
                ThreadUsage.End();
            }else{
            }
        }
        u.WriteOut();
        u.Finish();
    }
    /// <summary>使い始めたスレッドでなければ例外。</summary>
    internal void CheckOwner(Usage u){
        if(TLock.IsShared){
            ThreadUsage.CheckOwner(u);
        }else{
        }
    }
    private void StartWriting(Usage u){
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        if(TLock.IsShared){
            this.whole=true;
            this.FinishFlush();
            this.ApplySave();
        }else if(this.single is not null){
            throw new InvalidOperationException("The store already has an open collection. Dispose it before creating another.");
        }else{
            this.single=u;
        }
    }
    /// <summary>読む人は場所を空けられないので、ファイルを読むのに要る分を先に借りておく。借りられなければ false。</summary>
    /// <param name="block">塊を必ず1つ借りる。false なら、ファイルに行があるときだけ借りる。</param>
    private bool TryPrepare(Usage u,bool block){
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        var more=this.Need(block)-u.Prepared;
        if(more<=0){
            return true;
        }else if(u.Charged==0){
            u.Charged=Interlocked.Exchange(ref this.lent[u.Slot].Value,0);
        }else{
        }
        // 前の人が残した分や、場所を空けて借りた分が、もうあるかもしれない
        var left=u.Charged-u.Prepared;
        if(more<=left||this.memory.TryAdd(more-left)){
            u.Prepared+=more;
            u.Charged=Math.Max(u.Charged,u.Prepared);
            u.Spare+=more;
            u.CanRemember=u.Charged>=u.Prepared+RememberBytes;
            return true;
        }else{
            return false;
        }
    }
    private void Reserve(Usage u,bool block){
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        var more=this.Need(block)-u.Charged;
        if(more>0){
            this.Borrow(more,0);
            u.Charged+=more;
        }else{
        }
    }
    private long Need(bool block){
        if(block){
            return this.largestBlock;
        }else if(this.spilledBytes==0){
            return 0;
        }else if(TLock.Ranges!=0){
            // 範囲の錠では1行ずつしか読まない
            if(TStrategy.Size!=0){
                return Round(TStrategy.Size);
            }else{
                return Math.Max(ReadBytes,Volatile.Read(ref this.largestRow));
            }
        }else if(TStrategy.Size!=0){
            return this.largestBlock+Round(TStrategy.Size);
        }else{
            return this.largestBlock*2L;
        }
    }
    /// <summary>塊を写して読むための置き場として、表が先に確保した量。0 は確保していない。</summary>
    private long scanReserve;
    private int scanReserveLent;
    /// <summary>
    /// 読み取りの置き場を、塊1つ分だけ先に確保する。確保してあれば、最初の列挙はほかに予算を借りずに読める。
    /// 予算が足りなければ何もしない。表が閉じるまで持つ。
    /// </summary>
    internal void EnsureScanReserve(){
        if(Volatile.Read(ref this.scanReserve)==0&&this.memory.TryAdd(BlockBytes)){
            if(Interlocked.CompareExchange(ref this.scanReserve,BlockBytes,0)!=0){
                this.memory.Return(BlockBytes);
            }else{
            }
        }else{
        }
    }
    /// <summary>写しながら読む列挙の置き場を借りる。先に確保した分が空いていて足りれば、それを使う。</summary>
    private void ReserveCopy(Usage u){
        var reserve=Volatile.Read(ref this.scanReserve);
        if(u.Charged==0&&this.Need(true)<=reserve&&Interlocked.CompareExchange(ref this.scanReserveLent,1,0)==0){
            u.Charged=reserve;
            u.FromScanReserve=true;
        }else{
            this.Reserve(u,true);
        }
    }
    /// <summary>借りた分を返す。先に確保した分は予算へ戻さず、次の列挙のために空ける。</summary>
    private void ReturnCopy(Usage u){
        if(u.FromScanReserve){
            u.FromScanReserve=false;
            this.memory.Return(u.Charged-this.scanReserve);
            Volatile.Write(ref this.scanReserveLent,0);
        }else{
            this.memory.Return(u.Charged);
        }
    }
    private void Cancel(Usage u){
        this.memory.Return(u.Charged);
        if(this.single==u){
            this.single=null;
        }else{
        }
    }
    private void Close(Usage u){
        foreach(var cursor in u.Cursors){
            cursor.Abandon();
        }
        if(UsesRanges(u)){
            // 列挙は、使用中の印を外してから片付ける
            return;
        }else if(CanMove(u)){
            foreach(var cursor in u.Cursors){
                if(this.Forget(cursor)){
                    this.Settle(u);
                }else{
                }
            }
            if(TLock.IsShared){
                this.PlanFlush(u);
                this.whole=false;
            }else{
            }
        }else{
        }
        u.Cursors.Clear();
    }
    private void Finish(Usage u){
        try{
            if(TLock.IsShared){
                foreach(var cursor in u.Cursors){
                    this.CloseSnapshot(cursor,cursor.CopyUsage);
                }
                u.Cursors.Clear();
                if(u.Rows.Count!=0){
                    this.PromoteRemembered(u);
                }else{
                }
                foreach(var (p,number,id) in u.Loads){
                    this.LoadAside(p,number,id);
                }
                u.Relieves?.Relieve();
            }else{
                this.single=null;
            }
        }finally{
            u.Relieves=null;
            u.Loads.Clear();
            this.FreeBuffers(u);
            u.GiveBack();
        }
    }
    private void FreeBuffers(Usage u){
        NativeMemory.AlignedFree(u.Loaded);
        NativeMemory.AlignedFree(u.Work);
        u.Loaded=null;
        u.LoadedCapacity=0;
        u.LoadedBlock=0;
        u.Work=null;
        u.WorkCapacity=0;
        u.Prepared=0;
        if(u.Remembered is not null){
            ArrayPool<byte>.Shared.Return(u.Remembered);
            u.Remembered=null;
            u.RememberedBytes=0;
            u.Rows.Clear();
        }else{
        }
        if(u.Charged!=0){
            // 大きな塊や全件読みのために多く借りた分は、手元に残さない
            if(u.FromScanReserve){
                this.ReturnCopy(u);
            }else if(CanMove(u)||u.Charged>this.largestBlock*2L+RememberBytes||Interlocked.CompareExchange(ref this.lent[u.Slot].Value,u.Charged,0)!=0){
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
                this.Borrow(more,spare);
            }else{
                this.memory.Add(more);
            }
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
    // ---- 保存した塊をメモリへ写す ----
    /// <summary>
    /// 保存したファイルの同じ塊から、この回数だけ行を読んだら、塊を丸ごとメモリへ写す。行だけを移すと、読んだだけで表が変わり、次の保存で書き直すことになる。
    /// 1回目から写すと、あちこちの行を1回ずつ読む人が、1行のために塊を読むことになる。
    /// </summary>
    private const int LoadReads=8;
    /// <summary>1つの使用区間で写す塊の数の上限。</summary>
    private const int LoadBlocks=16;
    /// <summary>行を移さずに、塊のまま扱うか。保存している途中の塊も、もうすぐ保存したファイルに移る。</summary>
    private static bool IsKeptWhole(ref Block block)=>block.File>=0&&(BlockFiles.IsSaved(block.File)||block.Spilling);
    /// <summary>行を1つ読んだ。塊を写す回数になったら true。</summary>
    private static bool CountRead(ref Block block){
        if(block.Used>BlockBytes){
            return false;
        }else if(block.Reads<LoadReads-1){
            block.Reads++;
            return false;
        }else{
            return true;
        }
    }
    /// <summary>
    /// ファイルにある塊を、予算の空きの範囲でメモリへ写す。開き直した表の全件読みを、ファイルから読まずに済むようにする。
    /// 空きがなくなったらそこで止める。ほかの表の行は追い出さない。
    /// </summary>
    internal void LoadResident(){
        var u=this.Begin(true,true);
        try{
            foreach(var p in this.partitions){
                for(var number=1;number<p.Top;number++){
                    ref var block=ref p.Blocks[number];
                    if(block.Size==0||block.Memory!=null||block.File<0){
                    }else if(!this.HasRoom(block.Size+SpareBytes)){
                        return;
                    }else{
                        this.LoadWhole(p,number);
                    }
                }
            }
        }finally{
            this.End(u);
        }
    }
    /// <summary>塊をメモリへ写す。場所が足りなければ何もしない。表を変えてよい人が呼ぶ。</summary>
    private void LoadWhole(Partition p,int number){
        if(this.TakeForLoad(p,number) is var memory&&memory==null){
            return;
        }else{
        }
        ref var block=ref p.Blocks[number];
        try{
            if(TLock.IsShared){
                var start=Stopwatch.GetTimestamp();
                this.files!.Read(new(memory,block.Used),block.File);
                this.CountHeldFile(start);
            }else{
                this.files!.Read(new(memory,block.Used),block.File);
            }
        }catch{
            this.GiveUpLoad(memory,block.Size);
            throw;
        }
        this.MoveIn(p,number,memory);
    }
    /// <summary>
    /// 塊をメモリへ写す。錠を1つも持たずに呼ぶ。ファイルを読む間は錠を離すので、ほかの人を止めない。
    /// </summary>
    private void LoadAside(Partition p,int number,long id){
        if(this.gate!.TryEnterWrite()){
        }else if(Interlocked.Add(ref this.missedRows,LoadReads)>=MissedRows){
            this.gate.EnterWrite();
        }else{
            // 次に読んだ人がまた試す
            return;
        }
        this.whole=true;
        this.missedRows=0;
        byte* memory;
        long file;
        int size;
        int used;
        try{
            if(!this.CanLoad(p,number,id)){
                return;
            }else{
            }
            memory=this.TakeForLoad(p,number);
            if(memory==null){
                return;
            }else{
            }
            ref var block=ref p.Blocks[number];
            (file,size,used)=(block.File,block.Size,block.Used);
            this.files!.Hold(file);
        }finally{
            this.ExitGate();
        }
        var moved=false;
        try{
            try{
                this.files.Read(new(memory,used),file);
            }finally{
                this.files.Release(file);
            }
            this.EnterGate();
            try{
                if(this.CanLoad(p,number,id)){
                    this.MoveIn(p,number,memory);
                    moved=true;
                }else{
                }
            }finally{
                this.ExitGate();
            }
        }catch(ObjectDisposedException) when(this.IsDisposed){
            // 読んでいる間に表が閉じられた。行はもう返してある
        }finally{
            if(!moved){
                this.GiveUpLoad(memory,size);
            }else{
            }
        }
    }
    /// <summary>見つけた塊が、まだこの表にあって、メモリにないか。</summary>
    private bool CanLoad(Partition p,int number,long id)=>!this.IsDisposed&&this.partitions[p.Number]==p&&p.Ids[number]==id&&p.Blocks[number] is {Size:not 0,Memory:null} block&&IsKeptWhole(ref block);
    /// <summary>塊を写す場所を、使っていない塊を手放してでも空ける。空けられなければ null。</summary>
    private byte* TakeForLoad(Partition p,int number){
        var size=p.Blocks[number].Size;
        if(this.TryMakeRoomToRead(size+SpareBytes)&&this.memory.TryAdd(size)){
            return (byte*)NativeMemory.AlignedAlloc((nuint)size,64);
        }else{
            return null;
        }
    }
    private void GiveUpLoad(byte* memory,int size){
        NativeMemory.AlignedFree(memory);
        this.memory.Return(size);
    }
    private void MoveIn(Partition p,int number,byte* memory){
        ref var block=ref p.Blocks[number];
        block.Memory=memory;
        block.Hot=true;
        this.spilledBytes-=block.Used-block.DeadBytes;
    }
    // ---- 読んだ行をメモリへ戻す ----
    [MethodImpl(MethodImplOptions.NoInlining)]private void MoveOrRemember(Usage u,Partition p,int slot,ulong hash,long address,byte* row){
        var number=(int)(address>>16);
        ref var block=ref p.Blocks[number];
        if(IsKeptWhole(ref block)){
            if(!CountRead(ref block)){
            }else if(CanMove(u)){
                this.LoadWhole(p,number);
            }else if(u.Loads.Count<LoadBlocks&&!u.Loads.Contains((p,number,p.Ids[number]))){
                u.Loads.Add((p,number,p.Ids[number]));
            }else{
            }
        }else if(CanMove(u)){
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
            u.Whole=true;
            fixed(byte* rows=u.Remembered){
                foreach(var (hash,address,id,at) in u.Rows){
                    var p=this.partitions[hash&(PartitionCount-1)];
                    var number=(int)(address>>16);
                    // ファイルの行は書き換わらない。同じ塊が残っていて、索引がまだ指していれば、写した中身は今の行と同じ。その間に保存した塊からは、行を移さない
                    if(number<p.Top&&p.Ids[number]==id&&!IsKeptWhole(ref p.Blocks[number])&&FindEntry(p,hash,address) is var slot and >=0){
                        this.Promote(u,p,slot,hash,address,rows+at);
                    }else{
                    }
                }
            }
        }finally{
            u.Whole=false;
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
