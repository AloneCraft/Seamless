using System.Collections;
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>
/// 行が重ならないと証明できるビュー・表を返す関数だけが ISet を返し、ほかは IEnumerable で重なる行を残すこと。
/// 決まりは Document/refactoring-designs/20261224-素直なCSharpへの変換.md の「行の重複と戻り値の型」。
/// </summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class RowRepetitionTests(ITestOutputHelper output){
    // 名前、集合(ISet)を返すはずか、定義。表は製品をまたぐ試験の Customers・Orders と、2列の主キーを持つ Pairs。
    private static readonly (string Name,bool? IsSet,string Sql)[] definitions=[
        // 重ならないと証明できる4つの形。
        ("DistinctCities",true,"VIEW AS SELECT DISTINCT City FROM dbo.Orders"),
        ("UnionCities",true,"VIEW AS SELECT City FROM dbo.Customers UNION SELECT City FROM dbo.Orders"),
        ("AllGroupKeys",true,"VIEW AS SELECT City,CustomerId,COUNT(*) AS N FROM dbo.Orders GROUP BY CustomerId,City"),
        ("WholeKey",true,"VIEW AS SELECT Id,City FROM dbo.Orders WHERE Total IS NOT NULL"),
        ("WholePair",true,"VIEW AS SELECT N,B,A FROM dbo.Pairs"),
        ("RowsOfOrder",true,"FUNCTION (@id int) RETURNS TABLE AS RETURN SELECT o.Id,o.City FROM dbo.Orders o WHERE o.CustomerId=@id"),
        ("GroupsOver",true,"FUNCTION (@id int) RETURNS TABLE AS RETURN SELECT o.City,COUNT(*) AS N FROM dbo.Orders o WHERE o.Id>@id GROUP BY o.City"),
        // 証明できない形。
        ("PartOfPair",false,"VIEW AS SELECT A,N FROM dbo.Pairs"),
        ("ChangedKey",false,"VIEW AS SELECT Id/2 AS Half FROM dbo.Orders"),
        ("ConvertedKey",false,"VIEW AS SELECT CAST(Id AS bigint) AS Id FROM dbo.Orders"),
        ("SomeGroupKeys",false,"VIEW AS SELECT City FROM dbo.Orders GROUP BY CustomerId,City"),
        ("ChangedGroupKey",false,"VIEW AS SELECT CustomerId%2 AS Odd FROM dbo.Orders GROUP BY CustomerId"),
        ("OnlyAggregate",false,"VIEW AS SELECT COUNT(*) AS N FROM dbo.Orders"),
        ("Common",false,"VIEW AS SELECT City FROM dbo.Customers INTERSECT SELECT City FROM dbo.Orders"),
        ("Remaining",false,"VIEW AS SELECT City FROM dbo.Orders EXCEPT SELECT City FROM dbo.Customers WHERE Id=2"),
        ("JoinedKeys",false,"VIEW AS SELECT o.Id,c.Id AS CustomerId FROM dbo.Orders o JOIN dbo.Customers c ON c.Id=o.CustomerId"),
        ("OrderCities",false,"VIEW AS SELECT CustomerId,City FROM dbo.Orders"),
        ("AllCities",false,"VIEW AS SELECT City FROM dbo.Customers UNION ALL SELECT City FROM dbo.Orders"),
        ("ThreeTimes",false,"VIEW AS SELECT City FROM dbo.Orders UNION ALL SELECT City FROM dbo.Orders UNION ALL SELECT City FROM dbo.Orders"),
        ("CitiesOf",false,"FUNCTION (@id int) RETURNS TABLE AS RETURN SELECT o.City FROM dbo.Orders o WHERE o.CustomerId=@id"),
        ("GroupCounts",false,"FUNCTION (@id int) RETURNS TABLE AS RETURN SELECT COUNT(*) AS N FROM dbo.Orders o WHERE o.Id>@id GROUP BY o.City"),
        ("CountOver",false,"FUNCTION (@id int) RETURNS TABLE AS RETURN SELECT COUNT(*) AS N FROM dbo.Orders o WHERE o.Id>@id"),
        ("DistinctInside",false,"FUNCTION (@id int) RETURNS TABLE AS RETURN SELECT COUNT(*) AS N FROM (SELECT DISTINCT o.City FROM dbo.Orders o WHERE o.Id>@id) s"),
        ("Collected",false,"FUNCTION (@id int) RETURNS @r TABLE(City nvarchar(20) NULL) AS BEGIN INSERT @r SELECT City FROM dbo.Orders WHERE Id>@id; INSERT @r SELECT City FROM dbo.Orders WHERE Id>@id; RETURN; END"),
        // 行を集めて返す関数の中で、行ごとの式がほかの表を読む結合。
        ("CollectedCross",false,"FUNCTION (@id int) RETURNS @r TABLE(A int NULL,City nvarchar(20) NULL) AS BEGIN INSERT @r SELECT p.A,o.City FROM dbo.Pairs p CROSS JOIN dbo.Orders o WHERE o.Id>@id; RETURN; END"),
        ("CollectedUnequal",false,"FUNCTION (@id int) RETURNS @r TABLE(A int NULL,B int NOT NULL) AS BEGIN INSERT @r SELECT p.A,o.Id FROM dbo.Pairs p JOIN dbo.Orders o ON o.CustomerId>p.A AND o.Id>@id; RETURN; END"),
        ("CollectedCrossOne",false,"FUNCTION (@id int) RETURNS @r TABLE(N int NULL) AS BEGIN INSERT @r SELECT p.A+o.Id FROM dbo.Pairs p CROSS JOIN dbo.Orders o WHERE o.Id>@id; RETURN; END"),
        // 行が重なるビューを読むビュー。
        ("WhereOverView",false,"VIEW AS SELECT City FROM dbo.AllCities WHERE City IS NOT NULL"),
        ("ExistsOverView",false,"VIEW AS SELECT a.City FROM dbo.AllCities a WHERE EXISTS(SELECT 1 FROM dbo.OrderCities o WHERE o.City=a.City)"),
        ("InOverView",false,"VIEW AS SELECT City FROM dbo.AllCities WHERE City IN (SELECT City FROM dbo.OrderCities WHERE CustomerId=2)"),
        ("ScalarOverView",false,"VIEW AS SELECT City,(SELECT COUNT(*) FROM dbo.OrderCities o WHERE o.City=a.City) AS N FROM dbo.AllCities a"),
        ("JoinOverView",false,"VIEW AS SELECT o.City,c.Name FROM dbo.OrderCities o JOIN dbo.Customers c ON c.Id=o.CustomerId"),
        ("JoinTableToView",false,"VIEW AS SELECT c.Name,o.City FROM dbo.Customers c JOIN dbo.OrderCities o ON c.Id=o.CustomerId"),
        ("JoinViews",false,"VIEW AS SELECT a.City,o.CustomerId FROM dbo.AllCities a JOIN dbo.OrderCities o ON a.City=o.City"),
        ("JoinUnequal",false,"VIEW AS SELECT c.Name,o.City FROM dbo.Customers c JOIN dbo.OrderCities o ON c.Id<o.CustomerId"),
        ("CrossOverView",false,"VIEW AS SELECT a.City,p.A FROM dbo.Pairs p CROSS JOIN dbo.AllCities a"),
        ("LeftOverView",false,"VIEW AS SELECT o.City,c.Name FROM dbo.OrderCities o LEFT JOIN dbo.Customers c ON c.Id=o.CustomerId"),
        ("LeftToView",false,"VIEW AS SELECT c.Name,o.City FROM dbo.Customers c LEFT JOIN dbo.OrderCities o ON c.Id=o.CustomerId AND o.City IS NOT NULL"),
        ("LeftUnequal",false,"VIEW AS SELECT c.Name,o.City FROM dbo.Customers c LEFT JOIN dbo.OrderCities o ON c.Id>o.CustomerId"),
        ("DistinctOverView",true,"VIEW AS SELECT DISTINCT City FROM dbo.AllCities"),
        ("GroupOverView",true,"VIEW AS SELECT City,COUNT(*) AS N FROM dbo.AllCities GROUP BY City"),
        ("HavingOverView",true,"VIEW AS SELECT City,COUNT(*) AS N FROM dbo.AllCities GROUP BY City HAVING COUNT(*)>2"),
        ("GroupLosesKey",false,"VIEW AS SELECT COUNT(*)%2 AS N FROM dbo.OrderCities GROUP BY CustomerId,City"),
        ("AggregateOverView",false,"VIEW AS SELECT COUNT(*) AS N,COUNT(DISTINCT City) AS Cities FROM dbo.AllCities"),
        ("UnionOverView",true,"VIEW AS SELECT City FROM dbo.AllCities UNION SELECT City FROM dbo.OrderCities"),
        ("UnionAllOverView",false,"VIEW AS SELECT City FROM dbo.AllCities UNION ALL SELECT City FROM dbo.OrderCities UNION ALL SELECT City FROM dbo.Customers"),
        ("UnionThenAll",false,"VIEW AS (SELECT City FROM dbo.AllCities UNION SELECT City FROM dbo.OrderCities) UNION ALL SELECT City FROM dbo.OrderCities"),
        ("AllThenUnion",true,"VIEW AS SELECT City FROM dbo.AllCities UNION ALL SELECT City FROM dbo.OrderCities UNION SELECT City FROM dbo.Customers"),
        ("CommonOverView",false,"VIEW AS SELECT City FROM dbo.AllCities INTERSECT SELECT City FROM dbo.OrderCities"),
        ("DerivedOverView",false,"VIEW AS SELECT d.City FROM (SELECT City FROM dbo.AllCities WHERE City IS NOT NULL) d"),
        ("CountDerived",false,"VIEW AS SELECT COUNT(*) AS N FROM (SELECT City FROM dbo.AllCities) d"),
        ("CountDerivedJoin",false,"VIEW AS SELECT COUNT(*) AS N FROM (SELECT o.City FROM dbo.OrderCities o JOIN dbo.Customers c ON c.Id=o.CustomerId) d"),
        ("CountDerivedAll",false,"VIEW AS SELECT COUNT(*) AS N FROM (SELECT City FROM dbo.AllCities UNION ALL SELECT City FROM dbo.Orders) d"),
        ("CountDerivedTables",false,"VIEW AS SELECT COUNT(*) AS N FROM (SELECT City FROM dbo.Customers UNION ALL SELECT City FROM dbo.Orders) d"),
        ("SumDerivedGroups",false,"VIEW AS SELECT SUM(d.N) AS N FROM (SELECT COUNT(*)%2 AS N FROM dbo.Orders GROUP BY CustomerId,City) d"),
        ("JoinDerived",false,"VIEW AS SELECT c.Name,d.City FROM dbo.Customers c JOIN (SELECT CustomerId,City FROM dbo.OrderCities) d ON d.CustomerId=c.Id"),
        ("JoinToUnionAll",false,"VIEW AS SELECT c.Name,d.City FROM dbo.Customers c JOIN (SELECT CustomerId,City FROM dbo.OrderCities UNION ALL SELECT CustomerId,City FROM dbo.Orders UNION ALL SELECT Id,City FROM dbo.Customers) d ON d.CustomerId=c.Id"),
        ("LeftToUnionAll",false,"VIEW AS SELECT c.Name,d.City FROM dbo.Customers c LEFT JOIN (SELECT CustomerId,City FROM dbo.OrderCities UNION ALL SELECT CustomerId,City FROM dbo.Orders) d ON d.CustomerId=c.Id"),
        ("JoinFromUnionAll",false,"VIEW AS SELECT c.Name,d.City FROM (SELECT CustomerId,City FROM dbo.OrderCities UNION ALL SELECT CustomerId,City FROM dbo.Orders) d JOIN dbo.Customers c ON d.CustomerId=c.Id"),
        ("CrossUnionAll",false,"VIEW AS SELECT p.A,d.City FROM dbo.Pairs p CROSS JOIN (SELECT City FROM dbo.AllCities UNION ALL SELECT City FROM dbo.Customers) d"),
        ("CrossViewToTables",false,"VIEW AS SELECT a.City,p.A,c.Name FROM dbo.AllCities a CROSS JOIN dbo.Pairs p CROSS JOIN dbo.Customers c"),
        ("LeftViewUnequal",false,"VIEW AS SELECT o.City,c.Name FROM dbo.OrderCities o LEFT JOIN dbo.Customers c ON c.Id>o.CustomerId"),
        ("AllThenDistinct",false,"VIEW AS SELECT City FROM dbo.Customers UNION ALL SELECT DISTINCT City FROM dbo.Orders"),
        ("DistinctThenAll",false,"VIEW AS SELECT DISTINCT City FROM dbo.AllCities UNION ALL SELECT City FROM dbo.OrderCities"),
        ("CountAllDistinct",false,"VIEW AS SELECT COUNT(*) AS N FROM (SELECT City FROM dbo.Customers UNION ALL SELECT DISTINCT City FROM dbo.Orders) d"),
        ("CountAllDistinctOver",false,"FUNCTION (@id int) RETURNS TABLE AS RETURN SELECT COUNT(*) AS N FROM (SELECT o.City FROM dbo.Orders o WHERE o.Id>@id UNION ALL SELECT DISTINCT o.City FROM dbo.Orders o WHERE o.Id>@id) d"),
        ("UnionWithAll",true,"VIEW AS SELECT City FROM dbo.AllCities UNION (SELECT City FROM dbo.OrderCities UNION ALL SELECT City FROM dbo.Customers)"),
        ("ExceptAll",false,"VIEW AS SELECT City FROM dbo.Orders EXCEPT (SELECT City FROM dbo.Customers WHERE Id=2 UNION ALL SELECT City FROM dbo.Customers WHERE Id=2)"),
        ("DistinctUnionAll",true,"VIEW AS SELECT DISTINCT d.City FROM (SELECT City FROM dbo.AllCities UNION ALL SELECT City FROM dbo.Orders) d"),
        ("GroupUnionAll",true,"VIEW AS SELECT d.City,COUNT(*) AS N FROM (SELECT City FROM dbo.AllCities UNION ALL SELECT City FROM dbo.Orders) d GROUP BY d.City"),
        ("HalfGroupUnionAll",false,"VIEW AS SELECT COUNT(*) AS N FROM (SELECT City FROM dbo.AllCities UNION ALL SELECT City FROM dbo.Orders) d GROUP BY d.City"),
        ("WhereUnionAll",false,"VIEW AS SELECT c.Name FROM dbo.Customers c WHERE c.City IN (SELECT d.City FROM (SELECT City FROM dbo.AllCities UNION ALL SELECT City FROM dbo.Orders) d) AND EXISTS(SELECT 1 FROM (SELECT CustomerId FROM dbo.OrderCities UNION ALL SELECT CustomerId FROM dbo.Orders) e WHERE e.CustomerId=c.Id)"),
        ("ScalarUnionAll",false,"VIEW AS SELECT c.Name,(SELECT MAX(d.City) FROM (SELECT CustomerId,City FROM dbo.OrderCities UNION ALL SELECT CustomerId,City FROM dbo.Orders) d WHERE d.CustomerId=c.Id) AS City FROM dbo.Customers c"),
        // 先頭だけを取る形と ROLLUP は、ビューでは変換を断るので、手続きで確かめる。
        ("Rollup",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; SELECT City,COUNT(*) AS N FROM dbo.OrderCities GROUP BY ROLLUP(City); END"),
        ("TopOfView",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; SELECT TOP(6) City FROM dbo.AllCities ORDER BY City DESC; END"),
        ("TopInside",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; SELECT COUNT(*) AS N FROM (SELECT TOP(6) City FROM dbo.AllCities ORDER BY City DESC) d; END"),
        ("TopInsideUnordered",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; SELECT COUNT(*) AS N FROM (SELECT TOP(6) City FROM dbo.AllCities) d; END"),
        ("TopInsideChanged",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; SELECT COUNT(*)+1 AS N,MIN(d.City) AS First FROM (SELECT TOP(6) City FROM dbo.AllCities ORDER BY City DESC) d; END"),
        ("TopPercentInside",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; SELECT COUNT(*) AS N FROM (SELECT TOP(50) PERCENT City FROM dbo.AllCities ORDER BY City) d; END"),
        ("TopInsideGroups",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; SELECT d.City,COUNT(*) AS N FROM (SELECT TOP(6) City FROM dbo.AllCities ORDER BY City DESC) d GROUP BY d.City; END"),
        ("TopInsideByVariable",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; DECLARE @n int; SET @n=(SELECT COUNT(*) FROM (SELECT TOP(6) City FROM dbo.AllCities) d); SELECT @n AS N; END"),
        ("Recursive",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; WITH r AS (SELECT p.A,p.B,p.B AS D FROM dbo.Pairs p UNION ALL SELECT r.A,p.B,r.D+2 FROM r JOIN dbo.Pairs p ON p.A=r.B WHERE r.D<4) SELECT A,B FROM r; END"),
        ("RecursiveCross",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; WITH r AS (SELECT p.A,p.B AS D FROM dbo.Pairs p UNION ALL SELECT p.A,r.D+2 FROM r CROSS JOIN dbo.Pairs p WHERE r.D<4) SELECT A FROM r; END"),
        ("ReadUnionAll",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; SELECT City FROM dbo.AllCities UNION ALL SELECT City FROM dbo.Orders UNION ALL SELECT City FROM dbo.Customers; END"),
        ("ReadUnionAllByVariable",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; DECLARE @city nvarchar(20); SET @city=N'none'; SELECT City FROM dbo.Orders WHERE City<>@city UNION ALL SELECT City FROM dbo.Customers WHERE City<>@city; END"),
        ("ReadView",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; SELECT City FROM dbo.AllCities WHERE City IS NOT NULL ORDER BY City; END"),
        // 手続きの中で、その場で全部読む行。GROUP BY の無い集約も、公開前の検査に通ること。
        ("InsertRepeated",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; DECLARE @t TABLE(City nvarchar(20) NULL); INSERT @t SELECT City FROM dbo.AllCities; INSERT @t SELECT DISTINCT City FROM dbo.AllCities; SELECT City FROM @t; END"),
        ("InsertCounts",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; DECLARE @t TABLE(N int NULL); INSERT @t SELECT COUNT(*) FROM dbo.AllCities; INSERT @t SELECT COUNT(*) FROM dbo.Orders UNION ALL SELECT COUNT(*) FROM dbo.Orders; INSERT @t SELECT COUNT(*) FROM dbo.Orders UNION SELECT COUNT(*) FROM dbo.Orders; SELECT N FROM @t; END"),
        ("ReadCountInside",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; SELECT o.City,d.N FROM dbo.OrderCities o CROSS JOIN (SELECT COUNT(*) AS N FROM dbo.AllCities) d; END"),
        ("InsertCountInside",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; DECLARE @t TABLE(N int NULL); INSERT @t SELECT d.N+1 FROM (SELECT COUNT(*) AS N FROM dbo.AllCities) d; SELECT N FROM @t; END"),
        ("CursorCount",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; DECLARE @v int,@n int=0; DECLARE c CURSOR LOCAL STATIC FOR SELECT COUNT(*) FROM dbo.AllCities; OPEN c; FETCH NEXT FROM c INTO @v; WHILE @@FETCH_STATUS=0 BEGIN SET @n=@n+@v; FETCH NEXT FROM c INTO @v; END; CLOSE c; DEALLOCATE c; SELECT @n AS N; END"),
        ("CursorRepeated",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; DECLARE @v int,@n int=0; DECLARE c CURSOR LOCAL STATIC FOR SELECT LEN(City) FROM dbo.AllCities WHERE City IS NOT NULL; OPEN c; FETCH NEXT FROM c INTO @v; WHILE @@FETCH_STATUS=0 BEGIN SET @n=@n+@v; FETCH NEXT FROM c INTO @v; END; CLOSE c; DEALLOCATE c; SELECT @n AS N; END"),
        // 行ごとの式の中でほかの表を読む結合。その場で読む行も、公開前の検査に通ること。
        ("InsertCross",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; DECLARE @t TABLE(A int NULL,City nvarchar(20) NULL); INSERT @t SELECT p.A,a.City FROM dbo.Pairs p CROSS JOIN dbo.AllCities a; SELECT City,A FROM @t; END"),
        ("InsertCrossOne",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; DECLARE @t TABLE(A int NULL); INSERT @t SELECT p.A FROM dbo.Pairs p CROSS JOIN dbo.Orders o; SELECT A FROM @t; END"),
        ("InsertCrossTemporary",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; CREATE TABLE #t(A int NULL,B int NULL); INSERT #t SELECT p.A,o.Id FROM dbo.Pairs p CROSS JOIN dbo.Orders o; SELECT A,B FROM #t; DROP TABLE #t; END"),
        ("InsertUnequal",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; DECLARE @t TABLE(A int NULL,B int NULL); INSERT @t SELECT p.A,o.Id FROM dbo.Pairs p JOIN dbo.Orders o ON o.CustomerId>p.A; SELECT A,B FROM @t; END"),
        ("InsertCrossAll",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; DECLARE @t TABLE(A int NULL,B int NULL); INSERT @t SELECT p.A,o.Id FROM dbo.Pairs p CROSS JOIN dbo.Orders o UNION ALL SELECT p.B,p.A FROM dbo.Pairs p; SELECT A,B FROM @t; END"),
        ("InsertCrossTop",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; DECLARE @t TABLE(A int NULL); INSERT @t SELECT TOP(4) p.A FROM dbo.Pairs p CROSS JOIN dbo.Orders o ORDER BY p.A DESC,o.Id; SELECT A FROM @t; END"),
        ("InsertCrossNine",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; DECLARE @t TABLE(A int NULL,B int NULL,C int NULL,D int NULL,E int NULL,F int NULL,G int NULL,H int NULL,I nvarchar(20) NULL); INSERT @t SELECT p.A,p.B,p.N,p.A+1,p.B+1,p.N+1,o.Id,o.CustomerId,o.City FROM dbo.Pairs p CROSS JOIN dbo.Orders o; SELECT I,H,G,F,E,D,C,B,A FROM @t; END"),
        ("JoinOneColumn",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; DECLARE @t TABLE(A int NULL); INSERT @t SELECT A FROM dbo.Pairs; SELECT o.City,t.A FROM dbo.Orders o JOIN @t t ON t.A=o.CustomerId; SELECT t.A,u.A AS B FROM @t t CROSS JOIN @t u; SELECT t.A,COUNT(*) AS N FROM @t t WHERE t.A>0 GROUP BY t.A; END"),
        ("CursorCross",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; DECLARE @v int,@w int,@n int=0; DECLARE c CURSOR LOCAL STATIC FOR SELECT p.A,o.Id FROM dbo.Pairs p CROSS JOIN dbo.Orders o; OPEN c; FETCH NEXT FROM c INTO @v,@w; WHILE @@FETCH_STATUS=0 BEGIN SET @n=@n+@v*@w; FETCH NEXT FROM c INTO @v,@w; END; CLOSE c; DEALLOCATE c; SELECT @n AS N; END"),
        ("CursorCrossOne",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; DECLARE @v int,@n int=0; DECLARE c CURSOR LOCAL STATIC FOR SELECT p.A FROM dbo.Pairs p CROSS JOIN dbo.Orders o; OPEN c; FETCH NEXT FROM c INTO @v; WHILE @@FETCH_STATUS=0 BEGIN SET @n=@n+@v; FETCH NEXT FROM c INTO @v; END; CLOSE c; DEALLOCATE c; SELECT @n AS N; END"),
        ("CursorUnequal",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; DECLARE @v int,@w int,@n int=0; DECLARE c CURSOR LOCAL STATIC FOR SELECT p.A,o.Id FROM dbo.Pairs p JOIN dbo.Orders o ON o.CustomerId>p.A; OPEN c; FETCH NEXT FROM c INTO @v,@w; WHILE @@FETCH_STATUS=0 BEGIN SET @n=@n+@v*@w; FETCH NEXT FROM c INTO @v,@w; END; CLOSE c; DEALLOCATE c; SELECT @n AS N; END"),
        ("CursorCrossSorted",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; DECLARE @v int,@w int,@n int=0; DECLARE c CURSOR LOCAL STATIC FOR SELECT TOP(4) p.A,o.Id FROM dbo.Pairs p CROSS JOIN dbo.Orders o ORDER BY p.N,p.B DESC,o.Id DESC; OPEN c; FETCH NEXT FROM c INTO @v,@w; WHILE @@FETCH_STATUS=0 BEGIN SET @n=@n+@v*@w; FETCH NEXT FROM c INTO @v,@w; END; CLOSE c; DEALLOCATE c; SELECT @n AS N; END"),
        ("AssignCross",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; DECLARE @n int=0,@m int=0; SELECT @n=MAX(o.Id),@m=SUM(p.A*o.Id) FROM dbo.Pairs p CROSS JOIN dbo.Orders o; SELECT @n AS N,@m AS M; END"),
        ("CountCross",null,"PROCEDURE AS BEGIN SET NOCOUNT ON; DECLARE @n int=0,@m int=0; SELECT @n=COUNT(*),@m=MIN(o.Id) FROM dbo.Pairs p CROSS JOIN dbo.Orders o; SELECT @n AS N,@m AS M; END"),
        ("CountUnequal",null,"VIEW AS SELECT COUNT(*) AS N,COUNT_BIG(*) AS B,MAX(o.Id) AS M FROM dbo.Pairs p JOIN dbo.Orders o ON o.CustomerId>p.A"),
        ("SumCross",null,"FUNCTION (@id int) RETURNS int AS BEGIN DECLARE @n int; SELECT @n=SUM(p.A*o.Id) FROM dbo.Pairs p CROSS JOIN dbo.Orders o WHERE o.Id>@id; RETURN @n; END"),
        ("LastCross",null,"FUNCTION (@id int) RETURNS int AS BEGIN DECLARE @n int; SELECT @n=p.A-p.A+7 FROM dbo.Pairs p CROSS JOIN dbo.Orders o WHERE o.Id>@id; RETURN @n; END"),
    ];
    private static readonly string[] functionsOfId=["SumCross","LastCross","CountAllDistinctOver","RowsOfOrder","GroupsOver","CitiesOf","GroupCounts","CountOver","DistinctInside","Collected","CollectedCross","CollectedCrossOne","CollectedUnequal"];

    private static CrossTable[] Tables()=>[..CrossProductFiles.Tables().Where(static table=>table.Name is "Customers" or "Orders" or "Work" or "Journal"),
        new("Pairs",["A","B"],[new("A","int","int"),new("B","int","int"),new("N","int","int",Nullable:true)],[["1","1","7"],["1","2","7"],["2","1",null]])];
    private static CrossSource[] Sources()=>[..definitions.Select(static item=>{
        var kind=item.Sql[..item.Sql.IndexOf(' ')];
        var calls=functionsOfId.Contains(item.Name)?new Dictionary<string,string?>[]{new(){["id"]="2"},new(){["id"]="0"}}:[[]];
        return new CrossSource(item.Name,"重複",kind.ToLowerInvariant(),"",$"CREATE {kind} dbo.{item.Name}{item.Sql[kind.Length..]}",false,null,calls);
    })];

    /// <summary>戻り値の型と、返す行(重なりの数を含む)を、SQL Server の実物の答えと比べる。</summary>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task ReturnedTypesAndRowCountsMatchSqlServer(){
        var sources=Sources();
        await using var server=await CrossProductServer.CreateAsync(Tables(),sources.Select(static source=>source.Sql));
        var catalog=await new SqlServerCatalogReader(server.ConnectionString).ReadForTransferAsync();
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog with{Name=CrossProductFiles.DatabaseName},
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
        var text=string.Join("\n",generated.Files.Select(static file=>file.Content));
        output.WriteLine(text);
        // 変換を断った定義が混ざっていれば、ここで分かる。
        var refused=generated.Compatibility.Where(static issue=>issue.Code is not("PROCEDURE_STOPS_ON_ERROR" or "PROCEDURE_UNORDERED_CURSOR")&&definitions.Any(item=>item.Name==issue.Name)).Select(static issue=>$"{issue.Name} {issue.Code} {issue.Difference}").ToArray();
        output.WriteLine(string.Join("\n",refused));
        Assert.Empty(refused);
        Assert.DoesNotContain("ProjectRows",text);
        // 行の型は、どこでも列の型で書く。
        Assert.DoesNotMatch(@"\bobject\b",text);
        using var csharp=new CrossProductCSharp(generated.Files,Tables());
        var problems=new List<string>();
        problems.AddRange(await AnalyzerProblems(generated.Files));
        var published=Publish(generated);
        try{
            using var database=(DatabaseContainer)Activator.CreateInstance(published.Type,
                [DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1}])!;
            _=GeneratedDatabaseLoader.Load(database,generated.Tables,new CrossProductCSharp.Rows(Tables()));
            foreach(var (source,definition) in sources.Zip(definitions)){
                if(definition.IsSet is{} isSet){
                    var type=ReturnType(csharp.DatabaseType.Assembly,source);
                    if(type!=(isSet?typeof(global::Seamless.Collections.ISet<>):typeof(IEnumerable<>))){problems.Add($"{source.Name}: 戻り値の型 {type}");}
                }
                foreach(var call in await server.AskAsync(source)){
                    Assert.Null(call.Answer.Error);
                    var expected=AnyOrder(call.Answer);
                    var actual=csharp.Ask(new(source.Name,source.Group,source.Kind,source.Note,[]),call.Arguments)??csharp.AskWritten(source.Name);
                    if(CrossProductFiles.Difference(expected,AnyOrder(actual)) is{} difference){problems.Add($"{source.Name}: {difference}");}
                    if(source.Kind!="view"){continue;}
                    // 公開したビューは、FLinq が展開した別のコードで読む。
                    using var result=Assert.Single(database.Queries,query=>query.Name=="dbo."+source.Name).Execute(database);
                    var count=Assert.IsAssignableFrom<IEnumerable>(result.Value).Cast<object>().Count();
                    if(count!=expected.Results![0].Rows.Length){problems.Add($"{source.Name}: 公開したビューの行数 {count}、SQL Server {expected.Results[0].Rows.Length}");}
                    output.WriteLine($"{source.Name} {count} 行");
                }
            }
        }finally{published.Context.Unload();}
        problems.AddRange(await ReturnedSqlProblems(csharp.DatabaseType,sources,server));
        Assert.True(problems.Count==0,string.Join("\n",problems));
    }

    // C# から戻した T-SQL を別の DB で動かし、元の T-SQL と同じ行(重なりの数を含む)を返さないもの。
    private async Task<string[]> ReturnedSqlProblems(Type database,CrossSource[] sources,CrossProductServer original){
        var problems=new List<string>();
        var restored=PublishedSqlObjects.ReadObjects(database,PublishedSqlObjects.BindAuthoredTableRules(database,SeamlessCatalogReader.Read(database).Catalog,default),
            [..sources.Where(static item=>item.Kind=="view").Select(static item=>("dbo",item.Name))],[..sources.Where(static item=>item.Kind!="view").Select(static item=>("dbo",item.Name))],
            CancellationToken.None,previewErrors:problems).Select(static item=>(item.Definition.Name,Sql:item.Definition.Definition))
            .Where(item=>sources.Any(source=>source.Name==item.Name)).ToArray();
        problems.AddRange(sources.Select(static item=>item.Name).Except(restored.Select(static item=>item.Name)).Select(static name=>name+": T-SQL へ戻せません。"));
        foreach(var item in restored){output.WriteLine($"---- {item.Name}\n{item.Sql}");}
        await using var server=await CrossProductServer.CreateAsync(Tables(),restored.Select(static item=>item.Sql));
        foreach(var source in sources.Where(source=>restored.Any(item=>item.Name==source.Name))){
            foreach(var (expected,actual) in (await original.AskAsync(source)).Zip(await server.AskAsync(source))){
                if(CrossProductFiles.Difference(AnyOrder(expected.Answer),AnyOrder(actual.Answer)) is{} difference){problems.Add($"{source.Name}: 戻した T-SQL {difference}");}
            }
        }
        return [..problems];
    }
    // 行の順番は問わず、重なりの数を比べる。
    private static CrossAnswer AnyOrder(CrossAnswer answer)=>answer with{
        OpenTransactions=null,Tables=null,Returned=null,Results=answer.Results is null?null:[..answer.Results.Select(static set=>set with{Ordered=false})]
    };

    /// <summary>SQL Server なしで、証明できる4つの形とできない形の、戻り値の型と行を確かめる。</summary>
    [Fact,Trait("Category","Unit")]
    public void OnlyProvenViewsReturnSets(){
        var number=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var table=new TableCatalog("Pairs",[new(1,"A",number,false),new(2,"B",number,false),new(3,"N",number with{IsNullable=true},false)],
            new("PK_Pairs",[new("A",false),new("B",false)]));
        (string Name,bool IsSet,string Sql,string?[] Rows)[] views=[
            ("DistinctRows",true,"SELECT DISTINCT N AS X FROM dbo.Pairs",[null,"7"]),
            ("UnionRows",true,"SELECT N AS X FROM dbo.Pairs UNION SELECT A FROM dbo.Pairs",[null,"1","2","7"]),
            ("GroupRows",true,"SELECT N AS X FROM dbo.Pairs GROUP BY N",[null,"7"]),
            ("KeyRows",true,"SELECT B AS X,A AS Y FROM dbo.Pairs WHERE N=7",["1","2"]),
            ("PlainRows",false,"SELECT N AS X FROM dbo.Pairs",[null,"7","7"]),
            ("HalfKeyRows",false,"SELECT A AS X FROM dbo.Pairs",["1","1","2"]),
            ("ChangedKeyRows",false,"SELECT A+B AS X,B AS Y FROM dbo.Pairs",["2","3","3"]),
            ("HalfGroupRows",false,"SELECT N AS X FROM dbo.Pairs GROUP BY N,A,B",[null,"7","7"]),
            ("AllRows",false,"SELECT A AS X FROM dbo.Pairs UNION ALL SELECT A FROM dbo.Pairs",["1","1","1","1","2","2"]),
            ("ThreeRows",false,"SELECT B AS X FROM dbo.PlainB UNION ALL SELECT B FROM dbo.PlainB UNION ALL SELECT A FROM dbo.Pairs",["1","1","1","1","1","1","2","2","2"]),
            ("PlainB",false,"SELECT B FROM dbo.Pairs",["1","1","2"]),
            ("CommonRows",false,"SELECT A AS X FROM dbo.Pairs INTERSECT SELECT B FROM dbo.Pairs",["1","2"]),
            ("RemainingRows",false,"SELECT N AS X FROM dbo.Pairs EXCEPT SELECT A FROM dbo.Pairs",[null,"7"]),
            ("CountRows",false,"SELECT COUNT(*) AS X FROM dbo.Pairs",["3"]),
            ("CountOverView",true,"SELECT X,COUNT(*) AS Y FROM dbo.PlainRows GROUP BY X",[null,"7"]),
            // 行の型のメンバーや、表の行の型に付く部品と同じ名前の列も、ほかのビューから読める。
            ("MemberNames",true,"SELECT B AS Equals,A AS C,N AS ToString FROM dbo.Pairs",["1","1","2"]),
            ("OverMemberNames",false,"SELECT C AS X FROM dbo.MemberNames WHERE Equals>0 AND ToString=7",["1","1"]),
            ("JoinOverView",false,"SELECT p.A AS X FROM dbo.Pairs p JOIN dbo.PlainRows v ON v.X=p.N",["1","1","1","1"]),
        ];
        var catalog=new DatabaseCatalog(CrossProductFiles.DatabaseName,[new SchemaCatalog("dbo",[table],[..views.Select(view=>new ViewCatalog(view.Name,
            [..ViewColumns(view.Sql).Select((name,index)=>new ColumnCatalog(index+1,name,number with{IsNullable=true},false))],null,$"CREATE VIEW dbo.{view.Name} AS {view.Sql}"))])],
            DefaultCollation:"Latin1_General_100_BIN2");
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
        Assert.Equal(views.Length,generated.Views.Count);
        using var csharp=new CrossProductCSharp(generated.Files,[Tables().Single(static item=>item.Name=="Pairs")]);
        foreach(var view in views){
            var source=new CrossSource(view.Name,"重複","view","","",false,null,[[]]);
            Assert.Equal((view.Name,view.IsSet),(view.Name,ReturnType(csharp.DatabaseType.Assembly,source)==typeof(global::Seamless.Collections.ISet<>)));
            var rows=csharp.Ask(new(view.Name,"重複","view","",[]),null)!.Results![0].Rows.Select(static row=>row[0]);
            Assert.Equal((view.Name,string.Join(",",view.Rows.Select(static value=>value??"NULL"))),
                (view.Name,string.Join(",",rows.Order(StringComparer.Ordinal).Select(static value=>value??"NULL"))));
        }

        static IEnumerable<string> ViewColumns(string sql){
            var first=sql[..sql.IndexOf(" FROM ",StringComparison.Ordinal)].Replace("SELECT ","").Replace("DISTINCT ","");
            return first.Split(',').Select(static item=>item.Split(' ')[^1]);
        }
    }

    /// <summary>SqlTop は、並べた先頭の行を、重なりを残して返す。</summary>
    [Fact,Trait("Category","Unit")]
    public void TopKeepsRepeatedRows(){
        int[] rows=[3,1,3,2,3];
        (Func<int,object?>,bool,global::Seamless.Database.SqlServer.Functions.SqlCollation?) descending=(static row=>row,true,null);
        Assert.Equal([3,3,3],global::Seamless.Database.SqlServer.Functions.SqlTop.Take(rows,3,descending));
        Assert.Equal([3,3,3],global::Seamless.Database.SqlServer.Functions.SqlTop.TakePercent(rows,50,descending));
        Assert.Equal([3,1,3],global::Seamless.Database.SqlServer.Functions.SqlTop.Take(rows,3));
    }

    private static (Type Type,AssemblyLoadContext Context) Publish(GeneratedDatabase generated){
        var snapshot=NativeCompilationSnapshot.Create("row-repetition",generated.Files.Select(static file=>new NativeSourceFile(file.RelativePath,file.Content)));
        var artifact=new NativeDatabaseCompiler().Emit(snapshot);
        Assert.True(!artifact.AssemblyBytes.IsEmpty,string.Join("\n",artifact.Diagnostics));
        var context=new AssemblyLoadContext(nameof(RowRepetitionTests),isCollectible:true);
        using var image=new MemoryStream(artifact.AssemblyBytes.ToArray());
        return (context.LoadFromStream(image).GetType(generated.TypeFullName,true)!,context);
    }

    /// <summary>公開するときの検査(DB の読み取り手段を外へ渡さない)で出る問題。</summary>
    /// <summary>公開するときに働く2つの検査(DB の読み取り口の扱いと、順序を約束しない列の扱い)が出す指摘。</summary>
    internal static async Task<string[]> AnalyzerProblems(IReadOnlyList<GeneratedSourceFile> files){
        var compilation=global::Test.SourceGenerator.GeneratorTestHelpers.CreateCompilation(files.Select(static file=>(file.RelativePath,file.Content)));
        global::Test.SourceGenerator.GeneratorTestHelpers.CreateDatabaseDriver().RunGeneratorsAndUpdateCompilation(compilation,out var output,out _);
        var analysis=new CompilationWithAnalyzers(output,[new global::Seamless.Database.Generator.DatabaseAccessPolicyAnalyzer(),new global::Seamless.Linq.Analyzers.UnorderedEnumerableAnalyzer()],(AnalyzerOptions?)null);
        return [..(await analysis.GetAnalyzerDiagnosticsAsync()).Select(static item=>$"{item.Id} {item.Location.SourceTree!.GetText().ToString(item.Location.SourceSpan)}")];
    }

    private static Type ReturnType(Assembly assembly,CrossSource source){
        var owner=assembly.GetType(CrossProductFiles.DatabaseName+".Extensions.dbo",true)!;
        var name=source.Kind=="view"?"get_"+source.Name:source.Name;
        return owner.GetMethods(BindingFlags.Public|BindingFlags.Static).Single(method=>method.Name==name).ReturnType.GetGenericTypeDefinition();
    }
}
