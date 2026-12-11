using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Seamless.Management;

namespace Management.Tests;

public sealed class ManagedTableCompoundAssignments{
    [Fact]
    public void NewTablesRequireRelationDeclarationForAssignment(){
        var definition=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("compound","CompoundDb");
        definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("Items","",[new("Id","int",true)],[]));
        const string probe="""
            namespace CompoundDb{
                public static class Probe{
                    public static void Update(DatabaseContainer db,Tables.Items[] rows){
                        db.Items = db.Items.Union(rows);
                    }
                    public static void Update(DatabaseContainer.TypedTransaction tx,Tables.Items[] rows){
                        tx.Items += rows;
                        tx.Items -= rows;
                        tx.Items &= rows;
                    }
                    public static void Update(DatabaseContainer.ITransaction tx,Tables.Items[] rows){
                        tx.Items = tx.Items.Union(rows);
                    }
                }
            }
            """;
        var compiler=new Seamless.Management.Server.RuntimeCompiler();
        var table=Assert.Single(definition.Source.Files);
        using var tableResult=compiler.Compile(definition.Source with{Files=[table with{Text=table.Text+probe}]});
        Assert.Equal(5,tableResult.Result.Diagnostics.Count(item=>item.Code=="CS0200"));

        var legacy=table.Text.Replace("(row=>row.Key);}","(row=>row.Key);set=>throw new global::System.NotSupportedException();}",StringComparison.Ordinal);
        Assert.NotEqual(table.Text,legacy);
        using var legacyResult=compiler.Compile(definition.Source with{Files=[table with{Text=legacy+probe}]});
        Assert.Contains(legacyResult.Result.Diagnostics,item=>item.Code=="SDB008");
        Assert.Empty(legacyResult.AssemblyBytes);

