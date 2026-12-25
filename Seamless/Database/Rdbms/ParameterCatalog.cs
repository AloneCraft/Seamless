namespace Seamless.Database.Rdbms;

public sealed record ParameterCatalog(
    int Ordinal,
    string Name,
    DatabaseType Type,
    bool IsOutput,
    bool IsTableValued=false){
    /// <summary>表の形の引数が使う、表の型の名前。</summary>
    public SqlTableTypeReference? TableType{get;init;}
}
