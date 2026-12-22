using System.Collections.Immutable;
using Seamless.Management;
using Seamless.Management.Server;
using Seamless.Security;

namespace Management.Tests;

public sealed class RoleManagementOperations{
    [Fact]public async Task SharedEntriesEditTheExistingPolicyAndEnforceCurrentManagementPermission(){
        var root=Root("roles");var database=Guid.NewGuid();
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false)){
            InitializePolicy(store,database);
            await using var operations=new ConcurrentManagementOperations(service);await Check(operations,database);
            await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);server.Start();using var ipc=ManagementClient.ForLocalPipe(server.PipeName!);await Check(ipc,database);
            var admin=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);service.ChangeUser(admin,new("editor","TestPassword-123",[new("*",ManagementPermission.All)]));
            await StoredUserConnection.Use(service,"editor","TestPassword-123",async authenticated=>{
                await Check(authenticated,database);
                var before=await operations.DatabaseAuthorizationAsync(new(database));service.ChangeUser(admin,new("editor",null,[new("Sample",ManagementPermission.Manage)]));
                Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(()=>authenticated.AuthorizationDatabasesAsync(new()))).Code);
                Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(()=>authenticated.ChangeDatabaseAuthorizationAsync(new(Guid.NewGuid(),database,before.Version)))).Code);
            });
            using var policy=StoredAuthorization.Open(store);Assert.Contains(policy.History().Items,item=>item.AppliedBy.Subject.Value.StartsWith("os-owner:",StringComparison.Ordinal));
            Assert.Contains(policy.History().Items,item=>item.AppliedBy.Subject.Value=="management-user:editor");
        }
        using var embedded=InProcessManagementHost.Open(root);await Check(embedded,database);

        static async Task Check(IManagementOperations operations,Guid database){
            Assert.Contains("DatabaseAuthorizationV1",(await operations.InfoAsync()).Capabilities);
            var databases=await operations.AuthorizationDatabasesAsync(new());Assert.Equal(database,Assert.Single(databases.Items).Id);
            var original=await operations.DatabaseAuthorizationAsync(new(database));var roleId=Guid.NewGuid();var subject=new SecuritySubjectId(Guid.NewGuid(),"employee");
            var edit=new DatabaseAuthorizationEdit(Guid.NewGuid(),database,original.Version){UpsertRoles=[new(roleId,"Reader",[new(database,SecurityPermission.Read)])],Assign=[new(subject,SecurityPrincipalKind.User,roleId)]};
            var saved=await operations.ChangeDatabaseAuthorizationAsync(edit);Assert.Equal(original.Version+1,saved.Version);Assert.Equal(saved,await operations.AuthorizationChangeResultAsync(edit.OperationId));
            var after=await operations.DatabaseAuthorizationAsync(new(database));Assert.Contains(after.Items,item=>item.Role?.Id==roleId);Assert.Contains(after.Items,item=>item.Binding?.Subject==subject);
            var conflict=await Assert.ThrowsAsync<ManagementException>(()=>operations.ChangeDatabaseAuthorizationAsync(edit with{OperationId=Guid.NewGuid()}));Assert.Equal("Conflict",conflict.Code);
            var invalid=new DatabaseAuthorizationEdit(Guid.NewGuid(),database,saved.Version){UpsertRoles=[new(roleId,"Reader",[new(Guid.NewGuid(),SecurityPermission.AllDatabase)])]};
            var rejected=await Assert.ThrowsAsync<ManagementException>(()=>operations.ChangeDatabaseAuthorizationAsync(invalid));Assert.Equal("OutsideDatabaseScope",rejected.Code);
            var updated=await operations.ChangeDatabaseAuthorizationAsync(new(Guid.NewGuid(),database,saved.Version){UpsertRoles=[new(roleId,"RestrictedReader",[new(database,SecurityPermission.Read,SecurityPermission.Read)])],Unassign=[new(subject,SecurityPrincipalKind.User,roleId)]});
            var latest=await operations.DatabaseAuthorizationAsync(new(database));Assert.Equal(updated.Version,latest.Version);Assert.DoesNotContain(latest.Items,item=>item.Binding?.Subject==subject);
            Assert.Contains(latest.Items,item=>item.Rule?.RoleId==roleId&&item.Rule.Rule.Deny==SecurityPermission.Read);
            await operations.ChangeDatabaseAuthorizationAsync(new(Guid.NewGuid(),database,updated.Version){RemoveRoles=[roleId]});
        }
    }

    [Fact]public async Task UninitializedPoliciesRequireExplicitRegistration(){
        using var store=ManagementStore.Initialize(Root("roles-empty"),"admin","TestPassword-123");using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);await using var operations=new ConcurrentManagementOperations(service);
        Assert.Equal("InitializationRequired",(await Assert.ThrowsAsync<ManagementException>(()=>operations.AuthorizationDatabasesAsync(new()))).Code);Assert.Null(store.Read<StoredAuthorizationRevision>("authorization","active"));
    }
    private static void InitializePolicy(ManagementStore store,Guid database){
        var authority=Guid.NewGuid();var admin=new SecuritySubjectId(authority,"administrator");var administrator=Guid.NewGuid();var reader=Guid.NewGuid();var now=DateTimeOffset.UtcNow;
        var policy=new Seamless.Security.AuthorizationPolicySnapshot(1,[new(store.InstanceId,null,SecurityResourceKind.Server,"Server"),new(database,store.InstanceId,SecurityResourceKind.Database,"Sample")],
            [new(administrator,"ServerAdministrator",[new(store.InstanceId,SecurityPermission.All)]),new(reader,"Reader",[new(database,SecurityPermission.Read)])],[new(admin,SecurityPrincipalKind.User,administrator)]);
        using var initialized=StoredAuthorization.Initialize(store,policy,new(admin,"Administrator",[],now.AddMinutes(5),now));
    }
    private static string Root(string prefix)=>Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,prefix+"-"+Guid.NewGuid().ToString("N"));
}
