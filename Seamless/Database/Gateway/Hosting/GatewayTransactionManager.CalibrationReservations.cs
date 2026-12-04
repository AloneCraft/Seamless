using System.Globalization;
using Seamless.Management.Server;

namespace Seamless.Database.Gateway.Hosting;

public sealed partial class GatewayTransactionManager{
    internal static string 公開カタログの定義IDを取得する(int DB識別子)=>"db:"+DB識別子.ToString(CultureInfo.InvariantCulture);

    internal 公開校正予約[] 公開校正の予約一覧を読む(){
        lock(this.gate){
            this.EnsureReady();
            return this.published.OrderBy(static 項目=>項目.Key).Select(static 項目=>{
                var 公開情報=項目.Value;
                return new 公開校正予約(1,公開カタログの定義IDを取得する(項目.Key),
                    公開情報.State.Current.Epoch,公開情報.Prepared.Artifact.Sha256);
            }).ToArray();
        }
    }
}
