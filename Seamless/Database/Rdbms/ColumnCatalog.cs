namespace Seamless.Database.Rdbms;

public sealed record ColumnCatalog(
    int Ordinal,
    string Name,
    DatabaseType Type,
    bool IsIdentity,
    string? DefaultDefinition=null,
    string? ComputedDefinition=null,
    bool IsSynthetic=false){
    public string? DefaultConstraintName{get;init;}
    internal SqlServer.SqlServerConstraintExpression? DefaultExpression{get;init;}
    internal bool UsesPublishedDefaultRule{get;init;}
    internal SqlServer.SqlServerConstraintExpression? ComputedExpression{get;init;}
    public bool IsDefaultSystemNamed{get;init;}
    public decimal IdentitySeed{get;init;}=1;
    public decimal IdentityIncrement{get;init;}=1;
    [global::System.Text.Json.Serialization.JsonInclude]
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    internal bool IsIdentityNotForReplication{get;init;}
    public bool IsComputedPersisted{get;init;}
    public decimal? InitialIdentityValue{get;init;}
    public ulong? InitialRowVersionValue{get;init;}
}
