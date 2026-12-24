-- 製品をまたぐ試験の元の定義(SQL Server)。答え(answers.json)と C#(CSharp/)は、これから作る。
-- 書き方: 「-- @名前 分類」「-- 説明」「-- ordered」(行の順番も比べる)「-- calls: 引数の一覧」「-- differs: SQL Server と C# で違う理由」。GO で区切る。
GO
-- @AllNumbers 表の読み取り
-- 表の全部の列と行。型の端の値を含む。
CREATE VIEW dbo.AllNumbers AS
SELECT Id,Tiny,Small,Whole,Big,Price,Fine,Cash,FloatSmall,FloatLarge,Flag FROM dbo.Numbers
GO
-- @AllTexts 表の読み取り
-- 表の全部の列と行。型の端の値を含む。
CREATE VIEW dbo.AllTexts AS
SELECT Id,Name,Code,Fixed,Exact FROM dbo.Texts
GO
-- @AllDates 表の読み取り
-- 表の全部の列と行。型の端の値を含む。
CREATE VIEW dbo.AllDates AS
SELECT Id,Day,Moment,Milli,Precise,Minute FROM dbo.Dates
GO
-- @AllOthers 表の読み取り
-- 表の全部の列と行。型の端の値を含む。
CREATE VIEW dbo.AllOthers AS
SELECT Id,Mark,Bytes FROM dbo.Others
GO
-- @DivideInteger 割り算
-- 整数どうしは 0 の方向へ切り捨て。余りの符号は割られる数と同じ。
CREATE VIEW dbo.DivideInteger AS
SELECT Id,A/B AS Quotient,A%B AS Remainder FROM dbo.Operands WHERE B<>0
GO
-- @DivideDecimal 割り算
-- 小数どうし。結果の桁は型で決まり、超えた桁は切り捨て。
CREATE VIEW dbo.DivideDecimal AS
SELECT Id,P/Q AS Quotient FROM dbo.Operands WHERE Q<>0
GO
-- @DivideDecimalByInteger 割り算
-- 小数を整数の定数と整数の列で割る。
CREATE VIEW dbo.DivideDecimalByInteger AS
SELECT Id,P/3 AS Third,P/B AS Quotient FROM dbo.Operands WHERE B<>0
GO
-- @DivideMoney 割り算
-- 金額の割り算は小数4桁で切り捨て。
CREATE VIEW dbo.DivideMoney AS
SELECT Id,M/3 AS Third FROM dbo.Operands
GO
-- @DivideDouble 割り算
-- 浮動小数を0でない定数で割る。
CREATE VIEW dbo.DivideDouble AS
SELECT Id,X/4.0E0 AS Quarter FROM dbo.Operands
GO
-- @DivideOrNull 割り算
-- 割る数が0なら NULL にする。
CREATE VIEW dbo.DivideOrNull AS
SELECT Id,A/NULLIF(B,0) AS Whole,P/NULLIF(Q,0) AS Fraction FROM dbo.Operands
GO
-- @RemainderDecimal 割り算
-- 小数の余り。
CREATE VIEW dbo.RemainderDecimal AS
SELECT Id,P%Q AS Remainder FROM dbo.Operands WHERE Q<>0
GO
-- @DivideIntegerByZero 割り算
-- 0での割り算はエラー。
CREATE VIEW dbo.DivideIntegerByZero AS
SELECT Id,A/B AS Quotient FROM dbo.Operands
GO
-- @DivideDecimalByZero 割り算
-- 小数でも0での割り算はエラー。
CREATE VIEW dbo.DivideDecimalByZero AS
SELECT Id,P/Q AS Quotient FROM dbo.Operands
GO
-- @RemainderByZero 割り算
-- 0での余りはエラー。
CREATE VIEW dbo.RemainderByZero AS
SELECT Id,A%B AS Remainder FROM dbo.Operands
GO
-- @AverageInteger 平均と合計
-- 整数の平均は整数で、0 の方向へ切り捨て。NULL は数えない。
CREATE VIEW dbo.AverageInteger AS
SELECT AVG(A) AS Average,AVG(-A) AS Negative FROM dbo.Operands
GO
-- @AverageDecimal 平均と合計
-- 小数の平均は6桁(元の桁が多ければその桁)で切り捨て。
CREATE VIEW dbo.AverageDecimal AS
SELECT AVG(P) AS Average,AVG(Q) AS Other FROM dbo.Operands
GO
-- @AverageMoney 平均と合計
-- 金額の平均は4桁。
CREATE VIEW dbo.AverageMoney AS
SELECT AVG(M) AS Average FROM dbo.Operands
GO
-- @AverageDouble 平均と合計
-- 浮動小数の平均。
CREATE VIEW dbo.AverageDouble AS
SELECT AVG(X) AS Average FROM dbo.Operands
GO
-- @SumAll 平均と合計
-- 合計と型。整数は整数、小数は桁の多い小数になる。
CREATE VIEW dbo.SumAll AS
SELECT SUM(A) AS Whole,SUM(P) AS Fraction,SUM(M) AS Cash,SUM(X) AS Real FROM dbo.Operands
GO
-- @AggregateNothing 平均と合計
-- 行が無いとき、合計・平均・最大・最小は NULL、件数は0。
CREATE VIEW dbo.AggregateNothing AS
SELECT SUM(A) AS Total,AVG(P) AS Average,MAX(X) AS Largest,MIN(A) AS Smallest,COUNT(*) AS N,COUNT(A) AS M FROM dbo.Operands WHERE Id<0
GO
-- @CountKinds 平均と合計
-- 件数の種類。NULL を数えるか、重なりを数えるか。
CREATE VIEW dbo.CountKinds AS
SELECT COUNT(*) AS N,COUNT(P) AS Present,COUNT(DISTINCT P) AS Different FROM dbo.Operands
GO
-- @GroupWithNull 平均と合計
-- NULL どうしは1つのまとまりになる。
CREATE VIEW dbo.GroupWithNull AS
SELECT CustomerId,COUNT(*) AS N,SUM(Total) AS Total,AVG(Total) AS Average FROM dbo.Orders GROUP BY CustomerId
GO
-- @GroupHaving 平均と合計
-- まとめた後の絞り込み。
CREATE VIEW dbo.GroupHaving AS
SELECT City,COUNT(*) AS N FROM dbo.Orders GROUP BY City HAVING COUNT(*)>1
GO
-- @ExtremeText 平均と合計
-- 文字の最大と最小。
CREATE VIEW dbo.ExtremeText AS
SELECT MIN(Exact) AS Smallest,MAX(Exact) AS Largest FROM dbo.Texts
GO
-- @ExtremeDate 平均と合計
-- 日付の最大と最小。
CREATE VIEW dbo.ExtremeDate AS
SELECT MIN(Day) AS First,MAX(Precise) AS Last FROM dbo.Dates
GO
-- @SumIntegerOverflow 平均と合計
-- 整数の合計が整数の範囲を超える。
CREATE VIEW dbo.SumIntegerOverflow AS
SELECT SUM(ABS(Small)*100000) AS Total FROM dbo.Numbers WHERE Id IN(1,2)
GO
-- @RoundDecimal 丸め
-- 四捨五入。0 から遠い方へ丸める。型は元のまま。
CREATE VIEW dbo.RoundDecimal AS
SELECT Id,ROUND(Price,1) AS One,ROUND(Price,0) AS Zero,ROUND(Price,-1) AS Ten FROM dbo.Numbers WHERE Id>2
GO
-- @RoundTruncate 丸め
-- ROUND の3番目の引数で切り捨て。
CREATE VIEW dbo.RoundTruncate AS
SELECT Id,ROUND(Price,1,1) AS One,ROUND(Price,0,1) AS Zero FROM dbo.Numbers WHERE Id>2
GO
-- @RoundDouble 丸め
-- 浮動小数の丸め。
CREATE VIEW dbo.RoundDouble AS
SELECT Id,ROUND(FloatLarge,0) AS Zero FROM dbo.Numbers WHERE Id>5
GO
-- @RoundMoney 丸め
-- 金額の丸め。
CREATE VIEW dbo.RoundMoney AS
SELECT Id,ROUND(Cash,2) AS Two FROM dbo.Numbers WHERE Id>2
GO
-- @FloorCeiling 丸め
-- 床と天井、絶対値、符号。
CREATE VIEW dbo.FloorCeiling AS
SELECT Id,FLOOR(Price) AS Low,CEILING(Price) AS High,ABS(Price) AS Size,SIGN(Price) AS Side FROM dbo.Numbers WHERE Id>2
GO
-- @CastDecimalToInteger 丸め
-- 小数を整数にすると切り捨て。
CREATE VIEW dbo.CastDecimalToInteger AS
SELECT Id,CAST(Price AS int) AS Whole,CAST(FloatLarge AS int) AS FromDouble FROM dbo.Numbers WHERE Id>2
GO
-- @CastDecimalScale 丸め
-- 小数の桁を減らすと四捨五入。
CREATE VIEW dbo.CastDecimalScale AS
SELECT Id,CAST(Fine AS decimal(20,2)) AS Two,CAST(Fine AS decimal(20,0)) AS Zero FROM dbo.Numbers WHERE Id>2
GO
-- @CastMoneyToInteger 丸め
-- 金額を整数にすると四捨五入。小数と違う。
CREATE VIEW dbo.CastMoneyToInteger AS
SELECT Id,CAST(Cash AS int) AS Whole FROM dbo.Numbers WHERE Id>2
GO
-- @RoundPastPrecision 丸め
-- 丸めた結果が型の桁を1つ超える。
-- differs: 丸めた結果が元の型の桁を超えると、SQL Server はエラー、C# は丸めた値を返す
CREATE VIEW dbo.RoundPastPrecision AS
SELECT Id,ROUND(CAST(Price AS decimal(3,1)),0) AS Zero FROM (SELECT Id,CAST(99.9 AS decimal(9,2)) AS Price FROM dbo.Operands WHERE Id=1) AS s
GO
-- @AddIntegerOverflow 桁あふれ
-- 整数の足し算が範囲を超える。
CREATE VIEW dbo.AddIntegerOverflow AS
SELECT Id,Whole+1 AS Next FROM dbo.Numbers
GO
-- @MultiplyLongOverflow 桁あふれ
-- 長い整数の掛け算が範囲を超える。
CREATE VIEW dbo.MultiplyLongOverflow AS
SELECT Id,Big*2 AS Twice FROM dbo.Numbers
GO
-- @NegateSmallest 桁あふれ
-- 一番小さい整数の符号は変えられない。
CREATE VIEW dbo.NegateSmallest AS
SELECT Id,-Whole AS Negative FROM dbo.Numbers WHERE Id=1
GO
-- @CastIntegerOverflow 桁あふれ
-- 整数をより狭い整数へ変える。
CREATE VIEW dbo.CastIntegerOverflow AS
SELECT Id,CAST(Whole AS tinyint) AS Tiny FROM dbo.Numbers
GO
-- @CastDecimalOverflow 桁あふれ
-- 小数をより狭い小数へ変える。
CREATE VIEW dbo.CastDecimalOverflow AS
SELECT Id,CAST(Price AS decimal(5,2)) AS Narrow FROM dbo.Numbers
GO
-- @DoubleOverflow 桁あふれ
-- 浮動小数の掛け算が範囲を超える。
-- differs: 浮動小数が範囲を超えると、SQL Server はエラー、C# は無限大を返す
CREATE VIEW dbo.DoubleOverflow AS
SELECT Id,FloatLarge*10 AS Ten FROM dbo.Numbers WHERE Id=2
GO
-- @MoneyOverflow 桁あふれ
-- 金額の足し算が範囲を超える。
CREATE VIEW dbo.MoneyOverflow AS
SELECT Id,Cash+1 AS Next FROM dbo.Numbers WHERE Id=2
GO
-- @TinyArithmetic 桁あふれ
-- 小さい整数どうしの引き算は範囲を超えるとエラー。
CREATE VIEW dbo.TinyArithmetic AS
SELECT Id,Tiny-CAST(1 AS tinyint) AS Previous FROM dbo.Numbers WHERE Id=1
GO
-- @CompareNull NULL
-- NULL との比較は、真にも偽にもならない。
CREATE VIEW dbo.CompareNull AS
SELECT a.Id,CASE WHEN a.P=b.Q THEN 1 WHEN NOT(a.P=b.Q) THEN 0 ELSE -1 END AS Same,CASE WHEN a.P>b.Q THEN 1 WHEN a.P<=b.Q THEN 0 ELSE -1 END AS Larger FROM dbo.Operands a JOIN dbo.Operands b ON b.Id=a.Id
GO
-- @NotEqualSkipsNull NULL
-- 等しくない、の条件では NULL の行は選ばれない。
CREATE VIEW dbo.NotEqualSkipsNull AS
SELECT Id FROM dbo.Operands WHERE P<>10
GO
-- @NotSkipsNull NULL
-- 否定しても NULL の行は選ばれない。
CREATE VIEW dbo.NotSkipsNull AS
SELECT Id FROM dbo.Operands WHERE NOT(P>1)
GO
-- @AndOrWithNull NULL
-- 3つの値の論理。
CREATE VIEW dbo.AndOrWithNull AS
SELECT Id FROM dbo.Operands WHERE (A>0 AND B>0) OR NOT(A>0 OR B>0)
GO
-- @InWithNull NULL
-- IN の一覧に NULL があると、無いとは言い切れない。
CREATE VIEW dbo.InWithNull AS
SELECT Id,CASE WHEN A IN(7,NULL) THEN 'in' WHEN A NOT IN(7,NULL) THEN 'out' ELSE 'unknown' END AS Answer FROM dbo.Operands
GO
-- @CoalesceChain NULL
-- 最初の NULL でない値。
CREATE VIEW dbo.CoalesceChain AS
SELECT Id,COALESCE(P,Q,0) AS First,ISNULL(A,-1) AS Whole,NULLIF(A,7) AS NotSeven FROM dbo.Operands
GO
-- @IsNullKeepsType NULL
-- ISNULL は1番目の型にそろえるので、長い文字は切れる。
CREATE VIEW dbo.IsNullKeepsType AS
SELECT Id,ISNULL(Code,'abcdefghijklmnop') AS Code FROM dbo.Texts
GO
-- @SmallestWithNull 並び順
-- 昇順では NULL が先頭に来る。
CREATE VIEW dbo.SmallestWithNull AS
SELECT TOP(3) Id,P FROM dbo.Operands ORDER BY P,Id
GO
-- @LargestWithNull 並び順
-- 降順では NULL が最後に来る。
CREATE VIEW dbo.LargestWithNull AS
SELECT TOP(7) Id,P FROM dbo.Operands ORDER BY P DESC,Id
GO
-- @NumberRows 並び順
-- 並べた順の番号。
CREATE VIEW dbo.NumberRows AS
SELECT Id,ROW_NUMBER() OVER(ORDER BY P,Id) AS Position,ROW_NUMBER() OVER(PARTITION BY B ORDER BY A DESC,Id) AS Inside FROM dbo.Operands
GO
-- @RankRows 並び順
-- 同じ順位の付け方。
CREATE VIEW dbo.RankRows AS
SELECT Id,RANK() OVER(ORDER BY P) AS Place,DENSE_RANK() OVER(ORDER BY P) AS Dense FROM dbo.Operands
GO
-- @EqualIgnoresCase 文字の比較
-- 大文字と小文字、後ろの空白を区別しない等しさ。
CREATE VIEW dbo.EqualIgnoresCase AS
SELECT Id FROM dbo.Texts WHERE Name=N'ABC'
GO
-- @EqualExact 文字の比較
-- 文字の番号で比べる等しさ。後ろの空白だけ無視する。
CREATE VIEW dbo.EqualExact AS
SELECT Id FROM dbo.Texts WHERE Exact=N'abc'
GO
-- @EqualEmpty 文字の比較
-- 空の文字と空白だけの文字は等しい。
CREATE VIEW dbo.EqualEmpty AS
SELECT Id FROM dbo.Texts WHERE Name=N'' AND Id<>13
GO
-- @EmojiEqualsEmpty 文字の比較
-- 絵文字と空の文字。
-- differs: 文字の並びの表が違う。古い照合順序(SQL_Latin1_General_CP1_CI_AS)は絵文字に重みを持たず、空の文字と同じとみなす。設計書の「残る違い」には、まだ載っていない
CREATE VIEW dbo.EmojiEqualsEmpty AS
SELECT Id FROM dbo.Texts WHERE Id=13 AND Name=N''
GO
-- @EqualFixed 文字の比較
-- 長さの決まった文字と、可変長の文字の比較。
CREATE VIEW dbo.EqualFixed AS
SELECT Id FROM dbo.Texts WHERE Fixed=Code
GO
-- @LessIgnoresCase 文字の比較
-- 大小の比較。
CREATE VIEW dbo.LessIgnoresCase AS
SELECT Id FROM dbo.Texts WHERE Name<N'abd' AND Id IN(1,2,3,4,5,6,8,16)
GO
-- @LessExact 文字の比較
-- 文字の番号の順の大小。
CREATE VIEW dbo.LessExact AS
SELECT Id FROM dbo.Texts WHERE Exact<N'abc'
GO
-- @EqualKana 文字の比較
-- ひらがな・カタカナ・半角カナの等しさ。
CREATE VIEW dbo.EqualKana AS
SELECT Id FROM dbo.Texts WHERE Name=N'カナ'
GO
-- @EqualWidth 文字の比較
-- 全角と半角の英字の等しさ。
CREATE VIEW dbo.EqualWidth AS
SELECT Id FROM dbo.Texts WHERE Name=N'abc' AND Id>10
GO
-- @EqualEmoji 文字の比較
-- 絵文字の等しさ。
CREATE VIEW dbo.EqualEmoji AS
SELECT Id FROM dbo.Texts WHERE Exact=N'😀'
GO
-- @GroupIgnoresCase 文字の比較
-- まとめる単位も、大文字と小文字を区別しない。
CREATE VIEW dbo.GroupIgnoresCase AS
SELECT COUNT(*) AS N,MIN(Id) AS First FROM dbo.Texts WHERE Id<>13 GROUP BY Name
GO
-- @CountDifferentText 文字の比較
-- 違う文字の数。
CREATE VIEW dbo.CountDifferentText AS
SELECT COUNT(DISTINCT Name) AS Loose,COUNT(DISTINCT Exact) AS Strict FROM dbo.Texts WHERE Id<>13
GO
-- @JoinIgnoresCase 文字の比較
-- 文字での結合。
CREATE VIEW dbo.JoinIgnoresCase AS
SELECT a.Id,b.Id AS Other FROM dbo.Texts a JOIN dbo.Texts b ON b.Code=a.Code WHERE a.Id<b.Id
GO
-- @DistinctIgnoresCase 文字の比較
-- 重なりを除くとき、大文字と小文字だけが違う行は1行になる。
-- differs: 大文字と小文字だけが違う行を、SQL Server は1行にまとめ、C# は別の行にする
CREATE VIEW dbo.DistinctIgnoresCase AS
SELECT DISTINCT LEN(Name) AS Size,Code FROM dbo.Texts WHERE Id IN(1,2)
GO
-- @SharpS 文字の比較
-- ß と ss。文字の並びの表の違いが出る。
-- differs: 文字の並びの表が違う。SQL Server は ß と ss を同じとみなす
CREATE VIEW dbo.SharpS AS
SELECT Id FROM dbo.Texts WHERE Id=1 AND N'straße'=N'strasse'+LEFT(Name,0)
GO
-- @Concatenate 文字の計算
-- + は、どちらかが NULL なら NULL。CONCAT は NULL を空とみなす。
CREATE VIEW dbo.Concatenate AS
SELECT Id,Name+N'-'+Code AS Plus,CONCAT(Name,N'-',Id) AS Joined FROM dbo.Texts
GO
-- @LengthOfText 文字の計算
-- LEN は後ろの空白を数えない。絵文字は2と数える。
CREATE VIEW dbo.LengthOfText AS
SELECT Id,LEN(Name) AS Name,LEN(Code) AS Code,LEN(Fixed) AS Fixed FROM dbo.Texts
GO
-- @BytesOfText 文字の計算
-- 後ろの空白も含めたバイト数。
CREATE VIEW dbo.BytesOfText AS
SELECT Id,DATALENGTH(Name) AS Name,DATALENGTH(Code) AS Code FROM dbo.Texts
GO
-- @TrimText 文字の計算
-- 前と後ろの空白を取る。
CREATE VIEW dbo.TrimText AS
SELECT Id,LTRIM(Name)+N'|' AS LeftSide,RTRIM(Name)+N'|' AS RightSide FROM dbo.Texts
GO
-- @CaseText 文字の計算
-- 大文字と小文字にする。
CREATE VIEW dbo.CaseText AS
SELECT Id,UPPER(Name) AS Upper,LOWER(Name) AS Lower FROM dbo.Texts WHERE Id<>15
GO
-- @PartOfText 文字の計算
-- 範囲を外れた切り出しはエラーにならない。
CREATE VIEW dbo.PartOfText AS
SELECT Id,LEFT(Name,2) AS Head,RIGHT(Name,2) AS Tail,SUBSTRING(Name,2,2) AS Middle,SUBSTRING(Name,0,2) AS Before,SUBSTRING(Name,9,2) AS After FROM dbo.Texts WHERE Id NOT IN(13,14)
GO
-- @PartOfEmoji 文字の計算
-- 絵文字は2と数えるので、3文字分で「a」と絵文字1つになる。
CREATE VIEW dbo.PartOfEmoji AS
SELECT Id,LEFT(Name,3) AS Head FROM dbo.Texts WHERE Id=14
GO
-- @ReplaceText 文字の計算
-- 置き換えは、大文字と小文字を区別しない。
CREATE VIEW dbo.ReplaceText AS
SELECT Id,REPLACE(Name,N'A',N'x') AS Replaced FROM dbo.Texts
GO
-- @FindText 文字の計算
-- 位置は1から。無ければ0。
CREATE VIEW dbo.FindText AS
SELECT Id,CHARINDEX(N'B',Name) AS Position FROM dbo.Texts
GO
-- @NumberToText 文字の計算
-- 数を文字にする。
CREATE VIEW dbo.NumberToText AS
SELECT Id,CAST(Whole AS varchar(20)) AS Whole,CAST(Price AS varchar(20)) AS Price FROM dbo.Numbers
GO
-- @TextToNumber 文字の計算
-- 文字を整数にする。前後の空白は無視する。
CREATE VIEW dbo.TextToNumber AS
SELECT Id,CAST(Code AS int) AS Whole FROM dbo.Texts WHERE Id IN(11,12)
GO
-- @EmptyToNumber 文字の計算
-- 空の文字を整数にすると0。
CREATE VIEW dbo.EmptyToNumber AS
SELECT Id,CAST(Code AS int) AS Whole FROM dbo.Texts WHERE Id IN(4,5)
GO
-- @TextToNumberFails 文字の計算
-- 読めない文字を整数にするとエラー。
CREATE VIEW dbo.TextToNumberFails AS
SELECT Id,CAST(Code AS int) AS Whole FROM dbo.Texts WHERE Id=1
GO
-- @ShortenText 文字の計算
-- 短い型へ変えると、後ろを切る。
CREATE VIEW dbo.ShortenText AS
SELECT Id,CAST(Name AS nvarchar(2)) AS Short FROM dbo.Texts WHERE Id NOT IN(13,14)
GO
-- @LikeAnywhere LIKE
-- % は0文字以上。大文字と小文字を区別しない。
CREATE VIEW dbo.LikeAnywhere AS
SELECT Id FROM dbo.Texts WHERE Name LIKE N'%B%'
GO
-- @LikeOne LIKE
-- _ はちょうど1文字。
CREATE VIEW dbo.LikeOne AS
SELECT Id FROM dbo.Texts WHERE Name LIKE N'ab_'
GO
-- @LikeUnicodeTail LIKE
-- nvarchar では、値の後ろの空白を無視しない。
CREATE VIEW dbo.LikeUnicodeTail AS
SELECT Id FROM dbo.Texts WHERE Name LIKE N'abc'
GO
-- @LikeTail LIKE
-- varchar では、値の後ろの空白を無視する。
CREATE VIEW dbo.LikeTail AS
SELECT Id FROM dbo.Texts WHERE Code LIKE 'abc'
GO
-- @LikeSet LIKE
-- [ ] は、中のどれか1文字。
CREATE VIEW dbo.LikeSet AS
SELECT Id FROM dbo.Texts WHERE Code LIKE '[a-c]b[cd]%'
GO
-- @LikeNotSet LIKE
-- [^ ] は、中のどれでもない1文字。
CREATE VIEW dbo.LikeNotSet AS
SELECT Id FROM dbo.Texts WHERE Code LIKE '[^a]%'
GO
-- @LikeEscape LIKE
-- ESCAPE で、記号をただの文字にする。
CREATE VIEW dbo.LikeEscape AS
SELECT Id,CASE WHEN Code LIKE 'a!%c' ESCAPE '!' THEN 1 ELSE 0 END AS Percentage,CASE WHEN Code LIKE 'a!_c' ESCAPE '!' THEN 1 ELSE 0 END AS Underline FROM dbo.Texts
GO
-- @LikeNot LIKE
-- LIKE の否定も、NULL の行は選ばない。
CREATE VIEW dbo.LikeNot AS
SELECT Id FROM dbo.Texts WHERE Name NOT LIKE N'%b%'
GO
-- @DateParts 日付
-- 年・月・日・時・分・秒。
CREATE VIEW dbo.DateParts AS
SELECT Id,YEAR(Day) AS Y,MONTH(Day) AS M,DAY(Day) AS D,DATEPART(hour,Milli) AS H,DATEPART(minute,Milli) AS N,DATEPART(second,Milli) AS S FROM dbo.Dates
GO
-- @AddDays 日付
-- 日を足す。
CREATE VIEW dbo.AddDays AS
SELECT Id,DATEADD(day,1,Day) AS NextDay,DATEADD(day,-1,Moment) AS PreviousDay FROM dbo.Dates WHERE Id>2
GO
-- @AddMonths 日付
-- 月を足すと、無い日は月の終わりになる。
CREATE VIEW dbo.AddMonths AS
SELECT Id,DATEADD(month,1,Day) AS NextMonth,DATEADD(year,1,Day) AS NextYear FROM dbo.Dates WHERE Id>2
GO
-- @AddTime 日付
-- 時・分・秒を足す。
CREATE VIEW dbo.AddTime AS
SELECT Id,DATEADD(hour,1,Milli) AS H,DATEADD(minute,-1,Milli) AS M,DATEADD(second,1,Milli) AS S FROM dbo.Dates WHERE Id>2
GO
-- @DifferenceOfDates 日付
-- 境目を越えた回数を数える。
CREATE VIEW dbo.DifferenceOfDates AS
SELECT Id,DATEDIFF(year,Day,'2024-01-01') AS Y,DATEDIFF(month,Day,'2024-01-01') AS M,DATEDIFF(day,Day,'2024-01-01') AS D FROM dbo.Dates
GO
-- @DifferenceOfTime 日付
-- 時と分の境目を越えた回数。
CREATE VIEW dbo.DifferenceOfTime AS
SELECT Id,DATEDIFF(hour,Milli,'2024-01-01') AS H,DATEDIFF(minute,Milli,'2024-01-01') AS M FROM dbo.Dates WHERE Id>2
GO
-- @DateOfMoment 日付
-- 時刻を落とす。
CREATE VIEW dbo.DateOfMoment AS
SELECT Id,CAST(Moment AS date) AS Day,CAST(Precise AS date) AS PreciseDay FROM dbo.Dates
GO
-- @MomentOfDate 日付
-- 日付に0時を付ける。
CREATE VIEW dbo.MomentOfDate AS
SELECT Id,CAST(Day AS datetime2(3)) AS Milli FROM dbo.Dates
GO
-- @ShortenPrecision 日付
-- 細かい時刻を3桁にすると四捨五入。日をまたぐこともある。
CREATE VIEW dbo.ShortenPrecision AS
SELECT Id,CAST(Precise AS datetime2(3)) AS Milli FROM dbo.Dates WHERE Id>2
GO
-- @CompareDates 日付
-- 日付の比較と範囲。
CREATE VIEW dbo.CompareDates AS
SELECT Id FROM dbo.Dates WHERE Day>='2024-01-01' AND Day<'2024-02-29'
GO
-- @EndOfMonth 日付
-- 月の終わりの日。
CREATE VIEW dbo.EndOfMonth AS
SELECT Id,EOMONTH(Day) AS Last FROM dbo.Dates
GO
-- @DateToText 日付
-- 日付を決まった形の文字にする。
CREATE VIEW dbo.DateToText AS
SELECT Id,CONVERT(varchar(8),Day,112) AS Plain,CONVERT(varchar(10),Day,120) AS Dashed FROM dbo.Dates
GO
-- @TextToDateFails 日付
-- 無い日付の文字はエラー。
CREATE VIEW dbo.TextToDateFails AS
SELECT Id,CAST('2023-02-3'+CAST(Id-4 AS varchar(1)) AS date) AS Day FROM dbo.Dates WHERE Id=4
GO
-- @AddDaysOverflow 日付
-- 一番大きい日付には足せない。
CREATE VIEW dbo.AddDaysOverflow AS
SELECT Id,DATEADD(day,1,Day) AS NextDay FROM dbo.Dates WHERE Id=2
GO
-- @TopTies 件数の指定
-- 最後と同じ値の行も含める。
CREATE VIEW dbo.TopTies AS
SELECT TOP(1) WITH TIES Id,P FROM dbo.Operands ORDER BY P DESC
GO
-- @TopNothing 件数の指定
-- 0件の指定。
CREATE VIEW dbo.TopNothing AS
SELECT TOP(0) Id FROM dbo.Operands ORDER BY Id
GO
-- @SkipAndTake 件数の指定
-- 飛ばしてから取る。
CREATE VIEW dbo.SkipAndTake AS
SELECT Id,A FROM dbo.Operands ORDER BY A,Id OFFSET 2 ROWS FETCH NEXT 3 ROWS ONLY
GO
-- @SkipPastEnd 件数の指定
-- 終わりを越えて飛ばすと0件。
CREATE VIEW dbo.SkipPastEnd AS
SELECT Id FROM dbo.Operands ORDER BY Id OFFSET 100 ROWS FETCH NEXT 3 ROWS ONLY
GO
-- @InnerJoin 結合
-- 両方にある行。NULL どうしは合わない。
CREATE VIEW dbo.InnerJoin AS
SELECT c.Id,o.Id AS OrderId,o.Total FROM dbo.Customers c JOIN dbo.Orders o ON o.CustomerId=c.Id
GO
-- @LeftJoin 結合
-- 左の行を全部残す。
CREATE VIEW dbo.LeftJoin AS
SELECT c.Id,o.Id AS OrderId,o.Total FROM dbo.Customers c LEFT JOIN dbo.Orders o ON o.CustomerId=c.Id
GO
-- @LeftJoinCondition 結合
-- ON の条件と WHERE の条件の違い。
CREATE VIEW dbo.LeftJoinCondition AS
SELECT c.Id,o.Id AS OrderId FROM dbo.Customers c LEFT JOIN dbo.Orders o ON o.CustomerId=c.Id AND o.Total>200
GO
-- @LeftJoinMissing 結合
-- 相手の無い行だけ。
CREATE VIEW dbo.LeftJoinMissing AS
SELECT c.Id FROM dbo.Customers c LEFT JOIN dbo.Orders o ON o.CustomerId=c.Id WHERE o.Id IS NULL
GO
-- @RightJoin 結合
-- 右の行を全部残す。
CREATE VIEW dbo.RightJoin AS
SELECT c.Id,o.Id AS OrderId FROM dbo.Customers c RIGHT JOIN dbo.Orders o ON o.CustomerId=c.Id
GO
-- @FullJoin 結合
-- 両方の行を全部残す。
CREATE VIEW dbo.FullJoin AS
SELECT c.Id,o.Id AS OrderId FROM dbo.Customers c FULL JOIN dbo.Orders o ON o.CustomerId=c.Id
GO
-- @CrossJoin 結合
-- 全部の組み合わせ。
CREATE VIEW dbo.CrossJoin AS
SELECT c.Id,o.Id AS OrderId FROM dbo.Customers c CROSS JOIN dbo.Orders o WHERE o.Id<3
GO
-- @SelfJoin 結合
-- 同じ表どうし。
CREATE VIEW dbo.SelfJoin AS
SELECT c.Id,c.Name,p.Name AS Parent FROM dbo.Customers c LEFT JOIN dbo.Customers p ON p.Id=c.ParentId
GO
-- @JoinTwoColumns 結合
-- 2つの列での結合。NULL の町は合わない。
CREATE VIEW dbo.JoinTwoColumns AS
SELECT c.Id,o.Id AS OrderId FROM dbo.Customers c JOIN dbo.Orders o ON o.CustomerId=c.Id AND o.City=c.City
GO
-- @ExistsRows 結合
-- 相手がある行。重ならない。
CREATE VIEW dbo.ExistsRows AS
SELECT c.Id FROM dbo.Customers c WHERE EXISTS(SELECT * FROM dbo.Orders o WHERE o.CustomerId=c.Id)
GO
-- @NotExistsRows 結合
-- 相手が無い行。
CREATE VIEW dbo.NotExistsRows AS
SELECT c.Id FROM dbo.Customers c WHERE NOT EXISTS(SELECT * FROM dbo.Orders o WHERE o.CustomerId=c.Id)
GO
-- @InRows 結合
-- IN の副問い合わせ。
CREATE VIEW dbo.InRows AS
SELECT Id FROM dbo.Customers WHERE Id IN(SELECT CustomerId FROM dbo.Orders)
GO
-- @NotInRowsWithNull 結合
-- NOT IN の副問い合わせに NULL があると、1行も選ばれない。
CREATE VIEW dbo.NotInRowsWithNull AS
SELECT Id FROM dbo.Customers WHERE Id NOT IN(SELECT CustomerId FROM dbo.Orders)
GO
-- @ApplyTop 結合
-- 行ごとに、一番大きい注文を取る。
CREATE VIEW dbo.ApplyTop AS
SELECT c.Id,o.Id AS OrderId FROM dbo.Customers c CROSS APPLY(SELECT TOP(1) Id FROM dbo.Orders WHERE CustomerId=c.Id ORDER BY Total DESC,Id) o
GO
-- @ScalarSubquery 結合
-- 1つの値の副問い合わせ。無ければ NULL。
CREATE VIEW dbo.ScalarSubquery AS
SELECT c.Id,(SELECT MAX(o.Total) FROM dbo.Orders o WHERE o.CustomerId=c.Id) AS Largest FROM dbo.Customers c
GO
-- @ScalarSubqueryMany 結合
-- 1つの値の副問い合わせが2行以上を返すとエラー。
CREATE VIEW dbo.ScalarSubqueryMany AS
SELECT c.Id,(SELECT o.Id FROM dbo.Orders o WHERE o.CustomerId=c.Id) AS OrderId FROM dbo.Customers c
GO
-- @UnionRows 集合
-- 重なりを除く。NULL どうしは同じとみなす。
CREATE VIEW dbo.UnionRows AS
SELECT City FROM dbo.Customers UNION SELECT City FROM dbo.Orders
GO
-- @UnionAllRows 集合
-- 重なりを残す。
-- differs: ビューの一番外側の UNION ALL は、C# では重なった行を1行にする。設計書の「行の重複と戻り値の型」で直すと決めた。実装はまだ
CREATE VIEW dbo.UnionAllRows AS
SELECT City FROM dbo.Customers UNION ALL SELECT City FROM dbo.Orders
GO
-- @IntersectRows 集合
-- 両方にある行。
CREATE VIEW dbo.IntersectRows AS
SELECT City FROM dbo.Customers INTERSECT SELECT City FROM dbo.Orders
GO
-- @ExceptRows 集合
-- 左だけにある行。
CREATE VIEW dbo.ExceptRows AS
SELECT Id FROM dbo.Customers EXCEPT SELECT CustomerId FROM dbo.Orders
GO
-- @DistinctRows 集合
-- 重なりを除く。
CREATE VIEW dbo.DistinctRows AS
SELECT DISTINCT CustomerId,City FROM dbo.Orders
GO
-- @TaxOf 関数
-- 小数の計算と丸め。
-- calls: [{"price": "100.05", "rate": "0.1000"}, {"price": "-0.05", "rate": "0.1000"}, {"price": null, "rate": "0.1000"}, {"price": "9999999.99", "rate": "9.9999"}]
CREATE FUNCTION dbo.TaxOf(@price decimal(9,2),@rate decimal(5,4)) RETURNS decimal(9,2) AS
BEGIN
    RETURN ROUND(@price*@rate,2);
