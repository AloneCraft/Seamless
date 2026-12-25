using Seamless.Database;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;
using Seamless.Management.Server;

namespace Management.Tests;

/// <summary>[MaxLength] を付けた文字列の列へ、公開した DB の SQL の入口から書く。</summary>
public sealed class TextLengthWrites{
    [Fact]
    public void SqlWritesStopAtTheDeclaredLength(){
        const string source="""
            #nullable enable
            using MaxLengthAttribute=System.ComponentModel.DataAnnotations.MaxLengthAttribute;
            using Seamless.Database;
            namespace Lengths{
                internal static partial class DatabaseGenerator;
                public sealed partial class Catalog(DatabaseContainerOptions options):DatabaseContainer(options);
            }
            namespace Lengths.Tables.dbo{
                public partial struct Item{
                    [Key,MaxLength(5)]
                    public partial string Code{get;init;}
                    [MaxLength(3)]
                    public partial string? Note{get;init;}
                    public partial string Body{get;init;}
                }
            }
            """;
        using var build=new RuntimeCompiler().Compile(new("text-length",[new("Database.cs",source)],[]));
        Assert.True(build.AssemblyBytes.Length>0,string.Join("\n",build.Result.Diagnostics.Select(static item=>item.Message)));
        var context=new ManagedLoadContext();
        try{
            using var image=new MemoryStream(build.AssemblyBytes);
            var type=context.LoadFromStream(image).GetType("Lengths.Catalog",throwOnError:true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1}])!;
            var adapter=new InProcessDatabaseAdapter(database);
            var engine=new SqlExecutionEngine(adapter);
            using var session=new SessionContext(1,adapter.DatabaseName);
            engine.Execute($"INSERT INTO dbo.Item (Code,Note,Body) VALUES (N'ABCDE',N'123',N'{new string('x',500)}'),(N'B',NULL,N'')",session);
            foreach(var sql in new[]{
                "INSERT INTO dbo.Item (Code,Note,Body) VALUES (N'ABCDEF',NULL,N'')",
                "INSERT INTO dbo.Item (Code,Note,Body) VALUES (N'C',N'1234',N'')",
                "UPDATE dbo.Item SET Note=N'1234' WHERE Code=N'B'"
            }){
                Assert.Equal(8152,Assert.Throws<SqlQueryException>(()=>engine.Execute(sql,session)).Number);
            }
            var rows=engine.Execute("SELECT Code FROM dbo.Item WHERE Code=N'ABCDEF' OR Note IS NULL",session).Rows;
            Assert.Equal("B",Assert.Single(rows)[0]);
        }finally{context.Unload();}
    }
}
