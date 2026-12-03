using MemoryPack;
using Sample.NetShop.Core;
using Sample.NetShop.Core.Shop;
using Seamless.Database.Rdbms;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;
using Seamless.Database;

namespace Seamless.Database.Gateway.Tests;

internal enum NativeColumnStatus{Ready}
[MemoryPackable]internal readonly partial record struct MixedMetadataRow(int ObjectId,NativeColumnStatus Status,
    [property:ImportedDatabaseColumn("note text")]string? Message,int Score);
internal sealed class MixedMetadataDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
    public Table<RuntimeTypedKey,MixedMetadataRow> Mixed=>this.Table<RuntimeTypedKey,MixedMetadataRow>(static row=>new(row.ObjectId));
    protected override void EnsureTransactionSchema(){_=this.Mixed;}
}

public sealed class SystemCatalogTests{
    [Fact,Trait("Category","Integration")]
    public void NativeViewUsesItsCSharpBodyAndPublishesItsResultColumns(){
        const string definition="""
            using Seamless.Database;
            using Seamless.Linq;
            namespace NativeViewFixture{
                internal static partial class DatabaseGenerator;
                public readonly record struct Item(int Id,int Score);
                public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options){
                    public Table<int,Item> Items=>this.Table<int,Item>(row=>row.Id);
                }
                public static class Queries{
                    extension(Db.IReader q){
                        public Seamless.Collections.ISet<Views.AbsoluteScores> AbsoluteScores=>
                            q.Items.Select(row=>new Views.AbsoluteScores(row.Id,global::System.Math.Abs(row.Score)));
                    }
                }
            }
            namespace NativeViewFixture.Views{
                public readonly record struct AbsoluteScores(int Id,int Score);
            }
            """;
        var source=new global::Seamless.Management.SourceSnapshot("1",[new("Db.cs",definition)],[]);
        using var compiled=new global::Seamless.Management.Server.RuntimeCompiler().Compile(source);
        Assert.True(compiled.AssemblyBytes.Length>0,string.Join("\n",compiled.Result.Diagnostics.Select(issue=>issue.Message)));
        var context=new global::Seamless.Management.Server.ManagedLoadContext();
        try{
            using var image=new MemoryStream(compiled.AssemblyBytes);
            var type=context.LoadFromStream(image).GetType("NativeViewFixture.Db",true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1,IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20
            }])!;
            var registry=new DatabaseRegistry();
            registry.Register("fixture",new InProcessDatabaseAdapter(database));
            var engine=new SqlExecutionEngine(registry);
            using var session=new SessionContext(1,"fixture");
            _=engine.Execute("INSERT Items(Id, Score) VALUES (7, -91)",session).Rows.ToArray();
            foreach(var schema in new[]{"INFORMATION_SCHEMA","DEFINITION_SCHEMA"}){
                var definitions=engine.Execute($"SELECT VIEW_DEFINITION FROM {schema}.VIEWS WHERE TABLE_NAME='AbsoluteScores'",session);
                Assert.Null(Assert.Single(definitions.Rows)[0]);
                var columns=engine.Execute($"SELECT COLUMN_NAME FROM {schema}.COLUMNS WHERE TABLE_NAME='AbsoluteScores' ORDER BY ORDINAL_POSITION",session);
                Assert.Equal(new object?[]{"Id","Score"},columns.Rows.Select(row=>row[0]));
            }
            var result=engine.Execute("SELECT * FROM AbsoluteScores WHERE Id=7",session);
            Assert.Equal(new object?[]{7,91},Assert.Single(result.Rows));
            var postgres=Assert.Single(engine.Exec("SELECT Score FROM AbsoluteScores",session,dialect:SqlDialect.PostgreSql));
            Assert.Equal(91,Assert.Single(postgres.Rows)[0]);
        }finally{context.Unload();}
    }

    [Fact,Trait("Category","Integration")]
    public void StandardMetadataAndSqlProjectionAgreeOnUnsupportedColumns(){
        using var database=new MixedMetadataDatabase(new(){IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20});
        using(var write=database.BeginTransaction()){
            database.Mixed.Insert(new(7,NativeColumnStatus.Ready,null,91));
            write.Commit();
        }
        var native=database.DefinitionSchema.Columns;
        Assert.Equal(typeof(NativeColumnStatus),Assert.Single(native,column=>column.ColumnName=="Status").ClrType);
        var message=Assert.Single(native,column=>column.ColumnName=="note text");
        Assert.Equal("Message",message.MemberName);
        Assert.True(message.IsNullable);
        var registry=new DatabaseRegistry();
        registry.Register("fixture",new InProcessDatabaseAdapter(database));
        var engine=new SqlExecutionEngine(registry);
        using var session=new SessionContext(1,"fixture");
        foreach(var schema in new[]{"INFORMATION_SCHEMA","DEFINITION_SCHEMA"}){
            var catalog=engine.Execute($"SELECT COLUMN_NAME, CHARACTER_MAXIMUM_LENGTH, IS_NULLABLE FROM {schema}.COLUMNS WHERE TABLE_NAME='Mixed' ORDER BY ORDINAL_POSITION",session);
            Assert.Collection(catalog.Rows,row=>Assert.Equal(new object?[]{"ObjectId",null,"NO"},row),
                row=>Assert.Equal(new object?[]{"note text",null,"YES"},row),row=>Assert.Equal(new object?[]{"Score",null,"NO"},row));
        }
        var selected=engine.Execute("SELECT m.* FROM Mixed AS m",session);
        Assert.Equal(new[]{"ObjectId","note text","Score"},selected.Columns.Select(column=>column.Name));
        Assert.Equal(new object?[]{7,null,91},Assert.Single(selected.Rows));
        var sql=Assert.Throws<SqlQueryException>(()=>engine.Execute("SELECT m.Status FROM Mixed AS m",session).Rows.ToArray());
        Assert.Contains("has no SQL type mapping",sql.Message);
        var update=Assert.Throws<SqlQueryException>(()=>engine.Execute("UPDATE Mixed SET Score=1 WHERE Status=0",session).Rows.ToArray());
        Assert.Contains("has no SQL type mapping",update.Message);
        var otherDialect=Assert.Throws<SqlQueryException>(()=>engine.Exec("SELECT Status FROM Mixed",session,dialect:SqlDialect.PostgreSql).ToArray());
        Assert.Contains("has no SQL type mapping",otherDialect.Message);
    }

    [Fact,Trait("Category","Unit")]
    public void StandardMetadataReportsConstraintTargetsAndRoutineParameters(){
        var path=Path.Combine(Path.GetTempPath(),"SeamlessCatalog_"+Guid.NewGuid().ToString("N"));
        using var db=商店DB.開く(path,資源設定.標準);
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var number=new DatabaseType(DatabaseTypeKind.Decimal,true,Precision:12,Scale:3,SqlTypeName:"decimal");
        var column=new ColumnCatalog(0,"Id",integer,false);
        var parent=new TableCatalog("Parent",[column,new(1,"Title",integer,false)],new("PK_Parent",[new("Id",false),new("Title",false)]),
            uniqueKeys:[new("UQ_reverse",[new("Title",false),new("Id",false)])]);
        var child=new TableCatalog("Child",[column,new(1,"Title",integer,false)],null,
            foreignKeys:[new("FK_original","sales","Parent",[("Id","Title"),("Title","Id")],"SET_NULL","NO_ACTION"){IsDisabled=true,ReferencedIndexName="PK_Parent"}],
            checkConstraints:[new("CK_original","([Id] > 0)",true)]);
        var function=new RoutineCatalog("tools","Compute",RoutineKind.ScalarFunction,integer,
            [new(2,"@value",number,true),new(1,"@id",integer,false)],[],"RETURN 1",false,0,1);
        var definition=new DatabaseCatalog("fixture",[new SchemaCatalog("sales",[parent,child]),new SchemaCatalog("EmptySchema",[])]);
        GeneratedTableBinding[] bindings=[
            new("商品","sales","Parent",[new("Id","商品ID",integer),new("Title","単価",integer)]),
            new("注文明細","sales","Child",[new("Id","商品ID",integer),new("Title","行番号",integer)])
        ];
        var adapter=new InProcessDatabaseAdapter(db,bindings,definition);
        var registry=new DatabaseRegistry();
        registry.Register("fixture",adapter,routines:[new("tools","Compute","RETURN 1",function)]);
        var engine=new SqlExecutionEngine(registry);
        using var session=new SessionContext(1,"fixture");

        var schemas=engine.Execute("SELECT CATALOG_NAME,SCHEMA_NAME FROM DEFINITION_SCHEMA.SCHEMATA WHERE SCHEMA_NAME='EmptySchema'",session);
        Assert.Equal(new object?[]{"fixture","EmptySchema"},Assert.Single(schemas.Rows));
        var protectedSchemas=registry.FindAuthorizedMetadataTable(new("fixture","INFORMATION_SCHEMA","SCHEMATA"),
            (_,_)=>true,(_,_)=>true,(_,_)=>false,(_,_,_)=>false,(_,schema)=>schema!="EmptySchema");
        Assert.DoesNotContain(protectedSchemas!.Rows!(default),row=>Equals(row[1],"EmptySchema"));
        var referential=engine.Execute("SELECT UNIQUE_CONSTRAINT_NAME, MATCH_OPTION, UPDATE_RULE, DELETE_RULE FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS",session);
        Assert.Equal(new object?[]{"PK_Parent","NONE","NO ACTION","SET NULL"},Assert.Single(referential.Rows));
        var key=engine.Execute("SELECT POSITION_IN_UNIQUE_CONSTRAINT FROM DEFINITION_SCHEMA.KEY_COLUMN_USAGE WHERE CONSTRAINT_NAME='FK_original' ORDER BY ORDINAL_POSITION",session);
        Assert.Equal(new object?[]{2,1},key.Rows.Select(row=>row[0]));
        var check=engine.Execute("SELECT c.CHECK_CLAUSE,t.ENFORCED FROM DEFINITION_SCHEMA.CHECK_CONSTRAINTS c JOIN INFORMATION_SCHEMA.TABLE_CONSTRAINTS t ON c.CONSTRAINT_SCHEMA=t.CONSTRAINT_SCHEMA AND c.CONSTRAINT_NAME=t.CONSTRAINT_NAME",session);
        Assert.Equal(new object?[]{"([Id] > 0)","NO"},Assert.Single(check.Rows));
        var tableUsage=engine.Execute("SELECT TABLE_NAME FROM INFORMATION_SCHEMA.CONSTRAINT_TABLE_USAGE WHERE CONSTRAINT_NAME='FK_original'",session);
        Assert.Equal("Parent",Assert.Single(tableUsage.Rows)[0]);
        var columnUsage=engine.Execute("SELECT TABLE_NAME,COLUMN_NAME FROM DEFINITION_SCHEMA.CONSTRAINT_COLUMN_USAGE WHERE CONSTRAINT_NAME='CK_original'",session);
        Assert.Equal(new object?[]{"Child","Id"},Assert.Single(columnUsage.Rows));
        var arguments=engine.Execute("SELECT PARAMETER_NAME, PARAMETER_MODE, IS_RESULT, NUMERIC_SCALE, NUMERIC_PRECISION_RADIX FROM INFORMATION_SCHEMA.PARAMETERS ORDER BY ORDINAL_POSITION",session);
        Assert.Collection(arguments.Rows,
            row=>Assert.Equal(new object?[]{null,null,"YES",0,2},row),
            row=>Assert.Equal(new object?[]{"@id","IN","NO",0,2},row),
            row=>Assert.Equal(new object?[]{"@value","INOUT","NO",3,10},row));
        var visible=registry.FindAuthorizedMetadataTable(new("fixture","INFORMATION_SCHEMA","ROUTINES"),(_,_)=>true,(_,_)=>true,(_,_)=>false,(_,_,readSource)=>!readSource);
        var definitionOrdinal=Assert.Single(visible!.Columns,column=>column.Name=="ROUTINE_DEFINITION").Ordinal;
        Assert.Equal(101,visible.Columns.Count);
        Assert.Null(Assert.Single(visible.Rows!(default))[definitionOrdinal]);
        var hidden=registry.FindAuthorizedMetadataTable(new("fixture","INFORMATION_SCHEMA","ROUTINES"),(_,_)=>true,(_,_)=>true,(_,_)=>false,(_,_,_)=>false);
        Assert.Empty(hidden!.Rows!(default));
        var restricted=registry.FindAuthorizedMetadataTable(new("fixture","INFORMATION_SCHEMA","REFERENTIAL_CONSTRAINTS"),(_,table)=>table.TableName!="Parent",(_,_)=>true,(_,_)=>false,(_,_,_)=>false);
        Assert.Null(Assert.Single(restricted!.Rows!(default))[5]);
    }

    [Fact,Trait("Category","Unit")]
    public void StandardMetadataUsesTheResolvedDatabaseAndListsItsOwnColumns(){
        var registry=new DatabaseRegistry();
        registry.Register("db1",new MetadataAdapter());
        registry.Register("db2",new MetadataAdapter(),
            views:[new("report","Monthly","SELECT 1",[new SqlColumn("Amount",new SqlType("decimal",typeof(decimal),null,12,3),true,null,0)])]);
        var engine=new SqlExecutionEngine(registry);
        using var session=new SessionContext(1,"db1");

        var localCatalog=engine.Execute("SELECT CATALOG_NAME FROM INFORMATION_SCHEMA.INFORMATION_SCHEMA_CATALOG_NAME",session);
        Assert.Equal("db1",Assert.Single(localCatalog.Rows)[0]);
        var remoteCatalog=engine.Execute("SELECT CATALOG_NAME FROM db2.DEFINITION_SCHEMA.INFORMATION_SCHEMA_CATALOG_NAME",session);
        Assert.Equal("db2",Assert.Single(remoteCatalog.Rows)[0]);
        var local=engine.Execute("SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME='Monthly'",session);
        Assert.Empty(local.Rows);
        var remote=engine.Execute("SELECT TABLE_CATALOG,COLUMN_NAME,ORDINAL_POSITION FROM db2.DEFINITION_SCHEMA.COLUMNS WHERE TABLE_NAME='Monthly'",session);
        Assert.Equal(new object?[]{"db2","Amount",1},Assert.Single(remote.Rows));
        var definitions=engine.Execute("SELECT VIEW_DEFINITION FROM db2.INFORMATION_SCHEMA.VIEWS WHERE TABLE_NAME='Monthly'",session);
        Assert.Equal("SELECT 1",Assert.Single(definitions.Rows)[0]);
        var columns=engine.Execute("SELECT COLUMN_NAME,CHARACTER_MAXIMUM_LENGTH FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME='Log'",session);
        Assert.Equal(new object?[]{"Message",null},Assert.Single(columns.Rows));
        foreach(var schema in new[]{"INFORMATION_SCHEMA","DEFINITION_SCHEMA"}){
            var decimalColumn=engine.Execute($"SELECT * FROM db2.{schema}.COLUMNS WHERE TABLE_NAME='Monthly'",session);
            Assert.Equal(50,decimalColumn.Columns.Count);
            var decimalRow=Assert.Single(decimalColumn.Rows);
            Assert.Equal(decimalColumn.Columns.Count,decimalRow.Length);
            Assert.Equal("CHARACTER_OCTET_LENGTH",decimalColumn.Columns[9].Name);
            Assert.Equal("NUMERIC_PRECISION_RADIX",decimalColumn.Columns[11].Name);
            Assert.Equal(new object?[]{12,10,3},decimalRow[10..13]);
            Assert.Equal("NO",decimalRow[46]);
            var viewState=engine.Execute($"SELECT CHECK_OPTION,IS_UPDATABLE,INSERTABLE_INTO FROM db2.{schema}.VIEWS WHERE TABLE_NAME='Monthly'",session);
            Assert.Equal(new object?[]{"NONE","NO","NO"},Assert.Single(viewState.Rows));
            var tableState=engine.Execute($"SELECT IS_INSERTABLE_INTO,IS_TYPED FROM db2.{schema}.TABLES WHERE TABLE_NAME='Orders'",session);
            Assert.Equal(new object?[]{"YES","NO"},Assert.Single(tableState.Rows));
        }
        var self=engine.Execute("SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA='INFORMATION_SCHEMA' AND TABLE_NAME='COLUMNS' AND COLUMN_NAME='COLUMN_NAME'",session);
        Assert.Equal("COLUMN_NAME",Assert.Single(self.Rows)[0]);
        var keys=engine.Execute("SELECT CONSTRAINT_NAME,COLUMN_NAME,ORDINAL_POSITION FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE WHERE TABLE_NAME='Orders' ORDER BY ORDINAL_POSITION",session);
        Assert.Collection(keys.Rows,
            row=>Assert.Equal(new object?[]{"PK_source","Title",1},row),
            row=>Assert.Equal(new object?[]{"PK_source","Id",2},row));
    }

    [Fact,Trait("Category","Unit")]
    public void StandardViewUsageReportsDirectReferencesAndIgnoresCteNames(){
        var registry=new DatabaseRegistry();
        registry.Register("db1",new MetadataAdapter());
        registry.Register("db2",new MetadataAdapter(),views:[
            new("report","Monthly","CREATE VIEW report.Monthly AS SELECT a.Title FROM sales.Orders a JOIN sales.Orders b ON a.Id=b.Id",
                [new("Title",new("nvarchar",typeof(string),40),true)]),
            new("report","Yearly","SELECT Title FROM report.Monthly",[]),
            new("report","CteOnly","WITH Orders AS (SELECT 'independent' AS Title) SELECT Title FROM Orders",[]),
            new("report","CteWithTable","WITH Orders AS (SELECT Title FROM sales.Orders) SELECT Title FROM Orders",[])
        ]);
        var engine=new SqlExecutionEngine(registry);
        using var session=new SessionContext(1,"db1");
        Assert.Empty(engine.Execute("SELECT * FROM INFORMATION_SCHEMA.VIEW_TABLE_USAGE",session).Rows);
        foreach(var schema in new[]{"INFORMATION_SCHEMA","DEFINITION_SCHEMA"}){
            var usage=engine.Execute("SELECT * FROM db2."+schema+".VIEW_TABLE_USAGE ORDER BY VIEW_NAME",session);
            Assert.Equal(new[]{"VIEW_CATALOG","VIEW_SCHEMA","VIEW_NAME","TABLE_CATALOG","TABLE_SCHEMA","TABLE_NAME"},usage.Columns.Select(column=>column.Name));
            Assert.Collection(usage.Rows,
                row=>Assert.Equal(new object?[]{"db2","report","CteWithTable","db2","sales","Orders"},row),
                row=>Assert.Equal(new object?[]{"db2","report","Monthly","db2","sales","Orders"},row),
                row=>Assert.Equal(new object?[]{"db2","report","Yearly","db2","report","Monthly"},row));
            Assert.Equal(6,engine.Execute("SELECT COLUMN_NAME FROM db2."+schema+".COLUMNS WHERE TABLE_SCHEMA='"+schema+"' AND TABLE_NAME='VIEW_TABLE_USAGE'",session).Rows.Count());
            var columns=engine.Execute("SELECT VIEW_NAME, TABLE_SCHEMA, TABLE_NAME, COLUMN_NAME FROM db2."+schema+
                ".VIEW_COLUMN_USAGE ORDER BY VIEW_NAME, COLUMN_NAME",session);
            Assert.Collection(columns.Rows,
                row=>Assert.Equal(new object?[]{"CteWithTable","sales","Orders","Title"},row),
                row=>Assert.Equal(new object?[]{"Monthly","sales","Orders","Id"},row),
                row=>Assert.Equal(new object?[]{"Monthly","sales","Orders","Title"},row),
                row=>Assert.Equal(new object?[]{"Yearly","report","Monthly","Title"},row));
        }
    }

    [Fact,Trait("Category","Unit")]
    public void CatalogRowsReflectRelationsAndColumnTypes(){
        var adapter=new MetadataAdapter();
        var views=new[]{new DatabaseViewDefinition("report","Monthly","SELECT 1",[new SqlColumn("Amount",new SqlType("decimal",typeof(decimal),null,12,3),true,null,0)])};
        QueryResult Read(string name){Assert.True(SystemCatalogEmulator.TryCatalog(name,adapter,views,out var result));return result;}
        var schemas=Read("schemas").Rows.ToArray();
        var reportId=(int)Assert.Single(schemas,r=>Equals(r[0],"report"))[1]!;
        var salesId=(int)Assert.Single(schemas,r=>Equals(r[0],"sales"))[1]!;
        Assert.NotEqual(reportId,salesId);
        var table=Assert.Single(Read("tables").Rows,r=>Equals(r[0],"Orders"));
        var view=Assert.Single(Read("views").Rows);
        Assert.Equal(salesId,table[2]);Assert.Equal(reportId,view[2]);Assert.NotEqual(table[1],view[1]);
        var columns=Read("columns").Rows.ToArray();
        var title=Assert.Single(columns,r=>Equals(r[1],"Title"));
        Assert.Equal(table[1],title[0]);Assert.Equal((byte)231,title[3]);Assert.Equal(true,title[7]);Assert.Equal("Japanese_CI_AS",title[9]);Assert.Equal((short)-1,title[4]);Assert.Equal((byte)37,title[5]);Assert.Equal((byte)6,title[6]);
        var amount=Assert.Single(columns,r=>Equals(r[1],"Amount"));
        Assert.Equal(view[1],amount[0]);Assert.Equal((byte)106,amount[3]);Assert.Equal((short)9,amount[4]);Assert.Equal((byte)12,amount[5]);Assert.Equal((byte)3,amount[6]);
        var indexes=Read("indexes").Rows.ToArray();Assert.Equal(2,indexes.Length);var index=Assert.Single(indexes,row=>Equals(row[0],table[1]));Assert.Equal("PK_source",index[1]);Assert.Equal((byte)2,index[3]);Assert.Equal("NONCLUSTERED",index[4]);var heap=Assert.Single(indexes,row=>!Equals(row[0],table[1]));Assert.Equal(0,heap[2]);Assert.Equal((byte)0,heap[3]);Assert.Null(heap[1]);
        var keys=Read("index_columns").Rows.ToArray();Assert.Equal(2,keys.Length);Assert.Equal(2,keys[0][3]);Assert.Equal(true,keys[0][5]);Assert.Equal(1,keys[1][3]);
        var types=Read("types").Rows.ToArray();Assert.Contains(types,r=>Equals(r[0],"decimal"));Assert.Contains(types,r=>Equals(r[0],"uniqueidentifier"));
        Assert.DoesNotContain(columns,r=>Equals(r[1],"SyntheticRowId"));
    }
    [Fact,Trait("Category","Unit")]
    public void CatalogSelectSupportsProjectionFilterAndJoin(){
        var registry=new DatabaseRegistry();
        registry.Register("fixture",new MetadataAdapter(),views:[new("report","Monthly","SELECT 1",[new SqlColumn("Amount",new SqlType("decimal",typeof(decimal),null,12,3),true,null,0)])]);
        var engine=new SqlExecutionEngine(registry);using var session=new SessionContext(1,"fixture");
        var result=engine.Execute("SELECT s.name, t.name FROM sys.tables t JOIN sys.schemas s ON t.schema_id = s.schema_id WHERE t.name = 'Orders'",session);
        var row=Assert.Single(result.Rows);Assert.Equal("sales",row[0]);Assert.Equal("Orders",row[1]);
        var views=engine.Execute("SELECT name FROM sys.views WHERE name = 'Monthly'",session);
        Assert.Equal("Monthly",Assert.Single(views.Rows)[0]);
        var aliases=engine.Execute("SELECT v.name FROM sys.all_views v JOIN sys.all_objects o ON v.object_id=o.object_id WHERE o.is_ms_shipped=0 AND v.name='Monthly'",session);
        Assert.Single(aliases.Columns);Assert.Equal("Monthly",Assert.Single(aliases.Rows)[0]);
        var excluded=engine.Execute("SELECT name FROM sys.all_objects WHERE is_ms_shipped=1",session);Assert.Empty(excluded.Rows);
        var columns=engine.Execute("SELECT name FROM sys.all_columns WHERE object_id=OBJECT_ID('sales.Orders') AND name='Title'",session);Assert.Single(columns.Columns);Assert.Equal("Title",Assert.Single(columns.Rows)[0]);
        var objects=engine.Execute("SELECT name FROM sys.all_objects WHERE type='U' AND is_ms_shipped=0 AND name='Orders'",session);Assert.Equal("Orders",Assert.Single(objects.Rows)[0]);
        var functions=engine.Execute("SELECT SCHEMA_NAME(t.schema_id), SCHEMA_ID('sales'), OBJECT_NAME(t.object_id), OBJECT_ID('sales.Orders') FROM sys.tables t WHERE t.name = 'Orders'",session);
        var mapped=Assert.Single(functions.Rows);Assert.Equal("sales",mapped[0]);Assert.Equal("Orders",mapped[2]);Assert.Equal(mapped[1],ReadSchemaId(registry,"sales"));Assert.Equal(mapped[3],ReadObjectId(registry,"Orders"));
        static object? ReadSchemaId(DatabaseRegistry registry,string name)=>registry.FindTable(new("fixture","sys","schemas"))!.Rows!(default).Single(r=>Equals(r[0],name))[1];
        static object? ReadObjectId(DatabaseRegistry registry,string name)=>registry.FindTable(new("fixture","sys","tables"))!.Rows!(default).Single(r=>Equals(r[0],name))[1];
    }
    [Fact,Trait("Category","Unit")]
    public void SyntheticKeyIsAbsentFromCatalog(){
        var path=Path.Combine(Path.GetTempPath(),"SeamlessCatalog_"+Guid.NewGuid().ToString("N"));
        using var db=商店DB.開く(path,資源設定.標準);
        var bindings=new[]{new GeneratedTableBinding("商品","sales","Orders",[new("InternalRowId","商品ID",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),true),new("Title","名前",new(DatabaseTypeKind.String,true,40,SqlTypeName:"nvarchar"))])};
        var adapter=new InProcessDatabaseAdapter(db,bindings);
        Assert.True(SystemCatalogEmulator.TryCatalog("tables",adapter,[],out var tables));
        var table=Assert.Single(tables.Rows,r=>Equals(r[0],"Orders"));
        Assert.True(SystemCatalogEmulator.TryCatalog("columns",adapter,[],out var columns));
        var visible=columns.Rows.Where(r=>Equals(r[0],table[1])).ToArray();Assert.Single(visible);Assert.Equal("Title",visible[0][1]);Assert.Equal(true,visible[0][7]);
        Assert.True(SystemCatalogEmulator.TryCatalog("indexes",adapter,[],out var indexes));var heap=Assert.Single(indexes.Rows,r=>Equals(r[0],table[1]));Assert.Equal(0,heap[2]);Assert.Null(heap[1]);Assert.Equal(false,heap[6]);
        Assert.True(SystemCatalogEmulator.TryCatalog("index_columns",adapter,[],out var keys));Assert.DoesNotContain(keys.Rows,r=>Equals(r[0],table[1]));
        var realBindings=new[]{new GeneratedTableBinding("商品","sales","Orders",[new("Id","商品ID",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int")),new("Title","名前",new(DatabaseTypeKind.String,true,40,SqlTypeName:"nvarchar"))])};
        var source=new DatabaseCatalog("fixture",[new SchemaCatalog("sales",[new TableCatalog("Orders",[],new PrimaryKeyCatalog("PK_original",[new("Title",true),new("Id",false)],2))])]);
        var realAdapter=new InProcessDatabaseAdapter(db,realBindings,source);
        Assert.True(SystemCatalogEmulator.TryCatalog("indexes",realAdapter,[],out var realIndexes));var realIndex=Assert.Single(realIndexes.Rows,r=>Equals(r[1],"PK_original"));Assert.Equal((byte)2,realIndex[3]);
        Assert.True(SystemCatalogEmulator.TryCatalog("index_columns",realAdapter,[],out var realKeys));var ordered=realKeys.Rows.Where(r=>Equals(r[0],realIndex[0])).ToArray();Assert.Equal(2,ordered.Length);Assert.Equal(2,ordered[0][3]);Assert.Equal(true,ordered[0][5]);Assert.Equal(1,ordered[1][3]);
    }
    private sealed class MetadataAdapter:IDatabaseAdapter{
        public string DatabaseName=>"fixture";
        public IReadOnlyList<TableMetadata>GetTables()=>[new("sales","Orders",[new("Id",typeof(int),"int",false,true,0),new("Title",typeof(string),"nvarchar",true,true,1,40,collation:"Japanese_CI_AS",sourceMaximumLength:-1,sourcePrecision:37,sourceScale:6)],new("PK_source",[new("Title",true),new("Id",false)],2)),new("sales","Log",[new("Message",typeof(string),"varchar",true,false,0,-1)])];
        public TableMetadata? FindTable(string name)=>null;
        public QueryResult ExecuteSelect(string tableName,IReadOnlyList<string>? columns,Func<object,bool>? predicate,SessionContext session)=>throw new NotSupportedException();
        public int ExecuteInsert(string tableName,IReadOnlyDictionary<string,object?>values,SessionContext session)=>throw new NotSupportedException();
        public int ExecuteUpdate(string tableName,IReadOnlyDictionary<string,object?>values,Func<object,bool>? predicate,SessionContext session)=>throw new NotSupportedException();
        public int ExecuteDelete(string tableName,Func<object,bool>? predicate,SessionContext session)=>throw new NotSupportedException();
        public void BeginTransaction(SessionContext session)=>throw new NotSupportedException();
        public void CommitTransaction(SessionContext session)=>throw new NotSupportedException();
        public void RollbackTransaction(SessionContext session)=>throw new NotSupportedException();
    }
}
