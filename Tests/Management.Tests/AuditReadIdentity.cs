using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

[Collection("AuditStorage")]
public sealed class AuditReadIdentity{
    private static string Root()=>Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
    private static AuditReadKey Key(){var at=new DateTimeOffset(2026,11,4,0,0,0,TimeSpan.Zero);return new(at,at.AddMinutes(1),Guid.Parse("12345678-1234-1234-1234-123456789abc"),"user","sales","query","code",7);}
    private static AuditReadKey Shift(AuditReadKey key)=>key with{WindowStart=key.WindowStart.ToOffset(TimeSpan.FromHours(9)),WindowEnd=key.WindowEnd.ToOffset(TimeSpan.FromHours(9))};
    [Fact]
    public void ReadSummaryIdentitySurvivesRestart(){
        var root=Root();var key=Key();var batch=Guid.NewGuid();
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123")){
            Assert.True(store.ApplyReadSummaryBatch(batch,[new(key,10)]));
        }
        using var reopened=new ManagementStore(root);
        Assert.False(reopened.ApplyReadSummaryBatch(batch,[new(Shift(key),10)]));
        Assert.Equal(10,reopened.ReadSummary(Shift(key))!.Count);
    }
}
