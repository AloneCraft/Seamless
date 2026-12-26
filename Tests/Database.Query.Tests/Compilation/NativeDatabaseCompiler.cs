using System.Collections;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Data.SqlClient;
using Seamless.Database;
using Seamless.Database.Compilation;

namespace Database.Compilation.Tests;

public sealed class NativeDatabaseCompiler{
    internal const string Source="""
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using Seamless.Database;
        public readonly record struct Item(int Id,string Name,long Amount);
        public readonly record struct Key(int Id);
        public sealed class Shop(DatabaseContainerOptions options):DatabaseContainer(options){
            public Table<Key,Item>Items=>this.Table<Key,Item>(row=>new Key(row.Id));
            public IEnumerable<Item>Find(long minimum)=>this.Items.Where(row=>row.Amount>=minimum).OrderBy(row=>row.Id).Take(5);
            public long Total()=>this.Items.Sum(row=>row.Amount);
            public IEnumerable<Item>Unsupported()=>this.Items.Where(row=>System.IO.File.Exists(row.Name));
        }
        """;

    [Fact]public void Analyze(){
        var snapshot=NativeCompilationSnapshot.Create("fixture-v1",[new("Shop.cs",Source)]);
        var result=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(snapshot,"Shop");
        Assert.Empty(result.Diagnostics.Where(d=>d.Severity==NativeDiagnosticSeverity.CompilationError));
        var table=Assert.Single(result.Database.Tables);
        Assert.Equal("Items",table.Name);
        Assert.Equal("Id",Assert.Single(table.PrimaryKey));
        Assert.Equal(3,table.Columns.Length);
        Assert.Contains(result.Database.Queries,q=>q.Name=="Find");
        Assert.Contains(result.Diagnostics,d=>d.ObjectName=="dbo.Unsupported"&&d.Code=="NATIVE_UNSUPPORTED_CALL");
        Assert.DoesNotContain(result.Database.Queries,q=>q.Name=="Unsupported");
        var changed=NativeCompilationSnapshot.Create("fixture-v1",[new("Shop.cs",Source.Replace("Take(5)","Take(3)"))]);
        Assert.NotEqual(snapshot.Fingerprint,changed.Fingerprint);
        {
            var unrelated="""
                public sealed class other(Seamless.Database.DatabaseContainer database):Seamless.Database.DatabaseSchema(database){
                    public Seamless.Database.Table<Key,Item>Other=>this.Table<Key,Item>(row=>new Key(row.Id));
                }
                """;
            var multiple=NativeCompilationSnapshot.Create("multiple",[new("Shop.cs",Source),new("Unrelated.cs",unrelated)]);
            var selected=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(multiple,"Shop");
            Assert.Empty(selected.Diagnostics.Where(d=>d.Severity==NativeDiagnosticSeverity.CompilationError));
            Assert.Equal("Items",Assert.Single(selected.Database.Tables).Name);
        }
    }

