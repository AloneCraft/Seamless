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

    /// <summary>検証用: 消して足し直すことを繰り返す間も、読み手は自分の時点の行だけを見る。</summary>
    [Fact]
    public async Task ReadersSeeTheirVersionWhileRowsAreBeingDeletedAndAddedAgain(){
        using var store=Store.CreateMemory(new(){MemoryBytes=256L<<20,DiskBytes=0});
        var history=store.CreatePartitionedHistory("rows","test");
        var published=1L;
        for(var key=0;key<Keys;key++){
            history.AppendCommittedVersion(BitConverter.GetBytes(key),BitConverter.GetBytes(1L),1,false);
        }
        var writer=Task.Run(()=>{
            for(var version=2;version<=400;version++){
                for(var key=0;key<Keys;key++){
                    // 偶数の版で全部消し、奇数の版で全部足す
                    history.AppendCommittedVersion(BitConverter.GetBytes(key),BitConverter.GetBytes((long)version),version,version%2==0);
                }
                Volatile.Write(ref published,version);
            }
        });
        do{
            var version=Volatile.Read(ref published);
            for(var back=0;back<3&&version-back>=1;back++){
                var collected=new Collect([]);
                history.IterateRecords(ref collected,version-back);
                if((version-back)%2==0){
                    Assert.Empty(collected.Rows);
                }else{
                    Assert.Equal(Keys,collected.Rows.Count);
                    Assert.All(collected.Rows,row=>Assert.Equal(version-back,row.Balance));
                }
            }
        }while(!writer.IsCompleted);
        await writer;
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
