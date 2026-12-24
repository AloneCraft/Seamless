using Microsoft.Data.SqlClient;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;

namespace Seamless.Management.Server;

internal sealed class SqlServerVendor:ExternalVendor{
    internal override string Id=>"SqlServer";
    internal override string Name=>"SQL Server";
    internal override DatabaseExporter Exporter{get;}=new SqlServerExporter();

    internal override ExternalEndpoint Resolve(ExternalConnectionRequest request,IExternalCredentialStore credentials){
        SqlConnectionStringBuilder builder;
        try{builder=new(request.ConnectionString);}catch(Exception error) when(error is ArgumentException or FormatException or KeyNotFoundException){throw new ManagementException("InvalidRequest","接続文字列を読めません: "+error.Message);}
        if(builder.Password.Length>0){throw new ManagementException("InvalidRequest","パスワードは接続文字列に入れず、パスワードの欄に入れてください。");}
        if(string.IsNullOrWhiteSpace(builder.DataSource)){throw new ManagementException("InvalidRequest","接続文字列にサーバー(Server)がありません。");}
        var shown=new SqlConnectionStringBuilder(builder.ConnectionString){InitialCatalog="master"}.ConnectionString;
        if(builder.IntegratedSecurity){return new(builder.ConnectionString,shown,"",builder.DataSource,null);}
        if(string.IsNullOrEmpty(builder.UserID)){throw new ManagementException("InvalidRequest","接続文字列に利用者(User ID)がないか、Windows 認証(Integrated Security=True)を指定してください。");}
        var credential="Seamless.Manager/SqlServer/"+builder.DataSource+"/"+builder.UserID;
        var password=request.Password??credentials.Read(credential)??throw new ManagementException("Credential","パスワードを入れてください(資格情報マネージャーに保存がありません)。");
        var withPassword=new SqlConnectionStringBuilder(builder.ConnectionString){Password=password};
        return new(withPassword.ConnectionString,shown,credential,builder.DataSource,builder.UserID);
    }
    private static string Open(ExternalEndpoint endpoint,string database)=>new SqlConnectionStringBuilder(endpoint.ConnectionString){InitialCatalog=database}.ConnectionString;

    internal override async Task<string[]> DatabasesAsync(ExternalEndpoint endpoint,CancellationToken token){
        await using var sql=new SqlConnection(Open(endpoint,"master"));
        await sql.OpenAsync(token).ConfigureAwait(false);
        var databases=new List<string>();
        await using var command=new SqlCommand("SELECT name FROM sys.databases WHERE database_id>4 AND state=0 AND HAS_DBACCESS(name)=1 ORDER BY name;",sql);
        await using var reader=await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while(await reader.ReadAsync(token).ConfigureAwait(false)){databases.Add(reader.GetString(0));}
        return databases.ToArray();
    }
    // コマンドの取消は、取消を要求していても SqlException で返る場合がある。
    internal override bool IsCancellation(Exception error)=>error is SqlException;

    internal override Task<DatabaseCatalog> ReadCatalogAsync(ExternalEndpoint endpoint,string database,Action<string>? phase,CancellationToken token)=>
        new SqlServerCatalogReader(Open(endpoint,database)).ReadForTransferAsync(token,phase);
    internal override async Task<IReadOnlyDictionary<(string Schema,string Table),long>> EstimateRowsAsync(ExternalEndpoint endpoint,string database,CancellationToken token){
        var rows=new Dictionary<(string,string),long>();
        await using var sql=new SqlConnection(Open(endpoint,database));
        await sql.OpenAsync(token).ConfigureAwait(false);
        await using var command=new SqlCommand("SELECT s.name,o.name,SUM(p.rows) FROM sys.objects AS o INNER JOIN sys.schemas AS s ON s.schema_id=o.schema_id INNER JOIN sys.partitions AS p ON p.object_id=o.object_id AND p.index_id IN (0,1) WHERE o.type='U' GROUP BY s.name,o.name;",sql);
        await using var reader=await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while(await reader.ReadAsync(token).ConfigureAwait(false)){rows[(reader.GetString(0),reader.GetString(1))]=reader.GetInt64(2);}
        return rows;
    }
    internal override Task<IReadOnlyDictionary<string,SqlServerImportSizing>> MeasureTablesAsync(ExternalEndpoint endpoint,string database,IReadOnlyList<GeneratedTableBinding> tables,
        Action<string>? measured,CancellationToken token)=>SqlServerImportSizer.MeasureTablesAsync(Open(endpoint,database),tables,measured,token);
    internal override IExternalImportSource OpenRows(ExternalEndpoint endpoint,string database,IReadOnlyList<GeneratedTableBinding> tables,bool capture,CancellationToken token){
        var settings=new SqlConnectionStringBuilder(Open(endpoint,database));
        // 写した行は接続専用の一時表に置くので、接続を使い回さない。
        if(capture){settings.Pooling=false;}
        return new SqlServerImportSource(settings.ConnectionString,tables,consistentRead:true,cancellationToken:token);
    }

    internal override async Task<IReadOnlyList<string>> CheckDestinationAsync(ExternalEndpoint endpoint,string database,DatabaseExportPlan? plan,CancellationToken token){
        var problems=new List<string>();
        await using var sql=new SqlConnection(Open(endpoint,"master"));
        await sql.OpenAsync(token).ConfigureAwait(false);
        await using var query=new SqlCommand("SELECT DB_ID(@name);",sql);
        query.Parameters.AddWithValue("@name",database);
        if(await query.ExecuteScalarAsync(token).ConfigureAwait(false) is not null and not DBNull){
            problems.Add("出力先に同じ名前のDBがあります。別の名前を指定してください。");
        }
        if(plan is SqlServerExportPlan{NeedsFullText:true}){
            await using var fullText=new SqlCommand("SELECT CONVERT(int,FULLTEXTSERVICEPROPERTY('IsFullTextInstalled'));",sql);
            if(await fullText.ExecuteScalarAsync(token).ConfigureAwait(false) is not 1){problems.Add("出力先のSQL Serverで全文検索を利用できません。");}
        }
        return problems;
    }
}
