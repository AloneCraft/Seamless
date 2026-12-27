using System.Collections.Immutable;
using System.Numerics;
using System.Text;
using MemoryPack;
using Seamless.Collections;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless.Partitioned;
using global::Seamless.Collections.Partitioned;
/// <summary>独自の保存先は、行とキーを決めた形で置く。結果は、メモリの形と MemoryPack で置いていたときと変わらない。</summary>
[Trait("Category","Unit")]
public sealed partial class SavedForm{
    private const string Lone="a\uD800b";
    private static readonly DateTimeOffset NewYork=new(2026,12,26,1,2,3,TimeSpan.FromHours(-5));
    [MemoryPackable]internal sealed partial record Item(int Code,string? Name,DateTimeOffset At);
    [MemoryPackable]internal readonly partial record struct Part(string? Name,byte Flag,DateTimeOffset At);
    [MemoryPackable]internal readonly partial record struct Line(int Number,string? Name,DateTimeOffset At,byte[]? Bytes,int[]? Codes,string?[]? Names,Item? Item,Part Part,Part? Optional,DateTimeOffset?[]? Times,Item?[]? Items);
    /// <summary>形を決められない列を持つ行。</summary>
    [MemoryPackable]internal readonly partial record struct Mixed(int Number,Complex Place,List<string>? Names,string? Text);
    internal readonly record struct Dated(int Key,DateTimeOffset At,decimal Price,DateTimeOffset? Ended,int Count,long Total):IRecord<int>;
    /// <summary>日時がキーの先頭でない所にある行。</summary>
    internal readonly record struct Daily(byte Kind,long Total,DateTimeOffset At):IRecord<(DateTimeOffset,byte)>{
        public (DateTimeOffset,byte) Key{get=>(this.At,this.Kind);init=>throw new NotSupportedException();}
    }
    internal readonly record struct ByTime(byte Kind,DateTimeOffset Key,int Number):IRecord<DateTimeOffset>;
    internal readonly record struct ByWhole(byte Kind,DateTimeOffset At):IRecord<ByWhole>{
        public ByWhole Key{get=>this;init=>throw new NotSupportedException();}
    }
    internal readonly record struct Computed(DateTimeOffset At,int Number):IRecord<int>{
        public int Key{get=>-this.Number;init=>throw new NotSupportedException();}
    }
    /// <summary>時差まで比べる日時。</summary>
    internal readonly record struct Exact(byte Kind,DateTimeOffset At){
        public bool Equals(Exact other)=>this.Kind==other.Kind&&this.At.EqualsExact(other.At);
        public override int GetHashCode()=>0;
    }
    /// <summary>文字列のキーと列が、数の列の間にある行。</summary>
    [MemoryPackable]internal readonly partial record struct Around(long First,string Key,long Second,string Text,long Third):IRecord<string>;
    [MemoryPackable]internal readonly partial record struct Named(string Key,string? Text,DateTimeOffset At,int Number):IRecord<string>;
    private static string KeyHex<T>(T key)=>Convert.ToHexString(SavedForm<T>.EncodeKey(ref key));
    private static string Hex(string text)=>text.Replace(" ","");
    /// <summary>形そのもの。変えると、保存した表が読めなくなる。</summary>
    [Fact]public void EncodeKey(){
        // 可変長のキーは、長さ4バイトと中身。null は長さ -1
        Assert.Equal(Hex("FFFFFFFF"),KeyHex<string?>(null));
        Assert.Equal(Hex("00000000"),KeyHex(""));
        Assert.Equal(Hex("03000000 E38182"),KeyHex("あ"));
        Assert.Equal(Hex("04000000 F09F9880"),KeyHex("\U0001F600"));
        Assert.Equal(Hex("FFFFFFFF"),KeyHex<byte[]?>(null));
        Assert.Equal(Hex("00000000"),KeyHex(Array.Empty<byte>()));
        Assert.Equal(Hex("08000000 01000000 02000000"),KeyHex(new[]{1,2}));
        // 長さの決まった列、可変長の列ごとの長さ、中身の順
        Assert.Equal(Hex("02000000 01000000 FFFFFFFF 61"),KeyHex(("a",2,(string?)null)));
        // 要素が参照を含む配列は、件数、要素ごとの終わり、要素
        Assert.Equal(Hex("15000000 02000000 05000000 09000000 01000000 61 FFFFFFFF"),KeyHex(new string?[]{"a",null}));
        // クラスは、全体の長さと中の列
        Assert.Equal(Hex("19000000 07000000 0000000000000000 0000 000000000000 01000000 61"),KeyHex(new Item(7,"a",DateTimeOffset.MinValue)));
        // 長さの決まったキーは、決めた形のまま
        Assert.Equal(Hex("01000000"),KeyHex(1));
        Assert.Equal(Hex("0100000000000000 0000000000000000 0000 000000000000"),KeyHex(((byte)1,DateTimeOffset.MinValue)));
    }
    [Fact]public void Encoding(){
        Assert.Equal("SavedValue",SavedForm<int>.Encoding);
        Assert.Equal("SavedValue",SavedForm<Dated>.Encoding);
        Assert.Equal("SavedRow",SavedForm<string>.Encoding);
        Assert.Equal("SavedRow",SavedForm<Line>.Encoding);
        Assert.Equal("SavedRow",SavedForm<KeyValuePair<string,Item>>.Encoding);
        Assert.Equal("MemoryPack",SavedForm<Complex>.Encoding);
        Assert.Equal("MemoryPack",SavedForm<List<int>>.Encoding);
        Assert.Equal("MemoryPack",SavedForm<(string,Complex)>.Encoding);
        Assert.Equal("MemoryPack",SavedForm<Complex[]>.Encoding);
        // メモリの並びと同じ型だけを、そのまま写す
        Assert.True(SavedForm<int>.IsMemory);
        Assert.True(SavedForm<KeyValuePair<int,long>>.IsMemory);
        // 組は、.NET が列を並べ替える。バイトを写すだけで済む
        Assert.False(SavedForm<(int,long)>.IsMemory);
        Assert.True(SavedForm<(int,long)>.IsCopied);
        Assert.False(SavedForm<Dated>.IsCopied);
        Assert.False(SavedForm<Dated>.IsMemory);
    }
    /// <summary>形の記録。決められない型には MemoryPack と書く。</summary>
    [Fact]public void Shape(){
        var line=StoredShape.OfDictionary<string,Mixed>();
        Assert.Equal("SavedRow",line.Key.Encoding);
        Assert.Equal("SavedRow",line.Row!.Encoding);
        Assert.Equal(["System.Int32","MemoryPack:System.Numerics.Complex","MemoryPack:System.Collections.Generic.List<System.String>","System.String"],line.Row.Columns.Select(static column=>column.Type));
        Assert.Equal([0,4,20,28],line.Row.Columns.Select(static column=>column.At!.Value));
        Assert.All(line.Row.Samples,static sample=>Assert.True(sample.Reads));
        Assert.Equal("MemoryPack",StoredShape.OfHashSet<Complex>().Key.Encoding);
        Assert.Null(StoredShape.OfHashSet<Complex>().Row);
        var set=StoredShape.OfSet<string,Named>();
        Assert.Equal(["Key:System.String","System.String","System.DateTimeOffset","System.Int32"],set.Row!.Columns.Select(static column=>column.Type));
        // キーが null の行は作れないので、見本の1つ目は書き出せないことがある
        Assert.All(set.Row.Samples,static sample=>Assert.True(sample.Reads));
        var dated=StoredShape.OfSet<int,Dated>();
        Assert.Equal("SavedValue",dated.Row!.Encoding);
        Assert.Equal([0,8,24,40,64,72],dated.Row.Columns.Select(static column=>column.At!.Value));
        Assert.All(dated.Row.Samples,static sample=>Assert.True(sample.Reads));
        Assert.Null(dated.Difference(StoredShape.OfSet<int,Dated>()));
    }
    private static Line LineOf(int i){
        switch(i%4){
            case 0:
                return new(i,null,default,null,null,null,null,default,null,null,null);
            case 1:
                return new(i,"",NewYork,[],[],[],new(i,"",NewYork),new("",1,NewYork),new Part(null,0,default),[],[]);
            case 2:
                return new(i,"日本語"+i,NewYork.AddDays(i),[1,2,3],[i,-i],["",null,"絵文字\U0001F600"],new(i,"名前",NewYork),new("部品",2,NewYork),new Part("\U0001F600",3,NewYork),[NewYork,null],[new(1,"a",NewYork),null]);
            default:
                return new(i,"name"+i,NewYork,[(byte)i],[i],["x"],new(i,null,default),new(null,9,default),new Part("",0,default),[null],[null,new(2,null,default)]);
        }
    }
    /// <summary>配列は同じ物かで比べるので、中身まで比べる。保存先は、行の日時を世界標準時にそろえる。</summary>
    private static void Same<T>(T expected,T actual)=>Assert.True(RowSamples.Same(StoredValue<T>.Normalize(expected),actual),expected+" "+actual);
    /// <summary>
    /// 読む先に、選ばなかった列（文字列や、先に戻したキー）が挟まっていても壊さない。
    /// キーと値の両方に日時がある組は、列挙でも引いても、時差まで同じ値になる。
    /// </summary>
    [Fact]public void Between(){
        using var store=StoreExtensions.Create(64L<<20);
        using var names=store.CreatePartitionedSet<string,Around>();
        using var named=names.Create();
        using var pairs=store.CreatePartitioned<(byte,DateTimeOffset),Exact>();
        using var pair=pairs.Create();
        for(var i=0;i<100;i++){
            named.Add(new(i,"行"+i,-i,"値"+i,i*3L));
            pair.Add(((byte)i,NewYork.AddDays(i)),new((byte)(i+1),NewYork.AddHours(i)));
        }
        GC.Collect();
        for(var i=0;i<100;i++){
            Assert.True(named.TryGetValue("行"+i,out var found));
            Assert.Equal(new Around(i,"行"+i,-i,"値"+i,i*3L),found);
            Assert.Equal(new Exact((byte)(i+1),NewYork.AddHours(i)),pair[((byte)i,NewYork.AddDays(i))]);
        }
        Assert.Equal(Enumerable.Range(0,100).Select(static i=>new Around(i,"行"+i,-i,"値"+i,i*3L)),named.OrderBy(static row=>row.First));
        Assert.Equal(Enumerable.Range(0,100).Select(static i=>KeyValuePair.Create(((byte)i,NewYork.AddDays(i)),new Exact((byte)(i+1),NewYork.AddHours(i)))),pair.OrderBy(static item=>item.Key.Item1));
    }
    /// <summary>どの列も、足したとおりに読める。溢れても、列だけを変えても同じ。</summary>
    [Fact]public void Rows(){
        const int Count=20_000;
        using var store=StoreExtensions.Create(2L<<20);
        using var data=store.CreatePartitioned<string,Line>();
        using var target=data.Create();
        for(var i=0;i<Count;i++){
            target.Add("行"+i,LineOf(i));
        }
        Assert.True(StoreExtensions.HasSpilled(store));
        var columns=Dictionary<string,Line>.Columns(static row=>row.At,static row=>row.Item,static row=>row.Names,static row=>row.Optional,static row=>row.Codes);
        for(var i=0;i<Count;i+=3){
            Assert.True(target.Update("行"+i,LineOf(i+1),columns));
        }
        for(var i=0;i<Count;i++){
            var expected=LineOf(i);
            if(i%3==0){
                var other=LineOf(i+1);
                expected=expected with{At=other.At,Item=other.Item,Names=other.Names,Optional=other.Optional,Codes=other.Codes};
            }else{
            }
            Assert.True(target.TryGetValue("行"+i,out var found));
            Same(expected,found);
        }
    }
    [Fact]public void PackedColumns(){
        using var store=StoreExtensions.Create();
        using var data=store.CreatePartitioned<Complex,Mixed>();
        using var target=data.Create();
        for(var i=0;i<100;i++){
            target.Add(new(i,-i),new(i,new(i,2),["a"+i],"b"+i));
        }
        target.Add(new(-1,0),new(0,default,null,null));
        Assert.True(target.Update(new(5,-5),new(9,new(8,7),null,"new"),Dictionary<Complex,Mixed>.Columns(static row=>row.Place,static row=>row.Names)));
        for(var i=0;i<100;i++){
            var expected=new Mixed(i,new(i,2),["a"+i],"b"+i);
            if(i==5){
                expected=expected with{Place=new(8,7),Names=null};
            }else{
            }
            Same(expected,target[new(i,-i)]);
        }
        Same(new Mixed(0,default,null,null),target[new(-1,0)]);
    }
    /// <summary>null と空は違うキー。</summary>
    [Fact]public void DistinctKeys(){
        Check<string?>(null,"","\0"," ","日本語","\U0001F600","\u3042","\u3042\u3044");
        Check<Item?>(null,new(0,null,default),new(0,"",default),new(0,"日本",default),new(1,"",NewYork));
        Check<(string?,string?)>((null,null),("",null),(null,""),("",""),("a","bc"),("ab","c"));
        Check<Part>(default,new("",0,default),new("",0,NewYork),new("",1,NewYork));
        Check<ValueTuple<Part?>>(new((Part?)null),new(default(Part)),new(new Part("",0,default)));
        Check<DateTimeOffset>(default,NewYork,NewYork.AddTicks(1));
        static void Check<T>(params T[] keys){
            using var store=StoreExtensions.Create();
            using var data=store.CreatePartitionedHashSet<T>("set");
            using var target=data.Create();
            using var pairs=store.CreatePartitioned<T,int,RangeLock>("pairs");
            using var values=pairs.BeginWrite();
            for(var i=0;i<keys.Length;i++){
                Assert.False(target.Contains(keys[i]));
                Assert.True(target.Add(keys[i]));
                values.Add(keys[i],i);
            }
            Assert.Equal(keys.Length,target.Count);
            for(var i=0;i<keys.Length;i++){
                Assert.False(target.Add(keys[i]));
                Assert.Equal(i,values[keys[i]]);
            }
            Assert.Equal(keys.ToHashSet(),target.ToHashSet());
            var found=new int[keys.Length];
            var hits=new bool[keys.Length];
            Assert.Equal(keys.Length,values.TryGetValues(keys,found,hits,LookupMethod.Prefetch));
            Assert.Equal(Enumerable.Range(0,keys.Length),found);
            foreach(var key in keys){
                Assert.True(target.Remove(key));
            }
            Assert.Empty(target);
        }
    }
    /// <summary>配列は、中身が同じなら同じキー。</summary>
    [Fact]public void ArrayKeys(){
        using var store=StoreExtensions.Create();
        using var data=store.CreatePartitionedHashSet<string?[]?>();
        using var target=data.Create();
        Assert.True(target.Add(null));
        Assert.True(target.Add([]));
        Assert.True(target.Add([null]));
        Assert.True(target.Add([""]));
        Assert.True(target.Add(["a","日本"]));
        Assert.False(target.Add(["a","日本"]));
        Assert.True(target.Contains([]));
        Assert.True(target.Contains([null]));
        Assert.False(target.Contains([null,null]));
        Assert.Equal(5,target.Count);
    }
    /// <summary>対になっていない代用文字は、別の文字に置き換えずに例外にする。表は変わらない。</summary>
    [Fact]public void LoneSurrogatesAreRefused(){
        Follow<SingleUser>();
        Follow<RangeLock>();
        static void Follow<TLock>() where TLock:struct,ILockStrategy{
            using var store=StoreExtensions.Create();
            using var data=store.CreatePartitioned<string,Line,TLock>("rows");
            using var target=data.BeginWrite();
            var row=LineOf(2);
            target.Add("a",row);
            Assert.Throws<ArgumentException>(()=>target.Add(Lone,row));
            Assert.Throws<ArgumentException>(()=>target.ContainsKey(Lone));
            Assert.Throws<ArgumentException>(()=>target.Remove(Lone));
            foreach(var broken in new[]{row with{Name=Lone},row with{Names=["x",Lone]},row with{Item=new(1,Lone,default)},row with{Optional=new Part(Lone,0,default)}}){
                Assert.Throws<ArgumentException>(()=>target.Add("b",broken));
                Assert.Throws<ArgumentException>(()=>target["a"]=broken);
                Assert.Throws<ArgumentException>(()=>target.Update("a",broken,Dictionary<string,Line>.Columns(static each=>each.Number,static each=>each.Name,static each=>each.Names,static each=>each.Item,static each=>each.Optional)));
            }
            Assert.Equal(1,target.Count);
            Assert.False(target.ContainsKey("b"));
            Same(row,target["a"]);
        }
    }
    /// <summary>MemoryPack で書く型も、対になっていない代用文字を置き換えない。</summary>
    [Fact]public void LoneSurrogatesInPackedTypes(){
        using var store=StoreExtensions.Create();
        using var data=store.CreatePartitioned<string,Mixed>();
        using var target=data.Create();
        Assert.ThrowsAny<Exception>(()=>target.Add("a",new(1,default,[Lone],"text")));
        Assert.Empty(target);
    }
    private static Dated DatedOf(int i){
        DateTimeOffset? ended=null;
        if(i%3!=0){
            ended=NewYork.AddMinutes(i).ToUniversalTime();
        }else{
        }
        return new(i,NewYork.AddSeconds(i).ToUniversalTime(),i+0.25m,ended,-i,long.MaxValue-i);
    }
    /// <summary>変換の要る固定長の行。溢れても、列だけを変えても、列挙の途中で変えても同じ。</summary>
    [Fact]public void ConvertedRows(){
        const int Count=60_000;
        using var store=StoreExtensions.Create(2L<<20);
        using var data=store.CreatePartitionedSet<int,Dated>();
        using var target=data.Create();
        for(var i=0;i<Count;i++){
            Assert.True(target.Add(DatedOf(i)));
        }
        Assert.True(StoreExtensions.HasSpilled(store));
        var columns=Set<int,Dated>.Columns(static row=>row.At,static row=>row.Ended,static row=>row.Count);
        for(var i=0;i<Count;i++){
            if(i%5<3){
                Assert.True(target.Update(Changed(DatedOf(i)),columns));
            }else{
            }
        }
        for(var i=0;i<Count;i++){
            Assert.True(target.TryGetValue(i,out var found));
            if(i%5<3){
                Assert.Equal(Changed(DatedOf(i)),found);
            }else{
                Assert.Equal(DatedOf(i),found);
            }
        }
        // 開いた後の変更は、列挙に見えない
        using var roomy=StoreExtensions.Create();
        using var small=roomy.CreatePartitionedSet<int,Dated>();
        using var rows=small.Create();
        for(var i=0;i<1000;i++){
            Assert.True(rows.Add(DatedOf(i)));
        }
        var seen=0;
        foreach(var row in rows){
            Assert.True(rows.Update(Changed(DatedOf(seen)),columns));
            Assert.True(rows.Update(Changed(DatedOf(999-seen)),Set<int,Dated>.Columns(static each=>each.Ended)));
            Assert.Equal(DatedOf(row.Key),row);
            seen++;
        }
        Assert.Equal(1000,seen);
        Assert.All(rows,static row=>Assert.Equal(Changed(DatedOf(row.Key)),row));
        static Dated Changed(Dated row)=>row with{At=row.At.AddYears(1),Ended=null,Count=5};
    }
    /// <summary>変換して置いた行から、キーだけを読む道。</summary>
    [Fact]public void ConvertedKeys(){
        Check<(DateTimeOffset,byte),Daily>(static i=>new((byte)i,i,NewYork.AddMinutes(i/256)));
        Check<DateTimeOffset,ByTime>(static i=>new((byte)i,NewYork.AddMinutes(i),i));
        Check<ByWhole,ByWhole>(static i=>new((byte)i,NewYork.AddMinutes(i/256)));
        Check<int,Computed>(static i=>new(NewYork,i));
        static void Check<TKey,TRecord>(Func<int,TRecord> create) where TRecord:struct,IRecord<TKey>{
            Assert.False(SavedForm<TRecord>.IsMemory);
            const int Count=80_000;
            using var store=StoreExtensions.Create(2L<<20);
            using var data=store.CreatePartitionedSet<TKey,TRecord>();
            using var target=data.Create();
            for(var i=0;i<Count;i++){
                Assert.True(target.Add(create(i)));
            }
            Assert.True(StoreExtensions.HasSpilled(store));
            for(var i=0;i<Count;i+=3){
                Assert.False(target.Add(create(i)));
                Assert.True(target.TryGetValue(create(i).Key,out var found));
                Assert.Equal(create(i),found);
            }
            Assert.False(target.ContainsKey(create(Count).Key));
            var stored=0;
            foreach(var row in target.ReadStoredRows()){
                Assert.True(target.ContainsKeyBytes(row.Key));
                stored++;
            }
            Assert.Equal(Count,stored);
        }
    }
    [Fact]public void OwnEqualityKeepsOffset(){
        using var store=StoreExtensions.Create();
        using var data=store.CreatePartitionedHashSet<Exact>();
        using var target=data.Create();
        Assert.True(target.Add(new(1,NewYork)));
        Assert.True(target.Add(new(1,NewYork.ToUniversalTime())));
        Assert.False(target.Add(new(1,NewYork)));
        Assert.Equal([TimeSpan.FromHours(-5),TimeSpan.Zero],target.Select(static each=>each.At.Offset).Order());
    }
    /// <summary>書きかけの行を日時に直して例外になることがない。読んだ行は、必ずどれか1回の書き込みの値。</summary>
    [Fact]public void ReadsDuringWrites(){
        using var store=StoreExtensions.Create();
        using var data=store.CreatePartitioned<int,(DateTimeOffset,long,DateTimeOffset),RangeLock>("rows");
        const int Keys=4;
        using(var target=data.BeginWrite()){
            for(var i=0;i<Keys;i++){
                target.Add(i,Row(0));
            }
        }
        var stops=false;
        var workers=Enumerable.Range(0,3).Select(number=>Task.Run(()=>{
            if(number==0){
                using var target=data.BeginWrite();
                for(var i=0;i<300_000;i++){
                    target[i%Keys]=Row(i%2);
                }
                Volatile.Write(ref stops,true);
            }else{
                using var target=data.BeginRead();
                while(!Volatile.Read(ref stops)){
                    for(var i=0;i<Keys;i++){
                        Assert.True(target.TryGetValue(i,out var found));
                        Assert.Equal(Row((int)found.Item2),found);
                    }
                }
            }
        })).ToArray();
        Task.WaitAll(workers);
        static (DateTimeOffset,long,DateTimeOffset) Row(int number){
            if(number==0){
                return (DateTimeOffset.MinValue,0,DateTimeOffset.MinValue);
            }else{
                return (DateTimeOffset.MaxValue,1,NewYork.ToUniversalTime());
            }
        }
    }
    /// <summary>行を書いている途中で、MemoryPack が呼んだ利用者の処理が別の表を使っても、書きかけの行を壊さない。</summary>
    [Fact]public void NestedWrites(){
        using var store=StoreExtensions.Create();
        using var inner=store.CreatePartitioned<string,string>("inner");
        using var words=inner.Create();
        using var data=store.CreatePartitioned<string,Outer>("outer");
        using var target=data.Create();
        Busy.Run=()=>words["きー"]=new string('z',2000);
        try{
            for(var i=0;i<10;i++){
                target.Add("key"+i,new("name"+i,new(){Number=i},"last"+i));
            }
        }finally{
            Busy.Run=null;
        }
        for(var i=0;i<10;i++){
            var found=target["key"+i];
            Assert.Equal(("name"+i,i,"last"+i),(found.First,found.Busy.Number,found.Last));
        }
        Assert.Equal(new string('z',2000),words["きー"]);
    }
    [MemoryPackable]internal readonly partial record struct Outer(string First,Busy Busy,string Last);
    [MemoryPackable]internal sealed partial class Busy{
        [ThreadStatic]internal static Action? Run;
        public int Number{get;set;}
        [MemoryPackOnSerializing]private void Start()=>Run?.Invoke();
    }
    /// <summary>重なった列は、中の型にあっても断る。.NET の型は中を調べずに MemoryPack で書く。</summary>
    [Fact]public void Refusal(){
        using var store=StoreExtensions.Create();
        Assert.Contains("重なっている",Assert.Throws<NotSupportedException>(()=>store.CreatePartitionedHashSet<(int,RecordKey.OverlappedKey)>()).Message);
        Assert.Contains("重なっている",Assert.Throws<NotSupportedException>(()=>store.CreatePartitioned<int,RecordKey.OverlappedKey?>()).Message);
        Assert.Contains("重なっている",Assert.Throws<NotSupportedException>(()=>store.CreatePartitioned<string,RecordKey.OverlappedKey[]>()).Message);
        foreach(var type in new[]{typeof(Complex),typeof(Vector4),typeof(Rune),typeof(List<string>),typeof(ImmutableArray<int>),typeof(System.Data.SqlTypes.SqlDecimal)}){
            Assert.Null(global::Seamless.Collections.Partitioned.SavedForm.Refusal(type));
            Assert.False(global::Seamless.Collections.Partitioned.SavedForm.IsDecided(type));
        }
    }
}
