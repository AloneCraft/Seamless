namespace Seamless.Database.Transactions.Tests;

public sealed partial class DatabaseTransactionExpansionTests{
    [Fact]
    public async Task QualifyingTypesPreservesTextWithTheSameName(){
        const string source="""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using Seamless.Database;
            using Seamless.Linq;
            namespace QualifiedTypeLiteralCase{
                internal static partial class DatabaseGenerator;
                public readonly record struct Item(int Id);
                public readonly record struct Shape(int Id,string Text,string Verbatim,string Interpolated);

                public sealed partial class Database(DatabaseContainerOptions options):DatabaseContainer(options){
                    public Table<int,Item> Items=>this.Table<int,Item>(static row=>row.Id);
                }

                public static class Queries{
                    extension(Database.IReader reader){
                        public Seamless.Collections.ISet<Shape> Labels=>reader.Items.Select(static item=>
                            new Shape(item.Id,"Shape",@"Shape",$"Shape:{item.Id}"));
                    }
                }

                public static class Entry{
                    public static string Run(){
                        using var db=new Database(DatabaseContainerOptions.InMemory with{
                            IndexSize=128,PageSize=4096,SegmentSize=65536,MemorySize=65536,
                            TemporaryDirectory=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!
                        });
                        using(var write=db.BeginTransaction()){
                            write.Items.Insert(new(7));
                            write.Commit();
                        }
                        var query=db.Queries.Single(candidate=>candidate.Name=="Labels");
                        using var read=query.Execute(db);
                        var result=((IEnumerable<Shape>)read.Value!).Single();
                        return result.Text+"|"+result.Verbatim+"|"+result.Interpolated;
                    }
                }
            }
            """;

        var(result,generated)=await RunBoundarySourceAsync(source,"QualifiedTypeLiteralCase");
        Assert.Contains(generated,static code=>code.Contains("new global::QualifiedTypeLiteralCase.Shape",StringComparison.Ordinal));
        Assert.Equal("Shape|Shape|Shape:7",result);
    }
}
