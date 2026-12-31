using Benchmark.Infrastructure;
using Benchmark.Scalable.Core;
using Seamless.Execution;
using Xunit;

namespace Benchmark.Scalable.Tests;

public sealed class ScalableRunner{
    [Theory]
    [InlineData(0,Workload.Join)]
    [InlineData(1,Workload.Sort)]
    [InlineData(17,Workload.FilterAggregate)]
    [InlineData(4097,Workload.Join)]
    [InlineData(4097,Workload.Sort)]
    public void ContentAndBudgetMetrics(long count,Workload workload){
        var path=Path.Combine(Path.GetTempPath(),"scalable-content-"+Guid.NewGuid().ToString("N")+".db");
        try{
            var request=new ScalableRequest(Count:count,Workload:workload,Implementation:ScalableImplementation.Scoped,ChunkSize:16);
            var result=new Core.ScalableRunner(new(new(path))).Run(request);
            Assert.Equal("scalable-content-v2",result.Conditions.MeasurementVersion);
            Assert.All(result.Samples,sample=>{
                Assert.InRange(sample.ReservedPeakMemoryBytes!.Value,0,request.MemoryLimitBytes);
                Assert.InRange(sample.ReservedPeakTemporaryStorageBytes!.Value,0,request.DiskLimitBytes);
                Assert.True(sample.VerificationNanoseconds>=0);Assert.True(sample.ObservedIntervalWorkingSetBytes>0);
                Assert.Equal(sample.ProcessBytes,sample.ProcessLifetimePeakWorkingSetBytes);
            });
        }finally{File.Delete(path);}
    }
    [Fact]
    public void HistorySeparatesInitialAndActualCapacity(){
        var path=Path.Combine(Path.GetTempPath(),"scalable-settings-"+Guid.NewGuid().ToString("N")+".db");
        try{
            var repository=new BenchmarkRepository(new(path));
            var measurement=new Core.ScalableRunner(repository).Run(new(Count:1024,Backend:"Persisted",Kind:StoreKind.Temporary,Workload:Workload.FilterAggregate,Adaptive:true,ExplicitSettings:new(){InitialCapacity=32}));
            var parameters=System.Text.Json.JsonSerializer.Deserialize<ProfileParameters>(measurement.Conditions.ParametersJSON)!;
            Assert.Equal(32,parameters.Initial!.InitialCapacity);
            Assert.True(parameters.Effective.InitialCapacity>parameters.Initial.InitialCapacity);
            Assert.Equal("Passed",measurement.Status);
            Assert.Equal(ProfileEnvironment.Storage(Path.GetTempPath()),measurement.Conditions.StorageKey);
        }finally{File.Delete(path);}
    }
    [Theory]
    [InlineData("Buffered","Sequential")]
    [InlineData("Buffered","Random")]
    [InlineData("Unbuffered","Sequential")]
    [InlineData("Unbuffered","Random")]
    public void ExplicitIOIsAppliedAndRecorded(string mode,string pattern){
        var path=Path.Combine(Path.GetTempPath(),"scalable-io-"+Guid.NewGuid().ToString("N")+".db");
        try{
            var repository=new BenchmarkRepository(new(path));
            var result=new Core.ScalableRunner(repository).Run(new(Count:65,Backend:"Persisted",Kind:StoreKind.Temporary,Workload:Workload.FilterAggregate,IOMode:mode,AccessPattern:pattern));
            Assert.Equal("Passed",result.Status);Assert.Contains(mode,result.Conditions.IO);Assert.Contains(pattern,result.Conditions.IO);
            Assert.Throws<ArgumentException>(()=>new ScalableRequest(Backend:"Persisted",Kind:StoreKind.Memory,IOMode:mode).Validate());
        }finally{File.Delete(path);}
    }
    /// <summary>Partitioned には選ぶ設定がない。黙って無視せず、断る。</summary>
    [Fact]
    public void PartitionedRefusesSettingsItCannotApply(){
        Assert.Throws<ArgumentException>(()=>new ScalableRequest(Kind:StoreKind.Temporary,IOMode:"Buffered").Validate());
        Assert.Throws<ArgumentException>(()=>new ScalableRequest(Adaptive:true).Validate());
        Assert.Throws<ArgumentException>(()=>new ScalableRequest(ExplicitSettings:new(){InitialCapacity=32}).Validate());
        new ScalableRequest(ExplicitSettings:new()).Validate();
    }
    [Fact]
    public void FailedReconfigurationRetainsOriginalData(){
        var path=Path.Combine(Path.GetTempPath(),"scalable-rebuild-failure-"+Guid.NewGuid().ToString("N")+".db");
        try{
            var repository=new BenchmarkRepository(new(path));
            // 適応のときは上限を半分ずつ使う。初期容量4096の辞書は約37,000バイト、2倍の容量への作り直しは約70,000バイト要る。
            const long memory=100_000;
            var measurement=new Core.ScalableRunner(repository).Run(new(Count:32,Backend:"Persisted",Adaptive:true,MemoryLimitBytes:memory,ExplicitSettings:new(){InitialCapacity=4096},ChunkSize:16));
            Assert.Equal("Passed",measurement.Status);
            var failed=repository.GetChanges(measurement.RunID).Where(change=>!change.Applied).ToArray();
            Assert.Equal(7,failed.Length);
            Assert.All(failed,change=>{Assert.NotEmpty(change.DigestBefore);Assert.NotEmpty(change.Reason);});
            Assert.Equal(7,measurement.Samples.Length);
        }finally{File.Delete(path);}
    }
    [Theory]
    [InlineData(ScalableImplementation.Scoped,Workload.FilterAggregate)]
    [InlineData(ScalableImplementation.Scoped,Workload.Sort)]
    [InlineData(ScalableImplementation.Scoped,Workload.Join)]
    [InlineData(ScalableImplementation.System,Workload.Join)]
    public void Linq(ScalableImplementation implementation,Workload workload){
        var path=Path.Combine(Path.GetTempPath(),"scalable-linq-"+Guid.NewGuid().ToString("N")+".db");
        try{
            var repository=new BenchmarkRepository(new(path));
            var measurement=new Core.ScalableRunner(repository).Run(new(Count:65,Workload:workload,Implementation:implementation,ChunkSize:16));
            Assert.Equal("Passed",measurement.Status);Assert.Equal(implementation.ToString(),measurement.Conditions.Implementation);
        }finally{File.Delete(path);}
    }
    [Theory]
    [InlineData("Partitioned",StoreKind.Memory,Workload.Collections)]
    [InlineData("Persisted",StoreKind.Memory,Workload.Collections)]
    [InlineData("Partitioned",StoreKind.Temporary,Workload.FilterAggregate)]
    [InlineData("Persisted",StoreKind.Temporary,Workload.Join)]
    [InlineData("Persisted",StoreKind.Temporary,Workload.Sort)]
    public void Run(string backend,StoreKind kind,Workload workload){
        var path=Path.Combine(Path.GetTempPath(),"scalable-test-"+Guid.NewGuid().ToString("N")+".db");
        try{
            var repository=new BenchmarkRepository(new(path));
            var measurement=new Core.ScalableRunner(repository).Run(new(Count:65,Backend:backend,Kind:kind,Workload:workload,ChunkSize:16));
            Assert.Equal("Passed",measurement.Status);Assert.Equal(7,measurement.Samples.Length);
            Assert.Equal("Passed",repository.GetRun(measurement.RunID)!.Status);
            Assert.Equal(measurement.Digest,repository.GetMeasurement(measurement.ID)!.Digest);
        }finally{File.Delete(path);}
    }
    [Fact]
    public void Reconfigure(){
        var path=Path.Combine(Path.GetTempPath(),"scalable-adaptive-"+Guid.NewGuid().ToString("N")+".db");
        try{
            var repository=new BenchmarkRepository(new(path));
            var measurement=new Core.ScalableRunner(repository).Run(new(Count:32,Backend:"Persisted",Adaptive:true,ChunkSize:16));
            var changes=repository.GetChanges(measurement.RunID).Where(change=>change.Reason=="Measured boundary rebuild").ToArray();
            Assert.Equal(7,changes.Length);
            Assert.All(changes,change=>{Assert.True(change.Applied,change.Reason);Assert.Equal(change.DigestBefore,change.DigestAfter);});
            Assert.True(measurement.TransitionNanoseconds>0);
        }finally{File.Delete(path);}
    }
}
