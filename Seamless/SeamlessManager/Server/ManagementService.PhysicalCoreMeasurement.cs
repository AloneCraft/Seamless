namespace Seamless.Management.Server;

public sealed partial class ManagementService{
    public Task<PhysicalInterferenceReport> SurveyPhysicalInterferenceAsync(UserAccount user,PhysicalInterferenceRequest request,CancellationToken cancellation)=>
        this.RunPhysicalMeasurementAsync(user,token=>PhysicalCoreProbe.Survey(this.store.Root,this.store.PhysicalInterferenceFingerprint(),request,token),cancellation);

    public Task<PhysicalCoreMeasurement> MeasurePhysicalCoresAsync(UserAccount user,PhysicalCorePair pair,CancellationToken cancellation)=>
        this.RunPhysicalMeasurementAsync(user,token=>PhysicalCoreProbe.Measure(pair,token),cancellation);

    public Task<PhysicalPairSmokeResult> MeasurePhysicalPairSmokeAsync(UserAccount user,PhysicalPairSmokeRequest request,CancellationToken cancellation)=>
        this.RunPhysicalMeasurementAsync(user,token=>PhysicalCoreProbe.MeasurePairSmoke(request,token),cancellation);

    public Task<PhysicalCacheProbeReading> MeasurePhysicalCacheAsync(UserAccount user,PhysicalCacheProbeRequest request,CancellationToken cancellation)=>
        this.RunPhysicalMeasurementAsync(user,token=>PhysicalCoreProbe.MeasureCache(request,token),cancellation);

    public Task<PhysicalMemoryProbeReading> MeasurePhysicalMemoryAsync(UserAccount user,PhysicalMemoryProbeRequest request,CancellationToken cancellation)=>
        this.RunPhysicalMeasurementAsync(user,token=>PhysicalCoreProbe.MeasureMemory(request,token),cancellation);

    public Task<PhysicalDiskProbeReading> MeasurePhysicalDiskAsync(UserAccount user,PhysicalDiskProbeRequest request,CancellationToken cancellation)=>
        this.RunPhysicalMeasurementAsync(user,token=>PhysicalCoreProbe.MeasureDisk(request,token),cancellation);

    private async Task<TResult> RunPhysicalMeasurementAsync<TResult>(UserAccount user,Func<CancellationToken,TResult> measure,CancellationToken cancellation){
        this.AuthorizeQueryTrace(user);
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(cancellation,this.resourceReadStopping.Token);
        var token=lifetime.Token;
        if(!await this.store.PhysicalHostRead.WaitAsync(0,token).ConfigureAwait(false)){
            throw new ManagementException("Busy","このホストでは別の資源観測またはコア間計測が実行中です。");
        }
        try{
            var result=await Task.Run(()=>measure(token),token).ConfigureAwait(false);
            this.AuthorizeQueryTrace(user);
            return result;
        }finally{
            this.store.PhysicalHostRead.Release();
        }
    }
}
