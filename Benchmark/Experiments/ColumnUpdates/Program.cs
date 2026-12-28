using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using MemoryPack;
using Seamless.Collections.Partitioned;
using Seamless.Execution;
// 列だけの更新を、前の行を丸ごと残す場合と、行を読んで丸ごと書き直す場合と、交互に測る。
// 引数: fixed48|fixed64|fixed96|fixed128|fixed256|fixed512|text 件数 更新する列の数(1/4) 文字列の長さ 上限のメモリMB(0なら溢れない)
// 上限のメモリがあるときは、読み取りを開いたまま、上限で例外になるまでに更新できた行の割合も出す
if(args.Length<5){
    Console.WriteLine("usage: ColumnUpdates fixed48|fixed64|fixed96|fixed128|fixed256|fixed512|text rows columns(1|4|note) textLength memoryMB");
    return 1;
}
var rows=int.Parse(args[1]);
var length=int.Parse(args[3]);
var memory=long.Parse(args[4])<<20;
switch(args[0]){
    case "fixed48":Fixed<Pad8>();break;
    case "fixed64":Fixed<Pad24>();break;
    case "fixed96":Fixed<Pad56>();break;
    case "fixed128":Fixed<Pad88>();break;
    case "fixed256":Fixed<Pad216>();break;
    case "fixed512":Fixed<Pad472>();break;
    default:Text();break;
}
return 0;
void Fixed<TPad>() where TPad:struct{
    Func<ColumnSet<Numbers<TPad>>> columns=static ()=>Seamless.Collections.Partitioned.Dictionary<long,Numbers<TPad>>.Columns(static n=>n.A);
    Func<Numbers<TPad>,Numbers<TPad>,Numbers<TPad>> apply=static (old,next)=>old with{A=next.A};
    if(args[2]!="1"){
        columns=static ()=>Seamless.Collections.Partitioned.Dictionary<long,Numbers<TPad>>.Columns(static n=>n.A,static n=>n.B,static n=>n.C,static n=>n.D);
        apply=static (old,next)=>old with{A=next.A,B=next.B,C=next.C,D=next.D};
    }
    Measure(static (i,turn)=>new Numbers<TPad>{A=i+turn,B=i*2L+turn,C=turn,D=-i},columns,apply);
}
void Text(){
    var texts=Enumerable.Range(0,64).Select(i=>new string((char)('a'+i%26),Math.Max(1,length*(48+i)/80))).ToArray();
    Func<ColumnSet<Customer>> columns=static ()=>Seamless.Collections.Partitioned.Dictionary<long,Customer>.Columns(static c=>c.Balance);
    Func<Customer,Customer,Customer> apply=static (old,next)=>old with{Balance=next.Balance};
    if(args[2]=="4"){
        columns=static ()=>Seamless.Collections.Partitioned.Dictionary<long,Customer>.Columns(static c=>c.Balance,static c=>c.Updated,static c=>c.Rank,static c=>c.Kind);
        apply=static (old,next)=>old with{Balance=next.Balance,Updated=next.Updated,Rank=next.Rank,Kind=next.Kind};
    }else if(args[2]=="note"){
        columns=static ()=>Seamless.Collections.Partitioned.Dictionary<long,Customer>.Columns(static c=>c.Note);
        apply=static (old,next)=>old with{Note=next.Note};
    }
    Measure((i,turn)=>new Customer(i,texts[i%64],texts[(i+7)%64],texts[(i+turn*5)%64],i+turn,turn,i%7),columns,apply);
}
void Measure<TValue>(Func<int,int,TValue> value,Func<ColumnSet<TValue>> create,Func<TValue,TValue,TValue> apply){
    // 0: 列だけ残す 1: 前の行を丸ごと残す 2: 読んで丸ごと書き直す
    int[] ways=[0,1,2];
    var results=new List<double[]>[3];
    for(var i=0;i<3;i++){
        results[i]=[];
    }
    var random=new Random(5);
    for(var turn=0;turn<6;turn++){
        random.Shuffle(ways);
        foreach(var way in ways){
            var result=Once(way,value,create,apply,turn);
            if(turn!=0){
                results[way].Add(result);
            }
        }
    }
    string[] names=["columns","keep-row","rewrite"];
    foreach(var way in ways.Order()){
        var medians=Enumerable.Range(0,8).Select(at=>results[way].Select(r=>r[at]).Order().ElementAt(results[way].Count/2)).ToArray();
        Console.WriteLine($"{args[0],-8} rows {rows} cols {args[2],-4} text {length,4} mem {args[4],3} {names[way],-8}: add {medians[0],6:F0} | update {medians[1],6:F0} | reader: first {medians[2],6:F0} again {medians[3],6:F0} kept {medians[4],6:F0} B/row, read old {medians[5],6:F0} | updated {medians[7],4:F0}% | get {medians[6],6:F0} ns");
    }
}
double[] Once<TValue>(int way,Func<int,int,TValue> value,Func<ColumnSet<TValue>> create,Func<TValue,TValue,TValue> apply,int seed){
    var limit=8L<<30;
    if(memory!=0){
        limit=memory;
    }
    using var store=Store.CreateTemporary(new(){MemoryBytes=limit,DiskBytes=8L<<30});
    using var data=store.CreatePartitioned<long,TValue>("table",rows);
    using var table=data.Create();
    ColumnSet<TValue>? columns=null;
    if(way!=2){
        columns=create();
        // 製品の決め方によらず、両方を測る
        typeof(ColumnSet<TValue>).GetProperty("KeepsWholeRow",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(columns,way==1);
    }
    var order=new int[rows];
    for(var i=0;i<rows;i++){
        order[i]=i;
    }
    new Random(seed).Shuffle(order);
    // 値を作る時間を入れないように、先に作っておく
    var values=new TValue[4096];
    var result=new double[8];
    var start=Stopwatch.GetTimestamp();
    for(var i=0;i<rows;i++){
        table[i]=value(i,0);
    }
    result[0]=Nanoseconds(start);
    Update(1);
    result[1]=Update(2);
    var before=store.Budget.MemoryBytes+store.Budget.TemporaryStorageBytes;
    var reader=table.GetEnumerator();
    var updated=0;
    try{
        result[2]=Update(3);
    }catch(ResourceLimitException){
        reader.Dispose();
        result[7]=100.0*updated/rows;
        return result;
    }
    result[7]=100;
    result[4]=(double)(store.Budget.MemoryBytes+store.Budget.TemporaryStorageBytes-before)/rows;
    try{
        result[3]=Update(4);
    }catch(ResourceLimitException){
        reader.Dispose();
        return result;
    }
    start=Stopwatch.GetTimestamp();
    var seen=0;
    while(reader.MoveNext()){
        seen++;
    }
    result[5]=Nanoseconds(start);
    if(seen!=rows){
        throw new InvalidOperationException("The reader lost rows.");
    }
    start=Stopwatch.GetTimestamp();
    foreach(var i in order){
        table.TryGetValue(i,out _);
    }
    result[6]=Nanoseconds(start);
    return result;
    double Nanoseconds(long from)=>(Stopwatch.GetTimestamp()-from)*1e9/Stopwatch.Frequency/rows;
    double Update(int turn){
        for(var i=0;i<values.Length;i++){
            values[i]=value(i,turn);
        }
        updated=0;
        var from=Stopwatch.GetTimestamp();
        if(columns is null){
            foreach(var i in order){
                table.TryGetValue(i,out var old);
                table[i]=apply(old!,values[i&4095]);
                updated++;
            }
        }else{
            foreach(var i in order){
                table.Update(i,values[i&4095],columns);
                updated++;
            }
        }
        return Nanoseconds(from);
    }
}
public record struct Numbers<TPad>{
    public long A{get;set;}
    public long B{get;set;}
    public long C{get;set;}
    public long D{get;set;}
    public TPad Pad;
}
[InlineArray(8)]public struct Pad8{private byte first;}
[InlineArray(24)]public struct Pad24{private byte first;}
[InlineArray(56)]public struct Pad56{private byte first;}
[InlineArray(88)]public struct Pad88{private byte first;}
[InlineArray(216)]public struct Pad216{private byte first;}
[InlineArray(472)]public struct Pad472{private byte first;}
[MemoryPackable]public readonly partial record struct Customer(int Rank,string Name,string Address,string Note,decimal Balance,long Updated,int Kind);
