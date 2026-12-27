using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.PostgreSql;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.Transfer;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>公開した DB を、実物の PostgreSQL と SQL ファイルへ書き出して確かめる。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class PostgreSqlExports(ITestOutputHelper output){
    private const string order="SQL_Latin1_General_CP1_CI_AS";
    private static readonly PostgreSqlExporter exporter=new();

    // ---- 書き出しの入口 ----
    // SDB010 は利用者のコードが DB を外部の処理へ渡すのを止める規則。書き出しの部品は DB を受け取る製品の口なので、ここだけ止める。
#pragma warning disable SDB010
    internal static DatabaseExportPlan Prepare(SeamlessCatalog catalog,DatabaseExportOptions options,DatabaseContainer database,ICollection<ExportFailure> failures,CancellationToken token)=>
        exporter.Prepare(catalog,options,database,failures,token);
    internal static Task<IReadOnlyDictionary<string,long>> ExportAsync(DatabaseContainer database,SeamlessCatalog catalog,DatabaseExportOptions options,IProgress<GeneratedTableLoadProgress>? progress,Action? finalizing,CancellationToken token)=>
        exporter.ExportAsync(database,catalog,options,progress,finalizing,token);
    internal static Task WriteScriptAsync(DatabaseContainer database,SeamlessCatalog catalog,string destination,DatabaseExportOptions options,IProgress<GeneratedTableLoadProgress>? progress,Action? finalizing,CancellationToken token)=>
        exporter.WriteScriptAsync(database,catalog,destination,options,progress,finalizing,token);
    private static IDisposable BeginRead(DatabaseContainer database)=>ExportRowReader.BeginRead(database,default);
#pragma warning restore SDB010
    /// <summary>書き出しが、決めた種類の失敗で止まることを確かめる。</summary>
    private static Task<TError> Stops<TError>(Func<Task> export) where TError:Exception=>Assert.ThrowsAnyAsync<TError>(export);

    // ---- 公開した DB を作る ----
    internal sealed class Published(DatabaseContainer database,AssemblyLoadContext context,GeneratedDatabase generated):IDisposable{
        internal DatabaseContainer Database=>database;
        internal Assembly Assembly=>database.GetType().Assembly;
        internal GeneratedDatabase Generated=>generated;
        internal SeamlessCatalog Catalog{get;}=SeamlessCatalogReader.Read(database.GetType());
        public void Dispose(){
            database.Dispose();
            context.Unload();
        }
    }
    internal static Published Publish(DatabaseCatalog catalog,Func<IReadOnlyList<GeneratedTableBinding>,IDatabaseImportSource>? source,bool managed=false,bool keepRows=false,Func<string,string>? edit=null){
        var options=new ViewImportOptions(IViewTranslator.For(catalog)){PreserveDuplicateRows=keepRows};
        var generated=managed?CSharpDatabaseGenerator.GenerateManagedImport(catalog,options):CSharpDatabaseGenerator.Generate(catalog,options);
        if(edit is not null){generated=generated with{Files=[..generated.Files.Select(file=>file with{Content=edit(file.Content)})]};}
        var context=new AssemblyLoadContext(nameof(PostgreSqlExports),isCollectible:true);
        var type=TranslatedViewImport.Compile(context,generated).GetType(generated.TypeFullName,true)!;
        var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1}])!;
        if(source is not null){
            var rows=source(generated.Tables);
            try{GeneratedDatabaseLoader.Load(database,generated.Tables,rows);}finally{(rows as IDisposable)?.Dispose();}
        }
        return new(database,context,generated);
    }
    /// <summary>試験に書いた行を渡す口。鍵は表の名前。</summary>
    internal sealed class Rows(IReadOnlyList<GeneratedTableBinding> tables,IReadOnlyDictionary<string,object?[][]> values):IDatabaseImportSource{
        public IEnumerable<TRecord> ReadTable<TRecord>(Seamless.Database.System.Keys.DatabaseObject key){
            var table=tables.Single(table=>new Seamless.Database.System.Keys.DatabaseObject(table.ObjectName).Equals(key));
            var shape=GeneratedRecordShape.TryCreate(typeof(TRecord))!;
            var columns=table.Columns.Select(static column=>column.PropertyName).ToList();
            foreach(var row in values.GetValueOrDefault(table.SourceTable)??[]){
                yield return (TRecord)shape.Create(name=>Convert(row[columns.IndexOf(name)],typeof(TRecord).GetProperty(name)!.PropertyType));
            }
        }
        private static object? Convert(object? value,Type property){
            var type=Nullable.GetUnderlyingType(property)??property;
            if(value is null||type.IsInstanceOfType(value)){return value;}
            if(value is string&&type.Name.StartsWith("SqlXml",StringComparison.Ordinal)){return Seamless.Database.SqlServer.SqlServerImportSource.ConvertValue(value,type);}
            if(Seamless.Database.SqlServer.Types.FixedDecimal.IsType(type)){return Seamless.Database.SqlServer.Types.FixedDecimal.FromValue(type,value);}
            if(type.IsPrimitive){return System.Convert.ChangeType(value,type,CultureInfo.InvariantCulture);}
            if(value is bool flag){return flag?Seamless.Database.SqlServer.Types.Bit.One:Seamless.Database.SqlServer.Types.Bit.Zero;}
            return Activator.CreateInstance(type,[value is decimal or string?value:System.Convert.ToDecimal(value,CultureInfo.InvariantCulture)]);
        }
    }
    /// <summary>PostgreSQL から取り込んだ決まり、ビュー、関数を、PostgreSQL へ書き戻す。書けない物は、理由を付けて外す。</summary>
    [PostgreSqlFact]public async Task ImportedRulesAndViewsReturnToPostgreSql(){
        await using var origin=await PostgreSqlServer.CreateAsync([],[("all",["""
            CREATE SCHEMA app;
            CREATE TABLE app.items(id integer PRIMARY KEY,a integer CONSTRAINT positive CHECK(a>0 AND a NOT IN(7,8)),t varchar(10) CONSTRAINT starts CHECK(t LIKE 'x%'),price numeric(8,2),d date DEFAULT CURRENT_DATE,made timestamp DEFAULT now(),
                twice integer GENERATED ALWAYS AS(a*2) STORED,has boolean GENERATED ALWAYS AS(a IS NOT NULL) STORED);
            INSERT INTO app.items(id,a,t,price) VALUES(1,1,'x1',1.50),(2,NULL,NULL,NULL),(3,3,'x3',2.25);
            CREATE VIEW app.plain AS SELECT id,a FROM app.items WHERE a>1 OR t='x1';
            CREATE VIEW app.sums AS SELECT count(*) AS n,sum(price) AS p FROM app.items;
            CREATE VIEW app.rounded AS SELECT id,round(price,1) AS r FROM app.items;
            CREATE FUNCTION app.twice_of(v integer) RETURNS integer LANGUAGE sql RETURN v*2;
            """])]);
        Assert.Empty(origin.Failures);
        var catalog=await PostgreSqlCatalogReader.ReadAsync((sql,_)=>origin.ReadText(sql));
        using var source=Publish(catalog,tables=>new PostgreSqlImportSource(origin.Connect(),tables,false,default),managed:true);
        await using var target=PostgreSqlServer.Open(NewName());
        var failures=new List<ExportFailure>();
        // 書けない物を先に調べ、全部を書き出す。
        Prepare(source.Catalog,To(target.Name),source.Database,failures,default);
        Assert.Empty(failures);
        await ExportAsync(source.Database,source.Catalog,To(target.Name),null,null,default);
        // 今日の日付は、DB の時間帯で決まる。元の DB とそろえる。
        await target.Run($"ALTER DATABASE \"{target.Name}\" SET TimeZone='Asia/Tokyo'",administrator:true);
        const string read="COPY (SELECT id,a,t,price,d,made,twice,has FROM app.items ORDER BY id) TO STDOUT;";
        Assert.Equal(await origin.Run(read),await target.Run(read));
        // 式は、計算列と CHECK と同じ答えを返す。
        await target.Run("INSERT INTO app.items(id,a,t) VALUES(4,5,'x');");
        foreach(var wrong in new[]{"5,0,'x'","5,7,'x'","5,1,'y'"}){await Assert.ThrowsAnyAsync<Exception>(()=>target.Run($"INSERT INTO app.items(id,a,t) VALUES({wrong});"));}
        await origin.Run("INSERT INTO app.items(id,a,t) VALUES(4,5,'x');");
        const string answers="COPY (SELECT * FROM app.plain ORDER BY id) TO STDOUT;COPY (SELECT * FROM app.rounded ORDER BY id) TO STDOUT;COPY (SELECT * FROM app.sums) TO STDOUT;COPY (SELECT id,twice,has,d,made IS NOT NULL FROM app.items ORDER BY id) TO STDOUT;COPY (SELECT app.twice_of(4),app.twice_of(NULL)) TO STDOUT;";
        Assert.Equal(await origin.Run(answers),await target.Run(answers));
    }
    internal static string NewName()=>"seamless_export_"+Guid.NewGuid().ToString("N");
    /// <summary>decimal の計算列が、PostgreSQL でも SQL Server と同じ桁の列になり、同じ値を返すこと。SQL Server が小数の桁を削る計算も、同じ桁に丸めること。PostgreSQL で宣言した桁は、書き戻しても残ること。</summary>
    [PostgreSqlFact]public async Task ComputedDecimalsKeepTheirDigits(){
        // 型は、同じ計算列を SQL Server 2025 で作り、sys.columns を読んだ値。SqlServerExportRoundTrip と同じ。
        (string Formula,byte Precision,byte Scale,string[] Answers)[] items=[("isnull([A]-[B],(0.00))",9,2,["1000000.98","-1000000.98"]),("[A]*[I]",19,2,["2147483625525163.53","2147483625525163.53"]),("[A]+(1)",9,2,["1000000.99","-999998.99"]),
            ("[A]-(100)",9,2,["999899.99","-1000099.99"]),("[A]*(1.5)",11,3,["1499999.985","-1499999.985"]),("[I]*(2.50)",14,2,["5368709117.50","-5368709117.50"]),("isnull(([A]*(1.0))*[S],(0.0))",17,3,["32766999672.330","32766999672.330"]),
            ("[P]*[P]",38,6,["1.524158","1.524158"]),("isnull(([M]*((1.0)-[M]))*[S],(0.0))",38,6,["-9485.718830","90387.441830"])];
        var number=Kind("decimal",false,9,8,2);
        var table=new TableCatalog("Line",[new(0,"Id",integer,false),new(1,"A",number,false),new(2,"B",number,false),new(3,"I",integer,false),new(4,"S",Kind("smallint",false),false),new(5,"P",Kind("decimal",false,17,30,10),false),new(6,"M",Kind("money",false,8,19,4),false),
            ..items.Select((item,index)=>new ColumnCatalog(7+index,"C"+index,Kind("decimal",false,9,item.Precision,item.Scale),false,ComputedDefinition:"("+item.Formula+")"))],new("PK_Line",[new("Id",false)]));
        object?[] nothing=new object?[items.Length];
        object?[][] rows=[[1,999999.99m,-0.99m,int.MaxValue,(short)32767,1.2345678901m,1.2345m,..nothing],[2,-999999.99m,0.99m,-int.MaxValue,(short)-32767,-1.2345678901m,-1.2345m,..nothing]];
        const string types="COPY (SELECT format_type(atttypid,atttypmod) FROM pg_attribute WHERE attrelid='{0}'::regclass AND attgenerated<>'' ORDER BY attnum) TO STDOUT;";
        foreach(var managed in new[]{false,true}){
            using var source=Publish(Catalog(table),tables=>new Rows(tables,new Dictionary<string,object?[][]>{["Line"]=rows}),managed);
            await using var target=PostgreSqlServer.Open(NewName());
            await ExportAsync(source.Database,source.Catalog,To(target.Name),null,null,default);
            Assert.Equal(string.Concat(items.Select(static item=>$"numeric({item.Precision},{item.Scale})\n")),await target.Run(types.Replace("{0}","dbo.\"Line\"",StringComparison.Ordinal)));
            Assert.Equal(string.Concat(Enumerable.Range(0,2).Select(row=>string.Join("\t",items.Select(item=>item.Answers[row]))+"\n")),
                await target.Run("COPY (SELECT "+string.Join(",",items.Select(static (_,index)=>"\"C"+index+"\""))+" FROM dbo.\"Line\" ORDER BY \"Id\") TO STDOUT;"));
        }
        await using var origin=await PostgreSqlServer.CreateAsync([],[("all",["""
            CREATE SCHEMA app;
            CREATE TABLE app.lines(id integer PRIMARY KEY,a numeric(8,2),b integer,times numeric(19,2) GENERATED ALWAYS AS(a*b) STORED,p numeric(20,10),
                wide numeric(20,4) GENERATED ALWAYS AS(a+1) STORED,narrow numeric(9,2) GENERATED ALWAYS AS(a*b) STORED,minus numeric(10,2) GENERATED ALWAYS AS(a-b) STORED,whole numeric(12,3) GENERATED ALWAYS AS(b*2) STORED);
            CREATE TABLE app.deep(id integer PRIMARY KEY,p numeric(20,10),q numeric(20,10),product numeric(28,20) GENERATED ALWAYS AS(p*q) STORED);
            INSERT INTO app.lines(id,a,b) VALUES(1,12.34,3),(2,NULL,1),(3,-999999.99,1);
            INSERT INTO app.deep VALUES(1,1.0000000001,1.0000000001);
            """])]);
        Assert.Empty(origin.Failures);
        var catalog=await PostgreSqlCatalogReader.ReadAsync((sql,_)=>origin.ReadText(sql));
        using var imported=Publish(catalog,tables=>new PostgreSqlImportSource(origin.Connect(),tables,false,default),managed:true);
        await using var returned=PostgreSqlServer.Open(NewName());
        var failures=new List<ExportFailure>();
        Prepare(imported.Catalog,To(returned.Name),imported.Database,failures,default);
        Assert.Contains("小数は 20 桁",Assert.Single(failures).Reason,StringComparison.Ordinal);
        Assert.Equal("app.deep",failures[0].Object);
        await ExportAsync(imported.Database,imported.Catalog,To(returned.Name) with{ExcludedTables=["app.deep"]},null,null,default);
        var read=types.Replace("{0}","app.lines",StringComparison.Ordinal)+"COPY (SELECT * FROM app.lines ORDER BY id) TO STDOUT;";
        Assert.Equal(await origin.Run(read),await returned.Run(read));
        // 書いた桁を超える行は、書き戻した DB も断る。
        const string over="INSERT INTO app.lines(id,a,b) VALUES(9,999999.99,1000);";
        await Assert.ThrowsAnyAsync<Exception>(()=>origin.Run(over));
        await Assert.ThrowsAnyAsync<Exception>(()=>returned.Run(over));
    }
    /// <summary>38桁を超えて小数の桁が削られる計算列は、SQL Server と同じ値で書き出し、C# の decimal に収まらない行があるときだけ断る。C1 は AdventureWorks の LineTotal の形。</summary>
    [PostgreSqlFact]public async Task ReducedComputedColumnsAreRefusedOnlyWhenAnAnswerDoesNotFit(){
        var money=Kind("money",false,8,19,4) with{IsNullable=true};
        var table=new TableCatalog("Reduced",[new(0,"Id",integer,false),new(1,"D",Kind("decimal",false,13,20,10),false),new(2,"UnitPrice",money,false),new(3,"Discount",money,false),new(4,"Qty",Kind("smallint",false),false),
            new(5,"C0",Kind("decimal",false,17,38,17),false,ComputedDefinition:"([D]*[D])"),new(6,"C1",Kind("numeric",false,17,38,6),false,ComputedDefinition:"(isnull(([UnitPrice]*((1.0)-[Discount]))*[Qty],(0.0)))")],new("PK_Reduced",[new("Id",false)]));
        object?[][] same=[[1,1.5m,2024.9940m,0.02m,(short)3,null,null],[2,-0.00000001m,null,0.1234m,(short)1,null,null],[3,0m,1.2345m,0.1234m,(short)0,null,null],[4,99999.99999999m,922337203685477.5807m,0m,(short)-32768,null,null],
            [5,1.0000000001m,1.2345m,0.1234m,(short)1,null,null],[6,1m,-1.2345m,0.1234m,(short)1,null,null]];
        foreach(var managed in new[]{false,true}){
            using var source=Publish(Catalog(table),tables=>new Rows(tables,new Dictionary<string,object?[][]>{["Reduced"]=same}),managed);
            await Both(source,async target=>Assert.Equal("""
                1\t2.25000000000000000\t5953.482360
                2\t0.00000000000000010\t0.000000
                3\t0.00000000000000000\t0.000000
                4\t9999999999.99800000000000010\t-30223145490365729364.377600
                5\t1.00000000020000000\t1.082163
                6\t1.00000000000000000\t-1.082163

                """.ReplaceLineEndings("\n").Replace("\\t","\t",StringComparison.Ordinal),await target.Run("COPY (SELECT \"Id\",\"C0\",\"C1\" FROM dbo.\"Reduced\" ORDER BY \"Id\") TO STDOUT;")));
            // C# の答えも、同じ値。
            using(var read=BeginRead(source.Database))
            using(var csharp=new ExportRowReader(ExportRowReader.Rows(read,source.Catalog.Tables.Single().ObjectName),source.Catalog.Tables.Single().Columns,null,"Reduced")){
                var answers=new Dictionary<int,(decimal,decimal)>();
                while(csharp.Read()){answers.Add((int)csharp["Id"],((decimal)csharp["C0"],(decimal)csharp["C1"]));}
                Assert.Equal((2.25m,5953.48236m),answers[1]);
                Assert.Equal((0.0000000000000001m,0m),answers[2]);
                Assert.Equal((0m,0m),answers[3]);
                Assert.Equal((9999999999.9980000000000001m,-30223145490365729364.3776m),answers[4]);
                Assert.Equal((1.0000000002m,1.082163m),answers[5]);
                Assert.Equal((1m,-1.082163m),answers[6]);
            }
            using var other=Publish(Catalog(table),tables=>new Rows(tables,new Dictionary<string,object?[][]>{["Reduced"]=[..same,[7,9999999999.99999999m,1m,0m,(short)1,null,null]]}),managed);
            Assert.Contains("列 C0: "+ComputedDecimalCheck.Reason+"(1 行)",Assert.Single(Refusals(other)).Reason,StringComparison.Ordinal);
            Assert.Empty(Refusals(other,schemaOnly:true));
            // 下見の後に足された行も、書くときに見つける。
            using(var read=BeginRead(other.Database)){
                var error=await Assert.ThrowsAsync<InvalidDataException>(()=>new PostgreSqlExportRows(other.Catalog.Catalog,other.Catalog.Tables.Single()).WriteAsync(read,static _=>Task.CompletedTask,null,default));
                Assert.Contains("列 C0: "+ComputedDecimalCheck.Reason,error.Message,StringComparison.Ordinal);
            }
        }
    }
    internal static DatabaseExportOptions To(string name)=>new(PostgreSqlServer.Administrator,name);
    /// <summary>DB への書き出しと、SQL ファイルを psql で流した DB の両方を確かめる。</summary>
    internal static async Task Both(Published source,Func<PostgreSqlServer,Task> verify,params string[] excluded){
        await using(var target=PostgreSqlServer.Open(NewName())){
            var counts=await ExportAsync(source.Database,source.Catalog,To(target.Name) with{ExcludedViews=excluded},null,null,default);
            Assert.Equal(source.Catalog.Tables.Count,counts.Count);
            await verify(target);
        }
        var file=Path.Combine(Path.GetTempPath(),NewName()+".sql");
        await using var restored=PostgreSqlServer.Open(NewName());
        try{
            await WriteScriptAsync(source.Database,source.Catalog,file,new("",restored.Name){ExcludedViews=excluded},null,null,default);
            await restored.Run($"CREATE DATABASE \"{restored.Name}\" TEMPLATE template0 ENCODING 'UTF8' LOCALE 'C'",administrator:true);
            await restored.Run(await File.ReadAllTextAsync(file));
        }finally{File.Delete(file);}
        await verify(restored);
    }
    internal static List<ExportFailure> Refusals(Published source,bool schemaOnly=false){
        var failures=new List<ExportFailure>();
        Prepare(source.Catalog,new("","any"){SchemaOnly=schemaOnly},source.Database,failures,default);
        return failures;
    }
    private static async Task<string> State(PostgreSqlServer server,string sql){
        try{
            await server.Run(sql);
            return "";
        }catch(PostgreSqlException error){return error.State;}
    }

    /// <summary>索引の1件に入りきらない長さは、書き始める前に、列を外すか、断る。</summary>
    [PostgreSqlFact]public async Task IndexEntriesThatDoNotFitAreFoundFirst(){
        await using var origin=await PostgreSqlServer.CreateAsync([],[("all",["""
            CREATE SCHEMA app;
            CREATE TABLE app.notes(id integer PRIMARY KEY,kind varchar(20),short varchar(50),note text,middle varchar(400),wide varchar(600));
            CREATE INDEX by_kind ON app.notes(kind) INCLUDE(short,note,middle,wide);
            CREATE INDEX by_short ON app.notes(short) INCLUDE(kind,middle);
            """])]);
        Assert.Empty(origin.Failures);
        var catalog=await PostgreSqlCatalogReader.ReadAsync((sql,_)=>origin.ReadText(sql));
        var length=0;
        using(var source=Publish(catalog,tables=>new Rows(tables,new Dictionary<string,object?[][]>{["notes"]=[[1,"a","b",Noise(100),Noise(100),Noise(100)]]}))){
            var plan=Prepare(source.Catalog,To("any"),source.Database,[],default);
            var difference=Assert.Single(plan.Differences,static item=>item.Code=="POSTGRESQL_INDEX_INCLUDE");
            Assert.Contains("索引 by_kind の INCLUDE から、列 note、wide を外します。",difference.Difference);
            await Both(source,async target=>{
                Assert.Equal("by_kind|kind,short,middle\nby_short|short,kind,middle\n",(await target.Run("COPY (SELECT i.indexrelid::regclass::text||'|'||string_agg(a.attname,',' ORDER BY a.attnum) FROM pg_index i JOIN pg_attribute a ON a.attrelid=i.indexrelid WHERE NOT i.indisprimary AND i.indrelid='app.notes'::regclass GROUP BY i.indexrelid ORDER BY 1) TO STDOUT;")).Replace("app.","",StringComparison.Ordinal).Replace("\r","",StringComparison.Ordinal));
                // 残した列は、いちばん長い値でも書ける。
                await target.Run($"INSERT INTO app.notes VALUES(2,'{Noise(20)}','{Noise(50)}','{Noise(3000)}','{Noise(400)}','{Noise(600)}');");
            });
        }
        // 上限ちょうどまでは書ける。その上は、キーなので外せず、断る。
        catalog=catalog with{Schemas=[..catalog.Schemas.Select(static schema=>schema.Name!="app"?schema:new SchemaCatalog("app",[..schema.Tables.Select(static table=>new TableCatalog(table.Name,table.Columns,table.PrimaryKey,[new("by_note",[new("note",false)])]))]))]};
        foreach(var (bytes,fits) in new[]{(2676,true),(2688,false),(3000,false)}){
            using var source=Publish(catalog,tables=>new Rows(tables,new Dictionary<string,object?[][]>{["notes"]=[[1,"a","b",Noise(bytes/3),null,null],[2,null,null,null,null,null]]}));
            if(fits){await Both(source,static _=>Task.CompletedTask);}
            else{Assert.Equal(("app.notes","一意の制約 by_note: 値が長すぎて、PostgreSQL の索引に入らないことがあります。索引の1件は 2704 バイトまでです(1 行)。"),(Assert.Single(Refusals(source)).Object,Refusals(source)[0].Reason));}
            Assert.Empty(Refusals(source,schemaOnly:true));
        }

        // 縮まない文字の並び。1文字が3バイト。
        string Noise(int count){
            var random=new Random(count+length++);
            return string.Create(count,random,static (span,random)=>{foreach(ref var character in span){character=(char)random.Next(0x4E00,0x9000);}});
        }
    }

    // ---- 往復 ----
    [PostgreSqlFact]public async Task PostgreSqlComesBackUnchanged(){
        await using var origin=await PostgreSqlServer.CreateAsync([],[("schema",[""""
            CREATE SCHEMA app;CREATE SCHEMA "O'Brien ""x""";
            CREATE SEQUENCE app.numbers AS integer INCREMENT BY 3 MINVALUE 1 MAXVALUE 100 START WITH 4 CYCLE;SELECT nextval('app.numbers'),nextval('app.numbers');
            CREATE SEQUENCE app.fresh;
            CREATE TABLE app.kinds(id integer PRIMARY KEY,b boolean,small seamless.tinyint,i2 smallint,i8 bigint,r real,d double precision,n numeric(28,10),u uuid,dt date,t time,ts timestamp,bin bytea,txt text,v varchar(4),c char(4));
            INSERT INTO app.kinds VALUES
                (1,true,255,-32768,-9223372036854775808,1.5,0.1,123456789012345678.0123456789,'00112233-4455-6677-8899-aabbccddeeff','0001-01-01','23:59:59.999999','0001-01-01','\x00ff',E'a\tb\r\n\\c ''日本\x01','😀ab','a'),
                (2,false,0,32767,9223372036854775807,0,1.7976931348623157e308,-0.0000000001,'ffffffff-ffff-ffff-ffff-ffffffffffff','9999-12-31','00:00:00','9999-12-31 23:59:59.999999','','','a  ',''),
                (3,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL),
                (4,true,1,1,1,1.17549435e-38,5e-324,1,'00000000-0000-0000-0000-000000000000','2024-02-29','12:30:15','2024-02-29 12:30:15.123456','\x5c','\N','\N','日本  ');
            CREATE TABLE app.up(id bigint GENERATED ALWAYS AS IDENTITY (START WITH 10 INCREMENT BY 5) PRIMARY KEY,code varchar(5) COLLATE "C" NOT NULL UNIQUE NULLS NOT DISTINCT);
            INSERT INTO app.up(code) VALUES('a'),('a '),('A'),('gone');DELETE FROM app.up WHERE code='gone';
            CREATE TABLE app.down(id integer GENERATED ALWAYS AS IDENTITY (START WITH -1 INCREMENT BY -2 MINVALUE -100 MAXVALUE -1) PRIMARY KEY,code varchar(5) COLLATE "C" REFERENCES app.up(code) ON DELETE CASCADE ON UPDATE SET NULL,
                up bigint CONSTRAINT "to up" REFERENCES app.up ON DELETE SET NULL);
            INSERT INTO app.down(code,up) VALUES('a ',20),(NULL,NULL);
            CREATE TABLE app.tickets(id integer PRIMARY KEY,n integer NOT NULL DEFAULT nextval('app.numbers'));
            CREATE TABLE app.moments(id integer PRIMARY KEY,d date DEFAULT '2024-02-29',t time DEFAULT '23:59:59.999999',s time(0) DEFAULT '01:02:03',ts timestamp DEFAULT '2026-01-02 03:04:05',ts3 timestamp(3) DEFAULT '0001-01-01 00:00:00.123');
            CREATE TABLE app.unused(id smallint GENERATED ALWAYS AS IDENTITY (START WITH 7) PRIMARY KEY);
            CREATE TABLE "O'Brien ""x"""."it's ""\ here"("a ""b"" 'c' \" integer PRIMARY KEY,"日本 語" text);
            INSERT INTO "O'Brien ""x"""."it's ""\ here" VALUES(1,'x');
            """"])]);
        Assert.Empty(origin.Failures);
        var before=await PostgreSqlCatalogReader.ReadAsync((sql,_)=>origin.ReadText(sql));
        Assert.Empty(before.ImportIssues??[]);
        using var source=Publish(before,tables=>new PostgreSqlImportSource(origin.Connect(),tables,false,default),managed:true);
        Assert.Empty(Refusals(source));
        Assert.Contains(Prepare(source.Catalog,new("","any"),source.Database,[],default).Differences,static item=>item.Code=="POSTGRESQL_SEQUENCE_POSITION");
        await Both(source,async target=>{
            var after=await PostgreSqlCatalogReader.ReadAsync((sql,_)=>target.ReadText(sql));
            Assert.Equal(Shape(before),Shape(after));
            foreach(var name in before.Schemas.SelectMany(static schema=>schema.Tables.Select(table=>$"\"{schema.Name.Replace("\"","\"\"")}\".\"{table.Name.Replace("\"","\"\"")}\""))){
                var read=$"COPY (SELECT * FROM {name} ORDER BY 1) TO STDOUT;";
                Assert.Equal(await origin.Run(read),await target.Run(read));
            }
            // 番号の続き。公開した DB の行だけから決めるので、消した行の番号は、もう1度使う。
            const string next="""
                INSERT INTO app.up(code) VALUES('n');INSERT INTO app.down DEFAULT VALUES;INSERT INTO app.unused DEFAULT VALUES;INSERT INTO app.tickets(id) VALUES(1);
                COPY (SELECT (SELECT max(id) FROM app.up),(SELECT min(id) FROM app.down),(SELECT max(id) FROM app.unused),(SELECT n FROM app.tickets),nextval('app.numbers'),nextval('app.fresh')) TO STDOUT;
                """;
            Assert.Equal("25\t-5\t7\t10\t13\t1\n",await target.Run(next));
            const string moments="INSERT INTO app.moments(id) VALUES(1);COPY app.moments TO STDOUT;";
            Assert.Equal("1\t2024-02-29\t23:59:59.999999\t01:02:03\t2026-01-02 03:04:05\t0001-01-01 00:00:00.123\n",await target.Run(moments));
        });
        Assert.Equal("30\t-5\t7\t10\t1\n",await origin.Run("COPY (SELECT nextval(pg_get_serial_sequence('app.up','id')),nextval(pg_get_serial_sequence('app.down','id')),nextval(pg_get_serial_sequence('app.unused','id')),nextval('app.numbers'),nextval('app.fresh')) TO STDOUT;"));

        static string Shape(DatabaseCatalog catalog)=>string.Join("\n",catalog.Schemas.OrderBy(static schema=>schema.Name,StringComparer.Ordinal).SelectMany(static schema=>schema.Tables.OrderBy(static table=>table.Name,StringComparer.Ordinal).SelectMany(table=>
            table.Columns.Select(column=>$"{column.Ordinal} {column.Name} {Type(table,column)} {column.IsIdentity} {column.IdentitySeed} {column.IdentityIncrement} {column.DefaultDefinition} {column.ComputedDefinition}")
            .Prepend(schema.Name+"."+table.Name).Append("PK "+table.PrimaryKey?.Name+" "+string.Join(",",table.PrimaryKey?.Columns??[]))
            .Concat(table.UniqueKeys.Select(static key=>"UQ "+key.Name+" "+string.Join(",",key.Columns)).Order(StringComparer.Ordinal))
            .Concat(table.ForeignKeys.Select(static key=>$"FK {key.Name} {key.ReferencedSchema}.{key.ReferencedTable} {string.Join(",",key.Columns)} {key.DeleteAction} {key.UpdateAction}").Order(StringComparer.Ordinal)))));
        // 管理画面の取り込みでは、キーでない文字の列の長さと、char と varchar の違いを C# に残さない。どの製品への書き出しでも同じ。
        static string Type(TableCatalog table,ColumnCatalog column)=>column.Type.Kind==DatabaseTypeKind.String&&table.UniqueKeys.All(key=>key.Columns.All(item=>item.Name!=column.Name))&&table.ForeignKeys.All(key=>key.Columns.All(item=>item.Column!=column.Name))
            ?"text "+column.Type.IsNullable:column.Type.ToString();
    }

    // ---- SQL Server から来た形 ----
    private static readonly DatabaseType integer=new(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
    private static DatabaseType Text(string type,int length,bool nullable=true)=>new(DatabaseTypeKind.String,nullable,length,SqlTypeName:type,Collation:order);
    private static DatabaseType Kind(string type,bool nullable=true,short length=0,byte precision=0,byte scale=0)=>SqlServerTypeMapper.Map(type,nullable,length,precision,scale);
    private static DatabaseCatalog Catalog(params TableCatalog[] tables)=>new("Exported",[new("dbo",tables)],order);
    private static ColumnCatalog Id(int ordinal=0)=>new(ordinal,"Id",integer,false);

    [PostgreSqlFact]public async Task SqlServerRulesKeepWorking(){
        var items=new TableCatalog("Items",[
            Id() with{IsIdentity=true,IdentitySeed=5,IdentityIncrement=5},
            new(1,"Code",Text("nvarchar",10,false),false),
            new(2,"Flag",Kind("bit",false),false,"((1))"),
            new(3,"Price",Kind("money",false,8,19,4),false,"((0))"),
            new(4,"Qty",new(DatabaseTypeKind.Int16,false,SqlTypeName:"smallint"),false,"((-3))"),
            new(5,"Tiny",new(DatabaseTypeKind.Byte,true,SqlTypeName:"tinyint"),false),
            new(6,"Made",new(DatabaseTypeKind.DateTime,false,SqlTypeName:"datetime"),false,"(getdate())"),
            new(7,"Stamp",new(DatabaseTypeKind.DateTime,true,Scale:7,SqlTypeName:"datetime2"),false,"(sysutcdatetime())"),
            new(8,"Mark",new(DatabaseTypeKind.Guid,false,SqlTypeName:"uniqueidentifier"),false,"(newid())"),
            new(9,"Fixed",Text("char",4),false,"('ab')"),
            new(10,"Note",Text("nvarchar",-1),false,"(N'日''本')"),
            new(11,"Bytes",new(DatabaseTypeKind.Binary,true,3,SqlTypeName:"binary"),false),
            new(12,"Total",Kind("money",true,8,19,4),false,ComputedDefinition:"([Qty]*[Price])"),
            new(13,"Label",Text("nvarchar",-1),false,ComputedDefinition:"(concat([Code],N':',[Note]))")
        ],new("PK_Items",[new("Id",false)]),[new("UQ_Items_Code",[new("Code",false)])],checkConstraints:[
            new("CK_Items_Price","([Price]>=(0))",false),
            new("CK_Items_Off","([Qty]>(1000))",true){IsNotTrusted=true},
            new("CK_Items_Later","([Qty]<(100))",false){IsNotTrusted=true},
            new("CK_Items_Like","([Fixed] like 'a%')",false)
        ]){
            SecondaryIndexes=[new("IX_Items_Qty","Qty")],
            AdditionalIndexes=[new("UX_Items_Tiny",null,new(SqlAdditionalIndexKind.Nonclustered,true,[new("Tiny",true),new("Fixed",false)],["Note"],new(0,false,false,true,true)))]
        };
        var children=new TableCatalog("Children",[Id(),new(1,"Item",integer with{IsNullable=true},false),new(2,"Code",Text("nvarchar",10),false)],new("PK_Children",[new("Id",false)]),
            foreignKeys:[new("FK_Children_Item","dbo","Items",[("Item","Id")],"CASCADE","NO_ACTION"),new("FK_Children_Off","dbo","Items",[("Item","Id")],"NO_ACTION","NO_ACTION"){IsDisabled=true,IsNotTrusted=true}]);
        var made=new DateTime(2024,2,29,12,30,15,123);
        using var source=Publish(Catalog(items,children),tables=>new Rows(tables,new Dictionary<string,object?[][]>{
            ["Items"]=[
                [5,"Abc",true,1.5m,(short)2,(byte)1,made,made.AddTicks(4560),Guid.Empty,"a   ",null,new byte[]{1,2,3},null,null],
                [15,"x",false,922337203685477.5807m,(short)1,null,made,null,Guid.Empty,"A","é\t",null,null,null],
                [10,"many",false,0m,(short)200,(byte)2,made,null,Guid.Empty,null,"",null,null,null]],
            ["Children"]=[[1,5,"abc"],[2,null,null]]
        }));
        Assert.Empty(Refusals(source));
        var plan=Prepare(source.Catalog,new("","any"),source.Database,[],default);
        // 長さの上限の無い Note は、索引の1件に入りきらないおそれがあるので、INCLUDE から外す。
        Assert.Equal(["POSTGRESQL_BINARY_LENGTH","POSTGRESQL_INDEX_INCLUDE","POSTGRESQL_TEXT_ORDER","POSTGRESQL_DEFAULT_TIME"],plan.Differences.Select(static item=>item.Code));
        await Both(source,async target=>{
            Assert.Equal("""
                5	Abc	t	1.5000	2	1	2024-02-29 12:30:15.123	2024-02-29 12:30:15.123456	00000000-0000-0000-0000-000000000000	a   	\N	\\x010203	3.0000	Abc:
                10	many	f	0.0000	200	2	2024-02-29 12:30:15.123	\N	00000000-0000-0000-0000-000000000000	\N		\N	0.0000	many:
                15	x	f	922337203685477.5807	1	\N	2024-02-29 12:30:15.123	\N	00000000-0000-0000-0000-000000000000	A	é\t	\N	922337203685477.5807	x:é\t

                """.ReplaceLineEndings("\n"),await target.Run("COPY (SELECT * FROM dbo.\"Items\" ORDER BY 1) TO STDOUT;"));
            Assert.Equal("1\t5\tabc\n2\t\\N\t\\N\n",await target.Run("COPY (SELECT * FROM dbo.\"Children\" ORDER BY 1) TO STDOUT;"));
            // 既定値と番号の続き。
            Assert.Equal("20\tt\t0.0000\t-3\tab\t日'本\t0.0000\tnew:日'本\tt\tt\n",await target.Run("""
                INSERT INTO dbo."Items"("Code") VALUES('new');
                COPY (SELECT "Id","Flag","Price","Qty","Fixed","Note","Total","Label","Made" BETWEEN LOCALTIMESTAMP-interval '1 minute' AND LOCALTIMESTAMP+interval '1 minute' AND "Made"="Made"::timestamp(3),
                    "Stamp" BETWEEN (now() AT TIME ZONE 'UTC')-interval '1 minute' AND (now() AT TIME ZONE 'UTC')+interval '1 minute' FROM dbo."Items" WHERE "Code"='new') TO STDOUT;
                """));
            // 守られる決まりと、止めてある決まり。
            (string Sql,string State)[] writes=[
                ("INSERT INTO dbo.\"Items\"(\"Code\") VALUES('ABC  ')","23505"),
                ("INSERT INTO dbo.\"Items\"(\"Code\",\"Tiny\",\"Fixed\") VALUES('t',1,'A')","23505"),
                ("INSERT INTO dbo.\"Items\"(\"Code\",\"Tiny\",\"Fixed\") VALUES('t',2,NULL)","23505"),
                ("INSERT INTO dbo.\"Items\"(\"Code\",\"Tiny\") VALUES('t',256)","23514"),
                ("INSERT INTO dbo.\"Items\"(\"Code\",\"Price\") VALUES('t',-0.0001)","23514"),
                ("INSERT INTO dbo.\"Items\"(\"Code\",\"Qty\") VALUES('t',100)","23514"),
                ("INSERT INTO dbo.\"Items\"(\"Code\",\"Fixed\") VALUES('t','b')","23514"),
                ("INSERT INTO dbo.\"Items\"(\"Code\",\"Total\") VALUES('t',1)","428C9"),
                ("INSERT INTO dbo.\"Items\"(\"Id\",\"Code\") VALUES(1,'t')","428C9"),
                ("INSERT INTO dbo.\"Children\"(\"Id\",\"Item\") VALUES(3,999)","23503"),
                ("INSERT INTO dbo.\"Items\"(\"Code\",\"Tiny\",\"Fixed\") VALUES('t',3,'AZ')","")];
            foreach(var (sql,state) in writes){Assert.Equal((sql,state),(sql,await State(target,sql)));}
            Assert.Equal("1\n",await target.Run("DELETE FROM dbo.\"Items\" WHERE \"Code\"='abc';COPY (SELECT count(*) FROM dbo.\"Children\") TO STDOUT;"));
        });
    }

    /// <summary>書けない既定値は、それだけを外して知らせる。表、行、外部キーは残り、書ける既定値は働く。</summary>
    [PostgreSqlFact]public async Task DefaultsThatPostgreSqlCannotKeepAreLeftOut(){
        static ColumnCatalog Given(int ordinal,string name,string type,string value,bool nullable)=>new(ordinal,name,Kind(type,nullable,8,0,7),false,value);
        var dated=new TableCatalog("Dated",[Id(),
            // 言葉の設定や、日付の並びの設定で答えが変わる日付。
            Given(1,"Swapped","datetime","('2026-01-02')",false),Given(2,"Slashed","datetime2","('01/02/2026')",true),Given(3,"Named","datetime2","('Jan 2 2026')",true),
            Given(4,"Clock","time","(getdate())",true),
            Given(5,"Fixed","datetime2","('2026-01-02')",false),new(6,"Kept",integer,false,"((7))")],new("PK_Dated",[new("Id",false)]));
        var child=new TableCatalog("Child",[Id(),new(1,"Item",integer,false)],new("PK_Child",[new("Id",false)]),
            foreignKeys:[new("FK_Child","dbo","Dated",[("Item","Id")],"CASCADE","NO_ACTION")]);
        // 外した既定値の列を省く手続きだけを断る。書ける既定値は、省いてもよい。
        static RoutineCatalog Adds(string name,string columns,string values)=>new("dbo",name,RoutineKind.StoredProcedure,null,[new(1,"@Id",integer,false),new(2,"@At",Kind("datetime2",true,8,0,7),false)],[],
            $"CREATE PROCEDURE [dbo].[{name}] @Id int,@At datetime2(7) AS SET NOCOUNT ON INSERT INTO [dbo].[Dated]([Id],{columns}) VALUES(@Id,{values})",true,0,0){SourceObjectType="P"};
        var catalog=new DatabaseCatalog("Exported",[new("dbo",[dated,child],routines:[Adds("Every","[Swapped],[Slashed],[Named],[Clock]","@At,@At,NULL,NULL"),Adds("Short","[Swapped],[Slashed],[Clock]","@At,@At,NULL")])],order);
        var made=new DateTime(2024,2,29,12,30,15);
        using var source=Publish(catalog,tables=>new Rows(tables,new Dictionary<string,object?[][]>{["Dated"]=[[1,made,made,null,new TimeOnly(1,2,3),made,3]],["Child"]=[[1,1]]}));
        var refusal=Assert.Single(Refusals(source));
        Assert.Equal("dbo.Short",refusal.Object);
        Assert.Contains("既定値を書き出せなかった列を省く INSERT は、違う値が入るため書けません。 dbo.Dated.Named",refusal.Reason,StringComparison.Ordinal);
        var differences=Prepare(source.Catalog,new("","any"),source.Database,[],default).Differences;
        foreach(var difference in differences){output.WriteLine(difference.Column+" "+difference.Difference);}
        // 外した今の時刻は、時刻が少しずつ違うことの知らせには入れない。
        Assert.All(differences,static item=>Assert.Equal("POSTGRESQL_DEFAULT",item.Code));
        Assert.Equal([("Swapped","'2026-01-02'"),("Slashed","'01/02/2026'"),("Named","'Jan 2 2026'"),("Clock","getdate()")],
            differences.Select(static item=>(item.Column,item.Difference.Split("元の値: ")[1].Split("。理由: ")[0])));
        await Both(source,async target=>{
            Assert.Equal("1\t2024-02-29 12:30:15\t2024-02-29 12:30:15\t\\N\t01:02:03\t2024-02-29 12:30:15\t3\n",await target.Run("COPY (SELECT * FROM dbo.\"Dated\") TO STDOUT;"));
            // 空にできない列は、値を省くとエラーになる。空にできる列には NULL が入る。
            Assert.Equal("23502",await State(target,"INSERT INTO dbo.\"Dated\"(\"Id\") VALUES(2)"));
            Assert.Equal("2\t2026-01-02 00:00:00\t\\N\t\\N\t\\N\t2026-01-02 00:00:00\t7\n",await target.Run("INSERT INTO dbo.\"Dated\"(\"Id\",\"Swapped\") VALUES(2,'2026-01-02');COPY (SELECT * FROM dbo.\"Dated\" WHERE \"Id\"=2) TO STDOUT;"));
            Assert.Equal("3\t2025-03-04 00:00:00\t2025-03-04 00:00:00\t\\N\t\\N\t2026-01-02 00:00:00\t7\n",await target.Run("CALL dbo.\"Every\"(3,'2025-03-04');COPY (SELECT * FROM dbo.\"Dated\" WHERE \"Id\"=3) TO STDOUT;"));
            Assert.Equal("23503",await State(target,"INSERT INTO dbo.\"Child\"(\"Id\",\"Item\") VALUES(2,9)"));
            Assert.Equal("0\n",await target.Run("DELETE FROM dbo.\"Dated\" WHERE \"Id\"=1;COPY (SELECT count(*) FROM dbo.\"Child\") TO STDOUT;"));
        },"dbo.Short");
    }

    // ---- 条件と計算の答え ----
    [PostgreSqlFact]public async Task ConditionsAndCalculationsGiveTheSameAnswers(){
        string[] conditions=[
            "[A]>[B]","[A]=[B] OR [B] IS NULL","[A]<>1 AND [N]>=2.5","[M]<[N]","[M]>(-1.25)","[N] IS NOT NULL",
            "[S]=N'abc'","[S]<>N'ABC '","[S]=[F]","upper([S])='ABC'","[S] LIKE N'a%'","[S] NOT LIKE N'_b%'","[F] LIKE 'a%'","[S] LIKE N'%\\%'","[S]='' OR [F]=' '","[S] LIKE N'[A-C]b%'","[S] NOT LIKE N'%[^a-z]'","[F] LIKE '[^b-z][b-c]'","[F] LIKE 'ab[c-e]'",
            "[D]>='20240229'","[W]>'2024-02-28T12:00:00'","[D]<=[W]","[W]<getdate()","[D]>dateadd(year,(-200),getdate())"];
        // 保存時の検査の計算が無い条件は、答えをここに書く。
        static bool? Same(object? left,object? right)=>left is string a&&right is string b?string.Equals(a.TrimEnd(' '),b.TrimEnd(' '),StringComparison.OrdinalIgnoreCase):null;
        static bool? Either(bool? left,bool? right)=>left|right;
        var written=new Dictionary<string,Func<object?[],bool?>>{
            ["[S]=[F]"]=static row=>Same(row[5],row[6]),
            ["[S]='' OR [F]=' '"]=static row=>Either(Same(row[5],""),Same(row[6],"")),
            ["[F] LIKE 'a%'"]=static row=>((string?)row[6])?.StartsWith("a",StringComparison.OrdinalIgnoreCase),
            ["[S] LIKE N'[A-C]b%'"]=static row=>SqlLike.IsUnicodeMatch((string?)row[5],"[A-C]b%",SqlCollation.Get(order)),
            ["[S] NOT LIKE N'%[^a-z]'"]=static row=>!SqlLike.IsUnicodeMatch((string?)row[5],"%[^a-z]",SqlCollation.Get(order)),
            ["[F] LIKE '[^b-z][b-c]'"]=static row=>SqlLike.IsMatch((string?)row[6],"[^b-z][b-c]",SqlCollation.Get(order)),
            ["[F] LIKE 'ab[c-e]'"]=static row=>SqlLike.IsMatch((string?)row[6],"ab[c-e]",SqlCollation.Get(order)),
            ["[D]>='20240229'"]=static row=>(DateOnly?)row[7] is{} day?day>=new DateOnly(2024,2,29):null,
            ["[W]>'2024-02-28T12:00:00'"]=static row=>(DateTime?)row[8] is{} moment?moment>new DateTime(2024,2,28,12,0,0):null,
            ["[D]<=[W]"]=static row=>row is[_,_,_,_,_,_,_,DateOnly day,DateTime moment,..]?day.ToDateTime(TimeOnly.MinValue)<=moment:null
        };
        // C# の計算列にできる形だけ。
        string[] calculations=["[A]+[B]","[A]*[N]","[N]-[M]","isnull([A],(0))","isnull(N'#'+CONVERT([nvarchar](12),[A]),N'none')","concat([S],N'/',[G])","CASE WHEN [A] IS NULL THEN CONVERT([bit],(0)) ELSE CONVERT([bit],(1)) END","isnull([N],(1.5))*(2)"];
        ColumnCatalog[] columns=[Id(),new(1,"A",integer with{IsNullable=true},false),new(2,"B",integer with{IsNullable=true},false),new(3,"M",Kind("money",true,8,19,4),false),new(4,"N",Kind("decimal",true,9,12,2),false),
            new(5,"S",Text("nvarchar",20),false),new(6,"F",Text("varchar",4),false),new(7,"D",Kind("date"),false),new(8,"W",Kind("datetime"),false),new(9,"G",Text("nvarchar",4),false)];
        var results=new[]{integer,Kind("decimal",true,17,23,2),Kind("decimal",true,17,20,4),integer,Text("nvarchar",13),Text("nvarchar",25),Kind("bit"),Kind("decimal",true,17,23,2)};
        var table=new TableCatalog("Items",[..columns,..calculations.Select((text,index)=>new ColumnCatalog(10+index,"C"+index,results[index] with{IsNullable=index is not(3 or 4 or 5 or 6 or 7)},false,ComputedDefinition:"("+text+")"))],new("PK_Items",[new("Id",false)]),
            checkConstraints:[..conditions.Select(static (text,index)=>new CheckConstraintCatalog("CK_"+index,"("+text+")",false))]);
        var generated=CSharpDatabaseGenerator.Generate(Catalog(table),new ViewImportOptions(new SqlServerViewTranslator()));
        Assert.DoesNotContain(generated.Compatibility,static issue=>issue.Code=="COMPUTED_GETTER_NOT_TRANSLATED");
        int?[] numbers=[null,0,1,-2,7];
        decimal?[] amounts=[null,2.5m,-1.25m,100m];
        string?[] texts=[null,"","abc","ABC  ","b\\c","Abd","é"];
        string?[] shorts=[null," ","ab","ABC"];
        DateTime?[] moments=[null,new(2024,2,29,12,0,0),new(1999,12,31,23,59,59,997),new(2024,2,29)];
        var random=new Random(20261224);
        T Any<T>(T[] values)=>values[random.Next(values.Length)];
        var rows=Enumerable.Range(1,300).Select(id=>new object?[]{id,Any(numbers),Any(numbers),Any(amounts),Any(amounts),Any(texts),Any(shorts),Any(moments) is{} day?DateOnly.FromDateTime(day):null,Any(moments),Any(shorts)}.Concat(new object?[calculations.Length]).ToArray()).ToArray();
        using var source=Publish(Catalog(table),tables=>new Rows(tables,new Dictionary<string,object?[][]>{["Items"]=rows}));
        // 答えが偽になる行も入れたいので、CHECK を止めて書き出し、式だけを取り出して比べる。
        var published=source.Catalog with{Catalog=source.Catalog.Catalog with{Schemas=[..source.Catalog.Catalog.Schemas.Select(static schema=>schema with{Tables=[..schema.Tables.Select(static item=>item with{CheckConstraints=[..item.CheckConstraints.Select(static check=>check with{IsDisabled=true})]})]})]}};
        await using var target=PostgreSqlServer.Open(NewName());
        await ExportAsync(source.Database,published,To(target.Name),null,null,default);
        var checks=(await target.Run("COPY (SELECT conname,pg_get_expr(conbin,conrelid) FROM pg_constraint WHERE contype='c' AND conrelid='dbo.\"Items\"'::regclass ORDER BY substr(conname,4)::integer) TO STDOUT;")).TrimEnd('\n').Split('\n').Select(static line=>line.Split('\t')[1].Replace(@"\\",@"\",StringComparison.Ordinal)).ToArray();
        Assert.Equal(conditions.Length,checks.Length);
        var script=string.Join(",",checks.Select(static check=>"COALESCE("+check+",true)").Concat(calculations.Select(static (_,index)=>"\"C"+index+"\"")));
        var answers=(await target.Run("COPY (SELECT "+script+" FROM dbo.\"Items\" ORDER BY \"Id\") TO STDOUT;")).TrimEnd('\n').Split('\n').Select(static line=>line.Split('\t')).ToArray();
        // 元の答えは、公開した DB の C# の規則に聞く。規則にならない条件は、保存時の検査に使う計算に聞く。
        var row=source.Assembly.GetType("Exported.Tables.dbo.Items",true)!;
        var properties=row.GetProperties(BindingFlags.Public|BindingFlags.Instance).Where(static property=>property.GetIndexParameters().Length==0).ToDictionary(DatabaseNames.Of,StringComparer.Ordinal);
        var bind=typeof(SqlServerImportedTableChecks).GetNestedType("For`1",BindingFlags.NonPublic)!.MakeGenericType(row).GetMethod("Bind",BindingFlags.NonPublic|BindingFlags.Static)!;
        var rules=source.Assembly.GetType("Exported.TableRules.dbo.Items",true)!.GetNestedType("Check",BindingFlags.NonPublic|BindingFlags.Public)!;
        var answer=conditions.Select((condition,index)=>rules.GetMethod("CK_"+index,BindingFlags.NonPublic|BindingFlags.Public|BindingFlags.Static) is{} rule?item=>(bool?)rule.Invoke(null,[item])
            :new Func<object,bool?>(item=>(bool?)((Delegate)bind.Invoke(null,[SqlServerConstraintExpression.Parse(condition,check:true),properties])!).DynamicInvoke(item))).ToArray();
        using var read=BeginRead(source.Database);
        var items=ExportRowReader.Rows(read,source.Catalog.Tables.Single().ObjectName).Cast<object>().OrderBy(item=>(int)row.GetProperty("Id")!.GetValue(item)!).ToArray();
        Assert.Equal(300,items.Length);
        var wrong=new List<string>();
        for(var index=0;index<items.Length;index++){
            for(var check=0;check<conditions.Length;check++){
                var expected=(written.TryGetValue(conditions[check],out var known)?known(rows[index]):answer[check](items[index]))??true;
                if(answers[index][check]!=(expected?"t":"f")){wrong.Add($"{conditions[check]} → {checks[check]} [{string.Join("|",rows[index])}] C# {expected}");}
            }
            for(var item=0;item<calculations.Length;item++){
                var text=new global::System.Text.StringBuilder();
                var value=row.GetProperty("C"+item)!.GetValue(items[index]);
                PostgreSqlExportRows.Append(text,value switch{null=>DBNull.Value,Seamless.Database.SqlServer.Types.IFixedDecimal number=>number.Value,Seamless.Database.SqlServer.Types.Bit bit=>(bool)bit,_=>value},NativeTypeSource.Describe(results[item],order)!);
                var actual=answers[index][conditions.Length+item];
                if(value is Seamless.Database.SqlServer.Types.IFixedDecimal or decimal?decimal.Parse(actual,CultureInfo.InvariantCulture)!=decimal.Parse(text.ToString(),CultureInfo.InvariantCulture):actual!=text.ToString()){
                    wrong.Add($"{calculations[item]} [{string.Join("|",rows[index])}] C# {text} PostgreSQL {actual}");
                }
            }
        }
        foreach(var message in wrong.Take(20)){output.WriteLine(message);}
        Assert.Empty(wrong);
        // どの条件も、真と偽の両方の答えが出る材料であること。
        for(var check=0;check<conditions.Length;check++){Assert.True(answers.Select(line=>line[check]).Distinct().Count()==2||conditions[check].Contains("getdate",StringComparison.Ordinal),conditions[check]);}
    }

    // ---- ビュー、関数、手続き ----
    // MySQL の照合順序は、形の違う引用符と後ろの空白を区別する。C# と PostgreSQL の答えと並びを比べる。
    [PostgreSqlFact]public async Task QuotesOfMySqlCollationsAreKeptApart(){
        var version=await PostgreSqlServer.MajorVersionAsync();
        foreach(var collation in new[]{"Latin1_General_100_CI_AI_NOPAD","Latin1_General_100_CI_AS_NOPAD","Latin1_General_100_CS_AS_KS_WS_NOPAD"}){
            string[] values=["“","”","″","'","’","‘b","'b","a","a ","A","á","","“a","\"a","＇","ａ"];
            var text=Text("nvarchar",10,false) with{Collation=collation};
            var items=new TableCatalog("Items",[Id(),new(1,"Code",text,false)],new("PK_Items",[new("Id",false)]),checkConstraints:[new("CK_Items_Code","([Code]<>N'\"')",false)]);
            var catalog=new DatabaseCatalog("Exported",[new("dbo",[items],[
                new("Pairs",[new(0,"A",integer,false),new(1,"B",integer,false)],null,"CREATE VIEW dbo.Pairs AS SELECT a.Id AS A,b.Id AS B FROM dbo.Items AS a INNER JOIN dbo.Items AS b ON a.Code=b.Code;"),
                new("Before",[new(0,"A",integer,false),new(1,"B",integer,false)],null,"CREATE VIEW dbo.Before AS SELECT a.Id AS A,b.Id AS B FROM dbo.Items AS a INNER JOIN dbo.Items AS b ON a.Id<>b.Id WHERE a.Code<b.Code;")])],collation);
            using var source=Publish(catalog,tables=>new Rows(tables,new Dictionary<string,object?[][]>{["Items"]=[..values.Select((value,index)=>new object?[]{index+1,value})]}));
            Assert.Empty(source.Generated.Compatibility);
            Assert.Empty(Refusals(source));
            var order=Seamless.Database.SqlServer.Functions.SqlCollation.Get(collation);
            string Expected(Func<int,bool> matches)=>string.Concat(Enumerable.Range(0,values.Length).SelectMany(a=>Enumerable.Range(0,values.Length).Where(b=>matches(order.Compare(values[a],values[b]))).Select(b=>$"{a+1}\t{b+1}\n")));
            if(version<19&&!collation.Contains("_CS_",StringComparison.Ordinal)){
                // 版18は、引用符を分ける決まりと、大小を区別しない決まりを、いっしょに使えない。違う答えの DB を作らずに止まること。
                await using var stopped=PostgreSqlServer.Open(NewName());
                var message="";
                try{await ExportAsync(source.Database,source.Catalog,To(stopped.Name),null,null,default);}catch(Exception error){message=error.ToString();}
                Assert.Contains("PostgreSQL 19 以上へ書き出してください",message,StringComparison.Ordinal);
                continue;
            }
            await Both(source,async target=>{
                Assert.Equal(Expected(static result=>result==0),await target.Run("COPY (SELECT * FROM dbo.\"Pairs\" ORDER BY 1,2) TO STDOUT;"));
                Assert.Equal(Expected(static result=>result<0),await target.Run("COPY (SELECT * FROM dbo.\"Before\" ORDER BY 1,2) TO STDOUT;"));
                Assert.Equal("",await State(target,"INSERT INTO dbo.\"Items\" VALUES(100,'„');"));
                Assert.Equal("23514",await State(target,"INSERT INTO dbo.\"Items\" VALUES(101,'\"');"));
            });
        }
    }

    [PostgreSqlFact]public async Task ViewsAndRoutinesAreWrittenInAWorkingOrder(){
        var amount=Kind("money",true,8,19,4);
        var items=new TableCatalog("Items",[Id(),new(1,"Code",Text("nvarchar",10,false),false),new(2,"Price",amount,false)],new("PK_Items",[new("Id",false)]));
        // 名前の順では、使う物が使われる物より先になる。
        var catalog=new DatabaseCatalog("Exported",[new("dbo",[items],[
            new("AFirst",[new(0,"Id",integer,false),new(1,"Doubled",amount,false)],null,"CREATE VIEW dbo.AFirst AS SELECT Id,Doubled FROM dbo.ZLast WHERE Doubled>10;"),
            new("ZLast",[new(0,"Id",integer,false),new(1,"Doubled",amount,false)],null,"CREATE VIEW dbo.ZLast AS SELECT Id,Price+Price AS Doubled FROM dbo.Items;")
            ],[new("dbo","AsRows",RoutineKind.TableFunction,null,[new(1,"@least",integer,false)],[new(0,"Id",integer,false),new(1,"Doubled",amount,false)],
                "CREATE FUNCTION dbo.AsRows(@least int) RETURNS TABLE AS RETURN SELECT Id,Price+Price AS Doubled FROM dbo.Items WHERE Id>=@least;",false,1,0){SourceObjectType="IF"}])],order);
        using var source=Publish(catalog,tables=>new Rows(tables,new Dictionary<string,object?[][]>{["Items"]=[[1,"a",1.5m],[2,"b",6m],[3,"c",7m],[4,"d",null]]}));
        Assert.DoesNotContain(source.Generated.Compatibility,static issue=>issue.Name is "AFirst" or "ZLast" or "AsRows");
        Assert.Empty(Refusals(source));
        await Both(source,async target=>{
            Assert.Equal("2\t12.0000\n3\t14.0000\n",await target.Run("COPY (SELECT * FROM dbo.\"AFirst\" ORDER BY 1) TO STDOUT;"));
            Assert.Equal("3\t14.0000\n4\t\\N\n",await target.Run("COPY (SELECT * FROM dbo.\"AsRows\"(3) ORDER BY 1) TO STDOUT;"));
        });
        // 表を外すと、その表を読む物も書き出せない。
        var failures=new List<ExportFailure>();
        Prepare(source.Catalog,new("","any"){ExcludedTables=["dbo.Items"]},source.Database,failures,default);
        output.WriteLine(string.Join("\n",failures));
        Assert.Contains(failures,static failure=>failure.Object=="dbo.ZLast");
    }
    /// <summary>文字の順で並べて先頭の1件を取る手続きは、断らずに書き出し、並び順の違いを知らせる。</summary>
    [PostgreSqlFact]public async Task FirstRowsByTextAreExportedWithANotice(){
        ColumnCatalog[] row=[new(0,"Id",integer,false),new(1,"Code",Text("nvarchar",10,false),false)];
        var items=new TableCatalog("Items",[Id(),new(1,"Code",Text("nvarchar",10,false),false)],new("PK_Items",[new("Id",false)]));
        var catalog=new DatabaseCatalog("Exported",[new("dbo",[items],[],[new("dbo","First",RoutineKind.StoredProcedure,null,[],row,
            "CREATE PROCEDURE dbo.First AS SELECT TOP (1) Id,Code FROM dbo.Items ORDER BY Code,Id",false,1,0){SourceObjectType="P"},
            new("dbo","ByCode",RoutineKind.StoredProcedure,null,[],[new(0,"Id",integer,false)],"CREATE PROCEDURE dbo.ByCode AS SELECT Id FROM dbo.Items ORDER BY Code DESC",false,1,0){SourceObjectType="P"}])],order);
        using var source=Publish(catalog,tables=>new Rows(tables,new Dictionary<string,object?[][]>{["Items"]=[[1,"b"],[2,"A"],[3,"c"]]}));
        Assert.Empty(Refusals(source));
        var notice=Assert.Single(Prepare(source.Catalog,new("","any"),source.Database,[],default).Differences,static item=>item.Code=="POSTGRESQL_TEXT_ORDER"&&item.Difference.Contains("dbo.Items.Code",StringComparison.Ordinal));
        Assert.Contains("dbo.Items.Code",notice.Difference,StringComparison.Ordinal);
        await Both(source,async target=>{
            Assert.Equal("2\tA\n",await target.Run("COPY (SELECT * FROM dbo.\"First\"()) TO STDOUT;"));
            // 結果に出さない文字の列で並べる。
            Assert.Equal("3\n1\n2\n",await target.Run("COPY (SELECT * FROM dbo.\"ByCode\"()) TO STDOUT;"));
        });
    }
    /// <summary>結果の表を2つ返す手続きと、行と戻り値を返す手続きは、カーソルを返す関数として書き出し、呼び方の違いを知らせる。</summary>
    [PostgreSqlFact]public async Task ProceduresWithSeveralResultsAreExportedAsCursors(){
        DatabaseType code=Text("nvarchar",10,false);
        var items=new TableCatalog("Items",[Id(),new(1,"Code",code,false)],new("PK_Items",[new("Id",false)]));
        RoutineCatalog Procedure(string name,ColumnCatalog[] columns,string sql)=>new("dbo",name,RoutineKind.StoredProcedure,null,[],columns,sql,false,1,0){SourceObjectType="P"};
        var catalog=new DatabaseCatalog("Exported",[new("dbo",[items],[],[
            Procedure("Two",[new(0,"Id",integer,false)],"CREATE PROCEDURE dbo.Two AS BEGIN SELECT Id FROM dbo.Items ORDER BY Id; SELECT Code FROM dbo.Items ORDER BY Id; END"),
            Procedure("Status",[new(0,"Id",integer,false)],"CREATE PROCEDURE dbo.Status AS BEGIN SELECT Id FROM dbo.Items ORDER BY Id; RETURN 3; END")])],order);
        using var source=Publish(catalog,tables=>new Rows(tables,new Dictionary<string,object?[][]>{["Items"]=[[1,"b"],[2,"A"]]}));
        Assert.Empty(Refusals(source));
        var notices=Prepare(source.Catalog,new("","any"),source.Database,[],default).Differences.Where(static item=>item.Code=="POSTGRESQL_PROCEDURE_CALL").ToDictionary(static item=>item.Name,static item=>item.Difference);
        foreach(var name in new[]{"Two","Status"}){Assert.Contains("FETCH ALL FROM",notices[name],StringComparison.Ordinal);}
        Assert.Contains("戻り値を持つ1行",notices["Status"],StringComparison.Ordinal);
        Assert.DoesNotContain("戻り値を持つ1行",notices["Two"],StringComparison.Ordinal);
        await Both(source,async target=>{
            foreach(var (name,expected) in new[]{("Two","1\n2\nb\nA\n"),("Status","1\n2\n3\n")}){
                Assert.Equal(expected,await target.Run("\\pset format unaligned\n\\pset tuples_only on\nBEGIN;\nSELECT format('FETCH ALL FROM %I',c::text) FROM dbo.\""+name+"\"() AS c \\gexec\nCOMMIT;"));
            }
        });
    }
    /// <summary>計算列から呼ぶ関数、変数を使う関数、行数や引数を先に決める手続き、手続きから呼ぶ手続き。</summary>
    [PostgreSqlFact]public async Task RoutinesKeepTheirAnswers(){
        DatabaseType code=Text("varchar",10),name=Text("nvarchar",20);
        var customers=new TableCatalog("Customers",[Id(),new(1,"Name",name,false),new(2,"Qty",integer with{IsNullable=true},false),
            new(3,"Number",code with{IsNullable=false},false,ComputedDefinition:"(isnull('AW'+[dbo].[LeadingZeros]([Id]),''))")],new("PK_Customers",[new("Id",false)]));
        RoutineCatalog Function(string routine,DatabaseType type,ParameterCatalog[] parameters,string sql)=>new("dbo",routine,RoutineKind.ScalarFunction,type,parameters,[],sql,false,0,1){SourceObjectType="FN"};
        RoutineCatalog Procedure(string routine,ParameterCatalog[] parameters,ColumnCatalog[] columns,string sql,bool writes=false)=>new("dbo",routine,RoutineKind.StoredProcedure,null,parameters,columns,sql,writes,columns.Length==0?0:1,0){SourceObjectType="P"};
        ColumnCatalog[] row=[new(0,"Name",name,false),new(1,"Qty",integer with{IsNullable=true},false)];
        var catalog=new DatabaseCatalog("Exported",[new("dbo",[customers],routines:[
            Function("LeadingZeros",Text("varchar",8),[new(1,"@Value",integer,false)],"""
                CREATE FUNCTION [dbo].[LeadingZeros](@Value int) RETURNS varchar(8) WITH SCHEMABINDING AS BEGIN
                    DECLARE @ReturnValue varchar(8);
                    SET @ReturnValue=CONVERT(varchar(8),@Value);
                    SET @ReturnValue=REPLICATE('0',8-DATALENGTH(@ReturnValue))+@ReturnValue;
                    RETURN (@ReturnValue);
                END;
                """),
            Function("Stock",integer with{IsNullable=true},[new(1,"@Id",integer,false)],"""
                CREATE FUNCTION [dbo].[Stock](@Id int) RETURNS int AS BEGIN
                    DECLARE @ret int;
                    SELECT @ret=SUM(c.[Qty]) FROM [dbo].[Customers] c WHERE c.[Id]>=@Id;
                    IF (@ret IS NULL) SET @ret=0;
                    RETURN @ret;
                END;
                """),
            Procedure("Top Two",[],row,"CREATE PROCEDURE [dbo].[Top Two] AS SET ROWCOUNT 2 SELECT [Name],[Qty] FROM [dbo].[Customers] ORDER BY [Qty] DESC"),
            Procedure("First",[new(1,"@Count",integer,false)],row,"CREATE PROCEDURE [dbo].[First] @Count int AS SELECT TOP (@Count) [Name],[Qty] FROM [dbo].[Customers] ORDER BY [Id]"),
            Procedure("ByYear",[new(1,"@Prefix",name,false),new(2,"@Year",Text("nvarchar",4),false)],[new(0,"Name",name,false),new(1,"Year",Text("nvarchar",4),false)],"""
                CREATE PROCEDURE [dbo].[ByYear] @Prefix nvarchar(20),@Year nvarchar(4)='1998' AS
                IF @Year!='1996' AND @Year!='1997' AND @Year!='1998' BEGIN SELECT @Year='1998' END
                SELECT Name=[Name],Year=@Year FROM [dbo].[Customers] WHERE [Name]=@Prefix ORDER BY [Id]
                """)])],order);
        using var source=Publish(catalog,tables=>new Rows(tables,new Dictionary<string,object?[][]>{["Customers"]=[[1,"a",3],[42,"b",null],[12345678,"c",7],[123456789,"d",5]]}));
        foreach(var routine in source.Generated.Routines){output.WriteLine(routine.SourceName+" "+(routine.IsStub?routine.CompilationDiagnostic:"ある"));}
        output.WriteLine(string.Join("\n",source.Generated.Compatibility));
        Assert.All(source.Generated.Routines,static routine=>Assert.False(routine.IsStub));
        output.WriteLine(string.Join("\n",Refusals(source)));
        Assert.Empty(Refusals(source));
        await Both(source,async target=>{
            Assert.Equal("1\tAW00000001\n42\tAW00000042\n12345678\tAW12345678\n123456789\tAW*\n".Replace("AW*","AW0000000*",StringComparison.Ordinal),await target.Run("COPY (SELECT \"Id\",\"Number\" FROM dbo.\"Customers\" ORDER BY 1) TO STDOUT;"));
            Assert.Equal("15\t12\t0\n",await target.Run("COPY (SELECT dbo.\"Stock\"(1),dbo.\"Stock\"(100),dbo.\"Stock\"(999999999)) TO STDOUT;"));
            Assert.Equal("c\t7\nd\t5\n",await target.Run("COPY (SELECT * FROM dbo.\"Top Two\"()) TO STDOUT;"));
            // TOP の数は引数。NULL と負の数は、SQL Server と同じくエラー。
            Assert.Equal("a\t3\nb\t\\N\n",await target.Run("COPY (SELECT * FROM dbo.\"First\"(2)) TO STDOUT;"));
            Assert.Equal("",await target.Run("COPY (SELECT * FROM dbo.\"First\"(0)) TO STDOUT;"));
            foreach(var count in new[]{"NULL","-1"}){Assert.Equal("2201W",await State(target,"SELECT * FROM dbo.\"First\"("+count+")"));}
            Assert.Equal("a\t1998\n",await target.Run("COPY (SELECT * FROM dbo.\"ByYear\"('a')) TO STDOUT;"));
            Assert.Equal("a\t1997\n",await target.Run("COPY (SELECT * FROM dbo.\"ByYear\"('a','1997')) TO STDOUT;"));
            Assert.Equal("b\t1998\n",await target.Run("COPY (SELECT * FROM dbo.\"ByYear\"('b','bad')) TO STDOUT;"));
            // NULL との比較は不明なので、NULL のまま読む。
            Assert.Equal("b\t\\N\n",await target.Run("COPY (SELECT * FROM dbo.\"ByYear\"('b',NULL)) TO STDOUT;"));
        });
    }
    /// <summary>再帰の問い合わせの手続き(見本の uspGetBillOfMaterials の形)。</summary>
    [PostgreSqlFact]public async Task RecursiveProceduresKeepTheirAnswers(){
        DatabaseType name=Text("nvarchar",50),amount=Kind("decimal",false,5,8,2),cost=Kind("money",false,8,19,4);
        var parts=new TableCatalog("Parts",[Id(),new(1,"Assembly",integer with{IsNullable=true},false),new(2,"Component",integer,false),new(3,"Quantity",amount,false)],new("PK_Parts",[new("Id",false)]));
        var products=new TableCatalog("Products",[Id(),new(1,"Name",name with{IsNullable=false},false),new(2,"Cost",cost,false)],new("PK_Products",[new("Id",false)]));
        ColumnCatalog[] row=[new(0,"Assembly",integer with{IsNullable=true},false),new(1,"Component",integer with{IsNullable=true},false),new(2,"Description",name,false),
            new(3,"Total",Kind("decimal",true,17,38,2),false),new(4,"Cost",cost with{IsNullable=true},false),new(5,"Level",integer with{IsNullable=true},false)];
        var catalog=new DatabaseCatalog("Exported",[new("dbo",[parts,products],routines:[new("dbo","Materials",RoutineKind.StoredProcedure,null,[new(1,"@Start",integer,false)],row,"""
            CREATE PROCEDURE [dbo].[Materials] @Start int AS
            BEGIN
                SET NOCOUNT ON;
                WITH [Cte]([Assembly],[Component],[Description],[Quantity],[Cost],[Level]) AS (
                    SELECT b.[Assembly],b.[Component],p.[Name],b.[Quantity],p.[Cost],0 FROM [dbo].[Parts] b INNER JOIN [dbo].[Products] p ON b.[Component]=p.[Id]
                    WHERE b.[Assembly]=@Start
                    UNION ALL
                    SELECT b.[Assembly],b.[Component],p.[Name],b.[Quantity],p.[Cost],[Level]+1 FROM [Cte] c INNER JOIN [dbo].[Parts] b ON b.[Assembly]=c.[Component]
                    INNER JOIN [dbo].[Products] p ON b.[Component]=p.[Id]
                )
                SELECT c.[Assembly],c.[Component],c.[Description],SUM(c.[Quantity]) AS [Total],c.[Cost],c.[Level] FROM [Cte] c
                GROUP BY c.[Component],c.[Description],c.[Assembly],c.[Level],c.[Cost]
                ORDER BY c.[Level],c.[Assembly],c.[Component]
                OPTION (MAXRECURSION 5)
            END;
            """,false,1,0){SourceObjectType="P "}])],order);
        // 2 は 1 と 3 の両方から使う。7 から先は、5段で終わる列と、6段まである列。20 は自分を部品に持つ。
        object?[][] tree=[[1,null,1,1m],[2,1,2,2m],[3,1,3,1.5m],[4,3,2,1m],[5,2,4,3m],[6,2,4,0.25m],
            ..Enumerable.Range(0,6).Select(static step=>new object?[]{10+step,7+step,8+step,1m}),..Enumerable.Range(0,7).Select(static step=>new object?[]{30+step,30+step,31+step,1m}),[50,20,20,1m]];
        using var source=Publish(catalog,tables=>new Rows(tables,new Dictionary<string,object?[][]>{["Parts"]=tree,
            ["Products"]=[..Enumerable.Range(1,40).Select(static id=>new object?[]{id,"p"+id,id/4m})]}));
        foreach(var routine in source.Generated.Routines){output.WriteLine(routine.SourceName+" "+(routine.IsStub?routine.CompilationDiagnostic:"ある"));}
        output.WriteLine(string.Join("\n",Refusals(source)));
        Assert.All(source.Generated.Routines,static routine=>Assert.False(routine.IsStub));
        Assert.Empty(Refusals(source));
        await Both(source,async target=>{
            Task<string> Run(int start)=>target.Run("COPY (SELECT * FROM dbo.\"Materials\"("+start.ToString(CultureInfo.InvariantCulture)+")) TO STDOUT;");
            Assert.Equal("1\t2\tp2\t2.00\t0.5000\t0\n1\t3\tp3\t1.50\t0.7500\t0\n2\t4\tp4\t3.25\t1.0000\t1\n3\t2\tp2\t1.00\t0.5000\t1\n2\t4\tp4\t3.25\t1.0000\t2\n",await Run(1));
            Assert.Equal("",await Run(999));
            Assert.Equal(6,(await Run(7)).Split('\n').Length-1);
            foreach(var start in new[]{30,20}){
                var error=await Assert.ThrowsAsync<PostgreSqlException>(()=>Run(start));
                Assert.Contains("The maximum recursion 5 has been exhausted before statement completion.",error.Message,StringComparison.Ordinal);
                Assert.Contains("Number 530",error.Message,StringComparison.Ordinal);
            }
        });
    }
    /// <summary>文を続けて書く手続きの中の再帰、カーソル、手続きの中だけの表。</summary>
    [PostgreSqlFact]public async Task StatementsWithRecursionKeepTheirAnswers(){
        ColumnCatalog Number(int ordinal,string name)=>new(ordinal,name,integer,false);
        TableCatalog Of(string name,params ColumnCatalog[] columns)=>new(name,columns,new("PK_"+name,[new(columns[0].Name,false)]));
        var tables=new[]{Of("Parts",Number(0,"Id"),Number(1,"Assembly"),Number(2,"Component")),Of("Found",Number(0,"Component"),Number(1,"Level")),
            Of("Marks",Id())};
        RoutineCatalog Procedure(string name,ParameterCatalog[] parameters,ColumnCatalog[] columns,string body,bool writes)=>
            new("dbo",name,RoutineKind.StoredProcedure,null,parameters,columns,"CREATE PROCEDURE [dbo].["+name+"] "+string.Join(",",parameters.Select(static parameter=>parameter.Name+" int"))+" AS BEGIN SET NOCOUNT ON; "+body+" END",writes,columns.Length==0?0:1,0){SourceObjectType="P "};
        ParameterCatalog[] start=[new(1,"@Start",integer,false)];
        const string cte="""
            WITH [Cte]([Component],[Level]) AS (
                SELECT b.[Component],0 FROM [dbo].[Parts] b WHERE b.[Assembly]=@Start
                UNION ALL SELECT b.[Component],[Level]+1 FROM [Cte] c INNER JOIN [dbo].[Parts] b ON b.[Assembly]=c.[Component])
            """;
        var catalog=new DatabaseCatalog("Exported",[new("dbo",tables,routines:[
            Procedure("Collect",start,[],cte+" INSERT INTO [dbo].[Found]([Component],[Level]) SELECT [Component],[Level] FROM [Cte] OPTION (MAXRECURSION 3);",true),
            Procedure("Deepest",start,[Number(0,"Deepest")],"DECLARE @n int; SET @n=-1; "+cte+" SELECT @n=MAX([Level]) FROM [Cte] OPTION (MAXRECURSION 3); SELECT @n AS [Deepest];",false),
            // 1行ごとに書き込む。読んでいる間に足した行は、読まない。
            Procedure("Walk",start,[],"DECLARE @id int; DECLARE c CURSOR LOCAL STATIC FOR SELECT [Id] FROM [dbo].[Marks] ORDER BY [Id]; BEGIN TRANSACTION; OPEN c; FETCH NEXT FROM c INTO @id; WHILE @@FETCH_STATUS=0 BEGIN INSERT INTO [dbo].[Marks]([Id]) VALUES(@id+@Start); FETCH NEXT FROM c INTO @id; END; CLOSE c; DEALLOCATE c; COMMIT TRANSACTION;",true),
            // 表変数を読むカーソルが開いたまま、途中で終わる。
            Procedure("Stop",start,[],"DECLARE @id int; DECLARE @t TABLE([Id] int NOT NULL PRIMARY KEY); INSERT INTO @t([Id]) SELECT [Component] FROM [dbo].[Parts]; DECLARE c CURSOR LOCAL STATIC FOR SELECT [Id] FROM @t ORDER BY [Id]; OPEN c; FETCH NEXT FROM c INTO @id; WHILE @@FETCH_STATUS=0 BEGIN IF @id>@Start BEGIN INSERT INTO [dbo].[Marks]([Id]) VALUES(@id); RETURN; END; FETCH NEXT FROM c INTO @id; END; CLOSE c; DEALLOCATE c;",true),
            // 呼び出した先も、手続きの中だけの表を使う。
            Procedure("Inner",start,[],"CREATE TABLE #u([Id] int NOT NULL PRIMARY KEY); INSERT INTO #u([Id]) VALUES(@Start); INSERT INTO [dbo].[Found]([Component],[Level]) SELECT [Id],100/[Id] FROM #u;",true),
            Procedure("Keep",start,[Number(0,"Id")],"CREATE TABLE #t([Id] int NOT NULL PRIMARY KEY); INSERT INTO #t([Id]) SELECT [Component] FROM [dbo].[Parts]; DELETE FROM #t WHERE [Id]>@Start; EXEC [dbo].[Inner] @Start; SELECT [Id] FROM #t;",true)])],order);
        using var source=Publish(catalog,made=>new Rows(made,new Dictionary<string,object?[][]>{["Parts"]=[[1,1,2],[2,2,3],[3,3,4],[4,10,11],[5,11,12],[6,12,13],[7,13,14],[8,14,15]],["Found"]=[],["Marks"]=[[1],[2]]}));
        foreach(var routine in source.Generated.Routines){output.WriteLine(routine.SourceName+" "+(routine.IsStub?routine.CompilationDiagnostic:"ある"));}
        var refusals=Refusals(source);
        output.WriteLine(string.Join("\n",refusals));
        Assert.All(source.Generated.Routines,static routine=>Assert.False(routine.IsStub));
        // 取り込めなかった手続きは、生成した一覧に出ない。
        output.WriteLine(string.Join("\n",source.Generated.Compatibility.Where(static issue=>issue.Kind==CompatibilityObjectKind.StoredProcedure)));
        Assert.Equal(6,source.Generated.Routines.Count);
        Assert.Empty(refusals);
        await Both(source,async target=>{
            await target.Run("CALL dbo.\"Collect\"(1);");
            Assert.Equal("2\t0\n3\t1\n4\t2\n",await target.Run("COPY (SELECT * FROM dbo.\"Found\" ORDER BY 1) TO STDOUT;"));
            Assert.Equal("2\n",await target.Run("COPY (SELECT * FROM dbo.\"Deepest\"(1)) TO STDOUT;"));
            // 行が無くても、MAX は NULL の1行を返す。
            Assert.Equal("\\N\n",await target.Run("COPY (SELECT * FROM dbo.\"Deepest\"(99)) TO STDOUT;"));
            // 10 からは5段。上限を超えたら、途中の行も残らない。
            Assert.Contains("maximum recursion 3",(await Assert.ThrowsAsync<PostgreSqlException>(()=>target.Run("CALL dbo.\"Collect\"(10);"))).Message,StringComparison.Ordinal);
            Assert.Equal("3\n",await target.Run("COPY (SELECT count(*) FROM dbo.\"Found\") TO STDOUT;"));
            const string marks="COPY (SELECT string_agg(\"Id\"::text,',' ORDER BY \"Id\") FROM dbo.\"Marks\") TO STDOUT;";
            Assert.Equal("1,2,21,22\n",await target.Run("CALL dbo.\"Walk\"(20);"+marks));
            // 同じ接続の、続けての呼び出しでも、前の表は残っていない。
            Assert.Equal("1,2,4,14,21,22\n",await target.Run("BEGIN;CALL dbo.\"Stop\"(3);CALL dbo.\"Stop\"(13);COMMIT;"+marks));
            Assert.Equal("2\n3\n2\n",await target.Run("DELETE FROM dbo.\"Found\";BEGIN;COPY (SELECT * FROM dbo.\"Keep\"(3) ORDER BY 1) TO STDOUT;COPY (SELECT * FROM dbo.\"Keep\"(2)) TO STDOUT;COMMIT;"));
            // 呼び出した先で失敗しても、次の呼び出しは動く。
            Assert.Equal("0 1\n",await target.Run("DELETE FROM dbo.\"Found\";DO $$ BEGIN PERFORM * FROM dbo.\"Keep\"(0); EXCEPTION WHEN division_by_zero THEN PERFORM * FROM dbo.\"Keep\"(2); END $$;COPY (SELECT concat((SELECT count(*) FROM pg_class WHERE relpersistence='t'),' ',(SELECT count(*) FROM dbo.\"Found\" WHERE \"Component\"=2 AND \"Level\"=50))) TO STDOUT;"));
        });
    }
    /// <summary>JSON から値を取り出す計算列と、JSON の形を確かめる CHECK(見本の Sales.Invoices の形)。</summary>
    [PostgreSqlFact]public async Task JsonColumnsKeepTheirAnswers(){
        var text=Text("nvarchar",20) with{MaximumLength=null};
        var table=new TableCatalog("Invoices",[Id(),new(1,"Data",text,false),
            new(2,"By",Text("nvarchar",4000),false,ComputedDefinition:"(json_value([Data],N'$.ReceivedBy'))"),
            new(3,"At",Kind("datetime2",true,8,27,7),false,ComputedDefinition:"(TRY_CONVERT([datetime2](7),json_value([Data],N'$.DeliveredWhen'),(126)))"),
            new(4,"Events",text,false,ComputedDefinition:"(json_query([Data],N'$.Events'))")],
            new("PK_Invoices",[new("Id",false)]),checkConstraints:[new("CK_Json","([Data] IS NULL OR isjson([Data])<>(0))",false)]);
        using var source=Publish(Catalog(table),tables=>new Rows(tables,new Dictionary<string,object?[][]>{["Invoices"]=[
            [1,null],[2,"{}"],[3,"[1]"],
            [4,"""{"Events": [{"Event":"Ready", "EventTime":"2013-01-01T12:00:00"} ],"DeliveredWhen":"2013-01-02T07:05:00","ReceivedBy":"Aakriti \u0042"}"""],
            [5,"""{"DeliveredWhen":"いつか","ReceivedBy":[],"Events":1,"Events":[2]}"""],
            [6,"""{"DeliveredWhen":"2013-01-02T07:05:00.123456","ReceivedBy":12.50,"Events":{ }}"""]]}));
        output.WriteLine(string.Join("\n",source.Generated.Compatibility));
        output.WriteLine(string.Join("\n",Refusals(source)));
        Assert.Empty(Refusals(source));
        await Both(source,async target=>{
            Assert.Equal("1\t\\N\t\\N\t\\N\n2\t\\N\t\\N\t\\N\n3\t\\N\t\\N\t\\N\n4\tAakriti B\t2013-01-02 07:05:00\t[{\"Event\":\"Ready\", \"EventTime\":\"2013-01-01T12:00:00\"} ]\n"
                +"5\t\\N\t\\N\t\\N\n6\t12.50\t2013-01-02 07:05:00.123456\t{ }\n",await target.Run("COPY (SELECT \"Id\",\"By\",\"At\",\"Events\" FROM dbo.\"Invoices\" ORDER BY 1) TO STDOUT;"));
            // 計算列が CHECK より先に計算されるので、エラーは JSON の形のエラーになる。
            foreach(var broken in new[]{"{","1","","{\"a\":1}}"}){
                Assert.Equal("22032",await State(target,"INSERT INTO dbo.\"Invoices\"(\"Id\",\"Data\") VALUES(9,'"+broken+"')"));
            }
            Assert.Equal("4\n",await target.Run("COPY (SELECT sum(seamless.is_json(value)) FROM (VALUES('{}'),(' [1] '),('1'),('{'),(NULL),('{\"a\":{}}'),('[[]]')) AS item(value)) TO STDOUT;"));
        });
    }
    [Fact]public void DefinitionsUsedByOthersComeFirst(){
        ExportSourceDefinition Of(string name,string sql)=>new("a.b",name,sql);
        var sorted=SqlObjectOrder.Sort([Of("one","""SELECT '"a.b"."four"' FROM "a.b"."th""ree" """),Of("two","SELECT 1"),Of("th\"ree","""SELECT "a.b"."two".*,"x"."four" """),Of("four","""SELECT "a.b"."four"() """)]);
        Assert.Equal(["two","th\"ree","one","four"],sorted.Select(static item=>item.Name));
        Assert.Throws<InvalidDataException>(()=>SqlObjectOrder.Sort([Of("one","""SELECT "a.b"."two" """),Of("two","""SELECT "a.b"."one" """)]));
    }

    /// <summary>見本の DB の定義を、行の無い形で書き出す。作れない物は、理由を付けて外す。</summary>
    [PostgreSqlFact]public async Task TheSampleDatabaseIsCreatedWithoutTheRefusedObjects(){
        // 見本は古い形の C# で、外部キーの列が読めない。名前(FK_子_親_列)から補い、今の取り込みと同じ道で作り直す。
        // 顧客の番号の計算列は、見本に入っていない関数を使うので、普通の列にする。
        var sample=SeamlessCatalogReader.Read(typeof(AdventureWorks2017.DatabaseContainer)).Catalog;
        sample=sample with{DefaultCollation=order,Schemas=[..sample.Schemas.Select(schema=>schema with{Tables=[..schema.Tables.Select(table=>table with{ForeignKeys=[..table.ForeignKeys.Select(key=>key with{Columns=Pairs(table,key)})],Columns=[..table.Columns.Select(column=>column.ComputedDefinition?.Contains("ufn",StringComparison.OrdinalIgnoreCase)==true?column with{ComputedDefinition=null}:column)]})]})]};
        using var source=Publish(sample,null,managed:true);
        var (database,catalog)=(source.Database,source.Catalog);
        var (tables,others)=(new global::System.Collections.Generic.HashSet<string>(),new global::System.Collections.Generic.HashSet<string>());
        await using var target=PostgreSqlServer.Open(NewName());
        var options=To(target.Name) with{SchemaOnly=true,ExcludedTables=tables,ExcludedViews=others};
        while(true){
            var failures=new List<ExportFailure>();
            var plan=(PostgreSqlExportPlan)Prepare(catalog,options,database,failures,default);
            if(failures.Count==0){
                output.WriteLine($"表 {plan.Tables.Count} 違い {string.Join(" ",plan.Differences.GroupBy(static item=>item.Code).Select(static group=>group.Key+"="+group.Count()))}");
                break;
            }
            foreach(var failure in failures){
                output.WriteLine(failure.Object+" — "+failure.Reason);
                Assert.True((catalog.Tables.Any(table=>table.Schema+"."+table.Name==failure.Object)?tables:others).Add(failure.Object!),failure.ToString());
            }
        }
        await ExportAsync(database,catalog,options,null,null,default);
        // hierarchyid、geography の列、本文の無いトリガーのある表だけを外す。
        Assert.Equal(["HumanResources.Employee","Person.Address","Person.Person","Production.Document","Production.ProductDocument",
            "Production.WorkOrder","Purchasing.PurchaseOrderDetail","Purchasing.PurchaseOrderHeader","Purchasing.Vendor","Sales.SalesOrderDetail","Sales.SalesOrderHeader"],tables.Order(StringComparer.Ordinal));
        var kept=sample.Schemas.SelectMany(schema=>schema.Tables.Where(table=>!tables.Contains(schema.Name+"."+table.Name))).ToArray();
        Assert.Equal(60,kept.Length);
        const string counts="COPY (SELECT count(*) FILTER(WHERE contype='p'),count(*) FILTER(WHERE contype='f'),count(*) FILTER(WHERE contype='c'),(SELECT count(*) FROM pg_attribute WHERE attidentity<>'') FROM pg_constraint WHERE conrelid>=16384) TO STDOUT;";
        Assert.Equal(string.Join("\t",kept.Length,kept.Sum(table=>table.ForeignKeys.Count(key=>!tables.Contains(key.ReferencedSchema+"."+key.ReferencedTable))),
            kept.Sum(static table=>table.CheckConstraints.Count+table.Columns.Count(static column=>column.IsIdentity&&column.Type.Kind==DatabaseTypeKind.Byte)),kept.Sum(static table=>table.Columns.Count(static column=>column.IsIdentity)))+"\n",await target.Run(counts));

        (string Column,string ReferencedColumn)[] Pairs(TableCatalog table,ForeignKeyCatalog key){
            var parents=sample.Schemas.Single(schema=>schema.Name==key.ReferencedSchema).Tables.Single(item=>item.Name==key.ReferencedTable).PrimaryKey!.Columns;
            var rest=key.Name[$"FK_{table.Name}_{key.ReferencedTable}_".Length..];
            var children=new List<string>();
            while(rest.Length>0){
                children.Add(table.Columns.Select(static column=>column.Name).Where(name=>rest.StartsWith(name,StringComparison.Ordinal)).MaxBy(static name=>name.Length)??throw new InvalidDataException(key.Name));
                rest=rest[children[^1].Length..];
            }
            return [..children.Zip(parents,static (child,parent)=>(child,parent.Name))];
        }
    }

    // ---- 断る形 ----
    [Fact]public void ShapesWithoutTheSameBehaviourAreRefused(){
        static TableCatalog Table(string name,ColumnCatalog column)=>new(name,[Id(),column],new("PK_"+name,[new("Id",false)]));
        (string Reason,TableCatalog Table)[] cases=[
            ("datetimeoffset",Table("Zoned",new(1,"V",Kind("datetimeoffset",true,10,34,7),false))),
            ("hierarchyid",Table("Tree",new(1,"V",new(DatabaseTypeKind.Binary,true,892,SqlTypeName:"hierarchyid"),false))),
            ("整数の型でない",Table("Wide",new(1,"V",Kind("decimal",false,17,38,0),true){IdentitySeed=1,IdentityIncrement=1})),
            ("初めから持つ列",Table("Hidden",new(1,"ctid",integer,false))),
            ("バイト列",new TableCatalog("Bytes",[Id(),new(1,"V",new(DatabaseTypeKind.Binary,false,8,SqlTypeName:"varbinary"),false)],new("PK_Bytes",[new("V",false)]))),
            ("重なる行を黙って捨てる",Table("Ignored",new(1,"V",integer,false)) with{AdditionalIndexes=[new("UX",null,new(SqlAdditionalIndexKind.Nonclustered,true,[new("V",false)],[],new(0,false,true,true,true)))]}),
            ("計算列にできません",Table("Clock",new(1,"V",Kind("datetime",false),false,ComputedDefinition:"(getdate())"))),
            // 参照先が消えたとき、外した既定値の代わりに NULL が入ってしまう。
            ("列 V の既定値を書き出せません",Table("Fallback",new(1,"V",integer with{IsNullable=true},false,"(user_name())")) with{ForeignKeys=[new("FK_Fallback","dbo","Fine",[("V","Id")],"SET_DEFAULT","NO_ACTION")]})];
        var catalog=Catalog([..cases.Select(static item=>item.Table),new("Fine",[Id()],new("PK_Fine",[new("Id",false)]))]);
        var failures=new List<ExportFailure>();
        // C# にせずに、表の文だけを書く。
        var script=new PostgreSqlSchemaScript(Bound(catalog),[],failures);
        foreach(var failure in failures){output.WriteLine(failure.ToString());}
        foreach(var (reason,table) in cases){Assert.Contains(failures,failure=>failure.Object=="dbo."+table.Name&&failure.Reason.Contains(reason,StringComparison.Ordinal));}
        Assert.Equal(cases.Length,failures.Count);
        Assert.Equal(["dbo.Fine"],script.BeforeRows.Where(static item=>item.Sql.StartsWith("CREATE TABLE",StringComparison.Ordinal)).Select(static item=>item.Name));

        failures.Clear();
        _=new PostgreSqlSchemaScript(new("Names",[new("seamless",[]),new("pg_mine",[]),new("dbo",[])],order),[],failures);
        Assert.Equal(2,failures.Count);
    }
    // 計算列の式を、公開した C# から読んだ形にする。
    private static DatabaseCatalog Bound(DatabaseCatalog catalog)=>catalog with{Schemas=[..catalog.Schemas.Select(static schema=>schema with{Tables=[..schema.Tables.Select(static table=>table with{
        Columns=[..table.Columns.Select(static column=>column with{ComputedExpression=column.ComputedDefinition is{} text?SqlServerConstraintExpression.ParseComputed(text):null})]})]})]};
    [Fact]public void LongAndRepeatedNamesStayDistinct(){
        var shared=new string('あ',30);
        TableCatalog Table(string name)=>new(name,[Id(),new(1,"V",integer,false)],new("PK_"+shared,[new("Id",false)])){SecondaryIndexes=[new(shared+"1","V"),new(shared+"2","V"),new("B","V")]};
        var failures=new List<ExportFailure>();
        var script=new PostgreSqlSchemaScript(Catalog(Table("A"),Table("B")),[],failures);
        Assert.Empty(failures);
        var names=script.AfterRows(false).Select(static item=>Regex.Match(item.Sql,"(?:INDEX|CONSTRAINT) \"([^\"]+)\"").Groups[1].Value).ToArray();
        Assert.Equal(8,names.Distinct().Count());
        Assert.All(names,static name=>Assert.InRange(global::System.Text.Encoding.UTF8.GetByteCount(name),1,63));
        // 表と同じ名前の索引も、作れない。
        Assert.DoesNotContain("B",names);
        Assert.Equal(8,script.Differences.Count(static item=>item.Code=="POSTGRESQL_NAME"));
        output.WriteLine(string.Join("\n",names));
    }
    /// <summary>xml は、入れた文字のまま戻る。宣言と、先頭の改行だけは、PostgreSQL が読むときに落とす。</summary>
    [PostgreSqlFact]public async Task XmlKeepsEveryCharacter(){
        var xml=new DatabaseType(DatabaseTypeKind.Xml,true,SqlTypeName:"xml");
        var typed=xml with{XmlSchemaCollectionSchema="dbo",XmlSchemaCollectionName="ItemsXml"};
        const string xsd="<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"item\" type=\"xs:int\"/></xs:schema>";
        string?[] values=["<a b=\"1\"/>","<a></a>","","<a/><b/>","  <a> x </a> ","<a>\r\n\t</a>","\r<a/>","<a>&#x0D;&amp;&lt;&#x1F600;</a>","<a b='q\"&quot;'/>","<?pi x?><!--c--><a/>","<a xmlns=\"urn:x\" xmlns:p=\"urn:y\"><p:b p:c=\"1\"/></a>",
            "<a>日本😀\\n\\.</a>","<a><![CDATA[ x\t<]]></a>","<a>"+new string('x',900)+"</a>",string.Concat(Enumerable.Repeat("<a>",200))+string.Concat(Enumerable.Repeat("</a>",200)),null];
        var catalog=Catalog(new TableCatalog("Items",[Id(),new(1,"V",xml,false),new(2,"D",typed with{IsXmlDocument=true},false),new(3,"C",typed,false)],new("PK_Items",[new("Id",false)])){
            AdditionalIndexes=[new("PXML_Items",null,new(SqlAdditionalIndexKind.Xml,false,[],[],new(0,false,false,true,true),"V"))]}) with{XmlSchemaCollections=[new("dbo","ItemsXml",xsd)]};
        ViewCatalog View(string name,string select,DatabaseType type)=>new(name,[Id(),new(1,"R",type,false)],null,"CREATE VIEW dbo."+name+" AS "+select);
        catalog=catalog with{Schemas=[new("dbo",catalog.Schemas[0].Tables,[View("Plain","SELECT Id,V AS R FROM dbo.Items WHERE V IS NOT NULL",xml),View("AsText","SELECT Id,CONVERT(nvarchar(max),V) AS R FROM dbo.Items",Text("nvarchar",-1))])]};
        using var source=Publish(catalog,tables=>new Rows(tables,new Dictionary<string,object?[][]>{["Items"]=[..values.Select((value,index)=>new object?[]{index,value,index==0?"<item>5</item>":null,index==0?"<item>6</item><item>7</item>":null})]}),managed:true,keepRows:true);
        Assert.Empty(Refusals(source));
        var plan=Prepare(source.Catalog,new("","any"),source.Database,[],default);
        Assert.Equal(["POSTGRESQL_XML_SCHEMA","POSTGRESQL_XML_SCHEMA","POSTGRESQL_XML_INDEX"],plan.Differences.Select(static item=>item.Code));
        await Both(source,async target=>{
            // 文字に直すビューも、共通の C# の読み取りでは列そのものになる。文字は同じ。
            foreach(var view in new[]{"Plain","AsText"}){
                Assert.Equal("15\n",await target.Run($"COPY (SELECT count(*) FROM dbo.\"{view}\" p JOIN dbo.\"Items\" i USING(\"Id\") WHERE p.\"R\"::text=i.\"V\"::text) TO STDOUT;"));
            }
            // 読む側が受け取る文字と、そのまま比べる。
            await using var connection=target.Connect();
            await connection.OpenAsync();
            await using(var command=connection.CreateCommand()){
                command.CommandText="SELECT \"V\" FROM dbo.\"Items\" ORDER BY \"Id\"";
                await using var reader=await command.ExecuteReaderAsync();
                foreach(var value in values){
                    Assert.True(await reader.ReadAsync());
                    Assert.Equal(value,reader.IsDBNull(0)?null:reader.GetString(0));
                }
                Assert.False(await reader.ReadAsync());
            }
            Assert.Equal("<item>5</item>\t<item>6</item><item>7</item>\n",await target.Run("COPY (SELECT \"D\",\"C\" FROM dbo.\"Items\" WHERE \"Id\"=0) TO STDOUT;"));
            Assert.Equal("23514",await State(target,"INSERT INTO dbo.\"Items\"(\"Id\",\"D\") VALUES(100,'<item>1</item><item>2</item>');"));
            Assert.Equal("2200N",await State(target,"INSERT INTO dbo.\"Items\"(\"Id\",\"V\") VALUES(100,'<a>');"));
            // もう1度取り込んでも、同じ値になる。
            var back=await PostgreSqlCatalogReader.ReadAsync((sql,_)=>target.ReadText(sql));
            using var again=Publish(back,tables=>new PostgreSqlImportSource(target.Connect(),tables,false,default),managed:true);
            Assert.Empty(Refusals(again));
            await using var last=PostgreSqlServer.Open(NewName());
            await ExportAsync(again.Database,again.Catalog,To(last.Name),null,null,default);
            const string all="COPY (SELECT * FROM dbo.\"Items\" ORDER BY \"Id\") TO STDOUT;";
            Assert.Equal(await target.Run(all),await last.Run(all));
        });
        // 重複を除く処理が要る形は、xml を比べられないので断る。鍵で重ならないと分かるビューには、その処理が要らない。
        var once=new ViewCatalog("Once",[new(0,"R",Text("nvarchar",-1),false)],null,"CREATE VIEW dbo.Once AS SELECT DISTINCT CONVERT(nvarchar(max),V) AS R FROM dbo.Items");
        using(var distinct=Publish(catalog with{Schemas=[new("dbo",catalog.Schemas[0].Tables,[..catalog.Schemas[0].Views,once])]},null,managed:true)){
            var refusal=Assert.Single(Refusals(distinct));
            Assert.Equal("dbo.Once",refusal.Object);
            Assert.Contains("xml は、値を比べられないため",refusal.Reason,StringComparison.Ordinal);
        }
        foreach(var changed in new[]{"<?xml version=\"1.0\"?><a/>","\n<a/>"}){
            using var refused=Publish(Catalog(new TableCatalog("Items",[Id(),new(1,"V",xml,false)],new("PK_Items",[new("Id",false)]))),tables=>new Rows(tables,new Dictionary<string,object?[][]>{["Items"]=[[1,changed]]}),managed:true);
            Assert.Contains("先頭を落とします",Assert.Single(Refusals(refused)).Reason,StringComparison.Ordinal);
        }
        // PostgreSQL には入るが、SeamlessDB の xml には入らない値は、取り込みを止める。
        await using var origin=await PostgreSqlServer.CreateAsync([],[("all",["CREATE SCHEMA app;CREATE TABLE app.odd(id integer PRIMARY KEY,v xml);INSERT INTO app.odd VALUES(1,'<!DOCTYPE a [<!ENTITY e \"x\">]><a>&e;</a>');"])]);
        Assert.Empty(origin.Failures);
        var odd=await PostgreSqlCatalogReader.ReadAsync((sql,_)=>origin.ReadText(sql));
        Assert.Equal("odd",Assert.Single(odd.Schemas.SelectMany(static schema=>schema.Tables)).Name);
        Assert.Contains("DTD",Assert.ThrowsAny<Exception>(()=>Publish(odd,tables=>new PostgreSqlImportSource(origin.Connect(),tables,false,default),managed:true)).GetBaseException().Message,StringComparison.Ordinal);
    }
    [Fact]public void TriggersWithoutTheSameBehaviourAreRefused(){
        const string insert="INSERT INTO [dbo].[Log]([Id],[Note]) SELECT inserted.[Id],inserted.[Code] FROM inserted; ";
        const string dated="INSERT INTO [dbo].[Dated]([Id],[Lost]) SELECT inserted.[Id],inserted.[Code] FROM inserted; ";
        (string Reason,string Body)[] cases=[
            ("",insert+dated),
            ("既定値を書き出せなかった列を省く",dated.Replace(",[Lost]","",StringComparison.Ordinal).Replace(",inserted.[Code]","",StringComparison.Ordinal)),
            ("一意の列",$"UPDATE [dbo].[Log] SET [Id]=[dbo].[Log].[Id]+1 WHERE [dbo].[Log].[Id] IN (SELECT inserted.[Id] FROM inserted); "),
            ("どの行の値になるか","UPDATE [dbo].[Log] SET [Note]=inserted.[Code] FROM inserted WHERE inserted.[Amount]=[dbo].[Log].[Id]; "),
            ("書き込めない列",insert.Replace("[Id],[Note]) SELECT inserted.[Id]","[Twice],[Note]) SELECT inserted.[Id]",StringComparison.Ordinal)),
            ("を、書き出しません",insert.Replace("[Log]","[Elsewhere]",StringComparison.Ordinal)),
            ("計算列が更新されたか","IF UPDATE([Twice]) BEGIN "+insert+"END; "),
            ("同じ型の数",insert.TrimEnd(' ',';')+" WHERE inserted.[Code] IN (SELECT deleted.[Code] FROM deleted); "),
            ("N の付いていない",insert.Replace("inserted.[Code]","'日'",StringComparison.Ordinal))];
        ColumnCatalog twice=new(3,"Twice",integer with{IsNullable=true},false,ComputedDefinition:"([Id]*[Id])");
        var tables=cases.Select((item,index)=>{
            var sql=$"CREATE TRIGGER [dbo].[T{index}] ON [dbo].[Source{index}] AFTER UPDATE AS BEGIN {item.Body}END";
            return new TableCatalog("Source"+index,[Id(),new(1,"Code",Text("nvarchar",10),false),new(2,"Amount",integer,false),twice],new("PK_Source"+index,[new("Id",false)])){
                Triggers=[new("T"+index,sql,false,false){Program=Seamless.Database.SqlServer.SqlServerTriggerProgram.Parse("dbo","Source"+index,"T"+index,false,sql)??throw new InvalidDataException(item.Reason)}]};
        }).ToArray();
        var log=new TableCatalog("Log",[Id(),new(1,"Note",Text("nvarchar",10),false),new(2,"Extra",integer with{IsNullable=true},false),twice],new("PK_Log",[new("Id",false)]));
        // N の付いていない日本語の定数は、文字コードによって値が変わる。
        var lost=new TableCatalog("Dated",[Id(),new(1,"Lost",Text("nvarchar",10),false,"('日')"){DefaultExpression=SqlServerConstraintExpression.Parse("('日')",check:false)}],new("PK_Dated",[new("Id",false)]));
        var off=new TableCatalog("Off",[Id()],new("PK_Off",[new("Id",false)])){Triggers=[new("TOff","CREATE TRIGGER [dbo].[TOff] ON [dbo].[Off] AFTER UPDATE AS SELECT 1",false,true)]};
        var catalog=Catalog([..tables,log,lost,off]);
        var failures=new List<ExportFailure>();
        var script=new PostgreSqlSchemaScript(Bound(catalog),[],failures);
        foreach(var failure in failures){output.WriteLine(failure.ToString());}
        for(var index=1;index<cases.Length;index++){Assert.Contains(cases[index].Reason,Assert.Single(failures,failure=>failure.Object=="dbo.Source"+index).Reason,StringComparison.Ordinal);}
        Assert.Equal(cases.Length-1,failures.Count);
        Assert.Equal(["dbo.Source0","dbo.Source0"],script.AfterRows(true).Where(static item=>item.Sql.Contains("TRIGGER",StringComparison.Ordinal)||item.Sql.Contains("FUNCTION",StringComparison.Ordinal)).Select(static item=>item.Name));
        Assert.Contains(script.Differences,static item=>item is{Name:"Off",Code:"POSTGRESQL_DISABLED_TRIGGER"});
    }
    [Fact]public void ValuesWithoutTheSameValueAreRefused(){
        (object Value,string Type,string? Reason,string Text)[] cases=[
            (new DateTime(1),"datetime2(7)","7桁目",""),(new DateTime(10),"datetime2(7)",null,"0001-01-01 00:00:00.000001"),(new TimeSpan(1),"time(7)","7桁目",""),(DateTime.MaxValue,"datetime2(7)","7桁目",""),
            (new DateTime(9999,12,31,23,59,59,997),"datetime",null,"9999-12-31 23:59:59.997"),(-0f,"real",null,"-0"),(0.1,"float",null,"0.1"),(double.MaxValue,"float",null,"1.7976931348623157E+308"),
            (1.25m,"decimal(5,1)","1 桁",""),(12345.6m,"decimal(5,1)","4 桁",""),(-1234.5m,"decimal(5,1)",null,"-1234.5"),(decimal.MaxValue,"decimal(38,0)",null,"79228162514264337593543950335"),
            ("a\0","nvarchar(5)","番号0",""),("\ud83d","nvarchar(5)","途中",""),("\ude00\ud83d","nvarchar(5)","途中",""),("😀\t\r\n\\.","nvarchar(max)",null,@"😀\t\r\n\\."),("abc ","nvarchar(3)","3 文字",""),
            (new byte[]{1},"binary(3)",null,@"\\x010000"),(new byte[]{1,2},"varbinary(1)","1 バイト",""),(DBNull.Value,"int",null,@"\N")];
        foreach(var (value,type,reason,expected) in cases){
            var text=new global::System.Text.StringBuilder();
            var actual=PostgreSqlExportRows.Append(text,value,NativeTypeSource.Parse(type));
            if(reason is null){Assert.Equal((null,expected),(actual,text.ToString()));}
            else{Assert.Contains(reason,actual);}
        }
    }

    // ---- 止める値と後始末 ----
    [PostgreSqlFact]public async Task AFailedExportLeavesNothingBehind(){
        var table=new TableCatalog("Items",[Id(),new(1,"At",new(DatabaseTypeKind.DateTime,true,Scale:7,SqlTypeName:"datetime2"),false),new(2,"Note",Text("nvarchar",-1),false)],new("PK_Items",[new("Id",false)]));
        Published Source(DateTime at,string note)=>Publish(Catalog(table),tables=>new Rows(tables,new Dictionary<string,object?[][]>{["Items"]=[[1,DateTime.MinValue,"ok"],[2,at,note],[3,at,"ok"]]}));
        await using var target=PostgreSqlServer.Open(NewName());
        async Task<bool> Exists()=>await target.Run($"COPY (SELECT count(*) FROM pg_database WHERE datname='{target.Name}') TO STDOUT",administrator:true)=="1\n";
        // 7桁目は、下見で件数まで分かる。定義だけなら書き出せる。
        using(var seventh=Source(new(2024,1,1,0,0,0,DateTimeKind.Unspecified),"ok")){Assert.Empty(Refusals(seventh));}
        using(var seventh=Source(new DateTime(2024,1,1).AddTicks(1),"ok")){
            var failure=Assert.Single(Refusals(seventh));
            Assert.Equal("dbo.Items",failure.Object);
            Assert.Contains("列 At",failure.Reason);
            Assert.Contains("2 行",failure.Reason);
            Assert.Empty(Refusals(seventh,schemaOnly:true));
            await Stops<InvalidDataException>(()=>ExportAsync(seventh.Database,seventh.Catalog,To(target.Name),null,null,default));
            Assert.False(await Exists());
        }
        // 番号0の文字は、書いている途中で見つかる。作った DB も、書きかけのファイルも残らない。
        using(var zero=Source(new(2024,1,1),"a\0b")){
            Assert.Empty(Refusals(zero));
            var error=await Stops<InvalidDataException>(()=>ExportAsync(zero.Database,zero.Catalog,To(target.Name),null,null,default));
            Assert.Contains("dbo.Items — 列 Note",error.Message);
            Assert.False(await Exists());
            var folder=Directory.CreateTempSubdirectory("seamless-export-");
            try{
                await Stops<InvalidDataException>(()=>WriteScriptAsync(zero.Database,zero.Catalog,Path.Combine(folder.FullName,"out.sql"),new("","any"),null,null,default));
                Assert.Empty(folder.GetFileSystemInfos());
            }finally{folder.Delete(recursive:true);}
        }
        using var good=Source(new(2024,1,1),"ok");
        // 途中で取り消した書き出し。
        using(var stopped=new CancellationTokenSource()){
            await Stops<OperationCanceledException>(()=>ExportAsync(good.Database,good.Catalog,To(target.Name),null,stopped.Cancel,stopped.Token));
            Assert.False(await Exists());
        }
        // 前からある DB には触らない。
        await target.Run($"CREATE DATABASE \"{target.Name}\"",administrator:true);
        await target.Run("CREATE TABLE public.kept(id integer);");
        var refused=await Stops<InvalidDataException>(()=>ExportAsync(good.Database,good.Catalog,To(target.Name),null,null,default));
        Assert.Contains("既にあります",refused.Message);
        Assert.Equal("0\n",await target.Run("COPY (SELECT count(*) FROM public.kept) TO STDOUT;"));
        Assert.Throws<ArgumentException>(()=>exporter.ValidateName("postgres"));
        Assert.Throws<ArgumentException>(()=>exporter.ValidateName(new string('あ',22)));
    }
}
