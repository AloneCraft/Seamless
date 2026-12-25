using System.Collections.Immutable;
using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Oracle;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>
/// 空の文字列を NULL として持つ Oracle で、比べ方・LIKE・否定・文字の計算が、空の文字列と NULL を分ける C# と同じ答えになること。
/// NULL を許す列(空の文字列は無い)と許さない列(NULL は無く、空の文字列がある)の、値の組み合わせをすべて試す。
/// </summary>
[Collection(OracleCollection.Name),global::Seamless.FLinq.LinqIntercept(false)]
public sealed class OracleEmptyTexts(ITestOutputHelper output){
    private const string ignoresCase="SQL_Latin1_General_CP1_CI_AS",exact="Latin1_General_BIN2",keepsSpaces="Latin1_General_BIN2_NOPAD";
    private static readonly string?[] shared=[" ","abc","ABC","abc ","abd"," abc","a%c","かな"];
    private sealed record Row(int Id,string? A,string? B);
    private readonly List<(string Name,bool Nullable,NativeQueryDefinition Definition,string?[] Expected)> items=[];
    [OracleFact,Trait("Category","LiveOracle")]
    public async Task EmptyTextsAndNullsGiveTheAnswersOfCSharp(){
        var (written,refused)=(new List<(string Name,string Select,string?[] Expected)>(),new List<string>());
        this.Build();
        foreach(var item in this.items){
            var writer=new OracleWriter(Source());
            string select;
            try{select=writer.SelectOf(item.Definition);}catch(NotSupportedException error){refused.Add(item.Name+" — "+error.Message);continue;}
            // 空の文字列は NULL で返る。どちらの意味かは、書いたときに決まる。
            var empty=writer.Results.Values.Single().Empty;
            written.Add((item.Name,select,[..item.Expected.Select(value=>empty&&value==""?null:value).Order(StringComparer.Ordinal)]));
        }
        string[] tables=[.."NR".Select(static kind=>"CREATE TABLE \"dbo\".\""+kind+"\"(\"Id\" NUMBER(10) NOT NULL PRIMARY KEY,\"A\" NVARCHAR2(20),\"B\" NVARCHAR2(20))")];
        string[] rows=[..new[]{true,false}.SelectMany(static nullable=>Rows(nullable).Select(row=>FormattableString.Invariant($"INSERT INTO \"dbo\".\"{(nullable?"N":"R")}\" VALUES ({row.Id},{OracleServer.Literal(row.A,"string")},{OracleServer.Literal(row.B,"string")})"))),"COMMIT"];
        await using var server=await OracleServer.CreateAsync(tables,rows,[],[..written.Select(static item=>item.Select)]);
        var different=new List<string>();
        foreach(var (name,select,expected) in written){
            string?[] actual;
            try{actual=[..(await server.ColumnAsync(select)).Order(StringComparer.Ordinal)];}catch(OracleException error){different.Add(name+"\n  "+error.Message+"\n  "+select);continue;}
            if(!actual.SequenceEqual(expected)){different.Add($"{name}\n  {select}\n  C# だけ {CrossValue.Row(expected.Except(actual).Take(12))}\n  Oracle だけ {CrossValue.Row(actual.Except(expected).Take(12))}");}
        }
        foreach(var item in refused){output.WriteLine("断る|"+item);}
        output.WriteLine($"{server.Version}\n同じ {written.Count-different.Count}|違う {different.Count}|断る {refused.Count}");
        Assert.True(different.Count==0,$"{different.Count} 件が C# と違います。\n"+string.Join("\n",different));
        // 断ってよいのは、空の文字列にも NULL にもなる値を、そのまま返すか渡す形だけ。
        Assert.All(refused,static item=>Assert.Contains("空の文字列",item,StringComparison.Ordinal));
    }

