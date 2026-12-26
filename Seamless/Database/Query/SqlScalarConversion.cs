namespace Seamless.Database.Query;

/// <summary>SQL の代入変換。数値の scale は丸め、文字列・binary の代入切詰めは拒否する。</summary>
public static class SqlScalarConversion{
    public static bool MatchesPattern(string value,string pattern,string? collation=null)=>SqlValues.Like(value,pattern,null,false,collation)==true;
    public static object? Assign(object? value,SqlType type)=>Convert(value,type,cut:false);
    /// <summary>SQL の変数や引数へ入れる変換。長すぎる文字と2進は、SQL Server と同じく黙って切る。</summary>
    internal static object? AssignVariable(object? value,SqlType type)=>Convert(value,type,cut:true);
    /// <summary>手続きの引数へ入れる変換。入らない値は、代入と違い、SQL Server と同じく 8114 になる。</summary>
    internal static object? AssignArgument(object? value,SqlType type,string parameter){
        try{return Assign(value,type);}
        catch(SqlQueryException error) when(error.Number is 220 or 232 or 241 or 242 or 245 or 8115){throw ArgumentError(type,parameter);}
    }
    internal static SqlQueryException ArgumentError(SqlType type,string parameter)=>
        new($"Error converting a value to data type {type.Name} for parameter '{parameter}'.",8114,0){ProcedureState=1,ProcedureSeverity=16};
    /// <summary>手続きの OUTPUT の値を、呼んだ側の変数へ入れる変換。長い文字は切り、入らない値は 8114 になる。</summary>
    internal static object? AssignOutput(object? value,SqlType source,SqlType type,string? procedure=null){
        try{return SqlValues.ConvertTo(value,source,type,explicitConversion:true);}
        catch(Exception error) when(error is OverflowException or FormatException or InvalidCastException or SqlServer.Functions.SqlFunctionException or SqlQueryException){
            throw new SqlQueryException($"Error converting data type {source.Name} to {type.Name}.",8114,0){ProcedureState=2,ProcedureSeverity=16,ProcedureName=procedure};
        }
    }
    /// <summary>DateTime.AddDays などが、表せる日付の範囲を超えたときの例外か。</summary>
    internal static bool IsDateOverflow(ArgumentOutOfRangeException error)=>error.TargetSite?.DeclaringType is{} owner&&(owner==typeof(DateTime)||owner==typeof(DateOnly));
    private static object? Convert(object? value,SqlType type,bool cut){
        ArgumentNullException.ThrowIfNull(type);
        try{return SqlValues.ConvertTo(value,type,cut||type.ClrType!=typeof(string)&&type.ClrType!=typeof(byte[]));}
        catch(OverflowException error){throw new SqlQueryException("Arithmetic overflow: "+error.Message,8115);}
        catch(FormatException error){throw new SqlQueryException("Conversion failed: "+error.Message,245);}
    }
}
