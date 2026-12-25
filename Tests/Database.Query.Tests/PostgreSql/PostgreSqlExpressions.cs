using System.Globalization;
using System.Text.RegularExpressions;
using Seamless.Database.Compilation;
using Seamless.Database.PostgreSql;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>共通の正解に出てこない形の式を、書き手で PostgreSQL の式にし、C# の関数と同じ答えになることを実物で確かめる。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class PostgreSqlExpressions(ITestOutputHelper output){
    private readonly List<(string Name,string Expression,string? Expected)> items=[];
    [PostgreSqlFact,Trait("Category","LivePostgreSql")]
    public async Task WrittenExpressionsGiveTheAnswersOfCSharp(){
        this.Conversions();
        this.Dates();
        this.Functions();
        this.Collations("Latin1_General_100_CI_AS","Ordinal");
        this.Moments();
        string[] expressions=[..this.items.Select(static item=>item.Expression)];
        await using var server=await PostgreSqlServer.CreateAsync([],[],expressions);
        var different=this.items.Zip(await server.CalculateAsync(expressions)).Where(static pair=>pair.First.Expected!=pair.Second)
            .Select(static pair=>$"{pair.First.Name}\n  {pair.First.Expression}\n  C# {pair.First.Expected??"NULL"}\n  PostgreSQL {pair.Second??"NULL"}").ToArray();
        output.WriteLine($"{server.Version}\n同じ {expressions.Length-different.Length}|違う {different.Length}");
        Assert.True(different.Length==0,$"{different.Length} 件が C# と違います。\n"+string.Join("\n",different));
        // 計算列から呼ぶ関数には、いつも同じ値になる印を付ける。PostgreSQL は印を確かめないので、式の見分け方が PostgreSQL の判断と合うことを、ここで見る。
        string[] plain=[..expressions.Select(static text=>Regex.Match(text,"\\A\\(SELECT (.*) AS \"Value\"\\)\\z",RegexOptions.Singleline)).Where(static match=>match.Success&&!match.Groups[1].Value.Contains("SELECT ",StringComparison.Ordinal))
            .Select(static match=>match.Groups[1].Value).Distinct()];
        var varies=await server.VariesAsync(plain);
        var wrong=plain.Zip(varies).Where(static pair=>pair.Second is{} known&&PostgreSqlWriter.Varies(pair.First)!=known).Select(static pair=>pair.First+" "+pair.Second).ToArray();
        output.WriteLine($"いつも同じ値か {plain.Length} 件(変わりうる {varies.Count(static item=>item==true)}、調べられない {varies.Count(static item=>item is null)})|違う {wrong.Length}");
        Assert.True(plain.Length>expressions.Length/2&&wrong.Length==0,string.Join("\n",wrong));
    }
    /// <summary>同じ答えにできない形を、黙って書かずに断ること。PostgreSQL は要らない。</summary>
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
            Function("DATEPART",new NativeSqlOperator("Keyword",[Constant("week")]),moment),
            // 後ろの空白にも合う終わり方は、どこまでが余った空白かが決まらない。
            new NativeSqlOperator("AnsiLike",[Convert("varchar(20)",Constant("abc")),Constant("ab[^c]"),Constant(null),Constant(null)]),
            new NativeSqlOperator("AnsiLike",[Convert("varchar(20)",Constant("abc")),Constant("ab_"),Constant(null),Constant(null)]),
            new NativeBinaryExpression("<",Convert("uniqueidentifier",Constant("00000000-0000-0000-0000-000000000001")),Convert("uniqueidentifier",Constant("00000000-0000-0000-0000-000000000002"))),
            new NativeSqlOperator("Modulo",[Convert("float",Constant("5")),Convert("float",Constant("3"))]),
            // SQL Server では、datetime の .003 は .00333… なので、datetime2 の .003 より後ろになる。
            new NativeBinaryExpression("<=",Convert("datetime",Constant("2024-02-29T12:30:15.003")),Convert("datetime2(7)",Constant("2024-02-29T12:30:15.003"))),
            Constant("a\0b"),Constant("\uD83D")
        ];
        // 断る理由が式そのものにあることを確かめるため、元の値は書けることを先に見る。
        Assert.Contains("'abc'",Write(text),StringComparison.Ordinal);
        Assert.Contains("timestamp",Write(moment),StringComparison.Ordinal);
        foreach(var expression in refused){
            var error=Assert.Throws<NotSupportedException>(()=>Write(expression));
            Assert.NotEmpty(error.Message);
            output.WriteLine(error.Message);
        }
        // 再帰の問い合わせ。前の段の行を結合する形は書け、まとめる形と、列の型が変わる形は断る。
        var again=new NativeQuery(null,[]){RecursiveSourceColumns=["Value"]};
        var start=new NativeQuery(null,[new NativeSelect([new("Value",Constant(1))])]){Singleton=0};
        var add=new NativeSelect([new("Value",new NativeSqlOperator("Add",[new NativeColumnExpression("Value"),Constant(1)]))]);
        string Recursive(params NativeQueryStage[] stages)=>SqlWriter.Create(SqlVendor.PostgreSql,new(null,new("","",[],[]))).SelectOf(new("Test","dbo",[],again with{RecursiveCte=new(start,again with{Stages=[..stages]},["Value"],10)},new("",0,0,0,0)));
        Assert.Contains("next_depth(",Recursive(add),StringComparison.Ordinal);
        foreach(var stages in new NativeQueryStage[][]{[new NativeDistinct(),add],[new NativeTake(1),add],[new NativeSelect([new("Value",Convert("decimal(9,2)",new NativeColumnExpression("Value")))])]}){
            output.WriteLine(Assert.Throws<NotSupportedException>(()=>Recursive(stages)).Message);
        }
        Assert.Throws<NotSupportedException>(()=>SqlWriter.Create(SqlVendor.PostgreSql).Quote(new string('あ',22)));
        Assert.Equal("\"a\"\"b\"",SqlWriter.Create(SqlVendor.PostgreSql).Quote("a\"b"));
    }

    private static NativeConstantExpression Constant(object? value)=>new(value);
    private static NativeSqlConversion Convert(string type,NativeExpression operand,int? style=null)=>new(type,operand,style);
    private static NativeSqlOperator Function(string name,params NativeExpression[] operands)=>new("Function",[Constant(name),..operands]);
    private static NativeSqlOperator Dated(string name,string part,params NativeExpression[] operands)=>Function(name,[new NativeSqlOperator("Keyword",[Constant(part)]),..operands]);
    private static string Write(NativeExpression expression){
        var definition=new NativeQueryDefinition("Test","dbo",[],new(null,[new NativeSelect([new("Value",expression)])]){Singleton=0},new("",0,0,0,0));
        return "("+SqlWriter.Create(SqlVendor.PostgreSql,new(null,new("","",[],[]))).SelectOf(definition)+")";
    }
    private void Add(string name,NativeExpression expression,Func<object?> expected){
        string? text;
        try{
            text=expected() switch{
                null=>null,
                bool flag=>flag?"true":"false",
                double number=>number.ToString("R",CultureInfo.InvariantCulture),
                DateTime moment=>moment.ToString("yyyy-MM-dd HH:mm:ss.FFFFFF",CultureInfo.InvariantCulture),
                DateOnly day=>day.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),
                var other=>global::System.Convert.ToString(other,CultureInfo.InvariantCulture)
            };
        }catch(Exception error) when(error is SqlFunctionException or OverflowException or ArgumentOutOfRangeException){
            text="エラー "+(error is SqlFunctionException function?CrossProductServer.ErrorKind(function.Number,function.Message):"overflow");
        }
        this.items.Add((name,Write(expression),text));
    }

    // 1/100 秒の倍数は datetime でも正確に表せるので、datetime2 との前後が SQL Server と同じになる。
    private void Moments(){
        foreach(var (left,right,order) in new[]{("20240229","2024-02-29T00:00:00",0),("2024-02-29T12:30:15.120","2024-02-29T12:30:15.12",0),("2024-02-29T12:30:15.120","2024-02-29T12:30:15.120001",-1),("2024-02-29T12:30:15.123","2024-02-29T12:30:15.12",1)}){
            this.Add($"datetime と datetime2 {left}|{right}",new NativeSqlOperator("Case",[new NativeBinaryExpression("<",Convert("datetime",Constant(left)),Convert("datetime2(7)",Constant(right))){UsesSqlNullSemantics=true},Constant(-1),
                new NativeSqlOperator("Case",[new NativeBinaryExpression("==",Convert("datetime",Constant(left)),Convert("datetime2(7)",Constant(right))){UsesSqlNullSemantics=true},Constant(0),Constant(1)])]),()=>order);
        }
    }

    /// <summary>末尾が _NOPAD の照合順序は、後ろの空白の違いを区別する。同じ比べ方を作れない PostgreSQL 18 では、理由を出して止まる。</summary>
    [PostgreSqlFact,Trait("Category","LivePostgreSql")]
    public async Task CollationsThatKeepSpacesGiveTheAnswersOfCSharp(){
        this.Collations("Latin1_General_100_CI_AS_NOPAD","Latin1_General_100_CI_AI_NOPAD");
        string[] expressions=[..this.items.Select(static item=>item.Expression)];
        if(await PostgreSqlServer.MajorVersionAsync()<19){
            var error=await Assert.ThrowsAsync<PostgreSqlException>(()=>PostgreSqlServer.CreateAsync([],[],expressions));
            Assert.Contains("PostgreSQL 19 以上へ書き出してください",error.Message,StringComparison.Ordinal);
            return;
        }
        await using var server=await PostgreSqlServer.CreateAsync([],[],expressions);
        Assert.Equal(this.items.Select(static item=>item.Expected),await server.CalculateAsync(expressions));
    }
    private void Collations(params string[] names){
        foreach(var name in names){
            var rule=SqlCollation.Get(name);
            foreach(var (left,right) in new[]{("a","A"),("a","a "),("a ","A "),("e","\u00e9"),("\uff71","\u30a2"),(""," ")}){
                this.Add($"{name} {left}|{right}",
                    new NativeSqlOperator("Case",[new NativeBinaryExpression("==",Convert("nvarchar(10)",Constant(left)),Convert("nvarchar(10)",Constant(right))){SqlCollation=name,UsesSqlNullSemantics=true},Constant(1),Constant(0)]),
                    ()=>rule.Compare(rule.Significant(left),rule.Significant(right))==0?1:0);
            }
        }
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
}
