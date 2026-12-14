using System;
using System.Globalization;
using System.Linq;
using Shared.Database.Generation;
using Parser=Shared.Database.Generation.RelationalParser;

namespace Test.Seamless.Database.Relational;

public sealed class RelationalParser{
    [Fact]
    public void DatabaseAndSchemaScopesFollowIndentation(){
        var result=Parser.Parse("""
            database Retail.StoreDb
                schema Sales
                    decimal 税込価格(decimal 価格) = 価格 * 1.10m
                    価格表 = 商品
                schema Archive
                    値引き = Sales.価格表
                全商品 = 商品
            """);
        Assert.Empty(result.Diagnostics);
        Assert.Equal("Retail.StoreDb",result.File.Database?.Text);
        Assert.Equal(["Sales","Sales","Archive",null],result.File.Declarations.Select(item=>item.Schema?.Text));
        Assert.Equal(["税込価格","価格表","値引き","全商品"],result.File.Declarations.Select(item=>item.Name.Text));
    }

    [Fact,Trait("Category","Unit")]public void Parse(){
        {
            //言語仕様2章の例がすべて読め、字下げの塊が段と右側の式になる
            var result=Parser.Parse("""
                // 選択と射影
                在庫切れ商品 =
                    商品
                    where 在庫数 == 0
                    project 商品ID, 名前, 在庫数

                顧客の注文(int 顧客ID)
                    注文
                    where 注文.顧客ID == 顧客ID

                商品別売上
                    注文明細
                    join 商品
                    group 商品ID, 名前
                        数量計 = sum(数量)
                        売上   = sum(小計)

                注文のある顧客 = 顧客 |> matching 注文
                注文の無い顧客 = 顧客 |> not matching 注文

                明細と商品名 =
                    注文明細
                    join on 商品ID == 品番
                        商品
                        rename 商品ID -> 品番, 名前 -> 商品名
                    project 注文ID, 行番号, 商品名, 金額 = 単価 * 数量

                在庫金額 =
                    商品
                    extend 在庫金額 = 単価 * 在庫数
                    remove 単価

                全商品を買った顧客 =
                    注文明細
                    join 注文
                    project 顧客ID, 商品ID
                    divide
                        商品
                        project 商品ID

                rec 含まれる部品
                    部品構成
                    union
                        含まれる部品
                        join
                            部品構成
                            rename 親部品 -> 子部品, 子部品 -> 孫部品
                        project 親部品, 子部品 = 孫部品
                """);
            Assert.Empty(result.Diagnostics);
            Assert.Equal([
                "在庫切れ商品 = 商品 |> where (在庫数 == 0) |> project 商品ID, 名前, 在庫数",
                "顧客の注文(int 顧客ID) = 注文 |> where (注文.顧客ID == 顧客ID)",
                "商品別売上 = 注文明細 |> join [商品] |> group 商品ID, 名前 { 数量計 = Sum(数量); 売上 = Sum(小計) }",
                "注文のある顧客 = 顧客 |> matching [注文]",
                "注文の無い顧客 = 顧客 |> not matching [注文]",
                "明細と商品名 = 注文明細 |> join [商品 |> rename 商品ID -> 品番, 名前 -> 商品名] on (商品ID == 品番) |> project 注文ID, 行番号, 商品名, 金額 = (単価 * 数量)",
                "在庫金額 = 商品 |> extend 在庫金額 = (単価 * 在庫数) |> remove 単価",
                "全商品を買った顧客 = 注文明細 |> join [注文] |> project 顧客ID, 商品ID |> divide [商品 |> project 商品ID]",
                "rec 含まれる部品 = 部品構成 |> union [含まれる部品 |> join [部品構成 |> rename 親部品 -> 子部品, 子部品 -> 孫部品] |> project 親部品, 子部品 = 孫部品]",
                ],result.File.Declarations.Select(Dump));
        }
        {
            //1行で `|>` でつないだ形と、字下げで並べた形は同じ木になる
            var line=Parser.Parse("a = 商品 |> where 在庫数 > 0 |> project 商品ID\n");
            var block=Parser.Parse("a\n    商品\n    where 在庫数 > 0\n    project 商品ID\n");
            var mixed=Parser.Parse("a =\n    商品 |> where 在庫数 > 0\n    project\n        商品ID\n");
            Assert.Empty(line.Diagnostics.Concat(block.Diagnostics).Concat(mixed.Diagnostics));
            Assert.Equal(Dump(line.File.Declarations[0]),Dump(block.File.Declarations[0]));
            Assert.Equal(Dump(line.File.Declarations[0]),Dump(mixed.File.Declarations[0]));
        }
        {
            //丸括弧で入れ子にした1行の式、関数の呼び出し、スキーマ付きの名前、rec(数)、キーなしの group、バッククォート
            var result=Parser.Parse("""
                a = 顧客 |> union (東京の顧客 |> where 地域 == "東京") |> except Sales.月別(@x, 3)
                rec(100) b = c |> union d
                c =
                    注文明細
                    group
                        件数 = count()
                        平均 = avg(小計 * 2)
                d(int x, System.Guid y) = `group` |> where !(x + -1 >= 2 || false) && true
                """);
            Assert.Empty(result.Diagnostics);
            Assert.Equal([
                "a = 顧客 |> union [(東京の顧客 |> where (地域 == \"東京\"))] |> except [Sales.月別(@x, 3)]",
                "rec(100) b = c |> union [d]",
                "c = 注文明細 |> group  { 件数 = Count(); 平均 = Avg((小計 * 2)) }",
                "d(int x, System.Guid y) = group |> where (!(((x + -1) >= 2) || False) && True)",
                ],result.File.Declarations.Select(Dump));
        }
        {
            //演算子の強さは C# と同じ(* は + より強く、比較は && より強い)
            var result=Parser.Parse("a = b |> where x + y * 2 < 10 && p == q || r\n");
            Assert.Empty(result.Diagnostics);
            Assert.Equal("a = b |> where ((((x + (y * 2)) < 10) && (p == q)) || r)",Dump(result.File.Declarations[0]));
        }
        {
            //誤りのあとは次の定義まで読み飛ばし、読めた定義は残す。診断は位置の順
            var result=Parser.Parse("""
                a = 顧客 |> where 名前 == null
                b =
                    商品
                      where 在庫数 > 0
                c = 商品 |> where 在庫数 > 0
                d(int? x) = 注文
                """);
            Assert.Equal([("REL0205",1,23),("REL0001",4,7),("REL0205",6,6)],result.Diagnostics.Select(Position));
            Assert.Equal(["a","c","d"],result.File.Declarations.Select(declaration=>declaration.Name.Text));
        }
        {
            //構文の誤りの見本(番号・行・列)
            Assert.Equal(("REL0001",1,15),Error("a = b |> join on x == y c\n"));
            Assert.Equal(("REL0001",1,10),Error("a = b |> group k\n"));
            Assert.Equal(("REL0001",3,17),Error("a =\n    b\n    where x > 0 |> project y\n"));
            Assert.Equal(("REL0001",3,5),Error("a =\n    b\n    |> where x > 0\n"));
            Assert.Equal(("REL0001",4,10),Error("a =\n    b\n    project\n        x, y\n"));
            Assert.Equal(("REL0001",1,23),Error("a = b |> where x == y == z\n"));
            Assert.Equal(("REL0001",1,22),Error("a = b |> where x < y < z\n"));
            Assert.Equal(("REL0001",1,18),Error("a = b |> where x = 1\n"));
            Assert.Empty(Parser.Parse("a = b |> where len(x) > 1\n").Diagnostics);
            Assert.Equal(("REL0001",2,5),Error("a = b\n    where x > 0\n"));
            Assert.Equal(("REL0001",1,5),Error("rec(0) a = b\n"));
            Assert.Equal(("REL0001",4,13),Error("a =\n    b\n    group\n        n = total(x)\n"));
            Assert.Equal(("REL0001",4,19),Error("a =\n    b\n    group\n        n = count(x)\n"));
            Assert.Equal(("REL0001",1,3),Error("  a = b\n"));
            Assert.Equal(("REL0001",1,17),Error("a = b |> remove where\n"));
            Assert.Equal(("REL0001",4,5),Error("a =\n    b\n    group k\n    where x\n"));
            Assert.Equal(("REL0001",3,19),Error("a =\n    b\n    join on x == y\n"));
            Assert.Equal(("REL0001",1,14),Error("a = b |> not union c\n"));
            Assert.Equal(("REL0001",1,7),Error("a = b c\n"));
        }
        {
            //予約語を名前に使ったときは、バッククォートの案内を出す
            var result=Parser.Parse("a = b |> remove where\n");
            Assert.Contains("バッククォート",Assert.Single(result.Diagnostics).Message);
        }
        {
            //空のファイル
            var result=Parser.Parse("");
            Assert.Empty(result.Diagnostics);
            Assert.Empty(result.File.Declarations);
        }
    }

