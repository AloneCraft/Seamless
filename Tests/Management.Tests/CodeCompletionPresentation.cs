using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Seamless.Management;
using Seamless.Management.Components;

namespace Management.Tests;

public sealed class CodeCompletionPresentation{
    [Fact]
    public void ComparisonLinesPreserveLongBodiesWithoutAnExtraLine(){
        var body=string.Concat(Enumerable.Repeat("    // 繰り返し 🧭\r\n",1000))+"    int Value()=>1;";
        var source="class C{\r\n"+body+"\r\n}";
        ObjectDefinitionPart[] parts=[new("method","Member","Db.cs",source.IndexOf(body,StringComparison.Ordinal),body.Length,body)];
        var view=new 比較ソース範囲(source,parts);
        Assert.Equal(source.Replace("\r\n","\n",StringComparison.Ordinal),view.本文);
        Assert.Equal(1003,view.行番号.Length);
        if(Environment.GetEnvironmentVariable("SEAMLESS_MEASURE_COMPARE_LINES")=="1"){
            ThreadMeasurement.Run("Lines",()=>{
                for(var i=0;i<10;i++){_ = new 比較ソース範囲(source,parts);}
            });
        }
    }

    [Fact]
    public void EditorLinesKeepUnicodeSeparatorsInTheSameBrowserLine(){
        const string member="    string Text()=>@\"A\fB\u0085C\u2028D\u2029E\";";
        const string source="class C{\r\n"+member+"\r\n}";
        var comparison=new 比較ソース範囲(source,[new("method","Member","Db.cs",source.IndexOf(member,StringComparison.Ordinal),member.Length,member)]);
        Assert.Equal("class C{\n"+member+"\n}",comparison.本文);
        Assert.Equal(new[]{1,2,3},comparison.行番号);
        var index=comparison.本文.IndexOf("E\"",StringComparison.Ordinal);
        Assert.Equal(source.IndexOf("E\"",StringComparison.Ordinal)-1,comparison.元の位置(index));
    }

    [Fact]
    public void SelectedDeclarationKeepsItsUsingScopesForCompilation(){
        const string source="using Text = System.String;\nnamespace Db{\n    using Number = System.Int32;\n    class Other{}\n    class Selected{\n        public Text Describe(Number value)=>value.ToString();\n    }\n}";
        const string member="        public Text Describe(Number value)=>value.ToString();\n";
        var comparison=new 比較ソース範囲(source,[new("method","Member","Db.cs",source.IndexOf(member,StringComparison.Ordinal),member.Length,member)]);
        var tree=Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(comparison.本文);
        var compilation=Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("Selected",[tree],Seamless.Management.SourceEditor.PlatformReferences(),
            new(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
        Assert.DoesNotContain(compilation.GetDiagnostics(),diagnostic=>diagnostic.Severity==Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.DoesNotContain("class Other",comparison.本文);
    }

    [Fact]
    public void NodeComparisonKeepsWrappersAndOriginalLineNumbers(){
        const string source="namespace db1{\r\n    class Unrelated{}\r\n    namespace Views{\r\n        record struct Row(int Id);\r\n    }\r\n    static class Queries{\r\n        extension(string q){\r\n            public int Count(){\r\n                return q.Length;\r\n            }\r\n        }\r\n    }\r\n}";
        const string record="        record struct Row(int Id);\r\n";
        const string member="            public int Count(){\r\n                return q.Length;\r\n            }\r\n";
        var comparison=new 比較ソース範囲(source,[
            new("row","Record","Db.cs",source.IndexOf(record,StringComparison.Ordinal),record.Length,record),
            new("query","Member","Db.cs",source.IndexOf(member,StringComparison.Ordinal),member.Length,member)
        ]);
        Assert.Equal([1,3,4,5,6,7,8,9,10,11,12,13],comparison.行番号);
        Assert.DoesNotContain("Unrelated",comparison.本文);
        Assert.Contains("extension(string q){",comparison.本文);
        var index=source.ReplaceLineEndings("\n").IndexOf("q.Length",StringComparison.Ordinal);
        Assert.Equal(comparison.本文.IndexOf("q.Length",StringComparison.Ordinal),comparison.表示位置(index));
        Assert.Equal(index,comparison.元の位置(comparison.表示位置(index)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletionOnlyChangesTheSelectedDeclarationAndRejectsStaleText(bool stale){
        const string input="void M(){string text=\"\";text.Sub;}";
        const string before="class C { // preserved\n";
        var source=new SourceSnapshot("r1",[new("Code.cs",before+input+" int Other=42;}" )],[]);
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,NoScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            Editor? editor=null;string? changed=null;
            var root=await renderer.RenderComponentAsync<Editor>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<Editor>)(value=>editor=value)},{"値",input},{"補完範囲",new コード補完範囲(source,"Code.cs",before.Length,input.Length)},
                {"値変更時",EventCallback.Factory.Create<string>(new object(),(Action<string>)(value=>changed=value))}
            }));
            await editor!.補完要求Async(input.IndexOf("Sub",StringComparison.Ordinal)+3,input);
            var html=WebUtility.HtmlDecode(root.ToHtmlString());Assert.Contains("C#補完候補",html);Assert.Contains("Substring",html);Assert.Contains("Ctrl+Space",html);
            var result=(CodeCompletionResult)typeof(コードエディター).GetField("補完結果",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(editor)!;
            var index=Array.FindIndex(result.Items,item=>item.InsertText=="Substring");Assert.True(index>=0);
            var applied=await editor.補完適用Async(index,stale?input+" ":input);
            // 問い合わせに添えられた最新の本文は、補完が取り消されても親へ伝わる。
            if(stale){Assert.Null(applied);Assert.Equal(input+" ",changed);Assert.Contains("入力が変わった",WebUtility.HtmlDecode(root.ToHtmlString()));}
            else{
                Assert.NotNull(applied);Assert.Null(changed);
                Assert.Equal(input.Replace(".Sub;",".Substring;",StringComparison.Ordinal),applied.Text);
                await editor.入力を同期Async(applied.Text,1);
                Assert.Equal(applied.Text,changed);
            }
            Assert.Equal(before+input+" int Other=42;}",source.Files[0].Text);
        });
    }

