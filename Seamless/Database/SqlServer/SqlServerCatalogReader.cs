using Microsoft.Data.SqlClient;
using Seamless.Database.Rdbms;
using System.IO;
using System.Data.Common;
namespace Seamless.Database.SqlServer;

public sealed class SqlServerCatalogReader(string connectionString,bool analyzeRoutines=true) {
    private const string TableQuery = """
        SELECT schema_definition.name,table_definition.name,column_definition.column_id,
            column_definition.name,COALESCE(system_type.name,declared_type.name),
            column_definition.max_length,column_definition.precision,column_definition.scale,
            column_definition.is_nullable,column_definition.is_identity,
            default_definition.definition,computed_definition.definition,
            primary_key.name,primary_key.key_ordinal,primary_key.is_descending_key,
            column_definition.encryption_type,column_definition.collation_name,primary_key.index_type,table_definition.create_date,
            default_definition.name,computed_definition.is_persisted,identity_definition.seed_value,identity_definition.increment_value,identity_definition.last_value,
            default_definition.is_system_named,primary_key.is_system_named,
            xml_schema.name,xml_collection.name,column_definition.is_xml_document,identity_definition.is_not_for_replication,primary_key.data_compression
        FROM sys.tables AS table_definition
        INNER JOIN sys.schemas AS schema_definition ON schema_definition.schema_id=table_definition.schema_id
        INNER JOIN sys.columns AS column_definition ON column_definition.object_id=table_definition.object_id
        INNER JOIN sys.types AS declared_type ON declared_type.user_type_id=column_definition.user_type_id
        LEFT JOIN sys.types AS system_type
            ON system_type.user_type_id=declared_type.system_type_id
            AND system_type.user_type_id=system_type.system_type_id
        LEFT JOIN sys.default_constraints AS default_definition ON default_definition.object_id=column_definition.default_object_id
        LEFT JOIN sys.computed_columns AS computed_definition
            ON computed_definition.object_id=column_definition.object_id
            AND computed_definition.column_id=column_definition.column_id
        LEFT JOIN sys.xml_schema_collections AS xml_collection
            ON xml_collection.xml_collection_id=column_definition.xml_collection_id AND column_definition.xml_collection_id<>0
        LEFT JOIN sys.schemas AS xml_schema ON xml_schema.schema_id=xml_collection.schema_id
        LEFT JOIN sys.identity_columns AS identity_definition
            ON identity_definition.object_id=column_definition.object_id AND identity_definition.column_id=column_definition.column_id
        LEFT JOIN (
            SELECT index_definition.object_id,index_definition.name,index_column.column_id,
                index_column.key_ordinal,index_column.is_descending_key,index_definition.type AS index_type,key_definition.is_system_named,
                compression.data_compression
            FROM sys.indexes AS index_definition
            INNER JOIN sys.index_columns AS index_column
                ON index_column.object_id=index_definition.object_id
                AND index_column.index_id=index_definition.index_id
            INNER JOIN sys.key_constraints AS key_definition
                ON key_definition.parent_object_id=index_definition.object_id
                AND key_definition.unique_index_id=index_definition.index_id
            LEFT JOIN (
                SELECT object_id,index_id,MIN(data_compression) AS data_compression
                FROM sys.partitions
                GROUP BY object_id,index_id
                HAVING MIN(data_compression)=MAX(data_compression) AND MIN(data_compression) IN (1,2)
            ) AS compression
                ON compression.object_id=index_definition.object_id AND compression.index_id=index_definition.index_id
            WHERE index_definition.is_primary_key=1 AND index_column.is_included_column=0
        ) AS primary_key
            ON primary_key.object_id=column_definition.object_id
            AND primary_key.column_id=column_definition.column_id
        WHERE table_definition.is_ms_shipped=0
        ORDER BY schema_definition.name,table_definition.name,column_definition.column_id;
        """;

