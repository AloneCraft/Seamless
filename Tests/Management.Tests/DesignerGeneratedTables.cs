using Seamless.Management;
using Designer=Seamless.Management.DatabaseDesigner;

namespace Management.Tests;

// Tables の行の型だけで宣言した表（表のプロパティを DB の生成器が作る表。SQL Server からの取込の出力もこの形）を、
// 設計器が一覧・読み取り・列の編集・削除できること。外部キーはリレーションシップ編集から変更する。
// 設計：Document/refactoring-designs/20261115-Managerの設計と実装の照合.md の M2。
public sealed partial class DatabaseDesigner{
    private static Definition GeneratedTables(){
        var definition=Seamless.Management.DatabaseDesigner.Empty("generated","Generated");
        definition=Seamless.Management.DatabaseDesigner.AddSchema(definition,"Sales");
        return definition with{Source=definition.Source with{Files=[..definition.Source.Files,
            new("Tables/Item.cs","namespace Generated.Tables{public partial struct Item{[global::Seamless.Database.Key] public partial int Id{get;} public partial string Name{get;}}}\n"),
            new("Tables/Sales/Order.cs","namespace Generated.Tables.Sales{public partial struct Order{[global::Seamless.Database.Key] public partial int Id{get;} public partial decimal Total{get;}}}\n"),
            new("Tables/Keyless.cs","namespace Generated.Tables{public partial struct Keyless{public partial int Value{get;}}}\n")]}};
    }

    [Fact]public void GeneratedTablesAreListedAndReadFromTheirRowType(){
        var definition=GeneratedTables();
        var tables=Seamless.Management.DatabaseDesigner.Tables(definition);
        Assert.Contains("Item",tables);
        Assert.Contains("Sales.Order",tables);
        // 主キー([Key])の無い型は、生成器が作る表として扱わない。
        Assert.DoesNotContain("Keyless",tables);
        var order=Seamless.Management.DatabaseDesigner.Read(definition,"Sales.Order");
        Assert.Equal("Sales",order.Schema);
        Assert.Equal(["Id","Total"],order.Columns.Select(column=>column.Name).ToArray());
        Assert.True(order.Columns.Single(column=>column.Name=="Id").PrimaryKey);
        Assert.Empty(order.ForeignKeys);
        var source=Seamless.Management.DatabaseDesigner.TableSource(definition,"Sales.Order");
        Assert.Equal("Tables/Sales/Order.cs",source.Path);
        Assert.Contains("struct Order",source.Text);
    }

    [Fact]public void SchemaSourceDisplaysTheAuthoredDeclarationWhenTablesAreGenerated(){
        var definition=GeneratedTables();
        var source=Assert.Single(Seamless.Management.DatabaseDesigner.ReadStructureClassParts(definition,"Sales"),part=>part.Path=="Schemas/Sales.cs");
        Assert.Equal("Schemas/Sales.cs",source.Path);
        Assert.Contains("class Sales(",source.Text);
        Assert.Contains("@Order=>this.Table",source.Text);
    }

    [Fact]public void SchemaGroupKeepsTheOwningFilesAndReportsMissingDeclarations(){
        var definition=GeneratedTables();
        definition=Seamless.Management.DatabaseDesigner.AddSchema(definition,"Archive");
        definition=definition with{Source=definition.Source with{Files=definition.Source.Files.Select(file=>
            file.Path=="Schemas/Sales.cs"?file with{Text="using System;\n"+file.Text}:file).ToArray()}};
        var group=Seamless.Management.DatabaseDesigner.ReadSchemaGroupSourceParts(definition,["Archive","Sales","CatalogOnly"]);
        Assert.Equal(["Database.cs","Schemas/Archive.cs","Schemas/Sales.cs"],group.Parts.Select(part=>part.Path));
        Assert.Equal(["CatalogOnly"],group.Missing);
        Assert.Contains("global::Generated.Schemas.Sales Sales",group.Parts[0].Text);
        Assert.Contains("global::Generated.Schemas.Archive Archive",group.Parts[0].Text);
        Assert.Contains("using System;",group.Parts[2].Text);
        Assert.Contains("@Order=>this.Table",group.Parts[2].Text);
    }

