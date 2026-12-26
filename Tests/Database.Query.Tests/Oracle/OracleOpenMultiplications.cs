using System.Text.RegularExpressions;
using Seamless.Database.Rdbms;

namespace Database.Verification.Tests;

/// <summary>桁の決まりの無い数(decimal(38,19))を丸めずに掛ける C# は、Oracle へそのまま書く。</summary>
public sealed class OracleOpenMultiplications{
    [Theory]
    [InlineData("{0}","(\"A\"*\"B\")")]
    [InlineData("{0}*2m","((\"A\"*\"B\")*2)")]
    [InlineData("{0}+x1.A","((\"A\"*\"B\")+\"A\")")]
    [InlineData("-({0})","(-(\"A\"*\"B\"))")]
    [InlineData(OpenMultiplications.functions+"Multiply(x1.A,x1.B)","(\"A\"*\"B\")")]
    [InlineData(OpenMultiplications.functions+"Multiply("+OpenMultiplications.functions+"Multiply(x1.A,x1.B),x1.B)","((\"A\"*\"B\")*\"B\")")]
    public void OracleKeepsTheDigits(string code,string expected){
        var written=OpenMultiplications.Write(code).Single(static result=>result.Vendor==SqlVendor.Oracle);
        Assert.Empty(written.Errors);
        var sql=Regex.Replace(Assert.Single(written.Written),@"""\w+""\.(?="")","");
        Assert.Contains(expected,sql,StringComparison.Ordinal);
        Assert.DoesNotContain("38,19",sql,StringComparison.Ordinal);
    }
}
