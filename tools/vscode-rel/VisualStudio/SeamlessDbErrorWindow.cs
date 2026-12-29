using System;
using System.Drawing;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Microsoft.VisualStudio.PlatformUI;

namespace Seamless.VisualStudio;

/// <summary>エラーを出す独立した窓。</summary>
internal sealed class SeamlessDbErrorWindow:DialogWindow{
    /// <summary>押した操作の番号。閉じただけなら null。</summary>
    internal int? Chosen{get;private set;}
    internal SeamlessDbErrorWindow(string text,string[] actions){
        this.Title="SeamlessDB";
        this.SizeToContent=SizeToContent.WidthAndHeight;
        this.ResizeMode=ResizeMode.NoResize;
        this.HasMaximizeButton=false;
        this.HasMinimizeButton=false;
        this.ShowInTaskbar=false;
        this.WindowStartupLocation=WindowStartupLocation.CenterOwner;
        this.SetResourceReference(BackgroundProperty,EnvironmentColors.ToolWindowBackgroundBrushKey);
        this.Content=new SeamlessDbErrorPanel(text,actions,chosen=>{
            this.Chosen=chosen;
            this.Close();
        });
    }
}

/// <summary>エラーの窓の中身。長い文も全部読めて、選んで写せる。Visual Studio の外でも表示できる。</summary>
internal sealed class SeamlessDbErrorPanel:DockPanel{
    internal SeamlessDbErrorPanel(string text,string[] actions,Action<int?> close){
        this.Margin=new Thickness(16);
        this.MinWidth=340;
        this.MaxWidth=760;
        this.MaxHeight=480;
        var icon=new System.Windows.Controls.Image{
            Source=Imaging.CreateBitmapSourceFromHIcon(SystemIcons.Error.Handle,Int32Rect.Empty,BitmapSizeOptions.FromEmptyOptions()),
            Width=32,Height=32,Margin=new Thickness(0,0,12,0),VerticalAlignment=VerticalAlignment.Top
        };
        var body=new TextBox{
            Text=text,IsReadOnly=true,TextWrapping=TextWrapping.Wrap,BorderThickness=new Thickness(0),Background=System.Windows.Media.Brushes.Transparent,
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto,VerticalAlignment=VerticalAlignment.Center
        };
        body.SetResourceReference(Control.ForegroundProperty,EnvironmentColors.ToolWindowTextBrushKey);
        AutomationProperties.SetName(body,"エラーの内容");
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,16,0,0)};
        Button Add(string label,int? chosen){
            var button=new Button{Content=label,MinWidth=80,Padding=new Thickness(12,3,12,3),Margin=new Thickness(8,0,0,0)};
            button.Click+=(_,__)=>close(chosen);
            buttons.Children.Add(button);
            return button;
        }
        for(var index=0;index<actions.Length;index++){Add(actions[index],index);}
        var last=Add("閉じる",null);
        last.IsDefault=true;
        last.IsCancel=true;
        SetDock(buttons,Dock.Bottom);
        SetDock(icon,Dock.Left);
        this.Children.Add(buttons);
        this.Children.Add(icon);
        this.Children.Add(body);
        this.Loaded+=(_,__)=>last.Focus();
    }
}
