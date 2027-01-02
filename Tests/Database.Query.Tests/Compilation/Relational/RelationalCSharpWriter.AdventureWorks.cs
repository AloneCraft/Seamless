using System.Globalization;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.Data.SqlClient;
namespace Test.Seamless.Database.Relational;

// AdventureWorks2022 の販売員のビュー(Sales.vSalesPerson・Sales.vSalesPersonSalesByFiscalYears)に似た処理を `.rel` で書き、
// SQL Server で同じ意味の問い合わせを流した結果と比べる。
// `.rel` には NULL・外部結合・COALESCE・PIVOT・日付の関数が無いので、次の代わりの書き方を使う(見本は Document/関係代数言語/AdventureWorksの見本.md)。
//  - NULL になりうる列は、値のある行だけを持つ別の Relation に分ける(PersonMiddleName・SalesPersonTerritory・OrderSalesPerson)。
//  - 外部結合は「一致した行(join)」と「一致しない行(not matching)」に分けて書き、要るときは決まった値を入れて union する。
//  - COALESCE は、値のある行とない行を分けて式を書き、union する。
//  - 日付の関数(YEAR(DATEADD(m,6,…)))は、C# で作った「日付→会計年度」の Relation との結合にする。
//  - PIVOT(年度を列にする)は、年度を列に持つ縦の形(年度ごとに1行)にする。
public sealed partial class RelationalCSharpWriter{
    private const string AwSource="""
        using System;using System.Collections.Generic;using System.Linq;using Seamless.Collections;using Seamless.Database;using Seamless.FLinq;using Seamless.Linq;
        namespace AwRel{
         internal static partial class DatabaseGenerator;
         public sealed partial class AW関係DB(DatabaseContainerOptions options):DatabaseContainer(options){}
         public sealed class Entry{
          [LinqIntercept(true)]public Views.販売員の基本[] V1(AW関係DB.Reader r)=>r.販売員の基本.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.担当地域のある販売員[] V2(AW関係DB.Reader r)=>r.担当地域のある販売員.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.担当地域の無い販売員[] V3(AW関係DB.Reader r)=>r.担当地域の無い販売員.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.販売員と担当地域[] V4(AW関係DB.Reader r)=>r.販売員と担当地域.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.販売員の氏名[] V5(AW関係DB.Reader r)=>r.販売員の氏名.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Views.販売員の年度別売上[] V6(AW関係DB.Reader r)=>r.販売員の年度別売上.AsEnumerable().ToArray();
          [LinqIntercept(true)]public Functions.年度別売上[] V7(AW関係DB.Reader r,int 年度)=>r.年度別売上(年度).AsEnumerable().ToArray();
          // tables は試験が SQL Server から読んだ行(列の並びは AdventureWorksTables の問い合わせのとおり)。
          public static string[] Run(object[][][] t){
           using var db=new AW関係DB(DatabaseContainerOptions.InMemory);
           var person=new List<Relations.Person>();foreach(var x in t[0]){person.Add(new(new((int)x[0]),(string)x[1],(string)x[2],(int)x[3]));}
           var middle=new List<Relations.PersonMiddleName>();foreach(var x in t[1]){middle.Add(new(new((int)x[0]),(string)x[1]));}
           var employee=new List<Relations.Employee>();foreach(var x in t[2]){employee.Add(new(new((int)x[0]),(string)x[1]));}
           var salesPerson=new List<Relations.SalesPerson>();foreach(var x in t[3]){salesPerson.Add(new(new((int)x[0]),(decimal)x[1],(decimal)x[2]));}
           var territoryOf=new List<Relations.SalesPersonTerritory>();foreach(var x in t[4]){territoryOf.Add(new(new((int)x[0]),(int)x[1]));}
           var entityAddress=new List<Relations.BusinessEntityAddress>();foreach(var x in t[5]){entityAddress.Add(new(new((int)x[0],(int)x[1],(int)x[2])));}
           var address=new List<Relations.Address>();foreach(var x in t[6]){address.Add(new(new((int)x[0]),(string)x[1],(string)x[2],(int)x[3],(string)x[4]));}
           var state=new List<Relations.StateProvince>();foreach(var x in t[7]){state.Add(new(new((int)x[0]),(string)x[1],(string)x[2]));}
           var country=new List<Relations.CountryRegion>();foreach(var x in t[8]){country.Add(new(new((string)x[0]),(string)x[1]));}
           var territory=new List<Relations.SalesTerritory>();foreach(var x in t[9]){territory.Add(new(new((int)x[0]),(string)x[1],(string)x[2],(string)x[3]));}
           var header=new List<Relations.SalesOrderHeader>();foreach(var x in t[10]){header.Add(new(new((int)x[0]),(DateTime)x[1],(decimal)x[2]));}
           var orderSalesPerson=new List<Relations.OrderSalesPerson>();foreach(var x in t[11]){orderSalesPerson.Add(new(new((int)x[0]),(int)x[1]));}
           // 日付の関数の代わり：注文日ごとの会計年度(7月始まり。SQL の YEAR(DATEADD(m,6,OrderDate)) と同じ)を C# で作って Relation にする。
           var days=new HashSet<DateTime>();foreach(var x in t[10]){days.Add((DateTime)x[1]);}
           var fiscal=new List<Relations.会計年度表>();foreach(var day in days){fiscal.Add(new(new(day),day.AddMonths(6).Year));}
           db.Person=[..person];db.PersonMiddleName=[..middle];db.Employee=[..employee];db.SalesPerson=[..salesPerson];db.SalesPersonTerritory=[..territoryOf];
           db.BusinessEntityAddress=[..entityAddress];db.Address=[..address];db.StateProvince=[..state];db.CountryRegion=[..country];db.SalesTerritory=[..territory];
           db.SalesOrderHeader=[..header];db.OrderSalesPerson=[..orderSalesPerson];db.会計年度表=[..fiscal];
           using var r=db.BeginRead();
           var e=new Entry();
           var lines=new List<string>();
           foreach(var x in e.V1(r)){lines.Add("販売員の基本="+Line(x.BusinessEntityID,x.FirstName,x.LastName,x.JobTitle,x.AddressLine1,x.City,x.StateProvinceName,x.PostalCode,x.CountryRegionName,x.EmailPromotion,x.SalesYTD,x.SalesLastYear));}
           foreach(var x in e.V2(r)){lines.Add("担当地域のある販売員="+Line(x.BusinessEntityID,x.FirstName,x.LastName,x.TerritoryName,x.TerritoryGroup));}
           foreach(var x in e.V3(r)){lines.Add("担当地域の無い販売員="+Line(x.BusinessEntityID,x.FirstName,x.LastName));}
           foreach(var x in e.V4(r)){lines.Add("販売員と担当地域="+Line(x.BusinessEntityID,x.TerritoryName,x.TerritoryGroup));}
           foreach(var x in e.V5(r)){lines.Add("販売員の氏名="+Line(x.BusinessEntityID,x.FullName));}
           foreach(var x in e.V6(r)){lines.Add("販売員の年度別売上="+Line(x.BusinessEntityID,x.FullName,x.JobTitle,x.TerritoryName,x.FiscalYear,x.SalesTotal));}
           foreach(var x in e.V7(r,2013)){lines.Add("年度別売上(2013)="+Line(x.BusinessEntityID,x.FullName,x.SalesTotal));}
           return lines.ToArray();
          }
          // 金額は SQL Server の money の桁(小数4桁)で書く(Relation は decimal の末尾の0を落とすので、文字で比べるため桁をそろえる)。
          private static string Line(params object[] values){
           var parts=new string[values.Length];
           for(var i=0;i<values.Length;i++){parts[i]=values[i] is decimal d?d.ToString("F4",System.Globalization.CultureInfo.InvariantCulture):Convert.ToString(values[i],System.Globalization.CultureInfo.InvariantCulture)!;}
           return string.Join(" / ",parts);
          }
         }
        }
        // NULL を受け入れないので、NULL になりうる列は値のある行だけを別の Relation に分ける。名前の付いた列の型の名前は AdventureWorks のまま。
        namespace AwRel.Relations{
         public partial struct Person{[Key] public partial int BusinessEntityID{get;}public partial string FirstName{get;}public partial string LastName{get;}public partial int EmailPromotion{get;}}
         public partial struct PersonMiddleName{[Key] public partial int BusinessEntityID{get;}public partial string MiddleName{get;}}
         public partial struct Employee{[Key] public partial int BusinessEntityID{get;}public partial string JobTitle{get;}}
         public partial struct SalesPerson{[Key] public partial int BusinessEntityID{get;}public partial decimal SalesYTD{get;}public partial decimal SalesLastYear{get;}}
         public partial struct SalesPersonTerritory{[Key] public partial int BusinessEntityID{get;}public partial int TerritoryID{get;}}
         public partial struct BusinessEntityAddress{[Key] public partial int BusinessEntityID{get;}[Key] public partial int AddressID{get;}[Key] public partial int AddressTypeID{get;}}
         public partial struct Address{[Key] public partial int AddressID{get;}public partial string AddressLine1{get;}public partial string City{get;}public partial int StateProvinceID{get;}public partial string PostalCode{get;}}
         public partial struct StateProvince{[Key] public partial int StateProvinceID{get;}public partial string CountryRegionCode{get;}public partial string Name{get;}}
         public partial struct CountryRegion{[Key] public partial string CountryRegionCode{get;}public partial string Name{get;}}
         public partial struct SalesTerritory{[Key] public partial int TerritoryID{get;}public partial string Name{get;}public partial string CountryRegionCode{get;}public partial string Group{get;}}
         public partial struct SalesOrderHeader{[Key] public partial int SalesOrderID{get;}public partial DateTime OrderDate{get;}public partial decimal SubTotal{get;}}
         public partial struct OrderSalesPerson{[Key] public partial int SalesOrderID{get;}public partial int SalesPersonID{get;}}
         public partial struct 会計年度表{[Key] public partial DateTime OrderDate{get;}public partial int FiscalYear{get;}}
        }
        """;

