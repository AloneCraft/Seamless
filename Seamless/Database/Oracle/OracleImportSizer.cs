using System.Data.Common;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;

namespace Seamless.Database.Oracle;

/// <summary>Oracle の表の、行数と大きさを測る。接続は、開いた物を受け取る。</summary>
internal static class OracleImportSizer{
    /// <summary>表ごとの行数の目安。Oracle が最後に統計を取ったときの値で、まだ取っていない表は返さない。</summary>
    internal static async Task<IReadOnlyDictionary<(string Schema,string Table),long>> EstimateRowsAsync(DbConnection connection,string owner,CancellationToken token){
        var rows=new Dictionary<(string,string),long>();
        await using var command=connection.CreateCommand();
        command.CommandText="SELECT table_name,num_rows FROM all_tables WHERE owner=:owner AND num_rows IS NOT NULL";
        command.CommandTimeout=0;
        OracleCatalogReader.Bind(command,owner);
        await using var reader=await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while(await reader.ReadAsync(token).ConfigureAwait(false)){rows.Add((OracleCatalogReader.Schema,reader.GetString(0)),reader.GetInt64(1));}
        return rows;
    }
    /// <summary>表ごとに、行数と1行の大きさの上限を測る。鍵は <see cref="GeneratedTableBinding.ObjectName"/>。</summary>
    internal static async Task<IReadOnlyDictionary<string,SqlServerImportSizing>> MeasureTablesAsync(DbConnection connection,string owner,IEnumerable<GeneratedTableBinding> tables,Action<string>? measured,CancellationToken token){
        var result=new Dictionary<string,SqlServerImportSizing>(StringComparer.Ordinal);
        foreach(var table in tables){
            await using var command=connection.CreateCommand();
            command.CommandText=MeasureQuery(owner,table);
            command.CommandTimeout=0;
            await using var reader=await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            await reader.ReadAsync(token).ConfigureAwait(false);
            var (count,bytes)=(reader.GetInt64(0),reader.GetInt64(1));
            // 1件は、キーと行の両方を持つ。キーの無い表は、行の全部がキーになる。64 は、型の印などの分。
            result.Add(table.ObjectName,count==0?SqlServerImportSizer.Calculate(0,0):SqlServerImportSizer.Calculate(checked(bytes*2+64),count));
            measured?.Invoke(table.ObjectName);
        }
        return result;
    }
    // 文字は UTF-16 の1つを2バイト、バイト列は印の分を入れて1つを2バイトと数える。ほかの値は17バイト以下。
    private static string MeasureQuery(string owner,GeneratedTableBinding table)=>"SELECT COUNT(*),NVL(MAX("+string.Join("+",table.Columns.Select(static column=>{
        var name=OracleImportSource.Quote(column.SourceName);
        return column.IsSynthetic?"17":column.Type.Kind switch{
            // CHAR は、長さまで空白で埋めて持つ。
            DatabaseTypeKind.String when column.Type.SqlTypeName=="nchar"=>FormattableString.Invariant($"{column.Type.MaximumLength!.Value*2+17}"),
            DatabaseTypeKind.String when column.Type.MaximumLength is not null=>$"NVL(LENGTH2({name}),0)*2+17",
            DatabaseTypeKind.Binary when column.Type.MaximumLength is not null=>$"NVL(UTL_RAW.LENGTH({name}),0)*2+17",
            DatabaseTypeKind.String or DatabaseTypeKind.Binary=>$"NVL(DBMS_LOB.GETLENGTH({name}),0)*2+17",
            _=>"17"
        };
    }))+"),0) FROM "+OracleImportSource.Source(owner,table);
}