    [Fact]public void GenerateSql(){
        var snapshot=NativeCompilationSnapshot.Create("fixture-v1",[new("Shop.cs",Source)]);
        var model=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(snapshot,"Shop").Database;
        var server=new VendorSqlGenerator().Generate(model,SqlVendor.SqlServer);
        var mysql=new VendorSqlGenerator().Generate(model,SqlVendor.MySql);
        Assert.Contains("CREATE TABLE [dbo].[Items]",server.SchemaSql);
        Assert.Contains("PRIMARY KEY",server.SchemaSql);
        Assert.Contains("CREATE TABLE `Items`",mysql.SchemaSql);
        var query=Assert.Single(server.Queries.Where(q=>q.Name=="Find"));
        Assert.Contains("TOP (5)",query.Sql);
        Assert.Contains("@minimum",query.Sql);
        Assert.Contains("ORDER BY",query.Sql);
        Assert.Contains("LIMIT 5",Assert.Single(mysql.Queries.Where(q=>q.Name=="Find")).Sql);
        Assert.Contains("SUM",Assert.Single(mysql.Queries.Where(q=>q.Name=="Total")).Sql);
        Assert.Contains("\"Kind\":\"Filter\"",System.Text.Json.JsonSerializer.Serialize(model));
    }
    // 行の重なりの試験で使う表と、ビュー・表を返す関数。Sql は、書き出した SQL Server の定義の AS より後ろ。
    private const string Customers="[dbo].[Customers]";
    private const string Orders="[dbo].[Orders]";
    private const string Joined="[dbo].[Customers] AS t1 INNER JOIN [dbo].[Orders] AS t2 ON t1.[Id] = t2.[CustomerId]";
    private static readonly (string Name,string Type,string Body,string Sql)[] rowViews=[
        // IEnumerable<行>:重なりを残す。静的に書いた形と、拡張メソッドで書いた形。
        ("Bag","IEnumerable<City>","Enumerable.Select(q.Customers,x=>new City(x.Name))",$"SELECT [Name] AS [Value] FROM {Customers}"),
        ("BagExtension","IEnumerable<City>","q.Customers.AsEnumerable().Where(x=>x.Id>1).Select(x=>new City(x.Name))",$"SELECT [Name] AS [Value] FROM {Customers} WHERE ([Id] > 1)"),
        ("BagFiltered","IEnumerable<City>","Enumerable.Select(q.Customers.Where(x=>x.Id>1),x=>new City(x.Name))",$"SELECT [Name] AS [Value] FROM {Customers} WHERE ([Id] > 1)"),
        ("BagJoined","IEnumerable<City>","Enumerable.Select(q.Customers.JoinPairs(q.Orders,l=>l.Id,r=>r.CustomerId),x=>new City(x.Item1.Name))",$"SELECT t1.[Name] AS [Value] FROM {Joined}"),
        ("BagLeftJoined","IEnumerable<Pair>","Enumerable.Select(q.Customers.LeftJoinPairs(q.Orders,l=>l.Id,r=>r.CustomerId),x=>new Pair(x.Item1.Name,x.Item2?.Name))",""),
        ("BagCrossed","IEnumerable<City>","Enumerable.Select(q.Customers.SelectMany(l=>q.Orders.Select(r=>(l,r))),x=>new City(x.Item1.Name))",""),
        ("BagGrouped","IEnumerable<Number>","Enumerable.Select(q.Customers.GroupBy(x=>x.Name),g=>{var f=Enumerable.First(g);return new Number(Enumerable.Count(g));})",$"SELECT COUNT(*) AS [Count] FROM {Customers} GROUP BY [Name]"),
        ("BagSingle","IEnumerable<Number>","Enumerable.Select(Set.Of(0),u=>new Number(Enumerable.Count(q.Customers)))",""),
        // 選んだ列の組に条件を付けて数える。
        ("CountedRows","IEnumerable<Number>","Enumerable.Select(Set.Of(0),u=>new Number(Enumerable.Count(Enumerable.Select(q.Customers,x=>new City(x.Name)),y=>y.Value!=null)))",""),
        ("CountedPairs","IEnumerable<Number>","Enumerable.Select(Set.Of(0),u=>new Number(Enumerable.Count(Enumerable.Select(q.Customers,x=>new Named(x.Name,x.Id)),y=>y.Name!=null&&y.Id>1)))",""),
        ("CountedValues","IEnumerable<Number>","Enumerable.Select(Set.Of(0),u=>new Number(Enumerable.Count(Enumerable.Select(q.Customers,x=>x.Name),v=>v!=null)))",""),
        // まとめた組の数。組ごとの行の数ではない。
        ("CountedGroups","IEnumerable<Number>","Enumerable.Select(Set.Of(0),u=>new Number(Enumerable.Count(q.Customers.GroupBy(x=>x.Name))))",$"SELECT (SELECT COUNT(*) AS [Value] FROM (SELECT 1 AS [Value] FROM {Customers} GROUP BY [Name]) AS q1) AS [Count]"),
        ("CountedChosenGroups","IEnumerable<Number>","Enumerable.Select(Set.Of(0),u=>new Number(Enumerable.Count(Enumerable.Select(q.Customers.GroupBy(x=>x.Name),g=>{var f=Enumerable.First(g);return new City(f.Name);}))))",$"SELECT (SELECT COUNT(*) AS [Value] FROM (SELECT 1 AS [Value] FROM {Customers} GROUP BY [Name]) AS q1) AS [Count]"),
        ("BagTop","IEnumerable<City>","Enumerable.Select(SqlTop.Take(q.Customers,3,(x=>x.Id,true,null)),x=>new City(x.Name))",$"SELECT TOP (3) [Name] AS [Value] FROM {Customers} AS q ORDER BY q.[Id] DESC"),
        // Enumerable.Concat は UNION ALL。
        ("All","IEnumerable<City>","Enumerable.Concat(Enumerable.Select(q.Customers,x=>new City(x.Name)),Enumerable.Select(q.Orders,x=>new City(x.Name)))",
            $"SELECT [Name] AS [Value] FROM {Customers} UNION ALL SELECT [Name] AS [Value] FROM {Orders}"),
        ("AllThree","IEnumerable<City>","Enumerable.Concat(Enumerable.Concat(q.Bag,Enumerable.Select(q.Orders,x=>new City(x.Name))),q.BagFiltered)",
            $"SELECT [Value] FROM (SELECT [Name] AS [Value] FROM {Customers} UNION ALL SELECT [Name] AS [Value] FROM {Orders}) AS q UNION ALL SELECT [Name] AS [Value] FROM {Customers} WHERE ([Id] > 1)"),
        ("AllThreeRight","IEnumerable<City>","q.Bag.Concat(q.BagJoined.Concat(q.BagFiltered))",
            $"SELECT [Name] AS [Value] FROM {Customers} UNION ALL SELECT t1.[Name] AS [Value] FROM {Joined} UNION ALL SELECT [Name] AS [Value] FROM {Customers} WHERE ([Id] > 1)"),
        ("AllMixed","IEnumerable<City>","q.Bag.Concat(q.United)",
            $"SELECT [Name] AS [Value] FROM {Customers} UNION ALL SELECT [Value] FROM (SELECT [Name] AS [Value] FROM {Customers} UNION SELECT [Name] AS [Value] FROM {Orders}) AS q"),
        ("AllTop","IEnumerable<City>","Enumerable.Concat(q.BagTop,q.BagTop)",
            $"SELECT [Value] FROM (SELECT TOP (3) [Name] AS [Value] FROM {Customers} AS q ORDER BY q.[Id] DESC) AS q UNION ALL SELECT [Value] FROM (SELECT TOP (3) [Name] AS [Value] FROM {Customers} AS q ORDER BY q.[Id] DESC) AS q"),
        ("AllDistinct","IEnumerable<City>","Enumerable.Distinct(q.All)",
            $"SELECT DISTINCT [Value] FROM (SELECT [Name] AS [Value] FROM {Customers} UNION ALL SELECT [Name] AS [Value] FROM {Orders}) AS q"),
        // ISet<行>:重ならないと証明できないときだけ DISTINCT を付ける。
        ("Names","ISet<City>","q.Customers.Select(x=>new City(x.Name))",$"SELECT DISTINCT [Name] AS [Value] FROM {Customers}"),
        ("NamesTwice","ISet<City>","q.Customers.Select(x=>new City(x.Name)).Distinct()",$"SELECT DISTINCT [Name] AS [Value] FROM {Customers}"),
        ("Keyed","ISet<Named>","q.Customers.Where(x=>x.Id>1).Select(x=>new Named(x.Name,x.Id))",$"SELECT [Name],[Id] FROM {Customers} WHERE ([Id] > 1)"),
        ("KeyedAgain","ISet<Named>","q.Keyed.Select(x=>new Named(x.Name,x.Id))",$"SELECT [Name],[Id] FROM (SELECT [Name],[Id] FROM {Customers} WHERE ([Id] > 1)) AS q"),
        ("HalfKeyed","ISet<City>","q.Lines.Select(x=>new City(x.Text))","SELECT DISTINCT [Text] AS [Value] FROM [dbo].[Lines]"),
        ("PartKeyed","ISet<Number>","q.Lines.Select(x=>new Number(x.OrderId))","SELECT DISTINCT [OrderId] AS [Count] FROM [dbo].[Lines]"),
        ("BothKeyed","ISet<Two>","q.Lines.Select(x=>new Two(x.Line,x.OrderId))","SELECT [Line] AS [First],[OrderId] AS [Second] FROM [dbo].[Lines]"),
        ("JoinedNames","ISet<City>","q.Customers.JoinPairs(q.Orders,l=>l.Id,r=>r.CustomerId).Select(x=>new City(x.Item1.Name))",$"SELECT DISTINCT t1.[Name] AS [Value] FROM {Joined}"),
        ("Grouped","ISet<Counted>","q.Customers.GroupBy(x=>x.Name).Select(g=>{var f=Enumerable.First(g);return new Counted(f.Name,Enumerable.Count(g));})",$"SELECT [Name],COUNT(*) AS [Count] FROM {Customers} GROUP BY [Name]"),
        ("GroupedCounts","ISet<Number>","q.Customers.GroupBy(x=>x.Name).Select(g=>{var f=Enumerable.First(g);return new Number(Enumerable.Count(g));})",$"SELECT DISTINCT COUNT(*) AS [Count] FROM {Customers} GROUP BY [Name]"),
        ("United","ISet<City>","q.Customers.Select(x=>new City(x.Name)).Union(q.Orders.Select(x=>new City(x.Name)))",
            $"SELECT [Name] AS [Value] FROM {Customers} UNION SELECT [Name] AS [Value] FROM {Orders}"),
        ("UnitedKeys","ISet<Number>","q.Customers.Select(x=>new Named(x.Name,x.Id)).Union(q.Orders.Select(x=>new Named(x.Name,x.Id))).Select(x=>new Number(x.Id))",
            $"SELECT DISTINCT [Id] AS [Count] FROM (SELECT [Name],[Id] FROM {Customers} UNION SELECT [Name],[Id] FROM {Orders}) AS q"),
        ("UnitedLess","ISet<City>","q.Names.Except(q.Orders.Select(x=>new City(x.Name)).Union(q.Lines.Select(x=>new City(x.Text))))",
            $"SELECT [Name] AS [Value] FROM {Customers} EXCEPT SELECT [Value] FROM (SELECT [Name] AS [Value] FROM {Orders} UNION SELECT [Text] AS [Value] FROM [dbo].[Lines]) AS q"),
        ("TopNames","IEnumerable<City>","Enumerable.Distinct(SqlTop.Take(q.Bag,4,(x=>x.Value,false,null)))",
            $"SELECT DISTINCT [Value] FROM (SELECT TOP (4) [Value] FROM (SELECT [Name] AS [Value] FROM {Customers}) AS q ORDER BY q.[Value]) AS q"),
        // ビューがビューを読む。
        ("BagOfBag","IEnumerable<City>","Enumerable.Select(Enumerable.Where(q.Bag,x=>x.Value!=\"A\"),x=>new City(x.Value))",""),
        ("BagOfAll","IEnumerable<City>","q.All.Where(x=>x.Value!=\"A\").Select(x=>new City(x.Value))",""),
        ("BagOfSet","IEnumerable<City>","Enumerable.Select(q.Keyed,x=>new City(x.Name))",""),
        ("BagOfTopNames","IEnumerable<City>","Enumerable.Select(q.TopNames,x=>new City(x.Value))",""),
        // 重なる行のビューの結合と GROUP BY は、System.Linq の静的な書き方になる。
        ("Owners","IEnumerable<Number>","Enumerable.Select(q.Orders,x=>new Number(x.CustomerId))",$"SELECT [CustomerId] AS [Count] FROM {Orders}"),
        ("OwnersJoined","IEnumerable<City>","Enumerable.Select(Enumerable.Join(q.Owners,q.Customers,l=>l.Count,r=>r.Id,(l,r)=>(l,r)),x=>new City(x.Item2.Name))",""),
        ("OwnersLeftJoined","IEnumerable<City>","Enumerable.Select(Enumerable.LeftJoin(q.Customers,Enumerable.Select(q.Owners,x=>(Number?)x),l=>l.Id,r=>r!.Value.Count,(l,r)=>((Customer,Number?))(l,r)),x=>new City(x.Item1.Name))",""),
        ("OwnersCrossed","IEnumerable<City>","Enumerable.Select(Enumerable.SelectMany(q.Owners,l=>Enumerable.Select(Enumerable.AsEnumerable(q.Lines),r=>(l,r))),x=>new City(x.Item2.Text))",""),
        ("OwnersGrouped","IEnumerable<Number>","Enumerable.Select(Enumerable.GroupBy(q.Owners,x=>x.Count),g=>{var f=Enumerable.First(g);return new Number(Enumerable.Count(g));})",""),
        ("OwnersCounted","ISet<Two>","Set.Distinct(Enumerable.Select(Enumerable.GroupBy(q.Owners,x=>x.Count),g=>{var f=Enumerable.First(g);return new Two(f.Count,Enumerable.Count(g));}))",
            $"SELECT [Count] AS [First],COUNT(*) AS [Second] FROM (SELECT [CustomerId] AS [Count] FROM {Orders}) AS q GROUP BY [Count]")
    ];
    private static readonly string RowSource="""
        using System.Collections.Generic;
        using Seamless.Collections;
        using Seamless.Database;
        using Seamless.Database.SqlServer.Functions;
        using Seamless.Linq;
        using System.Linq;
        using Enumerable=System.Linq.Enumerable;
        using Shop.Rows;
        namespace Shop{
            internal static partial class DatabaseGenerator;
            public readonly record struct Customer(int Id,string? Name);
            public readonly record struct Order(int Id,int CustomerId,string? Name);
            public readonly record struct LineKey(int OrderId,int Line);
            public readonly record struct OrderLine(int OrderId,int Line,string? Text);
            public sealed partial class Catalog(DatabaseContainerOptions options):DatabaseContainer(options){
                public Table<int,Customer> Customers=>this.Table<int,Customer>(row=>row.Id);
                public Table<int,Order> Orders=>this.Table<int,Order>(row=>row.Id);
                public Table<LineKey,OrderLine> Lines=>this.Table<LineKey,OrderLine>(row=>new LineKey(row.OrderId,row.Line));
            }
            public static class Queries{
                extension(Catalog.IReader q){
                    //members
                }
            }
            public static class Fixture{
                public static void Load(Catalog database){
                    using var transaction=database.BeginTransaction();
                    foreach(var (id,name) in new (int,string?)[]{(1,"A"),(2,"A"),(3,"B"),(4,null),(5,null),(6,"C")}){transaction.Customers.Insert(new Customer(id,name));}
                    foreach(var (id,customer,name) in new (int,int,string?)[]{(1,1,"A"),(2,1,"D"),(3,3,"D"),(4,6,null)}){transaction.Orders.Insert(new Order(id,customer,name));}
                    foreach(var (order,line,text) in new (int,int,string?)[]{(1,1,"C"),(1,2,"C"),(2,1,"E")}){transaction.Lines.Insert(new OrderLine(order,line,text));}
                    transaction.Commit();
                }
            }
        }
        namespace Shop.Rows{
            public readonly record struct City(string? Value);
            public readonly record struct Named(string? Name,int Id);
            public readonly record struct Pair(string? Left,string? Right);
            public readonly record struct Counted(string? Name,int Count);
            public readonly record struct Number(int Count);
            public readonly record struct Two(int First,int Second);
        }
        """;
    private static readonly string[] rowFunctions=[
        "public IEnumerable<City> BagFrom(int minimum)=>Enumerable.Select(q.Customers.Where(x=>x.Id>=minimum),x=>new City(x.Name));",
        "public IEnumerable<City> AllFrom(int minimum)=>Enumerable.Concat(Enumerable.Select(q.Customers.Where(x=>x.Id>=minimum),x=>new City(x.Name)),Enumerable.Select(q.Orders,x=>new City(x.Name)));",
        "public Seamless.Collections.ISet<City> NamesFrom(int minimum)=>q.Customers.Where(x=>x.Id>=minimum).Select(x=>new City(x.Name));"
    ];
    private static string WithRows(IEnumerable<string> members)=>RowSource.Replace("//members",string.Join("\n",members),StringComparison.Ordinal);
    private static readonly string RowViews=WithRows([..rowViews.Select(static view=>$"public {view.Type.Replace("ISet<","Seamless.Collections.ISet<",StringComparison.Ordinal)} {view.Name}=>{view.Body};"),..rowFunctions]);

