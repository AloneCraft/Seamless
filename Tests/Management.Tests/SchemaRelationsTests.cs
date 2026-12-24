using System.Text;
using Seamless.Management;
using Seamless.Management.Server;
namespace Management.Tests;

/// <summary>関係図での編集が、Schema プロジェクトの C# の必要な所だけを変えることを確かめる。</summary>
public sealed class SchemaRelationsTests{
    private const string Database="""
        using Seamless.Database;
        namespace Shop{
        internal static partial class DatabaseGenerator;
        public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options);
        }
        """;
    private const string Parents="""
        using Seamless.Database;
        namespace Shop.Tables;
        // 親の表
        public partial struct Parents{[Key] public partial int Id{get;} public partial string Name{get;}}
        """;
    private const string Children="""
        using Seamless.Database;
        namespace Shop.Tables;
        // 子の表
        public partial struct Children{
            [Key] public partial int Id{get;}
            // 親の番号
            public partial int ParentId{get;}
            public partial string Name{get;}
        }
        """;
    // 同じ外部キーが、列の属性と規則の一覧の両方にある形(SQL Server からの取り込みで作られる)。
    private const string Imported="""
        using Seamless.Database;
        namespace Shop.Tables;
        public partial struct Children{
            [Key] public partial int Id{get;}
            [ForeignKey<Parents>] public partial int ParentId{get;}
            internal static readonly TableForeignKey[] ForeignKeyRules=[new TableForeignKey<Parents>(){Name="FK_Import",Columns=[new(nameof(ParentId),nameof(Parents.Id))]}];
        }
        """;
    private static readonly ForeignKeyDesign Relation=new("FK_Children_Parents","Parents",["ParentId"],["Id"]);

    [Fact]
    public async Task AddingAndRemovingARelationChangesOnlyTheChildFile(){
        var (projects,folder)=Create(Children);
        var before=Read(folder);
        var opened=await SchemaRelations.ReadAsync(projects,CancellationToken.None);
        Assert.Equal(["Children","Parents"],opened.Tables.Select(static table=>table.Path).Order(StringComparer.Ordinal));
        Assert.All(opened.Tables,static table=>{Assert.Null(table.X);Assert.Null(table.Y);Assert.Empty(table.Relations);});
        var added=await SchemaRelations.EditAsync(projects,new(opened.Revision,"Children",Add:Relation),CancellationToken.None);
        var relation=Assert.Single(Table(added,"Children").Relations);
        Assert.Equal(("Parents","ParentId","Id",null),(relation.ReferencedTable,Assert.Single(relation.Columns),Assert.Single(relation.ReferencedColumns),relation.Problem));
        Assert.NotEqual(opened.Revision,added.Revision);
        var after=Read(folder);
        Assert.Equal(before.Keys.Order(StringComparer.Ordinal),after.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["Children.cs"],after.Where(file=>!file.Value.AsSpan().SequenceEqual(before[file.Key])).Select(static file=>file.Key));
        // 子の表は BOM 付き、ほかは BOM 無しで作ってある。
        Assert.True(after["Children.cs"].AsSpan().StartsWith(Encoding.UTF8.Preamble));
        var text=Encoding.UTF8.GetString(after["Children.cs"]);
        Assert.Contains("ForeignKey<",text,StringComparison.Ordinal);
        Assert.Contains("// 親の番号",text,StringComparison.Ordinal);
        await SchemaRelations.EditAsync(projects,new(added.Revision,"Children",Remove:relation.Name),CancellationToken.None);
        Assert.Equal(before["Children.cs"],Read(folder)["Children.cs"]);
    }

