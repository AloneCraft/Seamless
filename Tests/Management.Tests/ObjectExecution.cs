using System.Text.Json;
using Seamless.Management;
using Seamless.Management.Server;
using Designer=Seamless.Management.DatabaseDesigner;

namespace Management.Tests;

[Collection("AuditStorage")]
public sealed class ObjectExecution{
    [Fact]public async Task PublishedQueriesUseTheirScopeAndRespectPermissionsAndLimits(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"objects-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var owner=new UserAccount("admin","",[new("*",ManagementPermission.All)]);
        var definition=Designer.AddSchema(Designer.Empty("objects","Objects"),"dbo0");
        foreach(var schema in new[]{"","dbo0"}){
            definition=Designer.Apply(definition,new("Items",schema,[new("Id","int",true),new("Value","decimal",false)],[]));
            // 本体は生成される入口(スキーマの IReader)を q で読む。
            var source="q.";
            definition=Designer.ApplyQuery(definition,new("ItemList",schema,DatabaseQueryKind.View,[new("Id","int",false),new("Value","decimal",false)],[],"","return "+source+"Items.Select(row=>new ItemList(row.Id,row.Value));"));
            definition=Designer.ApplyQuery(definition,new("Amount",schema,DatabaseQueryKind.ScalarFunction,[],[new("id","int")],"decimal","return "+source+"Items.Where(row=>row.Id==id).Sum(row=>row.Value);"));
            definition=Designer.ApplyQuery(definition,new("Find",schema,DatabaseQueryKind.TableFunction,[new("Id","int",false)],[new("minimum","decimal")],"ISet<FindResult>","return "+source+"Items.Where(row=>row.Value>=minimum).Select(row=>new FindResult(row.Id));"));
        }
        NativeWorkflow.Publish(service,owner,definition);
        await service.CommitRowsAsync(owner,new("Objects",1,Guid.NewGuid(),[
            new("Items",TableRowChangeKind.Insert,Values:JsonSerializer.SerializeToElement(new{Id=1,Value=10m})),
            new("Items",TableRowChangeKind.Insert,Values:JsonSerializer.SerializeToElement(new{Id=2,Value=15m})),
            new("dbo0.Items",TableRowChangeKind.Insert,Values:JsonSerializer.SerializeToElement(new{Id=1,Value=20m}))]));
        foreach(var schema in new[]{"","dbo0."}){
            var amount=await service.ExecuteObjectAsync(owner,new("Objects",schema+"Amount",[JsonSerializer.SerializeToElement(1)],ExpectedVersion:1));
            var expected=10m;if(schema.Length>0){expected=20m;}
            Assert.False(amount.IsSequence);Assert.Equal(expected,amount.Value!.Value.GetDecimal());
            var view=await service.ExecuteObjectAsync(owner,new("Objects",schema+"ItemList",[],Limit:1));
            Assert.True(view.IsSequence);Assert.Single(view.Rows);
            var actual=view.Rows[0].GetProperty("value").GetDecimal();
            if(schema.Length==0){Assert.Contains(actual,new[]{10m,15m});}else{Assert.Equal(expected,actual);}
            Assert.Equal(schema.Length==0,view.HasMore);
            var find=await service.ExecuteObjectAsync(owner,new("Objects",schema+"Find",[JsonSerializer.SerializeToElement(18m)]));
            var count=0;if(schema.Length>0){count=1;}Assert.Equal(count,find.Rows.Length);
        }
        // DB を閲覧できる利用者は公開された関数とビューを実行できる。SQL の直接実行と詳細計測には追加の権限が要る。
        var viewer=new UserAccount("viewer","",[new("Objects",ManagementPermission.View)]);
        ObjectExecutionRequest amountOfOne=new("Objects","Amount",[JsonSerializer.SerializeToElement(1)]);
        Assert.Equal(10m,(await service.ExecuteObjectAsync(viewer,amountOfOne)).Value!.Value.GetDecimal());
        Assert.Equal(2,(await service.ExecuteObjectAsync(viewer,new("Objects","ItemList",[]))).Rows.Length);
        foreach(var (user,denied) in new[]{
            (viewer,amountOfOne with{MeasurementMode=ObjectExecutionMeasurementMode.Profiled}),
            (viewer,new("Objects","SQL",[],ExpectedVersion:1){SqlText="SELECT Value FROM Items;"}),
            (new UserAccount("outsider","",[]),amountOfOne)
        }){
            Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(()=>service.ExecuteObjectAsync(user,denied))).Code);
        }
        Assert.Equal("InvalidRequest",(await Assert.ThrowsAsync<ManagementException>(()=>service.ExecuteObjectAsync(owner,new("Objects","Amount",[])))).Code);
        Assert.Equal("NotFound",(await Assert.ThrowsAsync<ManagementException>(()=>service.ExecuteObjectAsync(owner,new("Objects","CreateView",[])))).Code);
        Assert.Equal("SchemaMismatch",(await Assert.ThrowsAsync<ManagementException>(()=>service.ExecuteObjectAsync(owner,new("Objects","ItemList",[],ExpectedVersion:2)))).Code);
    }
    [Fact]public async Task SqlBatchReturnsConfirmedWritesAndStopsOnTheFirstDeniedOrInvalidStatement(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"sql-batch-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var owner=new UserAccount("admin","",[new("*",ManagementPermission.All)]);
        var definition=Designer.Apply(Designer.Empty("sql-batch","Inventory"),new("Items","",[new("Id","int",true),new("Amount","int",false)],[]));
        NativeWorkflow.Publish(service,owner,definition);
        var reader=new UserAccount("reader","",[new("Inventory",ManagementPermission.View|ManagementPermission.ReadRows|ManagementPermission.Edit|ManagementPermission.Execute)]);
        Task<ObjectExecutionResult> Run(UserAccount user,string sql)=>service.ExecuteObjectAsync(user,new("Inventory","SQL",[],ExpectedVersion:1){SqlText=sql});
        var inserted=(await Run(owner,"INSERT INTO Items (Id,Amount) VALUES (1,10); SELECT Amount FROM Items;")).SqlStatements!;
        Assert.Equal(2,inserted.Length);
        Assert.Equal(1,inserted[0].RowsAffected);
        Assert.Equal(10,Assert.Single(inserted[1].Data!.Rows).GetProperty("0").GetInt32());
        var denied=(await Run(reader,"SELECT Amount FROM Items; UPDATE Items SET Amount=20 WHERE Id=1; DELETE FROM Items;")).SqlStatements!;
        Assert.Equal(2,denied.Length);
        Assert.NotNull(denied[1].Error);
        var partial=(await Run(owner,"UPDATE Items SET Amount=30 WHERE Id=1; SELECT Missing FROM Items; DELETE FROM Items;")).SqlStatements!;
        Assert.Equal(2,partial.Length);
        Assert.Equal(1,partial[0].RowsAffected);
        Assert.NotNull(partial[1].Error);
        var read=Assert.Single((await Run(reader,"SELECT Amount FROM Items;")).SqlStatements!);
        Assert.Equal(30,Assert.Single(read.Data!.Rows).GetProperty("0").GetInt32());
        var rolledBack=(await Run(owner,"BEGIN TRANSACTION; UPDATE Items SET Amount=50 WHERE Id=1; ROLLBACK; SELECT Amount FROM Items;")).SqlStatements!;
        Assert.Equal(4,rolledBack.Length);
        Assert.All(rolledBack,statement=>Assert.Null(statement.Error));
        Assert.Equal(30,Assert.Single(rolledBack[3].Data!.Rows).GetProperty("0").GetInt32());
    }
}