    [Fact]public void AnalyzeSeparatesViewsByRowType(){
        var source=WithRows(["""
            public IEnumerable<City> Rows=>Enumerable.Select(q.Customers,x=>new City(x.Name));
            public IEnumerable<int> Numbers=>Enumerable.Select(q.Customers,x=>x.Id);
            public IEnumerable<(int Id,string? Name)> Tuples=>Enumerable.Select(q.Customers,x=>(x.Id,x.Name));
            public IEnumerable<int?> Optional=>Enumerable.Select(q.Customers,x=>(int?)x.Id);
            public Seamless.Collections.ISet<int> Keys=>q.Customers.Select(x=>x.Id);
            public Seamless.Collections.ISet<City> Names=>q.Customers.Select(x=>new City(x.Name));
            public IEnumerable<City> RowsFrom(int minimum)=>Enumerable.Select(q.Customers.Where(x=>x.Id>=minimum),x=>new City(x.Name));
            public IEnumerable<int> NumbersFrom(int minimum)=>Enumerable.Select(q.Customers.Where(x=>x.Id>=minimum),x=>x.Id);
            """]);
        var result=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(NativeCompilationSnapshot.Create("rows",[new("Rows.cs",source)]),"Shop.Catalog");
        Assert.Empty(result.Diagnostics);
        Assert.Equal(["Keys","Names","Rows"],result.Database.Queries.Where(static query=>query.IsView).Select(static query=>query.Name).Order(StringComparer.Ordinal));
        Assert.Equal("RowsFrom",Assert.Single(result.Database.Queries,static query=>query.IsInlineTableFunction).Name);
        // 画面が使う依存の一覧にも、IEnumerable のビューが入る。
        Assert.Equal(["Keys","Names","Rows"],result.ViewDependencies.Select(static view=>view.Name).Order(StringComparer.Ordinal));
        Assert.All(result.ViewDependencies,static view=>Assert.Equal("Customers",Assert.Single(view.References).Name));
    }

