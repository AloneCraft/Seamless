using Shared.UI.Core;
using Seamless.Management;
using Seamless.Management.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Management.Tests;

public sealed class ProgressTimelineTests{
    [Fact]
    public void DifferentUnitsAreWeightedByTime(){
        var stages=new[]{
            new ProgressStage("ファイル",2,2,"files",10,true),
            new ProgressStage("行",25,100,"rows",5,false)
        };
        var snapshot=ProgressTimeline.Calculate(15,ProgressOutcome.Running,stages,true);
        Assert.Equal(15d,snapshot.RemainingSeconds);
        Assert.Equal(30d,snapshot.TotalSeconds);
        Assert.Equal(.5d,snapshot.CompletedFraction);
        Assert.Equal(1d,snapshot.KnownFraction);
        Assert.Equal(1d/3,snapshot.Boundaries[0].Fraction);
    }

    [Fact]
    public void DiscoveryAndUnknownRateInvalidateTheEstimate(){
        var active=new ProgressStage("行",10,100,"rows",5,false);
        Assert.Equal(45d,ProgressTimeline.Calculate(5,ProgressOutcome.Running,[active],true).RemainingSeconds);
        Assert.Null(ProgressTimeline.Calculate(5,ProgressOutcome.Running,[active],false).CompletedFraction);
        Assert.Null(ProgressTimeline.Calculate(5,ProgressOutcome.Running,[active,new("確定",null,null,null,0,false)],true).RemainingSeconds);
        Assert.Equal(65d,ProgressTimeline.Calculate(10,ProgressOutcome.Running,[active with{Completed=20,ElapsedSeconds=10,Total=150}],true).RemainingSeconds);
    }

    [Fact]
    public void AnEstimatedAmountDoesNotCountAsConfirmed(){
        var previous=new ProgressStage("行",100,100,"rows",10,true);
        var next=new ProgressStage("行",null,null,"rows",0,false,EstimatedTotal:200);
        var snapshot=ProgressTimeline.Calculate(10,ProgressOutcome.Running,[previous,next],true);
        Assert.Equal(20d,snapshot.RemainingSeconds);
        Assert.Equal(1d/3,snapshot.KnownFraction);
        Assert.Null(ProgressTimeline.Calculate(10,ProgressOutcome.Running,[previous,next with{Unit="files"}],true).RemainingSeconds);
    }

    [Theory]
    [InlineData((int)ProgressOutcome.Succeeded,0d)]
    [InlineData((int)ProgressOutcome.Failed,null)]
    [InlineData((int)ProgressOutcome.Cancelled,null)]
    public void TerminalStatesKeepActualTime(int state,double? remaining){
        var outcome=(ProgressOutcome)state;
        var snapshot=ProgressTimeline.Calculate(24,outcome,[],false);
        Assert.Equal(24d,snapshot.ElapsedSeconds);
        Assert.Equal(remaining,snapshot.RemainingSeconds);
        Assert.Equal(outcome==ProgressOutcome.Succeeded?24d:null,snapshot.TotalSeconds);
    }

    [Fact]
    public void DisposingAnOlderReceiptDoesNotClearANewOperation(){
        var clock=new 管理作業時計();
        using var old=clock.開始("before","開始",null)!;
        clock.終了時(OperationState.Succeeded);
        using var current=clock.開始("after","開始",null)!;
        old.Dispose();
        Assert.True(clock.実行中か);
        Assert.Equal("after",clock.キー);
    }

