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

    private struct CountErased:Seamless.Collections.Partitioned.IHistoryStrategy<CountErased>{
        internal int Count;
        internal long RowBytes;
        public static bool Invoke(ref CountErased self,ReadOnlySpan<byte> key,ReadOnlySpan<byte> row,long version,bool deleted){
            if(deleted){
                self.Count++;
            }else{
            }
            self.RowBytes+=row.Length;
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
        var read=new Collect([]);
        while(cursor.Read(ref read)){}
        Assert.False(cursor.Read(ref read));
        Assert.Equal(model.Select(static pair=>(pair.Key,pair.Value)),read.Rows.OrderBy(static row=>row.Key));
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

    /// <summary>読んでいる途中に消され、足し直されても、始めた時点の行が読める。</summary>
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
        var rows=new Collect([]);
        var version=4L;
        for(var number=0;cursor.Read(ref rows);number++){
            if(number%5==0){
                Append(version,version*1000);
                Append(version+1,null);
                version+=2;
            }else{
            }
        }
        Assert.Equal(Enumerable.Range(0,Keys).Select(key=>(key,read*100+key)),rows.Rows.OrderBy(static row=>row.Key));
        var erased=new CountErased();
        history.IterateRecords(ref erased,version);
        Assert.Equal((Keys,0L),(erased.Count,erased.RowBytes));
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

    /// <summary>消す、足し直す、ない行を消す、片付ける、を繰り返しても、片付けの後に消した印の行は残らず、残りの行は変わらない。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void RepeatedReclamationLeavesOnlyTheLiveRows(int seed){
        const int keys=200;
        using var store=Store.CreateMemory(new(){MemoryBytes=64L<<20,DiskBytes=0});
        var history=store.CreatePartitionedHistory("rows","test");
        var random=new Random(seed);
        var model=new System.Collections.Generic.Dictionary<int,byte[]>();
        for(var version=1L;version<=300;version++){
            // 消さない時期も作り、全件を見ない片付けと見る片付けを交ぜる
            var erases=version%30<15;
            for(var change=random.Next(0,20);change>0;change--){
                var key=random.Next(keys);
                if(erases&&random.Next(3)==0){
                    history.AppendCommittedVersion(BitConverter.GetBytes(key),[],version,true);
                    model.Remove(key);
                }else{
                    var row=Change(random,model.GetValueOrDefault(key));
                    history.AppendCommittedVersion(BitConverter.GetBytes(key),row,version,false);
                    model[key]=row;
                }
            }
            if(random.Next(4)==0){
                history.Reclaim();
                Assert.Equal(model.Count,history.LatestCount);
                Check(history,model,keys,version);
            }else{
            }
        }
    }
    /// <summary>消した印の行を片付けずに保存しても、開き直した後の片付けでなくなる。</summary>
    [Fact]
    public void RowsErasedBeforeSavingAreReclaimedAfterReopening(){
        var path=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"history-"+Guid.NewGuid().ToString("N"));
        using(var store=Store.Open(path)){
            var history=store.CreatePartitionedHistory("rows","test");
            for(var key=0;key<Keys;key++){
                history.AppendCommittedVersion(BitConverter.GetBytes(key),BitConverter.GetBytes(key*10L),1,false);
            }
            for(var key=0;key<Keys;key+=2){
                history.AppendCommittedVersion(BitConverter.GetBytes(key),[],2,true);
            }
            store.Save();
        }
        using(var store=Store.Open(path)){
            var history=store.CreatePartitionedHistory("rows","test");
            Assert.Equal(Keys,history.LatestCount);
            history.Reclaim();
            Assert.Equal(Keys/2,history.LatestCount);
            for(var key=0;key<Keys;key++){
                Assert.Equal(key%2==0,history.ReadRecord(BitConverter.GetBytes(key)) is null);
            }
        }
    }

    /// <summary>列挙が返す場所は、次へ進むまで動かない。残した前の行の配列は動くことがあるので、そのままは返せない。</summary>
    [Fact]
    public void RowsReplacedDuringAScanDoNotMoveWithMemory(){
        using var store=Store.CreateMemory(new(){MemoryBytes=64L<<20,DiskBytes=0});
        for(var round=0;round<20;round++){
            var history=store.CreatePartitionedHistory("rows"+round,"test");
            for(var key=0;key<Keys;key++){
                history.AppendCommittedVersion(BitConverter.GetBytes(key),BitConverter.GetBytes(key*10L),1,false);
            }
            using var rows=history.OpenItems();
            for(var key=0;key<Keys;key++){
                history.AppendCommittedVersion(BitConverter.GetBytes(key),BitConverter.GetBytes(-1L),2,false);
            }
            Assert.True(rows.MoveNext());
            // 前の行を動かし、元の場所を別の中身で埋める
            GC.Collect(GC.MaxGeneration,GCCollectionMode.Forced,true,true);
            var filled=new byte[100000][];
            for(var i=0;i<filled.Length;i++){
                filled[i]=new byte[64];
                filled[i].AsSpan().Fill(0xFF);
            }
            var found=BitConverter.ToInt32(rows.Current.Key);
            Assert.InRange(found,0,Keys-1);
            Assert.Equal(found*10L,BitConverter.ToInt64(rows.Current.Rest[17..]));
            GC.KeepAlive(filled);
        }
    }

    internal struct CollectBytes(System.Collections.Generic.Dictionary<int,byte[]> rows):Seamless.Collections.Partitioned.IHistoryStrategy<CollectBytes>{
        private readonly System.Collections.Generic.Dictionary<int,byte[]> rows=rows;
        public static bool Invoke(ref CollectBytes self,ReadOnlySpan<byte> key,ReadOnlySpan<byte> row,long version,bool deleted){
            if(!deleted){
                self.rows.Add(BitConverter.ToInt32(key),row.ToArray());
            }else{
            }
            return true;
        }
    }
    private static void Check(HistoryStore history,System.Collections.Generic.Dictionary<int,byte[]> model,int keys,long version){
        var rows=new System.Collections.Generic.Dictionary<int,byte[]>();
        var collect=new CollectBytes(rows);
        history.IterateRecords(ref collect,version);
        Assert.Equal(model.OrderBy(static row=>row.Key),rows.OrderBy(static row=>row.Key));
        for(var key=0;key<keys;key++){
            var record=history.ReadVisibleRecord(BitConverter.GetBytes(key),version);
            if(model.TryGetValue(key,out var expected)){
                Assert.Equal(expected,record!.Value.Row);
            }else{
                Assert.True(record is null||record.Value.Deleted);
            }
        }
    }
    /// <summary>前の行の一部だけが違う行を作る。長さが変わることも、まったく同じことも、まったく違うこともある。</summary>
    private static byte[] Change(Random random,byte[]? row){
        if(row is null||random.Next(8)==0){
            var made=new byte[random.Next(400)];
            random.NextBytes(made);
            return made;
        }else{
        }
        var from=random.Next(row.Length+1);
        var removed=random.Next(Math.Min(row.Length-from,20)+1);
        var added=random.Next(3) switch{
            0=>removed,
            1=>random.Next(20),
            _=>0
        };
        var changed=new byte[row.Length-removed+added];
        row.AsSpan(0,from).CopyTo(changed);
        random.NextBytes(changed.AsSpan(from,added));
        row.AsSpan(from+removed).CopyTo(changed.AsSpan(from+added));
        return changed;
    }

    /// <summary>一部だけを変える更新に、消す、足し直す、同じ確定の中での書き直しを混ぜても、どの時点も正しく読める。</summary>
    [Theory]
    [InlineData(1,false)]
    [InlineData(2,false)]
    [InlineData(3,false)]
    [InlineData(4,true)]
    [InlineData(5,true)]
    public void PartlyChangedRowsAreVisibleAtEveryCommittedVersion(int seed,bool spills){
        const int keys=5;
        var path=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"history-"+Guid.NewGuid().ToString("N"));
        using var store=spills?Store.Open(path):Store.CreateMemory(new(){MemoryBytes=64L<<20,DiskBytes=0});
        var history=store.CreatePartitionedHistory("rows","test");
        var random=new Random(seed);
        var models=new List<System.Collections.Generic.Dictionary<int,byte[]>>{new()};
        for(var version=1;version<=400;version++){
            var next=new System.Collections.Generic.Dictionary<int,byte[]>(models[^1]);
            for(var change=random.Next(1,8);change>0;change--){
                var key=random.Next(keys);
                if(random.Next(6)==0){
                    history.AppendCommittedVersion(BitConverter.GetBytes(key),[],version,true);
                    next.Remove(key);
                }else{
                    var row=Change(random,next.GetValueOrDefault(key));
                    history.AppendCommittedVersion(BitConverter.GetBytes(key),row,version,false);
                    next[key]=row;
                }
            }
            models.Add(next);
        }
        for(var version=0;version<=400;version++){
            Check(history,models[version],keys,version);
        }
        history.Reclaim();
        Check(history,models[^1],keys,400);
    }

    /// <summary>長い行の一部だけを変えたとき、古い行を丸ごとは残さない。</summary>
    [Fact]
    public void PartlyChangedRowsKeepOnlyTheirDifference(){
        const int keys=1000;
        long Grown(bool whole){
            using var store=Store.CreateMemory(new(){MemoryBytes=64L<<20,DiskBytes=0});
            var history=store.CreatePartitionedHistory("rows","test");
            var row=new byte[2000];
            void Append(long version,byte value){
                if(whole){
                    row.AsSpan().Fill(value);
                }else{
                    row[1000]=value;
                }
                for(var key=0;key<keys;key++){
                    history.AppendCommittedVersion(BitConverter.GetBytes(key),row,version,false);
                }
            }
            Append(1,1);
            var before=store.Budget.MemoryBytes;
            Append(2,2);
            Append(3,3);
            return store.Budget.MemoryBytes-before;
        }
        Assert.InRange(Grown(true),2L*keys*2000,long.MaxValue);
        Assert.InRange(Grown(false),0,2L*keys*400);
    }

    /// <summary>違う範囲だけを残した行を読む間に、次の更新と同じ確定の中での書き直しが重なっても、始めた時点の行が読める。</summary>
    [Fact]
    public async Task ReadersSeeTheirVersionWhilePartsOfRowsAreBeingReplaced(){
        using var store=Store.CreateMemory(new(){MemoryBytes=256L<<20,DiskBytes=0});
        var history=store.CreatePartitionedHistory("rows","test");
        var random=new Random(6);
        var first=new System.Collections.Generic.Dictionary<int,byte[]>();
        for(var key=0;key<Keys;key++){
            first[key]=new byte[300+key];
            random.NextBytes(first[key]);
            history.AppendCommittedVersion(BitConverter.GetBytes(key),first[key],1,false);
        }
        var writer=Task.Run(()=>{
            var rows=new System.Collections.Generic.Dictionary<int,byte[]>(first);
            for(var version=2;version<=60;version++){
                for(var key=0;key<Keys;key++){
                    for(var turn=random.Next(1,3);turn>0;turn--){
                        rows[key]=Change(random,rows[key]);
                        history.AppendCommittedVersion(BitConverter.GetBytes(key),rows[key],version,false);
                    }
                }
            }
        });
        do{
            Check(history,first,Keys,1);
        }while(!writer.IsCompleted);
        await writer;
        Check(history,first,Keys,1);
    }

    private struct Sum:Seamless.Collections.Partitioned.IHistoryStrategy<Sum>{
        internal long Value;
        public static bool Invoke(ref Sum self,ReadOnlySpan<byte> key,ReadOnlySpan<byte> row,long version,bool deleted){
            self.Value+=BitConverter.ToInt64(row);
            return true;
        }
    }
    [Fact]
    public void ScanDoesNotAllocateForEachRow(){
        const int count=20000;
        using var store=Store.CreateMemory(new(){MemoryBytes=64L<<20,DiskBytes=0});
        var history=store.CreatePartitionedHistory("rows","test");
        for(var key=0;key<count;key++){
            history.AppendCommittedVersion(BitConverter.GetBytes(key),BitConverter.GetBytes((long)key),1,false);
        }
        var before=GC.GetAllocatedBytesForCurrentThread();
        var all=new Sum();
        history.IterateRecords(ref all,1);
        var middle=GC.GetAllocatedBytesForCurrentThread();
        var one=new Sum();
        using(var cursor=history.OpenSnapshot(1)){
            while(cursor.Read(ref one)){}
        }
        var after=GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(count*(count-1L)/2,all.Value);
        Assert.Equal(all.Value,one.Value);
        // 1行に1つでも物を作れば、24バイトを超える
        Assert.InRange(middle-before,0,count*24L-1);
        Assert.InRange(after-middle,0,count*24L-1);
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