END
GO
-- @SafeQuotient 関数
-- 条件で分ける。
-- calls: [{"a": "7", "b": "2"}, {"a": "-7", "b": "2"}, {"a": "7", "b": "0"}, {"a": "7", "b": null}]
CREATE FUNCTION dbo.SafeQuotient(@a int,@b int) RETURNS int AS
BEGIN
    IF @b=0 RETURN NULL;
    RETURN @a/@b;
END
GO
-- @PlainQuotient 関数
-- 関数の中のエラー。
-- calls: [{"a": "7", "b": "0"}, {"a": "-2147483648", "b": "-1"}, {"a": "9", "b": "3"}]
CREATE FUNCTION dbo.PlainQuotient(@a int,@b int) RETURNS int AS
BEGIN
    RETURN @a/@b;
END
GO
-- @SumTo 関数
-- 変数と繰り返し。
-- calls: [{"n": "10"}, {"n": "0"}, {"n": null}]
CREATE FUNCTION dbo.SumTo(@n int) RETURNS int AS
BEGIN
    DECLARE @i int=0,@total int=0;
    WHILE @i<@n
    BEGIN
        SET @i=@i+1;
        SET @total=@total+@i;
    END;
    RETURN @total;
END
GO
-- @FullName 関数
-- 文字の引数。長すぎる引数は後ろが切れる。
-- calls: [{"first": "山田", "last": "太郎"}, {"first": "abcdefgh", "last": "x "}, {"first": null, "last": "x"}]
CREATE FUNCTION dbo.FullName(@first nvarchar(5),@last nvarchar(5)) RETURNS nvarchar(20) AS
BEGIN
    RETURN @first+N' '+@last;
