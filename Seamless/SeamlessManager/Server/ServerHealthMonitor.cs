using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Seamless.Management.Server;

internal sealed class ServerHealthMonitor:IDisposable{
    private readonly Guid id=Guid.NewGuid();
    private readonly object gate=new();
    private readonly Dictionary<string,HealthState> states=new(StringComparer.Ordinal);
    private OsResourceHeatProvider? provider;
    private ServerHealthSnapshot? latest;
    private long sampledAt;
    private long transition;
    private bool disposed;

    internal ServerHealthSnapshot Read(Func<IEnumerable<(string Path,bool Shortcut)>> paths,CancellationToken cancellation){
        lock(this.gate){
            ObjectDisposedException.ThrowIf(this.disposed,this);
            cancellation.ThrowIfCancellationRequested();
            var now=Stopwatch.GetTimestamp();
            if(this.latest is not null&&Stopwatch.GetElapsedTime(this.sampledAt,now)<TimeSpan.FromSeconds(5)){return this.latest;}
            if(this.sampledAt!=0&&Stopwatch.GetElapsedTime(this.sampledAt,now)>TimeSpan.FromSeconds(15)){
                this.provider?.Dispose();
                this.provider=null;
                foreach(var state in this.states.Values){state.ResetStreak();}
            }
            var samples=this.ReadResources(cancellation).Concat(ReadStorage(paths(),cancellation)).ToArray();
            var metrics=new List<ServerHealthMetric>(samples.Length);
            foreach(var sample in samples){
                if(!this.states.TryGetValue(sample.Id,out var state)){this.states.Add(sample.Id,state=new());}
                if(state.Observe(sample.Level,sample.Kind=="Storage")){state.Transition=++this.transition;}
                metrics.Add(new(sample.Id,sample.Kind,sample.Target,sample.Percent,sample.FreeBytes,state.Level switch{2=>"critical",1=>"warning",_=>"normal"},state.Transition));
            }
            var observed=metrics.Select(metric=>metric.Id).ToHashSet(StringComparer.Ordinal);
            foreach(var missing in this.latest?.Metrics??[]){
                if(observed.Contains(missing.Id)){continue;}
                this.states[missing.Id].ResetStreak();
                if(missing.Severity!="normal"){metrics.Add(missing with{Percent=null,FreeBytes=null});}
                else{this.states.Remove(missing.Id);}
            }
            this.sampledAt=now;
            return this.latest=new(this.id,metrics.ToArray());
        }
    }
    private IEnumerable<HealthSample> ReadResources(CancellationToken cancellation){
        this.provider??=new(hostSummary:true);
        var reading=this.provider.Read(cancellation);
        var samples=reading.Samples.ToDictionary(sample=>sample.LaneId,StringComparer.Ordinal);
        yield return Percentage("host:cpu","CPU","",samples.GetValueOrDefault("host:cpu")?.Percent,85);
        yield return Percentage("host:memory","Memory","",samples.GetValueOrDefault("host:memory")?.Percent,85);
        var network=reading.Lanes.Where(lane=>lane.Kind=="NIC").ToArray();
        if(network.Length==0){yield return Percentage("network","Network","",null,80);}
        foreach(var lane in network){
            yield return Percentage(lane.Id,"Network",lane.Label,samples.GetValueOrDefault(lane.Id)?.Percent,80);
        }
    }
    private static HealthSample Percentage(string id,string kind,string target,double? percent,int warning)=>
        new(id,kind,target,percent,null,percent is null?null:percent>=95?2:percent>=warning?1:0);

