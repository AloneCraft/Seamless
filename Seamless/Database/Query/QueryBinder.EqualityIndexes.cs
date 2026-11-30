using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Seamless.Database.Query;

internal sealed partial class QueryBinder{
    private BoundSource BindEqualityIndex(BoundSource source,BooleanExpression condition,IReadOnlyList<BindingColumn> outer){
        if(source.FindEqualityIndex is not{} find){return source;}
        while(condition is BooleanParenthesisExpression parenthesis){condition=parenthesis.Expression;}
        if(condition is not BooleanComparisonExpression{ComparisonType:BooleanComparisonType.Equals} comparison){return source;}
        var columnExpression=comparison.FirstExpression;
        var keyExpression=comparison.SecondExpression;
        if(columnExpression is not ColumnReferenceExpression){(columnExpression,keyExpression)=(keyExpression,columnExpression);}
        if(columnExpression is not ColumnReferenceExpression column||keyExpression is not(StringLiteral or VariableReference)){return source;}
        if(!source.Columns.Any(candidate=>MatchesColumn(candidate,column.MultiPartIdentifier.Identifiers))){return source;}
        var boundColumn=this.BindScalar(column,source.Columns,outer,null);
        if(boundColumn.Type.ClrType!=typeof(string)||boundColumn.Origin is not{} origin||find(origin.Ordinal) is not{} index){return source;}
        var key=this.BindScalar(keyExpression,[],outer,null);
        if(key.Type.ClrType!=typeof(string)){return source;}
        var effective=SqlValues.CommonType([boundColumn.Type,key.Type]).Collation??"Latin1_General_BIN2";
        if(!string.Equals(effective,index.Collation,StringComparison.OrdinalIgnoreCase)||!SqlValues.IsSupportedCollation(effective)){return source;}
        return source with{Rows=Read};

        IEnumerable<object?[]> Read(QueryExecution execution,object?[]? outerRow){
            var value=key.Value(new([],outerRow,execution));
            if(value is string text){
                foreach(var row in index.Read(text,execution.Scope.CancellationToken)){
                    execution.Scope.ThrowIfUnavailable();
                    yield return row;
                }
            }
        }
    }
}
