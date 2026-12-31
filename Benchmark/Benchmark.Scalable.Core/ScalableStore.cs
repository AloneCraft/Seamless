using Seamless.Collections.Persisted;
using Seamless.Collections.Partitioned;
using Seamless.Execution;
using Seamless.Execution.Growth;

namespace Benchmark.Scalable.Core;

internal sealed class ScalableStore:IDisposable{
    private readonly global::Seamless.Collections.Partitioned.DictionaryStore<int,int>? table;
    public global::Seamless.Execution.Store Owner{get;}
    public ScalableData Data{get;}
    public ScalableStore(ScalableRequest request,string environment,ProfileSettings? settings=null,ResourceBudget? parentBudget=null){
        var options=request.CreateOptions(environment);
        var limits=request.CreateLimits();
        if(request.Kind==StoreKind.Memory){this.Owner=global::Seamless.Execution.Store.CreateMemory(limits:limits,options:options,parentBudget:parentBudget);}
        else{this.Owner=global::Seamless.Execution.Store.CreateTemporary(limits:limits,temporaryDirectory:request.TemporaryDirectory,options:options,parentBudget:parentBudget);}
        try{
            settings??=request.ExplicitSettings??new();
            if(request.Backend=="Persisted"){
                this.Data=new(this.Owner.CreatePersistedDictionary<int,int>("data",settings.InitialCapacity,settings.InitialDataBytes,tuning:global::Benchmark.Infrastructure.IOConfiguration.Parse(request.IOMode,request.AccessPattern),expectedCount:request.Count));
            }else{
                this.table=this.Owner.CreatePartitioned<int,int>("data",request.Count);
                this.Data=new(this.table.Create());
            }
        }catch{this.Owner.Dispose();throw;}
    }
    /// <summary>Partitioned には調整する設定がないので、空の設定を記録する。</summary>
    public ProfileResolution Resolution=>this.Owner.ResolvedProfiles.GetValueOrDefault("data")
        ??ScalableRequest.WithoutSettings(this.Owner.Options.Profile);
    public string Growth=>this.table is null?System.Text.Json.JsonSerializer.Serialize(this.Owner.GetGrowth("data").Descriptor):"{}";
    public ProfileSettings Current=>this.table is null?this.Owner.GetCurrentSettings("data"):this.Resolution.Settings;
    public void Dispose(){
        this.Data.Dispose();
        this.table?.Dispose();
        this.Owner.Dispose();
    }
}

internal sealed class ScalableData:IEnumerable<KeyValuePair<int,int>>,IDisposable{
    private readonly IReadOnlyDictionary<int,int> read;
    private readonly global::Seamless.Collections.Persisted.HashDictionary<int,int>? persisted;
    private readonly global::Seamless.Collections.Partitioned.Dictionary<int,int>? partitioned;
    public ScalableData(global::Seamless.Collections.Persisted.HashDictionary<int,int> data){this.read=data;this.persisted=data;}
    public ScalableData(global::Seamless.Collections.Partitioned.Dictionary<int,int> data){this.read=data;this.partitioned=data;}
    public int Count=>this.read.Count;
    public IEnumerable<int> Values=>this.read.Values;
    public bool CanRemove=>this.partitioned is not null;
    public int this[int key]{set=>this.Add(key,value);}
    public void Add(int key,int value){if(this.persisted is not null){this.persisted.Set(key,value);}else{this.partitioned![key]=value;}}
    public void Add(KeyValuePair<int,int> pair)=>this.Add(pair.Key,pair.Value);
    public bool Remove(int key)=>this.partitioned!.Remove(key);
    public bool TryGetValue(int key,out int value)=>this.read.TryGetValue(key,out value);
    public IEnumerator<KeyValuePair<int,int>> GetEnumerator()=>this.read.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()=>this.GetEnumerator();
    public void Dispose()=>((IDisposable)this.read).Dispose();
}
