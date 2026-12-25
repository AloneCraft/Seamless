using System.Data.Common;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;

namespace Seamless.Database.MySql;

/// <summary>MySQL の表の、行数と大きさを測る。接続は、開いた物を受け取る。</summary>
internal static class MySqlImportSizer{
    /// <summary>表ごとの行数の目安。InnoDB が一部の行を見て決めた値。</summary>
    internal static async Task<IReadOnlyDictionary<(string Schema,string Table),long>> EstimateRowsAsync(DbConnection connection,CancellationToken token){
        await SetAsync(connection,token).ConfigureAwait(false);
        var rows=new Dictionary<(string,string),long>();
        await using var command=connection.CreateCommand();
        command.CommandTimeout=0;
        command.CommandText="SELECT TABLE_NAME,CAST(TABLE_ROWS AS SIGNED) FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_TYPE='BASE TABLE' AND TABLE_ROWS IS NOT NULL";
        await using var reader=await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while(await reader.ReadAsync(token).ConfigureAwait(false)){rows.Add((MySqlCatalogReader.Schema,reader.GetString(0)),reader.GetInt64(1));}
        return rows;
    }
    /// <summary>表ごとに、行数と1行の大きさの上限を測る。鍵は <see cref="GeneratedTableBinding.ObjectName"/>。</summary>
    internal static async Task<IReadOnlyDictionary<string,SqlServerImportSizing>> MeasureTablesAsync(DbConnection connection,IEnumerable<GeneratedTableBinding> tables,Action<string>? measured,CancellationToken token){
        await SetAsync(connection,token).ConfigureAwait(false);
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
    private static async Task SetAsync(DbConnection connection,CancellationToken token){
        foreach(var statement in MySqlCatalogReader.Settings){
            await using var command=connection.CreateCommand();
            command.CommandText=statement;
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }
    // 文字は、どの文字コードでも1バイトが UTF-16 の2バイト以下になり、バイト列は1バイトごとに印が付く。どちらも2倍で足りる。ほかの値は17バイト以下。
    private static string MeasureQuery(GeneratedTableBinding table)=>"SELECT COUNT(*),CAST(COALESCE(MAX("
        +string.Join("+",table.Columns.Select(static column=>column.Type.Kind is DatabaseTypeKind.String or DatabaseTypeKind.Binary&&!column.IsSynthetic
            ?"COALESCE(LENGTH("+MySqlImportSource.Quote(column.SourceName)+"),0)*2+17":"17"))+"),0) AS SIGNED) FROM "+MySqlImportSource.Source(table);
}
