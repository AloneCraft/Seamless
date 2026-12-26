using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Seamless.Database.SqlServer.Functions;

namespace Seamless.Database.SqlServer.Types;

/// <summary>固定精度の小数値の総桁数と小数桁数を宣言する。</summary>
public interface IFixedDecimalFormat{
    static abstract byte Precision{get;}
    static abstract byte Scale{get;}
}

/// <summary>CLR の decimal に収まる精度と小数桁数が決まった数値。</summary>
public readonly record struct FixedDecimal<TFormat>:IComparable<FixedDecimal<TFormat>>,IFixedDecimal
    where TFormat:struct,IFixedDecimalFormat{
    private readonly decimal value;

    static FixedDecimal(){
        if(TFormat.Precision is <1 or >28||TFormat.Scale>TFormat.Precision){
            throw new InvalidOperationException("FixedDecimal requires precision from 1 through 28 and scale no greater than precision.");
        }
    }

    public FixedDecimal(decimal value){this.value=SqlArithmetic.Fit(value,Precision,Scale)!.Value;}
    public static byte Precision=>TFormat.Precision;
    public static byte Scale=>TFormat.Scale;
    decimal IFixedDecimal.Value=>this.value;
    public int CompareTo(FixedDecimal<TFormat> other)=>this.value.CompareTo(other.value);
    public static explicit operator FixedDecimal<TFormat>(decimal value)=>new(value);
    public static implicit operator decimal(FixedDecimal<TFormat> value)=>value.value;
    /// <summary>宣言した小数桁数で書く。保存するときに末尾の0が除かれても、1.00 は 1.00 のまま見える。</summary>
    public override string ToString()=>this.value.ToString("F"+Scale.ToString(CultureInfo.InvariantCulture),CultureInfo.InvariantCulture);
}

internal interface IFixedDecimal{
    decimal Value{get;}
}

internal static class FixedDecimal{
    internal static bool IsType(Type type)=>type.IsGenericType&&type.GetGenericTypeDefinition()==typeof(FixedDecimal<>);
    internal static bool IsType(ITypeSymbol? type)=>type is INamedTypeSymbol{Name:"FixedDecimal",Arity:1} named
        &&named.ContainingNamespace.ToDisplayString()==typeof(FixedDecimal).Namespace;

    internal static (byte Precision,byte Scale)? ReadFormat(Type type){
        if(!IsType(type)){return null;}
        return ((byte)type.GetProperty("Precision")!.GetValue(null)!, (byte)type.GetProperty("Scale")!.GetValue(null)!);
    }

    internal static (byte Precision,byte Scale)? ReadFormat(ITypeSymbol type,Microsoft.CodeAnalysis.Compilation compilation){
        if(!IsType(type)||((INamedTypeSymbol)type).TypeArguments[0] is not INamedTypeSymbol format){return null;}
        var precision=ReadConstant("Precision");
        var scale=ReadConstant("Scale");
        return precision is >=1 and <=28 and var digits&&scale is >=0 and var fraction&&fraction<=digits?((byte)digits,(byte)fraction):null;

        int? ReadConstant(string name){
            if(format.GetMembers(name).OfType<IPropertySymbol>().SingleOrDefault()?.DeclaringSyntaxReferences.SingleOrDefault()?.GetSyntax()
                is not PropertyDeclarationSyntax property){return null;}
            var getter=property.AccessorList?.Accessors.FirstOrDefault(accessor=>accessor.Keyword.ValueText=="get");
            var expression=property.ExpressionBody?.Expression??getter?.ExpressionBody?.Expression
                ??(getter?.Body?.Statements is [ReturnStatementSyntax statement]?statement.Expression:null);
            if(expression is null){return null;}
            return compilation.GetSemanticModel(expression.SyntaxTree).GetConstantValue(expression).Value switch{
                byte value=>value,
                int value when value is >=0 and <=28=>value,
                _=>null
            };
        }
    }

    internal static object FromValue(Type type,object value)=>
        Activator.CreateInstance(type,[Convert.ToDecimal(value,CultureInfo.InvariantCulture)])!;

}