END
GO
-- @OrdersOf 関数
-- 行を返す関数。
-- calls: [{"customer": "1"}, {"customer": "3"}, {"customer": null}]
CREATE FUNCTION dbo.OrdersOf(@customer int) RETURNS TABLE AS
RETURN SELECT Id,City,Total FROM dbo.Orders WHERE CustomerId=@customer
GO
-- @SortNumbers 手続き
-- 昇順。NULL が先頭。
-- ordered
CREATE PROCEDURE dbo.SortNumbers AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id,Price FROM dbo.Numbers ORDER BY Price,Id;
END
GO
-- @SortNumbersDown 手続き
-- 降順。NULL が最後。
-- ordered
CREATE PROCEDURE dbo.SortNumbersDown AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id,Price FROM dbo.Numbers ORDER BY Price DESC,Id DESC;
END
GO
-- @SortExact 手続き
-- 文字の番号の順。
-- ordered
CREATE PROCEDURE dbo.SortExact AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id,Exact FROM dbo.Texts ORDER BY Exact,Id;
END
GO
-- @SortIgnoresCase 手続き
-- 大文字と小文字を区別しない順。
-- ordered
CREATE PROCEDURE dbo.SortIgnoresCase AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id,Code FROM dbo.Texts WHERE Id IN(1,2,3,4,6,8,16) ORDER BY Code,Id;
END
GO
-- @AddWork 手続き
-- 1行の追加。主キーと一意の制約、検査、必須、長さの違反。
-- calls: [{"id": "4", "code": "four", "amount": "1.25", "stock": "1"}, {"id": "1", "code": "new", "amount": null, "stock": "1"}, {"id": "4", "code": "two", "amount": null, "stock": "1"}, {"id": "4", "code": "TWO ", "amount": null, "stock": "1"}, {"id": "4", "code": "four", "amount": null, "stock": "-1"}, {"id": "4", "code": null, "amount": null, "stock": "1"}, {"id": "4", "code": "abcdefghijk", "amount": null, "stock": "1"}]
CREATE PROCEDURE dbo.AddWork @id int,@code nvarchar(30),@amount decimal(9,2),@stock int AS
BEGIN
    SET NOCOUNT ON;
    INSERT dbo.Work(Id,Code,Amount,Stock) VALUES(@id,@code,@amount,@stock);
