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
        var データ=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var キャッシュ=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var ルート=Path.Combine(データ,"calibration-publication-"+Guid.NewGuid().ToString("N"));
        var コンパイラ=GeneratedAssemblyBuilderTests.Compiler(データ,キャッシュ);
        var 構成=Options();
        if(!versioned){構成=構成 with{TransactionHistory=null,TransactionConcurrency=TransactionConcurrencyMode.Exclusive};}
        公開校正予約 更新後の校正予約;
        using(var ホスト=await GatewayDatabaseHost.OpenAsync(ルート,コンパイラ,構成,[Definition("a")])){
            var 初回の校正予約=Assert.Single(ホスト.Transactions.公開校正の予約一覧を読む());
            var エンジン=new SqlExecutionEngine(ホスト.Databases);
            using var セッション=new SessionContext(83,"a");
            Execute(エンジン,セッション,"INSERT dbo.Items VALUES(1,30)");
            Assert.Equal(初回の校正予約,Assert.Single(ホスト.Transactions.公開校正の予約一覧を読む()));
            const string 作成内容="CREATE VIEW dbo.CalibrationView AS SELECT N FROM dbo.Items";
            Execute(エンジン,セッション,"BEGIN TRANSACTION");
            Execute(エンジン,セッション,作成内容);
            Assert.Equal(初回の校正予約,Assert.Single(ホスト.Transactions.公開校正の予約一覧を読む()));
            Execute(エンジン,セッション,"ROLLBACK TRANSACTION");
            Assert.Equal(初回の校正予約,Assert.Single(ホスト.Transactions.公開校正の予約一覧を読む()));
            Execute(エンジン,セッション,作成内容);
            Assert.Equal(30,Assert.Single(エンジン.Execute("SELECT N FROM dbo.CalibrationView",セッション).Rows)[0]);
            更新後の校正予約=Assert.Single(ホスト.Transactions.公開校正の予約一覧を読む());
            var 公開情報=Assert.Single(ホスト.Transactions.PublishedCatalog());
            Assert.Equal(new 公開校正予約(1,GatewayManagementCatalog.Id(公開情報),公開情報.Epoch,公開情報.Hash),更新後の校正予約);
            Assert.Equal(初回の校正予約.DefinitionId,更新後の校正予約.DefinitionId);
            Assert.True(更新後の校正予約.Version>初回の校正予約.Version);
            Assert.NotEqual(初回の校正予約.ArtifactHash,更新後の校正予約.ArtifactHash);
            ホスト.Transactions.Checkpoint();
        }
        using(var 復旧後の状態=await GatewayDatabaseHost.OpenAsync(ルート,コンパイラ,構成)){
            Assert.Equal(更新後の校正予約,Assert.Single(復旧後の状態.Transactions.公開校正の予約一覧を読む()));
        }
    }
}
