using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text.RegularExpressions;
using Seamless.Database;
using Seamless.Database.SqlServer.Types;
namespace Test.Seamless;
/// <summary>保存先へ渡す値を、等しければ同じバイトになる形にそろえる部品。</summary>
public sealed class StoredValue{
    private static readonly DateTime Time=new(2026,12,26,9,0,0,DateTimeKind.Unspecified);
    private static readonly DateTimeOffset Tokyo=new(Time,TimeSpan.FromHours(9));
    [Fact,Trait("Category","Unit")]public void Normalize(){
        {
            // 等しい値は同じバイトになる
            Same(0.0,-0.0);
            Same(double.NaN,BitConverter.Int64BitsToDouble(0x7ff8000000000123));
            Same(0f,-0f);
            Same(float.NaN,BitConverter.Int32BitsToSingle(0x7fc00123));
            Same((Half)0,-(Half)0);
            Same(1m,1.000m);
            Same(0m,new decimal(0,0,0,true,5));
            Same(Time,DateTime.SpecifyKind(Time,DateTimeKind.Local),DateTime.SpecifyKind(Time,DateTimeKind.Utc));
            Same(Tokyo,Tokyo.ToUniversalTime(),Tokyo.ToOffset(TimeSpan.FromHours(-5)));
            Same((1,1.0m),(1,1.00m));
        }
        {
            // ローカル時刻も時刻を変えない
            var kept=StoredValue<DateTime>.Normalize(DateTime.SpecifyKind(Time,DateTimeKind.Local));
            Assert.Equal(Time.Ticks,kept.Ticks);
            Assert.Equal(DateTimeKind.Utc,kept.Kind);
        }
        {
            // 違う値は違うまま
            foreach(var value in new[]{double.Epsilon,-1.5,double.MaxValue,double.NegativeInfinity}){
                Assert.Equal(BitConverter.DoubleToInt64Bits(value),BitConverter.DoubleToInt64Bits(StoredValue<double>.Normalize(value)));
            }
        }
        {
            // 入れ子の構造体、組、Nullable の中もそろえる
            var given=new Outer(1,new Inner(-0.0,2.50m),-0f,(DateTime.SpecifyKind(Time,DateTimeKind.Local),Tokyo));
            var equal=new Outer(1,new Inner(0.0,2.5m),0f,(Time,Tokyo.ToUniversalTime()));
            Assert.Equal(equal,given);
            Same(given,equal);
            Assert.Equal(1,StoredValue<Outer>.Normalize(given).Inner.Price.Scale);
        }
        {
            // 無作為の値で、等しければバイトも同じ
            var random=new Random(7);
            for(var turn=0;turn<5000;turn++){
                var first=Next();
                var second=Next();
                Assert.Equal(first==second,Bytes(StoredValue<Outer>.Normalize(first)).AsSpan().SequenceEqual(Bytes(StoredValue<Outer>.Normalize(second))));
            }
            Outer Next()=>new(1,new(random.Next(2)==0?0.0:-0.0,random.Next(2)==0?1.0m:1.00m),random.Next(3) switch{0=>null,1=>-0f,_=>0f},
                (DateTime.SpecifyKind(Time,(DateTimeKind)random.Next(3)),random.Next(2)==0?Tokyo:Tokyo.ToUniversalTime()));
        }
        {
            // そろえる物のない型は、そのまま返す
            Assert.True(StoredValue<int>.IsPlain);
            Assert.True(StoredValue<(int,long)>.IsPlain is false);
            Assert.True(StoredValue<(long,Guid)>.IsPlain);
            Assert.True(StoredValue<Bits>.IsPlain);
            Assert.False(StoredValue<string>.IsPlain);
            var text="a";
            Assert.Same(text,StoredValue<string>.Normalize(text));
        }
    }
    [Fact,Trait("Category","Unit")]public void NormalizeGaps(){
        {
            // フィールドのすき間
            Same(Dirty<Gapped>(0xFF,(ref Gapped value)=>{value.Id=1;value.Amount=5;}),Dirty<Gapped>(0,(ref Gapped value)=>{value.Id=1;value.Amount=5;}));
        }
        {
            // そろえる値を書いた後も、すき間は0
            Same(Dirty<Timed>(0xFF,static (ref Timed value)=>{value.Id=1;value.At=Tokyo;}),Dirty<Timed>(0,static (ref Timed value)=>{value.Id=1;value.At=Tokyo.ToUniversalTime();}));
        }
        {
            // 参照を含む構造体の中にある、参照を含まない構造体
            var first=StoredValue<Named>.Normalize(new("a",Dirty<Gapped>(0xFF,static (ref Gapped value)=>{value.Id=1;value.Amount=5;})));
            Assert.Equal("a",first.Name);
            Assert.Equal(Bytes(Dirty<Gapped>(0,static (ref Gapped value)=>{value.Id=1;value.Amount=5;})),Bytes(first.Value));
        }
    }
    [Fact,Trait("Category","Unit")]public void NormalizeNull(){
        {
            // null の中身は0にする。DateTime は、そろえると種類の印が付くので、中をそろえてはいけない
            Assert.All(Bytes(StoredValue<DateTime?>.Normalize(null)),static part=>Assert.Equal(0,part));
            Same(default(DateTime?),Hidden(Time),Hidden(DateTime.MaxValue));
            Same(default(decimal?),Hidden(1.00m));
            Same(default(int?),Hidden(5));
            Same(new Optional(1,null,null),new Optional(1,Hidden(Time),Hidden(double.NaN)));
        }
        {
            // 値があれば中をそろえる
            Same<decimal?>(1m,1.00m);
            Same(new Optional(1,Time,0.0),new Optional(1,DateTime.SpecifyKind(Time,DateTimeKind.Local),-0.0));
        }
        {
            // 参照を含む構造体の Nullable
            Assert.Null(StoredValue<(string,decimal)?>.Normalize(null));
            var kept=StoredValue<(int Id,(string Name,decimal Price)? Pair)>.Normalize((1,("a",1.00m)));
            Assert.Equal(("a",1m),kept.Pair);
            Assert.Equal(0,kept.Pair!.Value.Price.Scale);
            Assert.False(StoredValue<(int,(string,DateTime)?)>.HasNullOrNaN((1,null)));
            var empty=StoredValue<(int,(string,DateTime)?)>.Normalize((1,null));
            Assert.Equal(DateTimeKind.Unspecified,empty.Item2.GetValueOrDefault().Item2.Kind);
        }
    }
    [Fact,Trait("Category","Unit")]public void NormalizeElements(){
        {
            // InlineArray は全要素
            var given=new Three();
            given[0]=1.0m;
            given[1]=2.00m;
            given[2]=-0.0m;
            var kept=StoredValue<Three>.Normalize(given);
            Assert.Equal([0,0,0],[kept[0].Scale,kept[1].Scale,kept[2].Scale]);
            Assert.Equal([1m,2m,0m],[kept[0],kept[1],kept[2]]);
            var row=StoredValue<Holder>.Normalize(new(){Id=1,Values=given});
            Assert.Equal(Bytes(kept),Bytes(row.Values));
            var options=new Options();
            options[0]=Hidden(Time);
            options[1]=DateTime.SpecifyKind(Time,DateTimeKind.Local);
            var clean=StoredValue<Options>.Normalize(options);
            Assert.All(Bytes(clean[0]),static part=>Assert.Equal(0,part));
            Assert.Equal(DateTimeKind.Utc,clean[1]!.Value.Kind);
        }
        {
            // 参照を含む要素
            var given=new Names();
            given[0]=("a",1.0m);
            given[1]=("b",2.00m);
            var kept=StoredValue<Names>.Normalize(given);
            Assert.Equal(("b",2m),kept[1]);
            Assert.Equal([0,0],[kept[0].Item2.Scale,kept[1].Item2.Scale]);
        }
        {
            // Vector は要素ごと
            Same(Vector128.Create(0.0,-0.0),Vector128.Create(-0.0,0.0));
            Same(Vector64.Create(0f,-0f),Vector64.Create(-0f,0f));
            Same(Vector256.Create(1f,-0f,2f,-0f,3f,-0f,4f,-0f),Vector256.Create(1f,0f,2f,0f,3f,0f,4f,0f));
            Same(Vector512.Create(-0.0),Vector512.Create(0.0));
            Same(new System.Numerics.Vector<double>(-0.0),new System.Numerics.Vector<double>(0.0));
            Assert.True(StoredValue<Vector128<long>>.IsPlain);
        }
    }
    [Fact,Trait("Category","Unit")]public void NormalizeOwnEquality(){
        {
            // .NET の数値の型は、Equals を持っていても要素ごとにそろえる
            var nan=BitConverter.Int32BitsToSingle(0x7f800001);
            var same=BitConverter.Int32BitsToSingle(0x7fc00000);
            Same(new Vector2(-0f,nan),new Vector2(0f,same));
            Same(new Vector3(-0f,nan,-0f),new Vector3(0f,same,0f));
            Same(new Vector4(-0f,nan,-0f,1),new Vector4(0f,same,0f,1));
            Same(new Quaternion(-0f,nan,-0f,1),new Quaternion(0f,same,0f,1));
            Same(new Plane(-0f,nan,-0f,-0f),new Plane(0f,same,0f,0f));
            Same(new Matrix3x2(-0f,nan,-0f,1,-0f,1),new Matrix3x2(0f,same,0f,1,0f,1));
            Same(new Matrix4x4(-0f,nan,-0f,-0f,-0f,-0f,-0f,-0f,-0f,-0f,-0f,-0f,-0f,-0f,-0f,-0f),
                new Matrix4x4(0f,same,0f,0f,0f,0f,0f,0f,0f,0f,0f,0f,0f,0f,0f,0f));
            Same(new Complex(-0.0,BitConverter.Int64BitsToDouble(0x7ff0000000000001)),new Complex(0.0,double.NaN));
            Same((1,new Vector3(-0f,0f,0f)),(1,new Vector3(0f,0f,0f)));
            // 利用者が Equals を書いた構造体の中の数値の型は、そのまま
            Assert.True(float.IsNegative(StoredValue<OwnVector>.Normalize(new(new(-0f,0f,0f))).Value.X));
        }
        {
            // Equals を自分で書いた構造体の中は、そのまま。桁まで比べる型の2つの値は、1つにならない
            var exact=StoredValue<Exact>.Normalize(new(1.00m));
            Assert.Equal(2,exact.Value.Scale);
            Assert.NotEqual(exact,StoredValue<Exact>.Normalize(new(1.0m)));
            var row=StoredValue<ExactRow>.Normalize(new(1.00m,new(1.00m)));
            Assert.Equal(0,row.Price.Scale);
            Assert.Equal(2,row.Exact.Value.Scale);
            // その中の構造体と Nullable も、そのまま
            var deep=StoredValue<Deep>.Normalize(new(){Inner=new(-0.0,1.0m),Option=1.00m});
            Assert.True(double.IsNegative(deep.Inner.Rate));
            Assert.Equal([1,2],[deep.Inner.Price.Scale,deep.Option!.Value.Scale]);
        }
        {
            // record に自分で書いたもの、IEquatable だけを書いたもの、参照を含むもの
            Assert.Equal(2,StoredValue<ExactRecord>.Normalize(new(1.00m)).Value.Scale);
            Assert.Equal(2,StoredValue<OnlyEquatable>.Normalize(new(1.00m)).Value.Scale);
            Assert.Equal(2,StoredValue<ExactNamed>.Normalize(new("a",1.00m)).Value.Scale);
        }
        {
            // コンパイラーが作ったもの、生成した行型と同じ形のものはそろえる
            Assert.Equal(0,StoredValue<Inner>.Normalize(new(0,1.00m)).Price.Scale);
            Assert.Equal(0,StoredValue<Generated>.Normalize(new(1.00m)).Value.Scale);
            Assert.Equal(0,StoredValue<(int,decimal)>.Normalize((1,1.00m)).Item2.Scale);
        }
        {
            // 桁数を決めた小数は、そろえた後も宣言した桁数で書く
            var price=StoredValue<FixedDecimal<Money2>>.Normalize(new(1.00m));
            Assert.Equal(0,((decimal)price).Scale);
            Assert.Equal("1.00",price.ToString());
        }
    }
    [Fact,Trait("Category","Unit")]public void ThrowIfRefused(){
        {
            // そろえる必要のあるフィールドの重なりは断る
            Assert.Contains("has overlapping fields and at least one of them has to be normalized",Assert.Throws<NotSupportedException>(StoredValue<Union>.ThrowIfRefused).Message);
            Assert.Throws<NotSupportedException>(()=>StoredValue<Union>.Normalize(new(){Whole=long.MinValue}));
            Assert.Contains(nameof(Union),Assert.Throws<NotSupportedException>(StoredValue<(int,Union?)>.ThrowIfRefused).Message);
            Assert.Throws<NotSupportedException>(StoredValue<(string,Union)>.ThrowIfRefused);
            Assert.Throws<NotSupportedException>(StoredValue<UnionClass>.ThrowIfRefused);
        }
        {
            // 整数どうしの重なりは、そろえる物がないので使える
            StoredValue<Bits>.ThrowIfRefused();
            StoredValue<Placed>.ThrowIfRefused();
            Assert.Equal(0,StoredValue<Placed>.Normalize(new(){Price=1.00m,Rate=-0.0}).Price.Scale);
        }
    }
    [Fact,Trait("Category","Unit")]public void NormalizeClass(){
        {
            // 渡された物は書き換えずに、写しをそろえる。継承元の private なフィールドもそろえる
            decimal[] values=[1.00m];
            var given=new Derived(-0.0,1.00m,values);
            var kept=StoredValue<Derived>.Normalize(given);
            Assert.NotSame(given,kept);
            Assert.True(double.IsNegative(given.Rate));
            Assert.False(double.IsNegative(kept.Rate));
            Assert.Equal(0,kept.Price.Scale);
            // 配列の要素は、そのまま
            Assert.Same(values,kept.Values);
            Assert.Equal(2,values[0].Scale);
            Assert.False(double.IsNegative(StoredValue<Base>.Normalize(given).Rate));
        }
        {
            // 参照しているクラスの中は、そのまま
            var inner=new Derived(-0.0,1.00m,[]);
            Assert.Same(inner,StoredValue<(int,Derived)>.Normalize((1,inner)).Item2);
            Assert.True(double.IsNegative(inner.Rate));
            Assert.Null(StoredValue<Derived>.Normalize(null!));
        }
    }
    [Fact,Trait("Category","Unit")]public void HasNullOrNaN(){
        Assert.True(StoredValue<double>.HasNullOrNaN(double.NaN));
        Assert.False(StoredValue<double>.HasNullOrNaN(double.PositiveInfinity));
        Assert.True(StoredValue<string>.HasNullOrNaN(null!));
        Assert.False(StoredValue<string>.HasNullOrNaN(""));
        Assert.True(StoredValue<Outer>.HasNullOrNaN(new(1,new(double.NaN,0),null,default)));
        Assert.False(StoredValue<Outer>.HasNullOrNaN(new(1,new(0,0),null,default)));
        Assert.True(StoredValue<Outer>.HasNullOrNaN(new(1,new(0,0),float.NaN,default)));
        // null の中に隠れた NaN は、値ではない
        Assert.False(StoredValue<Optional>.HasNullOrNaN(new(1,null,Hidden(double.NaN))));
        Assert.True(StoredValue<Vector128<double>>.HasNullOrNaN(Vector128.Create(0,double.NaN)));
        Assert.True(StoredValue<Named>.HasNullOrNaN(new(null!,default)));
        // Equals を自分で書いた構造体の中も断る
        Assert.True(StoredValue<OwnRate>.HasNullOrNaN(new(double.NaN)));
        Assert.True(StoredValue<Derived>.HasNullOrNaN(new(double.NaN,0,[])));
    }
    [Fact,Trait("Category","Unit")]public void RelationValues(){
        // Relation も同じ部品でそろえ、NaN と null は断る
        Assert.True(RelationValues<Optional>.TryAdmit(new(1,Hidden(Time),null),out var admitted));
        Assert.Equal(Bytes(new Optional(1,null,null)),Bytes(admitted));
        Assert.True(RelationValues<Exact>.TryAdmit(new(1.00m),out var exact));
        Assert.Equal(2,exact.Value.Scale);
        var three=new Three();
        three[2]=1.00m;
        Assert.Equal(0,RelationValues<Three>.Admit(three)[2].Scale);
        Assert.False(RelationValues<double>.TryAdmit(double.NaN,out _));
        Assert.Throws<RelationValueException>(()=>RelationValues<Named>.Admit(new(null!,default)));
        Assert.Throws<NotSupportedException>(()=>RelationValues<Union>.Admit(default));
        int[] plain=[1,2];
        Assert.Same(plain,RelationValues<int>.AdmitAll(plain));
        Assert.Equal([0.0],RelationValues<double>.MatchableOnly([double.NaN,-0.0]));
    }
    // ---- 補助 ----
    /// <summary>どれも同じバイトにそろい、2回そろえても変わらない。</summary>
    private static void Same<T>(params T[] values){
        var expected=Bytes(StoredValue<T>.Normalize(values[0]));
        foreach(var value in values){
            var kept=StoredValue<T>.Normalize(value);
            Assert.Equal(expected,Bytes(kept));
            Assert.Equal(expected,Bytes(StoredValue<T>.Normalize(kept)));
        }
    }
    private static byte[] Bytes<T>(in T value)=>MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<T,byte>(ref Unsafe.AsRef(in value)),Unsafe.SizeOf<T>()).ToArray();
    private delegate void Setter<T>(ref T value);
    private static T Dirty<T>(byte dirt,Setter<T> set) where T:unmanaged{
        var value=default(T);
        MemoryMarshal.AsBytes(new Span<T>(ref value)).Fill(dirt);
        set(ref value);
        return value;
    }
    /// <summary>値があるかの印だけを消した Nullable。中身が残る。</summary>
    private static T? Hidden<T>(T value) where T:struct{
        T? option=value;
        Unsafe.As<T?,bool>(ref option)=false;
        return option;
    }
    internal readonly record struct Inner(double Rate,decimal Price);
    internal readonly record struct Outer(int Id,Inner Inner,float? Option,(DateTime,DateTimeOffset) Times);
    internal readonly record struct Optional(int Id,DateTime? At,double? Rate);
    [StructLayout(LayoutKind.Sequential)]internal struct Gapped{
        internal byte Id;
        internal long Amount;
    }
    [StructLayout(LayoutKind.Sequential)]internal struct Timed{
        internal byte Id;
        internal DateTimeOffset At;
    }
    internal readonly record struct Named(string Name,Gapped Value);
    [InlineArray(3)]internal struct Three{
        private decimal first;
    }
    [InlineArray(2)]internal struct Options{
        private DateTime? first;
    }
    [InlineArray(2)]internal struct Names{
        private (string,decimal) first;
    }
    internal struct Holder{
        internal byte Id;
        internal Three Values;
    }
    /// <summary>桁まで比べる小数。</summary>
    internal readonly struct Exact(decimal value):IEquatable<Exact>{
        internal decimal Value=>value;
        public bool Equals(Exact other)=>decimal.GetBits(value).AsSpan().SequenceEqual(decimal.GetBits(other.Value));
        public override bool Equals(object? other)=>other is Exact exact&&this.Equals(exact);
        public override int GetHashCode()=>value.GetHashCode();
    }
    internal readonly record struct ExactRow(decimal Price,Exact Exact);
    internal struct Deep{
        internal Inner Inner;
        internal decimal? Option;
        public override readonly bool Equals(object? other)=>false;
        public override readonly int GetHashCode()=>0;
    }
    internal readonly record struct ExactRecord(decimal Value){
        public bool Equals(ExactRecord other)=>this.Value.Scale==other.Value.Scale&&this.Value==other.Value;
        public override int GetHashCode()=>this.Value.GetHashCode();
    }
    internal readonly struct OnlyEquatable(decimal value):IEquatable<OnlyEquatable>{
        internal decimal Value=>value;
        bool IEquatable<OnlyEquatable>.Equals(OnlyEquatable other)=>false;
    }
    internal readonly struct ExactNamed(string name,decimal value){
        internal decimal Value=>value;
        public override bool Equals(object? other)=>other is ExactNamed named&&named.GetHashCode()==this.GetHashCode();
        public override int GetHashCode()=>HashCode.Combine(name,value,value.Scale);
    }
    internal readonly struct OwnRate(double rate){
        public override bool Equals(object? other)=>other is OwnRate&&rate==0;
        public override int GetHashCode()=>0;
    }
    internal readonly struct OwnVector(Vector3 value){
        internal Vector3 Value=>value;
        public override bool Equals(object? other)=>false;
        public override int GetHashCode()=>0;
    }
    /// <summary>生成器が作る行型と同じ形。</summary>
    internal readonly struct Generated(decimal value):IEquatable<Generated>{
        internal decimal Value=>value;
        public bool Equals(Generated other)=>Strategy.Equals(this,other);
        public override bool Equals(object? other)=>other is Generated row&&this.Equals(row);
        public override int GetHashCode()=>Strategy.GetHashCode(this);
        public readonly struct Strategy:IRecordStrategy<Generated>{
            public static string ContractId=>"test";
            public static bool IsGraphFree=>true;
            public static Generated Normalize(Generated value)=>value;
            public static bool Equals(Generated first,Generated second)=>first.Value==second.Value;
            public static int GetHashCode(Generated value)=>value.Value.GetHashCode();
        }
    }
    /// <summary>
    /// 値をバイトにする直接の呼び出しを、ファイルごとに数える。
    /// 増えたときは、その前で <see cref="StoredValue{T}"/> を通して値をそろえているか、そろえずに書いてよい所かを確かめてから、ここの数を直す。
    /// </summary>
    [Fact,Trait("Category","Unit")]public void EntrancesAreCounted(){
        global::System.Collections.Generic.Dictionary<string,int> allowed=new(StringComparer.Ordinal){
            ["Collections/FieldValues.cs"]=1,
            ["Collections/Partitioned/ContentLayout.cs"]=1,
            ["Collections/Partitioned/RowLayout.cs"]=2,
            ["Collections/Partitioned/RowStrategy.cs"]=6,
            ["Collections/Partitioned/RowTable.Range.cs"]=1,
            ["Collections/Partitioned/RowTable.Stored.cs"]=1,
            ["Collections/Partitioned/RowTable.cs"]=5,
            ["Collections/Partitioned/SampleValue.cs"]=1,
            ["Collections/Partitioned/SavedForm.cs"]=2,
            ["Collections/Partitioned/StoredShape.cs"]=3,
            ["Collections/Persisted/HashDictionary.cs"]=7,
            ["Collections/Persisted/PersistedVirtualFiles.cs"]=1,
            ["Collections/Persisted/ScopedBufferedSequence.cs"]=1,
            ["Collections/Persisted/ScopedStoredSequence.cs"]=1,
            ["Collections/Persisted/SequentialList.cs"]=1,
            ["Collections/Persisted/SerializedList.cs"]=4,
            ["Collections/Persisted/Set.cs"]=1,
            ["Collections/Persisted/Work/HashSet.cs"]=4,
            ["Collections/Persisted/Work/SortedDictionary.cs"]=1,
            ["Collections/Persisted/Work/SortedWorkData.cs"]=3,
            ["Collections/RowShape.cs"]=1,
            ["Collections/SavedLayout.cs"]=8,
            ["Collections/Serializers/Auto.cs"]=1,
            ["Collections/Serializers/KeyedRecord.cs"]=2,
            ["Collections/Serializers/MemoryPack.cs"]=1,
            ["Collections/Serializers/SavedValue.cs"]=1,
            ["Collections/SqlXmlValue.cs"]=1,
            ["Collections/TableExpression.cs"]=1,
            ["Collections/Tsavorite/Collections/Collection.cs"]=6,
            ["Collections/Tsavorite/Collections/Dictionary.cs"]=3,
            ["Collections/Tsavorite/Collections/ParallelDictionary.cs"]=2,
            ["Collections/Tsavorite/Collections/StoreSerializer.cs"]=6,
            ["Collections/Tsavorite/SessionFunctions/SetValue.cs"]=3,
            ["Collections/Tsavorite/SessionFunctions/Upsert.cs"]=1,
            ["Collections/Tsavorite/Stores/CollectionStore.cs"]=1,
            ["Collections/Tsavorite/Stores/HistoryStore.cs"]=1,
            ["Database/CanonicalKeyComparer.cs"]=3,
            ["Database/DatabaseContainer.FullText.cs"]=2,
            ["Database/DatabaseStorePlacementBenchmark.cs"]=2,
            ["Database/PartitionedTableStorage.cs"]=2,
            ["Database/DatabaseTransaction.cs"]=4,
            ["Database/FullTextPostingQuery.cs"]=1,
            ["Database/WorkRowBuffer.cs"]=4,
            ["Database/WorkRowShape.cs"]=1,
            ["Transactions/Collections/TransactionChangeSet.Graph.cs"]=3,
            ["Transactions/Collections/TransactionChangeSet.cs"]=10,
            ["Transactions/Collections/TransactionalTable.cs"]=8,
            ["Transactions/Collections/VersionedTransactionalTable.SnapshotHash.cs"]=2,
            ["Transactions/Collections/VersionedTransactionalTable.cs"]=15,
        };
        var root=Path.Combine(RepositoryRoot(),"Seamless");
        var found=new global::System.Collections.Generic.Dictionary<string,int>(StringComparer.Ordinal);
        Count("Collections",SearchOption.AllDirectories);
        Count(Path.Combine("Transactions","Collections"),SearchOption.AllDirectories);
        Count("Database",SearchOption.TopDirectoryOnly);
        var different=new List<string>();
        foreach(var name in allowed.Keys.Union(found.Keys).Order(StringComparer.Ordinal)){
            var expected=allowed.GetValueOrDefault(name);
            var actual=found.GetValueOrDefault(name);
            if(expected!=actual){
                different.Add($"{name}: {expected} -> {actual}");
            }else{
            }
        }
        Assert.True(different.Count==0,"値をバイトにする呼び出しの数が変わりました。"+Environment.NewLine+string.Join(Environment.NewLine,different));
        void Count(string folder,SearchOption option){
            foreach(var path in Directory.EnumerateFiles(Path.Combine(root,folder),"*.cs",option)){
                var name=Path.GetRelativePath(root,path).Replace('\\','/');
                if(name.Contains("/obj/",StringComparison.Ordinal)||name.Contains("/bin/",StringComparison.Ordinal)){
                    continue;
                }else{
                }
                var count=0;
                foreach(var line in File.ReadLines(path)){
                    if(!line.AsSpan().TrimStart().StartsWith("//",StringComparison.Ordinal)){
                        count+=Entrance.Count(line);
                    }else{
                    }
                }
                if(count!=0){
                    found.Add(name,count);
                }else{
                }
            }
        }
        static string RepositoryRoot(){
            // 出力先をリポジトリの外に置くビルドでも見つかるように、指定があればその場所から探す
            for(var folder=new DirectoryInfo(Environment.GetEnvironmentVariable("SEAMLESS_SOURCE_REPOSITORY")??AppContext.BaseDirectory);folder is not null;folder=folder.Parent){
                if(File.Exists(Path.Combine(folder.FullName,"tools","build","SingleFileCompilation.targets"))){
                    return folder.FullName;
                }else{
                }
            }
            throw new DirectoryNotFoundException("リポジトリの場所が分かりません。");
        }
    }
    /// <summary>値をバイトにする呼び出しと、そろえた値だけを受け取る内部の口。</summary>
    private static readonly Regex Entrance=new(@"(?<!JsonSerializer)\.Serialize(?:<[^;()]*>)?\(|\.Encode\(|Unsafe\.Write(?:Unaligned)?(?:<[^;()]*>)?\(|MemoryMarshal\.Write(?:<[^;()]*>)?\(|ccessor\.Write\([^;]*\bref |Strategy\.(?:EncodeKey|EncodeRow|Write)\(|\.(?:AddRawBytes|AddAsIs|AddNormalized|TryGetNormalized)\(",RegexOptions.CultureInvariant);
    internal readonly struct Money2:IFixedDecimalFormat{
        public static byte Precision=>10;
        public static byte Scale=>2;
    }
    [StructLayout(LayoutKind.Explicit)]internal struct Union{
        [FieldOffset(0)]internal long Whole;
        [FieldOffset(0)]internal double Rate;
    }
    [StructLayout(LayoutKind.Explicit)]internal struct Bits{
        [FieldOffset(0)]internal long Whole;
        [FieldOffset(0)]internal int Low;
    }
    [StructLayout(LayoutKind.Explicit)]internal struct Placed{
        [FieldOffset(16)]internal decimal Price;
        [FieldOffset(0)]internal double Rate;
    }
    internal sealed class UnionClass{
        internal Union Value;
    }
    internal abstract class Base(double rate){
        internal double Rate=>rate;
    }
    internal sealed class Derived(double rate,decimal price,decimal[] values):Base(rate){
        internal decimal Price=>price;
        internal decimal[] Values=>values;
    }
}
