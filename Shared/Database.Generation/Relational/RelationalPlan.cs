using System.Collections.Immutable;
namespace Shared.Database.Generation;

// 論理プラン(言語仕様7.2)。名前と型が決まった演算の木。どの節も出力の見出しと元の `.rel` 上の位置を持つ。
// extend・remove・matching・not matching は束縛のときに他の節へ置き換え(言語仕様6.4)、専用の節を持たない。

internal abstract record RelationalPlan(RelationalHeading Heading,RelationalSpan Span);

/// <summary>Relation をそのまま読む。</summary>
internal sealed record RelationalScanPlan(RelationalCatalogObject Relation,RelationalHeading Heading,RelationalSpan Span):RelationalPlan(Heading,Span);

/// <summary>`.rel` の別の定義(ビュー・関数)を呼ぶ。<see cref="Arguments"/> は関数の引数。</summary>
internal sealed record RelationalCallPlan(string? Schema,string Name,ImmutableArray<RelationalBoundExpression>Arguments,RelationalHeading Heading,RelationalSpan Span):RelationalPlan(Heading,Span);

/// <summary>再帰項の中の自分の名前(前の回で増えた行)。</summary>
internal sealed record RelationalRecursiveReferencePlan(RelationalHeading Heading,RelationalSpan Span):RelationalPlan(Heading,Span);

/// <summary>選択 σ。</summary>
internal sealed record RelationalFilterPlan(RelationalPlan Input,RelationalBoundExpression Condition,RelationalSpan Span):RelationalPlan(Input.Heading,Span);

/// <summary>射影 π。見出しは <see cref="Columns"/> の順。重複を除く。</summary>
internal sealed record RelationalProjectPlan(RelationalPlan Input,ImmutableArray<RelationalProjection>Columns,RelationalHeading Heading,RelationalSpan Span):RelationalPlan(Heading,Span);

/// <summary>射影の列1つ。</summary>
internal sealed record RelationalProjection(string Name,RelationalBoundExpression Expression);

/// <summary>改名 ρ。見出しは入力と同じ並びで、名前だけが変わる。</summary>
internal sealed record RelationalRenamePlan(RelationalPlan Input,RelationalHeading Heading,RelationalSpan Span):RelationalPlan(Heading,Span);

/// <summary>
/// 結合。<see cref="NaturalKeys"/> は自然結合で等しくする列の組(左の位置、右の位置)。自然結合の見出しは左の列と、右の列のうち左に無いもの。
/// <see cref="Condition"/> は条件つき結合の条件で、左の列のあとに右の列を並べた見出しで束縛してある。条件つき結合の見出しは左の列と右の列。
/// </summary>
internal sealed record RelationalJoinPlan(
    RelationalPlan Left,
    RelationalPlan Right,
    ImmutableArray<(int Left,int Right)>NaturalKeys,
    RelationalBoundExpression? Condition,
    RelationalHeading Heading,
    RelationalSpan Span):RelationalPlan(Heading,Span);

/// <summary>和・共通部分・差。見出しは左と同じ。<see cref="RightOrder"/> は左の列の順に並べたときの右の列の位置。</summary>
internal sealed record RelationalSetPlan(RelationalSetOperator Operator,RelationalPlan Left,RelationalPlan Right,ImmutableArray<int>RightOrder,RelationalSpan Span):RelationalPlan(Left.Heading,Span);

/// <summary>商 ÷(言語仕様6.5)。見出しは左の列から右の列を除いたもの。</summary>
internal sealed record RelationalDividePlan(RelationalPlan Left,RelationalPlan Right,RelationalHeading Heading,RelationalSpan Span):RelationalPlan(Heading,Span);

/// <summary>グループ集約 γ。<see cref="Keys"/> は入力の列の位置。見出しはキー、続いて集約。</summary>
internal sealed record RelationalGroupPlan(RelationalPlan Input,ImmutableArray<int>Keys,ImmutableArray<RelationalBoundAggregate>Aggregates,RelationalHeading Heading,RelationalSpan Span):RelationalPlan(Heading,Span);

/// <summary>集約1つ。<see cref="Argument"/> は <c>count()</c> では null。<see cref="Type"/> は結果の型(言語仕様6.3の表)。</summary>
internal sealed record RelationalBoundAggregate(string Name,RelationalAggregateFunction Function,RelationalBoundExpression? Argument,RelationalType Type);

/// <summary>再帰(言語仕様10章)。<see cref="Step"/> の中の <see cref="RelationalRecursiveReferencePlan"/> が前の回で増えた行。</summary>
internal sealed record RelationalRecursivePlan(RelationalPlan Base,RelationalPlan Step,int? Limit,RelationalSpan Span):RelationalPlan(Base.Heading,Span);

/// <summary>型の決まった式。</summary>
internal abstract record RelationalBoundExpression(RelationalType Type,RelationalSpan Span);

/// <summary>入力の見出しの列。<see cref="Index"/> はその見出しの中の位置。</summary>
internal sealed record RelationalBoundColumn(string Name,int Index,RelationalType Type,RelationalSpan Span):RelationalBoundExpression(Type,Span);

internal sealed record RelationalBoundParameter(string Name,RelationalType Type,RelationalSpan Span):RelationalBoundExpression(Type,Span);

internal sealed record RelationalBoundLiteral(object Value,RelationalType Type,RelationalSpan Span):RelationalBoundExpression(Type,Span);

internal sealed record RelationalBoundUnary(RelationalUnaryOperator Operator,RelationalBoundExpression Operand,RelationalType Type,RelationalSpan Span):RelationalBoundExpression(Type,Span);

/// <summary>二項演算。<see cref="Type"/> は結果の型。数値の演算と比較では、両辺を広げた型が <see cref="OperandType"/>。</summary>
internal sealed record RelationalBoundBinary(
    RelationalBinaryOperator Operator,
    RelationalBoundExpression Left,
    RelationalBoundExpression Right,
    RelationalType OperandType,
    RelationalType Type,
    RelationalSpan Span):RelationalBoundExpression(Type,Span);

internal sealed record RelationalScalarPlan(RelationalType ReturnType,RelationalBoundExpression Expression,RelationalSpan Span):RelationalPlan(new RelationalHeading([]),Span);

internal sealed record RelationalBoundScalarCall(string? Schema,string Name,ImmutableArray<RelationalBoundExpression>Arguments,RelationalType Type,RelationalSpan Span):RelationalBoundExpression(Type,Span);

/// <summary>束縛した引数。</summary>
internal sealed record RelationalBoundParameterDeclaration(string Name,RelationalType Type);

/// <summary>束縛した定義1つ。<see cref="IsFunction"/> が偽ならビュー。</summary>
internal sealed record RelationalBoundDeclaration(
    string Path,
    string? Schema,
    string Name,
    bool IsFunction,
    ImmutableArray<RelationalBoundParameterDeclaration>Parameters,
    RelationalPlan Plan,
    RelationalSpan Span){
    public RelationalHeading Heading=>this.Plan.Heading;

    public string QualifiedName=>RelationalCatalog.Qualify(this.Schema,this.Name);
}

/// <summary>束縛の結果。誤りのある定義は <see cref="Declarations"/> に入らない。</summary>
internal sealed record RelationalBindResult(ImmutableArray<RelationalBoundDeclaration>Declarations,ImmutableArray<RelationalDiagnostic>Diagnostics);
