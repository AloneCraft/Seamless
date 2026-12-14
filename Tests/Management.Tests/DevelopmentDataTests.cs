using Seamless.Management;
using Seamless.Management.Server;
namespace Management.Tests;
public sealed partial class SourceProjectBuildInspection{
    [Fact]
    public async Task DevelopmentDataCarriesDirectAndRuntimeRowsAndDetectsDirectWrites(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"mixed-"+Guid.NewGuid().ToString("N"));
        var published=Path.Combine(root,"published");
        var model=NativeWorkflow.Database();
        var text=model.Source.Files.Single().Text
            .Replace("DatabaseContainer(options)","global::Seamless.Database.Query.RuntimeSqlDatabaseContainer(options,\"transfer-sql\")",StringComparison.Ordinal)
            .Replace("public Table<Keys.Row,Tables.Row> Rows=>","public Set<int,Logs.Item> Logs=>this.Set<int,Logs.Item>();public Table<Keys.Row,Tables.Row> Rows=>",StringComparison.Ordinal)
            .Replace("namespace Tables{","namespace Logs{public readonly record struct Item(int Key,long Amount):Seamless.Collections.IRecord<int>;} namespace Tables{",StringComparison.Ordinal);
        var definition=model with{Source=model.Source with{Files=[new("schema.cs",text)]}};
        DefinitionVersion active;
        using(var initial=InProcessManagementHost.Create(published)){
            initial.Invoke((service,actor)=>NativeWorkflow.Publish(service,actor,definition));
            active=await initial.GetDefinitionAsync(model.Id);
        }
        using(var store=new ManagementStore(published))
        using(var runtime=new NativeRuntime(store,startAuditWorker:false))
        using(var instance=new DatabaseInstance(active.Definition,Path.Combine(ManagementPlacement.GenerationPath(published,active.StoragePath),"data"),runtime.ReadArtifact(active))){
            instance.Open();
            var catalog=((Seamless.Database.Query.RuntimeSqlDatabaseContainer)instance.Database).RuntimeSql;
            using var tx=catalog.BeginTransaction();
            catalog.CreateTable("dbo","Scores",[new("Id","int",false,IsPrimaryKey:true),new("Label","nvarchar",true,Length:32)]);
            catalog.InsertRow("dbo","Scores",[7,"動的行"]);
            tx.Commit();
        }
        using var source=InProcessManagementHost.Open(published);
        Task AddLog(IManagementOperations operations,int key)=>operations.CommitRowsAsync(new("Native",1,Guid.NewGuid(),[
            new("Logs",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Key=key,Amount=10L*key}))]));
        async Task Check(IManagementOperations operations){
            var log=Assert.Single((await operations.ReadRowsAsync(new("Native","Logs"))).Rows);
            Assert.Equal(20L,log.Values.GetProperty("amount").GetInt64());
            var databases=await operations.DatabasesAsync();
            var db=databases.Items.Single(item=>item.DefinitionId=="db");
            var table=(await operations.ObjectsAsync(new(db.Id,databases.VersionToken))).Items.Single(item=>item.Name=="Scores");
            var score=Assert.Single((await operations.ReadRowsAsync(new("Native",table.Id))).Rows);
            Assert.Equal("動的行",score.Values.GetProperty("Label").GetString());
        }
        await AddLog(source,2);
        var solution=Path.Combine(root,"solution");
        var start=await PrepareDevelopmentServerAsync(solution,definition);
        var request=new DevelopmentDataRequest(Path.Combine(solution,"Server","Server.csproj"),model.Id,Guid.NewGuid(),DevelopmentDataAction.Prepare);
        Task<DevelopmentDataResult> Run(DevelopmentDataAction action)=>((IDevelopmentDataOperations)source).TransferAsync(request with{Action=action},default);
        await using(var test=await start()){
            var preview=await Run(DevelopmentDataAction.Prepare);
            Assert.Equal(2,preview.Rows);
            await AddLog(test.Operations,3);
            Assert.Equal("Conflict",(await Assert.ThrowsAsync<ManagementException>(()=>Run(DevelopmentDataAction.Confirm))).Code);
            await Run(DevelopmentDataAction.Cancel);
            request=request with{OperationId=Guid.NewGuid()};
            await Run(DevelopmentDataAction.Prepare);
            await Run(DevelopmentDataAction.Confirm);
            await Check(test.Operations);
            await Check(source);
        }
        await using var reopened=await start();
        await Check(reopened.Operations);
    }
    [Fact]
    public async Task DevelopmentDataPreservesOldRowsOnMigrationAndStorageFailuresAndRecoversPromotion(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"faults-"+Guid.NewGuid().ToString("N"));
        static Definition Database(bool target){
            var columns=target?"public partial int Id{get;}[Key] public partial int Value{get;}":"[Key] public partial int Id{get;}public partial int? Value{get;}";
            var constraint=target?"[DatabaseConstraint] private static bool CheckId(IReader db)=>db.Rows.All(row=>row.Id>=0);":"";
            var table=target?"public partial Relation<Keys.Row,Tables.Row> Rows{get;set;}":"public Table<Keys.Row,Tables.Row> Rows=>this.Table<Keys.Row,Tables.Row>(row=>new(row.Id));";
            var text=$$"""
                using Seamless.Database;
                using System.Linq;
                namespace Transfer{
                    internal static partial class DatabaseGenerator;
                    public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options){
                        {{table}}
                        {{constraint}}
                    }
                    namespace Tables{
                        public partial struct Row{ {{columns}} }
                    }
                }
                """;
            return new("transfer","Transfer",DefinitionKind.Database,"Transfer.Db","",new("1",[new("definition.cs",text)],[]));
        }
        using var source=InProcessManagementHost.Create(Path.Combine(root,"published"));
        source.Invoke((service,actor)=>NativeWorkflow.Publish(service,actor,Database(false)));
        Task Insert(IManagementOperations operations,int id,int? value)=>operations.CommitRowsAsync(new("Transfer",1,Guid.NewGuid(),[
            new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=id,Value=value}))]));
        async Task<int> OnlyId(IManagementOperations operations)=>
            Assert.Single((await operations.ReadRowsAsync(new("Transfer","Rows"))).Rows).Values.GetProperty("id").GetInt32();
        var solution=Path.Combine(root,"solution");
        var start=await PrepareDevelopmentServerAsync(solution,Database(true));
        var request=new DevelopmentDataRequest(Path.Combine(solution,"Server","Server.csproj"),"transfer",Guid.NewGuid(),DevelopmentDataAction.Prepare);
        Task<DevelopmentDataResult> Run(DevelopmentDataAction action)=>((IDevelopmentDataOperations)source).TransferAsync(request with{Action=action},default);
        await Insert(source,1,10);
        await using(var test=await start()){
            await Insert(test.Operations,2,20);
            async Task InvalidRow(int id,int? value,string cause){
                await Insert(source,id,value);
                var failure=await Assert.ThrowsAsync<ManagementException>(()=>Run(DevelopmentDataAction.Prepare));
                Assert.Contains(cause,failure.Message);
                Assert.Equal(2,await OnlyId(test.Operations));
                Assert.Equal(1,(await test.Operations.GetDefinitionAsync("transfer")).Version);
                var rows=(await source.ReadRowsAsync(new("Transfer","Rows"))).Rows;
                Assert.Equal(2,rows.Length);
                var invalid=rows.Single(row=>row.Values.GetProperty("id").GetInt32()==id);
                await source.CommitRowsAsync(new("Transfer",1,Guid.NewGuid(),[new("Rows",TableRowChangeKind.Delete,invalid.Key,invalid.Stamp)]));
                request=request with{OperationId=Guid.NewGuid()};
            }
            await InvalidRow(3,null,"NULL");
            await InvalidRow(3,10,"Duplicate key");
            await InvalidRow(-1,30,"CheckId");
            await Run(DevelopmentDataAction.Prepare);
            var operations=Assert.IsType<ConcurrentManagementOperations>(test.Operations);
            var interruption="Prepared";
            await operations.InvokeAuthenticatedAsync(()=>LocalOwnerIdentity.Capture().Account(),(service,_)=>{
                service.PublicationCheckpoint=(phase,id)=>{
                    if(phase!=interruption||id!=request.OperationId){return;}
                    if(phase=="Prepared"){throw new IOException("ERROR_DISK_FULL",unchecked((int)0x80070070));}
                    throw new IOException("STOP_BEFORE_PROMOTION");
                };
                return true;
            },default);
            Assert.Contains("ERROR_DISK_FULL",(await Assert.ThrowsAsync<ManagementException>(()=>Run(DevelopmentDataAction.Confirm))).Message);
            Assert.Equal(2,await OnlyId(test.Operations));
            Assert.Equal(1,(await test.Operations.GetDefinitionAsync("transfer")).Version);
            Assert.Null((await test.Operations.InfoAsync()).TestDatabase!.DataSavedAt);
            var saved=Assert.Single(Directory.GetDirectories(Path.Combine(solution,".seamless","backup")));
            Assert.True(File.Exists(Path.Combine(saved,"definition-version.json")));
            interruption="PromotionPending";
            Assert.Contains("STOP_BEFORE_PROMOTION",(await Assert.ThrowsAsync<ManagementException>(()=>Run(DevelopmentDataAction.Confirm))).Message);
            Assert.True(File.Exists(Path.Combine(saved,"definition-version.json")));
            Assert.Equal("RecoveryRequired",(await Assert.ThrowsAsync<ManagementException>(()=>Run(DevelopmentDataAction.Confirm))).Code);
        }
        await using var reopened=await start();
        var done=await Run(DevelopmentDataAction.Confirm);
        Assert.Equal(2,done.TestVersion);
        var info=Assert.IsType<TestDatabaseInfo>((await reopened.Operations.InfoAsync()).TestDatabase);
        Assert.Equal(done.PublishedVersion,info.DataVersion);
        Assert.Equal(done.SavedAt,info.DataSavedAt);
        Assert.True(File.Exists(Path.Combine(done.Backup!,"definition-version.json")));
        Assert.Equal(1,await OnlyId(reopened.Operations));
        Assert.Equal(2,(await reopened.Operations.GetDefinitionAsync("transfer")).Version);
        Assert.Equal(1,await OnlyId(source));
    }
    [Fact]
    public async Task DevelopmentDataNeedsConfirmationAndRejectsChangedTestRows(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"data-"+Guid.NewGuid().ToString("N"));
        var definition=Seamless.Management.DatabaseDesigner.Apply(Seamless.Management.DatabaseDesigner.Empty("development","Development"),
            new("Rows","",[new("Id","int",true),new("Value","int",false)],[]));
        using var source=InProcessManagementHost.Create(Path.Combine(root,"published"));
        source.Invoke((service,actor)=>NativeWorkflow.Publish(service,actor,definition));
        Task Insert(IManagementOperations operations,int id)=>operations.CommitRowsAsync(new(definition.Database,1,Guid.NewGuid(),[
            new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=id,Value=id*10}))]));
        async Task<int[]> Values(IManagementOperations operations){
            var page=await operations.ReadRowsAsync(new(definition.Database,"Rows",1000));
            var values=new List<int>();
            while(true){
                values.AddRange(page.Rows.Select(row=>row.Values.GetProperty("value").GetInt32()));
                if(!page.HasMore){return values.Order().ToArray();}
                Assert.NotNull(page.NextCursor);
                page=await operations.ReadRowsAsync(new(definition.Database,"Rows",1000,page.Version){Cursor=page.NextCursor});
            }
        }
        await Insert(source,1);
        var snapshot=Enumerable.Range(100,1000).Select(id=>id*10).Prepend(10).ToArray();
        var solution=Path.Combine(root,"solution");
        var start=await PrepareDevelopmentServerAsync(solution,definition);
        var request=new DevelopmentDataRequest(Path.Combine(solution,"Server","Server.csproj"),definition.Id,Guid.NewGuid(),DevelopmentDataAction.Prepare);
        Task<DevelopmentDataResult> Run(DevelopmentDataAction action)=>((IDevelopmentDataOperations)source).TransferAsync(request with{Action=action},default);
        await using(var test=await start()){
            await Insert(test.Operations,2);
            using(var cancel=new CancellationTokenSource()){
                source.Invoke((service,_)=>service.AfterBackupPointPinned=cancel.Cancel);
                try{
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>((IDevelopmentDataOperations)source).TransferAsync(request,cancel.Token));
                    Assert.True(cancel.IsCancellationRequested);
                    Assert.Equal(new[]{20},await Values(test.Operations));
                }finally{source.Invoke((service,_)=>{service.AfterBackupPointPinned=null;return true;});}
            }
            var pending=await Run(DevelopmentDataAction.Prepare);
            Assert.Equal(1,pending.PublishedVersion);
            Assert.Equal(1,pending.Rows);
            Assert.Null(pending.Backup);
            Assert.Equal(pending,await ((IDevelopmentDataOperations)source).TransferAsync(request with{OperationId=Guid.NewGuid()},default));
            Assert.Equal(new[]{20},await Values(test.Operations));
            await Insert(test.Operations,3);
            Assert.Equal("Conflict",(await Assert.ThrowsAsync<ManagementException>(()=>Run(DevelopmentDataAction.Confirm))).Code);
            await Run(DevelopmentDataAction.Cancel);
            Assert.Equal(new[]{20,30},await Values(test.Operations));
            await source.CommitRowsAsync(new(definition.Database,1,Guid.NewGuid(),Enumerable.Range(100,1000)
                .Select(id=>new TableRowChange("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=id,Value=id*10}))).ToArray()));
            request=request with{OperationId=Guid.NewGuid()};
            var next=await Run(DevelopmentDataAction.Prepare);
            Assert.Equal(snapshot.Length,next.Rows);
            await Insert(source,4);
            var confirmed=await Run(DevelopmentDataAction.Confirm);
            Assert.Equal(next.SavedAt,confirmed.SavedAt);
            Assert.Equal(2,confirmed.TestVersion);
            Assert.Equal(Path.Combine(solution,".seamless","backup"),Path.GetDirectoryName(confirmed.Backup));
            Assert.True(File.Exists(Path.Combine(confirmed.Backup!,"definition-version.json")));
            Assert.Equal(confirmed,await Run(DevelopmentDataAction.Confirm));
            Assert.Equal("Conflict",(await Assert.ThrowsAsync<ManagementException>(()=>Run(DevelopmentDataAction.Prepare))).Code);
            Assert.Equal(snapshot,await Values(test.Operations));
            Assert.Equal(snapshot.Append(40).Order(),await Values(source));
        }
        await using var reopened=await start();
        Assert.Equal(snapshot,await Values(reopened.Operations));
        Assert.Equal(2,(await reopened.Operations.GetDefinitionAsync(definition.Id)).Version);
        Assert.Equal(snapshot.Append(40).Order(),await Values(source));
    }
}