END
GO
-- @AddJournal 手続き
-- 参照先が無い行は追加できない。
-- calls: [{"id": "2", "work": "2"}, {"id": "2", "work": "9"}]
CREATE PROCEDURE dbo.AddJournal @id int,@work int AS
BEGIN
    SET NOCOUNT ON;
    INSERT dbo.Journal(Id,WorkId,Note) VALUES(@id,@work,N'added');
END
GO
-- @ChangeStock 手続き
-- 更新と、更新した行の数。
-- calls: [{"limit": "3", "change": "2"}, {"limit": "-5", "change": "2"}, {"limit": "9", "change": "-1"}]
CREATE PROCEDURE dbo.ChangeStock @limit int,@change int AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    UPDATE dbo.Work SET Stock=Stock+@change,Amount=Stock WHERE Stock<=@limit;
    SET @n=@@ROWCOUNT;
    SELECT @n AS Changed;
    RETURN @n;
END
GO
-- @ShiftKeys 手続き
-- 主キーをずらす更新。途中で番号がぶつかっても、最後の状態だけで判定する。
CREATE PROCEDURE dbo.ShiftKeys AS
BEGIN
    SET NOCOUNT ON;
    DELETE FROM dbo.Journal;
    UPDATE dbo.Work SET Id=Id+1;
