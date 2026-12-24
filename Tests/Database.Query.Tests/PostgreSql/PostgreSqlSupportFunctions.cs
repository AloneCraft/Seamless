using System.Globalization;
using System.Text;
using Seamless.Database.SqlServer.Functions;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>書き出し先に置く補助の関数が、C# の関数と同じ答えを返すことを、実物の PostgreSQL で確かめる。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class PostgreSqlSupportFunctions(ITestOutputHelper output){
    private readonly List<(string Expression,string? Expected)> items=[];
    // 毎回同じ値で確かめる。
    private readonly Random random=new(20261225);
    [PostgreSqlFact,Trait("Category","LivePostgreSql")]
    public async Task SupportFunctionsGiveTheAnswersOfCSharp(){
        this.Numbers();
        this.Texts();
        this.Dates();
        string[] expressions=[..this.items.Select(static item=>item.Expression)];
        await using var server=await PostgreSqlServer.CreateAsync([],[],expressions);
        var actual=await server.CalculateAsync(expressions);
        Assert.Equal(expressions.Length,actual.Length);
        var different=this.items.Zip(actual).Where(static pair=>pair.First.Expected!=pair.Second).Select(static pair=>$"{pair.First.Expression}\n  C# {pair.First.Expected??"NULL"}\n  PostgreSQL {pair.Second??"NULL"}").ToArray();
        output.WriteLine($"{server.Version}\n同じ {expressions.Length-different.Length}|違う {different.Length}");
        Assert.True(different.Length==0,$"{different.Length} 件が C# と違います。\n"+string.Join("\n",different.Take(30)));
    }
    private void Add(string expression,Func<object?> expected){
        string? text;
        try{
            text=expected() switch{
                null=>null,
                double number=>number.ToString("R",CultureInfo.InvariantCulture),
                decimal number=>number.ToString(CultureInfo.InvariantCulture),
                DateTime moment=>moment.ToString("yyyy-MM-dd HH:mm:ss.FFFFFF",CultureInfo.InvariantCulture),
                var other=>Convert.ToString(other,CultureInfo.InvariantCulture)
            };
        }catch(Exception error) when(error is SqlFunctionException or OverflowException or ArgumentOutOfRangeException){
            text="エラー "+(error is SqlFunctionException function?CrossProductServer.ErrorKind(function.Number,function.Message):"overflow");
        }
        this.items.Add((expression,text));
    }
    private static string Text(string text)=>"'"+text.Replace("'","''",StringComparison.Ordinal)+"'";
    private static string Number(double number)=>"'"+number.ToString("R",CultureInfo.InvariantCulture)+"'::double precision";

    private void Numbers(){
        double[] numbers=[0,0.5,-0.5,1.5,2.5,-2.5,1.005,0.1,1234.5678,-9.995,1e15,123456789012345680,1e-7,..Enumerable.Range(0,100).Select(_=>(this.random.NextDouble()-0.5)*Math.Pow(10,this.random.Next(-6,14)))];
        foreach(var number in numbers){
            // 「F1100」は、2進の小数の正確な値を最後の桁まで書く。
            var exact=number.ToString("F1100",CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.');
            this.Add($"trim_scale(seamless.to_exact({Number(number)}))",()=>exact);
            foreach(var digits in new[]{-2,0,1,2,5}){
                foreach(var truncates in new[]{false,true}){
                    // 数の書き方(指数の付け方)は製品で違うので、値の等しさで比べる。
                    this.Add($"seamless.round_double({Number(number)},{digits.ToString(CultureInfo.InvariantCulture)},{(truncates?"true":"false")})={Number(MathematicalFunctions.Round((double?)number,digits,truncates?1:0)!.Value)}",static ()=>"true");
                }
            }
        }
        foreach(var text in new[]{"0","1.00005","-1.00005","922337203685477.5807","922337203685477.58074","922337203685477.58075","-922337203685477.5808","-922337203685477.58085","0.00004","214748.3647","214748.3648","-214748.3649"}){
            var number=decimal.Parse(text,CultureInfo.InvariantCulture);
            this.Add($"seamless.to_money({text})",()=>ConversionFunctions.ToMoney(number,false)!.Value.ToString("F4",CultureInfo.InvariantCulture));
            this.Add($"seamless.to_smallmoney({text})",()=>ConversionFunctions.ToMoney(number,true)!.Value.ToString("F4",CultureInfo.InvariantCulture));
        }
    }

    private void Texts(){
        foreach(var text in new[]{""," ","12"," 12 ","-7","+7","+","-","1 2","1.5","abc","99999999999999999999","9223372036854775807","-9223372036854775808","１２","\t5","5\t","\n5","--5","0012"}){
            this.Add($"seamless.to_bigint({Text(text)})",()=>ConversionFunctions.StringToInt64(text));
        }
        foreach(var text in new[]{""," ","1.5"," 1.5 ","-.5","5.","+3.25","1e3","1,000","abc",".","-","\t5","5\t","１"}){
            this.Add($"seamless.to_numeric({Text(text)})::numeric(20,4)",()=>ConversionFunctions.StringToDecimal(text,4) is{} number?number.ToString("F4",CultureInfo.InvariantCulture):null);
            this.Add($"seamless.to_double({Text(text)})",()=>ConversionFunctions.StringToDouble(text));
        }
        foreach(var text in new[]{"1E3","1d3","1D-2","-1.5e+2","e5","1e","1e400"," 2.5e1 ","5e-1"}){this.Add($"seamless.to_double({Text(text)})",()=>ConversionFunctions.StringToDouble(text));}
        string[] pieces=["a","B"," ","é","か","ｶ","😀","𠮷","\uFF5E","\uE000","z"];
        string[] texts=["","a","😀","a😀b","\uFF76","\uE000x",..Enumerable.Range(0,40).Select(_=>string.Concat(Enumerable.Range(0,this.random.Next(1,7)).Select(_=>pieces[this.random.Next(pieces.Length)])))];
        foreach(var text in texts){
            this.Add($"seamless.utf16_length({Text(text)})",()=>text.Length);
            // 分けた後の文字数が、UTF-16 の数と同じ。
            this.Add($"char_length(seamless.utf16_units({Text(text)}))",()=>text.Length);
            for(var start=0;start<5;start++){
                for(var length=0;length<4;length++){
                    var from=start;
                    var size=length;
                    this.Add($"seamless.utf16_substring({Text(text)},{from.ToString(CultureInfo.InvariantCulture)},{size.ToString(CultureInfo.InvariantCulture)})",()=>Whole(StringFunctions.Substring(text,from,size)));
                }
                var count=start;
                this.Add($"seamless.utf16_right({Text(text)},{count.ToString(CultureInfo.InvariantCulture)})",()=>Whole(StringFunctions.Right(text,count)));
            }
            var other=texts[this.random.Next(texts.Length)];
            this.Add($"(seamless.utf16_order({Text(text)}) < seamless.utf16_order({Text(other)}))",()=>string.CompareOrdinal(text,other)<0?"true":"false");
        }
        this.Add("seamless.utf16_substring('abc',1,-1)",static ()=>"エラー エラー 22011");
        this.Add("seamless.fit('12345',5,'*')",static ()=>"12345");
        this.Add("seamless.fit('123456',5,'*')",static ()=>"*");
        this.Add("seamless.fit('123456',5,NULL)",static ()=>"エラー overflow");
        this.Add("seamless.to_windows1252('é€')",static ()=>"é€");
        this.Add("seamless.to_windows1252('か')",static ()=>"エラー エラー 22P05");
        this.Add("seamless.like_pattern('a%_')",static ()=>"a%_");
        this.Add("seamless.like_pattern('a[b]')",static ()=>"エラー エラー 0A000");

        // 1文字の途中で切れた文字は、PostgreSQL では持てないのでエラーにする。
        static string? Whole(string? text){
            try{_=new UTF8Encoding(false,true).GetBytes(text??"");return text;}catch(EncoderFallbackException){return "エラー エラー 22021";}
        }
    }

    private void Dates(){
        DateTime[] moments=[new(1753,1,1),new(2024,2,29,12,30,15,123),new(2023,12,31,23,59,59,997),new(2024,1,1),new(2000,1,2),new(1999,12,31,23,59,59),
            ..Enumerable.Range(0,60).Select(_=>new DateTime(this.random.NextInt64(new DateTime(1753,1,2).Ticks,new DateTime(9999,12,30).Ticks)/10*10))];
        foreach(var moment in moments){
            this.Add($"seamless.to_datetime({Moment(moment)})",()=>SqlTemporal.ToDateTime(moment));
            var other=moments[this.random.Next(moments.Length)];
            foreach(var (name,part) in new[]{("year",SqlDatePart.Year),("quarter",SqlDatePart.Quarter),("month",SqlDatePart.Month),("week",SqlDatePart.Week),("day",SqlDatePart.Day),("hour",SqlDatePart.Hour),("minute",SqlDatePart.Minute),("second",SqlDatePart.Second),("milliseconds",SqlDatePart.Millisecond)}){
                this.Add($"seamless.datediff('{name}',{Moment(moment)},{Moment(other)})",()=>DateAndTimeFunctions.DateDiffBig(part,moment,other));
            }
        }
        this.Add("seamless.to_datetime(timestamp '1752-12-31 23:59:59')",static ()=>"エラー overflow");
        this.Add("seamless.to_datetime(timestamp '9999-12-31 23:59:59.999')",static ()=>"エラー overflow");
        this.Add("seamless.checked(timestamp '10000-01-01')",static ()=>"エラー overflow");
        this.Add("seamless.checked(timestamp '9999-12-31 23:59:59.999999')",static ()=>"9999-12-31 23:59:59.999999");
        this.Add("seamless.checked(timestamp '0001-01-01')",static ()=>"0001-01-01 00:00:00");
        this.Add("256::smallint::seamless.tinyint",static ()=>"エラー overflow");
        this.Add("255::smallint::seamless.tinyint",static ()=>"255");
        static string Moment(DateTime moment)=>"timestamp '"+moment.ToString("yyyy-MM-dd HH:mm:ss.FFFFFF",CultureInfo.InvariantCulture)+"'";
    }
}
