using System.Collections.Generic;
using System.Linq;
using Shared.Database.Generation;
using Kind=Shared.Database.Generation.RelationalTokenKind;
using Lexer=Shared.Database.Generation.RelationalLexer;

namespace Test.Seamless.Database.Relational;

public sealed class RelationalLexer{
    [Fact,Trait("Category","Unit")]public void Lex(){
        {
            //字下げから行の終わり・深い字下げ・浅い字下げを作る。空行とコメントだけの行は数えない
            var tokens=Kinds("a =\n    b\n\n    // コメント\n    where c\n\nd = e\n",out var diagnostics);
            Assert.Empty(diagnostics);
            Assert.Equal([
                Kind.Identifier,Kind.Equals,Kind.NewLine,
                Kind.Indent,Kind.Identifier,Kind.NewLine,
                Kind.Where,Kind.Identifier,Kind.NewLine,
                Kind.Dedent,Kind.Identifier,Kind.Equals,Kind.Identifier,Kind.NewLine,
                Kind.EndOfFile],tokens);
        }
        {
            //ファイルの終わりで、開いている塊をすべて閉じる
            var tokens=Kinds("a =\n    b\n    join\n        c",out var diagnostics);
            Assert.Empty(diagnostics);
            Assert.Equal([Kind.NewLine,Kind.Dedent,Kind.Dedent,Kind.EndOfFile],tokens.Skip(tokens.Length-4));
        }
        {
            //予約語・集約の名前・日本語の識別子・バッククォートで囲んだ名前・引数
            var tokens=Tokens("rec where `group` count 商品ID @顧客ID",out var diagnostics);
            Assert.Empty(diagnostics);
            Assert.Equal(Kind.Rec,tokens[0].Kind);
            Assert.Equal(Kind.Where,tokens[1].Kind);
            Assert.Equal((Kind.Identifier,"group"),(tokens[2].Kind,tokens[2].Text));
            Assert.Equal((Kind.Identifier,"count"),(tokens[3].Kind,tokens[3].Text));
            Assert.Equal((Kind.Identifier,"商品ID"),(tokens[4].Kind,tokens[4].Text));
            Assert.Equal((Kind.Parameter,"顧客ID"),(tokens[5].Kind,tokens[5].Text));
        }
        {
            //予約語は小文字だけ
            var tokens=Tokens("Where",out var diagnostics);
            Assert.Empty(diagnostics);
            Assert.Equal(Kind.Identifier,tokens[0].Kind);
        }
        {
            //リテラルの型(言語仕様3章)
            var tokens=Tokens("123 3000000000 5L 1.5m 7m 1.5 \"a\\\"b\\\\c\\nd\\te\"",out var diagnostics);
            Assert.Empty(diagnostics);
            Assert.Equal((Kind.IntegerLiteral,(object)123),(tokens[0].Kind,tokens[0].Value!));
            Assert.Equal((Kind.LongLiteral,(object)3000000000L),(tokens[1].Kind,tokens[1].Value!));
            Assert.Equal((Kind.LongLiteral,(object)5L),(tokens[2].Kind,tokens[2].Value!));
            Assert.Equal((Kind.DecimalLiteral,(object)1.5m),(tokens[3].Kind,tokens[3].Value!));
            Assert.Equal((Kind.DecimalLiteral,(object)7m),(tokens[4].Kind,tokens[4].Value!));
            Assert.Equal((Kind.DoubleLiteral,(object)1.5),(tokens[5].Kind,tokens[5].Value!));
            Assert.Equal((Kind.StringLiteral,(object)"a\"b\\c\nd\te"),(tokens[6].Kind,tokens[6].Value!));
        }
        {
            //記号
            var tokens=Kinds("|> -> == != <= >= < > && || ! + - * / % = ( ) , . : ?",out var diagnostics);
            Assert.Empty(diagnostics);
            Assert.Equal([
                Kind.Pipe,Kind.Arrow,Kind.EqualsEquals,Kind.NotEquals,Kind.LessEquals,Kind.GreaterEquals,Kind.Less,Kind.Greater,
                Kind.AndAnd,Kind.OrOr,Kind.Bang,Kind.Plus,Kind.Minus,Kind.Star,Kind.Slash,Kind.Percent,Kind.Equals,
                Kind.OpenParen,Kind.CloseParen,Kind.Comma,Kind.Dot,Kind.Colon,Kind.Question,Kind.NewLine,Kind.EndOfFile],tokens);
        }
        {
            //行と列は1から数える。CRLF と先頭の BOM を正しく数える
            var tokens=Tokens("\uFEFFa =\r\n    商品",out var diagnostics);
            Assert.Empty(diagnostics);
            Assert.Equal((1,1),(tokens[0].Span.Line,tokens[0].Span.Column));
            var name=tokens.Single(token=>token.Text=="商品");
            Assert.Equal((2,5),(name.Span.Line,name.Span.Column));
        }
        {
            //複数行のコメントの中の改行は行を分けない
            var tokens=Kinds("a = b /* 1\n2 */ |> where c",out var diagnostics);
            Assert.Empty(diagnostics);
            Assert.Equal([Kind.Identifier,Kind.Equals,Kind.Identifier,Kind.Pipe,Kind.Where,Kind.Identifier,Kind.NewLine,Kind.EndOfFile],tokens);
        }
        {
            //字下げのタブ
            Tokens("a =\n\tb",out var diagnostics);
            Assert.Equal(("REL0001",2,1),Single(diagnostics));
        }
        {
            //外側のどの塊ともそろわない字下げ
            Tokens("a =\n    b\n        c\n      d",out var diagnostics);
            Assert.Equal(("REL0001",4,7),Single(diagnostics));
        }
        {
            //行をまたぐ丸括弧
            Tokens("a = (b\n)",out var diagnostics);
            Assert.Equal(("REL0001",1,5),Single(diagnostics));
        }
        {
            //閉じていない文字列・コメント・バッククォート
            Tokens("a = \"abc\nb = 1",out var diagnostics);
            Assert.Equal(("REL0001",1,5),Single(diagnostics));
            Tokens("a = b /* abc",out diagnostics);
            Assert.Equal(("REL0001",1,7),Single(diagnostics));
            Tokens("a = `abc",out diagnostics);
            Assert.Equal(("REL0001",1,5),Single(diagnostics));
        }
        {
            //使えないエスケープ・数の後ろの文字・大きすぎる整数・使えない文字・引数の名前が無い `@`
            Tokens("\"\\x\"",out var diagnostics);
            Assert.Equal(("REL0001",1,2),Single(diagnostics));
            Tokens("1e3",out diagnostics);
            Assert.Equal(("REL0001",1,1),Single(diagnostics));
            Tokens("99999999999999999999",out diagnostics);
            Assert.Equal(("REL0001",1,1),Single(diagnostics));
            Tokens("a # b",out diagnostics);
            Assert.Equal(("REL0001",1,3),Single(diagnostics));
            Tokens("@ a",out diagnostics);
            Assert.Equal(("REL0001",1,1),Single(diagnostics));
        }
    }

    private static List<RelationalToken>Tokens(string text,out List<RelationalDiagnostic>diagnostics){
        diagnostics=[];
        return [..Lexer.Lex(text,diagnostics)];
    }

    private static Kind[]Kinds(string text,out List<RelationalDiagnostic>diagnostics)=>[..Tokens(text,out diagnostics).Select(token=>token.Kind)];

    private static (string Id,int Line,int Column)Single(List<RelationalDiagnostic>diagnostics){
        var diagnostic=Assert.Single(diagnostics);
        return (diagnostic.Id,diagnostic.Span.Line,diagnostic.Span.Column);
    }
}
