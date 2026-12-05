using Seamless.FLinq;
using Seamless.Linq;
using Seamless.Database.Tests.ビューの展開.ビューの射影の初期化子;
namespace Seamless.Database.Tests.ビューの展開{
    // 手書きの C# の DB。ビューの射影の初期化子で代入した列(Id=2)が、展開後も保たれることを確かめる。
    namespace ビューの射影の初期化子{
        internal static partial class DatabaseGenerator;
        public sealed partial class Container(DatabaseContainerOptions options):DatabaseContainer(options);
        namespace Tables{
            public partial struct Input{
                [Key] public partial int Id{get;init;}
                public partial int Value{get;init;}
            }
        }
        namespace Views{
            public readonly record struct InitializedRows(int Id,int Value);
        }
        public static class 公開ビュー{
            extension(Container.IReader q){
                public global::Seamless.Collections.ISet<Views.InitializedRows> InitializedRows=>q.Input.Select(static row=>new Views.InitializedRows(row.Id,row.Value){Id=2});
            }
        }
        public sealed class Entry{
            [LinqIntercept(true)]
            private int[] Query(Container.Reader r)=>r.InitializedRows.Where(static result=>result.Id==1).Select(static result=>result.Value).ToArray();
            [LinqIntercept(false)]
            private int[] Reference(Container.Reader r)=>r.InitializedRows.Where(static result=>result.Id==1).Select(static result=>result.Value).ToArray();
            internal static (int[] Expected,int[] Actual) Run(Container c){
                using(var tx=c.BeginTransaction()){
                    tx.Input.Insert(new(){Id=1,Value=10});
                    tx.Input.Insert(new(){Id=2,Value=20});
                    tx.Commit();
                }
                using var r=c.BeginRead();
                var entry=new Entry();
                return (entry.Reference(r),entry.Query(r));
            }
        }
    }
    public sealed class ビューの射影の初期化子Test{
        [Fact]
        public void ビューの射影の初期化子で代入した列は展開後も保たれる(){
            using var c=new Container(DatabaseContainerOptions.InMemory with{
                IndexSize=128,PageSize=4096,SegmentSize=65536,MemorySize=65536,
                TemporaryDirectory=TestPath.Directory<ビューの射影の初期化子Test>("temp")
            });
            var 結果=Entry.Run(c);
            // Id は初期化子で常に2になるので、Id==1 の絞り込みは空になる。展開した版も参照の版も同じ。
            Assert.Empty(結果.Expected);
            Assert.Empty(結果.Actual);
        }
    }
}
