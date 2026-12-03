using System.Collections.Concurrent;
using System.Text.Json;
using Seamless.Management;
using Seamless.Management.Server;

namespace Seamless.Database.Gateway.Hosting;

public sealed partial class GatewayTransactionManager{
    private readonly ConcurrentDictionary<int,DatabaseCalibrationPreference?> calibrationPreferences=new();

    private string CalibrationSettingsPath(int databaseId)=>
        Path.Combine(this.directory,FormattableString.Invariant($"calibration-settings-{databaseId}.json"));

    private DatabaseCalibrationPreference? ReadCalibrationPreference(int databaseId)=>
        this.calibrationPreferences.GetOrAdd(databaseId,id=>{
            DatabaseCalibrationSettings? settings;
            try{
                using var input=new FileStream(this.CalibrationSettingsPath(id),FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
                settings=JsonSerializer.Deserialize<DatabaseCalibrationSettings>(input);
            }catch(FileNotFoundException){return null;}
            if(settings?.MaximumLowMemoryDelayPercent is not{} percent){
                throw new InvalidDataException("DB の省メモリ設定に許容遅延率がありません。");
            }
            return new(settings.Revision,percent);
        });

    internal DatabaseCalibrationSettings ReadCalibrationSettings(int databaseId){
        lock(this.gate){
            this.RequireCalibrationDatabase(databaseId);
            var preference=this.ReadCalibrationPreference(databaseId);
            return new(preference?.Revision??0,preference?.MaximumLowMemoryDelayPercent);
        }
    }

    internal DatabaseCalibrationSettings SaveCalibrationSettings(int databaseId,DatabaseCalibrationSettingsEdit edit,CancellationToken cancellation){
        lock(this.gate){
            this.RequireCalibrationDatabase(databaseId);
            cancellation.ThrowIfCancellationRequested();
            var preference=ManagementStore.CreateCalibrationPreference(edit,this.ReadCalibrationPreference(databaseId));
            var settings=new DatabaseCalibrationSettings(preference.Revision,preference.MaximumLowMemoryDelayPercent);
            var path=this.CalibrationSettingsPath(databaseId);
            var pending=path+".pending-"+Guid.NewGuid().ToString("N");
            try{
                using(var output=new FileStream(pending,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                    JsonSerializer.Serialize(output,settings);
                    output.Flush(flushToDisk:true);
                }
                cancellation.ThrowIfCancellationRequested();
                File.Move(pending,path,overwrite:true);
                this.calibrationPreferences[databaseId]=preference;
                return settings;
            }finally{
                File.Delete(pending);
            }
        }
    }

    private void RequireCalibrationDatabase(int databaseId){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        if(!this.published.ContainsKey(databaseId)){
            throw new ManagementException("NotFound","公開 DB がありません。");
        }
    }
}