        var current=Seamless.Management.DatabaseDesigner.Read(definition,"Items");
        definition=Seamless.Management.DatabaseDesigner.Apply(definition,current with{UsesRelation=true});
        var relation=Assert.Single(definition.Source.Files);
        using var relationResult=compiler.Compile(definition.Source with{Files=[relation with{Text=relation.Text+probe}]});
        Assert.DoesNotContain(relationResult.Result.Diagnostics,item=>item.Severity=="Error");
    }
    [Fact]
    public void CopyPreservesWriteModeAndRevertingADraftKeepsItsTrigger(){
        var definition=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("writemodes","WriteModes");
        definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("Items","",[new("Id","int",true)],[]));
        definition=Seamless.Management.DatabaseDesigner.Apply(definition,new TableDesign("Notes","",[new("Id","int",true)],[]){UsesRelation=true});
        definition=Seamless.Management.DatabaseDesigner.CopyTable(definition,"Items","Items_Copy");
        definition=Seamless.Management.DatabaseDesigner.CopyTable(definition,"Notes","Notes_Copy");
        Assert.False(Seamless.Management.DatabaseDesigner.Read(definition,"Items_Copy").UsesRelation);
        Assert.True(Seamless.Management.DatabaseDesigner.Read(definition,"Notes_Copy").UsesRelation);

        const string trigger="""
            namespace WriteModes.TableRules{
                internal static partial class Items{
                    private static class AfterInsert{
                        public static void Record(DatabaseContainer db,global::Seamless.Database.RowChanges<Tables.Items> changes){}
                    }
                }
            }
            """;
        var file=Assert.Single(definition.Source.Files);
        definition=definition with{Source=definition.Source with{Files=[file with{Text=file.Text+trigger}]}};
        var compiler=new Seamless.Management.Server.RuntimeCompiler();
        using var original=compiler.Compile(definition.Source);
        Assert.DoesNotContain(original.Result.Diagnostics,item=>item.Severity=="Error");

        var draft=Seamless.Management.DatabaseDesigner.Apply(definition,Seamless.Management.DatabaseDesigner.Read(definition,"Items") with{UsesRelation=true});
        Assert.Contains(trigger,Assert.Single(draft.Source.Files).Text,StringComparison.Ordinal);
        Assert.False(Seamless.Management.DatabaseDesigner.Read(definition,"Items").UsesRelation);
        using var invalid=compiler.Compile(draft.Source);
        Assert.Contains(invalid.Result.Diagnostics,item=>item.Severity=="Error"&&item.Message.Contains("DML トリガー",StringComparison.Ordinal));
        Assert.Empty(invalid.AssemblyBytes);

        draft=Seamless.Management.DatabaseDesigner.Apply(draft,Seamless.Management.DatabaseDesigner.Read(draft,"Items") with{UsesRelation=false});
        Assert.Contains(trigger,Assert.Single(draft.Source.Files).Text,StringComparison.Ordinal);
        using var restored=compiler.Compile(draft.Source);
        Assert.DoesNotContain(restored.Result.Diagnostics,item=>item.Severity=="Error");
    }
    [Fact]
    public void ImportedTriggerMetadataAlsoPreventsConversionToRelation(){
        var definition=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("importmode","ImportMode");
        definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("Items","",[new("Id","int",true)],[]));
        const string metadata=""""
            namespace ImportMode.Tables{
                public partial struct Items{
                    internal static readonly object?[] __SqlTableRules=new object?[]{new{Kind="Trigger",Definition=new{Name="AfterUpdate"}}};
                }
            }
            """";
        var file=Assert.Single(definition.Source.Files);
        definition=definition with{Source=definition.Source with{Files=[file with{Text=file.Text+metadata}]}};
        var draft=Seamless.Management.DatabaseDesigner.Apply(definition,Seamless.Management.DatabaseDesigner.Read(definition,"Items") with{UsesRelation=true});
        Assert.Contains(metadata,Assert.Single(draft.Source.Files).Text,StringComparison.Ordinal);
        using var invalid=new Seamless.Management.Server.RuntimeCompiler().Compile(draft.Source);
        Assert.Contains(invalid.Result.Diagnostics,item=>item.Code=="SDB006"&&item.Message.Contains("DML トリガー",StringComparison.Ordinal));
        Assert.Empty(invalid.AssemblyBytes);
    }

    [Fact]
    public void ImportedIdentityIsPreservedUntilExplicitlyRemovedFromTheRelationDraft(){
        var definition=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("identitymode","IdentityMode");
        definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("Items","",[new("Id","int",true),new("Value","int",false)],[]));
        const string identity="""new{Kind="Identity",Name="Id",IdentitySeed=31,IdentityIncrement=7}""";
        const string defaultValue="""new{Kind="Default",Name="Value",DefaultDefinition="(42)"}""";
        var file=Assert.Single(definition.Source.Files);
        var declaration="\nnamespace IdentityMode.Tables{public partial struct Items{internal static readonly object?[] __SqlTableRules=new object?[]{"+
            identity+","+defaultValue+"};}}";
        definition=definition with{Source=definition.Source with{Files=[file with{Text=file.Text+declaration}]}};
        var compiler=new Seamless.Management.Server.RuntimeCompiler();

        var draft=Seamless.Management.DatabaseDesigner.Apply(definition,Seamless.Management.DatabaseDesigner.Read(definition,"Items") with{UsesRelation=true});
        var draftFile=Assert.Single(draft.Source.Files);
        Assert.Contains(identity,draftFile.Text,StringComparison.Ordinal);
        Assert.False(Seamless.Management.DatabaseDesigner.Read(definition,"Items").UsesRelation);
        using var rejected=compiler.Compile(draft.Source);
        var error=Assert.Single(rejected.Result.Diagnostics,item=>item.Code=="SDB006");
        Assert.Contains("Items",error.Message,StringComparison.Ordinal);
        Assert.Contains("'Id'",error.Message,StringComparison.Ordinal);
        Assert.Contains("IDENTITY",error.Message,StringComparison.Ordinal);
        Assert.Empty(rejected.AssemblyBytes);

        var restored=Seamless.Management.DatabaseDesigner.Apply(draft,Seamless.Management.DatabaseDesigner.Read(draft,"Items") with{UsesRelation=false});
        Assert.Contains(identity,Assert.Single(restored.Source.Files).Text,StringComparison.Ordinal);
        using var restoredBuild=compiler.Compile(restored.Source);
        Assert.DoesNotContain(restoredBuild.Result.Diagnostics,item=>item.Severity=="Error");

        var cleared=draftFile with{Text=draftFile.Text.Replace(identity+",","",StringComparison.Ordinal)};
        Assert.Contains(defaultValue,cleared.Text,StringComparison.Ordinal);
        using var published=compiler.Compile(draft.Source with{Files=[cleared]});
        Assert.DoesNotContain(published.Result.Diagnostics,item=>item.Severity=="Error");
        Assert.NotEmpty(published.AssemblyBytes);
    }
}

