using Microsoft.Data.SqlClient;
using Seamless.Database.Rdbms;
using System.Globalization;

namespace Seamless.Database.SqlServer;

internal static class SqlServerTableTypeCatalogReader{
    private const string Query="""
        SELECT t.type_table_object_id,SCHEMA_NAME(t.schema_id),t.name,t.is_memory_optimized,
            CAST(CASE WHEN EXISTS(SELECT 1 FROM sys.check_constraints k WHERE k.parent_object_id=t.type_table_object_id)
                THEN 1 ELSE 0 END AS bit),
            c.name,ct.name,SCHEMA_NAME(ct.schema_id),ct.is_user_defined,c.max_length,c.precision,c.scale,
            c.is_nullable,c.collation_name,c.is_computed,c.is_sparse,c.xml_collection_id,
            CONVERT(varchar(40),CONVERT(decimal(38,0),id.seed_value)),CONVERT(varchar(40),CONVERT(decimal(38,0),id.increment_value)),
            OBJECT_DEFINITION(c.default_object_id),ct.is_assembly_type
        FROM sys.table_types t JOIN sys.columns c ON c.object_id=t.type_table_object_id
        JOIN sys.types ct ON ct.user_type_id=c.user_type_id
        LEFT JOIN sys.identity_columns id ON id.object_id=c.object_id AND id.column_id=c.column_id
        WHERE t.is_user_defined=1 ORDER BY SCHEMA_NAME(t.schema_id),t.name,c.column_id;
        SELECT t.type_table_object_id,i.index_id,i.type,i.is_primary_key,i.is_unique,i.has_filter,
            c.name,ic.is_descending_key,ic.is_included_column,k.is_system_named,i.name,h.bucket_count
        FROM sys.table_types t JOIN sys.indexes i ON i.object_id=t.type_table_object_id AND i.index_id>0
        LEFT JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
        LEFT JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
        LEFT JOIN sys.key_constraints k ON k.parent_object_id=i.object_id AND k.unique_index_id=i.index_id
        LEFT JOIN sys.hash_indexes h ON h.object_id=i.object_id AND h.index_id=i.index_id
        WHERE t.is_user_defined=1 ORDER BY t.type_table_object_id,i.index_id,ic.key_ordinal;
        """;

    internal static async Task<SqlTableTypeDefinition[]> ReadAsync(SqlConnection connection,CancellationToken cancellationToken){
        await using var command=new SqlCommand(Query,connection);
        await using var reader=await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var types=new Dictionary<int,TableType>();
        while(await reader.ReadAsync(cancellationToken).ConfigureAwait(false)){
            var id=reader.GetInt32(0);
            if(!types.TryGetValue(id,out var table)){
                table=new(reader.GetString(1),reader.GetString(2),reader.GetBoolean(3));
                types.Add(id,table);
            }
            if(reader.GetBoolean(4)){table.UnsupportedReason??="CHECK 制約付きテーブル型";}
            if(reader.GetBoolean(14)||reader.GetBoolean(15)||reader.GetInt32(16)!=0||reader.GetBoolean(8)&&reader.GetBoolean(20)){
                table.UnsupportedReason??="計算列、SPARSE 列、型付き XML 列、または CLR ユーザー定義型の列";
            }
            if(table.UnsupportedReason is not null){continue;}
            var columnName=reader.GetString(5);
            var defaultValue=reader.IsDBNull(19)?null:SqlServerConstraintExpression.Parse(reader.GetString(19),check:false);
            if(!reader.IsDBNull(19)&&defaultValue is null){
                table.UnsupportedReason=$"列 {columnName} の既定値を型付き定義に変換できません。";
                continue;
            }
            table.Columns.Add(new(columnName,reader.GetString(6),reader.GetBoolean(8)?reader.GetString(7):null,
                reader.GetInt16(9),reader.GetByte(10),reader.GetByte(11),reader.GetBoolean(12),reader.IsDBNull(13)?null:reader.GetString(13),
                reader.IsDBNull(17)?null:reader.GetString(17),reader.IsDBNull(18)?null:reader.GetString(18),defaultValue));
        }
        if(!await reader.NextResultAsync(cancellationToken).ConfigureAwait(false)){throw new InvalidDataException("SQL Server did not return table type index metadata.");}
        while(await reader.ReadAsync(cancellationToken).ConfigureAwait(false)){
            var table=types[reader.GetInt32(0)];
            var kind=reader.GetByte(2);
            var unique=reader.GetBoolean(4);
            if((table.MemoryOptimized?kind is not (2 or 7):kind is not (1 or 2))||reader.GetBoolean(5)||reader.IsDBNull(6)||reader.GetBoolean(8)||
                unique&&(reader.IsDBNull(9)||!reader.GetBoolean(9))||kind==7&&reader.IsDBNull(11)){
                table.UnsupportedReason??="未対応の索引を持つテーブル型";
                continue;
            }
            var indexId=reader.GetInt32(1);
            if(!table.Indexes.TryGetValue(indexId,out var index)){
                index=new(kind,reader.GetBoolean(3),unique,unique?null:reader.GetString(10),
                    kind==7?Convert.ToInt64(reader.GetValue(11),CultureInfo.InvariantCulture):null);
                table.Indexes.Add(indexId,index);
            }
            index.Columns.Add(new(reader.GetString(6),reader.GetBoolean(7)));
        }
        return types.Values.Select(static table=>table.Build()).ToArray();
    }

    private sealed class TableType(string schema,string name,bool memoryOptimized){
        public bool MemoryOptimized=>memoryOptimized;
        public List<SqlTableTypeColumn> Columns{get;}=[];
        public Dictionary<int,TableTypeIndex> Indexes{get;}=[];
        public string? UnsupportedReason{get;set;}
        public SqlTableTypeDefinition Build(){
            if(this.UnsupportedReason is{} reason){return new(schema,name,null,reason);}
            return new(schema,name,new(memoryOptimized,this.Columns.ToArray(),this.Indexes.Values.Select(static index=>
                new SqlTableTypeIndex(index.Kind,index.PrimaryKey,index.Unique,index.Name,index.BucketCount,index.Columns.ToArray())).ToArray()));
        }
    }
    private sealed record TableTypeIndex(byte Kind,bool PrimaryKey,bool Unique,string? Name,long? BucketCount){
        public List<KeyColumnCatalog> Columns{get;}=[];
    }
}
