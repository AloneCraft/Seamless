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
    [InlineData(0,0d)]
    [InlineData(12,1d)]
    public void ACountedPlanShowsProgressBeforeItsRunningTimeCanBeEstimated(long done,double fraction){
        var snapshot=ProgressTimeline.Calculate(2,ProgressOutcome.Running,[new("探索",done,12,"ケース",2,false)],true);
        Assert.Equal(1d,snapshot.KnownFraction);
        Assert.Equal(fraction,snapshot.CompletedFraction);
        Assert.Null(snapshot.RemainingSeconds);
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
        Assert.DoesNotContain("<details",html,StringComparison.Ordinal);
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
        Assert.DoesNotContain("工程一覧",html,StringComparison.Ordinal);
        Assert.Contains("title=\"C# ビルド用ファイルの準備\"",html,StringComparison.Ordinal);
        Assert.Contains("title=\"データを公開\"",html,StringComparison.Ordinal);
        Assert.Contains("aria-valuetext=\"00:00\"",html,StringComparison.Ordinal);
        Assert.Contains("data-clock-dismiss",html,StringComparison.Ordinal);
        Assert.Contains("進捗通知を閉じる",html,StringComparison.Ordinal);
        Assert.Contains("title=\"C# ビルド用ファイルの準備 · 10 ms\"",html,StringComparison.Ordinal);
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
        var unknownHtml=System.Net.WebUtility.HtmlDecode(unknown);
        Assert.Contains("進捗残り時間未確定",unknownHtml,StringComparison.Ordinal);
        Assert.DoesNotContain("role=\"meter\"",unknownHtml,StringComparison.Ordinal);
        Assert.Equal(3,System.Text.RegularExpressions.Regex.Matches(unknownHtml,"aria-description=\"行を検証 · データの書き込み · 行を検証\"").Count);
        Assert.Contains("class=\"進捗ゲージ工程\"",unknownHtml,StringComparison.Ordinal);
        SaveBrowserFixture("unknown",unknown);
    }

    [Theory]
    [InlineData("Loading",645414,1047563,"running","行保存進捗率","61.61")]
    [InlineData("LoadingInterruptible",0,1047563,"running","行保存進捗率","0")]
    [InlineData("LoadingInterruptible",1047563,1047563,"running","行保存進捗率","100")]
    [InlineData("Capturing",645414,0,"running","処理進捗率",null)]
    [InlineData("Loading",645414,1047563,"unknown","処理進捗率",null)]
    public async Task ImportRendersMeasuredRowSavingProgressIndependentlyOfTime(string phase,long done,long total,string state,string label,string? percent){
        var start=DateTimeOffset.UnixEpoch;
        var progress=new OperationProgress(Guid.NewGuid(),start,start.AddSeconds(12),[
            new("Reading",false,0,0,null,start,start.AddSeconds(2)),
            new(phase,false,done,total,"rows",start.AddSeconds(2),null)
        ]);
        var html=System.Net.WebUtility.HtmlDecode(await RenderAsync(state,12000,progress,operationKey:"import"));
        var gauge=System.Text.RegularExpressions.Regex.Match(html,$"""role="progressbar" aria-label="{label}"[^>]*""").Value;
        Assert.NotEmpty(gauge);
        if(percent is null){Assert.DoesNotContain("aria-valuenow",gauge,StringComparison.Ordinal);}
        else{Assert.Contains($"aria-valuenow=\"{percent}\"",gauge,StringComparison.Ordinal);}
        Assert.Contains("進捗残り時間未確定",html,StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Capturing","tables",29,71,"40.85","42")]
    [InlineData("Verifying","tables",1,2,"50","29")]
    [InlineData("Validating","constraints",2,4,"50","29")]
    [InlineData("PreparingBuild","files",0,4,"0",null)]
    [InlineData("Building","inputs",0,4,null,null)]
    public async Task ImportShowsKnownWorkAndMeasuresTimeAtTheScopeOfTheCount(string phase,string unit,long done,long total,string? stagePercent,string? remaining){
        var start=DateTimeOffset.UnixEpoch;
        var id=Guid.NewGuid();
        var progress=new OperationProgress(id,start,start.AddSeconds(30),[
            new("Reading",false,0,0,null,start,start.AddSeconds(1)),
            new(phase,false,done,total,unit,start.AddSeconds(1),null){TotalIsKnown=unit!="inputs"}
        ]);
        var status=new ExternalTransferStatus(id,"Running",phase,null,142184,0,null,null){WorkCompleted=150,WorkTotal=400};
        var html=System.Net.WebUtility.HtmlDecode(await RenderAsync("running",30000,progress,operationKey:"import",import:status));
        Assert.Contains("aria-label=\"全体の作業進捗\" aria-valuenow=\"37.5\"",html,StringComparison.Ordinal);
        if(stagePercent is not null){
            Assert.Contains($"aria-label=\"工程進捗率\" aria-valuenow=\"{stagePercent}\"",html,StringComparison.Ordinal);
        }else{
            Assert.DoesNotContain("aria-label=\"工程進捗率\"",html,StringComparison.Ordinal);
        }
        if(remaining is not null){
            Assert.Contains($"aria-valuenow=\"{remaining}\" aria-valuetext=",html,StringComparison.Ordinal);
            Assert.Contains("工程の推定時間",html,StringComparison.Ordinal);
        }else{
            Assert.Contains("aria-valuetext=\"00:50\"",html,StringComparison.Ordinal);
            Assert.Contains(">01:20</strong>",html);
        }
    }

    [Fact]
    public async Task ReopeningUsesOverallWorkWhenThereIsNoCountForTheCurrentPhase(){
        var start=DateTimeOffset.UnixEpoch;
        var id=Guid.NewGuid();
        var progress=new OperationProgress(id,start,start.AddSeconds(123),[
            new("Loading",false,500,500,"rows",start,start.AddSeconds(120)),
            new("Reopening",false,0,0,null,start.AddSeconds(120),null)
        ]);
        var status=new ExternalTransferStatus(id,"Running","Reopening",null,0,0,null,null){WorkCompleted=99,WorkTotal=100};
        var markup=await RenderAsync("running",123000,progress,operationKey:"import",import:status);
        var html=System.Net.WebUtility.HtmlDecode(markup);
        Assert.Contains("aria-label=\"処理進捗率\" aria-valuenow=\"99\"",html);
        Assert.Contains("aria-label=\"推定残り時間\"",html);
        Assert.Contains("aria-valuetext=\"00:02\"",html);
        Assert.Contains(">02:05</strong>",html);
        Assert.DoesNotContain("進捗残り時間未確定",html);
        Assert.Contains("data-clock-plan=\"0.99\"",html);
        SaveBrowserFixture("reopening",markup);
        foreach(var state in new[]{"paused","cancelled","failed","unknown"}){
            var stopped=await RenderAsync(state,123000,progress,operationKey:"import",import:status);
            Assert.DoesNotContain("role=\"meter\"",stopped);
        }
    }

    [Fact]
    public async Task APlannedOperationEstimatesFromFinishedStepsWhenUnitCountsAreMissing(){
        var start=DateTimeOffset.UnixEpoch;
        var progress=new OperationProgress(Guid.NewGuid(),start,start.AddSeconds(12),[
            new("read",false,0,0,null,start,start.AddSeconds(8)),
            new("write",false,0,0,null,start.AddSeconds(8),null),
            new("publish",false,0,0,null,null,null)
        ]);
        var html=System.Net.WebUtility.HtmlDecode(await RenderAsync("running",12000,progress));
        Assert.Contains("aria-label=\"処理進捗率\" aria-valuenow=\"33.33\"",html);
        Assert.Contains("aria-valuetext=\"00:24\"",html);
        Assert.Contains(">00:36</strong>",html);
        var background=System.Net.WebUtility.HtmlDecode(await RenderAsync("background",12000,progress,true,"workspace"));
        Assert.Contains("aria-label=\"処理進捗率\" aria-valuenow=\"33.33\"",background);
        Assert.Contains("aria-valuetext=\"00:24\"",background);
    }

    [Fact]
    public async Task DatabaseDeletionShowsActualProgressWithinGenerationCleanup(){
        var start=DateTimeOffset.UnixEpoch;
        var progress=new OperationProgress(Guid.NewGuid(),start,start.AddSeconds(8),[
            new("管理DBを更新する",false,0,0,null,start,start.AddSeconds(2)),
            new("削除項目を数える",false,1,1,"generations",start.AddSeconds(2),start.AddSeconds(3)){TotalIsKnown=true},
            new("世代フォルダーを削除する",true,3,5,"entries",start.AddSeconds(2),null){TotalIsKnown=true}
        ]);
        var html=System.Net.WebUtility.HtmlDecode(await RenderAsync("running",8000,progress,operationKey:"apply:test"));
        Assert.Contains("aria-label=\"工程進捗率\" aria-valuenow=\"60\"",html,StringComparison.Ordinal);
        Assert.Contains("aria-label=\"工程の推定残り\"",html,StringComparison.Ordinal);
        Assert.Contains("aria-label=\"処理量確定率\" aria-valuenow=\"100\"",html,StringComparison.Ordinal);
        Assert.Contains("3 削除項目 / 5 削除項目",html,StringComparison.Ordinal);
    }

    [Fact]
    public async Task DatabaseDeletionShowsConfirmedWorkAndAnEstimateWhileCounting(){
        var start=DateTimeOffset.UnixEpoch;
        var progress=new OperationProgress(Guid.NewGuid(),start,start.AddSeconds(8),[
            new("管理DBを更新する",false,0,0,null,start,start.AddSeconds(2)),
            new("削除項目を数える",false,2,4,"generations",start.AddSeconds(2),null){TotalIsKnown=true},
            new("世代フォルダーを削除する",true,0,0,null,null,null){TotalIsKnown=false}
        ]);
        var html=System.Net.WebUtility.HtmlDecode(await RenderAsync("running",8000,progress,operationKey:"apply:test"));
        Assert.Contains("aria-label=\"処理量確定率\" aria-valuenow=\"66.67\"",html,StringComparison.Ordinal);
        Assert.Contains("処理量が確定した工程 2 / 3",html,StringComparison.Ordinal);
        Assert.Contains("aria-label=\"工程進捗率\" aria-valuenow=\"50\"",html,StringComparison.Ordinal);
        Assert.Contains("aria-label=\"工程の推定残り\"",html,StringComparison.Ordinal);
        Assert.Contains("00:06",html,StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("running",false,"50")]
    [InlineData("succeeded",true,"100")]
    public async Task PreviewTimelineShowsCompletedStepsIndependentlyOfRemainingTime(string state,bool finished,string percent){
        var start=DateTimeOffset.UnixEpoch;
        var progress=new OperationProgress(Guid.NewGuid(),start,start.AddSeconds(12),[
            new("表定義を確認",false,0,0,null,start,start.AddSeconds(2)),
            new("取り込み用の C# を生成",false,0,0,null,start.AddSeconds(2),finished?start.AddSeconds(12):null)
        ]);
        var html=System.Net.WebUtility.HtmlDecode(await RenderAsync(state,12000,progress,operationKey:"preview"));
        Assert.Contains($"aria-label=\"確認工程進捗率\" aria-valuenow=\"{percent}\"",html,StringComparison.Ordinal);
        Assert.Contains("取り込み用の C# を生成",html,StringComparison.Ordinal);
        Assert.Contains(finished?"実測総時間":"aria-valuetext=\"00:12\"",html,StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Capturing","tables",0,"capture-rows")]
    [InlineData("Loading","rows",760835,"save-rows")]
    [InlineData("Loading","tables",760835,"direct-rows")]
    [InlineData("LoadingInterruptible","rows",long.MaxValue,"large-rows")]
    public async Task ImportDisplaysSeparateCurrentAndOverallRowCounts(string phase,string unit,long target,string fixture){
        var start=DateTimeOffset.UnixEpoch;
        var id=Guid.NewGuid();
        const string table="sales.ExampleTableWithAVeryLongName";
        var timeline=new OperationProgress(id,start,start.AddSeconds(5),[
            new(phase,false,unit=="rows"?343066:1,unit=="rows"?target:2,unit,start,null){TotalIsKnown=true}
        ]);
        var status=new ExternalTransferStatus(id,"Running",phase,table,42017,target,null,null){ProcessedRows=343066,Timeline=timeline};
        var markup=await RenderAsync("running",5000,timeline,operationKey:"import",import:status);
        var html=System.Net.WebUtility.HtmlDecode(markup);
        Assert.Contains("現在のテーブル",html,StringComparison.Ordinal);
        Assert.Contains(table,html,StringComparison.Ordinal);
        Assert.Contains("<dd>42,017 行</dd>",html,StringComparison.Ordinal);
        Assert.Contains("全テーブルの処理済み</dt><dd>343,066 行</dd>",html,StringComparison.Ordinal);
        var expected=unit=="rows"?$"{target:N0} 行":"未確定";
        Assert.Contains($"全テーブルの対象行数</dt><dd>{expected}</dd>",html,StringComparison.Ordinal);
        SaveBrowserFixture(fixture,markup);
    }

    private static async Task<string> RenderAsync(string state,long elapsed,OperationProgress? progress,bool known=false,string operationKey="test",ExternalTransferStatus? import=null){
        using var services=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async ()=>{
            var component=await renderer.RenderComponentAsync<管理経過時計>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                ["操作キー"]=operationKey,["状態"]=state,["経過ミリ秒"]=elapsed,["進捗"]=progress,["全工程判明"]=known,["取り込み進捗"]=import
            }));
            return component.ToHtmlString();
        });
    }

    private static void SaveBrowserFixture(string state,string markup){
        var directory=Environment.GetEnvironmentVariable("SEAMLESS_PROGRESS_TIMELINE_BROWSER_FIXTURE");
        if(directory is not null){File.WriteAllText(Path.Combine(directory,state+".html"),markup);}
    }
}
