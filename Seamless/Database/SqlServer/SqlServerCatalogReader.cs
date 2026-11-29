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
            xml_schema.name,xml_collection.name,column_definition.is_xml_document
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
                index_column.key_ordinal,index_column.is_descending_key,index_definition.type AS index_type,key_definition.is_system_named
            FROM sys.indexes AS index_definition
            INNER JOIN sys.index_columns AS index_column
                ON index_column.object_id=index_definition.object_id
                AND index_column.index_id=index_definition.index_id
            INNER JOIN sys.key_constraints AS key_definition
                ON key_definition.parent_object_id=index_definition.object_id
                AND key_definition.unique_index_id=index_definition.index_id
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

    public async Task<DatabaseCatalog> ReadAsync(CancellationToken cancellationToken=default) {
        var settings=new SqlConnectionStringBuilder(connectionString){ColumnEncryptionSetting=SqlConnectionColumnEncryptionSetting.Disabled};
        await using var connection=new SqlConnection(settings.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var databaseName=await ReadDatabaseNameAsync(connection,cancellationToken).ConfigureAwait(false);
        var tables=new Dictionary<(string Schema,string Table),TableBuilder>();
        await ReadTablesAsync(connection,tables,cancellationToken).ConfigureAwait(false);
        var views=await SqlServerViewCatalogReader.ReadAsync(connection,cancellationToken).ConfigureAwait(false);
        var metadata=await SqlServerMetadataReader.ReadAsync(connection,cancellationToken,analyzeRoutines).ConfigureAwait(false);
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
        await using var collationCommand=new SqlCommand("SELECT CONVERT(nvarchar(128),DATABASEPROPERTYEX(DB_NAME(),'Collation'));",connection);
        var collation=await collationCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        var collections=new List<XmlSchemaCollectionCatalog>();
        await using(var collectionCommand=new SqlCommand(XmlSchemaCollectionQuery,connection))
        await using(var collectionReader=await collectionCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false)){
            while(await collectionReader.ReadAsync(cancellationToken).ConfigureAwait(false)){
                collections.Add(new(collectionReader.GetString(0),collectionReader.GetString(1),collectionReader.GetString(2)));
            }
        }
        return new(databaseName,schemas,collation is string value?value:null){XmlSchemaCollections=collections,SqlOrigin=new(databaseName,Query.SqlDialect.SqlServer)};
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
                reader.IsDBNull(11)?null:reader.GetString(11)){DefaultConstraintName=reader.IsDBNull(19)?null:reader.GetString(19),IsComputedPersisted=!reader.IsDBNull(20)&&reader.GetBoolean(20),IdentitySeed=IdentityNumber(21),IdentityIncrement=IdentityNumber(22),InitialIdentityValue=reader.IsDBNull(23)?null:IdentityNumber(23),IsDefaultSystemNamed=!reader.IsDBNull(24)&&reader.GetBoolean(24)});
            decimal IdentityNumber(int ordinal){if(reader.IsDBNull(ordinal)){return 1;}var value=reader.GetSqlValue(ordinal);if(decimal.TryParse(value.ToString(),global::System.Globalization.NumberStyles.Number,global::System.Globalization.CultureInfo.InvariantCulture,out var number)){return number;}throw new NotSupportedException("The identity seed or increment needs a numeric representation wider than CLR decimal.");}
            if(!reader.IsDBNull(15)){encrypted.Add((table,table.Columns.Count-1));}
            if(!reader.IsDBNull(12)) {
                table.PrimaryKeyName=reader.GetString(12);
                table.PrimaryKeyIndexType=reader.GetByte(17);
                table.PrimaryKeySystemNamed=reader.GetBoolean(25);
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
        public List<(int Ordinal,KeyColumnCatalog Column)> PrimaryKeyColumns { get; }=[];

        public TableCatalog Build(SqlServerTableMetadata? metadata) {
            PrimaryKeyCatalog? primaryKey=null;
            if(this.PrimaryKeyName is not null) {
                primaryKey=new(this.PrimaryKeyName,this.PrimaryKeyColumns.OrderBy(static value=>value.Ordinal)
                    .Select(static value=>value.Column).ToArray(),this.PrimaryKeyIndexType){IsSystemNamed=this.PrimaryKeySystemNamed};
            }
            return new(this.TableName,this.Columns.OrderBy(static value=>value.Ordinal).ToArray(),primaryKey,
                metadata?.UniqueKeys,metadata?.ForeignKeys,metadata?.CheckConstraints,metadata?.Triggers){CreateDate=this.CreateDate};
        }
    }
}
