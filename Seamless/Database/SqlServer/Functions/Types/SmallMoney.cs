using System.Globalization;
using Seamless.Database.SqlServer.Functions;

namespace Seamless.Database.SqlServer.Types;

/// <summary>SQL Server の smallmoney と同じ範囲と小数4桁を持つ金額。</summary>
public readonly record struct SmallMoney:IComparable<SmallMoney>{
    private readonly int units;

    public SmallMoney(decimal value){
        var amount=ConversionFunctions.ToMoney(value,small:true)!.Value;
        this.units=decimal.ToInt32(amount*10000m);
    }

    public int CompareTo(SmallMoney other)=>this.units.CompareTo(other.units);
    public static explicit operator SmallMoney(decimal value)=>new(value);
    public static implicit operator decimal(SmallMoney value)=>value.units/10000m;
    public override string ToString()=>((decimal)this).ToString(CultureInfo.InvariantCulture);
}
