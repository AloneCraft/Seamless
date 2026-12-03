using System.Collections.Concurrent;
using Seamless.Database;

namespace Seamless.Management.Server;

public sealed partial class ManagementService{
    internal DatabaseCalibrationSettings ReadCalibrationSettings(UserAccount actor,string databaseId){
        lock(this.store.Gate){
            var database=this.CalibrationSettingsDatabase(actor,databaseId);
            return CalibrationSettings(this.store.ReadCalibrationPreference(database.Definition.Id));
        }
    }

    internal DatabaseCalibrationSettings SaveCalibrationSettings(UserAccount actor,DatabaseCalibrationSettingsEdit edit){
        lock(this.store.Gate){
            var database=this.CalibrationSettingsDatabase(actor,edit.DatabaseId);
            return CalibrationSettings(this.store.SaveCalibrationPreference(database.Definition.Id,edit));
        }
    }

    private DefinitionVersion CalibrationSettingsDatabase(UserAccount actor,string databaseId){
        actor=this.CurrentActor(actor);
        var database=this.CatalogVersion(actor,databaseId)??throw new ManagementException("NotFound","公開 DB がありません。");
        Require(actor,database.Database,ManagementPermission.Manage);
        return database;
    }

    private static DatabaseCalibrationSettings CalibrationSettings(DatabaseCalibrationPreference? preference)=>
        new(preference?.Revision??0,preference?.MaximumLowMemoryDelayPercent);
}

public sealed partial class ManagementStore{
    private const string CalibrationSettingsKind="databaseCalibrationSettings";
    private readonly ConcurrentDictionary<string,DatabaseCalibrationPreference?> calibrationPreferences=new(StringComparer.Ordinal);

    internal DatabaseCalibrationPreference? ReadCalibrationPreference(string definitionId)=>
        this.calibrationPreferences.GetOrAdd(definitionId,id=>{
            var saved=this.Read<DatabaseCalibrationSettings>(CalibrationSettingsKind,id);
            if(saved is null){return null;}
            return new(saved.Revision,saved.MaximumLowMemoryDelayPercent
                ??throw new InvalidDataException("DB の省メモリ設定に許容遅延率がありません。"));
        });

    internal DatabaseCalibrationPreference SaveCalibrationPreference(string definitionId,DatabaseCalibrationSettingsEdit edit){
        lock(this.Gate){
            var preference=CreateCalibrationPreference(edit,this.ReadCalibrationPreference(definitionId));
            this.Write(()=>this.Put(CalibrationSettingsKind,definitionId,
                new DatabaseCalibrationSettings(preference.Revision,preference.MaximumLowMemoryDelayPercent)));
            this.calibrationPreferences[definitionId]=preference;
            this.SignalPublishedCalibration(definitionId);
            return preference;
        }
    }

    internal static DatabaseCalibrationPreference CreateCalibrationPreference(DatabaseCalibrationSettingsEdit edit,DatabaseCalibrationPreference? current){
        if(!double.IsFinite(edit.MaximumLowMemoryDelayPercent)||edit.MaximumLowMemoryDelayPercent<0||edit.ExpectedRevision<0){
            throw new ManagementException("Validation","許容遅延率には 0 以上の数値を指定してください。");
        }
        var revision=current?.Revision??0;
        if(edit.ExpectedRevision!=revision){
            throw new ManagementException("Conflict","DB 設定が更新されています。最新の設定を確認してください。");
        }
        return new(checked(revision+1),edit.MaximumLowMemoryDelayPercent);
    }
}
