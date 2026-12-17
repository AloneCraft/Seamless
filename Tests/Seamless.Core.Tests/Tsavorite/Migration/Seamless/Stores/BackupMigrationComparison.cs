using System.Diagnostics;
using Seamless.Collections.Tsavorite;
using Owner=Seamless.Execution.Store;
using Row=System.Collections.Generic.KeyValuePair<long,long>;
using Backup=Seamless.Collections.Persisted.SequentialList<System.Collections.Generic.KeyValuePair<long,long>>;
namespace Test.Seamless.Stores;
public sealed class BackupMigrationComparison(Xunit.Abstractions.ITestOutputHelper output){
    private static TsavoriteTuning Tuning()=>new(){PageSize=16384,SegmentSize=1048576,LogMemorySize=4194304,IndexSize=1048576};
    private static long Original(int table,long key)=>table*100000000L+key+(key%3==0?10000000:0);
    private static long ConvertRow(long value)=>checked(value*3+7);
    private static void Seed(string path,int table,int count){
        using var owner=Owner.Open(path);
        using var store=owner.CreateTsavorite<long,long>("rows",Tuning());
        using(var rows=store.Create()){
            for(int k=0;k<count;k++)rows[k]=table*100000000L+k;
            for(int k=0;k<count;k+=3)rows[k]=Original(table,k);
            for(int k=0;k<count;k+=5)rows.Remove(k);
        }
        owner.Save();
    }
    private static void Verify(string path,int table,int count){
        var seen=new bool[count];
        using(var file=new Backup(path+".seq")){
            foreach(var pair in file){
                long k=pair.Key;
                if(k<0||k>=count||k%5==0||seen[k]||pair.Value!=Original(table,k))throw new InvalidDataException($"backup {table}/{k}");
                seen[k]=true;
            }
        }
        using var owner=Owner.Open(path);
        using var store=owner.CreateTsavorite<long,long>("rows",Tuning());
        using var rows=store.Create();
        int expected=0;
        for(int k=0;k<count;k++){
            bool live=k%5!=0;
            if(live)expected++;
            if(seen[k]!=live||rows.TryGetValue(k,out var v)!=live||live&&v!=ConvertRow(Original(table,k)))
                throw new InvalidDataException($"migration {table}/{k}");
        }
        Assert.Equal((long)expected,rows.GetLongCount());
    }
    private static void Export(string source,string path,Action<Row>? migrate){
        using var owner=Owner.Open(source);
        using var store=owner.CreateTsavorite<long,long>("rows",Tuning());
        using var rows=store.Create();
        using var scan=((IndexedStoreSnapshotSource<long,long>)rows).OpenIndexedSnapshot();
        using(var file=new Backup(path+".seq")){
            for(var batch=scan.ReadNext();!batch.IsEmpty;batch=scan.ReadNext()){
                foreach(var row in batch.Span){
                    file.Append(row);
                    migrate?.Invoke(row);
                }
            }
        }
        using var stream=new FileStream(path+".seq",FileMode.Open,FileAccess.Write);
        stream.Flush(true);
    }
    private static void Build(string path,string? source){
        using var owner=Owner.Open(path);
        using var store=owner.CreateTsavorite<long,long>("rows",Tuning());
        using(var rows=store.Create()){
            void Insert(Row row)=>rows.Add(row.Key,ConvertRow(row.Value));
            if(source is not null)Export(source,path,Insert);
            else{
                using var file=new Backup(path+".seq");
                foreach(var row in file)Insert(row);
            }
        }
        owner.Save();
    }
    [Fact]
    public void FrozenTables(){
        // 通常は小さな回帰試験。比較時だけ専用領域で6通りの順列を実行する。
        var parent=Environment.GetEnvironmentVariable("SEAMLESS_ABC_ROOT");
        bool measure=!string.IsNullOrEmpty(parent);
        string root=Path.Combine(measure?parent!:Path.GetTempPath(),"backup-abc-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try{
            int scale=measure?10000:32;
            var counts=new[]{8*scale,4*scale,3*scale,scale};
            for(int t=0;t<counts.Length;t++)Seed(Path.Combine(root,"source"+t),t,counts[t]);
            var options=new ParallelOptions{MaxDegreeOfParallelism=2};
            string[] orders=measure?["ABC","ABC","BCA","CAB","CBA","BAC","ACB"]:["ABC"];
            for(int pass=0;pass<orders.Length;pass++){
                foreach(char mode in orders[pass]){
                    var dir=Directory.CreateDirectory(Path.Combine(root,$"{pass}{mode}")).FullName;
                    string Src(int t)=>Path.Combine(root,"source"+t);
                    string Dst(int t)=>Path.Combine(dir,"table"+t);
                    long alloc=GC.GetTotalAllocatedBytes(true);
                    var clock=Stopwatch.StartNew();
                    switch(mode){
                        case 'A':
                            Parallel.For(0,counts.Length,options,t=>Build(Dst(t),Src(t)));
                            break;
                        case 'B':
                            Parallel.For(0,counts.Length,options,t=>Export(Src(t),Dst(t),null));
                            Parallel.For(0,counts.Length,options,t=>Build(Dst(t),null));
                            break;
                        case 'C':
                            Parallel.For(0,counts.Length,options,t=>{
                                Export(Src(t),Dst(t),null);
                                Build(Dst(t),null);
                            });
                            break;
                        default:throw new InvalidOperationException();
                    }
                    clock.Stop();
                    alloc=GC.GetTotalAllocatedBytes(true)-alloc;
                    var validation=Stopwatch.StartNew();
                    for(int t=0;t<counts.Length;t++)Verify(Dst(t),t,counts[t]);
                    validation.Stop();
                    long bytes=Directory.GetFiles(dir,"*.seq").Sum(p=>new FileInfo(p).Length);
                    output.WriteLine($"ABC_RESULT {pass} {mode} ms={clock.ElapsedMilliseconds} verify={validation.ElapsedMilliseconds} alloc={alloc} backup={bytes}");
                    Directory.Delete(dir,true);
                }
            }
        }finally{
            Directory.Delete(root,true);
        }
    }
}
