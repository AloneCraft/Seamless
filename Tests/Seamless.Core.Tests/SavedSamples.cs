using MemoryPack;
using Seamless.Collections.Partitioned;
using Seamless.Collections.Persisted;
using Seamless.Execution;
using RowSamples=Seamless.Collections.RowSamples;
using StoreType=Seamless.Execution.Store;
namespace Test.Seamless;
/// <summary>
/// リポジトリに置いた、前の .NET で作った見本の保存を読む。見本の作り方は <see cref="SavedSampleFiles"/>。
/// 置いた見本を読めなくなるので、ここの行の型と値は変えない。
/// </summary>
public sealed partial class SavedSamples{
    public enum Kind:byte{None,First,Last=255}
    /// <summary>参照を含まない行。</summary>
    public readonly record struct Plain(int Key,bool Flag,char Letter,Kind Kind,long Number,double Rate,float Small,Half Tiny,decimal? Price,Guid Mark,DateTime Day,DateTimeOffset At,DateTimeOffset? Until,DateOnly Date,TimeOnly Time,TimeSpan Span,Int128 Big,UInt128 Huge):IRecord<int>;
    /// <summary>自分で比べ方を書いた行。中の値をそろえないので、時差がそのまま残る。</summary>
    public readonly record struct Exact(int Key,DateTimeOffset At):IRecord<int>{
        public bool Equals(Exact other)=>this.Key==other.Key&&this.At.EqualsExact(other.At);
        public override int GetHashCode()=>this.Key;
    }
    [MemoryPackable]public readonly partial record struct Address(string? City,int Number);
    public readonly record struct Line(int Key,DateTimeOffset At,decimal Price):IRecord<int>;
    [MemoryPackable]public readonly partial record struct Rich(string Key,string? Note,Address Home,FieldSet<int> Numbers,FieldSet<string> Texts,FieldSet<int,Line> Lines,DateTimeOffset[]? Times,List<string>? Items,System.Collections.Generic.Dictionary<string,int>? Counts,byte[]? Data,DateTimeOffset? At):IRecord<string>;
    private static readonly DateTimeOffset NewYork=new(2026,12,27,21,30,15,TimeSpan.FromHours(-5));
    private static readonly DateTimeOffset India=new(2026,2,28,23,59,59,999,TimeSpan.FromMinutes(330));
    private static readonly DateTimeOffset Marquesas=new(1969,12,31,23,59,59,TimeSpan.FromMinutes(-570));
    private static readonly Plain[] Plains=[
        default,
        new(1,true,'あ',Kind.First,-1,-0.0,1.5f,(Half)(-2.5),-12.340m,new("00112233-4455-6677-8899-aabbccddeeff"),new(2026,12,27,1,2,3,DateTimeKind.Local),NewYork,India,new(2026,12,27),new(23,59,59,999),TimeSpan.FromTicks(-1),-1,1),
        new(2,false,'\ud83d',Kind.Last,long.MinValue,double.NaN,float.NegativeInfinity,Half.Epsilon,decimal.MaxValue,Guid.Empty,DateTime.MaxValue,Marquesas,null,DateOnly.MaxValue,TimeOnly.MaxValue,TimeSpan.MinValue,Int128.MinValue,UInt128.MaxValue),
        new(int.MinValue,true,'\0',Kind.None,long.MaxValue,double.MaxValue,float.Epsilon,Half.MaxValue,null,Guid.AllBitsSet,DateTime.MinValue,DateTimeOffset.MaxValue,DateTimeOffset.MinValue,DateOnly.MinValue,TimeOnly.MinValue,TimeSpan.MaxValue,Int128.MaxValue,UInt128.MinValue)
    ];
    private static readonly Exact[] Exacts=[new(0,default),new(1,NewYork),new(2,India),new(3,Marquesas),new(4,new(1,1,1,14,0,0,TimeSpan.FromHours(14))),new(5,new(9999,12,31,9,59,59,TimeSpan.FromHours(-14)))];
    private static readonly Rich[] Riches=[
        // 空の集合と null
        new("",null,default,[],[],[],null,null,null,null,null),
        // 空の配列と集合
        new("空","",new("",0),default,default,default,[],[],[],[],NewYork),
        // 1件
        new("👩‍👩‍👧‍👦","絵文字🦊と\n改行",new("札幌市",-1),[0],["🦊"],[new(1,NewYork,-0.50m)],[NewYork],[""],new(){["🗻"]=int.MinValue},[0],Marquesas),
        // 多数
        new("多数",new('長',500),new("京都市",int.MaxValue),[..Enumerable.Range(-20,40)],[..Enumerable.Range(0,20).Select(static i=>"値"+i)],[..Enumerable.Range(0,20).Select(static i=>new Line(i,India.AddDays(-i),i/8m))],
            [NewYork,India,Marquesas,DateTimeOffset.MinValue],["a","","日本語","🦊"],new(){["b"]=2,["a"]=1,[""]=0},[..Enumerable.Range(0,300).Select(static i=>(byte)i)],India)
    ];
    /// <summary>名前は、見本の中の子資源の名前。どれも行の並びを返す。まとめて作り、まとめて読む。</summary>
    private static void Visit(StoreType store,IVisitor visitor){
        {
            using var data=store.CreateTsavorite<int,Plain>("tsavorite-plain");
            using var rows=data.Create();
            visitor.Rows("tsavorite-plain",Plains.Select(static row=>new KeyValuePair<int,Plain>(row.Key,row)),row=>rows.Add(row.Key,row.Value),rows,static row=>row.Key,row=>rows.TryGetValue(row.Key,out var value)&&Equals(row.Value,value));
        }
        {
            using var data=store.CreateTsavoriteSet<int,Exact>("tsavorite-exact");
            using var rows=data.Create();
            visitor.Rows("tsavorite-exact",Exacts,row=>rows.Add(row),rows,static row=>row.Key,row=>rows.TryGetValue(row.Key,out var value)&&Equals(row,value));
        }
        {
            using var data=store.CreateTsavoriteSet<string,Rich>("tsavorite-rich");
            using var rows=data.Create();
            visitor.Rows("tsavorite-rich",Riches,row=>rows.Add(row),rows,static row=>row.Key,row=>rows.TryGetValue(row.Key,out var value)&&row.Note==value.Note);
        }
        {
            using var data=store.CreateTsavoriteHashSet<FieldSet<int,Line>>("tsavorite-field-set");
            using var rows=data.Create();
            visitor.Rows("tsavorite-field-set",Riches.Select(static row=>row.Lines).Distinct(),row=>rows.Add(row),rows,static row=>row.Count,row=>rows.Contains(row));
        }
        {
            using var data=store.CreatePartitioned<int,Plain>("partitioned-plain");
            using var rows=data.Create();
            visitor.Rows("partitioned-plain",Plains.Select(static row=>new KeyValuePair<int,Plain>(row.Key,row)),row=>rows.Add(row.Key,row.Value),rows,static row=>row.Key,row=>rows.TryGetValue(row.Key,out var value)&&Equals(row.Value,value));
        }
        {
            using var data=store.CreatePartitionedSet<int,Exact>("partitioned-exact");
            using var rows=data.Create();
            visitor.Rows("partitioned-exact",Exacts,row=>rows.Add(row),rows,static row=>row.Key,row=>rows.TryGetValue(row.Key,out var value)&&Equals(row,value));
        }
        {
            using var data=store.CreatePartitionedSet<string,Rich>("partitioned-rich");
            using var rows=data.Create();
            visitor.Rows("partitioned-rich",Riches,row=>rows.Add(row),rows,static row=>row.Key,row=>rows.TryGetValue(row.Key,out var value)&&row.Note==value.Note);
        }
        {
            using var data=store.CreatePartitionedHashSet<string>("partitioned-text");
            using var rows=data.Create();
            visitor.Rows("partitioned-text",Riches.Select(static row=>row.Key),row=>rows.Add(row),rows,static row=>row,row=>rows.Contains(row));
        }
        {
            using var rows=store.CreatePersistedRandomAccessList<Plain>("persisted-list");
            visitor.Rows("persisted-list",Plains,row=>rows.Add(row),rows,static row=>row.Key);
        }
        {
            using var rows=store.CreatePersistedSet<Rich>("persisted-set");
            visitor.Rows("persisted-set",Riches,row=>rows.Append(row),rows,static row=>row.Key);
        }
        {
            using var rows=store.CreatePersistedDictionary<string,Rich>("persisted-dictionary");
            visitor.Rows("persisted-dictionary",Riches.Select(static row=>new KeyValuePair<string,Rich>(row.Key,row)),row=>rows.Set(row.Key,row.Value),rows,static row=>row.Key,row=>rows.TryGetValue(row.Key,out var value)&&row.Value.Note==value.Note);
        }
        {
            using var rows=store.CreatePersistedHashSet<DateTimeOffset>("persisted-hash-set");
            visitor.Rows("persisted-hash-set",Exacts.Select(static row=>row.At).Distinct(),row=>rows.Add(row),rows,static row=>row.UtcTicks);
        }
        {
            using var rows=store.CreatePersistedSortedDictionary<string,Exact>("persisted-sorted");
            visitor.Rows("persisted-sorted",Exacts.Select(static row=>new KeyValuePair<string,Exact>("鍵"+row.Key,row)),row=>rows.Set(row.Key,row.Value),rows,static row=>row.Key,row=>rows.TryGetValue(row.Key,out var value)&&Equals(row.Value,value),rows.CompleteAdding);
        }
    }
    private const int CollectionCount=13;
    private interface IVisitor{
        void Rows<T,TKey>(string name,IEnumerable<T> expected,Action<T> add,IEnumerable<T> found,Func<T,TKey> order,Predicate<T>? contains=null,Action? complete=null);
    }
    /// <summary>行を入れて、1つずつ保存する。</summary>
    private sealed class Writer(StoreType store):IVisitor{
        public void Rows<T,TKey>(string name,IEnumerable<T> expected,Action<T> add,IEnumerable<T> found,Func<T,TKey> order,Predicate<T>? contains=null,Action? complete=null){
            foreach(var row in expected){
                add(row);
            }
            complete?.Invoke();
            store.Save();
            store.KeepUnopened([name]);
        }
    }
    private sealed class Reader:IVisitor{
        internal readonly List<string> Names=[];
        public void Rows<T,TKey>(string name,IEnumerable<T> expected,Action<T> add,IEnumerable<T> found,Func<T,TKey> order,Predicate<T>? contains=null,Action? complete=null){
            this.Names.Add(name);
            var left=expected.Select(StoredValue<T>.Normalize).OrderBy(order).ToArray();
            var right=found.OrderBy(order).ToArray();
            Assert.Equal(left.Length,right.Length);
            for(var i=0;i<left.Length;i++){
                Assert.True(RowSamples.Same(left[i],right[i]),$"{name} の {i} 行目が違います。見本の値: {left[i]}、読んだ値: {right[i]}");
                Assert.True(contains?.Invoke(left[i])!=false,$"{name} の {i} 行目がキーで見つかりません。見本の値: {left[i]}");
            }
        }
    }
    internal static void Write(string folder){
        using(var store=StoreType.Open(Path.Combine(folder,"store"))){
            Visit(store,new Writer(store));
        }
    }
    public static TheoryData<int> Versions=>new(SavedSampleFiles.Versions());
    [Theory,MemberData(nameof(Versions)),Trait("Category","SavedSamples")]public void OpenForReading(int dotnet)=>SavedSampleFiles.WithCopy(dotnet,root=>{
        var directory=Path.Combine(root,"store");
        var before=FolderContents.Read(directory);
        string copy;
        using(var store=StoreType.OpenForReading(directory,temporaryDirectory:TestPath.Root)){
            copy=store.DirectoryPath!;
            var reader=new Reader();
            Visit(store,reader);
            Assert.Equal(CollectionCount,reader.Names.Count);
            // Persisted は行の形を記録しないので、違う版で正しく読めるかは、ここの値の比較だけが確かめている
            Assert.Equal(reader.Names.Where(static name=>name.StartsWith("persisted-",StringComparison.Ordinal)).Order(),store.Unverified.Order());
        }
        Assert.False(Directory.Exists(copy));
        Assert.Equal(before,FolderContents.Read(directory));
    });
    [Theory,MemberData(nameof(Versions)),Trait("Category","SavedSamples")]public void Open(int dotnet)=>SavedSampleFiles.WithCopy(dotnet,root=>{
        var directory=Path.Combine(root,"store");
        if(dotnet==Environment.Version.Major){
            using var store=StoreType.Open(directory);
            var reader=new Reader();
            Visit(store,reader);
            Assert.Equal(CollectionCount,reader.Names.Count);
        }else{
            var before=FolderContents.Read(directory);
            Assert.Contains($".NET {dotnet} で保存",Assert.Throws<InvalidDataException>(()=>StoreType.Open(directory)).Message);
            Assert.Contains($".NET {dotnet} で保存",Assert.Throws<InvalidDataException>(()=>StoreType.OpenExisting(directory)).Message);
            Assert.Equal(before,FolderContents.Read(directory));
        }
    });
}
