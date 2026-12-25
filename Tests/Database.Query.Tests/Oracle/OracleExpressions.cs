using System.Globalization;
using System.Numerics;
using Seamless.Database.Compilation;
using Seamless.Database.Oracle;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>共通の正解に出てこない形の式を、書き手で Oracle の式にし、C# の関数と同じ答えになることを実物で確かめる。</summary>
[Collection(OracleCollection.Name),global::Seamless.FLinq.LinqIntercept(false)]
public sealed class OracleExpressions(ITestOutputHelper output){
    private readonly List<(string Name,string Expression,string? Expected)> items=[];
    [OracleFact,Trait("Category","LiveOracle")]
    public async Task WrittenExpressionsGiveTheAnswersOfCSharp(){
        this.Conversions();
        this.Dates();
        this.Functions();
        this.OldDates();
        this.Cases();
        this.Quotients();
        string[] expressions=[..this.items.Select(static item=>item.Expression)];
        await using var server=await OracleServer.CreateAsync([],[],[],expressions);
        var different=this.items.Zip(await server.CalculateAsync(expressions)).Where(static pair=>Expected(pair.First.Expected,pair.Second.Type)!=pair.Second.Value)
            .Select(static pair=>$"{pair.First.Name}\n  {pair.First.Expression}\n  C# {pair.First.Expected??"NULL"}\n  Oracle {pair.Second.Value??"NULL"}").ToArray();
        output.WriteLine($"{server.Version}\n同じ {expressions.Length-different.Length}|違う {different.Length}");
        Assert.True(different.Length==0,$"{different.Length} 件が C# と違います。\n"+string.Join("\n",different));
    }
    /// <summary>入れ子の集合演算を、書いた順に計算し、件数の指定が書いた側だけに効くこと。</summary>
    [OracleFact,Trait("Category","LiveOracle")]
    public async Task NestedSetsAreCalculatedInOrder(){
        var sets=NestedSets.All().ToArray();
        string[] expressions=[..sets.Select(static item=>"(SELECT LISTAGG(TO_CHAR(\"Value\"),',') WITHIN GROUP (ORDER BY TO_CHAR(\"Value\")) FROM ("
            +SqlWriter.Create(SqlVendor.Oracle,new(null,new("","",[],[]))).SelectOf(new("Test","dbo",[],item.Query,new("",0,0,0,0)))+"))")];
        await using var server=await OracleServer.CreateAsync([],[],[],expressions);
        var different=sets.Zip(expressions,await server.CalculateAsync(expressions)).Where(static item=>item.First.Expected!=item.Third.Value)
            .Select(static item=>$"{item.First.Name}\n  {item.Second}\n  正解 {item.First.Expected}\n  Oracle {item.Third.Value??"NULL"}").ToArray();
        output.WriteLine($"同じ {sets.Length-different.Length}|違う {different.Length}");
        Assert.True(different.Length==0,string.Join("\n",different));
    }
    // 小数の後ろの0は、型の桁で決まるので比べない。
    private static string? Expected(string? text,string type)=>type=="decimal"&&text is not null&&!text.StartsWith("エラー",StringComparison.Ordinal)?CrossValue.Text(global::System.Data.SqlTypes.SqlDecimal.Parse(text),type):text;
    /// <summary>同じ答えにできない形を、黙って書かずに断ること。Oracle は要らない。</summary>
    [Fact,Trait("Category","Unit")]
    public void FormsWithoutTheSameAnswerAreRefused(){
        var text=Convert("nvarchar(20)",Constant("abc"));
        var moment=Convert("datetime2(3)",Constant("2024-02-29T12:30:15.123"));
        NativeExpression[] refused=[
            Convert("nvarchar(20)",Convert("float",Constant("1.5"))),
            Convert("datetime2(3)",new NativeSqlOperator("Collate",[text,Constant("Latin1_General_CI_AS")])),
            Convert("varchar(20)",Convert("datetime",Constant("2024-02-29T12:30:15"))),
            Convert("datetimeoffset",moment),
            Convert("sql_variant",Constant(1)),
            Convert("date",Constant("29/02/2024")),
            Convert("datetime2(3)",Constant("2024-02-29T12:30:15.1234")),
            Function("SIN",Constant(1)),
            // 回数が負なら NULL、0なら空の文字列になるので、見分けられない。
            Function("REPLICATE",text,Convert("int",Constant("-1"))),
            Function("DATEPART",new NativeSqlOperator("Keyword",[Constant("week")]),moment),
            new NativeSqlOperator("Like",[text,Constant("[a-c]%"),Constant(null),Constant(null)]),
            new NativeSqlOperator("AnsiLike",[Convert("varchar(20)",Constant("abc")),Constant("ab_"),Constant(null),Constant(null)]),
            new NativeBinaryExpression("<",Convert("uniqueidentifier",Constant("00000000-0000-0000-0000-000000000001")),Convert("uniqueidentifier",Constant("00000000-0000-0000-0000-000000000002"))),
            new NativeSqlOperator("Modulo",[Convert("float",Constant("5")),Convert("float",Constant("3"))]),
            Constant("a\0b")
        ];
        // 断る理由が式そのものにあることを確かめるため、元の値は書けることを先に見る。
        Assert.Contains("N'abc'",Write(text),StringComparison.Ordinal);
        Assert.Contains("TIMESTAMP",Write(moment),StringComparison.Ordinal);
        // 見た目の1文字が2つ以上の文字になる値は、補助の関数で比べる。
        NativeExpression Emoji(NativeExpression form)=>new NativeSqlOperator("Case",[new NativeSqlOperator("Like",[Function("LTRIM",text),form,Constant("Latin1_General_100_CI_AS_SC"),Constant(null)]),Constant(1),Constant(0)]);
        Assert.Contains(" LIKE N'a%'",Write(Emoji(Constant("a%"))),StringComparison.Ordinal);
        foreach(var form in new NativeExpression[]{Constant("a_"),Function("RTRIM",text)}){Assert.Contains(".like_text(",Write(Emoji(form)),StringComparison.Ordinal);}
        foreach(var expression in refused){
            var error=Assert.Throws<NotSupportedException>(()=>Write(expression));
            Assert.NotEmpty(error.Message);
            output.WriteLine(error.Message);
        }
        Assert.Throws<NotSupportedException>(()=>new OracleWriter(Source()).Quote(new string('あ',43)));
        Assert.Throws<NotSupportedException>(()=>new OracleWriter(Source()).Quote("a\"b"));
    }

