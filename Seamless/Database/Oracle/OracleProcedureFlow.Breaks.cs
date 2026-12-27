using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.Oracle;

// 取引を確定できなくする種類のエラー。
// SQL Server は、文字からほかの型への変換(235、241、245、8114、8169)、求められない計算(3623)、再帰の回数切れ(530)、TOP の件数(1014、1031)、MERGE で同じ行を2回直すこと(8672)で失敗すると、取引を取り消ししかできなくする。
// キーの重なり、検査、0で割る計算、あふれ、長すぎる文字では、受け止めた後も続けて書ける。
internal sealed partial class OracleProcedureFlow{
    private bool Breaks(NativeScalarStatement statement)=>statement switch{
        NativeProcedureInsertRows insert=>insert.Values.Any(row=>this.Breaks(insert.Schema,insert.Table,insert.Columns,row.Values))
            ||insert.Rows is{} rows&&(this.Breaks(rows)||this.Breaks(insert.Schema,insert.Table,insert.Columns,rows.Items)),
        NativeProcedureUpdate update=>this.Breaks(update.Schema,update.Table,update.Columns,update.Values)||update.Predicate is{} predicate&&this.Breaks(predicate),
        NativeProcedureDelete delete=>delete.Predicate is{} predicate&&this.Breaks(predicate),
        // 直す決まりがあれば、相手の行しだいで 8672 が起きうる。
        NativeProcedureMerge merge when merge.Rules.Any(static rule=>rule is{Row:true,Item:true,Action:"Update"})=>true,
        // 相手の列の型は、書いた文だけが知っている。
        NativeProcedureMerge merge when this.Merges.GetValueOrDefault(merge) is{} read=>this.Breaks(read.Source)||this.Breaks(read.On)
            ||read.Rules.Any(rule=>rule.Test is{} test&&this.Breaks(test)||this.Breaks(read.Schema,read.Table,rule.Columns,rule.Values)),
        NativeProcedureTruncate{Schema:""}=>false,
        _=>true
    };
    // 値を列へ入れる。
    private bool Breaks(string schema,string table,IReadOnlyList<string> columns,IReadOnlyList<NativeExpression> values)=>
        columns.Zip(values).Any(pair=>this.Breaks(pair.Second)||source.Column(schema,table,pair.First) is not{} type||this.Breaks(pair.Second,type));
    // 値を、その型の変数か列へ入れる。
    private bool Breaks(NativeExpression value,SqlTypeDescriptor to)=>types.Find(value) is not{} from||Parses(from,to);
    private static bool Parses(SqlTypeDescriptor from,SqlTypeDescriptor to)=>SqlTypeRules.IsString(from)&&!SqlTypeRules.IsNull(from)&&!SqlTypeRules.IsString(to);
    private bool Breaks(NativeProcedureRows rows)=>rows.Items.Any(this.Breaks)||this.Breaks(rows.Source);
    private bool Breaks(NativeQuery query){
        if(query is not{RecursiveCte:null,SystemTimeAsOf:null}||query.Stages.Any(static stage=>stage is NativeLimit{Count:not NativeConstantExpression})){return true;}
        var found=false;
        _=NativeExpressionMap.Map(query,(value,_)=>{
            found|=this.IsBreaking(value);
            return null;
        });
        return found;
    }
    private bool Breaks(NativeExpression expression){
        var found=false;
        _=NativeExpressionMap.Map(expression,(value,_)=>{
            found|=this.IsBreaking(value);
            return null;
        });
        return found;
    }
    // その式そのものが起こすか。中の式は、別に調べる。分からない式は、起こすと見なす。
    private bool IsBreaking(NativeExpression expression){
        switch(expression){
            case NativeConstantExpression or NativeParameterExpression or NativeColumnExpression or NativeLocalExpression or NativeWindowFunction or NativeUnaryExpression{Operator:"!"}:return false;
            case NativeScalarQuery scalar:return this.Breaks(scalar.Query);
            case NativeUnaryExpression unary:return this.HasText(unary.Operand);
            case NativeBinaryExpression{Operator:"&&" or "||"}:return false;
            case NativeBinaryExpression binary:return this.Mixes(binary.Left,binary.Right);
            case NativeSqlConversion conversion:return types.Find(conversion) is not{} to||this.Breaks(conversion.Operand,to);
            case NativeGroupedAggregate{Function:"MIN" or "MAX" or "COUNT" or "COUNT_BIG"}:return false;
            case NativeGroupedAggregate{Operand:{} operand}:return this.HasText(operand);
            case NativeSqlOperator operation:return this.IsBreaking(operation,operation.Operands);
            default:return true;
        }
    }
    private bool IsBreaking(NativeSqlOperator expression,IReadOnlyList<NativeExpression> operands){
        switch(expression.Operator){
            case "GlobalVariable" or "ErrorNumber" or "ErrorState" or "ErrorMessage" or "Keyword" or "IsNull" or "Exists" or "BooleanValue" or "DecimalLiteral" or "Grouping" or "Collate" or "GroupCollation" or "Like" or "AnsiLike" or "ConcatStrings" or "Len" or "DataLength" or "LTrim" or "RTrim"
                or NativeProcedureLocal.Reads:return false;
            case "Concat" or "Replace":return operands.Any(operand=>!this.HasText(operand));
            case "Add" or "Subtract" or "Multiply" or NativeSqlOperator.OpenMultiply or "Divide" or "Modulo" or "Round" or "Year" or "Month" or "Day" or "DatePartYear" or "DatePartMonth" or "DatePartDay" or "DatePartIsoWeek"
                or "DateDiffYear" or "DateAddMillisecond" or "DateAddMonth":return operands.Any(this.HasText);
            case "Left" or "Right" or "Substring" or "Replicate":return operands.Skip(1).Any(this.HasText);
            // 選んだ値は、全体の型へ直す。
            case "Case" or "IntegerSwitch" or "Coalesce" or "IsNullValue" or "NonNullLiteral":
                return types.Find(expression) is not{} type||!SqlTypeRules.IsString(type)&&operands.Skip(expression.Operator=="Case"?1:0).Any(this.HasText);
            case "Function" when operands is [NativeConstantExpression{Value:string name},..]:
                var values=operands.Skip(1).Where(static operand=>operand is not NativeSqlOperator{Operator:"Keyword"});
                return name switch{
                    "SCOPE_IDENTITY" or "LEN" or "DATALENGTH" or "LTRIM" or "RTRIM" or "TRIM" or "UPPER" or "LOWER" or "CONCAT" or "GETDATE" or "GETUTCDATE" or "SYSDATETIME" or "SYSUTCDATETIME"=>false,
                    "REPLACE"=>values.Any(operand=>!this.HasText(operand)),
                    "LEFT" or "RIGHT" or "SUBSTRING" or "REPLICATE"=>values.Skip(1).Any(this.HasText),
                    "CHARINDEX"=>values.Skip(2).Any(this.HasText),
                    "ABS" or "FLOOR" or "CEILING" or "SIGN" or "ROUND" or "YEAR" or "MONTH" or "DAY" or "DATEPART" or "DATEDIFF" or "DATEDIFF_BIG" or "DATEADD" or "EOMONTH"=>values.Any(this.HasText),
                    _=>true
                };
            default:return true;
        }
    }
    // 型の分からない値も、文字と見なす。
    private bool HasText(NativeExpression expression)=>types.Find(expression) is not{} type||SqlTypeRules.IsString(type)&&!SqlTypeRules.IsNull(type);
    private bool Mixes(NativeExpression left,NativeExpression right)=>types.Find(left) is not{} first||types.Find(right) is not{} second
        ||!SqlTypeRules.IsNull(first)&&!SqlTypeRules.IsNull(second)&&SqlTypeRules.IsString(first)!=SqlTypeRules.IsString(second);
}
