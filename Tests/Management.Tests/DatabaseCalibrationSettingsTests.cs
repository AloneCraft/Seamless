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

namespace Management.Tests;

[Collection("AuditStorage")]
public sealed class DatabaseCalibrationSettingsTests{
    [Fact]
    public async Task CalibrationSettingHistoryDistinguishesDefaultFromExplicitZero(){
        using var provider=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var fallback=new OptimizationDecision("IntegerMembership","predicate","SqlPredicate","CalibrationExpired",[]){
            SelectedRoute="SqlPredicate",CalibrationId="test",
            Calibration=[new("ReservedMemory",0,"bytes","Observed")]
        };
        var defaultZero=fallback with{
            PlanKey="default",
            Calibration=[new("LinearElapsed",1,"ms","PriorMeasurement")]
        };
        var explicitZero=fallback with{
            PlanKey="explicit",
            CalibrationPolicyRevision=1,
            Calibration=[new("MaximumLowMemoryDelayPercent",0,"%","Configured"),new("LinearRelativeToHashPercent",2,"%","DerivedFromPriorMeasurement")]
        };
        var html=await renderer.Dispatcher.InvokeAsync(async()=>{
            CultureInfo.CurrentUICulture=CultureInfo.GetCultureInfo("ja-JP");
            var result=await renderer.RenderComponentAsync<実行時の最適化判断>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                ["記録"]=new OptimizationDecisionSnapshot(1,Guid.NewGuid(),[fallback,defaultZero,explicitZero],0)
            }));
            return WebUtility.HtmlDecode(result.ToHtmlString());
        });
        Assert.Equal(1,html.Split("既定値",StringSplitOptions.None).Length-1);
        Assert.Contains("DB 設定",html);
        Assert.Contains("未計測",html);
        Assert.Contains("以前の実測から算出",html);
        Assert.Contains("通常の IN 判定",html);
    }

    [Fact]
    public void DatabaseSettingDistinguishesDefaultAndExplicitZeroAndSurvivesRestartAndPublication(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"calibration-setting-"+Guid.NewGuid().ToString("N"));
        var admin=new UserAccount("admin","",[new("*",ManagementPermission.All)]);
        const string id="db:calibration";
        var expected=new DatabaseCalibrationSettings(2,2.5);
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new Service(store,null,startAuditWorker:false)){
            var definition=Designer.Empty("calibration","CalibrationA");
            NativeWorkflow.Publish(service,admin,definition);
            NativeWorkflow.Publish(service,admin,Designer.Empty("other","CalibrationB"));
            Assert.Equal(new DatabaseCalibrationSettings(0,null),service.ReadCalibrationSettings(admin,id));
            Assert.Equal(new DatabaseCalibrationSettings(1,0),service.SaveCalibrationSettings(admin,new(id,0,0)));
            Assert.Equal(0,store.ReadCalibrationPreference("calibration")!.MaximumLowMemoryDelayPercent);
            Assert.Null(store.ReadCalibrationPreference("other"));

            Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.SaveCalibrationSettings(admin,new(id,0,9))).Code);
            foreach(var invalid in new[]{-0.1,double.NaN,double.PositiveInfinity}){
                Assert.Equal("Validation",Assert.Throws<ManagementException>(()=>service.SaveCalibrationSettings(admin,new(id,1,invalid))).Code);
            }
            service.ChangeUser(admin,new("reader","ReaderPassword-123",[new("CalibrationA",ManagementPermission.View)]));
            var viewer=service.Authenticate(service.Login(new("reader","ReaderPassword-123")).Token);
            Assert.False(Assert.Single(service.Databases(viewer).Items).CanManageCalibrationSettings);
            Assert.Equal("Permission",Assert.Throws<ManagementException>(()=>service.ReadCalibrationSettings(viewer,id)).Code);
            Assert.Equal("Permission",Assert.Throws<ManagementException>(()=>service.SaveCalibrationSettings(viewer,new(id,1,5))).Code);

            Assert.Equal(expected,service.SaveCalibrationSettings(admin,new(id,1,2.5)));
            Assert.True(service.RenameDatabase(admin,new(id,"CalibrationA","Renamed",Guid.NewGuid())).CanManageCalibrationSettings);
            NativeWorkflow.Publish(service,admin,definition with{Source=definition.Source with{Revision="2"}},1,1);
            Assert.Equal(expected,service.ReadCalibrationSettings(admin,id));
            Assert.Equal(new DatabaseCalibrationSettings(0,null),service.ReadCalibrationSettings(admin,"db:other"));
        }
        using(var store=new ManagementStore(root))
        using(var service=new Service(store,null,startAuditWorker:false)){
            Assert.Equal(expected,service.ReadCalibrationSettings(admin,id));
            Assert.Equal("Renamed",service.GetDefinition(admin,"calibration").Database);
        }
    }
}
