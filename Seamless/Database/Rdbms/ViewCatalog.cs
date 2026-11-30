namespace Seamless.Database.Rdbms;

public sealed record ViewCatalog(
    string Name,
    IReadOnlyList<ColumnCatalog> Columns,
    UniqueKeyCatalog? UniqueKey,
    string? Definition=null,
    IReadOnlyList<string>? Dependencies=null){
    public string? OwnerName{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    internal bool CreatedBySchemaPublisher{get;init;}
}
