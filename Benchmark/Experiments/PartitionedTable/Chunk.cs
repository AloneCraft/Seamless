using System.Buffers.Binary;
using System.IO.Hashing;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
namespace PartitionedTable;

/// <summary>区画の中の行のまとまり。行番号は一度決まると変わらない。書き手は区画ごとに1人、読み手は待たない。</summary>
internal sealed class Chunk<TKey>(int partition,long id,Body<TKey> body) where TKey:unmanaged{
    internal const int MaximumRows=4096;
    internal const int MaximumHeapBytes=1<<20;
    internal readonly int Partition=partition;
    internal readonly long Id=id;
    /// <summary>行の追加より前に広げた本体を公開する。読み手は件数→本体の順に読む。</summary>
    internal volatile Body<TKey> Body=body;
    internal int Count;
    internal long MaximumBegin;
    /// <summary>最初に無効になった行の版。これより古い版の読み手には、まとまり全体が見える。</summary>
    internal long MinimumEnd=long.MaxValue;
    internal int Dead;
    internal bool Closed;
    /// <summary>保存済みの場所。保守の排他の中だけで読み書きする。</summary>
    internal StoredChunk? Stored;
    internal bool AllVisible(long version)=>Volatile.Read(ref this.MaximumBegin)<=version&&version<Volatile.Read(ref this.MinimumEnd);
}
internal sealed record Body<TKey>(TKey[] Keys,long[] Begin,long[] End,long[] Previous,Payload Payload) where TKey:unmanaged;
/// <summary>開き直した行や、全員に見える行では、版の配列を1つの共用の配列で済ませる。</summary>
internal static class SharedVersions{
    internal static readonly long[] Zero=new long[Chunk<long>.MaximumRows];
    internal static readonly long[] Forever=Filled(long.MaxValue);
    internal static readonly long[] None=Filled(-1);
    private static long[] Filled(long value){var result=new long[Chunk<long>.MaximumRows];Array.Fill(result,value);return result;}
}
internal abstract class Payload;
/// <summary>追記中の行。固定長の部分は行のまま並べる。</summary>
internal sealed class OpenPayload(byte[] fixedPart,int[] heapEnd,byte[] heap):Payload{
    internal readonly byte[] Fixed=fixedPart;
    internal readonly int[] HeapEnd=heapEnd;
    internal readonly byte[] Heap=heap;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlySpan<byte> Variable(int row){
        var start=0;if(row>0){start=this.HeapEnd[row-1];}return this.Heap.AsSpan(start,this.HeapEnd[row]-start);
    }
}
/// <summary>書き終えた行。欄ごとに並べ、保存後は使わない欄をメモリから外して必要なときに読み直す。</summary>
internal sealed class ColumnPayload:Payload{
    private readonly byte[]?[] columns;
    private readonly bool[] used;
    private readonly ColumnCache cache;
    private ChunkImage? image;
    internal ColumnPayload(byte[]?[] columns,ColumnCache cache,ChunkImage? image){this.columns=columns;this.used=new bool[columns.Length];this.cache=cache;this.image=image;}
    internal int Count=>this.columns.Length;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal byte[] Column(int index){
        var bytes=Volatile.Read(ref this.columns[index]);
        if(bytes is null){return this.Load(index);}
        if(!this.used[index]){this.used[index]=true;}
        return bytes;
    }
    private byte[] Load(int index){
        var bytes=(this.image??throw new InvalidOperationException("An unsaved column cannot be reloaded.")).Read(index);
        if(Interlocked.CompareExchange(ref this.columns[index],bytes,null) is{} other){return other;}
        this.used[index]=true;this.cache.Add(this,index,bytes.Length);return bytes;
    }
    /// <summary>保存が確定してから呼ぶ。以後は、どの欄もメモリから外してよい。</summary>
    internal void Attach(ChunkImage stored){
        var first=this.image is null;Volatile.Write(ref this.image,stored);
        if(!first){return;}
        // キーは本体の配列にもあるので、欄としては持たない。
        this.columns[0]=null;
        for(var index=1;index<this.columns.Length;index++){if(this.columns[index] is{} bytes){this.cache.Add(this,index,bytes.Length);}}
    }
    internal bool TryEvict(int index){
        if(this.used[index]){this.used[index]=false;return false;}
        Volatile.Write(ref this.columns[index],null);return true;
    }
}
/// <summary>1つのまとまりの欄を取り出したもの。走査の間だけ使う。</summary>
internal readonly ref struct ColumnRows{
    internal readonly byte[][] Columns;
    private readonly ReadOnlySpan<int> ends;
    private readonly byte[] heap;
    internal bool IsEmpty=>this.Columns is null;
    internal ColumnRows(ColumnPayload payload){
        this.Columns=new byte[payload.Count-3][];for(var index=0;index<this.Columns.Length;index++){this.Columns[index]=payload.Column(1+index);}
        this.ends=MemoryMarshal.Cast<byte,int>(payload.Column(payload.Count-2).AsSpan());this.heap=[];if(!this.ends.IsEmpty){this.heap=payload.Column(payload.Count-1);}
    }
    internal ReadOnlySpan<byte> Variable(int row){
        if(this.ends.IsEmpty){return [];}
        var start=0;if(row>0){start=this.ends[row-1];}return this.heap.AsSpan(start,this.ends[row]-start);
    }
}
/// <summary>保存済みの欄をメモリに残す量の上限。最近使った欄を一巡だけ見逃す。</summary>
internal sealed class ColumnCache(long limit){
    private readonly Lock gate=new();
    private readonly Queue<(ColumnPayload Payload,int Column,int Bytes)> clock=[];
    private long bytes;
    internal long Bytes=>Volatile.Read(ref this.bytes);
    internal void Add(ColumnPayload payload,int column,int length){
        lock(this.gate){
            this.clock.Enqueue((payload,column,length));this.bytes+=length;
            var chances=this.clock.Count*2;
            while(this.bytes>limit&&chances-->0){
                var entry=this.clock.Dequeue();
                if(entry.Payload.TryEvict(entry.Column)){this.bytes-=entry.Bytes;}else{this.clock.Enqueue(entry);}
            }
        }
    }
}
/// <summary>保存したまとまりの場所と検査値。</summary>
internal sealed record StoredChunk(DataFile File,long Offset,int Length,ulong HeaderHash,StoredDead? Dead);
internal sealed record StoredDead(DataFile File,long Offset,int Length,ulong Hash,int Count);
/// <summary>ファイルの中の1つのまとまり。見出しで各欄の位置・長さ・検査値を持ち、欄ごとに読んで確かめる。</summary>
internal sealed class ChunkImage{
    private const uint Magic=0x31435053;
    private readonly StoredChunk stored;
    private readonly (int Offset,int Length,ulong Hash)[] columns;
    internal int Rows{get;}
    internal int Columns=>this.columns.Length;
    private ChunkImage(StoredChunk stored,int rows,(int,int,ulong)[] columns){this.stored=stored;this.Rows=rows;this.columns=columns;}
    private static int HeaderBytes(int columns)=>12+16*columns;
    /// <summary>1つのまとまりを書き、確定前の場所を返す。</summary>
    internal static StoredChunk Write(DataFile file,int rows,byte[][] columns){
        var header=new byte[HeaderBytes(columns.Length)];
        BinaryPrimitives.WriteUInt32LittleEndian(header,Magic);BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4),rows);BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8),columns.Length);
        var length=header.Length;
        for(var index=0;index<columns.Length;index++){
            var entry=header.AsSpan(12+16*index);BinaryPrimitives.WriteInt32LittleEndian(entry,length);BinaryPrimitives.WriteInt32LittleEndian(entry[4..],columns[index].Length);
            BinaryPrimitives.WriteUInt64LittleEndian(entry[8..],XxHash3.HashToUInt64(columns[index]));length=checked(length+columns[index].Length);
        }
        var offset=file.Append(header);foreach(var column in columns){file.Append(column);}
        return new(file,offset,length,XxHash3.HashToUInt64(header),null);
    }
    internal static ChunkImage Open(StoredChunk stored,int expectedRows,int expectedColumns){
        var header=new byte[HeaderBytes(expectedColumns)];if(header.Length>stored.Length){throw new InvalidDataException("A chunk header exceeds its image.");}
        stored.File.Read(stored.Offset,header);
        if(XxHash3.HashToUInt64(header)!=stored.HeaderHash||BinaryPrimitives.ReadUInt32LittleEndian(header)!=Magic||BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4))!=expectedRows||BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8))!=expectedColumns){throw new InvalidDataException("A chunk header is damaged.");}
        var columns=new (int,int,ulong)[expectedColumns];var next=header.Length;
        for(var index=0;index<columns.Length;index++){
            var entry=header.AsSpan(12+16*index);var offset=BinaryPrimitives.ReadInt32LittleEndian(entry);var length=BinaryPrimitives.ReadInt32LittleEndian(entry[4..]);
            if(offset!=next||length<0||length>stored.Length-offset){throw new InvalidDataException("A chunk column has an invalid range.");}
            next=offset+length;columns[index]=(offset,length,BinaryPrimitives.ReadUInt64LittleEndian(entry[8..]));
        }
        if(next!=stored.Length){throw new InvalidDataException("A chunk image has an invalid length.");}
        return new(stored,expectedRows,columns);
    }
    internal byte[] Read(int column){
        var(offset,length,hash)=this.columns[column];var bytes=GC.AllocateUninitializedArray<byte>(length);this.stored.File.Read(this.stored.Offset+offset,bytes);
        if(XxHash3.HashToUInt64(bytes)!=hash){throw new InvalidDataException("A stored column does not match its checksum: "+this.stored.File.Name);}
        return bytes;
    }
}
