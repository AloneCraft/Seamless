using System.Diagnostics;
using Seamless.Database.Query;
using Seamless.Execution;
/// <summary>SQL の文を実行する経路の、並べ替えと集計を測る。</summary>
internal static class SqlQueries{
    private sealed class Catalog(object?[][] rows):ISqlCatalog{
        public long Generation=>1;
        public SqlTable? FindTable(SqlObjectName name)=>new(name,[
            new("Id",SqlType.Int,false,name,0),
            new("City",SqlType.Int,false,name,1),
            new("Name",new("nvarchar",typeof(string),40),false,name,2),
            new("Amount",new("decimal",typeof(decimal),null,12,2),false,name,3),
            new("Score",new("float",typeof(double)),false,name,4),
        ],_=>rows);
    }
    internal static void Run(int count,long memory,int repeats){
        var random=new Random(1);
        var ids=Enumerable.Range(0,count).ToArray();
        random.Shuffle(ids);
        var rows=ids.Select(id=>new object?[]{id,id%(count/20),"customer-"+id%(count/20),id%1000/4m,random.NextDouble()}).ToArray();
        var engine=new SqlQueryEngine(new Catalog(rows));
        (string Name,string Sql)[] all=[
            ("全部を並べ替え","SELECT Id,Amount FROM dbo.Data ORDER BY Score"),
            ("先頭100件だけの並べ替え","SELECT TOP (100) Id,Amount FROM dbo.Data ORDER BY Score"),
            ("1,000件を飛ばして100件","SELECT Id,Amount FROM dbo.Data ORDER BY Score OFFSET 1000 ROWS FETCH NEXT 100 ROWS ONLY"),
            ("数値のキーに20行の合計","SELECT City,SUM(Amount) AS S FROM dbo.Data GROUP BY City"),
            ("文字列のキーに20行の合計・最小・最大・平均","SELECT Name,SUM(Amount) AS S,MIN(Id) AS L,MAX(Id) AS H,AVG(Score) AS A FROM dbo.Data GROUP BY Name"),
            ("1つのキーに1行の合計","SELECT Id,SUM(Amount) AS S FROM dbo.Data GROUP BY Id"),
            ("数値のキーに20行の件数","SELECT City,COUNT(*) AS C FROM dbo.Data GROUP BY City"),
        ];
        var times=all.Select(static _=>new List<double>()).ToArray();
        var disks=new long[all.Length];
        var results=new long[all.Length];
        var order=Enumerable.Range(0,all.Length).ToArray();
        // 最初の1回は準備で、測らない
        for(var turn=0;turn<=repeats;turn++){
            random.Shuffle(order);
            foreach(var i in order){
                GC.Collect();
                GC.WaitForPendingFinalizers();
                var budget=new ResourceBudget(memory,8L<<30);
                var plan=engine.Prepare(all[i].Sql,"Test");
                var start=Stopwatch.GetTimestamp();
                var sum=0L;
                foreach(var row in plan.Execute(options:new(){ParentBudget=budget,MemoryLimitBytes=memory,TemporaryStorageLimitBytes=8L<<30}).Rows){
                    foreach(var value in row){
                        sum=unchecked(sum*31+value!.GetHashCode()%1_000_003);
                    }
                }
                var time=Stopwatch.GetElapsedTime(start).TotalNanoseconds/count;
                // 文字列のハッシュ値は実行ごとに変わるので、結果の確認には使わない
                if(all[i].Sql.Contains("Name",StringComparison.Ordinal)){
                    sum=0;
                }else{
                }
                results[i]=sum;
                if(turn!=0){
                    times[i].Add(time);
                    disks[i]=budget.PeakTemporaryStorageBytes;
                }else{
                }
            }
        }
        Console.WriteLine($"sql rows={count:N0} memory={memory>>20}MB  (1行ナノ秒、中央値 / 最小 / 一時ファイルMB / 結果の確認)");
        for(var i=0;i<all.Length;i++){
            times[i].Sort();
            Console.WriteLine($"{times[i][times[i].Count/2],9:N0} {times[i][0],9:N0} {disks[i]/1048576.0,8:N1}  {results[i],20}  {all[i].Name}");
        }
    }
}
