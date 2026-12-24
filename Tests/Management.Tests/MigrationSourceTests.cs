using Seamless.Management;
using Seamless.Management.Server;
namespace Management.Tests;
/// <summary>足りない移行コードのひな形と、版のフォルダーの取り合いを確かめる。</summary>
public sealed class MigrationSourceTests{
    private static readonly MigrationDraft Draft=new("dbo.Order","previous::@Shop.@Tables.@Order","global::@Shop.@Tables.@Order",["Name"],
        [new("Title","global::@System.@String?"),new("class","global::@System.@Nullable<global::@System.@Int32>"),new("Added","global::@System.@DateTime")]);
    private static DevelopmentProjects Projects(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root,"Shop.Migration"));
        return new(root,"Shop",Path.Combine(root,"Shop.slnx"));
    }
    [Fact]public void DraftLeavesTheValuesToTheAuthor(){
        var code=MigrationSource.Write("Shop",Draft);
        Assert.Contains("class dbo_OrderMigration:BaseMigration<previous::Shop.Tables.Order,global::Shop.Tables.Order>",code);
        Assert.Contains("Migration(in previous::Shop.Tables.Order from,out string? Title,out int? @class,out global::System.DateTime Added)",code);
        Assert.Contains("なくなる列: Name",code);
        Assert.DoesNotContain("default",code);
    }
    [Fact]public void ExistingFilesAreNeverOverwritten(){
        var projects=Projects();
        Assert.Equal(["dbo_OrderMigration.cs"],MigrationSource.Create(projects,[Draft]));
        var path=Path.Combine(projects.Root,"Shop.Migration","dbo_OrderMigration.cs");
        File.WriteAllText(path,"手で書いた内容");
        // 2つ目が新しい表でも、1つでもぶつかれば何も書かない。
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>MigrationSource.Create(projects,[Draft with{Table="dbo.New"},Draft])).Code);
        Assert.Equal("手で書いた内容",File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!));
        Assert.Equal("Unsupported",Assert.Throws<ManagementException>(()=>MigrationSource.Create(projects,[])).Code);
    }
    [Fact]public void OnlyOnePublicationRunsAtATime(){
        var generations=new SolutionGenerations(Projects().Root);
        using(GenerationFiles.Lock(generations)){
            Assert.Equal("Busy",Assert.Throws<ManagementException>(()=>GenerationFiles.Lock(generations)).Code);
        }
        using(GenerationFiles.Lock(generations)){}
    }
    [Fact]public void UnknownRequestItemsAreRefused(){
        using var document=System.Text.Json.JsonDocument.Parse("""{"revision":"1","table":"Items","moved":[1,2]}""");
        Assert.Equal("InvalidRequest",Assert.Throws<ManagementException>(()=>ManagementJson.ReadRequest<SchemaDiagramEdit>(document.RootElement)).Code);
    }
}
