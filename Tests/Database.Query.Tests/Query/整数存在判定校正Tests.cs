using System.Text;
using System.Text.Json;
using Seamless.Database;
using Seamless.Database.Query;
using Seamless.Execution;

using 検証対象=global::Seamless.Database.Query.整数存在判定校正;

namespace Database.Verification.Tests.Calibration.校正試験;

public sealed class 整数存在判定校正{
    [Fact]
    public void LegacyJsonLoadsWithoutOptionalStoreFieldsAndWritesTheSameContract(){
        const string 試験データ="""
            {"schemaVersion":1,"candidateId":"11","strategy":"IntegerMembership",
            "codeVersion":{"databaseModuleVersionId":"d60be7ad-e226-48cf-ac14-8915c2ce74c6"},
            "environment":{"runtime":"10.0.0","osVersion":"Windows","processorIdentifier":"CPU","affinity":"0x3"},
            "profiles":[{"comparisonId":"fixed","evidence":"DirectMeasurement","method":"MedianFixedElapsed","unit":"ms/operation",
            "conditions":{"outerRows":8,"innerRows":2,"keyType":"Int32","comparer":"SQL integer equality","inputKind":"SqlWhereLiteralList",
            "memoryLimitBytes":32768,"maximumQueryWorkers":1},"fixedMedians":{"Linear":1.25,"Hash":1}}]}
            """;
        using var ストリーム=new MemoryStream(Encoding.UTF8.GetBytes(試験データ));
        var 校正値=検証対象.保存済みの校正を読む(ストリーム,"fixed");
        Assert.Null(校正値.PageBytes);
        Assert.Equal(3,校正値.ProcessorAffinity);
        Assert.Equal(1.25,校正値.LinearMilliseconds);
        using var 出力=new MemoryStream();
        校正値.校正値を書き出す(出力);
        出力.Position=0;
        Assert.Equal(校正値,検証対象.保存済みの校正を読む(出力,"fixed"));
        出力.Position=0;
        using var JSON本文=JsonDocument.Parse(出力);
        var 本体=JSON本文.RootElement.GetProperty("profiles")[0];
        Assert.Equal(new[]{"Linear","Hash"},本体.GetProperty("fixedMedians").EnumerateObject().Select(プロパティ=>プロパティ.Name));
        Assert.Equal(JsonValueKind.Null,本体.GetProperty("conditions").GetProperty("pageBytes").ValueKind);
        Assert.Equal("0x3",JSON本文.RootElement.GetProperty("environment").GetProperty("affinity").GetString());
    }

    [CalibrationHostFact]
    public void FixedCostsHonorTieDelayAndEligibility(){
        var プロセッサ識別子=Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
        Assert.False(string.IsNullOrWhiteSpace(プロセッサ識別子));
        using var 読取スコープ=new ExecutionScope(new(){MemoryLimitBytes=32768,MaximumQueryWorkers=1});
        var 校正値=new 検証対象("fixed",typeof(SqlQueryEngine).Module.ModuleVersionId,Environment.Version.ToString(),
            Environment.OSVersion.VersionString,プロセッサ識別子,検証対象.プロセッサ親和性を読む(),8,2,32768,1,1.25,1);
        Check(校正値 with{LinearMilliseconds=1},8,0,整数存在判定戦略.方式.Linear,"MeasuredFixedMedian");
        Check(校正値,8,25,整数存在判定戦略.方式.Linear,"WithinLowMemoryDelayTolerance");
        Check(校正値,8,24.99,整数存在判定戦略.方式.Hash,"MeasuredFixedMedian");
        Check(校正値,null,25,整数存在判定戦略.方式.SqlPredicate,"UnknownOuterRows");
        Check(校正値,7,25,整数存在判定戦略.方式.SqlPredicate,"CalibrationMismatch");
        Check(校正値 with{DatabaseModuleVersionId=Guid.Empty},8,25,整数存在判定戦略.方式.SqlPredicate,"CalibrationExpired");

        void Check(検証対象 値,long? 行一覧,double 許容遅延率,整数存在判定戦略.方式 期待結果,string 理由){
            Assert.Equal(期待結果,値.方式を選択する(行一覧,2,読取スコープ,new DB校正設定(1,許容遅延率),out var 実際の理由,out _));
            Assert.Equal(理由,実際の理由);
        }
    }
}
