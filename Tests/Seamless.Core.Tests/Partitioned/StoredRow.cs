using MemoryPack;
using Seamless.Collections;
using Seamless.Execution;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless.Partitioned;
using global::Seamless.Collections.Partitioned;
/// <summary>値に直さずに読んだ行。同じ型の表へ写すと、値で写したときと同じ内容になる。</summary>
[Trait("Category","Unit")]
public partial class StoredRow{
    private const int Rows=90_000;
    private readonly record struct Wide(long A,byte B,int C);
    private readonly record struct Item(int Id,int Value):IRecord<int>{
        public int Key{get=>this.Id;init=>this.Id=value;}
    }
    private readonly record struct Self(int A):IRecord<Self>{
        public Self Key{get=>this;init=>this=value;}
    }
    [MemoryPackable]internal partial record Person(string Name,string? City,long Points):IRecord<string>{
        [MemoryPackIgnore]public string Key{get=>this.Name;init=>this.Name=value;}
    }
    private static CommonStore Create()=>CommonStore.CreateTemporary(new(){MemoryBytes=3L<<20,DiskBytes=1L<<30});
    [Fact]public void FixedRows()=>All<int,Wide>(static i=>i*31,static i=>new(i,(byte)i,~i));
    [Fact]public void WideKeys()=>All<Wide,long>(static i=>new(i,(byte)i,~i),static i=>i);
    [Fact]public void WideKeysAndTexts()=>All<Wide,string?>(static i=>new(i,(byte)i,~i),TextOf);
    [Fact]public void TextRows()=>All<string,string?>(static i=>"key"+i,TextOf);
    [Fact]public void ClassRows()=>All<string,Person?>(static i=>"key"+i,static i=>i%50==0?null:new("name"+i,TextOf(i),i));
    private static string? TextOf(int i)=>i%50==0?null:new('x',i%90);
    private static void All<TKey,TValue>(Func<int,TKey> keyOf,Func<int,TValue> valueOf) where TKey:notnull{
        Copy<TKey,TValue,TableLock>(keyOf,valueOf);
        Copy<TKey,TValue,RangeLock>(keyOf,valueOf);
    }
    /// <summary>錠の種類が違う表へ写し、キーでも引き直す。どちらの表も、行がファイルへ溢れる。</summary>
    private static void Copy<TKey,TValue,TLock>(Func<int,TKey> keyOf,Func<int,TValue> valueOf) where TKey:notnull where TLock:struct,ILockStrategy{
        // 別々に作った表はメモリを譲り合わないので、上限は表ごとに持つ
        using var store=Create();
        using var other=Create();
        using var from=store.CreatePartitioned<TKey,TValue,TLock>("from");
        using var to=other.CreatePartitioned<TKey,TValue>();
        var expected=new System.Collections.Generic.Dictionary<TKey,TValue>();
        using(var source=from.BeginWrite()){
            for(var i=0;i<Rows;i++){
                source.Add(keyOf(i),valueOf(i));
                expected.Add(keyOf(i),valueOf(i));
            }
            using var target=to.Create();
            var count=0;
            foreach(var row in source.ReadStoredRows()){
                Assert.Equal(TryAddResult.Success,target.TryAddStoredRow(row));
                if(count++<1000){
                    // 途中で変えた結果は見えない
                    source[keyOf(count)]=valueOf(count+1);
                    source.Remove(keyOf(Rows-count));
                    source.Add(keyOf(Rows+count),valueOf(count));
                }else{
                }
            }
            Assert.Equal(Rows,target.Count);
            Assert.NotEmpty(Directory.EnumerateFiles(store.DirectoryPath!,"spill-*",SearchOption.AllDirectories));
            Assert.NotEmpty(Directory.EnumerateFiles(other.DirectoryPath!,"spill-*",SearchOption.AllDirectories));
            foreach(var pair in target){
                Assert.Equal(expected[pair.Key],pair.Value);
            }
        }
        using(var source=from.BeginRead())
        using(var target=to.Create()){
            var row=Dictionary<TKey,TValue>.CreateStoredRow();
            for(var i=0;i<Rows+2000;i+=7){
                Assert.Equal(source.TryGetValue(keyOf(i),out var value),source.TryReadStoredRow(keyOf(i),row));
                if(!row.HasRow){
                    Assert.Throws<InvalidOperationException>(()=>row.ToItem());
                }else{
                    Assert.Equal(new(keyOf(i),value!),row.ToItem());
                    // 今の行のキーで引いて、同じ入れ物へ受け取る
                    Assert.Equal(target.ContainsKeyBytes(row.Key),target.TryReadStoredRowByKeyBytes(row.Key,row));
                    if(i<Rows){
                        Assert.Equal(expected[keyOf(i)],row.ToItem().Value);
                    }else{
                        Assert.False(row.HasRow);
                    }
                }
            }
        }
    }
    [Fact]public void SetRows(){
        Run<int,Item>(static i=>new(i,i),static item=>item with{Value=-1});
        Run<string,Person>(static i=>new("name"+i,"city"+i%9,i),static item=>item with{Points=-1});
        static void Run<TKey,TRecord>(Func<int,TRecord> rowOf,Func<TRecord,TRecord> change) where TRecord:IRecord<TKey>{
            using var store=Create();
            using var other=Create();
            using var keyStore=Create();
            using var from=store.CreatePartitionedSet<TKey,TRecord>();
            using var to=other.CreatePartitionedSet<TKey,TRecord>();
            using var keyData=keyStore.CreatePartitionedHashSet<TKey>();
            using var source=from.Create();
            using var target=to.Create();
            using var keys=keyData.Create();
            for(var i=0;i<Rows;i++){
                source.Add(rowOf(i));
            }
            target.Add(change(rowOf(5)));
            var refused=0;
            foreach(var row in source.ReadStoredRows()){
                Assert.True(keys.AddKeyBytes(row.Key));
                if(EqualityComparer<TRecord>.Default.Equals(row.ToItem(),rowOf(5))){
                    Assert.Throws<global::Seamless.Database.PrimaryKeyViolationException>(()=>target.AddStoredRow(row));
                    refused++;
                }else{
                    Assert.True(target.AddStoredRow(row));
                    Assert.False(target.AddStoredRow(row));
                }
            }
            Assert.Equal(1,refused);
            Assert.Equal(Rows,target.Count);
            var each=Set<TKey,TRecord>.CreateStoredRow();
            for(var i=0;i<Rows;i+=11){
                Assert.True(source.TryReadStoredRow(rowOf(i).Key,each));
                Assert.True(keys.ContainsKeyBytes(each.Key));
                Assert.True(target.ContainsKeyBytes(each.Key));
                Assert.True(target.TryGetValueByKeyBytes(each.Key,out var found));
                Assert.Equal(rowOf(i),found);
            }
            var left=Enumerable.Range(0,Rows).Select(i=>rowOf(i).Key).ToHashSet();
            foreach(var row in keys.ReadStoredRows()){
                Assert.True(left.Remove(row.ToItem()));
            }
            Assert.Empty(left);
        }
    }
    /// <summary>並びの違う表の行と、読むために始めた表への書き込みは断る。</summary>
    [Fact]public void Refuses(){
        using var store=Create();
        using var keyData=store.CreatePartitionedHashSet<Self>();
        using var rowData=store.CreatePartitionedSet<Self,Self>();
        using var shared=store.CreatePartitioned<int,int,TableLock>("shared");
        using var keys=keyData.Create();
        using var rows=rowData.Create();
        keys.Add(new Self(1));
        foreach(var row in keys.ReadStoredRows()){
            Assert.Throws<ArgumentException>(()=>rows.AddStoredRow(row));
        }
        Assert.Throws<InvalidOperationException>(()=>rows.AddStoredRow(Set<Self,Self>.CreateStoredRow()));
        using(var writer=shared.BeginWrite()){
            writer.Add(1,2);
        }
        var one=Dictionary<int,int>.CreateStoredRow();
        IEnumerator<StoredRow<int,KeyValuePair<int,int>>> open;
        using(var reader=shared.BeginRead()){
            Assert.True(reader.TryReadStoredRow(1,one));
            Assert.Throws<InvalidOperationException>(()=>reader.TryAddStoredRow(one));
            open=reader.ReadStoredRows().GetEnumerator();
        }
        Assert.Throws<InvalidOperationException>(()=>open.MoveNext());
        // 写したものなので、使い終わった後も読める
        Assert.Equal(new(1,2),one.ToItem());
    }
}