    [Fact]public void TableGroupDisplaysItsTablePropertiesAndRowsInTheirNamespaces(){
        var definition=GeneratedTables();
        definition=definition with{Source=definition.Source with{Files=[..definition.Source.Files,
            new("Tables/Sales/Invoice.cs","namespace Generated.Tables.Sales; public partial struct Invoice{[global::Seamless.Database.Key] public partial int Id{get;}}") ]}};
        var source=Seamless.Management.DatabaseDesigner.ReadTableGroupSource(definition,"Sales");
        Assert.Contains("class @"+definition.EntryType.Split('.').Last(),source);
        Assert.Contains("class @Sales",source);
        var root=Microsoft.CodeAnalysis.CSharp.SyntaxFactory.ParseCompilationUnit(source);
        var database=Assert.IsType<Microsoft.CodeAnalysis.CSharp.Syntax.NamespaceDeclarationSyntax>(Assert.Single(root.Members));
        Assert.Equal("Generated",database.Name.ToString());
        var tables=Assert.Single(database.Members.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.NamespaceDeclarationSyntax>(),item=>item.Name.ToString()=="Tables");
        Assert.Equal("Sales",Assert.IsType<Microsoft.CodeAnalysis.CSharp.Syntax.NamespaceDeclarationSyntax>(Assert.Single(tables.Members)).Name.ToString());
        Assert.Contains("struct Invoice",source);
        Assert.Contains("struct Order",source);
        Assert.Contains("@Invoice=>this.Table",source);
        Assert.DoesNotContain("struct Item",source);
    }

    [Fact]public void SelectedSchemasBuildWithTheirOwnTableDeclarations(){
        var definition=Designer.AddSchema(GeneratedTables(),"Archive");
        var compiler=new Seamless.Management.Server.RuntimeCompiler();
        var group=Designer.ReadSchemaGroupSourceParts(definition,["Sales","Archive"],compiler.CompileSchemaForCodeAssistance);
        Assert.Empty(group.Missing);
        var schema=Designer.ReadStructureClassParts(definition,"Sales",compiler.CompileSchemaForCodeAssistance);
        var empty=Designer.ReadStructureClassParts(definition,"Archive",compiler.CompileSchemaForCodeAssistance);
        Assert.DoesNotContain(empty,part=>part.Text.Contains("struct Order",StringComparison.Ordinal));
        foreach(var parts in new[]{schema,group.Parts}){
            Assert.Contains(parts,part=>part.Text.Contains("@Order=>this.Table",StringComparison.Ordinal));
            Assert.Contains(parts,part=>part.Text.Contains("struct Order",StringComparison.Ordinal));
        }
        foreach(var parts in new[]{schema,group.Parts,empty}){
            var combined=Seamless.Management.Server.ExternalTransferService.CombineCSharpProjection(definition.Id,parts);
            Assert.DoesNotContain("struct Item",combined.Text);
            using var build=compiler.Compile(definition.Source with{Files=[new(combined.Path,combined.Text)]});
            Assert.True(build.AssemblyBytes.Length>0,string.Join("\n",build.Result.Diagnostics.Select(item=>item.Message)));
        }
    }

    [Fact]public void SelectingColumnKeepsTheOwningSourceAndReportsTheDeclarationSpan(){
        var definition=GeneratedTables();
        var designer=Seamless.Management.DatabaseDesigner.Objects(definition);
        var order=Assert.Single(designer,item=>item.Id=="Sales.Order");
        var column=Seamless.Management.DatabaseDesigner.ReadColumnSource(definition,order,"Total",false);
        Assert.Equal("Tables/Sales/Order.cs",column.Path);
        Assert.Equal(definition.Source.Files.Single(file=>file.Path==column.Path).Text,column.Text);
        Assert.Equal("public partial decimal Total{get;}",column.Text.Substring(column.Start,column.Length));
    }

