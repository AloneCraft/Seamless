using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
namespace PartitionedTable;

/// <summary>追加する1行。Row は固定長の部分に可変長の部分を続けたもので、削除では空にする。</summary>
internal readonly record struct Mutation<TKey>(TKey Key,byte[] Row,bool Deleted) where TKey:unmanaged;
/// <summary>キーで分けた区画。書き込みは区画の排他で直列にし、読み取りは排他を取らない。</summary>
internal sealed class Partition<TKey,TRow,TLayout>(int number) where TKey:unmanaged,IEquatable<TKey> where TLayout:struct,IRowLayout<TKey,TRow>{
    // 索引の1枠は、上位19ビットがキーの印、次の32ビットがまとまりの番号、下位13ビットが行番号+1。
    private const int RowBits=13,TagShift=45;
    private const ulong RowMask=(1UL<<RowBits)-1,Removed=RowMask,LocationMask=(1UL<<TagShift)-1;
    internal static readonly int FixedBytes=Sum();
    internal readonly Lock Gate=new();
    internal readonly int Number=number;
    private volatile ulong[] slots=new ulong[64];
    private volatile Chunk<TKey>?[] byId=new Chunk<TKey>?[8];
    private volatile Chunk<TKey>[] list=[];
    private Chunk<TKey>? open;
    private long nextId;
    private int used,live;
    internal Chunk<TKey>[] Chunks=>this.list;
    internal int LiveKeys=>Volatile.Read(ref this.live);
    internal long IndexBytes=>this.slots.Length*8L;
    private static int Sum(){var total=0;foreach(var width in TLayout.Widths){total+=width;}return total;}
    private static ulong Tag(ulong hash)=>((hash>>40)&0x7FFFF)<<TagShift;
    private static ulong Slot(ulong hash,long id,int row)=>Tag(hash)|(ulong)id<<RowBits|(uint)(row+1);
    private static long Location(long id,int row)=>id<<RowBits|(uint)row;
    private Chunk<TKey>? Find(long id){var chunks=this.byId;if(id>=chunks.Length){return null;}return Volatile.Read(ref chunks[id]);}
    /// <summary>指定した版で見える行を探す。整理でまとまりが入れ替わったときだけ、索引から探し直す。</summary>
    internal bool TryRead(TKey key,ulong hash,long version,out TRow row){
        Retry:
        var slots=this.slots;var tag=Tag(hash);var mask=(uint)slots.Length-1;var index=(uint)hash&mask;
        while(true){
            var slot=Volatile.Read(ref slots[index]);
            if(slot==0){row=default!;return false;}
            if((slot&~LocationMask)==tag&&(slot&RowMask)!=Removed){
                var chunk=this.Find((long)((slot&LocationMask)>>RowBits));if(chunk is null){goto Retry;}
                var body=chunk.Body;var at=(int)(slot&RowMask)-1;
                if(body.Keys[at].Equals(key)){
                    while(Volatile.Read(ref body.Begin[at])>version){
                        var previous=Volatile.Read(ref body.Previous[at]);if(previous<0){row=default!;return false;}
                        chunk=this.Find(previous>>RowBits);
                        // 前の版として指される行は移さない。なくなっていれば、削除してから入れ直したキーの、捨て終えた古い行なので、この版からは見えない。
                        if(chunk is null){row=default!;return false;}
                        body=chunk.Body;at=(int)(previous&(long)RowMask);
                    }
                    if(Volatile.Read(ref body.End[at])<=version){row=default!;return false;}
                    row=ReadRow(body,at);return true;
                }
            }
            index=(index+1)&mask;
        }
    }
    [SkipLocalsInit]
    internal static TRow ReadRow(Body<TKey> body,int row){
        if(body.Payload is OpenPayload open){return TLayout.Read(open.Fixed.AsSpan(row*FixedBytes,FixedBytes),open.Variable(row));}
        Span<byte> fixedPart=stackalloc byte[FixedBytes];
        var columns=(ColumnPayload)body.Payload;var widths=TLayout.Widths;var offset=0;
        for(var index=0;index<widths.Length;index++){CopyField(columns.Column(1+index),row,widths[index],fixedPart[offset..]);offset+=widths[index];}
        return TLayout.Read(fixedPart,Variable(columns,row));
    }
    /// <summary>走査用。取り出し済みの欄から1行を組み立てる。</summary>
    internal static TRow ReadRow(in ColumnRows columns,int row,Span<byte> fixedPart){
        var widths=TLayout.Widths;var offset=0;
        for(var index=0;index<widths.Length;index++){CopyField(columns.Columns[index],row,widths[index],fixedPart[offset..]);offset+=widths[index];}
        return TLayout.Read(fixedPart,columns.Variable(row));
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyField(byte[] column,int row,int width,Span<byte> destination){
        switch(width){
            case 8:MemoryMarshal.Write(destination,MemoryMarshal.Read<long>(column.AsSpan(row*8)));break;
            case 4:MemoryMarshal.Write(destination,MemoryMarshal.Read<int>(column.AsSpan(row*4)));break;
            case 16:MemoryMarshal.Write(destination,MemoryMarshal.Read<Int128>(column.AsSpan(row*16)));break;
            default:column.AsSpan(row*width,width).CopyTo(destination);break;
        }
    }
    private static ReadOnlySpan<byte> Variable(ColumnPayload payload,int row){
        var ends=MemoryMarshal.Cast<byte,int>(payload.Column(payload.Count-2).AsSpan());if(ends.IsEmpty){return [];}
        var start=0;if(row>0){start=ends[row-1];}
        if(ends[row]==start){return [];}
        return payload.Column(payload.Count-1).AsSpan(start,ends[row]-start);
    }
    internal void Append(TKey key,ulong hash,ReadOnlySpan<byte> row,bool deleted,long version){
        lock(this.Gate){
            var(index,found)=this.Probe(key,hash);long previous=-1;
            if(found){
                var slot=this.slots[index];var chunk=this.Find((long)((slot&LocationMask)>>RowBits))!;var at=(int)(slot&RowMask)-1;previous=Location(chunk.Id,at);
                var alive=chunk.Body.End[at]==long.MaxValue;
                if(deleted){if(alive){this.MarkDead(chunk,at,version);Volatile.Write(ref this.live,this.live-1);}return;}
                var added=this.AddRow(ref this.open,null,key,row,version,previous);
                if(alive){this.MarkDead(chunk,at,version);}else{Volatile.Write(ref this.live,this.live+1);}
                Volatile.Write(ref this.slots[index],Slot(hash,added.Id,added.Row));
            }else if(!deleted){
                var added=this.AddRow(ref this.open,null,key,row,version,-1);this.Insert(hash,added.Id,added.Row);Volatile.Write(ref this.live,this.live+1);
            }
        }
    }
    private (uint Index,bool Found) Probe(TKey key,ulong hash){
        var slots=this.slots;var tag=Tag(hash);var mask=(uint)slots.Length-1;var index=(uint)hash&mask;
        while(true){
            var slot=slots[index];if(slot==0){return(index,false);}
            if((slot&~LocationMask)==tag&&(slot&RowMask)!=Removed&&this.Find((long)((slot&LocationMask)>>RowBits))!.Body.Keys[(int)(slot&RowMask)-1].Equals(key)){return(index,true);}
            index=(index+1)&mask;
        }
    }
    private void Insert(ulong hash,long id,int row){
        if((this.used+1)*4L>this.slots.Length*3L){this.Rebuild(Math.Max(this.live+1,16));}
        var slots=this.slots;var mask=(uint)slots.Length-1;var index=(uint)hash&mask;while(slots[index]!=0){index=(index+1)&mask;}
        Volatile.Write(ref slots[index],Slot(hash,id,row));this.used++;
    }
    /// <summary>この区画の索引だけを作り直す。古い索引を見ている読み手には、作り直し後に加わった行が見えなくてよい。</summary>
    private void Rebuild(int expected){
        var size=(int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(64,checked(expected*2)));var next=new ulong[size];var mask=(uint)size-1;var count=0;
        foreach(var slot in this.slots){
            if(slot==0||(slot&RowMask)==Removed){continue;}
            var hash=KeyBytes.Hash(in this.Find((long)((slot&LocationMask)>>RowBits))!.Body.Keys[(int)(slot&RowMask)-1]);
            var index=(uint)hash&mask;while(next[index]!=0){index=(index+1)&mask;}next[index]=slot;count++;
        }
        this.slots=next;this.used=count;
    }
    /// <summary>unlisted を渡すと、作ったまとまりを走査の一覧に載せず、番号だけで引けるようにする。</summary>
    private (long Id,int Row) AddRow(ref Chunk<TKey>? target,List<Chunk<TKey>>? unlisted,TKey key,ReadOnlySpan<byte> row,long version,long previous){
        var variable=row[FixedBytes..];var chunk=target;
        if(chunk is not null&&(chunk.Count==Chunk<TKey>.MaximumRows||chunk.Count>0&&(long)HeapLength(chunk)+variable.Length>Chunk<TKey>.MaximumHeapBytes)){chunk.Closed=true;chunk=null;}
        if(chunk is null){
            chunk=new(this.Number,this.nextId,new(new TKey[64],new long[64],Fill(new long[64],0,long.MaxValue),Fill(new long[64],0,-1),new OpenPayload(new byte[64*FixedBytes],new int[64],new byte[Math.Max(variable.Length,256)])));
            this.Publish(chunk);target=chunk;if(unlisted is null){this.list=[..this.list,chunk];}else{unlisted.Add(chunk);}
        }
        var at=chunk.Count;var body=chunk.Body;var payload=(OpenPayload)body.Payload;var heap=HeapLength(chunk);
        if(at==body.Keys.Length||payload.Heap.Length-heap<variable.Length){body=Grow(body,payload,at,heap,variable.Length);payload=(OpenPayload)body.Payload;chunk.Body=body;}
        body.Keys[at]=key;body.Begin[at]=version;body.Previous[at]=previous;row[..FixedBytes].CopyTo(payload.Fixed.AsSpan(at*FixedBytes));variable.CopyTo(payload.Heap.AsSpan(heap));payload.HeapEnd[at]=heap+variable.Length;
        if(version>chunk.MaximumBegin){Volatile.Write(ref chunk.MaximumBegin,version);}
        Volatile.Write(ref chunk.Count,at+1);return(chunk.Id,at);
    }
    private static int HeapLength(Chunk<TKey> chunk){if(chunk.Count==0){return 0;}return ((OpenPayload)chunk.Body.Payload).HeapEnd[chunk.Count-1];}
    private static long[] Fill(long[] values,int start,long value){values.AsSpan(start).Fill(value);return values;}
    private static Body<TKey> Grow(Body<TKey> body,OpenPayload payload,int rows,int heap,int variable){
        var capacity=body.Keys.Length;if(rows==capacity){capacity*=4;}
        var heapCapacity=payload.Heap.Length;if(heapCapacity-heap<variable){heapCapacity=checked((int)Math.Max(heap+(long)variable,Math.Min(heapCapacity*4L,Chunk<TKey>.MaximumHeapBytes)));}
        if(capacity==body.Keys.Length){
            var enlarged=new byte[heapCapacity];payload.Heap.AsSpan(0,heap).CopyTo(enlarged);return body with{Payload=new OpenPayload(payload.Fixed,payload.HeapEnd,enlarged)};
        }
        var keys=body.Keys;Array.Resize(ref keys,capacity);var begin=body.Begin;Array.Resize(ref begin,capacity);var end=body.End;Array.Resize(ref end,capacity);Fill(end,rows,long.MaxValue);var previous=body.Previous;Array.Resize(ref previous,capacity);
        var fixedPart=payload.Fixed;Array.Resize(ref fixedPart,capacity*FixedBytes);var ends=payload.HeapEnd;Array.Resize(ref ends,capacity);var bytes=payload.Heap;Array.Resize(ref bytes,heapCapacity);
        return new(keys,begin,end,previous,new OpenPayload(fixedPart,ends,bytes));
    }
    private void MarkDead(Chunk<TKey> chunk,int row,long version){
        if(version<chunk.MinimumEnd){Volatile.Write(ref chunk.MinimumEnd,version);}
        var body=chunk.Body;
        if(ReferenceEquals(body.End,SharedVersions.Forever)){var end=Fill(new long[chunk.Count],0,long.MaxValue);end[row]=version;chunk.Body=body with{End=end};}
        else{Volatile.Write(ref body.End[row],version);}
        chunk.Dead++;
    }
    private void Publish(Chunk<TKey> chunk){
        var ids=this.byId;if(chunk.Id>=ids.Length){Array.Resize(ref ids,checked(ids.Length*2));}
        Volatile.Write(ref ids[chunk.Id],chunk);this.byId=ids;this.nextId=chunk.Id+1;
    }
    internal void CloseOpen(){if(this.open is{} chunk){chunk.Closed=true;this.open=null;}}
    internal void CloseOpenIfMostlyDead(){lock(this.Gate){if(this.open is{} chunk&&chunk.Dead*2>=chunk.Count){this.CloseOpen();}}}
    /// <summary>
    /// 無効な行が半分を超えたまとまりと、小さなまとまりを詰め直す。floor より古い版の読み手はいないので、floor までに無効になった行は捨てられる。
    /// 走査中の読み手は、取得済みの一覧から古いまとまりをそのまま読む。移した先は、元のまとまりを外すのと同時に一覧へ載せるので、行が二重に見えない。
    /// </summary>
    internal (int Moved,int Removed) Compact(long floor){
        const int smallRows=Chunk<TKey>.MaximumRows/4;var small=0;var moved=0;var removed=0;
        foreach(var chunk in this.list){if(chunk.Closed&&chunk.Count-chunk.Dead<smallRows){small++;}}
        var victims=new List<Chunk<TKey>>();var rows=0;
        foreach(var chunk in this.list){
            if(!chunk.Closed){continue;}
            lock(this.Gate){this.Settle(chunk,floor);}
            var alive=chunk.Count-chunk.Dead;if(chunk.Dead*2<chunk.Count&&(small<4||alive>=smallRows)){continue;}
            if(!Removable(chunk,floor)){continue;}
            victims.Add(chunk);rows+=alive;
            // 区画の書き手を待たせる時間を、まとまり1つ分ほどに抑える。
            if(rows>=Chunk<TKey>.MaximumRows){moved+=this.Move(victims,floor);removed+=victims.Count;victims.Clear();rows=0;}
        }
        if(victims.Count!=0){moved+=this.Move(victims,floor);removed+=victims.Count;}
        return(moved,removed);
    }
    /// <summary>無効な行を、どの読み手も必要としないか。</summary>
    private static bool Removable(Chunk<TKey> chunk,long floor){foreach(var end in chunk.Body.End.AsSpan(0,chunk.Count)){if(end>floor&&end!=long.MaxValue){return false;}}return true;}
    private int Move(List<Chunk<TKey>> victims,long floor){
        var moved=0;var buffer=new System.Buffers.ArrayBufferWriter<byte>(FixedBytes+256);var replacements=new List<Chunk<TKey>>();Chunk<TKey>? target=null;
        lock(this.Gate){
            // 選んでから排他を取るまでの間に更新されたまとまりは、次の回に回す。
            victims.RemoveAll(chunk=>!Removable(chunk,floor));
            foreach(var chunk in victims){
                var body=chunk.Body;
                for(var row=0;row<chunk.Count;row++){
                    var key=body.Keys[row];var hash=KeyBytes.Hash(in key);var expected=Slot(hash,chunk.Id,row);
                    if(body.End[row]!=long.MaxValue){
                        if(this.FindSlot(hash,expected) is{} dead){Volatile.Write(ref this.slots[dead],Tag(hash)|Removed);}
                        continue;
                    }
                    var begin=body.Begin[row];var previous=body.Previous[row];if(begin<=floor){begin=0;previous=-1;}
                    buffer.ResetWrittenCount();CopyRow(body.Payload,row,buffer);
                    var added=this.AddRow(ref target,replacements,key,buffer.WrittenSpan,begin,previous);moved++;
                    Volatile.Write(ref this.slots[this.FindSlot(hash,expected)??throw new InvalidDataException("A live row is missing from the index.")],Slot(hash,added.Id,added.Row));
                }
            }
            if(target is not null){target.Closed=true;}
            this.list=[..this.list.Where(chunk=>!victims.Contains(chunk)),..replacements];
            foreach(var chunk in victims){Volatile.Write(ref this.byId[chunk.Id],null);}
        }
        return moved;
    }
    private uint? FindSlot(ulong hash,ulong expected){
        var slots=this.slots;var mask=(uint)slots.Length-1;var index=(uint)hash&mask;
        while(slots[index]!=0){if(slots[index]==expected){return index;}index=(index+1)&mask;}
        return null;
    }
    private void Settle(Chunk<TKey> chunk,long floor){
        if(chunk.MaximumBegin>floor){return;}
        var body=chunk.Body;if(!ReferenceEquals(body.Begin,SharedVersions.Zero)){
            var end=body.End;if(chunk.Dead==0){end=SharedVersions.Forever;}
            var keys=body.Keys;if(keys.Length!=chunk.Count){Array.Resize(ref keys,chunk.Count);}
            chunk.Body=body with{Keys=keys,Begin=SharedVersions.Zero,Previous=SharedVersions.None,End=end};
        }
        Volatile.Write(ref chunk.MaximumBegin,0);
    }
    private static void CopyRow(Payload payload,int row,System.Buffers.IBufferWriter<byte> output){
        ReadOnlySpan<byte> variable;var fixedPart=output.GetSpan(FixedBytes)[..FixedBytes];
        if(payload is OpenPayload open){open.Fixed.AsSpan(row*FixedBytes,FixedBytes).CopyTo(fixedPart);variable=open.Variable(row);}
        else{
            var columns=(ColumnPayload)payload;var offset=0;var index=1;
            foreach(var width in TLayout.Widths){columns.Column(index++).AsSpan(row*width,width).CopyTo(fixedPart[offset..]);offset+=width;}
            variable=Variable(columns,row);
        }
        output.Advance(FixedBytes);System.Buffers.BuffersExtensions.Write(output,variable);
    }
    /// <summary>書き終えたまとまりを欄ごとの並びに直す。行番号は変わらないので、索引も読み手も影響を受けない。</summary>
    internal byte[][] ToColumns(Chunk<TKey> chunk,ColumnCache cache){
        if(chunk.Body.Payload is ColumnPayload ready){return Enumerable.Range(0,ready.Count).Select(ready.Column).ToArray();}
        var rows=chunk.Count;var open=(OpenPayload)chunk.Body.Payload;var widths=TLayout.Widths;var columns=new byte[widths.Length+3][];
        columns[0]=MemoryMarshal.AsBytes(chunk.Body.Keys.AsSpan(0,rows)).ToArray();var offset=0;
        for(var index=0;index<widths.Length;index++){
            var width=widths[index];var column=GC.AllocateUninitializedArray<byte>(rows*width);
            if(width==8){for(var row=0;row<rows;row++){Unsafe.WriteUnaligned(ref column[row*8],Unsafe.ReadUnaligned<long>(ref open.Fixed[row*FixedBytes+offset]));}}
            else{for(var row=0;row<rows;row++){open.Fixed.AsSpan(row*FixedBytes+offset,width).CopyTo(column.AsSpan(row*width));}}
            columns[1+index]=column;offset+=width;
        }
        var heap=open.HeapEnd[rows-1];columns[^2]=[];if(heap>0){columns[^2]=MemoryMarshal.AsBytes(open.HeapEnd.AsSpan(0,rows)).ToArray();}
        columns[^1]=open.Heap.AsSpan(0,heap).ToArray();
        var payload=new ColumnPayload(columns,cache,null);
        lock(this.Gate){chunk.Body=chunk.Body with{Payload=payload};}
        return columns;
    }
    /// <summary>開き直したまとまりを加える。索引は保存せず、行から作り直す。</summary>
    internal void Restore(StoredChunk stored,int rows,ColumnCache cache,int shift){
        var image=ChunkImage.Open(stored,rows,TLayout.Widths.Length+3);var keyBytes=image.Read(0);if(keyBytes.Length!=checked(rows*Unsafe.SizeOf<TKey>())){throw new InvalidDataException("A key column has an invalid length.");}
        var keys=MemoryMarshal.Cast<byte,TKey>(keyBytes.AsSpan()).ToArray();var end=SharedVersions.Forever;var deadRows=0;
        if(stored.Dead is{} dead){
            var bits=new byte[dead.Length];if(bits.Length!=(rows+7)/8){throw new InvalidDataException("A deleted-row map has an invalid length.");}
            dead.File.Read(dead.Offset,bits);if(System.IO.Hashing.XxHash3.HashToUInt64(bits)!=dead.Hash){throw new InvalidDataException("A deleted-row map does not match its checksum.");}
            end=Fill(new long[rows],0,long.MaxValue);for(var row=0;row<rows;row++){if((bits[row>>3]>>(row&7)&1)!=0){end[row]=0;deadRows++;}}
            if(deadRows!=dead.Count){throw new InvalidDataException("A deleted-row map has an invalid count.");}
        }
        var chunk=new Chunk<TKey>(this.Number,this.nextId,new(keys,SharedVersions.Zero,end,SharedVersions.None,new ColumnPayload(new byte[image.Columns][],cache,image))){Count=rows,Dead=deadRows,Closed=true,Stored=stored};
        if(deadRows!=0){chunk.MinimumEnd=0;}
        this.Publish(chunk);this.list=[..this.list,chunk];
        for(var row=0;row<rows;row++){
            if(end[row]==0){continue;}
            var hash=KeyBytes.Hash(in keys[row]);if((int)(hash>>shift)!=this.Number){throw new InvalidDataException("A stored key belongs to another partition.");}
            if(this.Probe(keys[row],hash).Found){throw new InvalidDataException("A stored key has two live rows.");}
            this.Insert(hash,chunk.Id,row);this.live++;
        }
    }
    internal void Expect(int rows){this.Rebuild(rows);}
}
