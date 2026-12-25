using MySqlConnector;
using Seamless.Database.MySql;
using Xunit;
using Xunit.Abstractions;

namespace Database.Verification.Tests.MySql;

/// <summary>
/// 読み取り器が、式を MySQL と同じ順に読むこと。読み違えは、エラーにならずに答えだけが変わる。
/// 式をたくさん作り、読んだとおりに括弧を付けた式と、元の式を、MySQL がビューとして覚える形で比べる。
/// </summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class MySqlPrecedence(ITestOutputHelper output){
    private static readonly string[] operators=["+","-","*","/","DIV","%","MOD","^","&","|","<<",">>","||","&&","AND","OR","XOR","=","<=>","<>","!=","<",">=","AND","OR","=","+","-"];
    private static readonly string[] endings=[" IS NULL"," IS NOT NULL"," IS TRUE"," IS NOT FALSE"," IS UNKNOWN"," IN(1,b)"," NOT IN(2,3)"," LIKE 'a'"," NOT LIKE '1%' ESCAPE '|'"," BETWEEN a AND 3"," NOT BETWEEN 1 AND b+1"," BETWEEN 1 AND 2 AND c"," BETWEEN 1 AND 2 IS NULL",
        " + INTERVAL 1 DAY"," - INTERVAL b+1 MONTH"," COLLATE utf8mb4_bin"];
    private static readonly string[] beginnings=["-","~","NOT ","!","- -","+","NOT NOT ","INTERVAL 1 DAY + "];
    private static string Expression(Random random,int depth){
        var text=new global::System.Text.StringBuilder();
        var count=random.Next(1,5);
        for(var index=0;index<count;index++){
            if(index!=0){text.Append(' ').Append(operators[random.Next(operators.Length)]).Append(' ');}
            if(random.Next(4)==0){text.Append(beginnings[random.Next(beginnings.Length)]);}
            text.Append(random.Next(depth<2?9:7) switch{
                0=>"a",1=>"b",2=>"c",3=>"1",4=>"2.5",5=>"'3'",6=>"a",
                7=>"("+Expression(random,depth+1)+")",
                _=>random.Next(2)==0?$"CASE {Expression(random,depth+1)} WHEN {Expression(random,depth+1)} THEN a ELSE {Expression(random,depth+1)} END":$"IF({Expression(random,depth+1)},{Expression(random,depth+1)},c)"
            });
            if(random.Next(4)==0){text.Append(endings[random.Next(endings.Length)]);}
        }
        return text.ToString();
    }
    // 読んだ木を、括弧を全部付けて書く。
    private static string Whole(MySqlExpression expression)=>expression switch{
        MySqlLiteral{Kind:MySqlLiteralKind.Text,Text:var text}=>"'"+text+"'",
        MySqlLiteral literal=>literal.Text,
        MySqlName name=>name.Parts[^1],
        MySqlUnary unary=>$"({unary.Operator} {Whole(unary.Operand)})",
        MySqlBinary binary=>$"({Whole(binary.Left)} {binary.Operator} {Whole(binary.Right)})",
        MySqlIs test=>$"({Whole(test.Operand)} IS {(test.Not?"NOT ":"")}{test.What})",
        MySqlBetween between=>$"({Whole(between.Operand)} {(between.Not?"NOT ":"")}BETWEEN {Whole(between.Low)} AND {Whole(between.High)})",
        MySqlInList list=>$"({Whole(list.Operand)} {(list.Not?"NOT ":"")}IN({string.Join(",",list.Items.Select(Whole))}))",
        MySqlLike like=>$"({Whole(like.Operand)} {(like.Not?"NOT ":"")}LIKE {Whole(like.Pattern)}{(like.Escape is{} escape?" ESCAPE "+Whole(escape):"")})",
        MySqlCase branch=>$"(CASE {(branch.Input is{} input?Whole(input):"")} {string.Join(" ",branch.Branches.Select(static item=>$"WHEN {Whole(item.When)} THEN {Whole(item.Then)}"))} ELSE {Whole(branch.Else!)} END)",
        MySqlCollate collate=>$"({Whole(collate.Operand)} COLLATE {collate.Collation})",
        MySqlDateMove move=>$"({Whole(move.Operand)} {(move.Subtract?"-":"+")} INTERVAL {Whole(move.Amount)} {move.Unit})",
        MySqlCall call=>$"{call.Name}({string.Join(",",call.Arguments.Select(Whole))})",
        _=>throw new InvalidOperationException(expression.GetType().Name)
    };

    [MySqlFact]public Task ExpressionsAreReadInTheSameOrder()=>this.Read("");
    [MySqlFact]public Task ExpressionsAreReadInTheSameOrderWithConcatenation()=>this.Read("ANSI");
    [MySqlFact]public Task ExpressionsAreReadInTheSameOrderWithStrongNot()=>this.Read("HIGH_NOT_PRECEDENCE");
    private async Task Read(string mode){
        await using var server=await MySqlServer.CreateAsync([],[("table",["CREATE TABLE t(a int,b int,c int)"])]);
        await using var connection=server.Connect();
        await connection.OpenAsync();
        await Execute($"SET SESSION sql_mode='{mode}'");
        // ANSI などは、中身の設定に広げて覚えられる。目録と同じ文字を、読み取り器に渡す。
        await using(var command=new MySqlCommand("SELECT @@sql_mode",(MySqlConnection)connection)){mode=(string)(await command.ExecuteScalarAsync())!;}
        var random=new Random(20261225);
        var (same,refused,invalid,onlyHere)=(0,0,0,0);
        var different=new List<string>();
        for(var index=0;index<2000;index++){
            var text=Expression(random,0);
            string? whole=null;
            try{whole=Whole(MySqlSyntax.Expression(text,MySqlMode.Of(mode)));}catch(NotSupportedException){}
            var first=await Stored(text);
            if(whole is null){
                if(first is null){invalid++;}else{refused++;}
                continue;
            }
            // MySQL が読めない式は、目録にも手続きにも残らない。
            if(first is null){
                onlyHere++;
                continue;
            }
            var second=await Stored(whole);
            if(first==second){same++;}else{different.Add($"{text}\n  読んだ形 {whole}\n  MySQL    {first}\n  括弧付き {second}");}
        }
        output.WriteLine($"{mode}: 同じ {same}、違う {different.Count}、読み取り器だけが断る {refused}、どちらも読めない {invalid}、MySQL だけが断る {onlyHere}");
        Assert.True(different.Count==0,string.Join("\n",different.OrderBy(static item=>item.Length).Take(20)));
        Assert.True(same>1000,$"比べた式が少なすぎます: {same}");

        async Task<string?> Stored(string text){
            try{await Execute("CREATE OR REPLACE VIEW v AS SELECT "+text+" AS x FROM t");}catch(MySqlConnector.MySqlException){return null;}
            await using var command=new MySqlCommand("SELECT VIEW_DEFINITION FROM information_schema.VIEWS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='v'",(MySqlConnection)connection);
            return (string)(await command.ExecuteScalarAsync())!;
        }
        async Task Execute(string sql){
            await using var command=new MySqlCommand(sql,(MySqlConnection)connection);
            await command.ExecuteNonQueryAsync();
        }
    }
}
