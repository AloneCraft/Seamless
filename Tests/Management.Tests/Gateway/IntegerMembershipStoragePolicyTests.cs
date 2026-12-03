using System.Text.Json;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Execution;
using Xunit.Abstractions;

namespace Seamless.Database.Gateway.Tests;

public sealed class IntegerMembershipStoragePolicyTests(ITestOutputHelper output){
    [Fact,Trait("Category","Integration")]
    public async Task SavedDatabasePreferenceIsReportedWhenDurableTableDoesNotMatchMemoryCalibration(){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")
            ??throw new InvalidOperationException("Missing isolated data root.");
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")
            ??throw new InvalidOperationException("Missing isolated cache root.");
        var root=Path.Combine(data,"membership-policy-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        var options=new DatabaseContainerOptions{IndexSize=128,PageSize=4096,SegmentSize=65536,MemorySize=65536};
        const string database="membershipOwner";
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var table=new TableCatalog("Items",[new(0,"Id",integer,false),new(1,"Value",integer,false)],
            new("PK_Items",[new("Id",false)]));
        var catalog=new DatabaseCatalog(database,[new SchemaCatalog("dbo",[table])],"Japanese_CI_AS");
        int databaseId;
        using(var host=await GatewayDatabaseHost.OpenAsync(root,compiler,options,[catalog])){
            var published=Assert.Single(host.Transactions.PublishedCatalog());
            databaseId=published.Id;
            Assert.Equal(DatabaseStorageMode.Storage,published.Adapter.Database.Options.StorageMode);
            using var session=new SessionContext(1,database);
            var gateway=new SqlExecutionEngine(host.Databases);
            _=gateway.Execute("INSERT INTO dbo.Items(Id, Value) VALUES (1, 1), (2, 4)",session).Rows.ToArray();
            var plan=Prepare(host.Databases);
            host.Transactions.SaveCalibrationSettings(databaseId,new("db:"+databaseId,0,0),CancellationToken.None);
            Verify(plan,1,0);
            host.Transactions.SaveCalibrationSettings(databaseId,new("db:"+databaseId,1,2.5),CancellationToken.None);
            Verify(plan,2,2.5);
        }
        using var recovered=await GatewayDatabaseHost.OpenAsync(root,compiler,options);
        Assert.Equal(databaseId,Assert.Single(recovered.Transactions.PublishedCatalog()).Id);
        Verify(Prepare(recovered.Databases),2,2.5);

        SqlQueryPlan Prepare(DatabaseRegistry registry){
            using var profileData=new MemoryStream();
            var profile=new IntegerMembershipProfile("memory-fixture",typeof(SqlQueryEngine).Module.ModuleVersionId,
                Environment.Version.ToString(),Environment.OSVersion.VersionString,Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),
                IntegerMembershipProfile.ReadAffinity(),2,2,1<<20,1,1.025,1){
                PageBytes=options.PageSize,SegmentBytes=options.SegmentSize,StoreMemoryBytes=options.MemorySize
            };
            profile.Write(profileData);
            profileData.Position=0;
            return new SqlQueryEngine(registry,profileData,profile.ComparisonId).Prepare(
                "SELECT Id, Value FROM dbo.Items WHERE Value IN (1,2)",database);
        }

        void Verify(SqlQueryPlan plan,long revision,double percent){
            using var profiler=QueryProfiler.Begin();
            var scope=new ExecutionOptions{ParentBudget=new ResourceBudget(1<<20,0),MaximumQueryWorkers=1};
            Assert.Equal(new object?[]{1,1},Assert.Single(plan.Execute(options:scope).Rows));
            var snapshot=Assert.IsType<OptimizationDecisionSnapshot>(profiler.Complete().OptimizationDecisions);
            var decision=Assert.Single(snapshot.Decisions,item=>item.Kind=="IntegerMembership");
            Assert.Equal("SqlPredicate",decision.ActualRoute);
            Assert.Equal("StoreShapeMismatch",decision.Reason);
            Assert.Equal(revision,decision.CalibrationPolicyRevision);
            Assert.Contains(new OptimizationDecisionValue("MaximumLowMemoryDelayPercent",percent,"%","Configured"),decision.Calibration!);
            Assert.DoesNotContain(decision.Calibration!,value=>value.Name=="LinearRelativeToHashPercent");
            Assert.Contains(new OptimizationDecisionCandidate("Hash","Excluded","StoreShapeMismatch"),decision.Candidates);
            output.WriteLine(JsonSerializer.Serialize(snapshot));
        }
    }
}
