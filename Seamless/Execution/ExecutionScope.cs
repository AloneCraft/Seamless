using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
namespace Seamless.Execution;
public sealed class ExecutionScope:IDisposable,IAsyncDisposable{
    private readonly object gate=new();
    private readonly HashSet<IDisposable> resources=[];
    private readonly ExecutionOptions options;
    private int active;
    private int ownerThread;
    private volatile bool disposed;
    private readonly Dictionary<string,(string Path,FileStream Lock)> temporaryDirectories=
        new(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
    private ExecutionScope? parentOwner;
    private Action? validate;
    public ExecutionScope(ExecutionOptions? options=null){
        this.options=options??new();
        ArgumentException.ThrowIfNullOrWhiteSpace(this.options.TemporaryDirectory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(this.options.MaximumQueryWorkers);
        this.Budget=this.options.ParentBudget?.CreateChild(this.options.MemoryLimitBytes,this.options.TemporaryStorageLimitBytes)
            ??new(this.options.MemoryLimitBytes,this.options.TemporaryStorageLimitBytes);
        this.Codecs=new();
    }
    public ResourceBudget Budget{get;}
    internal string TemporaryDirectory=>Path.GetFullPath(this.options.TemporaryDirectory);
    public CodecRegistry Codecs{get;private set;}
    public CancellationToken CancellationToken=>this.options.CancellationToken;
    public int MaximumQueryWorkers=>this.options.MaximumQueryWorkers;
    internal NumaScanPlacement? NumaScanPlacement=>this.options.NumaScanPlacement;
    internal NumaScanPlacement? AdaptiveNumaCountPlacement=>this.options.NumaCountObservationInterval>0?this.options.AdaptiveNumaCountPlacement:null;
    internal int NumaCountObservationInterval=>this.options.NumaCountObservationInterval;
    /// <summary>親予算と一時領域を共有し、親の終了時にも回収する作業ストアを作る。</summary>
    public Store CreateWorkStore(StoreLimits? limits=null,StoreOptions? options=null){
        this.ThrowIfUnavailable();
        limits??=new(){MemoryBytes=this.Budget.MemoryLimitBytes,DiskBytes=this.Budget.TemporaryStorageLimitBytes};
        return Store.CreateWork(this,limits,this.options.TemporaryDirectory,options);
    }
    /// <summary>親予算を共有し、排他・一時資源・型cacheを分ける。親は子の後始末も所有する。</summary>
    public ExecutionScope CreateChild(Action? validate=null,long? memoryLimitBytes=null){
        this.ThrowIfUnavailable();var limit=memoryLimitBytes??this.options.MemoryLimitBytes;ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var child=new ExecutionScope(this.options with{ParentBudget=this.Budget,MemoryLimitBytes=limit});
        try{
            child.Codecs=this.Codecs.Fork(child.Budget,child.CancellationToken);child.validate=()=>{this.ThrowIfUnavailable();validate?.Invoke();};child.parentOwner=this;this.Own(child);return child;
        }catch{child.Dispose();throw;}
    }
    internal bool IsDisposed=>this.disposed;
    public void ThrowIfUnavailable(){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        this.CancellationToken.ThrowIfCancellationRequested();
        this.validate?.Invoke();
    }
    public IDisposable Enter(){
        this.ThrowIfUnavailable();
        if(Interlocked.CompareExchange(ref this.active,1,0)!=0){throw new InvalidOperationException("Concurrent execution in one scope is not supported. Use a separate scope.");}
        try{this.ownerThread=Environment.CurrentManagedThreadId;this.ThrowIfUnavailable();return new Operation(this);}
        catch{Interlocked.Exchange(ref this.active,0);throw;}
    }
    public IDisposable EnterDependent(){
        this.ThrowIfUnavailable();
        if(Volatile.Read(ref this.active)==0){return this.Enter();}
        if(this.ownerThread!=Environment.CurrentManagedThreadId){throw new InvalidOperationException("Concurrent execution in one scope is not supported.");}
        Interlocked.Increment(ref this.active);
        return new Operation(this);
    }
    public OwnedBuffer Rent(int length){
        this.ThrowIfUnavailable();
        return new(this,length);
    }
    public OwnedBuffer Encode<T>(T value)=>this.Encode(value,this.Codecs.Get<T>());
    internal OwnedBuffer Encode<T>(T value,Codecs.IAdapter<T> codec){
        var buffer=this.Rent(codec.GetEncodedLength(value));
        try{codec.Encode(value,buffer.Memory.Span);return buffer;}
        catch{buffer.Dispose();throw;}
    }
    public OwnedValue<T> DecodeOwned<T>(ReadOnlySpan<byte> source){
        this.ThrowIfUnavailable();
        if(this.Codecs.Get<T>() is not Codecs.IOwnedAdapter<T> codec){throw new NotSupportedException("The codec does not provide retained value ownership.");}
        var owner=codec.DecodeOwned(source);
        try{owner.Attach(this);this.Own(owner);return owner;}catch{owner.Dispose();throw;}
    }
    public TemporaryFile CreateTemporaryFile()=>this.CreateTemporaryFile(null);
    internal TemporaryFile CreateTemporaryFile(string? root)=>this.CreateTemporaryFile(root,null);
    internal TemporaryFile CreateTemporaryFile(string? root,SequentialTemporaryFiles? sequentialFiles){
        this.ThrowIfUnavailable();
        var parent=Path.TrimEndingDirectorySeparator(Path.GetFullPath(root??this.options.TemporaryDirectory));
        if((sequentialFiles??this.options.SequentialTemporaryFiles) is{} reuse){return reuse.Create(this,parent);}
        lock(this.gate){
            var file=new TemporaryFile(this,this.AllocateTemporaryFilePath(parent));
            this.resources.Add(file);
            return file;
        }
    }
    internal string AllocateTemporaryFilePath(string parent){
        lock(this.gate){
            this.ThrowIfUnavailable();
            if(!this.temporaryDirectories.TryGetValue(parent,out var directory)){
                var path=Path.Combine(parent,"scope-"+Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(path);
                FileStream? lease=null;
                try{
                    lease=new FileStream(Path.Combine(path,"owner.lock"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.Delete);
                    File.WriteAllText(Path.Combine(path,"owner.json"),JsonSerializer.Serialize(new{Format="seamless-execution-v1",Id=Path.GetFileName(path),ProcessId=Environment.ProcessId,CreatedAt=DateTimeOffset.UtcNow}));
                    directory=(path,lease);
                    this.temporaryDirectories.Add(parent,directory);
                }catch{
                    if(lease is null){OwnedDirectory.Delete(path);}
                    else{OwnedDirectory.Delete(path,lease);}
                    throw;
                }
            }
            return Path.Combine(directory.Path,Guid.NewGuid().ToString("N")+".tmp");
        }
    }
    public void Own(IDisposable resource){
        ArgumentNullException.ThrowIfNull(resource);
        lock(this.gate){this.ThrowIfUnavailable();this.resources.Add(resource);}
    }
    public void Release(IDisposable resource){lock(this.gate){this.resources.Remove(resource);}}
    public void Dispose(){
        try{
        lock(this.gate){
            if(this.disposed){return;}
            this.disposed=true;
            List<Exception>? errors=null;
            while(this.resources.Count>0){
                var resource=this.resources.First();this.resources.Remove(resource);
                try{resource.Dispose();}catch(Exception error){(errors??=[]).Add(error);}
            }
            foreach(var directory in this.temporaryDirectories.Values){
                try{OwnedDirectory.Delete(directory.Path,directory.Lock);}
                catch(Exception error){(errors??=[]).Add(error);}
            }
            this.temporaryDirectories.Clear();
            if(errors is not null){throw new AggregateException("Execution scope cleanup failed.",errors);}
        }
        }finally{this.parentOwner?.Release(this);}
    }
    public ValueTask DisposeAsync(){this.Dispose();return ValueTask.CompletedTask;}
    private sealed class Operation(ExecutionScope scope):IDisposable{
        private ExecutionScope? scope=scope;
        public void Dispose(){
            var owner=Interlocked.Exchange(ref this.scope,null);
            if(owner is not null){Interlocked.Decrement(ref owner.active);}
        }
    }
}
