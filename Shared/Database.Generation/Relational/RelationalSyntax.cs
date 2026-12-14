using System.Collections.Immutable;
namespace Shared.Database.Generation;

// `.rel` の構文木(言語仕様4.2)。どの節も元の `.rel` 上の位置を持つ。名前と型はまだ決めていない(束縛は段階2)。

/// <summary>1つの `.rel` ファイル。</summary>
internal sealed record RelationalFile(ImmutableArray<RelationalDeclaration>Declarations){
    public RelationalName? Database{get;init;}
}

/// <summary>構文の解析の結果。誤りがあっても読めた定義は <see cref="File"/> に入る。</summary>
internal sealed record RelationalParseResult(RelationalFile File,ImmutableArray<RelationalDiagnostic>Diagnostics);

/// <summary>名前1つと、その位置。</summary>
internal sealed record RelationalIdentifier(string Name,RelationalSpan Span);

/// <summary>`.` で区切った名前(`Sales.月別売上`、`System.Guid`)。</summary>
internal sealed record RelationalName(ImmutableArray<RelationalIdentifier>Parts,RelationalSpan Span){
    public string Text=>string.Join(".",System.Linq.Enumerable.Select(this.Parts,part=>part.Name));
}

/// <summary>
/// 定義1つ。<c>名前</c> はビュー、<c>名前(型 引数, …)</c> は関数、<c>rec 名前</c> は再帰のビュー。次行に字下げした本体を続けるか、同じ行に <c>= 本体</c> を書く。
/// <see cref="RecursionLimit"/> は <c>rec(数)</c> の数。
/// </summary>
internal sealed record RelationalDeclaration(
    RelationalName Name,
    bool IsRecursive,
    int? RecursionLimit,
    bool HasParameterList,
    ImmutableArray<RelationalParameter>Parameters,
    RelationalPipeline Body,
    RelationalSpan Span){
    public RelationalName? Schema{get;init;}
}

/// <summary>関数の引数 <c>型 名前</c>。</summary>
internal sealed record RelationalParameter(RelationalIdentifier Name,RelationalName Type,RelationalSpan Span);

/// <summary>元の関係と、それに続く段。1行で `|>` でつないだものも、字下げで並べたものも同じ形になる。</summary>
internal sealed record RelationalPipeline(RelationalSource Source,ImmutableArray<RelationalStep>Steps,RelationalSpan Span);

/// <summary>元の関係。</summary>
internal abstract record RelationalSource(RelationalSpan Span){
    internal RelationalIdentifier? Alias{get;init;}
}

/// <summary>Relation・ビュー・関数の名前。<see cref="HasArgumentList"/> が真なら関数の呼び出し。</summary>
internal sealed record RelationalReference(RelationalName Name,bool HasArgumentList,ImmutableArray<RelationalExpression>Arguments,RelationalSpan Span):RelationalSource(Span);

/// <summary>丸括弧で囲んだ1行の式。</summary>
internal sealed record RelationalParenthesized(RelationalPipeline Inner,RelationalSpan Span):RelationalSource(Span);

/// <summary>戻り値の型を宣言したスカラー演算子の本体。</summary>
internal sealed record RelationalScalarBody(RelationalName ReturnType,RelationalExpression Expression,RelationalSpan Span):RelationalSource(Span);

internal sealed record RelationalScalarCall(RelationalName Name,ImmutableArray<RelationalExpression>Arguments,RelationalSpan Span):RelationalExpression(Span);

/// <summary>段1つ。</summary>
internal abstract record RelationalStep(RelationalSpan Span);

internal sealed record RelationalWhere(RelationalExpression Condition,RelationalSpan Span):RelationalStep(Span);

/// <summary><c>project 列, 新しい列 = 式</c>。</summary>
internal sealed record RelationalProject(ImmutableArray<RelationalProjectItem>Items,RelationalSpan Span):RelationalStep(Span);

/// <summary><c>project</c> の項目。<see cref="Expression"/> が無ければ入力の列をそのまま使う。</summary>
internal sealed record RelationalProjectItem(RelationalIdentifier Name,RelationalExpression? Expression,RelationalSpan Span);

/// <summary><c>rename 旧名 -> 新名</c>。</summary>
internal sealed record RelationalRename(ImmutableArray<RelationalRenameItem>Items,RelationalSpan Span):RelationalStep(Span);

