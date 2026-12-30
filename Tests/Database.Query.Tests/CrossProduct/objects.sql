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
-- differs: SQL Server は後ろの空白を無視して比べるので、空の文字と空白は同じ値になる。どちらを返すかは行を読む順番で決まり、SQL Server でも決まっていない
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
-- @DecimalToFloat 型の変換
-- 桁の決まった小数と金額を、浮動小数にする。
CREATE VIEW dbo.DecimalToFloat AS
SELECT Id,CAST(Price AS float) AS FromDecimal,CAST(Cash AS float) AS FromMoney FROM dbo.Numbers WHERE Id>2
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
-- @RankTexts 並び順
-- 文字の順位と、照合順序で同じとみなす文字の組。記号と絵文字は、照合順序の表の違いで並びが変わるので外す。
CREATE VIEW dbo.RankTexts AS
SELECT Id,RANK() OVER(ORDER BY Name) AS Place,COUNT(*) OVER(PARTITION BY Name) AS Same,DENSE_RANK() OVER(ORDER BY Code DESC) AS Dense FROM dbo.Texts WHERE Id<9 OR Id>14
GO
-- @NeighborRows 並び順
-- 前後の行の値。無い行の代わりの値は、読む値の型になる。
CREATE VIEW dbo.NeighborRows AS
SELECT Id,LAG(A) OVER(ORDER BY Id) AS Back,LAG(P,2,-1) OVER(ORDER BY Id) AS Back2,LEAD(M,1,1.23456) OVER(PARTITION BY B ORDER BY Id) AS Ahead,A-LAG(A,1,0) OVER(ORDER BY Id) AS Step FROM dbo.Operands
GO
-- @NeighborTexts 並び順
-- 前後の行の文字。代わりの文字は、列の長さで切られる。
CREATE VIEW dbo.NeighborTexts AS
SELECT Id,LAG(Name) OVER(ORDER BY Id) AS Back,LEAD(Code,2,'none at all') OVER(ORDER BY Id) AS Ahead FROM dbo.Texts
GO
-- @PartTotals 集約
-- 行を減らさずに、同じ組の行を集計する。
CREATE VIEW dbo.PartTotals AS
SELECT Id,COUNT(*) OVER() AS N,COUNT(A) OVER(PARTITION BY B) AS C,SUM(A) OVER(PARTITION BY B) AS S,AVG(A) OVER() AS V,SUM(P) OVER(PARTITION BY B) AS Ps,AVG(P) OVER(PARTITION BY B) AS Pa,MIN(P) OVER(PARTITION BY B) AS Least,MAX(M) OVER() AS Most FROM dbo.Operands
GO
-- @RunningTotals 集約
-- 累計。ORDER BY だけなら、同じ順位の行をまとめて足す。
CREATE VIEW dbo.RunningTotals AS
SELECT Id,SUM(A) OVER(ORDER BY A) AS Tied,SUM(A) OVER(ORDER BY Id ROWS UNBOUNDED PRECEDING) AS Rows1,COUNT(*) OVER(PARTITION BY B ORDER BY A DESC) AS C,MAX(P) OVER(ORDER BY Id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) AS Near FROM dbo.Operands
GO
-- @PastTotals 集約
-- 今の行の入らない範囲。1行も無ければ、数は 0、合計は NULL。
CREATE VIEW dbo.PastTotals AS
SELECT Id,COUNT(*) OVER(ORDER BY Id ROWS BETWEEN 2 PRECEDING AND 1 PRECEDING) AS C,SUM(A) OVER(ORDER BY Id ROWS BETWEEN 2 PRECEDING AND 1 PRECEDING) AS S,MIN(P) OVER(ORDER BY Id ROWS BETWEEN 1 FOLLOWING AND 2 FOLLOWING) AS L FROM dbo.Operands
GO
-- @RankedGroups 集約
-- まとめた後の行に、順位と全体の合計を付ける。
CREATE VIEW dbo.RankedGroups AS
SELECT CustomerId,SUM(Total) AS S,RANK() OVER(ORDER BY SUM(Total) DESC) AS Place,SUM(SUM(Total)) OVER() AS Whole,COUNT(*) OVER() AS N FROM dbo.Orders GROUP BY CustomerId HAVING COUNT(*)>0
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
-- @CastMoneyToFixedText 文字の計算
-- 金額は、長さの決まった文字にするときだけ、右へ寄る。小数は左へ寄る。
CREATE VIEW dbo.CastMoneyToFixedText AS
SELECT Id,'['+CAST(M AS char(12))+']' AS Money,N'['+CONVERT(nchar(24),M,2)+N']' AS Fine,'['+CAST(P AS char(24))+']' AS Price,CAST(M AS varchar(24)) AS Short FROM dbo.Operands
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
-- @LikeEmoji LIKE
-- 古い版の照合順序では、絵文字は無い文字と同じに扱われ、_ にも __ にも合わない。
-- differs: 古い照合順序(SQL_Latin1_General_CP1_CI_AS)は絵文字に重みを持たず、無い文字とみなす。C# は2文字と数える。EmojiEqualsEmpty と同じ理由
CREATE VIEW dbo.LikeEmoji AS
SELECT Id,CASE WHEN Name LIKE N'_' THEN 1 ELSE 0 END AS One,CASE WHEN Name LIKE N'__' THEN 1 ELSE 0 END AS Two,CASE WHEN Name LIKE N'a_b' THEN 1 ELSE 0 END AS Inside FROM dbo.Texts WHERE Id IN(1,13,14)
GO
-- @LikeEmojiExact LIKE
-- 文字の番号で比べる照合順序では、絵文字は2文字と数える。
CREATE VIEW dbo.LikeEmojiExact AS
SELECT Id,CASE WHEN Exact LIKE N'_' THEN 1 ELSE 0 END AS One,CASE WHEN Exact LIKE N'__' THEN 1 ELSE 0 END AS Two,CASE WHEN Exact LIKE N'a__b' THEN 1 ELSE 0 END AS Inside FROM dbo.Texts WHERE Id IN(1,13,14)
GO
-- @LikeEmojiNewer LIKE
-- 新しい版で _SC の付かない照合順序でも、絵文字は2文字と数える。
CREATE VIEW dbo.LikeEmojiNewer AS
SELECT Id,CASE WHEN Name COLLATE Latin1_General_100_CI_AS LIKE N'_' THEN 1 ELSE 0 END AS One,CASE WHEN Name COLLATE Latin1_General_100_CI_AS LIKE N'__' THEN 1 ELSE 0 END AS Two FROM dbo.Texts WHERE Id IN(1,13,14)
GO
-- @LikeEmojiWhole LIKE
-- _SC の付く照合順序では、絵文字は1文字と数える。
CREATE VIEW dbo.LikeEmojiWhole AS
SELECT Id,CASE WHEN Name COLLATE Latin1_General_100_CI_AS_SC LIKE N'_' THEN 1 ELSE 0 END AS One,CASE WHEN Name COLLATE Latin1_General_100_CI_AS_SC LIKE N'__' THEN 1 ELSE 0 END AS Two FROM dbo.Texts WHERE Id IN(1,13,14)
GO
-- @LikeMarked LIKE
-- 濁点の付いた字(1字で書いた字)で探す。_SC の付かない列。Id が 2・5・7 の行は、結合文字で書いてある。
CREATE VIEW dbo.LikeMarked AS
SELECT Id,CASE WHEN Plain LIKE N'が' THEN 1 ELSE 0 END AS Same,
    CASE WHEN Plain LIKE N'が%' THEN 1 ELSE 0 END AS Head,
    CASE WHEN Plain LIKE N'か' THEN 1 ELSE 0 END AS Base,
    CASE WHEN Plain LIKE N'か%' THEN 1 ELSE 0 END AS BaseHead,
    CASE WHEN Plain LIKE N'_' THEN 1 ELSE 0 END AS One,
    CASE WHEN Plain LIKE N'__' THEN 1 ELSE 0 END AS Two,
    CASE WHEN Plain LIKE N'é' THEN 1 ELSE 0 END AS Accent
FROM dbo.Signs WHERE Id NOT IN(9,10)
GO
-- @LikeCombining LIKE
-- 結合文字で書いた濁点の付いた字で探す。_SC の付かない列。
CREATE VIEW dbo.LikeCombining AS
SELECT Id,CASE WHEN Plain LIKE N'が' THEN 1 ELSE 0 END AS Same,
    CASE WHEN Plain LIKE N'が%' THEN 1 ELSE 0 END AS Head,
    CASE WHEN Plain LIKE N'é' THEN 1 ELSE 0 END AS Accent,
    CASE WHEN Plain LIKE N'e%' THEN 1 ELSE 0 END AS AccentHead
FROM dbo.Signs WHERE Id NOT IN(9,10)
GO
-- @LikeEmojiColumn LIKE
-- 絵文字を _ で数える。_SC の付かない列。
CREATE VIEW dbo.LikeEmojiColumn AS
SELECT Id,CASE WHEN Plain LIKE N'_' THEN 1 ELSE 0 END AS One,
    CASE WHEN Plain LIKE N'__' THEN 1 ELSE 0 END AS Two,
    CASE WHEN Plain LIKE N'a_b' THEN 1 ELSE 0 END AS Inside,
    CASE WHEN Plain LIKE N'a__b' THEN 1 ELSE 0 END AS InsideTwo,
    CASE WHEN Plain LIKE N'😀' THEN 1 ELSE 0 END AS Same
FROM dbo.Signs WHERE Id IN(9,10,11,12)
GO
-- @LikeMarkedSc LIKE
-- 濁点の付いた字(1字で書いた字)で探す。_SC の付く列。Id が 2・5・7 の行は、結合文字で書いてある。
CREATE VIEW dbo.LikeMarkedSc AS
SELECT Id,CASE WHEN Whole LIKE N'が' THEN 1 ELSE 0 END AS Same,
    CASE WHEN Whole LIKE N'が%' THEN 1 ELSE 0 END AS Head,
    CASE WHEN Whole LIKE N'か' THEN 1 ELSE 0 END AS Base,
    CASE WHEN Whole LIKE N'か%' THEN 1 ELSE 0 END AS BaseHead,
    CASE WHEN Whole LIKE N'_' THEN 1 ELSE 0 END AS One,
    CASE WHEN Whole LIKE N'__' THEN 1 ELSE 0 END AS Two,
    CASE WHEN Whole LIKE N'é' THEN 1 ELSE 0 END AS Accent
FROM dbo.Signs WHERE Id NOT IN(9,10)
GO
-- @LikeCombiningSc LIKE
-- 結合文字で書いた濁点の付いた字で探す。_SC の付く列。
CREATE VIEW dbo.LikeCombiningSc AS
SELECT Id,CASE WHEN Whole LIKE N'が' THEN 1 ELSE 0 END AS Same,
    CASE WHEN Whole LIKE N'が%' THEN 1 ELSE 0 END AS Head,
    CASE WHEN Whole LIKE N'é' THEN 1 ELSE 0 END AS Accent,
    CASE WHEN Whole LIKE N'e%' THEN 1 ELSE 0 END AS AccentHead
