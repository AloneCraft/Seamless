using System.Runtime.Loader;
using Microsoft.Data.SqlClient;
using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Seamless.Tests;

namespace Database.Verification.Tests;

[Collection(global::Seamless.Tests.SqlServerTestStorage.CollectionName)]
public sealed class PublishedViewExport{
    private const string Source="""
        using Seamless.Database;
        using Seamless.Linq;
        namespace Shop{
            internal static partial class DatabaseGenerator;
            public readonly record struct Item(int Id);
            public sealed partial class Catalog(DatabaseContainerOptions options):DatabaseContainer(options){
                internal static readonly SqlRoutineSignature[] RoutineRules=[new("dbo","Imported Items",[new(SqlColumnStorage.Int)],["@minimum"])];
                public Table<int,Item> Items=>this.Table<int,Item>(row=>row.Id);
            }
            public static class Queries{
                extension(Catalog.IReader q){
                    public Seamless.Collections.ISet<Views.Filtered> Filtered=>q.Items.Where(row=>row.Id>10).Select(row=>new Views.Filtered(row.Id));
                    public Seamless.Collections.ISet<Views.AllIds> AllIds=>q.Items.Select(row=>new Views.AllIds(row.Id));
                }
            }
            public static class Fixture{
                public static void Load(Catalog database){
                    using var transaction=database.BeginTransaction();
                    transaction.Items.Insert(new Item(8));
                    transaction.Items.Insert(new Item(12));
                    transaction.Commit();
                }
            }
        }
        namespace Shop.Views{
            public readonly record struct Filtered(int Id);
            public readonly record struct AllIds(int Id);
        }
        namespace Shop.Procedures{
            public static class Queries{
                [Procedure]
                public static ResultSet<Views.AllIds> ById(this Catalog.IReader q,int minimum)=>
                    new(global::System.Linq.Enumerable.OrderByDescending(
                        global::System.Linq.Enumerable.Select(
                            global::System.Linq.Enumerable.Where(q.Items,row=>row.Id>=minimum),row=>new Views.AllIds(row.Id)),
                        row=>row.Id));
                [SqlName("Imported Items")]
                public static ResultSet<int> ImportedItems(this Catalog.IReader q,int minimum=8)=>
                    ResultSet.Of([ResultColumn.FromSql<int>("Id",false,"int",null,null,null,null)],
                        q.Items.Where(row=>row.Id>=minimum).Select(row=>row.Id))
                        .WithSqlOrder((0,true)).WithSqlRowCount(1);
            }
        }
        """;

    private static Type Compile(AssemblyLoadContext context,string source){
        var snapshot=NativeCompilationSnapshot.Create("test",[new("Shop.cs",source)]);
        var artifact=new NativeDatabaseCompiler().Emit(snapshot);
        Assert.True(artifact.Diagnostics.IsEmpty,string.Join("\n",artifact.Diagnostics));
        using var bytes=new MemoryStream(artifact.AssemblyBytes.ToArray());
        return context.LoadFromStream(bytes).GetType("Shop.Catalog",true)!;
    }

