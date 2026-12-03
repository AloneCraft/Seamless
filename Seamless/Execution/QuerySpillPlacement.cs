using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Seamless.Execution;

internal enum QueryStorageResidency:byte{Resident=1,PartiallyResident,Evicted}

internal interface IQueryStorageSource{
    string? StorageDirectory{get;}
    ResourceBudget? StorageBudget{get;}
    // 論理件数はページの常駐状態と独立。管理値が不明なときは走査しない。
    bool TryGetKnownRowCount(out long rows){
        rows=0;
        return false;
    }
    bool TryGetStorageWorkload(out long rows,out bool evicted);
    bool TryGetJoinStorageWorkload(out long rows,out QueryStorageResidency residency){
        if(this.TryGetStorageWorkload(out rows,out var evicted)){
            residency=evicted?QueryStorageResidency.Evicted:QueryStorageResidency.Resident;
            return true;
        }
        residency=default;
        return false;
    }
}

internal sealed record QueryPlacementPath(string Path,string Volume,string[] Disks,string? WorkRoot,long AvailableBytes,bool UseForSource=true,bool VolumeOnly=false);
internal sealed record QueryPlacementRule(string Operation,string Shape,string SourceVolume,string TargetVolume,long Rows,bool Evicted,long MemoryBytes){
    internal QueryPlacementCalibration? Calibration{get;init;}
}
internal readonly record struct QueryPlacementCalibration(DateTimeOffset MeasuredAt,int Runs,double DefaultMilliseconds,double AlternateMilliseconds);
internal readonly record struct QuerySpillPlacementChoice(string? Directory,string Reason,string? SourceVolume=null,
    string? ActualVolume=null,QueryPlacementRule? Rule=null);

internal sealed class QueryPlacementState{
    private QueryPlacementSnapshot? current;
    internal QueryPlacementSnapshot? Current=>Volatile.Read(ref this.current);
    internal void Publish(QueryPlacementSnapshot snapshot)=>Volatile.Write(ref this.current,snapshot);
}

internal sealed class QueryPlacementSnapshot{
    private static readonly StringComparison PathComparison=OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
    private readonly PathEntry[] paths;
    private readonly Dictionary<RuleKey,QueryPlacementRule> rules;

    internal QueryPlacementSnapshot(IEnumerable<QueryPlacementPath> paths,IEnumerable<QueryPlacementRule> rules){
        this.paths=paths.Select(path=>new PathEntry(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Path)),
                path.Volume,new(path.Disks,StringComparer.Ordinal),path.WorkRoot,path.AvailableBytes,path.UseForSource,path.VolumeOnly))
            .OrderByDescending(path=>path.Path.Length).ToArray();
        this.rules=rules.ToDictionary(rule=>new RuleKey(rule.Operation,rule.Shape,rule.SourceVolume,rule.Rows,rule.Evicted,rule.MemoryBytes));
    }

    internal bool HasRules=>this.rules.Count!=0;

    internal string? Select(string input,string currentRoot,string operation,string shape,long rows,bool evicted,long memoryBytes,long requiredBytes)=>
        this.SelectPlacement(input,currentRoot,operation,shape,rows,evicted,memoryBytes,requiredBytes).Directory;

    internal QuerySpillPlacementChoice SelectPlacement(string input,string currentRoot,string operation,string shape,long rows,bool evicted,long memoryBytes,long requiredBytes){
        var source=Find(input);
        var current=Find(currentRoot,requireObservedPath:true);
        if(source is not{UseForSource:true}||current is null||source.Volume!=current.Volume||
            source.Disks.Count==0||!source.Disks.SetEquals(current.Disks)){
            return new(null,"SourcePlacementUnverified",source?.Volume,current?.Volume);
        }
        if(!this.rules.TryGetValue(new(operation,shape,source.Volume,rows,evicted,memoryBytes),out var rule)){
            return new(null,"NoMatchingPlacementCalibration",source.Volume,current.Volume);
        }
        var directory=QuerySpillPlacement.Select(source.Disks,this.paths.Where(path=>path.WorkRoot is not null&&path.Volume==rule.TargetVolume)
            .Select(path=>(path.WorkRoot!,path.AvailableBytes,(IReadOnlySet<string>?)path.Disks)),requiredBytes);
        return directory is null
            ? new(null,"CalibratedVolumeUnavailable",source.Volume,current.Volume,rule)
            : new(directory,"MatchedPlacementCalibration",source.Volume,rule.TargetVolume,rule);
    }

    private PathEntry? Find(string path,bool requireObservedPath=false){
        var full=Path.GetFullPath(path).AsSpan();
        foreach(var entry in this.paths){
            if(ContainsPath(entry.Path,full)){
                return requireObservedPath&&entry.VolumeOnly&&full.Length!=entry.Path.Length?null:entry;
            }
        }
        return null;
    }

    internal static bool ContainsPath(string root,ReadOnlySpan<char> full)=>
        full.StartsWith(root.AsSpan(),PathComparison)&&(full.Length==root.Length||Path.EndsInDirectorySeparator(root)||
            full[root.Length]==Path.DirectorySeparatorChar||full[root.Length]==Path.AltDirectorySeparatorChar);

    private sealed record PathEntry(string Path,string Volume,HashSet<string> Disks,string? WorkRoot,long AvailableBytes,bool UseForSource,bool VolumeOnly);
    private readonly record struct RuleKey(string Operation,string Shape,string SourceVolume,long Rows,bool Evicted,long MemoryBytes);
}

