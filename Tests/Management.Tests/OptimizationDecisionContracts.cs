using System.Collections;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.Transfer;
using Seamless.Execution;
using Seamless.Management;
using Seamless.Management.Components;
using Seamless.Management.Server;
using Xunit.Abstractions;

namespace Test.Management;

public sealed class OptimizationDecisionContracts(ITestOutputHelper output){
    [Fact]
    public void ReplayBindsOnlyTheMatchingDecisionSiteAndKeepsLegacyRecordsReadable(){
        var selected=new ExecutionPlanNode("fragment1","Fragment","Join",[],null,null,0,0,
            new(){{"OptimizationDecision.Site","selected-site"},{"OptimizationDecision.Version","1"}});
        var other=selected with{Id="fragment2",Properties=new(){{"OptimizationDecision.Site","other-site"}}};
        var sourceHash=new string('a',64);
        var plan=new ExecutionPlanDocument(2,"Fixture.Query", "fixture",sourceHash,new string('b',64),[selected,other],default){
            CallSite=new("Query.cs",1,10,"Fixture.Query")
        };
        var executionId=Guid.NewGuid();
        var decision=new OptimizationDecision("JoinLookup","selected-site","PrimaryKey","PrimaryKey",
            [new("Hash","Available","EligibleButPointLookupSelected"),new("PrimaryKey","Selected","PrimaryKey")]);
        var store=new OptimizationDecision("NumaCountPlacement",null,"Unpinned","Learning",
            [new("Unpinned","Selected","ReturnBaselineDuringComparison"),new("NumaPinned","Compared","Learning")]){
            Partition=1,TableId=7,ReadVersion=12,ComparedRoutes=["Unpinned","NumaPinned"],
            Calibration=[new("BaselineElapsed",10,"ms","DirectMeasurement")]
        };
        var otherDecision=new OptimizationDecision("JoinLookup","other-site","Hash","HashSwitchDisabled",
            [new("Hash","Selected","HashSwitchDisabled"),new("PrimaryKey","Excluded","HashSwitchDisabled")]);
        var spill=new OptimizationDecision("OrderBySpillPlacement",null,"DefaultWorkDirectory","CalibratedVolumeUnavailable",[
            new("DefaultWorkDirectory","Selected","CalibratedVolumeUnavailable"),
            new("SeparateVolume","Excluded","CalibratedVolumeUnavailable")
        ]){
            SourceVolume="local",ActualVolume="local",CandidateVolume="remote",
            CalibrationMeasuredAt=new(2026,12,1,0,0,0,TimeSpan.Zero),
            Calibration=[new("AlternatePlacementElapsed",150,"ms","PriorMeasurement")]
        };
        var profile=new QueryProfileSnapshot(executionId,Stopwatch.Frequency,DateTimeOffset.UtcNow,0,[],0,true,[]){
            OptimizationDecisions=new(1,executionId,[decision,store,otherDecision,spill],0)
        };
        var legacy=new QueryOptimizationReplay(0,[],true,[],0);
        var legacyJson=ManagementJson.Element(legacy);
        Assert.False(legacyJson.TryGetProperty("optimizationDecisions",out _));
        Assert.Null(JsonSerializer.Deserialize<QueryOptimizationReplay>(legacyJson,ManagementJson.Options)!.OptimizationDecisions);

        var joined=ObjectExecutionProfiling.AddStageProfile(legacy,profile,[plan],0,0);
        var currentJson=ManagementJson.Element(joined);
        var current=JsonSerializer.Deserialize<QueryOptimizationReplay>(currentJson,ManagementJson.Options)!;
        var records=Assert.IsType<OptimizationDecisionSnapshot>(current.OptimizationDecisions);
        Assert.Equal(executionId,records.ExecutionId);
        Assert.Equal(1,records.SchemaVersion);
        Assert.Equal(selected.Id,records.Decisions[0].NodeId);
        Assert.Equal(QueryVisualizationData.PlanKey(plan),records.Decisions[0].PlanKey);
        Assert.Null(records.Decisions[1].NodeId);
        Assert.Equal("ms",Assert.Single(records.Decisions[1].Calibration!).Unit);
        var spillRecord=records.Decisions[3];
        Assert.Null(spillRecord.NodeId);
        Assert.Equal(spill.SourceVolume,spillRecord.SourceVolume);
        Assert.Equal(spill.ActualVolume,spillRecord.ActualVolume);
        Assert.Equal(spill.CandidateVolume,spillRecord.CandidateVolume);
        Assert.Equal(spill.CalibrationMeasuredAt,spillRecord.CalibrationMeasuredAt);
        Assert.Equal("PriorMeasurement",Assert.Single(spillRecord.Calibration!).Evidence);

        var firstNode=Assert.IsType<OptimizationDecisionSnapshot>(
            QueryVisualizationData.OptimizationDecisionsForNode(profile.OptimizationDecisions,executionId,[plan],plan,selected));
        var secondNode=Assert.IsType<OptimizationDecisionSnapshot>(
            QueryVisualizationData.OptimizationDecisionsForNode(profile.OptimizationDecisions,executionId,[plan],plan,other));
        Assert.Equal("PrimaryKey",Assert.Single(firstNode.Decisions).ActualRoute);
        Assert.Equal("Hash",Assert.Single(secondNode.Decisions).ActualRoute);
        Assert.Null(QueryVisualizationData.OptimizationDecisionsForNode(profile.OptimizationDecisions,Guid.NewGuid(),[plan],plan,selected));
        var unrelatedPlan=plan with{GeneratedBodyHash=new string('c',64)};
        Assert.Null(QueryVisualizationData.OptimizationDecisionsForNode(profile.OptimizationDecisions,executionId,[plan],unrelatedPlan,selected));
        Assert.Null(records.Decisions[0].OperatorId);

        var duplicate=plan with{Nodes=[selected,other with{Properties=selected.Properties}]};
        var ambiguous=ObjectExecutionProfiling.AddStageProfile(legacy,profile,[duplicate],0,0).OptimizationDecisions!;
        Assert.Null(ambiguous.Decisions[0].NodeId);
        Assert.Null(ambiguous.Decisions[0].PlanKey);
        Assert.Null(QueryVisualizationData.OptimizationDecisionsForNode(records,executionId,[duplicate],duplicate,selected));
        output.WriteLine(legacyJson.GetRawText());
        output.WriteLine(currentJson.GetRawText());
    }

    [Fact]
    public async Task ImportedTwoJoinViewBindsItsActualDecisionsToSeparateManagerNodes(){
        const string pointSwitch="Seamless.FLinq.CompareImportedJoinPrimaryKey";
        var generated=GenerateTwoJoinView();
        var source=generated.Files.Select(file=>new NativeSourceFile(file.RelativePath,file.Content));
        var artifact=new NativeDatabaseCompiler().Emit(NativeCompilationSnapshot.Create("two-join-decision",source));
        Assert.True(!artifact.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,artifact.Diagnostics));