    [Fact]public void AnalyzeRefusesRowsThatCannotKeepTheirMeaning(){
        {
            // XML の列は、SQL では等しいかどうかを比べられないので、重なりを除けない。残す形なら書き出せる。
            var source=WithRows(["""
                public Seamless.Collections.ISet<Document> Documents=>q.Papers.Select(x=>new Document(x.Body));
                public IEnumerable<Document> AllDocuments=>Enumerable.Select(q.Papers,x=>new Document(x.Body));
                """]).Replace("public Table<int,Order> Orders","public Table<int,DocumentRow> Papers=>this.Table<int,DocumentRow>(row=>row.Id);\npublic Table<int,Order> Orders",StringComparison.Ordinal)
                .Replace("public readonly record struct LineKey","public readonly record struct DocumentRow(int Id,Seamless.Database.SqlXmlValue Body);\npublic readonly record struct LineKey",StringComparison.Ordinal)
                .Replace("public readonly record struct City","public readonly record struct Document(Seamless.Database.SqlXmlValue Body);\npublic readonly record struct City",StringComparison.Ordinal);
            var result=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(NativeCompilationSnapshot.Create("rows",[new("Rows.cs",source)]),"Shop.Catalog");
            var refused=Assert.Single(result.Diagnostics);
            Assert.Equal(("dbo.Documents","NATIVE_UNSUPPORTED_QUERY"),(refused.ObjectName,refused.Code));
            Assert.Contains("Body",refused.Message);
            Assert.Contains("重なった行を除けません",refused.Message);
            Assert.Equal("AllDocuments",Assert.Single(result.Database.Queries).Name);
        }
        {
            // SQL に当たるものが無い演算。
            var source=WithRows(["public IEnumerable<City> Backwards=>Enumerable.Reverse(Enumerable.Select(q.Customers,x=>new City(x.Name)));"]);
            var result=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(NativeCompilationSnapshot.Create("rows",[new("Rows.cs",source)]),"Shop.Catalog");
            var refused=Assert.Single(result.Diagnostics);
            Assert.Equal(("dbo.Backwards","NATIVE_UNSUPPORTED_LINQ"),(refused.ObjectName,refused.Code));
            Assert.Contains("Reverse",refused.Message);
        }
        {
            // .NET の等値で比べる文字のキーは、照合順序で比べる SQL とは違う組になる。
            var source=WithRows(["""
                public IEnumerable<City> Bag=>Enumerable.Select(q.Customers,x=>new City(x.Name));
                public IEnumerable<Number> Grouped=>Enumerable.Select(Enumerable.GroupBy(q.Bag,x=>x.Value),g=>new Number(Enumerable.Count(g)));
                public IEnumerable<City> Matched=>Enumerable.Select(Enumerable.Join(q.Bag,q.Orders,l=>l.Value,r=>r.Name,(l,r)=>(l,r)),x=>x.Item1);
                """]);
            var result=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(NativeCompilationSnapshot.Create("rows",[new("Rows.cs",source)]),"Shop.Catalog");
            Assert.Equal([("dbo.Grouped","NATIVE_UNSUPPORTED_LINQ"),("dbo.Matched","NATIVE_UNSUPPORTED_LINQ")],result.Diagnostics.Select(static item=>(item.ObjectName!,item.Code)).Order());
        }
    }

