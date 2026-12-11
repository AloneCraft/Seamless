using System.Collections;
using System.Runtime.Loader;
using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.Transfer;
using Seamless.Execution;
using Seamless.Database.SqlTranslation;

using 検証対象=global::Seamless.Database.ExpandedViewPredicateCalibration;

namespace Database.Verification.Tests.校正試験;

[Collection(nameof(EarlyIntegerJoinPredicate))]
public sealed class ExpandedViewPredicateCalibration{
    private const string ExpandedSwitch="Seamless.SqlTranslation.CompareExpandedViewPredicate";

    [Fact]
    [global::Seamless.FLinq.LinqIntercept(false)]
    public void ExpandedPredicateCalibrationUsesTheNormalImportedQuery(){
        var 識別子=new ColumnCatalog(1,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var 値=new ColumnCatalog(2,"Value",new(DatabaseTypeKind.Int32,true,SqlTypeName:"int"),false);
        var 年齢列=new ColumnCatalog(3,"Age",new(DatabaseTypeKind.Int32,true,MaximumLength:4,SqlTypeName:"int"),false);
        var カタログ=new DatabaseCatalog("ExpandedPredicateCalibrationFixture",[new SchemaCatalog("dbo",[
            new TableCatalog("OuterRows",[識別子,値],new("PK_OuterRows",[new("Id",false)])),
            new TableCatalog("RightRows",[識別子,値],new("PK_RightRows",[new("Id",false)]))
        ],[
            new ViewCatalog("JoinedRows",[識別子,値,年齢列],null,"""
                CREATE VIEW dbo.JoinedRows AS SELECT l.Id,r.Value,DATEDIFF(year,GETDATE(),GETDATE())-1 AS Age
                FROM dbo.OuterRows l JOIN dbo.RightRows r ON l.Value=r.Id
                """),
            new ViewCatalog("Consumer",[識別子],null,"""
                CREATE VIEW dbo.Consumer AS SELECT Id FROM dbo.JoinedRows WHERE Value=0
                """)
        ])],DefaultCollation:"Latin1_General_100_BIN2");
        AppContext.TryGetSwitch(ExpandedSwitch,out var 元の入力);
        var 読み込みコンテキスト=new AssemblyLoadContext(nameof(ExpandedPredicateCalibrationUsesTheNormalImportedQuery),true);
        try{
            AppContext.SetSwitch(ExpandedSwitch,false);
            var 生成結果=CSharpDatabaseGenerator.Generate(カタログ,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
            Assert.Contains(生成結果.Files,ファイル=>ファイル.Content.Contains(".__ChooseExpandedPredicate(q.Database,",StringComparison.Ordinal));
            var 入力元=生成結果.Files.Select(ファイル=>new NativeSourceFile(ファイル.RelativePath,ファイル.Content));
            var スナップショット=NativeCompilationSnapshot.Create("predicate-calibration",入力元);
            var コンパイラー=new NativeDatabaseCompiler();
            var SQL解析=コンパイラー.Analyze(スナップショット,生成結果.TypeFullName);
            Assert.DoesNotContain(SQL解析.Diagnostics,診断=>診断.ObjectName=="dbo.Consumer"||診断.ObjectName=="Consumer");
            Assert.Contains(SQL解析.Database.Queries,クエリ=>クエリ.Schema=="dbo"&&クエリ.Name=="Consumer");
            var 公開成果物=コンパイラー.Emit(スナップショット);
            Assert.True(!公開成果物.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,公開成果物.Diagnostics));
            using var アセンブリイメージ=new MemoryStream(公開成果物.AssemblyBytes.ToArray());
            var アセンブリ=読み込みコンテキスト.LoadFromStream(アセンブリイメージ);
            var 型=アセンブリ.GetType(生成結果.TypeFullName,true)!;
            using var データベース=OpenDatabase();
            var クエリ=Assert.Single(データベース.Queries,項目=>項目.Name=="dbo.Consumer");
            VerifyRoute("AfterView","NoMatchingPredicateCalibration");
            CheckCalibration((結合前に評価するか,_,_)=>結合前に評価するか?1:2,true);
            CheckCalibration((結合前に評価するか,ブロック,_)=>結合前に評価するか?(ブロック==0?0.5:2):2,false);
            CheckCalibration((_,_,_)=>2,false);
            CheckCalibration((結合前に評価するか,_,_)=>結合前に評価するか?1:2,true);
            using(var 新しいDB=OpenDatabase()){
                VerifyRoute("AfterView","NoMatchingPredicateCalibration",観測したデータベース2:新しいDB);
            }
            CheckCalibration((結合前に評価するか,_,_)=>結合前に評価するか?3:2,false);

            DatabaseContainer OpenDatabase(){
                var 観測したデータベース=(DatabaseContainer)Activator.CreateInstance(型,[DatabaseContainerOptions.InMemory with{
                    RecordSerialization=DatabaseRecordSerialization.CanonicalV1
                }])!;
                try{
                    GeneratedDatabaseLoader.Load(観測したデータベース,生成結果.Tables,new EarlyIntegerJoinPredicate.LeftJoinSeed());
                    return 観測したデータベース;
                }catch{
                    観測したデータベース.Dispose();
                    throw;
                }
            }

            void CheckCalibration(Func<bool,int,int,double> 固定の計測値,bool 公開済みの値){
                var 校正結果=検証対象.Calibrate(クエリ,データベース,行=>
                    global::System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(行,行!.GetType()),固定の計測値);
                Assert.Equal(2,校正結果.Rows);
                Assert.Equal(18,校正結果.Trials.Count(分岐=>分岐.BeforeJoin));
                Assert.Equal(18,校正結果.Trials.Count(分岐=>!分岐.BeforeJoin));
                Assert.Equal(公開済みの値,校正結果.Published);
                VerifyRoute(公開済みの値?"BeforeJoin":"AfterView",
                    公開済みの値?"MeasuredEarlyPredicate":"NoMatchingPredicateCalibration",
                    公開済みの値?校正結果.Trials[0].ExecutionId.ToString("D"):null);
            }

            void VerifyRoute(string 期待結果,string 理由,string? 比較ID=null,DatabaseContainer? 観測したデータベース2=null){
                観測したデータベース2??=データベース;
                using var 実行診断=QueryProfiler.Begin();
                using var 応答=Assert.Single(観測したデータベース2.Queries,項目=>項目.Name=="dbo.Consumer").Execute(観測したデータベース2);
                var 行一覧=SqlProjection.ReadSqlRows(Assert.IsAssignableFrom<IEnumerable>(応答.Value)).Cast<object>()
                    .Select(行=>(int)行.GetType().GetProperty("Id")!.GetValue(行)!).Order().ToArray();
                Assert.Equal(new[]{1,2},行一覧);
                var 判断=Assert.Single(実行診断.Complete().OptimizationDecisions!.Decisions,
                    項目=>項目.Kind=="ExpandedViewPredicate"&&項目.Site=="dbo.Consumer");
                Assert.Equal(期待結果,判断.SelectedRoute);
                Assert.Equal(期待結果,判断.ActualRoute);
                Assert.Equal(理由,判断.Reason);
                Assert.Equal(比較ID,判断.CalibrationId);
            }
        }finally{
            AppContext.SetSwitch(ExpandedSwitch,元の入力);
            読み込みコンテキスト.Unload();
        }
    }
}
