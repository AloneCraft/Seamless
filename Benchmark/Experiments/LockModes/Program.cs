using System.Diagnostics;
using System.Runtime.CompilerServices;
using Seamless.Collections.Partitioned;
using Seamless.Execution;
using ParallelTable=Seamless.Collections.Tsavorite.IParallelDictionary<long,Row>;
using Store=Seamless.Execution.Store;
// 同じ行、同じ保存先のまま、錠だけを替えて測る。方法の順番は毎回混ぜる。
// 引数: 人数(例 1,2,4,8) 読む使用区間の割合% 偏り(uniform|skewed) 1つの使用区間の行数 上限のメモリMB(0なら溢れない) 方法(カンマ区切り。省略すると全部) 件数 1回のミリ秒 回数
if(args.Length<5){
    Console.WriteLine("usage: LockModes threads readPercent uniform|skewed rowsPerUse memoryMB [methods] [rows] [milliseconds] [repeats]");
    return 1;
}
var threadCounts=args[0].Split(',').Select(int.Parse).ToArray();
var readPercent=int.Parse(args[1]);
var skewed=args[2]=="skewed";
var batch=int.Parse(args[3]);
var memory=long.Parse(args[4])<<20;
string[] methods=["single","table","range","database","tsavorite"];
if(args.Length>5&&args[5]!=""){
    methods=args[5].Split(',');
}
var rows=1_000_000;
if(args.Length>6){
    rows=int.Parse(args[6]);
}
var milliseconds=150;
if(args.Length>7){
    milliseconds=int.Parse(args[7]);
}
var repeats=5;
if(args.Length>8){
    repeats=int.Parse(args[8]);
}
var limit=8L<<30;
if(memory!=0){
    limit=memory;
}
var stores=new List<Store>();
var targets=new System.Collections.Generic.Dictionary<string,Target>();
foreach(var method in methods){
    var store=Store.CreateTemporary(new(){MemoryBytes=limit,DiskBytes=8L<<30});
    stores.Add(store);
    var target=Create(method,store);
    target.Load();
    targets.Add(method,target);
}
var runs=(from method in methods from count in threadCounts where method!="single"||count==1 select (method,count)).ToArray();
var results=runs.ToDictionary(run=>run,_=>new List<(double Rate,double Waits,double WaitShare,double Files,double FileShare)>());
var random=new Random(3);
for(var turn=0;turn<=repeats+1;turn++){
    random.Shuffle(runs);
    foreach(var run in runs){
        var result=Once(targets[run.method],run.count,turn);
        // 最初の2回は、機械語の作り直しと、メモリの載せ直しを含むので捨てる
        if(turn>1){
            results[run].Add(result);
        }
    }
}
var last=results.Where(pair=>pair.Key.method is "single").Select(pair=>Median(pair.Value.Select(r=>r.Rate))).FirstOrDefault();
foreach(var method in methods){
    foreach(var count in threadCounts){
        if(results.TryGetValue((method,count),out var list)){
            var rate=Median(list.Select(r=>r.Rate));
            var each=count*1e9/rate;
            var files="";
            if(list.Any(r=>r.Files!=0)){
                files=$" | file use under lock {Median(list.Select(r=>r.Files)):F1} per 1000 rows, {Median(list.Select(r=>r.FileShare)):F1}% of time";
            }
            Console.WriteLine($"{method,-10} threads {count} read {readPercent,3}% {args[2],-7} rows/use {batch,4} mem {args[4],4}: {rate/1e6,7:F2} M rows/s | {each,7:F0} ns/row per thread | waits {Median(list.Select(r=>r.Waits)),5:F1}% of uses, {Median(list.Select(r=>r.WaitShare)),5:F1}% of time | min {list.Min(r=>r.Rate)/1e6:F2} max {list.Max(r=>r.Rate)/1e6:F2}{files}");
        }
    }
}
foreach(var target in targets.Values){
    target.Dispose();
}
foreach(var store in stores){
    store.Dispose();
}
return 0;
static double Median(IEnumerable<double> values){
    var sorted=values.Order().ToArray();
    return sorted[sorted.Length/2];
}
Target Create(string method,Store store)=>method switch{
    "single"=>new Single(store,rows),
    "table"=>Table(store),
    "range"=>new Shared<RangeLock>(store,rows),
    "range64"=>new Shared<Ranges64>(store,rows),
    "range1k"=>new Shared<Ranges1K>(store,rows),
    "range4k"=>new Shared<Ranges4K>(store,rows),
    "range64k"=>new Shared<Ranges64K>(store,rows),
    "exclusive"=>new Shared<RangeLock>(store,rows,true),
    "range4"=>new Many<SeparateLocks,RangeLock>(store,rows,4),
    "database"=>new Many<DatabaseLock,GuardedByDatabase>(store,rows,1),
    "table4"=>new Many<SeparateLocks,TableLock>(store,rows,4),
    "database4"=>new Many<DatabaseLock,GuardedByDatabase>(store,rows,4),
    "tsavorite"=>new TsavoriteTarget(store,rows,memory),
    _=>throw new ArgumentException("Unknown method: "+method),
};
// 錠の型がまだない版の Runtime とも比べられるように、呼ぶまで型を読み込まない
[MethodImpl(MethodImplOptions.NoInlining)]Target Table(Store store)=>new Shared<TableLock>(store,rows);
(double,double,double,double,double) Once(Target target,int count,int turn){
    var stop=false;
    var done=new long[count*16];
    var uses=new long[count*16];
    using var ready=new Barrier(count+1);
    var threads=new Thread[count];
    var before=target.Waits;
    var filesBefore=target.HeldFiles;
    for(var t=0;t<count;t++){
        var thread=t;
        threads[t]=new(()=>{
            var random=new Random(turn*100+thread);
            // 乱数を作る時間を入れないように、先に作っておく
            var keys=new long[1<<20];
            for(var i=0;i<keys.Length;i++){
                keys[i]=random.Next(rows);
                // 偏りのある場合は、9割を1,000分の1の行に集める
                if(skewed&&random.Next(10)!=0){
                    keys[i]%=rows/1000;
                }
            }
            var reads=new bool[1024];
            for(var i=0;i<reads.Length;i++){
                reads[i]=random.Next(100)<readPercent;
            }
            using var worker=target.Open();
            ready.SignalAndWait();
            var at=0;
            var use=0L;
            while(!Volatile.Read(ref stop)){
                if(at+batch>keys.Length){
                    at=0;
                }
                var part=keys.AsSpan(at,batch);
                at+=batch;
                if(reads[use&1023]){
                    worker.Read(part);
                }else{
                    worker.Write(part,(int)use);
                }
                use++;
            }
            done[thread*16]=use*batch;
            uses[thread*16]=use;
        });
        threads[t].Start();
    }
    ready.SignalAndWait();
    var start=Stopwatch.GetTimestamp();
    Thread.Sleep(milliseconds);
    Volatile.Write(ref stop,true);
    var elapsed=Stopwatch.GetElapsedTime(start);
    foreach(var thread in threads){
        thread.Join();
    }
    elapsed=(elapsed+Stopwatch.GetElapsedTime(start))/2;
    var after=target.Waits;
    var files=target.HeldFiles;
    return (done.Sum()/elapsed.TotalSeconds,100.0*(after.Count-before.Count)/uses.Sum(),100.0*(after.Time-before.Time).TotalSeconds/elapsed.TotalSeconds/count,1000.0*(files.Count-filesBefore.Count)/done.Sum(),100.0*(files.Time-filesBefore.Time).TotalSeconds/elapsed.TotalSeconds/count);
}
abstract class Target:IDisposable{
    public abstract void Load();
    public abstract Worker Open();
    public virtual LockWaits Waits=>default;
    /// <summary>錠を持ったままファイルを読み書きした回数と時間。</summary>
    public virtual LockWaits HeldFiles=>default;
    public abstract void Dispose();
}
abstract class Worker:IDisposable{
    protected long sum;
    public abstract void Read(ReadOnlySpan<long> keys);
    public abstract void Write(ReadOnlySpan<long> keys,int turn);
    public abstract void Dispose();
}
sealed class Single(Store store,int rows):Target{
    private readonly DictionaryStore<long,Row> data=store.CreatePartitioned<long,Row>("table",rows);
    public override void Load(){
        using var table=this.data.Create();
        for(var i=0L;i<rows;i++){
            table[i]=Row.Of(i,0);
        }
    }
    public override Worker Open()=>new User(this.data.Create());
    public override void Dispose()=>this.data.Dispose();
    private sealed class User(Seamless.Collections.Partitioned.Dictionary<long,Row> table):Worker{
        public override void Read(ReadOnlySpan<long> keys){
            foreach(var key in keys){
                table.TryGetValue(key,out var row);
                this.sum+=row.A;
            }
        }
        public override void Write(ReadOnlySpan<long> keys,int turn){
            foreach(var key in keys){
                table[key]=Row.Of(key,turn);
            }
        }
        public override void Dispose()=>table.Dispose();
    }
}
/// <param name="exclusive">書く使用区間を、表全体を押さえて始める。</param>
sealed class Shared<TLock>(Store store,int rows,bool exclusive=false):Target where TLock:struct,ILockStrategy{
    private readonly DictionaryStore<long,Row,TLock> data=store.CreatePartitioned<long,Row,TLock>("table",rows);
    public override void Load(){
        using var table=this.data.BeginExclusive();
        for(var i=0L;i<rows;i++){
            table[i]=Row.Of(i,0);
        }
    }
    public override Worker Open()=>new User(this.data,exclusive);
    public override LockWaits Waits=>this.data.Waits;
    public override LockWaits HeldFiles=>this.data.HeldFiles;
    public override void Dispose()=>this.data.Dispose();
    private sealed class User(DictionaryStore<long,Row,TLock> data,bool exclusive):Worker{
        public override void Read(ReadOnlySpan<long> keys){
            using var table=data.BeginRead();
            foreach(var key in keys){
                table.TryGetValue(key,out var row);
                this.sum+=row.A;
            }
        }
        public override void Write(ReadOnlySpan<long> keys,int turn){
            if(exclusive){
                using var table=data.BeginExclusive();
                Fill(table,keys,turn);
            }else{
                using var table=data.BeginWrite();
                Fill(table,keys,turn);
            }
        }
        private static void Fill(Seamless.Collections.Partitioned.Dictionary<long,Row,TLock> table,ReadOnlySpan<long> keys,int turn){
            foreach(var key in keys){
                table[key]=Row.Of(key,turn);
            }
        }
        public override void Dispose(){
        }
    }
}
// 範囲の数を変えて測るための錠。製品の範囲の錠は、測って選んだ数だけを使う
readonly struct Ranges64:ILockIn<SeparateLocks>{
    static bool ILockStrategy.IsShared=>true;
    static bool ILockStrategy.IsGuardedOutside=>false;
    static int ILockStrategy.Ranges=>64;
}
readonly struct Ranges1K:ILockIn<SeparateLocks>{
    static bool ILockStrategy.IsShared=>true;
    static bool ILockStrategy.IsGuardedOutside=>false;
    static int ILockStrategy.Ranges=>1024;
}
readonly struct Ranges4K:ILockIn<SeparateLocks>{
    static bool ILockStrategy.IsShared=>true;
    static bool ILockStrategy.IsGuardedOutside=>false;
    static int ILockStrategy.Ranges=>4096;
}
readonly struct Ranges64K:ILockIn<SeparateLocks>{
    static bool ILockStrategy.IsShared=>true;
    static bool ILockStrategy.IsGuardedOutside=>false;
    static int ILockStrategy.Ranges=>65536;
}
/// <summary>
/// 行を同じ数ずつ持つ表を <paramref name="count"/> 個持つコンテナー。使用区間ごとに1つの表だけを使い、使う表は順に替える。
/// 表の錠なら別の表を使う人どうしは待たず、DB全体の錠なら待つ。
/// </summary>
sealed class Many<TContainer,TLock>:Target where TContainer:struct,IContainerLock where TLock:struct,ILockIn<TContainer>{
    private readonly int rows;
    private readonly Shop shop;
    public Many(Store store,int rows,int count){
        this.rows=rows;
        this.shop=new(store,rows/count,count);
    }
    private sealed class Shop:PartitionedContainer<TContainer>{
        public readonly DictionaryStore<long,Row,TLock>[] Tables;
        public Shop(Store store,int rows,int count):base(store,rows){
            this.Tables=new DictionaryStore<long,Row,TLock>[count];
            for(var i=0;i<count;i++){
                this.Tables[i]=this.CreateDictionary<long,Row,TLock>("table"+i);
            }
        }
        public TableGroup Start(int table,bool writes){
            if(writes){
                return this.Begin(0,1UL<<table);
            }else{
                return this.Begin(1UL<<table,0);
            }
        }
    }
    public override void Load(){
        var count=this.shop.Tables.Length;
        for(var i=0;i<count;i++){
            using var table=this.shop.Tables[i].BeginWrite();
            for(var key=0L;key<this.rows/count;key++){
                table[key]=Row.Of(key,0);
            }
        }
    }
    public override Worker Open()=>new User(this.shop,this.rows/this.shop.Tables.Length);
    public override LockWaits Waits{
        get{
            if(typeof(TContainer)==typeof(DatabaseLock)){
                return this.shop.Tables[0].Waits;
            }else{
                return new(this.shop.Tables.Sum(static table=>table.Waits.Count),TimeSpan.FromTicks(this.shop.Tables.Sum(static table=>table.Waits.Time.Ticks)));
            }
        }
    }
    public override void Dispose()=>this.shop.Dispose();
    private sealed class User(Shop shop,int rows):Worker{
        private int turn=Environment.CurrentManagedThreadId;
        public override void Read(ReadOnlySpan<long> keys){
            var number=(int)((uint)this.turn++%(uint)shop.Tables.Length);
            using var use=shop.Start(number,false);
            var table=use.Table<Seamless.Collections.Partitioned.Dictionary<long,Row,TLock>>(number);
            foreach(var key in keys){
                table.TryGetValue(key%rows,out var row);
                this.sum+=row.A;
            }
        }
        public override void Write(ReadOnlySpan<long> keys,int turn){
            var number=(int)((uint)this.turn++%(uint)shop.Tables.Length);
            using var use=shop.Start(number,true);
            var table=use.Table<Seamless.Collections.Partitioned.Dictionary<long,Row,TLock>>(number);
            foreach(var key in keys){
                table[key%rows]=Row.Of(key,turn);
            }
        }
        public override void Dispose(){
        }
    }
}
/// <summary>Tsavorite 版は1行ごとに守る。使用区間をまとめて守ることはないので、同じ内容が見え続ける保証はない。</summary>
sealed class TsavoriteTarget(Store store,int rows,long memory):Target{
    private readonly Seamless.Collections.Tsavorite.DictionaryStore<long,Row> data=Seamless.Collections.Tsavorite.StoreExtensions.CreateTsavorite<long,Row>(store,"table",Tuning(rows,memory),rows);
    private Seamless.Collections.Tsavorite.ParallelRegion<ParallelTable>? region;
    /// <summary>
    /// 標準の設定では索引が小さくて全件が入らないので、キー1つに32バイトの索引を渡す。溢れさせるときは、上限の4分の1を索引、半分を行に使う。
    /// 大きさは2のべき乗に限られるので、上限も2のべき乗で測ると公平になる。
    /// </summary>
    private static Seamless.Collections.Tsavorite.TsavoriteTuning Tuning(int rows,long memory){
        var index=(long)System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)rows*32);
        var log=1L<<30;
        if(memory!=0){
            index=(long)System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)memory/4);
            log=index*2;
        }
        return new(){IndexSize=index,PageSize=1L<<16,SegmentSize=1L<<26,LogMemorySize=log};
    }
    public override void Load(){
        using(var table=this.data.Create()){
            for(var i=0L;i<rows;i++){
                table[i]=Row.Of(i,0);
            }
        }
        this.region=this.data.BeginParallel();
    }
    public override Worker Open()=>new User(this.region!.Create());
    public override void Dispose(){
        this.region!.Dispose();
        this.data.Dispose();
    }
    private sealed class User(ParallelTable table):Worker{
        public override void Read(ReadOnlySpan<long> keys){
            foreach(var key in keys){
                table.TryGetValue(key,out var row);
                this.sum+=row.A;
            }
        }
        public override void Write(ReadOnlySpan<long> keys,int turn){
            foreach(var key in keys){
                table[key]=Row.Of(key,turn);
            }
        }
        public override void Dispose()=>table.Dispose();
    }
}
/// <summary>キーと合わせて64バイトの行。</summary>
public record struct Row{
    public long A{get;set;}
    public long B{get;set;}
    public Pad Rest;
    public static Row Of(long key,int turn)=>new(){A=key+turn,B=turn};
}
[InlineArray(40)]public struct Pad{private byte first;}
