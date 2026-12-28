using System.Globalization;
using Seamless.Database.SqlServer.Types;
namespace Database.SqlServer.Functions.Tests;
/// <summary>桁数を決めた小数。</summary>
public sealed class FixedDecimal{
    [Fact,Trait("Category","Unit")]public void ToStringWritesDeclaredScale(){
        {
            // 中の値の桁数によらず、宣言した桁数で書く
            Assert.Equal("1.00",new FixedDecimal<P10S2>(1m).ToString());
            Assert.Equal("1.00",new FixedDecimal<P10S2>(1.00m).ToString());
            Assert.Equal("-12.50",new FixedDecimal<P10S2>(-12.5m).ToString());
            Assert.Equal("0.00",default(FixedDecimal<P10S2>).ToString());
            Assert.Equal("0.00",new FixedDecimal<P10S2>(new decimal(0,0,0,true,2)).ToString());
            Assert.Equal("7",new FixedDecimal<P28S0>(7m).ToString());
        }
        {
            // 一番多い桁数でも、1桁も失わない
            Assert.Equal("9999999999999999999999999999",new FixedDecimal<P28S0>(9999999999999999999999999999m).ToString());
            Assert.Equal("0.1234567890123456789012345678",new FixedDecimal<P28S28>(0.1234567890123456789012345678m).ToString());
            Assert.Equal("0.1000000000000000000000000000",new FixedDecimal<P28S28>(0.1m).ToString());
        }
        {
            // 地域の設定によらない
            var culture=CultureInfo.CurrentCulture;
            try{
                CultureInfo.CurrentCulture=new CultureInfo("de-DE");
                Assert.Equal("1234.50",new FixedDecimal<P10S2>(1234.5m).ToString());
            }finally{
                CultureInfo.CurrentCulture=culture;
            }
        }
    }
    private readonly struct P10S2:IFixedDecimalFormat{
        public static byte Precision=>10;
        public static byte Scale=>2;
    }
    private readonly struct P28S0:IFixedDecimalFormat{
        public static byte Precision=>28;
        public static byte Scale=>0;
    }
    private readonly struct P28S28:IFixedDecimalFormat{
        public static byte Precision=>28;
        public static byte Scale=>28;
    }
}
