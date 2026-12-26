using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.SqlServer;

// 計算列の式の型。SQL Server の決まりに従う。書き出す先の製品も、同じ決まりで計算する。
internal static class SqlComputedTypes{
    /// <summary>式の答えの型。決められない式は null。</summary>
    internal static SqlTypeDescriptor? Of(SqlServerConstraintExpression expression,Func<string,SqlTypeDescriptor?> columnType){
        switch(expression.Operation){
            case SqlConstraintOperation.Column:return columnType(expression.Column!);
            case SqlConstraintOperation.Int32:return SqlTypeRules.Int;
            case SqlConstraintOperation.Negate:return Of(expression.Left!,columnType);
            case SqlConstraintOperation.Number when expression.TryExactDecimal(out var number):return NativeExpressionTypes.Constant(number);
            case SqlConstraintOperation.String:
                var length=Math.Max(1,expression.Literal!.Length);
                return expression.Unicode?SqlTypeRules.NVarChar(length,null):SqlTypeRules.VarChar(length,null);
            case SqlConstraintOperation.ConvertNVarChar when expression.Integer is>0 and var size:return SqlTypeRules.NVarChar(size,null);
            case SqlConstraintOperation.ReplaceNull:return Of(expression.Left!,columnType);
            case SqlConstraintOperation.Add or SqlConstraintOperation.Subtract or SqlConstraintOperation.Multiply:
                if(Operands(expression,columnType) is not var (left,right)){return null;}
                if(SqlTypeRules.IsString(left)&&SqlTypeRules.IsString(right)){
                    if(expression.Operation!=SqlConstraintOperation.Add||SqlTypeRules.IsUnicode(left)!=SqlTypeRules.IsUnicode(right)){return null;}
                    var unicode=SqlTypeRules.IsUnicode(left);
                    var total=left.Length is>0&&right.Length is>0?Math.Min(left.Length.Value+right.Length.Value,unicode?4000:8000):-1;
                    return unicode?SqlTypeRules.NVarChar(total,null):SqlTypeRules.VarChar(total,null);
                }
                if(!SqlTypeRules.IsNumeric(left)||!SqlTypeRules.IsNumeric(right)){return null;}
                return SqlTypeRules.Arithmetic(left,right,expression.Operation switch{SqlConstraintOperation.Add=>'+',SqlConstraintOperation.Subtract=>'-',_=>'*'});
            default:return null;
        }
    }

    /// <summary>
    /// この計算1つの答えの、C# の型の名前(byte か short)。SQL の tinyint や smallint どうしの計算は、答えも同じ型で、範囲を超えると止まる。
    /// C# の計算は int になるので、この型へ直さないと、止まらずに違う値を返す。直さなくてよい計算は null。
    /// </summary>
    internal static string? Narrow(SqlServerConstraintExpression expression,Func<string,SqlTypeDescriptor?> columnType)=>
        expression.Operation is SqlConstraintOperation.Add or SqlConstraintOperation.Subtract or SqlConstraintOperation.Multiply
            ?Of(expression,columnType)?.Name switch{"tinyint"=>"byte","smallint"=>"short",_=>null}:null;

    /// <summary>この計算1つで、答えの小数の桁が削られるか。38桁を超える答えと、money どうしの掛け算が当たる。</summary>
    internal static bool Rounds(SqlServerConstraintExpression expression,Func<string,SqlTypeDescriptor?> columnType){
        if(Of(expression,columnType) is not{Name:"decimal" or "money" or "smallmoney"} type){return false;}
        if(expression.Operation==SqlConstraintOperation.ReplaceNull){
            return expression.Right!.TryExactDecimal(out var fallback)&&fallback.Scale>SqlTypeRules.Shape(type).Scale&&fallback!=decimal.Round(fallback,SqlTypeRules.Shape(type).Scale);
        }
        return expression.Operation is SqlConstraintOperation.Add or SqlConstraintOperation.Subtract or SqlConstraintOperation.Multiply
            &&Operands(expression,columnType) is var (left,right)&&Scale(expression.Operation,SqlTypeRules.Shape(left).Scale,SqlTypeRules.Shape(right).Scale)>SqlTypeRules.Shape(type).Scale;
    }

    /// <summary>丸めずに計算した答えが持ちうる、小数の桁の数。</summary>
    internal static int ExactScale(SqlServerConstraintExpression expression,Func<string,SqlTypeDescriptor?> columnType)=>expression.Operation switch{
        SqlConstraintOperation.Add or SqlConstraintOperation.Subtract or SqlConstraintOperation.Multiply
            =>Scale(expression.Operation,ExactScale(expression.Left!,columnType),ExactScale(expression.Right!,columnType)),
        SqlConstraintOperation.ReplaceNull=>Math.Max(ExactScale(expression.Left!,columnType),ExactScale(expression.Right!,columnType)),
        _=>Of(expression,columnType) is{} type&&SqlTypeRules.IsNumeric(type)?SqlTypeRules.Shape(type).Scale:0
    };

    private static int Scale(SqlConstraintOperation operation,int left,int right)=>operation==SqlConstraintOperation.Multiply?left+right:Math.Max(left,right);

    private static (SqlTypeDescriptor Left,SqlTypeDescriptor Right)? Operands(SqlServerConstraintExpression expression,Func<string,SqlTypeDescriptor?> columnType){
        if(Of(expression.Left!,columnType) is not{} left||Of(expression.Right!,columnType) is not{} right){return null;}
        return (Literal(expression.Left!,left,right),Literal(expression.Right!,right,left));

        // 整数の定数は、decimal との計算では、書いた桁数の decimal になる。
        static SqlTypeDescriptor Literal(SqlServerConstraintExpression value,SqlTypeDescriptor own,SqlTypeDescriptor other)=>
            own.Name=="int"&&other.Name=="decimal"&&value.TryExactDecimal(out var number)
                ?SqlTypeRules.Decimal(Math.Abs(number).ToString(CultureInfo.InvariantCulture).Length,0):own;
    }
}
