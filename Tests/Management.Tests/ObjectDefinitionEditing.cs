using Seamless.Management;
using Designer=Seamless.Management.DatabaseDesigner;

namespace Management.Tests;

public sealed class ObjectDefinitionEditing{
    [Fact]public void ColumnDesignUsesTheGatewayTypeMappingAndKeepsTheSourceName(){
        var definition=Declared();
        var file=definition.Source.Files[0];
        var source=file.Text.Replace("string Title","[property:Seamless.Database.SqlName(\"source title\")]string Title,ColumnTag Tag,byte[] Data,int? Number",StringComparison.Ordinal)
            .Replace("public record struct Other","public enum ColumnTag{One} public record struct Other",StringComparison.Ordinal);
        var design=Designer.ReadObjectDefinition(definition with{Source=definition.Source with{Files=[file with{Text=source}]}},Target());
        Assert.Equal("source title",Assert.Single(design.Columns,column=>column.Name=="Title").SqlName);
        Assert.Equal("Tag",Assert.Single(design.Columns,column=>column.HasNoSqlMapping).Name);
    }
    [Fact]public void NullableColumnChangesStayInTheDraftAndRespectTheKey(){
        var definition=Declared();var target=Target();
        var baseline=Designer.ReadObjectDefinition(definition,target);
        var columns=baseline.Columns.Select(column=>column.Name=="Title"
            ?column with{Type=Designer.SetColumnNullability(column.Type,true),PrimaryKey=false}:column).ToArray();
        var edit=Designer.ApplyObjectStructure(definition,baseline,columns,[],baseline.ReturnType);
        Assert.True(edit.Succeeded);
        Assert.True(Assert.Single(Designer.ReadObjectDefinition(edit.Definition!,target).Columns,column=>column.Name=="Title").AllowsNull);
        Assert.Contains("string Title",definition.Source.Files[0].Text);
        Assert.Equal("int",Designer.SetColumnNullability("global::System.Nullable<int>",false));
        var nullableKey=columns.Select(column=>column.Name=="Id"?column with{Type="int?",PrimaryKey=true}:column).ToArray();
        Assert.Equal("Validation",Assert.Throws<ManagementException>(()=>Designer.ApplyObjectStructure(definition,baseline,nullableKey,[],baseline.ReturnType)).Code);
    }
    [Fact]public void DatabaseAndSchemaUseTheClassOfTheSelectedOwner(){
        // スキーマは1段だけ。入れ子のスキーマは受け付けない。
        Assert.Equal("Validation",Assert.Throws<ManagementException>(()=>Designer.Apply(Designer.Empty("db","DB"),new("Items","Sales.Archive",[new("Id","int",true)],[]))).Code);
        var definition=Designer.Apply(Designer.Empty("db","DB"),new("Items","Sales",[new("Id","int",true)],[]));
        var database=Assert.Single(Designer.ReadStructureClassParts(definition,null));
        Assert.Equal("Database.cs",database.Path);
        Assert.Contains("class DatabaseContainer",database.Text);
        var selection=Designer.ReadStructureClassParts(definition,"Sales");
        var entry=Assert.Single(selection,part=>part.Path==database.Path);
        Assert.Contains("global::DB.Schemas.Sales Sales",entry.Text);
        var schema=Assert.Single(selection,part=>part.Path=="Schemas/Sales.cs");
        Assert.Contains("class Sales(",schema.Text);
        Assert.Contains("namespace DB.Schemas",schema.Text);
        Assert.Contains("Items",schema.Text);
        Assert.DoesNotContain("class DatabaseContainer",schema.Text);
    }
    [Fact]public void RecordStructureEditsPreserveUsingNamespacesCommentsMethodsAndOtherObjects(){
        var definition=Declared();var target=Target();
        var baseline=Designer.ReadObjectDefinition(definition,target);
        Assert.Equal(new[]{"Id","Title"},baseline.Columns.Select(column=>column.Name));
        var columns=baseline.Columns.Select(column=>{if(column.Type=="int"){return column with{Type="long"};}return column;}).ToArray();
        var result=Designer.ApplyObjectStructure(definition,baseline,columns,[],baseline.ReturnType);
        Assert.True(result.Succeeded);var text=result.Definition!.Source.Files[0].Text;
        Assert.Contains("using System; // import",text);Assert.Contains("// row documentation",text);Assert.Contains("namespace Tables",text);
        Assert.Contains("public string Describe()=>Title;",text);Assert.Contains("public record struct Other(int Value);",text);Assert.Contains("long Id",text);
        Assert.Equal("Id",Assert.Single(result.Definition.Migration!.Tables).Columns[0].Source);
    }

    [Fact]public void PartialDeclarationsAreSelectableAndStructureChangesStayInTheirOriginalFiles(){
        var definition=Declared() with{Source=new("1",[
            new("Root.cs","namespace Sample{internal static partial class DatabaseGenerator;} namespace Sample.Tables{public partial struct Item{[Seamless.Database.Key] public int Id{get;init;} public string Describe()=>Id.ToString();}}"),
            new("More.cs","// file comment\nnamespace Sample.Tables{public partial struct Item{public string Title{get;init;}}}")
        ],[])};
        var design=Designer.ReadObjectDefinition(definition,Target());Assert.Equal(2,design.Parts.Length);
        var columns=design.Columns.Select(column=>{if(column.Name=="Title"){return column with{Type="string?"};}return column;}).ToArray();
        var result=Designer.ApplyObjectStructure(definition,design,columns,[],design.ReturnType);
        Assert.True(result.Succeeded);Assert.Equal(definition.Source.Files[0].Text,result.Definition!.Source.Files[0].Text);
        Assert.Contains("string? Title",result.Definition.Source.Files[1].Text);Assert.StartsWith("// file comment",result.Definition.Source.Files[1].Text);
    }

