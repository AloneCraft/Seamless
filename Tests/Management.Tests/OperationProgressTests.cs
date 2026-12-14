using Seamless.Management;
using Seamless.Management.Server;
using HostService=Seamless.Management.Server.ManagementService;

namespace Management.Tests;

public sealed class OperationProgressTests{
    private static string Root()=>Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
    private static UserAccount Admin(HostService service)=>service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
    private static ApplyRequest Request(ChangePreview preview,bool confirm=false)=>new(preview.Id,preview.DraftRevision,preview.Token,Guid.NewGuid(),confirm);

    [Fact]
    public void BoardKeepsPlannedStepsAndGrowsTheDenominatorWhenANewStepAppears(){
        var board=new OperationProgressBoard();
        var id=Guid.NewGuid();
        using(board.Begin(id,"owner")){
            OperationProgressBoard.Plan("確認");
            OperationProgressBoard.Plan("確認");
            OperationProgressBoard.Plan("複製",heavy:true);
            Assert.Equal(2,board.Read(id,"owner")!.Steps.Length);
            using(OperationProgressBoard.Step("確認")){}
            using(OperationProgressBoard.Step("予定になかった工程")){}
            var progress=board.Read(id,"owner")!;
            Assert.Equal(3,progress.Steps.Length);
            Assert.Equal(2,progress.DoneSteps);
            Assert.Null(progress.Current);
            Assert.Equal(["複製"],progress.PendingHeavySteps.Select(step=>step.Name));
            Assert.Null(board.Read(id,"someone else"));
            using(OperationProgressBoard.Step("複製",heavy:true,total:100,unit:"bytes")){
                OperationProgressBoard.Add(30);
                OperationProgressBoard.Add(90);
                var copying=board.Read(id,"owner")!.Current!;
                Assert.Equal(120,copying.DoneUnits);
                Assert.Equal(120,copying.TotalUnits);
            }
        }
        Assert.Null(board.Read(id,"owner"));
    }

    [Fact]
    public void StepsOutsideAnyOperationDoNothing(){
        using(OperationProgressBoard.Step("単独の呼び出し",heavy:true,total:10,unit:"bytes")){OperationProgressBoard.Add(5);}
        OperationProgressBoard.Plan("単独の予定");
        OperationProgressBoard.Skip("単独の予定");
    }

    [Fact]
    public void RemainingTimeUsesTheMeasuredRateOfTheSameUnitAndIsUnknownUntilThereIsOne(){
        var start=DateTimeOffset.UtcNow;
        OperationProgress Make(OperationProgressStep[] steps,double seconds)=>new(Guid.NewGuid(),start,start.AddSeconds(seconds),steps);
        var none=Make([new("a",false,0,0,null,null,null)],1);
        Assert.Null(none.EstimateRemaining());
        // 10 秒で 100 バイト進んだ工程が、あと 100 バイト → あと約 10 秒。
        var running=Make([new("backup",true,100,200,"bytes",start,null)],10);
        Assert.Equal(10,running.EstimateRemaining()!.Value.TotalSeconds,1);
        // 未着手の同じ単位の重い工程は、同じ速さで見積もる(200 バイト → 20 秒)。済んだ工程の長さでは見積もらない。
        var later=Make([new("backup",true,100,100,"bytes",start,start.AddSeconds(10)),new("delete",true,0,200,"bytes",null,null)],10);
        Assert.Equal(20,later.EstimateRemaining()!.Value.TotalSeconds,1);
        // 総量のわからない実行中の工程があるうちは、見積もらない。
        var unknown=Make([new("copy",true,0,0,null,start,null),new("seal",false,0,0,null,null,null)],5);
        Assert.Null(unknown.EstimateRemaining());
    }

