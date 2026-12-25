using System.Globalization;
using System.Text.RegularExpressions;
using Oracle.ManagedDataAccess.Client;
using Seamless.Database.Oracle;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;

namespace Seamless.Management.Server;

/// <summary>Oracle との接続と書き出し。取り込みは、まだ作っていない。</summary>
internal sealed partial class OracleVendor:ExternalVendor{
    internal override string Id=>"Oracle";
    internal override string Name=>"Oracle";
    internal override DatabaseExporter Exporter{get;}=new OracleExporter(static async (connection,token)=>await OpenAsync(connection,token).ConfigureAwait(false));

    internal override ExternalEndpoint Resolve(ExternalConnectionRequest request,IExternalCredentialStore credentials){
        OracleConnectionStringBuilder builder;
        bool encrypted;
        try{(builder,encrypted)=Read(request.ConnectionString);}catch(Exception error)when(error is OracleException or ArgumentException or FormatException or InvalidCastException or OverflowException){
            throw new ManagementException("InvalidRequest","接続文字列を読めません: "+error.Message);
        }
        if(!string.IsNullOrEmpty(builder.Password)||!string.IsNullOrEmpty(builder.ProxyPassword)||!string.IsNullOrEmpty(builder.WalletPassword)){
            throw new ManagementException("InvalidRequest","パスワードは接続文字列に入れず、パスワードの欄に入れてください。");
        }
        if(string.IsNullOrWhiteSpace(builder.DataSource)){throw new ManagementException("InvalidRequest","接続文字列にサーバー(Data Source)がありません。");}
        // 「/」は、OS の利用者で入る指定。
        if(builder.UserID is null or "" or "/"){throw new ManagementException("InvalidRequest","接続文字列に利用者(User Id)がありません。");}
        var credential="Seamless.Manager/Oracle/"+builder.DataSource+"/"+builder.UserID;
        var password=request.Password??credentials.Read(credential)??throw new ManagementException("Credential","パスワードを入れてください(資格情報マネージャーに保存がありません)。");
        var choice=encrypted?"":";"+encryption+"=False";
        return new(new OracleConnectionStringBuilder(builder.ConnectionString){Password=password}.ConnectionString+choice,builder.ConnectionString+choice,credential,builder.DataSource,builder.UserID);
    }
    // 接続の部品の接続文字列には、暗号化の指定が無い。SQL Server と同じ名前の指定を足し、部品へ渡す前に外す。
    private const string encryption="Encrypt";
    private static (OracleConnectionStringBuilder Builder,bool Encrypted) Read(string text){
        var parts=new System.Data.Common.DbConnectionStringBuilder{ConnectionString=text};
        var encrypted=true;
        if(parts.TryGetValue(encryption,out var choice)){
            if(!bool.TryParse((string)choice,out encrypted)){throw new FormatException("暗号化の指定(Encrypt)は、True か False です。");}
            parts.Remove(encryption);
        }
        return (new(parts.ConnectionString),encrypted);
    }
    /// <summary>
    /// 接続を作る。Oracle の接続の部品は、初めの設定では通信を暗号化しない。何も書いてなければ暗号化を必ず求め、できない相手にはエラーにする。
    /// 接続文字列に Encrypt=False とあれば、暗号化しない。サーバーの証明書を使う通信(TCPS)は、それだけで暗号化される。
    /// </summary>
    internal static OracleConnection Connection(string text){
        var (builder,encrypted)=Read(text);
        builder.Pooling=false;
        var connection=new OracleConnection(builder.ConnectionString);
        if(!Certified().IsMatch(builder.DataSource)){connection.SqlNetEncryptionClient=encrypted?"REQUIRED":"REJECTED";}
        return connection;
    }
    // どのサーバーへも TCPS でつなぐと書いてある物だけ。サーバーの名前の中の「tcps」や、TCP の混ざった一覧は当たらない。
    [GeneratedRegex(@"^\s*tcps://|^(?!.*PROTOCOL\s*=\s*TCP\s*\)).*PROTOCOL\s*=\s*TCPS\s*\)",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant|RegexOptions.Singleline)]private static partial Regex Certified();
    private static async Task<OracleConnection> OpenAsync(string text,CancellationToken token){
        var connection=Connection(text);
        try{await connection.OpenAsync(token).ConfigureAwait(false);}
        catch{
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return connection;
    }

    /// <summary>Oracle では、つなぐ先が1つの DB で、表の入れ物は利用者である。DB の代わりに、利用者の名前を返す。</summary>
    internal override async Task<string[]> DatabasesAsync(ExternalEndpoint endpoint,CancellationToken token){
        await using var connection=await OpenAsync(endpoint.ConnectionString,token).ConfigureAwait(false);
        await using var command=new OracleCommand("SELECT username FROM all_users WHERE oracle_maintained='N' ORDER BY username",connection);
        await using var reader=await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var users=new List<string>();
        while(await reader.ReadAsync(token).ConfigureAwait(false)){users.Add(reader.GetString(0));}
        return [..users];
    }
    internal override bool IsCancellation(Exception error)=>error is OracleException;
    internal override string? Explain(Exception error)=>error switch{
        // 書き出しの失敗には、どの表か、どの定義かが、もう書いてある。
        InvalidDataException{InnerException:OracleException}=>error.Message,
        OracleException answer=>Number(answer) switch{
            1017=>"Oracle にログインできません。利用者の名前とパスワードを確かめてください。",
            1045=>"この利用者には、Oracle につなぐ権限(CREATE SESSION)がありません。",
            28000=>"この利用者は Oracle でロックされています。管理者に解除を頼んでください。",
            28001=>"Oracle のパスワードの期限が切れています。新しいパスワードに変えてから、もう一度つないでください。",
            1031=>"Oracle の権限が足りません: "+answer.Message,
            12514 or 12505=>"サーバーにはつながりましたが、指定したサービスがありません。Data Source の「サーバー:番号/サービス」の、サービスの名前を確かめてください。",
            12154=>"Data Source のサーバーが見つかりません。「サーバー:番号/サービス」の形と、サーバーの名前を確かめてください。",
            50232 or 12541 or 12545=>"Oracle につながりません。サーバーの名前と番号、起動しているか、通信を受け付けているかを確かめてください。",
            50000=>"Oracle の返事が時間内に来ませんでした。サーバーの名前と番号、ほかの処理で混んでいないかを確かめて、もう一度行ってください。",
            12660=>"通信の暗号化の指定が、Oracle のサーバーの設定(SQLNET.ENCRYPTION_SERVER)と合いません。「暗号化する」と「暗号化しない」の、もう一方を選ぶか、サーバーの設定を直してください。",
            var number=>FormattableString.Invariant($"Oracle が失敗を返しました(番号 {number}): {answer.Message}")
        },
        _=>null
    };
    // つなぐときの失敗は、どれも同じ番号で包まれる。本当の番号は、いちばん内側の文にある。
    private static int Number(OracleException error){
        Exception cause=error;
        while(cause.InnerException is{} inner){cause=inner;}
        return error.Number==50201&&Code().Match(cause.Message) is{Success:true} code?int.Parse(code.Groups[1].Value,CultureInfo.InvariantCulture):error.Number;
    }
    [GeneratedRegex("^ORA-(\\d+)",RegexOptions.CultureInvariant)]private static partial Regex Code();

    private static ManagementException NoImport()=>new("Unsupported","Oracle からの取り込みは、まだできません。");
    internal override Task<DatabaseCatalog> ReadCatalogAsync(ExternalEndpoint endpoint,string database,Action<string>? phase,CancellationToken token)=>throw NoImport();
    internal override Task<IReadOnlyDictionary<(string Schema,string Table),long>> EstimateRowsAsync(ExternalEndpoint endpoint,string database,CancellationToken token)=>throw NoImport();
    internal override Task<IReadOnlyDictionary<string,SqlServerImportSizing>> MeasureTablesAsync(ExternalEndpoint endpoint,string database,IReadOnlyList<GeneratedTableBinding> tables,
        Action<string>? measured,CancellationToken token)=>throw NoImport();
    internal override IExternalImportSource OpenRows(ExternalEndpoint endpoint,string database,IReadOnlyList<GeneratedTableBinding> tables,bool capture,CancellationToken token)=>throw NoImport();

    internal override async Task<IReadOnlyList<string>> CheckDestinationAsync(ExternalEndpoint endpoint,string database,DatabaseExportPlan? plan,CancellationToken token){
        await using var connection=await OpenAsync(endpoint.ConnectionString,token).ConfigureAwait(false);
        return await OracleExporter.ProblemsAsync(connection,(plan as OracleExportPlan)?.Owners.Values??[],token).ConfigureAwait(false);
    }
}
