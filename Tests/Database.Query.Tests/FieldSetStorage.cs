using Seamless.Database.Tests.集合のフィールド;
using Seamless.Linq;
using Tables=Seamless.Database.Tests.集合のフィールド.Tables;
namespace Seamless.Database.Tests{
    // 手書きの C# の DB。ビルド時に DB 生成器と FLinq 生成器を通る。試験は型付きで直接呼ぶ。
    namespace 集合のフィールド{
        internal static partial class DatabaseGenerator;
        public sealed partial class Shop(DatabaseContainerOptions options):DatabaseContainer(options);
        public readonly record struct Line(int Key,int Amount):IRecord<int>;
        public readonly record struct Person(string Key,double Rate,string? Note):IRecord<string>;
        public sealed record Memo(int Key,string? Text,decimal Price):IRecord<int>;
        public unsafe struct Buffered{
            public int Id;
            public fixed float Items[4];
            public static Buffered Create(int id,float item){
                var value=new Buffered{Id=id};
                value.Items[1]=item;
                return value;
            }
        }
        public unsafe struct Pointing{
            public int* At;
        }
        namespace Tables{
            public partial struct Orders{
                [Key]public partial int Id{get;init;}
                public partial string Name{get;init;}
                public partial FieldSet<int,Line> Lines{get;init;}
                public partial FieldSet<string,Person> People{get;init;}
                public partial FieldSet<int,Memo> Memos{get;init;}
                public partial FieldSet<string> Tags{get;init;}
                public partial FieldSet<double> Rates{get;init;}
            }
        }
    }
    /// <summary>レコードのフィールドに入れた集合を、DB の列として保存する。</summary>
    public sealed class FieldSetStorage{
        private static Tables.Orders First=>new(){
            Id=1,Name="最初",
            Lines=[new(300,3),new(-1,1),new(2,2)],
            People=[new("い",-0.0,null),new("",double.NaN,""),new("a",1.5,"長い文字列")],
            Memos=[new(2,null,1.50m),new(1,"覚え書き",0m)],
            Tags=["急ぎ","","贈り物"],
            Rates=[-0.0,0.0,2.5]
        };
        [Theory,CombinedData,Trait("Category","Integration")]public void SavesAndReopens(DatabaseRecordSerialization serialization,bool onStorage){
            var options=DatabaseContainerOptions.InMemory;
            if(onStorage){
                options=DatabaseContainerOptions.OnStorage(TestPath.Directory<FieldSetStorage>(serialization.ToString()));
            }else{
            }
            options=options with{RecordSerialization=serialization};
            var first=First;
            var empty=new Tables.Orders{Id=2,Name="空"};
            var changed=first with{
                Lines=first.Lines.Add(new(7,7)).Remove(300),
                People=first.People.Replace(new("a",2,null)),
                Memos=default,
                Tags=first.Tags.Add("追加")
            };
            using(var db=new Shop(options)){
                using(var transaction=db.BeginTransaction()){
                    transaction.Orders.Insert(first);
                    transaction.Orders.Insert(empty);
                    transaction.Commit();
                }
                Check(db,first,empty);
                using(var transaction=db.BeginTransaction()){
                    transaction.Orders[new(1)]=changed;
                    transaction.Commit();
                }
                Check(db,changed,empty);
            }
            if(onStorage){
                using var db=new Shop(options);
                Check(db,changed,empty);
            }else{
            }
        }
        private static void Check(Shop db,Tables.Orders first,Tables.Orders second){
            using var read=db.BeginRead();
            var rows=new List<Tables.Orders>();
            foreach(var row in read.Orders){
                rows.Add(row);
            }
            rows.Sort(static (a,b)=>a.Id.CompareTo(b.Id));
            Assert.Equal([first,second],rows);
            Assert.Equal([.. first.Lines],[.. rows[0].Lines]);
            Assert.Equal([.. first.People],[.. rows[0].People]);
            Assert.Equal([.. first.Memos],[.. rows[0].Memos]);
            Assert.Equal([.. first.Tags],[.. rows[0].Tags]);
            Assert.True(rows[0].Rates.Contains(-0.0));
            Assert.Equal(default,rows[1].Lines);
            Assert.Equal(default,rows[1].Tags);
        }
        /// <summary>保存の3種類と、メモリだけかファイルかの、全部の組み合わせ。</summary>
        private sealed class CombinedData:Xunit.Sdk.DataAttribute{
            public override IEnumerable<object[]> GetData(global::System.Reflection.MethodInfo method){
                foreach(var serialization in Enum.GetValues<DatabaseRecordSerialization>()){
                    yield return [serialization,false];
                    yield return [serialization,true];
                }
            }
        }
        /// <summary>unsafe を使える試験のプロジェクトがここだけなので、固定長バッファーとポインターをここで確かめる。</summary>
        [Fact,Trait("Category","Unit")]public void FixedBuffers(){
            FieldSet<Buffered> set=[Buffered.Create(1,-0f),Buffered.Create(1,0f),Buffered.Create(1,float.NaN),Buffered.Create(1,-float.NaN)];
            Assert.Equal(2,set.Count);
            Assert.True(set.Contains(Buffered.Create(1,-0f)));
            Assert.False(set.Contains(Buffered.Create(1,1f)));
            Refuse(new Pointing());
        }
        private static void Refuse<T>(T item)=>Assert.Contains("is a pointer",Assert.Throws<NotSupportedException>(()=>FieldSet.Create<T>([item])).Message);
    }
}