internal sealed record RelationalRenameItem(RelationalIdentifier From,RelationalIdentifier To,RelationalSpan Span);

/// <summary><c>extend 新しい列 = 式</c>。</summary>
internal sealed record RelationalExtend(ImmutableArray<RelationalAssignment>Items,RelationalSpan Span):RelationalStep(Span);

/// <summary><c>名前 = 式</c>。<c>extend</c> の項目。</summary>
internal sealed record RelationalAssignment(RelationalIdentifier Name,RelationalExpression Expression,RelationalSpan Span);

/// <summary><c>remove 列</c>。</summary>
internal sealed record RelationalRemove(ImmutableArray<RelationalIdentifier>Names,RelationalSpan Span):RelationalStep(Span);

/// <summary><c>join 右</c>(自然結合)と <c>join 右 on 条件</c>(条件つき結合)。</summary>
internal sealed record RelationalJoin(RelationalPipeline Right,RelationalExpression? Condition,RelationalSpan Span):RelationalStep(Span){
    internal RelationalSpan OperatorSpan{get;init;}=Span;
}

/// <summary><c>matching 右</c> と <c>not matching 右</c>。</summary>
internal sealed record RelationalMatching(RelationalPipeline Right,bool IsNegated,RelationalSpan Span):RelationalStep(Span){
    internal RelationalSpan OperatorSpan{get;init;}=Span;
}

internal enum RelationalSetOperator{
    Union,
    Intersect,
    Except,
}

/// <summary><c>union</c>・<c>intersect</c>・<c>except</c>。</summary>
internal sealed record RelationalSetOperation(RelationalSetOperator Operator,RelationalPipeline Right,RelationalSpan Span):RelationalStep(Span);

/// <summary><c>divide 右</c>(商)。</summary>
internal sealed record RelationalDivide(RelationalPipeline Right,RelationalSpan Span):RelationalStep(Span);

/// <summary><c>group キー</c> と、その下の集約の塊。キーが無ければ全体で1つのグループ。</summary>
internal sealed record RelationalGroup(ImmutableArray<RelationalIdentifier>Keys,ImmutableArray<RelationalAggregate>Aggregates,RelationalSpan Span):RelationalStep(Span);

internal enum RelationalAggregateFunction{
    Count,
    Sum,
    Min,
    Max,
    Avg,
}

/// <summary>集約1つ <c>名前 = 集約(式)</c>。<c>count()</c> は <see cref="Argument"/> を持たない。</summary>
internal sealed record RelationalAggregate(RelationalIdentifier Name,RelationalAggregateFunction Function,RelationalExpression? Argument,RelationalSpan Span);

/// <summary>式(言語仕様4.2・6.6)。</summary>
internal abstract record RelationalExpression(RelationalSpan Span);

/// <summary>リテラル。<see cref="Kind"/> は数値・文字列・<c>true</c>・<c>false</c>・<c>null</c> の字句の種類。<c>null</c> は誤りの回復のためだけに作る(REL0205)。</summary>
internal sealed record RelationalLiteral(RelationalTokenKind Kind,object? Value,RelationalSpan Span):RelationalExpression(Span);

/// <summary>式の名前。入力名がないときは引数、列の順で束縛する。</summary>
internal sealed record RelationalColumnReference(string Name,RelationalSpan Span):RelationalExpression(Span){
    internal RelationalIdentifier? Qualifier{get;init;}
    internal RelationalSpan NameSpan{get;init;}=Span;
}

/// <summary>引数 <c>@名前</c>。</summary>
internal sealed record RelationalParameterReference(string Name,RelationalSpan Span):RelationalExpression(Span);

internal enum RelationalUnaryOperator{
    Not,
    Negate,
}

internal sealed record RelationalUnary(RelationalUnaryOperator Operator,RelationalExpression Operand,RelationalSpan Span):RelationalExpression(Span);

internal enum RelationalBinaryOperator{
    Or,
    And,
    Equal,
    NotEqual,
    Less,
    LessOrEqual,
    Greater,
    GreaterOrEqual,
    Add,
    Subtract,
    Multiply,
    Divide,
    Remainder,
}

internal sealed record RelationalBinary(RelationalBinaryOperator Operator,RelationalExpression Left,RelationalExpression Right,RelationalSpan Span):RelationalExpression(Span);
