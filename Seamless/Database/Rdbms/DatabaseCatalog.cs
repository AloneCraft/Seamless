namespace Seamless.Database.Rdbms;

public sealed record DatabaseCatalog(string Name,IReadOnlyList<SchemaCatalog> Schemas,string? DefaultCollation=null){
    [global::System.Text.Json.Serialization.JsonInclude]
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal ImportedSqlOrigin? SqlOrigin{get;init;}

    /// <summary>XML の列の形の決まり(SQL Server の XML スキーマコレクション)。型付きの xml の列が名前で指す。</summary>
    public IReadOnlyList<XmlSchemaCollectionCatalog> XmlSchemaCollections{get;init;}=[];
}

internal sealed record ImportedSqlOrigin(string Database,Query.SqlDialect Dialect);
