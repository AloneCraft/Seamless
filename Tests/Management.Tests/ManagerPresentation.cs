using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Seamless.Management.Components;
using Seamless.Management.Server;

namespace Management.Tests;

public sealed class ManagerPresentation{
    [Fact]
    public async Task SqlGroupSelectionDoesNotCrossExecutions(){
        using var provider=PublishedMetadataDocuments.RenderServices(new ResultsGridOperations.GridOperations());
        await using var renderer=new PendingRender<SqlResults>(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            renderer.Pending=new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task Show(){
                Seamless.Management.ObjectExecutionResult Data()=>new(1,true,null,[],[],false){SqlGroupPlan=[new("30",30,8)]};
                var batch=new Seamless.Management.ObjectExecutionResult(1,false,null,[],[],false){
                    SqlStatements=[new(1,"SELECT",Data(),null),new(2,"SELECT",Data(),null)]
                };
                return renderer.Render(new(){{"DBID","db"},{"DB名","Sample"},{"公開版",1L},{"Batch",batch}});
            }
            try{
                await Show();
                var old=renderer.Clicks().Last();
                await Show();
                await renderer.Click(renderer.Clicks().First());
                Assert.Equal("true",renderer.Attribute("aria-pressed"));
                await renderer.Click(old);
                Assert.Equal("true",renderer.Attribute("aria-pressed"));
                await renderer.Click(renderer.Clicks().Last());
                Assert.Equal("false",renderer.Attribute("aria-pressed"));
            }finally{renderer.Pending.TrySetCanceled();}
        });
    }
    public sealed class SqlResults:SQLクエリ{
        [Parameter]public Seamless.Management.ObjectExecutionResult Batch{get;set;}=null!;
        protected override void OnParametersSet()=>typeof(SQLクエリ).GetField("結果",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.SetValue(this,this.Batch);
    }

    [Fact]
    public void SamplingIsExclusiveAndLimitedToOneRecordedComparison(){
        const Seamless.Management.QueryOptimizationStage stage=Seamless.Management.QueryOptimizationStage.Final;
        var settings=new 段階計測設定();
        var where=new Seamless.Management.QueryStageWhereSampleRequest(stage,new('a',64),1,"filter",global::Seamless.Execution.QueryProfileWherePort.Passed);
        var join=new Seamless.Management.QueryStageJoinSampleRequest(stage,new('b',64),1,"join",global::Seamless.Linq.JoinStageMeasurement.PortKind.Left);
        var select=new Seamless.Management.QueryStageOperatorSampleRequest(stage,new('c',64),1,"select",true);
        settings.指定(where);
        settings.指定(join);
        settings.出力を採取するか=true;
        Assert.True(settings.計測ありか);
        Assert.False(settings.比較を開始(null,true).記録するか);
        var first=settings.比較を開始([stage],true);
        Assert.True(first.出力を採取するか);
        Assert.Null(first.絞り込み);
        Assert.Same(join,first.結合);
        var second=settings.比較を開始([stage],true);
        Assert.True(second.記録するか);
        Assert.False(second.出力を採取するか);
        Assert.Null(second.結合);
        settings.指定(select);
        Assert.Null(settings.比較を開始([stage],false).演算);
        settings.指定(select);
        Assert.Null(settings.比較を開始([Seamless.Management.QueryOptimizationStage.Original],true).演算);
        settings.指定(where);
        settings.出力を採取するか=true;
        settings.記録するか=false;
        settings.記録するか=true;
        Assert.Equal(second,settings.比較を開始([stage],true));
        settings.指定(select);
        settings.計測ありか=false;
        Assert.False(settings.記録するか);
        Assert.Null(settings.採取先);
    }
    [Theory]
    [InlineData("C#")]
    [InlineData("REL")]
    [InlineData("SQL")]
    public async Task QueryCommandsPrecedeTheEditorAndShareOneRunTarget(string language){
        using var provider=PublishedMetadataDocuments.RenderServices(new ResultsGridOperations.GridOperations());
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            var parameters=new Dictionary<string,object?>{{"DB名","Sample"},{"公開版",1L}};
            if(language=="SQL") parameters.Add("DBID","db");
            else parameters.Add("RELか",language=="REL");
            var component=await renderer.RenderComponentAsync(language=="SQL"?typeof(SQLクエリ):typeof(CSharpクエリ),ParameterView.FromDictionary(parameters));
            var html=WebUtility.HtmlDecode(component.ToHtmlString());
            var run=html.IndexOf("data-query-run ",StringComparison.Ordinal);
            var copy=html.IndexOf("data-コードコピー=",StringComparison.Ordinal);
            Assert.True(copy>=0&&copy<run&&run<html.IndexOf("<textarea",StringComparison.Ordinal));
            Assert.Equal(run,html.LastIndexOf("data-query-run ",StringComparison.Ordinal));
            Assert.Contains("aria-keyshortcuts=\"Control+Enter\"",html);
        });
    }
    [Theory]
    [InlineData("{0} 行","12 rows")]
    [InlineData("元に戻す ({0})","Undo (12)")]
    [InlineData("変更を保存 ({0})","Save changes (12)")]
    [InlineData("操作イベント · {0} 件","Operation events · 12 entries")]
    [InlineData("公開版 v{0} の問い合わせを実行します。","Run the query from published version v12.")]
    public void DynamicDetailsUseTheCurrentLanguage(string template,string expected){
        var previous=CultureInfo.CurrentUICulture;
        try{
            CultureInfo.CurrentUICulture=CultureInfo.GetCultureInfo("en");
            Assert.Equal(expected,表示文言.取得(template,12));
            CultureInfo.CurrentUICulture=CultureInfo.GetCultureInfo("ja");
            Assert.Equal(string.Format(template,12),表示文言.取得(template,12));
        }finally{CultureInfo.CurrentUICulture=previous;}
    }

    [Fact]
    public async Task EnglishQueryAndGridRenderTheirDynamicLabelsWithoutChangingObjectNames(){
        var previous=CultureInfo.CurrentUICulture;
        try{
            CultureInfo.CurrentUICulture=CultureInfo.GetCultureInfo("en");
            var operations=new ResultsGridOperations.GridOperations{
                Read=(_,_)=>Task.FromResult(new Seamless.Management.TableRows(1,[],false,[new("Id","int")]))
            };
            using var provider=PublishedMetadataDocuments.RenderServices(operations);
            await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
            await renderer.Dispatcher.InvokeAsync(async()=>{
                var grid=await renderer.RenderComponentAsync<結果グリッド>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"DB名","Sample"},{"テーブル名","Items"}}));
                var gridHtml=WebUtility.HtmlDecode(grid.ToHtmlString());
                Assert.Contains("0 rows",gridHtml);Assert.Contains("Items",gridHtml);Assert.DoesNotContain("0 行",gridHtml);
                var values=Seamless.Management.ManagementJson.Element(new Dictionary<string,int>{{"Id",1}});
                operations.Read=(_,_)=>Task.FromResult(new Seamless.Management.TableRows(1,[new(values,values,new string('C',64))],false,[new("Id","int")]));
                var populated=await renderer.RenderComponentAsync<結果グリッド>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"DB名","Sample"},{"テーブル名","Items"}}));
                Assert.Contains("aria-label=\"Row 1 Id\"",WebUtility.HtmlDecode(populated.ToHtmlString()));
                //値のキーと宣言名が異なる列は、見出しと読み上げに宣言名、値にはキーを使う
                var keyed=Seamless.Management.ManagementJson.Element(new Dictionary<string,int>{{"amount",7}});
                operations.Read=(_,_)=>Task.FromResult(new Seamless.Management.TableRows(1,[new(keyed,keyed,new string('C',64))],false,[new("amount","int"){DisplayName="Amount"}]));
                var declared=WebUtility.HtmlDecode((await renderer.RenderComponentAsync<結果グリッド>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"DB名","Sample"},{"テーブル名","Items"}}))).ToHtmlString());
                Assert.Contains("<span>Amount</span>",declared);Assert.Contains("aria-label=\"Row 1 Amount\"",declared);Assert.Contains(">7</textarea>",declared);
                Assert.DoesNotContain("<span>amount</span>",declared);
                Assert.Equal("New row Id",表示文言.取得("新規行 {0}","Id"));
                Assert.Equal("Query.cs · Start 3 · Length 5",表示文言.取得("{0} · 開始 {1} · 長さ {2}","Query.cs",3,5));
                var query=new Seamless.Management.QueryDesign("FindItems","dbo",Seamless.Management.DatabaseQueryKind.TableFunction,[],[new("minPrice","decimal")],"ISet<Item>","");
                var result=await renderer.RenderComponentAsync<問い合わせ結果>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"DB名","Sample"},{"定義",query},{"公開版",12L}}));
                var queryHtml=WebUtility.HtmlDecode(result.ToHtmlString());
                Assert.Contains("Run the query from published version v12.",queryHtml);
                Assert.Contains("Argument minPrice",queryHtml);Assert.Contains("dbo.FindItems",queryHtml);
                Assert.DoesNotContain("公開版",queryHtml);
            });
        }finally{CultureInfo.CurrentUICulture=previous;}
    }

    [Fact]
    public void EnglishSatelliteContainsEveryNeutralResource(){
        var resources=new System.Resources.ResourceManager(typeof(表示文言));
        using var neutral=resources.GetResourceSet(CultureInfo.InvariantCulture,true,false)!;
        using var english=resources.GetResourceSet(CultureInfo.GetCultureInfo("en"),true,false)!;
        Assert.NotNull(neutral);Assert.NotNull(english);
        var count=0;
        foreach(System.Collections.DictionaryEntry entry in neutral){
            count++;
            Assert.False(string.IsNullOrWhiteSpace(english.GetString((string)entry.Key)));
        }
        Assert.True(count>400);
    }

    [Theory]
    [InlineData("ja-JP","変更を確認","保存","参照")]
    [InlineData("en-US","Review changes","Save","Read")]
    [InlineData("en-GB","Review changes","Save","Read")]
    public void ResourcesFollowTheCurrentUiCultureAndPreserveUserData(string culture,string review,string save,string read){
        var previous=CultureInfo.CurrentUICulture;
        try{
            CultureInfo.CurrentUICulture=CultureInfo.GetCultureInfo(culture);
            Assert.Equal(review,表示文言.取得("変更を確認"));
            Assert.Equal(save,表示文言.取得("保存"));
            Assert.Equal(read,表示文言.文脈("権限","参照"));
            Assert.Equal("global::Sample.Tables.Item",表示文言.取得("global::Sample.Tables.Item"));
            Assert.Contains("MyDatabase",表示文言.取得("{0}に追加","MyDatabase"));
        }finally{CultureInfo.CurrentUICulture=previous;}
    }

    [Theory]
    [InlineData("変更を確認")]
    [InlineData("保存")]
    [InlineData("削除")]
    public async Task IconsUseDecorativeCurrentColorVectors(string action){
        using var provider=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var html=await renderer.Dispatcher.InvokeAsync(async()=>{
            var rendered=await renderer.RenderComponentAsync<操作アイコン>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"種類",action}}));
            return WebUtility.HtmlDecode(rendered.ToHtmlString());
        });
        Assert.Contains("<svg",html);Assert.Contains("<path",html);
        Assert.Contains("stroke=\"currentColor\"",html);
        Assert.Contains("aria-hidden=\"true\"",html);
        Assert.Contains("focusable=\"false\"",html);
        Assert.DoesNotContain("<text",html);
    }

    [Fact]
    public async Task EnglishMenusAndSearchUseTheSameCommandsAndKeepTheirIcons(){
        var previous=CultureInfo.CurrentUICulture;
        try{
            CultureInfo.CurrentUICulture=CultureInfo.GetCultureInfo("en");
            var commands=new コマンド登録<string>([
                new("review","変更を確認",_=>true,_=>true,_=>Task.CompletedTask,[]),
                new("delete","削除",_=>true,_=>false,_=>Task.CompletedTask,[],破壊的か:true),
                new("find","Find",_=>true,_=>true,_=>Task.CompletedTask,[],アイコン:"検索")
            ]);
            Assert.Equal("review",Assert.Single(commands.検索("db","review")).ID);
            using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,NoScript>().BuildServiceProvider();
            await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
            var html=await renderer.Dispatcher.InvokeAsync(async()=>{
                var rendered=await renderer.RenderComponentAsync<操作メニュー<string>>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"登録",commands},{"対象","db"}}));
                return WebUtility.HtmlDecode(rendered.ToHtmlString());
            });
            Assert.Contains("Review changes",html);Assert.Contains("Delete",html);
            Assert.Contains("Search actions",html);
            Assert.Equal(3,System.Text.RegularExpressions.Regex.Matches(html,"<svg").Count);
            Assert.Contains("data-操作アイコン=\"検索\"",html);
            Assert.Contains("data-破壊的=\"true\"",html);Assert.Contains("disabled",html);
            Assert.DoesNotContain(">変更を確認<",html);
        }finally{CultureInfo.CurrentUICulture=previous;}
    }

    [Fact]
    public async Task BrowserLanguageSelectsEachAuthenticatedPageWithoutAffectingOtherSessions(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"presentation-"+Guid.NewGuid().ToString("N"));
        using var host=InProcessManagementHost.Create(root);
        await using var web=await ManagerWebHost.StartAsync(host);
        async Task Verify(string? language,string expected,string sidebarToggle){
            using var client=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false});
            if(language is not null){client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(language);}
            var launch=new Uri(web.Sessions.CreateLaunch().Url);
            using(var response=await client.GetAsync(new Uri(launch.GetLeftPart(UriPartial.Path)))){
                Assert.Equal(HttpStatusCode.OK,response.StatusCode);
                Assert.Equal(expected,Assert.Single(response.Content.Headers.ContentLanguage));
                Assert.Contains("lang=\""+expected+"\"",await response.Content.ReadAsStringAsync());
            }
            var url=new Uri(web.Origin,web.Sessions.PathBase);
            using var request=new HttpRequestMessage(HttpMethod.Post,new Uri(url,"session"));
            request.Headers.Add("Origin",web.Origin.GetLeftPart(UriPartial.Authority));
            request.Content=new StringContent(launch.Fragment[1..],Encoding.UTF8,"text/plain");
            using(var response=await client.SendAsync(request)){Assert.Equal(HttpStatusCode.NoContent,response.StatusCode);}
            using var page=await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.OK,page.StatusCode);
            var html=WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync());
            Assert.Contains("<html lang=\""+expected+"\"",html);
            Assert.Contains(sidebarToggle,html);
            Assert.Contains("<svg",html);
        }
        await Task.WhenAll(Verify("ja-JP, en;q=0.8","ja","サイドバーを開閉"),Verify("en-GB, ja;q=0.7","en","Toggle sidebar"));
        await Verify("fr-FR, en-US;q=0.8, ja;q=0.4","en","Toggle sidebar");
        await Verify("fr-FR, de-DE;q=0.9, es-ES;q=0.8, ja-JP;q=0.7","ja","サイドバーを開閉");
        await Verify("fr-FR, ja;q=0","en","Toggle sidebar");
        await Verify("fr-FR","en","Toggle sidebar");
        await Verify(null,"en","Toggle sidebar");
    }

    private sealed class NoScript:IJSRuntime{
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier,object?[]? args)=>throw new InvalidOperationException("Static rendering does not call JavaScript.");
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier,CancellationToken cancellationToken,object?[]? args)=>this.InvokeAsync<TValue>(identifier,args);
    }
}
