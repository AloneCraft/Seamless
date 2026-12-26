using MemoryPack;
using Seamless.Execution;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless.Partitioned;
using global::Seamless.Collections.Partitioned;
/// <summary>列だけの更新。標準の辞書を手本に、行の更新、削除、途中まで進めた列挙と混ぜて確かめる。</summary>
public partial class ColumnSet{
    private static StoreLimits Limits(long memory)=>new(){MemoryBytes=memory,DiskBytes=1L<<30};
    /// <summary>列の組と、手本で同じ列だけを変える式。</summary>
    private sealed record Change<TValue>(ColumnSet<TValue> Columns,Func<TValue,TValue,TValue> Apply);
    private static void Follow<TKey,TValue>(long memory,int keys,int operations,Func<int,TKey> key,Func<Random,int,TValue> value,Change<TValue>[] changes,Func<TValue,string> show,bool spills) where TKey:notnull{
        var random=new Random(777);
        using var store=CommonStore.CreateTemporary(Limits(memory));
        using var data=store.CreatePartitioned<TKey,TValue>();
        using var target=data.Create();
        var model=new global::System.Collections.Generic.Dictionary<TKey,TValue>();
        var open=new List<(IEnumerator<KeyValuePair<TKey,TValue>> Reader,global::System.Collections.Generic.Dictionary<TKey,TValue> Left)>();
        for(var i=0;i<keys;i++){
            var first=value(random,i);
            target.Add(key(i),first);
            model.Add(key(i),first);
        }
        for(var turn=1;turn<=operations;turn++){
            var i=random.Next(keys*9/8);
            // 半分は一部のキーに寄せて、同じ行を何度も変える
            if(random.Next(2)==0){
                i%=keys/40;
            }
            var k=key(i);
            var action=random.Next(100);
            var next=value(random,i);
            if(action<65){
                var change=changes[random.Next(changes.Length)];
                var known=model.TryGetValue(k,out var before);
                Assert.Equal(known,target.Update(k,next,change.Columns));
                if(known){
                    model[k]=change.Apply(before!,next);
                }
            }else if(action<78){
                target[k]=next;
                model[k]=next;
            }else if(action<86){
                Assert.Equal(model.Remove(k),target.Remove(k));
            }else{
                Assert.Equal(model.TryGetValue(k,out var expected),target.TryGetValue(k,out var actual));
                if(model.ContainsKey(k)){
                    Assert.Equal(show(expected!),show(actual!));
                }
            }
            if(turn%(operations/16)==0){
                open.Add((target.GetEnumerator(),new(model)));
            }
            if(open.Count!=0&&turn%9==0){
                var at=random.Next(open.Count);
                if(!Advance(open[at],random.Next(keys/200),show)){
                    open.RemoveAt(at);
                }
            }
            if(open.Count>3){
                open[0].Reader.Dispose();
                open.RemoveAt(0);
            }
        }
        while(open.Count!=0){
            if(!Advance(open[^1],1000,show)){
                open.RemoveAt(open.Count-1);
            }
        }
        Assert.Equal(model.Count,target.Count);
        Assert.False(Advance((target.GetEnumerator(),new(model)),model.Count+1,show));
        foreach(var pair in model){
            Assert.Equal(show(pair.Value),show(target[pair.Key]));
        }
        Assert.Equal(spills,store.Budget.TemporaryStorageBytes>0);
        Assert.True(store.Budget.PeakMemoryBytes<=memory);
        target.Dispose();
        data.Dispose();
        Assert.Equal(0,store.Budget.MemoryBytes);
    }
    private static bool Advance<TKey,TValue>((IEnumerator<KeyValuePair<TKey,TValue>> Reader,global::System.Collections.Generic.Dictionary<TKey,TValue> Left) entry,int count,Func<TValue,string> show) where TKey:notnull{
        for(var n=0;n<count;n++){
            if(!entry.Reader.MoveNext()){
                Assert.Empty(entry.Left);
                entry.Reader.Dispose();
                return false;
            }
            Assert.True(entry.Left.Remove(entry.Reader.Current.Key,out var expected));
            Assert.Equal(show(expected!),show(entry.Reader.Current.Value));
        }
        return true;
    }
    private readonly record struct Numbers(byte Kind,long A,int B,decimal C,Guid D,short E,long F,long G,long H);
    private static Numbers NumbersOf(Random random,int i)=>new((byte)random.Next(256),random.NextInt64(),random.Next(),random.Next(),new(i,2,3,4,5,6,7,8,9,10,(byte)random.Next(256)),(short)random.Next(1000),random.NextInt64(),i,-i);
    private static Change<Numbers>[] NumberChanges<TKey>()=>[
        new(Dictionary<TKey,Numbers>.Columns(static n=>n.B),static (old,next)=>old with{B=next.B}),
        new(Dictionary<TKey,Numbers>.Columns(static n=>n.Kind,static n=>n.F),static (old,next)=>old with{Kind=next.Kind,F=next.F}),
        new(Dictionary<TKey,Numbers>.Columns(static n=>n.B,static n=>n.C,static n=>n.D),static (old,next)=>old with{B=next.B,C=next.C,D=next.D}),
    ];
    [MemoryPackable]internal readonly partial record struct Inner(int A,string? Text);
    [MemoryPackable]internal readonly partial record struct Customer(int Rank,string Name,string? Address,byte[]? Photo,decimal Balance,List<int>? Scores,Inner Inner,long? Updated);
    private static string? TextOf(Random random)=>random.Next(8) switch{
        0=>null,
        1=>"",
        2=>new string('あ',random.Next(60)),
        _=>new string((char)('a'+random.Next(26)),random.Next(120)),
    };
    private static Customer CustomerOf(Random random,int i){
        byte[]? photo=null;
        List<int>? scores=null;
        long? updated=null;
        if(random.Next(3)!=0){
            photo=new byte[random.Next(100)];
            random.NextBytes(photo);
            scores=new(new int[random.Next(5)]){i};
            updated=random.NextInt64();
        }
        return new(random.Next(),"name"+i+TextOf(random),TextOf(random),photo,random.Next(),scores,new(i,TextOf(random)),updated);
    }
    private static string Show(Customer c){
        var scores="null";
        if(c.Scores is not null){
            scores=string.Join(",",c.Scores);
        }
        return $"{c.Rank}|{c.Name}|{c.Address??"null"}|{(c.Photo is null?"null":Convert.ToHexString(c.Photo))}|{c.Balance}|{scores}|{c.Inner}|{c.Inner.Text is null}|{c.Updated}";
    }
    private static Change<Customer>[] CustomerChanges<TKey>()=>[
        new(Dictionary<TKey,Customer>.Columns(static c=>c.Balance),static (old,next)=>old with{Balance=next.Balance}),
        new(Dictionary<TKey,Customer>.Columns(static c=>c.Address),static (old,next)=>old with{Address=next.Address}),
        new(Dictionary<TKey,Customer>.Columns(static c=>c.Photo,static c=>c.Updated,static c=>c.Name),static (old,next)=>old with{Photo=next.Photo,Updated=next.Updated,Name=next.Name}),
        new(Dictionary<TKey,Customer>.Columns(static c=>c.Scores,static c=>c.Inner,static c=>c.Balance,static c=>c.Address),static (old,next)=>old with{Scores=next.Scores,Inner=next.Inner,Balance=next.Balance,Address=next.Address}),
    ];
    [Fact,Trait("Category","Unit")]public void FixedRowsInMemory()=>Follow<int,Numbers>(64L<<20,20_000,200_000,static i=>i*31,NumbersOf,NumberChanges<int>(),static n=>n.ToString(),false);
    [Fact,Trait("Category","Unit")]public void FixedRowsOverMemory()=>Follow<int,Numbers>(6L<<20,80_000,150_000,static i=>i*31,NumbersOf,NumberChanges<int>(),static n=>n.ToString(),true);
    /// <summary>キーが文字列なので、参照を含まない値も、長さの変わる行に入る。</summary>
    [Fact,Trait("Category","Unit")]public void FixedValuesWithTextKeys()=>Follow<string,Numbers>(64L<<20,10_000,100_000,static i=>"key"+i,NumbersOf,NumberChanges<string>(),static n=>n.ToString(),false);
    [Fact,Trait("Category","Unit")]public void TextRowsInMemory()=>Follow<int,Customer>(128L<<20,10_000,150_000,static i=>i*31,CustomerOf,CustomerChanges<int>(),Show,false);
    [Fact,Trait("Category","Unit")]public void TextRowsOverMemory()=>Follow<string,Customer>(8L<<20,30_000,80_000,static i=>"key"+i,CustomerOf,CustomerChanges<string>(),Show,true);
    // ---- キーを含む行 ----
    [MemoryPackable]internal readonly partial record struct Product(int Id,string Name,string? Note,long Stock):global::Seamless.Collections.IRecord<int>{
        [MemoryPackIgnore]public int Key{get=>this.Id;init=>this.Id=value;}
    }
    [MemoryPackable]internal readonly partial record struct LineKey(string Order,int Line);
    [MemoryPackable]internal readonly partial record struct OrderLine(string? Note,int Line,long Quantity,string Order):global::Seamless.Collections.IRecord<LineKey>{
        [MemoryPackIgnore]public LineKey Key{
            get=>new(this.Order,this.Line);
            init=>(this.Order,this.Line)=(value.Order,value.Line);
        }
    }
    [MemoryPackable]internal readonly partial record struct Computed(int High,int Low,string Text):global::Seamless.Collections.IRecord<int>{
        [MemoryPackIgnore]public int Key{
            get=>this.High*1000+this.Low;
            init=>throw new NotSupportedException();
        }
    }
    [MemoryPackable]internal readonly partial record struct Trimmed(string Name,int Value):global::Seamless.Collections.IRecord<string>{
        [MemoryPackIgnore]public string Key{
            get=>this.Name.Trim();
            init=>throw new NotSupportedException();
        }
    }
    private readonly record struct Account(long Balance,int Id,int Kind):global::Seamless.Collections.IRecord<int>{
        [MemoryPackIgnore]public int Key{get=>this.Id;init=>this.Id=value;}
    }
    [Fact,Trait("Category","Unit")]public void Records(){
        using var store=CommonStore.CreateTemporary(Limits(64L<<20));
        using var productData=store.CreatePartitionedSet<int,Product>();
        using var products=productData.Create();
        using var lineData=store.CreatePartitionedSet<LineKey,OrderLine>();
        using var lines=lineData.Create();
        using var accountData=store.CreatePartitionedSet<int,Account>();
        using var accounts=accountData.Create();
        var name=Set<int,Product>.Columns(static p=>p.Name,static p=>p.Id);
        var quantity=Set<LineKey,OrderLine>.Columns(static l=>l.Quantity,static l=>l.Note);
        var balance=Set<int,Account>.Columns(static a=>a.Balance);
        for(var i=0;i<500;i++){
            products.Add(new(i,"p"+i,"note"+i,i));
            lines.Add(new("n"+i,i,i,"order"+i/10));
            accounts.Add(new(i,i,i));
        }
        using var before=lines.GetEnumerator();
        for(var i=0;i<500;i++){
            Assert.True(products.Update(new(i,"renamed product "+i,"ignored",-1),name));
            Assert.True(lines.Update(new(null,i,i*2,"order"+i/10),quantity));
            Assert.True(accounts.Update(new(i*3,i,-1),balance));
        }
        Assert.False(products.Update(new(500,"","",0),name));
        for(var i=0;i<500;i++){
            Assert.True(products.TryGetValue(i,out var product));
            Assert.Equal(new(i,"renamed product "+i,"note"+i,i),product);
            Assert.True(lines.TryGetValue(new("order"+i/10,i),out var line));
            Assert.Equal(new(null,i,i*2,"order"+i/10),line);
            Assert.True(accounts.TryGetValue(i,out var account));
            Assert.Equal(new(i*3,i,i),account);
        }
        var seen=0;
        while(before.MoveNext()){
            var line=before.Current;
            Assert.Equal(new("n"+line.Line,line.Line,line.Line,"order"+line.Line/10),line);
            seen++;
        }
        Assert.Equal(500,seen);
    }
    /// <summary>計算で作るキーの行も読み書きできる。キーを変えてしまう列は、更新する列に指定できない。</summary>
    [Fact,Trait("Category","Unit")]public void ComputedKeys(){
        using var store=CommonStore.CreateTemporary(Limits(64L<<20));
        using var data=store.CreatePartitionedSet<int,Computed>();
        using var set=data.Create();
        using var trimmedData=store.CreatePartitionedSet<string,Trimmed>();
        using var trimmed=trimmedData.Create();
        for(var i=0;i<100;i++){
            set.Add(new(i,i*2,"t"+i));
            trimmed.Add(new(" "+i+" ",i));
        }
        var text=Set<int,Computed>.Columns(static c=>c.Text);
        for(var i=0;i<100;i++){
            Assert.True(set.Update(new(i,i*2,"longer text "+i),text));
            Assert.True(set.TryGetValue(i*1002,out var row));
            Assert.Equal(new(i,i*2,"longer text "+i),row);
            Assert.True(trimmed.TryGetValue(i.ToString(),out var spaced));
            Assert.Equal(new(" "+i+" ",i),spaced);
        }
        Assert.Throws<NotSupportedException>(static ()=>Set<int,Computed>.Columns(static c=>c.Low));
        Assert.Throws<NotSupportedException>(static ()=>Set<string,Trimmed>.Columns(static t=>t.Name));
    }
    [MemoryPackable]internal partial class Shared{
        public int Value{get;set;}
    }
    [MemoryPackable]internal partial record struct Hidden(string Text){
        [MemoryPackIgnore]public int Cache{get;set;}
    }
    [Fact,Trait("Category","Unit")]public void Unsupported(){
        Assert.Throws<NotSupportedException>(static ()=>Dictionary<int,Shared>.Columns(static s=>s.Value));
        Assert.Throws<NotSupportedException>(static ()=>Dictionary<int,Hidden>.Columns(static h=>h.Text));
        Assert.Throws<NotSupportedException>(static ()=>Dictionary<int,string>.Columns(static s=>s.Length));
        Assert.Throws<ArgumentException>(static ()=>Dictionary<int,Numbers>.Columns());
        Assert.Throws<ArgumentException>(static ()=>Dictionary<int,Numbers>.Columns(static n=>n.A+1));
        Assert.Throws<ArgumentException>(static ()=>Dictionary<int,Customer>.Columns(static c=>c.Inner.A));
        using var store=CommonStore.CreateTemporary(Limits(64L<<20));
        using var data=store.CreatePartitioned<int,Hidden>();
        using var hidden=data.Create();
        hidden[1]=new("a"){Cache=5};
        Assert.Equal(new("a"),hidden[1]);
        // 同じ行の型でも、キーの置き方が違う集合の列の組は使えない
        using var productData=store.CreatePartitioned<int,Product>();
        using var products=productData.Create();
        Assert.Throws<ArgumentException>(()=>products.Update(1,default,Set<int,Product>.Columns(static p=>p.Name)));
    }
}
