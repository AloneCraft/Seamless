namespace Seamless.Database.Rdbms;

public sealed record TableCatalog {
    public TableCatalog(
        string name,
        IReadOnlyList<ColumnCatalog> columns,
        PrimaryKeyCatalog? primaryKey,
        IReadOnlyList<UniqueKeyCatalog>? uniqueKeys=null,
        IReadOnlyList<ForeignKeyCatalog>? foreignKeys=null,
        IReadOnlyList<CheckConstraintCatalog>? checkConstraints=null,
        IReadOnlyList<TriggerCatalog>? triggers=null) {
        this.Name=name;
        this.Columns=columns;
        this.PrimaryKey=primaryKey;
        this.UniqueKeys=uniqueKeys??[];
        this.ForeignKeys=foreignKeys??[];
        this.CheckConstraints=checkConstraints??[];
        this.Triggers=triggers??[];
    }

    public string Name { get; }
    public DateTime? CreateDate { get; init; }
    public IReadOnlyList<ColumnCatalog> Columns { get; internal init; }
    public PrimaryKeyCatalog? PrimaryKey { get; internal init; }
    public IReadOnlyList<UniqueKeyCatalog> UniqueKeys { get; internal init; }
    public IReadOnlyList<SecondaryIndexCatalog> SecondaryIndexes { get; init; }=[];
    public IReadOnlyList<ForeignKeyCatalog> ForeignKeys { get; internal init; }
    public IReadOnlyList<CheckConstraintCatalog> CheckConstraints { get; internal init; }
    public IReadOnlyList<TriggerCatalog> Triggers { get; internal init; }
    [global::System.Text.Json.Serialization.JsonInclude]
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal SqlTemporalPeriod? TemporalPeriod { get; init; }
    [global::System.Text.Json.Serialization.JsonInclude]
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal SqlAdditionalIndex[]? AdditionalIndexes { get; init; }
    [global::System.Text.Json.Serialization.JsonInclude]
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal SqlMemoryOptimizedTable? MemoryOptimized { get; init; }
}

internal sealed record SqlTemporalPeriod(string StartColumn,string EndColumn,bool StartHidden,bool EndHidden,
    string? HistorySchema,string? HistoryTable,int? RetentionPeriod,string? RetentionUnit);
internal enum SqlAdditionalIndexKind{Clustered=1,Nonclustered=2,Xml=3,ClusteredColumnstore=5}
internal enum SqlSecondaryXmlIndexKind{Path,Value,Property}
internal sealed record SqlIndexOptions(byte FillFactor,bool PadIndex,bool IgnoreDuplicateKeys,bool AllowRowLocks,bool AllowPageLocks);
internal sealed record SqlAdditionalIndexDefinition(SqlAdditionalIndexKind Kind,bool IsUnique,KeyColumnCatalog[] Keys,
    string[] IncludedColumns,SqlIndexOptions Options,string? XmlColumn=null,
    SqlSecondaryXmlIndexKind? SecondaryXmlKind=null,string? PrimaryXmlIndex=null);
internal sealed record SqlAdditionalIndex(string Name,string? UnsupportedReason,SqlAdditionalIndexDefinition? Definition=null);
internal sealed record SqlMemoryOptimizedTable(string Durability,SqlMemoryOptimizedIndex[] Indexes);
internal sealed record SqlMemoryOptimizedIndex(string Name,bool IsPrimaryKey,bool IsUniqueConstraint,bool IsUnique,long? BucketCount,KeyColumnCatalog[] Columns);

/// <summary>非一意・単列昇順の副索引。文字列の比較には対象列の照合順序を使う。</summary>
public sealed record SecondaryIndexCatalog(string Name,string Column);
