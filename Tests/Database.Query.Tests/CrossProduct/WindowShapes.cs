using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>OVER を使う T-SQL の見本。SQL Server の答えと C# の答えを比べる。ほかの製品の試験も、同じ見本を使う。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class WindowShapes(ITestOutputHelper output){
    /// <param name="Ordered">行の順番も比べる。</param>
    /// <param name="Overflows">SQL Server ではあふれのエラーになり、C# では続けて計算できる理由。空なら、答えが同じになる。</param>
    internal sealed record Shape(string Name,string Sql,bool Ordered=false,string Overflows="");
    internal static readonly Shape[] All=[
        // ---- 文字の組と順位。大文字と小文字、後ろの空白、空の文字列、NULL ----
        new("RankName","SELECT Id,RANK() OVER(ORDER BY Name) AS A,DENSE_RANK() OVER(ORDER BY Name DESC) AS B FROM dbo.Texts WHERE Id<9 OR Id=16"),
        new("RankFixed","SELECT Id,RANK() OVER(ORDER BY Fixed) AS A,DENSE_RANK() OVER(ORDER BY Code DESC) AS B FROM dbo.Texts WHERE Id<9 OR Id=16"),
        new("RankExact","SELECT Id,RANK() OVER(ORDER BY Exact) AS A,DENSE_RANK() OVER(ORDER BY Exact DESC) AS B FROM dbo.Texts"),
        new("PartName","SELECT Id,COUNT(*) OVER(PARTITION BY Name) AS A,ROW_NUMBER() OVER(PARTITION BY Name ORDER BY Id) AS B,ROW_NUMBER() OVER(ORDER BY Name DESC,Id DESC) AS C FROM dbo.Texts WHERE Id<9 OR Id=16"),
        new("PartFixed","SELECT Id,COUNT(*) OVER(PARTITION BY Fixed) AS A,SUM(Id) OVER(PARTITION BY Code ORDER BY Id) AS B FROM dbo.Texts"),
        new("PartExact","SELECT Id,COUNT(*) OVER(PARTITION BY Exact) AS A,MAX(Id) OVER(PARTITION BY Exact,Name) AS B FROM dbo.Texts"),
        new("RangeName","SELECT Id,SUM(Id) OVER(ORDER BY Name) AS A,COUNT(*) OVER(ORDER BY Name DESC RANGE BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING) AS B,SUM(Id) OVER(ORDER BY Name RANGE BETWEEN CURRENT ROW AND CURRENT ROW) AS C FROM dbo.Texts WHERE Id<9 OR Id=16"),
        new("CountText","SELECT Id,COUNT(Name) OVER() AS A,COUNT(Name) OVER(ORDER BY Id ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) AS B,COUNT(Exact) OVER(PARTITION BY Fixed) AS C FROM dbo.Texts"),
        new("RankJoined","SELECT Id,RANK() OVER(ORDER BY Name+N'x') AS A,COUNT(*) OVER(PARTITION BY RTRIM(Name)+N'') AS B FROM dbo.Texts WHERE Id<9"),
        new("PartCase","SELECT Id,COUNT(*) OVER(PARTITION BY CASE WHEN Id<5 THEN Name END) AS A FROM dbo.Texts WHERE Id<9"),
        // ---- 文字の前後の行と、最小と最大 ----
        new("LagName","SELECT Id,LAG(Name) OVER(ORDER BY Id) AS A FROM dbo.Texts"),
        new("LagNameOrWord","SELECT Id,LAG(Name,1,N'none') OVER(ORDER BY Id) AS A,LEAD(Code,2,'none at all') OVER(ORDER BY Id DESC) AS B FROM dbo.Texts WHERE Name IS NOT NULL"),
        new("LagNameOrEmpty","SELECT Id,LAG(Name,1,N'') OVER(ORDER BY Id) AS A FROM dbo.Texts"),
        new("LagFixed","SELECT Id,LAG(Fixed,1,'x') OVER(ORDER BY Id) AS A FROM dbo.Texts"),
        new("LagLength","SELECT Id,LEN(LAG(Exact,1,N'?') OVER(ORDER BY Id)) AS A,LEN(LAG(Name,2,N'  ab  ') OVER(ORDER BY Id)) AS B FROM dbo.Texts"),
        new("LagIsNull","SELECT Id,CASE WHEN LAG(Name) OVER(ORDER BY Id) IS NULL THEN 1 ELSE 0 END AS A FROM dbo.Texts"),
        new("LagSame","SELECT Id,CASE WHEN LAG(Name,1,N'none') OVER(ORDER BY Id)=Name THEN 1 ELSE 0 END AS A FROM dbo.Texts"),
        new("LagJoined","SELECT Id,N'<'+LAG(Name) OVER(ORDER BY Id DESC)+N'>' AS A FROM dbo.Texts"),
        new("LagSpaces","SELECT Id,DATALENGTH(LAG(Name,1,N'ab  ') OVER(ORDER BY Id)) AS A FROM dbo.Texts"),
        new("ExtremeName","SELECT Id,MIN(Name) OVER(PARTITION BY Id) AS A,MAX(Code) OVER(PARTITION BY Id) AS B FROM dbo.Texts"),
        new("ExtremeRunning","SELECT Id,MAX(Name) OVER(ORDER BY Id) AS A FROM dbo.Texts WHERE Id IN(6,7,8,16)"),
        // ---- 数の前後の行 ----
        new("LagNumbers","SELECT Id,LAG(A) OVER(ORDER BY Id) AS A1,LAG(A,2,-1) OVER(ORDER BY Id) AS A2,LEAD(P,1,0) OVER(ORDER BY Id) AS P1,LAG(M,1,1.23456) OVER(PARTITION BY B ORDER BY Id) AS M1,LEAD(X,3) OVER(ORDER BY Id DESC) AS X3,LAG(A,0,99) OVER(ORDER BY A) AS Self,A-LAG(A,1,0) OVER(ORDER BY Id) AS Step FROM dbo.Operands"),
        new("LagTypes","SELECT Id,LAG(Tiny) OVER(ORDER BY Id) AS T,LAG(Small,1,7) OVER(ORDER BY Id) AS S,LAG(FloatSmall) OVER(ORDER BY Id) AS R,LAG(Big,1,Whole) OVER(ORDER BY Id) AS B,LEAD(Fine,1,1.5) OVER(ORDER BY Id) AS F,LAG(Cash,2,0) OVER(ORDER BY Id) AS C FROM dbo.Numbers"),
        new("LagFlag","SELECT Id,LEAD(Flag) OVER(ORDER BY Id) AS A,LAG(Flag,1,1) OVER(ORDER BY Id) AS B FROM dbo.Numbers"),
        new("LagDates","SELECT Id,LAG(Day) OVER(ORDER BY Id) AS A,LEAD(Moment,1,'20240102') OVER(ORDER BY Id) AS B,LAG(Precise,1,'2024-01-02') OVER(ORDER BY Id) AS C FROM dbo.Dates"),
        new("RankDates","SELECT Id,RANK() OVER(ORDER BY Day) AS A,ROW_NUMBER() OVER(ORDER BY Moment DESC,Id) AS B,COUNT(*) OVER(PARTITION BY Minute) AS C,MAX(Day) OVER(ORDER BY Id) AS D FROM dbo.Dates"),
        // ---- NULL の位置と、同じ順位の行 ----
        new("RankNumbers","SELECT Id,RANK() OVER(ORDER BY P) AS A,DENSE_RANK() OVER(ORDER BY P DESC) AS B,RANK() OVER(PARTITION BY B ORDER BY X DESC) AS C,RANK() OVER(ORDER BY B,A DESC) AS D FROM dbo.Operands"),
        new("RankFlags","SELECT Id,RANK() OVER(ORDER BY Flag) AS A,COUNT(*) OVER(PARTITION BY Flag) AS B,DENSE_RANK() OVER(ORDER BY Flag DESC) AS C FROM dbo.Numbers"),
        new("NumberMath","SELECT Id,ROW_NUMBER() OVER(ORDER BY Id)-3 AS Low,CAST(RANK() OVER(ORDER BY City) AS int)*2 AS Twice,CASE WHEN ROW_NUMBER() OVER(ORDER BY Id)%2=0 THEN N'偶数' ELSE N'奇数' END AS Even FROM dbo.Orders"),
        // ---- 集計。整数の平均、小数の桁、空の範囲 ----
        new("PartSums","SELECT Id,COUNT(*) OVER() AS N,COUNT(A) OVER(PARTITION BY B) AS C,COUNT_BIG(*) OVER(PARTITION BY B) AS Big,SUM(A) OVER() AS S,AVG(A) OVER(PARTITION BY B) AS V,SUM(P) OVER(PARTITION BY B) AS Ps,AVG(P) OVER() AS Pa,SUM(M) OVER() AS Ms,AVG(M) OVER(PARTITION BY B) AS Ma,SUM(X) OVER(PARTITION BY B) AS Xs,AVG(X) OVER() AS Xa,MIN(P) OVER(PARTITION BY B) AS Least,MAX(X) OVER() AS Most FROM dbo.Operands"),
        new("AverageNegative","SELECT Id,AVG(A) OVER(PARTITION BY Q) AS A,AVG(-A) OVER(ORDER BY Id ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) AS B,AVG(CAST(Id AS bigint)) OVER(ORDER BY Id) AS C FROM dbo.Operands"),
        new("AverageNothing","SELECT Id,AVG(A) OVER(ORDER BY Id ROWS BETWEEN 2 PRECEDING AND 1 PRECEDING) AS A,AVG(P) OVER(ORDER BY Id ROWS BETWEEN 1 FOLLOWING AND 2 FOLLOWING) AS P,AVG(M) OVER(ORDER BY Id ROWS BETWEEN 2 PRECEDING AND 2 PRECEDING) AS M,AVG(X) OVER(ORDER BY Id ROWS BETWEEN 3 FOLLOWING AND UNBOUNDED FOLLOWING) AS X FROM dbo.Operands"),
        new("SumNothing","SELECT Id,COUNT(*) OVER(ORDER BY Id ROWS BETWEEN 2 PRECEDING AND 1 PRECEDING) AS C,COUNT(A) OVER(ORDER BY Id ROWS BETWEEN 1 FOLLOWING AND 1 FOLLOWING) AS D,SUM(A) OVER(ORDER BY Id ROWS BETWEEN 2 PRECEDING AND 1 PRECEDING) AS S,MIN(P) OVER(ORDER BY Id ROWS BETWEEN 1 FOLLOWING AND 2 FOLLOWING) AS L,SUM(M) OVER(ORDER BY Id ROWS BETWEEN 1 FOLLOWING AND UNBOUNDED FOLLOWING) AS M,SUM(X) OVER(ORDER BY Id ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING) AS X FROM dbo.Operands"),
        new("SumRunning","SELECT Id,SUM(A) OVER(ORDER BY A) AS Tied,SUM(A) OVER(ORDER BY Id) AS Whole,SUM(A) OVER(ORDER BY Id ROWS UNBOUNDED PRECEDING) AS Rows1,COUNT(*) OVER(PARTITION BY B ORDER BY A DESC) AS C,AVG(P) OVER(ORDER BY Id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) AS Near,MAX(A) OVER(ORDER BY Id ROWS BETWEEN 2 PRECEDING AND CURRENT ROW) AS High FROM dbo.Operands"),
        new("SumRanges","SELECT Id,SUM(A) OVER(ORDER BY A RANGE BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING) AS Rest,SUM(A) OVER(ORDER BY A RANGE BETWEEN CURRENT ROW AND CURRENT ROW) AS Peers,SUM(A) OVER(ORDER BY A ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) AS Entire,COUNT(*) OVER(ORDER BY A DESC,B RANGE BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS Two FROM dbo.Operands"),
        new("SumDigits","SELECT Id,SUM(Price) OVER(ORDER BY Id) AS P,AVG(Price) OVER(PARTITION BY Flag) AS Pa,SUM(Fine) OVER(ORDER BY Id) AS F,AVG(Fine) OVER(PARTITION BY Flag) AS Fa,SUM(Cash) OVER(ORDER BY Id) AS C,AVG(Cash) OVER(PARTITION BY Flag) AS Ca FROM dbo.Numbers",Overflows:"SQL Server は、平均の途中の合計も money の範囲で計算する。"),
        new("SumDigitsWide","SELECT Id,SUM(Price) OVER(ORDER BY Id) AS P,AVG(Price) OVER(PARTITION BY Flag) AS Pa,SUM(Fine) OVER(ORDER BY Id) AS F,AVG(Fine) OVER(PARTITION BY Flag) AS Fa,SUM(Cash) OVER(ORDER BY Id) AS C FROM dbo.Numbers"),
        new("SumSmall","SELECT Id,SUM(CAST(Tiny AS int)) OVER(PARTITION BY Flag) AS T,MAX(Tiny) OVER() AS Mt,MIN(Small) OVER(PARTITION BY Flag) AS Ms,SUM(Tiny) OVER(ORDER BY Id) AS St,AVG(Small) OVER() AS Sa FROM dbo.Numbers"),
        new("SumOverflow","SELECT Id,SUM(Whole) OVER(ORDER BY Id) AS S FROM dbo.Numbers WHERE Id IN(2,8)"),
        new("SumShare","SELECT Id,Total,CAST(Total/SUM(Total) OVER(PARTITION BY CustomerId) AS decimal(9,4)) AS Share,Total-AVG(Total) OVER() AS Gap FROM dbo.Orders"),
        // ---- まとめた後、重複を除く、先頭だけを取る、結合、入れ子 ----
        new("GroupCustomer","SELECT CustomerId,SUM(Total) AS S,RANK() OVER(ORDER BY SUM(Total) DESC) AS R,SUM(SUM(Total)) OVER() AS T,COUNT(*) OVER() AS N,ROW_NUMBER() OVER(ORDER BY CustomerId) AS No FROM dbo.Orders GROUP BY CustomerId HAVING COUNT(*)>0"),
        new("GroupCity","SELECT City,COUNT(*) AS N,RANK() OVER(ORDER BY City) AS R,LAG(City) OVER(ORDER BY City DESC) AS Back,SUM(COUNT(*)) OVER(ORDER BY City) AS S FROM dbo.Orders GROUP BY City"),
        new("GroupTwo","SELECT City,CustomerId,COUNT(*) AS N,LAG(COUNT(*)) OVER(PARTITION BY City ORDER BY CustomerId) AS Back FROM dbo.Orders WHERE Total>0 GROUP BY City,CustomerId"),
        new("GroupName","SELECT COUNT(*) AS N,MAX(Id) AS Last,RANK() OVER(ORDER BY Name) AS A,DENSE_RANK() OVER(ORDER BY Name DESC) AS B,COUNT(*) OVER(PARTITION BY Name) AS C FROM dbo.Texts WHERE Id<9 GROUP BY Name"),
        new("GroupExact","SELECT COUNT(*) AS N,RANK() OVER(ORDER BY Exact) AS A,COUNT(Exact) OVER() AS B FROM dbo.Texts GROUP BY Exact"),
        new("GroupCounted","SELECT Code,COUNT(MAX(Name)) OVER() AS A FROM dbo.Texts WHERE Id IN(1,6,7,8) GROUP BY Code"),
        new("GroupNothing","SELECT COUNT(*) AS N,ROW_NUMBER() OVER(ORDER BY COUNT(*)) AS One FROM dbo.Orders"),
        new("DistinctCity","SELECT DISTINCT City,COUNT(*) OVER(PARTITION BY City) AS N FROM dbo.Orders"),
        new("TopTwo","SELECT TOP(2) Id,ROW_NUMBER() OVER(ORDER BY Id DESC) AS R,COUNT(*) OVER() AS N FROM dbo.Orders ORDER BY Id",Ordered:true),
        new("OrderByNumber","SELECT Id,SUM(Total) OVER(ORDER BY Id) AS S FROM dbo.Orders ORDER BY ROW_NUMBER() OVER(PARTITION BY City ORDER BY Id),Id",Ordered:true),
        new("JoinOuter","SELECT o.Id,c.Name,ROW_NUMBER() OVER(PARTITION BY c.Id ORDER BY o.Id) AS N,LAG(c.Name) OVER(ORDER BY o.Id) AS Back,RANK() OVER(ORDER BY c.Name) AS R FROM dbo.Orders AS o LEFT JOIN dbo.Customers AS c ON c.Id=o.CustomerId"),
        new("Nested","SELECT y.Id,y.N,SUM(y.N) OVER(ORDER BY y.N) AS S FROM (SELECT x.Id,ROW_NUMBER() OVER(ORDER BY x.R,x.Id) AS N FROM (SELECT Id,RANK() OVER(ORDER BY Total) AS R FROM dbo.Orders) AS x) AS y"),
        new("NestedText","SELECT x.Id,COUNT(*) OVER(PARTITION BY x.Back) AS N,RANK() OVER(ORDER BY x.Back) AS R FROM (SELECT Id,LAG(Name,1,N'none') OVER(ORDER BY Id) AS Back FROM dbo.Texts WHERE Id<9) AS x"),
        new("FirstOfEach","SELECT o.Id,o.City FROM (SELECT Id,City,ROW_NUMBER() OVER(PARTITION BY City ORDER BY Total DESC,Id) AS N FROM dbo.Orders) AS o WHERE o.N=1"),
        new("Joined","SELECT Id,1 AS Kind,ROW_NUMBER() OVER(ORDER BY Id) AS N FROM dbo.Work UNION ALL SELECT Id,2,COUNT(*) OVER() FROM dbo.Customers"),
        // ---- まとめた組の数。組ごとの行の数ではない ----
        new("CountNames","SELECT COUNT(*) AS N FROM (SELECT Name FROM dbo.Texts WHERE Id<9 GROUP BY Name) AS x"),
        new("CountExacts","SELECT COUNT(*) AS N FROM (SELECT Exact FROM dbo.Texts GROUP BY Exact) AS x"),
        new("CountOneGroup","SELECT COUNT(*) AS N FROM (SELECT City FROM dbo.Orders WHERE City=N'大阪' GROUP BY City) AS x"),
        new("CountGroupsOf","SELECT c.Id,(SELECT COUNT(*) FROM (SELECT o.City FROM dbo.Orders AS o WHERE o.CustomerId=c.Id GROUP BY o.City) AS x) AS N FROM dbo.Customers AS c")
    ];
    /// <summary>元の T-SQL、変換した C#、C# から戻した T-SQL の3つが、同じ答えになること。</summary>
    [SqlServerTheory,Trait("Category","LiveSqlServer"),MemberData(nameof(CrossProductAnswers.Sets),MemberType=typeof(CrossProductAnswers))]
    public async Task SqlServerGivesTheAnswersOfCSharp(string? set){
        var tables=CrossProductFiles.Tables(set);
        var problems=new List<string>();
        using var csharp=Translate(tables,problems);
        var restored=PublishedSqlObjects.ReadObjects(csharp.DatabaseType,PublishedSqlObjects.BindAuthoredTableRules(csharp.DatabaseType,SeamlessCatalogReader.Read(csharp.DatabaseType).Catalog,default),
            [],[..All.Select(static shape=>("dbo",shape.Name))],CancellationToken.None,previewErrors:problems).ToDictionary(static item=>item.Definition.Name,static item=>item.Definition.Definition);
        await using var original=await CrossProductServer.CreateAsync(tables,All.Select(Definition));
        await using var returned=await CrossProductServer.CreateAsync(tables,restored.Values);
        var same=0;
        foreach(var shape in All){
            var source=new CrossSource(shape.Name,"","procedure","",Definition(shape),shape.Ordered,null,[[]]);
            var expected=Rows(Assert.Single(await original.AskAsync(source)).Answer);
            output.WriteLine(shape.Name+"|"+expected.Error?.Kind+string.Join(" ",expected.Results?.SelectMany(static result=>result.Rows).Select(static row=>string.Join(",",row.Select(static value=>value??"NULL")))??[]));
            var before=problems.Count;
            var calculated=Rows(csharp.Ask(new(shape.Name,"","procedure","",[]),null)??csharp.AskWritten(shape.Name));
            if(shape.Overflows.Length==0){Compare("C#",calculated);}
            else if(expected.Error?.Kind!="overflow"||calculated.Error is not null){problems.Add(shape.Name+" — 答えの違い方が変わった。 "+shape.Overflows);}
            if(restored.ContainsKey(shape.Name)){Compare("戻した T-SQL",Rows(Assert.Single(await returned.AskAsync(source)).Answer));}
            else{problems.Add(shape.Name+" — T-SQL へ戻せない。");}
            if(problems.Count==before){same++;}

            void Compare(string where,CrossAnswer actual){
                if(CrossProductFiles.Difference(expected,actual) is{} difference){problems.Add($"{shape.Name} — {where}\n  {difference}");}
            }
        }
        output.WriteLine($"{set} 同じ {same}|見本 {All.Length}(うち、あふれ方の違う {All.Count(static shape=>shape.Overflows.Length!=0)})");
        Assert.True(problems.Count==0,string.Join("\n",problems));

        static CrossAnswer Rows(CrossAnswer answer)=>answer with{OpenTransactions=null,Tables=null,Returned=null};
    }
    private static string Definition(Shape shape)=>"CREATE PROCEDURE dbo."+shape.Name+" AS BEGIN SET NOCOUNT ON; "+shape.Sql+"; END";
    // 表の宣言は見本の表から作り、手続きは T-SQL から変換する。
    internal static CrossProductCSharp Translate(CrossTable[] tables,List<string> problems){
        var catalog=new DatabaseCatalog(CrossProductFiles.DatabaseName,[new("dbo",[..tables.Select(static table=>new TableCatalog(table.Name,
            [..table.Columns.Select(static (column,index)=>new ColumnCatalog(index,column.Name,Type(column),false))],new("PK_"+table.Name,[..table.PrimaryKey.Select(static name=>new KeyColumnCatalog(name,false))])))],[],
            [..All.Select(static shape=>new RoutineCatalog("dbo",shape.Name,RoutineKind.StoredProcedure,null,[],[],Definition(shape),false,1,0){SourceObjectType="P"})])],
            CrossProductServer.Collation);
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
        problems.AddRange(generated.Compatibility.Where(static issue=>All.Any(shape=>shape.Name==issue.Name)&&issue.Code!="PROCEDURE_STOPS_ON_ERROR").Select(static issue=>issue.Name+" — "+issue.Code+" "+issue.Difference));
        return new([..generated.Files.Select(static file=>new GeneratedSourceFile(Path.GetFileName(file.RelativePath),file.Content))],tables);
    }
    // 「decimal(9,2)」のような書き方から、目録と同じ型を作る。長さは、目録と同じくバイトで渡す。
    private static DatabaseType Type(CrossColumn column){
        var parts=column.SqlServer.TrimEnd(')').Split('(',',');
        var digits=parts[1..].Select(static part=>short.Parse(part,CultureInfo.InvariantCulture)).ToArray();
        var text=column.Type is "string" or "bytes";
        var time=column.Type is "date" or "datetime";
        return SqlServerTypeMapper.Map(parts[0],column.Nullable,text?(short)(digits[0]*(parts[0][0]=='n'?2:1)):(short)8,
            text||time?(byte)0:(byte)(digits.Length>0?digits[0]:parts[0]=="money"?19:0),(byte)(time?digits.ElementAtOrDefault(0):digits.Length>1?digits[1]:parts[0]=="money"?4:0),collation:column.Type=="string"?column.Collation??CrossProductServer.Collation:null);
    }
}