    [Theory]
    [InlineData("running","未確定")]
    [InlineData("succeeded","実測総時間")]
    public async Task ManagerRendersTwoLabeledGaugesAndTheTerminalTime(string state,string expected){
        var html=System.Net.WebUtility.HtmlDecode(await RenderAsync(state,9000,null));
        Assert.Contains("処理量確定率",html,StringComparison.Ordinal);
        Assert.Contains("処理進捗率",html,StringComparison.Ordinal);
        Assert.Contains("class=\"進捗工程欄\"",html,StringComparison.Ordinal);
        Assert.Contains("class=\"進捗概要欄\"",html,StringComparison.Ordinal);
        Assert.Contains(expected,html,StringComparison.Ordinal);
        Assert.DoesNotContain("<svg",html,StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompletedTimelineKeepsEveryStageNameWithoutRepeatingZeroTimeTicks(){
        var start=DateTimeOffset.UnixEpoch;
        OperationProgressStep Finished(string name,double from,double to)=>new(name,false,0,0,null,start.AddSeconds(from),start.AddSeconds(to));
        var progress=new OperationProgress(Guid.NewGuid(),start,start.AddSeconds(19),[
            Finished("取り込み元DBを確認",0,.01),
            Finished("C# ビルド用ファイルの準備",.01,.02),
            Finished("DB 定義をコンパイル",.02,15),
            Finished("データを公開",15,19)
        ]);
        var markup=await RenderAsync("succeeded",19000,progress);
        var html=System.Net.WebUtility.HtmlDecode(markup);
        Assert.Contains("role=\"meter\"",html,StringComparison.Ordinal);
        Assert.Contains("aria-valuenow=\"0\"",html,StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"進捗区間時刻\"",html,StringComparison.Ordinal);
        Assert.Contains("工程一覧（4）",html,StringComparison.Ordinal);
        Assert.Contains("title=\"C# ビルド用ファイルの準備\"",html,StringComparison.Ordinal);
        Assert.Contains("title=\"データを公開\"",html,StringComparison.Ordinal);
        Assert.Contains("aria-valuetext=\"00:00\"",html,StringComparison.Ordinal);
        Assert.Contains("data-clock-dismiss",html,StringComparison.Ordinal);
        Assert.Contains("進捗通知を閉じる",html,StringComparison.Ordinal);
        Assert.Contains(">10 ms</time>",html,StringComparison.Ordinal);
        Assert.Contains("data-clock-time>00:19</time>",html,StringComparison.Ordinal);
        SaveBrowserFixture("completed",markup);
    }

    [Fact]
    public async Task RemainingTimeUsesAFilledTrackOnlyWhenItCanBeEstimated(){
        var start=DateTimeOffset.UnixEpoch;
        var progress=new OperationProgress(Guid.NewGuid(),start,start.AddSeconds(10),[
            new("行を検証",false,4,4,"rows",start,start.AddSeconds(2)),
            new("データの書き込み",false,20,40,"rows",start.AddSeconds(2),null),
            new("行を検証",false,0,12,"rows",null,null)
        ]);
        var markup=await RenderAsync("running",10000,progress,true);
        var html=System.Net.WebUtility.HtmlDecode(markup);
        Assert.Contains("role=\"meter\"",html,StringComparison.Ordinal);
        Assert.Contains("width:58.33%",html,StringComparison.Ordinal);
        Assert.Contains("aria-valuetext=\"00:14\"",html,StringComparison.Ordinal);
        Assert.Contains("class=\"進捗区間時刻\">00:08",html,StringComparison.Ordinal);
        Assert.Contains("title=\"データの書き込み · 00:08\"",html,StringComparison.Ordinal);
        SaveBrowserFixture("running",markup);

        var unknown=await RenderAsync("running",10000,progress);
        Assert.Contains("進捗残り時間未確定",System.Net.WebUtility.HtmlDecode(unknown),StringComparison.Ordinal);
        Assert.DoesNotContain("role=\"meter\"",unknown,StringComparison.Ordinal);
        SaveBrowserFixture("unknown",unknown);
    }

    private static async Task<string> RenderAsync(string state,long elapsed,OperationProgress? progress,bool known=false){
        using var services=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async ()=>{
            var component=await renderer.RenderComponentAsync<管理経過時計>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                ["操作キー"]="test",["状態"]=state,["経過ミリ秒"]=elapsed,["進捗"]=progress,["全工程判明"]=known
            }));
            return component.ToHtmlString();
        });
    }

    private static void SaveBrowserFixture(string state,string markup){
        var directory=Environment.GetEnvironmentVariable("SEAMLESS_PROGRESS_TIMELINE_BROWSER_FIXTURE");
        if(directory is not null){File.WriteAllText(Path.Combine(directory,state+".html"),markup);}
    }
}