    private static (string Id,int Line,int Column)Position(RelationalDiagnostic diagnostic)=>(diagnostic.Id,diagnostic.Span.Line,diagnostic.Span.Column);

    private static (string Id,int Line,int Column)Error(string text){
        var result=Parser.Parse(text);
        return Position(Assert.Single(result.Diagnostics));
    }

    private static string Dump(RelationalDeclaration declaration){
        var head=declaration.Name.Text;
        if(declaration.IsRecursive){
            var limit="";
            if(declaration.RecursionLimit is int value){
                limit="("+value+")";
            }
            head="rec"+limit+" "+head;
        }
        if(declaration.HasParameterList){
            head+="("+string.Join(", ",declaration.Parameters.Select(parameter=>parameter.Type.Text+" "+parameter.Name.Name))+")";
        }
        return head+" = "+Dump(declaration.Body);
    }

    private static string Dump(RelationalPipeline pipeline)=>Dump(pipeline.Source)+string.Concat(pipeline.Steps.Select(step=>" |> "+Dump(step)));

    private static string Dump(RelationalSource source){
        switch(source){
            case RelationalReference reference:
                if(reference.HasArgumentList){
                    return reference.Name.Text+"("+string.Join(", ",reference.Arguments.Select(Dump))+")";
                }
                return reference.Name.Text;
            case RelationalParenthesized parenthesized:
                return "("+Dump(parenthesized.Inner)+")";
            default:
                throw new InvalidOperationException();
        }
    }