FROM dbo.Signs WHERE Id NOT IN(9,10)
GO
-- @LikeEmojiColumnSc LIKE
-- 絵文字を _ で数える。_SC の付く列。
CREATE VIEW dbo.LikeEmojiColumnSc AS
SELECT Id,CASE WHEN Whole LIKE N'_' THEN 1 ELSE 0 END AS One,
    CASE WHEN Whole LIKE N'__' THEN 1 ELSE 0 END AS Two,
    CASE WHEN Whole LIKE N'a_b' THEN 1 ELSE 0 END AS Inside,
    CASE WHEN Whole LIKE N'a__b' THEN 1 ELSE 0 END AS InsideTwo,
    CASE WHEN Whole LIKE N'😀' THEN 1 ELSE 0 END AS Same
FROM dbo.Signs WHERE Id IN(9,10,11,12)
GO
-- @LikePrefixSplits LIKE
-- 文字と最後の % だけの型は、値の文字と結合文字の間で切れても合う。ほかの形の型は合わない。切れる所だけは、大文字と小文字も同じでなければ合わない。
CREATE VIEW dbo.LikePrefixSplits AS
SELECT Id,CASE WHEN Plain LIKE N'e%' THEN 1 ELSE 0 END AS Lower,CASE WHEN Plain LIKE N'E%' THEN 1 ELSE 0 END AS Upper,CASE WHEN Plain LIKE N'e%%' THEN 1 ELSE 0 END AS Twice,
    CASE WHEN Plain LIKE N'e%' ESCAPE N'!' THEN 1 ELSE 0 END AS Escaped,CASE WHEN Plain LIKE N'%e%' THEN 1 ELSE 0 END AS Inside,
    CASE WHEN Plain COLLATE Japanese_CI_AS LIKE N'e%' THEN 1 ELSE 0 END AS Older,CASE WHEN Plain LIKE N'カ%' THEN 1 ELSE 0 END AS Kana
FROM dbo.Signs WHERE Id NOT IN(9,10)
GO
-- @LikeCombiningEnd LIKE
-- 結合文字だけで終わる型。
-- differs: SQL Server は、% の後ろの結合文字だけの型を無い文字とみなし、どの値にも合う。C# は文字として比べる
CREATE VIEW dbo.LikeCombiningEnd AS
SELECT Id FROM dbo.Signs WHERE Plain LIKE N'%゙'
GO
-- @LikeSignSet LIKE
-- 濁点の付いた字と絵文字を、[ ] で探す。_SC の付かない列。Id が 2・5・7 の行は、結合文字で書いてある。
CREATE VIEW dbo.LikeSignSet AS
SELECT Id,CASE WHEN Plain LIKE N'[が]' THEN 1 ELSE 0 END AS Marked,
    CASE WHEN Plain LIKE N'[^か]' THEN 1 ELSE 0 END AS NotBase,
    CASE WHEN Plain LIKE N'[e]%' THEN 1 ELSE 0 END AS Head,
    CASE WHEN Plain LIKE N'[😀]' THEN 1 ELSE 0 END AS Emoji,
    CASE WHEN Plain LIKE N'a[😀]b' THEN 1 ELSE 0 END AS Inside,
    CASE WHEN Plain LIKE N'[^a]' THEN 1 ELSE 0 END AS Excluded
FROM dbo.Signs
GO
-- @LikeSignSetSc LIKE
-- 濁点の付いた字と絵文字を、[ ] で探す。_SC の付く列。Id が 2・5・7 の行は、結合文字で書いてある。
CREATE VIEW dbo.LikeSignSetSc AS
SELECT Id,CASE WHEN Whole LIKE N'[が]' THEN 1 ELSE 0 END AS Marked,
    CASE WHEN Whole LIKE N'[^か]' THEN 1 ELSE 0 END AS NotBase,
    CASE WHEN Whole LIKE N'[e]%' THEN 1 ELSE 0 END AS Head,
    CASE WHEN Whole LIKE N'[😀]' THEN 1 ELSE 0 END AS Emoji,
    CASE WHEN Whole LIKE N'a[😀]b' THEN 1 ELSE 0 END AS Inside,
    CASE WHEN Whole LIKE N'[^a]' THEN 1 ELSE 0 END AS Excluded
FROM dbo.Signs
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
-- @ExceptUnionAll 集合
-- 引く側が UNION ALL のかたまり。左から順に計算すると、足した行が残ってしまう。
CREATE VIEW dbo.ExceptUnionAll AS
SELECT Id FROM dbo.Customers EXCEPT (SELECT CustomerId FROM dbo.Orders UNION ALL SELECT Id FROM dbo.Orders WHERE Id<=3)
GO
-- @ExceptExcept 集合
-- 引く側が EXCEPT のかたまり。引かれた行は、元の側に残る。
CREATE VIEW dbo.ExceptExcept AS
SELECT Id FROM dbo.Customers EXCEPT (SELECT CustomerId FROM dbo.Orders EXCEPT SELECT Id FROM dbo.Orders WHERE Id=1)
GO
-- @UnionUnionAll 集合
-- 右のかたまりの中に重なりがあっても、外側の UNION が除く。
CREATE VIEW dbo.UnionUnionAll AS
SELECT Id FROM dbo.Customers UNION (SELECT CustomerId FROM dbo.Orders UNION ALL SELECT CustomerId FROM dbo.Orders)
GO
-- @UnionAllIntersect 集合
-- 右だけを INTERSECT してから足す。
CREATE VIEW dbo.UnionAllIntersect AS
SELECT Id FROM dbo.Customers WHERE Id>=3 UNION ALL (SELECT CustomerId FROM dbo.Orders INTERSECT SELECT Id FROM dbo.Orders WHERE Id<=2)
GO
-- @UnionAllFirst 集合
-- 右だけを並べて先頭の1行を取り、それを足す。
CREATE VIEW dbo.UnionAllFirst AS
SELECT Id FROM dbo.Customers UNION ALL SELECT Id FROM (SELECT TOP(1) Id FROM dbo.Orders ORDER BY Id DESC) AS s
GO
-- @UnionIntersect 集合
-- 左を UNION してから INTERSECT する。括弧が無いと、INTERSECT が先になる。
CREATE VIEW dbo.UnionIntersect AS
(SELECT Id FROM dbo.Customers UNION SELECT CustomerId FROM dbo.Orders) INTERSECT SELECT Id FROM dbo.Orders WHERE Id<=2
GO
-- @UnionAllNestedCounted 集合
-- 外側の UNION ALL は重なりを残し、右のかたまりの UNION は重なりを除く。
CREATE VIEW dbo.UnionAllNestedCounted AS
SELECT Id,COUNT(*) AS N FROM (SELECT Id FROM dbo.Customers UNION ALL (SELECT CustomerId FROM dbo.Orders UNION SELECT Id FROM dbo.Orders)) AS s GROUP BY Id
GO
-- @UnionAllIntersectCounted 集合
-- 外側の UNION ALL は重なりを残し、右のかたまりの INTERSECT は重なりを除く。
CREATE VIEW dbo.UnionAllIntersectCounted AS
SELECT Id,COUNT(*) AS N FROM (SELECT Id FROM dbo.Customers UNION ALL (SELECT CustomerId FROM dbo.Orders INTERSECT SELECT Id FROM dbo.Orders)) AS s GROUP BY Id
GO
-- @UnionAllDistinctCounted 集合
-- 右のかたまりは DISTINCT で重なりを除いてから足す。
CREATE VIEW dbo.UnionAllDistinctCounted AS
SELECT Id,COUNT(*) AS N FROM (SELECT Id FROM dbo.Customers UNION ALL SELECT DISTINCT CustomerId FROM dbo.Orders) AS s GROUP BY Id
GO
-- @UnionAllTotalCounted 集合
-- 足す側が、表全体の行の数の1行。同じ値の行があっても残る。
CREATE VIEW dbo.UnionAllTotalCounted AS
SELECT Id,COUNT(*) AS N FROM (SELECT Id FROM dbo.Customers UNION ALL SELECT COUNT(*) FROM dbo.Customers) AS s GROUP BY Id
GO
-- @UnionAllInsideUnion 集合
-- 右のかたまりの中の UNION ALL は、その外の UNION がまとめるので、重なりを残さない。
CREATE VIEW dbo.UnionAllInsideUnion AS
SELECT Id,COUNT(*) AS N FROM (SELECT Id FROM dbo.Customers UNION ALL (SELECT Id FROM dbo.Customers UNION (SELECT CustomerId FROM dbo.Orders UNION ALL SELECT CustomerId FROM dbo.Orders))) AS s GROUP BY Id
GO
-- @UnionLengths 集合
-- 長さの違う文字の列をつなぐ。後ろの空白だけが違う行は1つになる。どちらの書き方が残るかは決まらないので、空白を除いて出す。
-- differs: 大文字と小文字だけが違う行や、後ろの空白だけが違う行を、SQL Server は1行にまとめ、C# は別の行にする。DistinctIgnoresCase と同じ理由
CREATE VIEW dbo.UnionLengths AS
SELECT RTRIM(u.Value) AS Value FROM (SELECT Code AS Value FROM dbo.Texts WHERE Id NOT IN(2,16) UNION SELECT Fixed FROM dbo.Texts WHERE Id NOT IN(2,16)) u
GO
-- @UnionLengthsCounted 集合
-- 長さの違う文字の列をつないだ行の数。大文字と小文字、後ろの空白の違いは、同じとみなす。
-- differs: 大文字と小文字だけが違う行や、後ろの空白だけが違う行を、SQL Server は1行にまとめ、C# は別の行にする。DistinctIgnoresCase と同じ理由
CREATE VIEW dbo.UnionLengthsCounted AS
SELECT COUNT(*) AS N,COUNT(u.Value) AS Filled FROM (SELECT Name AS Value FROM dbo.Texts WHERE Id<>13 UNION SELECT Code FROM dbo.Texts UNION SELECT Fixed FROM dbo.Texts) u
GO
-- @UnionAllLengths 集合
-- 長さの違う文字の列を、そのままつなぐ。長さの決まった列の、後ろの空白は残る。
CREATE VIEW dbo.UnionAllLengths AS
SELECT u.Id,N'['+u.Value+N']' AS Shown,DATALENGTH(u.Value) AS Bytes FROM (SELECT Id,Code AS Value FROM dbo.Texts UNION ALL SELECT Id+100,Fixed FROM dbo.Texts) u
GO
-- @UnionAllLongest 集合
-- 短い列が先でも、つないだ列は長い方の長さになる。切れない。
CREATE VIEW dbo.UnionAllLongest AS
SELECT u.Id,u.Value FROM (SELECT Id,LEFT(Name,2) AS Value FROM dbo.Texts WHERE Id<>14 UNION ALL SELECT Id+100,CONCAT(Name,Code,Fixed) FROM dbo.Texts) u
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
-- @OrderCount 関数
-- 表を読む関数。
-- calls: [{"customer": "1"}, {"customer": "3"}, {"customer": null}]
CREATE FUNCTION dbo.OrderCount(@customer int) RETURNS int AS
BEGIN
    DECLARE @count int=0;
    SELECT @count=COUNT(*) FROM dbo.Orders WHERE CustomerId=@customer;
    RETURN @count;
END
GO
-- @StockOf 関数
-- 書き込む表を読む関数。
-- calls: [{"id": "1"}, {"id": "99"}]
CREATE FUNCTION dbo.StockOf(@id int) RETURNS int AS
BEGIN
    DECLARE @stock int=-1;
    SELECT @stock=Stock FROM dbo.Work WHERE Id=@id;
    RETURN @stock;