    // 似た処理：vSalesPerson のうち内部結合の部分。
    private const string AwSimilar="""
        // Sales.vSalesPerson のうち、SQL でも内部結合の表(Employee・Person・BusinessEntityAddress・Address・StateProvince・CountryRegion)だけで作れる列。
        // 自然結合は同じ名前の列すべてで結ぶので、Name のように意味の違う同じ名前の列は先に改名する。
        販売員の基本 =
            SalesPerson
            join Employee
            join Person
            join BusinessEntityAddress
            join Address
            join (StateProvince |> rename Name -> StateProvinceName)
            join (CountryRegion |> rename Name -> CountryRegionName)
            project
                BusinessEntityID
                FirstName
                LastName
                JobTitle
                AddressLine1
                City
                StateProvinceName
                PostalCode
                CountryRegionName
                EmailPromotion
                SalesYTD
                SalesLastYear
        """;

    // 代わりの処理：外部結合・COALESCE・日付の関数・PIVOT。
    private const string AwAlternatives="""
        // 外部結合の代わり(1)：一致した行。vSalesPerson の LEFT OUTER JOIN SalesTerritory で、値が入る行に当たる。
        担当地域のある販売員 =
            販売員の基本
            project BusinessEntityID, FirstName, LastName
            join SalesPersonTerritory
            join
                SalesTerritory
                project TerritoryID, TerritoryName = Name, TerritoryGroup = Group
            remove TerritoryID

        // 外部結合の代わり(2)：一致しない行。SQL では TerritoryName が NULL になる行に当たる。
        担当地域の無い販売員 =
            販売員の基本
            project BusinessEntityID, FirstName, LastName
            not matching SalesPersonTerritory

        // 外部結合の代わり(3)：1つの結果にまとめたいときは、一致しない行に決まった値を入れて和を取る(SQL の ISNULL(…, N'(なし)') に当たる)。
        販売員と担当地域 =
            担当地域のある販売員
            project BusinessEntityID, TerritoryName, TerritoryGroup
            union
                担当地域の無い販売員
                project BusinessEntityID, TerritoryName = "(なし)", TerritoryGroup = "(なし)"

        // COALESCE の代わり：ミドルネームのある人とない人で式を分けて書き、和を取る。
        // SQL：FirstName + ' ' + COALESCE(MiddleName, '') + ' ' + LastName(ミドルネームが無いと空白が2つ続く。それも同じにする)。
        販売員の氏名 =
            販売員の基本
            join PersonMiddleName
            project BusinessEntityID, FullName = FirstName + " " + MiddleName + " " + LastName
            union
                販売員の基本
                not matching PersonMiddleName
                project BusinessEntityID, FullName = FirstName + "  " + LastName

        // 日付の関数と PIVOT の代わり：vSalesPersonSalesByFiscalYears は年度を列にする(PIVOT)が、ここでは年度ごとに1行の縦の形にする。
        // 会計年度は YEAR(DATEADD(m, 6, OrderDate)) の代わりに、C# で作った 会計年度表 と注文日で結合して得る。
        // 元のビューと同じく、担当地域の無い販売員は内部結合で落ちる。
        販売員の年度別売上 =
            SalesOrderHeader
            join OrderSalesPerson
            join 会計年度表
            rename SalesPersonID -> BusinessEntityID
            join 販売員の氏名
            join Employee
            join SalesPersonTerritory
            join
                SalesTerritory
                project TerritoryID, TerritoryName = Name
            group BusinessEntityID, FullName, JobTitle, TerritoryName, FiscalYear
                SalesTotal = sum(SubTotal)

        // PIVOT の1列を取り出す代わり：年度を引数で受け取る関数。
        年度別売上(int 年度)
            販売員の年度別売上
            where FiscalYear == @年度
            project BusinessEntityID, FullName, SalesTotal
        """;

