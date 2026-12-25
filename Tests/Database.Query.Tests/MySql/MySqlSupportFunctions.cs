using System.Globalization;
using System.Text;
using Seamless.Database.MySql;
using Seamless.Database.SqlServer.Functions;
using Xunit.Abstractions;

namespace Database.Verification.Tests.MySql;

/// <summary>書き出し先に置く補助の関数が、C# の関数と同じ答えを返すことを、実物の MySQL で確かめる。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class MySqlSupportFunctions(ITestOutputHelper output){
    private readonly List<(string Expression,string? Expected)> items=[];
    // 毎回同じ値で確かめる。
    private readonly Random random=new(20261225);
    [MySqlFact,Trait("Category","LiveMySql")]
    public async Task SupportFunctionsGiveTheAnswersOfCSharp(){
        this.Numbers();
        this.Texts();
        this.Dates();
        string[] expressions=[..this.items.Select(static item=>item.Expression)];
        await using var server=await MySqlServer.CreateAsync([],[],expressions);
        var actual=await server.CalculateAsync(expressions);
        Assert.Equal(expressions.Length,actual.Length);
        var different=this.items.Zip(actual).Where(static pair=>pair.First.Expected!=pair.Second).Select(static pair=>$"{pair.First.Expression}\n  C# {pair.First.Expected??"NULL"}\n  MySQL {pair.Second??"NULL"}").ToArray();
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
    private static string Text(string text)=>MySqlServer.TextValue(text);
    private static string Number(double number)=>"("+number.ToString("R",CultureInfo.InvariantCulture)+"+0e0)";

    private void Numbers(){
        double[] numbers=[0,0.5,-0.5,1.5,2.5,-2.5,1.005,0.1,1234.5678,-9.995,1e15,123456789012345680,1e-7,..Enumerable.Range(0,100).Select(_=>(this.random.NextDouble()-0.5)*Math.Pow(10,this.random.Next(-6,14)))];
        foreach(var number in numbers){
            foreach(var digits in new[]{-2,0,1,2,5}){
                foreach(var truncates in new[]{false,true}){
                    // 数の書き方(指数の付け方)は製品で違うので、値の等しさで比べる。
                    this.Add($"seamless__round_double({Number(number)},{digits.ToString(CultureInfo.InvariantCulture)},{(truncates?"1":"0")})={Number(MathematicalFunctions.Round((double?)number,digits,truncates?1:0)!.Value)}",static ()=>"1");
                }
            }
            this.Add($"seamless__double_to_bigint({Number(number)})",()=>checked((long)number));
        }
        this.Add("seamless__double_to_bigint(9223372036854775807e0)",static ()=>"エラー overflow");
        this.Add("seamless__double_to_bigint(-9223372036854775808e0)",static ()=>long.MinValue);
        foreach(var text in new[]{"0","1.00005","-1.00005","922337203685477.5807","922337203685477.58074","922337203685477.58075","-922337203685477.5808","-922337203685477.58085","0.00004","214748.3647","214748.3648","-214748.3649"}){
            var number=decimal.Parse(text,CultureInfo.InvariantCulture);
            this.Add($"seamless__money({text})",()=>ConversionFunctions.ToMoney(number,false)!.Value.ToString("F4",CultureInfo.InvariantCulture));
            this.Add($"seamless__smallmoney({text})",()=>ConversionFunctions.ToMoney(number,true)!.Value.ToString("F4",CultureInfo.InvariantCulture));
        }
    }

    private void Texts(){
        foreach(var text in new[]{""," ","12"," 12 ","-7","+7","+","-","1 2","1.5","abc","99999999999999999999","9223372036854775807","-9223372036854775808","１２","\t5","5\t","\n5","--5","0012"}){
            this.Add($"seamless__text_to_bigint({Text(text)})",()=>ConversionFunctions.StringToInt64(text));
        }
        foreach(var text in new[]{""," ","1.5"," 1.5 ","-.5","5.","+3.25","1e3","1,000","abc",".","-","\t5","5\t","１"}){
            this.Add($"CAST(seamless__text_to_decimal({Text(text)}) AS decimal(20,4))",()=>ConversionFunctions.StringToDecimal(text,4) is{} number?number.ToString("F4",CultureInfo.InvariantCulture):null);
        }
        string[] pieces=["a","B"," ","é","か","ｶ","😀","𠮷","\uFF5E","\uE000","z"];
        string[] texts=["","a","😀","a😀b","\uFF76","\uE000x",..Enumerable.Range(0,40).Select(_=>string.Concat(Enumerable.Range(0,this.random.Next(1,7)).Select(_=>pieces[this.random.Next(pieces.Length)])))];
        foreach(var text in texts){
            // 分けた後の文字数が、UTF-16 の数と同じ。
            this.Add($"CHAR_LENGTH(seamless__utf16_units({Text(text)}))",()=>text.Length);
            for(var start=0;start<5;start++){
                for(var length=0;length<4;length++){
                    var from=start;
                    var size=length;
                    this.Add($"seamless__utf16_substring({Text(text)},{from.ToString(CultureInfo.InvariantCulture)},{size.ToString(CultureInfo.InvariantCulture)})",()=>Whole(StringFunctions.Substring(text,from,size)));
                }
                var count=start;
                this.Add($"seamless__utf16_right({Text(text)},{count.ToString(CultureInfo.InvariantCulture)})",()=>Whole(StringFunctions.Right(text,count)));
            }
        }
        // 直すとバイト数の増える文字の後ろが、消えないこと。
        foreach(var text in new[]{"aɀb","ɀɀɀ","ȺbÀ","ßéяɐ","","😀ɀ"}){
            this.Add($"seamless__upper({Text(text)})",()=>text.ToUpperInvariant());
            this.Add($"seamless__lower({Text(text)})",()=>text.ToLowerInvariant());
        }
        this.Add("seamless__utf16_substring('abc',1,-1)",static ()=>"エラー 22011");
        this.Likes();

        // 1文字の途中で切れた文字は、MySQL では持てないのでエラーにする。
        static string? Whole(string? text){
            try{_=new UTF8Encoding(false,true).GetBytes(text??"");return text;}catch(EncoderFallbackException){return "エラー 22021";}
        }
    }

    // 濁点などを別の文字で付けた形、絵文字、[ ]、文字の途中で切れる「文字と最後の %」を、C# と比べる。
    private void Likes(){
        string[] letters=["a","A","b","1","-"," ","é","e","か","が","カ","ガ","ｶ","Ａ","\u0301","\u3099","\uFF9E","😀","🖥","\uFE0F","|","\n"];
        string[] signs=["%","%","_","[a-c]","[^é]","[がe]","[か-こ]","[^a-z0-9]","[😀b]","[","]","[]a]"];
        string Any(int length,params string[] from)=>string.Concat(Enumerable.Range(0,length).Select(_=>from[this.random.Next(from.Length)]));
        var pairs=new List<(string Value,string Pattern)>{("","%"),("","_"),("","[^a]"),("e\u0301","e%"),("E\u0301","e%"),("e\u0301","e%%"),("ae\u0301x","ae%"),("e\u0301","e_"),("か\u3099","か"),("か\u3099","が"),("ｶ\uFF9E","ガ"),("a\u0301b","%a%"),("か\u3099a","%a%"),("%","[%]"),("a","a%[b")};
        for(var index=0;index<600;index++){
            var value=Any(this.random.Next(0,6),letters);
            // 半分は、値から作って合いやすくする。
            var pattern=index%2==0?Any(this.random.Next(1,5),[..letters,..signs])
                :string.Concat(value.EnumerateRunes().Select(rune=>this.random.Next(4)==0?signs[this.random.Next(signs.Length)]:rune.ToString()));
            // 打ち消しの印にする | は、別に確かめる。
            pairs.Add((value,pattern.Replace("|","",StringComparison.Ordinal)));
        }
        foreach(var (name,collation) in new[]{("0900_as_ci","SQL_Latin1_General_CP1_CI_AS"),("0900_as_ci","Latin1_General_100_CI_AS"),("0900_as_ci","Latin1_General_100_CI_AS_SC"),("0900_ai_ci","Latin1_General_100_CI_AI_NOPAD"),
            ("0900_as_cs","Latin1_General_100_CS_AS_KS_WS_NOPAD"),("ja_0900_as_cs","Japanese_CS_AS_WS_NOPAD"),("0900_bin","Latin1_General_BIN2"),("0900_bin","Latin1_General_100_BIN2_SC")}){
            var rule=SqlCollation.Get(collation);
            foreach(var (value,pattern) in pairs){
                // 番号で比べる [ ] の、番号の大きい文字は断る。
                if(rule.IsBinary&&pattern.Contains('[',StringComparison.Ordinal)&&pattern.Any(static letter=>letter>='\uD800')){continue;}
                this.Add($"seamless__like_{name}({Text(value)},{Text(pattern)},{(rule.KeepsSurrogatePairs?"0":"1")},{(rule.SplitsLastCharacter?"1":"0")}) /* {collation} {value} {pattern} */".Replace("\n"," ",StringComparison.Ordinal),
                    ()=>SqlLike.IsUnicodeMatch(value,pattern,rule)==true?1:0);
            }
        }
        foreach(var (value,pattern) in new[]{("a%b","a|%b"),("axb","a|%b"),("a[b","a|[b"),("a|b","a||b"),("a_","%|_")}){
            this.Add($"seamless__like_0900_as_ci({Text(value)},{Text(pattern)},1,0)",()=>SqlLike.IsUnicodeMatch(value,pattern,SqlCollation.Get("Latin1_General_100_CI_AS"),'|')==true?1:0);
        }
        // 補助の関数を呼ぶかを決める正規表現が、C# で前後の文字とまとまる文字を、1つも逃さないこと。
        var joined=string.Concat(Enumerable.Range(1,0xFFFF).Where(static code=>!char.IsSurrogate((char)code)).Select(static code=>((char)code).ToString())
            .Where(static text=>StringInfo.GetNextTextElementLength("a"+text)>1||StringInfo.GetNextTextElementLength("가"+text)>1||StringInfo.GetNextTextElementLength(text+"a")>1||StringInfo.GetNextTextElementLength(text+"\u11A8")>1&&text[0]>='\u1100'&&text[0]<'\u1200'));
        Assert.True(joined.Length>1000,joined.Length.ToString(CultureInfo.InvariantCulture));
        this.Add($"REGEXP_REPLACE({Text(joined)},{Text(MySqlSupport.Joining)},'',1,0,'c')",static ()=>"");
        this.Add("seamless__like_0900_as_ci(NULL,_utf8mb4'a',1,0)",static ()=>null);
        this.Add("seamless__like_0900_as_ci(_utf8mb4'🇯🇵',_utf8mb4'_',1,0)",static ()=>"エラー 0A000");
        this.Add("seamless__like_0900_as_ci(_utf8mb4'a',_utf8mb4'[+-é]',1,0)",static ()=>"エラー 0A000");
    }

    private void Dates(){
        DateTime[] moments=[new(1753,1,1),new(2024,2,29,12,30,15,123),new(2023,12,31,23,59,59,997),new(2024,1,1),new(2000,1,2),new(1999,12,31,23,59,59),
            ..Enumerable.Range(0,60).Select(_=>new DateTime(this.random.NextInt64(new DateTime(1753,1,2).Ticks,new DateTime(9999,12,30).Ticks)/10*10))];
        foreach(var moment in moments){
            this.Add($"seamless__datetime({Moment(moment)})",()=>((DateTime)SqlTemporal.ToDateTime(moment)!).ToString("yyyy-MM-dd HH:mm:ss.fff",CultureInfo.InvariantCulture));
            var other=moments[this.random.Next(moments.Length)];
            foreach(var (name,part) in new[]{("year",SqlDatePart.Year),("quarter",SqlDatePart.Quarter),("month",SqlDatePart.Month),("week",SqlDatePart.Week),("day",SqlDatePart.Day),("hour",SqlDatePart.Hour),("minute",SqlDatePart.Minute),("second",SqlDatePart.Second),("millisecond",SqlDatePart.Millisecond)}){
                this.Add($"seamless__diff_{name}({Moment(moment)},{Moment(other)})",()=>DateAndTimeFunctions.DateDiffBig(part,moment,other));
            }
        }
        this.Add("seamless__datetime(TIMESTAMP'1752-12-31 23:59:59')",static ()=>"エラー overflow");
        this.Add("seamless__datetime(TIMESTAMP'9999-12-31 23:59:59.999')",static ()=>"エラー overflow");
        this.Add("seamless__add_year(TIMESTAMP'9999-01-01 00:00:00',1)",static ()=>"エラー overflow");
        this.Add("seamless__add_day(TIMESTAMP'0001-01-01 00:00:00',-1)",static ()=>"エラー overflow");
        this.Add("seamless__add_day(TIMESTAMP'9999-12-30 23:59:59.999999',1)",static ()=>"9999-12-31 23:59:59.999999");
        this.Add("seamless__add_month(TIMESTAMP'2024-01-31 00:00:00',1)",static ()=>"2024-02-29 00:00:00.000000");
        this.Add("seamless__tinyint(256)",static ()=>"エラー overflow");
        this.Add("seamless__tinyint(255)",static ()=>"255");
        static string Moment(DateTime moment)=>"TIMESTAMP'"+moment.ToString("yyyy-MM-dd HH:mm:ss.FFFFFF",CultureInfo.InvariantCulture)+"'";
    }
}
