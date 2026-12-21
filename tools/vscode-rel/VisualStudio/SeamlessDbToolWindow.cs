using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.VisualStudio.Data.Services;
using Microsoft.VisualStudio.Shell;

namespace Seamless.VisualStudio;

/// <summary>
/// Visual Studio にドッキングする SeamlessDB エクスプローラー Tool Window (D4/D5/D7/D8/D12)。
/// VS 既存の「サーバー エクスプローラー／データ接続」から接続情報を取得する連携を備える。
/// </summary>
[Guid("8A6E4D12-5B3C-4E91-9A2F-7C1D3E5F8B03")]
public sealed class SeamlessDbToolWindow:ToolWindowPane{
    private readonly Panel host;
    private readonly Label infoLabel;
    private readonly Button openExplorerButton;
    private readonly Button pickConnectionButton;
    private readonly ListBox connectionsList;
    private readonly List<IVsDataExplorerConnection> registered=new List<IVsDataExplorerConnection>();
    public SeamlessDbToolWindow():base(null){
        this.Caption="SeamlessDB エクスプローラー";
        this.host=new Panel{Dock=DockStyle.Fill,Padding=new Padding(8)};
        this.infoLabel=new Label{
            Dock=DockStyle.Top,
            Height=42,
            Text="ソリューションを開いた状態でエクスプローラーを起動できます。\r\nVS 既存の「サーバー エクスプローラー」の接続一覧も参照できます。"
        };
        var buttons=new FlowLayoutPanel{Dock=DockStyle.Top,AutoSize=true,WrapContents=true};
        this.openExplorerButton=new Button{Text="エクスプローラーを開く",AutoSize=true};
        this.pickConnectionButton=new Button{Text="VS の接続一覧を更新",AutoSize=true};
        var import=new Button{Text="選択した SQL Server から取込",AutoSize=true};
        buttons.Controls.AddRange(new Control[]{this.openExplorerButton,this.pickConnectionButton,import});
        import.Click+=async(_,__)=>{
            import.Enabled=false;
            try{await this.ImportSchemaAsync();}
            catch(Exception){MessageBox.Show("取込に失敗しました。SQL Server 接続、空の構成、下見後の変更を確認してください。","SeamlessDB");}
            finally{import.Enabled=true;}
        };
        this.connectionsList=new ListBox{Dock=DockStyle.Fill};
        this.host.Controls.Add(this.connectionsList);
        this.host.Controls.Add(buttons);
        this.host.Controls.Add(this.infoLabel);
        var container=new System.Windows.Forms.Integration.WindowsFormsHost();
        container.PropertyMap.Remove("Background");
        container.PropertyMap.Remove("Foreground");
        this.host.BackColor=System.Drawing.SystemColors.Control;
        this.host.ForeColor=System.Drawing.SystemColors.ControlText;
        container.Child=this.host;
        this.Content=container;

        this.openExplorerButton.Click+=(_,__)=>this.OpenExplorer();
        this.pickConnectionButton.Click+=(_,__)=>this.RefreshVsConnections();
    }

    private void OpenExplorer(){
        ThreadHelper.ThrowIfNotOnUIThread();
        var folder=Path.GetDirectoryName(typeof(SeamlessDbPackage).Assembly.Location);
        var serverPathFile=Path.Combine(folder,"server-path.txt");
        var serverDll=File.Exists(serverPathFile)?File.ReadAllText(serverPathFile).Trim():null;
        var dte=ServiceProvider.GlobalProvider.GetService(typeof(EnvDTE.DTE)) as EnvDTE.DTE;
        var solutionFullName=dte?.Solution?.FullName;
        var solutionRoot=!string.IsNullOrEmpty(solutionFullName)?Path.GetDirectoryName(solutionFullName):null;
        if(string.IsNullOrWhiteSpace(solutionRoot)||!File.Exists(solutionFullName)){
            MessageBox.Show("SeamlessDB のソリューションを開いてください。","SeamlessDB",MessageBoxButtons.OK,MessageBoxIcon.Information);
            return;
        }
        if(string.IsNullOrWhiteSpace(serverDll)||!File.Exists(serverDll)){
            MessageBox.Show("Server.dll が見つかりません。拡張機能を再インストールしてください。","SeamlessDB",MessageBoxButtons.OK,MessageBoxIcon.Warning);
            return;
        }
        using var form=new SeamlessDbExplorerForm(serverDll,solutionRoot);
        form.ShowDialog(this.host);
    }

