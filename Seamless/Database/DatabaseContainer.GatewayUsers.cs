using System.Buffers.Binary;
using System.Security.Cryptography;
using Seamless.Database.SqlServer.Functions;

namespace Seamless.Database;

internal readonly record struct GatewayDatabaseUserKey(bool ByName,ulong A,ulong B,ulong C,ulong D){
    internal static GatewayDatabaseUserKey ForSubject(Guid authorityId,string subjectId){
        var hash=new SqlHistoryReader(authorityId,subjectId).Key();
        return new(false,hash.A,hash.B,hash.C,hash.D);
    }
    internal static GatewayDatabaseUserKey ForName(string name,SqlCollation collation){
        Span<byte> hash=stackalloc byte[32];
        SHA256.HashData(collation.GetEqualitySortKey(name),hash);
        return FromHash(true,hash);
    }
    internal static GatewayDatabaseUserKey ForMembership(string role,string member,SqlCollation collation){
        Span<byte> input=stackalloc byte[65];
        input[0]=1;
        SHA256.HashData(collation.GetEqualitySortKey(role),input.Slice(1,32));
        SHA256.HashData(collation.GetEqualitySortKey(member),input[33..]);
        Span<byte> hash=stackalloc byte[32];
        SHA256.HashData(input,hash);
        return FromHash(false,hash);
    }
    private static GatewayDatabaseUserKey FromHash(bool byName,ReadOnlySpan<byte> hash)
        =>new(byName,BinaryPrimitives.ReadUInt64LittleEndian(hash),BinaryPrimitives.ReadUInt64LittleEndian(hash[8..]),
            BinaryPrimitives.ReadUInt64LittleEndian(hash[16..]),BinaryPrimitives.ReadUInt64LittleEndian(hash[24..]));
}

internal readonly record struct GatewayDatabaseUser(GatewayDatabaseUserKey Key,Guid AuthorityId,string? SubjectId,string Name){
    internal bool IsRole=>this.Key.ByName&&this.AuthorityId==Guid.Empty&&this.SubjectId==string.Empty;
    internal bool IsUserName=>this.Key.ByName&&this.AuthorityId==Guid.Empty&&this.SubjectId is null;
}

public abstract partial class DatabaseContainer{
    internal StoredTable<GatewayDatabaseUserKey,GatewayDatabaseUser>? GatewayUsers{get;private set;}

    internal void RegisterGatewayUsers(){
        if(this.Options.GatewayProfile is null||this.sharedReady){throw new InvalidOperationException("Register Gateway system tables before opening the saved generation.");}
        this.GatewayUsers=this.GetTable<GatewayDatabaseUserKey,GatewayDatabaseUser>(static row=>row.Key,"$database_users");
    }
}
