using System.Threading;
using Seamless.Database.Tests.ビューの動き.段階別セッション;
using Seamless.Linq;
namespace Seamless.Database.Tests.ビューの動き{
    // 手書きの C# の DB。ビルド時に DB 生成器と FLinq 生成器を通る。試験は型付きで直接呼ぶ。
    namespace 段階別セッション{
        internal static partial class DatabaseGenerator;
        public sealed partial class Container(DatabaseContainerOptions options):DatabaseContainer(options);
        namespace Tables{
            public partial struct Item{
                [Key] public partial int Id{get;init;}
                public partial int Value{get;init;}
            }
        }
        namespace Views{
            public readonly record struct Positive(int Value);
        }
        public static class 公開ビュー{
            extension(Container.IReader q){
                public global::Seamless.Collections.ISet<Views.Positive> Positive=>q.Item
                    .Where(static row=>row.Value>0).Where(static row=>row.Value<100)
                    .Select(static row=>new Views.Positive(row.Value));
            }
        }
    }
    public sealed class 段階別セッションTest{
        [Fact]
        public async Task 段階別セッションは別の取引が確定しても1つのスナップショットを保つ(){
            using var 制限時間=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var c=new Container(DatabaseContainerOptions.InMemory with{
                IndexSize=128,PageSize=4096,SegmentSize=65536,MemorySize=65536,
                TemporaryDirectory=TestPath.Directory<段階別セッションTest>("temp"),
                TransactionHistory=new(){
                    MaxRetainedMemoryBytes=64<<10,MaxRetainedStorageBytes=1<<20,MaxMetadataBytes=512<<10,
                    MaintenanceReserveMemoryBytes=64<<10,MaintenanceReserveStorageBytes=4<<20,
                    MaintenanceWaitTimeout=TimeSpan.FromSeconds(3)
                }
            });
            書く(10);
            var 公開クエリ=c.Statistics.Views.Positive.対象クエリ;
            int 元の形,論理計画,パイプライン,最終形;
            // SDB010 は利用者のコードが DB を外部の処理へ渡すのを止める規則。段階別の実行の入口は DB を受け取る製品の口なので、ここだけ止める。
#pragma warning disable SDB010
            using(var 段階=公開クエリ.OpenStageSession!(c,制限時間.Token)){
#pragma warning restore SDB010
                元の形=読む(段階.ExecuteOriginal([]));
                Task 更新;
                using(ExecutionContext.SuppressFlow()){更新=Task.Run(()=>書く(20));}
                await 更新.WaitAsync(制限時間.Token);
                論理計画=読む(段階.ExecuteLogical!());
                パイプライン=読む(段階.ExecutePipeline!());
                最終形=読む(段階.ExecuteFinal([]));
            }
            using var 後の読み取り=公開クエリ.Execute(c);
            // 段階別セッションの中では更新前の10のまま。セッションを閉じたあとの通常の読み取りでは20になる。
            Assert.Equal([10,10,10,10,20],[元の形,論理計画,パイプライン,最終形,読む(後の読み取り.Value)]);
            void 書く(int 値){
                using var 書き込み=c.BeginTransaction(制限時間.Token);
                if(値==10){書き込み.Item.Insert(new(){Id=1,Value=値});}
                else{書き込み.Item[new(1)]=new(){Id=1,Value=値};}
                書き込み.Commit();
            }
            // FLinq は LINQ を使う本体を別の名前空間へ書き写すので、相対名ではなく完全な名前で書く。
            static int 読む(object? 行一覧)=>((IEnumerable<global::Seamless.Database.Tests.ビューの動き.段階別セッション.Views.Positive>)行一覧!).Single().Value;
        }
    }
}
