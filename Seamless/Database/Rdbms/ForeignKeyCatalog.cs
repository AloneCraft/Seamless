namespace Seamless.Database.Rdbms;

public sealed record ForeignKeyCatalog(
    string Name,
    string ReferencedSchema,
    string ReferencedTable,
    IReadOnlyList<(string Column,string ReferencedColumn)> Columns,
    string DeleteAction,
    string UpdateAction){
    public bool IsSystemNamed{get;init;}
    public bool IsDisabled{get;init;}
    public bool IsNotTrusted{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal string? ReferencedIndexName{get;init;}
}
