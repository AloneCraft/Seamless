using Seamless.Database.MySql;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Xunit.Abstractions;

namespace Database.Verification.Tests.MySql;

/// <summary>MySQL の目録の読み取りを、実物の表で確かめる。型の対応は、実物が無くても確かめられる。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class MySqlCatalogs(ITestOutputHelper output){
    private static readonly string[] schema=[
        """
        CREATE TABLE `all types`(b bit(1) NOT NULL,t1 tinyint(1),t tinyint,tu tinyint unsigned,s smallint,su smallint unsigned,m mediumint,i int,iu int unsigned zerofill,l bigint,lu bigint unsigned,y year,
            f float,d double,d2 double(9,2),n decimal(28,10),n0 decimal(9,0) unsigned,dt date,tm time,tm6 time(6),at datetime,at3 datetime(3),stamp timestamp(6) NULL,
            c char(5),v varchar(20),v1 varchar(4000),tt tinytext,txt text,big longtext,bin binary(16),vb varbinary(20),tb tinyblob,blo blob,lb longblob)
        """,
        """
        CREATE TABLE texts(ai varchar(5) COLLATE utf8mb4_0900_ai_ci,asci varchar(5) COLLATE utf8mb4_0900_as_ci,ascs varchar(5) COLLATE utf8mb4_0900_as_cs,ja varchar(5) COLLATE utf8mb4_ja_0900_as_cs,
            exact varchar(5) COLLATE utf8mb4_0900_bin,padded varchar(5) COLLATE utf8mb4_bin,sj varchar(5) COLLATE cp932_bin)
        """,
        """
        CREATE TABLE defaults(id bigint unsigned AUTO_INCREMENT PRIMARY KEY,i int DEFAULT 3,minus bigint DEFAULT -4,n decimal(9,2) DEFAULT 1.5,yes bit(1) DEFAULT b'1',txt varchar(20) COLLATE utf8mb4_0900_bin DEFAULT 'it''s a \\ b',
            nothing int DEFAULT NULL,z int(5) unsigned zerofill DEFAULT 7,u bigint unsigned DEFAULT 18446744073709551615,mark varchar(10) COLLATE utf8mb4_0900_bin DEFAULT '?😀日本',f double DEFAULT 0.1,made datetime DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
            word varchar(5) COLLATE utf8mb4_0900_bin DEFAULT (upper('a')),hidden int INVISIBLE,day date DEFAULT '2024-01-01')
        """,
        "INSERT INTO defaults(i) VALUES(1),(2)",
        "CREATE TABLE fresh(id int AUTO_INCREMENT PRIMARY KEY)",
        "CREATE TABLE moved(id smallint AUTO_INCREMENT PRIMARY KEY) AUTO_INCREMENT=50",
        """
        CREATE TABLE parent(a int NOT NULL,b varchar(5) COLLATE utf8mb4_0900_bin NOT NULL,c int NOT NULL,note varchar(20) COLLATE utf8mb4_0900_bin,PRIMARY KEY(b,a),UNIQUE parent_c(c),UNIQUE parent_down(c DESC,a),UNIQUE parent_note(note),
            KEY parent_simple(note),KEY parent_wide(c DESC,note),KEY parent_start(note(3)),KEY parent_expression((lower(note))),FULLTEXT parent_words(note))
        """,
        """
        CREATE TABLE child(id int PRIMARY KEY,a int,b varchar(5) COLLATE utf8mb4_0900_bin,c int,up int,note varchar(20) COLLATE utf8mb4_0900_bin,CONSTRAINT child_positive CHECK(c>0),
            CONSTRAINT child_parent FOREIGN KEY(b,a) REFERENCES parent(b,a) ON DELETE CASCADE ON UPDATE SET NULL,CONSTRAINT child_c FOREIGN KEY(c) REFERENCES parent(c),
            CONSTRAINT child_up FOREIGN KEY(up) REFERENCES child(id) ON DELETE RESTRICT,CONSTRAINT child_note FOREIGN KEY(note) REFERENCES parent(note))
        """,
        "CREATE TABLE starts(v varchar(20) COLLATE utf8mb4_0900_bin NOT NULL,PRIMARY KEY(v(3)))",
        "CREATE TABLE parted(id int PRIMARY KEY) PARTITION BY RANGE(id)(PARTITION low VALUES LESS THAN(10),PARTITION high VALUES LESS THAN MAXVALUE)",

        "CREATE TABLE bad_types(a decimal(29,0),b json,c enum('x','y'),d set('x','y'),e bit(8),f point,g varchar(4001) COLLATE utf8mb4_0900_bin,h varchar(5) COLLATE utf8mb4_general_ci,i varchar(5) COLLATE utf8mb4_unicode_520_ci,j varbinary(8001))",
        "CREATE TABLE computed(a int PRIMARY KEY,b int AS(a DIV 2) STORED)",
        "CREATE TABLE formulas(a int PRIMARY KEY,n int NOT NULL,b int AS(a+1) STORED,c decimal(12,2) AS(a*1.5),d int AS(n*2) NOT NULL)",
        "CREATE TABLE old(a int) ENGINE=MyISAM",
        "CREATE TABLE orphan(id int PRIMARY KEY,a int,CONSTRAINT orphan_computed FOREIGN KEY(a) REFERENCES computed(a))",
        "CREATE VIEW v AS SELECT '?😀日本' AS a",
        "CREATE FUNCTION f() RETURNS int DETERMINISTIC RETURN CHAR_LENGTH('a\\\\''?😀')",
        "CREATE PROCEDURE p() SELECT 1 a",
        "CREATE TRIGGER fires BEFORE INSERT ON fresh FOR EACH ROW SET @a=1",
        "CREATE EVENT late ON SCHEDULE AT '2037-01-01' DO SET @a=1"
    ];

    [MySqlFact]public async Task TheCatalogKeepsWhatIsTheSameAndExplainsTheRest(){
        await using var server=await MySqlServer.CreateAsync([],[("schema",schema)]);
        Assert.Empty(server.Failures);
        var catalog=await MySqlCatalogReader.ReadAsync((sql,_)=>server.ReadText(sql));
        foreach(var issue in catalog.ImportIssues){output.WriteLine($"{issue.Code} {issue.Name} {issue.Column} {issue.Difference}");}
        Assert.Equal(SqlDialect.MySql,catalog.SqlOrigin!.Dialect);
        Assert.Equal("Latin1_General_100_CI_AI_NOPAD",catalog.DefaultCollation);
        var tables=Assert.Single(catalog.Schemas).Tables.ToDictionary(static table=>table.Name);
        Assert.Equal(["all types","child","defaults","formulas","fresh","moved","orphan","parent","parted","starts","texts"],tables.Keys.Order(StringComparer.Ordinal));

        // 型
        Assert.Equal(["b:bit","t1:smallint?","t:smallint?","tu:tinyint?","s:smallint?","su:int?","m:int?","i:int?","iu:bigint?","l:bigint?","lu:decimal(20,0)?","y:smallint?","f:real?","d:float?","d2:float?","n:decimal(28,10)?","n0:decimal(9,0)?",
            "dt:date?","tm:time(0)?","tm6:time(6)?","at:datetime2(0)?","at3:datetime2(3)?","stamp:datetimeoffset(6)?","c:nvarchar(5)?","v:nvarchar(20)?","v1:nvarchar(4000)?","tt:nvarchar(255)?","txt:nvarchar?","big:nvarchar?",
            "bin:binary(16)?","vb:varbinary(20)?","tb:varbinary(255)?","blo:varbinary?","lb:varbinary?"],tables["all types"].Columns.Select(static column=>column.Name+":"+Text(column.Type)));
        Assert.Equal(["Latin1_General_100_CI_AI_NOPAD","Latin1_General_100_CI_AS_NOPAD","Latin1_General_100_CS_AS_KS_WS_NOPAD","Japanese_CS_AS_WS_NOPAD","Ordinal","Latin1_General_BIN2","Latin1_General_BIN2"],tables["texts"].Columns.Select(static column=>column.Type.Collation));

        // 番号と既定値
        Assert.Equal((true,1m,1m,(decimal?)2m),Identity(tables["defaults"].Columns[0]));
        Assert.Equal((true,1m,1m,(decimal?)null),Identity(tables["fresh"].Columns[0]));
        Assert.Equal((true,1m,1m,(decimal?)49m),Identity(tables["moved"].Columns[0]));
        Assert.Equal(["i=(3)","minus=(-(4))","n=(1.50)","yes=(1)",@"txt=N'it''s a \ b'","z=(7)","u=(18446744073709551615)","mark=N'?😀日本'"],
            tables["defaults"].Columns.Where(static column=>column.DefaultDefinition is not null).Select(static column=>column.Name+"="+column.DefaultDefinition));

        Assert.Equal(["b ([a]+(1)) True True","c ([a]*(1.5)) False True","d ([n]*(2)) False False"],tables["formulas"].Columns.Where(static column=>column.ComputedDefinition is not null).Select(static column=>$"{column.Name} {column.ComputedDefinition} {column.IsComputedPersisted} {column.Type.IsNullable}"));

        // 制約と索引
        var parent=tables["parent"];
        Assert.Equal(["b","a"],parent.PrimaryKey!.Columns.Select(static column=>column.Name));
        Assert.Equal("PK_parent",parent.PrimaryKey.Name);
        Assert.Null(tables["starts"].PrimaryKey);
        Assert.Equal(new SecondaryIndexCatalog("parent_simple","note"),Assert.Single(parent.SecondaryIndexes));
        Assert.Equal(["parent_c True c","parent_down True c-,a","parent_wide False c-,note"],parent.AdditionalIndexes!.Select(static index=>
            $"{index.Name} {index.Definition!.IsUnique} {string.Join(",",index.Definition.Keys.Select(static key=>key.Name+(key.IsDescending?"-":"")))}"));
        Assert.Equal(["child_c parent c>c NO_ACTION NO_ACTION","child_parent parent b>b,a>a CASCADE SET_NULL","child_up child up>id NO_ACTION NO_ACTION"],tables["child"].ForeignKeys.Select(static key=>
            $"{key.Name} {key.ReferencedTable} {string.Join(",",key.Columns.Select(static pair=>pair.Column+">"+pair.ReferencedColumn))} {key.DeleteAction} {key.UpdateAction}"));

        var (kept,routines)=(catalog.Schemas[0].Views,catalog.Schemas[0].Routines);
        Assert.Equal("child_positive [c]>0",string.Join("|",tables["child"].CheckConstraints.Select(static check=>check.Name+" "+check.Definition)));
        Assert.Contains("SELECT N'?😀日本' ",Assert.Single(kept).Definition,StringComparison.Ordinal);
        Assert.Equal(["f","p"],routines.Select(static routine=>routine.Name));
        Assert.Contains(@"N'a\''?😀'",routines[0].Definition,StringComparison.Ordinal);

        // 取り込まない物と、動きの変わる物には、必ず理由がある。
        Assert.Equal(["CHAR_SPACES all types","COMPUTED_RANGE formulas","CONSTRAINT child_note","CONSTRAINT orphan_computed","DEFAULT defaults","DEFAULT defaults","DEFAULT defaults","DEFAULT defaults","INDEX PRIMARY",
            "INDEX parent_expression","INDEX parent_note","INDEX parent_start","INDEX parent_words","INVISIBLE defaults","OBJECT fires","OBJECT late","ON_UPDATE defaults","PARTITIONS parted",
            "TABLE bad_types","TABLE computed","TABLE old","TEXT_LENGTH f","TEXT_ORDER all types","TEXT_ORDER texts","TEXT_ORDER texts","TEXT_ORDER texts","WIDER all types","WIDER defaults"],
            catalog.ImportIssues.Select(static issue=>issue.Code["MYSQL_".Length..]+" "+issue.Name).Order(StringComparer.Ordinal));
        var refused=catalog.ImportIssues.Single(static issue=>issue.Name=="bad_types").Difference;
        foreach(var column in "abcdefghij"){Assert.Contains($"列 {column} ",refused,StringComparison.Ordinal);}
        var wide=catalog.ImportIssues.Single(static issue=>issue is{Name:"all types",Code:"MYSQL_WIDER"}).Difference;
        Assert.Equal(["t1","t","su","m","iu","lu","y","d2","n0","tt","txt","blo"],tables["all types"].Columns.Select(static column=>column.Name).Where(name=>wide.Contains(" "+name+" (",StringComparison.Ordinal)));

        // 読んだ目録から、取り込みの C# を作れること。
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(IViewTranslator.For(catalog)));
        Assert.Equal(11,generated.Tables.Count);
        foreach(var issue in generated.Compatibility.Except(catalog.ImportIssues)){output.WriteLine($"C# {issue.Code} {issue.Name} {issue.Column} {issue.Difference}");}
    }

    /// <summary>古い照合順序の表を断る理由が、実物の動きと合い、書いてあるとおりに直せば取り込めること。</summary>
    [MySqlFact]public async Task OldCollationsAreExplainedAndCanBeConverted(){
        await using var server=await MySqlServer.CreateAsync([],[("schema",[
            "CREATE TABLE people(id int PRIMARY KEY,name varchar(20) COLLATE utf8mb4_general_ci,memo text COLLATE utf8mb4_general_ci)",
            "CREATE TABLE `odd``name`(id int PRIMARY KEY,v varchar(20) COLLATE utf8mb4_unicode_ci)",
            "CREATE TABLE cased(id int PRIMARY KEY,v varchar(20) CHARACTER SET latin1 COLLATE latin1_general_cs)",
            "CREATE TABLE mixed(id int PRIMARY KEY,v varchar(20) CHARACTER SET cp932,w varchar(20) COLLATE utf8mb4_bin)",
            "CREATE TABLE several(id int PRIMARY KEY,j json,v varchar(20) COLLATE utf8mb4_general_ci)",
            "CREATE VIEW reads_people AS SELECT id FROM people"])]);
        var issues=(await MySqlCatalogReader.ReadAsync((sql,_)=>server.ReadText(sql))).ImportIssues;
        foreach(var issue in issues){output.WriteLine($"{issue.Name}\n  違い {issue.Difference}\n  対応 {string.Join(" / ",issue.Workarounds.Select(static item=>item.Description+" "+item.Draft))}");}
        CompatibilityIssue Of(string name)=>issues.Single(issue=>issue.Name==name);
        Assert.Equal("この表は取り込みません。列 name、memo は、文字の比べ方(照合順序 utf8mb4_general_ci)が、取り込んだ後に使える物と違います。たとえば、元の DB は「は」と「ハ」を別の文字としますが、取り込むと同じ文字とみなされます。"
            +"そのまま取り込むと、検索や集計の答えが、エラーも出ずに変わることがあります。",Of("people").Difference);
        Assert.Equal("取り込むには、元の DB の写しを作り、列 name、memo の照合順序を utf8mb4_0900_ai_ci に変えてから、もう一度取り込んでください。変えると、同じとみなす文字が変わります。検索の結果と、値の重なりを断る決まり(主キーなど)を確かめてください。 変える SQL: ALTER TABLE `people` CONVERT TO CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci;",
            Assert.Single(Of("people").Workarounds).Description);
        Assert.Contains("people を取り込まないため",Of("reads_people").Difference,StringComparison.Ordinal);
        // 変えなくてよい列があるときは、表ごと変える文を出さない。ほかの理由もあるときは、直せば取り込めるとは言わない。
        Assert.Null(Assert.Single(Of("mixed").Workarounds).Draft);
        Assert.Empty(Of("several").Workarounds);
        // 知らせに書いた例が、実物と、取り込んだ後の比べ方の両方で本当であること。
        var after=SqlCollation.Get("Latin1_General_100_CI_AI_NOPAD");
        foreach(var (collation,left,right,same) in new[]{("utf8mb4_general_ci","は","ハ",false),("utf8mb3_general_ci","は","ハ",false),("utf8mb4_unicode_ci","🍣","🍺",true),("utf8mb4_unicode_520_ci","abc","abc ",true),("utf8mb3_unicode_ci","abc","abc ",true),
            ("cp932_japanese_ci","abc","abc ",true),("latin1_swedish_ci","abc","abc ",true),("latin1_general_cs","abc","abc ",true)}){
            Assert.Contains($"「{left}」と",MySqlTypes.Unmatched(collation),StringComparison.Ordinal);
            var charset=collation[..collation.IndexOf('_')];
            Assert.Equal((collation,same?"1":"0"),(collation,await server.ReadText($"SELECT CAST(CONVERT({MySqlServer.TextValue(left)} USING {charset}) COLLATE {collation}=CONVERT({MySqlServer.TextValue(right)} USING {charset}) COLLATE {collation} AS char)")));
            Assert.Equal((collation,!same),(collation,after.Compare(left,right)==0));
        }
        // 書いてある文を流すと、取り込める。
        string[] drafts=[..issues.SelectMany(static issue=>issue.Workarounds).Select(static item=>item.Draft).OfType<string>()];
        Assert.Equal(3,drafts.Length);
        await server.Run(drafts);
        Assert.Equal(["mixed","several"],(await MySqlCatalogReader.ReadAsync((sql,_)=>server.ReadText(sql))).ImportIssues.Where(static issue=>issue.Code=="MYSQL_TABLE").Select(static issue=>issue.Name).Order(StringComparer.Ordinal));
    }

    /// <summary>表の無い DB と、列の多い DB を、取り違えずに読むこと。</summary>
    [MySqlFact]public async Task EmptyAndLargeCatalogsAreRead(){
        await using var empty=await MySqlServer.CreateAsync([],[]);
        Assert.Empty((await MySqlCatalogReader.ReadAsync((sql,_)=>empty.ReadText(sql))).Schemas);
        await using var large=await MySqlServer.CreateAsync([],[("schema",[..Enumerable.Range(0,40).Select(static table=>$"CREATE TABLE t{table}({string.Join(",",Enumerable.Range(0,100).Select(static column=>$"c{column} int"))})")])]);
        Assert.Equal(4000,(await MySqlCatalogReader.ReadAsync((sql,_)=>large.ReadText(sql))).Schemas.Single().Tables.Sum(static table=>table.Columns.Count));
    }

    /// <summary>対応しない接続先と、全部は読めなかった目録を断ること。MySQL は要らない。</summary>
    [Theory,Trait("Category","Unit")]
    [InlineData("""{"Name":"a","Version":"10.11.6-MariaDB","Collation":"utf8mb4_bin","Increment":1,"Offset":1}""","MariaDB")]
    [InlineData("""{"Name":"a","Version":"5.7.44-log","Collation":"utf8mb4_bin","Increment":1,"Offset":1}""","5.7.44")]
    [InlineData("""{"Name":null,"Version":"8.4.13","Collation":"utf8mb4_bin","Increment":1,"Offset":1}""","DB を選んで")]
    [InlineData("""{"Name":"a","Version":"8.4.13","Collation":"utf8mb4_bin","Increment":1,"Offset":1}""","max_allowed_packet")]
    public async Task UnreadableServersAreRefused(string database,string expected){
        var first=true;
        var error=await Assert.ThrowsAnyAsync<Exception>(()=>MySqlCatalogReader.ReadAsync((_,_)=>{
            var answer=first?database:"""{"Count":-1}""";
            first=false;
            return Task.FromResult(answer);
        }));
        Assert.Contains(expected,error.Message,StringComparison.Ordinal);
    }

    /// <summary>番号の始めと増え方は、サーバー全体の設定で決まること。MySQL は要らない。</summary>
    [Theory,Trait("Category","Unit")]
    [InlineData(1,1,1,1,1,null)]
    [InlineData(1,1,8,1,1,7)]
    [InlineData(10,3,1,3,10,null)]
    [InlineData(10,3,4,3,10,3)]
    [InlineData(10,3,13,3,10,3)]
    [InlineData(10,3,14,3,10,13)]
    [InlineData(5,7,1,1,5,null)]
    public async Task NumbersFollowTheServer(int increment,int offset,int next,int seed,int step,int? last){
        string[] answers=[$$"""{"Name":"a","Version":"8.4.13","Collation":"utf8mb4_bin","Increment":{{increment}},"Offset":{{offset}}}""",
            $$"""{"Count":1,"Rows":[{"Name":"t","Engine":"InnoDB","Next":{{next}},"Options":""}]}""",
            """{"Count":1,"Rows":[{"Table":"t","Number":1,"Name":"id","Type":"int","Declared":"int","Nullable":"NO","Extra":"auto_increment"}]}"""];
        var index=0;
        var catalog=await MySqlCatalogReader.ReadAsync((_,_)=>Task.FromResult(index<answers.Length?answers[index++]:"""{"Count":0,"Rows":null}"""));
        Assert.Equal((true,(decimal)seed,(decimal)step,(decimal?)last),Identity(catalog.Schemas.Single().Tables.Single().Columns.Single()));
    }

    /// <summary>同じ値になると言えない既定値は、読まないこと。MySQL は要らない。</summary>
    [Theory,Trait("Category","Unit")]
    [InlineData("int","-1","(-(1))")]
    [InlineData("bigint","9999999999","(9999999999)")]
    [InlineData("int","00007","(7)")]
    [InlineData("decimal","0.50","(0.50)")]
    [InlineData("bit","b'0'","(0)")]
    [InlineData("bit","1",null)]
    [InlineData("varchar","","N''")]
    [InlineData("varchar","NULL","N'NULL'")]
    [InlineData("double","0.1",null)]
    [InlineData("date","2024-01-01",null)]
    [InlineData("binary","0x61",null)]
    public void DefaultsWithTheSameValue(string type,string text,string? expected)=>
        Assert.Equal(expected,MySqlTypes.Default(text,MySqlTypes.Map(new(type,type,Length:10,Precision:type=="bit"?1:9,Collation:"utf8mb4_0900_bin"),true,out _,out _)!)?.ToSql());

    private static (bool,decimal,decimal,decimal?) Identity(ColumnCatalog column)=>(column.IsIdentity,column.IdentitySeed,column.IdentityIncrement,column.InitialIdentityValue);
    private static string Text(DatabaseType type)=>type.SqlTypeName+(type.Precision is{} precision?$"({precision},{type.Scale})":type.Scale is{} scale?$"({scale})":type.MaximumLength is{} length&&type.Kind is(DatabaseTypeKind.String or DatabaseTypeKind.Binary)?$"({length})":"")
        +(type.IsNullable?"?":"");
}
