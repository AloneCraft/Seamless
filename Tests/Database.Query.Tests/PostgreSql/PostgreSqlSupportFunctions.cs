using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Seamless.Database.PostgreSql;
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
            text="エラー "+(error is SqlFunctionException{Number:13609}?"JSON":error is SqlFunctionException function?CrossProductServer.ErrorKind(function.Number,function.Message):"overflow");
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

        // 1文字の途中で切れた文字は、PostgreSQL では持てないのでエラーにする。
        static string? Whole(string? text){
            try{_=new UTF8Encoding(false,true).GetBytes(text??"");return text;}catch(EncoderFallbackException){return "エラー エラー 22021";}
        }
    }

    /// <summary>JSON と、JSON の中の日時の読み方が、C# と同じ答えになる。C# がエラーにする形は、エラーになる。</summary>
    [PostgreSqlFact,Trait("Category","LivePostgreSql")]
    public async Task JsonGivesTheAnswersOfCSharp(){
        // 列の比べ方が付いた値でも、同じように読めること。
        var order=PostgreSqlSupport.Collation("Latin1_General_100_CI_AS");
        string Pick(params string[] choices)=>choices[this.random.Next(choices.Length)];
        string Space()=>this.random.Next(4)==0?Pick(" ","\n","\t"," \r\n "):"";
        string Word()=>Pick("\"\"","\"a\"","\"あ😀\"","\"x\\ny\\\"[{\"","\"\\u3042\\ud83d\\ude00\"","\"]}\\\\\"","\"a\\/b\"","\" \"");
        string Value(int depth)=>this.random.Next(depth>3?5:8) switch{
            0=>Pick("true","false","null"),1=>Pick("0","-0","1.50","1E+2","-12.5e-3","123456789012345678901234567890"),2 or 3 or 4=>Word(),
            5=>"["+Space()+string.Join(",",Enumerable.Range(0,this.random.Next(3)).Select(_=>Space()+Value(depth+1)+Space()))+"]",
            _=>Object(depth+1)
        };
        string Object(int depth)=>"{"+Space()+string.Join(",",Enumerable.Range(0,this.random.Next(4)).Select(_=>Space()+Pick("\"a\"","\"A\"","\"b\"","\"\\u0061\"","\"a \"",Word())+Space()+":"+Space()+Value(depth)+Space()))+"}";
        string[] texts=[
            "","  ","1","\"a\"","null","{}","[]","[1,2]","{a:1}","{'a':1}","{\"a\":1","{\"a\":1}}","{\"a\":01}","{\"a\":1,}","[1,]","{\"a\":+1}","{\"a\":.5}","{\"a\":1.}","{\"a\":\"\t\"}","{\"a\":\"\\x\"}","\uFEFF{}","{\"a\":True}","{\"a\"}","{\"a\":1 /*x*/}",
            "{\"a\":\""+new string('x',4000)+"\"}","{\"a\":\""+new string('x',4001)+"\"}","{\"a\":\""+string.Concat(Enumerable.Repeat("😀",2001))+"\"}",
            ..new[]{127,128,129}.SelectMany(static depth=>new[]{new string('[',depth)+new string(']',depth),string.Concat(Enumerable.Repeat("{\"a\":",depth))+"1"+new string('}',depth)}),
            ..Enumerable.Range(0,3000).Select(_=>{
                var text=Space()+(this.random.Next(8)==0?Value(0):Object(0))+Space();
                // ときどき1文字を消して、壊れた形も作る。
                return this.random.Next(5)==0&&text.Length>0?text.Remove(this.random.Next(text.Length),1):text;
            })
        ];
        var valid=new global::System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        foreach(var text in texts.Distinct().Where(static text=>!text.Any(char.IsSurrogate)||text.EnumerateRunes().All(static rune=>rune!=Rune.ReplacementChar))){
            this.Add($"seamless.json_property({Text(text)} COLLATE {order},'a',false)",()=>JsonFunctions.ValueProperty(text,"a"));
            this.Add($"seamless.json_property({Text(text)} COLLATE {order},'a',true)",()=>JsonFunctions.QueryProperty(text,"a"));
            try{
                using var _=JsonDocument.Parse(text,new(){MaxDepth=128});
                // 1文字の半分だけを書いた \ud83d などは、PostgreSQL の文字にできないので、どこにあっても止まる。
                if(Regex.IsMatch(text,@"(?<!\\ud83d)\\ude00|\\ud83d(?!\\ude00)")){continue;}
                valid.UnionWith(this.items.TakeLast(2).Select(static item=>item.Expression));
            }catch(JsonException){}
        }
        var moments=new List<string>{"","   ","\u3000","2016-01-01T12:34:56","2016-01-01T12:34:56.1234560","2016-01-01T12:34:56.12345678","2016-02-30T00:00:00","2016-02-29T23:59:59.999999Z","2016-01-01","2016-13-01","2016-01-01T24:00:00","2016-01-01T10:60:00","2016-01-01T10:00:60",
            "2016-01-01T10:00:00+09:00","2016-01-01T10:00:00-14:00","2016-01-01T10:00:00+14:01","2016-01-01T10:00:00+09:60","0000-01-01T00:00:00","0001-01-01T00:00:00","9999-12-31T23:59:59.999999"," 2016-01-01T10:00:00 ","abc","あ","not a date 5","2016-01-01X","May","1/x/2016","5#"};
        for(var count=0;count<4000;count++){
            moments.Add(this.random.Next(3) switch{
                0=>string.Concat(Enumerable.Range(0,this.random.Next(1,6)).Select(_=>Pick("1","12","2016","01","-","/",":","T","Z"," ","am","May",".","x","+","5"))),
                _=>Pick("2016","1999","0000","2015")+"-"+Pick("01","02","12","13","00")+"-"+Pick("01","28","29","31","32","00")+"T"+Pick("00","23","24","12")+":"+Pick("00","59","60")+":"+Pick("00","59","60")
                    +Pick("","",".1",".123",".1234567",".1234560",".12345678",".")+Pick("","","Z","z","+09:00","-05:30","+14:00","+15:00","+0900","+09")
            });
        }
        foreach(var text in moments.Distinct()){
            foreach(var scale in new byte[]{0,3,6}){this.Add($"seamless.checked(seamless.try_iso_timestamp({Text(text)} COLLATE {order})::timestamp({scale.ToString(CultureInfo.InvariantCulture)}))",()=>ConversionFunctions.TryIsoDateTime2(text,scale));}
        }
        string[] expressions=[..this.items.Select(static item=>item.Expression)];
        await using var server=await PostgreSqlServer.CreateAsync([],[],expressions);
        var pairs=this.items.Zip(await server.CalculateAsync(expressions)).ToArray();
        var (same,stopped,different)=(0,new List<string>(),new List<string>());
        foreach(var (item,actual) in pairs){
            var refused=actual?.StartsWith("エラー ",StringComparison.Ordinal)==true;
            if(item.Expected==actual||refused&&item.Expected?.StartsWith("エラー ",StringComparison.Ordinal)==true){same++;}
            else{(refused?stopped:different).Add($"{item.Expression}\n  C# {item.Expected??"NULL"}\n  PostgreSQL {actual??"NULL"}");}
        }
        output.WriteLine($"{server.Version}\n同じ {same}|止まる {stopped.Count}|違う {different.Count}\n"+string.Join("\n",stopped.Take(10)));
        Assert.True(different.Count==0,$"{different.Count} 件が C# と違います。\n"+string.Join("\n",different.Take(30)));
        // 正しい JSON と、ふつうの日時の書き方では、止まらない。
        Assert.DoesNotContain(stopped,text=>valid.Contains(text[..text.IndexOf("\n  C# ",StringComparison.Ordinal)]));
        // 材料が空でないこと。
        Assert.True(valid.Count>3000);
        // 9999年の最後を少ない桁へ丸めると範囲の外になる。C# は切り捨て、PostgreSQL は止まる。
        Assert.DoesNotContain(stopped,static text=>Regex.IsMatch(text,"timestamp\\('(?!9999)\\d{4}-\\d\\d-\\d\\d(T\\d\\d:\\d\\d:\\d\\d(\\.\\d{1,6})?Z?)?' "));
    }

    /// <summary>LIKE、CHARINDEX、REPLACE が、どの照合順序でも C# と同じ答えになる。同じにできない文字では、違う答えを返さずエラーで止まる。</summary>
    [PostgreSqlFact,Trait("Category","LivePostgreSql")]
    public async Task SearchesGiveTheAnswersOfCSharp(){
        string[] collations=["Latin1_General_100_CI_AS","SQL_Latin1_General_CP1_CI_AS","Latin1_General_100_CI_AI_SC","Latin1_General_100_CS_AS","Latin1_General_100_CS_AS_WS","Japanese_CI_AS","Japanese_XJIS_140_CI_AI","Japanese_CS_AS","Japanese_CS_AS_KS_WS","Latin1_General_BIN2"];
        if(await PostgreSqlServer.MajorVersionAsync()<19){
            // 18 以前は、アクセントを無視して引用符を分ける照合順序を作れない。違う答えを返さずに、作るときに止まる。
            var missing=collations.Where(static name=>name.Contains("_AI",StringComparison.Ordinal)).ToArray();
            foreach(var name in missing){
                var error=await Assert.ThrowsAsync<PostgreSqlException>(()=>PostgreSqlServer.CreateAsync([],[],["'a' COLLATE "+PostgreSqlSupport.Collation(name)+"='b'"]));
                Assert.Contains("PostgreSQL 19 以上へ書き出してください。",error.Message);
            }
            collations=[..collations.Except(missing)];
        }
        var plain=new Regex("^["+PostgreSqlSupport.PlainCharacters.Replace("\\U0001F300-\\U0001F3FA\\U0001F400-\\U0001F64F\\U0001F680-\\U0001F6FF\\U0001F900-\\U0001F9FF\\U00020000-\\U0002A6DF","")+"]$",RegexOptions.CultureInvariant);
        string[][] pools=[
            ["a","A","b","c","z","1","9"," ","-","]","^"],
            ["\r","\n","\t","a","\r\n"],
            ["a","á","ß","s","S","æ","ae","ñ","’","'","½","²","2"],
            ["カ","ー","ア","サ","イ","あ","か","゛","ｶ","ｰ"],
            ["か","ゝ","ゞ","が","カ","ヽ","ヾ","々","人","っ","ン"],
            ["カ","ｶ","ﾞ","ガ","ー","ア"],
            ["a","\u0301","á","か","\u3099","が"],
            ["①","1","㈱","(","株",")","ﬁ","f","i","Ⅳ","I","V"],
            ["a","\u0001","\u200B","\u00AD","b"],
            ["가","\u1100","\u1161","각","ㄱ"],
            ["ก","เ","\u0E35","ข","\u0E49"],
            ["😀","🎉","a","🍣","𠮷"],
            ["😀","\u200D","👩","🏻","🇯","🇵","❤"],
            // 速い道を通る文字の全部。
            [..Enumerable.Range(1,0xFFFF).Where(static code=>code is<0xD800 or>0xDFFF).Select(static code=>((char)code).ToString()).Where(text=>plain.IsMatch(text))]
        ];
        string[] sets=["[a-c]","[A-Z]","[0-9]","[^a]","[^0-9]","[あ-ん]","[ア-カ]","[a1]","[]]","[^^]","[%]","[_]","[-a]","[a-]","[z-a]","[","]","[ab","_","%","_%","[ -~]"];
        var columns=new List<string>();
        foreach(var collation in collations){
            var rules=SqlCollation.Get(collation);
            var utf16=rules.KeepsSurrogatePairs?"false":"true";
            var cased=rules.SplitsLastCharacter?",'"+PostgreSqlSupport.CasedCollation(collation)+"'":"";
            var name=PostgreSqlSupport.Collation(collation);
            foreach(var pool in pools){
                string[] chosen=pool;
                string Word(int longest)=>string.Concat(Enumerable.Range(0,this.random.Next(longest+1)).Select(_=>chosen[this.random.Next(chosen.Length)]));
                for(var count=0;count<200;count++){
                    if(pool.Length>100){chosen=[..Enumerable.Range(0,3).Select(_=>pool[this.random.Next(pool.Length)]),..count%2==0?["a","カ"]:Array.Empty<string>()];}
                    var text=Word(5);
                    var part=Word(3);
                    var like=string.Concat(Enumerable.Range(0,this.random.Next(1,4)).Select(_=>this.random.Next(3)==0?sets[this.random.Next(sets.Length)]:Word(2)));
                    this.Add($"seamless.like_text({Text(text)} COLLATE {name},{Text(like)},'',{utf16}{cased})",()=>SqlLike.IsUnicodeMatch(text,like,rules)==true?"true":"false");
                    // 文字と最後の % だけの型。
                    var head=string.Concat(text.EnumerateRunes().Take(1))+Word(1)+"%";
                    this.Add($"seamless.like_text({Text(text)} COLLATE {name},{Text(head)},'',{utf16}{cased})",()=>SqlLike.IsUnicodeMatch(text,head,rules)==true?"true":"false");
                    var escaped=like.Replace("a","aa",StringComparison.Ordinal);
                    this.Add($"seamless.like_text({Text(text)} COLLATE {name},{Text(escaped)},'a',{utf16})",()=>SqlLike.IsUnicodeMatch(text,escaped,rules,'a')==true?"true":"false");
                    if(rules.IsBinary){continue;}
                    this.Add($"seamless.charindex({Text(part)},{Text(text)} COLLATE {name})",()=>StringFunctions.CharIndex(part,text,rules));
                    this.Add($"seamless.replace_text({Text(text)} COLLATE {name},{Text(part)},'#')",()=>StringFunctions.Replace(text,part,"#",rules));
                }
            }
        }
        // 等しさと大小は、どの文字でも C# と同じ。
        foreach(var collation in collations.Where(static name=>!name.Contains("_BIN",StringComparison.Ordinal))){
            var rules=SqlCollation.Get(collation);
            var name=PostgreSqlSupport.Collation(collation);
            foreach(var pool in pools){
                for(var count=0;count<100;count++){
                    var (left,right)=(string.Concat(Enumerable.Range(0,3).Select(_=>pool[this.random.Next(pool.Length)])),string.Concat(Enumerable.Range(0,3).Select(_=>pool[this.random.Next(pool.Length)])));
                    this.Add($"CASE WHEN {Text(left)} COLLATE {name}={Text(right)} THEN 0 WHEN {Text(left)} COLLATE {name}<{Text(right)} THEN -1 ELSE 1 END",()=>Math.Sign(rules.Compare(left,right)));
                }
            }
        }
        string[] expressions=[..this.items.Select(static item=>item.Expression)];
        await using var server=await PostgreSqlServer.CreateAsync([],[],expressions);
        var actual=await server.CalculateAsync(expressions);
        var pairs=this.items.Zip(actual).ToArray();
        var refused=pairs.Where(static pair=>pair.Second?.StartsWith("エラー エラー 0A000",StringComparison.Ordinal)==true).ToArray();
        var different=pairs.Where(static pair=>pair.First.Expected!=pair.Second&&pair.Second?.StartsWith("エラー エラー 0A000",StringComparison.Ordinal)!=true).Select(static pair=>$"{pair.First.Expression}\n  C# {pair.First.Expected??"NULL"}\n  PostgreSQL {pair.Second??"NULL"}").ToArray();
        output.WriteLine($"{server.Version}\n同じ {pairs.Length-different.Length-refused.Length}|止まる {refused.Length}|違う {different.Length}");
        Assert.True(different.Length==0,$"{different.Length} 件が C# と違います。\n"+string.Join("\n",different.Take(40)));
        // ふつうの文字だけなら、止まらない。
        Assert.DoesNotContain(refused,pair=>pair.First.Expression.All(static letter=>letter is>=' ' and<='~'));
    }

    /// <summary>取り込んだ LIKE を、共通の部品で比べた答えが、元の PostgreSQL の LIKE と同じになる。</summary>
    [PostgreSqlFact,Trait("Category","LivePostgreSql")]
    public async Task ImportedLikesGiveTheAnswersOfPostgreSql(){
        string[] letters=["a","b","か","が","か\u3099","\u3099","é","e\u0301","😀","👩\u200D👩","\r\n","]","^","-","[","\\"," "];
        string[] marks=["%","_","\\%","\\_","\\\\","\\[","\\a","\\😀","[","[a-b]","[^a]","[]","\\\\["];
        var brackets=0;
        for(var count=0;count<60000;count++){
            string Word(int longest)=>string.Concat(Enumerable.Range(0,this.random.Next(longest+1)).Select(_=>letters[this.random.Next(letters.Length)]));
            // \ で終わる型は、どちらもエラーになる。文の作り方が違うので、下で別に確かめる。
            string Form(string text)=>string.Concat(text.EnumerateRunes().Select(rune=>this.random.Next(5) switch{0=>"%",1=>"_",_ when rune.Value is '\\' or '%' or '_'=>"\\"+rune,_=>rune.ToString()}));
            var text=Word(5);
            var pattern=count%2==0?Form(text):string.Concat(Enumerable.Range(0,this.random.Next(1,5)).Select(_=>this.random.Next(2)==0?marks[this.random.Next(marks.Length)]:Word(1).Replace("\\","",StringComparison.Ordinal)));
            this.Add($"({Text(text)} COLLATE \"C\" LIKE {Text(pattern)})",()=>SqlLike.IsUnicodeMatch(text,PostgreSqlFunctions.LikePattern(pattern),SqlCollation.Ordinal,'\\')==true?"true":"false");
            if(SqlLike.IsUnicodeMatch(text,pattern,SqlCollation.Ordinal,'\\')!=SqlLike.IsUnicodeMatch(text,PostgreSqlFunctions.LikePattern(pattern),SqlCollation.Ordinal,'\\')){brackets++;}
        }
        // [ を直さないと答えが変わる型も、十分に入っている。
        Assert.True(brackets>100,brackets.ToString(CultureInfo.InvariantCulture));
        string[] expressions=[..this.items.Select(static item=>item.Expression)];
        await using var server=await PostgreSqlServer.CreateAsync([],[],expressions);
        var actual=(await server.CalculateAsync(expressions)).Select(static text=>text switch{"t"=>"true","f"=>"false",_=>text});
        var pairs=this.items.Zip(actual).ToArray();
        var different=pairs.Where(static pair=>pair.First.Expected!=pair.Second).Select(static pair=>$"{pair.First.Expression}\n  C# {pair.First.Expected??"NULL"}\n  PostgreSQL {pair.Second??"NULL"}").ToArray();
        output.WriteLine($"{server.Version}\n同じ {pairs.Length-different.Length}|合う {pairs.Count(static pair=>pair.Second=="true")}|違う {different.Length}");
        Assert.True(different.Length==0,$"{different.Length} 件が PostgreSQL と違います。\n"+string.Join("\n",different.Take(40)));
        // 型の終わりの \ は、合うかどうかを決められないので、どちらも止まる。
        Assert.Throws<SqlFunctionException>(()=>SqlLike.IsUnicodeMatch("a",PostgreSqlFunctions.LikePattern("a\\"),SqlCollation.Ordinal,'\\'));
        Assert.Null(PostgreSqlFunctions.LikePattern(null));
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
