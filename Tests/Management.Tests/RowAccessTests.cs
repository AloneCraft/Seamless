using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.SqlServer.Types;
using Seamless.Collections;
using Seamless.Database;
using Seamless.Database.SqlServer.Types;
using Seamless.Management;
using Seamless.Management.Server;

#pragma warning disable SDB010 // 生成した入口そのものを試すため、DB を直接渡す。
/// <summary>一覧や辞書などの参照型の列。取引を通さない表だけで使える。</summary>
namespace Management.Tests.LooseRowAccess{
    using Management.Tests.RowAccess;
    internal static partial class DatabaseGenerator;
    [MemoryPack.MemoryPackable]public sealed partial record Address(string City,int? Number){public string? Note{get;set;}}
    [MemoryPack.MemoryPackable]public sealed partial record Nested(int Key,Address Home,Address? Work,Point Where,Point? Maybe,List<int> Numbers,string[] Names,
        Dictionary<string,int> Counts,Dictionary<int,Point> Points,List<Address>? Friends):IRecord<int>;
    [MemoryPack.MemoryPackable]public readonly partial record struct Hidden(int Key,[property:System.Text.Json.Serialization.JsonIgnore]string Secret):IRecord<int>{public int Twice=>this.Key*2;}
    public sealed partial class LooseTypes(DatabaseContainerOptions options):DatabaseContainer(options){
        public Set<int,Nested> Rows=>this.Set<int,Nested>();
        public Set<int,Hidden> Secrets=>this.Set<int,Hidden>();
    }
}
namespace Management.Tests.RowAccess{
    internal static partial class DatabaseGenerator;
    public readonly struct Decimal9_2:IFixedDecimalFormat{public static byte Precision=>9;public static byte Scale=>2;}
    public enum Level:byte{Low=1,High=200}
    [Flags]public enum Marks:long{None=0,A=1,B=2,Far=1L<<40}
    [MemoryPack.MemoryPackable]public readonly partial record struct Point(int X,int Y);

    namespace Tables{
        /// <summary>生成する行に書ける、すべての種類の列。</summary>
        public partial struct Everything{
            [Key(1)]public partial int Id{get;}
            [Key(0)]public partial string Code{get;}
            public partial bool Flag{get;}
            public partial bool? MaybeFlag{get;}
            public partial sbyte Small{get;}
            public partial byte Tiny{get;}
            public partial short Short{get;}
            public partial ushort UShort{get;}
            public partial uint UInt{get;}
            public partial long Long{get;}
            public partial ulong ULong{get;}
            public partial Int128 Huge{get;}
            public partial UInt128 UHuge{get;}
            public partial Half Half{get;}
            public partial float Single{get;}
            public partial double Double{get;}
            public partial decimal Price{get;}
            public partial decimal? MaybePrice{get;}
            public partial char Letter{get;}
            public partial string? Memo{get;}
            public partial Guid Token{get;}
            public partial Guid? MaybeToken{get;}
            public partial DateTime Created{get;}
            public partial DateTimeOffset Offset{get;}
            public partial DateOnly Day{get;}
            public partial TimeOnly Time{get;}
            public partial TimeSpan Span{get;}
            public partial byte[] Blob{get;}
            public partial byte[]? MaybeBlob{get;}
            public partial Level Level{get;}
            public partial Marks Marks{get;}
            public partial Level? MaybeLevel{get;}
            public partial Bit Bit{get;}
            public partial Money Money{get;}
            public partial SmallMoney? SmallMoney{get;}
            public partial FixedDecimal<Decimal9_2> Fixed{get;}
            public partial SqlXmlValue Xml{get;}
            public partial SqlHierarchyId Node{get;}
            public partial SqlGeometry? Shape{get;}
            public partial SqlGeography? Place{get;}
            [System.Text.Json.Serialization.JsonPropertyName("other-name")]public partial int Renamed{get;}
            public partial int URLPath{get;}
            public int Calculated=>this.Id*2;
        }
        public partial struct Nested{
            [Key]public partial int Id{get;}
            public partial Point Where{get;}
            public partial Point? Maybe{get;}
            public partial int[] Numbers{get;}
            public partial Point[] Corners{get;}
            public partial FieldSet<int> Set{get;}
        }
        public partial struct NoKey{
            public partial int A{get;}
            public partial string B{get;}
        }
    }
    namespace Relations{
        public partial struct Link{
            [Key]public partial int From{get;}
            [Key]public partial int To{get;}
            public partial string Label{get;}
        }
    }
    public readonly record struct Handwritten(int Key,string Name,int? Points):IRecord<int>;
    public readonly record struct Entry(int Key,long Amount):IRecord<int>;

