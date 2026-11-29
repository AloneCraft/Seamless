using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Test.SourceGenerator;

// Table と Relation の書き込み方式、および SDB004、SDB005、SDB008 の試験。
public sealed class RelationalAssignmentAnalyzerTests{
    private static string Source(string body)=>$$"""
        using Seamless.Database;
        namespace Sample{
            internal static class DatabaseGenerator;
            public readonly partial record struct Item(int Key,string Name):global::Seamless.Collections.IRecord<int>;
            public sealed partial class Shop(global::Seamless.Database.DatabaseContainerOptions options):global::Seamless.Database.DatabaseContainer(options){
                public global::Seamless.Database.Table<int,Item> Items{get=>this.Table<int,Item>(static row=>row.Key);set=>throw new global::System.NotSupportedException();}
                public partial global::Seamless.Database.Relation<int,Item> Relations{get;set;}
            }
            public static class Use{
                {{body}}
            }
        }
        """;

    private static (ImmutableArray<Diagnostic> Compiler,ImmutableArray<Diagnostic> Analyzer) Analyze(string body){
        var compilation=GeneratorTestHelpers.CreateCompilation([("Database.cs",Source(body))]);
        GeneratorTestHelpers.CreateDatabaseDriver().RunGeneratorsAndUpdateCompilation(compilation,out var output,out _);
        var analyzer=output.WithAnalyzers([new global::Seamless.Database.Generator.RelationalAssignmentAnalyzer()]);
        var compiler=output.GetDiagnostics().Where(static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error).ToImmutableArray();
        return(compiler,analyzer.GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult());
    }

    [Fact,Trait("Category","Unit")]
    public void AssignRelationsRequiresADirectExpandableCall(){
        var compilation=GeneratorTestHelpers.CreateCompilation([("Database.cs",Source("""
            public static void Write(Shop db){
                System.Action<System.Func<Shop.IReader,int>> delegated=db.AssignRelations<int>;
                delegated(_=>0);
                db?.AssignRelations(r=>new{Relations=r.Relations});
                db.AssignRelations(r=>new{Relations=r.Relations});
                _=nameof(db.AssignRelations);
                _=new Unrelated().AssignRelations(42);
            }
            private sealed class Unrelated{
                public int AssignRelations(int value)=>value;
            }
            """))]);
        var driver=GeneratorTestHelpers.CreateDriver();
        driver.RunGeneratorsAndUpdateCompilation(compilation,out _,out var diagnostics);
        var diagnosed=diagnostics.Where(static diagnostic=>diagnostic.Id=="FLINQ008")
            .Select(static diagnostic=>diagnostic.Location.SourceTree!.GetText().Lines
                .GetLineFromPosition(diagnostic.Location.SourceSpan.Start).ToString().Trim()).ToArray();
        Assert.Equal(3,diagnosed.Length);
        Assert.Contains(diagnosed,static line=>line.Contains("delegated=db.AssignRelations<int>",StringComparison.Ordinal));
        Assert.Contains(diagnosed,static line=>line.StartsWith("db?.AssignRelations(",StringComparison.Ordinal));
        Assert.Contains(diagnosed,static line=>line.StartsWith("db.AssignRelations(",StringComparison.Ordinal));
    }


    [Fact,Trait("Category","Unit")]
    public void PartialRelationAssignmentsAndTableRowOperationsCompile(){
        var(compiler,analyzer)=Analyze("""
            public static void Write(Shop db,global::System.Collections.Generic.IEnumerable<Item> query,global::System.Collections.Generic.List<Item> list,Item[] array){
                db.Relations=db.Relations.Union([new Item(1,"a")]);
                db.Relations=db.Relations.Where(static row=>row.Key>0).Except(array).Intersect(list);
                db.Relations=new(query);
                db.Relations=[..query];
                db.Relations=[new Item(2,"b")];
                db.Relations += [new(4,"a")];
                db.Relations -= list;
                db.Relations &= query;
                db.Items.Insert(new Item(3,"c"));
                db.Items[3]=new Item(3,"d");
                db.Items.Delete(3);
                _=db.Items.Where(static row=>row.Key>0);
            }
            public static void InTransaction(Shop db,Item[] rows){
                using var tx=db.BeginTransaction();
                tx.Relations=tx.Relations.Union(rows);
                tx.Relations=new(rows);
                tx.Relations += rows;
                tx.Relations -= rows;
                tx.Relations &= rows;
                tx.Commit();
            }
            """);
        Assert.True(compiler.IsEmpty,string.Join(global::System.Environment.NewLine,compiler));
        Assert.True(analyzer.IsEmpty,string.Join(global::System.Environment.NewLine,analyzer));
    }

    [Fact,Trait("Category","Unit")]
    public void TableAssignmentsFailEvenWhenExistingDeclarationsHaveSetters(){
        var(compiler,analyzer)=Analyze("""
            public static void Write(Shop db,Item[] rows){
                db.Items=db.Items.Where(static row=>row.Key>0);
                (db.Items,db.Relations)=(db.Items.Union(rows),db.Relations.Union(rows));
            }
            public static void Write(Shop.TypedTransaction tx,Item[] rows){
                tx.Items += rows;
            }
            public static void Write(Shop.ITransaction tx,Item[] rows){
                tx.Items=[..rows];
            }
            """);
        Assert.Equal(2,compiler.Length);
        Assert.All(compiler,static diagnostic=>Assert.Equal("CS0200",diagnostic.Id));
        Assert.Equal(2,analyzer.Length);
        Assert.All(analyzer,static diagnostic=>Assert.Equal("SDB008",diagnostic.Id));
    }

