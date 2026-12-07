using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Seamless.Management;
using Seamless.Management.Components;
using Designer=Seamless.Management.DatabaseDesigner;

namespace Management.Tests;

/// <summary>左のツリーの2段(「C#」と「関係代数言語(仮)」)と、リレーションの分類(RelationとManagerの設計の段階7)。</summary>
public sealed class RelationTree{
    // 下書きの一覧は、Relation のプロパティを表として数え、印を付ける。スキーマの中の Relation は、そのスキーマの下に出る(行の型の名前で DB 直下に出ない)。
    [Fact]public void DraftCatalogKeepsRelationsInTheirSchemaAndMarksThem(){
        var definition=Designer.EmptyManagedDatabase("tree","Tree");
        definition=Designer.Apply(definition,new("Items","",[new("Id","int",true)],[]));
        definition=Designer.Apply(definition,new TableDesign("Notes","",[new("Id","int",true)],[]){UsesRelation=true});
        definition=Designer.Apply(definition,new TableDesign("Inner","dbo",[new("Id","int",true)],[]){UsesRelation=true});
        var objects=Designer.Objects(definition);
        Assert.Equal(["Items:Table:False","Notes:Table:True","dbo.Inner:Table:True"],objects.Select(item=>item.Id+":"+item.Kind+":"+item.UsesRelation).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("dbo",objects.Single(item=>item.Id=="dbo.Inner").Schema);
        Assert.Equal("Relation",オブジェクト表示順序.分類(objects.Single(item=>item.Id=="Notes")));
        Assert.Equal("Table",オブジェクト表示順序.分類(objects.Single(item=>item.Id=="Items")));
    }
    [Fact]public async Task TreeGroupsCSharpObjectsAndRelationsUnderLanguageHeadings(){
        var html=await Render([
            new("Items","Items","","Table","Items"),new("Notes","Notes","","Table","Notes"){UsesRelation=true},
            new("Recent","Recent","","View","Recent"),new("sys","sys","","SystemView","Sys")]);
        var order=new[]{"language:CSharp:","group:Table:","group:View:","language:Relational:","group:Relation:","group:SystemView:"}
            .Select(id=>html.IndexOf("data-対象-id=\""+id+"\"",StringComparison.Ordinal)).ToArray();
        Assert.DoesNotContain(-1,order);
        Assert.Equal(order.Order().ToArray(),order);
        Assert.Contains("関係代数言語(仮)",html);Assert.Contains("リレーション",html);
        // 見出し「テーブル」の下には Table だけ、「リレーション」の下には Relation だけが出る。
        var tables=html[order[1]..order[2]];Assert.Contains("Items",tables);Assert.DoesNotContain("Notes",tables);
        var relations=html[order[4]..order[5]];Assert.Contains("Notes",relations);Assert.DoesNotContain("Items",relations);
    }
    [Fact]public async Task ALanguageHeadingAppearsOnlyWhenItHasObjectsOutsideEditing(){
        var html=await Render([new("Items","Items","","Table","Items")]);
        Assert.Contains("data-対象-id=\"language:CSharp:\"",html);
        Assert.DoesNotContain("data-対象-id=\"language:Relational:\"",html);
    }
    [Fact]public void OpeningACategoryAlsoOpensItsLanguageHeading(){
        var state=new ツリー展開状態();
        state.分類を開閉("dbo","Relation",true);
        Assert.True(state.分類展開中か("dbo",ツリー展開状態.言語の見出し(オブジェクト表示順序.関係代数言語)));
        Assert.False(state.分類展開中か("dbo",ツリー展開状態.言語の見出し(オブジェクト表示順序.CSharp言語)));
        state.分類を開閉("",ツリー展開状態.スキーマ分類,true);
        Assert.False(state.分類展開中か("",ツリー展開状態.言語の見出し(オブジェクト表示順序.CSharp言語)));
    }
    // 公開済みの目録は、目印 RelationalDefinitionAttribute の付いたビュー・関数を関係の世界の物として印を付け、ツリーは「関係代数言語(仮)」の「ビュー」「関数」に分ける(段階8)。
    // 目印は .rel を訳した生成器が付ける(Database.Query.Tests の TranslatedMembersCarryTheRelationalDefinitionMarker)。ここでは手で付けて、目録の読み方だけを確かめる。
    [Fact]public async Task PublishedCatalogSortsMarkedViewsAndFunctionsUnderTheRelationalHeading(){
        var definition=Designer.Empty("marked","Marked");
        definition=Designer.Apply(definition,new("Items","",[new("Id","int",true),new("Value","decimal",false)],[]));
        foreach(var name in new[]{"Plain","MarkedView"}){
            definition=Designer.ApplyQuery(definition,new(name,"",DatabaseQueryKind.View,[new("Id","int",false)],[],"","return q.Items.Where(row=>row.Value>0).Select(row=>new "+name+"(row.Id));"));
        }
        definition=Designer.ApplyQuery(definition,new("MarkedFind","",DatabaseQueryKind.TableFunction,[new("Id","int",false)],[new("minimum","decimal")],"ISet<MarkedFindRow>","return q.Items.Where(row=>row.Value>=minimum).Select(row=>new MarkedFindRow(row.Id));"));
        definition=definition with{Source=definition.Source with{Files=definition.Source.Files.Select(file=>file with{Text=Mark(Mark(file.Text,"@MarkedView"),"@MarkedFind")}).ToArray()}};
        Assert.Equal(2,definition.Source.Files.Sum(file=>System.Text.RegularExpressions.Regex.Count(file.Text,"RelationalDefinition")));
        using var compiled=new Seamless.Management.Server.RuntimeCompiler().Compile(definition.Source);
        Assert.DoesNotContain(compiled.Result.Diagnostics,item=>item.Severity=="Error");
        var context=new Seamless.Management.Server.ManagedLoadContext();
        try{
            using var image=new MemoryStream(compiled.AssemblyBytes);
            var type=context.LoadFromStream(image).GetType(definition.EntryType,throwOnError:true)!;
            var objects=Seamless.Management.Server.NativeCatalog.Read(type,null).Select(item=>item.Details.Object).ToArray();
            Assert.False(Assert.Single(objects,item=>item.Name=="Plain").UsesRelation);
            Assert.False(Assert.Single(objects,item=>item.Name=="Items").UsesRelation);
            var view=Assert.Single(objects,item=>item.Name=="MarkedView");
            var function=Assert.Single(objects,item=>item.Name=="MarkedFind");
            Assert.Equal(("View",true,"RelationView"),(view.Kind,view.UsesRelation,オブジェクト表示順序.分類(view)));
            Assert.Equal(("TableFunction",true,"RelationFunction"),(function.Kind,function.UsesRelation,オブジェクト表示順序.分類(function)));
            Assert.Equal("View",オブジェクト表示順序.分類(Assert.Single(objects,item=>item.Name=="Plain")));
            var html=await Render(objects);
            var relational=html.IndexOf("data-対象-id=\"language:Relational:\"",StringComparison.Ordinal);
            Assert.True(relational>=0);
            var csharp=html[..relational];var rel=html[relational..];
            Assert.Contains("Plain",csharp);Assert.DoesNotContain("MarkedView",csharp);Assert.DoesNotContain("MarkedFind",csharp);
            Assert.Contains("data-対象-id=\"group:RelationView:\"",rel);Assert.Contains("data-対象-id=\"group:RelationFunction:\"",rel);
            Assert.Contains("MarkedView",rel);Assert.Contains("MarkedFind",rel);Assert.DoesNotContain(">Plain<",rel);
        }finally{context.Unload();}

        // ビュー・関数の宣言の行(名前を含み、ISet を返す public の行)の前に目印を入れる。同じ名前の行の型の宣言には入れない。
        static string Mark(string text,string name){
            var lines=text.Split('\n').ToList();
            var index=lines.FindIndex(line=>line.Contains(name,StringComparison.Ordinal)&&line.Contains("ISet<",StringComparison.Ordinal)&&line.TrimStart().StartsWith("public ",StringComparison.Ordinal));
            if(index<0){return text;}
            var indent=lines[index][..(lines[index].Length-lines[index].TrimStart().Length)];
            lines.Insert(index,indent+"[global::Seamless.Database.RelationalDefinition]");
            return string.Join('\n',lines);
        }
    }
    private static async Task<string> Render(CatalogObject[] objects){
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async()=>{
            var tree=await renderer.RenderComponentAsync<DBオブジェクトツリー>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"スキーマ",Array.Empty<string>()},{"オブジェクト",objects}}));
            return WebUtility.HtmlDecode(tree.ToHtmlString());
        });
    }
}