        using var image=new MemoryStream(artifact.AssemblyBytes.ToArray());
        var plans=ExecutionPlanDocument.Read(image);
        image.Position=0;
        var context=new AssemblyLoadContext(nameof(ImportedTwoJoinViewBindsItsActualDecisionsToSeparateManagerNodes),true);
        var wasEnabled=AppContext.TryGetSwitch(pointSwitch,out var enabled)&&enabled;
        try{
            var assembly=context.LoadFromStream(image);
            var type=assembly.GetType(generated.TypeNamespace+"."+generated.DatabaseName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1
            }])!;
            GeneratedDatabaseLoader.Load(database,generated.Tables,new TwoJoinSeed());
            var query=Assert.Single(database.Queries,query=>query.Name=="dbo.Matches");
            var hash=Capture(point:false,"Hash");
            var primary=Capture(point:true,"PrimaryKey");
            Assert.NotEqual(hash.ExecutionId,primary.ExecutionId);
            Assert.Equal(hash.Decisions.Select(decision=>decision.Site).Order(),primary.Decisions.Select(decision=>decision.Site).Order());
            foreach(var selected in hash.Decisions){
                var plan=Assert.Single(plans,item=>QueryVisualizationData.PlanKey(item)==selected.PlanKey);
                var node=Assert.Single(plan.Nodes,item=>item.Id==selected.NodeId);
                Assert.Equal("ScopedImportedJoin",node.Properties["OptimizationDecision.Comparison"]);
                using(var comparison=ImportedJoinComparison.Begin(selected.Site!,ImportedJoinComparisonMode.PrimaryKey)){
                    var mixed=Capture(point:false,"Hash",selected.Site,"PrimaryKey");
                    Assert.Equal(ImportedJoinLookupRoute.PrimaryKey,comparison.ActualRoute);
                    Assert.Equal(2,mixed.Decisions.Length);
                }
                using(var comparison=ImportedJoinComparison.Begin(selected.Site!,ImportedJoinComparisonMode.Hash)){
                    var mixed=Capture(point:true,"PrimaryKey",selected.Site,"Hash");
                    Assert.Equal(ImportedJoinLookupRoute.HashComparison,comparison.ActualRoute);
                    Assert.Equal("HashComparison",Assert.Single(mixed.Decisions,decision=>decision.Site==selected.Site).Reason);
                }
            }
            Capture(point:false,"Hash");
            var benchmark=DatabaseJoinBenchmark.Run(query,database,hash.Decisions[0].Site!,
                row=>JsonSerializer.SerializeToUtf8Bytes(row,row!.GetType()));
            Assert.Equal(2,benchmark.Rows);
            Assert.Equal(21,benchmark.Trials.Length);
            Assert.Equal(21,benchmark.Trials.Select(trial=>trial.ExecutionId).Distinct().Count());
            Assert.All(benchmark.Trials.GroupBy(trial=>trial.Mode),mode=>{
                Assert.Equal(Enumerable.Range(0,7),mode.Select(trial=>trial.Iteration));
                var route=mode.Key switch{
                    ImportedJoinComparisonMode.Hash=>ImportedJoinLookupRoute.HashComparison,
                    ImportedJoinComparisonMode.PrimaryKey=>ImportedJoinLookupRoute.PrimaryKey,
                    _=>ImportedJoinLookupRoute.HashSwitchDisabled
                };
                Assert.All(mode,trial=>{
                    Assert.Equal(route,trial.Route);
                    Assert.True(trial.Milliseconds>=0);
                    Assert.True(trial.ThreadAllocatedBytes>=0);
                });
            });
            output.WriteLine(JsonSerializer.Serialize(benchmark));
            Capture(point:false,"Hash");
            var openStage=query.OpenStageSession!;
            using(var existingRead=Assert.IsType<DatabaseQueryStageSession>(CompiledFixtureCall.Invoke(openStage.Method,openStage.Target,[database,CancellationToken.None]))){
                var selectedSite=hash.Decisions[0].Site!;
                var settings=ImmutableDictionary<string,ImportedJoinComparisonMode>.Empty.Add(selectedSite,ImportedJoinComparisonMode.PrimaryKey);
                database.ExecutionResources.Budget.PublishJoinPins(assembly,settings);
                using var profiler=QueryProfiler.Begin();
                Assert.Equal(2,Assert.IsAssignableFrom<IEnumerable>(existingRead.ExecuteFinal([])).Cast<object>().Count());
                Assert.Equal("Hash",Assert.Single(profiler.Complete().OptimizationDecisions!.Decisions,decision=>decision.Site==selectedSite).ActualRoute);
            }
            var newRead=Capture(point:false,"Hash",hash.Decisions[0].Site,"PrimaryKey");
            Assert.Equal("PrimaryKeyPinned",Assert.Single(newRead.Decisions,decision=>decision.Site==hash.Decisions[0].Site).Reason);
            database.ExecutionResources.Budget.PublishJoinPins(typeof(OptimizationDecisionContracts).Assembly,
                ImmutableDictionary<string,ImportedJoinComparisonMode>.Empty.Add(hash.Decisions[0].Site!,ImportedJoinComparisonMode.PrimaryKey));
            Capture(point:false,"Hash");
            database.ExecutionResources.Budget.PublishJoinPins(assembly,ImmutableDictionary<string,ImportedJoinComparisonMode>.Empty);
            var calibrationInputs=new List<(string Site,ImportedJoinCalibrationInput Input)>();
            foreach(var decision in hash.Decisions){
                using var comparison=ImportedJoinComparison.Begin(decision.Site!,ImportedJoinComparisonMode.Hash,true);
                Capture(point:false,"Hash");
                if(comparison.CalibrationInput is{} input){calibrationInputs.Add((decision.Site!,input));}
            }
            var (calibratedSite,calibrationInput)=Assert.Single(calibrationInputs);
            var measuredAt=new DateTimeOffset(2026,12,3,0,0,0,TimeSpan.Zero);
            database.ExecutionResources.Budget.PublishJoinCalibration(assembly,calibratedSite,
                new(calibrationInput with{OuterRows=calibrationInput.OuterRows+1},10,1,"join-calibration-mismatch",measuredAt));
            var mismatch=Capture(point:false,"Hash");
            Assert.Equal("HashCalibrationMismatch",Assert.Single(mismatch.Decisions,decision=>decision.Site==calibratedSite).Reason);
            database.ExecutionResources.Budget.PublishJoinCalibration(assembly,calibratedSite,
                new(calibrationInput,10,1,"join-calibration-test",measuredAt));
            var calibrated=Capture(point:false,"Hash",calibratedSite,"PrimaryKey");
            var actual=Assert.Single(calibrated.Decisions,decision=>decision.Site==calibratedSite);
            Assert.Equal("PrimaryKeyCalibrated",actual.Reason);
            Assert.Equal("join-calibration-test",actual.CalibrationId);
            Assert.Equal(measuredAt,actual.CalibrationMeasuredAt);
            Assert.Equal(calibrationInput.LogicalProcessors,Assert.Single(actual.Calibration!,value=>value.Name=="LogicalProcessors").Value);
            Assert.Equal(calibrationInput.MemoryLimitBytes,Assert.Single(actual.Calibration!,value=>value.Name=="MemoryLimit").Value);
            Assert.Equal(1,Assert.Single(actual.Calibration!,value=>value.Name=="PrimaryKey").Value);
            var schema=CompiledFixtureCall.GetValue(type.GetProperty("dbo")!,database)!;
            var table=CompiledFixtureCall.GetValue(schema.GetType().GetProperty("LeftRows")!,schema)!;
            if(table is IRelationStorage relation){table=relation.BackingTable;}
            var arguments=table.GetType().GetGenericArguments();
            var key=Activator.CreateInstance(arguments[0],[3])!;
            var rowShape=Assert.IsType<GeneratedRecordShape>(GeneratedRecordShape.TryCreate(arguments[1]));
            var unmatched=rowShape.Create(column=>column=="Id"?3:100);
            var setRow=table.GetType().GetProperty("Item",[arguments[0]])!;
            using(var write=database.BeginTransaction()){
                setRow.SetValue(table,unmatched,[key]);
                write.Rollback();
            }
            Capture(point:false,"Hash",calibratedSite,"PrimaryKey");
            using(var write=database.BeginTransaction()){
                setRow.SetValue(table,unmatched,[key]);
                write.Commit();
            }
            Capture(point:false,"Hash");

            using var provider=new ServiceCollection().AddLogging().BuildServiceProvider();
            await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
            foreach(var decision in primary.Decisions){
                var plan=Assert.Single(plans,plan=>QueryVisualizationData.PlanKey(plan)==decision.PlanKey);
                var node=Assert.Single(plan.Nodes,node=>node.Id==decision.NodeId);
                var selected=Assert.IsType<OptimizationDecisionSnapshot>(
                    QueryVisualizationData.OptimizationDecisionsForNode(primary,primary.ExecutionId,plans,plan,node));
                Assert.Equal(decision.Site,Assert.Single(selected.Decisions).Site);
                var other=Assert.Single(primary.Decisions,value=>value.Site!=decision.Site);
                Assert.Null(QueryVisualizationData.OptimizationDecisionsForNode(hash,primary.ExecutionId,plans,plan,node));
                var markup=await renderer.Dispatcher.InvokeAsync(async ()=>{
                    var parameters=ParameterView.FromDictionary(new Dictionary<string,object?>{{"記録",selected}});
                    var component=await renderer.RenderComponentAsync<実行時の最適化判断>(parameters);
                    return WebUtility.HtmlDecode(component.ToHtmlString());
                });
                Assert.Contains("主キー探索",markup);
                Assert.Contains("<code>"+decision.NodeId+"</code>",markup);
                if(other.NodeId!=decision.NodeId){Assert.DoesNotContain("<code>"+other.NodeId+"</code>",markup);}
            }

            OptimizationDecisionSnapshot Capture(bool point,string route,string? selected=null,string? overrideRoute=null){
                AppContext.SetSwitch(pointSwitch,point);
                using var profiler=QueryProfiler.Begin();
                using(var execution=query.Execute(database)){
                    var rows=SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(execution.Value));
                    var actual=rows.Cast<object>().Select(row=>((int)row.GetType().GetProperty("Id")!.GetValue(row)!,
                        (int)row.GetType().GetProperty("Payload")!.GetValue(row)!)).OrderBy(row=>row.Item1).ToArray();
                    Assert.Equal(new[]{(1,37),(2,37)},actual);
                }
                var snapshot=profiler.Complete();
                var replay=ObjectExecutionProfiling.AddStageProfile(new(0,[],true,[],0),snapshot,plans,snapshot.StartedTimestamp,Stopwatch.GetTimestamp());
                var json=ManagementJson.Element(replay);
                var transported=JsonSerializer.Deserialize<QueryOptimizationReplay>(json,ManagementJson.Options)!;
                var decisions=Assert.IsType<OptimizationDecisionSnapshot>(transported.OptimizationDecisions);
                Assert.Equal(snapshot.ExecutionId,decisions.ExecutionId);
                Assert.Equal(0,decisions.DroppedDecisions);
                Assert.Equal(2,decisions.Decisions.Length);
                Assert.Equal(2,decisions.Decisions.Select(decision=>decision.Site).Distinct().Count());
                Assert.Equal(2,decisions.Decisions.Select(decision=>(decision.PlanKey,decision.NodeId)).Distinct().Count());
                Assert.All(decisions.Decisions,decision=>{
                    Assert.Equal(decision.Site==selected?overrideRoute:route,decision.ActualRoute);
                    Assert.NotNull(decision.PlanKey);
                    Assert.NotNull(decision.NodeId);
                });
                output.WriteLine(json.GetRawText());
                return decisions;
            }
        }finally{AppContext.SetSwitch(pointSwitch,wasEnabled);context.Unload();}
    }

    [Fact]
    public void ReplayRequiresTheRecordedOperatorIdToMatchTheSelectedPlan(){
        var selected=new ExecutionPlanNode("fragment1","Fragment","Join",[],null,null,0,0,
            new(){{"OptimizationDecision.Site","selected-site"},{"OptimizationDecision.OperatorId","7"}});
        var other=selected with{Id="fragment2",Properties=new(){{"OptimizationDecision.Site","other-site"},{"OptimizationDecision.OperatorId","8"}}};
        var plan=new ExecutionPlanDocument(2,"Fixture.Query","fixture",new('a',64),new('b',64),[selected,other],default);
        var executionId=Guid.NewGuid();
        var decision=new OptimizationDecision("JoinLookup","selected-site","PrimaryKey","PrimaryKey",[]){OperatorId=7};
        var snapshot=new OptimizationDecisionSnapshot(1,executionId,[decision],0);

        var bound=Assert.Single(QueryVisualizationData.BindOptimizationDecisions(snapshot,[plan]).Decisions);
        Assert.Equal(selected.Id,bound.NodeId);
        Assert.Equal(QueryVisualizationData.PlanKey(plan),bound.PlanKey);
        Assert.Equal(7,bound.OperatorId);
        var mismatch=snapshot with{Decisions=[decision with{OperatorId=8,NodeId=selected.Id,PlanKey=bound.PlanKey}]};
        var rejected=Assert.Single(QueryVisualizationData.BindOptimizationDecisions(mismatch,[plan]).Decisions);
        Assert.Null(rejected.NodeId);
        Assert.Null(rejected.PlanKey);
        var duplicate=plan with{Nodes=[selected,other with{
            Properties=new(){{"OptimizationDecision.Site","other-site"},{"OptimizationDecision.OperatorId","7"}}
        }]};
        Assert.Null(Assert.Single(QueryVisualizationData.BindOptimizationDecisions(snapshot,[duplicate]).Decisions).NodeId);
    }

    [Theory]
    [InlineData(ImportedJoinComparisonMode.ReservedHash,ImportedJoinLookupRoute.HashReserved,ImportedJoinLookupRoute.PrimaryKeyHashReservationDenied,false)]
    [InlineData(ImportedJoinComparisonMode.ReservedHashInt32,ImportedJoinLookupRoute.HashReservedInt32,ImportedJoinLookupRoute.PrimaryKeyInt32HashReservationDenied,false)]
    [InlineData(ImportedJoinComparisonMode.ReservedHash,ImportedJoinLookupRoute.HashReserved,ImportedJoinLookupRoute.PrimaryKeyHashReservationDenied,true)]
    public void PublishedJoinReservesBoundedHashAndReleasesItOrUsesPrimaryKey(ImportedJoinComparisonMode mode,
        ImportedJoinLookupRoute reservedRoute,ImportedJoinLookupRoute deniedRoute,bool wideKeys){
        var includeNull=wideKeys||mode==ImportedJoinComparisonMode.ReservedHashInt32;
        var generated=GenerateTwoJoinView(nullableLeftMatch:includeNull,wideKeys:wideKeys);
        var source=generated.Files.Select(file=>new NativeSourceFile(file.RelativePath,file.Content));
        var artifact=new NativeDatabaseCompiler().Emit(NativeCompilationSnapshot.Create("reserved-join",source));
        Assert.True(!artifact.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,artifact.Diagnostics));
        using var image=new MemoryStream(artifact.AssemblyBytes.ToArray());
        var plans=ExecutionPlanDocument.Read(image);
        var node=Assert.Single(plans.SelectMany(plan=>plan.Nodes),
            item=>item.Properties.GetValueOrDefault("OptimizationDecision.ReservedHash")=="ReadSnapshot");
        if(wideKeys){Assert.False(node.Properties.ContainsKey("OptimizationDecision.ReservedHashInt32"));}
        var site=node.Properties["OptimizationDecision.Site"];
        image.Position=0;
        var context=new AssemblyLoadContext(nameof(PublishedJoinReservesBoundedHashAndReleasesItOrUsesPrimaryKey),true);
        try{
            var assembly=context.LoadFromStream(image);
            var type=assembly.GetType(generated.TypeNamespace+"."+generated.DatabaseName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1
            }])!;
            GeneratedDatabaseLoader.Load(database,generated.Tables,new TwoJoinSeed(1024,includeNull,wideKeys));
            var query=Assert.Single(database.Queries,item=>item.Name=="dbo.Matches");
            var budget=database.ExecutionResources.Budget;
            var expected=ReadAll(ImportedJoinComparisonMode.Hash,ImportedJoinLookupRoute.HashComparison);
            var baseline=budget.MemoryBytes;
            Assert.Equal(includeNull?15:16,expected.Length);
            var actual=ReadAll(mode,reservedRoute);
            Assert.Equal(expected,actual);
            Assert.Equal(baseline,budget.MemoryBytes);

            long held;
            using(var comparison=ImportedJoinComparison.Begin(site,mode))
            using(var execution=query.Execute(database)){
                var rows=SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(execution.Value));
                using var iterator=rows.Cast<object>().GetEnumerator();
                Assert.True(iterator.MoveNext());
                Assert.Equal(reservedRoute,comparison.ActualRoute);
                Assert.Equal(node.OptimizationOperatorId,comparison.ActualOperatorId);
                held=Assert.IsType<long>(comparison.ReservedHashBytes);
                Assert.True(held>0);
                Assert.True(budget.MemoryBytes>=baseline+held);
            }
            Assert.Equal(baseline,budget.MemoryBytes);

            using(var competing=budget.ReserveMemory(budget.AvailableMemoryBytes-held/2)){
                var memoryWithCompeting=budget.MemoryBytes;
                var fallback=ReadAll(mode,deniedRoute);
                Assert.Equal(expected,fallback);
                Assert.Equal(memoryWithCompeting,budget.MemoryBytes);
            }
            Assert.Equal(baseline,budget.MemoryBytes);

            using var stop=new CancellationTokenSource();
            var consumerCanceled=false;
            try{
                using var comparison=ImportedJoinComparison.Begin(site,mode);
                using var execution=query.Execute(database);
                var rows=SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(execution.Value));
                using var iterator=rows.Cast<object>().GetEnumerator();
                Assert.True(iterator.MoveNext());
                Assert.Equal(reservedRoute,comparison.ActualRoute);
                stop.Cancel();
                stop.Token.ThrowIfCancellationRequested();
            }catch(OperationCanceledException error)when(error.CancellationToken==stop.Token){
                consumerCanceled=true;
            }
            Assert.True(consumerCanceled);
            Assert.Equal(baseline,budget.MemoryBytes);
            output.WriteLine(JsonSerializer.Serialize(new{
                OperatorId=node.OptimizationOperatorId,Rows=expected.Length,ReservedBytes=held,RoomUnderPressure=held/2,
                NullOuterKey=includeNull,KeyBits=wideKeys?64:32,ComparedRoutes=new[]{"HashComparison",reservedRoute.ToString(),deniedRoute.ToString()}
            }));

            string[] ReadAll(ImportedJoinComparisonMode trialMode,ImportedJoinLookupRoute route){
                using var comparison=ImportedJoinComparison.Begin(site,trialMode,measureCalibrationInput:false,measureLookupBuild:true);
                using var profiler=QueryProfiler.Begin();
                using var execution=query.Execute(database);
                var rows=SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(execution.Value));
                var result=rows.Cast<object>().Select(row=>JsonSerializer.Serialize(row,row.GetType())).ToArray();
                Assert.Equal(route,comparison.ActualRoute);
                Assert.Equal(node.OptimizationOperatorId,comparison.ActualOperatorId);
                if(route==deniedRoute){
                    Assert.Null(comparison.LookupArrayPayloadBytes);
                }else{
                    Assert.True(Assert.IsType<long>(comparison.LookupArrayPayloadBytes)>0);
                }
                var decision=Assert.Single(profiler.Complete().OptimizationDecisions!.Decisions,item=>item.Site==site);
                Assert.Equal(route.ToString(),decision.Reason);
                if(route==deniedRoute){
                    Assert.Equal("PrimaryKey",decision.ActualRoute);
                    Assert.Equal(trialMode.ToString(),decision.SelectedRoute);
                    Assert.Equal("Excluded",Assert.Single(decision.Candidates,item=>item.Route==trialMode.ToString()).Status);
                }
                return result;
            }
        }finally{
            context.Unload();
        }
    }

    [Theory]
    [InlineData(17,7)]
    [InlineData(29,2)]
    public void TypedCompositeCalibrationSelectsAtTheNormalViewAndHonorsBudgetAndDelay(int seed,int hitsPerEight){
        var generated=GenerateCompositeJoinView();
        var sources=generated.Files.Select(file=>new NativeSourceFile(file.RelativePath,file.Content));
        var artifact=new NativeDatabaseCompiler().Emit(NativeCompilationSnapshot.Create("typed-composite-normal-calibration",sources));
        Assert.True(!artifact.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,artifact.Diagnostics));
        using var image=new MemoryStream(artifact.AssemblyBytes.ToArray());
        var node=Assert.Single(ExecutionPlanDocument.Read(image).SelectMany(plan=>plan.Nodes),
            item=>item.Properties.GetValueOrDefault("OptimizationDecision.ReservedHash")=="ReadSnapshot");
        var site=node.Properties["OptimizationDecision.Site"];
        image.Position=0;
        var context=new AssemblyLoadContext(nameof(TypedCompositeCalibrationSelectsAtTheNormalViewAndHonorsBudgetAndDelay),true);
        try{
            var assembly=context.LoadFromStream(image);
            var type=assembly.GetType(generated.TypeNamespace+"."+generated.DatabaseName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1
            }])!;
            GeneratedDatabaseLoader.Load(database,generated.Tables,new CompositeJoinSeed(seed,hitsPerEight));
            var query=Assert.Single(database.Queries,item=>item.Name=="dbo.Matches");
            var budget=database.ExecutionResources.Budget;
            string[] expected;
            ImportedJoinCalibrationInput input;
            long reservedBytes;
            long hashBytes;
            using(var fixedHash=ImportedJoinComparison.Begin(site,ImportedJoinComparisonMode.Hash,measureCalibrationInput:true,measureLookupBuild:true)){
                expected=Rows();
                input=Assert.IsType<ImportedJoinCalibrationInput>(fixedHash.CalibrationInput);
                hashBytes=Assert.IsType<long>(fixedHash.LookupArrayPayloadBytes);
            }
            Assert.Equal(512*hitsPerEight,expected.Length);
            using(var reservation=ImportedJoinComparison.Begin(site,ImportedJoinComparisonMode.ReservedHash,measureCalibrationInput:false,useTypedCompositeProbe:true)){
                Assert.Equal(expected,Rows());
                reservedBytes=Assert.IsType<long>(reservation.ReservedHashBytes);
            }
            var profile=new ImportedJoinCostCalibration(input,7,9,"typed-composite-contract",DateTimeOffset.UtcNow){
                TypedComposite=new(6,reservedBytes,hashBytes)
            };
            budget.PublishJoinCalibration(assembly,site,profile);
            var selected=Check("ReservedHashTyped","ReservedHashTyped","HashReservedTypedCalibrated");
            Assert.Equal(profile.ComparisonId,selected.CalibrationId);
            var before=budget.MemoryBytes;
            using(var blocker=budget.ReserveMemory(budget.AvailableMemoryBytes-(reservedBytes-1))){
                var occupied=budget.MemoryBytes;
                Check("ReservedHashTyped","PrimaryKeyTyped","PrimaryKeyTypedHashReservationDenied");
                Assert.Equal(occupied,budget.MemoryBytes);
            }
            Assert.Equal(before,budget.MemoryBytes);
            database.CalibrationPreference=new(1,49);
            Check("ReservedHashTyped","ReservedHashTyped","HashReservedTypedCalibrated");
            database.CalibrationPreference=new(2,50);
            var lowMemory=Check("PrimaryKeyTyped","PrimaryKeyTyped","PrimaryKeyTypedCalibrated");
            Assert.Equal(2,lowMemory.CalibrationPolicyRevision);
            using(var fixedHash=ImportedJoinComparison.Begin(site,ImportedJoinComparisonMode.Hash)){
                Assert.Equal(expected,Rows());
                Assert.Equal(ImportedJoinLookupRoute.HashComparison,fixedHash.ActualRoute);
            }
            var slowerReserved=profile with{HashMilliseconds=6,TypedComposite=new(7,reservedBytes,hashBytes)};
            budget.PublishJoinCalibration(assembly,site,slowerReserved);
            database.CalibrationPreference=new(3,10);
            Assert.Equal("ExceedsDelayTolerance",Assert.Single(Check("Hash","Hash","HashCalibrated").Candidates,
                candidate=>candidate.Route=="ReservedHashTyped").Reason);
            database.CalibrationPreference=new(4,20);
            Check("ReservedHashTyped","ReservedHashTyped","HashReservedTypedCalibrated");
            // 照合できた領域が予約量以下なら、省メモリ効果を仮定して遅い方式を選ばない。
            budget.PublishJoinCalibration(assembly,site,slowerReserved with{TypedComposite=new(7,reservedBytes,reservedBytes)});
            Assert.Equal("WorkspaceSavingNotProven",Assert.Single(Check("Hash","Hash","HashCalibrated").Candidates,
                candidate=>candidate.Route=="ReservedHashTyped").Reason);
            budget.PublishJoinCalibration(assembly,site,profile with{Input=input with{StoreRevision=input.StoreRevision+1}});
            Check("Hash","Hash","HashCalibrationMismatch");
            budget.PublishJoinCalibration(typeof(OptimizationDecisionContracts).Assembly,site,profile);
            Check("Hash","Hash","HashSwitchDisabled");
            var learned=DatabaseJoinBenchmark.Calibrate(query,database,site,
                static row=>JsonSerializer.SerializeToUtf8Bytes(row,row!.GetType()));
            Assert.Equal(expected.Length,learned.Rows);
            var learnedProfile=Assert.IsType<ImportedJoinCostCalibration>(learned.DedicatedCalibration?.Profile);
            Assert.Equal(reservedBytes,learnedProfile.TypedComposite?.ReservedBytes);
            Assert.Equal(hashBytes,learnedProfile.TypedComposite?.HashLookupPayloadBytes);
            Assert.Equal(6,learned.Trials.Count(trial=>trial.Iteration>0&&trial.Mode==ImportedJoinComparisonMode.ReservedHash&&trial.TypedCompositeProbe==true));
            Assert.Same(learnedProfile,budget.JoinCalibrations?.Profiles[site]);
            database.CalibrationPreference=new(5,0);
            var learnedTyped=Assert.IsType<TypedCompositeJoinCalibration>(learnedProfile.TypedComposite);
            var fastest=Math.Min(learnedProfile.HashMilliseconds,Math.Min(learnedProfile.PrimaryKeyMilliseconds,learnedTyped.ReservedMilliseconds));
            OptimizationDecision learnedDecision;
            if(learnedProfile.PrimaryKeyMilliseconds==fastest){
                learnedDecision=Check("PrimaryKeyTyped","PrimaryKeyTyped","PrimaryKeyTypedCalibrated");
            }else if(learnedTyped.ReservedMilliseconds==fastest){
                learnedDecision=Check("ReservedHashTyped","ReservedHashTyped","HashReservedTypedCalibrated");
            }else{
                learnedDecision=Check("Hash","Hash","HashCalibrated");
            }
            Assert.Equal(learnedProfile.ComparisonId,learnedDecision.CalibrationId);
            output.WriteLine(JsonSerializer.Serialize(new{Seed=seed,HitsPerEight=hitsPerEight,Rows=expected.Length,ReservedBytes=reservedBytes,HashLookupPayloadBytes=hashBytes,
                Selected=selected.Reason,LowMemory=lowMemory.Reason,LowMemoryPolicyRevision=lowMemory.CalibrationPolicyRevision,
                LearnedRoute=learnedDecision.ActualRoute,learnedProfile.ComparisonId,learnedProfile.Input,learnedProfile.HashMilliseconds,
                PrimaryKeyTypedMilliseconds=learnedProfile.PrimaryKeyMilliseconds,ReservedHashTypedMilliseconds=learnedTyped.ReservedMilliseconds,
                Trials=learned.Trials.Where(trial=>trial.Iteration>0).Select(trial=>new{
                    trial.ExecutionId,Mode=trial.Mode.ToString(),Route=trial.Route.ToString(),trial.Iteration,trial.Milliseconds,trial.TypedCompositeProbe
                }).ToArray()}));

            string[] Rows(){
                using var execution=query.Execute(database);
                return SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(execution.Value)).Cast<object>()
                    .Select(row=>JsonSerializer.Serialize(row,row.GetType())).ToArray();
            }
            OptimizationDecision Check(string choice,string actual,string reason){
                using var profiler=QueryProfiler.Begin();
                Assert.Equal(expected,Rows());
                var decision=Assert.Single(profiler.Complete().OptimizationDecisions!.Decisions,item=>item.Site==site);
                Assert.Equal(node.OptimizationOperatorId,decision.OperatorId);
                Assert.Equal(choice,decision.SelectedRoute);
                Assert.Equal(actual,decision.ActualRoute);
                Assert.Equal(reason,decision.Reason);
                return decision;
            }
        }finally{
            context.Unload();
        }
    }

    [Fact]
    public async Task PublishedTypedJoinCalibrationKeepsOnlyVerifiedCurrentDataAcrossRestart(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"typed-join-job-"+Guid.NewGuid().ToString("N"));
        var generated=GenerateCompositeJoinView();
        var definition=new Definition("typed-join-job",generated.DatabaseName,DefinitionKind.Database,
            $"{generated.TypeNamespace}.{generated.DatabaseName}","",new("typed-join-job",generated.Files.Select(file=>new SourceFile(file.RelativePath,file.Content)).ToArray(),[]));
        var owner=LocalOwnerIdentity.Capture().Account();
        var request=new ObjectExecutionRequest(definition.Database,"dbo.Matches",[],ExpectedVersion:1){MeasurementMode=ObjectExecutionMeasurementMode.Profiled};
        const long wide=1L<<34;
        PublishedJoinCalibrationAttempt accepted;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new ManagementService(store,null,startAuditWorker:false)){
            global::Management.Tests.NativeWorkflow.Publish(service,owner,definition);
            var writes=Enumerable.Range(1,96).Select(id=>new TableRowChange("dbo.LeftRows",TableRowChangeKind.Insert,
                Values:ManagementJson.Element(new{Id=id,MatchA=id%2+1,MatchB=wide})))
                .Append(new("dbo.RightRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{A=1,B=wide,Payload=11})))
                .Append(new("dbo.RightRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{A=2,B=wide,Payload=22}))).ToArray();
            await service.CommitRowsAsync(owner,new(definition.Database,1,Guid.NewGuid(),writes));
            Assert.Null((await Read(service)).Decision.CalibrationId);
            using(store.QueryActivity.BeginQuery()){
                Assert.Null(await service.RunPublishedJoinCalibrationAsync(definition.Id,request.ObjectId,TimeSpan.FromSeconds(20)));
            }
            accepted=Assert.IsType<PublishedJoinCalibrationAttempt>(await service.RunPublishedJoinCalibrationAsync(definition.Id,request.ObjectId,TimeSpan.FromSeconds(20)));
            Assert.True(accepted.State==PublishedJoinCalibrationState.Verified,ManagementJson.Element(accepted).GetRawText());
            var check=Assert.IsType<DatabaseJoinCalibrationVerification>(accepted.Verification);
            var timing=Assert.IsType<DatabaseJoinBenchmarkCalibration>(accepted.Timing);
            Assert.Equal(96,check.Rows);
            Assert.DoesNotContain(timing.Trials,trial=>trial.ExecutionId==check.BaselineExecutionId||trial.ExecutionId==check.SelectedExecutionId);
            Assert.Equal(18,timing.Trials.Count(trial=>trial.Iteration>0));
            Assert.Equal(timing.Profile!.ComparisonId,(await Read(service)).Decision.CalibrationId);
            Assert.Equal(accepted.RunId,(await service.RunPublishedJoinCalibrationAsync(definition.Id,request.ObjectId,TimeSpan.FromSeconds(20)))?.RunId);
            output.WriteLine(ManagementJson.Element(accepted).GetRawText());
        }
        using(var store=new ManagementStore(root))
        using(var service=new ManagementService(store,null,startAuditWorker:false)){
            var version=Assert.IsType<DefinitionVersion>(store.Read<DefinitionVersion>("active",definition.Id));
            var saved=Assert.Single(store.ReadPublishedJoinCalibrationAttempts(version));
            Assert.Equal(accepted.RunId,saved.RunId);
            Assert.Equal(accepted.Target.OperatorId,saved.Target.OperatorId);
            Assert.Equal(accepted.Timing!.Profile,saved.Timing?.Profile);
            Assert.Equal(accepted.Verification,saved.Verification);
            var restored=await Read(service);
            Assert.Equal(accepted.Timing.Profile!.ComparisonId,restored.Decision.CalibrationId);
            Assert.Equal(accepted.Verification!.ActualRoute.ToString(),restored.Decision.Reason);
            var row=(await service.ReadRowsAsync(owner,new(definition.Database,"dbo.RightRows"))).Rows[0];
            var a=row.Key.EnumerateObject().Single(property=>property.Name.Equals("A",StringComparison.OrdinalIgnoreCase)).Value.GetInt32();
            Assert.Equal(1,(await service.CommitRowsAsync(owner,new(definition.Database,1,Guid.NewGuid(),[
                new("dbo.RightRows",TableRowChangeKind.Replace,row.Key,row.Stamp,ManagementJson.Element(new{A=a,B=wide,Payload=110}))
            ]))).ChangedRows);
            var changed=await Read(service);
            Assert.Null(changed.Decision.CalibrationId);
            Assert.Equal(restored.Rows.Length,changed.Rows.Length);
            Assert.NotEqual(restored.Rows,changed.Rows);
        }
        using(var store=new ManagementStore(root))
        using(var service=new ManagementService(store,null,startAuditWorker:false)){
            Assert.Null((await Read(service)).Decision.CalibrationId);
            var renewed=Assert.IsType<PublishedJoinCalibrationAttempt>(await service.RunPublishedJoinCalibrationAsync(definition.Id,request.ObjectId,TimeSpan.FromSeconds(20)));
            Assert.True(renewed.State==PublishedJoinCalibrationState.Verified,ManagementJson.Element(renewed).GetRawText());
            Assert.NotEqual(accepted.RunId,renewed.RunId);
            Assert.Equal(accepted.Position!.WalId,renewed.Position!.WalId);
            Assert.True(renewed.Position.AppliedLsn>accepted.Position.AppliedLsn);
            Assert.Equal(renewed.Timing!.Profile!.ComparisonId,(await Read(service)).Decision.CalibrationId);
            var archived=Assert.IsType<PublishedJoinCalibrationAttempt>(store.Read<PublishedJoinCalibrationAttempt>(
                "published-join-calibration",accepted.RunId.ToString("N")));
            Assert.Equal(accepted.Verification,archived.Verification);
            service.SaveCalibrationSettings(owner,new("db:"+definition.Id,0,5));
            var policyChanged=await Read(service);
            Assert.Equal("HashCalibrationMismatch",policyChanged.Decision.Reason);
            Assert.Equal(96,policyChanged.Rows.Length);
            output.WriteLine(ManagementJson.Element(renewed).GetRawText());
            var underNewPolicy=Assert.IsType<PublishedJoinCalibrationAttempt>(await service.RunPublishedJoinCalibrationAsync(
                definition.Id,request.ObjectId,TimeSpan.FromSeconds(20)));
            Assert.Equal(PublishedJoinCalibrationState.Verified,underNewPolicy.State);
            // 再起動時に前段の比較IDが欠ける管理記録を投入し、通常入口に反映しないことを確かめる。
            var reservation=Assert.IsType<PublishedCalibrationReservation>(store.ReadPublishedCalibrationReservation(definition.Id));
            Assert.True(store.SavePublishedJoinCalibrationAttempt(reservation,underNewPolicy with{
                RunId=Guid.NewGuid(),Round=2,EarlierComparisons=[new("missing-prior-site","missing-prior-comparison",null)]
            }));
        }
        using(var store=new ManagementStore(root))
        using(var service=new ManagementService(store,null,startAuditWorker:false)){
            Assert.Null((await Read(service)).Decision.CalibrationId);
        }

        async Task<(OptimizationDecision Decision,string[] Rows)> Read(ManagementService service){
            var response=await service.ExecuteObjectAsync(owner,request);
            return (Assert.Single(response.Profile!.OptimizationDecisions!.Decisions,item=>item.Kind=="JoinLookup"),
                response.Rows.Select(row=>row.GetRawText()).ToArray());
        }
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("rows")]
    [InlineData("policy")]
    public async Task PublishedTypedJoinCalibrationResumesOnlyTheMatchingCompletedTrials(string change){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"typed-resume-"+Guid.NewGuid().ToString("N"));
        var generated=GenerateCompositeJoinView();
        var definition=new Definition("typed-resume",generated.DatabaseName,DefinitionKind.Database,
            $"{generated.TypeNamespace}.{generated.DatabaseName}","",new("typed-resume",generated.Files.Select(file=>new SourceFile(file.RelativePath,file.Content)).ToArray(),[]));
        var owner=LocalOwnerIdentity.Capture().Account();
        var request=new ObjectExecutionRequest(definition.Database,"dbo.Matches",[],ExpectedVersion:1){MeasurementMode=ObjectExecutionMeasurementMode.Profiled};
        const long wide=1L<<34;
        PublishedJoinCalibrationAttempt stopped;
        DatabaseJoinCalibrationCheckpoint saved;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new ManagementService(store,null,startAuditWorker:false)){
            global::Management.Tests.NativeWorkflow.Publish(service,owner,definition);
            await service.CommitRowsAsync(owner,new(definition.Database,1,Guid.NewGuid(),Enumerable.Range(1,4)
                .Select(id=>new TableRowChange("dbo.LeftRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=id,MatchA=id%2+1,MatchB=wide})))
                .Append(new("dbo.RightRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{A=1,B=wide,Payload=11})))
                .Append(new("dbo.RightRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{A=2,B=wide,Payload=22}))).ToArray()));
            stopped=Assert.IsType<PublishedJoinCalibrationAttempt>(await service.RunPublishedJoinCalibrationAsync(
                definition.Id,request.ObjectId,TimeSpan.FromSeconds(20),observeSteadyProgress:(progress,token)=>{
                    if(progress.Trials.Length==5){
                        using var foreground=store.QueryActivity.BeginQuery();
                        Assert.True(token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)));
                    }
                }));
            Assert.Equal(PublishedJoinCalibrationState.Interrupted,stopped.State);
            Assert.Equal("ForegroundQuery",stopped.Reason);
            Assert.Null(stopped.Timing);
            Assert.Null(stopped.Verification);
            saved=Assert.IsType<DatabaseJoinCalibrationCheckpoint>(stopped.Checkpoint);
            Assert.Equal(5,saved.Trials.Length);
            Assert.Null(store.ReadPublishedJoinCalibrationAttempt(stopped.Target));
            Assert.Equal(stopped.RunId,store.ReadPublishedJoinCalibrationResume(stopped.Target)?.RunId);
            Assert.Null((await Read(service)).Decision.CalibrationId);
        }
        using(var store=new ManagementStore(root))
        using(var service=new ManagementService(store,null,startAuditWorker:false)){
            Assert.Equal(stopped.RunId,store.ReadPublishedJoinCalibrationResume(stopped.Target)?.RunId);
            Assert.Null((await Read(service)).Decision.CalibrationId);
            var expected=new[]{11,11,22,22};
            if(change=="rows"){
                var row=(await service.ReadRowsAsync(owner,new(definition.Database,"dbo.RightRows"))).Rows[0];
                var a=row.Key.EnumerateObject().Single(property=>property.Name.Equals("A",StringComparison.OrdinalIgnoreCase)).Value.GetInt32();
                var other=33-a*11;
                expected=[other,other,110,110];
                await service.CommitRowsAsync(owner,new(definition.Database,1,Guid.NewGuid(),[
                    new("dbo.RightRows",TableRowChangeKind.Replace,row.Key,row.Stamp,ManagementJson.Element(new{A=a,B=wide,Payload=110}))
                ]));
            }else if(change=="policy"){
                service.SaveCalibrationSettings(owner,new("db:"+definition.Id,0,10));
            }
            DatabaseJoinCalibrationCheckpoint? firstFresh=null;
            var accepted=Assert.IsType<PublishedJoinCalibrationAttempt>(await service.RunPublishedJoinCalibrationAsync(
                definition.Id,request.ObjectId,TimeSpan.FromSeconds(20),observeSteadyProgress:(progress,_)=>firstFresh??=progress));
            output.WriteLine(ManagementJson.Element(new{Change=change,Saved=saved,FirstFresh=firstFresh}).GetRawText());
            Assert.True(accepted.State==PublishedJoinCalibrationState.Verified,ManagementJson.Element(accepted).GetRawText());
            Assert.NotEqual(stopped.RunId,accepted.RunId);
            var steady=accepted.Timing!.Trials.Where(trial=>trial.Iteration>0).ToArray();
            Assert.Equal(18,steady.Length);
            Assert.Equal(18,steady.Select(trial=>trial.ExecutionId).Distinct().Count());
            if(change=="unchanged"){
                Assert.Equal(5,accepted.ReusedSteadyTrials);
                Assert.Equal(stopped.RunId,accepted.ResumedFromRunId);
                Assert.Equal(saved.Trials,steady.Take(5));
                Assert.Equal(saved.Position,accepted.Position);
            }else{
                Assert.Equal(0,accepted.ReusedSteadyTrials);
                Assert.Null(accepted.ResumedFromRunId);
                Assert.Empty(steady.Select(trial=>trial.ExecutionId).Intersect(saved.Trials.Select(trial=>trial.ExecutionId)));
            }
            Assert.Null(store.ReadPublishedJoinCalibrationResume(stopped.Target));
            Assert.DoesNotContain(steady,item=>item.ExecutionId==accepted.Verification!.BaselineExecutionId||
                item.ExecutionId==accepted.Verification.SelectedExecutionId);
            var normal=await Read(service);
            Assert.Equal(expected,normal.Values);
            Assert.Equal(accepted.Timing.Profile!.ComparisonId,normal.Decision.CalibrationId);
            output.WriteLine(ManagementJson.Element(new{Change=change,Interrupted=stopped,Accepted=accepted,normal.Values,normal.Decision}).GetRawText());
        }

        async Task<(OptimizationDecision Decision,int[] Values)> Read(ManagementService service){
            var result=await service.ExecuteObjectAsync(owner,request);
            return (Assert.Single(result.Profile!.OptimizationDecisions!.Decisions,item=>item.Kind=="JoinLookup"),
                result.Rows.Select(row=>row.EnumerateObject().Single().Value.GetInt32()).Order().ToArray());
        }
    }

    [Fact]
    public async Task PublishedTypedJoinCalibrationWorkerRunsAfterPublicationAndAfterRowChange(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"typed-join-worker-"+Guid.NewGuid().ToString("N"));
        var generated=GenerateCompositeJoinView();
        var definition=new Definition("typed-join-worker",generated.DatabaseName,DefinitionKind.Database,
            $"{generated.TypeNamespace}.{generated.DatabaseName}","",new("typed-join-worker",generated.Files.Select(file=>new SourceFile(file.RelativePath,file.Content)).ToArray(),[]));
        var owner=LocalOwnerIdentity.Capture().Account();
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new ManagementService(store,null,startAuditWorker:false);
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(75));
        service.StartPublishedJoinCalibrationWorker();
        DefinitionVersion version;
        const long wide=1L<<34;
        using(store.QueryActivity.BeginQuery()){
            global::Management.Tests.NativeWorkflow.Publish(service,owner,definition);
            await service.CommitRowsAsync(owner,new(definition.Database,1,Guid.NewGuid(),Enumerable.Range(1,32)
                .Select(id=>new TableRowChange("dbo.LeftRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=id,MatchA=1,MatchB=wide})))
                .Append(new("dbo.RightRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{A=1,B=wide,Payload=11}))).ToArray()),deadline.Token);
            version=Assert.IsType<DefinitionVersion>(store.Read<DefinitionVersion>("active",definition.Id));
            Assert.Empty(store.ReadPublishedJoinCalibrationAttempts(version));
        }
        var first=await VerifiedAfter(null);
        await service.CommitRowsAsync(owner,new(definition.Database,1,Guid.NewGuid(),[
            new("dbo.LeftRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=33,MatchA=1,MatchB=wide}))
        ]),deadline.Token);
        var second=await VerifiedAfter(first.RunId);
        var response=await service.ExecuteObjectAsync(owner,new(definition.Database,"dbo.Matches",[],ExpectedVersion:1){
            MeasurementMode=ObjectExecutionMeasurementMode.Profiled
        },deadline.Token);
        var decision=Assert.Single(response.Profile!.OptimizationDecisions!.Decisions,item=>item.Kind=="JoinLookup");
        Assert.Equal(second.Timing!.Profile!.ComparisonId,decision.CalibrationId);
        Assert.Equal(32,first.Verification!.Rows);
        Assert.Equal(33,second.Verification!.Rows);
        Assert.Equal(33,response.Rows.Length);
        Assert.Single(response.Rows.Select(row=>row.GetRawText()).Distinct(StringComparer.Ordinal));
        output.WriteLine(ManagementJson.Element(new{Initial=first,Updated=second,decision.CalibrationId,decision.ActualRoute}).GetRawText());

        async Task<PublishedJoinCalibrationAttempt> VerifiedAfter(Guid? previous){
            while(true){
                if(store.ReadPublishedJoinCalibrationAttempts(version).SingleOrDefault() is {State:PublishedJoinCalibrationState.Verified} attempt&&attempt.RunId!=previous){
                    return attempt;
                }
                await Task.Delay(100,deadline.Token);
            }
        }
    }

    [Fact]
    public async Task PublishedTypedJoinCalibratesBothIndependentInputsInOrder(){
        const string branch="SELECT r.Payload FROM dbo.LeftRows l INNER JOIN dbo.RightRows r ON l.MatchB=r.B AND r.A=l.MatchA";
        var generated=GenerateCompositeJoinView($"SELECT a.Payload FROM ({branch}) a INNER JOIN ({branch}) b ON a.Payload=b.Payload");
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"typed-independent-"+Guid.NewGuid().ToString("N"));
        var definition=new Definition("typed-independent",generated.DatabaseName,DefinitionKind.Database,
            $"{generated.TypeNamespace}.{generated.DatabaseName}","",new("typed-independent",generated.Files.Select(file=>new SourceFile(file.RelativePath,file.Content)).ToArray(),[]));
        var owner=LocalOwnerIdentity.Capture().Account();
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(75));
        const long wide=1L<<34;
        Guid[] runs;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new ManagementService(store,null,startAuditWorker:false)){
            global::Management.Tests.NativeWorkflow.Publish(service,owner,definition);
            var plans=service.QueryPlans(owner,new(definition.Id,"dbo.Matches",ExpectedVersion:1)).Selection.Plans;
            Assert.Equal(2,plans.SelectMany(plan=>plan.Nodes).Count(node=>node.Properties.ContainsKey("OptimizationDecision.TypedCompositeCalibration")));
            await service.CommitRowsAsync(owner,new(definition.Database,1,Guid.NewGuid(),Enumerable.Range(1,4)
                .Select(id=>new TableRowChange("dbo.LeftRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=id,MatchA=id%2+1,MatchB=wide})))
                .Append(new("dbo.RightRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{A=1,B=wide,Payload=11})))
                .Append(new("dbo.RightRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{A=2,B=wide,Payload=22}))).ToArray()),deadline.Token);
            var version=Assert.IsType<DefinitionVersion>(store.Read<DefinitionVersion>("active",definition.Id));
            service.StartPublishedJoinCalibrationWorker();
            PublishedJoinCalibrationAttempt[] attempts;
            while(true){
                attempts=store.ReadPublishedJoinCalibrationAttempts(version).OrderBy(item=>item.Round).ToArray();
                if(attempts.Length>=2){break;}
                await Task.Delay(100,deadline.Token);
            }
            Assert.Equal([1,2],attempts.Select(item=>item.Round));
            Assert.All(attempts,item=>Assert.True(item.State==PublishedJoinCalibrationState.Verified,ManagementJson.Element(item).GetRawText()));
            Assert.Empty(attempts[0].EarlierComparisons);
            var first=Assert.Single(attempts[1].EarlierComparisons);
            Assert.Equal(attempts[0].Target.Site,first.Site);
            Assert.Equal(attempts[0].Timing!.Profile!.ComparisonId,first.ComparisonId);
            runs=attempts.Select(item=>item.RunId).ToArray();
            await Check(service,attempts);
        }
        using(var store=new ManagementStore(root))
        using(var service=new ManagementService(store,null,startAuditWorker:false)){
            var version=Assert.IsType<DefinitionVersion>(store.Read<DefinitionVersion>("active",definition.Id));
            var attempts=store.ReadPublishedJoinCalibrationAttempts(version).OrderBy(item=>item.Round).ToArray();
            Assert.Equal(runs,attempts.Select(item=>item.RunId));
            await Check(service,attempts);
        }

        async Task Check(ManagementService service,PublishedJoinCalibrationAttempt[] attempts){
            var response=await service.ExecuteObjectAsync(owner,new(definition.Database,"dbo.Matches",[],ExpectedVersion:1){
                MeasurementMode=ObjectExecutionMeasurementMode.Profiled
            },deadline.Token);
            Assert.Equal([11,11,11,11,22,22,22,22],response.Rows.Select(row=>row.EnumerateObject().Single().Value.GetInt32()).Order());
            var snapshot=response.Profile!.OptimizationDecisions!;
            foreach(var attempt in attempts){
                var actual=Assert.Single(snapshot.Decisions,item=>item.Kind=="JoinLookup"&&item.Site==attempt.Target.Site);
                Assert.Equal(attempt.Target.OperatorId,actual.OperatorId);
                Assert.Equal(attempt.Timing!.Profile!.ComparisonId,actual.CalibrationId);
                Assert.Equal(attempt.Verification!.ActualRoute.ToString(),actual.Reason);
                Assert.Equal(response.Rows.Length,attempt.Verification.Rows);
            }
            output.WriteLine(ManagementJson.Element(new{Attempts=attempts,Execution=snapshot}).GetRawText());
        }
    }

    [Fact]
    public void PublishedCompositeJoinReservesOnlyAnExactPrimaryKey(){
        var generated=GenerateCompositeJoinView();
        var sources=generated.Files.Select(file=>new NativeSourceFile(file.RelativePath,file.Content));
        var artifact=new NativeDatabaseCompiler().Emit(NativeCompilationSnapshot.Create("reserved-composite-join",sources));
        Assert.True(!artifact.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,artifact.Diagnostics));
        using var image=new MemoryStream(artifact.AssemblyBytes.ToArray());
        var plans=ExecutionPlanDocument.Read(image);
        var node=Assert.Single(plans.SelectMany(plan=>plan.Nodes),
            item=>item.Properties.GetValueOrDefault("OptimizationDecision.ReservedHash")=="ReadSnapshot");
        Assert.False(node.Properties.ContainsKey("OptimizationDecision.ReservedHashInt32"));
        var site=node.Properties["OptimizationDecision.Site"];
        image.Position=0;
        var context=new AssemblyLoadContext(nameof(PublishedCompositeJoinReservesOnlyAnExactPrimaryKey),true);
        try{
            var assembly=context.LoadFromStream(image);
            var type=assembly.GetType(generated.TypeNamespace+"."+generated.DatabaseName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1
            }])!;
            GeneratedDatabaseLoader.Load(database,generated.Tables,new CompositeJoinSeed());
            var query=Assert.Single(database.Queries,item=>item.Name=="dbo.Matches");
            var budget=database.ExecutionResources.Budget;
            var baseline=budget.MemoryBytes;
            var hash=Read(query,ImportedJoinComparisonMode.Hash,ImportedJoinLookupRoute.HashComparison);
            Assert.Equal(new[]{11,11,17,22},hash.Rows.Order());
            Assert.Equal(hash.Rows,Read(query,ImportedJoinComparisonMode.PrimaryKey,ImportedJoinLookupRoute.PrimaryKey).Rows);
            var reserved=Read(query,ImportedJoinComparisonMode.ReservedHash,ImportedJoinLookupRoute.HashReserved);
            Assert.Equal(hash.Rows,reserved.Rows);
            Assert.Equal(hash.Rows,Read(query,ImportedJoinComparisonMode.PrimaryKey,ImportedJoinLookupRoute.PrimaryKey,typed:true).Rows);
            var typed=Read(query,ImportedJoinComparisonMode.ReservedHash,ImportedJoinLookupRoute.HashReserved,typed:true);
            Assert.Equal(hash.Rows,typed.Rows);
            Assert.Equal(reserved.Held,typed.Held);
            var required=Assert.IsType<long>(reserved.Held);
            Assert.True(required>0);
            Assert.Equal(baseline,budget.MemoryBytes);
            using(var competing=budget.ReserveMemory(budget.AvailableMemoryBytes-required)){
                var occupied=budget.MemoryBytes;
                var exact=Read(query,ImportedJoinComparisonMode.ReservedHash,ImportedJoinLookupRoute.HashReserved,typed:true);
                Assert.Equal(hash.Rows,exact.Rows);
                Assert.Equal(required,exact.Held);
                Assert.Equal(occupied,budget.MemoryBytes);
            }
            Assert.Equal(baseline,budget.MemoryBytes);
            using(var competing=budget.ReserveMemory(budget.AvailableMemoryBytes-(required-1))){
                var occupied=budget.MemoryBytes;
                var denied=Read(query,ImportedJoinComparisonMode.ReservedHash,ImportedJoinLookupRoute.PrimaryKeyHashReservationDenied,typed:true);
                Assert.Equal(hash.Rows,denied.Rows);
                Assert.Null(denied.Held);
                Assert.Equal(occupied,budget.MemoryBytes);
            }
            Assert.Equal(baseline,budget.MemoryBytes);
            using(var comparison=ImportedJoinComparison.Begin(site,ImportedJoinComparisonMode.ReservedHash,measureCalibrationInput:false,useTypedCompositeProbe:true)){
                using var execution=query.Execute(database);
                using var rows=SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(execution.Value)).Cast<object>().GetEnumerator();
                Assert.True(rows.MoveNext());
                Assert.Equal(ImportedJoinLookupRoute.HashReserved,comparison.ActualRoute);
                Assert.True(comparison.UsedTypedCompositeProbe);
                Assert.Equal(baseline+required,budget.MemoryBytes);
            }
            Assert.Equal(baseline,budget.MemoryBytes);
            foreach(var name in new[]{"dbo.PartialMatch","dbo.WidenedMatch"}){
                var other=Assert.Single(database.Queries,item=>item.Name==name);
                using var execution=other.Execute(database);
                Assert.NotEmpty(SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(execution.Value)).Cast<object>());
            }
            output.WriteLine(JsonSerializer.Serialize(new{
                OperatorId=node.OptimizationOperatorId,Rows=hash.Rows,reserved.Held,ExactBudget=required,DeniedBudget=required-1,InputRows=8,BuildRows=4,
                PairOrder=new[]{"B","A"},PrimaryKeyOrder=new[]{"A","B"},
                ComparedRoutes=new[]{"HashComparison","PrimaryKey","HashReserved","PrimaryKeyHashReservationDenied"}
            }));
            var compare=typeof(DatabaseJoinBenchmark).GetMethod("CompareReservedHash",
                global::System.Reflection.BindingFlags.Static|global::System.Reflection.BindingFlags.NonPublic)!;
            Func<object?,ReadOnlyMemory<byte>> encode=row=>JsonSerializer.SerializeToUtf8Bytes(row,row!.GetType());
            var json=new JsonSerializerOptions();
            json.Converters.Add(new global::System.Text.Json.Serialization.JsonStringEnumConverter());
            foreach(var (seed,hits) in new[]{(17,7),(29,2)}){
                using var workload=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{
                    RecordSerialization=DatabaseRecordSerialization.CanonicalV1
                }])!;
                GeneratedDatabaseLoader.Load(workload,generated.Tables,new CompositeJoinSeed(seed,hits));
                var target=Assert.Single(workload.Queries,item=>item.Name=="dbo.Matches");
                var benchmark=Assert.IsType<DatabaseJoinBenchmarkResult>(CompiledFixtureCall.Invoke(compare,null,
                    [target,workload,site,encode,CancellationToken.None]));
                Assert.Equal(512*hits,benchmark.Rows);
                foreach(var (mode,route) in new[]{
                    (ImportedJoinComparisonMode.Hash,ImportedJoinLookupRoute.HashComparison),
                    (ImportedJoinComparisonMode.PrimaryKey,ImportedJoinLookupRoute.PrimaryKey),
                    (ImportedJoinComparisonMode.ReservedHash,ImportedJoinLookupRoute.HashReserved)
                }){
                    var trials=benchmark.Trials.Where(trial=>trial.Mode==mode).ToArray();
                    Assert.Single(trials,trial=>trial.Iteration==0);
                    Assert.True(trials.Count(trial=>trial.Iteration>0)>=6);
                    Assert.All(trials,trial=>{
                        Assert.Equal(route,trial.Route);
                        Assert.Equal(node.OptimizationOperatorId,trial.OperatorId);
                    });
                }
                var stages=Assert.IsType<JoinLookupStageObservation[]>(benchmark.LookupStageObservations);
                Assert.Equal(21,stages.Length);
                Assert.All(stages,item=>{
                    Assert.Equal(node.OptimizationOperatorId,item.OperatorId);
                    Assert.Equal(benchmark.Rows,item.Rows);
                    Assert.DoesNotContain(benchmark.Trials,trial=>trial.ExecutionId==item.ExecutionId);
                    if(item.Mode=="PrimaryKey"){
                        Assert.Null(item.LookupArrayPayloadBytes);
                    }else{
                        Assert.True(Assert.IsType<long>(item.LookupArrayPayloadBytes)>0);
                    }
                });
                output.WriteLine(JsonSerializer.Serialize(new{
                    Seed=seed,HitsPerEight=hits,InputRows=4096,BuildRows=64,benchmark.Rows,benchmark.Trials,
                    Stages=stages,Basis=benchmark.DedicatedCalibration
                },json));
            }

            (int[] Rows,long? Held) Read(DatabaseQuery target,ImportedJoinComparisonMode mode,ImportedJoinLookupRoute route,bool typed=false){
                using var comparison=ImportedJoinComparison.Begin(site,mode,measureCalibrationInput:false,measureLookupBuild:true,
                    useTypedCompositeProbe:typed);
                using var execution=target.Execute(database);
                var rows=SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(execution.Value)).Cast<object>()
                    .Select(row=>JsonSerializer.SerializeToElement(row,row.GetType()).GetProperty("Payload").GetInt32()).ToArray();
                Assert.Equal(route,comparison.ActualRoute);
                Assert.Equal(node.OptimizationOperatorId,comparison.ActualOperatorId);
                Assert.Equal(typed,comparison.UsedTypedCompositeProbe);
                return (rows,comparison.ReservedHashBytes);
            }
        }finally{
            context.Unload();
        }
    }

    [Fact]
    public void PublishedJoinDoesNotOfferInt32LookupForA64BitKey(){
        var generated=GenerateTwoJoinView(wideKeys:true);
        var sources=generated.Files.Select(file=>new NativeSourceFile(file.RelativePath,file.Content));
        var artifact=new NativeDatabaseCompiler().Emit(NativeCompilationSnapshot.Create("reserved-join-int64",sources));
        Assert.True(!artifact.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,artifact.Diagnostics));
        using var image=new MemoryStream(artifact.AssemblyBytes.ToArray());
        var nodes=ExecutionPlanDocument.Read(image).SelectMany(plan=>plan.Nodes).ToArray();
        Assert.Contains(nodes,item=>item.Properties.GetValueOrDefault("OptimizationDecision.ReservedHash")=="ReadSnapshot");
        Assert.DoesNotContain(nodes,item=>item.Properties.ContainsKey("OptimizationDecision.ReservedHashInt32"));
    }

    [Fact]
    public void ImportedJoinLookupStagesTreatARepeatedMissingBuildBoundaryAsUnavailable(){
        const string site="legacy-join-without-build-end";
        using var trial=ImportedJoinComparison.Begin(site,ImportedJoinComparisonMode.Hash,measureCalibrationInput:false,measureLookupBuild:true);
        Assert.Equal(ImportedJoinLookupRoute.HashComparison,ImportedJoinComparison.Observe(site,ImportedJoinLookupRoute.HashSwitchDisabled,2));
        Assert.Equal(0,trial.LookupBuild.Builds);
        Assert.Equal(ImportedJoinLookupRoute.HashComparison,ImportedJoinComparison.Observe(site,ImportedJoinLookupRoute.HashSwitchDisabled,2));
        ImportedJoinComparison.RecordLookupBuildComplete(site);
        Assert.Equal(0,trial.LookupBuild.Builds);
        Assert.Equal(2,trial.ActualOperatorId);
    }

    [Fact]
    public void ResidentJoinModelRanksOrdinaryHashInBothScenariosAndRequiresItsMeasuredBasis(){
        var oldAnchor=JsonSerializer.Deserialize<ResidentJoinKernelProfile.Anchor>("""
            {"InnerRows":64,"BuildNanoseconds":4000,"HashHitNanoseconds":30,"HashMissNanoseconds":30,
             "PointHitNanoseconds":700,"PointMissNanoseconds":600}
            """)!;
        var prior=new ResidentJoinKernelProfile(Guid.NewGuid(),ProfileEvidence.Current.LibraryVersion,1,1,[],[oldAnchor]);
        var current=prior with{Anchors=[oldAnchor with{
            OrdinaryHash=new(2000,10,10),NullLiftedOrdinaryHash=new(10000,200,200)
        }]};
        var input=new ImportedJoinCalibrationInput(4096,64,(ulong)QueryStorageResidency.Resident,(ulong)QueryStorageResidency.Resident,1,1,1<<20);
        var decision=current.Decide(input,false);
        Assert.Equal("Hash",decision.SelectedRoute);
        Assert.Equal(false,decision.NullLiftedKey);
        Assert.True(decision.OrdinaryHashHitMilliseconds<decision.HashHitMilliseconds);
        Assert.True(decision.OrdinaryHashMissMilliseconds<decision.HashMissMilliseconds);
        Assert.Equal("ReservedHash",current.Decide(input,true).SelectedRoute);
        Assert.Equal("JoinKeyShapeUnavailable",current.Decide(input,null).Status);
        var disagree=current with{Anchors=[current.Anchors[0] with{OrdinaryHash=new(2000,10,3000)}]};
        var ambiguous=disagree.Decide(input,false);
        Assert.Equal("HitScenariosDisagree",ambiguous.Status);
        Assert.Null(ambiguous.SelectedRoute);
        var old=prior.Decide(input,false);
        Assert.Equal("OrdinaryHashBasisUnavailable",old.Status);
        Assert.Null(old.OrdinaryHashHitMilliseconds);
        Assert.Equal("Int32HashBasisUnavailable",current.Decide(input,true,supportsInt32Hash:true).Status);
        var withInteger=current with{Anchors=[current.Anchors[0] with{ReservedInt32Hash=new(2000,10,10)}]};
        Assert.Equal("PrimaryKey",withInteger.Decide(input with{OuterRows=1},true,supportsInt32Hash:true).SelectedRoute);
        Assert.Equal("HitScenariosDisagree",withInteger.Decide(input with{OuterRows=3},true,supportsInt32Hash:true).Status);
        Assert.Equal("ReservedHashInt32",withInteger.Decide(input with{OuterRows=5},true,supportsInt32Hash:true).SelectedRoute);
        Assert.Equal("ReservedHash",withInteger.Decide(input,true).SelectedRoute);
    }

    [Fact]
    public void ResidentJoinModelSelectsReservedHashAndRecordsReservationDenial(){
        var generated=GenerateTwoJoinView();
        var source=generated.Files.Select(file=>new NativeSourceFile(file.RelativePath,file.Content));
        var artifact=new NativeDatabaseCompiler().Emit(NativeCompilationSnapshot.Create("resident-hash-join",source));
        Assert.True(!artifact.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,artifact.Diagnostics));
        using var image=new MemoryStream(artifact.AssemblyBytes.ToArray());
        var node=Assert.Single(ExecutionPlanDocument.Read(image).SelectMany(plan=>plan.Nodes),
            item=>item.Properties.GetValueOrDefault("OptimizationDecision.ResidentModel")=="ResidentInt32");
        Assert.Equal("ReadSnapshot",node.Properties.GetValueOrDefault("OptimizationDecision.ResidentReservedHashInt32"));
        var site=node.Properties["OptimizationDecision.Site"];
        image.Position=0;
        var context=new AssemblyLoadContext(nameof(ResidentJoinModelSelectsReservedHashAndRecordsReservationDenial),true);
        try{
            var assembly=context.LoadFromStream(image);
            var type=assembly.GetType(generated.TypeNamespace+"."+generated.DatabaseName,true)!;
            // 採否を測る試行とは別に、任意のマシンで予約と失敗経路を検証できる単価を使う。
            var reservationCase=new ResidentJoinKernelProfile(Guid.NewGuid(),ProfileEvidence.Current.LibraryVersion,Environment.ProcessorCount,0,[],
                [new(64,100,10,10,700,500){NullLiftedOrdinaryHash=new(10000,100,100),ReservedInt32Hash=new(20000,200,200)}]);
            var ordinaryCase=reservationCase with{ComparisonId=Guid.NewGuid(),Anchors=[reservationCase.Anchors[0] with{
                NullLiftedOrdinaryHash=new(50,1,1)
            }]};
            var int32Case=reservationCase with{ComparisonId=Guid.NewGuid(),Anchors=[reservationCase.Anchors[0] with{
                ReservedInt32Hash=new(20,1,1)
            }]};
            var compare=typeof(DatabaseJoinBenchmark).GetMethod("CompareReservedHashInt32",
                global::System.Reflection.BindingFlags.Static|global::System.Reflection.BindingFlags.NonPublic)!;
            Func<object?,ReadOnlyMemory<byte>> encode=row=>JsonSerializer.SerializeToUtf8Bytes(row,row!.GetType());
            var timingJson=new JsonSerializerOptions();
            timingJson.Converters.Add(new global::System.Text.Json.Serialization.JsonStringEnumConverter());
            var freshProfiles=new Dictionary<int,(ResidentJoinKernelProfile Profile,ResidentJoinDecision Decision,ImportedJoinLookupRoute Route)>();
            foreach(var (seed,hitsPerEight,outerRows) in new[]{(17,7,4096),(29,2,4096),(43,4,64),(47,4,128),(53,4,256)}){
                using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{
                    RecordSerialization=DatabaseRecordSerialization.CanonicalV1
                }])!;
                GeneratedDatabaseLoader.Load(database,generated.Tables,new ResidentModelSeed(seed,hitsPerEight,outerRows));
                var query=Assert.Single(database.Queries,item=>item.Name=="dbo.Matches");
                var budget=database.ExecutionResources.Budget;
                var baseline=budget.MemoryBytes;
                string[] expected;
                using(var fixedSelection=ImportedJoinComparison.Begin(site,ImportedJoinComparisonMode.Hash)){
                    expected=ReadRows();
                    Assert.Equal(ImportedJoinLookupRoute.HashComparison,fixedSelection.ActualRoute);
                }
                Assert.Equal(outerRows/8*hitsPerEight,expected.Length);
                var held=Check(reservationCase,"ReservedHash",ImportedJoinLookupRoute.HashReserved);
                Assert.True(held>0);
                Assert.Equal(held,Check(int32Case,"ReservedHashInt32",ImportedJoinLookupRoute.HashReservedInt32));
                Assert.Equal(baseline,budget.MemoryBytes);
                using(var competing=budget.ReserveMemory(budget.AvailableMemoryBytes-held!.Value/2)){
                    var occupied=budget.MemoryBytes;
                    Assert.Null(Check(reservationCase,"ReservedHash",ImportedJoinLookupRoute.PrimaryKeyHashReservationDenied));
                    Assert.Null(Check(int32Case,"ReservedHashInt32",ImportedJoinLookupRoute.PrimaryKeyInt32HashReservationDenied));
                    Assert.Equal(occupied,budget.MemoryBytes);
                }
                Assert.Equal(baseline,budget.MemoryBytes);
                using(var selection=ImportedJoinComparison.Begin(site,ImportedJoinComparisonMode.ResidentModel,
                    measureCalibrationInput:false,residentKernelProfile:ordinaryCase)){
                    Assert.Equal(expected,ReadRows());
                    Assert.Equal("Hash",selection.ResidentDecision?.SelectedRoute);
                    Assert.Equal(node.OptimizationOperatorId,selection.ActualOperatorId);
                    Assert.Equal(ImportedJoinLookupRoute.HashResidentModel,selection.ActualRoute);
                    Assert.Null(selection.ReservedHashBytes);
                }
                Assert.Equal(baseline,budget.MemoryBytes);

                var timed=Assert.IsType<DatabaseJoinBenchmarkResult>(CompiledFixtureCall.Invoke(compare,null,
                    [query,database,site,encode,true,CancellationToken.None,null]));
                Assert.Equal(expected.Length,timed.Rows);
                Assert.Equal(105,timed.Trials.Length);
                var int32Trials=timed.Trials.Where(trial=>trial.Mode==ImportedJoinComparisonMode.ReservedHashInt32).ToArray();
                Assert.Equal(15,int32Trials.Length);
                Assert.All(int32Trials,trial=>{
                    Assert.Equal(node.OptimizationOperatorId,trial.OperatorId);
                    Assert.Equal(ImportedJoinLookupRoute.HashReservedInt32,trial.Route);
                    Assert.Equal(held,trial.ReservedMemoryBytes);
                });
                Assert.All(timed.Trials.Where(trial=>trial.Mode==ImportedJoinComparisonMode.ResidentModel),trial=>{
                    Assert.Equal(node.OptimizationOperatorId,trial.OperatorId);
                    var decision=Assert.IsType<ResidentJoinDecision>(trial.ResidentDecision);
                    Assert.Equal(ExpectedModelRoute(decision),trial.Route);
                    Assert.Equal(true,decision.NullLiftedKey);
                    long? expectedReservation=null;
                    if(decision.SelectedRoute is "ReservedHash" or "ReservedHashInt32"){expectedReservation=held;}
                    Assert.Equal(expectedReservation,trial.ReservedMemoryBytes);
                    Assert.NotNull(decision.OrdinaryHashHitMilliseconds);
                    Assert.NotNull(decision.OrdinaryHashMissMilliseconds);
                    Assert.Equal(true,decision.SupportsInt32Hash);
                    Assert.NotNull(decision.ReservedInt32HashHitMilliseconds);
                    Assert.NotNull(decision.ReservedInt32HashMissMilliseconds);
                });
                Assert.Equal(baseline,budget.MemoryBytes);
                var calibration=Assert.IsType<DatabaseJoinBenchmarkCalibration>(timed.DedicatedCalibration);
                var lookupStages=Assert.IsType<JoinLookupStageObservation[]>(timed.LookupStageObservations);
                CheckLookupStageObservations(lookupStages,node.OptimizationOperatorId,timed.Rows,timed.Trials.Select(trial=>trial.ExecutionId));
                if(outerRows==4096){
                    var model=timed.Trials.First(trial=>trial.Mode==ImportedJoinComparisonMode.ResidentModel);
                    freshProfiles.Add(seed,(timed.ResidentKernel!,model.ResidentDecision!,model.Route));
                }
                output.WriteLine(JsonSerializer.Serialize(new{
                    Seed=seed,HitShare=hitsPerEight/8.0,OuterRows=outerRows,timed.Rows,OperatorId=node.OptimizationOperatorId,
                    Basis=timed.ResidentKernel,TimingTrials=timed.Trials,
                    DedicatedTrainingTrials=calibration.Trials,DedicatedTrainingMilliseconds=calibration.ElapsedMilliseconds,
                    LookupStageObservations=lookupStages
                },timingJson));

                long? Check(ResidentJoinKernelProfile profile,string expectedSelection,ImportedJoinLookupRoute expectedRoute){
                    using var selection=ImportedJoinComparison.Begin(site,ImportedJoinComparisonMode.ResidentModel,
                        measureCalibrationInput:false,residentKernelProfile:profile);
                    using var profiler=QueryProfiler.Begin();
                    Assert.Equal(expected,ReadRows());
                    var decision=Assert.IsType<ResidentJoinDecision>(selection.ResidentDecision);
                    Assert.Equal(profile.ComparisonId,decision.ComparisonId);
                    Assert.Equal(expectedSelection,decision.SelectedRoute);
                    Assert.Equal(outerRows,decision.OuterRows);
                    Assert.Equal(64L,decision.InnerRows);
                    Assert.Equal(node.OptimizationOperatorId,selection.ActualOperatorId);
                    Assert.Equal(expectedRoute,selection.ActualRoute);
                    var recorded=Assert.Single(profiler.Complete().OptimizationDecisions!.Decisions,value=>value.OperatorId==node.OptimizationOperatorId);
                    Assert.Equal(expectedSelection,recorded.SelectedRoute);
                    Assert.Equal(profile.ComparisonId.ToString("D"),recorded.CalibrationId);
                    Assert.Equal(expectedRoute.ToString(),recorded.Reason);
                    if(expectedRoute is ImportedJoinLookupRoute.PrimaryKeyHashReservationDenied or ImportedJoinLookupRoute.PrimaryKeyInt32HashReservationDenied){
                        Assert.Equal("PrimaryKey",recorded.ActualRoute);
                        Assert.Equal("Excluded",Assert.Single(recorded.Candidates,value=>value.Route==expectedSelection).Status);
                    }
                    Assert.Equal(8,recorded.Calibration!.Count(v=>v.Evidence=="Estimated"));
                    output.WriteLine(JsonSerializer.Serialize(new{
                        Seed=seed,ResultRows=expected.Length,Node=node.Id,OperatorId=node.OptimizationOperatorId,
                        Basis="SyntheticReservationContract",Decision=decision,ActualRoute=expectedRoute.ToString(),ReservedBytes=selection.ReservedHashBytes
                    }));
                    return selection.ReservedHashBytes;
                }

                string[] ReadRows(){
                    using var execution=query.Execute(database);
                    return SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(execution.Value)).Cast<object>()
                        .Select(row=>JsonSerializer.Serialize(row,row.GetType())).ToArray();
                }
            }
            foreach(var (sourceSeed,targetSeed,hitsPerEight) in new[]{(17,29,2),(29,17,7)}){
                using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{
                    RecordSerialization=DatabaseRecordSerialization.CanonicalV1
                }])!;
                GeneratedDatabaseLoader.Load(database,generated.Tables,new ResidentModelSeed(targetSeed,hitsPerEight));
                var query=Assert.Single(database.Queries,item=>item.Name=="dbo.Matches");
                var sourceProfile=freshProfiles[sourceSeed];
                var timed=Assert.IsType<DatabaseJoinBenchmarkResult>(CompiledFixtureCall.Invoke(compare,null,
                    [query,database,site,encode,true,CancellationToken.None,sourceProfile.Profile]));
                Assert.Same(sourceProfile.Profile,timed.ResidentKernel);
                Assert.Equal(512*hitsPerEight,timed.Rows);
                Assert.Equal(105,timed.Trials.Length);
                Assert.All(timed.Trials.Where(trial=>trial.Mode==ImportedJoinComparisonMode.ResidentModel),trial=>{
                    Assert.Equal(sourceProfile.Decision,trial.ResidentDecision);
                    Assert.Equal(sourceProfile.Route,trial.Route);
                    Assert.Equal(node.OptimizationOperatorId,trial.OperatorId);
                });
                output.WriteLine(JsonSerializer.Serialize(new{
                    SharedBasisSourceSeed=sourceSeed,TargetSeed=targetSeed,timed.Rows,OperatorId=node.OptimizationOperatorId,
                    Basis=sourceProfile.Profile.ComparisonId,Decision=sourceProfile.Decision,Route=sourceProfile.Route,
                    SharedBasisTimingTrials=timed.Trials
                },timingJson));
            }
            var middle=assembly.GetType(generated.TypeNamespace+".Tables.dbo.MiddleRows",true)!;
            var key=middle.GetProperty("Key")!.PropertyType;
            var measureKey=typeof(OptimizationDecisionContracts).GetMethod(nameof(MeasureReservedProbeKey),
                global::System.Reflection.BindingFlags.Static|global::System.Reflection.BindingFlags.NonPublic)!.MakeGenericMethod(key);
            var keyTrials=Assert.IsType<ReservedLookupKeyProbe[]>(measureKey.Invoke(null,[]));
            output.WriteLine(JsonSerializer.Serialize(new{GeneratedKey=key.FullName,GeneratedKeyProbeTrials=keyTrials}));
        }finally{
            context.Unload();
        }
    }

    private static ImportedJoinLookupRoute ExpectedModelRoute(ResidentJoinDecision decision)=>decision.SelectedRoute switch{
        "Hash"=>ImportedJoinLookupRoute.HashResidentModel,
        "ReservedHash"=>ImportedJoinLookupRoute.HashReserved,
        "ReservedHashInt32"=>ImportedJoinLookupRoute.HashReservedInt32,
        "PrimaryKey"=>ImportedJoinLookupRoute.PrimaryKeyResidentModel,
        null=>ImportedJoinLookupRoute.HashResidentModelUnavailable,
        _=>throw new InvalidOperationException(decision.SelectedRoute)
    };

    private sealed record ReservedLookupKeyProbe(int Seed,int HitsPerEight,int Iteration,string KeyRepresentation,int Operations,double Milliseconds);

    private static ReservedLookupKeyProbe[] MeasureReservedProbeKey<TKey>() where TKey:struct{
        const int rightRows=64,operations=65536;
        // コンストラクターの時間は除き、同じ参照先を探索する型だけを変える。
        var directKeys=Enumerable.Range(1,rightRows*2).ToArray();
        var generatedKeys=directKeys.Select(id=>(TKey)Activator.CreateInstance(typeof(TKey),id)!).ToArray();
        var budget=new ResourceBudget(1<<20,0);
        using var generated=Assert.IsType<global::Seamless.Linq.ReservedPrimaryKeyLookup<TKey,int>>(
            global::Seamless.Linq.ReservedPrimaryKeyLookup<TKey,int>.TryCreate(id=>generatedKeys[id-1],rightRows,budget,out _));
        using var direct=Assert.IsType<global::Seamless.Linq.ReservedPrimaryKeyLookup<int,int>>(
            global::Seamless.Linq.ReservedPrimaryKeyLookup<int,int>.TryCreate(static id=>id,rightRows,budget,out _));
        for(var id=1;id<=rightRows;id++){
            generated.Add(id);
            direct.Add(id);
        }
        var result=new List<ReservedLookupKeyProbe>();
        foreach(var (seed,hitsPerEight) in new[]{(17,7),(29,2)}){
            var indices=new int[operations];
            for(var index=0;index<indices.Length;index++){
                var mixed=index*17+seed;
                var offset=(mixed&7)<hitsPerEight?0:rightRows;
                indices[index]=(mixed&(rightRows-1))+offset;
            }
            for(var iteration=0;iteration<=6;iteration++){
                if(iteration%2==0){
                    Run(generated,generatedKeys,"Generated");
                    Run(direct,directKeys,"DirectInt32");
                }else{
                    Run(direct,directKeys,"DirectInt32");
                    Run(generated,generatedKeys,"Generated");
                }

                void Run<T>(global::Seamless.Linq.ReservedPrimaryKeyLookup<T,int> lookup,T[] keys,string representation) where T:notnull{
                    var matches=0;
                    var started=Stopwatch.GetTimestamp();
                    foreach(var index in indices){
                        if(lookup.TryGetValue(keys[index],out var id)&&id==index+1){matches++;}
                    }
                    var duration=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    Assert.Equal(operations/8*hitsPerEight,matches);
                    result.Add(new(seed,hitsPerEight,iteration,representation,operations,duration));
                }
            }
        }
        return result.ToArray();
    }

    private static void CheckLookupStageObservations(JoinLookupStageObservation[] observations,int? operatorId,long rows,IEnumerable<Guid> timedExecutions){
        Assert.Equal(28,observations.Length);
        Assert.Equal(28,observations.Select(item=>item.ExecutionId).Distinct().Count());
        Assert.Empty(observations.Select(item=>item.ExecutionId).Intersect(timedExecutions));
        Assert.All(observations.GroupBy(item=>item.Iteration),iteration=>Assert.Equal(4,iteration.Select(item=>item.Mode).Distinct().Count()));
        Assert.All(observations,item=>{
            Assert.Equal(operatorId,item.OperatorId);
            Assert.Equal(rows,item.Rows);
            var first=Assert.IsType<double>(item.FirstRowMilliseconds);
            Assert.InRange(first,0,item.TotalMilliseconds);
            if(item.Mode=="PrimaryKey"){
                Assert.Equal("PrimaryKey",item.Route);
                Assert.Equal("NotApplicable",item.LookupBuildStatus);
                Assert.Equal(0,item.LookupBuilds);
                Assert.Null(item.LookupBuildMilliseconds);
                Assert.Null(item.LookupBuildThreadAllocatedBytes);
                Assert.Null(item.LookupArrayPayloadBytes);
            }else{
                Assert.Contains(item.Route,new[]{"HashComparison","HashReserved","HashReservedInt32"});
                Assert.Equal("Measured",item.LookupBuildStatus);
                Assert.Equal(1,item.LookupBuilds);
                Assert.InRange(Assert.IsType<double>(item.LookupBuildMilliseconds),0,first);
                Assert.InRange(Assert.IsType<long>(item.LookupBuildThreadAllocatedBytes),0,item.ThreadAllocatedBytes);
                var payload=Assert.IsType<long>(item.LookupArrayPayloadBytes);
                Assert.True(payload>0);
                if(item.ReservedMemoryBytes is{} reserved){
                    Assert.True(payload<reserved);
                }else{
                    Assert.Equal("HashComparison",item.Route);
                }
            }
        });
    }

    [Fact]
    public void PublishedJoinStorageObservationCapturesActualFileRequests(){
        var generated=GenerateTwoJoinView();
        var source=generated.Files.Select(file=>new NativeSourceFile(file.RelativePath,file.Content));
        var artifact=new NativeDatabaseCompiler().Emit(NativeCompilationSnapshot.Create("storage-join-decision",source));
        Assert.True(!artifact.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,artifact.Diagnostics));
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,
            "storage-join-observation-"+Guid.NewGuid().ToString("N"));
        using var image=new MemoryStream(artifact.AssemblyBytes.ToArray());
        var plans=ExecutionPlanDocument.Read(image);
        var node=Assert.Single(plans.SelectMany(plan=>plan.Nodes),
            item=>item.Properties.GetValueOrDefault("OptimizationDecision.Calibration")=="ReadSnapshot");
        image.Position=0;
        var context=new AssemblyLoadContext(nameof(PublishedJoinStorageObservationCapturesActualFileRequests),true);
        try{
            var assembly=context.LoadFromStream(image);
            var type=assembly.GetType(generated.TypeNamespace+"."+generated.DatabaseName,true)!;
            var options=DatabaseContainerOptions.OnStorage(root) with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1,PageSize=4096,SegmentSize=1<<20,MemorySize=4*4096
            };
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[options])!;
            GeneratedDatabaseLoader.Load(database,generated.Tables,new TwoJoinSeed(4096));
            var query=Assert.Single(database.Queries,item=>item.Name=="dbo.Matches");
            var compare=typeof(DatabaseJoinBenchmark).GetMethod("CompareResidentModel",
                global::System.Reflection.BindingFlags.Static|global::System.Reflection.BindingFlags.NonPublic)!;
            Func<object?,ReadOnlyMemory<byte>> encode=row=>JsonSerializer.SerializeToUtf8Bytes(row,row!.GetType());
            var result=Assert.IsType<DatabaseJoinBenchmarkResult>(CompiledFixtureCall.Invoke(compare,null,
                [query,database,node.Properties["OptimizationDecision.Site"],encode,CancellationToken.None]));
            Assert.Equal(16,result.Rows);
            var observations=Assert.IsType<DatabaseJoinStorageEvidence[]>(result.StorageObservations);
            Assert.Equal(6,observations.Length);
            Assert.Null(result.LookupStageObservations);
            Assert.All(result.Trials.Where(trial=>trial.Mode==ImportedJoinComparisonMode.ResidentModel),trial=>{
                Assert.Equal(ImportedJoinLookupRoute.HashResidentModelUnavailable,trial.Route);
                Assert.Equal("NonResidentInput",trial.ResidentDecision!.Status);
                Assert.Null(trial.ReservedMemoryBytes);
            });
            Assert.DoesNotContain(result.Trials,trial=>observations.Any(observation=>observation.ExecutionId==trial.ExecutionId));
            foreach(var observation in observations){
                Assert.Equal(node.OptimizationOperatorId,observation.OperatorId);
                Assert.Equal(0,observation.Reads.Pending);
                Assert.True(observation.Reads.PeakInFlight>0);
                Assert.Equal(ProfileEvidence.Current.LibraryVersion,observation.Reads.RuntimeIdentity);
                Assert.Equal(Environment.ProcessorCount,observation.Reads.LogicalProcessors);
                Assert.NotEmpty(observation.Reads.Groups);
                Assert.All(observation.Reads.Groups,group=>{
                    Assert.True(Path.IsPathFullyQualified(group.LogFile));
                    Assert.True(group.Requests>0);
                    Assert.Equal(group.Requests,group.Completed);
                    Assert.Equal(0,group.Failed);
                    Assert.Equal(group.Requests*group.RequestBytes,group.CompletedBytes);
                    Assert.True(group.CompletionMilliseconds>0);
                    Assert.InRange(Assert.IsType<int>(group.PeakInFlight),1,observation.Reads.PeakInFlight);
                    Assert.NotNull(group.OtherGroupsOverlapped);
                });
            }
            Assert.Equal(ImportedJoinLookupRoute.HashComparison,Assert.Single(observations,item=>item.Mode==ImportedJoinComparisonMode.Hash).Route);
            Assert.Equal(ImportedJoinLookupRoute.PrimaryKey,Assert.Single(observations,item=>item.Mode==ImportedJoinComparisonMode.PrimaryKey).Route);
            var json=new JsonSerializerOptions();
            json.Converters.Add(new global::System.Text.Json.Serialization.JsonStringEnumConverter());
            output.WriteLine(JsonSerializer.Serialize(observations,json));
        }finally{
            context.Unload();
        }
    }

    [Fact]
    public async Task PublishedJoinBenchmarkUsesTheSelectedNodeAndReadsSavedTrialsAfterRestart(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"join-benchmark-"+Guid.NewGuid().ToString("N"));
        var generated=GenerateTwoJoinView();
        var definition=new Definition("join-comparison",generated.DatabaseName,DefinitionKind.Database,
            $"{generated.TypeNamespace}.{generated.DatabaseName}","",new("join-comparison",generated.Files.Select(file=>new SourceFile(file.RelativePath,file.Content)).ToArray(),[]));
        var owner=LocalOwnerIdentity.Capture().Account();
        ObjectExecutionRequest request;
        ObjectExecutionRequest dedicatedRead;
        JoinBenchmarkRecord saved;
        JoinBenchmarkRecord dedicatedRecord;
        JoinRoutePin pin;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new ManagementService(store,null,startAuditWorker:false)){
            global::Management.Tests.NativeWorkflow.Publish(service,owner,definition);
            await service.CommitRowsAsync(owner,new(definition.Database,1,Guid.NewGuid(),[
                new("dbo.LeftRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,MatchId=10})),
                new("dbo.LeftRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=2,MatchId=10})),
                new("dbo.LeftRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=3,MatchId=99})),
                new("dbo.MiddleRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=10,MatchId=20})),
                new("dbo.RightRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=20,Payload=37}))
            ]));
            await using var host=ManagementServer.ForLocalOwner(service);host.Start();
            using var client=ManagementClient.ForLocalPipe(host.PipeName!);
            var plan=await client.QueryPlansAsync(new(definition.Id,"dbo.Matches",ExpectedVersion:1));
            var joinNodes=plan.Selection.Plans.SelectMany(item=>item.Nodes.Where(node=>node.Properties.GetValueOrDefault("OptimizationDecision.Comparison")=="ScopedImportedJoin")
                .Select(node=>(Plan:item,Node:node))).ToArray();
            var targets=joinNodes.Select(item=>new JoinBenchmarkSelection(QueryVisualizationData.PlanKey(item.Plan),item.Node.Id)).ToArray();
            Assert.Equal(2,targets.Length);
            Assert.All(joinNodes,item=>{
                Assert.NotNull(item.Node.OptimizationOperatorId);
                Assert.True(item.Plan.HasUniqueOptimizationOperatorId(item.Node.OptimizationOperatorId.Value));
            });
            request=new(definition.Database,"dbo.Matches",[],ExpectedVersion:1){ExpectedArtifactHash=plan.ArtifactHash,JoinBenchmark=targets[0]};
            Assert.DoesNotContain(ManagementService.DevelopmentCalibrationComparisonCapability,(await client.InfoAsync()).Capabilities);
            var eligible=Assert.Single(joinNodes.Select((item,index)=>(item.Node,index)),
                item=>item.Node.Properties.GetValueOrDefault("OptimizationDecision.Calibration")=="ReadSnapshot");
            var fromDevelopmentPane=request with{JoinBenchmark=targets[eligible.index] with{DevelopmentComparison=true}};
            Assert.Equal("Unsupported",(await Assert.ThrowsAsync<ManagementException>(()=>client.ExecuteObjectAsync(fromDevelopmentPane))).Code);
            service.DevelopmentCalibrationComparison=true;
            Assert.Contains(ManagementService.DevelopmentCalibrationComparisonCapability,(await client.InfoAsync()).Capabilities);
            var catalogDatabase=(await client.DatabasesAsync()).Items.Single(db=>db.DefinitionId==definition.Id);
            await CompareFromDatabasePaneAsync(client,catalogDatabase,request.ObjectId,eligible.index);
            dedicatedRead=fromDevelopmentPane with{JoinBenchmark=fromDevelopmentPane.JoinBenchmark! with{ReadSaved=true}};
            var initialCalibration=Assert.IsType<JoinBenchmarkRecord>((await client.ExecuteObjectAsync(dedicatedRead)).JoinBenchmark);
            Assert.Equal(2,initialCalibration.Result.Rows);
            var initialOuterRows=CheckDedicated(initialCalibration,eligible.Node.OptimizationOperatorId);
            output.WriteLine(ManagementJson.Element(initialCalibration).GetRawText());
            Assert.Null((await client.ExecuteObjectAsync(request with{JoinBenchmark=targets[eligible.index] with{ReadSaved=true}})).JoinBenchmark);
            saved=Assert.IsType<JoinBenchmarkRecord>((await client.ExecuteObjectAsync(request)).JoinBenchmark);
            Assert.Equal(targets[0].PlanKey,saved.PlanKey);
            Assert.Equal(targets[0].NodeId,saved.NodeId);
            var legacyKey=Convert.ToHexString(global::System.Security.Cryptography.SHA256.HashData(
                global::System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new{
                    DefinitionId=definition.Id,Name="dbo.Matches",Version=1L,ArtifactHash=plan.ArtifactHash,
                    PlanKey=targets[0].PlanKey,NodeId=targets[0].NodeId
                })));
            Assert.Equal(saved.Id,store.Read<Guid?>("join-benchmark-latest",legacyKey));
            Assert.Equal(2,saved.Result.Rows);
            Assert.Equal(21,saved.Result.Trials.Length);
            Assert.Equal(joinNodes[0].Node.OptimizationOperatorId,saved.OperatorId);
            Assert.All(saved.Result.Trials,trial=>Assert.Equal(saved.OperatorId,trial.OperatorId));
            Assert.Null((await client.ExecuteObjectAsync(request with{JoinBenchmark=targets[1] with{ReadSaved=true}})).JoinBenchmark);
            var normal=await client.ExecuteObjectAsync(request with{JoinBenchmark=null,MeasurementMode=ObjectExecutionMeasurementMode.Profiled});
            Assert.Equal(2,normal.Rows.Length);
            var routes=normal.Profile!.OptimizationDecisions!.Decisions;
            Assert.DoesNotContain(routes,decision=>decision.Reason=="HashComparison");
            Assert.DoesNotContain(routes,decision=>decision.CalibrationId==initialCalibration.Result.DedicatedCalibration!.ComparisonId);
            foreach(var (planDocument,node) in joinNodes){
                var site=node.Properties["OptimizationDecision.Site"];
                var route=Assert.Single(routes,decision=>decision.Site==site);
                Assert.Equal(node.OptimizationOperatorId,route.OperatorId);
                Assert.Equal(node.Id,Assert.Single(QueryVisualizationData.BindOptimizationDecisions(
                    new(1,normal.Profile.ExecutionId,[route],0),plan.Selection.Plans).Decisions).NodeId);
            }
            var change=request with{JoinBenchmark=request.JoinBenchmark! with{ChangePin=new("PrimaryKey",saved.Id,null)}};
            service.ChangeUser(owner,new("join-reader","TestPassword-123",[new(definition.Database,
                ManagementPermission.View|ManagementPermission.ReadRows|ManagementPermission.Execute|ManagementPermission.Edit)]));
            var reader=service.Authenticate(service.Login(new("join-reader","TestPassword-123")).Token);
            Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(()=>service.ExecuteObjectAsync(reader,change))).Code);
            pin=Assert.IsType<JoinRoutePin>((await client.ExecuteObjectAsync(change)).JoinPin);
            Assert.Equal(saved.Site,pin.Site);
            Assert.Equal(saved.Id,pin.BenchmarkId);
            var pinned=await client.ExecuteObjectAsync(request with{JoinBenchmark=null,MeasurementMode=ObjectExecutionMeasurementMode.Profiled});
            Assert.Equal(normal.Rows.Select(row=>row.GetRawText()),pinned.Rows.Select(row=>row.GetRawText()));
            var pinnedRoutes=pinned.Profile!.OptimizationDecisions!.Decisions;
            Assert.Equal("PrimaryKeyPinned",Assert.Single(pinnedRoutes,decision=>decision.Site==saved.Site).Reason);
            Assert.Equal(joinNodes[0].Node.OptimizationOperatorId,Assert.Single(pinnedRoutes,decision=>decision.Site==saved.Site).OperatorId);
            Assert.Equal(Assert.Single(routes,decision=>decision.Site!=saved.Site).Reason,
                Assert.Single(pinnedRoutes,decision=>decision.Site!=saved.Site).Reason);
            var isolated=(await client.ExecuteObjectAsync(request)).JoinBenchmark!;
            Assert.All(isolated.Result.Trials.Where(trial=>trial.Mode=="Hash"),trial=>Assert.Equal("HashComparison",trial.Route));
            Assert.All(isolated.Result.Trials.Where(trial=>trial.Mode=="Automatic"),trial=>Assert.Equal("PrimaryKeyPinned",trial.Route));
            saved=isolated;
            await service.CommitRowsAsync(owner,new(definition.Database,1,Guid.NewGuid(),[
                new("dbo.LeftRows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=4,MatchId=10}))
            ]));
            dedicatedRecord=Assert.IsType<JoinBenchmarkRecord>((await client.ExecuteObjectAsync(fromDevelopmentPane)).JoinBenchmark);
            Assert.Equal(3,dedicatedRecord.Result.Rows);
            Assert.Equal(initialOuterRows+1,CheckDedicated(dedicatedRecord,eligible.Node.OptimizationOperatorId));
            Assert.NotEqual(initialCalibration.Result.DedicatedCalibration!.ComparisonId,dedicatedRecord.Result.DedicatedCalibration!.ComparisonId);
        }
        using(var reopened=new ManagementStore(root))
        using(var service=new ManagementService(reopened,null,startAuditWorker:false)){
            service.DevelopmentCalibrationComparison=true;
            await using var host=ManagementServer.ForLocalOwner(service);host.Start();
            using var client=ManagementClient.ForLocalPipe(host.PipeName!);
            var history=await client.ExecuteObjectAsync(request with{JoinBenchmark=request.JoinBenchmark! with{ReadSaved=true}});
            var stored=Assert.IsType<JoinBenchmarkRecord>(history.JoinBenchmark);
            Assert.Equal(saved.Id,stored.Id);
            Assert.Equal(saved.OperatorId,stored.OperatorId);
            Assert.Equal(saved.Result.Trials,stored.Result.Trials);
            Assert.Equal(pin,history.JoinPin);
            var storedDedicated=Assert.IsType<JoinBenchmarkRecord>((await client.ExecuteObjectAsync(dedicatedRead)).JoinBenchmark);
            Assert.Equal(dedicatedRecord.Id,storedDedicated.Id);
            Assert.Equal(dedicatedRecord.Result.Trials,storedDedicated.Result.Trials);
            Assert.Equal(dedicatedRecord.Result.DedicatedCalibration!.Trials,storedDedicated.Result.DedicatedCalibration!.Trials);
            Assert.Equal(dedicatedRecord.Result.ResidentKernel!.Anchors,storedDedicated.Result.ResidentKernel!.Anchors);
            Assert.Equal(dedicatedRecord.Result.ResidentKernel.Trials,storedDedicated.Result.ResidentKernel.Trials);
            Assert.Equal(dedicatedRecord.Result.LookupStageObservations,storedDedicated.Result.LookupStageObservations);
            Assert.Equal(ManagementJson.Element(dedicatedRecord.Result.StorageObservations).GetRawText(),
                ManagementJson.Element(storedDedicated.Result.StorageObservations).GetRawText());
            var profiled=request with{JoinBenchmark=null,MeasurementMode=ObjectExecutionMeasurementMode.Profiled};
            var reopenedRun=await client.ExecuteObjectAsync(profiled);
            Assert.Equal("PrimaryKeyPinned",Assert.Single(reopenedRun.Profile!.OptimizationDecisions!.Decisions,decision=>decision.Site==saved.Site).Reason);
            var stale=request with{JoinBenchmark=request.JoinBenchmark! with{ChangePin=new(null,null,Guid.NewGuid())}};
            Assert.Equal("Conflict",(await Assert.ThrowsAsync<ManagementException>(()=>client.ExecuteObjectAsync(stale))).Code);
            var release=request with{JoinBenchmark=request.JoinBenchmark! with{ChangePin=new(null,null,pin.Id)}};
            Assert.Null((await client.ExecuteObjectAsync(release)).JoinPin);
            var released=await client.ExecuteObjectAsync(profiled);
            Assert.DoesNotContain(released.Profile!.OptimizationDecisions!.Decisions,decision=>decision.Reason=="PrimaryKeyPinned");
            output.WriteLine(ManagementJson.Element(stored).GetRawText());
            output.WriteLine(ManagementJson.Element(storedDedicated).GetRawText());
        }

        static double CheckDedicated(JoinBenchmarkRecord record,int? operatorId){
            var calibration=Assert.IsType<JoinBenchmarkCalibration>(record.Result.DedicatedCalibration);
            Assert.Null(calibration.UnavailableReason);
            Assert.Equal(14,calibration.Trials.Length);
            Assert.Equal(105,record.Result.Trials.Length);
            Assert.Equal(7,record.Result.StorageObservations!.Length);
            CheckLookupStageObservations(Assert.IsType<JoinLookupStageObservation[]>(record.Result.LookupStageObservations),operatorId,
                record.Result.Rows,record.Result.Trials.Select(trial=>trial.ExecutionId));
            var trained=calibration.Trials.Concat(record.Result.Trials).ToArray();
            Assert.Equal(trained.Length,trained.Select(trial=>trial.ExecutionId).Distinct().Count());
            Assert.All(trained,trial=>Assert.Equal(operatorId,trial.OperatorId));
            Assert.Equal(calibration.Trials[0].ExecutionId.ToString("D"),calibration.ComparisonId);
            Assert.True(calibration.ElapsedMilliseconds>0);
            var dedicated=record.Result.Trials.Where(trial=>trial.Mode=="DedicatedCalibration").ToArray();
            Assert.Equal(15,dedicated.Length);
            var hash=Assert.Single(calibration.Values,value=>value.Name=="Hash").Value;
            var primaryKey=Assert.Single(calibration.Values,value=>value.Name=="PrimaryKey").Value;
            Assert.Equal(primaryKey<hash?"PrimaryKey":"Hash",calibration.SelectedRoute);
            Assert.All(dedicated,trial=>Assert.Equal(calibration.SelectedRoute+"Calibrated",trial.Route));
            var reserved=record.Result.Trials.Where(trial=>trial.Mode=="ReservedHash").ToArray();
            Assert.Equal(15,reserved.Length);
            Assert.All(reserved,trial=>{
                Assert.Equal("HashReserved",trial.Route);
                Assert.True(trial.ReservedMemoryBytes>0);
            });
            var int32=record.Result.Trials.Where(trial=>trial.Mode=="ReservedHashInt32").ToArray();
            Assert.Equal(15,int32.Length);
            Assert.All(int32,trial=>{
                Assert.Equal("HashReservedInt32",trial.Route);
                Assert.Equal(reserved[0].ReservedMemoryBytes,trial.ReservedMemoryBytes);
            });
            var basis=Assert.IsType<ResidentJoinKernelProfile>(record.Result.ResidentKernel);
            Assert.Equal(392,basis.Trials.Length);
            Assert.Equal(4,basis.Anchors.Length);
            Assert.All(basis.Anchors,anchor=>{
                Assert.True(anchor.OrdinaryHash is{BuildNanoseconds:>0,HitNanoseconds:>0,MissNanoseconds:>0});
                Assert.True(anchor.NullLiftedOrdinaryHash is{BuildNanoseconds:>0,HitNanoseconds:>0,MissNanoseconds:>0});
                Assert.True(anchor.ReservedInt32Hash is{BuildNanoseconds:>0,HitNanoseconds:>0,MissNanoseconds:>0});
            });
            Assert.DoesNotContain(basis.Trials,item=>trained.Any(trial=>trial.ExecutionId==item.ExecutionId));
            var generic=record.Result.Trials.Where(trial=>trial.Mode=="ResidentModel").ToArray();
            Assert.Equal(15,generic.Length);
            Assert.All(generic,trial=>{
                var decision=Assert.IsType<ResidentJoinDecision>(trial.ResidentDecision);
                Assert.Equal(basis.ComparisonId,decision.ComparisonId);
                Assert.Contains(decision.Status,new[]{"EstimatedSelection","HitScenariosDisagree"});
                Assert.Equal(ExpectedModelRoute(decision).ToString(),trial.Route);
            });
            return Assert.Single(calibration.Values,value=>value.Name=="OuterRows").Value;
        }
    }

#pragma warning disable BL0006
    private static async Task CompareFromDatabasePaneAsync(ManagementClient client,CatalogDatabase database,string objectId,int joinIndex){
        using var services=new ServiceCollection().AddLogging().AddSingleton<IManagementOperations>(client).BuildServiceProvider();
        await using var renderer=new DatabaseCalibrationRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            var pane=await renderer.RenderPaneAsync(database);
            await renderer.DispatchEventAsync(renderer.Event(pane,"data-calibration-target","onchange"),null,new ChangeEventArgs{Value=objectId},waitForQuiescence:true);
            await renderer.DispatchEventAsync(renderer.Event(pane,"data-calibration-join","onchange"),null,new ChangeEventArgs{Value=joinIndex.ToString()},waitForQuiescence:true);
            var comparison=renderer.Child(pane,typeof(結合方式の比較));
            await renderer.DispatchEventAsync(renderer.Event(comparison,"data-calibration-benchmark","onclick"),null,new MouseEventArgs(),waitForQuiescence:true);
            var rendered=renderer.Text(comparison);
            Assert.True(rendered.Contains(表示文言.取得("比較結果を保存しました。"),StringComparison.Ordinal),rendered);
            Assert.Contains(表示文言.取得("専用校正が選んだ方式"),rendered);
            Assert.Contains(表示文言.取得("予約付きハッシュ結合"),rendered);
            Assert.Contains(表示文言.取得("整数キーの予約付きハッシュ結合"),rendered);
            Assert.Contains(表示文言.取得("診断試行の結合構築と結果取得"),rendered);
            Assert.Contains(表示文言.取得("探索表の構築 (ms)"),rendered);
            Assert.Contains(表示文言.取得("探索表の配列要素領域 (B)"),rendered);
            Assert.Contains(表示文言.取得("適用外"),rendered);
        });
    }

    private sealed class DatabaseCalibrationRenderer(IServiceProvider services,ILoggerFactory logger):Renderer(services,logger){
        public override Dispatcher Dispatcher{get;}=Dispatcher.CreateDefault();

        internal async Task<int> RenderPaneAsync(CatalogDatabase database){
            var id=this.AssignRootComponentId(this.InstantiateComponent(typeof(DB校正比較)));
            await this.RenderRootComponentAsync(id,ParameterView.FromDictionary(new Dictionary<string,object?>{
                [nameof(DB校正比較.DB)]=database
            }));
            return id;
        }

        internal int Child(int id,Type type)=>Assert.Single(this.Frames(id),
            frame=>frame.FrameType==RenderTreeFrameType.Component&&frame.ComponentType==type).ComponentId;

        internal ulong Event(int id,string marker,string eventName){
            var frames=this.Frames(id).ToArray();
            for(var index=0;index<frames.Length;index++){
                if(frames[index].FrameType!=RenderTreeFrameType.Element){continue;}
                var attributes=frames.Skip(index+1).TakeWhile(frame=>frame.FrameType==RenderTreeFrameType.Attribute).ToArray();
                if(attributes.Any(frame=>frame.AttributeName==marker)){
                    Assert.DoesNotContain(attributes,frame=>frame.AttributeName=="disabled"&&frame.AttributeValue is true);
                    return Assert.Single(attributes,frame=>frame.AttributeName==eventName).AttributeEventHandlerId;
                }
            }
            throw new InvalidOperationException("DB校正比較の操作が表示されていません。");
        }

        internal string Text(int id)=>string.Join(" ",this.Frames(id).Where(frame=>frame.FrameType is RenderTreeFrameType.Text or RenderTreeFrameType.Markup)
            .Select(frame=>frame.FrameType==RenderTreeFrameType.Text?frame.TextContent:frame.MarkupContent));

        private IEnumerable<RenderTreeFrame> Frames(int id){
            var frames=this.GetCurrentRenderTreeFrames(id);
            return frames.Array.Take(frames.Count);
        }

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch)=>Task.CompletedTask;
        protected override void HandleException(Exception exception)=>throw new InvalidOperationException("DB校正比較の描画に失敗しました。",exception);
    }
