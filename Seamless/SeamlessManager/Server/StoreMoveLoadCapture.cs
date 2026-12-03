using System.ComponentModel;
using System.Diagnostics;
using Seamless.Execution;

namespace Seamless.Management.Server;

internal sealed class StoreMoveLoadCapture:IDisposable{
    private OsResourceHeatProvider? provider;
    private IReadOnlySet<string>? source,destination;
    private DateTimeOffset started;

    internal void Start(string sourcePath,string destinationPath,CancellationToken cancellation){
        if(!OperatingSystem.IsWindows()&&!OperatingSystem.IsLinux()){return;}
        this.source=Identify(sourcePath);
        this.destination=Identify(destinationPath);
        try{
            this.provider=new(hostSummary:true,summaryStorage:true);
            this.started=DateTimeOffset.UtcNow;
            this.provider.Read(cancellation);
        }catch(OperationCanceledException) when(cancellation.IsCancellationRequested){this.Dispose();}
        catch(Exception error) when(IsObservationFailure(error)){
            Trace.TraceWarning("Store move load observation could not start: {0}",error.GetType().Name);
            this.Dispose();
        }
    }

    internal PhysicalStoreMoveLoad? Finish(CancellationToken cancellation){
        if(this.provider is null||cancellation.IsCancellationRequested){return null;}
        try{
            var reading=this.provider.Read(cancellation);
            return Summarize(reading,this.started,DateTimeOffset.UtcNow,this.source,this.destination);
        }catch(OperationCanceledException) when(cancellation.IsCancellationRequested){return null;}
        catch(Exception error) when(IsObservationFailure(error)){
            Trace.TraceWarning("Store move load observation could not finish: {0}",error.GetType().Name);
            return null;
        }
    }

    internal static PhysicalStoreMoveLoad Summarize(ResourceHeatReading reading,DateTimeOffset started,DateTimeOffset finished,
        IReadOnlySet<string>? source,IReadOnlySet<string>? destination){
        var samples=reading.Samples.ToLookup(sample=>sample.LaneId,StringComparer.Ordinal);
        var counters=reading.Lanes.Where(lane=>lane.Kind=="Storage"&&lane.Scope=="Host"&&lane.Unit=="BytesPerSecond")
            .ToLookup(lane=>(lane.PhysicalResourceId,lane.Metric));
        var disks=(source??Enumerable.Empty<string>()).Union(destination??Enumerable.Empty<string>(),StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(device=>new PhysicalStoreMoveDiskLoad(device,source?.Contains(device)==true,destination?.Contains(device)==true,
                DiskValue(device,"ReadBytesPerSecond"),DiskValue(device,"WriteBytesPerSecond"))).ToArray();
        double? cpu=null;
        if(SingleSample("host:cpu")?.Percent is >=0 and <=100 and var percent){cpu=percent;}
        return new(started,finished,cpu,source is{Count:>0},destination is{Count:>0},disks);

        double? DiskValue(string device,string metric){
            if(counters[(device,metric)].Take(2).ToArray() is [var lane]){
                var value=SingleSample(lane.Id)?.Value;
                if(value is{} observed&&double.IsFinite(observed)&&observed>=0){return observed;}
            }
            return null;
        }

        ResourceSample? SingleSample(string id){
            if(samples[id].Take(2).ToArray() is [var sample]&&sample.State=="Available"&&sample.Evidence=="Observed"&&
                sample.Aggregation=="WindowAggregate"&&sample.EndTimestamp>sample.StartTimestamp){return sample;}
            return null;
        }
    }

    private static IReadOnlySet<string>? Identify(string path){
        try{return PhysicalDiskIdentity.Resolve(path);}
        catch(Exception error) when(IsObservationFailure(error)){
            Trace.TraceWarning("Store move load disk identification failed: {0}",error.GetType().Name);
            return null;
        }
    }

    private static bool IsObservationFailure(Exception error)=>
        error is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception or NotSupportedException or FormatException or OverflowException;

    public void Dispose(){this.provider?.Dispose();this.provider=null;}
}
