using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Seamless.Database.Gateway.Tests;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Microsoft.Data.SqlClient;

namespace Management.Tests;

public sealed class ExternalExport{
    [Fact]
    public async Task ImportedMoneyAndOrderedPrimaryKeyAreRestoredFromDeclarations(){
        var source=new DatabaseCatalog("MoneyKeyFixture",[new("dbo",[new TableCatalog("district",[
            new(0,"d_id",new(DatabaseTypeKind.Byte,false,SqlTypeName:"tinyint"),false),
            new(1,"d_w_id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
            new(2,"d_ytd",new(DatabaseTypeKind.Decimal,true,8,19,4,SqlTypeName:"money"),false),
            new(3,"tax",new(DatabaseTypeKind.Decimal,false,5,9,3,SqlTypeName:"numeric"),false)
        ],new("PK_DISTRICT",[new("d_w_id",false),new("d_id",false)],1))])],"Japanese_CI_AS");
        var declaration=CSharpDatabaseGenerator.Generate(source,new ViewImportOptions(new SqlServerViewTranslator()))
            .Files.Single(file=>file.RelativePath=="Tables/dbo/district.cs").Content;
        Assert.Contains("Key(1)]",declaration,StringComparison.Ordinal);
        Assert.Contains("Key(0)]",declaration,StringComparison.Ordinal);
        Assert.DoesNotContain("nameof(d_ytd)",declaration,StringComparison.Ordinal);
        Assert.Contains("nameof(tax)",declaration,StringComparison.Ordinal);
        var syntax=Microsoft.CodeAnalysis.CSharp.SyntaxFactory.ParseCompilationUnit(declaration);
        var keyRule=Assert.Single(syntax.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclaratorSyntax>(),
            field=>field.Identifier.ValueText=="PrimaryKeyRule");
        var settings=keyRule.Initializer!.Value.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax>().ToArray();
        Assert.Equal("\"PK_DISTRICT\"",Assert.Single(settings,setting=>setting.Left.ToString()=="Name").Right.ToString());
        Assert.DoesNotContain(settings,setting=>setting.Left.ToString()=="Columns");

        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var artifact=await GeneratedAssemblyBuilderTests.Compiler(data,cache).BuildAsync(source);
        using var loaded=artifact.Load(global::Seamless.Database.DatabaseContainerOptions.InMemory with{
            TemporaryDirectory=Path.Combine(data,"money-ordered-key-tmp")
        });
        var database=loaded.Database.GetType();
        var catalog=SeamlessCatalogReader.Read(database).Catalog;
        var table=Assert.Single(Assert.Single(catalog.Schemas).Tables);
        Assert.Equal(new[]{"d_id","d_w_id","d_ytd","tax"},table.Columns.Select(column=>column.Name));
        Assert.Equal(new[]{"d_w_id","d_id"},table.PrimaryKey!.Columns.Select(column=>column.Name));
        Assert.Equal("PK_DISTRICT",table.PrimaryKey.Name);
        var money=table.Columns.Single(column=>column.Name=="d_ytd");
        Assert.True(money.Type.IsNullable);
        Assert.Equal("money",SqlServerSchemaScript.TypeText(money.Type));
        Assert.Equal("numeric(9,3)",SqlServerSchemaScript.TypeText(table.Columns.Single(column=>column.Name=="tax").Type));
        var ddl=Assert.Single(SqlServerSchemaScript.Create(catalog).Tables);
        Assert.Contains("[d_ytd] money NULL",ddl,StringComparison.Ordinal);
        Assert.Contains("([d_w_id] ASC,[d_id] ASC)",ddl,StringComparison.Ordinal);
    }

    [Fact]
    public void SqlOptionsAreEmittedAsCSharpDeclarations(){
        var catalog=new DatabaseCatalog("fixture",[new("dbo",[])],"Latin1_General_100_CI_AS"){
            ImportedSqlMemoryOptions=new("Hot",true),
            ImportedSqlSequences=[new("dbo","Number",new("bigint",null,19,"10","3","1","1000",false,true,26),new("25",null,false))],
            ImportedSqlFullText=new([new("Text",true,false,"dbo")],[
                new("dbo","Documents","Text","PK_Documents","AUTO",true,null,null,null,null,false,[new("Text",1041,null,false)],1)
            ],2)
        };
        var source=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(catalog)).Files.Single().Content;
        Assert.Contains("const string SqlDefaultCollation=",source);
        Assert.Contains("SqlMemoryOptimizedDatabase SqlMemoryOptions=",source);
        Assert.Contains("SqlSequenceDefinition[] SqlSequences=",source);
        Assert.Contains("SqlFullTextCatalog SqlFullText=",source);
        Assert.DoesNotContain("ImportedSql",source);
    }