    [Theory]
    [InlineData("q.Select(a=>a","\n;",")")]
    [InlineData("F(G(x","\n;","))")]
    [InlineData("F(x","",");")]
    [InlineData("F(x",", y);",null)]
    [InlineData("F(x",");",null)]
    [InlineData("x","\n;",null)]
    public async Task CompleteStatementRespectsTheEditableEnd(string input,string after,string? expected){
        const string before="class C { object M(){return ";
        var source=new SourceSnapshot("r1",[new("Code.cs",before+after+"\n}}")],[]);
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,NoScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            Editor? editor=null;
            await renderer.RenderComponentAsync<Editor>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<Editor>)(value=>editor=value)},{"値",input},{"補完範囲",new コード補完範囲(source,"Code.cs",before.Length,0)}
            }));
            var result=editor!.文の続きを取得(input.Length,input);
            if(expected is null){Assert.Null(result);return;}
            Assert.NotNull(result);
            var edit=System.Text.Json.JsonSerializer.SerializeToElement(result);
            Assert.Equal(expected,edit.GetProperty("text").GetString());
            Assert.Equal(0,edit.GetProperty("existing").GetInt32());
        });
    }

    [Fact]
    public async Task ReadOnlyEditorsDoNotExposeCompletionControls(){
        var source=new SourceSnapshot("r1",[new("Code.cs","class C {}")],[]);
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,NoScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var html=await renderer.Dispatcher.InvokeAsync(async()=>{
            var root=await renderer.RenderComponentAsync<コードエディター>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"値",source.Files[0].Text},{"読み取り専用か",true},{"補完範囲",new コード補完範囲(source,"Code.cs",0,10)}}));return root.ToHtmlString();
        });
        Assert.DoesNotContain("data-code-completion",html);
        Assert.DoesNotContain("Ctrl+Space",html);
    }
    public sealed class Editor:コードエディター{
        [Parameter]public Action<Editor> Capture{get;set;}=null!;
        protected override void OnInitialized()=>this.Capture(this);
    }
    private sealed class NoScripts:IJSRuntime{
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier,object?[]? args)=>throw new NotSupportedException();
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier,CancellationToken cancellationToken,object?[]? args)=>throw new NotSupportedException();
    }
}
