// この組立の中だけで呼ぶ確認用の処理へ、表をそのまま渡す
#pragma warning disable SDB010
using Seamless.Collections;
using Seamless.Collections.Serializers;
using Seamless.Database;
using Seamless.Execution.Codecs;
using Seamless.TestKit;
using Seamless.Transactions;
using Seamless.Transactions.Collections;
using CanonicalSerializer=Seamless.Database.SqlServer.Functions.SqlServerUdtBinary;
using StoreType=Seamless.Execution.Store;
namespace Test.Seamless.Database;
/// <summary>試験の DLL を直接動かしたときの入口。試験は dotnet test で動かす。</summary>
internal static class ProcessEntryPoint{
    public static int Main(string[] arguments){
        if(arguments is [SavedSampleFiles.WriteCommand,var samples]){
            return SavedSampleFiles.Write(samples,SavedSamples.Write);
        }else{
            Console.Error.WriteLine($"使い方: {SavedSampleFiles.WriteCommand} <SavedSamples のフォルダー>");
            return 2;
        }
    }
}
/// <summary>
/// リポジトリに置いた、前の .NET で作った見本の DB を読む。見本の作り方は <see cref="SavedSampleFiles"/>。
/// 置いた見本を読めなくなるので、ここの DB と行の型と値は変えない。
/// </summary>
public sealed class SavedSamples{
    internal enum Kind:short{None,First=-1,Last=short.MaxValue}
    internal readonly record struct Address(string? City,int? Number);
    internal readonly record struct CanonicalRow(int Id,string? Name,Address Home,Address? Work,Kind Kind,bool Flag,char Letter,long Number,double Rate,float Small,Half Tiny,decimal? Price,Guid Mark,DateTime Day,DateTimeOffset At,DateTimeOffset? Until,DateOnly Date,TimeOnly Time,TimeSpan Span,Int128 Big,UInt128 Huge,byte[]? Data,string?[]? Texts,DateTimeOffset[]? Times,(int,string?) Pair);
    internal sealed class Person(string name){
        internal string Name=name;
        internal Person? Friend;
        internal Address Home;
    }
    internal readonly record struct GraphRow(int Id,string? Name,DateTimeOffset At,object?[]? Values,object?[]? Same,Person? Person);
    internal sealed class CanonicalDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
        public Table<int,CanonicalRow> Rows=>this.Table<int,CanonicalRow>(static row=>row.Id);
        protected override void EnsureTransactionSchema()=>_=this.Rows;
        internal ValueTask<TransactionScope> Begin()=>this.BeginTransactionScopeAsync();
        internal TransactionCollection<int,CanonicalRow> For(TransactionScope scope)=>this.GetTransactionCollection(scope,this.Rows);
    }
    internal sealed class GraphDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
        public Table<int,GraphRow> Rows=>this.Table<int,GraphRow>(static row=>row.Id);
        protected override void EnsureTransactionSchema()=>_=this.Rows;
        internal ValueTask<TransactionScope> Begin()=>this.BeginTransactionScopeAsync();
        internal TransactionCollection<int,GraphRow> For(TransactionScope scope)=>this.GetTransactionCollection(scope,this.Rows);
    }
    private static readonly DateTimeOffset NewYork=new(2026,12,27,21,30,15,TimeSpan.FromHours(-5));
    private static readonly DateTimeOffset Marquesas=new(1969,12,31,23,59,59,TimeSpan.FromMinutes(-570));
    private static readonly CanonicalRow[] CanonicalRows=[
        default,
        new(1,"👩‍👩‍👧‍👦と\n改行",new("札幌市",-1),new(null,null),Kind.First,true,'あ',-1,-0.0,1.5f,(Half)(-2.5),-12.340m,new("00112233-4455-6677-8899-aabbccddeeff"),new(2026,12,27,1,2,3,DateTimeKind.Local),NewYork,Marquesas,new(2026,12,27),new(23,59,59,999),TimeSpan.FromTicks(-1),-1,1,[0,255],["🦊",null,""],[NewYork,Marquesas],(-1,"組")),
        new(int.MinValue,"",new("",0),null,Kind.Last,false,'\ud83d',long.MinValue,double.NaN,float.NegativeInfinity,Half.Epsilon,decimal.MaxValue,Guid.AllBitsSet,DateTime.MaxValue,DateTimeOffset.MaxValue,DateTimeOffset.MinValue,DateOnly.MaxValue,TimeOnly.MaxValue,TimeSpan.MinValue,Int128.MinValue,UInt128.MaxValue,[],[],[],(int.MaxValue,"")),
        new(3,"最後",default,null,Kind.None,true,'z',3,3,3,(Half)3,3,Guid.Empty,DateTime.MinValue,NewYork,null,default,default,default,3,3,null,null,null,default)
    ];
    private static GraphRow[] GraphRows(){
        object?[] cyclic=["🦊",NewYork,-12.5m,null,new int[]{1,2,3},null];
        cyclic[^1]=cyclic;
        var first=new Person("👩‍👩‍👧‍👦"){Home=new("札幌市",-1)};
        first.Friend=new("友"){Friend=first};
        object?[] none=[];
        return [new(0,null,default,null,null,null),new(1,"絵文字🦊",NewYork,cyclic,cyclic,first),new(2,"",Marquesas,none,none,new("")),new(3,"最後",NewYork,["後"],null,null)];
    }
    private const string TableName="Rows";
    /// <summary>取引の保存点。行ではないので、いつも見本がない。</summary>
    private const string CheckpointName="~transaction-checkpoint-v2";
    private static DatabaseContainerOptions Options(string directory,DatabaseRecordSerialization serialization)=>DatabaseContainerOptions.OnStorage(directory) with{
        RecordSerialization=serialization,IndexSize=16,PageSize=4096,SegmentSize=1<<16,MemorySize=1<<16
    };
    private static string CanonicalFolder(string root)=>Path.Combine(root,"canonical");
    private static string GraphFolder(string root)=>Path.Combine(root,"record-graph");
    internal static void Write(string folder)=>WriteAsync(folder).GetAwaiter().GetResult();
    private static async Task WriteAsync(string folder){
        using(var database=new CanonicalDatabase(Options(CanonicalFolder(folder),DatabaseRecordSerialization.CanonicalV1))){
            await using var scope=await database.Begin();
            foreach(var row in CanonicalRows){
                Assert.True(database.For(scope).Add(row));
            }
            await scope.CommitAsync();
        }
        using(var database=new GraphDatabase(Options(GraphFolder(folder),DatabaseRecordSerialization.RecordGraphV1))){
            await using var scope=await database.Begin();
            foreach(var row in GraphRows()){
                Assert.True(database.For(scope).Add(row));
            }
            await scope.CommitAsync();
        }
    }
    private static void Check(IEnumerable<CanonicalRow> found){
        var rows=found.OrderBy(static row=>row.Id).ToArray();
        var expected=CanonicalRows.Select(StoredValue<CanonicalRow>.Normalize).OrderBy(static row=>row.Id).ToArray();
        Assert.Equal(expected.Length,rows.Length);
        for(var i=0;i<rows.Length;i++){
            Assert.True(RowSamples.Same(expected[i],rows[i]),$"{i} 行目が違います。見本の値: {expected[i]}、読んだ値: {rows[i]}");
        }
    }
    private static void Check(IEnumerable<GraphRow> found){
        var rows=found.OrderBy(static row=>row.Id).ToArray();
        Assert.Equal(4,rows.Length);
        Assert.Equal(new(0,null,default,null,null,null),rows[0]);
        // 同じ物を指すことと、自分を指すことも戻る
        var row=rows[1];
        Assert.Equal((1,"絵文字🦊"),(row.Id,row.Name));
        Assert.Equal(NewYork,row.At);
        Assert.Equal(6,row.Values!.Length);
        Assert.Same(row.Values,row.Same);
        Assert.Same(row.Values,row.Values[5]);
        Assert.Equal(("🦊",NewYork,-12.5m),((string)row.Values[0]!,(DateTimeOffset)row.Values[1]!,(decimal)row.Values[2]!));
        Assert.Null(row.Values[3]);
        Assert.Equal([1,2,3],(int[])row.Values[4]!);
        Assert.Equal(("👩‍👩‍👧‍👦",new Address("札幌市",-1)),(row.Person!.Name,row.Person.Home));
        Assert.Equal("友",row.Person.Friend!.Name);
        Assert.Same(row.Person,row.Person.Friend.Friend);
        Assert.Equal((2,"",Marquesas),(rows[2].Id,rows[2].Name,rows[2].At));
        Assert.Empty(rows[2].Values!);
        Assert.Same(rows[2].Values,rows[2].Same);
        Assert.Equal(("",null),(rows[2].Person!.Name,rows[2].Person!.Friend));
        Assert.Equal((3,"最後"),(rows[3].Id,rows[3].Name));
        Assert.Equal(["後"],rows[3].Values!);
    }
    private static List<TRow> Read<TRow,TKeySerializer,TRowSerializer>(string folder,string[] unverified) where TKeySerializer:IStrategy<int> where TRowSerializer:IStrategy<TRow>{
        using var store=StoreType.OpenForReading(Path.Combine(folder,"store-v2"),temporaryDirectory:TestPath.Root);
        Assert.Equal(unverified,store.Unverified);
        using var table=global::Seamless.Collections.Partitioned.StoreExtensions.CreateTable<int,TRow,KeyValuePair<int,TRow>,global::Seamless.Collections.Partitioned.CodecRow<int,TRow,TKeySerializer,TRowSerializer>,global::Seamless.Collections.Partitioned.SingleUser>(
            store,TableName,0,global::Seamless.Collections.Partitioned.PrefetchMode.Auto,usesCodecs:true);
        var found=new List<TRow>();
        using(var rows=table.GetSnapshotEnumerator()){
            while(rows.MoveNext()){
                found.Add(rows.Current.Value);
            }
        }
        return found;
    }
    public static TheoryData<int> Versions=>new(SavedSampleFiles.Versions());
    [Theory,MemberData(nameof(Versions)),Trait("Category","SavedSamples")]public void OpenForReading(int dotnet)=>SavedSampleFiles.WithCopy(dotnet,root=>{
        var before=FolderContents.Read(root);
        Check(Read<CanonicalRow,CanonicalSerializer.StoreSerializer<int>,CanonicalSerializer.StoreSerializer<CanonicalRow>>(CanonicalFolder(root),[CheckpointName]));
        // object の要素を持つ列は、作った見本が元の値に戻るかを確かめられない
        Check(Read<GraphRow,RecordGraphSerializer<int>,RecordGraphSerializer<GraphRow>>(GraphFolder(root),[CheckpointName,TableName]));
        Assert.Equal(before,FolderContents.Read(root));
    });
    [Theory,MemberData(nameof(Versions)),Trait("Category","SavedSamples")]public void Open(int dotnet)=>SavedSampleFiles.WithCopy(dotnet,root=>{
        if(dotnet==Environment.Version.Major){
            using(var database=new CanonicalDatabase(Options(CanonicalFolder(root),DatabaseRecordSerialization.CanonicalV1))){
                Check(ReadAll<CanonicalRow>(database.Begin,scope=>database.For(scope)));
            }
            using(var database=new GraphDatabase(Options(GraphFolder(root),DatabaseRecordSerialization.RecordGraphV1))){
                Check(ReadAll<GraphRow>(database.Begin,scope=>database.For(scope)));
            }
        }else{
            var before=FolderContents.Read(root);
            Refuse(()=>new CanonicalDatabase(Options(CanonicalFolder(root),DatabaseRecordSerialization.CanonicalV1)));
            Refuse(()=>new GraphDatabase(Options(GraphFolder(root),DatabaseRecordSerialization.RecordGraphV1)));
            Assert.Equal(before,FolderContents.Read(root));
        }
        void Refuse(Func<object> open)=>Assert.Contains($".NET {dotnet} で保存",Assert.Throws<InvalidDataException>(open).Message);
    });
    private static List<TRow> ReadAll<TRow>(Func<ValueTask<TransactionScope>> begin,Func<TransactionScope,IEnumerable<TRow>> rowsOf){
        var scope=begin().AsTask().GetAwaiter().GetResult();
        try{
            return [..rowsOf(scope)];
        }finally{
            scope.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
