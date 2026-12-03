using Microsoft.Data.SqlClient;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal static class SqlServerAdditionalIndexReader{
    private const string Query="""
        SELECT SCHEMA_NAME(t.schema_id),t.name,i.name,i.type,i.is_unique,i.is_disabled,i.has_filter,i.filter_definition,
            c.name,ic.key_ordinal,ic.is_descending_key,ic.is_included_column,xi.secondary_type_desc,primary_xml.name,
            i.fill_factor,i.is_padded,i.ignore_dup_key,i.allow_row_locks,i.allow_page_locks,i.type_desc,
            xi.xml_index_type,
            CAST(CASE WHEN EXISTS(SELECT 1 FROM sys.partitions p WHERE p.object_id=i.object_id AND p.index_id=i.index_id AND p.partition_number>1)
                THEN 1 ELSE 0 END AS bit),
            ic.column_store_order_ordinal
        FROM sys.tables t JOIN sys.indexes i ON i.object_id=t.object_id
        LEFT JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id AND ic.column_id>0
        LEFT JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
        LEFT JOIN sys.xml_indexes xi ON xi.object_id=i.object_id AND xi.index_id=i.index_id
        LEFT JOIN sys.indexes primary_xml ON primary_xml.object_id=i.object_id AND primary_xml.index_id=xi.using_xml_index_id
        WHERE t.is_ms_shipped=0 AND t.is_memory_optimized=0 AND i.index_id>0 AND i.is_hypothetical=0 AND i.is_primary_key=0 AND i.is_unique_constraint=0
        ORDER BY SCHEMA_NAME(t.schema_id),t.name,i.index_id,ic.index_column_id;
        """;

    internal static async Task<Dictionary<(string Schema,string Table),SqlAdditionalIndex[]>> ReadAsync(
        SqlConnection connection,CancellationToken cancellationToken){
        await using var capability=new SqlCommand("SELECT COL_LENGTH(N'sys.index_columns',N'column_store_order_ordinal');",connection);
        var hasColumnstoreOrder=await capability.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not (null or DBNull);
        var query=hasColumnstoreOrder?Query:Query.Replace("ic.column_store_order_ordinal","CAST(0 AS tinyint)",StringComparison.Ordinal);
        await using var command=new SqlCommand(query,connection);
        await using var reader=await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var indexes=new Dictionary<(string Schema,string Table,string Name),IndexDefinition>();
        while(await reader.ReadAsync(cancellationToken).ConfigureAwait(false)){
            var key=(reader.GetString(0),reader.GetString(1),reader.GetString(2));
            if(!indexes.TryGetValue(key,out var index)){
                index=new((SqlAdditionalIndexKind)reader.GetByte(3),reader.GetBoolean(4),
                    reader.IsDBNull(12)?null:reader.GetString(12),reader.IsDBNull(13)?null:reader.GetString(13),
                    new(reader.GetByte(14),reader.GetBoolean(15),reader.GetBoolean(16),reader.GetBoolean(17),reader.GetBoolean(18)));
                indexes.Add(key,index);
                if(reader.GetBoolean(5)){index.UnsupportedReason="無効化された索引の状態を再現できない。";}
                else if(reader.GetBoolean(21)){index.UnsupportedReason="パーティション構成を持つ索引。";}
                else if(reader.GetBoolean(6)){index.UnsupportedReason="索引のフィルター式を C# の型付き定義で表現できない。";}
                else if(!Enum.IsDefined(index.Kind)){index.UnsupportedReason=$"未対応の索引の種類 {reader.GetString(19)}。";}
                else if(index.Kind==SqlAdditionalIndexKind.Xml&&!reader.IsDBNull(20)&&reader.GetByte(20)>1){index.UnsupportedReason="選択的 XML 索引。";}
            }
            if(!reader.IsDBNull(22)&&reader.GetByte(22)>0){index.UnsupportedReason??="並べ替え順を指定した列ストア索引。";}
            if(reader.IsDBNull(8)){continue;}
            var column=reader.GetString(8);
            if(index.Kind==SqlAdditionalIndexKind.Xml){index.XmlColumn??=column;}
            else if(index.Kind==SqlAdditionalIndexKind.ClusteredColumnstore){continue;}
            else if(reader.GetBoolean(11)){index.Included.Add(column);}
            else if(reader.GetByte(9) is var ordinal&&ordinal>0){index.Keys.Add((ordinal,new(column,reader.GetBoolean(10))));}
        }
        return indexes.Where(static entry=>!entry.Value.IsSimpleSecondaryIndex).GroupBy(static entry=>(entry.Key.Schema,entry.Key.Table)).ToDictionary(static group=>group.Key,static group=>
            group.Select(static entry=>entry.Value.Build(entry.Key.Name)).ToArray());
    }

    private sealed class IndexDefinition(SqlAdditionalIndexKind kind,bool unique,string? xmlKind,string? primaryXml,SqlIndexOptions options){
        internal SqlAdditionalIndexKind Kind=>kind;
        internal string? UnsupportedReason{get;set;}
        internal string? XmlColumn{get;set;}
        internal List<(int Ordinal,KeyColumnCatalog Column)> Keys{get;}=[];
        internal List<string> Included{get;}=[];
        internal bool IsSimpleSecondaryIndex=>kind==SqlAdditionalIndexKind.Nonclustered&&!unique&&this.UnsupportedReason is null&&
            this.Keys.Count==1&&!this.Keys[0].Column.IsDescending&&this.Included.Count==0&&
            options is {FillFactor:0,PadIndex:false,IgnoreDuplicateKeys:false,AllowRowLocks:true,AllowPageLocks:true};

        internal SqlAdditionalIndex Build(string name){
            if(this.UnsupportedReason is{} reason){return new(name,reason);}
            SqlSecondaryXmlIndexKind? secondaryXml=null;
            if(xmlKind is not null){
                if(primaryXml is null||!Enum.TryParse<SqlSecondaryXmlIndexKind>(xmlKind,ignoreCase:true,out var parsed)){
                    return new(name,"二次 XML 索引の種類または対応するプライマリ索引を取得できない。");
                }
                secondaryXml=parsed;
            }
            return new(name,null,new(kind,unique,this.Keys.OrderBy(static key=>key.Ordinal).Select(static key=>key.Column).ToArray(),
                this.Included.ToArray(),options,this.XmlColumn,secondaryXml,primaryXml));
        }
    }
}
