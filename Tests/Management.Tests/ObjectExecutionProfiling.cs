using System.Text.Json;
using Seamless.Management;
using Seamless.Management.Server;
using Service=Seamless.Management.Server.ManagementService;

namespace Management.Tests;

[Collection("AuditStorage")]
public sealed class ObjectExecutionProfiling{
    [Fact]public async Task NamedFinalStageReusesArtifactProfileAndRequiresSourceAccess(){
        using var fixture=new Fixture();
        await using var server=global::Seamless.Management.Server.ManagementServer.ForLocalOwner(fixture.Service);
        server.Start();
        using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        var request=new FunctionExecutionRequest(new(FunctionOrigin.DatabaseMember,"db:db","db","Amount"),[]){
            ExpectedVersion=1,OptimizationStages=[QueryOptimizationStage.Original,QueryOptimizationStage.Final],
            CaptureStageReplay=true,IncludeOptimizationCode=true
        };
        var response=await client.ExecuteFunctionAsync(request);
        var comparison=Assert.IsType<QueryOptimizationComparison>(response.OptimizationComparison);
        Assert.All(comparison.Executions,stage=>Assert.Equal(5,stage.Result!.Value!.Value.GetInt32()));
        Assert.Null(comparison.Executions[0].Replay!.WhereRegions);
        var region=Assert.Single(comparison.Executions[1].Replay!.WhereRegions!);
        var count=Assert.Single(region.Counts);
        Assert.True(region.Complete);
        Assert.Equal(3,count.InputCount);
        Assert.Equal(2,count.OutputCount);
        var plans=fixture.Service.Plans(fixture.Owner,"db").Plans;
        var plan=Assert.Single(plans,plan=>QueryVisualizationData.PlanKey(plan)==region.PlanKey);
        Assert.Contains(plan.Nodes,node=>node.Id==count.NodeId&&node.Label=="Where");

        var executor=new UserAccount("executor","",[new("Native",ManagementPermission.View|ManagementPermission.Execute|ManagementPermission.ReadRows)]);
        var withoutSource=await fixture.Service.ExecuteObjectAsync(executor,new("Native","Amount",[]){
            OptimizationStages=[QueryOptimizationStage.Final],CaptureStageReplay=true
        });
        var restricted=Assert.Single(withoutSource.OptimizationComparison!.Executions);
        Assert.Equal(5,restricted.Result!.Value!.Value.GetInt32());
        Assert.Null(restricted.Replay!.WhereRegions);
        var denied=await Assert.ThrowsAsync<ManagementException>(()=>fixture.Service.ExecuteFunctionAsync(executor,request));
        Assert.Equal("Permission",denied.Code);
    }

