using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Seamless.Execution;
namespace Seamless.Collections.Partitioned;
/// <remarks>
/// 保存は、全部の塊をそのままの並びで新しいファイルに書く。索引は書かず、開くときに行から作り直す。
/// 開いた表の塊は、保存したファイルにある塊として始まり、溢れた塊と同じように、読んだ行からメモリへ移る。
/// </remarks>
internal sealed unsafe partial class RowTable<TKey,TRow,TItem,TStrategy,TLock>{
    /// <summary>保存先。メモリだけのストアでは null。</summary>
    private readonly SavedTable? saved;
    /// <summary>書き終えたが、ストアの目録がまだ指していない保存。</summary>
    private PendingSave? pending;
    /// <param name="Moves">書いたときにファイルにあった塊と、新しい行のファイルの中の位置。ファイルの塊は書き換わらないので、確定したら新しいファイルを指してよい。</param>
    private sealed record PendingSave(SavedTable.Writer Writer,SavedTable.Save Save,List<(Partition Partition,int Number,long Id,long At)> Moves);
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
    string IStoreComponent.Save(){
        var entered=this.EnterFromStore();
        try{
            ObjectDisposedException.ThrowIf(this.IsDisposed,this);
            this.SettlePending();
            if(this.owner!.Kind==StoreKind.Temporary){
                // 一時ストアの表は、作るときには形を知らせない。保存した後に同じ名前で作り直したときのために、ここで残す
                this.owner.CheckRows(this.Name,TStrategy.Describe());
            }else{
            }
            this.pending=this.WriteAll();
            return this.pending.Save.State;
        }finally{
            this.ExitFromStore(entered);
        }
    }
    private PendingSave WriteAll(){
        var u=StoreUsage();
        var writer=new SavedTable.Writer(this.saved!);
        try{
            var moves=new List<(Partition,int,long,long)>();
            Span<ulong> dead=stackalloc ulong[RowBlocks.DeadWords(BlockBytes)];
            foreach(var p in this.partitions){
                for(var number=1;number<p.Top;number++){
                    var used=p.Blocks[number].Used;
                    if(used==0){
                        continue;
                    }else{
                    }
                    var isInFile=p.Blocks[number].Memory==null;
                    var data=this.Whole(u,ref p.Blocks[number]);
                    var marks=dead[..RowBlocks.DeadWords(used)];
                    var rows=Tidy(p,number,data,used,marks);
                    if(!marks.ContainsAnyExcept(0UL)){
                        marks=default;
                    }else{
                    }
                    var at=writer.Add(p.Number,rows,new(data,used),marks);
                    if(isInFile){
                        moves.Add((p,number,p.Ids[number],at));
                    }else{
                    }
                }
            }
            return new(writer,writer.Complete(this.Count,RowBytes.Mixing),moves);
        }catch{
            writer.Discard();
            throw;
        }finally{
            this.FreeBuffers(u);
        }
    }
    /// <summary>
    /// 塊を書く前に、不要な行の印を集める。行の後ろの使っていない所には、前に置いたほかの値が残っているので、0にする。
    /// </summary>
    /// <returns>不要な行を除いた行の数。</returns>
    private static int Tidy(Partition p,int number,byte* data,int used,Span<ulong> dead){
        dead.Clear();
        var rows=0;
        for(var offset=0;offset<used;){
            var row=data+offset;
            var size=SizeOf(row);
            if(IsDead(ref p.Blocks[number],offset)||IsEnded(p,(long)number<<16|(uint)offset>>3)){
                dead[offset>>9]|=1UL<<(offset>>3);
            }else{
                rows++;
            }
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
    void IStoreComponent.Flush()=>this.pending!.Writer.Sync();
    void IStoreComponent.SaveCommitted(){
        var entered=this.EnterFromStore();
        try{
            this.Commit(this.pending!);
        }finally{
            this.ExitFromStore(entered);
        }
    }
    /// <summary>
    /// 前の保存の途中で例外になっていたら、確定したかを目録で確かめて、続きをするか、書いたファイルを消す。
    /// ほかの子資源の後始末が例外になると、確定しても知らせが来ないことがある。
    /// </summary>
    private void SettlePending(){
        if(this.pending is not {} save){
            return;
        }else if(this.owner!.TryGetSavedState(this.Name,out var state)&&state==save.Save.State){
            this.Commit(save);
        }else{
            save.Writer.Discard();
            this.pending=null;
        }
    }
    private void Commit(PendingSave save){
        this.pending=null;
        save.Writer.Dispose();
        if(save.Save.Files.TryGetValue(save.Save.Number,out var file)){
            this.files!.Add(file);
            foreach(var (p,number,id,at) in save.Moves){
                ref var block=ref p.Blocks[number];
                if(p.Ids[number]==id&&block.Size!=0){
                    this.files.Free(block.File,block.Size);
                    block.File=this.files.Point(file,at);
                }else{
                }
            }
        }else{
            // 行が1つもない
        }
        this.saved!.Accept(save.Save);
        this.saved.DeleteUnused();
    }
    /// <summary>表を破棄するとき。確定したかもしれないので、ファイルは消さない。確定していなければ、次に開いたときに消す。</summary>
    private void ClosePending(){
        if(this.pending is {} save){
            this.pending=null;
            save.Writer.Dispose();
            save.Save.Dispose();
            foreach(var file in save.Save.Files.Values){
                file.Dispose();
            }
        }else{
        }
    }
    // ---- 開き直し ----
    void IStoreComponent.Load(string state){
        var entered=this.EnterFromStore();
        try{
            ObjectDisposedException.ThrowIf(this.IsDisposed,this);
            this.SettlePending();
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
                this.NewIndex(this.partitions[i],(int)slots);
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
        if(TLock.Ranges!=0){
            p.Count+=rows;
        }else{
            this.count+=rows;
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
