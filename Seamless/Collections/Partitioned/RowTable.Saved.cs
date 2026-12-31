using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Seamless.Execution;
namespace Seamless.Collections.Partitioned;
/// <remarks>
/// 保存は、前の保存から変わった塊だけを、そのままの並びで新しいファイルに書く。変わっていない塊は前のファイルにあるものを使い、不要な行の印だけを新しい一覧に書く。索引は書かず、開くときに行から作り直す。
/// 表の錠を持つのは、書く塊を選んで印を付ける間だけ。塊は、錠を離してから書く。印の付いた塊は、読めるが、書き換えも手放しもしない。
/// 開いた表の塊は、保存したファイルにある塊として始まる。
/// </remarks>
internal sealed unsafe partial class RowTable<TKey,TRow,TItem,TStrategy,TLock>{
    /// <summary>保存先。メモリだけのストアでは null。</summary>
    private readonly SavedTable? saved;
    /// <summary>途中の保存か、終わったが、まだ表に反映していない保存。</summary>
    private SaveJob? save;
    /// <summary>1回の保存で書く塊の組。表の錠を持って作り、保存する人が錠を持たずに書き、終わった後で錠を取った人が表に反映する。</summary>
    private sealed class SaveJob(Usage usage,System.Collections.Generic.HashSet<long> rewritten){
        /// <summary>保存しているスレッド。このスレッドが終わりを待つと、いつまでも終わらない。</summary>
        internal readonly int Thread=Environment.CurrentManagedThreadId;
        /// <summary>塊をファイルから読む置き場。</summary>
        internal readonly Usage Usage=usage;
        /// <summary>使うのをやめる、前の行のファイルの番号。</summary>
        internal readonly System.Collections.Generic.HashSet<long> Rewritten=rewritten;
        internal readonly List<SavedItem> Blocks=[];
        /// <summary>書いた塊の、行のファイルの中の位置、検査用の数、行の数。<see cref="Blocks"/> と同じ順に並ぶ。</summary>
        internal readonly List<(long At,ulong Hash,int Rows)> Written=[];
        /// <summary>前の保存から何も変わっていなければ null。</summary>
        internal SavedTable.Writer? Writer;
        internal SavedTable.Save? Save;
        internal long Count;
        /// <summary>読み終えて、場所を手放した塊の数。</summary>
        internal int Released;
        internal bool IsCommitted;
        private readonly ManualResetEventSlim finished=new();
        internal bool IsFinished=>this.finished.IsSet;
        internal void Wait()=>this.finished.Wait();
        internal void SetFinished(bool committed){
            this.IsCommitted=committed;
            this.finished.Set();
        }
    }
    /// <summary>保存で書く塊の、印を付けた時点の様子。</summary>
    /// <param name="File">メモリになければ、ファイルの中の位置。メモリにあれば -1。</param>
    /// <param name="Hash">保存したファイルから写す塊の、検査用の数。</param>
    /// <param name="Dead">不要な行の印。1つもなければ空。</param>
    private readonly record struct SavedItem(Partition Partition,int Number,long Id,nint Memory,long File,int Used,ulong? Hash,ulong[] Dead);
    /// <summary>ストアから呼ばれた処理のために、表全体を押さえる。ストアがもう押さえていれば、取り直さない。</summary>
    /// <returns>ここで錠を取ったか。</returns>
    private bool EnterFromStore(){
        var entered=false;
        if(TLock.IsShared&&!this.gate!.IsHeldForWrite){
            this.gate.EnterWrite();
            entered=true;
        }else{
        }
        this.whole=TLock.IsShared;
        this.CompleteFlush();
        this.CompleteSave(false);
        return entered;
    }
    private void ExitFromStore(bool entered){
        this.whole=false;
        if(entered){
            this.gate!.ExitWrite();
        }else{
        }
    }
    /// <summary>この表には使用区間がないので、作業用の置き場だけを持つ。</summary>
    private static Usage StoreUsage()=>new(){Whole=true};
    // ---- 保存 ----
    /// <summary>次の保存が確定すると、前の保存だけが使うファイルを消す。</summary>
    bool IStoreComponent.InvalidatesOlderSaves=>true;
    /// <summary>詰め直しと、作業用のメモリの確保を済ませる。塊に印を付け始めると、同じコンテナーの表がその分のメモリを空けられなくなるので、先に全部の表で行う。</summary>
    void ISteppedSave.Prepare(){
        var entered=this.EnterFromStore();
        var u=StoreUsage();
        try{
            ObjectDisposedException.ThrowIf(this.IsDisposed,this);
            if(this.owner!.Kind==StoreKind.Temporary){
                // 一時ストアの表は、作るときには形を知らせない。保存した後に同じ名前で作り直したときのために、ここで残す
                this.owner.CheckRows(this.Name,TStrategy.Describe());
            }else{
            }
            this.FreeDeadBlocks();
            var rewritten=this.ChooseRewrites();
            if(rewritten.Count!=0&&this.cursors.Count==0){
                foreach(var p in this.partitions){
                    this.MergeRows(u,p,rewritten);
                }
            }else{
                // 開いている列挙が読む行は、動かさない。塊のまま写す
            }
            var job=new SaveJob(u,rewritten);
            this.GrowToRead(job);
            this.save=job;
        }catch{
            this.FreeBuffers(u);
            throw;
        }finally{
            this.ExitFromStore(entered);
        }
    }
    /// <summary>範囲の錠では、行が全部不要になった塊も、片付けまで残る。前の保存のファイルを指したままだと、そのファイルを消せない。</summary>
    private void FreeDeadBlocks(){
        if(TLock.Ranges!=0){
            foreach(var p in this.partitions){
                for(var number=1;number<p.Top;number++){
                    ref var block=ref p.Blocks[number];
                    if(block.Size!=0&&block.DeadBytes==block.Used&&!block.Spilling){
                        this.FreeBlock(p,number);
                    }else{
                    }
                }
            }
        }else{
        }
    }
    /// <summary>書く塊に印を付け、変わっていない塊を一覧に書く。</summary>
    void ISteppedSave.Capture(){
        var entered=this.EnterFromStore();
        try{
            var job=this.save!;
            job.Count=this.Count;
            if(job.Rewritten.Count==0&&this.saved!.Current is {} current&&current.Rows==job.Count&&current.Mixing==RowBytes.Mixing&&!this.HasUnsaved(job.Rewritten)){
                // 保存した塊の行は減るだけなので、件数が同じで、新しい塊もなければ、中身は前の保存と同じ
                return;
            }else{
            }
            // ほかの表が場所を空けるために、この表の塊をファイルへ移したかもしれない
            this.GrowToRead(job);
            job.Writer=new(this.saved!);
            Span<ulong> marks=stackalloc ulong[RowBlocks.DeadWords(BlockBytes)];
            foreach(var p in this.partitions){
                for(var number=1;number<p.Top;number++){
                    ref var block=ref p.Blocks[number];
                    if(!HasRows(p,number)){
                        continue;
                    }else{
                    }
                    var dead=marks[..RowBlocks.DeadWords(block.Used)];
                    if(!CollectDead(p,number,dead)){
                        dead=default;
                    }else{
                    }
                    if(this.StaysInFile(ref block,job.Rewritten)){
                        var (hash,rows)=p.Saved[number];
                        job.Writer.Keep(p.Number,block.Used,rows-CountOf(dead),this.files!.FileOf(block.File),BlockFiles.PositionOf(block.File),hash,dead);
                    }else{
                        this.Select(job,p,number,dead);
                    }
                }
            }
        }finally{
            this.ExitFromStore(entered);
        }
    }
    private void Select(SaveJob job,Partition p,int number,ReadOnlySpan<ulong> dead){
        ref var block=ref p.Blocks[number];
        var file=-1L;
        ulong? hash=null;
        if(block.Memory==null){
            file=block.File;
            this.files!.Hold(file);
            if(BlockFiles.IsSaved(file)){
                hash=p.Saved[number].Hash;
            }else{
            }
        }else{
        }
        block.Spilling=true;
        if(p.Current==number){
            p.Current=0;
        }else{
        }
        job.Blocks.Add(new(p,number,p.Ids[number],(nint)block.Memory,file,block.Used,hash,dead.ToArray()));
    }
    /// <summary>印を付けた塊を書く。表の錠は持たない。</summary>
    string IStoreComponent.Save(){
        var job=this.save!;
        if(job.Writer is not {} writer){
            return this.saved!.Current!.State;
        }else{
        }
        foreach(var item in job.Blocks){
            var data=(byte*)item.Memory;
            if(data==null){
                data=job.Usage.Work;
                this.files!.Read(new(data,item.Used),item.File);
                this.files.Release(item.File);
            }else{
            }
            job.Released++;
            var rows=Tidy(data,item.Used);
            var (at,hash)=writer.Add(item.Partition.Number,rows-CountOf(item.Dead),new(data,item.Used),item.Dead);
            if(item.Hash is {} expected&&expected!=hash){
                throw SavedTable.Broken(this.saved!.Place,"前の保存から写す塊の検査用の数が合いません。");
            }else{
            }
            job.Written.Add((at,hash,rows));
        }
        job.Save=writer.Complete(job.Count,RowBytes.Mixing);
        return job.Save.State;
    }
    /// <summary>行の後ろの使っていない所には、前に置いたほかの値が残っているので、0にする。読んでいる人は、そこを見ない。</summary>
    /// <returns>不要な行も含めた行の数。</returns>
    private static int Tidy(byte* data,int used){
        var rows=0;
        for(var offset=0;offset<used;rows++){
            var row=data+offset;
            var size=SizeOf(row);
            int unused;
            if(TStrategy.Size!=0){
                unused=size-TStrategy.Size;
            }else{
                unused=Unused(row);
            }
            new Span<byte>(row+size-unused,unused).Clear();
            offset+=size;
        }
        return rows;
    }
    void IStoreComponent.Flush()=>this.save!.Writer?.Sync();
    void ISteppedSave.Finish(bool committed){
        if(this.save is not {IsFinished:false} job){
            // 準備の前に止まった
            return;
        }else{
        }
        try{
            this.FreeBuffers(job.Usage);
            foreach(var item in job.Blocks[job.Released..]){
                if(item.Memory==0){
                    this.files!.Release(item.File);
                }else{
                }
            }
            if(committed){
                job.Writer?.Dispose();
                if(job.Written.Count!=0){
                    // まだ誰もこのファイルを読んでいないうちに、開き直す
                    job.Save!.Files[job.Save.Number].Seal();
                }else{
                }
            }else{
                job.Writer?.Discard();
            }
        }finally{
            job.SetFinished(committed);
        }
        if(!TLock.IsShared||this.gate!.IsHeldForWrite){
            this.ApplySave();
        }else if(this.gate.TryEnterWrite(ApplyMilliseconds)){
            try{
                this.ApplySave();
            }finally{
                this.gate.ExitWrite();
            }
        }else{
            // 使っている人がいる。次に表を変える人か、次の保存が反映する
        }
    }
    /// <summary>保存を終えた人が、表の錠を待つ時間。ストアの錠を持っているので、長くは待たない。</summary>
    private const int ApplyMilliseconds=10;
    /// <summary>終わった保存を表に反映する。確定していれば、書いた塊は新しいファイルを指し、前の保存のファイルを消す。書く側の錠を持って呼ぶ。</summary>
    private void ApplySave(){
        if(this.save is not {IsFinished:true} job){
            return;
        }else{
        }
        this.save=null;
        RowsFile? file=null;
        if(job.IsCommitted&&job.Written.Count!=0){
            file=job.Save!.Files[job.Save.Number];
            this.files!.Add(file);
        }else{
        }
        for(var i=0;i<job.Blocks.Count;i++){
            var (p,number,id,_,_,_,_,_)=job.Blocks[i];
            ref var block=ref p.Blocks[number];
            if(p.Ids[number]!=id||block.Size==0){
                continue;
            }else{
            }
            block.Spilling=false;
            if(file is not null){
                if(block.File>=0){
                    this.files!.Free(block.File,block.Size);
                }else{
                }
                var (at,hash,rows)=job.Written[i];
                block.File=this.files!.Point(file,at);
                p.Saved[number]=(hash,rows);
            }else{
            }
            if(block.DeadBytes==block.Used){
                this.FreeBlock(p,number);
            }else{
            }
        }
        if(job.IsCommitted){
            if(job.Save is not null){
                this.saved!.Accept(job.Save);
            }else{
            }
            this.saved!.DeleteUnused();
        }else{
        }
    }
    /// <summary>途中の保存があれば、終わるのを待って反映する。保存する人は、塊を選んだ後は表の錠を待ち続けないので、互いに待つことはない。</summary>
    /// <param name="required">塊を片付けるので、終わっていなければならない。false なら、保存しているスレッドが自分を待つときは何もしない。</param>
    private void CompleteSave(bool required){
        if(this.save is not {} job){
            return;
        }else if(!job.IsFinished&&(!TLock.IsShared||job.Thread==Environment.CurrentManagedThreadId)){
            if(required){
                throw new InvalidOperationException("The table is being saved by this thread.");
            }else{
                return;
            }
        }else{
        }
        job.Wait();
        this.ApplySave();
    }
    // ---- 書く塊を選ぶ ----
    /// <summary>次の保存に入れる行があるか。</summary>
    private static bool HasRows(Partition p,int number){
        ref var block=ref p.Blocks[number];
        if(block.DeadBytes==block.Used){
            return false;
        }else if(OldsOf(p,number) is not {} olds){
            return true;
        }else{
            var ended=0L;
            foreach(var old in olds.Values){
                if(old.Bytes is null){
                    ended+=old.Size;
                }else{
                }
            }
            return block.DeadBytes+ended<block.Used;
        }
    }
    private static System.Collections.Generic.Dictionary<int,Old>? OldsOf(Partition p,int number){
        if(p.Olds is {} all&&number<all.Length){
            return all[number];
        }else{
            return null;
        }
    }
    /// <summary>不要な行と、開いている列挙のためだけに残した行の印を集める。</summary>
    /// <returns>1つでもあるか。</returns>
    private static bool CollectDead(Partition p,int number,Span<ulong> dead){
        ref var block=ref p.Blocks[number];
        if(block.Dead!=null){
            new ReadOnlySpan<ulong>(block.Dead,dead.Length).CopyTo(dead);
        }else{
            dead.Clear();
        }
        if(OldsOf(p,number) is {} olds){
            foreach(var (at,old) in olds){
                if(old.Bytes is null){
                    dead[at>>6]|=1UL<<at;
                }else{
                }
            }
        }else{
        }
        return dead.ContainsAnyExcept(0UL);
    }
    private static int CountOf(ReadOnlySpan<ulong> dead){
        var count=0;
        foreach(var bits in dead){
            count+=BitOperations.PopCount(bits);
        }
        return count;
    }
    /// <summary>塊が保存したファイルにあり、そのファイルを次の保存でも使うか。</summary>
    private bool StaysInFile(ref Block block,System.Collections.Generic.HashSet<long> rewritten)=>
        block.File>=0&&BlockFiles.IsSaved(block.File)&&!rewritten.Contains(this.files!.FileOf(block.File).Number);
    private bool HasUnsaved(System.Collections.Generic.HashSet<long> rewritten){
        foreach(var p in this.partitions){
            for(var number=1;number<p.Top;number++){
                if(!this.StaysInFile(ref p.Blocks[number],rewritten)&&HasRows(p,number)){
                    return true;
                }else{
                }
            }
        }
        return false;
    }
    /// <summary>使うのをやめて、残りの行を新しいファイルへ写す、前の行のファイルを選ぶ。</summary>
    private System.Collections.Generic.HashSet<long> ChooseRewrites(){
        var unsaved=0L;
        var lives=new System.Collections.Generic.Dictionary<RowsFile,long>();
        foreach(var p in this.partitions){
            for(var number=1;number<p.Top;number++){
                ref var block=ref p.Blocks[number];
                if(!HasRows(p,number)){
                }else if(block.File>=0&&BlockFiles.IsSaved(block.File)){
                    CollectionsMarshal.GetValueRefOrAddDefault(lives,this.files!.FileOf(block.File),out _)+=block.Used-block.DeadBytes;
                }else{
                    unsaved+=block.Used-block.DeadBytes;
                }
            }
        }
        return SavedTable.ChooseRewrites(unsaved,lives.Select(static each=>(each.Key.Number,each.Value,each.Key.Length-RowsFile.HeaderBytes)));
    }
    /// <summary>使うのをやめるファイルの塊のうち、小さい塊と、不要な行の多い塊の行を、新しい塊にまとめる。場所が足りなければ、塊のまま写す。</summary>
    private void MergeRows(Usage u,Partition p,System.Collections.Generic.HashSet<long> rewritten){
        if(p.OldCount!=0){
            return;
        }else{
        }
        var numbers=new List<int>();
        var worthwhile=p.Current!=0;
        for(var number=1;number<p.Top;number++){
            ref var block=ref p.Blocks[number];
            if(block.Used==0||block.File<0||this.StaysInFile(ref block,rewritten)||!BlockFiles.IsSaved(block.File)||block.Used-block.DeadBytes>=BlockBytes/2){
                continue;
            }else{
                worthwhile|=numbers.Count!=0||block.DeadBytes!=0;
                numbers.Add(number);
            }
        }
        if(worthwhile){
            foreach(var number in numbers){
                if(this.TryMakeRoomToRead(SpareBytes)){
                    this.MoveRows(u,p,number);
                }else{
                    return;
                }
            }
        }else{
        }
    }
    /// <summary>ファイルから読んで書く塊が入る置き場を用意する。置き場を取るために塊がファイルへ移ることがあるので、足りるまでくり返す。</summary>
    private void GrowToRead(SaveJob job){
        var u=job.Usage;
        while(true){
            var largest=0;
            foreach(var p in this.partitions){
                for(var number=1;number<p.Top;number++){
                    ref var block=ref p.Blocks[number];
                    if(block.Memory==null&&block.Used>largest&&!this.StaysInFile(ref block,job.Rewritten)&&HasRows(p,number)){
                        largest=block.Used;
                    }else{
                    }
                }
            }
            if(largest<=u.WorkCapacity){
                return;
            }else{
                this.Grow(u,ref u.Work,ref u.WorkCapacity,largest);
            }
        }
    }
    // ---- 開き直し ----
    void IStoreComponent.Load(string state){
        var entered=this.EnterFromStore();
        try{
            ObjectDisposedException.ThrowIf(this.IsDisposed,this);
            var before=this.partitions;
            this.saved!.Accept(this.Replace(state,out _,out _));
            if(this.cursors.Count!=0){
                // 開いている列挙は行だけを読む
                foreach(var p in before){
                    this.FreeIndex(p);
                }
            }else{
                this.FreeCleared();
            }
        }finally{
            this.ExitFromStore(entered);
        }
    }
    void IStoreComponent.ValidateLoad(string state){
        var entered=this.EnterFromStore();
        try{
            ObjectDisposedException.ThrowIf(this.IsDisposed,this);
            var before=this.partitions;
            var save=this.Replace(state,out var count,out var liveBytes);
            this.Restore(before,count,liveBytes);
            this.saved!.Cancel(save);
        }finally{
            this.ExitFromStore(entered);
        }
    }
    /// <summary>
    /// 表の中身を、保存した内容に替える。前の区画は <see cref="cleared"/> に移すので、索引を置く場所が足りなければ、その行もファイルへ移る。
    /// 途中で例外になったら、前の中身に戻す。
    /// </summary>
    private SavedTable.Save Replace(string state,out long count,out long liveBytes){
        var before=this.partitions;
        count=this.count;
        liveBytes=this.liveBytes;
        var save=this.saved!.Open(state);
        this.cleared.Add(before);
        this.partitions=NewPartitions();
        this.ResetTotals(0,0);
        var u=StoreUsage();
        try{
            if(save.Mixing==RowBytes.Mixing){
                this.Attach(u,save);
            }else{
                this.Reinsert(u,save);
            }
            if(this.Count!=save.Rows){
                throw SavedTable.Broken(this.saved.Place,$"行は {save.Rows} 件のはずですが、{this.Count} 件です。");
            }else{
            }
            return save;
        }catch{
            this.Restore(before,count,liveBytes);
            this.saved.Cancel(save);
            throw;
        }finally{
            this.FreeBuffers(u);
        }
    }
    private void Restore(Partition[] before,long count,long liveBytes){
        this.FreeAll(this.partitions);
        this.partitions=before;
        this.cleared.Remove(before);
        this.ResetTotals(count,liveBytes);
        foreach(var p in before){
            for(var number=1;number<p.Top;number++){
                ref var block=ref p.Blocks[number];
                if(block.Memory==null){
                    this.spilledBytes+=block.Used-block.DeadBytes;
                }else{
                }
            }
        }
    }
    private void ResetTotals(long count,long liveBytes){
        this.count=count;
        this.liveBytes=liveBytes;
        this.spilledBytes=0;
        this.evictPartition=0;
        this.evictBlock=0;
    }
    /// <summary>保存したファイルの塊をそのまま使い、索引だけを作る。</summary>
    private void Attach(Usage u,SavedTable.Save save){
        var rows=new long[PartitionCount];
        foreach(var each in this.saved!.Blocks(save)){
            rows[each.Partition]+=each.Rows;
        }
        for(var i=0;i<rows.Length;i++){
            if(rows[i]!=0){
                // 1件足しても広げなくてよい大きさ
                var slots=Math.Max(FirstIndexSlots,(long)BitOperations.RoundUpToPowerOf2((ulong)(rows[i]*4/3+2)));
                if(slots>1L<<30){
                    throw new InvalidOperationException("The index of one partition cannot hold more rows.");
                }else{
                }
                this.NewIndex(this.partitions[i],(int)slots,this.placement==IndexPlacement.Mapped);
            }else{
            }
        }
        foreach(var each in this.saved.Blocks(save)){
            if(each.Rows!=0){
                var p=this.partitions[each.Partition];
                var number=this.PointAt(p,save,each);
                this.IndexRows(p,number,each,this.ReadSaved(u,save,each));
            }else{
                // 不要な行だけの塊は、読む人がいない
            }
        }
    }
    /// <summary>保存したファイルの中の塊を、この表の塊にする。</summary>
    private int PointAt(Partition p,SavedTable.Save save,SavedBlock saved){
        this.Borrow(DeadMapBytes(saved.Used),0);
        var number=this.TakeNumber(p);
        ref var block=ref p.Blocks[number];
        block=new(){Size=saved.Used,Used=saved.Used,File=this.files!.Point(save.Files[saved.File],saved.At),Born=this.version};
        if(!saved.Dead.IsEmpty){
            block.Dead=(ulong*)NativeMemory.AllocZeroed((nuint)DeadMapBytes(saved.Used));
            saved.Dead.Span.CopyTo(new(block.Dead,saved.Dead.Length));
        }else{
        }
        p.Saved[number]=(saved.Hash,saved.Rows+CountOf(saved.Dead.Span));
        this.largestBlock=Math.Max(this.largestBlock,saved.Used);
        return number;
    }
    private void IndexRows(Partition p,int number,SavedBlock saved,byte* data){
        var rows=0;
        var live=0;
        for(var offset=0;offset<saved.Used;){
            var row=data+offset;
            var size=this.CheckedSize(row,saved.Used-offset);
            if(!IsDead(ref p.Blocks[number],offset)){
                var hash=HashOf(row);
                if((int)(hash&(PartitionCount-1))!=p.Number||++rows>saved.Rows){
                    throw SavedTable.Broken(this.saved!.Place,"塊の中の行が、一覧と合いません。");
                }else{
                }
                PlaceRow(p,hash,(long)number<<16|(uint)offset>>3);
                live+=size;
            }else{
            }
            offset+=size;
        }
        if(rows!=saved.Rows){
            throw SavedTable.Broken(this.saved!.Place,"塊の中の行が、一覧と合いません。");
        }else{
        }
        p.Blocks[number].DeadBytes=saved.Used-live;
        p.LiveBytes+=live;
        p.DeadBytes+=saved.Used-live;
        p.NextSweep=p.DeadBytes+BlockBytes;
        this.spilledBytes+=live;
        if(TLock.Ranges==0){
            this.liveBytes+=live;
        }else{
        }
        this.AddCount(p,rows);
    }
    private void AddCount(Partition p,int rows){
        p.Count+=rows;
        if(TLock.Ranges==0){
            this.count+=rows;
        }else{
        }
    }
    /// <summary>キーの混ぜ方が変わったので、行を1件ずつ入れ直す。</summary>
    private void Reinsert(Usage u,SavedTable.Save save){
        // 索引を広げるときに、別の塊を読む
        var other=StoreUsage();
        try{
            foreach(var each in this.saved!.Blocks(save)){
                var data=this.ReadSaved(u,save,each);
                for(var offset=0;offset<each.Used;){
                    var row=data+offset;
                    var size=this.CheckedSize(row,each.Used-offset);
                    if(each.Dead.IsEmpty||(each.Dead.Span[offset>>9]>>(offset>>3)&1)==0){
                        var hash=HashOf(row);
                        var p=this.partitions[hash&(PartitionCount-1)];
                        this.EnsureSlot(other,p);
                        var to=this.Append(p,size,SpareBytes,out var address);
                        Unsafe.CopyBlockUnaligned(to,row,(uint)size);
                        PlaceRow(p,hash,address);
                        this.AddCount(p,1);
                    }else{
                    }
                    offset+=size;
                }
            }
        }finally{
            this.FreeBuffers(other);
        }
    }
    private byte* ReadSaved(Usage u,SavedTable.Save save,SavedBlock saved){
        this.Grow(u,ref u.Work,ref u.WorkCapacity,saved.Used);
        this.saved!.Read(save,saved,new(u.Work,saved.Used));
        return u.Work;
    }
    /// <summary>行の大きさ。行が塊からはみ出していれば例外。</summary>
    private int CheckedSize(byte* row,int left){
        long size;
        if(TStrategy.Size!=0){
            size=Round(TStrategy.Size);
        }else if(left<Header||Capacity(row)<0||KeyLength(row)<0||RestLength(row)<0||(long)KeyLength(row)+RestLength(row)>Capacity(row)){
            size=0;
        }else{
            size=(long)Header+Capacity(row);
            this.largestRow=(int)Math.Max(this.largestRow,Math.Min(size,left));
        }
        if(size<=0||size>left||size%8!=0){
            throw SavedTable.Broken(this.saved!.Place,"塊の中の行の長さが正しくありません。");
        }else{
            return (int)size;
        }
    }
    /// <summary>前の実行が途中で止まって残った一時ファイルと、確定した保存にないファイルを消す。保存した内容の検査が通った後に呼ぶ。</summary>
    internal void DeleteLeftovers(){
        foreach(var path in Directory.EnumerateFiles(this.saved!.Place,"*.tmp")){
            var name=Path.GetFileName(path);
            if((name.StartsWith(SpillFile.Prefix,StringComparison.Ordinal)||name.StartsWith(MappedIndexFile.Prefix,StringComparison.Ordinal))&&path!=this.files!.SpillPath&&this.indexFile?.Owns(path)!=true){
                SavedTable.TryDelete(path);
            }else{
            }
        }
        this.saved.DeleteUnused();
    }
}
