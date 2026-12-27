using System.Data.Common;
using System.Globalization;
using MySqlConnector;
using Seamless.Database.MySql;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;

namespace Seamless.Management.Server;

/// <summary>MySQL との接続、取り込み、書き出し。</summary>
internal sealed class MySqlVendor:ExternalVendor{
    internal override string Id=>"MySql";
    internal override string Name=>"MySQL";
    internal override DatabaseExporter Exporter{get;}=new MySqlDatabaseExporter(static async (text,token)=>await OpenAsync(text,null,token).ConfigureAwait(false));

    internal override ExternalEndpoint Resolve(ExternalConnectionRequest request,IExternalCredentialStore credentials){
        if(request.SavePassword){throw new ManagementException("InvalidRequest","接続のパスワードは保存しません。保存の指定を外して、つなぐたびに入れてください。");}
        MySqlConnectionStringBuilder builder;
        try{builder=new(request.ConnectionString);}
        catch(Exception error)when(error is ArgumentException or FormatException or InvalidCastException or OverflowException){
            throw new ManagementException("InvalidRequest","接続文字列を読めません: "+error.Message);
        }
        if(!string.IsNullOrEmpty(builder.Password)||!string.IsNullOrEmpty(builder.CertificatePassword)){throw new ManagementException("InvalidRequest","パスワードは接続文字列に入れず、パスワードの欄に入れてください。");}
        if(string.IsNullOrWhiteSpace(builder.Server)){throw new ManagementException("InvalidRequest","接続文字列にサーバー(Server)がありません。");}
        // 続けて開く接続が別のサーバーへ行くと、表の形と行が食い違う。
        if(builder.Server.Contains(',')){throw new ManagementException("InvalidRequest","サーバー(Server)は1つだけ指定してください。");}
        if(builder.Port is 0 or>65535){throw new ManagementException("InvalidRequest","サーバーの番号(Port)は 1 から 65535 までです。");}
        if(string.IsNullOrEmpty(builder.UserID)){throw new ManagementException("InvalidRequest","接続文字列に利用者(User ID)がありません。");}
        // 書いてなければ、証明書まで確かめる。部品の初期値は、暗号化できないと、黙って暗号化なしでつなぐ。
        if(!builder.ContainsKey("SslMode")){builder.SslMode=MySqlSslMode.VerifyFull;}
        var server=builder.Server+":"+builder.Port.ToString(CultureInfo.InvariantCulture);
        var shown=new MySqlConnectionStringBuilder(builder.ConnectionString);
        shown.Remove("Database");
        var credential="Seamless.Manager/MySql/"+server+"/"+builder.UserID;
        // 前の版で保存した物があっても、読まない。
        var password=request.Password??throw new ManagementException("Credential","パスワードを入れてください。パスワードは保存しません。");
        return new(new MySqlConnectionStringBuilder(builder.ConnectionString){Password=password}.ConnectionString,shown.ConnectionString,credential,server,builder.UserID);
    }
    private static MySqlConnection Connection(string text,string? database){
        // binary(16) を GUID にしない。前の仕事の設定が残った接続を使わない。書き出す手続きの中の @名前 を、渡し忘れた値と見なさない。
        var builder=new MySqlConnectionStringBuilder(text){GuidFormat=MySqlGuidFormat.None,Pooling=false,AllowUserVariables=true};
        if(database is not null){builder.Database=database;}
        return new(builder.ConnectionString);
    }
    private static async Task<MySqlConnection> OpenAsync(string text,string? database,CancellationToken token){
        var connection=Connection(text,database);
        try{await connection.OpenAsync(token).ConfigureAwait(false);}
        catch{
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return connection;
    }

    internal override async Task<string[]> DatabasesAsync(ExternalEndpoint endpoint,CancellationToken token){
        await using var connection=await OpenAsync(endpoint.ConnectionString,null,token).ConfigureAwait(false);
        await using var command=new MySqlCommand("SELECT SCHEMA_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME NOT IN('information_schema','mysql','performance_schema','sys') ORDER BY SCHEMA_NAME",connection);
        await using var reader=await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var databases=new List<string>();
        while(await reader.ReadAsync(token).ConfigureAwait(false)){databases.Add(reader.GetString(0));}
        return [..databases];
    }
    internal override bool IsCancellation(Exception error)=>error is MySqlException;
    internal override string? Explain(Exception error)=>error switch{
        // 書き出しの失敗。どの表か、作りかけの DB が残ったかは、外側の文にある。
        InvalidDataException{InnerException:OperationCanceledException}=>error.Message+" 取り消されました。",
        InvalidDataException{InnerException:{} inner} when this.Explain(inner) is{} reason=>error.Message+" "+reason,
        MySqlException answer=>Explain(answer),
        _=>null
    };
    private static string Explain(MySqlException error)=>error.ErrorCode switch{
        MySqlErrorCode.AccessDenied=>"MySQL にログインできません。利用者の名前とパスワード、この機械からの接続を許しているかを確かめてください。",
        // 1862、3118、下の 1227 は、部品に名前が無い。
        (MySqlErrorCode)1862=>"この利用者のパスワードは、期限が切れています。MySQL で新しいパスワードに変えてから、もう一度行ってください。",
        (MySqlErrorCode)3118=>"この利用者は、MySQL で使えないように止められています。",
        MySqlErrorCode.UnknownDatabase=>"DB を開けません。DB の名前を確かめてください。",
        // 権限の無い利用者には、DB が無いときも同じ番号が返る。
        MySqlErrorCode.DatabaseAccessDenied=>"DB を開くか作る権限がありません。DB の名前と、利用者の権限を確かめてください: "+error.Message,
        MySqlErrorCode.TableAccessDenied or MySqlErrorCode.ColumnAccessDenied or (MySqlErrorCode)1227=>"MySQL の権限が足りません: "+error.Message,
        MySqlErrorCode.BinLogCreateRoutineNeedSuper=>"この利用者は、MySQL に関数とトリガーを作れません。サーバーの管理者に、log_bin_trust_function_creators を 1 にしてもらうか、SUPER の権限のある利用者で行ってください。",
        MySqlErrorCode.ConnectionCountError or MySqlErrorCode.TooManyUserConnections or MySqlErrorCode.UserLimitReached=>"MySQL の接続の数が上限に達しています。使っていない接続を閉じてから、もう一度行ってください。",
        MySqlErrorCode.LockWaitTimeout or MySqlErrorCode.QueryTimeout or MySqlErrorCode.QueryInterrupted=>"MySQL の処理が途中で止まりました。ほかの処理が表を押さえていないかを確かめて、もう一度行ってください: "+error.Message,
        MySqlErrorCode.UnableToConnectToHost when error.InnerException is System.Security.Authentication.AuthenticationException=>
            "MySQL の証明書を確かめられません。サーバーの証明書を直すか、信頼できる相手なら、「通信の暗号化」で「暗号化し、証明書は確かめない」を選んでください。",
        MySqlErrorCode.UnableToConnectToHost when error.Message.Contains("SSL",StringComparison.Ordinal)=>
            "MySQL が暗号化した通信を受け付けていません。サーバーの設定を直すか、同じ機械の中など暗号化の要らない相手なら、「通信の暗号化」で「暗号化しない」を選んでください。",
        // 通信がつながる前の時間切れには、中の例外が付かない。
        MySqlErrorCode.UnableToConnectToHost when error.InnerException is MySqlException{ErrorCode:MySqlErrorCode.CommandTimeoutExpired}||error.Message.StartsWith("Connect Timeout expired",StringComparison.Ordinal)=>
            "MySQL の返事が時間内に来ませんでした。サーバーの名前と、ほかの処理で混んでいないかを確かめて、もう一度行ってください。",
        MySqlErrorCode.UnableToConnectToHost=>"MySQL につながりません。サーバーの名前と番号(Port)、起動しているか、通信を受け付けているかを確かめてください。",
        _ when string.IsNullOrEmpty(error.SqlState)=>"MySQL との通信に失敗しました: "+error.Message,
        var number=>$"MySQL が失敗を返しました(番号 {(int)number}): {error.Message}"
    };

    internal override async Task<DatabaseCatalog> ReadCatalogAsync(ExternalEndpoint endpoint,string database,Action<string>? phase,CancellationToken token){
        await using var connection=await OpenAsync(endpoint.ConnectionString,database,token).ConfigureAwait(false);
        phase?.Invoke("表定義を確認");
        foreach(var statement in MySqlCatalogReader.Settings){await Run(statement,token).ConfigureAwait(false);}
        try{return await MySqlCatalogReader.ReadAsync(async (sql,cancel)=>await Read(sql,cancel).ConfigureAwait(false),token).ConfigureAwait(false);}
        catch(Exception error)when(error is NotSupportedException or InvalidDataException){throw new ManagementException("Unsupported",error.Message);}

        async Task Run(string sql,CancellationToken cancel){
            await using var command=new MySqlCommand(sql,connection){CommandTimeout=0};
            await command.ExecuteNonQueryAsync(cancel).ConfigureAwait(false);
        }
        async Task<string> Read(string sql,CancellationToken cancel){
            await using var command=new MySqlCommand(sql,connection){CommandTimeout=0};
            return await MySqlCatalogReader.ReadTextAsync(command,cancel).ConfigureAwait(false);
        }
    }
    internal override async Task<IReadOnlyDictionary<(string Schema,string Table),long>> EstimateRowsAsync(ExternalEndpoint endpoint,string database,CancellationToken token){
        await using var connection=await OpenAsync(endpoint.ConnectionString,database,token).ConfigureAwait(false);
        return await MySqlImportSizer.EstimateRowsAsync(connection,token).ConfigureAwait(false);
    }
    internal override async Task<IReadOnlyDictionary<string,SqlServerImportSizing>> MeasureTablesAsync(ExternalEndpoint endpoint,string database,IReadOnlyList<GeneratedTableBinding> tables,
        Action<string>? measured,CancellationToken token){
        await using var connection=await OpenAsync(endpoint.ConnectionString,database,token).ConfigureAwait(false);
        return await MySqlImportSizer.MeasureTablesAsync(connection,tables,measured,token).ConfigureAwait(false);
    }
    internal override IExternalImportSource OpenRows(ExternalEndpoint endpoint,string database,IReadOnlyList<GeneratedTableBinding> tables,bool capture,CancellationToken token)=>
        new MySqlImportSource(Connection(endpoint.ConnectionString,database),tables,capture,token);

    internal override async Task<IReadOnlyList<string>> CheckDestinationAsync(ExternalEndpoint endpoint,string database,DatabaseExportPlan? plan,CancellationToken token){
        await using var connection=await OpenAsync(endpoint.ConnectionString,null,token).ConfigureAwait(false);
        var problems=new List<string>();
        if(MySqlDatabaseExporter.VersionProblem(connection.ServerVersion) is{} old){problems.Add(old);}
        if(await MySqlDatabaseExporter.ExistsAsync(connection,database,token).ConfigureAwait(false)){problems.Add("出力先に同じ名前のDBがあります。別の名前を指定してください。");}
        return problems;
    }
}
