using System.Collections.Immutable;

namespace Seamless.Database.Rdbms;

// 手続きの中の文。DB 製品に依らない形で持ち、書き方は VendorSqlGenerator の方言が決める。

/// <summary>元の文が始まる行。ERROR_LINE() の結果に出るときだけ、次の文の前に置く。</summary>
internal sealed record NativeProcedurePosition(int Line):NativeScalarStatement;
internal sealed record NativeProcedureDeclare(string Name,string SqlType):NativeScalarStatement;
internal enum NativeProcedureSetting{SuppressRowCount,StopOnError}
internal sealed record NativeProcedureOption(NativeProcedureSetting Setting,bool On):NativeScalarStatement;
internal sealed record NativeProcedureWhile(NativeExpression Condition,ImmutableArray<NativeScalarStatement> Body):NativeScalarStatement{
    internal override IEnumerable<NativeScalarStatement> InnerStatements()=>this.Body;
    internal override IEnumerable<NativeExpression> OwnExpressions()=>[this.Condition];
}
internal sealed record NativeProcedureLoopExit(bool Continues):NativeScalarStatement;
/// <summary>手続きを終える。値が無ければ、起きたエラーから決まる戻り値を使う。</summary>
internal sealed record NativeProcedureExit(NativeExpression? Value):NativeScalarStatement;
internal sealed record NativeProcedureCatch(ImmutableArray<NativeScalarStatement> Body,ImmutableArray<NativeScalarStatement> Handler):NativeScalarStatement;
internal enum NativeTransactionAction{Begin,Commit,Rollback,Save,RollbackToSavepoint}
internal sealed record NativeProcedureTransaction(NativeTransactionAction Action,string? Savepoint=null):NativeScalarStatement;
/// <summary>エラーを投げる。番号が無ければ、受け止めたエラーをもう一度投げる。</summary>
internal sealed record NativeProcedureThrow(NativeExpression? Number,NativeExpression? Message,NativeExpression? State):NativeScalarStatement;
internal sealed record NativeProcedureRaise(NativeExpression Message,NativeExpression Severity,NativeExpression State,ImmutableArray<NativeExpression> Arguments):NativeScalarStatement;
/// <summary>行の元と、1行ごとに求める値。</summary>
internal sealed record NativeProcedureRows(NativeQuery Source,ImmutableArray<NativeExpression> Items){
    public ImmutableArray<NativeProcedureOrder> Order{get;init;}=[];
    public int? Top{get;init;}
}
internal sealed record NativeProcedureOrder(int Column,bool Descending);
internal sealed record NativeProcedureColumn(string Name,string SqlType);
/// <summary>結果の行を呼び出し元へ返す。Columns より後ろの値は、並べ替えだけに使う。</summary>
internal sealed record NativeProcedureResult(NativeProcedureRows Rows,ImmutableArray<NativeProcedureColumn> Columns):NativeScalarStatement;
/// <summary>行ごとに、値を変数へ入れる。行の元が無い代入は、並んだ値を1つの文で入れる。</summary>
internal sealed record NativeProcedureAssignment(NativeProcedureRows Rows,ImmutableArray<string> Targets):NativeScalarStatement;
internal sealed record NativeProcedureValues(ImmutableArray<NativeExpression> Values);
internal sealed record NativeProcedureInsertRows(string Schema,string Table,ImmutableArray<string> Columns,ImmutableArray<NativeProcedureValues> Values,NativeProcedureRows? Rows):NativeScalarStatement;
internal sealed record NativeProcedureUpdate(string Schema,string Table,ImmutableArray<string> Columns,ImmutableArray<NativeExpression> Values,NativeExpression? Predicate):NativeScalarStatement{
    /// <summary>更新前の行から変数へ入れる値。</summary>
    public ImmutableArray<NativeScalarSet> Reads{get;init;}=[];
    /// <summary>更新した行ごとに、別の表へ足す行。値は更新前の行から求める。</summary>
    public NativeProcedureInsertRows? Output{get;init;}
}
internal sealed record NativeProcedureDelete(string Schema,string Table,NativeExpression? Predicate):NativeScalarStatement;
internal sealed record NativeProcedureArgument(string? Name,NativeExpression Value,bool IsOutput);
internal sealed record NativeProcedureCall(string Schema,string Name,ImmutableArray<NativeProcedureArgument> Arguments,string? Status):NativeScalarStatement;
