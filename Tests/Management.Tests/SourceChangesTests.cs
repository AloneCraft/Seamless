using Seamless.Management;
using Seamless.Management.Server;
namespace Management.Tests;
/// <summary>一覧の変更の印が、動いている DB と今のソースの違いだけを示すことを確かめる。</summary>
public sealed class SourceChangesTests{
    private const string Database="""
        using Seamless.Database;
        namespace Shop{
        internal static partial class DatabaseGenerator;
        public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options);
        }
        """;
    private const string Items="""
        using Seamless.Database;
        namespace Shop.Tables;
        public partial struct Items{[Key] public partial int Id{get;} public partial string Name{get;}}
        """;
    private const string Views="""
        using System.Collections.Generic;
        using System.Linq;
        using Seamless.Database;
        namespace Shop;
        public static class Views{
            extension(Db.IReader db){
                public IEnumerable<int> Ids=>db.Items.Select(item=>item.Id);
                public int Total()=>db.Items.Count();
            }
        }
        """;
    private static SourceSnapshot Source(params (string Path,string Text)[] files)=>new("project",[..files.Select(static file=>new SourceFile(file.Path,file.Text))],[]);
    private static Definition Running(params (string Path,string Text)[] files)=>new("db","Shop",DefinitionKind.Database,"Shop.Db","",Source(files));
    private static readonly Definition Base=Running(("Db.cs",Database),("Items.cs",Items),("Views.cs",Views));
    private static (string,string)[] Marks(SourceChangeList list)=>[..list.Objects.Select(static item=>(item.Id,item.State))];

    [Fact]
    public void TheSameSourceHasNoMarks(){
        var list=SourceChanges.Compare(Base,Base.Source);
        Assert.Empty(list.Files);
        Assert.Empty(list.Objects);
    }
    [Fact]
    public void CommentsAndSpacesAreNotAChangeOfTheObject(){
        var list=SourceChanges.Compare(Base,Source(("Db.cs",Database),("Items.cs","// 商品\n"+Items),("Views.cs",Views.Replace("=>db","  => /* 数 */ db"))));
        Assert.Equal(["Items.cs","Views.cs"],list.Files);
        Assert.Empty(list.Objects);
    }
    [Fact]
    public void EachObjectShowsItsOwnState(){
        var list=SourceChanges.Compare(Base,Source(("Db.cs",Database),("Items.cs",Items.Replace("string Name{get;}","string Name{get;} public partial int Stock{get;}")),
            ("Orders.cs","using Seamless.Database;namespace Shop.Tables;public partial struct Orders{[Key] public partial int Id{get;}}"),
            ("Views.cs",Views.Replace("public int Total()=>db.Items.Count();",""))));
        Assert.Equal([("Items","Changed"),("Orders","Added"),("Total","Removed")],Marks(list));
        Assert.Equal(["Table","Table","ScalarFunction"],list.Objects.Select(static item=>item.Kind));
    }
    [Fact]
    public void ANewRelationIsToldApartFromATable(){
        var list=SourceChanges.Compare(Base,Source(("Db.cs",Database.Replace("DatabaseContainer(options);","DatabaseContainer(options){public partial Relation<Keys.Customer,Relations.Customer> Customers{get;set;}}")),
            ("Items.cs",Items),("Views.cs",Views),("Customer.cs","using Seamless.Database;namespace Shop.Relations;public partial struct Customer{[Key] public partial int Id{get;} public partial string Name{get;}}")));
        Assert.Equal([("Customers","Table",true)],list.Objects.Select(static item=>(item.Id,item.Kind,item.UsesRelation)));
    }
    [Fact]
    public void ABrokenSourceReportsItsPlaceInsteadOfGuessing(){
        var list=SourceChanges.Compare(Base,Source(("Db.cs",Database),("Items.cs",Items.Replace("int Id{get;}","int Id{get;")),("Views.cs",Views)));
        Assert.Empty(list.Objects);
        var problem=list.Problems[0];
        Assert.Equal(("Items.cs",3),(problem.File,problem.Line));
        Assert.True(problem.Column>1);
    }
    [Fact]
    public void RenamingTheDatabaseClassIsReportedAsAProblem(){
        var list=SourceChanges.Compare(Base,Source(("Db.cs",Database.Replace("class Db(","class Store(")),("Items.cs",Items),("Views.cs",Views)));
        Assert.Empty(list.Objects);
        Assert.Single(list.Problems);
    }
    private static SourceProjectService.SolutionInput Input(params (string Path,string Text)[] files){
        var folder=Path.Combine(Path.GetTempPath(),"Shop.Schema");
        return new(new(Path.Combine(folder,"Shop.Schema.csproj"),"net10.0"),[..files.Select(file=>new SourceProjectFile(file.Path,Path.Combine(folder,"定義",file.Path)))],Source(files),[],"");
    }
    [Theory]
    [InlineData("Items","定義/Items.cs","Items{")]
    [InlineData("Ids","定義/Views.cs","Ids=>")]
    [InlineData("Total","定義/Views.cs","Total()")]
    [InlineData("dbo.Refill","定義/Work.cs","Refill(")]
    public void OpeningAnObjectGoesToItsNameInTheProject(string id,string file,string at){
        const string work="using Seamless.Database;namespace Shop;\npublic static class Work{\n    [Procedure] public static int Refill(Db.IReader db)=>0;\n}";
        var texts=new Dictionary<string,string>{["Items.cs"]=Items,["Views.cs"]=Views,["Work.cs"]=work};
        var found=SourceLocations.Find(Input(("Db.cs",Database),("Items.cs",Items),("Views.cs",Views),("Work.cs",work)),id);
        Assert.Equal(file,found.File);
        var line=texts[Path.GetFileName(file)].ReplaceLineEndings("\n").Split('\n')[found.Line-1];
        Assert.StartsWith(at,line[(found.Column-1)..]);
    }
    [Fact]
    public void AnObjectThatIsNotInTheSourceSaysSo(){
        var failure=Assert.Throws<ManagementException>(()=>SourceLocations.Find(Input(("Db.cs",Database),("Items.cs",Items),("Views.cs",Views)),"dbo.Gone"));
        Assert.Equal("NotFound",failure.Code);
        Assert.Contains("dbo.Gone",failure.Message);
    }
}