    [Fact]public void SelectedTableAndRelationshipBuildFromTheirOwnDeclarations(){
        var definition=GeneratedTables();
        definition=definition with{Source=definition.Source with{Files=[..definition.Source.Files,
            new("Tables/Sales/Invoice.cs","namespace Generated.Tables.Sales; public partial struct Invoice{[global::Seamless.Database.Key] public partial int Id{get;}}") ]}};
        var foreignKey=new ForeignKeyDesign("FK_Order_Item","Item",["Id"],["Id"]);
        definition=Designer.ApplyRelationships(definition,"Sales.Order",[foreignKey]);
        var target=Assert.Single(Designer.Objects(definition),item=>item.Id=="Sales.Order"&&item.Kind=="Table");
        var compiler=new Seamless.Management.Server.RuntimeCompiler();
        var group=Designer.ReadObjectGroupSourceParts(definition,[target],compiler.CompileSchemaForCodeAssistance);
        Assert.Empty(group.Missing);
        var table=Designer.ReadTableSourceParts(definition,Designer.ReadObjectDefinition(definition,target),compiler.CompileSchemaForCodeAssistance);
        var relationship=Designer.ReadRelationshipSourceParts(definition,"Sales.Order",compiler.CompileSchemaForCodeAssistance);
        foreach(var parts in new[]{table,group.Parts,relationship}){
            var combined=Seamless.Management.Server.ExternalTransferService.CombineCSharpProjection(definition.Id,parts);
            Assert.Contains("struct Order",combined.Text);
            Assert.Contains("struct Item",combined.Text);
            Assert.DoesNotContain("struct Invoice",combined.Text);
            using var build=compiler.Compile(definition.Source with{Files=[new(combined.Path,combined.Text)]});
            Assert.True(build.AssemblyBytes.Length>0,string.Join("\n",build.Result.Diagnostics.Select(item=>item.Message)));
        }
    }

    [Fact]public void EditingAGeneratedTableChangesOnlyItsRowType(){
        var definition=GeneratedTables();
        var order=Seamless.Management.DatabaseDesigner.Read(definition,"Sales.Order");
        var edited=Seamless.Management.DatabaseDesigner.Apply(definition,order with{Columns=[..order.Columns,new("Note","string?",false)]});
        Assert.Contains("Note",edited.Source.Files.Single(file=>file.Path=="Tables/Sales/Order.cs").Text);
        // 表のプロパティは書かない(生成器が作る)。仮のファイルも利用者のソースに入らない。
        foreach(var file in edited.Source.Files.Where(file=>file.Path!="Tables/Sales/Order.cs")){
            Assert.Equal(definition.Source.Files.Single(original=>original.Path==file.Path).Text,file.Text);
        }
        Assert.DoesNotContain(edited.Source.Files,file=>file.Path.StartsWith("<",StringComparison.Ordinal));
        var read=Seamless.Management.DatabaseDesigner.Read(edited,"Sales.Order");
        Assert.Equal(["Id","Total","Note"],read.Columns.Select(column=>column.Name).ToArray());
    }

    [Fact]public void RenamingOrMovingAGeneratedTableIsRejectedExplicitly(){
        var definition=GeneratedTables();
        var order=Seamless.Management.DatabaseDesigner.Read(definition,"Sales.Order");
        Assert.Equal("Unsupported",Assert.Throws<ManagementException>(()=>Seamless.Management.DatabaseDesigner.Apply(definition,order with{Name="Order2"})).Code);
        Assert.Equal("Unsupported",Assert.Throws<ManagementException>(()=>Seamless.Management.DatabaseDesigner.Apply(definition,order with{Schema=""})).Code);
        // 外部キーは行型の列に書くので、行型だけで宣言した表にも付けられる。
        var relation=new ForeignKeyDesign("FK_Order_Item","Item",["Id"],["Id"]);
        var related=Seamless.Management.DatabaseDesigner.Apply(definition,order with{ForeignKeys=[relation]});
        Assert.Equal("FK_Order_Item",Assert.Single(Seamless.Management.DatabaseDesigner.Read(related,"Sales.Order").ForeignKeys).Name);
    }

