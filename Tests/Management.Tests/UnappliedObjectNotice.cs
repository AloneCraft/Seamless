using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Seamless.Management.Components;
using Designer=Seamless.Management.DatabaseDesigner;
using DocumentView=Seamless.Management.Components.対象文書ビュー;

namespace Management.Tests.UnappliedObjectNotice;

public sealed class 対象文書ビュー{
    [Theory]
    [InlineData("Table","ja-JP")]
    [InlineData("View","ja-JP")]
    [InlineData("ScalarFunction","ja-JP")]
    [InlineData("TableFunction","ja-JP")]
    [InlineData("RegisteredFunction","ja-JP")]
    [InlineData("Table","en-US")]
    [InlineData("View","en-US")]
    [InlineData("ScalarFunction","en-US")]
    public async Task UnappliedDataShowsTheSameNavigationActions(string kind,string language){
        var previous=CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture=CultureInfo.GetCultureInfo(language);
        try{
            var definition=Designer.Empty("draft","DraftDatabase");
            var state=new 対象文書状態("db:draft",definition.Id,new("Pending","Pending","",kind,"int")){データを開いたか=true,表示="データ"};
            using var services=new ServiceCollection().AddLogging().BuildServiceProvider();
            await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
            var html=await renderer.Dispatcher.InvokeAsync(async()=>{
                var root=await renderer.RenderComponentAsync<DocumentView>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                    [nameof(DocumentView.状態)]=state,[nameof(DocumentView.定義)]=definition,
                    [nameof(DocumentView.DB名)]="DraftDatabase",[nameof(DocumentView.公開済みか)]=false
                }));
                return WebUtility.HtmlDecode(root.ToHtmlString());
            });
            var tabs=Regex.Matches(html,"<button\\b[^>]*\\brole=\"tab\"[^>]*>(.*?)</button>",RegexOptions.Singleline)
                .Select(match=>Regex.Replace(match.Groups[1].Value,"<[^>]+>","").Trim()).ToArray();
            string[] expected=kind switch{
                "Table"=>["C#","データ","アクセス履歴"],
                "ScalarFunction" or "TableFunction"=>["C#","実行計画","最適化","データ","実行履歴"],
                "RegisteredFunction"=>["C#・実行計画","データ","実行履歴","構造"],
                _=>["C#・実行計画","最適化","データ","実行履歴"]
            };
            Assert.Equal(expected.Select(tab=>表示文言.取得(tab)),tabs);
            Assert.Contains(表示文言.取得("未適用"),html);
            if(kind is "ScalarFunction" or "TableFunction"){
                Assert.DoesNotContain(表示文言.取得("定義を編集"),html);
            }else{
                Assert.Contains(表示文言.取得("定義を編集"),html);
            }
            Assert.Contains(表示文言.取得("DBを開く"),html);
            Assert.Contains("data-navigation-source=\"database\"",html);
            if(language=="en-US"){
                Assert.DoesNotContain("This definition is in the draft.",html);
            }else{
                Assert.DoesNotContain("この定義は下書きにあります。",html);
            }
        }finally{CultureInfo.CurrentUICulture=previous;}
    }
}
