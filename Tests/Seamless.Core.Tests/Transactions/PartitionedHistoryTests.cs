using Seamless.Collections.Partitioned;
using Seamless.Execution;
using Store=Seamless.Execution.Store;
using HistoryStore=Seamless.Collections.Partitioned.HistoryStore;
namespace Seamless.Transactions.Tests;

/// <summary>独自の保存先の履歴の辞書を、版ごとの標準の辞書と照らし合わせる。</summary>
public sealed partial class PartitionedHistoryTests{
    private const int Keys=64;
    private const int Versions=200;

    internal struct Collect(List<(int Key,long Balance)> rows):Seamless.Collections.Partitioned.IHistoryStrategy<Collect>{
        public readonly List<(int Key,long Balance)> Rows=rows;
        public static bool Invoke(ref Collect self,ReadOnlySpan<byte> key,ReadOnlySpan<byte> row,long version,bool deleted){
            if(!deleted){
                self.Rows.Add((BitConverter.ToInt32(key),BitConverter.ToInt64(row)));
            }else{
            }
            return true;
        }
    }

    private static List<SortedDictionary<int,long>> Write(HistoryStore store,int seed){
        var random=new Random(seed);
        var models=new List<SortedDictionary<int,long>>{new()};
        for(var version=1;version<=Versions;version++){
            var next=new SortedDictionary<int,long>(models[^1]);
            for(var change=random.Next(1,5);change>0;change--){
                var key=random.Next(Keys);
                if(random.Next(4)==0){
                    store.AppendCommittedVersion(BitConverter.GetBytes(key),[],version,true);
                    next.Remove(key);
                }else{
                    var value=random.NextInt64();
                    store.AppendCommittedVersion(BitConverter.GetBytes(key),BitConverter.GetBytes(value),version,false);
                    next[key]=value;
                }
            }
            models.Add(next);
        }
        return models;
    }

