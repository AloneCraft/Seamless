using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Query;
using Seamless.Database.Tests.SQLの経路.整数存在判定;
using Seamless.Execution;
namespace Seamless.Database.Tests.SQLの経路{
    // Gateway の部品(Server.csproj)を使うので、Management.Tests でビルドする。
    // 手書きの C# の DB を SQL の通常の入口(Gateway の InProcessDatabaseAdapter と SqlQueryEngine)につなぎ、
    // 整数列の IN (定数の一覧) を、固定の校正値に従って線形探索とハッシュで選び分ける(候補 11・33e)。試験の入力は SQL 文。
    namespace 整数存在判定{
        internal static partial class DatabaseGenerator;
        public sealed partial class Container(DatabaseContainerOptions options):DatabaseContainer(options);
        namespace Tables.dbo{
            public partial struct Item{
                [Key] public partial int Id{get;init;}
                public partial int Version{get;init;}
            }
        }
        internal static class 固定データ{
            // Version が IN の一覧(1〜256)に入るのは Id 1・2 の2行。
            internal static readonly Tables.dbo.Item[] Item=[new(){Id=1,Version=1},new(){Id=2,Version=2},new(){Id=3,Version=300}];
            internal const int 一覧の件数=256;
            internal static readonly string 照会=$"SELECT Id FROM dbo.Item WHERE Version IN ({string.Join(",",global::System.Linq.Enumerable.Range(1,一覧の件数))})";
        }
    }
    public sealed class 整数存在判定Test{
        private const int メモリ上限=32768;
        [Fact]
        public void 整数のINは手動設定した校正値でハッシュから線形探索へ切り替わる(){
            // 校正値は実行環境(CPU・親和性)に結び付く。環境から読めない場合、製品は校正値を使わない(CalibrationExpired)ので確かめられない。
            Assert.False(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER")),"PROCESSOR_IDENTIFIER が無い環境では校正値を使えない");
            Assert.NotNull(global::Seamless.Database.Query.整数存在判定校正.プロセッサ親和性を読む());
            // 保存方式の条件(ページ・セグメント・メモリの大きさ)も校正値と照合されるので、校正値と同じ値で開く。
            using var c=new Container(DatabaseContainerOptions.InMemory with{
                IndexSize=128,PageSize=4096,SegmentSize=1<<16,MemorySize=1<<16
            });
            using(var 取引=c.BeginTransaction()){
                foreach(var 行 in 固定データ.Item){取引.dbo.Item.Insert(行);}
                取引.Commit();
            }
            var 登録簿=new DatabaseRegistry();
            登録簿.Register("fixture",new InProcessDatabaseAdapter(c));
            var ハッシュ優先=校正値(線形探索の時間:2,ハッシュの時間:1);
            var (一回目の行,一回目の判断)=判断と行を読む(登録簿,ハッシュ優先);
            var 線形優先=校正値(線形探索の時間:0.5,ハッシュの時間:1);
            var (二回目の行,二回目の判断)=判断と行を読む(登録簿,線形優先);
            確認する(一回目の行,一回目の判断,ハッシュ優先,整数存在判定戦略.方式.Hash);
            確認する(二回目の行,二回目の判断,線形優先,整数存在判定戦略.方式.Linear);
        }
        // 固定の校正値。外側の行数・一覧の件数・メモリ上限・並列数は、この試験の実行条件と同じ値にする。
        private static global::Seamless.Database.Query.整数存在判定校正 校正値(double 線形探索の時間,double ハッシュの時間)=>new(
            $"manual-linear-{線形探索の時間}-hash-{ハッシュの時間}",typeof(SqlQueryEngine).Module.ModuleVersionId,Environment.Version.ToString(),
            Environment.OSVersion.VersionString,Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),global::Seamless.Database.Query.整数存在判定校正.プロセッサ親和性を読む(),
            OuterRows:固定データ.Item.Length,InnerRows:固定データ.一覧の件数,MemoryLimitBytes:メモリ上限,MaximumQueryWorkers:1,
            LinearMilliseconds:線形探索の時間,HashMilliseconds:ハッシュの時間){PageBytes=4096,SegmentBytes=1<<16,StoreMemoryBytes=1<<16};
        // 校正値は製品の保存形式で SQL エンジンに渡す(既存の登録の仕組み)。独立した QueryProfiler で判断を取り出す。
        private static (int[] Ids,OptimizationDecision Decision) 判断と行を読む(DatabaseRegistry 登録簿,global::Seamless.Database.Query.整数存在判定校正 校正){
            using var 保存形式=new MemoryStream();
            校正.校正値を書き出す(保存形式);
            保存形式.Position=0;
            var 計画=new SqlQueryEngine(登録簿,保存形式,校正.ComparisonId).Prepare(固定データ.照会,"fixture");
            using var 計測=QueryProfiler.Begin();
            var 行一覧=計画.Execute(options:new ExecutionOptions{ParentBudget=new ResourceBudget(メモリ上限,0),MaximumQueryWorkers=1}).Rows
                .Select(行=>Assert.IsType<int>(行[0])).ToArray();
            var 判断=Assert.Single(計測.Complete().OptimizationDecisions!.Decisions,判断=>判断.Kind=="IntegerMembership");
            return (行一覧,判断);
        }
        private static void 確認する(int[] 行一覧,OptimizationDecision 判断,global::Seamless.Database.Query.整数存在判定校正 校正,整数存在判定戦略.方式 期待する方式){
            Assert.Equal([1,2],行一覧.Order());
            Assert.Equal(期待する方式,Enum.Parse<整数存在判定戦略.方式>(判断.SelectedRoute!));
            Assert.Equal(期待する方式,Enum.Parse<整数存在判定戦略.方式>(判断.ActualRoute));
            Assert.Equal("MeasuredFixedMedian",判断.Reason);
            Assert.Equal(校正.ComparisonId,判断.CalibrationId);
        }
    }
}
