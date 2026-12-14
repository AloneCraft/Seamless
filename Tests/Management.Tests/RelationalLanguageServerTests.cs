using System.Text;
using System.Text.Json;
using Seamless.Management.Server;
namespace Management.Tests;
public sealed class RelationalLanguageServerTests{
    private static Task<JsonElement[]> Exchange(params (string Method,object Parameters)[] requests)=>
        ExchangeWithOptions(null,requests);
    private static async Task<JsonElement[]> ExchangeWithOptions(object? initializationOptions,params (string Method,object Parameters)[] requests){
        using var input=new MemoryStream();
        using var output=new MemoryStream();
        var id=0;
        void Send(string method,object parameters){
            object message=method is "exit" or "textDocument/didOpen" or "textDocument/didChange"?
                new{jsonrpc="2.0",method,@params=parameters}:new{jsonrpc="2.0",method,id=++id,@params=parameters};
            var body=JsonSerializer.SerializeToUtf8Bytes(message);
            input.Write(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"));
            input.Write(body);
        }
        Send("initialize",new{initializationOptions,capabilities=new{workspace=new{workspaceEdit=new{documentChanges=true,changeAnnotationSupport=new{}}}}});
        foreach(var (method,args) in requests){Send(method,args);}
        Send("shutdown",new{});
        Send("exit",new{});
        input.Position=0;
        Assert.Equal(0,await RelationalLanguageServer.RunAsync(input,output,CancellationToken.None));
        var bytes=output.ToArray();
        var messages=new List<JsonElement>();
        for(var offset=0;offset<bytes.Length;){
            var end=bytes.AsSpan(offset).IndexOf("\r\n\r\n"u8);
            Assert.True(end>0);
            var count=int.Parse(Encoding.ASCII.GetString(bytes,offset,end).Split(':')[1]);
            offset+=end+4;
            messages.Add(JsonSerializer.Deserialize<JsonElement>(bytes.AsSpan(offset,count)));
            offset+=count;
        }
        return messages.ToArray();
    }
    [Fact]
    public async Task OnlyEditorsProvidingLinkedUndoAdvertiseTheLocalCommand(){
        async Task<JsonElement> Initialize(object? options)=>
            (await ExchangeWithOptions(options))[0].GetProperty("result").GetProperty("capabilities");
        Assert.False((await Initialize(null)).TryGetProperty("executeCommandProvider",out _));
        Assert.False((await Initialize(new{_seamlessApplyChanges=false})).TryGetProperty("executeCommandProvider",out _));
        var provider=(await Initialize(new{_seamlessApplyChanges=true})).GetProperty("executeCommandProvider");
        Assert.Equal("seamless.applyChanges",Assert.Single(provider.GetProperty("commands").EnumerateArray()).GetString());
    }
    private static string Document(){
        var directory=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"lsp-"+Guid.NewGuid().ToString("N"),"Server","Database");
        Directory.CreateDirectory(directory);
        using var resource=typeof(RelationalSampleDatabase).Assembly.GetManifestResourceStream("Seamless.Management.RelationalSample.RELサンプル.cs")!;
        using var reader=new StreamReader(resource);
        File.WriteAllText(Path.Combine(directory,"RELサンプル.cs"),reader.ReadToEnd());
        return new Uri(Path.Combine(directory,"見本.rel")).AbsoluteUri;
    }
    [Fact]
    public async Task BoundParameterRenamePreservesQualifiedColumnAndStrings(){
        var uri=Document();
        const string text="顧客の注文(int 顧客ID)\r\n    注文\r\n    where 注文.顧客ID == 顧客ID\r\n\r\n対象 = 顧客 |> where 名前 == \"顧客ID\"";
        var textDocument=new{uri};
        var position=new{line=2,character=23};
        var responses=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=3,text}}),
            ("textDocument/hover",new{textDocument,position}),
            ("textDocument/rename",new{textDocument,position,newName="依頼顧客"}),
            ("textDocument/definition",new{textDocument,position=new{line=2,character=14}}));
        Assert.Empty(responses[1].GetProperty("params").GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("int 顧客ID",responses[2].GetProperty("result").GetProperty("contents").GetProperty("value").GetString());
        var change=Assert.Single(responses[3].GetProperty("result").GetProperty("documentChanges").EnumerateArray());
        Assert.Equal(3,change.GetProperty("textDocument").GetProperty("version").GetInt32());
        var edits=change.GetProperty("edits").EnumerateArray().ToArray();
        Assert.Equal(2,edits.Length);
        Assert.Equal(0,edits[0].GetProperty("range").GetProperty("start").GetProperty("line").GetInt32());
        Assert.Equal(2,edits[1].GetProperty("range").GetProperty("start").GetProperty("line").GetInt32());
        Assert.Equal(21,edits[1].GetProperty("range").GetProperty("start").GetProperty("character").GetInt32());
        var target=responses[4].GetProperty("result").GetProperty("uri").GetString()!;
        Assert.StartsWith("file:///",target);
        Assert.EndsWith("RELサンプル.cs",new Uri(target).LocalPath);
    }
    [Fact]
    public async Task RenameFollowsGeneratedReaderMethodButLeavesUnrelatedCSharpAlone(){
        var uri=Document();
        var root=Path.GetDirectoryName(new Uri(uri).LocalPath)!;
        File.WriteAllText(Path.Combine(root,"Calls.cs"),"""
            namespace RELサンプル;
            public static class Calls{
                public static object Find(Database.IReader reader)=>reader.顧客の注文(1);
                public static string 顧客の注文(int number)=>"顧客の注文";
                public static string Local()=>顧客の注文(1);
            }
            """);
        const string text="顧客の注文(int 顧客ID)\n    注文\n    where 注文.顧客ID == 顧客ID";
        var responses=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=1,text}}),
            ("textDocument/rename",new{textDocument=new{uri},position=new{line=0,character=1},newName="注文検索"}));
        var edits=responses[2].GetProperty("result").GetProperty("documentChanges");
        Assert.Equal(2,edits.GetArrayLength());
        Assert.EndsWith("/Calls.cs",edits[1].GetProperty("textDocument").GetProperty("uri").GetString());
        var replacement=Assert.Single(edits[1].GetProperty("edits").EnumerateArray());
        Assert.Equal(2,replacement.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32());
        Assert.Equal("注文検索",replacement.GetProperty("newText").GetString());
        var annotation=replacement.GetProperty("annotationId").GetString()!;
        Assert.True(responses[2].GetProperty("result").GetProperty("changeAnnotations").GetProperty(annotation).GetProperty("needsConfirmation").GetBoolean());
    }
    [Fact]
    public async Task SchemaRenameKeepsUnrelatedNamespacesAndUnqualifiedNames(){
        var uri=Document();
        var root=Path.GetDirectoryName(new Uri(uri).LocalPath)!;
        File.WriteAllText(Path.Combine(root,"Sales.cs"),"""
            namespace RELサンプル.Relations.Sales{
                public partial struct 明細{
                    [Seamless.Database.Key] public partial int 明細ID{get;}
                }
            }
            namespace Unrelated.Sales{public class Example{}}
            """);
        const string text="schema Sales\n    全件 = 明細\n\n確認 = Sales.全件";
        var responses=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=1,text}}),
            ("textDocument/rename",new{textDocument=new{uri},position=new{line=0,character=8},newName="販売"}));
        Assert.False(responses[2].TryGetProperty("error",out _),responses[2].ToString());
        var documents=responses[2].GetProperty("result").GetProperty("documentChanges").EnumerateArray().ToArray();
        Assert.Equal(2,documents.Length);
        Assert.Equal(2,documents[0].GetProperty("edits").GetArrayLength());
        var entry=Assert.Single(documents[1].GetProperty("edits").EnumerateArray());
        Assert.Equal(0,entry.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32());
    }
    [Fact]
    public async Task RenameSourceRelationAndColumnUsesCSharpDefinitions(){
        var uri=Document();
        var root=Path.GetDirectoryName(new Uri(uri).LocalPath)!;
        File.WriteAllText(Path.Combine(root,"Calls.cs"),"""
            namespace RELサンプル;
            static class Calls{
                static int Read(Relations.注文 row)=>row.顧客ID;
                static int Other(Relations.顧客 row)=>row.顧客ID;
            }
            """);
        const string text="顧客の注文(int 顧客ID)\n    注文\n    where 注文.顧客ID == 顧客ID";
        var responses=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=1,text}}),
            ("textDocument/rename",new{textDocument=new{uri},position=new{line=2,character=14},newName="注文者ID"}),
            ("textDocument/rename",new{textDocument=new{uri},position=new{line=1,character=5},newName="注文票"}));
        foreach(var id in new[]{2,3}){
            Assert.False(responses[id].TryGetProperty("error",out _),responses[id].ToString());
            Assert.True(responses[id].GetProperty("result").ValueKind==JsonValueKind.Object,responses[id].ToString());
            var documents=responses[id].GetProperty("result").GetProperty("documentChanges").EnumerateArray().ToArray();
            Assert.Equal(3,documents.Length);
            var caller=Assert.Single(documents,item=>item.GetProperty("textDocument").GetProperty("uri").GetString()!.EndsWith("/Calls.cs",StringComparison.Ordinal));
            var call=Assert.Single(caller.GetProperty("edits").EnumerateArray());
            Assert.Equal(2,call.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32());
            Assert.Equal(id==2?1:2,documents[0].GetProperty("edits").GetArrayLength());
        }
    }
    private static string ClientDirectory(string uri){
        var root=Path.GetDirectoryName(new Uri(uri).LocalPath)!;
        var path=Path.GetFullPath(Path.Combine(root,"..","..","Client"));
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path,"Client.csproj"),"<Project/>");
        return path;
    }
    [Fact]
    public async Task DuplicateRelFilesStopSignatureEditsEvenAfterOpeningTheFirstFile(){
        var uri=Document();
        var directory=Path.GetDirectoryName(new Uri(uri).LocalPath)!;
        var second=Path.Combine(directory,"Caller.rel");
        const string text="int 差(int 先, int 後) = 先 - 後";
        const string caller="int 利用() = 差(10,2)";
        var point=new{line=0,character=text.IndexOf('先')};
        var action=new{textDocument=new{uri},range=new{start=point,end=point}};
        var rename=new{textDocument=new{uri},position=new{line=0,character=4},newName="差額"};
        File.WriteAllText(second,caller);
        var disk=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=1,text}}),
            ("textDocument/codeAction",action),
            ("textDocument/rename",rename));
        Assert.Contains(disk[1].GetProperty("params").GetProperty("diagnostics").EnumerateArray(),item=>item.GetProperty("code").GetString()=="REL0002");
        Assert.Empty(disk[2].GetProperty("result").EnumerateArray());
        Assert.Contains("1ファイル",disk[3].GetProperty("error").GetProperty("message").GetString());
        File.WriteAllText(second,"database Other.Database\n    元 = 商品");
        var unsaved=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=1,text}}),
            ("textDocument/codeAction",action),
            ("textDocument/didOpen",new{textDocument=new{uri=new Uri(second).AbsoluteUri,version=1,text=caller}}),
            ("textDocument/codeAction",action));
        Assert.NotEmpty(unsaved[2].GetProperty("result").EnumerateArray());
        Assert.Empty(unsaved[^2].GetProperty("result").EnumerateArray());
    }
    [Fact]
    public async Task RecursiveAndIncompleteDeclarationsNeverOfferUnsafeRewrites(){
        var uri=Document();
        const string text="rec 部品一覧 =\n    部品構成\n    union\n        部品一覧\n\n一覧 = 部品一覧";
        var point=new{line=5,character=5};
        var action=new{textDocument=new{uri},range=new{start=point,end=point}};
        var recursive=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=1,text}}),
            ("textDocument/codeAction",action));
        Assert.Empty(recursive[1].GetProperty("params").GetProperty("diagnostics").EnumerateArray());
        Assert.DoesNotContain(recursive[2].GetProperty("result").EnumerateArray(),item=>item.GetProperty("kind").GetString()=="refactor.inline");
        var incomplete=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=1,text=text+" |> where ("}}),
            ("textDocument/codeAction",action));
        Assert.NotEmpty(incomplete[1].GetProperty("params").GetProperty("diagnostics").EnumerateArray());
        Assert.Empty(incomplete[2].GetProperty("result").EnumerateArray());
    }
    [Fact]
    public async Task ExtractAndInlineSetPrefixPreserveTheRemainingSteps(){
        var uri=Document();
        const string left="商品 |> where 在庫数 > 0";
        const string right="union (商品 |> where 商品ID == 2)";
        const string suffix="except (商品 |> where 商品ID == 1)";
        const string text="対象 =\r\n    "+left+"\r\n    "+right+"\r\n    "+suffix;
        var range=new{start=new{line=1,character=4},end=new{line=2,character=4+right.Length}};
        var extract=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=1,text}}),
            ("textDocument/codeAction",new{textDocument=new{uri},range}));
        Assert.Empty(extract[1].GetProperty("params").GetProperty("diagnostics").EnumerateArray());
        var action=Assert.Single(extract[2].GetProperty("result").EnumerateArray(),item=>item.GetProperty("kind").GetString()=="refactor.extract");
        var edits=action.GetProperty("edit").GetProperty("documentChanges")[0].GetProperty("edits");
        Assert.Equal(2,edits.GetArrayLength());
        Assert.Equal("抽出",edits[0].GetProperty("newText").GetString());
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(range),edits[0].GetProperty("range")));
        var addition=edits[1].GetProperty("newText").GetString();
        Assert.Contains("抽出 = "+left+" |> "+right+"\r\n",addition);
        var next="対象 =\r\n    抽出\r\n    "+suffix+addition;
        var position=new{line=1,character=5};
        var inline=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=2,text=next}}),
            ("textDocument/codeAction",new{textDocument=new{uri},range=new{start=position,end=position}}));
        Assert.Empty(inline[1].GetProperty("params").GetProperty("diagnostics").EnumerateArray());
        var inverse=Assert.Single(inline[2].GetProperty("result").EnumerateArray(),item=>item.GetProperty("kind").GetString()=="refactor.inline");
        var edit=Assert.Single(inverse.GetProperty("edit").GetProperty("documentChanges")[0].GetProperty("edits").EnumerateArray());
        Assert.Equal("("+left+" |> "+right+")",edit.GetProperty("newText").GetString());
    }
    [Fact]
    public async Task ExtractSetPrefixRejectsLostQualifierAndChangedPublicRowType(){
        var uri=Document();
        const string before="商品 |> union 商品";
        const string projected="商品 |> project 商品ID |> union (商品 |> project 商品ID)";
        const string text="甲 = "+before+" |> where 商品.在庫数 == 0\n乙 = "+projected+" |> where 商品ID > 0";
        object Request(int line,string selected)=>new{textDocument=new{uri},range=new{start=new{line,character=4},end=new{line,character=4+selected.Length}}};
        var responses=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=1,text}}),
            ("textDocument/codeAction",Request(0,before)),
            ("textDocument/codeAction",Request(1,projected)));
        Assert.Empty(responses[1].GetProperty("params").GetProperty("diagnostics").EnumerateArray());
        foreach(var response in responses.Skip(2).Take(2)){
            Assert.DoesNotContain(response.GetProperty("result").EnumerateArray(),item=>item.GetProperty("kind").GetString()=="refactor.extract");
        }
    }
    [Fact]
    public async Task InlineIndentedSetViewRequiresTheSamePublicRowType(){
        var uri=Document();
        const string text="甲 =\n    商品\n    except (商品 |> where 在庫数 == 0)\n乙 = 甲 |> intersect 商品\n"+
            "丙 = 商品 |> project 商品ID |> union (商品 |> project 商品ID)\n丁 = 丙 |> where 商品ID > 0";
        object Request(int line)=>new{textDocument=new{uri},range=new{start=new{line,character=4},end=new{line,character=5}}};
        var responses=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=1,text}}),
            ("textDocument/codeAction",Request(3)),
            ("textDocument/codeAction",Request(5)));
        Assert.Empty(responses[1].GetProperty("params").GetProperty("diagnostics").EnumerateArray());
        var action=Assert.Single(responses[2].GetProperty("result").EnumerateArray(),item=>item.GetProperty("kind").GetString()=="refactor.inline");
        var edit=Assert.Single(action.GetProperty("edit").GetProperty("documentChanges")[0].GetProperty("edits").EnumerateArray());
        Assert.Equal("(商品 |> except (商品 |> where 在庫数 == 0))",edit.GetProperty("newText").GetString());
        Assert.DoesNotContain(responses[3].GetProperty("result").EnumerateArray(),item=>item.GetProperty("kind").GetString()=="refactor.inline");
    }
    [Fact]
    public async Task ViewEditsAvoidHandwrittenDatabaseMembersWithoutReservingUnrelatedCSharpNames(){
        var uri=Document();
        var root=Path.GetDirectoryName(new Uri(uri).LocalPath)!;
        File.WriteAllText(Path.Combine(root,"Queries.cs"),"""
            namespace RELサンプル;
            public static class Queries{
                extension(Database.IReader q){
                    public int 抽出(int value)=>value;
                    public int 抽出_=>1;
                }
                public static int 抽出__()=>2;
            }
            """);
        const string prefix="商品 |> union 商品";
        const string text="一覧 = "+prefix+" |> where 在庫数 == 0";
        var range=new{start=new{line=0,character=5},end=new{line=0,character=5+prefix.Length}};
        var responses=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=1,text}}),
            ("textDocument/codeAction",new{textDocument=new{uri},range}),
            ("textDocument/rename",new{textDocument=new{uri},position=new{line=0,character=1},newName="抽出"}));
        Assert.Empty(responses[1].GetProperty("params").GetProperty("diagnostics").EnumerateArray());
        var action=Assert.Single(responses[2].GetProperty("result").EnumerateArray(),item=>item.GetProperty("kind").GetString()=="refactor.extract");
        var edits=action.GetProperty("edit").GetProperty("documentChanges")[0].GetProperty("edits");
        Assert.Equal("抽出__",edits[0].GetProperty("newText").GetString());
        Assert.Contains("競合",responses[3].GetProperty("error").GetProperty("message").GetString());
    }
    [Fact]
    public async Task ClientMethodGroupAllowsRenameButNeverRewritesTheEnclosingCall(){
        var uri=Document();
        File.WriteAllText(Path.Combine(ClientDirectory(uri),"Program.cs"),"""
            using Seamless.Generated;
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            static class Screen{
                static void Pick(Func<int,int,CancellationToken,Task<int>> callback,int token){}
                static void Read(DatabaseClient client){Pick(client.差Async,9);}
            }
            """);
        const string text="int 差(int 先, int 未使用) = 先 - 3";
        object Request(char marker){
            var point=new{line=0,character=text.IndexOf(marker)};
            return new{textDocument=new{uri},range=new{start=point,end=point}};
        }
        var responses=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=1,text}}),
            ("textDocument/codeAction",Request('先')),
            ("textDocument/codeAction",Request('未')),
            ("textDocument/codeAction",Request('3')),
            ("textDocument/rename",new{textDocument=new{uri},position=new{line=0,character=4},newName="差額"}));
        foreach(var response in responses[2..5]){
            Assert.Contains("直接",response.GetProperty("error").GetProperty("message").GetString());
        }
        var client=responses[5].GetProperty("result").GetProperty("documentChanges")[1];
        Assert.Equal("差額",Assert.Single(client.GetProperty("edits").EnumerateArray()).GetProperty("newText").GetString());
    }
    [Fact]
    public async Task ClientSignatureUpdatesOnlyDirectCallsInHandwrittenFiles(){
        var uri=Document();
        var client=ClientDirectory(uri);
        const string call="using Seamless.Generated; static class Screen{ static void Read(DatabaseClient client){ _=client.差Async(10,2); } }";
        File.WriteAllText(Path.Combine(client,"Program.cs"),call,Encoding.UTF8);
        File.WriteAllText(Path.Combine(client,"Screen.g.cs"),call.Replace("Screen","ByName"));
        File.WriteAllText(Path.Combine(client,"Other.cs"),"// <auto-generated/>\n"+call.Replace("Screen","ByHeader"));
        // GUI の外部参照は、利用者のプロジェクトを実行しない言語サービスから解決できないことがある。
        File.WriteAllText(Path.Combine(client,"Window.cs"),"sealed class Window:ExternalGui.BaseWindow{}");
        const string text="int 差(int 先, int 後) = 先 - 後";
        var point=new{line=0,character=text.IndexOf('先')};
        var responses=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=1,text}}),
            ("textDocument/codeAction",new{textDocument=new{uri},range=new{start=point,end=point},_seamlessCheckEdits=true}),
            ("textDocument/rename",new{textDocument=new{uri},position=new{line=0,character=4},newName="差額",_seamlessCheckEdits=true}),
            ("textDocument/rename",new{textDocument=new{uri},position=new{line=0,character=4},newName="差額"}));
        var change=Assert.Single(responses[2].GetProperty("result").EnumerateArray(),action=>action.GetProperty("kind").GetString()=="refactor.rewrite");
        var documents=change.GetProperty("edit").GetProperty("documentChanges");
        Assert.Equal(2,documents.GetArrayLength());
        Assert.EndsWith("/Client/Program.cs",documents[1].GetProperty("textDocument").GetProperty("uri").GetString());
        Assert.Equal(["先: ","後: "],documents[1].GetProperty("edits").EnumerateArray().Select(edit=>edit.GetProperty("newText").GetString()));
        Assert.False(responses[3].TryGetProperty("error",out _),responses[3].ToString());
        Assert.Equal(2,responses[3].GetProperty("result").GetProperty("documentChanges").GetArrayLength());
        static string Hash(string source)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(source)));
        foreach(var files in new[]{documents,responses[3].GetProperty("result").GetProperty("documentChanges")}){
            Assert.Equal(Hash(text),files[0].GetProperty("_seamlessOriginalSha256").GetString());
            Assert.Equal(Hash(call),files[1].GetProperty("_seamlessOriginalSha256").GetString());
        }
        var standard=responses[4].GetProperty("result").GetProperty("documentChanges");
        Assert.All(standard.EnumerateArray(),file=>Assert.False(file.TryGetProperty("_seamlessOriginalSha256",out _)));
    }
    [Fact]
    public async Task ClientParameterRenameRejectsGeneratedArgumentCollision(){
        var uri=Document();
        File.WriteAllText(Path.Combine(ClientDirectory(uri),"Program.cs"),"""
            using Seamless.Generated;
            static class Screen{
                static void Read(DatabaseClient client){_=client.顧客の注文Async(顧客ID:2,count:8);}
            }
            """);
        const string text="顧客の注文(int 顧客ID)\n    注文\n    where 注文.顧客ID == 顧客ID";
        var responses=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=1,text}}),
            ("textDocument/rename",new{textDocument=new{uri},position=new{line=0,character=10},newName="count"}));
        Assert.Contains("競合",responses[2].GetProperty("error").GetProperty("message").GetString());
    }
    [Fact]
    public async Task RenameTracksTypedPageAndStreamInClient(){
        var uri=Document();
        var client=ClientDirectory(uri);
        File.WriteAllText(Path.Combine(client,"Program.cs"),"""
            using Seamless.Generated;
            static class Screen{
                static void Read(DatabaseClient client){
                    _=client.顧客の注文Async(1,10);
                    _=client.顧客の注文StreamAsync(1);
                    _="顧客の注文Async";
                }
                static DatabaseClient.顧客の注文Row Copy(DatabaseClient.顧客の注文Row row)=>row;
                static 顧客の注文Row Local(顧客の注文Row row)=>row;
                sealed class 顧客の注文Row{}
            }
            """);
        const string text="顧客の注文(int 顧客ID)\n    注文\n    where 注文.顧客ID == 顧客ID";
        var responses=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=1,text}}),
            ("textDocument/rename",new{textDocument=new{uri},position=new{line=0,character=1},newName="注文検索"}));
        Assert.False(responses[2].TryGetProperty("error",out _),responses[2].ToString());
        var documents=responses[2].GetProperty("result").GetProperty("documentChanges");
        Assert.Equal(2,documents.GetArrayLength());
        var changes=documents[1];
        Assert.EndsWith("/Client/Program.cs",changes.GetProperty("textDocument").GetProperty("uri").GetString());
        var edits=changes.GetProperty("edits").EnumerateArray().ToArray();
        Assert.Equal(4,edits.Length);
        Assert.All(edits,item=>{
            var range=item.GetProperty("range");
            Assert.Equal("注文検索",item.GetProperty("newText").GetString());
            Assert.Equal("顧客の注文".Length,range.GetProperty("end").GetProperty("character").GetInt32()-range.GetProperty("start").GetProperty("character").GetInt32());
        });
    }
    [Fact]
    public async Task VisualStudioQuickActionUsesTheSelectionInsideTheLine(){
        var uri=Document();
        const string text="東京の顧客 = 顧客 |> where 地域 == \"東京\"";
        var end=new{line=0,character=text.Length};
        var range=new{start=new{line=0,character=0},end};
        var context=new{_vs_selectionRange=new{start=new{line=0,character=8},end}};
        var responses=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=1,text}}),
            ("textDocument/codeAction",new{textDocument=new{uri},range,context}));
        var action=Assert.Single(responses[2].GetProperty("result").EnumerateArray(),item=>item.GetProperty("title").GetString()=="処理をビューへ抽出");
        var edit=action.GetProperty("edit").GetProperty("documentChanges")[0].GetProperty("edits")[0];
        Assert.Equal(8,edit.GetProperty("range").GetProperty("start").GetProperty("character").GetInt32());
        Assert.Equal("抽出",edit.GetProperty("newText").GetString());
    }
    [Fact]
    public async Task ExtractAndInlineKeepOriginalCodeAndCaptureTypedColumns(){
        var uri=Document();
        const string text="元 = 商品 |> where 在庫数 == 0\n\n次 = 元\n\n計算 = 商品 |> extend 計 = 在庫数 * 単価\n";
        var lines=text.Split('\n');
        object Request(int line,int character)=>new{textDocument=new{uri},range=new{start=new{line,character},end=new{line,character=lines[line].Length}}};
        var responses=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=1,text}}),
            ("textDocument/codeAction",Request(0,4)),
            ("textDocument/codeAction",Request(2,4)),
            ("textDocument/codeAction",Request(4,lines[4].IndexOf("在庫数",StringComparison.Ordinal))));
        string[] Replacements(int index,string kind){
            var action=Assert.Single(responses[index].GetProperty("result").EnumerateArray(),item=>item.GetProperty("kind").GetString()==kind);
            return action.GetProperty("edit").GetProperty("documentChanges")[0].GetProperty("edits").EnumerateArray()
                .Select(item=>item.GetProperty("newText").GetString()!).ToArray();
        }
        Assert.Contains("抽出 = 商品 |> where 在庫数 == 0",Replacements(2,"refactor.extract")[1]);
        Assert.Equal("(商品 |> where 在庫数 == 0)",Assert.Single(Replacements(3,"refactor.inline")));
        var function=Replacements(4,"refactor.extract");
        Assert.Equal("抽出(在庫数, 単価)",function[0]);
        Assert.Contains("抽出(int 在庫数, int 単価) = 在庫数 * 単価",function[1]);
    }
    [Fact]
    public async Task ParameterizeLiteralAndRemoveUnusedParameterAcrossCallers(){
        var uri=Document();
        var root=Path.GetDirectoryName(new Uri(uri).LocalPath)!;
        File.WriteAllText(Path.Combine(root,"Calls.cs"),"""
            namespace RELサンプル;
            static class Calls{
                static int Read(Database.IReader reader)=>reader.差(10,2);
            }
            """);
        const string text="int 差(int 先, int 未使用) = 先 - 3\nint 適用() = 差(10,2)";
        object Request(int character){
            var point=new{line=0,character};
            return new{textDocument=new{uri},range=new{start=point,end=point}};
        }
        var responses=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=1,text}}),
            ("textDocument/codeAction",Request(text.IndexOf('3'))),
            ("textDocument/codeAction",Request(text.IndexOf('未'))));
        JsonElement Find(int index,string phrase){
            Assert.False(responses[index].TryGetProperty("error",out _),responses[index].ToString());
            var action=Assert.Single(responses[index].GetProperty("result").EnumerateArray(),item=>item.GetProperty("title").GetString()!.Contains(phrase,StringComparison.Ordinal));
            return action.GetProperty("edit").GetProperty("documentChanges");
        }
        var add=Find(2,"定数を引数");
        Assert.Equal(2,add.GetArrayLength());
        Assert.Equal(["int 値, ","値","3, "],add[0].GetProperty("edits").EnumerateArray().Select(edit=>edit.GetProperty("newText").GetString()));
        Assert.Equal("3, ",add[1].GetProperty("edits")[0].GetProperty("newText").GetString());
        var remove=Find(3,"削除");
        Assert.Equal(2,remove[0].GetProperty("edits").GetArrayLength());
        Assert.Equal("",remove[1].GetProperty("edits")[0].GetProperty("newText").GetString());
    }
    [Fact]
    public async Task SignatureChangeUpdatesRelCallsAndNamesCSharpArguments(){
        var uri=Document();
        var root=Path.GetDirectoryName(new Uri(uri).LocalPath)!;
        File.WriteAllText(Path.Combine(root,"Calls.cs"),"""
            namespace RELサンプル;
            public static class Calls{
                public static int Find(Database.IReader reader)=>reader.差(1,2);
            }
            """);
        const string text="int 差(int 先, int 後) = 先 - 後\nint 利用() = 差(1,2)";
        var point=new{line=0,character=10};
        var responses=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=1,text}}),
            ("textDocument/codeAction",new{textDocument=new{uri},range=new{start=point,end=point}}));
        var action=Assert.Single(responses[2].GetProperty("result").EnumerateArray(),item=>item.GetProperty("kind").GetString()=="refactor.rewrite");
        var documents=action.GetProperty("edit").GetProperty("documentChanges");
        Assert.Equal(2,documents.GetArrayLength());
        Assert.Equal(["int 後","int 先","2","1"],documents[0].GetProperty("edits").EnumerateArray().Select(edit=>edit.GetProperty("newText").GetString()));
        Assert.Equal(["先: ","後: "],documents[1].GetProperty("edits").EnumerateArray().Select(edit=>edit.GetProperty("newText").GetString()));
    }
    [Fact]
    public async Task SignatureHelpReferencesAndFormattingPreserveComments(){
        var uri=Document();
        const string text="int 差(int 先, int 後) = 先 - 後\nint 利用() = 差(3, 2)\n対象 =\n  商品 // 在庫一覧\n  where 在庫数 == 0\n";
        var textDocument=new{uri};
        var responses=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=1,text}}),
            ("textDocument/signatureHelp",new{textDocument,position=new{line=1,character=text.Split('\n')[1].LastIndexOf('2')}}),
            ("textDocument/references",new{textDocument,position=new{line=0,character=4},context=new{includeDeclaration=true}}),
            ("textDocument/formatting",new{textDocument}));
        var signature=responses[2].GetProperty("result");
        Assert.Equal(1,signature.GetProperty("activeParameter").GetInt32());
        Assert.Equal("差(int 先, int 後)",signature.GetProperty("signatures")[0].GetProperty("label").GetString());
        Assert.Equal(2,responses[3].GetProperty("result").GetArrayLength());
        var edits=responses[4].GetProperty("result").EnumerateArray().ToArray();
        Assert.Equal(2,edits.Length);
        Assert.All(edits,item=>Assert.Equal("    ",item.GetProperty("newText").GetString()));
    }
    [Fact]
    public async Task RenameRejectsConflictWithColumn(){
        var uri=Document();
        const string text="絞る(int 個数)\n    商品\n    where 在庫数 == 個数";
        var responses=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=1,text}}),
            ("textDocument/rename",new{textDocument=new{uri},position=new{line=0,character=7},newName="在庫数"}));
        Assert.Contains("競合",responses[2].GetProperty("error").GetProperty("message").GetString());
    }
    [Fact]
    public async Task CompletionAndDiagnosticsUseTheUnsavedDocument(){
        var uri=Document();
        if(OperatingSystem.IsWindows()){
            var driveSeparator=uri.IndexOf(':',"file:///".Length);
            uri=uri[..driveSeparator]+"%3A"+uri[(driveSeparator+1)..];
        }
        const string text="対象 = 商品 |> where 在庫";
        var responses=await Exchange(
            ("textDocument/didOpen",new{textDocument=new{uri,version=1,text}}),
            ("textDocument/completion",new{textDocument=new{uri},position=new{line=0,character=text.Length}}),
            ("textDocument/didChange",new{textDocument=new{uri,version=2},contentChanges=new[]{new{text=text+"数 == 0"}}}),
            ("textDocument/documentSymbol",new{textDocument=new{uri}}));
        Assert.NotEmpty(responses[1].GetProperty("params").GetProperty("diagnostics").EnumerateArray());
        Assert.Contains(responses[2].GetProperty("result").GetProperty("items").EnumerateArray(),item=>item.GetProperty("label").GetString()=="在庫数");
        Assert.Empty(responses[3].GetProperty("params").GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("対象",Assert.Single(responses[4].GetProperty("result").EnumerateArray()).GetProperty("name").GetString());
    }
}
