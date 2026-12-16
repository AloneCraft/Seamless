using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Seamless.Management;
using Seamless.Management.Components;

namespace Management.Tests;

// 比較エディターの新処理: 本文を送らず「版番号 + 変更」だけを受け取る。版が合わない問い合わせは断る。
public sealed class ComparisonEditorVersioning{
    private const string path="relations.cs";
    [Theory]
    [InlineData("new",false,true)]
    [InlineData("removed",true,false)]
    [InlineData("changed",true,true)]
    public async Task CopyRequiresTheCorrespondingFile(string scenario,bool left,bool right){
        var definition=new Definition("relations","Relations",DefinitionKind.Database,"Relations.Db","",new("1",[new(path,NativeRelations.Source)],[]));
        await using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,NoScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            var output=await renderer.RenderComponentAsync<変更ソース表示>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"定義",definition},{"公開",scenario=="new"?null:definition.Source with{Files=[new(path,NativeRelations.Source+"\n// published")]}},
                {"削除予定か",scenario=="removed"},{"表示対象ファイル",new[]{path}}
            }));
            var html=output.ToHtmlString();
            Assert.Equal(left,html.Contains("data-比較コードコピー=\"a\"",StringComparison.Ordinal));
            Assert.Equal(right,html.Contains("data-比較コードコピー=\"b\"",StringComparison.Ordinal));
        });
    }

    [Fact]
    public Task MissingBuildCopyTargetDoesNotReturnEmptyClipboardText()=>Run(false,async(view,file)=>{
        版を進める(view,"published","draft");
        var error=await Assert.ThrowsAsync<ManagementException>(()=>view.BuildCopyV(file,現在の版(view),false));
        Assert.Equal("Conflict",error.Code);
    });

    [Fact]
    public Task RejectedFlushStopsTheOperationAndCanBeRetried()=>Run(true,async(view,file)=>{
        var scripts=new NoScripts();
        typeof(変更ソース表示).GetField("操作",BindingFlags.NonPublic|BindingFlags.Instance)!.SetValue(view,scripts);
        Assert.False(await view.入力を待つAsync());
        scripts.Confirmed=true;
        Assert.True(await view.入力を待つAsync());
    });

    private static async Task Run(bool editable,Func<変更ソース表示,string,Task> body){
        var definition=new Definition("relations","Relations",DefinitionKind.Database,"Relations.Db","",new("1",[new(path,NativeRelations.Source)],[]));
        await using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,NoScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            変更ソース表示? view=null;
            await renderer.RenderComponentAsync<Capturing>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<変更ソース表示>)(value=>view=value)},{"定義",definition},{"公開",definition.Source with{Files=[new(path,NativeRelations.Source+"\n// Published version")]}},{"編集可能か",editable}
            }));
            await body(view!,path);
        });
    }

    private static (string 左,string 右)? 版の本文(変更ソース表示 view,string パス,int 版)=>
        ((string 左,string 右)?)typeof(変更ソース表示).GetMethod("版の本文",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(view,[パス,版]);
    private static void 版を進める(変更ソース表示 view,string 左,string 右,string パス=path)=>
        typeof(変更ソース表示).GetMethod("版を進める",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(view,[パス,左,右]);
    private static int 現在の版(変更ソース表示 view)=>
        (int)typeof(変更ソース表示).GetField("編集版",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(view)!;
    private static (string 左,string 右) 表示本文(変更ソース表示 view,string パス=path){
        var files=(SourceFileChange[])typeof(変更ソース表示).GetMethod("ファイルを集める",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(view,null)!;
        var shown=((string,string,比較ソース範囲?,比較ソース範囲?))typeof(変更ソース表示).GetMethod("ファイルの表示",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(view,[files.First(f=>f.Path==パス)])!;
        return (shown.Item1,shown.Item2);
    }

    [Fact]
    public async Task OnlyTheVersionTheBrowserHoldsIsAccepted()=>await Run(false,async(view,パス)=>{
        var (左,右)=表示本文(view);
        // ブラウザーへ本文を渡した直後の版だけが一致する。
        版を進める(view,左,右);
        var version=現在の版(view);
        Assert.NotNull(版の本文(view,パス,version));
        Assert.Null(版の本文(view,パス,version-1));
        Assert.Null(版の本文(view,パス,version+1));
        Assert.Null(版の本文(view,"other.cs",version));
        // 版つきの問い合わせも、古い版・先の版では何も返さない。
        Assert.Null(await view.CompleteV(パス,version+1,0));
        Assert.Null(await view.SignatureV(パス,version-1,0));
        Assert.Null(await view.QuickFixesV(パス,version-1,0));
        Assert.Null(await view.ClosingV(パス,version-1,0));
        Assert.Null(await view.HoverV(パス,version-1,0,true));
        Assert.Null(await view.SymbolsV(パス,version-1,0,true));
        Assert.Null(await view.DefinitionV(パス,version-1,0,true,1));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefinitionUsesTheSelectedSideAndOpensTheSourceFile(bool draft){
        const string caller="Caller.cs",target="Target.cs";
        const string call="class Caller{int Read(){var value=Targets.Value();return value;}}";
        const string published="// published\r\nclass Targets{internal static int Value()=>1;}";
        const string edited="// draft\r\n\r\nclass Targets{internal static int Value()=>2;}";
        var definition=new Definition("sample","Sample",DefinitionKind.Database,"Caller","",new("1",[new(caller,call),new(target,edited)],[]));
        var source=definition.Source with{Files=[new(caller,call),new(target,published)]};
        await using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,NoScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            変更ソース表示? view=null;
            (string パス,int 位置,bool 下書きか)? opened=null;
            await renderer.RenderComponentAsync<Capturing>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<変更ソース表示>)(value=>view=value)},{"定義",definition},{"公開",source},
                {"全CSharpを表示か",true},{"全定義表示か",true},{"初回表示位置",(caller,0)},
                {"定義を開く時",(Func<(string パス,int 位置,bool 下書きか,string 本文),Task<bool>>)(value=>{
                    opened=(value.パス,value.位置,value.下書きか);
                    Assert.Equal(draft?edited:published,value.本文);
                    return Task.FromResult(true);
                })}
            }));
            版を進める(view!,call,call,caller);
            var version=現在の版(view!);
            var use=call.LastIndexOf("value",StringComparison.Ordinal);
            Assert.Equal(call.IndexOf("value",StringComparison.Ordinal),await view!.DefinitionV(caller,version,use,draft,1));
            Assert.Null(opened);
            var scripts=new NoScripts();
            typeof(変更ソース表示).GetField("操作",BindingFlags.NonPublic|BindingFlags.Instance)!.SetValue(view,scripts);
            var reference=call.IndexOf("Value",StringComparison.Ordinal);
            Assert.Null(await view.DefinitionV(caller,version,reference,draft,2));
            Assert.Null(opened);
            scripts.Confirmed=true;
            Assert.Equal(-1,await view.DefinitionV(caller,version,reference,draft,3));
            var declaration=(draft?edited:published).ReplaceLineEndings("\n").IndexOf("Value",StringComparison.Ordinal);
            Assert.Equal((target,declaration,draft),opened);
        });
    }

    [Theory]
    [InlineData("見本.rel","商品",false,false)]
    [InlineData("見本.rel","在庫数",true,false)]
    [InlineData("見本.REL","商品",true,false)]
    [InlineData("RELサンプル.cs","DatabaseContainerOptions",true,true)]
    public async Task OnlyCSharpFilesShowIdentifierHints(string selectedPath,string identifier,bool draft,bool hasHint){
        const string csharpPath="RELサンプル.cs";
        var relationalPath=hasHint?"見本.rel":selectedPath;
        SourceFile[] files=[new(csharpPath,ReadSample(csharpPath)),new(relationalPath,ReadSample("見本.rel"))];
        var definition=new Definition("sample","Sample",DefinitionKind.Database,"RELサンプル.Database","",new("1",files,[]));
        var parts=files.Select(file=>new ObjectDefinitionPart(file.Path,"Member",file.Path,0,file.Text.Length,file.Text)).ToArray();
        await using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,NoScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            変更ソース表示? view=null;
            await renderer.RenderComponentAsync<Capturing>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<変更ソース表示>)(value=>view=value)},{"定義",definition},{"公開",definition.Source},
                {"比較宣言",(parts,parts)},{"全定義表示か",true},{"初回表示位置",(selectedPath,0)}
            }));
            Assert.NotNull(view);
            var (左,右)=表示本文(view,selectedPath);
            版を進める(view,左,右,selectedPath);
            var version=現在の版(view);
            Assert.NotNull(版の本文(view,selectedPath,version));
            var position=(draft?右:左).IndexOf(identifier,StringComparison.Ordinal);
            Assert.True(position>=0);
            var hint=await view.HoverV(selectedPath,version,position,draft);
            if(hasHint){
                var result=Assert.IsType<IdentifierHint>(hint);
                Assert.Contains(identifier,result.Declaration);
                Assert.Null(await view.HoverV(selectedPath,version-1,position,draft));
                Assert.Null(await view.HoverV(relationalPath,version,position,draft));
            }else{
                Assert.Null(hint);
            }
        });
    }

    [Fact]
    public async Task RegisteredQueryDraftCompletesMembersOfItsPublishedDatabase(){
        const string queryPath="Query.cs";
        const string prefix="q.在庫切れ";
        const string text="""
            namespace RELサンプル;
            public static partial class SampleQuery{
                extension(global::RELサンプル.Database.IReader q){
                    public object Run=>q.在庫切れ商品;
                }
            }
            """;
        var database=new Definition("sample","Sample",DefinitionKind.Database,"RELサンプル.Database","",new("1",[
            new("RELサンプル.cs",ReadSample("RELサンプル.cs")),new("見本.rel",ReadSample("見本.rel"))
        ],[]));
        var query=new Definition("query",database.Database,DefinitionKind.Query,"RELサンプル.SampleQuery","Run",new("1",[new(queryPath,text)],[]));
        var target=new CatalogObject("registered:query","Run","","RegisteredFunction","");
        var parts=Seamless.Management.DatabaseDesigner.ReadObjectDefinition(query,target).Parts;
        await using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,NoScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            変更ソース表示? view=null;
            await renderer.RenderComponentAsync<Capturing>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<変更ソース表示>)(value=>view=value)},{"定義",query},{"編集可能か",true},
                {"対象一覧",new[]{target}},{"下書き部分一覧",parts},{"全定義表示か",true},
                {"クエリコピー入力",(database,query)}
            }));
            var (left,right)=表示本文(view!,queryPath);
            版を進める(view!,left,right,queryPath);
            var version=現在の版(view!);
            var position=right.IndexOf(prefix,StringComparison.Ordinal)+prefix.Length;
            Assert.True(position>=prefix.Length);
            var result=Assert.IsType<CodeCompletionResult>(await view!.CompleteV(queryPath,version,position));
            Assert.Contains(result.Items,item=>item.InsertText=="在庫切れ商品");
            Assert.Equal("在庫切れ商品",right.Substring(result.Start,result.Length));
            Assert.Null(await view.CompleteV(queryPath,version-1,position));
        });
    }

    [Fact]
    public async Task RelationalBodyEditsKeepTheOtherDeclarationsAndAdvanceTheVersion(){
        const string rel="見本.rel";
        var text=ReadSample(rel);
        var definition=new Definition("sample","Sample",DefinitionKind.Database,"RELサンプル.Database","",new("1",[new("RELサンプル.cs",ReadSample("RELサンプル.cs")),new(rel,text)],[]));
        var target=Assert.Single(Seamless.Management.DatabaseDesigner.Objects(definition),item=>item.Id=="顧客別注文件数");
        var part=Assert.IsType<ObjectDefinitionPart>(Seamless.Management.DatabaseDesigner.ReadRelationalMemberPart(definition,target));
        await using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,NoScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            変更ソース表示? view=null;Definition? updated=null;
            await renderer.RenderComponentAsync<Capturing>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<変更ソース表示>)(value=>view=value)},{"定義",definition},{"公開",definition.Source},{"編集可能か",true},
                {"対象一覧",new[]{target}},{"下書き部分一覧",new[]{part}},{"公開部分一覧",new[]{part}},{"全定義表示か",true},
                {"変更時",(Func<(Definition 元,Definition 更新),bool>)(pair=>{updated=pair.更新;return true;})}
            }));
            var (left,right)=表示本文(view!,rel);
            Assert.DoesNotContain("在庫切れ商品",right);
            版を進める(view!,left,right,rel);
            var version=現在の版(view!);
            var offset=right.IndexOf("count()",StringComparison.Ordinal)+"count(".Length;
            Assert.True(offset>"count(".Length);
            Assert.True(await view!.EditV(rel,version,[new(offset,offset," ")]));
            Assert.Equal(version+1,現在の版(view));
            var absolute=part.Start+part.Text.IndexOf("count()",StringComparison.Ordinal)+"count(".Length;
            Assert.Equal(text.Insert(absolute," "),updated!.Source.Files.Single(file=>file.Path==rel).Text);
            Assert.False(await view.EditV(rel,version,[new(offset,offset," ")]));
        });
    }

    private static string ReadSample(string name){
        using var stream=typeof(Seamless.Management.Server.RelationalSampleDatabase).Assembly
            .GetManifestResourceStream("Seamless.Management.RelationalSample."+name)!;
        using var reader=new StreamReader(stream);
        return reader.ReadToEnd();
    }
    [Fact]
    public async Task RelationalDefinitionTabEditsAnEntireFileAtItsCurrentVersion(){
        const string rel="見本.rel";
        var text="// 🧭\r\n// 説明\n"+ReadSample(rel);
        var definition=new Definition("sample","Sample",DefinitionKind.Database,"RELサンプル.Database","",new("1",[
            new("RELサンプル.cs",ReadSample("RELサンプル.cs")),new(rel,text)
        ],[]));
        await using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,NoScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            変更ソース表示? view=null;
            Definition? updated=null;
            await renderer.RenderComponentAsync<Capturing>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<変更ソース表示>)(value=>view=value)},{"定義",definition},{"公開",definition.Source},
                {"編集可能か",true},{"REL全文編集か",true},{"全定義表示か",true},{"表示対象ファイル",new[]{rel}},
                {"変更時",(Func<(Definition 元,Definition 更新),bool>)(pair=>{updated=pair.更新;return true;})}
            }));
            var (left,right)=表示本文(view!,rel);
            Assert.Equal(text.ReplaceLineEndings("\n"),right);
            版を進める(view!,left,right,rel);
            var version=現在の版(view!);
            const string oldName="在庫切れ商品";
            const string newName="在庫切れ一覧";
            var offset=right.IndexOf(oldName,StringComparison.Ordinal);
            Assert.False(await view!.EditV(rel,version,[new(offset,offset+1,""),new(offset,offset," ")]));
            Assert.Null(updated);
            Assert.True(await view.EditV(rel,version,[new(offset,offset+oldName.Length,newName),new(right.Length,right.Length,"\n// 末尾\fA\u0085B\u2028C\u2029D")]));
            Assert.Equal(definition.Source.Files[0],updated!.Source.Files[0]);
            Assert.Equal(text.Replace(oldName,newName,StringComparison.Ordinal)+"\r\n// 末尾\fA\u0085B\u2028C\u2029D",updated.Source.Files[1].Text);
            Assert.EndsWith("\n// 末尾\fA\u0085B\u2028C\u2029D",表示本文(view,rel).右);
            Assert.False(await view.EditV(rel,version,[new(offset,offset+oldName.Length,newName)]));
        });
    }

    [Fact]
    public async Task BodyChangedOnTheServerSideMakesTheOldVersionStale()=>await Run(false,async(view,パス)=>{
        var (左,右)=表示本文(view);
        // ブラウザーの本文(版の右)とサーバーの本文が食い違うと、同じ版番号でも受け付けない。
        版を進める(view,左,右+"\n// browser only");
        Assert.Null(版の本文(view,パス,現在の版(view)));
        await Task.CompletedTask;
    });

    [Fact]
    public async Task RejectedEditsDoNotAdvanceTheVersion()=>await Run(true,async(view,パス)=>{
        var (左,右)=表示本文(view);
        版を進める(view,左,右);
        var version=現在の版(view);
        var change=new 変更ソース表示.比較入力変更(0,0,"x");
        // 古い版・先の版・空の変更は断り、版を進めない。
        Assert.False(await view.EditV(パス,version-1,[change]));
        Assert.False(await view.EditV(パス,version+1,[change]));
        Assert.False(await view.EditV(パス,version,[]));
        Assert.Equal(version,現在の版(view));
        // 編集できない画面(読み取り専用)では、版が合っていても受け付けない。
    });

    [Fact]
    public async Task ReadOnlyViewRejectsEditsEvenWithTheRightVersion()=>await Run(false,async(view,パス)=>{
        var (左,右)=表示本文(view);
        版を進める(view,左,右);
        var version=現在の版(view);
        Assert.False(await view.EditV(パス,version,[new 変更ソース表示.比較入力変更(0,0,"x")]));
        Assert.Equal(version,現在の版(view));
    });

    // 受け付けた編集は、ビューの本体だけを書き換え、サーバーの本文と版を1つだけ進める。続けて同じ版で送ると断られる。
    [Theory]
    [InlineData("individual")]
    [InlineData("schema")]
    [InlineData("database")]
    public async Task AcceptedEditChangesOnlyTheViewBodyAndAdvancesTheVersionOnce(string scope){
        var definition=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("db0","db0");
        definition=Seamless.Management.DatabaseDesigner.AddSchema(definition,"Sales");
        definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("t0","Sales",[new("Id","int",true)],[]));
        definition=Seamless.Management.DatabaseDesigner.CreateStarterView(definition,"v1","Sales",type=>"return q.t0.Where(row=>row.Id>0).Select(row=>new "+type+"(row.Id));");
        // 1文字の修正では、同じ本体内の混在する改行も変更しない。
        var originalFile=Assert.Single(definition.Source.Files);
        definition=definition with{Source=definition.Source with{Files=[originalFile with{
            Text=originalFile.Text.Replace("return q.t0","// 🧭"+new string('\f',64)+"\r\nreturn q.t0",StringComparison.Ordinal).Replace(".Select(row=>","\n.Select(row=>",StringComparison.Ordinal)
        }]}};
        var objects=Seamless.Management.DatabaseDesigner.Objects(definition);
        var parts=objects.Where(item=>item.Kind=="View").SelectMany(item=>Seamless.Management.DatabaseDesigner.ReadObjectDefinition(definition,item).Parts).ToArray();
        var file=Assert.Single(definition.Source.Files);
        var published=definition with{Source=definition.Source with{Files=[file with{Text=file.Text.Replace("row.Id>0","row.Id>1",StringComparison.Ordinal)}]}};
        var publishedParts=Seamless.Management.DatabaseDesigner.Objects(published).Where(item=>item.Kind=="View")
            .SelectMany(item=>Seamless.Management.DatabaseDesigner.ReadObjectDefinition(published,item).Parts).ToArray();
        await using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,NoScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            変更ソース表示? view=null;Definition? updated=null;
            await renderer.RenderComponentAsync<Capturing>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<変更ソース表示>)(value=>view=value)},{"定義",definition},{"公開",published.Source},{"編集可能か",true},
                {"対象一覧",objects},{"下書き部分一覧",scope=="individual"?parts:null},{"公開部分一覧",scope=="individual"?publishedParts:[]},
                {"全定義表示か",true},{"全CSharpを表示か",scope=="database"},{"表示対象ファイル",scope=="schema"?new[]{file.Path}:null},
                {"変更時",(Func<(Definition 元,Definition 更新),bool>)(pair=>{updated=pair.更新;return true;})}
            }));
            var (左,右)=表示本文(view!,file.Path);
            版を進める(view!,左,右,file.Path);
            var version=現在の版(view!);
            if(scope=="individual"){
                var position=右.IndexOf("row.Id>0",StringComparison.Ordinal);
                Assert.NotNull(await view!.SymbolsV(file.Path,version,position,true));
                if(Environment.GetEnvironmentVariable("SEAMLESS_MEASURE_SYMBOLS")=="1"){
                    using var process=System.Diagnostics.Process.GetCurrentProcess();
                    for(var round=0;round<6;round++){
                        var g0=GC.CollectionCount(0);var g1=GC.CollectionCount(1);var g2=GC.CollectionCount(2);
                        var pause=GC.GetTotalPauseDuration();
                        var cpu=process.TotalProcessorTime;
                        var start=System.Diagnostics.Stopwatch.GetTimestamp();
                        var bytes=GC.GetTotalAllocatedBytes(true);
                        for(var i=0;i<20;i++){Assert.NotNull(await view.SymbolsV(file.Path,version,position,true));}
                        bytes=GC.GetTotalAllocatedBytes(true)-bytes;
                        var elapsed=System.Diagnostics.Stopwatch.GetElapsedTime(start);
                        process.Refresh();
                        Console.WriteLine($"CompareSymbols {round} {bytes} {elapsed.TotalMilliseconds:F3} {(process.TotalProcessorTime-cpu).TotalMilliseconds:F3} {GC.CollectionCount(0)-g0}/{GC.CollectionCount(1)-g1}/{GC.CollectionCount(2)-g2} {(GC.GetTotalPauseDuration()-pause).TotalMilliseconds:F3} {process.PeakWorkingSet64}");
                    }
                }
                var original=published.Source.Files[0];
                published.Source.Files[0]=original with{Text=original.Text.Replace("row.Id>1","row.Id>5",StringComparison.Ordinal)};
                Assert.Null(await view.SymbolsV(file.Path,version,position,true));
                published.Source.Files[0]=original;
                Assert.NotNull(await view.SymbolsV(file.Path,version,position,true));
            }
            var at=右.IndexOf(">0",StringComparison.Ordinal);
            Assert.True(at>=0);
            Assert.True(await view!.EditV(file.Path,version,[new 変更ソース表示.比較入力変更(at+1,at+2,"2/*A\fB\u0085C\u2028D\u2029E*/")]));
            Assert.Equal(version+1,現在の版(view!));
            var text=Assert.Single(updated!.Source.Files).Text;
            Assert.Contains("row.Id>2",text);
            Assert.Equal(file.Text.Replace("row.Id>0","row.Id>2/*A\fB\u0085C\u2028D\u2029E*/",StringComparison.Ordinal),text);
            var updatedFile=Assert.Single(updated.Source.Files);
            var queryPosition=text.Replace("\r\n","\n",StringComparison.Ordinal).IndexOf("row.Id>2",StringComparison.Ordinal);
            Assert.Equal("Sales",Seamless.Management.DatabaseDesigner.ReadSchemaAtSourcePosition(updated,updatedFile,queryPosition));
            // 同じ版でもう一度送ると、もう古い版なので断る。
            Assert.False(await view.EditV(file.Path,version,[new 変更ソース表示.比較入力変更(at+1,at+2,"2")]));
            Assert.Equal(version+1,現在の版(view));
        });
    }

    public sealed class Capturing:変更ソース表示{
        [Parameter]public Action<変更ソース表示> Capture{get;set;}=null!;
        protected override void OnInitialized()=>this.Capture(this);
    }
    // 描画はせず、編集の同期結果だけを返す。
    private sealed class NoScripts:IJSRuntime,IJSObjectReference{
        internal bool Confirmed{get;set;}
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier,object?[]? args)=>
            identifier is "flush" or "isDefinitionCurrent"?ValueTask.FromResult((TValue)(object)this.Confirmed):this.Result<TValue>();
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier,CancellationToken cancellationToken,object?[]? args)=>this.Result<TValue>();
        private ValueTask<TValue> Result<TValue>()=>ValueTask.FromResult(typeof(TValue)==typeof(IJSObjectReference)?(TValue)(object)this:default!);
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }
}
