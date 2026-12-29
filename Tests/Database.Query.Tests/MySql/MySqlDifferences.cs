using System.Globalization;
using System.Runtime.Loader;
using Seamless.Database;
using Seamless.Database.MySql;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.Transfer;
using Xunit.Abstractions;

namespace Database.Verification.Tests.MySql;

/// <summary>元の DB と違うことを知らせて書き出す形。時差、文字の並び順、文字のキー、複数の結果と戻り値、文字の列の長さ。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class MySqlDifferences(ITestOutputHelper output){
    private const string collation="Latin1_General_100_CI_AS";
    private static readonly MySqlDatabaseExporter exporter=new(static async (_,token)=>{
        var connection=MySqlServer.Administer();
        await connection.OpenAsync(token);
        return connection;
    });
    private static ColumnCatalog Column(string name,string type,short size=0,byte precision=0,byte scale=0,bool nullable=false,string text=collation)=>
        new(1,name,SqlServerTypeMapper.Map(type,nullable,size,precision,scale,collation:type.Contains("char",StringComparison.Ordinal)?text:null),false);
    private static KeyColumnCatalog[] Keys(params string[] columns)=>[..columns.Select(static column=>new KeyColumnCatalog(column,false))];
    private static RoutineCatalog Procedure(string name,ParameterCatalog[] inputs,string text)=>new("dbo",name,RoutineKind.StoredProcedure,null,inputs,[],"CREATE PROCEDURE dbo."+name+" "+text,false,0,0);
    private static ViewCatalog View(string name,ColumnCatalog[] columns,string text)=>new(name,columns,null,"CREATE VIEW dbo."+name+" AS "+text);
    private static DatabaseCatalog Catalog(TableCatalog[] tables,ViewCatalog[]? views=null,RoutineCatalog[]? routines=null)=>new("Differences",[new("dbo",tables,views??[],routines??[])],collation);

    // 目録から作った C# の DB。行は SQL を使わずに入れる。
    private sealed class Sample:IDisposable{
        private readonly AssemblyLoadContext context=new(nameof(MySqlDifferences),isCollectible:true);
        internal DatabaseContainer Database{get;}
        internal SeamlessCatalog Catalog{get;}
        internal string Source{get;}
        internal Sample(DatabaseCatalog catalog,Dictionary<string,Dictionary<string,object?>[]> rows){
            var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(IViewTranslator.For(catalog)));
            // 見本が取り込みで落ちると、書き出しを確かめたことにならない。
            Assert.Empty(generated.Compatibility.Where(static issue=>issue.Code is not("PROCEDURE_STOPS_ON_ERROR" or "SQL_UNIQUE_WRITE_PATH")&&!issue.Code.StartsWith("MYSQL_",StringComparison.Ordinal)).Select(static issue=>issue.Name+" "+issue.Code+" "+issue.Difference));
            this.Source=string.Join("\n",generated.Files.Select(static file=>file.Content));
            var type=TranslatedViewImport.Compile(this.context,generated).GetType(generated.TypeFullName,true)!;
            this.Database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1}])!;
            _=GeneratedDatabaseLoader.Load(this.Database,generated.Tables,new Rows(generated.Tables,rows));
            this.Catalog=SeamlessCatalogReader.Read(this.Database);
        }
        public void Dispose(){
            this.Database.Dispose();
            this.context.Unload();
        }
    }
    private sealed class Rows(IReadOnlyList<GeneratedTableBinding> tables,Dictionary<string,Dictionary<string,object?>[]> values):IDatabaseImportSource{
        public IEnumerable<TRecord> ReadTable<TRecord>(global::Seamless.Database.System.Keys.DatabaseObject key){
            var shape=GeneratedRecordShape.TryCreate(typeof(TRecord))!;
            var table=tables.Single(table=>table.ObjectName==key.Name);
            var names=table.Columns.ToDictionary(static column=>column.PropertyName,static column=>column.SourceName);
            foreach(var row in values.GetValueOrDefault(table.SourceTable)??[]){
                yield return (TRecord)shape.Create(name=>row[names[name]] is{} value?Seamless.Database.SqlRowValues.Convert(value,typeof(TRecord).GetProperty(name)!.PropertyType):null);
            }
        }
    }
    private static Dictionary<string,object?> Row(params (string Name,object? Value)[] values)=>values.ToDictionary(static pair=>pair.Name,static pair=>pair.Value);
