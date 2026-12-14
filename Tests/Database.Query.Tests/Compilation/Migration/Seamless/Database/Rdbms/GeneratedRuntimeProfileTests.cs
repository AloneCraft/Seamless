using RdbmsApi=global::Seamless.Database.Rdbms;

namespace Test.Seamless.Database.Rdbms;

public sealed class GeneratedRuntimeProfileTests{
    [Fact]
    public void ImportedContainerAndItsAdditionalMembersShareOneDeclaration(){
        var source=RdbmsApi.CSharpDatabaseGenerator.CombineImportedFiles([
            new("Db.cs","namespace Db{public sealed partial class DatabaseContainer:Base{public DatabaseContainer(){}}}"),
            new("Queries/SourceDefinitions.cs","namespace Db; public sealed partial class DatabaseContainer{internal static int AdditionalMember;}"),
            new("Other.cs","namespace Db.Other; public partial class DatabaseContainer{}")]);
        var unit=Microsoft.CodeAnalysis.CSharp.SyntaxFactory.ParseCompilationUnit(source);
        Assert.False(unit.ContainsDiagnostics);
        var root=Assert.IsType<Microsoft.CodeAnalysis.CSharp.Syntax.NamespaceDeclarationSyntax>(Assert.Single(unit.Members));
        var container=Assert.Single(root.Members.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax>());
        Assert.Equal("Base",Assert.Single(container.BaseList!.Types).Type.ToString());
        Assert.Equal(2,container.Members.Count);
        var other=Assert.Single(root.Members.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.NamespaceDeclarationSyntax>());
        Assert.Single(other.Members);
    }

    [Fact]
    public void ImportedNamespacesAreEmittedOnceInFirstAppearanceOrder(){
        var source=RdbmsApi.CSharpDatabaseGenerator.CombineImportedFiles([
            new("A.cs","using global::System; namespace Db.Tables; public class A{}"),
            new("V.cs","namespace Db.Views; public class V{}"),
            new("B.cs","namespace Db.Tables{public class B{}}")]);
        var unit=Microsoft.CodeAnalysis.CSharp.SyntaxFactory.ParseCompilationUnit(source);
        Assert.False(unit.ContainsDiagnostics);
        var root=Assert.IsType<Microsoft.CodeAnalysis.CSharp.Syntax.NamespaceDeclarationSyntax>(Assert.Single(unit.Members));
        Assert.Equal("Db",root.Name.ToString());
        var blocks=root.Members.Cast<Microsoft.CodeAnalysis.CSharp.Syntax.NamespaceDeclarationSyntax>().ToArray();
        Assert.Equal(new[]{"Tables","Views"},blocks.Select(block=>block.Name.ToString()));
        Assert.Equal("global::System",Assert.Single(blocks[0].Usings).Name!.ToString());
        Assert.Equal(new[]{"A","B"},blocks[0].Members.Cast<Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax>().Select(type=>type.Identifier.ValueText));
    }

    [Fact,Trait("Category","Unit")]
    public void RuntimeProfileKeepsLegacyOutputAndSeparatesIdentity(){
        var integer=new RdbmsApi.DatabaseType(RdbmsApi.DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var column=new RdbmsApi.ColumnCatalog(0,"id",integer,false);
        var catalog=new RdbmsApi.DatabaseCatalog("class",[new RdbmsApi.SchemaCatalog("dbo",[new RdbmsApi.TableCatalog("Item",[column],new RdbmsApi.PrimaryKeyCatalog("pk",[new RdbmsApi.KeyColumnCatalog("id",false)]))],routines:[new("dbo","read",RdbmsApi.RoutineKind.ScalarFunction,integer,[],[],"SELECT 1",false,0,1)])]);
        var legacy=RdbmsApi.CSharpDatabaseGenerator.Generate(catalog);
        var same=RdbmsApi.CSharpDatabaseGenerator.Generate(catalog,false,false,false);
        Assert.Equal(legacy.Files,same.Files);Assert.Equal(legacy.SchemaFingerprint,same.SchemaFingerprint);Assert.Equal(legacy.DatabaseName,legacy.TypeNamespace);Assert.Null(legacy.RootNamespace);
        var runtime=RdbmsApi.CSharpDatabaseGenerator.Generate(catalog,false,false,true);
        Assert.EndsWith("_RuntimeSqlV1",runtime.DatabaseName);Assert.Equal("Seamless.Generated."+runtime.DatabaseName,runtime.TypeNamespace);Assert.NotEqual(legacy.SchemaFingerprint,runtime.SchemaFingerprint);
        var root=Assert.Single(runtime.Files,file=>file.RelativePath==runtime.DatabaseName+".cs").Content;
        Assert.Contains("RuntimeSqlDatabaseContainer",root);Assert.Contains(runtime.SchemaFingerprint,root);Assert.Contains("this.EnsureTablesCreated()",root);Assert.Contains("this.Dispose()",root);
        var binding=Assert.Single(runtime.Routines);Assert.Equal(runtime.TypeNamespace+".Extensions.dbo",binding.DeclaringTypeName);GeneratedRoutineBindingTests.AssertSourceContainsRoutine(root,binding);
        Assert.All(runtime.Files,file=>Assert.DoesNotContain("global::class.",file.Content));
        var oldManifest=new RdbmsApi.ComparisonDatabase(catalog.Name,legacy.DatabaseName,legacy.SchemaFingerprint,false,catalog,legacy.Tables);
        Assert.Equal(legacy.TypeFullName,oldManifest.TypeFullName);Assert.False(oldManifest.RuntimeSqlEnabled);
        var manifest=oldManifest with{GeneratedName=runtime.DatabaseName,GeneratedNamespace=runtime.TypeNamespace,RuntimeSqlEnabled=true};
        Assert.Equal(runtime.TypeFullName,manifest.TypeFullName);
        var json=global::System.Text.Json.JsonSerializer.Serialize(manifest,RdbmsApi.ComparisonGeneration.JsonOptions);var restored=global::System.Text.Json.JsonSerializer.Deserialize<RdbmsApi.ComparisonDatabase>(json,RdbmsApi.ComparisonGeneration.JsonOptions)!;Assert.Equal(manifest.TypeFullName,restored.TypeFullName);Assert.True(restored.RuntimeSqlEnabled);
    }
}