    [Fact]public void GenerateSqlKeepsOrRemovesRepeatedRows(){
        var result=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(NativeCompilationSnapshot.Create("rows",[new("Rows.cs",RowViews)]),"Shop.Catalog");
        Assert.Empty(result.Diagnostics);
        var server=new VendorSqlGenerator().Generate(result.Database,SqlVendor.SqlServer);
        Assert.Empty(server.Diagnostics);
        {
            // 重なりを残す SELECT・UNION ALL・DISTINCT の有無。
            var different=rowViews.Where(static view=>view.Sql.Length>0).Select(view=>(view.Name,view.Sql,Actual:server.Queries.Single(query=>query.Name==view.Name).Sql)).Where(static item=>item.Sql!=item.Actual);
            Assert.True(!different.Any(),string.Join("\n",different));
            Assert.All(rowViews,view=>Assert.Contains(server.Statements,statement=>statement.StartsWith($"CREATE VIEW [dbo].[{view.Name}] AS SELECT",StringComparison.Ordinal)));
            Assert.All(rowViews.Where(static view=>view.Type.StartsWith("IEnumerable",StringComparison.Ordinal)&&view.Sql.Length==0&&view.Name!="BagOfTopNames"),
                view=>Assert.DoesNotContain("DISTINCT",server.Queries.Single(query=>query.Name==view.Name).Sql));
        }
        {
            // 引数のある行の集まりは、表を返す関数。
            Assert.Contains($"CREATE FUNCTION [dbo].[BagFrom] (@minimum int) RETURNS TABLE AS RETURN (SELECT [Name] AS [Value] FROM {Customers} WHERE ([Id] >= @minimum));",server.Statements);
            Assert.Contains($"CREATE FUNCTION [dbo].[AllFrom] (@minimum int) RETURNS TABLE AS RETURN (SELECT [Name] AS [Value] FROM {Customers} WHERE ([Id] >= @minimum) UNION ALL SELECT [Name] AS [Value] FROM {Orders});",server.Statements);
            Assert.Contains($"CREATE FUNCTION [dbo].[NamesFrom] (@minimum int) RETURNS TABLE AS RETURN (SELECT DISTINCT [Name] AS [Value] FROM {Customers} WHERE ([Id] >= @minimum));",server.Statements);
        }
        {
            // 順番のある行は、ビューにも UNION ALL の枝にもできないので断る。
            var source=WithRows(["""
                public IEnumerable<City> Sorted=>Enumerable.Select(q.Customers,x=>new City(x.Name)).OrderBy(x=>x.Value);
                public IEnumerable<City> SortedBranch=>Enumerable.Concat(Enumerable.Select(q.Customers,x=>new City(x.Name)).OrderBy(x=>x.Value),q.Plain);
                public IEnumerable<City> Plain=>Enumerable.Select(q.Orders,x=>new City(x.Name));
                public IEnumerable<City> Both=>Enumerable.Concat(q.Plain,q.Plain);
                """]);
            var model=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(NativeCompilationSnapshot.Create("rows",[new("Rows.cs",source)]),"Shop.Catalog");
            Assert.Empty(model.Diagnostics);
            var refused=new VendorSqlGenerator().Generate(model.Database,SqlVendor.SqlServer).Diagnostics.ToDictionary(static item=>item.ObjectName!,static item=>item.Message);
            Assert.Equal(["Sorted","SortedBranch"],refused.Keys.Order(StringComparer.Ordinal));
            Assert.Contains("行順序",refused["Sorted"]);
            Assert.Contains("順序付きの集合演算",refused["SortedBranch"]);
            var both=new VendorSqlGenerator().Generate(model.Database,SqlVendor.MySql).Queries.Single(static query=>query.Name=="Both").Sql;
            Assert.Contains(" UNION ALL ",both);
            Assert.DoesNotContain("DISTINCT",both);
        }
    }

