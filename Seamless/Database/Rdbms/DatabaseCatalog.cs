namespace Seamless.Database.Rdbms;

public sealed record DatabaseCatalog(string Name,IReadOnlyList<SchemaCatalog> Schemas,string? DefaultCollation=null){
    /// <summary>XML の列の形の決まり(SQL Server の XML スキーマコレクション)。型付きの xml の列が名前で指す。</summary>
    public IReadOnlyList<XmlSchemaCollectionCatalog> XmlSchemaCollections{get;init;}=[];
    [global::System.Text.Json.Serialization.JsonInclude]
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal ImportedSqlOrigin? SqlOrigin{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    internal SqlAliasCatalog? ImportedSqlAliases{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal SqlSequenceDefinition[]? ImportedSqlSequences{get;init;}
    /// <summary>一時表の文字の列が、COLLATE を書かないときに使う照合順序。</summary>
    [global::System.Text.Json.Serialization.JsonInclude]
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal string? ImportedSqlTemporaryCollation{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal SqlSecurityPolicy[]? ImportedSqlSecurityPolicies{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal SqlDatabaseSecurity? ImportedSqlDatabaseSecurity{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal SqlMemoryOptimizedDatabase? ImportedSqlMemoryOptions{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal SqlDatabaseTrigger[]? ImportedSqlDatabaseTriggers{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal SqlColumnEncryptionCatalog? ImportedSqlColumnEncryption{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal SqlFullTextCatalog? ImportedSqlFullText{get;init;}
    /// <summary>元の DB の目録を読んだときに、取り込めないと分かった所。取り込みの下見でだけ使い、保存しない。</summary>
    [global::System.Text.Json.Serialization.JsonIgnore]
    internal IReadOnlyList<CompatibilityIssue> ImportIssues{get;init;}=[];
}

internal sealed record ImportedSqlOrigin(string Database,Query.SqlDialect Dialect);

/// <summary>SQL Server に復元する全文検索カタログと索引。</summary>
public sealed record SqlFullTextCatalog(SqlFullTextCatalogDefinition[] Catalogs,SqlFullTextIndex[] Indexes,int? DefaultIndexVersion=null);
public sealed record SqlFullTextCatalogDefinition(string Name,bool IsDefault,bool AccentSensitive,string? Owner);
public sealed record SqlFullTextIndex(string Schema,string Table,string Catalog,string KeyIndex,string Tracking,bool Enabled,int? StopListId,string? StopList,
    string? PropertyList,string? Filegroup,bool IsView,SqlFullTextColumn[] Columns,int? IndexVersion=null);
public sealed record SqlFullTextColumn(string Name,int Language,string? TypeColumn,bool StatisticalSemantics);

public sealed record SqlAliasType(string Schema,string Name,DatabaseType BaseType);
public sealed record SqlAliasColumn(string Schema,string Table,string Column,string TypeSchema,string TypeName);
public sealed record SqlAliasCatalog(SqlAliasType[] Types,SqlAliasColumn[] Columns){
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SqlTableTypeDefinition[]? TableTypes{get;init;}

    internal IEnumerable<CompatibilityIssue> TableTypeIssues()=>(this.TableTypes??[])
        .Where(static type=>type.UnsupportedReason is not null)
        .Select(static type=>new CompatibilityIssue(CompatibilityObjectKind.Table,type.Schema,type.Name,null,
            "UNSUPPORTED_TABLE_TYPE",$"SQL Server のテーブル型を復元できない。理由 {type.UnsupportedReason}",[]));
}
/// <summary>表の型の名前。</summary>
public sealed record SqlTableTypeReference(string Schema,string Name);
public sealed record SqlTableTypeDefinition(string Schema,string Name,SqlTableTypeShape? Shape,string? UnsupportedReason=null);
public sealed record SqlTableTypeShape(bool MemoryOptimized,SqlTableTypeColumn[] Columns,SqlTableTypeIndex[] Indexes);
public sealed record SqlTableTypeColumn(string Name,string TypeName,string? TypeSchema,short MaximumLength,byte Precision,byte Scale,
    bool Nullable,string? Collation,string? IdentitySeed=null,string? IdentityIncrement=null,SqlServer.SqlServerConstraintExpression? Default=null);
public sealed record SqlTableTypeIndex(byte Kind,bool PrimaryKey,bool Unique,string? Name,long? BucketCount,KeyColumnCatalog[] Columns);
/// <summary>SQL Server に復元する独立した採番定義。</summary>
public sealed record SqlSequenceDefinition(string Schema,string Name,SqlSequenceOptions? Options,SqlSequencePosition? Position);
/// <summary>SQL Server の採番型、範囲、増分とキャッシュ設定。</summary>
public sealed record SqlSequenceOptions(string TypeName,string? TypeSchema,byte Precision,string Start,string Increment,string Minimum,string Maximum,
    bool Cycle,bool Cache,int? CacheSize);
/// <summary>元の SQL Server で採番が到達した位置。</summary>
public sealed record SqlSequencePosition(string Current,string? Last,bool Exhausted);
public sealed record SqlSecurityPolicy(string Schema,string Name,bool IsEnabled,bool IsSchemaBound,bool NotForReplication,SqlSecurityPredicate[] Predicates);
public sealed record SqlSecurityPredicate(string Schema,string Table,SqlSecurityPredicateCall? Call,bool BlocksWrite,string? Operation);
public sealed record SqlSecurityPredicateCall(string Schema,string Function,string[] Columns);
public sealed record SqlDatabaseSecurity(SqlDatabasePrincipal[] Principals,SqlDatabaseRoleMembership[] Memberships,SqlDatabasePermission[] Permissions){
    public bool Complete{get;init;}=true;
}
public sealed record SqlDatabasePrincipal(string Name,string Type,string Authentication,string? Owner,string? DefaultSchema);
public sealed record SqlDatabaseRoleMembership(string Role,string Member,bool IsFixedRole);
public sealed record SqlDatabasePermission(string Principal,string Grantor,string Class,string Action,string State,string? Schema,string? ObjectName,string? Column);
/// <summary>SQL Server に復元するメモリ最適化ファイルグループと分離設定。</summary>
public sealed record SqlMemoryOptimizedDatabase(string FileGroup,bool ElevateToSnapshot);
internal sealed record SqlDatabaseTrigger(string Name,string? Definition,bool IsDisabled,bool UsesAnsiNulls,bool UsesQuotedIdentifier,
    SqlServer.SqlServerTriggerProgram? Program=null);
/// <summary>公開 C# に記述するデータベーストリガー。</summary>
public sealed record SqlDatabaseTriggerDefinition(string Name,SqlServer.SqlServerTriggerProgram.Statement[]? Body){
    public bool IsDisabled{get;init;}
    public bool UsesAnsiNulls{get;init;}=true;
    public bool UsesQuotedIdentifier{get;init;}=true;

    internal SqlDatabaseTrigger ToCatalog()=>new(this.Name,null,this.IsDisabled,this.UsesAnsiNulls,this.UsesQuotedIdentifier,
        this.Body is{} body?new([],false,body,DatabaseLevelEvents:true):null);
}
public sealed record SqlColumnEncryptionCatalog(SqlColumnMasterKey[] MasterKeys,SqlColumnEncryptionKey[] Keys,SqlEncryptedColumn[] Columns);
public sealed record SqlColumnMasterKey(string Name,string Provider,string Path,bool AllowsEnclave,byte[]? Signature);
public sealed record SqlColumnEncryptionKey(string Name,SqlWrappedColumnKey[] Values);
public sealed record SqlWrappedColumnKey(string MasterKey,string Algorithm,byte[] Value);
public sealed record SqlEncryptedColumn(string Schema,string Table,string Name,string Key,byte EncryptionType,string Algorithm,
    string Type,short Length,byte Precision,byte Scale,string? Collation,bool IsNullable);
