using System.Security.Cryptography;
using System.Text.Json;
using Seamless.Database;
using Seamless.Execution;

namespace Seamless.Management.Server;

public sealed partial class ManagementService{
    private const string StorePlacementComparisonKind="storePlacementComparison";
    private int comparingStorePlacement;

    internal PhysicalStorePlacementComparison? StorePlacementComparison(UserAccount user,PhysicalStorePlacementRequest request,CancellationToken cancellation){
        this.AuthorizeQueryTrace(user);
        if(request is null||string.IsNullOrWhiteSpace(request.DatabaseId)||!ManagementPlacement.IsEntryName(request.DatabaseId)||request.PublishedVersion<=0||
            string.IsNullOrWhiteSpace(request.Table)||string.IsNullOrWhiteSpace(request.SourcePath)||
            string.IsNullOrWhiteSpace(request.CandidateVolume)||string.IsNullOrWhiteSpace(request.CandidateIdentity)||
            string.IsNullOrWhiteSpace(request.PlacementFingerprint)){
            throw new ManagementException("InvalidRequest","ストアと候補を選び直してください。");
        }
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(cancellation,this.resourceReadStopping.Token);
        var token=lifetime.Token;
        if(!request.Run){
            lock(this.store.Gate){
                var target=this.ResolveStoreComparison(user,request,token);
                return this.store.Read<PhysicalStorePlacementComparison>(StorePlacementComparisonKind,target.Key);
            }
        }
        if(Interlocked.CompareExchange(ref this.comparingStorePlacement,1,0)!=0){
            throw new ManagementException("Busy","ストア配置を比較中です。完了後にもう一度試してください。");
        }
        try{
            return this.runtime.WithDatabaseIdentity(request.DatabaseId,token,()=>{
                StoreComparisonTarget target;
                lock(this.store.Gate){target=this.ResolveStoreComparison(user,request,token);}
                var started=DateTimeOffset.UtcNow;
                DatabaseStorePlacementResult result;
                try{result=this.runtime.CompareStorePlacement(target.Active,request.Table,target.SourceWorkRoot,target.CandidateWorkRoot,token,request.CaptureReadDiagnostics);}
                catch(NotSupportedException){throw new ManagementException("Unsupported","この表の保存方式は配置比較に対応していません。");}
                catch(ResourceLimitException){throw new ManagementException("ResourceLimit","比較用ストアのメモリまたはディスクの割当上限に達しました。");}
                catch(InvalidOperationException error){throw new ManagementException("StoreComparison",error.Message);}
                var comparison=new PhysicalStorePlacementComparison(Guid.NewGuid(),started,DateTimeOffset.UtcNow,
                    target.SourceVolume,request.CandidateVolume,result.ReadPosition,result.Rows,
                    result.Trials.Select(trial=>new PhysicalStorePlacementTrial(trial.Candidate,trial.Iteration,trial.ReadMilliseconds){
                        ProcessCpuMilliseconds=trial.ProcessCpuMilliseconds,
                        ThreadAllocatedBytes=trial.ThreadAllocatedBytes,
                        PeakReservedMemoryBytes=trial.PeakReservedMemoryBytes,
                    }).ToArray()){
                        ReadDiagnostics=result.ReadDiagnostics is{} reads?new(reads.Source,reads.Candidate):null
                    };
                lock(this.store.Gate){
                    var current=this.ResolveStoreComparison(user,request,token);
                    if(current.Key!=target.Key){throw new ManagementException("Conflict","比較中に公開成果物または配置が変わりました。");}
                    this.store.Write(()=>this.store.Put(StorePlacementComparisonKind,target.Key,comparison));
                }
                return comparison;
            });
        }finally{Volatile.Write(ref this.comparingStorePlacement,0);}
    }

