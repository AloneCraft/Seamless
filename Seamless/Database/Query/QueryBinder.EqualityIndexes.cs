using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Seamless.Database.Query;

internal sealed partial class QueryBinder{
    private BoundSource BindEqualityIndex(BoundSource source,BooleanExpression condition,IReadOnlyList<BindingColumn> outer){
        if(source.CompositeEqualityIndexes.Count>0&&this.BindCompositeEqualityIndex(source,condition,outer) is{} composite){return composite;}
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

    private BoundSource? BindCompositeEqualityIndex(BoundSource source,BooleanExpression condition,IReadOnlyList<BindingColumn> outer){
        var keys=new Dictionary<int,(BoundScalar Column,BoundScalar Key)>();
        Collect(condition);
        foreach(var index in source.CompositeEqualityIndexes.OrderByDescending(static index=>index.Ordinals.Length)){
            if(!index.Ordinals.All(keys.ContainsKey)){continue;}
            var bindings=index.Ordinals.Select(ordinal=>keys[ordinal]).ToArray();
            if(!bindings.Select((pair,position)=>Compatible(pair.Column.Type,pair.Key.Type,index.Collations[position])).All(static value=>value)){continue;}
            return source with{Rows=Read};

            IEnumerable<object?[]> Read(QueryExecution execution,object?[]? outerRow){
                var frame=new EvalFrame([],outerRow,execution);
                var values=bindings.Select(pair=>pair.Key.Value(frame)).ToArray();
                if(values.Any(static value=>value is null)){yield break;}
                foreach(var row in index.Read(values,execution.Scope.CancellationToken)){
                    execution.Scope.ThrowIfUnavailable();
                    yield return row;
                }
            }
        }
        return null;

        void Collect(BooleanExpression predicate){
            if(predicate is BooleanParenthesisExpression parentheses){Collect(parentheses.Expression);return;}
            if(predicate is BooleanBinaryExpression{BinaryExpressionType:BooleanBinaryExpressionType.And} and){
                Collect(and.FirstExpression);
                Collect(and.SecondExpression);
                return;
            }
            if(predicate is not BooleanComparisonExpression{ComparisonType:BooleanComparisonType.Equals} comparison){return;}
            var columnExpression=comparison.FirstExpression;
            var keyExpression=comparison.SecondExpression;
            if(columnExpression is not ColumnReferenceExpression){(columnExpression,keyExpression)=(keyExpression,columnExpression);}
            if(columnExpression is not ColumnReferenceExpression column||keyExpression is not
                (StringLiteral or IntegerLiteral or NumericLiteral or VariableReference)||
                !source.Columns.Any(candidate=>MatchesColumn(candidate,column.MultiPartIdentifier.Identifiers))){return;}
            var boundColumn=this.BindScalar(column,source.Columns,outer,null);
            if(boundColumn.Origin is{} origin){keys.TryAdd(origin.Ordinal,(boundColumn,this.BindScalar(keyExpression,[],outer,null)));}
        }

        static bool Compatible(SqlType column,SqlType key,string? collation){
            if(collation is not null){
                return column.ClrType==typeof(string)&&key.ClrType==typeof(string)&&SqlValues.IsSupportedCollation(collation)
                    &&string.Equals(SqlValues.CommonType([column,key]).Collation??"Latin1_General_BIN2",collation,StringComparison.OrdinalIgnoreCase);
            }
            if(column.ClrType==key.ClrType){return true;}
            // 整数の暗黙拡張は値を変えない。丸めが必要な型の組み合わせは通常の比較を使う。
            return Integral(column.ClrType)&&Integral(key.ClrType);
        }

        static bool Integral(Type type)=>type==typeof(byte)||type==typeof(short)||type==typeof(int)||type==typeof(long);
    }
}
