using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Seamless.Database.Client;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Native;
using Seamless.Security;

namespace Seamless.Database.Server;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GatewayNativeAuthorizationConfiguration{
    public NativeServerLimits Limits{get;init;}=new();
    public int MaximumConcurrentAuthentications{get;init;}=32;
    public TimeSpan AuthenticationTimeout{get;init;}=TimeSpan.FromSeconds(15);
    public string? TransactionOutcomeKeySha256{get;init;}
}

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
        if(native.Limits is null){throw new InvalidDataException("Invalid native authorization bounds.");}
        var registrations=host.Databases.Databases.Where(static entry=>entry.Adapter is InProcessDatabaseAdapter).ToDictionary(static entry=>((InProcessDatabaseAdapter)entry.Adapter).Database.Options.GatewayProfile!.DatabaseId);
        var databases=new Dictionary<int,(string Name,Guid Resource)>();var names=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        var snapshot=policy.Policy;
        foreach(var mapping in settings.Databases){
            if(mapping is null||!registrations.TryGetValue(mapping.DatabaseId,out var registration)||snapshot.Resource(mapping.ResourceId) is not{Kind:SecurityResourceKind.Database} resource
                ||!string.Equals(resource.Name,registration.Name,StringComparison.OrdinalIgnoreCase)||!databases.TryAdd(mapping.DatabaseId,(registration.Name,mapping.ResourceId))||!names.TryAdd(registration.Name,mapping.DatabaseId)){
                throw new InvalidDataException("A protected native database mapping is missing, invalid or duplicated.");
            }
        }
        return NativeGatewayAuthorization.ForPublishedQueries(tokens,(identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity)),DemandRequest,DemandExecution,native.MaximumConcurrentAuthentications,native.AuthenticationTimeout,nativeTransactionOutcomeKey);

        void DemandRequest(AuthorizationLease lease,NativeQueryRequest request){
            if(!names.TryGetValue(request.Database,out var id)){throw Denied();}
            DemandDatabase(lease,id);
        }
        // DBに接続できる利用者は、公開した問い合わせを全員が実行できる。
        // ほかのDBも使う問い合わせでは、使うDBのすべてに接続できることを求める。
        void DemandExecution(AuthorizationLease lease,NativeQueryRequest request,NativeQueryExecution execution){
            if(execution.WalId!=settings.GatewayWalId||execution.ModuleId!=request.ModuleId||execution.Definition.Id!=request.QueryId||!string.Equals(execution.Definition.Database,request.Database,StringComparison.OrdinalIgnoreCase)){throw Denied();}
            foreach(var binding in execution.Databases){
                if(!databases.TryGetValue(binding.DatabaseId,out var database)||!string.Equals(database.Name,binding.Name,StringComparison.OrdinalIgnoreCase)){throw Denied();}
                DemandDatabase(lease,binding.DatabaseId);
            }
        }
        void DemandDatabase(AuthorizationLease lease,int id){
            var database=databases[id];if(lease.Snapshot.Resource(database.Resource) is not{Kind:SecurityResourceKind.Database} resource||!string.Equals(resource.Name,database.Name,StringComparison.OrdinalIgnoreCase)){throw Denied();}
            lease.Demand(database.Resource,SecurityPermission.Discover);
        }
    }
    private static bool Hash(string? hash)=>hash?.Length==64&&hash.All(Uri.IsHexDigit);
    private static AuthorizationException Denied()=>new("UnavailableDatabase","The native query uses a database that is not available through this Gateway.");
}