    private static string Dump(RelationalStep step){
        switch(step){
            case RelationalWhere where:
                return "where "+Dump(where.Condition);
            case RelationalProject project:
                return "project "+string.Join(", ",project.Items.Select(Dump));
            case RelationalRename rename:
                return "rename "+string.Join(", ",rename.Items.Select(item=>item.From.Name+" -> "+item.To.Name));
            case RelationalExtend extend:
                return "extend "+string.Join(", ",extend.Items.Select(item=>item.Name.Name+" = "+Dump(item.Expression)));
            case RelationalRemove remove:
                return "remove "+string.Join(", ",remove.Names.Select(name=>name.Name));
            case RelationalJoin join:
                if(join.Condition is null){
                    return "join ["+Dump(join.Right)+"]";
                }
                return "join ["+Dump(join.Right)+"] on "+Dump(join.Condition);
            case RelationalMatching matching:
                if(matching.IsNegated){
                    return "not matching ["+Dump(matching.Right)+"]";
                }
                return "matching ["+Dump(matching.Right)+"]";
            case RelationalSetOperation operation:
                return operation.Operator.ToString().ToLowerInvariant()+" ["+Dump(operation.Right)+"]";
            case RelationalDivide divide:
                return "divide ["+Dump(divide.Right)+"]";
            case RelationalGroup group:
                return "group "+string.Join(", ",group.Keys.Select(key=>key.Name))+" { "+string.Join("; ",group.Aggregates.Select(Dump))+" }";
            default:
                throw new InvalidOperationException();
        }
    }

    private static string Dump(RelationalProjectItem item){
        if(item.Expression is null){
            return item.Name.Name;
        }
        return item.Name.Name+" = "+Dump(item.Expression);
    }

    private static string Dump(RelationalAggregate aggregate){
        var argument="";
        if(aggregate.Argument is not null){
            argument=Dump(aggregate.Argument);
        }
        return aggregate.Name.Name+" = "+aggregate.Function+"("+argument+")";
    }

    private static string Dump(RelationalExpression expression){
        switch(expression){
            case RelationalLiteral literal:
                if(literal.Kind==RelationalTokenKind.StringLiteral){
                    return "\""+literal.Value+"\"";
                }
                return Convert.ToString(literal.Value,CultureInfo.InvariantCulture)??"null";
            case RelationalColumnReference column:
                return (column.Qualifier is{} qualifier?qualifier.Name+".":"")+column.Name;
            case RelationalParameterReference parameter:
                return "@"+parameter.Name;
            case RelationalUnary unary:
                if(unary.Operator==RelationalUnaryOperator.Not){
                    return "!"+Dump(unary.Operand);
                }
                return "-"+Dump(unary.Operand);
            case RelationalBinary binary:
                return "("+Dump(binary.Left)+" "+Symbol(binary.Operator)+" "+Dump(binary.Right)+")";
            default:
                throw new InvalidOperationException();
        }
    }

    private static string Symbol(RelationalBinaryOperator op){
        switch(op){
            case RelationalBinaryOperator.Or:
                return "||";
            case RelationalBinaryOperator.And:
                return "&&";
            case RelationalBinaryOperator.Equal:
                return "==";
            case RelationalBinaryOperator.NotEqual:
                return "!=";
            case RelationalBinaryOperator.Less:
                return "<";
            case RelationalBinaryOperator.LessOrEqual:
                return "<=";
            case RelationalBinaryOperator.Greater:
                return ">";
            case RelationalBinaryOperator.GreaterOrEqual:
                return ">=";
            case RelationalBinaryOperator.Add:
                return "+";
            case RelationalBinaryOperator.Subtract:
                return "-";
            case RelationalBinaryOperator.Multiply:
                return "*";
            case RelationalBinaryOperator.Divide:
                return "/";
            default:
                return "%";
        }
    }
}