    public static class Queries{
        extension(AllTypes.IReader reader){
            public Seamless.Collections.ISet<Tables.Everything> Whole=>reader.Everything;
            public IEnumerable<(Point Where,Level? Level,string? Memo)> Echo(Point where,Level? level,string? memo)=>[(where,level,memo),(where,null,null)];
            public Guid? Token(Guid value,bool empty)=>empty?null:value;
        }
    }
    public sealed partial class AllTypes(DatabaseContainerOptions options):DatabaseContainer(options){
        public Table<int,Handwritten> Written=>this.Table<int,Handwritten>(static row=>row.Key);
        public Table<int,(int Id,string Name,(int Left,long Right) Pair)> Tuples=>this.Table<int,(int Id,string Name,(int Left,long Right) Pair)>(static row=>row.Id);
        public Set<int,Entry> Direct=>this.Set<int,Entry>();
        public Set<string> Tags=>this.Set<string>();
        internal Set<int,Entry> Hidden=>this.Set<int,Entry>();
    }

    /// <summary>生成した読み書きが、これまで実行時に型を調べて行っていた変換と同じ形を出し、入力を同じ値に戻すことを確かめる。</summary>
    public sealed class RowAccessTests{
        private static Tables.Everything Everything(int id=3,string? memo="メモ \"引用\" <a>")=>new(new("c",id),true,null,-5,255,-300,65000,4000000000,9007199254740993,ulong.MaxValue,
            Int128.MinValue,UInt128.MaxValue,(Half)1.5,0.1f,0.1,1.50m,null,'漢',memo,Guid.Parse("11112222-3333-4444-5555-666677778888"),null,
            new DateTime(2026,12,29,1,2,3,456,DateTimeKind.Unspecified).AddTicks(7),new DateTimeOffset(2026,12,29,1,2,3,TimeSpan.FromHours(9)),new(2026,12,29),new(1,2,3,4),new TimeSpan(-1,2,3,4),
            [1,2,255],null,Level.High,Marks.A|Marks.Far,null,Bit.One,new Money(1.2345m),new SmallMoney(-1m),new FixedDecimal<Decimal9_2>(1.25m),new SqlXmlValue("<a>1</a>"),
            SqlHierarchyId.Parse("/1/2/"),SqlGeometry.Point(1,2,0),SqlGeography.Point(35,139,4326),7,8);
        private static Tables.Nested Nested()=>new(new(1),new(1,2),new Point(3,4),[1,2,3],[new(5,6)],[3,1,2]);
        private static LooseRowAccess.Nested Loose()=>new(1,new("東京",null){Note="n"},null,new(1,2),new Point(3,4),[1,2,3],["a","b"],new(){["x"]=1,["Y"]=2},new(){[5]=new(6,7)},[new("大阪",2)]);