    [Fact]
    public async Task MovingATableStoresItsLatestPosition(){
        var (projects,folder)=Create(Children);
        var before=Read(folder);
        var revision=(await SchemaRelations.ReadAsync(projects,CancellationToken.None)).Revision;
        foreach(var (x,y) in new[]{(120,40),(8,900)}){
            var moved=await SchemaRelations.EditAsync(projects,new(revision,"Parents",Move:[x,y]),CancellationToken.None);
            var table=Table(moved,"Parents");
            Assert.Equal((x,y),(table.X,table.Y));
            Assert.Null(Table(moved,"Children").X);
            revision=moved.Revision;
        }
        // 位置は DB のクラスの表のプロパティに書く。行の型のファイルは変えない。
        var after=Read(folder);
        Assert.Equal(["Db.cs"],after.Where(file=>!file.Value.AsSpan().SequenceEqual(before[file.Key])).Select(static file=>file.Key));
        Assert.False(after["Db.cs"].AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.Equal(1,Encoding.UTF8.GetString(after["Db.cs"]).Split("RelationshipDiagramPosition").Length-1);
    }

    [Fact]
    public async Task RejectedEditsLeaveEverySourceFileUnchanged(){
        var (projects,folder)=Create(Children);
        var opened=await SchemaRelations.ReadAsync(projects,CancellationToken.None);
        var added=await SchemaRelations.EditAsync(projects,new(opened.Revision,"Children",Add:Relation),CancellationToken.None);
        var name=Assert.Single(Table(added,"Children").Relations).Name;
        var before=Read(folder);
        var current=added.Revision;
        foreach(var (code,edit) in new (string Code,SchemaDiagramEdit Edit)[]{
            // 図を読んだ後にソースが変わっている。
            ("Conflict",new(opened.Revision,"Parents",Move:[1,2])),
            // 同じ名前、同じ列の外部キーがもうある。
            ("Conflict",new(current,"Children",Add:Relation with{Name=name})),
            ("Conflict",new(current,"Children",Add:Relation with{Name="FK_Other"})),
            ("Validation",new(current,"Children",Add:new("FK_Type","Parents",["Name"],["Id"]))),
            ("Validation",new(current,"Children",Add:new("FK_Missing","Nothing",["ParentId"],["Id"]))),
            ("Validation",new(current,"Parents",Move:[-1,2])),
            ("NotFound",new(current,"Children",Remove:"FK_Nothing")),
            ("NotFound",new(current,"Nothing",Remove:name)),
            // 変更が無い、または2つある。
            ("InvalidRequest",new(current,"Children")),
            ("InvalidRequest",new(current,"Children",Remove:name,Move:[1,2])),
            ("InvalidRequest",new(current,"Children",Move:[1]))
        }){
            var error=await Assert.ThrowsAsync<ManagementException>(()=>SchemaRelations.EditAsync(projects,edit,CancellationToken.None));
            Assert.True(code==error.Code,edit+" => "+error.Code+": "+error.Message);
            var after=Read(folder);
            Assert.Equal(before.Keys.Order(StringComparer.Ordinal),after.Keys.Order(StringComparer.Ordinal));
            Assert.All(after,file=>Assert.Equal(before[file.Key],file.Value));
        }
    }

    [Fact]
    public async Task ARelationInBothTheAttributeAndTheRulesIsOneRelation(){
        var (projects,folder)=Create(Imported);
        var opened=await SchemaRelations.ReadAsync(projects,CancellationToken.None);
        var relation=Assert.Single(Table(opened,"Children").Relations);
        Assert.Equal("FK_Import",relation.Name);
        var removed=await SchemaRelations.EditAsync(projects,new(opened.Revision,"Children",Remove:"FK_Import"),CancellationToken.None);
        Assert.Empty(Table(removed,"Children").Relations);
        var text=Encoding.UTF8.GetString(Read(folder)["Children.cs"]);
        Assert.DoesNotContain("ForeignKey",text,StringComparison.Ordinal);
        Assert.Contains("public partial int ParentId{get;}",text,StringComparison.Ordinal);
    }

    // 参照先の表のファイルを消した後は、図を開かず、どの表が無いかを知らせる。
    [Fact]
    public async Task ARuleWhoseReferencedTableIsGoneReportsTheMissingTable(){
        var (projects,folder)=Create(Imported.Replace("[ForeignKey<Parents>] ","",StringComparison.Ordinal));
        File.Delete(Path.Combine(folder,"Parents.cs"));
        var before=Read(folder);
        var error=await Assert.ThrowsAsync<FormatException>(()=>SchemaRelations.ReadAsync(projects,CancellationToken.None));
        Assert.Contains("外部キーの参照先 Parents",error.Message,StringComparison.Ordinal);
        Assert.All(Read(folder),file=>Assert.Equal(before[file.Key],file.Value));
    }

    private static SchemaTable Table(SchemaDiagram diagram,string path)=>diagram.Tables.Single(table=>table.Path==path);

    private static Dictionary<string,byte[]> Read(string folder)=>Directory.GetFiles(folder).ToDictionary(static path=>Path.GetFileName(path),File.ReadAllBytes,StringComparer.Ordinal);

    private static (DevelopmentProjects Projects,string Folder) Create(string children){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"schema-relations-"+Guid.NewGuid().ToString("N"));
        var projects=new DevelopmentProjects(root,"Shop",Path.Combine(root,"Shop.slnx"));
        var folder=projects.SchemaDirectory;
        Directory.CreateDirectory(folder);
        File.WriteAllText(projects.SchemaProject,"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        File.WriteAllText(Path.Combine(folder,"Db.cs"),Database);
        File.WriteAllText(Path.Combine(folder,"Parents.cs"),Parents);
        File.WriteAllText(Path.Combine(folder,"Children.cs"),children,new UTF8Encoding(true));
        return (projects,folder);
    }
}