// 設計器の入力の検査：名前 Database は入口の Database と重なるので使えない(DB生成器の SDB002 と同じ)。
// ビュー・関数の本体は return 文1つ(式1つ)。新しく作るときの仮の本体(throw 文1つ)は認める。
// 設計：Document/refactoring-designs/20261115-Managerの設計と実装の照合.md の M5・M6。
public sealed partial class DatabaseDesigner{
    [Fact]
    public void ManagedDatabasesKeepTheirDeclarationsInOneNamedFile(){
        foreach(var name in new[]{"db1","db2"}){
            var definition=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase(name,name);
            definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("Items","Catalog",[new("Id","int",true)],[]));
            definition=Seamless.Management.DatabaseDesigner.CreateStarterView(definition,"ItemsView","",row=>"return global::Seamless.Linq.Set.Empty<"+row+">();");
            definition=Seamless.Management.DatabaseDesigner.ApplyQuery(definition,new("Find","",DatabaseQueryKind.ScalarFunction,[],[],"int","return 1;"));
            var file=Assert.Single(definition.Source.Files);
            Assert.Equal(name+".cs",file.Path);
            Assert.Equal(name+".DatabaseContainer",definition.EntryType);
            Assert.Contains("Catalog.Items",Seamless.Management.DatabaseDesigner.Tables(definition));
            var withProcedureReceiver=file with{Text=file.Text+$$"""
                namespace {{name}}.Procedures{
                    public static class UpdateProcedures{
                        extension(global::{{name}}.DatabaseContainer.ITransaction transaction){
                            public void InsertItem(global::{{name}}.Tables.Catalog_Items row){
                                transaction.Catalog.Database.Catalog.Items.Insert(row);
                            }
                        }
                    }
                }
                """};
            using var compiled=new Seamless.Management.Server.RuntimeCompiler().Compile(definition.Source with{Files=[withProcedureReceiver]});
            Assert.DoesNotContain(compiled.Result.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
            var renamed=Seamless.Management.DatabaseDesigner.PrepareManagedDatabase(definition,"Renamed");
            Assert.Equal("Renamed.cs",Assert.Single(renamed.Source.Files).Path);
            using var renamedBuild=new Seamless.Management.Server.RuntimeCompiler().Compile(renamed.Source);
            Assert.DoesNotContain(renamedBuild.Result.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
            var recreated=Seamless.Management.DatabaseDesigner.RemoveQuery(definition,"ItemsView");
            recreated=Seamless.Management.DatabaseDesigner.CreateStarterView(recreated,"ItemsView","",row=>"return global::Seamless.Linq.Set.Empty<"+row+">();");
            Assert.Equal(name+".cs",Assert.Single(recreated.Source.Files).Path);
        }
        var legacy=Seamless.Management.DatabaseDesigner.Empty("legacy","222");
        legacy=Seamless.Management.DatabaseDesigner.Apply(legacy,new("Rows","",[new("Id","int",true)],[]));
        var converted=Seamless.Management.DatabaseDesigner.PrepareManagedDatabase(legacy,"Migrated");
        Assert.Equal("Migrated.cs",Assert.Single(converted.Source.Files).Path);
        Assert.Equal(new[]{"Rows"},Seamless.Management.DatabaseDesigner.Tables(converted));
        Assert.False(Seamless.Management.DatabaseDesigner.IsManagedDatabaseName("222"));
        Assert.False(Seamless.Management.DatabaseDesigner.IsManagedDatabaseName("CON"));
        Assert.False(Seamless.Management.DatabaseDesigner.IsManagedDatabaseName("class"));
    }
    [Fact]
    public void DatabaseSourceShowsTheWholeFileAndTableSourceKeepsItsDeclarationContexts(){
        var definition=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("preview","Preview");
        definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("Rows","",[new("Id","int",true)],[]));
        definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("Other","",[new("Id","int",true)],[]));
        definition=Seamless.Management.DatabaseDesigner.CreateStarterView(definition,"ListRows","",row=>"return global::Seamless.Linq.Set.Empty<"+row+">();");
        var file=Assert.Single(definition.Source.Files);
        var complete=Assert.Single(Seamless.Management.DatabaseDesigner.ReadStructureClassParts(definition,null)).Text;
        var databaseScope=Assert.Single(SyntaxFactory.ParseCompilationUnit(complete).Members.OfType<NamespaceDeclarationSyntax>(),scope=>scope.Name.ToString()=="Preview");
        var allTables=Assert.Single(databaseScope.Members.OfType<NamespaceDeclarationSyntax>(),scope=>scope.Name.ToString()=="Tables");
        Assert.Equal(new[]{"Rows","Other"},allTables.Members.OfType<StructDeclarationSyntax>().Select(row=>row.Identifier.ValueText));
        Assert.Contains("ListRows",complete);
        Assert.Equal(file.Text,Assert.Single(definition.Source.Files).Text);
        var target=Seamless.Management.DatabaseDesigner.Objects(definition).Single(item=>item.Kind=="Table"&&item.Id=="Rows");
        var design=Seamless.Management.DatabaseDesigner.ReadObjectDefinition(definition,target);
        var preview=Assert.Single(Seamless.Management.DatabaseDesigner.ReadTableSourceParts(definition.Source,design)).Text;
        var previewScope=Assert.IsType<NamespaceDeclarationSyntax>(Assert.Single(SyntaxFactory.ParseCompilationUnit(preview).Members));
        Assert.Equal("Preview",previewScope.Name.ToString());
        var databaseClass=Assert.Single(previewScope.Members.OfType<ClassDeclarationSyntax>());
        Assert.Equal("DatabaseContainer",databaseClass.Identifier.ValueText);
        Assert.Equal("Rows",Assert.Single(databaseClass.Members.OfType<PropertyDeclarationSyntax>()).Identifier.ValueText);
        var selectedTables=Assert.Single(previewScope.Members.OfType<NamespaceDeclarationSyntax>());
        Assert.Equal("Tables",selectedTables.Name.ToString());
        Assert.Equal("Rows",Assert.IsType<StructDeclarationSyntax>(Assert.Single(selectedTables.Members)).Identifier.ValueText);
        Assert.Contains("row.Key",preview);
        Assert.DoesNotContain("Other",preview);
        Assert.DoesNotContain("ListRows",preview);

