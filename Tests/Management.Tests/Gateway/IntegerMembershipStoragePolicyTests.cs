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
        var データ=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")
            ??throw new InvalidOperationException("Missing isolated data root.");
        var キャッシュ=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")
            ??throw new InvalidOperationException("Missing isolated cache root.");
        var ルート=Path.Combine(データ,"membership-policy-"+Guid.NewGuid().ToString("N"));
        var コンパイラ=GeneratedAssemblyBuilderTests.Compiler(データ,キャッシュ);
        var 構成=new DatabaseContainerOptions{IndexSize=128,PageSize=4096,SegmentSize=65536,MemorySize=65536};
        const string データベース="membershipOwner";
        var 整数列=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var 表=new TableCatalog("Items",[new(0,"Id",整数列,false),new(1,"Value",整数列,false)],
            new("PK_Items",[new("Id",false)]));
        var カタログ=new DatabaseCatalog(データベース,[new SchemaCatalog("dbo",[表])],"Japanese_CI_AS");
        int DB識別子;
        using(var ホスト=await GatewayDatabaseHost.OpenAsync(ルート,コンパイラ,構成,[カタログ])){
            var 公開済みの値=Assert.Single(ホスト.Transactions.PublishedCatalog());
            DB識別子=公開済みの値.Id;
            Assert.Equal(DatabaseStorageMode.Storage,公開済みの値.Adapter.Database.Options.StorageMode);
            using var セッション=new SessionContext(1,データベース);
            var ゲートウェイ=new SqlExecutionEngine(ホスト.Databases);
            _=ゲートウェイ.Execute("INSERT INTO dbo.Items(Id, Value) VALUES (1, 1), (2, 4)",セッション).Rows.ToArray();
            var 計画=Prepare(ホスト.Databases);
            ホスト.Transactions.校正設定を保存する(DB識別子,new("db:"+DB識別子,0,0),CancellationToken.None);
            Verify(計画,1,0);
            ホスト.Transactions.校正設定を保存する(DB識別子,new("db:"+DB識別子,1,2.5),CancellationToken.None);
            Verify(計画,2,2.5);
        }
        using var 復旧後の状態=await GatewayDatabaseHost.OpenAsync(ルート,コンパイラ,構成);
        Assert.Equal(DB識別子,Assert.Single(復旧後の状態.Transactions.PublishedCatalog()).Id);
        Verify(Prepare(復旧後の状態.Databases),2,2.5);

        SqlQueryPlan Prepare(DatabaseRegistry 登録簿){
            using var 校正データ=new MemoryStream();
            var 校正=new 整数存在判定校正("memory-fixture",typeof(SqlQueryEngine).Module.ModuleVersionId,
                Environment.Version.ToString(),Environment.OSVersion.VersionString,Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),
                整数存在判定校正.プロセッサ親和性を読む(),2,2,1<<20,1,1.025,1){
                PageBytes=構成.PageSize,SegmentBytes=構成.SegmentSize,StoreMemoryBytes=構成.MemorySize
            };
            校正.校正値を書き出す(校正データ);
            校正データ.Position=0;
            return new SqlQueryEngine(登録簿,校正データ,校正.ComparisonId).Prepare(
                "SELECT Id, Value FROM dbo.Items WHERE Value IN (1,2)",データベース);
        }

        void Verify(SqlQueryPlan 観測した計画,long 更新版,double 遅延率){
            using var 実行プロファイラー=QueryProfiler.Begin();
            var 読取スコープ=new ExecutionOptions{ParentBudget=new ResourceBudget(1<<20,0),MaximumQueryWorkers=1};
            Assert.Equal(new object?[]{1,1},Assert.Single(観測した計画.Execute(options:読取スコープ).Rows));
            var スナップショット=Assert.IsType<OptimizationDecisionSnapshot>(実行プロファイラー.Complete().OptimizationDecisions);
            var 判断=Assert.Single(スナップショット.Decisions,項目=>項目.Kind=="IntegerMembership");
            Assert.Equal("SqlPredicate",判断.ActualRoute);
            Assert.Equal("StoreShapeMismatch",判断.Reason);
            Assert.Equal(更新版,判断.CalibrationPolicyRevision);
            Assert.Contains(new OptimizationDecisionValue("MaximumLowMemoryDelayPercent",遅延率,"%","Configured"),判断.Calibration!);
            Assert.DoesNotContain(判断.Calibration!,値=>値.Name=="LinearRelativeToHashPercent");
            Assert.Contains(new OptimizationDecisionCandidate("Hash","Excluded","StoreShapeMismatch"),判断.Candidates);
            output.WriteLine(JsonSerializer.Serialize(スナップショット));
        }
    }
}