    [Fact,Trait("Category","Unit")]
    public void WritingToATableExpressionIsAnError(){
        var(compiler,analyzer)=Analyze("""
            public static void Write(Shop db,Item item,Item[] rows){
                db.Items.Union(rows).Insert(item);
                (db.Items+rows).Insert(item);
                db.Items.Where(static row=>row.Key>0)[1]=item;
                new global::Seamless.Database.Table<int,Item>(rows).Delete(1);
                ((global::Seamless.Database.Table<int,Item>)rows).Delete(1);
                var expression=db.Items.Except(rows);
                expression.Insert(item);
            }
            """);
        Assert.True(compiler.IsEmpty,string.Join(global::System.Environment.NewLine,compiler));
        // 変数に入れた式は実行時に見分ける(書き込むと例外)。
        Assert.Equal(5,analyzer.Count(static diagnostic=>diagnostic.Id=="SDB004"));
    }

    [Fact,Trait("Category","Unit")]
    public void RowOperationsOnATableExpressionAreErrors(){
        var(compiler,analyzer)=Analyze("""
            public static void Write(Shop db,Item item,Item[] rows){
                db.Items.Where(static row=>row.Key>0).Insert(item);
                db.Items.Union(rows).InsertRange(rows);
                db.Items.Except(rows).Delete(1);
                db.Items.Intersect(rows).DeleteRange([1]);
                db.Items.Where(static row=>row.Key>0).DeleteAll();
                db.Items.Where(static row=>row.Key>0).UpdateRange([1],static row=>row);
            }
            """);
        Assert.True(compiler.IsEmpty,string.Join(global::System.Environment.NewLine,compiler));
        Assert.Equal(6,analyzer.Count(static diagnostic=>diagnostic.Id=="SDB004"));
    }

    [Fact,Trait("Category","Unit")]
    public void RelationRejectsRowWritesAndInPlaceSetMutationAtCompileTime(){
        var(compiler,analyzer)=Analyze("""
            public static void Write(Shop db,Item item,Item[] rows){
                db.Relations.Insert(item);
                db.Relations.InsertRange(rows);
                db.Relations.Delete(item.Key);
                db.Relations.DeleteRange([item.Key]);
                db.Relations.DeleteAll();
                db.Relations.Truncate();
                db.Relations.Update(item.Key,static row=>row);
                db.Relations.UpdateRange([item.Key],static row=>row);
                db.Relations.Merge(item.Key,_=>item,static row=>row);
                db.Relations.UnionWith(rows);
                db.Relations[item.Key]=item;
                global::Seamless.Database.Table<int,Item> table=db.Relations;
            }
            public static void Write(Shop.TypedTransaction tx,Item item){
                tx.Relations.Insert(item);
                tx.Relations[item.Key]=item;
            }
            """);
        Assert.Equal(14,compiler.Length);
        Assert.Equal(11,compiler.Count(static diagnostic=>diagnostic.Id=="CS1061"));
        Assert.Equal(2,compiler.Count(static diagnostic=>diagnostic.Id=="CS0200"));
        Assert.Single(compiler,static diagnostic=>diagnostic.Id=="CS0029");
        Assert.Empty(analyzer);
    }

    [Fact,Trait("Category","Unit")]
    public void DatabaseRelationAndTransactionRelationUseTheSameAccessRule(){
        var(compiler,analyzer)=Analyze("""
            public static void Write(Shop db,Item[] rows){
                db.Relations=[..rows];
                using var tx=db.BeginTransaction();
                tx.Relations=tx.Relations.Union(rows);
                tx.Relations=tx.Relations.Union(db.Relations);
                tx.Commit();
            }
            """);
        Assert.True(compiler.IsEmpty,string.Join(global::System.Environment.NewLine,compiler));
        Assert.Equal("SDB005",Assert.Single(analyzer).Id);
    }

    [Fact,Trait("Category","Unit")]
    public void UsingADatabaseTableWhileATransactionIsOpenIsAnError(){
        var(compiler,analyzer)=Analyze("""
            public static void Write(Shop db,Item item,Item[] rows){
                db.Items.Insert(item);
                using(var tx=db.BeginTransaction()){
                    db.Items.Insert(item);
                    db.Items += rows;
                    tx.Relations=tx.Relations.Union(db.Items);
                    global::System.Action later=()=>db.Items.Insert(item);
                    tx.Commit();
                }
                db.Items=db.Items.Union(rows);
            }
            public static async global::System.Threading.Tasks.Task Read(Shop db){
                await using var read=await db.BeginReadOnlyTransactionAsync();
                _=db.Items.LongCount;
            }
            """);
        Assert.True(compiler.IsEmpty,string.Join(global::System.Environment.NewLine,compiler));
        // 範囲の外とラムダの中は対象外(ラムダは後で別の流れで動きうるので、実行時の例外で守る)。
        Assert.Equal(4,analyzer.Count(static diagnostic=>diagnostic.Id=="SDB005"));
    }
}
