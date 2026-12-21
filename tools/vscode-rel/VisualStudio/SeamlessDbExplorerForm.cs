using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Seamless.VisualStudio;

/// <summary>
/// Visual Studio 拡張向けの SeamlessDB エクスプローラー UI (D4/D5/D7/D8/D12)。
/// 共通 .NET 窓口 (ide-management-bridge) 経由でカタログ・バックアップ・エクスポート下見を扱う。
/// </summary>
internal sealed class SeamlessDbExplorerForm:Form{
    private readonly string serverDll;
    private readonly TextBox solutionBox;
    private readonly TreeView tree;
    private readonly TextBox detailBox;
    private readonly Label statusLabel;
    private readonly Button refreshButton;
    private readonly Button backupsButton;
    private readonly Button createBackupButton;
    private readonly Button previewExportButton;
    private SeamlessDbBridgeClient bridge;
    private string currentSolution;

    public SeamlessDbExplorerForm(string serverDll,string initialSolutionRoot=null){
        this.serverDll=serverDll??throw new ArgumentNullException(nameof(serverDll));
        this.Text="SeamlessDB エクスプローラー";
        this.Width=920;
        this.Height=580;
        this.StartPosition=FormStartPosition.CenterParent;

        var top=new Panel{Dock=DockStyle.Top,Width=this.ClientSize.Width,Height=38,Padding=new Padding(6)};
        var label=new Label{Text="ソリューション:",AutoSize=true,Location=new Point(8,11)};
        this.solutionBox=new TextBox{Left=96,Top=8,Width=520,Anchor=AnchorStyles.Top|AnchorStyles.Left|AnchorStyles.Right,Text=initialSolutionRoot??string.Empty};
        this.refreshButton=new Button{Text="更新",Width=72,Height=24,Left=624,Top=7,Anchor=AnchorStyles.Top|AnchorStyles.Right};
        this.backupsButton=new Button{Text="バックアップ一覧",Width=104,Height=24,Left=702,Top=7,Anchor=AnchorStyles.Top|AnchorStyles.Right,Enabled=false};
        this.createBackupButton=new Button{Text="バックアップ作成",Width=104,Height=24,Left=810,Top=7,Anchor=AnchorStyles.Top|AnchorStyles.Right,Enabled=false};
        this.previewExportButton=new Button{Text="出力下見",Width=72,Height=24,Left=702,Top=7,Anchor=AnchorStyles.Top|AnchorStyles.Right,Enabled=false};
        this.solutionBox.ReadOnly=true;
        this.solutionBox.Width=246;
        var exportKey=new Button{Text="復旧確認用に保存",Width=114,Height=24,Left=348,Top=7,Anchor=AnchorStyles.Top|AnchorStyles.Right};
        top.Controls.Add(exportKey);
        exportKey.Click+=async(_,__)=>{
            var solution=this.currentSolution;
            if(string.IsNullOrEmpty(solution)){this.statusLabel.Text="対象のソリューションを開いて更新してください。";return;}
            using var dialog=new SaveFileDialog{Title="バックアップとは別の信頼できる場所に保存（新規ファイルのみ）",FileName="SeamlessDB.pub"};
            if(dialog.ShowDialog(this)!=DialogResult.OK){return;}
            exportKey.Enabled=false;
            try{
                var key=await this.EnsureBridge(solution).RequestAsync("backupRecoveryKey");
                var bytes=Convert.FromBase64String(key.Value<string>());
                using(var file=new FileStream(dialog.FileName,FileMode.CreateNew,FileAccess.Write)){file.Write(bytes,0,bytes.Length);}
                this.statusLabel.Text="復旧用の確認ファイルを保存しました。";
            }catch(Exception error){this.detailBox.Text=error.Message;this.statusLabel.Text="確認ファイルを保存できませんでした。";}
            finally{exportKey.Enabled=true;}
        };
        var restore=new Button{Text="復元",Width=62,Height=24,Left=466,Top=7,Anchor=AnchorStyles.Top|AnchorStyles.Right};
        top.Controls.Add(restore);
        restore.Click+=async(_,__)=>{
            restore.Enabled=false;
            try{await this.RestoreAsync();}
            catch(Exception error){this.detailBox.Text=error.Message;this.statusLabel.Text="復元状態を確認してください。";}
            finally{restore.Enabled=true;}
        };
        this.refreshButton.Left=534;
        this.refreshButton.Width=58;
        this.backupsButton.Left=596;
        this.backupsButton.Width=102;
        this.createBackupButton.Left=780;
        this.createBackupButton.Width=112;
        top.Controls.AddRange(new Control[]{label,this.solutionBox,this.refreshButton,this.backupsButton,this.previewExportButton,this.createBackupButton});

        var split=new SplitContainer{Dock=DockStyle.Fill,SplitterDistance=320};
        this.tree=new TreeView{Dock=DockStyle.Fill};
        this.detailBox=new TextBox{Dock=DockStyle.Fill,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Both,Font=new Font("Consolas",9f)};
        split.Panel1.Controls.Add(this.tree);
        split.Panel2.Controls.Add(this.detailBox);

        this.statusLabel=new Label{Dock=DockStyle.Bottom,Height=22,TextAlign=ContentAlignment.MiddleLeft,Padding=new Padding(6,0,0,0),Text="準備完了"};

        this.Controls.Add(split);
        this.Controls.Add(top);
        this.Controls.Add(this.statusLabel);

        this.refreshButton.Click+=async(_,__)=>await this.RefreshTreeAsync();
        this.backupsButton.Click+=async(_,__)=>await this.ShowBackupsAsync();
        this.createBackupButton.Click+=async(_,__)=>await this.CreateBackupAsync();
        this.previewExportButton.Click+=async(_,__)=>await this.PreviewExportAsync();
        this.tree.BeforeExpand+=async(_,e)=>await this.OnBeforeExpandAsync(e.Node);
        this.tree.AfterSelect+=(_,e)=>this.OnAfterSelect(e.Node);
        this.tree.NodeMouseDoubleClick+=(_,e)=>this.OpenSelectedTable(e.Node);
    }

