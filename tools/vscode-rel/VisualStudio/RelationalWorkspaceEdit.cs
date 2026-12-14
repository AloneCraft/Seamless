using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.LanguageServer.Client;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
namespace Seamless.Rel.Editor;
// VS 標準のコードアクションは WorkspaceEdit をファイルごとに確定する。
// 複数ファイルのときだけ適用を VS 内のコマンドに遅らせ、選択時に一度だけ確認する。
internal sealed class RelationalWorkspaceEdit:ILanguageClientMiddleLayer2<JToken>{
    private const string Command="seamless.applyChanges";
    private readonly string session=Guid.NewGuid().ToString("N");
    private readonly Func<string,JArray,Task> confirm;
    internal RelationalWorkspaceEdit(Func<string,JArray,Task> confirm)=>this.confirm=confirm;
    public bool CanHandle(string methodName)=>methodName is "textDocument/codeAction" or "textDocument/rename" or "workspace/executeCommand";
    public Task HandleNotificationAsync(string methodName,JToken parameter,Func<JToken,Task> sendNotification)=>sendNotification(parameter);
    public async Task<JToken> HandleRequestAsync(string methodName,JToken parameter,Func<JToken,Task<JToken>> sendRequest){
        if(methodName=="workspace/executeCommand"&&(string)parameter["command"]==Command){
            var args=parameter["arguments"];
            if(args is not JArray{Count:3}||(string)args[2]!=this.session){
                throw new InvalidOperationException("この VS セッションの変更ではありません。操作をやり直してください。");
            }
            await this.confirm((string)args[0],JArray.Parse((string)args[1])).ConfigureAwait(false);
            return null;
        }
        if(methodName is not ("textDocument/codeAction" or "textDocument/rename")){
            return await sendRequest(parameter).ConfigureAwait(false);
        }
        parameter["_seamlessCheckEdits"]=true;
        var response=await sendRequest(parameter).ConfigureAwait(false);
        if(methodName=="textDocument/codeAction"&&response is JArray actions){
            foreach(var action in actions.OfType<JObject>()){
                if(action["edit"] is not JObject edit||edit["documentChanges"] is not JArray{Count:>1} edits){continue;}
                var title=(string)action["title"];
                action["command"]=new JObject{
                    ["title"]=title,["command"]=Command,["arguments"]=new JArray(title,edits.ToString(Formatting.None),this.session)
                };
                action.Remove("edit");
            }
        }else if(methodName=="textDocument/rename"&&response is JObject rename&&rename["documentChanges"] is JArray{Count:>1} changes){
            await this.confirm("「"+(string)parameter["newName"]+"」に名前を変更",changes).ConfigureAwait(false);
            return new JObject{["documentChanges"]=new JArray()};
        }
        return response;
    }
}
internal sealed class RelationalEditor{
    private readonly IServiceProvider services;
    private readonly IVsEditorAdaptersFactoryService adapters;
    private readonly JoinableTaskContext threading;
    internal RelationalEditor(IServiceProvider services,IVsEditorAdaptersFactoryService adapters,JoinableTaskContext threading){
        this.services=services;
        this.adapters=adapters;
        this.threading=threading;
    }
    internal async Task ConfirmAsync(string title,JArray documents){
        await this.threading.Factory.SwitchToMainThreadAsync();
        try{
            var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files=new List<(ITextSnapshot Snapshot,RelationalChanges Change)>();
            foreach(var document in documents){
                var uri=new Uri((string)document["textDocument"]["uri"],UriKind.Absolute);
                if(!uri.IsFile||uri.IsUnc||!paths.Add(uri.LocalPath)){throw new InvalidDataException("ローカルの異なるファイルを指定してください。");}
                var snapshot=this.Open(uri.LocalPath);
                files.Add((snapshot,new RelationalChanges(uri.LocalPath,snapshot.GetText(),document)));
            }
            if(!Confirm(title,files.Select(file=>file.Change))){return;}
            this.Apply(title,files);
        }catch(Exception error){
            MessageBox.Show(error.Message,"REL の変更を適用できません",MessageBoxButtons.OK,MessageBoxIcon.Error);
        }
    }
    private ITextSnapshot Open(string path){
        var open=(IVsUIShellOpenDocument)this.services.GetService(typeof(SVsUIShellOpenDocument));
        var view=Guid.Empty;
        Marshal.ThrowExceptionForHR(open.OpenDocumentViaProject(path,ref view,out _,out _,out _,out var frame));
        Marshal.ThrowExceptionForHR(frame.ShowNoActivate());
        Marshal.ThrowExceptionForHR(frame.GetProperty((int)__VSFPROPID.VSFPROPID_DocData,out var data));
        if(data is IVsTextBufferProvider provider){
            Marshal.ThrowExceptionForHR(provider.GetTextBuffer(out var lines));
            data=lines;
        }
        var buffer=this.adapters.GetDocumentBuffer((IVsTextBuffer)data);
        return buffer?.CurrentSnapshot??throw new InvalidOperationException(path+" の編集内容を取得できません。");
    }
    private void Apply(string title,List<(ITextSnapshot Snapshot,RelationalChanges Change)> files){
        var manager=(IVsLinkedUndoTransactionManager)this.services.GetService(typeof(SVsLinkedUndoTransactionManager));
        // 確認中は取り消し単位を開かない。各バッファで全置換を準備できてからまとめて確定する。
        var pending=new List<ITextEdit>();
        try{
            foreach(var file in files){
                var buffer=file.Snapshot.TextBuffer;
                if(buffer.CurrentSnapshot!=file.Snapshot||buffer.EditInProgress){
                    throw new InvalidOperationException(file.Change.FileName+" は確認中に変更されました。操作をやり直してください。");
                }
                var edit=buffer.CreateEdit();
                pending.Add(edit);
                foreach(var item in file.Change.Replacements){
                    if(!edit.Replace(item.Start,item.Length,item.Text)){
                        throw new InvalidOperationException(file.Change.FileName+" に読み取り専用の範囲があります。");
                    }
                }
            }
            Marshal.ThrowExceptionForHR(manager.OpenLinkedUndo((uint)LinkedTransactionFlags2.mdtGlobal,title));
            try{
                for(int i=0;i<pending.Count;i++){
                    var actual=pending[i].Apply();
                    if(pending[i].Canceled||actual.GetText()!=files[i].Change.Result){
                        throw new InvalidOperationException(files[i].Change.FileName+" を確認どおりに変更できません。");
                    }
                }
                Marshal.ThrowExceptionForHR(manager.CloseLinkedUndo());
            }catch{
                Marshal.ThrowExceptionForHR(manager.AbortLinkedUndo());
                throw;
            }
        }finally{
            foreach(var edit in pending){edit.Dispose();}
        }
    }
    private static bool Confirm(string title,IEnumerable<RelationalChanges> files){
        using var form=new Form{
            Name="SeamlessRelChanges",Text="REL の変更を確認",Width=1000,Height=540,
            StartPosition=FormStartPosition.CenterParent,ShowInTaskbar=false,MinimizeBox=false
        };
        var tabs=new TabControl{Name="ChangedFiles",Dock=DockStyle.Fill,ShowToolTips=true};
        foreach(var file in files){
            var name=Path.GetFileName(file.FileName);
            var tab=new TabPage(name){Tag=file.FileName,ToolTipText=file.FileName};
            var grid=new TableLayoutPanel{ColumnCount=2,RowCount=2,Dock=DockStyle.Fill};
            foreach(var side in new[]{"変更前","変更後"}){
                int i=grid.ColumnStyles.Count;
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,50));
                grid.Controls.Add(new Label{Text=side,AutoSize=true},i,0);
                grid.Controls.Add(new TextBox{
                    Name=i==0?"Before":"After",AccessibleName=name+" の"+side,Text=i==0?file.Before:file.After,
                    ReadOnly=true,Multiline=true,WordWrap=false,ScrollBars=ScrollBars.Both,Dock=DockStyle.Fill
                },i,1);
            }
            tab.Controls.Add(grid);
            tab.Controls.Add(new Label{Text=file.FileName,Dock=DockStyle.Top,AutoEllipsis=true,UseMnemonic=false});
            tabs.TabPages.Add(tab);
        }
        var apply=new Button{Name="ApplyAll",Text="すべて適用",AutoSize=true,DialogResult=DialogResult.OK};
        var cancel=new Button{Name="CancelChanges",Text="キャンセル",AutoSize=true,DialogResult=DialogResult.Cancel};
        var buttons=new FlowLayoutPanel{Dock=DockStyle.Bottom,AutoSize=true,FlowDirection=FlowDirection.RightToLeft};
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(apply);
        form.Controls.Add(tabs);
        form.Controls.Add(new Label{Text=title+"　"+tabs.TabCount+" ファイル",Dock=DockStyle.Top,AutoSize=true});
        form.Controls.Add(buttons);
        form.CancelButton=cancel;
        return form.ShowDialog()==DialogResult.OK;
    }
}
