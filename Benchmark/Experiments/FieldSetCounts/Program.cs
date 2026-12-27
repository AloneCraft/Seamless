using System.Diagnostics;
using System.Numerics;
using MemoryPack;
using Seamless.Collections;
using Seamless.Collections.Partitioned;
using Seamless.Collections.Tsavorite;
using Seamless.Execution;
using Store=Seamless.Execution.Store;
// 親の行の FieldSet に子の行を入れる場合と、子の行を別の表に置く場合を、同じプロセスで交互に測る。
// 引数: partitioned|tsavorite fixed|text 親1件あたりの子の件数 子の総数 回数 1回の測定の時間(ミリ秒) [保存の大きさを測るフォルダー]
if(args.Length!=6&&args.Length!=7){
    Console.WriteLine("usage: FieldSetCounts partitioned|tsavorite fixed|text count total rounds milliseconds [directory]");
    return 1;
}
var settings=new Settings(args[0],args[1],int.Parse(args[2]),int.Parse(args[3]),int.Parse(args[4]),int.Parse(args[5]));
var directory="";
if(args.Length==7){
    directory=args[6];
}else{
}
switch(settings.Shape){
    case "fixed":
        Run<Line>();
        break;
    case "text":
        Run<TextLine>();
        break;
    default:
        Console.WriteLine("unknown shape "+settings.Shape);
        return 1;
}
return 0;
void Run<TLine>() where TLine:struct,ILine<TLine>{
    if(directory.Length==0){
        using var store=Store.CreateTemporary(new(){MemoryBytes=6L<<30,DiskBytes=8L<<30});
        if(settings.Store=="partitioned"){
            using var parentData=store.CreatePartitioned<int,Parent<TLine>>("parents",settings.Parents);
            using var emptyData=store.CreatePartitioned<int,Parent<TLine>>("empties",settings.Parents);
            using var childData=store.CreatePartitioned<long,TLine>("children",settings.Total);
            using var parents=parentData.Create();
            using var empties=emptyData.Create();
            using var children=childData.Create();
            Measure<TLine,PartitionedTable<int,Parent<TLine>>,PartitionedTable<long,TLine>>(new PartitionedTable<int,Parent<TLine>>(parents),new PartitionedTable<int,Parent<TLine>>(empties),new PartitionedTable<long,TLine>(children));
        }else{
            using var parentData=store.CreateTsavorite<int,Parent<TLine>>("parents",Tuning(settings.Parents),settings.Parents);
            using var emptyData=store.CreateTsavorite<int,Parent<TLine>>("empties",Tuning(settings.Parents),settings.Parents);
            using var childData=store.CreateTsavorite<long,TLine>("children",Tuning(settings.Total),settings.Total);
            using var parents=parentData.Create();
            using var empties=emptyData.Create();
            using var children=childData.Create();
            Measure<TLine,TsavoriteTable<int,Parent<TLine>>,TsavoriteTable<long,TLine>>(new TsavoriteTable<int,Parent<TLine>>(parents),new TsavoriteTable<int,Parent<TLine>>(empties),new TsavoriteTable<long,TLine>(children));
        }
    }else{
        var field=Size<TLine>(Path.Combine(directory,"field"),false);
        var separate=Size<TLine>(Path.Combine(directory,"separate"),true);
        Console.WriteLine($"SIZE\t{settings.Store}\t{settings.Shape}\t{settings.Count}\t{(double)field/settings.Total:F1}\t{(double)separate/settings.Total:F1}");
    }
}
// 索引は、件数の4分の1のバケット(1つ64バイト)。ログは溢れない大きさにする。4,096件の行も1ページに入る大きさにする。
TsavoriteTuning Tuning(int entries)=>new(){IndexSize=(long)BitOperations.RoundUpToPowerOf2((uint)Math.Max(1,entries/4))*64,PageSize=1<<22,SegmentSize=1<<28,LogMemorySize=1<<29};
// 同じ中身を保存して、保存先のフォルダーの大きさを返す
long Size<TLine>(string path,bool separate) where TLine:struct,ILine<TLine>{
    var parentName="parents";
    using(var store=Store.Open(path,new(){MemoryBytes=6L<<30,DiskBytes=8L<<30})){
        if(settings.Store=="partitioned"){
            using var parentData=store.CreatePartitioned<int,Parent<TLine>>(parentName,settings.Parents);
            using var parents=parentData.Create();
            if(separate){
                using var childData=store.CreatePartitioned<long,TLine>("children",settings.Total);
                using var children=childData.Create();
                FillSeparate<TLine,PartitionedTable<int,Parent<TLine>>,PartitionedTable<long,TLine>>(new PartitionedTable<int,Parent<TLine>>(parents),new PartitionedTable<long,TLine>(children));
                store.Save();
            }else{
                FillField<TLine,PartitionedTable<int,Parent<TLine>>>(new(parents));
                store.Save();
            }
        }else{
            using var parentData=store.CreateTsavorite<int,Parent<TLine>>(parentName,Tuning(settings.Parents),settings.Parents);
            using var parents=parentData.Create();
            if(separate){
                using var childData=store.CreateTsavorite<long,TLine>("children",Tuning(settings.Total),settings.Total);
                using var children=childData.Create();
                FillSeparate<TLine,TsavoriteTable<int,Parent<TLine>>,TsavoriteTable<long,TLine>>(new TsavoriteTable<int,Parent<TLine>>(parents),new TsavoriteTable<long,TLine>(children));
                store.Save();
            }else{
                FillField<TLine,TsavoriteTable<int,Parent<TLine>>>(new(parents));
                store.Save();
            }
        }
    }
    var bytes=new DirectoryInfo(path).EnumerateFiles("*",SearchOption.AllDirectories).Sum(static f=>f.Length);
    Directory.Delete(path,true);
    return bytes;
}
Parent<TLine> NewParent<TLine>(int key,FieldSet<int,TLine> lines) where TLine:struct,ILine<TLine> =>new(key,settings.Count,"customer-"+key,lines);
void FillField<TLine,TParents>(TParents parents) where TLine:struct,ILine<TLine> where TParents:struct,ITable<int,Parent<TLine>>{
    var lines=new TLine[settings.Count];
    for(var p=0;p<settings.Parents;p++){
        for(var i=0;i<lines.Length;i++){
            lines[i]=TLine.Make(i,p+i);
        }
        parents.Add(p,NewParent<TLine>(p,[..lines]));
    }
}
void FillSeparate<TLine,TParents,TChildren>(TParents empties,TChildren children) where TLine:struct,ILine<TLine> where TParents:struct,ITable<int,Parent<TLine>> where TChildren:struct,ITable<long,TLine>{
    for(var p=0;p<settings.Parents;p++){
        empties.Add(p,NewParent<TLine>(p,default));
        for(var i=0;i<settings.Count;i++){
            children.Add(ChildKey(p,i),TLine.Make(i,p+i));
        }
    }
}
static long ChildKey(int parent,int item)=>(long)parent<<32|(uint)item;
void Measure<TLine,TParents,TChildren>(TParents parents,TParents empties,TChildren children) where TLine:struct,ILine<TLine> where TParents:struct,ITable<int,Parent<TLine>> where TChildren:struct,ITable<long,TLine>{
    var load=Load();
    FillField<TLine,TParents>(parents);
    FillSeparate<TLine,TParents,TChildren>(empties,children);
    var count=settings.Count;
    var random=new Random(1);
    var chosen=new (int Parent,int Item)[1<<16];
    for(var i=0;i<chosen.Length;i++){
        chosen[i]=(random.Next(settings.Parents),random.Next(count));
    }
    // 1件の追加は、違う親に1件ずつ足してから、測らずに元へ戻す。毎回次の親へ進み、同じ親ばかりがキャッシュに残らないようにする
    var order=Enumerable.Range(0,settings.Parents).ToArray();
    random.Shuffle(order);
    var originals=new Parent<TLine>[order.Length];
    for(var i=0;i<order.Length;i++){
        parents.TryGet(order[i],out originals[i]);
    }
    var batch=Math.Min(order.Length,1024);
    var offset=0;
    int Slot(int i)=>(offset+i)%order.Length;
    var sum=0L;
    var at=0;
    var turn=0;
    var keys=new long[count];
    var values=new TLine[count];
    var found=new bool[count];
    (int Parent,int Item) Next()=>chosen[at++&(chosen.Length-1)];
    var cases=new List<Case>{
        new("read","field",1,()=>{
            parents.TryGet(Next().Parent,out var parent);
            foreach(var line in parent.Lines){
                sum+=line.Value;
            }
        }),
        new("read","separate",1,()=>{
            var p=Next().Parent;
            empties.TryGet(p,out var parent);
            for(var i=0;i<parent.Count;i++){
                children.TryGet(ChildKey(p,i),out var line);
                sum+=line.Value;
            }
        }),
        new("find","field",1,()=>{
            var (p,item)=Next();
            parents.TryGet(p,out var parent);
            parent.Lines.TryGetValue(item,out var line);
            sum+=line.Value;
        }),
        new("find","separate",1,()=>{
            var (p,item)=Next();
            children.TryGet(ChildKey(p,item),out var line);
            sum+=line.Value;
        }),
        new("change","field",1,()=>{
            var (p,item)=Next();
            parents.TryGet(p,out var parent);
            parents.Set(p,parent with{Lines=parent.Lines.Replace(TLine.Make(item,++turn))});
        }),
        new("change","separate",1,()=>{
            var (p,item)=Next();
            children.Set(ChildKey(p,item),TLine.Make(item,++turn));
        })
    };
    if(children.HasBatch){
        cases.Add(new("read","batch",1,()=>{
            var p=Next().Parent;
            empties.TryGet(p,out var parent);
            for(var i=0;i<parent.Count;i++){
                keys[i]=ChildKey(p,i);
            }
            children.TryGetMany(keys,values,found);
            foreach(var line in values){
                sum+=line.Value;
            }
        }));
    }else{
    }
    cases.Add(new("scan","field",settings.Total,()=>sum+=parents.Sum<ParentLines<TLine>>()));
    cases.Add(new("scan","separate",settings.Total,()=>sum+=children.Sum<ChildValue<TLine>>()));
    cases.Add(new("parents","field",settings.Parents,()=>sum+=parents.Sum<ParentOnly<TLine>>()));
    cases.Add(new("parents","separate",settings.Parents,()=>sum+=empties.Sum<ParentOnly<TLine>>()));
    var adds=new (string Way,Action<int> Add,Action<int> Restore)[]{
        ("field",i=>{
            var p=order[Slot(i)];
            parents.TryGet(p,out var parent);
            parents.Set(p,parent with{Lines=parent.Lines.Add(TLine.Make(count,i))});
        },i=>parents.Set(order[Slot(i)],originals[Slot(i)])),
        ("separate",i=>children.Add(ChildKey(order[Slot(i)],count),TLine.Make(count,i)),i=>children.Remove(ChildKey(order[Slot(i)],count)))
    };
    var results=new System.Collections.Generic.Dictionary<(string,string),List<double>>();
    var allocated=new System.Collections.Generic.Dictionary<(string,string),List<double>>();
    void Record(string operation,string way,double nanoseconds,double bytes){
        if(!results.TryGetValue((operation,way),out var list)){
            results[(operation,way)]=list=[];
            allocated[(operation,way)]=[];
        }else{
        }
        list.Add(nanoseconds);
        allocated[(operation,way)].Add(bytes);
    }
    var limit=(long)(settings.Milliseconds*Stopwatch.Frequency/1000.0);
    // 最初の1回は慣らしで、捨てる
    for(var round=0;round<=settings.Rounds;round++){
        // 同じ処理の方法どうしは続けて測り、その中の順番は毎回混ぜる
        foreach(var group in cases.GroupBy(static c=>c.Operation)){
            var shuffled=group.ToArray();
            random.Shuffle(shuffled);
            foreach(var one in shuffled){
                GC.Collect();
                var operations=0L;
                var bytes=GC.GetAllocatedBytesForCurrentThread();
                var start=Stopwatch.GetTimestamp();
                var elapsed=0L;
                do{
                    one.Run();
                    operations++;
                    elapsed=Stopwatch.GetTimestamp()-start;
                }while(elapsed<limit);
                bytes=GC.GetAllocatedBytesForCurrentThread()-bytes;
                if(round!=0){
                    Record(one.Operation,one.Way,elapsed*1e9/Stopwatch.Frequency/(operations*one.Units),(double)bytes/(operations*one.Units));
                }else{
                }
            }
        }
        random.Shuffle(adds);
        foreach(var (way,add,restore) in adds){
            GC.Collect();
            var operations=0L;
            var elapsed=0L;
            var bytes=0L;
            var whole=Stopwatch.GetTimestamp();
            // 戻す時間は測らない。全体では指定の時間の4倍で打ち切る
            do{
                var before=GC.GetAllocatedBytesForCurrentThread();
                var start=Stopwatch.GetTimestamp();
                for(var i=0;i<batch;i++){
                    add(i);
                }
                elapsed+=Stopwatch.GetTimestamp()-start;
                bytes+=GC.GetAllocatedBytesForCurrentThread()-before;
                operations+=batch;
                for(var i=0;i<batch;i++){
                    restore(i);
                }
                offset=Slot(batch);
            }while(elapsed<limit&&Stopwatch.GetTimestamp()-whole<limit*4);
            if(round!=0){
                Record("add",way,elapsed*1e9/Stopwatch.Frequency/operations,(double)bytes/operations);
            }else{
            }
        }
    }
    // 追加を戻した後の子の件数が、2つの方法で同じかを確かめる。変更した回数は方法ごとに違うので、値は比べない
    if(parents.Sum<ParentLineCount<TLine>>()!=settings.Parents*(long)count||children.Sum<One<TLine>>()!=settings.Parents*(long)count){
        throw new InvalidOperationException("The two forms hold different rows.");
    }else{
    }
    Console.WriteLine($"# {settings.Store} {settings.Shape} count {count} parents {settings.Parents} load {load} -> {Load()} checksum {sum&1} written {Written()}");
    foreach(var ((operation,way),list) in results){
        if(way=="field"){
            continue;
        }
        var field=results[(operation,"field")];
        var ratios=field.Zip(list,static (a,b)=>a/b).ToArray();
        Console.WriteLine($"RESULT\t{settings.Store}\t{settings.Shape}\t{count}\t{operation}\t{way}\t{Median(field):F1}\t{field.Min():F1}\t{field.Max():F1}\t{Median(list):F1}\t{list.Min():F1}\t{list.Max():F1}\t{Median(ratios):F3}\t{ratios.Min():F3}\t{ratios.Max():F3}\t{Median(allocated[(operation,"field")]):F1}\t{Median(allocated[(operation,way)]):F1}");
    }
    // ログがファイルに溢れていないかを見るための、このプロセスがディスクへ書いた量
    static string Written(){
        if(OperatingSystem.IsLinux()){
            return File.ReadLines("/proc/self/io").First(static l=>l.StartsWith("write_bytes",StringComparison.Ordinal));
        }else{
            return "?";
        }
    }
    static string Load(){
        if(OperatingSystem.IsLinux()){
            return File.ReadAllText("/proc/loadavg").Trim();
        }else{
            return "?";
        }
    }
    static double Median(IEnumerable<double> values){
        var sorted=values.Order().ToArray();
        return (sorted[(sorted.Length-1)/2]+sorted[sorted.Length/2])/2;
    }
}
internal sealed record Settings(string Store,string Shape,int Count,int Total,int Rounds,int Milliseconds){
    public int Parents{get=>this.Total/this.Count;}
}
internal sealed record Case(string Operation,string Way,int Units,Action Run);
public interface ILine<TSelf>:IRecord<int> where TSelf:ILine<TSelf>{
    static abstract TSelf Make(int item,int amount);
    int Value{get;}
}
public readonly record struct Line(int Item,int Amount):ILine<Line>{
    public int Key{get=>this.Item;init=>this.Item=value;}
    public int Value{get=>this.Amount;}
    public static Line Make(int item,int amount)=>new(item,amount);
}
[MemoryPackable]public readonly partial record struct TextLine(int Item,string Name,int Amount):ILine<TextLine>{
    public int Key{get=>this.Item;init=>this.Item=value;}
    public int Value{get=>this.Amount;}
    public static TextLine Make(int item,int amount)=>new(item,"商品-0123456789-abcd",amount);
}
[MemoryPackable]public readonly partial record struct Parent<TLine>(int Key,int Count,string Customer,FieldSet<int,TLine> Lines) where TLine:struct,ILine<TLine>;
public interface ISummed<TValue>{
    static abstract long Sum(TValue value);
}
internal struct ParentLines<TLine>:ISummed<Parent<TLine>> where TLine:struct,ILine<TLine>{
    public static long Sum(Parent<TLine> value){
        var sum=0L;
        foreach(var line in value.Lines){
            sum+=line.Value;
        }
        return sum;
    }
}
internal struct ParentLineCount<TLine>:ISummed<Parent<TLine>> where TLine:struct,ILine<TLine>{
    public static long Sum(Parent<TLine> value)=>value.Lines.Count;
}
internal struct One<TValue>:ISummed<TValue>{
    public static long Sum(TValue value)=>1;
}
internal struct ParentOnly<TLine>:ISummed<Parent<TLine>> where TLine:struct,ILine<TLine>{
    public static long Sum(Parent<TLine> value)=>value.Count;
}
internal struct ChildValue<TLine>:ISummed<TLine> where TLine:struct,ILine<TLine>{
    public static long Sum(TLine value)=>value.Value;
}
public interface ITable<TKey,TValue>{
    bool TryGet(TKey key,out TValue value);
    void Set(TKey key,TValue value);
    void Add(TKey key,TValue value);
    void Remove(TKey key);
    bool HasBatch{get;}
    void TryGetMany(TKey[] keys,TValue[] values,bool[] found);
    long Sum<TSummed>() where TSummed:ISummed<TValue>;
}
internal readonly struct PartitionedTable<TKey,TValue>(Seamless.Collections.Partitioned.Dictionary<TKey,TValue> table):ITable<TKey,TValue>{
    public bool TryGet(TKey key,out TValue value)=>table.TryGetValue(key,out value!);
    public void Set(TKey key,TValue value)=>table[key]=value;
    public void Add(TKey key,TValue value)=>table.Add(key,value);
    public void Remove(TKey key)=>table.Remove(key);
    public bool HasBatch{get=>true;}
    public void TryGetMany(TKey[] keys,TValue[] values,bool[] found)=>table.TryGetValues(keys,values,found);
    public long Sum<TSummed>() where TSummed:ISummed<TValue>{
        var sum=0L;
        foreach(var pair in table){
            sum+=TSummed.Sum(pair.Value);
        }
        return sum;
    }
}
internal readonly struct TsavoriteTable<TKey,TValue>(Seamless.Collections.Tsavorite.IDictionary<TKey,TValue> table):ITable<TKey,TValue>{
    public bool TryGet(TKey key,out TValue value)=>table.TryGetValue(key,out value!);
    public void Set(TKey key,TValue value)=>table[key]=value;
    public void Add(TKey key,TValue value)=>table.Add(key,value);
    public void Remove(TKey key)=>table.Remove(key);
    public bool HasBatch{get=>false;}
    public void TryGetMany(TKey[] keys,TValue[] values,bool[] found)=>throw new NotSupportedException();
    public long Sum<TSummed>() where TSummed:ISummed<TValue>{
        var sum=0L;
        foreach(var pair in table){
            sum+=TSummed.Sum(pair.Value);
        }
        return sum;
    }
}
