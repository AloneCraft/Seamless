using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Seamless.Execution;
using Seamless.Management.Components;
using Seamless.Management;
using Seamless.Management.Server;
using Service=Seamless.Management.Server.ManagementService;
using Designer=Seamless.Management.DatabaseDesigner;

using 検証対象=global::Seamless.Management.DatabaseCalibrationSettings;

namespace Management.Tests.校正試験;

[Collection("AuditStorage")]
public sealed class DatabaseCalibrationSettings{
    [Fact]
    public async Task CalibrationSettingHistoryDistinguishesDefaultFromExplicitZero(){
        using var サービスプロバイダー=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var レンダラー=new HtmlRenderer(サービスプロバイダー,サービスプロバイダー.GetRequiredService<ILoggerFactory>());
        var 失効時の判断=new OptimizationDecision("IntegerMembership","predicate","SqlPredicate","CalibrationExpired",[]){
            SelectedRoute="SqlPredicate",CalibrationId="test",
            Calibration=[new("ReservedMemory",0,"bytes","Observed")]
        };
        var 既定のゼロ=失効時の判断 with{
            PlanKey="default",
            Calibration=[new("LinearElapsed",1,"ms","PriorMeasurement")]
        };
        var 明示したゼロ=失効時の判断 with{
            PlanKey="explicit",
            CalibrationPolicyRevision=1,
            Calibration=[new("MaximumLowMemoryDelayPercent",0,"%","Configured"),new("LinearRelativeToHashPercent",2,"%","DerivedFromPriorMeasurement")]
        };
        var HTML本文=await レンダラー.Dispatcher.InvokeAsync(async()=>{
            CultureInfo.CurrentUICulture=CultureInfo.GetCultureInfo("ja-JP");
            var 結果=await レンダラー.RenderComponentAsync<実行時の最適化判断>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                ["記録"]=new OptimizationDecisionSnapshot(1,Guid.NewGuid(),[失効時の判断,既定のゼロ,明示したゼロ],0)
            }));
            return WebUtility.HtmlDecode(結果.ToHtmlString());
        });
        Assert.Equal(1,HTML本文.Split("既定値",StringSplitOptions.None).Length-1);
        Assert.Contains("DB 設定",HTML本文);
        Assert.Contains("未計測",HTML本文);
        Assert.Contains("以前の実測から算出",HTML本文);
        Assert.Contains("通常の IN 判定",HTML本文);
    }

    [Fact]
    public void DatabaseSettingDistinguishesDefaultAndExplicitZeroAndSurvivesRestartAndPublication(){
        var ルート=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"calibration-setting-"+Guid.NewGuid().ToString("N"));
        var 管理者=new UserAccount("admin","",[new("*",ManagementPermission.All)]);
        const string 識別子="db:calibration";
        var 保存する設定=new 検証対象(2,2.5){AutomaticCalibration=false};
        using(var ストア=ManagementStore.Initialize(ルート,"admin","TestPassword-123"))
        using(var サービス=new Service(ストア,null,startAuditWorker:false)){
            var 定義=Designer.Empty("calibration","CalibrationA");
            NativeWorkflow.Publish(サービス,管理者,定義);
            NativeWorkflow.Publish(サービス,管理者,Designer.Empty("other","CalibrationB"));
            Assert.Equal(new 検証対象(0,null){AutomaticCalibration=true},サービス.校正設定を読む(管理者,識別子));
            Assert.Equal(new 検証対象(0,null){AutomaticCalibration=false},
                サービス.校正設定を保存する(管理者,new(識別子,0,0){AutomaticCalibration=false}));
            Assert.Equal(new 検証対象(1,0){AutomaticCalibration=false},サービス.校正設定を保存する(管理者,new(識別子,0,0)));
            Assert.Equal(0,ストア.DB校正設定を読む("calibration")!.許容遅延率);
            Assert.Null(ストア.DB校正設定を読む("other"));

            Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>サービス.校正設定を保存する(管理者,new(識別子,0,9))).Code);
            foreach(var 無効な入力 in new[]{-0.1,double.NaN,double.PositiveInfinity}){
                Assert.Equal("Validation",Assert.Throws<ManagementException>(()=>サービス.校正設定を保存する(管理者,new(識別子,1,無効な入力))).Code);
            }
            サービス.ChangeUser(管理者,new("reader","ReaderPassword-123",[new("CalibrationA",ManagementPermission.View)]));
            var 閲覧者=サービス.Authenticate(サービス.Login(new("reader","ReaderPassword-123")).Token);
            Assert.False(Assert.Single(サービス.Databases(閲覧者).Items).CanManageCalibrationSettings);
            Assert.Equal("Permission",Assert.Throws<ManagementException>(()=>サービス.校正設定を読む(閲覧者,識別子)).Code);
            Assert.Equal("Permission",Assert.Throws<ManagementException>(()=>サービス.校正設定を保存する(閲覧者,new(識別子,1,5))).Code);

            Assert.Equal(保存する設定,サービス.校正設定を保存する(管理者,new(識別子,1,2.5)));
            Assert.True(サービス.RenameDatabase(管理者,new(識別子,"CalibrationA","Renamed",Guid.NewGuid())).CanManageCalibrationSettings);
            NativeWorkflow.Publish(サービス,管理者,定義 with{Source=定義.Source with{Revision="2"}},1,1);
            Assert.Equal(保存する設定,サービス.校正設定を読む(管理者,識別子));
            Assert.Equal(new 検証対象(0,null){AutomaticCalibration=true},サービス.校正設定を読む(管理者,"db:other"));
        }
        using(var ストア=new ManagementStore(ルート))
        using(var サービス=new Service(ストア,null,startAuditWorker:false)){
            Assert.Equal(保存する設定 with{AutomaticCalibration=true},サービス.校正設定を読む(管理者,識別子));
            Assert.Equal("Renamed",サービス.GetDefinition(管理者,"calibration").Database);
        }
    }
}