internal static class QuerySpillPlacement{
    internal const string GroupBy="GroupBy";
    internal const string SharedWhere="SharedWhere";
    internal const string OrderBy="OrderBy";
    internal const string MergeRuns="sequential-runs-and-merge";

    internal static QuerySpillPlacementChoice SelectPlacement(IQueryStorageSource? source,ResourceBudget? queryBudget,string operation,
        string shape,string currentRoot,long memoryBytes,long requiredBytes)=>
        source is null?new(null,"InputStorageUnknown"):
            SelectMeasured(Snapshot(source,queryBudget),source,operation,shape,currentRoot,memoryBytes,requiredBytes);

    internal static QueryPlacementSnapshot? Snapshot(IQueryStorageSource source,ResourceBudget? queryBudget=null){
        var owner=source.StorageBudget?.QueryPlacement;
        var query=queryBudget?.QueryPlacement;
        return owner is not null&&query is not null&&!ReferenceEquals(owner,query)?null:(owner??query)?.Current;
    }

    internal static QuerySpillPlacementChoice SelectMeasured(QueryPlacementSnapshot? snapshot,IQueryStorageSource source,string operation,
        string shape,string currentRoot,long memoryBytes,long requiredBytes){
        if(snapshot is not{HasRules:true}){return new(null,"NoPlacementCalibration");}
        if(source.StorageDirectory is not{} input||!source.TryGetStorageWorkload(out var rows,out var evicted)){
            return new(null,"InputStorageUnknown");
        }
        return snapshot.SelectPlacement(input,currentRoot,operation,shape,rows,evicted,memoryBytes,requiredBytes);
    }

    internal static void RecordOpened(string kind,QuerySpillPlacementChoice choice){
        if(QueryProfiler.Current is not{} profiler){return;}
        var alternate=choice.Directory is not null;
        var rule=choice.Rule;
        var measurement=rule?.Calibration;
        profiler.RecordDecision(new(kind,null,alternate?"SeparateVolume":"DefaultWorkDirectory",choice.Reason,[
            new("DefaultWorkDirectory",alternate?"Available":"Selected",alternate?"EligibleDefaultWorkDirectory":choice.Reason),
            new("SeparateVolume",alternate?"Selected":"Excluded",choice.Reason)
        ]){
            SourceVolume=choice.SourceVolume,ActualVolume=choice.ActualVolume,CandidateVolume=rule?.TargetVolume,
            CalibrationMeasuredAt=measurement?.MeasuredAt,
            Calibration=measurement is{} values&&rule is not null?[
                new("DefaultPlacementElapsed",values.DefaultMilliseconds,"ms","PriorMeasurement"),
                new("AlternatePlacementElapsed",values.AlternateMilliseconds,"ms","PriorMeasurement"),
                new("PlacementTrials",values.Runs,"trials","PriorMeasurement"),
                new("InputRows",rule.Rows,"rows","ExecutionShape"),
                new("MemoryLimit",rule.MemoryBytes,"bytes","ExecutionShape")
            ]:null
        });
    }

    internal static string? Select(IReadOnlySet<string> input,
        IEnumerable<(string Root,long Available,IReadOnlySet<string>? Disks)> candidates,long requiredBytes){
        if(input.Count==0){return null;}
        string? selected=null;
        long capacity=-1;
        foreach(var candidate in candidates){
            if(candidate.Available<requiredBytes||candidate.Disks is not{Count:>0} disks||input.Overlaps(disks)){continue;}
            if(candidate.Available>capacity||
                candidate.Available==capacity&&string.CompareOrdinal(candidate.Root,selected)<0){
                selected=candidate.Root;
                capacity=candidate.Available;
            }
        }
        return selected;
    }
}