    [Fact]public async Task DatabaseAndRegisteredFunctionsReturnBoundProfileOnlyWhenExplicitlyRequestedAndThroughThePipe(){
        using var fixture=new Fixture();
        var viewer=new UserAccount("viewer","",[new("Native",ManagementPermission.View)]);
        var plain=await fixture.Service.ExecuteObjectAsync(viewer,new("Native","Amount",[]));
        var member=await fixture.Service.ExecuteFunctionAsync(viewer,new(new(FunctionOrigin.DatabaseMember,"db:db","db","Amount"),[]));
        Assert.Equal(5,member.Value!.Value.GetInt32());
        var summary=await fixture.Service.ExecuteObjectAsync(fixture.Owner,new("Native","Amount",[]){MeasurementMode=ObjectExecutionMeasurementMode.Summary});
        Assert.Null(plain.Profile);Assert.Null(summary.Profile);Assert.Equal(5,plain.Value!.Value.GetInt32());
        var profiled=await fixture.Service.ExecuteObjectAsync(fixture.Owner,new("Native","Amount",[]){MeasurementMode=ObjectExecutionMeasurementMode.Profiled});
        Check(profiled,"db","Amount");Assert.Equal(5,profiled.Value!.Value.GetInt32());
        var projected=await fixture.Service.ExecuteObjectAsync(fixture.Owner,new("Native","ProjectedAmount",[]){MeasurementMode=ObjectExecutionMeasurementMode.Profiled});
        Assert.Equal(10,projected.Value!.Value.GetInt32());
        await using var server=global::Seamless.Management.Server.ManagementServer.ForLocalOwner(fixture.Service);server.Start();using var client=ManagementClient.ForLocalPipe(server.PipeName!);
        var target=new FunctionTarget(FunctionOrigin.RegisteredEntry,"db:db","profile-entry","profile-entry");
        var result=await client.ExecuteFunctionAsync(new(target,[]){MeasurementMode=ObjectExecutionMeasurementMode.Profiled});
        Check(result,"profile-entry","profile-entry");Assert.Equal(5,result.Value!.Value.GetInt32());
        await fixture.Service.DisposeExecutionHistoryAsync();
        var history=await client.QueryExecutionHistoryAsync(new("profile-entry","profile-entry",Limit:1){ExecutionId=result.Statistics!.ExecutionId});
        var observation=Assert.Single(history.Items).Observation;
        var flow=Assert.Single(Assert.IsType<QueryExecutionReplay>(observation.Replay).OperatorFlows!,item=>!item.Scalar);
        var profile=Assert.Single(result.Profile!.Regions);
        Assert.Equal(Assert.Single(profile.WhereCounts!).NodeId,flow.NodeId);
        var site=profile.Target.CallSite;
        Assert.Equal(QueryVisualizationData.PlanKey(profile.Target.MethodKey,profile.Target.SourceHash,profile.Target.GeneratedBodyHash,new(site.Path,site.Start,site.Length,site.Caller)),flow.PlanKey);
        var plan=await client.QueryPlansAsync(new("profile-entry","profile-entry"){HistoricalVersion=observation.Version});
        Assert.Equal(observation.ArtifactHash,plan.ArtifactHash);
        var recordedPlan=Assert.Single(plan.Selection.Plans,candidate=>QueryVisualizationData.PlanKey(candidate)==flow.PlanKey);
        Assert.Contains(recordedPlan.Nodes,node=>node.Id==flow.NodeId&&node.Layer=="Selected"&&node.Label=="Where");
        Assert.Equal(3,flow.InputTicks.Length);Assert.Equal(2,flow.OutputTicks.Length);
        Assert.True(flow.Complete);Assert.All(flow.InputTicks.Concat(flow.OutputTicks),tick=>Assert.InRange(tick,observation.Replay!.InvocationTicks,observation.Elapsed.Ticks));
        var projectedHistory=await client.QueryExecutionHistoryAsync(new("db","ProjectedAmount",Limit:1){ExecutionId=projected.Statistics!.ExecutionId});
        var projection=Assert.Single(Assert.Single(projectedHistory.Items).Observation.Replay!.OperatorFlows!,item=>!item.Scalar&&item.Incoming is{Length:>0});
        Assert.Equal(projection.InputTicks,Assert.Single(projection.Incoming!).Ticks);
        if(Environment.GetEnvironmentVariable("SEAMLESS_REPLAY_BROWSER_ROOT_FILE") is{} seed){
            await File.WriteAllTextAsync(seed,fixture.Root);
        }
        var json=JsonSerializer.Serialize(new ObjectExecutionResult(1,false,null,[],[],false),ManagementJson.Options);Assert.DoesNotContain("profile",json,StringComparison.OrdinalIgnoreCase);
        var request=new FunctionExecutionRequest(target,[]){MeasurementMode=ObjectExecutionMeasurementMode.Profiled};Assert.Equal(ObjectExecutionMeasurementMode.Profiled,JsonSerializer.Deserialize<FunctionExecutionRequest>(JsonSerializer.Serialize(request,ManagementJson.Options),ManagementJson.Options)!.MeasurementMode);
    }
    [Fact]public async Task ProfileMetadataNeedsSourcePermissionBeforeInvocationAndAfterPermissionRevocation(){
        using var fixture=new Fixture(sequence:true);var permissions=ManagementPermission.View|ManagementPermission.Execute|ManagementPermission.ReadRows;
        fixture.Service.ChangeUser(fixture.Owner,new("profile-reader","TestPassword-456",[new("Native",permissions)]));var reader=fixture.Service.Authenticate(fixture.Service.Login(new("profile-reader","TestPassword-456")).Token);
        Assert.Equal(5,(await fixture.Service.ExecuteObjectAsync(reader,new("Native","Amount",[]))).Value!.Value.GetInt32());
        var denied=await Assert.ThrowsAsync<ManagementException>(()=>fixture.Service.ExecuteObjectAsync(reader,new("Native","Amount",[]){MeasurementMode=ObjectExecutionMeasurementMode.Profiled}));Assert.Equal("Permission",denied.Code);
        fixture.Service.ChangeUser(fixture.Owner,new("profile-reader",null,[new("Native",permissions|ManagementPermission.Edit)]));
        fixture.Service.AfterRowAuthorization=()=>fixture.Service.ChangeUser(fixture.Owner,new("profile-reader",null,[new("Native",permissions)]));
        try{var revoked=await Assert.ThrowsAsync<ManagementException>(()=>fixture.Service.ExecuteObjectAsync(reader,new("Native","Amount",[]){MeasurementMode=ObjectExecutionMeasurementMode.Profiled}));Assert.Equal("Permission",revoked.Code);}
        finally{fixture.Service.AfterRowAuthorization=null;}
        fixture.Service.ChangeUser(fixture.Owner,new("profile-reader",null,[new("Native",permissions|ManagementPermission.Edit)]));
        var revokedAfterOutput=false;
        fixture.Service.AfterQueryRow=()=>{revokedAfterOutput=true;fixture.Service.ChangeUser(fixture.Owner,new("profile-reader",null,[new("Native",permissions)]));};
        try{var target=new FunctionTarget(FunctionOrigin.RegisteredEntry,"db:db","profile-entry","profile-entry");var revoked=await Assert.ThrowsAsync<ManagementException>(()=>fixture.Service.ExecuteFunctionAsync(reader,new(target,[]){MeasurementMode=ObjectExecutionMeasurementMode.Profiled}));Assert.True(revokedAfterOutput);Assert.Equal("Permission",revoked.Code);}
        finally{fixture.Service.AfterQueryRow=null;}
        Assert.Equal(5,(await fixture.Service.ExecuteObjectAsync(fixture.Owner,new("Native","Amount",[]))).Value!.Value.GetInt32());Assert.Null(Seamless.Execution.QueryProfiler.Current);
    }
    [Fact]public async Task FailedExecutionKeepsItsObservedOperatorPrefixInHistory(){
        using var fixture=new Fixture();
        await Assert.ThrowsAsync<OverflowException>(()=>fixture.Service.ExecuteObjectAsync(fixture.Owner,new("Native","FailedAmount",[]){MeasurementMode=ObjectExecutionMeasurementMode.Profiled}));
        await fixture.Service.DisposeExecutionHistoryAsync();
        var list=await fixture.Service.QueryExecutionHistoryAsync(fixture.Owner,new("db","FailedAmount"));
        var id=Assert.Single(list.Items).Observation.ExecutionId;
        var page=await fixture.Service.QueryExecutionHistoryAsync(fixture.Owner,new("db","FailedAmount",Limit:1){ExecutionId=id});
        var observation=Assert.Single(page.Items).Observation;
        Assert.Equal("Failed",observation.Outcome);Assert.Equal("OverflowException",observation.ErrorCode);
        var replay=Assert.IsType<QueryExecutionReplay>(observation.Replay);
        Assert.False(replay.Complete);
        var filter=Assert.Single(replay.OperatorFlows!,flow=>!flow.Scalar);
        Assert.Equal(3,filter.InputTicks.Length);Assert.Equal(2,filter.OutputTicks.Length);Assert.False(filter.Complete);
        Assert.Empty(Assert.Single(replay.OperatorFlows!,flow=>flow.Scalar).OutputTicks);
    }
    private static void Check(ObjectExecutionResult result,string definitionId,string objectId){
        var profile=Assert.IsType<ObjectExecutionProfile>(result.Profile);var stats=Assert.IsType<ObjectExecutionStatistics>(result.Statistics);
        Assert.Equal(stats.ExecutionId,profile.ExecutionId);Assert.Equal(definitionId,profile.DefinitionId);Assert.Equal(objectId,profile.ObjectId);Assert.Equal(stats.Version,profile.Version);Assert.Equal(stats.ArtifactHash,profile.ArtifactHash);
        Assert.True(profile.QueryStartedTimestamp<=profile.StartedTimestamp);var region=Assert.Single(profile.Regions);Assert.Equal(2,region.InputCount);Assert.Equal(1,region.OutputCount);Assert.True(region.InputCountKnown);Assert.Equal("FusedPipelineInclusive",region.Scope);Assert.Equal("Succeeded",region.Outcome);
        Assert.Contains("NodeProfileNotPersisted",profile.Diagnostics);Assert.Contains("WorkerNotCollected",profile.Diagnostics);
    }
    private sealed class Fixture:IDisposable{
        private readonly ManagementStore store;
        internal string Root=>this.store.Root;
        internal Service Service{get;}
        internal UserAccount Owner{get;}=new("admin","",[new("*",ManagementPermission.All)]);
        internal Fixture(bool sequence=false){
            var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"profile-api-"+Guid.NewGuid().ToString("N"));
            this.store=ManagementStore.Initialize(root,"admin","TestPassword-123");this.Service=new(this.store,null,startAuditWorker:false);
            try{
                var database=NativeWorkflow.Database();database=database with{Source=database.Source with{Files=database.Source.Files.Select(file=>file with{Text="using System.Linq;using Seamless.FLinq;"+file.Text+"\nnamespace Model{public sealed class ProfileHelpers{[LinqIntercept(true)] internal static int ProfileSum(int[] values)=>values.Where(value=>value>1).Sum();[LinqIntercept(true)] internal static int ProjectSum(int[] values)=>values.Where(value=>value>1).Select(value=>value*2).Sum();}public static class DbQueries{extension(Db.IReader q){public int Amount()=>ProfileHelpers.ProfileSum(new[]{1,2,3});public int ProjectedAmount()=>ProfileHelpers.ProjectSum(new[]{1,2,3});public int FailedAmount()=>ProfileHelpers.ProfileSum(new[]{1,int.MaxValue,int.MaxValue});}}}"}).ToArray()}};
                NativeWorkflow.Publish(this.Service,this.Owner,database);
                var entry="public static int Run(ManagementExecutionContext context)=>Compute(new[]{1,2,3});";
                if(sequence){entry="public static System.Collections.Generic.IEnumerable<int> Run(ManagementExecutionContext context){yield return Compute(new[]{1,2,3});}";}
                var query=new Definition("profile-entry","Native",DefinitionKind.Query,"Model.Registered","Run",new("1",[new("profile-entry.cs","using System.Linq;using Seamless.FLinq;using Seamless.Management.Server;namespace Model;public sealed class Registered{"+entry+"[LinqIntercept(true)] private static int Compute(int[] values)=>values.Where(value=>value>1).Sum();}")],[]));
                NativeWorkflow.Publish(this.Service,this.Owner,query);
            }catch{this.Service.Dispose();this.store.Dispose();throw;}
        }
        public void Dispose(){this.Service.Dispose();this.store.Dispose();}
    }
}