    private static Row[] Rows(bool nullable){
        string?[] values=[nullable?null:"",..shared];
        return [..values.SelectMany(a=>values.Select(b=>(a,b))).Select(static (pair,index)=>new Row(index,pair.a,pair.b))];
    }
    private static NativeTable Table(bool nullable,string collation)=>new("dbo",nullable?"N":"R","",[new("Id","System.Int32",false),..new[]{"A","B"}.Select(name=>new NativeColumn(name,"System.String",nullable){LogicalMaximumLength=20,SourceCollation=collation})],["Id"]);
    private static NativeTypeSource Source()=>new(null,new("","",[],[]));
    private static NativeConstantExpression Constant(object? value)=>new(value);
    private static NativeColumnExpression Column(string name)=>new(name);
    private static NativeSqlOperator Function(string name,params NativeExpression[] operands)=>new("Function",[Constant(name),..operands]);
    private static NativeBinaryExpression Binary(string operation,NativeExpression left,NativeExpression right)=>new(operation,left,right){UsesSqlNullSemantics=true};
    private void Add(string name,bool nullable,string collation,ImmutableArray<NativeQueryStage> stages,IEnumerable<string?> expected){
        name=$"{name} {(nullable?"NULL を許す":"NULL を許さない")} {collation}";
        this.items.Add((name,nullable,new(name,"dbo",[],new(Table(nullable,collation),stages),new("",0,0,0,0)),[..expected]));
    }
    // 条件に合う行の Id。真・偽・不明を区別するために、否定と、否定の否定も試す。
    private void Where(string name,NativeExpression condition,Func<Row,SqlCollation,bool?> expected){
        foreach(var nullable in new[]{true,false}){
            foreach(var collation in new[]{ignoresCase,exact,keepsSpaces}){
                var rule=SqlCollation.Get(collation);
                var rows=Rows(nullable);
                foreach(var (label,predicate,wanted) in new[]{("",condition,true),("否定 ",new NativeUnaryExpression("!",condition),false),("否定の否定 ",(NativeExpression)new NativeUnaryExpression("!",new NativeUnaryExpression("!",condition)),true)}){
                    this.Add(label+name,nullable,collation,[new NativeFilter(predicate),new NativeSelect([new("Id",Column("Id"))])],rows.Where(row=>expected(row,rule)==wanted).Select(static row=>row.Id.ToString(CultureInfo.InvariantCulture)));
                }
            }
        }
    }
    private void Value(string name,NativeExpression expression,Func<Row,string?> expected){
        foreach(var nullable in new[]{true,false}){this.Add(name,nullable,ignoresCase,[new NativeSelect([new("Value",expression)])],Rows(nullable).Select(expected));}
    }
    private void Build(){
        var (a,b)=(Column("A"),Column("B"));
        foreach(var operation in new[]{"==","!=","<","<=",">",">="}){
            bool? Compare(string? left,string? right,SqlCollation rule){
                if(left is null||right is null){return null;}
                var order=rule.Comparer.Compare(left,right);
                return operation switch{"=="=>order==0,"!="=>order!=0,"<"=>order<0,"<="=>order<=0,">"=>order>0,_=>order>=0};
            }
            foreach(var text in new[]{""," ","abc","ABC ","か"}){
                this.Where($"A{operation}'{text}'",Binary(operation,a,Constant(text)),(row,rule)=>Compare(row.A,text,rule));
                this.Where($"'{text}'{operation}A",Binary(operation,Constant(text),a),(row,rule)=>Compare(text,row.A,rule));
            }
            this.Where($"A{operation}B",Binary(operation,a,b),(row,rule)=>Compare(row.A,row.B,rule));
            this.Where($"LTRIM(A){operation}LEFT(B,1)",Binary(operation,Function("LTRIM",a),Function("LEFT",b,Constant(1))),(row,rule)=>Compare(row.A?.TrimStart(' '),row.B is null?null:row.B[..Math.Min(1,row.B.Length)],rule));
        }
        // C# の == と !=。NULL どうしは等しく、空白も大文字も区別する。
        foreach(var equal in new[]{true,false}){
            var operation=equal?"==":"!=";
            this.Where($"C# の A{operation}B",new NativeBinaryExpression(operation,a,b){OrdinalText=true},(row,_)=>row.A==row.B==equal);
            foreach(var text in new[]{null,""," ","abc"}){
                this.Where($"C# の A{operation}{text??"null"}|",new NativeBinaryExpression(operation,a,Constant(text)){OrdinalText=text is not null},(row,_)=>row.A==text==equal);
            }
        }
        foreach(var pattern in new[]{"","%","%%","_","a%","%c","abc","abc ","%b%"," %"}){
            this.Where($"A LIKE '{pattern}'",new NativeSqlOperator("Like",[a,Constant(pattern),Constant(null),Constant(null)]),(row,rule)=>SqlLike.IsUnicodeMatch(row.A,pattern,rule));
        }
        this.Where("A LIKE B",new NativeSqlOperator("Like",[a,b,Constant(null),Constant(null)]),static (row,rule)=>SqlLike.IsUnicodeMatch(row.A,row.B,rule));
        this.Where("A IS NULL",new NativeSqlOperator("IsNull",[a]),static (row,_)=>row.A is null);
        this.Where("A||B IS NULL",new NativeSqlOperator("IsNull",[new NativeSqlOperator("Concat",[a,b])]),static (row,_)=>row.A is null||row.B is null);
        this.Where("RTRIM(A)||B=''",Binary("==",new NativeSqlOperator("Concat",[Function("RTRIM",a),b]),Constant("")),static (row,rule)=>row.A is null||row.B is null?null:rule.Comparer.Equals(row.A.TrimEnd(' ')+row.B,""));
        this.Where("A かつ B",Binary("&&",Binary("==",a,Constant("")),Binary("!=",b,Constant("abc"))),static (row,rule)=>And(row.A is null?null:rule.Comparer.Equals(row.A,""),row.B is null?null:!rule.Comparer.Equals(row.B,"abc")));

        this.Value("A",a,static row=>row.A);
        this.Value("A||B",new NativeSqlOperator("Concat",[a,b]),static row=>row.A is null||row.B is null?null:row.A+row.B);
        this.Value("CONCAT(A,B)",Function("CONCAT",a,b),static row=>row.A+row.B);
        this.Value("RTRIM(A)",Function("RTRIM",a),static row=>row.A?.TrimEnd(' '));
        this.Value("LEN(A)",Function("LEN",a),static row=>row.A?.TrimEnd(' ').Length.ToString(CultureInfo.InvariantCulture));
        this.Value("LEN(RTRIM(A)||LTRIM(B))",Function("LEN",new NativeSqlOperator("Concat",[Function("RTRIM",a),Function("LTRIM",b)])),static row=>row.A is null||row.B is null?null:(row.A.TrimEnd(' ')+row.B.TrimStart(' ')).TrimEnd(' ').Length.ToString(CultureInfo.InvariantCulture));
        this.Value("DATALENGTH(LTRIM(A))",Function("DATALENGTH",new NativeSqlConversion("nvarchar(20)",Function("LTRIM",a))),static row=>row.A is null?null:(row.A.TrimStart(' ').Length*2).ToString(CultureInfo.InvariantCulture));
        this.Value("REPLACE(A,'abc',B)",Function("REPLACE",a,Constant("abc"),b),static row=>row.A is null||row.B is null?null:row.A.Replace("abc",row.B,StringComparison.OrdinalIgnoreCase));
        this.Value("CHARINDEX('b',A)",Function("CHARINDEX",Constant("b"),a),static row=>row.A is null?null:(row.A.IndexOf("b",StringComparison.OrdinalIgnoreCase)+1).ToString(CultureInfo.InvariantCulture));
        this.Value("COALESCE(A,'x')",new NativeSqlOperator("Coalesce",[a,Constant("x")]),static row=>row.A??"x");
        this.Value("COALESCE(RTRIM(A),'x')",new NativeSqlOperator("Coalesce",[Function("RTRIM",a),Constant("x")]),static row=>row.A?.TrimEnd(' ')??"x");
        var joined=new NativeSqlOperator("Concat",[Function("RTRIM",a),Function("RTRIM",b)]);
        // 取り込みで作る、普通の C# の形。a+b!="" ? a+b : null
        this.Value("空なら NULL",new NativeSqlOperator("Case",[new NativeBinaryExpression("!=",joined,Constant("")){OrdinalText=true},joined,Constant(null)]),static row=>row.A is null||row.B is null||row.A.TrimEnd(' ')+row.B.TrimEnd(' ')==""?null:row.A.TrimEnd(' ')+row.B.TrimEnd(' '));
        this.Value("空なら NULL(==)",new NativeSqlOperator("Case",[new NativeBinaryExpression("==",joined,Constant("")){OrdinalText=true},Constant(null),joined]),static row=>row.A is null||row.B is null||row.A.TrimEnd(' ')+row.B.TrimEnd(' ')==""?null:row.A.TrimEnd(' ')+row.B.TrimEnd(' '));
        // 空白だけの値も '' と等しくなる比べ方。式だけにはできない。
        this.Value("NULLIF(A,'')",new NativeSqlOperator("Case",[Binary("==",a,Constant("")),Constant(null),a]),static row=>row.A?.TrimEnd(' ')==""?null:row.A);
        var three=new NativeSqlOperator("Concat",[new NativeSqlOperator("Concat",[a,Function("LTRIM",b)]),Function("RTRIM",a)]);
        this.Value("3つをつなぐ",three,static row=>row.A is null||row.B is null?null:row.A+row.B.TrimStart(' ')+row.A.TrimEnd(' '));
        this.Where("3つをつないだ値が NULL",new NativeSqlOperator("IsNull",[three]),static (row,_)=>row.A is null||row.B is null);
        this.Value("char(3)",new NativeSqlConversion("nchar(6)",a),static row=>row.A?.PadRight(6));
        foreach(var nullable in new[]{true,false}){
            var rows=Rows(nullable);
            // どの行でも同じ値になるキー。全部の行が1つにまとまる。
            var one=Function("SIGN",Function("LEN",Constant("a")));
            foreach(var collation in new[]{ignoresCase,exact,keepsSpaces}){
                var rule=SqlCollation.Get(collation);
                Aggregated("COUNT(A)",new("COUNT",a,false),rows.Count(static row=>row.A is not null).ToString(CultureInfo.InvariantCulture));
                Aggregated("COUNT(DISTINCT A)",new("COUNT",a,true),rows.Where(static row=>row.A is not null).Select(static row=>row.A).Distinct(rule.Comparer).Count().ToString(CultureInfo.InvariantCulture));
                Aggregated("まとめた数",null,rows.Select(static row=>row.A).Distinct(rule.Comparer).Count().ToString(CultureInfo.InvariantCulture));
                void Aggregated(string name,NativeGroupedAggregate? aggregate,string expected){
                    if(aggregate is not null){this.Add(name,nullable,collation,[new NativeGroup([one]),new NativeSelect([new("Value",aggregate)])],[expected]);}
                    else{this.Add(name,nullable,collation,[new NativeGroup([a]),new NativeSelect([new("Value",new NativeGroupedAggregate("COUNT",null,false))]),new NativeGroup([one]),new NativeSelect([new("Value",new NativeGroupedAggregate("COUNT",null,false))])],[expected]);}
                }
            }
        }
    }
    private static bool? And(bool? left,bool? right)=>left==false||right==false?false:left is null||right is null?null:true;
}
