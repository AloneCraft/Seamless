using Seamless.Database;
using Seamless.Database.Rdbms;
using Seamless.Database.Transfer;

namespace Seamless.Management.Server;

/// <summary>取り込みと書き出しの相手になる DB の製品。製品ごとの違いは、すべてこの型の実装が持つ。</summary>
internal abstract class ExternalVendor{
    /// <summary>画面で選べる製品。</summary>
    internal static IReadOnlyList<ExternalVendor> All{get;}=[new SqlServerVendor()];
    internal static ExternalVendor Get(string provider,IReadOnlyList<ExternalVendor>? vendors=null)=>
        (vendors??All).FirstOrDefault(vendor=>vendor.Id==provider)
            ??throw new ManagementException("Unsupported","対応している製品は "+string.Join("、",(vendors??All).Select(static vendor=>vendor.Name))+" だけです。");
    /// <summary>接続の要求に書く名前。</summary>
    internal abstract string Id{get;}
    /// <summary>画面と知らせに出す名前。</summary>
    internal abstract string Name{get;}

    /// <summary>接続の指定を確かめ、パスワードを足す。パスワードは接続文字列に入れさせない(履歴に残るため)。</summary>
    internal abstract ExternalEndpoint Resolve(ExternalConnectionRequest request,IExternalCredentialStore credentials);
    /// <summary>この接続で開ける、利用者の DB の名前。</summary>
    internal abstract Task<string[]> DatabasesAsync(ExternalEndpoint endpoint,CancellationToken token);
    /// <summary>取消を要求した後に、この製品が取消の代わりに返す例外か。</summary>
    internal abstract bool IsCancellation(Exception error);

    /// <summary>元の DB の目録。取り込めないと分かった所は <see cref="DatabaseCatalog.ImportIssues"/> に入れる。</summary>
    internal abstract Task<DatabaseCatalog> ReadCatalogAsync(ExternalEndpoint endpoint,string database,Action<string>? phase,CancellationToken token);
    /// <summary>表ごとの行数の目安。件数は取り込みで数え直す。</summary>
    internal abstract Task<IReadOnlyDictionary<(string Schema,string Table),long>> EstimateRowsAsync(ExternalEndpoint endpoint,string database,CancellationToken token);
    /// <summary>表ごとに、行数と1行の大きさの上限を測る。鍵は <see cref="GeneratedTableBinding.ObjectName"/>。</summary>
    internal abstract Task<IReadOnlyDictionary<string,Seamless.Database.SqlServer.SqlServerImportSizing>> MeasureTablesAsync(ExternalEndpoint endpoint,string database,IReadOnlyList<GeneratedTableBinding> tables,
        Action<string>? measured,CancellationToken token);
    /// <summary>行を、ある時点の中身のまま読む口を開く。</summary>
    /// <param name="capture">行を先に写して、途中で止められるようにするか。</param>
    internal abstract IExternalImportSource OpenRows(ExternalEndpoint endpoint,string database,IReadOnlyList<GeneratedTableBinding> tables,bool capture,CancellationToken token);

    internal abstract DatabaseExporter Exporter{get;}
    /// <summary>書き出し先を見て、書き出せない理由を返す。</summary>
    internal abstract Task<IReadOnlyList<string>> CheckDestinationAsync(ExternalEndpoint endpoint,string database,DatabaseExportPlan? plan,CancellationToken token);
}

/// <summary>確かめた接続先。</summary>
/// <param name="ConnectionString">パスワードを含む。記録や知らせに出さない。</param>
/// <param name="PublicText">パスワードと DB 名を含まない。下見のしるしの材料に使う。</param>
/// <param name="CredentialName">資格情報の保存に使う名前。</param>
/// <param name="UserName">接続の利用者。OS の利用者で入るときは null。</param>
internal sealed record ExternalEndpoint(string ConnectionString,string PublicText,string CredentialName,string Server,string? UserName);
