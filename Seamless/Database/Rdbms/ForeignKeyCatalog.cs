namespace Seamless.Database.Rdbms;

public sealed record ForeignKeyCatalog(
    string Name,
    string ReferencedSchema,
    string ReferencedTable,
    IReadOnlyList<(string Column,string ReferencedColumn)> Columns,
    string DeleteAction,
    string UpdateAction){
    public bool IsSystemNamed{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    internal string? ReferencedIndexName{get;init;}
    public bool IsDisabled{get;init;}
    public bool IsNotTrusted{get;init;}
}
