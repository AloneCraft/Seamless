using Seamless.Database.Tests.テストデータベース;
using Seamless.Execution;
using Seamless.Linq;
namespace Seamless.Database.Tests{
    // 利用者が最初から C# で書いた DB の定義。ビルド時に DB 生成器と FLinq 生成器を通る。
    // 生成器は Tables・Keys・Records などの名前空間を旧方式の宣言とみなすため、定義はこの名前空間の直下に置く。
    namespace テストデータベース{
        internal static partial class DatabaseGenerator;
        public sealed partial class Container(DatabaseContainerOptions options):DatabaseContainer(options){
            public dboスキーマ dbo=>new(this);
            internal static Container 固定データで開く(){
                var 対象DB=new Container(DatabaseContainerOptions.InMemory with{
                    RecordSerialization=DatabaseRecordSerialization.CanonicalV1,
                    TemporaryDirectory=TestPath.Directory<校正を利用した動的ディスパッチ試験>("temp")
                });
                try{
                    using var 取引=対象DB.BeginTransaction();
                    foreach(var 行 in 固定データ.商品){取引.dbo.商品.Insert(行);}
                    foreach(var 行 in 固定データ.明細){取引.dbo.明細.Insert(行);}
                    取引.Commit();
                    return 対象DB;
                }catch{
                    対象DB.Dispose();
                    throw;
                }
            }
        }
        public sealed class dboスキーマ(Container database):DatabaseSchema(database,"dbo"){
            public Table<int,明細行> 明細=>this.Table<int,明細行>(row=>row.明細ID);
            public Table<商品キー,商品行> 商品=>this.Table<商品キー,商品行>(row=>row.Key);
        }
        // 結合の外側。
        public readonly record struct 明細行(int 明細ID,int 商品ID,int 数量);
        // 結合の内側。主キー探索を使えるように、生成器が格納済み主キーを証明できるアクセサー形で宣言する。
        public readonly struct 商品キー:IEquatable<商品キー>{
            private readonly int value;
            [GeneratedRecordConstructor(nameof(商品ID))]
            public 商品キー(int value){this.value=value;}
            public int 商品ID{get=>this.value;}
            public bool Equals(商品キー other)=>this.value==other.value;
            public override bool Equals(object? other)=>other is 商品キー key&&this.Equals(key);
            public override int GetHashCode()=>this.value;
        }
        public readonly struct 商品行:IRecord<商品キー>{
            private readonly 商品キー key;
            public 商品行(商品キー key,int 単価){this.key=key;this.単価=単価;}
            public 商品キー Key{get=>this.key;init=>this.key=value;}
            [Key]
            [ImportedDatabaseColumn(nameof(商品ID),-1,"int")]
            public int 商品ID{get=>this.key.商品ID;}
            public int 単価{get;}
        }
        public readonly record struct 明細一覧行(int 明細ID,int 商品ID,int 単価,int 数量);
        public static class 公開ビュー{
            extension(Container.IdboReader query){
                // dbo.明細一覧: 明細と商品を商品IDで内部結合する。
                public global::Seamless.Collections.ISet<明細一覧行> 明細一覧=>query.明細.Join(
                    query.商品,
                    left=>left.商品ID,
                    right=>right.商品ID,
                    (left,right)=>new 明細一覧行(left.明細ID,right.商品ID,right.単価,left.数量)
                );
            }
        }
        // 型付きの入口。生成済みの公開クエリを通常の実行経路(Execute)で実行し、生成済みの SelectStrategy を通す。
        public static class 型付き入口{
            extension(Container c){
                public 明細一覧行[] 明細一覧(){
                    using var 結果=c.Statistics.Views.dbo.明細一覧.対象クエリ.Execute(c);
                    return Assert.IsAssignableFrom<IEnumerable<明細一覧行>>(結果.Value).ToArray();
                }
            }
        }
        internal static class 固定データ{
            internal static readonly 商品行[] 商品=[new(new(10),100),new(new(20),250)];
            // 明細4は商品30を参照するので結合で落ちる。明細1と2は同じ商品を参照する。
            internal static readonly 明細行[] 明細=[new(1,10,2),new(2,10,5),new(3,20,1),new(4,30,7)];
            internal static readonly 明細一覧行[] 明細一覧=[new(1,10,100,2),new(2,10,100,5),new(3,20,250,1)];
        }
        // 試験専用。対象 DB インスタンスの対象ビューの結合演算へ、既存の登録機構で固定の試験用統計を登録する。
        // 実測はしない。どちらの方式が速いかは別の試験・ベンチマークで扱う。
        internal static class 試験用統計{
            internal sealed record 登録した統計(int 演算ID,string 演算箇所,取り込み結合費用校正 校正);
            extension(Container.ViewCalibration 対象){
                internal 登録した統計 手動設定(double ハッシュ費用,double 主キー探索費用){
                    var 対象DB=対象.対象データベース;
                    var (演算ID,演算箇所)=Assert.Single(対象.対象クエリ.GetCalibrationSites!.Invoke());
                    var 予算=対象DB.ExecutionResources.Budget;
                    // 読取条件は固定データのメモリ DB に対する固定値。CPU 数とメモリ上限は実行環境と DB 設定の値をそのまま使う。
                    // 新しく開いたメモリ DB はストアの移動が無いのでデータの版は 0、表は全件メモリ上に常駐する。
                    var 読取条件=new 取り込み結合校正入力(
                        OuterRows:固定データ.明細.Length,InnerRows:固定データ.商品.Length,
                        OuterResidency:(ulong)QueryStorageResidency.Resident,InnerResidency:(ulong)QueryStorageResidency.Resident,
                        StoreRevision:0,LogicalProcessors:Environment.ProcessorCount,MemoryLimitBytes:予算.MemoryLimitBytes);
                    var 校正=new 取り込み結合費用校正(読取条件,ハッシュ費用,主キー探索費用,
                        $"manual-hash-{ハッシュ費用}-primary-key-{主キー探索費用}",DateTimeOffset.UnixEpoch);
                    予算.結合校正を公開する(対象DB.GetType().Assembly,演算箇所,校正);
                    return new(演算ID,演算箇所,校正);
                }
            }
        }
    }
    public sealed class 校正を利用した動的ディスパッチ試験{
        [Fact]
        public void 明細一覧ビューは手動設定した校正値でハッシュ結合から主キー探索へ切り替わる(){
            using var c=テストデータベース.Container.固定データで開く();
            var ハッシュ優先=c.Statistics.Views.dbo.明細一覧.手動設定(ハッシュ費用:1,主キー探索費用:100);
            var (一回目の行,一回目の判断)=結合の判断と行を読む(()=>c.明細一覧());
            var 主キー優先=c.Statistics.Views.dbo.明細一覧.手動設定(ハッシュ費用:100,主キー探索費用:1);
            var (二回目の行,二回目の判断)=結合の判断と行を読む(()=>c.明細一覧());
            確認する(一回目の行,一回目の判断,ハッシュ優先,ImportedJoinComparisonMode.Hash,"HashCalibrated");
            確認する(二回目の行,二回目の判断,主キー優先,ImportedJoinComparisonMode.PrimaryKey,"PrimaryKeyCalibrated");
        }
        // 呼び出しごとに独立した QueryProfiler を付け、結合の判断を1件だけ取り出す。
        private static (テストデータベース.明細一覧行[] Rows,OptimizationDecision Decision) 結合の判断と行を読む(
            Func<テストデータベース.明細一覧行[]> 呼び出し){
            using var 計測=QueryProfiler.Begin();
            var 行一覧=呼び出し();
            var 判断=Assert.Single(計測.Complete().OptimizationDecisions!.Decisions,判断=>判断.Kind=="JoinLookup");
            return (行一覧,判断);
        }
        private static void 確認する(テストデータベース.明細一覧行[] 行一覧,OptimizationDecision 判断,
            テストデータベース.試験用統計.登録した統計 登録,ImportedJoinComparisonMode 期待する方式,string 期待する理由){
            // 全列の値・件数・出現回数を、並べ替えた配列どうしで比べる。
            // FLinq はこの本体を別の名前空間へ書き写し、名前空間からの相対名を解決できないため、完全な名前で書く。
            Assert.Equal(global::Seamless.Database.Tests.テストデータベース.固定データ.明細一覧,行一覧.OrderBy(行=>行.明細ID).ThenBy(行=>行.商品ID).ThenBy(行=>行.単価).ThenBy(行=>行.数量));
            Assert.Equal((登録.演算ID,登録.演算箇所),(判断.OperatorId,判断.Site));
            Assert.Equal(期待する方式,Enum.Parse<ImportedJoinComparisonMode>(判断.SelectedRoute!));
            Assert.Equal(期待する方式,Enum.Parse<ImportedJoinComparisonMode>(判断.ActualRoute));
            Assert.Equal(期待する理由,判断.Reason);
            Assert.Equal(登録.校正.ComparisonId,判断.CalibrationId);
        }
    }
}
