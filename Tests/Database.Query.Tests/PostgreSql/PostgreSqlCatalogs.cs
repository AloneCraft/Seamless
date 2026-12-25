using Seamless.Database.PostgreSql;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>PostgreSQL の目録の読み取りを、実物の表で確かめる。型の対応は、実物が無くても確かめられる。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class PostgreSqlCatalogs(ITestOutputHelper output){
    private const string schema="""
        CREATE SCHEMA app;CREATE SCHEMA other;
        CREATE DOMAIN app.code AS varchar(12) NOT NULL DEFAULT 'none';
        CREATE DOMAIN app.long_code AS app.code;
        CREATE DOMAIN app.checked AS integer CHECK(VALUE>0);
        CREATE SCHEMA seamless;CREATE DOMAIN seamless.tinyint AS smallint CHECK(VALUE BETWEEN 0 AND 255);
        CREATE TYPE app.color AS ENUM('red','blue');
        CREATE COLLATION app.anycase(provider=icu,locale='und-u-ks-level2',deterministic=false);
        CREATE SEQUENCE app.shared START 5 INCREMENT 5;
        CREATE SEQUENCE app.unused AS smallint MAXVALUE 100 CYCLE CACHE 10;

        CREATE TABLE app."All Types"(b boolean NOT NULL,i2 smallint,i4 integer,i8 bigint,r real,d double precision,u uuid,dt date,t0 time(0),t time,ts3 timestamp(3),ts timestamp,tz timestamptz(1),
            n numeric(28,10),n0 numeric(9,0),bin bytea,txt text,v varchar(20),v0 varchar,c char(5),code app.code,longer app.long_code,small seamless.tinyint);
        CREATE TABLE app.defaults(id integer GENERATED ALWAYS AS IDENTITY(START WITH 10 INCREMENT BY 2) PRIMARY KEY,serial_no serial,i integer DEFAULT 3,minus bigint DEFAULT -4,n numeric(9,2) DEFAULT 1.5,
            yes boolean DEFAULT true,txt text DEFAULT 'it''s a \ b',nothing text DEFAULT NULL,u uuid DEFAULT gen_random_uuid(),made timestamp DEFAULT now(),shared integer DEFAULT nextval('app.shared'),
            fraction double precision DEFAULT 0.1,code app.code,
            day date DEFAULT '2020-01-02',at timestamp DEFAULT '2026-01-02 03:04:05',late time(3) DEFAULT '03:04:05.678',zoned timestamptz DEFAULT '2026-01-02 03:04:05+09');
        INSERT INTO app.defaults(i) VALUES(1),(2);
        CREATE TABLE app.serials(id bigserial PRIMARY KEY,v text COLLATE "C" NOT NULL);
        ALTER SEQUENCE app.serials_id_seq RESTART WITH 50;
        SELECT setval('app.shared',25);

        CREATE TABLE app.parent(a integer,b varchar(5) COLLATE "C",c integer NOT NULL,note text,PRIMARY KEY(b,a),CONSTRAINT parent_c UNIQUE(c),CONSTRAINT parent_note UNIQUE(note));
        CREATE UNIQUE INDEX parent_strict ON app.parent(note DESC,c) NULLS NOT DISTINCT;
        CREATE INDEX parent_simple ON app.parent(note);
        CREATE INDEX parent_wide ON app.parent(c DESC) INCLUDE(note);
        CREATE INDEX parent_expression ON app.parent(lower(note));
        CREATE UNIQUE INDEX parent_part ON app.parent(c) WHERE c>5;
        CREATE INDEX parent_hash ON app.parent USING hash(c);
        CREATE TABLE app.child(id integer PRIMARY KEY,a integer,b varchar(5) COLLATE "C",c integer CONSTRAINT child_positive CHECK(c>0),up integer REFERENCES app.child ON DELETE SET NULL DEFERRABLE,
            CONSTRAINT child_parent FOREIGN KEY(a,b) REFERENCES app.parent(a,b) ON DELETE CASCADE ON UPDATE SET DEFAULT);
        CREATE TABLE app.refers(id integer PRIMARY KEY,note text,c integer,d integer,
            CONSTRAINT refers_note FOREIGN KEY(note) REFERENCES app.parent(note),CONSTRAINT refers_strict FOREIGN KEY(c,note) REFERENCES app.parent(c,note));
        ALTER TABLE app.child ADD CONSTRAINT child_c FOREIGN KEY(c) REFERENCES app.parent(c) NOT VALID;
        CREATE TABLE app.parted(id integer NOT NULL,v text COLLATE "C",PRIMARY KEY(id)) PARTITION BY RANGE(id);
        CREATE TABLE app.parted_low PARTITION OF app.parted FOR VALUES FROM(0) TO(10);
        CREATE TABLE app.toward(id integer PRIMARY KEY,part integer CONSTRAINT toward_part REFERENCES app.parted);
        CREATE TABLE app.guarded(id integer PRIMARY KEY);ALTER TABLE app.guarded ENABLE ROW LEVEL SECURITY;

        CREATE TABLE app.bad_types(a numeric,b json,c integer[],d app.color,e app.checked,f interval,g text COLLATE app.anycase);
        CREATE TABLE app.computed(a integer,b integer GENERATED ALWAYS AS(a/2) STORED);
        CREATE TABLE app.names(a integer,"A" integer);
        CREATE TABLE app.same(a integer);CREATE TABLE app."Same"(a integer);
        CREATE TABLE app.base(a integer);CREATE TABLE app.derived(b integer) INHERITS(app.base);
        CREATE TABLE app.empty();
        CREATE TABLE app.orphan(id integer PRIMARY KEY,a integer);
        ALTER TABLE app.computed ADD PRIMARY KEY(a);ALTER TABLE app.orphan ADD CONSTRAINT orphan_computed FOREIGN KEY(a) REFERENCES app.computed;

        CREATE VIEW other.v AS SELECT 1 AS a;CREATE MATERIALIZED VIEW other.m AS SELECT 1 AS a;
        CREATE FUNCTION other.f() RETURNS integer LANGUAGE sql RETURN 1;
        CREATE FUNCTION other.g() RETURNS TABLE(a integer) LANGUAGE sql BEGIN ATOMIC SELECT 1;END;
        CREATE PROCEDURE other.p() LANGUAGE sql BEGIN ATOMIC END;
        CREATE FUNCTION other.fire() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RETURN NEW;END';
        CREATE TRIGGER fires BEFORE INSERT ON app.guarded FOR EACH ROW EXECUTE FUNCTION other.fire();
        CREATE RULE ignore AS ON DELETE TO app.guarded DO INSTEAD NOTHING;
        """;

    [PostgreSqlFact,Trait("Category","LivePostgreSql")]
    public async Task TheCatalogKeepsWhatIsTheSameAndExplainsTheRest(){
        await using var server=await PostgreSqlServer.CreateAsync([],[]);
        await server.Run(schema);
        var catalog=await PostgreSqlCatalogReader.ReadAsync(async (sql,_)=>await server.ReadText(sql));
        foreach(var issue in catalog.ImportIssues){output.WriteLine($"{issue.Code} {issue.Schema}.{issue.Name} {issue.Column} {issue.Difference}");}
        Assert.Equal("Ordinal",catalog.DefaultCollation);
        Assert.Equal(SqlDialect.PostgreSql,catalog.SqlOrigin!.Dialect);
        var tables=catalog.Schemas.Single(static item=>item.Name=="app").Tables.ToDictionary(static table=>table.Name);
        var other=catalog.Schemas.Single(static item=>item.Name=="other");
        Assert.Equal("v",Assert.Single(other.Views).Name);
        Assert.Equal(["f","g","p"],other.Routines.Select(static routine=>routine.Name));
        Assert.Equal(["All Types","child","defaults","derived","guarded","orphan","parent","parted","refers","serials","toward"],tables.Keys.Order(StringComparer.Ordinal));

        // 型
        Assert.Equal(["b:bit","i2:smallint?","i4:int?","i8:bigint?","r:real?","d:float?","u:uniqueidentifier?","dt:date?","t0:time(0)?","t:time(6)?","ts3:datetime2(3)?","ts:datetime2(6)?","tz:datetimeoffset(1)?",
            "n:decimal(28,10)?","n0:decimal(9,0)?","bin:varbinary?","txt:nvarchar? Ordinal","v:nvarchar(20)? Ordinal","v0:nvarchar? Ordinal","c:nchar(5)? Latin1_General_BIN2",
            "code:nvarchar(12) Ordinal","longer:nvarchar(12) Ordinal","small:tinyint?"],tables["All Types"].Columns.Select(static column=>column.Name+":"+Text(column.Type)));

        // 番号と既定値
        var defaults=tables["defaults"].Columns.ToDictionary(static column=>column.Name);
        Assert.Equal((true,10m,2m,(decimal?)12m),Identity(defaults["id"]));
        Assert.Equal((true,50m,1m,(decimal?)null),Identity(tables["serials"].Columns[0]));
        Assert.Equal(["serial_no=NEXT VALUE FOR [app].[defaults_serial_no_seq]","i=(3)","minus=(-(4))","n=(1.5)","yes=(1)",@"txt=N'it''s a \ b'","u=newid()","made=sysdatetime()","shared=NEXT VALUE FOR [app].[shared]","code=N'none'",
            "day='2020-01-02'","at='2026-01-02 03:04:05'","late='03:04:05.678'","zoned='2026-01-01 18:04:05 +00:00'"],
            defaults.Values.Where(static column=>column.DefaultDefinition is not null).Select(static column=>column.Name+"="+column.DefaultDefinition));
        Assert.Equal(["defaults_serial_no_seq int 1 1 now 2 last 2","shared bigint 5 5 now 25 last 25","unused smallint 1 1 now 1 last  cycle cache 10"],catalog.ImportedSqlSequences!.Select(static item=>
            $"{item.Name} {item.Options!.TypeName} {item.Options.Start} {item.Options.Increment} now {item.Position!.Current} last {item.Position.Last}{(item.Options.Cycle?" cycle":"")}{(item.Options.CacheSize is{} size?" cache "+size:"")}"));

        // 制約と索引
        var parent=tables["parent"];
        Assert.Equal(["b","a"],parent.PrimaryKey!.Columns.Select(static column=>column.Name));
        Assert.Equal("parent_c",Assert.Single(parent.UniqueKeys).Name);
        Assert.Equal(new SecondaryIndexCatalog("parent_simple","note"),Assert.Single(parent.SecondaryIndexes));
        Assert.Equal(["parent_strict True note-,c ","parent_wide False c- note"],parent.AdditionalIndexes!.Select(static index=>
            $"{index.Name} {index.Definition!.IsUnique} {string.Join(",",index.Definition.Keys.Select(static key=>key.Name+(key.IsDescending?"-":"")))} {string.Join(",",index.Definition.IncludedColumns)}"));
        Assert.Equal(["child_c parent c>c NO_ACTION NO_ACTION True","child_parent parent a>a,b>b CASCADE SET_DEFAULT False","child_up_fkey child up>id SET_NULL NO_ACTION False","toward_part parted part>id NO_ACTION NO_ACTION False",
            "refers_strict parent c>c,note>note NO_ACTION NO_ACTION False"],tables["child"].ForeignKeys.Concat(tables["toward"].ForeignKeys).Concat(tables["refers"].ForeignKeys).Select(static key=>
            $"{key.Name} {key.ReferencedTable} {string.Join(",",key.Columns.Select(static pair=>pair.Column+">"+pair.ReferencedColumn))} {key.DeleteAction} {key.UpdateAction} {key.IsNotTrusted}"));

        // 取り込まない物には、必ず理由がある。
        Assert.Equal(["CONSTRAINT orphan_computed","CONSTRAINT parent_note","CONSTRAINT refers_note","DEFAULT defaults","DEFAULT_TIME defaults","DEFERRABLE child_up_fkey",
            "FUNCTION fire","INDEX parent_expression","INDEX parent_hash","INDEX parent_part","OBJECT fires","OBJECT ignore","OBJECT m","PARTITIONS parted","ROW_SECURITY guarded",
            "TABLE Same","TABLE bad_types","TABLE base","TABLE computed","TABLE empty","TABLE names","TABLE same"],
            catalog.ImportIssues.Select(static issue=>issue.Code["POSTGRESQL_".Length..]+" "+issue.Name).Order(StringComparer.Ordinal));
        var refused=catalog.ImportIssues.Single(static issue=>issue.Name=="bad_types").Difference;
        foreach(var column in "abcdefg"){Assert.Contains($"列 {column}",refused,StringComparison.Ordinal);}

        // 読んだ目録から、取り込みの C# を作れること。
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(IViewTranslator.For(catalog)));
        Assert.NotEmpty(generated.Files);
        foreach(var issue in generated.Compatibility.Except(catalog.ImportIssues)){output.WriteLine($"C# {issue.Code} {issue.Name} {issue.Column} {issue.Difference}");}
    }

    /// <summary>既定の並べ方が言語ごとの順のとき、並び順の違いを知らせること。</summary>
    [PostgreSqlFact,Trait("Category","LivePostgreSql")]
    public async Task LinguisticOrderIsExplained(){
        await using var server=await PostgreSqlServer.CreateAsync([],[]);
        await server.Run("""CREATE TABLE dbo.t(a text,b text COLLATE "und-x-icu",c text COLLATE ucs_basic,d integer);""");
        var catalog=await PostgreSqlCatalogReader.ReadAsync(async (sql,_)=>await server.ReadText(sql));
        var issue=Assert.Single(catalog.ImportIssues);
        Assert.Equal("POSTGRESQL_TEXT_ORDER",issue.Code);
        Assert.StartsWith("列 b は、",issue.Difference,StringComparison.Ordinal);
    }

    /// <summary>SQL を訳す部品の無い製品でも、表は取り込めること。ビュー、関数、手続きは、理由を付けて外すこと。</summary>
    [Fact,Trait("Category","Unit")]
    public void TablesAreImportedWithoutATranslator(){
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        ColumnCatalog[] columns=[new(0,"Id",integer,false)];
        var catalog=new DatabaseCatalog("Other",[new("app",[new("Items",columns,new("PK_Items",[new("Id",false)]))],[new("AllItems",columns,null,"SELECT ID FROM ITEMS")],[
            new("app","One",RoutineKind.ScalarFunction,integer,[],[],"RETURN 1",false,0,1),
            new("app","Rows",RoutineKind.TableFunction,null,[],columns,"RETURN QUERY",false,1,0),
            new("app","Work",RoutineKind.StoredProcedure,null,[],[],"BEGIN NULL; END;",true,0,0)])],"Ordinal"){SqlOrigin=new("Other",SqlDialect.Oracle)};
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(new MissingTranslator(SqlDialect.Oracle)));
        foreach(var issue in generated.Compatibility){output.WriteLine($"{issue.Code} {issue.Name} {issue.Difference}");}
        Assert.Equal("Items",Assert.Single(generated.Tables).SourceTable);
        Assert.Empty(generated.Views);
        foreach(var name in new[]{"AllItems","One","Rows","Work"}){
            Assert.Contains(generated.Compatibility,issue=>issue.Name==name&&issue.Difference.Contains("Oracle の SQL を C# へ変換する部品がまだ無い",StringComparison.Ordinal));
        }
    }

    /// <summary>対応する型の境目。PostgreSQL は要らない。</summary>
    [Theory,Trait("Category","Unit")]
    [InlineData("varchar",4004,"nvarchar(4000)? Ordinal")]
    [InlineData("varchar",4005,null)]
    [InlineData("bpchar",4005,null)]
    [InlineData("bpchar",-1,null)]
    [InlineData("numeric",-1,null)]
    [InlineData("numeric",(28<<16|28)+4,"decimal(28,28)?")]
    [InlineData("numeric",(29<<16)+4,null)]
    [InlineData("numeric",(5<<16|0x7fe)+4,null)]
    [InlineData("numeric",(2<<16|5)+4,null)]
    [InlineData("money",-1,null)]
    [InlineData("jsonb",-1,null)]
    [InlineData("timetz",-1,null)]
    [InlineData("name",-1,null)]
    public void TypesAtTheLimits(string name,int modifier,string? expected){
        var type=PostgreSqlTypes.Map(name,modifier,true,out var reason);
        output.WriteLine(reason??"");
        Assert.Equal(expected,type is null?null:Text(type));
        Assert.Equal(expected is null,reason is not null);
    }

    /// <summary>同じ値になると言えない既定値は、読まないこと。PostgreSQL は要らない。</summary>
    [Theory,Trait("Category","Unit")]
    [InlineData("int4","'-1'::integer","(-(1))")]
    [InlineData("int4","'-1'::integer + 1",null)]
    [InlineData("int4","1.5",null)]
    [InlineData("int8","9999999999","(9999999999)")]
    [InlineData("int4","(1 + 2)",null)]
    [InlineData("bool","false","(0)")]
    [InlineData("bool","1",null)]
    [InlineData("text","'a'::text","N'a'")]
    [InlineData("text","'a'::text || 'b'::text",null)]
    [InlineData("text","E'a\\\\b'::text",null)]
    [InlineData("text","CURRENT_USER",null)]
    [InlineData("timestamp","now()",null)]
    [InlineData("date","'2020-01-01'::date","'2020-01-01'")]
    [InlineData("date","'2020-01-01 00:00:00'::timestamp without time zone",null)]
    [InlineData("date","'infinity'::date",null)]
    [InlineData("date","'0044-03-15 BC'::date",null)]
    [InlineData("date","'01/02/2020'::date",null)]
    [InlineData("date","'10000-01-01'::date",null)]
    [InlineData("timestamp","'2026-01-02 03:04:05'::timestamp without time zone","'2026-01-02 03:04:05'")]
    [InlineData("timestamp","'2026-01-02 03:04:05.120000'::timestamp without time zone","'2026-01-02 03:04:05.12'")]
    [InlineData("timestamp","'2026-01-02'::date","'2026-01-02 00:00:00'")]
    [InlineData("timestamp","'2026-01-02 03:04:05+00'::timestamp with time zone",null)]
    [InlineData("timestamp","'-infinity'::timestamp without time zone",null)]
    [InlineData("time","'03:04:05.5'::time without time zone","'03:04:05.5'")]
    [InlineData("time","'24:00:00'::time without time zone",null)]
    [InlineData("timestamptz","'2026-01-02 03:04:05+00'::timestamp with time zone","'2026-01-02 03:04:05 +00:00'")]
    [InlineData("timestamptz","'2026-01-02 03:04:05+09'::timestamp with time zone",null)]
    [InlineData("float8","0.1",null)]
    [InlineData("text","NULL::text","NULL")]
    public void DefaultsWithTheSameValue(string type,string sql,string? expected)=>
        Assert.Equal(expected,PostgreSqlTypes.Default(sql,PostgreSqlTypes.Map(type,-1,true,out _)!)?.ToSql());

    [Fact,Trait("Category","Unit")]
    public void DefaultsFinerThanTheColumnAreRefused(){
        var seconds=PostgreSqlTypes.Map("timestamp",0,true,out _)!;
        Assert.Equal("'2026-01-02 03:04:05'",PostgreSqlTypes.Default("'2026-01-02 03:04:05'::timestamp without time zone",seconds)?.ToSql());
        Assert.Null(PostgreSqlTypes.Default("'2026-01-02 03:04:05.5'::timestamp without time zone",seconds));
    }

    private static (bool,decimal,decimal,decimal?) Identity(ColumnCatalog column)=>(column.IsIdentity,column.IdentitySeed,column.IdentityIncrement,column.InitialIdentityValue);
    private static string Text(DatabaseType type)=>type.SqlTypeName+(type.Precision is{} precision?$"({precision},{type.Scale})":type.Scale is{} scale?$"({scale})":type.MaximumLength is{} length&&type.Kind==DatabaseTypeKind.String?$"({length})":"")
        +(type.IsNullable?"?":"")+(type.Collation is{} collation?" "+collation:"");
}
