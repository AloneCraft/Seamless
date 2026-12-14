using System.Globalization;
using Seamless.Database.SqlServer.Functions;

namespace Seamless.Database.SqlServer.Types;

/// <summary>SQL Server の money と同じ範囲と小数4桁を持つ金額。</summary>
public readonly record struct Money:IComparable<Money>{
    private readonly long units;

    public Money(decimal value){
        var amount=ConversionFunctions.ToMoney(value,small:false)!.Value;
        this.units=decimal.ToInt64(amount*10000m);
    }

    public int CompareTo(Money other)=>this.units.CompareTo(other.units);
    public static explicit operator Money(decimal value)=>new(value);
    public static implicit operator decimal(Money value)=>value.units/10000m;
    public override string ToString()=>((decimal)this).ToString(CultureInfo.InvariantCulture);
}
