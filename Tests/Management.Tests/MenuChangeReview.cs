using System.Collections;
using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Seamless.Management;
using Seamless.Management.Components;
using Designer=Seamless.Management.DatabaseDesigner;
using Document=Seamless.Management.Components.文書状態;

namespace Management.Tests;

public sealed class MenuChangeReview{
    [Theory][InlineData("Success")][InlineData("OtherDocument")][InlineData("Failure")]
    public async Task AutomaticReviewKeepsTheSelectedDocumentAndReportsTheResult(string outcome){
        var published=Designer.Empty("definition","ReviewDb");
        var draft=Designer.Apply(published,new("Items","",[new("Id","int",true)],[]));
        var db=new CatalogDatabase("db:first","ReviewDb",published.Id,1,new('A',64),false);
        var document=new Document(db,new(published,1,"owner",DateTimeOffset.UtcNow,db.ArtifactHash),new(draft,"owner",1,1,DateTimeOffset.UtcNow));
        var operations=DispatchProxy.Create<IManagementOperations,ReviewOperations>();
        var fake=(ReviewOperations)(object)operations;
        using var services=new ServiceCollection().AddLogging().AddSingleton(operations).AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            WorkspaceStartup.TestWorkspace? workspace=null;
            var capture=(Action<WorkspaceStartup.TestWorkspace>)(value=>workspace=value);
            var user=new UserInfo("owner",[new("*",ManagementPermission.All)],false);
            await renderer.RenderComponentAsync<WorkspaceStartup.TestWorkspace>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",capture},{"利用者",user}
            }));
            Assert.NotNull(workspace);
            Field(workspace,"DB一覧",new[]{db});
            Get<Dictionary<string,Document>>(workspace,"文書一覧").Add(db.Id,document);
            Invoke(workspace,"文書を選ぶ",db.Id);
            Invoke(workspace,"対象を文書で開く",new CatalogObject("Items","Items","","Table","Row"),"C#");
            var firstSelection=Get<string>(workspace,"選択作業文書ID");
            Assert.NotEqual(db.Id,firstSelection);

            Invoke(workspace,"表示中の下書きを検証");
            var state=Get<IDictionary>(workspace,"自動検証一覧")[document]!;
            var review=(Task)state.GetType().GetField("処理")!.GetValue(state)!;
            await fake.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(review.IsCompleted);
            var expected=firstSelection;
            if(outcome=="OtherDocument"){
                Invoke(workspace,"対象を文書で開く",new CatalogObject("Orders","Orders","","Table","Order"),"データ");
                expected=Get<string>(workspace,"選択作業文書ID");
                Assert.NotEqual(firstSelection,expected);
            }

            if(outcome=="Failure"){fake.Pending.SetException(new ManagementException("Validation","Expected rejection"));}
            else{fake.Pending.SetResult(new("preview",draft.Id,1,1,[],[],true,[]));}
            await review;
            Assert.Equal(expected,Get<string>(workspace,"選択作業文書ID"));
            var preview=Assert.IsType<ChangePreview>(document.プレビュー);
            Assert.Equal(outcome!="Failure",preview.CanApply);
            if(outcome=="Failure"){Assert.Contains(preview.Diagnostics,item=>item.Code=="Validation"&&item.Message=="Expected rejection");}
        });
    }

    private const BindingFlags PrivateInstance=BindingFlags.Instance|BindingFlags.NonPublic;
    private static object? Invoke(object target,string name,params object?[] args)=>typeof(管理ワークスペース).GetMethod(name,PrivateInstance)!.Invoke(target,args);
    private static T Get<T>(object target,string name)=>(T)typeof(管理ワークスペース).GetField(name,PrivateInstance)!.GetValue(target)!;
    private static void Field(object target,string name,object value)=>typeof(管理ワークスペース).GetField(name,PrivateInstance)!.SetValue(target,value);

    public class ReviewOperations:WorkspaceStartup.EmptyOperations{
        public readonly TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<ChangePreview> Pending=new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override object? Invoke(MethodInfo? method,object?[]? args){
            if(method!.Name==nameof(IManagementOperations.PreviewAsync)){
                Started.SetResult();
                return Pending.Task;
            }
            if(method.Name==nameof(IManagementOperations.CancelConfirmationAsync)){return Task.FromResult(true);}
            return base.Invoke(method,args);
        }
    }
}
