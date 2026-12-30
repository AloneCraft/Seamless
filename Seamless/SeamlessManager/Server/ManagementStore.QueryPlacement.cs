using System.Security.Cryptography;
using Seamless.Execution;

namespace Seamless.Management.Server;

internal sealed record PhysicalPlacementObservation(PhysicalHostReading Reading,QueryPlacementPath[] Paths,string Fingerprint,string Host,string Environment);
public sealed partial class ManagementStore{
    private const string PhysicalObservationKind="physicalHost";
    private const string PhysicalMeasurementsKind="physicalPlacementMeasurements";
    private const string PhysicalSubject="current";

    internal QueryPlacementState QueryPlacement{get;}=new();
    internal SemaphoreSlim PhysicalHostRead{get;}=new(1,1);
    internal PhysicalPlacementObservation? ReadPhysicalPlacementObservation(){
        var observation=this.Read<PhysicalPlacementObservation>(PhysicalObservationKind,PhysicalSubject);
        if(observation is not null&&observation.Host==Environment.MachineName&&observation.Environment==ProfileEnvironment.Current){
            return observation;
        }
        return null;
    }
    internal string? PhysicalInterferenceFingerprint(){
        lock(this.Gate){
            var observation=this.Read<PhysicalPlacementObservation>(PhysicalObservationKind,PhysicalSubject);
            return observation is not null&&observation.Host==Environment.MachineName&&observation.Environment==ProfileEnvironment.Current
                ?observation.Fingerprint:null;
        }
    }
    private static HashSet<string> AllowedPlacementVolumes()=>
        (Environment.GetEnvironmentVariable("SEAMLESS_PLACEMENT_VOLUMES")??"")
            .Split(';',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)
            .ToHashSet(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
    internal static bool PlacementVolumeAllowed(string root)=>AllowedPlacementVolumes().Contains(root);

    private void RestoreQueryPlacement(){
        if(this.Read<PhysicalPlacementObservation>(PhysicalObservationKind,PhysicalSubject) is{} observation&&
            observation.Host==Environment.MachineName&&observation.Environment==ProfileEnvironment.Current){
            this.QueryPlacement.Publish(CompilePlacement(observation,this.Read<PhysicalPlacementMeasurements>(PhysicalMeasurementsKind,PhysicalSubject)));
        }
    }

    internal PhysicalHostReading SavePhysicalObservation(PhysicalHostReading reading,QueryPlacementPath[] paths,Action? beforeCommit=null){
        var topology=paths.OrderBy(path=>path.Path,StringComparer.Ordinal)
            .Select(path=>new{path.Path,path.Volume,Disks=path.Disks.Order(StringComparer.Ordinal),path.WorkRoot,path.UseForSource,path.VolumeOnly});
        var processors=reading.Lanes.Where(lane=>lane.Topology is not null)
            .Select(lane=>new{lane.Id,lane.PhysicalResourceId,Topology=lane.Topology!.OrderBy(item=>item.Key,StringComparer.Ordinal)})
            .OrderBy(lane=>lane.Id,StringComparer.Ordinal);
        var fingerprint=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new{
            Host=Environment.MachineName,Environment=ProfileEnvironment.Current,Topology=topology,Processors=processors,
            AllowedProcessors=reading.ProbeProcessors?.Order(StringComparer.Ordinal)
        })));
        lock(this.Gate){
            reading=reading with{PlacementFingerprint=fingerprint};
            var observation=new PhysicalPlacementObservation(reading,paths,fingerprint,Environment.MachineName,ProfileEnvironment.Current);
            var measurements=this.Read<PhysicalPlacementMeasurements>(PhysicalMeasurementsKind,PhysicalSubject);
            var snapshot=CompilePlacement(observation,measurements);
            this.CommitQueryPlacement(snapshot,()=>{
                this.Put(PhysicalObservationKind,PhysicalSubject,observation);
                // 一度観測が変わった実測は、元に戻った場合も再登録が必要。
                if(measurements is not null&&measurements.Fingerprint!=observation.Fingerprint){
                    this.Put<PhysicalPlacementMeasurements?>(PhysicalMeasurementsKind,PhysicalSubject,null);
                }
                beforeCommit?.Invoke();
            });
            return reading;
        }
    }

    internal void SavePhysicalMeasurements(PhysicalPlacementMeasurements measurements){
        lock(this.Gate){
            var observation=this.Read<PhysicalPlacementObservation>(PhysicalObservationKind,PhysicalSubject)
                ??throw new ManagementException("NotFound","物理構成を計測してください。");
            if(observation.Fingerprint!=measurements.Fingerprint||observation.Host!=Environment.MachineName||
                observation.Environment!=ProfileEnvironment.Current){
                throw new ManagementException("Conflict","実測の対象と現在の物理構成が一致しません。");
            }
            if(measurements.Evidence is null||measurements.Evidence.Any(evidence=>evidence is null)||
                measurements.Evidence.Select(ToRule).DistinctBy(rule=>(rule.Operation,rule.Shape,rule.SourceVolume,rule.Rows,rule.Evicted,rule.MemoryBytes)).Count()!=measurements.Evidence.Length){
                throw new ManagementException("Validation","実測ルールに欠落または重複があります。");
            }
            foreach(var evidence in measurements.Evidence){
                var rule=ToRule(evidence);
                if(rule.Operation is not (QuerySpillPlacement.GroupBy or QuerySpillPlacement.SharedWhere or QuerySpillPlacement.OrderBy)||
                    string.IsNullOrWhiteSpace(rule.Shape)||rule.Operation==QuerySpillPlacement.OrderBy&&rule.Shape!=QuerySpillPlacement.MergeRuns||
                    rule.Rows<=0||rule.MemoryBytes<=0||evidence.MeasuredAt==default||evidence.Runs<5||
                    !double.IsFinite(evidence.BaselineMilliseconds)||!double.IsFinite(evidence.TargetMilliseconds)||
                    evidence.TargetMilliseconds<=0||evidence.BaselineMilliseconds<=evidence.TargetMilliseconds||
                    !observation.Paths.Any(source=>source.UseForSource&&source.Volume==rule.SourceVolume&&source.Disks.Length!=0&&
                        observation.Paths.Any(target=>target.Volume==rule.TargetVolume&&target.WorkRoot is not null&&
                            target.Disks.Length!=0&&!source.Disks.Intersect(target.Disks,StringComparer.Ordinal).Any()))){
                    throw new ManagementException("Validation","実測ルールの条件、計測結果、または配置先が不正です。");
                }
            }
            var snapshot=CompilePlacement(observation,measurements);
            this.CommitQueryPlacement(snapshot,()=>this.Put(PhysicalMeasurementsKind,PhysicalSubject,measurements));
        }
    }

    private void CommitQueryPlacement(QueryPlacementSnapshot snapshot,Action action){
        if(this.WriteInProgress){throw new InvalidOperationException("物理配置の公開は管理DBの書込に入れ子にできません。");}
        this.Write(action);
        this.QueryPlacement.Publish(snapshot);
    }


    internal async Task<PhysicalHostReading> ObservePhysicalHostAsync(Func<List<string>,Func<(PhysicalStoreLocation Location,string LogicalPath)[]>> prepareLocations,
        Action authorize,CancellationToken token,string? storageDirectory=null){
        if(!await this.PhysicalHostRead.WaitAsync(0,token).ConfigureAwait(false)){
            throw new ManagementException("Busy","物理構成を観測中です。現在の観測が終わってから読み直してください。");
        }
        try{
            using var provider=new OsResourceHeatProvider();
            var started=DateTimeOffset.UtcNow;
            provider.Read(token);
            await Task.Delay(TimeSpan.FromSeconds(1),token).ConfigureAwait(false);
            var observation=provider.Read(token);
            var diagnostics=observation.Diagnostics.ToList();
            var inventory=PhysicalProcessorInventory.Read(diagnostics,token);
            var comparison=OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
            var allowed=AllowedPlacementVolumes();
            var volumes=new List<PhysicalVolume>();
            var paths=new Dictionary<string,QueryPlacementPath>(comparison);
            foreach(var drive in DriveInfo.GetDrives()){
                token.ThrowIfCancellationRequested();
                try{
                    if(drive.DriveType!=DriveType.Fixed||!drive.IsReady){continue;}
                    var root=drive.Name;
                    var volume=ProfileEnvironment.Storage(root);
                    var disks=PhysicalDiskIdentity.Resolve(root,stable:true);
                    var work=Path.Combine(root,"Seamless","Execution");
                    var workDisks=ResolveExisting(work);
                    var authorized=allowed.Contains(root)&&volume!="Unknown"&&disks is{Count:>0};
                    var target=Path.Combine(root,"Seamless","Stores");
                    var storageAllowed=authorized&&!ManagementPlacement.Overlaps(target,this.Root)&&!ManagementPlacement.Overlaps(target,this.BuildWorkRoot);
                    var eligible=authorized&&workDisks is not null&&disks!.SetEquals(workDisks);
                    var available=drive.AvailableFreeSpace;
                    volumes.Add(new(root,available,drive.TotalSize,eligible){PlacementIdentity=volume,StoreMoveAllowed=storageAllowed});
                    paths[root]=new(root,volume,disks?.ToArray()??[],eligible?work:null,available,false,true);
                }catch(IOException){}catch(UnauthorizedAccessException){}
            }
            var storageTopology=PhysicalStorageTopology.Read(volumes,diagnostics,token);
            var hardware=PhysicalHardwareInventory.Read(storageTopology,diagnostics,token);
            token.ThrowIfCancellationRequested();
            var getLocations=prepareLocations(diagnostics);
            lock(this.Gate){
                token.ThrowIfCancellationRequested();
                authorize();
                var locations=getLocations();
                foreach(var (location,logical) in locations){
                    CapturePath(location.Path,true);
                    if(Path.IsPathFullyQualified(logical)){CapturePath(logical,true,location.Path);}
                    if(location.Role=="Data"){
                        var temporary=Path.Combine(location.Path,"temporary");
                        CapturePath(temporary,false);
                        if(Path.IsPathFullyQualified(logical)){CapturePath(Path.Combine(logical,"temporary"),false,temporary);}
                    }
                }
                if(storageDirectory is not null){
                    CapturePath(storageDirectory,true);
                    CapturePath(Path.Combine(storageDirectory,"query-spool"),false);
                    CapturePath(Path.Combine(storageDirectory,"http-spool"),false);
                }
                CapturePath(Path.Combine(Path.GetTempPath(),"Seamless","Execution"),false);
                CapturePath(Path.Combine(Path.GetTempPath(),"Seamless","Store"),false);
                var reading=new PhysicalHostReading(started,DateTimeOffset.UtcNow,[..observation.Lanes,..inventory,..storageTopology],observation.Samples,
                    diagnostics.ToArray(),locations.Select(item=>item.Location)
                        .Where(location=>location.Role is not ("Generation" or "Data"))
                        .Select(location=>location with{Volume=MatchingVolume(location.Path)?.Root}).ToArray(),
                    volumes.ToArray(),PhysicalCoreProbe.AllowedProcessors()){Hardware=hardware};
                var saved=this.SavePhysicalObservation(reading,paths.Values.ToArray(),()=>{
                    token.ThrowIfCancellationRequested();
                    authorize();
                });
                return saved with{NumaCountDecisions=this.numaCountDecisions.Read()};
            }

            PhysicalVolume? MatchingVolume(string path){
                var full=Path.GetFullPath(path);
                return volumes.Where(volume=>QueryPlacementSnapshot.ContainsPath(Path.TrimEndingDirectorySeparator(volume.Root),full))
                    .MaxBy(volume=>volume.Root.Length);
            }

            void CapturePath(string path,bool source,string? resolved=null){
                var full=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                if(paths.TryGetValue(full,out var existing)&&existing.WorkRoot is not null){return;}
                var volume=MatchingVolume(resolved??full);
                var disks=ResolveExisting(full);
                if(volume is null||volume.PlacementIdentity is not{} identity||identity=="Unknown"||
                    disks is not{Count:>0}||!disks.SetEquals(paths[volume.Root].Disks)){
                    paths[full]=new(full,"Unknown",[],null,0,source);
                }else{
                    paths[full]=new(full,identity,disks.ToArray(),null,volume.AvailableBytes,source||existing?.UseForSource==true);
                }
            }
        }finally{this.PhysicalHostRead.Release();}
    }

    private static IReadOnlySet<string>? ResolveExisting(string directory){
        for(var path=directory;path is not null;path=Path.GetDirectoryName(path)){
            if(Directory.Exists(path)){return PhysicalDiskIdentity.Resolve(path,stable:true);}
        }
        return null;
    }

    private static QueryPlacementSnapshot CompilePlacement(PhysicalPlacementObservation observation,PhysicalPlacementMeasurements? measurements)=>
        new(observation.Paths,measurements?.Fingerprint==observation.Fingerprint?measurements.Evidence.Select(ToRule):[]);

    private static QueryPlacementRule ToRule(PhysicalPlacementMeasurement evidence)=>
        new(evidence.Operation,evidence.Shape,evidence.SourceVolume,evidence.TargetVolume,evidence.Rows,evidence.Evicted,evidence.MemoryBytes){
            Calibration=new(evidence.MeasuredAt,evidence.Runs,evidence.BaselineMilliseconds,evidence.TargetMilliseconds)
        };
}