    [Fact]
    public void IncompleteImportedScriptIndentsTheSiblingPartialDeclaration(){
        const string source="#nullable enable\nnamespace Sample{\n    public sealed partial class DatabaseContainer{}\npublic sealed partial class DatabaseContainer{";
        var formatted=CSharpDatabaseGenerator.FormatGeneratedSource(source,allowIncomplete:true);
        Assert.Contains("\n    public sealed partial class DatabaseContainer{",formatted);
        Assert.Equal(2,formatted.Split('\n').Count(line=>line.StartsWith("    public sealed partial class DatabaseContainer{",StringComparison.Ordinal)));
        Assert.Equal(2,Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(formatted).GetDiagnostics().Count(item=>item.Id=="CS1513"));
    }

    [Fact]
    public void FullTextDdlPreservesOptionsAndReportsMissingDependencies(){
        var index=new SqlFullTextIndex("dbo","Documents]","TextCatalog","PK_Documents","MANUAL",false,null,null,null,"PRIMARY",false,
            [new("Content",1033,"Extension",false),new("Title",1041,null,false)]);
        var catalog=new SqlFullTextCatalog([new("TextCatalog",true,false,"dbo")],
            [index,index with{Table="Custom",StopListId=12,StopList="custom"}]);
        var plan=SqlServerSchemaScript.Create(new DatabaseCatalog("fixture",[]){ImportedSqlFullText=catalog});
        Assert.Equal(3,plan.FullTextStatements.Count);
        Assert.Contains("ACCENT_SENSITIVITY = OFF AS DEFAULT AUTHORIZATION [dbo]",plan.FullTextStatements[0],StringComparison.Ordinal);
        Assert.Contains("[Content] TYPE COLUMN [Extension] LANGUAGE 1033, [Title] LANGUAGE 1041",plan.FullTextStatements[1],StringComparison.Ordinal);
        Assert.Contains("STOPLIST = OFF",plan.FullTextStatements[1],StringComparison.Ordinal);
        Assert.Equal("ALTER FULLTEXT INDEX ON [dbo].[Documents]]] DISABLE;",plan.FullTextStatements[2]);
        Assert.Equal("Custom",Assert.Single(plan.IndexIssues).Name);
        ParseStatements(plan.FullTextStatements);
    }

