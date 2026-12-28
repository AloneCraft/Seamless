using System.Text;
using System.Text.Json;
using Seamless.Database;
using Seamless.Database.Query;
using Seamless.Execution;

using 検証対象=global::Seamless.Database.Query.整数グループ集計校正;

namespace Database.Verification.Tests.Calibration.校正試験;

public sealed class 整数グループ集計校正{
    private const long Memory=32768;
    private const string Sql="SELECT Id, COUNT_BIG(*) AS Occurrences FROM dbo.Input WHERE Id BETWEEN 1 AND 3 GROUP BY Id ORDER BY Id";
    private static readonly 整数グループ集計ストア条件 Store=new("Storage",1024,4096,65536,65536);

    [Fact]
    public void ExistingTrialJsonPreservesItsFieldsAndRejectsDeploymentProfiles(){
        const string 試験データ="""
            {"SchemaVersion":1,"CandidateId":"29a","Strategy":"SqlIntegerGroupBy","CalibrationId":"fixed",
            "DatabaseModuleVersionId":"d60be7ad-e226-48cf-ac14-8915c2ce74c6","Runtime":"10.0.0",
            "OperatingSystemVersion":"Windows","ProcessorIdentifier":"CPU","ProcessorAffinity":1,
            "Store":{"Mode":"Storage","IndexBytes":1024,"PageBytes":4096,"SegmentBytes":65536,"BufferBytes":65536},
            "SnapshotInputRows":5,"DomainSize":3,"GroupsUpperBound":3,"MemoryLimitBytes":32768,
            "MaximumQueryWorkers":1,"PeakQueryReservationBytes":16384,"MaximumMeasuredDelayPercent":25,
            "ComparisonIds":["a","b","c","d"],"DeploymentReady":false}
            """;
        using var 入力=new MemoryStream(Encoding.UTF8.GetBytes(試験データ));
        using var 元の入力=JsonDocument.Parse(試験データ);
        var 校正値=検証対象.保存済みの校正を読む(入力);
        Assert.Equal("fixed",校正値.CalibrationId);
        Assert.Equal(Store,校正値.Store);
        Assert.True(JsonElement.DeepEquals(元の入力.RootElement,JsonSerializer.SerializeToElement(校正値)));
        using var 無効な入力=new MemoryStream(Encoding.UTF8.GetBytes(試験データ.Replace("\"DeploymentReady\":false","\"DeploymentReady\":true")));
        Assert.Throws<InvalidDataException>(()=>検証対象.保存済みの校正を読む(無効な入力));
    }

    [CalibrationHostFact]
    public void PreparedSqlUsesOnlyMatchingTrialValuesAndReportsTheActualAggregation(){
        var プロセッサ識別子=Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
        Assert.False(string.IsNullOrWhiteSpace(プロセッサ識別子));
        var 校正値=new 検証対象(1,"29a","SqlIntegerGroupBy","fixed",typeof(SqlQueryEngine).Module.ModuleVersionId,
            Environment.Version.ToString(),Environment.OSVersion.VersionString,プロセッサ識別子!,global::Seamless.Database.Query.整数存在判定校正.プロセッサ親和性を読む()!.Value,
            Store,5,3,3,Memory,1,16384,25,["a","b","c","d"],false);
        var 予算=new ResourceBudget(Memory,0);
        Check(null,"GroupStates","GroupStates","MissingCalibration");
        Check(校正値,"DirectHash","DirectHash","GroupByCalibrationMatched");
        Check(校正値 with{MaximumMeasuredDelayPercent=25.01},"GroupStates","GroupStates","ExceedsDelayTolerance");
        Check(校正値 with{MaximumMeasuredDelayPercent=24.99},"DirectHash","DirectHash","GroupByCalibrationMatched");
        Check(校正値 with{DatabaseModuleVersionId=Guid.Empty},"GroupStates","GroupStates","CalibrationExpired");
        Check(校正値 with{Store=Store with{BufferBytes=4096}},"GroupStates","GroupStates","StoreShapeMismatch");
        Check(校正値 with{SnapshotInputRows=4},"GroupStates","GroupStates","InputShapeMismatch");
        using(予算.ReserveMemory(Memory-8192)){
            Check(校正値,"DirectHash","GroupStates","ReservationRejectedBeforeInput");
            Assert.Equal(Memory-8192,予算.MemoryBytes);
        }
        Assert.Equal(0,予算.MemoryBytes);

        void Check(検証対象? 計測校正,string 選んだ方式,string 実際の結果,string 理由){
            var エンジン=new SqlQueryEngine(new Catalog()){DiagnoseGroupBy=true,整数グループ集計の校正=計測校正};
            using var 実行プロファイラー=QueryProfiler.Begin();
            var 行一覧=エンジン.Prepare(Sql,"fixture").Execute(options:new(){ParentBudget=予算,MaximumQueryWorkers=1}).Rows.ToArray();
            Assert.Collection(行一覧,行=>Assert.Equal(new object?[]{1,2L},行),
                行=>Assert.Equal(new object?[]{2,2L},行),行=>Assert.Equal(new object?[]{3,1L},行));
            var 判断=Assert.Single(実行プロファイラー.Complete().OptimizationDecisions!.Decisions,項目=>項目.Kind=="SqlGroupBy");
            Assert.Equal(選んだ方式,判断.SelectedRoute);
            Assert.Equal(実際の結果,判断.ActualRoute);
            Assert.Equal(理由,判断.Reason);
            Assert.Equal(計測校正?.CalibrationId,判断.CalibrationId);
        }
    }


    private sealed class Catalog:ISqlCatalog{
        public long Generation=>1;
        public SqlTable? FindTable(SqlObjectName name)=>name.Name=="Input"
            ?new(name,[new("Id",SqlType.Int,false,name)],_=>new object?[][]{[2],[1],[2],[3],[1]}){
                ReadKnownRowCount=static ()=>5,グループ集計のストア条件=Store,DB校正設定を読む=static ()=>new DB校正設定(1,25)
            }:null;
    }
}
