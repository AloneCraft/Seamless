using Seamless.Management;
using TsavoriteStores=Seamless.Collections.Tsavorite.StoreExtensions;
using Seamless.Management.Server;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Service=Seamless.Management.Server.ManagementService;
using Designer=Seamless.Management.DatabaseDesigner;
using OptimizationStageGraphView=Seamless.Management.Components.OptimizationStageGraphView;

namespace Management.Tests;

[Collection("AuditStorage")]
public sealed class AdHocQueries{
    [Fact]
    public async Task RelationalExpressionUsesTheSelectedDefinitionAndMatchesCSharpAndSql(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false){UseSdkBuilds=true};
        var owner=LocalOwnerIdentity.Capture().Account();
        var definition=new Definition("rel-expression","RelExpression",DefinitionKind.Database,"RelExpression.Shop","",new("v1",[
            new("Shop.cs","""
                using Seamless.Database;
                namespace RelExpression{
                    internal static partial class DatabaseGenerator;
                    public sealed partial class Shop(DatabaseContainerOptions options):DatabaseContainer(options),IDatabasePublishEvent{
                        public void Published(DatabasePublishContext context){
                            if(!context.IsFirstPublication){return;}
                            this.Rows=[new(new(1),10),new(new(2),20)];
                        }
                    }
                }
                namespace RelExpression.Relations{
                    public partial struct Rows{
                        [Key] public partial int Id{get;}
                        public partial int Amount{get;}
                    }
                }
                """),
            new("Shop.rel","""
                AtLeast(int minimum) = Rows |> where Amount >= @minimum
                int Increment(int value) = @value + 1
                int Twice(int value) = Increment(Increment(@value))
                Selected = AtLeast(20) |> project Id, Total = Twice(Amount)
                """)
        ],[]));
        var creation=new SaveDraftRequest(definition,0,0){DatabaseChange=new(null)};
        var preview=service.Preview(owner,new(definition.Id,0){Snapshot=creation});
        Assert.True(preview.CanApply,string.Join("\n",preview.Diagnostics.Select(item=>item.Message)));
        Assert.Equal(OperationState.Succeeded,service.Apply(owner,new(definition.Id,preview.DraftRevision,preview.Token,Guid.NewGuid()){
            Snapshot=creation,BundleHash=preview.BundleHash
        }).State);
        var relational=await service.ExecuteAdHocQueryAsync(owner,new(definition.Database,1,"AtLeast(20)"){IsRelational=true});
        var nested=await service.ExecuteAdHocQueryAsync(owner,new(definition.Database,1,"Selected"){IsRelational=true});
        Assert.Equal(2,ReadId(nested));
        Assert.Equal(22,Assert.Single(nested.Result!.Rows).GetProperty("total").GetInt32());
        var csharp=await service.ExecuteAdHocQueryAsync(owner,new(definition.Database,1,"q.Rows.Where(row=>row.Amount>=20)"));
        var request=new AdHocQueryRequest(definition.Database,1,"q.AtLeast(20).Where(row=>row.Amount>=20).Count()"){IncludePlan=true};
        var normal=await service.ExecuteAdHocQueryAsync(owner,request);
        var inspected=await service.ExecuteAdHocQueryAsync(owner,request with{ValidateOnly=true});
        var compared=await service.ExecuteAdHocQueryAsync(owner,request with{OptimizationStages=[QueryOptimizationStage.Final]});
        Assert.Null(inspected.Result);
        var bodies=new[]{normal,inspected,compared}.Select(response=>{
            Assert.DoesNotContain(response.Diagnostics,item=>item.Severity=="Error");
            var plan=Assert.IsType<QueryPlanResult>(response.Plan);
            return Assert.Single(plan.Selection.Plans,entry=>entry.StageCodeJson is not null).GeneratedCode!.BodyText;
        }).ToArray();
        Assert.False(string.IsNullOrWhiteSpace(bodies[0]));
        Assert.All(bodies,body=>Assert.Equal(bodies[0],body));
        Assert.Equal(1,normal.Result!.Value!.Value.GetInt32());
        Assert.Equal(1,Assert.Single(compared.OptimizationComparison!.Executions).Result!.Value!.Value.GetInt32());
        var sql=await service.ExecuteObjectAsync(owner,new(definition.Database,"SQL",[],ExpectedVersion:1){
            SqlText="SELECT Id, Amount FROM Rows WHERE Amount >= 20"
        });
        Assert.Equal(2,ReadId(relational));
        Assert.Equal(2,ReadId(csharp));
        Assert.Equal(2,Assert.Single(Assert.Single(sql.SqlStatements!).Data!.Rows).GetProperty("0").GetInt32());
        Assert.Equal((csharp.OptimizationDecisions?.Decisions??[]).Select(item=>(item.Kind,item.ActualRoute,item.Reason)),
            (relational.OptimizationDecisions?.Decisions??[]).Select(item=>(item.Kind,item.ActualRoute,item.Reason)));
        var error=await service.ExecuteAdHocQueryAsync(owner,new(definition.Database,1,"Rows\nwhere Missing > 0"){IsRelational=true});
        Assert.Contains(error.Diagnostics,item=>item.Path=="Query.rel"&&item.Start==11&&item.Severity=="Error");
        var published=service.GetDefinition(owner,definition.Id).Definition;
        var modified=published with{Source=published.Source with{
            Files=published.Source.Files.Select(file=>file.Path=="Shop.rel"?file with{Text="AtLeast(int minimum) = Rows |> where Amount < @minimum\n"}:file).ToArray()
        }};
        var update=new SaveDraftRequest(modified,preview.DraftRevision,1){ClearDatabaseChange=true};
        var verified=service.Preview(owner,new(definition.Id,update.ExpectedRevision){Snapshot=update});
        Assert.True(verified.CanApply,string.Join("\n",verified.Diagnostics.Select(item=>item.Message)));
        var draft=new DraftKey(definition.Id,update.ExpectedRevision){Snapshot=update,BundleHash=verified.BundleHash};
        var trial=await service.ExecuteAdHocQueryAsync(owner,new(definition.Database,1,"AtLeast(20)"){Draft=draft,IsRelational=true});
        Assert.Equal(1,ReadId(trial));
        static int ReadId(AdHocQueryResult response){
            Assert.True(response.Result is not null,string.Join("\n",response.Diagnostics.Select(item=>item.Code+" "+item.Message)));
            return Assert.Single(response.Result.Rows).GetProperty("id").GetInt32();
        }
    }
    [Fact]
    public void JoinMeasurementPreservesTheStandardEnumerationBoundary(){
        using var measurement=new global::Seamless.Linq.JoinStageMeasurement();
        var leftMoves=0;
        var rightMoves=0;
        var disposed=0;
        IEnumerable<int> Left(){
            try{leftMoves++;yield return 1;leftMoves++;yield return 2;}
            finally{disposed++;}
        }
        IEnumerable<int> Right(){rightMoves++;yield return 1;rightMoves++;yield return 2;}
        var empty=global::Seamless.Linq.JoinStageMeasurement.Join(Array.Empty<int>(),Right(),item=>item,item=>item,(left,_)=>left);
        Assert.Empty(empty);
        Assert.Equal(0,rightMoves);
        var partial=global::Seamless.Linq.JoinStageMeasurement.Join(Left(),Right(),item=>item,item=>item,(left,_)=>left);
        Assert.Equal(1,Assert.Single(partial.Take(1)));
        Assert.Equal(1,leftMoves);
        Assert.Equal(2,rightMoves);
        Assert.Equal(1,disposed);
        Assert.Equal(new[]{(0L,0L,0L,true),(1L,2L,1L,false)},measurement.Snapshot());
    }

    [Fact]
    public void JoinSamplesReadOnlyValuesThatTheOriginalEnumeratorSupplies(){
        var samples=new List<int>();
        var emptyRight=new JoinInput([1]);
        using(var emptyMeasurement=new global::Seamless.Linq.JoinStageMeasurement(1,"chosen",
            global::Seamless.Linq.JoinStageMeasurement.PortKind.Left,value=>samples.Add(Assert.IsType<int>(value)))){
            Assert.Empty(global::Seamless.Linq.JoinStageMeasurement.JoinAt("chosen",emptyRight,Array.Empty<int>(),item=>item,item=>item,(left,_)=>left));
            Assert.Equal(0,emptyRight.Reads);
            Assert.Empty(samples);
        }
        using var measurement=new global::Seamless.Linq.JoinStageMeasurement(1,"chosen",
            global::Seamless.Linq.JoinStageMeasurement.PortKind.Left,value=>samples.Add(Assert.IsType<int>(value)));
        var input=new JoinInput([1,2,3,4]);
        var result=global::Seamless.Linq.JoinStageMeasurement.JoinAt("chosen",input,new[]{1,2,3,4},item=>item,item=>item,(left,_)=>left).ToArray();
        Assert.Equal(new[]{1,2,3,4},result);
        Assert.Equal(new[]{1,2,3},samples);
        Assert.Equal(4,input.Reads);
        Assert.Equal(1,input.Enumerations);
    }

    private sealed class JoinInput(int[] values):IEnumerable<int>{
        public int Reads{get;private set;}
        public int Enumerations{get;private set;}
        public IEnumerator<int> GetEnumerator(){this.Enumerations++;return new Enumerator(this);}
        global::System.Collections.IEnumerator global::System.Collections.IEnumerable.GetEnumerator()=>this.GetEnumerator();
        private sealed class Enumerator(JoinInput input):IEnumerator<int>{
            private int index=-1;
            public int Current{get{input.Reads++;return input.Values[this.index];}}
            object global::System.Collections.IEnumerator.Current=>this.Current;
            public bool MoveNext()=>++this.index<input.Values.Length;
            public void Reset()=>throw new NotSupportedException();
            public void Dispose(){}
        }
        private int[] Values=>values;
    }

    private sealed class PlaybackProbe:Seamless.Management.Components.段階実行再生{
        [Parameter]public Action<PlaybackProbe> Capture{get;set;}=null!;
        protected override void OnInitialized()=>this.Capture(this);
        internal int Frames{get;private set;}
        protected override bool ShouldRender(){this.Frames++;return true;}
        internal Task PlayAsync()=>(Task)typeof(Seamless.Management.Components.段階実行再生)
            .GetMethod("再生時Async",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.Invoke(this,null)!;
    }

    [Theory,InlineData("rerun"),InlineData("hidden"),InlineData("save")]
    public async Task StageReplayIgnoresDelayedActions(string scenario){
        using var sessions=new ReplayTestSessions();
        var target=new Seamless.Management.Components.StageReplayTarget("ReplayDb","replay",1,"Sales.OpenOrders");
        var store=new ManagerStageReplaySession(new(Root()),sessions,()=>Task.FromResult<string?>("session"));
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().AddSingleton(store).BuildServiceProvider();
        await using var renderer=new PendingRender<Seamless.Management.Components.段階実行再生>(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            QueryOptimizationExecution Run(QueryOptimizationStage stage)=>new(stage,Guid.NewGuid(),null,0.5,null,null){
                ObservedOutputCount=1,Replay=new(5000,[100],true,[],0)
            };
            QueryOptimizationComparison Compare()=>new(Guid.NewGuid(),[Run(QueryOptimizationStage.Original),Run(QueryOptimizationStage.Final)]){ArtifactHash=new string('A',64)};
            var comparison=Compare();
            Task Show(bool visible=true)=>renderer.Render(new(){{"比較",comparison},{"保存対象",target},{"表示中か",visible}});
            await Show();
            var change=renderer.ChangeHandler();
            var save=renderer.Clicks().Last();
            renderer.Pending=new(TaskCreationOptions.RunContinuationsAsynchronously);
            try{
                if(scenario=="save"){
                    await renderer.Change(change,"1");
                    await renderer.Click(save);
                    Assert.Empty(await store.ListAsync(target));
                    await renderer.Click(renderer.Clicks().Last());
                    Assert.Equal(comparison.Executions[1].ExecutionId,Assert.Single(await store.ListAsync(target)).ExecutionId);
                    return;
                }
                if(scenario=="rerun"){comparison=Compare();}
                await Show(scenario!="hidden");
                await renderer.Change(change,"1");
                await Show();
                Assert.Contains(comparison.Executions[0].ExecutionId.ToString()!,renderer.Text());
                await renderer.Change(renderer.ChangeHandler(),"1");
                Assert.Contains(comparison.Executions[1].ExecutionId.ToString()!,renderer.Text());
            }finally{renderer.Pending.TrySetResult();}
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StageReplayKeepsTheNewRunWhenAnEarlierReadFinishes(bool failed){
        var target=new Seamless.Management.Components.StageReplayTarget("ReplayDb","replay",1,"Sales.OpenOrders");
        var replay=new QueryOptimizationReplay(5000,[100],true,[],0);
        using var sessions=new ReplayTestSessions();
        var pending=new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session=Task.FromResult<string?>("session");
        var store=new ManagerStageReplaySession(new(Root()),sessions,()=>session);
        var saved=await store.SaveAsync(target,new(1,QueryOptimizationStage.Final,Guid.NewGuid(),1,1,replay){ArtifactHash=new string('A',64),ComparisonId=Guid.NewGuid()});
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().AddSingleton(store).BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            PlaybackProbe probe=null!;
            var view=await renderer.RenderComponentAsync<PlaybackProbe>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"保存対象",target},{"Capture",(Action<PlaybackProbe>)(instance=>probe=instance)}
            }));
            session=pending.Task;
            var change=typeof(Seamless.Management.Components.段階実行再生)
                .GetMethod("保存切替時Async",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
            Task Read()=>(Task)change.Invoke(probe,[saved.ExecutionId.ToString()])!;
            var loading=Read();
            Assert.False(loading.IsCompleted);
            var currentId=Guid.NewGuid();
            var current=new QueryOptimizationExecution(QueryOptimizationStage.Final,currentId,null,0.5,null,null){ObservedOutputCount=1,Replay=replay};
            await probe.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"比較",new QueryOptimizationComparison(Guid.NewGuid(),[current])}
            }));
            Assert.Contains(currentId.ToString(),view.ToHtmlString());
            if(failed){pending.SetException(new IOException("late failure"));}
            else{pending.SetResult("session");}
            await loading;
            await probe.SetParametersAsync(ParameterView.Empty);
            Assert.Contains(currentId.ToString(),view.ToHtmlString());
            Assert.DoesNotContain("role=\"status\"",view.ToHtmlString());
            session=Task.FromResult<string?>("session");
            await Read();
            await probe.SetParametersAsync(ParameterView.Empty);
            Assert.DoesNotContain(currentId.ToString(),view.ToHtmlString());
            Assert.Contains(saved.ExecutionId.ToString(),view.ToHtmlString());
        });
    }

    [Fact]
    public void StageReplayIncludesEveryRowAtTheSelectedTickInBothDirections(){
        long[] ticks=[0,0,2,3,3,3,8,long.MaxValue];
        foreach(var position in new long[]{-1,0,1,2,3,4,8,long.MaxValue,7,3,0}){
            Assert.Equal(ticks.Count(tick=>tick<=position),Seamless.Management.Components.再生時刻.件数(ticks,position));
        }
        Assert.Equal(0,Seamless.Management.Components.再生時刻.件数([],0));
    }

    [Fact]
    public async Task StageReplayStopsAtTheCurrentPositionWhenItsDocumentIsHidden(){
        var execution=new QueryOptimizationExecution(QueryOptimizationStage.Final,Guid.NewGuid(),null,0.5,null,null){
            ObservedOutputCount=1,Replay=new(5000,[100],false,[],1)
        };
        var comparison=new QueryOptimizationComparison(Guid.NewGuid(),[execution]);
        using var provider=StageReplayRenderServices();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async ()=>{
            PlaybackProbe probe=null!;
            var target=new Seamless.Management.Components.StageReplayTarget("demo","demo",1,"Items");
            var parameters=ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"比較",comparison},{"保存対象",target},{"Capture",(Action<PlaybackProbe>)(instance=>probe=instance)}
            });
            var view=await renderer.RenderComponentAsync<PlaybackProbe>(parameters);
            typeof(Seamless.Management.Components.段階実行再生)
                .GetMethod("移動時",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.Invoke(probe,[2500L]);
            var playing=probe.PlayAsync();
            Assert.False(playing.IsCompleted);
            Task SetVisible(bool visible)=>probe.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string,object?>{{"表示中か",visible},{"保存対象",visible?target:null}}));
            await SetVisible(false);
            var before=probe.Frames;
            await playing;
            Assert.Equal(before,probe.Frames);
            await probe.PlayAsync();
            Assert.Equal(before,probe.Frames);
            await SetVisible(true);
            var range=System.Text.RegularExpressions.Regex.Match(view.ToHtmlString(),"""type="range"[^>]*value="(\d+)""");
            Assert.InRange(long.Parse(range.Groups[1].Value),2500,4999);
            var resumed=probe.PlayAsync();
            Assert.False(resumed.IsCompleted);
            await probe.DisposeAsync();
            await resumed;
        });
    }

    [Fact]
    public async Task StageReplayUpdatesTheFlowScaleForANewComparison(){
        using var provider=StageReplayRenderServices();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            PlaybackProbe probe=null!;
            var view=await renderer.RenderComponentAsync<PlaybackProbe>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<PlaybackProbe>)(value=>probe=value)}
            }));
            async Task<string> Width(long emitted){
                var execution=new QueryOptimizationExecution(QueryOptimizationStage.Final,Guid.NewGuid(),null,0.5,null,null){
                    ObservedOutputCount=1,Replay=new(5000,[100],true,[new([]){RecordsEmitted=emitted}],0)
                };
                await probe.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string,object?>{
                    {"比較",new QueryOptimizationComparison(Guid.NewGuid(),[execution])}
                }));
                var match=System.Text.RegularExpressions.Regex.Match(view.ToHtmlString(),"""stroke-width="([0-9.]+)" stroke="#368263" """);
                Assert.True(match.Success);
                return match.Groups[1].Value;
            }
            var equal=await Width(1);
            Assert.NotEqual(equal,await Width(4));
            Assert.Equal(equal,await Width(1));
        });
    }

    [Fact]
    public async Task StageReplayRendersScanLanesAndMissingRecordStatus(){
        var id=Guid.NewGuid();
        var execution=new QueryOptimizationExecution(QueryOptimizationStage.Final,id,null,0.5,null,"System.IO.IOException"){
            ObservedOutputCount=1,
            Replay=new(5000,[100],false,[
                new([
                    new("ReadRequested",0,0,100,null,true,null),
                    new("WaitCancelled",0,0,500,2501,null,null),
                    new("ReadFailed",0,0,2500,null,null,1),
                    new("DemandReady",1,1,2600,null,null,null),
                    new("WaitFailed",2,0,2700,2900,null,2),
                    new("WaitCompleted",3,1,3200,4100,null,null),
                    new("ReadCancelled",4,0,4900,null,null,995)
                ]){RecordsEmitted=2,EmissionTicks=[200,3000]}
            ],2){
                Joins=[new(3,1,2,false)],
                OperatorRegions=[new(1,[
                    new(new string('a',64),"where",[100],[200],false){Incoming=[new("source",[100])]},
                    new(new string('a',64),"sum",[200],[300],false){Scalar=true,Incoming=[new("where",[200])]},
                    new(new string('a',64),"source",[],[100],false)
                ],new(){{"where","Where"},{"sum","Sum"},{"source","Source"}}){
                    Totals=new(){{"where",new(5,2,new(){{"source",5}})},{"sum",new(2,1,new(){{"where",2}})},{"source",new(0,5)}}
                }]
            }
        };
        var comparison=new QueryOptimizationComparison(Guid.NewGuid(),[execution]);
        using var provider=StageReplayRenderServices();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var markup=await renderer.Dispatcher.InvokeAsync(async ()=>{
            var parameters=ParameterView.FromDictionary(new Dictionary<string,object?>{{"比較",comparison}});
            var component=await renderer.RenderComponentAsync<Seamless.Management.Components.段階実行再生>(parameters);
            return System.Net.WebUtility.HtmlDecode(component.ToHtmlString());
        });
        Assert.Contains(id.ToString(),markup);
        Assert.Contains("ダブルバッファ A/B 時間軸",markup);
        Assert.Contains("走査からの送出 0 / 2 件",markup);
        Assert.Contains("aria-label=\"クエリの結果出力 0 / 1 件\"",markup);
        Assert.Contains("走査の接続先ノードは未記録です。",markup);
        Assert.Contains("ページ記録の欠落 2 件",markup);
        Assert.Contains("読込エラー",markup);
        Assert.Contains("到達時に準備済み",markup);
        Assert.Contains("先読み要求 · ページ 0 · 0.01 ms",markup);
        Assert.Contains("待機終了（取消） · 0.05–0.25 ms",markup);
        Assert.Contains("待機エラー · エラーコード 0x00000002 · 0.27–0.29 ms",markup);
        Assert.Contains("読込取消 · エラーコード 0x000003E3",markup);
        Assert.Contains("待機完了 · 0.32–0.41 ms",markup);
        Assert.Contains("待機開始 0.32 ms へ移動",markup);
        Assert.Contains("待機終了 0.41 ms へ移動",markup);
        Assert.Contains("左入力 3 件、右入力 1 件、出力 2 件",markup);
        Assert.Contains("部分観測",markup);
        Assert.Contains("この段階の絞り込み流量は未収集です。",markup);
        Assert.Contains("実行成果物ハッシュは未記録です。",markup);
        Assert.Contains("aria-label=\"Where where 入力\" aria-pressed=\"false\"",markup);
        Assert.Contains("aria-label=\"Sum sum 出力\" aria-pressed=\"false\"",markup);
        var graph=System.Text.RegularExpressions.Regex.Match(markup,"<svg[^>]*aria-label=\"演算子の入出力の再生\"[^>]*>.*?</svg>",
            System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert.True(graph.Success);
        Assert.Contains("Source → Where · 0 / 1 件 · 観測 5 件",graph.Value);
        Assert.Contains("Where → Sum · 0 / 1 件 · 観測 2 件",graph.Value);
        Assert.Contains("stroke-width=\"64\"",graph.Value);
        Assert.Contains("stroke-width=\"25.6\"",graph.Value);
        Assert.Contains("height=\"150\"",graph.Value[..graph.Value.IndexOf('>')]);
        Assert.Contains("aria-pressed=\"false\">Where → Sum · 0 / 1 件 · 観測 2 件</button>",markup);
        Assert.DoesNotContain("選択ポート",markup);
    }


    [Fact]
    public async Task StageReplayShowsMissingWhereCountsOnlyWhenTheStageHasAWhereNode(){
        const QueryOptimizationStage stage=QueryOptimizationStage.AfterLogicalOptimization;
        const string missing="この段階の絞り込み流量は未収集です。";
        var planKey=new string('a',64);
        var execution=new QueryOptimizationExecution(stage,Guid.NewGuid(),null,0.5,null,null){
            ObservedOutputCount=1,Replay=new(100,[30],true,[],0){
                OperatorRegions=[new(1,[
                    new(planKey,"source",[],[10,20],true),
                    new(planKey,"count",[10,20],[30],true){Incoming=[new("source",[10,20])]}
                ],new(){{"source","入力"},{"count","Count"}})]
            }
        };
        using var provider=StageReplayRenderServices();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());

        var fused=await Render("Count");
        Assert.Contains("入力 → Count",fused);
        Assert.DoesNotContain(missing,fused);
        var withoutTrace=await Render(null);
        Assert.Contains("入力 → Count",withoutTrace);
        Assert.DoesNotContain(missing,withoutTrace);
        var unmeasuredWhere=await Render("Where");
        Assert.Contains(missing,unmeasuredWhere);

        Task<string> Render(string? label)=>renderer.Dispatcher.InvokeAsync(async ()=>{
            System.Text.Json.JsonElement? trace=label is null?null:System.Text.Json.JsonSerializer.SerializeToElement(new{
                StageGraphs=new Dictionary<string,object>{{stage.ToString(),new{Nodes=new[]{new{Id="node",Label=label,Inputs=Array.Empty<string>()}}}}}
            });
            var comparison=new QueryOptimizationComparison(Guid.NewGuid(),[execution]){Trace=trace,ArtifactHash=planKey};
            var parameters=ParameterView.FromDictionary(new Dictionary<string,object?>{{"比較",comparison}});
            var component=await renderer.RenderComponentAsync<Seamless.Management.Components.段階実行再生>(parameters);
            return System.Net.WebUtility.HtmlDecode(component.ToHtmlString());
        });
    }

    private static ServiceProvider StageReplayRenderServices()=>new ServiceCollection().AddLogging()
        .AddSingleton<IJSRuntime,StaticRenderScripts>()
        .AddSingleton<IManagerBrowserSessions>(_=>new ReplayTestSessions())
        .AddSingleton(provider=>new ManagerStageReplaySession(new(null),provider.GetRequiredService<IManagerBrowserSessions>(),()=>Task.FromResult<string?>(null)))
        .BuildServiceProvider();


    [Fact]
    public async Task StageReplayShowsOnlyOptedInReturnedValuesAtRecordedTimes(){
        var rows=new ObjectExecutionResult(1,true,null,[ManagementJson.Element("first sample"),ManagementJson.Element("second sample"),
            ManagementJson.Element("third sample"),ManagementJson.Element("fourth sample")],[],true);
        var execution=new QueryOptimizationExecution(QueryOptimizationStage.Final,Guid.NewGuid(),rows,0.5,null,null){
            ObservedOutputCount=5,Replay=new(5000,[0,0,0,0,100],false,[],0)
        };
        using var provider=StageReplayRenderServices();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var ordinary=await Render(execution,false);
        Assert.DoesNotContain("first sample",ordinary);
        var optedIn=await Render(execution,true);
        Assert.Contains("first sample",optedIn);
        Assert.Contains("second sample",optedIn);
        Assert.Contains("third sample",optedIn);
        Assert.DoesNotContain("fourth sample",optedIn);
        var pending=await Render(execution with{Replay=execution.Replay with{OutputTicks=[0,100,200,300,400]}},true);
        Assert.Contains("first sample",pending);
        Assert.DoesNotContain("second sample",pending);
        var unrecorded=await Render(execution with{Replay=null},true);
        Assert.DoesNotContain("first sample",unrecorded);
        var scalar=await Render(execution with{
            Result=new(1,false,null,[],[],false),ObservedOutputCount=1,Replay=execution.Replay with{OutputTicks=[0],OutputComplete=true}
        },true);
        Assert.Contains("<li><code>null</code></li>",scalar);
        var archive=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(new(Guid.NewGuid(),[execution])));
        var json=System.Text.Json.JsonSerializer.Serialize(archive,ManagementJson.Options);
        Assert.DoesNotContain("first sample",json);

        Task<string> Render(QueryOptimizationExecution stage,bool samples)=>renderer.Dispatcher.InvokeAsync(async ()=>{
            var parameters=ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"比較",new QueryOptimizationComparison(Guid.NewGuid(),[stage])},{"結果出力をサンプル表示か",samples}
            });
            var component=await renderer.RenderComponentAsync<Seamless.Management.Components.段階実行再生>(parameters);
            return System.Net.WebUtility.HtmlDecode(component.ToHtmlString());
        });
    }

    [Fact]
    public async Task StageResultsIdentifyMeasurementModeAndPartialConsumption(){
        var id=Guid.NewGuid();
        var rows=new ObjectExecutionResult(1,true,null,[ManagementJson.Element(new{Id=1})],[],true);
        var comparison=new QueryOptimizationComparison(Guid.NewGuid(),[
            new(QueryOptimizationStage.Original,id,rows,1.5,null,null){ObservedOutputCount=2},
            new(QueryOptimizationStage.AfterLogicalOptimization,Guid.NewGuid(),null,2.5,null,"System.IO.IOException"){
                ObservedOutputCount=1,Replay=new(10,[1],false,[],0)
            },
            new(QueryOptimizationStage.AfterPipelineOptimization,null,null,null,"この段階は未対応です。",null)
        ]);
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var markup=await Render(comparison);
        Assert.Contains(id.ToString(),markup);
        Assert.Contains("計測範囲は各段階の呼び出し、列挙、応答用の値への変換です。",markup);
        Assert.Contains("詳細記録なし",markup);
        Assert.Contains("詳細記録込み",markup);
        Assert.Contains("実行時の最適化判断は未取得です。",markup);
        Assert.Contains("表示 1 件・消費 2 件",markup);
        Assert.Contains("取得上限で終了",markup);
        Assert.Contains("System.IO.IOException",markup);
        Assert.Contains("元の LINQ は結果を返し、この段階は例外で終了しました。",markup);
        Assert.Contains("例外までの観測出力 1 件",markup);
        Assert.Contains("この段階は未対応です。",markup);
        var summary=markup[..markup.IndexOf("<details open>",StringComparison.Ordinal)];
        Assert.Contains("段階別の所要時間",summary);
        Assert.Contains("1.500 ms",summary);
        Assert.Contains("2.500 ms",summary);
        Assert.Contains("詳細記録なし",summary);
        Assert.Contains("詳細記録込み",summary);
        Assert.Contains("取得上限で終了",summary);
        Assert.Contains("例外で終了",summary);
        Assert.Contains("未計測",summary);

        var complete=rows with{Rows=[rows.Rows[0],ManagementJson.Element(new{Id=2})],HasMore=false};
        var allStages=await Render(comparison with{Executions=[
            new(QueryOptimizationStage.Original,id,complete,1,null,null),
            new(QueryOptimizationStage.AfterLogicalOptimization,Guid.NewGuid(),complete,1,null,null),
            new(QueryOptimizationStage.AfterPipelineOptimization,Guid.NewGuid(),rows,1,null,null),
            new(QueryOptimizationStage.Final,Guid.NewGuid(),complete with{Rows=[complete.Rows[1],complete.Rows[0]]},1,null,null)
        ]});
        Assert.Contains("結果比較の基準",allStages);
        Assert.Contains("元の LINQ と結果が一致します。",allStages);
        Assert.Contains("共通の表示範囲は一致しました。全行の一致は未確認です。",allStages);
        Assert.Contains("元の LINQ と結果が異なります。",allStages);

        var shortResult=complete with{Rows=[complete.Rows[0]]};
        foreach(var (original,optimized) in new[]{(shortResult,rows),(rows,shortResult)}){
            var confirmedDifference=await Render(comparison with{Executions=[
                new(QueryOptimizationStage.Original,id,original,1,null,null),
                new(QueryOptimizationStage.Final,Guid.NewGuid(),optimized,1,null,null)
            ]});
            Assert.Contains("元の LINQ と結果が異なります。",confirmedDifference);
            Assert.DoesNotContain("全行の一致は未確認です。",confirmedDifference);
        }

        var single=await Render(comparison with{Executions=[comparison.Executions[0]]});
        Assert.DoesNotContain("段階別の所要時間",single);
        Assert.Contains("1.500 ms",single);

        var originalError=comparison.Executions[1] with{Stage=QueryOptimizationStage.Original};
        var otherError=originalError with{Stage=QueryOptimizationStage.Final,ExecutionId=Guid.NewGuid()};
        foreach(var (execution,expected) in new[]{
            (otherError,"元の LINQ と例外の型と例外までの出力件数が一致します。"),
            (otherError with{ObservedOutputCount=0},"元の LINQ と同じ型の例外ですが、例外までの出力件数が異なります。"),
            (otherError with{ObservedOutputCount=null},"元の LINQ と同じ型の例外です。"),
            (otherError with{ErrorType="System.InvalidOperationException"},"元の LINQ と例外の型が異なります。"),
            (comparison.Executions[0] with{Stage=QueryOptimizationStage.Final},"元の LINQ は例外で終了し、この段階は結果を返しました。")
        }){
            var errorComparison=await Render(comparison with{Executions=[originalError,execution]});
            Assert.Contains(expected,errorComparison);
        }

        var final=new QueryOptimizationExecution(QueryOptimizationStage.Final,id,complete,1,null,null){
            Replay=new(10,[1],true,[],0){OptimizationDecisions=new(1,id,[
                new("JoinLookup","join-site","PrimaryKey","PrimaryKey",[
                    new("Hash","Available","EligibleButPointLookupSelected"),new("PrimaryKey","Selected","PrimaryKey")
                ]){PlanKey="observed-plan",NodeId="fragment0"},
                new("HistoryScan",null,"HashIndex","InitialLogChanged",[
                    new("InitialLog","Excluded","InitialLogChanged"),new("HashIndex","Selected","InitialLogChanged")
                ]){Partition=0,TableId=7,ReadVersion=2},
                new("NumaCountPlacement",null,"Unpinned","NoImprovement",[
                    new("Unpinned","Selected","ReturnBaselineDuringComparison"),new("NumaPinned","Compared","NoImprovement")
                ]){ComparedRoutes=["Unpinned","NumaPinned"],Calibration=[new("BaselineElapsed",1.25,"ms","DirectMeasurement")]}
            ],1)}
        };
        var recorded=await Render(comparison with{Executions=[final]});
        Assert.Contains("data-plan-key=\"observed-plan\"",recorded);
        Assert.Contains("fragment0",recorded);
        Assert.Contains("主キー探索",recorded);
        Assert.Contains("ハッシュ索引順",recorded);
        Assert.Contains("ログの世代または範囲が初期ロード時から変わっています。",recorded);
        Assert.Contains("初期ログ順</th><td>除外",recorded);
        Assert.Contains("固定なしの経過時間",recorded);
        Assert.Contains("1.25 ms",recorded);
        Assert.Contains("今回の比較実測",recorded);
        Assert.Contains("採取上限などで記録できなかった判断 1 件",recorded);
        Assert.DoesNotContain("実行時の最適化判断は未取得です。",recorded);

        Task<string> Render(QueryOptimizationComparison result)=>renderer.Dispatcher.InvokeAsync(async ()=>{
            var parameters=ParameterView.FromDictionary(new Dictionary<string,object?>{{"比較",result}});
            var component=await renderer.RenderComponentAsync<Seamless.Management.Components.段階実行結果>(parameters);
            return System.Net.WebUtility.HtmlDecode(component.ToHtmlString());
        });
    }

    [Fact]
    public async Task StageResultsReplaceCodeAndGraphTogether(){
        var trace=System.Text.Json.JsonSerializer.SerializeToElement(new{
            SchemaVersion=1,Events=Array.Empty<object>(),LayerTerminations=Array.Empty<object>(),
            Stages=new{Original="FirstCall();"+new string(' ',50_000)},
            StageGraphs=new{Original=new{Nodes=new[]{new{Id="call",Label="Call",Inputs=Array.Empty<string>(),Start=0,Length=9}},Complete=true}}
        });
        var original=new QueryOptimizationComparison(Guid.NewGuid(),[new(QueryOptimizationStage.Original,null,null,null,"missing",null)]){Trace=trace};
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestStageResults? view=null;
            var open=EventCallback.Factory.Create<QueryOptimizationStage>(this,static _=>{});
            ParameterView Parameters(QueryOptimizationComparison comparison,bool enabled=true)=>ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"比較",comparison},{"段階図を開く時",enabled?open:default},{"Capture",(Action<TestStageResults>)(value=>view=value)}
            });
            var rendered=await renderer.RenderComponentAsync<TestStageResults>(Parameters(original));
            string Html()=>System.Net.WebUtility.HtmlDecode(rendered.ToHtmlString());
            const string button="この段階のクエリ図を開く";
            const string notice="段階別の生成 C# の記録あり";
            Assert.Contains("FirstCall",Html());
            Assert.Contains(button,Html());
            Assert.Contains(notice,Html());
            if(Environment.GetEnvironmentVariable("SEAMLESS_MEASURE_STAGE_RENDER")=="1"){
                ThreadMeasurement.Run("Result",()=>{for(var i=0;i<20;i++){view!.Refresh();}});
            }
            await view!.SetParametersAsync(Parameters(original,false));
            Assert.DoesNotContain(button,Html());
            Assert.Contains("FirstCall",Html());
            var updated=original with{Trace=System.Text.Json.JsonSerializer.SerializeToElement(new{Stages=new{Original="NextCall();"}})};
            await view.SetParametersAsync(Parameters(original with{Trace=null}));
            Assert.DoesNotContain("FirstCall",Html());
            Assert.DoesNotContain(notice,Html());
            await view.SetParametersAsync(Parameters(updated));
            Assert.Contains("NextCall",Html());
            Assert.DoesNotContain("FirstCall",Html());
            Assert.DoesNotContain(button,Html());
            await view.SetParametersAsync(Parameters(original));
            Assert.Contains(button,Html());
        });
    }
    public sealed class TestStageResults:Seamless.Management.Components.段階実行結果{
        [Parameter]public Action<TestStageResults> Capture{get;set;}=null!;
        protected override void OnInitialized()=>this.Capture(this);
        internal void Refresh()=>this.StateHasChanged();
    }

    [Fact]
    public async Task OptimizationHistoryNavigatesRewritesAndReportsMissingNodeCorrespondence(){
        var trace=OptimizationTraceReader.Read(ManagementJson.Element(new{
            SchemaVersion=1,LayerTerminations=Array.Empty<object>(),Events=new[]{
                new{Layer="Pipeline",Phase="SemanticPlan",RuleId="JoinConsumptionPlan",Changed=true,Before="candidate",After="plan"},
                new{Layer="Syntax",Phase="OptimizeVisitor",RuleId="Optimize.PredicatePushdown",Changed=true,Before="before pushdown",After="after pushdown"},
                new{Layer="Pipeline",Phase="NormalizeStages",RuleId="Pipeline.Where",Changed=true,Before="before fusion",After="after fusion"},
                new{Layer="Pipeline",Phase="NormalizeStages",RuleId="Pipeline.Take",Changed=false,Before="unchanged",After="unchanged"}
            }
        }),includeCode:true);
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var markup=await renderer.Dispatcher.InvokeAsync(async ()=>{
            var parameters=ParameterView.FromDictionary(new Dictionary<string,object?>{{"追跡",trace}});
            var component=await renderer.RenderComponentAsync<Seamless.Management.Components.最適化変更履歴>(parameters);
            return System.Net.WebUtility.HtmlDecode(component.ToHtmlString());
        });
        Assert.Contains("1 / 2",markup);
        Assert.Contains("2 / 2",markup);
        Assert.Contains("変更の前後の C#",markup);
        Assert.Contains("Optimize.PredicatePushdown",markup);
        Assert.DoesNotContain("Syntax ·",markup);
        Assert.DoesNotContain("JoinConsumptionPlan",markup);
        Assert.DoesNotContain("Pipeline.Take",markup);
        Assert.Contains("before pushdown",markup);
        Assert.Contains("after pushdown",markup);
        Assert.Contains("この変更のノード対応は未記録です。",markup);
    }

    [Fact]
    public void StageReplayArchiveKeepsRealReadEventsAndExecutionIdentity(){
        var directory=Root();
        Directory.CreateDirectory(directory);
        using var logDevice=global::Tsavorite.core.Devices.CreateLogDevice(Path.Combine(directory,"scan"));
        using var objectDevice=global::Tsavorite.core.Devices.CreateLogDevice(Path.Combine(directory,"objects"));
        using var store=global::Seamless.Collections.Tsavorite.Store.Create().Create<int>(logDevice,objectDevice);
        using var set=store.Create();
        for(var index=0;index<200;index++){Assert.True(set.Add(index));}
        var log=store.Store.Log;
        log.FlushAndEvict(wait:true);
        Assert.True(log.HeadAddress>log.BeginAddress);

        using var capture=new StageReplayCapture();
        var started=System.Diagnostics.Stopwatch.GetTimestamp();
        var rows=0;
        using(var iterator=log.Scan(log.BeginAddress,log.TailAddress,global::Tsavorite.core.DiskScanBufferingMode.DoublePageBuffering)){
            while(iterator.GetNext()){rows++;capture.Output(started);}
        }
        var elapsed=System.Diagnostics.Stopwatch.GetElapsedTime(started);
        Assert.Equal(200,rows);
        var replay=capture.Complete(started,elapsed,rows,true);
        var scan=Assert.Single(replay.Scans);
        Assert.Contains(scan.Events,entry=>entry.Kind=="ReadRequested");
        Assert.Contains(scan.Events,entry=>entry.Kind=="ReadCompleted");
        Assert.Equal(0,replay.DroppedScanEvents);
        Assert.Equal(rows,scan.RecordsEmitted);
        var emitted=Assert.IsType<long[]>(scan.EmissionTicks);
        Assert.Equal(rows,emitted.Length);
        Assert.All(scan.Events.Where(entry=>entry.EndTicks.HasValue),wait=>
            Assert.DoesNotContain(emitted,tick=>wait.Ticks<tick&&tick<wait.EndTicks));

        var archive=new Seamless.Management.Components.StageReplayArchive(1,QueryOptimizationStage.AfterPipelineOptimization,Guid.NewGuid(),rows,rows,replay);
        var bytes=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archive,ManagementJson.Options);
        var archivePath=Path.Combine(directory,"stage-replay.json");
        File.WriteAllBytes(archivePath,bytes);
        var restored=Seamless.Management.Components.StageReplayArchive.Read(File.ReadAllBytes(archivePath));
        Assert.Equal(archive.ExecutionId,restored.ExecutionId);
        Assert.Equal(archive.Stage,restored.Stage);
        Assert.Equal(rows,restored.Observed);
        Assert.Equal(replay.OutputTicks,restored.Replay.OutputTicks);
        var restoredScan=Assert.Single(restored.Replay.Scans);
        Assert.Equal(scan.Events,restoredScan.Events);
        Assert.Equal(scan.RecordsEmitted,restoredScan.RecordsEmitted);
        Assert.Equal(emitted,restoredScan.EmissionTicks);
    }

    [Fact]
    public async Task ManagerSavedStageReplayReopensTheSameWaitAndIsolatesAccountAndQuery(){
        var root=Root();
        var target=new Seamless.Management.Components.StageReplayTarget("ReplayDb","replay",1,"Sales.OpenOrders");
        var wait=new QueryScanEvent("WaitCompleted",71,1,20,60,true,null);
        var scan=new QueryScanTimeline([wait]){RecordsEmitted=2,EmissionTicks=[8,72]};
        var replay=new QueryOptimizationReplay(100,[10,76],true,[scan],0);
        var archive=new Seamless.Management.Components.StageReplayArchive(1,QueryOptimizationStage.Final,Guid.NewGuid(),2,2,replay){
            ArtifactHash=new string('A',64),ComparisonId=Guid.NewGuid()
        };
        using var sessions=new ReplayTestSessions();
        Task<string?> BrowserId()=>Task.FromResult<string?>("session");
        var first=new ManagerStageReplaySession(new(root),sessions,BrowserId);
        Assert.Empty(await first.ListAsync(target));
        var saved=await first.SaveAsync(target,archive);
        Assert.Equal(saved,await first.SaveAsync(target,archive));
        await Assert.ThrowsAsync<InvalidDataException>(()=>first.SaveAsync(target,archive with{ComparisonId=Guid.NewGuid()}));

        var reopened=new ManagerStageReplaySession(new(root),sessions,BrowserId);
        var newer=target with{PublishedVersion=2};
        Assert.Equal(saved,Assert.Single(await reopened.ListAsync(newer)));
        var restored=await reopened.ReadAsync(newer,archive.ExecutionId);
        Assert.Equal(archive.ExecutionId,restored.ExecutionId);
        Assert.Equal(archive.ComparisonId,restored.ComparisonId);
        Assert.Equal(archive.ArtifactHash,restored.ArtifactHash);
        Assert.Equal(QueryOptimizationStage.Final,restored.Stage);
        Assert.Equal((2,2),(restored.Observed,restored.Returned));
        Assert.Equal(new long[]{10,76},restored.Replay.OutputTicks);
        var restoredScan=Assert.Single(restored.Replay.Scans);
        Assert.Equal(wait,Assert.Single(restoredScan.Events));
        Assert.Equal(new long[]{8,72},restoredScan.EmissionTicks);
        Assert.Empty(await reopened.ListAsync(target with{ObjectId="Sales.OtherOrders"}));
        Assert.Empty(await reopened.ListAsync(target with{DefinitionId="another-db"}));
        Assert.Empty(await reopened.ListAsync(target with{DraftBundleHash=new string('B',64)}));

        var source=target with{ObjectId=null,SourceHash=Seamless.Management.Components.StageReplayTarget.HashSource("q.Sales.Orders.Count()")};
        await first.SaveAsync(source,archive);
        Assert.Empty(await reopened.ListAsync(source with{SourceHash=Seamless.Management.Components.StageReplayTarget.HashSource("q.Sales.Orders.Sum(row=>row.Id)")}));
        var key=new string('C',64);
        var withSamples=archive with{ExecutionId=Guid.NewGuid(),Replay=replay with{
            WhereRegions=[new(key,1,true,[new("filter",2,1)])],
            WhereSamples=new(key,1,"filter",global::Seamless.Execution.QueryProfileWherePort.Passed,[new(10,"42")])
        }};
        await first.SaveAsync(target,withSamples);
        sessions.Permissions=ManagementPermission.View|ManagementPermission.ReadRows|ManagementPermission.Execute;
        var sourceDenied=await Assert.ThrowsAsync<ManagementException>(()=>reopened.ReadAsync(target,withSamples.ExecutionId));
        Assert.Equal("Permission",sourceDenied.Code);
        Assert.Equal(archive.ExecutionId,(await reopened.ReadAsync(target,archive.ExecutionId)).ExecutionId);
        sessions.Permissions|=ManagementPermission.Apply;
        await first.SaveAsync(source,withSamples);
        Assert.Equal(withSamples.ExecutionId,(await reopened.ReadAsync(source,withSamples.ExecutionId)).ExecutionId);
        sessions.Permissions=ManagementPermission.All;
        sessions.Name="another-user";
        Assert.Empty(await reopened.ListAsync(target));
        var denied=await Assert.ThrowsAsync<ManagementException>(()=>reopened.ReadAsync(target,archive.ExecutionId));
        Assert.Equal("NotFound",denied.Code);
        sessions.Name="owner";sessions.Permissions=ManagementPermission.View;
        denied=await Assert.ThrowsAsync<ManagementException>(()=>reopened.ReadAsync(target,archive.ExecutionId));
        Assert.Equal("Permission",denied.Code);
    }

    [Fact]
    public async Task SavedStageSourceReopensTheExecutedVersionWithCurrentPermissions(){
        var root=Root();
        var target=new Seamless.Management.Components.StageReplayTarget("ReplayDb","replay",1,"Sales.OpenOrders");
        const QueryOptimizationStage stage=QueryOptimizationStage.AfterLogicalOptimization;
        var code="return rows.Where(predicate);"+new string(' ',140_000);
        var trace=System.Text.Json.JsonSerializer.SerializeToElement(new{
            Stages=new{Original="other stage",AfterLogicalOptimization=code},
            StageGraphs=new{AfterLogicalOptimization=new{Nodes=new[]{new{Id="filter",Label="Where",Inputs=Array.Empty<string>(),Start=7,Length=4}},Complete=true}}
        });
        var run=new QueryOptimizationExecution(stage,Guid.NewGuid(),null,1,null,"System.Exception"){
            ObservedOutputCount=0,Replay=new(1,[],false,[],0)
        };
        var comparison=new QueryOptimizationComparison(Guid.NewGuid(),[run]){ArtifactHash=new string('F',64),Trace=trace};
        var replay=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(comparison));
        var planKey=new string('C',64);
        var archive=replay.WithSource(target,comparison,planKey,["filter"]);
        Assert.Null(replay.WithSource(target,comparison with{Trace=null},null,null).Source);
        using var sessions=new ReplayTestSessions();
        ManagerStageReplaySession Open()=>new(new(root),sessions,()=>Task.FromResult<string?>("session"));
        var first=Open();
        await Assert.ThrowsAsync<InvalidDataException>(()=>first.SaveAsync(target,replay.WithSource(target,comparison,null,["filter"])));
        await Assert.ThrowsAsync<InvalidDataException>(()=>first.SaveAsync(target,replay.WithSource(target,comparison,planKey,["other"])));
        var entry=await first.SaveAsync(target,archive);
        Assert.Equal(entry,await first.SaveAsync(target,archive));
        Assert.Throws<InvalidDataException>(()=>replay.WithSource(target,comparison with{ArtifactHash=new string('B',64)},planKey,["filter"]));
        Assert.Throws<InvalidDataException>(()=>replay.WithSource(target,comparison with{Executions=[run with{ExecutionId=Guid.NewGuid()}]},planKey,["filter"]));
        var reopened=Open();
        var nextVersion=target with{PublishedVersion=2};
        var restored=await reopened.ReadAsync(nextVersion,entry.ExecutionId);
        var source=Assert.IsType<Seamless.Management.Components.SavedStageSource>(restored.Source);
        Assert.Equal(target,source.Target);
        Assert.Equal(planKey,source.PlanKey);
        Assert.Equal("filter",Assert.Single(source.MeasuredNodes));
        var graph=OptimizationStageGraphView.Read(source.Trace,stage);
        Assert.Equal(code,graph.Code);
        Assert.Equal(7,Assert.Single(graph.Nodes).Start);
        Assert.Null(OptimizationStageGraphView.Read(source.Trace,QueryOptimizationStage.Original).Code);
        await Assert.ThrowsAsync<InvalidDataException>(()=>first.SaveAsync(nextVersion,archive));
        sessions.Permissions=ManagementPermission.View|ManagementPermission.ReadRows|ManagementPermission.Execute;
        Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(()=>first.SaveAsync(target,archive))).Code);
        var timingOnly=await reopened.ReadAsync(target,entry.ExecutionId);
        Assert.Null(timingOnly.Source);
        Assert.False(timingOnly.CanOpenSource);
        Assert.Equal(run.Replay.DurationTicks,timingOnly.Replay.DurationTicks);
    }

    private sealed class ReplayTestSessions:IManagerBrowserSessions{
        public string Name="owner";
        public ManagementPermission Permissions=ManagementPermission.All;
        public Guid InstanceId{get;}=Guid.NewGuid();
        public string PathBase=>"/manager/";
        public TimeSpan SessionLifetime=>TimeSpan.FromMinutes(1);
        public UserInfo Authenticate(string? id){
            if(id!="session"){throw new ManagementException("Authentication","Invalid test session");}
            return new(this.Name,[new("ReplayDb",this.Permissions)],false);
        }
        public void Dispose(){}
    }

    [Fact]
    public void StageReplayReservesEventAndEmissionSlotsForEveryWorker(){
        using var capture=new StageReplayCapture();
        using var source=new System.Diagnostics.ActivitySource("Tsavorite.ScanPageTimeline");
        var started=System.Diagnostics.Stopwatch.GetTimestamp();
        for(var worker=1;worker<=2;worker++){
            using var scan=Assert.IsType<System.Diagnostics.Activity>(source.StartActivity("IndexedScan"));
            var stamp=System.Diagnostics.Stopwatch.GetTimestamp();
            scan.SetTag("scan.worker",worker);
            scan.SetTag("records.emitted",200L);
            scan.SetTag("records.emission.timestamps",Enumerable.Repeat(stamp,200).ToArray());
            for(var page=0;page<300;page++){
                scan.AddEvent(new("ReadRequested",tags:new(){{"page",(long)page},{"frame",0L},{"timestamp",stamp}}));
            }
        }
        var replay=capture.Complete(started,System.Diagnostics.Stopwatch.GetElapsedTime(started),0,true);
        Assert.Equal(88,replay.DroppedScanEvents);
        Assert.Equal(new int?[]{1,2},replay.Scans.Select(scan=>scan.Worker));
        Assert.All(replay.Scans,scan=>{
            Assert.Equal(200,scan.RecordsEmitted);
            Assert.Equal(128,scan.EmissionTicks!.Length);
            Assert.Equal(Enumerable.Range(0,256).Select(page=>(long)page),scan.Events.Select(entry=>entry.Page));
        });
    }

    [Theory]
    [InlineData("single")]
    [InlineData("indexed")]
    [InlineData("parallel")]
    [InlineData("parallel-single-worker")]
    [InlineData("aggregate")]
    [InlineData("join")]
    [InlineData("join-empty")]
    [InlineData("join-order")]
    [InlineData("join-order-indexed")]
    [InlineData("join-order-empty")]
    [InlineData("join-order-right-empty")]
    public async Task GeneratedFinalStageBindsThePhysicalScanToItsProviderNode(string operation){
        const string rowType="TransactionRows<int,(int Id,long Balance)>";
        var parallel=operation.StartsWith("parallel",StringComparison.Ordinal);
        var oneWorker=operation=="parallel-single-worker";
        var indexed=operation is "indexed" or "join-order-indexed";
        var secondScan=!parallel&&operation is not ("single" or "indexed");
        var parameters=rowType+" input";
        var arguments="input";
        if(secondScan){
            parameters+=","+rowType+" other";
            arguments+=",other";
        }
        var (query,expected,expectedReceivers)=operation switch{
            _ when parallel=>("input.Count()",240,new[]{("Count",240)}),
            "join-order-right-empty"=>("input.Where(row=>row.Id>3).Join(other.Where(row=>row.Id>37),left=>left.Id,right=>right.Id,(left,right)=>left.Id).OrderByDescending(row=>row).ToArray()",
                0,new[]{("Join 左入力",64),("Join 右入力",37)}),
            "join-order-empty"=>("input.Where(row=>row.Id>80).Join(other.Where(row=>row.Id>0),left=>left.Id,right=>right.Id,(left,right)=>left.Id).OrderByDescending(row=>row).ToArray()",
                0,new[]{("Join 左入力",80),("Join 右入力",37)}),
            "join-order" or "join-order-indexed"=>("input.Where(row=>row.Id>3).Join(other.Where(row=>row.Id>0),left=>left.Id,right=>right.Id,(left,right)=>left.Id).OrderByDescending(row=>row).ToArray()",
                34,new[]{("Join 左入力",80),("Join 右入力",37)}),
            "join-empty"=>("input.Where(row=>row.Id>80).Join(other.Where(row=>row.Id>0),left=>left.Id,right=>right.Id,(left,right)=>left.Id).Count()",
                0,new[]{("Join 左入力",80),("Join 右入力",37)}),
            "join"=>("input.Where(row=>row.Id>3).Join(other.Where(row=>row.Id>0),left=>left.Id,right=>right.Id,(left,right)=>left.Id).Count()",
                34,new[]{("Join 左入力",80),("Join 右入力",37)}),
            "aggregate"=>("input.Where(row=>row.Id>0).Select(row=>row.Id).Sum()+other.Where(row=>row.Id>0).Count()",
                3277,new[]{("Sum",80),("Count",37)}),
            _=>("input.Where(row=>row.Id>0).Select(row=>row.Id).Sum()",3240,new[]{("Sum",80)})
        };
        var orderedJoin=operation.StartsWith("join-order",StringComparison.Ordinal);
        var emptyJoin=operation is "join-empty" or "join-order-empty";
        var resultType=orderedJoin?"int[]":"int";
        var source=$$"""
            using System.Linq;
            using Seamless.Transactions.Collections;
            public sealed class ScanFixture{
                public static {{resultType}} Run({{parameters}})=>SumRows({{arguments}});
                [global::Seamless.FLinq.LinqIntercept(true,EmitOptimizationStages=true)]
                private static {{resultType}} SumRows({{parameters}})=>{{query}};
            }
            """;
        using var compiled=new RuntimeCompiler().Compile(new("",[new("ScanFixture.cs",source)],[]));
        Assert.DoesNotContain(compiled.Result.Diagnostics,item=>item.Severity=="Error");
        var plan=Assert.Single(compiled.Result.Plans,plan=>plan.MethodKey.Contains("ScanFixture.SumRows",StringComparison.Ordinal));
        var root=Root();
        Directory.CreateDirectory(root);
        File.WriteAllBytes(Path.Combine(root,"bound-scan-plan.json"),System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(plan,ManagementJson.Options));
        var receivers=plan.Nodes.Where(node=>node.Properties.ContainsKey("GeneratedScanReceiverMarker"))
            .ToDictionary(node=>node.Properties.GetValueOrDefault("GeneratorState.terminalKind")??node.Label,StringComparer.Ordinal);
        Assert.Equal(expectedReceivers.Length,receivers.Count);
        var code=Assert.IsType<GeneratedExecutionCode>(plan.GeneratedCode);
        var ranges=expectedReceivers.Select(read=>{
            var range=Assert.Single(code.PlanRanges!,item=>item.NodeId==receivers[read.Item1].Id);
            var snippet=code.BodyText!.Substring(range.Start,range.Length);
            if(orderedJoin&&read.Item1=="Join 左入力"){Assert.Contains("transactionJoinOuter",snippet);}
            else if(parallel){Assert.Contains(".IterateParallel(",snippet);}
            else{Assert.Contains(".Iterate(",snippet);}
            return range;
        }).ToArray();
        var isJoin=orderedJoin||emptyJoin||operation=="join";
        if(isJoin){
            var join=Assert.Single(plan.Nodes,node=>node is {Kind:"Fragment",Label:"Join"});
            AssertJoinSide("outer","Join 左入力");
            AssertJoinSide("inner","Join 右入力");

            void AssertJoinSide(string role,string receiverLabel){
                var port=Assert.Single(plan.Edges,edge=>edge.To==join.Id&&edge.InputRole==role);
                var pipeline=Assert.Single(plan.Nodes,node=>node.Id==port.From);
                var filter=Assert.Single(plan.Nodes,node=>node.Id==Assert.Single(pipeline.Inputs));
                Assert.Equal("Where",filter.Label);
                Assert.Equal(receivers[receiverLabel].Id,Assert.Single(filter.Inputs));
            }
        }else{
            Assert.Equal(ranges.OrderBy(range=>range.Start),ranges);
        }
        var artifactContext=new ManagedLoadContext();
        try{
            using var image=new MemoryStream(compiled.AssemblyBytes);
            var assembly=artifactContext.LoadFromStream(image);
            var steps=Assert.Single(assembly.GetTypes(),type=>type.Name.EndsWith("_Steps",StringComparison.Ordinal));
            var measured=steps.GetMethod("MeasureFinal");
            Assert.NotNull(measured);

            using var resources=new global::Seamless.Execution.ExecutionScope(new(){
                MemoryLimitBytes=32L<<20,TemporaryStorageLimitBytes=16L<<20,TemporaryDirectory=root,
                MaximumQueryWorkers=parallel?(oneWorker?1:2):Environment.ProcessorCount
            });
            using var store=global::Seamless.Execution.Store.Open(root,new(){MemoryBytes=24L<<20,DiskBytes=16L<<20},parentBudget:resources.Budget);
            var (firstTable,firstData)=CreateTable(1);
            using var table=firstTable;
            var (secondTable,secondData)=secondScan?CreateTable(2):default;
            using var other=secondTable;
            await using var owner=new global::Seamless.Transactions.TransactionCoordinator(null,null,null,new(){
                Concurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Optimistic,ParentBudget=resources.Budget,
                History=new(){MaxRetainedMemoryBytes=1<<20,MaxRetainedStorageBytes=8<<20,MaxMetadataBytes=256<<10,
                    MaintenanceReserveMemoryBytes=64<<10,MaintenanceReserveStorageBytes=64<<10,MaintenanceWaitTimeout=TimeSpan.FromSeconds(5)}
            });
            Seed(table,firstData,parallel?240:80);
            if(other is not null){Seed(other,secondData!,37);}
            if(indexed){
                await using var update=await owner.BeginAsync();
                Assert.True(table.For(update).Replace(80,(80,200L)));
                await update.CommitAsync();
                firstData.Store.Log.FlushAndEvict(wait:true);
            }
            await using var read=await owner.BeginReadOnlyAsync();
            object?[] inputs=other is null?[table.For(read).Rows]:[table.For(read).Rows,other.For(read).Rows];
            var ordinaryReplay=Record(steps.GetMethod("Final")!);
            var replay=Record(measured);
            var expectedReads=emptyJoin?expectedReceivers[..1]:expectedReceivers;
            if(isJoin){
                var expectedJoin=operation switch{
                    "join-empty" or "join-order-empty"=>new QueryStageJoinCounts(0,0,0,true),
                    "join-order-right-empty"=>new(1,0,0,true),
                    _=>new(77,37,34,true)
                };
                Assert.Equal(expectedJoin,Assert.Single(replay.Joins!));
                var joinNode=Assert.Single(plan.Nodes,node=>node is {Kind:"Fragment",Label:"Join"});
                var generated=Assert.IsType<GeneratedExecutionCode>(plan.GeneratedCode);
                var lookupRange=Assert.Single(generated.PlanRanges,range=>range.NodeId==joinNode.Id);
                Assert.StartsWith("new global::Seamless.Linq.PartitionedLookupBuilder<",
                    generated.BodyText!.Substring(lookupRange.Start,lookupRange.Length));
            }
            if(parallel&&!oneWorker){
                Assert.Empty(ordinaryReplay.Scans);
                Assert.Equal(2,replay.Scans.Length);
                Assert.Equal(new int?[]{1,2},replay.Scans.Select(scan=>scan.Worker));
                Assert.Equal(240,replay.Scans.Sum(scan=>scan.RecordsEmitted));
                Assert.All(replay.Scans,scan=>{
                    Assert.Equal(new QueryScanReceiver(QueryVisualizationData.PlanKey(plan),receivers["Count"].Id,"Count"),scan.Receiver);
                    Assert.Equal("Indexed",scan.Kind);
                    Assert.True(scan.RecordsEmitted>0);
                    Assert.NotEmpty(scan.EmissionTicks!);
                    Assert.Contains(scan.Events,eventRecord=>eventRecord.Kind=="WaitCompleted");
                    Assert.All(scan.Events.Where(entry=>entry.EndTicks.HasValue),wait=>
                        Assert.DoesNotContain(scan.EmissionTicks!,tick=>wait.Ticks<tick&&tick<wait.EndTicks));
                });
                Assert.Equal(240,replay.Scans.Sum(scan=>scan.EmissionTicks!.Length));
                Assert.InRange(replay.Scans.Sum(scan=>scan.Events.Length),1,512);
            }else{
                Assert.Equal(expectedReads.Length,ordinaryReplay.Scans.Length);
                Assert.Equal(expectedReads.Length,replay.Scans.Length);
                foreach(var (label,records) in expectedReads){
                    var ordinary=Assert.Single(ordinaryReplay.Scans,scan=>scan.RecordsEmitted==records);
                    var observed=Assert.Single(replay.Scans,scan=>scan.RecordsEmitted==records);
                    Assert.Null(ordinary.Receiver);
                    Assert.Equal(new QueryScanReceiver(QueryVisualizationData.PlanKey(plan),receivers[label].Id,label),observed.Receiver);
                    foreach(var scan in new[]{ordinary,observed}){
                        Assert.Null(scan.Worker);
                        Assert.Equal(indexed&&label!="Join 右入力"?"Indexed":null,scan.Kind);
                        Assert.Equal(records,scan.RecordsEmitted);
                        Assert.Contains(scan.Events,entry=>entry.Kind=="ReadRequested");
                        Assert.Contains(scan.Events,entry=>entry.Kind=="ReadCompleted");
                        Assert.Equal(records,scan.EmissionTicks!.Length);
                        Assert.All(scan.Events.Where(entry=>entry.EndTicks.HasValue),wait=>
                            Assert.DoesNotContain(scan.EmissionTicks,tick=>wait.Ticks<tick&&tick<wait.EndTicks));
                    }
                }
            }

            var archive=new Seamless.Management.Components.StageReplayArchive(1,QueryOptimizationStage.Final,Guid.NewGuid(),1,1,replay);
            var bytes=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archive,ManagementJson.Options);
            File.WriteAllBytes(Path.Combine(root,"bound-scan-replay.json"),bytes);
            var trace=Assert.IsType<string>(steps.GetField("OptimizationTraceJson")!.GetRawConstantValue());
            File.WriteAllText(Path.Combine(root,"bound-scan-trace.json"),trace);
            var restored=Seamless.Management.Components.StageReplayArchive.Read(bytes);
            Assert.Equal(replay.Scans.Length,restored.Replay.Scans.Length);
            for(var index=0;index<replay.Scans.Length;index++){
                Assert.Equal(replay.Scans[index].Kind,restored.Replay.Scans[index].Kind);
                Assert.Equal(replay.Scans[index].Worker,restored.Replay.Scans[index].Worker);
                Assert.Equal(replay.Scans[index].Receiver,restored.Replay.Scans[index].Receiver);
                Assert.Equal(replay.Scans[index].Events,restored.Replay.Scans[index].Events);
                Assert.Equal(replay.Scans[index].EmissionTicks,restored.Replay.Scans[index].EmissionTicks);
            }
            var bad=archive with{Stage=QueryOptimizationStage.Original};
            Assert.Throws<InvalidDataException>(()=>Seamless.Management.Components.StageReplayArchive.Read(
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(bad,ManagementJson.Options)));

            QueryOptimizationReplay Record(System.Reflection.MethodInfo entry){
                using var capture=new StageReplayCapture(scanPlans:[plan]);
                var started=System.Diagnostics.Stopwatch.GetTimestamp();
                var result=CompiledFixtureCall.Invoke(entry,null,inputs);
                if(orderedJoin){Assert.Equal(Enumerable.Range(4,expected).Reverse(),Assert.IsType<int[]>(result));}
                else{Assert.Equal(expected,result);}
                capture.Output(started);
                return capture.Complete(started,System.Diagnostics.Stopwatch.GetElapsedTime(started),1,true);
            }

            (global::Seamless.Transactions.Collections.VersionedTransactionalTable<int,(int Id,long Balance)> Table,
                global::Seamless.Collections.Tsavorite.HistoryStore Data) CreateTable(int id){
                var name="scan"+id;
                var data=TsavoriteStores.CreateTsavoriteHistory(store,"rows"+id,
                    new(){IndexSize=parallel?1<<17:64,PageSize=4096,SegmentSize=1<<16,LogMemorySize=1<<16},
                    global::Seamless.Transactions.Collections.VersionedTransactionalTable<int,(int,long)>.StorageIdentity(
                        name,global::Seamless.Transactions.Collections.VersionedRecordEncoding.Canonical));
                var created=new global::Seamless.Transactions.Collections.VersionedTransactionalTable<int,(int Id,long Balance)>(
                    0,id,name,data,resources,1024,static row=>row.Id);
                return (created,data);
            }

            void Seed(global::Seamless.Transactions.Collections.VersionedTransactionalTable<int,(int Id,long Balance)> target,
                global::Seamless.Collections.Tsavorite.HistoryStore data,int count){
                owner.Register(target);
                using(var snapshot=target.BeginUnpublishedSnapshot()){
                    for(var key=1;key<=count;key++){Assert.True(snapshot.Add((key,100L)));}
                    snapshot.Complete();
                }
                data.Store.Log.FlushAndEvict(wait:true);
                Assert.True(data.Store.Log.HeadAddress>data.Store.Log.BeginAddress);
            }
        }finally{artifactContext.Unload();}
    }

    [Fact]
    public async Task AdaptiveJoinReplaysTheActualSwitchAfterSixtyFourPointProbes(){
        const string source="""
            using System.Linq;
            using Seamless.Transactions.Collections;
            public sealed class AdaptiveJoinFixture{
                public static int Key((int Id,long Balance) row)=>row.Id;
                public static int[] Run(TransactionRows<int,(int Id,long Balance)> left,
                    TransactionRows<int,(int Id,long Balance)> right,int limit)=>ReadRows(left,right,limit);
                [global::Seamless.FLinq.LinqIntercept(true,EmitOptimizationStages=true)]
                private static int[] ReadRows(TransactionRows<int,(int Id,long Balance)> left,
                    TransactionRows<int,(int Id,long Balance)> right,int limit)=>
                    left.Where(row=>row.Id<=limit).Join(right,row=>(int)row.Balance,Key,(row,match)=>row.Id).ToArray();
            }
            """;
        using var compiled=new RuntimeCompiler().Compile(new("",[new("AdaptiveJoinFixture.cs",source)],[]));
        Assert.DoesNotContain(compiled.Result.Diagnostics,item=>item.Severity=="Error");
        var plan=Assert.Single(compiled.Result.Plans,plan=>plan.MethodKey.Contains("AdaptiveJoinFixture.ReadRows",StringComparison.Ordinal));
        Assert.Contains(plan.Nodes,node=>node.Label=="Join"&&node.Properties.GetValueOrDefault("PhysicalJoin.Method")=="PointOrHash");
        var context=new ManagedLoadContext();
        try{
            using var image=new MemoryStream(compiled.AssemblyBytes);
            var assembly=context.LoadFromStream(image);
            var key=assembly.GetType("AdaptiveJoinFixture",throwOnError:true)!.GetMethod("Key")!.CreateDelegate<Func<(int Id,long Balance),int>>();
            var steps=Assert.Single(assembly.GetTypes(),type=>type.Name.EndsWith("_Steps",StringComparison.Ordinal));
            var measured=steps.GetMethod("MeasureFinal");
            Assert.NotNull(measured);
            var root=Root();
            Directory.CreateDirectory(root);
            using var resources=new global::Seamless.Execution.ExecutionScope(new(){
                MemoryLimitBytes=64L<<20,TemporaryStorageLimitBytes=16L<<20,TemporaryDirectory=root
            });
            // Four canonical history stores each reserve just over 8 MiB even with a small log.
            using var store=global::Seamless.Execution.Store.Open(root,new(){MemoryBytes=48L<<20,DiskBytes=16L<<20},parentBudget:resources.Budget);
            using var left=CreateTable(1,key);
            using var right=CreateTable(2,key);
            using var empty=CreateTable(3,key);
            using var incompatible=CreateTable(4,static row=>row.Id);
            await using var owner=new global::Seamless.Transactions.TransactionCoordinator(null,null,null,new(){
                Concurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Optimistic,ParentBudget=resources.Budget,
                History=new(){MaxRetainedMemoryBytes=1<<20,MaxRetainedStorageBytes=8<<20,MaxMetadataBytes=256<<10,
                    MaintenanceReserveMemoryBytes=64<<10,MaintenanceReserveStorageBytes=64<<10,MaintenanceWaitTimeout=TimeSpan.FromSeconds(5)}
            });
            Seed(left,Enumerable.Range(1,65).Select(id=>(id,id%3==0?-1L:7L)));
            Seed(right,[(7,31L)]);
            Seed(empty,[]);
            Seed(incompatible,[(7,31L)]);
            await using var read=await owner.BeginReadOnlyAsync();
            var leftRows=left.For(read).Rows;
            var rightRows=right.For(read).Rows;
            Assert.True(rightRows.TryGetJoinIndex(key,out _));
            Assert.False(incompatible.For(read).Rows.TryGetJoinIndex(key,out _));
            Assert.Null(Record(rightRows,0,[]).JoinRouteChanges);
            var before=Record(rightRows,64,Expected(64));
            Assert.Equal(global::Seamless.Linq.JoinStageMeasurement.LookupRoute.PrimaryKey,Assert.Single(before.JoinRouteChanges!).Route);
            var switched=Record(rightRows,65,Expected(65));
            Assert.Collection(switched.JoinRouteChanges!,first=>{
                Assert.Equal((1,global::Seamless.Linq.JoinStageMeasurement.LookupRoute.PrimaryKey,0),(first.JoinNumber,first.Route,first.PointProbes));
            },second=>{
                Assert.Equal((1,global::Seamless.Linq.JoinStageMeasurement.LookupRoute.Hash,64),(second.JoinNumber,second.Route,second.PointProbes));
                Assert.InRange(second.Ticks,switched.JoinRouteChanges![0].Ticks,switched.DurationTicks);
            });
            Assert.Equal(global::Seamless.Linq.JoinStageMeasurement.LookupRoute.EmptyRight,
                Assert.Single(Record(empty.For(read).Rows,65,[]).JoinRouteChanges!).Route);
            var fallback=Assert.Single(Record(incompatible.For(read).Rows,65,Expected(65)).JoinRouteChanges!);
            Assert.Equal((global::Seamless.Linq.JoinStageMeasurement.LookupRoute.Hash,0),(fallback.Route,fallback.PointProbes));

            var archive=new Seamless.Management.Components.StageReplayArchive(1,QueryOptimizationStage.Final,Guid.NewGuid(),
                Expected(65).Length,Expected(65).Length,switched);
            var bytes=Json(archive);
            Assert.Equal(switched.JoinRouteChanges,Seamless.Management.Components.StageReplayArchive.Read(bytes).Replay.JoinRouteChanges);
            var invalid=switched.JoinRouteChanges!.ToArray();
            invalid[1]=invalid[1] with{Ticks=switched.DurationTicks+1};
            Assert.Throws<InvalidDataException>(()=>Seamless.Management.Components.StageReplayArchive.Read(
                Json(archive with{Replay=switched with{JoinRouteChanges=invalid}})));
            Assert.Throws<InvalidDataException>(()=>Seamless.Management.Components.StageReplayArchive.Read(
                Json(archive with{Stage=QueryOptimizationStage.Original})));
            File.WriteAllBytes(Path.Combine(root,"adaptive-join-replay.json"),bytes);

            QueryOptimizationReplay Record(global::Seamless.Transactions.Collections.TransactionRows<int,(int Id,long Balance)> inner,int limit,int[] expected){
                using var capture=new StageReplayCapture(scanPlans:[plan]);
                var started=System.Diagnostics.Stopwatch.GetTimestamp();
                object?[] arguments=[leftRows,inner,limit];
                var result=Assert.IsType<int[]>(CompiledFixtureCall.Invoke(measured,null,arguments));
                Assert.Equal(expected,result);
                foreach(var row in result){capture.Output(started);}
                var replay=capture.Complete(started,System.Diagnostics.Stopwatch.GetElapsedTime(started),result.Length,true);
                Assert.Equal(result,Assert.IsType<int[]>(CompiledFixtureCall.Invoke(steps.GetMethod("Final")!,null,arguments)));
                return replay;
            }
            int[] Expected(int count)=>Enumerable.Range(1,count).Where(id=>id%3!=0).ToArray();
            static byte[] Json(Seamless.Management.Components.StageReplayArchive value)=>
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value,ManagementJson.Options);
            global::Seamless.Transactions.Collections.VersionedTransactionalTable<int,(int Id,long Balance)> CreateTable(int id,Func<(int Id,long Balance),int> selector){
                var name="adaptive"+id;
                var data=TsavoriteStores.CreateTsavoriteHistory(store,name,
                    new(){IndexSize=128,PageSize=4096,SegmentSize=1<<16,LogMemorySize=1<<16},
                    global::Seamless.Transactions.Collections.VersionedTransactionalTable<int,(int,long)>.StorageIdentity(
                        name,global::Seamless.Transactions.Collections.VersionedRecordEncoding.Canonical));
                return new(0,id,name,data,resources,1024,selector);
            }
            void Seed(global::Seamless.Transactions.Collections.VersionedTransactionalTable<int,(int Id,long Balance)> table,IEnumerable<(int,long)> rows){
                owner.Register(table);
                using var snapshot=table.BeginUnpublishedSnapshot();
                foreach(var row in rows){Assert.True(snapshot.Add(row));}
                snapshot.Complete();
            }
        }finally{context.Unload();}
    }

    [Fact]
    public void GeneratedDatabaseRowsCountHasAMeasuredEntryAndCodeRange(){
        const string source="""
            using System.Linq;
            using Seamless.Database;
            public sealed class CountFixture{
                public static int Run(DatabaseRows<int,(int Id,long Balance)> rows)=>CountRows(rows);
                [global::Seamless.FLinq.LinqIntercept(true,EmitOptimizationStages=true)]
                private static int CountRows(DatabaseRows<int,(int Id,long Balance)> rows)=>rows.Count();
            }
            """;
        using var compiled=new RuntimeCompiler().Compile(new("",[new("CountFixture.cs",source)],[]));
        Assert.DoesNotContain(compiled.Result.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        var plan=Assert.Single(compiled.Result.Plans,item=>item.MethodKey.Contains("CountFixture.CountRows",StringComparison.Ordinal));
        var receiver=Assert.Single(plan.Nodes,node=>node.Properties.ContainsKey("GeneratedScanReceiverMarker"));
        var code=Assert.IsType<GeneratedExecutionCode>(plan.GeneratedCode);
        var range=Assert.Single(code.PlanRanges!,item=>item.NodeId==receiver.Id);
        Assert.Contains(".GetLongCount(",code.BodyText!.Substring(range.Start,range.Length));
        var context=new ManagedLoadContext();
        try{
            using var image=new MemoryStream(compiled.AssemblyBytes);
            var steps=Assert.Single(context.LoadFromStream(image).GetTypes(),type=>type.Name.EndsWith("_Steps",StringComparison.Ordinal));
            Assert.NotNull(steps.GetMethod("MeasureFinal"));
        }finally{context.Unload();}
    }

    [Fact]
    public void MeasuredEnumerableCountKeepsTheOrdinaryCountingAndDisposal(){
        const string source="""
            using System.Collections.Generic;
            using System.Linq;
            public sealed class EnumerableCountFixture{
                public static int Run(IEnumerable<int> values)=>CountValues(values);
                [global::Seamless.FLinq.LinqIntercept(true,EmitOptimizationStages=true)]
                private static int CountValues(IEnumerable<int> values)=>new Input(values).Rows.Count();
                public sealed class Input(IEnumerable<int> rows){
                    public IEnumerable<int> Rows=>rows;
                }
            }
            """;
        using var compiled=new RuntimeCompiler().Compile(new("",[new("EnumerableCountFixture.cs",source)],[]));
        Assert.DoesNotContain(compiled.Result.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        var plan=Assert.Single(compiled.Result.Plans,item=>item.MethodKey.Contains("EnumerableCountFixture.CountValues",StringComparison.Ordinal));
        Assert.Contains(plan.Nodes,node=>node.Label=="Count"&&node.Properties.ContainsKey("GeneratedCountInputMarker"));
        var context=new ManagedLoadContext();
        try{
            using var image=new MemoryStream(compiled.AssemblyBytes);
            var assembly=context.LoadFromStream(image);
            var ordinary=assembly.GetType("EnumerableCountFixture")!.GetMethod("Run")!.CreateDelegate<Func<IEnumerable<int>,int>>();
            var steps=Assert.Single(assembly.GetTypes(),type=>type.Name.EndsWith("_Steps",StringComparison.Ordinal));
            var measured=steps.GetMethod("MeasureFinal")!.CreateDelegate<Func<IEnumerable<int>,int>>();
            foreach(var run in new[]{ordinary,measured}){
                foreach(var length in new[]{0,3}){
                    var rows=new CountOnlyRows(length);
                    using var profiler=global::Seamless.Execution.QueryProfiler.Begin();
                    Assert.Equal(length,run(rows));
                    Assert.Equal(1,rows.Enumerations);
                    Assert.Equal(length+1,rows.Moves);
                    Assert.Equal(1,rows.Disposals);
                    var regions=profiler.Complete().Regions;
                    if(run==measured){
                        var region=Assert.Single(regions);
                        Assert.Equal(length,region.InputCount);
                        Assert.Equal(1,region.OutputCount);
                        Assert.True(region.Complete);
                    }
                }
                var collection=new CountOnlyCollection{1,2,3};
                using(var profiler=global::Seamless.Execution.QueryProfiler.Begin()){
                    Assert.Equal(3,run(collection));
                    Assert.Equal(1,collection.CountReads);
                    var regions=profiler.Complete().Regions;
                    if(run==measured){
                        var region=Assert.Single(regions);
                        Assert.Equal(0,region.InputCount);
                        Assert.Equal(1,region.OutputCount);
                        Assert.True(region.Complete);
                    }
                }
                var failure=new InvalidOperationException("MoveNext failed.");
                var failingRows=new CountOnlyRows(3,failure);
                using(var profiler=global::Seamless.Execution.QueryProfiler.Begin()){
                    Assert.Same(failure,Assert.Throws<InvalidOperationException>(()=>run(failingRows)));
                    Assert.Equal(2,failingRows.Moves);
                    Assert.Equal(1,failingRows.Disposals);
                    var regions=profiler.Complete().Regions;
                    if(run==measured){
                        var region=Assert.Single(regions);
                        Assert.Equal(1,region.InputCount);
                        Assert.Equal(0,region.OutputCount);
                        Assert.False(region.Complete);
                    }
                }
            }
        }finally{context.Unload();}
    }

    private sealed class CountOnlyRows(int length,Exception? failure=null):IEnumerable<int>{
        public int Enumerations,Moves,Disposals;
        public IEnumerator<int> GetEnumerator(){this.Enumerations++;return new Cursor(this,length,failure);}
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()=>this.GetEnumerator();
        private sealed class Cursor(CountOnlyRows owner,int length,Exception? failure):IEnumerator<int>{
            public int Current=>throw new InvalidOperationException("Counting must not read Current.");
            object System.Collections.IEnumerator.Current=>this.Current;
            public bool MoveNext(){
                owner.Moves++;
                if(owner.Moves==2&&failure is not null){throw failure;}
                return owner.Moves<=length;
            }
            public void Dispose()=>owner.Disposals++;
            public void Reset()=>throw new NotSupportedException();
        }
    }

    private sealed class CountOnlyCollection:List<int>,ICollection<int>{
        public int CountReads;
        int ICollection<int>.Count{get{this.CountReads++;return this.Count;}}
        IEnumerator<int> IEnumerable<int>.GetEnumerator()=>throw new InvalidOperationException("The known count must avoid enumeration.");
    }

    [Fact]
    public async Task PublishedViewAndEditorCompareTheSameJoinWithOuterPredicate(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var owner=LocalOwnerIdentity.Capture().Account();
        var definition=Designer.Empty("join-stages","JoinStages");
        definition=Designer.Apply(definition,new("Orders","",[new("Id","int",true),new("CustomerId","int",false),new("Amount","int",false)],[]));
        definition=Designer.Apply(definition,new("Customers","",[new("Id","int",true)],[]));
        const string join="q.Orders.Join(q.Customers,o=>o.CustomerId,c=>c.Id,(o,c)=>(Order:o,Customer:c)).Where(x=>x.Order.Amount>0)";
        definition=Designer.CreateStarterView(definition,"Matched","",type=>"return "+join+".Select(x=>new "+type+"(x.Order.Id));");
        definition=Designer.ApplyQuery(definition,new("OrderCount","",DatabaseQueryKind.ScalarFunction,[],[],"int","return q.Orders.Count();"));
        NativeWorkflow.Publish(service,owner,definition);
        await service.CommitRowsAsync(owner,new("JoinStages",1,Guid.NewGuid(),[
            new("Orders",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,CustomerId=100,Amount=9})),
            new("Orders",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=2,CustomerId=100,Amount=0})),
            new("Orders",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=3,CustomerId=300,Amount=1})),
            new("Orders",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=4,CustomerId=100,Amount=5})),
            new("Customers",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=100}))]));
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        var stages=Enum.GetValues<QueryOptimizationStage>();
        var count=await client.ExecuteAdHocQueryAsync(new("JoinStages",1,"q.Orders.Count()"){
            OptimizationStages=[QueryOptimizationStage.Final],IncludePlan=true,CaptureStageReplay=true
        });
        Assert.DoesNotContain(count.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        var countExecution=Assert.Single(count.OptimizationComparison!.Executions);
        Assert.Null(countExecution.ErrorType);
        Assert.Equal(4,countExecution.Result!.Value!.Value.GetInt32());
        var countPlan=Assert.Single(count.Plan!.Selection.Plans);
        var countEvidence=Root();
        Directory.CreateDirectory(countEvidence);
        File.WriteAllBytes(Path.Combine(countEvidence,"reader-count-plan.json"),System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(countPlan,ManagementJson.Options));
        var countReplay=Assert.IsType<QueryOptimizationReplay>(countExecution.Replay);
        var countRegion=Assert.Single(countReplay.OperatorRegions??[]);
        var countFlow=Assert.Single(countRegion.Flows,flow=>countRegion.Labels[flow.NodeId]=="Count");
        Assert.Equal(4,countRegion.Totals![countFlow.NodeId].Input);
        Assert.Equal(1,countRegion.Totals[countFlow.NodeId].Output);
        var incoming=Assert.Single(countFlow.Incoming!);
        Assert.Equal("Root",countRegion.Labels[incoming.SourceNodeId]);
        Assert.Equal(4,countRegion.Totals[countFlow.NodeId].Incoming![incoming.SourceNodeId]);
        Assert.True(countFlow.Complete);
        var countRange=Assert.Single(countPlan.GeneratedCode!.PlanRanges!,range=>range.NodeId==countFlow.NodeId);
        Assert.Contains(".MoveNext()",countPlan.GeneratedCode.BodyText!.Substring(countRange.Start,countRange.Length));
        var saved=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(count.OptimizationComparison));
        var savedBytes=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(saved,ManagementJson.Options);
        File.WriteAllBytes(Path.Combine(countEvidence,"reader-count-replay.json"),savedBytes);
        File.WriteAllText(Path.Combine(countEvidence,"reader-count-trace.json"),count.OptimizationComparison.Trace!.Value.GetRawText());
        var restored=Seamless.Management.Components.StageReplayArchive.Read(savedBytes);
        var restoredCount=Assert.Single(restored.Replay.OperatorRegions!);
        Assert.Equal(countRegion.Totals[countFlow.NodeId].Input,restoredCount.Totals![countFlow.NodeId].Input);
        Assert.Equal(countRegion.Totals[countFlow.NodeId].Output,restoredCount.Totals[countFlow.NodeId].Output);
        var namedCount=await client.ExecuteObjectAsync(new("JoinStages","OrderCount",[],ExpectedVersion:1){
            OptimizationStages=[QueryOptimizationStage.Final],CaptureStageReplay=true,IncludeOptimizationCode=true
        });
        var namedCountExecution=Assert.Single(namedCount.OptimizationComparison!.Executions);
        Assert.Null(namedCountExecution.ErrorType);
        Assert.Equal(4,namedCountExecution.Result!.Value!.Value.GetInt32());
        var namedCountRegion=Assert.Single(namedCountExecution.Replay!.OperatorRegions!);
        var namedCountFlow=Assert.Single(namedCountRegion.Flows,flow=>namedCountRegion.Labels[flow.NodeId]=="Count");
        Assert.Equal(4,namedCountRegion.Totals![namedCountFlow.NodeId].Input);
        Assert.Equal(1,namedCountRegion.Totals[namedCountFlow.NodeId].Output);
        var published=await client.ExecuteObjectAsync(new("JoinStages","Matched",[],ExpectedVersion:1){OptimizationStages=stages,CaptureStageReplay=true});
        Assert.Equal(stages,published.OptimizationComparison!.Executions.Select(execution=>execution.Stage));
        Assert.Null(published.OptimizationComparison.Trace);
        Assert.All(published.OptimizationComparison.Executions,execution=>{
            Assert.True(execution.UnavailableReason is null,execution.Stage+": "+execution.UnavailableReason);
            Assert.Null(execution.ErrorType);
            Assert.Equal(new[]{1,4},execution.Result!.Rows.Select(row=>row.GetProperty("id").GetInt32()).Order());
            Assert.Equal(2,execution.ObservedOutputCount);
        });
        var limited=await client.ExecuteObjectAsync(new("JoinStages","Matched",[],Limit:1,ExpectedVersion:1){OptimizationStages=stages,IncludeOptimizationCode=true});
        Assert.All(limited.OptimizationComparison!.Executions,execution=>{
            Assert.Single(execution.Result!.Rows);
            Assert.True(execution.Result.HasMore);
            Assert.Equal(2,execution.ObservedOutputCount);
            Assert.Null(execution.Replay);
        });
        var editor=await client.ExecuteAdHocQueryAsync(new("JoinStages",1,join+".Select(x=>x.Order.Id).ToArray()"){
            OptimizationStages=stages,IncludePlan=true,CaptureStageReplay=true
        });
        Assert.DoesNotContain(editor.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        var comparison=Assert.IsType<QueryOptimizationComparison>(editor.OptimizationComparison);
        Assert.Equal(stages,comparison.Executions.Select(execution=>execution.Stage));
        Assert.All(comparison.Executions,execution=>{
            Assert.True(execution.UnavailableReason is null,execution.Stage+": "+execution.UnavailableReason);
            Assert.Null(execution.ErrorType);
            Assert.Equal(new[]{1,4},execution.Result!.Rows.Select(row=>row.GetInt32()).Order());
            Assert.Equal(2,execution.ObservedOutputCount);
            var replay=Assert.IsType<QueryOptimizationReplay>(execution.Replay);
            Assert.True(replay.OutputComplete);
            Assert.Equal(2,replay.OutputTicks.Length);
            Assert.All(replay.OutputTicks,tick=>Assert.InRange(tick,0,replay.DurationTicks));
        });
        Assert.Contains("Optimize.PredicatePushdown",comparison.Trace?.GetRawText());
        Assert.All(comparison.Executions,execution=>Assert.Null(execution.Replay!.JoinSamples));
        var ports=new[]{
            global::Seamless.Linq.JoinStageMeasurement.PortKind.Left,global::Seamless.Linq.JoinStageMeasurement.PortKind.Right,
            global::Seamless.Linq.JoinStageMeasurement.PortKind.Output,global::Seamless.Linq.JoinStageMeasurement.PortKind.Output
        };
        for(var index=0;index<stages.Length;index++){
            var stage=stages[index];
            var replay=comparison.Executions[index].Replay!;
            var target=new QueryStageJoinSampleRequest(stage,replay.JoinSampleSourceKey!,1,Assert.Single(replay.JoinSampleSites!)!,ports[index]);
            var sampled=await client.ExecuteAdHocQueryAsync(new("JoinStages",1,join+".Select(x=>x.Order.Id).ToArray()"){
                OptimizationStages=[stage],IncludePlan=true,CaptureStageReplay=true,JoinSample=target
            });
            var execution=Assert.Single(sampled.OptimizationComparison!.Executions);
            var recorded=Assert.IsType<QueryStageJoinSamples>(execution.Replay!.JoinSamples);
            Assert.Equal(target.Port,recorded.Port);
            Assert.Equal(1,recorded.JoinNumber);
            var ids=recorded.Values.Select(item=>{
                using var document=System.Text.Json.JsonDocument.Parse(item.Json!);
                var value=document.RootElement;
                if(index<2){return value.GetProperty("id").GetInt32();}
                // 最終生成では Join の結果セレクターに後続の投影が入る場合がある。
                return value.ValueKind==System.Text.Json.JsonValueKind.Number?value.GetInt32():value.GetProperty("Item1").GetProperty("id").GetInt32();
            });
            var values=ids.ToArray();
            if(index==0){
                Assert.Equal(3,values.Distinct().Count());
                Assert.All(values,id=>Assert.InRange(id,1,4));
            }else{Assert.Equal(index==1?new[]{100}:new[]{1,4},values.Order());}
            var archive=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(sampled.OptimizationComparison));
            var bytes=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archive,ManagementJson.Options);
            Assert.Equal(recorded.Values,Seamless.Management.Components.StageReplayArchive.Read(bytes).Replay.JoinSamples!.Values);
            var invalid=archive with{Replay=archive.Replay with{JoinSamples=recorded with{JoinNumber=2}}};
            Assert.Throws<InvalidDataException>(()=>Seamless.Management.Components.StageReplayArchive.Read(
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(invalid,ManagementJson.Options)));
        }
        var namedRequest=new ObjectExecutionRequest("JoinStages","Matched",[],ExpectedVersion:1){
            OptimizationStages=[QueryOptimizationStage.Original],IncludeOptimizationCode=true,CaptureStageReplay=true
        };
        var namedReplay=Assert.Single((await client.ExecuteObjectAsync(namedRequest)).OptimizationComparison!.Executions).Replay!;
        var namedTarget=new QueryStageJoinSampleRequest(QueryOptimizationStage.Original,namedReplay.JoinSampleSourceKey!,
            1,Assert.Single(namedReplay.JoinSampleSites!)!,ports[0]);
        var namedSampled=await client.ExecuteObjectAsync(namedRequest with{JoinSample=namedTarget});
        var namedRecorded=Assert.Single(namedSampled.OptimizationComparison!.Executions).Replay!.JoinSamples;
        Assert.Equal(3,Assert.IsType<QueryStageJoinSamples>(namedRecorded).Values.Length);
        var otherSource=await client.ExecuteObjectAsync(namedRequest with{JoinSample=namedTarget with{SourceKey=new string('0',64)}});
        Assert.Null(Assert.Single(otherSource.OptimizationComparison!.Executions).Replay!.JoinSamples);
        var differentSite=await client.ExecuteObjectAsync(namedRequest with{JoinSample=namedTarget with{Site="expression:unknown"}});
        Assert.Null(Assert.Single(differentSite.OptimizationComparison!.Executions).Replay!.JoinSamples);
        var rejected=await Assert.ThrowsAsync<ManagementException>(()=>client.ExecuteObjectAsync(namedRequest with{
            CaptureStageReplay=false,JoinSample=namedTarget
        }));
        Assert.Equal("InvalidRequest",rejected.Code);
        var namedMeasured=(await client.ExecuteObjectAsync(namedRequest with{OptimizationStages=stages})).OptimizationComparison!;
        var limitedMeasured=(await client.ExecuteObjectAsync(namedRequest with{
            OptimizationStages=[QueryOptimizationStage.Final],Limit=1
        })).OptimizationComparison!;
        var partialFinal=Assert.Single(limitedMeasured.Executions);
        Assert.True(partialFinal.Result!.HasMore);
        Assert.False(Assert.Single(partialFinal.Replay!.WhereRegions!).Complete);
        Assert.Null(published.OptimizationComparison.Executions[^1].Replay!.WhereRegions);
        for(var index=0;index<stages.Length;index++){
            var stage=stages[index];
            var editorRegion=CheckWhere(comparison.Executions[index],index,"editor");
            var namedRegion=CheckWhere(namedMeasured.Executions[index],index,"view");
            if(stage==QueryOptimizationStage.Final){Assert.Equal(namedRegion.PlanKey,namedMeasured.FinalPlanKey);}
            if(stage==QueryOptimizationStage.AfterLogicalOptimization){continue;}
            var editorPort=Selected(stage,editorRegion);
            var namedPort=Selected(stage,namedRegion);
            var editorObserved=await client.ExecuteAdHocQueryAsync(new("JoinStages",1,join+".Select(x=>x.Order.Id).ToArray()"){
                OptimizationStages=[stage],IncludePlan=true,CaptureStageReplay=true,WhereSample=editorPort
            });
            CheckRejectedOrder(editorObserved.OptimizationComparison!,stage);
            var namedObserved=await client.ExecuteObjectAsync(namedRequest with{OptimizationStages=[stage],WhereSample=namedPort});
            CheckRejectedOrder(namedObserved.OptimizationComparison!,stage);
        }

        static QueryStageWhereRegion CheckWhere(QueryOptimizationExecution execution,int index,string source){
            var replay=execution.Replay!;
            var regions=replay.WhereRegions??[];
            Assert.True(regions.Length==1,$"{source} {execution.Stage}: Where regions {regions.Length}");
            var region=Assert.Single(regions);
            Assert.True(region.Complete);
            var count=Assert.Single(region.Counts);
            Assert.Equal(index==0?(3L,2L):(4L,3L),(count.InputCount,count.OutputCount));
            Assert.Equal(index==0?new QueryStageJoinCounts(4,1,3,true):new QueryStageJoinCounts(3,1,2,true),Assert.Single(replay.Joins!));
            Assert.Null(replay.WhereSamples);
            return region;
        }
        static QueryStageWhereSampleRequest Selected(QueryOptimizationStage stage,QueryStageWhereRegion region)=>
            new(stage,region.PlanKey,region.InstanceId,Assert.Single(region.Counts).NodeId,global::Seamless.Execution.QueryProfileWherePort.Rejected);
        static void CheckRejectedOrder(QueryOptimizationComparison comparison,QueryOptimizationStage stage){
            var execution=Assert.Single(comparison.Executions);
            var replay=execution.Replay!;
            var samples=Assert.IsType<QueryStageWhereSamples>(replay.WhereSamples);
            using var document=System.Text.Json.JsonDocument.Parse(Assert.Single(samples.Values).Json!);
            var order=stage==QueryOptimizationStage.Original?document.RootElement.GetProperty("Item1"):document.RootElement;
            Assert.Equal(2,order.GetProperty("id").GetInt32());
            Assert.Equal(0,order.GetProperty("amount").GetInt32());
            Assert.Null(replay.JoinSamples);
            var archive=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(comparison));
            var bytes=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archive,ManagementJson.Options);
            Assert.Equal(samples.Values,Seamless.Management.Components.StageReplayArchive.Read(bytes).Replay.WhereSamples!.Values);
        }
        var pushed=OptimizationTraceReader.Read(comparison.Trace!.Value,includeCode:true).Events
            .First(change=>change.RuleId=="Optimize.PredicatePushdown"&&change.GraphChange is not null);
        Assert.Contains(pushed.GraphChange!.Value.GetProperty("Links").EnumerateArray(),link=>link.GetProperty("Kind").GetString()=="Moved");
        var joinFlowEvidence=Root();
        Directory.CreateDirectory(joinFlowEvidence);
        File.WriteAllText(Path.Combine(joinFlowEvidence,"join-flow-trace.json"),comparison.Trace.Value.GetRawText());
        foreach(var measured in new[]{comparison,namedMeasured}){
            var named=ReferenceEquals(measured,namedMeasured);
            if(named){File.WriteAllText(Path.Combine(joinFlowEvidence,"named-join-flow-trace.json"),measured.Trace!.Value.GetRawText());}
            foreach(var archived in Seamless.Management.Components.StageReplayArchive.FromComparison(measured).Where(item=>item.Stage!=QueryOptimizationStage.Final)){
                var bytes=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archived,ManagementJson.Options);
                File.WriteAllBytes(Path.Combine(joinFlowEvidence,(named?"named-":"")+archived.Stage+"-join-flow.json"),bytes);
                var beforePushdown=archived.Stage==QueryOptimizationStage.Original;
                var stageGraph=Seamless.Management.Components.OptimizationStageGraphView.Read(measured.Trace!.Value,archived.Stage);
                var joinNode=Assert.Single(stageGraph.Nodes,node=>node.Label=="Join");
                var whereNode=Assert.Single(stageGraph.Nodes,node=>node.Label=="Where");
                var region=Assert.Single(archived.Replay.OperatorRegions!);
                var observedJoin=Assert.Single(region.Flows,flow=>flow.NodeId==joinNode.Id);
                Assert.Equal(beforePushdown?3:2,observedJoin.OutputTicks.Length);
                Assert.Equal(2,observedJoin.Incoming!.Length);
                Assert.Equal(beforePushdown?4:3,region.Totals![joinNode.Id].Incoming![joinNode.Inputs[0]]);
                Assert.Equal(1,region.Totals[joinNode.Id].Incoming![joinNode.Inputs[1]]);
                var observedWhere=Assert.Single(region.Flows,flow=>flow.NodeId==whereNode.Id);
                if(!beforePushdown){Assert.Equal(whereNode.Id,joinNode.Inputs[0]);}
                else if(named){
                    var distinct=Assert.Single(stageGraph.Nodes,node=>node.Id==Assert.Single(whereNode.Inputs));
                    Assert.Equal("Distinct",distinct.Label);
                    Assert.Equal(joinNode.Id,Assert.Single(distinct.Inputs));
                    Assert.Empty(observedWhere.Incoming??[]);
                }else{Assert.Equal(joinNode.Id,Assert.Single(observedWhere.Incoming!).SourceNodeId);}
                var restoredFlowArchive=Seamless.Management.Components.StageReplayArchive.Read(bytes);
                var restoredRegion=Assert.Single(restoredFlowArchive.Replay.OperatorRegions!);
                var restoredJoin=Assert.Single(restoredRegion.Flows,flow=>flow.NodeId==joinNode.Id);
                Assert.Equal(observedJoin.Incoming.Select(edge=>edge.SourceNodeId),restoredJoin.Incoming!.Select(edge=>edge.SourceNodeId));
                var roles=ManagementJson.Element(restoredRegion).GetProperty("joinInputRoles").GetProperty(joinNode.Id);
                Assert.Equal("outer",roles.GetProperty(joinNode.Inputs[0]).GetString());
                Assert.Equal("inner",roles.GetProperty(joinNode.Inputs[1]).GetString());
            }
        }
        foreach(var stage in stages){
            var graph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,stage);
            Assert.NotEmpty(graph.Nodes);
            var viewGraph=Seamless.Management.Components.OptimizationStageGraphView.Read(limited.OptimizationComparison.Trace!.Value,stage);
            Assert.NotEmpty(viewGraph.Nodes);
            if(stage!=QueryOptimizationStage.Final){
                var joinNode=Assert.Single(graph.Nodes,node=>node.Label=="Join");
                Assert.Equal(2,joinNode.Inputs.Length);
                Assert.Equal("Join",graph.Code!.Substring(joinNode.Start!.Value,joinNode.Length!.Value));
                var where=Assert.Single(graph.Nodes,node=>node.Label=="Where");
                Assert.Contains(stage==QueryOptimizationStage.Original?joinNode.Id:where.Id,
                    stage==QueryOptimizationStage.Original?where.Inputs:joinNode.Inputs);
            }else{
                foreach(var finalGraph in new[]{graph,viewGraph}){
                    var where=Assert.Single(finalGraph.Nodes,node=>node.Label=="Where");
                    Assert.True(where.Start.HasValue&&where.Length>0,finalGraph.Code);
                    Assert.Contains("Amount",finalGraph.Code!.Substring(where.Start!.Value,where.Length!.Value));
                }
            }
        }
        foreach(var measured in new[]{published.OptimizationComparison,comparison}){
            Assert.Equal(new QueryStageJoinCounts(4,1,3,true),Assert.Single(measured.Executions[0].Replay!.Joins!));
            Assert.Equal(new QueryStageJoinCounts(3,1,2,true),Assert.Single(measured.Executions[1].Replay!.Joins!));
            Assert.Equal(new QueryStageJoinCounts(3,1,2,true),Assert.Single(measured.Executions[2].Replay!.Joins!));
            Assert.Equal(new QueryStageJoinCounts(3,1,2,true),Assert.Single(measured.Executions[3].Replay!.Joins??[]));
            var executed=measured.Executions[0];
            var archive=new Seamless.Management.Components.StageReplayArchive(1,executed.Stage,executed.ExecutionId!.Value,2,2,executed.Replay!);
            var bytes=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archive,ManagementJson.Options);
            Assert.Equal(executed.Replay!.Joins,Seamless.Management.Components.StageReplayArchive.Read(bytes).Replay.Joins);
        }
        using var provider=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var evidence=await renderer.Dispatcher.InvokeAsync(async ()=>{
            var parameters=ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"比較",comparison},{"追跡",OptimizationTraceReader.Read(comparison.Trace!.Value,includeCode:true)}
            });
            var component=await renderer.RenderComponentAsync<Seamless.Management.Components.最適化記録の概要>(parameters);
            return System.Net.WebUtility.HtmlDecode(component.ToHtmlString());
        });
        Assert.Contains("処理の変更",evidence);
        Assert.Contains("段階別の生成 C# の記録あり",evidence);
        Assert.Contains("結果 4 件・例外 0 件・未実行 0 件",evidence);
        Assert.DoesNotContain("共有台帳は未接続",evidence);
        Assert.DoesNotContain("個別の効果を照合する対照測定は未接続",evidence);
    }

    [Fact]
    public async Task PublishedSetProjectionKeepsTheLimitAndUniquenessAcrossStages(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var owner=LocalOwnerIdentity.Capture().Account();
        const string database="LimitedProjectionDb";
        const string id="limited-projection";
        const string projection="global::Seamless.Database.SqlServer.Functions.SqlProjection.ProjectRows";
        var definition=Designer.Empty(id,database);
        definition=Designer.Apply(definition,new("Items","Sales",[new("Id","int",true),new("Value","int",false)],[]));
        definition=Designer.CreateStarterView(definition,"LimitedView","Sales",
            type=>$"return {projection}(q.Items.Where(row=>row.Value>5).Where(row=>row.Value<20).Select(row=>row.Value).Take(2),value=>new {type}(value));");
        definition=Designer.ApplyQuery(definition,new("LimitedRows","Sales",DatabaseQueryKind.TableFunction,[new("Id","int",false)],
            [new("limit","int")],"ISet<LimitedRowsRow>",
            $"return {projection}(q.Items.Where(row=>row.Value>5).Where(row=>row.Value<20).Select(row=>row.Value).Take(limit),value=>new LimitedRowsRow(value));"));
        const string enumerableRows="global::System.Linq.Enumerable.Where(q.Items,row=>row.Value>5).Select(row=>row.Value)";
        definition=Designer.CreateStarterView(definition,"EnumerableLimitedView","Sales",
            type=>$"return {projection}({enumerableRows}.Take(2),value=>new {type}(value));");
        definition=Designer.ApplyQuery(definition,new("EnumerableLimitedRows","Sales",DatabaseQueryKind.TableFunction,[new("Id","int",false)],
            [new("limit","int")],"ISet<EnumerableLimitedRowsRow>",
            $"return {projection}({enumerableRows}.Take(limit),value=>new EnumerableLimitedRowsRow(value));"));
        NativeWorkflow.Publish(service,owner,definition);
        await service.CommitRowsAsync(owner,new(database,1,Guid.NewGuid(),[
            new("Sales.Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,Value=9})),
            new("Sales.Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=2,Value=3})),
            new("Sales.Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=3,Value=9})),
            new("Sales.Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=4,Value=9}))]));
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        var stages=Enum.GetValues<QueryOptimizationStage>();
        const QueryOptimizationStage pipelineStage=QueryOptimizationStage.AfterPipelineOptimization;
        var viewRequest=new ObjectExecutionRequest(database,"Sales.LimitedView",[],ExpectedVersion:1){
            OptimizationStages=stages,IncludeOptimizationCode=true,CaptureStageReplay=true
        };
        var view=await client.ExecuteObjectAsync(viewRequest);
        var viewSample=Check(view.OptimizationComparison,"count: 2",3,[9]);
        CheckSample((await client.ExecuteObjectAsync(viewRequest with{
            OptimizationStages=[pipelineStage],OperatorSample=viewSample
        })).OptimizationComparison);
        await CheckFunction(2,[9]);
        await CheckFunction(0,[]);
        await CheckEarlierSamples(async (requested,sample)=>(await client.ExecuteObjectAsync(viewRequest with{
            ObjectId="Sales.EnumerableLimitedView",OptimizationStages=requested,OperatorSample=sample
        })).OptimizationComparison);
        await CheckEarlierSamples(async (requested,sample)=>(await client.ExecuteFunctionAsync(new(
            new(FunctionOrigin.DatabaseMember,"db:"+id,id,"Sales.EnumerableLimitedRows"),[ManagementJson.Element(2)],ExpectedVersion:1){
            OptimizationStages=requested,IncludeOptimizationCode=true,CaptureStageReplay=true,OperatorSample=sample
        })).OptimizationComparison);

        static async Task CheckEarlierSamples(Func<QueryOptimizationStage[],QueryStageOperatorSampleRequest?,Task<QueryOptimizationComparison?>> run){
            QueryOptimizationStage[] earlier=[QueryOptimizationStage.Original,QueryOptimizationStage.AfterLogicalOptimization];
            var comparison=Assert.IsType<QueryOptimizationComparison>(await run(earlier,null));
            Assert.Equal(earlier,comparison.Executions.Select(execution=>execution.Stage));
            foreach(var execution in comparison.Executions){
                Assert.Null(execution.UnavailableReason);
                Assert.Null(execution.ErrorType);
                var graph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,execution.Stage);
                var select=Assert.Single(graph.Nodes,node=>node.Label=="Select");
                var region=Assert.Single(Assert.IsType<QueryStageOperatorRegion[]>(execution.Replay!.OperatorRegions));
                Assert.Equal(select.Id,Assert.Single(Assert.IsType<string[]>(region.SampleableNodes)));
                var flow=Assert.Single(region.Flows,item=>item.NodeId==select.Id);
                Assert.Equal(2,flow.OutputTicks.Length);
                var sample=new QueryStageOperatorSampleRequest(execution.Stage,flow.PlanKey,region.InstanceId,select.Id,Output:true);
                var captured=Assert.Single(Assert.IsType<QueryOptimizationComparison>(await run([execution.Stage],sample)).Executions);
                Assert.Equal(9,Assert.Single(captured.Result!.Rows).GetProperty("id").GetInt32());
                var values=Assert.IsType<QueryStageOperatorSamples>(captured.Replay!.OperatorSamples);
                Assert.Equal(new[]{"9","9"},values.Values.Select(value=>value.Json));
            }
        }

        async Task CheckFunction(int limit,int[] values){
            var request=new FunctionExecutionRequest(new(FunctionOrigin.DatabaseMember,"db:"+id,id,"Sales.LimitedRows"),
                [ManagementJson.Element(limit)],ExpectedVersion:1){OptimizationStages=stages,IncludeOptimizationCode=true,CaptureStageReplay=true};
            var result=await client.ExecuteFunctionAsync(request);
            var sample=Check(result.OptimizationComparison,"count: arg0",limit==0?0:3,values);
            if(sample is not null){
                CheckSample((await client.ExecuteFunctionAsync(request with{
                    OptimizationStages=[pipelineStage],OperatorSample=sample
                })).OptimizationComparison);
            }
        }

        QueryStageOperatorSampleRequest? Check(QueryOptimizationComparison? result,string countArgument,int selectedRows,int[] expected){
            var comparison=Assert.IsType<QueryOptimizationComparison>(result);
            Assert.Equal(stages,comparison.Executions.Select(stage=>stage.Stage));
            Assert.All(comparison.Executions,stage=>{
                Assert.True(stage.UnavailableReason is null,$"{stage.Stage}: {stage.UnavailableReason}");
                Assert.Null(stage.ErrorType);
                Assert.Equal(expected,stage.Result!.Rows.Select(row=>row.GetProperty("id").GetInt32()));
            });
            var graph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,
                QueryOptimizationStage.AfterPipelineOptimization);
            Assert.True(graph.Complete,graph.Code);
            Assert.Equal(new[]{"入力","Where","Select","Distinct","Take","ProjectRows"},graph.Nodes.Select(node=>node.Label));
            Assert.Contains(countArgument,graph.Code);
            var filter=Assert.Single(graph.Nodes,node=>node.Label=="Where");
            var select=Assert.Single(graph.Nodes,node=>node.Label=="Select");
            var distinct=Assert.Single(graph.Nodes,node=>node.Label=="Distinct");
            var take=Assert.Single(graph.Nodes,node=>node.Label=="Take");
            var set=Assert.Single(graph.Nodes,node=>node.Label=="ProjectRows");
            Assert.Equal(filter.Id,Assert.Single(select.Inputs));
            Assert.Equal(select.Id,Assert.Single(distinct.Inputs));
            Assert.Equal(distinct.Id,Assert.Single(take.Inputs));
            Assert.Equal(take.Id,Assert.Single(set.Inputs));
            foreach(var node in new[]{filter,select,distinct,take,set}){
                Assert.StartsWith(node.Label,graph.Code!.Substring(node.Start!.Value,node.Length!.Value),StringComparison.Ordinal);
            }
            var pipeline=comparison.Executions.Single(execution=>execution.Stage==pipelineStage);
            var region=Assert.Single(pipeline.Replay!.WhereRegions!);
            var decision=Assert.Single(region.Counts);
            Assert.Equal(filter.Id,decision.NodeId);
            Assert.Equal(selectedRows,decision.OutputCount);
            Assert.Null(pipeline.Replay.OperatorSamples);
            if(selectedRows==0){
                Assert.Equal(0,decision.InputCount);
                Assert.Null(pipeline.Replay.OperatorRegions);
                return null;
            }
            var measured=Assert.Single(pipeline.Replay.OperatorRegions!);
            var flow=Assert.Single(measured.Flows,item=>item.NodeId==select.Id);
            Assert.Equal(select.Id,Assert.Single(measured.SampleableNodes!));
            Assert.Equal(selectedRows,flow.OutputTicks.Length);
            Assert.Equal(filter.Id,Assert.Single(flow.Incoming!).SourceNodeId);
            return new(pipelineStage,flow.PlanKey,measured.InstanceId,select.Id,Output:true);
        }

        static void CheckSample(QueryOptimizationComparison? result){
            var comparison=Assert.IsType<QueryOptimizationComparison>(result);
            var execution=Assert.Single(comparison.Executions);
            Assert.Equal(QueryOptimizationStage.AfterPipelineOptimization,execution.Stage);
            Assert.Equal(9,Assert.Single(execution.Result!.Rows).GetProperty("id").GetInt32());
            var sample=Assert.IsType<QueryStageOperatorSamples>(execution.Replay!.OperatorSamples);
            Assert.Equal(new[]{"9","9","9"},sample.Values.Select(value=>value.Json));
            var archive=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(comparison));
            var restored=Seamless.Management.Components.StageReplayArchive.Read(
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archive,ManagementJson.Options));
            Assert.Equal(sample.Values,restored.Replay.OperatorSamples!.Values);
        }
    }

    [Fact]
    public async Task PublishedViewsAndFunctionsCompareOnTheNamedExecutionRoute(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var owner=LocalOwnerIdentity.Capture().Account();
        var definition=Designer.Empty("comparison","ComparisonDb");
        definition=Designer.Apply(definition,new("Items","Sales",[new("Id","int",true),new("Value","int",false)],[]));
        definition=Designer.CreateStarterView(definition,"Active","Sales",
            type=>"return q.Items.Where(row=>row.Value>5).Where(row=>row.Value<100).Select(row=>new "+type+"(row.Id));");
        definition=Designer.ApplyQuery(definition,new("Find","Sales",DatabaseQueryKind.TableFunction,[new("Id","int",false)],[new("minimum","int")],"ISet<FindRow>","return q.Items.Where(row=>row.Value>=minimum).Select(row=>new FindRow(row.Id));"));
        definition=Designer.ApplyQuery(definition,new("Total","Sales",DatabaseQueryKind.ScalarFunction,[],[new("minimum","int")],"int","return q.Items.Where(row=>row.Value>=minimum).Sum(row=>row.Value);"));
        definition=Designer.ApplyQuery(definition,new("LimitedTotal","Sales",DatabaseQueryKind.ScalarFunction,[],
            [new("limit","int")],"int","return q.Items.Where(row=>row.Value>5).Take(limit).Sum(row=>row.Value);"));
        NativeWorkflow.Publish(service,owner,definition);
        await service.CommitRowsAsync(owner,new("ComparisonDb",1,Guid.NewGuid(),[
            new("Sales.Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,Value=9})),
            new("Sales.Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=2,Value=3}))]));
        var executor=new UserAccount("executor","",[new("ComparisonDb",ManagementPermission.View|ManagementPermission.ReadRows|ManagementPermission.Execute)]);
        var permitted=new ObjectExecutionRequest("ComparisonDb","Sales.Active",[],ExpectedVersion:1){
            OptimizationStages=[QueryOptimizationStage.Original]
        };
        var permittedResult=Assert.IsType<QueryOptimizationComparison>((await service.ExecuteObjectAsync(executor,permitted)).OptimizationComparison);
        Assert.Single(Assert.Single(permittedResult.Executions).Result!.Rows);
        Assert.Null(permittedResult.Trace);
        var denied=await Assert.ThrowsAsync<ManagementException>(()=>service.ExecuteObjectAsync(executor,permitted with{IncludeOptimizationCode=true}));
        Assert.Equal("Permission",denied.Code);
        var traceDenied=Assert.Throws<ManagementException>(()=>service.QueryPlans(executor,new("comparison","Sales.Active",1){IncludeOptimizationTrace=true}));
        Assert.Equal("Permission",traceDenied.Code);
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        foreach(var name in new[]{"Active","Find","Total"}){
            var request=new ObjectExecutionRequest("ComparisonDb","Sales."+name,
                name=="Active"?[]:[ManagementJson.Element(5)],ExpectedVersion:1);
            var offline=await client.QueryPlansAsync(new("comparison",request.ObjectId,1){IncludeOptimizationTrace=true});
            Assert.Equal(request.ObjectId,offline.Selection.ObjectId);
            Assert.NotNull(offline.OptimizationTrace);
            var normal=await client.ExecuteObjectAsync(request);
            if(name=="Total"){Assert.Equal(9,normal.Value!.Value.GetInt32());}
            else{Assert.Equal(1,Assert.Single(normal.Rows).GetProperty("id").GetInt32());}
            var stages=Enum.GetValues<QueryOptimizationStage>();
            var response=name=="Active"
                ?await client.ExecuteObjectAsync(request with{OptimizationStages=stages,CaptureStageReplay=true,IncludeOptimizationCode=true})
                :await client.ExecuteFunctionAsync(new(new(FunctionOrigin.DatabaseMember,"db:comparison","comparison",request.ObjectId),
                    request.Arguments,ExpectedVersion:1){OptimizationStages=stages,CaptureStageReplay=true,IncludeOptimizationCode=true});
            var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
            Assert.Equal(comparison.ArtifactHash,offline.ArtifactHash);
            Assert.Equal(comparison.Trace!.Value.GetRawText(),offline.OptimizationTrace!.Value.GetRawText());
            Assert.False(string.IsNullOrEmpty(comparison.ArtifactHash));
            Assert.Equal(4,comparison.Executions.Length);
            Assert.Equal(stages,comparison.Executions.Select(execution=>execution.Stage));
            var code=comparison.Trace!.Value.GetProperty("Stages");
            Assert.All(comparison.Executions,execution=>{
                Assert.Null(execution.ErrorType);
                Assert.True(execution.UnavailableReason is null,execution.Stage+": "+execution.UnavailableReason);
                var result=Assert.IsType<ObjectExecutionResult>(execution.Result);
                Assert.Equal(normal.IsSequence,result.IsSequence);
                Assert.Equal(normal.Value?.GetRawText(),result.Value?.GetRawText());
                Assert.Equal(normal.Rows.Select(row=>row.GetRawText()),result.Rows.Select(row=>row.GetRawText()));
                Assert.Single(Assert.IsType<QueryOptimizationReplay>(execution.Replay).OutputTicks);
                Assert.False(string.IsNullOrWhiteSpace(code.GetProperty(execution.Stage.ToString()).GetString()));
            });
            foreach(var execution in comparison.Executions.Take(3)){
                var regions=execution.Replay!.WhereRegions??[];
                Assert.True(regions.Length==1,$"{name} / {execution.Stage}: {code.GetProperty(execution.Stage.ToString()).GetString()}");
                var region=Assert.Single(regions);
                var filter=Assert.Single(region.Counts,count=>count.InputCount==2);
                Assert.Equal(1,filter.OutputCount);
                Assert.True(region.Complete);
                if(execution.Stage!=QueryOptimizationStage.AfterPipelineOptimization){continue;}
                var target=new QueryStageWhereSampleRequest(execution.Stage,region.PlanKey,region.InstanceId,filter.NodeId,global::Seamless.Execution.QueryProfileWherePort.Rejected);
                var sampled=name=="Active"
                    ?await client.ExecuteObjectAsync(request with{OptimizationStages=[execution.Stage],CaptureStageReplay=true,IncludeOptimizationCode=true,WhereSample=target})
                    :await client.ExecuteFunctionAsync(new(new(FunctionOrigin.DatabaseMember,"db:comparison","comparison",request.ObjectId),
                        request.Arguments,ExpectedVersion:1){OptimizationStages=[execution.Stage],CaptureStageReplay=true,IncludeOptimizationCode=true,WhereSample=target});
                var replay=Assert.Single(sampled.OptimizationComparison!.Executions).Replay!;
                var recorded=Assert.IsType<QueryStageWhereSamples>(replay.WhereSamples);
                using var rejected=System.Text.Json.JsonDocument.Parse(Assert.Single(recorded.Values).Json!);
                Assert.Equal(2,rejected.RootElement.GetProperty("id").GetInt32());
            }
            if(name!="Active"){
                Assert.Contains("arg0",code.GetProperty(nameof(QueryOptimizationStage.AfterLogicalOptimization)).GetString());
                Assert.Contains("arg0",code.GetProperty(nameof(QueryOptimizationStage.AfterPipelineOptimization)).GetString());
            }
            if(name=="Total"){
                var region=Assert.Single(comparison.Executions[^1].Replay!.WhereRegions??[]);
                Assert.Equal(region.PlanKey,ManagementJson.Element(comparison).GetProperty("finalPlanKey").GetString());
                var count=Assert.Single(region.Counts);
                Assert.Equal(2,count.InputCount);
                Assert.Equal(1,count.OutputCount);
                Assert.Contains(Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,QueryOptimizationStage.Final).Nodes,
                    node=>node.Id==count.NodeId&&node.Start is not null);
                var withSamples=await client.ExecuteFunctionAsync(new(new(FunctionOrigin.DatabaseMember,"db:comparison","comparison",request.ObjectId),
                    request.Arguments,ExpectedVersion:1){OptimizationStages=[QueryOptimizationStage.Final],CaptureStageReplay=true,IncludeOptimizationCode=true,
                    WhereSample=new(QueryOptimizationStage.Final,region.PlanKey,region.InstanceId,count.NodeId,global::Seamless.Execution.QueryProfileWherePort.Rejected)});
                var sample=Assert.IsType<QueryStageWhereSamples>(Assert.Single(withSamples.OptimizationComparison!.Executions).Replay!.WhereSamples);
                using var row=System.Text.Json.JsonDocument.Parse(Assert.Single(sample.Values).Json!);
                Assert.Equal(2,row.RootElement.GetProperty("id").GetInt32());
                Assert.Equal(3,row.RootElement.GetProperty("value").GetInt32());
            }
        }
        var limitedStages=Enum.GetValues<QueryOptimizationStage>();
        var limitedResult=await client.ExecuteFunctionAsync(new(new(FunctionOrigin.DatabaseMember,"db:comparison","comparison","Sales.LimitedTotal"),
            [ManagementJson.Element(1)],ExpectedVersion:1){OptimizationStages=limitedStages,IncludeOptimizationCode=true,CaptureStageReplay=true});
        var limitedComparison=Assert.IsType<QueryOptimizationComparison>(limitedResult.OptimizationComparison);
        Assert.Equal(limitedStages,limitedComparison.Executions.Select(execution=>execution.Stage));
        Assert.All(limitedComparison.Executions,execution=>{
            Assert.Null(execution.ErrorType);
            Assert.True(execution.UnavailableReason is null,$"{execution.Stage}: {execution.UnavailableReason}");
            Assert.Equal(9,execution.Result!.Value!.Value.GetInt32());
        });
        var limitedGraph=Seamless.Management.Components.OptimizationStageGraphView.Read(limitedComparison.Trace!.Value,QueryOptimizationStage.AfterPipelineOptimization);
        Assert.Contains(limitedGraph.Nodes,node=>node.Label=="Take"&&node.Start.HasValue);
        Assert.Contains("count: arg0",limitedGraph.Code);
        var limitedReplay=limitedComparison.Executions.Single(execution=>execution.Stage==QueryOptimizationStage.AfterPipelineOptimization).Replay!;
        var limitedWhere=Assert.Single(Assert.Single(limitedReplay.WhereRegions!).Counts);
        Assert.Equal(1,limitedWhere.OutputCount);
        Assert.Contains(limitedGraph.Nodes,node=>node.Label=="Where"&&node.Id==limitedWhere.NodeId);
        await service.CommitRowsAsync(owner,new("ComparisonDb",1,Guid.NewGuid(),[
            new("Sales.Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=3,Value=11})),
            new("Sales.Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=4,Value=12}))]));
        var partial=await client.ExecuteObjectAsync(permitted with{
            Limit=1,OptimizationStages=[QueryOptimizationStage.AfterPipelineOptimization],IncludeOptimizationCode=true,CaptureStageReplay=true
        });
        var partialStage=Assert.Single(partial.OptimizationComparison!.Executions);
        Assert.True(partialStage.Result!.HasMore);
        Assert.Single(partialStage.Result.Rows);
        Assert.Equal(2,partialStage.ObservedOutputCount);
        var partialRegion=Assert.Single(partialStage.Replay!.WhereRegions!);
        Assert.False(partialRegion.Complete);
        Assert.Equal(2,Assert.Single(partialRegion.Counts).OutputCount);
        var previous=service.GetDefinition(owner,definition.Id);
        var replayRoot=Root();
        var replayTarget=new Seamless.Management.Components.StageReplayTarget("ComparisonDb",definition.Id,previous.Version,permitted.ObjectId);
        var archive=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(partial.OptimizationComparison));
        var selectedNode=Assert.Single(partialRegion.Counts,count=>count.InputCount>0);
        var saved=new ManagerStageReplayStore(replayRoot).Save(owner.Name,replayTarget,
            archive.WithSource(replayTarget,partial.OptimizationComparison,partialRegion.PlanKey,[selectedNode.NodeId]));
        var changed=definition with{Source=definition.Source with{Files=definition.Source.Files.Select(file=>file with{
            Text=file.Text.Replace("row.Value<100","row.Value<8",StringComparison.Ordinal)
        }).ToArray()}};
        NativeWorkflow.Publish(service,owner,changed,revision:1,version:1);
        var current=service.GetDefinition(owner,definition.Id);
        Assert.NotEqual(previous.ArtifactHash,current.ArtifactHash);
        var restored=new ManagerStageReplayStore(replayRoot).Read(owner.Name,replayTarget with{PublishedVersion=current.Version},saved.ExecutionId);
        Assert.Equal(previous.ArtifactHash,restored.ArtifactHash);
        var savedCode=OptimizationStageGraphView.Read(restored.Source!.Trace,saved.Stage).Code;
        Assert.Equal(OptimizationStageGraphView.Read(partial.OptimizationComparison.Trace!.Value,saved.Stage).Code,savedCode);
        var currentPlan=await client.QueryPlansAsync(new(definition.Id,permitted.ObjectId,current.Version){IncludeOptimizationTrace=true});
        Assert.NotEqual(savedCode,OptimizationStageGraphView.Read(currentPlan.OptimizationTrace!.Value,saved.Stage).Code);
        var staleDiagram=await Assert.ThrowsAsync<ManagementException>(()=>client.QueryPlansAsync(
            new("comparison","Sales.Active",previous.Version){IncludeOptimizationTrace=true}));
        Assert.Equal("SchemaMismatch",staleDiagram.Code);
        var stale=await Assert.ThrowsAsync<ManagementException>(()=>client.ExecuteObjectAsync(permitted with{
            ExpectedVersion=current.Version,ExpectedArtifactHash=previous.ArtifactHash
        }));
        Assert.Equal("SchemaMismatch",stale.Code);
        var fresh=Assert.IsType<QueryOptimizationComparison>((await client.ExecuteObjectAsync(permitted with{
            ExpectedVersion=current.Version,ExpectedArtifactHash=current.ArtifactHash
        })).OptimizationComparison);
        Assert.Equal(current.ArtifactHash,fresh.ArtifactHash);
        Assert.Empty(Assert.Single(fresh.Executions).Result!.Rows);
    }

    [Fact]
    public async Task PublishedAndValidatedOrderViewsPreserveExceptionsInAllFourStages(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false){UseSdkBuilds=true};
        var owner=LocalOwnerIdentity.Capture().Account();
        var definition=Designer.Empty("order-errors","OrderErrors");
        definition=Designer.Apply(definition,new("Orders","",[new("Id","int",true),new("Quantity","int",false)],[]));
        definition=Designer.CreateStarterView(definition,"SelectedOrders","",
            type=>"return q.Orders.Where(row=>12/row.Quantity>1).Select(row=>new "+type+"(row.Id));");
        NativeWorkflow.Publish(service,owner,definition);
        var published=service.GetDefinition(owner,definition.Id);
        var changed=published.Definition with{Source=published.Definition.Source with{Files=published.Definition.Source.Files
            .Select(file=>file with{Text=file.Text.Replace("12/row.Quantity","24/row.Quantity",StringComparison.Ordinal)}).ToArray()}};
        var snapshot=new SaveDraftRequest(changed,1,published.Version);
        var validation=service.Preview(owner,new(definition.Id,snapshot.ExpectedRevision){Snapshot=snapshot});
        Assert.True(validation.CanApply,string.Join("\n",validation.Diagnostics.Select(item=>item.Message)));
        var draft=new DraftKey(definition.Id,snapshot.ExpectedRevision){Snapshot=snapshot,BundleHash=validation.BundleHash};
        var stages=Enum.GetValues<QueryOptimizationStage>();
        var view=new ObjectExecutionRequest("OrderErrors","SelectedOrders",[],ExpectedVersion:published.Version);
        await service.CommitRowsAsync(owner,new("OrderErrors",published.Version,Guid.NewGuid(),[
            new("Orders",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,Quantity=3})),
            new("Orders",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=2,Quantity=4}))]));
        for(var pass=0;pass<2;pass++){
            if(pass==1){
                await service.CommitRowsAsync(owner,new("OrderErrors",published.Version,Guid.NewGuid(),[
                    new("Orders",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=3,Quantity=0}))]));
            }
            var normal=await service.ExecuteObjectAsync(owner,view with{OptimizationStages=stages});
            var detailed=await service.ExecuteObjectAsync(owner,view with{OptimizationStages=stages,CaptureStageReplay=true});
            var preview=await service.ExecuteAdHocQueryAsync(owner,new("OrderErrors",published.Version,"0"){
                Draft=draft,DraftObject=view,OptimizationStages=stages,CaptureStageReplay=true
            });
            foreach(var comparison in new[]{normal.OptimizationComparison,detailed.OptimizationComparison,preview.OptimizationComparison}){
                var runs=Assert.IsType<QueryOptimizationComparison>(comparison).Executions;
                Assert.Equal(stages,runs.Select(run=>run.Stage));
                Assert.All(runs,run=>{
                    Assert.Null(run.UnavailableReason);
                    if(pass==0){
                        Assert.Null(run.ErrorType);
                        Assert.Equal(new[]{1,2},run.Result!.Rows.Select(row=>row.GetProperty("id").GetInt32()).Order());
                        Assert.Equal(runs[0].Result!.Rows.Select(row=>row.GetRawText()),run.Result.Rows.Select(row=>row.GetRawText()));
                    }else{
                        Assert.Equal(typeof(DivideByZeroException).FullName,run.ErrorType);
                        Assert.Null(run.Result);
                        Assert.NotNull(run.ObservedOutputCount);
                        Assert.Equal(normal.OptimizationComparison!.Executions[0].ObservedOutputCount,run.ObservedOutputCount);
                    }
                });
            }
        }
    }

    [Fact]
    public async Task PublishedStageComparisonKeepsManagedWritesQueuedUntilTheReadEnds(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var owner=LocalOwnerIdentity.Capture().Account();
        var definition=Designer.Empty("stage-snapshot","StageSnapshot");
        definition=Designer.Apply(definition,new("Items","Sales",[new("Id","int",true),new("Value","int",false)],[]));
        definition=Designer.CreateStarterView(definition,"Positive","Sales",
            type=>"return q.Items.Where(row=>row.Value>0).Where(row=>row.Value<100).Select(row=>new "+type+"(row.Value));");
        using(var service=new Service(store,null,startAuditWorker:false)){
            NativeWorkflow.Publish(service,owner,definition);
        }
        using var runtime=new NativeRuntime(store,startAuditWorker:false);
        const string database="StageSnapshot",table="Sales.Items",view="Sales.Positive";
        await runtime.CommitRowsAsync(new(database,1,Guid.NewGuid(),[new(table,TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,Value=10}))]),
            definition.Id,owner,timeout.Token);
        var current=Assert.Single((await runtime.ReadRowsAsync(new(database,table),definition.Id,timeout.Token)).Rows);
        var replacement=new TableRowChange(table,TableRowChangeKind.Replace,current.Key,current.Stamp,ManagementJson.Element(new{Id=1,Value=20}));
        var request=new ObjectExecutionRequest(database,view,[],ExpectedVersion:1);
        Task<TableRowCommit>? update=null;
        var checks=0;
        var compared=await runtime.ExecuteObjectAsync(request with{OptimizationStages=Enum.GetValues<QueryOptimizationStage>()},definition.Id,timeout.Token,()=>{
            // 受付後と元の段階の呼出前に続く、元の段階を読み終えた直後の権限確認。
            if(++checks==3){
                using(ExecutionContext.SuppressFlow()){
                    update=runtime.CommitRowsAsync(new(database,1,Guid.NewGuid(),[replacement]),definition.Id,owner,timeout.Token);
                }
            }
            if(update is not null){Assert.False(update.IsCompleted);}
        });
        Assert.NotNull(update);
        await update.WaitAsync(timeout.Token);
        var comparison=Assert.IsType<QueryOptimizationComparison>(compared.OptimizationComparison);
        Assert.Equal(4,comparison.Executions.Length);
        Assert.All(comparison.Executions,stage=>Assert.Equal(10,Assert.Single(stage.Result!.Rows).GetProperty("id").GetInt32()));
        var later=await runtime.ExecuteObjectAsync(request,definition.Id,timeout.Token);
        Assert.Equal(20,Assert.Single(later.Rows).GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task AlgebraicRemovalRecordsTheAppliedRulesAndConnections(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,LocalOwnerIdentity.Capture().Account(),NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);

        await Check("new[]{3,1,2}.Select(x=>x).Join(new[]{1,3}.Where(x=>x>0),a=>a,b=>b,(a,b)=>a).ToArray()",
            "Algebraic.IdentitySelectRemoval",["Select"],"入力","Join","3,1");
        var nested=await Record("new[]{3,1,2}.AsEnumerable().Skip(0).SkipLast(0).Select(x=>x).ToArray()","3,1,2");
        var removals=nested.Events.Where(change=>change.Phase=="AlgebraicRewriter").ToArray();
        Assert.Equal(new[]{"Algebraic.AsEnumerableRemoval","Algebraic.ZeroSkipRemoval","Algebraic.ZeroSkipRemoval","Algebraic.IdentitySelectRemoval"},
            removals.Select(change=>change.RuleId));
        Assert.All(removals,change=>Assert.Equal(removals[0].Pass,change.Pass));
        Assert.Equal(removals.Take(3).Select(change=>change.After),removals.Skip(1).Select(change=>change.Before));
        CheckRemoval(removals[0],["AsEnumerable"],"入力","Skip");
        CheckRemoval(removals[1],["Skip"],"入力","SkipLast");
        CheckRemoval(removals[2],["SkipLast"],"入力","Select");
        CheckRemoval(removals[3],["Select"],"入力","ToArray");
        await Check("new[]{3,1,2}.Distinct().First()",
            "Algebraic.RedundantDistinctRemoval",["Distinct"],"入力","First","3");
        await Check("new[]{3,1,2}.OrderBy(x=>x).ThenBy(x=>-x).Where(x=>x>0).Count()",
            "Algebraic.RedundantOrderingRemoval",["OrderBy","ThenBy"],"入力","Count","3");
        await Check("new[]{3,1,2}.OrderBy(x=>x).ThenBy(x=>-x).Where(x=>x>0).Count(x=>x<4)",
            "Algebraic.RedundantOrderingRemoval",["OrderBy","ThenBy"],"入力","Where","3");
        await Check("new[]{3,1,2}.Select(x=>x+1).Any()",
            "Algebraic.UnusedSelectRemoval",["Select"],"入力","Any","true");
        await Check("new[]{3,1,2}.Prepend(8).Append(9).First()",
            "Algebraic.UnusedEndElementRemoval",["Append"],"Prepend","First","8");

        async Task<PlanOptimizationTrace> Record(string expression,string expected){
            var response=await client.ExecuteAdHocQueryAsync(new("Native",1,expression){
                OptimizationStages=[QueryOptimizationStage.Original,QueryOptimizationStage.Final],IncludePlan=true
            });
            Assert.DoesNotContain(response.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
            var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
            Assert.Equal(2,comparison.Executions.Length);
            Assert.All(comparison.Executions,execution=>{
                Assert.Null(execution.ErrorType);
                var result=Assert.IsType<ObjectExecutionResult>(execution.Result);
                Assert.Equal(expected,result.Value?.GetRawText()??string.Join(",",result.Rows.Select(row=>row.GetRawText())));
            });
            return OptimizationTraceReader.Read(comparison.Trace!.Value,includeCode:true);
        }
        async Task Check(string expression,string rule,string[] removed,string from,string to,string expected){
            var history=await Record(expression,expected);
            var recorded=Assert.Single(history.Events,change=>change.RuleId==rule&&change.GraphChange is not null);
            CheckRemoval(recorded,removed,from,to);
        }
        static void CheckRemoval(PlanOptimizationEvent recorded,string[] removed,string from,string to){
            var graph=recorded.GraphChange!.Value;
            var before=Seamless.Management.Components.OptimizationStageGraphView.ReadGraph(graph.GetProperty("Before"));
            var after=Seamless.Management.Components.OptimizationStageGraphView.ReadGraph(graph.GetProperty("After"));
            var removedNodes=graph.GetProperty("Links").EnumerateArray().Select(link=>{
                Assert.Equal("Removed",link.GetProperty("Kind").GetString());
                return Assert.Single(before.Nodes,node=>node.Id==link.GetProperty("From").GetString()).Label;
            });
            Assert.Equal(removed,removedNodes);
            var edge=Assert.Single(graph.GetProperty("Reconnections").EnumerateArray());
            var producer=Assert.Single(after.Nodes,node=>node.Id==edge.GetProperty("From").GetString());
            var consumer=Assert.Single(after.Nodes,node=>node.Id==edge.GetProperty("To").GetString());
            Assert.Equal(from,producer.Label);
            Assert.Equal(to,consumer.Label);
            Assert.Contains(producer.Id,consumer.Inputs);
            if(to=="Join"){Assert.Equal(producer.Id,consumer.Inputs[0]);}
        }
    }

    [Fact]
    public async Task AlgebraicFusionRecordsBothSourcesBeforeLaterRewrites(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,LocalOwnerIdentity.Capture().Account(),NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);

        await Check("new[]{3,1,2}.OrderBy(x=>x).ThenBy(x=>-x).Where(x=>x>0).Count()",
            "Algebraic.WhereTerminalFusion",["Where","Count"],"Count",3);
        await Check("new[]{3,1,2}.OrderBy(x=>x).First()",
            "Algebraic.OrderByFirstFusion",["OrderBy","First"],"MinBy",1);
        await Check("new[]{3,1,2}.OrderByDescending(x=>x).First()",
            "Algebraic.OrderByFirstFusion",["OrderByDescending","First"],"MaxBy",3);

        async Task Check(string expression,string rule,string[] sources,string target,int value){
            var response=await client.ExecuteAdHocQueryAsync(new("Native",1,expression){
                OptimizationStages=[QueryOptimizationStage.Original,QueryOptimizationStage.Final],IncludePlan=true
            });
            Assert.DoesNotContain(response.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
            var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
            Assert.Equal(2,comparison.Executions.Length);
            Assert.All(comparison.Executions,execution=>{
                Assert.Null(execution.ErrorType);
                Assert.Equal(value,execution.Result!.Value!.Value.GetInt32());
            });
            var history=OptimizationTraceReader.Read(comparison.Trace!.Value,includeCode:true);
            var recorded=Assert.Single(history.Events,change=>change.RuleId==rule&&change.GraphChange is not null);
            var graph=recorded.GraphChange!.Value;
            var before=Seamless.Management.Components.OptimizationStageGraphView.ReadGraph(graph.GetProperty("Before"));
            var after=Seamless.Management.Components.OptimizationStageGraphView.ReadGraph(graph.GetProperty("After"));
            var destination=Assert.Single(after.Nodes,node=>node.Label==target);
            var logical=Seamless.Management.Components.OptimizationStageGraphView.Read(
                comparison.Trace.Value,QueryOptimizationStage.AfterLogicalOptimization);
            Assert.True(logical.Complete,logical.Code??"No logical code recorded.");
            var logicalNode=Assert.Single(logical.Nodes,node=>node.Label==target);
            Assert.NotNull(logical.Code);
            var start=Assert.IsType<int>(logicalNode.Start);
            var length=Assert.IsType<int>(logicalNode.Length);
            Assert.Matches("^"+target+"(?:<.*>)?$",logical.Code.Substring(start,length));
            Assert.Equal(sources,graph.GetProperty("Links").EnumerateArray().Select(link=>{
                Assert.Equal("Fused",link.GetProperty("Kind").GetString());
                Assert.Equal(destination.Id,link.GetProperty("To").GetString());
                return Assert.Single(before.Nodes,node=>node.Id==link.GetProperty("From").GetString()).Label;
            }));
            if(target=="Count"){
                var removal=Assert.Single(history.Events,change=>change.RuleId=="Algebraic.RedundantOrderingRemoval");
                Assert.True(history.Events.ToList().IndexOf(recorded)<history.Events.ToList().IndexOf(removal));
            }
        }
    }

    [Fact]
    public async Task LogicalHistoryRecordsPredicateMovesAndProjectionFusionsOnSeparateBranches(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,LocalOwnerIdentity.Capture().Account(),NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        const string source="new[]{10,4,-1,4,0,7}";
        const string join=".Join(new[]{4,7},a=>a,b=>b,(a,b)=>(a,b))";
        var moves=await Record(source+join+".Where(pair=>pair.a>0).Select(pair=>pair.a).Concat("+
            source+join+".Where(pair=>pair.b<5).Select(pair=>pair.b)).ToArray()",
            "Optimize.PredicatePushdown",[4,4,7,4,4]);
        var fusions=await Record(source+".Select(x=>x+1).Select(x=>x*2).Concat("+
            source+".Select(x=>x-1).Select(x=>x*3)).ToArray()",
            "Projection.Merge",[22,10,0,10,2,16,27,9,-6,9,-3,18]);
        for(var branch=0;branch<2;branch++){
            var (after,select)=Output(moves[branch],branch);
            var joinNode=Assert.Single(after.Nodes,node=>node.Id==Assert.Single(select.Inputs));
            Assert.Equal("Join",joinNode.Label);
            var move=Assert.Single(moves[branch].GetProperty("Links").EnumerateArray());
            Assert.Equal("Moved",move.GetProperty("Kind").GetString());
            Assert.Equal(joinNode.Inputs[branch],move.GetProperty("To").GetString());
            Assert.Contains(after.Nodes,node=>node.Id==joinNode.Inputs[branch]&&node.Label=="Where");

            var (_,destination)=Output(fusions[branch],branch);
            var before=Seamless.Management.Components.OptimizationStageGraphView.ReadGraph(fusions[branch].GetProperty("Before"));
            var links=fusions[branch].GetProperty("Links").EnumerateArray().ToArray();
            Assert.Equal(2,links.Length);
            Assert.Equal(2,links.Select(link=>link.GetProperty("From").GetString()).Distinct().Count());
            Assert.All(links,link=>{
                Assert.Equal("Fused",link.GetProperty("Kind").GetString());
                Assert.Equal(destination.Id,link.GetProperty("To").GetString());
                Assert.Contains(before.Nodes,node=>node.Id==link.GetProperty("From").GetString()&&node.Label=="Select");
            });
        }

        async Task<System.Text.Json.JsonElement[]> Record(string query,string rule,int[] expected){
            var response=await client.ExecuteAdHocQueryAsync(new("Native",1,query){
                OptimizationStages=[QueryOptimizationStage.Original,QueryOptimizationStage.Final],IncludePlan=true
            });
            Assert.DoesNotContain(response.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
            var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
            Assert.Equal(2,comparison.Executions.Length);
            Assert.All(comparison.Executions,execution=>Assert.Equal(expected,execution.Result!.Rows.Select(row=>row.GetInt32())));
            var changes=OptimizationTraceReader.Read(comparison.Trace!.Value,includeCode:true).Events
                .Where(change=>change.RuleId==rule).ToArray();
            Assert.Equal(2,changes.Length);
            Assert.Equal(changes[0].Pass,changes[1].Pass);
            Assert.Equal(changes[0].After,changes[1].Before);
            return changes.Select(change=>Assert.IsType<System.Text.Json.JsonElement>(change.GraphChange)).ToArray();
        }
        static (Seamless.Management.Components.OptimizationStageGraphView Graph,Seamless.Management.Components.OptimizationStageGraphItem Branch)
            Output(System.Text.Json.JsonElement change,int branch){
            var after=Seamless.Management.Components.OptimizationStageGraphView.ReadGraph(change.GetProperty("After"));
            var concat=Assert.Single(after.Nodes,node=>node.Label=="Concat");
            var select=Assert.Single(after.Nodes,node=>node.Id==concat.Inputs[branch]);
            Assert.Equal("Select",select.Label);
            return (after,select);
        }
    }

    [Fact]
    public async Task StageHistoryConnectsInnerQueriesToTheProjectionThatUsesTheirValues(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,LocalOwnerIdentity.Capture().Account(),NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        var stages=Enum.GetValues<QueryOptimizationStage>();

        var merged=await Run("new[]{1,2,3}.Select(x=>new[]{x,-x}.Select(y=>y+1).Select(y=>y*2).ToArray()).ToArray()",
            "[[4,0],[6,-2],[8,-4]]");
        Assert.All(merged.Executions,execution=>Assert.Null(execution.UnavailableReason));
        var original=OptimizationStageGraphView.Read(merged.Trace!.Value,QueryOptimizationStage.Original);
        var pipeline=OptimizationStageGraphView.Read(merged.Trace.Value,QueryOptimizationStage.AfterPipelineOptimization);
        var outer=Assert.Single(original.Nodes,node=>node.ProjectionInput is not null);
        var normalizedOuter=Assert.Single(pipeline.Nodes,node=>node.ProjectionInput is not null);
        Assert.Equal(outer.Id,normalizedOuter.Id);
        Assert.Equal(3,original.Nodes.Count(node=>node.Label=="Select"));
        Assert.Equal(2,pipeline.Nodes.Count(node=>node.Label=="Select"));
        var nestedOutput=Assert.Single(pipeline.Nodes,node=>node.Id==normalizedOuter.ProjectionInput);
        Assert.Equal("ToArray",nestedOutput.Label);
        Assert.Equal("ToArray",pipeline.Code!.Substring(nestedOutput.Start!.Value,nestedOutput.Length!.Value));

        var conditional=await Run("new[]{1,2,3}.Select(x=>x>1 ? new[]{x,-x}.Where(y=>y>0).Any() : new[]{x,-x}.Where(y=>y<0).Any()).ToArray()",
            "[true,true,true]");
        Assert.All(conditional.Executions,execution=>Assert.Null(execution.UnavailableReason));
        var conditionalPipeline=OptimizationStageGraphView.Read(conditional.Trace!.Value,QueryOptimizationStage.AfterPipelineOptimization);
        Assert.Contains("global::System.Linq.Enumerable.Select<",conditionalPipeline.Code);
        Assert.Equal(2,conditionalPipeline.Nodes.Count(node=>node.Label=="Any"));
        var history=OptimizationTraceReader.Read(conditional.Trace!.Value,includeCode:true);
        var fusions=history.Events.Where(item=>item.RuleId=="Algebraic.WhereTerminalFusion").ToArray();
        Assert.Equal(2,fusions.Length);
        Assert.Equal(fusions[0].After,fusions[1].Before);
        foreach(var (fusion,branch) in fusions.Select((fusion,branch)=>(fusion,branch))){
            var change=fusion.GraphChange!.Value;
            var graph=OptimizationStageGraphView.ReadGraph(change.GetProperty("After"));
            var projection=Assert.Single(graph.Nodes,node=>node.ProjectionInput is not null);
            var condition=Assert.Single(graph.Nodes,node=>node.Id==projection.ProjectionInput);
            Assert.Equal("Conditional",condition.Kind);
            Assert.Equal(2,condition.Inputs.Length);
            var links=change.GetProperty("Links").EnumerateArray().ToArray();
            Assert.Equal(2,links.Length);
            Assert.All(links,link=>Assert.Equal(condition.Inputs[branch],link.GetProperty("To").GetString()));
        }

        var removed=await Run("new[]{1,2,3}.Select(x=>new[]{x,-x}.Select(y=>y).ToArray()).ToArray()","[[1,-1],[2,-2],[3,-3]]");
        var deletion=Assert.Single(OptimizationTraceReader.Read(removed.Trace!.Value,includeCode:true).Events,
            item=>item.RuleId=="Algebraic.IdentitySelectRemoval");
        var deletedGraph=deletion.GraphChange!.Value;
        var afterRemoval=OptimizationStageGraphView.ReadGraph(deletedGraph.GetProperty("After"));
        var remainingProjection=Assert.Single(afterRemoval.Nodes,node=>node.ProjectionInput is not null);
        var reconnected=Assert.Single(deletedGraph.GetProperty("Reconnections").EnumerateArray());
        Assert.Equal(remainingProjection.ProjectionInput,reconnected.GetProperty("To").GetString());

        async Task<QueryOptimizationComparison> Run(string code,string expected){
            var response=await client.ExecuteAdHocQueryAsync(new("Native",1,code){OptimizationStages=stages,IncludePlan=true});
            Assert.DoesNotContain(response.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
            var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
            Assert.Equal(stages,comparison.Executions.Select(run=>run.Stage));
            Assert.All(comparison.Executions.Where(run=>run.UnavailableReason is null),run=>{
                Assert.Null(run.ErrorType);
                var rows=run.Result!.Rows;
                Assert.Equal(expected,"["+string.Join(",",rows.Select(row=>row.GetRawText()))+"]");
            });
            Assert.NotNull(comparison.Executions[0].Result);
            Assert.NotNull(comparison.Executions[1].Result);
            Assert.NotNull(comparison.Executions[3].Result);
            return comparison;
        }
    }

    [Fact]
    public async Task PublishedPredicateLinksTheAppliedHoistToItsGeneratedInitializer(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var owner=LocalOwnerIdentity.Capture().Account();
        const string database="HoistedPredicateDb";
        var definition=Designer.Empty("hoisted-predicate",database);
        definition=Designer.Apply(definition,new("Items","",[new("Id","int",true)],[]));
        definition=Designer.ApplyQuery(definition,new("AboveProduct","",DatabaseQueryKind.ScalarFunction,[],
            [new("left","int"),new("right","int")],"int[]",
            "return new[]{5,6,7,8}.Where(value=>value>unchecked(left*right)).ToArray();"));
        NativeWorkflow.Publish(service,owner,definition);
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        var response=await client.ExecuteObjectAsync(new ObjectExecutionRequest(database,"AboveProduct",
            [ManagementJson.Element(2),ManagementJson.Element(3)],ExpectedVersion:1){
            OptimizationStages=Enum.GetValues<QueryOptimizationStage>(),IncludeOptimizationCode=true
        });
        var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
        Assert.Equal(Enum.GetValues<QueryOptimizationStage>(),comparison.Executions.Select(item=>item.Stage));
        foreach(var execution in comparison.Executions){
            Assert.Null(execution.ErrorType);
            Assert.Equal(new[]{7,8},execution.Result!.Value!.Value.EnumerateArray().Select(value=>value.GetInt32()));
        }
        var trace=comparison.Trace!.Value;
        var pipeline=OptimizationStageGraphView.Read(trace,QueryOptimizationStage.AfterPipelineOptimization);
        Assert.Contains("unchecked(arg0*arg1)",pipeline.Code);
        Assert.All(pipeline.Nodes,node=>Assert.Empty(node.Hoists));
        var final=OptimizationStageGraphView.Read(trace,QueryOptimizationStage.Final);
        var where=Assert.Single(final.Nodes,node=>node.Label=="Where");
        var hoist=Assert.Single(where.Hoists);
        Assert.Equal("left*right",hoist.Expression);
        Assert.False(hoist.Deferred);
        Assert.NotEmpty(Assert.IsType<string>(hoist.SourceFile));
        Assert.True(hoist.SourceLine>0&&hoist.SourceColumn>0);
        Assert.NotEmpty(hoist.Local);
        Assert.Equal("unchecked(arg0*arg1)",final.Code!.Substring(hoist.Start!.Value,hoist.Length!.Value));
    }

    [Fact]
    public async Task NestedScalarPipelinePreservesShortCircuitAndUsesThePublishedArguments(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var owner=LocalOwnerIdentity.Capture().Account();
        const string database="NestedScalarDb";
        const string selector=".Select(x=>x==0 ? new[]{x}.Where(y=>y>0).Any() : new[]{x,0}.Where(y=>10/y>cutoff).Any()).ToArray()";
        const string filtered="new[]{-1,0,2,(int)q.Items.Count}.Where(x=>x>=0)";
        var definition=Designer.Empty("nested-scalar",database);
        definition=Designer.Apply(definition,new("Items","",[new("Id","int",true)],[]));
        definition=Designer.ApplyQuery(definition,new("Positive","",DatabaseQueryKind.ScalarFunction,[],[new("cutoff","int")],"bool[]",
            "return new[]{0,2,(int)q.Items.Count}"+selector+";"));
        definition=Designer.ApplyQuery(definition,new("FilteredPositive","",DatabaseQueryKind.ScalarFunction,[],[new("cutoff","int")],"bool[]",
            "return "+filtered+selector+";"));
        NativeWorkflow.Publish(service,owner,definition);
        await service.CommitRowsAsync(owner,new(database,1,Guid.NewGuid(),Enumerable.Range(1,4)
            .Select(id=>new TableRowChange("Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=id}))).ToArray()));
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        var stages=Enum.GetValues<QueryOptimizationStage>();
        const QueryOptimizationStage pipeline=QueryOptimizationStage.AfterPipelineOptimization;
        var namedRequest=new ObjectExecutionRequest(database,"Positive",[ManagementJson.Element(1)],ExpectedVersion:1){
            OptimizationStages=stages,IncludeOptimizationCode=true,CaptureStageReplay=true
        };
        var named=await client.ExecuteObjectAsync(namedRequest);
        var namedComparison=Assert.IsType<QueryOptimizationComparison>(named.OptimizationComparison);
        Verify(namedComparison,false,true,true);
        VerifyNestedFlows(namedComparison);
        VerifyOriginalFlows(namedComparison,2);
        VerifyFinalBranches(namedComparison);
        var graph=OptimizationStageGraphView.Read(namedComparison.Trace!.Value,pipeline);
        Assert.Contains("global::System.Linq.Enumerable.Select<",graph.Code);
        Assert.Equal(2,graph.Nodes.Count(node=>node.Label=="Any"));
        var namedFailure=await client.ExecuteObjectAsync(namedRequest with{Arguments=[ManagementJson.Element(3)]});
        VerifyFailure(Assert.IsType<QueryOptimizationComparison>(namedFailure.OptimizationComparison),3,1);

        var code=("new[]{0,2,(int)q.Items.Count}"+selector).Replace("cutoff","1",StringComparison.Ordinal);
        var request=new AdHocQueryRequest(database,1,code){
            OptimizationStages=stages,IncludePlan=true,CaptureStageReplay=true
        };
        var editor=await client.ExecuteAdHocQueryAsync(request);
        Assert.DoesNotContain(editor.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        var editorComparison=Assert.IsType<QueryOptimizationComparison>(editor.OptimizationComparison);
        Verify(editorComparison,false,true,true);
        VerifyNestedFlows(editorComparison);
        VerifyOriginalFlows(editorComparison,2);
        VerifyFinalBranches(editorComparison);
        var rejected=await client.ExecuteAdHocQueryAsync(request with{
            Code=code.Replace("new[]{x,0}","new[]{-1,x,0}",StringComparison.Ordinal)
        });
        Assert.DoesNotContain(rejected.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        var rejectedComparison=Assert.IsType<QueryOptimizationComparison>(rejected.OptimizationComparison);
        Verify(rejectedComparison,false,true,true);
        VerifyOriginalFlows(rejectedComparison,4);
        foreach(var stage in new[]{pipeline,QueryOptimizationStage.Final}){
            var editorReplay=Assert.Single(editorComparison.Executions,execution=>execution.Stage==stage).Replay!;
            var (region,node,flow)=NestedFlow(editorReplay,"Any · 条件が偽のとき");
            var sampled=await client.ExecuteAdHocQueryAsync(request with{
                OptimizationStages=[stage],OperatorSample=new(stage,flow.PlanKey,region.InstanceId,node,false)
            });
            var archive=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(sampled.OptimizationComparison!));
            var saved=Seamless.Management.Components.StageReplayArchive.Read(
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archive,ManagementJson.Options));
            Assert.Equal(new[]{"2","4"},saved.Replay.OperatorSamples!.Values.Select(value=>value.Json));
        }
        var failing=await client.ExecuteAdHocQueryAsync(request with{Code=code.Replace("new[]{x,0}","new[]{0,x}",StringComparison.Ordinal)});
        Assert.DoesNotContain(failing.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        VerifyFailure(Assert.IsType<QueryOptimizationComparison>(failing.OptimizationComparison),1,0);

        var filteredRequest=namedRequest with{ObjectId="FilteredPositive"};
        var boundFiltered=await client.ExecuteObjectAsync(filteredRequest);
        VerifyCombined(Assert.IsType<QueryOptimizationComparison>(boundFiltered.OptimizationComparison));
        var combinedRequest=request with{
            Code=(filtered+selector).Replace("cutoff","1",StringComparison.Ordinal)
        };
        var inputFiltered=await client.ExecuteAdHocQueryAsync(combinedRequest);
        Assert.DoesNotContain(inputFiltered.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        var sampledWhere=VerifyCombined(Assert.IsType<QueryOptimizationComparison>(inputFiltered.OptimizationComparison));
        const QueryOptimizationStage final=QueryOptimizationStage.Final;
        var withSample=await client.ExecuteAdHocQueryAsync(combinedRequest with{
            OptimizationStages=[final],WhereSample=new(final,sampledWhere.PlanKey,sampledWhere.InstanceId,
                Assert.Single(sampledWhere.Counts).NodeId,global::Seamless.Execution.QueryProfileWherePort.Rejected)
        });
        var archiveWithBoth=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(withSample.OptimizationComparison!));
        var restoredBoth=Seamless.Management.Components.StageReplayArchive.Read(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archiveWithBoth,ManagementJson.Options)).Replay;
        Assert.Equal("-1",Assert.Single(restoredBoth.WhereSamples!.Values).Json);
        Assert.Equal(sampledWhere.InstanceId,NestedFlow(restoredBoth,"Any · 条件が偽のとき").Region.InstanceId);

        var combinedFailure=await client.ExecuteObjectAsync(filteredRequest with{
            OptimizationStages=[final],Arguments=[ManagementJson.Element(3)]
        });
        var failed=Assert.Single(combinedFailure.OptimizationComparison!.Executions);
        Assert.Equal(typeof(DivideByZeroException).FullName,failed.ErrorType);
        var partialWhere=Assert.Single(failed.Replay!.WhereRegions!);
        var partialCount=Assert.Single(partialWhere.Counts);
        Assert.Equal((4L,3L),(partialCount.InputCount,partialCount.OutputCount));
        Assert.False(partialWhere.Complete);
        var (partialAny,partialNode,partialFlow)=NestedFlow(failed.Replay,"Any · 条件が偽のとき");
        Assert.Equal(partialWhere.InstanceId,partialAny.InstanceId);
        Assert.False(partialFlow.Complete);
        Assert.Equal((3L,1L),(partialAny.Totals![partialNode].Input,partialAny.Totals[partialNode].Output));

        QueryStageWhereRegion VerifyCombined(QueryOptimizationComparison comparison){
            Verify(comparison,false,true,true);
            var execution=Assert.Single(comparison.Executions,item=>item.Stage==QueryOptimizationStage.Final);
            var replay=execution.Replay!;
            var where=Assert.Single(Assert.IsType<QueryStageWhereRegion[]>(replay.WhereRegions));
            Assert.True(where.Complete);
            var count=Assert.Single(where.Counts);
            Assert.Equal((4L,3L),(count.InputCount,count.OutputCount));
            var graph=OptimizationStageGraphView.Read(comparison.Trace!.Value,QueryOptimizationStage.Final);
            Assert.Equal("Where",Assert.Single(graph.Nodes,item=>item.Id==count.NodeId).Label);
            foreach(var (label,expected) in new[]{("Any · 条件が真のとき",1L),("Any · 条件が偽のとき",2L)}){
                var (region,node,flow)=NestedFlow(replay,label);
                Assert.Equal(where.InstanceId,region.InstanceId);
                Assert.Equal(where.PlanKey,flow.PlanKey);
                Assert.Equal((expected,expected),(region.Totals![node].Input,region.Totals[node].Output));
            }
            return where;
        }
        void Verify(QueryOptimizationComparison comparison,params bool[] expected){
            Assert.Equal(stages,comparison.Executions.Select(execution=>execution.Stage));
            Assert.All(comparison.Executions,execution=>{
                Assert.True(execution.UnavailableReason is null,execution.Stage+": "+execution.UnavailableReason);
                Assert.Null(execution.ErrorType);
                var result=Assert.IsType<ObjectExecutionResult>(execution.Result);
                var values=result.IsSequence?result.Rows:result.Value!.Value.EnumerateArray().ToArray();
                Assert.Equal(expected,values.Select(value=>value.GetBoolean()));
                Assert.Equal(result.IsSequence?expected.Length:1,execution.ObservedOutputCount);
                Assert.True(execution.Replay!.OutputComplete);
            });
        }
        void VerifyFailure(QueryOptimizationComparison comparison,long inputs,long outputs){
            Assert.Equal(stages,comparison.Executions.Select(execution=>execution.Stage));
            Assert.All(comparison.Executions,execution=>{
                Assert.Null(execution.UnavailableReason);
                Assert.Equal(typeof(DivideByZeroException).FullName,execution.ErrorType);
                Assert.NotNull(execution.ExecutionId);
                Assert.False(execution.Replay!.OutputComplete);
            });
            foreach(var stage in new[]{pipeline,QueryOptimizationStage.Final}){
                var replay=Assert.Single(comparison.Executions,execution=>execution.Stage==stage).Replay!;
                var (partial,failedNode,failedFlow)=NestedFlow(replay,"Any · 条件が偽のとき");
                Assert.False(failedFlow.Complete);
                Assert.Equal(inputs,partial.Totals![failedNode].Input);
                Assert.Equal(outputs,partial.Totals[failedNode].Output);
            }
        }
        void VerifyNestedFlows(QueryOptimizationComparison comparison){
            foreach(var stage in new[]{QueryOptimizationStage.AfterLogicalOptimization,pipeline,QueryOptimizationStage.Final}){
                var replay=Assert.Single(comparison.Executions,execution=>execution.Stage==stage).Replay!;
                Assert.Null(replay.OperatorSamples);
                foreach(var (label,expected) in new[]{("Any · 条件が真のとき",1L),("Any · 条件が偽のとき",2L)}){
                    var (region,node,flow)=NestedFlow(replay,label);
                    var totals=region.Totals![node];
                    Assert.Equal((expected,expected),(totals.Input,totals.Output));
                    Assert.True(flow.Complete);
                    var upstream=Assert.Single(flow.Incoming!).SourceNodeId;
                    Assert.Equal(expected,totals.Incoming![upstream]);
                    Assert.Equal("Any",Assert.Single(OptimizationStageGraphView.Read(comparison.Trace!.Value,stage).Nodes,
                        item=>item.Id==node).Label);
                }
            }
        }
        static void VerifyFinalBranches(QueryOptimizationComparison comparison){
            var graph=OptimizationStageGraphView.Read(comparison.Trace!.Value,QueryOptimizationStage.Final);
            var projection=Assert.Single(graph.Nodes,node=>node.Label=="Select");
            var condition=Assert.Single(graph.Nodes,node=>node.Id==projection.ProjectionInput);
            Assert.Equal("Conditional",condition.Kind);
            Assert.Contains("==0",Code(condition).Replace(" ","",StringComparison.Ordinal),StringComparison.Ordinal);
            Assert.Equal(2,condition.Inputs.Length);
            var whenTrue=Assert.Single(graph.Nodes,node=>node.Id==condition.Inputs[0]);
            var whenFalse=Assert.Single(graph.Nodes,node=>node.Id==condition.Inputs[1]);
            Assert.Equal("Any",whenTrue.Label);
            Assert.Equal("Any",whenFalse.Label);
            var expanded=Code(whenTrue);
            Assert.Contains("TryGetSpan",expanded,StringComparison.Ordinal);
            Assert.Contains("return true;",expanded,StringComparison.Ordinal);
            Assert.Contains("Any(",Code(whenFalse),StringComparison.Ordinal);

            string Code(Seamless.Management.Components.OptimizationStageGraphItem node){
                Assert.NotNull(node.Start);
                Assert.NotNull(node.Length);
                return graph.Code!.Substring(node.Start.Value,node.Length.Value);
            }
        }
        static void VerifyOriginalFlows(QueryOptimizationComparison comparison,long falseBranchTested){
            const QueryOptimizationStage original=QueryOptimizationStage.Original;
            var replay=Assert.Single(comparison.Executions,execution=>execution.Stage==original).Replay!;
            var graph=OptimizationStageGraphView.Read(comparison.Trace!.Value,original);
            foreach(var (label,tested,passed,outputs) in new[]{
                ("Any · 条件が真のとき",1L,0L,1L),("Any · 条件が偽のとき",falseBranchTested,2L,2L)
            }){
                var (region,node,flow)=NestedFlow(replay,label);
                var whereId=Assert.Single(Assert.Single(graph.Nodes,candidate=>candidate.Id==node).Inputs);
                Assert.Equal("Where",Assert.Single(graph.Nodes,candidate=>candidate.Id==whereId).Label);
                var where=Assert.Single(Assert.Single(replay.WhereRegions!,item=>item.InstanceId==region.InstanceId
                    &&item.PlanKey==flow.PlanKey).Counts,item=>item.NodeId==whereId);
                Assert.Equal((tested,passed),(where.InputCount,where.OutputCount));
                var totals=region.Totals![node];
                Assert.Equal((passed,outputs),(totals.Input,totals.Output));
                Assert.True(flow.Complete);
                if(passed>0){Assert.Equal(passed,totals.Incoming![whereId]);}
            }
        }
        static (QueryStageOperatorRegion Region,string Node,QueryExecutionOperatorFlow Flow) NestedFlow(QueryOptimizationReplay replay,string label){
            var region=Assert.Single(replay.OperatorRegions!,candidate=>candidate.Labels.ContainsValue(label));
            var node=Assert.Single(region.Labels,item=>item.Value==label).Key;
            return (region,node,Assert.Single(region.Flows,flow=>flow.NodeId==node));
        }
    }

    [Theory]
    [InlineData("&&",4,2,"false,true,false,false")]
    [InlineData("||",4,2,"true,true,false,true")]
    public async Task SelectManyProjectionLinksShortCircuitOperandsToTheirMeasuredCalls(string operation,int leftCalls,int rightCalls,string expected){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var owner=LocalOwnerIdentity.Capture().Account();
        NativeWorkflow.Publish(service,owner,NativeWorkflow.Database());
        var stages=Enum.GetValues<QueryOptimizationStage>();
        var divisor=operation=="&&"?"x>0?1:0":"x>0?0:1";
        var code=$"new[]{{1,-2}}.SelectMany(x=>new[]{{0,1}},(x,y)=>new[]{{x}}.Any(a=>a>0){operation}new[]{{y}}.Any(b=>b/({divisor})>0)).ToArray()";
        var response=await service.ExecuteAdHocQueryAsync(owner,new("Native",1,code){OptimizationStages=stages,IncludePlan=true,CaptureStageReplay=true});
        Assert.DoesNotContain(response.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
        Assert.Equal(stages,comparison.Executions.Select(run=>run.Stage));
        foreach(var run in comparison.Executions){
            Assert.True(run.Result is not null,$"{run.Stage}: {run.ErrorType} {run.UnavailableReason}");
            Assert.Equal(expected,string.Join(",",run.Result.Rows.Select(row=>row.GetRawText())));
            var graph=OptimizationStageGraphView.Read(comparison.Trace!.Value,run.Stage);
            if(run.Stage==QueryOptimizationStage.Final){
                Assert.True(graph.LogicalOperandMappingUnavailable);
                continue;
            }
            Assert.False(graph.LogicalOperandMappingUnavailable);
            var flatten=Assert.Single(graph.Nodes,node=>node.Label=="SelectMany");
            var condition=Assert.Single(graph.Nodes,node=>node.Id==flatten.ProjectionInput);
            Assert.Equal(operation,condition.Label);
            Assert.Equal(operation,graph.Code!.Substring(condition.Start!.Value,condition.Length!.Value));
            Assert.Equal(2,condition.Inputs.Length);
            var region=Assert.Single(run.Replay!.OperatorRegions!);
            foreach(var (id,expectedCalls) in condition.Inputs.Zip(new[]{leftCalls,rightCalls})){
                var operand=Assert.Single(graph.Nodes,node=>node.Id==id);
                Assert.Equal("Any",operand.Label);
                Assert.Equal("Any",graph.Code.Substring(operand.Start!.Value,operand.Length!.Value));
                Assert.Equal(id==condition.Inputs[0]?QueryStageOperatorRegion.AnyOnLeft:QueryStageOperatorRegion.AnyOnRight,region.Labels[id]);
                var flow=Assert.Single(region.Flows,item=>item.NodeId==id);
                Assert.Equal(expectedCalls,flow.InputTicks.Length);
                Assert.Equal(expectedCalls,flow.OutputTicks.Length);
            }
            var archive=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(comparison),item=>item.Stage==run.Stage);
            var reopened=Seamless.Management.Components.StageReplayArchive.Read(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archive,ManagementJson.Options));
            Assert.Equal(region.Labels,Assert.Single(reopened.Replay.OperatorRegions!).Labels);
        }
    }

    [Fact]
    public async Task EditorShowsAndMeasuresTheFilterMovedIntoSelectMany(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,LocalOwnerIdentity.Capture().Account(),NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        const QueryOptimizationStage logical=QueryOptimizationStage.AfterLogicalOptimization;
        const QueryOptimizationStage pipeline=QueryOptimizationStage.AfterPipelineOptimization;
        var request=new AdHocQueryRequest("Native",1,"new[]{1,-1,4}.SelectMany(x=>new[]{x,x+1},(a,b)=>(a,b))"+
            ".Where(pair=>pair.b>0).Select(pair=>pair.b).ToArray()"){
            OptimizationStages=Enum.GetValues<QueryOptimizationStage>(),IncludePlan=true,CaptureStageReplay=true
        };
        var response=await client.ExecuteAdHocQueryAsync(request);
        Assert.DoesNotContain(response.Diagnostics,item=>item.Severity=="Error");
        var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
        Assert.Equal(request.OptimizationStages,comparison.Executions.Select(execution=>execution.Stage));
        Assert.All(comparison.Executions,execution=>Assert.Equal(new[]{1,2,4,5},execution.Result!.Rows.Select(row=>row.GetInt32())));
        var trace=comparison.Trace!.Value;
        var history=OptimizationTraceReader.Read(trace,includeCode:true);
        var change=Assert.Single(history.Events,item=>item.RuleId=="Optimize.PredicatePushdown");
        var graphChange=Assert.IsType<System.Text.Json.JsonElement>(change.GraphChange);
        var before=Seamless.Management.Components.OptimizationStageGraphView.ReadGraph(graphChange.GetProperty("Before"));
        var after=Seamless.Management.Components.OptimizationStageGraphView.ReadGraph(graphChange.GetProperty("After"));
        var link=Assert.Single(graphChange.GetProperty("Links").EnumerateArray());
        Assert.Equal("Moved",link.GetProperty("Kind").GetString());
        Assert.Equal(Assert.Single(before.Nodes,node=>node.Label=="Where").Id,link.GetProperty("From").GetString());
        Assert.Equal(Assert.Single(after.Nodes,node=>node.Label=="SelectMany").Inputs[1],link.GetProperty("To").GetString());

        foreach(var execution in comparison.Executions.Where(item=>item.Stage!=QueryOptimizationStage.Final)){
            var graph=Seamless.Management.Components.OptimizationStageGraphView.Read(trace,execution.Stage);
            Assert.True(graph.Complete);
            var selectMany=Assert.Single(graph.Nodes,node=>node.Label=="SelectMany");
            Assert.Equal(2,selectMany.Inputs.Length);
            var filter=Assert.Single(graph.Nodes,node=>node.Label=="Where");
            var inner=Assert.Single(graph.Nodes,node=>node.Label=="内側の入力");
            if(execution.Stage is logical or pipeline){
                Assert.Equal(filter.Id,selectMany.Inputs[1]);
                Assert.Equal(inner.Id,Assert.Single(filter.Inputs));
            }else{
                Assert.Equal(selectMany.Id,Assert.Single(filter.Inputs));
                Assert.Equal(inner.Id,selectMany.Inputs[1]);
            }
            Assert.StartsWith("Where",graph.Code!.Substring(filter.Start!.Value,filter.Length!.Value),StringComparison.Ordinal);
            Assert.Null(execution.Replay!.WhereSamples);
            var observed=Assert.Single(Assert.Single(execution.Replay.WhereRegions!).Counts);
            Assert.Equal(filter.Id,observed.NodeId);
            Assert.Equal((6L,4L),(observed.InputCount,observed.OutputCount));
        }
        var normalized=Seamless.Management.Components.OptimizationStageGraphView.Read(trace,pipeline);
        Assert.Contains("global::System.Linq.Enumerable.SelectMany<",normalized.Code);
        const QueryOptimizationStage final=QueryOptimizationStage.Final;
        var finalGraph=Seamless.Management.Components.OptimizationStageGraphView.Read(trace,final);
        var finalFilter=Assert.Single(finalGraph.Nodes,node=>node.Label=="Where");
        Assert.Equal(finalFilter.Id,Assert.Single(finalGraph.Nodes,node=>node.Label=="SelectMany").Inputs[1]);
        Assert.Equal("Where",finalGraph.Code!.Substring(finalFilter.Start!.Value,finalFilter.Length!.Value));
        var finalExecution=Assert.Single(comparison.Executions,item=>item.Stage==final);
        var finalRegion=Assert.Single(finalExecution.Replay!.WhereRegions!);
        Assert.True(finalRegion.Complete);
        Assert.Null(finalExecution.Replay.WhereSamples);
        var finalCount=Assert.Single(finalRegion.Counts);
        Assert.Equal(finalFilter.Id,finalCount.NodeId);
        Assert.Equal((6L,4L),(finalCount.InputCount,finalCount.OutputCount));
        Assert.Equal(finalRegion.PlanKey,Seamless.Management.Components.OptimizationStageGraphView.FinalPlanKey(comparison,response.Plan));
        foreach(var stage in new[]{logical,pipeline,final}){
            var measured=Assert.Single(comparison.Executions,item=>item.Stage==stage);
            var region=Assert.Single(measured.Replay!.WhereRegions!);
            var selected=new QueryStageWhereSampleRequest(stage,region.PlanKey,region.InstanceId,Assert.Single(region.Counts).NodeId,
                global::Seamless.Execution.QueryProfileWherePort.Passed);
            var sampled=(await client.ExecuteAdHocQueryAsync(request with{OptimizationStages=[stage],WhereSample=selected})).OptimizationComparison!;
            var archive=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(sampled));
            var restored=Seamless.Management.Components.StageReplayArchive.Read(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archive,ManagementJson.Options));
            var samples=Assert.IsType<QueryStageWhereSamples>(restored.Replay.WhereSamples);
            Assert.Equal((region.PlanKey,region.InstanceId,selected.NodeId,selected.Port),
                (samples.PlanKey,samples.InstanceId,samples.NodeId,samples.Port));
            Assert.Equal(new[]{"1","2","4"},samples.Values.Select(value=>value.Json));
            Assert.Equal(stage,restored.Stage);
        }
        var failing=await client.ExecuteAdHocQueryAsync(request with{
            Code=request.Code.Replace("pair.b>0","10/pair.b>0",StringComparison.Ordinal),OptimizationStages=[final]
        });
        Assert.DoesNotContain(failing.Diagnostics,item=>item.Severity=="Error");
        var failed=Assert.Single(failing.OptimizationComparison!.Executions);
        Assert.Equal(typeof(DivideByZeroException).FullName,failed.ErrorType);
        var incomplete=Assert.Single(failed.Replay!.WhereRegions!);
        Assert.False(incomplete.Complete);
        var partial=Assert.Single(incomplete.Counts);
        Assert.Equal((3L,2L),(partial.InputCount,partial.OutputCount));
    }

    [Fact]
    public async Task EditorMeasuresOuterAndInnerSelectManyFiltersInTheSameFinalExecution(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,LocalOwnerIdentity.Capture().Account(),NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        const QueryOptimizationStage final=QueryOptimizationStage.Final;
        var request=new AdHocQueryRequest("Native",1,"new[]{1,-1,4}.Where(x=>x!=1).SelectMany(x=>new[]{x,x+1}.Where(y=>y>0)).ToArray()"){
            OptimizationStages=Enum.GetValues<QueryOptimizationStage>(),IncludePlan=true,CaptureStageReplay=true
        };
        var response=await client.ExecuteAdHocQueryAsync(request);
        Assert.DoesNotContain(response.Diagnostics,item=>item.Severity=="Error");
        var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
        Assert.Equal(request.OptimizationStages,comparison.Executions.Select(execution=>execution.Stage));
        Assert.All(comparison.Executions,execution=>Assert.Equal(new[]{4,5},execution.Result!.Rows.Select(row=>row.GetInt32())));
        var graph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,final);
        var flatten=Assert.Single(graph.Nodes,node=>node.Label=="SelectMany");
        Assert.Equal(2,flatten.Inputs.Length);
        var outer=Assert.Single(graph.Nodes,node=>node.Id==flatten.Inputs[0]);
        var inner=Assert.Single(graph.Nodes,node=>node.Id==flatten.Inputs[1]);
        Assert.NotEqual(outer.Id,inner.Id);
        Assert.Equal("Where",outer.Label);
        Assert.Equal("Where",inner.Label);
        Assert.Contains("x!=1",graph.Code!.Substring(outer.Start!.Value,outer.Length!.Value));
        Assert.Equal("Where",graph.Code!.Substring(inner.Start!.Value,inner.Length!.Value));
        var execution=Assert.Single(comparison.Executions,item=>item.Stage==final);
        var replay=Assert.IsType<QueryOptimizationReplay>(execution.Replay);
        Assert.Null(replay.WhereSamples);
        var region=Assert.Single(replay.WhereRegions!);
        Assert.True(region.Complete);
        Assert.Equal(region.PlanKey,Seamless.Management.Components.OptimizationStageGraphView.FinalPlanKey(comparison,response.Plan));
        Assert.Collection(region.Counts,
            count=>Assert.Equal((outer.Id,3L,2L),(count.NodeId,count.InputCount,count.OutputCount)),
            count=>Assert.Equal((inner.Id,4L,2L),(count.NodeId,count.InputCount,count.OutputCount)));
        foreach(var (node,expected) in new[]{(outer.Id,new[]{"-1","4"}),(inner.Id,new[]{"4","5"})}){
            var selected=new QueryStageWhereSampleRequest(final,region.PlanKey,region.InstanceId,node,
                global::Seamless.Execution.QueryProfileWherePort.Passed);
            var sampled=await client.ExecuteAdHocQueryAsync(request with{OptimizationStages=[final],WhereSample=selected});
            var archive=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(sampled.OptimizationComparison!));
            var restored=Seamless.Management.Components.StageReplayArchive.Read(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archive,ManagementJson.Options));
            var samples=Assert.IsType<QueryStageWhereSamples>(restored.Replay.WhereSamples);
            Assert.Equal((region.PlanKey,region.InstanceId,node),(samples.PlanKey,samples.InstanceId,samples.NodeId));
            Assert.Equal(expected,samples.Values.Select(item=>item.Json));
        }
        var failing=await client.ExecuteAdHocQueryAsync(request with{OptimizationStages=[final],Code=request.Code.Replace("y>0","10/y>0",StringComparison.Ordinal)});
        var failed=Assert.Single(failing.OptimizationComparison!.Executions);
        Assert.Equal(typeof(DivideByZeroException).FullName,failed.ErrorType);
        var partial=Assert.Single(failed.Replay!.WhereRegions!);
        Assert.False(partial.Complete);
        Assert.Collection(partial.Counts,
            count=>Assert.Equal((2L,1L),(count.InputCount,count.OutputCount)),
            count=>Assert.Equal((1L,0L),(count.InputCount,count.OutputCount)));
    }

    [Theory]
    [InlineData(".ToArray()",false)]
    [InlineData(".Where(y=>y<5)",true)]
    public async Task EditorMeasuresBothRetainedFiltersInsideSelectMany(string suffix,bool filtersOutput){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,LocalOwnerIdentity.Capture().Account(),NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        const QueryOptimizationStage final=QueryOptimizationStage.Final;
        var request=new AdHocQueryRequest("Native",1,
            "new[]{1,-1,4,9}.Where(x=>x!=1).SelectMany(x=>new[]{x,x+1}.Where(y=>y>0).Where(y=>y<9))"+suffix){
            OptimizationStages=Enum.GetValues<QueryOptimizationStage>(),IncludePlan=true,CaptureStageReplay=true
        };
        var response=await client.ExecuteAdHocQueryAsync(request);
        Assert.DoesNotContain(response.Diagnostics,item=>item.Severity=="Error");
        var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
        Assert.Equal(request.OptimizationStages,comparison.Executions.Select(execution=>execution.Stage));
        int[] expectedRows=[4,5];
        (long Input,long Output)[] expectedCounts=[(4,3),(6,4),(4,2)];
        if(filtersOutput){
            expectedRows=[4];
            expectedCounts=[(4,3),(6,4),(4,2),(2,1)];
        }
        foreach(var execution in comparison.Executions){
            Assert.Null(execution.ErrorType);
            Assert.Equal(expectedRows,execution.Result!.Rows.Select(row=>row.GetInt32()));
            var graph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,execution.Stage);
            var filters=graph.Nodes.Where(node=>node.Label=="Where").ToArray();
            var region=Assert.Single(execution.Replay!.WhereRegions!);
            Assert.True(region.Complete);
            Assert.Equal(expectedCounts,filters.Select(filter=>{
                var count=Assert.Single(region.Counts,value=>value.NodeId==filter.Id);
                return (count.InputCount,count.OutputCount);
            }));
        }
        var finalGraph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,final);
        var innerFilters=finalGraph.Nodes.Where(node=>node.Label=="Where"&&node.Id.StartsWith("enumerated",StringComparison.Ordinal)).ToArray();
        Assert.Equal(2,innerFilters.Length);
        Assert.All(innerFilters,filter=>Assert.Equal("Where",finalGraph.Code!.Substring(filter.Start!.Value,filter.Length!.Value)));
        Assert.NotEqual(innerFilters[0].Start,innerFilters[1].Start);
        var finalRegion=Assert.Single(comparison.Executions[^1].Replay!.WhereRegions!);
        var selection=new QueryStageWhereSampleRequest(final,finalRegion.PlanKey,finalRegion.InstanceId,innerFilters[1].Id,
            global::Seamless.Execution.QueryProfileWherePort.Rejected);
        var sampled=await client.ExecuteAdHocQueryAsync(request with{OptimizationStages=[final],WhereSample=selection});
        var archive=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(sampled.OptimizationComparison!));
        var restored=Seamless.Management.Components.StageReplayArchive.Read(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archive,ManagementJson.Options));
        var values=Assert.IsType<QueryStageWhereSamples>(restored.Replay.WhereSamples);
        Assert.Equal(innerFilters[1].Id,values.NodeId);
        Assert.Equal(new[]{"9","10"},values.Values.Select(value=>value.Json));
    }

    [Fact]
    public async Task EditorMeasuresTheFiltersAroundADirectArrayJoin(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,LocalOwnerIdentity.Capture().Account(),NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        const QueryOptimizationStage final=QueryOptimizationStage.Final;
        const string join="new[]{1,-1,4,9}.Where(x=>x!=1).Join(new[]{0,1,4,4,9}.Where(y=>y>0),x=>x,y=>y,(x,y)=>x+y)";
        var request=new AdHocQueryRequest("Native",1,join+".Where(sum=>sum>2).ToArray()"){
            OptimizationStages=Enum.GetValues<QueryOptimizationStage>(),IncludePlan=true,CaptureStageReplay=true
        };
        var response=await client.ExecuteAdHocQueryAsync(request);
        Assert.DoesNotContain(response.Diagnostics,item=>item.Severity=="Error");
        var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
        Assert.Equal(request.OptimizationStages,comparison.Executions.Select(execution=>execution.Stage));
        foreach(var execution in comparison.Executions){
            Assert.Null(execution.ErrorType);
            Assert.Equal(new[]{8,8,18},execution.Result!.Rows.Select(row=>row.GetInt32()));
            Assert.Equal(new QueryStageJoinCounts(3,4,3,true),Assert.Single(execution.Replay!.Joins!));
            var graph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,execution.Stage);
            var filters=graph.Nodes.Where(node=>node.Label=="Where").ToArray();
            Assert.Equal(3,filters.Length);
            var region=Assert.Single(execution.Replay.WhereRegions!);
            Assert.True(region.Complete);
            Assert.Equal(new[]{(4L,3L),(5L,4L),(3L,3L)},filters.Select(filter=>{
                var count=Assert.Single(region.Counts,value=>value.NodeId==filter.Id);
                return (count.InputCount,count.OutputCount);
            }));
        }
        var finalGraph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,final);
        var orderedFilters=finalGraph.Nodes.Where(node=>node.Label=="Where").ToArray();
        Assert.All(orderedFilters,filter=>Assert.True(filter.Start.HasValue&&filter.Length>0));
        var finalRegion=Assert.Single(comparison.Executions[^1].Replay!.WhereRegions!);
        var selection=new QueryStageWhereSampleRequest(final,finalRegion.PlanKey,finalRegion.InstanceId,orderedFilters[1].Id,
            global::Seamless.Execution.QueryProfileWherePort.Rejected);
        var sampled=await client.ExecuteAdHocQueryAsync(request with{OptimizationStages=[final],WhereSample=selection});
        var archive=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(sampled.OptimizationComparison!));
        var restored=Seamless.Management.Components.StageReplayArchive.Read(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archive,ManagementJson.Options));
        var values=Assert.IsType<QueryStageWhereSamples>(restored.Replay.WhereSamples);
        Assert.Equal(orderedFilters[1].Id,values.NodeId);
        Assert.Equal("0",Assert.Single(values.Values).Json);

        var failed=await client.ExecuteAdHocQueryAsync(request with{
            Code=join+".Where(sum=>12/(18-sum)>0).ToArray()",OptimizationStages=[final]
        });
        var failedExecution=Assert.Single(failed.OptimizationComparison!.Executions);
        Assert.Equal(typeof(DivideByZeroException).FullName,failedExecution.ErrorType);
        var partial=Assert.Single(failedExecution.Replay!.WhereRegions!);
        Assert.False(partial.Complete);
        var failedGraph=Seamless.Management.Components.OptimizationStageGraphView.Read(failed.OptimizationComparison.Trace!.Value,final);
        var lastFilter=failedGraph.Nodes.Last(node=>node.Label=="Where");
        var partialCount=Assert.Single(partial.Counts,count=>count.NodeId==lastFilter.Id);
        Assert.Equal((2L,2L),(partialCount.InputCount,partialCount.OutputCount));

        var mixed=await client.ExecuteAdHocQueryAsync(request with{
            Code=join+".SelectMany((v,i)=>new[]{v,v+i}.Where(n=>n>0)).Where(n=>n<9).ToArray()"
        });
        Assert.DoesNotContain(mixed.Diagnostics,item=>item.Severity=="Error");
        var mixedComparison=Assert.IsType<QueryOptimizationComparison>(mixed.OptimizationComparison);
        Assert.Equal(request.OptimizationStages,mixedComparison.Executions.Select(execution=>execution.Stage));
        foreach(var execution in mixedComparison.Executions){
            Assert.Null(execution.ErrorType);
            Assert.Equal(new[]{8,8,8},execution.Result!.Rows.Select(row=>row.GetInt32()));
            Assert.Equal(new QueryStageJoinCounts(3,4,3,true),Assert.Single(execution.Replay!.Joins!));
            var graph=Seamless.Management.Components.OptimizationStageGraphView.Read(mixedComparison.Trace!.Value,execution.Stage);
            var filters=graph.Nodes.Where(node=>node.Label=="Where").ToArray();
            Assert.Equal(4,filters.Length);
            var region=Assert.Single(execution.Replay.WhereRegions!);
            Assert.True(region.Complete);
            Assert.Equal(new[]{(4L,3L),(5L,4L),(6L,6L),(6L,3L)},filters.Select(filter=>{
                var count=Assert.Single(region.Counts,value=>value.NodeId==filter.Id);
                return (count.InputCount,count.OutputCount);
            }));
            if(execution.Stage==final){
                var helper=graph.Code!.IndexOf("bool TryGetNext",StringComparison.Ordinal);
                Assert.True(helper>=0);
                Assert.True(filters[0].Start>helper);
                Assert.True(filters[1].Start>helper);
                Assert.True(filters[2].Start<helper);
                Assert.True(filters[3].Start<helper);
            }
        }
    }

    [Theory]
    [InlineData("TakeLast",3,new[]{4,4},5,4,6,6)]
    [InlineData("SkipLast",1,new[]{4,5},5,4,6,4)]
    [InlineData("TakeLast",0,new int[0],0,0,0,0)]
    [InlineData("TakeLast",-1,new int[0],0,0,0,0)]
    public async Task EditorComparesArrayFiltersAcrossPipelineSegments(string operation,int count,int[] expectedRows,
        int sourceInput,int sourceOutput,int innerInput,int innerOutput){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,LocalOwnerIdentity.Capture().Account(),NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        var predicate=count>0?"x=>x!=1":"x=>100/(x-1)!=0";
        var code=$"new[]{{1,-1,4,9,12}}.Where({predicate}).{operation}({count}).SelectMany((x,i)=>new[]{{x,x+i}}.Where(y=>y>0)).Where(y=>y<9).ToArray()";
        var request=new AdHocQueryRequest("Native",1,code){
            OptimizationStages=Enum.GetValues<QueryOptimizationStage>(),IncludePlan=true,CaptureStageReplay=true
        };
        var response=await client.ExecuteAdHocQueryAsync(request);
        Assert.DoesNotContain(response.Diagnostics,item=>item.Severity=="Error");
        var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
        Assert.Equal(request.OptimizationStages,comparison.Executions.Select(execution=>execution.Stage));
        (long Input,long Output)[] expectedCounts=[(sourceInput,sourceOutput),(innerInput,innerOutput),(innerOutput,expectedRows.Length)];
        foreach(var execution in comparison.Executions){
            Assert.Null(execution.ErrorType);
            Assert.Equal(expectedRows,execution.Result!.Rows.Select(row=>row.GetInt32()));
            var graph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,execution.Stage);
            var filters=graph.Nodes.Where(node=>node.Label=="Where").ToArray();
            var region=Assert.Single(execution.Replay!.WhereRegions!);
            Assert.True(region.Complete);
            Assert.Equal(expectedCounts,filters.Select(filter=>{
                var observed=Assert.Single(region.Counts,value=>value.NodeId==filter.Id);
                return (observed.InputCount,observed.OutputCount);
            }));
            if(execution.Stage==QueryOptimizationStage.AfterPipelineOptimization){
                var split=Assert.Single(graph.Nodes,node=>node.Label==operation);
                Assert.Equal($"{operation}<int>",graph.Code!.Substring(split.Start!.Value,split.Length!.Value));
            }
        }
    }

    [Theory]
    [InlineData("OrderBy(x=>x/10).ThenByDescending(x=>x%2)",new[]{"OrderBy","ThenByDescending"},new[]{130,111,152,233,214,226})]
    [InlineData("OrderBy(x=>x/10).OrderBy(x=>x%2)",new[]{"OrderBy","OrderBy"},new[]{220,131,112,153,234,215})]
    public async Task EditorPreservesStableOrderingAcrossPipelineSegments(string ordering,string[] expectedSorts,int[] expectedRows){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,LocalOwnerIdentity.Capture().Account(),NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        var code="new[]{23,13,22,12,21,11,25,15}.Where(x=>x!=12)."+ordering+
            ".SelectMany((x,i)=>new[]{x*10+i}.Where(y=>y>0)).Where(y=>y<235).ToArray()";
        var request=new AdHocQueryRequest("Native",1,code){
            OptimizationStages=Enum.GetValues<QueryOptimizationStage>(),IncludePlan=true,CaptureStageReplay=true
        };
        var response=await client.ExecuteAdHocQueryAsync(request);
        Assert.DoesNotContain(response.Diagnostics,item=>item.Severity=="Error");
        var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
        Assert.Equal(request.OptimizationStages,comparison.Executions.Select(execution=>execution.Stage));
        foreach(var execution in comparison.Executions){
            Assert.Null(execution.ErrorType);
            Assert.Equal(expectedRows,execution.Result!.Rows.Select(row=>row.GetInt32()));
            var graph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,execution.Stage);
            var filters=graph.Nodes.Where(node=>node.Label=="Where").ToArray();
            var region=Assert.Single(execution.Replay!.WhereRegions!);
            Assert.True(region.Complete);
            Assert.Equal(new[]{(8L,7L),(7L,7L),(7L,6L)},filters.Select(filter=>{
                var observed=Assert.Single(region.Counts,value=>value.NodeId==filter.Id);
                return (observed.InputCount,observed.OutputCount);
            }));
            if(execution.Stage==QueryOptimizationStage.AfterPipelineOptimization){
                var sorts=graph.Nodes.Where(node=>expectedSorts.Contains(node.Label,StringComparer.Ordinal)).ToArray();
                Assert.Equal(expectedSorts,sorts.Select(node=>node.Label));
                Assert.Contains(sorts[0].Id,sorts[1].Inputs);
                Assert.All(sorts,sort=>Assert.Equal($"{sort.Label}<int,int>",graph.Code!.Substring(sort.Start!.Value,sort.Length!.Value)));
            }else if(execution.Stage==QueryOptimizationStage.Final){
                var sorts=graph.Nodes.Where(node=>expectedSorts.Contains(node.Label,StringComparer.Ordinal)).ToArray();
                Assert.Equal(expectedSorts,sorts.Select(node=>node.Label));
                Assert.All(sorts,sort=>Assert.True(sort.Start.HasValue&&sort.Length>0));
                var generated=Assert.IsType<string>(graph.Code);
                Assert.Contains("/10",generated.Substring(sorts[0].Start!.Value,sorts[0].Length!.Value),StringComparison.Ordinal);
                Assert.Contains("%2",generated.Substring(sorts[1].Start!.Value,sorts[1].Length!.Value),StringComparison.Ordinal);
                Assert.NotEqual(sorts[0].Start,sorts[1].Start);
                Assert.Contains("return left.CompareTo(right);",generated,StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [InlineData("ToArray()")]
    [InlineData("ToList()")]
    public async Task EditorMapsTheKeysAndLimitOfDirectTopK(string terminal){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,LocalOwnerIdentity.Capture().Account(),NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        var code="new[]{23,13,22,12,21,11,25,15}.Where(x=>x!=12).OrderBy(x=>x/10).ThenByDescending(x=>x%2).Take(2)."+terminal;
        var request=new AdHocQueryRequest("Native",1,code){
            OptimizationStages=Enum.GetValues<QueryOptimizationStage>(),IncludePlan=true,CaptureStageReplay=true
        };
        var response=await client.ExecuteAdHocQueryAsync(request);
        Assert.DoesNotContain(response.Diagnostics,item=>item.Severity=="Error");
        var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
        Assert.Equal(request.OptimizationStages,comparison.Executions.Select(execution=>execution.Stage));
        foreach(var execution in comparison.Executions){
            Assert.Null(execution.ErrorType);
            Assert.Equal(new[]{13,11},execution.Result!.Rows.Select(row=>row.GetInt32()));
            var stageGraph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,execution.Stage);
            var where=Assert.Single(stageGraph.Nodes,node=>node.Label=="Where");
            var replay=Assert.IsType<QueryOptimizationReplay>(execution.Replay);
            var region=Assert.Single(replay.WhereRegions!);
            Assert.True(region.Complete);
            Assert.Equal(new ObjectExecutionWhereCount(where.Id,8,7),Assert.Single(region.Counts));
            Assert.Null(replay.WhereSamples);
        }
        const QueryOptimizationStage final=QueryOptimizationStage.Final;
        var graph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,final);
        var body=Assert.IsType<string>(graph.Code);
        Assert.Contains("Math.Min(takeCap,",body,StringComparison.Ordinal);
        var materialization=terminal[..^2];
        var expected=new[]{("OrderBy","=rawItem/10"),("ThenByDescending","=rawItem%2"),("Take","takeCap=2"),
            (materialization,materialization=="ToList"?".Add(":"[pipelineI]=")};
        var starts=new HashSet<int>();
        foreach(var (label,keyword) in expected){
            var node=Assert.Single(graph.Nodes,item=>item.Label==label);
            Assert.True(node.Start.HasValue&&node.Length>0);
            Assert.True(starts.Add(node.Start.Value));
            var codeForNode=body.Substring(node.Start.Value,node.Length!.Value);
            Assert.Contains(keyword,codeForNode,StringComparison.Ordinal);
            Assert.DoesNotContain("//",codeForNode,StringComparison.Ordinal);
            Assert.EndsWith(";",codeForNode,StringComparison.Ordinal);
        }

        var finalRegion=Assert.Single(comparison.Executions[^1].Replay!.WhereRegions!);
        var finalReplay=comparison.Executions[^1].Replay!;
        var flows=Assert.Single(finalReplay.OperatorRegions!);
        var ordered=Assert.Single(flows.Flows,flow=>flows.Labels[flow.NodeId]=="ThenByDescending");
        var limited=Assert.Single(flows.Flows,flow=>flows.Labels[flow.NodeId]=="Take");
        var stored=Assert.Single(flows.Flows,flow=>flows.Labels[flow.NodeId]==materialization);
        Assert.DoesNotContain(flows.Labels.Values,label=>label=="OrderBy");
        Assert.Equal((7,2),(ordered.InputTicks.Length,ordered.OutputTicks.Length));
        Assert.Equal((2,2),(limited.InputTicks.Length,limited.OutputTicks.Length));
        Assert.Equal((2,2),(stored.InputTicks.Length,stored.OutputTicks.Length));
        var intoStore=Assert.Single(stored.Incoming!);
        Assert.Equal(limited.NodeId,intoStore.SourceNodeId);
        Assert.Equal(stored.InputTicks,intoStore.Ticks);
        Assert.All(stored.InputTicks.Zip(limited.OutputTicks),pair=>Assert.True(pair.Second<=pair.First));
        Assert.All(stored.OutputTicks.Zip(stored.InputTicks),pair=>Assert.True(pair.Second<=pair.First));
        var transfer=Assert.Single(limited.Incoming!);
        Assert.Equal(ordered.NodeId,transfer.SourceNodeId);
        Assert.Equal(limited.InputTicks,transfer.Ticks);
        Assert.All(limited.InputTicks.Zip(ordered.OutputTicks),pair=>Assert.True(pair.Second<=pair.First));
        Assert.All(flows.Flows,flow=>Assert.True(flow.Complete));
        var nodeId=Assert.Single(finalRegion.Counts).NodeId;
        var selected=new QueryStageWhereSampleRequest(final,finalRegion.PlanKey,finalRegion.InstanceId,nodeId,
            global::Seamless.Execution.QueryProfileWherePort.Rejected);
        var sampled=await client.ExecuteAdHocQueryAsync(request with{OptimizationStages=[final],WhereSample=selected});
        var saved=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(sampled.OptimizationComparison!));
        var restored=Seamless.Management.Components.StageReplayArchive.Read(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(saved,ManagementJson.Options));
        var values=Assert.IsType<QueryStageWhereSamples>(restored.Replay.WhereSamples);
        Assert.Equal(nodeId,values.NodeId);
        Assert.Equal("12",Assert.Single(values.Values).Json);
        var restoredTake=Assert.Single(Assert.Single(restored.Replay.OperatorRegions!).Flows,flow=>flow.NodeId==limited.NodeId);
        var restoredStore=Assert.Single(Assert.Single(restored.Replay.OperatorRegions!).Flows,flow=>flow.NodeId==stored.NodeId);
        Assert.Equal(ordered.NodeId,Assert.Single(restoredTake.Incoming!).SourceNodeId);
        Assert.Equal(restoredTake.InputTicks,Assert.Single(restoredTake.Incoming!).Ticks);
        Assert.Equal(2,restoredTake.OutputTicks.Length);
        Assert.Equal(limited.NodeId,Assert.Single(restoredStore.Incoming!).SourceNodeId);
        Assert.Equal(2,restoredStore.OutputTicks.Length);

        var singleKey=await client.ExecuteAdHocQueryAsync(request with{
            Code="new[]{3,1,2}.OrderBy(x=>x).Take(2)."+terminal,OptimizationStages=[final]
        });
        var singleKeyStage=Assert.Single(singleKey.OptimizationComparison!.Executions);
        Assert.Null(singleKeyStage.ErrorType);
        Assert.Equal(new[]{1,2},singleKeyStage.Result!.Rows.Select(row=>row.GetInt32()));
        var singleKeyFlows=Assert.Single(singleKeyStage.Replay!.OperatorRegions!);
        var primary=Assert.Single(singleKeyFlows.Flows,flow=>singleKeyFlows.Labels[flow.NodeId]=="OrderBy");
        var primaryLimit=Assert.Single(singleKeyFlows.Flows,flow=>singleKeyFlows.Labels[flow.NodeId]=="Take");
        Assert.Equal((3,2),(primary.InputTicks.Length,primary.OutputTicks.Length));
        Assert.Equal((2,2),(primaryLimit.InputTicks.Length,primaryLimit.OutputTicks.Length));
        Assert.Equal(primary.NodeId,Assert.Single(primaryLimit.Incoming!).SourceNodeId);

        var longScan=await client.ExecuteAdHocQueryAsync(request with{
            Code="new[]{"+string.Join(",",Enumerable.Range(1,32).Reverse())+"}.OrderBy(x=>x).Take(12)."+terminal,
            OptimizationStages=[final]
        });
        var longStage=Assert.Single(longScan.OptimizationComparison!.Executions);
        Assert.Null(longStage.ErrorType);
        Assert.Equal(Enumerable.Range(1,12),longStage.Result!.Rows.Select(row=>row.GetInt32()));
        var longFlows=Assert.Single(longStage.Replay!.OperatorRegions!);
        var longOrder=Assert.Single(longFlows.Flows,flow=>longFlows.Labels[flow.NodeId]=="OrderBy");
        var longLimit=Assert.Single(longFlows.Flows,flow=>longFlows.Labels[flow.NodeId]=="Take");
        Assert.False(longOrder.Complete);
        Assert.Equal((8,8),(longOrder.InputTicks.Length,longOrder.OutputTicks.Length));
        Assert.Equal((8,8),(longLimit.InputTicks.Length,longLimit.OutputTicks.Length));
        Assert.Equal(longOrder.NodeId,Assert.Single(longLimit.Incoming!).SourceNodeId);
        var longTotals=Assert.IsType<Dictionary<string,QueryStageOperatorTotals>>(longFlows.Totals);
        Assert.Equal((32L,12L),(longTotals[longOrder.NodeId].Input,longTotals[longOrder.NodeId].Output));
        var takeTotal=longTotals[longLimit.NodeId];
        Assert.Equal((12L,12L),(takeTotal.Input,takeTotal.Output));
        Assert.Equal(12,Assert.Single(takeTotal.Incoming!).Value);
        var longStore=Assert.Single(longFlows.Flows,flow=>longFlows.Labels[flow.NodeId]==materialization);
        Assert.Equal((8,8),(longStore.InputTicks.Length,longStore.OutputTicks.Length));
        var storeTotal=longTotals[longStore.NodeId];
        Assert.Equal((12L,12L),(storeTotal.Input,storeTotal.Output));
        Assert.Equal(12,storeTotal.Incoming![longLimit.NodeId]);
        var longFile=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(longScan.OptimizationComparison));
        byte[] SerializeRegion(QueryStageOperatorRegion updated)=>
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(longFile with{Replay=longFile.Replay with{OperatorRegions=[updated]}},ManagementJson.Options);
        var savedRegion=Assert.Single(Seamless.Management.Components.StageReplayArchive.Read(SerializeRegion(longFlows)).Replay.OperatorRegions!);
        Assert.Equal(32,savedRegion.Totals![longOrder.NodeId].Input);
        Assert.Equal(12,savedRegion.Totals[longLimit.NodeId].Incoming![longOrder.NodeId]);
        Assert.Equal(12,savedRegion.Totals[longStore.NodeId].Incoming![longLimit.NodeId]);
        Assert.Null(Assert.Single(Seamless.Management.Components.StageReplayArchive.Read(SerializeRegion(longFlows with{Totals=null})).Replay.OperatorRegions!).Totals);
        var invalidTotals=new Dictionary<string,QueryStageOperatorTotals>(longTotals){
            [longLimit.NodeId]=takeTotal with{Input=11}
        };
        Assert.Throws<InvalidDataException>(()=>Seamless.Management.Components.StageReplayArchive.Read(SerializeRegion(longFlows with{Totals=invalidTotals})));
        invalidTotals[longLimit.NodeId]=takeTotal with{Output=7};
        Assert.Throws<InvalidDataException>(()=>Seamless.Management.Components.StageReplayArchive.Read(SerializeRegion(longFlows with{Totals=invalidTotals})));

        var exceptionalCode=code.Replace("x!=12","120/(x-12)>0",StringComparison.Ordinal);
        var empty=await client.ExecuteAdHocQueryAsync(request with{
            Code=exceptionalCode.Replace("Take(2)","Take(new[]{0}[0])",StringComparison.Ordinal),OptimizationStages=[final]
        });
        var emptyStage=Assert.Single(empty.OptimizationComparison!.Executions);
        Assert.Null(emptyStage.ErrorType);
        Assert.Empty(emptyStage.Result!.Rows);
        var emptyRegion=Assert.Single(emptyStage.Replay!.WhereRegions!);
        Assert.Null(emptyStage.Replay.OperatorRegions);
        Assert.True(emptyRegion.Complete);
        var noDecisions=Assert.Single(emptyRegion.Counts);
        Assert.Equal((0L,0L),(noDecisions.InputCount,noDecisions.OutputCount));

        var failing=await client.ExecuteAdHocQueryAsync(request with{Code=exceptionalCode,OptimizationStages=[final]});
        var failure=Assert.Single(failing.OptimizationComparison!.Executions);
        Assert.Equal(typeof(DivideByZeroException).FullName,failure.ErrorType);
        var partial=Assert.Single(failure.Replay!.WhereRegions!);
        Assert.False(partial.Complete);
        var completed=Assert.Single(partial.Counts);
        Assert.Equal((3L,3L),(completed.InputCount,completed.OutputCount));
        var stoppedFlows=Assert.Single(failure.Replay.OperatorRegions!);
        var partialOrder=Assert.Single(stoppedFlows.Flows,flow=>stoppedFlows.Labels[flow.NodeId]=="ThenByDescending");
        Assert.Equal(new QueryStageOperatorTotals(3,0),stoppedFlows.Totals![partialOrder.NodeId]);
        Assert.False(partialOrder.Complete);
        Assert.Equal(3,partialOrder.InputTicks.Length);
        Assert.Empty(partialOrder.OutputTicks);
        Assert.DoesNotContain(stoppedFlows.Labels.Values,label=>label=="Take");

        var throwingProjection=await client.ExecuteAdHocQueryAsync(request with{
            Code="new[]{3,1,2}.OrderBy(x=>x).Take(3).Select(x=>120/(x-2))."+terminal,OptimizationStages=[final]
        });
        Assert.DoesNotContain(throwingProjection.Diagnostics,item=>item.Severity=="Error");
        var throwingStage=Assert.Single(throwingProjection.OptimizationComparison!.Executions);
        Assert.Equal(typeof(DivideByZeroException).FullName,throwingStage.ErrorType);
        var throwingFlows=Assert.Single(throwingStage.Replay!.OperatorRegions!);
        var partialStore=Assert.Single(throwingFlows.Flows,flow=>throwingFlows.Labels[flow.NodeId]==materialization);
        var partialSelect=Assert.Single(throwingFlows.Flows,flow=>throwingFlows.Labels[flow.NodeId]=="Select");
        var partialTake=Assert.Single(throwingFlows.Flows,flow=>throwingFlows.Labels[flow.NodeId]=="Take");
        Assert.False(partialStore.Complete);
        Assert.False(partialSelect.Complete);
        Assert.Equal((2,1),(partialSelect.InputTicks.Length,partialSelect.OutputTicks.Length));
        Assert.Equal(partialTake.NodeId,Assert.Single(partialSelect.Incoming!).SourceNodeId);
        var partialSelectTotal=throwingFlows.Totals![partialSelect.NodeId];
        Assert.Equal((2L,1L),(partialSelectTotal.Input,partialSelectTotal.Output));
        Assert.Equal(2,partialSelectTotal.Incoming![partialTake.NodeId]);
        Assert.Equal(partialSelect.NodeId,Assert.Single(partialStore.Incoming!).SourceNodeId);
        var partialStoreTotal=throwingFlows.Totals[partialStore.NodeId];
        Assert.Equal((1L,1L),(partialStoreTotal.Input,partialStoreTotal.Output));
        Assert.Equal(1,partialStoreTotal.Incoming![partialSelect.NodeId]);

        var projected=await client.ExecuteAdHocQueryAsync(request with{
            Code="new[]{3,1,2}.OrderBy(x=>x).Select(x=>x*2).Take(2)."+terminal
        });
        var projectedComparison=Assert.IsType<QueryOptimizationComparison>(projected.OptimizationComparison);
        Assert.Equal(request.OptimizationStages,projectedComparison.Executions.Select(execution=>execution.Stage));
        Assert.All(projectedComparison.Executions,execution=>{
            Assert.Null(execution.ErrorType);
            Assert.Equal(new[]{2,4},execution.Result!.Rows.Select(row=>row.GetInt32()));
        });
        var projectedFlows=Assert.Single(projectedComparison.Executions[^1].Replay!.OperatorRegions!);
        var projectedOrder=Assert.Single(projectedFlows.Flows,flow=>projectedFlows.Labels[flow.NodeId]=="OrderBy");
        var projectedSelect=Assert.Single(projectedFlows.Flows,flow=>projectedFlows.Labels[flow.NodeId]=="Select");
        var projectedTake=Assert.Single(projectedFlows.Flows,flow=>projectedFlows.Labels[flow.NodeId]=="Take");
        Assert.Equal((2,2),(projectedSelect.InputTicks.Length,projectedSelect.OutputTicks.Length));
        Assert.Equal(projectedOrder.NodeId,Assert.Single(projectedSelect.Incoming!).SourceNodeId);
        Assert.Equal(projectedSelect.NodeId,Assert.Single(projectedTake.Incoming!).SourceNodeId);
        var projectedGraph=Seamless.Management.Components.OptimizationStageGraphView.Read(projectedComparison.Trace!.Value,final);
        var projectedCode=Assert.Single(projectedGraph.Nodes,node=>node.Id==projectedSelect.NodeId);
        Assert.True(projectedCode.Start.HasValue&&projectedCode.Length>0);
        Assert.Contains("*2",projectedGraph.Code!.Substring(projectedCode.Start!.Value,projectedCode.Length!.Value),StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublishedFunctionSamplesItsProjectionOnTheNamedRoute(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var owner=LocalOwnerIdentity.Capture().Account();
        const string database="OperatorSamplesDb",definitionId="operator-samples";
        var definition=Designer.Empty(definitionId,database);
        definition=Designer.Apply(definition,new("Items","Sales",[new("Id","int",true)],[]));
        definition=Designer.ApplyQuery(definition,new("TopValues","Sales",DatabaseQueryKind.ScalarFunction,[],[new("limit","int")],"int[]",
            "return new[]{6,3,2,1,5,(int)q.Items.Count}.OrderBy(x=>x).Take(limit).Select(x=>x+100).ToArray();"));
        var source=string.Join(",",Enumerable.Range(1,40));
        definition=Designer.ApplyQuery(definition,new("FilteredTotal","Sales",DatabaseQueryKind.ScalarFunction,[],[],"int",
            $"return new[]{{{source},(int)q.Items.Count}}.Where(x=>x>30).Select(x=>x*2).Sum();"));
        definition=Designer.ApplyQuery(definition,new("ProjectionThenFilter","Sales",DatabaseQueryKind.ScalarFunction,[],[],"int",
            $"return new[]{{{source},(int)q.Items.Count}}.Where(x=>x>0).Select(x=>x*2).Where(x=>x>60).Sum();"));
        NativeWorkflow.Publish(service,owner,definition);
        await service.CommitRowsAsync(owner,new(database,1,Guid.NewGuid(),Enumerable.Range(1,4)
            .Select(id=>new TableRowChange("Sales.Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=id}))).ToArray()));
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        const QueryOptimizationStage final=QueryOptimizationStage.Final;
        var request=new FunctionExecutionRequest(new(FunctionOrigin.DatabaseMember,"db:"+definitionId,definitionId,"Sales.TopValues"),
            [ManagementJson.Element(5)],ExpectedVersion:1){
            OptimizationStages=Enum.GetValues<QueryOptimizationStage>(),CaptureStageReplay=true,IncludeOptimizationCode=true
        };
        var response=await client.ExecuteFunctionAsync(request);
        var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
        Assert.Equal(request.OptimizationStages,comparison.Executions.Select(execution=>execution.Stage));
        Assert.All(comparison.Executions,execution=>{
            Assert.True(execution.UnavailableReason is null,execution.Stage+": "+execution.UnavailableReason);
            Assert.Null(execution.ErrorType);
            Assert.Equal(new[]{101,102,103,104,105},execution.Result!.Value!.Value.EnumerateArray().Select(row=>row.GetInt32()));
        });
        var replay=Assert.IsType<QueryOptimizationReplay>(comparison.Executions[^1].Replay);
        Assert.Null(replay.OperatorSamples);
        var region=Assert.Single(Assert.IsType<QueryStageOperatorRegion[]>(replay.OperatorRegions));
        var select=Assert.Single(region.Flows,flow=>region.Labels[flow.NodeId]=="Select");
        Assert.Equal(select.NodeId,Assert.Single(Assert.IsType<string[]>(region.SampleableNodes)));
        var graph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,final);
        var node=Assert.Single(graph.Nodes,item=>item.Id==select.NodeId);
        Assert.True(node.Start.HasValue&&node.Length>0);
        Assert.Contains("+100",graph.Code!.Substring(node.Start.Value,node.Length!.Value),StringComparison.Ordinal);
        var selected=request with{
            OptimizationStages=[final],
            OperatorSample=new(final,select.PlanKey,region.InstanceId,select.NodeId,Output:true)
        };
        var sampled=Assert.IsType<QueryOptimizationComparison>((await client.ExecuteFunctionAsync(selected)).OptimizationComparison);
        Assert.Equal(comparison.ArtifactHash,sampled.ArtifactHash);
        var sampledStage=Assert.Single(sampled.Executions);
        var values=Assert.IsType<QueryStageOperatorSamples>(sampledStage.Replay!.OperatorSamples);
        Assert.Equal(new[]{"101","102","103"},values.Values.Select(value=>value.Json));
        var archived=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(sampled));
        var restored=Seamless.Management.Components.StageReplayArchive.Read(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archived,ManagementJson.Options));
        Assert.Equal(values.Values,restored.Replay.OperatorSamples!.Values);
        var executor=new UserAccount("executor","",[new(database,ManagementPermission.View|ManagementPermission.ReadRows|ManagementPermission.Execute)]);
        foreach(var earlier in comparison.Executions.Take(2)){
            var earlierReplay=Assert.IsType<QueryOptimizationReplay>(earlier.Replay);
            Assert.Null(earlierReplay.OperatorSamples);
            var earlierRegion=Assert.Single(Assert.IsType<QueryStageOperatorRegion[]>(earlierReplay.OperatorRegions));
            var earlierSelect=Assert.Single(earlierRegion.Flows,flow=>earlierRegion.Labels[flow.NodeId]=="Select");
            Assert.Equal(earlierSelect.NodeId,Assert.Single(Assert.IsType<string[]>(earlierRegion.SampleableNodes)));
            var earlierGraph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace.Value,earlier.Stage);
            var earlierNode=Assert.Single(earlierGraph.Nodes,item=>item.Id==earlierSelect.NodeId);
            Assert.Equal("Select",earlierGraph.Code!.Substring(earlierNode.Start!.Value,earlierNode.Length!.Value));
            var earlierRequest=request with{
                OptimizationStages=[earlier.Stage],
                OperatorSample=new(earlier.Stage,earlierSelect.PlanKey,earlierRegion.InstanceId,earlierSelect.NodeId,Output:false)
            };
            var earlierResult=Assert.IsType<QueryOptimizationComparison>((await client.ExecuteFunctionAsync(earlierRequest)).OptimizationComparison);
            Assert.Equal(comparison.ArtifactHash,earlierResult.ArtifactHash);
            var earlierValues=Assert.IsType<QueryStageOperatorSamples>(Assert.Single(earlierResult.Executions).Replay!.OperatorSamples);
            Assert.Equal(new[]{"1","2","3"},earlierValues.Values.Select(value=>value.Json));
        }
        var withoutSource=await service.ExecuteFunctionAsync(executor,request with{
            CaptureStageReplay=false,IncludeOptimizationCode=false,OptimizationStages=[QueryOptimizationStage.Original]
        });
        Assert.NotNull(Assert.Single(withoutSource.OptimizationComparison!.Executions).Result);
        var denied=await Assert.ThrowsAsync<ManagementException>(()=>service.ExecuteFunctionAsync(executor,selected));
        Assert.Equal("Permission",denied.Code);

        var direct=new FunctionExecutionRequest(new(FunctionOrigin.DatabaseMember,"db:"+definitionId,definitionId,"Sales.FilteredTotal"),
            [],ExpectedVersion:1){OptimizationStages=[final],CaptureStageReplay=true,IncludeOptimizationCode=true};
        var directComparison=Assert.IsType<QueryOptimizationComparison>((await client.ExecuteFunctionAsync(direct)).OptimizationComparison);
        var directExecution=Assert.Single(directComparison.Executions);
        Assert.Equal(710,directExecution.Result!.Value!.Value.GetInt32());
        var directRegion=Assert.Single(Assert.IsType<QueryStageOperatorRegion[]>(directExecution.Replay!.OperatorRegions));
        var directSelect=Assert.Single(directRegion.Flows,flow=>directRegion.Labels[flow.NodeId]=="Select");
        Assert.Contains(directSelect.NodeId,directRegion.SampleableNodes??[]);
        Assert.Equal(10,directRegion.Totals![directSelect.NodeId].Output);
        var directSample=new QueryStageOperatorSampleRequest(final,directSelect.PlanKey,directRegion.InstanceId,directSelect.NodeId,Output:true);
        var directResult=Assert.IsType<QueryOptimizationComparison>((await client.ExecuteFunctionAsync(direct with{OperatorSample=directSample})).OptimizationComparison);
        Assert.Equal(directComparison.ArtifactHash,directResult.ArtifactHash);
        var directValues=Assert.IsType<QueryStageOperatorSamples>(Assert.Single(directResult.Executions).Replay!.OperatorSamples);
        Assert.Equal(new[]{"62","64","66"},directValues.Values.Select(value=>value.Json));

        var chained=new FunctionExecutionRequest(new(FunctionOrigin.DatabaseMember,"db:"+definitionId,definitionId,"Sales.ProjectionThenFilter"),
            [],ExpectedVersion:1){OptimizationStages=[QueryOptimizationStage.Original],CaptureStageReplay=true,IncludeOptimizationCode=true};
        var chainedComparison=Assert.IsType<QueryOptimizationComparison>((await client.ExecuteFunctionAsync(chained)).OptimizationComparison);
        var chainedExecution=Assert.Single(chainedComparison.Executions);
        Assert.Equal(710,chainedExecution.Result!.Value!.Value.GetInt32());
        var chainedRegion=Assert.Single(chainedExecution.Replay!.OperatorRegions!);
        var chainedSelect=Assert.Single(chainedRegion.Flows,flow=>chainedRegion.Labels[flow.NodeId]=="Select");
        var chainedWhere=Assert.Single(chainedRegion.Flows,flow=>flow.Incoming?.Any(edge=>edge.SourceNodeId==chainedSelect.NodeId)==true);
        Assert.Equal("Where",chainedRegion.Labels[chainedWhere.NodeId]);
        var chainedEdge=Assert.Single(chainedWhere.Incoming!);
        Assert.Equal(8,chainedEdge.Ticks.Length);
        Assert.Equal(41,chainedRegion.Totals![chainedWhere.NodeId].Incoming![chainedSelect.NodeId]);
        Assert.False(chainedWhere.Complete);
    }

    [Fact]
    public async Task EditorSamplesOnlyTheSelectedProjectionPort(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,LocalOwnerIdentity.Capture().Account(),NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        const QueryOptimizationStage final=QueryOptimizationStage.Final;
        var request=new AdHocQueryRequest("Native",1,"new[]{6,3,2,1,5,4}.OrderBy(x=>x).Take(5).Select(x=>x+100).ToList()"){
            OptimizationStages=[final],IncludePlan=true,CaptureStageReplay=true
        };
        var initial=await client.ExecuteAdHocQueryAsync(request);
        Assert.DoesNotContain(initial.Diagnostics,item=>item.Severity=="Error");
        var initialExecution=Assert.Single(initial.OptimizationComparison!.Executions);
        Assert.Null(initialExecution.ErrorType);
        Assert.Null(initialExecution.Replay!.OperatorSamples);
        var initialRegion=Assert.Single(initialExecution.Replay.OperatorRegions!);
        var select=Assert.Single(initialRegion.Flows,flow=>initialRegion.Labels[flow.NodeId]=="Select");
        Assert.Equal(select.NodeId,Assert.Single(initialRegion.SampleableNodes!));
        var target=new QueryStageOperatorSampleRequest(final,select.PlanKey,initialRegion.InstanceId,select.NodeId,Output:true);
        foreach(var output in new[]{true,false}){
            var response=await client.ExecuteAdHocQueryAsync(request with{OperatorSample=target with{Output=output}});
            var comparison=response.OptimizationComparison!;
            var execution=Assert.Single(comparison.Executions);
            Assert.Null(execution.ErrorType);
            Assert.Equal(new[]{101,102,103,104,105},execution.Result!.Rows.Select(row=>row.GetInt32()));
            var replay=Assert.IsType<QueryOptimizationReplay>(execution.Replay);
            var samples=Assert.IsType<QueryStageOperatorSamples>(replay.OperatorSamples);
            Assert.Equal(output,samples.Output);
            Assert.Equal(output?new[]{"101","102","103"}:new[]{"1","2","3"},samples.Values.Select(value=>value.Json));
            Assert.Null(replay.WhereSamples);
            Assert.Null(replay.JoinSamples);
            var measured=Assert.Single(Assert.Single(replay.OperatorRegions!).Flows,flow=>flow.NodeId==select.NodeId);
            Assert.Equal((output?measured.OutputTicks:measured.InputTicks).Take(3),samples.Values.Select(value=>value.Ticks));
            var archive=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(comparison));
            byte[] Serialize(QueryStageOperatorSamples value)=>System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                archive with{Replay=archive.Replay with{OperatorSamples=value}},ManagementJson.Options);
            var restored=Seamless.Management.Components.StageReplayArchive.Read(Serialize(samples));
            Assert.Equal(samples.Values,restored.Replay.OperatorSamples!.Values);
            var altered=samples with{Values=[samples.Values[0] with{Ticks=samples.Values[0].Ticks+1},..samples.Values.Skip(1)]};
            Assert.Throws<InvalidDataException>(()=>Seamless.Management.Components.StageReplayArchive.Read(Serialize(altered)));
        }
        var stale=await client.ExecuteAdHocQueryAsync(request with{OperatorSample=target with{PlanKey=new string('0',64)}});
        Assert.Null(Assert.Single(stale.OptimizationComparison!.Executions).Replay!.OperatorSamples);
        var disabled=await Assert.ThrowsAsync<ManagementException>(()=>client.ExecuteAdHocQueryAsync(request with{OperatorSample=target,CaptureStageReplay=false}));
        Assert.Equal("InvalidRequest",disabled.Code);
        const QueryOptimizationStage pipeline=QueryOptimizationStage.AfterPipelineOptimization;
        var normalizedRequest=request with{
            Code="new[]{"+string.Join(",",Enumerable.Repeat(0,28))+",6,3,2,1,5,4}.Where(x=>x>0).OrderBy(x=>x).Take(5).Select(x=>x+100).ToList()",
            OptimizationStages=[pipeline]
        };
        var normalized=Assert.Single((await client.ExecuteAdHocQueryAsync(normalizedRequest)).OptimizationComparison!.Executions);
        var normalizedRegion=Assert.Single(normalized.Replay!.OperatorRegions!);
        Assert.Equal(34,Assert.Single(Assert.Single(normalized.Replay.WhereRegions!).Counts).InputCount);
        var normalizedSelect=Assert.Single(normalizedRegion.Flows,flow=>normalizedRegion.Labels[flow.NodeId]=="Select");
        Assert.Empty(normalizedSelect.Incoming??[]);
        var normalizedSample=new QueryStageOperatorSampleRequest(pipeline,normalizedSelect.PlanKey,normalizedRegion.InstanceId,normalizedSelect.NodeId,Output:false);
        var normalizedExecution=Assert.Single((await client.ExecuteAdHocQueryAsync(normalizedRequest with{OperatorSample=normalizedSample})).OptimizationComparison!.Executions);
        var normalizedValues=Assert.IsType<QueryStageOperatorSamples>(normalizedExecution.Replay!.OperatorSamples);
        Assert.Equal(new[]{"1","2","3"},normalizedValues.Values.Select(value=>value.Json));
    }

    [Theory]
    [InlineData(QueryOptimizationStage.Original)]
    [InlineData(QueryOptimizationStage.AfterLogicalOptimization)]
    public async Task EditorSamplesTheProjectionBeforeAndAfterLogicalFusion(QueryOptimizationStage stage){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,LocalOwnerIdentity.Capture().Account(),NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        var request=new AdHocQueryRequest("Native",1,"new[]{10,4,-1,7}.Select(x=>x+1).Select(x=>x*2).ToArray()"){
            OptimizationStages=[stage],IncludePlan=true,CaptureStageReplay=true
        };
        var initial=await client.ExecuteAdHocQueryAsync(request);
        Assert.DoesNotContain(initial.Diagnostics,item=>item.Severity=="Error");
        var comparison=Assert.IsType<QueryOptimizationComparison>(initial.OptimizationComparison);
        var execution=Assert.Single(comparison.Executions);
        Assert.Null(execution.ErrorType);
        Assert.Equal(new[]{22,10,0,16},execution.Result!.Rows.Select(value=>value.GetInt32()));
        Assert.Null(execution.Replay!.OperatorSamples);
        var graph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,stage);
        var projections=graph.Nodes.Where(node=>node.Label=="Select").ToArray();
        var before=stage==QueryOptimizationStage.Original;
        Assert.Equal(before?2:1,projections.Length);
        var region=Assert.Single(Assert.IsType<QueryStageOperatorRegion[]>(execution.Replay.OperatorRegions));
        Assert.Equal(projections.Select(node=>node.Id),region.SampleableNodes);
        var node=projections[0];
        var flow=Assert.Single(region.Flows,item=>item.NodeId==node.Id);
        if(before){
            var next=Assert.Single(region.Flows,item=>item.NodeId==projections[1].Id);
            Assert.Equal(node.Id,Assert.Single(next.Incoming!).SourceNodeId);
        }
        var sample=new QueryStageOperatorSampleRequest(stage,flow.PlanKey,region.InstanceId,node.Id,Output:true);
        var sampled=await client.ExecuteAdHocQueryAsync(request with{OperatorSample=sample});
        var result=Assert.IsType<QueryOptimizationComparison>(sampled.OptimizationComparison);
        var replay=Assert.Single(result.Executions).Replay!;
        var values=Assert.IsType<QueryStageOperatorSamples>(replay.OperatorSamples);
        Assert.Equal(before?new[]{"11","5","0"}:new[]{"22","10","0"},values.Values.Select(value=>value.Json));
        var archive=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(result));
        var restored=Seamless.Management.Components.StageReplayArchive.Read(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archive,ManagementJson.Options));
        Assert.Equal(values.Values,restored.Replay.OperatorSamples!.Values);
        if(before){
            var second=await client.ExecuteAdHocQueryAsync(request with{OperatorSample=sample with{NodeId=projections[1].Id}});
            var secondExecution=Assert.Single(Assert.IsType<QueryOptimizationComparison>(second.OptimizationComparison).Executions);
            var secondValues=Assert.IsType<QueryStageOperatorSamples>(secondExecution.Replay!.OperatorSamples);
            Assert.Equal(projections[1].Id,secondValues.NodeId);
            Assert.Equal(new[]{"22","10","0"},secondValues.Values.Select(value=>value.Json));
        }
    }

    [Theory]
    [InlineData("x=>x==0?throw null!:(byte)7",2,1)]
    [InlineData("x=>throw null!",1,0)]
    public async Task EditorKeepsTheProjectionConversionAndExceptionWhenRecording(string selector,int inputs,int outputs){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,LocalOwnerIdentity.Capture().Account(),NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        QueryOptimizationStage[] stages=[QueryOptimizationStage.Original,QueryOptimizationStage.AfterLogicalOptimization];
        var request=new AdHocQueryRequest("Native",1,$"new[]{{1,0,2}}.Select<int,byte>({selector}).ToArray()"){
            OptimizationStages=stages,IncludePlan=true,CaptureStageReplay=true
        };
        var response=await client.ExecuteAdHocQueryAsync(request);
        Assert.DoesNotContain(response.Diagnostics,item=>item.Severity=="Error");
        var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
        Assert.Equal(stages,comparison.Executions.Select(execution=>execution.Stage));
        foreach(var execution in comparison.Executions){
            Assert.Equal(typeof(NullReferenceException).FullName,execution.ErrorType);
            var region=Assert.Single(Assert.IsType<QueryStageOperatorRegion[]>(execution.Replay!.OperatorRegions));
            var flow=Assert.Single(region.Flows);
            Assert.Equal(inputs,flow.InputTicks.Length);
            Assert.Equal(outputs,flow.OutputTicks.Length);
            Assert.False(flow.Complete);
        }
    }

    [Theory]
    [InlineData("y=>y>0",").ToArray()","bool next(",false)]
    [InlineData("y=>y>0",")","TryGetNext",false)]
    [InlineData("y=>y>0",",(x,y)=>x*10+y)","TryGetNext",true)]
    [InlineData("y=>y>i",")","TryGetNext",false)]
    [InlineData("(int @class)=>@class>0",")","TryGetNext",false)]
    public async Task EditorMeasuresTheIndexedSelectManyFilter(string predicate,string suffix,string generatedScope,bool projectsResult){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,LocalOwnerIdentity.Capture().Account(),NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        const QueryOptimizationStage final=QueryOptimizationStage.Final;
        var request=new AdHocQueryRequest("Native",1,"new[]{1,-1,4}.SelectMany((x,i)=>new[]{x,x+i}.Where("+predicate+")"+suffix){
            OptimizationStages=Enum.GetValues<QueryOptimizationStage>(),IncludePlan=true,CaptureStageReplay=true
        };
        var response=await client.ExecuteAdHocQueryAsync(request);
        Assert.DoesNotContain(response.Diagnostics,item=>item.Severity=="Error");
        var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
        Assert.Equal(request.OptimizationStages,comparison.Executions.Select(execution=>execution.Stage));
        int[] expected=[1,1,4,6];
        if(projectsResult){expected=[11,11,44,46];}
        foreach(var execution in comparison.Executions){
            Assert.Null(execution.ErrorType);
            Assert.Equal(expected,execution.Result!.Rows.Select(row=>row.GetInt32()));
            var stageGraph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,execution.Stage);
            var stageFilter=Assert.Single(stageGraph.Nodes,node=>node.Label=="Where");
            var observed=Assert.Single(execution.Replay!.WhereRegions!);
            Assert.True(observed.Complete);
            var observedCount=Assert.Single(observed.Counts);
            Assert.Equal((stageFilter.Id,6L,4L),(observedCount.NodeId,observedCount.InputCount,observedCount.OutputCount));
        }
        var graph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,final);
        var filter=Assert.Single(graph.Nodes,node=>node.Label=="Where");
        Assert.Equal(filter.Id,Assert.Single(graph.Nodes,node=>node.Label.StartsWith("SelectMany",StringComparison.Ordinal)).Inputs[1]);
        Assert.Equal("Where",graph.Code!.Substring(filter.Start!.Value,filter.Length!.Value));
        Assert.Contains(generatedScope,graph.Code[..filter.Start.Value],StringComparison.Ordinal);
        var replay=Assert.Single(comparison.Executions,item=>item.Stage==final).Replay!;
        Assert.Null(replay.WhereSamples);
        var region=Assert.Single(replay.WhereRegions!);
        var sample=new QueryStageWhereSampleRequest(final,region.PlanKey,region.InstanceId,filter.Id,
            global::Seamless.Execution.QueryProfileWherePort.Passed);
        var sampled=await client.ExecuteAdHocQueryAsync(request with{OptimizationStages=[final],WhereSample=sample});
        var stored=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(sampled.OptimizationComparison!));
        var restored=Seamless.Management.Components.StageReplayArchive.Read(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(stored,ManagementJson.Options));
        var values=Assert.IsType<QueryStageWhereSamples>(restored.Replay.WhereSamples);
        Assert.Equal(filter.Id,values.NodeId);
        Assert.Equal(new[]{"1","1","4"},values.Values.Select(item=>item.Json));
    }

    [Fact]
    public async Task EditorMeasuresTheLazySelectManyFilterUntilConsumptionStops(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,LocalOwnerIdentity.Capture().Account(),NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        const QueryOptimizationStage pipeline=QueryOptimizationStage.AfterPipelineOptimization;
        const QueryOptimizationStage final=QueryOptimizationStage.Final;
        QueryOptimizationStage[] displayedStages=[pipeline,final];
        var request=new AdHocQueryRequest("Native",1,"new[]{1,-1,4}.SelectMany(x=>new[]{x,x+1}.Where(y=>y>0))"){
            OptimizationStages=Enum.GetValues<QueryOptimizationStage>(),IncludePlan=true,CaptureStageReplay=true
        };
        var response=await client.ExecuteAdHocQueryAsync(request);
        Assert.DoesNotContain(response.Diagnostics,item=>item.Severity=="Error");
        var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
        Assert.Equal(request.OptimizationStages!,comparison.Executions.Select(execution=>execution.Stage));
        foreach(var execution in comparison.Executions){
            Assert.Null(execution.ErrorType);
            Assert.Equal(new[]{1,2,4,5},execution.Result!.Rows.Select(row=>row.GetInt32()));
            var graph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,execution.Stage);
            var filter=Assert.Single(graph.Nodes,node=>node.Label=="Where");
            var whereCode=graph.Code!.Substring(filter.Start!.Value,filter.Length!.Value);
            if(execution.Stage==final){
                Assert.Contains("y>0",whereCode,StringComparison.Ordinal);
                Assert.Contains("TryGetNext",graph.Code[..filter.Start.Value],StringComparison.Ordinal);
            }else if(execution.Stage==pipeline){
                Assert.Equal("Where<int>",whereCode);
            }else{
                Assert.Equal("Where",whereCode);
            }
            var region=Assert.Single(execution.Replay!.WhereRegions!);
            var count=Assert.Single(region.Counts);
            Assert.True(region.Complete);
            Assert.Equal((filter.Id,6L,4L),(count.NodeId,count.InputCount,count.OutputCount));

            if(!displayedStages.Contains(execution.Stage)){continue;}
            var selected=new QueryStageWhereSampleRequest(execution.Stage,region.PlanKey,region.InstanceId,filter.Id,
                global::Seamless.Execution.QueryProfileWherePort.Passed);
            var sampled=await client.ExecuteAdHocQueryAsync(request with{OptimizationStages=[execution.Stage],WhereSample=selected});
            var archived=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(sampled.OptimizationComparison!));
            var restored=Seamless.Management.Components.StageReplayArchive.Read(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archived,ManagementJson.Options));
            var samples=Assert.IsType<QueryStageWhereSamples>(restored.Replay.WhereSamples);
            Assert.Equal(filter.Id,samples.NodeId);
            Assert.Equal(new[]{"1","2","4"},samples.Values.Select(item=>item.Json));
        }

        var limited=await client.ExecuteAdHocQueryAsync(request with{
            Code=request.Code.Replace("new[]{1,-1,4}","new[]{"+string.Join(",",Enumerable.Range(1,101))+"}",StringComparison.Ordinal),
            OptimizationStages=displayedStages
        });
        Assert.Equal(displayedStages,limited.OptimizationComparison!.Executions.Select(execution=>execution.Stage));
        foreach(var execution in limited.OptimizationComparison.Executions){
            Assert.True(execution.Result!.HasMore);
            Assert.Equal(100,execution.Result.Rows.Length);
            Assert.Equal(101,execution.ObservedOutputCount);
            var partial=Assert.Single(execution.Replay!.WhereRegions!);
            Assert.False(partial.Complete);
            var count=Assert.Single(partial.Counts);
            Assert.Equal((101L,101L),(count.InputCount,count.OutputCount));
        }

        var failing=await client.ExecuteAdHocQueryAsync(request with{
            Code="new[]{1,0,4}.SelectMany(x=>new[]{x,x+1}.Where(y=>12/y>0))"
        });
        Assert.Equal(request.OptimizationStages!,failing.OptimizationComparison!.Executions.Select(execution=>execution.Stage));
        foreach(var execution in failing.OptimizationComparison.Executions){
            Assert.Equal(typeof(DivideByZeroException).FullName,execution.ErrorType);
            Assert.Equal(2,execution.ObservedOutputCount);
            var partial=Assert.Single(execution.Replay!.WhereRegions!);
            Assert.False(partial.Complete);
            var count=Assert.Single(partial.Counts);
            Assert.Equal((2L,2L),(count.InputCount,count.OutputCount));
        }

        var guarded=await client.ExecuteAdHocQueryAsync(request with{
            Code="new[]{1,-1,4}.SelectMany(x=>new[]{x,0}.Where(y=>y!=0).Where(y=>12/y>0))"
        });
        Assert.Equal(request.OptimizationStages!,guarded.OptimizationComparison!.Executions.Select(execution=>execution.Stage));
        foreach(var execution in guarded.OptimizationComparison.Executions){
            Assert.Null(execution.ErrorType);
            Assert.Equal(new[]{1,4},execution.Result!.Rows.Select(row=>row.GetInt32()));
        }
        var guardedTrace=guarded.OptimizationComparison.Trace!.Value;
        var logicalGraph=Seamless.Management.Components.OptimizationStageGraphView.Read(guardedTrace,QueryOptimizationStage.AfterLogicalOptimization);
        Assert.Equal(2,logicalGraph.Nodes.Count(node=>node.Label=="Where"));
        var pipelineGraph=Seamless.Management.Components.OptimizationStageGraphView.Read(guardedTrace,pipeline);
        var fused=Assert.Single(pipelineGraph.Nodes,node=>node.Label=="Where");
        var measuredPipeline=Assert.Single(guarded.OptimizationComparison.Executions,execution=>execution.Stage==pipeline);
        var fusedCount=Assert.Single(Assert.Single(measuredPipeline.Replay!.WhereRegions!).Counts);
        Assert.Equal((fused.Id,6L,2L),(fusedCount.NodeId,fusedCount.InputCount,fusedCount.OutputCount));
    }

    [Fact]
    public async Task ReverseRemovalRecordsWhichBranchWasReconnected(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var owner=LocalOwnerIdentity.Capture().Account();
        NativeWorkflow.Publish(service,owner,NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        using var provider=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        const string left="new[]{3,1,2}.Where(x=>x>0)";
        const string right="new[]{1,3}.Where(x=>x>0)";
        foreach(var removedInput in new[]{0,1}){
            var outer=removedInput==0?left+".Reverse().Reverse()":left;
            var inner=removedInput==1?right+".Reverse().Reverse()":right;
            var change=Assert.Single(await Record(outer+".Join("+inner+",a=>a,b=>b,(a,b)=>a).ToArray()",[3,1])).GraphChange!.Value;
            var graph=Seamless.Management.Components.OptimizationStageGraphView.ReadGraph(change.GetProperty("After"));
            var join=Assert.Single(graph.Nodes,node=>node.Label=="Join");
            Assert.Equal(2,join.Inputs.Length);
            Assert.All(join.Inputs,input=>Assert.Contains(graph.Nodes,node=>node.Id==input&&node.Label=="Where"));
            var edge=Assert.Single(change.GetProperty("Reconnections").EnumerateArray());
            Assert.Equal(join.Inputs[removedInput],edge.GetProperty("From").GetString());
            Assert.Equal(join.Id,edge.GetProperty("To").GetString());
            var markup=await Render(change);
            Assert.Contains("つなぎ替え Where → Join · "+(removedInput==0?"左入力":"右入力"),markup);
            Assert.DoesNotContain("つなぎ替え Where → Join · "+(removedInput==0?"右入力":"左入力"),markup);
            var archive=System.Text.Json.Nodes.JsonNode.Parse(change.GetRawText())!.AsObject();
            archive.Remove("Reconnections");
            var legacy=await Render(ManagementJson.Element(archive));
            Assert.Contains("つなぎ替えた接続の対応は未記録です。",legacy);
            archive["Reconnections"]=System.Text.Json.Nodes.JsonNode.Parse("""[{"From":"missing","To":"missing"}]""");
            var invalid=await Render(ManagementJson.Element(archive));
            Assert.Contains("つなぎ替えた接続の対応は未記録です。",invalid);
        }
        var both=await Record(left+".Reverse().Reverse().Join("+right+".Reverse().Reverse(),a=>a,b=>b,(a,b)=>a).ToArray()",[3,1]);
        Assert.Equal(2,both.Length);
        Assert.Equal(both[0].After,both[1].Before);
        for(var input=0;input<both.Length;input++){
            var graph=both[input].GraphChange!.Value;
            var after=Seamless.Management.Components.OptimizationStageGraphView.ReadGraph(graph.GetProperty("After"));
            var join=Assert.Single(after.Nodes,node=>node.Label=="Join");
            var edge=Assert.Single(graph.GetProperty("Reconnections").EnumerateArray());
            Assert.Equal(join.Inputs[input],edge.GetProperty("From").GetString());
            Assert.Equal(join.Id,edge.GetProperty("To").GetString());
            Assert.Equal(2-input*2,after.Nodes.Count(node=>node.Label=="Reverse"));
        }
        var terminal=Assert.Single(await Record(left+".Reverse().Reverse()",[3,1,2])).GraphChange!.Value;
        Assert.Empty(terminal.GetProperty("Reconnections").EnumerateArray());
        Assert.Contains("削除後の接続のつなぎ替えはありません。",await Render(terminal));

        Task<string> Render(System.Text.Json.JsonElement graph)=>renderer.Dispatcher.InvokeAsync(async ()=>{
            var change=new PlanOptimizationEvent(null,null,"Syntax","AlgebraicRewriter","Algebraic.Reverse",null,null,true,null,null,null){GraphChange=graph};
            var parameters=ParameterView.FromDictionary(new Dictionary<string,object?>{{"変更",change}});
            var component=await renderer.RenderComponentAsync<Seamless.Management.Components.最適化変更対応図>(parameters);
            return System.Net.WebUtility.HtmlDecode(component.ToHtmlString());
        });

        async Task<PlanOptimizationEvent[]> Record(string expression,int[] expected){
            var response=await client.ExecuteAdHocQueryAsync(new("Native",1,expression){
                OptimizationStages=[QueryOptimizationStage.Original,QueryOptimizationStage.Final],IncludePlan=true
            });
            Assert.DoesNotContain(response.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
            var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
            Assert.Equal(2,comparison.Executions.Length);
            Assert.All(comparison.Executions,execution=>Assert.Equal(expected,execution.Result!.Rows.Select(row=>row.GetInt32())));
            var changes=OptimizationTraceReader.Read(comparison.Trace!.Value,includeCode:true).Events
                .Where(item=>item.RuleId=="Algebraic.Reverse"&&item.GraphChange is not null).ToArray();
            Assert.All(changes,change=>Assert.Equal(2,change.GraphChange!.Value.GetProperty("Links").GetArrayLength()));
            return changes;
        }
    }



    [Fact]
    public async Task PublishedScalarReplaysTheInputsAndResultOfAFusedCount(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var owner=LocalOwnerIdentity.Capture().Account();
        var definition=Designer.Empty("fused-count","FusedCountDb");
        definition=Designer.Apply(definition,new("Items","",[new("Id","int",true),new("Value","int",false)],[]));
        definition=Designer.ApplyQuery(definition,new("PositiveCount","",DatabaseQueryKind.ScalarFunction,[],[],"long",
            "return q.Items.Where(row=>row.Value>0).LongCount();"));
        NativeWorkflow.Publish(service,owner,definition);
        await service.CommitRowsAsync(owner,new("FusedCountDb",1,Guid.NewGuid(),[
            new("Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,Value=2})),
            new("Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=2,Value=-1})),
            new("Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=3,Value=3}))]));
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        const QueryOptimizationStage stage=QueryOptimizationStage.AfterPipelineOptimization;
        var stages=Enum.GetValues<QueryOptimizationStage>();
        var request=new ObjectExecutionRequest("FusedCountDb","PositiveCount",[],ExpectedVersion:1){
            OptimizationStages=stages,IncludeOptimizationCode=true,CaptureStageReplay=true
        };
        var response=await client.ExecuteObjectAsync(request);
        var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
        Assert.Equal(stages,comparison.Executions.Select(item=>item.Stage));
        Assert.All(comparison.Executions,item=>{
            Assert.True(item.UnavailableReason is null,item.Stage+": "+item.UnavailableReason);
            Assert.Null(item.ErrorType);
            Assert.Equal(2L,item.Result!.Value!.Value.GetInt64());
        });
        var final=Assert.Single(comparison.Executions,item=>item.Stage==QueryOptimizationStage.Final);
        var finalGraph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,final.Stage);
        Assert.True(final.Replay!.OperatorRegions?.Length>0,finalGraph.Code);
        var finalCount=Assert.Single(finalGraph.Nodes,node=>node.Label=="LongCount");
        Assert.Contains("MoveNext()",finalGraph.Code!.Substring(finalCount.Start!.Value,finalCount.Length!.Value));
        var finalRegion=Assert.Single(final.Replay.OperatorRegions!);
        var finalFlow=Assert.Single(finalRegion.Flows,item=>item.NodeId==finalCount.Id);
        Assert.True(finalFlow.Complete);
        Assert.Equal(3,finalRegion.Totals![finalCount.Id].Input);
        Assert.Equal(1,finalRegion.Totals[finalCount.Id].Output);
        Assert.Equal(Assert.Single(finalCount.Inputs),Assert.Single(finalFlow.Incoming!).SourceNodeId);
        var execution=Assert.Single(comparison.Executions,item=>item.Stage==stage);
        var logical=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,QueryOptimizationStage.AfterLogicalOptimization);
        var graph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,stage);
        Assert.Equal(logical.Code,graph.Code);
        Assert.DoesNotContain(graph.Nodes,node=>node.Label=="Where");
        var count=Assert.Single(graph.Nodes,node=>node.Label=="LongCount");
        var region=Assert.Single(execution.Replay!.OperatorRegions!);
        var flow=Assert.Single(region.Flows,item=>item.NodeId==count.Id);
        Assert.True(flow.Complete);
        Assert.Equal(3,region.Totals![count.Id].Input);
        Assert.Equal(1,region.Totals[count.Id].Output);
        var sampled=await client.ExecuteObjectAsync(request with{OptimizationStages=[stage],OperatorSample=new(stage,flow.PlanKey,region.InstanceId,count.Id,true)});
        var replay=Assert.Single(sampled.OptimizationComparison!.Executions).Replay;
        var sample=Assert.IsType<QueryStageOperatorSamples>(replay!.OperatorSamples);
        Assert.Equal("2",Assert.Single(sample.Values).Json);
        var sampledFinal=await client.ExecuteObjectAsync(request with{
            OptimizationStages=[final.Stage],OperatorSample=new(final.Stage,finalFlow.PlanKey,finalRegion.InstanceId,finalCount.Id,true)
        });
        var finalSample=Assert.IsType<QueryStageOperatorSamples>(Assert.Single(sampledFinal.OptimizationComparison!.Executions).Replay!.OperatorSamples);
        Assert.Equal("2",Assert.Single(finalSample.Values).Json);
    }


    [Theory]
    [InlineData("Count")]
    [InlineData("LongCount")]
    public async Task EditorReplaysTheInputsAndResultOfAFusedCount(string terminal){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,LocalOwnerIdentity.Capture().Account(),NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        const QueryOptimizationStage stage=QueryOptimizationStage.AfterPipelineOptimization;
        var stages=Enum.GetValues<QueryOptimizationStage>();
        var request=new AdHocQueryRequest("Native",1,$"new[]{{2,-1,3}}.Where(x=>10/x>0).{terminal}()"){
            OptimizationStages=stages,IncludePlan=true,CaptureStageReplay=true
        };

        var (good,node,region)=await Read(request,result:2,input:3);
        var flow=Assert.Single(region.Flows,item=>item.NodeId==node.Id);
        var edge=Assert.Single(flow.Incoming!);
        Assert.Equal(Assert.Single(node.Inputs),edge.SourceNodeId);
        Assert.Equal(3,region.Totals![node.Id].Incoming![edge.SourceNodeId]);
        Assert.Null(good.Replay!.OperatorSamples);
        foreach(var output in new[]{false,true}){
            var response=await client.ExecuteAdHocQueryAsync(request with{
                OptimizationStages=[stage],OperatorSample=new(stage,flow.PlanKey,region.InstanceId,node.Id,output)
            });
            var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
            var archive=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(comparison));
            var restored=Seamless.Management.Components.StageReplayArchive.Read(
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archive,ManagementJson.Options));
            var samples=Assert.IsType<QueryStageOperatorSamples>(restored.Replay.OperatorSamples);
            Assert.Equal(node.Id,samples.NodeId);
            Assert.Equal(output,samples.Output);
            Assert.Equal(output?["2"]:new[]{"2","-1","3"},samples.Values.Select(item=>item.Json));
        }

        await Read(request with{Code=request.Code.Replace("new[]{2,-1,3}","new int[0]",StringComparison.Ordinal)},result:0,input:0);
        await Read(request with{Code=request.Code.Replace("new[]{2,-1,3}","new[]{2,-1,0,3}",StringComparison.Ordinal)},
            result:null,input:3,error:typeof(DivideByZeroException).FullName);

        async Task<(QueryOptimizationExecution Execution,Seamless.Management.Components.OptimizationStageGraphItem Node,QueryStageOperatorRegion Region)>
            Read(AdHocQueryRequest inputRequest,int? result,long input,string? error=null){
            var response=await client.ExecuteAdHocQueryAsync(inputRequest);
            Assert.DoesNotContain(response.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
            var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
            Assert.Equal(stages,comparison.Executions.Select(item=>item.Stage));
            Assert.All(comparison.Executions,item=>{
                Assert.True(item.UnavailableReason is null,item.Stage+": "+item.UnavailableReason);
                Assert.Equal(error,item.ErrorType);
                if(result.HasValue){Assert.Equal((long)result.Value,item.Result!.Value!.Value.GetInt64());}
            });
            var final=Assert.Single(comparison.Executions,item=>item.Stage==QueryOptimizationStage.Final);
            var finalGraph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,final.Stage);
            Assert.True(final.Replay!.OperatorRegions?.Length>0,finalGraph.Code);
            var finalCount=Assert.Single(finalGraph.Nodes,item=>item.Label==terminal);
            Assert.Contains("TryGetSpan",finalGraph.Code!.Substring(finalCount.Start!.Value,finalCount.Length!.Value));
            var finalRegion=Assert.Single(final.Replay.OperatorRegions!);
            var finalFlow=Assert.Single(finalRegion.Flows,item=>item.NodeId==finalCount.Id);
            Assert.Equal(error is null,finalFlow.Complete);
            Assert.Equal(input,finalRegion.Totals![finalCount.Id].Input);
            Assert.Equal(result.HasValue?1:0,finalRegion.Totals[finalCount.Id].Output);
            if(input>0){Assert.Equal(Assert.Single(finalCount.Inputs),Assert.Single(finalFlow.Incoming!).SourceNodeId);}
            Assert.Null(final.Replay.OperatorSamples);
            if(terminal=="Count"&&inputRequest==request){
                var sampled=await client.ExecuteAdHocQueryAsync(inputRequest with{
                    OptimizationStages=[final.Stage],OperatorSample=new(final.Stage,finalFlow.PlanKey,finalRegion.InstanceId,finalCount.Id,false)
                });
                var archive=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(sampled.OptimizationComparison!));
                var restored=Seamless.Management.Components.StageReplayArchive.Read(
                    System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archive,ManagementJson.Options));
                var samples=Assert.IsType<QueryStageOperatorSamples>(restored.Replay.OperatorSamples);
                Assert.Equal(finalCount.Id,samples.NodeId);
                Assert.False(samples.Output);
                Assert.Equal(new[]{"2","-1","3"},samples.Values.Select(item=>item.Json));
            }
            var execution=Assert.Single(comparison.Executions,item=>item.Stage==stage);
            var logicalExecution=Assert.Single(comparison.Executions,item=>item.Stage==QueryOptimizationStage.AfterLogicalOptimization);
            var logical=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,logicalExecution.Stage);
            var graph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,stage);
            Assert.Equal(logical.Code,graph.Code);
            var node=Assert.Single(graph.Nodes,item=>item.Label==terminal);
            Assert.DoesNotContain(graph.Nodes,item=>item.Label=="Where");
            var regions=execution.Replay!.OperatorRegions;
            Assert.NotNull(regions);
            var region=Assert.Single(regions);
            var trace=Assert.Single(region.Flows,item=>item.NodeId==node.Id);
            Assert.Equal(error is null,trace.Complete);
            Assert.Equal(terminal,region.Labels[node.Id]);
            var logicalRegion=Assert.Single(logicalExecution.Replay!.OperatorRegions!);
            var logicalFlow=Assert.Single(logicalRegion.Flows,item=>item.NodeId==node.Id);
            Assert.NotEqual(logicalFlow.PlanKey,trace.PlanKey);
            var totals=region.Totals![node.Id];
            Assert.Equal(input,totals.Input);
            Assert.Equal(result.HasValue?1:0,totals.Output);
            return (execution,node,region);
        }
    }


    [Theory]
    [InlineData("Count")]
    [InlineData("LongCount")]
    public async Task EditorRecordsWhereForIntermediateCount(string terminal){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,LocalOwnerIdentity.Capture().Account(),NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        var stages=Enum.GetValues<QueryOptimizationStage>();

        await Check(2,3,null);
        await Check(3,4,typeof(DivideByZeroException).FullName);

        async Task Check(int take,int inputs,string? error){
            var query=$"new[]{{2,-1,3,0}}.Where(x=>10/x>0).Take({take}).{terminal}()";
            var response=await client.ExecuteAdHocQueryAsync(new("Native",1,query){
                OptimizationStages=stages,IncludePlan=true,CaptureStageReplay=true
            });
            Assert.DoesNotContain(response.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
            var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
            Assert.Equal(stages,comparison.Executions.Select(execution=>execution.Stage));
            foreach(var execution in comparison.Executions){
                Assert.Null(execution.UnavailableReason);
                Assert.Equal(error,execution.ErrorType);
                if(error is null){Assert.Equal(2L,execution.Result!.Value!.Value.GetInt64());}
                if(execution.Stage==QueryOptimizationStage.Final){continue;}
                var graph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,execution.Stage);
                var filter=Assert.Single(graph.Nodes,node=>node.Label=="Where");
                Assert.Contains(graph.Nodes,node=>node.Label==terminal);
                Assert.NotNull(execution.Replay!.WhereRegions);
                var region=Assert.Single(execution.Replay.WhereRegions!);
                Assert.Equal(error is null,region.Complete);
                var counts=Assert.Single(region.Counts);
                Assert.Equal(filter.Id,counts.NodeId);
                Assert.Equal(3,counts.InputCount);
                Assert.Equal(2,counts.OutputCount);
                var flow=Assert.Single(execution.Replay.OperatorRegions!);
                Assert.Equal(inputs,flow.Totals![filter.Id].Input);
                Assert.Equal(2,flow.Totals[filter.Id].Output);
            }
        }
    }

    [Fact]
    public async Task EditorComparesNormalizedCountAndOrderStages(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,LocalOwnerIdentity.Capture().Account(),NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        var stages=Enum.GetValues<QueryOptimizationStage>();

        await Check("new[]{3,-1,1,2,5}.Where(x=>x>0).Take(3).Skip(1).ToArray()",[1,2],["Where","Skip","Take","ToArray"]);
        await Check("new[]{4,1,2,3,5}.Where(x=>x>0).Skip(0).Take(0).ToArray()",[],["Where","Take","ToArray"]);
        await Check("new[]{4,1,2,3,5}.Where(x=>x>0).Skip(-2).Take(1).ToArray()",[4],["Where","Skip","Take","ToArray"]);
        await Check("new[]{0,1,2,3,4}.SkipWhile(x=>x<1).TakeWhile(x=>x<3).Reverse().ToArray()",[2,1],
            ["SkipWhile","TakeWhile","Reverse","ToArray"]);
        await Check("new[]{0,1,2,3,4,5}.Where(x=>x>=0).Take(2..^1).ToArray()",[2,3,4],["Where","Take","ToArray"]);
        await Check("new[]{0,1,2,3,4}.Where(x=>x>0).TakeLast(2).ToArray()",[3,4],["Where","TakeLast","ToArray"]);
        await Check("new[]{0,1,2,3,4}.Where(x=>x>0).SkipLast(2).ToArray()",[1,2],["Where","SkipLast","ToArray"]);
        await Check("new[]{2,0,1}.Where(x=>10/x>0).Take(1).ToArray()",[2],["Where","Take","ToArray"]);
        await Check("new[]{2,0,1}.Where(x=>10/x>0).Take(2).ToArray()",null,["Where","Take","ToArray"],typeof(DivideByZeroException));

        async Task Check(string expression,int[]? expected,string[] operators,Type? error=null){
            var response=await client.ExecuteAdHocQueryAsync(new("Native",1,expression){
                OptimizationStages=stages,IncludePlan=true
            });
            Assert.DoesNotContain(response.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
            var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
            Assert.Equal(stages,comparison.Executions.Select(execution=>execution.Stage));
            foreach(var execution in comparison.Executions){
                Assert.True(execution.UnavailableReason is null,$"{execution.Stage}: {execution.UnavailableReason}");
                Assert.NotNull(execution.ExecutionId);
                Assert.Equal(error?.FullName,execution.ErrorType);
                if(expected is not null){
                    Assert.Equal(expected,execution.Result!.Rows.Select(row=>row.GetInt32()));
                }
            }
            var pipeline=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,
                QueryOptimizationStage.AfterPipelineOptimization);
            Assert.True(pipeline.Complete,pipeline.Code);
            Assert.Equal(operators,pipeline.Nodes.Skip(1).Select(node=>node.Label));
            Assert.All(pipeline.Nodes.Skip(1),node=>{
                var start=Assert.IsType<int>(node.Start);
                var length=Assert.IsType<int>(node.Length);
                Assert.StartsWith(node.Label,pipeline.Code!.Substring(start,length),StringComparison.Ordinal);
            });
        }
    }

    [Fact]
    public async Task EditorShowsTheGeneratedSortBoundaryAndPreservesNullSourceValidation(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,LocalOwnerIdentity.Capture().Account(),NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        var stages=Enum.GetValues<QueryOptimizationStage>();

        var actual=await Compare("new[]{9,8,7,6,5,4,9,1}.OrderBy(value=>value%4).ToArray()");
        foreach(var execution in actual.Executions){
            Assert.Null(execution.UnavailableReason);
            Assert.Null(execution.ErrorType);
            Assert.Equal(new[]{8,4,9,5,9,1,6,7},execution.Result!.Rows.Select(row=>row.GetInt32()));
        }
        var trace=actual.Trace!.Value;
        foreach(var stage in stages.Where(stage=>stage!=QueryOptimizationStage.Final)){
            Assert.All(OptimizationStageGraphView.Read(trace,stage).Nodes,node=>Assert.Empty(node.Hoists));
        }
        var final=OptimizationStageGraphView.Read(trace,QueryOptimizationStage.Final);
        var terminal=Assert.Single(final.Nodes,node=>node.Label=="ToArray");
        var bound=Assert.Single(terminal.Hoists);
        Assert.True(bound.GeneratedSpanLength);
        Assert.Null(bound.SourceFile);
        Assert.EndsWith(".Length",bound.Expression,StringComparison.Ordinal);
        Assert.Equal(bound.Expression,final.Code!.Substring(bound.Start!.Value,bound.Length!.Value));
        Assert.Contains($"if({bound.Local}==0)",final.Code,StringComparison.Ordinal);

        var missing=await Compare("int[] source=null!;return source.OrderBy(value=>value%4).ToArray();");
        Assert.All(missing.Executions.Where(execution=>execution.Stage is QueryOptimizationStage.Original or QueryOptimizationStage.Final),execution=>{
            Assert.Null(execution.UnavailableReason);
            Assert.Equal(typeof(ArgumentNullException).FullName,execution.ErrorType);
        });

        async Task<QueryOptimizationComparison> Compare(string expression){
            var response=await client.ExecuteAdHocQueryAsync(new("Native",1,expression){OptimizationStages=stages,IncludePlan=true});
            Assert.DoesNotContain(response.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
            var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
            Assert.Equal(stages,comparison.Executions.Select(execution=>execution.Stage));
            return comparison;
        }
    }

    [Fact]
    public async Task PublishedEditorRecordsEachWhereFusionAsItsOwnChange(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,LocalOwnerIdentity.Capture().Account(),NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        const string query="new[]{10,4,-1,4,0,7}.Where(x=>x>0).Where(x=>x<10).Where(x=>x!=7).ToArray()";
        var response=await client.ExecuteAdHocQueryAsync(new("Native",1,query){
            OptimizationStages=Enum.GetValues<QueryOptimizationStage>(),IncludePlan=true
        });
        Assert.DoesNotContain(response.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
        Assert.Equal(4,comparison.Executions.Length);
        Assert.All(comparison.Executions,execution=>Assert.Equal(new[]{4,4},execution.Result!.Rows.Select(row=>row.GetInt32())));
        var history=OptimizationTraceReader.Read(comparison.Trace!.Value,includeCode:true);
        var changes=history.Events.Where(change=>change.RuleId=="Pipeline.Where"&&change.GraphChange is not null)
            .GroupBy(change=>change.RunId).First().ToArray();
        Assert.Collection(changes,change=>Check(change,3,2),change=>Check(change,2,1));
        Assert.Equal(changes[0].After,changes[1].Before);
        Assert.Equal(changes[0].Pass,changes[1].Pass);

        static void Check(PlanOptimizationEvent change,int beforeCount,int afterCount){
            var graph=change.GraphChange!.Value;
            var before=Seamless.Management.Components.OptimizationStageGraphView.ReadGraph(graph.GetProperty("Before"));
            var after=Seamless.Management.Components.OptimizationStageGraphView.ReadGraph(graph.GetProperty("After"));
            Assert.Equal(beforeCount,before.Nodes.Count(node=>node.Label=="Where"));
            Assert.Equal(afterCount,after.Nodes.Count(node=>node.Label=="Where"));
            var links=graph.GetProperty("Links").EnumerateArray().ToArray();
            Assert.Equal(2,links.Length);
            Assert.Equal(2,links.Select(link=>link.GetProperty("From").GetString()).Distinct().Count());
            Assert.Single(links.Select(link=>link.GetProperty("To").GetString()).Distinct());
        }
    }

    [Fact]
    public async Task PublishedEditorRunsAllOptimizationStagesAcrossPipe(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var owner=LocalOwnerIdentity.Capture().Account();
        NativeWorkflow.Publish(service,owner,NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        var stages=Enum.GetValues<QueryOptimizationStage>();
        const string query="new[]{10,4,-1,4,0,7}.Where(x=>x>0).Where(x=>x<10).ToArray()";
        var instanceId=store.InstanceId.ToString("N");
        var compilations=new System.Collections.Concurrent.ConcurrentQueue<string?>();
        using var listener=new System.Diagnostics.ActivityListener{
            ShouldListenTo=source=>source.Name=="Seamless.Management.RuntimeCompiler",
            Sample=static(ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _)=>System.Diagnostics.ActivitySamplingResult.AllData,
            ActivityStopped=activity=>{
                if(activity.OperationName=="CompileAdHoc"&&Equals(activity.GetTagItem("seamless.store_instance_id"),instanceId)){
                    compilations.Enqueue(activity.GetTagItem("seamless.source_hash") as string);
                }
            }
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        var response=await client.ExecuteAdHocQueryAsync(new("Native",1,query){
            OptimizationStages=stages,IncludePlan=true
        });
        Assert.DoesNotContain(response.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
        Assert.NotNull(response.Plan);
        Assert.Equal(response.Plan.ArtifactHash,comparison.ArtifactHash);
        Assert.Contains("Pipeline.Where",comparison.Trace?.GetRawText());
        var fused=OptimizationTraceReader.Read(comparison.Trace!.Value,includeCode:true).Events
            .First(change=>change.RuleId=="Pipeline.Where"&&change.GraphChange is not null);
        var fusedLinks=fused.GraphChange!.Value.GetProperty("Links").EnumerateArray().ToArray();
        Assert.Equal(2,fusedLinks.Length);
        Assert.Single(fusedLinks.Select(link=>link.GetProperty("To").GetString()).Distinct());
        var final=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace.Value,QueryOptimizationStage.Final);
        Assert.Contains(final.Nodes,node=>node.Label=="Where"&&node.Start.HasValue&&node.Length>0);
        Assert.Equal(stages,comparison.Executions.Select(execution=>execution.Stage));
        foreach(var execution in comparison.Executions){
            Assert.True(execution.UnavailableReason is null,$"{execution.Stage}: {execution.UnavailableReason}");
            Assert.True(execution.ErrorType is null,$"{execution.Stage}: {execution.ErrorType}");
            Assert.Equal(new[]{4,4,7},execution.Result!.Rows.Select(row=>row.GetInt32()));
        }
        Assert.Equal(4,comparison.Executions.Select(execution=>execution.ExecutionId).Distinct().Count());
        Assert.All(comparison.Executions,execution=>Assert.Null(execution.Replay));
        Assert.Equal(response.Plan.SourceHash,Assert.Single(compilations));
        var detail=await client.ExecuteAdHocQueryAsync(new("Native",1,query){
            OptimizationStages=stages,IncludePlan=true,CaptureStageReplay=true
        });
        Assert.DoesNotContain(detail.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        Assert.NotNull(detail.Plan);
        Assert.Equal(response.Plan.SourceHash,detail.Plan.SourceHash);
        Assert.Equal(new[]{response.Plan.SourceHash,detail.Plan.SourceHash},compilations);
        var measured=Assert.IsType<QueryOptimizationComparison>(detail.OptimizationComparison);
        foreach(var execution in measured.Executions){
            Assert.True(execution.Result is not null,$"{execution.Stage}: {execution.UnavailableReason} {execution.ErrorType}");
            Assert.Equal(new[]{4,4,7},execution.Result.Rows.Select(row=>row.GetInt32()));
        }
        Assert.Equal(stages,measured.Executions.Select(execution=>execution.Stage));
        var measuredFinal=await client.ExecuteAdHocQueryAsync(new("Native",1,query){MeasureStages=true});
        Assert.Equal(new[]{4,4,7},measuredFinal.Result!.Rows.Select(row=>row.GetInt32()));
        var planKeys=new HashSet<string>(StringComparer.Ordinal);
        foreach(var execution in measured.Executions){
            Assert.NotNull(execution.Replay?.WhereRegions);
            var recording=Assert.Single(execution.Replay.WhereRegions);
            Assert.True(recording.Complete);
            Assert.True(planKeys.Add(recording.PlanKey));
            var graph=Seamless.Management.Components.OptimizationStageGraphView.Read(measured.Trace!.Value,execution.Stage);
            Assert.Equal(graph.Nodes.Where(node=>node.Label=="Where").Select(node=>node.Id),recording.Counts.Select(count=>count.NodeId));
            var expected=execution.Stage is QueryOptimizationStage.AfterPipelineOptimization or QueryOptimizationStage.Final
                ?new[]{(6L,3L)}:new[]{(6L,4L),(4L,3L)};
            Assert.Equal(expected,recording.Counts.Select(count=>(count.InputCount,count.OutputCount)));
            var flow=Assert.Single(execution.Replay.OperatorRegions!);
            Assert.Equal(recording.Counts.Select(count=>count.NodeId),flow.Flows.Where(item=>flow.Labels[item.NodeId]=="Where").Select(item=>item.NodeId));
            Assert.All(flow.Flows,item=>Assert.Equal(recording.PlanKey,item.PlanKey));
            if(execution.Stage is QueryOptimizationStage.Original or QueryOptimizationStage.AfterLogicalOptimization){
                var second=Assert.Single(flow.Flows,item=>item.NodeId==recording.Counts[1].NodeId);
                var transfer=Assert.Single(second.Incoming??[]);
                Assert.Equal(recording.Counts[0].NodeId,transfer.SourceNodeId);
                Assert.Equal(second.InputTicks,transfer.Ticks);
                Assert.Equal(4,flow.Totals![second.NodeId].Incoming![transfer.SourceNodeId]);
            }
            if(execution.Stage==QueryOptimizationStage.AfterPipelineOptimization){
                Assert.Empty(Assert.Single(flow.Flows,item=>flow.Labels[item.NodeId]=="Where").Incoming??[]);
            }
            if(execution.Stage==QueryOptimizationStage.Final){
                var materialize=Assert.Single(flow.Flows,item=>flow.Labels[item.NodeId]=="ToArray");
                Assert.False(materialize.Scalar);
                Assert.Equal(3,materialize.InputTicks.Length);
                Assert.Equal(3,materialize.OutputTicks.Length);
                var transfer=Assert.Single(materialize.Incoming!);
                Assert.Equal(Assert.Single(recording.Counts).NodeId,transfer.SourceNodeId);
                Assert.Equal(materialize.InputTicks,transfer.Ticks);
            }
        }
        var path=Root();
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path,"stage-flow-trace.json"),measured.Trace!.Value.GetRawText());
        foreach(var archived in Seamless.Management.Components.StageReplayArchive.FromComparison(measured)){
            var bytes=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archived,ManagementJson.Options);
            File.WriteAllBytes(Path.Combine(path,archived.Stage+"-filter-replay.json"),bytes);
            var read=Seamless.Management.Components.StageReplayArchive.Read(bytes);
            Assert.Equal(archived.ExecutionId,read.ExecutionId);
            if(archived.Stage==QueryOptimizationStage.Original){
                var region=Assert.Single(read.Replay.OperatorRegions!);
                var destination=Assert.Single(region.Flows,flow=>flow.Incoming is {Length:>0});
                Assert.Equal(4,region.Totals![destination.NodeId].Incoming![Assert.Single(destination.Incoming!).SourceNodeId]);
            }
        }
        var unsupported=await Assert.ThrowsAsync<ManagementException>(()=>client.ExecuteAdHocQueryAsync(new("Native",1,"1+2"){MeasureStages=true}));
        Assert.Equal("Unsupported",unsupported.Code);
        var failingQuery=new AdHocQueryRequest("Native",1,"new[]{2,0,1}.Where(x=>10/x>0).ToArray()");
        var normalError=await Assert.ThrowsAsync<ManagementException>(()=>client.ExecuteAdHocQueryAsync(failingQuery));
        var measuredError=await Assert.ThrowsAsync<ManagementException>(()=>client.ExecuteAdHocQueryAsync(failingQuery with{MeasureStages=true}));
        Assert.Equal("OperationFailed",normalError.Code);
        Assert.Equal(normalError.Code,measuredError.Code);
        Assert.Equal(normalError.Message,measuredError.Message);
        var measuredFailure=await client.ExecuteAdHocQueryAsync(failingQuery with{
            OptimizationStages=stages,
            CaptureStageReplay=true
        });
        Assert.All(measuredFailure.OptimizationComparison!.Executions,execution=>{
            Assert.Equal(typeof(DivideByZeroException).FullName,execution.ErrorType);
            var recording=Assert.Single(execution.Replay!.WhereRegions!);
            Assert.False(recording.Complete);
            var count=Assert.Single(recording.Counts);
            Assert.Equal(1,count.InputCount);
            Assert.Equal(1,count.OutputCount);
        });
        var projected=await client.ExecuteAdHocQueryAsync(new("Native",1,"new[]{10,4,-1,4,0,7}.Where(x=>x>0&&x<10).Select(x=>x*2).ToArray()"){
            OptimizationStages=stages,CaptureStageReplay=true
        });
        var projectedComparison=Assert.IsType<QueryOptimizationComparison>(projected.OptimizationComparison);
        Assert.Equal(stages,projectedComparison.Executions.Select(execution=>execution.Stage));
        Assert.All(projectedComparison.Executions,execution=>{
            Assert.True(execution.Result is not null,$"{execution.Stage}: {execution.UnavailableReason??execution.ErrorType}");
            Assert.Equal(new[]{8,8,14},execution.Result!.Rows.Select(row=>row.GetInt32()));
            var count=Assert.Single(Assert.Single(execution.Replay!.WhereRegions!).Counts);
            Assert.Equal((6L,3L),(count.InputCount,count.OutputCount));
        });
        var chainedFailure=await client.ExecuteAdHocQueryAsync(new("Native",1,"new[]{2,0,3}.Select(x=>x).Where(x=>10/x>0).ToArray()"){
            OptimizationStages=[QueryOptimizationStage.Original],CaptureStageReplay=true,IncludePlan=true
        });
        var failedTransferExecution=Assert.Single(chainedFailure.OptimizationComparison!.Executions);
        Assert.Equal(typeof(DivideByZeroException).FullName,failedTransferExecution.ErrorType);
        var failedRegion=Assert.Single(failedTransferExecution.Replay!.OperatorRegions!);
        var failedInput=Assert.Single(failedRegion.Flows,flow=>failedRegion.Labels[flow.NodeId]=="Where");
        var failedEdge=Assert.Single(failedInput.Incoming!);
        Assert.Equal("Select",failedRegion.Labels[failedEdge.SourceNodeId]);
        Assert.Equal(2,failedRegion.Totals![failedInput.NodeId].Incoming![failedEdge.SourceNodeId]);
        Assert.Single(failedInput.OutputTicks);
        Assert.False(failedInput.Complete);
        var failedPredicate=Assert.Single(Assert.Single(failedTransferExecution.Replay.WhereRegions!).Counts);
        Assert.Equal(1,failedPredicate.InputCount);
        var reversed=await client.ExecuteAdHocQueryAsync(new("Native",1,"new[]{3,1,2}.Reverse().Reverse().Where(x=>x>1).ToArray()"){
            OptimizationStages=[QueryOptimizationStage.Final]
        });
        var deleted=OptimizationTraceReader.Read(reversed.OptimizationComparison!.Trace!.Value,includeCode:true).Events
            .First(change=>change.RuleId=="Algebraic.Reverse"&&change.GraphChange is not null);
        Assert.Equal(2,deleted.GraphChange!.Value.GetProperty("Links").GetArrayLength());
        var scalar=await client.ExecuteAdHocQueryAsync(new("Native",1,"42"){
            OptimizationStages=[QueryOptimizationStage.Original,QueryOptimizationStage.AfterPipelineOptimization]
        });
        var scalarExecutions=scalar.OptimizationComparison!.Executions;
        Assert.Equal(42,scalarExecutions[0].Result!.Value!.Value.GetInt32());
        Assert.NotNull(scalarExecutions[1].UnavailableReason);
        Assert.Null(scalarExecutions[1].ExecutionId);
        var block=await client.ExecuteAdHocQueryAsync(new("Native",1,"var input = new[]{1,2,3}; return input.Where(x=>x>1).ToArray();"){
            OptimizationStages=[QueryOptimizationStage.Original,QueryOptimizationStage.Final]
        });
        Assert.DoesNotContain(block.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        Assert.All(block.OptimizationComparison!.Executions,execution=>{
            Assert.True(execution.UnavailableReason is null,$"{execution.Stage}: {execution.UnavailableReason}");
            Assert.Equal(new[]{2,3},execution.Result!.Rows.Select(row=>row.GetInt32()));
        });
        var deferred=new AdHocQueryRequest("Native",1,"new[]{2,0,1}.Where(x=>10/x>0)"){
            OptimizationStages=stages,CaptureStageReplay=true
        };
        var failures=Assert.IsType<QueryOptimizationComparison>((await client.ExecuteAdHocQueryAsync(deferred)).OptimizationComparison);
        Assert.Equal(stages,failures.Executions.Select(execution=>execution.Stage));
        foreach(var failed in failures.Executions){
            Assert.Equal(typeof(DivideByZeroException).FullName,failed.ErrorType);
            Assert.Equal(1,failed.ObservedOutputCount);
            var replay=Assert.IsType<QueryOptimizationReplay>(failed.Replay);
            Assert.False(replay.OutputComplete);
            Assert.Single(replay.OutputTicks);
            var region=Assert.Single(replay.WhereRegions!);
            Assert.False(region.Complete);
            var count=Assert.Single(region.Counts);
            Assert.Equal((1L,1L),(count.InputCount,count.OutputCount));
        }
        var disposeRequest=deferred with{OptimizationStages=[QueryOptimizationStage.Original],Code="""
            IEnumerable<int> Input(){
                try{yield return 2;yield return 0;}
                finally{throw new InvalidOperationException();}
            }
            return Input().Where(x=>10/x>0);
            """};
        var strict=await client.ExecuteAdHocQueryAsync(disposeRequest with{MeasureStages=true});
        var unavailable=Assert.Single(strict.OptimizationComparison!.Executions);
        Assert.Contains("計測あり",unavailable.UnavailableReason);
        Assert.NotEqual(scalarExecutions[1].UnavailableReason,unavailable.UnavailableReason);
        Assert.Null(unavailable.ExecutionId);
        Assert.Null(unavailable.Result);
        var disposable=await client.ExecuteAdHocQueryAsync(disposeRequest);
        Assert.DoesNotContain(disposable.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        var disposed=Assert.Single(disposable.OptimizationComparison!.Executions);
        Assert.Equal(typeof(InvalidOperationException).FullName,disposed.ErrorType);
        Assert.Equal(1,disposed.ObservedOutputCount);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>
            service.ExecuteAdHocQueryAsync(owner,deferred,new CancellationToken(canceled:true)));
        var after=await client.ExecuteAdHocQueryAsync(deferred with{Code="new[]{2,1}.Where(x=>10/x>0)"});
        var completed=Assert.IsType<QueryOptimizationComparison>(after.OptimizationComparison);
        Assert.Equal(stages,completed.Executions.Select(execution=>execution.Stage));
        foreach(var execution in completed.Executions){
            Assert.Equal(new[]{2,1},execution.Result!.Rows.Select(item=>item.GetInt32()));
            var region=Assert.Single(execution.Replay!.WhereRegions!);
            Assert.True(region.Complete);
            var graph=Seamless.Management.Components.OptimizationStageGraphView.Read(completed.Trace!.Value,execution.Stage);
            var filter=Assert.Single(graph.Nodes,node=>node.Label=="Where");
            Assert.True(filter.Start.HasValue&&filter.Length>0);
            var count=Assert.Single(region.Counts);
            Assert.Equal((filter.Id,2L,2L),(count.NodeId,count.InputCount,count.OutputCount));
        }
    }

    [Fact]
    public void StageCancellationDisposesTheIteratorBeforeReadingAnotherValue(){
        var read=typeof(NativeRuntime).GetMethod("ReadAdHocValue",System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic)!
            .CreateDelegate<Func<long,object?,CancellationToken,bool,int,int,Type?,Action?,ObjectExecutionResult>>();
        using var cancellation=new CancellationTokenSource();
        var observed=0;
        var disposed=0;

        IEnumerable<int> Input(){
            try{
                yield return 2;
                cancellation.Cancel();
                yield return 3;
            }finally{disposed++;}
        }

        Assert.ThrowsAny<OperationCanceledException>(()=>read(1,Input(),cancellation.Token,false,4096,10,typeof(int),()=>observed++));
        Assert.Equal(1,observed);
        Assert.Equal(1,disposed);

        var next=read(1,new[]{2,3},CancellationToken.None,false,4096,10,typeof(int),null);
        Assert.Equal(new[]{2,3},next.Rows.Select(row=>row.GetInt32()));
    }

    [Fact]
    public async Task EditorArrayJoinSamplesWithoutReadingDatabaseRows(){
        var root=Root();
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var owner=LocalOwnerIdentity.Capture().Account();
        NativeWorkflow.Publish(service,owner,NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        var request=new AdHocQueryRequest("Native",1,"new[]{1,2,3,4}.Join(new[]{1,3,4},a=>a,b=>b,(a,b)=>a+b).ToArray()"){
            OptimizationStages=Enum.GetValues<QueryOptimizationStage>(),CaptureStageReplay=true
        };
        var response=await client.ExecuteAdHocQueryAsync(request);
        Assert.DoesNotContain(response.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        var baseline=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
        Assert.Equal(request.OptimizationStages,baseline.Executions.Select(execution=>execution.Stage));
        var trace=baseline.Trace!.Value;
        var finalGraph=Seamless.Management.Components.OptimizationStageGraphView.Read(trace,QueryOptimizationStage.Final);
        var finalJoin=Assert.Single(finalGraph.Nodes,node=>node.Label=="Join");
        Assert.Equal("Hash",finalJoin.JoinMethod);
        Assert.Equal(finalJoin.Inputs[0],finalJoin.JoinOuterInput);
        Assert.Equal(finalJoin.Inputs[1],finalJoin.JoinInnerInput);
        Assert.True(finalJoin.Start.HasValue&&finalJoin.Length>0,finalGraph.Code);
        Assert.StartsWith("new global::Seamless.Linq.ContiguousLookupBuilder<",
            finalGraph.Code!.Substring(finalJoin.Start!.Value,finalJoin.Length!.Value));
        Assert.DoesNotContain("flinq-probe:join-method",finalGraph.Code);
        var originalGraph=Seamless.Management.Components.OptimizationStageGraphView.Read(trace,QueryOptimizationStage.Original);
        Assert.Null(Assert.Single(originalGraph.Nodes,node=>node.Label=="Join").JoinMethod);
        File.WriteAllText(Path.Combine(root,"array-join-icons-trace.json"),trace.GetRawText());
        foreach(var execution in baseline.Executions){
            Assert.NotNull(execution.Result);
            Assert.Equal(new[]{2,6,8},execution.Result.Rows.Select(row=>row.GetInt32()));
            var replay=Assert.IsType<QueryOptimizationReplay>(execution.Replay);
            Assert.True(replay.JoinSampleSourceKey is not null,$"{execution.Stage}: no Join measurement site");
            var site=Assert.Single(replay.JoinSampleSites!);
            Assert.NotNull(site);
            var sample=new QueryStageJoinSampleRequest(execution.Stage,replay.JoinSampleSourceKey,1,site,
                global::Seamless.Linq.JoinStageMeasurement.PortKind.Output);
            var measured=await client.ExecuteAdHocQueryAsync(request with{OptimizationStages=[execution.Stage],JoinSample=sample});
            var recorded=Assert.Single(measured.OptimizationComparison!.Executions).Replay!.JoinSamples;
            Assert.Equal(new[]{"2","6","8"},Assert.IsType<QueryStageJoinSamples>(recorded).Values.Select(value=>value.Json));
        }
    }

    [Fact]
    public async Task EditorWhereSamplesOnlyTheSelectedPortAndRoundTripsItsFirstThreeValues(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var owner=LocalOwnerIdentity.Capture().Account();
        NativeWorkflow.Publish(service,owner,NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        var request=new AdHocQueryRequest("Native",1,"new[]{4,6,8,10,1}.Where(x=>x>3).Sum()"){
            OptimizationStages=Enum.GetValues<QueryOptimizationStage>(),CaptureStageReplay=true
        };
        var baseline=(await client.ExecuteAdHocQueryAsync(request)).OptimizationComparison!;
        Assert.All(baseline.Executions,execution=>Assert.Null(execution.Replay!.WhereSamples));
        foreach(var stage in request.OptimizationStages){
            var region=Assert.Single(baseline.Executions.Single(item=>item.Stage==stage).Replay!.WhereRegions!);
            if(stage!=QueryOptimizationStage.Final){
                var plan=Assert.IsType<Seamless.Management.ExecutionPlanDocument>(OptimizationTraceReader.StageProfile(baseline.Trace!.Value,stage));
                Assert.Equal(region.PlanKey,QueryVisualizationData.PlanKey(plan));
            }
            var count=Assert.Single(region.Counts);
            var selected=new QueryStageWhereSampleRequest(stage,region.PlanKey,region.InstanceId,count.NodeId,global::Seamless.Execution.QueryProfileWherePort.Passed);
            var recorded=(await client.ExecuteAdHocQueryAsync(request with{WhereSample=selected})).OptimizationComparison!;
            var execution=recorded.Executions.Single(item=>item.Stage==stage);
            Assert.Equal(28,execution.Result!.Value!.Value.GetInt32());
            var observed=Assert.IsType<QueryStageWhereSamples>(execution.Replay!.WhereSamples);
            Assert.Equal(new[]{"4","6","8"},observed.Values.Select(value=>value.Json));
            Assert.All(recorded.Executions.Where(item=>item.Stage!=stage),item=>Assert.Null(item.Replay!.WhereSamples));
            var archive=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(recorded),item=>item.Stage==stage);
            var restored=Seamless.Management.Components.StageReplayArchive.Read(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archive,ManagementJson.Options));
            Assert.Equal(observed.Values,restored.Replay.WhereSamples!.Values);
            var oversized=archive with{Replay=archive.Replay with{WhereSamples=observed with{Values=[..observed.Values,observed.Values[^1]]}}};
            Assert.Throws<InvalidDataException>(()=>Seamless.Management.Components.StageReplayArchive.Read(
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(oversized,ManagementJson.Options)));
            var withoutDetail=await Assert.ThrowsAsync<ManagementException>(()=>client.ExecuteAdHocQueryAsync(request with{CaptureStageReplay=false,WhereSample=selected}));
            Assert.Equal("InvalidRequest",withoutDetail.Code);
            var wrongArtifact=(await client.ExecuteAdHocQueryAsync(request with{WhereSample=selected with{PlanKey=new string('0',64)}})).OptimizationComparison!;
            Assert.All(wrongArtifact.Executions,item=>Assert.Null(item.Replay!.WhereSamples));
        }
        using var fields=System.Text.Json.JsonDocument.Parse(Seamless.Management.Server.RuntimeValueJson.StageSample(new SideEffectSampleRecord(7))!);
        Assert.Equal(7,fields.RootElement.GetProperty("id").GetInt32());
        Assert.False(fields.RootElement.TryGetProperty("computed",out _));
    }

    private readonly record struct SideEffectSampleRecord(int Id):global::Seamless.Collections.IRecord<int>{
        public int Key{get;init;}=Id;
        public int Computed=>throw new InvalidOperationException("Sampling must not invoke this getter.");
    }

    [Fact]
    public async Task DetailedEditorBlockPredicatePreservesStageResultsAndPartialFlow(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var owner=LocalOwnerIdentity.Capture().Account();
        NativeWorkflow.Publish(service,owner,NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        const string filter="""
            .Where(value=>{
                var quotient=12/value;
                if(quotient<4){return false;}
                return quotient>3;
            }).ToArray()
            """;
        var stages=Enum.GetValues<QueryOptimizationStage>();
        var request=new AdHocQueryRequest("Native",1,"new[]{5,2,3,1}"+filter){
            OptimizationStages=stages,IncludePlan=true,CaptureStageReplay=true
        };
        var normal=await client.ExecuteAdHocQueryAsync(request);
        Assert.DoesNotContain(normal.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        var comparison=Assert.IsType<QueryOptimizationComparison>(normal.OptimizationComparison);
        Assert.Equal(stages,comparison.Executions.Select(item=>item.Stage));
        foreach(var item in comparison.Executions){
            Assert.Equal(new[]{2,3,1},item.Result!.Rows.Select(row=>row.GetInt32()));
            var observed=Assert.Single(item.Replay!.WhereRegions!);
            var count=Assert.Single(observed.Counts);
            Assert.True(observed.Complete);
            Assert.Equal((4L,3L),(count.InputCount,count.OutputCount));
            var graph=OptimizationStageGraphView.Read(comparison.Trace!.Value,item.Stage);
            Assert.Contains(graph.Nodes,node=>node.Id==count.NodeId&&node.Label=="Where"&&node.Start.HasValue);
        }
        var failed=await client.ExecuteAdHocQueryAsync(request with{Code="new[]{2,0,3}"+filter});
        var failure=Assert.IsType<QueryOptimizationComparison>(failed.OptimizationComparison);
        Assert.Equal(stages,failure.Executions.Select(item=>item.Stage));
        foreach(var item in failure.Executions){
            Assert.Equal(typeof(DivideByZeroException).FullName,item.ErrorType);
            var observed=Assert.Single(item.Replay!.WhereRegions!);
            var count=Assert.Single(observed.Counts);
            Assert.False(observed.Complete);
            Assert.Equal((1L,1L),(count.InputCount,count.OutputCount));
        }
    }

    [Fact]
    public async Task DetailedEditorFinalStagePreservesMeasuredWhereFlowAcrossPipeAndArchive(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var owner=LocalOwnerIdentity.Capture().Account();
        NativeWorkflow.Publish(service,owner,NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        var request=new AdHocQueryRequest("Native",1,"new[]{1,4,6,2}.Where(x=>x>3).Sum()"){
            OptimizationStages=[QueryOptimizationStage.Original,QueryOptimizationStage.Final],IncludePlan=true,CaptureStageReplay=true
        };
        var response=await client.ExecuteAdHocQueryAsync(request);
        Assert.DoesNotContain(response.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
        Assert.All(comparison.Executions,execution=>Assert.Equal(10,execution.Result!.Value!.Value.GetInt32()));
        var original=Assert.Single(comparison.Executions[0].Replay!.WhereRegions!);
        Assert.True(original.Complete);
        var originalCount=Assert.Single(original.Counts);
        Assert.Equal((4L,2L),(originalCount.InputCount,originalCount.OutputCount));
        var enumerated=(await client.ExecuteAdHocQueryAsync(request with{
            Code="new[]{1,4,6,2}.AsEnumerable().Where(x=>x>3).Sum()",OptimizationStages=[QueryOptimizationStage.Original]
        })).OptimizationComparison!;
        var enumeratedExecution=Assert.Single(enumerated.Executions);
        Assert.Equal(10,enumeratedExecution.Result!.Value!.Value.GetInt32());
        var enumeratedCount=Assert.Single(Assert.Single(enumeratedExecution.Replay!.WhereRegions!).Counts);
        Assert.Equal((4L,2L),(enumeratedCount.InputCount,enumeratedCount.OutputCount));
        var enumeratedGraph=Seamless.Management.Components.OptimizationStageGraphView.Read(enumerated.Trace!.Value,QueryOptimizationStage.Original);
        var asEnumerable=Assert.Single(enumeratedGraph.Nodes,node=>node.Label=="AsEnumerable");
        var enumeratedWhere=Assert.Single(enumeratedGraph.Nodes,node=>node.Label=="Where");
        Assert.Equal(asEnumerable.Id,Assert.Single(enumeratedWhere.Inputs));
        Assert.Equal(enumeratedWhere.Id,enumeratedCount.NodeId);
        var final=comparison.Executions[^1];
        var region=Assert.Single(final.Replay!.WhereRegions!);
        Assert.True(region.Complete);
        var count=Assert.Single(region.Counts);
        Assert.Equal(4,count.InputCount);
        Assert.Equal(2,count.OutputCount);
        var plan=Assert.Single(response.Plan!.Selection.Plans,plan=>QueryVisualizationData.PlanKey(plan)==region.PlanKey);
        Assert.Contains(plan.Nodes,node=>node.Id==count.NodeId&&node.Label=="Where");
        Assert.Equal(region.PlanKey,Seamless.Management.Components.OptimizationStageGraphView.FinalPlanKey(comparison,response.Plan));
        Assert.Null(Seamless.Management.Components.OptimizationStageGraphView.FinalPlanKey(
            comparison with{ArtifactHash=new string('0',64)},response.Plan));
        var differentBody=plan with{GeneratedCode=plan.GeneratedCode! with{BodyText="return 0;"}};
        Assert.Null(Seamless.Management.Components.OptimizationStageGraphView.FinalPlanKey(comparison,
            response.Plan with{Selection=response.Plan.Selection with{Plans=[differentBody]}}));
        var callSite=Assert.IsType<ExecutionPlanCallSite>(plan.CallSite);
        var secondCallSite=plan with{CallSite=callSite with{Start=callSite.Start+1}};
        Assert.Null(Seamless.Management.Components.OptimizationStageGraphView.FinalPlanKey(comparison,
            response.Plan with{Selection=response.Plan.Selection with{Plans=[plan,secondCallSite]}}));
        var archive=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(comparison),item=>item.Stage==QueryOptimizationStage.Final);
        var archiveDirectory=Root();
        Directory.CreateDirectory(archiveDirectory);
        var archivePath=Path.Combine(archiveDirectory,"editor-where-stage-replay.json");
        File.WriteAllBytes(archivePath,System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archive,ManagementJson.Options));
        var restored=Seamless.Management.Components.StageReplayArchive.Read(File.ReadAllBytes(archivePath));
        Assert.Equal(comparison.ComparisonId,restored.ComparisonId);
        Assert.Equal(response.Plan.ArtifactHash,restored.ArtifactHash);
        Assert.Equal(final.ExecutionId,restored.ExecutionId);
        var restoredRegion=Assert.Single(restored.Replay.WhereRegions!);
        Assert.Equal(region.PlanKey,restoredRegion.PlanKey);
        Assert.Equal(region.Counts,restoredRegion.Counts);
        var invalid=archive with{Replay=archive.Replay with{WhereRegions=[region with{Counts=[count with{OutputCount=5}]}]}};
        Assert.Throws<InvalidDataException>(()=>Seamless.Management.Components.StageReplayArchive.Read(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(invalid,ManagementJson.Options)));
        using var provider=StageReplayRenderServices();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var markup=await renderer.Dispatcher.InvokeAsync(async ()=>{
            var parameters=ParameterView.FromDictionary(new Dictionary<string,object?>{{"比較",comparison with{Executions=[final]}}});
            var component=await renderer.RenderComponentAsync<Seamless.Management.Components.段階実行再生>(parameters);
            return System.Net.WebUtility.HtmlDecode(component.ToHtmlString());
        });
        Assert.Contains("判定済み 4 件、通過 2 件、除外 2 件",markup);
        Assert.Contains(restored.ArtifactHash!,markup);
        Assert.Contains("stroke-width=\"24\"",markup);
        Assert.Contains("stroke-width=\"12\"",markup);
        var ordinary=await client.ExecuteAdHocQueryAsync(request with{CaptureStageReplay=false});
        Assert.All(ordinary.OptimizationComparison!.Executions,execution=>Assert.Null(execution.Replay));
        var failed=await client.ExecuteAdHocQueryAsync(request with{
            Code="new[]{2,0,-1}.Where(x=>10/x>0).Sum()",OptimizationStages=[QueryOptimizationStage.Final]
        });
        var failedFinal=Assert.Single(failed.OptimizationComparison!.Executions);
        Assert.Equal(typeof(DivideByZeroException).FullName,failedFinal.ErrorType);
        var partial=Assert.Single(failedFinal.Replay!.WhereRegions!);
        Assert.False(partial.Complete);
        var partialCount=Assert.Single(partial.Counts);
        Assert.Equal(1,partialCount.InputCount);
        Assert.Equal(1,partialCount.OutputCount);
        var projected=await client.ExecuteAdHocQueryAsync(request with{
            Code="new[]{1,4,6,2}.Where(x=>x>3).Select(x=>x*2).Sum()",OptimizationStages=Enum.GetValues<QueryOptimizationStage>()
        });
        var projection=Assert.IsType<QueryOptimizationComparison>(projected.OptimizationComparison);
        Assert.Equal(4,projection.Executions.Length);
        foreach(var execution in projection.Executions){
            Assert.True(execution.Result is not null,$"{execution.Stage}: {execution.UnavailableReason??execution.ErrorType}");
            Assert.Equal(20,execution.Result!.Value!.Value.GetInt32());
            var whereRegion=Assert.Single(execution.Replay!.WhereRegions!);
            Assert.True(whereRegion.Complete);
            var observed=Assert.Single(whereRegion.Counts);
            Assert.Equal((4L,2L),(observed.InputCount,observed.OutputCount));
            var graph=Seamless.Management.Components.OptimizationStageGraphView.Read(projection.Trace!.Value,execution.Stage);
            Assert.Contains(graph.Nodes,node=>node.Label=="Where"&&node.Id==observed.NodeId);
        }
        var projectedFinal=Assert.Single(projection.Executions,execution=>execution.Stage==QueryOptimizationStage.Final);
        var flows=Assert.Single(projectedFinal.Replay!.OperatorRegions!);
        var filter=Assert.Single(flows.Flows,item=>flows.Labels[item.NodeId]=="Where");
        var select=Assert.Single(flows.Flows,item=>flows.Labels[item.NodeId]=="Select");
        var sum=Assert.Single(flows.Flows,item=>item.Scalar);
        var intoSelect=Assert.Single(select.Incoming!);
        Assert.Equal(filter.NodeId,intoSelect.SourceNodeId);
        Assert.Equal(select.InputTicks,intoSelect.Ticks);
        Assert.Equal(2,intoSelect.Ticks.Length);
        Assert.Equal("Sum",flows.Labels[sum.NodeId]);
        Assert.Equal(2,sum.InputTicks.Length);
        Assert.Single(sum.OutputTicks);
        var intoSum=Assert.Single(sum.Incoming!);
        Assert.Equal(select.NodeId,intoSum.SourceNodeId);
        Assert.Equal(sum.InputTicks,intoSum.Ticks);
        var projectedPlan=Assert.Single(projected.Plan!.Selection.Plans,plan=>QueryVisualizationData.PlanKey(plan)==sum.PlanKey);
        var wrapper=Assert.Single(projectedPlan.Nodes,node=>node.Label=="PipelineEnumerable"&&node.Inputs.SequenceEqual([select.NodeId]));
        Assert.Contains(projectedPlan.Edges,edge=>edge.Kind=="SelectedReference"&&edge.From==wrapper.Id&&edge.To==sum.NodeId);
        Assert.All(flows.Flows,item=>{
            Assert.True(item.Complete);
            Assert.All(item.InputTicks.Concat(item.OutputTicks),tick=>Assert.InRange(tick,0,projectedFinal.Replay.DurationTicks));
        });
        var projectedArchives=Seamless.Management.Components.StageReplayArchive.FromComparison(projection);
        Assert.Equal(projection.Executions.Select(execution=>execution.ExecutionId),projectedArchives.Select(archive=>(Guid?)archive.ExecutionId));
        var projectedArchive=Assert.Single(projectedArchives,archive=>archive.Stage==QueryOptimizationStage.Final);
        var projectedBytes=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(projectedArchive,ManagementJson.Options);
        var projectedFile=Path.Combine(archiveDirectory,"editor-operator-stage-replay.json");
        File.WriteAllBytes(projectedFile,projectedBytes);
        var projectedRestored=Seamless.Management.Components.StageReplayArchive.Read(projectedBytes);
        var restoredFlows=Assert.Single(projectedRestored.Replay.OperatorRegions!).Flows;
        Assert.Equal(intoSelect.Ticks,Assert.Single(Assert.Single(restoredFlows,item=>item.NodeId==select.NodeId).Incoming!).Ticks);
        var restoredSum=Assert.Single(restoredFlows,item=>item.Scalar);
        Assert.Equal(sum.InputTicks,restoredSum.InputTicks);
        Assert.Equal(intoSum.Ticks,Assert.Single(restoredSum.Incoming!).Ticks);
        var invalidFlow=select with{Incoming=[intoSelect with{Ticks=[-1]}]};
        var invalidArchive=projectedArchive with{Replay=projectedArchive.Replay with{OperatorRegions=[flows with{Flows=[filter,invalidFlow,sum]}]}};
        Assert.Throws<InvalidDataException>(()=>Seamless.Management.Components.StageReplayArchive.Read(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(invalidArchive,ManagementJson.Options)));

        var truncated=await client.ExecuteAdHocQueryAsync(request with{
            Code="new[]{"+string.Join(",",Enumerable.Range(1,20))+"}.Where(x=>x>3).Select(x=>x*2).Sum()",
            OptimizationStages=[QueryOptimizationStage.Final]
        });
        var truncatedReplay=Assert.Single(truncated.OptimizationComparison!.Executions).Replay!;
        Assert.All(Assert.Single(truncatedReplay.OperatorRegions!).Flows,item=>Assert.False(item.Complete));
        var fullWhere=Assert.Single(Assert.Single(truncatedReplay.WhereRegions!).Counts);
        Assert.Equal(20,fullWhere.InputCount);
        Assert.Equal(17,fullWhere.OutputCount);
    }

    [Theory]
    [InlineData("Sum")]
    [InlineData("ToArray")]
    public async Task DetailedEditorSamplesTheProjectionInTheFinalArrayLoop(string terminal){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        NativeWorkflow.Publish(service,LocalOwnerIdentity.Capture().Account(),NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        const QueryOptimizationStage stage=QueryOptimizationStage.Final;
        var source=string.Join(",",Enumerable.Range(1,40));
        var request=new AdHocQueryRequest("Native",1,$"new[]{{{source}}}.Where(x=>x>30).Select(x=>x*2).{terminal}()"){
            OptimizationStages=[stage],IncludePlan=true,CaptureStageReplay=true
        };
        var initial=await client.ExecuteAdHocQueryAsync(request);
        Assert.DoesNotContain(initial.Diagnostics,item=>item.Severity=="Error");
        var comparison=Assert.IsType<QueryOptimizationComparison>(initial.OptimizationComparison);
        var initialExecution=Assert.Single(comparison.Executions);
        Assert.Null(initialExecution.ErrorType);
        var replay=Assert.IsType<QueryOptimizationReplay>(initialExecution.Replay);
        Assert.Null(replay.OperatorSamples);
        var region=Assert.Single(Assert.IsType<QueryStageOperatorRegion[]>(replay.OperatorRegions));
        var graph=Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,stage);
        var node=Assert.Single(graph.Nodes,item=>item.Label=="Select");
        Assert.Contains(node.Id,region.SampleableNodes??[]);
        Assert.Contains("*2",graph.Code!.Substring(node.Start!.Value,node.Length!.Value),StringComparison.Ordinal);
        var flow=Assert.Single(region.Flows,item=>item.NodeId==node.Id);
        Assert.Equal(10,region.Totals![node.Id].Input);
        Assert.Equal(10,region.Totals[node.Id].Output);
        var target=Assert.Single(region.Flows,item=>region.Labels[item.NodeId]==terminal);
        Assert.Equal(node.Id,Assert.Single(target.Incoming!).SourceNodeId);
        foreach(var output in new[]{true,false}){
            var result=await client.ExecuteAdHocQueryAsync(request with{
                OperatorSample=new(stage,flow.PlanKey,region.InstanceId,node.Id,Output:output)
            });
            var sampled=Assert.IsType<QueryOptimizationComparison>(result.OptimizationComparison);
            var execution=Assert.Single(sampled.Executions);
            Assert.Null(execution.ErrorType);
            var values=Assert.IsType<QueryStageOperatorSamples>(execution.Replay!.OperatorSamples);
            Assert.Equal(output?new[]{"62","64","66"}:new[]{"31","32","33"},values.Values.Select(value=>value.Json));
            var archive=Assert.Single(Seamless.Management.Components.StageReplayArchive.FromComparison(sampled));
            var restored=Seamless.Management.Components.StageReplayArchive.Read(
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archive,ManagementJson.Options));
            Assert.Equal(values.Values,restored.Replay.OperatorSamples!.Values);
        }
        var ordinary=await client.ExecuteAdHocQueryAsync(request with{CaptureStageReplay=false});
        var ordinaryExecution=Assert.Single(ordinary.OptimizationComparison!.Executions);
        Assert.Null(ordinaryExecution.Replay);
        if(terminal=="Sum"){
            Assert.Equal(710,ordinaryExecution.Result!.Value!.Value.GetInt32());
        }else{
            Assert.Equal(Enumerable.Range(31,10).Select(value=>value*2),ordinaryExecution.Result!.Rows.Select(value=>value.GetInt32()));
        }
    }

    [Fact]
    public async Task PublishedQueryRunsExpressionsAndStatementsWithoutSaving(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var owner=LocalOwnerIdentity.Capture().Account();
        NativeWorkflow.Publish(service,owner,NativeWorkflow.Database());
        await service.CommitRowsAsync(owner,new("Native",1,Guid.NewGuid(),[new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,Value=9}))]));
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);

        var sequence=await client.ExecuteAdHocQueryAsync(new("Native",1,"q.Rows.Select(row => row.Value)"));
        Assert.DoesNotContain(sequence.Diagnostics,item=>item.Severity=="Error");
        Assert.Equal(9,Assert.Single(sequence.Result!.Rows).GetInt32());
        var scalar=await client.ExecuteAdHocQueryAsync(new("Native",1,"int total=0; foreach(var r in q.Rows){total+=r.Value;} return total;"));
        Assert.Equal(9,scalar.Result!.Value!.Value.GetInt32());
        var empty=await client.ExecuteAdHocQueryAsync(new("Native",1,"q.Rows.Where(row=>row.Value<0)"));
        Assert.Empty(empty.Result!.Rows);
        Assert.NotEmpty(empty.Result.Columns);
        var semicolon=await client.ExecuteAdHocQueryAsync(new("Native",1,"q.Rows.Count;"));
        Assert.Equal(1,semicolon.Result!.Value!.Value.GetInt32());
        var validation=await client.ExecuteAdHocQueryAsync(new("Native",1,"throw new InvalidOperationException();",true));
        Assert.Null(validation.Result);
        Assert.DoesNotContain(validation.Diagnostics,item=>item.Severity=="Error");

        foreach(var code in new[]{"System.IO.File.ReadAllText(\"missing.txt\")","q.Rows.Add(default)","return 1; } public static int Other(){ return 2;"}){
            var rejection=await client.ExecuteAdHocQueryAsync(new("Native",1,code));
            Assert.Null(rejection.Result);
            Assert.Contains(rejection.Diagnostics,item=>item.Severity=="Error");
        }
        Assert.Equal(1,service.GetDefinition(owner,"db").Version);
        Assert.Null(service.FindDraft(owner,"db"));
        var rows=await service.ReadRowsAsync(owner,new("Native","Rows",ExpectedVersion:1));
        Assert.Single(rows.Rows);
    }

    [Fact]
    public async Task UnsavedDraftUsesProjectedRowsAndMatchesPublication(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false){UseSdkBuilds=true};
        var owner=LocalOwnerIdentity.Capture().Account();
        var definition=Designer.EmptyManagedDatabase("preview","PreviewDb");
        definition=Designer.Apply(definition,new("Rows","",[new("Id","int",true),new("Value","int",false)],[]));
        definition=Designer.CreateStarterView(definition,"EmptyRows","",
            type=>"return q.Rows.Where(row=>row.Id>0).Select(row=>new "+type+"(row.Id));");
        definition=Designer.ApplyQuery(definition,new("EmptyTotal","",DatabaseQueryKind.ScalarFunction,[],[new("minimum","int")],
            "int","return q.Rows.Where(row=>row.Id>=minimum).Sum(row=>row.Id);"));
        var creation=new SaveDraftRequest(definition,0,0){DatabaseChange=new(null)};
        var create=service.Preview(owner,new(definition.Id,0){Snapshot=creation});
        Assert.True(create.CanApply,string.Join("\n",create.Diagnostics.Select(item=>item.Message)));
        var creationKey=new DraftKey(definition.Id,0){Snapshot=creation,BundleHash=create.BundleHash};
        var newDatabase=await service.ExecuteAdHocQueryAsync(owner,new("PreviewDb",0,"q.Rows"){Draft=creationKey});
        Assert.Empty(newDatabase.Result!.Rows);
        var stages=Enum.GetValues<QueryOptimizationStage>();
        foreach(var (target,scalar) in new[]{("EmptyRows",false),("EmptyTotal",true)}){
            var beforeFirstPublication=await service.ExecuteAdHocQueryAsync(owner,new("PreviewDb",0,"0"){
                Draft=creationKey,DraftObject=new("PreviewDb",target,scalar?[ManagementJson.Element(5)]:[],ExpectedVersion:0){
                    IncludeOptimizationCode=true
                },
                OptimizationStages=stages,CaptureStageReplay=true
            });
            Assert.DoesNotContain(beforeFirstPublication.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
            var comparison=Assert.IsType<QueryOptimizationComparison>(beforeFirstPublication.OptimizationComparison);
            Assert.Matches("^[0-9A-Fa-f]{64}$",comparison.ArtifactHash??"");
            Assert.Equal(stages,comparison.Executions.Select(execution=>execution.Stage));
            Assert.All(comparison.Executions,execution=>{
                Assert.Null(execution.UnavailableReason);
                Assert.Null(execution.ErrorType);
                var result=Assert.IsType<ObjectExecutionResult>(execution.Result);
                Assert.Equal(0,result.Version);
                var replay=Assert.IsType<QueryOptimizationReplay>(execution.Replay);
                Assert.True(replay.OutputComplete);
                if(scalar){
                    Assert.False(result.IsSequence);
                    Assert.Equal(0,result.Value!.Value.GetInt32());
                    Assert.Equal(1,execution.ObservedOutputCount);
                    Assert.Single(replay.OutputTicks);
                }else{
                    Assert.True(result.IsSequence);
                    Assert.Empty(result.Rows);
                    Assert.Equal(0,execution.ObservedOutputCount);
                    Assert.Empty(replay.OutputTicks);
                }
            });
        }
        var applied=service.Apply(owner,new(definition.Id,create.DraftRevision,create.Token,Guid.NewGuid()){Snapshot=creation,BundleHash=create.BundleHash});
        Assert.Equal(OperationState.Succeeded,applied.State);
        await service.CommitRowsAsync(owner,new("PreviewDb",1,Guid.NewGuid(),[
            new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,Value=9})),
            new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=2,Value=10}))
        ]));

        var published=service.GetDefinition(owner,definition.Id);
        var modified=Designer.Apply(published.Definition with{Migration=null},new("Rows","",[
            new("Id","int",true,"Id"),new("Amount","long",false,"Value","(long)row.Value*2"),new("Extra","int",false)
        ],[],OriginalPath:"Rows"));
        var draft=Designer.CreateStarterView(modified,"Projected","",type=>"return q.Rows.Where(row=>row.Amount>=18).Select(row=>new "+type+"(row.Id));");
        draft=Designer.ApplyQuery(draft,new("DraftCount","",DatabaseQueryKind.ScalarFunction,[],[],"int","return q.Rows.Count;"));
        draft=Designer.ApplyQuery(draft,new("DraftFind","",DatabaseQueryKind.TableFunction,[new("Id","int",false)],[new("minimum","long")],
            "ISet<DraftFindRow>","return q.Rows.Where(row=>row.Amount>=minimum).Select(row=>new DraftFindRow(row.Id));"));
        draft=Designer.ApplyQuery(draft,new("DraftTotal","",DatabaseQueryKind.ScalarFunction,[],[new("minimum","long")],
            "long","return q.Rows.Where(row=>row.Amount>=minimum).Sum(row=>row.Amount);"));
        draft=draft with{Source=draft.Source with{Files=[..draft.Source.Files,new("StageProfileSupport.cs","""
            using System.Linq;
            using Seamless.FLinq;
            namespace StageProfileSupport;
            public sealed class Filter{
                public static long Calculate(long[] values)=>Sum(values);
                [LinqIntercept(true)]
                private static long Sum(long[] values)=>values.Where(value=>value>=19).Sum();
            }
            """)]}};
        draft=Designer.ApplyQuery(draft,new("DraftProfile","",DatabaseQueryKind.ScalarFunction,[],[],"long",
            "return global::StageProfileSupport.Filter.Calculate(q.Rows.AsEnumerable().Select(row=>row.Amount).ToArray());"));
        var input=new SaveDraftRequest(draft,create.DraftRevision,1){ClearDatabaseChange=true};
        var preview=service.Preview(owner,new(draft.Id,input.ExpectedRevision){Snapshot=input});
        Assert.True(preview.CanApply,string.Join("\n",preview.Diagnostics.Select(item=>item.Message)));
        var key=new DraftKey(draft.Id,input.ExpectedRevision){Snapshot=input,BundleHash=preview.BundleHash};
        foreach(var target in new[]{"Projected","DraftCount"}){
            var targetPlan=service.QueryPlans(owner,new(draft.Id,target,1,preview.DraftRevision,preview.BundleHash){
                ValidatedSnapshot=key,IncludeGeneratedCode=true,IncludeOptimizationTrace=true
            });
            Assert.True(targetPlan.FromDraft);
            Assert.True(targetPlan.Selection.Plans.Length>0||targetPlan.Selection.UnexpandedSourcePlan is not null,target);
            if(target=="Projected"){
                var stage=Seamless.Management.Components.OptimizationStageGraphView.Read(
                    Assert.IsType<System.Text.Json.JsonElement>(targetPlan.OptimizationTrace),QueryOptimizationStage.Original);
                Assert.Contains(stage.Nodes,node=>node.Label=="Where");
            }
        }
        const string projection="q.Rows.OrderBy(row=>row.Id).Select(row=>new {row.Amount,row.Extra})";
        var previewRows=await service.ExecuteAdHocQueryAsync(owner,new("PreviewDb",1,projection){Draft=key,IncludePlan=true});
        Assert.DoesNotContain(previewRows.Diagnostics,item=>item.Severity=="Error");
        Assert.True(previewRows.Plan?.FromDraft);
        var plan=previewRows.Plan!.Selection;
        Assert.Contains(plan.Plans.FirstOrDefault()?.Nodes??plan.UnexpandedSourcePlan?.Nodes??[],node=>node.Label=="Select");
        Assert.Equal(new long[]{18,20},previewRows.Result!.Rows.Select(row=>row.GetProperty("amount").GetInt64()));
        Assert.All(previewRows.Result.Rows,row=>Assert.Equal(0,row.GetProperty("extra").GetInt32()));
        var projectedRequest=new AdHocQueryRequest("PreviewDb",1,"0"){Draft=key,DraftObject=new("PreviewDb","Projected",[],ExpectedVersion:1)};
        var missingStages=await Assert.ThrowsAsync<ManagementException>(()=>service.ExecuteAdHocQueryAsync(owner,projectedRequest with{MeasureStages=true}));
        Assert.Equal("InvalidRequest",missingStages.Code);
        var objectResult=await service.ExecuteAdHocQueryAsync(owner,projectedRequest);
        Assert.Equal(2,objectResult.Result!.Rows.Length);
        foreach(var target in new[]{"Projected","DraftFind","DraftTotal"}){
            var compared=await service.ExecuteAdHocQueryAsync(owner,new("PreviewDb",1,"0"){
                Draft=key,DraftObject=new("PreviewDb",target,target=="Projected"?[]:[ManagementJson.Element(19L)],ExpectedVersion:1){
                    IncludeOptimizationCode=true
                },
                OptimizationStages=stages,CaptureStageReplay=true
            });
            Assert.DoesNotContain(compared.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
            var comparison=Assert.IsType<QueryOptimizationComparison>(compared.OptimizationComparison);
            Assert.Equal(stages,comparison.Executions.Select(execution=>execution.Stage));
            Assert.False(string.IsNullOrEmpty(comparison.ArtifactHash));
            var code=comparison.Trace!.Value.GetProperty("Stages");
            Assert.All(comparison.Executions,execution=>{
                Assert.Null(execution.ErrorType);
                Assert.True(execution.UnavailableReason is null,execution.Stage+": "+execution.UnavailableReason);
                var result=Assert.IsType<ObjectExecutionResult>(execution.Result);
                Assert.Equal(1,result.Version);
                if(target=="DraftTotal"){Assert.Equal(20,result.Value!.Value.GetInt64());}
                else if(target=="DraftFind"){Assert.Equal(2,Assert.Single(result.Rows).GetProperty("id").GetInt32());}
                else{Assert.Equal(new[]{1,2},result.Rows.Select(row=>row.GetProperty("id").GetInt32()).OrderBy(id=>id));}
                Assert.NotEmpty(Assert.IsType<QueryOptimizationReplay>(execution.Replay).OutputTicks);
                Assert.False(string.IsNullOrWhiteSpace(code.GetProperty(execution.Stage.ToString()).GetString()));
            });
            foreach(var stage in comparison.Executions.Take(3)){
                var stageRegion=Assert.Single(stage.Replay!.WhereRegions??[]);
                Assert.True(stageRegion.Complete);
                Assert.Equal(2,Assert.Single(stageRegion.Counts).InputCount);
            }
            if(target=="DraftTotal"){
                var intermediate=Assert.Single(comparison.Executions,entry=>entry.Stage==QueryOptimizationStage.AfterPipelineOptimization);
                var intermediateRegion=Assert.Single(intermediate.Replay!.WhereRegions!);
                var intermediateCount=Assert.Single(intermediateRegion.Counts);
                var intermediateSampled=await service.ExecuteAdHocQueryAsync(owner,new("PreviewDb",1,"0"){
                    Draft=key,DraftObject=new("PreviewDb",target,[ManagementJson.Element(19L)],ExpectedVersion:1){IncludeOptimizationCode=true},
                    OptimizationStages=[intermediate.Stage],CaptureStageReplay=true,
                    WhereSample=new(intermediate.Stage,intermediateRegion.PlanKey,intermediateRegion.InstanceId,intermediateCount.NodeId,
                        global::Seamless.Execution.QueryProfileWherePort.Rejected)
                });
                var intermediateSamples=Assert.Single(intermediateSampled.OptimizationComparison!.Executions).Replay!.WhereSamples!;
                using(var excluded=System.Text.Json.JsonDocument.Parse(Assert.Single(intermediateSamples.Values).Json!)){
                    Assert.Equal(1,excluded.RootElement.GetProperty("id").GetInt32());
                    Assert.Equal(18,excluded.RootElement.GetProperty("amount").GetInt64());
                }
                var region=Assert.Single(comparison.Executions[^1].Replay!.WhereRegions??[]);
                Assert.Equal(region.PlanKey,comparison.FinalPlanKey);
                var count=Assert.Single(region.Counts);
                Assert.Equal((2L,1L),(count.InputCount,count.OutputCount));
                Assert.Contains(Seamless.Management.Components.OptimizationStageGraphView.Read(comparison.Trace!.Value,QueryOptimizationStage.Final).Nodes,
                    node=>node.Id==count.NodeId&&node.Start is not null);
                var sampled=await service.ExecuteAdHocQueryAsync(owner,new("PreviewDb",1,"0"){
                    Draft=key,DraftObject=new("PreviewDb",target,[ManagementJson.Element(19L)],ExpectedVersion:1){IncludeOptimizationCode=true},
                    OptimizationStages=[QueryOptimizationStage.Final],CaptureStageReplay=true,
                    WhereSample=new(QueryOptimizationStage.Final,region.PlanKey,region.InstanceId,count.NodeId,global::Seamless.Execution.QueryProfileWherePort.Passed)
                });
                var values=Assert.Single(sampled.OptimizationComparison!.Executions).Replay!.WhereSamples!.Values;
                using var row=System.Text.Json.JsonDocument.Parse(Assert.Single(values).Json!);
                Assert.Equal(2,row.RootElement.GetProperty("id").GetInt32());
                Assert.Equal(20,row.RootElement.GetProperty("amount").GetInt64());
            }
        }
        var detailed=await service.ExecuteAdHocQueryAsync(owner,new("PreviewDb",1,"0"){
            Draft=key,DraftObject=new("PreviewDb","DraftProfile",[],ExpectedVersion:1){IncludeOptimizationCode=true},
            OptimizationStages=[QueryOptimizationStage.Final],CaptureStageReplay=true
        });
        Assert.DoesNotContain(detailed.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        var draftFinal=Assert.Single(detailed.OptimizationComparison!.Executions);
        Assert.Equal(20,draftFinal.Result!.Value!.Value.GetInt64());
        var build=Assert.Single(store.SnapshotConfirmations.Values.Select(item=>item.Build?.Build),
            item=>item?.BundleHash==key.BundleHash)!;
        using var captured=service.SourceBuilds.Read(build);
        using var image=new MemoryStream(captured.AssemblyBytes,false);
        var plans=Seamless.Management.ExecutionPlanDocument.Read(image);
        var profilePlan=Assert.Single(plans,plan=>plan.MethodKey=="StageProfileSupport.Filter.Sum(long[])"&&plan.ProfiledGeneratedCode is not null);
        Assert.NotNull(draftFinal.Replay?.WhereRegions);
        var draftRegion=Assert.Single(draftFinal.Replay.WhereRegions);
        var draftCount=Assert.Single(draftRegion.Counts);
        Assert.True(draftRegion.Complete);
        Assert.Equal(QueryVisualizationData.PlanKey(profilePlan),draftRegion.PlanKey);
        Assert.Contains(profilePlan.Nodes,node=>node.Id==draftCount.NodeId&&node.Label=="Where");
        Assert.Equal(2,draftCount.InputCount);
        Assert.Equal(1,draftCount.OutputCount);
        Assert.False(ManagementJson.Element(detailed.OptimizationComparison).TryGetProperty("finalPlanKey",out _));
        Assert.Null(service.FindDraft(owner,draft.Id));
        Assert.Equal(1,service.GetDefinition(owner,draft.Id).Version);
        var originalRows=await service.ExecuteAdHocQueryAsync(owner,new("PreviewDb",1,"q.Rows.Select(row=>row.Value).OrderBy(value=>value)"));
        Assert.Equal(new[]{9,10},originalRows.Result!.Rows.Select(row=>row.GetInt32()));
        var duplicate=draft with{Migration=new(1,[new("Rows","Rows",[new("Id","Id","0"),new("Amount","Value","(long)row.Value*2")],[])],[])};
        var duplicateInput=input with{Definition=duplicate};
        var duplicatePreview=service.Preview(owner,new(draft.Id,input.ExpectedRevision){Snapshot=duplicateInput});
        Assert.True(duplicatePreview.CanApply,string.Join("\n",duplicatePreview.Diagnostics.Select(item=>item.Message)));
        var duplicateKey=key with{Snapshot=duplicateInput,BundleHash=duplicatePreview.BundleHash};
        var collision=await Assert.ThrowsAsync<ManagementException>(()=>service.ExecuteAdHocQueryAsync(owner,new("PreviewDb",1,"q.Rows.Count"){Draft=duplicateKey}));
        Assert.Contains("キーが重複",collision.Message);
        preview=service.Preview(owner,new(draft.Id,input.ExpectedRevision){Snapshot=input});
        var publish=service.Apply(owner,new(draft.Id,preview.DraftRevision,preview.Token,Guid.NewGuid()){Snapshot=input,BundleHash=preview.BundleHash});
        Assert.Equal(OperationState.Succeeded,publish.State);
        var finalRows=await service.ExecuteAdHocQueryAsync(owner,new("PreviewDb",2,projection));
        Assert.Equal(previewRows.Result.Rows.Select(row=>row.GetRawText()),finalRows.Result!.Rows.Select(row=>row.GetRawText()));
    }

    private static string Root()=>Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"ad-hoc-"+Guid.NewGuid().ToString("N"));
}