    // 型付きの xml の列が従う XML スキーマコレクション(SQL Server が持つ sys の決まりは除く)。本文は XML_SCHEMA_NAMESPACE で読む。
    private const string XmlSchemaCollectionQuery="""
        SELECT schema_definition.name,collection.name,CONVERT(nvarchar(max),XML_SCHEMA_NAMESPACE(schema_definition.name,collection.name))
        FROM sys.xml_schema_collections AS collection
        INNER JOIN sys.schemas AS schema_definition ON schema_definition.schema_id=collection.schema_id
        WHERE schema_definition.name<>N'sys'
        ORDER BY schema_definition.name,collection.name;
        """;

    public Task<DatabaseCatalog> ReadAsync(CancellationToken cancellationToken=default)=>
        this.ReadCatalogAsync(forTransfer:false,cancellationToken);

    internal Task<DatabaseCatalog> ReadForTransferAsync(CancellationToken cancellationToken=default,Action<string>? phase=null)=>
        this.ReadCatalogAsync(forTransfer:true,cancellationToken,phase);

    private async Task<DatabaseCatalog> ReadCatalogAsync(bool forTransfer,CancellationToken cancellationToken,Action<string>? phase=null) {
        phase?.Invoke("表定義を確認");
        var settings=new SqlConnectionStringBuilder(connectionString){ColumnEncryptionSetting=SqlConnectionColumnEncryptionSetting.Disabled};
        // 遅いディスクや混んだサーバーでは、定義を読むのに既定の30秒を超える。行の読み取りと同じく、止めるのは利用者の取り消しに任せる。
        if(!settings.ShouldSerialize("Command Timeout")){settings.CommandTimeout=0;}
        await using var connection=new SqlConnection(settings.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var databaseName=await ReadDatabaseNameAsync(connection,cancellationToken).ConfigureAwait(false);
        var tables=new Dictionary<(string Schema,string Table),TableBuilder>();
        await ReadTablesAsync(connection,tables,cancellationToken).ConfigureAwait(false);
        phase?.Invoke("ビュー定義を確認");
        var views=await SqlServerViewCatalogReader.ReadAsync(connection,cancellationToken).ConfigureAwait(false);
        phase?.Invoke("制約とルーチンを確認");
        await using var collationCommand=new SqlCommand("SELECT CONVERT(nvarchar(128),DATABASEPROPERTYEX(DB_NAME(),'Collation'));",connection);
        var collation=await collationCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        var metadata=await SqlServerMetadataReader.ReadAsync(connection,cancellationToken,analyzeRoutines,retainUnsupportedRoutines:forTransfer,databaseCollation:collation as string).ConfigureAwait(false);
        var tableCatalogs=tables.ToDictionary(
            static pair=>pair.Key,
            pair=>pair.Value.Build(metadata.TryGetValue(pair.Key,out var value)?value:null));
        var schemaNames=tableCatalogs.Keys.Select(static key=>key.Schema)
            .Concat(views.Select(static view=>view.SchemaName))
            .Concat(metadata.Routines.Select(static routine=>routine.SchemaName))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static value=>value,StringComparer.Ordinal);
        var schemas=schemaNames.Select(schemaName=>new SchemaCatalog(
                schemaName,
                tableCatalogs.Where(pair=>pair.Key.Schema==schemaName)
                    .OrderBy(static pair=>pair.Key.Table,StringComparer.Ordinal)
                    .Select(static pair=>pair.Value).ToArray(),
                views.Where(view=>view.SchemaName==schemaName)
                    .Select(static view=>view.View).ToArray(),
                metadata.Routines.Where(routine=>routine.SchemaName==schemaName).ToArray()))
            .ToArray();
        phase?.Invoke("型と権限を確認");
        var collections=new List<XmlSchemaCollectionCatalog>();
        await using(var collectionCommand=new SqlCommand(XmlSchemaCollectionQuery,connection))
        await using(var collectionReader=await collectionCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false)){
            while(await collectionReader.ReadAsync(cancellationToken).ConfigureAwait(false)){
                collections.Add(new(collectionReader.GetString(0),collectionReader.GetString(1),collectionReader.GetString(2)));
            }
        }
        var aliases=await ReadAliasesAsync(connection,cancellationToken).ConfigureAwait(false);
        SqlSequenceDefinition[]? sequences=null;
        SqlSecurityPolicy[]? policies=null;
        SqlDatabaseSecurity? security=null;
        SqlMemoryOptimizedDatabase? memoryOptions=null;
        SqlDatabaseTrigger[]? databaseTriggers=null;
        SqlColumnEncryptionCatalog? columnEncryption=null;
        SqlFullTextCatalog? fullText=null;
        string? temporaryCollation=null;
        if(forTransfer){
            // 一時表の文字の列は tempdb の照合順序になる。部分包含の DB だけは、その DB の照合順序になる。
            await using var temporaryCommand=new SqlCommand("SELECT CONVERT(nvarchar(128),DATABASEPROPERTYEX(CASE containment WHEN 1 THEN name ELSE N'tempdb' END,'Collation')) FROM sys.databases WHERE database_id=DB_ID();",connection);
            temporaryCollation=await temporaryCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            var tableTypes=await SqlServerTableTypeCatalogReader.ReadAsync(connection,cancellationToken).ConfigureAwait(false);
            if(tableTypes.Length!=0){aliases=(aliases??new([],[])) with{TableTypes=tableTypes};}
            var sourceSequences=await SqlServerSequenceCatalogReader.ReadAsync(connection,cancellationToken).ConfigureAwait(false);
            if(sourceSequences.Length!=0){sequences=sourceSequences;}
            var sourcePolicies=await SqlServerSecurityPolicyReader.ReadAsync(connection,cancellationToken).ConfigureAwait(false);
            if(sourcePolicies.Length!=0){policies=sourcePolicies;}
            security=await ReadDatabaseSecurityAsync(connection,cancellationToken).ConfigureAwait(false);
            memoryOptions=await SqlServerMemoryOptimizedReader.ReadDatabaseAsync(connection,cancellationToken).ConfigureAwait(false);
            databaseTriggers=await ReadDatabaseTriggersAsync(connection,cancellationToken).ConfigureAwait(false);
            columnEncryption=await SqlServerColumnEncryptionReader.ReadAsync(connection,cancellationToken).ConfigureAwait(false);
            fullText=await SqlServerFullTextCatalog.ReadAsync(connection,cancellationToken).ConfigureAwait(false);
        }
        return new(databaseName,schemas,collation is string value?value:null){
            SqlOrigin=new(databaseName,Query.SqlDialect.SqlServer),
            XmlSchemaCollections=collections,ImportedSqlAliases=aliases,ImportedSqlSequences=sequences,
            ImportedSqlSecurityPolicies=policies,ImportedSqlDatabaseSecurity=security,ImportedSqlMemoryOptions=memoryOptions,ImportedSqlDatabaseTriggers=databaseTriggers,
            ImportedSqlColumnEncryption=columnEncryption,ImportedSqlFullText=fullText,ImportedSqlTemporaryCollation=temporaryCollation
        };
    }

    private static async Task<SqlDatabaseSecurity?> ReadDatabaseSecurityAsync(SqlConnection connection,CancellationToken cancellationToken){
        const string query="""
            SELECT CONVERT(bit,COALESCE(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CONTROL'),0));
            SELECT p.name,p.type,p.authentication_type_desc,o.name,p.default_schema_name
            FROM sys.database_principals p LEFT JOIN sys.database_principals o ON o.principal_id=p.owning_principal_id
            WHERE p.principal_id>4 AND p.is_fixed_role=0 ORDER BY p.name;
            SELECT r.name,m.name,r.is_fixed_role
            FROM sys.database_role_members AS rm
            JOIN sys.database_principals AS r ON r.principal_id=rm.role_principal_id
            JOIN sys.database_principals AS m ON m.principal_id=rm.member_principal_id
            WHERE m.principal_id>4 AND m.is_fixed_role=0 ORDER BY r.name,m.name;
            SELECT p.name,g.name,d.class_desc,d.permission_name,d.state,
                   COALESCE(s.name,SCHEMA_NAME(o.schema_id)),o.name,
                   CASE WHEN d.class=1 AND d.minor_id>0 THEN COALESCE(c.name,N'') END
            FROM sys.database_permissions d
            JOIN sys.database_principals p ON p.principal_id=d.grantee_principal_id
            JOIN sys.database_principals g ON g.principal_id=d.grantor_principal_id
            LEFT JOIN sys.schemas s ON d.class=3 AND s.schema_id=d.major_id
            LEFT JOIN sys.objects o ON d.class=1 AND o.object_id=d.major_id
            LEFT JOIN sys.columns c ON d.class=1 AND c.object_id=o.object_id AND c.column_id=d.minor_id
            WHERE p.principal_id>4 AND p.is_fixed_role=0
            ORDER BY p.name,g.name,d.class,d.permission_name,d.state,6,7,8;
            """;
        var principals=new List<SqlDatabasePrincipal>();
        var memberships=new List<SqlDatabaseRoleMembership>();
        var permissions=new List<SqlDatabasePermission>();
        await using var command=new SqlCommand(query,connection);
        await using var reader=await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if(!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)||!reader.GetBoolean(0)){
            return new([],[],[]){Complete=false};
        }
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        string? Optional(int ordinal)=>reader.IsDBNull(ordinal)?null:reader.GetString(ordinal);
        while(await reader.ReadAsync(cancellationToken).ConfigureAwait(false)){
            principals.Add(new(reader.GetString(0),reader.GetString(1),reader.GetString(2),Optional(3),Optional(4)));
        }
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        while(await reader.ReadAsync(cancellationToken).ConfigureAwait(false)){
            memberships.Add(new(reader.GetString(0),reader.GetString(1),reader.GetBoolean(2)));
        }
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        while(await reader.ReadAsync(cancellationToken).ConfigureAwait(false)){
            permissions.Add(new(reader.GetString(0),reader.GetString(1),reader.GetString(2),reader.GetString(3),reader.GetString(4),Optional(5),Optional(6),Optional(7)));
        }
        return principals.Count==0&&memberships.Count==0&&permissions.Count==0?null:new(principals.ToArray(),memberships.ToArray(),permissions.ToArray());
    }

    private static async Task<SqlDatabaseTrigger[]?> ReadDatabaseTriggersAsync(SqlConnection connection,CancellationToken cancellationToken){
        const string query="""
            SELECT t.name,m.definition,t.is_disabled,m.uses_ansi_nulls,m.uses_quoted_identifier,
                CASE WHEN EXISTS (SELECT 1 FROM sys.trigger_events e WHERE e.object_id=t.object_id AND (e.is_first=1 OR e.is_last=1))
                    THEN 1 ELSE 0 END
            FROM sys.triggers AS t
            LEFT JOIN sys.sql_modules AS m ON m.object_id=t.object_id
            WHERE t.parent_class=0 AND t.is_ms_shipped=0
            ORDER BY t.name;
            """;
        var triggers=new List<SqlDatabaseTrigger>();
        await using var command=new SqlCommand(query,connection);
        await using var reader=await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while(await reader.ReadAsync(cancellationToken).ConfigureAwait(false)){
            var name=reader.GetString(0);
            var definition=reader.IsDBNull(1)?null:reader.GetString(1);
            var quotedIdentifier=!reader.IsDBNull(4)&&reader.GetBoolean(4);
            var program=definition is not null&&reader.GetInt32(5)==0?SqlServerTriggerProgram.ParseDatabase(name,definition,quotedIdentifier):null;
            triggers.Add(new(name,definition,reader.GetBoolean(2),!reader.IsDBNull(3)&&reader.GetBoolean(3),quotedIdentifier,program));
        }
        return triggers.Count==0?null:triggers.ToArray();
    }

    private static async Task<SqlAliasCatalog?> ReadAliasesAsync(SqlConnection connection,CancellationToken cancellationToken){
        const string query="""
            SELECT SCHEMA_NAME(t.schema_id),t.name,TYPE_NAME(t.system_type_id),t.max_length,t.precision,t.scale,t.is_nullable
            FROM sys.types t WHERE t.is_user_defined=1 AND t.is_assembly_type=0 AND t.is_table_type=0
            ORDER BY SCHEMA_NAME(t.schema_id),t.name;
            SELECT SCHEMA_NAME(o.schema_id),o.name,c.name,SCHEMA_NAME(t.schema_id),t.name
            FROM sys.columns c JOIN sys.tables o ON o.object_id=c.object_id JOIN sys.types t ON t.user_type_id=c.user_type_id
            WHERE o.is_ms_shipped=0 AND t.is_user_defined=1 AND t.is_assembly_type=0 AND t.is_table_type=0
            ORDER BY SCHEMA_NAME(o.schema_id),o.name,c.column_id;
            """;
        await using var command=new SqlCommand(query,connection);
        await using var reader=await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var types=new List<SqlAliasType>();
        while(await reader.ReadAsync(cancellationToken).ConfigureAwait(false)){
            var baseType=SqlServerTypeMapper.Map(reader.GetString(2),reader.GetBoolean(6),reader.GetInt16(3),reader.GetByte(4),reader.GetByte(5));
            // 別名型を復元するには SQL の基底型を使う。CLR 型は宣言に必要ない。
            types.Add(new(reader.GetString(0),reader.GetString(1),baseType with{RuntimeType=null}));
        }
        if(types.Count==0){return null;}
        if(!await reader.NextResultAsync(cancellationToken).ConfigureAwait(false)){throw new InvalidDataException("SQL Server did not return alias column metadata.");}
        var columns=new List<SqlAliasColumn>();
        while(await reader.ReadAsync(cancellationToken).ConfigureAwait(false)){
            columns.Add(new(reader.GetString(0),reader.GetString(1),reader.GetString(2),reader.GetString(3),reader.GetString(4)));
        }
        return new(types.ToArray(),columns.ToArray());
    }

    private static async Task ReadTablesAsync(
        SqlConnection connection,
        Dictionary<(string Schema,string Table),TableBuilder> tables,
        CancellationToken cancellationToken) {
        var encrypted=new List<(TableBuilder Table,int Index)>();
        await using var command=new SqlCommand(TableQuery,connection);
        await using var reader=await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while(await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
            var schemaName=reader.GetString(0);
            var tableName=reader.GetString(1);
            var key=(schemaName,tableName);
            if(!tables.TryGetValue(key,out var table)) {
                table=new(schemaName,tableName);
                table.CreateDate=reader.GetDateTime(18);
                tables.Add(key,table);
            }
            var columnName=reader.GetString(3);
            var columnType=SqlServerTypeMapper.Map(reader.GetString(4),reader.GetBoolean(8),reader.GetInt16(5),
                reader.GetByte(6),reader.GetByte(7),!reader.IsDBNull(15),reader.IsDBNull(16)?null:reader.GetString(16));
            if(!reader.IsDBNull(27)){columnType=columnType with{XmlSchemaCollectionSchema=reader.GetString(26),XmlSchemaCollectionName=reader.GetString(27),IsXmlDocument=reader.GetBoolean(28)};}
            table.Columns.Add(new(
                reader.GetInt32(2)-1,columnName,
                columnType,
                reader.GetBoolean(9),reader.IsDBNull(10)?null:reader.GetString(10),
                reader.IsDBNull(11)?null:reader.GetString(11)){
                DefaultConstraintName=reader.IsDBNull(19)?null:reader.GetString(19),
                IsComputedPersisted=!reader.IsDBNull(20)&&reader.GetBoolean(20),
                IdentitySeed=IdentityNumber(21),IdentityIncrement=IdentityNumber(22),
                InitialIdentityValue=reader.IsDBNull(23)?null:IdentityNumber(23),
                IsDefaultSystemNamed=!reader.IsDBNull(24)&&reader.GetBoolean(24),
                IsIdentityNotForReplication=!reader.IsDBNull(29)&&reader.GetBoolean(29),
            });
            decimal IdentityNumber(int ordinal){if(reader.IsDBNull(ordinal)){return 1;}var value=reader.GetSqlValue(ordinal);if(decimal.TryParse(value.ToString(),global::System.Globalization.NumberStyles.Number,global::System.Globalization.CultureInfo.InvariantCulture,out var number)){return number;}throw new NotSupportedException("The identity seed or increment needs a numeric representation wider than CLR decimal.");}
            if(!reader.IsDBNull(15)){encrypted.Add((table,table.Columns.Count-1));}
            if(!reader.IsDBNull(12)) {
                table.PrimaryKeyName=reader.GetString(12);
                table.PrimaryKeyIndexType=reader.GetByte(17);
                table.PrimaryKeySystemNamed=reader.GetBoolean(25);
                table.PrimaryKeyCompression=reader.IsDBNull(30)?null:(SqlRowstoreCompression)reader.GetByte(30);
                table.PrimaryKeyColumns.Add((Convert.ToInt32(reader.GetValue(13),global::System.Globalization.CultureInfo.InvariantCulture),
                    new(columnName,reader.GetBoolean(14))));
            }
        }
        await reader.DisposeAsync().ConfigureAwait(false);
        await CaptureEncryptedResultTypesAsync(connection,encrypted,cancellationToken).ConfigureAwait(false);
    }

    private static async Task CaptureEncryptedResultTypesAsync(SqlConnection connection,List<(TableBuilder Table,int Index)> encrypted,CancellationToken cancellationToken){
        static string Quote(string name)=>"["+name.Replace("]","]]",StringComparison.Ordinal)+"]";
        foreach(var item in encrypted){
            var column=item.Table.Columns[item.Index];
            await using var command=new SqlCommand("SELECT TOP (0) "+Quote(column.Name)+" FROM "+Quote(item.Table.SchemaName)+"."+Quote(item.Table.TableName),connection);
            await using var reader=await command.ExecuteReaderAsync(CommandBehavior.SchemaOnly,cancellationToken).ConfigureAwait(false);
            var result=reader.GetColumnSchema()[0];var name=result.DataTypeName??throw new InvalidDataException("Encrypted result type is unavailable.");
            if(!name.Equals("varbinary",StringComparison.OrdinalIgnoreCase)||result.ColumnSize is null){throw new InvalidDataException("Encrypted result metadata is unsupported.");}
            item.Table.Columns[item.Index]=column with{Type=column.Type with{ResultSqlTypeName=name,ResultMaximumLength=result.ColumnSize}};
        }
    }
    private static async Task<string> ReadDatabaseNameAsync(SqlConnection connection,CancellationToken cancellationToken) {
        await using var command=new SqlCommand("SELECT DB_NAME();",connection);
        return (string)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    private sealed class TableBuilder(string schemaName,string tableName) {
        public string SchemaName { get; }=schemaName;
        public string TableName { get; }=tableName;
        public DateTime? CreateDate { get; set; }
        public List<ColumnCatalog> Columns { get; }=[];
        public string? PrimaryKeyName { get; set; }
        public byte? PrimaryKeyIndexType { get; set; }
        public bool PrimaryKeySystemNamed{get;set;}
        public SqlRowstoreCompression? PrimaryKeyCompression{get;set;}
        public List<(int Ordinal,KeyColumnCatalog Column)> PrimaryKeyColumns { get; }=[];

        public TableCatalog Build(SqlServerTableMetadata? metadata) {
            PrimaryKeyCatalog? primaryKey=null;
            if(this.PrimaryKeyName is not null) {
                primaryKey=new(this.PrimaryKeyName,this.PrimaryKeyColumns.OrderBy(static value=>value.Ordinal)
                    .Select(static value=>value.Column).ToArray(),this.PrimaryKeyIndexType){
                        IsSystemNamed=this.PrimaryKeySystemNamed,Compression=this.PrimaryKeyCompression
                    };
            }
            return new(this.TableName,this.Columns.OrderBy(static value=>value.Ordinal).ToArray(),primaryKey,
                metadata?.UniqueKeys,metadata?.ForeignKeys,metadata?.CheckConstraints,metadata?.Triggers){
                CreateDate=this.CreateDate,SecondaryIndexes=metadata?.SecondaryIndexes??[],
                TemporalPeriod=metadata?.TemporalPeriod,AdditionalIndexes=metadata?.AdditionalIndexes,
                MemoryOptimized=metadata?.MemoryOptimized
            };
        }
    }
}