    [Fact]public void SourceEditsRebaseOtherTargetsAndRejectConcurrentChangesToTheSameTarget(){
        var definition=Declared();var baseline=Designer.ReadObjectDefinition(definition,Target());var part=Assert.Single(baseline.Parts);
        var replacement=part.Text.Replace("Describe()=>Title","Describe()=>Title.ToUpperInvariant()",StringComparison.Ordinal);
        var other=definition with{Source=definition.Source with{Files=[definition.Source.Files[0] with{Text=definition.Source.Files[0].Text.Replace("Other(int Value)","Other(long Value)",StringComparison.Ordinal)}]}};
        var applied=Designer.ApplyObjectSource(other,baseline,part.Id,replacement);Assert.True(applied.Succeeded);
        Assert.Contains("Other(long Value)",applied.Definition!.Source.Files[0].Text);Assert.Contains("Title.ToUpperInvariant()",applied.Definition.Source.Files[0].Text);
        var conflict=definition with{Source=definition.Source with{Files=[definition.Source.Files[0] with{Text=definition.Source.Files[0].Text.Replace("Describe()=>Title","Describe()=>Title.Trim()",StringComparison.Ordinal)}]}};
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>Designer.ApplyObjectSource(conflict,baseline,part.Id,replacement)).Code);
    }

    [Fact]public void InvalidCSharpReturnsDiagnosticsAndLeavesTheDefinitionUntouched(){
        var definition=Declared();var baseline=Designer.ReadObjectDefinition(definition,Target());var part=Assert.Single(baseline.Parts);
        var result=Designer.ApplyObjectSource(definition,baseline,part.Id,"public record struct Item(");
        Assert.False(result.Succeeded);Assert.Null(result.Definition);Assert.NotEmpty(result.Diagnostics);
        Assert.Equal(Declared().Source.Files[0].Text,definition.Source.Files[0].Text);
    }

    [Fact]public void RegisteredQueryUsesItsEntryRatherThanTheSyntheticTreeIdentity(){
        var definition=new Definition("registered-id","DB",DefinitionKind.Query,"Queries.Api","Run",new("1",[new("Query.cs","namespace Queries{public record struct Result(int Id);public static class Api{public static Result Run(int id){return new(id);}}}")],[]));
        var target=new CatalogObject("registered:registered-id","registered-id","","RegisteredFunction","Queries.Result");
        var design=Designer.ReadObjectDefinition(definition,target);Assert.Contains(design.Parts,part=>part.Role=="Record");Assert.Contains(design.Parts,part=>part.Role=="Member");
        var result=Designer.ApplyObjectStructure(definition,design,design.Columns,[new("id","long")],design.ReturnType);
        Assert.True(result.Succeeded);Assert.Contains("Run(long id)",result.Definition!.Source.Files[0].Text);
    }

    [Fact]public void FunctionReturnTypeIsEditedThroughTheStructure(){
        var definition=Designer.Empty("db","DB");definition=Designer.ApplyQuery(definition,new("Amount","",DatabaseQueryKind.ScalarFunction,[],[],"int","return 1;"));
        var target=Designer.Objects(definition).Single(item=>item.Name=="Amount");var design=Designer.ReadObjectDefinition(definition,target);
        var edit=Designer.ApplyObjectStructure(definition,design,design.Columns,design.Parameters,"long");
        Assert.True(edit.Succeeded,string.Join(Environment.NewLine,edit.Diagnostics.Select(item=>item.Message)));
        Assert.Equal("long",Designer.ReadObjectDefinition(edit.Definition!,target).ReturnType);
    }
    [Fact]public void ReviewFormattingKeepsTheDiagnosticOnTheSameToken(){
        const string source="namespace DB{\r\n    public partial struct Row{\r\n        [global::Seamless.Database.Key]        public partial int Id{get;}\r\n\r\npublic int Find()=>Id.vKey;\r\n}\r\n}\r\n";
        var display=Designer.FormatCompactSource(source);
        Assert.Contains("[global::Seamless.Database.Key]\n        public partial int Id",display);
        Assert.Contains("\n        public int Find()=>Id.vKey;",display);
        Assert.DoesNotContain("\n\n",display);
        var position=source.IndexOf("vKey",StringComparison.Ordinal);
        var mapped=Designer.FormattedPositions(source,display,[position,position+3]);
        Assert.Equal("vKey",display[mapped[0]..(mapped[1]+1)]);
    }
    private static CatalogObject Target()=>new("Item","Item","","Table","global::Sample.Tables.Item");
    private static Definition Declared()=>new("db","DB",DefinitionKind.Database,"Sample.Container","",new("1",[new("Definition.cs","using System; // import\nnamespace Sample{internal static partial class DatabaseGenerator;namespace Tables{\n// row documentation\npublic partial record struct Item(int Id,string Title){public string Describe()=>Title;}\npublic record struct Other(int Value);}}")],[]));
}
