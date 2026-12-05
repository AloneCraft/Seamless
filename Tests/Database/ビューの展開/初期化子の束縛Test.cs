using Seamless.FLinq;
using Seamless.Linq;
using Seamless.Database.Tests.ビューの展開.初期化子;
namespace Seamless.Database.Tests.ビューの展開{
    // 展開する版([LinqIntercept(true)])と展開しない版([LinqIntercept(false)])を同じ入力で動かして比べる。
    // 展開はこのプロジェクトのビルド時に FLinq 生成器がかけるので、試験の中でコンパイルする必要は無い。
    namespace 初期化子{
        public sealed record WithResult(int Value);
        public sealed class Child{
            public int Field;
            public int Value{get;set;}
        }
        public sealed class Result{
            public int Field;
            public int Value{get;set;}
            public int Offset{get;set;}
            public Child Child{get;}=new();
            public List<int> Values{get;}=new();
            public Dictionary<int,int> Map{get;}=new();
        }
        // 暗黙の this で読むメンバー(Field・Value)と、初期化子の対象(Field=・Value=)を区別できるかが確認対象なので、this. は付けない。
        public sealed class Entry{
            public int Field=7;
            public int Value=>13;
            [LinqIntercept(true)]
            private Result[] Query(int[] source,int Offset)=>source.Select(row=>new Result{Field=Field+row,Value=Value+row,Offset=Offset,Child={Field=Field,Value=Value+Offset},Values={Field,Value,Offset,row},Map={[Field]=Value}}).ToArray();
            [LinqIntercept(false)]
            private Result[] Reference(int[] source,int Offset)=>source.Select(row=>new Result{Field=Field+row,Value=Value+row,Offset=Offset,Child={Field=Field,Value=Value+Offset},Values={Field,Value,Offset,row},Map={[Field]=Value}}).ToArray();
            [LinqIntercept(true)]
            private int[] Assignments(int[] source)=>source.Select(row=>Field=Value+row).ToArray();
            [LinqIntercept(false)]
            private int[] AssignmentsReference(int[] source)=>source.Select(row=>Field=Value+row).ToArray();
            [LinqIntercept(true)]
            private WithResult[] WithValues(int[] source)=>source.Select(row=>new WithResult(row) with{Value=Value}).ToArray();
            [LinqIntercept(false)]
            private WithResult[] WithValuesReference(int[] source)=>source.Select(row=>new WithResult(row) with{Value=Value}).ToArray();
            internal static (Result[] Expected,Result[] Actual,int[] ExpectedAssigned,int[] ActualAssigned,WithResult[] ExpectedWith,WithResult[] ActualWith,int ExpectedField,int ActualField) Run(){
                var expectedEntry=new Entry();
                var actualEntry=new Entry();
                int[] input=[1,2];
                return (expectedEntry.Reference(input,5),actualEntry.Query(input,5),expectedEntry.AssignmentsReference(input),actualEntry.Assignments(input),
                    expectedEntry.WithValuesReference(input),actualEntry.WithValues(input),expectedEntry.Field,actualEntry.Field);
            }
        }
    }
    public sealed class 初期化子の束縛Test{
        [Fact]
        public void 初期化子の対象は呼び出し側のメンバーや引数の値と混ざらない(){
            var 結果=Entry.Run();
            Assert.Equal(結果.Expected.Length,結果.Actual.Length);
            for(var index=0;index<結果.Expected.Length;index++){
                // 展開した版と参照の版で、全メンバーが同じになる。
                Assert.Equal((結果.Expected[index].Field,結果.Expected[index].Value,結果.Expected[index].Offset,結果.Expected[index].Child.Field,結果.Expected[index].Child.Value),
                    (結果.Actual[index].Field,結果.Actual[index].Value,結果.Actual[index].Offset,結果.Actual[index].Child.Field,結果.Actual[index].Child.Value));
                Assert.Equal(結果.Expected[index].Values,結果.Actual[index].Values);
                Assert.Equal(結果.Expected[index].Map,結果.Actual[index].Map);
            }
            Assert.Equal(結果.ExpectedAssigned,結果.ActualAssigned);
            Assert.Equal(結果.ExpectedWith,結果.ActualWith);
            Assert.Equal([13,13],結果.ActualWith.Select(static item=>item.Value));
            Assert.Equal(15,結果.ActualField);
            Assert.Equal(結果.ExpectedField,結果.ActualField);
            var first=結果.Actual[0];
            Assert.Equal(8,first.Field);
            Assert.Equal(14,first.Value);
            Assert.Equal(5,first.Offset);
            Assert.Equal(7,first.Child.Field);
            Assert.Equal(18,first.Child.Value);
            Assert.Equal([7,13,5,1],first.Values);
            Assert.Equal(13,first.Map[7]);
        }
    }
}
