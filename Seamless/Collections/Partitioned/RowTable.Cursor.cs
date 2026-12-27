using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
namespace Seamless.Collections.Partitioned;
internal sealed unsafe partial class RowTable<TKey,TRow,TItem,TStrategy,TLock>{
    /// <summary>列挙が返すもの。型引数で渡すので、行ごとには選ばない。</summary>
    private interface ICursorReader<TOut>{
        void Read(byte* row,ref TOut to);
    }
    private readonly struct ItemReader:ICursorReader<TItem>{
        [MethodImpl(MethodImplOptions.AggressiveInlining)]public void Read(byte* row,ref TItem to)=>ReadItem(row,ref to);
    }
    /// <summary>行を値に直さず、1つの入れ物へ順に写して返す。</summary>
    private readonly struct StoredRowReader(StoredRow<TKey,TRow,TItem,TStrategy> target):ICursorReader<StoredRow<TKey,TItem>>{
        [MethodImpl(MethodImplOptions.AggressiveInlining)]public void Read(byte* row,ref StoredRow<TKey,TItem> to){
            CopyTo(row,target);
            to=target;
        }
    }
    internal IEnumerator<TItem> GetEnumerator(Usage u)=>this.Open<TItem,ItemReader>(u,default);
    internal IEnumerator<StoredRow<TKey,TItem>> GetStoredEnumerator(Usage u)=>this.Open<StoredRow<TKey,TItem>,StoredRowReader>(u,new(new()));
    /// <summary>使用区間の中で列挙する。錠はもう持っているので、取り直さない。</summary>
    private IEnumerator<TOut> Open<TOut,TReader>(Usage u,TReader reader) where TReader:struct,ICursorReader<TOut>{
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        if(UsesRanges(u)){
            // ほかの人が同時に変えるので、写しながら読む
            return new CopyCursor<TOut,TReader>(this,u,reader);
        }else{
            return new LiveCursor<TOut,TReader>(this,u,reader);
        }
    }
    /// <summary>使用区間の外で列挙する。塊を写す間だけ錠を取るので、長く読んでも書く人を止めない。</summary>
    internal IEnumerator<TItem> GetSnapshotEnumerator(){
        if(TLock.IsShared){
            return new CopyCursor<TItem,ItemReader>(this,null,default);
        }else{
            // 錠なしの表はほかの人がいないので、その場所で読める
            ObjectDisposedException.ThrowIf(this.IsDisposed,this);
            return new LiveCursor<TItem,ItemReader>(this,new(),default,true);
        }
    }
    /// <summary>
    /// 開いた時点の全件を1件ずつ返す。途中で表を変えてもよく、変えた結果は見えない。
    /// </summary>
    internal abstract class Cursor(RowTable<TKey,TRow,TItem,TStrategy,TLock> table){
        protected readonly RowTable<TKey,TRow,TItem,TStrategy,TLock> table=table;
        /// <summary>次に読む場所。表を変える人は、これを見て前の行を残すかを決める。</summary>
        protected int partition;
        protected int block=1;
        protected int offset;
        protected Partition[] partitions=[];
        /// <summary>開いた時点で書きかけだった塊と、その長さ。ここより後ろの行は、開いた後に足された。</summary>
        protected readonly (int Block,int Used)[] ends=new (int,int)[PartitionCount];
        protected bool closed;
        private bool abandoned;
        /// <summary>開いた時点の版。</summary>
        internal long Snapshot{get;private set;}
        /// <summary>写しながら読む列挙が、置き場の分のメモリを借りている使用区間。</summary>
        internal virtual Usage CopyUsage=>throw new InvalidOperationException("This enumeration does not copy the blocks.");
        protected void Start(long snapshot){
            this.partitions=this.table.partitions;
            for(var i=0;i<this.ends.Length;i++){
                var p=this.partitions[i];
                this.ends[i]=(p.Current,p.Blocks[p.Current].Used);
            }
            this.Snapshot=snapshot;
        }
        /// <summary>この行がまだ先にあるか。通り過ぎた行と、開いた後に足された行は false。</summary>
        internal bool WillRead(Partition p,int block,int offset){
            if(p.Number<this.partition||this.partitions[p.Number]!=p||p.Blocks[block].Born>=this.Snapshot){
                return false;
            }else if(this.ends[p.Number].Block==block&&offset>=this.ends[p.Number].Used){
                return false;
            }else if(p.Number>this.partition||block>this.block){
                return true;
            }else{
                return block==this.block&&offset>=this.offset;
            }
        }
        /// <summary>開いた時点での塊の長さ。読む行がなければ0。</summary>
        protected int LengthOf(ref Block block){
            if(block.Born>=this.Snapshot){
                return 0;
            }else if(this.ends[this.partition].Block==this.block){
                return this.ends[this.partition].Used;
            }else{
                return block.Used;
            }
        }
        protected void NextBlock(){
            this.block++;
            this.offset=0;
        }
        protected void NextPartition(){
            this.partition++;
            this.block=1;
            this.offset=0;
        }
        /// <summary>使用区間が終わった。続けて使うと例外にする。</summary>
        internal void Abandon(){
            this.abandoned=true;
            this.closed=true;
        }
        protected void CheckAbandoned(){
            if(this.abandoned){
                throw new InvalidOperationException("The use of the table that this enumeration belongs to has ended.");
            }else{
            }
        }
    }
    /// <summary>行を <typeparamref name="TReader"/> で読んで返す列挙。</summary>
    private abstract class Cursor<TOut,TReader>(RowTable<TKey,TRow,TItem,TStrategy,TLock> table,TReader reader):Cursor(table) where TReader:struct,ICursorReader<TOut>{
        private readonly TReader reader=reader;
        protected TOut current=default!;
        private byte[] patched=[];
        public TOut Current=>this.current;
        /// <summary>行が開いた時点で生きていたら、その時点の中身を取り出す。</summary>
        protected bool Show(Old? old,byte* row){
            if(old is null){
                this.reader.Read(row,ref this.current);
                return true;
            }else if(old.Until>=this.Snapshot){
                this.Rebuild(old,row);
                return true;
            }else if(old.Bytes is null){
                return false;
            }else{
                this.reader.Read(row,ref this.current);
                return true;
            }
        }
        /// <summary>いまの行から始めて、残した前の値を新しい順に戻していき、開いた時点の行にする。</summary>
        protected void Rebuild(Old? old,byte* row){
            byte[]? whole=null;
            var copied=false;
            for(;old is not null&&old.Until>=this.Snapshot;old=old.Older){
                if(old.Bytes is null){
                    // 索引から外れただけで、行は元の場所にある
                }else if(old.Columns is null){
                    whole=old.Bytes;
                    copied=false;
                }else{
                    if(!copied){
                        // 残した行はほかの列挙も読むので、写しに戻す
                        ReadOnlySpan<byte> from=whole;
                        if(whole is null){
                            from=new(row,SizeOf(row)-Unused(row));
                        }else{
                        }
                        if(this.patched.Length<from.Length){
                            this.patched=GC.AllocateUninitializedArray<byte>(from.Length,true);
                        }else{
                        }
                        from.CopyTo(this.patched);
                        copied=true;
                    }else{
                    }
                    var to=(byte*)Marshal.UnsafeAddrOfPinnedArrayElement(this.patched,0);
                    old.Columns.Restore(old.Bytes,to+RowStart(to));
                }
            }
            if(copied){
                this.reader.Read((byte*)Marshal.UnsafeAddrOfPinnedArrayElement(this.patched,0),ref this.current);
            }else if(whole is not null){
                fixed(byte* bytes=whole){
                    this.reader.Read(bytes,ref this.current);
                }
            }else{
                this.reader.Read(row,ref this.current);
            }
        }
        protected void DropBuffer()=>this.patched=[];
    }
    /// <summary>
    /// 使用区間の中の列挙。行をその場所で読み、ファイルにある塊だけを、塊ごとに自分の置き場へ読む。
    /// 読む使用区間では、使い終わるまで誰も表を変えないので、前の行を残してもらう必要がない。
    /// </summary>
    private sealed class LiveCursor<TOut,TReader>:Cursor<TOut,TReader>,IEnumerator<TOut> where TReader:struct,ICursorReader<TOut>{
        private readonly Usage usage;
        private byte[] buffer=[];
        private int bufferedBlock;
        private long charged;
        /// <summary>使用区間の外で始めたので、置き場も自分で片付ける。</summary>
        private readonly bool owns;
        internal LiveCursor(RowTable<TKey,TRow,TItem,TStrategy,TLock> table,Usage u,TReader reader,bool owns=false):base(table,reader){
            this.usage=u;
            this.owns=owns;
            if(CanMove(u)){
                this.Start(++table.version);
                table.cursors.Add(this);
            }else{
                this.Start(Interlocked.Read(ref table.version)+1);
            }
            u.Cursors.Add(this);
        }
        object? IEnumerator.Current=>this.current;
        public bool MoveNext(){
            if(this.closed){
                this.CheckAbandoned();
                return false;
            }else{
            }
            ObjectDisposedException.ThrowIf(this.table.IsDisposed,this.table);
            for(;this.partition<PartitionCount;this.NextPartition()){
                var p=this.partitions[this.partition];
                for(;this.block<p.Top;this.NextBlock()){
                    ref var block=ref p.Blocks[this.block];
                    var used=this.LengthOf(ref block);
                    if(this.offset>=used){
                        continue;
                    }else{
                    }
                    var data=block.Memory;
                    if(data==null){
                        data=this.Buffered(ref block);
                    }else{
                    }
                    while(this.offset<used){
                        var at=this.offset;
                        var row=data+at;
                        this.offset+=SizeOf(row);
                        if(IsDead(ref block,at)){
                            continue;
                        }else{
                        }
                        Old? old=null;
                        if(p.Olds is not null){
                            old=OldOf(p,(long)this.block<<16|(uint)at>>3);
                        }else{
                        }
                        if(this.Show(old,row)){
                            return true;
                        }else{
                        }
                    }
                }
            }
            this.Dispose();
            return false;
        }
        private byte* Buffered(ref Block block){
            if(this.buffer.Length<block.Used){
                this.table.Give(this.usage,this.charged);
                this.charged=0;
                this.buffer=[];
                this.bufferedBlock=0;
                this.table.Take(this.usage,block.Size,0);
                this.charged=block.Size;
                this.buffer=GC.AllocateUninitializedArray<byte>(block.Size,true);
            }else{
            }
            var data=(byte*)Marshal.UnsafeAddrOfPinnedArrayElement(this.buffer,0);
            var number=this.partition<<24|this.block;
            if(this.bufferedBlock!=number){
                this.bufferedBlock=0;
                this.table.spill!.Read(new(data,block.Used),block.File);
                this.bufferedBlock=number;
            }else{
            }
            return data;
        }
        void IEnumerator.Reset()=>throw new NotSupportedException();
        public void Dispose(){
            if(this.closed){
                return;
            }else{
            }
            this.closed=true;
            this.buffer=[];
            this.DropBuffer();
            this.usage.Cursors.Remove(this);
            if(!this.table.IsDisposed){
                this.table.Give(this.usage,this.charged);
                if(CanMove(this.usage)&&this.table.Forget(this)){
                    this.table.Settle(this.usage);
                }else{
                }
            }else{
            }
            if(this.owns){
                this.table.FreeBuffers(this.usage);
            }else{
            }
        }
    }
    /// <summary>
    /// 使用区間の外の列挙。塊を1つずつ、錠を取って自分の置き場へ写し、錠を離してから行を値に直す。
    /// ファイルにある塊は場所だけを控え、錠を離してから読む。
    /// </summary>
    private sealed class CopyCursor<TOut,TReader>:Cursor<TOut,TReader>,IEnumerator<TOut> where TReader:struct,ICursorReader<TOut>{
        /// <summary>この列挙が始まった使用区間。外で始めたら null。</summary>
        private readonly Usage? outer;
        internal readonly Usage Usage=new();
        internal override Usage CopyUsage=>this.Usage;
        private readonly byte[] buffer;
        private readonly ulong[] dead=new ulong[DeadMapBytes(BlockBytes)/8];
        private bool anyDead;
        private System.Collections.Generic.Dictionary<int,Old>? olds;
        private int at;
        private int used;
        internal CopyCursor(RowTable<TKey,TRow,TItem,TStrategy,TLock> table,Usage? outer,TReader reader):base(table,reader){
            this.outer=outer;
            this.Usage.Gate=table.gate;
            this.Leave();
            try{
                if(TLock.Ranges!=0){
                    table.EnterGate();
                    try{
                        table.Reserve(this.Usage,true);
                        this.Start(++table.version);
                        table.cursors.Add(this);
                    }finally{
                        table.ExitGate();
                    }
                }else{
                    this.Enter();
                    // 書く人はいないので、全区画の終わりの場所は同じ時点のものになる
                    lock(table.cursors){
                        this.Start(Interlocked.Increment(ref table.version));
                        table.cursors.Add(this);
                    }
                    table.gate!.ExitRead(this.Usage.Slot);
                }
            }catch{
                table.memory.Return(this.Usage.Charged);
                throw;
            }
            this.buffer=GC.AllocateUninitializedArray<byte>((int)this.Usage.Charged,true);
            outer?.Cursors.Add(this);
            outer?.Return();
        }
        /// <summary>表の錠を取る前に、始まった使用区間の、使用中の印を外す。外で始めた列挙は、使用区間の中では進められない。</summary>
        private void Leave(){
            if(this.outer is null){
                ThreadUsage.Check();
            }else{
                ThreadUsage.CheckOwner((object?)this.outer.Group??this.outer);
                this.outer.Leave();
            }
        }
        /// <summary>読む側の錠を取る。塊を写す置き場の分を、先に借りてから入る。</summary>
        private void Enter(){
            var gate=this.table.gate!;
            while(true){
                this.Usage.Slot=gate.EnterRead();
                try{
                    if(this.table.TryPrepare(this.Usage,true)){
                        return;
                    }else{
                    }
                }catch{
                    gate.ExitRead(this.Usage.Slot);
                    throw;
                }
                gate.ExitRead(this.Usage.Slot);
                gate.EnterWrite();
                try{
                    this.table.Reserve(this.Usage,true);
                }finally{
                    gate.ExitWrite();
                }
            }
        }
        object? IEnumerator.Current=>this.current;
        public bool MoveNext(){
            if(this.closed){
                this.CheckAbandoned();
                return false;
            }else{
            }
            var data=(byte*)Marshal.UnsafeAddrOfPinnedArrayElement(this.buffer,0);
            do{
                while(this.at<this.used){
                    var at=this.at;
                    var row=data+at;
                    this.at+=SizeOf(row);
                    if(this.anyDead&&(this.dead[at>>9]>>(at>>3)&1)!=0){
                        continue;
                    }else{
                    }
                    Old? old=null;
                    this.olds?.TryGetValue(at>>3,out old);
                    if(this.Show(old,row)){
                        return true;
                    }else{
                    }
                }
            }while(this.Copy(data));
            this.Dispose();
            return false;
        }
        /// <summary>次の塊を写す。もうなければ false。</summary>
        private bool Copy(byte* data){
            this.Leave();
            var file=-1L;
            if(TLock.Ranges!=0){
                this.table.EnterGate();
                try{
                    ObjectDisposedException.ThrowIf(this.table.IsDisposed,this.table);
                    file=this.CopyUnderLock(data);
                }finally{
                    this.table.ExitGate();
                }
                this.outer?.Return();
            }else{
                var slot=this.table.gate!.EnterRead();
                try{
                    ObjectDisposedException.ThrowIf(this.table.IsDisposed,this.table);
                    file=this.CopyUnderLock(data);
                }finally{
                    this.table.gate.ExitRead(slot);
                }
            }
            if(file>=0){
                try{
                    this.table.spill!.Read(new(data,this.used),file);
                }finally{
                    this.table.spill!.Release(file);
                }
            }else{
            }
            return this.used!=0;
        }
        /// <returns>ファイルから読むなら、その位置。</returns>
        private long CopyUnderLock(byte* data){
            this.at=0;
            this.used=0;
            for(;this.partition<PartitionCount;this.NextPartition()){
                var p=this.partitions[this.partition];
                for(;this.block<p.Top;this.block++){
                    ref var block=ref p.Blocks[this.block];
                    this.used=this.LengthOf(ref block);
                    if(this.used==0){
                        continue;
                    }else{
                    }
                    this.anyDead=block.Dead!=null;
                    if(this.anyDead){
                        new ReadOnlySpan<ulong>(block.Dead,DeadMapBytes(block.Size)/8).CopyTo(this.dead);
                    }else{
                    }
                    this.olds=null;
                    if(p.Olds is {} all&&this.block<all.Length&&all[this.block] is {} kept){
                        this.olds=new(kept);
                    }else{
                    }
                    var file=-1L;
                    if(block.Memory!=null){
                        new ReadOnlySpan<byte>(block.Memory,this.used).CopyTo(new(data,this.used));
                    }else{
                        file=block.File;
                        this.table.spill!.Hold(file);
                    }
                    // ここから先は、この塊の行を変える人は前の行を残さなくてよい
                    this.block++;
                    return file;
                }
            }
            return -1;
        }
        void IEnumerator.Reset()=>throw new NotSupportedException();
        public void Dispose(){
            if(this.closed){
                return;
            }else{
            }
            this.Leave();
            this.closed=true;
            this.DropBuffer();
            this.outer?.Cursors.Remove(this);
            this.table.CloseSnapshot(this,this.Usage);
            this.outer?.Return();
        }
    }
    /// <summary>使用区間の外の列挙を閉じる。残した行は区画ごとに錠を取り直して片付け、ほかの人を長く止めない。</summary>
    private void CloseSnapshot(Cursor cursor,Usage u){
        u.Whole=true;
        try{
            var last=false;
            for(var i=-1;i<=PartitionCount;i++){
                if(i>=0&&i<PartitionCount&&Volatile.Read(ref this.partitions[i].OldCount)==0){
                    continue;
                }else{
                }
                this.EnterGate();
                try{
                    if(this.IsDisposed){
                        return;
                    }else{
                    }
                    if(i<0){
                        last=this.Forget(cursor);
                    }else if(i<PartitionCount){
                        this.Settle(u,this.partitions[i]);
                    }else{
                        this.FreeCleared();
                    }
                }finally{
                    this.ExitGate();
                }
                if(!last){
                    return;
                }else{
                }
            }
        }finally{
            this.FreeBuffers(u);
        }
    }
}
