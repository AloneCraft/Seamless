using System.Buffers.Binary;
using System.IO.Hashing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Seamless.Collections.Partitioned;
using Seamless.Execution;
namespace WritePath;
using RowsTable=RowTable<int,Row,KeyValuePair<int,Row>,PairRow<int,Row>,RangeLock>;
/// <summary>
/// 手書き版の記録ファイル。1つの組は [長さ][検査の数][通し番号][行の数][行…]。行は [種類][キー] と、書くときだけ [行64バイト]。
/// 確定ごとに 4096 バイトの境目まで 0 で埋める。確定した部分と、次に書く部分が、同じ区画に載らないようにするため。
/// 開き直すと、壊れていない組だけを順に当てる。
/// </summary>
internal sealed class ManualLog:IDisposable{
    private const int Sector=4096;
    private const int Head=20;
    private const long Chunk=16L<<20;
    private readonly FileStream file;
    private readonly bool prepared;
    private long end;
    private long length;
    /// <param name="prepared">先にファイルを 0 で伸ばしておき、確定のときにファイルの長さを変えない。</param>
    internal ManualLog(string path,bool prepared,Action<ReadOnlySpan<byte>> apply){
        this.prepared=prepared;
        this.file=new(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.Read,0,FileOptions.None);
        this.length=this.file.Length;
        this.end=this.Recover(apply);
    }
    internal long Bytes{get;private set;}
    internal long Syncs{get;private set;}
    internal long Lsn{get;private set;}
    private long Recover(Action<ReadOnlySpan<byte>> apply){
        var head=new byte[Head];
        var at=0L;
        while(at+Head<=this.length){
            RandomAccess.Read(this.file.SafeFileHandle,head,at);
            var size=BinaryPrimitives.ReadInt32LittleEndian(head);
            if(size==0&&at%Sector!=0){
                at=(at+Sector-1)/Sector*Sector;
                continue;
            }else if(size<Head||at+size>this.length){
                break;
            }else{
            }
            var frame=GC.AllocateUninitializedArray<byte>(size);
            RandomAccess.Read(this.file.SafeFileHandle,frame,at);
            var lsn=BinaryPrimitives.ReadInt64LittleEndian(frame.AsSpan(8));
            if(Crc32.HashToUInt32(frame.AsSpan(8))!=BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(4))||lsn!=this.Lsn+1){
                break;
            }else{
            }
            apply(frame.AsSpan(Head));
            this.Lsn=lsn;
            at+=size;
        }
        // 途中まで書いた組は、応答していない。残すと、次に書いた組の後ろにつながるので消す
        at=(at+Sector-1)/Sector*Sector;
        this.file.SetLength(at);
        this.length=at;
        this.file.Flush(true);
        return at;
    }
    /// <summary>組の頭を埋める。</summary>
    internal static void Seal(Span<byte> frame,long lsn,int rows){
        BinaryPrimitives.WriteInt32LittleEndian(frame,frame.Length);
        BinaryPrimitives.WriteInt64LittleEndian(frame[8..],lsn);
        BinaryPrimitives.WriteInt32LittleEndian(frame[16..],rows);
        BinaryPrimitives.WriteUInt32LittleEndian(frame[4..],Crc32.HashToUInt32(frame[8..]));
    }
    /// <summary>組を並べた物を書き、ディスクへ確定してから戻る。</summary>
    internal void Commit(Bytes frames,long lsn){
        var used=frames.Length;
        frames.Pad(Sector);
        if(this.prepared&&this.end+frames.Length>this.length){
            this.Extend(frames.Length);
        }else{
        }
        if(Trial.Crash is {} crash){
            crash("before-write");
            RandomAccess.Write(this.file.SafeFileHandle,frames.Span[..(used/2)],this.end);
            this.file.Flush(true);
            crash("half-write");
            RandomAccess.Write(this.file.SafeFileHandle,frames.Span,this.end);
            crash("before-flush");
        }else{
            RandomAccess.Write(this.file.SafeFileHandle,frames.Span,this.end);
        }
        if(!Trial.NoFlush){
            RandomAccess.FlushToDisk(this.file.SafeFileHandle);
        }else{
        }
        Trial.Crash?.Invoke("after-flush");
        this.end+=frames.Length;
        this.length=Math.Max(this.length,this.end);
        this.Bytes+=frames.Length;
        this.Syncs++;
        this.Lsn=lsn;
    }
    private void Extend(int needed){
        var to=this.end+needed+Chunk;
        var zero=GC.AllocateUninitializedArray<byte>(1<<20);
        zero.AsSpan().Clear();
        for(var at=this.length;at<to;at+=zero.Length){
            RandomAccess.Write(this.file.SafeFileHandle,zero.AsSpan(0,(int)Math.Min(zero.Length,to-at)),at);
        }
        RandomAccess.FlushToDisk(this.file.SafeFileHandle);
        this.length=to;
    }
    /// <summary>表を保存し終えたので、記録を空にする。</summary>
    internal void Clear(){
        this.file.SetLength(0);
        RandomAccess.FlushToDisk(this.file.SafeFileHandle);
        this.end=0;
        this.length=0;
        this.Lsn=0;
    }
    public void Dispose()=>this.file.Dispose();
}
/// <summary>使い回す、伸びるバイトの列。</summary>
internal sealed class Bytes{
    private byte[] data=GC.AllocateUninitializedArray<byte>(1<<16);
    internal int Length{get;private set;}
    internal Span<byte> Span=>this.data.AsSpan(0,this.Length);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal Span<byte> Take(int count){
        var at=this.Length;
        if(this.data.Length-at<count){
            Array.Resize(ref this.data,Math.Max(at+count,this.data.Length*2));
        }else{
        }
        this.Length=at+count;
        return this.data.AsSpan(at,count);
    }
    internal void Pad(int unit){
        var count=(unit-this.Length%unit)%unit;
        this.Take(count).Clear();
    }
    internal void Cut(int length)=>this.Length=length;
}
/// <summary>
/// 手書き版。行の置き場と、メモリの上限は、製品と同じ物を使う。
/// A: 今と同じ手順(1人が錠を持ち、変更をためる→書く→確定する→反映する)のまま、写しと読み直しを省く。
/// B: 変更を記録の形で直接ためて、表へ反映し、錠を離してから、まとめて確定する。確定するまで、書いた人にも読んだ人にも戻らない。
/// </summary>
internal sealed class Manual:IEngine{
    private const int Head=20;
    private readonly bool grouped;
    private readonly Store store;
    private readonly RowsTable table;
    private readonly ManualLog? log;
    private readonly object gate=new();
    private readonly System.Collections.Generic.Dictionary<int,(bool Found,Row Row)> changes=[];
    private readonly List<(int Key,bool Found,Row Row)> undo=[];
    // 索引は、値ごとのキーの集まり。順番に並べて、範囲も引けるようにする
    private readonly SortedDictionary<int,System.Collections.Generic.HashSet<int>>[] indexes;
    private Bytes pending=new();
    private Bytes writing=new();
    private long lsn;
    private long durable;
    private bool busy;
    private readonly object sync=new();
    private Exception? failure;
    private long waited;
    internal Manual(string root,bool grouped,int indexes,bool memory,long limit){
        this.grouped=grouped;
        this.indexes=new SortedDictionary<int,System.Collections.Generic.HashSet<int>>[indexes];
        for(var i=0;i<indexes;i++){this.indexes[i]=[];}
        var limits=new StoreLimits{MemoryBytes=limit/2,DiskBytes=16L<<30};
        if(memory){
            this.store=Store.CreateMemory(limits);
        }else{
            this.store=Store.Open(Path.Combine(root,"store"),limits);
        }
        this.table=StoreExtensions.CreateTable<int,Row,KeyValuePair<int,Row>,PairRow<int,Row>,RangeLock>(this.store,"rows",0,PrefetchMode.Auto);
        if(this.table.Count>0){
            this.table.EnsureScanReserve();
            this.table.LoadResident();
        }else{
        }
        if(!memory){
            Directory.CreateDirectory(root);
            this.log=new(Path.Combine(root,"changes.log"),grouped,this.Replay);
            this.lsn=this.durable=this.log.Lsn;
        }else{
        }
        this.table.EnsureScanReserve();
        if(indexes!=0){
            using var rows=this.table.GetSnapshotEnumerator();
            while(rows.MoveNext()){this.Index(rows.Current.Value,true);}
        }else{
        }
    }
    internal ManualLog? Log=>this.log;
    internal bool HasIndexes=>this.indexes.Length!=0;
    public long Retries=>0;
    public double WaitedMilliseconds=>System.Diagnostics.Stopwatch.GetElapsedTime(0,Volatile.Read(ref this.waited)).TotalMilliseconds;
    private void Replay(ReadOnlySpan<byte> rows){
        var use=this.table.Begin(true,true);
        try{
            for(var at=0;at<rows.Length;){
                var key=BinaryPrimitives.ReadInt32LittleEndian(rows[(at+1)..]);
                if(rows[at]==1){
                    this.table.Put(use,key,MemoryMarshal.Read<Row>(rows[(at+5)..]));
                    at+=5+Unsafe.SizeOf<Row>();
                }else{
                    this.table.Remove(use,key);
                    at+=5;
                }
            }
        }finally{
            this.table.End(use);
        }
    }
    private void Index(in Row row,bool add){
        for(var i=0;i<this.indexes.Length;i++){
            var value=i switch{0=>row.Group,1=>row.Kind,_=>row.Amount};
            if(!this.indexes[i].TryGetValue(value,out var keys)){
                this.indexes[i].Add(value,keys=[]);
            }else{
            }
            if(add){
                keys.Add(row.Id);
            }else{
                keys.Remove(row.Id);
            }
        }
    }
    private static void Write(Bytes to,int key,bool found,in Row row){
        if(found){
            var target=to.Take(5+Unsafe.SizeOf<Row>());
            target[0]=1;
            BinaryPrimitives.WriteInt32LittleEndian(target[1..],key);
            MemoryMarshal.Write(target[5..],in row);
        }else{
            var target=to.Take(5);
            target[0]=2;
            BinaryPrimitives.WriteInt32LittleEndian(target[1..],key);
        }
    }
    // ---- 書き込みの中身。どちらの版も、この3つだけで表を見て変える ----
    private bool Find(RowsTable.Usage use,int key,out Row row){
        if(!this.grouped&&this.changes.Count!=0&&this.changes.TryGetValue(key,out var changed)){
            row=changed.Row;
            return changed.Found;
        }else{
            return this.table.TryGet(use,key,out row);
        }
    }
    private void Set(RowsTable.Usage use,int key,bool hadBefore,in Row before,bool found,in Row row){
        if(this.grouped){
            // 取り消すときのために前の行を控えて、表をその場で変える
            this.undo.Add((key,hadBefore,before));
            Write(this.pending,key,found,row);
            if(found){
                this.table.Put(use,key,row);
            }else{
                this.table.Remove(use,key);
            }
            if(this.indexes.Length!=0){
                if(hadBefore){this.Index(before,false);}
                if(found){this.Index(row,true);}
            }else{
            }
        }else{
            this.changes[key]=(found,row);
        }
    }
    private long Commit<TState>(TState state,Func<Manual,RowsTable.Usage,TState,long> action){
        long result,mine;
        var began=System.Diagnostics.Stopwatch.GetTimestamp();
        lock(this.gate){
            Interlocked.Add(ref this.waited,System.Diagnostics.Stopwatch.GetTimestamp()-began);
            this.ThrowIfFailed();
            if(this.grouped){
                result=this.Change(state,action);
            }else{
                result=this.CommitAlone(state,action);
            }
            mine=this.lsn;
        }
        this.WaitDurable(mine);
        return result;
    }
    private void ThrowIfFailed(){
        if(this.failure is not null){
            throw new InvalidOperationException("The log has failed.",this.failure);
        }else{
        }
    }
    /// <summary>A。錠を持ったまま、書く、確定する、反映する、の順に進める。</summary>
    private long CommitAlone<TState>(TState state,Func<Manual,RowsTable.Usage,TState,long> action){
        this.changes.Clear();
        long result;
        var reading=this.table.Begin(false);
        try{
            result=action(this,reading,state);
        }finally{
            this.table.End(reading);
        }
        if(this.changes.Count==0){
            return result;
        }else{
        }
        if(this.log is not null){
            this.pending.Cut(0);
            this.pending.Take(Head);
            foreach(var (key,change) in this.changes){Write(this.pending,key,change.Found,change.Row);}
            ManualLog.Seal(this.pending.Span,this.lsn+1,this.changes.Count);
            try{
                this.log.Commit(this.pending,this.lsn+1);
            }catch(Exception e){
                this.failure=e;
                throw;
            }
            this.durable=++this.lsn;
        }else{
        }
        var use=this.table.Begin(true,true);
        try{
            foreach(var (key,change) in this.changes){
                Trial.Crash?.Invoke("applying");
                if(change.Found){
                    this.table.Put(use,key,change.Row);
                }else{
                    this.table.Remove(use,key);
                }
            }
        }catch(Exception e){
            this.failure=e;
            throw;
        }finally{
            this.table.End(use);
        }
        this.table.EnsureScanReserve();
        return result;
    }
    /// <summary>B。表をその場で変え、記録をためる。確定は、錠を離してから待つ。</summary>
    private long Change<TState>(TState state,Func<Manual,RowsTable.Usage,TState,long> action){
        this.undo.Clear();
        var start=this.pending.Length;
        this.pending.Take(Head);
        long result;
        var use=this.table.Begin(true,true);
        try{
            try{
                result=action(this,use,state);
            }catch{
                this.Undo(use);
                this.pending.Cut(start);
                throw;
            }
            // 錠なしで読む人は、行が見えた後に番号を読む。表を離す前に番号を進めておく
            if(this.undo.Count==0||this.log is null){
                this.pending.Cut(start);
            }else{
                ManualLog.Seal(this.pending.Span[start..],this.lsn+1,this.undo.Count);
                Volatile.Write(ref this.lsn,this.lsn+1);
            }
        }finally{
            this.table.End(use);
        }
        this.table.EnsureScanReserve();
        return result;
    }
    private void Undo(RowsTable.Usage use){
        for(var i=this.undo.Count-1;i>=0;i--){
            var (key,found,row)=this.undo[i];
            if(this.indexes.Length!=0&&this.table.TryGet(use,key,out var now)){
                this.Index(now,false);
            }else{
            }
            if(found){
                this.table.Put(use,key,row);
                this.Index(row,true);
            }else{
                this.table.Remove(use,key);
            }
        }
    }
    /// <summary>自分の番号までディスクへ確定するのを待つ。だれも書いていなければ、自分がたまっている分を全部書く。</summary>
    private void WaitDurable(long mine){
        if(Volatile.Read(ref this.durable)>=mine){
            return;
        }else{
        }
        while(true){
            lock(this.sync){
                while(this.busy&&this.durable<mine&&this.failure is null){Monitor.Wait(this.sync);}
                if(this.durable>=mine){
                    return;
                }else{
                }
                this.ThrowIfFailed();
                this.busy=true;
            }
            var to=0L;
            try{
                lock(this.gate){
                    // 書いている間に来る人は、もう1つの置き場へためる
                    (this.pending,this.writing)=(this.writing,this.pending);
                    this.pending.Cut(0);
                    to=this.lsn;
                }
                this.log!.Commit(this.writing,to);
            }catch(Exception e){
                this.failure=e;
            }
            lock(this.sync){
                if(this.failure is null){
                    Volatile.Write(ref this.durable,to);
                }else{
                }
                this.busy=false;
                Monitor.PulseAll(this.sync);
            }
        }
    }
    public void Add(Row row)=>this.Commit(row,static(me,use,row)=>{
        me.Insert(use,row);
        return 1;
    });
    private void Insert(RowsTable.Usage use,in Row row){
        if(this.Find(use,row.Id,out _)){
            throw new Seamless.Database.PrimaryKeyViolationException(row.Id,$"An item with key '{row.Id}' already exists.");
        }else{
            this.Set(use,row.Id,false,default,true,row);
        }
    }
    private long Change(RowsTable.Usage use,int key,int amount){
        if(this.Find(use,key,out var before)){
            this.Set(use,key,true,before,true,before with{Amount=WritePath.Change.Of(before.Amount,amount)});
            return 1;
        }else{
            return 0;
        }
    }
    private long Erase(RowsTable.Usage use,int key){
        if(this.Find(use,key,out var before)){
            this.Set(use,key,true,before,false,default);
            return 1;
        }else{
            return 0;
        }
    }
    public bool Update(int key,int amount)=>this.Commit((key,amount),static(me,use,one)=>me.Change(use,one.key,one.amount))==1;
    public bool Remove(int key)=>this.Commit(key,static(me,use,key)=>me.Erase(use,key))==1;
    public void AddRange(IEnumerable<Row> rows)=>this.Commit(rows,static(me,use,rows)=>{
        foreach(var row in rows){me.Insert(use,row);}
        return 0;
    });
    public long UpdateRange(IEnumerable<int> keys,int amount)=>this.Commit((keys,amount),static(me,use,all)=>{
        var count=0L;
        foreach(var key in all.keys){count+=me.Change(use,key,all.amount);}
        return count;
    });
    public long RemoveRange(IEnumerable<int> keys)=>this.Commit(keys,static(me,use,keys)=>{
        var count=0L;
        foreach(var key in keys){count+=me.Erase(use,key);}
        return count;
    });
    // ---- 読む ----
    public bool TryGet(int key,out Row row){
        if(this.grouped){
            bool found;
            // 錠を取らずに引く。見えた変更が、まだ確定していないかもしれないので、確定を待ってから戻る
            var use=this.table.Begin(false);
            try{
                found=this.table.TryGet(use,key,out row);
            }finally{
                this.table.End(use);
            }
            this.WaitDurable(Volatile.Read(ref this.lsn));
            return found;
        }else{
            lock(this.gate){
                var use=this.table.Begin(false);
                try{
                    return this.table.TryGet(use,key,out row);
                }finally{
                    this.table.End(use);
                }
            }
        }
    }
    public long Sum(ReadOnlySpan<int> keys){
        var sum=0L;
        lock(this.gate){
            var use=this.table.Begin(false);
            try{
                foreach(var key in keys){
                    if(this.table.TryGet(use,key,out var row)){
                        sum+=row.Amount;
                    }else{
                    }
                }
            }finally{
                this.table.End(use);
            }
        }
        this.WaitDurable(Volatile.Read(ref this.lsn));
        return sum;
    }
    /// <summary>索引で引く。索引がなければ全件を読む。</summary>
    internal long SumWhere(int index,int from,int to){
        var sum=0L;
        lock(this.gate){
            var use=this.table.Begin(false);
            try{
                for(var value=from;value<to;value++){
                    if(this.indexes[index].TryGetValue(value,out var keys)){
                        foreach(var key in keys){
                            this.table.TryGet(use,key,out var row);
                            sum+=row.Amount;
                        }
                    }else{
                    }
                }
            }finally{
                this.table.End(use);
            }
        }
        return sum;
    }
    private struct Amounts:Seamless.Collections.Iteration.IStrategy<Amounts,KeyValuePair<int,Row>>{
        internal long Sum;
        public static bool Invoke(ref Amounts self,KeyValuePair<int,Row> item){
            self.Sum+=item.Value.Amount;
            return true;
        }
    }
    public long Scan(){
        if(this.grouped){
            // 始めた時点の写しを読むので、書く人を止めない
            IEnumerator<KeyValuePair<int,Row>> rows;
            long seen;
            lock(this.gate){
                rows=this.table.GetSnapshotEnumerator();
                seen=this.lsn;
            }
            var sum=0L;
            using(rows){
                while(rows.MoveNext()){sum+=rows.Current.Value.Amount;}
            }
            this.WaitDurable(seen);
            return sum;
        }else{
            lock(this.gate){
                var state=default(Amounts);
                this.table.IterateSnapshot(ref state);
                return state.Sum;
            }
        }
    }
    public Row[] All(){
        lock(this.gate){
            var all=new List<Row>();
            using var rows=this.table.GetSnapshotEnumerator();
            while(rows.MoveNext()){all.Add(rows.Current.Value);}
            return all.ToArray();
        }
    }
    /// <summary>索引の中身が、表の行と同じかを確かめる。</summary>
    internal void CheckIndexes(){
        var rows=this.All();
        for(var i=0;i<this.indexes.Length;i++){
            var expected=rows.Select(row=>(i switch{0=>row.Group,1=>row.Kind,_=>row.Amount},row.Id)).ToHashSet();
            var actual=this.indexes[i].SelectMany(static pair=>pair.Value.Select(key=>(pair.Key,key))).ToHashSet();
            if(!expected.SetEquals(actual)){
                throw new InvalidDataException("索引と表が違います。");
            }else{
            }
        }
    }
    public void Save(){
        this.WaitDurable(Volatile.Read(ref this.lsn));
        lock(this.gate){
            // 表の保存が終わってから記録を消す。その間に止まっても、同じ変更をもう一度当てるだけで済む
            this.store.Save();
            this.log?.Clear();
            this.lsn=this.durable=0;
        }
    }
    public void Abandon()=>this.Dispose();
    public void Dispose(){
        this.log?.Dispose();
        this.table.Dispose();
        this.store.Dispose();
    }
}