END
GO
-- @RemoveWork 手続き
-- 参照されている行は消せない。
-- calls: [{"id": "2"}, {"id": "1"}, {"id": "99"}]
CREATE PROCEDURE dbo.RemoveWork @id int AS
BEGIN
    SET NOCOUNT ON;
    DELETE FROM dbo.Work WHERE Id=@id;
END
GO
-- @MoveStock 手続き
-- 取引。失敗したら全部取り消し、エラーをもう一度起こす。
-- calls: [{"from": "1", "to": "2", "count": "5"}, {"from": "1", "to": "2", "count": "6"}]
CREATE PROCEDURE dbo.MoveStock @from int,@to int,@count int AS
BEGIN
    SET NOCOUNT ON;
    BEGIN TRY
        BEGIN TRANSACTION;
        UPDATE dbo.Work SET Stock=Stock+@count WHERE Id=@to;
        UPDATE dbo.Work SET Stock=Stock-@count WHERE Id=@from;
        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT>0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END
GO
-- @UndoAll 手続き
-- 取引の全体を取り消す。
CREATE PROCEDURE dbo.UndoAll AS
BEGIN
    SET NOCOUNT ON;
    BEGIN TRANSACTION;
    INSERT dbo.Work(Id,Code,Stock) VALUES(4,N'four',1);
    SELECT COUNT(*) AS Inside FROM dbo.Work;
    ROLLBACK TRANSACTION;
    SELECT COUNT(*) AS Outside FROM dbo.Work;
