using Seamless.Database.SqlServer.Functions;
using Seamless.Database.Tests.校正と結合方式.複合キー;
using Seamless.Execution;
using Seamless.Linq;
namespace Seamless.Database.Tests.校正と結合方式{
    // 手書きの C# の DB。2列の主キーを持つ表との結合で、固定の校正値に従って
    // 固定ハッシュ・型付き主キー探索・予約付きハッシュを選び分ける(候補 16d・20・32j)。SQL Server のビューでは発動を観測できていない。
    namespace 複合キー{
        internal static partial class DatabaseGenerator;
        public sealed partial class Container(DatabaseContainerOptions options):DatabaseContainer(options);
        namespace Tables.dbo{
            // 結合の外側。照合キーは NULL を許す。
            public partial struct LeftRow{
                [Key] public partial int Id{get;init;}
                public partial int? MatchA{get;init;}
                public partial long? MatchB{get;init;}
            }
            // 結合の内側。主キーは (A,B) の2列。
            public partial struct RightRow{
                [Key] public partial int A{get;init;}
                [Key] public partial long B{get;init;}
                public partial int Payload{get;init;}
            }
        }
        namespace Views.dbo{
            public readonly record struct Match(int Id,int Payload);
        }
        public static class 公開ビュー{
            extension(Container.Readers.dbo.IReader query){
                // 複合キーは SqlJoinKey.Of で表す(SQL の複数列の等値結合と同じ意味。NULL を含むキーは一致しない)。
                public global::Seamless.Collections.ISet<Views.dbo.Match> Matches=>query.LeftRow.Join(
                    query.RightRow,
                    left=>SqlJoinKey.Of(left.MatchA,left.MatchB),
                    right=>SqlJoinKey.Of(right.A,right.B),
                    (left,right)=>new Views.dbo.Match(left.Id,right.Payload)
                );
            }
        }
        internal static class 固定データ{
            internal static readonly Tables.dbo.RightRow[] RightRow=[
                new(){A=1,B=10,Payload=100},new(){A=1,B=20,Payload=200},new(){A=2,B=10,Payload=300}
            ];
            // 明細4は明細1と同じキー(出現回数を確かめる)。5・6は NULL を含み、7は一致する右の行が無い。
            internal static readonly Tables.dbo.LeftRow[] LeftRow=[
                new(){Id=1,MatchA=1,MatchB=10},new(){Id=2,MatchA=1,MatchB=20},new(){Id=3,MatchA=2,MatchB=10},new(){Id=4,MatchA=1,MatchB=10},
                new(){Id=5,MatchA=null,MatchB=10},new(){Id=6,MatchA=2,MatchB=null},new(){Id=7,MatchA=3,MatchB=10}
            ];
            internal static readonly Views.dbo.Match[] Matches=[new(1,100),new(2,200),new(3,300),new(4,100)];
        }
    }
    public sealed class 予約付きハッシュTest{
        // 判断の記録に出る方式の名前。
        public enum 結合方式{Hash,PrimaryKeyTyped,ReservedHashTyped}
        [Fact]
        public void 複合キーの結合は手動設定した校正値で固定ハッシュと型付き主キー探索と予約付きハッシュを選び分ける(){
            using var c=new Container(DatabaseContainerOptions.InMemory with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1,
                TemporaryDirectory=TestPath.Directory<予約付きハッシュTest>("temp")
            });
            using(var 取引=c.BeginTransaction()){
                foreach(var 行 in 固定データ.RightRow){取引.dbo.RightRow.Insert(行);}
                foreach(var 行 in 固定データ.LeftRow){取引.dbo.LeftRow.Insert(行);}
                取引.Commit();
            }
            // 予約付きハッシュの予約量は、ハッシュの探索表より小さい固定値にする(どちらも正の値が必要)。
            var ハッシュ優先=手動設定(c,ハッシュ費用:1,主キー探索費用:100,予約付きハッシュ費用:100);
            var (一回目の行,一回目の判断)=結合の判断と行を読む(()=>c.dbo.Matches.ToArray());
            var 主キー優先=手動設定(c,ハッシュ費用:100,主キー探索費用:1,予約付きハッシュ費用:100);
            var (二回目の行,二回目の判断)=結合の判断と行を読む(()=>c.dbo.Matches.ToArray());
            var 予約優先=手動設定(c,ハッシュ費用:100,主キー探索費用:100,予約付きハッシュ費用:1);
            var (三回目の行,三回目の判断)=結合の判断と行を読む(()=>c.dbo.Matches.ToArray());
            確認する(一回目の行,一回目の判断,ハッシュ優先,結合方式.Hash,"HashCalibrated");
            確認する(二回目の行,二回目の判断,主キー優先,結合方式.PrimaryKeyTyped,"PrimaryKeyTypedCalibrated");
            確認する(三回目の行,三回目の判断,予約優先,結合方式.ReservedHashTyped,"HashReservedTypedCalibrated");
        }
        private static 結合の試験用統計.登録した統計 手動設定(Container c,double ハッシュ費用,double 主キー探索費用,double 予約付きハッシュ費用)=>
            結合の試験用統計.手動設定(c,c.Statistics.Views.dbo.Matches.対象クエリ,固定データ.LeftRow.Length,固定データ.RightRow.Length,
                ハッシュ費用,主キー探索費用,new 型付き複合キー結合費用校正(予約付きハッシュ費用,ReservedBytes:64,HashLookupPayloadBytes:128));
        private static (複合キー.Views.dbo.Match[] Rows,OptimizationDecision Decision) 結合の判断と行を読む(Func<複合キー.Views.dbo.Match[]> 呼び出し){
            using var 計測=QueryProfiler.Begin();
            var 行一覧=呼び出し();
            var 判断=Assert.Single(計測.Complete().OptimizationDecisions!.Decisions,判断=>判断.Kind=="JoinLookup");
            return (行一覧,判断);
        }
        private static void 確認する(複合キー.Views.dbo.Match[] 行一覧,OptimizationDecision 判断,結合の試験用統計.登録した統計 登録,結合方式 期待する方式,string 期待する理由){
            // 全列の値・件数・出現回数を、並べ替えた配列どうしで比べる。FLinq はこの本体を書き写すので完全な名前で書く。
            Assert.Equal(global::Seamless.Database.Tests.校正と結合方式.複合キー.固定データ.Matches,行一覧.OrderBy(行=>行.Id).ThenBy(行=>行.Payload));
            Assert.Equal((登録.演算ID,登録.演算箇所),(判断.OperatorId,判断.Site));
            Assert.Equal(期待する方式,Enum.Parse<結合方式>(判断.SelectedRoute!));
            Assert.Equal(期待する方式,Enum.Parse<結合方式>(判断.ActualRoute));
            Assert.Equal(期待する理由,判断.Reason);
            Assert.Equal(登録.校正.ComparisonId,判断.CalibrationId);
        }
    }
}