    [Fact]
    public void TextColumnWidthComesFromItsBufferCapacity(){
        var context=new AssemblyLoadContext(nameof(TextColumnWidthComesFromItsBufferCapacity),true);
        try{
            var source=Source.Replace("public readonly record struct Item(int Id);","""
                [global::System.Runtime.CompilerServices.InlineArray(7)]
                public struct CodeBuffer:global::Seamless.Collections.IFixedTextBuffer{
                    private char element;
                    public static int Capacity=>7;
                }
                public readonly record struct Item(int Id,global::Seamless.Collections.FixedText<CodeBuffer> Code=default);
                """,StringComparison.Ordinal);
            var database=Compile(context,source);
            var plan=SqlServerDatabaseExporter.Prepare(SeamlessCatalogReader.Read(database),new("","test"),database);
            Assert.Contains("[Code] nvarchar(7)",Assert.Single(plan.Script.Tables));
        }finally{context.Unload();}
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CurrentAndNewViewsComeFromCSharpAndUntranslatableViewFailsThePlan(bool namespaceReader){
        var context=new AssemblyLoadContext(nameof(PublishedViewExport),true);
        try{
            var source=namespaceReader?Source.Replace("Catalog.IReader","IReader",StringComparison.Ordinal):Source;
            var database=Compile(context,source);
            var options=new SqlServerExportOptions("","test");
            var plan=SqlServerDatabaseExporter.Prepare(SeamlessCatalogReader.Read(database),options,database);
            Assert.Equal(4,plan.Objects.Length);
            var filtered=Assert.Single(plan.Objects,v=>v.Definition.Name=="Filtered").Definition.Definition;
            Assert.Contains("WHERE",filtered);
            Assert.DoesNotContain("999",filtered);
            Assert.Contains(plan.Objects,v=>v.Definition.Definition.StartsWith("CREATE VIEW [dbo].[AllIds]"));
            var procedure=Assert.Single(plan.Objects,v=>v.Definition.Name=="ById");
            Assert.Contains("CREATE PROCEDURE [dbo].[ById] @minimum int",procedure.Definition.Definition);
            Assert.Contains("ORDER BY [Id] DESC",procedure.Definition.Definition);
            var imported=Assert.Single(plan.Objects,v=>v.Definition.Name=="Imported Items").Definition.Definition;
            Assert.Contains("@minimum int = 8",imported);
            Assert.Contains("SET ROWCOUNT 1",imported);
            Assert.DoesNotContain("999",imported);
            var edited=Compile(context,source.Replace("Enumerable.OrderByDescending(", "Enumerable.OrderBy(",StringComparison.Ordinal));
            var editedPlan=SqlServerDatabaseExporter.Prepare(SeamlessCatalogReader.Read(edited),options,edited);
            Assert.Contains("ORDER BY [Id] ASC",Assert.Single(editedPlan.Objects,v=>v.Definition.Name=="ById").Definition.Definition);
            var invalid=Compile(context,source.Replace("row.Id>10","global::System.Math.Clamp(row.Id,0,99)>10"));
            var error=Assert.Throws<InvalidDataException>(()=>SqlServerDatabaseExporter.Prepare(SeamlessCatalogReader.Read(invalid),options,invalid));
            Assert.Contains("Filtered",error.Message);
            var invalidProcedure=Compile(context,source.Replace("row=>row.Id));","row=>global::System.Math.Clamp(row.Id,0,99)));",StringComparison.Ordinal));
            var procedureError=Assert.Throws<InvalidDataException>(()=>SqlServerDatabaseExporter.Prepare(SeamlessCatalogReader.Read(invalidProcedure),options,invalidProcedure));
            Assert.Contains("dbo.ById",procedureError.Message);
            Assert.Contains("Shop.cs:",procedureError.Message);
        }finally{context.Unload();}
    }

    [SqlServerFact]public async Task RestoreEditedAndNativeViewsIntoEmptySqlServerDatabase(){
        var context=new AssemblyLoadContext(nameof(RestoreEditedAndNativeViewsIntoEmptySqlServerDatabase),true);
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){InitialCatalog="master",Pooling=false};
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await SqlServerTestStorage.ResolveAsync(master);
        var name="Seamless_PublishedViews_"+Guid.NewGuid().ToString("N");
        try{
            var type=Compile(context,Source.Replace("Enumerable.OrderByDescending(","Enumerable.OrderBy(",StringComparison.Ordinal));
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            CompiledFixtureCall.Invoke(type.Assembly.GetType("Shop.Fixture",true)!.GetMethod("Load")!,null,[database]);
            var artifactRoot=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??Path.GetTempPath();
            var script=Path.Combine(artifactRoot,name+".sql");
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),script);
            await SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,name,directory,script);
            settings.InitialCatalog=name;
            await using var target=new SqlConnection(settings.ConnectionString);
            await target.OpenAsync();
            await using var command=target.CreateCommand();
            command.CommandText="SELECT Id FROM dbo.Filtered; SELECT COUNT(*) FROM dbo.AllIds; EXEC dbo.ById @minimum=8; EXEC dbo.[Imported Items];";
            await using var result=await command.ExecuteReaderAsync();
            Assert.True(await result.ReadAsync());Assert.Equal(12,result.GetInt32(0));Assert.False(await result.ReadAsync());
            Assert.True(await result.NextResultAsync());Assert.True(await result.ReadAsync());Assert.Equal(2,result.GetInt32(0));
            Assert.True(await result.NextResultAsync());Assert.True(await result.ReadAsync());Assert.Equal(8,result.GetInt32(0));
            Assert.True(await result.ReadAsync());Assert.Equal(12,result.GetInt32(0));Assert.False(await result.ReadAsync());
            Assert.True(await result.NextResultAsync());Assert.True(await result.ReadAsync());Assert.Equal(12,result.GetInt32(0));
            Assert.False(await result.ReadAsync());
        }finally{context.Unload();await SqlServerTestStorage.DropAsync(master,name,directory);}
    }

    /// <summary>C# の == は、varchar の列でも、大文字と小文字、後ろの空白、日本語の文字を区別する。</summary>
    [SqlServerFact]public async Task OrdinalTextComparisonsKeepTheirAnswersOnVarchar(){
        var context=new AssemblyLoadContext(nameof(OrdinalTextComparisonsKeepTheirAnswersOnVarchar),true);
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){InitialCatalog="master",Pooling=false};
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await SqlServerTestStorage.ResolveAsync(master);
        var name="Seamless_PublishedViews_"+Guid.NewGuid().ToString("N");
        try{
            var type=Compile(context,Source.Replace("public readonly record struct Item(int Id);","""
                public readonly record struct Item(int Id,[property:Collation("Japanese_CI_AS")] string Code="",string Wide=""){
                    internal static readonly TableColumnRule[] ColumnRules=[new(nameof(Code)){Storage=SqlColumnStorage.VarChar,Length=10}];
                }
                """,StringComparison.Ordinal)
                .Replace("q.Items.Where(row=>row.Id>10)","q.Items.Where(row=>row.Code==\"あいa\"||row.Code==row.Wide)",StringComparison.Ordinal)
                .Replace("public Seamless.Collections.ISet<Views.AllIds> AllIds=>q.Items.Select(row=>new Views.AllIds(row.Id));","""
                    public System.Collections.Generic.IEnumerable<Views.AllIds> AllIds=>System.Linq.Enumerable.Select(
                        q.Items.GroupBy(row=>Seamless.Database.SqlServer.Functions.SqlCollation.Get("Ordinal").GroupKey(row.Code)),group=>{var row=System.Linq.Enumerable.First(group);return new Views.AllIds(System.Linq.Enumerable.Count(group));});
                    """,StringComparison.Ordinal));
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var script=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??Path.GetTempPath(),name+".sql");
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),script);
            await SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,name,directory,script);
            settings.InitialCatalog=name;
            await using var target=new SqlConnection(settings.ConnectionString);
            await target.OpenAsync();
            await using var command=target.CreateCommand();
            command.CommandText="INSERT dbo.Items(Id,Code,Wide) VALUES(1,N'あいa',N'x'),(2,N'あいA',N'x'),(3,N'あいa ',N'x'),(4,N'うえa',N'x'),(5,N'漢',N'漢'),(6,N'漢 ',N'漢'),(7,N'b',N'B'),(8,N'',N''),(9,N'漢',N'x');SELECT Id FROM dbo.Filtered ORDER BY Id;SELECT Id FROM dbo.AllIds ORDER BY Id;";
            await using var result=await command.ExecuteReaderAsync();
            Assert.Equal([1,5,8],await Values());
            // 同じ文字の行の数。違う日本語や、後ろの空白だけが違う文字は、まとめない。
            await result.NextResultAsync();
            Assert.Equal([1,1,1,1,1,1,1,2],await Values());

            async Task<List<int>> Values(){
                var found=new List<int>();
                while(await result.ReadAsync()){found.Add(result.GetInt32(0));}
                return found;
            }
        }finally{context.Unload();await SqlServerTestStorage.DropAsync(master,name,directory);}
    }

    [SqlServerFact]public async Task ImportedGeographyAndXmlProjectionsRestoreWithoutDistinct(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){InitialCatalog="master",Pooling=false};
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await SqlServerTestStorage.ResolveAsync(master);
        var sourceName="Seamless_Geography_Source_"+Guid.NewGuid().ToString("N");
        var targetName="Seamless_Geography_Target_"+Guid.NewGuid().ToString("N");
        var restoredName="Seamless_Geography_Restore_"+Guid.NewGuid().ToString("N");
        var script=Path.GetTempFileName();
        var restoreScript=script+".sql";
        var context=new AssemblyLoadContext(nameof(ImportedGeographyAndXmlProjectionsRestoreWithoutDistinct),true);
        try{
            await File.WriteAllTextAsync(script,"""
                CREATE TABLE dbo.Places(Id int NOT NULL PRIMARY KEY, Location geography NULL);
                CREATE TABLE dbo.Documents(Id int NOT NULL PRIMARY KEY, Code nvarchar(7) NOT NULL UNIQUE, ContactInfo xml NULL);
                GO
                CREATE VIEW dbo.Locations AS SELECT Location FROM dbo.Places;
                GO
                CREATE VIEW dbo.ContactDocuments AS SELECT ContactInfo FROM dbo.Documents;
                GO
                DECLARE @point geography=geography::Point(35,139,4326);
                INSERT dbo.Places(Id,Location) VALUES (1,@point),(2,@point),(3,NULL),(4,NULL);
                INSERT dbo.Documents(Id,Code,ContactInfo) VALUES (1,N'P1',N'<Contact/>'),(2,N'P2',N'<Contact/>'),(3,N'P3',NULL),(4,N'P4',NULL);
                GO

                """);
            await SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,sourceName,directory,script);
            await using(var snapshot=new SqlCommand($"ALTER DATABASE {SqlServerSchemaScript.Quote(sourceName)} SET ALLOW_SNAPSHOT_ISOLATION ON;",master)){
                await snapshot.ExecuteNonQueryAsync();
            }
            settings.InitialCatalog=sourceName;
            var catalog=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
            var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(catalog,
                new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            var options=DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1};
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[options])!;
            using(var source=new SqlServerImportSource(settings.ConnectionString,generated.Tables)){
                var loaded=GeneratedDatabaseLoader.Load(database,generated.Tables,source);
                Assert.Equal(4L,loaded["dbo.Documents"]);
                Assert.Equal(4L,loaded["dbo.Places"]);
            }
            var definition=SeamlessCatalogReader.Read(type);
            await SqlServerDatabaseExporter.ExportAsync(database,definition,
                new(settings.ConnectionString,targetName){DataDirectory=directory});
            await SqlServerTestStorage.VerifyFilesAsync(master,targetName,directory);
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,definition,restoreScript);
            await SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,restoredName,directory,restoreScript);
            await VerifyRows(targetName);
            await VerifyRows(restoredName);
        }finally{
            context.Unload();
            File.Delete(script);
            File.Delete(restoreScript);
            try{await SqlServerTestStorage.DropAsync(master,restoredName,directory);}
            finally{
                try{await SqlServerTestStorage.DropAsync(master,targetName,directory);}
                finally{await SqlServerTestStorage.DropAsync(master,sourceName,directory);}
            }
        }

        async Task VerifyRows(string databaseName){
            settings.InitialCatalog=databaseName;
            await using var target=new SqlConnection(settings.ConnectionString);
            await target.OpenAsync();
            await using var command=target.CreateCommand();
            command.CommandText="""
                SELECT Location.STSrid,Location.Lat,Location.Long FROM dbo.Locations ORDER BY Location.STSrid;
                SELECT c.system_type_id FROM sys.columns AS c WHERE c.object_id=OBJECT_ID(N'dbo.ContactDocuments') AND c.name=N'ContactInfo';
                SELECT ContactInfo.value('local-name((/*)[1])','nvarchar(40)') FROM dbo.ContactDocuments;
                SELECT max_length FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.Documents') AND name=N'Code';
                """;
            await using var rows=await command.ExecuteReaderAsync();
            for(var i=0;i<2;i++){
                Assert.True(await rows.ReadAsync());
                Assert.True(await rows.IsDBNullAsync(0));
            }
            for(var i=0;i<2;i++){
                Assert.True(await rows.ReadAsync());
                Assert.Equal(4326,rows.GetInt32(0));
                Assert.Equal(35d,rows.GetDouble(1));
                Assert.Equal(139d,rows.GetDouble(2));
            }
            Assert.False(await rows.ReadAsync());
            Assert.True(await rows.NextResultAsync());
            Assert.True(await rows.ReadAsync());
            Assert.Equal((byte)241,rows.GetByte(0));
            Assert.True(await rows.NextResultAsync());
            var nullDocuments=0;
            var contactDocuments=0;
            while(await rows.ReadAsync()){
                if(await rows.IsDBNullAsync(0)){nullDocuments++;}
                else{Assert.Equal("Contact",rows.GetString(0));contactDocuments++;}
            }
            Assert.Equal(2,nullDocuments);
            Assert.Equal(2,contactDocuments);
            Assert.True(await rows.NextResultAsync());
            Assert.True(await rows.ReadAsync());
            Assert.Equal((short)14,rows.GetInt16(0));
        }
    }
}