END
GO
-- @UndoPart 手続き
-- 取引の途中の場所まで取り消す。
CREATE PROCEDURE dbo.UndoPart AS
BEGIN
    SET NOCOUNT ON;
    BEGIN TRANSACTION;
    INSERT dbo.Work(Id,Code,Stock) VALUES(4,N'four',1);
    SAVE TRANSACTION Half;
    INSERT dbo.Work(Id,Code,Stock) VALUES(5,N'five',1);
    ROLLBACK TRANSACTION Half;
    COMMIT TRANSACTION;
END
GO
-- @CatchFailure 手続き
-- TRY の中のエラーを受け取り、その前の書き込みは残る。
-- calls: [{"divisor": "1"}, {"divisor": "0"}]
CREATE PROCEDURE dbo.CatchFailure @divisor int AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @x int;
    BEGIN TRY
        INSERT dbo.Work(Id,Code,Stock) VALUES(4,N'four',1);
        SET @x=1/@divisor;
        INSERT dbo.Work(Id,Code,Stock) VALUES(5,N'five',1);
    END TRY
    BEGIN CATCH
        SELECT ERROR_NUMBER() AS Number,@x AS X;
    END CATCH;
END
GO
-- @FailInMiddle 手続き
-- TRY の外のエラー。前の書き込みは残る。
CREATE PROCEDURE dbo.FailInMiddle AS
BEGIN
    SET NOCOUNT ON;
    INSERT dbo.Work(Id,Code,Stock) VALUES(4,N'four',1);
    INSERT dbo.Work(Id,Code,Stock) VALUES(1,N'one more',1);
    INSERT dbo.Work(Id,Code,Stock) VALUES(5,N'five',1);
