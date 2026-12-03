using Seamless.Management.Server;

namespace Management.Tests;

public sealed class ServerHealthMonitorTests{
    [Fact]
    public void ThresholdsRequireSustainedLoadAndNotifyOnReentry(){
        var state=new ServerHealthMonitor.HealthState();
        Assert.False(state.Observe(1,false));
        Assert.False(state.Observe(1,false));
        Assert.True(state.Observe(1,false));
        Assert.Equal(1,state.Level);
        Assert.False(state.Observe(2,false));
        Assert.False(state.Observe(2,false));
        Assert.True(state.Observe(2,false));
        Assert.False(state.Observe(2,false));
        Assert.Equal(2,state.Level);
        foreach(var reading in new[]{1,0,0}){Assert.False(state.Observe(reading,false));}
        Assert.Equal(1,state.Level);
        Assert.False(state.Observe(0,false));
        Assert.Equal(0,state.Level);
        Assert.False(state.Observe(1,false));
        Assert.False(state.Observe(1,false));
        Assert.True(state.Observe(1,false));
    }

    [Fact]
    public void MissingSamplesBreakStreaksAndKeepExistingAlert(){
        var state=new ServerHealthMonitor.HealthState();
        Assert.False(state.Observe(2,false));
        Assert.False(state.Observe(2,false));
        Assert.False(state.Observe(null,false));
        Assert.False(state.Observe(2,false));
        Assert.Equal(0,state.Level);
        Assert.True(state.Observe(2,true));
        Assert.False(state.Observe(null,true));
        Assert.Equal(2,state.Level);
        Assert.False(state.Observe(0,true));
        Assert.False(state.Observe(0,true));
        Assert.Equal(2,state.Level);
        Assert.False(state.Observe(0,true));
        Assert.Equal(0,state.Level);
    }

    [Fact]
    public void StorageEscalatesImmediately(){
        var state=new ServerHealthMonitor.HealthState();
        Assert.True(state.Observe(1,true));
        Assert.True(state.Observe(2,true));
        Assert.False(state.Observe(2,true));
        Assert.Equal(2,state.Level);
    }
}