    // 試験が Relation に入れる行。NULL になりうる列は IS NOT NULL の行だけを別に読む。
    private static readonly string[] AdventureWorksTables=[
        "SELECT BusinessEntityID, FirstName, LastName, EmailPromotion FROM Person.Person",
        "SELECT BusinessEntityID, MiddleName FROM Person.Person WHERE MiddleName IS NOT NULL",
        "SELECT BusinessEntityID, JobTitle FROM HumanResources.Employee",
        "SELECT BusinessEntityID, SalesYTD, SalesLastYear FROM Sales.SalesPerson",
        "SELECT BusinessEntityID, TerritoryID FROM Sales.SalesPerson WHERE TerritoryID IS NOT NULL",
        "SELECT BusinessEntityID, AddressID, AddressTypeID FROM Person.BusinessEntityAddress",
        "SELECT AddressID, AddressLine1, City, StateProvinceID, PostalCode FROM Person.Address",
        "SELECT StateProvinceID, CountryRegionCode, Name FROM Person.StateProvince",
        "SELECT CountryRegionCode, Name FROM Person.CountryRegion",
        "SELECT TerritoryID, Name, CountryRegionCode, [Group] FROM Sales.SalesTerritory",
        "SELECT SalesOrderID, OrderDate, SubTotal FROM Sales.SalesOrderHeader",
        "SELECT SalesOrderID, SalesPersonID FROM Sales.SalesOrderHeader WHERE SalesPersonID IS NOT NULL",
    ];

