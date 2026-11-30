using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Tsavorite.core;

namespace Seamless.Collections.Tsavorite.Scans;

internal sealed class IndexedScanNumaSamples(bool trackReadSource=false){
    private const int Limit=64;
    private const int NoNode=-1,DiskFrame=-2,ReadFailed=-3;
    private readonly int[] counts=new int[64-ReadFailed];
    private int remainingReads=Limit;
    private int diskMayHaveBeenUsed;
    internal IndexOverflowNumaSampler? Overflow{get;}=trackReadSource?null:new();
    internal bool NeedsDiskCheck=>trackReadSource&&Volatile.Read(ref this.diskMayHaveBeenUsed)==0;
    internal void MarkPossibleDiskRead()=>Volatile.Write(ref this.diskMayHaveBeenUsed,1);
    internal bool MayHaveReadFromDisk=>this.diskMayHaveBeenUsed!=0||this.counts[DiskFrame-ReadFailed]!=0;
    internal bool HasObservedMemoryOnly=>!this.MayHaveReadFromDisk&&this.counts[0]==0&&this.counts.AsSpan(-ReadFailed).ContainsAnyExcept(0);
    // ワーカー終了後に参照し、所在不明やディスク経由はノード別件数に混ぜない。
    internal ReadOnlySpan<int> MemoryNodeSamples=>this.counts.AsSpan(-ReadFailed);
    internal int SampledReads=>Limit-Math.Clamp(this.remainingReads,0,Limit);

    internal bool TryReserveRead()=>Volatile.Read(ref this.remainingReads)>0&&Interlocked.Decrement(ref this.remainingReads)>=0;

    internal void RecordRead(bool read,int node){
        if(!read){node=ReadFailed;}
        Interlocked.Increment(ref this.counts[node-ReadFailed]);
    }

    // Caller waits for all workers before recording the result.
    internal void SetTags(Activity activity){
        activity.SetTag("scan.log_numa.sampled_reads",this.counts.Sum());
        activity.SetTag("scan.log_numa.disk_frame_reads",this.counts[DiskFrame-ReadFailed]);
        activity.SetTag("scan.log_numa.unknown_reads",this.counts[NoNode-ReadFailed]);
        activity.SetTag("scan.log_numa.failed_reads",this.counts[0]);
        activity.SetTag("scan.log_numa.node_samples",Histogram(this.counts,-ReadFailed));
        var overflow=new int[64];
        var unknown=this.Overflow?.CopyNodeCounts(overflow)??0;
        activity.SetTag("scan.overflow_numa.sampled_buckets",overflow.Sum()+unknown);
        activity.SetTag("scan.overflow_numa.unknown_buckets",unknown);
        activity.SetTag("scan.overflow_numa.node_samples",Histogram(overflow,0));
    }

    private static string Histogram(int[] counts,int offset)=>string.Join(',',Enumerable.Range(0,64)
        .Where(node=>counts[node+offset]>0)
        .Select(node=>FormattableString.Invariant($"{node}={counts[node+offset]}")));
}