        private sealed class Check(Action<TableAccess,Type,Type> columns):ITableVisitor<int>{
            internal List<string> Texts{get;}=[];
            public int Table<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,StoredTable<TKey,TRecord> table)
                where TKey:struct where TRecord:struct where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord>{
                columns(access,typeof(TKey),typeof(TRecord));
                foreach(var row in table){this.Same<TRecord,TRecordIO>(row);this.Same<TKey,TKeyIO>(table.RecordKey(row));}
                return table.Count;
            }
            public int Table<TRecord,TRecordIO>(TableAccess access,StoredTable<TRecord> table) where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord>{
                columns(access,typeof(TRecord),typeof(TRecord));foreach(var row in table){this.Same<TRecord,TRecordIO>(row);}return table.Count;
            }
            public int Set<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,Set<TKey,TRecord> set)
                where TRecord:IRecord<TKey> where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord>{
                columns(access,typeof(TKey),typeof(TRecord));var count=0;foreach(var row in set){count++;this.Same<TRecord,TRecordIO>(row);this.Same<TKey,TKeyIO>(row.Key);}return count;
            }
            public int Set<TRecord,TRecordIO>(TableAccess access,Set<TRecord> set) where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord>{
                columns(access,typeof(TRecord),typeof(TRecord));var count=0;foreach(var row in set){count++;this.Same<TRecord,TRecordIO>(row);}return count;
            }
            private void Same<T,TIO>(T value) where TIO:struct,IRowIO<T>{
                var text=Text<T,TIO>(value);
                Assert.Equal(RuntimeValueJson.Serialize(value).GetRawText(),text);
                // 実行中に組み立てる読み方も、生成したコードと同じ値を作る。
                Assert.Equal(text,Text<T,TIO>(RuntimeValueJson.Deserialize<T>(Writable(text,typeof(T),asText:false))));
                // 出したものを、そのまま入力としても、画面と同じ文字の入力としても読める。
                Assert.Equal(text,Text<T,TIO>(TIO.Read(Writable(text,typeof(T),asText:false))));
                Assert.Equal(text,Text<T,TIO>(TIO.Read(Writable(text,typeof(T),asText:true))));
                this.Texts.Add(text);
            }
        }
        private static string Text<T,TIO>(T value) where TIO:struct,IRowIO<T>{
            var buffer=new ArrayBufferWriter<byte>();using(var writer=new Utf8JsonWriter(buffer)){TIO.Write(writer,value);}return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        // 計算した列は表示だけで、入力には使えない。
        private static JsonElement Writable(string json,Type type,bool asText){
            var node=JsonNode.Parse(json);
            if(node is JsonObject row){
                if(type==typeof(Tables.Everything)){row.Remove("calculated");}
                if(asText){foreach(var (name,value) in row.ToArray()){if(value is JsonValue item&&item.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False){row[name]=value!.ToJsonString();}}}
            }
            return JsonSerializer.SerializeToElement(node);
        }
        private static DatabaseContainerOptions Options()=>DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1};
        private static AllTypes Filled(){
            var database=new AllTypes(Options());
            using(var transaction=database.BeginTransaction()){
                transaction.Everything.Add(Everything());transaction.Everything.Add(Everything(4,null));
                transaction.Nested.Add(Nested());transaction.NoKey.Add(new(new(1,"x")));transaction.Written.Add(new(1,"名前",null));transaction.Tuples.Add((1,"組",(2,3)));
                transaction.Commit();
            }
            database.Link=[new(new(1,2),"l")];
            database.Direct.Add(new(5,6));database.Tags.Add("赤");
            return database;
        }

        [Fact]public void ReferenceTypedColumnsKeepTheirShape(){
            using var database=new LooseRowAccess.LooseTypes(DatabaseContainerOptions.InMemory);
            database.Rows.Add(Loose());
            var check=new Check(SameColumns);Assert.Equal(1,database.__TableAccess.Single(static item=>item.Path=="Rows").Accept(database,check));Assert.Equal(2,check.Texts.Count);
        }
        [Fact]public void HiddenAndCalculatedColumnsAreSeparated(){
            using var database=new LooseRowAccess.LooseTypes(DatabaseContainerOptions.InMemory);
            database.Secrets.Add(new(4,"内緒"));
            var texts=database.__TableAccess.Single(static item=>item.Path=="Secrets").Accept(database,new Forms());
            // 画面には隠した列を出さない。行が変わったことの判定には使い、別の版へ写すときは計算した列だけを除く。
            Assert.Equal("""{"key":4,"twice":8}""",texts.Shown);Assert.Contains("内緒",texts.Stamp);Assert.Equal("""{"key":4,"secret":"内緒"}""",texts.Stored);
            Assert.Equal(new LooseRowAccess.Hidden(4,"内緒"),Read(database,"Secrets",JsonNode.Parse(texts.Stored)!));
        }
        private sealed class Forms:ITableVisitor<(string Shown,string Stamp,string Stored)>{
            public (string Shown,string Stamp,string Stored) Table<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,StoredTable<TKey,TRecord> table)
                where TKey:struct where TRecord:struct where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord> =>throw new NotSupportedException();
            public (string Shown,string Stamp,string Stored) Table<TRecord,TRecordIO>(TableAccess access,StoredTable<TRecord> table) where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord> =>throw new NotSupportedException();
            public (string Shown,string Stamp,string Stored) Set<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,Set<TKey,TRecord> set)
                where TRecord:IRecord<TKey> where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord>{
                var row=set.Single();return (Write(row,TRecordIO.Write),Write(row,TRecordIO.WriteStamp),Write(row,TRecordIO.WriteStored));
            }
            public (string Shown,string Stamp,string Stored) Set<TRecord,TRecordIO>(TableAccess access,Set<TRecord> set) where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord> =>throw new NotSupportedException();
            private static string Write<T>(T row,Action<Utf8JsonWriter,T> write){
                var buffer=new ArrayBufferWriter<byte>();using(var writer=new Utf8JsonWriter(buffer,new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping})){write(writer,row);}return Encoding.UTF8.GetString(buffer.WrittenSpan);
            }
        }
        private static void SameColumns(TableAccess entry,Type key,Type record){
            static string Describe(CatalogField[] fields)=>string.Join("\n",fields.Select(static field=>field.Name+"|"+field.Type+"|"+field.DisplayName+"|"+field.IsNullable));
            Assert.Equal(Describe(RuntimeValueJson.Columns(record)),Describe(NativeRuntime.Fields(entry.Columns)));
            Assert.Equal(Describe(RuntimeValueJson.Columns(key)),Describe(NativeRuntime.Fields(entry.KeyColumns)));
        }

        [Fact]public void EveryTableHasATypedEntryWithTheSameShapeAsBefore(){
            using var database=Filled();
            Assert.Equal(["Direct","Everything","Link","Nested","NoKey","Tags","Tuples","Written"],database.__TableAccess.Select(static item=>item.Path).Order(StringComparer.Ordinal));
            Assert.Equal(["Direct","Tags"],database.__TableAccess.Where(static item=>item.IsDirectSet).Select(static item=>item.Path).Order(StringComparer.Ordinal));
            foreach(var access in database.__TableAccess){
                // 文字列だけの表は列を持たない。組の項目が NULL を許すかは、実行時には分からない。生成したコードは宣言どおりに答える。
                var check=new Check(access.Path=="Tags"?static(entry,_,_)=>Assert.Empty(entry.Columns):access.Path=="Tuples"?static(entry,_,_)=>Assert.Equal([false,false,false],entry.Columns.Select(static column=>column.IsNullable)):SameColumns);
                Assert.InRange(access.Accept(database,check),1,2);
                Assert.NotEmpty(check.Texts);
                if(access.Path=="Everything"){
                    Assert.Contains(""""huge":-170141183460469231731687303715884105728,"uHuge":340282366920938463463374607431768211455,"half":1.5,"""",check.Texts[0]);
                }
            }
        }

        /// <summary>ビューと関数も、引数と結果を生成したコードで受け渡す。</summary>
        [Fact]public void QueriesReadArgumentsAndWriteResults(){
            using var database=Filled();
            Assert.Equal(2,Run("Whole").Length);
            foreach(var row in Run("Whole")){Assert.Contains("\"calculated\":",row);}
            Assert.Equal([RuntimeValueJson.Serialize(Everything()).GetRawText(),RuntimeValueJson.Serialize(Everything(4,null)).GetRawText()],Run("Whole").Order(StringComparer.Ordinal));
            Assert.Equal(["""[{"item1":{"x":1,"y":2},"item2":200,"item3":"a"},{"item1":{"x":1,"y":2},"item2":null,"item3":null}]"""],Run("Echo","""{"x":1,"y":2}""","\"High\"","\"a\""));
            Assert.Equal(["\"11112222-3333-4444-5555-666677778888\""],Run("Token","\"{11112222-3333-4444-5555-666677778888}\"","false"));
            Assert.Equal(["null"],Run("Token","\"11112222333344445555666677778888\"","1"));
            Assert.Throws<RowValueException>(()=>Run("Token","\"x\"","true"));
            Assert.Equal("x",Assert.Throws<RowValueException>(()=>Run("Echo","""{"x":"?","y":2}""","null","null")).Column);
            foreach(var query in database.Queries){SameFields(query.ResultType,query.Values!.Columns);}

            string[] Run(string name,params string[] arguments){
                var query=database.Queries.Single(item=>item.Name==name);
                using var result=query.Execute(database,[..query.Parameters.Select((parameter,index)=>parameter.Read!(JsonDocument.Parse(arguments[index]).RootElement))]);
                if(query.Kind==Seamless.Database.System.DatabaseObjectKind.ScalarFunction){return [RuntimeValueJson.Encode(writer=>{if(result.Value is null){writer.WriteNullValue();}else{query.Values!.WriteValue(writer,result.Value);}}).GetRawText()];}
                using var rows=query.Values!.Open((System.Collections.IEnumerable)result.Value!)!;
                var texts=new List<string>();while(rows.MoveNext()){texts.Add(RuntimeValueJson.Encode(rows.Write).GetRawText());}return [..texts];
            }
        }
        // 値を1つ返す関数は、列を持たない。
        private static void SameFields(Type type,RowFieldInfo[] columns)=>
            Assert.Equal(type!=typeof(Tables.Everything)?[]:RuntimeValueJson.Columns(type).Select(static field=>(field.Name,field.Type)),columns.Select(static column=>(column.Name,column.Type)));

        /// <summary>SQL の処理系が扱う値にして戻しても、同じ行になる。生成した行も、手で書いた行も同じ。</summary>
        [Fact]public void RowsSurviveSqlValues(){
            RoundTrip(Everything());RoundTrip(Everything(4,null));RoundTrip(Nested());RoundTrip(new Tables.NoKey(new(1,"x")));
            RoundTrip(new Handwritten(1,"名前",null));RoundTrip(new Entry(5,6));RoundTrip(Nested().Key);
            var generated=Assert.IsType<GeneratedRowMembers<Tables.Everything>>(RowMembers.Of(typeof(Tables.Everything)));
            Assert.Equal("Calculated",generated.Names[^1]);Assert.Equal(generated.Names.Length-1,generated.Count);
            Assert.IsType<WrittenRowMembers<Handwritten>>(RowMembers.Of(typeof(Handwritten)));

            static void RoundTrip<T>(T row){
                var members=RowMembers<T>.Current;
                var values=Enumerable.Range(0,members.Count).Select(index=>Seamless.Database.SqlServer.SqlServerImportSource.ToSqlValue(members.Get(in row,index))).ToArray();
                Assert.Equal(RuntimeValueJson.Serialize(row).GetRawText(),RuntimeValueJson.Serialize((T)members.Create(values)).GetRawText());
                Assert.Equal(RuntimeValueJson.Serialize(row).GetRawText(),RuntimeValueJson.Serialize((T)members.Create([..Enumerable.Range(0,members.Count).Select(index=>members.Stored(in row,index))])).GetRawText());
            }
        }
        /// <summary>SQL の数は桁の広い型で届く。列の型へ変え、入らない値はどの列かを知らせる。</summary>
        [Fact]public void SqlValuesBecomeTheColumnType(){
            var members=RowMembers<Tables.Everything>.Current;
            object?[] Values()=>[..Enumerable.Range(0,members.Count).Select(index=>members.Get(Everything(),index))];
            var values=Values();
            values[members.Require("Id")]=3m;values[members.Require("Tiny")]=255L;values[members.Require("Double")]="0.1";values[members.Require("Flag")]=1;
            values[members.Require("Day")]=new DateTime(2026,12,29,5,0,0);values[members.Require("Time")]=new TimeSpan(0,1,2,3,4);values[members.Require("Token")]="11112222333344445555666677778888";
            Assert.Equal(RuntimeValueJson.Serialize(Everything()).GetRawText(),RuntimeValueJson.Serialize((Tables.Everything)members.Create(values)).GetRawText());
            foreach(var (name,wrong) in new (string,object)[]{("Tiny",256),("Token","x"),("Money","x"),("Blob","x"),("Huge",1),("Created","きのう")}){
                values=Values();values[members.Require(name)]=wrong;
                var column=-1;
                Assert.ThrowsAny<Exception>(()=>members.Create(values,ref column));
                Assert.Equal(name,members.Names[column]);
            }
        }

        /// <summary>名前で選んだメソッドの呼び出し。NULL、桁の狭い数、out と ref、中で起きた例外は MethodInfo.Invoke と同じになる。</summary>
        [Fact]public void CompiledCallsKeepInvocationRules(){
            var type=typeof(Called);
            var values=new object?[]{null,(short)3,null,"b"};
            Assert.Equal("0/3/b",CompiledCall.Invoke(type.GetMethod(nameof(Called.Mixed))!,null,values));
            Assert.Equal([null,(short)3,7,"b!"],values);
            Assert.Null(CompiledCall.Invoke(type.GetMethod(nameof(Called.Nothing))!,null,(int?)null));
            var made=CompiledCall.Invoke(type.GetConstructors()[0],null,5);
            Assert.Equal(6,CompiledCall.Invoke(type.GetMethod(nameof(Called.Next))!,made));
            Assert.Throws<FormatException>(()=>CompiledCall.Invoke(type.GetMethod(nameof(Called.Failing))!,null));
            Assert.Throws<ArgumentException>(()=>CompiledCall.Invoke(type.GetMethod(nameof(Called.Nothing))!,null,"x"));
        }
        /// <summary>結果の行のように生成したコードがない型も、生成した行も、列の名前で読める。</summary>
        [Fact]public void ColumnsAreReadByName(){
            Assert.Equal("名前",RowGetters.Of(typeof(Handwritten),"Name")(new Handwritten(1,"名前",null)));
            Assert.Equal(2,RowGetters.Of(new{A=2}.GetType(),"A")(new{A=2}));
            Assert.Equal(Everything().Id,RowGetters<Tables.Everything>.Of("Id")(Everything()));
            Assert.Equal(Everything().Key,RowGetters.Of(typeof(Tables.Everything),"Key")(Everything()));
            Assert.Throws<MissingMemberException>(()=>RowGetters.Of(typeof(Handwritten),"Missing"));
        }
        /// <summary>生成したコードが呼ぶ処理は、空間の型を持つものとほかの型のもので名前を分ける。同じ名前だと、空間の型を使わない DB のコンパイルにもその DLL が要る。</summary>
        [Fact]public void SpatialValuesDoNotShareNamesWithOtherValues(){
            static bool Spatial(global::System.Reflection.MethodInfo method)=>method.GetParameters().Select(item=>item.ParameterType).Append(method.ReturnType)
                .Any(type=>type.Assembly==typeof(SqlGeometry).Assembly);
            foreach(var type in new[]{typeof(RowValues),typeof(SqlRowValues)}){
                foreach(var group in type.GetMethods(global::System.Reflection.BindingFlags.Public|global::System.Reflection.BindingFlags.Static).GroupBy(item=>item.Name)){
                    Assert.True(group.Count()==1||!group.Any(Spatial),type.Name+"."+group.Key);
                }
            }
        }
        /// <summary>行と列の値を扱うファイルに、実行のたびに型を調べる呼び出しを戻さない。新しく要るなら、型ごとに1回だけ用意する部品(RowMembers、RowGetters、CompiledCall)を使う。</summary>
        [Fact]public void RowPathsDoNotInspectTypesPerValue(){
            var pattern=new global::System.Text.RegularExpressions.Regex(
                @"MakeGenericMethod|MakeGenericType|Activator\.|\.SetValue\(|(?:propert|field|member|method|constructor|factory)\w*(?:\[[^\]]*\])?!?\.(?:GetValue|Invoke)\(",
                global::System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var root=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Source())!,"..","..","Seamless"));
            string[] files=[
                ..Directory.GetFiles(Path.Combine(root,"Database","Gateway","Hosting"),"InProcessDatabaseAdapter*.cs"),
                ..new[]{"SqlServer/SqlServerImportSource.cs","SqlServer/SqlServerAfterTriggerTables.cs","PostgreSql/PostgreSqlImportSource.cs","MySql/MySqlImportSource.cs",
                    "Oracle/OracleImportSource.cs","Transfer/FileStagedImportSource.cs"}.Select(name=>Path.Combine(root,"Database",name)),
                ..new[]{"NativeRuntime.RowEditing.cs","NativeRuntime.StoreMove.cs","NativeRuntime.OnlineBackup.cs","NativeRuntime.PublishedQuery.cs","NativeRuntime.DynamicRows.cs",
                    "NativeRuntime.TableVisitors.cs","QueryResultStream.cs","GatewayManagementCatalog.cs","ManagementService.SystemViews.cs"}.Select(name=>Path.Combine(root,"SeamlessManager","Server",name))
            ];
            Assert.True(files.Length>18);
            Assert.Empty(files.SelectMany(file=>File.ReadLines(file).Where(line=>pattern.IsMatch(line)).Select(line=>Path.GetFileName(file)+": "+line.Trim())));

            static string Source([global::System.Runtime.CompilerServices.CallerFilePath]string path="")=>path;
        }
        private sealed class Called(int start){
            public int Next()=>start+1;
            public static string Mixed(int missing,long wide,out int made,ref string text){made=7;var result=missing+"/"+wide+"/"+text;text+="!";return result;}
            public static void Nothing(int? value){}
            public static void Failing()=>throw new FormatException();
        }

        private sealed class Reading(JsonElement input):ITableVisitor<object>{
            public object Table<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,StoredTable<TKey,TRecord> table)
                where TKey:struct where TRecord:struct where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord> =>TRecordIO.Read(input);
            public object Table<TRecord,TRecordIO>(TableAccess access,StoredTable<TRecord> table) where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord> =>TRecordIO.Read(input);
            public object Set<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,Set<TKey,TRecord> set)
                where TRecord:IRecord<TKey> where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord> =>TRecordIO.Read(input);
            public object Set<TRecord,TRecordIO>(TableAccess access,Set<TRecord> set) where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord> =>TRecordIO.Read(input);
        }
        private static object Read(DatabaseContainer database,string table,JsonNode input)=>
            database.__TableAccess.Single(item=>item.Path==table).Accept(database,new Reading(JsonSerializer.SerializeToElement(input)));
        private static JsonObject Input(){
            var row=(JsonObject)JsonNode.Parse(RuntimeValueJson.Serialize(Everything()).GetRawText())!;row.Remove("calculated");
            row["huge"]="-170141183460469231731687303715884105728";row["uHuge"]="340282366920938463463374607431768211455";row["half"]=1.5;return row;
        }

        [Theory]
        [InlineData("tiny","256")][InlineData("tiny","-1")][InlineData("tiny","1.5")][InlineData("tiny","")][InlineData("long","1,000")]
        [InlineData("token","ｇｇ")][InlineData("day","2026-13-01")][InlineData("created","きのう")][InlineData("time","25:00")][InlineData("offset","x")]
        [InlineData("flag","はい")][InlineData("letter","ab")][InlineData("blob","0x1")][InlineData("level","Middle")][InlineData("single","NaN")][InlineData("half","1e9")]
        [InlineData("smallMoney","999999999")][InlineData("fixed","99999999999")][InlineData("xml","<a>")][InlineData("node","0xZZ")][InlineData("code",null)][InlineData("tiny",null)]
        public void WrongInputNamesTheColumn(string column,string? text){
            using var database=new AllTypes(Options());
            var row=Input();row[column]=text;
            Assert.Equal(column,Assert.Throws<RowValueException>(()=>Read(database,"Everything",row)).Column);
        }

        [Fact]public void WrongColumnsAreRefused(){
            using var database=new AllTypes(Options());
            var missing=Input();missing.Remove("tiny");Assert.Contains("tiny",Assert.Throws<RowShapeException>(()=>Read(database,"Everything",missing)).Message);
            var unknown=Input();unknown["calculated"]=1;Assert.Contains("calculated",Assert.Throws<RowShapeException>(()=>Read(database,"Everything",unknown)).Message);
            var twice=Input();twice["TINY"]=1;Assert.Contains("TINY",Assert.Throws<RowShapeException>(()=>Read(database,"Everything",twice)).Message);
            Assert.Throws<RowValueException>(()=>Read(database,"Everything",new JsonArray()));
        }

        [Theory][InlineData("ja-JP")][InlineData("de-DE")][InlineData("ar-SA")]
        public void InputDoesNotDependOnTheRegionOfThePc(string culture){
            var before=CultureInfo.CurrentCulture;
            try{
                CultureInfo.CurrentCulture=new(culture);
                using var database=new AllTypes(Options());
                var row=Input();
                foreach(var (name,text) in new[]{("price"," 1.5 "),("double","1e3"),("day","2026/2/3"),("created","2026-02-03 4:05"),("time","4:05"),("offset","2026-02-03 04:05"),("flag","1"),("blob","0x0AFF"),("level","high"),("marks","A, B")}){row[name]=text;}
                var value=(Tables.Everything)Read(database,"Everything",row);
                Assert.Equal((1.5m,1000d,new DateOnly(2026,2,3),new DateTime(2026,2,3,4,5,0),new TimeOnly(4,5),true,Level.High,Marks.A|Marks.B),
                    (value.Price,value.Double,value.Day,value.Created,value.Time,value.Flag,value.Level,value.Marks));
                Assert.Equal(new DateTimeOffset(2026,2,3,4,5,0,TimeSpan.Zero),value.Offset);Assert.Equal(TimeSpan.Zero,value.Offset.Offset);
                Assert.Equal([10,255],value.Blob);
            }finally{CultureInfo.CurrentCulture=before;}
        }
    }
}
