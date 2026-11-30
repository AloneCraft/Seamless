using System.Globalization;
using Microsoft.Data.SqlClient;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal static class SqlServerFullTextCatalog{
    internal static async Task<SqlFullTextCatalog?> ReadAsync(SqlConnection connection,CancellationToken token){
        const string query="""
            SELECT name,is_default,is_accent_sensitivity_on,USER_NAME(principal_id)
            FROM sys.fulltext_catalogs ORDER BY name;
            SELECT s.name,o.name,c.name,k.name,f.change_tracking_state_desc,f.is_enabled,f.stoplist_id,sl.name,
                   CASE WHEN f.property_list_id IS NOT NULL THEN COALESCE(p.name,N'（名前を取得できません）') END,
                   g.name,CONVERT(bit,CASE WHEN o.type='V' THEN 1 ELSE 0 END),col.name,CONVERT(int,ic.language_id),tc.name,CONVERT(bit,ic.statistical_semantics),
                   CAST(NULL AS int) AS index_version
            FROM sys.fulltext_indexes f
            JOIN sys.objects o ON o.object_id=f.object_id JOIN sys.schemas s ON s.schema_id=o.schema_id
            JOIN sys.fulltext_catalogs c ON c.fulltext_catalog_id=f.fulltext_catalog_id
            JOIN sys.indexes k ON k.object_id=f.object_id AND k.index_id=f.unique_index_id
            JOIN sys.fulltext_index_columns ic ON ic.object_id=f.object_id
            JOIN sys.columns col ON col.object_id=ic.object_id AND col.column_id=ic.column_id
            LEFT JOIN sys.columns tc ON tc.object_id=ic.object_id AND tc.column_id=ic.type_column_id
            LEFT JOIN sys.fulltext_stoplists sl ON sl.stoplist_id=f.stoplist_id
            LEFT JOIN sys.registered_search_property_lists p ON p.property_list_id=f.property_list_id
            LEFT JOIN sys.filegroups g ON g.data_space_id=f.data_space_id
            ORDER BY s.name,o.name,ic.column_id;
            """;
        await using var command=new SqlCommand("SELECT CONVERT(int,value) FROM sys.database_scoped_configurations WHERE name='FULLTEXT_INDEX_VERSION';",connection);
        var version=await command.ExecuteScalarAsync(token).ConfigureAwait(false) as int?;
        command.CommandText=query;
        if(version is not null){command.CommandText=query.Replace("CAST(NULL AS int) AS index_version","f.index_version",StringComparison.Ordinal);}
        await using var reader=await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var catalogs=new List<SqlFullTextCatalogDefinition>();
        string? Text(int ordinal)=>reader.IsDBNull(ordinal)?null:reader.GetString(ordinal);
        while(await reader.ReadAsync(token).ConfigureAwait(false)){
            catalogs.Add(new(reader.GetString(0),reader.GetBoolean(1),reader.GetBoolean(2),Text(3)));
        }
        await reader.NextResultAsync(token).ConfigureAwait(false);
        var indexes=new Dictionary<(string Schema,string Table),(SqlFullTextIndex Index,List<SqlFullTextColumn> Columns)>();
        while(await reader.ReadAsync(token).ConfigureAwait(false)){
            var key=(reader.GetString(0),reader.GetString(1));
            if(!indexes.TryGetValue(key,out var entry)){
                entry=(new(key.Item1,key.Item2,reader.GetString(2),reader.GetString(3),reader.GetString(4),reader.GetBoolean(5),
                    reader.IsDBNull(6)?null:reader.GetInt32(6),Text(7),Text(8),Text(9),reader.GetBoolean(10),[],reader.IsDBNull(15)?null:reader.GetInt32(15)),[]);
                indexes.Add(key,entry);
            }
            entry.Columns.Add(new(reader.GetString(11),reader.GetInt32(12),Text(13),reader.GetBoolean(14)));
        }
        if(catalogs.Count==0&&indexes.Count==0){return null;}
        return new(catalogs.ToArray(),indexes.Values.Select(static entry=>entry.Index with{Columns=entry.Columns.ToArray()}).ToArray(),version);
    }

    internal static (string[] Statements,CompatibilityIssue[] Issues) Script(SqlFullTextCatalog? fullText){
        if(fullText is null){return ([],[]);}
        var statements=new List<string>();var issues=new List<CompatibilityIssue>();
        var restored=new HashSet<string>(StringComparer.Ordinal);
        foreach(var catalog in fullText.Catalogs){
            if(catalog.Owner is not(null or "dbo")){
                issues.Add(Issue("",catalog.Name,$"全文カタログの所有者 {catalog.Owner} の復元が必要です。"));continue;
            }
            var accent=catalog.AccentSensitive?"ON":"OFF";
            var isDefault=catalog.IsDefault?" AS DEFAULT":"";
            statements.Add($"CREATE FULLTEXT CATALOG {Quote(catalog.Name)} WITH ACCENT_SENSITIVITY = {accent}{isDefault} AUTHORIZATION [dbo];");
            restored.Add(catalog.Name);
        }
        int? currentVersion=null;
        foreach(var index in fullText.Indexes){
            if(!restored.Contains(index.Catalog)||index.IsView||index.StopListId is >0||index.PropertyList is not null
                ||index.Filegroup is not(null or "PRIMARY")||index.Tracking is not("AUTO" or "MANUAL" or "OFF")||index.Columns.Length==0||index.IndexVersion is not(null or 1 or 2)){
                issues.Add(Issue(index.Schema,index.Table,"全文索引に、復元できないカタログ・索引付きビュー・独自ストップリスト・検索プロパティリスト・ファイルグループまたは索引設定があります。"));
                continue;
            }
            var table=Quote(index.Schema)+"."+Quote(index.Table);
            var location=Quote(index.Catalog);
            if(index.Filegroup is{}group){location=$"({location}, FILEGROUP {Quote(group)})";}
            var stopList=index.StopListId is null?"OFF":"SYSTEM";
            if(index.IndexVersion is{}version&&currentVersion!=version){statements.Add(SetVersion(version));currentVersion=version;}
            statements.Add($"CREATE FULLTEXT INDEX ON {table} ({string.Join(", ",index.Columns.Select(Column))}) KEY INDEX {Quote(index.KeyIndex)} ON {location} WITH (CHANGE_TRACKING = {index.Tracking}, STOPLIST = {stopList});");
            if(!index.Enabled){statements.Add($"ALTER FULLTEXT INDEX ON {table} DISABLE;");}
        }
        if(fullText.DefaultIndexVersion is 1 or 2&&currentVersion!=fullText.DefaultIndexVersion){statements.Add(SetVersion(fullText.DefaultIndexVersion.Value));}
        return (statements.ToArray(),issues.ToArray());
    }

    internal static CompatibilityIssue Issue(string schema,string name,string detail)=>new(CompatibilityObjectKind.Constraint,schema,name,null,"FULLTEXT_RESTORE",detail,[]);
    private static string Quote(string name)=>SqlServerSchemaScript.Quote(name);
    private static string SetVersion(int version){
        var value=version.ToString(CultureInfo.InvariantCulture);
        var sql=$"IF EXISTS (SELECT 1 FROM sys.database_scoped_configurations WHERE name=N'FULLTEXT_INDEX_VERSION') EXEC(N'ALTER DATABASE SCOPED CONFIGURATION SET FULLTEXT_INDEX_VERSION = {value};');";
        if(version==2){sql+=" ELSE THROW 50000, N'This database requires full-text index version 2.', 1;";}
        return sql;
    }
    private static string Column(SqlFullTextColumn column){
        var type=column.TypeColumn is null?"":$" TYPE COLUMN {Quote(column.TypeColumn)}";
        var semantics=column.StatisticalSemantics?" STATISTICAL_SEMANTICS":"";
        return $"{Quote(column.Name)}{type} LANGUAGE {column.Language.ToString(CultureInfo.InvariantCulture)}{semantics}";
    }
}
