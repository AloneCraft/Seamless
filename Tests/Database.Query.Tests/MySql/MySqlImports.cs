using Seamless.Database.MySql;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Xunit.Abstractions;

namespace Database.Verification.Tests.MySql;

/// <summary>MySQL の行の読み取りを、実物の表で確かめる。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class MySqlImports(ITestOutputHelper output){
    private sealed record Everything(int Id,bool? B,short? T1,byte? Tu,int? Su,long? Iu,long? L,decimal? Lu,short? Y,float? F,double? D,decimal? N,DateOnly? Dt,TimeOnly? Tm,DateTime? At,DateTimeOffset? Stamp,
        string? C,string? Code,string? V,string? Txt,string? Sj,byte[]? Bin,byte[]? Blo,byte[]? Id16);
    private sealed record Item(int Id,string? Note);
    private sealed record Child(int Id,int? A,string? B);
    private sealed record Parent(int A,string B);
    private sealed record Loose(long RowId,int? V);
    private sealed record RowOf<T>(int Id,T? Value);
    private sealed record Cut(int Id,int? A,int? G);

    private static readonly string[] schema=[
        """
        CREATE TABLE `every ``thing`(id int PRIMARY KEY,b bit(1),t1 tinyint(1),tu tinyint unsigned,su smallint unsigned,iu int unsigned zerofill,l bigint,lu bigint unsigned,y year,f float,d double,n decimal(28,10),
            dt date,tm time(6),at datetime(6),stamp timestamp(6) NULL,c char(5),code char(36),v varchar(4),txt longtext,sj varchar(5) COLLATE cp932_bin,bin binary(3),blo longblob,id16 binary(16))
        """,
        """
        INSERT INTO `every ``thing` VALUES
            (1,b'1',2,255,65535,4294967295,-9223372036854775808,18446744073709551615,2155,16777216,0.1,123456789012345678.0123456789,'0001-01-01','23:59:59.999999','0001-01-01','2024-02-29 03:30:15.123456',
                'a  ','00112233-4455-6677-8899-aabbccddeeff','😀ab',CONCAT('a\tb\n\\c ''日本 ',CHAR(0 USING utf8mb4),'NULL'),'①?',X'00FF',X'00FF27',X'000102030405060708090A0B0C0D0E0F'),
            (2,b'0',-1,0,0,0,9223372036854775807,0,0,-0e0,1.7976931348623157e308,-0.0000000001,'9999-12-31','00:00:00','9999-12-31 23:59:59.999999','2038-01-19 03:14:07.999999','','','a  ','','',X'',X'',X''),
            (3,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL),
            (4,b'1',127,1,1,1,1,1,1901,3.4028234e38,-0e0,1,'2024-02-29','12:30:15','2024-02-29 12:30:15.123456','1970-01-01 00:00:01','日本','x','日本語字','😀','日本',X'010203',X'01',X'FF')
        """];
    private static readonly Everything[] expected=[
        new(1,true,2,255,65535,uint.MaxValue,long.MinValue,ulong.MaxValue,2155,16777216f,0.1,123456789012345678.0123456789m,DateOnly.MinValue,new(863999999990),DateTime.MinValue,new DateTimeOffset(2024,2,29,3,30,15,123,TimeSpan.Zero).AddTicks(4560),
            "a","00112233-4455-6677-8899-aabbccddeeff","😀ab","a\tb\n\\c '日本 \0NULL","①?",[0,255,0],[0,255,39],[0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15]),
        new(2,false,-1,0,0,0,long.MaxValue,0,0,-0f,double.MaxValue,-0.0000000001m,DateOnly.MaxValue,TimeOnly.MinValue,new(DateTime.MaxValue.Ticks-9),new DateTimeOffset(2038,1,19,3,14,7,999,TimeSpan.Zero).AddTicks(9990),"","","a  ","","",[0,0,0],[],new byte[16]),
        new(3,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null),
        new(4,true,127,1,1,1,1,1,1901,3.4028234e38f,-0d,1,new(2024,2,29),new(12,30,15),new DateTime(2024,2,29,12,30,15,123).AddTicks(4560),new(1970,1,1,0,0,1,TimeSpan.Zero),"日本","x","日本語字","😀","日本",[1,2,3],[1],[255,..new byte[15]])];

    /// <summary>サーバーと、この PC の時間帯がどこでも、全部の型の値が同じまま届くこと。</summary>
    [MySqlFact]public async Task ValuesArriveUnchanged(){
        // timestamp は、書く側の時間帯で読まれる。
        await using var server=await MySqlServer.CreateAsync([],[("schema",["SET time_zone='+00:00',sql_mode='NO_ZERO_DATE'",..schema])]);
        Assert.Empty(server.Failures);
        var (_,tables)=await Tables(server);
        output.WriteLine("この PC の時間帯 "+TimeZoneInfo.Local.Id+" サーバーの時間帯 "+(await server.Run(["SELECT @@time_zone,@@system_time_zone"])).Trim());
        foreach(var capture in new[]{false,true}){
            using var source=new MySqlImportSource(server.Connect(),tables.Values,capture,default);
            if(capture){source.StageForImport(new("",[],""),static ()=>false,static (_,_)=>{},default);}
            var rows=source.ReadTable<Everything>(Key(tables["every `thing"])).OrderBy(static row=>row.Id).ToArray();
            Assert.Equal(expected.Select(Exact),rows.Select(Exact));
            Assert.Equal(4,source.RowsReadByTable.Values.Single());
            if(!capture){source.Complete();}
        }
        // 配列は中身で、0 は符号まで、時刻は時差まで比べる。
        static (Everything,string?,string?,string?,bool,bool,TimeSpan?) Exact(Everything row)=>(row with{Bin=null,Blo=null,Id16=null},row.Bin is null?null:Convert.ToHexString(row.Bin),row.Blo is null?null:Convert.ToHexString(row.Blo),row.Id16 is null?null:Convert.ToHexString(row.Id16),
            row.F is{} real&&float.IsNegative(real),row.D is{} wide&&double.IsNegative(wide),row.Stamp?.Offset);
    }

    [MySqlFact]public async Task ValuesWithoutTheSameValueStopTheImport(){
        (string Type,string Value,string Reason)[] cases=[
            ("date","'0000-00-00'","暦に無い"),("date","'2024-00-10'","暦に無い"),("date","'2024-02-00'","暦に無い"),("date","'2023-02-29'","暦に無い"),("date","'0000-01-01'","1年より前"),
            ("datetime(3)","'0000-00-00 00:00:00'","暦に無い"),("datetime","'2024-04-31 10:00:00'","暦に無い"),("timestamp","'0000-00-00 00:00:00'","暦に無い"),
            ("time","'24:00:00'","24時まで"),("time","'838:59:59'","24時まで"),("time(6)","'-00:00:00.000001'","0時から"),("time","'23:59:59.9'","24時まで"),
            ("varchar(3) COLLATE utf8mb4_0900_bin","'ab😀'","長さの上限 3"),("char(3) COLLATE utf8mb4_0900_bin","'😀😀'","長さの上限 3"),
            ("varchar(3) COLLATE sjis_bin","X'8740'","Unicode に直せない"),("varchar(3) COLLATE ucs2_bin","X'D800'","Unicode に直せない")];
        await using var server=await MySqlServer.CreateAsync([],[("schema",["SET sql_mode='ALLOW_INVALID_DATES'",..cases.SelectMany(static (item,index)=>
            new[]{$"CREATE TABLE `bad {index}`(id int PRIMARY KEY,`the value` {item.Type} NULL)",$"INSERT INTO `bad {index}` VALUES(1,NULL),(7,{item.Value})"})])]);
        Assert.Empty(server.Failures);
        var (_,tables)=await Tables(server);
        for(var index=0;index<cases.Length;index++){
            var table=tables["bad "+index];
            foreach(var capture in new[]{false,true}){
                using var source=new MySqlImportSource(server.Connect(),[table],capture,default);
                var error=Assert.Throws<NotSupportedException>(()=>{
                    if(capture){source.StageForImport(new("",[],""),static ()=>false,static (_,_)=>{},default);}
                    // 値の型は、調べる前に止まるので使わない。
                    _=source.ReadTable<RowOf<object>>(Key(table)).Count();
                });
                if(!capture){output.WriteLine(error.Message);}
                Assert.StartsWith($"bad {index} の列 the value ",error.Message);
                Assert.Contains(cases[index].Reason,error.Message);
                Assert.EndsWith("`id`='7'",error.Message);
            }
        }
    }

    /// <summary>列に入らない答えを、元の DB が切って入れた計算列の行で、理由を付けて止まること。</summary>
    [MySqlFact]public async Task CutComputedValuesStopTheImport(){
        await using var server=await MySqlServer.CreateAsync([],[("schema",["SET sql_mode=''","CREATE TABLE cut(id int PRIMARY KEY,a int,g int AS(a+1) STORED)","INSERT INTO cut(id,a) VALUES(1,NULL),(2,5),(7,2147483647)",
            "CREATE TABLE kept(id int PRIMARY KEY,a int,v varchar(5) COLLATE utf8mb4_0900_ai_ci NOT NULL,g int AS(a+1),h varchar(12) COLLATE utf8mb4_0900_ai_ci AS(CONCAT(v,'-',v)) STORED)","INSERT INTO kept(id,a,v) VALUES(1,NULL,''),(2,2147483646,'É日本')"])]);
        Assert.Empty(server.Failures);
        var (_,tables)=await Tables(server);
        foreach(var capture in new[]{false,true}){
            using(var source=new MySqlImportSource(server.Connect(),[tables["cut"]],capture,default)){
                var error=Assert.Throws<NotSupportedException>(()=>{
                    if(capture){source.StageForImport(new("",[],""),static ()=>false,static (_,_)=>{},default);}
                    _=source.ReadTable<Cut>(Key(tables["cut"])).Count();
                });
                output.WriteLine(error.Message);
                Assert.StartsWith("cut の列 g ",error.Message);
                Assert.Contains("式の答えと違います",error.Message);
                Assert.EndsWith("`id`='7'",error.Message);
            }
        }
        using var whole=new MySqlImportSource(server.Connect(),[tables["kept"]],true,default);
        whole.StageForImport(new("",[],""),static ()=>false,static (_,_)=>{},default);
    }

    /// <summary>保存できる長さを超える行を、保存する前に見つけ、理由と場所を付けて止まること。文字は、元の文字コードに依らず、1文字を2バイトと数える。</summary>
    [MySqlFact]public async Task RowsTooLargeToKeepStopTheImport(){
        await using var server=await MySqlServer.CreateAsync([],[("schema",["CREATE TABLE fits(id int PRIMARY KEY,body longtext COLLATE utf8mb4_0900_bin,data longblob)","INSERT INTO fits VALUES(1,NULL,NULL),(2,REPEAT('あ',5000000),REPEAT(X'01',3300000))",
            ..new[]{("letters","longtext COLLATE utf8mb4_0900_bin","REPEAT('a',8388600)"),("bytes","longblob","REPEAT(X'01',8388600)"),("emoji","longtext COLLATE utf8mb4_0900_bin","REPEAT('😀',4194300)"),("huge","longtext COLLATE utf8mb4_0900_bin","REPEAT('a',40000000)")}.SelectMany(static item=>
                new[]{$"CREATE TABLE {item.Item1}(id int PRIMARY KEY,v {item.Item2})",$"INSERT INTO {item.Item1} VALUES(1,''),(7,{item.Item3})"})])]);
        Assert.Empty(server.Failures);
        var (_,tables)=await Tables(server);
        using(var source=new MySqlImportSource(server.Connect(),[tables["fits"]],true,default)){source.StageForImport(new("",[],""),static ()=>false,static (_,_)=>{},default);}
        foreach(var name in new[]{"letters","bytes","emoji","huge"}){
            using var source=new MySqlImportSource(server.Connect(),[tables[name]],true,default);
            var error=Assert.Throws<NotSupportedException>(()=>source.StageForImport(new("",[],""),static ()=>false,static (_,_)=>{},default));
            output.WriteLine(error.Message);
            Assert.StartsWith(name+" に、大きすぎて取り込めない行があります。1行の値は、合わせて約16MBまでです。",error.Message);
            Assert.EndsWith("`id`='7'",error.Message);
        }
    }

    /// <summary>保存できる長さを超える主キーを、保存する前に見つけること。境目までは止めないこと。一意のキーの長さは問わない。</summary>
    [MySqlFact]public async Task LongPrimaryKeysStopTheImport(){
        (string Name,string Keys,string Fits,string Long)[] cases=[("one","name varchar(750) COLLATE utf8mb4_0900_bin,PRIMARY KEY(name)","REPEAT('あ',492)","REPEAT('あ',493)"),
            ("emoji","name varchar(750) COLLATE utf8mb4_0900_bin,PRIMARY KEY(name)","REPEAT('😀',246)","REPEAT('😀',247)"),("raw","name varbinary(900),PRIMARY KEY(name)","REPEAT(X'01',492)","REPEAT(X'01',493)"),
            ("pair","a int,name varchar(700) COLLATE utf8mb4_0900_bin,PRIMARY KEY(a,name)","1,REPEAT('a',489)","1,REPEAT('a',490)"),("unique","a int PRIMARY KEY,name varchar(750) COLLATE utf8mb4_0900_bin UNIQUE","1,REPEAT('a',750)","")];
        await using var server=await MySqlServer.CreateAsync([],[("schema",[..cases.SelectMany(static item=>new[]{$"CREATE TABLE `{item.Name}`({item.Keys})",$"INSERT INTO `{item.Name}` VALUES({item.Fits})"})])]);
        Assert.Empty(server.Failures);
        var (_,tables)=await Tables(server);
        foreach(var item in cases){
            using(var source=new MySqlImportSource(server.Connect(),[tables[item.Name]],true,default)){source.StageForImport(new("",[],""),static ()=>false,static (_,_)=>{},default);}
            if(item.Long.Length==0){continue;}
            await server.Run([$"INSERT INTO `{item.Name}` VALUES({item.Long})"]);
            using var longer=new MySqlImportSource(server.Connect(),[tables[item.Name]],true,default);
            var error=Assert.Throws<NotSupportedException>(()=>longer.StageForImport(new("",[],""),static ()=>false,static (_,_)=>{},default));
            Assert.StartsWith(item.Name+" に、主キーが長すぎて取り込めない行があります。",error.Message);
            Assert.Equal("1\n",await server.Run([$"SELECT COUNT(*) FROM `{item.Name}` WHERE "+error.Message.Split("調べてください。 ")[1]]));
        }
    }

    /// <summary>止めた行を、2つの列の主キーでも、主キーの無い表でも探せること。</summary>
    [MySqlFact]public async Task TheRefusedRowCanBeFound(){
        await using var server=await MySqlServer.CreateAsync([],[("schema",["CREATE TABLE pair(`a``b` varchar(5) COLLATE utf8mb4_0900_bin,b binary(2),t time,PRIMARY KEY(`a``b`,b))","INSERT INTO pair VALUES('it''s',X'01FF','25:00:00')",
            "CREATE TABLE loose(t time)","INSERT INTO loose VALUES('25:00:00')"])]);
        Assert.Empty(server.Failures);
        var (_,tables)=await Tables(server);
        foreach(var name in new[]{"pair","loose"}){
            using var source=new MySqlImportSource(server.Connect(),[tables[name]],true,default);
            var place=Assert.Throws<NotSupportedException>(()=>source.StageForImport(new("",[],""),static ()=>false,static (_,_)=>{},default)).Message.Split("調べてください。 ")[1];
            output.WriteLine(place);
            Assert.Equal("1\n",await server.Run([$"SELECT COUNT(*) FROM `{name}` WHERE {place}"]));
        }
    }

    [MySqlFact]public async Task RowsAreReadAsOfOneMoment(){
        await using var server=await MySqlServer.CreateAsync([],[("schema",["CREATE TABLE one(id int PRIMARY KEY,note varchar(9) COLLATE utf8mb4_0900_bin)","CREATE TABLE two(id int PRIMARY KEY,note varchar(9) COLLATE utf8mb4_0900_bin)",
            "INSERT INTO one VALUES(1,'a')","INSERT INTO two VALUES(1,'a'),(2,'b')"])]);
        var (_,tables)=await Tables(server);
        foreach(var capture in new[]{false,true}){
            using var source=new MySqlImportSource(server.Connect(),tables.Values,capture,default);
            // 読んでいる間も、ほかの人の書き込みを待たせない。
            await server.Run(["SET innodb_lock_wait_timeout=1,lock_wait_timeout=1","UPDATE two SET note='changed'","DELETE FROM two WHERE id=2"]);
            // 表の作り直しは待たせる。待たせないと、その表を読めなくなる。
            Assert.Equal(1205,(await Assert.ThrowsAsync<MySqlException>(()=>server.Run(["SET lock_wait_timeout=1","TRUNCATE TABLE two"]))).Number);
            if(capture){source.StageForImport(new("",[],""),static ()=>false,static (_,_)=>{},default);}
            Assert.Equal([new Item(1,"a")],source.ReadTable<Item>(Key(tables["one"])));
            Assert.Equal([new(1,"a"),new(2,"b")],source.ReadTable<Item>(Key(tables["two"])).OrderBy(static row=>row.Id));
            Assert.Throws<InvalidOperationException>(()=>source.ReadTable<Item>(Key(tables["two"])).Count());
            if(!capture){source.Complete();}
            // 終わったら、もう待たせない。
            await server.Run(["SET lock_wait_timeout=1","TRUNCATE TABLE two","INSERT INTO two VALUES(1,'a'),(2,'b')"]);
        }
    }

    [MySqlFact]public async Task AnInterruptedImportKeepsWhatWasRead(){
        await using var server=await MySqlServer.CreateAsync([],[("schema",["CREATE TABLE a_big(id int PRIMARY KEY,note varchar(100) COLLATE utf8mb4_0900_bin)",
            "INSERT INTO a_big WITH RECURSIVE n(i) AS(SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<200) SELECT (a.i-1)*200+b.i,REPEAT('x',100) FROM n a CROSS JOIN n b WHERE a.i<=50",
            "CREATE TABLE b_parts(id int PRIMARY KEY,note varchar(9) COLLATE utf8mb4_0900_bin) PARTITION BY RANGE(id)(PARTITION low VALUES LESS THAN(3),PARTITION high VALUES LESS THAN MAXVALUE)",
            "INSERT INTO b_parts VALUES(1,'p1'),(2,'p2'),(3,'p3'),(4,'p4')","CREATE TABLE c_loose(v int)","INSERT INTO c_loose VALUES(7),(7),(NULL)"])]);
        Assert.Empty(server.Failures);
        var (_,tables)=await Tables(server);
        // キーの無い表に、行の番号の列を足した形。
        var loose=tables["c_loose"];
        loose=loose with{Columns=[new("","RowId",new(DatabaseTypeKind.Int64,false,SqlTypeName:"bigint"),true),..loose.Columns.Where(static column=>!column.IsSynthetic)]};
        GeneratedTableBinding[] order=[tables["a_big"],tables["b_parts"],loose];
        // 全部を写し、途中まで読んだ所で止める。
        using(var source=new MySqlImportSource(server.Connect(),order,true,default)){
            List<string> steps=[],done=[];
            source.StageForImport(new("",[],""),static ()=>false,(name,count)=>steps.Add(name+" "+count),default,done.Add);
            Assert.Equal(10007,source.CapturedRows);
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
        using(var source=new MySqlImportSource(server.Connect(),order,true,default)){
            List<string> done=[];
            source.StageForImport(new("",[],""),()=>source.CapturedRows>=1500,static (_,_)=>{},default,done.Add);
            Assert.Equal(1500,source.CapturedRows);
            Assert.Empty(done);
            Assert.Equal(1500,source.ReadTable<Item>(Key(order[0])).LongCount());
            Assert.Empty(source.ReadTable<Loose>(Key(order[2])));
        }
        using(var source=new MySqlImportSource(server.Connect(),order,true,default)){
            source.StageForImport(new("",[],""),static ()=>false,static (_,_)=>{},default);
            Assert.Equal(Enumerable.Range(1,4).Select(static id=>new Item(id,"p"+id)),source.ReadTable<Item>(Key(order[1])).OrderBy(static row=>row.Id));
            Assert.Equal([new(1,7),new(2,7),new(3,null)],source.ReadTable<Loose>(Key(order[2])));
        }
        using var stopped=new CancellationTokenSource();
        // 写す途中と、読む途中の取り消し。
        using(var source=new MySqlImportSource(server.Connect(),order,true,stopped.Token)){
            Assert.ThrowsAny<OperationCanceledException>(()=>source.StageForImport(new("",[],""),static ()=>false,(_,_)=>stopped.Cancel(),stopped.Token));
        }
        using var closed=new CancellationTokenSource();
        using(var source=new MySqlImportSource(server.Connect(),order,false,closed.Token)){
            Assert.ThrowsAny<OperationCanceledException>(()=>{foreach(var _ in source.ReadTable<Item>(Key(order[0]))){closed.Cancel();}});
        }
        Assert.ThrowsAny<OperationCanceledException>(()=>new MySqlImportSource(server.Connect(),order,true,stopped.Token));
    }

    [MySqlFact]public async Task MissingReferencesAreCounted(){
        await using var server=await MySqlServer.CreateAsync([],[("schema",["CREATE TABLE a_parent(a int,b varchar(5) COLLATE utf8mb4_0900_as_ci,PRIMARY KEY(a,b))","INSERT INTO a_parent VALUES(1,'k'),(2,'k'),(3,'k')",
            "CREATE TABLE b_child(id int PRIMARY KEY,a int,b varchar(5) COLLATE utf8mb4_0900_as_ci,CONSTRAINT to_parent FOREIGN KEY(a,b) REFERENCES a_parent(a,b))","INSERT INTO b_child VALUES(1,1,'K'),(2,3,'k'),(3,3,NULL),(4,NULL,'none'),(5,2,'k')",
            "CREATE TABLE c_tree(id int PRIMARY KEY,up int,CONSTRAINT to_self FOREIGN KEY(up) REFERENCES c_tree(id))","INSERT INTO c_tree VALUES(1,NULL),(2,1),(3,2)"])]);
        Assert.Empty(server.Failures);
        var (catalog,tables)=await Tables(server);
        var name=catalog.Schemas.Single().Name;
        var key=catalog.Schemas.Single().Tables.Single(static table=>table.Name=="b_child").ForeignKeys.Single();
        var self=catalog.Schemas.Single().Tables.Single(static table=>table.Name=="c_tree").ForeignKeys.Single();
        using var source=new MySqlImportSource(server.Connect(),[tables["a_parent"],tables["b_child"],tables["c_tree"]],true,default);
        source.StageForImport(catalog,static ()=>false,static (_,_)=>{},default);
        Assert.Equal((0L,0L),(source.MissingReferences(name,"b_child",key,default),source.MissingReferences(name,"c_tree",self,default)));
        // 親を1件だけ残す。子の表は、その間に読む。
        using(var parents=source.ReadTable<Parent>(Key(tables["a_parent"])).GetEnumerator()){
            Assert.True(parents.MoveNext());
            Assert.Equal(new(1,"k"),parents.Current);
            Assert.Equal(5,source.ReadTable<Child>(Key(tables["b_child"])).Count());
        }
        source.KeepReadPrefix(default);
        // 大文字と小文字だけが違う参照は、親がある。
        Assert.Equal(2,source.MissingReferences(name,"b_child",key,default));
        // 親をまったく写さなかったときは、NULL の無い子が全部残る。
        using var childOnly=new MySqlImportSource(server.Connect(),[tables["b_child"],tables["a_parent"]],true,default);
        childOnly.StageForImport(catalog,()=>childOnly.CapturedRows==5,static (_,_)=>{},default);
        Assert.Equal(3,childOnly.MissingReferences(name,"b_child",key,default));
    }

    /// <summary>サーバー全体や接続の始めの設定で行が減ったり、値が変わったりしないこと。</summary>
    [MySqlFact]public async Task SettingsOfTheServerDoNotChangeTheRows(){
        await using var server=await MySqlServer.CreateAsync([],[("schema",["CREATE TABLE t(id int PRIMARY KEY,c char(5) COLLATE utf8mb4_0900_bin,at timestamp NULL)","SET time_zone='+00:00'","INSERT INTO t VALUES(1,'a','2024-01-01 00:00:00'),(2,'b',NULL),(3,'c',NULL)"])]);
        Assert.Empty(server.Failures);
        var (_,tables)=await Tables(server);
        using var source=new MySqlImportSource(server.Connect("SET SESSION sql_select_limit=2,time_zone='+09:00',sql_mode='ANSI,PAD_CHAR_TO_FULL_LENGTH',transaction_isolation='READ-COMMITTED'"),tables.Values,false,default);
        Assert.Equal([new RowOfText(1,"a",new(2024,1,1,0,0,0,TimeSpan.Zero)),new(2,"b",null),new(3,"c",null)],source.ReadTable<RowOfText>(Key(tables["t"])).OrderBy(static row=>row.Id));
    }
    private sealed record RowOfText(int Id,string? C,DateTimeOffset? At);

    [MySqlFact]public async Task RowsAndSizesAreMeasured(){
        await using var server=await MySqlServer.CreateAsync([],[("schema",["CREATE TABLE items(id int PRIMARY KEY,note longtext COLLATE utf8mb4_0900_bin,bin longblob)",
            "INSERT INTO items WITH RECURSIVE n(i) AS(SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<500) SELECT i,REPEAT('日',i),X'0102' FROM n","CREATE TABLE nothing(id int PRIMARY KEY)","ANALYZE TABLE items","CREATE VIEW v AS SELECT 1 AS a"])]);
        Assert.Empty(server.Failures);
        var (_,tables)=await Tables(server);
        await using var connection=server.Connect();
        await connection.OpenAsync();
        var rows=await MySqlImportSizer.EstimateRowsAsync(connection,default);
        // 行数は、InnoDB が一部の行を見て決めた目安。
        Assert.Equal(["items","nothing"],rows.Keys.Select(static key=>key.Table).Order(StringComparer.Ordinal));
        Assert.InRange(rows.Single(static row=>row.Key.Table=="items").Value,400,600);
        List<string> done=[];
        var sizes=await MySqlImportSizer.MeasureTablesAsync(connection,tables.Values,done.Add,default);
        Assert.Equal(tables.Values.Select(static table=>table.ObjectName),done);
        Assert.Equal((500L,(17+500*3*2+17+2*2+17)*2+64L),(sizes[tables["items"].ObjectName].MaximumTableRows,sizes[tables["items"].ObjectName].MaximumRowBytes));
        Assert.Equal((0L,0L),(sizes[tables["nothing"].ObjectName].MaximumTableRows,sizes[tables["nothing"].ObjectName].MaximumRowBytes));
    }

    // 目録から、取り込みと同じ道で C# を作り、表と列の対応を得る。
    private static async Task<(DatabaseCatalog Catalog,Dictionary<string,GeneratedTableBinding> Tables)> Tables(MySqlServer server){
        var catalog=await MySqlCatalogReader.ReadAsync((sql,_)=>server.ReadText(sql));
        return (catalog,CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(IViewTranslator.For(catalog))).Tables.ToDictionary(static table=>table.SourceTable));
    }
    private static Seamless.Database.System.Keys.DatabaseObject Key(GeneratedTableBinding table)=>new(table.ObjectName);
}
