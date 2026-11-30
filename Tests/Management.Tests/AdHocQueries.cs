using Seamless.Management;
using Seamless.Management.Server;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Service=Seamless.Management.Server.ManagementService;
using Designer=Seamless.Management.DatabaseDesigner;

namespace Management.Tests;

[Collection("AuditStorage")]
public sealed class AdHocQueries{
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
    public async Task StageReplayRendersScanLanesAndMissingRecordStatus(){
        var id=Guid.NewGuid();
        var execution=new QueryOptimizationExecution(QueryOptimizationStage.Final,id,null,0.5,null,"System.IO.IOException"){
            ObservedOutputCount=1,
            Replay=new(5000,[100],false,[
                new([
                    new("WaitCancelled",0,0,500,2501,null,null),
                    new("ReadFailed",0,0,2500,null,null,1),
                    new("DemandReady",1,1,2600,null,null,null)
                ]){RecordsEmitted=2,EmissionTicks=[200,3000]}
            ],2){Joins=[new(3,1,2,false)]}
        };
        var comparison=new QueryOptimizationComparison(Guid.NewGuid(),[execution]);
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var markup=await renderer.Dispatcher.InvokeAsync(async ()=>{
            var parameters=ParameterView.FromDictionary(new Dictionary<string,object?>{{"比較",comparison}});
            var component=await renderer.RenderComponentAsync<Seamless.Management.Components.段階実行再生>(parameters);
            return System.Net.WebUtility.HtmlDecode(component.ToHtmlString());
        });
        Assert.Contains(id.ToString(),markup);
        Assert.Contains("ダブルバッファ A/B 時間軸",markup);
        Assert.Contains("走査からの送出 0 / 2 件",markup);
        Assert.Contains("ページ記録の欠落 2 件",markup);
        Assert.Contains("読込エラー",markup);
        Assert.Contains("到達時に準備済み",markup);
        Assert.Contains("左入力 3 件、右入力 1 件、出力 2 件",markup);
        Assert.Contains("部分観測",markup);
        Assert.Contains("この段階の絞り込み流量は未収集です。",markup);
        Assert.Contains("実行成果物ハッシュは未記録です。",markup);
    }

