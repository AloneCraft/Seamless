using System.Globalization;
using System.Runtime.Loader;
using System.Data;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.Transfer;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>
/// SQL Server への書き出し。本物の SQL Server のサンプルDBを Seamless へ取り込み、別の名前の新しい DB へ書き出して、
/// 元の DB と同じになることを確かめる(表ごとの全行、列の型、主キー・一意キー・副索引・外部キー・CHECK・既定値・IDENTITY・計算列、ビューの結果)。
/// DDL の試験では、元の行をコピーせず同じ構造の空の DB が復元されることを確かめる。
/// 対象は SEAMLESS_EXPORT_DATABASES(カンマ区切り、既定は Northwind と pubs)。書き出した DB は最後に消す。
/// </summary>
[global::Seamless.FLinq.LinqIntercept(false)]
[Collection(global::Seamless.Tests.SqlServerTestStorage.CollectionName)]
public sealed class SqlServerExportRoundTrip(ITestOutputHelper output){
    [Fact]
    public void ImportedSchemaExposesTableEntrancesAndCallableTableFunction(){
        var integer=SqlServerTypeMapper.Map("int",false,4,10,0);
        var first=new TableCatalog("Table_1",[
            new(1,"ID",integer,false),
            new(2,"value",new(DatabaseTypeKind.String,true,10,SqlTypeName:"nchar",Collation:"Japanese_CI_AS"),false)
        ],new("PK_Table_1",[new("ID",false)]));
        var second=new TableCatalog("Table_2",[new(1,"ID",integer,false),new(2,"Table_1",integer with{IsNullable=true},false)],
            new("PK__Table_2__Generated",[new("ID",false)]){IsSystemNamed=true,IndexType=1},
            foreignKeys:[new("FK_Table_2_Table_1","dbo","Table_1",[("Table_1","ID")],"NO_ACTION","NO_ACTION")]);
        var employees=new RoutineCatalog("dbo","GetEmployees",RoutineKind.TableFunction,null,
            [new(1,"@DepartmentId",integer,false)],[new(1,"A",integer,false),new(2,"B",integer,false)],"""
            CREATE FUNCTION dbo.GetEmployees(@DepartmentId INT)
            RETURNS TABLE
            AS RETURN (SELECT 1 A,2 B);
            """,false,1,1);
        var fixture=new DatabaseCatalog("SchemaFunctionImport",[new("dbo",[first,second],routines:[employees])],"Japanese_CI_AS");
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        var source=Assert.Single(generated.Files).Content;
        Assert.Single(global::System.Text.RegularExpressions.Regex.Matches(source,@"partial class DatabaseContainer\b"));
        Assert.DoesNotContain("PrimaryKeyRule",source);
        Assert.DoesNotContain("PK__Table_2__Generated",source);
        Assert.DoesNotContain("RoutineRules",source);
        Assert.DoesNotContain("SqlDefaultCollation",source);
        Assert.DoesNotContain("using global::System.Linq;",source);
        Assert.DoesNotContain("using global::Seamless.Linq;",source);
        Assert.DoesNotContain("ColumnRules",source);
        Assert.DoesNotContain("Name=\"FK_Table_2_Table_1\"",source);
        Assert.Contains("global::Seamless.Linq.Set.Of(new global::SchemaFunctionImport.Functions.dbo.GetEmployees(1,2))",source);
        Assert.DoesNotContain("Cannot insert NULL into a non-nullable function result column",source);
        var filtered=employees with{Definition=employees.Definition!.Replace("SELECT 1 A,2 B","SELECT 1 A,2 B WHERE @DepartmentId IS NOT NULL",StringComparison.Ordinal)};
        var filteredSource=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(
            fixture with{Schemas=[new("dbo",[first,second],routines:[filtered])]},new ViewImportOptions(new SqlServerViewTranslator())));
        Assert.Contains("using global::System.Linq;",Assert.Single(filteredSource.Files).Content);
        Assert.Matches(@"public partial string\?\s+@?value\s*\{",source);
        Assert.Matches(@"partial\s+global::Seamless.Database.Table<[^>]+>\s+Table_1",source);
        Assert.Matches(@"partial\s+global::Seamless.Database.Table<[^>]+>\s+Table_2",source);
        var binding=Assert.Single(generated.Routines);
        Assert.False(binding.IsStub,binding.CompilationDiagnostic);
        Assert.Equal("SchemaFunctionImport.Extensions.dbo",binding.DeclaringTypeName);
        var analysis=new NativeDatabaseCompiler().Analyze(NativeCompilationSnapshot.Create(generated.SchemaFingerprint,
            [new NativeSourceFile(generated.Files[0].RelativePath,source)]),generated.TypeFullName);
        Assert.Empty(analysis.Diagnostics);
        var function=Assert.Single(analysis.Database.Queries,query=>query.Name=="GetEmployees");
        Assert.True(function.IsInlineTableFunction);
        var sql=VendorSqlGenerator.ObjectSql(function);
        Assert.Contains("RETURNS TABLE",sql,StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SELECT 1 AS [A],2 AS [B]",sql,StringComparison.OrdinalIgnoreCase);
        const string probe="""
            using SchemaFunctionImport.Extensions;
            public static class EmployeeProbe{
                public static (int A,int B) Read(){
                    using var database=new SchemaFunctionImport.DatabaseContainer(global::Seamless.Database.DatabaseContainerOptions.InMemory);
                    _=database.dbo.Table_1;
                    _=database.dbo.Table_2;
                    using var reader=database.BeginRead();
                    foreach(var row in reader.dbo.GetEmployees(10)){return (row.A,row.B);}
                    throw new global::System.InvalidOperationException("GetEmployees did not return a row.");
                }
            }
            """;
        var context=new AssemblyLoadContext(nameof(ImportedSchemaExposesTableEntrancesAndCallableTableFunction),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated with{Files=[..generated.Files,new("EmployeeProbe.cs",probe)]});
            var database=assembly.GetType(generated.TypeFullName,true)!;
            DatabaseContainer.ValidateRelationDeclarations(database);
            var catalog=SeamlessCatalogReader.Read(database).Catalog;
            Assert.Equal("Japanese_CI_AS",catalog.DefaultCollation);
            var tables=Assert.Single(catalog.Schemas,schema=>schema.Name=="dbo").Tables;
            var table=Assert.Single(tables,table=>table.Name=="Table_1");
            var child=Assert.Single(tables,table=>table.Name=="Table_2");
            Assert.Equal("ID",Assert.Single(child.PrimaryKey!.Columns).Name);
            var reference=Assert.Single(child.ForeignKeys);
            Assert.Equal("Table_1",reference.ReferencedTable);
            Assert.Equal(("Table_1","ID"),Assert.Single(reference.Columns));
            var column=Assert.Single(table.Columns,column=>column.Name=="value");
            Assert.Equal("nvarchar",column.Type.SqlTypeName);
            Assert.Null(column.Type.MaximumLength);
            Assert.Equal("Japanese_CI_AS",column.Type.Collation);
            Assert.Contains(SqlServerSchemaScript.Create(catalog).Tables,statement=>
                statement.Contains("[value] nvarchar(max) COLLATE Japanese_CI_AS",StringComparison.Ordinal));
            var actual=assembly.GetType("EmployeeProbe",true)!.GetMethod("Read")!.Invoke(null,null);
            Assert.Equal((1,2),Assert.IsType<(int,int)>(actual));
        }finally{context.Unload();}
    }

    [Fact]
    public void ImportedArithmeticColumnIsCalculatedByItsGetter(){
        var index=new SqlAdditionalIndex("ByAmountAndId",null,new(SqlAdditionalIndexKind.Nonclustered,true,
            [new("Amount",true),new("Id",false)],[],new(0,false,false,true,true)));
        var table=new TableCatalog("Line",[
            new(1,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
            new(2,"Quantity",new(DatabaseTypeKind.Int16,false,SqlTypeName:"smallint"),false),
            new(3,"UnitPrice",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
            new(4,"Amount",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false,ComputedDefinition:"([Quantity]*[UnitPrice])"){IsComputedPersisted=true}
        ],new("PK_Line",[new("Id",false)]),[],[],[],[]){AdditionalIndexes=[index]};
        var generated=CSharpDatabaseGenerator.Generate(new("CalculatedImport",[new("dbo",[table])],"Latin1_General_100_CI_AS"),
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
        var sources=generated.Files.Select(file=>file.Content).ToArray();
        Assert.DoesNotContain(sources,source=>source.Contains("ComputedColumn(",StringComparison.Ordinal));
        Assert.DoesNotContain(sources,source=>source.Contains("ImportedDatabase",StringComparison.Ordinal));
        var context=new AssemblyLoadContext(nameof(ImportedArithmeticColumnIsCalculatedByItsGetter),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            var row=assembly.GetType(generated.TypeNamespace+".Tables.dbo.Line",true)!;
            var shape=GeneratedRecordShape.TryCreate(row)!;
            Assert.DoesNotContain("Amount",shape.Columns);
            Assert.Equal(21,row.GetProperty("Amount")!.GetValue(shape.Create(name=>name switch{
                "Id"=>(object)1,"Quantity"=>(short)3,"UnitPrice"=>7,_=>throw new InvalidOperationException(name)
            })));
            var catalog=SeamlessCatalogReader.Read(type);
            var restored=Assert.Single(Assert.Single(catalog.Catalog.Schemas).Tables);
            var columns=restored.Columns;
            Assert.Equal("smallint",columns.Single(column=>column.Name=="Quantity").Type.SqlTypeName);
            var amount=columns.Single(column=>column.Name=="Amount");
            Assert.Equal("([Quantity]*[UnitPrice])",amount.ComputedDefinition?.Replace(" ",""));
            Assert.True(amount.IsComputedPersisted);
            Assert.Contains("PERSISTED",Assert.Single(SqlServerSchemaScript.Create(catalog.Catalog).Tables));
            var restoredIndex=Assert.Single(restored.AdditionalIndexes!,item=>item.Name==index.Name).Definition!;
            Assert.True(restoredIndex.IsUnique);
            Assert.Equal(index.Definition!.Keys,restoredIndex.Keys);
        }finally{
            context.Unload();
        }
    }

    [Fact]
    public void MoneyToIntegerPreservesSqlAssignmentRounding(){
        var numeric=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var catalog=new DatabaseCatalog("MoneyConversion",[new SchemaCatalog("dbo",[],[
            new("Amounts",[new(1,"MoneyValue",numeric,false),new(2,"DecimalValue",numeric,false)],null,
                "CREATE VIEW dbo.Amounts AS SELECT CONVERT(int,CONVERT(smallmoney,1.5)) AS MoneyValue,CONVERT(int,1.5) AS DecimalValue")
        ])],"Latin1_General_100_BIN2");
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(catalog,new ViewImportOptions(new SqlServerViewTranslator())));
        var source=Assert.Single(generated.Files).Content;
        Assert.Contains("ConversionFunctions.MoneyToInteger(",source);
        Assert.Contains("ConversionFunctions.ToInteger(",source);
        var analysis=new NativeDatabaseCompiler().Analyze(NativeCompilationSnapshot.Create(generated.SchemaFingerprint,
            generated.Files.Select(file=>new NativeSourceFile(file.RelativePath,file.Content)).ToArray()),generated.TypeFullName);
        Assert.Empty(analysis.Diagnostics);
        var commands=new VendorSqlGenerator().Generate(analysis.Database,SqlVendor.SqlServer);
        Assert.Empty(commands.Diagnostics);
        Assert.Contains("CONVERT(smallmoney,",Assert.Single(commands.Queries,query=>query.Name=="Amounts").Sql,StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2L,ConversionFunctions.MoneyToInteger(1.5m,int.MinValue,int.MaxValue,"int",small:true));
        Assert.Equal(-2L,ConversionFunctions.MoneyToInteger(-1.5m,int.MinValue,int.MaxValue,"int",small:true));
        var total=ConversionFunctions.MoneyToInteger(1.5m,int.MinValue,int.MaxValue,"int",small:true);
        Assert.Equal(4L,ConversionFunctions.MoneyToInteger(total+1.5m,int.MinValue,int.MaxValue,"int",small:true));
        Assert.Null(ConversionFunctions.MoneyToInteger(null,int.MinValue,int.MaxValue,"int",small:true));
        Assert.Equal(1L,ConversionFunctions.ToInteger(1.5m,int.MinValue,int.MaxValue,"int"));
        Assert.Equal(8115,Assert.Throws<SqlFunctionException>(()=>ConversionFunctions.MoneyToInteger(255.5m,0,255,"tinyint",small:true)).Number);
        Assert.Equal(232,Assert.Throws<SqlFunctionException>(()=>ConversionFunctions.MoneyToInteger(255.5m,0,255,"tinyint",small:false)).Number);
        Assert.Equal(220,Assert.Throws<SqlFunctionException>(()=>ConversionFunctions.MoneyToInteger(32767.5m,short.MinValue,short.MaxValue,"smallint",small:true)).Number);
        Assert.Equal(237,Assert.Throws<SqlFunctionException>(()=>ConversionFunctions.MoneyToInteger(2147483647.5m,int.MinValue,int.MaxValue,"int",small:false)).Number);
    }

    [Fact]
    public void ImportedTextAndNullExpressionsUseExecutableGetters(){
        var id=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var text=new DatabaseType(DatabaseTypeKind.String,true,MaximumLength:50,SqlTypeName:"nvarchar");
        var bit=SqlServerTypeMapper.Map("bit",false,1,1,0);
        var table=new TableCatalog("Person",[
            new(1,"Id",id,false),
            new(2,"First",text,false),
            new(3,"Last",text,false),
            new(4,"SearchName",text with{MaximumLength=101,IsNullable=false},false,ComputedDefinition:"CONCAT([First],N' ',[Last])"),
            new(5,"HasLast",bit,false,ComputedDefinition:"CASE WHEN [Last] IS NULL THEN CONVERT(bit,0) ELSE CONVERT(bit,1) END"),
            new(6,"Details",text with{MaximumLength=null},false),
            new(7,"Tags",text with{MaximumLength=null},false,ComputedDefinition:"JSON_QUERY([Details],N'$.Tags')"),
            new(8,"Value",text with{MaximumLength=4000},false,ComputedDefinition:"JSON_VALUE([Details],N'$.Value')"),
            new(9,"DeliveryTime",SqlServerTypeMapper.Map("datetime2",true,8,27,7),false,
                ComputedDefinition:"TRY_CONVERT(datetime2(7),JSON_VALUE([Details],N'$.DeliveredWhen'),126)")
        ],new("PK_Person",[new("Id",false)])){SecondaryIndexes=[new("IX_Person_Last","Last")]};
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(new("GetterImport",[new("dbo",[table])],"Latin1_General_100_CI_AS"),
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        Assert.DoesNotContain(generated.Compatibility,issue=>issue.Code=="COMPUTED_GETTER_NOT_TRANSLATED");
        var context=new AssemblyLoadContext(nameof(ImportedTextAndNullExpressionsUseExecutableGetters),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var row=assembly.GetType("GetterImport.Tables.dbo.Person",true)!;
            var shape=GeneratedRecordShape.TryCreate(row)!;
            var lastType=Nullable.GetUnderlyingType(row.GetProperty("Last")!.PropertyType)!;
            object CreateRow(string? last,string? details=null)=>shape.Create(name=>name switch{
                "Id"=>(object)1,"First"=>"Ada","Last"=>last is null?null:Activator.CreateInstance(lastType,[last]),
                "Details"=>details,_=>throw new InvalidOperationException(name)
            });
            var missing=CreateRow(null);
            var present=CreateRow("Lovelace");
            Assert.Equal("Ada ",row.GetProperty("SearchName")!.GetValue(missing));
            Assert.Equal("Ada Lovelace",row.GetProperty("SearchName")!.GetValue(present));
            Assert.Equal(Seamless.Database.SqlServer.Types.Bit.Zero,row.GetProperty("HasLast")!.GetValue(missing));
            Assert.Equal(Seamless.Database.SqlServer.Types.Bit.One,row.GetProperty("HasLast")!.GetValue(present));
            var json=CreateRow(null,"""{"Tags":[1, 2],"Value":1e+003,"Value":2,"DeliveredWhen":"2013-06-01T04:30:11+02:00"}""");
            Assert.Equal("[1, 2]",row.GetProperty("Tags")!.GetValue(json));
            Assert.Equal("1e+003",row.GetProperty("Value")!.GetValue(json));
            Assert.Equal(new DateTime(2013,6,1,4,30,11),row.GetProperty("DeliveryTime")!.GetValue(json));
            Assert.Null(row.GetProperty("Tags")!.GetValue(missing));
            Assert.Null(row.GetProperty("DeliveryTime")!.GetValue(CreateRow(null,"""{"DeliveredWhen":"bad"}""")));
            Assert.Equal("1",JsonFunctions.ValueProperty("""{"a":1,"b":BAD}""","a"));
            Assert.Equal(13609,Assert.Throws<SqlFunctionException>(()=>JsonFunctions.ValueProperty("""{"a":1,"b":BAD}""","missing")).Number);
            var catalog=SeamlessCatalogReader.Read(assembly.GetType(generated.TypeFullName,true)!);
            var sql=Assert.Single(SqlServerSchemaScript.Create(catalog.Catalog).Tables);
            Assert.Contains("CONCAT([First],N' ',[Last])",sql);
            Assert.Contains("CASE WHEN ([Last] IS NULL) THEN CONVERT(bit,(0)) ELSE CONVERT(bit,(1)) END",sql);
            Assert.Contains("JSON_QUERY([Details],N'$.Tags')",sql);
            Assert.Contains("TRY_CONVERT(datetime2(7),JSON_VALUE([Details],N'$.DeliveredWhen'),(126))",sql);
        }finally{context.Unload();}
    }

    [Fact]
    public void ImportedWorkOrderQuantityRestoresReplaceNull(){
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var shortInteger=new DatabaseType(DatabaseTypeKind.Int16,true,SqlTypeName:"smallint");
        var table=new TableCatalog("WorkOrder",[
            new(0,"WorkOrderID",integer,false),
            new(1,"OrderQty",integer,false),
            new(2,"ScrappedQty",shortInteger,false),
            new(3,"StockedQty",integer,false,ComputedDefinition:"(isnull([OrderQty]-[ScrappedQty],(0)))")
        ],new("PK_WorkOrder",[new("WorkOrderID",false)]));
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(
            new("WorkOrders",[new("Production",[table])],"SQL_Latin1_General_CP1_CI_AS"),
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        Assert.DoesNotContain(generated.Compatibility,issue=>issue.Code=="COMPUTED_GETTER_NOT_TRANSLATED");
        var context=new AssemblyLoadContext(nameof(ImportedWorkOrderQuantityRestoresReplaceNull),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var row=assembly.GetType("WorkOrders.Tables.Production.WorkOrder",true)!;
            var shape=GeneratedRecordShape.TryCreate(row)!;
            object? Stocked(short? scrapped)=>row.GetProperty("StockedQty")!.GetValue(shape.Create(name=>name switch{
                "WorkOrderID"=>1,"OrderQty"=>15,"ScrappedQty"=>scrapped,_=>throw new InvalidOperationException(name)
            }));
            Assert.Equal(12,Stocked(3));
            Assert.Equal(0,Stocked(null));
            var database=assembly.GetType("WorkOrders.DatabaseContainer",true)!;
            var restored=Assert.Single(Assert.Single(SeamlessCatalogReader.Read(database).Catalog.Schemas).Tables).Columns
                .Single(column=>column.Name=="StockedQty");
            Assert.Equal("ISNULL(([OrderQty]-[ScrappedQty]),(0))",restored.ComputedDefinition?.Replace(" ","",StringComparison.Ordinal));
        }finally{context.Unload();}
    }

    [Fact]
    public void ImportedHierarchyColumnUsesItsOwnClrTypeAndGetter(){
        var table=new TableCatalog("Employee",[
            new(1,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
            new(2,"Node",new(DatabaseTypeKind.Binary,true,892,SqlTypeName:"hierarchyid"),false),
            new(3,"Level",new(DatabaseTypeKind.Int16,true,SqlTypeName:"smallint"),false,ComputedDefinition:"[Node].GetLevel()"),
            new(4,"Payload",new(DatabaseTypeKind.Binary,true,SqlTypeName:"varbinary"),false),
            new(5,"Shape",new(DatabaseTypeKind.Binary,true,SqlTypeName:"geometry"),false),
            new(6,"Location",new(DatabaseTypeKind.Binary,true,SqlTypeName:"geography"),false)
        ],new("PK_Employee",[new("Id",false)]));
        var view=new ViewCatalog("Spatial",table.Columns.Where(column=>column.Name is "Node" or "Shape" or "Location").ToArray(),
            null,"CREATE VIEW dbo.Spatial AS SELECT Node,Shape,Location FROM dbo.Employee;");
        var generated=CSharpDatabaseGenerator.Generate(new("HierarchyImport",[new("dbo",[table],[view])],"Latin1_General_100_CI_AS"),
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
        var context=new AssemblyLoadContext(nameof(ImportedHierarchyColumnUsesItsOwnClrTypeAndGetter),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            var row=assembly.GetType(generated.TypeNamespace+".Tables.dbo.Employee",true)!;
            Assert.Equal(typeof(Microsoft.SqlServer.Types.SqlHierarchyId?),row.GetProperty("Node")!.PropertyType);
            Assert.Equal(typeof(byte[]),row.GetProperty("Payload")!.PropertyType);
            Assert.Equal(typeof(Microsoft.SqlServer.Types.SqlGeometry),row.GetProperty("Shape")!.PropertyType);
            Assert.Equal(typeof(Microsoft.SqlServer.Types.SqlGeography),row.GetProperty("Location")!.PropertyType);
            var shape=GeneratedRecordShape.TryCreate(row)!;
            var item=shape.Create(name=>name switch{
                "Id"=>1,"Node"=>Microsoft.SqlServer.Types.SqlHierarchyId.Parse("/1/2/"),"Payload"=>new byte[]{42},
                "Shape"=>Microsoft.SqlServer.Types.SqlGeometry.Point(10,20,0),
                "Location"=>Microsoft.SqlServer.Types.SqlGeography.Point(35,139,4326),
                _=>throw new InvalidOperationException(name)
            });
            Assert.Equal((short)2,row.GetProperty("Level")!.GetValue(item));
            var columns=Assert.Single(Assert.Single(SeamlessCatalogReader.Read(type).Catalog.Schemas).Tables).Columns;
            Assert.Equal("hierarchyid",columns.Single(column=>column.Name=="Node").Type.SqlTypeName);
            Assert.Equal("varbinary",columns.Single(column=>column.Name=="Payload").Type.SqlTypeName);
            Assert.Equal("geometry",columns.Single(column=>column.Name=="Shape").Type.SqlTypeName);
            Assert.Equal("geography",columns.Single(column=>column.Name=="Location").Type.SqlTypeName);
            Assert.Equal("[Node].GetLevel()",columns.Single(column=>column.Name=="Level").ComputedDefinition);
            using var database=(DatabaseContainer)Activator.CreateInstance(type,
                [DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1}])!;
            var viewType=Assert.Single(database.Queries,query=>query.Name=="dbo.Spatial").ResultType;
            Assert.Equal(row.GetProperty("Node")!.PropertyType,viewType.GetProperty("Node")!.PropertyType);
            Assert.Equal(row.GetProperty("Shape")!.PropertyType,viewType.GetProperty("Shape")!.PropertyType);
            Assert.Equal(row.GetProperty("Location")!.PropertyType,viewType.GetProperty("Location")!.PropertyType);
            var codecs=database.ExecutionResources.Codecs;
            var hierarchyCodec=codecs.Get<Microsoft.SqlServer.Types.SqlHierarchyId?>();
            foreach(var path in new[]{"/","/1/2/"}){
                var node=Microsoft.SqlServer.Types.SqlHierarchyId.Parse(path);
                var canonical=new byte[hierarchyCodec.GetEncodedLength(node)];
                hierarchyCodec.Encode(node,canonical);
                Assert.Equal(path,hierarchyCodec.Decode(canonical)?.ToString());
                var stored=SqlServerUdtBinary.StoreSerializer<Microsoft.SqlServer.Types.SqlHierarchyId>.Serialize(ref node).ToArray();
                Assert.Equal(path,SqlServerUdtBinary.StoreSerializer<Microsoft.SqlServer.Types.SqlHierarchyId>.Deserialize(stored).ToString());
            }
            var sqlNull=Microsoft.SqlServer.Types.SqlHierarchyId.Null;
            var storedNull=SqlServerUdtBinary.StoreSerializer<Microsoft.SqlServer.Types.SqlHierarchyId>.Serialize(ref sqlNull).ToArray();
            Assert.True(SqlServerUdtBinary.StoreSerializer<Microsoft.SqlServer.Types.SqlHierarchyId>.Deserialize(storedNull).IsNull);
            var geography=(Microsoft.SqlServer.Types.SqlGeography)row.GetProperty("Location")!.GetValue(item)!;
            var geographyCodec=codecs.Get<Microsoft.SqlServer.Types.SqlGeography>();
            var bytes=new byte[geographyCodec.GetEncodedLength(geography)];
            geographyCodec.Encode(geography,bytes);
            Assert.Equal(4326,geographyCodec.Decode(bytes).STSrid.Value);
        }finally{
            context.Unload();
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task RelationsExportToSqlServerAndImportAsTables(){
        var columns=new ColumnCatalog[]{
            new(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
            new(1,"Label",new(DatabaseTypeKind.String,false,32,SqlTypeName:"nvarchar"),false)
        };
        var items=new TableCatalog("Items",columns,new("PK_Items",[new("Id",false)])){
            SecondaryIndexes=[new("IX_Items_Label","Label")]
        };
        var archive=new TableCatalog("Archive",columns,null){SecondaryIndexes=[new("IX_Archive_Label","Label")]};
        var catalog=new DatabaseCatalog("WrittenRelations",[new("dbo",[items,archive])],"Latin1_General_BIN2");
        var authored=CSharpDatabaseGenerator.GenerateGatewayAuthorTables(catalog,
            new System.Collections.Generic.HashSet<(string,string)>{("dbo","Archive")},
            new System.Collections.Generic.HashSet<(string,string)>{("dbo","Items"),("dbo","Archive")});
        var ns=authored.TypeNamespace;
        // 副索引は取り込みの生成器が行型の列に [Index] で書くので、表のプロパティには付けない。
        authored=authored with{Files=[..authored.Files,new("Relations.cs",$$"""
            namespace {{ns}}.Schemas;
            public sealed partial class dbo{
                public partial global::Seamless.Database.Relation<global::{{ns}}.Keys.dbo.Items,global::{{ns}}.Tables.dbo.Items> Items{get;set;}
                public partial global::Seamless.Database.Relation<global::{{ns}}.Tables.dbo.Archive> Archive{get;set;}
            }
            """)]};
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="master",Pooling=false
        };
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_RelationDdl_"+Guid.NewGuid().ToString("N");
        var file=Path.Combine(Path.GetTempPath(),target+".sql");
        var context=new AssemblyLoadContext(nameof(RelationsExportToSqlServerAndImportAsTables),isCollectible:true);
        var importedContext=new AssemblyLoadContext("ImportedTables",isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,authored);
            var type=assembly.GetType(ns+"."+authored.DatabaseName,true)!;
            var schema=type.GetProperty("dbo")!.PropertyType;
            Assert.Equal(typeof(Relation<,>),schema.GetProperty("Items")!.PropertyType.GetGenericTypeDefinition());
            Assert.Equal(typeof(Relation<>),schema.GetProperty("Archive")!.PropertyType.GetGenericTypeDefinition());
            using var original=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var exported=SeamlessCatalogReader.Read(type);
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(original,exported,file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,exported.Catalog.DefaultCollation);

            settings.InitialCatalog=target;
            var restored=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
            var restoredSchema=Assert.Single(restored.Schemas,schema=>schema.Name=="dbo");
            var restoredItems=Assert.Single(restoredSchema.Tables,table=>table.Name=="Items");
            var restoredArchive=Assert.Single(restoredSchema.Tables,table=>table.Name=="Archive");
            Assert.Equal("PK_Items",restoredItems.PrimaryKey?.Name);
            Assert.Equal("Id",Assert.Single(restoredItems.PrimaryKey!.Columns).Name);
            Assert.Null(restoredArchive.PrimaryKey);
            Assert.Equal("IX_Items_Label",Assert.Single(restoredItems.SecondaryIndexes).Name);
            Assert.Equal("IX_Archive_Label",Assert.Single(restoredArchive.SecondaryIndexes).Name);
            foreach(var table in new[]{restoredItems,restoredArchive}){
                Assert.Equal(new[]{"Id","Label"},table.Columns.Select(column=>column.Name));
                Assert.Equal(32,table.Columns[1].Type.MaximumLength);
            }

            var imported=CSharpDatabaseGenerator.Generate(restored,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
            var importedType=TranslatedViewImport.Compile(importedContext,imported).GetType(imported.TypeFullName,true)!;
            var importedSchema=importedType.GetProperty("dbo")!.PropertyType;
            foreach(var table in new[]{"Items","Archive"}){
                var property=importedSchema.GetProperty(table)!;
                Assert.Equal(typeof(Table<,>),property.PropertyType.GetGenericTypeDefinition());
                Assert.Null(property.SetMethod);
            }
        }finally{
            importedContext.Unload();
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
            File.Delete(file);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedSingletonQueryReturnsOneOrZeroRowsWithoutASourceTable(){
        const string csharp="""
            using System.Collections.Generic;
            using System.Linq;
            using System;
            using Seamless.Database;
            using Seamless.Database.SqlServer.Functions;
            public sealed class Example(DatabaseContainerOptions options):DatabaseContainer(options){
                public IEnumerable<int> Conditional(int minimum)=>new int[]{7}.Where(value=>value>=minimum).Select(value=>value);
                public Seamless.Collections.ISet<int> Constant()=>Seamless.Linq.Set.Of(4);
                public IEnumerable<int> Unsupported()=>new int[]{7,8};
                public IEnumerable<int?> Role()=>new int[]{0}.Select(_=>SecurityFunctions.GeneratedRoutineRole("public"));
                public IEnumerable<string> Login()=>new int[]{0}.Select(_=>SecurityFunctions.GeneratedRoutineOriginalLogin());
                public IEnumerable<string> User()=>new int[]{0}.Select(_=>SecurityFunctions.GeneratedRoutineUserName());
                public IEnumerable<object?> Session()=>new int[]{0}.Select(_=>SecurityFunctions.GeneratedRoutineSessionValue("roundtrip"));
                public IEnumerable<int> ConstantGuard()=>new int[]{0}.Select(_=>((int?)((int?)1)??throw new InvalidOperationException()));
                public IEnumerable<string?> SensitiveReplace()=>new int[]{0}.Select(_=>StringFunctions.Replace("Aa","a","z",SqlCollation.Get("Latin1_General_100_CS_AS")));
                public IEnumerable<string?> InsensitiveReplace()=>new int[]{0}.Select(_=>StringFunctions.Replace("Aa","a","z",SqlCollation.Get("Latin1_General_100_CI_AS")));
                public IEnumerable<int> PossibleGuard(int? value)=>new int[]{0}.Select(_=>value??throw new InvalidOperationException());
            }
            """;
        var compiler=new global::Seamless.Database.Compilation.NativeDatabaseCompiler();
        var analysis=compiler.Analyze(global::Seamless.Database.Compilation.NativeCompilationSnapshot.Create(
            nameof(PublishedSingletonQueryReturnsOneOrZeroRowsWithoutASourceTable),[new("Example.cs",csharp)]),"Example");
        Assert.Empty(analysis.Database.Tables);
        var unsupported=analysis.Diagnostics.ToDictionary(static diagnostic=>diagnostic.ObjectName!);
        Assert.Equal(2,unsupported.Count);
        Assert.Equal("NATIVE_UNSUPPORTED_QUERY",unsupported["Unsupported"].Code);
        Assert.Equal("NATIVE_UNSUPPORTED_EXPRESSION",unsupported["PossibleGuard"].Code);
        var exported=new global::Seamless.Database.Compilation.VendorSqlGenerator().Generate(analysis.Database,SqlVendor.SqlServer);
        Assert.Empty(exported.Diagnostics);
        Assert.DoesNotContain("CREATE TABLE",exported.SchemaSql);
        var conditional=Assert.Single(exported.Queries,static query=>query.Name=="Conditional");
        var constant=Assert.Single(exported.Queries,static query=>query.Name=="Constant");
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="master",Pooling=false,ApplicationIntent=ApplicationIntent.ReadOnly,
        };
        await using var connection=new SqlConnection(settings.ConnectionString);
        await connection.OpenAsync();
        await using var command=new SqlCommand(conditional.Sql,connection);
        var minimum=command.Parameters.Add("@minimum",SqlDbType.Int);
        minimum.Value=7;
        Assert.Equal(7,await command.ExecuteScalarAsync());
        minimum.Value=8;
        Assert.Null(await command.ExecuteScalarAsync());
        command.CommandText=constant.Sql;
        Assert.Equal(4,await command.ExecuteScalarAsync());
        command.CommandText=Assert.Single(exported.Queries,static query=>query.Name=="ConstantGuard").Sql;
        Assert.Equal(1,await command.ExecuteScalarAsync());
        command.Parameters.Clear();
        command.CommandText=Assert.Single(exported.Queries,static query=>query.Name=="SensitiveReplace").Sql;
        Assert.Contains("COLLATE Latin1_General_100_CS_AS",command.CommandText);
        Assert.Equal("Az",await command.ExecuteScalarAsync());
        command.CommandText=Assert.Single(exported.Queries,static query=>query.Name=="InsensitiveReplace").Sql;
        Assert.Contains("COLLATE Latin1_General_100_CI_AS",command.CommandText);
        Assert.Equal("zz",await command.ExecuteScalarAsync());
        command.CommandText="EXEC sys.sp_set_session_context @key=N'roundtrip', @value=17;";
        await command.ExecuteNonQueryAsync();
        foreach(var (name,sql) in new[]{("Role","IS_ROLEMEMBER(N'public')"),("Login","ORIGINAL_LOGIN()"),
            ("User","USER_NAME()"),("Session","SESSION_CONTEXT(N'roundtrip')")}){
            command.CommandText="SELECT "+sql;
            var expected=await command.ExecuteScalarAsync();
            command.CommandText=Assert.Single(exported.Queries,query=>query.Name==name).Sql;
            Assert.Equal(expected,await command.ExecuteScalarAsync());
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedScalarAndExistsSubqueriesPreserveCardinality(){
        const string csharp="""
            #nullable enable
            using System.Collections.Generic;
            using System.Linq;
            using Seamless.Database;
            using Seamless.Database.SqlServer.Functions;
            public readonly record struct City(int CityID,int StateProvinceID);
            public readonly record struct StateProvince(int StateProvinceID,string SalesTerritory);
            public sealed class Example(DatabaseContainerOptions options):DatabaseContainer(options){
                public Application Application=>new(this);
            }
            public sealed partial class Application(DatabaseContainer db):DatabaseSchema(db){
                public Table<City> Cities=>this.Table<City>();
                public Table<StateProvince> StateProvinces=>this.Table<StateProvince>();
                public IEnumerable<string?> Territory(int cityId)=>new int[]{0}.Select(_=>SqlSubquery.Scalar<string?>(
                    Enumerable.Select(Enumerable.AsEnumerable(this.Cities).Join(Enumerable.AsEnumerable(this.StateProvinces),
                            city=>(int?)city.StateProvinceID,province=>(int?)province.StateProvinceID,(city,province)=>(city,province))
                        .Where(pair=>pair.Item1.CityID==cityId||cityId==-1),pair=>pair.Item2.SalesTerritory)));
                public IEnumerable<int> Exists(int cityId)=>new int[]{1}.Where(_=>Enumerable.Any(
                    Enumerable.AsEnumerable(this.Cities).Where(city=>city.CityID==cityId)));
                public IEnumerable<int> SessionMatches(string text)=>new int[]{1}.Where(_=>SqlCompare.VariantUnicodeEquals(
                    SecurityFunctions.GeneratedRoutineSessionValue("roundtrip"),text,"Latin1_General_100_CI_AS")==true);
                public IEnumerable<int> Correlated()=>new int[]{1}.Where(outer=>Enumerable.Any(
                    Enumerable.AsEnumerable(this.Cities).Where(city=>city.CityID==outer)));
                public IEnumerable<int> CorrelatedCities(int minimum,int maximum)=>Enumerable.AsEnumerable(this.Cities)
                    .Where(outer=>outer.CityID>=minimum&&outer.CityID<=maximum&&Enumerable.Any(
                        Enumerable.AsEnumerable(this.Cities).Where(other=>other.CityID!=outer.CityID&&Enumerable.Any(
                            Enumerable.AsEnumerable(this.Cities).Where(inner=>inner.CityID==outer.CityID&&inner.StateProvinceID==other.StateProvinceID)))))
                    .Select(outer=>outer.CityID);
            }
            """;
        var compiler=new global::Seamless.Database.Compilation.NativeDatabaseCompiler();
        var snapshot=global::Seamless.Database.Compilation.NativeCompilationSnapshot.Create(nameof(PublishedScalarAndExistsSubqueriesPreserveCardinality),[new("Example.cs",csharp)]);
        var analysis=compiler.Analyze(snapshot,"Example");
        Assert.Empty(analysis.Diagnostics);
        var exported=new global::Seamless.Database.Compilation.VendorSqlGenerator().Generate(analysis.Database,SqlVendor.SqlServer);
        Assert.Empty(exported.Diagnostics);
        var territory=Assert.Single(exported.Queries,static query=>query.Name=="Territory").Sql;
        var exists=Assert.Single(exported.Queries,static query=>query.Name=="Exists").Sql;
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",Pooling=false,ApplicationIntent=ApplicationIntent.ReadOnly,
        };
        await using var connection=new SqlConnection(settings.ConnectionString);
        await connection.OpenAsync();
        await using var command=new SqlCommand("SELECT MIN(CityID) FROM Application.Cities",connection);
        var id=Assert.IsType<int>(await command.ExecuteScalarAsync());
        var cityId=command.Parameters.Add("@cityId",SqlDbType.Int);
        cityId.Value=id;
        command.CommandText="SELECT sp.SalesTerritory FROM Application.Cities c JOIN Application.StateProvinces sp ON c.StateProvinceID=sp.StateProvinceID WHERE c.CityID=@cityId";
        var expected=Assert.IsType<string>(await command.ExecuteScalarAsync());
        command.CommandText=territory;
        Assert.Equal(expected,await command.ExecuteScalarAsync());
        cityId.Value=int.MinValue;
        Assert.Equal(DBNull.Value,await command.ExecuteScalarAsync());
        cityId.Value=-1;
        var multiple=await Assert.ThrowsAsync<SqlException>(()=>command.ExecuteScalarAsync());
        Assert.Equal(512,multiple.Number);
        command.CommandText=exists;
        cityId.Value=id;
        Assert.Equal(1,await command.ExecuteScalarAsync());
        cityId.Value=int.MinValue;
        Assert.Null(await command.ExecuteScalarAsync());
        command.Parameters.Clear();
        command.CommandText=Assert.Single(exported.Queries,static query=>query.Name=="Correlated").Sql;
        Assert.Equal(1,await command.ExecuteScalarAsync());
        var minimum=command.Parameters.Add("@minimum",SqlDbType.Int);
        var maximum=command.Parameters.Add("@maximum",SqlDbType.Int);
        minimum.Value=id;
        maximum.Value=id+8;
        command.CommandText="""
            SELECT outerCity.CityID FROM Application.Cities AS outerCity
            WHERE outerCity.CityID BETWEEN @minimum AND @maximum AND EXISTS
                (SELECT 1 FROM Application.Cities AS other WHERE other.CityID<>outerCity.CityID AND EXISTS
                    (SELECT 1 FROM Application.Cities AS innerCity WHERE innerCity.CityID=outerCity.CityID
                        AND innerCity.StateProvinceID=other.StateProvinceID))
            """;
        var correlatedExpected=await ReadCityIds();
        Assert.NotEmpty(correlatedExpected);
        command.CommandText=Assert.Single(exported.Queries,static query=>query.Name=="CorrelatedCities").Sql;
        Assert.Equal(correlatedExpected,await ReadCityIds());
        command.Parameters.Clear();
        var text=command.Parameters.Add("@text",SqlDbType.NVarChar,128);
        var sessionMatch=Assert.Single(exported.Queries,static query=>query.Name=="SessionMatches").Sql;
        foreach(var (value,probe,expectedMatch) in new[]{
            ("N'REGION' COLLATE Latin1_General_100_CI_AS","region",true),
            ("N'REGION' COLLATE Latin1_General_100_CS_AS","REGION",false),
            ("1","1",false),
            ("NULL","region",false)
        }){
            text.Value=probe;
            command.CommandText="DECLARE @value sql_variant=CONVERT(sql_variant,"+value+"); EXEC sys.sp_set_session_context @key=N'roundtrip', @value=@value;";
            await command.ExecuteNonQueryAsync();
            command.CommandText=sessionMatch;
            Assert.Equal(expectedMatch?1:null,await command.ExecuteScalarAsync());
        }

        async Task<int[]> ReadCityIds(){
            await using var rows=await command.ExecuteReaderAsync();
            var ids=new List<int>();
            while(await rows.ReadAsync()){ids.Add(rows.GetInt32(0));}
            ids.Sort();
            return ids.ToArray();
        }
    }

    [Fact]
    public void DatabaseTriggerProgramSurvivesPublicationWithDisabledState(){
        const string sql="""
            CREATE TRIGGER Audit ON DATABASE FOR DDL_DATABASE_LEVEL_EVENTS AS
            BEGIN
                SET NOCOUNT ON;
                DECLARE @event xml;
                SET @event=EVENTDATA();
                IF 1 <> 0
                    INSERT dbo.AuditLog (ObjectName) VALUES (@event.value('(/EVENT_INSTANCE/ObjectName)[1]','sysname'));
            END;
            """;
        var program=Assert.IsType<SqlServerTriggerProgram>(SqlServerTriggerProgram.ParseDatabase("Audit",sql,quotedIdentifier:true));
        var column=new ColumnCatalog(0,"ObjectName",new(DatabaseTypeKind.String,false,128,SqlTypeName:"nvarchar"),false);
        var table=new TableCatalog("AuditLog",[column],new("PK_AuditLog",[new("ObjectName",false)]));
        var catalog=new DatabaseCatalog("DdlAuditExample",[new("dbo",[table])]){
            ImportedSqlDatabaseTriggers=[new("Audit",sql,true,true,true,program)]
        };
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(catalog));
        var source=Assert.Single(generated.Files).Content;
        Assert.DoesNotContain("CREATE TRIGGER",source);
        Assert.Contains("SqlDatabaseTriggerDefinition[] SqlDatabaseTriggers=",source);
        var context=new AssemblyLoadContext(nameof(DatabaseTriggerProgramSurvivesPublicationWithDisabledState),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            var seamless=SeamlessCatalogReader.Read(type);
            Assert.Equal(JsonSerializer.Serialize(program),JsonSerializer.Serialize(Assert.Single(seamless.Catalog.ImportedSqlDatabaseTriggers!).Program));
            var plan=SqlServerDatabaseExporter.Prepare(seamless,new("","test"),type);
            Assert.Contains(plan.Script.DatabaseTriggers,statement=>statement.Contains("SET @event=EVENTDATA();",StringComparison.Ordinal));
            Assert.Contains("DISABLE TRIGGER [Audit] ON DATABASE;",plan.Script.DatabaseTriggers);
            Assert.Contains("SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON;",plan.Script.DatabaseTriggers);
            Assert.DoesNotContain(plan.Script.DatabaseTriggers,statement=>statement.StartsWith("ENABLE TRIGGER",StringComparison.Ordinal));
        }finally{context.Unload();}
    }

    [Fact]
    public void ProceduresWithNoCountCanBeImportedAndExportedAgain(){
        var integer=new DatabaseType(DatabaseTypeKind.Int64,false,SqlTypeName:"bigint");
        var id=new ColumnCatalog(0,"Id",integer,false);
        var name=new ColumnCatalog(1,"Name",new(DatabaseTypeKind.String,false,40,SqlTypeName:"nvarchar"),false);
        var amount=new ColumnCatalog(2,"Amount",integer,false);
        var table=new TableCatalog("Items",[id,name,amount],new("PK_Items",[new("Id",false)]));
        var find=new RoutineCatalog("dbo","Find",RoutineKind.StoredProcedure,null,[new(1,"@minimum",integer,false)],[id,name,amount],"""
            CREATE PROCEDURE [dbo].[Find] @minimum bigint AS BEGIN SET NOCOUNT ON;
                SELECT * FROM (SELECT TOP (5) * FROM
                    (SELECT * FROM (SELECT [Id],[Name],[Amount] FROM [dbo].[Items]) AS q WHERE ([Amount] >= @minimum)) AS q
                    ORDER BY [Id] ASC) AS limited ORDER BY [Id] ASC;
            END;
            """,false,1,0);
        var total=new RoutineCatalog("dbo","Total",RoutineKind.StoredProcedure,null,[],[new(0,"Value",integer,false)],"""
            CREATE PROCEDURE [dbo].[Total] AS BEGIN SET NOCOUNT ON;
                SELECT COALESCE(SUM([Amount]),0) AS [Value] FROM (SELECT [Id],[Name],[Amount] FROM [dbo].[Items]) AS q;
            END;
            """,false,1,0);
        var source=new DatabaseCatalog("NoCountRoundTrip",[new("dbo",[table],routines:[find,total])],"SQL_Latin1_General_CP1_CI_AS");
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(source,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        Assert.Equal(2,generated.Routines.Count);
        Assert.DoesNotContain("RoutineRules=",Assert.Single(generated.Files).Content);
        Assert.All(generated.Routines,binding=>Assert.Contains(".WithoutRowCountNotification()",binding.CSharpSource));
        Assert.All(generated.Routines,binding=>Assert.False(binding.IsStub,binding.CompilationDiagnostic));
        var context=new AssemblyLoadContext(nameof(ProceduresWithNoCountCanBeImportedAndExportedAgain),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            var plan=SqlServerDatabaseExporter.Prepare(SeamlessCatalogReader.Read(type),new("","test"),type);
            var procedures=plan.Objects.Select(static item=>item.Definition.Definition).ToArray();
            Assert.Equal(2,procedures.Length);
            Assert.All(procedures,sql=>Assert.Contains("SET NOCOUNT ON;",sql,StringComparison.Ordinal));
            var restoredFind=Assert.Single(procedures,sql=>sql.Contains("[Find]",StringComparison.Ordinal));
            var restoredTotal=Assert.Single(procedures,sql=>sql.Contains("[Total]",StringComparison.Ordinal));
            Assert.Contains("TOP (5)",restoredFind,StringComparison.Ordinal);
            Assert.Contains("SUM(",restoredTotal,StringComparison.Ordinal);
            var restoreCatalog=source with{Schemas=[new("dbo",[table],routines:[
                find with{Definition=restoredFind},total with{Definition=restoredTotal}
            ])]};
            var repeated=CSharpDatabaseGenerator.Generate(restoreCatalog,new ViewImportOptions(new SqlServerViewTranslator()));
            Assert.Equal(2,repeated.Routines.Count);
            Assert.All(repeated.Files,file=>Assert.DoesNotContain("RoutineRules=",file.Content));
            Assert.All(repeated.Routines,binding=>Assert.False(binding.IsStub,binding.CompilationDiagnostic));
        }finally{context.Unload();}
    }

    [Fact]
    public void ImportPreviewNamesUnsupportedTableRules(){
        var id=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false,"((1))");
        var amount=new ColumnCatalog(1,"Amount",new(DatabaseTypeKind.Int32,true,SqlTypeName:"int"),false,"([dbo].[Unhandled]())"){
            DefaultConstraintName="DF_Items_Amount"
        };
        var trigger=new TriggerCatalog("AuditItems","CREATE TRIGGER dbo.AuditItems ON dbo.Items AFTER INSERT AS SELECT 1;",false,false);
        var code=new ColumnCatalog(2,"Code",new(DatabaseTypeKind.String,true,2,SqlTypeName:"nchar",Collation:"French_CI_AS"),false);
        var table=new TableCatalog("Items",[id,amount,code],new("PK_Items",[new("Id",false)]),
            checkConstraints:[new("CK_Id","([Id]>(0))",false),new("CK_Amount","([dbo].[Unhandled]([Amount])>(0))",false),
                new("CK_Disabled","([Id]<(0))",true),new("CK_Code","(upper([Code])='H')",false),
                new("CK_ExplicitCollation","([Code] COLLATE Latin1_General_100_BIN2=N'H')",false)],
            triggers:[trigger]);
        var generated=CSharpDatabaseGenerator.Generate(new("RulesPreview",[new("dbo",[table])],"SQL_Latin1_General_CP1_CI_AS"),
            new ViewImportOptions(new SqlServerViewTranslator()));
        var issues=generated.Compatibility.Where(static issue=>issue.Code is "SQL_DEFAULT_EXPRESSION" or "SQL_CHECK_EXPRESSION" or "SQL_TABLE_TRIGGER");
        Assert.Collection(issues,
            issue=>{Assert.Equal("Amount",issue.Column);Assert.Contains("DF_Items_Amount",issue.Difference,StringComparison.Ordinal);},
            issue=>{Assert.Equal("CK_Amount",issue.Name);Assert.Contains("NULL",issue.Difference,StringComparison.Ordinal);},
            issue=>Assert.Equal("CK_ExplicitCollation",issue.Name),
            issue=>{Assert.Equal("AuditItems",issue.Name);Assert.Contains("発火条件",issue.Difference,StringComparison.Ordinal);});
        var disconnected=generated.Compatibility.Where(static issue=>issue.Code is "SQL_DEFAULT_WRITE_PATH" or "SQL_CHECK_WRITE_PATH");
        var stringIssue=Assert.Single(disconnected);
        Assert.Equal("SQL_CHECK_WRITE_PATH",stringIssue.Code);
        Assert.Equal("CK_Code",stringIssue.Name);
    }

    [Fact]
    public void ImportedChecksRespectSqlUnknownAndRunOnWrites(){
        var id=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var amount=new ColumnCatalog(1,"Amount",new(DatabaseTypeKind.Int32,true,SqlTypeName:"int"),false,"((4))");
        var created=new ColumnCatalog(2,"CreatedAt",new(DatabaseTypeKind.DateTime,false,SqlTypeName:"datetime2",Scale:7),false,"(sysutcdatetime())");
        const string triggerSql="""
            CREATE TRIGGER dbo.TR_Items_Audit ON dbo.Items AFTER INSERT AS
                INSERT dbo.Audit(Id,Amount,CreatedAt) SELECT inserted.Id,inserted.Amount,inserted.CreatedAt FROM inserted;
            """;
        var trigger=new TriggerCatalog("TR_Items_Audit",triggerSql,false,false){
            Program=Assert.IsType<SqlServerTriggerProgram>(SqlServerTriggerProgram.Parse("dbo","Items","TR_Items_Audit",false,triggerSql))
        };
        var table=new TableCatalog("Items",[id,amount,created],new("PK_Items",[new("Id",false)]),checkConstraints:[
            new("CK_Amount","([Amount]>=(0) AND [Id]>(0))",false),new("CK_Disabled","([Id]<(0))",true)],triggers:[trigger]);
        var audit=new TableCatalog("Audit",[id,amount,created],new("PK_Audit",[new("Id",false)]));
        var charge=new ColumnCatalog(1,"Amount",new(DatabaseTypeKind.Decimal,true,Precision:12,Scale:3,SqlTypeName:"decimal"),false);
        var invoice=new TableCatalog("Invoices",[id,charge],new("PK_Invoices",[new("Id",false)]),checkConstraints:[
            new("CK_InvoiceAmount","([Amount]>=(-0.250) AND [Amount]<=(200.000))",false)]);
        var enabled=new ColumnCatalog(1,"Enabled",SqlServerTypeMapper.Map("bit",true,1,1,0),false,"((1))");
        var rate=new ColumnCatalog(2,"Rate",SqlServerTypeMapper.Map("decimal",true,5,8,2),false,"((1.005))");
        var balance=new ColumnCatalog(3,"Balance",SqlServerTypeMapper.Map("money",true,8,19,4),false,"((-1.23455))");
        var cap=new ColumnCatalog(4,"Cap",SqlServerTypeMapper.Map("smallmoney",true,4,10,4),false,"((214748.3647))");
        var accounts=new TableCatalog("Accounts",[id,enabled,rate,balance,cap],new("PK_Accounts",[new("Id",false)]));
        var birth=new ColumnCatalog(1,"BirthDate",new(DatabaseTypeKind.Date,false,SqlTypeName:"date"),false);
        var hire=new ColumnCatalog(2,"HireDate",new(DatabaseTypeKind.Date,false,SqlTypeName:"date"),false);
        var end=new ColumnCatalog(3,"EndDate",new(DatabaseTypeKind.Date,true,SqlTypeName:"date"),false);
        var employees=new TableCatalog("Employees",[id,birth,hire,end],new("PK_Employees",[new("Id",false)]),checkConstraints:[
            new("CK_Employee_BirthDate","([BirthDate]>='1930-01-01' AND [BirthDate]<=dateadd(year,(-18),getdate()))",false),
            new("CK_Employee_HireDate","([HireDate]>='1996-07-01' AND [HireDate]<=dateadd(day,(1),getdate()))",false),
            new("CK_Employee_EndDate","([EndDate]>=[HireDate] OR [EndDate] IS NULL)",false)]);
        var productClass=new ColumnCatalog(1,"Class",new(DatabaseTypeKind.String,true,2,SqlTypeName:"nchar",Collation:"SQL_Latin1_General_CP1_CI_AS"),false);
        var productCode=new ColumnCatalog(2,"Code",new(DatabaseTypeKind.String,true,2,SqlTypeName:"nvarchar",Collation:"Latin1_General_100_BIN2"),false);
        var products=new TableCatalog("Products",[id,productClass,productCode],new("PK_Products",[new("Id",false)]),checkConstraints:[
            new("CK_Product_Class","(upper([Class])='H' OR upper([Class])='M' OR upper([Class])='L' OR [Class] IS NULL)",false),
            new("CK_Product_Code","([Code]<>N'X')",false)]);
        var generated=CSharpDatabaseGenerator.Generate(new("ImportedRuleWrites",[new("dbo",[table,audit,invoice,accounts,employees,products])],"SQL_Latin1_General_CP1_CI_AS"),
            new ViewImportOptions(new SqlServerViewTranslator()));
        var productRules=Assert.Single(generated.Files,static source=>source.RelativePath=="TableRules/dbo/Products.cs");
        Assert.Contains("CK_Product_Class(",productRules.Content,StringComparison.Ordinal);
        Assert.Contains("CK_Product_Code(",productRules.Content,StringComparison.Ordinal);
        Assert.Contains("void TR_Items_Audit(",Assert.Single(generated.Files,static source=>source.RelativePath=="TableRules/dbo/Items.cs").Content,StringComparison.Ordinal);
        Assert.DoesNotContain(generated.Compatibility,static issue=>issue.Code=="SQL_TABLE_TRIGGER");
        Assert.DoesNotContain(generated.Compatibility,static issue=>issue.Code is "SQL_CHECK_WRITE_PATH" or "SQL_CHECK_EXPRESSION" or "SQL_DEFAULT_WRITE_PATH");
        const string probe="""
            using ImportedRuleWrites.TableRules.dbo;
            public static class Probe {
                public static bool Run(){
                    using var db=new ImportedRuleWrites.ImportedRuleWrites(global::Seamless.Database.DatabaseContainerOptions.InMemory);
                    var before=global::System.DateTime.UtcNow;
                    db.dbo.Items.Insert(Id:1);
                    db.dbo.Items.Insert(Id:2,Amount:null);
                    db.dbo.Items.Insert(Id:3,Amount:0);
                    if(db.dbo.Items[new(1)].Amount!=4||db.dbo.Items[new(2)].Amount is not null||db.dbo.Items[new(3)].Amount!=0){return false;}
                    if(db.dbo.Items[new(1)].CreatedAt<before||db.dbo.Items[new(1)].CreatedAt>global::System.DateTime.UtcNow){return false;}
                    try{db.dbo.Items.Insert(Id:4,Amount:-1);return false;}
                    catch(global::Seamless.Database.TableCheckException error)when(error.ConstraintName=="CK_Amount"){}
                    try{db.dbo.Items.Insert(Id:0,Amount:null);return false;}
                    catch(global::Seamless.Database.TableCheckException error)when(error.ConstraintName=="CK_Amount"){}
                    try{db.dbo.Items.Update(new ImportedRuleWrites.Keys.dbo.Items(2),row=>new(new(2),-1,row.CreatedAt));return false;}
                    catch(global::Seamless.Database.TableCheckException error)when(error.ConstraintName=="CK_Amount"){}
                    if(db.dbo.Audit.Count!=3||db.dbo.Audit[new(1)].Amount!=4||db.dbo.Audit[new(2)].Amount is not null){return false;}
                    db.dbo.Audit.Insert(new(new(5),0,before));
                    try{db.dbo.Items.InsertRange([new(new(4),1,before),new(new(5),2,before)]);return false;}
                    catch(global::Seamless.Database.PrimaryKeyViolationException){}
                    if(db.dbo.Items.ContainsKey(new(4))||db.dbo.Items.ContainsKey(new(5))||db.dbo.Audit.ContainsKey(new(4))){return false;}
                    db.dbo.Invoices.Insert(new(new(1),-0.250m));
                    db.dbo.Invoices.Insert(new(new(2),null));
                    try{db.dbo.Invoices.Insert(new(new(3),-0.251m));return false;}
                    catch(global::Seamless.Database.TableCheckException error)when(error.ConstraintName=="CK_InvoiceAmount"){}
                    try{db.dbo.Invoices.Update(new ImportedRuleWrites.Keys.dbo.Invoices(2),row=>new(new(2),200.001m));return false;}
                    catch(global::Seamless.Database.TableCheckException error)when(error.ConstraintName=="CK_InvoiceAmount"){}
                    if(db.dbo.Invoices.ContainsKey(new(3))||db.dbo.Invoices[new(2)].Amount is not null){return false;}
                    db.dbo.Accounts.Insert(Id:1);
                    db.dbo.Accounts.Insert(Id:2,Enabled:global::Seamless.Database.SqlServer.Types.Bit.Zero,Rate:0m,Balance:0m,Cap:0m);
                    db.dbo.Accounts.Insert(Id:3,Enabled:null,Rate:null,Balance:null,Cap:null);
                    var account=db.dbo.Accounts[new(1)];
                    if(account.Enabled?.Value!=1||account.Rate!=1.01m||account.Balance!=-1.2346m||account.Cap!=214748.3647m){return false;}
                    account=db.dbo.Accounts[new(2)];
                    if(account.Enabled?.Value!=0||account.Rate!=0m||account.Balance!=0m||account.Cap!=0m){return false;}
                    account=db.dbo.Accounts[new(3)];
                    if(account.Enabled is not null||account.Rate is not null||account.Balance is not null||account.Cap is not null){return false;}
                    var birth=new global::System.DateOnly(1930,1,1);
                    var hire=new global::System.DateOnly(1996,7,1);
                    var today=global::System.DateOnly.FromDateTime(global::System.DateTime.Today);
                    db.dbo.Employees.Insert(new(new(1),birth,hire,null));
                    db.dbo.Employees.Insert(new(new(2),birth,hire,hire));
                    try{db.dbo.Employees.Insert(new(new(3),today.AddYears(-17),hire,null));return false;}
                    catch(global::Seamless.Database.TableCheckException error)when(error.ConstraintName=="CK_Employee_BirthDate"){}
                    try{db.dbo.Employees.Insert(new(new(3),birth,today.AddDays(2),null));return false;}
                    catch(global::Seamless.Database.TableCheckException error)when(error.ConstraintName=="CK_Employee_HireDate"){}
                    try{db.dbo.Employees.Update(new ImportedRuleWrites.Keys.dbo.Employees(1),row=>new(new(1),row.BirthDate,row.HireDate,hire.AddDays(-1)));return false;}
                    catch(global::Seamless.Database.TableCheckException error)when(error.ConstraintName=="CK_Employee_EndDate"){}
                    if(db.dbo.Employees.ContainsKey(new(3))||db.dbo.Employees[new(1)].EndDate is not null){return false;}
                    db.dbo.Products.Insert(new(new(1),"h ","x"));
                    db.dbo.Products.Insert(new(new(2),null,null));
                    try{db.dbo.Products.Insert(new(new(3),"A",null));return false;}
                    catch(global::Seamless.Database.TableCheckException error)when(error.ConstraintName=="CK_Product_Class"){}
                    try{db.dbo.Products.Update(new ImportedRuleWrites.Keys.dbo.Products(1),row=>new(new(1),row.Class,"X "));return false;}
                    catch(global::Seamless.Database.TableCheckException error)when(error.ConstraintName=="CK_Product_Code"){}
                    try{db.dbo.Products.Insert(new(new(3),"ʜ",null));return false;}
                    catch(global::System.NotSupportedException error)when(error.Message.Contains("CK_Product_Class")&&error.Message.Contains("ASCII")){}
                    if(db.dbo.Products.ContainsKey(new(3))||db.dbo.Products[new(1)].Code!="x"){return false;}
                    return db.dbo.Items.InsertRange([new(new(4),1,before),new(new(6),5,before)])==2
                        &&db.dbo.Items.Count==5&&db.dbo.Audit.Count==6;
                }
            }
            """;
        var context=new AssemblyLoadContext(nameof(ImportedChecksRespectSqlUnknownAndRunOnWrites),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated with{Files=[..generated.Files,new("Probe.cs",probe)]});
            Assert.Equal(true,assembly.GetType("Probe",true)!.GetMethod("Run")!.Invoke(null,null));
        }finally{context.Unload();}
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ImportedTypedXmlUsesItsSchemaOnInsertAndUpdate(bool gateway){
        const string xsd="""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:contact">
              <xs:element name="Count" type="xs:int"/>
            </xs:schema>
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:note">
              <xs:element name="Note" type="xs:string"/>
            </xs:schema>
            """;
        var xml=new DatabaseType(DatabaseTypeKind.String,true,SqlTypeName:"xml"){
            XmlSchemaCollectionSchema="dbo",XmlSchemaCollectionName="Contacts"
        };
        var id=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var table=new TableCatalog("Items",[id,new(1,"Document",xml with{IsXmlDocument=true},false),new(2,"Content",xml,false)],
            new("PK_Items",[new("Id",false)]));
        var catalog=new DatabaseCatalog("TypedXmlWrites",[new("dbo",[table])],"SQL_Latin1_General_CP1_CI_AS"){
            XmlSchemaCollections=[new("dbo","Contacts",xsd)]
        };
        var generated=gateway
            ?CSharpDatabaseGenerator.Generate(catalog,preserveSqlRows:true,executableViews:true,runtimeSql:false,collectible:true)
            :CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(new SqlServerViewTranslator()));
        Assert.DoesNotContain(generated.Compatibility,static issue=>issue.Code=="XML_SCHEMA");
        Assert.All(generated.Files,file=>Assert.DoesNotContain("__SqlXmlCollections",file.Content));
        if(!gateway){
            var source=Assert.Single(generated.Files).Content;
            Assert.Contains("SqlXmlDocument<global::TypedXmlWrites.XmlSchemas.dbo.Contacts>? Document",source);
            Assert.Contains("SqlXmlContent<global::TypedXmlWrites.XmlSchemas.dbo.Contacts>? Content",source);
            Assert.DoesNotContain("ColumnRules=",source);
        }
        var typedValue=gateway?"string? Value(string? value)=>value;"
            :"SqlXmlValue? Value(string? value)=>SqlXmlValue.FromText(value);";
        var probe=$$"""
            using global::Seamless.Database;
            using global::Seamless.Database.Query;
            public static class Probe{
                private static {{typedValue}}
                public static bool Run(DatabaseContainerOptions options){
                    using var db=new TypedXmlWrites.DatabaseContainer(options);
                    const string count="<Count xmlns='urn:contact'>1</Count>";
                    const string note="<Note xmlns='urn:note'>ok</Note>";
                    db.dbo.Items.Insert(new(new(1),Value(count),Value(count+note)));
                    db.dbo.Items.Insert(new(new(2),null,Value("")));
                    if(!Reject(()=>db.dbo.Items.Insert(new(new(3),Value("<Count xmlns='urn:contact'>bad</Count>"),null)),"Document","bad")
                        ||!Reject(()=>db.dbo.Items.Insert(new(new(4),Value(count+count),null)),"Document","root")
                        ||!Reject(()=>db.dbo.Items.Update(new(1),row=>new(new(1),row.Document,Value("<Count>1</Count>"))),"Content","Count")
                        ||!Reject(()=>db.dbo.Items.Update(new(1),row=>new(new(1),row.Document,Value("plain text"))),"Content","テキスト")){
                        return false;
                    }
                    return db.dbo.Items.Count==2&&db.dbo.Items[new(1)].Content?.ToString()==count+note;
                }
                private static bool Reject(global::System.Action write,string column,string reason){
                    try{write();return false;}
                    catch(SqlQueryException error){return error.Message.Contains("dbo.Items."+column)&&error.Message.Contains(reason);}
                }
            }
            """;
        var context=new AssemblyLoadContext(nameof(ImportedTypedXmlUsesItsSchemaOnInsertAndUpdate),isCollectible:true);
        try{
            var source=probe.Replace("TypedXmlWrites.DatabaseContainer",generated.TypeFullName,StringComparison.Ordinal);
            var assembly=TranslatedViewImport.Compile(context,generated with{Files=[..generated.Files,new("Probe.cs",source)]});
            var options=gateway?DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1}:DatabaseContainerOptions.InMemory;
            Assert.Equal(true,assembly.GetType("Probe",true)!.GetMethod("Run")!.Invoke(null,[options]));
            var restored=SeamlessCatalogReader.Read(assembly.GetType(generated.TypeFullName,true)!).Catalog;
            var collection=Assert.Single(restored.XmlSchemaCollections);
            Assert.Equal(("dbo","Contacts",xsd),(collection.Schema,collection.Name,collection.Definition));
            var definitions=Assert.Single(restored.Schemas.Single(schema=>schema.Name=="dbo").Tables).Columns;
            Assert.Equal("xml(DOCUMENT [dbo].[Contacts])",SqlServerSchemaScript.TypeText(definitions.Single(column=>column.Name=="Document").Type));
            Assert.Equal("xml(CONTENT [dbo].[Contacts])",SqlServerSchemaScript.TypeText(definitions.Single(column=>column.Name=="Content").Type));
        }finally{context.Unload();}
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task AuthoredDefaultAndCheckAreBoundFromPublishedCSharp(){
        const string definition="""
            namespace AuthoredRules {
                internal static partial class DatabaseGenerator;
                public sealed partial class AuthoredRules:global::Seamless.Database.DatabaseContainer {
                    public AuthoredRules(global::Seamless.Database.DatabaseContainerOptions options):base(options){}
                    public global::Seamless.Database.Table<int,Rows.Item> Items=>this.Table<int,Rows.Item>(static row=>row.Id);
                    public global::Seamless.Database.Table<int,Rows.Audit> Audit=>this.Table<int,Rows.Audit>(static row=>row.Id);
                }
            }
            namespace AuthoredRules.Rows {
                public readonly record struct Item(int Id,int Score,global::System.DateTime CreatedAt);
                public readonly record struct Audit(int Id,int Score);
            }
            namespace AuthoredRules.TableRules {
                internal static partial class Item {
                    private static class Default {
                        public static int Score=>7;
                        public static global::System.DateTime CreatedAt=>global::System.DateTime.UtcNow;
                    }
                    private static class Check {
                        private const int Minimum=1;
                        public static bool Valid(Rows.Item row)=>row.Score>=Minimum&&row.Id>0;
                    }
                    private static class AfterInsert {
                        public static void WriteAudit(AuthoredRules db,global::Seamless.Database.RowChanges<Rows.Item> changes){
                            foreach(var row in changes.Inserted){
                                db.Audit.Insert(new(row.Id,row.Score));
                            }
                        }
                    }
                }
            }
            """;
        var generated=new GeneratedDatabase("AuthoredRules","AuthoredRules","test",[new("Rules.cs",definition)],[]);
        var context=new AssemblyLoadContext(nameof(AuthoredDefaultAndCheckAreBoundFromPublishedCSharp),isCollectible:true);
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="master",Pooling=false,
        };
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_AuthoredRules_"+Guid.NewGuid().ToString("N");
        var file=Path.Combine(Path.GetTempPath(),target+".sql");
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType("AuthoredRules.AuthoredRules",true)!;
            var original=SeamlessCatalogReader.Read(type);
            var plan=SqlServerDatabaseExporter.Prepare(original,new("","test"),type);
            var restored=Assert.Single(Assert.Single(plan.Target.Schemas,schema=>schema.Name=="dbo").Tables,item=>item.Name=="Items");
            Assert.Equal("(7)",restored.Columns.Single(column=>column.Name=="Score").DefaultDefinition);
            Assert.Equal("sysutcdatetime()",restored.Columns.Single(column=>column.Name=="CreatedAt").DefaultDefinition);
            Assert.Equal("Valid",Assert.Single(restored.CheckConstraints).Name);
            Assert.Equal("WriteAudit",Assert.Single(restored.Triggers).Name);
            var rebound=PublishedSqlObjects.BindAuthoredTableRules(type,original.Catalog,CancellationToken.None);
            Assert.Equal(Assert.Single(restored.CheckConstraints).Definition,Assert.Single(Assert.Single(
                Assert.Single(rebound.Schemas,schema=>schema.Name=="dbo").Tables,item=>item.Name=="Items").CheckConstraints).Definition);
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,original,file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.Catalog.DefaultCollation);
            settings.InitialCatalog=target;
            await using var sql=new SqlConnection(settings.ConnectionString);
            await sql.OpenAsync();
            using(var insert=new SqlCommand("INSERT dbo.Items(Id) VALUES(1); SELECT Score FROM dbo.Items WHERE DATEDIFF(second,CreatedAt,SYSUTCDATETIME()) BETWEEN 0 AND 120;",sql)){
                Assert.Equal(7,await insert.ExecuteScalarAsync());
            }
            foreach(var text in new[]{"INSERT dbo.Items(Id,Score) VALUES(2,0);","UPDATE dbo.Items SET Score=0 WHERE Id=1;"}){
                using var invalid=new SqlCommand(text,sql);
                var error=await Assert.ThrowsAsync<SqlException>(()=>invalid.ExecuteNonQueryAsync());
                Assert.Equal(547,error.Number);
                Assert.Contains("Valid",error.Message,StringComparison.Ordinal);
            }
            using(var audit=new SqlCommand("SELECT Score FROM dbo.Audit WHERE Id=1;",sql)){Assert.Equal(7,await audit.ExecuteScalarAsync());}
            using(var seed=new SqlCommand("INSERT dbo.Audit(Id,Score) VALUES(3,99);",sql)){await seed.ExecuteNonQueryAsync();}
            using(var batch=new SqlCommand("INSERT dbo.Items(Id) VALUES(2),(3);",sql)){
                var error=await Assert.ThrowsAsync<SqlException>(()=>batch.ExecuteNonQueryAsync());
                Assert.Contains(error.Errors.Cast<SqlError>(),item=>item.Number is 2601 or 2627);
            }
            using(var verify=new SqlCommand("SELECT (SELECT COUNT(*) FROM dbo.Items WHERE Id IN(2,3))+(SELECT COUNT(*) FROM dbo.Audit WHERE Id=2);",sql)){
                Assert.Equal(0,await verify.ExecuteScalarAsync());
            }
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task ImportedRowsUseSchemaQualifiedRulesForInsertAndSqlExport(){
        var id=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var score=new ColumnCatalog(1,"Score",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var item=new TableCatalog("Items",[id,score],new("PK_Items",[new("Id",false)]));
        var audit=new TableCatalog("Audit",[id,score],new("PK_Audit",[new("Id",false)]));
        const string triggerSql="""
            CREATE TRIGGER Sales.TR_Items_Audit ON Sales.Items AFTER INSERT AS
                INSERT Purchasing.Audit (Score,Id) SELECT inserted.Score,inserted.Id FROM inserted;
            """;
        var trigger=new TriggerCatalog("TR_Items_Audit",triggerSql,false,false){
            Program=Assert.IsType<SqlServerTriggerProgram>(SqlServerTriggerProgram.Parse("Sales","Items","TR_Items_Audit",false,triggerSql))
        };
        var rate=new ColumnCatalog(2,"Rate",SqlServerTypeMapper.Map("decimal",true,5,8,2),false,"((1.25))");
        var code=new ColumnCatalog(3,"Code",new(DatabaseTypeKind.String,true,8,SqlTypeName:"nvarchar",Collation:"SQL_Latin1_General_CP1_CI_AS"),false);
        var sale=new TableCatalog("Items",[id,score with{DefaultDefinition="((7))",DefaultConstraintName="DF_Sales_Items_Score"},rate,code],
            new("PK_Items",[new("Id",false)]),checkConstraints:[
                new("CK_Items_Score","([Score]>(6) AND [Id]>(0))",false),
                new("CK_Items_Rate","(([Rate]>=(1.00) AND [Score]>(4)) OR ([Rate] IS NULL AND [Score]>(100)))",false),
                new("CK_Items_Code","(upper([Code])='OLD' OR [Code]=N'OK')",false)],triggers:[trigger]);
        var generated=CSharpDatabaseGenerator.Generate(new("ImportedEditableRules",[
            new("Sales",[sale]),new("Purchasing",[item,audit])],"SQL_Latin1_General_CP1_CI_AS"),new ViewImportOptions(new SqlServerViewTranslator()));
        var rule=Assert.Single(generated.Files,static source=>source.RelativePath=="TableRules/Sales/Items.cs");
        var row=Assert.Single(generated.Files,static source=>source.RelativePath=="Tables/Sales/Items.cs");
        Assert.Contains("DefaultRules=[",row.Content,StringComparison.Ordinal);
        Assert.Contains("CheckRules=[",row.Content,StringComparison.Ordinal);
        Assert.Contains("AfterTriggerRules=[",row.Content,StringComparison.Ordinal);
        Assert.DoesNotContain("__SqlTableRules",row.Content,StringComparison.Ordinal);
        Assert.Contains("Score=>7",rule.Content,StringComparison.Ordinal);
        Assert.Contains("CK_Items_Rate(",rule.Content,StringComparison.Ordinal);
        Assert.Contains("CK_Items_Code(",rule.Content,StringComparison.Ordinal);
        Assert.Contains("void TR_Items_Audit(",rule.Content,StringComparison.Ordinal);
        const string definition="""
            using ImportedEditableRules.TableRules.Sales;
            public static class Probe {
                public static int Run(){
                    using var db=new ImportedEditableRules.DatabaseContainer(global::Seamless.Database.DatabaseContainerOptions.InMemory);
                    db.Sales.Items.Insert(Id:1,Code:null);
                    return db.Sales.Items[new(1)].Score;
                }
                public static bool AcceptsFive(){
                    using var db=new ImportedEditableRules.DatabaseContainer(global::Seamless.Database.DatabaseContainerOptions.InMemory);
                    try{db.Sales.Items.Insert(Id:1,Score:5,Code:null);return true;}
                    catch(global::Seamless.Database.TableCheckException error)when(error.ConstraintName=="CK_Items_Score"){return false;}
                }
                public static bool PreservesUnknown(){
                    using var db=new ImportedEditableRules.DatabaseContainer(global::Seamless.Database.DatabaseContainerOptions.InMemory);
                    db.Sales.Items.Insert(Id:1,Score:5,Rate:null,Code:null);
                    if(db.Sales.Items[new(1)].Rate is not null){return false;}
                    try{db.Sales.Items.Insert(Id:2,Score:3,Rate:null,Code:null);return false;}
                    catch(global::Seamless.Database.TableCheckException error)when(error.ConstraintName=="CK_Items_Rate"){
                        return !db.Sales.Items.ContainsKey(new(2));
                    }
                }
                public static bool AcceptsNewCode(){
                    using var db=new ImportedEditableRules.DatabaseContainer(global::Seamless.Database.DatabaseContainerOptions.InMemory);
                    try{db.Sales.Items.Insert(Id:1,Code:"new ");return true;}
                    catch(global::Seamless.Database.TableCheckException error)when(error.ConstraintName=="CK_Items_Code"){return false;}
                }
                public static int AuditScore(){
                    using var db=new ImportedEditableRules.DatabaseContainer(global::Seamless.Database.DatabaseContainerOptions.InMemory);
                    db.Sales.Items.Insert(Id:1,Code:null);
                    return db.Purchasing.Audit[new(1)].Score;
                }
                public static bool RollsBackWholeBatch(){
                    using var db=new ImportedEditableRules.DatabaseContainer(global::Seamless.Database.DatabaseContainerOptions.InMemory);
                    db.Purchasing.Audit.Insert(new(new(2),-1));
                    try{db.Sales.Items.InsertRange([new(new(1),7,1.25m,null),new(new(2),7,1.25m,null)]);}
                    catch(global::Seamless.Database.PrimaryKeyViolationException){
                        return db.Sales.Items.Count==0&&db.Purchasing.Audit.Count==1&&db.Purchasing.Audit[new(2)].Score==-1;
                    }
                    return false;
                }
            }
            """;
        var context=new AssemblyLoadContext(nameof(ImportedRowsUseSchemaQualifiedRulesForInsertAndSqlExport),isCollectible:true);
        var beforeContext=new AssemblyLoadContext("ImportedEditableRulesBefore",isCollectible:true);
        var missingContext=new AssemblyLoadContext("ImportedEditableRulesMissing",isCollectible:true);
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="master",Pooling=false,
        };
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_ImportedRules_"+Guid.NewGuid().ToString("N");
        var file=Path.Combine(Path.GetTempPath(),target+".sql");
        try{
            var missing=TranslatedViewImport.Compile(missingContext,generated with{Files=generated.Files.Where(source=>source!=rule).ToArray()});
            var missingType=missing.GetType("ImportedEditableRules.DatabaseContainer",true)!;
            var missingError=Assert.Throws<InvalidDataException>(()=>
                SqlServerDatabaseExporter.Prepare(SeamlessCatalogReader.Read(missingType),new("",target),missingType));
            Assert.Contains("Sales.Items.TR_Items_Audit",missingError.Message,StringComparison.Ordinal);
            var before=TranslatedViewImport.Compile(beforeContext,generated with{Files=[..generated.Files,new("Rules.cs",definition)]});
            Assert.Equal(7,before.GetType("Probe",true)!.GetMethod("Run")!.Invoke(null,null));
            Assert.Equal(false,before.GetType("Probe",true)!.GetMethod("AcceptsFive")!.Invoke(null,null));
            Assert.Equal(false,before.GetType("Probe",true)!.GetMethod("AcceptsNewCode")!.Invoke(null,null));
            Assert.Equal(7,before.GetType("Probe",true)!.GetMethod("AuditScore")!.Invoke(null,null));
            var edited=generated.Files.Select(source=>source==rule
                ?source with{Content=source.Content.Replace("Score=>7","Score=>9",StringComparison.Ordinal)
                    .Replace("row.Score>6","row.Score>2",StringComparison.Ordinal)
                    .Replace("CheckAsciiLiteral(\"OLD\")","CheckAsciiLiteral(\"NEW\")",StringComparison.Ordinal)
                    .Replace("Score:item.Score","Score:42",StringComparison.Ordinal)}
                :source);
            var after=TranslatedViewImport.Compile(context,generated with{Files=[..edited,new("Rules.cs",definition)]});
            Assert.Equal(9,after.GetType("Probe",true)!.GetMethod("Run")!.Invoke(null,null));
            Assert.Equal(true,after.GetType("Probe",true)!.GetMethod("AcceptsFive")!.Invoke(null,null));
            Assert.Equal(true,after.GetType("Probe",true)!.GetMethod("PreservesUnknown")!.Invoke(null,null));
            Assert.Equal(true,after.GetType("Probe",true)!.GetMethod("AcceptsNewCode")!.Invoke(null,null));
            Assert.Equal(42,after.GetType("Probe",true)!.GetMethod("AuditScore")!.Invoke(null,null));
            Assert.Equal(true,after.GetType("Probe",true)!.GetMethod("RollsBackWholeBatch")!.Invoke(null,null));
            var type=after.GetType("ImportedEditableRules.DatabaseContainer",true)!;
            var catalog=SeamlessCatalogReader.Read(type);
            var plan=SqlServerDatabaseExporter.Prepare(catalog,new("",target),type);
            var writtenDefault=plan.Target.Schemas.Single(static schema=>schema.Name=="Sales").Tables.Single()
                .Columns.Single(static column=>column.Name=="Score");
            Assert.Equal("(9)",writtenDefault.DefaultDefinition);
            Assert.Equal("DF_Sales_Items_Score",writtenDefault.DefaultConstraintName);
            Assert.Null(plan.Target.Schemas.Single(static schema=>schema.Name=="Purchasing").Tables.Single(static table=>table.Name=="Items")
                .Columns.Single(static column=>column.Name=="Score").DefaultDefinition);
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,catalog,file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,catalog.Catalog.DefaultCollation);
            settings.InitialCatalog=target;
            await using var sql=new SqlConnection(settings.ConnectionString);
            await sql.OpenAsync();
            using var insert=new SqlCommand("INSERT Sales.Items(Id) VALUES(1); SELECT Score FROM Sales.Items;",sql);
            Assert.Equal(9,await insert.ExecuteScalarAsync());
            using var auditScore=new SqlCommand("SELECT Score FROM Purchasing.Audit WHERE Id=1;",sql);
            Assert.Equal(42,await auditScore.ExecuteScalarAsync());
            using var seedAudit=new SqlCommand("INSERT Purchasing.Audit(Id,Score) VALUES(21,-1);",sql);
            Assert.Equal(1,await seedAudit.ExecuteNonQueryAsync());
            using var duplicate=new SqlCommand("INSERT Sales.Items(Id) VALUES(20),(21);",sql);
            var duplicateError=await Assert.ThrowsAsync<SqlException>(()=>duplicate.ExecuteNonQueryAsync());
            Assert.Equal(2627,duplicateError.Errors[0].Number);
            using var rolledBack=new SqlCommand("SELECT (SELECT COUNT(*) FROM Sales.Items WHERE Id IN (20,21))+(SELECT COUNT(*) FROM Purchasing.Audit WHERE Id=20);",sql);
            Assert.Equal(0,await rolledBack.ExecuteScalarAsync());
            using var named=new SqlCommand("SELECT name FROM sys.default_constraints WHERE parent_object_id=OBJECT_ID(N'Sales.Items') AND name=N'DF_Sales_Items_Score';",sql);
            Assert.Equal("DF_Sales_Items_Score",await named.ExecuteScalarAsync());
            using var accepted=new SqlCommand("INSERT Sales.Items(Id,Score) VALUES(2,5);",sql);
            Assert.Equal(2,await accepted.ExecuteNonQueryAsync());
            using var unknown=new SqlCommand("INSERT Sales.Items(Id,Score,Rate) VALUES(4,5,NULL);",sql);
            Assert.Equal(2,await unknown.ExecuteNonQueryAsync());
            using var updatedCode=new SqlCommand("INSERT Sales.Items(Id,Code) VALUES(6,N'new '),(7,N'ok');",sql);
            Assert.Equal(4,await updatedCode.ExecuteNonQueryAsync());
            using var oldCode=new SqlCommand("UPDATE Sales.Items SET Code=N'old' WHERE Id=6;",sql);
            var codeError=await Assert.ThrowsAsync<SqlException>(()=>oldCode.ExecuteNonQueryAsync());
            Assert.Equal(547,codeError.Number);
            Assert.Contains("CK_Items_Code",codeError.Message,StringComparison.Ordinal);
            using var falseAndUnknown=new SqlCommand("INSERT Sales.Items(Id,Score,Rate) VALUES(5,3,NULL);",sql);
            var rejected=await Assert.ThrowsAsync<SqlException>(()=>falseAndUnknown.ExecuteNonQueryAsync());
            Assert.Equal(547,rejected.Number);
            Assert.Contains("CK_Items_Rate",rejected.Message,StringComparison.Ordinal);
            using var invalid=new SqlCommand("INSERT Sales.Items(Id,Score) VALUES(3,1);",sql);
            var error=await Assert.ThrowsAsync<SqlException>(()=>invalid.ExecuteNonQueryAsync());
            Assert.Equal(547,error.Number);
            Assert.Contains("CK_Items_Score",error.Message,StringComparison.Ordinal);
        }finally{
            missingContext.Unload();
            beforeContext.Unload();
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [Fact]
    public void TriggerScriptUsesPublishedProgramAndRejectsAnOriginalBodyWithoutIt(){
        const string sql="""
            CREATE TRIGGER dbo.ItemCheck ON dbo.Items AFTER UPDATE AS
            IF EXISTS (SELECT 1 FROM inserted) RAISERROR ('Original definition',16,1);
            """;
        const string supported="""
            CREATE TRIGGER dbo.ItemCheck ON dbo.Items AFTER UPDATE AS
            DECLARE @id int;
            SELECT @id=i.Id FROM inserted AS i WHERE i.Id>1;
            IF (@id>1) BEGIN RAISERROR ('Original definition',16,1); ROLLBACK TRANSACTION; END;
            """;
        var trigger=new TriggerCatalog("ItemCheck",sql,false,false){
            Program=Assert.IsType<SqlServerTriggerProgram>(SqlServerTriggerProgram.Parse("dbo","Items","ItemCheck",false,supported)),
        };
        var id=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var table=new TableCatalog("Items",[id],new("PK_Items",[new("Id",false)]),triggers:[trigger]);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(new("TriggerExample",[new("dbo",[table])])));
        var original=Assert.Single(generated.Files);
        Assert.DoesNotContain("CREATE TRIGGER",original.Content);
        var edited=generated with{Files=[original with{Content=original.Content.Replace("Original definition","Edited definition",StringComparison.Ordinal)}]};
        var context=new AssemblyLoadContext(nameof(TriggerScriptUsesPublishedProgramAndRejectsAnOriginalBodyWithoutIt),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,edited);
            var type=assembly.GetType(edited.TypeFullName,true)!;
            var plan=SqlServerDatabaseExporter.Prepare(SeamlessCatalogReader.Read(type),new("","test"),type);
            var definition=Assert.Single(plan.Script.Triggers);
            Assert.Contains("RAISERROR ('Edited definition',16,1);",definition);
            Assert.DoesNotContain("Original definition",definition);
        }finally{context.Unload();}
        var legacy=new TableCatalog("Items",[id],table.PrimaryKey,triggers:[trigger with{Program=null}]);
        var rejected=SqlServerSchemaScript.Create(new("TriggerExample",[new("dbo",[legacy])]));
        Assert.Empty(rejected.Triggers);
        Assert.Equal("ItemCheck",Assert.Single(rejected.TriggerIssues).Column);
    }
    [Fact]
    public void RollupKeepsNullKeySeparateFromSubtotalAndReturnsEmptyGrandTotal(){
        var details=new (string? Category,int Amount)[]{(null,2),(null,3),("A",7)};
        var groups=SqlRollup.Group(details,1,row=>[row.Category]).ToArray();
        Assert.Collection(groups,
            detail=>{Assert.Equal((byte?)0,SqlRollup.Grouping(detail,0));Assert.Equal(5,detail.Sum(row=>row.Amount));},
            detail=>{Assert.Equal((byte?)0,SqlRollup.Grouping(detail,0));Assert.Equal(7,detail.Sum(row=>row.Amount));},
            total=>{Assert.Equal((byte?)1,SqlRollup.Grouping(total,0));Assert.Equal(12,total.Sum(row=>row.Amount));});
        var empty=Assert.Single(SqlRollup.Group(Array.Empty<int>(),1,row=>[row]));
        Assert.Equal((byte?)1,SqlRollup.Grouping(empty,0));
        Assert.Empty(empty);
    }
    [Fact]
    public void ImportedSourceCombinesDefinitionsWithoutSqlBodies(){
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var text=new DatabaseType(DatabaseTypeKind.String,false,128,SqlTypeName:"nvarchar");
        var timestamp=new DatabaseType(DatabaseTypeKind.DateTime,false,8,Scale:3,SqlTypeName:"datetime");
        var xml=new DatabaseType(DatabaseTypeKind.Xml,true,SqlTypeName:"xml");
        var columns=new ColumnCatalog[]{new(0,"Id",integer,true){IdentitySeed=7,IdentityIncrement=2,InitialIdentityValue=101},new(1,"Code",text,false),new(2,"Note",text,false),new(3,"Time",timestamp,false),
            new(4,"XmlEvent",xml,false),new(5,"ParentId",integer with{IsNullable=true},false),
            new(6,"FixedCode",new(DatabaseTypeKind.String,false,2,SqlTypeName:"char"),false),
            new(7,"Label",text,false,ComputedDefinition:"ISNULL(N'SO'+CONVERT(nvarchar(23),[Id]),N'*** ERROR ***')")};
        const string view="CREATE VIEW [dbo].[ItemIds] AS\r\n\r\nSELECT [Id] FROM [dbo].[Items];";
        const string function="CREATE FUNCTION [dbo].[Seven](@source int) RETURNS int AS BEGIN RETURN @source; END;";
        const string procedure="CREATE PROCEDURE [dbo].[Status] AS BEGIN SET NOCOUNT ON; RETURN 7; END;";
        const string printProcedure="CREATE PROCEDURE [dbo].[Notify] AS BEGIN SET NOCOUNT ON; PRINT N'done'; END;";
        var scalarType=integer with{IsNullable=true};
        var scalarRoutine=new RoutineCatalog("dbo","Seven",RoutineKind.ScalarFunction,scalarType,[new(1,"@source",scalarType,false)],[],function,false,0,1);
        Assert.True(SqlServerRoutineCompiler.TryCompile(scalarRoutine,out var implementation,out var diagnostic),diagnostic);
        var source=new DatabaseCatalog("CombinedImport",[
            new("dbo",[new("Items",columns,new("PK_Items",[new("Id",false)]),
                uniqueKeys:[new("UQ_Items",[new("Code",false)]),new("UQ_Items_Id",[new("Id",false)])],
                foreignKeys:[new("FK_Items_Parent","dbo","Items",[("ParentId","Id")],"NO_ACTION","NO_ACTION")]),
                new("Account",[new(0,"Id",integer,false),new(1,"ParentId",integer with{IsNullable=true},false)],
                    new("PK_Account",[new("Id",false)]),
                    foreignKeys:[new("FK_Account_Account_ParentId","dbo","Account",[("ParentId","Id")],"NO_ACTION","NO_ACTION")]),
                new("Ordered",[new(0,"Item-Id",integer,false)],new("PK_Ordered_Custom",[new("Item-Id",true)],2),
                    foreignKeys:[new("FK_Ordered_Items","dbo","Items",[("Item-Id","Id")],"CASCADE","NO_ACTION")])],
                [new("ItemIds",[columns[0]],null,view)],[
                    scalarRoutine with{Implementation=implementation},
                    new("dbo","Status",RoutineKind.StoredProcedure,null,[],[],procedure,false,0,1),
                    new("dbo","Notify",RoutineKind.StoredProcedure,null,[],[],printProcedure,false,0,1)])],"Latin1_General_100_CI_AS");
        var generated=CSharpDatabaseGenerator.CombineImportedSource(
            CSharpDatabaseGenerator.Generate(source,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        var file=Assert.Single(generated.Files);
        Assert.Equal("CombinedImport.cs",file.RelativePath);
        Assert.DoesNotContain("<auto-generated",file.Content,StringComparison.Ordinal);
        Assert.Single(generated.Views);
        Assert.Equal(3,generated.Routines.Count);
        Assert.All(generated.Routines,routine=>Assert.Equal(file.RelativePath,routine.SourceFile));
        Assert.All(generated.Routines.Where(routine=>routine.Kind==RoutineKind.StoredProcedure),routine=>{
            Assert.False(routine.IsStub);
            Assert.Equal("CombinedImport.Procedures.dbo",routine.DeclaringTypeName);
        });
        Assert.Contains("[global::Seamless.Database.Procedure]",file.Content,StringComparison.Ordinal);
        Assert.DoesNotContain(view,file.Content,StringComparison.Ordinal);
        Assert.DoesNotContain(function,file.Content,StringComparison.Ordinal);
        Assert.DoesNotContain(procedure,file.Content,StringComparison.Ordinal);
        Assert.DoesNotContain("ImportedDatabase",file.Content,StringComparison.Ordinal);
        Assert.DoesNotContain("__SqlRestore",file.Content,StringComparison.Ordinal);
        Assert.DoesNotContain("new(\"dbo\",\"Seven\"",file.Content,StringComparison.Ordinal);
        Assert.DoesNotContain("__SqlColumns",file.Content,StringComparison.Ordinal);
        Assert.Contains("new(nameof(Time))",file.Content,StringComparison.Ordinal);
        Assert.DoesNotContain("new(nameof(Code)){Storage=",file.Content,StringComparison.Ordinal);
        Assert.DoesNotContain("new(nameof(XmlEvent))",file.Content,StringComparison.Ordinal);
        Assert.Contains("nameof(FixedCode)",file.Content,StringComparison.Ordinal);
        Assert.Contains("SqlColumnStorage.Char",file.Content,StringComparison.Ordinal);
        Assert.DoesNotContain("Kind=\"PrimaryKey\"",file.Content,StringComparison.Ordinal);
        Assert.DoesNotContain("Kind=\"ForeignKey\"",file.Content,StringComparison.Ordinal);
        Assert.DoesNotContain("InitialIdentityValue",file.Content,StringComparison.Ordinal);
        Assert.Contains("IdentityColumns",file.Content,StringComparison.Ordinal);
        Assert.Contains("IdentityColumns=[",file.Content,StringComparison.Ordinal);
        Assert.Contains("ForeignKey<global::CombinedImport.Tables.dbo.Account>]",file.Content,StringComparison.Ordinal);
        Assert.Contains("ForeignKey<global::CombinedImport.Tables.dbo.Items>(Name=\"FK_Items_Parent\")]",file.Content,StringComparison.Ordinal);
        Assert.Contains("ForeignKeyAction.Cascade",file.Content,StringComparison.Ordinal);
        Assert.Contains("TableForeignKey<global::CombinedImport.Tables.dbo.Items>",file.Content,StringComparison.Ordinal);
        Assert.DoesNotContain("ReferencedRow=typeof",file.Content,StringComparison.Ordinal);
        Assert.DoesNotContain("ReferencedTable=",file.Content,StringComparison.Ordinal);
        Assert.Contains("TableKeyLayout.NonClustered",file.Content,StringComparison.Ordinal);
        Assert.Contains("SqlXmlValue? XmlEvent",file.Content,StringComparison.Ordinal);
        Assert.Contains("TextBuffer128> Code",file.Content,StringComparison.Ordinal);
        Assert.Contains("UniqueKeyRules=[",file.Content,StringComparison.Ordinal);
        Assert.DoesNotContain("Kind=\"UniqueKey\"",file.Content,StringComparison.Ordinal);
        var compiler=new global::Seamless.Database.Compilation.NativeDatabaseCompiler();
        var native=compiler.Analyze(global::Seamless.Database.Compilation.NativeCompilationSnapshot.Create(
            nameof(ImportedSourceCombinesDefinitionsWithoutSqlBodies),[new(file.RelativePath,file.Content.Replace("Seed=7m","Seed=3m+4m",StringComparison.Ordinal))]),
            "CombinedImport.DatabaseContainer");
        var nativeTable=Assert.Single(native.Database.Tables,table=>table.Name=="Items");
        using var features=System.Text.Json.JsonDocument.Parse(Assert.IsType<string>(nativeTable.SourceFeatures));
        var nativeIdentity=Assert.Single(features.RootElement.EnumerateArray(),rule=>rule.GetProperty("Kind").GetString()=="Identity");
        Assert.Equal(7m,nativeIdentity.GetProperty("IdentitySeed").GetDecimal());
        Assert.Equal(2,features.RootElement.EnumerateArray().Count(rule=>rule.GetProperty("Kind").GetString()=="UniqueKey"));
        var nativeOrdered=Assert.Single(native.Database.Tables,table=>table.Name=="Ordered");
        using var orderedRules=JsonDocument.Parse(Assert.IsType<string>(nativeOrdered.SourceFeatures));
        var nativeForeignKey=Assert.Single(orderedRules.RootElement.EnumerateArray(),rule=>rule.GetProperty("Kind").GetString()=="ForeignKey").GetProperty("Definition");
        Assert.Equal("Items",nativeForeignKey.GetProperty("ReferencedTable").GetString());
        Assert.Equal("Item-Id",Assert.Single(nativeForeignKey.GetProperty("Columns").EnumerateArray()).GetProperty("Column").GetString());
        var invalid=compiler.Analyze(NativeCompilationSnapshot.Create("InvalidIdentity",
            [new(file.RelativePath,file.Content.Replace("Column=nameof(Id)","Column=nameof(Items)",StringComparison.Ordinal))]),
            "CombinedImport.DatabaseContainer");
        Assert.NotNull(Assert.Single(invalid.Diagnostics,diagnostic=>diagnostic.Code=="NATIVE_TABLE_RULE").Location);
        var context=new AssemblyLoadContext(nameof(ImportedSourceCombinesDefinitionsWithoutSqlBodies),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            Assert.NotNull(assembly.GetType("CombinedImport.Tables.dbo.Items"));
            var accountRow=assembly.GetType("CombinedImport.Tables.dbo.Account",true)!;
            Assert.Null(accountRow.GetField("__SqlTableRules",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static));
            var type=assembly.GetType("CombinedImport.DatabaseContainer",true)!;
            var catalog=SeamlessCatalogReader.Read(type);
            var tables=Assert.Single(catalog.Catalog.Schemas).Tables;
            var table=Assert.Single(tables,item=>item.Name=="Items");
            var identity=Assert.Single(table.Columns,column=>column.IsIdentity);
            Assert.Equal(7m,identity.IdentitySeed);
            Assert.Equal(2m,identity.IdentityIncrement);
            Assert.Null(identity.InitialIdentityValue);
            Assert.Equal("nvarchar(128)",SqlServerSchemaScript.TypeText(table.Columns.Single(column=>column.Name=="Code").Type));
            Assert.Equal("nvarchar(128)",SqlServerSchemaScript.TypeText(table.Columns.Single(column=>column.Name=="Note").Type));
            Assert.Equal("datetime",SqlServerSchemaScript.TypeText(table.Columns.Single(column=>column.Name=="Time").Type));
            Assert.Equal("xml",SqlServerSchemaScript.TypeText(table.Columns.Single(column=>column.Name=="XmlEvent").Type));
            Assert.Equal("char(2)",SqlServerSchemaScript.TypeText(table.Columns.Single(column=>column.Name=="FixedCode").Type));
            Assert.Equal("ISNULL((N'SO'+CONVERT(nvarchar(23),[Id])),N'*** ERROR ***')",table.Columns.Single(column=>column.Name=="Label").ComputedDefinition);
            Assert.Equal("PK_Items",table.PrimaryKey!.Name);
            Assert.Equal(new[]{"UQ_Items","UQ_Items_Id"},table.UniqueKeys.Select(key=>key.Name).Order(StringComparer.Ordinal));
            Assert.Equal("FK_Items_Parent",Assert.Single(table.ForeignKeys).Name);
            var account=Assert.Single(tables,item=>item.Name=="Account");
            Assert.Equal("FK_Account_Account_ParentId",Assert.Single(account.ForeignKeys).Name);
            var ordered=Assert.Single(tables,item=>item.Name=="Ordered");
            Assert.Equal((byte)2,ordered.PrimaryKey!.IndexType);
            Assert.True(Assert.Single(ordered.PrimaryKey.Columns).IsDescending);
            var cascade=Assert.Single(ordered.ForeignKeys);
            Assert.Equal("CASCADE",cascade.DeleteAction);
            Assert.Equal(("Item-Id","Id"),Assert.Single(cascade.Columns));
            var previewErrors=new List<string>();
            var plan=SqlServerDatabaseExporter.Prepare(catalog,new("","test"),type,previewErrors:previewErrors);
            Assert.Contains(plan.Objects,item=>item.Definition.Name=="ItemIds");
            Assert.Contains("dbo.Status",Assert.Single(previewErrors),StringComparison.Ordinal);
            var restoredProcedure=Assert.Single(plan.Objects,item=>item.Definition.Name=="Notify");
            Assert.Contains("PROCEDURE [dbo].[Notify]",restoredProcedure.Definition.Definition,StringComparison.Ordinal);
            Assert.Contains("PRINT ",restoredProcedure.Definition.Definition,StringComparison.Ordinal);
            Assert.Contains("'done'",restoredProcedure.Definition.Definition,StringComparison.Ordinal);
            var scalar=Assert.Single(plan.Objects,item=>item.Definition.Name=="Seven");
            Assert.Contains("(@source int) RETURNS int",scalar.Definition.Definition);
        }finally{context.Unload();}
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedTableReadingScalarRestoresAfterItsTable(){
        var column=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var table=new TableCatalog("Items",[column],new("PK_Items",[new("Id",false)]));
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(new("ScalarDependency",[new("dbo",[table])])));
        var original=Assert.Single(generated.Files);
        const string function="""
            namespace ScalarDependency {
                public sealed partial class DatabaseContainer {
                    internal static readonly global::Seamless.Database.SqlRoutineSignature[] RoutineRules=[
                        new("dbo","Price",[new(global::Seamless.Database.SqlColumnStorage.Numeric){Precision=19,Scale=3}],["@amount"]){
                            ReturnValue=new(global::Seamless.Database.SqlColumnStorage.Decimal){Precision=18,Scale=2}
                        }
                    ];
                }
            }
            namespace ScalarDependency.Functions {
                internal static class Lookups {
                    extension(global::ScalarDependency.dbo.IReader q){
                        public int? LookupItem(int id)=>global::Seamless.Database.SqlServer.Functions.SqlSubquery.Scalar<int?>(
                            global::System.Linq.Enumerable.Select(global::System.Linq.Enumerable.Where(q.Items,row=>row.Id==id),row=>(int?)row.Id));
                        public decimal? Price(decimal? amount)=>amount;
                        public global::System.DateOnly? PricingDay(global::System.DateOnly? day)=>day;
                        public int? LookupWithAssignments(int id){
                            int? first=null;
                            int? second=6;
                            foreach(var row in global::System.Linq.Enumerable.Select(global::System.Linq.Enumerable.Where(q.Items,row=>row.Id==id),row=>((int?)row.Id,(int?)9))){
                                first=row.Item1;
                                second=row.Item2;
                            }
                            if(first==17){
                                if(second==9){second=30;}
                                first=21;
                            }
                            return second;
                        }
                    }
                }
            }
            """;
        generated=generated with{Files=[original with{Content=original.Content+"\n"+function}]};
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){InitialCatalog="master",Pooling=false};
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_ScalarDependency_"+Guid.NewGuid().ToString("N");
        var scripted=target+"_script";
        var work=Path.Combine(Path.GetTempPath(),target);
        Directory.CreateDirectory(work);
        var file=Path.Combine(work,"restore.sql");
        var context=new AssemblyLoadContext(nameof(PublishedTableReadingScalarRestoresAfterItsTable),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[GeneratedDatabaseLoader.Options(
                work,generated.Tables,new Dictionary<string,DatabaseTableStorageOptions>(StringComparer.Ordinal))])!;
            using(var snapshot=database.BeginUnpublishedSnapshot()){snapshot.Complete();}
            var catalog=SeamlessCatalogReader.Read(type);
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,catalog,file);
            var sql=await File.ReadAllTextAsync(file);
            var tablePosition=sql.IndexOf("CREATE TABLE [dbo].[Items]",StringComparison.Ordinal);
            var functionPosition=sql.IndexOf("CREATE FUNCTION [dbo].[LookupItem]",StringComparison.Ordinal);
            Assert.True(tablePosition>=0&&functionPosition>tablePosition,sql);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,scripted,directory,file);
            await SqlServerDatabaseExporter.ExportAsync(database,catalog,new(settings.ConnectionString,target){DataDirectory=directory});
            foreach(var name in new[]{target,scripted}){
                await global::Seamless.Tests.SqlServerTestStorage.VerifyFilesAsync(master,name,directory);
                settings.InitialCatalog=name;
                await using var restored=new SqlConnection(settings.ConnectionString);
                await restored.OpenAsync();
                using var command=new SqlCommand("INSERT dbo.Items VALUES(17); SELECT dbo.LookupItem(17);",restored);
                Assert.Equal(17,await command.ExecuteScalarAsync());
                command.CommandText="SELECT dbo.LookupItem(18);";
                Assert.Equal(DBNull.Value,await command.ExecuteScalarAsync());
                command.CommandText="SELECT dbo.Price(12.345);";
                Assert.Equal(12.35m,await command.ExecuteScalarAsync());
                command.CommandText="SELECT dbo.Price(NULL);";
                Assert.Equal(DBNull.Value,await command.ExecuteScalarAsync());
                command.CommandText="SELECT dbo.PricingDay(CONVERT(date,'20240229',112));";
                Assert.Equal(new DateTime(2024,2,29),await command.ExecuteScalarAsync());
                command.CommandText="SELECT dbo.PricingDay(CONVERT(date,'00010101',112));";
                Assert.Equal(DateTime.MinValue,await command.ExecuteScalarAsync());
                command.CommandText="SELECT dbo.PricingDay(NULL);";
                Assert.Equal(DBNull.Value,await command.ExecuteScalarAsync());
                command.CommandText="SELECT COUNT(*) FROM sys.parameters WHERE object_id=OBJECT_ID(N'dbo.PricingDay') AND TYPE_NAME(user_type_id)='date';";
                Assert.Equal(2,await command.ExecuteScalarAsync());
                command.CommandText="SELECT dbo.LookupWithAssignments(17);";
                Assert.Equal(30,await command.ExecuteScalarAsync());
                command.CommandText="SELECT dbo.LookupWithAssignments(18);";
                Assert.Equal(6,await command.ExecuteScalarAsync());
                command.CommandText="""
                    SELECT TYPE_NAME(user_type_id),precision,scale
                    FROM sys.parameters WHERE object_id=OBJECT_ID(N'dbo.Price') ORDER BY parameter_id
                    """;
                await using var signature=await command.ExecuteReaderAsync();
                Assert.True(await signature.ReadAsync());
                Assert.Equal(("decimal",(byte)18,(byte)2),(signature.GetString(0),signature.GetByte(1),signature.GetByte(2)));
                Assert.True(await signature.ReadAsync());
                Assert.Equal(("numeric",(byte)19,(byte)3),(signature.GetString(0),signature.GetByte(1),signature.GetByte(2)));
                Assert.False(await signature.ReadAsync());
            }
        }finally{
            context.Unload();
            try{await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);}
            finally{await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,scripted,directory);}
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task WideWorldImportersPriceRestoresWithSqlServerOwner(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var sourceConnectionString=settings.ConnectionString;
        var original=await new SqlServerCatalogReader(sourceConnectionString).ReadForTransferAsync();
        var routine=Assert.Single(original.Schemas.Single(static schema=>schema.Name=="Website").Routines,
            static routine=>routine.Name=="CalculateCustomerPrice");
        Assert.Contains("WITH EXECUTE AS OWNER",routine.Definition,StringComparison.Ordinal);
        Assert.Equal("dbo",routine.OwnerName);
        var fixture=new DatabaseCatalog("PriceBodyRoundTrip",[
            new("Sales",[
                Project("Sales","Customers","CustomerID","BuyingGroupID","CustomerCategoryID"),
                Project("Sales","SpecialDeals","SpecialDealID","StockItemID","CustomerID","BuyingGroupID","CustomerCategoryID","StockGroupID",
                    "UnitPrice","DiscountAmount","DiscountPercentage","StartDate","EndDate")
            ]),
            new("Warehouse",[
                Project("Warehouse","StockItems","StockItemID","UnitPrice"),
                Project("Warehouse","StockItemStockGroups","StockItemStockGroupID","StockItemID","StockGroupID")
            ]),
            new("Website",[],routines:[routine])
        ],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        var binding=Assert.Single(generated.Routines);
        Assert.False(binding.IsStub,binding.CompilationDiagnostic);
        Assert.Contains(generated.Compatibility,static issue=>issue.Code=="ROUTINE_EXECUTE_AS_OWNER");
        var target="Seamless_PriceBody_"+Guid.NewGuid().ToString("N");
        var work=Path.Combine(Path.GetTempPath(),target);
        var file=Path.Combine(work,"restore.sql");
        var context=new AssemblyLoadContext(nameof(WideWorldImportersPriceRestoresWithSqlServerOwner),isCollectible:true);

        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var guarded=assembly.GetType(binding.DeclaringTypeName,true)!.GetMethod(binding.MethodName)!;
            var failure=Assert.Throws<global::System.Reflection.TargetInvocationException>(()=>guarded.Invoke(null,[null,1,1,new DateOnly(2016,2,29)]));
            Assert.Contains("EXECUTE AS OWNER",failure.InnerException!.Message,StringComparison.Ordinal);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[GeneratedDatabaseLoader.Options(
                work,generated.Tables,new Dictionary<string,DatabaseTableStorageOptions>(StringComparer.Ordinal))])!;
            using(var source=new SqlServerImportSource(sourceConnectionString,generated.Tables)){
                _=GeneratedDatabaseLoader.Load(database,generated.Tables,source);
            }
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            using var access=new SqlCommand("""
                CREATE USER [PriceFixtureReader] WITHOUT LOGIN;
                CREATE USER [PriceFixtureDataOwner] WITHOUT LOGIN;
                ALTER AUTHORIZATION ON OBJECT::Sales.Customers TO [PriceFixtureDataOwner];
                GRANT EXECUTE ON OBJECT::Website.CalculateCustomerPrice TO [PriceFixtureReader];
                DENY SELECT ON OBJECT::Sales.Customers TO [PriceFixtureReader];
                SELECT COUNT(*) FROM sys.objects o JOIN sys.sql_modules m ON m.object_id=o.object_id
                WHERE o.object_id=OBJECT_ID(N'Website.CalculateCustomerPrice') AND m.execute_as_principal_id=-2
                    AND USER_NAME(o.principal_id)=N'dbo';
                """,restored);
            Assert.Equal(1,await access.ExecuteScalarAsync());
            access.CommandText="EXECUTE AS USER=N'PriceFixtureReader';";
            await access.ExecuteNonQueryAsync();
            access.CommandText="SELECT TOP (1) CustomerID FROM Sales.Customers;";
            Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>access.ExecuteScalarAsync())).Number);
            await using var originalConnection=new SqlConnection(sourceConnectionString);
            await originalConnection.OpenAsync();
            const string sql="SELECT Website.CalculateCustomerPrice(@customer,@stock,@day);";
            using var originalPrice=new SqlCommand(sql,originalConnection);
            using var restoredPrice=new SqlCommand(sql,restored);
            foreach(var command in new[]{originalPrice,restoredPrice}){
                command.Parameters.Add("@customer",SqlDbType.Int);
                command.Parameters.Add("@stock",SqlDbType.Int);
                command.Parameters.Add("@day",SqlDbType.Date);
            }
            foreach(var (customer,stock,day) in new (int,int,DateTime?)[]{
                (1,1,new(2013,1,1)),(1,1,new(2016,2,29)),(1,1,null),(-1,1,new(2016,5,31)),(1,-1,new(2016,5,31))
            }){
                foreach(var command in new[]{originalPrice,restoredPrice}){
                    command.Parameters["@customer"].Value=customer;
                    command.Parameters["@stock"].Value=stock;
                    command.Parameters["@day"].Value=(object?)day??DBNull.Value;
                }
                Assert.Equal(await originalPrice.ExecuteScalarAsync(),await restoredPrice.ExecuteScalarAsync());
            }
            access.CommandText="REVERT;";
            await access.ExecuteNonQueryAsync();
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        TableCatalog Project(string schema,string name,params string[] columns){
            var table=original.Schemas.Single(item=>item.Name==schema).Tables.Single(item=>item.Name==name);
            var projected=columns.Select((column,index)=>table.Columns.Single(item=>item.Name==column) with{
                Ordinal=index,IsIdentity=false,DefaultDefinition=null,ComputedDefinition=null
            }).ToArray();
            return new TableCatalog(name,projected,table.PrimaryKey);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task WideWorldImportersDwPartitioningRestoresFilegroupAndFactIndexes(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImportersDW",Pooling=false,ApplicationIntent=ApplicationIntent.ReadOnly,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var routine=original.Schemas.Single(static schema=>schema.Name=="Application").Routines
            .Single(static item=>item.Name=="Configuration_ApplyPartitionedColumnstoreIndexing");
        var fixture=new DatabaseCatalog("PartitionedColumnstoreRoundTrip",[
            new("Application",[],routines:[routine]),
            new("Dimension",original.Schemas.Single(static schema=>schema.Name=="Dimension").Tables),
            new("Fact",original.Schemas.Single(static schema=>schema.Name=="Fact").Tables)
        ],original.DefaultCollation){ImportedSqlSequences=original.ImportedSqlSequences};
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        var binding=Assert.Single(generated.Routines);
        Assert.False(binding.IsStub,binding.CompilationDiagnostic);
        var target="Seamless_PartitionedColumnstore_"+Guid.NewGuid().ToString("N");
        var work=Path.Combine(Path.GetTempPath(),target);
        var file=Path.Combine(work,"restore.sql");
        var context=new AssemblyLoadContext(nameof(WideWorldImportersDwPartitioningRestoresFilegroupAndFactIndexes),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var extraFile=Path.Combine(directory,target+"_userdata.ndf");
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[GeneratedDatabaseLoader.Options(
                work,generated.Tables,new Dictionary<string,DatabaseTableStorageOptions>(StringComparer.Ordinal))])!;
            using(var snapshot=database.BeginUnpublishedSnapshot()){snapshot.Complete();}
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            using(var group=new SqlCommand($"ALTER DATABASE [{target}] ADD FILEGROUP [USERDATA];",master)){_=await group.ExecuteNonQueryAsync();}
            var escaped=extraFile.Replace("'","''",StringComparison.Ordinal);
            using(var physical=new SqlCommand($"ALTER DATABASE [{target}] ADD FILE (NAME=N'{target}_userdata',FILENAME=N'{escaped}',SIZE=8MB,FILEGROWTH=8MB) TO FILEGROUP [USERDATA];",master)){
                _=await physical.ExecuteNonQueryAsync();
            }
            await global::Seamless.Tests.SqlServerTestStorage.VerifyFilesAsync(master,target,directory);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            using var supports=new SqlCommand("SELECT CONVERT(int,SERVERPROPERTY(N'IsXTPSupported'));",restored);
            if(await supports.ExecuteScalarAsync() is not 1){output.WriteLine("列ストアを作る分岐は環境の機能判定により未実行。");return;}
            using var verify=new SqlCommand("""
                DECLARE @purchase bigint=(SELECT MIN([Purchase Key]) FROM WideWorldImportersDW.Fact.Purchase);
                INSERT Dimension.[Date] SELECT original.* FROM WideWorldImportersDW.Dimension.[Date] original
                    JOIN WideWorldImportersDW.Fact.Purchase sale ON sale.[Date Key]=original.[Date] WHERE sale.[Purchase Key]=@purchase;
                INSERT Dimension.Supplier SELECT original.* FROM WideWorldImportersDW.Dimension.Supplier original
                    JOIN WideWorldImportersDW.Fact.Purchase sale ON sale.[Supplier Key]=original.[Supplier Key] WHERE sale.[Purchase Key]=@purchase;
                INSERT Dimension.[Stock Item] SELECT original.* FROM WideWorldImportersDW.Dimension.[Stock Item] original
                    JOIN WideWorldImportersDW.Fact.Purchase sale ON sale.[Stock Item Key]=original.[Stock Item Key] WHERE sale.[Purchase Key]=@purchase;
                SET IDENTITY_INSERT Fact.Purchase ON;
                INSERT Fact.Purchase ([Purchase Key],[Date Key],[Supplier Key],[Stock Item Key],[WWI Purchase Order ID],
                    [Ordered Outers],[Ordered Quantity],[Received Outers],Package,[Is Order Finalized],[Lineage Key])
                    SELECT * FROM WideWorldImportersDW.Fact.Purchase WHERE [Purchase Key]=@purchase;
                SET IDENTITY_INSERT Fact.Purchase OFF;
                EXEC [Application].Configuration_ApplyPartitionedColumnstoreIndexing;
                EXEC [Application].Configuration_ApplyPartitionedColumnstoreIndexing;
                IF (SELECT COUNT(*) FROM sys.indexes i JOIN sys.tables t ON t.object_id=i.object_id
                    WHERE t.schema_id=SCHEMA_ID(N'Fact') AND i.type=5)<>6
                    OR (SELECT COUNT(*) FROM sys.indexes i JOIN sys.partition_schemes s ON s.data_space_id=i.data_space_id
                        WHERE OBJECT_SCHEMA_NAME(i.object_id)=N'Fact' AND i.type=5 AND s.name=N'PS_Date')<>5
                    OR (SELECT COUNT(*) FROM sys.partition_range_values v JOIN sys.partition_functions f ON v.function_id=f.function_id
                        WHERE f.name=N'PF_Date' AND f.boundary_value_on_right=1)<>6
                    OR NOT EXISTS(SELECT 1 FROM sys.partition_schemes s JOIN sys.destination_data_spaces d ON d.partition_scheme_id=s.data_space_id
                        JOIN sys.filegroups g ON d.data_space_id=g.data_space_id WHERE s.name=N'PS_Date' AND g.name=N'USERDATA')
                    OR (SELECT COUNT(*) FROM sys.indexes i JOIN sys.index_columns c ON c.object_id=i.object_id AND c.index_id=i.index_id
                        WHERE i.object_id=OBJECT_ID(N'Fact.Purchase') AND i.is_primary_key=1 AND i.type=2 AND c.key_ordinal>0)<>2
                    OR (SELECT COUNT(*) FROM Fact.Purchase)<>1 OR EXISTS(
                        SELECT * FROM WideWorldImportersDW.Fact.Purchase WHERE [Purchase Key]=@purchase EXCEPT SELECT * FROM Fact.Purchase)
                    OR @@TRANCOUNT<>0 THROW 51000,N'Invalid partition or altered row',1;
                """,restored);
            _=await verify.ExecuteNonQueryAsync();
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
            using var exists=new SqlCommand("SELECT CONVERT(int,file_exists) FROM sys.dm_os_file_exists(@file);",master);
            exists.Parameters.AddWithValue("@file",extraFile);
            Assert.Equal(0,await exists.ExecuteScalarAsync());
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedContactFunctionRestoresAllResultRoles(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016",Pooling=false,ApplicationIntent=ApplicationIntent.ReadOnly,
        };
        var sourceSettings=settings.ConnectionString;
        var original=await new SqlServerCatalogReader(sourceSettings).ReadForTransferAsync();
        var expected=original.Schemas.Single(static schema=>schema.Name=="dbo").Routines.Single(static function=>function.Name=="ufnGetContactInformation");
        var fixture=new DatabaseCatalog("ContactFunctionRoundTrip",[
            new("dbo",[],[],[expected]),
            new("HumanResources",[Project("HumanResources","Employee","BusinessEntityID","JobTitle")]),
            new("Person",[Project("Person","Person","BusinessEntityID","FirstName","LastName"),
                Project("Person","BusinessEntityContact","BusinessEntityID","PersonID","ContactTypeID"),Project("Person","ContactType","ContactTypeID","Name")]),
            new("Purchasing",[Project("Purchasing","Vendor","BusinessEntityID")]),
            new("Sales",[Project("Sales","Store","BusinessEntityID"),Project("Sales","Customer","CustomerID","PersonID","StoreID")])
        ],original.DefaultCollation);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_ContactFunction_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(PublishedContactFunctionRestoresAllResultRoles),isCollectible:true);
        try{
            var generated=CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator()));
            Assert.All(generated.Files,file=>Assert.DoesNotContain("RoutineRules=",file.Content,StringComparison.Ordinal));
            Assert.Contains(generated.Files,file=>file.Content.Contains("TextWidths.TextBuffer50>? FirstName",StringComparison.Ordinal));
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            var restored=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
            var actual=restored.Schemas.Single(static schema=>schema.Name=="dbo").Routines.Single(static function=>function.Name=="ufnGetContactInformation");
            Assert.Equal(expected.Parameters.Select(ParameterShape),actual.Parameters.Select(ParameterShape));
            Assert.Equal(expected.ResultColumns.Select(ColumnShape),actual.ResultColumns.Select(ColumnShape));
            await using var from=new SqlConnection(sourceSettings);
            await using var to=new SqlConnection(settings.ConnectionString);
            await from.OpenAsync();
            await to.OpenAsync();
            using var seed=new SqlCommand("""
                DECLARE @people TABLE (Id int);
                INSERT @people SELECT TOP (1) BusinessEntityID FROM AdventureWorks2016.HumanResources.Employee ORDER BY BusinessEntityID;
                INSERT @people SELECT TOP (1) bc.PersonID FROM AdventureWorks2016.Person.BusinessEntityContact bc
                    INNER JOIN AdventureWorks2016.Purchasing.Vendor v ON v.BusinessEntityID=bc.BusinessEntityID ORDER BY bc.PersonID;
                INSERT @people SELECT TOP (1) bc.PersonID FROM AdventureWorks2016.Person.BusinessEntityContact bc
                    INNER JOIN AdventureWorks2016.Sales.Store s ON s.BusinessEntityID=bc.BusinessEntityID ORDER BY bc.PersonID;
                INSERT @people SELECT TOP (1) PersonID FROM AdventureWorks2016.Sales.Customer WHERE StoreID IS NULL AND PersonID IS NOT NULL ORDER BY PersonID;
                INSERT HumanResources.Employee (BusinessEntityID,JobTitle) SELECT BusinessEntityID,JobTitle
                    FROM AdventureWorks2016.HumanResources.Employee WHERE BusinessEntityID IN (SELECT Id FROM @people);
                INSERT Person.Person (BusinessEntityID,FirstName,LastName) SELECT BusinessEntityID,FirstName,LastName
                    FROM AdventureWorks2016.Person.Person WHERE BusinessEntityID IN (SELECT Id FROM @people);
                INSERT Person.BusinessEntityContact (BusinessEntityID,PersonID,ContactTypeID) SELECT BusinessEntityID,PersonID,ContactTypeID
                    FROM AdventureWorks2016.Person.BusinessEntityContact WHERE PersonID IN (SELECT Id FROM @people);
                INSERT Person.ContactType (ContactTypeID,Name) SELECT ContactTypeID,Name
                    FROM AdventureWorks2016.Person.ContactType;
                INSERT Purchasing.Vendor (BusinessEntityID) SELECT BusinessEntityID FROM AdventureWorks2016.Purchasing.Vendor
                    WHERE BusinessEntityID IN (SELECT BusinessEntityID FROM Person.BusinessEntityContact);
                INSERT Sales.Store (BusinessEntityID) SELECT BusinessEntityID FROM AdventureWorks2016.Sales.Store
                    WHERE BusinessEntityID IN (SELECT BusinessEntityID FROM Person.BusinessEntityContact);
                INSERT Sales.Customer (CustomerID,PersonID,StoreID) SELECT CustomerID,PersonID,StoreID
                    FROM AdventureWorks2016.Sales.Customer WHERE PersonID IN (SELECT Id FROM @people);
                SELECT DISTINCT Id FROM @people;
                """,to);
            var ids=new List<int?>{null,-1};
            await using(var rows=await seed.ExecuteReaderAsync()){
                while(await rows.ReadAsync()){ids.Add(rows.GetInt32(0));}
            }
            var roles=new global::System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
            foreach(var id in ids){
                Assert.Equal(await Contacts(from,id),await Contacts(to,id));
            }
            Assert.Equal(new[]{"Consumer","Employee","Store Contact","Vendor Contact"},roles.Order(StringComparer.Ordinal));
            output.WriteLine("4種類の連絡先の役割、NULL、該当なしを原本の行・結果列型と照合。");

            async Task<string[]> Contacts(SqlConnection connection,int? id){
                using var cmd=new SqlCommand("SELECT PersonID,FirstName,LastName,JobTitle,BusinessEntityType FROM dbo.ufnGetContactInformation(@id);",connection);
                cmd.Parameters.Add("@id",SqlDbType.Int).Value=(object?)id??DBNull.Value;
                await using var rows=await cmd.ExecuteReaderAsync();
                var data=new List<string>();
                while(await rows.ReadAsync()){
                    var cells=new object[rows.FieldCount];
                    _=rows.GetValues(cells);
                    roles.Add(rows.GetString(4));
                    data.Add(JsonSerializer.Serialize(cells));
                }
                return data.Order(StringComparer.Ordinal).ToArray();
            }
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        TableCatalog Project(string schema,string table,params string[] names){
            var source=original.Schemas.Single(item=>item.Name==schema).Tables.Single(item=>item.Name==table);
            return new(table,names.Select((column,ordinal)=>source.Columns.Single(item=>item.Name==column) with{
                Ordinal=ordinal,IsIdentity=false,InitialIdentityValue=null,DefaultDefinition=null,DefaultExpression=null,DefaultConstraintName=null
            }).ToArray(),source.PrimaryKey);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedRoleMaintenanceKeepsOwnerExecutionAndQuotesNames(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var routines=original.Schemas.Single(static schema=>schema.Name=="Application").Routines
            .Where(static routine=>routine.Name is "CreateRoleIfNonexistent" or "AddRoleMemberIfNonexistent").ToArray();
        Assert.Equal(2,routines.Length);
        var fixture=new DatabaseCatalog("RoleMaintenanceRoundTrip",[new("Application",[],[],routines)],original.DefaultCollation);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_RoleMaintenance_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(PublishedRoleMaintenanceKeepsOwnerExecutionAndQuotesNames),isCollectible:true);
        try{
            var generated=CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator()));
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            await using var connection=new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            var messages=new List<string>();
            connection.InfoMessage+=(_,message)=>messages.Add(message.Message);
            await using(var execute=new SqlCommand("""
                CREATE USER [Member]]Demo] WITHOUT LOGIN;
                CREATE USER [Caller] WITHOUT LOGIN;
                GRANT EXECUTE ON [Application].[CreateRoleIfNonexistent] TO [Caller];
                GRANT EXECUTE ON [Application].[AddRoleMemberIfNonexistent] TO [Caller];
                EXECUTE AS USER = 'Caller';
                EXEC [Application].[CreateRoleIfNonexistent] N'Role]Demo';
                EXEC [Application].[CreateRoleIfNonexistent] N'Role]Demo';
                EXEC [Application].[AddRoleMemberIfNonexistent] N'Role]Demo',N'Member]Demo';
                EXEC [Application].[AddRoleMemberIfNonexistent] N'Role]Demo',N'Member]Demo';
                REVERT;
                SELECT COUNT(*) FROM sys.database_role_members
                WHERE role_principal_id=DATABASE_PRINCIPAL_ID(N'Role]Demo')
                    AND member_principal_id=DATABASE_PRINCIPAL_ID(N'Member]Demo');
                """,connection)){
                Assert.Equal(1,await execute.ExecuteScalarAsync());
            }
            Assert.Equal(new[]{"Role Role]Demo created","User Member]Demo added to role Role]Demo"},messages);
            await using var direct=new SqlCommand("ALTER ROLE [Role]]Demo] ADD MEMBER [Missing];",connection);
            var expected=await Assert.ThrowsAsync<SqlException>(()=>direct.ExecuteNonQueryAsync());
            await using var missing=new SqlCommand("""
                BEGIN TRY
                    EXEC [Application].[AddRoleMemberIfNonexistent] N'Role]Demo',N'Missing';
                END TRY
                BEGIN CATCH
                    SELECT ERROR_NUMBER();
                END CATCH;
                """,connection);
            Assert.Equal(expected.Number,await missing.ExecuteScalarAsync());
            Assert.Contains("Unable to add user Missing to role Role]Demo",messages);
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedPolicyRemovalKeepsDropOrderAndError(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var routine=original.Schemas.Single(static schema=>schema.Name=="Application").Routines
            .Single(static item=>item.Name=="Configuration_RemoveRowLevelSecurity");
        var fixture=new DatabaseCatalog("PolicyRemovalRoundTrip",[new("Application",[],[],[routine])],original.DefaultCollation);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_PolicyRemoval_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(PublishedPolicyRemovalKeepsDropOrderAndError),isCollectible:true);
        try{
            var generated=CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator()));
            Assert.Contains(generated.Files,static file=>file.Content.Contains("RestorePolicyRemoval((\"",StringComparison.Ordinal));
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            await using var connection=new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            await using(var function=new SqlCommand("""
                CREATE FUNCTION [Application].[DetermineCustomerAccess](@id int)
                RETURNS TABLE WITH SCHEMABINDING AS RETURN SELECT 1 AS allowed WHERE @id=1;
                """,connection)){
                await function.ExecuteNonQueryAsync();
            }
            await using(var tables=new SqlCommand("""
                CREATE TABLE dbo.Probe(Id int NOT NULL);
                CREATE TABLE dbo.Other(Id int NOT NULL);
                """,connection)){
                await tables.ExecuteNonQueryAsync();
            }
            await using(var policies=new SqlCommand("""
                CREATE SECURITY POLICY [Application].[FilterCustomersBySalesTerritoryRole]
                    ADD FILTER PREDICATE [Application].[DetermineCustomerAccess](Id) ON dbo.Probe WITH (STATE = ON);
                CREATE SECURITY POLICY [Application].[OtherPolicy]
                    ADD FILTER PREDICATE [Application].[DetermineCustomerAccess](Id) ON dbo.Other WITH (STATE = ON);
                """,connection)){
                await policies.ExecuteNonQueryAsync();
            }
            await using(var blocked=new SqlCommand("""
                BEGIN TRY
                    EXEC [Application].[Configuration_RemoveRowLevelSecurity];
                END TRY
                BEGIN CATCH
                    SELECT ERROR_NUMBER();
                END CATCH;
                """,connection)){
                Assert.Equal(51000,await blocked.ExecuteScalarAsync());
            }
            await using(var retry=new SqlCommand("""
                IF EXISTS(SELECT 1 FROM sys.security_policies WHERE name=N'FilterCustomersBySalesTerritoryRole')
                    THROW 51002,N'The original policy was not dropped first.',1;
                DROP SECURITY POLICY [Application].[OtherPolicy];
                EXEC [Application].[Configuration_RemoveRowLevelSecurity];
                EXEC [Application].[Configuration_RemoveRowLevelSecurity];
                SELECT OBJECT_ID(N'Application.DetermineCustomerAccess');
                """,connection)){
                Assert.Equal(DBNull.Value,await retry.ExecuteScalarAsync());
            }
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedTemporalReactivationRestoresAllPeriodsAndHistoryTables(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var routine=original.Schemas.Single(static schema=>schema.Name=="DataLoadSimulation").Routines
            .Single(static item=>item.Name=="ReactivateTemporalTablesAfterDataLoad");
        using var source=new StringReader(routine.Definition!);
        var parser=new global::Microsoft.SqlServer.TransactSql.ScriptDom.TSql180Parser(true);
        var script=Assert.IsType<global::Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript>(parser.Parse(source,out var errors));
        Assert.Empty(errors);
        var procedure=Assert.IsAssignableFrom<global::Microsoft.SqlServer.TransactSql.ScriptDom.ProcedureStatementBody>(
            Assert.Single(Assert.Single(script.Batches).Statements));
        var block=Assert.IsType<global::Microsoft.SqlServer.TransactSql.ScriptDom.BeginEndBlockStatement>(Assert.Single(procedure.StatementList.Statements));
        var program=Assert.IsType<SqlServerTemporalReactivation>(SqlServerTemporalReactivation.Read(routine,procedure,block.StatementList.Statements));
        Assert.Equal(17,program.Tables.Length);
        var fixture=new DatabaseCatalog("TemporalReactivationRoundTrip",[new("DataLoadSimulation",[],[],[routine])],original.DefaultCollation);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_TemporalReactivation_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(PublishedTemporalReactivationRestoresAllPeriodsAndHistoryTables),isCollectible:true);
        try{
            var generated=CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator()));
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            await using var connection=new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            foreach(var schema in program.Tables.SelectMany(static table=>new[]{table.Schema,table.HistorySchema,table.TriggerSchema})
                .Append(program.PolicyProcedureSchema).Distinct(StringComparer.Ordinal)){
                await Execute($"CREATE SCHEMA {SqlServerSchemaScript.Quote(schema)};");
            }
            await Execute("CREATE TABLE dbo.PolicyCalls(Id int NOT NULL);");
            await Execute($"CREATE PROCEDURE {Name(program.PolicyProcedureSchema,program.PolicyProcedure)} AS INSERT dbo.PolicyCalls VALUES (1);");
            foreach(var item in program.Tables){
                var current=Name(item.Schema,item.Name);
                var history=Name(item.HistorySchema,item.History);
                var start=SqlServerSchemaScript.Quote(item.StartColumn);
                var end=SqlServerSchemaScript.Quote(item.EndColumn);
                await Execute($"CREATE TABLE {current}(Id int NOT NULL PRIMARY KEY,{start} datetime2 GENERATED ALWAYS AS ROW START NOT NULL,"
                    +$"{end} datetime2 GENERATED ALWAYS AS ROW END NOT NULL,PERIOD FOR SYSTEM_TIME({start},{end}))"
                    +$"WITH(SYSTEM_VERSIONING=ON(HISTORY_TABLE={history}));");
                await Execute($"ALTER TABLE {current} SET(SYSTEM_VERSIONING=OFF); ALTER TABLE {current} DROP PERIOD FOR SYSTEM_TIME;");
                await Execute($"CREATE TRIGGER {Name(item.TriggerSchema,item.Trigger)} ON {current} AFTER UPDATE AS RETURN;");
            }
            await Execute("EXEC [DataLoadSimulation].[ReactivateTemporalTablesAfterDataLoad];");
            foreach(var item in program.Tables){
                await using var verify=new SqlCommand("""
                    SELECT COUNT(*) FROM sys.tables AS t
                    INNER JOIN sys.periods AS p ON p.object_id=t.object_id
                    WHERE t.object_id=OBJECT_ID(@target) AND t.temporal_type=2 AND t.history_table_id=OBJECT_ID(@history)
                      AND COL_NAME(t.object_id,p.start_column_id)=@start AND COL_NAME(t.object_id,p.end_column_id)=@end
                      AND OBJECT_ID(@trigger) IS NULL;
                    """,connection);
                verify.Parameters.AddWithValue("@target",Name(item.Schema,item.Name));
                verify.Parameters.AddWithValue("@history",Name(item.HistorySchema,item.History));
                verify.Parameters.AddWithValue("@start",item.StartColumn);
                verify.Parameters.AddWithValue("@end",item.EndColumn);
                verify.Parameters.AddWithValue("@trigger",Name(item.TriggerSchema,item.Trigger));
                Assert.Equal(1,await verify.ExecuteScalarAsync());
            }
            await using var calls=new SqlCommand("SELECT COUNT(*) FROM dbo.PolicyCalls;",connection);
            Assert.Equal(1,await calls.ExecuteScalarAsync());

            async Task Execute(string sql){
                await using var command=new SqlCommand(sql,connection);
                await command.ExecuteNonQueryAsync();
            }
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        static string Name(string schema,string item)=>SqlServerSchemaScript.Quote(schema)+"."+SqlServerSchemaScript.Quote(item);
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedWebsiteLogonChecksPersonAndPasswordBeforeWriting(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var routines=original.Schemas.Single(static schema=>schema.Name=="Website").Routines
            .Where(static item=>item.Name is "ActivateWebsiteLogon" or "ChangePassword").ToArray();
        Assert.Equal(2,routines.Length);
        var people=original.Schemas.Single(static schema=>schema.Name=="Application").Tables.Single(static table=>table.Name=="People");
        var columns=people.Columns.Where(static column=>column.Name is
            "PersonID" or "FullName" or "IsPermittedToLogon" or "LogonName" or "HashedPassword" or "UserPreferences")
            .Select((column,index)=>column with{Ordinal=index,DefaultDefinition=null,DefaultExpression=null,DefaultConstraintName=null,IsIdentity=false}).ToArray();
        var fixture=new DatabaseCatalog("WebsiteLogonRoundTrip",
            [new("Application",[new TableCatalog("People",columns,people.PrimaryKey)]),new("Website",[],[],routines)],original.DefaultCollation);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_WebsiteLogon_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(PublishedWebsiteLogonChecksPersonAndPasswordBeforeWriting),isCollectible:true);
        try{
            var generated=CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator()));
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            await using var connection=new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            await using(var execute=new SqlCommand("""
                INSERT Application.People (PersonID,FullName,IsPermittedToLogon,HashedPassword,UserPreferences)
                VALUES (1,N'Template',0,HASHBYTES(N'SHA2_256',N'initialTemplate'),N'{"Template":1}'),
                       (2,N'確認用',0,NULL,NULL);
                CREATE USER [Caller] WITHOUT LOGIN;
                GRANT EXECUTE ON [Website].[ActivateWebsiteLogon] TO [Caller];
                GRANT EXECUTE ON [Website].[ChangePassword] TO [Caller];
                EXECUTE AS USER = 'Caller';
                EXEC Website.ActivateWebsiteLogon 2,N'test_account',N'initial';
                EXEC Website.ChangePassword 2,N'initial',N'更新';
                REVERT;
                """,connection)){
                await execute.ExecuteNonQueryAsync();
            }
            await AssertRefused("EXEC Website.ActivateWebsiteLogon 2,N'other',N'wrong';","Invalid PersonID");
            await AssertRefused("EXEC Website.ChangePassword 2,N'wrong',N'other';","Invalid Password Change");
            await AssertRefused("EXEC Website.ChangePassword 1,N'initial',N'other';","Invalid Password Change");
            await using var persisted=new SqlCommand("""
                SELECT COUNT(*) FROM Application.People
                WHERE (PersonID=1 AND IsPermittedToLogon=0 AND HashedPassword=HASHBYTES(N'SHA2_256',N'initialTemplate'))
                   OR (PersonID=2 AND IsPermittedToLogon=1 AND LogonName=N'test_account'
                       AND HashedPassword=HASHBYTES(N'SHA2_256',N'更新確認用') AND UserPreferences=N'{"Template":1}');
                """,connection);
            Assert.Equal(2,await persisted.ExecuteScalarAsync());

            async Task AssertRefused(string sql,string message){
                await using var command=new SqlCommand(sql,connection);
                var error=await Assert.ThrowsAsync<SqlException>(()=>command.ExecuteNonQueryAsync());
                Assert.Equal(51000,error.Number);
                Assert.Contains(message,error.Message,StringComparison.Ordinal);
            }
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedWebsiteSearchPreservesJsonAndTopArguments(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var sourceSettings=settings.ConnectionString;
        var original=await new SqlServerCatalogReader(sourceSettings).ReadForTransferAsync();
        var routines=original.Schemas.Single(static schema=>schema.Name=="Website").Routines
            .Where(static item=>SqlServerTransactionalProcedure.IsJsonSearch(item.SchemaName,item.Name)).ToArray();
        Assert.Equal(5,routines.Length);
        var fixture=new DatabaseCatalog("WebsiteSearchRoundTrip",[
            new("Warehouse",[Project("Warehouse","StockItems","StockItemID","StockItemName","SearchDetails","Tags")]),
            new("Application",[Project("Application","Cities","CityID","CityName"),
                Project("Application","People","PersonID","FullName","PreferredName","IsSalesperson","IsEmployee","SearchName")]),
            new("Sales",[Project("Sales","Customers","CustomerID","CustomerName","DeliveryCityID","PhoneNumber","FaxNumber","PrimaryContactPersonID")]),
            new("Purchasing",[Project("Purchasing","Suppliers","SupplierID","SupplierName","DeliveryCityID","PhoneNumber","FaxNumber",
                "PrimaryContactPersonID","AlternateContactPersonID")]),
            new("Website",[],[],routines)
        ],original.DefaultCollation);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_StockSearch_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(PublishedWebsiteSearchPreservesJsonAndTopArguments),isCollectible:true);
        try{
            var generated=CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator()));
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            await using var sourceConnection=new SqlConnection(sourceSettings);
            await using var targetConnection=new SqlConnection(settings.ConnectionString);
            await sourceConnection.OpenAsync();
            await targetConnection.OpenAsync();
            foreach(var schema in fixture.Schemas){
                foreach(var table in schema.Tables){
                    var name=SqlServerSchemaScript.Quote(schema.Name)+"."+SqlServerSchemaScript.Quote(table.Name);
                    var columnNames=string.Join(",",table.Columns.Select(static column=>SqlServerSchemaScript.Quote(column.Name)));
                    await using var seed=new SqlCommand(
                        $"INSERT {name} ({columnNames}) SELECT {columnNames} FROM [WideWorldImporters].{name};",targetConnection);
                    Assert.True(await seed.ExecuteNonQueryAsync()>0);
                }
            }
            foreach(var routine in routines){
                var root=routine.Name.StartsWith("SearchForStockItems",StringComparison.Ordinal)?"StockItems":routine.Name["SearchFor".Length..];
                var projected=await Result(sourceConnection,routine.Name,"%",2);
                Assert.Contains("\""+root+"\"",projected.Json,StringComparison.Ordinal);
                foreach(var (search,count) in new (string?,int)[]{("%",2),("usb",2),(null,2),("seamless unlikely placeholder",2),("%",0),("%",500)}){
                    Assert.Equal(await Result(sourceConnection,routine.Name,search,count),await Result(targetConnection,routine.Name,search,count));
                }
                var invalid=await Assert.ThrowsAsync<SqlException>(()=>Result(sourceConnection,routine.Name,"usb",-1));
                var restored=await Assert.ThrowsAsync<SqlException>(()=>Result(targetConnection,routine.Name,"usb",-1));
                Assert.Equal((invalid.Number,invalid.LineNumber),(restored.Number,restored.LineNumber));
            }
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        TableCatalog Project(string schema,string table,params string[] fields){
            var item=original.Schemas.Single(value=>value.Name==schema).Tables.Single(value=>value.Name==table);
            var columns=item.Columns.Where(column=>fields.Contains(column.Name,StringComparer.Ordinal))
                .Select((column,index)=>column with{Ordinal=index,DefaultDefinition=null,DefaultExpression=null,DefaultConstraintName=null,
                    ComputedDefinition=null,ComputedExpression=null,IsComputedPersisted=false,IsIdentity=false}).ToArray();
            Assert.Equal(fields.Length,columns.Length);
            return new TableCatalog(table,columns,item.PrimaryKey);
        }

        static async Task<(string Name,string Type,string Json)> Result(SqlConnection connection,string routine,string? search,int count){
            await using var command=new SqlCommand("Website."+routine,connection){CommandType=CommandType.StoredProcedure};
            command.Parameters.Add("@SearchText",SqlDbType.NVarChar,1000).Value=(object?)search??DBNull.Value;
            command.Parameters.Add("@MaximumRowsToReturn",SqlDbType.Int).Value=count;
            await using var reader=await command.ExecuteReaderAsync();
            Assert.Equal(1,reader.FieldCount);
            var json=new StringBuilder();
            while(await reader.ReadAsync()){
                if(!reader.IsDBNull(0)){json.Append(reader.GetString(0));}
            }
            return (reader.GetName(0),reader.GetDataTypeName(0),json.ToString());
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedResumeSearchGeneratesFullTextSqlAndChecksTheTargetFeature(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var routine=original.Schemas.Single(static schema=>schema.Name=="dbo").Routines.Single(static item=>item.Name=="uspSearchCandidateResumes");
        var candidate=original.Schemas.Single(static schema=>schema.Name=="HumanResources").Tables.Single(static item=>item.Name=="JobCandidate");
        var fullText=Assert.IsType<SqlFullTextCatalog>(original.ImportedSqlFullText);
        var index=Assert.Single(fullText.Indexes,static item=>item.Schema=="HumanResources"&&item.Table=="JobCandidate");
        var key=Assert.IsType<PrimaryKeyCatalog>(candidate.PrimaryKey);
        Assert.Equal(key.Name,index.KeyIndex);
        var id=new ColumnCatalog(0,"JobCandidateID",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var resume=new ColumnCatalog(1,"Resume",new(DatabaseTypeKind.Xml,true,SqlTypeName:"xml"),false);
        var fixture=new DatabaseCatalog("ResumeSearchRoundTrip",[
            new("dbo",[],[],[routine]),
            new("HumanResources",[new TableCatalog("JobCandidate",[id,resume],key)])
        ],original.DefaultCollation){
            ImportedSqlFullText=fullText with{Indexes=[index]}
        };
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_ResumeSearch_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(PublishedResumeSearchGeneratesFullTextSqlAndChecksTheTargetFeature),isCollectible:true);
        try{
            var generated=CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator()));
            Assert.DoesNotContain(generated.Files,static file=>file.Content.Contains("CREATE PROCEDURE",StringComparison.OrdinalIgnoreCase));
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var catalog=SeamlessCatalogReader.Read(type);
            var options=new SqlServerExportOptions(settings.ConnectionString,target){DataDirectory=directory};
            var plan=SqlServerDatabaseExporter.Prepare(catalog,options,type);
            var restored=Assert.Single(plan.Objects,static item=>item.Definition.Name=="uspSearchCandidateResumes").Definition.Definition;
            Assert.Contains("EXECUTE AS CALLER",restored,StringComparison.Ordinal);
            Assert.Contains("@useInflectional bit = 0",restored,StringComparison.OrdinalIgnoreCase);
            Assert.Contains("@useThesaurus bit = 0",restored,StringComparison.OrdinalIgnoreCase);
            Assert.Contains("@language int = 0",restored,StringComparison.OrdinalIgnoreCase);
            Assert.Contains("FREETEXTTABLE",restored,StringComparison.Ordinal);
            Assert.Contains("CONTAINSTABLE",restored,StringComparison.Ordinal);
            Assert.NotEmpty(plan.Script.FullTextStatements);
            await using var installed=new SqlCommand("SELECT CONVERT(int,FULLTEXTSERVICEPROPERTY('IsFullTextInstalled'));",master);
            if(await installed.ExecuteScalarAsync() is 1){
                var result=await SqlServerDatabaseExporter.ExportAsync(database,catalog,options);
                Assert.Empty(result.Issues);
            }else{
                var result=await SqlServerDatabaseExporter.ExportAsync(database,catalog,options);
                Assert.Equal("FULLTEXT_SCAN",Assert.Single(result.Issues).Code);
                settings.InitialCatalog=target;
                await using var connection=new SqlConnection(settings.ConnectionString);
                await connection.OpenAsync();
                await using(var seed=new SqlCommand("""
                    SET QUOTED_IDENTIFIER ON;
                    INSERT HumanResources.JobCandidate(JobCandidateID,Resume)
                    VALUES(1,N'<a>MANAGER</a>'),(2,N'<manager>Other</manager>'),(3,NULL),(4,N'<a>office manager</a>');
                    """,connection)){
                    await seed.ExecuteNonQueryAsync();
                }
                await VerifyAdventureWorksResumeScanAsync(connection,[1,4]);
            }
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task ImportedFilteredTriggerKeepsUnknownAndPublishedEdits(){
        var id=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var score=new ColumnCatalog(1,"Score",new(DatabaseTypeKind.Int32,true,SqlTypeName:"int"),false);
        const string sql="""
            CREATE TRIGGER dbo.CopyScores ON dbo.Items AFTER INSERT AS
                INSERT dbo.Audit (Id,Score) SELECT inserted.Id,inserted.Score FROM inserted WHERE inserted.Score<>4;
            """;
        var trigger=new TriggerCatalog("CopyScores",sql,false,false){
            Program=Assert.IsType<SqlServerTriggerProgram>(SqlServerTriggerProgram.Parse("dbo","Items","CopyScores",false,sql))
        };
        var generated=CSharpDatabaseGenerator.Generate(new("FilteredRules",[
            new("dbo",[new TableCatalog("Items",[id,score],new("PK_Items",[new("Id",false)]),triggers:[trigger]),
                new TableCatalog("Audit",[id,score],new("PK_Audit",[new("Id",false)]))])
        ],"SQL_Latin1_General_CP1_CI_AS"),new ViewImportOptions(new SqlServerViewTranslator()));
        var rule=Assert.Single(generated.Files,static file=>file.RelativePath=="TableRules/dbo/Items.cs");
        Assert.Contains("row.Score,4",rule.Content,StringComparison.Ordinal);
        const string probe="""
            public static class Probe {
                public static int[] Run(){
                    using var db=new FilteredRules.DatabaseContainer(global::Seamless.Database.DatabaseContainerOptions.InMemory);
                    db.dbo.Items.InsertRange([new(new(1),null),new(new(2),3),new(new(3),4),new(new(4),5)]);
                    var ids=new global::System.Collections.Generic.List<int>();
                    for(var id=1;id<=4;id++)if(db.dbo.Audit.ContainsKey(new(id)))ids.Add(id);
                    return ids.ToArray();
                }
                public static bool RollsBack(){
                    using var db=new FilteredRules.DatabaseContainer(global::Seamless.Database.DatabaseContainerOptions.InMemory);
                    db.dbo.Audit.Insert(new(new(4),99));
                    try{
                        db.dbo.Items.InsertRange([new(new(1),null),new(new(2),7),new(new(4),8)]);
                    }catch(global::Seamless.Database.PrimaryKeyViolationException){
                        return db.dbo.Items.Count==0&&db.dbo.Audit.Count==1&&db.dbo.Audit[new(4)].Score==99;
                    }
                    return false;
                }
            }
            """;
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="master",Pooling=false
        };
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_FilteredRules_"+Guid.NewGuid().ToString("N");
        var beforeContext=new AssemblyLoadContext("FilteredRulesBefore",isCollectible:true);
        var afterContext=new AssemblyLoadContext("FilteredRulesAfter",isCollectible:true);
        try{
            var before=TranslatedViewImport.Compile(beforeContext,generated with{Files=[..generated.Files,new("Probe.cs",probe)]});
            Assert.Equal(new[]{2,4},Run(before));
            var edited=generated.Files.Select(file=>file==rule
                ?file with{Content=file.Content.Replace("row.Score,4","row.Score,3",StringComparison.Ordinal)}:file);
            var after=TranslatedViewImport.Compile(afterContext,generated with{Files=[..edited,new("Probe.cs",probe)]});
            Assert.Equal(new[]{3,4},Run(after));
            Assert.Equal(true,after.GetType("Probe",true)!.GetMethod("RollsBack")!.Invoke(null,null));
            var type=after.GetType("FilteredRules.DatabaseContainer",true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var exported=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(exported.Issues);
            settings.InitialCatalog=target;
            await using var connection=new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            await using(var write=new SqlCommand("INSERT dbo.Items(Id,Score) VALUES (1,NULL),(2,3),(3,4),(4,5); SELECT STRING_AGG(Id,',') WITHIN GROUP(ORDER BY Id) FROM dbo.Audit;",connection)){
                Assert.Equal("3,4",await write.ExecuteScalarAsync());
            }
            await using(var collision=new SqlCommand("INSERT dbo.Audit(Id,Score) VALUES (7,99); INSERT dbo.Items(Id,Score) VALUES (5,NULL),(6,7),(7,8);",connection)){
                await Assert.ThrowsAsync<SqlException>(()=>collision.ExecuteNonQueryAsync());
            }
            await using var remaining=new SqlCommand("SELECT (SELECT COUNT(*) FROM dbo.Items WHERE Id>4)+(SELECT COUNT(*) FROM dbo.Audit WHERE Id=6);",connection);
            Assert.Equal(0,await remaining.ExecuteScalarAsync());
        }finally{
            beforeContext.Unload();
            afterContext.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        static int[] Run(global::System.Reflection.Assembly assembly)=>
            Assert.IsType<int[]>(assembly.GetType("Probe",true)!.GetMethod("Run")!.Invoke(null,null));
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedColumnstoreMaintenanceKeepsRowsAndIsRepeatable(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var routine=original.Schemas.Single(static schema=>schema.Name=="Application").Routines
            .Single(static item=>item.Name=="Configuration_ApplyColumnstoreIndexing");
        using var source=new StringReader(routine.Definition!);
        var parsed=new global::Microsoft.SqlServer.TransactSql.ScriptDom.TSql170Parser(true).Parse(source,out var errors);
        Assert.Empty(errors);
        var script=Assert.IsType<global::Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript>(parsed);
        var statement=Assert.IsAssignableFrom<global::Microsoft.SqlServer.TransactSql.ScriptDom.ProcedureStatementBody>(
            Assert.Single(Assert.Single(script.Batches).Statements));
        var differences=new List<string>();
        var plan=SqlServerColumnstoreMaintenance.Read(routine,statement,differences.Add);
        Assert.True(plan is not null,string.Join(Environment.NewLine,differences));
        var sales=plan!.Nonclustered.Select(index=>Project(index,null)).ToArray();
        var stock=Project(plan.Clustered,plan.KeyColumns);
        var fixture=new DatabaseCatalog("ColumnstoreMaintenanceRoundTrip",[
            new("Application",[],routines:[routine]),new("Sales",sales),new("Warehouse",[stock])
        ],original.DefaultCollation);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_Columnstore_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(PublishedColumnstoreMaintenanceKeepsRowsAndIsRepeatable),isCollectible:true);
        try{
            var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            using var verify=new SqlCommand("""
                CREATE TABLE dbo.Archive (Id int NOT NULL, ValidFrom datetime2(7) NOT NULL, ValidTo datetime2(7) NOT NULL);
                CREATE CLUSTERED INDEX CX_Archive ON dbo.Archive(ValidTo,ValidFrom) WITH (DATA_COMPRESSION=NONE);
                CREATE TABLE dbo.CurrentRows (
                    Id int NOT NULL PRIMARY KEY,
                    ValidFrom datetime2(7) GENERATED ALWAYS AS ROW START NOT NULL,
                    ValidTo datetime2(7) GENERATED ALWAYS AS ROW END NOT NULL,
                    PERIOD FOR SYSTEM_TIME (ValidFrom,ValidTo)
                ) WITH (SYSTEM_VERSIONING=ON(HISTORY_TABLE=dbo.Archive));
                INSERT Warehouse.StockItemTransactions (StockItemTransactionID) VALUES (17);
                CREATE USER [Caller] WITHOUT LOGIN;
                GRANT EXECUTE ON Application.Configuration_ApplyColumnstoreIndexing TO [Caller];
                EXECUTE AS USER=N'Caller';
                EXEC Application.Configuration_ApplyColumnstoreIndexing;
                EXEC Application.Configuration_ApplyColumnstoreIndexing;
                REVERT;
                IF NOT EXISTS (SELECT 1 FROM sys.partitions WHERE object_id=OBJECT_ID(N'dbo.Archive') AND data_compression_desc=N'PAGE')
                    OR (SELECT COUNT(*) FROM sys.indexes WHERE name IN(N'NCCX_Sales_OrderLines',N'NCCX_Sales_InvoiceLines') AND type=6)<>2
                    OR NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name=N'CCX_Warehouse_StockItemTransactions' AND type=5)
                    OR NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name=N'PK_Warehouse_StockItemTransactions' AND type=2)
                    OR NOT EXISTS(SELECT 1 FROM Warehouse.StockItemTransactions WHERE StockItemTransactionID=17)
                    THROW 51000,N'Columnstore configuration or retained rows differ.',1;
                """,restored);
            _=await verify.ExecuteNonQueryAsync();
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        TableCatalog Project(SqlServerColumnstoreMaintenance.Index index,string[]? keyColumns){
            var originalTable=original.Schemas.Single(schema=>schema.Name==index.Schema).Tables.Single(table=>table.Name==index.Table);
            var keys=keyColumns??originalTable.PrimaryKey!.Columns.Select(static item=>item.Name).ToArray();
            var columns=keys.Concat(index.Columns).Distinct(StringComparer.OrdinalIgnoreCase).Select((name,ordinal)=>
                new ColumnCatalog(ordinal,name,originalTable.Columns.Single(item=>item.Name==name).Type,false)).ToArray();
            return new(index.Table,columns,new(originalTable.PrimaryKey!.Name,keys.Select(static key=>new KeyColumnCatalog(key,false)).ToArray()));
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedTemporalWriteProceduresKeepDefaultsAndDeleteOrder(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016_EXT",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var human=original.Schemas.Single(static schema=>schema.Name=="HumanResources");
        var person=original.Schemas.Single(static schema=>schema.Name=="Person");
        var employee=SelectColumns(human,"Employee_Temporal","BusinessEntityID","LoginID","JobTitle","MaritalStatus","Gender","VacationHours","SickLeaveHours");
        var contact=SelectColumns(person,"Person_Temporal","BusinessEntityID","PersonType","Title","FirstName","MiddleName","LastName","Suffix","EmailPromotion");
        var fixture=new DatabaseCatalog("TemporalWritesRoundTrip",[
            new("HumanResources",[employee],routines:[human.Routines.Single(static item=>item.Name=="sp_UpdateEmployee_Temporal")]),
            new("Person",[contact],routines:person.Routines.Where(static item=>item.Name is "sp_UpdatePerson_Temporal" or "sp_DeletePerson_Temporal").ToArray())
        ],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        var target="Seamless_TemporalWrites_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(PublishedTemporalWriteProceduresKeepDefaultsAndDeleteOrder),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            await using var connection=new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            using var verify=new SqlCommand("""
                ALTER TABLE HumanResources.Employee_Temporal ADD CONSTRAINT FK_Employee_Person
                    FOREIGN KEY (BusinessEntityID) REFERENCES Person.Person_Temporal(BusinessEntityID);
                INSERT Person.Person_Temporal (BusinessEntityID,PersonType,Title,FirstName,MiddleName,LastName,Suffix,EmailPromotion)
                    VALUES (3,N'EM',N'Ms.',N'初音',N'Q',N'山田',N'Jr.',1),(4,N'EM',NULL,N'次郎',NULL,N'山田',NULL,0);
                INSERT HumanResources.Employee_Temporal (BusinessEntityID,LoginID,JobTitle,MaritalStatus,Gender,VacationHours,SickLeaveHours)
                    VALUES (3,N'seller3',N'担当',N'S',N'F',7,9),(4,N'seller4',N'管理',N'M',N'M',5,6);
                EXEC Person.sp_UpdatePerson_Temporal @BusinessEntityID=3;
                IF NOT EXISTS (SELECT 1 FROM Person.Person_Temporal WHERE BusinessEntityID=3 AND Title=N'Ms.' AND Suffix=N'Jr.')
                    THROW 51000,N'NULL defaults unexpectedly triggered a write.',1;
                EXEC Person.sp_UpdatePerson_Temporal @BusinessEntityID=3,@FirstName=N'三郎';
                IF NOT EXISTS (SELECT 1 FROM Person.Person_Temporal
                    WHERE BusinessEntityID=3 AND FirstName=N'三郎' AND MiddleName=N'Q' AND Title IS NULL AND Suffix IS NULL)
                    THROW 51000,N'NULL assignment and ISNULL differ.',1;
                EXEC HumanResources.sp_UpdateEmployee_Temporal @BusinessEntityID=3;
                IF NOT EXISTS (SELECT 1 FROM HumanResources.Employee_Temporal WHERE BusinessEntityID=3 AND VacationHours=0 AND SickLeaveHours=0)
                    THROW 51000,N'Smallint defaults differ.',1;
                EXEC HumanResources.sp_UpdateEmployee_Temporal @BusinessEntityID=4,@VacationHours=NULL,@SickLeaveHours=NULL;
                IF NOT EXISTS (SELECT 1 FROM HumanResources.Employee_Temporal WHERE BusinessEntityID=4 AND VacationHours=5 AND SickLeaveHours=6)
                    THROW 51000,N'Explicit NULL differs.',1;
                EXEC Person.sp_DeletePerson_Temporal @BusinessEntityID=3;
                IF EXISTS (SELECT 1 FROM Person.Person_Temporal WHERE BusinessEntityID=3)
                    OR EXISTS (SELECT 1 FROM HumanResources.Employee_Temporal WHERE BusinessEntityID=3)
                    OR (SELECT COUNT(*) FROM Person.Person_Temporal)<>1
                    THROW 51000,N'Deletion order or scope differs.',1;
                """,connection);
            _=await verify.ExecuteNonQueryAsync();
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        static TableCatalog SelectColumns(SchemaCatalog schema,string name,params string[] columns){
            var table=schema.Tables.Single(item=>item.Name==name);
            return new(name,columns.Select((column,ordinal)=>new ColumnCatalog(ordinal,column,
                table.Columns.Single(item=>item.Name==column).Type,false)).ToArray(),table.PrimaryKey);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedTemporalViewProcedureKeepsHistoryAndDefaultArgument(){
        const string schema="HumanResources";
        const string name="sp_GetEmployee_Person_Info_AsOf";
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016_EXT",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var routine=original.Schemas.Single(static item=>item.Name==schema).Routines.Single(static item=>item.Name==name);
        var columns=new ColumnCatalog[]{
            new(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
            new(1,"Version",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
            new(2,"ValidFrom",new(DatabaseTypeKind.DateTime,false,Scale:7,SqlTypeName:"datetime2"),false),
            new(3,"ValidTo",new(DatabaseTypeKind.DateTime,false,Scale:7,SqlTypeName:"datetime2"),false)
        };
        var current=new TableCatalog("Employees",columns,new("PK_Employees",[new("Id",false)])){
            TemporalPeriod=new("ValidFrom","ValidTo",false,false,schema,"EmployeesHistory",-1,"INFINITE")
        };
        var history=new TableCatalog("EmployeesHistory",columns,null);
        var view=new ViewCatalog("vEmployeePersonTemporalInfo",columns.Take(2).ToArray(),null,
            "CREATE VIEW HumanResources.vEmployeePersonTemporalInfo AS SELECT Id,Version FROM HumanResources.Employees;");
        var fixture=new DatabaseCatalog("EmployeeAsOfRoundTrip",[new(schema,[current,history],[view],[routine])],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        var target="Seamless_EmployeeAsOf_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(PublishedTemporalViewProcedureKeepsHistoryAndDefaultArgument),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            await using var connection=new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            using var seed=new SqlCommand("""
                INSERT HumanResources.Employees (Id,Version) VALUES (7,1);
                SELECT ValidFrom FROM HumanResources.Employees WHERE Id=7;
                """,connection);
            var asOf=Assert.IsType<DateTime>(await seed.ExecuteScalarAsync());
            using var update=new SqlCommand("WAITFOR DELAY '00:00:00.020'; UPDATE HumanResources.Employees SET Version=2 WHERE Id=7;",connection);
            _=await update.ExecuteNonQueryAsync();
            Assert.Equal(2,await Read(null,supply:false));
            Assert.Equal(2,await Read(null,supply:true));
            Assert.Equal(1,await Read(asOf,supply:true));

            async Task<int> Read(DateTime? timestamp,bool supply){
                using var command=new SqlCommand("EXEC [HumanResources].[sp_GetEmployee_Person_Info_AsOf]"+(supply?" @asOf":"")+";",connection);
                if(supply){command.Parameters.Add("@asOf",SqlDbType.DateTime2).Value=(object?)timestamp??DBNull.Value;}
                await using var reader=await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(7,reader.GetInt32(0));
                var version=reader.GetInt32(1);
                Assert.False(await reader.ReadAsync());
                return version;
            }
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task ImportedDatabaseDiagramsOmitProceduresThatRequireSqlServer(){
        var completeSource=Environment.GetEnvironmentVariable("SEAMLESS_DIAGRAM_IMPORT_SOURCE");
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog=completeSource??"AdventureWorks2019",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var dbo=original.Schemas.Single(static item=>item.Name=="dbo");
        var table=dbo.Tables.Single(static item=>item.Name=="sysdiagrams");
        var routines=dbo.Routines.Where(static item=>SqlServerTransactionalProcedure.IsDiagramProcedure(item.SchemaName,item.Name)
            ||SqlServerDiagramObjectFlags.IsDiagramFunction(item.SchemaName,item.Name)).ToArray();
        Assert.Equal(8,routines.Length);
        var fixture=completeSource is null
            ?new DatabaseCatalog("DiagramRoutinesRoundTrip",[new("dbo",[table],routines:routines)],original.DefaultCollation)
            :original;
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(fixture,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
        var function=Assert.Single(generated.Routines,routine=>routine.SourceName=="fn_diagramobjects");
        Assert.Equal("fn_diagramobjects",function.SourceName);
        Assert.False(function.IsStub,function.CompilationDiagnostic);
        var omitted=generated.Compatibility.Where(issue=>issue.Code=="ROUTINE_SQL_SERVER_RESTORE").ToArray();
        Assert.Equal(routines.Where(routine=>routine.Kind==RoutineKind.StoredProcedure).Select(routine=>routine.Name).Order(),
            omitted.Select(issue=>issue.Name).Order());
        var source=Assert.Single(generated.Files).Content;
        Assert.Single(global::System.Text.RegularExpressions.Regex.Matches(source,@"partial class DatabaseContainer\b"));
        Assert.DoesNotContain("GeneratedSchemaFingerprint",source);
        Assert.DoesNotContain("using global::System.Linq;",source);
        Assert.DoesNotContain("using global::Seamless.Linq;",source);
        Assert.DoesNotContain("RestoreTransactionalProcedure",source);
        Assert.DoesNotContain("RoutineRules",source);
        Assert.DoesNotContain("PrimaryKeyRule",source);
        Assert.DoesNotContain("namespace Procedures",source);
        Assert.Matches(@"partial\s+global::Seamless.Database.Table<[^>]+>\s+sysdiagrams",source);
        var context=new AssemblyLoadContext(nameof(ImportedDatabaseDiagramsOmitProceduresThatRequireSqlServer),isCollectible:true);
        try{
            var probe=$$"""
                using {{generated.TypeNamespace}}.Extensions;
                public static class DiagramProbe{
                    public static int? Read(){
                        using var database=new {{generated.TypeFullName}}(global::Seamless.Database.DatabaseContainerOptions.InMemory);
                        using var reader=database.BeginRead();
                        return reader.dbo.fn_diagramobjects();
                    }
                }
                """;
            var assembly=TranslatedViewImport.Compile(context,generated with{Files=[..generated.Files,new("DiagramProbe.cs",probe)]});
            Assert.Equal(2,assembly.GetType("DiagramProbe",true)!.GetMethod("Read")!.Invoke(null,null));
            var analysis=new NativeDatabaseCompiler().Analyze(NativeCompilationSnapshot.Create(generated.SchemaFingerprint,
                [new NativeSourceFile(generated.Files[0].RelativePath,source)]),generated.TypeFullName);
            Assert.Empty(analysis.Diagnostics);
            Assert.DoesNotContain(analysis.Database.Queries,query=>query.IsProcedure);
            if(completeSource=="db"&&Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT") is{} workRoot){
                await VerifyDbRestore(settings.ConnectionString,fixture,generated,assembly.GetType(generated.TypeFullName,true)!,workRoot);
            }
        }finally{context.Unload();}
    }

    private static async Task VerifyDbRestore(string connectionString,DatabaseCatalog sourceCatalog,GeneratedDatabase generated,Type type,string workRoot){
        var prefix="Seamless_DbSource_"+Guid.NewGuid().ToString("N");
        var work=Path.Combine(workRoot,prefix);
        var masterSettings=new SqlConnectionStringBuilder(connectionString){InitialCatalog="master",ApplicationIntent=ApplicationIntent.ReadWrite,Pooling=false};
        await using var master=new SqlConnection(masterSettings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var measured=await SqlServerImportSizer.MeasureTablesAsync(connectionString,generated.Tables);
        var storage=measured.ToDictionary(static pair=>pair.Key,static pair=>new DatabaseTableStorageOptions{
            IndexSize=pair.Value.IndexSize,PageSize=pair.Value.PageSize,SegmentSize=pair.Value.SegmentSize,MemorySize=pair.Value.MemorySize
        },StringComparer.Ordinal);
        using var database=(DatabaseContainer)Activator.CreateInstance(type,[GeneratedDatabaseLoader.Options(
            Path.Combine(work,"store"),generated.Tables,storage)])!;
        using(var input=new SqlServerImportSource(connectionString,generated.Tables,consistentRead:true)){
            _=GeneratedDatabaseLoader.Load(database,generated.Tables,input);
            input.Complete();
        }
        var catalog=SeamlessCatalogReader.Read(type);
        Assert.Equal("Japanese_CI_AS",catalog.Catalog.DefaultCollation);
        await using var original=new SqlConnection(connectionString);
        await original.OpenAsync();
        var verifier=new global::Database.Verification.RowBagVerifier();
        foreach(var schemaOnly in new[]{true,false}){
            foreach(var script in new[]{false,true}){
                var target=prefix+(script?"_file":"_direct")+(schemaOnly?"_schema":"_data");
                var options=new SqlServerExportOptions(masterSettings.ConnectionString,target){DataDirectory=directory,SchemaOnly=schemaOnly};
                try{
                    if(script){
                        var file=Path.Combine(work,target+".sql");
                        await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,catalog,file,options,CancellationToken.None);
                        await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,masterSettings.ConnectionString,target,directory,file,catalog.Catalog.DefaultCollation);
                    }else{
                        var result=await SqlServerDatabaseExporter.ExportAsync(database,catalog,options);
                        Assert.Empty(result.Issues);
                    }
                    var restoredSettings=new SqlConnectionStringBuilder(masterSettings.ConnectionString){InitialCatalog=target};
                    var restoredCatalog=await new SqlServerCatalogReader(restoredSettings.ConnectionString).ReadForTransferAsync();
                    var schema=Assert.Single(restoredCatalog.Schemas,item=>item.Name=="dbo");
                    Assert.Equal("Japanese_CI_AS",restoredCatalog.DefaultCollation);
                    Assert.Equal(new[]{"Table_1","Table_2","sysdiagrams"},schema.Tables.Select(table=>table.Name).Order(StringComparer.Ordinal));
                    Assert.DoesNotContain(schema.Routines,routine=>routine.Kind==RoutineKind.StoredProcedure);
                    foreach(var expected in sourceCatalog.Schemas.Single(item=>item.Name=="dbo").Tables){
                        var actual=Assert.Single(schema.Tables,table=>table.Name==expected.Name);
                        Assert.Equal(expected.Columns.Select(column=>(column.Name,column.Type.IsNullable,column.IsIdentity)),
                            actual.Columns.Select(column=>(column.Name,column.Type.IsNullable,column.IsIdentity)));
                        Assert.Equal(expected.PrimaryKey!.Columns,actual.PrimaryKey!.Columns);
                    }
                    var diagramTable=Assert.Single(schema.Tables,table=>table.Name=="sysdiagrams");
                    Assert.Equal(new[]{"principal_id","name"},Assert.Single(diagramTable.UniqueKeys).Columns.Select(column=>column.Name));
                    var child=Assert.Single(schema.Tables,table=>table.Name=="Table_2");
                    var fk=Assert.Single(child.ForeignKeys);
                    Assert.Equal("Table_1",fk.ReferencedTable);
                    Assert.Equal(("Table_1","ID"),Assert.Single(fk.Columns));
                    Assert.All(schema.Tables.SelectMany(static table=>table.Columns).Where(column=>column.Type.Kind==DatabaseTypeKind.String),
                        column=>Assert.Equal("Japanese_CI_AS",column.Type.Collation));
                    await using var restored=new SqlConnection(restoredSettings.ConnectionString);
                    await restored.OpenAsync();
                    await using var function=new SqlCommand("SELECT A,B FROM dbo.GetEmployees(NULL); SELECT dbo.fn_diagramobjects();",restored);
                    await using(var results=await function.ExecuteReaderAsync()){
                        Assert.True(await results.ReadAsync());
                        Assert.Equal(1,results.GetInt32(0));
                        Assert.Equal(2,results.GetInt32(1));
                        Assert.False(await results.ReadAsync());
                        Assert.True(await results.NextResultAsync());
                        Assert.True(await results.ReadAsync());
                        Assert.Equal(2,results.GetInt32(0));
                    }
                    foreach(var table in sourceCatalog.Schemas.Single(item=>item.Name=="dbo").Tables){
                        if(schemaOnly){
                            await using var count=new SqlCommand($"SELECT COUNT_BIG(*) FROM [dbo].{SqlServerSchemaScript.Quote(table.Name)}",restored);
                            Assert.Equal(0L,await count.ExecuteScalarAsync());
                        }else{
                            var (sql,ordered)=TableComparisonQuery("dbo",table,global::System.Collections.Immutable.ImmutableHashSet<string>.Empty);
                            Assert.True(ordered);
                            var comparison=await verifier.CompareOrderedAsync(ReadRows(original,sql),ReadRows(restored,sql),maximumRowBytes:2L<<20);
                            Assert.True(comparison.Equal,$"{target}.{table.Name}: {comparison.Reason}");
                        }
                    }
                }finally{
                    await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
                }
            }
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedFullTextConfigurationPreparesIndexesAndSearchVariants(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var application=original.Schemas.Single(static schema=>schema.Name=="Application");
        var routine=application.Routines.Single(static item=>item.Name=="Configuration_ApplyFullTextIndexing");
        var parser=new global::Microsoft.SqlServer.TransactSql.ScriptDom.TSql180Parser(true);
        var script=Assert.IsType<global::Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript>(parser.Parse(new StringReader(routine.Definition!),out var errors));
        Assert.Empty(errors);
        var procedure=Assert.IsAssignableFrom<global::Microsoft.SqlServer.TransactSql.ScriptDom.ProcedureStatementBody>(Assert.Single(Assert.Single(script.Batches).Statements));
        var model=Assert.IsType<SqlServerFullTextConfiguration>(SqlServerFullTextConfiguration.Read(routine,procedure));
        Assert.Equal(4,model.Indexes.Length);
        Assert.Equal(5,model.Searches.Length);
        Assert.Equal(["SearchForPeople","SearchForSuppliers"],model.Searches.Where(static item=>!item.Procedure.ExecuteAsOwner).Select(static item=>item.Name));
        var tables=model.Searches.SelectMany(static item=>item.Procedure.ReferencedTables("Website",item.Name))
            .Concat(model.Indexes.Select(static item=>(item.Schema,item.Table))).Distinct().GroupBy(static item=>item.Schema);
        var id=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var schemas=tables.Select(group=>new SchemaCatalog(group.Key,group.Select(item=>new TableCatalog(item.Table,[id],new("PK_"+item.Table,[new("Id",false)]))).ToArray(),
            routines:group.Key=="Application"?[routine]:[])).ToArray();
        var fixture=new DatabaseCatalog("FullTextConfigurationRoundTrip",schemas,original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        var source=Assert.Single(generated.Files).Content;
        Assert.Contains("RestoreFullTextConfiguration",source,StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE FULLTEXT",source,StringComparison.OrdinalIgnoreCase);
        var context=new AssemblyLoadContext(nameof(PublishedFullTextConfigurationPreparesIndexesAndSearchVariants),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            var plan=SqlServerDatabaseExporter.Prepare(SeamlessCatalogReader.Read(type),new("","FullTextConfigurationRoundTrip"),type);
            var sql=Assert.Single(plan.Objects).Definition.Definition;
            Assert.Contains("SERVERPROPERTY(N'IsFullTextInstalled')",sql,StringComparison.Ordinal);
            Assert.Contains("CREATE FULLTEXT CATALOG [FTCatalog] AS DEFAULT",sql,StringComparison.Ordinal);
            Assert.Equal(5,global::System.Text.RegularExpressions.Regex.Matches(sql,@"\bFREETEXTTABLE\b").Count);
        }finally{context.Unload();}
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedTransactionPartitionsKeepIndexesAndRows(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var application=original.Schemas.Single(static schema=>schema.Name=="Application");
        var routine=application.Routines.Single(static item=>item.Name=="Configuration_ApplyPartitioning");
        var parser=new global::Microsoft.SqlServer.TransactSql.ScriptDom.TSql180Parser(true);
        var script=Assert.IsType<global::Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript>(parser.Parse(new StringReader(routine.Definition!),out var errors));
        Assert.Empty(errors);
        var procedure=Assert.IsAssignableFrom<global::Microsoft.SqlServer.TransactSql.ScriptDom.ProcedureStatementBody>(Assert.Single(Assert.Single(script.Batches).Statements));
        var partition=Assert.IsType<SqlServerTransactionPartitionMaintenance>(SqlServerTransactionPartitionMaintenance.Read(routine,procedure));
        Assert.Equal(2,partition.Tables.Length);
        Assert.Equal(2,partition.Functions.Length);
        var schemas=partition.Tables.Select(table=>new SchemaCatalog(table.Schema,[FixtureTable(table)])).ToArray();
        var fixture=new DatabaseCatalog("TransactionPartitionRoundTrip",[new(application.Name,[],routines:[routine]),..schemas],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        Assert.All(generated.Routines,static item=>Assert.False(item.IsStub,item.CompilationDiagnostic));
        var target="Seamless_TransactionPartition_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(PublishedTransactionPartitionsKeepIndexesAndRows),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var dataFile=Path.Combine(directory,target+"_UserData.ndf");
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            var name=SqlServerSchemaScript.Quote(target);
            var filename=dataFile.Replace("'","''",StringComparison.Ordinal);
            using(var addFile=new SqlCommand($"""
                ALTER DATABASE {name} ADD FILEGROUP [USERDATA];
                ALTER DATABASE {name} ADD FILE (NAME=N'OwnedPartitionData',FILENAME=N'{filename}',SIZE=8MB) TO FILEGROUP [USERDATA];
                """,master)){
                _=await addFile.ExecuteNonQueryAsync();
            }
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            using(var scenario=new SqlCommand("""
                INSERT Sales.CustomerTransactions(CustomerTransactionID,TransactionDate) VALUES (1,'20130101'),(2,'20180203');
                INSERT Purchasing.SupplierTransactions(SupplierTransactionID,TransactionDate) VALUES (1,'20130101'),(2,'20180203');
                CREATE USER PartitionCaller WITHOUT LOGIN;
                GRANT EXECUTE ON Application.Configuration_ApplyPartitioning TO PartitionCaller;
                EXECUTE AS USER=N'PartitionCaller';
                EXEC Application.Configuration_ApplyPartitioning;
                EXEC Application.Configuration_ApplyPartitioning;
                REVERT;
                IF (SELECT COUNT(*) FROM sys.partition_functions WHERE name IN(N'PF_TransactionDateTime',N'PF_TransactionDate')
                               AND fanout=5 AND boundary_value_on_right=1)<>2
                    OR (SELECT COUNT(*) FROM sys.partition_schemes WHERE name IN(N'PS_TransactionDateTime',N'PS_TransactionDate'))<>2
                    OR (SELECT COUNT(*) FROM sys.indexes WHERE type=2 AND is_primary_key=1 AND object_id IN
                                     (OBJECT_ID(N'Sales.CustomerTransactions'),OBJECT_ID(N'Purchasing.SupplierTransactions')))<>2
                    OR (SELECT COUNT(*) FROM sys.indexes i JOIN sys.partition_schemes p ON p.data_space_id=i.data_space_id
                        WHERE p.name=N'PS_TransactionDate' AND i.object_id IN
                            (OBJECT_ID(N'Sales.CustomerTransactions'),OBJECT_ID(N'Purchasing.SupplierTransactions')))<>12
                    OR (SELECT COUNT(*) FROM sys.partitions WHERE index_id=1 AND rows=1 AND partition_number IN(1,5)
                        AND object_id IN(OBJECT_ID(N'Sales.CustomerTransactions'),OBJECT_ID(N'Purchasing.SupplierTransactions')))<>4
                    THROW 51000,N'Partition boundaries, key layout, indexes, or retained rows differ.',1;
                """,restored)){
                _=await scenario.ExecuteNonQueryAsync();
            }
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        static TableCatalog FixtureTable(SqlServerTransactionPartitionMaintenance.Table table){
            var names=new[]{table.KeyColumn,table.PartitionColumn}.Concat(table.OtherIndexes.Select(static index=>index.Column))
                .Distinct(StringComparer.Ordinal).ToArray();
            var columns=names.Select((name,index)=>new ColumnCatalog(index,name,name==table.PartitionColumn
                ?new(DatabaseTypeKind.Date,false,SqlTypeName:"date"):new(DatabaseTypeKind.Int32,name!=table.KeyColumn,SqlTypeName:"int"),false)).ToArray();
            return new(table.Name,columns,new(table.PrimaryKey,[new(table.KeyColumn,false)],IndexType:1)){
                SecondaryIndexes=table.OtherIndexes.Select(static index=>new SecondaryIndexCatalog(index.Name,index.Column)).ToArray()
            };
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedTemporalDeactivationKeepsOldRowsDuringSimulation(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var simulation=original.Schemas.Single(static schema=>schema.Name=="DataLoadSimulation");
        var originalRoutine=simulation.Routines.Single(static item=>item.Name=="DeactivateTemporalTablesBeforeDataLoad");
        var parser=new global::Microsoft.SqlServer.TransactSql.ScriptDom.TSql180Parser(true);
        var source=Assert.IsType<global::Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript>(
            parser.Parse(new StringReader(originalRoutine.Definition!),out var errors));
        Assert.Empty(errors);
        var procedure=Assert.IsAssignableFrom<global::Microsoft.SqlServer.TransactSql.ScriptDom.ProcedureStatementBody>(Assert.Single(Assert.Single(source.Batches).Statements));
        var plan=Assert.IsType<SqlServerTemporalDeactivation>(SqlServerTemporalDeactivation.Read(originalRoutine,procedure));
        Assert.Equal(17,plan.Tables.Length);
        var coldRoom=Assert.Single(plan.Tables,static item=>item.Schema=="Warehouse"&&item.Name=="ColdRoomTemperatures");
        var subset=plan with{Tables=[coldRoom]};
        var routine=originalRoutine with{Definition=subset.ToSql(simulation.Name,originalRoutine.Name)};
        var warehouse=original.Schemas.Single(static schema=>schema.Name=="Warehouse");
        var tables=warehouse.Tables.Where(static table=>table.Name is "ColdRoomTemperatures" or "ColdRoomTemperatures_Archive")
            .Select(static table=>new TableCatalog(table.Name,table.Columns,table.PrimaryKey){TemporalPeriod=table.TemporalPeriod}).ToArray();
        Assert.Equal(2,tables.Length);
        var fixture=new DatabaseCatalog("TemporalDeactivationRoundTrip",[
            new(simulation.Name,[],routines:[routine]),new(warehouse.Name,tables)
        ],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        Assert.All(generated.Routines,static item=>Assert.False(item.IsStub,item.CompilationDiagnostic));
        var context=new AssemblyLoadContext(nameof(PublishedTemporalDeactivationKeepsOldRowsDuringSimulation),isCollectible:true);
        var target="Seamless_TemporalDeactivation_"+Guid.NewGuid().ToString("N");
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            using var scenario=new SqlCommand("""
                INSERT Warehouse.ColdRoomTemperatures(ColdRoomSensorNumber,RecordedWhen,Temperature) VALUES (1,SYSDATETIME(),-4.25);
                EXEC DataLoadSimulation.DeactivateTemporalTablesBeforeDataLoad;
                IF EXISTS(SELECT 1 FROM sys.tables WHERE object_id=OBJECT_ID(N'Warehouse.ColdRoomTemperatures') AND temporal_type<>0)
                    OR EXISTS(SELECT 1 FROM sys.periods WHERE object_id=OBJECT_ID(N'Warehouse.ColdRoomTemperatures'))
                    OR OBJECT_ID(N'Warehouse.TR_Warehouse_ColdRoomTemperatures_DataLoad_Modify',N'TR') IS NULL
                    THROW 51000,N'Temporal deactivation did not set up the history trigger.',2;
                """,restored);
            _=await scenario.ExecuteNonQueryAsync();
            // 期間を削除した後の定義で UPDATE をコンパイルする。
            scenario.CommandText="""
                DECLARE @start datetime2(7)=(SELECT ValidFrom FROM Warehouse.ColdRoomTemperatures);
                DECLARE @next datetime2(7)=DATEADD(second,1,@start);
                BEGIN TRY
                    UPDATE Warehouse.ColdRoomTemperatures SET Temperature=-5;
                    THROW 51000,N'An update without a period start should fail.',2;
                END TRY
                BEGIN CATCH
                    IF ERROR_NUMBER()<>51000 OR ERROR_STATE()<>1 THROW;
                END CATCH;
                UPDATE Warehouse.ColdRoomTemperatures SET Temperature=-6,ValidFrom=@next;
                IF NOT EXISTS(SELECT 1 FROM Warehouse.ColdRoomTemperatures WHERE Temperature=-6 AND ValidFrom=@next)
                    OR NOT EXISTS(SELECT 1 FROM Warehouse.ColdRoomTemperatures_Archive WHERE Temperature=-4.25 AND ValidFrom=@start AND ValidTo=@next)
                    THROW 51000,N'The simulation trigger did not copy the old values and period to history.',2;
                """;
            _=await scenario.ExecuteNonQueryAsync();
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedAuditMaintenanceWritesOnlyRestoreScript(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var routines=original.Schemas.Single(static schema=>schema.Name=="Application").Routines
            .Where(static item=>SqlServerAuditMaintenance.IsAuditMaintenance(item.SchemaName,item.Name)).ToArray();
        Assert.Equal(2,routines.Length);
        var id=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var fixture=new DatabaseCatalog("AuditMaintenanceRoundTrip",[
            new("Application",[],routines:routines),
            new("Sales",[new("CustomerTransactions",[id],new("PK_CustomerTransactions",[new("Id",false)]))]),
            new("Purchasing",[new("SupplierTransactions",[id],new("PK_SupplierTransactions",[new("Id",false)]))])
        ],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        Assert.All(generated.Routines,static item=>Assert.False(item.IsStub,item.CompilationDiagnostic));
        var source=Assert.Single(generated.Files).Content;
        Assert.Contains("RestoreAuditMaintenance",source,StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE SERVER AUDIT",source,StringComparison.OrdinalIgnoreCase);
        var file=Path.Combine(Path.GetTempPath(),"Seamless_AuditMaintenance_"+Guid.NewGuid().ToString("N")+".sql");
        var context=new AssemblyLoadContext(nameof(PublishedAuditMaintenanceWritesOnlyRestoreScript),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            var restoreScript=await File.ReadAllTextAsync(file);
            Assert.Contains("CREATE PROCEDURE [Application].[Configuration_ApplyAuditing]",restoreScript,StringComparison.Ordinal);
            Assert.Contains("CREATE PROCEDURE [Application].[Configuration_RemoveAuditing]",restoreScript,StringComparison.Ordinal);
            Assert.Contains("QUEUE_DELAY = 1000, ON_FAILURE = CONTINUE",restoreScript,StringComparison.Ordinal);
            Assert.Contains("FAILED_LOGIN_GROUP",restoreScript,StringComparison.Ordinal);
            Assert.Contains("SELECT ON OBJECT::[Sales].[CustomerTransactions] BY [public]",restoreScript,StringComparison.Ordinal);
            Assert.Contains("SELECT ON OBJECT::[Purchasing].[SupplierTransactions] BY [public]",restoreScript,StringComparison.Ordinal);
            Assert.Contains("DROP SERVER AUDIT [WWI_Audit]",restoreScript,StringComparison.Ordinal);
        }finally{
            context.Unload();
            File.Delete(file);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedWarehouseAndSimulationInstallersRegenerateNestedCommands(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")!){
            InitialCatalog="WideWorldImporters",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var application=original.Schemas.Single(static schema=>schema.Name=="Application");
        var simulation=original.Schemas.Single(static schema=>schema.Name=="DataLoadSimulation");
        var memory=Assert.Single(application.Routines,static routine=>routine.Name=="Configuration_EnableInMemory");
        var installation=Assert.Single(simulation.Routines,static routine=>routine.Name=="Configuration_ApplyDataLoadSimulationProcedures");
        var fixture=new DatabaseCatalog("PublishedSimulationInstallation",[
            new("Application",[],routines:[memory]),new("DataLoadSimulation",[],routines:[installation]),new("Website",[])
        ],original.DefaultCollation){
            ImportedSqlAliases=new([],[]){TableTypes=original.ImportedSqlAliases!.TableTypes!.Where(static item=>item.Schema=="Website").ToArray()}
        };
        var generated=CSharpDatabaseGenerator.CombineImportedSource(
            CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        Assert.All(generated.Routines,static item=>Assert.False(item.IsStub,item.SourceName+" "+item.CompilationDiagnostic));
        var source=Assert.Single(generated.Files).Content;
        Assert.Contains("RestoreWarehouseInMemoryConfiguration",source,StringComparison.Ordinal);
        Assert.Contains("RestoreSimulationInstallation",source,StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE PROCEDURE",source,StringComparison.OrdinalIgnoreCase);
        var file=Path.Combine(Path.GetTempPath(),"Seamless_Simulation_"+Guid.NewGuid().ToString("N")+".sql");
        var context=new AssemblyLoadContext(nameof(PublishedWarehouseAndSimulationInstallersRegenerateNestedCommands),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_Simulation_"+Guid.NewGuid().ToString("N");
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            var script=await File.ReadAllTextAsync(file);
            Assert.Contains("WWI_InMemory_Data",script,StringComparison.Ordinal);
            Assert.Contains("@MemoryOptimizedFilegroupFolder",script,StringComparison.Ordinal);
            Assert.Contains("DATA_CONSISTENCY_CHECK",script,StringComparison.OrdinalIgnoreCase);
            Assert.Contains("CREATE FUNCTION DataLoadSimulation.GetAreaCode",script,StringComparison.OrdinalIgnoreCase);
            await File.AppendAllTextAsync(file,"""

                CREATE TABLE dbo.CallOrder (Number int IDENTITY PRIMARY KEY, State bit NOT NULL);
                GO
                CREATE PROCEDURE DataLoadSimulation.DeactivateTemporalTablesBeforeDataLoad AS INSERT dbo.CallOrder(State) VALUES(0);
                GO
                CREATE PROCEDURE DataLoadSimulation.ReactivateTemporalTablesAfterDataLoad AS INSERT dbo.CallOrder(State) VALUES(1);
                GO
                EXEC DataLoadSimulation.Configuration_ApplyDataLoadSimulationProcedures;
                GO

                """);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            await using var status=new SqlCommand("""
                SELECT (SELECT COUNT(*) FROM sys.procedures WHERE schema_id=SCHEMA_ID(N'DataLoadSimulation')),
                       OBJECT_ID(N'DataLoadSimulation.GetAreaCode',N'FN'),
                       OBJECT_ID(N'DataLoadSimulation.DailyProcessToCreateHistory',N'P'),
                       (SELECT COUNT(*) FROM dbo.CallOrder WHERE (Number=1 AND State=0) OR (Number=2 AND State=1));
                """,restored);
            await using var reader=await status.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(22,reader.GetInt32(0));
            Assert.False(reader.IsDBNull(1));
            Assert.False(reader.IsDBNull(2));
            Assert.Equal(2,reader.GetInt32(3));
        }finally{
            context.Unload();
            File.Delete(file);
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedWebsiteOrdersKeepPricesAndAtomicWrites(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var website=original.Schemas.Single(static schema=>schema.Name=="Website");
        var sales=original.Schemas.Single(static schema=>schema.Name=="Sales");
        var warehouse=original.Schemas.Single(static schema=>schema.Name=="Warehouse");
        var application=original.Schemas.Single(static schema=>schema.Name=="Application");
        var routines=website.Routines.Where(static routine=>routine.Name is "InsertCustomerOrders" or "CalculateCustomerPrice" or "InvoiceCustomerOrders").ToArray();
        Assert.Equal(3,routines.Length);
        var tableTypes=original.ImportedSqlAliases!.TableTypes!.Where(static table=>table.Schema=="Website"
            &&table.Name is ("OrderList" or "OrderLineList" or "OrderIDList")).ToArray();
        Assert.Equal(3,tableTypes.Length);
        var sequences=original.ImportedSqlSequences!.Where(static item=>item.Schema=="Sequences"
            &&item.Name is ("OrderID" or "OrderLineID" or "InvoiceID" or "InvoiceLineID" or "TransactionID" or "SpecialDealID")).ToArray();
        Assert.Equal(6,sequences.Length);
        var fixture=new DatabaseCatalog("WebsiteOrdersRoundTrip",[
            new("Website",[],routines:routines),
            new("Sales",[
                Table(sales,"Orders"),Table(sales,"OrderLines"),Table(sales,"SpecialDeals"),
                Table(sales,"Invoices"),Table(sales,"InvoiceLines"),Table(sales,"CustomerTransactions"),
                Table(sales,"Customers","CustomerID","BuyingGroupID","CustomerCategoryID","BillToCustomerID","DeliveryMethodID",
                    "PrimaryContactPersonID","DeliveryAddressLine1","DeliveryAddressLine2","DeliveryRun","RunPosition")
            ]),
            new("Warehouse",[
                Table(warehouse,"StockItems","StockItemID","UnitPackageID","TaxRate","UnitPrice","IsChillerStock"),
                Table(warehouse,"StockItemStockGroups","StockItemStockGroupID","StockItemID","StockGroupID"),
                Table(warehouse,"StockItemTransactions"),
                Table(warehouse,"StockItemHoldings","StockItemID","QuantityOnHand","LastCostPrice","LastEditedBy","LastEditedWhen")
            ]),
            new("Application",[Table(application,"TransactionTypes","TransactionTypeID","TransactionTypeName")])
        ],original.DefaultCollation){
            ImportedSqlAliases=original.ImportedSqlAliases with{Types=[],Columns=[],TableTypes=tableTypes},
            ImportedSqlSequences=sequences
        };
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        Assert.All(generated.Routines,static routine=>Assert.False(routine.IsStub,routine.CompilationDiagnostic));
        var context=new AssemblyLoadContext(nameof(PublishedWebsiteOrdersKeepPricesAndAtomicWrites),isCollectible:true);
        var target="Seamless_WebsiteOrders_"+Guid.NewGuid().ToString("N");
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            using var scenario=new SqlCommand("""
                INSERT Sales.Customers(CustomerID,BuyingGroupID,CustomerCategoryID,BillToCustomerID,DeliveryMethodID,
                    PrimaryContactPersonID,DeliveryAddressLine1,DeliveryAddressLine2)
                    VALUES (1,NULL,1,1,2,25,N'First line',N'Second line');
                INSERT Warehouse.StockItems(StockItemID,UnitPackageID,TaxRate,UnitPrice,IsChillerStock) VALUES (7,2,10,42.75,0);
                INSERT Warehouse.StockItemHoldings(StockItemID,QuantityOnHand,LastCostPrice,LastEditedBy,LastEditedWhen)
                    VALUES (7,10,20,31,SYSDATETIME());
                INSERT Application.TransactionTypes(TransactionTypeID,TransactionTypeName)
                    VALUES (1,N'Stock Issue'),(2,N'Customer Invoice');
                DECLARE @orders Website.OrderList, @lines Website.OrderLineList, @status int;
                INSERT INTO @orders(OrderReference,CustomerID,ContactPersonID,ExpectedDeliveryDate,IsUndersupplyBackordered)
                    VALUES (100,1,25,'20300101',1);
                INSERT INTO @lines(OrderReference,StockItemID,Description,Quantity) VALUES (100,7,N'Widget',2);
                EXEC @status=Website.InsertCustomerOrders @orders,@lines,31,32;
                IF @status<>0 OR NOT EXISTS(SELECT 1 FROM Sales.Orders o JOIN Sales.OrderLines l ON l.OrderID=o.OrderID
                    WHERE o.CustomerID=1 AND o.LastEditedBy=31 AND o.SalespersonPersonID=32 AND l.StockItemID=7
                    AND l.Quantity=2 AND l.UnitPrice=42.75 AND l.PackageTypeID=2 AND l.TaxRate=10)
                    THROW 51000,N'Order and line values differ.',1;
                UPDATE @lines SET Quantity=NULL;
                BEGIN TRY
                    EXEC Website.InsertCustomerOrders @orders,@lines,31,32;
                    THROW 51000,N'A null quantity should fail.',1;
                END TRY
                BEGIN CATCH
                    IF ERROR_NUMBER()<>515 THROW;
                END CATCH;
                IF (SELECT COUNT(*) FROM Sales.Orders)<>1 OR (SELECT COUNT(*) FROM Sales.OrderLines)<>1 OR @@TRANCOUNT<>0
                    THROW 51000,N'A rejected order left an order header or a transaction.',1;
                DECLARE @toInvoice Website.OrderIDList;
                INSERT @toInvoice SELECT OrderID FROM Sales.Orders;
                BEGIN TRY
                    EXEC Website.InvoiceCustomerOrders @toInvoice,33,34;
                    THROW 51000,N'An unpicked order should fail.',2;
                END TRY
                BEGIN CATCH
                    IF ERROR_NUMBER()<>51000 OR ERROR_STATE()<>1 THROW;
                END CATCH;
                UPDATE Sales.Orders SET PickingCompletedWhen=SYSDATETIME();
                UPDATE Sales.OrderLines SET PickedQuantity=Quantity;
                EXEC @status=Website.InvoiceCustomerOrders @toInvoice,33,34;
                IF @status<>0 OR NOT EXISTS(SELECT 1 FROM Sales.Invoices i JOIN Sales.InvoiceLines l ON l.InvoiceID=i.InvoiceID
                    WHERE i.TotalDryItems=1 AND i.TotalChillerItems=0 AND i.PackedByPersonID=33 AND i.LastEditedBy=34
                        AND JSON_VALUE(i.ReturnedDeliveryData,N'$.Events[0].Event')=N'Ready for collection'
                        AND l.TaxAmount=8.55 AND l.ExtendedPrice=94.05 AND l.LineProfit=45.50)
                    OR NOT EXISTS(SELECT 1 FROM Warehouse.StockItemHoldings WHERE StockItemID=7 AND QuantityOnHand=8)
                    OR NOT EXISTS(SELECT 1 FROM Warehouse.StockItemTransactions WHERE StockItemID=7 AND Quantity=-2)
                    OR NOT EXISTS(SELECT 1 FROM Sales.CustomerTransactions WHERE CustomerID=1 AND OutstandingBalance=94.05)
                    THROW 51000,N'Invoice, amount, JSON, or stock effect differs.',1;
                BEGIN TRY
                    EXEC Website.InvoiceCustomerOrders @toInvoice,33,34;
                    THROW 51000,N'A previously invoiced order should fail.',2;
                END TRY
                BEGIN CATCH
                    IF ERROR_NUMBER()<>51000 OR ERROR_STATE()<>1 THROW;
                END CATCH;
                IF (SELECT COUNT(*) FROM Sales.Invoices)<>1 OR (SELECT COUNT(*) FROM Sales.InvoiceLines)<>1
                    OR (SELECT QuantityOnHand FROM Warehouse.StockItemHoldings WHERE StockItemID=7)<>8 OR @@TRANCOUNT<>0
                    THROW 51000,N'A duplicate invoice changed stored data.',1;
                """,restored);
            _=await scenario.ExecuteNonQueryAsync();
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
        static TableCatalog Table(SchemaCatalog schema,string name,params string[] columns){
            var table=schema.Tables.Single(item=>item.Name==name);
            var selected=columns.Length==0?table.Columns:columns.Select(column=>table.Columns.Single(item=>item.Name==column)
                with{DefaultDefinition=null,DefaultExpression=null,DefaultConstraintName=null}).ToArray();
            return new(table.Name,selected,table.PrimaryKey);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedColdRoomReadingsKeepOrderAndRollback(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var website=original.Schemas.Single(static schema=>schema.Name=="Website");
        var routine=website.Routines.Single(static item=>item.Name=="RecordColdRoomTemperatures");
        var originalTable=original.Schemas.Single(static schema=>schema.Name=="Warehouse").Tables.Single(static item=>item.Name=="ColdRoomTemperatures");
        var table=new TableCatalog(originalTable.Name,originalTable.Columns.Where(static column=>column.Name is not ("ValidFrom" or "ValidTo"))
            .Select(static column=>column with{DefaultDefinition=null,DefaultExpression=null,DefaultConstraintName=null}).ToArray(),originalTable.PrimaryKey);
        var tableType=Assert.Single(original.ImportedSqlAliases!.TableTypes!,static item=>item.Schema=="Website"&&item.Name=="SensorDataList");
        var fixture=new DatabaseCatalog("ColdRoomTemperatureRoundTrip",[
            new("Website",[],routines:[routine]),new("Warehouse",[table])
        ],original.DefaultCollation){ImportedSqlAliases=original.ImportedSqlAliases with{Types=[],Columns=[],TableTypes=[tableType]}};
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        Assert.All(generated.Routines,static item=>Assert.False(item.IsStub,item.CompilationDiagnostic));
        var target="Seamless_ColdRoomTemperature_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(PublishedColdRoomReadingsKeepOrderAndRollback),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            using var verify=new SqlCommand("""
                IF NOT EXISTS(SELECT 1 FROM sys.parameters WHERE object_id=OBJECT_ID(N'Website.RecordColdRoomTemperatures')
                              AND name=N'@SensorReadings' AND is_readonly=1 AND user_type_id=TYPE_ID(N'Website.SensorDataList'))
                    THROW 51000,N'The procedure did not restore its readonly table parameter.',1;
                ALTER TABLE Warehouse.ColdRoomTemperatures ADD CONSTRAINT CK_TestReading CHECK(Temperature<1000);
                DECLARE @batch Website.SensorDataList;
                EXEC Website.RecordColdRoomTemperatures @batch;
                INSERT INTO @batch(ColdRoomSensorNumber,RecordedWhen,Temperature)
                    VALUES (3,'20160101 12:00:00.0000001',-3.20),(9,'20160101 12:00:00.0000002',-8.25),
                           (3,'20160101 12:00:00.0000003',-4.00);
                EXEC Website.RecordColdRoomTemperatures @batch;
                IF (SELECT COUNT(*) FROM Warehouse.ColdRoomTemperatures)<>2
                   OR NOT EXISTS(SELECT 1 FROM Warehouse.ColdRoomTemperatures WHERE ColdRoomSensorNumber=3
                       AND RecordedWhen=CONVERT(datetime2(7),'20160101 12:00:00.0000003') AND Temperature=-4)
                   OR NOT EXISTS(SELECT 1 FROM Warehouse.ColdRoomTemperatures WHERE ColdRoomSensorNumber=9 AND Temperature=-8.25)
                    THROW 51000,N'Readings were not applied in parameter identity order.',1;
                DECLARE @rejected Website.SensorDataList;
                INSERT INTO @rejected(ColdRoomSensorNumber,RecordedWhen,Temperature)
                    VALUES (3,'20160101 12:00:00.0000004',-2),(5,'20160101 12:00:00.0000005',1500);
                BEGIN TRY
                    EXEC Website.RecordColdRoomTemperatures @rejected;
                    THROW 51000,N'Expected an invalid reading error.',1;
                END TRY
                BEGIN CATCH
                    IF ERROR_NUMBER()<>51000 OR ERROR_STATE()<>2 THROW;
                    IF XACT_STATE()<>0 ROLLBACK;
                END CATCH;
                IF EXISTS(SELECT 1 FROM Warehouse.ColdRoomTemperatures WHERE ColdRoomSensorNumber=5)
                    OR NOT EXISTS(SELECT 1 FROM Warehouse.ColdRoomTemperatures WHERE ColdRoomSensorNumber=3 AND Temperature=-4)
                    THROW 51000,N'An invalid reading left a partial update.',1;
                """,restored);
            _=await verify.ExecuteNonQueryAsync();
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedVehicleTemperatureKeepsJsonValuesAndRejection(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var routine=original.Schemas.Single(static schema=>schema.Name=="Website").Routines.Single(static item=>item.Name=="RecordVehicleTemperature");
        var originalTable=original.Schemas.Single(static schema=>schema.Name=="Warehouse").Tables.Single(static item=>item.Name=="VehicleTemperatures");
        var table=new TableCatalog(originalTable.Name,originalTable.Columns.Select(static column=>column with{
            DefaultDefinition=null,DefaultExpression=null,DefaultConstraintName=null
        }).ToArray(),originalTable.PrimaryKey);
        var fixture=new DatabaseCatalog("VehicleTemperatureRoundTrip",[
            new("Website",[],routines:[routine]),new("Warehouse",[table])
        ],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        var target="Seamless_VehicleTemperature_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(PublishedVehicleTemperatureKeepsJsonValuesAndRejection),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            using var principal=new SqlCommand("""
                CREATE USER [Caller] WITHOUT LOGIN;
                GRANT EXECUTE ON Website.RecordVehicleTemperature TO [Caller];
                """,restored);
            _=await principal.ExecuteNonQueryAsync();
            var messages=new List<string>();
            restored.InfoMessage+=(_,args)=>messages.Add(args.Message);
            await Readings("""
                {"Recordings":[{"properties":{"rego":"WWI-321-A","sensor":2,"when":"2020-01-02T03:04:05.1234567","temp":3.96}}]}
                """);
            await Readings("""{"Recordings":[]}""");
            Assert.Contains(messages,static message=>message.Contains("No valid sensor data found",StringComparison.Ordinal));
            var invalid=await Assert.ThrowsAsync<SqlException>(()=>Readings("{broken"));
            Assert.Equal(51000,invalid.Number);
            Assert.Equal((byte)1,invalid.State);
            var wrongShape=await Assert.ThrowsAsync<SqlException>(()=>Readings("""
                {"Recordings":[{"properties":{"rego":"WWI-321-A","sensor":1,"when":"2020-01-02T03:04:05","temp":5}},{}]}
                """));
            Assert.Equal(51000,wrongShape.Number);
            Assert.Equal((byte)2,wrongShape.State);
            using var verify=new SqlCommand("""
                SELECT VehicleRegistration,ChillerSensorNumber,RecordedWhen,Temperature,IsCompressed,FullSensorData,CompressedSensorData
                FROM Warehouse.VehicleTemperatures;
                """,restored);
            await using var reader=await verify.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("WWI-321-A",reader.GetString(0));
            Assert.Equal(2,reader.GetInt32(1));
            Assert.Equal(new DateTime(2020,1,2,3,4,5).AddTicks(1234567),reader.GetDateTime(2));
            Assert.Equal(3.96m,reader.GetDecimal(3));
            Assert.False(reader.GetBoolean(4));
            Assert.Contains("3.96",reader.GetString(5),StringComparison.Ordinal);
            Assert.True(reader.IsDBNull(6));
            Assert.False(await reader.ReadAsync());

            async Task Readings(string json){
                using var command=new SqlCommand("""
                    EXECUTE AS USER='Caller';
                    BEGIN TRY
                        EXEC Website.RecordVehicleTemperature @json;
                        REVERT;
                    END TRY
                    BEGIN CATCH
                        IF XACT_STATE()<>0 ROLLBACK TRANSACTION;
                        REVERT;
                        THROW;
                    END CATCH;
                    """,restored);
                command.Parameters.Add("@json",SqlDbType.NVarChar,1000).Value=json;
                _=await command.ExecuteNonQueryAsync();
            }
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedSimulationPopulationKeepsInvocationOrderAndDates(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var routine=original.Schemas.Single(static item=>item.Name=="DataLoadSimulation").Routines
            .Single(static item=>item.Name=="PopulateDataToCurrentDate");
        var orderDate=new ColumnCatalog(0,"OrderDate",new(DatabaseTypeKind.Date,false,SqlTypeName:"date"),false);
        var fixture=new DatabaseCatalog("SimulationPopulationRoundTrip",[
            new("DataLoadSimulation",[],routines:[routine]),new("Sales",[new("Orders",[orderDate],new("PK_Orders",[new("OrderDate",false)]))])
        ],original.DefaultCollation);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_SimulationPopulation_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(PublishedSimulationPopulationKeepsInvocationOrderAndDates),isCollectible:true);
        try{
            var generated=CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator()));
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            await using var connection=new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            await Run("""
                CREATE TABLE dbo.Calls (Id int IDENTITY PRIMARY KEY, Phase int NOT NULL, StartDate date NULL);
                EXEC(N'CREATE PROCEDURE DataLoadSimulation.Configuration_ApplyDataLoadSimulationProcedures AS
                    INSERT dbo.Calls (Phase) VALUES (1);');
                EXEC(N'CREATE PROCEDURE DataLoadSimulation.Configuration_RemoveDataLoadSimulationProcedures AS
                    INSERT dbo.Calls (Phase) VALUES (3);');
                EXEC(N'CREATE PROCEDURE DataLoadSimulation.DailyProcessToCreateHistory @StartDate date,@EndDate date,
                    @AverageNumberOfCustomerOrdersPerDay int,@SaturdayPercentageOfNormalWorkDay int,
                    @SundayPercentageOfNormalWorkDay int,@UpdateCustomFields bit,@IsSilentMode bit,@AreDatesPrinted bit AS
                    BEGIN
                        IF @EndDate<>CONVERT(date,DATEADD(day,-1,SYSDATETIME())) OR @AverageNumberOfCustomerOrdersPerDay<>20
                            OR @SaturdayPercentageOfNormalWorkDay<>80 OR @SundayPercentageOfNormalWorkDay<>60
                            OR @UpdateCustomFields<>0 OR @IsSilentMode<>1 OR @AreDatesPrinted<>0
                            THROW 51000,N''Named arguments differ.'',1;
                        INSERT dbo.Calls (Phase,StartDate) VALUES (2,@StartDate);
                    END;');
                """);
            await Run("EXEC DataLoadSimulation.PopulateDataToCurrentDate 20,80,60,1,0;");
            await Run("INSERT Sales.Orders VALUES ('20150907'),('20150909');");
            await Run("EXEC DataLoadSimulation.PopulateDataToCurrentDate 20,80,60,1,0;");
            using var verify=new SqlCommand("SELECT Phase,CONVERT(varchar(8),StartDate,112) FROM dbo.Calls ORDER BY Id;",connection);
            await using var reader=await verify.ExecuteReaderAsync();
            var calls=new List<(int Phase,string? StartDate)>();
            while(await reader.ReadAsync()){calls.Add((reader.GetInt32(0),reader.IsDBNull(1)?null:reader.GetString(1)));}
            Assert.Equal(new (int,string?)[]{(1,null),(2,"20130101"),(3,null),(1,null),(2,"20150910"),(3,null)},calls);

            async Task Run(string sql){
                using var command=new SqlCommand(sql,connection);
                _=await command.ExecuteNonQueryAsync();
            }
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedSimulationCleanupDropsOnlyListedObjects(){
        const string schema="DataLoadSimulation";
        const string name="Configuration_RemoveDataLoadSimulationProcedures";
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var routine=original.Schemas.Single(static item=>item.Name==schema).Routines.Single(static item=>item.Name==name);
        var parser=new global::Microsoft.SqlServer.TransactSql.ScriptDom.TSql180Parser(true);
        using var text=new StringReader(routine.Definition!);
        var script=Assert.IsType<global::Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript>(parser.Parse(text,out var errors));
        Assert.Empty(errors);
        var procedure=Assert.IsAssignableFrom<global::Microsoft.SqlServer.TransactSql.ScriptDom.ProcedureStatementBody>(
            Assert.Single(Assert.Single(script.Batches).Statements));
        var body=Assert.IsType<global::Microsoft.SqlServer.TransactSql.ScriptDom.BeginEndBlockStatement>(Assert.Single(procedure.StatementList.Statements));
        var cleanup=Assert.IsType<SqlServerSimulationCleanup>(SqlServerSimulationCleanup.Read(routine,procedure,body.StatementList.Statements));
        Assert.Equal(19,cleanup.Procedures.Length);
        var fixture=new DatabaseCatalog("SimulationCleanupRoundTrip",[new(schema,[],[],[routine])],original.DefaultCollation);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_SimulationCleanup_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(PublishedSimulationCleanupDropsOnlyListedObjects),isCollectible:true);
        try{
            var generated=CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator()));
            Assert.Contains(generated.Files,static file=>file.Content.Contains("RestoreSimulationCleanup([\"",StringComparison.Ordinal));
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            await using var connection=new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            foreach(var item in cleanup.Procedures){await Execute($"CREATE PROCEDURE [{schema}].{SqlServerSchemaScript.Quote(item)} AS SELECT 1;");}
            await Execute($"CREATE FUNCTION [{schema}].{SqlServerSchemaScript.Quote(cleanup.Function)}() RETURNS int AS BEGIN RETURN 1; END;");
            var keep=SqlServerSchemaScript.Quote(cleanup.Procedures[0]);
            await Execute($"CREATE PROCEDURE dbo.{keep} AS SELECT 1;");
            await Execute($"""
                CREATE USER [Caller] WITHOUT LOGIN;
                GRANT EXECUTE ON [{schema}].[{name}] TO [Caller];
                EXECUTE AS USER='Caller';
                EXEC [{schema}].[{name}];
                EXEC [{schema}].[{name}];
                REVERT;
                """);
            await using var verify=new SqlCommand("""
                SELECT COUNT(*) FROM sys.objects WHERE schema_id=SCHEMA_ID(N'DataLoadSimulation') AND type IN ('P','FN');
                """,connection);
            Assert.Equal(1,await verify.ExecuteScalarAsync());
            await using var unrelated=new SqlCommand($"EXEC dbo.{keep};",connection);
            Assert.Equal(1,await unrelated.ExecuteScalarAsync());

            async Task Execute(string statement){
                await using var command=new SqlCommand(statement,connection);
                await command.ExecuteNonQueryAsync();
            }
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task TpcCStockLevelAndStatisticsRoundTrip(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="TPC_C",Pooling=false,ApplicationIntent=ApplicationIntent.ReadOnly,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        await using var source=new SqlConnection(settings.ConnectionString);
        await source.OpenAsync();
        var schema=original.Schemas.Single(static item=>item.Name=="dbo");
        var stockLevel=schema.Routines.Single(static routine=>routine.Name=="slev");
        using var definition=new StringReader(stockLevel.Definition!);
        var parsed=new Microsoft.SqlServer.TransactSql.ScriptDom.TSql170Parser(true).Parse(definition,out var errors);
        Assert.Empty(errors);
        var body=Assert.Single(Assert.Single(Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript>(parsed).Batches).Statements);
        var differences=new List<string>();
        var model=SqlServerStockLevel.Read(stockLevel,Assert.IsAssignableFrom<Microsoft.SqlServer.TransactSql.ScriptDom.ProcedureStatementBody>(body),differences.Add);
        Assert.True(model is not null,string.Join(Environment.NewLine,differences));
        Assert.Equal(20,model!.HistoryLength);
        // 在庫照会が読む3表に絞り、元DBの別表や別倉庫を要求する外部キーは試験用定義から外す。
        var tables=schema.Tables.Where(static table=>table.Name is "district" or "order_line" or "stock")
            .Select(static table=>table with{ForeignKeys=[]}).ToArray();
        var fixture=new DatabaseCatalog("StockLevelRoundTrip",[new("dbo",tables,
            routines:schema.Routines.Where(static routine=>routine.Name is "slev" or "sp_updstats").ToArray())],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        Assert.Equal(2,generated.Routines.Count);
        Assert.All(generated.Routines,binding=>Assert.False(binding.IsStub,binding.CompilationDiagnostic));
        var typedSource=Assert.Single(generated.Files).Content;
        Assert.Matches(@"RestoreStockLevel\(\s*20\s*,",typedSource);
        Assert.Matches("""RestoreProcedureSequence\(\s*\[\s*\("sys",\s*"sp_updatestats"\)\s*\],\s*executeStatisticsAsDbo:\s*true\)""",typedSource);
        var target="Seamless_TpcStock_"+Guid.NewGuid().ToString("N");
        var work=Path.Combine(Path.GetTempPath(),target);
        var file=Path.Combine(work,"restore.sql");
        var context=new AssemblyLoadContext(nameof(TpcCStockLevelAndStatisticsRoundTrip),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[GeneratedDatabaseLoader.Options(
                work,generated.Tables,new Dictionary<string,DatabaseTableStorageOptions>(StringComparer.Ordinal))])!;
            using(var snapshot=database.BeginUnpublishedSnapshot()){snapshot.Complete();}
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            using(var populate=new SqlCommand("""
                INSERT dbo.district SELECT * FROM TPC_C.dbo.district WHERE d_w_id=1 AND d_id=1;
                DECLARE @next int=(SELECT d_next_o_id FROM dbo.district WHERE d_w_id=1 AND d_id=1);
                INSERT dbo.order_line SELECT * FROM TPC_C.dbo.order_line WHERE ol_w_id=1 AND ol_d_id=1 AND ol_o_id BETWEEN @next-24 AND @next-1;
                INSERT dbo.stock SELECT s.* FROM TPC_C.dbo.stock s
                    WHERE s.s_w_id=1 AND EXISTS(SELECT 1 FROM dbo.order_line l WHERE l.ol_i_id=s.s_i_id);
                IF COALESCE((SELECT execute_as_principal_id FROM sys.sql_modules WHERE object_id=OBJECT_ID(N'dbo.sp_updstats')),0)
                    <>DATABASE_PRINCIPAL_ID(N'dbo') THROW 51000,N'Unexpected procedure execution principal',1;
                CREATE USER RoundtripReader WITHOUT LOGIN;
                GRANT EXECUTE ON dbo.sp_updstats TO RoundtripReader;
                EXECUTE AS USER=N'RoundtripReader';
                BEGIN TRY
                    EXEC dbo.sp_updstats;
                END TRY
                BEGIN CATCH
                    REVERT;
                    THROW;
                END CATCH;
                REVERT;
                """,restored)){_=await populate.ExecuteNonQueryAsync();}
            foreach(var (district,threshold) in new[]{(1,0),(1,20),(1,101),(99,20)}){
                var expected=await Count(source,district,threshold);
                Assert.Equal(expected,await Count(restored,district,threshold));
                if(district==1&&threshold==101){Assert.True(expected>0);}
            }
            using var transaction=new SqlCommand("SELECT @@TRANCOUNT;",restored);
            Assert.Equal(0,await transaction.ExecuteScalarAsync());
            output.WriteLine("原本と4入力の在庫件数を照合し、限定ユーザーが dbo の統計更新手続きを呼べることを確認。");
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        static async Task<int> Count(SqlConnection connection,int district,int threshold){
            using var command=new SqlCommand("dbo.slev",connection){CommandType=CommandType.StoredProcedure};
            command.Parameters.Add("@st_w_id",SqlDbType.Int).Value=1;
            command.Parameters.Add("@st_d_id",SqlDbType.Int).Value=district;
            command.Parameters.Add("@threshold",SqlDbType.Int).Value=threshold;
            return Assert.IsType<int>(await command.ExecuteScalarAsync());
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task WideWorldImportersDwLargeSaleRestoresRowsAndConstraints(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImportersDW",Pooling=false,ApplicationIntent=ApplicationIntent.ReadOnly,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var app=original.Schemas.Single(static schema=>schema.Name=="Application");
        var sales=app.Routines.Single(static routine=>routine.Name=="Configuration_PopulateLargeSaleTable");
        using var source=new StringReader(sales.Definition!);
        var parsed=new Microsoft.SqlServer.TransactSql.ScriptDom.TSql170Parser(true).Parse(source,out var errors);
        Assert.Empty(errors);
        var statement=Assert.Single(Assert.Single(Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript>(parsed).Batches).Statements);
        var differences=new List<string>();
        var model=SqlServerLargeSalePopulation.Read(
            Assert.IsAssignableFrom<Microsoft.SqlServer.TransactSql.ScriptDom.ProcedureStatementBody>(statement),sales,differences.Add);
        Assert.True(model is not null,string.Join(Environment.NewLine,differences));
        var integration=original.Schemas.Single(static schema=>schema.Name=="Integration");
        var fixture=new DatabaseCatalog("LargeSaleRoundTrip",[
            new("Application",[],routines:app.Routines.Where(static routine=>routine.Name is
                "Configuration_PopulateLargeSaleTable" or "Configuration_ApplyPartitionedColumnstoreIndexing").ToArray()),
            new("Dimension",original.Schemas.Single(static schema=>schema.Name=="Dimension").Tables),
            new("Fact",original.Schemas.Single(static schema=>schema.Name=="Fact").Tables),
            new("Integration",integration.Tables.Where(static table=>table.Name=="Lineage").ToArray(),
                routines:integration.Routines.Where(static routine=>routine.Name is "PopulateDateDimensionForYear" or "GenerateDateDimensionColumns").ToArray())
        ],original.DefaultCollation){ImportedSqlSequences=original.ImportedSqlSequences};
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        Assert.All(generated.Routines,binding=>Assert.False(binding.IsStub,binding.CompilationDiagnostic));
        var target="Seamless_LargeSale_"+Guid.NewGuid().ToString("N");
        var work=Path.Combine(Path.GetTempPath(),target);
        var file=Path.Combine(work,"restore.sql");
        var context=new AssemblyLoadContext(nameof(WideWorldImportersDwLargeSaleRestoresRowsAndConstraints),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var extraFile=Path.Combine(directory,target+"_userdata.ndf");
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[GeneratedDatabaseLoader.Options(
                work,generated.Tables,new Dictionary<string,DatabaseTableStorageOptions>(StringComparer.Ordinal))])!;
            using(var snapshot=database.BeginUnpublishedSnapshot()){snapshot.Complete();}
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            using(var group=new SqlCommand($"ALTER DATABASE [{target}] ADD FILEGROUP [USERDATA];",master)){_=await group.ExecuteNonQueryAsync();}
            var escaped=extraFile.Replace("'","''",StringComparison.Ordinal);
            using(var physical=new SqlCommand($"ALTER DATABASE [{target}] ADD FILE (NAME=N'{target}_userdata',FILENAME=N'{escaped}',SIZE=8MB,FILEGROWTH=8MB) TO FILEGROUP [USERDATA];",master)){
                _=await physical.ExecuteNonQueryAsync();
            }
            await global::Seamless.Tests.SqlServerTestStorage.VerifyFilesAsync(master,target,directory);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            using var supports=new SqlCommand("SELECT CONVERT(int,SERVERPROPERTY(N'IsXTPSupported'));",restored);
            if(await supports.ExecuteScalarAsync() is not 1){output.WriteLine("列ストアの実行条件を満たさないため、手続きの作成まで確認。");return;}
            using var check=new SqlCommand("""
                SELECT TOP (1) * INTO #Original FROM WideWorldImportersDW.Fact.Sale WHERE [Invoice Date Key]>='20130101' ORDER BY [Sale Key];
                INSERT Dimension.[Date] SELECT d.* FROM WideWorldImportersDW.Dimension.[Date] d
                    WHERE d.[Date] IN (SELECT [Invoice Date Key] FROM #Original UNION SELECT [Delivery Date Key] FROM #Original);
                INSERT Dimension.City SELECT d.* FROM WideWorldImportersDW.Dimension.City d WHERE d.[City Key] IN (SELECT [City Key] FROM #Original);
                INSERT Dimension.Customer SELECT d.* FROM WideWorldImportersDW.Dimension.Customer d
                    WHERE d.[Customer Key] IN (SELECT [Customer Key] FROM #Original UNION SELECT [Bill To Customer Key] FROM #Original);
                INSERT Dimension.[Stock Item] SELECT d.* FROM WideWorldImportersDW.Dimension.[Stock Item] d WHERE d.[Stock Item Key] IN (SELECT [Stock Item Key] FROM #Original);
                INSERT Dimension.Employee SELECT d.* FROM WideWorldImportersDW.Dimension.Employee d WHERE d.[Employee Key] IN (SELECT [Salesperson Key] FROM #Original);
                INSERT Fact.Sale ([City Key],[Customer Key],[Bill To Customer Key],[Stock Item Key],[Invoice Date Key],[Delivery Date Key],
                    [Salesperson Key],[WWI Invoice ID],[Description],Package,Quantity,[Unit Price],[Tax Rate],[Total Excluding Tax],
                    [Tax Amount],Profit,[Total Including Tax],[Total Dry Items],[Total Chiller Items],[Lineage Key])
                    SELECT [City Key],[Customer Key],[Bill To Customer Key],[Stock Item Key],[Invoice Date Key],[Delivery Date Key],
                    [Salesperson Key],[WWI Invoice ID],[Description],Package,Quantity,[Unit Price],[Tax Rate],[Total Excluding Tax],
                    [Tax Amount],Profit,[Total Including Tax],[Total Dry Items],[Total Chiller Items],[Lineage Key] FROM #Original;
                DECLARE @status int;
                EXEC @status=Application.Configuration_PopulateLargeSaleTable 365;
                IF @status<>0 OR (SELECT COUNT(*) FROM Fact.Sale)<>366
                    OR (SELECT COUNT(*) FROM Fact.Sale WHERE [Invoice Date Key]>='20120101' AND [Invoice Date Key]<'20121231'
                        AND [Delivery Date Key]=DATEADD(day,1,[Invoice Date Key]))<>365
                    OR (SELECT COUNT(*) FROM Integration.Lineage WHERE [Table Name]=N'Sale' AND [Was Successful]=1 AND [Data Load Completed] IS NOT NULL)<>1
                    OR (SELECT COUNT(*) FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID(N'Fact.Sale') AND is_disabled=0 AND is_not_trusted=0)<>7
                    OR (SELECT COUNT(*) FROM sys.indexes WHERE object_id=OBJECT_ID(N'Fact.Sale') AND type=2 AND is_primary_key=0)<>6
                    OR NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'Fact.Sale') AND name=N'CCX_Fact_Sale' AND type=5)
                    OR @@TRANCOUNT<>0 THROW 51000,N'Sale population, lineage, indexes or keys do not match.',1;
                """,restored){CommandTimeout=120};
            _=await check.ExecuteNonQueryAsync();
            output.WriteLine("期間内の365行の生成、取り込み履歴、外部キー7件と副索引6件を照合。");
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
            using var exists=new SqlCommand("SELECT CONVERT(int,file_exists) FROM sys.dm_os_file_exists(@file);",master);
            exists.Parameters.AddWithValue("@file",extraFile);
            Assert.Equal(0,await exists.ExecuteScalarAsync());
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task WideWorldImportersDwInMemoryRestoresStagingTablesAndPreservesRowsOnRerun(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImportersDW",Pooling=false,ApplicationIntent=ApplicationIntent.ReadOnly,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var routine=original.Schemas.Single(static schema=>schema.Name=="Application").Routines
            .Single(static item=>item.Name=="Configuration_EnableInMemory");
        using var text=new StringReader(routine.Definition!);
        var parsed=new Microsoft.SqlServer.TransactSql.ScriptDom.TSql170Parser(true).Parse(text,out var errors);
        Assert.Empty(errors);
        var statement=Assert.Single(Assert.Single(Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript>(parsed).Batches).Statements);
        var differences=new List<string>();
        var plan=SqlServerInMemoryConfiguration.Read(
            Assert.IsAssignableFrom<Microsoft.SqlServer.TransactSql.ScriptDom.ProcedureStatementBody>(statement),routine,differences.Add);
        Assert.True(plan is not null,string.Join(Environment.NewLine,differences));
        Assert.Equal(12,plan!.Tables.Length);
        var fixture=new DatabaseCatalog("InMemoryRoundTrip",[new("Application",[],routines:[routine])],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        var binding=Assert.Single(generated.Routines);
        Assert.False(binding.IsStub,binding.CompilationDiagnostic);
        var target="Seamless_Xtp_"+Guid.NewGuid().ToString("N");
        var work=Path.Combine(Path.GetTempPath(),target);
        var file=Path.Combine(work,"restore.sql");
        var context=new AssemblyLoadContext(nameof(WideWorldImportersDwInMemoryRestoresStagingTablesAndPreservesRowsOnRerun),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=Path.Combine(await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master),target);
        const string dataStem="WideWorldImportersDW";
        Directory.CreateDirectory(directory);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[GeneratedDatabaseLoader.Options(
                work,generated.Tables,new Dictionary<string,DatabaseTableStorageOptions>(StringComparer.Ordinal))])!;
            using(var snapshot=database.BeginUnpublishedSnapshot()){snapshot.Complete();}
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation,dataStem);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            using var available=new SqlCommand("SELECT CONVERT(int,SERVERPROPERTY(N'IsXTPSupported'));",restored);
            if(await available.ExecuteScalarAsync() is 0){
                var notices=new List<string>();
                restored.InfoMessage+=(_,args)=>notices.Add(args.Message);
                using var warn=new SqlCommand("EXEC Application.Configuration_EnableInMemory;",restored);
                _=await warn.ExecuteNonQueryAsync();
                Assert.Equal(plan.UnsupportedNotice,Assert.Single(notices));
                output.WriteLine("メモリ最適化未対応のエディション。警告経路を確認。");
                return;
            }
            using(var initialize=new SqlCommand("""
                EXEC(N'CREATE SCHEMA [Integration];');
                CREATE TABLE Integration.PaymentMethod_Staging (OldMarker int NOT NULL);
                INSERT Integration.PaymentMethod_Staging VALUES (999);
                EXEC Application.Configuration_EnableInMemory;
                """,restored){CommandTimeout=120}){
                _=await initialize.ExecuteNonQueryAsync();
            }
            using var check=new SqlCommand("""
                IF NOT EXISTS (SELECT 1 FROM sys.filegroups WHERE name=N'WWIDW_InMemory_Data' AND type=N'FX')
                    OR NOT EXISTS (SELECT 1 FROM sys.databases WHERE database_id=DB_ID() AND is_memory_optimized_elevate_to_snapshot_on=1)
                    THROW 51000,N'In-Memory OLTP database settings were not restored.',1;
                IF (SELECT COUNT(*) FROM sys.tables WHERE schema_id=SCHEMA_ID(N'Integration')
                        AND is_memory_optimized=1 AND durability_desc=N'SCHEMA_ONLY')<>12
                    OR COL_LENGTH(N'Integration.PaymentMethod_Staging',N'OldMarker') IS NOT NULL
                    THROW 51000,N'Staging table conversion was incomplete.',1;
                IF NOT EXISTS (SELECT 1 FROM sys.indexes i JOIN sys.index_columns k ON k.object_id=i.object_id AND k.index_id=i.index_id
                    JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id
                    WHERE i.object_id=OBJECT_ID(N'Integration.TransactionType_Staging') AND i.name=N'PK_Integration_Transaction_Type_Staging'
                        AND i.is_primary_key=1 AND k.key_ordinal=1 AND c.name=N'Transaction Type Staging Key')
                    THROW 51000,N'Transaction type primary key points to a different column.',1;
                INSERT Integration.PaymentMethod_Staging ([WWI Payment Method ID],[Payment Method],[Valid From],[Valid To])
                    VALUES (73,N'Registration',CONVERT(datetime2(7),'2016-01-01'),CONVERT(datetime2(7),'2017-01-01'));
                EXEC Application.Configuration_EnableInMemory;
                IF NOT EXISTS (SELECT 1 FROM Integration.PaymentMethod_Staging
                    WHERE [Payment Method Staging Key]=1 AND [WWI Payment Method ID]=73 AND [Payment Method]=N'Registration')
                    THROW 51000,N'Re-running the procedure removed an existing in-memory row.',1;
                """,restored){CommandTimeout=120};
            _=await check.ExecuteNonQueryAsync();
            output.WriteLine("メモリ最適化ステージング表12件、ファイルグループ、主キー、再実行後の行を確認。");
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory,dataStem);
            Directory.Delete(directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task WideWorldImportersDwEnterpriseConfigurationRestoresProcedureOrder(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImportersDW",Pooling=false,ApplicationIntent=ApplicationIntent.ReadOnly,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var routine=original.Schemas.Single(static schema=>schema.Name=="Application").Routines
            .Single(static item=>item.Name=="Configuration_ConfigureForEnterpriseEdition");
        var fixture=new DatabaseCatalog("EnterpriseRoundTrip",[new("Application",[],routines:[routine])],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        var binding=Assert.Single(generated.Routines);
        Assert.False(binding.IsStub,binding.CompilationDiagnostic);
        Assert.Matches("""RestoreProcedureSequence\(\s*\[\s*\("Application",\s*"Configuration_ApplyPartitionedColumnstoreIndexing"\)""",
            Assert.Single(generated.Files).Content);
        var target="Seamless_Enterprise_"+Guid.NewGuid().ToString("N");
        var work=Path.Combine(Path.GetTempPath(),target);
        var file=Path.Combine(work,"restore.sql");
        var context=new AssemblyLoadContext(nameof(WideWorldImportersDwEnterpriseConfigurationRestoresProcedureOrder),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[GeneratedDatabaseLoader.Options(
                work,generated.Tables,new Dictionary<string,DatabaseTableStorageOptions>(StringComparer.Ordinal))])!;
            using(var snapshot=database.BeginUnpublishedSnapshot()){snapshot.Complete();}
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            using var check=new SqlCommand("""
                CREATE TABLE #Calls (Position int IDENTITY PRIMARY KEY, Routine sysname NOT NULL);
                EXEC(N'CREATE PROCEDURE Application.Configuration_ApplyPartitionedColumnstoreIndexing AS
                    INSERT #Calls(Routine) VALUES (N''Columnstore''); RETURN 7;');
                EXEC(N'CREATE PROCEDURE Application.Configuration_EnableInMemory AS
                    INSERT #Calls(Routine) VALUES (N''InMemory''); RETURN 8;');
                EXEC(N'CREATE PROCEDURE Application.Configuration_ApplyPolybase AS
                    INSERT #Calls(Routine) VALUES (N''Polybase''); RETURN 9;');
                DECLARE @status int;
                EXEC @status=Application.Configuration_ConfigureForEnterpriseEdition;
                IF @status<>0 OR (SELECT COUNT(*) FROM #Calls)<>3
                    OR NOT EXISTS (SELECT 1 FROM #Calls WHERE Position=1 AND Routine=N'Columnstore')
                    OR NOT EXISTS (SELECT 1 FROM #Calls WHERE Position=2 AND Routine=N'InMemory')
                    OR NOT EXISTS (SELECT 1 FROM #Calls WHERE Position=3 AND Routine=N'Polybase')
                    THROW 51000,N'Unexpected procedure order or return status.',1;
                """,restored);
            _=await check.ExecuteNonQueryAsync();
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task WideWorldImportersDwPolybasePreservesDefinitionsAndUninstalledNotice(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImportersDW",Pooling=false,ApplicationIntent=ApplicationIntent.ReadOnly,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var routine=original.Schemas.Single(static schema=>schema.Name=="Application").Routines
            .Single(static item=>item.Name=="Configuration_ApplyPolybase");
        using var text=new StringReader(routine.Definition!);
        var parsed=new Microsoft.SqlServer.TransactSql.ScriptDom.TSql170Parser(true).Parse(text,out var errors);
        Assert.Empty(errors);
        var statement=Assert.Single(Assert.Single(Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript>(parsed).Batches).Statements);
        var plan=Assert.IsType<SqlServerPolybaseConfiguration>(SqlServerPolybaseConfiguration.Read(
            Assert.IsAssignableFrom<Microsoft.SqlServer.TransactSql.ScriptDom.ProcedureStatementBody>(statement),routine));
        Assert.Equal(5,plan.Columns.Length);
        Assert.Equal(4,plan.RejectCount);
        Assert.Equal(",",plan.Terminator);
        var fixture=new DatabaseCatalog("PolybaseRoundTrip",[new("Application",[],routines:[routine])],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        var binding=Assert.Single(generated.Routines);
        Assert.False(binding.IsStub,binding.CompilationDiagnostic);
        var target="Seamless_Polybase_"+Guid.NewGuid().ToString("N");
        var work=Path.Combine(Path.GetTempPath(),target);
        var file=Path.Combine(work,"restore.sql");
        var context=new AssemblyLoadContext(nameof(WideWorldImportersDwPolybasePreservesDefinitionsAndUninstalledNotice),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[GeneratedDatabaseLoader.Options(
                work,generated.Tables,new Dictionary<string,DatabaseTableStorageOptions>(StringComparer.Ordinal))])!;
            using(var snapshot=database.BeginUnpublishedSnapshot()){snapshot.Complete();}
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            using var installed=new SqlCommand("SELECT CONVERT(int,SERVERPROPERTY(N'IsPolybaseInstalled'));",restored);
            if(await installed.ExecuteScalarAsync() is 0){
                var notices=new List<string>();
                restored.InfoMessage+=(_,eventArgs)=>notices.Add(eventArgs.Message);
                using var execute=new SqlCommand("Application.Configuration_ApplyPolybase",restored){CommandType=CommandType.StoredProcedure};
                execute.Parameters.Add("@status",SqlDbType.Int).Direction=ParameterDirection.ReturnValue;
                _=await execute.ExecuteNonQueryAsync();
                Assert.Equal(0,execute.Parameters["@status"].Value);
                Assert.Equal(plan.UninstalledNotice,Assert.Single(notices));
                using var external=new SqlCommand("SELECT COUNT(*) FROM sys.external_tables;",restored);
                Assert.Equal(0,await external.ExecuteScalarAsync());
                output.WriteLine("未導入の警告、戻り値0、外部表0件を確認。外部接続を作る分岐は未実行。");
            }else{output.WriteLine("外部接続を作る分岐は未実行。外部DDLの構文と復元手続きの作成を確認。");}
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task WideWorldImportersDwStagedFactsPreserveLookupIntervalsAndReplacement(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImportersDW",Pooling=false,ApplicationIntent=ApplicationIntent.ReadOnly,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var names=new[]{"Movement","Order","Purchase","Sale","StockHolding","Transaction"};
        var integration=original.Schemas.Single(static schema=>schema.Name=="Integration");
        var dimension=original.Schemas.Single(static schema=>schema.Name=="Dimension");
        var fact=original.Schemas.Single(static schema=>schema.Name=="Fact");
        var reseed=original.Schemas.Single(static schema=>schema.Name=="Application").Routines
            .Single(static routine=>routine.Name=="Configuration_ReseedETL");
        var routines=names.Select(name=>integration.Routines.Single(routine=>routine.Name=="MigrateStaged"+name+"Data"))
            .Append(integration.Routines.Single(static routine=>routine.Name=="GetLineageKey")).ToArray();
        var staging=names.Select(name=>name+"_Staging").Append("Lineage").Append("ETL Cutoff").ToHashSet(StringComparer.Ordinal);
        var facts=new[]{"Movement","Order","Purchase","Sale","Stock Holding","Transaction"}.ToHashSet(StringComparer.Ordinal);
        var fixture=new DatabaseCatalog("StagedFactRoundTrip",[
            new("Dimension",dimension.Tables),new("Fact",fact.Tables.Where(table=>facts.Contains(table.Name)).ToArray()),
            new("Integration",integration.Tables.Where(table=>staging.Contains(table.Name)).ToArray(),routines:routines),
            new("Application",[],routines:[reseed])
        ],original.DefaultCollation){ImportedSqlSequences=original.ImportedSqlSequences};
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        Assert.Equal(routines.Length+1,generated.Routines.Count);
        Assert.All(generated.Routines,binding=>Assert.False(binding.IsStub,binding.SourceName+": "+binding.CompilationDiagnostic));
        Assert.Matches("""RestoreLineageAllocation\(\s*"Lineage"\s*,\s*"[^"]+"\s*,""",Assert.Single(generated.Files).Content);
        var target="Seamless_StagedFact_"+Guid.NewGuid().ToString("N");
        var work=Path.Combine(Path.GetTempPath(),target);
        var file=Path.Combine(work,"restore.sql");
        var context=new AssemblyLoadContext(nameof(WideWorldImportersDwStagedFactsPreserveLookupIntervalsAndReplacement),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[GeneratedDatabaseLoader.Options(
                work,generated.Tables,new Dictionary<string,DatabaseTableStorageOptions>(StringComparer.Ordinal))])!;
            using(var snapshot=database.BeginUnpublishedSnapshot()){snapshot.Complete();}
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            using var verify=new SqlCommand("""
                DECLARE @start datetime2(7)='20200101', @boundary datetime2(7)='20200201', @end datetime2(7)='20210101';
                INSERT Integration.Lineage ([Data Load Started],[Table Name],[Data Load Completed],[Was Successful],[Source System Cutoff Time])
                    VALUES (@start,N'Purchase',NULL,0,@end),(@start,N'Stock Holding',NULL,0,@end);
                DECLARE @originalLineage int=(SELECT MIN([Lineage Key]) FROM Integration.Lineage);
                INSERT Integration.[ETL Cutoff] VALUES (N'Purchase',@start),(N'Stock Holding',@start);
                INSERT Dimension.[Date] SELECT * FROM WideWorldImportersDW.Integration.GenerateDateDimensionColumns(CONVERT(date,@boundary));
                INSERT Dimension.Supplier VALUES (200,77,N'Supplier',N'Category',N'Contact',NULL,0,N'0',@start,@end,@originalLineage);
                INSERT Dimension.[Stock Item]
                    SELECT fixture.[Key],fixture.[Id],N'Item',N'Color',N'Pack',N'Pack',N'Brand',N'Size',0,1,0,NULL,0,1,NULL,1,NULL,
                        fixture.[From],fixture.[To],@originalLineage
                    FROM (VALUES (100,42,@start,@boundary),(101,42,@boundary,@end),(0,-1,@start,@end)) fixture([Key],[Id],[From],[To]);
                INSERT Fact.Purchase ([Date Key],[Supplier Key],[Stock Item Key],[WWI Purchase Order ID],[Ordered Outers],
                    [Ordered Quantity],[Received Outers],Package,[Is Order Finalized],[Lineage Key])
                    VALUES (@boundary,200,101,1,1,1,1,N'old',0,@originalLineage),(@boundary,200,101,99,1,1,1,N'kept',0,@originalLineage);
                INSERT Integration.Purchase_Staging ([Date Key],[WWI Purchase Order ID],[Ordered Outers],[Ordered Quantity],
                    [Received Outers],Package,[Is Order Finalized],[WWI Supplier ID],[WWI Stock Item ID],[Last Modified When])
                    VALUES (@boundary,1,1,1,1,N'new',0,77,42,@boundary);
                INSERT Fact.[Stock Holding] ([Stock Item Key],[Quantity On Hand],[Bin Location],[Last Stocktake Quantity],
                    [Last Cost Price],[Reorder Level],[Target Stock Level],[Lineage Key]) VALUES (100,99,N'old',1,1,1,1,@originalLineage);
                INSERT Integration.StockHolding_Staging ([Quantity On Hand],[Bin Location],[Last Stocktake Quantity],
                    [Last Cost Price],[Reorder Level],[Target Stock Level],[WWI Stock Item ID]) VALUES (3,N'latest',1,1,1,1,42),(4,N'missing',1,1,1,1,999);
                DECLARE @status int;
                EXEC @status=Integration.MigrateStagedPurchaseData;
                IF @status<>0 OR NOT EXISTS(SELECT 1 FROM Fact.Purchase WHERE [WWI Purchase Order ID]=1 AND [Stock Item Key]=100 AND Package=N'new')
                    OR (SELECT COUNT(*) FROM Fact.Purchase)<>2 OR NOT EXISTS(SELECT 1 FROM Fact.Purchase WHERE [WWI Purchase Order ID]=99 AND Package=N'kept')
                    THROW 51000,N'Invalid purchase replacement or interval',1;
                EXEC @status=Integration.MigrateStagedStockHoldingData;
                IF @status<>0 OR (SELECT COUNT(*) FROM Fact.[Stock Holding])<>2
                    OR NOT EXISTS(SELECT 1 FROM Fact.[Stock Holding] WHERE [Stock Item Key]=101 AND [Quantity On Hand]=3)
                    OR NOT EXISTS(SELECT 1 FROM Fact.[Stock Holding] WHERE [Stock Item Key]=0 AND [Quantity On Hand]=4)
                    OR EXISTS(SELECT 1 FROM Integration.[ETL Cutoff] WHERE [Cutoff Time]<>@end)
                    THROW 51000,N'Invalid stock replacement or cutoff',1;
                UPDATE Integration.StockHolding_Staging SET [Stock Item Key]=NULL;

                DECLARE @cutoff datetime2(7)=DATEADD(nanosecond,100,@end);
                CREATE TABLE #Allocated (LineageKey int);
                INSERT #Allocated EXEC @status=Integration.GetLineageKey @TableName=N'Movement', @NewCutoffTime=@cutoff;
                DECLARE @allocated int=(SELECT LineageKey FROM #Allocated);
                IF @status<>0 OR (SELECT COUNT(*) FROM #Allocated)<>1 OR NOT EXISTS(
                    SELECT 1 FROM Integration.Lineage WHERE [Lineage Key]=@allocated AND [Table Name]=N'Movement'
                        AND [Data Load Completed] IS NULL AND [Was Successful]=0 AND [Source System Cutoff Time]=@cutoff)
                    THROW 51000,N'Invalid lineage allocation',1;
                INSERT Integration.[ETL Cutoff] VALUES (N'Movement',@start);
                INSERT Dimension.Customer SELECT TOP(1) * FROM WideWorldImportersDW.Dimension.Customer ORDER BY [Customer Key] DESC;
                INSERT Dimension.[Transaction Type] SELECT TOP(1) * FROM WideWorldImportersDW.Dimension.[Transaction Type] ORDER BY [Transaction Type Key] DESC;
                UPDATE Dimension.Customer SET [Valid From]=@start,[Valid To]=@end;
                UPDATE Dimension.[Transaction Type] SET [Valid From]=@start,[Valid To]=@end;
                DECLARE @customer int=(SELECT [Customer Key] FROM Dimension.Customer), @customerId int=(SELECT [WWI Customer ID] FROM Dimension.Customer),
                    @transaction int=(SELECT [Transaction Type Key] FROM Dimension.[Transaction Type]), @transactionId int=(SELECT [WWI Transaction Type ID] FROM Dimension.[Transaction Type]);
                INSERT Fact.Movement ([Date Key],[Stock Item Key],[Customer Key],[Supplier Key],[Transaction Type Key],
                    [WWI Stock Item Transaction ID],Quantity,[Lineage Key]) VALUES (@boundary,101,@customer,200,@transaction,10,1,@originalLineage);
                DECLARE @movement int=(SELECT [Movement Key] FROM Fact.Movement);
                INSERT Integration.Movement_Staging ([Date Key],[WWI Stock Item Transaction ID],Quantity,[WWI Stock Item ID],
                    [WWI Customer ID],[WWI Supplier ID],[WWI Transaction Type ID],[Last Modifed When])
                    VALUES (@boundary,10,20,42,@customerId,77,@transactionId,@boundary),(@boundary,11,30,42,@customerId,77,@transactionId,@boundary);
                EXEC @status=Integration.MigrateStagedMovementData;
                IF @status<>0 OR (SELECT COUNT(*) FROM Fact.Movement)<>2
                    OR NOT EXISTS(SELECT 1 FROM Fact.Movement WHERE [WWI Stock Item Transaction ID]=10 AND [Movement Key]=@movement AND Quantity=20 AND [Stock Item Key]=100 AND [Lineage Key]=@allocated)
                    OR NOT EXISTS(SELECT 1 FROM Fact.Movement WHERE [WWI Stock Item Transaction ID]=11 AND Quantity=30 AND [Stock Item Key]=100 AND [Lineage Key]=@allocated)
                    OR (SELECT [Cutoff Time] FROM Integration.[ETL Cutoff] WHERE [Table Name]=N'Movement')<>@cutoff
                    THROW 51000,N'Invalid movement merge',1;
                """,restored);
            _=await verify.ExecuteNonQueryAsync();
            using var missing=new SqlCommand("EXEC Integration.MigrateStagedStockHoldingData;",restored);
            Assert.Equal(515,(await Assert.ThrowsAsync<SqlException>(()=>missing.ExecuteNonQueryAsync())).Number);
            using var rollback=new SqlCommand("""
                SELECT COUNT(*) FROM Fact.[Stock Holding];
                SELECT COUNT(*) FROM Integration.StockHolding_Staging WHERE [Stock Item Key] IS NULL;
                SELECT @@TRANCOUNT;
                """,restored);
            await using(var result=await rollback.ExecuteReaderAsync()){
                foreach(var expected in new[]{2,2,0}){
                    Assert.True(await result.ReadAsync());
                    Assert.Equal(expected,result.GetInt32(0));
                    _=await result.NextResultAsync();
                }
            }
            using var reset=new SqlCommand("""
                EXEC [Application].Configuration_ReseedETL;
                EXEC [Application].Configuration_ReseedETL;
                IF EXISTS(SELECT 1 FROM Fact.Movement) OR EXISTS(SELECT 1 FROM Fact.[Order]) OR EXISTS(SELECT 1 FROM Fact.Purchase)
                    OR EXISTS(SELECT 1 FROM Fact.Sale) OR EXISTS(SELECT 1 FROM Fact.[Stock Holding]) OR EXISTS(SELECT 1 FROM Fact.[Transaction])
                    THROW 51000,N'Fact tables were not cleared',1;
                IF (SELECT COUNT(*) FROM Dimension.City)<>1 OR NOT EXISTS(SELECT 1 FROM Dimension.City WHERE [City Key]=0 AND City=N'Unknown' AND Location IS NULL)
                    OR (SELECT COUNT(*) FROM Dimension.Customer)<>1 OR NOT EXISTS(SELECT 1 FROM Dimension.Customer WHERE [Customer Key]=0 AND Customer=N'Unknown')
                    OR (SELECT COUNT(*) FROM Dimension.Employee)<>1 OR NOT EXISTS(SELECT 1 FROM Dimension.Employee WHERE [Employee Key]=0 AND Employee=N'Unknown')
                    OR (SELECT COUNT(*) FROM Dimension.[Payment Method])<>1 OR NOT EXISTS(SELECT 1 FROM Dimension.[Payment Method] WHERE [Payment Method Key]=0 AND [Payment Method]=N'Unknown')
                    OR (SELECT COUNT(*) FROM Dimension.[Stock Item])<>1 OR NOT EXISTS(SELECT 1 FROM Dimension.[Stock Item] WHERE [Stock Item Key]=0 AND [Stock Item]=N'Unknown'
                        AND [Valid From]='20130101' AND [Valid To]='99991231 23:59:59.9999999' AND [Lineage Key]=0)
                    OR (SELECT COUNT(*) FROM Dimension.Supplier)<>1 OR NOT EXISTS(SELECT 1 FROM Dimension.Supplier WHERE [Supplier Key]=0 AND Supplier=N'Unknown')
                    OR (SELECT COUNT(*) FROM Dimension.[Transaction Type])<>1 OR NOT EXISTS(SELECT 1 FROM Dimension.[Transaction Type] WHERE [Transaction Type Key]=0 AND [Transaction Type]=N'Unknown')
                    THROW 51000,N'Dimension seed rows were not restored',1;
                IF (SELECT COUNT(*) FROM Integration.[ETL Cutoff])<>3 OR EXISTS(SELECT 1 FROM Integration.[ETL Cutoff] WHERE [Cutoff Time]<>'20121231')
                    OR (SELECT COUNT(*) FROM Integration.Lineage)<>3 OR (SELECT COUNT(*) FROM Integration.Movement_Staging)<>2
                    OR (SELECT COUNT(*) FROM Dimension.[Date])<>1 OR @@TRANCOUNT<>0
                    THROW 51000,N'Unexpected scope or cutoff',1;
                """,restored);
            _=await reset.ExecuteNonQueryAsync();
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task WideWorldImportersDwStagedDimensionsPreserveHistoryAndRollback(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImportersDW",Pooling=false,ApplicationIntent=ApplicationIntent.ReadOnly,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var names=new[]{"City","Customer","Employee","PaymentMethod","StockItem","Supplier","TransactionType"};
        var integration=original.Schemas.Single(static schema=>schema.Name=="Integration");
        var dimension=original.Schemas.Single(static schema=>schema.Name=="Dimension");
        var routines=names.Select(name=>integration.Routines.Single(routine=>routine.Name=="MigrateStaged"+name+"Data")).ToArray();
        var programs=routines.Select(routine=>{
            using var reader=new StringReader(routine.Definition!);
            var script=new Microsoft.SqlServer.TransactSql.ScriptDom.TSql170Parser(true).Parse(reader,out var errors);
            Assert.Empty(errors);
            var statement=Assert.Single(Assert.Single(Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript>(script).Batches).Statements);
            var body=Assert.IsAssignableFrom<Microsoft.SqlServer.TransactSql.ScriptDom.ProcedureStatementBody>(statement);
            return Assert.IsType<SqlServerStagedDimensionMigration>(SqlServerStagedDimensionMigration.Read(body,routine));
        }).ToArray();
        var integrationTables=programs.Select(static program=>program.StagingTable).Append("Lineage").Append("ETL Cutoff").ToHashSet(StringComparer.Ordinal);
        var dimensionTables=programs.Select(static program=>program.DimensionTable).ToHashSet(StringComparer.Ordinal);
        var fixture=new DatabaseCatalog("StagedDimensionRoundTrip",[
            new("Dimension",dimension.Tables.Where(table=>dimensionTables.Contains(table.Name)).ToArray()),
            new("Integration",integration.Tables.Where(table=>integrationTables.Contains(table.Name)).ToArray(),routines:routines)
        ],original.DefaultCollation){ImportedSqlSequences=original.ImportedSqlSequences};
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        Assert.Equal(names.Length,generated.Routines.Count);
        Assert.All(generated.Routines,binding=>Assert.False(binding.IsStub,binding.CompilationDiagnostic));
        var target="Seamless_StagedDimension_"+Guid.NewGuid().ToString("N");
        var work=Path.Combine(Path.GetTempPath(),target);
        var file=Path.Combine(work,"restore.sql");
        var context=new AssemblyLoadContext(nameof(WideWorldImportersDwStagedDimensionsPreserveHistoryAndRollback),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[GeneratedDatabaseLoader.Options(
                work,generated.Tables,new Dictionary<string,DatabaseTableStorageOptions>(StringComparer.Ordinal))])!;
            using(var snapshot=database.BeginUnpublishedSnapshot()){snapshot.Complete();}
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            using var verify=new SqlCommand("""
                DECLARE @open datetime2(7)='99991231 23:59:59.9999999', @start datetime2(7)='20190101',
                    @old datetime2(7)='20200101', @new datetime2(7)='20200201', @cutoff datetime2(7)='20200301';
                INSERT Integration.Lineage ([Data Load Started],[Table Name],[Data Load Completed],[Was Successful],[Source System Cutoff Time])
                    VALUES (@start,N'Payment Method',NULL,0,@old),(@start,N'Payment Method',NULL,0,@cutoff);
                DECLARE @lineage int=(SELECT MAX([Lineage Key]) FROM Integration.Lineage);
                INSERT Integration.[ETL Cutoff] VALUES (N'Payment Method',@old);
                INSERT Dimension.[Payment Method] ([WWI Payment Method ID],[Payment Method],[Valid From],[Valid To],[Lineage Key])
                    VALUES (42,N'before',@start,@open,@lineage),(43,N'untouched',@start,@open,@lineage);
                INSERT Integration.PaymentMethod_Staging ([WWI Payment Method ID],[Payment Method],[Valid From],[Valid To])
                    VALUES (42,N'last',@new,@open),(42,N'middle',@old,@new);
                DECLARE @status int;
                EXEC @status=Integration.MigrateStagedPaymentMethodData;
                IF @status<>0 OR @@TRANCOUNT<>0 THROW 51000,N'Unexpected status',1;
                IF NOT EXISTS(SELECT 1 FROM Dimension.[Payment Method] WHERE [Payment Method]=N'before' AND [Valid To]=@old)
                    OR (SELECT COUNT(*) FROM Dimension.[Payment Method] WHERE [WWI Payment Method ID]=42)<>3
                    OR NOT EXISTS(SELECT 1 FROM Dimension.[Payment Method] WHERE [Payment Method]=N'middle' AND [Valid From]=@old AND [Valid To]=@new AND [Lineage Key]=@lineage)
                    OR NOT EXISTS(SELECT 1 FROM Dimension.[Payment Method] WHERE [Payment Method]=N'last' AND [Valid From]=@new AND [Valid To]=@open AND [Lineage Key]=@lineage)
                    THROW 51000,N'Invalid history',1;
                IF NOT EXISTS(SELECT 1 FROM Integration.Lineage WHERE [Lineage Key]=@lineage AND [Was Successful]=1 AND [Data Load Completed] IS NOT NULL)
                    OR NOT EXISTS(SELECT 1 FROM Integration.Lineage WHERE [Lineage Key]<>@lineage AND [Data Load Completed] IS NULL)
                    OR (SELECT [Cutoff Time] FROM Integration.[ETL Cutoff] WHERE [Table Name]=N'Payment Method')<>@cutoff
                    THROW 51000,N'Invalid lineage or cutoff',1;
                UPDATE Integration.Lineage SET [Data Load Completed]=SYSDATETIME() WHERE [Data Load Completed] IS NULL;
                DELETE FROM Integration.PaymentMethod_Staging;
                INSERT Integration.PaymentMethod_Staging ([WWI Payment Method ID],[Payment Method],[Valid From],[Valid To])
                    VALUES (43,N'failed',@new,@open);
                """,restored);
            _=await verify.ExecuteNonQueryAsync();
            using var missing=new SqlCommand("EXEC Integration.MigrateStagedPaymentMethodData;",restored);
            Assert.Equal(515,(await Assert.ThrowsAsync<SqlException>(()=>missing.ExecuteNonQueryAsync())).Number);
            using var rollback=new SqlCommand("""
                SELECT COUNT(*) FROM Dimension.[Payment Method]
                WHERE [WWI Payment Method ID]=43 AND [Payment Method]=N'untouched' AND [Valid To]='99991231 23:59:59.9999999';
                SELECT COUNT(*) FROM Dimension.[Payment Method] WHERE [Payment Method]=N'failed';
                SELECT @@TRANCOUNT;
                """,restored);
            await using var result=await rollback.ExecuteReaderAsync();
            foreach(var expected in new[]{1,0,0}){
                Assert.True(await result.ReadAsync());
                Assert.Equal(expected,result.GetInt32(0));
                _=await result.NextResultAsync();
            }
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task WideWorldImportersDwDateDimensionReturnsTheOriginalColumnsAndValues(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImportersDW",Pooling=false,ApplicationIntent=ApplicationIntent.ReadOnly,
        };
        var source=settings.ConnectionString;
        var original=await new SqlServerCatalogReader(source).ReadForTransferAsync();
        var routines=original.Schemas.Single(static schema=>schema.Name=="Integration").Routines
            .Where(static item=>item.Name is "GenerateDateDimensionColumns" or "PopulateDateDimensionForYear").ToArray();
        Assert.Equal(2,routines.Length);
        var dateTable=original.Schemas.Single(static schema=>schema.Name=="Dimension").Tables.Single(static table=>table.Name=="Date");
        var fixture=new DatabaseCatalog("DateDimensionRoundTrip",[new("Dimension",[dateTable]),new("Integration",[],routines:routines)],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        Assert.Equal(2,generated.Routines.Count);
        Assert.All(generated.Routines,binding=>Assert.False(binding.IsStub,binding.CompilationDiagnostic));
        Assert.Contains("RestoreDateDimensionPopulation",Assert.Single(generated.Files).Content,StringComparison.Ordinal);
        var target="Seamless_DateDimension_"+Guid.NewGuid().ToString("N");
        var work=Path.Combine(Path.GetTempPath(),target);
        var file=Path.Combine(work,"restore.sql");
        var context=new AssemblyLoadContext(nameof(WideWorldImportersDwDateDimensionReturnsTheOriginalColumnsAndValues),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[GeneratedDatabaseLoader.Options(
                work,generated.Tables,new Dictionary<string,DatabaseTableStorageOptions>(StringComparer.Ordinal))])!;
            using(var snapshot=database.BeginUnpublishedSnapshot()){snapshot.Complete();}
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            await using var origin=new SqlConnection(source);
            await origin.OpenAsync();
            foreach(var language in new[]{"us_english","Japanese"}){
                foreach(var date in new DateTime?[]{null,new(2020,12,31),new(2021,1,1),new(2020,2,29),new(2020,10,31),new(2020,11,1)}){
                    var before=await Read(origin,language,date);
                    var after=await Read(restored,language,date);
                    Assert.Equal(before.Columns,after.Columns);
                    Assert.Equal(before.Values,after.Values);
                }
            }
            using var verify=new SqlCommand("""
                SET LANGUAGE us_english;
                INSERT Dimension.[Date] SELECT * FROM Integration.GenerateDateDimensionColumns(CONVERT(date,'20200229',112));
                UPDATE Dimension.[Date] SET [Day]=N'kept' WHERE [Date]=CONVERT(date,'20200229',112);
                DECLARE @first int, @second int;
                EXEC @first=Integration.PopulateDateDimensionForYear @YearNumber=2020;
                EXEC @second=Integration.PopulateDateDimensionForYear @YearNumber=2020;
                IF @first<>0 OR @second<>0 OR @@TRANCOUNT<>0 THROW 51000,N'Invalid return status or open transaction',1;
                IF (SELECT COUNT(*) FROM Dimension.[Date])<>366 THROW 51000,N'Incomplete leap year',1;
                IF NOT EXISTS(SELECT 1 FROM Dimension.[Date] WHERE [Date]=CONVERT(date,'20200229',112) AND [Day]=N'kept')
                    THROW 51000,N'The existing day was changed',1;
                ;WITH Dates AS (
                    SELECT CONVERT(date,'20200101',112) AS [Date]
                    UNION ALL SELECT DATEADD(day,1,[Date]) FROM Dates WHERE [Date]<CONVERT(date,'20201231',112)
                )
                SELECT COUNT(*) FROM (
                    SELECT original.* FROM Dates CROSS APPLY WideWorldImportersDW.Integration.GenerateDateDimensionColumns(Dates.[Date]) original
                    WHERE Dates.[Date]<>CONVERT(date,'20200229',112)
                    EXCEPT SELECT * FROM Dimension.[Date]
                ) differences OPTION(MAXRECURSION 366);
                """,restored);
            Assert.Equal(0,await verify.ExecuteScalarAsync());
            using var sourceOverflow=new SqlCommand("SELECT [Fiscal Year Label] FROM Integration.GenerateDateDimensionColumns(CONVERT(date,'99991101',112));",origin);
            var expectedError=await Assert.ThrowsAsync<SqlException>(()=>sourceOverflow.ExecuteScalarAsync());
            var csharpError=Assert.Throws<global::Seamless.Database.SqlServer.Functions.SqlFunctionException>(()=>
                global::Seamless.Database.SqlServer.Functions.ConversionFunctions.IntegerToUnicodeString(10000,4));
            Assert.Equal(expectedError.Number,csharpError.Number);
            using var overflow=new SqlCommand("EXEC Integration.PopulateDateDimensionForYear @YearNumber=9999;",restored);
            var error=await Assert.ThrowsAsync<SqlException>(()=>overflow.ExecuteNonQueryAsync());
            Assert.Equal(expectedError.Number,error.Number);
            using var rollback=new SqlCommand("SELECT COUNT(*) FROM Dimension.[Date] WHERE YEAR([Date])=9999; SELECT @@TRANCOUNT;",restored);
            await using var results=await rollback.ExecuteReaderAsync();
            Assert.True(await results.ReadAsync());
            Assert.Equal(0,results.GetInt32(0));
            Assert.True(await results.NextResultAsync());
            Assert.True(await results.ReadAsync());
            Assert.Equal(0,results.GetInt32(0));
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        static async Task<((string Name,string? Type,int? Size,bool? Nullable)[] Columns,object[] Values)> Read(SqlConnection connection,string language,DateTime? date){
            using var query=new SqlCommand("SET LANGUAGE @language; SELECT * FROM Integration.GenerateDateDimensionColumns(@date);",connection);
            query.Parameters.Add("@language",SqlDbType.NVarChar,128).Value=language;
            query.Parameters.Add("@date",SqlDbType.Date).Value=(object?)date??DBNull.Value;
            await using var rows=await query.ExecuteReaderAsync();
            var columns=rows.GetColumnSchema().Select(column=>(column.ColumnName,column.DataTypeName,column.ColumnSize,column.AllowDBNull)).ToArray();
            Assert.Equal(14,columns.Length);
            Assert.True(await rows.ReadAsync());
            var values=new object[columns.Length];
            rows.GetValues(values);
            Assert.False(await rows.ReadAsync());
            return (columns,values);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task WideWorldImportersDwEtlCutoffPreservesResultAndMissingTableError(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImportersDW",Pooling=false,ApplicationIntent=ApplicationIntent.ReadOnly,
        };
        var source=settings.ConnectionString;
        var original=await new SqlServerCatalogReader(source).ReadForTransferAsync();
        var integration=original.Schemas.Single(static schema=>schema.Name=="Integration");
        var routine=integration.Routines.Single(static item=>item.Name=="GetLastETLCutoffTime");
        var table=integration.Tables.Single(static item=>item.Name=="ETL Cutoff");
        var fixture=new DatabaseCatalog("EtlCutoffRoundTrip",[new("Integration",[table],routines:[routine])],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        var binding=Assert.Single(generated.Routines);
        Assert.False(binding.IsStub,binding.CompilationDiagnostic);
        Assert.Contains("RestoreEmptyResultCheck",Assert.Single(generated.Files).Content,StringComparison.Ordinal);
        var target="Seamless_EtlCutoff_"+Guid.NewGuid().ToString("N");
        var work=Path.Combine(Path.GetTempPath(),target);
        var file=Path.Combine(work,"restore.sql");
        var context=new AssemblyLoadContext(nameof(WideWorldImportersDwEtlCutoffPreservesResultAndMissingTableError),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[GeneratedDatabaseLoader.Options(
                work,generated.Tables,new Dictionary<string,DatabaseTableStorageOptions>(StringComparer.Ordinal))])!;
            using(var rows=new SqlServerImportSource(source,generated.Tables)){_=GeneratedDatabaseLoader.Load(database,generated.Tables,rows);}
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            await using var origin=new SqlConnection(source);
            await origin.OpenAsync();
            using var list=new SqlCommand("SELECT TOP (1) [Table Name] FROM Integration.[ETL Cutoff] ORDER BY [Table Name];",origin);
            var name=Assert.IsType<string>(await list.ExecuteScalarAsync());
            Assert.Equal(await RecordedCutoff(origin,name),await RecordedCutoff(restored,name));
            var missing=Guid.NewGuid().ToString("N");
            Assert.Equal(await MissingTable(origin,missing),await MissingTable(restored,missing));
            using var signature=new SqlCommand("SELECT TYPE_NAME(user_type_id) FROM sys.parameters WHERE object_id=OBJECT_ID(N'Integration.GetLastETLCutoffTime');",restored);
            Assert.Equal("sysname",await signature.ExecuteScalarAsync());
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        static SqlCommand Procedure(SqlConnection connection,string name){
            var command=new SqlCommand("Integration.GetLastETLCutoffTime",connection){CommandType=CommandType.StoredProcedure};
            command.Parameters.Add("@TableName",SqlDbType.NVarChar,128).Value=name;
            command.Parameters.Add("@ReturnStatus",SqlDbType.Int).Direction=ParameterDirection.ReturnValue;
            return command;
        }
        static async Task<DateTime> RecordedCutoff(SqlConnection connection,string name){
            using var command=Procedure(connection,name);
            DateTime value;
            await using(var reader=await command.ExecuteReaderAsync()){
                Assert.True(await reader.ReadAsync());
                Assert.Equal("CutoffTime",reader.GetName(0));
                value=reader.GetDateTime(0);
                Assert.False(await reader.ReadAsync());
                Assert.False(await reader.NextResultAsync());
            }
            Assert.Equal(0,command.Parameters["@ReturnStatus"].Value);
            return value;
        }
        static async Task<(int Number,byte State,string Message,string Notice)> MissingTable(SqlConnection connection,string name){
            var notices=new List<string>();
            SqlInfoMessageEventHandler handler=(_,eventArgs)=>notices.Add(eventArgs.Message);
            connection.InfoMessage+=handler;
            try{
                using var command=Procedure(connection,name);
                var error=await Assert.ThrowsAsync<SqlException>(async()=>{
                    await using var reader=await command.ExecuteReaderAsync();
                    while(await reader.ReadAsync()){}
                    while(await reader.NextResultAsync()){}
                });
                return (error.Number,error.State,error.Message,Assert.Single(notices));
            }finally{connection.InfoMessage-=handler;}
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task WideWorldImportersSequenceMaintenanceUsesTheHighestSharedValue(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",Pooling=false,ApplicationIntent=ApplicationIntent.ReadOnly,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var routines=original.Schemas.Single(static schema=>schema.Name=="Sequences").Routines
            .Where(static routine=>routine.Name is "ReseedAllSequences" or "ReseedSequenceBeyondTableValues").ToArray();
        Assert.Equal(2,routines.Length);
        var wrapper=routines.Single(static routine=>routine.Name=="ReseedAllSequences");
        using var reader=new StringReader(wrapper.Definition!);
        var parsed=new Microsoft.SqlServer.TransactSql.ScriptDom.TSql170Parser(true).Parse(reader,out var errors);
        Assert.Empty(errors);
        var batch=Assert.Single(Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript>(parsed).Batches);
        var program=Assert.IsType<SqlServerSequenceMaintenance>(SqlServerSequenceMaintenance.Read(
            Assert.IsAssignableFrom<Microsoft.SqlServer.TransactSql.ScriptDom.ProcedureStatementBody>(Assert.Single(batch.Statements)),wrapper));
        var calls=Assert.IsType<SqlServerSequenceMaintenance.Call[]>(program.Calls);
        Assert.Equal(28,calls.Length);
        var schemas=calls.GroupBy(static call=>call.Schema).Select(group=>new SchemaCatalog(group.Key,group.Select(call=>{
            var table=original.Schemas.Single(schema=>schema.Name==call.Schema).Tables.Single(item=>item.Name==call.Table);
            var column=table.Columns.Single(item=>item.Name==call.Column) with{Ordinal=0,DefaultDefinition=null,IsIdentity=false};
            return new TableCatalog(call.Table,[column],new("PK_"+call.Table,[new(call.Column,false)]));
        }).ToArray())).Append(new("Sequences",[],routines:routines)).ToArray();
        var sequences=original.ImportedSqlSequences!.Where(sequence=>sequence.Schema=="Sequences"&&calls.Any(call=>call.Sequence==sequence.Name))
            .Select(static sequence=>sequence with{Position=new(sequence.Options!.Start,null,false)}).ToArray();
        Assert.Equal(calls.Select(static call=>call.Sequence).Distinct().Count(),sequences.Length);
        var fixture=new DatabaseCatalog("ReseedRoundTrip",schemas,original.DefaultCollation){ImportedSqlSequences=sequences};
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        Assert.All(generated.Routines,routine=>Assert.False(routine.IsStub,routine.CompilationDiagnostic));
        Assert.Contains("RestoreSequenceMaintenance",Assert.Single(generated.Files).Content,StringComparison.Ordinal);
        var target="Seamless_SequenceMaintenance_"+Guid.NewGuid().ToString("N");
        var work=Path.Combine(Path.GetTempPath(),target);
        var file=Path.Combine(work,"restore.sql");
        var context=new AssemblyLoadContext(nameof(WideWorldImportersSequenceMaintenanceUsesTheHighestSharedValue),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[GeneratedDatabaseLoader.Options(
                work,generated.Tables,new Dictionary<string,DatabaseTableStorageOptions>(StringComparer.Ordinal))])!;
            using(var snapshot=database.BeginUnpublishedSnapshot()){snapshot.Complete();}
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            using var test=new SqlCommand("""
                DECLARE @initial int=(SELECT CONVERT(int,current_value) FROM sys.sequences WHERE name=N'TransactionID' AND schema_id=SCHEMA_ID(N'Sequences'));
                INSERT Purchasing.SupplierTransactions(SupplierTransactionID) VALUES (@initial+99);
                INSERT Sales.CustomerTransactions(CustomerTransactionID) VALUES (@initial+150);
                INSERT Warehouse.StockItemTransactions(StockItemTransactionID) VALUES (@initial+120);
                EXEC Sequences.ReseedAllSequences;
                EXEC Sequences.ReseedAllSequences;
                SELECT CONVERT(bigint,NEXT VALUE FOR Sequences.TransactionID)-@initial;
                """,restored);
            Assert.Equal(151L,await test.ExecuteScalarAsync());
            output.WriteLine($"{calls.Length} 件の呼び出し。共有する TransactionID の次回値は開始値+151。");
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task WideWorldImportersTemporalCursorProgramsRoundTrip(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",Pooling=false,ApplicationIntent=ApplicationIntent.ReadOnly,
        };
        var catalog=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var source=settings.ConnectionString;
        var routines=catalog.Schemas.Single(static schema=>schema.Name=="Integration").Routines;
        var selected=new[]{"GetPaymentMethodUpdates","GetTransactionTypeUpdates","GetEmployeeUpdates","GetStockItemUpdates","GetSupplierUpdates",
            "GetCityUpdates","GetCustomerUpdates"}
            .Select(name=>routines.Single(item=>item.Name==name)).ToArray();
        var programs=new List<SqlServerTemporalChangeProgram>();
        foreach(var routine in selected){
            var program=Assert.IsType<SqlServerTemporalChangeProgram>(Read(routine));
            programs.Add(program);
            Assert.Null(Read(routine with{Definition=routine.Definition!.Replace("ValidFrom <= @NewCutoff","ValidFrom < @NewCutoff",StringComparison.Ordinal)}));
        }
        var inputs=new Dictionary<(string Schema,string Table),global::System.Collections.Generic.HashSet<string>>();
        foreach(var program in programs){
            var joins=program.Joins??[];
            var extra=program.ExtraColumns??[];
            var rootColumns=new[]{program.Key,program.Value}.Concat(extra.Where(static column=>column.Alias is null).Select(static column=>column.Source))
                .Concat(joins.Where(join=>join.LeftAlias==program.AsOfAlias).Select(static join=>join.LeftColumn));
            if(program.NonzeroColumn is{} filter){rootColumns=rootColumns.Append(filter);}
            Include(program.SourceSchema,program.CurrentTable,rootColumns);
            foreach(var join in joins){
                var columns=extra.Where(column=>column.Alias==join.Alias).Select(static column=>column.Source).Append(join.RightColumn)
                    .Concat(joins.Where(child=>child.LeftAlias==join.Alias).Select(static child=>child.LeftColumn));
                Include(join.Schema,join.Table,columns);
            }
            foreach(var cursor in program.RelatedCursors??[]){Include(cursor.Schema,cursor.CurrentTable,[cursor.Key,cursor.Start]);}
        }
        var schemas=inputs.GroupBy(static pair=>pair.Key.Schema).Select(group=>new SchemaCatalog(group.Key,group.Select(pair=>{
            var table=Table(pair.Key.Schema,pair.Key.Table);
            return new TableCatalog(table.Name,table.Columns.Where(column=>pair.Value.Contains(column.Name)).Select((column,index)=>column with{
                Ordinal=index,DefaultDefinition=null,ComputedDefinition=null
            }).ToArray(),table.PrimaryKey){TemporalPeriod=table.TemporalPeriod};
        }).ToArray())).Append(new("Integration",[],routines:selected)).ToArray();
        var fixture=new DatabaseCatalog("CursorRoundTrip",schemas,catalog.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        Assert.All(generated.Routines,routine=>Assert.False(routine.IsStub,routine.CompilationDiagnostic));
        Assert.Contains("RestoreTemporalChanges",Assert.Single(generated.Files).Content,StringComparison.Ordinal);
        var target="Seamless_TemporalCursor_"+Guid.NewGuid().ToString("N");
        var work=Path.Combine(Path.GetTempPath(),target);
        var file=Path.Combine(work,"restore.sql");
        var context=new AssemblyLoadContext(nameof(WideWorldImportersTemporalCursorProgramsRoundTrip),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            var measured=await SqlServerImportSizer.MeasureTablesAsync(source,generated.Tables);
            var storage=measured.ToDictionary(static pair=>pair.Key,static pair=>new DatabaseTableStorageOptions{
                IndexSize=pair.Value.IndexSize,PageSize=pair.Value.PageSize,SegmentSize=pair.Value.SegmentSize,
                // 実機で約3万8千行ある都市表も、変換と全値比較の試験中はランダムディスク読み出しを避ける。
                MemorySize=pair.Key=="Application.Cities"?Math.Max(pair.Value.MemorySize,32L<<20):pair.Value.MemorySize
            },StringComparer.Ordinal);
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[GeneratedDatabaseLoader.Options(
                work,generated.Tables,storage)])!;
            using(var rows=new SqlServerImportSource(source,generated.Tables)){
                _=GeneratedDatabaseLoader.Load(database,generated.Tables,rows);
            }
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            var sql=await File.ReadAllTextAsync(file);
            Assert.Contains("CURSOR FAST_FORWARD READ_ONLY",sql,StringComparison.Ordinal);
            Assert.Contains("FOR SYSTEM_TIME AS OF",sql,StringComparison.Ordinal);
            Assert.Contains("COALESCE((SELECT MIN",sql,StringComparison.Ordinal);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,catalog.DefaultCollation);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            await using var origin=new SqlConnection(source);
            await origin.OpenAsync();
            foreach(var routine in selected){
                var expected=await Execute(origin,routine.Name,DateTime.MinValue,DateTime.MaxValue);
                Assert.NotEmpty(expected);
                Match(expected,await Execute(restored,routine.Name,DateTime.MinValue,DateTime.MaxValue));
                var boundary=(DateTime)expected[^1][^2];
                Match(await Execute(origin,routine.Name,boundary.AddTicks(-1),boundary),
                    await Execute(restored,routine.Name,boundary.AddTicks(-1),boundary));
                Assert.Empty(await Execute(restored,routine.Name,boundary,boundary));
                output.WriteLine($"{routine.Name}: {expected.Length} 行、日時境界と戻り値が一致。");
            }
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        TableCatalog Table(string schema,string table)=>catalog.Schemas.Single(item=>item.Name==schema).Tables.Single(item=>item.Name==table);
        void Include(string schema,string table,IEnumerable<string> columns){
            var period=Table(schema,table).TemporalPeriod!;
            var required=columns.Append(period.StartColumn).Append(period.EndColumn).ToArray();
            Add(schema,table);
            Add(period.HistorySchema!,period.HistoryTable!);
            void Add(string group,string name){
                if(!inputs.TryGetValue((group,name),out var existing)){inputs.Add((group,name),existing=new(StringComparer.Ordinal));}
                existing.UnionWith(required);
            }
        }

        static void Match(object[][] expected,object[][] actual){
            Assert.Equal(expected.Length,actual.Length);
            for(var index=0;index<expected.Length;index++){Assert.Equal(expected[index],actual[index]);}
        }

        static async Task<object[][]> Execute(SqlConnection connection,string name,DateTime lower,DateTime upper){
            using var command=new SqlCommand("Integration."+name,connection){CommandType=CommandType.StoredProcedure};
            command.Parameters.Add("@LastCutoff",SqlDbType.DateTime2).Value=lower;
            command.Parameters.Add("@NewCutoff",SqlDbType.DateTime2).Value=upper;
            var status=command.Parameters.Add("@status",SqlDbType.Int);
            status.Direction=ParameterDirection.ReturnValue;
            var rows=new List<object[]>();
            await using var reader=await command.ExecuteReaderAsync();
            while(await reader.ReadAsync()){
                var row=new object[reader.FieldCount];
                for(var index=0;index<row.Length;index++){
                    row[index]=!reader.IsDBNull(index)&&reader.GetDataTypeName(index).Contains('.')
                        ?reader.GetSqlBytes(index).Value:reader.GetValue(index);
                }
                if(rows.Count>0){Assert.True((DateTime)rows[^1][^2]<=(DateTime)row[^2]);}
                rows.Add(row);
            }
            await reader.CloseAsync();
            Assert.Equal(0,status.Value);
            return rows.OrderBy(static row=>(DateTime)row[^2]).ThenBy(static row=>(int)row[0]).ToArray();
        }

        SqlServerTemporalChangeProgram? Read(RoutineCatalog routine){
            using var reader=new StringReader(routine.Definition!);
            var script=new Microsoft.SqlServer.TransactSql.ScriptDom.TSql170Parser(true).Parse(reader,out var errors);
            Assert.Empty(errors);
            var batch=Assert.Single(Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript>(script).Batches);
            return SqlServerTemporalChangeProgram.Read(Assert.IsAssignableFrom<Microsoft.SqlServer.TransactSql.ScriptDom.ProcedureStatementBody>(
                Assert.Single(batch.Statements)),routine,output.WriteLine);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task WideWorldImportersSaleUpdatesOrdersByAnUnreturnedColumn(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",Pooling=false,ApplicationIntent=ApplicationIntent.ReadOnly,
        };
        var source=settings.ConnectionString;
        var original=await new SqlServerCatalogReader(source).ReadForTransferAsync();
        var routine=original.Schemas.Single(static schema=>schema.Name=="Integration").Routines.Single(static item=>item.Name=="GetSaleUpdates");
        var invoices=Project("Sales","Invoices","InvoiceID","InvoiceDate","ConfirmedDeliveryTime","CustomerID","BillToCustomerID","SalespersonPersonID","LastEditedWhen");
        var lines=Project("Sales","InvoiceLines","InvoiceLineID","InvoiceID","Description","PackageTypeID","Quantity","UnitPrice","TaxRate",
            "ExtendedPrice","TaxAmount","LineProfit","StockItemID","LastEditedWhen");
        var customers=Project("Sales","Customers","CustomerID","DeliveryCityID");
        var items=Project("Warehouse","StockItems","StockItemID","IsChillerStock");
        var packages=Project("Warehouse","PackageTypes","PackageTypeID","PackageTypeName");
        var fixture=new DatabaseCatalog("SaleUpdatesRoundTrip",[new("Sales",[invoices,lines,customers]),new("Warehouse",[items,packages]),
            new("Integration",[],routines:[routine])],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        var binding=Assert.Single(generated.Routines);
        Assert.False(binding.IsStub,binding.CompilationDiagnostic);
        Assert.Contains(".WithSqlOrder(20,",binding.CSharpSource,StringComparison.Ordinal);
        var target="Seamless_SaleUpdates_"+Guid.NewGuid().ToString("N");
        var work=Path.Combine(Path.GetTempPath(),target);
        var file=Path.Combine(work,"restore.sql");
        var context=new AssemblyLoadContext(nameof(WideWorldImportersSaleUpdatesOrdersByAnUnreturnedColumn),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[GeneratedDatabaseLoader.Options(
                work,generated.Tables,new Dictionary<string,DatabaseTableStorageOptions>(StringComparer.Ordinal))])!;
            using(var snapshot=database.BeginUnpublishedSnapshot()){snapshot.Complete();}
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            await using var origin=new SqlConnection(source);
            await origin.OpenAsync();
            using var latest=new SqlCommand("SELECT MAX(LastEditedWhen) FROM Sales.Invoices;",origin);
            var cutoff=Assert.IsType<DateTime>(await latest.ExecuteScalarAsync());
            await Copy("Sales",invoices,"WHERE s.LastEditedWhen=@cutoff OR EXISTS(SELECT 1 FROM WideWorldImporters.Sales.InvoiceLines AS l WHERE l.InvoiceID=s.InvoiceID AND l.LastEditedWhen=@cutoff)");
            await Copy("Sales",lines,"WHERE EXISTS(SELECT 1 FROM Sales.Invoices AS i WHERE i.InvoiceID=s.InvoiceID AND (i.LastEditedWhen=@cutoff OR s.LastEditedWhen=@cutoff))");
            await Copy("Sales",customers,"WHERE EXISTS(SELECT 1 FROM Sales.Invoices AS i WHERE s.CustomerID IN (i.CustomerID,i.BillToCustomerID))");
            await Copy("Warehouse",items,"WHERE EXISTS(SELECT 1 FROM Sales.InvoiceLines AS l WHERE l.StockItemID=s.StockItemID)");
            await Copy("Warehouse",packages,"WHERE EXISTS(SELECT 1 FROM Sales.InvoiceLines AS l WHERE l.PackageTypeID=s.PackageTypeID)");
            var expected=await Read(origin,cutoff);
            var actual=await Read(restored,cutoff);
            Assert.Equal(20,actual.Columns.Length);
            Assert.Equal(expected.Columns,actual.Columns);
            Assert.Contains(expected.Rows.GroupBy(static row=>row[2]),static group=>group.Count()>1);
            Assert.Equal(expected.Rows.Count,actual.Rows.Count);
            for(var index=0;index<expected.Rows.Count;index++){Assert.Equal(expected.Rows[index],actual.Rows[index]);}

            async Task Copy(string schema,TableCatalog table,string filter){
                var relation=SqlServerSchemaScript.Quote(schema)+"."+SqlServerSchemaScript.Quote(table.Name);
                var columns=string.Join(",",table.Columns.Select(static column=>SqlServerSchemaScript.Quote(column.Name)));
                using var command=new SqlCommand($"INSERT {relation} ({columns}) SELECT {columns} FROM WideWorldImporters.{relation} AS s {filter};",restored);
                command.Parameters.Add("@cutoff",SqlDbType.DateTime2).Value=cutoff;
                await command.ExecuteNonQueryAsync();
            }
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        TableCatalog Project(string schema,string name,params string[] columns){
            var table=original.Schemas.Single(item=>item.Name==schema).Tables.Single(item=>item.Name==name);
            return new(name,columns.Select((column,index)=>table.Columns.Single(item=>item.Name==column) with{
                Ordinal=index,IsIdentity=false,DefaultDefinition=null,ComputedDefinition=null
            }).ToArray(),table.PrimaryKey);
        }
        static async Task<((string Name,string Type)[] Columns,List<object[]> Rows)> Read(SqlConnection connection,DateTime date){
            using var command=new SqlCommand("Integration.GetSaleUpdates",connection){CommandType=CommandType.StoredProcedure};
            command.Parameters.Add("@LastCutoff",SqlDbType.DateTime2).Value=date.AddTicks(-1);
            command.Parameters.Add("@NewCutoff",SqlDbType.DateTime2).Value=date;
            var status=command.Parameters.Add("@status",SqlDbType.Int);
            status.Direction=ParameterDirection.ReturnValue;
            var rows=new List<object[]>();
            await using var reader=await command.ExecuteReaderAsync();
            var columns=Enumerable.Range(0,reader.FieldCount).Select(index=>(reader.GetName(index),reader.GetDataTypeName(index))).ToArray();
            while(await reader.ReadAsync()){
                var values=new object[reader.FieldCount];
                reader.GetValues(values);
                rows.Add(values);
            }
            await reader.CloseAsync();
            Assert.Equal(0,status.Value);
            return (columns,rows);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task WideWorldImportersTransactionUpdatesPreservesBothUnionBranches(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",Pooling=false,ApplicationIntent=ApplicationIntent.ReadOnly,
        };
        var source=settings.ConnectionString;
        var original=await new SqlServerCatalogReader(source).ReadForTransferAsync();
        var routine=original.Schemas.Single(static schema=>schema.Name=="Integration").Routines.Single(static item=>item.Name=="GetTransactionUpdates");
        var customer=Project("Sales","CustomerTransactions","CustomerTransactionID","TransactionDate","InvoiceID","AmountExcludingTax",
            "TaxAmount","TransactionAmount","OutstandingBalance","IsFinalized","CustomerID","TransactionTypeID","PaymentMethodID","LastEditedWhen");
        var supplier=Project("Purchasing","SupplierTransactions","SupplierTransactionID","TransactionDate","PurchaseOrderID","SupplierInvoiceNumber",
            "AmountExcludingTax","TaxAmount","TransactionAmount","OutstandingBalance","IsFinalized","SupplierID","TransactionTypeID","PaymentMethodID","LastEditedWhen");
        var invoice=Project("Sales","Invoices","InvoiceID","CustomerID");
        var fixture=new DatabaseCatalog("TransactionUpdatesRoundTrip",[new("Sales",[customer,invoice]),new("Purchasing",[supplier]),
            new("Integration",[],routines:[routine])],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        var binding=Assert.Single(generated.Routines);
        Assert.False(binding.IsStub,binding.CompilationDiagnostic);
        var target="Seamless_TransactionUpdates_"+Guid.NewGuid().ToString("N");
        var work=Path.Combine(Path.GetTempPath(),target);
        var file=Path.Combine(work,"restore.sql");
        var context=new AssemblyLoadContext(nameof(WideWorldImportersTransactionUpdatesPreservesBothUnionBranches),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[GeneratedDatabaseLoader.Options(
                work,generated.Tables,new Dictionary<string,DatabaseTableStorageOptions>(StringComparer.Ordinal))])!;
            using(var snapshot=database.BeginUnpublishedSnapshot()){snapshot.Complete();}
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            Assert.Contains(" UNION ALL ",await File.ReadAllTextAsync(file),StringComparison.Ordinal);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            await using var origin=new SqlConnection(source);
            await origin.OpenAsync();
            var dates=new global::System.Collections.Generic.HashSet<DateTime>();
            foreach(var relation in new[]{"Sales.CustomerTransactions","Purchasing.SupplierTransactions"}){
                using var latest=new SqlCommand($"SELECT MAX(LastEditedWhen) FROM {relation};",origin);
                dates.Add(Assert.IsType<DateTime>(await latest.ExecuteScalarAsync()));
            }
            foreach(var date in dates){
                await Copy("Sales.CustomerTransactions",customer,date);
                await Copy("Purchasing.SupplierTransactions",supplier,date);
            }
            using var copyInvoices=new SqlCommand("""
                INSERT Sales.Invoices (InvoiceID, CustomerID)
                SELECT i.InvoiceID,i.CustomerID FROM WideWorldImporters.Sales.Invoices AS i
                WHERE EXISTS(SELECT 1 FROM Sales.CustomerTransactions AS c WHERE c.InvoiceID=i.InvoiceID);
                """,restored);
            await copyInvoices.ExecuteNonQueryAsync();
            var observedCustomer=false;
            var observedSupplier=false;
            foreach(var date in dates){
                var expected=await Read(origin,date);
                var actual=await Read(restored,date);
                Assert.Equal(expected.Columns,actual.Columns);
                Assert.Equal(expected.Rows.Length,actual.Rows.Length);
                for(var index=0;index<expected.Rows.Length;index++){Assert.Equal(expected.Rows[index],actual.Rows[index]);}
                observedCustomer|=actual.Rows.Any(static row=>row[1] is not DBNull);
                observedSupplier|=actual.Rows.Any(static row=>row[2] is not DBNull);
            }
            Assert.True(observedCustomer&&observedSupplier);

            async Task Copy(string relation,TableCatalog table,DateTime date){
                var columns=string.Join(",",table.Columns.Select(static column=>SqlServerSchemaScript.Quote(column.Name)));
                using var command=new SqlCommand($"INSERT {relation} ({columns}) SELECT {columns} FROM WideWorldImporters.{relation} WHERE LastEditedWhen=@date;",restored);
                command.Parameters.Add("@date",SqlDbType.DateTime2).Value=date;
                await command.ExecuteNonQueryAsync();
            }
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        TableCatalog Project(string schema,string name,params string[] columns){
            var table=original.Schemas.Single(item=>item.Name==schema).Tables.Single(item=>item.Name==name);
            return new(name,columns.Select((column,index)=>table.Columns.Single(item=>item.Name==column) with{
                Ordinal=index,IsIdentity=false,DefaultDefinition=null,ComputedDefinition=null
            }).ToArray(),table.PrimaryKey);
        }
        static async Task<((string Name,string Type)[] Columns,object[][] Rows)> Read(SqlConnection connection,DateTime date){
            using var command=new SqlCommand("Integration.GetTransactionUpdates",connection){CommandType=CommandType.StoredProcedure};
            command.Parameters.Add("@LastCutoff",SqlDbType.DateTime2).Value=date.AddTicks(-1);
            command.Parameters.Add("@NewCutoff",SqlDbType.DateTime2).Value=date;
            var status=command.Parameters.Add("@status",SqlDbType.Int);
            status.Direction=ParameterDirection.ReturnValue;
            var rows=new List<object[]>();
            await using var reader=await command.ExecuteReaderAsync();
            var columns=Enumerable.Range(0,reader.FieldCount).Select(index=>(reader.GetName(index),reader.GetDataTypeName(index))).ToArray();
            while(await reader.ReadAsync()){
                var values=new object[reader.FieldCount];
                reader.GetValues(values);
                rows.Add(values);
            }
            await reader.CloseAsync();
            Assert.Equal(0,status.Value);
            return (columns,rows.OrderBy(static row=>row[1] as int?).ThenBy(static row=>row[2] as int?).ToArray());
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedOwnerProcedureRestoresTemporalHistory(){
        const string sql="""
            CREATE PROCEDURE dbo.ReadHistory @Cutoff datetime2(7) WITH EXECUTE AS OWNER AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                SELECT [Value] FROM dbo.Items FOR SYSTEM_TIME AS OF @Cutoff WHERE Id=1;
                RETURN 0;
            END
            """;
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var datetime=new DatabaseType(DatabaseTypeKind.DateTime,false,Scale:7,SqlTypeName:"datetime2");
        ColumnCatalog[] columns=[new(0,"Id",integer,false),new(1,"Value",integer,false),
            new(2,"ValidFrom",datetime,false),new(3,"ValidTo",datetime,false)];
        var table=new TableCatalog("Items",columns,new("PK_Items",[new("Id",false)])){
            TemporalPeriod=new("ValidFrom","ValidTo",false,false,"dbo","ItemsHistory",null,null)
        };
        var procedure=new RoutineCatalog("dbo","ReadHistory",RoutineKind.StoredProcedure,null,[new(1,"@Cutoff",datetime,false)],
            [columns[1] with{Ordinal=0}],sql,false,1,1){OwnerName="dbo"};
        var changes=procedure with{Name="ReadChanges",ResultColumns=[columns[0],columns[2] with{Ordinal=1}],Definition="""
            CREATE PROCEDURE dbo.ReadChanges @Cutoff datetime2(7) WITH EXECUTE AS OWNER AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                SELECT Id,ValidFrom FROM dbo.ItemsHistory WHERE ValidFrom<=@Cutoff
                UNION ALL
                SELECT Id,ValidFrom FROM dbo.Items WHERE ValidFrom<=@Cutoff
                ORDER BY ValidFrom DESC;
                RETURN 0;
            END
            """};
        var fixture=new DatabaseCatalog("HistoryRoundTrip",[new("dbo",[table,new("ItemsHistory",columns,null)],routines:[procedure,changes])],
            "SQL_Latin1_General_CP1_CI_AS");
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        Assert.Equal(2,generated.Routines.Count);
        Assert.All(generated.Routines,binding=>Assert.False(binding.IsStub,binding.CompilationDiagnostic));
        Assert.Contains("RestoreTemporalAsOf",Assert.Single(generated.Files).Content,StringComparison.Ordinal);
        var target="Seamless_History_"+Guid.NewGuid().ToString("N");
        var work=Path.Combine(Path.GetTempPath(),target);
        var file=Path.Combine(work,"restore.sql");
        var context=new AssemblyLoadContext(nameof(PublishedOwnerProcedureRestoresTemporalHistory),isCollectible:true);
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="master",Pooling=false,
        };
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[GeneratedDatabaseLoader.Options(
                work,generated.Tables,new Dictionary<string,DatabaseTableStorageOptions>(StringComparer.Ordinal))])!;
            using(var snapshot=database.BeginUnpublishedSnapshot()){snapshot.Complete();}
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            Assert.Contains("FOR SYSTEM_TIME AS OF @Cutoff",await File.ReadAllTextAsync(file),StringComparison.OrdinalIgnoreCase);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,fixture.DefaultCollation);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            using var insert=new SqlCommand("INSERT dbo.Items(Id,Value) OUTPUT inserted.ValidFrom VALUES(1,10);",restored);
            var before=Assert.IsType<DateTime>(await insert.ExecuteScalarAsync());
            using var update=new SqlCommand("WAITFOR DELAY '00:00:00.050'; UPDATE dbo.Items SET Value=20 OUTPUT inserted.ValidFrom WHERE Id=1;",restored);
            var after=Assert.IsType<DateTime>(await update.ExecuteScalarAsync());
            Assert.True(after>before);
            using var read=new SqlCommand("dbo.ReadHistory",restored){CommandType=CommandType.StoredProcedure};
            var cutoff=read.Parameters.Add("@Cutoff",SqlDbType.DateTime2);
            cutoff.Scale=7;
            cutoff.Value=before;
            Assert.Equal(10,await read.ExecuteScalarAsync());
            cutoff.Value=after;
            Assert.Equal(20,await read.ExecuteScalarAsync());
            using var list=new SqlCommand("dbo.ReadChanges",restored){CommandType=CommandType.StoredProcedure};
            list.Parameters.Add("@Cutoff",SqlDbType.DateTime2).Value=after;
            await using var rows=await list.ExecuteReaderAsync();
            Assert.True(await rows.ReadAsync());
            Assert.Equal((1,after),(rows.GetInt32(0),rows.GetDateTime(1)));
            Assert.True(await rows.ReadAsync());
            Assert.Equal((1,before),(rows.GetInt32(0),rows.GetDateTime(1)));
            Assert.False(await rows.ReadAsync());
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task WideWorldImportersMovementProcedurePreservesWindowOrderAndStatus(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",Pooling=false,ApplicationIntent=ApplicationIntent.ReadOnly,
        };
        var source=settings.ConnectionString;
        var original=await new SqlServerCatalogReader(source).ReadForTransferAsync();
        var routine=original.Schemas.Single(static schema=>schema.Name=="Integration").Routines
            .Single(static item=>item.Name=="GetMovementUpdates");
        Assert.Equal("dbo",routine.OwnerName);
        var transaction=original.Schemas.Single(static schema=>schema.Name=="Warehouse").Tables
            .Single(static table=>table.Name=="StockItemTransactions");
        var names=new[]{"StockItemTransactionID","InvoiceID","PurchaseOrderID","Quantity","StockItemID","CustomerID","SupplierID","TransactionTypeID",
            "TransactionOccurredWhen","LastEditedWhen"};
        var projected=names.Select((name,index)=>transaction.Columns.Single(column=>column.Name==name) with{
            Ordinal=index,IsIdentity=false,DefaultDefinition=null,ComputedDefinition=null
        }).ToArray();
        var fixture=new DatabaseCatalog("MovementRoundTrip",[
            new("Warehouse",[new("StockItemTransactions",projected,transaction.PrimaryKey)]),new("Integration",[],routines:[routine])
        ],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        var binding=Assert.Single(generated.Routines);
        Assert.False(binding.IsStub,binding.CompilationDiagnostic);
        var target="Seamless_Movement_"+Guid.NewGuid().ToString("N");
        var work=Path.Combine(Path.GetTempPath(),target);
        var file=Path.Combine(work,"restore.sql");
        var context=new AssemblyLoadContext(nameof(WideWorldImportersMovementProcedurePreservesWindowOrderAndStatus),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[GeneratedDatabaseLoader.Options(
                work,generated.Tables,new Dictionary<string,DatabaseTableStorageOptions>(StringComparer.Ordinal))])!;
            using(var snapshot=database.BeginUnpublishedSnapshot()){snapshot.Complete();}
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            var script=await File.ReadAllTextAsync(file);
            Assert.Contains("WITH EXECUTE AS OWNER AS BEGIN SET NOCOUNT ON; SET XACT_ABORT ON;",script,StringComparison.Ordinal);
            Assert.Contains("RETURN 0;",script,StringComparison.Ordinal);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            await using var origin=new SqlConnection(source);
            await origin.OpenAsync();
            using var latest=new SqlCommand("SELECT MAX(LastEditedWhen) FROM Warehouse.StockItemTransactions;",origin);
            var end=Assert.IsType<DateTime>(await latest.ExecuteScalarAsync());
            var start=end.AddTicks(-1);
            var columns=string.Join(",",names.Select(SqlServerSchemaScript.Quote));
            using var copy=new SqlCommand($"INSERT Warehouse.StockItemTransactions ({columns}) SELECT {columns} FROM [WideWorldImporters].Warehouse.StockItemTransactions WHERE LastEditedWhen>@start AND LastEditedWhen<=@end;",restored);
            AddDateTime(copy,"@start",start);
            AddDateTime(copy,"@end",end);
            Assert.True(await copy.ExecuteNonQueryAsync()>0);
            var expected=await Read(origin,start,end);
            Assert.NotEmpty(expected);
            var observed=await Read(restored,start,end);
            Assert.Equal(expected.Count,observed.Count);
            for(var index=0;index<expected.Count;index++){Assert.Equal(expected[index],observed[index]);}
            Assert.Empty(await Read(restored,end,end));
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        static async Task<List<object[]>> Read(SqlConnection connection,DateTime start,DateTime end){
            using var command=new SqlCommand("Integration.GetMovementUpdates",connection){CommandType=CommandType.StoredProcedure};
            AddDateTime(command,"@LastCutoff",start);
            AddDateTime(command,"@NewCutoff",end);
            var status=command.Parameters.Add("@status",SqlDbType.Int);
            status.Direction=ParameterDirection.ReturnValue;
            var result=new List<object[]>();
            await using(var reader=await command.ExecuteReaderAsync()){
                while(await reader.ReadAsync()){
                    var row=new object[reader.FieldCount];
                    _=reader.GetValues(row);
                    result.Add(row);
                }
                Assert.False(await reader.NextResultAsync());
            }
            Assert.Equal(0,status.Value);
            return result;
        }

        static void AddDateTime(SqlCommand command,string name,DateTime value){
            var parameter=command.Parameters.Add(name,SqlDbType.DateTime2);
            parameter.Scale=7;
            parameter.Value=value;
        }
    }

    [Fact]
    public void DatabaseSecurityScriptDoesNotRestoreOnlyTheSupportedPermissions(){
        var security=new SqlDatabaseSecurity(
            [new("Reader]","R","NONE","dbo",null),new("Nonlogin","S","NONE",null,"dbo")],
            [new("Reader]","Nonlogin",false)],
            [new("Reader]","dbo","OBJECT_OR_COLUMN","SELECT","G","dbo","Orders",null),
                new("Nonlogin","dbo","OBJECT_OR_COLUMN","SELECT","D","dbo","Orders","Confidential")]);
        var unsupported=SqlServerSchemaScript.DatabaseSecurity(security);
        Assert.Empty(unsupported.Statements);
        Assert.Single(unsupported.Issues);
        var supported=SqlServerSchemaScript.DatabaseSecurity(security with{
            Permissions=[security.Permissions[0],security.Permissions[1] with{Column=null}]
        });
        Assert.Empty(supported.Issues);
        var statements=Assert.Single(supported.Statements);
        Assert.Contains("CREATE ROLE [Reader]]] AUTHORIZATION [dbo];",statements);
        Assert.Contains("CREATE USER [Nonlogin] WITHOUT LOGIN WITH DEFAULT_SCHEMA = [dbo];",statements);
        Assert.Contains("ALTER ROLE [Reader]]] ADD MEMBER [Nonlogin];",statements);
        Assert.Contains("GRANT SELECT ON OBJECT::[dbo].[Orders] TO [Reader]]] AS [dbo];",statements);
        Assert.Contains("DENY SELECT ON OBJECT::[dbo].[Orders] TO [Nonlogin] AS [dbo];",statements);
        Assert.Contains("ROLLBACK TRANSACTION",statements);
        var incomplete=SqlServerSchemaScript.DatabaseSecurity(security with{Complete=false});
        Assert.Empty(incomplete.Statements);
        Assert.Contains("CONTROL",Assert.Single(incomplete.Issues).Difference);
        var source=new DatabaseCatalog("PermissionsRoundTrip",[new("dbo",[])],"Latin1_General_100_CI_AS"){
            ImportedSqlDatabaseSecurity=security with{Complete=false}
        };
        var managed=CSharpDatabaseGenerator.GenerateManagedImport(source,new ViewImportOptions(new SqlServerViewTranslator()));
        Assert.DoesNotContain("SqlDatabaseSecurity SqlDatabaseSecurity=",Assert.Single(managed.Files).Content);
        Assert.Contains(managed.Compatibility,issue=>issue.Code=="SQL_DATABASE_SECURITY"&&issue.Difference.Contains("取り込み対象外",StringComparison.Ordinal));
        var generated=CSharpDatabaseGenerator.Generate(source);
        Assert.Contains(generated.Files,file=>file.Content.Contains("SqlDatabaseSecurity SqlDatabaseSecurity=",StringComparison.Ordinal));
        var context=new AssemblyLoadContext("PermissionsRoundTrip",isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var published=SeamlessCatalogReader.Read(assembly.GetType(generated.TypeFullName,true)!).Catalog;
            var restored=Assert.IsType<SqlDatabaseSecurity>(published.ImportedSqlDatabaseSecurity);
            Assert.Equal(security.Principals,restored.Principals);
            Assert.Equal(security.Memberships,restored.Memberships);
            Assert.Equal(security.Permissions,restored.Permissions);
            Assert.False(restored.Complete);
        }finally{context.Unload();}
    }

    [Fact]
    public void ExportDropsSourceAccessRestrictionsAndGrantsPublicTableAccess(){
        var id=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var table=new TableCatalog("Items",[id],new("PK_Items",[new("Id",false)]));
        var catalog=new DatabaseCatalog("Export",[new("dbo",[table])]){
            ImportedSqlDatabaseSecurity=new([],[],[new("SourceUser","dbo","OBJECT_OR_COLUMN","SELECT","D","dbo","Items",null)]){Complete=false},
            ImportedSqlSecurityPolicies=[new("dbo","SourcePolicy",true,true,false,[new("dbo","Items",null,false,null)])],
        };
        var plan=SqlServerDatabaseExporter.Prepare(new(catalog,[],[],[]),new("","Export"));
        Assert.Null(plan.Target.ImportedSqlDatabaseSecurity);
        Assert.Null(plan.Target.ImportedSqlSecurityPolicies);
        Assert.Empty(plan.Script.SecurityPolicies);
        Assert.Empty(plan.Script.DatabaseSecurityStatements);
        Assert.Empty(plan.Issues);
        Assert.Equal("GRANT SELECT, INSERT, UPDATE, DELETE ON OBJECT::[dbo].[Items] TO [public];",
            Assert.Single(SqlServerDatabaseExporter.ExportAccessStatements(plan.Target,plan.Objects)));
    }

    [Fact]
    public void ExportBuildsNonclusteredPrimaryKeyAfterDataAndBeforeForeignKeys(){
        const string columnstore="CREATE CLUSTERED COLUMNSTORE INDEX [Columnstore] ON [dbo].[Parent];";
        var id=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var parent=new TableCatalog("Parent",[id],new("PK_Parent",[new("Id",false)],2)){
            AdditionalIndexes=[new("Columnstore",null,new(SqlAdditionalIndexKind.ClusteredColumnstore,false,[],[],new(0,false,false,false,false)))],
        };
        var child=new TableCatalog("Child",[id],new("PK_Child",[new("Id",false)],1),
            foreignKeys:[new("FK_Child_Parent","dbo","Parent",[("Id","Id")],"NO_ACTION","NO_ACTION")]);
        var catalog=new DatabaseCatalog("ColumnstoreExample",[new("dbo",[parent,child])]);

        var standalone=SqlServerSchemaScript.Create(catalog);
        Assert.Contains("CONSTRAINT [PK_Parent] PRIMARY KEY NONCLUSTERED",standalone.Tables[0]);
        var export=SqlServerSchemaScript.Create(catalog,deferPrimaryKeys:true);
        Assert.DoesNotContain("PRIMARY KEY",export.Tables[0]);
        Assert.Contains("CONSTRAINT [PK_Child] PRIMARY KEY CLUSTERED",export.Tables[1]);
        Assert.Collection(export.Constraints,
            statement=>Assert.Equal(columnstore,statement),
            statement=>Assert.Equal("ALTER TABLE [dbo].[Parent] ADD CONSTRAINT [PK_Parent] PRIMARY KEY NONCLUSTERED ([Id] ASC);",statement),
            statement=>Assert.Contains("ADD CONSTRAINT [FK_Child_Parent] FOREIGN KEY",statement));
    }

    [Fact]
    public void ExportPreservesCompressedPrimaryKeysAfterData(){
        var id=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var catalog=new DatabaseCatalog("CompressedExample",[new("dbo",[
            new("PageTable",[id],new("PK_Page",[new("Id",false)],1){Compression=SqlRowstoreCompression.Page}),
            new("RowTable",[id],new("PK_Row",[new("Id",false)],1){Compression=SqlRowstoreCompression.Row})
        ])]);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(catalog));
        Assert.DoesNotContain("__SqlTableRules",Assert.Single(generated.Files).Content,StringComparison.Ordinal);
        var context=new AssemblyLoadContext("CompressedPrimaryKeys",isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var published=SeamlessCatalogReader.Read(assembly.GetType(generated.TypeFullName,true)!).Catalog;
            var standalone=SqlServerSchemaScript.Create(published);
            Assert.Contains("WITH (DATA_COMPRESSION = PAGE)",standalone.Tables[0]);
            Assert.Contains("WITH (DATA_COMPRESSION = ROW)",standalone.Tables[1]);
            var export=SqlServerSchemaScript.Create(published,deferPrimaryKeys:true);
            Assert.All(export.Tables,static sql=>Assert.DoesNotContain("PRIMARY KEY",sql));
            Assert.Collection(export.Constraints,
                static sql=>Assert.Equal("ALTER TABLE [dbo].[PageTable] ADD CONSTRAINT [PK_Page] PRIMARY KEY CLUSTERED ([Id] ASC) WITH (DATA_COMPRESSION = PAGE);",sql),
                static sql=>Assert.Equal("ALTER TABLE [dbo].[RowTable] ADD CONSTRAINT [PK_Row] PRIMARY KEY CLUSTERED ([Id] ASC) WITH (DATA_COMPRESSION = ROW);",sql));
        }finally{context.Unload();}
    }

    [Fact]
    public void OrdinaryImportRoundTripsUniqueAndForeignKeys(){
        var id=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var value=id with{Ordinal=1,Name="Value Number"};
        var uniqueKey=new UniqueKeyCatalog("UK_Item_Value",[new("Value Number",true),new("Id",false)]);
        var table=new TableCatalog("Item",[id,value],new("PK_Item",[new("Id",false)]),uniqueKeys:[uniqueKey]);
        var foreignKey=new ForeignKeyCatalog("FK_Usage_Item","dbo","Item",[("Item Code","Value Number"),("Item Id","Id")],"CASCADE","NO_ACTION");
        var usage=new TableCatalog("Usage",[id with{Name="Item Code"},value with{Name="Item Id"}],null,foreignKeys:[foreignKey]);
        var generated=CSharpDatabaseGenerator.Generate(new DatabaseCatalog("TypedKeys",[new("dbo",[table]),new("sales",[usage])]));
        Assert.DoesNotContain(generated.Files,file=>file.Content.Contains("__SqlTableRules",StringComparison.Ordinal));
        var context=new AssemblyLoadContext("TypedKeys",isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var catalog=SeamlessCatalogReader.Read(assembly.GetType(generated.TypeFullName,true)!).Catalog;
            var restored=Assert.Single(catalog.Schemas.Single(schema=>schema.Name=="dbo").Tables);
            var restoredUnique=Assert.Single(restored.UniqueKeys);
            Assert.Equal(uniqueKey.Name,restoredUnique.Name);
            Assert.Equal(uniqueKey.Columns,restoredUnique.Columns);
            Assert.Equal("PK_Item",restored.PrimaryKey?.Name);
            var restoredUsage=Assert.Single(catalog.Schemas.Single(schema=>schema.Name=="sales").Tables);
            Assert.Null(restoredUsage.PrimaryKey);
            var restoredForeign=Assert.Single(restoredUsage.ForeignKeys);
            Assert.Equal(foreignKey.Name,restoredForeign.Name);
            Assert.Equal(foreignKey.Columns,restoredForeign.Columns);
            Assert.Equal("CASCADE",restoredForeign.DeleteAction);
            Assert.Contains("REFERENCES [dbo].[Item] ([Value Number],[Id]) ON DELETE CASCADE",Assert.Single(SqlServerSchemaScript.Create(catalog).Constraints));
        }finally{context.Unload();}
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedCompressedPrimaryKeysPreserveRowsAndStorage(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")!){InitialCatalog="master",Pooling=false};
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var sourceName="Seamless_Compressed_Source_"+Guid.NewGuid().ToString("N");
        var targetName="Seamless_Compressed_Target_"+Guid.NewGuid().ToString("N");
        var file=Path.GetTempFileName();
        var storeRoot=Path.GetFullPath(Path.GetTempPath());
        var store=Path.Combine(storeRoot,targetName);
        var context=new AssemblyLoadContext("PublishedCompressedPrimaryKeys",isCollectible:true);
        try{
            await File.WriteAllTextAsync(file,"""
                CREATE TABLE dbo.PageTable (Id int NOT NULL, Payload nvarchar(200) NOT NULL,
                    CONSTRAINT PK_Page PRIMARY KEY CLUSTERED(Id) WITH (DATA_COMPRESSION=PAGE));
                CREATE TABLE dbo.RowTable (Id int NOT NULL, Payload nvarchar(200) NOT NULL,
                    CONSTRAINT PK_Row PRIMARY KEY CLUSTERED(Id) WITH (DATA_COMPRESSION=ROW));
                WITH Numbers AS (
                    SELECT TOP (4096) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS Id
                    FROM sys.all_objects a CROSS JOIN sys.all_objects b
                )
                INSERT dbo.PageTable SELECT Id,REPLICATE(N'payload',10)+CONVERT(nvarchar(12),Id) FROM Numbers;
                INSERT dbo.RowTable SELECT Id,Payload FROM dbo.PageTable;
                GO

                """);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,sourceName,directory,file);
            settings.InitialCatalog=sourceName;
            var sourceSettings=settings.ConnectionString;
            var source=await new SqlServerCatalogReader(sourceSettings).ReadForTransferAsync();
            var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(source));
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            var published=SeamlessCatalogReader.Read(type);
            var sizing=await SqlServerImportSizer.MeasureTablesAsync(sourceSettings,generated.Tables);
            var storage=sizing.ToDictionary(static pair=>pair.Key,static pair=>new DatabaseTableStorageOptions{
                IndexSize=pair.Value.IndexSize,PageSize=pair.Value.PageSize,SegmentSize=pair.Value.SegmentSize,MemorySize=pair.Value.MemorySize
            },StringComparer.Ordinal);
            var options=GeneratedDatabaseLoader.Options(store,generated.Tables,storage);
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[options])!;
            using var rows=new SqlServerImportSource(sourceSettings,generated.Tables,consistentRead:true);
            _=GeneratedDatabaseLoader.Load(database,generated.Tables,rows);
            _=await SqlServerDatabaseExporter.ExportAsync(database,published,new(settings.ConnectionString,targetName){DataDirectory=directory});
            await global::Seamless.Tests.SqlServerTestStorage.VerifyFilesAsync(master,targetName,directory);
            settings.InitialCatalog=targetName;
            var target=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
            await using var baseline=new SqlConnection(sourceSettings);
            await using var restored=new SqlConnection(settings.ConnectionString);
            await baseline.OpenAsync();
            await restored.OpenAsync();
            foreach(var (table,compression) in new[]{("PageTable",SqlRowstoreCompression.Page),("RowTable",SqlRowstoreCompression.Row)}){
                static PrimaryKeyCatalog? Key(DatabaseCatalog catalog,string name)=>
                    catalog.Schemas.Single(static schema=>schema.Name=="dbo").Tables.Single(table=>table.Name==name).PrimaryKey;
                Assert.Equal(compression,Key(source,table)?.Compression);
                Assert.Equal(compression,Key(published.Catalog,table)?.Compression);
                Assert.Equal(compression,Key(target,table)?.Compression);
                var query="SELECT Id,Payload FROM dbo."+SqlServerSchemaScript.Quote(table)+";";
                var expected=SqlRowSet.Query(baseline,query);
                Assert.Equal(4096,expected.Count);
                Assert.True(expected.SetEquals(SqlRowSet.Query(restored,query)));
            }
        }finally{
            context.Unload();
            File.Delete(file);
            try{await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,targetName,directory);}
            finally{
                try{await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,sourceName,directory);}
                finally{
                    if(string.Equals(Path.GetDirectoryName(Path.GetFullPath(store)),Path.TrimEndingDirectorySeparator(storeRoot),StringComparison.OrdinalIgnoreCase)
                        &&Directory.Exists(store)){Directory.Delete(store,true);}
                }
            }
        }
    }

    [Fact]
    public void SecondaryIndexDeclarationsSurviveGeneratedAssembly(){
        var indexes=new SecondaryIndexCatalog[]{new("Alias2","City Name"),new("Alias]1","City Name"),new("ByNumber","Number")};
        const string additionalSql="CREATE UNIQUE NONCLUSTERED INDEX [Composite] ON [dbo].[Addresses] ([Number] DESC,[Id] ASC) INCLUDE ([City Name]) WITH (FILLFACTOR = 80,PAD_INDEX = ON,ALLOW_PAGE_LOCKS = OFF);";
        var additional=new SqlAdditionalIndex("Composite",null,new(SqlAdditionalIndexKind.Nonclustered,true,
            [new("Number",true),new("Id",false)],["City Name"],new(80,true,false,true,false)));
        var table=new TableCatalog("Addresses",[
            new(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
            new(1,"City Name",new(DatabaseTypeKind.String,true,40,SqlTypeName:"nvarchar",Collation:"Latin1_General_100_CI_AS"),false),
            new(2,"Number",new(DatabaseTypeKind.Int32,true,SqlTypeName:"int"),false)],
            new("PK_Addresses",[new("Id",false)])){SecondaryIndexes=indexes,AdditionalIndexes=[additional]};
        var generated=CSharpDatabaseGenerator.Generate(new("IndexExample",[new("dbo",[table])]));
        var declaration=generated.Files.Single(file=>file.RelativePath.EndsWith("/Addresses.cs",StringComparison.Ordinal)).Content;
        Assert.DoesNotContain("Kind=\"AdditionalIndexes\"",declaration);
        Assert.Contains("IncludedColumns=[nameof(",declaration);
        var context=new AssemblyLoadContext("SecondaryIndexDeclarations",isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var catalog=SeamlessCatalogReader.Read(assembly.GetType(generated.TypeFullName,true)!).Catalog;
            var restored=Assert.Single(Assert.Single(catalog.Schemas).Tables);
            Assert.Equal(indexes,restored.SecondaryIndexes.OrderBy(static index=>index.Name,StringComparer.Ordinal).ToArray());
            Assert.Equal(JsonSerializer.Serialize(additional),JsonSerializer.Serialize(Assert.Single(restored.AdditionalIndexes!)));
            Assert.Equal("Latin1_General_100_CI_AS",restored.Columns.Single(column=>column.Name=="City Name").Type.Collation);
            var script=SqlServerSchemaScript.Create(catalog);
            Assert.Equal(new[]{
                "CREATE NONCLUSTERED INDEX [Alias2] ON [dbo].[Addresses] ([City Name] ASC);",
                "CREATE NONCLUSTERED INDEX [Alias]]1] ON [dbo].[Addresses] ([City Name] ASC);",
                "CREATE NONCLUSTERED INDEX [ByNumber] ON [dbo].[Addresses] ([Number] ASC);",
                additionalSql
            },script.Constraints.Order(StringComparer.Ordinal).ToArray());
        }finally{context.Unload();}
    }

    [Theory]
    [InlineData("(N'O''Brien')","N'O''Brien'")]
    [InlineData("(replicate('X',(6000)))","replicate('X',(6000))")]
    [InlineData("(REPLICATE(N'あ',-1))","replicate(N'あ',(-(1)))")]
    public void PublishedStringDefaultAndLikeCheckKeepSqlLiteralSemantics(string importedDefault,string emittedDefault){
        var id=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var name=new ColumnCatalog(1,"Name",new(DatabaseTypeKind.String,true,40,SqlTypeName:"nvarchar"),false){
            DefaultDefinition=importedDefault,
        };
        var table=new TableCatalog("Contacts",[id,name],new("PK_Contacts",[new("Id",false)]),
            checkConstraints:[new("CK_Contacts_Name","([Name] IS NULL OR [Name] LIKE N'O''%')",false)]);
        var generated=CSharpDatabaseGenerator.Generate(new("ContactsExample",[new("dbo",[table])]));
        var context=new AssemblyLoadContext(nameof(PublishedStringDefaultAndLikeCheckKeepSqlLiteralSemantics),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var database=assembly.GetType(generated.TypeFullName,true)!;
            var plan=SqlServerDatabaseExporter.Prepare(SeamlessCatalogReader.Read(database),new("","test"),database);
            Assert.Contains("DEFAULT "+emittedDefault,Assert.Single(plan.Script.Tables));
            Assert.Contains("CHECK (([Name] IS NULL) OR ([Name] LIKE N'O''%'))",Assert.Single(plan.Script.Constraints));
        }finally{context.Unload();}
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedAdditionalIndexesReappearInSqlServerCatalog(){
        var id=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var value=new ColumnCatalog(1,"Value",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var xml=new ColumnCatalog(2,"Document",new(DatabaseTypeKind.Xml,true,SqlTypeName:"xml"),false);
        var normalOptions=new SqlIndexOptions(0,false,false,true,true);
        var documents=new TableCatalog("Documents",[id,value,xml],new("PK_Documents",[new("Id",false)],1)){
            AdditionalIndexes=[
                new("DocumentPaths",null,new(SqlAdditionalIndexKind.Xml,false,[],[],normalOptions,"Document",SqlSecondaryXmlIndexKind.Path,"DocumentXml")),
                new("DocumentValues",null,new(SqlAdditionalIndexKind.Xml,false,[],[],normalOptions,"Document",SqlSecondaryXmlIndexKind.Value,"DocumentXml")),
                new("DocumentProperties",null,new(SqlAdditionalIndexKind.Xml,false,[],[],normalOptions,"Document",SqlSecondaryXmlIndexKind.Property,"DocumentXml")),
                new("DocumentXml",null,new(SqlAdditionalIndexKind.Xml,false,[],[],normalOptions,"Document")),
                new("ByValue",null,new(SqlAdditionalIndexKind.Nonclustered,true,[new("Value",true),new("Id",false)],[],normalOptions with{FillFactor=80})),
            ],
        };
        var facts=new TableCatalog("Facts",[id,value],new("PK_Facts",[new("Id",false)],2)){
            AdditionalIndexes=[new("FactsColumnstore",null,new(SqlAdditionalIndexKind.ClusteredColumnstore,false,[],[],new(0,false,false,false,false)))],
        };
        var generated=CSharpDatabaseGenerator.Generate(new("IndexKinds",[new("dbo",[documents,facts])]));
        Assert.DoesNotContain(generated.Files,file=>file.Content.Contains("Kind=\"AdditionalIndexes\"",StringComparison.Ordinal));
        Assert.Contains(generated.Files,file=>file.Content.Contains("XmlColumn=nameof(Document)",StringComparison.Ordinal));
        var context=new AssemblyLoadContext(nameof(PublishedAdditionalIndexesReappearInSqlServerCatalog),isCollectible:true);
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){InitialCatalog="master",Pooling=false};
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_IndexKinds_"+Guid.NewGuid().ToString("N");
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            settings.InitialCatalog=target;
            var actual=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
            foreach(var expected in new[]{documents,facts}){
                var restored=Assert.Single(Assert.Single(actual.Schemas,schema=>schema.Name=="dbo").Tables,table=>table.Name==expected.Name);
                Assert.Equal(
                    expected.AdditionalIndexes!.OrderBy(static index=>index.Name).Select(static index=>JsonSerializer.Serialize(index)),
                    restored.AdditionalIndexes!.OrderBy(static index=>index.Name).Select(static index=>JsonSerializer.Serialize(index)));
            }
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [Fact]
    public void KeylessImportUsesInternalRowIdWithoutExportingIt(){
        var table=new TableCatalog("Bag",[
            new(0,"Value",new(DatabaseTypeKind.Int32,true,SqlTypeName:"int"),false),
            new(1,"__seamlessimportrowid",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false)],null);
        const string tableType="CREATE TYPE [dbo].[BagList] AS TABLE (\n    [Value] [dbo].[BagValue] NULL DEFAULT (-(7))\n);";
        const string sequence="CREATE SEQUENCE [dbo].[BagNumber] AS int START WITH 10 INCREMENT BY 1 MINVALUE 1 MAXVALUE 100 NO CYCLE NO CACHE;";
        const string sequenceState="DECLARE @last sql_variant; SELECT @last=NEXT VALUE FOR [dbo].[BagNumber];";
        var source=new DatabaseCatalog("BagExample",[new("dbo",[table])],"Latin1_General_100_CI_AS"){
            ImportedSqlAliases=new([new("dbo","BagValue",table.Columns[0].Type)],[new("dbo","Bag","Value","dbo","BagValue")]){
                TableTypes=[new("dbo","BagList",new(false,[new("Value","BagValue","dbo",4,10,0,true,null,Default:
                    new(SqlConstraintOperation.Negate,Left:new(SqlConstraintOperation.Int32,Integer:7)))],[]))]
            },
            ImportedSqlSequences=[new("dbo","BagNumber",new("int",null,10,"10","1","1","100",false,false,null),new("10","10",false))]
        };
        var generated=CSharpDatabaseGenerator.Generate(source,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
        Assert.DoesNotContain(generated.Files,file=>file.Content.Contains("__SqlTableRules",StringComparison.Ordinal));
        Assert.DoesNotContain(generated.Files,file=>file.Content.Contains("CREATE SEQUENCE",StringComparison.Ordinal));
        Assert.DoesNotContain(generated.Files,file=>file.Content.Contains("CREATE TYPE",StringComparison.Ordinal));
        Assert.Contains(generated.Files,file=>file.Content.Contains("SqlAliasCatalog SqlAliases=",StringComparison.Ordinal));
        Assert.DoesNotContain(generated.Files,file=>file.Content.Contains("NEXT VALUE FOR",StringComparison.Ordinal));
        var binding=Assert.Single(generated.Tables);
        var internalColumn=Assert.Single(binding.Columns,static column=>column.IsSynthetic);
        Assert.DoesNotContain(table.Columns,column=>string.Equals(column.Name,internalColumn.SourceName,StringComparison.OrdinalIgnoreCase));
        var context=new AssemblyLoadContext("KeylessImport",isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var catalog=SeamlessCatalogReader.Read(assembly.GetType(generated.TypeFullName,true)!).Catalog;
            var restored=Assert.Single(Assert.Single(catalog.Schemas).Tables);
            Assert.Null(restored.PrimaryKey);
            Assert.Equal(table.Columns.Select(static column=>column.Name),restored.Columns.Select(static column=>column.Name));
            var script=SqlServerSchemaScript.Create(catalog);
            Assert.Equal("CREATE TYPE [dbo].[BagValue] FROM int NULL;",Assert.Single(script.AliasTypes));
            Assert.Equal(tableType,Assert.Single(script.TableTypes));
            Assert.Equal(sequence,Assert.Single(script.Sequences));
            Assert.Equal(sequenceState,Assert.Single(script.SequenceStates));
            Assert.Contains("[Value] [dbo].[BagValue] NULL",Assert.Single(script.Tables));
            var oldSequence=JsonSerializer.Deserialize<SqlSequenceDefinition>("""{"Schema":"dbo","Name":"BagNumber","Sql":"CREATE SEQUENCE [dbo].[BagNumber] AS int;","StateSql":[]}""");
            var error=Assert.Throws<InvalidDataException>(()=>SqlServerSchemaScript.Create(catalog with{ImportedSqlSequences=[oldSequence!]}));
            Assert.Contains("dbo.BagNumber",error.Message,StringComparison.Ordinal);
            var oldTableType=JsonSerializer.Deserialize<SqlTableTypeDefinition>("""{"Schema":"dbo","Name":"BagList","Sql":"CREATE TYPE [dbo].[BagList] AS TABLE (Value int);"}""");
            var oldAliases=Assert.IsType<SqlAliasCatalog>(catalog.ImportedSqlAliases) with{TableTypes=[oldTableType!]};
            var oldTypeError=Assert.Throws<InvalidDataException>(()=>SqlServerSchemaScript.Create(catalog with{ImportedSqlAliases=oldAliases}));
            Assert.Contains("dbo.BagList",oldTypeError.Message,StringComparison.Ordinal);
        }finally{context.Unload();}
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedTableTypesPreserveDiskAndMemoryIndexes(){
        var cases=new[]{
            (Source:"WideWorldImporters",Count:4,Probe:"DECLARE @ids [Website].[OrderIDList]; INSERT @ids VALUES (17),(29); SELECT SUM(OrderID) FROM @ids;",Value:46),
            (Source:"AdventureWorks2016_EXT",Count:2,Probe:"DECLARE @orders [Sales].[SalesOrderDetailType_inmem]; INSERT @orders VALUES (2,17,5),(4,29,9); SELECT SUM(OrderQty) FROM @orders WHERE ProductID=29;",Value:4),
        };
        foreach(var (name,count,sql,value) in cases){
            var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
                InitialCatalog=name,ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false,
            };
            var source=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
            var aliases=Assert.IsType<SqlAliasCatalog>(source.ImportedSqlAliases);
            Assert.Equal(count,aliases.TableTypes?.Length);
            var fixture=new DatabaseCatalog("TableTypeRoundTrip",[],source.DefaultCollation){
                ImportedSqlAliases=new(aliases.Types,[]){TableTypes=aliases.TableTypes},ImportedSqlMemoryOptions=source.ImportedSqlMemoryOptions,
            };
            var generated=CSharpDatabaseGenerator.Generate(fixture);
            Assert.DoesNotContain(generated.Files,file=>file.Content.Contains(" AS TABLE (",StringComparison.Ordinal));
            settings.InitialCatalog="master";
            settings.ApplicationIntent=ApplicationIntent.ReadWrite;
            await using var master=new SqlConnection(settings.ConnectionString);
            await master.OpenAsync();
            var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
            var target="Seamless_TableType_"+Guid.NewGuid().ToString("N");
            var context=new AssemblyLoadContext(nameof(PublishedTableTypesPreserveDiskAndMemoryIndexes),isCollectible:true);
            try{
                var assembly=TranslatedViewImport.Compile(context,generated);
                var type=assembly.GetType(generated.TypeFullName,true)!;
                using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
                var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
                Assert.Empty(result.Issues);
                await global::Seamless.Tests.SqlServerTestStorage.VerifyFilesAsync(master,target,directory);
                settings.InitialCatalog=target;
                await using var restored=new SqlConnection(settings.ConnectionString);
                await restored.OpenAsync();
                var restoredTypes=await SqlServerTableTypeCatalogReader.ReadAsync(restored,default);
                Assert.Equal(aliases.TableTypes!.Select(SqlServerSchemaScript.RenderTableType),restoredTypes.Select(SqlServerSchemaScript.RenderTableType));
                await using var command=new SqlCommand(sql,restored);
                Assert.Equal(value,Assert.IsType<int>(await command.ExecuteScalarAsync()));
                output.WriteLine($"{name} → {target}: テーブル型 {count} 件の列、キー、索引と書き込み結果を照合しました。");
            }finally{
                context.Unload();
                await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
            }
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedWideWorldImportersChecksPreserveNullAndJson(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false,
        };
        var source=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var sales=Assert.Single(source.Schemas,static schema=>schema.Name=="Sales");
        const string jsonCheck="CK_Sales_Invoices_ReturnedDeliveryData_Must_Be_Valid_JSON";
        const string pricingCheck="CK_Sales_SpecialDeals_Exactly_One_NOT_NULL_Pricing_Option_Is_Required";
        TableCatalog Projection(string table,string check,params string[] names){
            var sourceTable=Assert.Single(sales.Tables,item=>item.Name==table);
            var id=new ColumnCatalog(0,"TestId",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
            var columns=names.Select((name,index)=>Assert.Single(sourceTable.Columns,item=>item.Name==name) with{Ordinal=index+1});
            return new(table,[id,..columns],new("PK_"+table,[new("TestId",false)]),
                checkConstraints:[Assert.Single(sourceTable.CheckConstraints,item=>item.Name==check)]);
        }
        var invoices=Projection("Invoices",jsonCheck,"ReturnedDeliveryData");
        var deals=Projection("SpecialDeals",pricingCheck,"DiscountAmount","DiscountPercentage","UnitPrice");
        var generated=CSharpDatabaseGenerator.Generate(new("CheckRoundTrip",[new("Sales",[invoices,deals])],source.DefaultCollation));
        Assert.DoesNotContain(generated.Files,file=>file.Content.Contains("isjson([ReturnedDeliveryData])",StringComparison.OrdinalIgnoreCase));
        var context=new AssemblyLoadContext(nameof(PublishedWideWorldImportersChecksPreserveNullAndJson),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_Checks_"+Guid.NewGuid().ToString("N");
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            await Execute("INSERT Sales.Invoices VALUES (1,NULL),(2,N'{\"ok\":true}'),(3,N'[]'); INSERT Sales.SpecialDeals VALUES (1,5,NULL,NULL),(2,NULL,5,NULL),(3,NULL,NULL,5);");
            await Reject("INSERT Sales.Invoices VALUES (4,N'not json');",jsonCheck);
            await Reject("INSERT Sales.Invoices VALUES (5,N'5');",jsonCheck);
            await Reject("INSERT Sales.SpecialDeals VALUES (4,NULL,NULL,NULL);",pricingCheck);
            await Reject("INSERT Sales.SpecialDeals VALUES (5,5,5,NULL);",pricingCheck);
            await Reject("UPDATE Sales.SpecialDeals SET UnitPrice=5 WHERE TestId=1;",pricingCheck);
            output.WriteLine(target+" の CHECK 2 件で NULL、JSON、選択数、更新時の拒否を確認しました。");

            async Task Execute(string sql){using var command=new SqlCommand(sql,restored);await command.ExecuteNonQueryAsync();}
            async Task Reject(string sql,string expected){
                var error=await Assert.ThrowsAsync<SqlException>(()=>Execute(sql));
                Assert.Equal(547,error.Number);
                Assert.Contains(expected,error.Message,StringComparison.Ordinal);
            }
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedOrderTrackingReadsPreserveNullResultSetAndOrder(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016_EXT",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        await using var source=new SqlConnection(settings.ConnectionString);
        await source.OpenAsync();
        var dbo=original.Schemas.Single(static schema=>schema.Name=="dbo");
        var procedures=dbo.Routines.Where(static routine=>SqlServerTransactionalProcedure.IsOrderTracking(routine.SchemaName,routine.Name)
            ||SqlServerTransactionalProcedure.IsOrderTrackingAppend(routine.SchemaName,routine.Name)
            ||routine.Name is "uspLogError" or "uspPrintError").ToArray();
        Assert.Equal(5,procedures.Length);
        var tables=original.Schemas.Single(static schema=>schema.Name=="Sales").Tables
            .Where(static table=>table.Name is "OrderTracking" or "TrackingEvent")
            .Select(static table=>new TableCatalog(table.Name,table.Columns
                .Select(static column=>column with{DefaultDefinition=null,DefaultExpression=null,DefaultConstraintName=null}).ToArray(),
                table.PrimaryKey)).ToArray();
        var fixture=new DatabaseCatalog("OrderTrackingRoundTrip",[
            new("dbo",[dbo.Tables.Single(static table=>table.Name=="ErrorLog")],routines:procedures),new("Sales",tables)
        ],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        Assert.All(generated.Routines,static routine=>Assert.False(routine.IsStub,routine.CompilationDiagnostic));
        var target="Seamless_OrderTracking_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(PublishedOrderTrackingReadsPreserveNullResultSetAndOrder),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            foreach(var table in tables){
                var name="Sales."+SqlServerSchemaScript.Quote(table.Name);
                var columns=string.Join(",",table.Columns.Select(static column=>SqlServerSchemaScript.Quote(column.Name)));
                var filter=table.Name=="OrderTracking"?" WHERE SalesOrderID=46931 OR CarrierTrackingNumber=N'EE3D-4B0A-B6'":"";
                using var command=new SqlCommand("SELECT "+columns+" FROM "+name+filter,source);
                await using var reader=await command.ExecuteReaderAsync();
                using var copy=new SqlBulkCopy(restored,SqlBulkCopyOptions.KeepIdentity,null){DestinationTableName=name};
                foreach(var column in table.Columns){copy.ColumnMappings.Add(column.Name,column.Name);}
                await copy.WriteToServerAsync(reader);
            }
            foreach(var (name,typeOfParameter,matching,missing) in new (string,SqlDbType,object,object)[]{
                ("uspGetOrderTrackingBySalesOrderID",SqlDbType.Int,46931,-1),
                ("uspGetOrderTrackingByTrackingNumber",SqlDbType.NVarChar,"EE3D-4B0A-B6","not present")
            }){
                foreach(var value in new[]{matching,missing,DBNull.Value}){
                    var expected=await Read(source,name,typeOfParameter,value);
                    var actual=await Read(restored,name,typeOfParameter,value);
                    Assert.Equal(expected.Columns,actual.Columns);
                    Assert.Equal(expected.Rows.Length,actual.Rows.Length);
                    for(var index=0;index<expected.Rows.Length;index++){Assert.Equal(expected.Rows[index],actual.Rows[index]);}
                    if(value.Equals(matching)){Assert.NotEmpty(actual.Rows);}
                }
            }
            using var verifyWrite=new SqlCommand("""
                ALTER TABLE Sales.OrderTracking ADD CONSTRAINT CK_OrderTracking_TestEvent CHECK (TrackingEventID>=0);
                EXEC dbo.uspAddOrderTrackingEvent 46931,1,N'既存の追跡番号';
                EXEC dbo.uspAddOrderTrackingEvent -37,1,N'新規の追跡番号';
                EXEC dbo.uspAddOrderTrackingEvent -38,-1,N'書き込み失敗';
                IF NOT EXISTS(SELECT 1 FROM Sales.OrderTracking WHERE EventDetails=N'既存の追跡番号' AND CarrierTrackingNumber=N'EE3D-4B0A-B6')
                    OR NOT EXISTS(SELECT 1 FROM Sales.OrderTracking WHERE SalesOrderID=-37 AND LEN(CarrierTrackingNumber)=25)
                    OR EXISTS(SELECT 1 FROM Sales.OrderTracking WHERE SalesOrderID=-38)
                    OR NOT EXISTS(SELECT 1 FROM dbo.ErrorLog WHERE ErrorNumber=547 AND ErrorProcedure LIKE N'%uspAddOrderTrackingEvent')
                    THROW 51000,N'Order tracking write and error log differ.',1;
                """,restored);
            _=await verifyWrite.ExecuteNonQueryAsync();
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        static async Task<(string[] Columns,object[][] Rows)> Read(SqlConnection connection,string name,SqlDbType type,object value){
            using var command=new SqlCommand("EXEC dbo."+SqlServerSchemaScript.Quote(name)+" @value;",connection);
            command.Parameters.Add("@value",type,25).Value=value;
            await using var reader=await command.ExecuteReaderAsync();
            var columns=Enumerable.Range(0,reader.FieldCount).Select(index=>reader.GetName(index)+":"+reader.GetDataTypeName(index)).ToArray();
            var result=new List<object[]>();
            while(await reader.ReadAsync()){
                var row=new object[reader.FieldCount];
                _=reader.GetValues(row);
                result.Add(row);
            }
            return (columns,result.ToArray());
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedRawJsonArrayFunctionPreservesStringRules(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016_EXT",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        await using var source=new SqlConnection(settings.ConnectionString);
        await source.OpenAsync();
        var routine=original.Schemas.Single(static schema=>schema.Name=="dbo").Routines.Single(static routine=>routine.Name=="ufnToRawJsonArray");
        var fixture=new DatabaseCatalog("RawJsonArrayRoundTrip",[new("dbo",[],routines:[routine])],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        var binding=Assert.Single(generated.Routines);
        Assert.False(binding.IsStub,binding.CompilationDiagnostic);
        var target="Seamless_RawJsonArray_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(PublishedRawJsonArrayFunctionPreservesStringRules),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            await using var connection=new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            foreach(var (json,key) in new (string?,string?)[]{
                ("""[{"id":1},{"id":2}]""","id"),
                ("""[{"ラベル":"東京"},{"ラベル":"京都"}]""","ラベル"),
                ("[{\"id\":\""+new string('x',8200)+"\"},{\"id\":\"y\"}]","id"),
                (null,"id"),("""[{"id":1}]""",null)
            }){
                Assert.Equal(await Read(source,json,key),await Read(connection,json,key));
            }
            var expectedError=await Assert.ThrowsAsync<SqlException>(()=>Read(source,"[]","id"));
            var actualError=await Assert.ThrowsAsync<SqlException>(()=>Read(connection,"[]","id"));
            Assert.Equal(537,actualError.Number);
            Assert.Equal(expectedError.Number,actualError.Number);
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        static async Task<string?> Read(SqlConnection connection,string? json,string? key){
            using var command=new SqlCommand("SELECT dbo.ufnToRawJsonArray(@json,@key);",connection);
            command.Parameters.Add("@json",SqlDbType.NVarChar,-1).Value=(object?)json??DBNull.Value;
            command.Parameters.Add("@key",SqlDbType.NVarChar,400).Value=(object?)key??DBNull.Value;
            return (await command.ExecuteScalarAsync()) as string;
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedSalesOrderInsertRetainsOutputAndTableParameters(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016_EXT",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var sales=original.Schemas.Single(static schema=>schema.Name=="Sales");
        var production=original.Schemas.Single(static schema=>schema.Name=="Production");
        var routines=sales.Routines.Where(static routine=>SqlServerTransactionalProcedure.IsSalesOrderInsert(routine.SchemaName,routine.Name)).ToArray();
        Assert.Equal(2,routines.Length);
        var salesTables=sales.Tables.Where(static table=>table.Name is "SalesOrderDetail_inmem" or "SalesOrderHeader_inmem"
            or "SalesOrderDetail_ondisk" or "SalesOrderHeader_ondisk" or "SpecialOffer_inmem" or "SpecialOffer_ondisk")
            .Select(WithoutRelations).ToArray();
        var productTables=production.Tables.Where(static table=>table.Name is "Product_inmem" or "Product_ondisk")
            .Select(WithoutRelations).ToArray();
        Assert.Equal(6,salesTables.Length);
        Assert.Equal(2,productTables.Length);
        var tableTypes=original.ImportedSqlAliases!.TableTypes!.Where(static table=>table.Schema=="Sales"
            &&table.Name is "SalesOrderDetailType_inmem" or "SalesOrderDetailType_ondisk").ToArray();
        Assert.Equal(2,tableTypes.Length);
        var fixture=new DatabaseCatalog("SalesOrderInsertRoundTrip",[
            new("Sales",salesTables,routines:routines),new("Production",productTables)
        ],original.DefaultCollation){
            ImportedSqlMemoryOptions=Assert.IsType<SqlMemoryOptimizedDatabase>(original.ImportedSqlMemoryOptions),
            ImportedSqlAliases=original.ImportedSqlAliases with{Types=[],Columns=[],TableTypes=tableTypes}
        };
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        Assert.All(generated.Routines,static item=>Assert.False(item.IsStub,item.CompilationDiagnostic));
        var context=new AssemblyLoadContext(nameof(PublishedSalesOrderInsertRetainsOutputAndTableParameters),isCollectible:true);
        var target="Seamless_SalesOrderInsert_"+Guid.NewGuid().ToString("N");
        await using var source=new SqlConnection(settings.ConnectionString);
        await source.OpenAsync();
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            foreach(var table in salesTables.Where(static table=>table.Name.StartsWith("SpecialOffer_",StringComparison.Ordinal))){
                await Copy("Sales",table,"SpecialOfferID IN (1,2)");
            }
            foreach(var table in productTables){await Copy("Production",table,"ProductID=680");}
            foreach(var suffix in new[]{"_ondisk","_inmem"}){
                using var scenario=new SqlCommand($"""
                    IF NOT EXISTS(SELECT 1 FROM sys.parameters WHERE object_id=OBJECT_ID(N'Sales.usp_InsertSalesOrder{suffix}')
                        AND name=N'@SalesOrderID' AND is_output=1)
                        OR NOT EXISTS(SELECT 1 FROM sys.parameters WHERE object_id=OBJECT_ID(N'Sales.usp_InsertSalesOrder{suffix}')
                        AND name=N'@SalesOrderDetails' AND is_readonly=1 AND user_type_id=TYPE_ID(N'Sales.SalesOrderDetailType{suffix}'))
                        THROW 51000,N'OUTPUT or READONLY was lost.',1;
                    DECLARE @lines Sales.SalesOrderDetailType{suffix}, @orderID int;
                    INSERT INTO @lines(OrderQty,ProductID,SpecialOfferID) VALUES(2,680,1),(3,680,2);
                    EXEC Sales.usp_InsertSalesOrder{suffix} @orderID OUTPUT,'20170203',200,121,122,5,@lines;
                    IF @orderID IS NULL OR NOT EXISTS(SELECT 1 FROM Sales.SalesOrderHeader{suffix} WHERE SalesOrderID=@orderID
                        AND DueDate=CONVERT(datetime2,'20170203') AND Status=1 AND OnlineOrderFlag=1 AND SalesPersonID=-1)
                        OR (SELECT COUNT(*) FROM Sales.SalesOrderDetail{suffix} WHERE SalesOrderID=@orderID)<>2
                        OR EXISTS(SELECT 1 FROM Sales.SalesOrderDetail{suffix} WHERE SalesOrderID=@orderID AND OrderQty NOT IN (2,3))
                        THROW 51000,N'Order output, default values or detail rows differ.',1;
                    """,restored);
                _=await scenario.ExecuteNonQueryAsync();
            }
            async Task Copy(string schema,TableCatalog table,string predicate){
                var name=SqlServerSchemaScript.Quote(schema)+"."+SqlServerSchemaScript.Quote(table.Name);
                var writable=table.Columns.Where(static column=>column.ComputedDefinition is null).ToArray();
                using var query=new SqlCommand("SELECT "+string.Join(",",writable.Select(static column=>SqlServerSchemaScript.Quote(column.Name)))
                    +" FROM "+name+" WHERE "+predicate+";",source);
                await using var reader=await query.ExecuteReaderAsync();
                Assert.True(reader.HasRows,name);
                using var copy=new SqlBulkCopy(restored,SqlBulkCopyOptions.KeepIdentity,null){DestinationTableName=name};
                foreach(var column in writable){copy.ColumnMappings.Add(column.Name,column.Name);}
                await copy.WriteToServerAsync(reader);
            }
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
        static TableCatalog WithoutRelations(TableCatalog table)=>new(table.Name,table.Columns,table.PrimaryKey){MemoryOptimized=table.MemoryOptimized};
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedNativeTableFunctionsKeepRowsAndCatalogShape(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016_EXT",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        await using var source=new SqlConnection(settings.ConnectionString);
        await source.OpenAsync();
        var sales=original.Schemas.Single(static schema=>schema.Name=="Sales");
        var routines=sales.Routines.Where(static routine=>routine.Name is "vSalesOrderDetail_extended_inmem" or "vSalesOrderHeader_extended_inmem").ToArray();
        Assert.Equal(2,routines.Length);
        var shipping=sales.Routines.Where(static routine=>routine.Name is "usp_UpdateSalesOrderShipInfo_native"
            or "usp_UpdateSalesOrderShipInfo_inmem" or "usp_UpdateSalesOrderShipInfo_ondisk").ToArray();
        Assert.Equal(3,shipping.Length);
        var tables=sales.Tables.Where(static table=>table.Name is "SalesOrderDetail_inmem" or "SalesOrderHeader_inmem"
            or "SalesOrderDetail_ondisk" or "SalesOrderHeader_ondisk" or "SalesOrderDetail" or "SalesOrderHeader" or "SpecialOfferProduct_inmem")
            .Select(static table=>new TableCatalog(table.Name,table.Columns
                .Select(static column=>column with{DefaultDefinition=null,DefaultExpression=null,DefaultConstraintName=null}).ToArray(),table.PrimaryKey){
                    MemoryOptimized=table.MemoryOptimized
                }).ToArray();
        Assert.Equal(7,tables.Length);
        var demo=original.Schemas.Single(static schema=>schema.Name=="Demo");
        var fixture=new DatabaseCatalog("NativeTableFunctionsRoundTrip",[
            new("Sales",tables,routines:[..routines,..shipping]),new("Demo",demo.Tables,routines:demo.Routines)
        ],original.DefaultCollation){
            ImportedSqlMemoryOptions=Assert.IsType<SqlMemoryOptimizedDatabase>(original.ImportedSqlMemoryOptions)
        };
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        Assert.All(generated.Routines,static routine=>Assert.False(routine.IsStub,routine.CompilationDiagnostic));
        var target="Seamless_NativeTableFunctions_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(PublishedNativeTableFunctionsKeepRowsAndCatalogShape),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            foreach(var table in tables.Where(static table=>table.Name!="SpecialOfferProduct_inmem")){
                var name="Sales."+SqlServerSchemaScript.Quote(table.Name);
                var loaded=table.Columns.Where(static column=>column.ComputedDefinition is null).ToArray();
                var columns=string.Join(",",loaded.Select(static column=>SqlServerSchemaScript.Quote(column.Name)));
                using var query=new SqlCommand("SELECT "+columns+" FROM "+name+" WHERE SalesOrderID IN (43659,43875);",source);
                await using var reader=await query.ExecuteReaderAsync();
                using var copy=new SqlBulkCopy(restored,SqlBulkCopyOptions.KeepIdentity,null){DestinationTableName=name};
                foreach(var column in loaded){copy.ColumnMappings.Add(column.Name,column.Name);}
                await copy.WriteToServerAsync(reader);
            }
            foreach(var routine in routines){
                using(var declaration=new SqlCommand("SELECT OBJECT_DEFINITION(OBJECT_ID(@name));",restored)){
                    declaration.Parameters.AddWithValue("@name","Sales."+routine.Name);
                    output.WriteLine((string)(await declaration.ExecuteScalarAsync())!);
                }
                using var metadata=new SqlCommand("SELECT uses_native_compilation,is_schema_bound FROM sys.sql_modules WHERE object_id=OBJECT_ID(@name);",restored);
                metadata.Parameters.AddWithValue("@name","Sales."+routine.Name);
                await using(var reader=await metadata.ExecuteReaderAsync()){
                    Assert.True(await reader.ReadAsync());
                    Assert.True(reader.GetBoolean(0));
                    Assert.True(reader.GetBoolean(1));
                }
                var expected=await Rows(source,routine.Name);
                var actual=await Rows(restored,routine.Name);
                Assert.Equal(expected.Shape,actual.Shape);
                Assert.NotEmpty(expected.Values);
                Assert.Equal(expected.Values.Length,actual.Values.Length);
                for(var index=0;index<expected.Values.Length;index++){Assert.Equal(expected.Values[index],actual.Values[index]);}
            }
            using var shipped=new SqlCommand("""
                IF NOT EXISTS(SELECT 1 FROM sys.sql_modules WHERE object_id=OBJECT_ID(N'Sales.usp_UpdateSalesOrderShipInfo_native')
                              AND uses_native_compilation=1 AND is_schema_bound=1)
                    THROW 51000,N'Native compilation settings are missing.',1;
                DECLARE @revision tinyint=(SELECT RevisionNumber FROM Sales.SalesOrderHeader_inmem WHERE SalesOrderID=43659);
                EXEC Sales.usp_UpdateSalesOrderShipInfo_native 43659,'20160102',NULL,2,0.125,14,N'NEW-123';
                IF NOT EXISTS(SELECT 1 FROM Sales.SalesOrderHeader_inmem WHERE SalesOrderID=43659 AND RevisionNumber=@revision+1
                    AND ShipDate=CONVERT(datetime2,'20160102') AND Freight=14 AND TaxAmt=CONVERT(money,SubTotal*CONVERT(smallmoney,0.125)))
                    OR EXISTS(SELECT 1 FROM Sales.SalesOrderDetail_inmem WHERE SalesOrderID=43659
                        AND (CarrierTrackingNumber<>N'NEW-123' OR CarrierTrackingNumber IS NULL))
                    THROW 51000,N'Native shipment updates differ.',1;
                DECLARE @before datetime2=SYSDATETIME();
                EXEC Sales.usp_UpdateSalesOrderShipInfo_ondisk @SalesOrderID=43659,@Status=4,@Freight=20,@CarrierTrackingNumber=N'DISK';
                EXEC Sales.usp_UpdateSalesOrderShipInfo_inmem @SalesOrderID=43659,@Status=4,@Freight=21,@CarrierTrackingNumber=N'MEM';
                IF NOT EXISTS(SELECT 1 FROM Sales.SalesOrderHeader_ondisk WHERE SalesOrderID=43659 AND TaxAmt=0 AND Freight=20 AND ShipDate>=@before AND Status=4)
                    OR NOT EXISTS(SELECT 1 FROM Sales.SalesOrderHeader_inmem WHERE SalesOrderID=43659 AND TaxAmt=0 AND Freight=21 AND ShipDate>=@before AND Status=4)
                    OR EXISTS(SELECT 1 FROM Sales.SalesOrderDetail_ondisk WHERE SalesOrderID=43659 AND (CarrierTrackingNumber<>N'DISK' OR CarrierTrackingNumber IS NULL))
                    OR EXISTS(SELECT 1 FROM Sales.SalesOrderDetail_inmem WHERE SalesOrderID=43659 AND (CarrierTrackingNumber<>N'MEM' OR CarrierTrackingNumber IS NULL))
                    THROW 51000,N'Shipment wrappers did not use the SQL parameter defaults.',1;
                UPDATE Sales.SalesOrderHeader_inmem SET RevisionNumber=255 WHERE SalesOrderID=43659;
                BEGIN TRY
                    EXEC Sales.usp_UpdateSalesOrderShipInfo_inmem 43659,'20160103',NULL,3,0.125,15,N'ROLLBACK-456';
                    THROW 51000,N'An overflow was expected.',1;
                END TRY
                BEGIN CATCH
                    IF ERROR_NUMBER()<>8115 THROW;
                END CATCH;
                IF EXISTS(SELECT 1 FROM Sales.SalesOrderDetail_inmem WHERE SalesOrderID=43659 AND CarrierTrackingNumber=N'ROLLBACK-456')
                    OR NOT EXISTS(SELECT 1 FROM Sales.SalesOrderHeader_inmem WHERE SalesOrderID=43659 AND RevisionNumber=255 AND Freight=21)
                    THROW 51000,N'The atomic procedure did not roll back both writes.',1;
                """,restored);
            _=await shipped.ExecuteNonQueryAsync();
            using var demoRun=new SqlCommand("""
                EXEC Demo.usp_DemoReset;
                IF EXISTS(SELECT SalesOrderID,Freight FROM Sales.SalesOrderHeader
                          EXCEPT SELECT SalesOrderID,Freight FROM Sales.SalesOrderHeader_inmem)
                    OR EXISTS(SELECT SalesOrderID,Freight FROM Sales.SalesOrderHeader
                          EXCEPT SELECT SalesOrderID,Freight FROM Sales.SalesOrderHeader_ondisk)
                    OR EXISTS(SELECT SalesOrderID,SalesOrderDetailID,CarrierTrackingNumber FROM Sales.SalesOrderDetail
                          EXCEPT SELECT SalesOrderID,SalesOrderDetailID,CarrierTrackingNumber FROM Sales.SalesOrderDetail_ondisk)
                    THROW 51000,N'The demo reset did not restore order data and identity values.',1;
                INSERT INTO Sales.SpecialOfferProduct_inmem(SpecialOfferID,ProductID,ModifiedDate)
                    VALUES (1,1,SYSDATETIME()),(1,2,SYSDATETIME()),(1,3,SYSDATETIME()),
                           (1,4,SYSDATETIME()),(1,5,SYSDATETIME()),(1,6,SYSDATETIME());
                EXEC Demo.usp_DemoInitSeed;
                IF (SELECT COUNT(*) FROM Demo.DemoSalesOrderHeaderSeed)<>2
                    OR (SELECT COUNT(*) FROM Demo.DemoSalesOrderDetailSeed)<>6
                    OR (SELECT COUNT(*) FROM Demo.DemoSalesOrderDetailSeed WHERE OrderID=1)<>3
                    THROW 51000,N'The demo seed rows or default item count differ.',1;
                EXEC Demo.usp_DemoInitSeed @items_per_order=2;
                IF (SELECT COUNT(*) FROM Demo.DemoSalesOrderHeaderSeed)<>2
                    OR (SELECT COUNT(*) FROM Demo.DemoSalesOrderDetailSeed)<>12
                    OR NOT EXISTS(SELECT 1 FROM sys.stats WHERE object_id=OBJECT_ID(N'Demo.DemoSalesOrderDetailSeed') AND no_recompute=1)
                    THROW 51000,N'The demo seed cursor or statistics options differ.',1;
                """,restored);
            _=await demoRun.ExecuteNonQueryAsync();
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        static async Task<(string[] Shape,object[][] Values)> Rows(SqlConnection connection,string function){
            using var command=new SqlCommand("SELECT * FROM Sales."+SqlServerSchemaScript.Quote(function)+"() WHERE SalesOrderID IN (43659,43875) ORDER BY 1,2;",connection);
            await using var reader=await command.ExecuteReaderAsync();
            var shape=reader.GetColumnSchema().Select(static column=>
                $"{column.ColumnName}:{column.DataTypeName}:{column.ColumnSize}:{column.NumericPrecision}:{column.NumericScale}:{column.AllowDBNull}").ToArray();
            var rows=new List<object[]>();
            while(await reader.ReadAsync()){
                var values=new object[reader.FieldCount];
                _=reader.GetValues(values);
                rows.Add(values);
            }
            return (shape,rows.ToArray());
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedNativeStatusFunctionsKeepAtomicOptionsAndValues(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016_EXT",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        await using var source=new SqlConnection(settings.ConnectionString);
        await source.OpenAsync();
        var functions=original.Schemas.Single(static schema=>schema.Name=="dbo").Routines.Where(static routine=>routine.Name is
            "ufnGetDocumentStatusText_native" or "ufnGetPurchaseOrderStatusText_native" or "ufnGetSalesOrderStatusText_native"
            or "ufnLeadingZeros_native" or "ufnGetAccountingStartDate_native" or "ufnGetAccountingEndDate_native").ToArray();
        Assert.Equal(6,functions.Length);
        var fixture=new DatabaseCatalog("NativeStatusRoundTrip",[new("dbo",[],routines:functions)],original.DefaultCollation){
            ImportedSqlMemoryOptions=Assert.IsType<SqlMemoryOptimizedDatabase>(original.ImportedSqlMemoryOptions)
        };
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        Assert.All(generated.Routines,static routine=>Assert.False(routine.IsStub,routine.CompilationDiagnostic));
        var target="Seamless_NativeStatus_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(PublishedNativeStatusFunctionsKeepAtomicOptionsAndValues),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            await using var connection=new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            foreach(var function in functions){
                using var metadata=new SqlCommand("SELECT uses_native_compilation,is_schema_bound FROM sys.sql_modules WHERE object_id=OBJECT_ID(@name);",connection);
                metadata.Parameters.AddWithValue("@name","dbo."+function.Name);
                await using(var reader=await metadata.ExecuteReaderAsync()){
                    Assert.True(await reader.ReadAsync());
                    Assert.True(reader.GetBoolean(0));
                    Assert.True(reader.GetBoolean(1));
                }
                if(function.Parameters.Count==0){
                    var sql="SELECT [dbo]."+SqlServerSchemaScript.Quote(function.Name)+"();";
                    using var originalDate=new SqlCommand(sql,source);
                    using var restoredDate=new SqlCommand(sql,connection);
                    Assert.Equal(Assert.IsType<DateTime>(await originalDate.ExecuteScalarAsync()),await restoredDate.ExecuteScalarAsync());
                    continue;
                }
                var typeOfParameter=function.Name=="ufnLeadingZeros_native"?SqlDbType.Int:SqlDbType.TinyInt;
                int?[] cases=typeOfParameter==SqlDbType.Int?[null,0,42,-42,12345678,123456789,int.MinValue,int.MaxValue]
                    :[null,0,1,2,3,4,5,6,7,255];
                foreach(var input in cases){
                    Assert.Equal(await ReadResult(source,function.Name,typeOfParameter,input),await ReadResult(connection,function.Name,typeOfParameter,input));
                }
            }
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        static async Task<string?> ReadResult(SqlConnection connection,string function,SqlDbType type,int? status){
            using var command=new SqlCommand("SELECT [dbo]."+SqlServerSchemaScript.Quote(function)+"(@status);",connection);
            command.Parameters.Add("@status",type).Value=(object?)status??DBNull.Value;
            return (await command.ExecuteScalarAsync()) as string;
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedAdventureWorksStatusAndAccountingFunctionsPreserveResults(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        await using var source=new SqlConnection(settings.ConnectionString);
        await source.OpenAsync();
        var dbo=original.Schemas.Single(static schema=>schema.Name=="dbo");
        var functions=dbo.Routines.Where(static routine=>routine.Name is
            "ufnGetDocumentStatusText" or "ufnGetPurchaseOrderStatusText" or "ufnGetSalesOrderStatusText").ToArray();
        Assert.Equal(3,functions.Length);
        var accounting=dbo.Routines.Single(static routine=>routine.Name=="ufnGetAccountingEndDate");
        var fixture=new DatabaseCatalog("StatusFunctionsRoundTrip",[new("dbo",[],routines:[..functions,accounting])],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(fixture,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
        Assert.DoesNotContain("RoutineRules=",Assert.Single(generated.Files).Content);
        var target="Seamless_StatusFunctions_"+Guid.NewGuid().ToString("N");
        var file=Path.Combine(Path.GetTempPath(),target+".sql");
        var context=new AssemblyLoadContext(nameof(PublishedAdventureWorksStatusAndAccountingFunctionsPreserveResults),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            settings.InitialCatalog=target;
            await using var connection=new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            foreach(var function in functions){
                using var readType=new SqlCommand("SELECT TYPE_NAME(user_type_id),max_length FROM sys.parameters WHERE object_id=OBJECT_ID(@name) AND parameter_id=0;",connection);
                readType.Parameters.Add("@name",SqlDbType.NVarChar,128).Value="dbo."+function.Name;
                await using(var result=await readType.ExecuteReaderAsync()){
                    Assert.True(await result.ReadAsync());
                    Assert.Equal(("nvarchar",(short)-1),(result.GetString(0),result.GetInt16(1)));
                }
                foreach(var input in new byte?[]{null,0,1,2,3,4,5,6,7,255}){
                    Assert.Equal(await ReadStatus(source,function.Name,input),await ReadStatus(connection,function.Name,input));
                }
            }
            var originalEnd=await ReadAccountingEnd(source);
            Assert.Equal(("2004-06-30 23:59:59.997","datetime"),originalEnd);
            Assert.Equal(await ReadAccountingEnd(source,widen:true),await ReadAccountingEnd(connection));
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        static async Task<string?> ReadStatus(SqlConnection connection,string function,byte? status){
            using var command=new SqlCommand("SELECT [dbo]."+SqlServerSchemaScript.Quote(function)+"(@status);",connection);
            command.Parameters.Add("@status",SqlDbType.TinyInt).Value=(object?)status??DBNull.Value;
            return (await command.ExecuteScalarAsync()) as string;
        }
        static async Task<(string Value,string Type)> ReadAccountingEnd(SqlConnection connection,bool widen=false){
            var value=widen?"CONVERT(datetime2(7),dbo.ufnGetAccountingEndDate())":"dbo.ufnGetAccountingEndDate()";
            using var command=new SqlCommand($"SELECT CONVERT(varchar(33),{value},121), CONVERT(varchar(16),SQL_VARIANT_PROPERTY({value},'BaseType'));",connection);
            await using var result=await command.ExecuteReaderAsync();
            Assert.True(await result.ReadAsync());
            return (result.GetString(0),result.GetString(1));
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedAdventureWorksHistoryFunctionsPreserveMoneyAndDateBoundaries(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        await using var source=new SqlConnection(settings.ConnectionString);
        await source.OpenAsync();
        var functions=original.Schemas.Single(static schema=>schema.Name=="dbo").Routines.Where(static routine=>routine.Name is
            "ufnGetProductDealerPrice" or "ufnGetProductListPrice" or "ufnGetProductStandardCost").ToArray();
        Assert.Equal(3,functions.Length);
        var stock=original.Schemas.Single(static schema=>schema.Name=="dbo").Routines.Single(static routine=>routine.Name=="ufnGetStock");
        var production=original.Schemas.Single(static schema=>schema.Name=="Production");
        TableCatalog Project(string name,params string[] fields){
            var table=production.Tables.Single(item=>item.Name==name);
            var columns=table.Columns.Where(column=>fields.Contains(column.Name,StringComparer.Ordinal))
                .Select((column,index)=>column with{Ordinal=index,IsIdentity=false,DefaultDefinition=null,DefaultExpression=null,DefaultConstraintName=null}).ToArray();
            return new(name,columns,table.PrimaryKey);
        }
        var tables=new[]{Project("Product","ProductID"),Project("ProductListPriceHistory","ProductID","StartDate","EndDate","ListPrice"),
            Project("ProductCostHistory","ProductID","StartDate","EndDate","StandardCost"),Project("ProductInventory","ProductID","LocationID","Quantity")};
        var fixture=new DatabaseCatalog("MoneyHistoryRoundTrip",[new("dbo",[],routines:[..functions,stock]),new("Production",tables)],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(fixture,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
        Assert.DoesNotContain("RoutineRules=",Assert.Single(generated.Files).Content);
        var target="Seamless_MoneyHistory_"+Guid.NewGuid().ToString("N");
        var file=Path.Combine(Path.GetTempPath(),target+".sql");
        var context=new AssemblyLoadContext(nameof(PublishedAdventureWorksHistoryFunctionsPreserveMoneyAndDateBoundaries),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            var sql=await File.ReadAllTextAsync(file);
            Assert.Contains("SUM(",sql);
            Assert.DoesNotContain("COALESCE(SUM(",sql);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            settings.InitialCatalog=target;
            await using var connection=new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            foreach(var table in tables){
                var relation="[Production]."+SqlServerSchemaScript.Quote(table.Name);
                var projection=string.Join(",",table.Columns.Select(static column=>SqlServerSchemaScript.Quote(column.Name)));
                using var originalRows=new SqlCommand($"SELECT {projection} FROM {relation} WHERE ProductID IN (1,707);",source);
                await using var rows=await originalRows.ExecuteReaderAsync();
                using var destination=new SqlBulkCopy(connection){DestinationTableName=relation};
                foreach(var column in table.Columns){destination.ColumnMappings.Add(column.Name,column.Name);}
                await destination.WriteToServerAsync(rows);
            }
            foreach(var function in functions){
                using var readType=new SqlCommand("SELECT TYPE_NAME(user_type_id) FROM sys.parameters WHERE object_id=OBJECT_ID(@name) AND parameter_id=0;",connection);
                readType.Parameters.Add("@name",SqlDbType.NVarChar,128).Value="dbo."+function.Name;
                Assert.Equal("money",await readType.ExecuteScalarAsync());
                foreach(var date in new DateTime?[]{null,new(2011,5,30),new(2011,5,31),new(2012,5,29),new(2012,5,30),new(2013,5,30),new(2026,11,26)}){
                    Assert.Equal(await ReadPrice(source,function.Name,707,date),await ReadPrice(connection,function.Name,707,date));
                }
                Assert.Null(await ReadPrice(connection,function.Name,-1,new(2026,11,26)));
            }
            Assert.True(await ReadStock(source,1)>0);
            foreach(var product in new int?[]{1,707,-1,null}){
                Assert.Equal(await ReadStock(source,product),await ReadStock(connection,product));
            }
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        static async Task<decimal?> ReadPrice(SqlConnection connection,string function,int productId,DateTime? date){
            using var command=new SqlCommand("SELECT [dbo]."+SqlServerSchemaScript.Quote(function)+"(@product,@date);",connection);
            command.Parameters.Add("@product",SqlDbType.Int).Value=productId;
            command.Parameters.Add("@date",SqlDbType.DateTime).Value=(object?)date??DBNull.Value;
            return await command.ExecuteScalarAsync() is decimal value?value:null;
        }
        static async Task<int> ReadStock(SqlConnection connection,int? productId){
            using var command=new SqlCommand("SELECT dbo.ufnGetStock(@product);",connection);
            command.Parameters.Add("@product",SqlDbType.Int).Value=(object?)productId??DBNull.Value;
            return Assert.IsType<int>(await command.ExecuteScalarAsync());
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedAdventureWorksAccountNumberRestoresFunctionBeforeComputedColumn(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        await using var source=new SqlConnection(settings.ConnectionString);
        await source.OpenAsync();
        var function=original.Schemas.Single(static schema=>schema.Name=="dbo").Routines.Single(static routine=>routine.Name=="ufnLeadingZeros");
        var customer=original.Schemas.Single(static schema=>schema.Name=="Sales").Tables.Single(static table=>table.Name=="Customer");
        var columns=customer.Columns.Where(static column=>column.Name is "CustomerID" or "AccountNumber")
            .Select((column,index)=>column with{Ordinal=index,IsIdentity=false,IsIdentityNotForReplication=false,InitialIdentityValue=null}).ToArray();
        var accountIndex=Assert.Single(customer.AdditionalIndexes!,static index=>index.Name=="AK_Customer_AccountNumber");
        var table=new TableCatalog("Customer",columns,new("PK_Customer",[new("CustomerID",false)])){AdditionalIndexes=[accountIndex]};
        var fixture=new DatabaseCatalog("AccountNumberRoundTrip",[
            new("dbo",[],routines:[function]),new("Sales",[table])],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        Assert.DoesNotContain("RoutineRules=",Assert.Single(generated.Files).Content,StringComparison.Ordinal);
        var target="Seamless_AccountNumber_"+Guid.NewGuid().ToString("N");
        var file=Path.Combine(Path.GetTempPath(),target+".sql");
        var context=new AssemblyLoadContext(nameof(PublishedAdventureWorksAccountNumberRestoresFunctionBeforeComputedColumn),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            var sql=await File.ReadAllTextAsync(file);
            var declaration=sql.IndexOf("CREATE FUNCTION [dbo].[ufnLeadingZeros]",StringComparison.Ordinal);
            var createTable=sql.IndexOf("CREATE TABLE [Sales].[Customer]",StringComparison.Ordinal);
            Assert.True(declaration>=0&&createTable>declaration);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            settings.InitialCatalog=target;
            await using var connection=new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            foreach(var input in new int?[]{null,0,42,-42,12345678,int.MinValue,int.MaxValue}){
                Assert.Equal(await LeadingZeros(source,input),await LeadingZeros(connection,input));
            }
            using var verify=new SqlCommand("""
                IF OBJECTPROPERTY(OBJECT_ID(N'dbo.ufnLeadingZeros'),'IsSchemaBound')<>1
                    THROW 51000,N'Schema binding was not restored.',1;
                IF NOT EXISTS (SELECT 1 FROM sys.parameters WHERE object_id=OBJECT_ID(N'dbo.ufnLeadingZeros')
                    AND parameter_id=0 AND TYPE_NAME(user_type_id)=N'varchar' AND max_length=8)
                    THROW 51000,N'The ANSI return type was not restored.',1;
                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'Sales.Customer')
                    AND name=N'AK_Customer_AccountNumber' AND is_unique=1)
                    THROW 51000,N'The unique computed index was not restored.',1;
                SET ARITHABORT ON;
                INSERT Sales.Customer(CustomerID) VALUES (42);
                SELECT AccountNumber FROM Sales.Customer WHERE CustomerID=42;
                """,connection);
            Assert.Equal("AW00000042",await verify.ExecuteScalarAsync());
            var restored=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
            var actual=restored.Schemas.Single(static schema=>schema.Name=="Sales").Tables.Single();
            Assert.False(table.Columns.Single(static column=>column.Name=="AccountNumber").IsComputedPersisted);
            Assert.True(actual.Columns.Single(static column=>column.Name=="AccountNumber").IsComputedPersisted);
            var expected=table with{Columns=table.Columns.Select(static column=>column.Name=="AccountNumber"
                ?column with{IsComputedPersisted=true}:column).ToArray()};
            var differences=CompareTable("Sales",expected,actual).ToArray();
            Assert.True(differences.Length==0,string.Join(Environment.NewLine,differences));
            output.WriteLine("関数7入力、SCHEMABINDING、テーブルより先の作成、口座番号の値・列定義・一意索引を確認。");
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        static async Task<string?> LeadingZeros(SqlConnection connection,int? value){
            using var command=new SqlCommand("SELECT dbo.ufnLeadingZeros(@value);",connection);
            command.Parameters.Add("@value",SqlDbType.Int).Value=(object?)value??DBNull.Value;
            return (await command.ExecuteScalarAsync()) as string;
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedAdventureWorksDeleteTriggersPreserveRollback(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var dbo=original.Schemas.Single(static schema=>schema.Name=="dbo");
        var specs=new[]{("HumanResources","Employee","dEmployee","CurrentFlag","Employees cannot be deleted."),
            ("Purchasing","Vendor","dVendor","ActiveFlag","Vendors cannot be deleted.")};
        var tables=specs.Select(spec=>{
            var table=original.Schemas.Single(schema=>schema.Name==spec.Item1).Tables.Single(item=>item.Name==spec.Item2);
            var trigger=table.Triggers.Single(item=>item.Name==spec.Item3);
            var columns=table.Columns.Where(column=>column.Name=="BusinessEntityID"||column.Name==spec.Item4)
                .Select((column,index)=>new ColumnCatalog(index,column.Name,column.Type,false)).ToArray();
            return new SchemaCatalog(spec.Item1,[new TableCatalog(table.Name,columns,table.PrimaryKey,triggers:[trigger])]);
        }).ToArray();
        var procedures=dbo.Routines.Where(static routine=>routine.Name is "uspLogError" or "uspPrintError").ToArray();
        var fixture=new DatabaseCatalog("DeleteTriggerRoundTrip",[
            ..tables,new("dbo",[dbo.Tables.Single(static table=>table.Name=="ErrorLog")],routines:procedures)],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        const string probe="""
            public static class VendorDeleteProbe{
                public static bool Verify(){
                    using var db=new DeleteTriggerRoundTrip.DatabaseContainer(global::Seamless.Database.DatabaseContainerOptions.InMemory);
                    global::Seamless.Database.DatabaseContainer container=db;
                    var vendors=db.Purchasing.Vendor;
                    vendors.Insert(new(new(1),default));
                    using(var empty=container.BeginTransaction()){
                        vendors.Insert(new(new(2),default));
                        if(vendors.Delete(new(0))){return false;}
                        empty.Commit();
                    }
                    if(!RejectDelete()){return false;}
                    try{vendors.DeleteAll();return false;}
                    catch(global::Seamless.Database.Query.SqlQueryException error)when(error.Number==3609){}
                    using(var active=container.BeginTransaction()){
                        vendors.Insert(new(new(3),default));
                        if(!RejectDelete()||!active.IsRollbackOnly){return false;}
                    }
                    using(var active=db.BeginTransaction()){
                        active.Purchasing.Vendor.Insert(new(new(4),default));
                        try{active.Purchasing.Vendor.Delete(new(1));return false;}
                        catch(global::Seamless.Database.Query.SqlQueryException error)when(error.Number==3609){}
                        try{active.Commit();return false;}
                        catch(global::System.InvalidOperationException){}
                    }
                    return vendors.ContainsKey(new(1))&&vendors.ContainsKey(new(2))
                        &&!vendors.ContainsKey(new(3))&&!vendors.ContainsKey(new(4));

                    bool RejectDelete(){
                        try{vendors.Delete(new(1));return false;}
                        catch(global::Seamless.Database.Query.SqlQueryException error)when(error.Number==3609){
                            return error.Message.Contains("Vendors cannot be deleted.",global::System.StringComparison.Ordinal);
                        }
                    }
                }
            }
            """;
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_DeleteTrigger_"+Guid.NewGuid().ToString("N");
        var oracle=target+"_oracle";
        var file=Path.Combine(Path.GetTempPath(),target+".sql");
        var context=new AssemblyLoadContext(nameof(PublishedAdventureWorksDeleteTriggersPreserveRollback),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated with{Files=[..generated.Files,new("VendorDeleteProbe.cs",probe)]});
            Assert.Equal(true,assembly.GetType("VendorDeleteProbe",true)!.GetMethod("Verify")!.Invoke(null,null));
            var vendor=tables.Single(schema=>schema.Name=="Purchasing").Tables.Single();
            var disabled=vendor.Triggers.Single() with{Name="RenamedVendorRejection",IsDisabled=true};
            var disabledCatalog=new DatabaseCatalog("DisabledVendorTrigger",[
                new("Purchasing",[vendor with{Triggers=[disabled]}])],original.DefaultCollation);
            var disabledSource=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(
                disabledCatalog,new ViewImportOptions(new SqlServerViewTranslator())));
            const string disabledProbe="""
                public static class DisabledVendorDeleteProbe{
                    public static bool Verify(){
                        using var db=new DisabledVendorTrigger.DatabaseContainer(global::Seamless.Database.DatabaseContainerOptions.InMemory);
                        var vendors=db.Purchasing.Vendor;
                        vendors.Insert(new(new(1),default));
                        return vendors.Delete(new(1))&&!vendors.ContainsKey(new(1));
                    }
                }
                """;
            var disabledContext=new AssemblyLoadContext(nameof(PublishedAdventureWorksDeleteTriggersPreserveRollback)+"Disabled",isCollectible:true);
            try{
                var disabledAssembly=TranslatedViewImport.Compile(disabledContext,
                    disabledSource with{Files=[..disabledSource.Files,new("DisabledVendorDeleteProbe.cs",disabledProbe)]});
                Assert.Equal(true,disabledAssembly.GetType("DisabledVendorDeleteProbe",true)!.GetMethod("Verify")!.Invoke(null,null));
                var disabledType=disabledAssembly.GetType(disabledSource.TypeFullName,true)!;
                var retained=Assert.Single(Assert.Single(Assert.Single(SeamlessCatalogReader.Read(disabledType).Catalog.Schemas).Tables).Triggers);
                Assert.Equal(disabled.Name,retained.Name);
                Assert.True(retained.IsDisabled);
            }finally{disabledContext.Unload();}
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,oracle,directory,file,original.DefaultCollation);
            settings.InitialCatalog=oracle;
            await using var baseline=new SqlConnection(settings.ConnectionString);
            await baseline.OpenAsync();
            foreach(var schema in tables){
                var trigger=schema.Tables.Single().Triggers.Single();
                await Run(baseline,"DROP TRIGGER "+Name(schema.Name,trigger.Name)+";");
                await Run(baseline,trigger.Definition!);
            }
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            foreach(var (schema,table,trigger,flag,notice) in specs){
                var expected=await Verify(baseline,schema,table,trigger,flag,notice);
                var actual=await Verify(restored,schema,table,trigger,flag,notice);
                Assert.Equal(expected,actual);
                output.WriteLine($"{schema}.{trigger} の対象0行・複数行、通知、ロールバックを照合しました。");
            }
        }catch(InvalidDataException){
            await File.WriteAllTextAsync(Path.ChangeExtension(file,".cs"),generated.Files.Single().Content);
            throw;
        }finally{
            context.Unload();
            try{await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,oracle,directory);}
            finally{await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);}
        }

        static string Name(string schema,string item)=>SqlServerSchemaScript.Quote(schema)+"."+SqlServerSchemaScript.Quote(item);
        static async Task Run(SqlConnection connection,string sql){using var command=new SqlCommand(sql,connection);await command.ExecuteNonQueryAsync();}

        static async Task<string> Verify(SqlConnection connection,string schema,string table,string trigger,string flag,string notice){
            var relation=Name(schema,table);
            await Run(connection,$"SET NOCOUNT ON; CREATE TABLE #Marker(Id int); INSERT {relation}(BusinessEntityID,{SqlServerSchemaScript.Quote(flag)}) VALUES(1,1),(2,1);");
            using(var metadata=new SqlCommand("""
                SELECT COUNT(*) FROM sys.triggers t JOIN sys.trigger_events e ON e.object_id=t.object_id
                WHERE t.object_id=OBJECT_ID(@name) AND t.is_not_for_replication=1 AND t.is_instead_of_trigger=1 AND e.type_desc=N'DELETE';
                """,connection)){
                metadata.Parameters.AddWithValue("@name",Name(schema,trigger));
                Assert.Equal(1,await metadata.ExecuteScalarAsync());
            }
            var messages=new List<SqlError>();
            SqlInfoMessageEventHandler handler=(_,args)=>messages.AddRange(args.Errors.Cast<SqlError>());
            connection.InfoMessage+=handler;
            try{
                await Run(connection,$"BEGIN TRANSACTION; INSERT #Marker VALUES(1); DELETE FROM {relation} WHERE BusinessEntityID=0; COMMIT TRANSACTION;");
                Assert.Empty(messages);
                using(var marker=new SqlCommand("SELECT COUNT(*) FROM #Marker;",connection)){Assert.Equal(1,await marker.ExecuteScalarAsync());}
                await Run(connection,"DELETE FROM #Marker;");
                // SqlClient can defer an informational token until after the batch has failed.
                connection.FireInfoMessageEventOnUserErrors=true;
                try{
                    await Run(connection,$"BEGIN TRANSACTION; INSERT #Marker VALUES(2); DELETE FROM {relation} WHERE BusinessEntityID IN (1,2);");
                }catch(SqlException stopped){
                    messages.AddRange(stopped.Errors.Cast<SqlError>());
                }finally{
                    connection.FireInfoMessageEventOnUserErrors=false;
                }
                Assert.Single(messages,static error=>error.Number==3609);
                var message=Assert.Single(messages,static error=>error.Class<=10).Message;
                Assert.Contains(notice,message,StringComparison.Ordinal);
                using var state=new SqlCommand($"SELECT (SELECT COUNT(*) FROM {relation}), (SELECT COUNT(*) FROM #Marker), @@TRANCOUNT,(SELECT COUNT(*) FROM dbo.ErrorLog);",connection);
                await using var row=await state.ExecuteReaderAsync();
                Assert.True(await row.ReadAsync());
                Assert.Equal((2,0,0,0),(row.GetInt32(0),row.GetInt32(1),row.GetInt32(2),row.GetInt32(3)));
                return message;
            }finally{
                connection.InfoMessage-=handler;
                await Run(connection,"IF @@TRANCOUNT>0 ROLLBACK TRANSACTION; DROP TABLE #Marker;");
            }
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedAdventureWorksPersonTriggerPreservesTypedXml(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var person=original.Schemas.Single(static schema=>schema.Name=="Person").Tables.Single(static table=>table.Name=="Person");
        var trigger=person.Triggers.Single(static item=>item.Name=="iuPerson");
        var sales=original.Schemas.Single(static schema=>schema.Name=="Sales");
        var detail=sales.Tables.Single(static table=>table.Name=="SalesOrderDetail");
        var salesTrigger=detail.Triggers.Single(static item=>item.Name=="iduSalesOrderDetail");
        var history=original.Schemas.Single(static schema=>schema.Name=="Production").Tables.Single(static table=>table.Name=="TransactionHistory");
        var fixture=new DatabaseCatalog("PersonTriggerRoundTrip",[
            new("Person",[ColumnsFor(person,[trigger],"BusinessEntityID","Demographics","EmailPromotion")]),
            new("Sales",[ColumnsFor(detail,[salesTrigger],"SalesOrderID","SalesOrderDetailID","OrderQty","ProductID","UnitPrice","UnitPriceDiscount","LineTotal"),
                ColumnsFor(sales.Tables.Single(static table=>table.Name=="SalesOrderHeader"),[],"SalesOrderID","CustomerID","SubTotal"),
                ColumnsFor(sales.Tables.Single(static table=>table.Name=="Customer"),[],"CustomerID","PersonID")]),
            new("Production",[new(history.Name,history.Columns,history.PrimaryKey)]),
            new("dbo",[original.Schemas.Single(static schema=>schema.Name=="dbo").Tables.Single(static table=>table.Name=="ErrorLog")],
                routines:original.Schemas.Single(static schema=>schema.Name=="dbo").Routines.Where(static routine=>routine.Name is "uspPrintError" or "uspLogError").ToArray())
        ],original.DefaultCollation){
            XmlSchemaCollections=[original.XmlSchemaCollections.Single(static collection=>
                collection.Schema=="Person"&&collection.Name=="IndividualSurveySchemaCollection")]
        };
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_PersonTrigger_"+Guid.NewGuid().ToString("N");
        var oracle=target+"_oracle";
        var file=Path.Combine(Path.GetTempPath(),target+".sql");
        var context=new AssemblyLoadContext(nameof(PublishedAdventureWorksPersonTriggerPreservesTypedXml),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,oracle,directory,file,original.DefaultCollation);
            settings.InitialCatalog=oracle;
            await using var baseline=new SqlConnection(settings.ConnectionString);
            await baseline.OpenAsync();
            using(var drop=new SqlCommand("DROP TRIGGER Person.iuPerson,Sales.iduSalesOrderDetail;",baseline)){await drop.ExecuteNonQueryAsync();}
            using(var create=new SqlCommand(trigger.Definition!,baseline)){await create.ExecuteNonQueryAsync();}
            using(var create=new SqlCommand(salesTrigger.Definition!,baseline)){await create.ExecuteNonQueryAsync();}
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            Assert.Equal(await Verify(baseline),await Verify(restored));
            Assert.Equal(await VerifySales(baseline),await VerifySales(restored));
            output.WriteLine("型付き XML の初期化、既存調査項目の保持、販売の追加・更新・削除での購入額と履歴を照合しました。");
        }finally{
            context.Unload();
            try{await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,oracle,directory);}
            finally{await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);}
        }

        static TableCatalog ColumnsFor(TableCatalog table,TriggerCatalog[] triggers,params string[] columns)=>
            new(table.Name,table.Columns.Where(column=>columns.Contains(column.Name,StringComparer.Ordinal)).ToArray(),table.PrimaryKey,triggers:triggers);

        static async Task<string> Verify(SqlConnection connection){
            using var command=new SqlCommand("""
                INSERT Person.Person(BusinessEntityID,Demographics,EmailPromotion) VALUES
                    (1,NULL,0),
                    (2,N'<IndividualSurvey xmlns="http://schemas.microsoft.com/sqlserver/2004/07/adventure-works/IndividualSurvey"><BirthDate>1980-05-04</BirthDate></IndividualSurvey>',0),
                    (3,N'<IndividualSurvey xmlns="http://schemas.microsoft.com/sqlserver/2004/07/adventure-works/IndividualSurvey"><TotalPurchaseYTD>12.34</TotalPurchaseYTD></IndividualSurvey>',0),
                    (4,N'<IndividualSurvey xmlns="http://schemas.microsoft.com/sqlserver/2004/07/adventure-works/IndividualSurvey"><TotalPurchaseYTD>50</TotalPurchaseYTD></IndividualSurvey>',0);
                UPDATE Person.Person SET EmailPromotion=1 WHERE BusinessEntityID=3;
                UPDATE Person.Person SET Demographics=NULL WHERE BusinessEntityID=4;
                WITH XMLNAMESPACES(DEFAULT 'http://schemas.microsoft.com/sqlserver/2004/07/adventure-works/IndividualSurvey')
                    SELECT BusinessEntityID,Demographics.value('(/IndividualSurvey/TotalPurchaseYTD)[1]','decimal(10,2)') AS Total,
                        Demographics.value('(/IndividualSurvey/BirthDate)[1]','date') AS BirthDate,EmailPromotion
                    INTO #actual FROM Person.Person;
                IF (SELECT COUNT(*) FROM #actual WHERE (BusinessEntityID IN(1,2,4) AND Total=0)
                        OR (BusinessEntityID=3 AND Total=12.34 AND EmailPromotion=1))<>4
                    OR NOT EXISTS(SELECT 1 FROM #actual WHERE BusinessEntityID=2 AND BirthDate='19800504')
                    THROW 51000,'The typed XML document or the existing survey data did not survive.',1;
                SELECT BusinessEntityID,Total,BirthDate,EmailPromotion FROM #actual ORDER BY BusinessEntityID FOR JSON PATH;
                """,connection);
            return Assert.IsType<string>(await command.ExecuteScalarAsync());
        }

        static async Task<string> VerifySales(SqlConnection connection){
            using var command=new SqlCommand("""
                SET IDENTITY_INSERT Sales.Customer ON;
                INSERT Sales.Customer(CustomerID,PersonID) VALUES(1,3),(2,NULL);
                SET IDENTITY_INSERT Sales.Customer OFF;
                SET IDENTITY_INSERT Sales.SalesOrderHeader ON;
                INSERT Sales.SalesOrderHeader(SalesOrderID,CustomerID,SubTotal) VALUES(1,1,0),(2,2,0);
                SET IDENTITY_INSERT Sales.SalesOrderHeader OFF;
                INSERT Sales.SalesOrderDetail(SalesOrderID,ProductID,OrderQty,UnitPrice,UnitPriceDiscount)
                    VALUES(1,101,2,10,0),(2,102,3,5,0);
                IF (SELECT Demographics.value('declare default element namespace "http://schemas.microsoft.com/sqlserver/2004/07/adventure-works/IndividualSurvey"; (/IndividualSurvey/TotalPurchaseYTD)[1]','decimal(10,2)') FROM Person.Person WHERE BusinessEntityID=3)<>32.34
                    THROW 51010,'The INSERT did not add the new line total to the XML value.',1;
                UPDATE Sales.SalesOrderDetail SET UnitPrice=15 WHERE SalesOrderID=1;
                IF (SELECT Demographics.value('declare default element namespace "http://schemas.microsoft.com/sqlserver/2004/07/adventure-works/IndividualSurvey"; (/IndividualSurvey/TotalPurchaseYTD)[1]','decimal(10,2)') FROM Person.Person WHERE BusinessEntityID=3)<>42.34
                    THROW 51011,'The UPDATE did not add the new line total and subtract the old total.',1;
                DELETE Sales.SalesOrderDetail WHERE SalesOrderID=1;
                IF (SELECT Demographics.value('declare default element namespace "http://schemas.microsoft.com/sqlserver/2004/07/adventure-works/IndividualSurvey"; (/IndividualSurvey/TotalPurchaseYTD)[1]','decimal(10,2)') FROM Person.Person WHERE BusinessEntityID=3)<>12.34
                    OR (SELECT COUNT(*) FROM Production.TransactionHistory WHERE TransactionType='S')<>3
                    OR NOT EXISTS(SELECT 1 FROM Sales.SalesOrderHeader WHERE SalesOrderID=1 AND SubTotal=30)
                    OR NOT EXISTS(SELECT 1 FROM Sales.SalesOrderHeader WHERE SalesOrderID=2 AND SubTotal=15)
                    THROW 51012,'The DELETE did not preserve the XML, order totals and history of the original trigger.',1;
                INSERT Sales.SalesOrderDetail(SalesOrderID,ProductID,OrderQty,UnitPrice,UnitPriceDiscount)
                    VALUES(1,103,1,5,0),(1,104,1,7,0);
                DECLARE @purchase decimal(10,2);
                SELECT @purchase=Demographics.value('declare default element namespace "http://schemas.microsoft.com/sqlserver/2004/07/adventure-works/IndividualSurvey"; (/IndividualSurvey/TotalPurchaseYTD)[1]','decimal(10,2)')
                    FROM Person.Person WHERE BusinessEntityID=3;
                IF @purchase IS NULL OR @purchase NOT IN(17.34,19.34)
                    OR NOT EXISTS(SELECT 1 FROM Sales.SalesOrderHeader WHERE SalesOrderID=1 AND SubTotal=12)
                    OR (SELECT COUNT(*) FROM Production.TransactionHistory WHERE TransactionType='S')<>5
                    THROW 51013,'The XML update must use one matching row per person, while order subtotal and history use all rows.',1;
                DELETE Sales.SalesOrderDetail WHERE SalesOrderID=1;
                DECLARE @afterDelete decimal(10,2);
                SELECT @afterDelete=Demographics.value('declare default element namespace "http://schemas.microsoft.com/sqlserver/2004/07/adventure-works/IndividualSurvey"; (/IndividualSurvey/TotalPurchaseYTD)[1]','decimal(10,2)')
                    FROM Person.Person WHERE BusinessEntityID=3;
                IF @afterDelete IS NULL OR @afterDelete NOT IN(@purchase-5,@purchase-7)
                    OR NOT EXISTS(SELECT 1 FROM Sales.SalesOrderHeader WHERE SalesOrderID=1 AND SubTotal=12)
                    THROW 51014,'The DELETE must use one matching old row for XML and leave the subtotal unchanged.',1;
                SELECT ProductID,ReferenceOrderID,ReferenceOrderLineID,Quantity,ActualCost
                FROM Production.TransactionHistory ORDER BY ProductID,ActualCost FOR JSON PATH;
                """,connection);
            return Assert.IsType<string>(await command.ExecuteScalarAsync());
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedAdventureWorksSalesHeaderTriggerPreservesFiscalTotals(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var sales=original.Schemas.Single(static schema=>schema.Name=="Sales");
        var order=sales.Tables.Single(static table=>table.Name=="SalesOrderHeader");
        var person=sales.Tables.Single(static table=>table.Name=="SalesPerson");
        var territory=sales.Tables.Single(static table=>table.Name=="SalesTerritory");
        var trigger=order.Triggers.Single(static item=>item.Name=="uSalesOrderHeader");
        var dbo=original.Schemas.Single(static schema=>schema.Name=="dbo");
        var fixture=new DatabaseCatalog("SalesHeaderTriggerRoundTrip",[
            new("Sales",[new(order.Name,order.Columns.Where(static column=>column.Name is "SalesOrderID" or "RevisionNumber" or
                "OrderDate" or "Status" or "SubTotal" or "SalesPersonID" or "TerritoryID").ToArray(),order.PrimaryKey,triggers:[trigger]),
                ColumnsFor(person,"BusinessEntityID","SalesYTD"),ColumnsFor(territory,"TerritoryID","SalesYTD")]),
            new("dbo",[dbo.Tables.Single(static table=>table.Name=="ErrorLog")],routines:dbo.Routines.Where(static routine=>routine.Name is
                "uspLogError" or "uspPrintError" or "ufnGetAccountingStartDate" or "ufnGetAccountingEndDate").ToArray())],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        await using var source=new SqlConnection(settings.ConnectionString);
        await source.OpenAsync();
        using var dates=new SqlCommand("SELECT dbo.ufnGetAccountingStartDate(),dbo.ufnGetAccountingEndDate();",source);
        await using var originalDates=await dates.ExecuteReaderAsync();
        Assert.True(await originalDates.ReadAsync());
        var start=originalDates.GetDateTime(0);
        var end=originalDates.GetDateTime(1);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_SalesHeaderTrigger_"+Guid.NewGuid().ToString("N");
        var oracle=target+"_oracle";
        var file=Path.Combine(Path.GetTempPath(),target+".sql");
        var context=new AssemblyLoadContext(nameof(PublishedAdventureWorksSalesHeaderTriggerPreservesFiscalTotals),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,oracle,directory,file,original.DefaultCollation);
            settings.InitialCatalog=oracle;
            await using var baseline=new SqlConnection(settings.ConnectionString);
            await baseline.OpenAsync();
            using(var drop=new SqlCommand("DROP TRIGGER Sales.uSalesOrderHeader;",baseline)){await drop.ExecuteNonQueryAsync();}
            using(var create=new SqlCommand(trigger.Definition!,baseline)){await create.ExecuteNonQueryAsync();}
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            Assert.Equal(await Verify(baseline,start,end),await Verify(restored,start,end));
            output.WriteLine("会計年度の開始・終了、担当者と地域の累計、出荷状態と改訂番号を照合しました。");
        }finally{
            context.Unload();
            try{await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,oracle,directory);}
            finally{await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);}
        }

        static TableCatalog ColumnsFor(TableCatalog table,params string[] columns)=>
            new(table.Name,table.Columns.Where(column=>columns.Contains(column.Name,StringComparer.Ordinal)).ToArray(),table.PrimaryKey);

        static async Task<string> Verify(SqlConnection connection,DateTime start,DateTime end){
            using var command=new SqlCommand("""
                IF dbo.ufnGetAccountingStartDate()<>@start OR dbo.ufnGetAccountingEndDate()<>@end
                    THROW 51000,'The accounting date bounds differ from the original database.',1;
                INSERT Sales.SalesPerson(BusinessEntityID,SalesYTD) VALUES(1,0),(2,0),(3,99);
                SET IDENTITY_INSERT Sales.SalesTerritory ON;
                INSERT Sales.SalesTerritory(TerritoryID,SalesYTD) VALUES(1,0),(2,0),(3,98);
                SET IDENTITY_INSERT Sales.SalesTerritory OFF;
                INSERT Sales.SalesOrderHeader(RevisionNumber,OrderDate,Status,SubTotal,SalesPersonID,TerritoryID)
                    VALUES(0,@start,5,10,1,1),(0,@end,5,20,1,1),(0,@end,1,30,1,1),
                    (0,DATEADD(day,-1,@start),5,100,1,1),(0,DATEADD(day,1,@end),5,200,1,1),
                    (0,@start,5,40,2,2),(0,@start,5,50,3,3);
                UPDATE Sales.SalesOrderHeader SET SubTotal=SubTotal+5 WHERE SubTotal IN(10,20,40);
                UPDATE Sales.SalesOrderHeader SET SubTotal=SubTotal+1 WHERE SubTotal IN(100,200);
                UPDATE Sales.SalesOrderHeader SET Status=2 WHERE SubTotal=30;
                UPDATE Sales.SalesPerson SET SalesYTD=0 WHERE BusinessEntityID IN(1,2);
                UPDATE Sales.SalesTerritory SET SalesYTD=0 WHERE TerritoryID IN(1,2);
                UPDATE Sales.SalesOrderHeader SET SubTotal=SubTotal WHERE SubTotal=15;
                UPDATE Sales.SalesOrderHeader SET Status=Status WHERE SubTotal=30;
                UPDATE Sales.SalesOrderHeader SET Status=Status,SubTotal=SubTotal WHERE SubTotal=45;
                UPDATE Sales.SalesOrderHeader SET SubTotal=SubTotal WHERE SubTotal=-1;
                IF EXISTS(SELECT 1 FROM Sales.SalesPerson WHERE SalesYTD<>CASE BusinessEntityID WHEN 1 THEN 40 WHEN 2 THEN 45 ELSE 99 END)
                    OR EXISTS(SELECT 1 FROM Sales.SalesTerritory WHERE SalesYTD<>CASE TerritoryID WHEN 1 THEN 40 WHEN 2 THEN 45 ELSE 98 END)
                    THROW 51001,'The fiscal totals did not preserve the time bounds or shipment filter.',1;
                IF EXISTS(SELECT 1 FROM Sales.SalesOrderHeader WHERE RevisionNumber<>CASE WHEN SubTotal IN(30,50) THEN 0 WHEN SubTotal=15 THEN 2 ELSE 1 END)
                    THROW 51002,'The revision did not respect the updated columns.',1;
                SELECT (SELECT BusinessEntityID,SalesYTD FROM Sales.SalesPerson ORDER BY BusinessEntityID FOR JSON PATH) AS Persons,
                       (SELECT TerritoryID,SalesYTD FROM Sales.SalesTerritory ORDER BY TerritoryID FOR JSON PATH) AS Territories,
                       (SELECT SubTotal,RevisionNumber,Status FROM Sales.SalesOrderHeader ORDER BY SubTotal FOR JSON PATH) AS Orders
                FOR JSON PATH;
                """,connection);
            command.Parameters.Add("@start",SqlDbType.DateTime).Value=start;
            command.Parameters.Add("@end",SqlDbType.DateTime).Value=end;
            return Assert.IsType<string>(await command.ExecuteScalarAsync());
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedAdventureWorksPurchaseTriggersPreserveHistoryAndRevision(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var purchasing=original.Schemas.Single(static schema=>schema.Name=="Purchasing");
        var order=purchasing.Tables.Single(static table=>table.Name=="PurchaseOrderHeader");
        var headerTrigger=order.Triggers.Single(static item=>item.Name=="uPurchaseOrderHeader");
        var detail=purchasing.Tables.Single(static table=>table.Name=="PurchaseOrderDetail");
        var detailTriggers=detail.Triggers.Where(static item=>item.Name is "iPurchaseOrderDetail" or "uPurchaseOrderDetail").ToArray();
        Assert.Equal(2,detailTriggers.Length);
        var history=original.Schemas.Single(static schema=>schema.Name=="Production").Tables.Single(static table=>table.Name=="TransactionHistory");
        var dbo=original.Schemas.Single(static schema=>schema.Name=="dbo");
        var fixture=new DatabaseCatalog("PurchaseHeaderTriggerRoundTrip",[
            new("Purchasing",[new(order.Name,order.Columns.Where(static column=>column.Name is
                "PurchaseOrderID" or "RevisionNumber" or "Status" or "SubTotal").ToArray(),order.PrimaryKey,triggers:[headerTrigger]),
                new(detail.Name,detail.Columns.Where(static column=>column.Name is "PurchaseOrderID" or "PurchaseOrderDetailID" or
                    "OrderQty" or "ProductID" or "UnitPrice" or "LineTotal" or "ModifiedDate").ToArray(),detail.PrimaryKey,triggers:detailTriggers)]),
            new("Production",[new(history.Name,history.Columns,history.PrimaryKey)]),
            new("dbo",[dbo.Tables.Single(static table=>table.Name=="ErrorLog")],
                routines:dbo.Routines.Where(static routine=>routine.Name is "uspLogError" or "uspPrintError").ToArray())],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_PurchaseHeaderTrigger_"+Guid.NewGuid().ToString("N");
        var oracle=target+"_oracle";
        var file=Path.Combine(Path.GetTempPath(),target+".sql");
        var context=new AssemblyLoadContext(nameof(PublishedAdventureWorksPurchaseTriggersPreserveHistoryAndRevision),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,oracle,directory,file,original.DefaultCollation);
            settings.InitialCatalog=oracle;
            await using var baseline=new SqlConnection(settings.ConnectionString);
            await baseline.OpenAsync();
            foreach(var trigger in detailTriggers.Append(headerTrigger)){
                await Run(baseline,"DROP TRIGGER Purchasing."+SqlServerSchemaScript.Quote(trigger.Name)+";");
                await Run(baseline,trigger.Definition!);
            }
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            Assert.Equal(await Verify(baseline),await Verify(restored));
            Assert.Equal(await VerifyDetails(baseline),await VerifyDetails(restored));
            output.WriteLine("購買注文の改訂番号・小計、明細の挿入と更新、履歴の重複と更新日時を照合しました。");
        }finally{
            context.Unload();
            try{await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,oracle,directory);}
            finally{await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);}
        }

        static async Task Run(SqlConnection connection,string sql){using var command=new SqlCommand(sql,connection);await command.ExecuteNonQueryAsync();}

        static async Task<List<(decimal SubTotal,byte Revision,byte Status)>> Verify(SqlConnection connection){
            await Run(connection,"""
                INSERT Purchasing.PurchaseOrderHeader(RevisionNumber,Status,SubTotal) VALUES(0,1,11),(0,1,22),(0,1,33);
                UPDATE Purchasing.PurchaseOrderHeader SET SubTotal=SubTotal WHERE SubTotal IN(11,22);
                UPDATE Purchasing.PurchaseOrderHeader SET Status=2,SubTotal=12 WHERE SubTotal=11;
                UPDATE Purchasing.PurchaseOrderHeader SET SubTotal=34 WHERE SubTotal=34;
                """);
            var result=new List<(decimal SubTotal,byte Revision,byte Status)>();
            using var command=new SqlCommand("SELECT SubTotal,RevisionNumber,Status FROM Purchasing.PurchaseOrderHeader ORDER BY SubTotal;",connection);
            await using var rows=await command.ExecuteReaderAsync();
            while(await rows.ReadAsync()){result.Add((rows.GetDecimal(0),rows.GetByte(1),rows.GetByte(2)));}
            Assert.Equal(new (decimal,byte,byte)[]{(12,1,2),(22,1,1),(33,0,1)},result);
            return result;
        }

        static async Task<string> VerifyDetails(SqlConnection connection){
            using var command=new SqlCommand("""
                DECLARE @first int=(SELECT PurchaseOrderID FROM Purchasing.PurchaseOrderHeader WHERE SubTotal=12);
                DECLARE @second int=(SELECT PurchaseOrderID FROM Purchasing.PurchaseOrderHeader WHERE SubTotal=22);
                INSERT Purchasing.PurchaseOrderDetail(PurchaseOrderID,ProductID,OrderQty,UnitPrice,ModifiedDate)
                    VALUES(@first,101,2,4,'20000101'),(@first,102,3,5,'20000101'),(@second,103,1,7,'20000101');
                IF NOT EXISTS(SELECT 1 FROM Purchasing.PurchaseOrderHeader WHERE PurchaseOrderID=@first AND RevisionNumber=2 AND SubTotal=23)
                    OR NOT EXISTS(SELECT 1 FROM Purchasing.PurchaseOrderHeader WHERE PurchaseOrderID=@second AND RevisionNumber=2 AND SubTotal=7)
                    THROW 51000,'The INSERT did not refresh the two purchase totals and revisions.',1;
                UPDATE Purchasing.PurchaseOrderDetail SET UnitPrice=UnitPrice+2 WHERE PurchaseOrderID=@first;
                IF NOT EXISTS(SELECT 1 FROM Purchasing.PurchaseOrderHeader WHERE PurchaseOrderID=@first AND RevisionNumber=3 AND SubTotal=33)
                    OR NOT EXISTS(SELECT 1 FROM Purchasing.PurchaseOrderHeader WHERE PurchaseOrderID=@second AND RevisionNumber=2 AND SubTotal=7)
                    THROW 51001,'The UPDATE did not refresh only the affected purchase total and revision.',1;
                IF (SELECT COUNT(*) FROM Purchasing.PurchaseOrderDetail WHERE PurchaseOrderID=@first
                      AND ModifiedDate BETWEEN DATEADD(minute,-5,GETDATE()) AND GETDATE())<>2
                    OR NOT EXISTS(SELECT 1 FROM Purchasing.PurchaseOrderDetail WHERE PurchaseOrderID=@second AND ModifiedDate='20000101')
                    THROW 51002,'The UPDATE did not update only the two modified detail timestamps.',1;
                IF (SELECT COUNT(*) FROM Production.TransactionHistory)<>7
                    OR (SELECT COUNT(*) FROM Production.TransactionHistory WHERE ProductID=101 AND Quantity=2 AND ActualCost=6)<>2
                    OR (SELECT COUNT(*) FROM Production.TransactionHistory WHERE ProductID=102 AND Quantity=3 AND ActualCost=7)<>2
                    OR EXISTS(SELECT 1 FROM Production.TransactionHistory WHERE TransactionType<>'P' OR TransactionDate<DATEADD(minute,-5,GETDATE()))
                    THROW 51003,'The transaction history did not preserve the multiplicity of the original joins.',1;
                SELECT ProductID,ReferenceOrderID,ReferenceOrderLineID,Quantity,ActualCost
                FROM Production.TransactionHistory ORDER BY ProductID,ActualCost FOR JSON PATH;
                """,connection);
            return Assert.IsType<string>(await command.ExecuteScalarAsync());
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedAdventureWorksWorkOrderTriggersPreserveStatementRows(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var production=original.Schemas.Single(static schema=>schema.Name=="Production");
        var order=production.Tables.Single(static table=>table.Name=="WorkOrder");
        var history=production.Tables.Single(static table=>table.Name=="TransactionHistory");
        var dbo=original.Schemas.Single(static schema=>schema.Name=="dbo");
        var triggers=order.Triggers.Where(static trigger=>trigger.Name is "iWorkOrder" or "uWorkOrder").ToArray();
        Assert.Equal(2,triggers.Length);
        var fixture=new DatabaseCatalog("WorkOrderTriggerRoundTrip",[
            new("Production",[new(order.Name,order.Columns.Where(static column=>column.Name is
                "WorkOrderID" or "ProductID" or "OrderQty" or "ScrappedQty").ToArray(),order.PrimaryKey,triggers:triggers),
                new(history.Name,history.Columns,history.PrimaryKey)]),
            new("dbo",[dbo.Tables.Single(static table=>table.Name=="ErrorLog")],
                routines:dbo.Routines.Where(static routine=>routine.Name is "uspLogError" or "uspPrintError").ToArray())],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_WorkOrderTrigger_"+Guid.NewGuid().ToString("N");
        var oracle=target+"_oracle";
        var file=Path.Combine(Path.GetTempPath(),target+".sql");
        var context=new AssemblyLoadContext(nameof(PublishedAdventureWorksWorkOrderTriggersPreserveStatementRows),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,oracle,directory,file,original.DefaultCollation);
            settings.InitialCatalog=oracle;
            await using var baseline=new SqlConnection(settings.ConnectionString);
            await baseline.OpenAsync();
            foreach(var trigger in triggers){
                await Run(baseline,"DROP TRIGGER [Production]."+SqlServerSchemaScript.Quote(trigger.Name)+";");
                await Run(baseline,trigger.Definition!);
            }
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            var expected=await Verify(baseline);
            var actual=await Verify(restored);
            Assert.Equal(expected.Rows,actual.Rows);
            Assert.Equal(expected.ErrorLine,actual.ErrorLine);
            output.WriteLine($"ErrorLog の行番号は原本 {expected.ErrorLine}、復元先 {actual.ErrorLine} でした。");
            output.WriteLine("作業指示2行の INSERT、対象外列と対象0行の UPDATE、原本と同じエラー515・取引取消・ログを照合しました。");
        }finally{
            context.Unload();
            try{await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,oracle,directory);}
            finally{await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);}
        }

        static async Task Run(SqlConnection connection,string sql){using var command=new SqlCommand(sql,connection);await command.ExecuteNonQueryAsync();}

        static async Task<(List<(int Product,int Order,int Quantity,decimal Cost)> Rows,int ErrorLine)> Verify(SqlConnection connection){
            await Run(connection,"""
                INSERT Production.WorkOrder(ProductID,OrderQty,ScrappedQty) VALUES(100,5,0),(200,7,0);
                UPDATE Production.WorkOrder SET ScrappedQty=1;
                UPDATE Production.WorkOrder SET OrderQty=0 WHERE WorkOrderID<0;
                """);
            // 元の uWorkOrder は、既定値のない必須列 ActualCost を省略する。
            foreach(var update in new[]{"OrderQty=OrderQty","ProductID=ProductID+1"}){
                var error=await Assert.ThrowsAsync<SqlException>(()=>Run(connection,"UPDATE Production.WorkOrder SET "+update+";"));
                Assert.Contains(error.Errors.Cast<SqlError>(),static item=>item.Number==3609);
            }
            int errorLine;
            using(var state=new SqlCommand("""
                SELECT @@TRANCOUNT,
                  (SELECT COUNT(*) FROM Production.WorkOrder WHERE ProductID IN(100,200) AND ScrappedQty=1),
                  COUNT(*),MIN(ErrorLine)
                FROM dbo.ErrorLog WHERE ErrorNumber=515 AND ErrorProcedure LIKE '%uWorkOrder';
                """,connection)){
                await using var observed=await state.ExecuteReaderAsync();
                Assert.True(await observed.ReadAsync());
                Assert.Equal((0,2,2),(observed.GetInt32(0),observed.GetInt32(1),observed.GetInt32(2)));
                errorLine=observed.GetInt32(3);
            }
            var rows=new List<(int Product,int Order,int Quantity,decimal Cost)>();
            using var command=new SqlCommand("""
                SELECT ProductID,ReferenceOrderID,Quantity,ActualCost,TransactionType,
                  CONVERT(bit,IIF(TransactionDate BETWEEN DATEADD(minute,-5,GETDATE()) AND GETDATE(),1,0))
                FROM Production.TransactionHistory ORDER BY ProductID,ReferenceOrderID,Quantity,ActualCost;
                """,connection);
            await using var reader=await command.ExecuteReaderAsync();
            while(await reader.ReadAsync()){
                Assert.Equal("W",reader.GetString(4));
                Assert.True(reader.GetBoolean(5));
                rows.Add((reader.GetInt32(0),reader.GetInt32(1),reader.GetInt32(2),reader.GetDecimal(3)));
            }
            Assert.Equal(new[]{(100,5,0m),(200,7,0m)},
                rows.Select(static row=>(row.Product,row.Quantity,row.Cost)));
            return (rows,errorLine);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedAdventureWorksEmployeeUpdatesPreserveTypesAndRollback(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var dbo=original.Schemas.Single(static schema=>schema.Name=="dbo");
        var human=original.Schemas.Single(static schema=>schema.Name=="HumanResources");
        var logRoutines=dbo.Routines.Where(static routine=>routine.Name is "uspLogError" or "uspPrintError").ToArray();
        var updates=human.Routines.Where(static routine=>routine.Name is "uspUpdateEmployeeHireInfo" or "uspUpdateEmployeeLogin" or "uspUpdateEmployeePersonalInfo").ToArray();
        Assert.Equal(3,updates.Length);
        var employee=Project("Employee","BusinessEntityID","NationalIDNumber","LoginID","OrganizationNode","JobTitle","BirthDate","MaritalStatus","Gender","HireDate","CurrentFlag");
        var history=Project("EmployeePayHistory","BusinessEntityID","RateChangeDate","Rate","PayFrequency");
        var aliases=original.ImportedSqlAliases!;
        var fixture=new DatabaseCatalog("EmployeeUpdateRoundTrip",[
            new("dbo",[dbo.Tables.Single(static table=>table.Name=="ErrorLog")],routines:logRoutines),
            new("HumanResources",[employee,history],routines:updates)],original.DefaultCollation){
            ImportedSqlAliases=new(aliases.Types.Where(static type=>type.Schema=="dbo"&&type.Name=="Flag").ToArray(),
                aliases.Columns.Where(static column=>column.Schema=="HumanResources"&&column.Table=="Employee"&&column.Column=="CurrentFlag").ToArray())
        };
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_EmployeeUpdate_"+Guid.NewGuid().ToString("N");
        var oracle=target+"_oracle";
        var file=Path.Combine(Path.GetTempPath(),target+".sql");
        var context=new AssemblyLoadContext(nameof(PublishedAdventureWorksEmployeeUpdatesPreserveTypesAndRollback),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,oracle,directory,file,original.DefaultCollation);
            var baselineSettings=new SqlConnectionStringBuilder(settings.ConnectionString){InitialCatalog=oracle};
            await using var baseline=new SqlConnection(baselineSettings.ConnectionString);
            await baseline.OpenAsync();
            foreach(var routine in updates.Concat(logRoutines)){
                using(var drop=new SqlCommand("DROP PROCEDURE "+SqlServerSchemaScript.Quote(routine.SchemaName)+"."+SqlServerSchemaScript.Quote(routine.Name)+";",baseline)){
                    await drop.ExecuteNonQueryAsync();
                }
                using var create=new SqlCommand(routine.Definition!,baseline);
                await create.ExecuteNonQueryAsync();
            }
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            var expected=await Execute(baseline);
            var actual=await Execute(restored);
            Assert.Equal(expected,actual);
            Assert.Contains("dbo.Flag",actual[0],StringComparison.Ordinal);
            Assert.Contains("hierarchyid",actual[0],StringComparison.Ordinal);
            using var employeeRows=JsonDocument.Parse(actual[1]);
            var employeeRow=Assert.Single(employeeRows.RootElement.EnumerateArray());
            Assert.Equal("/1/2/",employeeRow.GetProperty("Path").GetString());
            Assert.Equal("updated-login",employeeRow.GetProperty("LoginID").GetString());
            Assert.Equal("876543210",employeeRow.GetProperty("NationalIDNumber").GetString());
            Assert.Equal("Revised hire",employeeRow.GetProperty("JobTitle").GetString());
            using var salaries=JsonDocument.Parse(actual[2]);
            Assert.Equal(22.5m,Assert.Single(salaries.RootElement.EnumerateArray()).GetProperty("Rate").GetDecimal());
            using var logRows=JsonDocument.Parse(actual[3]);
            Assert.Equal(2627,Assert.Single(logRows.RootElement.EnumerateArray()).GetProperty("ErrorNumber").GetInt32());
            Assert.Equal("0",actual[4]);
            output.WriteLine("3 手続きの引数型、正常更新、給与挿入失敗時の取消とログを照合しました。");
        }catch(InvalidDataException){
            await File.WriteAllTextAsync(Path.ChangeExtension(file,".cs"),generated.Files.Single().Content);
            throw;
        }finally{
            context.Unload();
            try{await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,oracle,directory);}
            finally{await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);}
        }

        TableCatalog Project(string name,params string[] selected){
            var source=human.Tables.Single(table=>table.Name==name);
            var columns=source.Columns.Where(column=>selected.Contains(column.Name,StringComparer.Ordinal))
                .Select((column,index)=>new ColumnCatalog(index,column.Name,column.Type,false)).ToArray();
            return new(name,columns,source.PrimaryKey);
        }

        static async Task<string[]> Execute(SqlConnection connection){
            using var command=new SqlCommand("""
                SET LANGUAGE us_english;
                SET NOCOUNT ON;
                INSERT HumanResources.Employee (BusinessEntityID,NationalIDNumber,LoginID,OrganizationNode,JobTitle,BirthDate,MaritalStatus,Gender,HireDate,CurrentFlag)
                VALUES(42,N'123456789',N'init',hierarchyid::Parse('/1/'),N'Initial','19800101',N'M',N'F','20140101',1);
                DECLARE @node hierarchyid=hierarchyid::Parse('/1/2/');
                EXEC HumanResources.uspUpdateEmployeeLogin 42,@node,N'updated-login',N'Revised login','20140501',0;
                EXEC HumanResources.uspUpdateEmployeePersonalInfo 42,N'876543210','19810101',N'S',N'F';
                EXEC HumanResources.uspUpdateEmployeeHireInfo 42,N'Revised hire','20140601','20140701',22.5,2,1;
                EXEC HumanResources.uspUpdateEmployeeHireInfo 42,N'Rollback title','20140901','20140701',30,1,0;
                SELECT
                    (SELECT OBJECT_NAME(p.object_id) Name,p.parameter_id,p.name,SCHEMA_NAME(t.schema_id)+N'.'+t.name Type,p.max_length,p.precision,p.scale
                     FROM sys.parameters p JOIN sys.types t ON t.user_type_id=p.user_type_id
                     WHERE OBJECT_SCHEMA_NAME(p.object_id)=N'HumanResources' ORDER BY OBJECT_NAME(p.object_id),p.parameter_id FOR JSON PATH),
                    (SELECT BusinessEntityID,NationalIDNumber,LoginID,OrganizationNode.ToString() Path,JobTitle,BirthDate,MaritalStatus,Gender,HireDate,CurrentFlag FROM HumanResources.Employee FOR JSON PATH),
                    (SELECT BusinessEntityID,RateChangeDate,Rate,PayFrequency FROM HumanResources.EmployeePayHistory FOR JSON PATH),
                    (SELECT UserName,ErrorNumber,ErrorSeverity,ErrorState,ErrorProcedure,ErrorLine,ErrorMessage FROM dbo.ErrorLog FOR JSON PATH),
                    CONVERT(nvarchar(12),@@TRANCOUNT);
                """,connection);
            await using var rows=await command.ExecuteReaderAsync();
            Assert.True(await rows.ReadAsync());
            return Enumerable.Range(0,rows.FieldCount).Select(index=>rows.IsDBNull(index)?"":rows.GetString(index)
                .Replace(connection.Database,"<db>",StringComparison.Ordinal)).ToArray();
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedAdventureWorksLogErrorPreservesOutputAndCatchBehavior(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var dbo=original.Schemas.Single(static schema=>schema.Name=="dbo");
        var log=dbo.Routines.Single(static routine=>routine.Name=="uspLogError");
        var print=dbo.Routines.Single(static routine=>routine.Name=="uspPrintError");
        var errors=dbo.Tables.Single(static table=>table.Name=="ErrorLog");
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(
            new("LogErrorRoundTrip",[new("dbo",[errors],routines:[log,print])],original.DefaultCollation),new ViewImportOptions(new SqlServerViewTranslator())));
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_LogError_"+Guid.NewGuid().ToString("N");
        var oracle=target+"_oracle";
        var file=Path.Combine(Path.GetTempPath(),target+".sql");
        var context=new AssemblyLoadContext(nameof(PublishedAdventureWorksLogErrorPreservesOutputAndCatchBehavior),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            Assert.Null(SqlRoutineSignatures.Find(type,"dbo",print.Name));
            Assert.Null(SqlRoutineSignatures.Find(type,"dbo",log.Name));
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            Assert.Contains("@ErrorLogID int = 0 OUTPUT",await File.ReadAllTextAsync(file),StringComparison.Ordinal);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,oracle,directory,file,original.DefaultCollation);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            settings.InitialCatalog=oracle;
            await using var baseline=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            await baseline.OpenAsync();
            await using(var drop=new SqlCommand("DROP PROCEDURE dbo.uspLogError; DROP PROCEDURE dbo.uspPrintError;",baseline)){await drop.ExecuteNonQueryAsync();}
            foreach(var routine in new[]{log,print}){
                await using var create=new SqlCommand(routine.Definition!,baseline);
                await create.ExecuteNonQueryAsync();
            }
            const string check="ALTER TABLE dbo.ErrorLog ADD CONSTRAINT CK_Verification_ErrorNumber CHECK (ErrorNumber<>51045);";
            foreach(var connection in new[]{baseline,restored}){
                await using var setup=new SqlCommand(check,connection);
                await setup.ExecuteNonQueryAsync();
            }
            var noError=await Compare("EXEC @status=dbo.uspLogError @id OUTPUT;");
            Assert.Equal((0,0,0,0),noError.State);
            var omitted=await Compare("EXEC @status=dbo.uspLogError;");
            Assert.Equal((0,99,0,0),omitted.State);
            const string captured="BEGIN TRY THROW 51044,N'Logged verification message',4; END TRY BEGIN CATCH EXEC @status=dbo.uspLogError @id OUTPUT; END CATCH;";
            var inserted=await Compare(captured);
            Assert.True(inserted.State.Id>0);
            Assert.Equal(1,inserted.State.Rows);
            Assert.Contains("Logged verification message",inserted.Log,StringComparison.Ordinal);
            var doomed=await Compare("SET XACT_ABORT ON; BEGIN TRANSACTION; "+captured+" SET @xact=XACT_STATE(); ROLLBACK TRANSACTION; SET XACT_ABORT OFF;");
            Assert.Equal((0,0,-1,1),doomed.State);
            Assert.Contains(doomed.Notices,notice=>notice.Contains("uncommittable state",StringComparison.Ordinal));
            var failedInsert=await Compare(captured.Replace("51044","51045",StringComparison.Ordinal));
            Assert.Equal((-1,0,0,1),failedInsert.State);
            Assert.Contains(failedInsert.Notices,notice=>notice.Contains("Error 547",StringComparison.Ordinal));
            output.WriteLine(string.Join(Environment.NewLine,failedInsert.Notices));
        }catch(InvalidDataException){
            await File.WriteAllTextAsync(Path.ChangeExtension(file,".cs"),generated.Files.Single().Content);
            throw;
        }finally{
            context.Unload();
            try{await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,oracle,directory);}
            finally{await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);}
        }

        async Task<((int Status,int Id,int Transaction,int Rows) State,string Log,string[] Notices)> Compare(string operation){
            // 2 つの接続は同じローカルインスタンスの隔離 DB に限定する。
            var expected=await Execute(baselineConnection:oracle,operation);
            var actual=await Execute(baselineConnection:target,operation);
            Assert.Equal(expected.State,actual.State);
            Assert.Equal(expected.Log,actual.Log);
            Assert.Equal(expected.Notices,actual.Notices);
            return actual;
        }

        async Task<((int Status,int Id,int Transaction,int Rows) State,string Log,string[] Notices)> Execute(string baselineConnection,string operation){
            var copy=new SqlConnectionStringBuilder(settings.ConnectionString){InitialCatalog=baselineConnection};
            await using var connection=new SqlConnection(copy.ConnectionString);
            await connection.OpenAsync();
            var notices=new List<string>();
            connection.InfoMessage+=(_,args)=>notices.AddRange(args.Errors.Cast<SqlError>().Select(error=>
                error.Message.Replace(baselineConnection,"<db>",StringComparison.Ordinal)));
            using var command=new SqlCommand("SET LANGUAGE us_english; SET NOCOUNT ON; DECLARE @status int,@id int=99,@xact int=0; "+operation+"""
                 SELECT @status,@id,@xact,(SELECT COUNT(*) FROM dbo.ErrorLog),
                    (SELECT ErrorLogID,UserName,ErrorNumber,ErrorSeverity,ErrorState,ErrorProcedure,ErrorLine,ErrorMessage FROM dbo.ErrorLog ORDER BY ErrorLogID FOR JSON PATH);
                """,connection);
            await using var rows=await command.ExecuteReaderAsync();
            Assert.True(await rows.ReadAsync());
            return ((rows.GetInt32(0),rows.GetInt32(1),rows.GetInt32(2),rows.GetInt32(3)),rows.IsDBNull(4)?"":rows.GetString(4),notices.ToArray());
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedAdventureWorksRecursiveProceduresPreserveResults(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var names=new[]{"uspGetBillOfMaterials","uspGetWhereUsedProductID","uspGetEmployeeManagers","uspGetManagerEmployees"};
        var procedures=original.Schemas.Single(static schema=>schema.Name=="dbo").Routines.Where(routine=>names.Contains(routine.Name)).ToArray();
        Assert.Equal(names.Length,procedures.Length);
        var schemas=new[]{
            new SchemaCatalog("dbo",[],routines:procedures),
            new SchemaCatalog("Production",[Project("Production","BillOfMaterials","BillOfMaterialsID","ProductAssemblyID","ComponentID","StartDate","EndDate","PerAssemblyQty","BOMLevel"),
                Project("Production","Product","ProductID","Name","StandardCost","ListPrice")]),
            new SchemaCatalog("HumanResources",[Project("HumanResources","Employee","BusinessEntityID","OrganizationNode","JobTitle")]),
            new SchemaCatalog("Person",[Project("Person","Person","BusinessEntityID","FirstName","LastName")]),
        };
        TableCatalog Project(string schema,string name,params string[] selected){
            var table=original.Schemas.Single(item=>item.Name==schema).Tables.Single(item=>item.Name==name);
            var columns=table.Columns.Where(column=>selected.Contains(column.Name,StringComparer.Ordinal))
                .Select((column,index)=>new ColumnCatalog(index,column.Name,column.Type,false)).ToArray();
            return new(name,columns,table.PrimaryKey);
        }
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(
            new("RecursiveProcedureRoundTrip",schemas,original.DefaultCollation),new ViewImportOptions(new SqlServerViewTranslator())));
        await using var source=new SqlConnection(settings.ConnectionString);
        await source.OpenAsync();
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_RecursiveProcedure_"+Guid.NewGuid().ToString("N");
        var file=Path.Combine(Path.GetTempPath(),target+".sql");
        var context=new AssemblyLoadContext(nameof(PublishedAdventureWorksRecursiveProceduresPreserveResults),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            var options=DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1};
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[options])!;
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            var sql=await File.ReadAllTextAsync(file);
            Assert.Equal(5,sql.Split("OPTION (MAXRECURSION 25)",StringSplitOptions.None).Length);
            Assert.Equal(5,sql.Split("SET NOCOUNT ON;",StringSplitOptions.None).Length);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            settings.InitialCatalog=target;
            await using var connection=new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            foreach(var schema in schemas){
                foreach(var table in schema.Tables){
                    var columns=string.Join(",",table.Columns.Select(static column=>SqlServerSchemaScript.Quote(column.Name)));
                    var relation=SqlServerSchemaScript.Quote(schema.Name)+"."+SqlServerSchemaScript.Quote(table.Name);
                    using var copy=new SqlCommand($"INSERT INTO {relation} ({columns}) SELECT {columns} FROM [AdventureWorks2016].{relation};",connection);
                    await copy.ExecuteNonQueryAsync();
                }
            }
            foreach(var (name,id) in new[]{(names[0],800),(names[1],4),(names[2],4),(names[3],16)}){
                var expected=await Execute(source,name,id);
                var actual=await Execute(connection,name,id);
                Assert.NotEmpty(expected.Rows);
                Assert.Equal(expected.Columns,actual.Columns);
                Assert.Equal(expected.OrderKeys,actual.OrderKeys);
                Assert.Equal(expected.Rows.Order(StringComparer.Ordinal),actual.Rows.Order(StringComparer.Ordinal));
                var nullResult=await Execute(source,name,null);
                Assert.Equal(nullResult.Rows,(await Execute(connection,name,null)).Rows);
                output.WriteLine($"dbo.{name} の {actual.Rows.Count} 行と {actual.Columns.Length} 列を照合しました。");
            }
            using var cycle=new SqlCommand("""
                INSERT Production.BillOfMaterials (BillOfMaterialsID,ProductAssemblyID,ComponentID,StartDate,EndDate,PerAssemblyQty,BOMLevel)
                VALUES (2147483647,800,800,'20100101',NULL,1,0);
                """,connection);
            await cycle.ExecuteNonQueryAsync();
            var overflow=await Assert.ThrowsAsync<SqlException>(()=>Execute(connection,names[0],800));
            Assert.Equal(530,overflow.Number);
        }catch(InvalidDataException){
            await File.WriteAllTextAsync(Path.ChangeExtension(file,".cs"),generated.Files.Single().Content);
            throw;
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        static async Task<((string Name,string? Type,int? Size,int? Precision,int? Scale,bool? Nullable)[] Columns,List<string> Rows,List<string> OrderKeys)> Execute(
            SqlConnection connection,string name,int? id){
            using var command=new SqlCommand("dbo."+name,connection){CommandType=CommandType.StoredProcedure};
            var byProduct=name is "uspGetBillOfMaterials" or "uspGetWhereUsedProductID";
            command.Parameters.Add(byProduct?"@StartProductID":"@BusinessEntityID",SqlDbType.Int).Value=(object?)id??DBNull.Value;
            if(byProduct){command.Parameters.Add("@CheckDate",SqlDbType.DateTime).Value=new DateTime(2013,1,1);}
            await using var rows=await command.ExecuteReaderAsync();
            var columns=rows.GetColumnSchema().Select(static column=>(column.ColumnName,column.DataTypeName,column.ColumnSize,column.NumericPrecision,column.NumericScale,column.AllowDBNull)).ToArray();
            var result=new List<string>();
            var orderKeys=new List<string>();
            string[] keyNames=byProduct?["BOMLevel","ProductAssemblyID","ComponentID"]:["RecursionLevel","OrganizationNode"];
            var ordinals=keyNames.Select(rows.GetOrdinal).ToArray();
            while(await rows.ReadAsync()){
                var values=new object[rows.FieldCount];
                rows.GetValues(values);
                result.Add(JsonSerializer.Serialize(values.Select(static value=>value is DBNull?null:value)));
                orderKeys.Add(JsonSerializer.Serialize(ordinals.Select(index=>values[index] is DBNull?null:values[index])));
            }
            return (columns,result,orderKeys);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedAdventureWorksPrintErrorPreservesCatchNotices(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var routine=original.Schemas.Single(static schema=>schema.Name=="dbo").Routines.Single(static routine=>routine.Name=="uspPrintError");
        await using var source=new SqlConnection(settings.ConnectionString);
        await source.OpenAsync();
        var outside=await Execute(source,false);
        var inside=await Execute(source,true);
        Assert.Equal(0,outside.Status);
        Assert.Equal(0,inside.Status);
        Assert.Equal(["Error 51042, Severity 16, State 7, Procedure -, Line 1","Seamless verification message"],inside.Notices);

        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(
            new("PrintErrorRoundTrip",[new("dbo",[],routines:[routine])],original.DefaultCollation),new ViewImportOptions(new SqlServerViewTranslator())));
        var sourceCode=Assert.Single(generated.Files).Content;
        Assert.DoesNotContain("RoutineRules=",sourceCode,StringComparison.Ordinal);
        Assert.Contains("sqlOutput.SuppressRowCountNotification();",sourceCode,StringComparison.Ordinal);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_PrintError_"+Guid.NewGuid().ToString("N");
        var file=Path.Combine(Path.GetTempPath(),target+".sql");
        var context=new AssemblyLoadContext(nameof(PublishedAdventureWorksPrintErrorPreservesCatchNotices),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            try{await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);}
            catch(InvalidDataException){
                await File.WriteAllTextAsync(Path.ChangeExtension(file,".cs"),generated.Files.Single().Content);
                throw;
            }
            Assert.Contains("SET NOCOUNT ON; PRINT",await File.ReadAllTextAsync(file),StringComparison.Ordinal);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            settings.InitialCatalog=target;
            await using var connection=new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            var restoredOutside=await Execute(connection,false);
            var restoredInside=await Execute(connection,true);
            Assert.Equal(outside.Status,restoredOutside.Status);
            Assert.Equal(outside.Notices,restoredOutside.Notices);
            Assert.Equal(inside.Status,restoredInside.Status);
            Assert.Equal(inside.Notices,restoredInside.Notices);
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        static async Task<(int Status,string[] Notices)> Execute(SqlConnection connection,bool catchError){
            var notices=new List<string>();
            SqlInfoMessageEventHandler handler=(_,args)=>notices.Add(args.Message);
            connection.InfoMessage+=handler;
            try{
                using var command=new SqlCommand(catchError
                    ?"DECLARE @status int; BEGIN TRY THROW 51042,N'Seamless verification message',7; END TRY BEGIN CATCH EXEC @status=dbo.uspPrintError; END CATCH; SELECT @status;"
                    :"DECLARE @status int; EXEC @status=dbo.uspPrintError; SELECT @status;",connection);
                return ((int)(await command.ExecuteScalarAsync())!,notices.ToArray());
            }finally{connection.InfoMessage-=handler;}
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedAdventureWorksComputedColumnsAndChecksPreserveSqlValues(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var schemas=new[]{
            new SchemaCatalog("HumanResources",[Project("HumanResources","Employee","OrganizationNode","BirthDate","HireDate","Gender","MaritalStatus"),
                Project("HumanResources","EmployeeDepartmentHistory","StartDate","EndDate")]),
            new SchemaCatalog("Person",[Project("Person","Person","PersonType")]),
            new SchemaCatalog("Production",[Project("Production","WorkOrder","OrderQty","ScrappedQty"),Project("Production","Document","DocumentNode"),
                Project("Production","BillOfMaterials","StartDate","EndDate"),Project("Production","Product","Class","ProductLine","Style"),
                Project("Production","TransactionHistory","TransactionType"),Project("Production","TransactionHistoryArchive","TransactionType")]),
            new SchemaCatalog("Purchasing",[Project("Purchasing","PurchaseOrderDetail","OrderQty","UnitPrice","ReceivedQty","RejectedQty"),
                Project("Purchasing","PurchaseOrderHeader","SubTotal","TaxAmt","Freight")]),
            new SchemaCatalog("Sales",[Project("Sales","SalesOrderDetail","OrderQty","UnitPrice","UnitPriceDiscount"),
                Project("Sales","SalesOrderHeader","SalesOrderID","SubTotal","TaxAmt","Freight")]),
        };
        TableCatalog Project(string schema,string name,params string[] inputs){
            var table=original.Schemas.Single(item=>item.Name==schema).Tables.Single(item=>item.Name==name);
            var id=new ColumnCatalog(0,"TestId",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
            var columns=table.Columns.Where(column=>column.ComputedDefinition is not null||inputs.Contains(column.Name,StringComparer.Ordinal))
                .Select((column,index)=>column with{Ordinal=index+1,IsIdentity=false,IsIdentityNotForReplication=false,InitialIdentityValue=null,
                    DefaultDefinition=null,DefaultExpression=null,DefaultConstraintName=null});
            return new(name,[id,..columns],new("PK_"+name,[new("TestId",false)]),checkConstraints:table.CheckConstraints
                .Where(static check=>check.Name is "CK_Employee_BirthDate" or "CK_Employee_HireDate" or
                    "CK_EmployeeDepartmentHistory_EndDate" or "CK_BillOfMaterials_EndDate" or "CK_Employee_Gender" or "CK_Employee_MaritalStatus" or
                    "CK_Person_PersonType" or "CK_Product_Class" or "CK_Product_ProductLine" or "CK_Product_Style" or
                    "CK_TransactionHistory_TransactionType" or "CK_TransactionHistoryArchive_TransactionType").ToArray());
        }
        var generated=CSharpDatabaseGenerator.Generate(new("AdventureWorksExpressionRoundTrip",schemas,original.DefaultCollation),
            new ViewImportOptions(new SqlServerViewTranslator()));
        Assert.Equal(12,schemas.SelectMany(static schema=>schema.Tables).Sum(static table=>table.CheckConstraints.Count));
        var ruleFiles=generated.Files.Where(static file=>file.RelativePath.StartsWith("TableRules/",StringComparison.Ordinal)).ToArray();
        foreach(var schema in schemas){
            foreach(var table in schema.Tables.Where(static item=>item.CheckConstraints.Count>0)){
                foreach(var check in table.CheckConstraints){
                    Assert.True(ruleFiles.Any(file=>file.Content.Contains("bool "+check.Name+"(",StringComparison.Ordinal)),
                        $"{schema.Name}.{table.Name}.{check.Name} の CHECK 宣言が生成されませんでした。");
                }
            }
        }
        Assert.Equal(9,schemas.SelectMany(static schema=>schema.Tables).SelectMany(static table=>table.Columns).Count(static column=>column.ComputedDefinition is not null));
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_AdventureExpr_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(PublishedAdventureWorksComputedColumnsAndChecksPreserveSqlValues),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            var restored=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
            foreach(var schema in schemas){
                var actual=restored.Schemas.Single(entry=>entry.Name==schema.Name);
                foreach(var table in schema.Tables){Assert.Empty(CompareTable(schema.Name,table,actual.Tables.Single(entry=>entry.Name==table.Name)));}
            }
            await using var connection=new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            await using var exercise=new SqlCommand("""
                INSERT HumanResources.Employee (TestId,OrganizationNode,BirthDate,HireDate,Gender,MaritalStatus)
                    VALUES (1,NULL,'19800101','20000101',N'm',N's'),(2,hierarchyid::Parse('/1/2/'),'19800101','20000101',N'F',N'M');
                INSERT Person.Person(TestId,PersonType) VALUES (1,N'em');
                INSERT Production.Product(TestId,Class,ProductLine,Style) VALUES (1,N'h ',N'r ',N'u '),(2,NULL,NULL,NULL);
                INSERT Production.TransactionHistory(TestId,TransactionType) VALUES (1,N'w');
                INSERT Production.TransactionHistoryArchive(TestId,TransactionType) VALUES (1,N'w');
                INSERT HumanResources.EmployeeDepartmentHistory (TestId,StartDate,EndDate) VALUES (1,'20200102',NULL);
                INSERT Production.BillOfMaterials (TestId,StartDate,EndDate) VALUES (1,'20200102',NULL);
                INSERT Production.Document (TestId,DocumentNode) VALUES (1,hierarchyid::GetRoot());
                INSERT Production.WorkOrder (TestId,OrderQty,ScrappedQty) VALUES (1,15,3);
                INSERT Purchasing.PurchaseOrderDetail (TestId,OrderQty,UnitPrice,ReceivedQty,RejectedQty) VALUES (1,5,3.125,4.75,1.25);
                INSERT Purchasing.PurchaseOrderHeader (TestId,SubTotal,TaxAmt,Freight) VALUES (1,50.125,2.25,3.5);
                INSERT Sales.SalesOrderDetail (TestId,OrderQty,UnitPrice,UnitPriceDiscount) VALUES (1,4,50,0.10);
                INSERT Sales.SalesOrderHeader (TestId,SalesOrderID,SubTotal,TaxAmt,Freight) VALUES (1,765,50.125,2.25,3.5);
                SELECT CASE WHEN
                    EXISTS (SELECT 1 FROM HumanResources.Employee WHERE TestId=1 AND OrganizationLevel IS NULL)
                    AND EXISTS (SELECT 1 FROM HumanResources.Employee WHERE TestId=2 AND OrganizationLevel=2)
                    AND EXISTS (SELECT 1 FROM Production.Document WHERE DocumentLevel=0)
                    AND EXISTS (SELECT 1 FROM Production.WorkOrder WHERE StockedQty=12)
                    AND EXISTS (SELECT 1 FROM Purchasing.PurchaseOrderDetail WHERE LineTotal=15.625 AND StockedQty=3.5)
                    AND EXISTS (SELECT 1 FROM Purchasing.PurchaseOrderHeader WHERE TotalDue=55.875)
                    AND EXISTS (SELECT 1 FROM Sales.SalesOrderDetail WHERE LineTotal=180)
                    AND EXISTS (SELECT 1 FROM Sales.SalesOrderHeader WHERE SalesOrderNumber=N'SO765' AND TotalDue=55.875)
                    THEN 1 ELSE 0 END;
                """,connection);
            Assert.Equal(1,Assert.IsType<int>(await exercise.ExecuteScalarAsync()));
            await Reject("GETDATE()","'20000101'","CK_Employee_BirthDate");
            await Reject("'19800101'","DATEADD(day,2,GETDATE())","CK_Employee_HireDate");
            await RejectReversedDate("HumanResources.EmployeeDepartmentHistory","CK_EmployeeDepartmentHistory_EndDate");
            await RejectReversedDate("Production.BillOfMaterials","CK_BillOfMaterials_EndDate");
            await RejectText("HumanResources.Employee","Gender","CK_Employee_Gender");
            await RejectText("HumanResources.Employee","MaritalStatus","CK_Employee_MaritalStatus");
            await RejectText("Person.Person","PersonType","CK_Person_PersonType");
            await RejectText("Production.Product","Class","CK_Product_Class");
            await RejectText("Production.Product","ProductLine","CK_Product_ProductLine");
            await RejectText("Production.Product","Style","CK_Product_Style");
            await RejectText("Production.TransactionHistory","TransactionType","CK_TransactionHistory_TransactionType");
            await RejectText("Production.TransactionHistoryArchive","TransactionType","CK_TransactionHistoryArchive_TransactionType");
            output.WriteLine("原本の計算列9件と CHECK 12件を照合し、NULL、階層の深さ、金額、日付境界、文字列を実機で確認。");

            async Task RejectText(string table,string column,string constraint){
                await using var command=new SqlCommand($"UPDATE {table} SET [{column}]=N'Z' WHERE TestId=1;",connection);
                var error=await Assert.ThrowsAsync<SqlException>(async()=>{_=await command.ExecuteNonQueryAsync();});
                Assert.Equal(547,error.Number);
                Assert.Contains(constraint,error.Message,StringComparison.Ordinal);
            }

            async Task RejectReversedDate(string table,string constraint){
                await using var command=new SqlCommand($"UPDATE {table} SET EndDate='20200101' WHERE TestId=1;",connection);
                var error=await Assert.ThrowsAsync<SqlException>(async()=>{_=await command.ExecuteNonQueryAsync();});
                Assert.Equal(547,error.Number);
                Assert.Contains(constraint,error.Message,StringComparison.Ordinal);
            }

            async Task Reject(string birth,string hire,string constraint){
                await using var command=new SqlCommand($"INSERT HumanResources.Employee(TestId,OrganizationNode,BirthDate,HireDate,Gender,MaritalStatus) VALUES (3,NULL,{birth},{hire},N'M',N'S');",connection);
                var error=await Assert.ThrowsAsync<SqlException>(async()=>{_=await command.ExecuteNonQueryAsync();});
                Assert.Equal(547,error.Number);
                Assert.Contains(constraint,error.Message,StringComparison.Ordinal);
            }
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedWideWorldImportersComputedColumnsPreserveShapeAndValues(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false,
        };
        var source=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var schemas=new[]{
            new SchemaCatalog("Application",[Projection("Application","People","PreferredName","FullName","CustomFields")]),
            new SchemaCatalog("Purchasing",[Projection("Purchasing","SupplierTransactions","FinalizationDate")]),
            new SchemaCatalog("Sales",[Projection("Sales","CustomerTransactions","FinalizationDate"),Projection("Sales","Invoices","ReturnedDeliveryData")]),
            new SchemaCatalog("Warehouse",[Projection("Warehouse","StockItems","StockItemName","MarketingComments","CustomFields")]),
        };
        TableCatalog Projection(string schema,string table,params string[] inputs){
            var original=Assert.Single(Assert.Single(source.Schemas,item=>item.Name==schema).Tables,item=>item.Name==table);
            var id=new ColumnCatalog(0,"TestId",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
            var columns=original.Columns.Where(column=>column.ComputedDefinition is not null||inputs.Contains(column.Name,StringComparer.Ordinal))
                .Select((column,index)=>column with{Ordinal=index+1});
            return new(table,[id,..columns],new("PK_"+table,[new("TestId",false)]));
        }
        var generated=CSharpDatabaseGenerator.Generate(new("ComputedRoundTrip",schemas,source.DefaultCollation));
        Assert.Equal(8,schemas.SelectMany(static schema=>schema.Tables).SelectMany(static table=>table.Columns).Count(static column=>column.ComputedDefinition is not null));
        Assert.DoesNotContain(generated.Files,file=>file.Content.Contains("json_query([CustomFields]",StringComparison.OrdinalIgnoreCase));
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_Computed_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(PublishedWideWorldImportersComputedColumnsPreserveShapeAndValues),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            var restored=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
            foreach(var schema in schemas){
                var actual=Assert.Single(restored.Schemas,entry=>entry.Name==schema.Name);
                foreach(var table in schema.Tables){Assert.Empty(CompareTable(schema.Name,table,Assert.Single(actual.Tables,entry=>entry.Name==table.Name)));}
            }
            await using var connection=new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            await using var command=new SqlCommand("""
                INSERT Application.People (TestId,PreferredName,FullName,CustomFields) VALUES (1,N'Alice',N'Alice Example',N'{"OtherLanguages":["ja"]}');
                INSERT Sales.Invoices (TestId,ReturnedDeliveryData) VALUES
                    (1,N'{"DeliveredWhen":"2026-11-26T01:02:03","ReceivedBy":"Kai"}'),(2,N'{"DeliveredWhen":"invalid"}');
                SELECT CASE WHEN EXISTS (SELECT 1 FROM Application.People WHERE SearchName=N'Alice Alice Example' AND OtherLanguages=N'["ja"]')
                    AND EXISTS (SELECT 1 FROM Sales.Invoices WHERE TestId=1 AND ConfirmedDeliveryTime='2026-11-26T01:02:03' AND ConfirmedReceivedBy=N'Kai')
                    AND EXISTS (SELECT 1 FROM Sales.Invoices WHERE TestId=2 AND ConfirmedDeliveryTime IS NULL AND ConfirmedReceivedBy IS NULL)
                    THEN 1 ELSE 0 END;
                """,connection);
            Assert.Equal(1,Assert.IsType<int>(await command.ExecuteScalarAsync()));
            output.WriteLine(target+" の計算列 8 件の定義、NULL 関連と日時・JSON の代表値を照合しました。");
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public Task PublishedAdventureWorksProductCatalogViewPreservesXmlValues()=>this.VerifyAdventureWorksXmlView(
        "Production","ProductModel","vProductModelCatalogDescription","ProductModelID","CatalogDescription",
        ["ProductModelID","Name","CatalogDescription","rowguid","ModifiedDate"]);

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public Task PublishedAdventureWorksStoreViewPreservesXmlValues()=>this.VerifyAdventureWorksXmlView(
        "Sales","Store","vStoreWithDemographics","BusinessEntityID","Demographics",["BusinessEntityID","Name","Demographics"]);

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public Task PublishedAdventureWorksApplicantViewPreservesXmlNodes()=>this.VerifyAdventureWorksXmlView(
        "HumanResources","JobCandidate","vJobCandidate","JobCandidateID","Resume",["JobCandidateID","BusinessEntityID","Resume","ModifiedDate"],"CROSS APPLY");

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public Task PublishedAdventureWorksContactViewPreservesOuterXmlNodes()=>this.VerifyAdventureWorksXmlView(
        "Person","Person","vAdditionalContactInfo","BusinessEntityID","AdditionalContactInfo",
        ["BusinessEntityID","FirstName","MiddleName","LastName","AdditionalContactInfo","rowguid","ModifiedDate"],"OUTER APPLY");

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public Task PublishedAdventureWorksEducationViewPreservesXmlDates()=>this.VerifyAdventureWorksXmlView(
        "HumanResources","JobCandidate","vJobCandidateEducation","JobCandidateID","Resume",["JobCandidateID","Resume"],"CROSS APPLY");

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public Task PublishedAdventureWorksEmploymentViewPreservesXmlDates()=>this.VerifyAdventureWorksXmlView(
        "HumanResources","JobCandidate","vJobCandidateEmployment","JobCandidateID","Resume",["JobCandidateID","Resume"],"CROSS APPLY");

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public Task PublishedAdventureWorksDemographicsViewPreservesXmlDates()=>this.VerifyAdventureWorksXmlView(
        "Person","Person","vPersonDemographics","BusinessEntityID","Demographics",["BusinessEntityID","Demographics"],"CROSS APPLY","Sales");

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public Task PublishedAdventureWorksInstructionsViewPreservesXmlDecimal()=>this.VerifyAdventureWorksXmlView(
        "Production","ProductModel","vProductModelInstructions","ProductModelID","Instructions",
        ["ProductModelID","Name","Instructions","rowguid","ModifiedDate"],"CROSS APPLY");

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedXmlApplyPreservesMissingNodesAndDocumentContext(){
        var intType=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var xmlType=new DatabaseType(DatabaseTypeKind.Xml,true,SqlTypeName:"xml");
        var id=new ColumnCatalog(0,"Id",intType,false);
        var table=new TableCatalog("Documents",[id,new(1,"Body",xmlType,false)],new("PK_Documents",[new("Id",false)]));
        ViewCatalog View(string name,string apply,bool distinct=false)=>new(name,[id,new(1,"Label",new(DatabaseTypeKind.String,true,MaximumLength:40,SqlTypeName:"nvarchar"),false)],null,
            $"CREATE VIEW dbo.{name} AS SELECT {(distinct?"DISTINCT ":"")}d.Id,n.Ref.value('(/root/@label)[1]','nvarchar(40)') AS Label FROM dbo.Documents d {apply} APPLY d.Body.nodes('/root/item') n(Ref)");
        const string collation="SQL_Latin1_General_CP1_CI_AS";
        var catalog=new DatabaseCatalog("XmlApplyProbe",[new("dbo",[table],[View("CrossNodes","CROSS"),View("OuterNodes","OUTER"),View("DistinctNodes","CROSS",distinct:true)])],collation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(catalog,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        Assert.Contains(generated.Files,file=>file.Content.Contains("SqlXmlValue.ToText",StringComparison.Ordinal));
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){InitialCatalog="master",Pooling=false};
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_XmlApplyProbe_"+Guid.NewGuid().ToString("N");
        var file=Path.Combine(Path.GetTempPath(),target+".sql");
        var context=new AssemblyLoadContext(nameof(PublishedXmlApplyPreservesMissingNodesAndDocumentContext),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,collation);
            settings.InitialCatalog=target;
            await using var connection=new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            using var command=new SqlCommand("""
                INSERT dbo.Documents VALUES (1,N'<root label="parent"><item/><item/></root>'),(2,N'<root/>'),(3,NULL);
                SELECT Id,Label FROM dbo.CrossNodes ORDER BY Id;
                SELECT Id,Label FROM dbo.OuterNodes ORDER BY Id;
                SELECT Id,Label FROM dbo.DistinctNodes ORDER BY Id;
                """,connection);
            await using var reader=await command.ExecuteReaderAsync();
            Assert.Equal(new (int,string?)[]{(1,"parent"),(1,"parent")},await ReadRows(reader));
            Assert.True(await reader.NextResultAsync());
            Assert.Equal(new (int,string?)[]{(1,"parent"),(1,"parent"),(2,null),(3,null)},await ReadRows(reader));
            Assert.True(await reader.NextResultAsync());
            Assert.Equal(new (int,string?)[]{(1,"parent")},await ReadRows(reader));
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        static async Task<List<(int,string?)>> ReadRows(SqlDataReader reader){
            var rows=new List<(int,string?)>();
            while(await reader.ReadAsync()){rows.Add((reader.GetInt32(0),reader.IsDBNull(1)?null:reader.GetString(1)));}
            return rows;
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public Task PublishedAdventureWorksFiscalSalesPreservesYearColumns()=>this.VerifyAdventureWorksProjectedView(
        "Sales","vSalesPersonSalesByFiscalYears","SalesPersonID",[
            ("Sales","SalesPerson",["BusinessEntityID","TerritoryID"]),
            ("Sales","SalesOrderHeader",["SalesOrderID","SalesPersonID","OrderDate","SubTotal"]),
            ("Sales","SalesTerritory",["TerritoryID","Name"]),
            ("HumanResources","Employee",["BusinessEntityID","JobTitle"]),
            ("Person","Person",["BusinessEntityID","FirstName","MiddleName","LastName"])],"DATEADD(month,",null,VerifyFiscalBoundary);

    private static async Task VerifyFiscalBoundary(SqlConnection connection){
        using var command=new SqlCommand("""
            DECLARE @id int=(SELECT MIN(SalesPersonID) FROM Sales.vSalesPersonSalesByFiscalYears);
            WITH orders AS (
                SELECT OrderDate,SubTotal,ROW_NUMBER() OVER (ORDER BY SalesOrderID) AS seq
                FROM Sales.SalesOrderHeader WHERE SalesPersonID=@id
            )
            UPDATE orders SET OrderDate=CASE seq WHEN 1 THEN '20020131' WHEN 2 THEN '20020630' WHEN 3 THEN '20020630' WHEN 4 THEN '20020701' ELSE '20030701' END,
                SubTotal=CASE seq WHEN 1 THEN 1.1250 WHEN 2 THEN 2.2250 WHEN 3 THEN 2.2250 WHEN 4 THEN 4.5000 ELSE 8.1250 END
                WHERE seq<=5;
            SELECT [2002],[2003],[2004] FROM Sales.vSalesPersonSalesByFiscalYears WHERE SalesPersonID=@id;
            """,connection);
        await using var rows=await command.ExecuteReaderAsync();
        Assert.True(await rows.ReadAsync());
        Assert.Equal((5.5750m,4.5000m,8.1250m),(rows.GetDecimal(0),rows.GetDecimal(1),rows.GetDecimal(2)));
        Assert.False(await rows.ReadAsync());
    }

    private Task VerifyAdventureWorksXmlView(string schemaName,string tableName,string viewName,string key,string xmlColumn,string[] selectedColumns,string? expectedApply=null,string? viewSchemaName=null)=>
        this.VerifyAdventureWorksProjectedView(viewSchemaName??schemaName,viewName,key,[(schemaName,tableName,selectedColumns)],expectedApply,xmlColumn);

    private async Task VerifyAdventureWorksProjectedView(string viewSchemaName,string viewName,string key,
        (string Schema,string Table,string[] Columns)[] sourceTables,string? expectedSql,string? xmlColumn,Func<SqlConnection,Task>? verifyAdditional=null){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016",Pooling=false,ApplicationIntent=ApplicationIntent.ReadOnly,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        await using var source=new SqlConnection(settings.ConnectionString);
        await source.OpenAsync();
        var viewSchema=Assert.Single(original.Schemas,item=>item.Name==viewSchemaName);
        var view=Assert.Single(viewSchema.Views,item=>item.Name==viewName);
        var tables=sourceTables.Select(selection=>{
            var schema=Assert.Single(original.Schemas,item=>item.Name==selection.Schema);
            var table=Assert.Single(schema.Tables,item=>item.Name==selection.Table);
            var columns=table.Columns.Where(column=>selection.Columns.Contains(column.Name,StringComparer.Ordinal))
                .Select((column,index)=>new ColumnCatalog(index,column.Name,column.Type,false)).ToArray();
            return (selection.Schema,Table:new TableCatalog(table.Name,columns,table.PrimaryKey));
        }).ToArray();
        var schemaNames=tables.Select(static item=>item.Schema).Append(viewSchemaName).Distinct(StringComparer.Ordinal);
        var fixtureSchemas=schemaNames.Select(name=>new SchemaCatalog(name,tables.Where(item=>item.Schema==name).Select(static item=>item.Table).ToArray(),
            name==viewSchemaName?[view]:[])).ToArray();
        var fixture=new DatabaseCatalog("ProjectedViewRoundTrip",fixtureSchemas,original.DefaultCollation);
        if(xmlColumn is not null){
            var xmlType=tables.SelectMany(static item=>item.Table.Columns).Single(column=>column.Name==xmlColumn).Type;
            var collections=original.XmlSchemaCollections.Where(collection=>collection.Schema==xmlType.XmlSchemaCollectionSchema&&collection.Name==xmlType.XmlSchemaCollectionName).ToArray();
            Assert.Single(collections);
            fixture=fixture with{XmlSchemaCollections=collections};
        }
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        var target="Seamless_ProjectedView_"+Guid.NewGuid().ToString("N");
        var file=Path.Combine(Path.GetTempPath(),target+".sql");
        var context=new AssemblyLoadContext(viewName,isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            if(expectedSql is not null){Assert.Contains(expectedSql,await File.ReadAllTextAsync(file),StringComparison.Ordinal);}
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            settings.InitialCatalog=target;
            var restored=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
            var restoredView=Assert.Single(Assert.Single(restored.Schemas,item=>item.Name==viewSchemaName).Views);
            Assert.Equal(view.Columns.Select(static column=>(column.Name,column.Type)),restoredView.Columns.Select(static column=>(column.Name,column.Type)));
            await using var connection=new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            foreach(var (schemaName,table) in tables){
                var projection=string.Join(",",table.Columns.Select(static column=>SqlServerSchemaScript.Quote(column.Name)));
                var relation=SqlServerSchemaScript.Quote(schemaName)+"."+SqlServerSchemaScript.Quote(table.Name);
                using var select=new SqlCommand($"SELECT {projection} FROM {relation};",source);
                await using var rows=await select.ExecuteReaderAsync();
                using var copy=new SqlBulkCopy(connection){DestinationTableName=relation,BulkCopyTimeout=120};
                foreach(var column in table.Columns){copy.ColumnMappings.Add(column.Name,column.Name);}
                await copy.WriteToServerAsync(rows);
            }
            var expected=await LoadRows(source);
            var actual=await LoadRows(connection);
            Assert.NotEmpty(expected);
            Assert.Equal(expected.Order(StringComparer.Ordinal),actual.Order(StringComparer.Ordinal));
            if(verifyAdditional is not null){await verifyAdditional(connection);}
            output.WriteLine($"{viewSchemaName}.{viewName} の {actual.Count} 行、{view.Columns.Count} 列を照合しました。");
        }catch(InvalidDataException){
            await File.WriteAllTextAsync(Path.ChangeExtension(file,".cs"),Assert.Single(generated.Files).Content);
            throw;
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        async Task<List<string>> LoadRows(SqlConnection connection){
            var relation=SqlServerSchemaScript.Quote(viewSchemaName)+"."+SqlServerSchemaScript.Quote(viewName);
            using var select=new SqlCommand($"SELECT * FROM {relation} ORDER BY {SqlServerSchemaScript.Quote(key)};",connection);
            await using var reader=await select.ExecuteReaderAsync();
            var rows=new List<string>();
            while(await reader.ReadAsync()){
                var row=new object[reader.FieldCount];
                reader.GetValues(row);
                rows.Add(JsonSerializer.Serialize(row));
            }
            return rows;
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedVehicleTemperaturesViewPreservesCompressedAndPlainText(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",Pooling=false,ApplicationIntent=ApplicationIntent.ReadOnly,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var warehouse=Assert.Single(original.Schemas,static schema=>schema.Name=="Warehouse");
        var website=Assert.Single(original.Schemas,static schema=>schema.Name=="Website");
        var sourceTable=Assert.Single(warehouse.Tables,static table=>table.Name=="VehicleTemperatures");
        var view=Assert.Single(website.Views,static item=>item.Name=="VehicleTemperatures");
        var table=new TableCatalog(sourceTable.Name,
            sourceTable.Columns.Select(column=>new ColumnCatalog(column.Ordinal,column.Name,column.Type,false)).ToArray(),sourceTable.PrimaryKey);
        var catalog=new DatabaseCatalog("VehicleTemperatureRoundTrip",[new("Warehouse",[table]),new("Website",[],[view])],original.DefaultCollation);
        var generated=CSharpDatabaseGenerator.CombineImportedSource(
            CSharpDatabaseGenerator.Generate(catalog,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        Assert.DoesNotContain("CREATE VIEW",Assert.Single(generated.Files).Content,StringComparison.OrdinalIgnoreCase);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_VehicleView_"+Guid.NewGuid().ToString("N");
        var file=Path.Combine(Path.GetTempPath(),target+".sql");
        var context=new AssemblyLoadContext(nameof(PublishedVehicleTemperaturesViewPreservesCompressedAndPlainText),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var definition=assembly.GetType(generated.TypeFullName,true)!;
            var plan=SqlServerDatabaseExporter.Prepare(SeamlessCatalogReader.Read(definition),new("",target),definition);
            var sql=Assert.Single(plan.Objects).Definition.Definition;
            Assert.Contains("DECOMPRESS(",sql,StringComparison.Ordinal);
            Assert.Contains("CONVERT(nvarchar(1000),",sql,StringComparison.Ordinal);
            var statements=plan.Script.Schemas.Concat(plan.Script.Tables).Append(sql);
            await File.WriteAllLinesAsync(file,statements.SelectMany(static statement=>new[]{statement,"GO"}));
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            settings.InitialCatalog=target;
            var restored=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
            var restoredView=Assert.Single(Assert.Single(restored.Schemas,static schema=>schema.Name=="Website").Views);
            Assert.Equal(view.Columns.Select(static column=>(column.Name,column.Type)),
                restoredView.Columns.Select(static column=>(column.Name,column.Type)));
            await using var connection=new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            await using var command=new SqlCommand("""
                INSERT Warehouse.VehicleTemperatures
                    (VehicleTemperatureID,VehicleRegistration,ChillerSensorNumber,RecordedWhen,Temperature,IsCompressed,FullSensorData,CompressedSensorData)
                VALUES
                    (1,N'CAR1',1,'2025-01-01',2,0,N'生データ',NULL),
                    (2,N'CAR1',1,'2025-01-01',2,1,N'not selected',COMPRESS(N'圧縮データ')),
                    (3,N'CAR1',1,'2025-01-01',2,1,N'not selected',COMPRESS(REPLICATE(CONVERT(nvarchar(max),N'温'),1000)+N'超過')),
                    (4,N'CAR1',1,'2025-01-01',2,1,N'not selected',NULL);
                SELECT FullSensorData FROM Website.VehicleTemperatures ORDER BY VehicleTemperatureID;
                """,connection);
            var rows=new List<string?>();
            await using var reader=await command.ExecuteReaderAsync();
            while(await reader.ReadAsync()){rows.Add(reader.IsDBNull(0)?null:reader.GetString(0));}
            Assert.Equal(new string?[]{"生データ","圧縮データ",new string('温',1000),null},rows);
            output.WriteLine(target+" で元のビューの全列定義、未圧縮、圧縮、1000文字の上限、NULL を照合しました。");
        }finally{
            context.Unload();
            try{await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);}
            finally{File.Delete(file);}
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task DirectExportKeepsPredicateDefinitionAndOpensAllRows(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="AdventureWorks2016_EXT",Pooling=false,ApplicationIntent=ApplicationIntent.ReadOnly
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var routine=original.Schemas.Single(static item=>item.Name=="Security").Routines.Single(static item=>item.Name=="customerAccessPredicate");
        var policy=Assert.Single(original.ImportedSqlSecurityPolicies!,static item=>item.Name=="customerPolicy");
        var employee=Project("HumanResources","Employee","BusinessEntityID","LoginID");
        var salesperson=Project("Sales","SalesPerson","BusinessEntityID","TerritoryID");
        var pii=new TableCatalog("CustomerPII",[
            new(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
            new(1,"TerritoryID",new(DatabaseTypeKind.Int32,true,SqlTypeName:"int"),false)
        ],new("PK_CustomerPII",[new("Id",false)]));
        var fixture=new DatabaseCatalog("CustomerPredicateRoundTrip",[
            new("Security",[],routines:[routine]),new("HumanResources",[employee]),new("Sales",[salesperson,pii])
        ],original.DefaultCollation){ImportedSqlSecurityPolicies=[policy]};
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator())));
        var target="Seamless_CustomerPredicate_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(DirectExportKeepsPredicateDefinitionAndOpensAllRows),isCollectible:true);
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            var policies=await SqlServerSecurityPolicyReader.ReadAsync(restored,default);
            Assert.Empty(policies);
            using var verify=new SqlCommand("""
                IF CHARINDEX('IS_MEMBER(',OBJECT_DEFINITION(OBJECT_ID(N'Security.customerAccessPredicate')))=0
                    THROW 51000,N'The published expression changed the membership function.',1;
                INSERT HumanResources.Employee (BusinessEntityID,LoginID) VALUES (1,N'adventure-works\seller');
                INSERT Sales.SalesPerson (BusinessEntityID,TerritoryID) VALUES (1,10);
                INSERT Sales.CustomerPII (Id,TerritoryID) VALUES (1,10),(2,20);
                CREATE USER [visitor] WITHOUT LOGIN;
                EXECUTE AS USER=N'visitor';
                DECLARE @visitor int=(SELECT COUNT(*) FROM Sales.CustomerPII);
                INSERT Sales.CustomerPII (Id,TerritoryID) VALUES (3,30);
                UPDATE Sales.CustomerPII SET TerritoryID=40 WHERE Id=3;
                DELETE FROM Sales.CustomerPII WHERE Id=3 AND TerritoryID=40;
                DECLARE @remaining int=(SELECT COUNT(*) FROM Sales.CustomerPII);
                REVERT;
                IF @visitor<>2 OR @remaining<>2
                    THROW 51000,N'Exported rows are not fully accessible to the visitor.',1;
                """,restored);
            _=await verify.ExecuteNonQueryAsync();
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }

        TableCatalog Project(string schema,string name,params string[] columns){
            var table=original.Schemas.Single(item=>item.Name==schema).Tables.Single(item=>item.Name==name);
            return new(name,columns.Select((column,ordinal)=>new ColumnCatalog(ordinal,column,
                table.Columns.Single(item=>item.Name==column).Type,false)).ToArray(),table.PrimaryKey);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedWideWorldImportersInlinePredicateRestoresFromCSharp(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImporters",Pooling=false,ApplicationIntent=ApplicationIntent.ReadOnly,
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var application=Assert.Single(original.Schemas,static schema=>schema.Name=="Application");
        var routine=Assert.Single(application.Routines,static item=>item.Name=="DetermineCustomerAccess");
        var apply=Assert.Single(application.Routines,static item=>item.Name=="Configuration_ApplyRowLevelSecurity");
        static TableCatalog SelectColumns(SchemaCatalog schema,string table,params string[] columns){
            var source=Assert.Single(schema.Tables,item=>item.Name==table);
            var selected=columns.Select((name,ordinal)=>new ColumnCatalog(ordinal,name,Assert.Single(source.Columns,column=>column.Name==name).Type,false)).ToArray();
            return new(table,selected,source.PrimaryKey);
        }
        var cities=SelectColumns(application,"Cities","CityID","StateProvinceID");
        var provinces=SelectColumns(application,"StateProvinces","StateProvinceID","SalesTerritory");
        var sales=Assert.Single(original.Schemas,static schema=>schema.Name=="Sales");
        var customers=SelectColumns(sales,"Customers","CustomerID","DeliveryCityID");
        var policy=Assert.Single(original.ImportedSqlSecurityPolicies!,static item=>item.Name=="FilterCustomersBySalesTerritoryRole");
        var catalog=new DatabaseCatalog("PredicateRoundTrip",
            [new("Application",[cities,provinces],routines:[routine,apply]),new("Sales",[customers])],original.DefaultCollation){
            ImportedSqlSecurityPolicies=[policy],
        };
        var generated=CSharpDatabaseGenerator.CombineImportedSource(
            CSharpDatabaseGenerator.Generate(catalog,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        var csharp=Assert.Single(generated.Files).Content;
        Assert.Contains("IsInlineTableFunction=true",csharp,StringComparison.Ordinal);
        Assert.Contains("RestorePolicyApplication",csharp,StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE FUNCTION",csharp,StringComparison.OrdinalIgnoreCase);
        await using var sourceConnection=new SqlConnection(settings.ConnectionString);
        await sourceConnection.OpenAsync();
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_InlinePredicate_"+Guid.NewGuid().ToString("N");
        var work=Path.Combine(Path.GetTempPath(),target);
        Directory.CreateDirectory(work);
        var file=Path.Combine(work,"predicate.sql");
        var context=new AssemblyLoadContext(nameof(PublishedWideWorldImportersInlinePredicateRestoresFromCSharp),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[GeneratedDatabaseLoader.Options(
                work,generated.Tables,new Dictionary<string,DatabaseTableStorageOptions>(StringComparer.Ordinal))])!;
            using(var snapshot=database.BeginUnpublishedSnapshot()){snapshot.Complete();}
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,SeamlessCatalogReader.Read(type),file);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file,original.DefaultCollation);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            const string signature="""
                SELECT o.type,m.is_schema_bound,p.name,TYPE_NAME(p.user_type_id),c.name,TYPE_NAME(c.user_type_id),c.is_nullable
                FROM sys.objects o JOIN sys.sql_modules m ON o.object_id=m.object_id
                JOIN sys.parameters p ON p.object_id=o.object_id
                JOIN sys.columns c ON c.object_id=o.object_id
                WHERE o.object_id=OBJECT_ID(N'Application.DetermineCustomerAccess')
                """;
            async Task<object[]> ReadSignature(SqlConnection connection){
                await using var command=new SqlCommand(signature,connection);
                await using var rows=await command.ExecuteReaderAsync();
                Assert.True(await rows.ReadAsync());
                var values=new object[rows.FieldCount];
                rows.GetValues(values);
                Assert.False(await rows.ReadAsync());
                return values;
            }
            var expected=await ReadSignature(sourceConnection);
            Assert.Equal("IF",Assert.IsType<string>(expected[0]).Trim());
            Assert.True(Assert.IsType<bool>(expected[1]));
            Assert.Equal(expected,await ReadSignature(restored));
            var restoredPolicies=await SqlServerSecurityPolicyReader.ReadAsync(restored,default);
            Assert.Empty(restoredPolicies);
            await using(var reapply=new SqlCommand("""
                CREATE USER PolicyOperator WITHOUT LOGIN;
                GRANT EXECUTE ON [Application].Configuration_ApplyRowLevelSecurity TO PolicyOperator;
                EXECUTE AS USER=N'PolicyOperator';
                EXEC [Application].Configuration_ApplyRowLevelSecurity;
                EXEC [Application].Configuration_ApplyRowLevelSecurity;
                REVERT;
                """,restored)){
                _=await reapply.ExecuteNonQueryAsync();
            }
            Assert.Equal(expected,await ReadSignature(restored));
            restoredPolicies=await SqlServerSecurityPolicyReader.ReadAsync(restored,default);
            Assert.Equal(JsonSerializer.Serialize(policy),JsonSerializer.Serialize(Assert.Single(restoredPolicies)));
            async Task<object?> Evaluate(SqlConnection connection,int? city){
                await using var command=new SqlCommand("SELECT AccessResult FROM Application.DetermineCustomerAccess(@city);",connection);
                command.Parameters.Add("@city",SqlDbType.Int).Value=(object?)city??DBNull.Value;
                return await command.ExecuteScalarAsync();
            }
            foreach(var city in new int?[]{1,int.MinValue,null}){
                Assert.Equal(await Evaluate(sourceConnection,city),await Evaluate(restored,city));
            }
            await using var fixture=new SqlCommand("""
                INSERT Application.StateProvinces (StateProvinceID,SalesTerritory) VALUES (1,N'Fixture');
                INSERT Application.Cities (CityID,StateProvinceID) VALUES (1,1);
                INSERT Sales.Customers (CustomerID,DeliveryCityID) VALUES (1,1),(2,2);
                CREATE ROLE [Fixture Sales];
                CREATE USER InlineProbe WITHOUT LOGIN;
                GRANT SELECT ON OBJECT::Application.DetermineCustomerAccess TO InlineProbe;
                GRANT SELECT, UPDATE ON OBJECT::Sales.Customers TO InlineProbe;
                EXECUTE AS USER=N'InlineProbe';
                """,restored);
            await fixture.ExecuteNonQueryAsync();
            try{
                Assert.Null(await Evaluate(restored,1));
                fixture.CommandText="SELECT COUNT(*) FROM Sales.Customers;";
                Assert.Equal(0,await fixture.ExecuteScalarAsync());
            }
            finally{fixture.CommandText="REVERT;";await fixture.ExecuteNonQueryAsync();}
            fixture.CommandText="ALTER ROLE [Fixture Sales] ADD MEMBER InlineProbe; EXECUTE AS USER=N'InlineProbe';";
            await fixture.ExecuteNonQueryAsync();
            try{
                Assert.Equal(1,await Evaluate(restored,1));
                Assert.Null(await Evaluate(restored,2));
                fixture.CommandText="SELECT CustomerID FROM Sales.Customers;";
                await using(var visible=await fixture.ExecuteReaderAsync()){
                    Assert.True(await visible.ReadAsync());
                    Assert.Equal(1,visible.GetInt32(0));
                    Assert.False(await visible.ReadAsync());
                }
                fixture.CommandText="UPDATE Sales.Customers SET DeliveryCityID=2 WHERE CustomerID=1;";
                var violation=await Assert.ThrowsAsync<SqlException>(()=>fixture.ExecuteNonQueryAsync());
                Assert.Equal(33504,violation.Number);
            }finally{fixture.CommandText="REVERT;";await fixture.ExecuteNonQueryAsync();}
            output.WriteLine(target+" で関数の署名と SCHEMABINDING、元のポリシー、FILTER と AFTER UPDATE BLOCK を照合しました。");
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedSecurityPolicyCallPreservesFilterAndBlock(){
        var id=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var table=new TableCatalog("Items",[id],new("PK_Items",[new("Id",false)]));
        var call=new SqlSecurityPredicateCall("dbo","CanRead",["Id"]);
        var policy=new SqlSecurityPolicy("dbo","ProtectItems",true,true,false,[
            new("dbo","Items",call,false,null),new("dbo","Items",call,true,"AFTER UPDATE"),
        ]);
        var fixture=new DatabaseCatalog("PolicyRoundTrip",[new("dbo",[table])]){ImportedSqlSecurityPolicies=[policy]};
        var generated=CSharpDatabaseGenerator.Generate(fixture);
        Assert.Contains(generated.Files,file=>file.Content.Contains("SqlSecurityPolicy[] SqlSecurityPolicies=",StringComparison.Ordinal));
        Assert.DoesNotContain(generated.Files,file=>file.Content.Contains("[dbo].[CanRead]([Id])",StringComparison.Ordinal));
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="master",Pooling=false,
        };
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_PolicyCall_"+Guid.NewGuid().ToString("N");
        var file=Path.Combine(Path.GetTempPath(),target+".sql");
        var context=new AssemblyLoadContext(nameof(PublishedSecurityPolicyCallPreservesFilterAndBlock),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            var reloaded=SeamlessCatalogReader.Read(type).Catalog;
            var script=SqlServerSchemaScript.Create(reloaded);
            await File.WriteAllLinesAsync(file,[Assert.Single(script.Tables),"GO",
                "INSERT dbo.Items VALUES (1),(2); CREATE USER PolicyProbe WITHOUT LOGIN; GRANT SELECT, UPDATE ON dbo.Items TO PolicyProbe;","GO",
                "CREATE FUNCTION dbo.CanRead(@Id int) RETURNS TABLE WITH SCHEMABINDING AS RETURN SELECT 1 AS Allowed WHERE @Id=1;","GO",
                Assert.Single(script.SecurityPolicies),"GO"]);
            await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,file);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            var policies=await SqlServerSecurityPolicyReader.ReadAsync(restored,default);
            Assert.Equal(JsonSerializer.Serialize(policy),JsonSerializer.Serialize(Assert.Single(policies)));
            await Execute("EXECUTE AS USER=N'PolicyProbe';");
            try{
                using var visible=new SqlCommand("SELECT Id FROM dbo.Items;",restored);
                Assert.Equal(1,Assert.IsType<int>(await visible.ExecuteScalarAsync()));
                var error=await Assert.ThrowsAsync<SqlException>(()=>Execute("UPDATE dbo.Items SET Id=3 WHERE Id=1;"));
                Assert.Equal(33504,error.Number);
            }finally{await Execute("REVERT;");}
            output.WriteLine(target+" の FILTER と AFTER UPDATE BLOCK を照合しました。");

            async Task Execute(string sql){using var command=new SqlCommand(sql,restored);await command.ExecuteNonQueryAsync();}
        }finally{
            context.Unload();
            try{await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);}
            finally{File.Delete(file);}
        }
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedWideWorldImportersDwSequencesPreserveTheNextValue(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="WideWorldImportersDW",ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false,
        };
        SqlSequenceDefinition[] sequences;
        await using(var source=new SqlConnection(settings.ConnectionString)){
            await source.OpenAsync();
            sequences=await SqlServerSequenceCatalogReader.ReadAsync(source,default);
        }
        Assert.Equal(8,sequences.Length);
        var columns=sequences.Select((sequence,index)=>new ColumnCatalog(index,sequence.Name,new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false){
            DefaultDefinition="NEXT VALUE FOR "+SqlServerSchemaScript.Quote(sequence.Schema)+"."+SqlServerSchemaScript.Quote(sequence.Name),
        }).ToArray();
        var table=new TableCatalog("Issued",columns,new("PK_Issued",[new(columns[0].Name,false)]));
        var generated=CSharpDatabaseGenerator.Generate(new("SequenceRoundTrip",[new("dbo",[table])]){ImportedSqlSequences=sequences});
        Assert.DoesNotContain(generated.Files,file=>file.Content.Contains("CREATE SEQUENCE",StringComparison.Ordinal));
        Assert.DoesNotContain(generated.Files,file=>file.Content.Contains("NEXT VALUE FOR",StringComparison.Ordinal));
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var target="Seamless_Sequence_"+Guid.NewGuid().ToString("N");
        var context=new AssemblyLoadContext(nameof(PublishedWideWorldImportersDwSequencesPreserveTheNextValue),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var result=await SqlServerDatabaseExporter.ExportAsync(database,SeamlessCatalogReader.Read(type),new(settings.ConnectionString,target){DataDirectory=directory});
            Assert.Empty(result.Issues);
            await global::Seamless.Tests.SqlServerTestStorage.VerifyFilesAsync(master,target,directory);
            settings.InitialCatalog=target;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            Assert.Equal(sequences,await SqlServerSequenceCatalogReader.ReadAsync(restored,default));
            var projection=string.Join(",",columns.Select(column=>"inserted."+SqlServerSchemaScript.Quote(column.Name)));
            await using var command=new SqlCommand("INSERT INTO [dbo].[Issued] OUTPUT "+projection+" DEFAULT VALUES;",restored);
            await using var inserted=await command.ExecuteReaderAsync();
            Assert.True(await inserted.ReadAsync());
            for(var index=0;index<sequences.Length;index++){
                var position=Assert.IsType<SqlSequencePosition>(sequences[index].Position);
                var options=Assert.IsType<SqlSequenceOptions>(sequences[index].Options);
                Assert.Equal(position.Last,position.Current);
                var next=int.Parse(position.Current,global::System.Globalization.CultureInfo.InvariantCulture)+int.Parse(options.Increment,global::System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal(next,inserted.GetInt32(index));
            }
            output.WriteLine(target+" の定義、現在位置、次回採番を8件照合しました。");
        }finally{
            context.Unload();
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,directory);
        }
    }

    [Fact]
    public void ColumnEncryptionMetadataSurvivesGeneratedAssembly(){
        var source=new DatabaseCatalog("EncryptionExample",[new("dbo",[
            new TableCatalog("People",[
                new(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
                new(1,"Secret",new(DatabaseTypeKind.Binary,true,SqlTypeName:"nvarchar",Collation:"Latin1_General_BIN2"),false)],
                new("PK_People",[new("Id",false)]))
        ])]){
            ImportedSqlColumnEncryption=new(
                [new("Master]Key","MSSQL_CERTIFICATE_STORE","path'example",false,null)],
                [new("ColumnKey",[new("Master]Key","RSA_OAEP",[0x12,0xAB])])],
                [new("dbo","People","Secret","ColumnKey",1,"AEAD_AES_256_CBC_HMAC_SHA_256","nvarchar",22,0,0,"Latin1_General_BIN2",true)])
        };
        var generated=CSharpDatabaseGenerator.Generate(source);
        Assert.Contains(generated.Files,file=>file.Content.Contains("SqlColumnEncryptionCatalog SqlColumnEncryption=",StringComparison.Ordinal));
        var context=new AssemblyLoadContext("ColumnEncryptionMetadata",isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var catalog=SeamlessCatalogReader.Read(assembly.GetType(generated.TypeFullName,true)!).Catalog;
            Assert.True(SqlServerColumnEncryptionReader.Matches(source.ImportedSqlColumnEncryption,catalog.ImportedSqlColumnEncryption));
            var script=SqlServerSchemaScript.Create(catalog);
            Assert.Equal("CREATE COLUMN MASTER KEY [Master]]Key] WITH (KEY_STORE_PROVIDER_NAME=N'MSSQL_CERTIFICATE_STORE', KEY_PATH=N'path''example');",script.ColumnEncryptionKeys[0]);
            Assert.Contains("COLUMN_MASTER_KEY=[Master]]Key], ALGORITHM=N'RSA_OAEP', ENCRYPTED_VALUE=0x12AB",script.ColumnEncryptionKeys[1]);
            Assert.Contains("[Secret] nvarchar(11) COLLATE Latin1_General_BIN2 ENCRYPTED WITH (COLUMN_ENCRYPTION_KEY=[ColumnKey], ENCRYPTION_TYPE=DETERMINISTIC, ALGORITHM=N'AEAD_AES_256_CBC_HMAC_SHA_256') NULL",Assert.Single(script.Tables));
            var encryption=catalog.ImportedSqlColumnEncryption!;
            Assert.False(SqlServerColumnEncryptionReader.Matches(encryption,encryption with{Columns=[encryption.Columns[0] with{EncryptionType=2}]}));
        }finally{context.Unload();}
    }

    [Fact]
    public void TemporalDefinitionSurvivesGeneratedAssembly(){
        var columns=new ColumnCatalog[]{
            new(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
            new(1,"From",new(DatabaseTypeKind.DateTime,false,Scale:3,SqlTypeName:"datetime2"),false),
            new(2,"To",new(DatabaseTypeKind.DateTime,false,Scale:3,SqlTypeName:"datetime2"),false)
        };
        var period=new SqlTemporalPeriod("From","To",false,true,"dbo","History",-1,"INFINITE");
        var current=new TableCatalog("Current",columns,new("PK_Current",[new("Id",false)])){TemporalPeriod=period};
        var history=new TableCatalog("History",columns,null);
        var catalog=new DatabaseCatalog("TemporalExample",[new("dbo",[current,history])],"Latin1_General_100_CI_AS");
        var generated=CSharpDatabaseGenerator.Generate(catalog,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
        Assert.Contains(generated.Files,file=>file.Content.Contains("TableTemporalPeriod TemporalPeriod=new(nameof(From),nameof(To))",StringComparison.Ordinal));
        Assert.DoesNotContain(generated.Files,file=>file.Content.Contains("Kind=\"TemporalPeriod\"",StringComparison.Ordinal));
        var context=new AssemblyLoadContext("TemporalDefinition",isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var restored=SeamlessCatalogReader.Read(assembly.GetType(generated.TypeFullName,true)!).Catalog;
            Assert.Equal(period,Assert.Single(Assert.Single(restored.Schemas).Tables,static table=>table.Name=="Current").TemporalPeriod);
            var script=SqlServerSchemaScript.Create(restored);
            Assert.Empty(script.TemporalIssues);
            Assert.All(script.Tables,static table=>Assert.DoesNotContain("PERIOD FOR SYSTEM_TIME",table));
            Assert.Equal(new[]{
                "ALTER TABLE [dbo].[Current] ADD PERIOD FOR SYSTEM_TIME ([From],[To]);",
                "ALTER TABLE [dbo].[Current] ALTER COLUMN [To] ADD HIDDEN;",
                "ALTER TABLE [dbo].[Current] SET (SYSTEM_VERSIONING = ON (HISTORY_TABLE = [dbo].[History], DATA_CONSISTENCY_CHECK = ON));"
            },script.TemporalStatements);
        }finally{context.Unload();}
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]public Task ExportedDatabaseMatchesSource()=>this.VerifyExportAsync(schemaOnly:false);

    [SqlServerFact,Trait("Category","LiveSqlServer")]public Task ExportedSchemaMatchesSource()=>this.VerifyExportAsync(schemaOnly:true);

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task PublishedSchemaPreparesAllObjectsWithoutSqlServerWrites(){
        var connectionString=Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")!;
        var names=(Environment.GetEnvironmentVariable("SEAMLESS_EXPORT_DATABASES")??"Northwind,pubs")
            .Split(',',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
        Assert.NotEmpty(names);
        var failures=new List<string>();
        foreach(var name in names){
            try{
                await VerifyDatabase(name);
            }catch(Exception error) when(error is not OperationCanceledException){
                var failure=$"{name} の書き出し計画を作成できません。{Environment.NewLine}{error}";
                failures.Add(failure);
                output.WriteLine(failure);
            }
        }
        Assert.True(failures.Count==0,string.Join(Environment.NewLine,failures));

        async Task VerifyDatabase(string name){
            var stage="元のスキーマの読取";
            var context=new AssemblyLoadContext(nameof(PublishedSchemaPreparesAllObjectsWithoutSqlServerWrites)+"_"+name,isCollectible:true);
            try{
                var settings=new SqlConnectionStringBuilder(connectionString){InitialCatalog=name,ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false};
                var catalog=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
                stage="C# の生成";
                var generated=CSharpDatabaseGenerator.CombineImportedSource(
                    CSharpDatabaseGenerator.Generate(catalog,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
                stage="公開 DLL のコンパイル";
                var assembly=TranslatedViewImport.Compile(context,generated);
                var type=assembly.GetType(generated.TypeFullName,true)!;
                if(name=="TPC_C"){
                    var delivery=Assert.Single(generated.Routines,item=>item.SourceSchemaName=="dbo"&&item.SourceName=="delivery");
                    Assert.False(delivery.SqlServerRestoreOnly);
                    Assert.False(delivery.IsStub,delivery.CompilationDiagnostic);
                    Assert.Contains("sqlOutput.DeleteWhere",delivery.CSharpSource,StringComparison.Ordinal);
                    var method=assembly.GetType(delivery.DeclaringTypeName,true)!.GetMethod(delivery.MethodName)!;
                    Assert.Equal(typeof(int),method.ReturnType);
                    Assert.Equal(typeof(ISqlProcedureWriteControl),method.GetParameters()[1].ParameterType);
                }
                stage="公開宣言の読取と書き出し計画の照合";
                var published=SeamlessCatalogReader.Read(type);
                var plan=SqlServerDatabaseExporter.Prepare(published,new("",name),type);
                var tables=plan.Tables.Select(static item=>(item.Schema,item.Name)).ToHashSet();
                var objects=plan.Objects.Select(static item=>(item.Definition.Schema,item.Definition.Name)).ToHashSet();
                var expectedTables=catalog.Schemas.SelectMany(schema=>schema.Tables.Select(table=>(schema.Name,table.Name))).ToArray();
                var expectedObjects=catalog.Schemas.SelectMany(schema=>schema.Views.Select(view=>(schema.Name,view.Name))
                    .Concat(schema.Routines.Select(routine=>(schema.Name,routine.Name)))).ToArray();
                var publishedObjects=published.Views.Select(static item=>(item.Schema,item.Name))
                    .Concat(published.Routines.Select(static item=>(item.Schema,item.Name)));
                var differences=plan.Issues.Select(issue=>$"{issue.Schema}.{issue.Name} {issue.Code} {issue.Difference}")
                    .Concat(publishedObjects.Except(objects).Select(item=>$"{item.Schema}.{item.Name} のビューまたはルーチンが書き出し計画にありません。"))
                    .ToList();
                CompareCount(expectedTables,tables,"表",differences);
                CompareCount(expectedObjects,objects,"ビュー・ルーチン",differences);
                Assert.True(differences.Count==0,string.Join(Environment.NewLine,differences));
                if(name=="TPC_C"){VerifyDeliveryEdit(catalog,generated);}
                output.WriteLine($"{name} の公開 C# から表 {tables.Count} 件とビュー・ルーチン {objects.Count} 件を書き出せます。");
            }catch(Exception error) when(error is not OperationCanceledException){
                throw new InvalidOperationException(stage+"で失敗しました。",error);
            }finally{context.Unload();}
        }

        static void VerifyDeliveryEdit(DatabaseCatalog original,GeneratedDatabase generated){
            const string districtText="地区 '";
            var expected=new SqlServerTransactionalProcedure.DeliverySettings(2,8,3,true,districtText,"受注 ","時刻 ");
            var declaration=Assert.Single(generated.Routines,item=>item.SourceSchemaName=="dbo"&&item.SourceName=="delivery");
            var edited=generated with{Files=generated.Files.Select(file=>file.RelativePath==declaration.SourceFile?file with{
                Content=EditBody(file.Content)
            }:file).ToArray()};
            var context=new AssemblyLoadContext("EditedDelivery",isCollectible:true);
            try{
                var assembly=TranslatedViewImport.Compile(context,edited);
                var type=assembly.GetType(edited.TypeFullName,true)!;
                var plan=SqlServerDatabaseExporter.Prepare(SeamlessCatalogReader.Read(type),new("",edited.DatabaseName),type);
                Assert.DoesNotContain(plan.Issues,item=>item.Schema=="dbo"&&item.Name=="delivery");
                var sql=Assert.Single(plan.Objects,item=>item.Definition.Schema=="dbo"&&item.Definition.Name=="delivery").Definition.Definition;
                var routine=Assert.Single(original.Schemas.Single(item=>item.Name=="dbo").Routines,item=>item.Name=="delivery");
                Assert.Equal(expected,SqlServerTransactionalProcedure.ReadDelivery(routine with{Definition=sql}));
                Assert.Contains("N'地区 ''" ,sql,StringComparison.Ordinal);
            }finally{context.Unload();}

            static string EditBody(string content){
                var root=Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(content).GetRoot();
                var method=Assert.Single(root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>(),
                    item=>item.Identifier.ValueText=="delivery");
                var body=method.Body!;
                var text=global::System.Text.RegularExpressions.Regex.Replace(body.ToString(),
                    @"for\s*\(\s*var\s+district\s*=\s*1\s*;\s*district\s*<=\s*10\s*;\s*district\s*\+\+\s*\)",
                    "for(var district=2;district<=8;district+=3)");
                text=text.Replace("Enumerable.Min(","Enumerable.Max(",StringComparison.Ordinal)
                    .Replace("\"D: \"","\"地区 '\"",StringComparison.Ordinal)
                    .Replace("\"O: \"","\"受注 \"",StringComparison.Ordinal)
                    .Replace("\"time \"","\"時刻 \"",StringComparison.Ordinal);
                Assert.NotEqual(body.ToString(),text);
                return content[..body.SpanStart]+text+content[body.Span.End..];
            }
        }

        static void CompareCount((string Schema,string Name)[] expected,IReadOnlySet<(string Schema,string Name)> planned,
            string kind,List<string> differences){
            if(expected.Length==planned.Count){return;}
            var unmatched=string.Join("、",expected.Except(planned).Select(item=>$"{item.Schema}.{item.Name}"));
            differences.Add($"{kind}の件数が一致しません。元は {expected.Length} 件、書き出し計画は {planned.Count} 件です。"+
                $" 元の名前で一致しない対象は {unmatched} です。");
        }
    }

    private async Task VerifyExportAsync(bool schemaOnly){
        var connectionString=Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")!;
        await using var master=new SqlConnection(new SqlConnectionStringBuilder(connectionString){InitialCatalog="master",Pooling=false}.ConnectionString);
        await master.OpenAsync();
        var targetDirectory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        var names=(Environment.GetEnvironmentVariable("SEAMLESS_EXPORT_DATABASES")??"Northwind,pubs").Split(',',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
        var root=Path.GetFullPath(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??Path.GetTempPath());
        var initialStore=Environment.GetEnvironmentVariable("SEAMLESS_EXPORT_INITIAL_STORE");
        if(initialStore is not null){
            if(schemaOnly||names.Length!=1||!Path.IsPathFullyQualified(initialStore)){
                throw new InvalidDataException("保存済みストアを使う場合は、データありの検証対象を1 DB に絞り、保存済みストアの絶対パスを指定してください。");
            }
            initialStore=Path.GetFullPath(initialStore);
            if(!string.Equals(Path.GetDirectoryName(initialStore),Path.TrimEndingDirectorySeparator(root),StringComparison.OrdinalIgnoreCase)
                ||!File.Exists(Path.Combine(initialStore,"store-v2","store.json"))
                ||(File.GetAttributes(initialStore)&FileAttributes.ReparsePoint)!=0){
                throw new InvalidDataException("検証用ルート直下のコピー済みストアを指定してください。");
            }
        }
        var report=new StringBuilder();
        var failures=new List<string>();
        var cacheSetting=Environment.GetEnvironmentVariable("SEAMLESS_EXPORT_TABLE_CACHE_MIB");
        var largeCacheSetting=Environment.GetEnvironmentVariable("SEAMLESS_EXPORT_LARGE_TABLE_CACHE_MIB");
        var cacheBytes=0L;
        var largeCacheBytes=0L;
        if(!schemaOnly&&cacheSetting is not null){
            if(!int.TryParse(cacheSetting,out var cacheMiB)||cacheMiB is <1 or >256||(cacheMiB&(cacheMiB-1))!=0){
                throw new InvalidDataException("SEAMLESS_EXPORT_TABLE_CACHE_MIB は 1～256 MiB の2の累乗で指定してください。");
            }
            cacheBytes=cacheMiB*(1L<<20);
            report.AppendLine($"SeamlessDB の表ごとの最小ログキャッシュ: {cacheMiB} MiB");
        }
        if(!schemaOnly&&largeCacheSetting is not null){
            if(!int.TryParse(largeCacheSetting,out var cacheMiB)||cacheMiB is <256 or >8192||(cacheMiB&(cacheMiB-1))!=0){
                throw new InvalidDataException("SEAMLESS_EXPORT_LARGE_TABLE_CACHE_MIB は 256～8192 MiB の2の累乗で指定してください。");
            }
            largeCacheBytes=cacheMiB*(1L<<20);
            report.AppendLine($"500万行以上の表の最小ログキャッシュ: {cacheMiB} MiB");
        }
        foreach(var name in names){
            var source=new SqlConnectionStringBuilder(connectionString){InitialCatalog=name,ApplicationIntent=ApplicationIntent.ReadOnly,
                ColumnEncryptionSetting=SqlConnectionColumnEncryptionSetting.Disabled}.ConnectionString;
            var sourceCatalog=await new SqlServerCatalogReader(source).ReadForTransferAsync();
            var generated=CSharpDatabaseGenerator.CombineImportedSource(
                CSharpDatabaseGenerator.Generate(sourceCatalog,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true}));
            var directory=initialStore??Path.Combine(root,"SqlServerExportRoundTrip",Guid.NewGuid().ToString("N"));
            var targetName="Seamless_Export_"+Guid.NewGuid().ToString("N");
            var exportStarted=false;
            string? restoreFile=null;
            var northwind=name.Equals("Northwind",StringComparison.OrdinalIgnoreCase);
            var useRestoreFile=northwind||name.Equals("pubs",StringComparison.OrdinalIgnoreCase);
            if((useRestoreFile||initialStore is not null)&&Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT") is not null){
                var evidenceDirectory=Path.Combine(root,targetName);
                Directory.CreateDirectory(evidenceDirectory);
                var definition=Assert.Single(generated.Files);
                await File.WriteAllTextAsync(Path.Combine(evidenceDirectory,name+".cs"),definition.Content);
                await File.WriteAllTextAsync(Path.Combine(evidenceDirectory,"owner.json"),global::System.Text.Json.JsonSerializer.Serialize(new{
                    Source=name,Target=targetName,DataDirectory=targetDirectory,CreatedUtc=DateTime.UtcNow
                }));
                if(!schemaOnly&&useRestoreFile){restoreFile=Path.Combine(evidenceDirectory,name+".sql");}
                output.WriteLine("公開 C# と検証用DBの記録 "+evidenceDirectory);
            }
            var context=new AssemblyLoadContext("SqlServerExportRoundTrip_"+name,isCollectible:true);
            try{
                var assembly=TranslatedViewImport.Compile(context,generated);
                var type=assembly.GetType(generated.TypeFullName,true)!;
                var tableStorage=new Dictionary<string,DatabaseTableStorageOptions>(StringComparer.Ordinal);
                var extraCacheBudget=0L;
                if(!schemaOnly){
                    var sizing=await SqlServerImportSizer.MeasureTablesAsync(source,generated.Tables);
                    foreach(var pair in sizing){
                        var cache=pair.Value.MaximumTableRows>=5_000_000?Math.Max(cacheBytes,largeCacheBytes):cacheBytes;
                        extraCacheBudget=checked(extraCacheBudget+cache);
                        tableStorage.Add(pair.Key,new(){IndexSize=pair.Value.IndexSize,PageSize=pair.Value.PageSize,SegmentSize=pair.Value.SegmentSize,
                            MemorySize=Math.Max(pair.Value.MemorySize,cache)});
                    }
                }
                var options=GeneratedDatabaseLoader.Options(directory,generated.Tables,tableStorage);
                if(extraCacheBudget>0){
                    // サイズ計測で予約した索引分に加え、試験で拡張した全ログの常駐分を確保する。
                    options=options with{ManagedMemoryLimitBytes=checked(options.ManagedMemoryLimitBytes+extraCacheBudget)};
                }
                if(initialStore is not null){
                    report.AppendLine("保存済みストアを再度開き、復元先の全行を原本と比較: "+initialStore);
                    Console.WriteLine("往復比較で再度開く保存済みストア: "+initialStore);
                }
                using var database=(DatabaseContainer)Activator.CreateInstance(type,[options])!;
                if(schemaOnly){
                    using var snapshot=database.BeginUnpublishedSnapshot();
                    snapshot.Complete();
                }else if(initialStore is null){
                    using var rows=new SqlServerImportSource(source,generated.Tables,consistentRead:true);
                    _=GeneratedDatabaseLoader.Load(database,generated.Tables,rows);
                }
                // 取り込んだ DB の定義を読み直し、別の名前の新しい DB へ書き出す。
                var seamless=SeamlessCatalogReader.Read(type);
                Assert.True(SqlServerColumnEncryptionReader.Matches(sourceCatalog.ImportedSqlColumnEncryption,seamless.Catalog.ImportedSqlColumnEncryption),
                    "Seamless の公開 DLL が元の列暗号化メタデータを保持していません。");
                Assert.Equal(FullTextJson(sourceCatalog.ImportedSqlFullText),FullTextJson(seamless.Catalog.ImportedSqlFullText));
                Assert.True(SecurityMatches(sourceCatalog,seamless.Catalog),"Seamless の DLL が元の DB 権限定義を保持していません。");
                Assert.DoesNotContain(seamless.Tables,static table=>table.Blocked);
                if(restoreFile is not null){
                    await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,seamless,restoreFile);
                    output.WriteLine("SeamlessDB の公開 C# と保存行から生成した単一 SQL ファイル "+restoreFile);
                }
                exportStarted=true;
                var result=restoreFile is null
                    ?await SqlServerDatabaseExporter.ExportAsync(database,seamless,new(connectionString,targetName){DataDirectory=targetDirectory})
                    :new SqlServerExportResult(targetName,new Dictionary<string,long>(),[],null);
                if(restoreFile is not null){
                    await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,connectionString,targetName,targetDirectory,restoreFile,sourceCatalog.DefaultCollation);
                }
                await global::Seamless.Tests.SqlServerTestStorage.VerifyFilesAsync(master,targetName,targetDirectory);
                var target=new SqlConnectionStringBuilder(connectionString){InitialCatalog=targetName,ColumnEncryptionSetting=SqlConnectionColumnEncryptionSetting.Disabled}.ConnectionString;
                var targetCatalog=await new SqlServerCatalogReader(target).ReadForTransferAsync();
                if(targetCatalog.ImportedSqlDatabaseSecurity is{} security&&
                    (security.Principals.Length!=0||security.Memberships.Length!=0||security.Permissions.Any(permission=>permission.Principal!="public"))){
                    failures.Add($"{name}: 書き出し先に元の利用者・ロール・個別の権限が残っています");
                }
                if(!string.Equals(sourceCatalog.DefaultCollation,targetCatalog.DefaultCollation,StringComparison.OrdinalIgnoreCase)){
                    failures.Add($"{name}: DB の既定の照合順序が違う (元 {sourceCatalog.DefaultCollation} / 書き出し先 {targetCatalog.DefaultCollation})");
                }
                if(sourceCatalog.ImportedSqlMemoryOptions!=targetCatalog.ImportedSqlMemoryOptions){
                    failures.Add($"{name}: メモリ最適化ファイルグループまたは分離設定が違う");
                }
                if(!SqlServerColumnEncryptionReader.Matches(sourceCatalog.ImportedSqlColumnEncryption,targetCatalog.ImportedSqlColumnEncryption)){
                    failures.Add($"{name}: 列暗号化の設定または鍵メタデータが違う");
                }
                var scanFullText=result.Issues.Any(static issue=>issue.Code=="FULLTEXT_SCAN");
                if(scanFullText){
                    Assert.Null(targetCatalog.ImportedSqlFullText);
                }else{
                    CompareFullText(name,sourceCatalog.ImportedSqlFullText,targetCatalog.ImportedSqlFullText,result.Issues,failures);
                }
                await using var sourceConnection=new SqlConnection(source);
                await using var targetConnection=new SqlConnection(target);
                foreach(var connection in new[]{sourceConnection,targetConnection}){
                    await connection.OpenAsync();
                    // プールから戻った接続の分離レベルを引き継ぐと、メモリ最適化テーブルの比較が失敗し得る。
                    await using var isolation=new SqlCommand("SET TRANSACTION ISOLATION LEVEL READ COMMITTED;",connection);
                    await isolation.ExecuteNonQueryAsync();
                }
                var deterministicComputed=schemaOnly?null:await ReadDeterministicComputedColumnsAsync(sourceConnection);
                var sourceAliases=SqlRowSet.Query(sourceConnection,AliasTypeQuery);
                var targetAliases=SqlRowSet.Query(targetConnection,AliasTypeQuery);
                if(!sourceAliases.SetEquals(targetAliases)){
                    foreach(var entry in sourceAliases.Except(targetAliases)){failures.Add($"{name}: 別名の型の定義または使用箇所が復元されていない {entry}");}
                    foreach(var entry in targetAliases.Except(sourceAliases)){failures.Add($"{name}: 書き出し先に余分な別名の型がある {entry}");}
                }
                var targetTableTypes=(targetCatalog.ImportedSqlAliases?.TableTypes??[]).ToDictionary(static type=>(type.Schema,type.Name));
                foreach(var tableType in sourceCatalog.ImportedSqlAliases?.TableTypes??[]){
                    if(tableType.UnsupportedReason is not null&&result.Issues.Any(issue=>issue.Code=="UNSUPPORTED_TABLE_TYPE"&&issue.Schema==tableType.Schema&&issue.Name==tableType.Name)){continue;}
                    if(!targetTableTypes.TryGetValue((tableType.Schema,tableType.Name),out var restoredType)||
                        SqlServerSchemaScript.RenderTableType(tableType)!=SqlServerSchemaScript.RenderTableType(restoredType)){
                        failures.Add($"{name}.{tableType.Schema}.{tableType.Name}: テーブル型の定義が復元されていない");
                    }
                }
                var targetSequences=(targetCatalog.ImportedSqlSequences??[]).ToDictionary(static sequence=>(sequence.Schema,sequence.Name));
                foreach(var sequence in sourceCatalog.ImportedSqlSequences??[]){
                    if(!targetSequences.TryGetValue((sequence.Schema,sequence.Name),out var restoredSequence)||sequence.Options!=restoredSequence.Options){
                        failures.Add($"{name}.{sequence.Schema}.{sequence.Name}: シーケンスの定義が復元されていない");
                        continue;
                    }
                    if(sequence.Position!=restoredSequence.Position){
                        failures.Add($"{name}.{sequence.Schema}.{sequence.Name}: シーケンスの採番位置が違う");
                    }
                }
                if(targetCatalog.ImportedSqlSecurityPolicies is{Length:>0}){failures.Add($"{name}: 書き出し先に行レベルセキュリティが残っています");}
                var restoredDatabaseTriggers=(targetCatalog.ImportedSqlDatabaseTriggers??[]).ToDictionary(static trigger=>trigger.Name,StringComparer.Ordinal);
                foreach(var trigger in sourceCatalog.ImportedSqlDatabaseTriggers??[]){
                    if(trigger.Definition is null&&result.Issues.Any(issue=>issue.Code=="DATABASE_TRIGGER_RESTORE"&&issue.Name==trigger.Name)){continue;}
                    if(!restoredDatabaseTriggers.Remove(trigger.Name,out var restoredTrigger)||
                        trigger with{Definition=null,Program=null}!=restoredTrigger with{Definition=null,Program=null}
                        ||trigger.Program is null||restoredTrigger.Program is null
                        ||JsonSerializer.Serialize(trigger.Program)!=JsonSerializer.Serialize(restoredTrigger.Program)){
                        failures.Add($"{name}.{trigger.Name}: データベース DDL トリガーの定義、作成時設定、または有効状態が違う");
                    }
                }
                foreach(var trigger in restoredDatabaseTriggers.Keys){failures.Add($"{name}.{trigger}: 書き出し先に余分なデータベース DDL トリガーがある");}
                var compared=0;
                long comparedRows=0;
                var verifier=new global::Database.Verification.RowBagVerifier();
                // XML スキーマコレクション(型付きの xml の列が従う形の決まり)が、名前も本文も同じであること。
                static string Collections(DatabaseCatalog catalog)=>string.Join(" | ",catalog.XmlSchemaCollections.Select(static item=>item.Schema+"."+item.Name+"="+item.Definition).Order(StringComparer.Ordinal));
                if(Collections(sourceCatalog)!=Collections(targetCatalog)){failures.Add($"{name}: XML スキーマコレクションが違う(元 {sourceCatalog.XmlSchemaCollections.Count} / 書き出し先 {targetCatalog.XmlSchemaCollections.Count})");}
                if(schemaOnly){
                    var extraTables=targetCatalog.Schemas.SelectMany(schema=>schema.Tables.Select(table=>(Schema:schema.Name,Table:table.Name)))
                        .Except(sourceCatalog.Schemas.SelectMany(schema=>schema.Tables.Select(table=>(Schema:schema.Name,Table:table.Name))));
                    foreach(var (schema,table) in extraTables){failures.Add($"{name}.{schema}.{table}: 書き出し先に余分な表がある");}
                }
                foreach(var schema in sourceCatalog.Schemas){
                    var targetSchema=targetCatalog.Schemas.SingleOrDefault(item=>item.Name==schema.Name);
                    var publishedSchema=seamless.Catalog.Schemas.SingleOrDefault(item=>item.Name==schema.Name);
                    foreach(var table in schema.Tables){
                        var other=targetSchema?.Tables.SingleOrDefault(item=>item.Name==table.Name);
                        if(other is null){failures.Add($"{name}.{schema.Name}.{table.Name}: 書き出し先に表が無い");continue;}
                        var published=publishedSchema?.Tables.SingleOrDefault(item=>item.Name==table.Name);
                        failures.AddRange(CompareTable(name+"."+schema.Name,table,other,published is null?null:(schema.Name,published)));
                        if(table.TemporalPeriod!=other.TemporalPeriod&&!result.Issues.Any(issue=>issue.Schema==schema.Name&&issue.Name==table.Name&&issue.Code=="TEMPORAL_RESTORE")){
                            failures.Add($"{name}.{schema.Name}.{table.Name}: 期間列または履歴表の定義が復元されていない");
                        }
                        if(MemorySettings(table.MemoryOptimized)!=MemorySettings(other.MemoryOptimized)){
                            failures.Add($"{name}.{schema.Name}.{table.Name}: メモリ最適化の永続化設定または索引が違う");
                        }
                        var restoredIndexes=(other.AdditionalIndexes??[]).ToDictionary(static index=>index.Name,StringComparer.Ordinal);
                        foreach(var index in table.AdditionalIndexes??[]){
                            if(index.Definition is null&&result.Issues.Any(issue=>issue.Code=="INDEX_RESTORE"&&issue.Schema==schema.Name&&issue.Name==table.Name&&issue.Column==index.Name)){continue;}
                            if(!restoredIndexes.TryGetValue(index.Name,out var restoredIndex)||
                                JsonSerializer.Serialize(restoredIndex.Definition)!=JsonSerializer.Serialize(index.Definition)){
                                failures.Add($"{name}.{schema.Name}.{table.Name}.{index.Name}: SQL Server の索引定義が違う");
                            }
                        }
                        compared++;
                        if(schemaOnly){
                            var tableName=schema.Name+"."+table.Name;
                            if(!result.Rows.TryGetValue(tableName,out var rows)||rows!=0){
                                failures.Add($"{name}.{tableName}: DDL の往復で空の表を確認できなかった");
                            }
                            continue;
                        }
                        var skipped=table.Columns.Where(static column=>column.Type.SqlTypeName is "timestamp" or "rowversion").Select(static column=>column.Name).ToHashSet(StringComparer.Ordinal);
                        if(skipped.Count>0){report.AppendLine($"  値比較の除外 {schema.Name}.{table.Name}: {Set(skipped)} (rowversion は復元先で再採番)");}
                        foreach(var column in table.Columns){
                            if(column.ComputedDefinition is null||deterministicComputed!.Contains((schema.Name,table.Name,column.Name))){continue;}
                            skipped.Add(column.Name);
                            report.AppendLine($"  値比較の除外 {schema.Name}.{table.Name}.{column.Name}: SQL Server のメタデータで計算結果の決定性を確認できない");
                        }
                        var (sql,ordered)=TableComparisonQuery(schema.Name,table,skipped);
                        var sourceRows=ReadRows(sourceConnection,sql);
                        var targetRows=ReadRows(targetConnection,sql);
                        var comparison=ordered
                            ?await verifier.CompareOrderedAsync(sourceRows,targetRows,maximumRowBytes:2L<<20)
                            :await verifier.CompareAsync(sourceRows,targetRows,directory,memoryBytes:16L<<20,temporaryBytes:4L<<30);
                        comparedRows+=comparison.ActualRows;
                        if(!comparison.Equal){failures.Add($"{name}.{schema.Name}.{table.Name}: {comparison.Reason} (元 {comparison.ExpectedRows} / 書き出し先 {comparison.ActualRows})");}
                    }
                    foreach(var view in schema.Views){
                        var sql=$"SELECT * FROM {SqlServerSchemaScript.Quote(schema.Name)}.{SqlServerSchemaScript.Quote(view.Name)}";
                        if(result.Issues.Any(issue=>issue.Schema==schema.Name&&issue.Name==view.Name)){continue;}
                        var restored=targetSchema?.Views.SingleOrDefault(item=>item.Name==view.Name);
                        if(restored is null){failures.Add($"{name}.{schema.Name}.{view.Name}: 書き出し先にビューが無い");continue;}
                        var expectedColumns=view.Columns.Select(ColumnShape).ToArray();
                        var actualColumns=restored.Columns.Select(ColumnShape).ToArray();
                        if(!expectedColumns.SequenceEqual(actualColumns,StringComparer.Ordinal)){
                            failures.Add($"{name}.{schema.Name}.{view.Name}: ビューの結果列の型が違う (元 {string.Join(", ",expectedColumns.Except(actualColumns))} / 復元先 {string.Join(", ",actualColumns.Except(expectedColumns))})");
                        }
                        if(schemaOnly){continue;}
                        var comparison=await verifier.CompareAsync(ReadRows(sourceConnection,sql),ReadRows(targetConnection,sql),directory,memoryBytes:16L<<20,temporaryBytes:4L<<30);
                        if(!comparison.Equal){failures.Add($"{name}.{schema.Name}.{view.Name}: ビューの結果が違う ({comparison.Reason})");}
                    }
                }
                var sourceTableParameters=await ReadTableValuedParametersAsync(sourceConnection);
                var targetTableParameters=await ReadTableValuedParametersAsync(targetConnection);
                var routines=CompareRoutines(sourceCatalog,targetCatalog,sourceTableParameters,targetTableParameters,result.Issues,failures,report);
                if(name.Equals("AdventureWorksDW2016",StringComparison.OrdinalIgnoreCase)){
                    foreach(var sql in AdventureWorksDwScalarCalls){
                        var comparison=await verifier.CompareOrderedAsync(ReadRows(sourceConnection,sql),ReadRows(targetConnection,sql),maximumRowBytes:2L<<20);
                        if(!comparison.Equal){failures.Add($"{name}: {sql} の結果が違う ({comparison.Reason})");}
                    }
                    var originalError=await Assert.ThrowsAsync<SqlException>(async()=>{
                        await using var command=new SqlCommand("SELECT dbo.udfBuildISO8601Date(2023,2,29);",sourceConnection);
                        await command.ExecuteScalarAsync();
                    });
                    var restoredError=await Assert.ThrowsAsync<SqlException>(async()=>{
                        await using var command=new SqlCommand("SELECT dbo.udfBuildISO8601Date(2023,2,29);",targetConnection);
                        await command.ExecuteScalarAsync();
                    });
                    Assert.Equal(originalError.Number,restoredError.Number);
                    report.AppendLine("  スカラー関数3件について、NULL、分岐、うるう日と不正日付の結果を照合");
                }
                if(!schemaOnly){
                    var calls=name.Equals("Northwind",StringComparison.OrdinalIgnoreCase)?NorthwindCalls:
                        name.Equals("pubs",StringComparison.OrdinalIgnoreCase)?PubsCalls:[];
                    foreach(var (sql,ordered) in calls){
                        var comparison=ordered
                            ?await verifier.CompareOrderedAsync(ReadRows(sourceConnection,sql),ReadRows(targetConnection,sql),maximumRowBytes:2L<<20)
                            :await verifier.CompareAsync(ReadRows(sourceConnection,sql),ReadRows(targetConnection,sql),directory,memoryBytes:16L<<20,temporaryBytes:4L<<30);
                        if(!comparison.Equal){failures.Add($"{name}: {sql} の結果が違う ({comparison.Reason})");}
                    }
                    if(AdventureWorksFullTextDatabases.Contains(name,StringComparer.OrdinalIgnoreCase)){
                        if(scanFullText){
                            var keys=new List<int>();
                            await using var command=new SqlCommand("SELECT JobCandidateID,CONVERT(nvarchar(max),Resume) FROM HumanResources.JobCandidate ORDER BY JobCandidateID;",sourceConnection);
                            await using(var rows=await command.ExecuteReaderAsync()){
                                while(await rows.ReadAsync()){
                                    if(await rows.IsDBNullAsync(1)){continue;}
                                    var document=global::System.Xml.Linq.XDocument.Parse(rows.GetString(1));
                                    if(document.DescendantNodes().OfType<global::System.Xml.Linq.XText>()
                                        .Any(static text=>text.Value.Contains("manager",StringComparison.OrdinalIgnoreCase))){
                                        keys.Add(rows.GetInt32(0));
                                    }
                                }
                            }
                            Assert.NotEmpty(keys);
                            await VerifyAdventureWorksResumeScanAsync(targetConnection,keys.ToArray());
                            report.AppendLine("  全行走査で履歴書検索4分岐を実行し、原本の XML 本文から比較した一致キーを照合");
                        }else{
                            await VerifyAdventureWorksFullTextAsync(sourceConnection,targetConnection);
                            report.AppendLine("  3つの全文索引と履歴書検索4分岐を実行し、一致キーと検索順位列を照合");
                        }
                    }
                }
                if(!schemaOnly&&name.Equals("Northwind",StringComparison.OrdinalIgnoreCase)){
                    await VerifyNorthwindConstraintsAsync(targetConnection);
                    var restoredTables=targetCatalog.Schemas.SelectMany(static schema=>schema.Tables).ToArray();
                    Assert.Equal(13,compared);
                    Assert.Equal(3308,comparedRows);
                    Assert.Equal(13,restoredTables.Length);
                    Assert.Equal(88,restoredTables.Sum(static table=>table.Columns.Count));
                    Assert.Equal(13,restoredTables.Count(static table=>table.PrimaryKey is not null));
                    Assert.Equal(13,restoredTables.Sum(static table=>table.ForeignKeys.Count));
                    Assert.Equal(8,restoredTables.Sum(static table=>table.CheckConstraints.Count));
                    Assert.Equal(9,restoredTables.Sum(static table=>table.Columns.Count(static column=>column.DefaultDefinition is not null)));
                    Assert.Equal(26,restoredTables.Sum(static table=>table.SecondaryIndexes?.Count??0));
                    Assert.Equal(16,targetCatalog.Schemas.Sum(static schema=>schema.Views.Count));
                    Assert.Equal(7,routines);
                    report.AppendLine("  88列、主キー13件、外部キー13件、CHECK 8件、DEFAULT 9件、副索引26件を照合");
                    report.AppendLine("  16ビューの全結果、7手続きの8実行例、CHECK 拒否と DEFAULT 補完を照合");
                }
                if(!schemaOnly&&name.Equals("pubs",StringComparison.OrdinalIgnoreCase)){
                    await VerifyPubsTriggerAsync(targetConnection);
                    report.AppendLine("  3手続きの4実行例と、従業員トリガーの受理・拒否・ロールバックを照合");
                }
                if(!schemaOnly&&name.Equals("TPC_C",StringComparison.OrdinalIgnoreCase)){
                    await VerifyTpcOrderStatusAsync(sourceConnection,targetConnection);
                    report.AppendLine("  注文状況を顧客 ID・姓・該当なしの3入力で実行し、すべての結果セットを照合");
                }
                report.Append($"{name} → {targetName}: 表 {compared}、行 {comparedRows}、手続き・関数 {routines}、作れなかったオブジェクト {result.Issues.Count(issue=>issue.Code!="FULLTEXT_SCAN")}\n");
                foreach(var issue in result.Issues){report.Append($"  {issue.Schema}.{issue.Name} [{issue.Code}] {issue.Difference}\n");}
                foreach(var issue in seamless.Issues){report.Append($"  読み直しの差: {issue.Schema}.{issue.Name} [{issue.Code}]\n");}
            }finally{
                context.Unload();
                try{
                    if(exportStarted){
                        await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,targetName,targetDirectory);
                    }
                }finally{
                    if(initialStore is null){
                        var ownedParent=Path.Combine(root,"SqlServerExportRoundTrip");
                        if(!string.Equals(Path.GetDirectoryName(Path.GetFullPath(directory)),ownedParent,StringComparison.OrdinalIgnoreCase)){
                            throw new InvalidOperationException("検証用ストアの保存先と一致しないため、削除しません。");
                        }
                        if(Directory.Exists(directory)){Directory.Delete(directory,true);}
                    }
                }
            }
        }
        foreach(var failure in failures){report.Append("違い: ").Append(failure).Append('\n');}
        output.WriteLine(report.ToString());
        var reportFile=schemaOnly?"sqlserver-schema-export-report.txt":"sqlserver-export-report.txt";
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory,reportFile),report.ToString());
        Assert.True(failures.Count==0,report.ToString());
    }

    private static async Task VerifyNorthwindConstraintsAsync(SqlConnection target){
        await using var transaction=(SqlTransaction)await target.BeginTransactionAsync();
        try{
            const string insert="""
                INSERT dbo.Products(ProductName)
                OUTPUT inserted.UnitPrice,inserted.UnitsInStock,inserted.UnitsOnOrder,inserted.ReorderLevel,inserted.Discontinued
                VALUES (N'Seamless default verification');
                """;
            await using(var command=new SqlCommand(insert,target,transaction))
            await using(var row=await command.ExecuteReaderAsync()){
                Assert.True(await row.ReadAsync());
                Assert.Equal(0m,row.GetDecimal(0));
                for(var index=1;index<=3;index++){Assert.Equal((short)0,row.GetInt16(index));}
                Assert.False(row.GetBoolean(4));
            }
            await using var rejected=new SqlCommand("UPDATE TOP(1) dbo.Products SET UnitsInStock=-1;",target,transaction);
            var error=await Assert.ThrowsAsync<SqlException>(async()=>{await rejected.ExecuteNonQueryAsync();});
            Assert.Equal(547,error.Number);
        }finally{await transaction.RollbackAsync();}
    }

    private static string FullTextJson(object? value)=>global::System.Text.Json.JsonSerializer.Serialize(value);
    private static bool SecurityMatches(DatabaseCatalog source,DatabaseCatalog target)=>
        global::System.Text.Json.JsonSerializer.Serialize(source.ImportedSqlDatabaseSecurity)
        ==global::System.Text.Json.JsonSerializer.Serialize(target.ImportedSqlDatabaseSecurity);

    private static void CompareFullText(string database,SqlFullTextCatalog? source,SqlFullTextCatalog? target,
        IReadOnlyList<CompatibilityIssue> issues,List<string> failures){
        if(target is not null&&source?.DefaultIndexVersion!=target.DefaultIndexVersion){
            failures.Add($"{database}: 新規全文索引の既定版が違う");
        }
        var remainingCatalogs=(target?.Catalogs??[]).ToDictionary(static catalog=>catalog.Name,StringComparer.Ordinal);
        foreach(var catalog in source?.Catalogs??[]){
            if(remainingCatalogs.Remove(catalog.Name,out var restored)){
                if(restored!=catalog){failures.Add($"{database}.{catalog.Name}: 全文カタログの定義が違う");}
            }else if(!issues.Any(issue=>issue.Code=="FULLTEXT_RESTORE"&&issue.Schema.Length==0&&issue.Name==catalog.Name)){
                failures.Add($"{database}.{catalog.Name}: 全文カタログが書き出されていない");
            }
        }
        foreach(var catalog in remainingCatalogs.Keys){failures.Add($"{database}.{catalog}: 余分な全文カタログがある");}
        var remainingIndexes=(target?.Indexes??[]).ToDictionary(static index=>(index.Schema,index.Table));
        foreach(var index in source?.Indexes??[]){
            var qualified=$"{database}.{index.Schema}.{index.Table}";
            if(remainingIndexes.Remove((index.Schema,index.Table),out var restored)){
                if(FullTextJson(restored)!=FullTextJson(index)){failures.Add($"{qualified}: 全文索引の定義が違う");}
            }else if(!issues.Any(issue=>issue.Code=="FULLTEXT_RESTORE"&&issue.Schema==index.Schema&&issue.Name==index.Table)){
                failures.Add($"{qualified}: 全文索引が書き出されていない");
            }
        }
        foreach(var (schema,table) in remainingIndexes.Keys){failures.Add($"{database}.{schema}.{table}: 余分な全文索引がある");}
    }

    private static int CompareRoutines(DatabaseCatalog source,DatabaseCatalog target,
        ILookup<(string Schema,string Routine),(int Ordinal,string TypeSchema,string TypeName,bool ReadOnly)> sourceTableParameters,
        ILookup<(string Schema,string Routine),(int Ordinal,string TypeSchema,string TypeName,bool ReadOnly)> targetTableParameters,
        IReadOnlyList<CompatibilityIssue> issues,List<string> failures,StringBuilder report){
        var actual=target.Schemas.SelectMany(static schema=>schema.Routines).ToDictionary(static routine=>(routine.SchemaName,routine.Name,routine.Kind));
        var count=0;
        foreach(var routine in source.Schemas.SelectMany(static schema=>schema.Routines)){
            var name=$"{source.Name}.{routine.SchemaName}.{routine.Name}";
            if(routine.Definition is null){report.AppendLine($"  除外 {name}: SQL Server から元の定義を取得できない");continue;}
            if(!actual.TryGetValue((routine.SchemaName,routine.Name,routine.Kind),out var restored)){
                if(!issues.Any(issue=>issue.Schema==routine.SchemaName&&issue.Name==routine.Name)){failures.Add($"{name}: 手続き・関数が見つからない");}
                continue;
            }
            if(!routine.Parameters.Select(ParameterShape).SequenceEqual(restored.Parameters.Select(ParameterShape),StringComparer.Ordinal)
                ||!sourceTableParameters[(routine.SchemaName,routine.Name)].SequenceEqual(targetTableParameters[(routine.SchemaName,routine.Name)])
                ||!routine.ResultColumns.Select(ColumnShape).SequenceEqual(restored.ResultColumns.Select(ColumnShape),StringComparer.Ordinal)
                ||routine.ReturnType!=restored.ReturnType){
                failures.Add($"{name}: 手続き・関数の引数または結果列の型が違う");
            }
            else{count++;}
        }
        return count;
    }

    private static readonly string[] AdventureWorksFullTextDatabases=[
        "AdventureWorks2016","AdventureWorks2017","AdventureWorks2019","AdventureWorks2022","AdventureWorks2025","AdventureWorks2016_EXT"
    ];

    private static async Task VerifyAdventureWorksResumeScanAsync(SqlConnection connection,int[] expected){
        foreach(var (term,inflectional,thesaurus,match) in new[]{
            ("manager",false,false,true),("manager",true,false,true),("manager",false,true,true),("manager",true,true,true),
            ("xyzqvseamlessmissing",false,false,false),("",false,false,false),(null,false,false,false)
        }){
            await using var command=new SqlCommand("dbo.uspSearchCandidateResumes",connection){CommandType=CommandType.StoredProcedure};
            command.Parameters.Add("@searchString",SqlDbType.NVarChar,1000).Value=(object?)term??DBNull.Value;
            command.Parameters.Add("@useInflectional",SqlDbType.Bit).Value=inflectional;
            command.Parameters.Add("@useThesaurus",SqlDbType.Bit).Value=thesaurus;
            command.Parameters.Add("@language",SqlDbType.Int).Value=1033;
            await using var rows=await command.ExecuteReaderAsync();
            Assert.Equal("JobCandidateID",rows.GetName(0));
            Assert.Equal("RANK",rows.GetName(1),ignoreCase:true);
            var actual=new List<int>();
            while(await rows.ReadAsync()){
                actual.Add(rows.GetInt32(0));
                Assert.Equal(1000,rows.GetInt32(1));
            }
            Assert.False(await rows.NextResultAsync());
            Assert.Equal(match?expected:[],actual.Order().ToArray());
        }
    }

    private static async Task VerifyAdventureWorksFullTextAsync(SqlConnection source,SqlConnection target){
        await WaitForAdventureWorksFullTextAsync(source);
        await WaitForAdventureWorksFullTextAsync(target);
        foreach(var (sql,expectsMatches) in new[]{
            ("SELECT ProductReviewID FROM Production.ProductReview WHERE CONTAINS(Comments,N'socks',LANGUAGE 1033);",true),
            ("SELECT DocumentNode.ToString() FROM Production.Document WHERE CONTAINS(DocumentSummary,N'pedals',LANGUAGE 1033);",true),
            ("EXEC dbo.uspSearchCandidateResumes @searchString=N'manager',@language=1033;",true),
            ("EXEC dbo.uspSearchCandidateResumes @searchString=N'manager',@useInflectional=1,@language=1033;",true),
            ("EXEC dbo.uspSearchCandidateResumes @searchString=N'manager',@useThesaurus=1,@language=1033;",true),
            ("EXEC dbo.uspSearchCandidateResumes @searchString=N'manager',@useInflectional=1,@useThesaurus=1,@language=1033;",true),
            ("EXEC dbo.uspSearchCandidateResumes @searchString=N'xyzqvseamlessmissing',@language=1033;",false)
        }){
            var hasRank=sql.StartsWith("EXEC",StringComparison.Ordinal);
            var expected=await ReadKeysAsync(source,sql,hasRank);
            var actual=await ReadKeysAsync(target,sql,hasRank);
            Assert.True(expectsMatches==(expected.Length!=0),$"{source.Database}: 代表検索の原本が期待した件数を返しません。 {sql}");
            Assert.True(expected.SequenceEqual(actual,StringComparer.Ordinal),
                $"{source.Database}: 全文検索の一致キーが異なります。 {sql} (元 {expected.Length} / 復元先 {actual.Length})");
        }

        static async Task<string[]> ReadKeysAsync(SqlConnection connection,string sql,bool hasRank){
            await using var command=new SqlCommand(sql,connection);
            await using var reader=await command.ExecuteReaderAsync();
            Assert.Equal(hasRank?2:1,reader.FieldCount);
            if(hasRank){
                Assert.Equal("JobCandidateID",reader.GetName(0));
                Assert.Equal("RANK",reader.GetName(1),ignoreCase:true);
                Assert.Equal(typeof(int),reader.GetFieldType(0));
                Assert.Equal(typeof(int),reader.GetFieldType(1));
            }
            var keys=new List<string>();
            while(await reader.ReadAsync()){
                // RANK の数値は索引の統計によって変わるため、一致キーを比較し、順位は型と SQL Server の値域を確認する。
                if(hasRank){Assert.InRange(reader.GetInt32(1),0,1000);}
                keys.Add(Convert.ToString(reader.GetValue(0),CultureInfo.InvariantCulture)!);
            }
            Assert.False(await reader.NextResultAsync());
            return keys.Order(StringComparer.Ordinal).ToArray();
        }
    }

    private static async Task WaitForAdventureWorksFullTextAsync(SqlConnection connection){
        const string sql="""
            SELECT COUNT(*)
            FROM sys.fulltext_indexes
            WHERE object_id IN (OBJECT_ID(N'HumanResources.JobCandidate'),OBJECT_ID(N'Production.ProductReview'),OBJECT_ID(N'Production.Document'))
              AND is_enabled=1 AND has_crawl_completed=1
              AND CONVERT(int,OBJECTPROPERTYEX(object_id,'TableFulltextPopulateStatus'))=0;
            """;
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var command=new SqlCommand(sql,connection);
        try{
            while(await command.ExecuteScalarAsync(deadline.Token) is not 3){
                await Task.Delay(TimeSpan.FromSeconds(1),deadline.Token);
            }
        }catch(OperationCanceledException error) when(deadline.IsCancellationRequested){
            throw new TimeoutException($"{connection.Database}: 3件の全文索引の作成完了を確認できません。",error);
        }
    }

    private static readonly (string Sql,bool Ordered)[] NorthwindCalls=[
        ("EXEC dbo.CustOrderHist N'ALFKI';",false),
        ("EXEC dbo.CustOrdersDetail 10248;",false),
        ("EXEC dbo.CustOrdersOrders N'ALFKI';",true),
        ("EXEC dbo.[Employee Sales by Country] '19980101','19980201';",false),
        ("EXEC dbo.[Sales by Year] '19980101','19980201';",false),
        ("EXEC dbo.SalesByCategory N'Beverages';",true),
        ("EXEC dbo.SalesByCategory N'Beverages','1995';",true),
        ("EXEC dbo.[Ten Most Expensive Products];",true)
    ];
    private static readonly (string Sql,bool Ordered)[] PubsCalls=[
        ("EXEC dbo.reptq1;",true),
        ("EXEC dbo.reptq2;",false),
        ("EXEC dbo.reptq3 0.00,50.00,'business';",false),
        ("EXEC dbo.reptq3 10000.00,20000.00,'business';",false)
    ];
    private static readonly string[] AdventureWorksDwScalarCalls=[
        "SELECT dbo.udfTwoDigitZeroFill(0),dbo.udfTwoDigitZeroFill(9),dbo.udfTwoDigitZeroFill(10),dbo.udfTwoDigitZeroFill(99),dbo.udfTwoDigitZeroFill(NULL);",
        "SELECT dbo.udfMinimumDate('20240229','20240301'),dbo.udfMinimumDate('20240301','20240229'),dbo.udfMinimumDate(NULL,'20240301'),dbo.udfMinimumDate('20240301',NULL);",
        "SELECT dbo.udfBuildISO8601Date(2024,2,29),dbo.udfBuildISO8601Date(2024,12,9),dbo.udfBuildISO8601Date(2024,NULL,9);",
    ];

    private static async Task VerifyTpcOrderStatusAsync(SqlConnection source,SqlConnection target){
        await using var pick=new SqlCommand("""
            SELECT TOP (1) c.c_w_id,c.c_d_id,c.c_id,c.c_last
            FROM dbo.customer AS c
            WHERE EXISTS (SELECT 1 FROM dbo.orders AS o WHERE o.o_w_id=c.c_w_id AND o.o_d_id=c.c_d_id AND o.o_c_id=c.c_id)
            ORDER BY c.c_w_id,c.c_d_id,c.c_id;
            """,source);
        int warehouse,district,customer;
        string last;
        await using(var row=await pick.ExecuteReaderAsync()){
            Assert.True(await row.ReadAsync());
            warehouse=row.GetInt32(0);
            district=row.GetByte(1);
            customer=row.GetInt32(2);
            last=row.GetString(3);
        }
        foreach(var (id,byName) in new[]{(customer,0),(customer,1),(int.MinValue,0)}){
            Assert.Equal(await Snapshot(source,id,byName),await Snapshot(target,id,byName));
        }

        async Task<string[]> Snapshot(SqlConnection connection,int id,int byName){
            await using var command=new SqlCommand("dbo.ostat",connection){CommandType=CommandType.StoredProcedure};
            command.Parameters.Add("@os_w_id",SqlDbType.Int).Value=warehouse;
            command.Parameters.Add("@os_d_id",SqlDbType.Int).Value=district;
            command.Parameters.Add("@os_c_id",SqlDbType.Int).Value=id;
            command.Parameters.Add("@byname",SqlDbType.Int).Value=byName;
            command.Parameters.Add("@os_c_last",SqlDbType.Char,20).Value=last;
            await using var reader=await command.ExecuteReaderAsync();
            var sets=new List<string>();
            do{
                var columns=Enumerable.Range(0,reader.FieldCount).Select(index=>(Name:reader.GetName(index),Type:reader.GetDataTypeName(index)))
                    .Select(static column=>new{column.Name,column.Type}).ToArray();
                var rows=new List<string>();
                while(await reader.ReadAsync()){
                    var values=new object[reader.FieldCount];
                    _=reader.GetValues(values);
                    rows.Add(JsonSerializer.Serialize(values));
                }
                // この手続きの結果 SELECT には ORDER BY が付かない。
                rows.Sort(StringComparer.Ordinal);
                sets.Add(JsonSerializer.Serialize(new{columns,rows}));
            }while(await reader.NextResultAsync());
            return sets.ToArray();
        }
    }

    private static async Task VerifyPubsTriggerAsync(SqlConnection target){
        await using var pick=new SqlCommand("SELECT TOP (1) emp_id FROM dbo.employee ORDER BY emp_id;",target);
        var employee=Assert.IsType<string>(await pick.ExecuteScalarAsync());
        await ChangeLevel(1,10);
        await RejectLevel(1,11,"Job id 1 expects the default level of 10.");
        await CheckLevel(1,10);
        await ChangeLevel(2,200);
        await RejectLevel(2,199,"The level for job_id:2 should be between 200 and 250.");
        await CheckLevel(2,200);

        async Task ChangeLevel(short job,byte level){
            await using var command=new SqlCommand("UPDATE dbo.employee SET job_id=@job,job_lvl=@level WHERE emp_id=@employee;",target);
            command.Parameters.Add("@job",SqlDbType.SmallInt).Value=job;
            command.Parameters.Add("@level",SqlDbType.TinyInt).Value=level;
            command.Parameters.Add("@employee",SqlDbType.VarChar,employee.Length).Value=employee;
            await command.ExecuteNonQueryAsync();
        }
        async Task RejectLevel(short job,byte level,string message){
            var error=await Assert.ThrowsAsync<SqlException>(()=>ChangeLevel(job,level));
            Assert.Contains(error.Errors.Cast<SqlError>(),item=>item.Number==50000&&item.Message==message);
        }
        async Task CheckLevel(short job,byte level){
            await using var command=new SqlCommand("SELECT job_id,job_lvl FROM dbo.employee WHERE emp_id=@employee;",target);
            command.Parameters.Add("@employee",SqlDbType.VarChar,employee.Length).Value=employee;
            await using var reader=await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(job,reader.GetInt16(0));
            Assert.Equal(level,reader.GetByte(1));
        }
    }
    private static string ColumnShape(ColumnCatalog column)=>$"{column.Name}|{SqlServerSchemaScript.TypeText(column.Type)}|{column.Type.IsNullable}|{column.Type.Collation}";
    private static string ParameterShape(ParameterCatalog parameter){
        var type=parameter.IsTableValued?"table":SqlServerSchemaScript.TypeText(parameter.Type);
        return $"{parameter.Ordinal}|{parameter.Name}|{type}|{parameter.IsOutput}|{parameter.IsTableValued}";
    }
    private static string? NormalizeSql(string? definition)=>definition?.ReplaceLineEndings("\n").Trim();

    private static async Task<ILookup<(string Schema,string Routine),(int Ordinal,string TypeSchema,string TypeName,bool ReadOnly)>>
        ReadTableValuedParametersAsync(SqlConnection connection){
        const string sql="""
            SELECT SCHEMA_NAME(r.schema_id),r.name,p.parameter_id,SCHEMA_NAME(t.schema_id),t.name,p.is_readonly
            FROM sys.parameters AS p
            JOIN sys.objects AS r ON r.object_id=p.object_id
            JOIN sys.table_types AS t ON t.user_type_id=p.user_type_id
            WHERE r.is_ms_shipped=0
            ORDER BY r.schema_id,r.name,p.parameter_id;
            """;
        var parameters=new List<((string Schema,string Routine) Name,(int Ordinal,string TypeSchema,string TypeName,bool ReadOnly) Type)>();
        await using var command=new SqlCommand(sql,connection);
        await using var rows=await command.ExecuteReaderAsync();
        while(await rows.ReadAsync()){
            parameters.Add(((rows.GetString(0),rows.GetString(1)),(rows.GetInt32(2),rows.GetString(3),rows.GetString(4),rows.GetBoolean(5))));
        }
        return parameters.ToLookup(static parameter=>parameter.Name,static parameter=>parameter.Type);
    }

    private static async Task<IReadOnlySet<(string Schema,string Table,string Column)>> ReadDeterministicComputedColumnsAsync(SqlConnection connection){
        const string sql="""
            SELECT s.name,t.name,c.name
            FROM sys.computed_columns AS c
            JOIN sys.tables AS t ON t.object_id=c.object_id
            JOIN sys.schemas AS s ON s.schema_id=t.schema_id
            WHERE COLUMNPROPERTY(c.object_id,c.name,'IsDeterministic')=1;
            """;
        var columns=new global::System.Collections.Generic.HashSet<(string Schema,string Table,string Column)>();
        await using var command=new SqlCommand(sql,connection);
        await using var reader=await command.ExecuteReaderAsync();
        while(await reader.ReadAsync()){columns.Add((reader.GetString(0),reader.GetString(1),reader.GetString(2)));}
        return columns;
    }

    private static (string Sql,bool Ordered) TableComparisonQuery(string schema,TableCatalog table,IReadOnlySet<string> skipped){
        var columns=table.Columns.Where(column=>!skipped.Contains(column.Name)).ToArray();
        var projection=columns.Length==0?"CAST(1 AS bit)":string.Join(",",columns.Select(static column=>SqlServerSchemaScript.Quote(column.Name)));
        var sql=$"SELECT {projection} FROM {SqlServerSchemaScript.Quote(schema)}.{SqlServerSchemaScript.Quote(table.Name)}";
        if(columns.Length==0){return (sql,true);}
        if(table.PrimaryKey is{} primary&&primary.Columns.All(key=>!skipped.Contains(key.Name)
            &&columns.Single(column=>column.Name==key.Name).Type.ResultSqlTypeName is null)){
            var keys=primary.Columns.Select(static column=>SqlServerSchemaScript.Quote(column.Name)+(column.IsDescending?" DESC":" ASC"));
            return (sql+" ORDER BY "+string.Join(",",keys),true);
        }
        // 主キーが無い表も、投影した値が同じ行だけが同順位になる順序なら、重複を含めて逐次比較できる。
        const int maximumOrderBytes=8060;
        var order=new List<string>();
        var orderBytes=0;
        foreach(var column in columns){
            if(column.Type.ResultSqlTypeName is not null){return (sql,false);}
            var name=SqlServerSchemaScript.Quote(column.Name);
            switch(column.Type.SqlTypeName){
                case "bit" or "tinyint" or "smallint" or "int" or "bigint" or "decimal" or "numeric" or "money" or "smallmoney"
                    or "date" or "time" or "datetime" or "smalldatetime" or "datetime2" or "uniqueidentifier":
                    order.Add(name);
                    orderBytes+=32;
                    break;
                case "float" or "real" or "datetimeoffset":
                    order.Add($"CONVERT(varbinary(32),{name})");
                    orderBytes+=32;
                    break;
                case "char" or "varchar" or "nchar" or "nvarchar" or "binary" or "varbinary"
                    when column.Type.SourceMaximumLength is >0 and <=8000:
                    var length=column.Type.SourceMaximumLength.Value;
                    // 照合順序による文字の同一視や、バイナリー比較の埋め合わせを値比較へ持ち込まない。
                    order.Add($"CONVERT(varbinary({length}),{name})");
                    order.Add($"DATALENGTH({name})");
                    orderBytes+=length+4;
                    break;
                default:
                    return (sql,false);
            }
            if(orderBytes>maximumOrderBytes){return (sql,false);}
        }
        return (sql+" ORDER BY "+string.Join(",",order),true);
    }

    private static string? MemorySettings(SqlMemoryOptimizedTable? table)=>table is null?null:
        global::System.Text.Json.JsonSerializer.Serialize(table with{
            Indexes=table.Indexes.OrderBy(static index=>index.Name,StringComparer.Ordinal).ToArray()
        });

    private static async IAsyncEnumerable<object?[]> ReadRows(SqlConnection connection,string sql){
        await using var command=new SqlCommand(sql,connection){CommandTimeout=600};
        await using var reader=await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        var fields=Enumerable.Range(0,reader.FieldCount).Select(reader.GetDataTypeName).ToArray();
        while(await reader.ReadAsync()){
            var values=new object?[fields.Length];
            for(var index=0;index<values.Length;index++){
                if(await reader.IsDBNullAsync(index)){continue;}
                values[index]=fields[index] switch{
                    "decimal" or "numeric"=>reader.GetSqlDecimal(index),
                    var name when name.Contains('.')=>reader.GetSqlBytes(index).Value,
                    _=>reader.GetValue(index),
                };
            }
            yield return values;
        }
    }

    private const string AliasTypeQuery="""
        SELECT N'type',SCHEMA_NAME(t.schema_id),t.name,TYPE_NAME(t.system_type_id),t.max_length,t.precision,t.scale,t.is_nullable,NULL,NULL
        FROM sys.types t WHERE t.is_user_defined=1 AND t.is_assembly_type=0 AND t.is_table_type=0
        UNION ALL
        SELECT N'column',SCHEMA_NAME(o.schema_id),o.name,c.name,c.max_length,c.precision,c.scale,c.is_nullable,SCHEMA_NAME(t.schema_id),t.name
        FROM sys.columns c JOIN sys.tables o ON o.object_id=c.object_id JOIN sys.types t ON t.user_type_id=c.user_type_id
        WHERE o.is_ms_shipped=0 AND t.is_user_defined=1 AND t.is_assembly_type=0 AND t.is_table_type=0;
        """;

    // 列の型・NULL・照合順序・IDENTITY・既定値・計算列と、主キー・一意キー・外部キー・CHECK を比べる。
    private static IEnumerable<string> CompareTable(string schema,TableCatalog expected,TableCatalog actual,(string Schema,TableCatalog Table)? published=null){
        var name=schema+"."+expected.Name;
        var extra=actual.Columns.Select(static column=>column.Name).Except(expected.Columns.Select(static column=>column.Name),StringComparer.Ordinal).ToArray();
        if(extra.Length>0){yield return $"{name}: 書き出し先に余分な列がある ({Set(extra)})";}
        foreach(var column in expected.Columns){
            var other=actual.Columns.SingleOrDefault(item=>item.Name==column.Name);
            if(other is null){yield return $"{name}.{column.Name}: 列が無い";continue;}
            if(Describe(column)!=Describe(other)){yield return $"{name}.{column.Name}: 元 {Describe(column)} / 書き出し先 {Describe(other)}";}
        }
        if(expected.Columns.Count!=actual.Columns.Count){yield return $"{name}: 列の数が違う";}
        else if(!expected.Columns.OrderBy(static column=>column.Ordinal).Select(static column=>column.Name)
            .SequenceEqual(actual.Columns.OrderBy(static column=>column.Ordinal).Select(static column=>column.Name),StringComparer.Ordinal)){
            yield return $"{name}: 列の順序が違う";
        }
        if(Key(expected.PrimaryKey)!=Key(actual.PrimaryKey)){yield return $"{name}: 主キーが違う 元 {Key(expected.PrimaryKey)} / 書き出し先 {Key(actual.PrimaryKey)}";}
        if(expected.PrimaryKey?.Compression!=actual.PrimaryKey?.Compression){
            yield return $"{name}: 主キーの圧縮設定が違う 元 {expected.PrimaryKey?.Compression} / 書き出し先 {actual.PrimaryKey?.Compression}";
        }
        if(Set(expected.UniqueKeys.Select(static key=>key.Name+"("+string.Join(",",key.Columns.Select(static column=>column.Name))+")"))!=Set(actual.UniqueKeys.Select(static key=>key.Name+"("+string.Join(",",key.Columns.Select(static column=>column.Name))+")"))){yield return $"{name}: 一意キーが違う";}
        if(!expected.SecondaryIndexes.OrderBy(static index=>index.Name,StringComparer.Ordinal).SequenceEqual(actual.SecondaryIndexes.OrderBy(static index=>index.Name,StringComparer.Ordinal))){
            yield return $"{name}: 副索引が違う (元 {expected.SecondaryIndexes.Count} / 書き出し先 {actual.SecondaryIndexes.Count})";
        }
        if(Set(expected.ForeignKeys.Select(ForeignKey))!=Set(actual.ForeignKeys.Select(ForeignKey))){yield return $"{name}: 外部キーが違う 元 {Set(expected.ForeignKeys.Select(ForeignKey))} / 書き出し先 {Set(actual.ForeignKeys.Select(ForeignKey))}";}
        if(Set(expected.CheckConstraints.Select(Check))!=Set(actual.CheckConstraints.Select(Check))){yield return $"{name}: CHECK が違う 元 {Set(expected.CheckConstraints.Select(Check))} / 書き出し先 {Set(actual.CheckConstraints.Select(Check))}";}
        foreach(var trigger in expected.Triggers){
            var restored=actual.Triggers.SingleOrDefault(item=>item.Name==trigger.Name);
            if(restored is null){yield return $"{name}.{trigger.Name}: 書き出し先にトリガーが無い";continue;}
            var expectedProgram=trigger.Program;
            if(published is{} definition&&definition.Table.Triggers.SingleOrDefault(item=>item.Name==trigger.Name) is{UsesAuthoredTriggerBody:true,Program:{} publishedProgram}){
                if(expectedProgram is null||!expectedProgram.Events.SequenceEqual(publishedProgram.Events)||expectedProgram.NotForReplication!=publishedProgram.NotForReplication){
                    yield return $"{name}.{trigger.Name}: 公開C#で発火条件が変わった";
                }
                // 編集可能な本体の書き戻しは、公開C#から生成したSQLと照合する。
                var restoredSource=publishedProgram.ToSql(definition.Schema,expected.Name,trigger.Name,trigger.IsInsteadOf);
                expectedProgram=SqlServerTriggerProgram.Parse(definition.Schema,expected.Name,trigger.Name,trigger.IsInsteadOf,restoredSource);
            }
            if(trigger.IsDisabled!=restored.IsDisabled||trigger.IsInsteadOf!=restored.IsInsteadOf||expectedProgram is null||restored.Program is null
                ||JsonSerializer.Serialize(expectedProgram)!=JsonSerializer.Serialize(restored.Program)){
                yield return $"{name}.{trigger.Name}: トリガーの有効状態、種類、または SQL 定義が違う";
            }
        }
    }

    private static string Describe(ColumnCatalog column)=>
        $"{SqlServerSchemaScript.TypeText(column.Type)} {(column.Type.IsNullable?"NULL":"NOT NULL")} {column.Type.Collation} identity={column.IsIdentity}({column.IdentitySeed},{column.IdentityIncrement},{column.IsIdentityNotForReplication}) default={ConstraintExpression(column.DefaultDefinition,check:false)} computed={ComputedExpression(column.ComputedDefinition)}/{column.IsComputedPersisted}";

    private static string? ComputedExpression(string? sql)=>sql is null?null:SqlServerConstraintExpression.ParseComputed(sql)?.ToSql()??sql;
    private static string Key(PrimaryKeyCatalog? key)=>key is null?"なし":key.Name+"("+string.Join(",",key.Columns.Select(static column=>column.Name+(column.IsDescending?" DESC":"")))+")";
    private static string ForeignKey(ForeignKeyCatalog key)=>$"{key.Name}->{key.ReferencedSchema}.{key.ReferencedTable}({string.Join(",",key.Columns.Select(static pair=>pair.Column+"="+pair.ReferencedColumn))}) {key.DeleteAction}/{key.UpdateAction} disabled={key.IsDisabled} notTrusted={key.IsNotTrusted}";
    private static string Check(CheckConstraintCatalog check)=>$"{check.Name}:{ConstraintExpression(check.Definition,check:true)} disabled={check.IsDisabled} notTrusted={check.IsNotTrusted}";
    private static string? ConstraintExpression(string? sql,bool check)=>sql is null?null:SqlServerConstraintExpression.Parse(sql,check)?.ToSql()??sql;
    private static string Set(IEnumerable<string> items)=>string.Join(" | ",items.Order(StringComparer.Ordinal));

}
