namespace Seamless.Database.Query;

/// <summary>SQL の代入変換。数値の scale は丸め、文字列・binary の代入切詰めは拒否する。</summary>
public static class SqlScalarConversion{
    public static bool MatchesPattern(string value,string pattern,string? collation=null)=>SqlValues.Like(value,pattern,null,false,collation)==true;
    public static object? Assign(object? value,SqlType type)=>Convert(value,type,cut:false);
    /// <summary>SQL の変数や引数へ入れる変換。長すぎる文字と2進は、SQL Server と同じく黙って切る。</summary>
    internal static object? AssignVariable(object? value,SqlType type)=>Convert(value,type,cut:true);
    /// <summary>DateTime.AddDays などが、表せる日付の範囲を超えたときの例外か。</summary>
    internal static bool IsDateOverflow(ArgumentOutOfRangeException error)=>error.TargetSite?.DeclaringType is{} owner&&(owner==typeof(DateTime)||owner==typeof(DateOnly));
    private static object? Convert(object? value,SqlType type,bool cut){
        ArgumentNullException.ThrowIfNull(type);
        try{return SqlValues.ConvertTo(value,type,cut||type.ClrType!=typeof(string)&&type.ClrType!=typeof(byte[]));}
        catch(OverflowException error){throw new SqlQueryException("Arithmetic overflow: "+error.Message,8115);}
        catch(FormatException error){throw new SqlQueryException("Conversion failed: "+error.Message,245);}
    }
}
