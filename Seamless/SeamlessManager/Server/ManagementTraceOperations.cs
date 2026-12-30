namespace Seamless.Management.Server;

public sealed partial class ConcurrentManagementOperations{
    public Task<PhysicalInterferenceReport> SurveyPhysicalInterferenceAsync(PhysicalInterferenceRequest request,CancellationToken cancellationToken=default)=>this.InvokeAsync(()=>this.service.SurveyPhysicalInterferenceAsync(this.owner,request,cancellationToken),cancellationToken).Unwrap();
    public Task<PhysicalCoreMeasurement> MeasurePhysicalCoresAsync(PhysicalCorePair pair,CancellationToken cancellationToken=default)=>this.InvokeAsync(()=>this.service.MeasurePhysicalCoresAsync(this.owner,pair,cancellationToken),cancellationToken).Unwrap();
    public Task<PhysicalPairSmokeResult> MeasurePhysicalPairSmokeAsync(PhysicalPairSmokeRequest request,CancellationToken cancellationToken=default)=>this.InvokeAsync(()=>this.service.MeasurePhysicalPairSmokeAsync(this.owner,request,cancellationToken),cancellationToken).Unwrap();
    public Task<PhysicalCacheProbeReading> MeasurePhysicalCacheAsync(PhysicalCacheProbeRequest request,CancellationToken cancellationToken=default)=>this.InvokeAsync(()=>this.service.MeasurePhysicalCacheAsync(this.owner,request,cancellationToken),cancellationToken).Unwrap();
    public Task<PhysicalMemoryProbeReading> MeasurePhysicalMemoryAsync(PhysicalMemoryProbeRequest request,CancellationToken cancellationToken=default)=>this.InvokeAsync(()=>this.service.MeasurePhysicalMemoryAsync(this.owner,request,cancellationToken),cancellationToken).Unwrap();
    public Task<PhysicalDiskProbeReading> MeasurePhysicalDiskAsync(PhysicalDiskProbeRequest request,CancellationToken cancellationToken=default)=>this.InvokeAsync(()=>this.service.MeasurePhysicalDiskAsync(this.owner,request,cancellationToken),cancellationToken).Unwrap();
    public Task<PhysicalHostReading> ReadPhysicalHostAsync(CancellationToken cancellationToken=default)=>this.InvokeAsync(()=>this.service.ReadPhysicalHostAsync(this.owner,cancellationToken),cancellationToken).Unwrap();
    public Task<PhysicalStoreMoveStatus> StartStoreMoveAsync(PhysicalStoreMoveRequest request,CancellationToken cancellationToken=default)=>this.InvokeAsync(()=>this.service.StartStoreMove(this.owner,request,cancellationToken),cancellationToken);
    public Task<PhysicalStoreMoveStatus[]> ReadStoreMovesAsync(CancellationToken cancellationToken=default)=>this.ReadAuthenticatedStoreMovesAsync(()=>this.owner,cancellationToken);
    internal async Task<PhysicalStoreMoveStatus[]> ReadAuthenticatedStoreMovesAsync(Func<UserAccount> authenticate,CancellationToken cancellationToken){
        using var cancellation=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,this.stopping.Token);
        return await this.InvokeTaskAsync(()=>this.service.ReadStoreMovesAsync(authenticate(),cancellation.Token),cancellation.Token).ConfigureAwait(false);
    }
    public Task<PhysicalStorePlacementComparison?> StorePlacementComparisonAsync(PhysicalStorePlacementRequest request,CancellationToken cancellationToken=default)=>
        this.InvokeAsync(()=>this.service.StorePlacementComparison(this.owner,request,cancellationToken),cancellationToken);
    public Task<ResourceHeatReadResult> QueryResourceHeatAsync(ResourceHeatQuery query,CancellationToken cancellationToken=default)=>this.InvokeAsync(()=>this.service.QueryResourceHeatAsync(this.owner,query,cancellationToken),cancellationToken).Unwrap();
    public Task<QueryTracePage> QueryTraceAsync(QueryTraceQuery query,CancellationToken cancellationToken=default)=>
        this.InvokeAsync(()=>this.service.QueryTraceAsync(this.owner,query,cancellationToken),cancellationToken).Unwrap();
    public Task<QueryTraceWatchResult> WatchQueryTraceAsync(QueryTraceWatchQuery query,CancellationToken cancellationToken=default)=>
        this.WatchAuthenticatedTraceAsync(()=>this.owner,query,cancellationToken);
    internal async Task<QueryTraceWatchResult> WatchAuthenticatedTraceAsync(Func<UserAccount> authenticate,QueryTraceWatchQuery query,CancellationToken cancellationToken){
        using var cancellation=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,this.stopping.Token);
        using var watch=await this.InvokeAsync(()=>this.service.BeginQueryTraceWatch(authenticate(),query),cancellation.Token).ConfigureAwait(false);
        // 通知待ちには通常のDB実行枠を保持しない。
        var result=await watch.WaitAsync(cancellation.Token).ConfigureAwait(false);
        return await this.InvokeAsync(()=>{this.service.AuthorizeQueryTrace(authenticate());return result;},cancellation.Token).ConfigureAwait(false);
    }
}
public sealed partial class InProcessManagementHost{
    public Task<PhysicalInterferenceReport> SurveyPhysicalInterferenceAsync(PhysicalInterferenceRequest request,CancellationToken cancellationToken=default)=>this.InvokeAsync((service,user)=>service.SurveyPhysicalInterferenceAsync(user,request,cancellationToken),cancellationToken).AsTask().Unwrap();
    public Task<PhysicalCoreMeasurement> MeasurePhysicalCoresAsync(PhysicalCorePair pair,CancellationToken cancellationToken=default)=>this.InvokeAsync((service,user)=>service.MeasurePhysicalCoresAsync(user,pair,cancellationToken),cancellationToken).AsTask().Unwrap();
    public Task<PhysicalPairSmokeResult> MeasurePhysicalPairSmokeAsync(PhysicalPairSmokeRequest request,CancellationToken cancellationToken=default)=>this.InvokeAsync((service,user)=>service.MeasurePhysicalPairSmokeAsync(user,request,cancellationToken),cancellationToken).AsTask().Unwrap();
    public Task<PhysicalCacheProbeReading> MeasurePhysicalCacheAsync(PhysicalCacheProbeRequest request,CancellationToken cancellationToken=default)=>this.InvokeAsync((service,user)=>service.MeasurePhysicalCacheAsync(user,request,cancellationToken),cancellationToken).AsTask().Unwrap();
    public Task<PhysicalMemoryProbeReading> MeasurePhysicalMemoryAsync(PhysicalMemoryProbeRequest request,CancellationToken cancellationToken=default)=>this.InvokeAsync((service,user)=>service.MeasurePhysicalMemoryAsync(user,request,cancellationToken),cancellationToken).AsTask().Unwrap();
    public Task<PhysicalDiskProbeReading> MeasurePhysicalDiskAsync(PhysicalDiskProbeRequest request,CancellationToken cancellationToken=default)=>this.InvokeAsync((service,user)=>service.MeasurePhysicalDiskAsync(user,request,cancellationToken),cancellationToken).AsTask().Unwrap();
    public Task<PhysicalHostReading> ReadPhysicalHostAsync(CancellationToken cancellationToken=default)=>this.InvokeAsync((service,user)=>service.ReadPhysicalHostAsync(user,cancellationToken),cancellationToken).AsTask().Unwrap();
    public Task<PhysicalStoreMoveStatus> StartStoreMoveAsync(PhysicalStoreMoveRequest request,CancellationToken cancellationToken=default)=>this.InvokeAsync((service,user)=>service.StartStoreMove(user,request,cancellationToken),cancellationToken).AsTask();
    public Task<PhysicalStoreMoveStatus[]> ReadStoreMovesAsync(CancellationToken cancellationToken=default)=>this.InvokeAsync((service,user)=>service.ReadStoreMovesAsync(user,cancellationToken),cancellationToken).AsTask().Unwrap();
    public Task<PhysicalStorePlacementComparison?> StorePlacementComparisonAsync(PhysicalStorePlacementRequest request,CancellationToken cancellationToken=default)=>
        this.InvokeAsync((service,user)=>service.StorePlacementComparison(user,request,cancellationToken),cancellationToken).AsTask();
    public Task<ResourceHeatReadResult> QueryResourceHeatAsync(ResourceHeatQuery query,CancellationToken cancellationToken=default)=>this.InvokeAsync((service,user)=>service.QueryResourceHeatAsync(user,query,cancellationToken),cancellationToken).AsTask().Unwrap();
    public Task<QueryTracePage> QueryTraceAsync(QueryTraceQuery query,CancellationToken cancellationToken=default)=>
        this.InvokeAsync((service,user)=>service.QueryTraceAsync(user,query,cancellationToken),cancellationToken).AsTask().Unwrap();
    public async Task<QueryTraceWatchResult> WatchQueryTraceAsync(QueryTraceWatchQuery query,CancellationToken cancellationToken=default){
        using var watch=await this.InvokeAsync((service,user)=>service.BeginQueryTraceWatch(user,query),cancellationToken).ConfigureAwait(false);
        var result=await watch.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await this.InvokeAsync((service,user)=>{service.AuthorizeQueryTrace(user);return result;},cancellationToken).ConfigureAwait(false);
    }
}
