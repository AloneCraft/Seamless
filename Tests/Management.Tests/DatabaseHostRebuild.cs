using Seamless.Management;
using Seamless.Management.Server;
using HostService=Seamless.Management.Server.ManagementService;

namespace Management.Tests;

public sealed class DatabaseHostRebuild{
    [Theory]
    [InlineData("なし")]
    [InlineData("途中で切れる")]
    [InlineData("行の中身")]
    [InlineData("終わりの件数")]
    [InlineData("終わりの和")]
    [InlineData("目録がない")]
    public async Task ReopenChecksAllRowsBeforePublishing(string damage){
        var damageTransfer=damage!="なし";
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
        var definition=NativeWorkflow.Database();
        DefinitionVersion original;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new HostService(store)){
            var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
            NativeWorkflow.Publish(service,user,definition);
            await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[
                new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=2,Value=9})),
                new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,Value=73}))]));
            original=service.GetDefinition(user,"db");
        }
        var transfer=Path.Combine(root,"verification-rows");
        var receipt=EmptyDatabaseRebuild.Verify(root,definition.Id,original.Version,original.ArtifactHash,transfer);
        Damage(transfer,damage);
        using(var store=new ManagementStore(root))
        using(var runtime=new NativeRuntime(store,startAuditWorker:false)){
            var checkedAfterReopen=false;
            void Publish(){
                using var rows=new HostRebuildRows(transfer,receipt);
                runtime.Publish(definition,CancellationToken.None,publication=>{
                    Assert.True(checkedAfterReopen);
                    var candidate=publication.Primary;
                    var version=original with{Version=2,ArtifactHash=candidate.ArtifactHash,StoragePath=candidate.StoragePath};
                    store.WritePublication(candidate,()=>{
                        if(candidate.AuditOrigin is{} origin){store.Put("auditOrigin",origin.WalId.ToString("N"),origin);}
                        store.Put("version",definition.Id+":2",version);
                        store.Put("active",definition.Id,version);
                    });
                },fill:rows.Import,verifyReopened:(candidate,token)=>{
                    rows.Verify(candidate,token);
                    checkedAfterReopen=true;
                });
            }
            if(damageTransfer){
                Assert.Throws<InvalidDataException>(Publish);
                Assert.False(checkedAfterReopen);
            }else{
                Publish();
                Assert.True(checkedAfterReopen);
            }
        }
        using(var store=new ManagementStore(root))
        using(var service=new HostService(store)){
            var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
            var reopened=await service.ReadRowsAsync(user,new("Native","Rows"));
            var expected=2;
            if(damageTransfer){
                expected=1;
            }else{
            }
            Assert.Equal(expected,reopened.Version);
            Assert.Equal(new[]{(1,73),(2,9)},reopened.Rows
                .Select(row=>(Id:row.Key.GetProperty("id").GetInt32(),Value:row.Values.GetProperty("value").GetInt32())).OrderBy(row=>row.Id));
        }
    }
    private static void Damage(string transfer,string damage){
        var path=Path.Combine(transfer,"table-0001.rows");
        var bytes=File.ReadAllBytes(path);
        // 先頭16バイト、行の長さ4バイト、値の順。終わりは、印4、件数8、和16バイト
        switch(damage){
            case "なし":
                break;
            case "途中で切れる":
                bytes=bytes[..^1];
                break;
            case "行の中身":
                bytes[22]^=0x40;
                break;
            case "終わりの件数":
                bytes[^24]^=1;
                break;
            case "終わりの和":
                bytes[^1]^=1;
                break;
            case "目録がない":
                File.Delete(Path.Combine(transfer,"manifest.json"));
                break;
            default:
                throw new ArgumentException(damage);
        }
        File.WriteAllBytes(path,bytes);
    }
}
