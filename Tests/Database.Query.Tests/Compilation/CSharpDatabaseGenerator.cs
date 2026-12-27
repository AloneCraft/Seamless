using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;

namespace Database.Compilation.Tests;

public sealed class CSharpDatabaseGenerator{
    [Fact]
    public void ExportRestoresImportedTableFunctionsFromPublishedSetBodies(){
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var value=new ColumnCatalog(0,"Value",integer,false);
        var threshold=new ParameterCatalog(1,"@minimum",integer,false);
        var items=new TableCatalog("Items",[value],new("PK_Items",[new("Value",false)]));
        var inline=new RoutineCatalog("dbo","InlineProbe",RoutineKind.TableFunction,null,[threshold],[value],"""
            CREATE FUNCTION dbo.InlineProbe(@minimum int) RETURNS TABLE AS RETURN (
                SELECT Value FROM dbo.Items WHERE Value >= @minimum
            );
            """,false,1,1){SourceObjectType="IF"};
        var multi=new RoutineCatalog("dbo","MultiProbe",RoutineKind.TableFunction,null,[threshold],[value],"""
            CREATE FUNCTION dbo.MultiProbe(@minimum int) RETURNS @rows TABLE (Value int NOT NULL) AS BEGIN
                INSERT INTO @rows SELECT Value FROM dbo.Items WHERE Value >= @minimum;
                RETURN;
            END;
            """,false,1,1){SourceObjectType="TF"};
        var catalog=new DatabaseCatalog("FunctionExportProbe",[new("dbo",[items],routines:[inline,multi])],"Latin1_General_100_BIN2");
        var generated=global::Seamless.Database.Rdbms.CSharpDatabaseGenerator.Generate(catalog,
            new ViewImportOptions(new global::Seamless.Database.SqlServer.SqlServerViewTranslator()));
        //引数と戻り列をC#の型と名前から導ける関数には、SQLの署名を重ねて宣言しない。
        Assert.DoesNotContain(generated.Files,file=>file.Content.Contains("RoutineRules",StringComparison.Ordinal));
        var snapshot=NativeCompilationSnapshot.Create("imported-table-functions",
            generated.Files.Select(file=>new NativeSourceFile(file.RelativePath,file.Content)));
        var analysis=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(snapshot,generated.TypeFullName);
        Assert.Empty(analysis.Diagnostics);
        var inlineQuery=Assert.Single(analysis.Database.Queries,query=>query.Name=="InlineProbe");
        Assert.True(inlineQuery.IsInlineTableFunction);
        var multiQuery=Assert.Single(analysis.Database.Queries,query=>query.Name=="MultiProbe");
        var table=Assert.IsType<NativeTableFunction>(multiQuery.TableFunction);
        Assert.Equal("Value",Assert.Single(table.Columns).Name);
        Assert.IsType<NativeTableFunctionInsert>(Assert.Single(table.Statements));
        var exported=new VendorSqlGenerator().Generate(analysis.Database,SqlVendor.SqlServer);
        Assert.Empty(exported.Diagnostics);
        Assert.Contains("CREATE FUNCTION [dbo].[InlineProbe] (@minimum int) RETURNS TABLE AS RETURN",exported.SchemaSql,StringComparison.Ordinal);
        Assert.Contains("CREATE FUNCTION [dbo].[MultiProbe] (@minimum int) RETURNS @",exported.SchemaSql,StringComparison.Ordinal);
    }