    /// <summary>途中で名前を付けた文字を比べる式。名前の指す式と、もう片方の式の両方の列から、比べ方を決める。</summary>
    [Fact]public void GenerateSqlReadsNamedTextOnce(){
        var source=WithRows(["""
            public IEnumerable<City> Joined=>Enumerable.Select(q.Customers.Where(x=>string.CompareOrdinal(x.Name is {} v?"0"+v:null,"0A")==0),x=>new City(x.Name));
            public IEnumerable<City> Reversed=>Enumerable.Select(q.Customers.Where(x=>string.CompareOrdinal("0A",x.Name is {} v?"0"+v:null)==0),x=>new City(x.Name));
            public IEnumerable<City> Twice=>Enumerable.Select(q.Customers.Where(x=>x.Name is {} v&&string.CompareOrdinal(v+v,v+"A")==0),x=>new City(x.Name));
            """]);
        var result=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(NativeCompilationSnapshot.Create("rows",[new("Rows.cs",source)]),"Shop.Catalog");
        Assert.Empty(result.Diagnostics);
        foreach(var vendor in new[]{SqlVendor.MySql,SqlVendor.PostgreSql,SqlVendor.Oracle}){Assert.Empty(new VendorSqlGenerator().Generate(result.Database,vendor).Diagnostics);}
        var mysql=new VendorSqlGenerator().Generate(result.Database,SqlVendor.MySql).Queries.ToDictionary(static query=>query.Name,static query=>query.Sql);
        Assert.Equal("SELECT `Name` AS `Value` FROM `Customers` WHERE (CONCAT(_utf8mb4'0',`Name`) COLLATE utf8mb4_0900_bin = _utf8mb4'0A')",mysql["Joined"]);
    }
    // 文字の式でまとめる問い合わせ。Ordinal は、後ろの空白も区別する。
    private static readonly (string Name,string Body,string Sql)[] textKeys=[
        ("Column","Enumerable.Select(q.Customers.GroupBy(x=>SqlCollation.Get(\"Ordinal\").GroupKey(x.Name)),g=>{var f=Enumerable.First(g);return new Counted(f.Name,Enumerable.Count(g));})",
            "SELECT (CONVERT(nvarchar(max),[Name]) COLLATE Latin1_General_100_BIN2) AS [Name],COUNT(*) AS [Count] FROM [dbo].[Customers] GROUP BY (CONVERT(nvarchar(max),[Name]) COLLATE Latin1_General_100_BIN2),DATALENGTH([Name])"),
        ("Joined","Enumerable.Select(q.Customers.GroupBy(x=>SqlCollation.Get(\"Ordinal\").GroupKey(x.Name+\"!\")),g=>{var f=Enumerable.First(g);return new Counted(f.Name+\"!\",Enumerable.Count(g));})",
            "SELECT (CONVERT(nvarchar(max),CONCAT([Name],N'!')) COLLATE Latin1_General_100_BIN2) AS [Name],COUNT(*) AS [Count] FROM [dbo].[Customers] GROUP BY (CONVERT(nvarchar(max),CONCAT([Name],N'!')) COLLATE Latin1_General_100_BIN2),DATALENGTH(CONCAT([Name],N'!'))"),
        ("Chosen","Enumerable.Select(q.Customers.GroupBy(x=>SqlCollation.Get(\"Ordinal\").GroupKey(x.Id>2?\"a\":\"b\")),g=>{var f=Enumerable.First(g);return new Counted(f.Id>2?\"a\":\"b\",Enumerable.Count(g));})",
            "SELECT (CONVERT(nvarchar(max),(CASE WHEN ([Id] > 2) THEN N'a' ELSE N'b' END)) COLLATE Latin1_General_100_BIN2) AS [Name],COUNT(*) AS [Count] FROM [dbo].[Customers] GROUP BY (CONVERT(nvarchar(max),(CASE WHEN ([Id] > 2) THEN N'a' ELSE N'b' END)) COLLATE Latin1_General_100_BIN2),DATALENGTH((CASE WHEN ([Id] > 2) THEN N'a' ELSE N'b' END))"),
        ("Inside","Enumerable.Select(q.Customers.GroupBy(x=>SqlCollation.Get(\"Latin1_General_100_CI_AS\").GroupKey(x.Name)),g=>{var f=Enumerable.First(g);return new Counted(f.Name+\"!\",Enumerable.Count(g));})",
            "SELECT CONCAT(([Name] COLLATE Latin1_General_100_CI_AS),N'!') AS [Name],COUNT(*) AS [Count] FROM [dbo].[Customers] GROUP BY ([Name] COLLATE Latin1_General_100_CI_AS)"),
        ("Linguistic","Enumerable.Select(q.Customers.GroupBy(x=>SqlCollation.Get(\"Latin1_General_100_CI_AS\").GroupKey(x.Name+\"!\")),g=>{var f=Enumerable.First(g);return new Counted(f.Name+\"!\",Enumerable.Count(g));})",
            "SELECT (CONCAT([Name],N'!') COLLATE Latin1_General_100_CI_AS) AS [Name],COUNT(*) AS [Count] FROM [dbo].[Customers] GROUP BY (CONCAT([Name],N'!') COLLATE Latin1_General_100_CI_AS)"),
        ("Paired","Enumerable.Select(q.Customers.JoinPairs(q.Orders,l=>SqlCollation.Get(\"Ordinal\").GroupKey(l.Name),r=>SqlCollation.Get(\"Ordinal\").GroupKey(r.Name)),x=>new Counted(x.Item1.Name,x.Item2.Id))",
            "SELECT t1.[Name],t2.[Id] AS [Count] FROM [dbo].[Customers] AS t1 INNER JOIN [dbo].[Orders] AS t2 ON ((CONVERT(nvarchar(max),t1.[Name]) COLLATE Latin1_General_100_BIN2) = (CONVERT(nvarchar(max),t2.[Name]) COLLATE Latin1_General_100_BIN2) AND DATALENGTH((CONVERT(nvarchar(max),t1.[Name]) COLLATE Latin1_General_100_BIN2))=DATALENGTH((CONVERT(nvarchar(max),t2.[Name]) COLLATE Latin1_General_100_BIN2)))")
    ];
    /// <summary>文字の式でまとめた問い合わせを、どの製品へも書ける。書いたキーと、選ぶ値の書き方がそろう。</summary>
    [Fact]public void GenerateSqlGroupsByTextExpressions(){
        var source=WithRows(textKeys.Select(static item=>$"public IEnumerable<Counted> {item.Name}=>{item.Body};"));
        var result=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(NativeCompilationSnapshot.Create("rows",[new("Rows.cs",source)]),"Shop.Catalog");
        Assert.Empty(result.Diagnostics);
        foreach(var vendor in Enum.GetValues<SqlVendor>()){
            var written=new VendorSqlGenerator().Generate(result.Database,vendor);
            Assert.Empty(written.Diagnostics);
            Assert.All(written.Queries,static query=>Assert.DoesNotContain("COLLATE Ordinal",query.Sql));
            if(vendor==SqlVendor.SqlServer){
                var different=textKeys.Select(item=>(item.Name,item.Sql,Actual:written.Queries.Single(query=>query.Name==item.Name).Sql)).Where(static item=>item.Sql!=item.Actual);
                Assert.True(!different.Any(),string.Join("\n",different));
            }
        }
    }