    private sealed class NodeTag{
        public string Kind;
        public string DatabaseId;
        public string DatabaseName;
        public string DefinitionId;
        public bool IsSystem;
        public string SchemaName;
        public string Label;
        public bool Loaded;
    }

    private async Task RestoreAsync(){
        var client=this.EnsureBridge(this.solutionBox.Text);
        var pending=(JArray)await client.RequestAsync("pendingRestores");
        if(pending.Count>0){
            using var dialog=new Form{Text="切替待ちの復元版",Width=650,Height=190,StartPosition=FormStartPosition.CenterParent};
            var list=new ComboBox{Dock=DockStyle.Top,DropDownStyle=ComboBoxStyle.DropDownList};
            foreach(var entry in pending){list.Items.Add(entry["database"]+" "+entry["savedAt"]+" "+entry["id"]);}
            list.SelectedIndex=0;
            dialog.Controls.Add(list);
            dialog.Controls.Add(new Button{Dock=DockStyle.Bottom,Text="選択した復元版を確認",DialogResult=DialogResult.OK});
            dialog.Controls.Add(new Button{Dock=DockStyle.Bottom,Text="別のバックアップから復元",DialogResult=DialogResult.Retry});
            var choice=dialog.ShowDialog(this);
            if(choice==DialogResult.OK){await this.ConfirmRestoreAsync(client,pending[list.SelectedIndex]);return;}
            if(choice!=DialogResult.Retry){return;}
        }
        using var folder=new FolderBrowserDialog{Description="署名付きバックアップのフォルダー",ShowNewFolderButton=false};
        if(folder.ShowDialog(this)!=DialogResult.OK){return;}
        using var key=new OpenFileDialog{Title="信頼できる復旧用の確認ファイルを選択"};
        if(key.ShowDialog(this)!=DialogResult.OK){return;}
        this.statusLabel.Text="署名検証・復元準備中";
        var info=await client.RequestAsync("prepareRestore",new{backup=folder.SelectedPath,trustedKey=key.FileName});
        await this.ConfirmRestoreAsync(client,info);
    }
    private async Task ConfirmRestoreAsync(SeamlessDbBridgeClient client,JToken info){
        this.statusLabel.Text="復元準備済み";
        var choice=MessageBox.Show(this,info["database"]+" を "+info["savedAt"]+" の状態に切り替えますか？\r\n"+
            "はい　Server 停止後に切替。復元時点以降の変更は旧世代に残ります。\r\nいいえ　確認用に保存\r\nキャンセル　切替待ち",
            "復元準備完了",MessageBoxButtons.YesNoCancel,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button3);
        if(choice==DialogResult.Cancel){return;}
        var result=choice==DialogResult.Yes
            ?await client.RequestAsync("switchRestore",new{id=info["id"],confirmed=true})
            :await client.RequestAsync("reviewRestore",new{id=info["id"]});
        this.statusLabel.Text="復元先 "+result["folder"];
        this.detailBox.Text=result.ToString();
    }