        var property=Assert.Single(design.Parts,part=>part.Role=="Member");
        var generated=definition with{Source=definition.Source with{Files=[file with{Text=file.Text.Remove(property.Start,property.Length)}]}};
        var generatedDesign=Seamless.Management.DatabaseDesigner.ReadObjectDefinition(generated,target);
        var authored=Assert.Single(Seamless.Management.DatabaseDesigner.ReadTableSourceParts(generated.Source,generatedDesign)).Text;
        Assert.Contains("struct Rows",authored);
        Assert.DoesNotContain("throw null!",authored);
    }

    [Fact]
    public void PublishedSqlImportSourceShowsDeclarationsFromEveryLegacyFile(){
        const string root="""
            // <auto-generated/>
            #nullable enable
            #pragma warning disable CS8981
            namespace Legacy {
            public sealed partial class DatabaseContainer {
            public const string GeneratedSchemaFingerprint="test";
            }
            }
            """;
        const string query="""
            #nullable enable
            #pragma warning disable CS8981
            namespace Legacy;
            public sealed partial class DatabaseContainer {
            public int Compute()=>23;
            }
            """;
        var definition=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("legacy-preview","Legacy");
        definition=definition with{
            EntryType="Legacy.DatabaseContainer",
            Source=definition.Source with{Files=[new("Legacy.cs",root),new("Queries/Compute.cs",query)]}
        };
        var displayed=Assert.Single(Seamless.Management.Server.ExternalTransferService.ReadDatabaseSourceForDisplay(definition));
        Assert.Equal("Legacy.cs",displayed.Path);
        Assert.Contains("public int Compute()=>23;",displayed.Text);
        Assert.DoesNotContain("// <auto-generated/>",displayed.Text);
        var document=new Seamless.Management.Components.文書状態(
            new("legacy-preview","Legacy","legacy-preview",1,"",false),
            new(definition,1,"owner",DateTimeOffset.UnixEpoch),null);
        var consolidated=Seamless.Management.Server.ExternalTransferService.PrepareImportedDefinition(definition);
        var single=Assert.Single(consolidated.Source.Files);
        Assert.False(Seamless.Management.Server.ManagementStore.IsPlainDatabase(consolidated));
        document.下書き定義を変更(consolidated with{Source=consolidated.Source with{
            Files=[single with{Text=single.Text.Replace("Compute()=>23","Compute()=>24",StringComparison.Ordinal)}]
        }});
        var baseline=Assert.Single(document.比較元ソース()!.Files);
        Assert.Equal("Legacy.cs",baseline.Path);
        Assert.Contains("public int Compute()=>23;",baseline.Text);
        Assert.Equal(single.Text,baseline.Text);
        Assert.Contains("public int Compute()=>24;",Assert.Single(document.定義.Source.Files).Text);
        Assert.Equal(new[]{"Legacy.cs","Queries/Compute.cs"},definition.Source.Files.Select(file=>file.Path));
    }

    [Fact]
    public void DatabaseSourcePreviewFormatsOldWhitespaceAndPreservesTheStoredText(){
        const string original="""
            namespace Aa{
            // Keep this comment
            public sealed partial class DatabaseContainer{
            public string Sample=>"  a  b  ";

            public int t0=>0;


            public int t1=>1;
            }
            }
            """;
        var definition=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("format","Aa");
        definition=definition with{Source=definition.Source with{Files=[new("Aa.cs",original)]}};
        var preview=Assert.Single(Seamless.Management.DatabaseDesigner.ReadStructureClassParts(definition,null)).Text;
        Assert.Contains("\n    public sealed partial class DatabaseContainer{",preview);
        Assert.Contains("\n        public int t0=>0;\n        public int t1=>1;",preview);
        Assert.Contains("""public string Sample=>"  a  b  ";""",preview);
        Assert.Contains("// Keep this comment",preview);
        Assert.DoesNotContain("\n\n",preview);
        Assert.Equal(original,Assert.Single(definition.Source.Files).Text);

        var directive="#if KEEP\n"+original+"\n#endif\n";
        var conditional=definition with{Source=definition.Source with{Files=[new("Aa.cs",directive)],Defines=["KEEP"]}};
        Assert.Equal(directive,Assert.Single(Seamless.Management.DatabaseDesigner.ReadStructureClassParts(conditional,null)).Text);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void ManagerAppendsGeneratedMembersWithLocalIndentationAndLineEndings(string newline){
        var definition=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("append","Aa");
        var file=Assert.Single(definition.Source.Files);
        var suffix="        // Keep the spaces  \n        private const string Example=\"  a  b  \";\n        #if KEEP\n        private const int Conditional=1;\n        #endif\n";
        var text=file.Text.Replace("    }",suffix+"\n    }",StringComparison.Ordinal).ReplaceLineEndings(newline);
        definition=definition with{Source=definition.Source with{Files=[file with{Text=text}],Defines=["KEEP"]}};
        definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("t0","",[new("Id","int",true)],[]));
        definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("t1","",[new("Id","int",true)],[]));
        definition=Seamless.Management.DatabaseDesigner.AddSchema(definition,"Catalog");
        definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("Items","Catalog",[new("Id","int",true)],[]));

        var stored=Assert.Single(definition.Source.Files).Text;
        var normalized=stored.ReplaceLineEndings("\n");
        Assert.Contains(suffix,normalized);
        Assert.Contains("#endif\n        public global::",normalized);
        Assert.Contains(" t0{get=>this.Table<",normalized);
        Assert.Contains(" t1{get=>this.Table<",normalized);
        Assert.Contains("(row=>row.Key);}\n        public global::Seamless.Database.Table<global::Aa.Keys.t1",normalized);
        Assert.Contains("        public global::Aa.Schemas.Catalog Catalog=>new(this);\n    }",normalized);
        // スキーマ型は DB の名前空間の内側の namespace Schemas に置くので、表のプロパティは1段深い。
        Assert.Contains("\n            public global::Seamless.Database.Table<global::Aa.Keys.Catalog_Items",normalized);
        Assert.Equal(normalized.ReplaceLineEndings(newline),stored);
    }

    [Fact]public void TheNameDatabaseIsRejectedForTablesSchemasViewsAndFunctions(){
        var definition=Seamless.Management.DatabaseDesigner.Empty("names","Names");
        Assert.Equal("Validation",Assert.Throws<ManagementException>(()=>Seamless.Management.DatabaseDesigner.Apply(definition,new("Database","",[new("Id","int",true)],[]))).Code);
        Assert.Equal("Validation",Assert.Throws<ManagementException>(()=>Seamless.Management.DatabaseDesigner.Apply(definition,new("Items","Database",[new("Id","int",true)],[]))).Code);
        Assert.Equal("Validation",Assert.Throws<ManagementException>(()=>Seamless.Management.DatabaseDesigner.AddSchema(definition,"Database")).Code);
        definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("Items","",[new("Id","int",true)],[]));
        Assert.Equal("Validation",Assert.Throws<ManagementException>(()=>Seamless.Management.DatabaseDesigner.ApplyQuery(definition,
            new("Database","",DatabaseQueryKind.ScalarFunction,[],[],"int","return 1;"))).Code);
    }

    [Fact]public void ViewAndFunctionBodiesMustBeASingleReturn(){
        var definition=Seamless.Management.DatabaseDesigner.Apply(Seamless.Management.DatabaseDesigner.Empty("bodies","Bodies"),new("Items","",[new("Id","int",true)],[]));
        var twoStatements=new QueryDesign("Count","",DatabaseQueryKind.ScalarFunction,[],[],"int","var items=q.Database.Items;\nreturn items.Count;");
        Assert.Equal("Validation",Assert.Throws<ManagementException>(()=>Seamless.Management.DatabaseDesigner.ApplyQuery(definition,twoStatements)).Code);
        // return 文1つは、ルートからたどる書き方でも短い書き方でも受け付ける。
        Seamless.Management.DatabaseDesigner.ApplyQuery(definition,twoStatements with{Body="return q.Database.Items.Count;"});
        Seamless.Management.DatabaseDesigner.ApplyQuery(definition,twoStatements with{Name="Count2",Body="return q.Items.Count;"});
        // 新しく作るときの仮の本体。
        Seamless.Management.DatabaseDesigner.ApplyQuery(definition,twoStatements with{Name="Draft",Body="throw new global::System.NotSupportedException();"});
    }
}