    private static NativeConstantExpression Constant(object? value)=>new(value);
    private static NativeSqlConversion Convert(string type,NativeExpression operand,int? style=null)=>new(type,operand,style);
    private static NativeSqlOperator Function(string name,params NativeExpression[] operands)=>new("Function",[Constant(name),..operands]);
    private static NativeSqlOperator Dated(string name,string part,params NativeExpression[] operands)=>Function(name,[new NativeSqlOperator("Keyword",[Constant(part)]),..operands]);
    private static string Write(NativeExpression expression){
        var definition=new NativeQueryDefinition("Test","dbo",[],new(null,[new NativeSelect([new("Value",expression)])]){Singleton=0},new("",0,0,0,0));
        return "("+new OracleWriter(Source()).SelectOf(definition)+")";
    }
    private static NativeTypeSource Source()=>new(null,new("","",[],[]));
    private void Add(string name,NativeExpression expression,Func<object?> expected){
        string? text;
        try{
            text=expected() switch{
                null=>null,
                bool flag=>flag?"true":"false",
                double number=>number.ToString("R",CultureInfo.InvariantCulture),
                DateTime moment=>moment.ToString("yyyy-MM-ddTHH:mm:ss.fffffff",CultureInfo.InvariantCulture),
                DateOnly day=>day.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),
                var other=>global::System.Convert.ToString(other,CultureInfo.InvariantCulture)
            };
        }catch(Exception error) when(error is SqlFunctionException or OverflowException or ArgumentOutOfRangeException){
            text="エラー "+(error is SqlFunctionException function?CrossProductServer.ErrorKind(function.Number,function.Message):"overflow");
        }
        this.items.Add((name,Write(expression),text));
    }

    private void Conversions(){
        foreach(var number in new[]{0L,-7,12345,2147483647,-2147483648}){
            var value=Convert("int",Constant(number.ToString(CultureInfo.InvariantCulture)));
            foreach(var length in new[]{3,5,11}){
                this.Add($"int→varchar({length}) {number}",Convert($"varchar({length})",value),()=>ConversionFunctions.IntegerToString((int?)number,length));
                this.Add($"int→nvarchar({length}) {number}",Convert($"nvarchar({length})",value),()=>ConversionFunctions.IntegerToUnicodeString(number,length));
            }
            this.Add($"int→float {number}",Convert("float",value),()=>(double)number);
            this.Add($"int→tinyint {number}",Convert("tinyint",value),()=>checked((byte)number));
            this.Add($"int→bit {number}",Convert("bit",value),()=>number!=0);
        }
        this.Add("bigint→varchar(5)",Convert("varchar(5)",Convert("bigint",Constant("1234567"))),static ()=>ConversionFunctions.IntegerToString((long?)1234567,5));
        foreach(var text in new[]{"0","2.5","-2.5","1234.5678","-0.05","99999.9999"}){
            var number=decimal.Parse(text,CultureInfo.InvariantCulture);
            var value=Convert("decimal(12,4)",Constant(number));
            this.Add($"decimal→int {text}",Convert("int",value),()=>(int)number);
            this.Add($"decimal→decimal(9,1) {text}",Convert("decimal(9,1)",value),()=>decimal.Round(number,1,MidpointRounding.AwayFromZero).ToString("F1",CultureInfo.InvariantCulture));
            this.Add($"decimal→varchar(20) {text}",Convert("varchar(20)",value),()=>ConversionFunctions.DecimalToString(number,4));
            this.Add($"decimal→float {text}",Convert("float",value),()=>(double)number);
            var money=Convert("money",Constant(number));
            this.Add($"money→int {text}",Convert("int",money),()=>ConversionFunctions.MoneyToInteger(number,int.MinValue,int.MaxValue,"int",false));
            this.Add($"money→varchar {text}",Convert("varchar(30)",money),()=>ConversionFunctions.MoneyToString(number));
            this.Add($"money→varchar(2) {text}",Convert("varchar(30)",money,2),()=>ConversionFunctions.MoneyToString(number,2));
        }
        foreach(var text in new[]{"1.005","2.5","-2.5","0.1","1234567.891"}){
            var number=double.Parse(text,CultureInfo.InvariantCulture);
            var value=Convert("float",Constant(text));
            // 2進の小数の正確な値を、0から遠い方へ丸める。
            this.Add($"float→decimal(12,2) {text}",Convert("decimal(12,2)",value),()=>decimal.Round(decimal.Parse(number.ToString("F25",CultureInfo.InvariantCulture),CultureInfo.InvariantCulture),2,MidpointRounding.AwayFromZero).ToString("F2",CultureInfo.InvariantCulture));
            this.Add($"float→int {text}",Convert("int",value),()=>(int)number);
        }
        this.Add("文字→uuid→文字",Convert("nvarchar(36)",Convert("uniqueidentifier",Constant("6f9619ff-8b86-d011-b42d-00c04fc964ff"))),static ()=>"6F9619FF-8B86-D011-B42D-00C04FC964FF");
        this.Add("bit→varchar",Convert("varchar(5)",Convert("bit",Constant(5))),static ()=>ConversionFunctions.BitToString(true));
        this.Add("nvarchar→varchar(3)",Convert("varchar(3)",Convert("nvarchar(10)",Constant("éab€d"))),static ()=>"éab");
        this.Add("nvarchar(3) 補助文字",Convert("nvarchar(3)",Convert("nvarchar(10)",Constant("a😀bc"))),static ()=>ConversionFunctions.TruncateUnicode("a😀bc",3));
    }

    private void Dates(){
        const string text="2024-02-29T12:30:15.123";
        var moment=DateTime.Parse(text,CultureInfo.InvariantCulture);
        var value=Convert("datetime2(3)",Constant(text));
        foreach(var style in new[]{101,102,103,104,105,108,110,111,112,120,121}){
            this.Add($"datetime2(3)→varchar {style}",Convert("varchar(40)",value,style),()=>ConversionFunctions.DateTimeToString(moment,SqlTemporalType.DateTime2,style,3));
        }
        foreach(var style in new[]{101,103,111,112,120,121,23}){
            this.Add($"date→varchar {style}",Convert("varchar(40)",Convert("date",value),style),()=>ConversionFunctions.DateTimeToString(moment.Date,SqlTemporalType.Date,style));
        }
        this.Add("datetime2(7)→varchar 121",Convert("varchar(40)",Convert("datetime2(7)",value),121),()=>ConversionFunctions.DateTimeToString(moment,SqlTemporalType.DateTime2,121,7));
        this.Add("datetime2→date",Convert("date",value),()=>DateOnly.FromDateTime(moment));
        this.Add("datetime2→datetime",Convert("datetime",value),()=>SqlTemporal.ToDateTime(moment));
        // datetime の時刻は 1/300 秒ごと。見える 3 桁より先も、SQL Server は 1/300 秒の値で移す。
        foreach(var scale in new byte[]{0,3,4,5,6,7}){
            foreach(var visible in new[]{"000","003","007","120","123","127","997"}){
                var source=DateTime.Parse("2024-12-31T23:59:59."+visible,CultureInfo.InvariantCulture);
                this.Add(FormattableString.Invariant($"datetime .{visible}→datetime2({scale})"),Convert(FormattableString.Invariant($"datetime2({scale})"),Convert("datetime",Constant("2024-12-31T23:59:59."+visible))),
                    ()=>SqlTemporal.ToDateTime2(source,scale,SqlTemporalType.DateTime));
            }
        }
        this.Add("datetime2(3)→datetime2(0)",Convert("datetime2(0)",Convert("datetime2(3)",Constant("2024-02-29T12:30:15.500"))),static ()=>new DateTime(2024,2,29,12,30,16));
        foreach(var (name,part) in new[]{("year",SqlDatePart.Year),("quarter",SqlDatePart.Quarter),("month",SqlDatePart.Month),("dayofyear",SqlDatePart.DayOfYear),("day",SqlDatePart.Day),("hour",SqlDatePart.Hour),("minute",SqlDatePart.Minute),("second",SqlDatePart.Second),("millisecond",SqlDatePart.Millisecond),("iso_week",SqlDatePart.IsoWeek)}){
            this.Add("DATEPART "+name,Dated("DATEPART",name,value),()=>DateAndTimeFunctions.DatePart(null!,part,moment));
            if(part==SqlDatePart.IsoWeek){continue;}
            foreach(var count in new[]{1,-3,13}){
                this.Add($"DATEADD {name} {count}",Dated("DATEADD",name,Constant(count),value),()=>DateAndTimeFunctions.DateAdd(part,count,moment));
            }
        }
        this.Add("DATEADD 範囲の外",Dated("DATEADD","year",Constant(9000),value),()=>DateAndTimeFunctions.DateAdd(SqlDatePart.Year,9000,moment));
        this.Add("DATEADD date",Dated("DATEADD","month",Constant(1),Convert("date",Constant("2024-01-31"))),static ()=>new DateOnly(2024,2,29));
        this.Add("EOMONTH",Function("EOMONTH",value),()=>DateOnly.FromDateTime(DateAndTimeFunctions.EoMonth(moment)!.Value));
    }

    private void Functions(){
        foreach(var text in new[]{"2.5","-2.5","0.0001","-7","1234.5678"}){
            var number=decimal.Parse(text,CultureInfo.InvariantCulture);
            var value=Convert("decimal(12,4)",Constant(number));
            this.Add("FLOOR "+text,Function("FLOOR",value),()=>decimal.Floor(number));
            this.Add("CEILING "+text,Function("CEILING",value),()=>decimal.Ceiling(number));
            this.Add("ABS "+text,Function("ABS",value),()=>Math.Abs(number).ToString("F4",CultureInfo.InvariantCulture));
            this.Add("SIGN "+text,Function("SIGN",value),()=>Math.Sign(number).ToString("F4",CultureInfo.InvariantCulture));
            foreach(var digits in new[]{-1,0,2}){
                this.Add($"ROUND {text} {digits}",Function("ROUND",value,Constant(digits)),()=>MathematicalFunctions.Round((decimal?)number,digits)!.Value.ToString("F4",CultureInfo.InvariantCulture));
                this.Add($"ROUND 切り捨て {text} {digits}",Function("ROUND",value,Constant(digits),Constant(1)),()=>MathematicalFunctions.Round((decimal?)number,digits,1)!.Value.ToString("F4",CultureInfo.InvariantCulture));
            }
        }
        this.Add("ROUND int",Function("ROUND",Convert("int",Constant("1250")),Constant(-2)),static ()=>MathematicalFunctions.Round((int?)1250,-2));
        this.Add("SQRT",Function("SQRT",Convert("float",Constant("2"))),static ()=>Math.Sqrt(2));
        var name=Convert("nvarchar(20)",Constant("ab c "));
        this.Add("LEN",Function("LEN",name),static ()=>4);
        this.Add("DATALENGTH",Function("DATALENGTH",name),static ()=>10);
        this.Add("LTRIM",Function("LTRIM",Convert("nvarchar(20)",Constant("  a "))),static ()=>"a ");
        this.Add("RIGHT",Function("RIGHT",name,Constant(3)),static ()=>" c ");
        this.Add("SUBSTRING",Function("SUBSTRING",name,Constant(0),Constant(3)),static ()=>StringFunctions.Substring("ab c ",0,3));
        this.Add("REPLICATE",Function("REPLICATE",name,Constant(2)),static ()=>"ab c ab c ");
        this.Add("CONCAT",Function("CONCAT",name,Constant(null),Constant(12),Convert("decimal(5,2)",Constant(1.5m))),static ()=>"ab c 121.50");
        this.Add("char(5) をつなぐ",new NativeSqlOperator("Concat",[Convert("char(5)",Constant("ab")),Constant("|")]),static ()=>"ab   |");
        this.Add("nchar(4) をつなぐ",new NativeSqlOperator("Concat",[Convert("nchar(4)",Convert("nvarchar(4)",Constant("😀"))),Constant("|")]),static ()=>"😀  |");
        this.Add("文字と整数の比較",new NativeSqlOperator("Case",[new NativeBinaryExpression("==",Convert("varchar(5)",Constant(" 12")),Constant(12)),Constant(1),Constant(0)]),static ()=>1);
        this.Add("real と小数の比較",new NativeSqlOperator("Case",[new NativeBinaryExpression("==",Convert("real",Constant(0.1m)),Constant(0.1m)),Constant(1),Constant(0)]),static ()=>1);
        this.Add("後ろの空白",new NativeSqlOperator("Case",[new NativeBinaryExpression("==",name,Constant("AB C")),Constant(1),Constant(0)]),static ()=>1);
        this.Add("tinyint の引き算",new NativeSqlOperator("Subtract",[Convert("tinyint",Constant(1)),Convert("tinyint",Constant(2))]),static ()=>throw new OverflowException());
        this.Add("int のあふれ",new NativeSqlOperator("Multiply",[Convert("int",Constant("2147483647")),Constant(2)]),static ()=>throw new OverflowException());
        this.Add("money の割り算",new NativeSqlOperator("Divide",[Convert("money",Constant(10m)),Convert("money",Constant(-3m))]),static ()=>"-3.3333");
        this.Add("小数の割り算",new NativeSqlOperator("Divide",[Convert("decimal(38,10)",Constant(10m)),Convert("decimal(38,10)",Constant(3m))]),static ()=>"3.333333");
    }

    /// <summary>大文字と小文字のあるすべての文字を、C# と同じ文字に直すこと。Oracle と C# は、Unicode の版が違う。</summary>
    private void Cases(){
        var cased=Enumerable.Range(1,0x1FFFF).Where(static number=>number is <0xD800 or >0xDFFF).Select(char.ConvertFromUtf32)
            .Where(static text=>text.ToUpperInvariant()!=text||text.ToLowerInvariant()!=text||"ıİƛɤ\u1C89\u1C8A".Contains(text,StringComparison.Ordinal)||text.Length==1&&text[0] is>='\uA7C0' and<='\uA7DF');
        foreach(var (part,index) in cased.Chunk(200).Select(static (part,index)=>(string.Concat(part),index))){
            this.Add("UPPER "+index,Function("UPPER",Convert("nvarchar(500)",Constant(part))),()=>part.ToUpperInvariant());
            this.Add("LOWER "+index,Function("LOWER",Convert("nvarchar(500)",Constant(part))),()=>part.ToLowerInvariant());
        }
    }
    /// <summary>Oracle は、1582年10月より前の日付を別の暦で数える。日数の計算が C# と同じになること。</summary>
    private void OldDates(){
        foreach(var text in new[]{"0001-01-01","0004-02-29","1500-02-28","1500-03-01","1582-10-04","1582-10-15","1600-02-29","1900-02-28","2000-02-29","2024-12-30","9999-12-31"}){
            var day=DateTime.Parse(text,CultureInfo.InvariantCulture);
            var value=Convert("date",Constant(text));
            foreach(var part in new[]{(Name:"day",Part:SqlDatePart.Day),(Name:"week",Part:SqlDatePart.Week),(Name:"month",Part:SqlDatePart.Month),(Name:"quarter",Part:SqlDatePart.Quarter)}){
                this.Add($"DATEDIFF {part.Name} {text}",Dated("DATEDIFF",part.Name,Convert("date",Constant("2024-01-01")),value),()=>DateAndTimeFunctions.DateDiff(part.Part,new DateTime(2024,1,1),day));
            }
            foreach(var count in new[]{-366,1,11,400}){
                if(count==1&&text=="1582-10-04"){continue;}
                this.Add($"DATEADD day {count} {text}",Dated("DATEADD","day",Constant(count),value),()=>DateOnly.FromDateTime(DateAndTimeFunctions.DateAdd(SqlDatePart.Day,count,day)!.Value));
            }
            this.Add("DATEPART dayofyear "+text,Dated("DATEPART","dayofyear",value),()=>day.DayOfYear);
            this.Add("DATEPART iso_week "+text,Dated("DATEPART","iso_week",value),()=>ISOWeek.GetWeekOfYear(day));
            this.Add("EOMONTH "+text,Function("EOMONTH",value),()=>DateOnly.FromDateTime(DateAndTimeFunctions.EoMonth(day)!.Value));
        }
        // Oracle の暦に無い日付になるときは、違う日付を返さずに断る。
        this.items.Add(("DATEADD 無い日付",Write(Dated("DATEADD","day",Constant(1),Convert("date",Constant("1582-10-04")))),"エラー refused"));
        this.Add("DATEDIFF_BIG millisecond",Dated("DATEDIFF_BIG","millisecond",Convert("datetime2(7)",Constant("0001-01-01")),Convert("datetime2(7)",Constant("9999-12-31T23:59:59.9999999"))),static ()=>DateTime.MaxValue.Ticks/10000);
        this.Add("DATEADD millisecond",Dated("DATEADD","millisecond",Constant(-1),Convert("datetime2(7)",Constant("2024-03-01T00:00:00.0005"))),static ()=>new DateTime(2024,3,1).AddTicks(-5000));
    }
    /// <summary>桁の多い割り算は、Oracle の割り算では40桁で丸まる。切り捨ての桁まで正しいことを、多倍長の整数で確かめる。</summary>
    private void Quotients(){
        var random=new Random(20241224);
        for(var index=0;index<60;index++){
            var (first,second)=(random.Next(4,29),random.Next(1,29));
            var (left,right)=(Digits(first),Digits(second));
            // 割り切れる組と、9 が続く組も入れる。
            if(index%5==0){left=right*random.Next(1,1000);}
            if(index%5==1){left=right*random.Next(1,1000)-1;}
            if(left>=BigInteger.Pow(10,28)){continue;}
            var (a,b)=(random.Next(0,Math.Min(first,20)),random.Next(0,Math.Min(second,20)));
            if(random.Next(2)==0){left=-left;}
            string from=FormattableString.Invariant($"decimal(28,{a})"),to=FormattableString.Invariant($"decimal(28,{b})");
            // SQL Server の決まり。小数の桁は max(6,s1+p2+1)、全体が38桁に入らなければ、整数の桁を残して小数を減らす。
            var scale=Math.Max(6,a+28+1);
            var whole=28-a+b;
            if(whole+scale>38){scale=whole>32?Math.Min(scale,6):Math.Min(scale,38-whole);}
            var quotient=BigInteger.Divide(left*BigInteger.Pow(10,b+scale),right*BigInteger.Pow(10,a));
            this.Add($"割り算 {left}E-{a}/{right}E-{b}",new NativeSqlOperator("Divide",[Convert(from,Constant(Number(left,a))),Convert(to,Constant(Number(right,b)))]),()=>Text(quotient,scale));
        }
        BigInteger Digits(int count)=>BigInteger.Parse(string.Concat(Enumerable.Range(0,count).Select(place=>random.Next(place==0?1:0,10).ToString(CultureInfo.InvariantCulture))),CultureInfo.InvariantCulture);
        static decimal Number(BigInteger value,int scale)=>decimal.Parse(Text(value,scale),CultureInfo.InvariantCulture);
        static string Text(BigInteger value,int scale){
            var digits=BigInteger.Abs(value).ToString(CultureInfo.InvariantCulture).PadLeft(scale+1,'0');
            return (value.Sign<0?"-":"")+digits[..^scale]+"."+digits[^scale..];
        }
    }
}