END
GO
-- @ThrowOwn 手続き
-- 自分で決めた番号のエラー。
-- calls: [{"go": "true"}, {"go": "false"}, {"go": null}]
CREATE PROCEDURE dbo.ThrowOwn @go bit AS
BEGIN
    SET NOCOUNT ON;
    IF @go=1 THROW 50010,N'在庫がありません',4;
    SELECT 1 AS Passed;
END
GO
-- @AddAndReturn 手続き
-- 出力引数と戻り値。
-- calls: [{"a": "1", "b": "2", "sum": null}, {"a": "7", "sum": null}, {"a": null, "b": "2", "sum": "9"}]
CREATE PROCEDURE dbo.AddAndReturn @a int,@b int=5,@sum int OUTPUT AS
BEGIN
    SET NOCOUNT ON;
    SET @sum=@a+@b;
    IF @sum>10 RETURN 1;
    RETURN 0;
END
GO
-- @AssignFromRows 手続き
-- 行が無ければ変数は変わらない。値の副問い合わせなら NULL になる。
-- calls: [{"id": "2"}, {"id": "99"}]
CREATE PROCEDURE dbo.AssignFromRows @id int AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @x nvarchar(20)=N'before',@y nvarchar(20)=N'before';
    SELECT @x=Code FROM dbo.Work WHERE Id=@id;
    SET @y=(SELECT Code FROM dbo.Work WHERE Id=@id);
    SELECT @x AS X,@y AS Y;
