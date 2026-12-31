using System.Diagnostics;
using Seamless.Collections.Partitioned;
using Seamless.Execution;
using Store=Seamless.Execution.Store;
namespace WritePath;
internal static partial class Program{
    private struct Total:IHistoryStrategy<Total>{
        internal long Rows,Sum;
        public static bool Invoke(ref Total self,ReadOnlySpan<byte> key,ReadOnlySpan<byte> row,long version,bool deleted){
            if(!deleted){
                self.Rows++;
                self.Sum+=row[0];
            }else{
            }
            return true;
        }
    }
    private static Total Scan(HistoryStore history,long version){
        var total=default(Total);
        history.IterateRecords(ref total,version);
        return total;
    }
    /// <summary>版付きの保存だけで、削除の2つの形を比べる。行の大きさを変え、消した直後の読み取りと片付けも測る。</summary>
    private static void Deletes(string root,int rounds,int rows,int count,int[] sizes,bool memory){
        string[] sides=["変更前","版付き1"];
        foreach(var size in sizes){
            var stores=new Store[2];
            var histories=new HistoryStore[2];
            for(var i=0;i<2;i++){
                if(memory){
                    stores[i]=Store.CreateMemory(new(){MemoryBytes=1536L<<20,DiskBytes=0});
                }else{
                    stores[i]=Store.Open(Path.Combine(root,size+"-"+i));
                }
                Trial.NumbersDeletions=i==1;
                histories[i]=stores[i].CreatePartitionedHistory("rows","trial");
                for(var id=0;id<rows;id++){histories[i].AppendCommittedVersion(BitConverter.GetBytes(id),Payload(id,size),1,false);}
            }
            Trial.NumbersDeletions=false;
            var costs=new System.Collections.Generic.Dictionary<(int,int),List<(double Time,double Allocated)>>();
            var held=new List<double>[]{[],[]};
            var random=new Random(42);
            var version=1L;
            string[] operations=["消す前の全件読み","削除","削除前の時点の全件読み","削除後の全件読み","削除後に残った行を1件読む","片付け","もう一度追加"];
            for(var round=-3;round<rounds;round++){
                var chosen=Enumerable.Range(0,rows).ToArray();
                random.Shuffle(chosen);
                var gone=chosen[..count].Select(BitConverter.GetBytes).ToArray();
                var kept=chosen[count..Math.Min(rows,count*2)].Select(BitConverter.GetBytes).ToArray();
                var all=Enumerable.Range(0,rows).Sum(static id=>(long)(byte)id);
                var lost=chosen[..count].Sum(static id=>(long)(byte)id);
                for(var operation=0;operation<operations.Length;operation++){
                    for(var n=0;n<2;n++){
                        var i=(n+round+3)%2;
                        var history=histories[i];
                        var seen=default(Total);
                        var memoryBefore=stores[i].Budget.MemoryBytes;
                        GC.Collect();
                        var allocated=GC.GetAllocatedBytesForCurrentThread();
                        var began=Stopwatch.GetTimestamp();
                        switch(operation){
                            case 0:case 2:seen=Scan(history,version);break;
                            case 1:foreach(var key in gone){history.AppendCommittedVersion(key,[],version+1,true);}break;
                            case 3:seen=Scan(history,version+1);break;
                            case 4:foreach(var key in kept){if(history.ReadVisibleRecord(key,version+1) is not{Deleted:false}){throw new InvalidDataException("残した行がありません。");}}break;
                            case 5:history.Reclaim();break;
                            default:foreach(var key in gone){history.AppendCommittedVersion(key,Payload(BitConverter.ToInt32(key),size),version+2,false);}break;
                        }
                        var time=Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                        allocated=GC.GetAllocatedBytesForCurrentThread()-allocated;
                        if(operation is 0 or 2&&(seen.Rows!=rows||seen.Sum!=all)||operation==3&&(seen.Rows!=rows-count||seen.Sum!=all-lost)){
                            throw new InvalidDataException($"{sides[i]} {operations[operation]}: 件数か中身が違います。{seen.Rows}");
                        }else{
                        }
                        if(operation==1){
                            foreach(var key in gone){if(history.ReadRecord(key) is not{Deleted:true}){throw new InvalidDataException("消した行が残っています。");}}
                            if(round>=0){held[i].Add((stores[i].Budget.MemoryBytes-memoryBefore)/1024.0);}
                        }else{
                        }
                        if(round>=0){
                            if(!costs.TryGetValue((operation,i),out var list)){costs.Add((operation,i),list=[]);}
                            list.Add((time,allocated/1024.0));
                        }else{
                        }
                    }
                }
                version+=2;
            }
            foreach(var ((operation,i),list) in costs.OrderBy(static pair=>pair.Key.Item1).ThenBy(static pair=>pair.Key.Item2)){
                var per=count;
                if(operation is 0 or 2 or 3){per=rows;}
                var times=list.Select(cost=>cost.Time*1000/per).ToArray();
                Console.WriteLine($"{size}B\t{operations[operation]}\t{sides[i]}\t{Metrics.Middle(times):F3} µs/件 ({times.Min():F3}〜{times.Max():F3})\t確保 {Metrics.Middle(list.Select(cost=>cost.Allocated*1024/per)):F0} B/件");
            }
            for(var i=0;i<2;i++){Console.WriteLine($"{size}B\t削除で増えた使用メモリ\t{sides[i]}\t{Metrics.Middle(held[i]):F0} KB ({held[i].Min():F0}〜{held[i].Max():F0})");}
            for(var i=0;i<2;i++){stores[i].Dispose();}
        }
        Console.WriteLine("# 件数と中身は、期待した値と一致");
        static byte[] Payload(int id,int size){
            var row=new byte[size];
            row[0]=(byte)id;
            return row;
        }
    }
}
