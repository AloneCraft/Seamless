using System.Collections.Generic;
namespace Shared.Database.Generation;

/// <summary>`.rel` の中の位置。行と列は1から数える。列は行の先頭からの UTF-16 の文字数に1を足したもの。</summary>
internal readonly record struct RelationalSpan(int Start,int End,int Line,int Column){
    public int Length=>this.End-this.Start;

    /// <summary>2つの位置を含む範囲。行と列は先の位置のものを使う。</summary>
    public RelationalSpan To(RelationalSpan last)=>new(this.Start,last.End,this.Line,this.Column);
}

/// <summary>`.rel` の診断1つ。番号は言語仕様8章の REL の番号。<see cref="Path"/> は束縛の診断でだけ入る(構文の診断は呼ぶ側がファイルを知っている)。</summary>
internal sealed record RelationalDiagnostic(string Id,string Message,RelationalSpan Span,string? Path=null);

internal enum RelationalTokenKind{
    EndOfFile,
    /// <summary>論理的な行の終わり。空行とコメントだけの行には出ない。</summary>
    NewLine,
    /// <summary>前の行より1段深い字下げ。</summary>
    Indent,
    /// <summary>字下げが1段浅くなった。</summary>
    Dedent,
    Identifier,
    /// <summary>引数 `@名前`。<see cref="RelationalToken.Text"/> は `@` を除いた名前。</summary>
    Parameter,
    IntegerLiteral,
    LongLiteral,
    DecimalLiteral,
    DoubleLiteral,
    StringLiteral,
    // 予約語
    Rec,
    Where,
    Project,
    Rename,
    Extend,
    Remove,
    As,
    Join,
    On,
    Matching,
    Not,
    Union,
    Intersect,
    Except,
    Divide,
    Group,
    True,
    False,
    Null,
    // 記号
    Pipe,
    Arrow,
    Equals,
    EqualsEquals,
    NotEquals,
    Less,
    LessEquals,
    Greater,
    GreaterEquals,
    AndAnd,
    OrOr,
    Bang,
    Plus,
    Minus,
    Star,
    Slash,
    Percent,
    OpenParen,
    CloseParen,
    Comma,
    Dot,
    Colon,
    /// <summary>`?`。NULL 許容の型を書いたときの診断(REL0205)のためだけにある。</summary>
    Question,
}

/// <summary>
/// 字句1つ。<see cref="Text"/> は識別子なら名前(バッククォートを除く)、文字列なら解釈した中身、数値なら接尾辞を除いた数字。
/// <see cref="Value"/> は数値・文字列のリテラルの値。
/// </summary>
internal sealed record RelationalToken(RelationalTokenKind Kind,string Text,object? Value,RelationalSpan Span){
    private static readonly Dictionary<string,RelationalTokenKind>keywords=new(System.StringComparer.Ordinal){
        ["rec"]=RelationalTokenKind.Rec,
        ["where"]=RelationalTokenKind.Where,
        ["project"]=RelationalTokenKind.Project,
        ["rename"]=RelationalTokenKind.Rename,
        ["extend"]=RelationalTokenKind.Extend,
        ["remove"]=RelationalTokenKind.Remove,
        ["as"]=RelationalTokenKind.As,
        ["join"]=RelationalTokenKind.Join,
        ["on"]=RelationalTokenKind.On,
        ["matching"]=RelationalTokenKind.Matching,
        ["not"]=RelationalTokenKind.Not,
        ["union"]=RelationalTokenKind.Union,
        ["intersect"]=RelationalTokenKind.Intersect,
        ["except"]=RelationalTokenKind.Except,
        ["divide"]=RelationalTokenKind.Divide,
        ["group"]=RelationalTokenKind.Group,
        ["true"]=RelationalTokenKind.True,
        ["false"]=RelationalTokenKind.False,
        ["null"]=RelationalTokenKind.Null,
    };

    /// <summary>予約語ならその種類を返す。予約語は小文字だけ(言語仕様3章)。</summary>
    public static bool TryGetKeyword(string text,out RelationalTokenKind kind)=>keywords.TryGetValue(text,out kind);

    /// <summary>診断に出す字句の見た目。</summary>
    public string Display(){
        switch(this.Kind){
            case RelationalTokenKind.EndOfFile:
                return "ファイルの終わり";
            case RelationalTokenKind.NewLine:
                return "行の終わり";
            case RelationalTokenKind.Indent:
                return "深い字下げ";
            case RelationalTokenKind.Dedent:
                return "浅い字下げ";
            case RelationalTokenKind.Parameter:
                return "@"+this.Text;
            case RelationalTokenKind.StringLiteral:
                return "文字列";
            default:
                return "`"+this.Text+"`";
        }
    }
}
