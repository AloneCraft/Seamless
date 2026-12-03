using Seamless.Database.Gateway.Hosting;

namespace Seamless.Management.Server;

public sealed partial class ManagementStore{
    private const string PublishedCalibrationReservationKind="published-calibration-reservation";
    private const string PublishedJoinCalibrationKind="published-join-calibration";
    private const string PublishedJoinCalibrationLatestKind="published-join-calibration-latest";
    private const string PublishedJoinCalibrationResumeKind="published-join-calibration-resume";
    private const string PublishedJoinCalibrationIndexKind="published-join-calibration-index";
    internal ForegroundQueryActivity QueryActivity{get;}=new();
    internal event Action<string>? PublishedCalibrationQueued;

    internal void SignalPublishedCalibration(string definitionId)=>this.PublishedCalibrationQueued?.Invoke(definitionId);

    internal string[] PublishedCalibrationDefinitions(){
        lock(this.gate){return this.PlacementRecords<PublishedCalibrationReservation>(PublishedCalibrationReservationKind)
            .Select(record=>record.DefinitionId).Where(id=>this.ReadPublishedCalibrationReservation(id) is not null).ToArray();}
    }

    private void ReservePublishedCalibration(DefinitionVersion version){
        var id=version.Definition.Id;
        this.Put(PublishedCalibrationReservationKind,id,new PublishedCalibrationReservation(1,id,version.Version,version.ArtifactHash));
    }

    internal PublishedCalibrationReservation? ReadPublishedCalibrationReservation(string definitionId){
        lock(this.gate){
            var reservation=this.Read<PublishedCalibrationReservation>(PublishedCalibrationReservationKind,definitionId);
            if(reservation is null){return null;}
            if(reservation.SchemaVersion!=1||reservation.DefinitionId!=definitionId){
                throw new InvalidDataException("公開クエリの校正予約の版または定義IDが不正です。");
            }
            var active=this.Read<DefinitionVersion>("active",definitionId);
            if(active is not {Definition.Kind:DefinitionKind.Database}||
                reservation.Version!=active.Version||reservation.ArtifactHash!=active.ArtifactHash||
                this.Read<GenerationPromotion>("generationPromotion",definitionId) is not null||
                this.placementErrors.ContainsKey(definitionId)||!IsPublishedDatabasePath(active)||!this.IsPresentDatabase(active)){
                return null;
            }
            return reservation;
        }
    }

    internal PublishedJoinCalibrationAttempt? ReadPublishedJoinCalibrationAttempt(PublishedCalibrationTarget target){
        lock(this.gate){return this.ReadIndexedPublishedJoinCalibration(PublishedJoinCalibrationLatestKind,target.ComparisonStorageKey());}
    }

    internal PublishedJoinCalibrationAttempt? ReadPublishedJoinCalibrationResume(PublishedCalibrationTarget target){
        lock(this.gate){return this.ReadIndexedPublishedJoinCalibration(PublishedJoinCalibrationResumeKind,target.ComparisonStorageKey());}
    }

    private PublishedJoinCalibrationAttempt? ReadIndexedPublishedJoinCalibration(string kind,string key){
        if(this.Read<Guid?>(kind,key) is not{} id){return null;}
        var saved=this.Read<PublishedJoinCalibrationAttempt>(PublishedJoinCalibrationKind,id.ToString("N"));
        return saved?.RunId==id&&saved.Target.ComparisonStorageKey()==key?saved:
            throw new InvalidDataException("保存した公開ビューの結合校正の識別子が一致しません。");
    }

    internal PublishedJoinCalibrationAttempt[] ReadPublishedJoinCalibrationAttempts(DefinitionVersion version){
        lock(this.gate){
            if(this.ReadPublishedCalibrationReservation(version.Definition.Id) is not{} reservation||
                reservation.Version!=version.Version||reservation.ArtifactHash!=version.ArtifactHash){return [];}
            var attempts=this.Read<string[]>(PublishedJoinCalibrationIndexKind,IndexKey(reservation))??[];
            return attempts.Select(key=>this.ReadIndexedPublishedJoinCalibration(PublishedJoinCalibrationLatestKind,key)).OfType<PublishedJoinCalibrationAttempt>()
                .Where(attempt=>attempt.Target.DefinitionId==reservation.DefinitionId&&attempt.Target.Version==reservation.Version&&
                    attempt.Target.ArtifactHash==reservation.ArtifactHash).ToArray();
        }
    }

    internal bool SavePublishedJoinCalibrationAttempt(PublishedCalibrationReservation reservation,PublishedJoinCalibrationAttempt attempt){
        lock(this.gate){
            if(this.ReadPublishedCalibrationReservation(reservation.DefinitionId)!=reservation||attempt.Target.DefinitionId!=reservation.DefinitionId||
                attempt.Target.Version!=reservation.Version||attempt.Target.ArtifactHash!=reservation.ArtifactHash){return false;}
            this.Write(()=>{
                this.Put(PublishedJoinCalibrationKind,attempt.RunId.ToString("N"),attempt);
                var key=attempt.Target.ComparisonStorageKey();
                if(attempt.State==PublishedJoinCalibrationState.Interrupted){
                    if(attempt.Checkpoint is not null){this.Put(PublishedJoinCalibrationResumeKind,key,attempt.RunId);}
                    return;
                }
                if(this.Read<Guid?>(PublishedJoinCalibrationResumeKind,key) is not null){
                    this.Put<Guid?>(PublishedJoinCalibrationResumeKind,key,null);
                }
                var index=IndexKey(reservation);
                var entries=this.Read<string[]>(PublishedJoinCalibrationIndexKind,index)??[];
                this.Put(PublishedJoinCalibrationLatestKind,key,attempt.RunId);
                if(!entries.Contains(key,StringComparer.Ordinal)){this.Put(PublishedJoinCalibrationIndexKind,index,entries.Append(key).ToArray());}
            });
            return true;
        }
    }

    private static string IndexKey(PublishedCalibrationReservation reservation)=>
        FormattableString.Invariant($"{reservation.DefinitionId}:{reservation.Version}:{reservation.ArtifactHash}");
}
