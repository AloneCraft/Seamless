using System.Collections;
using System.Diagnostics;
using System.Net;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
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
        var id=new ColumnCatalog(1,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var match=id with{Ordinal=2,Name="MatchId"};
        var payload=id with{Ordinal=2,Name="Payload"};
        var catalog=new DatabaseCatalog("TwoJoinDecisionFixture",[new SchemaCatalog("dbo",[
            new TableCatalog("LeftRows",[id,match],new("PK_LeftRows",[new("Id",false)])),
            new TableCatalog("MiddleRows",[id,match],new("PK_MiddleRows",[new("Id",false)])),
            new TableCatalog("RightRows",[id,payload],new("PK_RightRows",[new("Id",false)]))
        ],[new ViewCatalog("Matches",[id,payload],null,"""
            CREATE VIEW dbo.Matches AS
                SELECT l.Id,r.Payload FROM dbo.LeftRows l
                INNER JOIN dbo.MiddleRows m ON l.MatchId=m.Id
                INNER JOIN dbo.RightRows r ON m.MatchId=r.Id
            """)])],DefaultCollation:"Latin1_General_100_BIN2");
        var generated=CSharpDatabaseGenerator.Generate(catalog,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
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

            OptimizationDecisionSnapshot Capture(bool point,string route){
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
                    Assert.Equal(route,decision.ActualRoute);
                    Assert.NotNull(decision.PlanKey);
                    Assert.NotNull(decision.NodeId);
                });
                output.WriteLine(json.GetRawText());
                return decisions;
            }
        }finally{AppContext.SetSwitch(pointSwitch,wasEnabled);context.Unload();}
    }

    private sealed class TwoJoinSeed:IDatabaseImportSource{
        public IEnumerable<T> ReadTable<T>(global::Seamless.Database.System.Keys.DatabaseObject table){
            var shape=Assert.IsType<GeneratedRecordShape>(GeneratedRecordShape.TryCreate(typeof(T)));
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
