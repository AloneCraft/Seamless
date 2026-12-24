using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Seamless.Database.Gateway.Tests;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Microsoft.Data.SqlClient;
using Seamless.Management;
using Seamless.Management.Server;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;

namespace Management.Tests;

public sealed class ExternalExport{
    [Fact]
    public void MoneyUsesSqlServerRangeAndRounding(){
        Assert.Equal(-1.2346m,(decimal)new Seamless.Database.SqlServer.Types.Money(-1.23455m));
        Assert.Equal(-922337203685477.5808m,(decimal)new Seamless.Database.SqlServer.Types.Money(-922337203685477.5808m));
        Assert.Equal(922337203685477.5807m,(decimal)new Seamless.Database.SqlServer.Types.Money(922337203685477.5807m));
        Assert.Throws<Seamless.Database.SqlServer.Functions.SqlFunctionException>(()=>new Seamless.Database.SqlServer.Types.Money(922337203685477.58075m));
    }

    [Fact]
    public void ImportedUnicodeLikeCheckUsesTheCSharpPredicate(){
        const string collation="SQL_Latin1_General_CP1_CI_AS";
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var text=new DatabaseType(DatabaseTypeKind.String,true,10,SqlTypeName:"nvarchar",Collation:collation);
        var table=new TableCatalog("Items",[new(1,"Id",integer,false),new(2,"Shelf",text,false)],new("PK_Items",[new("Id",false)])){
            CheckConstraints=[
                new("CK_Items_Shelf","[Shelf] LIKE '[A-Za-z]' OR [Shelf]='N/A'",false){ParentColumn="Shelf"},
                new("CK_Items_NoX","[Shelf] NOT LIKE '[x]'",false){ParentColumn="Shelf"}
            ]
        };
        var source=new DatabaseCatalog("LikeCheck",[new("dbo",[table])],collation);
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(source,new ViewImportOptions(new SqlServerViewTranslator()));
        var file=Assert.Single(generated.Files);
        Assert.DoesNotContain("Kind=\"CheckExpression\"",file.Content);
        Assert.Contains("SqlLike.IsUnicodeMatch",file.Content);
        using var build=new RuntimeCompiler().Compile(new("like-check",[new(file.RelativePath,file.Content)],[]));
        Assert.True(build.AssemblyBytes.Length>0,string.Join("\n",build.Result.Diagnostics.Select(item=>item.Message)));
        var context=new ManagedLoadContext();
        try{
            using var image=new MemoryStream(build.AssemblyBytes);
            var type=context.LoadFromStream(image).GetType(generated.TypeFullName,throwOnError:true)!;
            var runtimeOptions=DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1};
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[runtimeOptions])!;
            var engine=new SqlExecutionEngine(new InProcessDatabaseAdapter(database));
            using var session=new SessionContext(1,"LikeCheck");
            engine.Execute("INSERT INTO dbo.Items (Id,Shelf) VALUES (1,N'a'),(2,N'N/A'),(3,NULL)",session);
            foreach(var shelf in new[]{"A ","xx","X"}){
                var error=Assert.Throws<Seamless.Database.Query.SqlQueryException>(()=>
                    engine.Execute($"INSERT INTO dbo.Items (Id,Shelf) VALUES (5,N'{shelf}')",session));
                Assert.Equal(547,error.Number);
            }
            var catalog=Seamless.Database.Compilation.PublishedSqlObjects.BindAuthoredTableRules(type,SeamlessCatalogReader.Read(type).Catalog,CancellationToken.None);
            var ddl=SqlServerSchemaScript.Create(catalog).Constraints;
            Assert.Contains(ddl,item=>item.Contains("CK_Items_Shelf",StringComparison.Ordinal)&&item.Contains("[Shelf] LIKE N'[A-Za-z]'",StringComparison.Ordinal));
            Assert.Contains(ddl,item=>item.Contains("CK_Items_NoX",StringComparison.Ordinal)&&item.Contains("[Shelf] NOT LIKE N'[x]'",StringComparison.Ordinal));
        }finally{context.Unload();}
    }

    [Fact]
    public void SmallMoneyUsesSqlServerRangeAndRounding(){
        Assert.Equal(1.2346m,(decimal)new Seamless.Database.SqlServer.Types.SmallMoney(1.23455m));
        Assert.Equal(-1.2346m,(decimal)new Seamless.Database.SqlServer.Types.SmallMoney(-1.23455m));
        Assert.Equal(-214748.3648m,(decimal)new Seamless.Database.SqlServer.Types.SmallMoney(-214748.3648m));
        Assert.Equal(214748.3647m,(decimal)new Seamless.Database.SqlServer.Types.SmallMoney(214748.3647m));
        Assert.Throws<Seamless.Database.SqlServer.Functions.SqlFunctionException>(()=>new Seamless.Database.SqlServer.Types.SmallMoney(214748.36475m));
    }

    [ExternalSqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task ManagedXmlColumnsKeepTheirSchemaAndDataWhenExported(){
        const string xsd="""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:element name="item" type="xs:int"/>
            </xs:schema>
            """;
        var xml=new DatabaseType(DatabaseTypeKind.Xml,true,SqlTypeName:"xml"){
            XmlSchemaCollectionSchema="dbo",XmlSchemaCollectionName="ItemsXml"
        };
        var table=new TableCatalog("Items",[
            new(1,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
            new(2,"Document",xml with{IsXmlDocument=true},false),
            new(3,"Content",xml,false)
        ],new("PK_Items",[new("Id",false)]));
        var fixture=new DatabaseCatalog("TypedXmlTransfer",[new("dbo",[table])],"Latin1_General_100_CI_AS"){
            XmlSchemaCollections=[new("dbo","ItemsXml",xsd)]
        };
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(fixture,new ViewImportOptions(new SqlServerViewTranslator()));
        var file=Assert.Single(generated.Files);
        using var build=new RuntimeCompiler().Compile(new("typed-xml-transfer",[new(file.RelativePath,file.Content)],[]));
        Assert.True(build.AssemblyBytes.Length>0,string.Join("\n",build.Result.Diagnostics.Select(item=>item.Message)));

        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){InitialCatalog="master",Pooling=false};
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var direct="Seamless_TypedXml_"+Guid.NewGuid().ToString("N");
        var restored=direct+"_Script";
        var script=Path.Combine(Path.GetTempPath(),restored+".sql");
        var context=new ManagedLoadContext();
        try{
            using var image=new MemoryStream(build.AssemblyBytes);
            var type=context.LoadFromStream(image).GetType(generated.TypeFullName,throwOnError:true)!;
            var options=DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1};
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[options])!;
            using var session=new SessionContext(1,fixture.Name);
            var engine=new SqlExecutionEngine(new InProcessDatabaseAdapter(database));
            engine.Execute("INSERT dbo.Items (Id,Document,Content) VALUES(1,N'<item>10</item>',N'<item>20</item><item>30</item>'),(2,NULL,NULL)",session);
            var catalog=SeamlessCatalogReader.Read(type);
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,catalog,script);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,restored,directory,script,fixture.DefaultCollation);
            await SqlServerDatabaseExporter.ExportAsync(database,catalog,new(settings.ConnectionString,direct){DataDirectory=directory});
            foreach(var target in new[]{direct,restored}){
                settings.InitialCatalog=target;
                var exported=await new SqlServerCatalogReader(settings.ConnectionString,analyzeRoutines:false).ReadAsync();
                var collection=Assert.Single(exported.XmlSchemaCollections);
                Assert.Equal(("dbo","ItemsXml"),(collection.Schema,collection.Name));
                var columns=exported.Schemas.Single(schema=>schema.Name=="dbo").Tables.Single(item=>item.Name=="Items").Columns;
                Assert.Equal("xml(DOCUMENT [dbo].[ItemsXml])",SqlServerSchemaScript.TypeText(columns.Single(column=>column.Name=="Document").Type));
                Assert.Equal("xml(CONTENT [dbo].[ItemsXml])",SqlServerSchemaScript.TypeText(columns.Single(column=>column.Name=="Content").Type));
                await using var connection=new SqlConnection(settings.ConnectionString);
                await connection.OpenAsync();
                using var verify=new SqlCommand("SELECT Document.value('(/item)[1]','int'),Content.value('(/item)[2]','int') FROM dbo.Items ORDER BY Id",connection);
                using var reader=await verify.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal((10,30),(reader.GetInt32(0),reader.GetInt32(1)));
                Assert.True(await reader.ReadAsync());
                Assert.True(await reader.IsDBNullAsync(0));
                Assert.True(await reader.IsDBNullAsync(1));
                Assert.False(await reader.ReadAsync());
            }
            await using(var enableSnapshot=new SqlCommand($"ALTER DATABASE {SqlServerSchemaScript.Quote(restored)} SET ALLOW_SNAPSHOT_ISOLATION ON;",master)){
                await enableSnapshot.ExecuteNonQueryAsync();
            }
            using var imported=(DatabaseContainer)Activator.CreateInstance(type,[options])!;
            using var input=new SqlServerImportSource(settings.ConnectionString,generated.Tables);
            Assert.Equal(2L,Assert.Single(GeneratedDatabaseLoader.Load(imported,generated.Tables,input)).Value);
            var importedEngine=new SqlExecutionEngine(new InProcessDatabaseAdapter(imported));
            using var importedSession=new SessionContext(2,fixture.Name);
            var rows=importedEngine.Execute("SELECT Document,Content FROM dbo.Items ORDER BY Id",importedSession).Rows;
            Assert.Collection(rows,row=>Assert.Equal(new object?[]{"<item>10</item>","<item>20</item><item>30</item>"},row),
                row=>Assert.Equal(new object?[]{null,null},row));
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,direct,directory);
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,restored,directory);
        }
    }

    [ExternalSqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task ManagedFixedDecimalColumnsKeepTheirTypeDefaultsAndValues(){
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var amount=new DatabaseType(DatabaseTypeKind.Decimal,false,5,6,2,SqlTypeName:"decimal");
        var table=new TableCatalog("Items",[
            new(1,"Id",integer,false),
            new(2,"Amount",amount,false,"(1.245)"),
            new(3,"OptionalAmount",amount with{IsNullable=true},false)
        ],new("PK_Items",[new("Id",false)])){
            CheckConstraints=[new("CK_Items_Amount","[Amount]>=0",false){ParentColumn="Amount"}]
        };
        var original=new DatabaseCatalog("DecimalColumns",[new("dbo",[table])],"Latin1_General_100_CI_AS");
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(original,new ViewImportOptions(new SqlServerViewTranslator()));
        var file=Assert.Single(generated.Files);
        Assert.Contains("FixedDecimal<global::DecimalColumns.DecimalFormats.P6S2> Amount{get;}",file.Content);
        Assert.Contains("FixedDecimal<global::DecimalColumns.DecimalFormats.P6S2>? OptionalAmount{get;}",file.Content);
        Assert.DoesNotContain("ColumnRules=",file.Content);
        var plainTable=table with{
            Columns=table.Columns.Select(column=>column with{DefaultDefinition=null}).ToArray(),CheckConstraints=[]
        };
        var plainSource=Assert.Single(CSharpDatabaseGenerator.GenerateManagedImport(original with{Schemas=[new("dbo",[plainTable])]},
            new ViewImportOptions(new SqlServerViewTranslator())).Files);
        var snapshot=NativeCompilationSnapshot.Create("fixed-decimal-columns",[new NativeSourceFile(plainSource.RelativePath,plainSource.Content)]);
        var analysis=new NativeDatabaseCompiler().Analyze(snapshot,generated.TypeFullName);
        Assert.Empty(analysis.Diagnostics);
        var native=new VendorSqlGenerator().Generate(analysis.Database,SqlVendor.SqlServer);
        Assert.Empty(native.Diagnostics);
        Assert.Contains(native.Statements,statement=>statement.Contains("[Amount] decimal(6,2) NOT NULL",StringComparison.Ordinal));
        using var build=new RuntimeCompiler().Compile(new("fixed-decimal-columns",[new(file.RelativePath,file.Content)],[]));
        Assert.True(build.AssemblyBytes.Length>0,string.Join("\n",build.Result.Diagnostics.Select(item=>item.Message)));

        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){InitialCatalog="master",Pooling=false};
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var direct="Seamless_FixedDecimal_"+Guid.NewGuid().ToString("N");
        var restored=direct+"_Script";
        var script=Path.Combine(Path.GetTempPath(),restored+".sql");
        var context=new ManagedLoadContext();
        try{
            using var image=new MemoryStream(build.AssemblyBytes);
            var type=context.LoadFromStream(image).GetType(generated.TypeFullName,throwOnError:true)!;
            var runtimeOptions=DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1};
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[runtimeOptions])!;
            var adapter=new InProcessDatabaseAdapter(database);
            var engine=new SqlExecutionEngine(adapter);
            using var session=new SessionContext(1,"DecimalColumns");
            engine.Execute("INSERT dbo.Items (Id,OptionalAmount) VALUES (1,-1.245),(2,NULL)",session);
            var rows=engine.Execute("SELECT Amount,OptionalAmount FROM dbo.Items ORDER BY Id",session).Rows;
            Assert.Collection(rows,row=>Assert.Equal(new object?[]{1.25m,-1.25m},row),row=>Assert.Equal(new object?[]{1.25m,null},row));
            Assert.Equal(547,Assert.Throws<Seamless.Database.Query.SqlQueryException>(()=>
                engine.Execute("INSERT dbo.Items (Id,Amount) VALUES (3,-1)",session)).Number);
            Assert.Equal(8115,Assert.Throws<Seamless.Database.Query.SqlQueryException>(()=>
                engine.Execute("INSERT dbo.Items (Id,Amount) VALUES (3,9999.995)",session)).Number);
            var catalog=SeamlessCatalogReader.Read(type);
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,catalog,script);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,restored,directory,script,original.DefaultCollation);
            await SqlServerDatabaseExporter.ExportAsync(database,catalog,new(settings.ConnectionString,direct){DataDirectory=directory});
            foreach(var target in new[]{direct,restored}){
                settings.InitialCatalog=target;
                await using var connection=new SqlConnection(settings.ConnectionString);
                await connection.OpenAsync();
                using var command=new SqlCommand("SELECT Amount,OptionalAmount FROM dbo.Items ORDER BY Id",connection);
                using var reader=await command.ExecuteReaderAsync();
                var column=Assert.Single(reader.GetColumnSchema(),column=>column.ColumnName=="Amount");
                Assert.Equal(6,column.NumericPrecision);
                Assert.Equal(2,column.NumericScale);
                Assert.True(await reader.ReadAsync());
                Assert.Equal((1.25m,-1.25m),(reader.GetDecimal(0),reader.GetDecimal(1)));
                Assert.True(await reader.ReadAsync());
                Assert.Equal(1.25m,reader.GetDecimal(0));
                Assert.True(await reader.IsDBNullAsync(1));
                Assert.False(await reader.ReadAsync());
            }
            await using(var enableSnapshot=new SqlCommand($"ALTER DATABASE {SqlServerSchemaScript.Quote(restored)} SET ALLOW_SNAPSHOT_ISOLATION ON;",master)){
                await enableSnapshot.ExecuteNonQueryAsync();
            }
            using var imported=(DatabaseContainer)Activator.CreateInstance(type,[runtimeOptions])!;
            using var input=new SqlServerImportSource(settings.ConnectionString,generated.Tables);
            Assert.Equal(2L,Assert.Single(GeneratedDatabaseLoader.Load(imported,generated.Tables,input)).Value);
            var importedEngine=new SqlExecutionEngine(new InProcessDatabaseAdapter(imported));
            using var importedSession=new SessionContext(2,"DecimalColumns");
            var importedRows=importedEngine.Execute("SELECT Amount,OptionalAmount FROM dbo.Items ORDER BY Id",importedSession).Rows;
            Assert.Collection(importedRows,row=>Assert.Equal(new object?[]{1.25m,-1.25m},row),row=>Assert.Equal(new object?[]{1.25m,null},row));
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,direct,directory);
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,restored,directory);
        }
    }

    [ExternalSqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task ManagedComputedGettersRestoreWithPersistenceDerivedFromIndexes(){
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var table=new TableCatalog("Lines",[
            new(1,"Id",integer,false),
            new(2,"Quantity",integer,false),
            new(3,"Price",integer,false),
            new(4,"IndexedTotal",integer,false,ComputedDefinition:"([Quantity]*[Price])"){IsComputedPersisted=true},
            new(5,"PlainTotal",integer,false,ComputedDefinition:"([Quantity]+[Price])"){IsComputedPersisted=true}
        ],new("PK_Lines",[new("Id",false)])){
            SecondaryIndexes=[new("IX_Lines_IndexedTotal","IndexedTotal")]
        };
        var source=new DatabaseCatalog("ComputedStorage",[new("dbo",[table])],"Latin1_General_100_CI_AS");
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(source,new ViewImportOptions(new SqlServerViewTranslator()));
        var file=Assert.Single(generated.Files);
        Assert.DoesNotContain("IsComputedPersisted",file.Content);
        Assert.DoesNotContain("ColumnRules=",file.Content);
        using var build=new RuntimeCompiler().Compile(new("computed-storage",[new(file.RelativePath,file.Content)],[]));
        Assert.True(build.AssemblyBytes.Length>0,string.Join("\n",build.Result.Diagnostics.Select(item=>item.Message)));
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){InitialCatalog="master",Pooling=false};
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_ComputedStorage_"+Guid.NewGuid().ToString("N");
        var context=new ManagedLoadContext();
        try{
            using var image=new MemoryStream(build.AssemblyBytes);
            var type=context.LoadFromStream(image).GetType(generated.TypeFullName,throwOnError:true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var report=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),
                new(settings.ConnectionString,target){DataDirectory=directory,SchemaOnly=true});
            Assert.Equal(target,report.DatabaseName);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            using var command=new SqlCommand("""
                INSERT dbo.Lines(Id,Quantity,Price) VALUES(1,3,7);
                SELECT IndexedTotal,PlainTotal,
                       (SELECT CONVERT(int,is_persisted) FROM sys.computed_columns WHERE object_id=OBJECT_ID(N'dbo.Lines') AND name=N'IndexedTotal'),
                       (SELECT CONVERT(int,is_persisted) FROM sys.computed_columns WHERE object_id=OBJECT_ID(N'dbo.Lines') AND name=N'PlainTotal')
                FROM dbo.Lines;
                """,restored);
            using var reader=await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(21,reader.GetInt32(0));
            Assert.Equal(10,reader.GetInt32(1));
            Assert.Equal(1,reader.GetInt32(2));
            Assert.Equal(0,reader.GetInt32(3));
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [Fact]
    public void ManagedImportDerivesConventionalPrimaryKeysButKeepsCustomRules(){
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var columns=new ColumnCatalog[]{new(1,"A",integer,false),new(2,"B",integer,false)};
        var keys=new KeyColumnCatalog[]{new("B",false),new("A",false)};
        var conventional=new TableCatalog("Conventional",columns,new("PK_Conventional_B_A",keys,1));
        var custom=new TableCatalog("Custom",columns,new("CustomKey",keys,1));
        var descending=new TableCatalog("Descending",columns,new("PK_Descending_B_A",[keys[0] with{IsDescending=true},keys[1]],2));
        var conflicted=new TableCatalog("Conflicted",columns,new("PK_Conflicted_B_A",keys,1));
        var other=new TableCatalog("Other",columns,new("PK_Conflicted",keys,1));
        var indexed=new TableCatalog("Indexed",columns,new("PK_Indexed_B_A",keys,1)){
            SecondaryIndexes=[new("PK_Indexed","A")]
        };
        var catalog=new DatabaseCatalog("PrimaryKeys",[new("dbo",[conventional,custom,descending,conflicted,other,indexed])],"Latin1_General_100_CI_AS");
        var options=new ViewImportOptions(new SqlServerViewTranslator());
        var managed=Assert.Single(CSharpDatabaseGenerator.GenerateManagedImport(catalog,options).Files).Content;
        Assert.Contains("Seamless.Database.Key(1)]",managed);
        Assert.Contains("Seamless.Database.Key(0)]",managed);
        Assert.DoesNotContain("PK_Conventional_B_A",managed);
        Assert.Contains("Name=\"CustomKey\"",managed);
        Assert.DoesNotContain("TableKeyLayout.Clustered",managed);
        Assert.Contains("Name=\"PK_Descending_B_A\"",managed);
        Assert.Contains("Columns=[new(nameof(B),true),new(nameof(A))]",managed);
        Assert.Contains("TableKeyLayout.NonClustered",managed);
        Assert.Contains("Name=\"PK_Conflicted_B_A\"",managed);
        Assert.Contains("Name=\"PK_Indexed_B_A\"",managed);
    }

    [Fact]
    public void ManagedImportUsesClrDateTimeForLegacySqlDateColumns(){
        var timestamp=new DatabaseType(DatabaseTypeKind.DateTime,false,8,Scale:3,SqlTypeName:"datetime");
        var shortDate=timestamp with{IsNullable=true,SqlTypeName="smalldatetime",MaximumLength=4,Scale=0};
        var catalog=new DatabaseCatalog("Dates",[new("dbo",[new TableCatalog("Events",[
            new(1,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
            new(2,"Created",timestamp,false,"(getdate())"),
            new(3,"Closed",shortDate,false)
        ],new("PK_Events",[new("Id",false)]))])],"Latin1_General_100_CI_AS");
        var options=new ViewImportOptions(new SqlServerViewTranslator());
        var managed=Assert.Single(CSharpDatabaseGenerator.GenerateManagedImport(catalog,options).Files).Content;
        Assert.Contains("global::System.DateTime Created{get;}",managed);
        Assert.Contains("global::System.DateTime? Closed{get;}",managed);
        Assert.Contains("TableDefaultRule[] DefaultRules=",managed);
        Assert.DoesNotContain("ColumnRules=",managed);
        var direct=CSharpDatabaseGenerator.Generate(catalog,options).Files.Single(file=>file.RelativePath=="Tables/dbo/Events.cs").Content;
        Assert.Contains("SqlColumnStorage.DateTime",direct);
        Assert.Contains("SqlColumnStorage.SmallDateTime",direct);
    }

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
            ImportedSqlSequences=[new("dbo","Number",new("NumberType","dbo",19,"10","3","1","1000",false,true,26),new("25",null,false))],
            ImportedSqlAliases=new([
                new("dbo","NumberType",new(DatabaseTypeKind.Int64,false,SqlTypeName:"bigint")),
                new("dbo","BatchValue",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int")),
                new("dbo","ColumnAlias",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"))
            ],[new("dbo","Documents","DocumentId","dbo","ColumnAlias")]){
                TableTypes=[new("dbo","Batch",new(false,[new("Value","BatchValue","dbo",4,10,0,false,null)],[]))]
            },
            ImportedSqlFullText=new([new("Text",true,false,"dbo")],[
                new("dbo","Documents","Text","PK_Documents","AUTO",true,null,null,null,null,false,[new("Text",1041,null,false)],1)
            ],2)
        };
        var source=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(catalog)).Files.Single().Content;
        Assert.DoesNotContain("SqlDefaultCollation",source);
        Assert.Contains("SqlMemoryOptimizedDatabase SqlMemoryOptions=",source);
        Assert.Contains("SqlSequenceDefinition[] SqlSequences=",source);
        Assert.Contains("SqlFullTextCatalog SqlFullText=",source);
        Assert.Contains("\"ColumnAlias\"",source);
        Assert.DoesNotContain("ImportedSql",source);
        var managed=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(new SqlServerViewTranslator()));
        var managedSource=Assert.Single(managed.Files).Content;
        Assert.DoesNotContain("SqlFullTextCatalog SqlFullText=",managedSource);
        Assert.Contains("SqlAliasCatalog SqlAliases=new([new(\"dbo\",\"NumberType\"",managedSource);
        Assert.Contains("new(\"dbo\",\"BatchValue\",new(",managedSource);
        Assert.DoesNotContain("\"ColumnAlias\"",managedSource);
        Assert.Contains(managed.Compatibility,issue=>issue.Code=="SQL_FULLTEXT_CATALOG"&&issue.Name=="Text");
        Assert.Contains(managed.Compatibility,issue=>issue.Code=="SQL_FULLTEXT_INDEX"&&issue.Schema=="dbo"
            &&issue.Name=="Documents"&&issue.Difference.Contains("取り込み対象外",StringComparison.Ordinal));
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

    [global::Seamless.Database.Gateway.Tests.SqlServerPrintFact,Trait("Category","SqlServer")]
    public async Task AdventureWorksFullTextMetadataSurvivesTheGeneratedAssembly(){
        var connectionString=global::Seamless.Database.Gateway.Tests.SqlServerPrintFactAttribute.SourceConnection().ConnectionString;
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