    private SeamlessDbBridgeClient EnsureBridge(string solutionRoot){
        if(this.bridge!=null&&string.Equals(this.currentSolution,solutionRoot,StringComparison.OrdinalIgnoreCase)){
            return this.bridge;
        }
        this.bridge?.Dispose();
        this.currentSolution=solutionRoot;
        this.bridge=new SeamlessDbBridgeClient(this.serverDll,solutionRoot);
        return this.bridge;
    }

    public async Task RefreshTreeAsync(){
        this.tree.Nodes.Clear();
        this.detailBox.Clear();
        this.backupsButton.Enabled=false;
        this.createBackupButton.Enabled=false;
        this.previewExportButton.Enabled=false;
        var root=this.solutionBox.Text?.Trim();
        if(string.IsNullOrEmpty(root)||!Directory.Exists(root)){
            this.tree.Nodes.Add(new TreeNode("SeamlessDB ソリューションが開かれていません"));
            this.statusLabel.Text="Visual Studio でソリューションを開いてください。";
            return;
        }
        this.statusLabel.Text="接続中…";
        try{
            var client=this.EnsureBridge(root);
            var status=await client.RequestAsync("status");
            var running=status.Value<bool>("running");
            var hasStore=status.Value<bool>("hasStore");
            if(!running&&!hasStore){
                this.tree.Nodes.Add(new TreeNode("Server 未起動（F5 で起動するか更新してください）"));
                this.statusLabel.Text="Server 未起動";
                return;
            }
            var stateText=running?"Server 稼働中 (PID "+status.Value<int>("processId")+")":"Server 停止中（一時読取）";
            var solNode=new TreeNode(Path.GetFileName(root)+" — "+stateText);
            var databases=await client.RequestAsync("databases");
            var items=databases?["items"] as JArray??new JArray();
            foreach(var db in items){
                var id=db.Value<string>("id")??db.Value<string>("name");
                var defId=db.Value<string>("definitionId")??string.Empty;
                var isSystem=db.Value<bool>("isSystem");
                var name=db.Value<string>("name")??id??"Database";
                var node=new TreeNode(isSystem?name+" (system)":name){
                    Tag=new NodeTag{Kind="database",DatabaseId=id,DefinitionId=defId,IsSystem=isSystem,Label=name}
                };
                node.Nodes.Add(new TreeNode("読込中…"));
                solNode.Nodes.Add(node);
            }
            this.tree.Nodes.Add(solNode);
            solNode.Expand();
            this.statusLabel.Text=stateText;
        }catch(Exception error){
            this.detailBox.Text=error.Message;
            this.statusLabel.Text="エラー";
        }
    }

    private async Task OnBeforeExpandAsync(TreeNode node){
        if(!(node.Tag is NodeTag tag)||tag.Loaded){return;}
        tag.Loaded=true;
        node.Nodes.Clear();
        try{
            var client=this.EnsureBridge(this.currentSolution);
            if(tag.Kind=="database"){
                var page=await client.RequestAsync("schemas",new{databaseId=tag.DatabaseId});
                var items=page?["items"] as JArray??new JArray();
                foreach(var schema in items){
                    var name=schema.Value<string>("name")??string.Empty;
                    var schemaNode=new TreeNode(name.Length==0?"(default)":name){
                        Tag=new NodeTag{Kind="schema",DatabaseId=tag.DatabaseId,DatabaseName=tag.Label,SchemaName=name,Label=name}
                    };
                    schemaNode.Nodes.Add(new TreeNode("読込中…"));
                    node.Nodes.Add(schemaNode);
                }
            }else if(tag.Kind=="schema"){
                var objects=await client.RequestAsync("objects",new{databaseId=tag.DatabaseId,schema=tag.SchemaName});
                var functions=await client.RequestAsync("functions",new{databaseId=tag.DatabaseId,schema=tag.SchemaName});
                foreach(var obj in objects?["items"] as JArray??new JArray()){
                    var name=obj.Value<string>("name")??obj.Value<string>("id");
                    var kind=obj.Value<string>("kind")??"Object";
                    node.Nodes.Add(new TreeNode(name+" ["+kind+"]"){Tag=new NodeTag{Kind="object",DatabaseId=tag.DatabaseId,DatabaseName=tag.DatabaseName,SchemaName=tag.SchemaName,Label=name}});
                }
                foreach(var fn in functions?["items"] as JArray??new JArray()){
                    var name=fn.Value<string>("name")??fn.Value<string>("id");
                    node.Nodes.Add(new TreeNode(name+" [Function]"){Tag=new NodeTag{Kind="function",DatabaseId=tag.DatabaseId,SchemaName=tag.SchemaName,Label=name}});
                }
            }
        }catch(Exception error){
            node.Nodes.Add(new TreeNode("取得エラー: "+error.Message));
        }
    }