    /// <summary>まとめた中の、文字の重複を除いた数。SQL Server の DISTINCT は後ろの空白の違いを無視するので、Ordinal では断る。</summary>
    [Fact]public void GenerateSqlCountsDistinctText(){
        const string body="Enumerable.Select(q.Customers.GroupBy(x=>x.Id),g=>{var f=Enumerable.First(g);return new Number(AggregateFunctions.Count(Enumerable.Distinct(Enumerable.Select(g,y=>SqlCollation.Get(\"collation\").GroupKey(y.Name+\"!\")))));})";
        var source=WithRows(new[]{"Ordinal","Latin1_General_100_CI_AS"}.Select(static name=>$"public IEnumerable<Number> {name}Count=>{body.Replace("collation",name,StringComparison.Ordinal)};"));
        var result=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(NativeCompilationSnapshot.Create("rows",[new("Rows.cs",source)]),"Shop.Catalog");
        Assert.Empty(result.Diagnostics);
        foreach(var vendor in new[]{SqlVendor.MySql,SqlVendor.PostgreSql,SqlVendor.Oracle}){Assert.Empty(new VendorSqlGenerator().Generate(result.Database,vendor).Diagnostics);}
        var server=new VendorSqlGenerator().Generate(result.Database,SqlVendor.SqlServer);
        Assert.Contains("COUNT(DISTINCT (CONCAT([Name],N'!') COLLATE Latin1_General_100_CI_AS))",Assert.Single(server.Queries).Sql);
        var refused=Assert.Single(server.Diagnostics);
        Assert.Equal("OrdinalCount",refused.ObjectName);
        Assert.Contains("後ろの空白",refused.Message);
    }

    /// <summary>重なりを除くかは、SQL 用の関数の名前ではなく、戻り値の型で決まること。</summary>
    [Theory,InlineData("IEnumerable"),InlineData("Seamless.Collections.ISet")]
    public void GenerateSqlFollowsTheReturnTypeOfRowFunctions(string rows){
        // 関数の宣言だけを、試験のソースに置く。
        var functions=$$"""
            using System;
            using System.Collections.Generic;
            namespace Seamless.Database.SqlServer.Functions{
                public static class SqlTop{
                    public static {{rows}}<TRow> Take<TRow>(IEnumerable<TRow> rows,long? count,params (Func<TRow,object?> Key,bool Descending,SqlCollation? Collation)[] order)=>throw new NotSupportedException();
                    public static {{rows}}<TRow> TakePercent<TRow>(IEnumerable<TRow> rows,double? percent,params (Func<TRow,object?> Key,bool Descending,SqlCollation? Collation)[] order)=>throw new NotSupportedException();
                }
                public static class SqlProjection{
                    public static {{rows}}<TResult> ProjectRows<TSource,TResult>(IEnumerable<TSource> rows,Func<TSource,TResult> projection)=>throw new NotSupportedException();
                }
            }
            namespace Seamless.Linq{
                public static class Set{
                    public static Seamless.Collections.ISet<T> Distinct<T>(IEnumerable<T> rows)=>throw new NotSupportedException();
                }
            }
            """;
        var top=$"SELECT TOP (4) [Value] FROM (SELECT [Name] AS [Value] FROM {Customers}) AS q ORDER BY q.[Value]";
        var percent=$"SELECT TOP (50) PERCENT [Value] FROM (SELECT [Name] AS [Value] FROM {Customers}) AS q";
        var once=rows!="IEnumerable";
        (string Name,string Type,string Body,string Sql)[] views=[
            ("Bag","IEnumerable<City>","Enumerable.Select(q.Customers,x=>new City(x.Name))",$"SELECT [Name] AS [Value] FROM {Customers}"),
            ("Top",rows+"<City>","SqlTop.Take(q.Bag,4,(x=>x.Value,false,null))",once?$"SELECT DISTINCT [Value] FROM ({top}) AS q":top),
            ("Half",rows+"<City>","SqlTop.TakePercent(q.Bag,50)",once?$"SELECT DISTINCT [Value] FROM ({percent}) AS q":percent),
            // 主キーで重ならない行から取るなら、どちらの型でも DISTINCT は要らない。
            ("Keyed",rows+"<Named>","SqlTop.Take(q.Customers.Select(x=>new Named(x.Name,x.Id)),4)",$"SELECT TOP (4) [Name],[Id] FROM (SELECT [Name],[Id] FROM {Customers}) AS q"),
            ("Projected",rows+"<City>","SqlProjection.ProjectRows(q.Customers,x=>new City(x.Name))",$"SELECT [Name] AS [Value] FROM {Customers}"),
            // Set.Distinct は、重なりうる列挙を集合にする。
            ("Names","Seamless.Collections.ISet<City>","Set.Distinct(q.Bag)",$"SELECT DISTINCT [Name] AS [Value] FROM {Customers}"),
            ("AllNames","Seamless.Collections.ISet<City>","Set.Distinct(Enumerable.Concat(q.Bag,q.Bag))",$"SELECT DISTINCT [Value] FROM (SELECT [Name] AS [Value] FROM {Customers} UNION ALL SELECT [Name] AS [Value] FROM {Customers}) AS q"),
            ("TopNames","Seamless.Collections.ISet<City>","Set.Distinct(q.Top)",$"SELECT DISTINCT [Value] FROM ({top}) AS q"),
            ("ProjectedNames","Seamless.Collections.ISet<City>","Set.Distinct(q.Projected)",$"SELECT DISTINCT [Name] AS [Value] FROM {Customers}"),
            ("Keys","Seamless.Collections.ISet<Named>","Set.Distinct(Enumerable.Select(q.Customers,x=>new Named(x.Name,x.Id)))",$"SELECT [Name],[Id] FROM {Customers}"),
            // ORDER BY の付いた枝は、UNION の左右どちらでも派生表にする。
            ("TopUnited","Seamless.Collections.ISet<City>","q.TopNames.Union(q.Names)",
                $"SELECT [Value] FROM (SELECT DISTINCT [Value] FROM ({top}) AS q) AS q UNION SELECT [Name] AS [Value] FROM {Customers}"),
            ("UnitedTop","Seamless.Collections.ISet<City>","q.Names.Union(q.TopNames)",
                $"SELECT [Name] AS [Value] FROM {Customers} UNION SELECT [Value] FROM (SELECT DISTINCT [Value] FROM ({top}) AS q) AS q")
        ];
        var source=WithRows([..views.Select(static view=>$"public {view.Type} {view.Name}=>{view.Body};"),
            $"public {rows}<City> NamesFrom(int minimum)=>SqlProjection.ProjectRows(Enumerable.Select(q.Customers.Where(x=>x.Id>=minimum),x=>new City(x.Name)),row=>row);"]);
        var result=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(NativeCompilationSnapshot.Create("rows",[new("Rows.cs",source),new("Functions.cs",functions)]),"Shop.Catalog");
        Assert.Empty(result.Diagnostics);
        var script=new VendorSqlGenerator().Generate(result.Database,SqlVendor.SqlServer);
        Assert.Empty(script.Diagnostics);
        var different=views.Select(view=>(view.Name,view.Sql,Actual:script.Queries.Single(query=>query.Name==view.Name).Sql)).Where(static item=>item.Sql!=item.Actual);
        Assert.True(!different.Any(),string.Join("\n",different));
        Assert.Contains($"CREATE FUNCTION [dbo].[NamesFrom] (@minimum int) RETURNS TABLE AS RETURN (SELECT [Name] AS [Value] FROM {Customers} WHERE ([Id] >= @minimum));",script.Statements);
    }

