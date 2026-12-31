using Seamless.Execution;
using Target=Seamless.Execution.ProfileResolver;

namespace Execution.Tests;

public sealed class ProfileResolver{
    [Fact]
    public void StoreMatchesTheActualVolumeAndRejectsUnknownDiskEvidence(){
        var root=Path.GetTempPath();
        var key=ProfileEnvironment.Storage(root);
        Assert.Equal(key,ProfileEnvironment.Storage(Path.Combine(root,"not-created-"+Guid.NewGuid().ToString("N"))));
        var request=new ProfileRequest("Persisted",StoreKind.Temporary,"Int32",1,StorageKey:key);
        var measured=new MeasuredProfile("measured-volume",1,request,1,new(){InitialCapacity=4096},["training","validation"],true,Evidence:ProfileEvidence.Current);
        var catalog=new ProfileCatalog([measured with{ID="wrong-volume",Conditions=request with{StorageKey="other-volume"}},measured]);
        var options=new StoreOptions{Profile=Profile.Optimized,Profiles=catalog};
        using var store=Seamless.Execution.Store.CreateTemporary(temporaryDirectory:root,options:options);
        Assert.Equal("measured-volume",store.ResolveProfile("data","Persisted","Int32",1).ProfileID);
        Assert.Null(new ProfileCatalog([measured with{Conditions=request with{StorageKey="Unknown"}}]).Find(request));
        Assert.Null(new ProfileCatalog([measured with{Conditions=request with{StorageKey="Unknown"}}]).Find(request with{StorageKey="Unknown"}));
        var unknown=Target.Resolve(Profile.Optimized,request with{StorageKey="Unknown"},new(),supplied:catalog);
        Assert.Equal(Profile.Minimum,unknown.Applied);Assert.Contains("Storage volume is unknown",unknown.Reason);
        Assert.Equal("Memory",ProfileEnvironment.Storage(null));
    }
    [Fact]
    public void EvidenceIsNarrowAndUnknownGrowthIsRefused(){
        var request=new ProfileRequest("Persisted",StoreKind.Temporary,"Int32",4096,StorageKey:"test-volume");
        var measured=new MeasuredProfile("measured",1,request,4096,new(){InitialCapacity=4096},["training","validation"],true,Evidence:ProfileEvidence.Current);
        foreach(var other in new[]{request with{ElementType="other"},request with{IO="other-io"},request with{ElementCount=4095},request with{ElementCount=4097},request with{StorageKey="other-volume"}}){
            Assert.Equal(Profile.Minimum,Target.Resolve(Profile.Optimized,other,new(),supplied:new([measured])).Applied);
        }
        var unknown=measured with{Growth=new("user-defined",1,"{}")};
        var catalog=new ProfileCatalog([unknown]);
        var bundled=Target.Resolve(Profile.Optimized,unknown.Conditions,new(),supplied:catalog);
        Assert.Equal(Profile.Minimum,bundled.Applied);Assert.Contains("unavailable",bundled.Reason);
        Assert.Equal(Profile.Optimized,Target.Resolve(Profile.Optimized,unknown.Conditions,new(),supplied:catalog,explicitGrowth:new Seamless.Execution.Growth.Policy<Seamless.Execution.Growth.Doubling>()).Applied);
    }
    [Fact]
    public void Resolve(){
        var request=new ProfileRequest("Persisted",StoreKind.Temporary,"Int32",1_000_000,StorageKey:"test-volume");
        var minimum=Target.Resolve(Profile.Minimum,request,new());
        Assert.Equal(16,minimum.Settings.InitialCapacity);
        Assert.Equal("Minimum",minimum.ProfileID);Assert.Equal(Target.MinimumVersion,minimum.ProfileVersion);
        Assert.Equal(4096,minimum.Settings.InitialDataBytes);
        var fallback=Target.Resolve(Profile.Optimized,request,new());
        Assert.Equal(Profile.Minimum,fallback.Applied);
        Assert.NotEmpty(fallback.Reason);

        var measured=new MeasuredProfile("measured",1,request with{ElementCount=0},2_000_000,
            new(){IndexBytes=512,LogMemoryBytes=65536},["training","validation"],true,Evidence:ProfileEvidence.Current);
        var catalog=new ProfileCatalog([measured]);
        var optimized=Target.Resolve(Profile.Optimized,request,new(),new(){InitialCapacity=128},catalog);
        Assert.Equal(Profile.Optimized,optimized.Applied);
        Assert.Equal(128,optimized.Settings.InitialCapacity);
        Assert.Equal(65536,optimized.Settings.LogMemoryBytes);
        Assert.Equal(Profile.Minimum,Target.Resolve(Profile.Optimized,request,new(){MemoryBytes=16384},supplied:catalog).Applied);
        Assert.Throws<ArgumentException>(()=>Target.Resolve(Profile.Minimum,request,new(),new(){IndexBytes=65}));
        var alternatives=new ProfileCatalog([
            measured with{ID="large",Version=2,Settings=new(){IndexBytes=1<<20,LogMemoryBytes=8192}},
            measured with{ID="small",Settings=new(){IndexBytes=512,LogMemoryBytes=8192}}
        ]);
        var withinBudget=Target.Resolve(Profile.Optimized,request,new(){MemoryBytes=16384},supplied:alternatives);
        Assert.Equal("small",withinBudget.ProfileID);Assert.Contains("resource budget",withinBudget.Reason);
        Assert.Equal("measured",ProfileCatalog.FromJSON(catalog.ToJSON()).Profiles[0].ID);
    }
}
