using System.Diagnostics;
using System.Text.Json;
using Seamless.Database;
using Seamless.Transactions.Collections;
using HistoryStore=Seamless.Collections.Partitioned.HistoryStore;
using KeptOnUpdate=Seamless.Collections.Partitioned.KeptOnUpdate;
namespace UpdatedRows;

/// <summary>DB の取引として更新を確定し、確定の時間と、読み取りを比べる。</summary>
internal static class DatabaseMeasure{
    internal static Task Run(string root,string shape,DatabaseStorageMode storage,int rounds)=>shape switch{
        "text40"=>Run(root,shape,storage,rounds,20000,static id=>Shapes.MakeText(id,40),static tx=>tx.Texts,Pick(Shapes.TextChanges)),
        "text1000"=>Run(root,shape,storage,rounds,4000,static id=>Shapes.MakeText(id,1000),static tx=>tx.Texts,Pick(Shapes.TextChanges)),
        "wide"=>Run(root,shape,storage,rounds,8000,Shapes.MakeWide,static tx=>tx.Wides,Pick(Shapes.WideChanges)),
        "short"=>Run(root,shape,storage,rounds,20000,Shapes.MakeShort,static tx=>tx.Shorts,Pick(Shapes.ShortChanges)),
        _=>throw new ArgumentException(shape)
    };
    private static (Change<T>,int)[] Pick<T>(Change<T>[] changes)=>changes.Where(static change=>change.Name is "固定長1列" or "文字列・伸びる" or "全部の列").Select(static change=>(change,1)).Prepend((changes[0],10)).ToArray();
    private static async Task Run<T>(string root,string shape,DatabaseStorageMode storage,int rounds,int count,Func<int,T> make,Func<Database.TypedTransaction,Table<int,T>> table,(Change<T> Change,int Repeat)[] cells)where T:struct,global::Seamless.Collections.IRecord<int>{
        var random=new Random(23);
        var row=RowColumns.Default<T>();
        var columns=cells.ToDictionary(static cell=>cell,cell=>new UpdatedColumns(row,cell.Change.Columns));
        for(var round=0;round<=rounds;round++){
            foreach(var cell in cells.OrderBy(_=>random.Next())){
                foreach(var (name,kept,passes) in Modes.Database.OrderBy(_=>random.Next())){
                    HistoryStore.Saving=kept;
                    var result=await Trial(root,storage,count,make,table,cell.Change,cell.Repeat,passes?columns[cell]:null);
                    if(round!=0){Console.WriteLine(JsonSerializer.Serialize(new{shape,storage=storage.ToString(),change=cell.Change.Name,repeat=cell.Repeat,mode=name,round,result},Modes.Json));}
                }
            }
        }
    }
    private static async Task<Dictionary<string,double>> Trial<T>(string root,DatabaseStorageMode storage,int count,Func<int,T> make,Func<Database.TypedTransaction,Table<int,T>> table,Change<T> change,int repeat,UpdatedColumns? columns)where T:struct,global::Seamless.Collections.IRecord<int>{
        Setup.Reset(root);
        var result=new Dictionary<string,double>();
        var rows=Enumerable.Range(0,count).Select(make).ToArray();
        const int singles=200;
        using(var db=new Database(Setup.Options(root,storage))){
            foreach(var part in rows.Chunk(1000)){
                await using var tx=await db.BeginTransactionAsync();
                table(tx).InsertRange(part);
                await tx.CommitAsync();
            }
            await db.CheckpointTransactionsAsync();
            // この読み手がいる間、前の版は捨てられない
            await using var reader=await Task.Run(async()=>await db.BeginReadOnlyTransactionAsync());
            _=table(reader).Count();
            Modes.Collect();
            var memory=db.ResourceUsage.MemoryBytes;
            HistoryStore.KeptBytes=0;
            // 1件ずつの確定
            var pause=GC.GetTotalPauseDuration();
            var times=new List<double>();
            var parts=new List<double>();
            for(var turn=0;turn<repeat;turn++){
                for(var id=0;id<singles/repeat;id++){
                    var (stage,commit)=await Update([id],turn+2);
                    times.Add(stage+commit);
                    parts.Add(commit);
                }
            }
            result["single.gc"]=(GC.GetTotalPauseDuration()-pause).TotalMilliseconds;
            times.Sort();
            parts.Sort();
            result["single.p50"]=times[singles/2];
            result["single.p99"]=times[(int)(singles*.99)];
            result["single.commit.p50"]=parts[singles/2];
            // まとめての確定。1つの取引で1000件
            pause=GC.GetTotalPauseDuration();
            var allocated=GC.GetTotalAllocatedBytes(true);
            var stages=0.0;
            var commits=new List<double>();
            var updates=0;
            for(var turn=0;turn<repeat;turn++){
                foreach(var part in Enumerable.Range(singles,(count-singles)/repeat).Chunk(1000)){
                    var (stage,commit)=await Update(part,turn+2);
                    stages+=stage;
                    commits.Add(commit*1000/part.Length);
                    updates+=part.Length;
                }
            }
            result["bulk.gc"]=(GC.GetTotalPauseDuration()-pause).TotalMilliseconds;
            result["bulk.allocated"]=(double)(GC.GetTotalAllocatedBytes(true)-allocated)/updates;
            result["bulk.stage"]=stages*1000/updates;
            commits.Sort();
            result["bulk.commit"]=commits[commits.Count/2];
            result["bulk.commit.max"]=commits[^1];
            Modes.Collect();
            result["memory"]=(double)(db.ResourceUsage.MemoryBytes-memory)/(updates+singles);
            result["kept"]=(double)HistoryStore.KeptBytes/(updates+singles);
            var old=table(reader);
            var number=0;
            foreach(var row in old){
                if(!row.Equals(make(((global::Seamless.Collections.IRecord<int>)row).Key))){throw new InvalidDataException("古い時点の行が違う");}
                number++;
            }
            if(number!=count){throw new InvalidDataException("古い時点の件数が違う");}
            Modes.Collect();
            Read("old",old);
            await using var current=await db.BeginReadOnlyTransactionAsync();
            foreach(var row in table(current)){
                if(!row.Equals(rows[((global::Seamless.Collections.IRecord<int>)row).Key])){throw new InvalidDataException("今の時点の行が違う");}
            }
            Read("current",table(current));
            async Task<(double Stage,double Commit)> Update(int[] ids,int version){
                foreach(var id in ids){rows[id]=change.Next(rows[id],version);}
                var begin=Stopwatch.GetTimestamp();
                await using var tx=await db.BeginTransactionAsync();
                var target=(TransactionCollection<int,T>)table(tx);
                T Next(T row)=>rows[((global::Seamless.Collections.IRecord<int>)row).Key];
                var changed=columns is null?target.UpdateRange(ids,Next):target.UpdateRange(ids,Next,columns);
                if(changed!=ids.Length){throw new InvalidDataException("更新した件数が違う");}
                var staged=Stopwatch.GetTimestamp();
                await tx.CommitAsync();
                return(Stopwatch.GetElapsedTime(begin,staged).TotalMilliseconds,Stopwatch.GetElapsedTime(staged).TotalMilliseconds);
            }
        }
        Directory.Delete(root,true);
        return result;
        void Read(string when,Table<int,T> source){
            var scans=new List<double>();
            for(var turn=0;turn<5;turn++){
                var begin=Stopwatch.GetTimestamp();
                var number=0;
                foreach(var row in source){number++;}
                scans.Add(Stopwatch.GetElapsedTime(begin).TotalMilliseconds);
                if(number!=count){throw new InvalidDataException();}
            }
            scans.Sort();
            result["scan."+when]=scans[2];
            // 更新した行だけを1件ずつ読む
            var limit=singles/repeat;
            var picks=new Random(5);
            var start=Stopwatch.GetTimestamp();
            for(var turn=0;turn<2000;turn++){
                if(!source.TryGetValue(picks.Next(limit),out _)){throw new InvalidDataException();}
            }
            result["point."+when]=Stopwatch.GetElapsedTime(start).TotalMicroseconds/2000;
        }
    }
}