#pragma warning restore BL0006

    internal static GeneratedDatabase GenerateTwoJoinView(bool nullableLeftMatch=false,bool wideKeys=false){
        var id=new ColumnCatalog(1,"Id",new(wideKeys?DatabaseTypeKind.Int64:DatabaseTypeKind.Int32,false,SqlTypeName:wideKeys?"bigint":"int"),false);
        var match=id with{Ordinal=2,Name="MatchId"};
        var leftMatch=match with{Type=match.Type with{IsNullable=nullableLeftMatch}};
        var payload=id with{Ordinal=2,Name="Payload"};
        var catalog=new DatabaseCatalog("TwoJoinDecisionFixture",[new SchemaCatalog("dbo",[
            new TableCatalog("LeftRows",[id,leftMatch],new("PK_LeftRows",[new("Id",false)])),
            new TableCatalog("MiddleRows",[id,match],new("PK_MiddleRows",[new("Id",false)])),
            new TableCatalog("RightRows",[id,payload],new("PK_RightRows",[new("Id",false)]))
        ],[new ViewCatalog("Matches",[id,payload],null,"""
            CREATE VIEW dbo.Matches AS
                SELECT l.Id,r.Payload FROM dbo.LeftRows l
                INNER JOIN dbo.MiddleRows m ON l.MatchId=m.Id
                INNER JOIN dbo.RightRows r ON m.MatchId=r.Id
            """)])],DefaultCollation:"Latin1_General_100_BIN2");
        return CSharpDatabaseGenerator.Generate(catalog,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
    }

    internal static GeneratedDatabase GenerateCompositeJoinView(string? matchesSql=null){
        var id=new ColumnCatalog(1,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var longType=new DatabaseType(DatabaseTypeKind.Int64,false,SqlTypeName:"bigint");
        var matchA=id with{Ordinal=2,Name="MatchA",Type=id.Type with{IsNullable=true}};
        var matchB=new ColumnCatalog(3,"MatchB",longType with{IsNullable=true},false);
        var keyA=id with{Name="A"};
        var keyB=new ColumnCatalog(2,"B",longType,false);
        var payload=id with{Ordinal=3,Name="Payload"};
        var catalog=new DatabaseCatalog("CompositeJoinDecisionFixture",[new SchemaCatalog("dbo",[
            new TableCatalog("LeftRows",[id,matchA,matchB],new("PK_LeftRows",[new("Id",false)])),
            new TableCatalog("RightRows",[keyA,keyB,payload],new("PK_RightRows",[new("A",false),new("B",false)]))
        ],[
            new ViewCatalog("Matches",[payload with{Ordinal=1}],null,"CREATE VIEW dbo.Matches AS "+
                (matchesSql??"SELECT r.Payload FROM dbo.LeftRows l INNER JOIN dbo.RightRows r ON l.MatchB=r.B AND r.A=l.MatchA")),
            View("PartialMatch","r.A=l.MatchA"),
            View("WidenedMatch","l.MatchB=r.B AND CAST(r.A AS bigint)=l.MatchA")
        ])],DefaultCollation:"Latin1_General_100_BIN2");
        return CSharpDatabaseGenerator.Generate(catalog,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});

        ViewCatalog View(string name,string predicate)=>new(name,[payload with{Ordinal=1}],null,
            $"CREATE VIEW dbo.{name} AS SELECT r.Payload FROM dbo.LeftRows l INNER JOIN dbo.RightRows r ON {predicate}");
    }

    internal sealed class CompositeJoinSeed(int seed=0,int hitsPerEight=0):IDatabaseImportSource{
        public IEnumerable<T> ReadTable<T>(global::Seamless.Database.System.Keys.DatabaseObject table){
            const long wide=1L<<34;
            var shape=Assert.IsType<GeneratedRecordShape>(GeneratedRecordShape.TryCreate(typeof(T)));
            if(hitsPerEight>0){
                var outer=typeof(T).Name=="LeftRows";
                for(var index=0;index<(outer?4096:64);index++){
                    var row=index;
                    var key=outer?(row*17+seed)&63:row;
                    var a=(key&7)+1;
                    var b=wide+(key>>3);
                    if(outer&&((row+seed)&7)>=hitsPerEight){b+=8;}
                    yield return (T)shape.Create(column=>column switch{
                        "Id"=>(object)(row+1),"A" or "MatchA"=>(object)a,"B" or "MatchB"=>(object)b,_=>key+1
                    });
                }
                yield break;
            }
            if(typeof(T).Name=="RightRows"){
                (int A,long B,int Payload)[] right=[(1,wide,11),(1,wide+1,17),(2,wide,22),(2,wide+2,24)];
                foreach(var row in right){
                    yield return (T)shape.Create(column=>column switch{"A"=>(object)row.A,"B"=>(object)row.B,_=>row.Payload});
                }
                yield break;
            }
            (int? A,long? B)[] left=[(1,wide),(1,wide),(1,wide+1),(2,wide),(1,wide+2),(null,wide),(2,null),(4,wide)];
            for(var index=0;index<left.Length;index++){
                var row=left[index];
                yield return (T)shape.Create(column=>column switch{"Id"=>(object)(index+1),"MatchA"=>(object?)row.A,_=>(object?)row.B});
            }
        }
    }

    internal sealed class ResidentModelSeed(int seed,int hitsPerEight,int outerRows=4096):IDatabaseImportSource{
        public IEnumerable<T> ReadTable<T>(global::Seamless.Database.System.Keys.DatabaseObject table){
            var shape=Assert.IsType<GeneratedRecordShape>(GeneratedRecordShape.TryCreate(typeof(T)));
            var outer=typeof(T).Name=="LeftRows";
            for(var index=0;index<(outer?outerRows:64);index++){
                var id=index+1;
                var mixed=(index*17)+seed;
                var value=outer?(mixed&63)+((mixed&7)<hitsPerEight?1:65):id;
                yield return (T)shape.Create(column=>column=="Id"?id:value);
            }
        }
    }

    private sealed class TwoJoinSeed(int largeRows=0,bool nullLastLeftKey=false,bool wideKeys=false):IDatabaseImportSource{
        public IEnumerable<T> ReadTable<T>(global::Seamless.Database.System.Keys.DatabaseObject table){
            var shape=Assert.IsType<GeneratedRecordShape>(GeneratedRecordShape.TryCreate(typeof(T)));
            if(largeRows>0){
                var left=typeof(T).Name=="LeftRows";
                var count=left?16:largeRows;
                for(var index=1;index<=count;index++){
                    object value=index;
                    if(wideKeys){value=((long)index<<32)|7L;}
                    var nullMatch=nullLastLeftKey&&left&&index==count;
                    yield return (T)shape.Create(column=>nullMatch&&column=="MatchId"?null:value);
                }
                yield break;
            }
            var values=typeof(T).Name switch{
                "LeftRows"=>new[]{(1,10),(2,10),(3,99)},
                "MiddleRows"=>new[]{(10,20)},
                "RightRows"=>new[]{(20,37)},
                _=>throw new InvalidOperationException(typeof(T).Name)
            };
            foreach(var (id,value) in values){yield return (T)shape.Create(column=>column=="Id"?id:value);}
        }
    }
}
