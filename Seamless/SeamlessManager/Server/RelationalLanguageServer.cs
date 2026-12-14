using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Seamless.Management.Server;
// stdout は LSP のフレーム専用。DB の起動や利用者プロジェクトのビルドは行わない。
internal sealed class RelationalLanguageServer(Stream input,Stream output){
    private const int MaximumMessageSize=16<<20;
    private sealed record Document(string Text,int Version){
        internal RelationalLanguageModel? Analysis{get;set;}
    }
    private readonly Dictionary<string,Document> documents=new(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
    private bool shutdown;
    private bool confirmMultiFileEdits;
    internal static Task<int> RunAsync(Stream input,Stream output,CancellationToken cancellationToken)=>
        new RelationalLanguageServer(new BufferedStream(input),output).RunAsync(cancellationToken);
    private async Task<int> RunAsync(CancellationToken cancellationToken){
        while(await this.ReadAsync(cancellationToken) is{} frame){
            using var json=JsonDocument.Parse(frame);
            var message=json.RootElement;
            var request=message.TryGetProperty("id",out var id);
            if(!message.TryGetProperty("method",out var property)){continue;}
            var method=property.GetString();
            message.TryGetProperty("params",out var args);
            try{
                if(method=="exit"){return this.shutdown?0:1;}
                if(this.shutdown){throw new InvalidOperationException("言語サーバーは終了処理中です。");}
                object? result=null;
                switch(method){
                case "initialize":
                    this.confirmMultiFileEdits=args.TryGetProperty("capabilities",out var capabilities)&&
                        capabilities.TryGetProperty("workspace",out var workspace)&&workspace.TryGetProperty("workspaceEdit",out var workspaceEdit)&&
                        workspaceEdit.TryGetProperty("changeAnnotationSupport",out var annotation)&&annotation.ValueKind==JsonValueKind.Object;
                    var supported=JsonSerializer.SerializeToNode(new{
                        positionEncoding="utf-16",textDocumentSync=new{openClose=true,change=1,save=new{includeText=true}},
                        completionProvider=new{triggerCharacters=new[]{".","@"," "}},hoverProvider=true,
                        signatureHelpProvider=new{triggerCharacters=new[]{"(",","}},definitionProvider=true,referencesProvider=true,
                        renameProvider=new{prepareProvider=true},documentSymbolProvider=true,documentFormattingProvider=true,
                        codeActionProvider=new{codeActionKinds=new[]{"refactor.extract","refactor.inline","refactor.rewrite"}}
                    })!.AsObject();
                    // VS は登録済みのコマンドに限って拡張のミドルウェアへ転送する。
                    if(args.TryGetProperty("initializationOptions",out var options)&&options.ValueKind==JsonValueKind.Object&&
                        options.TryGetProperty("_seamlessApplyChanges",out var apply)&&apply.ValueKind==JsonValueKind.True){
                        supported["executeCommandProvider"]=new JsonObject{["commands"]=new JsonArray("seamless.applyChanges")};
                    }
                    result=new{capabilities=supported};
                    break;
                case "shutdown":this.shutdown=true;break;
                case "initialized":case "$/setTrace":case "$/cancelRequest":continue;
                case "textDocument/didClose":{
                    var uri=DocumentUri(args);
                    this.documents.Remove(uri.LocalPath);
                    await this.PublishAsync(uri,null,[],cancellationToken);
                    break;
                }
                case "textDocument/didOpen":case "textDocument/didChange":case "textDocument/didSave":{
                    var uri=DocumentUri(args);
                    var document=args.GetProperty("textDocument");
                    var current=this.documents.GetValueOrDefault(uri.LocalPath);
                    if(current is null&&method!="textDocument/didOpen"){break;}
                    var version=document.TryGetProperty("version",out var number)?number.GetInt32():current!.Version;
                    if(method=="textDocument/didChange"&&version<=current!.Version){break;}
                    var text=method switch{
                        "textDocument/didOpen"=>document.GetProperty("text").GetString()!,
                        "textDocument/didChange"=>args.GetProperty("contentChanges").EnumerateArray().Last().GetProperty("text").GetString()!,
                        _=>args.TryGetProperty("text",out var saved)?saved.GetString()!:current!.Text
                    };
                    this.documents[uri.LocalPath]=new(text,version);
                    await this.ValidateAsync(uri,version,cancellationToken);
                    break;
                }
                case "workspace/didChangeWatchedFiles":
                    foreach(var pair in this.documents.ToArray()){
                        pair.Value.Analysis=null;
                        await this.ValidateAsync(new Uri(pair.Key),pair.Value.Version,cancellationToken);
                    }
                    break;
                case "textDocument/completion":case "textDocument/hover":case "textDocument/signatureHelp":
                case "textDocument/documentSymbol":case "textDocument/formatting":case "textDocument/definition":
                case "textDocument/references":case "textDocument/prepareRename":case "textDocument/rename":case "textDocument/codeAction":
                    result=this.Analyze(DocumentUri(args),method is "textDocument/rename" or "textDocument/prepareRename" or "textDocument/codeAction")
                        .Request(method,args,cancellationToken);
                    if(this.confirmMultiFileEdits&&method is "textDocument/rename" or "textDocument/codeAction"){
                        var node=JsonSerializer.SerializeToNode(result);
                        if(node is JsonArray actions){
                            foreach(var action in actions){ConfirmMultiFileEdits(action?["edit"]);}
                        }else{ConfirmMultiFileEdits(node);}
                        result=node;
                    }
                    break;
                default:
                    if(request){await this.SendAsync(new{jsonrpc="2.0",id,error=new{code=-32601,message="対応していないメソッドです。"}},cancellationToken);}
                    continue;
                }
                if(request){await this.SendAsync(new{jsonrpc="2.0",id,result},cancellationToken);}
            }catch(Exception error) when(error is not (OperationCanceledException or OutOfMemoryException)){
                if(request){
                    await this.SendAsync(new{jsonrpc="2.0",id,error=new{code=-32602,message=error.Message}},cancellationToken);
                }else{
                    await this.SendAsync(new{jsonrpc="2.0",method="window/logMessage",@params=new{type=1,message=error.Message}},cancellationToken);
                }
            }
        }
        return this.shutdown?0:1;
    }
    private static void ConfirmMultiFileEdits(JsonNode? edit){
        if(edit?["documentChanges"] is not JsonArray{Count:>1} changes){return;}
        const string id="seamless.references";
        edit["changeAnnotations"]=new JsonObject{
            [id]=new JsonObject{["label"]="REL と呼び出し元の変更を確認",["needsConfirmation"]=true}
        };
        foreach(var change in changes){
            foreach(var item in change!["edits"]!.AsArray()){item!["annotationId"]=id;}
        }
    }
    private static Uri DocumentUri(JsonElement args){
        var uri=new Uri(args.GetProperty("textDocument").GetProperty("uri").GetString()!,UriKind.Absolute);
        if(!uri.IsFile||uri.IsUnc||!SourceEditor.IsRelationalPath(uri.LocalPath)){
            throw new ArgumentException("ローカルの .rel ファイルを指定してください。");
        }
        // VS Code の file:///g%3A/... は .NET では /g:/... となり、現在ドライブの相対パスになる。
        if(OperatingSystem.IsWindows()&&uri.LocalPath is ['/',var drive,':','/',..]&&char.IsAsciiLetter(drive)){
            uri=new Uri(uri.LocalPath[1..]);
        }
        if(!Path.IsPathFullyQualified(uri.LocalPath)){throw new ArgumentException("ローカルの絶対パスを指定してください。");}
        return uri;
    }
    private RelationalLanguageModel Analyze(Uri uri,bool refresh=false){
        if(!this.documents.TryGetValue(uri.LocalPath,out var current)){throw new ArgumentException("文書が開かれていません。");}
        // 編集の提案前に別ファイルの追加・削除や、保存前に変更された DB のスコープを再確認する。
        if(refresh){current.Analysis=null;}
        return current.Analysis??=RelationalLanguageModel.Load(uri,current.Text,current.Version,this.documents.Select(pair=>(pair.Key,pair.Value.Text)));
    }
    private async Task ValidateAsync(Uri uri,int version,CancellationToken cancellationToken){
        object[] diagnostics;
        try{diagnostics=this.Analyze(uri).Diagnostics();}
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or ManagementException or ArgumentException){
            diagnostics=[new{range=new{start=new{line=0,character=0},end=new{line=0,character=0}},message=error.Message,severity=1,source="Seamless"}];
        }
        await this.PublishAsync(uri,version,diagnostics,cancellationToken);
    }
    private Task PublishAsync(Uri uri,int? version,object[] diagnostics,CancellationToken cancellationToken)=>
        this.SendAsync(new{jsonrpc="2.0",method="textDocument/publishDiagnostics",@params=new{uri=uri.AbsoluteUri,version,diagnostics}},cancellationToken);
    private async Task<byte[]?> ReadAsync(CancellationToken cancellationToken){
        var buffer=new byte[8192];
        int count=0;
        while(count<buffer.Length){
            if(await input.ReadAsync(buffer.AsMemory(count,1),cancellationToken)==0){
                if(count==0){return null;}
                throw new EndOfStreamException("LSP ヘッダーの途中で切断されました。");
            }
            count++;
            if(count<4||!buffer.AsSpan(count-4,4).SequenceEqual("\r\n\r\n"u8)){continue;}
            int length=-1;
            foreach(var line in Encoding.ASCII.GetString(buffer,0,count).Split("\r\n",StringSplitOptions.RemoveEmptyEntries)){
                var parts=line.Split(':',2);
                if(!parts[0].Equals("Content-Length",StringComparison.OrdinalIgnoreCase)){continue;}
                if(length!=-1||parts.Length!=2||!int.TryParse(parts[1].Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out length)){
                    throw new InvalidDataException("LSP の Content-Length が無効です。");
                }
            }
            if(length is <=0 or >MaximumMessageSize){throw new InvalidDataException("LSP メッセージのサイズが無効です。");}
            var body=new byte[length];
            await input.ReadExactlyAsync(body,cancellationToken);
            return body;
        }
        throw new InvalidDataException("LSP ヘッダーが上限を超えています。");
    }
    private async Task SendAsync(object message,CancellationToken cancellationToken){
        var body=JsonSerializer.SerializeToUtf8Bytes(message);
        await output.WriteAsync(Encoding.ASCII.GetBytes(FormattableString.Invariant($"Content-Length: {body.Length}\r\n\r\n")),cancellationToken);
        await output.WriteAsync(body,cancellationToken);
        await output.FlushAsync(cancellationToken);
    }
}
