using System.Runtime.Loader;
using Seamless.Database.Rdbms;
using Seamless.Database.Transfer;

namespace Database.Verification.Tests;

// 識別子に使えない名前(空白入りのスキーマ・表・列・索引)を持つ SQL の定義を取り込み、生成した C# から目録へ読み直すと同じ名前に戻る。
// 実 SQL Server は使わない(SQL Server への往復は SqlServerExportRoundTrip・PublishedViewExport)。
public sealed class SqlNameRoundTrip{
    [Fact]
    public void 空白入りの名前は取り込みから目録へ同じ名前で戻る(){
        var id=new ColumnCatalog(0,"Line ID",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var price=new ColumnCatalog(1,"Unit Price",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var table=new TableCatalog("Order Lines",[id,price],new("PK_Order Lines",[new("Line ID",false)])){
            SecondaryIndexes=[new("IX Unit Price","Unit Price"),new("IX_Order Lines_Unit Price","Unit Price")]
        };
        var generated=CSharpDatabaseGenerator.Generate(new DatabaseCatalog("NameRoundTrip",[new("Human Resources",[table])]));
        // 生成した C# の名前は識別子で、SQL の名前が違うものだけ SqlName を持つ。索引名は自動の名前(IX_表_列)と違うときだけ書く。
        var source=string.Join("\n",generated.Files.Select(static file=>file.Content));
        Assert.Contains("[global::Seamless.Database.SqlName(\"Human Resources\")]",source,StringComparison.Ordinal);
        Assert.Contains("[global::Seamless.Database.SqlName(\"Order Lines\")]",source,StringComparison.Ordinal);
        Assert.Contains("[global::Seamless.Database.SqlName(\"Unit Price\")]",source,StringComparison.Ordinal);
        Assert.Contains("[global::Seamless.Database.Index(Name=\"IX Unit Price\")]",source,StringComparison.Ordinal);
        Assert.Contains("[global::Seamless.Database.Index]",source,StringComparison.Ordinal);
        var context=new AssemblyLoadContext(nameof(空白入りの名前は取り込みから目録へ同じ名前で戻る),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var catalog=SeamlessCatalogReader.Read(assembly.GetType("NameRoundTrip.DatabaseContainer",true)!).Catalog;
            var back=Assert.Single(Assert.Single(catalog.Schemas,static schema=>schema.Name=="Human Resources").Tables);
            Assert.Equal("Order Lines",back.Name);
            Assert.Equal(["Line ID","Unit Price"],back.Columns.Select(static column=>column.Name).ToArray());
            Assert.Equal(["Line ID"],back.PrimaryKey!.Columns.Select(static column=>column.Name).ToArray());
            Assert.Equal([("IX Unit Price","Unit Price"),("IX_Order Lines_Unit Price","Unit Price")],
                back.SecondaryIndexes.Select(static index=>(index.Name,index.Column)).OrderBy(static index=>index.Name,StringComparer.Ordinal).ToArray());
        }finally{context.Unload();}
    }
    // 取り込む前の目録と、生成した C# から読み直した目録から、同じ SQL Server の DDL が出る。
    [Fact]
    public void 空白入りの名前は取り込みから同じSQLへ戻る(){
        var id=new ColumnCatalog(0,"Line ID",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var price=new ColumnCatalog(1,"Unit Price",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var table=new TableCatalog("Order Lines",[id,price],new("PK_Order Lines",[new("Line ID",false)])){
            SecondaryIndexes=[new("IX Unit Price","Unit Price"),new("IX_Order Lines_Unit Price","Unit Price")]
        };
        var original=new DatabaseCatalog("NameRoundTrip",[new("Human Resources",[table])]);
        var generated=CSharpDatabaseGenerator.Generate(original);
        var context=new AssemblyLoadContext(nameof(空白入りの名前は取り込みから同じSQLへ戻る),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var back=SeamlessCatalogReader.Read(assembly.GetType("NameRoundTrip.DatabaseContainer",true)!).Catalog;
            var expected=Seamless.Database.SqlServer.SqlServerSchemaScript.Create(original);
            var actual=Seamless.Database.SqlServer.SqlServerSchemaScript.Create(back);
            Assert.Contains(expected.Tables,static sql=>sql.Contains("[Human Resources].[Order Lines]",StringComparison.Ordinal)&&sql.Contains("[Unit Price]",StringComparison.Ordinal));
            Assert.Equal(expected.Schemas,actual.Schemas);
            Assert.Equal(expected.Tables,actual.Tables);
            Assert.Equal(expected.Constraints.Order(StringComparer.Ordinal),actual.Constraints.Order(StringComparer.Ordinal));
        }finally{context.Unload();}
    }
}