    /// <summary>表の形の引数を使う手続きを書くときは、その表の型も作る。型が無いと SQL Server は手続きを作れない(2715)。</summary>
    [global::Database.Verification.Tests.SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task VendorSqlCreatesTheTableTypesOfProcedureParameters(){
        DatabaseType number=new(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var items=new TableCatalog("Items",[new(0,"Id",number,false)],new("PK_Items",[new("Id",false)]));
        var total=new RoutineCatalog("dbo","Total",RoutineKind.StoredProcedure,null,
            [new(1,"@rows",new(DatabaseTypeKind.Object,true),false,true){TableType=new("lists","Values")}],[new(0,"Total",number with{IsNullable=true},false)],
            "CREATE PROCEDURE dbo.Total @rows lists.[Values] READONLY AS BEGIN SET NOCOUNT ON; SELECT SUM(Value) AS Total FROM @rows; END",false,1,0){SourceObjectType="P "};
        var catalog=new DatabaseCatalog("TableParameter",[new("dbo",[items],routines:[total]),new("lists",[])],"Latin1_General_100_CI_AS"){
            ImportedSqlAliases=new([],[]){TableTypes=[new("lists","Values",new(false,[new("Value","int",null,4,10,0,false,null)],[]))]}
        };
        var generated=global::Seamless.Database.Rdbms.CSharpDatabaseGenerator.Generate(catalog,
            new ViewImportOptions(new global::Seamless.Database.SqlServer.SqlServerViewTranslator()));
        var snapshot=NativeCompilationSnapshot.Create("table-parameter",generated.Files.Select(static file=>new NativeSourceFile(file.RelativePath,file.Content)));
        var analysis=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(snapshot,generated.TypeFullName);
        Assert.Empty(analysis.Diagnostics);
        var exported=new VendorSqlGenerator().Generate(analysis.Database,SqlVendor.SqlServer);
        Assert.Empty(exported.Diagnostics);
        await ApplyAsync(exported.Statements,"INSERT dbo.Items VALUES(1); DECLARE @rows lists.[Values]; INSERT @rows VALUES(2),(3); EXEC dbo.Total @rows;",5);
    }

    /// <summary>書き出せない表を読むビューは、壊れた文を出さずに理由を付けて断る。式の中で読むビューも同じ。</summary>
    [Fact]
    public void VendorSqlRefusesObjectsThatReadRefusedTables(){
        var number=new NativeColumn("Id","System.Int32",false);
        var good=new NativeTable("dbo","Good","Good",[number],["Id"]);
        var broken=new NativeTable("dbo","Broken","Broken",[number],["Id"]){SourceFeatures="[]"};
        NativeQueryDefinition View(string name,NativeQuery query)=>new(name,"dbo",[],query,default!){IsView=true};
        var database=new NativeDatabaseDefinition("Refused","",[good,broken],[
            View("Direct",new(broken,[])),
            View("Joined",new(good,[new NativeFilter(new NativeBinaryExpression("==",new NativeColumnExpression("Id"),new NativeScalarQuery(new(broken,[new NativeAggregate("Max",new NativeColumnExpression("Id"))]))))])),
            View("Kept",new(good,[]))
        ]);
        var exported=new VendorSqlGenerator().Generate(database,SqlVendor.SqlServer);
        Assert.Equal(["Kept"],exported.Queries.Select(static query=>query.Name));
        Assert.DoesNotContain("[Broken]",exported.SchemaSql,StringComparison.Ordinal);
        Assert.Equal(["Broken","Direct","Joined"],exported.Diagnostics.Select(static item=>item.ObjectName!).Order(StringComparer.Ordinal));
    }

    private static async Task ApplyAsync(IEnumerable<string> statements,string probe,int expected){
        var settings=new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")!){InitialCatalog="master",Pooling=false};
        var name="SeamlessSqlCheck_"+Guid.NewGuid().ToString("N");
        await using var server=new Microsoft.Data.SqlClient.SqlConnection(settings.ConnectionString);
        await server.OpenAsync();
        await Run(server,$"CREATE DATABASE [{name}]");
        try{
            settings.InitialCatalog=name;
            await using var target=new Microsoft.Data.SqlClient.SqlConnection(settings.ConnectionString);
            await target.OpenAsync();
            foreach(var statement in statements){await Run(target,statement);}
            await using var command=new Microsoft.Data.SqlClient.SqlCommand(probe,target);
            Assert.Equal(expected,Convert.ToInt32(await command.ExecuteScalarAsync()));
        }finally{await Run(server,$"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;DROP DATABASE [{name}]");}

        static async Task Run(Microsoft.Data.SqlClient.SqlConnection connection,string sql){
            await using var command=new Microsoft.Data.SqlClient.SqlCommand(sql,connection){CommandTimeout=120};
            await command.ExecuteNonQueryAsync();
        }
    }

    // 文字の計算列の長さは、読む列の長さで決まる。読まない列には、長さを付けない。
    [Fact]
    public void TextReadByComputedColumnsKeepsItsLength(){
        var text=new DatabaseType(DatabaseTypeKind.String,true,MaximumLength:20,SqlTypeName:"nvarchar");
        var items=new TableCatalog("Items",[
            new(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
            new(1,"Word",text,false),
            new(2,"Note",text with{MaximumLength=30},false),
            new(3,"Shown",text with{IsNullable=false,MaximumLength=22},false,ComputedDefinition:"(concat(N'[',[Word],N']'))")
        ],new("PK_Items",[new("Id",false)]));
        var generated=global::Seamless.Database.Rdbms.CSharpDatabaseGenerator.Generate(new("Sized",[new("dbo",[items])],"Latin1_General_100_BIN2"),
            new ViewImportOptions(new global::Seamless.Database.SqlServer.SqlServerViewTranslator()));
        var source=string.Join("\n",generated.Files.Select(static file=>file.Content));
        Assert.Contains("MaxLength(20)",source,StringComparison.Ordinal);
        Assert.DoesNotContain("MaxLength(30)",source,StringComparison.Ordinal);
        var snapshot=NativeCompilationSnapshot.Create("sized",generated.Files.Select(static file=>new NativeSourceFile(file.RelativePath,file.Content)));
        var analysis=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(snapshot,generated.TypeFullName);
        Assert.Empty(analysis.Diagnostics);
        foreach(var vendor in new[]{SqlVendor.SqlServer,SqlVendor.MySql,SqlVendor.PostgreSql}){
            Assert.Empty(new VendorSqlGenerator().Generate(analysis.Database,vendor).Diagnostics);
        }
    }

    // 本物の SQL Server で確かめた動き: 長すぎる値は 2628、後ろの空白だけが入らなければ切る、NULL はそのまま。
    [Fact]
    public void SizedFunctionColumnsStopTooLongValuesAndKeepTheirSqlWidth(){
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var word=new DatabaseType(DatabaseTypeKind.String,true,MaximumLength:20,SqlTypeName:"nvarchar");
        var items=new TableCatalog("Items",[new(0,"Id",integer,false),new(1,"Word",word,false)],new("PK_Items",[new("Id",false)]));
        var sized=new RoutineCatalog("dbo","Sized",RoutineKind.TableFunction,null,[new(1,"@id",integer,false)],
            [new(0,"Id",integer,false),new(1,"Word",word with{MaximumLength=3},false)],"""
            CREATE FUNCTION dbo.Sized(@id int) RETURNS @rows TABLE (Id int NOT NULL,Word nvarchar(3) NULL) AS BEGIN
                INSERT INTO @rows SELECT Id,Word FROM dbo.Items WHERE Id=@id;
                RETURN;
            END;
            """,false,1,1){SourceObjectType="TF"};
        var generated=global::Seamless.Database.Rdbms.CSharpDatabaseGenerator.Generate(
            new("SizedFunctions",[new("dbo",[items],routines:[sized])],"Latin1_General_100_BIN2"),
            new ViewImportOptions(new global::Seamless.Database.SqlServer.SqlServerViewTranslator()));
        Assert.All(generated.Routines,static routine=>Assert.Null(routine.CompilationDiagnostic));
        Assert.Contains(generated.Files,static file=>file.Content.Contains("DataAnnotations.MaxLength(3)]string? Word",StringComparison.Ordinal));
        const string probe="""
            using SizedFunctions.Extensions;
            public static class Probe{
                public static string? Run(string? word){
                    using var db=new SizedFunctions.DatabaseContainer(global::Seamless.Database.DatabaseContainerOptions.InMemory);
                    db.dbo.Items.Insert(new(new(1),word));
                    foreach(var row in db.dbo.Sized(1)){return row.Word;}
                    return "行が無い";
                }
            }
            """;
        var context=new global::System.Runtime.Loader.AssemblyLoadContext(nameof(SizedFunctionColumnsStopTooLongValuesAndKeepTheirSqlWidth),isCollectible:true);
        try{
            var run=global::Database.Verification.Tests.TranslatedViewImport.Compile(context,generated with{Files=[..generated.Files,new("Probe.cs",probe)]})
                .GetType("Probe",true)!.GetMethod("Run")!.CreateDelegate<Func<string?,string?>>();
            foreach(var (input,expected) in new(string?,string?)[]{("abc","abc"),("ab     ","ab "),("",""),(null,null)}){Assert.Equal(expected,run(input));}
            Assert.Equal(2628,Assert.Throws<global::Seamless.Database.SqlServer.Functions.SqlFunctionException>(()=>run("abcd")).Number);
        }finally{context.Unload();}
        var analysis=Analyze(static content=>content);
        Assert.Empty(analysis.Diagnostics);
        var exported=new VendorSqlGenerator().Generate(analysis.Database,SqlVendor.SqlServer);
        Assert.Empty(exported.Diagnostics);
        Assert.Contains("[Word] nvarchar(3)",exported.SchemaSql,StringComparison.Ordinal);
        // 列の長さと違う長さで確かめると、C# だけが長い値を通す。違う動きの SQL にはしない。
        var wider=Analyze(static content=>global::System.Text.RegularExpressions.Regex.Replace(content,@"(FitString\(.+?),3\)","$1,4)"));
        Assert.Contains(wider.Diagnostics,static diagnostic=>diagnostic.Message.Contains("FitString",StringComparison.Ordinal));

        global::Seamless.Database.Rdbms.NativeAnalysisResult Analyze(Func<string,string> change)=>new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(
            NativeCompilationSnapshot.Create("sized-functions",generated.Files.Select(file=>new NativeSourceFile(file.RelativePath,change(file.Content)))),generated.TypeFullName);
    }

    [Fact]
    public void FunctionsReadViewsAndViewsUseThoseFunctions(){
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var value=new ColumnCatalog(0,"Value",integer,false);
        var threshold=new ParameterCatalog(1,"@minimum",integer with{IsNullable=true},false);
        var catalog=new DatabaseCatalog("ViewReaders",[new("dbo",[new TableCatalog("Items",[value],new("PK_Items",[new("Value",false)]))],
            views:[new("Large",[value],null,"CREATE VIEW dbo.Large AS SELECT Value FROM dbo.Items WHERE Value>10;"),
                new("Counted",[value,new(1,"Many",integer with{IsNullable=true},false)],null,"CREATE VIEW dbo.Counted AS SELECT Value,dbo.LargeCount(Value) AS Many FROM dbo.Items;")],
            routines:[
                new("dbo","LargeFrom",RoutineKind.TableFunction,null,[threshold],[value],
                    "CREATE FUNCTION dbo.LargeFrom(@minimum int) RETURNS TABLE AS RETURN SELECT Value FROM dbo.Large WHERE Value>=@minimum;",false,1,1){SourceObjectType="IF"},
                new("dbo","LargeCount",RoutineKind.ScalarFunction,integer with{IsNullable=true},[threshold],[],
                    "CREATE FUNCTION dbo.LargeCount(@minimum int) RETURNS int AS BEGIN DECLARE @many int; SELECT @many=COUNT(*) FROM dbo.Large WHERE Value>=@minimum; RETURN @many; END;",false,1,1){SourceObjectType="FN"}
            ])],"Latin1_General_100_BIN2");
        var generated=global::Seamless.Database.Rdbms.CSharpDatabaseGenerator.Generate(catalog,
            new ViewImportOptions(new global::Seamless.Database.SqlServer.SqlServerViewTranslator()));
        Assert.All(generated.Routines,static routine=>Assert.Null(routine.CompilationDiagnostic));
        Assert.Empty(generated.Compatibility);
        var snapshot=NativeCompilationSnapshot.Create("view-readers",generated.Files.Select(file=>new NativeSourceFile(file.RelativePath,file.Content)));
        var analysis=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(snapshot,generated.TypeFullName);
        Assert.Empty(analysis.Diagnostics);
        var exported=new VendorSqlGenerator().Generate(analysis.Database,SqlVendor.SqlServer);
        Assert.Empty(exported.Diagnostics);
        foreach(var name in new[]{"Large","Counted","LargeFrom","LargeCount"}){Assert.Contains($"[dbo].[{name}]",exported.SchemaSql,StringComparison.Ordinal);}
    }

    /// <summary>手続きから呼ぶスカラー関数は、ビューの有る無しに関わらず、作った C# の中で見つかること。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProceduresCallImportedScalarFunctions(bool viewed){
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var value=new ColumnCatalog(0,"Value",integer,false);
        var given=new ParameterCatalog(1,"@given",integer with{IsNullable=true},false);
        var catalog=new DatabaseCatalog("Callers",[new("dbo",[new TableCatalog("Items",[value],new("PK_Items",[new("Value",false)]))],
            views:viewed?[new("Large",[value],null,"CREATE VIEW dbo.Large AS SELECT Value FROM dbo.Items WHERE Value>10;")]:[],
            routines:[
                new("dbo","CountFrom",RoutineKind.ScalarFunction,integer with{IsNullable=true},[given],[],
                    "CREATE FUNCTION dbo.CountFrom(@given int) RETURNS int AS BEGIN DECLARE @many int; SELECT @many=COUNT(*) FROM dbo.Items WHERE Value>=@given; RETURN @many; END;",false,1,1){SourceObjectType="FN"},
                new("dbo","ShowCount",RoutineKind.StoredProcedure,null,[given],[],
                    "CREATE PROCEDURE dbo.ShowCount @given int AS BEGIN SET NOCOUNT ON; DECLARE @many int; SET @many=dbo.CountFrom(@given); DELETE dbo.Items WHERE Value=@many; END;",false,1,1){SourceObjectType="P"}
            ])],"Latin1_General_100_CI_AS");
        var generated=global::Seamless.Database.Rdbms.CSharpDatabaseGenerator.GenerateManagedImport(catalog,
            new ViewImportOptions(new global::Seamless.Database.SqlServer.SqlServerViewTranslator()){PreserveDuplicateRows=true});
        Assert.Contains(generated.Files,static file=>file.Content.Contains("q.Database.dbo.CountFrom(given)",StringComparison.Ordinal));
        var snapshot=NativeCompilationSnapshot.Create("callers",generated.Files.Select(file=>new NativeSourceFile(file.RelativePath,file.Content)));
        Assert.Empty(new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(snapshot,generated.TypeFullName).Diagnostics);
    }

    [Theory]
    [InlineData((byte)1,false,"CLUSTERED","ASC")]
    [InlineData((byte)1,true,"CLUSTERED","DESC")]
    [InlineData((byte)2,false,"NONCLUSTERED","ASC")]
    [InlineData((byte)2,true,"NONCLUSTERED","DESC")]
    public void ExportPreservesImportedPrimaryKey(byte indexType,bool descending,string indexSql,string direction){
        var catalog=new DatabaseCatalog("KeyShop",[new("dbo",[new("Items",[
            new(0,"Id",new(DatabaseTypeKind.Int32,false),false)
        ],new PrimaryKeyCatalog("named_key",[new("Id",descending)],indexType))])]);
        var generated=global::Seamless.Database.Rdbms.CSharpDatabaseGenerator.GenerateNative(catalog);
        var snapshot=NativeCompilationSnapshot.Create("key-export",generated.Files.Select(file=>new NativeSourceFile(file.RelativePath,file.Content)),[typeof(DatabaseCatalog).Assembly.Location]);
        var analysis=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(snapshot,generated.TypeFullName);
        Assert.Empty(analysis.Diagnostics);
        var exported=new VendorSqlGenerator().Generate(analysis.Database,SqlVendor.SqlServer);
        Assert.Empty(exported.Diagnostics);
        Assert.Contains($"CONSTRAINT [named_key] PRIMARY KEY {indexSql} ([Id] {direction})",exported.SchemaSql,StringComparison.Ordinal);
    }

    [Fact]public void GenerateNative(){
        var catalog=new DatabaseCatalog("NativeShop",[new SchemaCatalog("sales",[new TableCatalog("order details",[
            new(0,"item id",new(DatabaseTypeKind.Int32,false,MaximumLength:4),false),
            new(1,"short name",new(DatabaseTypeKind.String,true,MaximumLength:20,SqlTypeName:"nvarchar"),false),
            new(2,"long name",new(DatabaseTypeKind.String,true,MaximumLength:4000,SqlTypeName:"nvarchar"),false),
        ],new PrimaryKeyCatalog("pk",[new("item id",false)]))])]);
        var generated=global::Seamless.Database.Rdbms.CSharpDatabaseGenerator.GenerateNative(catalog);
        Assert.Contains(generated.Files,f=>f.Content.Contains("string?",StringComparison.Ordinal));
        var snapshot=NativeCompilationSnapshot.Create("generated-v1",generated.Files.Select(f=>new NativeSourceFile(f.RelativePath,f.Content)),[typeof(DatabaseCatalog).Assembly.Location]);
        var analysis=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(snapshot,generated.TypeFullName);
        Assert.Empty(analysis.Diagnostics.Where(d=>d.Severity==NativeDiagnosticSeverity.CompilationError));
        var table=Assert.Single(analysis.Database.Tables);
        Assert.Equal("sales",table.Schema);
        Assert.Equal("order details",table.Name);
        var column=Assert.Single(table.Columns.Where(c=>c.Name=="short name"));
        Assert.Equal(20,column.LogicalMaximumLength);
        Assert.Equal(4000,Assert.Single(table.Columns.Where(c=>c.Name=="long name")).LogicalMaximumLength);
        Assert.Contains("nvarchar(20)",new VendorSqlGenerator().Generate(analysis.Database,SqlVendor.SqlServer).SchemaSql);
        Assert.Contains("CONSTRAINT [pk] PRIMARY KEY ([item id] ASC)",new VendorSqlGenerator().Generate(analysis.Database,SqlVendor.SqlServer).SchemaSql);
        Assert.Contains("[item id] int NOT NULL",new VendorSqlGenerator().Generate(analysis.Database,SqlVendor.SqlServer).SchemaSql);
        {
            var source=catalog.Schemas[0].Tables[0];
            var columns=source.Columns.Select(c=>{
                if(c.Name=="item id"){return c with{DefaultDefinition="((0))"};}
                return c;
            }).ToArray();
            var unsupported=new DatabaseCatalog("DefaultShop",[new SchemaCatalog("sales",[new TableCatalog(source.Name,columns,source.PrimaryKey)])]);
            var imported=global::Seamless.Database.Rdbms.CSharpDatabaseGenerator.GenerateNative(unsupported);
            var code=NativeCompilationSnapshot.Create("preserve-features",imported.Files.Select(f=>new NativeSourceFile(f.RelativePath,f.Content)),[typeof(DatabaseCatalog).Assembly.Location]);
            var definition=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(code,imported.TypeFullName);
            Assert.Empty(definition.Diagnostics);
            Assert.Contains("Default",Assert.Single(definition.Database.Tables).SourceFeatures);
            var export=new VendorSqlGenerator().Generate(definition.Database,SqlVendor.SqlServer);
            Assert.Contains(export.Diagnostics,d=>d.Severity==NativeDiagnosticSeverity.Unsupported);
            Assert.DoesNotContain("CREATE TABLE",export.SchemaSql);
        }
    }
}
