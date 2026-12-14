using Seamless.Database.Tests.校正と結合方式.展開後の述語;
using Seamless.Execution;
using Seamless.Linq;
namespace Seamless.Database.Tests.校正と結合方式{
    // 手書きの C# の DB。ビューの絞り込みを結合の前に置く形と、ビューを作った後に置く形を、固定の校正値に従って選び分ける(候補 26)。
    // ビュー本体は取り込みの翻訳器が出すのと同じ形(__ChooseExpandedPredicate で2つの同値な式を切り替える)。
    namespace 展開後の述語{
        internal static partial class DatabaseGenerator;
        public sealed partial class Container(DatabaseContainerOptions options):DatabaseContainer(options);
        namespace Tables.dbo{
            public partial struct Sale{
                [Key] public partial int Id{get;init;}
                public partial int DayId{get;init;}
            }
            public partial struct Day{
                [Key] public partial int Id{get;init;}
                public partial int Year{get;init;}
            }
        }
        namespace Views.dbo{
            public readonly record struct Sale2025(int SaleId,int Year);
        }
        public static class 公開ビュー{
            public const string 演算箇所="dbo.Sales2025";
            extension(Container.Readers.dbo.IReader query){
                // 結合前に年で絞る形と、ビューを作った後に年で絞る形は、同じ行を返す。
                public global::Seamless.Collections.ISet<Views.dbo.Sale2025> Sales2025=>Container.__ChooseExpandedPredicate(query.Database,演算箇所)
                    ?query.Sale.Join(query.Day.Where(static day=>day.Year==2025),static sale=>sale.DayId,static day=>day.Id,static (sale,day)=>new Views.dbo.Sale2025(sale.Id,day.Year))
                    :query.Sale.Join(query.Day,static sale=>sale.DayId,static day=>day.Id,static (sale,day)=>new Views.dbo.Sale2025(sale.Id,day.Year)).Where(static row=>row.Year==2025);
            }
        }
        internal static class 固定データ{
            internal static readonly Tables.dbo.Day[] Day=[new(){Id=1,Year=2024},new(){Id=2,Year=2025},new(){Id=3,Year=2025}];
            internal static readonly Tables.dbo.Sale[] Sale=[
                new(){Id=1,DayId=1},new(){Id=2,DayId=2},new(){Id=3,DayId=3},new(){Id=4,DayId=2},new(){Id=5,DayId=9}
            ];
            internal static readonly Views.dbo.Sale2025[] Sales2025=[new(2,2025),new(3,2025),new(4,2025)];
        }
    }
    public sealed class ビュー展開後の述語Test{
        // 判断の記録に出る方式の名前。
        public enum 述語の位置{BeforeJoin,AfterView}
        [Fact]
        public void ビューの絞り込みは手動設定した校正値で結合前とビュー適用後を選び分ける(){
            // 結合前の形を選ぶには、既定の文時刻が datetime の範囲で確定している必要がある(取り込んだ日付の述語の前提)。
            // 製品では SQL のセッションが文時刻を決めたときに立つ印。ここではその口を直接呼ぶ。
            global::Seamless.Database.SqlServer.Functions.SqlTemporal.PublishDefaultDateTime(new DateTime(2026,12,5));
            using var c=new Container(DatabaseContainerOptions.InMemory with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1,
                TemporaryDirectory=TestPath.Directory<ビュー展開後の述語Test>("temp")
            });
            using(var 取引=c.BeginTransaction()){
                foreach(var 行 in 固定データ.Day){取引.dbo.Day.Insert(行);}
                foreach(var 行 in 固定データ.Sale){取引.dbo.Sale.Insert(行);}
                取引.Commit();
            }
            // 結合前のほうが遅い校正値は登録されない(計測と同じ規則)。
            Assert.False(手動設定(c,結合前の時間:100,ビュー適用後の時間:1,"late-faster-1"));
            var (一回目の行,一回目の判断)=述語の判断と行を読む(()=>c.dbo.Sales2025.ToArray());
            Assert.True(手動設定(c,結合前の時間:1,ビュー適用後の時間:100,"early-faster"));
            var (二回目の行,二回目の判断)=述語の判断と行を読む(()=>c.dbo.Sales2025.ToArray());
            // 再び結合前のほうが遅い校正値にすると、同じ条件の登録が消えてビュー適用後に戻る。
            Assert.False(手動設定(c,結合前の時間:100,ビュー適用後の時間:1,"late-faster-2"));
            var (三回目の行,三回目の判断)=述語の判断と行を読む(()=>c.dbo.Sales2025.ToArray());
            確認する(一回目の行,一回目の判断,述語の位置.AfterView,"NoMatchingPredicateCalibration",null);
            確認する(二回目の行,二回目の判断,述語の位置.BeforeJoin,"MeasuredEarlyPredicate","early-faster");
            確認する(三回目の行,三回目の判断,述語の位置.AfterView,"NoMatchingPredicateCalibration",null);
        }
        // 読取条件は固定データのメモリ DB に対する固定値(データの版は 0)。メモリ上限は DB 設定の値をそのまま使う。
        // SDB010 は利用者のコードが DB を外部の処理へ渡すのを止める規則。校正値の登録口は DB を受け取る製品の口なので、ここだけ止める。
        private static bool 手動設定(Container c,double 結合前の時間,double ビュー適用後の時間,string 比較ID){
#pragma warning disable SDB010
            return ExpandedViewPredicateCalibration.固定の校正値を登録する(c,公開ビュー.演算箇所,ストア世代:0,c.ExecutionResources.Budget.MemoryLimitBytes,
                ビュー適用後の時間,結合前の時間,比較ID,DateTimeOffset.UnixEpoch);
#pragma warning restore SDB010
        }
        private static (展開後の述語.Views.dbo.Sale2025[] Rows,OptimizationDecision Decision) 述語の判断と行を読む(Func<展開後の述語.Views.dbo.Sale2025[]> 呼び出し){
            using var 計測=QueryProfiler.Begin();
            var 行一覧=呼び出し();
            var 判断=Assert.Single(計測.Complete().OptimizationDecisions!.Decisions,判断=>判断.Kind=="ExpandedViewPredicate");
            return (行一覧,判断);
        }
        private static void 確認する(展開後の述語.Views.dbo.Sale2025[] 行一覧,OptimizationDecision 判断,述語の位置 期待する位置,string 期待する理由,string? 期待する校正ID){
            // 全列の値・件数・出現回数を、並べ替えた配列どうしで比べる。FLinq はこの本体を書き写すので完全な名前で書く。
            Assert.Equal(global::Seamless.Database.Tests.校正と結合方式.展開後の述語.固定データ.Sales2025,行一覧.OrderBy(行=>行.SaleId));
            Assert.Equal(公開ビュー.演算箇所,判断.Site);
            Assert.Equal(期待する位置,Enum.Parse<述語の位置>(判断.SelectedRoute!));
            Assert.Equal(期待する位置,Enum.Parse<述語の位置>(判断.ActualRoute));
            Assert.Equal(期待する理由,判断.Reason);
            Assert.Equal(期待する校正ID,判断.CalibrationId);
        }
    }
}
