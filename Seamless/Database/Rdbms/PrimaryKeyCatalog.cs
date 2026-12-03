namespace Seamless.Database.Rdbms;

public sealed record PrimaryKeyCatalog(string Name,IReadOnlyList<KeyColumnCatalog> Columns,byte? IndexType=null){
    public bool IsSystemNamed{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal SqlRowstoreCompression? Compression{get;init;}
}

internal enum SqlRowstoreCompression:byte{Row=1,Page=2}