    private async System.Threading.Tasks.Task ImportSchemaAsync(){
        ThreadHelper.ThrowIfNotOnUIThread();
        var index=this.connectionsList.SelectedIndex;
        if(index<0||index>=this.registered.Count){
            MessageBox.Show("VS の接続一覧を更新して SQL Server 接続を選択してください。");
            return;
        }
        var dte=ServiceProvider.GlobalProvider.GetService(typeof(EnvDTE.DTE)) as EnvDTE.DTE;
        var solution=dte?.Solution?.FullName;
        if(!File.Exists(solution)){MessageBox.Show("取込先の空のソリューションを開いてください。");return;}
        var folder=Path.GetDirectoryName(typeof(SeamlessDbPackage).Assembly.Location);
        var server=File.ReadAllText(Path.Combine(folder,"server-path.txt")).Trim();
        var connection=new{provider="SqlServer",connectionString=this.registered[index].Connection.SafeConnectionString};
        using var client=new SeamlessDbBridgeClient(server,Path.GetDirectoryName(solution));
        using var dialog=new Form{Text="取込元の DB を選択",Width=480,Height=160,StartPosition=FormStartPosition.CenterParent};
        var list=new ComboBox{Dock=DockStyle.Top,DropDownStyle=ComboBoxStyle.DropDownList};
        var next=new Button{Dock=DockStyle.Bottom,Text="下見",DialogResult=DialogResult.OK};
        dialog.Controls.Add(list);
        dialog.Controls.Add(next);
        var info=await client.RequestAsync("externalConnect",connection);
        foreach(var db in info["databases"]){list.Items.Add(db.ToString());}
        if(list.Items.Count==0){MessageBox.Show("利用できる DB がありません。");return;}
        list.SelectedIndex=0;
        if(dialog.ShowDialog(this.host)!=DialogResult.OK){return;}
        var sourceDatabase=list.SelectedItem.ToString();
        var preview=await client.RequestAsync("previewSchema",new{connection,sourceDatabase});
        using var confirm=new Form{Text=sourceDatabase+" → "+solution,Width=720,Height=540,StartPosition=FormStartPosition.CenterParent};
        confirm.Controls.Add(new TextBox{Dock=DockStyle.Fill,ReadOnly=true,Multiline=true,ScrollBars=ScrollBars.Both,Text=preview.ToString()});
        confirm.Controls.Add(new Button{Dock=DockStyle.Bottom,Text="定義のみ取り込む（行データを含まない）",DialogResult=DialogResult.OK});
        confirm.Controls.Add(new Button{Dock=DockStyle.Bottom,Text="定義と行データを取り込む",DialogResult=DialogResult.Yes});
        confirm.Controls.Add(new Button{Dock=DockStyle.Bottom,Text="中止",DialogResult=DialogResult.Cancel});
        var selection=confirm.ShowDialog(this.host);
        if(selection!=DialogResult.OK&&selection!=DialogResult.Yes){return;}
        ThreadHelper.ThrowIfNotOnUIThread();
        if(solution!=dte.Solution.FullName){MessageBox.Show("ソリューションが変わったため中止しました。");return;}
        var label=this.infoLabel.Text;
        this.infoLabel.Text="SQL Server から取込中です。";
        try{
            await client.RequestAsync("importSchema",new{connection,sourceDatabase,previewToken=preview["token"],includeRows=selection==DialogResult.Yes});
        }finally{this.infoLabel.Text=label;}
        MessageBox.Show("取込が完了しました。ソリューションを再ビルドしてください。");
    }

    internal void RefreshVsConnections(){
        ThreadHelper.ThrowIfNotOnUIThread();
        this.registered.Clear();
        this.connectionsList.Items.Clear();
        var services=ServiceProvider.GlobalProvider;
        if(services==null){
            this.connectionsList.Items.Add("(Visual Studio 接続サービス未取得)");
            return;
        }
        try{
            var manager=services.GetService(typeof(IVsDataExplorerConnectionManager)) as IVsDataExplorerConnectionManager;
            if(manager==null){
                this.connectionsList.Items.Add("(Visual Studio 接続サービス未取得)");
                return;
            }
            if(manager.Connections==null||manager.Connections.Count==0){
                this.connectionsList.Items.Add("(登録されている VS データ接続はありません)");
                return;
            }
            foreach(var pair in manager.Connections){
                var conn=pair.Value;
                // 接続文字列やプロバイダーの内部キーは一覧に出さない。
                this.connectionsList.Items.Add(string.IsNullOrWhiteSpace(conn.DisplayName)?"(名前のない接続)":conn.DisplayName);
                this.registered.Add(conn);
            }
        }catch(Exception error){
            this.connectionsList.Items.Add("(接続一覧の取得失敗: "+error.GetType().Name+")");
        }
    }
}