    [Fact]
    public void DeletingADatabaseShowsItsStepsWhileRunningAndLeavesNothingBehind(){
        var root=Root();
        var definition=NativeWorkflow.Database();
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new HostService(store);
        var admin=Admin(service);
        NativeWorkflow.Publish(service,admin,definition);
        var draft=service.SaveDraft(admin,new(definition,0,1){DatabaseChange=new("Native",Delete:true)});
        var request=Request(service.Preview(admin,new(definition.Id,draft.Revision)),true);
        OperationProgress? staged=null;
        OperationProgress? otherUser=null;
        service.PublicationCheckpoint=(stage,id)=>{
            if(stage!="DeletionStaged"||id!=request.OperationId){return;}
            staged=service.ReadOperationProgress(admin,id);
            otherUser=service.ReadOperationProgress(admin with{Name="someone-else"},id);
        };
        Assert.Equal(OperationState.Succeeded,service.Apply(admin,request).State);
        Assert.NotNull(staged);
        var backup=Assert.Single(staged!.Steps,step=>step.Name=="バックアップを作る");
        Assert.True(backup.Heavy);
        Assert.NotNull(backup.FinishedAt);
        Assert.True(backup.TotalUnits>0&&backup.DoneUnits>0,"バックアップで複製したバイト数が数えられていません。");
        Assert.Equal("管理DBを更新する",staged.Current!.Name);
        var removal=Assert.Single(staged.PendingHeavySteps);
        Assert.Equal("世代フォルダーを削除する",removal.Name);
        Assert.Contains(staged.Steps,step=>step.Name=="削除項目を数える"&&step.StartedAt is null&&step.TotalIsKnown==true&&step.TotalUnits>0);
        Assert.Contains(staged.Steps,step=>step.Name=="削除対象を調べる"&&step.TotalIsKnown==true&&step.DoneUnits==step.TotalUnits);
        Assert.Contains(staged.Steps,step=>step.Name=="バックアップ対象を計測する"&&step.TotalIsKnown==true&&step.DoneUnits==step.TotalUnits);
        Assert.Contains(staged.Steps,step=>step.Name=="世代フォルダーを退避する"&&step.TotalIsKnown==true&&step.DoneUnits==step.TotalUnits);
        Assert.Equal(staged.Steps.Count(step=>step.FinishedAt is not null),staged.DoneSteps);
        Assert.Null(otherUser);
        Assert.Null(service.ReadOperationProgress(admin,request.OperationId));
    }

    [Fact]
    public void GenerationCleanupCountsOnlyEntriesItActuallyDeletes(){
        if(!OperatingSystem.IsWindows()){return;}
        var root=Root();
        var first=Directory.CreateDirectory(Path.Combine(root,"first","nested"));
        File.WriteAllText(Path.Combine(first.FullName,"data"),"first");
        var second=Directory.CreateDirectory(Path.Combine(root,"second"));
        var locked=Path.Combine(second.FullName,"data");
        var generations=new[]{first.Parent!.FullName,second.FullName};
        var board=new OperationProgressBoard();
        var id=Guid.NewGuid();
        using var tracking=board.Begin(id,"owner");
        using(OperationProgressBoard.Step("世代フォルダーを削除する",heavy:true)){
            using(File.Open(locked,FileMode.CreateNew,FileAccess.Write,FileShare.Read)){
                Assert.ThrowsAny<IOException>(()=>ManagementStore.DeleteStagedGenerations(generations));
                var progress=board.Read(id,"owner")!.Current!;
                Assert.Equal("entries",progress.UnitName);
                Assert.True(progress.TotalIsKnown);
                Assert.Equal(5,progress.TotalUnits);
                Assert.Equal(3,progress.DoneUnits);
                Assert.False(Directory.Exists(generations[0]));
                Assert.True(File.Exists(locked));
            }
        }
        using(OperationProgressBoard.Step("世代フォルダーを削除する",heavy:true)){
            ManagementStore.DeleteStagedGenerations([second.FullName]);
            var progress=board.Read(id,"owner")!.Current!;
            Assert.Equal(2,progress.TotalUnits);
            Assert.Equal(2,progress.DoneUnits);
            Assert.False(Directory.Exists(second.FullName));
        }
    }

    [Fact]
    public void PublishingShowsTheCommitAsTheLastRunningStep(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new HostService(store);
        var admin=Admin(service);
        OperationProgress? atCommit=null;
        service.PublicationCheckpoint=(stage,id)=>{if(stage=="Prepared"){atCommit=service.ReadOperationProgress(admin,id);}};
        NativeWorkflow.Publish(service,admin,NativeWorkflow.Database());
        Assert.NotNull(atCommit);
        Assert.Equal("公開を確定する",atCommit!.Current!.Name);
        Assert.All(atCommit.Steps.Where(step=>step.Name!="公開を確定する"),step=>Assert.NotNull(step.FinishedAt));
        Assert.Contains(atCommit.Steps,step=>step.Name=="ビルド"&&step.Heavy);
    }
}
