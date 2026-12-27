using System.Data.Common;
using System.Globalization;
using Oracle.ManagedDataAccess.Client;
using Seamless.Database;
using Seamless.Database.Oracle;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>Oracle の目録と行の読み取りを、実物の表で確かめる。作った利用者は、試験の終わりに消す。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class OracleImports(ITestOutputHelper output){
    /// <summary>利用者の DB の検査は、本体が参照する部品を、その先まで全部求める。Oracle の部品は、入れていない任意の部品(Azure 用など)を参照する。</summary>
    [Fact,Trait("Category","Unit")]
    public void TheDatabaseLibraryDoesNotReferenceTheOracleClient()=>Assert.DoesNotContain(typeof(OracleExporter).Assembly.GetReferencedAssemblies(),static name=>name.Name!.StartsWith("Oracle.",StringComparison.Ordinal));

    // ---- 取り込み元 ----
    /// <summary>1つの試験の取り込み元。表の持ち主の利用者を作り、終わったら消す。</summary>
    private sealed class Origin:IAsyncDisposable{
        internal string Name{get;}="seamless_"+Guid.NewGuid().ToString("N");
        private readonly OracleConnection connection=Connect();
        private bool created;
        /// <summary>製品と同じ設定の命令。</summary>
        internal static DbCommand Command(DbConnection connection)=>new OracleCommand(null,(OracleConnection)connection){BindByName=true,InitialLONGFetchSize=-1,InitialLOBFetchSize=-1};
        internal static OracleConnection Connect(){
            var settings=new OracleConnectionStringBuilder(Environment.GetEnvironmentVariable(OracleFactAttribute.Variable)!){Pooling=false};
            var result=new OracleConnection(settings.ConnectionString);
            try{result.Open();}catch{
                result.Dispose();
                throw;
            }
            return result;
        }
        /// <summary>閉じた接続。行の読み取りは、自分で開いて閉じる。</summary>
        internal static OracleConnection Closed()=>new(new OracleConnectionStringBuilder(Environment.GetEnvironmentVariable(OracleFactAttribute.Variable)!){Pooling=false}.ConnectionString);
        internal static async Task<Origin> CreateAsync(params string[] statements){
            var result=new Origin();
            try{
                result.Run("CREATE USER \""+result.Name+"\" NO AUTHENTICATION");
                result.created=true;
                result.Run("GRANT UNLIMITED TABLESPACE TO \""+result.Name+"\"");
                // 名前を、この利用者の物として読む。
                result.Run("ALTER SESSION SET CURRENT_SCHEMA=\""+result.Name+"\"");
                foreach(var statement in statements){result.Run(statement);}
                result.Run("COMMIT");
                // 表の形を変えた直後に始めた読むだけの取引は、ORA-01466 で断られる。Oracle は、変えた時刻を秒の単位で比べる。
                await Task.Delay(2000);
                return result;
            }catch{
                await result.DisposeAsync();
                throw;
            }
        }
        internal void Run(string sql){
            using var command=new OracleCommand(sql,this.connection);
            command.ExecuteNonQuery();
        }
        internal object Scalar(string sql){
            using var command=new OracleCommand(sql,this.connection);
            return command.ExecuteScalar();
        }
        internal async Task<(DatabaseCatalog Catalog,Dictionary<string,GeneratedTableBinding> Tables)> Tables(){
            await using var reader=Connect();
            var catalog=await OracleCatalogReader.ReadAsync(reader,Command,this.Name);
            return (catalog,CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(IViewTranslator.For(catalog))).Tables.ToDictionary(static table=>table.SourceTable));
        }
        internal OracleImportSource Open(IEnumerable<GeneratedTableBinding> tables,bool capture,CancellationToken token=default)=>new(Closed(),Command,this.Name,tables,capture,token);
        public async ValueTask DisposeAsync(){
            if(this.created){this.Run("DROP USER \""+this.Name+"\" CASCADE");}
            await this.connection.DisposeAsync();
        }
    }
    private static Seamless.Database.System.Keys.DatabaseObject Key(GeneratedTableBinding table)=>new(table.ObjectName);
    private static string Text(DatabaseType type)=>type.SqlTypeName+(type.SqlTypeName=="decimal"?$"({type.Precision},{type.Scale})":type.SqlTypeName is "datetime2" or "datetimeoffset"?$"({type.Scale??0})":type.Kind is(DatabaseTypeKind.String or DatabaseTypeKind.Binary)&&type.MaximumLength is{} length?$"({length})":"")+(type.IsNullable?"?":"");

    // ---- 型 ----
    [Theory]
    [InlineData("NUMBER",0,38,29,"小数の桁を全部は持てません")]
    [InlineData("FLOAT",0,126,null,"小数の桁の決まりが無く")]
    [InlineData("TIMESTAMP(6) WITH LOCAL TIME ZONE",0,null,6,"見る人の時間帯")]
    [InlineData("RAW",8001,null,null,"8000 バイトを超える")]
    [InlineData("LONG",0,null,null,"対応する型がありません")]
    [InlineData("JSON",8200,null,null,"対応する型がありません")]
    [InlineData("INTERVAL DAY(2) TO SECOND(6)",0,2,6,"対応する型がありません")]
    public void TypesWithoutTheSameValuesAreRefused(string name,int bytes,int? precision,int? scale,string reason){
        Assert.Null(OracleTypes.Map(new(name,bytes,precision,scale),true,out var problem,out _));
        Assert.Contains(reason,problem);
    }
    // 桁を書かない数と、28桁より広い数は、値を調べる前提で decimal にする。
    [Theory]
    [InlineData(null,null,"decimal(38,19)")]
    [InlineData(38,19,"decimal(38,19)")]
    [InlineData(null,0,"decimal(28,0)")]
    [InlineData(38,0,"decimal(28,0)")]
    [InlineData(38,2,"decimal(28,2)")]
    [InlineData(5,-24,"decimal(28,0)")]
    public void WideNumbersBecomeDecimals(int? precision,int? scale,string expected){
        var type=new OracleColumnType("NUMBER",22,precision,scale);
        Assert.True(OracleTypes.IsOverwide(type));
        Assert.Equal(expected,Text(OracleTypes.Map(type,false,out _,out _)!));
    }
    // 列ごとの比べ方は、サーバーの設定(MAX_STRING_SIZE)を変えないと付けられない。実物では確かめていない。
    [Theory]
    [InlineData(null,true)]
    [InlineData("USING_NLS_COMP",true)]
    [InlineData("BINARY",true)]
    [InlineData("BINARY_CI",false)]
    [InlineData("JAPANESE_M_CI",false)]
    public void OnlyBinaryComparisonIsAccepted(string? collation,bool accepted)=>Assert.Equal(accepted,OracleTypes.Map(new("VARCHAR2",5,Characters:5,Collation:collation),true,out _,out _) is not null);
    [Theory]
    [InlineData("3","NUMBER(9)","(3)")]
    [InlineData("-4 ","bigint","(-(4))")]
    [InlineData("(1.255)","NUMBER(9,2)","(1.26)")]
    [InlineData("'it''s a \\ b'","text","N'it''s a \\ b'")]
    [InlineData("TRUE","bit","(1)")]
    [InlineData("SYSDATE","date","sysdatetime()")]
    [InlineData("SYSDATE","text",null)]
    [InlineData("CURRENT_TIMESTAMP","date",null)]
    [InlineData("3","text",null)]
    [InlineData("1+1","NUMBER(9)",null)]
    [InlineData("(1)+(1)","NUMBER(9)",null)]
    [InlineData("SYS_GUID()","text",null)]
    public void OnlyDefaultsWithTheSameValueAreRead(string sql,string kind,string? expected){
        var type=OracleTypes.Map(kind switch{"NUMBER(9)"=>new("NUMBER",22,9,0),"bigint"=>new("NUMBER",22,18,0),"NUMBER(9,2)"=>new("NUMBER",22,9,2),"bit"=>new("BOOLEAN"),"date"=>new("DATE"),_=>new("VARCHAR2",20,Characters:20)},true,out _,out _)!;
        Assert.True(OracleTypes.HasDefault(sql));
        Assert.Equal(expected,OracleTypes.Default(sql,type)?.ToSql());
    }
    [Theory]
    [InlineData(null)]
    [InlineData("NULL ")]
    [InlineData("''")]
    [InlineData("(null)")]
    public void EmptyDefaultsAreTheSameAsNoDefault(string? sql)=>Assert.False(OracleTypes.HasDefault(sql));

    // ---- 目録 ----
    [OracleFact]public async Task TheCatalogKeepsWhatIsTheSameAndExplainsTheRest(){
        await using var origin=await Origin.CreateAsync([
            """
            CREATE TABLE "all types"(n4 NUMBER(4) NOT NULL,n9 NUMBER(9),n18 NUMBER(18),n28 NUMBER(28),money NUMBER(28,10),hundreds NUMBER(5,-2),tiny NUMBER(2,5),f BINARY_FLOAT,d BINARY_DOUBLE,b BOOLEAN,dt DATE,
                t0 TIMESTAMP(0),t6 TIMESTAMP,t9 TIMESTAMP(9),z3 TIMESTAMP(3) WITH TIME ZONE,c CHAR(5),cc CHAR(5 CHAR),nc NCHAR(5),v VARCHAR2(20),vc VARCHAR2(20 CHAR),nv NVARCHAR2(20),cl CLOB,ncl NCLOB,r RAW(16),bl BLOB)
            """,
            """
            CREATE TABLE defaults(id NUMBER(9) GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,i NUMBER(9) DEFAULT 3,negative NUMBER(18) DEFAULT -4,n NUMBER(9,2) DEFAULT 1.5,yes BOOLEAN DEFAULT TRUE,txt VARCHAR2(20 CHAR) DEFAULT 'it''s 日本',
                nothing NUMBER(9) DEFAULT NULL,empty VARCHAR2(5 CHAR) DEFAULT '',made DATE DEFAULT SYSDATE,word VARCHAR2(5 CHAR) DEFAULT UPPER('a'),hidden NUMBER(9) INVISIBLE)
            """,
            "INSERT INTO defaults(i) VALUES(1)","INSERT INTO defaults(i) VALUES(2)",
            "CREATE TABLE fresh(id NUMBER(9) GENERATED ALWAYS AS IDENTITY(START WITH 5 INCREMENT BY 3) PRIMARY KEY)",
            "CREATE TABLE moved(id NUMBER(9) GENERATED ALWAYS AS IDENTITY(START WITH 100 INCREMENT BY -10 MINVALUE -1000 MAXVALUE 100 NOCACHE) PRIMARY KEY)","INSERT INTO moved VALUES(DEFAULT)","INSERT INTO moved VALUES(DEFAULT)",
            """
            CREATE TABLE parent(a NUMBER(9) NOT NULL,b VARCHAR2(5 CHAR) NOT NULL,c NUMBER(9) NOT NULL,note VARCHAR2(20 CHAR),CONSTRAINT parent_key PRIMARY KEY(b,a),CONSTRAINT parent_c UNIQUE(c),CONSTRAINT parent_mixed UNIQUE(c,note),CONSTRAINT parent_note UNIQUE(note))
            """,
            "CREATE INDEX parent_simple ON parent(note,a)","CREATE INDEX parent_down ON parent(a DESC)","CREATE INDEX parent_one ON parent(a)","CREATE INDEX parent_expression ON parent(LOWER(note))","CREATE UNIQUE INDEX parent_upper ON parent(UPPER(b))","CREATE BITMAP INDEX parent_bits ON parent(c,a)",
            """
            CREATE TABLE child(id NUMBER(9) PRIMARY KEY,a NUMBER(9),b VARCHAR2(5 CHAR),c NUMBER(9),up NUMBER(9),note VARCHAR2(20 CHAR),CONSTRAINT child_positive CHECK(c>0),CONSTRAINT child_parent FOREIGN KEY(b,a) REFERENCES parent(b,a) ON DELETE CASCADE,
                CONSTRAINT child_c FOREIGN KEY(c) REFERENCES parent(c) DEFERRABLE,CONSTRAINT child_up FOREIGN KEY(up) REFERENCES child(id) ON DELETE SET NULL DISABLE,CONSTRAINT child_note FOREIGN KEY(note) REFERENCES parent(note))
            """,
            "CREATE TABLE marked(id NUMBER(9) PRIMARY KEY,v VARCHAR2(5 CHAR),n NUMBER(9))","COMMENT ON COLUMN marked.v IS '"+OracleCatalogReader.EmptyMark+"'","COMMENT ON COLUMN marked.n IS '"+OracleCatalogReader.EmptyMark+"'",
            "CREATE TABLE parted(id NUMBER(9) PRIMARY KEY) PARTITION BY RANGE(id)(PARTITION low VALUES LESS THAN(10),PARTITION high VALUES LESS THAN(MAXVALUE))",
            "CREATE TABLE ordered(id NUMBER(9) PRIMARY KEY,v VARCHAR2(5)) ORGANIZATION INDEX",
            "CREATE TABLE bad_types(a NUMBER,b INTEGER,c FLOAT,d TIMESTAMP WITH LOCAL TIME ZONE,e INTERVAL DAY TO SECOND,f ROWID,g LONG)",
            "CREATE TABLE computed(a NUMBER(9) PRIMARY KEY,b NUMBER(9) AS (a+1) VIRTUAL)",
            "CREATE GLOBAL TEMPORARY TABLE brief(id NUMBER(9))","CREATE TABLE \"Case\"(id NUMBER(9))","CREATE TABLE \"CASE\"(id NUMBER(9))",
            "CREATE TABLE orphan(id NUMBER(9) PRIMARY KEY,a NUMBER(9),CONSTRAINT orphan_computed FOREIGN KEY(a) REFERENCES computed(a))",
            "CREATE VIEW v AS SELECT 1 AS a FROM dual","CREATE FUNCTION f RETURN NUMBER IS BEGIN RETURN 1; END;","CREATE PROCEDURE p IS BEGIN NULL; END;","CREATE TRIGGER fires BEFORE INSERT ON fresh BEGIN NULL; END;","CREATE SEQUENCE numbers","CREATE SYNONYM other FOR fresh",
            "CREATE TABLE gone(id NUMBER(9))","DROP TABLE gone","ALTER TABLE child ADD dropped NUMBER(9)","ALTER TABLE child SET UNUSED(dropped)"]);
        var (catalog,_)=await origin.Tables();
        foreach(var issue in catalog.ImportIssues){output.WriteLine($"{issue.Code} {issue.Name} {issue.Column} {issue.Difference}");}
        Assert.Equal(new(origin.Name,SqlDialect.Oracle),catalog.SqlOrigin);
        Assert.Equal("dbo",Assert.Single(catalog.Schemas).Name);
        var tables=catalog.Schemas[0].Tables.ToDictionary(static table=>table.Name);
        Assert.Equal(["CHILD","DEFAULTS","FRESH","MARKED","MOVED","ORDERED","ORPHAN","PARENT","PARTED","all types"],tables.Keys.Order(StringComparer.Ordinal));

        // 型
        Assert.Equal(["N4:smallint","N9:int?","N18:bigint?","N28:decimal(28,0)?","MONEY:decimal(28,10)?","HUNDREDS:int?","TINY:decimal(5,5)?","F:real?","D:float?","B:bit?","DT:datetime2(0)?","T0:datetime2(0)?","T6:datetime2(6)?","T9:datetime2(7)?","Z3:datetimeoffset(3)?",
            "C:nchar(5)?","CC:nchar(5)?","NC:nchar(5)?","V:nvarchar(20)?","VC:nvarchar(20)?","NV:nvarchar(20)?","CL:nvarchar?","NCL:nvarchar?","R:varbinary(16)?","BL:varbinary?"],tables["all types"].Columns.Select(static column=>column.Name+":"+Text(column.Type)));
        Assert.Equal(["Latin1_General_BIN2","Ordinal"],tables["all types"].Columns.Where(static column=>column.Name is "C" or "V").Select(static column=>column.Type.Collation));
        // 印は、文字の列でだけ効く。
        Assert.Equal(["ID:int","V:nvarchar(5)","N:int?"],tables["MARKED"].Columns.Select(static column=>column.Name+":"+Text(column.Type)));

        Assert.Equal(["ID","A","B","C","UP","NOTE"],tables["CHILD"].Columns.Select(static column=>column.Name));

        // 番号と既定値。用意しただけの番号は飛ばす。
        var defaults=tables["DEFAULTS"];
        Assert.Equal((true,1m,1m,(decimal?)20m),Identity(defaults.Columns[0]));
        Assert.Equal((true,5m,3m,(decimal?)null),Identity(tables["FRESH"].Columns[0]));
        Assert.Equal((true,100m,-10m,(decimal?)90m),Identity(tables["MOVED"].Columns[0]));
        Assert.Equal(["I=(3)","NEGATIVE=(-(4))","N=(1.5)","YES=(1)","TXT=N'it''s 日本'","MADE=sysdatetime()"],defaults.Columns.Where(static column=>column.DefaultDefinition is not null).Select(static column=>column.Name+"="+column.DefaultDefinition));

        // 制約と索引
        var parent=tables["PARENT"];
        Assert.Equal("PARENT_KEY(B,A)",parent.PrimaryKey!.Name+"("+string.Join(",",parent.PrimaryKey.Columns.Select(static column=>column.Name))+")");
        Assert.True(tables["CHILD"].PrimaryKey!.IsSystemNamed);
        Assert.Equal(new SecondaryIndexCatalog("PARENT_ONE","A"),Assert.Single(parent.SecondaryIndexes));
        Assert.Equal(["PARENT_C!(C)","PARENT_DOWN(A-)","PARENT_MIXED!(C,NOTE)","PARENT_SIMPLE(NOTE,A)"],parent.AdditionalIndexes!.Select(static index=>index.Name+(index.Definition!.IsUnique?"!":"")
            +"("+string.Join(",",index.Definition.Keys.Select(static key=>key.Name+(key.IsDescending?"-":"")))+")").Order(StringComparer.Ordinal));
        Assert.Equal(["CHILD_C(C>PARENT.C)NO_ACTION","CHILD_PARENT(B>PARENT.B,A>PARENT.A)CASCADE","CHILD_UP(UP>CHILD.ID)SET_NULL!"],tables["CHILD"].ForeignKeys.Select(static key=>key.Name
            +"("+string.Join(",",key.Columns.Select(pair=>pair.Column+">"+key.ReferencedTable+"."+pair.ReferencedColumn))+")"+key.DeleteAction+(key.IsDisabled?"!":"")).Order(StringComparer.Ordinal));
        Assert.Empty(tables["ORPHAN"].ForeignKeys);
        Assert.Equal(new CheckConstraintCatalog("CHILD_POSITIVE","([C]>(0))",false),Assert.Single(tables["CHILD"].CheckConstraints) with{Expression=null});

        // 知らせ
        Assert.Equal(["BRIEF","CASE","Case","COMPUTED","BAD_TYPES"],Issues("TABLE").Order(StringComparer.Ordinal).OrderBy(static name=>name switch{"BRIEF"=>0,"CASE"=>1,"Case"=>2,"COMPUTED"=>3,_=>4}));
        var bad=catalog.ImportIssues.Single(static issue=>issue is{Code:"ORACLE_TABLE",Name:"BAD_TYPES"}).Difference;
        foreach(var column in "CDEFG"){Assert.Contains("列 "+column+" (",bad,StringComparison.Ordinal);}
        Assert.Equal(["WORD"],catalog.ImportIssues.Where(static issue=>issue.Code=="ORACLE_DEFAULT").Select(static issue=>issue.Column));
        Assert.Equal(["CHILD_NOTE","ORPHAN_COMPUTED","PARENT_NOTE"],Issues("CONSTRAINT").Order(StringComparer.Ordinal));
        Assert.Equal(["PARENT_BITS","PARENT_EXPRESSION","PARENT_UPPER"],Issues("INDEX").Order(StringComparer.Ordinal));
        Assert.Equal(["CHILD_C"],Issues("DEFERRABLE"));
        Assert.Equal(["PARTED"],Issues("PARTITIONS"));
        Assert.Equal(["DEFAULTS"],Issues("INVISIBLE"));
        Assert.Equal(["MARKED"],Issues("EMPTY"));
        Assert.Equal(["FIRES","NUMBERS","OTHER"],Issues("OBJECT").Order(StringComparer.Ordinal));
        Assert.Equal(["F:ScalarFunction","P:StoredProcedure"],catalog.Schemas[0].Routines.Select(static routine=>routine.Name+":"+routine.Kind).Order(StringComparer.Ordinal));
        Assert.Equal(["V"],catalog.Schemas[0].Views.Select(static view=>view.Name));
        Assert.DoesNotContain(catalog.ImportIssues,static issue=>issue.Code=="ORACLE_VISIBLE");

        IEnumerable<string> Issues(string code)=>catalog.ImportIssues.Where(issue=>issue.Code=="ORACLE_"+code).Select(static issue=>issue.Name);
        static (bool,decimal,decimal,decimal?) Identity(ColumnCatalog column)=>(column.IsIdentity,column.IdentitySeed,column.IdentityIncrement,column.InitialIdentityValue);
    }
    [OracleFact]public async Task AnUnknownUserIsReported(){
        await using var connection=Origin.Connect();
        Assert.Contains("見つかりません",(await Assert.ThrowsAsync<InvalidDataException>(()=>OracleCatalogReader.ReadAsync(connection,Origin.Command,"seamless_nobody"))).Message);
    }

    // ---- 行 ----
    private sealed record Everything(int Id,short? N4,long? N18,decimal? N28,decimal? Money,int? Hundreds,decimal? Tiny,decimal? Small,float? F,double? D,bool? B,DateTime? Dt,DateTime? T9,DateTimeOffset? Z6,string? C,string? Nc,string? V,string? Nv,string? Cl,string? Ncl,byte[]? R,byte[]? Bl);
    private static readonly string[] everything=[
        """
        CREATE TABLE "every 'thing"(id NUMBER(9) PRIMARY KEY,n4 NUMBER(4),n18 NUMBER(18),n28 NUMBER(28),money NUMBER(28,10),hundreds NUMBER(5,-2),tiny NUMBER(2,5),small NUMBER(5,2),f BINARY_FLOAT,d BINARY_DOUBLE,b BOOLEAN,dt DATE,t9 TIMESTAMP(9),z6 TIMESTAMP(6) WITH TIME ZONE,
            c CHAR(5),nc NCHAR(5),v VARCHAR2(12),nv NVARCHAR2(4),cl CLOB,ncl NCLOB,r RAW(3),bl BLOB)
        """,
        """
        INSERT INTO "every 'thing" VALUES(1,-9999,-999999999999999999,9999999999999999999999999999,123456789012345678.0123456789,9999900,0.00099,123.45,16777216,0.1,TRUE,TIMESTAMP '0001-01-01 00:00:00',TIMESTAMP '0001-01-01 00:00:00.123456700',TIMESTAMP '2024-02-29 03:30:15.123456 +09:30',
            'a','日本','😀ab ',N'😀ab','a	b'||CHR(10)||'\c ''日本 '||CHR(0)||'NULL',TO_NCLOB('😀'),HEXTORAW('00FF27'),TO_BLOB(HEXTORAW('00FF27')))
        """,
        """
        INSERT INTO "every 'thing" VALUES(2,9999,999999999999999999,-9999999999999999999999999999,-0.0000000001,-100,-0.00001,-0.01,-0f,1.7976931348623157e308d,FALSE,TIMESTAMP '9999-12-31 23:59:59',TIMESTAMP '9999-12-31 23:59:59.999999900',TIMESTAMP '9999-12-31 23:59:59.999999 -00:00',
            '','','a  ',' ',EMPTY_CLOB(),EMPTY_CLOB(),'',EMPTY_BLOB())
        """,
        "INSERT INTO \"every 'thing\"(id) VALUES(3)",
        "INSERT INTO \"every 'thing\"(id,c,cl,bl,dt,z6) VALUES(4,'日',RPAD(TO_CLOB('日'),100000,'本'),TO_BLOB(HEXTORAW(RPAD('0F',4000,'0F'))),TIMESTAMP '1500-02-28 12:30:15',TIMESTAMP '0001-01-02 00:00:00 -14:00')"];
    // Oracle は、BINARY_FLOAT の -0 を 0 に直して持つ。
    private static readonly Everything[] expected=[
        new(1,-9999,-999999999999999999,9999999999999999999999999999m,123456789012345678.0123456789m,9999900,0.00099m,123.45m,16777216f,0.1,true,DateTime.MinValue,new(1234567),new DateTimeOffset(2024,2,29,3,30,15,123,new(9,30,0)).AddTicks(4560),
            "a    ","日本   ","😀ab ","😀ab","a\tb\n\\c '日本 \0NULL","😀",[0,255,39],[0,255,39]),
        new(2,9999,999999999999999999,-9999999999999999999999999999m,-0.0000000001m,-100,-0.00001m,-0.01m,0f,double.MaxValue,false,new(9999,12,31,23,59,59),new(DateTime.MaxValue.Ticks),new(DateTime.MaxValue.Ticks-9,TimeSpan.Zero),null,null,"a  "," ","","",null,[]),
        new(3,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null),
        new(4,null,null,null,null,null,null,null,null,null,null,new(1500,2,28,12,30,15),null,new(1,1,2,0,0,0,new(-14,0,0)),"日    ",null,null,null,"日"+new string('本',49999),null,null,[..Enumerable.Repeat((byte)15,2000)])];

    /// <summary>全部の型の値が、同じまま届くこと。</summary>
    [OracleFact]public async Task ValuesArriveUnchanged(){
        await using var origin=await Origin.CreateAsync(everything);
        var (_,tables)=await origin.Tables();
        foreach(var capture in new[]{false,true}){
            using var source=origin.Open(tables.Values,capture);
            if(capture){source.StageForImport(new("",[],""),static ()=>false,static (_,_)=>{},default);}
            var rows=source.ReadTable<Everything>(Key(tables["every 'thing"])).OrderBy(static row=>row.Id).ToArray();
            Assert.Equal(expected.Select(Exact),rows.Select(Exact));
            Assert.Equal(4,source.RowsReadByTable.Values.Single());
            if(!capture){source.Complete();}
        }
        // 配列は中身で、0 は符号まで、時刻は時差まで比べる。
        static (Everything,string?,string?,bool,TimeSpan?) Exact(Everything row)=>(row with{R=null,Bl=null},row.R is null?null:Convert.ToHexString(row.R),row.Bl is null?null:Convert.ToHexString(row.Bl),row.F is{} real&&float.IsNegative(real),row.Z6?.Offset);
    }

    private sealed record Marked(int Id,string V,string C,byte[] R);
    private sealed record Plain(int Id,string? V);
    /// <summary>印のある列の NULL は、空の文字列として読む。印が無ければ、NULL のままにする。</summary>
    [OracleFact]public async Task MarkedColumnsReadNullAsEmpty(){
        await using var origin=await Origin.CreateAsync(["CREATE TABLE marked(id NUMBER(9) PRIMARY KEY,v VARCHAR2(5 CHAR),c CHAR(3),r RAW(3))",..new[]{"v","c","r"}.Select(static column=>"COMMENT ON COLUMN marked."+column+" IS '"+OracleCatalogReader.EmptyMark+"'"),
            "INSERT INTO marked VALUES(1,'','','')","INSERT INTO marked VALUES(2,'a','b','0F')","CREATE TABLE plain(id NUMBER(9) PRIMARY KEY,v VARCHAR2(5 CHAR))","INSERT INTO plain VALUES(1,'')"]);
        var (_,tables)=await origin.Tables();
        using var source=origin.Open(tables.Values,true);
        source.StageForImport(new("",[],""),static ()=>false,static (_,_)=>{},default);
        Assert.Equal([(1,"","   ",""),(2,"a","b  ","0F")],source.ReadTable<Marked>(Key(tables["MARKED"])).Select(static row=>(row.Id,row.V,row.C,Convert.ToHexString(row.R))).Order());
        Assert.Equal([new(1,null)],source.ReadTable<Plain>(Key(tables["PLAIN"])));
    }

    private sealed record RowOf(int Id,object? Value);
    [OracleFact]public async Task ValuesWithoutTheSameValueStopTheImport(){
        (string Type,string Value,string Reason)[] cases=[
            ("DATE","DATE '-4712-01-01'","1年より前"),("DATE","DATE '-0001-12-31'","1年より前"),("DATE","TO_DATE('1500-02-29','YYYY-MM-DD')","C# の暦に無い"),("TIMESTAMP(3)","TO_TIMESTAMP('0100-02-29','YYYY-MM-DD')","C# の暦に無い"),
            ("TIMESTAMP(9)","TIMESTAMP '2024-01-01 00:00:00.123456789'","8桁目か9桁目"),("TIMESTAMP(8)","TIMESTAMP '2024-01-01 00:00:00.00000001'","8桁目か9桁目"),
            ("TIMESTAMP(6) WITH TIME ZONE","TIMESTAMP '2024-01-01 00:00:00 Asia/Tokyo'","地域の名前"),("TIMESTAMP(6) WITH TIME ZONE","TIMESTAMP '2024-01-01 00:00:00 +14:30'","14時間"),("TIMESTAMP(6) WITH TIME ZONE","TIMESTAMP '0001-01-01 00:00:00 +09:00'","世界共通"),
            ("TIMESTAMP(9) WITH TIME ZONE","TIMESTAMP '2024-01-01 00:00:00.000000001 +09:00'","8桁目か9桁目"),("TIMESTAMP(6) WITH TIME ZONE","TO_TIMESTAMP_TZ('1500-02-29 +00:00','YYYY-MM-DD TZH:TZM')","C# の暦に無い"),
            ("BINARY_FLOAT","BINARY_FLOAT_NAN","無限大"),("BINARY_DOUBLE","-BINARY_DOUBLE_INFINITY","無限大"),("VARCHAR2(3 CHAR)","'ab😀'","長さの上限 3"),("CHAR(3 CHAR)","'😀😀'","長さの上限 3")];
        await using var origin=await Origin.CreateAsync([..cases.SelectMany(static (item,index)=>new[]{$"CREATE TABLE \"bad {index}\"(id NUMBER(9) PRIMARY KEY,\"the value\" {item.Type})",$"INSERT INTO \"bad {index}\" VALUES(1,NULL)",$"INSERT INTO \"bad {index}\" VALUES(7,{item.Value})"})]);
        var (_,tables)=await origin.Tables();
        for(var index=0;index<cases.Length;index++){
            var table=tables["bad "+index];
            foreach(var capture in new[]{false,true}){
                using var source=origin.Open([table],capture);
                var error=Record.Exception(()=>{
                    if(capture){source.StageForImport(new("",[],""),static ()=>false,static (_,_)=>{},default);}
                    _=source.ReadTable<RowOf>(Key(table)).Count();
                });
                if(!capture){output.WriteLine(cases[index].Value+": "+error?.Message);}
                Assert.IsType<NotSupportedException>(error);
                Assert.StartsWith($"bad {index} の列 the value ",error.Message);
                Assert.Contains(cases[index].Reason,error.Message);
                // 示した場所で、その行が見つかる。
                Assert.Equal(7m,Convert.ToDecimal(origin.Scalar($"SELECT id FROM \"bad {index}\" WHERE {error.Message.Split("調べてください。 ")[1]}"),CultureInfo.InvariantCulture));
            }
        }
    }

    private sealed record Item(int Id,string? Note);
    private sealed record Loose(long RowId,int? V);
    /// <summary>読んでいる間に変わった行は、前のまま読む。表が空にされたら、0行として読まずに止める。</summary>
    [OracleFact]public async Task RowsAreReadAsOfOneMoment(){
        await using var origin=await Origin.CreateAsync("CREATE TABLE one(id NUMBER(9) PRIMARY KEY,note VARCHAR2(9))","CREATE TABLE two(id NUMBER(9) PRIMARY KEY,note VARCHAR2(9))","INSERT INTO one VALUES(1,'a')","INSERT INTO two VALUES(1,'a')","INSERT INTO two VALUES(2,'b')");
        var (_,tables)=await origin.Tables();
        foreach(var capture in new[]{false,true}){
            using var source=origin.Open(tables.Values,capture);
            origin.Run("UPDATE two SET note='changed'");
            origin.Run("DELETE FROM two WHERE id=2");
            origin.Run("COMMIT");
            if(capture){source.StageForImport(new("",[],""),static ()=>false,static (_,_)=>{},default);}
            Assert.Equal([new Item(1,"a")],source.ReadTable<Item>(Key(tables["ONE"])));
            Assert.Equal([new(1,"a"),new(2,"b")],source.ReadTable<Item>(Key(tables["TWO"])).OrderBy(static row=>row.Id));
            Assert.Throws<InvalidOperationException>(()=>source.ReadTable<Item>(Key(tables["TWO"])).Count());
            if(!capture){source.Complete();}
            origin.Run("UPDATE two SET note='a'");
            origin.Run("INSERT INTO two VALUES(2,'b')");
            origin.Run("COMMIT");
        }
        using(var source=origin.Open(tables.Values,false)){
            origin.Run("TRUNCATE TABLE two");
            Assert.Equal(1466,Assert.Throws<global::Oracle.ManagedDataAccess.Client.OracleException>(()=>source.ReadTable<Item>(Key(tables["TWO"])).Count()).Number);
        }
    }

    [OracleFact]public async Task AnInterruptedImportKeepsWhatWasRead(){
        await using var origin=await Origin.CreateAsync("CREATE TABLE a_big(id NUMBER(9) PRIMARY KEY,note VARCHAR2(100))","INSERT INTO a_big SELECT LEVEL,RPAD('x',100,'x') FROM dual CONNECT BY LEVEL<=10000",
            "CREATE TABLE b_parts(id NUMBER(9) PRIMARY KEY,note VARCHAR2(9)) PARTITION BY RANGE(id)(PARTITION low VALUES LESS THAN(3),PARTITION high VALUES LESS THAN(MAXVALUE))","INSERT INTO b_parts SELECT LEVEL,'p'||LEVEL FROM dual CONNECT BY LEVEL<=4",
            "CREATE TABLE c_loose(v NUMBER(9))","INSERT INTO c_loose VALUES(7)","INSERT INTO c_loose VALUES(7)","INSERT INTO c_loose VALUES(NULL)");
        var (_,tables)=await origin.Tables();
        // キーの無い表に、行の番号の列を足した形。
        var loose=tables["C_LOOSE"];
        loose=loose with{Columns=[new("","RowId",new(DatabaseTypeKind.Int64,false,SqlTypeName:"bigint"),true),..loose.Columns.Where(static column=>!column.IsSynthetic)]};
        GeneratedTableBinding[] order=[tables["A_BIG"],tables["B_PARTS"],loose];
        // 全部を写し、途中まで読んだ所で止める。
        using(var source=origin.Open(order,true)){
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
        using(var source=origin.Open(order,true)){
            List<string> done=[];
            source.StageForImport(new("",[],""),()=>source.CapturedRows>=1500,static (_,_)=>{},default,done.Add);
            Assert.Equal(1500,source.CapturedRows);
            Assert.Empty(done);
            Assert.Equal(1500,source.ReadTable<Item>(Key(order[0])).LongCount());
            Assert.Empty(source.ReadTable<Loose>(Key(order[2])));
        }
        using(var source=origin.Open(order,true)){
            source.StageForImport(new("",[],""),static ()=>false,static (_,_)=>{},default);
            Assert.Equal(Enumerable.Range(1,4).Select(static id=>new Item(id,"p"+id)),source.ReadTable<Item>(Key(order[1])).OrderBy(static row=>row.Id));
            Assert.Equal([new(1,7),new(2,7),new(3,null)],source.ReadTable<Loose>(Key(order[2])));
        }
        // 写す途中と、読む途中の取り消し。
        using var stopped=new CancellationTokenSource();
        using(var source=origin.Open(order,true,stopped.Token)){Assert.ThrowsAny<OperationCanceledException>(()=>source.StageForImport(new("",[],""),static ()=>false,(_,_)=>stopped.Cancel(),stopped.Token));}
        using var closed=new CancellationTokenSource();
        using(var source=origin.Open(order,false,closed.Token)){Assert.ThrowsAny<OperationCanceledException>(()=>{foreach(var _ in source.ReadTable<Item>(Key(order[0]))){closed.Cancel();}});}
        Assert.ThrowsAny<OperationCanceledException>(()=>origin.Open(order,true,stopped.Token));
    }

    private sealed record Parent(int A,string B);
    private sealed record Child(int Id,int? A,string? B);
    [OracleFact]public async Task MissingReferencesAreCounted(){
        await using var origin=await Origin.CreateAsync("CREATE TABLE a_parent(a NUMBER(9),b VARCHAR2(5),PRIMARY KEY(a,b))","INSERT INTO a_parent SELECT LEVEL,'k' FROM dual CONNECT BY LEVEL<=3",
            "CREATE TABLE b_child(id NUMBER(9) PRIMARY KEY,a NUMBER(9),b VARCHAR2(5),CONSTRAINT to_parent FOREIGN KEY(a,b) REFERENCES a_parent(a,b))","INSERT INTO b_child SELECT 1,1,'k' FROM dual UNION ALL SELECT 2,3,'k' FROM dual UNION ALL SELECT 3,3,NULL FROM dual UNION ALL SELECT 4,NULL,'none' FROM dual UNION ALL SELECT 5,2,'k' FROM dual");
        var (catalog,tables)=await origin.Tables();
        var key=catalog.Schemas.Single().Tables.Single(static table=>table.Name=="B_CHILD").ForeignKeys.Single();
        using var source=origin.Open([tables["A_PARENT"],tables["B_CHILD"]],true);
        source.StageForImport(catalog,static ()=>false,static (_,_)=>{},default);
        Assert.Equal(0,source.MissingReferences("dbo","B_CHILD",key,default));
        // 親を1件だけ残す。子の表は、その間に読む。
        using(var parents=source.ReadTable<Parent>(Key(tables["A_PARENT"])).GetEnumerator()){
            Assert.True(parents.MoveNext());
            Assert.Equal(new(1,"k"),parents.Current);
            Assert.Equal(5,source.ReadTable<Child>(Key(tables["B_CHILD"])).Count());
        }
        source.KeepReadPrefix(default);
        Assert.Equal(2,source.MissingReferences("dbo","B_CHILD",key,default));
    }

    [OracleFact]public async Task RowsAndSizesAreMeasured(){
        await using var origin=await Origin.CreateAsync("CREATE TABLE items(id NUMBER(9) PRIMARY KEY,note VARCHAR2(4000),big CLOB,bin BLOB,r RAW(4),c CHAR(5))",
            "INSERT INTO items SELECT LEVEL,RPAD('日',LEVEL,'日'),RPAD(TO_CLOB('本'),LEVEL,'本'),TO_BLOB(HEXTORAW('0102')),HEXTORAW('0102'),'a' FROM dual CONNECT BY LEVEL<=500","CREATE TABLE nothing(id NUMBER(9) PRIMARY KEY)","CREATE VIEW v AS SELECT 1 AS a FROM dual");
        origin.Run("BEGIN DBMS_STATS.GATHER_TABLE_STATS('\""+origin.Name+"\"','ITEMS'); END;");
        var (_,tables)=await origin.Tables();
        await using var connection=Origin.Connect();
        var rows=await OracleImportSizer.EstimateRowsAsync(connection,origin.Name,default);
        Assert.Equal([new KeyValuePair<(string,string),long>(("dbo","ITEMS"),500)],rows);
        List<string> done=[];
        var sizes=await OracleImportSizer.MeasureTablesAsync(connection,origin.Name,tables.Values,done.Add,default);
        Assert.Equal(tables.Values.Select(static table=>table.ObjectName),done);
        // RPAD は、全角の文字を2つ分と数える。
        var length=Convert.ToInt64(origin.Scalar("SELECT MAX(LENGTH2(note)+DBMS_LOB.GETLENGTH(big)) FROM items"),CultureInfo.InvariantCulture);
        Assert.Equal((500L,(17+length*2+17*2+2*2+17+2*2+17+5*2+17)*2+64L),(sizes[tables["ITEMS"].ObjectName].MaximumTableRows,sizes[tables["ITEMS"].ObjectName].MaximumRowBytes));
        Assert.Equal((0L,0L),(sizes[tables["NOTHING"].ObjectName].MaximumTableRows,sizes[tables["NOTHING"].ObjectName].MaximumRowBytes));
    }
}
