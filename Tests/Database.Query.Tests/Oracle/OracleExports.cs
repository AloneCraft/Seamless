using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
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
        private SeamlessCatalog? catalog;
        // 採番の位置も含むので、行を入れて番号を決めた後に読む。
        internal SeamlessCatalog Catalog=>this.catalog??=SeamlessCatalogReader.Read(database);
        public void Dispose(){
            database.Dispose();
            context.Unload();
        }
    }
    /// <summary>試験で作ったフォルダーを、終わりに消す。</summary>
    private sealed class Cleanup(string directory):IDisposable{
        public void Dispose(){if(Directory.Exists(directory)){Directory.Delete(directory,true);}}
    }
    private static Published Publish(DatabaseCatalog catalog,Dictionary<string,object?[][]>? rows=null,bool managed=false,string? storage=null){
        var options=new ViewImportOptions(IViewTranslator.For(catalog));
        var generated=managed?CSharpDatabaseGenerator.GenerateManagedImport(catalog,options):CSharpDatabaseGenerator.Generate(catalog,options);
        var context=new AssemblyLoadContext(nameof(OracleExports),isCollectible:true);
        var type=TranslatedViewImport.Compile(context,generated).GetType(generated.TypeFullName,true)!;
        // 目録を読むと、番号の付く表が全部開き、1つで約 8 MB を予約する。表の多い見本も開ける上限にする。上限は、ディスクに作る DB だけに効く。
        var database=(DatabaseContainer)Activator.CreateInstance(type,[(storage is null?DatabaseContainerOptions.InMemory:DatabaseContainerOptions.OnStorage(storage)) with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1,PageSize=1<<20,SegmentSize=1<<20,MemorySize=8<<20,ManagedMemoryLimitBytes=2L<<30}])!;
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
        /// <summary>手続きが返した行。1行の値を「|」でつなぐ。</summary>
        internal string[] Returned(string block){
            using var command=new OracleCommand(this.Named(block),this.connection);
            using var reader=command.ExecuteReader();
            var lines=new List<string>();
            while(reader.Read()){lines.Add(string.Join("|",Enumerable.Range(0,reader.FieldCount).Select(index=>reader.IsDBNull(index)?"NULL":System.Convert.ToString(reader.GetValue(index),CultureInfo.InvariantCulture))));}
            return [..lines];
        }
        /// <summary>作った利用者としてつなぎ、答えを読む。</summary>
        internal string[] LinesAs(string schema,string select){
            var user="\""+OracleExporter.Owner(this.Name,schema)+"\"";
            var password="p"+Guid.NewGuid().ToString("N");
            this.Run("ALTER USER "+user+" IDENTIFIED BY \""+password+"\"");
            this.Run("GRANT CREATE SESSION TO "+user);
            using var other=Open(user,password);
            return Lines(other,this.Named(select));
        }
        internal void RunNamed(string sql)=>this.Run(this.Named(sql));
        /// <summary>文を流し、失敗すればエラーの番号を返す。</summary>
        internal string Try(string sql){
            try{
                this.RunNamed(sql);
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

    /// <summary>決まった日時の既定値と制約は、日時の定数になる。</summary>
    [OracleFact]public async Task FixedTimesStayInTheTable(){
        (string Type,byte Scale,string Default,string Expected)[] cases=[
            ("datetime2",6,"('2026-01-02 03:04:05')","2026-01-02 03:04:05.0000000"),("datetime2",7,"('2026-01-02')","2026-01-02 00:00:00.0000000"),
            ("datetime2",7,"('20260102')","2026-01-02 00:00:00.0000000"),("datetime2",3,"('2026-01-02 03:04:05.125')","2026-01-02 03:04:05.1250000"),
            ("datetime2",6,"(N'2026-01-02T03:04:05.123456')","2026-01-02 03:04:05.1234560"),("datetime2",7,"('9999-12-31 23:59:59.9999999')","9999-12-31 23:59:59.9999999"),
            ("date",0,"('2026-01-02')","2026-01-02 00:00:00.0000000"),("date",0,"('19000101')","1900-01-01 00:00:00.0000000"),
            ("datetime",3,"('1900-01-01')","1900-01-01 00:00:00.0000000"),("datetime",3,"('19000101')","1900-01-01 00:00:00.0000000"),
            ("datetime",3,"('20260102 03:04:05')","2026-01-02 03:04:05.0000000"),("datetime",3,"('1900-01-01 00:00:00')","1900-01-01 00:00:00.0000000")];
        var dated=new TableCatalog("Dated",[Id(),..cases.Select(static (item,index)=>new ColumnCatalog(index+1,"T"+(index+1),Kind(item.Type,false,8,0,item.Scale),false,item.Default){DefaultExpression=SqlServerConstraintExpression.Parse(item.Default,check:false)})],
            new("PK_Dated",[new("Id",false)]),null,null,[new("CK_Dated","([T1]>='2000-01-01')",false){Expression=SqlServerConstraintExpression.Parse("([T1]>='2000-01-01')",check:true)}]);
        using var source=Publish(Catalog(dated),[]);
        Assert.Empty(Refusals(source));
        await Both(source,target=>{
            Assert.Equal("",target.Try("INSERT INTO @dbo.\"Dated\"(\"Id\") VALUES(1)"));
            for(var index=0;index<cases.Length;index++){
                Assert.Equal([cases[index].Expected],target.Lines($"SELECT TO_CHAR(CAST(\"T{index+1}\" AS TIMESTAMP(7)),'YYYY-MM-DD HH24:MI:SS.FF7') AS text FROM @dbo.\"Dated\""));
            }
            Assert.Equal("ORA-02290",target.Try("INSERT INTO @dbo.\"Dated\"(\"Id\",\"T1\") VALUES(2,TIMESTAMP '1999-12-31 00:00:00')"));
        });
    }

    /// <summary>書けない既定値は、それだけを外して知らせる。表、行、外部キーは残る。</summary>
    [OracleFact]public async Task DefaultsThatOracleCannotKeepAreLeftOut(){
        // どれも、言葉の設定や、日付の並びの設定で答えが変わる日付。
        static ColumnCatalog Dated(int ordinal,string name,string type,string value,bool nullable)=>new(ordinal,name,Kind(type,nullable,8,0,7),false,value){DefaultExpression=SqlServerConstraintExpression.Parse(value,check:false)};
        var dated=new TableCatalog("Dated",[Id(),Dated(1,"Swapped","datetime","('2026-01-02')",false),Dated(2,"Slashed","datetime2","('01/02/2026')",true),Dated(3,"Named","datetime2","('Jan 2 2026')",true),
            new(4,"Kept",integer,false,"((7))"){DefaultExpression=SqlServerConstraintExpression.Parse("((7))",check:false)}],new("PK_Dated",[new("Id",false)]));
        var child=new TableCatalog("Child",[Id(),new(1,"Item",integer,false)],new("PK_Child",[new("Id",false)]),null,[new("FK_Child","dbo","Dated",[("Item","Id")],"NO_ACTION","NO_ACTION")]);
        var made=new DateTime(2024,2,29,12,30,15);
        using var source=Publish(Catalog(dated,child),new(){["Dated"]=[[1,made,made,null,3]],["Child"]=[[1,1]]});
        Assert.Empty(Refusals(source));
        var left=Prepare(source,new("","any"),[]).Differences.Where(static item=>item.Code=="ORACLE_DEFAULT").ToArray();
        foreach(var difference in left){output.WriteLine(difference.Column+" "+difference.Difference);}
        Assert.Equal(["Swapped","Slashed","Named"],left.Select(static item=>item.Column));
        Assert.All(left,static item=>Assert.Contains("2026",item.Difference,StringComparison.Ordinal));
        await Both(source,target=>{
            Assert.Equal(["1|2024-02-29 12:30:15|3"],target.Lines("SELECT \"Id\"||'|'||TO_CHAR(\"Swapped\",'YYYY-MM-DD HH24:MI:SS')||'|'||\"Kept\" AS text FROM @dbo.\"Dated\""));
            Assert.Equal("ORA-01400",target.Try("INSERT INTO @dbo.\"Dated\"(\"Id\") VALUES(2)"));
            Assert.Equal("",target.Try("INSERT INTO @dbo.\"Dated\"(\"Id\",\"Swapped\") VALUES(2,TIMESTAMP '2026-01-02 00:00:00')"));
            Assert.Equal(["7||"],target.Lines("SELECT \"Kept\"||'|'||\"Slashed\"||'|'||\"Named\" AS text FROM @dbo.\"Dated\" WHERE \"Id\"=2"));
            Assert.Equal("ORA-02291",target.Try("INSERT INTO @dbo.\"Child\"(\"Id\",\"Item\") VALUES(2,9)"));
        });
    }

    /// <summary>計算列の値は書かず、書き出した先が計算する。</summary>
    [OracleFact]public async Task ComputedColumnsAreCalculatedByTheTarget(){
        var money=Kind("money",false,8,19,4);
        ColumnCatalog Computed(int ordinal,string name,DatabaseType type,string formula)=>new(ordinal,name,type,false,ComputedDefinition:formula){ComputedExpression=SqlServerConstraintExpression.ParseComputed(formula)};
        var lines=new TableCatalog("Lines",[Id(),new(1,"Price",money,false),new(2,"Rate",money,false),new(3,"Count",new(DatabaseTypeKind.Int16,false,SqlTypeName:"smallint"),false),
            new(4,"Code",Text("nvarchar",10,false),false),
            Computed(5,"Total",Kind("numeric",false,17,38,6),"(isnull(([Price]*((1.0)-[Rate]))*[Count],(0.0)))"),
            Computed(6,"Number",Text("nvarchar",25,false),"(isnull(N'SO'+CONVERT([nvarchar](23),[Id]),N'*** ERROR ***'))"),
            Computed(7,"Joined",Text("nvarchar",21,false),"(concat([Code],N'-',[Code]))")
            ],new("PK_Lines",[new("Id",false)]),[new("UQ_Lines_Number",[new("Number",false)])]);
        using var source=Publish(Catalog(lines),new(){["Lines"]=[[1,2.0001m,0.1234m,(short)3,"a"],[2,10m,0m,(short)-2,"b "]]});
        Assert.Empty(Refusals(source));
        await Both(source,static target=>{
            Assert.Equal(["1|5.259864|SO1|a-a","2|-20.000000|SO2|b -b "],target.Lines("SELECT \"Id\"||'|'||TO_CHAR(\"Total\",'FM990.000000')||'|'||\"Number\"||'|'||\"Joined\" AS text FROM @dbo.\"Lines\" ORDER BY \"Id\""));
            Assert.Equal(["NUMBER(38,6)","NVARCHAR2(25)","NVARCHAR2(2000)"],target.Lines("SELECT data_type||CASE data_type WHEN 'NUMBER' THEN '('||data_precision||','||data_scale||')' ELSE '('||char_length||')' END AS text FROM all_tab_cols WHERE owner='"
                +OracleExporter.Owner(target.Name,"dbo")+"' AND table_name='Lines' AND column_name IN('Total','Number','Joined') ORDER BY column_id"));
            Assert.Equal("",target.Try("UPDATE @dbo.\"Lines\" SET \"Count\"=1 WHERE \"Id\"=2"));
            Assert.Equal(["10"],target.Lines("SELECT \"Total\" AS text FROM @dbo.\"Lines\" WHERE \"Id\"=2"));
            Assert.Equal("ORA-54013",target.Try("INSERT INTO @dbo.\"Lines\"(\"Id\",\"Price\",\"Rate\",\"Count\",\"Code\",\"Total\") VALUES(3,1,0,1,N'c',1)"));
        });
    }

    private static ColumnCatalog Formula(int ordinal,string name,byte precision,byte scale,string formula)=>
        new(ordinal,name,Kind("decimal",false,17,precision,scale),false,ComputedDefinition:"("+formula+")"){ComputedExpression=SqlServerConstraintExpression.ParseComputed("("+formula+")")};
    // 公開した C# の計算列の値。
    private static Dictionary<int,string> Calculated(Published source,string[] names){
        var table=source.Catalog.Tables.Single();
        var answers=new Dictionary<int,string>();
#pragma warning disable SDB010
        using var read=ExportRowReader.BeginRead(source.Database,default);
#pragma warning restore SDB010
        using var rows=new ExportRowReader(ExportRowReader.Rows(read,table.ObjectName),table.Columns,null,table.Name);
        while(rows.Read()){answers.Add((int)rows["Id"],string.Join("|",names.Select(name=>((decimal)rows[name]).ToString("0.############################",CultureInfo.InvariantCulture))));}
        return answers;
    }
    /// <summary>decimal の計算列が、C# でも Oracle でも、SQL Server と同じ桁に丸めた同じ値になること。式から決まる桁と違う桁を宣言した列は、宣言した桁のまま作ること。</summary>
    [OracleFact]public async Task ComputedDecimalsKeepTheirDigits(){
        // 上の7つと、その下の1つの型と答えは、同じ計算列を SQL Server 2025 で作って読んだ値。PostgreSqlExports と同じ。
        (string Formula,byte Precision,byte Scale,string[] Answers)[] items=[("isnull([A]-[B],(0.00))",9,2,["1000000.98","-1000000.98"]),("[A]*[I]",19,2,["2147483625525163.53","2147483625525163.53"]),("[A]+(1)",9,2,["1000000.99","-999998.99"]),
            ("[A]-(100)",9,2,["999899.99","-1000099.99"]),("[A]*(1.5)",11,3,["1499999.985","-1499999.985"]),("[I]*(2.50)",14,2,["5368709117.5","-5368709117.5"]),("isnull(([A]*(1.0))*[S],(0.0))",17,3,["32766999672.33","32766999672.33"]),
            ("isnull(([M]*((1.0)-[M]))*[S],(0.0))",38,6,["-9485.71883","90387.44183"]),
            // SQL Server の桁の決まりから計算した値。丸める前は 1.52411370。
            ("[P]*[Q]",38,6,["1.524114","-1.524114"]),
            // ここから下は、式から決まる桁と違う桁。
            ("[A]+[B]",20,6,["999999","-999999"]),("[S]*(3)",12,3,["98301","-98301"])];
        var number=Kind("decimal",false,9,8,2);
        var table=new TableCatalog("Line",[Id(),new(1,"A",number,false),new(2,"B",number,false),new(3,"I",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),new(4,"S",new(DatabaseTypeKind.Int16,false,SqlTypeName:"smallint"),false),
            new(5,"P",Kind("decimal",false,17,30,4),false),new(6,"M",Kind("money",false,8,19,4),false),new(7,"Q",Kind("decimal",false,9,15,4),false),..items.Select((item,index)=>Formula(8+index,"C"+index,item.Precision,item.Scale,item.Formula))],new("PK_Line",[new("Id",false)]));
        object?[] nothing=new object?[items.Length];
        object?[][] rows=[[1,999999.99m,-0.99m,int.MaxValue,(short)32767,1.2346m,1.2345m,1.2345m,..nothing],[2,-999999.99m,0.99m,-int.MaxValue,(short)-32767,-1.2346m,-1.2345m,1.2345m,..nothing]];
        string[] names=[..items.Select(static (_,index)=>"C"+index)];
        string[] expected=[..Enumerable.Range(0,2).Select(row=>string.Join("|",items.Select(item=>item.Answers[row])))];
        foreach(var managed in new[]{false,true}){
            using var source=Publish(Catalog(table),new(){["Line"]=rows},managed);
            Assert.Empty(Refusals(source));
            Assert.Equal(expected,Calculated(source,names).OrderBy(static item=>item.Key).Select(static item=>item.Value));
            await Both(source,target=>{
                Assert.Equal(items.Select(static item=>$"{item.Precision},{item.Scale}"),target.Lines("SELECT data_precision||','||data_scale AS text FROM all_tab_cols WHERE owner='"+OracleExporter.Owner(target.Name,"dbo")+"' AND table_name='Line' AND virtual_column='YES' AND hidden_column='NO' ORDER BY column_id"));
                Assert.Equal(expected,target.Lines("SELECT "+string.Join("||'|'||",names.Select(static name=>"RTRIM(TO_CHAR(\""+name+"\",'FM99999999999999999990.999999'),'.')"))+" AS text FROM @dbo.\"Line\" ORDER BY \"Id\""));
            });
        }
    }
    /// <summary>桁の多い計算列は、SQL Server と同じ値で書き出し、C# の decimal に収まらない行があるときだけ断る。C1 は AdventureWorks の LineTotal の形。途中の桁が Oracle の数に入りきらない掛け算は、行を見ずに断る。</summary>
    [OracleFact]public async Task ReducedComputedColumnsAreRefusedOnlyWhenAnAnswerDoesNotFit(){
        var money=Kind("money",true,8,19,4);
        var table=new TableCatalog("Reduced",[Id(),new(1,"D",Kind("decimal",false,9,18,9),false),new(2,"UnitPrice",money,false),new(3,"Discount",money,false),new(4,"Qty",new(DatabaseTypeKind.Int16,false,SqlTypeName:"smallint"),false),
            Formula(5,"C0",37,18,"[D]*[D]"),Formula(6,"C1",38,6,"isnull(([UnitPrice]*((1.0)-[Discount]))*[Qty],(0.0))")],new("PK_Reduced",[new("Id",false)]));
        object?[][] same=[[1,1.5m,2024.9940m,0.02m,(short)3,null,null],[2,-0.00000001m,null,0.1234m,(short)1,null,null],[3,0m,1.2345m,0.1234m,(short)0,null,null],[4,99999.99999999m,922337203685477.5807m,0m,(short)-32768,null,null],
            [5,1.000000001m,1.2345m,0.1234m,(short)1,null,null],[6,1m,-1.2345m,0.1234m,(short)1,null,null]];
        string[] expected=["2.25|5953.48236","0.0000000000000001|0","0|0","9999999999.9980000000000001|-30223145490365729364.3776","1.000000002000000001|1.082163","1|-1.082163"];
        foreach(var managed in new[]{false,true}){
            using var source=Publish(Catalog(table),new(){["Reduced"]=same},managed);
            Assert.Empty(Refusals(source));
            Assert.Equal(expected,Calculated(source,["C0","C1"]).OrderBy(static item=>item.Key).Select(static item=>item.Value));
            await Both(source,target=>Assert.Equal(expected,target.Lines("SELECT RTRIM(TO_CHAR(\"C0\",'FM99999999999999999990.999999999999999999'),'.')||'|'||RTRIM(TO_CHAR(\"C1\",'FM99999999999999999990.999999'),'.') AS text FROM @dbo.\"Reduced\" ORDER BY \"Id\"")));
            using var other=Publish(Catalog(table),new(){["Reduced"]=[..same,[7,999999999.999999999m,1m,0m,(short)1,null,null]]},managed);
            Assert.Contains("列 C0: "+ComputedDecimalCheck.Reason+"(1 行)",Assert.Single(Refusals(other)).Reason,StringComparison.Ordinal);
            Assert.Empty(Refusals(other,schemaOnly:true));
        }
        var wide=new TableCatalog("Wide",[Id(),new(1,"P",Kind("decimal",false,17,30,10),false),Formula(2,"Square",38,6,"[P]*[P]")],new("PK_Wide",[new("Id",false)]));
        using var refused=Publish(Catalog(wide),new(){["Wide"]=[[1,1.2345678901m,null]]});
        Assert.Contains("掛け算の途中の桁が多すぎる",Assert.Single(Refusals(refused)).Reason,StringComparison.Ordinal);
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
    /// <summary>長い値があるので CLOB にした列へ、手続きから、今あるどの行よりも長い値を書ける。</summary>
    [OracleFact]public async Task AProcedureCanWriteLongerTextThanTheExistingRows(){
        var notes=new TableCatalog("Notes",[Id(),new(1,"Body",Text("nvarchar",-1),false)],new("PK_Notes",[new("Id",false)]));
        var catalog=new DatabaseCatalog("Exported",[new("dbo",[notes],[],[new("dbo","Grow",RoutineKind.StoredProcedure,null,[],[],"""
            CREATE PROCEDURE dbo.Grow AS
            BEGIN
                SET NOCOUNT ON;
                DECLARE @text nvarchar(max);
                SELECT @text=Body FROM dbo.Notes WHERE Id=1;
                SET @text=@text+@text;
                UPDATE dbo.Notes SET Body=@text+N'z' WHERE Id=1;
            END;
            """,false,1,0){SourceObjectType="P"}])],order);
        using var source=Publish(catalog,new(){["Notes"]=[[1,new string('x',3000)],[2,"short"]]});
        Assert.Empty(Refusals(source));
        await Both(source,target=>{
            target.RunNamed("BEGIN @dbo.\"Grow\"; END;");
            Assert.Equal(["6001|z","5|t"],target.Lines("SELECT LENGTH(\"Body\")||'|'||TO_CHAR(SUBSTR(\"Body\",-1)) AS text FROM @dbo.\"Notes\" ORDER BY \"Id\""));
        });
    }
    /// <summary>再帰の問い合わせの手続き(見本の uspGetBillOfMaterials の形)。</summary>
    [OracleFact]public async Task RecursiveProceduresKeepTheirAnswers(){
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
        // 部品の 2 は、1 と 3 の両方から使う。7 から先は、5段で終わる列と、6段まである列。20 は自分を部品に持つ。
        object?[][] tree=[[1,null,1,1m],[2,1,2,2m],[3,1,3,1.5m],[4,3,2,1m],[5,2,4,3m],[6,2,4,0.25m],
            ..Enumerable.Range(0,6).Select(static step=>new object?[]{10+step,7+step,8+step,1m}),..Enumerable.Range(0,7).Select(static step=>new object?[]{30+step,30+step,31+step,1m}),[50,20,20,1m]];
        using var source=Publish(catalog,new(){["Parts"]=tree,
            ["Products"]=[..Enumerable.Range(1,40).Select(static id=>new object?[]{id,"p"+id,id/4m})]});
        Assert.All(source.Generated.Routines,static routine=>Assert.False(routine.IsStub));
        Assert.Empty(Refusals(source));
        await Both(source,target=>{
            string[] Run(int start)=>target.Returned("BEGIN @dbo.\"Materials\"("+start.ToString(CultureInfo.InvariantCulture)+"); END;");
            Assert.Equal(["1|2|p2|2|0.5|0","1|3|p3|1.5|0.75|0","2|4|p4|3.25|1|1","3|2|p2|1|0.5|1","2|4|p4|3.25|1|2"],Run(1));
            Assert.Empty(Run(999));
            Assert.Equal(6,Run(7).Length);
            foreach(var start in new[]{30,20}){
                var error=Assert.ThrowsAny<DbException>(()=>Run(start));
                Assert.Contains("Number 530, State 1: The statement terminated. The maximum recursion 5 has been exhausted before statement completion.",error.Message,StringComparison.Ordinal);
            }
        });
    }
    [OracleFact]public async Task ViewsAndRoutinesAreWrittenInAWorkingOrder(){
        var amount=Kind("money",true,8,19,4);
        var items=new TableCatalog("Items",[Id(),new(1,"Code",Text("nvarchar",10,false),false),new(2,"Price",amount,false),new(3,"Long",Text("nvarchar",30),false)],new("PK_Items",[new("Id",false)]));
        var links=new TableCatalog("Links",[Id(),new(1,"Item",integer,false)],new("PK_Links",[new("Id",false)]),foreignKeys:[new("FK_Links","dbo","Items",[("Item","Id")],"NO_ACTION","NO_ACTION"){IsDisabled=true,IsNotTrusted=true}]);
        // 名前の順では、使う物が使われる物より先になる。別のスキーマの物も使う。
        var catalog=new DatabaseCatalog("Exported",[new("dbo",[items],[
            new("AFirst",[new(0,"Id",integer,false),new(1,"Doubled",amount,false)],null,"CREATE VIEW dbo.AFirst AS SELECT Id,Doubled FROM dbo.ZLast WHERE Doubled>10;"),
            new("ZLast",[new(0,"Id",integer,false),new(1,"Doubled",amount,false)],null,"CREATE VIEW dbo.ZLast AS SELECT Id,Price+Price AS Doubled FROM dbo.Items;"),
            // 文字の順で番号を付ける。
            new("Numbered",[new(0,"Id",integer,false),new(1,"Place",Kind("bigint",true,8,19),false)],null,"CREATE VIEW dbo.Numbered AS SELECT Id,ROW_NUMBER() OVER(ORDER BY Code DESC,Id) AS Place FROM dbo.Items;"),
            // 長さの違う文字の列をつなぐ。
            new("Names",[new(0,"Name",Text("nvarchar",30),false)],null,"CREATE VIEW dbo.Names AS SELECT Code AS Name FROM dbo.Items UNION SELECT Long FROM dbo.Items;")
            ],[new("dbo","AsRows",RoutineKind.TableFunction,null,[new(1,"@least",integer,false)],[new(0,"Id",integer,false),new(1,"Doubled",amount,false)],
                "CREATE FUNCTION dbo.AsRows(@least int) RETURNS TABLE AS RETURN SELECT Id,Price+Price AS Doubled FROM dbo.Items WHERE Id>=@least;",false,1,0){SourceObjectType="IF"},
                // 先頭の1件を取る。文字の順と、番号の順。
                new("dbo","Last",RoutineKind.StoredProcedure,null,[],[new(0,"Id",integer,false)],"CREATE PROCEDURE dbo.Last AS BEGIN SET NOCOUNT ON; SELECT TOP(1) Id FROM dbo.Items ORDER BY Code DESC; END;",false,1,0){SourceObjectType="P "},
                new("dbo","Oldest",RoutineKind.StoredProcedure,null,[],[new(0,"Id",integer,false)],"CREATE PROCEDURE dbo.Oldest AS BEGIN SET NOCOUNT ON; SELECT TOP(1) Id FROM dbo.Items ORDER BY Id; END;",false,1,0){SourceObjectType="P "},
                new("dbo","ByCode",RoutineKind.StoredProcedure,null,[],[new(0,"Id",integer,false)],"CREATE PROCEDURE dbo.ByCode AS BEGIN SET NOCOUNT ON; SELECT Id FROM dbo.Items ORDER BY Code DESC; END;",false,1,0){SourceObjectType="P "},
                new("dbo","Matching",RoutineKind.TableFunction,null,[new(1,"@form",Text("nvarchar",10,false),false)],[new(0,"Id",integer,false)],
                "CREATE FUNCTION dbo.Matching(@form nvarchar(10)) RETURNS TABLE AS RETURN SELECT Id FROM dbo.Items WHERE Code LIKE @form;",false,1,0){SourceObjectType="IF"}]),
            new("Other",[links],[new("Named",[new(0,"Id",integer,false),new(1,"Code",Text("nvarchar",10),false)],null,"CREATE VIEW Other.Named AS SELECT l.Id,i.Code FROM Other.Links AS l LEFT JOIN dbo.Items AS i ON i.Id=l.Item;"),
                new("Twice",[new(0,"Id",integer,false),new(1,"Doubled",amount,false)],null,"CREATE VIEW Other.Twice AS SELECT Id,Doubled FROM dbo.AFirst;")])],order);
        Published With(string code)=>Publish(catalog,new(){["Items"]=[[1,code,1.5m,"abcdefghijklmnopqrstuvwxyz"],[2,"b",6m,"b"],[3,"c",7m,null],[4,"d",null,"品😀"]],["Links"]=[[1,1],[2,9]]});
        using var source=With("a");
        foreach(var issue in source.Generated.Compatibility){output.WriteLine(issue.ToString());}
        Assert.DoesNotContain(source.Generated.Compatibility,static issue=>issue.Name is "AFirst" or "ZLast" or "AsRows" or "Matching" or "Named" or "Twice" or "Names" or "Numbered" or "Last" or "Oldest" or "ByCode");
        Assert.Empty(Refusals(source));
        // 相手の行が無いときの NULL と見分けるために、コードの列には空の文字列を入れられなくする。
        Assert.Equal([("Items","Code")],Prepare(source,new("","any"),[]).Differences.Where(static item=>item.Code=="ORACLE_FILLED_TEXT").Select(static item=>(item.Name,item.Column!)));
        Assert.Equal(["Matching"],Prepare(source,new("","any"),[]).Differences.Where(static item=>item.Code=="ORACLE_VARIABLE_LIKE").Select(static item=>item.Name));
        Assert.Equal(["ByCode","Last","Numbered"],Prepare(source,new("","any"),[]).Differences.Where(static item=>item.Code=="ORACLE_TEXT_ORDER").Select(static item=>item.Name).Order(StringComparer.Ordinal));
        await Both(source,target=>{
            Assert.Equal(["4"],target.Returned("BEGIN @dbo.\"Last\"(); END;"));
            Assert.Equal(["4","3","2","1"],target.Returned("BEGIN @dbo.\"ByCode\"(); END;"));
            Assert.Equal(["1|4","2|3","3|2","4|1"],target.Lines("SELECT \"Id\"||'|'||\"Place\" AS text FROM @dbo.\"Numbered\" ORDER BY \"Id\""));
            Assert.Equal(["1"],target.Returned("BEGIN @dbo.\"Oldest\"(); END;"));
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
        // 見本の C# は、datetime と datetime2、小数の桁を区別しない。会計年度の関数も入っていない。どれも、本物と同じ形で補う。
        sample=sample with{Schemas=[..sample.Schemas.Select(schema=>schema with{Tables=[..schema.Tables.Select(table=>table with{Columns=[..table.Columns.Select(column=>column with{Type=column.Type switch{
            {Kind:DatabaseTypeKind.DateTime}=>Kind("datetime",column.Type.IsNullable),
            {Kind:DatabaseTypeKind.Decimal,Precision:0 or null,SqlTypeName:null or "decimal" or "numeric"} when table.Name=="SalesOrderDetail"&&column.Name=="LineTotal"=>Kind("numeric",column.Type.IsNullable,17,38,6),
            {Kind:DatabaseTypeKind.Decimal,Precision:0 or null,SqlTypeName:null or "decimal" or "numeric"}=>Kind("decimal",column.Type.IsNullable,5,(byte)(column.ComputedDefinition is null?8:9),2),
            var type=>type
        }})]})]})]};
        sample=sample with{Schemas=[..sample.Schemas.Select(static schema=>schema.Name!="dbo"?schema:new SchemaCatalog(schema.Name,schema.Tables,schema.Views,[..schema.Routines.Where(static routine=>!routine.Name.StartsWith("ufnGetAccounting",StringComparison.Ordinal)),
            Dated("ufnGetAccountingStartDate","20030701"),Dated("ufnGetAccountingEndDate","20300101")]))]};
        // 見本のトリガーは、元の文だけを持つ。今の取り込みと同じく、読み取った形を付ける。
        var definitions=(from type in typeof(AdventureWorks2017.DatabaseContainer).Assembly.GetTypes() where !type.ContainsGenericParameters
            from rule in type.GetField("__SqlTableRules",BindingFlags.Static|BindingFlags.NonPublic)?.GetValue(null) as object?[]??[]
            let definition=rule!.GetType().GetProperty("Definition")?.GetValue(rule) where rule.GetType().GetProperty("Kind")!.GetValue(rule) is "Trigger"
            select ((string)definition.GetType().GetProperty("Name")!.GetValue(definition)!,(string)definition.GetType().GetProperty("Definition")!.GetValue(definition)!)).Distinct().ToDictionary();
        sample=sample with{Schemas=[..sample.Schemas.Select(schema=>schema with{Tables=[..schema.Tables.Select(table=>table with{Triggers=[..table.Triggers.Select(trigger=>trigger with{Program=SqlServerTriggerProgram.Parse(schema.Name,table.Name,trigger.Name,trigger.IsInsteadOf,definitions[trigger.Name])})]})]})]};
        var storage=Path.Combine(Path.GetTempPath(),"seamless-oracle-sample-"+Guid.NewGuid().ToString("N"));
        using var cleanup=new Cleanup(storage);
        using var source=Publish(sample,null,managed:true,storage:storage);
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
        // xml、hierarchyid、geography、time の列、階層の計算列のある表だけを外す。
        Assert.Equal(["HumanResources.Employee","HumanResources.JobCandidate","HumanResources.Shift","Person.Address","Person.Person","Production.Document","Production.Illustration","Production.ProductDocument","Production.ProductModel",
            "Sales.SalesOrderDetail","Sales.Store","dbo.DatabaseLog"],tables.Order(StringComparer.Ordinal));
        var kept=sample.Schemas.SelectMany(schema=>schema.Tables.Where(table=>!tables.Contains(schema.Name+"."+table.Name))).ToArray();
        Assert.Equal(59,kept.Length);
        string Count(string from,string condition="1=1")=>Assert.Single(target.Lines("SELECT COUNT(*) AS text FROM "+from+" WHERE owner LIKE '"+target.Name.Replace("_","!_",StringComparison.Ordinal)+"!_%' ESCAPE '!' AND "+condition));
        Assert.Equal([kept.Length,kept.Length,kept.Sum(table=>table.ForeignKeys.Count(key=>!tables.Contains(key.ReferencedSchema+"."+key.ReferencedTable))),kept.Sum(static table=>table.CheckConstraints.Count),kept.Sum(static table=>table.Columns.Count(static column=>column.IsIdentity)),kept.Sum(static table=>table.Triggers.Count(static trigger=>!trigger.IsDisabled))],
            new[]{Count("all_tables","temporary='N'"),Count("all_constraints","constraint_type='P'"),Count("all_constraints","constraint_type='R'"),Count("all_constraints","constraint_type='C' AND generated='USER NAME'"),Count("all_tab_identity_cols"),Count("all_triggers","status='ENABLED'")}.Select(static text=>int.Parse(text,CultureInfo.InvariantCulture)));

        static RoutineCatalog Dated(string name,string date){
            var function=new RoutineCatalog("dbo",name,RoutineKind.ScalarFunction,Kind("datetime"),[],[],$"CREATE FUNCTION dbo.{name}() RETURNS datetime AS BEGIN RETURN CONVERT(datetime,'{date}',112); END;",false,0,1){SourceObjectType="FN"};
            Assert.True(SqlServerRoutineCompiler.TryCompile(function,out var implementation,out var reason),reason);
            return function with{Implementation=implementation};
        }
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

    // ---- トリガー ----
    private static readonly DatabaseType small=new(DatabaseTypeKind.Int16,false,SqlTypeName:"smallint");
    private static readonly DatabaseType tiny=new(DatabaseTypeKind.Byte,false,SqlTypeName:"tinyint");
    private static TriggerCatalog Trigger(string schema,string table,string name,string body,bool insteadOf=false,string events="INSERT"){
        var sql=$"CREATE TRIGGER {schema}.{name} ON {schema}.{table} {(insteadOf?"INSTEAD OF":"AFTER")} {events} AS BEGIN {body} END;";
        return new(name,sql,insteadOf,false){Program=SqlServerTriggerProgram.Parse(schema,table,name,insteadOf,sql)??throw new InvalidDataException(name+" を読めません。")};
    }
    // 見本の DB のトリガーと同じ、行の数の確かめと、エラーの受け止めで包む。
    private static string Guarded(string body)=>$"""
        DECLARE @Count int; SET @Count=@@ROWCOUNT; IF @Count=0 RETURN; SET NOCOUNT ON;
        BEGIN TRY {body} END TRY
        BEGIN CATCH EXECUTE dbo.uspPrintError; IF @@TRANCOUNT>0 BEGIN ROLLBACK TRANSACTION; END EXECUTE dbo.uspLogError; END CATCH;
        """;
    private static string[] Lines(Target target,string columns,string table,string order="\"Id\"")=>
        target.Lines("SELECT \""+columns.Replace(",","\"||'|'||\"",StringComparison.Ordinal)+"\" AS text FROM @"+table+" ORDER BY "+order);

    /// <summary>注文と明細と履歴。明細のトリガーが見出しを書き換え、見出しのトリガーが自分の表を書き換える。</summary>
    [OracleFact]public Task TriggersFollowTheRulesOfSqlServer()=>this.Triggers(managed:false);
    /// <summary>画面の取り込みは、datetime の列を C# の DateTime にする。読み戻すと datetime2(7) になる。</summary>
    [OracleFact]public Task TriggersOfAnImportedDatabaseFollowTheRulesOfSqlServer()=>this.Triggers(managed:true);
    private async Task Triggers(bool managed){
        var money=Kind("money",false,8,19,4);
        var headers=new TableCatalog("Headers",[Id(),new(1,"Status",tiny,false),new(2,"Revision",tiny,false,DefaultDefinition:"((0))"){DefaultExpression=SqlServerConstraintExpression.Parse("((0))",check:false)},new(3,"SubTotal",Kind("money",true,8,19,4),false),new(4,"Region",integer,false),new(5,"Day",Kind("datetime",false),false)],
            new("PK_Headers",[new("Id",false)]),triggers:[
                Trigger("dbo","Headers","uHeaders",Guarded("""
                    IF NOT UPDATE(Status)
                    BEGIN UPDATE dbo.Headers SET dbo.Headers.Revision=dbo.Headers.Revision+1 WHERE dbo.Headers.Id IN (SELECT inserted.Id FROM inserted); END;
                    IF UPDATE(SubTotal)
                    BEGIN
                        DECLARE @From datetime, @To datetime;
                        SET @From=dbo.FirstDay(); SET @To=GETDATE();
                        UPDATE Log.Regions SET Log.Regions.Total=(SELECT SUM(dbo.Headers.SubTotal) FROM dbo.Headers WHERE Log.Regions.Id=dbo.Headers.Region AND dbo.Headers.Day BETWEEN @From AND @To)
                        WHERE Log.Regions.Id IN (SELECT DISTINCT inserted.Region FROM inserted WHERE inserted.Day BETWEEN @From AND @To);
                    END;
                    """),events:"UPDATE")]);
        var lines=new TableCatalog("Lines",[Id(),new(1,"Header",integer,false),new(2,"Quantity",small,false),new(3,"Price",money,false),
            new(4,"Total",money,false,ComputedDefinition:"(isnull([Quantity]*[Price],(0.00)))"){ComputedExpression=SqlServerConstraintExpression.ParseComputed("(isnull([Quantity]*[Price],(0.00)))")},
            new(5,"Note",Text("nvarchar",20,false),false),new(6,"Changed",Kind("datetime"),false)],new("PK_Lines",[new("Header",false),new("Id",false)]),triggers:[
            Trigger("dbo","Lines","iLines",Guarded("""
                INSERT INTO Log.History (Line,Kind,At,Quantity,Note)
                SELECT inserted.Id,'P',GETDATE(),inserted.Quantity,inserted.Note FROM inserted INNER JOIN dbo.Headers ON inserted.Header=dbo.Headers.Id;
                UPDATE dbo.Headers SET dbo.Headers.SubTotal=(SELECT SUM(dbo.Lines.Total) FROM dbo.Lines WHERE dbo.Headers.Id=dbo.Lines.Header) WHERE dbo.Headers.Id IN (SELECT inserted.Header FROM inserted);
                """)),
            Trigger("dbo","Lines","uLines",Guarded("""
                IF UPDATE(Quantity) OR UPDATE(Price)
                BEGIN
                    INSERT INTO Log.History (Line,Kind,At,Quantity,Note) SELECT inserted.Id,'U',GETDATE(),inserted.Quantity,deleted.Note FROM inserted INNER JOIN deleted ON inserted.Id=deleted.Id;
                    UPDATE dbo.Headers SET dbo.Headers.SubTotal=(SELECT SUM(dbo.Lines.Total) FROM dbo.Lines WHERE dbo.Headers.Id=dbo.Lines.Header) WHERE dbo.Headers.Id IN (SELECT inserted.Header FROM inserted);
                    UPDATE dbo.Lines SET dbo.Lines.Changed=GETDATE() FROM inserted WHERE inserted.Header=dbo.Lines.Header AND inserted.Id=dbo.Lines.Id;
                END;
                """),events:"UPDATE"),
            // uLines がこの表を書き換えると、内側の文でも動く。外の文の行は、その後で、別に読む。
            Trigger("dbo","Lines","vLines","UPDATE Log.Regions SET Rows=(SELECT COUNT(*) FROM inserted) WHERE Id=2;",events:"UPDATE"),
            Trigger("dbo","Lines","zLines","""
                DECLARE @Bad smallint, @Id int;
                SELECT @Bad=i.Quantity,@Id=i.Id FROM inserted AS i WHERE i.Quantity<0;
                IF @Bad IS NOT NULL BEGIN RAISERROR ('Line %d has %d.',16,1,@Id,@Bad); ROLLBACK TRANSACTION; END;
                """,events:"INSERT,UPDATE"),
            // 行が無くても動く。
            Trigger("dbo","Lines","dLines","""
                UPDATE Log.Regions SET Deleted=Deleted+1,Rows=(SELECT COUNT(*) FROM deleted) WHERE Id=1;
                UPDATE r SET Last=d.Id FROM Log.Regions AS r INNER JOIN deleted AS d ON r.Id=d.Id AND d.Header=1 WHERE d.Quantity>0;
                """,events:"DELETE")]);
        var history=new TableCatalog("History",[Id() with{IsIdentity=true,IdentitySeed=1,IdentityIncrement=1},new(1,"Line",integer,false),new(2,"Kind",Text("nchar",1,false),false),new(3,"At",Kind("datetime",false),false),new(4,"Quantity",integer,false),new(5,"Note",Text("nvarchar",20,false),false)],new("PK_History",[new("Id",false)]));
        var regions=new TableCatalog("Regions",[Id(),new(1,"Total",Kind("money",true,8,19,4),false),new(2,"Deleted",integer,false),new(3,"Rows",integer,false),new(4,"Last",new(DatabaseTypeKind.Int32,true,SqlTypeName:"int"),false)],new("PK_Regions",[new("Id",false)]));
        var vendors=new TableCatalog("Vendors",[Id()],new("PK_Vendors",[new("Id",false)]),triggers:[
            Trigger("dbo","Vendors","dVendors",Guarded("DECLARE @D int; SELECT @D=COUNT(*) FROM deleted; IF @D>0 BEGIN RAISERROR (N'Vendors cannot be deleted.',10,1); IF @@TRANCOUNT>0 BEGIN ROLLBACK TRANSACTION; END END;"),insteadOf:true,events:"DELETE")]);
        var function=new RoutineCatalog("dbo","FirstDay",RoutineKind.ScalarFunction,Kind("datetime"),[],[],"CREATE FUNCTION dbo.FirstDay() RETURNS datetime AS BEGIN RETURN CONVERT(datetime,'20240101',112); END;",false,0,1){SourceObjectType="FN"};
        Assert.True(SqlServerRoutineCompiler.TryCompile(function,out var implementation,out var reason),reason);
        function=function with{Implementation=implementation};
        var catalog=new DatabaseCatalog("Exported",[new("dbo",[headers,lines,vendors],[],[function,
            new("dbo","uspPrintError",RoutineKind.StoredProcedure,null,[],[],"CREATE PROCEDURE dbo.uspPrintError AS BEGIN SET NOCOUNT ON; END;",false,1,0){SourceObjectType="P"},
            new("dbo","uspLogError",RoutineKind.StoredProcedure,null,[],[],"CREATE PROCEDURE dbo.uspLogError AS BEGIN SET NOCOUNT ON; END;",false,1,0){SourceObjectType="P"}]),new("Log",[history,regions])],order);
        using var source=Publish(catalog,new(){["Headers"]=[[1,(byte)1,(byte)0,null,1,new DateTime(2024,5,1)],[2,(byte)1,(byte)0,null,2,new DateTime(2023,5,1)]],["Lines"]=[[1,1,(short)1,1m,null,"old",null]],["Regions"]=[[1,null,0,0,null],[2,null,0,0,null]],["Vendors"]=[[1]]},managed);
        foreach(var issue in source.Generated.Compatibility){output.WriteLine(issue.ToString());}
        Assert.Empty(Refusals(source));
        var notices=Prepare(source,new("","any"),[]).Differences.Where(static item=>item.Code=="ORACLE_TRIGGER_ROLLBACK").ToArray();
        foreach(var notice in notices){output.WriteLine(notice.Name+" "+notice.Difference);}
        Assert.Equal(["Headers","Lines","Lines","Lines","Lines","Lines","Vendors"],notices.Select(static item=>item.Name).Order(StringComparer.Ordinal));
        Assert.Equal(4,notices.Count(static item=>item.Difference.Contains("dbo.uspLogError",StringComparison.Ordinal)));
        await Both(source,target=>{
            // 書き出すときは、まだトリガーが無い。
            Assert.Equal(["1|0|","2|0|"],Lines(target,"Id,Revision,SubTotal","dbo.\"Headers\""));
            Assert.Empty(Lines(target,"Id","Log.\"History\""));
            // 1つの文で3行。見出しは1回ずつ変わり、版は1つずつ上がる。範囲の外の日の見出しは合計しない。空の文字列も運ぶ。
            Assert.Equal("",target.Try("INSERT INTO @dbo.\"Lines\"(\"Id\",\"Header\",\"Quantity\",\"Price\",\"Note\") VALUES(2,1,2,10,'b'),(3,1,3,1.5,''),(4,2,1,7,'d')"));
            Assert.Equal(["1|1|25.5","2|1|7"],Lines(target,"Id,Revision,SubTotal","dbo.\"Headers\""));
            Assert.Equal(["2|P|2|b","3|P|3|","4|P|1|d"],Lines(target,"Line,Kind,Quantity,Note","Log.\"History\"","\"Line\""));
            Assert.Equal(["1|25.5","2|"],Lines(target,"Id,Total","Log.\"Regions\""));
            // 値の変わらない更新でも、書いた列として数える。
            Assert.Equal("",target.Try("UPDATE @dbo.\"Lines\" SET \"Quantity\"=\"Quantity\" WHERE \"Header\"=1"));
            Assert.Equal(["1|2|25.5","2|1|7"],Lines(target,"Id,Revision,SubTotal","dbo.\"Headers\""));
            Assert.Equal(["1|0","2|3"],Lines(target,"Id,Rows","Log.\"Regions\""));
            Assert.Equal(["1|1","2|1","3|1","4|"],target.Lines("SELECT \"Id\"||'|'||NVL2(\"Changed\",1,NULL) AS text FROM @dbo.\"Lines\" ORDER BY \"Id\""));
            Assert.Equal(["1|old","2|b","3|"],target.Lines("SELECT \"Line\"||'|'||\"Note\" AS text FROM @Log.\"History\" WHERE \"Kind\"='U' ORDER BY \"Line\""));
            // ほかの列だけの更新と、行の無い更新では、何もしない。
            Assert.Equal("",target.Try("UPDATE @dbo.\"Lines\" SET \"Note\"='x' WHERE \"Id\"=4"));
            Assert.Equal("",target.Try("UPDATE @dbo.\"Lines\" SET \"Quantity\"=9 WHERE \"Id\"=99"));
            Assert.Equal(["6"],target.Lines("SELECT TO_CHAR(COUNT(*)) AS text FROM @Log.\"History\""));
            // 見出しの状態を書けば、版は上がらない。
            Assert.Equal("",target.Try("UPDATE @dbo.\"Headers\" SET \"Status\"=2"));
            Assert.Equal("",target.Try("UPDATE @dbo.\"Headers\" SET \"Region\"=1"));
            Assert.Equal(["1|3|25.5","2|2|7"],Lines(target,"Id,Revision,SubTotal","dbo.\"Headers\""));
            Assert.Equal("",target.Try("DELETE FROM @dbo.\"Lines\" WHERE \"Id\"=99"));
            Assert.Equal("",target.Try("DELETE FROM @dbo.\"Lines\" WHERE \"Id\" IN(2,3)"));
            Assert.Equal(["1|2|2|","2|0|0|2"],Lines(target,"Id,Deleted,Rows,Last","Log.\"Regions\""));
            // 失敗した文は、トリガーの書き込みごと消える。同じ取引で前に書いた分は残る。次の文は、また動く。
            var error=Assert.ThrowsAny<global::System.Data.Common.DbException>(()=>target.RunNamed("INSERT INTO @dbo.\"Lines\"(\"Id\",\"Header\",\"Quantity\",\"Price\",\"Note\") VALUES(5,1,1,1,'e'),(6,1,-7,1,'f')"));
            Assert.Contains("Line 6 has -7.",error.Message);
            Assert.Equal(["6"],target.Lines("SELECT TO_CHAR(COUNT(*)) AS text FROM @Log.\"History\""));
            Assert.Equal(["1|3|25.5","2|2|7"],Lines(target,"Id,Revision,SubTotal","dbo.\"Headers\""));
            // 版の桁があふれると、見出しのトリガーが失敗する。もう一度動くときの印も、元に戻る。
            Assert.Equal("",target.Try("UPDATE @dbo.\"Headers\" SET \"Revision\"=255,\"Status\"=1 WHERE \"Id\"=1"));
            Assert.NotEqual("",target.Try("UPDATE @dbo.\"Headers\" SET \"Region\"=1 WHERE \"Id\"=1"));
            Assert.Equal("",target.Try("UPDATE @dbo.\"Headers\" SET \"Region\"=1 WHERE \"Id\"=2"));
            Assert.Equal(["1|255","2|3"],Lines(target,"Id,Revision","dbo.\"Headers\""));
            Assert.Contains("Vendors cannot be deleted.",Assert.ThrowsAny<global::System.Data.Common.DbException>(()=>target.RunNamed("DELETE FROM @dbo.\"Vendors\"")).Message);
            Assert.Equal("",target.Try("DELETE FROM @dbo.\"Vendors\" WHERE \"Id\"=9"));
        });
    }

    /// <summary>同じ動きにできないトリガーは、理由を付けて表ごと断る。</summary>
    [Fact]public void TriggersWithoutTheSameBehaviourAreRefused(){
        static TableCatalog Table(string name,string body,string events="INSERT",ForeignKeyCatalog? key=null)=>new(name,[Id(),new(1,"V",integer,false),new(2,"Long",Text("nvarchar",-1),false){Type=Text("nvarchar",3000)}],new("PK_"+name,[new("Id",false)]),
            foreignKeys:key is null?[]:[key],triggers:[Trigger("dbo",name,"t"+name,body,events:events)]);
        (string Reason,TableCatalog Table)[] cases=[
            ("RAISERROR のすぐ後で取り消して終わる形",Table("Warned","RAISERROR ('x',16,1);")),
            ("RETURN で終わらずに続き",Table("Running","IF (SELECT COUNT(*) FROM inserted)>1 BEGIN RAISERROR ('x',16,1); ROLLBACK TRANSACTION; END; UPDATE dbo.Plain SET V=1 WHERE Id=1;")),
            ("2つ以上の行が当たりえます",Table("Many","UPDATE dbo.Plain SET V=inserted.V FROM inserted WHERE dbo.Plain.Id=inserted.V;")),
            ("NOT の中に IN",Table("Missing","UPDATE dbo.Plain SET V=1 WHERE NOT dbo.Plain.Id IN (SELECT inserted.V FROM inserted);")),
            ("@@ROWCOUNT は、最初の文",Table("Late","DECLARE @n int; UPDATE dbo.Plain SET V=1 WHERE Id=1; SET @n=@@ROWCOUNT; IF @n>1 BEGIN UPDATE dbo.Plain SET V=2 WHERE Id=1; END;")),
            ("互いの書き込みで動きます",Table("Ping","UPDATE dbo.Pong SET V=1 WHERE Id=1;","UPDATE")),
            ("互いの書き込みで動きます",Table("Pong","UPDATE dbo.Ping SET V=1 WHERE Id=1;","UPDATE")),
            ("がまとめて読めないため",Table("Child","UPDATE dbo.Plain SET V=1 WHERE Id=1;","DELETE",new("FK_Child","dbo","Plain",[("V","Id")],"CASCADE","NO_ACTION"))),
            ("使う表がありません",Table("Lost","UPDATE dbo.Nothing SET V=1 WHERE Id=1;")),
            ("CLOB",Table("Large","UPDATE dbo.Plain SET V=1 FROM inserted WHERE dbo.Plain.Id=inserted.Id AND inserted.Long IS NULL;")),
            ("Print",Table("Loud","PRINT 'x';"))];
        var plain=new TableCatalog("Plain",[Id(),new(1,"V",integer,false)],new("PK_Plain",[new("Id",false)]));
        var catalog=Catalog([plain,..cases.Select(static item=>item.Table),new("Fine",[Id()],new("PK_Fine",[new("Id",false)]),triggers:[new("Off","",false,true)])]);
        var failures=new List<ExportFailure>();
        var triggers=new OracleExportTriggers(catalog,new global::System.Collections.Generic.HashSet<(string,string,string)>(),new Dictionary<string,string>(),null,new global::System.Collections.Generic.HashSet<(string,string)>(),failures);
        foreach(var failure in failures){output.WriteLine(failure.ToString());}
        foreach(var (reason,table) in cases){Assert.Contains(reason,Assert.Single(failures,failure=>failure.Object=="dbo."+table.Name).Reason);}
        Assert.Equal(cases.Length,failures.Count);
        Assert.Empty(triggers.Definitions);
        Assert.Empty(triggers.Differences);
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
            ("補助の関数が要る式",Table("Clock",new(1,"V",Kind("datetime",false),false,ComputedDefinition:"(getdate())"){ComputedExpression=SqlServerConstraintExpression.ParseComputed("(getdate())")}))];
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
    /// <summary>行に残っていない番号も、書き出した先でもう1度使わない。行の無い表でも同じ。</summary>
    [OracleFact]public async Task NumbersThatAreNoLongerInTheRowsAreNotUsedAgain(){
        TableCatalog Numbered(string name,decimal seed,decimal step)=>new(name,[Id() with{IsIdentity=true,IdentitySeed=seed,IdentityIncrement=step},new(1,"Score",Id().Type,false)],new("PK_"+name,[new("Id",false)]));
        var storage=Path.Combine(Path.GetTempPath(),"seamless-oracle-numbers-"+Guid.NewGuid().ToString("N"));
        try{
            using var source=Publish(Catalog(Numbered("Unused",5,2),Numbered("Emptied",1,1),Numbered("Behind",1,3),Numbered("Falling",-1,-1),Numbered("Ahead",1,1)),
                new(){["Behind"]=[[4,0]],["Falling"]=[[-3,0]],["Ahead"]=[[50,0]]},storage:storage);
            foreach(var (table,last) in new[]{("Emptied",7m),("Behind",10m),("Falling",-9m),("Ahead",20m)}){source.Database.SetImportedIdentityInitialValue("dbo",table,"Id",last);}
            await Both(source,static target=>{
                foreach(var (table,next) in new[]{("Unused","5"),("Emptied","8"),("Behind","13"),("Falling","-10"),("Ahead","51")}){
                    target.RunNamed("INSERT INTO @dbo.\""+table+"\"(\"Score\") VALUES(1)");
                    Assert.Equal((table,next),(table,Assert.Single(target.Lines("SELECT \"Id\" FROM @dbo.\""+table+"\" WHERE \"Score\"=1"))));
                }
            });
        }finally{if(Directory.Exists(storage)){Directory.Delete(storage,true);}}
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
