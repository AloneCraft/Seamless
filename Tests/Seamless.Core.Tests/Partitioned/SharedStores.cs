using MemoryPack;
using Seamless.Execution;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless.Partitioned;
using global::Seamless.Collections.Partitioned;
/// <summary>複数のスレッドから使う表。メモリに収まるときと溢れるときの両方で、内容と、列挙の時点を確かめる。</summary>
public partial class SharedStores{
    private const int Threads=6;
    private const long Large=1L<<28;
    private const long Small=5L<<19;
    private static readonly TimeSpan Limit=TimeSpan.FromSeconds(100);
    private readonly record struct Row(long A,long B,long C,long D,long E,long F,long G,long H,long I,int J);
    private static Row RowOf(int i,int turn)=>new(i,turn,i^turn,i+turn,turn,i,0,-turn,i*3L,turn);
    [MemoryPackable]public readonly partial record struct Note(int Turn,string Text,long Size);
    private static Note NoteOf(int i,int turn)=>new(turn,new string((char)('a'+(i+turn)%26),(int)((uint)(i*7+turn*13)%150))+i+"-"+turn,i);
    private static CommonStore Create(long memory)=>CommonStore.CreateTemporary(new(){MemoryBytes=memory,DiskBytes=1L<<30});
    /// <summary>
    /// スレッドごとに受け持つキーを分け、手本の辞書と比べながら混ぜて動かす。
    /// 使用区間の外の列挙は、自分のキーが、開いた時点の手本と同じことを、ほかの変更の合間に少しずつ読んで確かめる。
    /// </summary>
    private static void Mix<TKey,TValue,TLock>(long memory,int keys,int turns,Func<int,TKey> key,Func<int,int,TValue> value,Func<TKey,int> ownerOf,Func<TValue,TValue,TValue> merge,ColumnSet<TValue> columns,bool spills,Func<CommonStore,(DictionaryStore<TKey,TValue,TLock> Data,IDisposable Owner)>? create=null) where TKey:notnull where TLock:struct,ILockStrategy{
        using var store=Create(memory);
        DictionaryStore<TKey,TValue,TLock> data;
        IDisposable owned;
        if(create is null){
            owned=data=store.CreatePartitioned<TKey,TValue,TLock>("table");
        }else{
            (data,owned)=create(store);
        }
        using var owner=owned;
        var models=new global::System.Collections.Generic.Dictionary<TKey,TValue>[Threads];
        Run(thread=>{
            var random=new Random(thread*7919+1);
            var model=models[thread]=[];
            using(var load=data.BeginWrite()){
                for(var i=thread;i<keys;i+=Threads){
                    load.Add(key(i),value(i,0));
                    model.Add(key(i),value(i,0));
                }
            }
            IEnumerator<KeyValuePair<TKey,TValue>>? reader=null;
            global::System.Collections.Generic.Dictionary<TKey,TValue> left=[];
            for(var turn=1;turn<=turns;turn++){
                var count=random.Next(1,20);
                if(random.Next(3)!=0){
                    using var write=data.BeginWrite();
                    for(var n=0;n<count;n++){
                        var i=random.Next(keys/Threads*5/4)*Threads+thread;
                        // 半分は、よく使う一部のキーに寄せる
                        if(random.Next(2)==0){
                            i%=keys/20/Threads*Threads;
                            i+=(thread-i%Threads+Threads)%Threads;
                        }else{
                        }
                        var k=key(i);
                        var action=random.Next(100);
                        if(action<35){
                            write[k]=value(i,turn);
                            model[k]=value(i,turn);
                        }else if(action<50){
                            var found=model.TryGetValue(k,out var before);
                            Assert.Equal(found,write.Update(k,value(i,turn),columns));
                            if(found){
                                model[k]=merge(before!,value(i,turn));
                            }else{
                            }
                        }else if(action<65){
                            Assert.Equal(model.TryAdd(k,value(i,turn)),write.TryAdd(k,value(i,turn))==TryAddResult.Success);
                        }else if(action<80){
                            Assert.Equal(model.Remove(k,out var expected),write.Remove(k,out var actual));
                            Assert.Equal(expected,actual);
                        }else{
                            Assert.Equal(model.TryGetValue(k,out var expected),write.TryGetValue(k,out var actual));
                            Assert.Equal(expected,actual);
                        }
                    }
                }else{
                    using var read=data.BeginRead();
                    for(var n=0;n<count;n++){
                        var k=key(random.Next(keys/Threads*5/4)*Threads+thread);
                        Assert.Equal(model.TryGetValue(k,out var expected),read.TryGetValue(k,out var actual));
                        Assert.Equal(expected,actual);
                    }
                    if(turn%40==0){
                        Compare(read,model,thread,ownerOf);
                    }else{
                    }
                }
                if(reader is null){
                    reader=data.ReadSnapshot().GetEnumerator();
                    left=new(model);
                    // ここで読み始め、残りはほかの変更の合間に読む
                    if(!Advance(reader,left,1,thread,ownerOf)){
                        reader=null;
                    }else{
                    }
                }else if(random.Next(200)==0){
                    // 途中でやめた列挙も、残した行を片付ける
                    reader.Dispose();
                    reader=null;
                }else if(!Advance(reader,left,random.Next(keys/20),thread,ownerOf)){
                    reader=null;
                }else{
                }
            }
            reader?.Dispose();
        });
        var all=new global::System.Collections.Generic.Dictionary<TKey,TValue>();
        foreach(var model in models){
            foreach(var pair in model){
                all.Add(pair.Key,pair.Value);
            }
        }
        using(var read=data.BeginRead()){
            Assert.Equal(all.Count,read.Count);
            foreach(var pair in read){
                Assert.True(all.Remove(pair.Key,out var expected));
                Assert.Equal(expected,pair.Value);
            }
            Assert.Empty(all);
        }
        Assert.Equal(spills,store.Budget.TemporaryStorageBytes>0);
        Assert.True(store.Budget.PeakMemoryBytes<=memory);
        owned.Dispose();
        Assert.Equal(0,store.Budget.MemoryBytes);
        Assert.Equal(0,store.Budget.TemporaryStorageBytes);
    }
    private static void Compare<TKey,TValue>(IEnumerable<KeyValuePair<TKey,TValue>> rows,global::System.Collections.Generic.Dictionary<TKey,TValue> model,int thread,Func<TKey,int> owner) where TKey:notnull{
        using var reader=rows.GetEnumerator();
        Assert.False(Advance(reader,new(model),int.MaxValue,thread,owner));
    }
    private static bool Advance<TKey,TValue>(IEnumerator<KeyValuePair<TKey,TValue>> reader,global::System.Collections.Generic.Dictionary<TKey,TValue> left,int count,int thread,Func<TKey,int> owner) where TKey:notnull{
        for(var n=0;n<count;n++){
            if(!reader.MoveNext()){
                Assert.Empty(left);
                return false;
            }else if(owner(reader.Current.Key)==thread){
                Assert.True(left.Remove(reader.Current.Key,out var expected));
                Assert.Equal(expected,reader.Current.Value);
            }else{
            }
        }
        return true;
    }
    private static void Run(Action<int> work){
        var tasks=new Task[Threads];
        for(var i=0;i<tasks.Length;i++){
            var thread=i;
            tasks[i]=Task.Factory.StartNew(()=>work(thread),TaskCreationOptions.LongRunning);
        }
        // どれかが止まったら、ほかの人を待たずに失敗にする
        for(var left=new List<Task>(tasks);left.Count!=0;){
            var at=Task.WaitAny([..left],Limit);
            Assert.True(at>=0,"The threads are waiting for each other.");
            left[at].GetAwaiter().GetResult();
            left.RemoveAt(at);
        }
    }
    private static ColumnSet<Row> RowColumns=>Dictionary<int,Row>.Columns(static row=>row.B,static row=>row.J);
    [Theory,InlineData(Large,false),InlineData(Small,true)]public void FixedRows(long memory,bool spills)=>
        Mix<int,Row,TableLock>(memory,40000,700,static i=>i,RowOf,static k=>k%Threads,static (before,after)=>before with{B=after.B,J=after.J},RowColumns,spills);
    [Theory,InlineData(Large,false),InlineData(Small,true)]public void VariableRows(long memory,bool spills)=>
        Mix<string,Note,TableLock>(memory,30000,700,static i=>"key"+i,NoteOf,static k=>int.Parse(k.AsSpan(3))%Threads,static (before,after)=>before with{Text=after.Text},Dictionary<string,Note>.Columns(static note=>note.Text),spills);
    private sealed class OneTable(CommonStore store):PartitionedContainer<DatabaseLock>(store,0){
        public DictionaryStore<int,Row,GuardedByDatabase> Table=>this.table??=this.CreateDictionary<int,Row,GuardedByDatabase>("table");
        private DictionaryStore<int,Row,GuardedByDatabase>? table;
    }
    [Theory,InlineData(Large,false),InlineData(Small,true)]public void DatabaseLockRows(long memory,bool spills)=>
        Mix<int,Row,GuardedByDatabase>(memory,40000,700,static i=>i,RowOf,static k=>k%Threads,static (before,after)=>before with{B=after.B,J=after.J},RowColumns,spills,static store=>{
            var container=new OneTable(store);
            return (container.Table,container);
        });
    private sealed class ManyTables<TContainer,TLock>:PartitionedContainer<TContainer> where TContainer:struct,IContainerLock where TLock:struct,ILockIn<TContainer>{
        public readonly DictionaryStore<int,Row,TLock>[] Tables=new DictionaryStore<int,Row,TLock>[4];
        public ManyTables(CommonStore store):base(store,0){
            for(var i=0;i<this.Tables.Length;i++){
                this.Tables[i]=this.CreateDictionary<int,Row,TLock>("table"+i);
            }
        }
        public TableGroup Write(ulong tables)=>this.Begin(0,tables);
    }
    /// <summary>1つの表がメモリを使い切った後でも、ほかの表に足せる。1つの表だけを使う人と、全部を一度に変える人を混ぜる。</summary>
    [Fact]public void TablesShareMemory(){
        Share<SeparateLocks,TableLock>(Threads);
        Share<DatabaseLock,GuardedByDatabase>(Threads);
        Share<SingleUser,SingleUser>(1);
        static void Share<TContainer,TLock>(int users) where TContainer:struct,IContainerLock where TLock:struct,ILockIn<TContainer>{
            const int rows=9000;
            using var store=Create(Small*2);
            using var container=new ManyTables<TContainer,TLock>(store);
            // 2つ目は索引だけで残りより多く要るので、1つ目の行を移さないと入らない。3つ目では、1つ目も自分で使っている
            foreach(var (tables,number) in new[]{(1UL,0),(2UL,1),(5UL,2)}){
                using var use=container.Write(tables);
                var table=use.Table<Dictionary<int,Row,TLock>>(number);
                for(var i=0;i<rows*4;i++){
                    table.Add(-1-i,RowOf(-1-i,0));
                }
            }
            Run(thread=>{
                if(thread>=users){
                    return;
                }else{
                }
                for(var from=thread;from<rows;from+=users*32){
                    if(from/users%64==0){
                        using var use=container.Write(15);
                        for(var number=0;number<4;number++){
                            Fill(use.Table<Dictionary<int,Row,TLock>>(number),from);
                        }
                    }else{
                        for(var number=0;number<4;number++){
                            using var use=container.Write(1UL<<number);
                            Fill(use.Table<Dictionary<int,Row,TLock>>(number),from);
                        }
                    }
                }
                void Fill(Dictionary<int,Row,TLock> table,int from){
                    for(var i=from;i<Math.Min(rows,from+users*32);i+=users){
                        table.Add(i,RowOf(i,1));
                    }
                }
            });
            for(var number=0;number<4;number++){
                using var read=container.Tables[number].BeginRead();
                var extra=rows*4;
                if(number==3){
                    extra=0;
                }else{
                }
                Assert.Equal(rows+extra,read.Count);
                for(var i=0;i<rows;i++){
                    Assert.Equal(RowOf(i,1),read[i]);
                }
            }
            Assert.True(store.Budget.PeakMemoryBytes<=Small*2);
        }
    }
    /// <summary>ファイルの読み書きの直前で止め、錠を離している間に、ほかの人の処理を割り込ませる。</summary>
    [Fact]public void OthersRunWhileFilesAreRead(){
        var calls=0;
        // ほかの試験の読み書きにも割り込むが、少し遅くなるだけで結果は変わらない
        global::Seamless.Collections.Partitioned.SpillFile.BeforeAccess=()=>{
            if(Interlocked.Increment(ref calls)%13==0){
                Thread.Sleep(1);
            }else{
                Thread.Yield();
            }
        };
        try{
            Mix<int,Row,TableLock>(Small,40000,250,static i=>i,RowOf,static k=>k%Threads,static (before,after)=>before with{B=after.B,J=after.J},RowColumns,true);
        }finally{
            global::Seamless.Collections.Partitioned.SpillFile.BeforeAccess=null;
        }
    }
    /// <summary>行から行へ値を移しても合計は変わらない。どの読み方でも、移す途中を見てはいけない。</summary>
    [Theory,InlineData(Large),InlineData(Small)]public void ReadersSeeOneMoment(long memory){
        const int rows=40000;
        using var store=Create(memory);
        using var data=store.CreatePartitioned<int,Row,TableLock>("table");
        using(var load=data.BeginWrite()){
            for(var i=0;i<rows;i++){
                load.Add(i,RowOf(i,0) with{A=100});
            }
        }
        var amount=Dictionary<int,Row>.Columns(static row=>row.A);
        var writers=Threads/2;
        Run(thread=>{
            var random=new Random(thread);
            if(thread<Threads/2){
                for(var turn=0;turn<1500;turn++){
                    using var write=data.BeginWrite();
                    var from=random.Next(rows);
                    var to=random.Next(rows);
                    write.Update(from,write[from] with{A=write[from].A-1},amount);
                    write[to]=write[to] with{A=write[to].A+1};
                }
                Interlocked.Decrement(ref writers);
            }else{
                do{
                    var sum=0L;
                    if(random.Next(2)==0){
                        foreach(var pair in data.ReadSnapshot()){
                            sum+=pair.Value.A;
                        }
                    }else{
                        using var read=data.BeginRead();
                        foreach(var pair in read){
                            sum+=pair.Value.A;
                        }
                    }
                    Assert.Equal(rows*100L,sum);
                }while(Volatile.Read(ref writers)!=0);
            }
        });
    }
    [Fact]public void OtherCollectionsAreShared(){
        using var store=Create(Large);
        using var words=store.CreatePartitionedHashSet<string,TableLock>("words");
        using var items=store.CreatePartitionedSet<int,Item,TableLock>("items");
        Run(thread=>{
            for(var i=0;i<2000;i++){
                using(var write=words.BeginWrite()){
                    write.Add("word"+i);
                }
                using(var write=items.BeginWrite()){
                    write.Add(new(i*Threads+thread,thread));
                }
            }
        });
        Assert.Equal(2000,words.ReadSnapshot().Distinct().Count());
        using var read=items.BeginRead();
        Assert.Equal(2000*Threads,read.Count);
        Assert.Equal(3,read.TryGetValue(3,out var item)?item.Value:-1);
    }
    private readonly record struct Item(int Id,int Value):global::Seamless.Collections.IRecord<int>{
        public int Key{get=>this.Id;init=>this.Id=value;}
    }
    [Fact]public void MisuseIsRefused(){
        using var store=Create(Large);
        using var first=store.CreatePartitioned<int,int,TableLock>("first");
        using var second=store.CreatePartitioned<int,int,TableLock>("second");
        IEnumerator<KeyValuePair<int,int>> rows;
        using(var write=first.BeginWrite()){
            write[1]=1;
            Assert.Throws<InvalidOperationException>(()=>second.BeginRead());
            Assert.Throws<InvalidOperationException>(()=>first.ReadSnapshot().Count());
            Assert.Throws<InvalidOperationException>(first.Dispose);
            rows=write.GetEnumerator();
            Assert.True(rows.MoveNext());
        }
        Assert.Throws<InvalidOperationException>(()=>rows.MoveNext());
        using(var read=first.BeginRead()){
            Assert.Throws<InvalidOperationException>(()=>read[2]=2);
            Assert.Throws<InvalidOperationException>(read.Clear);
            Exception? refused=null;
            var other=new Thread(()=>refused=Record.Exception(read.Dispose));
            other.Start();
            other.Join();
            Assert.IsType<InvalidOperationException>(refused);
            Assert.Equal(1,read[1]);
        }
        using var again=second.BeginWrite();
        again[1]=1;
    }
    /// <summary>読む人が続いても書く人は入れ、書く人が続いても読む人は入れる。</summary>
    [Fact]public void NobodyWaitsForever(){
        using var store=Create(Large);
        using var data=store.CreatePartitioned<int,int,TableLock>("table");
        var left=Threads;
        Run(thread=>{
            for(var i=0;Volatile.Read(ref left)!=0;i++){
                if(thread%2==0){
                    using var write=data.BeginWrite();
                    write[thread]=i;
                }else{
                    using var read=data.BeginRead();
                    Assert.Equal(read.ContainsKey(0),read.TryGetValue(0,out _));
                }
                if(i==3000){
                    Interlocked.Decrement(ref left);
                }else{
                }
            }
        });
    }
}
