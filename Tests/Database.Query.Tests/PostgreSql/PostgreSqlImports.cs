using Seamless.Database.PostgreSql;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>PostgreSQL の行の読み取りを、実物の表で確かめる。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class PostgreSqlImports(ITestOutputHelper output){
    private sealed record Everything(int Id,bool? B,byte? Small,short? I2,long? I8,float? R,double? D,decimal? N,Guid? U,DateOnly? Dt,TimeOnly? T,DateTime? Ts,DateTimeOffset? Tz,byte[]? Bin,string? Txt,string? V,string? C);
    private sealed record Item(int Id,string? Note);
    private sealed record Child(int Id,int? A,string? B);
    private sealed record Parent(int A,string B);
    private sealed record Loose(long RowId,int? V);

    private const string schema=""""
        CREATE SCHEMA app;
        CREATE TABLE app."Every ""thing"""(id integer PRIMARY KEY,b boolean,small seamless.tinyint,i2 smallint,i8 bigint,r real,d double precision,n numeric(28,10),u uuid,dt date,t time,ts timestamp,tz timestamptz,
            bin bytea,txt text,v varchar(4),c char(4));
        INSERT INTO app."Every ""thing""" VALUES
            (1,true,255,-32768,-9223372036854775808,1.5,0.1,123456789012345678.0123456789,'00112233-4455-6677-8899-aabbccddeeff','0001-01-01','23:59:59.999999','0001-01-01','0001-01-01 00:00:00+00','\x00ff','a	b
        \c ''日本','😀ab','a'),
            (2,false,0,32767,9223372036854775807,'-0',1.7976931348623157e308,-0.0000000001,'ffffffff-ffff-ffff-ffff-ffffffffffff','9999-12-31','00:00:00','9999-12-31 23:59:59.999999','9999-12-31 23:59:59.999999+00','','','a  ','😀'),
            (3,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL),
            (4,true,1,1,1,1,1,1,'00000000-0000-0000-0000-000000000000','2024-02-29','12:30:15','2024-02-29 12:30:15.123456','2024-02-29 12:30:15.123456+09','\x01','😀','日本語字','日本  ');
        """";
    private static readonly Everything[] expected=[
        new(1,true,255,short.MinValue,long.MinValue,1.5f,0.1,123456789012345678.0123456789m,new("00112233-4455-6677-8899-aabbccddeeff"),DateOnly.MinValue,new TimeOnly(863999999990),DateTime.MinValue,DateTimeOffset.MinValue,[0,255],"a\tb\n\\c '日本","😀ab","a   "),
        new(2,false,0,short.MaxValue,long.MaxValue,-0f,double.MaxValue,-0.0000000001m,new("ffffffff-ffff-ffff-ffff-ffffffffffff"),DateOnly.MaxValue,TimeOnly.MinValue,new(DateTime.MaxValue.Ticks-9),new(DateTime.MaxValue.Ticks-9,TimeSpan.Zero),[],"","a  ","😀  "),
        new(3,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null),
        new(4,true,1,1,1,1,1,1,Guid.Empty,new(2024,2,29),new(12,30,15),new DateTime(2024,2,29,12,30,15,123).AddTicks(4560),new DateTimeOffset(2024,2,29,3,30,15,123,TimeSpan.Zero).AddTicks(4560),[1],"😀","日本語字","日本  ")];

    [PostgreSqlFact]public async Task ValuesArriveUnchanged(){
        await using var server=await PostgreSqlServer.CreateAsync([],[("schema",[schema])]);
        Assert.Empty(server.Failures);
        var (_,tables)=await Tables(server);
        // 接続の部品は、日時を時間帯に依らない形で受け取る。それに頼らずに、文字にしても UTC で読めることを確かめる。
        foreach(var capture in new[]{false,true}){
            var connection=server.Connect();
            using var source=new PostgreSqlImportSource(connection,tables.Values,capture,default);
            if(capture){source.StageForImport(new("",[],""),static ()=>false,static (_,_)=>{},default);}
            var rows=source.ReadTable<Everything>(Key(tables["Every \"thing\""])).OrderBy(static row=>row.Id).ToArray();
            Assert.Equal(expected.Select(Exact),rows.Select(Exact));
            Assert.Equal(4,source.RowsReadByTable.Values.Single());
            if(!capture){source.Complete();}
            // 読み取りの取引が終わった後も、同じ設定のまま。
            using var settings=connection.CreateCommand();
            settings.CommandText="SELECT concat_ws('|',current_setting('TimeZone'),current_setting('search_path'),current_setting('row_security'),'0001-01-01 00:00:00+00'::timestamptz)";
            Assert.Equal("UTC|pg_catalog|off|0001-01-01 00:00:00+00",settings.ExecuteScalar());
        }
        // 配列は中身で、0 は符号まで比べる。
        static (Everything,string?,bool) Exact(Everything row)=>(row with{Bin=null},row.Bin is null?null:Convert.ToHexString(row.Bin),row.R is{} real&&float.IsNegative(real));
    }

    [PostgreSqlFact]public async Task ValuesWithoutTheSameValueStopTheImport(){
        (string Type,string Value,string Reason)[] cases=[
            ("numeric(9,2)","NaN","NaN"),("real","NaN","NaN"),("real","Infinity","無限"),("double precision","-Infinity","無限"),
            ("date","infinity","無限"),("date","-infinity","無限"),("date","0001-12-31 BC","1年から"),("date","10000-01-01","9999年"),
            ("timestamp","infinity","無限"),("timestamp","-infinity","無限"),("timestamp","0044-03-15 12:00:00 BC","1年から"),("timestamp","10000-01-01 00:00:00","9999年"),
            ("timestamptz","infinity","無限"),("timestamptz","0001-01-01 00:00:00+09","1年から"),("timestamptz","9999-12-31 23:00:00-05","9999年"),
            ("time","24:00:00","24:00:00"),("time(0)","23:59:59.9","24:00:00"),
            ("varchar(3)","ab😀","長さの上限 3"),("char(3)","😀😀","長さの上限 3")];
        var statements=cases.Select(static (item,index)=>$"CREATE TABLE app.\"bad {index}\"(\"the value\" {item.Type});INSERT INTO app.\"bad {index}\" VALUES(NULL),('{item.Value}');");
        await using var server=await PostgreSqlServer.CreateAsync([],[("schema",["CREATE SCHEMA app;",..statements])]);
        Assert.Empty(server.Failures);
        var (_,tables)=await Tables(server);
        for(var index=0;index<cases.Length;index++){
            var table=tables["bad "+index];
            foreach(var capture in new[]{false,true}){
                using var source=new PostgreSqlImportSource(server.Connect(),[table],capture,default);
                var error=Assert.Throws<NotSupportedException>(()=>{
                    if(capture){source.StageForImport(new("",[],""),static ()=>false,static (_,_)=>{},default);}
                    // 値の型は、調べる前に止まるので使わない。
                    _=source.ReadTable<RowOf<object>>(Key(table)).Count();
                });
                if(!capture){output.WriteLine(error.Message);}
                Assert.Contains($"app.bad {index} の列 the value ",error.Message);
                Assert.Contains(cases[index].Reason,error.Message);
                Assert.Contains("ctid=(0,2)",error.Message);
            }
        }
    }
    private sealed record RowOf<T>(T? Value);

    [PostgreSqlFact]public async Task RowsAreReadAsOfOneMoment(){
        await using var server=await PostgreSqlServer.CreateAsync([],[("schema",["CREATE SCHEMA app;CREATE TABLE app.one(id integer PRIMARY KEY,note text);CREATE TABLE app.two(id integer PRIMARY KEY,note text);INSERT INTO app.one VALUES(1,'a');INSERT INTO app.two VALUES(1,'a'),(2,'b');"])]);
        var (_,tables)=await Tables(server);
        using var source=new PostgreSqlImportSource(server.Connect(),tables.Values,false,default);
        Assert.Equal([new Item(1,"a")],source.ReadTable<Item>(Key(tables["one"])));
        await server.Run("UPDATE app.two SET note='changed';DELETE FROM app.two WHERE id=2;");
        Assert.Equal([new(1,"a"),new(2,"b")],source.ReadTable<Item>(Key(tables["two"])).OrderBy(static row=>row.Id));
        Assert.Throws<InvalidOperationException>(()=>source.ReadTable<Item>(Key(tables["two"])).Count());
        source.Complete();
    }

    [PostgreSqlFact]public async Task AnInterruptedImportKeepsWhatWasRead(){
        // 60000 行は 256 区画より大きいので、何回かに分けて写す。
        await using var server=await PostgreSqlServer.CreateAsync([],[("schema",["""
            CREATE SCHEMA app;
            CREATE TABLE app.a_big(id integer PRIMARY KEY,note text);INSERT INTO app.a_big SELECT i,repeat('x',100) FROM generate_series(1,60000) i;
            CREATE TABLE app.b_parts(id integer NOT NULL,note text) PARTITION BY RANGE(id);
            CREATE TABLE app.b_low PARTITION OF app.b_parts FOR VALUES FROM(0) TO(100);CREATE TABLE app.b_high PARTITION OF app.b_parts FOR VALUES FROM(100) TO(200);
            INSERT INTO app.b_parts SELECT i,'p'||i FROM generate_series(50,149) i;
            CREATE TABLE app.c_loose(v integer);INSERT INTO app.c_loose VALUES(7),(7),(NULL);
            """])]);
        Assert.Empty(server.Failures);
        var (_,tables)=await Tables(server);
        // キーの無い表に、行の番号の列を足した形。
        var loose=tables["c_loose"];
        loose=loose with{Columns=[new("","RowId",new(DatabaseTypeKind.Int64,false,SqlTypeName:"bigint"),true),..loose.Columns]};
        GeneratedTableBinding[] order=[tables["a_big"],tables["b_parts"],loose];
        // 全部を写し、途中まで読んだ所で止める。
        using(var source=new PostgreSqlImportSource(server.Connect(),order,true,default)){
            List<string> steps=[],done=[];
            source.StageForImport(new("",[],""),static ()=>false,(name,count)=>steps.Add(name+" "+count),default,done.Add);
            Assert.Equal(60103,source.CapturedRows);
            Assert.True(steps.Count(step=>step.StartsWith(order[0].ObjectName+" ",StringComparison.Ordinal))>1);
            Assert.Equal(order.Select(static table=>table.ObjectName),done);
            var read=0;
            source.InterruptCapturedReadWhen(()=>read==1000);
            Assert.Throws<OperationCanceledException>(()=>{foreach(var _ in source.ReadTable<Item>(Key(order[0]))){read++;}});
            source.KeepReadPrefix(default);
            Assert.Equal(1000,source.CapturedRows);
            Assert.Equal(1000,source.ReadTable<Item>(Key(order[0])).Select(static row=>row.Id).Distinct().Count());
            Assert.Empty(source.ReadTable<Item>(Key(order[1])));
        }
        // 写す途中で止める。止めた後の表は、行が無い表として読む。
        using(var source=new PostgreSqlImportSource(server.Connect(),order,true,default)){
            List<string> done=[];
            source.StageForImport(new("",[],""),()=>source.CapturedRows>0,static (_,_)=>{},default,done.Add);
            Assert.InRange(source.CapturedRows,1,59999);
            Assert.Empty(done);
            Assert.Equal(source.CapturedRows,source.ReadTable<Item>(Key(order[0])).LongCount());
            Assert.Empty(source.ReadTable<Loose>(Key(order[2])));
        }
        using(var source=new PostgreSqlImportSource(server.Connect(),order,true,default)){
            source.StageForImport(new("",[],""),static ()=>false,static (_,_)=>{},default);
            Assert.Equal(Enumerable.Range(50,100).Select(static id=>new Item(id,"p"+id)),source.ReadTable<Item>(Key(order[1])).OrderBy(static row=>row.Id));
            Assert.Equal([new(1,7),new(2,7),new(3,null)],source.ReadTable<Loose>(Key(order[2])));
        }
        using var stopped=new CancellationTokenSource();
        stopped.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(()=>new PostgreSqlImportSource(server.Connect(),order,true,stopped.Token));
    }

    [PostgreSqlFact]public async Task MissingReferencesAreCounted(){
        await using var server=await PostgreSqlServer.CreateAsync([],[("schema",["""
            CREATE SCHEMA app;
            CREATE TABLE app.a_parent(a integer,b varchar(5) COLLATE "C",PRIMARY KEY(a,b));INSERT INTO app.a_parent SELECT i,'k' FROM generate_series(1,3) i;
            CREATE TABLE app.b_child(id integer PRIMARY KEY,a integer,b varchar(5) COLLATE "POSIX",FOREIGN KEY(a,b) REFERENCES app.a_parent);
            INSERT INTO app.b_child VALUES(1,1,'k'),(2,3,'k'),(3,3,NULL),(4,NULL,'none'),(5,2,'k');
            """])]);
        Assert.Empty(server.Failures);
        var (catalog,tables)=await Tables(server);
        var key=catalog.Schemas.SelectMany(static item=>item.Tables).Single(static table=>table.Name=="b_child").ForeignKeys.Single();
        using var source=new PostgreSqlImportSource(server.Connect(),[tables["a_parent"],tables["b_child"]],true,default);
        source.StageForImport(catalog,static ()=>false,static (_,_)=>{},default);
        Assert.Equal(0,source.MissingReferences("app","b_child",key,default));
        // 親を1件だけ残す。
        using(var parents=source.ReadTable<Parent>(Key(tables["a_parent"])).GetEnumerator()){Assert.True(parents.MoveNext());}
        Assert.Equal(5,source.ReadTable<Child>(Key(tables["b_child"])).Count());
        source.KeepReadPrefix(default);
        Assert.Equal(2,source.MissingReferences("app","b_child",key,default));
        // 親をまったく写さなかったときは、NULL の無い子が全部残る。
        using var childOnly=new PostgreSqlImportSource(server.Connect(),[tables["b_child"],tables["a_parent"]],true,default);
        childOnly.StageForImport(catalog,()=>childOnly.CapturedRows>0,static (_,_)=>{},default);
        Assert.Equal(3,childOnly.MissingReferences("app","b_child",key,default));
    }

    [PostgreSqlFact]public async Task RowsAndSizesAreMeasured(){
        await using var server=await PostgreSqlServer.CreateAsync([],[("schema",["""
            CREATE SCHEMA app;
            CREATE TABLE app.never(id integer PRIMARY KEY);INSERT INTO app.never VALUES(1);
            CREATE TABLE app.items(id integer PRIMARY KEY,note text,bin bytea);INSERT INTO app.items SELECT i,repeat('日',i),'\x0102' FROM generate_series(1,500) i;
            CREATE TABLE app.nothing(id integer PRIMARY KEY);
            CREATE TABLE app.parts(id integer) PARTITION BY RANGE(id);
            CREATE TABLE app.low PARTITION OF app.parts FOR VALUES FROM(0) TO(100);CREATE TABLE app.high PARTITION OF app.parts FOR VALUES FROM(100) TO(200);
            INSERT INTO app.parts SELECT generate_series(50,149);
            ANALYZE app.items;ANALYZE app.parts;
            """])]);
        Assert.Empty(server.Failures);
        var (_,tables)=await Tables(server);
        await using var connection=server.Connect();
        await connection.OpenAsync();
        var rows=await PostgreSqlImportSizer.EstimateRowsAsync(connection,default);
        Assert.Equal([("items",500),("parts",100)],rows.Select(static row=>(row.Key.Table,row.Value)).Order());
        List<string> done=[];
        var sizes=await PostgreSqlImportSizer.MeasureTablesAsync(connection,tables.Values,done.Add,default);
        Assert.Equal(tables.Values.Select(static table=>table.ObjectName),done);
        Assert.Equal((500L,(17+500*3*2+17+2*2+17)*2+64L),(sizes[tables["items"].ObjectName].MaximumTableRows,sizes[tables["items"].ObjectName].MaximumRowBytes));
        Assert.Equal((0L,0L),(sizes[tables["nothing"].ObjectName].MaximumTableRows,sizes[tables["nothing"].ObjectName].MaximumRowBytes));
        Assert.Equal(100,sizes[tables["parts"].ObjectName].MaximumTableRows);
    }

    // 目録から、取り込みと同じ道で C# を作り、表と列の対応を得る。
    private static async Task<(DatabaseCatalog Catalog,Dictionary<string,GeneratedTableBinding> Tables)> Tables(PostgreSqlServer server){
        var catalog=await PostgreSqlCatalogReader.ReadAsync((sql,_)=>server.ReadText(sql));
        return (catalog,CSharpDatabaseGenerator.GenerateManagedImport(catalog with{SqlOrigin=null},new ViewImportOptions(new SqlServerViewTranslator())).Tables.ToDictionary(static table=>table.SourceTable));
    }
    private static Seamless.Database.System.Keys.DatabaseObject Key(GeneratedTableBinding table)=>new(table.ObjectName);
}
