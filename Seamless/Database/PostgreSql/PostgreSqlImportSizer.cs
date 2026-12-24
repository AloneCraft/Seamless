using System.Data.Common;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;

namespace Seamless.Database.PostgreSql;

/// <summary>PostgreSQL の表の、行数と大きさを測る。接続は、開いた物を受け取る。</summary>
internal static class PostgreSqlImportSizer{
    // 分割表は、分けた先の数だけを足す。親も、分けた先の合計を持つことがある。まだ数えていない表(-1)は、目安に出さない。
    private const string EstimateQuery="""
        SELECT n.nspname::text,c.relname::text,sum(GREATEST(p.reltuples,0))::bigint
        FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
            JOIN pg_catalog.pg_class p ON c.relkind='r' AND p.oid=c.oid OR c.relkind='p' AND p.oid IN(SELECT t.relid FROM pg_catalog.pg_partition_tree(c.oid) t WHERE t.isleaf)
        WHERE c.relkind IN('r','p') AND NOT c.relispartition AND n.nspname<>'information_schema' AND n.nspname !~ '^pg_'
        GROUP BY n.nspname,c.relname HAVING max(p.reltuples)>=0
        """;
    /// <summary>表ごとの行数の目安。PostgreSQL が最後に数えたときの値で、数えたことの無い表は入らない。</summary>
    internal static async Task<IReadOnlyDictionary<(string Schema,string Table),long>> EstimateRowsAsync(DbConnection connection,CancellationToken token){
        var rows=new Dictionary<(string,string),long>();
        await using var command=connection.CreateCommand();
        command.CommandText=EstimateQuery;
        await using var reader=await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while(await reader.ReadAsync(token).ConfigureAwait(false)){rows.Add((reader.GetString(0),reader.GetString(1)),reader.GetInt64(2));}
        return rows;
    }
    /// <summary>表ごとに、行数と1行の大きさの上限を測る。鍵は <see cref="GeneratedTableBinding.ObjectName"/>。</summary>
    internal static async Task<IReadOnlyDictionary<string,SqlServerImportSizing>> MeasureTablesAsync(DbConnection connection,IEnumerable<GeneratedTableBinding> tables,Action<string>? measured,CancellationToken token){
        var result=new Dictionary<string,SqlServerImportSizing>(StringComparer.Ordinal);
        foreach(var table in tables){
            await using var command=connection.CreateCommand();
            command.CommandTimeout=0;
            command.CommandText=MeasureQuery(table);
            await using var reader=await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            await reader.ReadAsync(token).ConfigureAwait(false);
            var (count,bytes)=(reader.GetInt64(0),reader.GetInt64(1));
            // 1件は、キーと行の両方を持つ。キーの無い表は、行の全部がキーになる。64 は、型の印などの分。
            result.Add(table.ObjectName,count==0?SqlServerImportSizer.Calculate(0,0):SqlServerImportSizer.Calculate(checked(bytes*2+64),count));
            measured?.Invoke(table.ObjectName);
        }
        return result;
    }
    // 文字は UTF-8 の1バイトが UTF-16 の2バイト以下になり、バイト列は1バイトごとに印が付く。どちらも2倍で足りる。ほかの値は17バイト以下。
    private static string MeasureQuery(GeneratedTableBinding table)=>"SELECT count(*),COALESCE(max("
        +string.Join("+",table.Columns.Select(static column=>column.Type.Kind is DatabaseTypeKind.String or DatabaseTypeKind.Binary&&!column.IsSynthetic
            ?"COALESCE(octet_length("+PostgreSqlImportSource.Quote(column.SourceName)+"),0)::bigint*2+17":"17::bigint"))+"),0)::bigint FROM "+PostgreSqlImportSource.Source(table);
}