    [Fact]public void RelationshipEditorWritesTheForeignKeyOnTheGeneratedRowColumn(){
        var definition=GeneratedTables();
        var relation=new ForeignKeyDesign("FK_Order_Item","Item",["Id"],["Id"]);
        var edited=Seamless.Management.DatabaseDesigner.ApplyRelationships(definition,"Sales.Order",[relation]);
        // 外部キーは子の行型の列に書く。名前が自動の名前(FK_Order_Item_Id)と違うので Name= を残す。ほかのファイルは変えない。
        Assert.Contains("[global::Seamless.Database.ForeignKey<global::Generated.Tables.Item>(Name=\"FK_Order_Item\")]",edited.Source.Files.Single(file=>file.Path=="Tables/Sales/Order.cs").Text,StringComparison.Ordinal);
        foreach(var file in edited.Source.Files.Where(file=>file.Path!="Tables/Sales/Order.cs")){
            Assert.Equal(definition.Source.Files.Single(original=>original.Path==file.Path).Text,file.Text);
        }
        var read=Assert.Single(Seamless.Management.DatabaseDesigner.ReadTables(edited,out _).Single(table=>table.Path=="Sales.Order").ForeignKeys);
        Assert.Equal(("FK_Order_Item","Item"),(read.Name,read.ReferencedTable));
        Assert.Equal(["Id"],read.Columns);
        Assert.Equal(["Id"],read.ReferencedColumns);
        var compiler=new Seamless.Management.Server.RuntimeCompiler();
        Assert.DoesNotContain(compiler.CompileSchemaForEditing(edited.Source).GetDiagnostics(),diagnostic=>diagnostic.Severity==Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        var removed=Seamless.Management.DatabaseDesigner.ApplyRelationships(edited,"Sales.Order",[]);
        Assert.Empty(Seamless.Management.DatabaseDesigner.ReadTables(removed,out _).Single(table=>table.Path=="Sales.Order").ForeignKeys);
    }

    [Fact]public void GeneratedRelationsKeepTheirKindWhenDiagramPositionsAreSaved(){
        var original=GeneratedTables();
        var source=original.Source with{Files=original.Source.Files.Select(file=>file with{
            Text=file.Text.Replace("namespace Generated.Tables","namespace Generated.Relations",StringComparison.Ordinal)
        }).ToArray()};
        var definition=original with{Source=source};
        foreach(var id in new[]{"Item","Sales.Order","Keyless"}){
            Assert.True(Designer.Objects(definition).Single(item=>item.Id==id).UsesRelation);
            Assert.True(Assert.Single(Designer.ReadRelationshipModel(definition).Tables,table=>table.Path==id).UsesRelation);
            definition=Designer.ApplyRelationshipPosition(definition,id,210,120);
            Assert.True(Designer.Objects(definition).Single(item=>item.Id==id).UsesRelation);
            Assert.Equal((210,120),Designer.ReadRelationshipModel(definition).Positions[id]);
        }
        var compiler=new Seamless.Management.Server.RuntimeCompiler();
        Assert.DoesNotContain(compiler.CompileSchemaForEditing(definition.Source).GetDiagnostics(),d=>d.Severity==Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
    }

    [Fact]public void RelationshipViewsReuseTheCurrentDefinitionAndReadEditsSeparately(){
        var definition=GeneratedTables();
        var original=Seamless.Management.DatabaseDesigner.ReadRelationshipModel(definition);
        Assert.Same(original,Seamless.Management.DatabaseDesigner.ReadRelationshipModel(definition));
        var relation=new ForeignKeyDesign("FK_Order_Item","Item",["Id"],["Id"]);
        var edited=Seamless.Management.DatabaseDesigner.ApplyRelationships(definition,"Sales.Order",[relation]);
        var updated=Seamless.Management.DatabaseDesigner.ReadRelationshipModel(edited);
        Assert.Same(updated,Seamless.Management.DatabaseDesigner.ReadRelationshipModel(edited));
        Assert.Empty(original.Tables.Single(table=>table.Path=="Sales.Order").ForeignKeys);
        Assert.Equal(relation.Name,Assert.Single(updated.Tables.Single(table=>table.Path=="Sales.Order").ForeignKeys).Name);
    }

    [Fact]public void DiagramPositionRoundTripsInSourceAndFollowsTableRename(){
        var definition=GeneratedTables();
        var moved=Seamless.Management.DatabaseDesigner.ApplyRelationshipPosition(definition,"Sales.Order",210,120);
        var legacy=moved with{Source=moved.Source with{Files=moved.Source.Files.Select(file=>file with{
            Text=System.Text.RegularExpressions.Regex.Replace(file.Text,@"(RelationshipDiagramPosition\(210,120\)\])\r?\n[ \t]*","$1    ")
        }).ToArray()}};
        var movedAgain=Seamless.Management.DatabaseDesigner.ApplyRelationshipPosition(legacy,"Sales.Order",380,270);
        Assert.Equal(definition.Source.Files.Single(file=>file.Path=="Tables/Sales/Order.cs"),
            movedAgain.Source.Files.Single(file=>file.Path=="Tables/Sales/Order.cs"));
        Assert.Equal(definition.Migration,movedAgain.Migration);
        var positionSource=Assert.Single(movedAgain.Source.Files,file=>file.Text.Contains("RelationshipDiagramPosition(380,270)",StringComparison.Ordinal));
        Assert.Matches(@"RelationshipDiagramPosition\(380,270\)\]\r?\n[ \t]*(?:\[|public)",positionSource.Text);
        Assert.DoesNotContain(movedAgain.Source.Files,file=>file.Text.Contains("RelationshipDiagramPosition(210,120)",StringComparison.Ordinal));
        var renamed=Seamless.Management.DatabaseDesigner.RenameRelationshipTable(movedAgain,"Sales.Order","Purchases");
        Assert.Contains("Sales.Purchases",Seamless.Management.DatabaseDesigner.ReadTables(renamed,out _,out var positions).Select(table=>table.Path));
        Assert.DoesNotContain("Sales.Order",positions.Keys);
        Assert.Equal((380,270),positions["Sales.Purchases"]);
        Assert.DoesNotContain(new Seamless.Management.Server.RuntimeCompiler().CompileSchemaForEditing(renamed.Source).GetDiagnostics(),
            diagnostic=>diagnostic.Severity==Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
    }

    [Fact]public void RelationshipEditorReadsImportedKeysWithOriginalSqlNamesAndCustomTableGetter(){
        var definition=GeneratedTables();
        const string features="""new object?[]{new{Kind="ForeignKey",Definition=new{Name="FK_SQL",ReferencedSchema="dbo",ReferencedTable="Items SQL",Columns=new object?[]{new{Column="Item ID",ReferencedColumn="ID SQL"}}}}}""";
        var files=definition.Source.Files.Select(file=>file.Path switch{
            "Tables/Item.cs"=>file with{Text=file.Text.Replace("public partial struct","[global::Seamless.Database.SqlName(\"Items SQL\")] public partial struct")
                .Replace("struct Item{","struct Item{internal static readonly object?[] __SqlTableRules=new object?[]{}; ")
                .Replace("public partial int Id","[global::Seamless.Database.SqlName(\"ID SQL\")] public partial int Id")},
            "Tables/Sales/Order.cs"=>file with{Text=file.Text.Replace("public partial struct","[global::Seamless.Database.SqlName(\"Orders SQL\")] public partial struct")
                .Replace("struct Order{",$"struct Order{{internal static readonly object?[] __SqlTableRules={features}; ")
                .Replace("public partial int Id","[global::Seamless.Database.SqlName(\"Item ID\")] public partial int Id")},
            "Schemas/Sales.cs"=>file with{Text=file.Text.Insert(file.Text.LastIndexOf('}'),"""
                [global::Seamless.Database.SqlName("Orders SQL")]
                public global::Seamless.Database.Table<global::Generated.Keys.Sales.Order,global::Generated.Tables.Sales.Order> Order=>throw null!;
                """)},
            _=>file
        }).ToArray();
        var imported=definition with{Source=definition.Source with{Files=files}};
        var relation=Assert.Single(Seamless.Management.DatabaseDesigner.ReadTables(imported,out var originals).Single(table=>table.Path=="Sales.Order").ForeignKeys);
        Assert.Contains(("Sales.Order","FK_SQL"),originals);
        Assert.Equal("Item",relation.ReferencedTable);
        Assert.Equal(["Id"],relation.Columns);
        Assert.Equal(["Id"],relation.ReferencedColumns);
        var renamed=Seamless.Management.DatabaseDesigner.RenameRelationship(imported,"Sales.Order","FK_SQL","FK SQL renamed");
        var model=Seamless.Management.DatabaseDesigner.ReadRelationshipModel(renamed);
        var current=Assert.Single(model.Tables.Single(table=>table.Path=="Sales.Order").ForeignKeys);
        Assert.Contains(("Sales.Order","FK SQL renamed"),model.ImportedRelations);
        Assert.Equal("FK SQL renamed",current.Name);
        Assert.Equal(relation.ReferencedTable,current.ReferencedTable);
        Assert.Equal(relation.Columns,current.Columns);
        Assert.Equal(relation.ReferencedColumns,current.ReferencedColumns);
    }

    [Fact]public void RelationshipEditorReadsImportedCompositeKeyInItsDeclaredOrder(){
        var definition=GeneratedTables();
        const string features="""new object?[]{new{Kind="PrimaryKey",Definition=new{Columns=new object?[]{new{Name="Name SQL"},new{Name="Id"}}}}}""";
        var files=definition.Source.Files.Select(file=>file.Path=="Tables/Item.cs"?file with{Text=file.Text
            .Replace("public partial string Name",$"internal static readonly object?[] __SqlTableRules={features}; [global::Seamless.Database.Key,global::Seamless.Database.SqlName(\"Name SQL\")] public partial string Name")}:file).ToArray();
        var table=Seamless.Management.DatabaseDesigner.ReadTables(definition with{Source=definition.Source with{Files=files}},out _).Single(item=>item.Path=="Item");
        Assert.Equal(["Id","Name"],table.Columns.Select(column=>column.Name).ToArray());
        Assert.Equal(["Name","Id"],table.ImportedKeyOrder);
    }

    [Fact]public void RemovingAGeneratedTableRemovesItsRowType(){
        var definition=GeneratedTables();
        var removed=Seamless.Management.DatabaseDesigner.Remove(definition,"Item");
        Assert.DoesNotContain("Item",Seamless.Management.DatabaseDesigner.Tables(removed));
        Assert.DoesNotContain(removed.Source.Files,file=>file.Path=="Tables/Item.cs"||file.Text.Contains("struct Item",StringComparison.Ordinal));
    }

    // 設計器で作った表(手書きの表のプロパティ＋Tables の行の型)を消すと、行の型も消える。残すと DB の生成器が行の型から表を作り直し、表が消えない。
    // ほかの表と共有している行の型は消さない。
    [Fact]public void RemovingADesignedTableAlsoRemovesItsTablesRowType(){
        var definition=Seamless.Management.DatabaseDesigner.Empty("remove","Remove");
        definition=Seamless.Management.DatabaseDesigner.AddSchema(definition,"Sales");
        definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("DraftOnly","",[new("Id","int",true)],[]));
        definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("Customers","Sales",[new("Id","int",true),new("Name","string",false)],[]));
        var removed=Seamless.Management.DatabaseDesigner.Remove(definition,"DraftOnly");
        Assert.DoesNotContain("DraftOnly",Seamless.Management.DatabaseDesigner.Tables(removed));
        Assert.DoesNotContain(removed.Source.Files,file=>file.Text.Contains("struct DraftOnly",StringComparison.Ordinal));
        removed=Seamless.Management.DatabaseDesigner.Remove(removed,"Sales.Customers");
        Assert.Empty(Seamless.Management.DatabaseDesigner.Tables(removed));
        // 消した後も同じ名前で作り直せる(行の型が残っていない)。
        Assert.Contains("DraftOnly",Seamless.Management.DatabaseDesigner.Tables(Seamless.Management.DatabaseDesigner.Apply(removed,new("DraftOnly","",[new("Id","int",true)],[]))));
    }
}
