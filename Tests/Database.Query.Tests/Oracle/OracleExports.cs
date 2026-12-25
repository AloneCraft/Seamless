using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Loader;
using System.Text;
using System.Text.RegularExpressions;
using Oracle.ManagedDataAccess.Client;
using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.Oracle;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>公開した DB を、実物の Oracle と SQL ファイルへ書き出して確かめる。作った利用者は、試験の終わりに消す。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class OracleExports(ITestOutputHelper output){
    private const string order="SQL_Latin1_General_CP1_CI_AS";
    private static string Administrator{
        get{
            var settings=new DbConnectionStringBuilder{ConnectionString=Environment.GetEnvironmentVariable(OracleFactAttribute.Variable)!};
            return "CONNECT "+settings["User Id"]+"/\""+settings["Password"]+"\"@//"+settings["Data Source"];
        }
    }
    // 書き出しは、製品と同じ接続の部品で確かめる。
    private static OracleConnection Open(string? user=null,string? password=null){
        var settings=new OracleConnectionStringBuilder(Environment.GetEnvironmentVariable(OracleFactAttribute.Variable)!){Pooling=false};
        if(user is not null){(settings.UserID,settings.Password)=(user,password);}
        var result=new OracleConnection(settings.ConnectionString);
        result.Open();
        return result;
    }
    private static readonly OracleExporter exporter=new(static (_,_)=>Task.FromResult<DbConnection>(Open()));

    // ---- 書き出しの入口 ----
    // SDB010 は利用者のコードが DB を外部の処理へ渡すのを止める規則。書き出しの部品は DB を受け取る製品の口なので、ここだけ止める。
#pragma warning disable SDB010
    private static DatabaseExportPlan Prepare(Published source,DatabaseExportOptions options,ICollection<ExportFailure> failures)=>exporter.Prepare(source.Catalog,options,source.Database,failures,default);
    private static Task<IReadOnlyDictionary<string,long>> ExportAsync(Published source,DatabaseExportOptions options,Action? finalizing=null,CancellationToken token=default)=>
        exporter.ExportAsync(source.Database,source.Catalog,options,null,finalizing,token);
    private static Task WriteScriptAsync(Published source,string destination,DatabaseExportOptions options)=>exporter.WriteScriptAsync(source.Database,source.Catalog,destination,options,null,null,default);
#pragma warning restore SDB010
    private static List<ExportFailure> Refusals(Published source,bool schemaOnly=false){
        var failures=new List<ExportFailure>();
        Prepare(source,new("","any"){SchemaOnly=schemaOnly},failures);
        return failures;
    }

    // ---- 公開した DB を作る ----
    private sealed class Published(DatabaseContainer database,AssemblyLoadContext context,GeneratedDatabase generated):IDisposable{
        internal DatabaseContainer Database=>database;
        internal GeneratedDatabase Generated=>generated;
        internal SeamlessCatalog Catalog{get;}=SeamlessCatalogReader.Read(database.GetType());
        public void Dispose(){
            database.Dispose();
            context.Unload();
        }
    }
    private static Published Publish(DatabaseCatalog catalog,Dictionary<string,object?[][]>? rows=null,bool managed=false){
        var options=new ViewImportOptions(IViewTranslator.For(catalog));
        var generated=managed?CSharpDatabaseGenerator.GenerateManagedImport(catalog,options):CSharpDatabaseGenerator.Generate(catalog,options);
        var context=new AssemblyLoadContext(nameof(OracleExports),isCollectible:true);
        var type=TranslatedViewImport.Compile(context,generated).GetType(generated.TypeFullName,true)!;
        var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1,PageSize=1<<20,SegmentSize=1<<20,MemorySize=8<<20}])!;
        if(rows is not null){GeneratedDatabaseLoader.Load(database,generated.Tables,new Rows(generated.Tables,rows));}
        return new(database,context,generated);
    }
    /// <summary>試験に書いた行を渡す口。鍵は表の名前。</summary>
    private sealed class Rows(IReadOnlyList<GeneratedTableBinding> tables,IReadOnlyDictionary<string,object?[][]> values):IDatabaseImportSource{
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
            if(Seamless.Database.SqlServer.Types.FixedDecimal.IsType(type)){return Seamless.Database.SqlServer.Types.FixedDecimal.FromValue(type,value);}
            if(type.IsPrimitive){return System.Convert.ChangeType(value,type,CultureInfo.InvariantCulture);}
            if(value is bool flag){return flag?Seamless.Database.SqlServer.Types.Bit.One:Seamless.Database.SqlServer.Types.Bit.Zero;}
            return Activator.CreateInstance(type,[value is decimal or string?value:System.Convert.ToDecimal(value,CultureInfo.InvariantCulture)]);
        }
    }

    // ---- 書き出し先 ----
    /// <summary>1つの試験の書き出し先。終わったら、この名前で始まる、自分が作った利用者だけを消す。</summary>
    private sealed class Target:IAsyncDisposable{
        internal string Name{get;}="seamless_"+Guid.NewGuid().ToString("N");
        private readonly OracleConnection connection=Open();
        internal DatabaseExportOptions Options=>new("",this.Name);
        internal string[] Users=>Lines(this.connection,"SELECT username FROM all_users WHERE username LIKE '"+this.Name.Replace("_","!_",StringComparison.Ordinal)+"%' ESCAPE '!' ORDER BY 1");
        internal void Run(string sql){
            using var command=new OracleCommand(sql,this.connection);
            command.ExecuteNonQuery();
        }
        // 1つの列を返す問い合わせの、全部の行。
        private static string[] Lines(OracleConnection connection,string select){
            using var command=new OracleCommand(select,connection);
            using var reader=command.ExecuteReader();
            var lines=new List<string>();
            while(reader.Read()){lines.Add(reader.IsDBNull(0)?"NULL":System.Convert.ToString(reader.GetValue(0),CultureInfo.InvariantCulture)!);}
            return [..lines];
        }
        // 「@スキーマ.」を、利用者の名前にする。
        private string Named(string sql)=>Regex.Replace(sql,"@(\\w+)\\.",match=>"\""+OracleExporter.Owner(this.Name,match.Groups[1].Value)+"\".",RegexOptions.CultureInvariant);
        internal string[] Lines(string select)=>Lines(this.connection,this.Named(select));
        /// <summary>作った利用者としてつなぎ、答えを読む。</summary>
        internal string[] LinesAs(string schema,string select){
            var user="\""+OracleExporter.Owner(this.Name,schema)+"\"";
            var password="p"+Guid.NewGuid().ToString("N");
            this.Run("ALTER USER "+user+" IDENTIFIED BY \""+password+"\"");
            this.Run("GRANT CREATE SESSION TO "+user);
            using var other=Open(user,password);
            return Lines(other,this.Named(select));
        }
        /// <summary>文を流し、失敗すればエラーの番号を返す。</summary>
        internal string Try(string sql){
            try{
                this.Run(this.Named(sql));
                return "";
            }catch(DbException error){return error.Message.Split(':')[0];}
        }
        public async ValueTask DisposeAsync(){
            this.Run("ROLLBACK");
            foreach(var user in this.Users){this.Run("DROP USER \""+user+"\" CASCADE");}
            await this.connection.DisposeAsync();
        }
    }
    /// <summary>DB への書き出しと、SQL ファイルを sqlplus で流した DB の両方を確かめる。</summary>
    private static async Task Both(Published source,Action<Target> verify){
        await using(var target=new Target()){
            var counts=await ExportAsync(source,target.Options);
            Assert.Equal(source.Catalog.Tables.Count,counts.Count);
            verify(target);
        }
        await using var restored=new Target();
        var file=Path.Combine(Path.GetTempPath(),restored.Name+".sql");
        try{
            await WriteScriptAsync(source,file,restored.Options);
            var start=new ProcessStartInfo("sqlplus"){RedirectStandardInput=true,RedirectStandardOutput=true,UseShellExecute=false,StandardInputEncoding=new UTF8Encoding(false),StandardOutputEncoding=Encoding.UTF8};
            foreach(var argument in new[]{"-S","-L","/nolog"}){start.ArgumentList.Add(argument);}
            start.Environment["NLS_LANG"]="AMERICAN_AMERICA.AL32UTF8";
            using var tool=Process.Start(start)!;
            var reading=tool.StandardOutput.ReadToEndAsync();
            await tool.StandardInput.WriteAsync(Administrator+"\n"+await File.ReadAllTextAsync(file));
            tool.StandardInput.Close();
            var text=await reading;
            await tool.WaitForExitAsync();
            Assert.True(tool.ExitCode==0&&string.IsNullOrWhiteSpace(text),text);
        }finally{File.Delete(file);}
        verify(restored);
    }

    // ---- SQL Server から来た形 ----
    private static readonly DatabaseType integer=new(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
    private static DatabaseType Text(string type,int length,bool nullable=true)=>new(DatabaseTypeKind.String,nullable,length,SqlTypeName:type,Collation:order);
    private static DatabaseType Kind(string type,bool nullable=true,short length=0,byte precision=0,byte scale=0)=>SqlServerTypeMapper.Map(type,nullable,length,precision,scale);
    private static DatabaseCatalog Catalog(params TableCatalog[] tables)=>new("Exported",[new("dbo",tables)],order);
    private static ColumnCatalog Id(int ordinal=0)=>new(ordinal,"Id",integer,false);

    [OracleFact]public async Task SqlServerRulesKeepWorking(){
        var items=new TableCatalog("Items",[
            Id() with{IsIdentity=true,IdentitySeed=5,IdentityIncrement=5},
            new(1,"Code",Text("nvarchar",10,false),false),
            new(2,"Flag",Kind("bit",false),false,"((1))"),
            new(3,"Price",Kind("money",false,8,19,4),false,"((0))"),
            new(4,"Qty",new(DatabaseTypeKind.Int16,false,SqlTypeName:"smallint"),false,"((-3))"),
            new(5,"Tiny",new(DatabaseTypeKind.Byte,true,SqlTypeName:"tinyint"),false),
            new(6,"Made",new(DatabaseTypeKind.DateTime,false,SqlTypeName:"datetime"),false,"(getdate())"),
            new(7,"Stamp",new(DatabaseTypeKind.DateTime,true,Scale:7,SqlTypeName:"datetime2"),false),
            new(8,"Mark",new(DatabaseTypeKind.Guid,false,SqlTypeName:"uniqueidentifier"),false,"(newid())"),
            new(9,"Fixed",Text("char",4),false,"('ab')"),
            new(10,"Note",Text("nvarchar",-1),false,"(N'日''本')"),
            new(11,"Bytes",new(DatabaseTypeKind.Binary,true,3,SqlTypeName:"binary"),false)
        ],new("PK_Items",[new("Id",false)]),[new("UQ_Items_Code",[new("Code",false)])],checkConstraints:[
            new("CK_Items_Price","([Price]>=(0))",false),
            new("CK_Items_Off","([Qty]>(1000))",true){IsNotTrusted=true},
            new("CK_Items_Later","([Qty]<(100))",false){IsNotTrusted=true}
        ]){
            SecondaryIndexes=[new("IX","Qty")],
            AdditionalIndexes=[new("UX_Items_Tiny",null,new(SqlAdditionalIndexKind.Nonclustered,true,[new("Tiny",true),new("Fixed",false)],["Note"],new(0,false,false,true,true)))]
        };
        // 同じ名前の索引は、SQL Server では表が違えば作れる。
        var children=new TableCatalog("Children",[Id(),new(1,"Item",integer with{IsNullable=true},false),new(2,"Number",integer,false)],new("PK_Children",[new("Id",false)]),[new("UQ_Number",[new("Number",false)])],
            [new("FK_Children_Item","dbo","Items",[("Item","Id")],"CASCADE","NO_ACTION"),new("FK_Children_Off","dbo","Items",[("Item","Id")],"NO_ACTION","NO_ACTION"){IsDisabled=true,IsNotTrusted=true},
                new("FK_Children_Number","dbo","Children",[("Item","Number")],"NO_ACTION","NO_ACTION"){IsDisabled=true,IsNotTrusted=true}]){SecondaryIndexes=[new("IX","Item")]};
        var made=new DateTime(2024,2,29,12,30,15,123);
        using var source=Publish(Catalog(items,children),new(){
            ["Items"]=[
                [5,"Abc",true,1.5m,(short)2,(byte)1,made,made.AddTicks(4567),Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"),"a   ",null,new byte[]{1,2,3}],
                [15,"x",false,922337203685477.5807m,(short)1,null,made,null,Guid.Empty,"A","é\t",null],
                [10,"many",false,0m,(short)200,(byte)2,made,DateTime.MaxValue,Guid.Empty,null,"n",null]],
            ["Children"]=[[1,5,7],[2,null,8]]
        });
        Assert.Empty(Refusals(source));
        var plan=Prepare(source,new("","any"),[]);
        foreach(var difference in plan.Differences){output.WriteLine(difference.Code+" "+difference.Name+"."+difference.Column+" "+difference.Difference);}
        Assert.Equal(["ORACLE_BINARY_LENGTH","ORACLE_DUPLICATE_FOREIGN_KEY","ORACLE_LENGTH","ORACLE_NAME","ORACLE_TEXT_LIMIT"],plan.Differences.Select(static item=>item.Code).Distinct().Order(StringComparer.Ordinal));
        await Both(source,target=>{
            Assert.Equal([
                "5|Abc|TRUE|1.5|2|1|2024-02-29 12:30:15.123|2024-02-29 12:30:15.1234567|00112233445566778899AABBCCDDEEFF|a   ||010203",
                "10|many|FALSE|0|200|2|2024-02-29 12:30:15.123|9999-12-31 23:59:59.9999999|00000000000000000000000000000000||n|",
                "15|x|FALSE|922337203685477.5807|1||2024-02-29 12:30:15.123||00000000000000000000000000000000|A|é\t|"],target.Lines("""
                SELECT "Id"||'|'||"Code"||'|'||"Flag"||'|'||TO_CHAR("Price",'TM9')||'|'||"Qty"||'|'||"Tiny"||'|'||TO_CHAR("Made",'YYYY-MM-DD HH24:MI:SS.FF3')||'|'||TO_CHAR("Stamp",'YYYY-MM-DD HH24:MI:SS.FF7')
                    ||'|'||RAWTOHEX("Mark")||'|'||"Fixed"||'|'||"Note"||'|'||RAWTOHEX("Bytes") AS text FROM @dbo."Items" ORDER BY "Id"
                """));
            Assert.Equal(["1|5|7","2||8"],target.Lines("SELECT \"Id\"||'|'||\"Item\"||'|'||\"Number\" AS text FROM @dbo.\"Children\" ORDER BY \"Id\""));
            // 既定値と番号の続き。
            Assert.Equal("",target.Try("INSERT INTO @dbo.\"Items\"(\"Code\") VALUES('new')"));
            Assert.Equal(["20|TRUE|0|-3|ab|日'本|1|32"],target.Lines("""
                SELECT "Id"||'|'||"Flag"||'|'||"Price"||'|'||"Qty"||'|'||"Fixed"||'|'||"Note"||'|'||CASE WHEN "Made" BETWEEN LOCALTIMESTAMP-INTERVAL '1' HOUR AND LOCALTIMESTAMP+INTERVAL '1' HOUR THEN 1 END||'|'||LENGTH(RAWTOHEX("Mark")) AS text FROM @dbo."Items" WHERE "Code"='new'
                """));
            // 守られる決まりと、止めてある決まり。
            (string Sql,string State)[] writes=[
                ("INSERT INTO @dbo.\"Items\"(\"Code\") VALUES('ABC  ')","ORA-00001"),
                ("INSERT INTO @dbo.\"Items\"(\"Code\",\"Tiny\",\"Fixed\") VALUES('t',1,'A')","ORA-00001"),
                ("INSERT INTO @dbo.\"Items\"(\"Code\",\"Tiny\",\"Fixed\") VALUES('t',2,NULL)","ORA-00001"),
                ("INSERT INTO @dbo.\"Items\"(\"Code\",\"Tiny\") VALUES('t',1000)","ORA-01438"),
                ("INSERT INTO @dbo.\"Items\"(\"Code\",\"Price\") VALUES('t',-0.0001)","ORA-02290"),
                ("INSERT INTO @dbo.\"Items\"(\"Code\",\"Qty\") VALUES('t',100)","ORA-02290"),
                ("INSERT INTO @dbo.\"Items\"(\"Id\",\"Code\") VALUES(1,'t')","ORA-32795"),
                ("INSERT INTO @dbo.\"Children\"(\"Id\",\"Item\",\"Number\") VALUES(3,999,1)","ORA-02291"),
                ("INSERT INTO @dbo.\"Children\"(\"Id\",\"Item\",\"Number\") VALUES(3,5,7)","ORA-00001"),
                ("INSERT INTO @dbo.\"Items\"(\"Code\",\"Tiny\",\"Fixed\") VALUES('t',3,'AZ')","")];
            foreach(var (sql,state) in writes){Assert.Equal((sql,state),(sql,target.Try(sql)));}
            Assert.Equal("",target.Try("DELETE FROM @dbo.\"Items\" WHERE \"Id\"=5"));
            Assert.Equal(["2"],target.Lines("SELECT \"Id\" AS text FROM @dbo.\"Children\""));
        });
    }

    /// <summary>計算列の値は書かず、書き出した先が計算する。</summary>
    [OracleFact]public async Task ComputedColumnsAreCalculatedByTheTarget(){
        var money=Kind("money",false,8,19,4);
        ColumnCatalog Computed(int ordinal,string name,DatabaseType type,string formula)=>new(ordinal,name,type,false,ComputedDefinition:formula){ComputedExpression=SqlServerConstraintExpression.ParseComputed(formula)};
        var lines=new TableCatalog("Lines",[Id(),new(1,"Price",money,false),new(2,"Rate",money,false),new(3,"Count",new(DatabaseTypeKind.Int16,false,SqlTypeName:"smallint"),false),
            Computed(4,"Total",Kind("numeric",false,17,38,6),"(isnull(([Price]*((1.0)-[Rate]))*[Count],(0.0)))"),
            Computed(5,"Number",Text("nvarchar",25,false),"(isnull(N'SO'+CONVERT([nvarchar](23),[Id]),N'*** ERROR ***'))")
            ],new("PK_Lines",[new("Id",false)]),[new("UQ_Lines_Number",[new("Number",false)])]);
        using var source=Publish(Catalog(lines),new(){["Lines"]=[[1,2.0001m,0.1234m,(short)3],[2,10m,0m,(short)-2]]});
        Assert.Empty(Refusals(source));
        await Both(source,static target=>{
            Assert.Equal(["1|5.259864|SO1","2|-20.000000|SO2"],target.Lines("SELECT \"Id\"||'|'||TO_CHAR(\"Total\",'FM990.000000')||'|'||\"Number\" AS text FROM @dbo.\"Lines\" ORDER BY \"Id\""));
            Assert.Equal(["NUMBER(38,6)","NVARCHAR2(25)"],target.Lines("SELECT data_type||CASE data_type WHEN 'NUMBER' THEN '('||data_precision||','||data_scale||')' ELSE '('||char_length||')' END AS text FROM all_tab_cols WHERE owner='"
                +OracleExporter.Owner(target.Name,"dbo")+"' AND table_name='Lines' AND column_name IN('Total','Number') ORDER BY column_id"));
            Assert.Equal("",target.Try("UPDATE @dbo.\"Lines\" SET \"Count\"=1 WHERE \"Id\"=2"));
            Assert.Equal(["10"],target.Lines("SELECT \"Total\" AS text FROM @dbo.\"Lines\" WHERE \"Id\"=2"));
            Assert.Equal("ORA-54013",target.Try("INSERT INTO @dbo.\"Lines\"(\"Id\",\"Price\",\"Rate\",\"Count\",\"Total\") VALUES(3,1,0,1,1)"));
        });
    }

    // ---- 行の値 ----
    [OracleFact]public async Task EveryValueArrives(){
        var bytes=new byte[20_001];
        new Random(1).NextBytes(bytes);
        var picture=string.Concat(Enumerable.Repeat("あい'う\r\n😀/\n-\n",500));
        var controls="'\n/\n.\n#a\n-\n;\n@x &y\t\u0001\u007f \r"+string.Concat(Enumerable.Repeat("😀",400));
        var table=new TableCatalog("Values",[Id(),new(1,"Name",Text("nvarchar",-1,false),false),new(2,"Long",Text("nvarchar",-1),false),new(3,"Plain",Text("varchar",-1),false),new(4,"Data",new(DatabaseTypeKind.Binary,false,-1,SqlTypeName:"varbinary"),false),
            new(5,"Real",new(DatabaseTypeKind.Single,true,SqlTypeName:"real"),false),new(6,"Double",new(DatabaseTypeKind.Double,true,SqlTypeName:"float"),false),new(7,"Number",Kind("decimal",true,17,28,10),false),new(8,"Day",Kind("date"),false)],new("PK_Values",[new("Id",false)]));
        using var source=Publish(Catalog(table),new(){["Values"]=[
            [1,"",picture,controls,bytes,1.5f,double.MaxValue,123456789012345678.0123456789m,new DateOnly(1,1,1)],
            [2,controls,null,"short",Array.Empty<byte>(),float.Epsilon,double.Epsilon,-0.0000000001m,new DateOnly(9999,12,31)],
            [3,"é",new string('x',500),null,new byte[]{255},-0.1f,0.1,0m,new DateOnly(1582,10,4)],
            ..Enumerable.Range(4,250).Select(static id=>new object?[]{id,"n"+id,"l"+id,"p"+id,new byte[]{(byte)id},(float)id,(double)id,(decimal)id,new DateOnly(2024,1,1)})]});
        Assert.Empty(Refusals(source));
        await Both(source,target=>{
            // 長い値は、分けて読む。
            string Whole(string column,int id,string part="SUBSTR({0},LEVEL*1000-999,1000)")=>string.Concat(target.Lines("SELECT "+string.Format(CultureInfo.InvariantCulture,part,"\""+column+"\"")
                +" AS text FROM (SELECT * FROM \""+OracleExporter.Owner(target.Name,"dbo")+"\".\"Values\" WHERE \"Id\"="+id+") CONNECT BY LEVEL<=CEIL(DBMS_LOB.GETLENGTH(\""+column+"\")/1000)"));
            const string binary="RAWTOHEX(DBMS_LOB.SUBSTR({0},1000,LEVEL*1000-999))";
            Assert.Equal(["1|||","2|1||0","3|1|1|1"],target.Lines("SELECT \"Id\"||'|'||NVL2(\"Name\",1,NULL)||'|'||CASE WHEN \"Id\"<>1 THEN NVL2(\"Long\",1,NULL) END||'|'||CASE WHEN \"Id\"<>1 THEN DBMS_LOB.GETLENGTH(\"Data\") END AS text FROM @dbo.\"Values\" WHERE \"Id\"<4 ORDER BY \"Id\""));
            Assert.Equal(picture,Whole("Long",1));
            Assert.Equal(controls,Whole("Plain",1));
            Assert.Equal(controls,Whole("Name",2));
            Assert.Equal("short",Whole("Plain",2));
            Assert.Equal(new string('x',500),Whole("Long",3));
            Assert.Equal(Convert.ToHexString(bytes),Whole("Data",1,binary));
            Assert.Equal("FF",Whole("Data",3,binary));
            Assert.Equal(["3FC00000|7FEFFFFFFFFFFFFF|123456789012345678.0123456789|0001-01-01","00000001|0000000000000001|-.0000000001|9999-12-31","BDCCCCCD|3FB999999999999A|0|1582-10-04"],target.Lines("""
                SELECT RAWTOHEX(UTL_RAW.CAST_FROM_BINARY_FLOAT("Real",1))||'|'||RAWTOHEX(UTL_RAW.CAST_FROM_BINARY_DOUBLE("Double",1))||'|'||TO_CHAR("Number",'TM9')||'|'||TO_CHAR("Day",'YYYY-MM-DD') AS text FROM @dbo."Values" WHERE "Id"<4 ORDER BY "Id"
                """));
            Assert.Equal(["250|32125|2|4"],target.Lines("SELECT COUNT(*)||'|'||SUM(\"Number\")||'|'||MIN(LENGTH(\"Name\"))||'|'||MAX(LENGTH(\"Plain\")) AS text FROM @dbo.\"Values\" WHERE \"Id\">3 AND \"Plain\"='p'||\"Id\" AND \"Real\"=\"Id\" AND \"Number\"=\"Id\""));
        });
    }

    // ---- ビュー、関数、手続き ----
    [OracleFact]public async Task ViewsAndRoutinesAreWrittenInAWorkingOrder(){
        var amount=Kind("money",true,8,19,4);
        var items=new TableCatalog("Items",[Id(),new(1,"Code",Text("nvarchar",10,false),false),new(2,"Price",amount,false),new(3,"Long",Text("nvarchar",30),false)],new("PK_Items",[new("Id",false)]));
        var links=new TableCatalog("Links",[Id(),new(1,"Item",integer,false)],new("PK_Links",[new("Id",false)]),foreignKeys:[new("FK_Links","dbo","Items",[("Item","Id")],"NO_ACTION","NO_ACTION"){IsDisabled=true,IsNotTrusted=true}]);
        // 名前の順では、使う物が使われる物より先になる。別のスキーマの物も使う。
        var catalog=new DatabaseCatalog("Exported",[new("dbo",[items],[
            new("AFirst",[new(0,"Id",integer,false),new(1,"Doubled",amount,false)],null,"CREATE VIEW dbo.AFirst AS SELECT Id,Doubled FROM dbo.ZLast WHERE Doubled>10;"),
            new("ZLast",[new(0,"Id",integer,false),new(1,"Doubled",amount,false)],null,"CREATE VIEW dbo.ZLast AS SELECT Id,Price+Price AS Doubled FROM dbo.Items;"),
            // 長さの違う文字の列をつなぐ。
            new("Names",[new(0,"Name",Text("nvarchar",30),false)],null,"CREATE VIEW dbo.Names AS SELECT Code AS Name FROM dbo.Items UNION SELECT Long FROM dbo.Items;")
            ],[new("dbo","AsRows",RoutineKind.TableFunction,null,[new(1,"@least",integer,false)],[new(0,"Id",integer,false),new(1,"Doubled",amount,false)],
                "CREATE FUNCTION dbo.AsRows(@least int) RETURNS TABLE AS RETURN SELECT Id,Price+Price AS Doubled FROM dbo.Items WHERE Id>=@least;",false,1,0){SourceObjectType="IF"},
                new("dbo","Matching",RoutineKind.TableFunction,null,[new(1,"@form",Text("nvarchar",10,false),false)],[new(0,"Id",integer,false)],
                "CREATE FUNCTION dbo.Matching(@form nvarchar(10)) RETURNS TABLE AS RETURN SELECT Id FROM dbo.Items WHERE Code LIKE @form;",false,1,0){SourceObjectType="IF"}]),
            new("Other",[links],[new("Named",[new(0,"Id",integer,false),new(1,"Code",Text("nvarchar",10),false)],null,"CREATE VIEW Other.Named AS SELECT l.Id,i.Code FROM Other.Links AS l LEFT JOIN dbo.Items AS i ON i.Id=l.Item;"),
                new("Twice",[new(0,"Id",integer,false),new(1,"Doubled",amount,false)],null,"CREATE VIEW Other.Twice AS SELECT Id,Doubled FROM dbo.AFirst;")])],order);
        Published With(string code)=>Publish(catalog,new(){["Items"]=[[1,code,1.5m,"abcdefghijklmnopqrstuvwxyz"],[2,"b",6m,"b"],[3,"c",7m,null],[4,"d",null,"品😀"]],["Links"]=[[1,1],[2,9]]});
        using var source=With("a");
        foreach(var issue in source.Generated.Compatibility){output.WriteLine(issue.ToString());}
        Assert.DoesNotContain(source.Generated.Compatibility,static issue=>issue.Name is "AFirst" or "ZLast" or "AsRows" or "Matching" or "Named" or "Twice" or "Names");
        Assert.Empty(Refusals(source));
        // 相手の行が無いときの NULL と見分けるために、コードの列には空の文字列を入れられなくする。
        Assert.Equal([("Items","Code")],Prepare(source,new("","any"),[]).Differences.Where(static item=>item.Code=="ORACLE_FILLED_TEXT").Select(static item=>(item.Name,item.Column!)));
        Assert.Equal(["Matching"],Prepare(source,new("","any"),[]).Differences.Where(static item=>item.Code=="ORACLE_VARIABLE_LIKE").Select(static item=>item.Name));
        await Both(source,target=>{
            Assert.Equal(["2|12","3|14"],target.Lines("SELECT \"Id\"||'|'||\"Doubled\" AS text FROM @dbo.\"AFirst\" ORDER BY \"Id\""));
            Assert.Equal(["2|12","3|14"],target.Lines("SELECT \"Id\"||'|'||\"Doubled\" AS text FROM @Other.\"Twice\" ORDER BY \"Id\""));
            Assert.Equal(["a","abcdefghijklmnopqrstuvwxyz","b","c","d","品😀","NULL"],target.Lines("SELECT \"Name\" AS text FROM @dbo.\"Names\" ORDER BY NLSSORT(\"Name\",'NLS_SORT=BINARY')"));
            Assert.Equal(["1|a","2|"],target.Lines("SELECT \"Id\"||'|'||\"Code\" AS text FROM @Other.\"Named\" ORDER BY \"Id\""));
            // 表を返す関数は、呼んだ人の権限で動く。強い権限を持つ管理者からは呼べないので、作った利用者にパスワードを付けて呼ぶ。
            Assert.Equal(["3|14","4|"],target.LinesAs("dbo","SELECT \"Id\"||'|'||\"Doubled\" AS text FROM @dbo.\"AsRows\"(3) ORDER BY \"Id\""));
            // 変数の形は書き出す。中に [ があれば、実行したときに止める。
            Assert.Equal(["2"],target.LinesAs("dbo","SELECT TO_CHAR(\"Id\") AS text FROM @dbo.\"Matching\"('B%')"));
            Assert.Contains("ORA-20999",Assert.ThrowsAny<DbException>(()=>target.LinesAs("dbo","SELECT TO_CHAR(\"Id\") AS text FROM @dbo.\"Matching\"('[b]%')")).Message,StringComparison.Ordinal);
            Assert.Equal("ORA-01400",target.Try("INSERT INTO @dbo.\"Items\"(\"Id\",\"Code\") VALUES(5,'')"));
        });
        // 空の文字列のある表では、見分けられないので断る。
        using var empty=With("");
        Assert.Equal(["dbo.Names","Other.Named"],Refusals(empty).Select(static failure=>failure.Object));
        foreach(var failure in Refusals(empty)){output.WriteLine(failure.ToString());}
        // 表を外すと、その表を読む物も書き出せない。
        var failures=new List<ExportFailure>();
        Prepare(source,new("","any"){ExcludedTables=["dbo.Items"]},failures);
        Assert.Contains(failures,static failure=>failure.Object=="dbo.ZLast");
    }

    /// <summary>見本の DB の定義を、行の無い形で書き出す。作れない物は、理由を付けて外す。</summary>
    [OracleFact]public async Task TheSampleDatabaseIsCreatedWithoutTheRefusedObjects(){
        // 見本は古い形の C# で、外部キーの列が読めない。名前(FK_子_親_列)から補い、今の取り込みと同じ道で作り直す。
        // 顧客の番号の計算列は、見本に入っていない関数を使うので、普通の列にする。
        var sample=SeamlessCatalogReader.Read(typeof(AdventureWorks2017.DatabaseContainer)).Catalog;
        sample=sample with{DefaultCollation=order,Schemas=[..sample.Schemas.Select(schema=>schema with{Tables=[..schema.Tables.Select(table=>table with{ForeignKeys=[..table.ForeignKeys.Select(key=>key with{Columns=Pairs(table,key)})],Columns=[..table.Columns.Select(column=>column.ComputedDefinition?.Contains("ufn",StringComparison.OrdinalIgnoreCase)==true?column with{ComputedDefinition=null}:column)]})]})]};
        using var source=Publish(sample,null,managed:true);
        var catalog=source.Catalog;
        var (tables,others)=(new global::System.Collections.Generic.HashSet<string>(),new global::System.Collections.Generic.HashSet<string>());
        await using var target=new Target();
        var options=target.Options with{SchemaOnly=true,ExcludedTables=tables,ExcludedViews=others};
        while(true){
            var failures=new List<ExportFailure>();
            var plan=Prepare(source,options,failures);
            if(failures.Count==0){
                output.WriteLine($"表 {plan.Tables.Count} 違い {string.Join(" ",plan.Differences.GroupBy(static item=>item.Code).Select(static group=>group.Key+"="+group.Count()))}");
                break;
            }
            foreach(var failure in failures){
                output.WriteLine(failure.Object+" — "+failure.Reason);
                Assert.True((catalog.Tables.Any(table=>table.Schema+"."+table.Name==failure.Object)?tables:others).Add(failure.Object!),failure.ToString());
            }
        }
        await ExportAsync(source,options);
        // xml、hierarchyid、geography、time の列、トリガー、階層の計算列、桁の分からない小数のある表だけを外す。
        Assert.Equal(["HumanResources.Employee","HumanResources.JobCandidate","HumanResources.Shift","Person.Address","Person.Person","Production.BillOfMaterials","Production.Document","Production.Illustration","Production.Location","Production.Product",
            "Production.ProductDocument","Production.ProductModel","Production.WorkOrder","Production.WorkOrderRouting","Purchasing.PurchaseOrderDetail","Purchasing.PurchaseOrderHeader","Purchasing.Vendor",
            "Sales.SalesOrderDetail","Sales.SalesOrderHeader","Sales.Store","dbo.DatabaseLog"],tables.Order(StringComparer.Ordinal));
        var kept=sample.Schemas.SelectMany(schema=>schema.Tables.Where(table=>!tables.Contains(schema.Name+"."+table.Name))).ToArray();
        Assert.Equal(50,kept.Length);
        string Count(string from,string condition="1=1")=>Assert.Single(target.Lines("SELECT COUNT(*) AS text FROM "+from+" WHERE owner LIKE '"+target.Name.Replace("_","!_",StringComparison.Ordinal)+"!_%' ESCAPE '!' AND "+condition));
        Assert.Equal([kept.Length,kept.Length,kept.Sum(table=>table.ForeignKeys.Count(key=>!tables.Contains(key.ReferencedSchema+"."+key.ReferencedTable))),kept.Sum(static table=>table.CheckConstraints.Count),kept.Sum(static table=>table.Columns.Count(static column=>column.IsIdentity))],
            new[]{Count("all_tables"),Count("all_constraints","constraint_type='P'"),Count("all_constraints","constraint_type='R'"),Count("all_constraints","constraint_type='C' AND generated='USER NAME'"),Count("all_tab_identity_cols")}.Select(static text=>int.Parse(text,CultureInfo.InvariantCulture)));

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
            ("xml",Table("Markup",new(1,"V",new(DatabaseTypeKind.Xml,true,SqlTypeName:"xml"),false))),
            ("番号を付けられません",Table("Wide",new(1,"V",Kind("decimal",false,17,38,0),true){IdentitySeed=1,IdentityIncrement=1})),
            ("列の型に合いません",Table("Far",new(1,"V",new(DatabaseTypeKind.Byte,false,SqlTypeName:"tinyint"),true){IdentitySeed=300,IdentityIncrement=1})),
            ("重複した行を黙って捨てる",Table("Ignored",new(1,"V",integer,false)) with{AdditionalIndexes=[new("UX",null,new(SqlAdditionalIndexKind.Nonclustered,true,[new("V",false)],[],new(0,false,true,true,true)))]}),
            ("補助の関数が要る式",Table("Clock",new(1,"V",Kind("datetime",false),false,ComputedDefinition:"(getdate())"){ComputedExpression=SqlServerConstraintExpression.ParseComputed("(getdate())")})),
            ("トリガーは",new("Watched",[Id()],new("PK_Watched",[new("Id",false)]),triggers:[new("Off","",false,true),new("On","",false,false)]))];
        var failures=new List<ExportFailure>();
        var script=Script(Catalog([..cases.Select(static item=>item.Table),new("Fine",[Id()],new("PK_Fine",[new("Id",false)]),triggers:[new("Off","",false,true)])]),failures);
        foreach(var failure in failures){output.WriteLine(failure.ToString());}
        foreach(var (reason,table) in cases){Assert.Contains(failures,failure=>failure.Object=="dbo."+table.Name&&failure.Reason.Contains(reason,StringComparison.Ordinal));}
        Assert.Equal(cases.Length,failures.Count);
        Assert.Equal(["dbo.Fine"],script.BeforeRows.Select(static item=>item.Name));
        Assert.Equal("Fine",Assert.Single(script.Differences,static item=>item.Code=="ORACLE_DISABLED_TRIGGER").Name);
    }
    private static OracleSchemaScript Script(DatabaseCatalog catalog,List<ExportFailure> failures)=>new(catalog,new global::System.Collections.Generic.HashSet<(string,string,string)>(),new Dictionary<string,string>(),failures);
    [Fact]public void LongAndRepeatedNamesStayDistinct(){
        var shared=new string('あ',50);
        TableCatalog Table(string name)=>new(name,[Id(),new(1,"V",integer,false)],new("PK_"+shared,[new("Id",false)])){SecondaryIndexes=[new(shared+"1","V"),new(shared+"2","V"),new("IX","V"),new("B_IX","V")]};
        var failures=new List<ExportFailure>();
        var script=Script(Catalog(Table("A"),Table("B")),failures);
        Assert.Empty(failures);
        var names=script.BeforeRows.Concat(script.AfterRows).Select(static item=>Regex.Match(item.Sql,"(?:INDEX \"dbo\".|CONSTRAINT )\"([^\"]+)\"").Groups[1].Value).ToArray();
        output.WriteLine(string.Join("\n",names));
        Assert.Equal(10,names.Distinct().Count());
        Assert.All(names,static name=>Assert.InRange(global::System.Text.Encoding.UTF8.GetByteCount(name),2,128));
        Assert.Equal(names.Count(static name=>name is not("IX" or "B_IX")),script.Differences.Count(static item=>item.Code=="ORACLE_NAME"));
    }
    [Fact]public void NumbersContinueFromTheLastOne(){
        (decimal Seed,decimal Step,decimal? Known,decimal? Last,string Next)[] cases=[(1,1,null,null,"1"),(5,5,null,15,"20"),(100,1,null,3,"100"),(1,1,40,3,"41"),(1,1,3,40,"41"),(-1,-2,null,-5,"-7"),(0,1,null,0,"1"),(1,1,10,null,"11")];
        foreach(var (seed,step,known,last,next) in cases){
            var table=new TableCatalog("T",[Id() with{IsIdentity=true,IdentitySeed=seed,IdentityIncrement=step,InitialIdentityValue=known}],new("PK",[new("Id",false)]));
            var statement=Assert.Single(Script(Catalog(table),[]).Identity(new("dbo.T","dbo","T",[]),last));
            Assert.Contains("(START WITH "+next+")",statement.Sql);
        }
    }
    [Fact]public void StatementsAreSafeForTheTool(){
        foreach(var sql in new[]{"SELECT 1 FROM dual","BEGIN\n    x:='a''b';\nEND;"}){Assert.Equal(sql,OracleExporter.ToolText(sql));}
        foreach(var sql in new[]{"SELECT 'a\n/\nb' FROM dual","SELECT 1 -\n1 FROM dual","SELECT '"+new string('あ',2000)+"' FROM dual","SELECT '\t' FROM dual"}){
            var text=OracleExporter.ToolText(sql);
            Assert.StartsWith("DECLARE",text);
            Assert.All(text.Split('\n'),static line=>Assert.InRange(global::System.Text.Encoding.UTF8.GetByteCount(line),0,4900));
        }
    }

    // ---- 止める値と後始末 ----
    [OracleFact]public async Task AFailedExportLeavesNothingBehind(){
        var table=new TableCatalog("Items",[Id(),new(1,"At",new(DatabaseTypeKind.DateTime,true,Scale:7,SqlTypeName:"datetime2"),false),new(2,"Note",Text("nvarchar",-1),false)],new("PK_Items",[new("Id",false)]));
        Published Source(DateTime at,string note)=>Publish(Catalog(table),new(){["Items"]=[[1,DateTime.MinValue,"ok"],[2,at,note],[3,at,"ok"]]});
        await using var target=new Target();
        foreach(var (at,note,reason) in new[]{(new DateTime(1582,10,10),"ok","列 At: 1582年10月5日から14日までの日付があります。Oracle の暦には無い日なので、入れられません。(2 行)"),(new(2024,1,1),"a\0b","番号0"),(new(2024,1,1),"","NULL と見分けられません"),(new(2024,1,1),"\ud83d","途中で切れた")}){
            using var bad=Source(at,note);
            var failure=Assert.Single(Refusals(bad));
            Assert.Equal("dbo.Items",failure.Object);
            Assert.Contains(reason,failure.Reason);
            // 定義だけなら書き出せる。
            Assert.Empty(Refusals(bad,schemaOnly:true));
            await Assert.ThrowsAnyAsync<InvalidDataException>(()=>ExportAsync(bad,target.Options));
            Assert.Empty(target.Users);
        }
        using var good=Source(new(2024,1,1),"ok");
        // 途中で取り消した書き出し。
        using(var stopped=new CancellationTokenSource()){
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>ExportAsync(good,target.Options,stopped.Cancel,stopped.Token));
            Assert.Empty(target.Users);
        }
        // 前からいる利用者には触らない。
        var user=OracleExporter.Owner(target.Name,"dbo");
        target.Run("CREATE USER \""+user+"\" NO AUTHENTICATION");
        target.Run("CREATE TABLE \""+user+"\".\"kept\"(\"Id\" NUMBER(10))");
        var refused=await Assert.ThrowsAnyAsync<InvalidDataException>(()=>ExportAsync(good,target.Options));
        Assert.Contains("既にあります",refused.Message);
        Assert.Equal(["kept"],target.Lines("SELECT table_name AS text FROM all_tables WHERE owner='"+user+"'"));
        Assert.Throws<ArgumentException>(()=>exporter.ValidateName("a\"b"));
        Assert.Throws<ArgumentException>(()=>exporter.ValidateName(new string('あ',34)));
    }
}
