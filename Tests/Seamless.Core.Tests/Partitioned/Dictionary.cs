using Seamless.Execution;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless.Partitioned;
using global::Seamless.Collections.Partitioned;
using Placement=global::Seamless.Collections.Partitioned.IndexPlacement;
/// <summary>独自の保存先の辞書。標準の辞書を手本に、メモリに収まるときと溢れるときの両方を確かめる。</summary>
public class Dictionary{
    private const long Small=1L<<20;
    private static StoreLimits Limits(long memory)=>new(){MemoryBytes=memory,DiskBytes=1L<<30};
    private readonly record struct Wide(long A,long B,int C);
    private static Wide WideOf(int i)=>new(i,-i,i*3);
    private static string TextOf(int i,int turn)=>new string((char)('a'+(i+turn)%26),(int)((uint)(i*7+turn*13)%90))+i+"-"+turn;
    /// <summary>手本と同じ操作を乱数で行い、結果と全件を比べる。開いたままの列挙が、始めた時点の内容を返すことも確かめる。</summary>
    private static void Follow<TKey,TValue>(long memory,int keys,int operations,Func<int,TKey> key,Func<int,int,TValue> value,bool spills,Placement placement=Placement.Memory) where TKey:notnull{
        var random=new Random(12345);
        using var store=CommonStore.CreateTemporary(Limits(memory));
        using var data=store.CreatePartitioned<TKey,TValue>(index:placement);
        using var target=data.Create();
        var model=new global::System.Collections.Generic.Dictionary<TKey,TValue>();
        var open=new List<(IEnumerator<KeyValuePair<TKey,TValue>> Reader,global::System.Collections.Generic.Dictionary<TKey,TValue> Left)>();
        for(var i=0;i<keys;i++){
            Assert.Equal(TryAddResult.Success,target.TryAdd(key(i),value(i,0)));
            model.Add(key(i),value(i,0));
        }
        for(var turn=1;turn<=operations;turn++){
            var i=random.Next(keys*5/4);
            // 半分は、よく使う一部のキーに寄せる
            if(random.Next(2)==0){
                i%=keys/20;
            }
            var k=key(i);
            var action=random.Next(100);
            if(action<40){
                target[k]=value(i,turn);
                model[k]=value(i,turn);
            }else if(action<55){
                Assert.Equal(model.TryAdd(k,value(i,turn)),target.TryAdd(k,value(i,turn))==TryAddResult.Success);
            }else if(action<70){
                Assert.Equal(model.Remove(k,out var expected),target.Remove(k,out var actual));
                Assert.Equal(expected,actual);
            }else if(action<75){
                Assert.Equal(model.ContainsKey(k),target.ContainsKey(k));
            }else{
                Assert.Equal(model.TryGetValue(k,out var expected),target.TryGetValue(k,out var actual));
                Assert.Equal(expected,actual);
            }
            if(turn%(operations/12)==0){
                open.Add((target.GetEnumerator(),new(model)));
            }
            if(open.Count!=0&&turn%7==0){
                var at=random.Next(open.Count);
                if(!Advance(open[at],random.Next(keys/100))){
                    open.RemoveAt(at);
                }
            }
            if(open.Count>3){
                // 途中でやめた列挙も、残した行を片付ける
                open[0].Reader.Dispose();
                open.RemoveAt(0);
            }
            if(turn==operations/2){
                Assert.Equal(placement!=Placement.Memory,data.MappedIndexBytes>0);
                target.Clear();
                model.Clear();
                Assert.Empty(target);
                for(var j=0;j<keys;j+=2){
                    target.Add(key(j),value(j,turn));
                    model.Add(key(j),value(j,turn));
                }
            }
        }
        while(open.Count!=0){
            if(!Advance(open[^1],1000)){
                open.RemoveAt(open.Count-1);
            }
        }
        Assert.Equal(model.Count,target.Count);
        Assert.True(Advance((target.GetEnumerator(),new(model)),model.Count));
        foreach(var pair in model){
            Assert.Equal(pair.Value,target[pair.Key]);
        }
        Assert.Equal(spills,store.Budget.TemporaryStorageBytes>0);
        Assert.True(store.Budget.PeakMemoryBytes<=memory);
        foreach(var k in model.Keys){
            Assert.True(target.Remove(k));
        }
        Assert.Empty(target);
        target.Dispose();
        data.Dispose();
        Assert.Equal(0,store.Budget.MemoryBytes);
        Assert.Equal(0,store.Budget.TemporaryStorageBytes);
        static bool Advance((IEnumerator<KeyValuePair<TKey,TValue>> Reader,global::System.Collections.Generic.Dictionary<TKey,TValue> Left) entry,int count){
            for(var n=0;n<count;n++){
                if(!entry.Reader.MoveNext()){
                    Assert.Empty(entry.Left);
                    entry.Reader.Dispose();
                    return false;
                }
                Assert.True(entry.Left.Remove(entry.Reader.Current.Key,out var expected));
                Assert.Equal(expected,entry.Reader.Current.Value);
            }
            return true;
        }
    }
    [Fact,Trait("Category","Unit")]public void FixedRowsInMemory()=>Follow<int,long>(64L<<20,20_000,200_000,static i=>i*31,static (i,turn)=>(long)i<<32|(uint)turn,false);
    [Fact,Trait("Category","Unit")]public void FixedRowsOverMemory()=>Follow<int,Wide>(Small*14,300_000,300_000,static i=>i*31,static (i,turn)=>new(i,turn,i^turn),true);
    [Fact,Trait("Category","Unit")]public void WideKeysOverMemory()=>Follow<Wide,long>(Small*14,300_000,300_000,WideOf,static (i,turn)=>i+turn,true);
    [Fact,Trait("Category","Unit")]public void TextRowsInMemory()=>Follow<string,string>(64L<<20,10_000,100_000,static i=>"key"+i,TextOf,false);
    [Fact,Trait("Category","Unit")]public void TextRowsOverMemory()=>Follow<string,string>(Small*8,150_000,200_000,static i=>"key"+i,TextOf,true);
    [Fact,Trait("Category","Unit")]public void MixedRowsOverMemory()=>Follow<long,string>(Small*8,150_000,200_000,static i=>(long)i<<20,TextOf,true);
    /// <summary>索引をメモリマップしたファイルに置いても、途中で移しても、結果は同じ。</summary>
    [Theory,Trait("Category","Unit"),InlineData(Placement.Mapped),InlineData(Placement.MoveWhenFull)]public void FixedRowsWithMappedIndex(Placement placement)=>Follow<int,Wide>(Small*7,300_000,300_000,static i=>i*31,static (i,turn)=>new(i,turn,i^turn),true,placement);
    [Theory,Trait("Category","Unit"),InlineData(Placement.Mapped),InlineData(Placement.MoveWhenFull)]public void TextRowsWithMappedIndex(Placement placement)=>Follow<string,string>(Small*7/2,150_000,200_000,static i=>"key"+i,TextOf,true,placement);
    /// <summary>列挙しながら全件を書き換えても、通り過ぎた行は残さないので、メモリの上限に達しない。</summary>
    [Fact,Trait("Category","Unit")]public void RewriteAllWhileReading(){
        using var store=CommonStore.CreateTemporary(Limits(6*Small));
        using var data=store.CreatePartitioned<int,Wide>();
        using var target=data.Create();
        const int count=200_000;
        for(var i=0;i<count;i++){
            target[i]=WideOf(i);
        }
        var seen=0;
        foreach(var pair in target){
            Assert.Equal(WideOf(pair.Key),pair.Value);
            target[pair.Key]=WideOf(pair.Key+1);
            seen++;
        }
        Assert.Equal(count,seen);
        foreach(var pair in target){
            Assert.Equal(WideOf(pair.Key+1),pair.Value);
            Assert.True(target.Remove(pair.Key));
        }
        Assert.Empty(target);
    }
    /// <summary>1行が塊より大きいとき、伸びて器に入らなくなるとき。</summary>
    [Fact,Trait("Category","Unit")]public void LargeRows(){
        using var store=CommonStore.CreateTemporary(Limits(4*Small));
        using var data=store.CreatePartitioned<int,string>();
        using var target=data.Create();
        for(var i=0;i<60;i++){
            target[i]=new('x',i*4000);
        }
        for(var length=0;length<300_000;length+=30_000){
            target[1]=new('y',length);
            Assert.Equal(length,target[1].Length);
        }
        target[1]="short";
        for(var i=2;i<60;i++){
            Assert.Equal(i*4000,target[i].Length);
        }
        Assert.Equal("short",target[1]);
        Assert.True(store.Budget.TemporaryStorageBytes>0);
    }
    /// <summary>ディスクの上限に達した後も、入った行は全部読める。</summary>
    [Fact,Trait("Category","Unit")]public void ReadsAfterDiskLimit(){
        using var store=CommonStore.CreateTemporary(new(){MemoryBytes=2L<<20,DiskBytes=3L<<20});
        using var data=store.CreatePartitioned<int,string>();
        using var target=data.Create();
        var added=0;
        var error=Assert.Throws<ResourceLimitException>(()=>{
            for(;added<10_000_000;added++){
                target.Add(added,"value "+added);
            }
        });
        Assert.Equal(ResourceLimitKind.TemporaryStorage,error.Kind);
        for(var turn=0;turn<3;turn++){
            var order=System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Range(0,added));
            new Random(turn).Shuffle(order);
            foreach(var i in order){
                Assert.True(target.TryGetValue(i,out var value));
                Assert.Equal("value "+i,value);
            }
            var values=new string[added];
            var found=new bool[added];
            Assert.Equal(added,target.TryGetValues(order,values,found));
            var count=0;
            foreach(var row in target){
                Assert.Equal("value "+row.Key,row.Value);
                count++;
            }
            Assert.Equal(added,count);
        }
        // 消せば、また足せる
        for(var i=0;i<added;i++){
            Assert.True(target.Remove(i));
        }
        target.Add(1,"again");
        Assert.Equal("again",target[1]);
    }
    [Fact,Trait("Category","Unit")]public void MemoryStoreStopsAtLimit(){
        using var store=CommonStore.CreateMemory(Limits(Small));
        using var data=store.CreatePartitioned<int,Wide>();
        using var target=data.Create();
        var count=0;
        Assert.Throws<ResourceLimitException>(()=>{
            for(;count<1_000_000;count++){
                target.Add(count,WideOf(count));
            }
        });
        // 上限で止まっても、入った分は読める
        Assert.Equal(count,target.Count);
        for(var i=0;i<count;i++){
            Assert.Equal(WideOf(i),target[i]);
        }
        Assert.False(target.ContainsKey(count));
    }
    /// <summary>更新を続けても、不要な行を片付けて、使う量が増え続けない。</summary>
    [Fact,Trait("Category","Unit")]public void UpdatesDoNotGrowStorage(){
        using var store=CommonStore.CreateTemporary(Limits(4*Small));
        using var data=store.CreatePartitioned<int,Wide>();
        using var target=data.Create();
        const int count=100_000;
        for(var i=0;i<count;i++){
            target[i]=WideOf(i);
        }
        var first=store.Budget.TemporaryStorageBytes;
        Assert.True(first>0);
        for(var turn=1;turn<=20;turn++){
            for(var i=0;i<count;i++){
                target[i]=WideOf(i+turn);
            }
        }
        for(var i=0;i<count;i++){
            Assert.Equal(WideOf(i+20),target[i]);
        }
        Assert.True(store.Budget.TemporaryStorageBytes<first*4,$"{first} -> {store.Budget.TemporaryStorageBytes}");
    }
    [Fact,Trait("Category","Unit")]public void Contract(){
        using var store=CommonStore.CreateTemporary(Limits(64*Small));
        using var data=store.CreatePartitioned<string,int>("rows",100_000);
        var target=data.Create();
        Assert.Throws<InvalidOperationException>(()=>data.Create());
        target.Add("a",1);
        Assert.Throws<ArgumentException>(()=>target.Add("a",2));
        Assert.Equal(TryAddResult.KeyAlreadyExists,target.TryAdd("a",2));
        Assert.Equal(1,target["a"]);
        Assert.Throws<KeyNotFoundException>(()=>target["b"]);
        target["b"]=2;
        Assert.False(target.Remove(new KeyValuePair<string,int>("b",3)));
        Assert.True(target.Remove(new KeyValuePair<string,int>("b",2)));
        Assert.Equal(["a"],target.Keys);
        Assert.Equal([1],target.Values);
        Assert.Throws<NotSupportedException>(()=>target.Keys.Add("c"));
        Assert.Throws<ArgumentException>(()=>target.CopyTo([],0));
        target.Dispose();
        target.Dispose();
        Assert.Throws<ObjectDisposedException>(()=>target.Count);
        using var again=data.Create();
        Assert.Equal(1,again["a"]);
        using var reader=again.GetEnumerator();
        data.Dispose();
        Assert.Throws<ObjectDisposedException>(()=>again["a"]);
        Assert.Throws<ObjectDisposedException>(()=>reader.MoveNext());
    }
    [Fact,Trait("Category","Unit")]public void PersistentStoreIsRefused(){
        var root=TestPath.Directory(this);
        try{
            using var store=CommonStore.Open(root,Limits(Small));
            Assert.Throws<NotSupportedException>(()=>store.CreatePartitioned<int,int>("rows"));
        }finally{
            Directory.Delete(root,true);
        }
    }
}
