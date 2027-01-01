using Seamless.Management;
using Seamless.Management.Server;
namespace Management.Tests;

/// <summary>一覧からの名前の変更が、生成された受け手を通した参照まで直すことを確かめる。</summary>
public sealed class SchemaRenameReferenceTests{
    private const string Source="""
        using System.Collections.Generic;
        using System.Linq;
        using Seamless.Database;
        namespace Demo{
            internal static partial class DatabaseGenerator;
            public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options);
            public readonly record struct Cheap(int Id,int Amount);
            public static class Queries{
                extension(Db.IReader q){
                    public IEnumerable<Cheap> CheapProducts=>q.Product.Where(x=>x.Price<10).Select(x=>new Cheap(Id:x.Id,Amount:x.Price));
                }
                [Procedure]public static int CountCheap(this Db.IReader q,int limit)=>q.CheapProducts.Count(c=>c.Amount<limit);
                public static int Use(Db.IReader q)=>q.CountCheap(5)+q.CheapProducts.Sum(c=>c.Amount)+q.Product.Sum(p=>p.Price);
            }
        }
        namespace Demo.Tables{
            public partial struct Product{[Key]public partial int Id{get;}public partial int Price{get;}}
        }
        """;
    private static Definition Before()=>SchemaRelations.Define(new("1",[new("Schema.cs",Source)],[]));
    private static string Schema(Definition definition)=>definition.Source.Files.Single(file=>file.Path=="Schema.cs").Text;
    [Fact]
    public void TableColumnRenameFollowsReferencesThroughGeneratedReaders(){
        var updated=Schema(SchemaRelations.EditMember(Before(),"Product",new("Cost","Price")));
        Assert.Equal(Source.Replace("x.Price","x.Cost").Replace("p.Price","p.Cost").Replace("int Price{","int Cost{"),updated);
    }
    [Fact]
    public void ResultColumnRenameFollowsReferences(){
        var updated=Schema(SchemaRelations.EditMember(Before(),"CheapProducts",new("Total","Amount")));
        Assert.Equal(Source.Replace("int Amount)","int Total)").Replace("Amount:x.Price","Total:x.Price").Replace("c.Amount","c.Total"),updated);
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>SchemaRelations.EditMember(Before(),"CheapProducts",new("Id","Amount"))).Code);
    }
    [Fact]
    public void ProcedureRenameFollowsReferences(){
        var updated=Schema(SchemaRelations.EditMember(Before(),"CountCheap",new("CountLow")));
        Assert.Equal(Source.Replace("CountCheap","CountLow"),updated);
    }
    [Fact]
    public void TableAndViewRenamesFollowReferences(){
        var table=Schema(SchemaRelations.EditMember(Before(),"Product",new("Item")));
        Assert.Equal(Source.Replace("q.Product","q.Item").Replace("struct Product{","struct Item{"),table);
        var view=Schema(SchemaRelations.EditMember(Before(),"CheapProducts",new("LowProducts")));
        // ビューと関数の改名は、書き換えた名前に @ を付ける。
        Assert.Equal(Source.Replace("IEnumerable<Cheap> CheapProducts","IEnumerable<Cheap> @LowProducts").Replace("q.CheapProducts","q.@LowProducts"),view);
    }
    [Fact]
    public void RenameThatLeavesBrokenReferencesIsRefused(){
        // 匿名型の要素名は列の名前から決まるので、列だけを変えると後の参照が切れる。
        const string broken="public static int Name(Db.IReader q)=>q.Product.Select(p=>new{p.Price}).Sum(v=>v.Price);";
        var before=SchemaRelations.Define(new("1",[new("Schema.cs",Source.Replace("public static int Use(",broken+"public static int Use(",StringComparison.Ordinal))],[]));
        var error=Assert.Throws<ManagementException>(()=>SchemaRelations.EditMember(before,"Product",new("Cost","Price")));
        Assert.Equal("Validation",error.Code);
    }
    [Fact]
    public void TableRenameAlsoRenamesTheGeneratedKeyType(){
        const string source="""
            using Seamless.Database;
            namespace Demo.Tables{
                public partial struct Item{[Key]public partial int Id{get;}public partial int Price{get;}}
            }
            namespace Demo{
                internal static partial class DatabaseGenerator;
                public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options){
                    public partial Table<Keys.Item,Tables.Item>Item{get;}
                }
            }
            """;
        var before=SchemaRelations.Define(new("1",[new("Schema.cs",source)],[]));
        var updated=Schema(SchemaRelations.EditMember(before,"Item",new("Goods")));
        Assert.Equal(source.Replace("struct Item{","struct Goods{").Replace("<Keys.Item,Tables.Item>Item{","<Keys.Goods,Tables.Goods>Goods{"),updated);
    }
    [Fact]
    public async Task RenameFollowsReferencesInOtherProjects(){
        var root=Directory.CreateTempSubdirectory("rename-projects").FullName;
        foreach(var role in new[]{"Schema","Server","Client","Migration"}){
            Directory.CreateDirectory(Path.Combine(root,"Demo."+role));
            File.WriteAllText(Path.Combine(root,"Demo."+role,"Demo."+role+".csproj"),"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><LangVersion>14</LangVersion></PropertyGroup></Project>");
        }
        File.WriteAllText(Path.Combine(root,"Demo.slnx"),"<Solution/>");
        File.WriteAllText(Path.Combine(root,"Demo.Schema","Schema.cs"),Source);
        const string server="using Demo;\nnamespace Server{static class Use{public static int Sum(Db.IReader q)=>q.Product.Sum(p=>p.Price);}}\n";
        const string client="namespace Client{static class Use{public static object Read(Missing item)=>item.Price;}}\n";
        File.WriteAllText(Path.Combine(root,"Demo.Server","Program.cs"),server);
        File.WriteAllText(Path.Combine(root,"Demo.Client","Program.cs"),client);
        var projects=DevelopmentProjects.Read(root)!;
        var opened=await SchemaRelations.PreviewAsync(projects,new([],null),default);
        var edit=new SchemaDiagramEdit(opened.Diagram.Revision,"Product",Member:new("Cost","Price"));
        var preview=await SchemaRelations.PreviewAsync(projects,new([],edit),default);
        var change=Assert.Single(preview.Changes,item=>item.Path=="../Demo.Server/Program.cs");
        Assert.Equal(server.Replace("p.Price","p.Cost"),change.After);
        var doubt=Assert.Single(preview.Unresolved);
        Assert.Equal(("../Demo.Client/Program.cs",1),(doubt.Path,doubt.Line));
        var saved=await SchemaRelations.ReadAsync(projects,default);
        await SchemaRelations.EditAsync(projects,edit with{Revision=saved.Revision},default);
        Assert.Equal(server.Replace("p.Price","p.Cost"),File.ReadAllText(Path.Combine(root,"Demo.Server","Program.cs")));
        Assert.Equal(client,File.ReadAllText(Path.Combine(root,"Demo.Client","Program.cs")));
    }
}
