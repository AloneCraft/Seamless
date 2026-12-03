using Microsoft.Data.SqlClient;
using Seamless.Database.Rdbms;
using System.Text.Json;

namespace Seamless.Database.SqlServer;

internal static class SqlServerColumnEncryptionReader{
    // 配列中の包んだ鍵と署名を含め、各 SQL カタログの並べ替え順で値を比較する。
    internal static bool Matches(SqlColumnEncryptionCatalog? expected,SqlColumnEncryptionCatalog? actual)=>
        JsonSerializer.Serialize(expected)==JsonSerializer.Serialize(actual);

    internal static async Task<SqlColumnEncryptionCatalog?> ReadAsync(SqlConnection connection,CancellationToken cancellationToken){
        const string query="""
            IF COL_LENGTH(N'sys.column_master_keys',N'allow_enclave_computations') IS NULL
                SELECT name,key_store_provider_name,key_path,CONVERT(bit,0),CONVERT(varbinary(max),NULL)
                FROM sys.column_master_keys ORDER BY name;
            ELSE
                EXEC(N'SELECT name,key_store_provider_name,key_path,CONVERT(bit,allow_enclave_computations),signature FROM sys.column_master_keys ORDER BY name;');
            SELECT k.name,m.name,v.encryption_algorithm_name,v.encrypted_value
            FROM sys.column_encryption_keys k
            LEFT JOIN sys.column_encryption_key_values v ON v.column_encryption_key_id=k.column_encryption_key_id
            LEFT JOIN sys.column_master_keys m ON m.column_master_key_id=v.column_master_key_id
            ORDER BY k.name,m.name;
            SELECT s.name,t.name,c.name,k.name,c.encryption_type,c.encryption_algorithm_name,
                   TYPE_NAME(c.system_type_id),c.max_length,c.precision,c.scale,c.collation_name,c.is_nullable
            FROM sys.columns c JOIN sys.tables t ON t.object_id=c.object_id
            JOIN sys.schemas s ON s.schema_id=t.schema_id
            LEFT JOIN sys.column_encryption_keys k ON k.column_encryption_key_id=c.column_encryption_key_id
            WHERE c.encryption_type IS NOT NULL AND t.is_ms_shipped=0
            ORDER BY s.name,t.name,c.name;
            """;
        await using var command=new SqlCommand(query,connection);
        await using var reader=await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var masterKeys=new List<SqlColumnMasterKey>();
        while(await reader.ReadAsync(cancellationToken).ConfigureAwait(false)){
            masterKeys.Add(new(reader.GetString(0),reader.GetString(1),reader.GetString(2),reader.GetBoolean(3),
                reader.IsDBNull(4)?null:reader.GetFieldValue<byte[]>(4)));
        }
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        var keys=new Dictionary<string,List<SqlWrappedColumnKey>>(StringComparer.Ordinal);
        while(await reader.ReadAsync(cancellationToken).ConfigureAwait(false)){
            var name=reader.GetString(0);
            if(!keys.TryGetValue(name,out var values)){values=[];keys.Add(name,values);}
            if(!reader.IsDBNull(1)){values.Add(new(reader.GetString(1),reader.GetString(2),reader.GetFieldValue<byte[]>(3)));}
        }
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        var columns=new List<SqlEncryptedColumn>();
        while(await reader.ReadAsync(cancellationToken).ConfigureAwait(false)){
            var schema=reader.GetString(0);
            var table=reader.GetString(1);
            var name=reader.GetString(2);
            if(reader.IsDBNull(3)){
                throw new InvalidDataException($"暗号化列 {schema}.{table}.{name} の列暗号化鍵メタデータを取得できません。");
            }
            columns.Add(new(schema,table,name,reader.GetString(3),checked((byte)reader.GetInt32(4)),reader.GetString(5),
                reader.GetString(6),reader.GetInt16(7),reader.GetByte(8),reader.GetByte(9),
                reader.IsDBNull(10)?null:reader.GetString(10),reader.GetBoolean(11)));
        }
        if(masterKeys.Count==0&&keys.Count==0&&columns.Count==0){return null;}
        return new(masterKeys.ToArray(),keys.Select(static key=>new SqlColumnEncryptionKey(key.Key,key.Value.ToArray())).ToArray(),columns.ToArray());
    }
}
