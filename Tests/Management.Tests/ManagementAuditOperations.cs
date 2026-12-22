using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

public sealed class ManagementAuditOperations{
    [Fact]public async Task AuditAndRealPlansUseSharedInProcessIpcAndBrowserOperations(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"admin-"+Guid.NewGuid().ToString("N"));
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false)){
            var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
            var definition=NativeWorkflow.Database();
            definition=definition with{Source=definition.Source with{Files=definition.Source.Files.Select(file=>file with{Text=file.Text.Replace("using Seamless.Database;","using Seamless.Database;using System.Linq;using Seamless.FLinq;").Replace("public Table<Keys.Row,Tables.Row> Rows=>","public int Total()=>SumValues(this.Rows.Select(row=>row.Value).ToArray());[LinqIntercept(true)] private static int SumValues(int[] values)=>values.Where(value=>value>0).Select(value=>value*2).Sum();public Table<Keys.Row,Tables.Row> Rows=>")}).ToArray()}};
            using(var direct=new RuntimeCompiler().Compile(definition.Source)){
                Assert.NotEmpty(direct.Result.Plans);
            }
            NativeWorkflow.Publish(service,user,definition);
            Assert.NotEmpty(service.Plans(user,"db").Plans);
            await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[
                new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,Value=10})),new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=2,Value=20}))]));
            var query=new Definition("sum","Native",DefinitionKind.Query,"Model.Query","Run",new("1",[new("query.cs","using Seamless.Management.Server;namespace Model;public static class Query{public static int Run(ManagementExecutionContext context)=>context.GetDatabase<Db>().Total();}")],[]));
            NativeWorkflow.Publish(service,user,query);
            Assert.Equal(60,Assert.Single(service.Execute(user,new("sum",null,ManagementJson.Element(new{})),CancellationToken.None)).Value.GetInt32());
            var now=DateTimeOffset.UtcNow;
            foreach(var index in Enumerable.Range(1,125)){
                store.AppendAudit(new(Guid.NewGuid(),null,now,now,store.InstanceId,"tester","Native","Rows",AuditAction.DataChange,AuditOutcome.Succeeded,null,null,null,"Fixture-"+index,"AuditDemo"));
            }
            store.ApplyReadSummaryBatch(Guid.NewGuid(),[new(new(now.AddMinutes(-1),now,store.InstanceId,"tester","Native","AuditDemo.Query",null,null),7)]);
            await using var concurrent=new ConcurrentManagementOperations(service);await Check(concurrent);
            await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);server.Start();using var ipc=ManagementClient.ForLocalPipe(server.PipeName!);await Check(ipc);
            service.ChangeUser(user,new("auditor","TestPassword-456",[new("*",ManagementPermission.All)]));
            await StoredUserConnection.Use(service,"auditor","TestPassword-456",async authenticated=>{
                await Check(authenticated);
                service.ChangeUser(user,new("auditor",null,[new("Native",ManagementPermission.View)]));
                Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(()=>authenticated.AuditEventsAsync(new()))).Code);
                Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(()=>authenticated.ReadSummariesAsync(new()))).Code);
                Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(()=>authenticated.AuditDeliveryStatusAsync())).Code);
                Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(()=>authenticated.ReadAuditStatusAsync())).Code);
            });
            var viewer=new UserAccount("viewer","",[new("Native",ManagementPermission.View)]);
            Assert.Equal("Permission",Assert.Throws<ManagementException>(()=>service.AuditEvents(viewer,new())).Code);
        }
        using var embedded=InProcessManagementHost.Open(root);await Check(embedded);

        static async Task Check(IManagementOperations operations){
            var first=await operations.AuditEventsAsync(new(Text:"AuditDemo",Database:"Native",Limit:100));Assert.Equal(100,first.Items.Length);Assert.True(first.HasMore);
            var next=await operations.AuditEventsAsync(new(Text:"AuditDemo",Database:"Native",Before:first.NextBefore,Ceiling:first.Ceiling));
            Assert.Equal(25,next.Items.Length);Assert.False(next.HasMore);Assert.Equal(125,first.Items.Concat(next.Items).Select(item=>item.EventId).Distinct().Count());
            Assert.Equal(7,Assert.Single((await operations.ReadSummariesAsync(new(Text:"AuditDemo"))).Items).Count);
            Assert.NotNull(await operations.ReadAuditStatusAsync());Assert.NotNull(await operations.AuditDeliveryStatusAsync());
            var plans=await operations.PlansAsync("db");Assert.NotEmpty(plans);
            Assert.Contains(plans.SelectMany(plan=>plan.Nodes),node=>node.Kind=="SourceOperator"&&node.Label=="Where");
            Assert.Contains(plans.SelectMany(plan=>plan.Nodes),node=>node.SourcePath is not null&&node.Start>=0);
            Assert.All(plans,plan=>Assert.Contains("digraph ExecutionPlan",plan.ToDot()));
            Assert.Equal("InvalidRequest",(await Assert.ThrowsAsync<ManagementException>(()=>operations.AuditEventsAsync(new(FromUtc:DateTimeOffset.UtcNow,ToUtc:DateTimeOffset.UtcNow.AddDays(-1))))).Code);
        }
    }
}
