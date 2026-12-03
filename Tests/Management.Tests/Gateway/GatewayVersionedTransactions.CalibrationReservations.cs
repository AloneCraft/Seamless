using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Management.Server;
using Seamless.Transactions;

namespace Seamless.Database.Gateway.Tests;

public sealed partial class GatewayVersionedTransactions{
    [Theory,Trait("Category","Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CalibrationReservationFollowsOnlyTheCommittedPublication(bool versioned){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var root=Path.Combine(data,"calibration-publication-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        var options=Options();
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=TransactionConcurrencyMode.Exclusive};}
        PublishedCalibrationReservation updated;
        using(var host=await GatewayDatabaseHost.OpenAsync(root,compiler,options,[Definition("a")])){
            var initial=Assert.Single(host.Transactions.ReadPublishedCalibrationReservations());
            var engine=new SqlExecutionEngine(host.Databases);
            using var session=new SessionContext(83,"a");
            Execute(engine,session,"INSERT dbo.Items VALUES(1,30)");
            Assert.Equal(initial,Assert.Single(host.Transactions.ReadPublishedCalibrationReservations()));
            const string create="CREATE VIEW dbo.CalibrationView AS SELECT N FROM dbo.Items";
            Execute(engine,session,"BEGIN TRANSACTION");
            Execute(engine,session,create);
            Assert.Equal(initial,Assert.Single(host.Transactions.ReadPublishedCalibrationReservations()));
            Execute(engine,session,"ROLLBACK TRANSACTION");
            Assert.Equal(initial,Assert.Single(host.Transactions.ReadPublishedCalibrationReservations()));
            Execute(engine,session,create);
            Assert.Equal(30,Assert.Single(engine.Execute("SELECT N FROM dbo.CalibrationView",session).Rows)[0]);
            updated=Assert.Single(host.Transactions.ReadPublishedCalibrationReservations());
            var publication=Assert.Single(host.Transactions.PublishedCatalog());
            Assert.Equal(new PublishedCalibrationReservation(1,GatewayManagementCatalog.Id(publication),publication.Epoch,publication.Hash),updated);
            Assert.Equal(initial.DefinitionId,updated.DefinitionId);
            Assert.True(updated.Version>initial.Version);
            Assert.NotEqual(initial.ArtifactHash,updated.ArtifactHash);
            host.Transactions.Checkpoint();
        }
        using(var recovered=await GatewayDatabaseHost.OpenAsync(root,compiler,options)){
            Assert.Equal(updated,Assert.Single(recovered.Transactions.ReadPublishedCalibrationReservations()));
        }
    }
}