#pragma warning disable SDB010
    private DatabaseExportPlan Prepare(Sample sample,string name,List<ExportFailure> failures){
        var plan=exporter.Prepare(sample.Catalog,new("",name),sample.Database,failures,default);
        foreach(var failure in failures){output.WriteLine("断る|"+failure);}
        foreach(var issue in plan.Differences){output.WriteLine($"違い|{issue.Kind} {issue.Name}.{issue.Column} {issue.Code} {issue.Difference}");}
        return plan;
    }
    private static async Task<MySqlServer> Export(Sample sample,string name){
        await exporter.ExportAsync(sample.Database,sample.Catalog,new("",name),null,null,default);
        return new(name);
    }
#pragma warning restore SDB010
    // すべての結果を、行ごとに | でつなぐ。
    private static async Task<string[][]> Ask(MySqlServer server,string sql,Action<MySqlConnector.MySqlCommand>? prepare=null){
        await using var connection=server.Connect();
        await connection.OpenAsync();
        await using var command=connection.CreateCommand();
        command.CommandText=sql;
        prepare?.Invoke((MySqlConnector.MySqlCommand)(object)command);
        await using var reader=await command.ExecuteReaderAsync();
        var results=new List<string[]>();
        do{
            if(reader.FieldCount==0){continue;}
            var rows=new List<string>();
            while(await reader.ReadAsync()){
                rows.Add(string.Join("|",Enumerable.Range(0,reader.FieldCount).Select(index=>reader.IsDBNull(index)?"NULL":reader.GetValue(index) is DateTime moment?moment.ToString("yyyy-MM-dd HH:mm:ss.FFFFFF",CultureInfo.InvariantCulture):Convert.ToString(reader.GetValue(index),CultureInfo.InvariantCulture))));
            }
            results.Add([..rows]);
        }while(await reader.NextResultAsync());
        return [..results];
    }
    private static string NewName()=>"seamless_differ_"+Guid.NewGuid().ToString("N");

    private static readonly TimeSpan tokyo=TimeSpan.FromHours(9);
    private static DateTimeOffset At(int year,int month,int day,int hour,TimeSpan offset)=>new(year,month,day,hour,0,0,offset);
    /// <summary>時差の付いた日時が、同じ瞬間の世界標準時で入り、比べ方と並べ方が元と同じこと。</summary>
    [MySqlFact]public async Task MomentsWithAnOffsetBecomeUniversalTime(){
        var when=Column("At","datetimeoffset",10,34,7);
        ColumnCatalog[] shape=[Column("Id","int",4,10),when];
        using var sample=new Sample(Catalog([new("Events",[Column("Id","int",4,10),when,Column("Until","datetimeoffset",8,30,3,nullable:true)],new("PK_Events",Keys("Id")),[new("UQ_At",Keys("At"))])],
            [View("Late",shape,"SELECT Id,At FROM dbo.Events WHERE Until>At")],
            [Procedure("Since",[new(1,"@from",SqlServerTypeMapper.Map("datetimeoffset",true,10,34,7),false)],"@from datetimeoffset(7) AS BEGIN SET NOCOUNT ON; SELECT Id,At FROM dbo.Events WHERE At>=@from; END"),Procedure("Sorted",[],"AS BEGIN SET NOCOUNT ON; SELECT TOP (3) Id,At FROM dbo.Events ORDER BY At DESC,Id; END")]),
            new(){["Events"]=[
                Row(("Id",1),("At",At(2026,1,1,8,tokyo)),("Until",At(2026,1,1,8,tokyo).AddMilliseconds(7))),
                // 時差の書き方では後ろでも、瞬間は 1 より前。
                Row(("Id",2),("At",At(2026,1,1,8,TimeSpan.FromHours(10))),("Until",null)),
                Row(("Id",3),("At",At(2025,12,31,20,TimeSpan.FromHours(-5))),("Until",null)),
                // timestamp には入らない年。
                Row(("Id",4),("At",At(1,1,1,0,TimeSpan.Zero)),("Until",At(9999,12,31,23,TimeSpan.Zero)))]});
        var name=NewName();
        var failures=new List<ExportFailure>();
        var plan=Prepare(sample,name,failures);
        Assert.Empty(failures);
        Assert.Equal(["Events.At","Events.Until","Late.","Since.","Sorted."],plan.Differences.Where(static item=>item.Code=="MYSQL_TIME_OFFSET").Select(static item=>item.Name+"."+item.Column).Order(StringComparer.Ordinal));
        Assert.Contains("引数 from",plan.Differences.Single(static item=>item.Name=="Since").Difference.Replace("@","",StringComparison.Ordinal));
        await using var server=await Export(sample,name);
        foreach(var zone in new[]{"+00:00","+09:00"}){
            Assert.Equal(["1|2025-12-31 23:00:00|2025-12-31 23:00:00.007","2|2025-12-31 22:00:00|NULL","3|2026-01-01 01:00:00|NULL","4|0001-01-01 00:00:00|9999-12-31 23:00:00"],
                (await Ask(server,"SET time_zone='"+zone+"';SELECT `Id`,`At`,`Until` FROM `Events` ORDER BY `Id`"))[0]);
            Assert.Equal(["3|2026-01-01 01:00:00","1|2025-12-31 23:00:00","2|2025-12-31 22:00:00"],(await Ask(server,"SET time_zone='"+zone+"';CALL `Sorted`()"))[0]);
            Assert.Equal(["1","4"],(await Ask(server,"SET time_zone='"+zone+"';SELECT `Id` FROM `Late` ORDER BY `Id`"))[0]);
            Assert.Equal(["1|2025-12-31 23:00:00","3|2026-01-01 01:00:00"],(await Ask(server,"SET time_zone='"+zone+"';CALL `Since`('2025-12-31 23:00:00')"))[0]);
        }
        // 同じ瞬間は、時差が違っても重なる。元の DB と同じ。
        Assert.Contains("Duplicate",(await Assert.ThrowsAnyAsync<Exception>(()=>Ask(server,"INSERT INTO `Events` VALUES(5,'2025-12-31 23:00:00',NULL)"))).Message,StringComparison.Ordinal);
    }
    /// <summary>元の時差での年月日や時刻が要る計算は、理由と例を出して断ること。</summary>
    [Fact,Trait("Category","Unit")]public void WhatNeedsTheOffsetIsRefused(){
        var when=Column("At","datetimeoffset",10,34,7);
        (string Name,ColumnCatalog Answer,string Text)[] cases=[
            ("Years",Column("N","int",4,10,nullable:true),"SELECT DATEPART(year,At) AS N FROM dbo.Events"),
            ("Moved",Column("N","datetimeoffset",10,34,7,nullable:true),"SELECT DATEADD(month,1,At) AS N FROM dbo.Events")];
        using var sample=new Sample(Catalog([new("Events",[Column("Id","int",4,10),when],new("PK_Events",Keys("Id")))],[..cases.Select(static item=>View(item.Name,[item.Answer],item.Text))]),[]);
        var failures=new List<ExportFailure>();
        _=Prepare(sample,"x",failures);
        Assert.Equal(cases.Select(static item=>"dbo."+item.Name).Order(StringComparer.Ordinal),failures.Select(static failure=>failure.Object).Order(StringComparer.Ordinal));
        Assert.All(failures,static failure=>Assert.Contains("たとえば",failure.Reason,StringComparison.Ordinal));
    }

    /// <summary>文字で並べる物と、並べて先頭の行を取る物は、断らずに、違いを知らせて書くこと。知らせる例が、本当に違うこと。</summary>
    [MySqlFact]public async Task TextOrderIsExplainedNotRefused(){
        ColumnCatalog[] shape=[Column("Id","int",4,10),Column("Name","nvarchar",40)];
        using var sample=new Sample(Catalog([new("Words",[..shape,Column("Mark","nvarchar",40,text:"Latin1_General_BIN2"),Column("Local","nvarchar",40,text:"Japanese_CI_AS")],new("PK_Words",Keys("Id")))],
            [View("Lowest",[Column("Name","nvarchar",40,nullable:true)],"SELECT MIN(Name) AS Name FROM dbo.Words"),View("After",shape,"SELECT Id,Name FROM dbo.Words WHERE Name>N'x'"),
             View("Long",shape,"SELECT Id,Name FROM dbo.Words WHERE Local=N'ああ'")],
            [Procedure("Listed",[],"AS BEGIN SET NOCOUNT ON; SELECT Id,Name FROM dbo.Words ORDER BY Name; END"),
             Procedure("Best",[],"AS BEGIN SET NOCOUNT ON; SELECT TOP (1) Id,Name FROM dbo.Words ORDER BY Name,Id; END"),Procedure("Within",[],"AS BEGIN SET NOCOUNT ON; SELECT Id,Name FROM dbo.Words WHERE Id IN (SELECT TOP (1) Id FROM dbo.Words ORDER BY Name,Id); END"),
             Procedure("Numbers",[],"AS BEGIN SET NOCOUNT ON; SELECT TOP (1) Id,Name FROM dbo.Words ORDER BY Id; END"),Procedure("Marks",[],"AS BEGIN SET NOCOUNT ON; SELECT TOP (1) Id,Name FROM dbo.Words ORDER BY Mark,Id; END")]),
            new(){["Words"]=[Row(("Id",1),("Name","("),("Mark","b"),("Local","ああ")),Row(("Id",2),("Name","‘"),("Mark","a"),("Local","あー"))]});
        var name=NewName();
        var failures=new List<ExportFailure>();
        var plan=Prepare(sample,name,failures);
        Assert.Empty(failures);
        var notes=plan.Differences.Where(static item=>item.Code=="MYSQL_TEXT_ORDER").ToArray();
        Assert.Equal(["After","Best","Listed","Lowest","Within"],notes.Select(static item=>item.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["Best","Within"],notes.Where(static item=>item.Difference.Contains("選ばれる行も変わる",StringComparison.Ordinal)).Select(static item=>item.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["Long"],plan.Differences.Where(static item=>item.Code=="MYSQL_TEXT_EQUALITY").Select(static item=>item.Name));
        await using var server=await Export(sample,name);
        Assert.Equal([["2|‘"]],await Ask(server,"CALL `Within`()"));
        Assert.Equal([["1|("]],await Ask(server,"CALL `Numbers`()"));
        Assert.Equal([["2|‘"]],await Ask(server,"CALL `Marks`()"));
        Assert.Equal([["2|‘","1|("]],await Ask(server,"CALL `Listed`()"));
        Assert.Equal([["2|‘"]],await Ask(server,"CALL `Best`()"));
        Assert.Equal([["1|("]],await Ask(server,"SELECT * FROM `Long`"));
    }
    /// <summary>文字のキーは残し、同じ値とみなす組の違いを知らせること。知らせる例を、実物で確かめる。</summary>
    [MySqlFact]public async Task TextKeysAreKeptAndExplained(){
        (string Collation,string? Pair)[] cases=[("Latin1_General_100_CI_AS",""),("Latin1_General_BIN2",null),("Japanese_CI_AS","ああ,あー"),("Latin1_General_CS_AS","あ,ア"),("Latin1_General_CI_AS_KS_WS","あ,ア"),("Latin1_General_CI_AS_WS","A,Ａ")];
        using var sample=new Sample(Catalog([..cases.Select(static (item,index)=>new TableCatalog("T"+index,[Column("Name","nvarchar",40,text:item.Collation)],new("PK_T"+index,Keys("Name"))))]),[]);
        var name=NewName();
        var failures=new List<ExportFailure>();
        var plan=Prepare(sample,name,failures);
        Assert.Empty(failures);
        await using var server=await Export(sample,name);
        for(var index=0;index<cases.Length;index++){
            var note=plan.Differences.SingleOrDefault(item=>item.Name=="T"+index);
            if(cases[index].Pair is not{} pair){Assert.Null(note);continue;}
            Assert.Equal(("MYSQL_TEXT_KEY","Name"),(note!.Code,note.Column));
            if(pair.Length==0){continue;}
            var words=pair.Split(',');
            Assert.Contains($"「{words[0]}」と「{words[1]}」",note.Difference,StringComparison.Ordinal);
            var insert=$"INSERT INTO `T{index}` VALUES('{words[0]}'),('{words[1]}')";
            if(SqlCollation.Get(cases[index].Collation).Compare(words[0],words[1])==0){await Ask(server,insert);}
            else{Assert.Contains("Duplicate",(await Assert.ThrowsAnyAsync<Exception>(()=>Ask(server,insert))).Message,StringComparison.Ordinal);}
        }
        foreach(var rule in new[]{"utf8mb4_0900_as_ci","utf8mb4_0900_ai_ci","utf8mb4_0900_as_cs","utf8mb4_ja_0900_as_cs"}){
            foreach(var (pair,index) in MySqlSupport.Pairs.Select(static (pair,index)=>(pair,index))){
                Assert.Equal(MySqlSupport.SamePair(rule,index)?"1":"0",(await Ask(server,$"SELECT '{pair.Left}'='{pair.Right}' COLLATE {rule}"))[0][0]);
            }
        }
    }

    /// <summary>複数の結果と、0 でない戻り値を、一緒に返す手続きを、呼び方を変えて書き出すこと。</summary>
    [MySqlFact]public async Task ResultsAndAReturnValueComeTogether(){
        ColumnCatalog[] shape=[Column("Id","int",4,10),Column("Stock","int",4,10)];
        using var sample=new Sample(Catalog([new("Items",shape,new("PK_Items",Keys("Id")))],null,
            [Procedure("Both",[new(1,"@least",SqlServerTypeMapper.Map("int",true,4,10,0),false)],
                "@least int AS BEGIN SET NOCOUNT ON; SELECT Id,Stock FROM dbo.Items WHERE Stock>=@least; SELECT COUNT(*) AS N FROM dbo.Items; IF @least>5 RETURN 7; RETURN 0; END")]),
            new(){["Items"]=[Row(("Id",1),("Stock",3)),Row(("Id",2),("Stock",8))]});
        var name=NewName();
        var failures=new List<ExportFailure>();
        var plan=Prepare(sample,name,failures);
        Assert.Empty(failures);
        Assert.Equal(["MYSQL_RETURN_VALUE"],plan.Differences.Select(static item=>item.Code));
        await using var server=await Export(sample,name);
        foreach(var (least,rows,returned) in new[]{(1,new[]{"1|3","2|8"},"0"),(6,["2|8"],"7")}){
            var results=await Ask(server,$"CALL `Both`({least},@answer);SELECT @answer");
            Assert.Equal([rows,["2"],[returned]],results);
        }
    }

    /// <summary>キーに使わない文字の列にも、長さの上限が残り、書き戻すと元の長さになること。</summary>
    [MySqlFact]public async Task TextColumnsKeepTheirLength(){
        await using var origin=await MySqlServer.CreateAsync([],[("schema",["CREATE TABLE t(id int PRIMARY KEY,note varchar(12) COLLATE utf8mb4_0900_ai_ci NOT NULL,code char(3) COLLATE utf8mb4_0900_ai_ci,body text COLLATE utf8mb4_0900_ai_ci)","INSERT INTO t VALUES(1,'日本','a',NULL)"])]);
        Assert.Empty(origin.Failures);
        var catalog=await MySqlCatalogReader.ReadAsync((sql,_)=>origin.ReadText(sql));
        using var sample=new Sample(catalog,new(){["t"]=[Row(("id",1),("note","日本"),("code","a"),("body",null))]});
        Assert.Contains("MaxLength(12)",sample.Source.Replace("Attribute","",StringComparison.Ordinal),StringComparison.Ordinal);
        await using var server=await Export(sample,NewName());
        Assert.Equal(["varchar(12)","varchar(3)","longtext"],(await Ask(server,"SELECT column_type AS t FROM information_schema.columns WHERE table_schema=DATABASE() AND data_type<>'int' ORDER BY ordinal_position"))[0]);
    }
}
