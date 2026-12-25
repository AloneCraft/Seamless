using System.Globalization;
using System.Numerics;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.Transfer;

/// <summary>
/// 計算列の途中の答えが、C# の decimal に収まるかを行ごとに調べる。
/// SQL の小数は38桁まで持てるが、C# の decimal は28桁ほどで丸まる。収まらない行は、書き出した先の答えと変わる。
/// </summary>
internal sealed class ComputedDecimalCheck{
    internal const string Reason="計算列の答えが C# の decimal の桁に収まらない行があります。書き出した先の答えと同じになりません。";
    private const int safeDigits=28;
    private readonly (string Name,SqlServerConstraintExpression Value)[] columns;
    private readonly Dictionary<string,SqlTypeDescriptor?> types;
    /// <summary>調べるために読む列。</summary>
    internal string[] Inputs{get;}

    internal ComputedDecimalCheck(TableCatalog table,string collation){
        this.types=table.Columns.ToDictionary(static column=>column.Name,column=>NativeTypeSource.Describe(column.Type,collation),StringComparer.Ordinal);
        this.columns=[..from column in table.Columns where column.ComputedDefinition is not null&&column.ComputedExpression is{} value&&this.IsLong(value) select (column.Name,column.ComputedExpression!)];
        this.Inputs=[..this.columns.SelectMany(static column=>Columns(column.Value)).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>C# の decimal に収まらない答えを持つ、計算列の名前。</summary>
    internal IEnumerable<string> Problems(ExportRowReader row)=>this.columns.Where(column=>!this.Fits(column.Value,row)).Select(static column=>column.Name);

    private SqlTypeDescriptor? Type(SqlServerConstraintExpression value)=>SqlComputedTypes.Of(value,name=>this.types.GetValueOrDefault(name));
    // 丸める前の答えが、decimal に収まる桁を超えうる計算を含むか。
    private bool IsLong(SqlServerConstraintExpression value){
        if(value.Operation is not(SqlConstraintOperation.Add or SqlConstraintOperation.Subtract or SqlConstraintOperation.Multiply)){
            return value.Operation is SqlConstraintOperation.ReplaceNull or SqlConstraintOperation.Negate&&(this.IsLong(value.Left!)||value.Right is{} other&&this.IsLong(other));
        }
        if(this.Type(value)?.Name is not("decimal" or "money" or "smallmoney")||this.Type(value.Left!) is not{} left||this.Type(value.Right!) is not{} right){return false;}
        var ((p1,s1),(p2,s2))=(SqlTypeRules.Shape(left),SqlTypeRules.Shape(right));
        return (value.Operation==SqlConstraintOperation.Multiply?p1+p2:Math.Max(p1-s1,p2-s2)+Math.Max(s1,s2)+1)>safeDigits||this.IsLong(value.Left!)||this.IsLong(value.Right!);
    }
    private static IEnumerable<string> Columns(SqlServerConstraintExpression value)=>value.Operation==SqlConstraintOperation.Column?[value.Column!]
        :new[]{value.Left,value.Right}.OfType<SqlServerConstraintExpression>().SelectMany(Columns);

    private bool Fits(SqlServerConstraintExpression rule,ExportRowReader row){
        var fits=true;
        Calculate(rule);
        return fits;

        // 値は Number÷10^Scale。後ろの0は落とす。
        (BigInteger Number,int Scale)? Calculate(SqlServerConstraintExpression value){
            if(value.TryExactDecimal(out var constant)){return Parts(constant);}
            switch(value.Operation){
                case SqlConstraintOperation.Column:return row[value.Column!] is DBNull?null:Parts(Convert.ToDecimal(row[value.Column!],CultureInfo.InvariantCulture));
                case SqlConstraintOperation.ReplaceNull:return Calculate(value.Left!)??Calculate(value.Right!);
                case SqlConstraintOperation.Negate:return Calculate(value.Left!) is{} operand?(-operand.Number,operand.Scale):null;
            }
            if(Calculate(value.Left!) is not{} left||Calculate(value.Right!) is not{} right){return null;}
            var digits=value.Operation==SqlConstraintOperation.Multiply?left.Scale+right.Scale:Math.Max(left.Scale,right.Scale);
            var (a,b)=(left.Number*BigInteger.Pow(10,digits-left.Scale),right.Number*BigInteger.Pow(10,digits-right.Scale));
            var answer=Trimmed(value.Operation switch{SqlConstraintOperation.Multiply=>left.Number*right.Number,SqlConstraintOperation.Add=>a+b,_=>a-b},digits);
            fits&=answer.Scale<=safeDigits&&BigInteger.Abs(answer.Number)<=new BigInteger(decimal.MaxValue);
            // 次の計算は、SQL Server の決まりの桁に丸めた答えを使う。
            var scale=SqlTypeRules.Shape(this.Type(value)!).Scale;
            if(answer.Scale<=scale){return answer;}
            var unit=BigInteger.Pow(10,answer.Scale-scale);
            return Trimmed((answer.Number+answer.Number.Sign*unit/2)/unit,scale);
        }
    }
    private static (BigInteger Number,int Scale) Parts(decimal value){
        var bits=decimal.GetBits(value);
        var number=((BigInteger)(uint)bits[2]<<64)|((BigInteger)(uint)bits[1]<<32)|(uint)bits[0];
        return Trimmed(value<0?-number:number,value.Scale);
    }
    private static (BigInteger Number,int Scale) Trimmed(BigInteger number,int scale){
        for(;scale>0&&number%10==0;scale--){number/=10;}
        return(number,scale);
    }
}
