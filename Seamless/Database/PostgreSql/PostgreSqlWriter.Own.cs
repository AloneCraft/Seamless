using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.PostgreSql;

/// <summary><see cref="PostgreSqlFunctions"/> の関数を、元の PostgreSQL の式へ戻す部分。文字の数は、PostgreSQL の数え方のままにする。</summary>
internal sealed partial class PostgreSqlWriter{
    private protected override bool WritesPostgreSql=>true;
    private string Own(NativeSqlOperator expression,string? qualifier){
        var name=expression.Operator[NativeSqlOperator.PostgreSql.Length..];
        var operands=expression.Operands;
        var first=operands[0];
        switch(name){
            // LIMIT NULL は、行の数を決めない指定になる。NULL は書き出す側で断られるので、一番大きい数にする。
            case "LimitCount":return "COALESCE(("+Any(0)+")::bigint,9223372036854775807)";
            case "Add" or "Subtract" or "Multiply":return "("+Number(0)+(name=="Add"?"+":name=="Subtract"?"-":"*")+Number(1)+")";
            case "Divide" when operands.Length==2:return "("+Number(0)+"/"+Number(1)+")";
            // 答えの桁は、左と右の表示の桁で決まる。
            case "Divide":return "("+Shown(0,Integer(2))+"/"+Shown(1,Integer(3))+")";
            case "Negate":return "(- "+Number(0)+")";
            case "Round":return FormattableString.Invariant($"round({Number(0)},{Integer(1)})");
            case "Truncate":return operands.Length==1?"trunc("+Number(0)+")":FormattableString.Invariant($"trunc({Number(0)},{Integer(1)})");
            case "ToNumeric":return FormattableString.Invariant($"{Number(0)}::numeric({Integer(1)},{Integer(2)})");
            case "ToText" when operands.Length==2:return Shown(0,Integer(1))+"::text";
            case "ToText":return this.Expression(first,qualifier)+"::text";
            case "Sign":return "sign("+Number(0)+")";
            case "RoundEven":return "round("+Number(0)+")";
            case "SquareRoot":return "sqrt("+Number(0)+")";
            case "ToDouble":return Number(0)+"::double precision";
            case "ToSingle":return Number(0)+"::real";
            case "ToInteger":return Number(0)+"::"+Type(this.types.Get(expression));
            case "Modulo":return "("+Number(0)+"%"+Number(1)+")";
            case "Greatest" or "Least":return name.ToUpperInvariant()+"("+Any(0)+","+Any(1)+")";
            case "Length":return "length("+Text(0)+")";
            case "OctetLength":return "octet_length("+Text(0)+")";
            case "Substring":return "substring("+Text(0)+","+Any(1)+(operands.Length==3?","+Any(2):"")+")";
            case "Left" or "Right":return name.ToLowerInvariant()+"("+Text(0)+","+Any(1)+")";
            case "Trim":return "btrim("+Text(0)+","+Text(1)+")";
            case "TrimStart":return "ltrim("+Text(0)+","+Text(1)+")";
            case "TrimEnd":return "rtrim("+Text(0)+","+Text(1)+")";
            case "Replace":return "replace("+Text(0)+","+Text(1)+","+Text(2)+")";
            case "Position":return "strpos("+Text(0)+","+Text(1)+")";
            case "PadLeft" or "PadRight":return (name=="PadLeft"?"lpad(":"rpad(")+Text(0)+","+Any(1)+","+Text(2)+")";
            case "Repeat":return "repeat("+Text(0)+","+Any(1)+")";
            case "Reverse":return "reverse("+Text(0)+")";
            case "SplitPart":return "split_part("+Text(0)+","+Text(1)+","+Any(2)+")";
            case "StartsWith":return "starts_with("+Text(0)+","+Text(1)+")";
            case "Concat":return "concat("+Texts(0)+")";
            case "ConcatWithSeparator":return "concat_ws("+Texts(0)+")";
            // まだ行を入れていない変数なら、読むときに止める。
            case "Read":return "(CASE WHEN "+this.Expression(first,qualifier)+" THEN "+Any(2)+" WHEN "+Support+"unassigned("+this.Expression(operands[1],qualifier)+") THEN "+Any(2)+" END)";
            case "Fit":return FormattableString.Invariant($"{Support}to_characters({Text(0)},{Integer(1)})");
            case "CompareCodePoints":{
                var (left,right)=(this.CodePoints(first,qualifier),this.CodePoints(operands[1],qualifier));
                return "(CASE WHEN "+left+" < "+right+" THEN -1 WHEN "+left+" > "+right+" THEN 1 WHEN "+left+" = "+right+" THEN 0 END)";
            }
            case "AddDays":return "("+Date(0)+"+"+Any(1)+")";
            case "DaysBetween":return "("+Date(0)+"-"+Date(1)+")";
            case "DatePart":return "extract("+Field(1)+" FROM "+Any(0)+")::integer";
            case "Seconds":return "extract(second FROM "+Any(0)+")";
            // date のままだと、時差の付いた日時として計算される。
            case "DateTruncate":return "date_trunc('"+Field(1)+"',"+Any(0)+(this.types.Get(first).Name=="date"?"::timestamp":"")+")";
            default:throw new NotSupportedException("この関数は、まだ PostgreSQL の形で書けません。 "+name);
        }

        string Any(int index)=>this.types.Get(operands[index]) is var type&&SqlTypeRules.IsNull(type)?"NULL":this.Expression(operands[index],qualifier);
        int Integer(int index)=>operands[index] is NativeConstantExpression{Value:int value}?value:throw new NotSupportedException("桁や長さが定数ではありません。 "+name);
        string Field(int index)=>operands[index] is NativeConstantExpression{Value:string field}&&field.All(char.IsAsciiLetterLower)?field:throw new NotSupportedException("日付の単位が定数ではありません。 "+name);
        // 数。小数の計算に使う整数の定数は、整数の割り算などにならないように、小数にする。
        string Number(int index){
            var type=this.types.Get(operands[index]);
            if(SqlTypeRules.IsNull(type)){return "NULL::numeric";}
            var text=this.Expression(operands[index],qualifier);
            return !SqlTypeRules.IsNumeric(type)?throw new NotSupportedException("数ではない値の計算は書けません。 "+type)
                :SqlTypeRules.IsInteger(type)&&name!="Modulo"&&!text.EndsWith("::numeric",StringComparison.Ordinal)?text+"::numeric":text;
        }
        // 小数の桁を scale にそろえた数。桁がもう決まっている値は、そのまま書く。
        string Shown(int index,int scale){
            var operand=operands[index];
            var type=this.types.Get(operand);
            var known=SqlTypeRules.IsInteger(type)?scale==0
                :type is{Name:"decimal"}&&type!=NativeTypeSource.OpenDecimal&&type.Scale==scale&&(operand is NativeSqlConversion or NativeConstantExpression||operand is NativeColumnExpression&&type.Precision<=28);
            return known?Number(index):FormattableString.Invariant($"round({Number(index)},{scale})");
        }
        string Text(int index)=>SqlTypeRules.IsNull(this.types.Get(operands[index]))?"NULL::text":this.Text(operands[index],this.Expression(operands[index],qualifier));
        string Texts(int start)=>string.Join(",",Enumerable.Range(start,operands.Length-start).Select(Text));
        string Date(int index)=>Any(index)+(this.types.Get(operands[index]).Name=="date"?"":"::date");
    }
    private string CodePoints(NativeExpression expression,string? qualifier)=>
        (SqlTypeRules.IsNull(this.types.Get(expression))?"NULL::text":this.Text(expression,this.Expression(expression,qualifier)))+" COLLATE \"C\"";
}