    [Fact,Trait("Category","SqlServer")]
    public async Task AdventureWorksFullTextMetadataSurvivesTheGeneratedAssembly(){
        if(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION") is not{}connectionString){return;}
        var source=new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString){InitialCatalog="AdventureWorks2016"};
        var catalog=await new SqlServerCatalogReader(source.ConnectionString).ReadForTransferAsync();
        var original=Assert.IsType<SqlFullTextCatalog>(catalog.ImportedSqlFullText);
        Assert.Equal(3,original.Indexes.Length);
        Assert.Contains(original.Indexes.SelectMany(static index=>index.Columns),static column=>column is{Name:"Document",TypeColumn:"FileExtension",Language:1033});
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??throw new InvalidOperationException("Missing isolated data directory.");
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")??throw new InvalidOperationException("Missing isolated cache directory.");
        var fixture=new DatabaseCatalog("fixture",[new("dbo",[])]){ImportedSqlFullText=original};
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        var artifact=await compiler.BuildAsync(fixture);
        using var loaded=artifact.Load(global::Seamless.Database.DatabaseContainerOptions.InMemory with{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20,TemporaryDirectory=Path.Combine(data,"fulltext-tmp")});
        var reread=SeamlessCatalogReader.Read(loaded.Database.GetType()).Catalog;
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(original),System.Text.Json.JsonSerializer.Serialize(reread.ImportedSqlFullText));
        var script=SqlServerSchemaScript.Create(reread);
        Assert.Empty(script.IndexIssues);
        Assert.Equal(2,original.DefaultIndexVersion);
        Assert.All(original.Indexes,static index=>Assert.Equal(1,index.IndexVersion));
        Assert.Equal(6,script.FullTextStatements.Count);
        Assert.Contains("FULLTEXT_INDEX_VERSION = 1",script.FullTextStatements[1],StringComparison.Ordinal);
        Assert.Contains("FULLTEXT_INDEX_VERSION = 2",script.FullTextStatements[^1],StringComparison.Ordinal);
        ParseStatements(script.FullTextStatements);
        var masterSettings=new SqlConnectionStringBuilder(connectionString){InitialCatalog="master",Pooling=false};
        await using var master=new SqlConnection(masterSettings.ConnectionString);
        await master.OpenAsync();
        await using var installed=new SqlCommand("SELECT CONVERT(int,FULLTEXTSERVICEPROPERTY('IsFullTextInstalled'));",master);
        if(await installed.ExecuteScalarAsync() is 0){
            var target="Seamless_FullTextCheck_"+Guid.NewGuid().ToString("N");
            var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
            try{
                var result=await SqlServerDatabaseExporter.ExportAsync(loaded.Database,SeamlessCatalogReader.Read(loaded.Database.GetType()),
                    new(masterSettings.ConnectionString,target){DataDirectory=directory});
                Assert.Equal(target,result.DatabaseName);
                var scan=Assert.Single(result.Issues,static issue=>issue.Code=="FULLTEXT_SCAN");
                Assert.Contains("全文索引を作成せず",scan.Difference,StringComparison.Ordinal);
                var targetSettings=new SqlConnectionStringBuilder(masterSettings.ConnectionString){InitialCatalog=target};
                await using var restored=new SqlConnection(targetSettings.ConnectionString);
                await restored.OpenAsync();
                await using var indexes=new SqlCommand("SELECT COUNT(*) FROM sys.fulltext_indexes;",restored);
                Assert.Equal(0,await indexes.ExecuteScalarAsync());
            }finally{
                await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
            }
        }
    }

    private static void ParseStatements(IReadOnlyList<string> statements){
        foreach(var statement in statements){
            _=new TSql180Parser(true).Parse(new StringReader(statement),out var errors);
            Assert.True(errors.Count==0,string.Join(Environment.NewLine,errors.Select(static error=>error.Message)));
        }
    }
    [Fact]
    public void ExcludedTableAndItsForeignKeyAreReportedByTheExportPlan(){
        var column=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var parent=new TableCatalog("Parent",[column],new("PK_Parent",[new("Id",false)]));
        var child=new TableCatalog("Child",[column],null,foreignKeys:[new("FK_Child","dbo","Parent",[("Id","Id")],"NO_ACTION","NO_ACTION")]);
        var catalog=new SeamlessCatalog(new("fixture",[new("dbo",[parent,child])]),
            [new("dbo.Parent","dbo","Parent",[new("Id","Id")]){Blocked=true},new("dbo.Child","dbo","Child",[new("Id","Id")])],
            [new("dbo","Example","CREATE VIEW [dbo].[Example] AS SELECT 1 AS [Value];")],[]);
        var options=new SqlServerExportOptions("","destination");
        Assert.Contains("dbo.Parent",Assert.Throws<InvalidOperationException>(()=>SqlServerDatabaseExporter.Prepare(catalog,options)).Message);

        var plan=SqlServerDatabaseExporter.Prepare(catalog,options with{ExcludedTables=["dbo.Parent"],ExcludedViews=["dbo.Example"]});
        Assert.Equal("Child",Assert.Single(plan.Tables).Name);
        Assert.Empty(plan.Script.Constraints);
        Assert.Empty(plan.Objects);
        Assert.Equal(new[]{"EXCLUDED_TABLE","EXCLUDED_VIEW","EXCLUDED_FOREIGN_KEY"},plan.Issues.Select(static issue=>issue.Code));
        Assert.Contains("FK_Child",plan.Issues[2].Difference);
    }

    [Theory]
    [InlineData("MASTER")]
    [InlineData("tempdb")]
    [InlineData("model")]
    [InlineData("msdb")]
    public void SystemDatabaseNamesAreRejectedBeforeConnecting(string name){
        Assert.Throws<ArgumentException>(()=>SqlServerDatabaseExporter.ValidateDestinationName(name));
    }
}
