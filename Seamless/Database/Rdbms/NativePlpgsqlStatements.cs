using System.Collections.Immutable;

namespace Seamless.Database.Rdbms;

// PostgreSQL の PL/pgSQL から取り込んだ関数と手続きの、文の流れ。エラーを受ける区間や、行を1つずつ読む繰り返しを、元の順のまま持つ。

/// <summary>1つの関数か手続きの本体。変数は、本体の全部で名前が重ならない。</summary>
internal sealed record NativePlpgsql(ImmutableArray<NativeProcedureColumn> Variables,ImmutableArray<NativeScalarStatement> Statements){
    /// <summary>行を返す関数の、結果の列。</summary>
    public ImmutableArray<NativeProcedureColumn>? Columns{get;init;}
    /// <summary>ほかの製品にも書ける形では読めず、この形だけがあるか。</summary>
    public bool IsOnlyForm{get;init;}
    /// <summary>ほかの製品にも書ける形では読めなかった理由。</summary>
    public string? Reason{get;init;}
}
/// <summary>先頭の行を変数 Row に読み、行があれば Assignments を行う。ちょうど1行でなければならないものは IsStrict。</summary>
internal sealed record NativePlpgsqlRead(string Row,NativeProcedureRows Rows,bool IsStrict,ImmutableArray<NativeScalarStatement> Assignments):NativeScalarStatement{
    internal override IEnumerable<NativeScalarStatement> InnerStatements()=>this.Assignments;
    internal override IEnumerable<NativeExpression> OwnExpressions()=>Expressions(this.Rows);
}
/// <summary>行を読むだけで、値を使わない文。</summary>
internal sealed record NativePlpgsqlPerform(NativeProcedureRows Rows):NativeScalarStatement{
    internal override IEnumerable<NativeExpression> OwnExpressions()=>Expressions(this.Rows);
}
/// <summary>関数の結果へ行を足す。</summary>
internal sealed record NativePlpgsqlReturnRows(NativeProcedureRows Rows):NativeScalarStatement{
    internal override IEnumerable<NativeExpression> OwnExpressions()=>Expressions(this.Rows);
}
/// <summary>すぐ前の文が読み書きした行の数を変数へ入れる。IsAny なら、1行でもあったかを入れる。</summary>
internal sealed record NativePlpgsqlCount(string Target,bool IsAny):NativeScalarStatement;
/// <summary>行を1つずつ変数 Row に読む繰り返し。</summary>
internal sealed record NativePlpgsqlForRows(string Row,NativeProcedureRows Rows,ImmutableArray<NativeScalarStatement> Body):NativeScalarStatement{
    internal override IEnumerable<NativeScalarStatement> InnerStatements()=>this.Body;
    internal override IEnumerable<NativeExpression> OwnExpressions()=>Expressions(this.Rows);
}
/// <summary>整数の繰り返し。</summary>
internal sealed record NativePlpgsqlForRange(string Variable,NativeExpression From,NativeExpression To,NativeExpression Step,bool IsReverse,ImmutableArray<NativeScalarStatement> Body):NativeScalarStatement{
    internal override IEnumerable<NativeScalarStatement> InnerStatements()=>this.Body;
    internal override IEnumerable<NativeExpression> OwnExpressions()=>[this.From,this.To,this.Step];
}
/// <summary>名前の付いた区間と、その終わりへ進む文。</summary>
internal sealed record NativePlpgsqlLabel(string Name,ImmutableArray<NativeScalarStatement> Body):NativeScalarStatement{
    internal override IEnumerable<NativeScalarStatement> InnerStatements()=>this.Body;
}
internal sealed record NativePlpgsqlLeave(string Name):NativeScalarStatement;
/// <summary>関数を終える。行を返す関数と手続きでは、値が無い。</summary>
internal sealed record NativePlpgsqlReturn(NativeExpression? Value):NativeScalarStatement{
    internal override IEnumerable<NativeExpression> OwnExpressions()=>this.Value is{} value?[value]:[];
}
/// <summary>エラーを受ける区間。受ける処理に来たときは、区間の書き込みは取り消されている。</summary>
internal sealed record NativePlpgsqlTry(ImmutableArray<NativeScalarStatement> Body,ImmutableArray<NativePlpgsqlHandler> Handlers):NativeScalarStatement{
    internal override IEnumerable<NativeScalarStatement> InnerStatements()=>this.Body.Concat(this.Handlers.SelectMany(static handler=>handler.Body));
}
internal sealed record NativePlpgsqlHandler(ImmutableArray<string> Conditions,ImmutableArray<NativeScalarStatement> Body);
/// <summary>エラーを出す。Condition が無ければ raise_exception。Message も無ければ、受けたエラーをもう一度出す。</summary>
internal sealed record NativePlpgsqlRaise(string? Condition,NativeExpression? Message):NativeScalarStatement{
    internal override IEnumerable<NativeExpression> OwnExpressions()=>this.Message is{} message?[message]:[];
}
internal sealed record NativePlpgsqlNotice(NativeExpression Message):NativeScalarStatement{
    internal override IEnumerable<NativeExpression> OwnExpressions()=>[this.Message];
}
/// <summary>取引を終え、次の取引を始める。</summary>
internal sealed record NativePlpgsqlEndTransaction(bool IsCommit):NativeScalarStatement;
