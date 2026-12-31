using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Seamless.Collections.Iteration;
using Seamless.Execution;
namespace Seamless.Collections.Partitioned;
/// <summary>列挙の置き場にあるままの1行。列挙を次へ進めるか閉じるまでの間だけ読める。</summary>
internal readonly unsafe struct BorrowedRow(byte* key,int keyLength,int restLength){
    private readonly byte* key=key;
    private readonly int keyLength=keyLength;
    private readonly int restLength=restLength;
    internal ReadOnlySpan<byte> Key=>new(this.key,this.keyLength);
    internal ReadOnlySpan<byte> Rest=>new(this.key+this.keyLength,this.restLength);
}
internal sealed unsafe partial class RowTable<TKey,TRow,TItem,TStrategy,TLock>{
    /// <summary>列挙が返すもの。型引数で渡すので、行ごとには選ばない。</summary>
    private interface ICursorReader<TOut>{
        /// <summary>行の場所をそのまま返すか。返すなら、次へ進むまで動かない場所の行だけを渡す。</summary>
        static abstract bool IsBorrowed{get;}
        void Read(byte* row,ref TOut to);
    }
    private readonly struct ItemReader:ICursorReader<TItem>{
        public static bool IsBorrowed=>false;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]public void Read(byte* row,ref TItem to)=>ReadItem(row,ref to);
    }
    /// <summary>行を値に直さず、1つの入れ物へ順に写して返す。</summary>
    private readonly struct StoredRowReader(StoredRow<TKey,TRow,TItem,TStrategy> target):ICursorReader<StoredRow<TKey,TItem>>{
        public static bool IsBorrowed=>false;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]public void Read(byte* row,ref StoredRow<TKey,TItem> to){
            CopyTo(row,target);
            to=target;
        }
    }
    /// <summary>行を値に直さず、場所だけを返す。長さが行ごとに違う型で、自分の置き場へ写す列挙だけで使う。</summary>
    private readonly struct BorrowedReader:ICursorReader<BorrowedRow>{
        public static bool IsBorrowed=>true;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]public void Read(byte* row,ref BorrowedRow to)=>to=new(row+Header,KeyLength(row),RestLength(row));
    }
    internal IEnumerator<TItem> GetEnumerator(Usage u)=>this.Open<TItem,ItemReader>(u,default);
    internal IEnumerator<StoredRow<TKey,TItem>> GetStoredEnumerator(Usage u)=>this.Open<StoredRow<TKey,TItem>,StoredRowReader>(u,new(new()));
    /// <summary>使用区間の中で列挙する。錠はもう持っているので、取り直さない。</summary>
    private IEnumerator<TOut> Open<TOut,TReader>(Usage u,TReader reader) where TReader:struct,ICursorReader<TOut>{
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        if(UsesRanges(u)){
            // ほかの人が同時に変えるので、写しながら読む
            return this.OpenCopy<TOut,TReader>(u,reader);
        }else{
            return new LiveCursor<TOut,TReader>(this,u,reader);
        }
    }
    /// <summary>使用区間の外で列挙する。塊を写す間だけ錠を取るので、長く読んでも書く人を止めない。</summary>
    internal IEnumerator<TItem> GetSnapshotEnumerator(){
        if(TLock.IsShared){
            return this.OpenCopy<TItem,ItemReader>(null,default);
        }else{
            // 錠なしの表はほかの人がいないので、その場所で読める
            ObjectDisposedException.ThrowIf(this.IsDisposed,this);
            return new LiveCursor<TItem,ItemReader>(this,new(),default,true);
        }
    }
    /// <summary>使用区間の外で、始めた時点の全件を、写さずに列挙する。範囲の錠か表の錠を持つ表だけで使う。</summary>
    internal IEnumerator<BorrowedRow> GetBorrowedEnumerator()=>this.OpenCopy<BorrowedRow,BorrowedReader>(null,default);
    /// <summary>使用区間の外で、始めた時点の全件を、写さずに <typeparamref name="TVisit"/> へ渡す。</summary>
    internal void IterateBorrowed<TVisit>(ref TVisit visit) where TVisit:struct,IStrategy<TVisit,BorrowedRow>
        =>this.OpenCopy<BorrowedRow,BorrowedReader>(null,default).Drain(ref visit);
    private CopyCursor<TOut,TReader> OpenCopy<TOut,TReader>(Usage? outer,TReader reader) where TReader:struct,ICursorReader<TOut>{
        CopyCursor<TOut,TReader>[] one=[new(this,outer,reader)];
        this.StartTogether<TOut,TReader>(one);
        return one[0];
    }
    /// <summary>使用区間の中の全件を、1件ずつ <typeparamref name="TStrategy"/> に渡す。false が返ったら打ち切る。</summary>
    internal void Iterate<TStrategy>(Usage u,ref TStrategy strategy) where TStrategy:struct,IStrategy<TStrategy,TItem>{
        var rows=this.Open<TItem,ItemReader>(u,default);
        if(rows is CopyCursor<TItem,ItemReader> copy){
            copy.Drain(ref strategy);
        }else{
            ((LiveCursor<TItem,ItemReader>)rows).Drain(ref strategy);
        }
    }
    /// <summary>使用区間の外で、始めた時点の全件を <typeparamref name="TStrategy"/> に渡す。読んでいる間も、ほかの人は表を変えられる。</summary>
    internal void IterateSnapshot<TStrategy>(ref TStrategy strategy) where TStrategy:struct,IStrategy<TStrategy,TItem>{
        var rows=this.GetSnapshotEnumerator();
        if(rows is CopyCursor<TItem,ItemReader> copy){
            copy.Drain(ref strategy);
        }else{
            ((LiveCursor<TItem,ItemReader>)rows).Drain(ref strategy);
        }
    }
    /// <summary>
    /// 使用区間の外で、始めた時点の全件を、区画を分けて <paramref name="workers"/> 個までの仕事で読む。
    /// 仕事ごとの途中の結果を、最後に <paramref name="strategy"/> へまとめる。錠なしの表は、呼んだスレッドだけで読む。
    /// </summary>
    internal void IterateParallel<TStrategy>(ref TStrategy strategy,int workers) where TStrategy:struct,IParallelStrategy<TStrategy,TItem>{
        ArgumentOutOfRangeException.ThrowIfNegative(workers);
        if(workers==0){
            workers=Environment.ProcessorCount;
        }else{
        }
        workers=Math.Min(workers,PartitionCount);
        if(!TLock.IsShared||workers<=1){
            this.IterateSnapshot(ref strategy);
            return;
        }else{
        }
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        CopyCursor<TItem,ItemReader>[] parts;
        while(true){
            parts=new CopyCursor<TItem,ItemReader>[workers];
            for(var i=0;i<workers;i++){
                parts[i]=new(this,null,default,PartitionCount*i/workers,PartitionCount*(i+1)/workers);
            }
            try{
                this.StartTogether<TItem,ItemReader>(parts);
                break;
            }catch(ResourceLimitException error) when(error.Kind==ResourceLimitKind.Memory&&workers>1){
                // 塊を写す置き場が借りられなければ、仕事を減らす
                workers/=2;
            }
        }
        var partials=new TStrategy[workers];
        var seed=strategy;
        try{
            Parallel.For(0,workers,new ParallelOptions{MaxDegreeOfParallelism=workers},i=>{
                var partial=TStrategy.CreatePartial(in seed);
                parts[i].Drain(ref partial);
                partials[i]=partial;
            });
        }catch(AggregateException error){
            ExceptionDispatchInfo.Capture(error.InnerExceptions[0]).Throw();
        }finally{
            foreach(var part in parts){
                part.Dispose();
            }
        }
        foreach(ref readonly var partial in partials.AsSpan()){
            TStrategy.Merge(ref strategy,in partial);
        }
    }
    /// <summary>使用区間の外で、同じ時点の全件を、区画を分けた <paramref name="count"/> 個の列挙にする。範囲の錠か表の錠を持つ表だけで使う。行は写さずに返す。</summary>
    internal IEnumerator<BorrowedRow>[] GetSnapshotParts(int count){
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        count=Math.Min(count,PartitionCount);
        var parts=new CopyCursor<BorrowedRow,BorrowedReader>[count];
        for(var i=0;i<count;i++){
            parts[i]=new(this,null,default,PartitionCount*i/count,PartitionCount*(i+1)/count);
        }
        this.StartTogether<BorrowedRow,BorrowedReader>(parts);
        return parts;
    }
    /// <summary>仲間の列挙を、同じ時点から始める。塊を写す置き場の分を、先に借りる。</summary>
    private void StartTogether<TOut,TReader>(ReadOnlySpan<CopyCursor<TOut,TReader>> parts) where TReader:struct,ICursorReader<TOut>{
        parts[0].Leave();
        try{
            if(TLock.Ranges!=0){
                this.EnterGate();
                try{
                    foreach(var part in parts){
                        this.ReserveCopy(part.Usage);
                    }
                    var snapshot=++this.version;
                    foreach(var part in parts){
                        part.Begin(snapshot,parts[0]);
                    }
                }finally{
                    this.ExitGate();
                }
            }else{
                var slot=this.EnterReadPrepared(parts);
                try{
                    // 書く人はいないので、全区画の終わりの場所は同じ時点のものになる
                    lock(this.cursors){
                        var snapshot=Interlocked.Increment(ref this.version);
                        foreach(var part in parts){
                            part.Begin(snapshot,parts[0]);
                        }
                    }
                }finally{
                    this.gate!.ExitRead(slot);
                }
            }
        }catch{
            foreach(var part in parts){
                this.ReturnCopy(part.Usage);
            }
            throw;
        }
        for(var i=0;i<parts.Length;i++){
            parts[i].Ready();
            if(parts.Length!=1){
                parts[i].TakePlan(i,parts.Length);
            }else{
            }
        }
    }
    /// <summary>読む側の錠を取る。塊を写す置き場の分を、先に借りてから入る。</summary>
    private int EnterReadPrepared<TOut,TReader>(ReadOnlySpan<CopyCursor<TOut,TReader>> parts) where TReader:struct,ICursorReader<TOut>{
        var gate=this.gate!;
        while(true){
            var slot=gate.EnterRead();
            try{
                var prepared=true;
                foreach(var part in parts){
                    part.Usage.Slot=slot;
                    if(!this.TryPrepare(part.Usage,true)){
                        prepared=false;
                        break;
                    }else{
                    }
                }
                if(prepared){
                    return slot;
                }else{
                }
            }catch{
                gate.ExitRead(slot);
                throw;
            }
            gate.ExitRead(slot);
            gate.EnterWrite();
            try{
                foreach(var part in parts){
                    this.Reserve(part.Usage,true);
                }
            }finally{
                gate.ExitWrite();
            }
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
        /// <summary>読む区画の、終わりの次の番号。分けて読むときだけ、全部より小さい。</summary>
        protected int last=PartitionCount;
        protected Partition[] partitions=[];
        /// <summary>開いた時点で書きかけだった塊と、その長さ。ここより後ろの行は、開いた後に足された。</summary>
        protected readonly (int Block,int Used)[] ends=new (int,int)[PartitionCount];
        protected bool closed;
        private bool abandoned;
        /// <summary>開いた時点の版。</summary>
        internal long Snapshot{get;private set;}
        /// <summary>写しながら読む列挙が、置き場の分のメモリを借りている使用区間。</summary>
        internal virtual Usage CopyUsage=>throw new InvalidOperationException("This enumeration does not copy the blocks.");
        /// <param name="first">分けて読む仲間の、最初の列挙。ファイルの塊の一覧は、これが作る。</param>
        protected void Start(long snapshot,Cursor first){
            this.partitions=this.table.partitions;
            for(var i=0;i<this.ends.Length;i++){
                var p=this.partitions[i];
                this.ends[i]=(p.Current,p.Blocks[p.Current].Used);
            }
            this.Snapshot=snapshot;
            if(first==this){
                this.PlanFiles();
            }else if(first.marks is {} marks){
                this.plan=first.plan;
                this.endPlan=first.endPlan;
                this.marks=Array.ConvertAll(marks,static each=>(byte[]?)each?.Clone());
            }else{
            }
        }
        /// <summary>この行がまだ先にあるか。通り過ぎた行と、開いた後に足された行は false。</summary>
        internal bool WillRead(Partition p,int block,int offset){
            if(this.partitions[p.Number]!=p||p.Blocks[block].Born>=this.Snapshot){
                return false;
            }else if(this.ends[p.Number].Block==block&&offset>=this.ends[p.Number].Used){
                return false;
            }else if(this.MarkOf(p.Number,block) is var mark&&mark==Planned){
                return true;
            }else if((mark==Passed)!=this.inFiles||p.Number<this.partition||p.Number>=this.last&&!this.inFiles){
                return false;
            }else if(this.inFiles){
                // まとめて読むときは、いまの塊の残りだけ
                return p.Number==this.partition&&block==this.block&&offset>=this.offset;
            }else if(p.Number>this.partition||block>this.block){
                return true;
            }else{
                return block==this.block&&offset>=this.offset;
            }
        }
        /// <summary>開いた時点での塊の長さ。読む行がなければ0。</summary>
        protected int LengthOf(ref Block block)=>this.LengthOf(this.partition,this.block,ref block);
        private int LengthOf(int partition,int number,ref Block block){
            if(block.Born>=this.Snapshot){
                return 0;
            }else if(this.ends[partition].Block==number){
                return this.ends[partition].Used;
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
            this.CloseWindow();
        }
        protected void CheckAbandoned(){
            if(this.abandoned){
                throw new InvalidOperationException("The use of the table that this enumeration belongs to has ended.");
            }else{
            }
        }
        // ---- ファイルにある塊 ----
        // 塊は、溢れた順にファイルへ並ぶので、区画の順に読むと位置が飛ぶ。メモリの塊を先に読み、ファイルの塊は並び順に、隣どうしをまとめて読む
        private const byte Planned=1;
        private const byte Passed=2;
        /// <summary>開いた時点でファイルだけにあった塊の印。区画、塊の番号の順。なければ null。</summary>
        private byte[]?[]? marks;
        private (long File,int Partition,int Block)[] plan=[];
        private int nextPlan;
        private int endPlan;
        private bool isSorted;
        /// <summary>メモリの塊を読み終えて、ファイルの塊を読んでいるか。</summary>
        protected bool inFiles;
        private FileWindow? window;
        private long windowBytes;
        private bool triedWindow;
        /// <summary>いま使っている1回分と、別のスレッドで読んでいる1回分。</summary>
        protected List<Planning> items=[];
        private List<Planning> nextItems=[];
        protected int item;
        private bool isNextRead;
        /// <param name="At">まとめて読む置き場の中の位置。まとめずに読むなら -1。</param>
        protected readonly record struct Planning(int Partition,int Block,int Used,int At,ulong[]? Dead,global::System.Collections.Generic.Dictionary<int,Old>? Olds);
        private int MarkOf(int partition,int block){
            if(this.marks?[partition] is {} marks&&block<marks.Length){
                return marks[block];
            }else{
                return 0;
            }
        }
        protected bool IsInPlan(int partition,int block)=>this.MarkOf(partition,block)!=0;
        private void PlanFiles(){
            if(this.table.files is null||this.table.spilledBytes==0){
                return;
            }else{
            }
            var found=new List<(long,int,int)>();
            for(var i=0;i<PartitionCount;i++){
                var p=this.partitions[i];
                byte[]? each=null;
                for(var number=1;number<p.Top;number++){
                    ref var block=ref p.Blocks[number];
                    if(block.Memory!=null||block.File<0||block.Born>=this.Snapshot){
                        continue;
                    }else{
                    }
                    if(each is null){
                        each=new byte[p.Top];
                        (this.marks??=new byte[PartitionCount][])[i]=each;
                    }else{
                    }
                    each[number]=Planned;
                    found.Add((block.File,i,number));
                }
            }
            this.plan=[..found];
            this.endPlan=this.plan.Length;
        }
        private static void SortPlan((long File,int Partition,int Block)[] plan)=>Array.Sort(plan,static (a,b)=>a.File.CompareTo(b.File));
        /// <summary>
        /// ファイルの塊を、並び順に続いた範囲で仲間と分ける。区画で分けると、全員がファイルの全体を飛び飛びに読むことになる。
        /// 表の錠を持たずに呼ぶ。その間に表を変える人は、どの仲間も全部を読むものとして、前の行を残す。
        /// </summary>
        internal void TakePlan(int part,int count){
            if(part==0){
                SortPlan(this.plan);
            }else{
            }
            this.isSorted=true;
            var length=(long)this.plan.Length;
            this.nextPlan=(int)(length*part/count);
            this.endPlan=(int)(length*(part+1)/count);
            for(var i=0;i<this.plan.Length;i++){
                if(i<this.nextPlan||i>=this.endPlan){
                    this.Pass(this.plan[i].Partition,this.plan[i].Block);
                }else{
                }
            }
        }
        /// <summary>メモリの塊を読み終えた。</summary>
        /// <returns>ファイルの塊があるか。</returns>
        protected bool StartFiles(){
            if(this.nextPlan==this.endPlan){
                return false;
            }else{
                if(!this.isSorted){
                    SortPlan(this.plan);
                }else{
                }
                this.inFiles=true;
                return true;
            }
        }
        /// <summary>読んだ塊の場所を手放し、続きがあればまとめて読む置き場を用意する。表の錠を持たずに呼ぶ。</summary>
        protected void LeaveItems(){
            if(this.window is not null){
                this.window.Current.Release();
            }else if(this.items.Count!=0&&!this.triedWindow){
                // 最初の塊だけで終わる人のために、2つ目から用意する
                this.triedWindow=true;
                this.OpenWindow();
            }else{
            }
        }
        private void OpenWindow(){
            // ほかの処理が使う分を残す
            var size=Math.Min(Math.Min(FileWindow.LargestRead,(this.endPlan-this.nextPlan)*(long)BlockBytes/2),this.table.budget.AvailableMemoryBytes/4);
            size-=size%BlockBytes;
            if(size>=FileWindow.SmallestRead&&this.table.memory.TryAdd(size*2)){
                this.windowBytes=size*2;
                this.window=new(this.table.files!,(int)size);
            }else{
            }
        }
        protected void CloseWindow(){
            this.items.Clear();
            this.nextItems.Clear();
            this.window?.Dispose();
            this.window=null;
            this.table.memory.Return(this.windowBytes);
            this.windowBytes=0;
        }
        /// <summary>次に使う1回分と、その次に読む1回分を決める。写しながら読む列挙は、表の錠を持って呼ぶ。</summary>
        protected bool Collect(){
            this.item=0;
            this.isNextRead=this.nextItems.Count!=0;
            if(this.isNextRead){
                (this.items,this.nextItems)=(this.nextItems,this.items);
                this.window!.Swap();
            }else{
                this.Collect(this.window?.Current,this.items,false);
            }
            this.nextItems.Clear();
            if(this.items.Count!=0&&this.window is not null){
                this.Collect(this.window.Next,this.nextItems,true);
            }else{
            }
            return this.items.Count!=0;
        }
        private void Collect(FileWindow.Part? part,List<Planning> to,bool ahead){
            to.Clear();
            for(;this.nextPlan<this.endPlan;this.nextPlan++){
                var (file,partition,number)=this.plan[this.nextPlan];
                var p=this.partitions[partition];
                ref var block=ref p.Blocks[number];
                var used=this.LengthOf(partition,number,ref block);
                if(used==0){
                    this.Pass(partition,number);
                    continue;
                }else{
                }
                var at=-1;
                if(part is null||block.Memory!=null||block.File!=file||!part.TryAdd(file,used,out at)){
                    // 続きでない塊、開いた後に動いた塊、大きな塊
                    if(ahead||to.Count!=0){
                        return;
                    }else{
                    }
                    at=-1;
                }else{
                }
                to.Add(this.Capture(p,number,used,at));
                if(at<0){
                    this.nextPlan++;
                    return;
                }else{
                }
            }
        }
        protected void Pass(int partition,int block)=>this.marks![partition]![block]=Passed;
        protected virtual Planning Capture(Partition p,int number,int used,int at)=>new(p.Number,number,used,at,null,null);
        /// <summary><see cref="Collect()"/> で決めた塊を読む。表の錠を持たずに呼ぶ。</summary>
        /// <returns>置き場の先頭。まとめて読まなければ null。</returns>
        protected byte* Fetch(){
            if(this.window is null){
                return null;
            }else{
            }
            if(this.nextItems.Count!=0){
                this.window.Next.ReadAside();
            }else{
            }
            if(this.isNextRead){
                return this.window.Current.Wait();
            }else if(this.items[0].At>=0){
                return this.window.Current.ReadNow();
            }else{
                return null;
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
            if(whole is not null&&!copied&&TReader.IsBorrowed){
                // 残した行の配列は動くことがある
                if(this.patched.Length<whole.Length){
                    this.patched=GC.AllocateUninitializedArray<byte>(whole.Length,true);
                }else{
                }
                whole.CopyTo(this.patched,0);
                copied=true;
            }else{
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
                this.Start(++table.version,this);
                table.cursors.Add(this);
            }else{
                this.Start(Interlocked.Read(ref table.version)+1,this);
            }
            u.Cursors.Add(this);
        }
        object? IEnumerator.Current=>this.current;
        /// <summary>残りを全部 <typeparamref name="TStrategy"/> に渡して閉じる。</summary>
        internal void Drain<TStrategy>(ref TStrategy strategy) where TStrategy:struct,IStrategy<TStrategy,TOut>{
            try{
                while(this.MoveNext()){
                    if(!TStrategy.Invoke(ref strategy,this.current)){
                        break;
                    }else{
                    }
                }
            }finally{
                this.Dispose();
            }
        }
        public bool MoveNext(){
            if(this.closed){
                this.CheckAbandoned();
                return false;
            }else{
            }
            ObjectDisposedException.ThrowIf(this.table.IsDisposed,this.table);
            if(this.inFiles){
                return this.MoveNextInFiles();
            }else{
            }
            for(;this.partition<this.last;this.NextPartition()){
                var p=this.partitions[this.partition];
                for(;this.block<p.Top;this.NextBlock()){
                    ref var block=ref p.Blocks[this.block];
                    var used=this.LengthOf(ref block);
                    if(this.offset>=used||this.offset==0&&this.IsInPlan(this.partition,this.block)){
                        continue;
                    }else{
                    }
                    var data=block.Memory;
                    if(data==null){
                        data=this.Buffered(ref block);
                    }else{
                    }
                    if(this.TryRow(p,ref block,data,used)){
                        return true;
                    }else{
                    }
                }
            }
            if(this.StartFiles()){
                return this.MoveNextInFiles();
            }else{
                this.Dispose();
                return false;
            }
        }
        /// <summary>塊の続きから、開いた時点で生きていた行を1つ取り出す。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]private bool TryRow(Partition p,ref Block block,byte* data,int used){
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
            return false;
        }
        /// <summary>まとめて読んだ置き場の先頭と、いまの塊の場所。まとめずに読むなら null。</summary>
        private byte* read;
        private byte* data;
        private bool isInBlock;
        private bool MoveNextInFiles(){
            while(true){
                if(this.isInBlock){
                    var p=this.partitions[this.partition];
                    ref var block=ref p.Blocks[this.block];
                    // 返した行を全部消されると、塊はもう片付いている
                    var used=this.LengthOf(ref block);
                    // まとめて読んだ中身は、読んだ後に表の行が変わっても、残した前の値と合わせて開いた時点の行になる
                    var data=this.data;
                    if(data==null&&this.offset<used){
                        data=block.Memory;
                        if(data==null){
                            data=this.Buffered(ref block);
                        }else{
                        }
                    }else{
                    }
                    if(this.offset<used&&this.TryRow(p,ref block,data,used)){
                        return true;
                    }else{
                    }
                    this.isInBlock=false;
                }else{
                }
                if(this.item==this.items.Count){
                    this.LeaveItems();
                    if(!this.Collect()){
                        this.Dispose();
                        return false;
                    }else{
                    }
                    this.read=this.Fetch();
                }else{
                }
                var next=this.items[this.item++];
                this.Pass(next.Partition,next.Block);
                (this.partition,this.block,this.offset,this.isInBlock)=(next.Partition,next.Block,0,true);
                if(next.At<0){
                    this.data=null;
                }else{
                    this.data=this.read+next.At;
                }
            }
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
                this.table.files!.Read(new(data,block.Used),block.File);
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
            this.CloseWindow();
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
        private byte[] buffer=[];
        private readonly ulong[] ownDead=new ulong[DeadMapBytes(BlockBytes)/8];
        private ulong[] dead=[];
        /// <summary>まとめて読んだ置き場の先頭と、いまの塊の中身。</summary>
        private byte* read;
        private byte* data;
        private bool anyDead;
        private System.Collections.Generic.Dictionary<int,Old>? olds;
        private int at;
        private int used;
        /// <summary><see cref="StartTogether"/> で始めるまで、使えない。</summary>
        internal CopyCursor(RowTable<TKey,TRow,TItem,TStrategy,TLock> table,Usage? outer,TReader reader,int first=0,int last=PartitionCount):base(table,reader){
            this.outer=outer;
            this.Usage.Gate=table.gate;
            this.partition=first;
            this.last=last;
        }
        /// <summary>この時点から読む。表の錠を持って呼ぶ。</summary>
        internal void Begin(long snapshot,CopyCursor<TOut,TReader> first){
            this.Start(snapshot,first);
            this.table.cursors.Add(this);
        }
        /// <summary>錠を離した後の支度。</summary>
        internal void Ready(){
            this.buffer=GC.AllocateUninitializedArray<byte>((int)this.Usage.Charged,true);
            this.data=(byte*)Marshal.UnsafeAddrOfPinnedArrayElement(this.buffer,0);
            this.outer?.Cursors.Add(this);
            this.outer?.Return();
        }
        /// <summary>表の錠を取る前に、始まった使用区間の、使用中の印を外す。外で始めた列挙は、使用区間の中では進められない。</summary>
        internal void Leave(){
            if(this.outer is null){
                ThreadUsage.Check();
            }else{
                ThreadUsage.CheckOwner((object?)this.outer.Group??this.outer);
                this.outer.Leave();
            }
        }
        object? IEnumerator.Current=>this.current;
        /// <summary>残りを全部 <typeparamref name="TStrategy"/> に渡して閉じる。</summary>
        internal void Drain<TStrategy>(ref TStrategy strategy) where TStrategy:struct,IStrategy<TStrategy,TOut>{
            try{
                while(this.MoveNext()){
                    if(!TStrategy.Invoke(ref strategy,this.current)){
                        break;
                    }else{
                    }
                }
            }finally{
                this.Dispose();
            }
        }
        public bool MoveNext(){
            if(this.closed){
                this.CheckAbandoned();
                return false;
            }else{
            }
            do{
                var data=this.data;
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
            }while(this.Copy());
            this.Dispose();
            return false;
        }
        /// <summary>次の塊を写す。もうなければ false。</summary>
        private bool Copy(){
            if(!this.inFiles){
                if(this.CopyNext(false)){
                    return true;
                }else if(!this.StartFiles()){
                    return false;
                }else{
                }
            }else{
            }
            if(this.item==this.items.Count){
                this.LeaveItems();
                if(!this.CopyNext(true)){
                    return false;
                }else{
                }
                this.read=this.Fetch();
            }else{
            }
            var next=this.items[this.item++];
            if(next.At>=0){
                this.at=0;
                this.used=next.Used;
                this.data=this.read+next.At;
                this.olds=next.Olds;
                this.anyDead=next.Dead is not null;
                this.dead=next.Dead??[];
            }else{
                // 錠を持っている間に写した
            }
            return true;
        }
        /// <param name="planned">ファイルの塊の、次の1回分を決めるか。</param>
        private bool CopyNext(bool planned){
            this.Leave();
            this.data=(byte*)Marshal.UnsafeAddrOfPinnedArrayElement(this.buffer,0);
            var file=-1L;
            if(TLock.Ranges!=0){
                this.table.EnterGate();
                try{
                    ObjectDisposedException.ThrowIf(this.table.IsDisposed,this.table);
                    file=this.CopyUnderLock(planned);
                }finally{
                    this.table.ExitGate();
                }
                this.outer?.Return();
            }else{
                var slot=this.table.gate!.EnterRead();
                try{
                    ObjectDisposedException.ThrowIf(this.table.IsDisposed,this.table);
                    file=this.CopyUnderLock(planned);
                }finally{
                    this.table.gate.ExitRead(slot);
                }
            }
            if(file>=0){
                try{
                    this.table.files!.Read(new(this.data,this.used),file);
                }finally{
                    this.table.files!.Release(file);
                }
            }else{
            }
            return this.used!=0;
        }
        /// <returns>まとめずにファイルから読むなら、その位置。</returns>
        private long CopyUnderLock(bool planned){
            this.at=0;
            this.used=0;
            if(planned){
                if(!this.Collect()){
                    return -1;
                }else if(this.items[0] is {At:<0} one){
                    return this.CopyBlock(this.partitions[one.Partition],one.Block,one.Used);
                }else{
                    this.used=this.items[0].Used;
                    return -1;
                }
            }else{
            }
            for(;this.partition<this.last;this.NextPartition()){
                var p=this.partitions[this.partition];
                for(;this.block<p.Top;this.block++){
                    var used=this.LengthOf(ref p.Blocks[this.block]);
                    if(used==0||this.IsInPlan(this.partition,this.block)){
                        continue;
                    }else{
                    }
                    var file=this.CopyBlock(p,this.block,used);
                    // ここから先は、この塊の行を変える人は前の行を残さなくてよい
                    this.block++;
                    return file;
                }
            }
            return -1;
        }
        private long CopyBlock(Partition p,int number,int used){
            ref var block=ref p.Blocks[number];
            this.used=used;
            this.dead=this.ownDead;
            this.anyDead=block.Dead!=null;
            if(this.anyDead){
                new ReadOnlySpan<ulong>(block.Dead,DeadMapBytes(block.Size)/8).CopyTo(this.dead);
            }else{
            }
            this.olds=OldsOf(p,number);
            if(block.Memory!=null){
                new ReadOnlySpan<byte>(block.Memory,used).CopyTo(new(this.data,used));
                return -1;
            }else{
                this.table.files!.Hold(block.File);
                return block.File;
            }
        }
        private static System.Collections.Generic.Dictionary<int,Old>? OldsOf(Partition p,int number){
            if(p.Olds is {} all&&number<all.Length&&all[number] is {} kept){
                return new(kept);
            }else{
                return null;
            }
        }
        /// <summary>まとめて読む塊の、不要な行の印と残した前の行を控える。ここから先は、この塊の行を変える人は前の行を残さなくてよい。</summary>
        protected override Planning Capture(Partition p,int number,int used,int at){
            this.Pass(p.Number,number);
            if(at<0){
                return new(p.Number,number,used,at,null,null);
            }else{
            }
            ulong[]? dead=null;
            ref var block=ref p.Blocks[number];
            if(block.Dead!=null){
                dead=new ReadOnlySpan<ulong>(block.Dead,DeadMapBytes(block.Size)/8).ToArray();
            }else{
            }
            return new(p.Number,number,used,at,dead,OldsOf(p,number));
        }
        void IEnumerator.Reset()=>throw new NotSupportedException();
        public void Dispose(){
            if(this.closed){
                return;
            }else{
            }
            this.Leave();
            this.closed=true;
            this.CloseWindow();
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
                if(i>=0&&i<PartitionCount&&Volatile.Read(ref this.partitions[i].OldCount)==0&&!IsSparse(this.partitions[i])){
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
