using Seamless.Execution;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless.Partitioned;
using global::Seamless.Collections.Partitioned;
/// <summary>まとめて引く入口。どの処理を選んでも1件ずつ引いた結果と同じになること、選んだ処理と統計を確かめられること。</summary>
public class LookupStep{
    private static StoreLimits Limits(long memory)=>new(){MemoryBytes=memory,DiskBytes=1L<<30};
    private static readonly LookupMethod?[] Methods=[LookupMethod.OneByOne,LookupMethod.Prefetch,LookupMethod.Scan,null];
    /// <summary>更新と削除を混ぜながら、同じキーの並びを全部の処理で引き、標準の辞書と比べる。</summary>
    private static void Follow<TKey,TValue>(long memory,int rows,Func<int,TKey> key,Func<int,int,TValue> value,bool spills) where TKey:notnull{
        var random=new Random(4321);
        using var store=CommonStore.CreateTemporary(Limits(memory));
        using var data=store.CreatePartitioned<TKey,TValue>();
        using var table=data.Create();
        var model=new global::System.Collections.Generic.Dictionary<TKey,TValue>();
        var spilled=0.0;
        int[] batches=[0,1,15,16,17,500,4095,4096,4097,20_000];
        for(var turn=0;turn<batches.Length;turn++){
            for(var i=0;i<rows/2;i++){
                var k=key(random.Next(rows));
                if(random.Next(4)==0){
                    Assert.Equal(model.Remove(k),table.Remove(k));
                }else{
                    model[k]=value(i,turn);
                    table[k]=value(i,turn);
                }
            }
            // 同じキーの重なりと、無いキーを混ぜる
            var keys=new TKey[batches[turn]];
            for(var i=0;i<keys.Length;i++){
                keys[i]=key(random.Next(rows*5/4));
                if(i!=0&&random.Next(10)==0){
                    keys[i]=keys[random.Next(i)];
                }
            }
            // 開いたままの列挙が残した行や、終わりの付いた行があっても、いまの中身を返す
            using var reader=table.GetEnumerator();
            Assert.True(reader.MoveNext());
            for(var i=0;i<50;i++){
                var k=key(i);
                Assert.Equal(model.Remove(k),table.Remove(k));
            }
            foreach(var method in Methods){
                var values=new TValue[keys.Length+3];
                var found=new bool[keys.Length+3];
                Array.Fill(found,true);
                var hits=table.TryGetValues(keys,values,found,method);
                var expected=0;
                for(var i=0;i<keys.Length;i++){
                    if(model.TryGetValue(keys[i],out var value0)){
                        expected++;
                        Assert.True(found[i]);
                        Assert.Equal(value0,values[i]);
                    }else{
                        Assert.False(found[i]);
                        Assert.Equal(default,values[i]);
                    }
                }
                Assert.Equal(expected,hits);
                Assert.True(found[keys.Length]);
                var steps=table.LastLookup;
                var start=0;
                var counted=0;
                foreach(var step in steps){
                    Assert.Equal(start,step.Start);
                    Assert.Equal(keys.Length-start,step.RemainingKeys);
                    Assert.Equal(model.Count,step.TableCount);
                    Assert.InRange(step.SpilledFraction,0,1.001);
                    if(method is {} given){
                        Assert.Equal(given,step.Method);
                    }
                    start+=step.Keys;
                    counted+=step.Found;
                    spilled=Math.Max(spilled,step.SpilledFraction);
                }
                Assert.Equal(keys.Length,start);
                Assert.Equal(hits,counted);
            }
        }
        Assert.Equal(spills,spilled>0.1);
        table.Clear();
        Assert.Equal(0,table.TryGetValues([key(1)],new TValue[1],new bool[1]));
        Assert.Equal(0,table.LastLookup[0].SpilledFraction);
    }
    [Fact,Trait("Category","Unit")]public void InMemory(){
        Follow<int,long>(64L<<20,20_000,static i=>i*31,static (i,turn)=>(long)i<<32|(uint)turn,false);
        Follow<string,string>(64L<<20,10_000,static i=>"key"+i,static (i,turn)=>new string('x',i%50)+turn,false);
    }
    [Fact,Trait("Category","Unit")]public void OverMemory(){
        Follow<int,Guid>(8L<<20,150_000,static i=>i*31,static (i,turn)=>new(i,(short)turn,0,1,2,3,4,5,6,7,8),true);
        Follow<string,string>(8L<<20,60_000,static i=>"key"+i,static (i,turn)=>new string('x',i%90)+turn,true);
        Follow<int,string>(8L<<20,60_000,static i=>i,static (i,turn)=>new string('x',i%90)+turn,true);
    }
    /// <summary>統計と設定から選ばれる処理。</summary>
    [Fact,Trait("Category","Unit")]public void Choice(){
        Assert.Equal([LookupMethod.OneByOne],Chosen(PrefetchMode.Auto,1000,1000,64L<<20));
        Assert.Equal([LookupMethod.OneByOne],Chosen(PrefetchMode.Auto,200_000,1,64L<<20));
        Assert.Equal([LookupMethod.Prefetch,LookupMethod.Prefetch],Chosen(PrefetchMode.Auto,200_000,5000,64L<<20));
        Assert.Equal([LookupMethod.OneByOne,LookupMethod.OneByOne],Chosen(PrefetchMode.Never,200_000,5000,64L<<20));
        Assert.Equal([LookupMethod.Prefetch],Chosen(PrefetchMode.Always,1000,1,64L<<20));
        // 溢れていて、引くキーが多ければ、最初の区切りで割合を確かめてから全件を読む
        Assert.Equal([LookupMethod.Prefetch,LookupMethod.Scan],Chosen(PrefetchMode.Auto,200_000,100_000,7L<<20).Take(2));
        static LookupMethod[] Chosen(PrefetchMode prefetch,int rows,int batch,long memory){
            using var store=CommonStore.CreateTemporary(Limits(memory));
            using var data=store.CreatePartitioned<long,(long,long,long)>("rows",rows,prefetch);
            using var table=data.Create();
            for(var i=0L;i<rows;i++){
                table[i]=(i,i,i);
            }
            var keys=new long[batch];
            for(var i=0;i<batch;i++){
                keys[i]=i*7919L%rows;
            }
            var values=new (long,long,long)[batch];
            Assert.Equal(batch,table.TryGetValues(keys,values,new bool[batch]));
            for(var i=0;i<batch;i++){
                Assert.Equal((keys[i],keys[i],keys[i]),values[i]);
            }
            return table.LastLookup.Select(static step=>step.Method).ToArray();
        }
    }
    /// <summary>見込みと違ったら、次の区切りから処理を変える。</summary>
    [Fact,Trait("Category","Unit")]public void SwitchesWhenExpectationFails(){
        using var store=CommonStore.CreateTemporary(Limits(64L<<20));
        using var data=store.CreatePartitioned<long,(long,long,long)>("rows",200_000);
        using var table=data.Create();
        for(var i=0L;i<200_000;i++){
            table[i]=(i,i,i);
        }
        // 前半は無いキー、後半は有るキー
        var keys=new long[LookupChunk*4];
        for(var i=0;i<keys.Length;i++){
            if(i<LookupChunk*2){
                keys[i]=-1-i;
            }else{
                keys[i]=i;
            }
        }
        Assert.Equal(LookupChunk*2,table.TryGetValues(keys,new (long,long,long)[keys.Length],new bool[keys.Length]));
        Assert.Equal([LookupMethod.Prefetch,LookupMethod.OneByOne,LookupMethod.OneByOne,LookupMethod.Prefetch],table.LastLookup.Select(static step=>step.Method));
        Assert.Equal([true,false,true,false],table.LastLookup.Select(static step=>step.Missed));
    }
    private const int LookupChunk=4096;
    [Fact,Trait("Category","Unit")]public void HashSetAndSet(){
        using var store=CommonStore.CreateTemporary(Limits(64L<<20));
        using var numbersData=store.CreatePartitionedHashSet<int>();
        using var numbers=numbersData.Create();
        using var rowsData=store.CreatePartitionedSet<int,Row>();
        using var rows=rowsData.Create();
        for(var i=0;i<1000;i+=2){
            numbers.Add(i);
            rows.Add(new(i,i*2));
        }
        var keys=Enumerable.Range(0,1000).ToArray();
        foreach(var method in Methods){
            var found=new bool[1000];
            Assert.Equal(500,numbers.Contains(keys,found,method));
            Assert.All(keys,i=>Assert.Equal(i%2==0,found[i]));
            var values=new Row[1000];
            Assert.Equal(500,rows.TryGetValues(keys,values,found,method));
            Assert.All(keys.Where(static i=>i%2==0),i=>Assert.Equal(new(i,i*2),values[i]));
        }
        Assert.Throws<ArgumentException>(()=>numbers.Contains(keys,new bool[999]));
        Assert.Throws<ArgumentException>(()=>rows.TryGetValues(keys,new Row[999],new bool[1000]));
    }
    private readonly record struct Row(int Key,int Value):IRecord<int>;
}