    /// <summary>重なる行のある表で、ビューと関数を C# で列挙した行と、書き出した SQL を SQL Server で読んだ行が、重なりの数まで同じこと。</summary>
    [global::Database.Verification.Tests.SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task GeneratedSqlReturnsTheSameRowsAsCSharp(){
        var snapshot=NativeCompilationSnapshot.Create("rows",[new("Rows.cs",RowViews)]);
        var compiler=new global::Seamless.Database.Compilation.NativeDatabaseCompiler();
        var script=new VendorSqlGenerator().Generate(compiler.Analyze(snapshot,"Shop.Catalog").Database,SqlVendor.SqlServer);
        var artifact=compiler.Emit(snapshot);
        Assert.True(artifact.Diagnostics.IsEmpty,string.Join("\n",artifact.Diagnostics));
        var context=new AssemblyLoadContext(nameof(this.GeneratedSqlReturnsTheSameRowsAsCSharp),isCollectible:true);
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){InitialCatalog="master",Pooling=false};
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var name="Seamless_RowSets_"+Guid.NewGuid().ToString("N");
        try{
            using var bytes=new MemoryStream(artifact.AssemblyBytes.ToArray());
            var assembly=context.LoadFromStream(bytes);
            using var database=(DatabaseContainer)Activator.CreateInstance(assembly.GetType("Shop.Catalog",true)!,[DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1}])!;
            CompiledFixtureCall.Invoke(assembly.GetType("Shop.Fixture",true)!.GetMethod("Load")!,null,[database]);
            using var reader=(IDisposable)CompiledFixtureCall.Invoke(database.GetType().GetMethod("BeginRead")!,database,[CancellationToken.None])!;
            await Execute(master,$"CREATE DATABASE [{name}]");
            settings.InitialCatalog=name;
            await using var server=new SqlConnection(settings.ConnectionString);
            await server.OpenAsync();
            foreach(var statement in script.Statements){await Execute(server,statement);}
            await Execute(server,"""
                INSERT dbo.Customers(Id,Name) VALUES(1,N'A'),(2,N'A'),(3,N'B'),(4,NULL),(5,NULL),(6,N'C');
                INSERT dbo.Orders(Id,CustomerId,Name) VALUES(1,1,N'A'),(2,1,N'D'),(3,3,N'D'),(4,6,NULL);
                INSERT dbo.Lines(OrderId,Line,[Text]) VALUES(1,1,N'C'),(1,2,N'C'),(2,1,N'E');
                """);
            var queries=assembly.GetType("Shop.Queries",true)!;
            var different=new List<string>();
            foreach(var (member,call,arguments) in rowViews.Select(static view=>("get_"+view.Name,view.Name,Array.Empty<object>()))
                .Concat(new[]{"BagFrom","AllFrom","NamesFrom"}.Select(static function=>(function,function+"(2)",new object[]{2})))){
                var method=queries.GetMethods(BindingFlags.Public|BindingFlags.Static).Single(method=>method.Name==member);
                var properties=method.ReturnType.GenericTypeArguments[0].GetProperties();
                var actual=((IEnumerable)CompiledFixtureCall.Invoke(method,null,[reader,..arguments])!).Cast<object>()
                    .Select(row=>string.Join("|",properties.Select(property=>property.GetValue(row)?.ToString()??"NULL"))).Order(StringComparer.Ordinal).ToArray();
                var expected=new List<string>();
                await using var command=server.CreateCommand();
                command.CommandText=$"SELECT * FROM dbo.[{call.Replace("(","](",StringComparison.Ordinal)}{(arguments.Length==0?"]":"")}";
                await using(var rows=await command.ExecuteReaderAsync()){
                    while(await rows.ReadAsync()){expected.Add(string.Join("|",Enumerable.Range(0,rows.FieldCount).Select(index=>rows.IsDBNull(index)?"NULL":rows.GetValue(index).ToString())));}
                }
                if(!expected.Order(StringComparer.Ordinal).SequenceEqual(actual)){different.Add($"{call}\n  C#  {string.Join(",",actual)}\n  SQL {string.Join(",",expected.Order(StringComparer.Ordinal))}");}
                if(call=="All"){Assert.Equal(10,expected.Count);}
            }
            Assert.True(different.Count==0,string.Join("\n",different));
        }finally{
            context.Unload();
            await Execute(master,$"IF DB_ID(N'{name}') IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END");
        }

        static async Task Execute(SqlConnection connection,string sql){
            await using var command=new SqlCommand(sql,connection);
            await command.ExecuteNonQueryAsync();
        }
    }
}