END
GO
-- @CountPerCustomer 関数の呼び出し
-- 選ぶ列と条件で、表を読む関数を呼ぶ。
CREATE VIEW dbo.CountPerCustomer AS
SELECT Id,dbo.OrderCount(Id) AS Orders FROM dbo.Customers WHERE dbo.OrderCount(Id)>0
GO
-- @CountPerCity 関数の呼び出し
-- 集約の中で、表を読む関数を呼ぶ。
CREATE VIEW dbo.CountPerCity AS
SELECT City,SUM(dbo.OrderCount(Id)) AS Orders,MAX(dbo.OrderCount(Id)) AS Most FROM dbo.Customers GROUP BY City
GO
-- @CustomersPerCount 関数の呼び出し
-- 表を読む関数の答えで、行をまとめる。
CREATE VIEW dbo.CustomersPerCount AS
SELECT dbo.OrderCount(Id) AS Orders,COUNT(*) AS Customers FROM dbo.Customers GROUP BY dbo.OrderCount(Id)
GO
-- @MostOrders 関数の呼び出し
-- 表の全部の集約の中で、表を読む関数を呼ぶ。
CREATE VIEW dbo.MostOrders AS
SELECT MAX(dbo.OrderCount(Id)) AS Most,MIN(dbo.OrderCount(Id)) AS Least FROM dbo.Customers
GO
-- @CountMatchesOrder 関数の呼び出し
-- 表を読む関数の答えで、表をつなぐ。
CREATE VIEW dbo.CountMatchesOrder AS
SELECT c.Id,o.Id AS OrderId FROM dbo.Customers c JOIN dbo.Orders o ON dbo.OrderCount(c.Id)=o.Id
GO
-- @BusyCustomerOrders 関数の呼び出し
-- 外部結合の条件で、表を読む関数を呼ぶ。
CREATE VIEW dbo.BusyCustomerOrders AS
SELECT c.Id,o.Id AS OrderId FROM dbo.Customers c LEFT JOIN dbo.Orders o ON o.CustomerId=c.Id AND dbo.OrderCount(c.Id)>1
GO
-- @DistinctCounts 関数の呼び出し
-- 重ならない答えだけを返す。
CREATE VIEW dbo.DistinctCounts AS
SELECT DISTINCT dbo.OrderCount(Id) AS Orders FROM dbo.Customers UNION SELECT dbo.OrderCount(CustomerId) FROM dbo.Orders
GO
-- @CountOfUnion 集約
-- 集合演算の結果の、NULL でない行と、全部の行を数える。
CREATE VIEW dbo.CountOfUnion AS
SELECT COUNT(u.City) AS Cities,COUNT(*) AS N FROM (SELECT City FROM dbo.Orders UNION SELECT City FROM dbo.Customers) u
GO
-- @CountOfGroups 集約
-- まとめた結果の、NULL でない行と、全部の行を数える。
CREATE VIEW dbo.CountOfGroups AS
SELECT COUNT(g.Most) AS N,COUNT(*) AS Groups FROM (SELECT City,MAX(Total) AS Most FROM dbo.Orders GROUP BY City) g
GO
-- @GroupedSubqueries 集約
-- まとめた行ごとに、ほかの表を副問い合わせで読む。
CREATE VIEW dbo.GroupedSubqueries AS
SELECT c.City,COUNT(*) AS Customers,(SELECT COUNT(*) FROM dbo.Orders o WHERE o.City=c.City) AS Orders,(SELECT MAX(Total) FROM dbo.Orders) AS Largest
FROM dbo.Customers c GROUP BY c.City
GO
-- @GroupedConditions 集約
-- まとめた列を、LIKE・IN・EXISTS の条件で使う。
CREATE VIEW dbo.GroupedConditions AS
SELECT c.City,CASE WHEN c.City LIKE N'東%' THEN 1 ELSE 0 END AS East,CASE WHEN c.City IN(N'大阪',N'京都') THEN 1 ELSE 0 END AS West,
    CASE WHEN EXISTS(SELECT * FROM dbo.Orders o WHERE o.City=c.City AND o.Total>200) THEN 1 ELSE 0 END AS Large,COUNT(*) AS Customers
FROM dbo.Customers c GROUP BY c.City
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
-- @CallFunctions 手続き
-- 変数の値、条件、選ぶ列で、関数を呼ぶ。関数の中のエラーで、その文は何もしない。
-- calls: [{"customer": "1", "divisor": "3"}, {"customer": "1", "divisor": "0"}, {"customer": "99", "divisor": "1"}, {"customer": null, "divisor": null}]
CREATE PROCEDURE dbo.CallFunctions @customer int,@divisor int AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @count int=dbo.OrderCount(@customer),@part int=-1;
    SET @part=dbo.PlainQuotient(@count*10,@divisor);
    IF dbo.StockOf(@divisor)>1 SET @part=@part+dbo.StockOf(@divisor);
    SELECT @count AS Orders,@part AS Part,dbo.FullName(N'a',N'b') AS Name;
    SELECT Id,dbo.OrderCount(Id)+@count AS Orders FROM dbo.Customers WHERE dbo.OrderCount(Id)>0;
END
GO
-- @FunctionSeesWrites 手続き
-- 前の文で書いた行を、関数が読む。書き込みの値と条件でも関数を呼ぶ。
CREATE PROCEDURE dbo.FunctionSeesWrites AS
BEGIN
    SET NOCOUNT ON;
    INSERT dbo.Work(Id,Code,Stock) VALUES(4,N'four',dbo.StockOf(1)+100);
    SELECT dbo.StockOf(4) AS Added,dbo.StockOf(1) AS Base;
    UPDATE dbo.Work SET Stock=dbo.OrderCount(Id)+dbo.PlainQuotient(Id*10,3) WHERE dbo.StockOf(Id)>1;
    SELECT Id,Stock,dbo.StockOf(Id) AS Again FROM dbo.Work;
    DELETE dbo.Work WHERE Id=dbo.PlainQuotient(9,2);
    SELECT dbo.StockOf(4) AS Gone;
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
-- @RowsOfNestedSets 手続き
-- 手続きが返す行。外側の UNION ALL は重なりを残し、右のかたまりの INTERSECT は重なりを除く。
-- calls: [{"last": "9"}]
CREATE PROCEDURE dbo.RowsOfNestedSets @last int AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id FROM dbo.Customers WHERE Id<@last UNION ALL (SELECT CustomerId FROM dbo.Orders INTERSECT SELECT Id FROM dbo.Orders);
END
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
GO
-- @TempRows 一時表
-- 一時表へ入れて、直して、消して、読む。
CREATE PROCEDURE dbo.TempRows AS
BEGIN
    SET NOCOUNT ON;
    CREATE TABLE #picked(Id int NOT NULL PRIMARY KEY,City nvarchar(20) COLLATE DATABASE_DEFAULT NULL,Total decimal(9,2) NULL);
    INSERT #picked(Id,City,Total) SELECT Id,City,Total FROM dbo.Orders;
    UPDATE #picked SET City=N'未定' WHERE City IS NULL;
    DELETE FROM #picked WHERE Total<50;
    SELECT p.Id,p.City,c.Name FROM #picked p LEFT JOIN dbo.Customers c ON c.City=p.City AND c.Id<3;
    DROP TABLE #picked;
END
GO
-- @TempUndone 一時表
-- 取引と途中の場所の取り消しで、一時表の行も元へ戻る。
CREATE PROCEDURE dbo.TempUndone AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @half int,@all int;
    CREATE TABLE #t(Id int NOT NULL);
    INSERT #t(Id) VALUES(1);
    BEGIN TRANSACTION;
    INSERT #t(Id) VALUES(2);
    SAVE TRANSACTION Half;
    INSERT #t(Id) VALUES(3);
    ROLLBACK TRANSACTION Half;
    SELECT @half=COUNT(*) FROM #t;
    ROLLBACK TRANSACTION;
    SELECT @all=COUNT(*) FROM #t;
    SELECT @half AS Half,@all AS Outside;
END
GO
-- @TempRules 一時表
-- 一時表の主キー・一意・検査・必須・長さの違反。違反した文の行は1つも入らない。
-- calls: [{"id": "4", "code": "four", "stock": "1"}, {"id": "1", "code": "new", "stock": "1"}, {"id": "4", "code": "two", "stock": "1"}, {"id": "4", "code": "four", "stock": "-1"}, {"id": "4", "code": null, "stock": "1"}, {"id": "4", "code": "abcdefghijk", "stock": "1"}]
CREATE PROCEDURE dbo.TempRules @id int,@code nvarchar(30),@stock int AS
BEGIN
    SET NOCOUNT ON;
    CREATE TABLE #t(Id int NOT NULL PRIMARY KEY,Code nvarchar(10) COLLATE DATABASE_DEFAULT NOT NULL UNIQUE,Stock int NOT NULL CHECK(Stock>=0));
    INSERT #t(Id,Code,Stock) SELECT Id,Code,Stock FROM dbo.Work;
    BEGIN TRY
        INSERT #t(Id,Code,Stock) VALUES(9,N'nine',1),(@id,@code,@stock);
    END TRY
    BEGIN CATCH
        SELECT ERROR_NUMBER() AS Number;
    END CATCH;
    SELECT Id,Code,Stock FROM #t;
END
GO
-- @TempNumbered 一時表
-- 番号の列。並べた順に付き、取り消しても番号は戻らない。
CREATE PROCEDURE dbo.TempNumbered AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @last int;
    CREATE TABLE #t(No int IDENTITY(10,5),Id int NOT NULL);
    INSERT #t(Id) SELECT Id FROM dbo.Orders WHERE Total>90 ORDER BY Total DESC,Id;
    BEGIN TRANSACTION;
    INSERT #t(Id) VALUES(100);
    ROLLBACK TRANSACTION;
    INSERT #t(Id) VALUES(200);
    SET @last=SCOPE_IDENTITY();
    SELECT No,Id FROM #t;
    SELECT @last AS Last;
END
GO
-- @TempInto 一時表
-- SELECT … INTO で、行の形も作る。
CREATE PROCEDURE dbo.TempInto AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    SELECT c.Id,c.Name,o.Total*2 AS Twice INTO #t FROM dbo.Customers c JOIN dbo.Orders o ON o.CustomerId=c.Id;
    SET @n=@@ROWCOUNT;
    SELECT Id,Name,Twice FROM #t;
    SELECT @n AS N;
END
GO
-- @VariableRowsKept 表変数
-- 取引と途中の場所を取り消しても、表変数の行は残る。
CREATE PROCEDURE dbo.VariableRowsKept AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @t TABLE(Id int NOT NULL);
    INSERT @t(Id) VALUES(1);
    BEGIN TRANSACTION;
    INSERT @t(Id) VALUES(2);
    INSERT dbo.Work(Id,Code,Stock) VALUES(4,N'four',1);
    SAVE TRANSACTION Half;
    INSERT @t(Id) VALUES(3);
    ROLLBACK TRANSACTION Half;
    ROLLBACK TRANSACTION;
    SELECT Id FROM @t;
END
GO
-- @VariableRowsInLoop 表変数
-- 繰り返しの中で宣言しても、前の回の行が残る。
CREATE PROCEDURE dbo.VariableRowsInLoop AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @i int=0,@n int;
    WHILE @i<3
    BEGIN
        DECLARE @t TABLE(Id int NOT NULL);
        INSERT @t(Id) VALUES(@i);
        SET @i=@i+1;
    END;
    SELECT @n=COUNT(*) FROM @t;
    SELECT @n AS N;
