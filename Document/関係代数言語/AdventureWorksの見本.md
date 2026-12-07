# AdventureWorks の販売員のビューを `.rel` で書く見本

- 2026年12月7日に作成。ここに書いた `.rel` は、試験 `Tests/Database.Query.Tests/Compilation/Relational/RelationalCSharpWriter.AdventureWorks.cs` で生成器が C# に訳し、AdventureWorks2022 の行を入れて動かした。SQL Server で同じ意味の問い合わせを流した結果と、7つの定義すべてで行が一致した。
- 試験は SQL Server（環境変数 `SEAMLESS_SQLSERVER_TEST_CONNECTION`）が要る。印は `Category=Integration`。
- 元にしたビュー：`Sales.vSalesPerson` と `Sales.vSalesPersonSalesByFiscalYears`。
- `.rel` は SQL を丸ごと移す言語ではない（NULL・外部結合・COALESCE・PIVOT・日付の関数が無い。[言語仕様](言語仕様.md) の 6.7）。そこで、内部結合で書ける部分は**似た処理**として書き、残りは**代わりの書き方**にした。

## 1. Relation の形：NULL になりうる列は分ける

Relation は NULL を受け入れない（言語仕様 11.1）。NULL になりうる列は、値のある行だけを持つ別の Relation に分ける。

| AdventureWorks の表 | Relation | 分けた列 |
| --- | --- | --- |
| Person.Person | `Person(BusinessEntityID, FirstName, LastName, EmailPromotion)` | `PersonMiddleName(BusinessEntityID, MiddleName)`：MiddleName が NULL でない行だけ |
| Sales.SalesPerson | `SalesPerson(BusinessEntityID, SalesYTD, SalesLastYear)` | `SalesPersonTerritory(BusinessEntityID, TerritoryID)`：TerritoryID が NULL でない行だけ |
| Sales.SalesOrderHeader | `SalesOrderHeader(SalesOrderID, OrderDate, SubTotal)` | `OrderSalesPerson(SalesOrderID, SalesPersonID)`：SalesPersonID が NULL でない行だけ |
| HumanResources.Employee・Person.BusinessEntityAddress・Person.Address・Person.StateProvince・Person.CountryRegion・Sales.SalesTerritory | 使う列だけ（NULL の無い列） | — |

- 日付の関数の代わりに、`会計年度表(OrderDate, FiscalYear)` を C# で作って入れる（3.3）。
- AdventureWorks の列 `Group` はそのまま使える（予約語は小文字の `group` だけ）。

## 2. 似た処理：内部結合の部分

`Sales.vSalesPerson` の列のうち、SQL でも内部結合の表だけで作れる列。

```rel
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
```

- 自然結合は同じ名前の列すべてで結ぶ。StateProvince と CountryRegion はどちらも `Name` を持つので、結ぶ前に改名する（改名しないと、州の名前と国の名前が同じ行だけが残る）。
- 比べた SQL：`SELECT BusinessEntityID, FirstName, …, SalesLastYear FROM Sales.vSalesPerson`（17行）。

## 3. 代わりの書き方

### 3.1 外部結合

`vSalesPerson` は `LEFT OUTER JOIN Sales.SalesTerritory` で担当地域を付け、担当地域の無い3人は `TerritoryName` が NULL になる。`.rel` では「一致した行」と「一致しない行」を分けて書く。

```rel
// 一致した行（SQL で値が入る行。14行）
担当地域のある販売員 =
    販売員の基本
    project BusinessEntityID, FirstName, LastName
    join SalesPersonTerritory
    join
        SalesTerritory
        project TerritoryID, TerritoryName = Name, TerritoryGroup = Group
    remove TerritoryID

// 一致しない行（SQL で NULL になる行。3行）
担当地域の無い販売員 =
    販売員の基本
    project BusinessEntityID, FirstName, LastName
    not matching SalesPersonTerritory
```

1つの結果にまとめたいときは、一致しない行に決まった値を入れて和を取る。SQL の `ISNULL(TerritoryName, N'(なし)')` に当たる（17行）。

```rel
販売員と担当地域 =
    担当地域のある販売員
    project BusinessEntityID, TerritoryName, TerritoryGroup
    union
        担当地域の無い販売員
        project BusinessEntityID, TerritoryName = "(なし)", TerritoryGroup = "(なし)"
```

- 決まった値は、本当の値とぶつからないものを選ぶ。ぶつかると、和で別の行と区別できなくなる。区別が要るなら、まとめずに2つの定義のまま使う。

### 3.2 COALESCE

`vSalesPersonSalesByFiscalYears` の氏名は `FirstName + ' ' + COALESCE(MiddleName, '') + ' ' + LastName`。ミドルネームのある人とない人で式を分けて書き、和を取る。

```rel
販売員の氏名 =
    販売員の基本
    join PersonMiddleName
    project BusinessEntityID, FullName = FirstName + " " + MiddleName + " " + LastName
    union
        販売員の基本
        not matching PersonMiddleName
        project BusinessEntityID, FullName = FirstName + "  " + LastName
```

- ミドルネームの無い人（販売員では Jillian Carson の1人）は、SQL では空白が2つ続く（`Jillian  Carson`）。同じ結果にするため、`.rel` でも空白を2つにした。空白を1つにすると試験が落ちることを確かめた。

### 3.3 日付の関数と PIVOT

元のビューは会計年度を `YEAR(DATEADD(m, 6, OrderDate))` で求め、`PIVOT` で年度を列にする。

- 日付の関数の代わり：注文日ごとの会計年度を C# で作り（`day.AddMonths(6).Year`）、Relation `会計年度表` に入れて注文日で結合する。
- PIVOT の代わり：年度を列に持つ縦の形（販売員と年度ごとに1行）にする。1つの年度の列が要るときは、年度を引数にした関数にする。

```rel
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

年度別売上(年度: int) =
    販売員の年度別売上
    where FiscalYear == @年度
    project BusinessEntityID, FullName, SalesTotal
```

- 元のビューと同じく、担当地域の無い販売員（3人。注文はある）は内部結合で落ちる。
- 比べた SQL：元のビューの PIVOT の前の部分と同じ結合・同じ式を、年度で `GROUP BY` したもの（48行）。`年度別売上(2013)` は、同じ部分を `PIVOT (SUM(SubTotal) FOR FiscalYear IN ([2013]))` にしたもの（14行）。
- 事実：元のビューの PIVOT の列は `[2002]` `[2003]` `[2004]` で、今のデータ（会計年度 2011〜2014）では14行すべてで3列とも NULL になる。縦の形なら、年度の並びをビューに書き込まずに済む。

## 4. 分かったこと

- 7つの呼び出しはどれも FLinq が展開した（ビュー・関数の本体の条件が、呼び出し側の差し替えのコードに入る）。
- 金額は Relation に入ると `decimal` の末尾の0が落ちる（言語仕様 11.3 の正規の形）。値は同じなので、試験では小数4桁に書きそろえて比べた。
- `DateTime` は Relation に入ると種類が UTC になる（時刻は変わらない）。`会計年度表` も同じ扱いになるので、注文日での結合は一致する。
- 列名と型の名前がぶつかる（例：型 `EmailAddress` の列 `EmailAddress`）と C# でエラーになる。Relation の型の名前を変えて避ける（今回の見本では使っていない）。
