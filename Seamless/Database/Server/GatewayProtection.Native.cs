using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Seamless.Database.Client;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Native;
using Seamless.Security;

namespace Seamless.Database.Server;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GatewayNativeAuthorizationConfiguration(IReadOnlyList<GatewayNativeQueryResource> Queries){
    public NativeServerLimits Limits{get;init;}=new();
    public int MaximumConcurrentAuthentications{get;init;}=32;
    public TimeSpan AuthenticationTimeout{get;init;}=TimeSpan.FromSeconds(15);
    public string? TransactionOutcomeKeySha256{get;init;}
}
public sealed record GatewayNativeQueryResource(int DatabaseId,string ModuleId,string QueryId,Guid QueryGenerationId,string ManifestSha256,string AssemblySha256,Guid ResourceId,IReadOnlyList<GatewayNativeDatabaseApproval> Databases,IReadOnlyList<GatewayNativeAccess> Access);
public sealed record GatewayNativeDatabaseApproval(int DatabaseId,Guid GenerationId,string SchemaFingerprint,string AssemblySha256);
public sealed record GatewayNativeAccess(Guid ResourceId,SecurityPermission Permissions,bool Delegated=false);

internal sealed partial class GatewayProtection{
    private static byte[]? ReadNativeTransactionOutcomeKey(GatewayNativeAuthorizationConfiguration? native){
        if(native?.TransactionOutcomeKeySha256 is not{} expected){return null;}
        if(!Hash(expected)){throw new InvalidDataException("Native.TransactionOutcomeKeySha256 must be a SHA-256 digest.");}
        var encoded=Environment.GetEnvironmentVariable("SEAMLESS_GATEWAY_NATIVE_OUTCOME_KEY");
        Span<byte> key=stackalloc byte[32];
        try{
            if(encoded?.Length!=44||!Convert.TryFromBase64String(encoded,key,out var length)||length!=key.Length||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(key),Convert.FromHexString(expected))){
                throw new InvalidDataException("The native transaction outcome key is missing or does not match its configured digest.");
            }
            return key.ToArray();
        }finally{CryptographicOperations.ZeroMemory(key);}
    }
    internal NativeGatewayAuthorization? BindNative(GatewayDatabaseHost host){
        if(settings.Native is not{} native){return null;}
        if(host.Transactions.WalId!=settings.GatewayWalId){throw new InvalidDataException("The native authorization mappings belong to a different Gateway WAL.");}
        if(native.Queries is null||native.Queries.Count>100000||native.Limits is null){throw new InvalidDataException("Invalid native authorization bounds.");}
        var registrations=host.Databases.Databases.Where(static entry=>entry.Adapter is InProcessDatabaseAdapter).ToDictionary(static entry=>((InProcessDatabaseAdapter)entry.Adapter).Database.Options.GatewayProfile!.DatabaseId);
        var databases=new Dictionary<int,(string Name,Guid Resource)>();var names=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        var snapshot=policy.Policy;
        foreach(var mapping in settings.Databases){
            if(mapping is null||!registrations.TryGetValue(mapping.DatabaseId,out var registration)||snapshot.Resource(mapping.ResourceId) is not{Kind:SecurityResourceKind.Database} resource
                ||!string.Equals(resource.Name,registration.Name,StringComparison.OrdinalIgnoreCase)||!databases.TryAdd(mapping.DatabaseId,(registration.Name,mapping.ResourceId))||!names.TryAdd(registration.Name,mapping.DatabaseId)){
                throw new InvalidDataException("A protected native database mapping is missing, invalid or duplicated.");
            }
        }
        // 公開クエリの承認は起動時の設定だけで決まる。一覧に無い実行は DemandExecution がすべて拒否する。
        var queries=new Dictionary<(int Database,string Module,string Query,Guid Generation),GatewayNativeQueryResource>();
        var resources=new Dictionary<Guid,(int Database,string Module,string Query)>();
        foreach(var query in native.Queries){
            Add(query,queries,resources,snapshot);
        }
        return NativeGatewayAuthorization.ForPublishedQueries(tokens,(identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity)),DemandRequest,DemandExecution,native.MaximumConcurrentAuthentications,native.AuthenticationTimeout,nativeTransactionOutcomeKey);

        void Add(GatewayNativeQueryResource query,Dictionary<(int Database,string Module,string Query,Guid Generation),GatewayNativeQueryResource> targetQueries,
            Dictionary<Guid,(int Database,string Module,string Query)> targetResources,AuthorizationPolicySnapshot currentPolicy){
            if(query is null||query.QueryGenerationId==Guid.Empty||string.IsNullOrWhiteSpace(query.ModuleId)||string.IsNullOrWhiteSpace(query.QueryId)||query.ModuleId.StartsWith('$')
                ||query.ModuleId.Length>1024||query.QueryId.Length>1024||!Hash(query.ManifestSha256)||!Hash(query.AssemblySha256)||!databases.ContainsKey(query.DatabaseId)
                ||query.Databases is null||query.Databases.Count==0||query.Databases.Count>databases.Count||query.Access is null||query.Access.Count>100000
                ||!targetQueries.TryAdd(Key(query),query)){
                throw new InvalidDataException("A native query approval is invalid or duplicated.");
            }
            var scope=(query.DatabaseId,query.ModuleId,query.QueryId);
            if(targetResources.TryGetValue(query.ResourceId,out var previous)&&previous!=scope){throw new InvalidDataException("A native resource cannot identify different public queries.");}targetResources[query.ResourceId]=scope;
            var ids=new HashSet<int>();
            foreach(var binding in query.Databases){if(binding is null||!databases.ContainsKey(binding.DatabaseId)||!ids.Add(binding.DatabaseId)||binding.GenerationId==Guid.Empty||string.IsNullOrWhiteSpace(binding.SchemaFingerprint)||binding.SchemaFingerprint.Length>1024||!Hash(binding.AssemblySha256)){throw new InvalidDataException("A native database approval is invalid or duplicated.");}}
            if(!ids.Contains(query.DatabaseId)){throw new InvalidDataException("A native approval must include its target database.");}
            ValidateMetadata(currentPolicy.Resource,query,ids);
        }

        void DemandRequest(AuthorizationLease lease,NativeQueryRequest request){
            if(!names.TryGetValue(request.Database,out var id)){throw Denied();}
            var database=databases[id];if(lease.Snapshot.Resource(database.Resource) is not{Kind:SecurityResourceKind.Database} resource||!string.Equals(resource.Name,database.Name,StringComparison.OrdinalIgnoreCase)){throw Denied();}
            lease.Demand(database.Resource,SecurityPermission.Discover);
        }
        void DemandExecution(AuthorizationLease lease,NativeQueryRequest request,NativeQueryExecution execution){
            if(execution.WalId!=settings.GatewayWalId||execution.ModuleId!=request.ModuleId||execution.Definition.Id!=request.QueryId||!string.Equals(execution.Definition.Database,request.Database,StringComparison.OrdinalIgnoreCase)
                ||!names.TryGetValue(request.Database,out var databaseId)||!queries.TryGetValue((databaseId,request.ModuleId,request.QueryId,execution.QueryGenerationId),out var query)
                ||!MatchesArtifact(query,execution)){throw Denied();}
            ValidateMetadata(lease.Snapshot.Resource,query,query.Databases.Select(static item=>item.DatabaseId).ToHashSet());
            lease.Demand(query.ResourceId,SecurityPermission.Execute);
            foreach(var access in query.Access){if(!access.Delegated){lease.Demand(access.ResourceId,access.Permissions);}}
        }
        bool MatchesArtifact(GatewayNativeQueryResource query,NativeQueryExecution execution){
            if(execution.WalId!=settings.GatewayWalId||execution.ModuleId!=query.ModuleId||execution.Definition.Id!=query.QueryId||
                execution.QueryGenerationId!=query.QueryGenerationId||!SameHash(query.ManifestSha256,execution.ManifestSha256)||
                !SameHash(query.AssemblySha256,execution.AssemblySha256)||query.Databases.Count!=execution.Databases.Count){return false;}
            foreach(var binding in execution.Databases){
                var approved=query.Databases.SingleOrDefault(item=>item.DatabaseId==binding.DatabaseId);
                if(approved is null||approved.GenerationId!=binding.GenerationId||approved.SchemaFingerprint!=binding.SchemaFingerprint||!SameHash(approved.AssemblySha256,binding.AssemblySha256)
                    ||!databases.TryGetValue(binding.DatabaseId,out var registration)||!string.Equals(registration.Name,binding.Name,StringComparison.OrdinalIgnoreCase)){return false;}
            }
            return true;
        }
        void ValidateMetadata(Func<Guid,SecurityResource?> resource,GatewayNativeQueryResource query,HashSet<int> bindings){
            var target=resource(query.ResourceId);
            if(target is null||target.Kind is not(SecurityResourceKind.Query or SecurityResourceKind.Procedure or SecurityResourceKind.ScalarFunction or SecurityResourceKind.TableFunction or SecurityResourceKind.View)
                ||target.Name!=query.QueryId||!Within(resource,target,databases[query.DatabaseId].Resource)){throw Denied();}
            var seen=new HashSet<Guid>();
            foreach(var access in query.Access){
                if(access is null||!seen.Add(access.ResourceId)||access.Permissions==SecurityPermission.None||(access.Permissions&~(SecurityPermission.Discover|SecurityPermission.Read|SecurityPermission.Insert|SecurityPermission.Update|SecurityPermission.Delete|SecurityPermission.Execute))!=0
                    ||resource(access.ResourceId) is not{} item||!bindings.Any(id=>Within(resource,item,databases[id].Resource))){throw Denied();}
            }
        }
    }
    private static (int Database,string Module,string Query,Guid Generation) Key(GatewayNativeQueryResource query)=>
        (query.DatabaseId,query.ModuleId,query.QueryId,query.QueryGenerationId);
    private static bool Within(Func<Guid,SecurityResource?> resource,SecurityResource target,Guid database){
        for(var depth=0;depth<4;depth++){if(target.Id==database){return true;}if(target.ParentId is not{} parent||resource(parent) is not{} next){return false;}target=next;}return false;
    }
    private static bool Hash(string? hash)=>hash?.Length==64&&hash.All(Uri.IsHexDigit);
    private static bool SameHash(string left,string right)=>string.Equals(left,right,StringComparison.OrdinalIgnoreCase);
    private static AuthorizationException Denied()=>new("UnapprovedExecution","The native query execution or its resource bindings are not approved.");
}
