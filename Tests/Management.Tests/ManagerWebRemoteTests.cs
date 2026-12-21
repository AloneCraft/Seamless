using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

public sealed class ManagerWebRemoteTests{
    [Fact]public async Task UserOperationsRecheckGrantsAndDisabledAccounts(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var admin=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        service.ChangeUser(admin,new("viewer","ViewerPassword-123",[new("*",ManagementPermission.View)]));
        await using var execution=new ConcurrentManagementOperations(service);
        using var sessions=new UserBrowserSessions(service);
        var session=sessions.SignIn(new("viewer","ViewerPassword-123"));
        IManagementOperations operations=new AuthenticatedManagementOperations(execution,sessions,()=>Task.FromResult<string?>(session.Id));
        Assert.DoesNotContain("OwnerSourceProjectsV1",(await operations.InfoAsync()).Capabilities);
        Assert.False(operations is IManagementSourceOperations);
        var request=new SaveDraftRequest(Seamless.Management.DatabaseDesigner.Empty("permission-db","PermissionDb"),0,0);
        Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(()=>operations.SaveDraftAsync(request))).Code);
        service.ChangeUser(admin,new("viewer",null,[new("*",ManagementPermission.View|ManagementPermission.Edit)]));
        Assert.Equal("viewer",(await operations.SaveDraftAsync(request)).Owner);
        Assert.Equal("viewer",(await operations.FindDraftAsync(request.Definition.Id))!.Owner);
        service.ChangeUser(admin,new("viewer",null,[new("*",ManagementPermission.View)]));
        Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(()=>operations.FindDraftAsync(request.Definition.Id))).Code);
        service.ChangeUser(admin,new("viewer",null,[new("*",ManagementPermission.View)],Disabled:true));
        Assert.Equal("Authentication",(await Assert.ThrowsAsync<ManagementException>(()=>operations.InfoAsync())).Code);
        Assert.Equal("Authentication",(await Assert.ThrowsAsync<ManagementException>(()=>operations.FindDraftAsync(request.Definition.Id))).Code);
    }
    private static string Root()=>Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"remote-web-"+Guid.NewGuid().ToString("N"));
}
