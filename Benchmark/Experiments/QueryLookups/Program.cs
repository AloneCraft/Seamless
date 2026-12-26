using System.Diagnostics;
using Seamless.Execution;
using static Seamless.Linq.ScopedQueryExtensions;
// 上限のあるクエリの結合・グループ化・重複を除く処理を測る。メモリに収まる場合と、一時ファイルへ溢れる場合を比べる。
// 引数: 行の形(text|number) 件数 メモリの上限(MB) 回数
if(args.Length!=4){
    Console.WriteLine("usage: QueryLookups text|number rows megabytes repeats");
    return 1;
}
var rows=int.Parse(args[1]);
var memory=long.Parse(args[2])<<20;
var repeats=int.Parse(args[3]);
if(args[0]=="text"){
    Run(static i=>"customer-"+Scatter(i).ToString("x16"),static i=>"note about the customer "+i);
}else{
    Run(static i=>(long)(Scatter(i)>>1),static i=>(long)i);
}
return 0;
static ulong Scatter(int i)=>unchecked((ulong)i*0x9E3779B97F4A7C15UL);
void Run<TKey,TValue>(Func<int,TKey> keyOf,Func<int,TValue> valueOf) where TKey:notnull{
    // 後ろの半分は、相手のいないキー
    var keys=new TKey[rows*2];
    var values=new TValue[rows];
    for(var i=0;i<keys.Length;i++){
        keys[i]=keyOf(i);
    }
    for(var i=0;i<rows;i++){
        values[i]=valueOf(i);
    }
    var inner=Enumerable.Range(0,rows).ToArray();
    new Random(1).Shuffle(inner);
    var outer=Enumerable.Range(0,rows*2).ToArray();
    new Random(2).Shuffle(outer);
    outer=outer[..rows];
    var few=inner.Select(i=>keys[i%(rows/20)]).ToArray();
    (string Name,Func<ExecutionScope,long> Do)[] all=[
        ("結合：1つのキーに1行",scope=>{
            var sum=0L;
            foreach(var row in scope.Query(outer).Join(inner,i=>keys[i],i=>keys[i],(left,right)=>(left,values[right]))){
                sum+=row.left;
            }
            return sum;
        }),
        ("検索表：作る",scope=>{
            using var lookup=new Seamless.Linq.PartitionedLookupBuilder<TKey,long>(scope);
            lookup.Build(to=>{
                foreach(var i in inner){
                    to.Add(keys[i],i);
                }
            });
            return lookup.LongCount;
        }),
        ("グループ化：1つのキーに20行",scope=>{
            var sum=0L;
            var at=0;
            foreach(var group in scope.Query(few).GroupBy(static key=>key,_=>values[at++])){
                var count=0;
                foreach(var _ in group){
                    count++;
                }
                sum=sum*31+count;
            }
            return sum;
        }),
        ("グループ化：1つのキーに1行",scope=>{
            var sum=0L;
            foreach(var group in scope.Query(inner).GroupBy(i=>keys[i],i=>values[i])){
                foreach(var _ in group){
                    sum++;
                }
            }
            return sum;
        }),
        ("重複を除く：半分が重複",scope=>{
            var sum=0L;
            foreach(var _ in scope.Query(outer).Select(i=>keys[i%(rows/2)]).Distinct()){
                sum++;
            }
            return sum;
        }),
        ("並べ替え",scope=>{
            var sum=0L;
            foreach(var i in scope.Query(inner).OrderBy(i=>keys[i])){
                sum=unchecked(sum*31+i);
            }
            return sum;
        }),
    ];
    var times=new List<double>[all.Length];
    var disks=new long[all.Length];
    var results=new long[all.Length];
    for(var i=0;i<all.Length;i++){
        times[i]=[];
    }
    var order=Enumerable.Range(0,all.Length).ToArray();
    var random=new Random(3);
    // 最初の1回は準備で、測らない
    for(var turn=0;turn<=repeats;turn++){
        random.Shuffle(order);
        foreach(var i in order){
            GC.Collect();
            GC.WaitForPendingFinalizers();
            using var scope=new ExecutionScope(new(){MemoryLimitBytes=memory,TemporaryStorageLimitBytes=8L<<30});
            var start=Stopwatch.GetTimestamp();
            try{
                results[i]=all[i].Do(scope);
            }catch(ResourceLimitException){
                // この形では、キーの文字列をファイルへ移せない
                results[i]=-1;
            }
            var time=Stopwatch.GetElapsedTime(start).TotalNanoseconds/rows;
            if(turn!=0){
                times[i].Add(time);
                disks[i]=scope.Budget.PeakTemporaryStorageBytes;
            }else{
            }
        }
    }
    Console.WriteLine($"{args[0]} rows={rows:N0} memory={args[2]}MB  (1行ナノ秒、中央値 / 最小 / 一時ファイルMB / 結果の確認)");
    for(var i=0;i<all.Length;i++){
        times[i].Sort();
        Console.WriteLine($"{times[i][times[i].Count/2],9:N0} {times[i][0],9:N0} {disks[i]/1048576.0,8:N1}  {results[i],20}  {all[i].Name}");
    }
}
