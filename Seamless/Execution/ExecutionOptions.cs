using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
namespace Seamless.Execution;
public sealed record ExecutionOptions{
    public ResourceBudget? ParentBudget{get;init;}
    public long MemoryLimitBytes{get;init;}=256L*1024*1024;
    public long TemporaryStorageLimitBytes{get;init;}=16L*1024*1024*1024;
    public string TemporaryDirectory{get;init;}=Path.Combine(Path.GetTempPath(),"Seamless","Execution");
    public CancellationToken CancellationToken{get;init;}
    public int MaximumQueryWorkers{get;init;}=Math.Max(1,Environment.ProcessorCount);
    internal NumaScanPlacement? NumaScanPlacement{get;init;}
    internal NumaScanPlacement? AdaptiveNumaCountPlacement{get;init;}
    internal int NumaCountObservationInterval{get;init;}=NumaCountPolicy.ComparisonInterval;
    public DateTime? StatementTimestamp{get;init;}
    internal SequentialTemporaryFiles? SequentialTemporaryFiles{get;init;}
}
public enum ResourceLimitKind{Memory,TemporaryStorage,SingleElement}
public sealed class ResourceLimitException(ResourceLimitKind kind,long requestedBytes,long limitBytes):InvalidOperationException($"Resource limit exceeded: {kind}; requested={requestedBytes}; limit={limitBytes}."){
    public ResourceLimitKind Kind{get;}=kind;
    public long RequestedBytes{get;}=requestedBytes;
    public long LimitBytes{get;}=limitBytes;
}
public sealed class CodecUnavailableException:NotSupportedException{
    public Type ValueType{get;}
    public CodecUnavailableException(Type type):base($"No deterministic codec is registered for {type}. Register a codec, or provide an explicit equality comparer for keys."){
        this.ValueType=type;
    }
    /// <summary>形はあっても書けない型。<paramref name="reason"/> に理由を書く。</summary>
    internal CodecUnavailableException(Type type,string reason):base(reason){
        this.ValueType=type;
    }
}