    private StoreComparisonTarget ResolveStoreComparison(UserAccount user,PhysicalStorePlacementRequest request,CancellationToken token){
        token.ThrowIfCancellationRequested();
        this.AuthorizeQueryTrace(user);
        var active=this.PlacedDatabases(this.CurrentActor(user)).SingleOrDefault(item=>item.Definition.Id==request.DatabaseId)
            ??throw new ManagementException("NotFound","公開済みの DB が見つかりません。");
        if(active.Version!=request.PublishedVersion){throw new ManagementException("Conflict","DB の公開版を更新してください。");}
        var generation=ManagementPlacement.GenerationPath(this.store.Root,active.StoragePath);
        var layout=TableStorage.Read(generation)??throw new ManagementException("Unsupported","専用ストアがない DB です。");
        var source=TableStorage.EffectiveLocations(generation,layout).SingleOrDefault(item=>item.Location.Table==request.Table).Path;
        if(!SamePath(source,request.SourcePath)){throw new ManagementException("Conflict","専用ストアの配置を更新してください。");}
        var observation=this.store.ReadPhysicalPlacementObservation();
        if(observation is null||observation.Fingerprint!=request.PlacementFingerprint){
            throw new ManagementException("Conflict","ホストの物理構成を読み直してください。");
        }
        var sourceIdentity=ProfileEnvironment.Storage(source);
        var sourceVolume=observation.Reading.Volumes.SingleOrDefault(volume=>volume.PlacementIdentity==sourceIdentity);
        var candidate=observation.Reading.Volumes.SingleOrDefault(volume=>SamePath(volume.Root,request.CandidateVolume));
        if(sourceVolume is null||candidate is null||candidate.PlacementIdentity!=request.CandidateIdentity||sourceIdentity==request.CandidateIdentity){
            throw new ManagementException("Conflict","現在地と候補地の識別情報を読み直してください。");
        }
        var sourceRoot=WorkRoot(sourceVolume);
        var candidateRoot=WorkRoot(candidate);
        if(request.Run){
            SourceWorkspace.CheckLinks(source!);
            var disks=PhysicalDiskIdentity.Resolve(source!,stable:true);
            if(disks is null||!disks.SetEquals(sourceRoot.Disks)){
                throw new ManagementException("Conflict","専用ストアと現在地の作業領域が同じ物理ディスク上にありません。");
            }
        }
        var key=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new{
            active.Definition.Id,active.Version,active.ArtifactHash,active.StoragePath,request.Table,Source=source,
            sourceIdentity,request.CandidateIdentity,observation.Fingerprint
        })));
        return new(active,request.CaptureReadDiagnostics?key+":read-diagnostics":key,sourceVolume.Root,sourceRoot.Root,candidateRoot.Root);

        (string Root,string[] Disks) WorkRoot(PhysicalVolume volume){
            var area=observation.Paths.SingleOrDefault(path=>path.VolumeOnly&&SamePath(path.Path,volume.Root));
            if(area?.WorkRoot is not{} work||area.Disks.Length==0||!volume.PlacementAllowed||
                !ManagementStore.PlacementVolumeAllowed(volume.Root)||ManagementPlacement.Overlaps(work,this.store.Root)||
                ManagementPlacement.Overlaps(work,this.store.BuildWorkRoot)||ManagementPlacement.Overlaps(work,source!)){
                throw new ManagementException("Unsupported","現在地と候補地の両方に、許可された比較作業領域が必要です。");
            }
            if(request.Run){
                SourceWorkspace.CheckLinks(work);
                if(!Directory.Exists(work)||ProfileEnvironment.Storage(work)!=volume.PlacementIdentity||
                    PhysicalDiskIdentity.Resolve(work,stable:true) is not{} disks||!disks.SetEquals(area.Disks)){
                    throw new ManagementException("Conflict","比較作業領域の物理配置を読み直してください。");
                }
            }
            return (work,area.Disks);
        }
    }

    private sealed record StoreComparisonTarget(DefinitionVersion Active,string Key,string SourceVolume,string SourceWorkRoot,string CandidateWorkRoot);
}
