using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Xunit.Abstractions;
using Writer=Seamless.Database.MySql.MySqlWriter;

namespace Database.Verification.Tests.MySql;

/// <summary>共通の正解に出てこない形の式を、書き手で MySQL の式にし、C# の関数と同じ答えになることを実物で確かめる。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class MySqlExpressions(ITestOutputHelper output){
    // 目録の無い DB。文字の照合順序は、SQL Server の初期の設定になる。
    private static readonly NativeTypeSource source=new(null,new("","",[],[]));
    private readonly List<(string Name,string Expression,string? Expected)> items=[];
    [MySqlFact,Trait("Category","LiveMySql")]
    public async Task WrittenExpressionsGiveTheAnswersOfCSharp(){
        this.Conversions();
        this.Dates();
        this.Functions();
        this.Texts();
        this.Sets();
        string[] expressions=[..this.items.Select(static item=>item.Expression)];
        await using var server=await MySqlServer.CreateAsync([],[],expressions);
        var different=this.items.Zip(await server.CalculateAsync(expressions)).Where(static pair=>pair.First.Expected!=pair.Second)
            .Select(static pair=>$"{pair.First.Name}\n  {pair.First.Expression}\n  C# {pair.First.Expected??"NULL"}\n  MySQL {pair.Second??"NULL"}").ToArray();
        output.WriteLine($"{server.Version}\n同じ {expressions.Length-different.Length}|違う {different.Length}");
        Assert.True(different.Length==0,$"{different.Length} 件が C# と違います。\n"+string.Join("\n",different.Take(60)));
    }
    /// <summary>同じ答えにできない形を、黙って書かずに断ること。MySQL は要らない。</summary>
    [Fact,Trait("Category","Unit")]
    public void FormsWithoutTheSameAnswerAreRefused(){
        var text=Convert("nvarchar(20)",Constant("abc"));
        var moment=Convert("datetime2(3)",Constant("2024-02-29T12:30:15.123"));
        NativeExpression[] refused=[
            Convert("nvarchar(20)",Constant(1.5)),
            Convert("datetime2(3)",new NativeSqlOperator("Collate",[text,Constant("Latin1_General_CI_AS")])),
            Convert("varchar(20)",Convert("datetime",Constant("2024-02-29T12:30:15"))),
            Convert("datetimeoffset",moment),
            Convert("sql_variant",Constant(1)),
            Convert("date",Constant("29/02/2024")),
            Convert("datetime2(3)",Constant("2024-02-29T12:30:15.1234")),
            Function("SIN",Constant(1)),
            Function("DATEPART",new NativeSqlOperator("Keyword",[Constant("week")]),moment),
            new NativeSqlOperator("Like",[text,Constant("[a-c]%"),Constant(null),Constant(null)]),
            new NativeSqlOperator("AnsiLike",[Convert("varchar(20)",Constant("abc")),Constant("ab_"),Constant(null),Constant(null)]),
            new NativeBinaryExpression("<",Convert("uniqueidentifier",Constant("00000000-0000-0000-0000-000000000001")),Convert("uniqueidentifier",Constant("00000000-0000-0000-0000-000000000002"))),
            new NativeSqlOperator("Modulo",[Constant(5.0),Constant(3.0)]),
            Convert("float",Constant("1.5")),
            Constant("\uD83D"),
            // 位置と置き換えは、照合順序で等しい文字を MySQL が見つけない。
            Function("CHARINDEX",Constant("B"),text),
            Function("REPLACE",text,Constant("A"),Constant("x")),
            Choice(new NativeSqlOperator("Like",[text,Constant("%😀%"),Constant(null),Constant(null)])),
            // 同じ比べ方の照合順序が無い。
            Collated(text,"Japanese_CI_AS"),Collated(text,"Latin1_General_CS_AS"),Collated(text,"Latin1_General_CI_AS_KS_WS"),
            Convert("decimal(9,2)",Constant(1.005)),
            Convert("nvarchar(36)",Convert("uniqueidentifier",Constant("6f9619ff-8b86-d011-b42d-00c04fc964ff")))
        ];
        // 断る理由が式そのものにあることを確かめるため、元の値は書けることを先に見る。
        Assert.Contains("_utf8mb4'abc'",Write(text),StringComparison.Ordinal);
        Assert.Contains("TIMESTAMP",Write(moment),StringComparison.Ordinal);
        foreach(var expression in refused){
            var error=Assert.Throws<NotSupportedException>(()=>Write(expression));
            Assert.NotEmpty(error.Message);
            output.WriteLine(error.Message);
        }
        Assert.Throws<NotSupportedException>(()=>new Writer().Quote(new string('あ',65)));
        Assert.Throws<NotSupportedException>(()=>new Writer().Relation("dbo","seamless__int"));
        Assert.Equal("`a``b`",new Writer().Quote("a`b"));
    }

    private static NativeConstantExpression Constant(object? value)=>new(value);
    private static NativeSqlConversion Convert(string type,NativeExpression operand,int? style=null)=>new(type,operand,style);
    private static NativeSqlOperator Function(string name,params NativeExpression[] operands)=>new("Function",[Constant(name),..operands]);
    private static NativeSqlOperator Dated(string name,string part,params NativeExpression[] operands)=>Function(name,[new NativeSqlOperator("Keyword",[Constant(part)]),..operands]);
    // ---- 入れ子の集合演算。右側が先に計算され、件数の指定が書いた側だけに効くこと ----
    private void Sets(){
        foreach(var text in new[]{false,true}){
            var kind=text?"文字 ":"数 ";
            this.Add(kind+"a EXCEPT (b UNION ALL c)",Rows([1,2,3],"Except",Rows([2,3])),"1");
            this.Add(kind+"a EXCEPT (b UNION c)",Rows([1,2],"Except",With(Rows([2,3]),new NativeDistinct())),"1");
            this.Add(kind+"a INTERSECT (b UNION ALL c)",Rows([1,2,3],"Intersect",Rows([2,3])),"2,3");
            this.Add(kind+"a UNION ALL (先頭の1行)",Rows([1,2],"Concat",With(Rows([3,4]),First())),"1,2,3");
            this.Add(kind+"(先頭の1行) UNION ALL a",With(With(Rows([3,4]),First()),new NativeSetOperation(Rows([1,2]),"Concat")),"1,2,3");

            NativeQuery Rows(int[] values,string? operation=null,NativeQuery? right=null){
                var query=One(values[0]);
                foreach(var value in values[1..]){query=With(query,new NativeSetOperation(One(value),"Concat"));}
                return right is null?query:With(query,new NativeSetOperation(right,operation!));
            }
            NativeQuery One(int value)=>new(null,[new NativeSelect([new("Value",text?Convert("nvarchar(5)",Constant(value.ToString(CultureInfo.InvariantCulture))):Constant(value))])]){Singleton=0};
        }
        static NativeQuery With(NativeQuery query,NativeQueryStage stage)=>query with{Stages=query.Stages.Add(stage)};
        static NativeLimit First()=>new(Constant(1),false,[new(new NativeColumnExpression("Value"),false)]);
    }
    private void Add(string name,NativeQuery query,string expected)=>
        this.items.Add((name,"(SELECT GROUP_CONCAT(`Value` ORDER BY `Value`) FROM ("+new Writer(source).SelectOf(new("Test","dbo",[],query,new("",0,0,0,0)))+") AS every)",expected));
    private static NativeSqlOperator Choice(NativeExpression condition)=>new("Case",[condition,Constant(1),Constant(0)]);
    private static NativeSqlOperator Collated(NativeExpression text,string collation)=>Choice(new NativeBinaryExpression("==",new NativeSqlOperator("Collate",[text,Constant(collation)]),Constant("abc")));
    private static string Write(NativeExpression expression){
        var definition=new NativeQueryDefinition("Test","dbo",[],new(null,[new NativeSelect([new("Value",expression)])]){Singleton=0},new("",0,0,0,0));
        return "("+new Writer(source).SelectOf(definition)+")";
    }
    private void Add(string name,NativeExpression expression,Func<object?> expected){
        string? text;
        object? value=null;
        try{
            value=expected();
            text=value switch{
                null=>null,
                bool flag=>flag?"1":"0",
                double number=>number.ToString("R",CultureInfo.InvariantCulture),
                DateTime moment=>moment.ToString("yyyy-MM-dd HH:mm:ss.FFFFFF",CultureInfo.InvariantCulture),
                DateOnly day=>day.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),
                var other=>global::System.Convert.ToString(other,CultureInfo.InvariantCulture)
            };
        }catch(Exception error) when(error is SqlFunctionException or OverflowException or ArgumentOutOfRangeException){
            text="エラー "+(error is SqlFunctionException function?CrossProductServer.ErrorKind(function.Number,function.Message):"overflow");
        }
        var written=Write(expression);
        if(value is bool){written="("+written+"+0)";}
        // 日時は、MySQL では宣言の桁まで 0 が付く。値だけを比べる。
        if(text is not null&&text.Length>=19&&text[4]=='-'&&text[10]==' '&&value is DateTime){written="TRIM(TRAILING '.' FROM TRIM(TRAILING '0' FROM DATE_FORMAT("+written+",'%Y-%m-%d %H:%i:%s.%f')))";}
        this.items.Add((name,written,text));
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
            var value=Constant(number);
            this.Add($"float→int {text}",Convert("int",value),()=>(int)number);
        }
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
        var name=Convert("nvarchar(20)",Constant("ab c "));
        this.Add("LEN",Function("LEN",name),static ()=>4);
        this.Add("DATALENGTH",Function("DATALENGTH",name),static ()=>10);
        this.Add("LTRIM",Function("LTRIM",Convert("nvarchar(20)",Constant("  a "))),static ()=>"a ");
        this.Add("RIGHT",Function("RIGHT",name,Constant(3)),static ()=>" c ");
        this.Add("SUBSTRING",Function("SUBSTRING",name,Constant(0),Constant(3)),static ()=>StringFunctions.Substring("ab c ",0,3));
        this.Add("REPLICATE",Function("REPLICATE",name,Constant(2)),static ()=>"ab c ab c ");
        this.Add("REPLICATE 負",Function("REPLICATE",name,Convert("int",Constant("-1"))),static ()=>null);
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

    // ---- 文字の比べ方・LIKE・位置の数え方 ----
    private void Texts(){
        // 大文字と小文字、アクセント、かな、幅、記号、番号の大きい文字、後ろの空白。
        string[] words=["","a","A","a ","ab","AB","aB ","a b","a-b","á","À","ä","ß","ss","æ","ae","é","e","か","カ","ｶ","が","ガ","ｶﾞ","は","ば","ぱ","ああ","あー","アー","亜","唖","Ａ","ａｂ","１","1","10","9","_","%","😀","😁","\uFF5E","~"];
        // .NET は引用符の形の違いを、アクセントの違いとして並べる。MySQL に合わせたのは _NOPAD だけ。ほかの照合順序の正解は、SQL Server で確かめていない。
        string[] quotes=["'","‘","’","‘a","'b","\"","“","”","„","〝","«"];
        foreach(var collation in new[]{"Latin1_General_CI_AS","SQL_Latin1_General_CP1_CI_AS","Latin1_General_100_CI_AS_NOPAD","Latin1_General_100_CI_AI_NOPAD","Latin1_General_100_CS_AS_KS_WS_NOPAD","Japanese_CS_AS_WS_NOPAD","Latin1_General_BIN2","Ordinal"}){
            var rule=SqlCollation.Get(collation);
            var used=rule.IgnoresTrailingSpaces?words:[..words,..quotes];
            foreach(var left in used){
                foreach(var right in used){
                    // 1つの式で、等しいかと、小さいかの両方を見る。
                    this.Add($"{collation} {left}|{right}",new NativeSqlOperator("ConcatStrings",[Text(Compared("==")),Text(Compared("<"))]),
                        ()=>(rule.Comparer.Compare(left,right)==0?"1":"0")+(rule.Comparer.Compare(left,right)<0?"1":"0"));

                    NativeExpression Compared(string operation)=>Choice(new NativeBinaryExpression(operation,new NativeSqlOperator("Collate",[Convert("nvarchar(20)",Constant(left)),Constant(collation)]),Convert("nvarchar(20)",Constant(right))));
                }
            }
        }
        string[] pieces=["a","B"," ","é","か","ｶ","😀","𠮷","\uFF5E","\uE000","|","\\"];
        var random=new Random(20261225);
        var texts=Enumerable.Range(0,40).Select(_=>string.Concat(Enumerable.Range(0,random.Next(1,7)).Select(_=>pieces[random.Next(pieces.Length)]))).Append("").ToArray();
        var standard=SqlCollation.Get("SQL_Latin1_General_CP1_CI_AS");
        foreach(var text in texts){
            var value=Convert("nvarchar(20)",Constant(text));
            this.Add("LEN "+text,Function("LEN",value),()=>StringFunctions.Len(text));
            this.Add("UPPER "+text,Function("UPPER",value),()=>StringFunctions.Upper(text,standard));
            for(var start=0;start<4;start++){
                var from=start;
                this.Add($"RIGHT {text} {from}",Function("RIGHT",value,Constant(from)),()=>Whole(StringFunctions.Right(text,from)));
                for(var length=0;length<4;length++){
                    var size=length;
                    this.Add($"SUBSTRING {text} {from} {size}",Function("SUBSTRING",value,Constant(from),Constant(size)),()=>Whole(StringFunctions.Substring(text,from,size)));
                }
            }
            foreach(var pattern in new[]{"_","__","%_a%","A%","%|%","%か","é_%","%\\%"}){
                // _ が絵文字1つに合うか半分に合うかは、SQL Server で確かめていない。C# と MySQL の書き方で違うので、比べない。
                if(pattern.Contains('_',StringComparison.Ordinal)&&text.Any(char.IsSurrogate)){continue;}
                this.Add($"LIKE {text} {pattern}",Choice(new NativeSqlOperator("Like",[value,Constant(pattern),Constant(null),Constant(null)])),()=>SqlLike.IsUnicodeMatch(text,pattern,standard)==true?1:0);
            }
            this.Add($"LIKE 打ち消し {text}",Choice(new NativeSqlOperator("Like",[value,Constant("%a!%%"),Constant(null),Constant('!')])),()=>SqlLike.IsUnicodeMatch(text,"%a!%%",standard,'!')==true?1:0);
        }
        this.Add("SUBSTRING 負の長さ",Function("SUBSTRING",Convert("nvarchar(20)",Constant("abc")),Constant(1),Convert("int",Constant("-1"))),static ()=>"エラー 22011");
        this.Add("nvarchar→varchar 入らない文字",Convert("varchar(5)",Convert("nvarchar(5)",Constant("か"))),static ()=>"エラー conversion");

        static NativeSqlConversion Text(NativeExpression number)=>Convert("varchar(1)",number);
        // 1文字の途中で切れた文字は、MySQL では持てないのでエラーにする。
        static string? Whole(string? text){
            try{_=new global::System.Text.UTF8Encoding(false,true).GetBytes(text??"");return text;}catch(global::System.Text.EncoderFallbackException){return "エラー 22021";}
        }
    }
}
