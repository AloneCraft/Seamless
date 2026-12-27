using Npgsql;
using Seamless.Database.PostgreSql;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;

namespace Seamless.Management.Server;

/// <summary>PostgreSQL との接続、取り込み、書き出し。</summary>
internal sealed class PostgreSqlVendor:ExternalVendor{
    internal override string Id=>"PostgreSql";
    internal override string Name=>"PostgreSQL";
    internal override DatabaseExporter Exporter{get;}=new PostgreSqlExporter();

    internal override ExternalEndpoint Resolve(ExternalConnectionRequest request,IExternalCredentialStore credentials){
        NpgsqlConnectionStringBuilder builder;
        var secure=false;
        try{
            builder=new(request.ConnectionString);
            // 書いてある指定だけを見る。Npgsql の初期値は、証明書を確かめない。
            secure=new System.Data.Common.DbConnectionStringBuilder{ConnectionString=request.ConnectionString}.Keys.Cast<string>()
                .Any(static key=>key.Replace(" ","",StringComparison.Ordinal).Equals("SslMode",StringComparison.OrdinalIgnoreCase));
        }catch(Exception error)when(error is ArgumentException or FormatException or KeyNotFoundException or InvalidCastException or NotSupportedException or OverflowException){
            throw new ManagementException("InvalidRequest","接続文字列を読めません: "+error.Message);
        }
        if(!string.IsNullOrEmpty(builder.Password)||!string.IsNullOrEmpty(builder.SslPassword)){throw new ManagementException("InvalidRequest","パスワードは接続文字列に入れず、パスワードの欄に入れてください。");}
        if(request.SavePassword){throw new ManagementException("InvalidRequest","PostgreSQL の接続のパスワードは保存しません。保存の指定を外してください。");}
        if(string.IsNullOrWhiteSpace(builder.Host)){throw new ManagementException("InvalidRequest","接続文字列にサーバー(Host)がありません。");}
        // 続けて開く接続が別のサーバーへ行くと、表の形と行が食い違う。
        if(builder.Host.Contains(',')){throw new ManagementException("InvalidRequest","サーバー(Host)は1つだけ指定してください。");}
        if(string.IsNullOrEmpty(builder.Username)){throw new ManagementException("InvalidRequest","接続文字列に利用者(Username)がありません。");}
        if(!secure){builder.SslMode=SslMode.VerifyFull;}
        var server=builder.Host+":"+builder.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var shown=new NpgsqlConnectionStringBuilder(builder.ConnectionString){Database=null}.ConnectionString;
        var credential="Seamless.Manager/PostgreSql/"+server+"/"+builder.Username;
        var password=request.Password??credentials.Read(credential)??throw new ManagementException("Credential","パスワードを入れてください(資格情報マネージャーに保存がありません)。");
        return new(new NpgsqlConnectionStringBuilder(builder.ConnectionString){Password=password}.ConnectionString,shown,credential,server,builder.Username);
    }
    private static NpgsqlConnection Connection(ExternalEndpoint endpoint,string? database,bool pooling=true){
        var builder=new NpgsqlConnectionStringBuilder(endpoint.ConnectionString){Pooling=pooling};
        // DB を選ぶ前は、指定された DB か、初めからある postgres につなぐ。
        builder.Database=database??builder.Database??"postgres";
        return new(builder.ConnectionString);
    }
    private static async Task<NpgsqlConnection> OpenAsync(ExternalEndpoint endpoint,string? database,CancellationToken token){
        var connection=Connection(endpoint,database);
        try{await connection.OpenAsync(token).ConfigureAwait(false);}
        catch{
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return connection;
    }

    internal override async Task<string[]> DatabasesAsync(ExternalEndpoint endpoint,CancellationToken token){
        await using var connection=await OpenAsync(endpoint,null,token).ConfigureAwait(false);
        await using var command=new NpgsqlCommand("SELECT datname::text FROM pg_catalog.pg_database WHERE datallowconn AND NOT datistemplate AND pg_catalog.has_database_privilege(oid,'CONNECT') ORDER BY datname",connection);
        await using var reader=await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var databases=new List<string>();
        while(await reader.ReadAsync(token).ConfigureAwait(false)){databases.Add(reader.GetString(0));}
        return [..databases];
    }
    internal override bool IsCancellation(Exception error)=>error is NpgsqlException;
    internal override string? Explain(Exception error)=>error switch{
        // 書き出しの失敗には、どの表か、どの定義かが、もう書いてある。
        InvalidDataException{InnerException:PostgresException}=>error.Message,
        PostgresException answer=>answer.SqlState switch{
            PostgresErrorCodes.InvalidPassword=>"PostgreSQL にログインできません。利用者の名前とパスワードを確かめてください。",
            PostgresErrorCodes.InvalidAuthorizationSpecification=>"PostgreSQL がこの接続を断りました。利用者の名前と、サーバーの pg_hba.conf がこの機械からの接続と暗号化の有無を許しているかを確かめてください: "+answer.MessageText,
            PostgresErrorCodes.InvalidCatalogName=>"DB を開けません。DB の名前を確かめてください。",
            PostgresErrorCodes.InsufficientPrivilege=>"PostgreSQL の権限が足りません。行ごとの権限で一部の行が見えない利用者では、取り込めません: "+answer.MessageText,
            PostgresErrorCodes.TooManyConnections=>"PostgreSQL の接続の数が上限に達しています。使っていない接続を閉じてから、もう一度行ってください。",
            PostgresErrorCodes.CannotConnectNow=>"PostgreSQL が起動中か停止中です。少し待ってから、もう一度行ってください。",
            PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled=>"PostgreSQL の処理が時間の上限で止まりました。ほかの処理が表を押さえていないかを確かめて、もう一度行ってください: "+answer.MessageText,
            var number=>$"PostgreSQL が失敗を返しました(番号 {number}): {answer.MessageText}"
        },
        NpgsqlException{InnerException:System.Security.Authentication.AuthenticationException}=>
            "PostgreSQL の証明書を確かめられません。サーバーの証明書を直すか、信頼できる相手なら、「通信の暗号化」で「暗号化し、証明書は確かめない」を選んでください。",
        // サーバーが暗号化を断ったときだけ、番号も内側の例外も無い。
        NpgsqlException{InnerException:null}when error.Message.Contains("SSL",StringComparison.Ordinal)=>
            "PostgreSQL が暗号化した通信を受け付けていません。サーバーの設定を直すか、同じ機械の中など暗号化の要らない相手なら、「通信の暗号化」で「暗号化しない」を選んでください。",
        NpgsqlException{InnerException:TimeoutException}=>"PostgreSQL の返事が時間内に来ませんでした。サーバーの名前と、ほかの処理で混んでいないかを確かめて、もう一度行ってください。",
        NpgsqlException{InnerException:System.Net.Sockets.SocketException or IOException}=>"PostgreSQL につながりません。サーバーの名前と番号(Port)、起動しているか、通信を受け付けているかを確かめてください。",
        NpgsqlException=>"PostgreSQL との通信に失敗しました: "+error.Message,
        _=>null
    };

    internal override async Task<DatabaseCatalog> ReadCatalogAsync(ExternalEndpoint endpoint,string database,Action<string>? phase,CancellationToken token){
        await using var connection=await OpenAsync(endpoint,database,token).ConfigureAwait(false);
        phase?.Invoke("表定義を確認");
        foreach(var statement in PostgreSqlCatalogReader.Begin){await Run(statement,token).ConfigureAwait(false);}
        var catalog=await PostgreSqlCatalogReader.ReadAsync(async (sql,cancel)=>(string)(await Run(sql,cancel).ConfigureAwait(false))!,token).ConfigureAwait(false);
        await Run("COMMIT",token).ConfigureAwait(false);
        return catalog;

        async Task<object?> Run(string sql,CancellationToken cancel){
            await using var command=new NpgsqlCommand(sql,connection){CommandTimeout=0};
            return await command.ExecuteScalarAsync(cancel).ConfigureAwait(false);
        }
    }
    internal override async Task<IReadOnlyDictionary<(string Schema,string Table),long>> EstimateRowsAsync(ExternalEndpoint endpoint,string database,CancellationToken token){
        await using var connection=await OpenAsync(endpoint,database,token).ConfigureAwait(false);
        return await PostgreSqlImportSizer.EstimateRowsAsync(connection,token).ConfigureAwait(false);
    }
    internal override async Task<IReadOnlyDictionary<string,SqlServerImportSizing>> MeasureTablesAsync(ExternalEndpoint endpoint,string database,IReadOnlyList<GeneratedTableBinding> tables,
        Action<string>? measured,CancellationToken token){
        await using var connection=await OpenAsync(endpoint,database,token).ConfigureAwait(false);
        return await PostgreSqlImportSizer.MeasureTablesAsync(connection,tables,measured,token).ConfigureAwait(false);
    }
    // 写した行は接続専用の一時表に置くので、そのときは接続を使い回さない。
    internal override IExternalImportSource OpenRows(ExternalEndpoint endpoint,string database,IReadOnlyList<GeneratedTableBinding> tables,bool capture,CancellationToken token)=>
        new PostgreSqlImportSource(Connection(endpoint,database,pooling:!capture),tables,capture,token);

    internal override async Task<IReadOnlyList<string>> CheckDestinationAsync(ExternalEndpoint endpoint,string database,DatabaseExportPlan? plan,CancellationToken token){
        await using var connection=await OpenAsync(endpoint,null,token).ConfigureAwait(false);
        var problems=new List<string>();
        if(connection.PostgreSqlVersion.Major<PostgreSqlExporter.MinimumVersion){problems.Add(PostgreSqlExporter.VersionProblem(connection.PostgreSqlVersion.Major));}
        await using var command=new NpgsqlCommand("SELECT EXISTS(SELECT FROM pg_catalog.pg_database WHERE datname=$1),EXISTS(SELECT FROM pg_catalog.pg_roles WHERE rolname=current_user AND (rolsuper OR rolcreatedb))",connection){Parameters={new(){Value=database}}};
        await using var reader=await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        await reader.ReadAsync(token).ConfigureAwait(false);
        if(reader.GetBoolean(0)){problems.Add("出力先に同じ名前のDBがあります。別の名前を指定してください。");}
        if(!reader.GetBoolean(1)){problems.Add("この利用者には、出力先に新しい DB を作る権限(CREATEDB)がありません。");}
        return problems;
    }
}