    // SQL Server で同じ意味の問い合わせ。外部結合や COALESCE・PIVOT の元の書き方のまま書き、`.rel` の代わりの書き方と結果が同じかを見る。
    private static readonly (string Name,string Sql)[] AdventureWorksExpected=[
        ("販売員の基本","SELECT BusinessEntityID, FirstName, LastName, JobTitle, AddressLine1, City, StateProvinceName, PostalCode, CountryRegionName, EmailPromotion, SalesYTD, SalesLastYear FROM Sales.vSalesPerson"),
        ("担当地域のある販売員","SELECT BusinessEntityID, FirstName, LastName, TerritoryName, TerritoryGroup FROM Sales.vSalesPerson WHERE TerritoryName IS NOT NULL"),
        ("担当地域の無い販売員","SELECT BusinessEntityID, FirstName, LastName FROM Sales.vSalesPerson WHERE TerritoryName IS NULL"),
        ("販売員と担当地域","SELECT BusinessEntityID, ISNULL(TerritoryName, N'(なし)'), ISNULL(TerritoryGroup, N'(なし)') FROM Sales.vSalesPerson"),
        ("販売員の氏名","SELECT p.BusinessEntityID, p.FirstName + ' ' + COALESCE(p.MiddleName, '') + ' ' + p.LastName FROM Sales.SalesPerson s INNER JOIN Person.Person p ON p.BusinessEntityID = s.BusinessEntityID"),
        // vSalesPersonSalesByFiscalYears の PIVOT の前の部分(同じ結合と同じ式)を年度でまとめたもの。
        ("販売員の年度別売上","""
            SELECT soh.SalesPersonID, p.FirstName + ' ' + COALESCE(p.MiddleName, '') + ' ' + p.LastName, e.JobTitle, st.Name, YEAR(DATEADD(m, 6, soh.OrderDate)), SUM(soh.SubTotal)
            FROM Sales.SalesPerson sp
            INNER JOIN Sales.SalesOrderHeader soh ON sp.BusinessEntityID = soh.SalesPersonID
            INNER JOIN Sales.SalesTerritory st ON sp.TerritoryID = st.TerritoryID
            INNER JOIN HumanResources.Employee e ON soh.SalesPersonID = e.BusinessEntityID
            INNER JOIN Person.Person p ON p.BusinessEntityID = sp.BusinessEntityID
            GROUP BY soh.SalesPersonID, p.FirstName, p.MiddleName, p.LastName, e.JobTitle, st.Name, YEAR(DATEADD(m, 6, soh.OrderDate))
            """),
        // PIVOT の1列(2013年度)。元のビューの PIVOT の列は [2002],[2003],[2004] で、今のデータ(2011〜2014年度)ではどれも NULL になる。
        ("年度別売上(2013)","""
            SELECT SalesPersonID, FullName, [2013] FROM (
             SELECT soh.SalesPersonID, p.FirstName + ' ' + COALESCE(p.MiddleName, '') + ' ' + p.LastName AS FullName, soh.SubTotal, YEAR(DATEADD(m, 6, soh.OrderDate)) AS FiscalYear
             FROM Sales.SalesPerson sp
             INNER JOIN Sales.SalesOrderHeader soh ON sp.BusinessEntityID = soh.SalesPersonID
             INNER JOIN Sales.SalesTerritory st ON sp.TerritoryID = st.TerritoryID
             INNER JOIN HumanResources.Employee e ON soh.SalesPersonID = e.BusinessEntityID
             INNER JOIN Person.Person p ON p.BusinessEntityID = sp.BusinessEntityID
            ) AS soh PIVOT (SUM(SubTotal) FOR FiscalYear IN ([2013])) AS pvt WHERE [2013] IS NOT NULL
            """),
    ];

