using Seamless.FLinq;
using Seamless.Linq;
using Seamless.Database.Tests.ビューの展開.privateヘルパー;
namespace Seamless.Database.Tests.ビューの展開{
    // ビューの本体が、拡張メンバーと同じ静的クラスの補助(Project)を呼ぶ形。展開した後も補助を呼び、その例外もそのまま出す。
    // 本体は呼び出し側に置くので、補助は呼び出し側から見える internal 以上にする(private なら FLINQ007 で知らせる)。
    namespace privateヘルパー{
        internal static partial class DatabaseGenerator;
        public sealed partial class Container(DatabaseContainerOptions options):DatabaseContainer(options);
        namespace Tables{
            public partial struct Input{
                [Key] public partial int Id{get;init;}
                public partial int Value{get;init;}
            }
        }
        namespace Views{
            public readonly record struct PrivateRows(int Value);
            public readonly record struct MethodGroupRows(int Value);
        }
        public static class Probe{
            public static bool Fail;
            public static readonly List<string> Events=new();
        }
        public static class 公開ビュー{
            [LinqIntercept(false)]
            internal static int Project(Tables.Input row){
                Probe.Events.Add("project:"+row.Id);
                if(Probe.Fail&&row.Id==3){throw new InvalidOperationException("helper3");}
                return row.Value;
            }
            extension(Container.IReader q){
                // 補助をラムダの中で呼ぶ形。
                public global::Seamless.Collections.ISet<Views.PrivateRows> PrivateRows=>q.Input.Select(static row=>new Views.PrivateRows(Project(row)));
                // 補助をメソッドグループとして渡す形。
                public global::Seamless.Collections.ISet<Views.MethodGroupRows> MethodGroupRows=>q.Input.Select(Project).Select(static value=>new Views.MethodGroupRows(value));
            }
        }
        public sealed class Entry{
            [LinqIntercept(true)]
            private int[] Query(Container.Reader r)=>r.PrivateRows.Select(static row=>row.Value).ToArray();
            [LinqIntercept(false)]
            private int[] Reference(Container.Reader r)=>r.PrivateRows.Select(static row=>row.Value).ToArray();
            [LinqIntercept(true)]
            private int[] MethodGroupQuery(Container.Reader r)=>r.MethodGroupRows.Select(static row=>row.Value).ToArray();
            [LinqIntercept(false)]
            private int[] MethodGroupReference(Container.Reader r)=>r.MethodGroupRows.Select(static row=>row.Value).ToArray();
            internal static (bool Fail,(int[] Values,string? Error,string[] Events) Expected,(int[] Values,string? Error,string[] Events) Actual)[] Run(Container c,bool methodGroup){
                using(var tx=c.BeginTransaction()){
                    for(var i=1;i<=3;i++){tx.Input.Insert(new(){Id=i,Value=i*10});}
                    tx.Commit();
                }
                using var r=c.BeginRead();
                var entry=new Entry();
                var observations=new List<(bool,(int[],string?,string[]),(int[],string?,string[]))>();
                foreach(var fail in new[]{false,true}){
                    Probe.Fail=fail;
                    (int[],string?,string[]) Observe(bool expanded){
                        Probe.Events.Clear();
                        int[] values=[];
                        string? error=null;
                        try{
                            if(methodGroup){values=expanded?entry.MethodGroupQuery(r):entry.MethodGroupReference(r);}
                            else{values=expanded?entry.Query(r):entry.Reference(r);}
                        }catch(Exception exception){error=exception.GetType().FullName+":"+exception.Message;}
                        return (values,error,Probe.Events.ToArray());
                    }
                    observations.Add((fail,Observe(false),Observe(true)));
                }
                return observations.ToArray();
            }
        }
    }
    public sealed class ビューの補助の呼び出しTest{
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void 展開したビューは補助の呼び出しとその例外を保つ(bool methodGroup){
            using var c=new Container(DatabaseContainerOptions.InMemory with{
                IndexSize=128,PageSize=4096,SegmentSize=65536,MemorySize=65536,
                TemporaryDirectory=TestPath.Directory<ビューの補助の呼び出しTest>("temp",methodGroup?"メソッドグループ":"ラムダ")
            });
            var 観測=Entry.Run(c,methodGroup);
            Assert.Equal(2,観測.Length);
            foreach(var (fail,expected,actual) in 観測){
                // 展開した版と参照の版で、値・例外・補助の呼び出しの順がすべて同じになる。
                Assert.Equal(expected.Values,actual.Values);
                Assert.Equal(expected.Error,actual.Error);
                Assert.Equal(expected.Events,actual.Events);
                if(fail){
                    Assert.Equal("System.InvalidOperationException:helper3",actual.Error);
                    Assert.Equal("project:3",actual.Events[^1]);
                }else{
                    Assert.Equal(3,actual.Events.Length);
                    Assert.Equal([10,20,30],actual.Values.Order());
                    Assert.Null(actual.Error);
                }
            }
        }
    }
}
