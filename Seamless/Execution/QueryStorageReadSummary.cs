using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Tsavorite.core;

namespace Seamless.Execution;

/// <summary>診断試行で発行したTsavoriteログのデバイス読取。</summary>
public sealed record QueryStorageReadSummary(int PeakInFlight,int Pending,QueryStorageReadSummary.ReadGroup[] Groups){
    public string? RuntimeIdentity{get;init;}
    public string? OperatingSystem{get;init;}
    public string? Architecture{get;init;}
    public int? LogicalProcessors{get;init;}

    public sealed record ReadGroup(string LogFile,string DeviceType,uint RequestBytes,long Requests,long Completed,long Failed,
        long CompletedBytes,long AdjacentRequests,double CompletionMilliseconds){
        public int? PeakInFlight{get;init;}
        public bool? OtherGroupsOverlapped{get;init;}
        public string[]? PhysicalDeviceIds{get;init;}
    }
}

internal sealed class QueryStorageReadProbe:IDisposable{
    private static readonly AsyncLocal<QueryStorageReadProbe?> ambient=new();
    private readonly object gate=new();
    private readonly Dictionary<(string File,string Device,uint Bytes),Group> groups=[];
    private readonly Dictionary<string,(int? Segment,ulong Next)> lastByLog=new(StringComparer.Ordinal);
    private readonly HashSet<Group> active=[];
    private int inFlight;
    private int peakInFlight;

    private QueryStorageReadProbe(){}
    internal static QueryStorageReadProbe? Current=>ambient.Value;
    internal static QueryStorageReadProbe Begin(){
        if(Current is not null){throw new InvalidOperationException("A storage read probe is already active.");}
        var probe=new QueryStorageReadProbe();
        ambient.Value=probe;
        return probe;
    }

    internal object Issue(IDevice device,int? segment,ulong offset,uint bytes,DeviceIOCompletionCallback callback,object context){
        var key=(device.FileName,device.GetType().Name,bytes);
        Group group;
        lock(this.gate){
            if(!this.groups.TryGetValue(key,out group!)){group=new();this.groups.Add(key,group);}
            group.Requests++;
            foreach(var pending in this.active){
                if(ReferenceEquals(pending,group)){continue;}
                pending.OtherGroupsOverlapped=true;
                group.OtherGroupsOverlapped=true;
            }
            this.active.Add(group);
            group.InFlight++;
            group.PeakInFlight=Math.Max(group.PeakInFlight,group.InFlight);
            if(this.lastByLog.TryGetValue(key.FileName,out var prior)&&prior.Segment==segment&&prior.Next==offset){
                group.AdjacentRequests++;
            }
            this.lastByLog[key.FileName]=(segment,offset+bytes);
            this.inFlight++;
            this.peakInFlight=Math.Max(this.peakInFlight,this.inFlight);
        }
        return new Completion(this,group,callback,context,Stopwatch.GetTimestamp());
    }

    internal static void Complete(uint error,uint bytes,object context,Exception exception){
        var completion=(Completion)context;
        var elapsed=Stopwatch.GetTimestamp()-completion.Started;
        lock(completion.Probe.gate){
            completion.Group.Completed++;
            if(error!=0||exception is not null){completion.Group.Failed++;}
            else{completion.Group.CompletedBytes+=bytes;}
            completion.Group.CompletionTicks+=elapsed;
            completion.Group.InFlight--;
            if(completion.Group.InFlight==0){completion.Probe.active.Remove(completion.Group);}
            completion.Probe.inFlight--;
        }
        completion.Callback(error,bytes,completion.Context,exception);
    }

    internal QueryStorageReadSummary Snapshot(){
        QueryStorageReadSummary snapshot;
        lock(this.gate){
            snapshot=new(this.peakInFlight,this.inFlight,this.groups.OrderBy(item=>item.Key.File,StringComparer.Ordinal)
                .ThenBy(item=>item.Key.Device,StringComparer.Ordinal).ThenBy(item=>item.Key.Bytes).Select(item=>new QueryStorageReadSummary.ReadGroup(
                    item.Key.File,item.Key.Device,item.Key.Bytes,item.Value.Requests,item.Value.Completed,item.Value.Failed,
                    item.Value.CompletedBytes,item.Value.AdjacentRequests,Stopwatch.GetElapsedTime(0,item.Value.CompletionTicks).TotalMilliseconds){
                        PeakInFlight=item.Value.PeakInFlight,OtherGroupsOverlapped=item.Value.OtherGroupsOverlapped
                    }).ToArray());
        }
        var disksByDirectory=new Dictionary<string,string[]?>(StringComparer.Ordinal);
        return snapshot with{
            RuntimeIdentity=ProfileEvidence.Current.LibraryVersion,OperatingSystem=RuntimeInformation.OSDescription,
            Architecture=RuntimeInformation.ProcessArchitecture.ToString(),LogicalProcessors=Environment.ProcessorCount,
            Groups=snapshot.Groups.Select(group=>group with{PhysicalDeviceIds=FindDisks(group.LogFile)}).ToArray()
        };

        string[]? FindDisks(string path){
            if(Path.GetDirectoryName(path) is not{} directory||!Path.IsPathFullyQualified(directory)){return null;}
            if(!disksByDirectory.TryGetValue(directory,out var disks)){
                disks=PhysicalDiskIdentity.Resolve(directory,stable:true)?.Order(StringComparer.Ordinal).ToArray();
                disksByDirectory.Add(directory,disks);
            }
            return disks;
        }
    }

    public void Dispose(){
        if(ReferenceEquals(ambient.Value,this)){ambient.Value=null;}
    }

    private sealed class Group{
        internal long Requests,Completed,Failed,CompletedBytes,AdjacentRequests,CompletionTicks;
        internal int InFlight,PeakInFlight;
        internal bool OtherGroupsOverlapped;
    }

    private sealed record Completion(QueryStorageReadProbe Probe,Group Group,DeviceIOCompletionCallback Callback,object Context,long Started);
}
