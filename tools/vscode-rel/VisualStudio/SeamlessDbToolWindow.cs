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
    private string serverDll;
    private string initialSolutionRoot;
    private IServiceProvider vsServices;

    public SeamlessDbToolWindow():base(null){
        this.Caption="SeamlessDB エクスプローラー";
        this.host=new Panel{Dock=DockStyle.Fill,Padding=new Padding(8)};
        this.infoLabel=new Label{
            Dock=DockStyle.Top,
            Height=42,
            Text="ソリューションを開いた状態でエクスプローラーを起動できます。\r\nVS 既存の「サーバー エクスプローラー」の接続一覧も参照できます。"
        };
        var buttons=new FlowLayoutPanel{Dock=DockStyle.Top,Height=36,WrapContents=false};
        this.openExplorerButton=new Button{Text="エクスプローラーを開く",AutoSize=true};
        this.pickConnectionButton=new Button{Text="VS の接続一覧を更新",AutoSize=true};
        buttons.Controls.AddRange(new Control[]{this.openExplorerButton,this.pickConnectionButton});
        this.connectionsList=new ListBox{Dock=DockStyle.Fill};
        this.host.Controls.Add(this.connectionsList);
        this.host.Controls.Add(buttons);
        this.host.Controls.Add(this.infoLabel);

        this.openExplorerButton.Click+=(_,__)=>this.OpenExplorer();
        this.pickConnectionButton.Click+=(_,__)=>this.RefreshVsConnections();
    }

    public override IWin32Window Window=>this.host;

    internal void Configure(IServiceProvider services,string dll,string solutionRoot){
        this.vsServices=services;
        this.serverDll=dll;
        this.initialSolutionRoot=solutionRoot;
        this.RefreshVsConnections();
    }

    private void OpenExplorer(){
        if(string.IsNullOrWhiteSpace(this.serverDll)||!File.Exists(this.serverDll)){
            MessageBox.Show("Server.dll が見つかりません。拡張機能を再インストールしてください。","SeamlessDB",MessageBoxButtons.OK,MessageBoxIcon.Warning);
            return;
        }
        using var form=new SeamlessDbExplorerForm(this.serverDll,this.initialSolutionRoot);
        form.ShowDialog(this.host);
    }

    private void RefreshVsConnections(){
        ThreadHelper.ThrowIfNotOnUIThread();
        this.connectionsList.Items.Clear();
        if(this.vsServices==null){
            this.connectionsList.Items.Add("(Visual Studio 接続サービス未取得)");
            return;
        }
        try{
            var manager=this.vsServices.GetService(typeof(IVsDataExplorerConnectionManager)) as IVsDataExplorerConnectionManager;
            if(manager==null||manager.Connections==null||manager.Connections.Count==0){
                this.connectionsList.Items.Add("(登録されている VS データ接続はありません)");
                return;
            }
            foreach(var pair in manager.Connections){
                var conn=pair.Value;
                var display=string.IsNullOrWhiteSpace(conn.DisplayName)?pair.Key:conn.DisplayName;
                var detail=conn.Connection!=null?conn.Connection.DisplayConnectionString:string.Empty;
                this.connectionsList.Items.Add(string.IsNullOrWhiteSpace(detail)?display:display+" — "+detail);
            }
        }catch(Exception error){
            this.connectionsList.Items.Add("(接続一覧の取得失敗: "+error.Message+")");
        }
    }
}