END
GO
-- @TopRows 手続き
-- 並べた先頭から3行だけ返す。
-- ordered
CREATE PROCEDURE dbo.TopRows AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP(3) Id,P FROM dbo.Operands ORDER BY P,Id;
END
GO
-- @PageRows 手続き
-- 並べた行の途中から、決めた数だけ返す。
-- ordered
-- calls: [{"skip":"2","take":"3"},{"skip":"6","take":"5"},{"skip":"100","take":"3"}]
CREATE PROCEDURE dbo.PageRows @skip int,@take int AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id,A FROM dbo.Operands ORDER BY A,Id OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
END
GO
-- @UnionAllInside 集合
-- 内側の UNION ALL は、重なりを残したまま数える。
CREATE VIEW dbo.UnionAllInside AS
SELECT City,COUNT(*) AS N FROM (SELECT City FROM dbo.Customers UNION ALL SELECT City FROM dbo.Orders) AS s GROUP BY City
GO
-- @CallFunction 関数
-- ビューから関数を呼ぶ。引数は、関数の宣言の長さで切れる。
CREATE VIEW dbo.CallFunction AS
SELECT Id,dbo.FullName(Name+N'12345',N'x') AS Joined FROM dbo.Texts WHERE Id<9
GO
-- @AddWorkCounted 手続き
-- 1行を足し、足した行の数を返す。主キー・一意・検査・NULL・長さの違反を含む。
-- calls: [{"id": "4", "code": "four", "amount": "1.25", "stock": "1"}, {"id": "1", "code": "new", "amount": null, "stock": "1"}, {"id": "4", "code": "two", "amount": null, "stock": "1"}, {"id": "4", "code": "TWO ", "amount": null, "stock": "1"}, {"id": "4", "code": "four", "amount": null, "stock": "-1"}, {"id": "4", "code": null, "amount": null, "stock": "1"}, {"id": "4", "code": "abcdefghijk", "amount": null, "stock": "1"}]
CREATE PROCEDURE dbo.AddWorkCounted @id int,@code nvarchar(20),@amount decimal(9,2),@stock int AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    INSERT INTO dbo.Work(Id,Code,Amount,Stock) VALUES(@id,@code,@amount,@stock);
    SET @n=@@ROWCOUNT;
    SELECT @n AS Added;
END
GO
-- @FailBetweenUpdates 手続き
-- 途中の文が失敗したとき、前の文の変更は残る。
CREATE PROCEDURE dbo.FailBetweenUpdates AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.Work SET Stock=Stock+1 WHERE Id=1;
    UPDATE dbo.Work SET Code=N'two' WHERE Id=3;
    UPDATE dbo.Work SET Stock=Stock+10 WHERE Id=2;
END
