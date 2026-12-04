using System.Collections.Concurrent;
using System.Text.Json;
using Seamless.Management;
using Seamless.Management.Server;

namespace Seamless.Database.Gateway.Hosting;

public sealed partial class GatewayTransactionManager{
    private readonly ConcurrentDictionary<int,DB校正設定?> DB別の校正設定=new();

    private string 校正設定の保存先を取得する(int DB識別子)=>
        Path.Combine(this.directory,FormattableString.Invariant($"calibration-settings-{DB識別子}.json"));

    private DB校正設定? DB校正設定を読む(int DB識別子)=>
        this.DB別の校正設定.GetOrAdd(DB識別子,識別子=>{
            DatabaseCalibrationSettings? 設定;
            try{
                using var 入力=new FileStream(this.校正設定の保存先を取得する(識別子),FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
                設定=JsonSerializer.Deserialize<DatabaseCalibrationSettings>(入力);
            }catch(FileNotFoundException){return null;}
            if(設定?.MaximumLowMemoryDelayPercent is not{} 遅延率){
                throw new InvalidDataException("DB の省メモリ設定に許容遅延率がありません。");
            }
            return new(設定.Revision,遅延率);
        });

    internal DatabaseCalibrationSettings 校正設定を読む(int DB識別子){
        lock(this.gate){
            this.校正設定の対象DBを確認する(DB識別子);
            var 校正設定=this.DB校正設定を読む(DB識別子);
            return new(校正設定?.設定版??0,校正設定?.許容遅延率);
        }
    }

    internal DatabaseCalibrationSettings 校正設定を保存する(int DB識別子,DatabaseCalibrationSettingsEdit 設定の更新内容,CancellationToken 取消トークン){
        lock(this.gate){
            this.校正設定の対象DBを確認する(DB識別子);
            取消トークン.ThrowIfCancellationRequested();
            var 校正設定=ManagementStore.DB校正設定を作成する(設定の更新内容,this.DB校正設定を読む(DB識別子));
            var 設定=new DatabaseCalibrationSettings(校正設定.設定版,校正設定.許容遅延率);
            var パス=this.校正設定の保存先を取得する(DB識別子);
            var 一時保存先=パス+".pending-"+Guid.NewGuid().ToString("N");
            try{
                using(var 出力=new FileStream(一時保存先,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                    JsonSerializer.Serialize(出力,設定);
                    出力.Flush(flushToDisk:true);
                }
                取消トークン.ThrowIfCancellationRequested();
                File.Move(一時保存先,パス,overwrite:true);
                this.DB別の校正設定[DB識別子]=校正設定;
                return 設定;
            }finally{
                File.Delete(一時保存先);
            }
        }
    }

    private void 校正設定の対象DBを確認する(int DB識別子){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        if(!this.published.ContainsKey(DB識別子)){
            throw new ManagementException("NotFound","公開 DB がありません。");
        }
    }
}
