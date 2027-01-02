using Seamless.Execution;
namespace Test.Seamless.Linq;
using global::Seamless.Linq;
using Standard=global::System.Linq.Enumerable;
/// <summary>途中結果の検索表が、メモリの中でも、途中でファイルへ移っても、標準の LINQ と同じ結果になること。</summary>
[Trait("Category","Unit")]
public sealed class ScopedLookup{
    private const int Rows=3000;
    /// <summary>上限。1つ目はメモリに収まり、2つ目は途中で移り、3つ目はすぐに移る。</summary>
    public static readonly TheoryData<int> Limits=new(){64<<20,64<<10,4<<10};
    private static ExecutionScope Create(int memory)=>new(new(){MemoryLimitBytes=memory,TemporaryStorageLimitBytes=64<<20});
    private sealed class IgnoreCase:IEqualityComparer<string?>{
        public bool Equals(string? x,string? y)=>string.Equals(x,y,StringComparison.OrdinalIgnoreCase);
        // 違うキーのハッシュ値を重ねる
        public int GetHashCode(string value)=>value.Length;
    }
    private static void Check<TKey,TElement>(int memory,IEnumerable<(TKey Key,TElement Element)> source,IEqualityComparer<TKey>? comparer,TKey[] missing,bool spills=true){
        var rows=Standard.ToArray(source);
        var expected=Standard.ToArray(Standard.GroupBy(rows,static row=>row.Key,static row=>row.Element,comparer));
        using var scope=Create(memory);
        using(var target=ScopedLookup<TKey,TElement>.Create(scope,comparer)){
            foreach(var row in rows){
                target.Add(row.Key,row.Element);
            }
            Assert.Equal(spills&&memory<1<<20,scope.Budget.TemporaryStorageBytes!=0);
            var groups=Standard.ToArray(target.Groups());
            Assert.Equal(Standard.Select(expected,static group=>group.Key),Standard.Select(groups,static group=>group.Key));
            for(var i=0;i<expected.Length;i++){
                Assert.Equal<TElement>(expected[i],groups[i]);
                var found=target.FindGroup(expected[i].Key,out var identity);
                Assert.True(identity>=0);
                Assert.Equal(expected[i].Key,found!.Key);
                var elements=new List<TElement>();
                for(var at=target.FindFirst(expected[i].Key);at!=0;){
                    elements.Add(target.ReadNext(ref at));
                }
                Assert.Equal(expected[i],elements);
            }
            foreach(var key in missing){
                Assert.Equal(0,target.FindFirst(key));
                Assert.Null(target.FindGroup(key,out var identity));
                Assert.Equal(-1,identity);
            }
        }
        Assert.Equal(0,scope.Budget.MemoryBytes);
        Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
    }
    [Theory,MemberData(nameof(Limits))]public void Numbers(int memory)=>Check(memory,Standard.Select(Standard.Range(0,Rows),static i=>(i*7%1900,(long)i)),null,[-1,1900]);
    [Theory,MemberData(nameof(Limits))]public void DefaultComparer(int memory)=>Check(memory,Standard.Select(Standard.Range(0,Rows),static i=>((long)i*7%1900,"value "+i)),EqualityComparer<long>.Default,[-1,1900]);
    [Theory,MemberData(nameof(Limits))]public void Texts(int memory)=>Check(memory,Standard.Select(Standard.Range(0,Rows),static i=>("キー"+i%1900,i)),null,["","キー"]);
    [Theory,MemberData(nameof(Limits))]public void GivenComparer(int memory)=>Check(memory,Standard.Select(Standard.Range(0,Rows),static i=>{
        string? key="k"+i%211;
        if(i%13==0){
            key=null;
        }else if(i%2==0){
            key=key.ToUpperInvariant();
        }else{
        }
        return (key,new string('x',i%40));
    }),new IgnoreCase(),["","other"]);
    /// <summary>1つのキーに全部の行が集まるとき。</summary>
    [Theory,MemberData(nameof(Limits))]public void OneKey(int memory)=>Check(memory,Standard.Select(Standard.Range(0,Rows*3),static i=>(5,i)),null,[6]);
    /// <summary>比較器がないときは、そろえた形のバイトで比べる。等しい値は1つの組になり、キーは最初に出た元の値のまま。メモリの中でもファイルでも同じ。</summary>
    [Theory,MemberData(nameof(Limits))]public void KeysAreComparedByBytes(int memory){
        using var scope=Create(memory);
        using var target=ScopedLookup<decimal,int>.Create(scope,null);
        for(var i=0;i<Rows;i++){
            target.Add(1.0m,i);
            target.Add(1.00m,i);
        }
        var group=Assert.Single(target.Groups());
        Assert.Equal(decimal.GetBits(1.0m),decimal.GetBits(group.Key));
        Assert.Equal(Rows*2,Standard.Count(group));
        Assert.NotEqual(0,target.FindFirst(1m));
        Assert.Equal(decimal.GetBits(1.0m),decimal.GetBits(target.FindGroup(1.000m,out _)!.Key));
    }
    /// <summary>そろえる型のキーと要素を、途中でファイルへ移る量で足しても、組の分かれ方と、結果のキーと要素のバイトが変わらないこと。RecordGraph の保存形式でも同じ。</summary>
    [Theory,MemberData(nameof(Limits))]public void FirstOriginalKeys(int memory){
        CheckOriginals(memory,false);
        CheckOriginals(memory,true);
        // クラスのキーは、RecordGraph の形式だけが中身で比べる
        CheckOriginal(memory,true,static (i,second)=>new Price(i,second?i+0.00m:i),static key=>key.Id+" "+key.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
    private sealed class Price(int id,decimal value){
        public int Id{get;}=id;
        public decimal Value{get;}=value;
    }
    private static void CheckOriginals(int memory,bool graph){
        // 1件目と2件目は等しいが、バイトが違う
        CheckOriginal(memory,graph,static (i,second)=>second?i+0.00m:(decimal)i,static key=>string.Join(",",decimal.GetBits(key)));
        CheckOriginal(memory,graph,static (i,second)=>i==0?(second?-0.0:0.0):i==1?(second?-double.NaN:double.NaN):i,
            static key=>BitConverter.DoubleToInt64Bits(key).ToString());
        CheckOriginal(memory,graph,static (i,second)=>new DateTime(i+1L,second?DateTimeKind.Local:DateTimeKind.Unspecified),static key=>key.Ticks+" "+key.Kind);
        CheckOriginal(memory,graph,static (i,second)=>new DateTimeOffset(new DateTime(2026,1,1).AddMinutes(i+(second?540:0)),TimeSpan.FromHours(second?9:0)),
            static key=>key.Ticks+" "+key.Offset);
        CheckOriginal(memory,graph,static (i,second)=>new DateTimeOffset(new DateTime(2026,1,1).AddMinutes(i-(second?210:-840)),TimeSpan.FromMinutes(second?-210:840)),
            static key=>key.Ticks+" "+key.Offset);
        CheckOriginal<decimal?>(memory,graph,static (i,second)=>i==0?null:second?i+0.00m:(decimal)i,static key=>key is {} value?string.Join(",",decimal.GetBits(value)):"null");
        CheckOriginal(memory,graph,static (i,second)=>(i,second?1.00m:1m),static key=>key.Item1+" "+key.Item2.ToString(System.Globalization.CultureInfo.InvariantCulture));
        CheckOriginal(memory,graph,static (i,second)=>new{Id=i,Price=second?i+0.00m:(decimal)i},static key=>key.Id+" "+key.Price.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
    [global::Seamless.FLinq.LinqIntercept(false)]private static void CheckOriginal<TKey>(int memory,bool graph,Func<int,bool,TKey> create,Func<TKey,string> shape){
        const int keys=900;
        // 半分のキーは小数点なしの形が先、残りは後
        var rows=Standard.ToArray(Standard.Select(Standard.Range(0,keys*2),i=>create(i%keys,(i<keys)==(i%2!=0))));
        var expected=Standard.ToArray(Standard.Select(Standard.Range(0,keys),i=>shape(rows[i])));
        using var scope=Create(memory);
        if(graph){
            scope.Codecs.UseRecordGraphSerialization(scope.Budget);
        }else{
        }
        using(var target=ScopedLookup<TKey,(int Number,TKey Key)>.Create(scope,null)){
            for(var i=0;i<rows.Length;i++){
                target.Add(rows[i],(i,rows[i]));
            }
            Assert.Equal(memory<1<<20,scope.Budget.TemporaryStorageBytes!=0);
            var groups=Standard.ToArray(target.Groups());
            Assert.Equal(expected,Standard.Select(groups,group=>shape(group.Key)));
            for(var i=0;i<keys;i++){
                Assert.Equal([(i,expected[i]),(i+keys,shape(rows[i+keys]))],Standard.Select(groups[i],element=>(element.Number,shape(element.Key))));
                // 後に出た形で探しても見つかり、返るキーは最初の形
                Assert.Equal(expected[i],shape(target.FindGroup(rows[i+keys],out _)!.Key));
                Assert.NotEqual(0,target.FindFirst(rows[i+keys]));
            }
        }
        Assert.Equal(0,scope.Budget.MemoryBytes);
        Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
    }
    /// <summary>行よりずっと大きいキーと要素。</summary>
    [Fact]public void LargeRows()=>Check(1<<19,Standard.Select(Standard.Range(0,40),static i=>(new string((char)('a'+i%20),5000),new string('x',9000+i))),null,["a"]);
    /// <summary>ディスクの上限に達したら例外になり、借りたものを全部返す。</summary>
    [Fact]public void StopsAtDiskLimit(){
        using var scope=new ExecutionScope(new(){MemoryLimitBytes=4<<10,TemporaryStorageLimitBytes=100_000});
        using(var target=ScopedLookup<int,int>.Create(scope,null)){
            var added=0;
            var error=Assert.Throws<ResourceLimitException>(()=>{
                for(;added<100_000;added++){
                    target.Add(added,added);
                }
            });
            Assert.Equal(ResourceLimitKind.TemporaryStorage,error.Kind);
            Assert.InRange(scope.Budget.PeakTemporaryStorageBytes,50_000,100_000);
            // 入った分は、そのまま読める
            for(var i=0;i<added;i++){
                Assert.Equal(i,Assert.Single(target.FindGroup(i,out _)!));
            }
        }
        Assert.Equal(0,scope.Budget.MemoryBytes);
        Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
    }
    /// <summary>2つの組を交互に読んでも、それぞれ足した順に並ぶ。</summary>
    [Theory,MemberData(nameof(Limits))]public void InterleavedReads(int memory){
        using var scope=Create(memory);
        using var target=ScopedLookup<int,int>.Create(scope,null);
        for(var i=0;i<Rows;i++){
            target.Add(i%2,i);
        }
        var groups=Standard.ToArray(target.Groups());
        using var first=groups[0].GetEnumerator();
        using var second=groups[1].GetEnumerator();
        for(var i=0;i<Rows;i+=2){
            Assert.True(first.MoveNext());
            Assert.True(second.MoveNext());
            Assert.Equal(i,first.Current);
            Assert.Equal(i+1,second.Current);
        }
        Assert.False(first.MoveNext());
        Assert.False(second.MoveNext());
    }
    /// <summary>一時ファイルを置く場所を作れなければ例外になり、借りたものを全部返す。</summary>
    [Fact]public void ReturnsEverythingWhenTemporaryDirectoryCannotBeOpened(){
        var file=Path.Combine(Path.GetTempPath(),"scopedlookup-test-"+Guid.NewGuid().ToString("N"));
        File.WriteAllText(file,"");
        try{
            using var scope=new ExecutionScope(new(){MemoryLimitBytes=8192,TemporaryDirectory=file});
            using(var target=ScopedLookup<int,int>.Create(scope,null)){
                Assert.ThrowsAny<IOException>(()=>{
                    for(var i=0;i<500;i++){
                        target.Add(i%4,i);
                    }
                });
            }
            Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
            Assert.Equal(0,scope.Budget.MemoryBytes);
        }finally{
            File.Delete(file);
        }
    }
}
