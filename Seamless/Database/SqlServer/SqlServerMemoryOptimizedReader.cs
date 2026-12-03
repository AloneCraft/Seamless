using Microsoft.Data.SqlClient;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal static class SqlServerMemoryOptimizedReader{
    internal static async Task<SqlMemoryOptimizedDatabase?> ReadDatabaseAsync(SqlConnection connection,CancellationToken cancellationToken){
        const string query="""
            SELECT f.name,d.is_memory_optimized_elevate_to_snapshot_on
            FROM sys.filegroups f CROSS JOIN sys.databases d WHERE f.type='FX' AND d.database_id=DB_ID();
            """;
        await using var command=new SqlCommand(query,connection);
        await using var reader=await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)?new(reader.GetString(0),reader.GetBoolean(1)):null;
    }

    internal static async Task<Dictionary<(string Schema,string Table),SqlMemoryOptimizedTable>> ReadTablesAsync(SqlConnection connection,CancellationToken cancellationToken){
        const string query="""
            SELECT SCHEMA_NAME(t.schema_id),t.name,t.durability_desc,i.index_id,i.name,i.is_primary_key,i.is_unique_constraint,
                i.is_unique,h.bucket_count,c.name,ic.is_descending_key
            FROM sys.tables t JOIN sys.indexes i ON i.object_id=t.object_id AND i.index_id>0
            LEFT JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id AND ic.key_ordinal>0
            LEFT JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
            LEFT JOIN sys.hash_indexes h ON h.object_id=i.object_id AND h.index_id=i.index_id
            WHERE t.is_ms_shipped=0 AND t.is_memory_optimized=1
            ORDER BY SCHEMA_NAME(t.schema_id),t.name,i.index_id,ic.key_ordinal;
            """;
        await using var command=new SqlCommand(query,connection);
        await using var reader=await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var tables=new Dictionary<(string Schema,string Table),(string Durability,Dictionary<int,Index> Indexes)>();
        while(await reader.ReadAsync(cancellationToken).ConfigureAwait(false)){
            var key=(reader.GetString(0),reader.GetString(1));
            if(!tables.TryGetValue(key,out var table)){
                table=(reader.GetString(2),[]);
                tables.Add(key,table);
            }
            var id=reader.GetInt32(3);
            if(reader.IsDBNull(9)){throw new NotSupportedException($"メモリ最適化索引 {key.Item1}.{key.Item2}.{reader.GetString(4)} のキー列を取得できません。");}
            if(!table.Indexes.TryGetValue(id,out var index)){
                index=new(reader.GetString(4),reader.GetBoolean(5),reader.GetBoolean(6),reader.GetBoolean(7),
                    reader.IsDBNull(8)?null:Convert.ToInt64(reader.GetValue(8),global::System.Globalization.CultureInfo.InvariantCulture));
                table.Indexes.Add(id,index);
            }
            index.Columns.Add(new(reader.GetString(9),reader.GetBoolean(10)));
        }
        return tables.ToDictionary(static pair=>pair.Key,static pair=>new SqlMemoryOptimizedTable(pair.Value.Durability,
            pair.Value.Indexes.Values.Select(static index=>new SqlMemoryOptimizedIndex(index.Name,index.IsPrimaryKey,index.IsUniqueConstraint,index.IsUnique,index.BucketCount,index.Columns.ToArray())).ToArray()));
    }

    private sealed record Index(string Name,bool IsPrimaryKey,bool IsUniqueConstraint,bool IsUnique,long? BucketCount){
        internal List<KeyColumnCatalog> Columns{get;}=[];
    }
}
