using System.Text;
using Seamless.Management;
using Seamless.Management.Server;
namespace Management.Tests;

/// <summary>関係図での編集が、Schema プロジェクトの C# の必要な所だけを変えることを確かめる。</summary>
public sealed class SchemaRelationsTests{
    [Fact]
    public void SqlSyntaxCheckWorksWithoutDatabaseAndLocatesInvalidToken(){
        Assert.Empty(Seamless.Management.Server.Program.CheckSqlSyntax("UPDATE [存在しない表] SET [列]=1;\r\nGO\r\nDELETE FROM [別の表];"));
        const string text="SELECT N'日本語';\r\nSELECT FROM [商品];";
        var issue=Assert.Single(Seamless.Management.Server.Program.CheckSqlSyntax(text));
        Assert.Equal(2,issue.Line);
        Assert.Equal(text.IndexOf("FROM",StringComparison.Ordinal),issue.Start);
        Assert.InRange(issue.Start+issue.Length,0,text.Length);
    }
    [Fact]
    public void TreeRenameUpdatesOnlyBoundReferencesInRelationalSource(){
        const string source="""
            using Seamless.Database;
            namespace Demo{
                internal static partial class DatabaseGenerator;
                public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options);
            }
            namespace Demo.Relations{
                public partial struct Product{[Key]public partial int Id{get;}public partial string Name{get;}}
                public partial struct Other{[Key]public partial int Id{get;}public partial string Name{get;}}
            }
            """;
        const string rel="""
            // Product Name Visible
            Visible
                Product
                where Name == "Product"
            Filtered
                Visible
                where Id > 1
            Separate
                Other
                where Name == "Visible"
            """;
        var before=SchemaRelations.Define(new("1",[new("Schema.cs",source),new("Data.rel",rel)],[]));
        var table=SchemaRelations.EditMember(before,"Product",new("Article"));
        var column=SchemaRelations.EditMember(table,"Article",new("Title","Name"));
        var renamed=SchemaRelations.EditMember(column,"Visible",new("Available"));
        var record=renamed.Source.Files.Single(file=>file.Path=="名前の変更の記録.cs").Text;
        Assert.Contains("\"Product\",null,\"Article\")]",record,StringComparison.Ordinal);
        Assert.Contains("\"Article\",\"Name\",\"Title\")]",record,StringComparison.Ordinal);
        Assert.DoesNotContain("Available",record,StringComparison.Ordinal);
        var updated=renamed.Source.Files.Single(file=>file.Path=="Data.rel").Text;
        Assert.Equal(rel.Replace("    Product","    Article",StringComparison.Ordinal)
            .Replace("Name == \"Product\"","Title == \"Product\"",StringComparison.Ordinal)
            .Replace("\nVisible","\nAvailable",StringComparison.Ordinal).Replace("    Visible","    Available",StringComparison.Ordinal),updated);
        Assert.Throws<ManagementException>(()=>SchemaRelations.EditMember(renamed,"Available",new("Separate")));
    }
    [Fact]
    public async Task PreviewUsesUnsavedDocumentsAndNeverWritesToDisk(){
        var (projects,folder)=Create(Children);
        var dirty=Children.Replace("ParentId","OwnerId",StringComparison.Ordinal);
        var buffers=new Dictionary<string,string>{{"Children.cs",dirty}};
        var opened=await SchemaRelations.PreviewAsync(projects,new(buffers,null),default);
        Assert.Contains(opened.Objects,item=>item.Id=="Children"&&item.Kind=="Table");
        Assert.Contains(Table(opened.Diagram,"Children").Columns,column=>column.Name=="OwnerId");
        var position=await SourceLocations.FindAsync(projects,"Children",default,"OwnerId",buffers);
        Assert.Equal("Children.cs",position.File);
        Assert.Contains("OwnerId",dirty.Split('\n')[position.Line-1],StringComparison.Ordinal);
        var edit=new SchemaDiagramEdit(opened.Diagram.Revision,"Children",Member:new("AccountId","OwnerId"));
        var preview=await SchemaRelations.PreviewAsync(projects,new(buffers,edit),default);
        Assert.Equal(2,preview.Changes.Length);
        var change=Assert.Single(preview.Changes,item=>item.Path=="Children.cs");
        Assert.Equal(dirty,change.Before);
        Assert.Equal(dirty.Replace("OwnerId","AccountId",StringComparison.Ordinal),change.After);
        var record=Assert.Single(preview.Changes,item=>item.Path=="名前の変更の記録.cs");
        Assert.Null(record.Before);
        Assert.Contains("\"Children\",\"OwnerId\",\"AccountId\")]",record.After,StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(folder,record.Path)));
        buffers["Children.cs"]=change.After;
        var error=await Assert.ThrowsAsync<ManagementException>(()=>SchemaRelations.PreviewAsync(projects,new(buffers,edit),default));
        Assert.Equal("Conflict",error.Code);
        Assert.Equal(Children,File.ReadAllText(Path.Combine(folder,"Children.cs")));
        var saved=await SchemaRelations.ReadAsync(projects,default);
        await SchemaRelations.EditAsync(projects,new(saved.Revision,"Children",Member:new("AccountId","ParentId")),default);
        Assert.Contains("\"Children\",\"ParentId\",\"AccountId\")]",File.ReadAllText(Path.Combine(folder,record.Path)),StringComparison.Ordinal);
    }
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
    public async Task PreserveCompositeMappingAfterReorder(){
        var (projects,folder)=Create(Children.Replace("public partial int ParentId","[ForeignKey<Parents>]public partial int RegionId{get;}[ForeignKey<Parents>]public partial int ParentId",StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(folder,"Parents.cs"),Parents.Replace("[Key] public partial int Id{get;}","[Key]public partial int Id{get;}[Key]public partial int Region{get;}",StringComparison.Ordinal));
        var opened=await SchemaRelations.ReadAsync(projects,default);
        var key=Assert.Single(Table(opened,"Children").Relations);
        var mapping=new SchemaMapping("Children",key.Name,"Parents",["RegionId","ParentId"],["Region","Id"]);
        var changed=await SchemaRelations.EditAsync(projects,new(opened.Revision,"",Mappings:[mapping]),default);
        var actual=Assert.Single(Table(changed,"Children").Relations);
        Assert.Equal("Region",actual.ReferencedColumns[Array.IndexOf(actual.Columns,"RegionId")]);
        Assert.Equal("Id",actual.ReferencedColumns[Array.IndexOf(actual.Columns,"ParentId")]);
        Assert.Contains("nameof(",File.ReadAllText(Path.Combine(folder,"Children.cs")),StringComparison.Ordinal);
        await Assert.ThrowsAsync<ManagementException>(()=>SchemaRelations.EditAsync(projects,new(changed.Revision,"",Mappings:[mapping with{Columns=["RegionId","Missing"]}]),default));
    }
    [Fact]
    public async Task RenameKeepsExplicitNavigationNames(){
        var (projects,folder)=Create(Children.Replace("public partial int ParentId","[ForeignKey<Parents>(Name=\"FK_Test\",Parent=\"Owner\",Children=\"Entries\",OnDelete=global::Seamless.Database.ForeignKeyAction.Cascade,OnUpdate=global::Seamless.Database.ForeignKeyAction.Cascade)]public partial int ParentId",StringComparison.Ordinal));
        var opened=await SchemaRelations.ReadAsync(projects,CancellationToken.None);
        await SchemaRelations.EditAsync(projects,new(opened.Revision,"Children",Rename:new("FK_Test","FK_Renamed")),CancellationToken.None);
        var text=File.ReadAllText(Path.Combine(folder,"Children.cs"));
        Assert.Contains("Parent=\"Owner\"",text,StringComparison.Ordinal);
        Assert.Contains("Children=\"Entries\"",text,StringComparison.Ordinal);
        Assert.Contains("OnDelete=global::Seamless.Database.ForeignKeyAction.Cascade",text,StringComparison.Ordinal);
        Assert.Contains("OnUpdate=global::Seamless.Database.ForeignKeyAction.Cascade",text,StringComparison.Ordinal);
    }
    [Fact]
    public async Task TreeEditsPreserveUnrelatedTextAndFollowBothEndsOfAKey(){
        var (projects,folder)=Create(Children.Replace("// 親の番号","// ParentId 親の番号",StringComparison.Ordinal));
        var opened=await SchemaRelations.ReadAsync(projects,CancellationToken.None);
        var linked=await SchemaRelations.EditAsync(projects,new(opened.Revision,"Children",Add:Relation),CancellationToken.None);
        var typed=await SchemaRelations.EditAsync(projects,new(linked.Revision,"Children",Member:new("long","ParentId",true)),CancellationToken.None);
        Assert.Contains("long ParentId",File.ReadAllText(Path.Combine(folder,"Children.cs")),StringComparison.Ordinal);
        Assert.Contains("long Id",File.ReadAllText(Path.Combine(folder,"Parents.cs")),StringComparison.Ordinal);
        var named=await SchemaRelations.EditAsync(projects,new(typed.Revision,"Children",Member:new("OwnerId","ParentId")),CancellationToken.None);
        Assert.Contains("// ParentId 親の番号",File.ReadAllText(Path.Combine(folder,"Children.cs")),StringComparison.Ordinal);
        Assert.Equal("OwnerId",Assert.Single(Assert.Single(Table(named,"Children").Relations).Columns));
        await Assert.ThrowsAsync<ManagementException>(()=>SchemaRelations.EditAsync(projects,new(named.Revision,"Children",Member:new("Name","OwnerId")),CancellationToken.None));
        var renamed=await SchemaRelations.EditAsync(projects,new(named.Revision,"Parents",Member:new("Owner")),CancellationToken.None);
        Assert.Equal("Owner",Assert.Single(Table(renamed,"Children").Relations).ReferencedTable);
        Assert.Equal("Owner",Table(renamed,"Owner").Path);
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
        var reset=await SchemaRelations.EditAsync(projects,new(revision,"Parents",Positions:new(){["Parents"]=null,["Children"]=[9,21]}),CancellationToken.None);
        Assert.Null(Table(reset,"Parents").X);
        Assert.Equal(9,Table(reset,"Children").X);
        var restored=await SchemaRelations.EditAsync(projects,new(reset.Revision,"Parents",Positions:new(){["Parents"]=[8,900],["Children"]=null}),CancellationToken.None);
        Assert.Equal(900,Table(restored,"Parents").Y);
        Assert.Null(Table(restored,"Children").X);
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
            ("Validation",new(current,"Children",Add:new(" ","Parents",["Id"],["Id"]))),
            ("Validation",new(current,"Children",Rename:new(name," "))),
            ("NotFound",new(current,"Children",Rename:new("FK_Nothing","FK_New"))),
            ("Validation",new(current,"Parents",Move:[-1,2])),
            ("NotFound",new(current,"Children",Remove:"FK_Nothing")),
            ("NotFound",new(current,"Nothing",Remove:name)),
            // 変更が無い、または2つある。
            ("InvalidRequest",new(current,"Children")),
            ("InvalidRequest",new(current,"Children",Remove:name,Move:[1,2])),
            ("InvalidRequest",new(current,"Children",Remove:name,Rename:new(name,"FK_New"))),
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

    [Fact]
    public async Task RenamingARelationChangesOnlyItsName(){
        var (projects,folder)=Create(Children);
        var opened=await SchemaRelations.ReadAsync(projects,CancellationToken.None);
        var added=await SchemaRelations.EditAsync(projects,new(opened.Revision,"Children",Add:Relation),CancellationToken.None);
        var second=await SchemaRelations.EditAsync(projects,new(added.Revision,"Children",Add:new("FK_Second","Parents",["Id"],["Id"])),CancellationToken.None);
        var before=Read(folder);
        var name=Table(second,"Children").Relations.Single(static relation=>relation.Columns is ["ParentId"]).Name;
        var renamed=await SchemaRelations.EditAsync(projects,new(second.Revision,"Children",Rename:new(name,"FK_New")),CancellationToken.None);
        Assert.Equal(["Id:FK_Second","ParentId:FK_New"],Table(renamed,"Children").Relations.Select(static relation=>relation.Columns[0]+":"+relation.Name).Order(StringComparer.Ordinal));
        var after=Read(folder);
        Assert.Equal(["Children.cs"],after.Where(file=>!file.Value.AsSpan().SequenceEqual(before[file.Key])).Select(static file=>file.Key));
        Assert.Contains("// 親の番号",Encoding.UTF8.GetString(after["Children.cs"]),StringComparison.Ordinal);
        var error=await Assert.ThrowsAsync<ManagementException>(()=>SchemaRelations.EditAsync(projects,new(renamed.Revision,"Children",Rename:new("FK_New","FK_Second")),CancellationToken.None));
        Assert.Equal("Conflict",error.Code);
        Assert.Equal(after["Children.cs"],Read(folder)["Children.cs"]);
    }

    // 規則の一覧の外部キーは、名前だけを安全に書き換える手段が無いので断る。設定を消してまで書き換えない。
    [Fact]
    public async Task RenamingAnImportedRuleIsRefused(){
        var (projects,folder)=Create(Imported);
        var before=Read(folder);
        var opened=await SchemaRelations.ReadAsync(projects,CancellationToken.None);
        var error=await Assert.ThrowsAsync<ManagementException>(()=>SchemaRelations.EditAsync(projects,new(opened.Revision,"Children",Rename:new("FK_Import","FK_New")),CancellationToken.None));
        Assert.Equal("Unsupported",error.Code);
        Assert.Equal(before["Children.cs"],Read(folder)["Children.cs"]);
    }

    [Fact]
    public async Task TheDiagramTellsWhereEachTableIsDeclared(){
        var (projects,_)=Create(Children);
        var opened=await SchemaRelations.ReadAsync(projects,CancellationToken.None);
        Assert.Empty(opened.Errors);
        Assert.Equal(new SchemaPosition("Db.cs",4,29),opened.Source);
        Assert.Equal(new SchemaPosition("Children.cs",4,23),Table(opened,"Children").Source);
        Assert.Equal(new SchemaPosition("Parents.cs",4,23),Table(opened,"Parents").Source);
        var input=await SchemaRelations.ReadInputAsync(projects,CancellationToken.None);
        Assert.Equal(new SchemaPosition("Children.cs",7,24),SourceLocations.Find(input,"Children","ParentId"));
        Assert.Equal("NotFound",Assert.Throws<ManagementException>(()=>SourceLocations.Find(input,"Children","Missing")).Code);
    }

    // 構文の誤りで表や列を読み落としたまま、図を完全な物として見せたり、ソースを書き換えたりしない。
    [Fact]
    public async Task SyntaxErrorsAreListedAndStopEveryEdit(){
        var (projects,folder)=Create(Children.Replace("ParentId{get;}","ParentId{get}",StringComparison.Ordinal));
        var before=Read(folder);
        var opened=await SchemaRelations.ReadAsync(projects,CancellationToken.None);
        Assert.NotEmpty(opened.Errors);
        Assert.All(opened.Errors,static item=>Assert.Equal(("Children.cs",7),(item.File,item.Line)));
        Assert.All(opened.Errors,static item=>Assert.False(string.IsNullOrWhiteSpace(item.Message)));
        Assert.Contains(opened.Tables,static table=>table.Path=="Parents");
        foreach(var edit in new SchemaDiagramEdit[]{new(opened.Revision,"Children",Add:Relation),new(opened.Revision,"Parents",Move:[1,2]),new(opened.Revision,"Children",Remove:"FK")}){
            var error=await Assert.ThrowsAsync<ManagementException>(()=>SchemaRelations.EditAsync(projects,edit,CancellationToken.None));
            Assert.Equal("Validation",error.Code);
            Assert.Contains("Children.cs(7,",error.Message,StringComparison.Ordinal);
        }
        Assert.All(Read(folder),file=>Assert.Equal(before[file.Key],file.Value));
    }

    // DB クラスそのものを読めないときも、読めない理由として誤りの場所を返す。
    [Fact]
    public async Task ABrokenDatabaseClassStillReportsTheErrors(){
        var (projects,folder)=Create(Children);
        File.WriteAllText(Path.Combine(folder,"Db.cs"),"namespace Shop;\npublic sealed partial class");
        var opened=await SchemaRelations.ReadAsync(projects,CancellationToken.None);
        Assert.Empty(opened.Tables);
        Assert.Contains(opened.Errors,static item=>item is{File:"Db.cs",Line:2});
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
