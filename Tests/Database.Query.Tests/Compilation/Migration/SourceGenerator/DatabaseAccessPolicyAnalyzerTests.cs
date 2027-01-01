using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Seamless.Database.Generator;

namespace Test.SourceGenerator;

public sealed class DatabaseAccessPolicyAnalyzerTests{
    [Fact,Trait("Category","Unit")]
    public async Task ReportsParallelOperationsThatShareATransactionOrLock(){
        var diagnostics=await Analyze("""
            public static async Task SharedTransaction(Shop.TypedTransaction tx){
                var alias=tx;
                await Task.WhenAll(Task.Run(()=>tx.Items.Count),Task.Run(()=>alias.Other.Count));
            }

            public static async Task SharedLock(Shop db){
                var first=Task.Run(()=>db.Items.Count);
                var second=Task.Run(()=>db.Other.Count);
                await first;
                await second;
            }

            public static async Task Sequential(Shop.TypedTransaction tx){
                var first=Task.Run(()=>tx.Items.Count);
                await first;
                var second=Task.Run(()=>tx.Other.Count);
                await second;
            }

            public static async Task WaitedInFinally(Shop.TypedTransaction tx,bool trace){
                var first=Task.Run(()=>tx.Items.Count);
                try{_ = trace;}
                finally{
                    await first;
                    if(trace){Console.WriteLine("complete");}
                }
                var second=Task.Run(()=>tx.Other.Count);
                await second;
            }

            public static void ExplicitParallelLoop(Shop.TypedTransaction tx)=>
                Parallel.For(0,2,index=>{_ = tx.Items.Count;});

            public static async Task SharedArray(Shop.TypedTransaction tx){
                var operations=new[]{Task.Run(()=>tx.Items.Count),Task.Run(()=>tx.Other.Count)};
                await Task.WhenAll(operations);
            }

            public static Task Independent(Shop.TypedTransaction left,Shop.TypedTransaction right)=>
                Task.WhenAll(Task.Run(()=>left.Items.Count),Task.Run(()=>right.Items.Count));

            public static Task IndependentStarts(Shop db){
                using var left=db.BeginTransaction();
                using var right=db.BeginTransaction();
                return Task.WhenAll(Task.Run(()=>left.Items.Count),Task.Run(()=>right.Items.Count));
            }

            public static Task NonDatabaseWork(int value)=>Task.WhenAll(Task.Run(()=>value+1),Task.Run(()=>value-1));

            public static Task IndependentAsyncStarts(Shop db){
                return Task.WhenAll(Task.Run(Write),Task.Run(Write));
                async Task Write(){
                    await using var tx=await db.BeginTransactionAsync();
                    _=tx.Items.Count;
                }
            }
            """);
        Assert.Equal(4,diagnostics.Length);
        Assert.All(diagnostics,diagnostic=>Assert.Equal("SDB009",diagnostic.Id));
        Assert.Contains(diagnostics,diagnostic=>diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan).StartsWith("Task.WhenAll",StringComparison.Ordinal));
    }

    [Fact,Trait("Category","Unit")]
    public async Task ReportsEscapingDatabaseHandlesAndAllowsMaterializedValues(){
        var diagnostics=await Analyze("""
            public static void Escape(Shop db,Shop.TypedTransaction tx){
                GC.KeepAlive(db);
                GC.KeepAlive(tx.Items);
                object alias=db.Other;
                GC.KeepAlive(alias);
                Func<int> read=()=>tx.Other.Count;
                GC.KeepAlive(read);
                Func<Shop.Reader> open=()=>db.BeginRead();
                GC.KeepAlive(open);
                GC.KeepAlive((db,42));
                GC.KeepAlive(new { Table=tx.Items });
                int GetCount()=>db.Items.Count;
                GC.KeepAlive((Func<int>)GetCount);
                GC.KeepAlive((Action)tx.Rollback);
                object assigned;
                assigned=db.Items;
                GC.KeepAlive(assigned);
                var rows=global::System.Linq.Enumerable.Where(db.Items,item=>item.Key>0);
                GC.KeepAlive(rows);
            }

            public static void Allowed(Shop db){
                var count=db.Items.Count;
                GC.KeepAlive(count);
                GC.KeepAlive(db.Other.Count);
                GC.KeepAlive((Func<int>)(()=>count));
                GC.KeepAlive((Shop?)null);
                GC.KeepAlive(global::System.Linq.Enumerable.ToArray(db.Items));
                ReadCount(db);
            }

            private static int ReadCount(Shop db)=>db.Items.Count;
            """);
        Assert.Equal(11,diagnostics.Length);
        Assert.All(diagnostics,diagnostic=>Assert.Equal("SDB010",diagnostic.Id));
    }

    [Fact,Trait("Category","Unit")]
    public async Task BuiltInOperationsAcceptOnlyTheirDatabaseInputs(){
        var diagnostics=await Analyze("""
            public static void UseBuiltIn(Shop db,Shop.TypedTransaction tx,Shop.IReader reader){
                var match=tx.Items.SearchFullText("name","term",FullTextMatch.Exact);
                GC.KeepAlive(global::System.Linq.Enumerable.ToArray(match));
                GC.KeepAlive(match);
                var joined=global::System.Linq.Enumerable.Join(db.Items,db.Other,a=>a.Key,b=>b.Key,(a,b)=>a.Key);
                _=global::System.Linq.Enumerable.RightJoin(db.Items,db.Other,a=>a.Key,b=>b.Key,(a,b)=>b.Key);
                GC.KeepAlive(global::System.Linq.Enumerable.ToArray(joined));
                GC.KeepAlive(joined);
                _=global::Seamless.Linq.Set.Union(reader.Items,reader.Other);
                _=global::System.Linq.Enumerable.Union(db.Items,db.Other);
                _=global::Seamless.Linq.Set.Intersect(reader.Items,reader.Other);
                _=global::Seamless.Linq.Set.Except(reader.Items,reader.Other);
                _=global::System.Linq.Enumerable.Intersect(db.Items,db.Other);
                _=global::System.Linq.Enumerable.Except(db.Items,db.Other);
                _=global::System.Linq.Enumerable.Where(new[]{1},value=>db.Items.Count==value);
                _=global::Seamless.Linq.Set.Where(global::Seamless.Linq.Set.Of(1),value=>db.Items.Count==value);

                var filtered=global::Seamless.Linq.Set.Where(reader.Items,item=>item.Key>
                    global::Seamless.Database.SqlServer.Functions.AggregateFunctions.Avg(
                        global::System.Linq.Enumerable.Select(reader.Other,item=>(int?)item.Key)));
                GC.KeepAlive(filtered);

                var projected=global::Seamless.Database.SqlServer.Functions.SqlProjection.ProjectRows(reader.Items,item=>item.Key);
                var pairs=global::Seamless.Database.SqlServer.Functions.SqlRecursiveCte.CrossJoin(reader.Items,()=>reader.Other);
                GC.KeepAlive(projected);
                GC.KeepAlive(pairs);
                var result=ResultSet.Of([],global::System.Linq.Enumerable.Select(reader.Items,item=>item.Key)).WithSqlTop(1);
                GC.KeepAlive(result);
            }

            public static void RejectExtensionCallback(Shop db){
                _=new[]{1}.Where(value=>db.Items.Count==value);
            }
            """);
        Assert.Equal(9,diagnostics.Length);
        Assert.All(diagnostics,diagnostic=>Assert.Equal("SDB010",diagnostic.Id));
    }

    [Fact,Trait("Category","Unit")]
    public async Task ProcedureStatementsMayReadTheReaderBeforeTheyReturn(){
        var diagnostics=await Analyze("""
            public static int Allowed(Shop.IReader reader,IProcedureExecution sql){
                var total=0;
                sql.Assign(global::System.Linq.Enumerable.Select(reader.Items,item=>item.Key),key=>total=key);
                if(reader.Items.Count==total){
                    sql.Write(ResultSet.Of([],global::System.Linq.Enumerable.Select(reader.Items,item=>item.Key)).WithSqlTop(1));
                }
                sql.Insert("dbo","Other",["Key"],global::System.Linq.Enumerable.Select(reader.Items,item=>item.Key));
                sql.Write(ResultSet.Of([],global::System.Linq.Enumerable.Concat(
                    global::System.Linq.Enumerable.Select(reader.Items,item=>item.Key),
                    global::System.Linq.Enumerable.Select(reader.Items,item=>reader.Other.Count))));
                sql.DeleteWhere<Item>("dbo","Items",item=>reader.Other.Count==item.Key);
                return total;
            }
            public static int Rejected(Shop.IReader reader,IProcedureExecution sql)=>
                sql.Execute("dbo","next",(null,reader.Items));
            """);
        Assert.Equal("SDB010",Assert.Single(diagnostics).Id);
    }

    [Fact,Trait("Category","Unit")]
    public async Task SqlSubqueriesMayReadTheReaderOnlyInsideOneQuery(){
        var diagnostics=await Analyze("""
            public static global::Seamless.Collections.ISet<int> Allowed(Shop.IReader reader)=>
                global::Seamless.Database.SqlServer.Functions.SqlProjection.ProjectRows(new int[]{0}
                    .Where(x=>global::Seamless.Database.SqlServer.Functions.SqlSubquery.Scalar<int?>(
                        global::System.Linq.Enumerable.Select(reader.Items,item=>(int?)item.Key))==1)
                    .Select(x=>global::Seamless.Database.SqlServer.Functions.AggregateFunctions.Max(
                        global::System.Linq.Enumerable.Select(reader.Other,item=>(int?)item.Key))??0),row=>row);

            public static bool AllowedExists(Shop.IReader reader)=>global::System.Linq.Enumerable.Any(
                new int[]{0}.Where(x=>global::System.Linq.Enumerable.Any(reader.Items)));

            public static global::Seamless.Collections.ISet<int> AllowedCrossJoin(Shop.IReader reader)=>
                global::Seamless.Database.SqlServer.Functions.SqlProjection.ProjectRows(global::Seamless.Linq.Set.JoinPairs(
                    global::Seamless.Linq.Set.SelectMany(reader.Items,left=>global::Seamless.Linq.Set.Select(reader.Other,right=>(left,right))),
                    reader.Items,pair=>pair.right.Key,item=>item.Key),row=>row.Item2.Key);

            public static void Rejected(Shop.IReader reader){
                var rows=new int[]{0}.Where(x=>global::System.Linq.Enumerable.Any(reader.Items));
                GC.KeepAlive(new int[]{0}.Select(x=>reader.Items.Count));
            }
            """);
        Assert.All(diagnostics,item=>Assert.Equal("SDB010",item.Id));
        Assert.Equal(["x=>global::System.Linq.Enumerable.Any(reader.Items)","new int[]{0}.Select(x=>reader.Items.Count)","x=>reader.Items.Count"],
            diagnostics.OrderBy(item=>item.Location.SourceSpan.Start)
                .Select(item=>item.Location.SourceTree!.GetText().ToString(item.Location.SourceSpan)));
    }

    // ビュー・表を返す関数の本体がそのまま返す並びは、射影や条件の中で同じ読み取り口を使ってよい。
    [Fact,Trait("Category","Unit")]
    public async Task ReturnedRowsOfViewsAndTableFunctionsMayReadTheReader(){
        var diagnostics=await Analyze("""
            extension(Shop.IReader reader){
                public global::System.Collections.Generic.IEnumerable<Item> Counted=>
                    global::System.Linq.Enumerable.Select(reader.Items,item=>new Item(reader.Other.Count));
                public global::System.Collections.Generic.IEnumerable<Item> Filtered=>
                    global::System.Linq.Enumerable.Select(global::System.Linq.Enumerable.Where(reader.Counted,
                        item=>global::System.Linq.Enumerable.Any(reader.Other)),item=>item);
                public global::System.Collections.Generic.IEnumerable<Item> Both=>global::System.Linq.Enumerable.Concat(
                    global::System.Linq.Enumerable.Select(reader.Items,item=>new Item(reader.Items.Count)),
                    global::System.Linq.Enumerable.Select(reader.Items,item=>new Item(reader.Other.Count)));
                public global::System.Collections.Generic.IEnumerable<Item> Pairs=>global::System.Linq.Enumerable.Select(
                    global::System.Linq.Enumerable.SelectMany(reader.Counted,left=>global::System.Linq.Enumerable.Where(
                        global::System.Linq.Enumerable.Select(reader.Other,right=>(left,right)),pair=>reader.Items.Count>pair.right.Key)),
                    pair=>pair.left);
                public global::System.Collections.Generic.IEnumerable<Item> Joined=>global::System.Linq.Enumerable.Join(reader.Counted,
                    global::System.Linq.Enumerable.Where(reader.Counted,item=>reader.Other.Count>0),left=>left.Key,right=>right.Key,(left,right)=>right);
                public global::System.Collections.Generic.IEnumerable<Item> Matched=>global::System.Linq.Enumerable.Select(
                    global::Seamless.Linq.Set.JoinPairs(reader.Items,reader.Other,left=>left.Key+reader.Other.Count,right=>right.Key+reader.Items.Count),pair=>pair.Item1);
                public global::Seamless.Collections.ISet<Item> Grouped=>global::Seamless.Linq.Set.Select(
                    global::Seamless.Linq.Set.GroupBy(reader.Items,item=>reader.Other.Count),group=>new Item(
                        global::System.Linq.Enumerable.Max(global::System.Linq.Enumerable.Select(group,item=>reader.Items.Count))));
                public global::Seamless.Collections.ISet<Item> Unique=>global::Seamless.Linq.Set.Distinct(
                    global::System.Linq.Enumerable.Select(reader.Counted,item=>new Item(reader.Other.Count)));
                public global::Seamless.Collections.ISet<Item> Merged=>global::Seamless.Linq.Set.Union(
                    global::Seamless.Linq.Set.Select(reader.Items,item=>new Item(reader.Items.Count)),
                    global::Seamless.Linq.Set.Select(reader.Items,item=>new Item(reader.Other.Count)));
                public global::System.Collections.Generic.IEnumerable<Item> Find(bool all){
                    if(all){return reader.Items;}
                    return global::System.Linq.Enumerable.Select(reader.Items,item=>new Item(reader.Other.Count));
                }
            }
            """);
        Assert.Empty(diagnostics);
    }

    // 並びを変数に入れる、別の API へ渡す、ラムダから返す、ビューでない所から返すのは、今までどおり許さない。
    [Fact,Trait("Category","Unit")]
    public async Task OnlyRowsReturnedByTheMemberItselfMayReadTheReader(){
        var diagnostics=await Analyze("""
            public static global::System.Collections.Generic.IEnumerable<Item> NotAView(Shop.IReader reader)=>
                global::System.Linq.Enumerable.Select(reader.Items,item=>new Item(reader.Items.Count+1));
            extension(Shop.IReader reader){
                public global::System.Collections.Generic.IEnumerable<int> Values=>
                    global::System.Linq.Enumerable.Select(reader.Items,item=>reader.Items.Count+2);
                public global::System.Collections.Generic.IEnumerable<Item> Kept{get{
                    var rows=global::System.Linq.Enumerable.Select(reader.Items,item=>new Item(reader.Items.Count+3));
                    return rows;
                }}
                public global::System.Collections.Generic.IEnumerable<Item> Passed=>global::System.Linq.Enumerable.Empty<Item>()
                    .Append(new Item(string.Join(",",global::System.Linq.Enumerable.Select(new[]{1},item=>reader.Items.Count+4)).Length));
                public global::System.Collections.Generic.IEnumerable<Item> Deferred{get{
                    Func<global::System.Collections.Generic.IEnumerable<Item>> read=()=>
                        global::System.Linq.Enumerable.Select(new[]{1},item=>new Item(reader.Items.Count+5));
                    return read();
                }}
                public global::System.Collections.Generic.IEnumerable<Item> Grouped{get{
                    var groups=global::System.Linq.Enumerable.GroupBy(reader.Items,item=>reader.Items.Count+6);
                    return global::System.Linq.Enumerable.Select(groups,group=>new Item(group.Key));
                }}
                public global::System.Collections.Generic.IEnumerable<Item> Largest{get{
                    var largest=global::System.Linq.Enumerable.Max(
                        global::System.Linq.Enumerable.Select(new[]{1},item=>global::System.Linq.Enumerable.Take(reader.Items,reader.Items.Count+7)))!;
                    return largest;
                }}
            }
            """);
        Assert.All(diagnostics,item=>Assert.Equal("SDB010",item.Id));
        var rejected=diagnostics.Select(item=>item.Location.SourceTree!.GetText().ToString(item.Location.SourceSpan)).ToArray();
        foreach(var number in Enumerable.Range(1,7)){
            Assert.Contains(rejected,text=>text.StartsWith("item=>",StringComparison.Ordinal)&&text.Contains("Count+"+number,StringComparison.Ordinal));
        }
    }

    // 再帰の部品は、基底・変わらない入力・1回分の式を同じ問い合わせの中で読むだけなので、DB の集合を渡してよい。
    [Fact,Trait("Category","Unit")]
    public async Task RecursiveAcceptsReaderSetsAndStepCapturingTheReader(){
        var diagnostics=await Analyze("""
            public static void UseRecursive(Shop.IReader reader){
                _=global::Seamless.Linq.Set.Recursive(reader.Items,reader.Other,
                    static (delta,input)=>global::System.Linq.Enumerable.Join(delta,input,a=>a.Key,b=>b.Key,(a,b)=>a));
                _=global::Seamless.Linq.Set.Recursive(reader.Items,
                    delta=>global::System.Linq.Enumerable.Join(delta,reader.Other,a=>a.Key,b=>b.Key,(a,b)=>a));
            }
            """);
        Assert.Empty(diagnostics);
    }

    [Fact,Trait("Category","Unit")]
    public async Task SetOperatorsAcceptOnlyTheirInputSequences(){
        var diagnostics=await Analyze("""
            public static void Read(Shop.IReader reader,Shop.TypedTransaction tx){
                _=global::Seamless.Linq.Set.Distinct(reader.Items);
                _=global::Seamless.Linq.Set.DefaultIfEmpty(reader.Items);
                _=global::Seamless.Linq.Set.DefaultIfEmpty(reader.Items,new Item(0));
                _=global::Seamless.Linq.Set.CountBy(reader.Items,row=>row.Key);
                _=global::Seamless.Linq.Set.LeftJoin(reader.Items,reader.Other,a=>a.Key,b=>b.Key,(a,b)=>a);
                _=global::Seamless.Linq.Set.RightJoin(reader.Items,reader.Other,a=>a.Key,b=>b.Key,(a,b)=>b);
                var keys=global::Seamless.Linq.Set.Select(reader.Other,row=>row.Key);
                _=global::Seamless.Linq.Set.IntersectBy(first:reader.Items,second:keys,keySelector:row=>row.Key);
                _=global::Seamless.Linq.Set.ExceptBy(second:keys,first:reader.Items,keySelector:row=>row.Key);
                var pending=global::Seamless.Linq.Set.Distinct(reader.Items);
                GC.KeepAlive(global::System.Linq.Enumerable.ToArray(pending));
                GC.KeepAlive(reader);
                GC.KeepAlive(pending);
                GC.KeepAlive((Action)tx.Rollback);
                GC.KeepAlive((Func<int>)(()=>tx.Items.Count));
                _=global::Seamless.Linq.Set.CountBy(reader.Items,row=>tx.Items.Count+row.Key);
                _=global::Seamless.Linq.Set.LeftJoin(reader.Items,reader.Other,a=>a.Key,b=>b.Key,(a,b)=>tx.Other.Count);
                _=global::Seamless.Linq.Set.ExceptBy(reader.Items,keys,row=>tx.Items.Count);
            }
            """);
        var rejected=diagnostics.OrderBy(item=>item.Location.SourceSpan.Start)
            .Select(item=>item.Location.SourceTree!.GetText().ToString(item.Location.SourceSpan)).ToArray();
        Assert.Equal(new[]{"reader","pending","(Action)tx.Rollback","(Func<int>)(()=>tx.Items.Count)",
            "row=>tx.Items.Count+row.Key","(a,b)=>tx.Other.Count","row=>tx.Items.Count"},rejected);
        Assert.All(diagnostics,item=>Assert.Equal("SDB010",item.Id));
    }
    private static async Task<Diagnostic[]> Analyze(string methods){
        var source=$$"""
            using System;
            using System.Linq;
            using System.Threading.Tasks;
            using Seamless.Database;
            namespace Sample{
                internal static class DatabaseGenerator;
                public readonly partial record struct Item(int Key):global::Seamless.Collections.IRecord<int>;
                public sealed partial class Shop(DatabaseContainerOptions options):DatabaseContainer(options){
                    public partial Table<int,Item> Items { get; }
                    public partial Table<int,Item> Other { get; }
                }
                public static class Use{
                    {{methods}}
                }
            }
            """;
        var compilation=GeneratorTestHelpers.CreateCompilation([("DatabaseAccessPolicy.cs",source)]);
        GeneratorTestHelpers.CreateDatabaseDriver().RunGeneratorsAndUpdateCompilation(compilation,out var output,out _);
        var compilerErrors=new List<Diagnostic>();
        foreach(var diagnostic in output.GetDiagnostics()){
            if(diagnostic.Severity==DiagnosticSeverity.Error){compilerErrors.Add(diagnostic);}
        }
        Assert.True(compilerErrors.Count==0,string.Join(Environment.NewLine,compilerErrors));
        var analysis=new CompilationWithAnalyzers(output,[new DatabaseAccessPolicyAnalyzer()],(AnalyzerOptions?)null);
        var diagnostics=await analysis.GetAnalyzerDiagnosticsAsync();
        Assert.All(diagnostics,diagnostic=>Assert.Equal(DiagnosticSeverity.Error,diagnostic.Severity));
        return diagnostics.ToArray();
    }
}
