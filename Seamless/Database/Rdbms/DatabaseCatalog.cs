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
}

internal sealed record ImportedSqlOrigin(string Database,Query.SqlDialect Dialect);

internal sealed record SqlFullTextCatalog(SqlFullTextCatalogDefinition[] Catalogs,SqlFullTextIndex[] Indexes,int? DefaultIndexVersion=null);
internal sealed record SqlFullTextCatalogDefinition(string Name,bool IsDefault,bool AccentSensitive,string? Owner);
internal sealed record SqlFullTextIndex(string Schema,string Table,string Catalog,string KeyIndex,string Tracking,bool Enabled,int? StopListId,string? StopList,
    string? PropertyList,string? Filegroup,bool IsView,SqlFullTextColumn[] Columns,int? IndexVersion=null);
internal sealed record SqlFullTextColumn(string Name,int Language,string? TypeColumn,bool StatisticalSemantics);

internal sealed record SqlAliasType(string Schema,string Name,DatabaseType BaseType);
internal sealed record SqlAliasColumn(string Schema,string Table,string Column,string TypeSchema,string TypeName);
internal sealed record SqlAliasCatalog(SqlAliasType[] Types,SqlAliasColumn[] Columns){
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SqlTableTypeDefinition[]? TableTypes{get;init;}

    internal IEnumerable<CompatibilityIssue> TableTypeIssues()=>(this.TableTypes??[])
        .Where(static type=>type.UnsupportedReason is not null)
        .Select(static type=>new CompatibilityIssue(CompatibilityObjectKind.Table,type.Schema,type.Name,null,
            "UNSUPPORTED_TABLE_TYPE",$"SQL Server のテーブル型を復元できない。理由 {type.UnsupportedReason}",[]));
}
internal sealed record SqlTableTypeDefinition(string Schema,string Name,SqlTableTypeShape? Shape,string? UnsupportedReason=null);
internal sealed record SqlTableTypeShape(bool MemoryOptimized,SqlTableTypeColumn[] Columns,SqlTableTypeIndex[] Indexes);
internal sealed record SqlTableTypeColumn(string Name,string TypeName,string? TypeSchema,short MaximumLength,byte Precision,byte Scale,
    bool Nullable,string? Collation,string? IdentitySeed=null,string? IdentityIncrement=null,SqlServer.SqlServerConstraintExpression? Default=null);
internal sealed record SqlTableTypeIndex(byte Kind,bool PrimaryKey,bool Unique,string? Name,long? BucketCount,KeyColumnCatalog[] Columns);
internal sealed record SqlSequenceDefinition(string Schema,string Name,SqlSequenceOptions? Options,SqlSequencePosition? Position);
internal sealed record SqlSequenceOptions(string TypeName,string? TypeSchema,byte Precision,string Start,string Increment,string Minimum,string Maximum,
    bool Cycle,bool Cache,int? CacheSize);
internal sealed record SqlSequencePosition(string Current,string? Last,bool Exhausted);
internal sealed record SqlSecurityPolicy(string Schema,string Name,bool IsEnabled,bool IsSchemaBound,bool NotForReplication,SqlSecurityPredicate[] Predicates);
internal sealed record SqlSecurityPredicate(string Schema,string Table,SqlSecurityPredicateCall? Call,bool BlocksWrite,string? Operation);
internal sealed record SqlSecurityPredicateCall(string Schema,string Function,string[] Columns);
internal sealed record SqlDatabaseSecurity(SqlDatabasePrincipal[] Principals,SqlDatabaseRoleMembership[] Memberships,SqlDatabasePermission[] Permissions){
    public bool Complete{get;init;}=true;
}
internal sealed record SqlDatabasePrincipal(string Name,string Type,string Authentication,string? Owner,string? DefaultSchema);
internal sealed record SqlDatabaseRoleMembership(string Role,string Member,bool IsFixedRole);
internal sealed record SqlDatabasePermission(string Principal,string Grantor,string Class,string Action,string State,string? Schema,string? ObjectName,string? Column);
internal sealed record SqlMemoryOptimizedDatabase(string FileGroup,bool ElevateToSnapshot);
internal sealed record SqlDatabaseTrigger(string Name,string? Definition,bool IsDisabled,bool UsesAnsiNulls,bool UsesQuotedIdentifier,
    SqlServer.SqlServerTriggerProgram? Program=null);
internal sealed record SqlColumnEncryptionCatalog(SqlColumnMasterKey[] MasterKeys,SqlColumnEncryptionKey[] Keys,SqlEncryptedColumn[] Columns);
internal sealed record SqlColumnMasterKey(string Name,string Provider,string Path,bool AllowsEnclave,byte[]? Signature);
internal sealed record SqlColumnEncryptionKey(string Name,SqlWrappedColumnKey[] Values);
internal sealed record SqlWrappedColumnKey(string MasterKey,string Algorithm,byte[] Value);
internal sealed record SqlEncryptedColumn(string Schema,string Table,string Name,string Key,byte EncryptionType,string Algorithm,
    string Type,short Length,byte Precision,byte Scale,string? Collation,bool IsNullable);
