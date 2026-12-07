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
    private static async Task<string> Render(CatalogObject[] objects){
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async()=>{
            var tree=await renderer.RenderComponentAsync<DBオブジェクトツリー>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"スキーマ",Array.Empty<string>()},{"オブジェクト",objects}}));
            return WebUtility.HtmlDecode(tree.ToHtmlString());
        });
    }
}