    [Fact]
    public async Task StageReplayShowsOnlyOptedInReturnedValuesAtRecordedTimes(){
        var rows=new ObjectExecutionResult(1,true,null,[ManagementJson.Element("first sample"),ManagementJson.Element("second sample"),
            ManagementJson.Element("third sample"),ManagementJson.Element("fourth sample")],[],true);
        var execution=new QueryOptimizationExecution(QueryOptimizationStage.Final,Guid.NewGuid(),rows,0.5,null,null){
            ObservedOutputCount=5,Replay=new(5000,[0,0,0,0,100],false,[],0)
        };
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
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
        Assert.Contains("表示 1 件・消費 2 件",markup);
        Assert.Contains("取得上限で終了",markup);
        Assert.Contains("System.IO.IOException",markup);
        Assert.Contains("例外までの観測出力 1 件",markup);
        Assert.Contains("この段階は未対応です。",markup);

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

        Task<string> Render(QueryOptimizationComparison result)=>renderer.Dispatcher.InvokeAsync(async ()=>{
            var parameters=ParameterView.FromDictionary(new Dictionary<string,object?>{{"比較",result}});
            var component=await renderer.RenderComponentAsync<Seamless.Management.Components.段階実行結果>(parameters);
            return System.Net.WebUtility.HtmlDecode(component.ToHtmlString());
        });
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
    public async Task PublishedViewAndEditorCompareTheSameJoinWithOuterPredicate(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var owner=LocalOwnerIdentity.Capture().Account();
        var definition=Designer.Empty("join-stages","JoinStages");
        definition=Designer.Apply(definition,new("Orders","",[new("Id","int",true),new("CustomerId","int",false),new("Amount","int",false)],[]));
        definition=Designer.Apply(definition,new("Customers","",[new("Id","int",true)],[]));
        const string join="q.Orders.Join(q.Customers,o=>o.CustomerId,c=>c.Id,(o,c)=>(Order:o,Customer:c)).Where(x=>x.Order.Amount>0)";
        definition=Designer.CreateStarterView(definition,"Matched","",type=>"return "+join+".Select(x=>new "+type+"(x.Order.Id));");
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
        var pushed=OptimizationTraceReader.Read(comparison.Trace!.Value,includeCode:true).Events
            .First(change=>change.RuleId=="Optimize.PredicatePushdown"&&change.GraphChange is not null);
        Assert.Contains(pushed.GraphChange!.Value.GetProperty("Links").EnumerateArray(),link=>link.GetProperty("Kind").GetString()=="Moved");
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
        Assert.Contains("変更記録",evidence);
        Assert.Contains("段階別の生成 C# の記録あり",evidence);
        Assert.Contains("結果 4 件・例外 0 件・未実行 0 件",evidence);
        Assert.Contains("共有台帳は未接続",evidence);
        Assert.Contains("個別の効果を照合する対照測定は未接続",evidence);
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
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        foreach(var name in new[]{"Active","Find","Total"}){
            var request=new ObjectExecutionRequest("ComparisonDb","Sales."+name,
                name=="Active"?[]:[ManagementJson.Element(5)],ExpectedVersion:1);
            var normal=await client.ExecuteObjectAsync(request);
            if(name=="Total"){Assert.Equal(9,normal.Value!.Value.GetInt32());}
            else{Assert.Equal(1,Assert.Single(normal.Rows).GetProperty("id").GetInt32());}
            var stages=Enum.GetValues<QueryOptimizationStage>();
            var response=name=="Active"
                ?await client.ExecuteObjectAsync(request with{OptimizationStages=stages,CaptureStageReplay=true,IncludeOptimizationCode=true})
                :await client.ExecuteFunctionAsync(new(new(FunctionOrigin.DatabaseMember,"db:comparison","comparison",request.ObjectId),
                    request.Arguments,ExpectedVersion:1){OptimizationStages=stages,CaptureStageReplay=true,IncludeOptimizationCode=true});
            var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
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
            if(name!="Active"){
                Assert.Contains("arg0",code.GetProperty(nameof(QueryOptimizationStage.AfterLogicalOptimization)).GetString());
                Assert.Contains("arg0",code.GetProperty(nameof(QueryOptimizationStage.AfterPipelineOptimization)).GetString());
            }
        }
        var previous=service.GetDefinition(owner,definition.Id);
        var changed=definition with{Source=definition.Source with{Files=definition.Source.Files.Select(file=>file with{
            Text=file.Text.Replace("row.Value<100","row.Value<8",StringComparison.Ordinal)
        }).ToArray()}};
        NativeWorkflow.Publish(service,owner,changed,revision:1,version:1);
        var current=service.GetDefinition(owner,definition.Id);
        Assert.NotEqual(previous.ArtifactHash,current.ArtifactHash);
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
    public async Task PublishedEditorRunsAllOptimizationStagesAcrossPipe(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var owner=LocalOwnerIdentity.Capture().Account();
        NativeWorkflow.Publish(service,owner,NativeWorkflow.Database());
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        var stages=Enum.GetValues<QueryOptimizationStage>();
        var response=await client.ExecuteAdHocQueryAsync(new("Native",1,"new[]{10,4,-1,4,0,7}.Where(x=>x>0).Where(x=>x<10).ToArray()"){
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
        var detail=await client.ExecuteAdHocQueryAsync(new("Native",1,"new[]{10,4,-1,4,0,7}.Where(x=>x>0).Where(x=>x<10).ToArray()"){
            OptimizationStages=stages,IncludePlan=true,CaptureStageReplay=true
        });
        Assert.DoesNotContain(detail.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        var measured=Assert.IsType<QueryOptimizationComparison>(detail.OptimizationComparison);
        Assert.All(measured.Executions,execution=>Assert.Equal(new[]{4,4,7},execution.Result!.Rows.Select(row=>row.GetInt32())));
        Assert.Equal(stages,measured.Executions.Select(execution=>execution.Stage));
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
        foreach(var archived in Seamless.Management.Components.StageReplayArchive.FromComparison(measured)){
            var bytes=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(archived,ManagementJson.Options);
            File.WriteAllBytes(Path.Combine(path,archived.Stage+"-filter-replay.json"),bytes);
            var read=Seamless.Management.Components.StageReplayArchive.Read(bytes);
            Assert.Equal(archived.ExecutionId,read.ExecutionId);
        }
        var measuredFailure=await client.ExecuteAdHocQueryAsync(new("Native",1,"new[]{2,0,1}.Where(x=>10/x>0).ToArray()"){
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
            OptimizationStages=[QueryOptimizationStage.Original],CaptureStageReplay=true
        };
        var failed=Assert.Single((await client.ExecuteAdHocQueryAsync(deferred)).OptimizationComparison!.Executions);
        Assert.Equal(typeof(DivideByZeroException).FullName,failed.ErrorType);
        Assert.Equal(1,failed.ObservedOutputCount);
        var replay=Assert.IsType<QueryOptimizationReplay>(failed.Replay);
        Assert.False(replay.OutputComplete);
        Assert.Single(replay.OutputTicks);
        var disposable=await client.ExecuteAdHocQueryAsync(deferred with{Code="""
            IEnumerable<int> Input(){
                try{yield return 2;yield return 0;}
                finally{throw new InvalidOperationException();}
            }
            return Input().Where(x=>10/x>0);
            """});
        Assert.DoesNotContain(disposable.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        var disposed=Assert.Single(disposable.OptimizationComparison!.Executions);
        Assert.Equal(typeof(InvalidOperationException).FullName,disposed.ErrorType);
        Assert.Equal(1,disposed.ObservedOutputCount);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>
            service.ExecuteAdHocQueryAsync(owner,deferred,new CancellationToken(canceled:true)));
        var after=await client.ExecuteAdHocQueryAsync(deferred with{Code="new[]{2,1}.Where(x=>10/x>0)"});
        Assert.Equal(2,Assert.Single(after.OptimizationComparison!.Executions).Result!.Rows.Length);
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
        var final=comparison.Executions[^1];
        var region=Assert.Single(final.Replay!.WhereRegions!);
        Assert.True(region.Complete);
        var count=Assert.Single(region.Counts);
        Assert.Equal(4,count.InputCount);
        Assert.Equal(2,count.OutputCount);
        var plan=Assert.Single(response.Plan!.Selection.Plans,plan=>QueryVisualizationData.PlanKey(plan)==region.PlanKey);
        Assert.Contains(plan.Nodes,node=>node.Id==count.NodeId&&node.Label=="Where");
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
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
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
        var creation=new SaveDraftRequest(definition,0,0){DatabaseChange=new(null)};
        var create=service.Preview(owner,new(definition.Id,0){Snapshot=creation});
        Assert.True(create.CanApply,string.Join("\n",create.Diagnostics.Select(item=>item.Message)));
        var newDatabase=await service.ExecuteAdHocQueryAsync(owner,new("PreviewDb",0,"q.Rows"){Draft=new(definition.Id,0){Snapshot=creation,BundleHash=create.BundleHash}});
        Assert.Empty(newDatabase.Result!.Rows);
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
                ValidatedSnapshot=key,IncludeGeneratedCode=true
            });
            Assert.True(targetPlan.FromDraft);
            Assert.True(targetPlan.Selection.Plans.Length>0||targetPlan.Selection.UnexpandedSourcePlan is not null,target);
        }
        const string projection="q.Rows.OrderBy(row=>row.Id).Select(row=>new {row.Amount,row.Extra})";
        var previewRows=await service.ExecuteAdHocQueryAsync(owner,new("PreviewDb",1,projection){Draft=key,IncludePlan=true});
        Assert.DoesNotContain(previewRows.Diagnostics,item=>item.Severity=="Error");
        Assert.True(previewRows.Plan?.FromDraft);
        var plan=previewRows.Plan!.Selection;
        Assert.Contains(plan.Plans.FirstOrDefault()?.Nodes??plan.UnexpandedSourcePlan?.Nodes??[],node=>node.Label=="Select");
        Assert.Equal(new long[]{18,20},previewRows.Result!.Rows.Select(row=>row.GetProperty("amount").GetInt64()));
        Assert.All(previewRows.Result.Rows,row=>Assert.Equal(0,row.GetProperty("extra").GetInt32()));
        var objectResult=await service.ExecuteAdHocQueryAsync(owner,new("PreviewDb",1,"0"){Draft=key,DraftObject=new("PreviewDb","Projected",[],ExpectedVersion:1)});
        Assert.Equal(2,objectResult.Result!.Rows.Length);
        var stages=Enum.GetValues<QueryOptimizationStage>();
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