END
GO
-- @VariableRowsFailed 表変数
-- 途中で失敗した文の行は、1つも入らない。
CREATE PROCEDURE dbo.VariableRowsFailed AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @t TABLE(Id int NOT NULL PRIMARY KEY);
    INSERT @t(Id) VALUES(1);
    BEGIN TRY
        INSERT @t(Id) VALUES(2),(1);
    END TRY
    BEGIN CATCH
        SELECT ERROR_NUMBER() AS Number;
    END CATCH;
    SELECT Id FROM @t;
END
GO
-- @TempTwo 一時表
-- 並べた先頭だけを、列の名前を書かずに入れる。まとめた行を、もう1つの一時表へ入れる。
CREATE PROCEDURE dbo.TempTwo AS
BEGIN
    SET NOCOUNT ON;
    CREATE TABLE #t(Id int NOT NULL,Total decimal(9,2) NULL);
    INSERT #t SELECT TOP(3) Id,Total FROM dbo.Orders ORDER BY Total DESC,Id DESC;
    SELECT Id,Total FROM #t;
    DROP TABLE #t;
    CREATE TABLE #city(City nvarchar(20) COLLATE DATABASE_DEFAULT NULL,N int NOT NULL);
    INSERT #city(City,N) SELECT City,COUNT(*) FROM dbo.Orders GROUP BY City;
    SELECT N,City FROM #city WHERE N>1;
