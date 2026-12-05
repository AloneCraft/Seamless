using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Tests.名前の試験用データベース;
using Seamless.Database.Transfer;
namespace Seamless.Database.Tests{
    // 利用者が最初から C# で書いた DB の定義。ビルド時に DB 生成器を通る。
    // 名前は識別子(スキーマ型・行型・列のプロパティ)で決まり、SQL の名前が識別子と違うときだけ [SqlName] を付ける。
    // 外部キーは子の行型の列に [ForeignKey<親の行型>]、索引は列に [Index] を付ける。名前を書かなければ自動で付く。
    namespace 名前の試験用データベース{
        internal static partial class DatabaseGenerator;
        public sealed partial class Container(DatabaseContainerOptions options):DatabaseContainer(options){
            internal static Container 開く()=>new(DatabaseContainerOptions.InMemory with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1,
                TemporaryDirectory=TestPath.Directory<識別子から決まるSQLの名前Test>("temp")
            });
        }
        namespace Schemas{
            // SQL のスキーマ名は空白を含むので、識別子と別に持つ。
            [SqlName("Human Resources")]
            public sealed partial class 人事(DatabaseContainer database):DatabaseSchema(database);
        }
        namespace Tables.人事{
            [SqlName("Department Master")]
            public partial struct 部署{
                [Key] public partial int 部署ID{get;init;}
                [SqlName("Department Name"),Index(UseColumnCollation=true)] public partial string 名前{get;init;}
            }
            public partial struct 社員{
                [Key,SqlName("Employee ID")] public partial int 社員ID{get;init;}
                // 同じ参照先(キーは1列)を2本で指す。1本ずつ別の外部キーになる。
                [ForeignKey<部署>] public partial int 所属{get;init;}
                [ForeignKey<部署>(Name="FK_兼務")] public partial int 兼務{get;init;}
                [Index(Name="IX_元の名前")] public partial int 等級{get;init;}
            }
        }
        namespace Tables{
            public partial struct 注文明細{
                [Key] public partial int 注文ID{get;init;}
                [Key] public partial int 行番号{get;init;}
                public partial int 数量{get;init;}
            }
            // 参照先のキーは2列なので、指す列を nameof で書く。列の並びは参照先のキーの順と逆にしてある。
            public partial struct 出荷{
                [Key] public partial int 出荷ID{get;init;}
                [ForeignKey<注文明細>(nameof(注文明細.行番号))] public partial int 明細の行{get;init;}
                [ForeignKey<注文明細>(nameof(注文明細.注文ID))] public partial int 明細の注文{get;init;}
            }
        }
    }
    public sealed class 識別子から決まるSQLの名前Test{
        [Fact]
        public void 目録はSqlNameと外部キーと索引の宣言から作る(){
            var 目録=global::Seamless.Database.Transfer.SeamlessCatalogReader.Read(typeof(global::Seamless.Database.Tests.名前の試験用データベース.Container)).Catalog;
            var 人事=Assert.Single(目録.Schemas,スキーマ=>スキーマ.Name=="Human Resources");
            var 部署=Assert.Single(人事.Tables,表=>表.Name=="Department Master");
            Assert.Equal(["部署ID","Department Name"],部署.Columns.Select(列=>列.Name).ToArray());
            Assert.Equal([("IX_Department Master_Department Name","Department Name")],部署.SecondaryIndexes.Select(索引=>(索引.Name,索引.Column)).ToArray());
            var 社員=Assert.Single(人事.Tables,表=>表.Name=="社員");
            Assert.Equal(["Employee ID","所属","兼務","等級"],社員.Columns.Select(列=>列.Name).ToArray());
            Assert.Equal([("IX_元の名前","等級")],社員.SecondaryIndexes.Select(索引=>(索引.Name,索引.Column)).ToArray());
            Assert.Equal(
                [("FK_兼務","Human Resources","Department Master","兼務=部署ID"),("FK_社員_Department Master_所属","Human Resources","Department Master","所属=部署ID")],
                社員.ForeignKeys.Select(外部キー).OrderBy(項目=>項目.Item1,global::System.StringComparer.Ordinal).ToArray());
            var dbo=Assert.Single(目録.Schemas,スキーマ=>スキーマ.Name=="dbo");
            var 出荷=Assert.Single(dbo.Tables,表=>表.Name=="出荷");
            // 子の列は、書いた順ではなく参照先のキーの順(注文ID・行番号)に並ぶ。
            Assert.Equal([("FK_出荷_注文明細_明細の注文_明細の行","dbo","注文明細","明細の注文=注文ID,明細の行=行番号")],出荷.ForeignKeys.Select(外部キー).ToArray());
            static (string,string,string,string) 外部キー(global::Seamless.Database.Rdbms.ForeignKeyCatalog キー)=>(キー.Name,キー.ReferencedSchema,キー.ReferencedTable,
                string.Join(",",キー.Columns.Select(対=>対.Column+"="+対.ReferencedColumn)));
        }
        [Fact]
        public void DDLはSQLの名前で書く(){
            var 台本=SqlServerSchemaScript.Create(SeamlessCatalogReader.Read(typeof(Container)).Catalog);
            var 全文=string.Join("\n",台本.Schemas.Concat(台本.Tables).Concat(台本.Constraints));
            Assert.Contains("[Human Resources].[Department Master]",全文,StringComparison.Ordinal);
            Assert.Contains("[Department Name]",全文,StringComparison.Ordinal);
            Assert.Contains("[Employee ID]",全文,StringComparison.Ordinal);
            Assert.Contains("CONSTRAINT [FK_兼務] FOREIGN KEY ([兼務])",全文,StringComparison.Ordinal);
            Assert.Contains("CONSTRAINT [FK_出荷_注文明細_明細の注文_明細の行] FOREIGN KEY ([明細の注文],[明細の行])",全文,StringComparison.Ordinal);
            Assert.DoesNotContain("[人事]",全文,StringComparison.Ordinal);
            Assert.DoesNotContain("[部署]",全文,StringComparison.Ordinal);
        }
        [Fact]
        public void 外部キーは確定時に宣言した列で検査する(){
            using var 対象DB=Container.開く();
            using(var 取引=対象DB.BeginTransaction()){
                取引.人事.部署.Insert(new(){部署ID=1,名前="総務"});
                取引.Commit();
            }
            // 所属は無い部署を指す。自動の名前(FK_子_親_列。表と列は SQL の名前)で拒否される。
            // DB を握ったラムダを外の API へ渡さない(SDB010)ので、例外は try で受ける。
            ForeignKeyViolationException? 違反=null;
            try{
                using var 取引=対象DB.BeginTransaction();
                取引.人事.社員.Insert(new(){社員ID=1,所属=99,兼務=1,等級=1});
                取引.Commit();
            }catch(ForeignKeyViolationException 例外){違反=例外;}
            Assert.Equal("FK_社員_Department Master_所属",Assert.IsType<ForeignKeyViolationException>(違反).Constraint);
            // 複合キーは nameof で指した列どうしで結ぶ。書いた順で結ぶと、行番号2の注文を探して拒否される。
            using(var 取引=対象DB.BeginTransaction()){
                取引.注文明細.Insert(new(){注文ID=1,行番号=2,数量=5});
                取引.出荷.Insert(new(){出荷ID=10,明細の注文=1,明細の行=2});
                取引.Commit();
            }
            ForeignKeyViolationException? 複合キーの違反=null;
            try{
                using var 取引=対象DB.BeginTransaction();
                取引.出荷.Insert(new(){出荷ID=11,明細の注文=2,明細の行=1});
                取引.Commit();
            }catch(ForeignKeyViolationException 例外){複合キーの違反=例外;}
            Assert.Equal("FK_出荷_注文明細_明細の注文_明細の行",Assert.IsType<ForeignKeyViolationException>(複合キーの違反).Constraint);
        }
    }
}
