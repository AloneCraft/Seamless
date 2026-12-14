using System;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
namespace Seamless.Rel.Editor;
internal static class RelationalWorkspaceEditTests{
    internal static async Task RunAsync(){
        var rel=new JObject{["textDocument"]=new JObject{["uri"]="file:///test/Server/Database/見本.rel"}};
        var code=new JObject{["textDocument"]=new JObject{["uri"]="file:///test/Client/Screen.cs"}};
        var changes=new JArray(rel,code);
        var calls=0;
        var client=new RelationalWorkspaceEdit((title,files)=>{
            if(!JToken.DeepEquals(files,changes)||string.IsNullOrEmpty(title)){throw new Exception("一括確認の対象が異なります。");}
            calls++;
            return Task.CompletedTask;
        });
        var one=new JObject{["documentChanges"]=new JArray(rel)};
        var many=new JObject{["documentChanges"]=changes};
        var actions=new JArray(new JObject{["title"]="抽出",["edit"]=one},new JObject{["title"]="引数順変更",["edit"]=many});
        var reply=await client.HandleRequestAsync("textDocument/codeAction",new JObject(),request=>{
            if((bool?)request["_seamlessCheckEdits"]!=true){throw new Exception("原文の照合を指定していません。");}
            return Task.FromResult<JToken>(actions);
        });
        if(calls!=0||!JToken.DeepEquals(reply[0]["edit"],one)||reply[1]["edit"]!=null){
            throw new Exception("候補の表示時に適用したか、単一ファイルの編集を変更しました。");
        }
        if((string)reply[1]["command"]["command"]!="seamless.applyChanges"){
            throw new Exception("VS 初期化時に登録した操作と異なります。");
        }
        var otherSession=new RelationalWorkspaceEdit((_,__)=>throw new Exception("別のセッションで適用しました。"));
        try{
            await otherSession.HandleRequestAsync("workspace/executeCommand",reply[1]["command"],_=>throw new Exception("VS 内の操作を送信しました。"));
            throw new Exception("別のセッションの操作を受け入れました。");
        }catch(InvalidOperationException){}
        await client.HandleRequestAsync("workspace/executeCommand",reply[1]["command"],_=>throw new Exception("VS 内の操作を送信しました。"));
        if(calls!=1){throw new Exception("選択した操作を一度だけ確認できませんでした。");}
        foreach(var edits in new[]{one,many}){
            var result=await client.HandleRequestAsync("textDocument/rename",new JObject{["newName"]="改名"},_=>Task.FromResult<JToken>(edits));
            if(edits==one?!JToken.DeepEquals(result,one)||calls!=1:result["documentChanges"].HasValues||calls!=2){
                throw new Exception("単一ファイルの名前変更が失われたか、複数ファイルを重複適用しました。");
            }
        }
        var other=new JObject{["command"]="他の操作"};
        var forwarded=await client.HandleRequestAsync("workspace/executeCommand",other,Task.FromResult);
        if(forwarded!=other||calls!=2){throw new Exception("無関係なコマンドを変更しました。");}
        Console.WriteLine("PASS: one confirmation per multi-file action and rename, single-file edits and other commands preserved");
        VerifyChanges();
    }
    private static void VerifyChanges(){
        const string original="// 入力\r\n🍊注文(7,3)\r\n";
        static JObject Insert(int column,string text){
            var position=new JObject{["line"]=1,["character"]=column};
            return new JObject{["range"]=new JObject{["start"]=position,["end"]=position},["newText"]=text};
        }
        var edits=new JArray(Insert(7,"後: "),Insert(5,"先: "));
        var response=new JObject{
            ["_seamlessOriginalSha256"]="12388B3C77851BDC8A745EB68083475D30A0C6C33A9E9B785121EF66999DDD74",["edits"]=edits
        };
        var change=new RelationalChanges("Screen.cs",original,response);
        if(change.Before!="2   🍊注文(7,3)"||change.After!="2   🍊注文(先: 7,後: 3)"||change.Result!="// 入力\r\n🍊注文(先: 7,後: 3)\r\n"){
            throw new Exception("UTF-16 の位置、行番号、改行または適用内容が異なります。");
        }
        try{
            _=new RelationalChanges("Screen.cs",original.Replace("3","9"),response);
            throw new Exception("未保存の C# を変更しようとしました。");
        }catch(InvalidOperationException){}
        foreach(int column in new[]{5,-1,10}){
            edits[0]=Insert(column,"後: ");
            try{
                _=new RelationalChanges("Screen.cs",original,response);
                throw new Exception("重複または範囲外の編集を受け入れました。");
            }catch(InvalidDataException){}
        }
        edits[0]=new JObject{
            ["range"]=new JObject{
                ["start"]=new JObject{["line"]=0,["character"]=0},["end"]=new JObject{["line"]=0,["character"]=5}
            },
            ["newText"]="// 先\r\n// 後"
        };
        var split=new RelationalChanges("Screen.cs",original,response);
        if(split.After!="1   // 先\r\n2   // 後\r\n3   🍊注文(先: 7,3)"||split.Result!="// 先\r\n// 後\r\n🍊注文(先: 7,3)\r\n"){
            throw new Exception("改行を含む置換で変更後の行番号または内容が異なります。");
        }
        Console.WriteLine("PASS: UTF-16 preview and edits, reject stale C# and invalid ranges");
    }
}