    private static IEnumerable<HealthSample> ReadStorage(IEnumerable<(string Path,bool Shortcut)> paths,CancellationToken cancellation){
        var comparison=OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
        var known=new HashSet<string>(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
        var mounts=DriveInfo.GetDrives().OrderByDescending(drive=>drive.Name.Length).ToArray();
        foreach(var (path,shortcut) in paths){
            cancellation.ThrowIfCancellationRequested();
            HealthSample sample;
            try{
                var actual=ManagementPlacement.DirectoryPath(path,allowShortcut:shortcut);
                var volume=mounts.FirstOrDefault(drive=>actual.Equals(Path.TrimEndingDirectorySeparator(drive.Name),comparison)||
                    actual.StartsWith(Path.EndsInDirectorySeparator(drive.Name)?drive.Name:drive.Name+Path.DirectorySeparatorChar,comparison))
                    ??new DriveInfo(Path.GetPathRoot(actual)!);
                var free=volume.AvailableFreeSpace;
                var total=volume.TotalSize;
                var percent=total>0?100d*free/total:(double?)null;
                var level=percent<=5||free<=(1L<<30)?2:percent<=10||free<=(5L<<30)?1:0;
                sample=new("storage:"+volume.Name,"Storage",volume.Name,percent,free,level);
            }catch(Exception error) when(error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or COMException){
                sample=new("storage:unavailable:"+path,"Storage",path,null,null,null);
            }
            if(known.Add(sample.Id)){yield return sample;}
        }
    }
    public void Dispose(){
        lock(this.gate){
            this.disposed=true;
            this.provider?.Dispose();
        }
    }
    private sealed record HealthSample(string Id,string Kind,string Target,double? Percent,long? FreeBytes,int? Level);

    internal sealed class HealthState{
        private int warnings;
        private int criticals;
        private int lower;
        private int normal;
        internal int Level{get;private set;}
        internal long Transition{get;set;}

        internal bool Observe(int? sample,bool immediate){
            if(sample is null){this.ResetStreak();return false;}
            this.warnings=sample>=1?Math.Min(3,this.warnings+1):0;
            this.criticals=sample==2?Math.Min(3,this.criticals+1):0;
            this.normal=sample==0?Math.Min(3,this.normal+1):0;
            this.lower=sample<this.Level?this.lower+1:0;
            var previous=this.Level;
            if(immediate&&sample>this.Level){this.Level=sample.Value;}
            else if(this.criticals==3){this.Level=2;}
            else if(this.Level==0&&this.warnings==3){this.Level=1;}
            else if(this.normal==3){this.Level=0;}
            else if(this.Level==2&&this.lower==3){this.Level=1;this.lower=0;}
            return this.Level>previous;
        }
        internal void ResetStreak(){this.warnings=0;this.criticals=0;this.lower=0;this.normal=0;}
    }
}

public sealed partial class ManagementService{
    private readonly ServerHealthMonitor serverHealth=new();

    internal ServerHealthSnapshot ServerHealth(UserAccount actor,CancellationToken cancellation){
        lock(this.store.Gate){Require(this.CurrentActor(actor),"*",ManagementPermission.Manage);}
        var snapshot=this.serverHealth.Read(this.HealthStoragePaths,cancellation);
        lock(this.store.Gate){Require(this.CurrentActor(actor),"*",ManagementPermission.Manage);}
        return snapshot;
    }
    private IEnumerable<(string Path,bool Shortcut)> HealthStoragePaths(){
        yield return (this.store.Root,false);
        yield return (this.store.BuildWorkRoot,false);
        yield return (Path.Combine(this.store.Root,"backups"),true);
        string[] versions;
        lock(this.store.Gate){
            versions=this.store.PlacementRecords<DefinitionVersion>("active")
                .Where(version=>version.Definition.Kind==DefinitionKind.Database)
                .Select(version=>version.StoragePath).ToArray();
        }
        foreach(var storage in versions){
            var generation=HealthGenerationPath(this.store.Root,storage);
            if(generation is null){
                yield return (Path.Combine(this.store.Root,storage),false);
                continue;
            }
            var logical=Path.Combine(generation,"data");
            yield return (logical,false);
            var data=HealthDataPath(logical);
            if(data is null){continue;}
            yield return (Path.Combine(data,"store-v2"),false);
            yield return (Path.Combine(data,"wal-v2"),false);
        }
    }
    private static string? HealthGenerationPath(string root,string relative){
        try{return ManagementPlacement.GenerationPath(root,relative);}
        catch(Exception error) when(error is IOException or InvalidDataException or UnauthorizedAccessException or COMException){return null;}
    }
    private static string? HealthDataPath(string logical){
        try{return ManagementPlacement.DirectoryPath(logical);}
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or COMException){return null;}
    }
}