END
GO
-- @TempInBranch 一時表
-- IF の中で作った一時表を、同じ並びの中で使う。空の表を読む。
-- calls: [{"id": "1"}, {"id": "9"}]
CREATE PROCEDURE dbo.TempInBranch @id int AS
BEGIN
    SET NOCOUNT ON;
    IF @id<5
    BEGIN
        CREATE TABLE #t(Id int NOT NULL PRIMARY KEY);
        IF NOT EXISTS(SELECT 1 FROM #t) INSERT #t(Id) VALUES(@id);
        SELECT o.Id,o.City FROM dbo.Orders o WHERE o.CustomerId IN(SELECT Id FROM #t);
        DROP TABLE #t;
    END;
    SELECT @id AS Id;
END
GO
-- @VariableRowsJoined 表変数
-- 表変数へ集めた値で、ほかの表を直す。行ごとの値は、ほかの表を副問い合わせして決める。
CREATE PROCEDURE dbo.VariableRowsJoined AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int,@best decimal(9,2);
    DECLARE @sum TABLE(CustomerId int NOT NULL PRIMARY KEY,Total decimal(9,2) NULL,Name nvarchar(20) NULL);
    INSERT @sum(CustomerId,Total,Name)
        SELECT w.Id,(SELECT SUM(o.Total) FROM dbo.Orders o WHERE o.CustomerId=w.Id),(SELECT c.Name FROM dbo.Customers c WHERE c.Id=w.Id) FROM dbo.Work w;
    UPDATE w SET Amount=s.Total FROM dbo.Work w JOIN @sum s ON s.CustomerId=w.Id WHERE s.Total IS NOT NULL;
    SET @n=@@ROWCOUNT;
    SELECT @best=MAX(Total) FROM @sum;
    SELECT @n AS N,@best AS Best;
    SELECT s.CustomerId,s.Total,s.Name FROM @sum s WHERE EXISTS(SELECT 1 FROM dbo.Orders o WHERE o.CustomerId=s.CustomerId);
    DELETE FROM dbo.Work WHERE Id IN(SELECT CustomerId FROM @sum WHERE Total IS NULL);
END
GO
-- @VariableRowsRules 表変数
-- 既定値、検査、2つの列の主キー、書かない列、DEFAULT VALUES、自分の値での直しと消し。
-- calls: [{"id": "1", "kind": "a"}, {"id": "2", "kind": "A "}, {"id": "9", "kind": "abcd"}, {"id": "-1", "kind": "b"}]
CREATE PROCEDURE dbo.VariableRowsRules @id int,@kind nvarchar(10) AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    DECLARE @t TABLE(Id int NOT NULL DEFAULT(7),Kind nvarchar(3) NOT NULL DEFAULT N'z',Price money NULL DEFAULT 1.5,At date NULL,Note varchar(5) NULL,PRIMARY KEY(Id,Kind),CHECK(Id>0 AND Price<100));
    INSERT @t(Id,Kind) VALUES(1,N'b'),(2,N'a'),(3,DEFAULT);
    INSERT @t DEFAULT VALUES;
    BEGIN TRY
        INSERT @t(Kind,Id,Price,At,Note) VALUES(@kind,@id,2,'2024-02-29',12345);
    END TRY
    BEGIN CATCH
        SELECT ERROR_NUMBER() AS Number;
    END CATCH;
    UPDATE @t SET Price=Price*2,Id+=10,Note=Kind WHERE Id<3;
    SET @n=@@ROWCOUNT;
    BEGIN TRY
        UPDATE t SET t.Price=Price*30 FROM @t t WHERE t.Id>=7;
    END TRY
    BEGIN CATCH
        SELECT ERROR_NUMBER() AS Number;
    END CATCH;
    DELETE @t WHERE Kind=N'Z' AND Id=3;
    SELECT @n AS N,@@ROWCOUNT AS M;
    SELECT Id,Kind,Price,At,Note FROM @t;
END
GO
-- @VariableRowsSame 表変数
-- 同じ値の行も別の行として残る。重なりを除く、足し合わせる、並べて先頭を取る。
CREATE PROCEDURE dbo.VariableRowsSame AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @t TABLE(City nvarchar(20) NULL,Total decimal(9,2) NULL);
    INSERT @t(City,Total) SELECT City,Total FROM dbo.Orders;
    INSERT @t(City,Total) SELECT City,Total FROM @t;
    SELECT City,COUNT(*) AS N,SUM(Total) AS Total FROM @t GROUP BY City;
    SELECT DISTINCT City FROM @t;
    SELECT TOP(3) City,Total FROM @t ORDER BY Total DESC,City;
    SELECT a.City,b.Total FROM @t a JOIN @t b ON a.City=b.City AND a.Total<b.Total;
    SELECT Name,(SELECT MAX(Total) FROM @t t WHERE t.City=c.City) AS Best FROM dbo.Customers c;
END
GO
-- @VariableRowsCursor 表変数
-- 表変数の行を1行ずつ読む。読んでいる間に、同じ表変数へは書かない。
CREATE PROCEDURE dbo.VariableRowsCursor AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @id int,@name nvarchar(20),@sum int=0;
    DECLARE @t TABLE(Id int NOT NULL PRIMARY KEY);
    INSERT @t(Id) SELECT Id FROM dbo.Work;
    DECLARE r CURSOR LOCAL FAST_FORWARD FOR SELECT t.Id,(SELECT c.Name FROM dbo.Customers c WHERE c.Id=t.Id) FROM @t t;
    OPEN r;
    FETCH NEXT FROM r INTO @id,@name;
    WHILE @@FETCH_STATUS=0
    BEGIN
        UPDATE dbo.Work SET Code=@name WHERE Id=@id;
        SET @sum+=@id;
        FETCH NEXT FROM r INTO @id,@name;
    END;
    CLOSE r;
    DEALLOCATE r;
    SELECT @sum AS S;
END
GO
-- @VariableRowsRead 表変数
-- 表変数の行を、ほかの表の値で直す。
CREATE PROCEDURE dbo.VariableRowsRead AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @t TABLE(Id int NOT NULL,Name nvarchar(20) NULL);
    INSERT @t(Id) SELECT Id FROM dbo.Work;
    UPDATE t SET Name=c.Name FROM @t t JOIN dbo.Customers c ON c.Id=t.Id;
    SELECT Id,Name FROM @t;
END
GO
-- @InsertTop 行を選んで追加
-- 並べた先頭だけを入れる。列の名前を書かない。
CREATE PROCEDURE dbo.InsertTop AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @t TABLE(No int IDENTITY,Id int NOT NULL,Total decimal(9,2) NULL);
    INSERT @t SELECT TOP(3) Id,Total FROM dbo.Orders ORDER BY Total DESC,Id DESC;
    SELECT No,Id,Total FROM @t;
END
GO
-- @InsertSets 行を選んで追加
-- 重なりを除いてから入れる。自分の行を読んで自分へ入れても、増えた行は読まない。
CREATE PROCEDURE dbo.InsertSets AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @t TABLE(City nvarchar(20) NULL);
    DECLARE @a int,@b int,@c int;
    INSERT @t(City) SELECT DISTINCT City FROM dbo.Orders;
    SET @a=@@ROWCOUNT;
    INSERT @t(City) SELECT City FROM dbo.Customers UNION SELECT N'京都';
    SET @b=@@ROWCOUNT;
    INSERT @t(City) SELECT City FROM @t;
    SET @c=@@ROWCOUNT;
    SELECT @a AS A,@b AS B,@c AS C;
    SELECT City FROM @t;
END
GO
-- @InsertDefaults 行を選んで追加
-- 列を1つも書かない追加。
CREATE PROCEDURE dbo.InsertDefaults AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @t TABLE(No int IDENTITY,City nvarchar(20) NULL,Stock int NOT NULL DEFAULT 7);
    INSERT @t DEFAULT VALUES;
    INSERT @t DEFAULT VALUES;
    SELECT No,City,Stock FROM @t;
END
GO
-- @InsertDefaultRow 行を選んで追加
-- 列を1つも書かない追加。既定値の無い、NULL を許さない列があるので入らない。
CREATE PROCEDURE dbo.InsertDefaultRow AS
BEGIN
    SET NOCOUNT ON;
    INSERT dbo.Work DEFAULT VALUES;
END
GO
-- @InsertSetsHere 行を選んで追加
-- 重なりを除いた行を、普通の表へ入れる。列の名前を書かない追加と、自分の行を読む追加を含む。
CREATE PROCEDURE dbo.InsertSetsHere AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    DECLARE @a int,@b int,@c int,@d int,@e int;
    BEGIN TRANSACTION;
    INSERT INTO dbo.Work(Id,Code,Stock) SELECT DISTINCT CustomerId+20,N'd'+CONVERT(nvarchar(5),CustomerId),0 FROM dbo.Orders WHERE CustomerId IS NOT NULL;
    SET @a=@@ROWCOUNT;
    INSERT dbo.Work(Id,Code,Amount,Stock) SELECT Id+30,N'u',Total,1 FROM dbo.Orders WHERE Id=1 UNION SELECT CustomerId+30,N'u',Total,1 FROM dbo.Orders WHERE Id=1;
    SET @b=@@ROWCOUNT;
    INSERT dbo.Work(Id,Code,Stock) SELECT q.Id+40,N'i'+CONVERT(nvarchar(5),q.Id),2 FROM (SELECT Id FROM dbo.Customers INTERSECT SELECT CustomerId FROM dbo.Orders) q;
    SET @c=@@ROWCOUNT;
    INSERT dbo.Work(Id,Code,Stock) SELECT Id+50,N'e'+CONVERT(nvarchar(5),Id),3 FROM dbo.Customers EXCEPT SELECT CustomerId+50,N'e'+CONVERT(nvarchar(5),CustomerId),3 FROM dbo.Orders;
    SET @d=@@ROWCOUNT;
    INSERT dbo.Work SELECT Id+100,Code+N'x',Amount,Stock+1 FROM dbo.Work;
    SET @e=@@ROWCOUNT;
    COMMIT;
    SELECT @a AS A,@b AS B,@c AS C,@d AS D,@e AS E;
END
GO
-- @InsertSorted 行を選んで追加
-- 並べた先頭だけを入れる。件数は定数と変数。選んでいない列と式でも並べる。
-- calls: [{"count": "2"}, {"count": "0"}, {"count": "100"}, {"count": null}]
CREATE PROCEDURE dbo.InsertSorted @count int AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    DECLARE @a int,@b int;
    BEGIN TRANSACTION;
    INSERT dbo.Work SELECT TOP(3) Id+10,N'a'+CONVERT(nvarchar(5),Id),Total,CustomerId FROM dbo.Orders WHERE CustomerId IS NOT NULL ORDER BY Total DESC,Id DESC;
    SET @a=@@ROWCOUNT;
    INSERT dbo.Work(Id,Code,Stock) SELECT TOP(@count) Id+20,N'b'+CONVERT(nvarchar(5),Id),1 FROM dbo.Orders ORDER BY LEN(City)+ISNULL(CustomerId,5),Id DESC;
    SET @b=@@ROWCOUNT;
    INSERT dbo.Work(Id,Code,Stock) SELECT Id+30,N'c'+CONVERT(nvarchar(5),Id),Total*3 FROM dbo.Orders WHERE Total IS NOT NULL ORDER BY Total*3 DESC;
    COMMIT;
    SELECT @a AS A,@b AS B;
END
GO
-- @InsertMixedTypes 行を選んで追加
-- 型の違う行をつないで入れる。先に共通の型へそろえ、その後で列の型へ変換する。
-- calls: [{"text": "4"}, {"text": "4.9"}, {"text": "x"}]
CREATE PROCEDURE dbo.InsertMixedTypes @text nvarchar(10) AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRANSACTION;
    INSERT dbo.Work(Id,Code,Stock) SELECT 10,N'a',@text UNION ALL SELECT 11,N'b',7.8;
    INSERT dbo.Work(Id,Code,Stock) SELECT 20,N'c',CONVERT(decimal(9,2),1.2) UNION SELECT 21,N'd',CONVERT(decimal(9,2),1.9);
    COMMIT;
END
GO
-- @InsertAfterDistinct 行を選んで追加
-- 重なりを除くのは、列の型へ変換する前。変換した後で同じ番号になる行は、主キーの重なりになる。
CREATE PROCEDURE dbo.InsertAfterDistinct AS
BEGIN
    SET NOCOUNT ON;
    INSERT dbo.Work(Id,Code,Stock) SELECT 10.2,N'a',0 UNION SELECT 10.4,N'b',0;
END
GO
-- @ReturnDistinct 手続き
-- 重なりを除いた行を、並べて返す。
-- ordered
CREATE PROCEDURE dbo.ReturnDistinct AS
BEGIN
    SET NOCOUNT ON;
    SELECT DISTINCT City,CustomerId FROM dbo.Orders ORDER BY CustomerId DESC,City;
END
GO
-- @ReturnUnion 手続き
-- 2つの問い合わせの行を、重なりを除いてつなぎ、並べて返す。変数の値を含む。
-- ordered
CREATE PROCEDURE dbo.ReturnUnion AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    SELECT @n=COUNT(*) FROM dbo.Orders;
    SELECT Id,Name,@n AS N FROM dbo.Customers UNION SELECT Id,City,@n FROM dbo.Orders ORDER BY Id DESC,Name;
END
GO
-- @ReturnExcept 手続き
-- 片方にだけある行を、並べて返す。
-- ordered
CREATE PROCEDURE dbo.ReturnExcept AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id FROM dbo.Customers EXCEPT SELECT CustomerId FROM dbo.Orders ORDER BY Id DESC;
END
GO
-- @ReturnSorted 手続き
-- 結果の列に無い式で並べる。並べた最後の値を変数へ入れる。
-- ordered
CREATE PROCEDURE dbo.ReturnSorted AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @last nvarchar(20);
    SELECT @last=City FROM dbo.Orders WHERE City IS NOT NULL ORDER BY Total*Id;
    SELECT Id,City,@last AS Last FROM dbo.Orders ORDER BY ISNULL(CustomerId,3)*10-Id DESC;
END
GO
-- @UpdateFromJoin 結合した更新
-- 相手の行の値で直す。相手の無い行は変わらない。
CREATE PROCEDURE dbo.UpdateFromJoin AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    UPDATE w SET Amount=o.Total,Stock=w.Stock+o.CustomerId FROM dbo.Work w JOIN dbo.Orders o ON o.Id=w.Id WHERE o.Id<3;
    SET @n=@@ROWCOUNT;
    SELECT @n AS Changed;
END
GO
-- @UpdateFromAlone 結合した更新
-- 相手の表が無く、別の名前を付けただけの形。
CREATE PROCEDURE dbo.UpdateFromAlone AS
BEGIN
    SET NOCOUNT ON;
    UPDATE w SET Stock+=10,Code=w.Code+N'!' FROM dbo.Work AS w WHERE w.Id>1;
END
GO
-- @UpdateFromComma 結合した更新
-- 直す表を FROM に書かない形。直す表だけを見る条件を含む。
CREATE PROCEDURE dbo.UpdateFromComma AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    UPDATE dbo.Work SET Stock+=o.CustomerId FROM dbo.Orders o WHERE o.Id=Work.Id AND Work.Stock>0;
    SET @n=@@ROWCOUNT;
    SELECT @n AS Changed;
END
GO
-- @UpdateFromThree 結合した更新
-- 3つの表。相手どうしの結合と、相手を見ない値を含む。
CREATE PROCEDURE dbo.UpdateFromThree AS
BEGIN
    SET NOCOUNT ON;
    UPDATE w SET Amount=o.Total+c.Id,Stock=0 FROM dbo.Orders o JOIN dbo.Work w ON w.Id=o.Id JOIN dbo.Customers c ON c.Id=o.CustomerId AND c.Id>w.Id-2 WHERE c.City IS NOT NULL;
END
GO
-- @UpdateFromBroken 結合した更新
-- 途中の行で検査に合わなければ、1行も変わらない。
CREATE PROCEDURE dbo.UpdateFromBroken AS
BEGIN
    SET NOCOUNT ON;
    UPDATE w SET Stock=o.CustomerId-2 FROM dbo.Work w JOIN dbo.Orders o ON o.Id=w.Id WHERE o.CustomerId IS NOT NULL;
END
GO
-- @UpdateFromText 結合した更新
-- 相手が1行に決まるか分からないときは、文字の値を入れられない。
CREATE PROCEDURE dbo.UpdateFromText AS
BEGIN
    SET NOCOUNT ON;
    UPDATE w SET Code=o.City+CONVERT(nvarchar(5),w.Id) FROM dbo.Work w JOIN dbo.Orders o ON o.CustomerId=w.Id AND o.City=N'大阪';
END
GO
-- @UpdateFromLeft 結合した更新
-- 左の行を全部残す結合なら、相手の無い行は NULL で直す。
CREATE PROCEDURE dbo.UpdateFromLeft AS
BEGIN
    SET NOCOUNT ON;
    UPDATE w SET Amount=j.Id FROM dbo.Work w LEFT JOIN dbo.Journal j ON j.WorkId=w.Id;
END
GO
-- @UpdateFromSame 結合した更新
-- 相手の行が2つ以上でも、値が同じなら1回だけ直す。
CREATE PROCEDURE dbo.UpdateFromSame AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    UPDATE w SET Stock=o.CustomerId*10 FROM dbo.Work w JOIN dbo.Orders o ON o.CustomerId=w.Id;
    SET @n=@@ROWCOUNT;
    SELECT @n AS Changed;
END
GO
-- @UpdateFromGrouped 結合した更新
-- まとめた相手で直す。
CREATE PROCEDURE dbo.UpdateFromGrouped AS
BEGIN
    SET NOCOUNT ON;
    UPDATE w SET Amount=g.Total,Stock=g.N FROM dbo.Work w JOIN(SELECT CustomerId,SUM(Total) AS Total,COUNT(*) AS N FROM dbo.Orders GROUP BY CustomerId) g ON g.CustomerId=w.Id;
END
GO
-- @UpdateFromSelf 結合した更新
-- 同じ表どうし。値は、更新する前の行から求める。
CREATE PROCEDURE dbo.UpdateFromSelf AS
BEGIN
    SET NOCOUNT ON;
    UPDATE w SET Stock=x.Stock FROM dbo.Work w JOIN dbo.Work x ON x.Id=4-w.Id;
END
GO
-- @MergeRows 照合して書く
-- 合う行を直すか消し、無い行を足し、相手に無い行を消す。
CREATE PROCEDURE dbo.MergeRows AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    DELETE FROM dbo.Journal;
    MERGE dbo.Work AS t USING(VALUES(1,N'one',0),(2,N'two',20),(4,N'four',40)) AS s(Id,Code,Stock) ON t.Id=s.Id
        WHEN MATCHED AND s.Stock=0 THEN DELETE
        WHEN MATCHED THEN UPDATE SET Stock=s.Stock
        WHEN NOT MATCHED THEN INSERT(Id,Code,Stock) VALUES(s.Id,s.Code,s.Stock)
        WHEN NOT MATCHED BY SOURCE THEN DELETE;
    SET @n=@@ROWCOUNT;
    SELECT @n AS Changed;
END
GO
-- @MergeTwice 照合して書く
-- 1つの行を2回直すとエラーになり、何も変わらない。2回とも消すなら通る。
-- calls: [{"remove": "false"}, {"remove": "true"}]
CREATE PROCEDURE dbo.MergeTwice @remove bit AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    MERGE dbo.Work AS t USING(VALUES(2),(2)) AS s(Id) ON t.Id=s.Id
        WHEN MATCHED AND @remove=1 THEN DELETE
        WHEN MATCHED THEN UPDATE SET Stock=9;
    SET @n=@@ROWCOUNT;
    SELECT @n AS Changed;
END
GO
-- @MergeSwap 照合して書く
-- 照合は、始めた時の行で1回だけ行う。一意の値を入れ替えられる。
CREATE PROCEDURE dbo.MergeSwap AS
BEGIN
    SET NOCOUNT ON;
    MERGE dbo.Work AS t USING(VALUES(1,N'two'),(2,N'one')) AS s(Id,Code) ON t.Id=s.Id
        WHEN MATCHED THEN UPDATE SET Code=s.Code;
END
GO
-- @MergeNarrowed 照合して書く
-- 相手が2つあっても、WHEN の条件を通るのが1つなら、エラーにならない。
CREATE PROCEDURE dbo.MergeNarrowed AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    MERGE dbo.Work AS t USING(VALUES(2,7),(2,8),(3,1)) AS s(Id,Stock) ON t.Id=s.Id
        WHEN MATCHED AND s.Stock>7 THEN UPDATE SET Stock=s.Stock;
    SET @n=@@ROWCOUNT;
    SELECT @n AS Changed;
END
GO
-- @MergeMovesKeys 照合して書く
-- 主キーを入れ替える。ほかの表から参照されている行も動かせる。
CREATE PROCEDURE dbo.MergeMovesKeys AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    MERGE dbo.Work AS t USING(VALUES(1,2),(2,1)) AS s(Id,NewId) ON t.Id=s.Id
        WHEN MATCHED THEN UPDATE SET Id=s.NewId;
    SET @n=@@ROWCOUNT;
    SELECT @n AS Changed;
END
GO
-- @MergeBreaks 照合して書く
-- 制約に違反すると、同じ文のほかの書き込みも残らない。1 は同じ行を2つ足す、2 は一意、3 は検査、4 は外部キー。
-- calls: [{"kind": "1"}, {"kind": "2"}, {"kind": "3"}, {"kind": "4"}]
CREATE PROCEDURE dbo.MergeBreaks @kind int AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    MERGE dbo.Work AS t USING(SELECT Id,Code,Stock FROM (VALUES(1,2,N'two',30),(1,8,N'x',1),(1,8,N'x',1),(2,2,N'two',30),(2,9,N'one',1),(3,2,N'two',30),(3,9,N'y',-1),(4,2,N'two',30)) AS a(Kind,Id,Code,Stock) WHERE Kind=@kind) AS s ON t.Id=s.Id
        WHEN MATCHED THEN UPDATE SET Stock=s.Stock
        WHEN NOT MATCHED THEN INSERT(Id,Code,Stock) VALUES(s.Id,s.Code,s.Stock)
        WHEN NOT MATCHED BY SOURCE AND @kind=4 THEN DELETE;
    SET @n=@@ROWCOUNT;
    SELECT @n AS Changed;
END
GO
-- @MergeNulls 照合して書く
-- NULL どうしは合わないので、行を足す。
CREATE PROCEDURE dbo.MergeNulls AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    MERGE dbo.Work AS t USING(VALUES(4,CAST(NULL AS decimal(9,2))),(5,10.50)) AS s(Id,Amount) ON t.Amount=s.Amount
        WHEN MATCHED THEN UPDATE SET Stock=50
        WHEN NOT MATCHED THEN INSERT(Id,Code,Amount,Stock) VALUES(s.Id,CONCAT(N'n',s.Id),s.Amount,1);
    SET @n=@@ROWCOUNT;
    SELECT @n AS Changed;
END
GO
-- @MergeGrouped 照合して書く
-- 相手をほかの表からまとめて作る。値は、直す行の今の値と相手の値の両方から求める。
CREATE PROCEDURE dbo.MergeGrouped AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    MERGE dbo.Work AS t USING(SELECT CustomerId,SUM(Total) AS Total,COUNT(*) AS N FROM dbo.Orders WHERE CustomerId IS NOT NULL GROUP BY CustomerId) AS s ON t.Id=s.CustomerId
        WHEN MATCHED THEN UPDATE SET Amount=s.Total,Stock=t.Stock+s.N
        WHEN NOT MATCHED THEN INSERT(Id,Code,Amount,Stock) VALUES(s.CustomerId,N'new',s.Total,s.N);
    SET @n=@@ROWCOUNT;
    SELECT @n AS Changed;
END
GO
-- @MergeSameTable 照合して書く
-- 書く表を相手にも読む。相手の行は、書く前の行のままになる。
CREATE PROCEDURE dbo.MergeSameTable AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    MERGE dbo.Work AS t USING(SELECT Id+1 AS Id,Stock FROM dbo.Work) AS s ON t.Id=s.Id
        WHEN MATCHED THEN UPDATE SET Stock=t.Stock*10+s.Stock
        WHEN NOT MATCHED THEN INSERT(Id,Code,Stock) VALUES(s.Id,N'last',s.Stock);
    SET @n=@@ROWCOUNT;
    SELECT @n AS Changed;
END
GO
-- @MergeLeftOver 照合して書く
-- 相手に無い行だけを、条件を付けて直す。相手が0行のときも動く。どれにも合わない行は変わらない。
-- calls: [{"id": "2"}, {"id": "0"}, {"id": null}]
CREATE PROCEDURE dbo.MergeLeftOver @id int AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    MERGE dbo.Work AS t USING(SELECT Id FROM dbo.Orders WHERE Id=@id) AS s ON t.Id=s.Id
        WHEN NOT MATCHED BY SOURCE AND t.Stock<5 THEN UPDATE SET Stock=t.Stock+100;
    SET @n=@@ROWCOUNT;
    SELECT @n AS Changed;
END
GO
-- @MergeNothing 照合して書く
-- 書く行が無ければ、行数は0になる。
CREATE PROCEDURE dbo.MergeNothing AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    MERGE dbo.Work AS t USING(SELECT Id FROM dbo.Orders WHERE Id>3) AS s ON t.Id=s.Id
        WHEN MATCHED THEN DELETE;
    SET @n=@@ROWCOUNT;
    SELECT @n AS Changed;
END
GO
-- @MergeTable 照合して書く
-- 表をそのまま相手にする。条件と値の中の副問い合わせが、両方の行を見る。
-- calls: [{"city": "大阪"}, {"city": null}]
CREATE PROCEDURE dbo.MergeTable @city nvarchar(20) AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    MERGE INTO dbo.Work AS t USING dbo.Orders AS o ON o.Id=t.Id AND o.CustomerId=1
        WHEN MATCHED AND EXISTS(SELECT 1 FROM dbo.Journal AS j WHERE j.WorkId=t.Id AND j.Id=o.Id) THEN UPDATE SET Amount+=o.Total,Code=o.City
        WHEN MATCHED AND o.City=@city THEN DELETE
        WHEN NOT MATCHED BY TARGET AND o.City=@city THEN INSERT(Id,Code,Stock,Amount) VALUES(o.Id+100,CONCAT(o.City,o.Id),(SELECT COUNT(*) FROM dbo.Orders AS c WHERE c.CustomerId=o.CustomerId),DEFAULT)
        WHEN NOT MATCHED BY SOURCE AND t.Stock=(SELECT MIN(Stock) FROM dbo.Work) THEN UPDATE SET Code=N'least';
    SET @n=@@ROWCOUNT;
    SELECT @n AS Changed;
END
GO
-- @MergeTemp 照合して書く
-- WITH の名前と一時表を結んだ行を相手にする。
CREATE PROCEDURE dbo.MergeTemp AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    CREATE TABLE #add(Id int NOT NULL PRIMARY KEY,Extra int NOT NULL);
    INSERT #add VALUES(1,10),(2,20),(9,90);
    WITH totals AS(SELECT CustomerId,COUNT(*) AS N FROM dbo.Orders GROUP BY CustomerId)
    MERGE dbo.Work AS t USING(SELECT a.Id,a.Extra+c.N AS Stock FROM #add AS a JOIN totals AS c ON c.CustomerId=a.Id) AS s ON t.Id=s.Id
        WHEN MATCHED THEN UPDATE SET Stock+=s.Stock
        WHEN NOT MATCHED THEN INSERT(Id,Code,Stock) VALUES(Id,N'new',s.Stock);
    SET @n=@@ROWCOUNT;
    SELECT @n AS Changed;
END
GO
-- @MergeOutput 照合して書く
-- 書いた行を返す形は断る。
CREATE PROCEDURE dbo.MergeOutput AS
BEGIN
    SET NOCOUNT ON;
    MERGE dbo.Work AS t USING(VALUES(1,50)) AS s(Id,Stock) ON t.Id=s.Id
        WHEN MATCHED THEN UPDATE SET Stock=s.Stock
        OUTPUT $action AS Done,inserted.Id;
END
GO
-- @CursorWritesOther 行ごとの繰り返し
-- 読む表と別の表へ書く。種類を書かないカーソル。
CREATE PROCEDURE dbo.CursorWritesOther AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @id int,@total decimal(9,2);
    DECLARE c CURSOR LOCAL FOR SELECT Id,Total FROM dbo.Orders WHERE Id<4 ORDER BY Id;
    OPEN c;
    FETCH NEXT FROM c INTO @id,@total;
    WHILE @@FETCH_STATUS=0
    BEGIN
        UPDATE dbo.Work SET Amount=@total,Stock=Stock*2+@id;
        FETCH NEXT FROM c INTO @id,@total;
    END;
    CLOSE c;
    DEALLOCATE c;
    SELECT @id AS Id,@total AS Total;
END
GO
-- @CursorStaticRows 行ごとの繰り返し
-- 始めた時の行を読む種類なら、読んでいる表へ書いてもよい。読み終わりを繰り返しの中で調べる書き方。
CREATE PROCEDURE dbo.CursorStaticRows AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @id int,@stock int,@seen int=0;
    DECLARE c CURSOR LOCAL STATIC FOR SELECT Id,Stock FROM dbo.Work ORDER BY Id;
    OPEN c;
    WHILE 1=1
    BEGIN
        FETCH NEXT FROM c INTO @id,@stock;
        IF @@FETCH_STATUS<>0 BREAK;
        SET @seen=@seen*100+@stock;
        UPDATE dbo.Work SET Stock=Stock+10;
        INSERT dbo.Work(Id,Code,Stock) VALUES(@id+10,N'n'+CONVERT(nvarchar(5),@id),@stock);
    END;
    CLOSE c;
    DEALLOCATE c;
    SELECT @seen AS Seen;
END
GO
-- @CursorShortText 行ごとの繰り返し
-- 読んだ値を入れる変数が短ければ、代入と同じく後ろが切れる。
CREATE PROCEDURE dbo.CursorShortText AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @code nvarchar(2),@all nvarchar(50)=N'';
    DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT Code FROM dbo.Work ORDER BY Id;
    OPEN c;
    FETCH NEXT FROM c INTO @code;
    WHILE @@FETCH_STATUS=0
    BEGIN
        SET @all=@all+@code+N';';
        FETCH NEXT FROM c INTO @code;
    END;
    CLOSE c;
    DEALLOCATE c;
    SELECT @all AS Codes;
END
GO
-- @CursorHiddenOrder 行ごとの繰り返し
-- 列に無い値で並べ、件数を決める。CONTINUE と BREAK で飛ばす。
CREATE PROCEDURE dbo.CursorHiddenOrder AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @id int,@city nvarchar(20),@list nvarchar(50)=N'';
    DECLARE c CURSOR LOCAL STATIC FOR SELECT TOP(5) Id,City FROM dbo.Orders ORDER BY Total DESC,Id;
    OPEN c;
    WHILE 1=1
    BEGIN
        FETCH NEXT FROM c INTO @id,@city;
        IF @@FETCH_STATUS<>0 BREAK;
        IF @city IS NULL CONTINUE;
        SET @list=@list+CONVERT(nvarchar(5),@id)+N',';
        IF LEN(@list)>7 BREAK;
    END;
    CLOSE c;
    DEALLOCATE c;
    SELECT @list AS List;
END
GO
-- @CursorNested 行ごとの繰り返し
-- 繰り返しの中の繰り返し。変数は、宣言の時の値で決まる。
CREATE PROCEDURE dbo.CursorNested AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @customer int,@order int,@sum int=0,@rows int;
    DECLARE outside CURSOR LOCAL FAST_FORWARD FOR SELECT Id FROM dbo.Customers ORDER BY Id;
    OPEN outside;
    FETCH NEXT FROM outside INTO @customer;
    WHILE @@FETCH_STATUS=0
    BEGIN
        DECLARE inside CURSOR LOCAL FAST_FORWARD FOR SELECT Id FROM dbo.Orders WHERE CustomerId=@customer ORDER BY Id DESC;
        OPEN inside;
        FETCH NEXT FROM inside INTO @order;
        WHILE @@FETCH_STATUS=0
        BEGIN
            SET @sum=(@sum*3+@order*@customer)%10007;
            SET @customer=@customer+1;
            FETCH NEXT FROM inside INTO @order;
        END;
        CLOSE inside;
        DEALLOCATE inside;
        SET @rows=@@ROWCOUNT;
        FETCH NEXT FROM outside INTO @customer;
    END;
    CLOSE outside;
    DEALLOCATE outside;
    SELECT @sum AS S,@rows AS R;
END
GO
-- @CursorConverted 行ごとの繰り返し
-- 読んだ値を、変数の型へ変える。読む順に失敗し、前の行の書き込みは残る。
CREATE PROCEDURE dbo.CursorConverted AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @small tinyint,@seen int=0;
    DECLARE c CURSOR LOCAL STATIC FOR SELECT Id*100 FROM dbo.Orders WHERE Id<4 ORDER BY Id;
    OPEN c;
    FETCH NEXT FROM c INTO @small;
    WHILE @@FETCH_STATUS=0
    BEGIN
        UPDATE dbo.Work SET Stock=Stock+@small WHERE Id=1;
        FETCH NEXT FROM c INTO @small;
    END;
    CLOSE c;
    DEALLOCATE c;
END
GO
-- @CursorInTry 行ごとの繰り返し
-- 失敗すると、消す文まで進まずにカーソルが残り、次の宣言がエラーになるので断る。
CREATE PROCEDURE dbo.CursorInTry AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @try int=0,@id int,@log nvarchar(100)=N'';
    WHILE @try<2
    BEGIN
        SET @try=@try+1;
        BEGIN TRY
            DECLARE c CURSOR LOCAL STATIC FOR SELECT Id FROM dbo.Orders WHERE Id<4 ORDER BY Id;
            OPEN c;
            FETCH NEXT FROM c INTO @id;
            WHILE @@FETCH_STATUS=0
            BEGIN
                SET @log=@log+CONVERT(nvarchar(5),10/(@id-1+@try-1))+N';';
                FETCH NEXT FROM c INTO @id;
            END;
            CLOSE c;
            DEALLOCATE c;
        END TRY
        BEGIN CATCH
            SET @log=@log+N'e;';
        END CATCH;
    END;
    SELECT @log AS Log;
END
GO
-- @CursorTryInside 行ごとの繰り返し
-- 1行ごとに TRY で囲む。失敗した行の書き込みだけを取り消し、次の行へ進む。
CREATE PROCEDURE dbo.CursorTryInside AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @id int,@log nvarchar(100)=N'';
    DECLARE c CURSOR LOCAL STATIC READ_ONLY FOR SELECT Id FROM dbo.Work ORDER BY Id DESC;
    OPEN c;
    FETCH NEXT FROM c INTO @id;
    WHILE @@FETCH_STATUS=0
    BEGIN
        BEGIN TRY
            BEGIN TRANSACTION;
            UPDATE dbo.Work SET Amount=@id WHERE Id=@id;
            UPDATE dbo.Work SET Stock=Stock-3 WHERE Id=@id;
            COMMIT TRANSACTION;
            SET @log=@log+N'o;';
        END TRY
        BEGIN CATCH
            IF @@TRANCOUNT>0 ROLLBACK TRANSACTION;
            SET @log=@log+CONVERT(nvarchar(10),ERROR_NUMBER())+N';';
        END CATCH;
        FETCH NEXT FROM c INTO @id;
    END;
    CLOSE c;
    DEALLOCATE c;
    SELECT @log AS Log;
END
GO
-- @CursorWritesSame 行ごとの繰り返し
-- 読む表へ書くので断る。STATIC を付ければ変換できる。
CREATE PROCEDURE dbo.CursorWritesSame AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @id int;
    DECLARE c CURSOR LOCAL FOR SELECT Id FROM dbo.Work ORDER BY Id;
    OPEN c;
    FETCH NEXT FROM c INTO @id;
    WHILE @@FETCH_STATUS=0
    BEGIN
        UPDATE w SET Stock=Stock+1 FROM dbo.Work w WHERE w.Id=@id;
        FETCH NEXT FROM c INTO @id;
    END;
    CLOSE c;
    DEALLOCATE c;
END
GO
-- @CursorCalls 行ごとの繰り返し
-- 呼んだ手続きが、読む表へ書くかを調べる。名前を付けた問い合わせを読む。
CREATE PROCEDURE dbo.CursorCalls AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int,@all int=0;
    DECLARE c CURSOR FOR WITH t AS(SELECT CustomerId,COUNT(*) AS N FROM dbo.Orders GROUP BY CustomerId) SELECT DISTINCT N FROM t ORDER BY N;
    OPEN c;
    FETCH NEXT FROM c INTO @n;
    WHILE (@@FETCH_STATUS=0)
    BEGIN
        EXEC dbo.UpdateFromAlone;
        SET @all=@all*10+@n;
        FETCH NEXT FROM c INTO @n;
    END;
    CLOSE c;
    DEALLOCATE c;
    SELECT @all AS A;
END
GO
-- @CursorSubquery 行ごとの繰り返し
-- 1行の値を、ほかの表の副問い合わせで決める。
CREATE PROCEDURE dbo.CursorSubquery AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @id int,@n int;
    DECLARE r CURSOR LOCAL STATIC FOR SELECT c.Id,(SELECT COUNT(*) FROM dbo.Orders o WHERE o.CustomerId=c.Id) FROM dbo.Customers c WHERE c.Id<4;
    OPEN r;
    FETCH NEXT FROM r INTO @id,@n;
    WHILE @@FETCH_STATUS=0
    BEGIN
        UPDATE dbo.Work SET Stock=@n WHERE Id=@id;
        FETCH NEXT FROM r INTO @id,@n;
    END;
    CLOSE r;
    DEALLOCATE r;
END
GO
-- @WithRows 名前を付けた問い合わせ
-- 後の名前から前の名前を使う。追加と読み取り。
CREATE PROCEDURE dbo.WithRows AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    WITH a AS(SELECT CustomerId,SUM(Total) AS Total FROM dbo.Orders GROUP BY CustomerId),b AS(SELECT CustomerId+10 AS Id,Total FROM a WHERE Total>80)
    INSERT dbo.Work(Id,Code,Amount,Stock) SELECT Id,N'c'+CONVERT(nvarchar(5),Id),Total,1 FROM b;
    SET @n=@@ROWCOUNT;
    WITH Work AS(SELECT Id FROM dbo.Orders WHERE Id<3) SELECT Id,@n AS N FROM Work;
    SELECT Id FROM Work;
END
GO
-- @WithUpdateTop 名前を付けた問い合わせ
-- 名前を付けた問い合わせの行を直す。並べ替えて選んだ行だけを直し、付け直した列の名前で書く。
CREATE PROCEDURE dbo.WithUpdateTop AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    WITH t(Item,Rest) AS(SELECT TOP(2) Id,Stock FROM dbo.Work WHERE Stock<9 ORDER BY Stock,Id) UPDATE t SET Rest=Rest+Item*100;
    SET @n=@@ROWCOUNT;
    SELECT @n AS Changed;
END
GO
-- @WithUpdate 名前を付けた問い合わせ
-- 名前を付けた問い合わせを直すと、元の表の行が変わる。
CREATE PROCEDURE dbo.WithUpdate AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    WITH a AS(SELECT Stock,ROW_NUMBER() OVER(ORDER BY Stock DESC) AS R FROM dbo.Work WHERE Stock>0) UPDATE a SET Stock=R*100;
    SET @n=@@ROWCOUNT;
    SELECT @n AS Changed;
END
GO
-- @WithNumbered 名前を付けた問い合わせ
-- 番号を付けて、組ごとに1番目の行だけを残す。
CREATE PROCEDURE dbo.WithNumbered AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    BEGIN TRAN;
    DELETE dbo.Journal;
    INSERT dbo.Work(Id,Code,Stock) VALUES(4,N'four',5),(5,N'five',3),(6,N'six',5);
    WITH same AS(SELECT Id,ROW_NUMBER() OVER(PARTITION BY Stock ORDER BY Id) AS N FROM dbo.Work) DELETE same WHERE N>1;
    SET @n=@@ROWCOUNT;
    COMMIT;
    SELECT @n AS Gone;
END
GO
-- @WithRecursion 名前を付けた問い合わせ
-- 自分自身を使う。回数の上限を超えるとエラーになり、1行も入らない。
-- calls: [{"last": "5"}, {"last": "101"}, {"last": "102"}]
CREATE PROCEDURE dbo.WithRecursion @last int AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int;
    WITH a AS(SELECT 11 AS Id UNION ALL SELECT Id+1 FROM a WHERE Id<@last+10)
    INSERT dbo.Work(Id,Code,Stock) SELECT Id,N'r'+CONVERT(nvarchar(5),Id),0 FROM a;
    SET @n=@@ROWCOUNT;
    SELECT @n AS Added;
END
GO
-- @WithFamily 名前を付けた問い合わせ
-- 親から子へ、決めた深さまでたどる。
CREATE PROCEDURE dbo.WithFamily AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @deepest int;
    SELECT @deepest=MIN(Id) FROM dbo.Customers;
    WITH a AS(SELECT Id,Name,0 AS Depth FROM dbo.Customers WHERE ParentId IS NULL UNION ALL SELECT c.Id,c.Name,a.Depth+1 FROM dbo.Customers c JOIN a ON c.ParentId=a.Id WHERE a.Depth<@deepest)
    SELECT Id,Name,Depth FROM a;
END
GO
-- @WithNamesTwice 名前を付けた問い合わせ
-- 同じ名前を2回使う。列の名前を付け直す。
CREATE PROCEDURE dbo.WithNamesTwice AS
BEGIN
    SET NOCOUNT ON;
    WITH c(Customer,Total) AS(SELECT CustomerId,SUM(Total) FROM dbo.Orders WHERE CustomerId IS NOT NULL GROUP BY CustomerId)
    SELECT a.Customer,a.Total,b.Customer AS Other FROM c a LEFT JOIN c AS b ON b.Total<a.Total;
END
GO
-- @WithNames 名前を付けた問い合わせ
-- 副問い合わせと、更新・削除の条件で使う。後に書いた名前は見えず、普通の表になる。
CREATE PROCEDURE dbo.WithNames AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    DECLARE @a int,@b int,@n int,@m int;
    BEGIN TRANSACTION;
    WITH a AS(SELECT Id FROM Customers),Customers AS(SELECT 1 AS Id) SELECT @a=(SELECT COUNT(*) FROM a),@b=Id FROM Customers;
    WITH t AS(SELECT TOP(2) Id,Total FROM dbo.Orders ORDER BY Total DESC,Id),s AS(SELECT Id FROM t UNION ALL SELECT Id FROM t)
    SELECT @n=COUNT(*),@m=SUM(Id) FROM s;
    WITH big AS(SELECT CustomerId FROM dbo.Orders WHERE Total>=100) UPDATE dbo.Work SET Stock=Stock+(SELECT COUNT(*) FROM big) WHERE Id IN(SELECT CustomerId FROM big);
    WITH Work AS(SELECT 3 AS Id) DELETE dbo.Work WHERE Id IN(SELECT Id FROM Work);
    COMMIT;
    SELECT @a AS A,@b AS B,@n AS N,@m AS M;
END
GO
-- @WithRecursionNames 名前を付けた問い合わせ
-- 自分自身を使う名前と、ほかの名前を並べる。変数に入れる。上限を決める。
-- ordered
-- calls: [{"last": "3"}, {"last": "4"}]
CREATE PROCEDURE dbo.WithRecursionNames @last int AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @sum int=0,@n int;
    WITH s AS(SELECT 1 AS One),r AS(SELECT One AS Id FROM s UNION ALL SELECT r.Id+s.One FROM r CROSS JOIN s WHERE r.Id<4),t AS(SELECT Id*10 AS Id FROM r)
    SELECT t.Id,r.Id AS Other FROM t JOIN r ON r.Id*10=t.Id ORDER BY t.Id DESC;
    WITH r AS(SELECT 1 AS Id UNION ALL SELECT Id+1 FROM r WHERE Id<5) SELECT @sum=@sum+Id FROM r;
    WITH r AS(SELECT Id,ParentId FROM dbo.Customers WHERE Id=4 UNION ALL SELECT c.Id,c.ParentId FROM dbo.Customers c JOIN r ON c.Id=r.ParentId) SELECT @n=COUNT(*) FROM r;
    SELECT @sum AS S,@n AS N;
    WITH r AS(SELECT 1 AS Id UNION ALL SELECT Id+1 FROM r WHERE Id<@last) SELECT Id FROM r OPTION(MAXRECURSION 2);
END
GO
-- @WithRecursionInWhere 名前を付けた問い合わせ
-- 自分自身を使う名前を、削除の条件で使う。
CREATE PROCEDURE dbo.WithRecursionInWhere AS
BEGIN
    SET NOCOUNT ON;
    WITH r AS(SELECT 2 AS Id UNION ALL SELECT Id+1 FROM r WHERE Id<9) DELETE dbo.Work WHERE Id IN(SELECT Id FROM r);
END
GO
-- @WithTwoRecursions 名前を付けた問い合わせ
-- 自分自身を使う名前が2つある。2つ目は、1つ目の行から始める。
CREATE PROCEDURE dbo.WithTwoRecursions AS
BEGIN
    SET NOCOUNT ON;
    WITH r AS(SELECT 1 AS Id UNION ALL SELECT Id+1 FROM r WHERE Id<3),s AS(SELECT Id FROM r UNION ALL SELECT Id+10 FROM s WHERE Id<20) SELECT Id FROM s;
END
GO
-- @ExplicitNumber 採番
-- 番号を自分で書く。次の番号は、書いた番号の続きになる。
CREATE PROCEDURE dbo.ExplicitNumber AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @a int,@b int;
    CREATE TABLE #t(No int IDENTITY,V int NOT NULL);
    INSERT #t(V) VALUES(1);
    SET IDENTITY_INSERT #t ON;
    INSERT #t(No,V) VALUES(50,2);
    SET @a=SCOPE_IDENTITY();
    SET IDENTITY_INSERT #t OFF;
    INSERT #t(V) VALUES(3);
    SET @b=SCOPE_IDENTITY();
    SELECT @a AS A,@b AS B;
    SELECT No,V FROM #t;
END
GO
-- @NumberOrder 採番
-- 番号を自分で書く。いちばん先の番号より前なら続きは変わらず、間の番号ならその次からになる。減っていく番号も同じ。
CREATE PROCEDURE dbo.NumberOrder AS
BEGIN
    SET NOCOUNT ON;
    CREATE TABLE #up(No int IDENTITY(10,5),V int NOT NULL);
    CREATE TABLE #down(No decimal(5,0) IDENTITY(-1,-3),V int NOT NULL);
    SET IDENTITY_INSERT #up ON;
    INSERT #up(No,V) VALUES(3,1);
    SET IDENTITY_INSERT #up OFF;
    INSERT #up(V) VALUES(2);
    SET IDENTITY_INSERT #up ON;
    INSERT #up(No,V) VALUES(12,3),(7,4);
    SET IDENTITY_INSERT #up OFF;
    INSERT #up(V) VALUES(5),(6);
    INSERT #down VALUES(1),(2);
    SELECT 'up' AS Way,CAST(No AS decimal(9,0)) AS No,V FROM #up UNION ALL SELECT 'down',No,V FROM #down;
END
GO
-- @NumberLost 採番
-- 番号の列が無い表へ入れると、0行でも、最後に採番した値は NULL に戻る。変更と削除では戻らない。
CREATE PROCEDURE dbo.NumberLost AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @a int,@b int,@c int,@d int,@e int;
    DECLARE @t TABLE(No int IDENTITY,V int NOT NULL);
    DECLARE @p TABLE(V int NOT NULL);
    INSERT @t(V) VALUES(1),(2);
    SET @a=SCOPE_IDENTITY();
    INSERT @t(V) SELECT Id FROM dbo.Orders WHERE Id<0;
    UPDATE @t SET V=V+1;
    DELETE @t WHERE V=2;
    SET @b=@@IDENTITY;
    INSERT @p SELECT Id FROM dbo.Orders WHERE Id<0;
    SET @c=SCOPE_IDENTITY();
    INSERT @t(V) VALUES(3);
    SET @d=SCOPE_IDENTITY();
    INSERT dbo.Journal(Id,WorkId,Note) VALUES(90,1,N'x');
    SET @e=SCOPE_IDENTITY();
    SELECT @a AS A,@b AS B,@c AS C,@d AS D,@e AS E;
END
GO
-- @NumberWrong 採番
-- 番号を書けないときに書くとエラー 544、書くときに書かないとエラー 545、型に入らないとエラー 8115。
-- calls: [{"kind": "1"}, {"kind": "2"}, {"kind": "3"}]
CREATE PROCEDURE dbo.NumberWrong @kind int AS
BEGIN
    SET NOCOUNT ON;
    CREATE TABLE #t(No tinyint IDENTITY(254,1),V int NOT NULL);
    IF @kind=1 INSERT #t(No,V) VALUES(1,1);
    IF @kind=2
    BEGIN
        SET IDENTITY_INSERT #t ON;
        INSERT #t(V) VALUES(1);
    END
    IF @kind=3 INSERT #t(V) VALUES(1),(2),(3);
    SELECT No,V FROM #t;
END
GO
-- @NumberAfterFailure 採番
-- 失敗した追加も番号を使う。いくつ使うかを表せないので断る。
CREATE PROCEDURE dbo.NumberAfterFailure AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @t TABLE(No int IDENTITY,V int NOT NULL);
    INSERT @t(V) VALUES(1);
    BEGIN TRY
        INSERT @t(V) SELECT 10/(Id-2) FROM dbo.Orders WHERE Id<4;
    END TRY
    BEGIN CATCH
        INSERT @t(V) VALUES(ERROR_NUMBER());
    END CATCH
    SELECT No,V FROM @t;
END
GO
-- @NumberTwoTables 採番
-- 番号を書ける表は1つだけ。2つ目を ON にするとエラー 8107。断る。
CREATE PROCEDURE dbo.NumberTwoTables AS
BEGIN
    SET NOCOUNT ON;
    CREATE TABLE #a(No int IDENTITY,V int NOT NULL);
    CREATE TABLE #b(No int IDENTITY,V int NOT NULL);
    SET IDENTITY_INSERT #a ON;
    SET IDENTITY_INSERT #b ON;
    INSERT #b(No,V) VALUES(1,1);
    SELECT No,V FROM #b;
END
GO
-- @TempUndoneParts 一時表
-- 途中の場所と全体の取り消しで、変更と削除も元へ戻る。表変数は戻らない。
CREATE PROCEDURE dbo.TempUndoneParts AS
BEGIN
    SET NOCOUNT ON;
    CREATE TABLE #t(Id int NOT NULL PRIMARY KEY,V int NOT NULL);
    DECLARE @log TABLE(Step int NOT NULL,Total int NULL);
    INSERT #t VALUES(1,10),(2,20);
    BEGIN TRANSACTION;
    UPDATE #t SET V=V+1;
    SAVE TRANSACTION Half;
    DELETE #t WHERE Id=1;
    INSERT @log SELECT 1,SUM(V) FROM #t;
    ROLLBACK TRANSACTION Half;
    INSERT @log SELECT 2,SUM(V) FROM #t;
    INSERT #t VALUES(3,30);
    ROLLBACK TRANSACTION;
    INSERT @log SELECT 3,SUM(V) FROM #t;
    BEGIN TRANSACTION;
    UPDATE #t SET V=0 WHERE Id=2;
    COMMIT TRANSACTION;
    INSERT @log SELECT 4,SUM(V) FROM #t;
    SELECT Step,Total FROM @log;
END
GO
-- @TempUndoneByError 一時表
-- エラーで取引が取り消されるときも、一時表の行は元へ戻る。
CREATE PROCEDURE dbo.TempUndoneByError AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    DECLARE @kept int,@state int;
    CREATE TABLE #t(Id int NOT NULL PRIMARY KEY);
    INSERT #t VALUES(1);
    BEGIN TRY
        BEGIN TRANSACTION;
        INSERT #t VALUES(2);
        INSERT #t VALUES(2);
        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        SELECT @state=XACT_STATE(),@kept=COUNT(*) FROM #t;
        IF @@TRANCOUNT>0 ROLLBACK TRANSACTION;
    END CATCH
    SELECT @state AS State,@kept AS Kept,COUNT(*) AS Outside FROM #t;
END
GO
-- @TempInTransaction 一時表
-- 取引の中で作った一時表は、取り消すと表ごと無くなる。断る。
CREATE PROCEDURE dbo.TempInTransaction AS
BEGIN
    SET NOCOUNT ON;
    BEGIN TRANSACTION;
    CREATE TABLE #t(Id int NOT NULL);
    INSERT #t VALUES(1);
    ROLLBACK TRANSACTION;
    SELECT Id FROM #t;
END
GO
-- @TempCounted 一時表
-- 行数の知らせを止めていない手続き。
CREATE PROCEDURE dbo.TempCounted AS
BEGIN
    DECLARE @n int;
    CREATE TABLE #t(Id int NOT NULL);
    INSERT #t SELECT Id FROM dbo.Orders WHERE Id<4;
    SET @n=@@ROWCOUNT;
    UPDATE #t SET Id=Id+1 WHERE Id>1;
    SET @n=@n*10+@@ROWCOUNT;
    DELETE #t WHERE Id=3;
    SET @n=@n*10+@@ROWCOUNT;
    SELECT Id INTO #u FROM #t;
    SET @n=@n*10+@@ROWCOUNT;
    SELECT @n AS N;
END
GO
-- @ItemTotal 表の形の引数
-- 表の形の引数を読む。渡さなければ空の表になる。
CREATE PROCEDURE dbo.ItemTotal @items dbo.StockItems READONLY AS
BEGIN
    SET NOCOUNT ON;
    SELECT COUNT(*) AS N,SUM(Stock) AS Total FROM @items;
    UPDATE w SET Stock=i.Stock FROM dbo.Work w JOIN @items i ON i.Id=w.Id;
END
GO
-- @ItemCaller 表の形の引数
-- 表の形の引数へ、表の型の変数を渡す。型の主キーは、行を入れた時に調べる。
-- calls: [{"id": "1"}, {"id": "9"}]
CREATE PROCEDURE dbo.ItemCaller @id int AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @items dbo.StockItems;
    INSERT @items(Id,Stock) VALUES(@id,8),(3,4),(9,9);
    EXEC dbo.ItemTotal @items;
END
