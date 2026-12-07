using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;

namespace Seamless.Database.Gateway.Tests;

// Relation は SQL から見えて読み書きできるが、NULL は入れられない(2026年12月7日、利用者の決定。Document/関係代数言語/RelationとManagerの設計.md の3c)。
// SQL で NULL を入れようとすると SQL Server と同じ 515 になり、文は取り消される。SQL から入れた値も、C# から入れた値と同じ正規の形にそろう(設計の3)。
public sealed class RelationSqlValues{
    private const string Definition="""
        using Seamless.Database;
        namespace RelationSqlFixture {
            internal static partial class DatabaseGenerator;
            public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options){
                public Relation<Keys.Items,Tables.Items> Items{
                    get=>this.Relation<Keys.Items,Tables.Items>(static row=>row.Key);
                    set=>AssignRelation(this.Items,value);
                }
                public Table<Keys.Plain,Tables.Plain> Plain=>this.Table<Keys.Plain,Tables.Plain>(static row=>row.Key);
            }
        }
        namespace RelationSqlFixture.Tables {
            public partial struct Items{
                [Key] public partial int Id{get;}
                public partial string Label{get;}
                public partial decimal Amount{get;}
                public partial double Ratio{get;}
            }
            public partial struct Plain{
                [Key] public partial int Id{get;}
                public partial string? Label{get;}
            }
        }
        """;

    [Fact]
    public void RelationIsVisibleToSqlButRejectsNull(){
        var source=new global::Seamless.Management.SourceSnapshot("1",[new("Db.cs",Definition)],[]);
        using var compiled=new global::Seamless.Management.Server.RuntimeCompiler().Compile(source);
        Assert.True(compiled.AssemblyBytes.Length>0,string.Join("\n",compiled.Result.Diagnostics.Select(static issue=>issue.Message)));
        var context=new global::Seamless.Management.Server.ManagedLoadContext();
        try{
            using var image=new MemoryStream(compiled.AssemblyBytes);
            var type=context.LoadFromStream(image).GetType("RelationSqlFixture.Db",true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1,IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20
            }])!;
            var registry=new DatabaseRegistry();
            var adapter=new InProcessDatabaseAdapter(database);
            registry.Register("fixture",adapter);
            var engine=new SqlExecutionEngine(registry);
            using var session=new SessionContext(125,"fixture");

            // 見えて、読み書きできる。
            Execute(engine,session,"INSERT Items(Id,Label,Amount,Ratio) VALUES(1,N'a',1.50,-0.0),(2,N'b',2,0.5);");
            Assert.Equal(2,Scalar(engine,session,"SELECT COUNT(*) FROM Items;"));
            Execute(engine,session,"UPDATE Items SET Label=N'c' WHERE Id=2;");
            Assert.Equal("c",engine.Execute("SELECT Label FROM Items WHERE Id=2;",session).Rows.Single()[0]);
            Assert.Contains("Items",engine.Execute("SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES;",session).Rows.Select(static row=>(string)row[0]!));

            // 列は NOT NULL として見える(NULL 許容の C# 型の表の列は NULL 許容のまま)。
            var nullable=engine.Execute("SELECT TABLE_NAME,COLUMN_NAME,IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME IN (N'Items',N'Plain');",session).Rows
                .ToDictionary(static row=>(string)row[0]!+"."+(string)row[1]!,static row=>(string)row[2]!);
            foreach(var column in new[]{"Id","Label","Amount","Ratio"}){
                Assert.Equal("NO",nullable["Items."+column]);
            }
            Assert.Equal("YES",nullable["Plain.Label"]);

            // NULL を入れようとすると 515。行は変わらない。
            AssertNull(engine,session,"INSERT Items(Id,Label,Amount,Ratio) VALUES(3,NULL,1,1);");
            AssertNull(engine,session,"INSERT Items(Id,Amount,Ratio) VALUES(3,1,1);");
            AssertNull(engine,session,"UPDATE Items SET Label=NULL WHERE Id=1;");
            AssertNull(engine,session,"UPDATE Items SET Amount=NULL;");
            AssertNull(engine,session,"INSERT Items(Id,Label,Amount,Ratio) SELECT Id+10,NULL,Amount,Ratio FROM Items;");
            // SQL の文を通さず、Gateway の公開の書き込みの入口(IDatabaseAdapter)を直接呼んでも NULL は入らない。
            var direct=Assert.Throws<SqlQueryException>(()=>adapter.ExecuteInsert("Items",new Dictionary<string,object?>{["Id"]=4,["Label"]=null,["Amount"]=1m,["Ratio"]=1d},session));
            Assert.Equal(515,direct.Number);
            var update=Assert.Throws<SqlQueryException>(()=>adapter.ExecuteUpdate("Items",new Dictionary<string,object?>{["Label"]=null},null,session));
            Assert.Equal(515,update.Number);
            Assert.Equal(2,Scalar(engine,session,"SELECT COUNT(*) FROM Items;"));
            Assert.Equal(new object?[]{"a","c"},engine.Execute("SELECT Label FROM Items ORDER BY Id;",session).Rows.Select(static row=>row[0]));
            // NULL 許容の表は今までどおり NULL を入れられる。
            Execute(engine,session,"INSERT Plain(Id,Label) VALUES(1,NULL);");
            Assert.Equal(1,Scalar(engine,session,"SELECT COUNT(*) FROM Plain WHERE Label IS NULL;"));

            // SQL から入れた値も正規の形にそろう(-0.0 は 0.0)。C# から入れた同じ値と1つの行になる。
            var ratio=Assert.IsType<double>(engine.Execute("SELECT Ratio FROM Items WHERE Id=1;",session).Rows.Single()[0]);
            Assert.False(double.IsNegative(ratio));
            var amount=Assert.IsType<decimal>(engine.Execute("SELECT Amount FROM Items WHERE Id=1;",session).Rows.Single()[0]);
            Assert.Equal("1.5",amount.ToString(global::System.Globalization.CultureInfo.InvariantCulture));
        }finally{context.Unload();}
    }

    private static void AssertNull(SqlExecutionEngine engine,SessionContext session,string sql){
        var error=Assert.Throws<SqlQueryException>(()=>Execute(engine,session,sql));
        Assert.Equal(515,error.Number);
    }

    private static void Execute(SqlExecutionEngine engine,SessionContext session,string sql){foreach(var result in engine.ExecuteBatch(sql,session)){foreach(var row in result.Rows){}}}
    private static int Scalar(SqlExecutionEngine engine,SessionContext session,string sql)=>Convert.ToInt32(Assert.Single(engine.Execute(sql,session).Rows)[0]);
}