    private static void Check(HistoryStore store,SortedDictionary<int,long> model,long version){
        var collected=new Collect([]);
        store.IterateRecords(ref collected,version);
        Assert.Equal(model.Select(static pair=>(pair.Key,pair.Value)),collected.Rows.OrderBy(static row=>row.Key));
        using var cursor=store.OpenSnapshot(version);
        var batched=new List<(int Key,long Balance)>();
        while(cursor.ReadBatch(7) is{Count:>0} batch){
            batched.AddRange(batch.Where(static record=>!record.Deleted).Select(static record=>(BitConverter.ToInt32(record.Key),BitConverter.ToInt64(record.Row))));
        }
        Assert.Equal(model.Select(static pair=>(pair.Key,pair.Value)),batched.OrderBy(static row=>row.Key));
        for(var key=0;key<Keys;key++){
            var record=store.ReadVisibleRecord(BitConverter.GetBytes(key),version);
            if(model.TryGetValue(key,out var expected)){
                Assert.Equal(expected,BitConverter.ToInt64(record!.Value.Row));
            }else{
                Assert.True(record is null||record.Value.Deleted);
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void RandomChangesAreVisibleAtEveryCommittedVersion(int seed){
        using var store=Store.CreateMemory(new(){MemoryBytes=64L<<20,DiskBytes=0});
        var history=store.CreatePartitionedHistory("rows","test");
        var models=Write(history,seed);
        for(var version=0;version<=Versions;version+=11){
            Check(history,models[version],version);
        }
        Check(history,models[^1],Versions);
        history.Reclaim();
        Check(history,models[^1],Versions);
        Assert.Equal(Versions,history.MaximumCommittedVersion);
    }

    /// <summary>消す、足し直す、同じ確定の中で消して足す、を同じキーに重ねても、どの時点も正しく読める。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void RepeatedErasuresOfOneKeyAreVisibleAtEveryCommittedVersion(int seed){
        using var store=Store.CreateMemory(new(){MemoryBytes=64L<<20,DiskBytes=0});
        var history=store.CreatePartitionedHistory("rows","test");
        var random=new Random(seed);
        var models=new List<SortedDictionary<int,long>>{new()};
        var newest=new SortedDictionary<int,(long Version,bool Deleted)>();
        var first=0;
        for(var version=1;version<=400;version++){
            var next=new SortedDictionary<int,long>(models[^1]);
            for(var change=random.Next(1,6);change>0;change--){
                var key=random.Next(3);
                var deleted=random.Next(2)==0;
                if(deleted){
                    history.AppendCommittedVersion(BitConverter.GetBytes(key),[],version,true);
                    next.Remove(key);
                }else{
                    var value=random.NextInt64();
                    history.AppendCommittedVersion(BitConverter.GetBytes(key),BitConverter.GetBytes(value),version,false);
                    next[key]=value;
                }
                newest[key]=(version,deleted);
                var record=history.ReadRecord(BitConverter.GetBytes(key))!.Value;
                Assert.Equal(newest[key],(record.CommitVersion,record.Deleted));
                Assert.Equal(deleted,record.Row.Length==0);
            }
            models.Add(next);
            if(version==200){
                Check(history,models[^1],version);
                history.Reclaim();
                first=version;
            }else{
            }
        }
        for(var version=first;version<=400;version++){
            Check(history,models[version],version);
        }
    }

    /// <summary>全件読みは、消した行の中身を引き直す。読んでいる途中に消され、足し直されても、始めた時点の行が読める。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScanReadsErasedRowsThatAreAddedAgainWhileItIsOpen(bool updated){
        using var store=Store.CreateMemory(new(){MemoryBytes=64L<<20,DiskBytes=0});
        var history=store.CreatePartitionedHistory("rows","test");
        void Append(long version,long? value){
            for(var key=0;key<Keys;key++){
                if(value is {} balance){
                    history.AppendCommittedVersion(BitConverter.GetBytes(key),BitConverter.GetBytes(balance+key),version,false);
                }else{
                    history.AppendCommittedVersion(BitConverter.GetBytes(key),[],version,true);
                }
            }
        }
        Append(1,100);
        var read=1L;
        if(updated){
            Append(2,200);
            read=2;
        }else{
        }
        Append(3,null);
        using var cursor=history.OpenSnapshot(read);
        var rows=new List<(int Key,long Balance)>();
        var version=4L;
        while(cursor.ReadBatch(5) is{Count:>0} batch){
            rows.AddRange(batch.Select(static record=>(BitConverter.ToInt32(record.Key),BitConverter.ToInt64(record.Row))));
            Append(version,version*1000);
            Append(version+1,null);
            version+=2;
        }
        Assert.Equal(Enumerable.Range(0,Keys).Select(key=>(key,read*100+key)),rows.OrderBy(static row=>row.Key));
        using var last=history.OpenSnapshot(version);
        Assert.All(last.ReadBatch(Keys),static record=>Assert.True(record.Deleted&&record.Row.Length==0));
    }

    [Fact]
    public void SavedStoreKeepsTheLatestRowsAndTheLargestVersion(){
        var path=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"history-"+Guid.NewGuid().ToString("N"));
        List<SortedDictionary<int,long>> models;
        using(var store=Store.Open(path)){
            var history=store.CreatePartitionedHistory("rows","test");
            Assert.False(history.HasRecoveredCheckpoint);
            models=Write(history,4);
            store.Save();
        }
        using(var store=Store.Open(path)){
            var history=store.CreatePartitionedHistory("rows","test");
            Assert.True(history.HasRecoveredCheckpoint);
            Assert.Equal(Versions,history.MaximumCommittedVersion);
            Check(history,models[^1],Versions);
            history.AppendCommittedVersion(BitConverter.GetBytes(0),BitConverter.GetBytes(-1L),Versions+1,false);
            Check(history,models[^1],Versions);
            Assert.Equal(-1L,BitConverter.ToInt64(history.ReadRecord(BitConverter.GetBytes(0))!.Value.Row));
            store.Save();
        }
    }

    [Fact]
    public async Task ReadersSeeTheirVersionWhileRowsAreBeingAppended(){
        using var store=Store.CreateMemory(new(){MemoryBytes=64L<<20,DiskBytes=0});
        var history=store.CreatePartitionedHistory("rows","test");
        for(var key=0;key<Keys;key++){
            history.AppendCommittedVersion(BitConverter.GetBytes(key),BitConverter.GetBytes(1L),1,false);
        }
        var writer=Task.Run(()=>{
            for(var version=2;version<=50;version++){
                for(var key=0;key<Keys;key++){
                    history.AppendCommittedVersion(BitConverter.GetBytes(key),BitConverter.GetBytes((long)version),version,false);
                }
            }
        });
        while(!writer.IsCompleted){
            var collected=new Collect([]);
            history.IterateRecords(ref collected,1);
            Assert.Equal(Keys,collected.Rows.Count);
            Assert.All(collected.Rows,static row=>Assert.Equal(1L,row.Balance));
        }
        await writer;
    }
}
