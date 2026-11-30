using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Seamless.Database;

internal readonly record struct SqlHistoryReaderKey(ulong A,ulong B,ulong C,ulong D);

internal readonly record struct SqlHistoryReader(Guid AuthorityId,string SubjectId){
    internal SqlHistoryReaderKey Key(){
        // キーと行の両方に長い利用者 ID を格納すると、保存ページに収まらない。
        var bytes=Encoding.UTF8.GetBytes(this.SubjectId);
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> authority=stackalloc byte[16];
        this.AuthorityId.TryWriteBytes(authority);
        hash.AppendData(authority);
        hash.AppendData(bytes);
        Span<byte> digest=stackalloc byte[32];
        hash.GetHashAndReset(digest);
        return new(BinaryPrimitives.ReadUInt64LittleEndian(digest),BinaryPrimitives.ReadUInt64LittleEndian(digest[8..]),
            BinaryPrimitives.ReadUInt64LittleEndian(digest[16..]),BinaryPrimitives.ReadUInt64LittleEndian(digest[24..]));
    }
}

public abstract partial class DatabaseContainer{
    internal StoredTable<SqlHistoryReaderKey,SqlHistoryReader>? SqlHistoryReaders{get;private set;}

    internal void RegisterSqlHistoryReaders(){
        if(this.Options.GatewayProfile is null||this.sharedReady){
            throw new InvalidOperationException("Register Gateway system tables before opening the saved generation.");
        }
        this.SqlHistoryReaders=this.GetTable<SqlHistoryReaderKey,SqlHistoryReader>(static row=>row.Key(),"$sql_history_readers");
    }
}
