using Seamless.Database.Tests.校正と結合方式.左外部結合;
using Seamless.Execution;
using Seamless.Linq;
namespace Seamless.Database.Tests.校正と結合方式{
    // 手書きの C# の DB。右の単一整数主キーと等値で結ぶ左外部結合が、固定の校正値に従ってハッシュ結合と主キー探索を選び分ける。
    // SQL Server の左外部結合の3ビューでは、この経路の発動を観測できていない。
    namespace 左外部結合{
        internal static partial class DatabaseGenerator;
        public sealed partial class Container(DatabaseContainerOptions options):DatabaseContainer(options);
        namespace Tables.dbo{
            // 結合の外側。顧客は無いこともある。
            public partial struct Order{
                [Key] public partial int Id{get;init;}
                public partial int? CustomerId{get;init;}
            }
            // 結合の内側。主キーで探せる。
            public partial struct Customer{
                [Key] public partial int Id{get;init;}
                public partial int Rank{get;init;}
            }
        }
        namespace Views.dbo{
            public readonly record struct OrderCustomer(int OrderId,int? Rank);
        }
        public static class 公開ビュー{
            // LeftJoinPairsWithPrimaryKey は演算箇所を文字列で受け取る API なので、ビューの中で名前を付ける(校正の登録もこの名前に対して行う)。
            public const string 演算箇所="LeftJoin:注文と顧客";
            extension(Container.Readers.dbo.IReader query){
                public global::Seamless.Collections.ISet<Views.dbo.OrderCustomer> OrderCustomers=>Set.LeftJoinPairsWithPrimaryKey(
                    query.Order,
                    query.Customer,
                    static order=>order.CustomerId,
                    static customer=>(int?)customer.Id,
                    static key=>new Keys.dbo.Customer(key),
                    演算箇所
                ).Select(static pair=>new Views.dbo.OrderCustomer(pair.Item1.Id,pair.Item2?.Rank));
            }
        }
        internal static class 固定データ{
            internal static readonly Tables.dbo.Customer[] Customer=[new(){Id=10,Rank=1},new(){Id=20,Rank=2}];
            // 注文3は顧客が無く、注文4は存在しない顧客を参照する。どちらも右は NULL になる。
            internal static readonly Tables.dbo.Order[] Order=[
                new(){Id=1,CustomerId=10},new(){Id=2,CustomerId=10},new(){Id=3,CustomerId=null},new(){Id=4,CustomerId=30},new(){Id=5,CustomerId=20}
            ];
            internal static readonly Views.dbo.OrderCustomer[] OrderCustomers=[new(1,1),new(2,1),new(3,null),new(4,null),new(5,2)];
        }
    }
    public sealed class 左外部結合の主キー探索Test{
        [Fact]
        public void 左外部結合は手動設定した校正値でハッシュ結合から主キー探索へ切り替わる(){
            using var c=new Container(DatabaseContainerOptions.InMemory with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1,
                TemporaryDirectory=TestPath.Directory<左外部結合の主キー探索Test>("temp")
            });
            using(var 取引=c.BeginTransaction()){
                foreach(var 行 in 固定データ.Customer){取引.dbo.Customer.Insert(行);}
                foreach(var 行 in 固定データ.Order){取引.dbo.Order.Insert(行);}
                取引.Commit();
            }
            var ハッシュ優先=手動設定(c,ハッシュ費用:1,主キー探索費用:100);
            var (一回目の行,一回目の判断)=結合の判断と行を読む(()=>c.dbo.OrderCustomers.ToArray());
            var 主キー優先=手動設定(c,ハッシュ費用:100,主キー探索費用:1);
            var (二回目の行,二回目の判断)=結合の判断と行を読む(()=>c.dbo.OrderCustomers.ToArray());
            確認する(一回目の行,一回目の判断,ハッシュ優先,ImportedJoinComparisonMode.Hash,"HashCalibrated");
            確認する(二回目の行,二回目の判断,主キー優先,ImportedJoinComparisonMode.PrimaryKey,"PrimaryKeyCalibrated");
        }
        private static 取り込み結合費用校正 手動設定(Container c,double ハッシュ費用,double 主キー探索費用)=>
            結合の試験用統計.演算箇所に登録する(c,公開ビュー.演算箇所,固定データ.Order.Length,固定データ.Customer.Length,ハッシュ費用,主キー探索費用);
        private static (左外部結合.Views.dbo.OrderCustomer[] Rows,OptimizationDecision Decision) 結合の判断と行を読む(Func<左外部結合.Views.dbo.OrderCustomer[]> 呼び出し){
            using var 計測=QueryProfiler.Begin();
            var 行一覧=呼び出し();
            var 判断=Assert.Single(計測.Complete().OptimizationDecisions!.Decisions,判断=>判断.Kind=="JoinLookup");
            return (行一覧,判断);
        }
        private static void 確認する(左外部結合.Views.dbo.OrderCustomer[] 行一覧,OptimizationDecision 判断,取り込み結合費用校正 登録,ImportedJoinComparisonMode 期待する方式,string 期待する理由){
            // 全列の値・件数・出現回数を、並べ替えた配列どうしで比べる。FLinq はこの本体を書き写すので完全な名前で書く。
            Assert.Equal(global::Seamless.Database.Tests.校正と結合方式.左外部結合.固定データ.OrderCustomers,行一覧.OrderBy(行=>行.OrderId));
            Assert.Equal(公開ビュー.演算箇所,判断.Site);
            Assert.Equal(期待する方式,Enum.Parse<ImportedJoinComparisonMode>(判断.SelectedRoute!));
            Assert.Equal(期待する方式,Enum.Parse<ImportedJoinComparisonMode>(判断.ActualRoute));
            Assert.Equal(期待する理由,判断.Reason);
            Assert.Equal(登録.ComparisonId,判断.CalibrationId);
        }
    }
}