    // 論理最適化(言語仕様7.3)のあり・なしの両方で比べる。
    [global::Database.Verification.Tests.SqlServerTheory,Trait("Category","Integration")]
    [InlineData(true)]
    [InlineData(false)]
    public void AdventureWorksSalesPersonViewsMatchSqlServer(bool optimize){
        var connection=Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")??throw new InvalidOperationException("SQL Server test connection is required.");
        var builder=new SqlConnectionStringBuilder(connection){InitialCatalog="AdventureWorks2022"};
        var(diagnostics,generated,output)=Generate(AwSource,"AwRelCase",[("C:/proj/AwRel/販売員.rel",AwSimilar+"\n"+AwAlternatives)],optimize:optimize);
        var report=string.Join(Environment.NewLine,diagnostics.Select(static item=>item.ToString()));
        // 7つの呼び出しがどれも差し替えられている(展開されずに元の Set の実装で動く空振りを防ぐ)。
        var interceptions=string.Join(Environment.NewLine,generated).Split("InterceptsLocationAttribute(1,").Length-1;
        Assert.True(interceptions>=7,$"差し替え {interceptions} 件"+Environment.NewLine+report);
        if(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT") is{Length:>0} root){
            File.WriteAllText(Path.Combine(root,$"relational-adventureworks-{optimize}.g.cs"),string.Join(Environment.NewLine,generated));
        }
        using var sql=new SqlConnection(builder.ConnectionString);
        sql.Open();
        var tables=new object[AdventureWorksTables.Length][][];
        for(var i=0;i<tables.Length;i++){
            tables[i]=[..Read(sql,AdventureWorksTables[i])];
        }
        var actual=RunWith(output,"AwRel.Entry",[tables]);
        foreach(var(name,query) in AdventureWorksExpected){
            var expected=Read(sql,query).Select(row=>name+"="+string.Join(" / ",row.Select(Format))).Order(StringComparer.Ordinal).ToArray();
            var got=actual.Where(line=>line.StartsWith(name+"=",StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
            Assert.NotEmpty(expected);
            Assert.Equal(expected,got);
        }
    }

    private static List<object[]> Read(SqlConnection sql,string query){
        using var command=new SqlCommand(query,sql);
        using var reader=command.ExecuteReader();
        var rows=new List<object[]>();
        while(reader.Read()){
            var row=new object[reader.FieldCount];
            reader.GetValues(row);
            rows.Add(row);
        }
        return rows;
    }

    private static string Format(object value)=>value is decimal number?number.ToString("F4",CultureInfo.InvariantCulture):Convert.ToString(value,CultureInfo.InvariantCulture)!;

    private static string[] RunWith(Compilation output,string type,object?[] arguments){
        using var image=new MemoryStream();
        var emitted=output.Emit(image);
        Assert.True(emitted.Success,string.Join(Environment.NewLine,emitted.Diagnostics));
        image.Position=0;
        var load=new AssemblyLoadContext("relational-"+Guid.NewGuid(),isCollectible:true);
        load.Resolving+=static (_,name)=>AssemblyLoadContext.Default.LoadFromAssemblyName(name);
        try{
            var entry=load.LoadFromStream(image).GetType(type,throwOnError:true)!;
            return (string[])entry.GetMethod("Run")!.Invoke(null,arguments)!;
        }finally{
            load.Unload();
        }
    }
}