    private void OnAfterSelect(TreeNode node){
        if(node?.Tag is NodeTag tag&&tag.Kind=="database"&&!tag.IsSystem&&!string.IsNullOrEmpty(tag.DefinitionId)){
            this.backupsButton.Enabled=true;
            this.createBackupButton.Enabled=true;
            this.previewExportButton.Enabled=true;
        }else{
            this.backupsButton.Enabled=false;
            this.createBackupButton.Enabled=false;
            this.previewExportButton.Enabled=false;
        }
    }

    private void OpenSelectedTable(TreeNode node){
        if(!(node?.Tag is NodeTag tag)||tag.Kind!="object"){return;}
        var table=string.IsNullOrEmpty(tag.SchemaName)?tag.Label:tag.SchemaName+"."+tag.Label;
        using var grid=new SeamlessDbDataGridForm(this.EnsureBridge(this.currentSolution),tag.DatabaseName,table);
        grid.ShowDialog(this);
    }

    private async Task PreviewExportAsync(){
        if(!(this.tree.SelectedNode?.Tag is NodeTag tag)||tag.IsSystem||string.IsNullOrEmpty(tag.DefinitionId)){return;}
        try{
            var client=this.EnsureBridge(this.currentSolution);
            var definition=await client.RequestAsync("definition",new{id=tag.DefinitionId});
            var preview=await client.RequestAsync("previewExport",new{
                database=tag.Label,
                definitionId=tag.DefinitionId,
                version=definition.Value<long>("version"),
                artifactHash=definition.Value<string>("artifactHash"),
                includeRows=true
            });
            this.detailBox.Text=preview?.ToString(Formatting.Indented)??"(なし)";
            this.statusLabel.Text="エクスポート下見を取得しました。";
        }catch(Exception error){
            this.detailBox.Text=error.Message;
            this.statusLabel.Text="エクスポート下見に失敗しました。";
        }
    }

    private async Task ShowBackupsAsync(){
        if(!(this.tree.SelectedNode?.Tag is NodeTag tag)||tag.IsSystem||string.IsNullOrEmpty(tag.DefinitionId)){return;}
        try{
            var result=await this.EnsureBridge(this.currentSolution).RequestAsync("backups",new{id=tag.DefinitionId});
            this.detailBox.Text=result?.ToString(Formatting.Indented)??"(なし)";
            this.statusLabel.Text="バックアップ一覧を取得しました。";
        }catch(Exception error){
            this.detailBox.Text=error.Message;
            this.statusLabel.Text="バックアップ一覧の取得に失敗しました。";
        }
    }

    private async Task CreateBackupAsync(){
        if(!(this.tree.SelectedNode?.Tag is NodeTag tag)||tag.IsSystem||string.IsNullOrEmpty(tag.DefinitionId)){return;}
        try{
            var result=await this.EnsureBridge(this.currentSolution).RequestAsync("createBackup",new{definitionId=tag.DefinitionId,operationId=Guid.NewGuid()});
            this.detailBox.Text=result?.ToString(Formatting.Indented)??"(受付済み)";
            this.statusLabel.Text="バックアップ要求を受け付けました。";
        }catch(Exception error){
            this.detailBox.Text=error.Message;
            this.statusLabel.Text="バックアップ作成に失敗しました。";
        }
    }

    protected override void Dispose(bool disposing){
        if(disposing){this.bridge?.Dispose();}
        base.Dispose(disposing);
    }
}
