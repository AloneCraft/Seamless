using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
namespace Seamless.Collections;

public class SerializedList<T>(string path,long initialCapacity = 16,long initialDataCapacity = 4096,StorageTuning? tuning = null):SerializedList<T,global::Seamless.Collections.Serializers.MemoryPack<T>>(path,initialCapacity,initialDataCapacity,tuning);
public class SerializedList<T, TSerializer>:RandomAccessList<T>, IPersistedKeyMatcher where TSerializer : global::Seamless.Collections.Serializers.IStrategy<T> {
    private const long UnusedIndex = -1;
    // Set/HashDictionary が override して true にすると、レコードキー→データオフセットのディスク上のハッシュ索引を維持する。
    // これにより Contains/TryGetValue が O(n) 走査から O(1) 索引 lookup になる(技法 c/d)。
    private PersistedHashIndex? keyIndex;
    private readonly IPersistedKeyPolicy? keyPolicy;
    private Stream indexStream = null!;
    private PersistedFileAccessor indexAccessor = null!;
    private Stream dataStream = null!;
    private PersistedFileAccessor dataAccessor = null!;
    private long persistedCount;
    private StorageTuning tuning;

    public string IndexPath { get; }
    public long DataLength { get; private set; }
    public long DataCapacity { get; private set; }
    public override StorageTuning Tuning => this.tuning;

    public SerializedList(string path,long initialCapacity = 16,long initialDataCapacity = 4096,StorageTuning? tuning = null)
        :this(path,initialCapacity,initialDataCapacity,tuning,null,null){
    }

    internal SerializedList(string path,long initialCapacity,long initialDataCapacity,StorageTuning? tuning,IPersistedKeyPolicy? keyPolicy,IPersistedStorageQuota? quota):base(path){
        StoredValue<T>.ThrowIfRefused();
        MemoryPackShape.ThrowIfTruncated<T,TSerializer>();
        this.keyPolicy=keyPolicy;
        this.StorageQuota=quota;
        if(initialCapacity<1)
            throw new ArgumentOutOfRangeException(nameof(initialCapacity));
        if(initialDataCapacity<1)
            throw new ArgumentOutOfRangeException(nameof(initialDataCapacity));

        this.tuning=tuning??StorageTuning.Default;
        this.IndexPath=path+".index";
        try {
            this.indexStream=this.OpenStream(this.IndexPath);
            this.dataStream=this.OpenStream(this.Path);

            if(this.indexStream.Length==0&&this.dataStream.Length==0) {
                this.Count=0;
                this.Capacity=this.AlignIndexCapacity(initialCapacity);
                this.DataLength=0;
                this.DataCapacity=this.AlignDataCapacity(initialDataCapacity);
                this.StorageQuota?.EnsureTotalBytes(checked(this.GetIndexFileLength(this.Capacity)+this.GetDataFileLength(this.DataCapacity)));
                this.indexStream.SetLength(this.GetIndexFileLength(this.Capacity));
                this.dataStream.SetLength(this.GetDataFileLength(this.DataCapacity));
                this.CreateMappings();
                this.InitializeIndexRange(0,this.Capacity);
                this.persistedCount=0;
            } else {
                if(this.indexStream.Length==0||this.dataStream.Length==0)
                    throw new InvalidDataException("List companion files are incomplete.");
                this.CreateMappings();
                this.LoadState();
            }

            this.ApplyTuning();
            this.InitializeKeyIndex();
        } catch {
            this.keyIndex?.Dispose();
            this.indexAccessor?.Dispose();
            this.dataAccessor?.Dispose();
            this.indexStream?.Dispose();
            this.dataStream?.Dispose();
            throw;
        }
    }

    // Set/HashDictionary が override する。ExtractKeyBytes は payload からキーバイト範囲を切り出す(既定=payload 全体)。
    protected virtual bool UsesKeyIndex => false;
    protected virtual ReadOnlySpan<byte> ExtractKeyBytes(ReadOnlySpan<byte> recordPayload) => recordPayload;

    private string HashIndexPath => this.Path+".hindex";

    private void InitializeKeyIndex() {
        if(!this.UsesKeyIndex)
            return;
        var expectedEntries=this.Count;
        if(this.keyPolicy is not null){
            expectedEntries=0;
        }
        this.keyIndex=new PersistedHashIndex(this.HashIndexPath,this.Tuning,expectedEntries,this.ReserveHashStorage);
        if(this.keyPolicy is null&&this.keyIndex.ListCountAtFlush==this.Count)
            return; // 索引はデータと整合(高速 open)。不一致なら再構築。
        this.RebuildKeyIndex();
    }

    private void RebuildKeyIndex() {
        this.keyIndex!.Clear();
        for(var index = 0L;index<this.Count;index++) {
            var recordOffset = this.ReadIndexUnchecked(index);
            using var memory=this.keyPolicy?.ReserveRead(checked(128+2L*this.ReadRecordLength(recordOffset)));
            var payload = this.ReadRecord(recordOffset);
            var key = this.ExtractKeyBytes(payload);
            this.keyIndex.Upsert(this.HashKey(key),recordOffset,this,key);
        }
        this.keyIndex.SetListCount(this.Count);
        this.keyIndexStale=false;
    }

    // 末尾削除(Remove)などで件数が減ると、ハッシュ索引に消えたレコードが残る(索引に削除は無い)。
    // その場合は古いとだけ記録し、次の検索でまとめて作り直す(BUG-0003)。
    private bool keyIndexStale;

    // データオフセットのレコードキーと probe のキーバイト列を deserialize なしで透過比較する(技法 d)。
    unsafe bool IPersistedKeyMatcher.KeyEqualsAt(long dataOffset,ReadOnlySpan<byte> probeKeyBytes) {
        using var memory=this.keyPolicy?.ReserveRead(checked(128+2L*this.ReadRecordLength(dataOffset)));
        if(this.keyPolicy is {CanBorrowPayload:true} policy&&this.dataAccessor.MappedAccessor is{} mapped){
            var length=this.ReadRecordLength(dataOffset);
            var position=this.GetRecordPosition(dataOffset)+sizeof(int);
            if(position<=mapped.Capacity-length){
                byte* pointer=null;
                var handle=mapped.SafeMemoryMappedViewHandle;
                handle.AcquirePointer(ref pointer);
                try{
                    var borrowed=new ReadOnlySpan<byte>(pointer+mapped.PointerOffset+position,length);
                    return policy.Equals(this.ExtractKeyBytes(borrowed),probeKeyBytes);
                }finally{
                    handle.ReleasePointer();
                }
            }
        }
        if(this.keyPolicy is not null){
            return this.keyPolicy.Equals(this.ExtractKeyBytes(this.ReadRecord(dataOffset)),probeKeyBytes);
        }
        using var record=this.OpenRecord(dataOffset);
        return ByteRange.Equals(this.ExtractKeyBytes(record.Bytes),probeKeyBytes);
    }

    // キーバイト列からデータオフセットを O(1) で解決する。索引未使用なら false。
    protected bool TryLookupKey(ReadOnlySpan<byte> keyBytes,out long recordOffset) =>
        this.TryLookupKey(keyBytes,out recordOffset,-1);

    internal bool TryLookupKey(ReadOnlySpan<byte> keyBytes,out long recordOffset,long knownOffset) {
        // ほかのスレッドが閉じると null になるので、一度だけ読む
        var keyIndex=this.keyIndex;
        if(keyIndex is null) {
            // 閉じた後に「ない」と答えると、読んでいる最中に閉じた全件読みが、欠けた結果を返してしまう
            this.ThrowIfDisposed();
            recordOffset=-1;
            return false;
        }
        if(this.keyIndexStale) {
            this.RebuildKeyIndex();
        }
        return keyIndex.TryGetOffset(this.HashKey(keyBytes),this,keyBytes,out recordOffset,this.keyPolicy is null?knownOffset:-1);
    }

    private ulong HashKey(ReadOnlySpan<byte> key){
        if(this.keyPolicy is not null){
            return this.keyPolicy.Hash(key);
        }
        return ByteRange.Hash(key);
    }

    private void ReserveHashStorage(long hashBytes){
        this.StorageQuota?.EnsureTotalBytes(checked(this.indexStream.Length+this.dataStream.Length+hashBytes));
    }

    protected long KeyIndexEntryCount => this.keyIndex?.EntryCount??0;
    public override void SetTuning(StorageTuning tuning) {
        this.ThrowIfDisposed();
        if(this.tuning.Equals(tuning))
            return;

        PersistedFile.ValidateTuning(tuning);
        var requiresReopen = MemoryMappedListTuning.RequiresReopen(this.tuning,tuning);
        this.tuning=tuning;
        if(requiresReopen) {
            this.ReopenMappings();
            return;
        }

        this.ApplyTuning();
    }

    /// <summary>値をそろえて足す。</summary>
    public override void Add(T item) => this.AddAsIs(StoredValue<T>.Normalize(item));

    internal sealed override void AddAsIs(T item) {
        this.ThrowIfDisposed();
        var bytes = TSerializer.Serialize(ref item);
        if(this.keyPolicy is not null) {
            // キーの決まりが値を書き出すことがあるので、書き出した場所を使い回さない
            bytes=bytes.ToArray();
        }
        this.AppendRecord(bytes);
    }

    internal void AddRawBytes(ReadOnlySpan<byte> item) {
        this.ThrowIfDisposed();
        this.AppendRecord(item);
    }

    //    public override void Add(scoped ReadOnlySpan<byte> item) {
    //        this.ThrowIfDisposed();
    //        this.AppendRecord(item.ToArray());
    //    }

    public void DuplicateRemoval() {
        this.ThrowIfDisposed();
        if(this.Count<2)
            return;

        var writeIndex = 1L;
        using(var indexes=this.indexAccessor.Open())
        using(var data=this.dataAccessor.Open()) {
            this.SortBySerializedBits(indexes,data);

            var previousOffset = this.ReadIndexUnchecked(indexes,0);
            for(var readIndex = 1L;readIndex<this.Count;readIndex++) {
                var currentOffset = this.ReadIndexUnchecked(indexes,readIndex);
                if(this.CompareData(data,previousOffset,currentOffset)==0)
                    continue;
                if(writeIndex!=readIndex) {
                    this.WriteIndexUnchecked(indexes,writeIndex,currentOffset);
                }
                previousOffset=currentOffset;
                writeIndex++;
            }
        }

        // 重複を除くだけなら、索引が指すオフセットのレコードは同じキーのまま残るので索引は有効。
        // 件数が減っても古いとは扱わない(それ以前の Remove で古くなっていた場合はその状態を保つ)。
        var wasStale = this.keyIndexStale;
        this.Count=writeIndex;
        this.OnCountChanged();
        this.keyIndexStale=wasStale;
        this.indexAccessor.Flush();
        // データオフセットは不変なので索引は有効。件数だけ整合させる。
        if(!wasStale) {
            this.keyIndex?.SetListCount(this.Count);
        }
    }

    private void LoadState() {
        if(this.indexStream.Length%sizeof(long)!=0)
            throw new InvalidDataException("The managed list index file length is invalid.");

        this.Capacity=this.indexStream.Length/sizeof(long);
        this.DataCapacity=this.dataStream.Length;
        if(this.Capacity<1)
            throw new InvalidDataException("The managed list index file is empty.");
        if(this.DataCapacity<1)
            throw new InvalidDataException("The managed list data file is empty.");

        this.Count=this.LoadCount();
        this.DataLength=this.LoadDataLength();
        this.persistedCount=this.Count;
    }

    private void CreateMappings() {
        this.indexAccessor=new PersistedFileAccessor(this.indexStream);
        this.dataAccessor=new PersistedFileAccessor(this.dataStream);
    }

    private void ReopenMappings() {
        this.indexAccessor.Flush();
        this.dataAccessor.Flush();
        this.indexAccessor.Dispose();
        this.indexStream.Dispose();
        this.dataAccessor.Dispose();
        this.dataStream.Dispose();
        this.indexStream=this.OpenStream(this.IndexPath);
        this.dataStream=this.OpenStream(this.Path);
        this.CreateMappings();
        this.ApplyTuning();
    }

    protected void Rewrite(IEnumerable<T> items) {
        this.ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(items);
        var materialized = items.ToArray();
        this.Count=0;
        this.DataLength=0;
        this.OnCountChanged();
        this.InitializeIndexRange(0,this.Capacity);
        this.keyIndex?.Clear(); // データ全書き換えでオフセットが変わるため索引を作り直す。
        this.keyIndexStale=false; // 以降の Add で索引を作り直すので、古いものとして扱わない。
        foreach(var item in materialized) {
            this.Add(item);
        }
        this.indexAccessor.Flush();
        this.dataAccessor.Flush();
    }
    private void AppendRecord(ReadOnlySpan<byte> bytes) {
        this.EnsureIndexCapacity(this.Count+1);
        var recordOffset = this.DataLength;
        var recordLength = checked(sizeof(int)+(long)bytes.Length);
        this.EnsureDataCapacity(recordOffset+recordLength);
        PersistedHashIndex.PreparedUpsert prepared=default;
        if(this.keyIndex is not null){
            var key=this.ExtractKeyBytes(bytes);
            prepared=this.keyIndex.PrepareUpsert(this.HashKey(key),this,key);
        }
        this.WriteRecord(recordOffset,bytes);
        this.WriteIndexUnchecked(this.Count,recordOffset);
        this.Count++;
        this.DataLength=recordOffset+recordLength;
        this.OnCountChanged();
        if(this.keyIndex is not null) {
            // entryCount は公開時に header へ書く。listCount は reopen 検証専用のため
            // 毎 Add では書かず Dispose/Rewrite/DuplicateRemoval 時にだけ確定する(書込みオーバーヘッド削減)。
            this.keyIndex.PublishPrepared(prepared,recordOffset);
        }
    }

    private void EnsureIndexCapacity(long minimumCapacity) {
        if(minimumCapacity<=this.Capacity)
            return;
        var newCapacity = this.AlignIndexCapacity(Math.Max(this.Capacity*2,minimumCapacity));
        this.RemapIndex(newCapacity);
    }

    private void EnsureDataCapacity(long minimumLength) {
        if(minimumLength<=this.DataCapacity)
            return;
        var newCapacity = this.AlignDataCapacity(Math.Max(this.DataCapacity*2,minimumLength));
        this.RemapData(newCapacity);
    }

    internal override long StorageBytes => this.indexStream.Length+this.dataStream.Length+(this.keyIndex?.FileLength??0);

    internal override PersistedCommitState Commit() {
        this.ThrowIfDisposed();
        if(this.keyIndexStale) {
            this.RebuildKeyIndex();
        }
        this.keyIndex?.SetListCount(this.Count);
        this.indexAccessor.Flush();
        this.dataAccessor.Flush();
        this.keyIndex?.FlushToDisk();
        PersistedFile.FlushToDisk(this.indexStream);
        PersistedFile.FlushToDisk(this.dataStream);
        return new(this.Count,this.DataLength);
    }

    internal override void RollbackTo(PersistedCommitState state) {
        this.ThrowIfDisposed();
        if(state.Count<0||state.Count>this.Count||state.DataLength<0||state.DataLength>this.DataCapacity)
            throw new InvalidDataException("The saved state does not match the list files.");
        this.Count=state.Count;
        this.DataLength=state.DataLength;
        this.OnCountChanged();
        if(this.keyIndex is not null) {
            this.RebuildKeyIndex();
        }
    }

    private void RemapIndex(long newCapacity) {
        this.StorageQuota?.EnsureTotalBytes(this.GetIndexFileLength(newCapacity)+this.dataStream.Length+(this.keyIndex?.FileLength??0));
        var oldCapacity = this.Capacity;
        this.indexAccessor.Flush();
        this.indexAccessor.Dispose();
        this.Capacity=newCapacity;
        this.indexStream.SetLength(this.GetIndexFileLength(newCapacity));
        this.indexAccessor=new PersistedFileAccessor(this.indexStream);
        this.InitializeIndexRange(oldCapacity,newCapacity);
        this.ApplyTuning();
    }

    private void RemapData(long newCapacity) {
        this.StorageQuota?.EnsureTotalBytes(this.indexStream.Length+this.GetDataFileLength(newCapacity)+(this.keyIndex?.FileLength??0));
        this.dataAccessor.Flush();
        this.dataAccessor.Dispose();
        this.DataCapacity=newCapacity;
        this.dataStream.SetLength(this.GetDataFileLength(newCapacity));
        this.dataAccessor=new PersistedFileAccessor(this.dataStream);
        this.ApplyTuning();
    }

    private void SortBySerializedBits(PersistedView indexes,PersistedView data) {
        var stack = new Stack<(long Left,long Right)>();
        stack.Push((0,this.Count-1));

        while(stack.Count>0) {
            var (leftStart,rightStart)=stack.Pop();
            var left = leftStart;
            var right = rightStart;

            while(left<right) {
                var i = left;
                var j = right;
                var pivotOffset = this.ReadIndexUnchecked(indexes,left+((right-left)>>1));

                while(i<=j) {
                    while(this.CompareData(data,this.ReadIndexUnchecked(indexes,i),pivotOffset)<0) {
                        i++;
                    }
                    while(this.CompareData(data,this.ReadIndexUnchecked(indexes,j),pivotOffset)>0) {
                        j--;
                    }
                    if(i<=j) {
                        if(i!=j) {
                            this.SwapIndex(indexes,i,j);
                        }
                        i++;
                        j--;
                    }
                }

                if((j-left)<(right-i)) {
                    if(i<right) {
                        stack.Push((i,right));
                    }
                    right=j;
                } else {
                    if(left<j) {
                        stack.Push((left,j));
                    }
                    left=i;
                }
            }
        }
    }

    private void SwapIndex(PersistedView indexes,long left,long right) {
        var leftOffset = this.ReadIndexUnchecked(indexes,left);
        var rightOffset = this.ReadIndexUnchecked(indexes,right);
        this.WriteIndexUnchecked(indexes,left,rightOffset);
        this.WriteIndexUnchecked(indexes,right,leftOffset);
    }

    private int CompareData(PersistedView data,long leftOffset,long rightOffset) {
        if(leftOffset==rightOffset)
            return 0;

        var leftLength = this.ReadRecordLength(data,leftOffset,this.DataLength);
        var rightLength = this.ReadRecordLength(data,rightOffset,this.DataLength);
        var leftPosition = this.GetRecordPosition(leftOffset)+sizeof(int);
        var rightPosition = this.GetRecordPosition(rightOffset)+sizeof(int);
        if(data.TrySpan(leftPosition,leftLength,out var left)&&data.TrySpan(rightPosition,rightLength,out var right))
            return left.SequenceCompareTo(right);

        var minimumLength = Math.Min(leftLength,rightLength);
        for(var i = 0;i<minimumLength;i++) {
            var leftByte = data.Read<byte>(leftPosition+i);
            var rightByte = data.Read<byte>(rightPosition+i);
            if(leftByte!=rightByte)
                return leftByte.CompareTo(rightByte);
        }

        return leftLength.CompareTo(rightLength);
    }

    protected override T GetItem(long index) {
        return this.DeserializeAt(this.ReadIndexUnchecked(index));
    }

    protected override void OnCountChanged() {
        if(this.Count<this.persistedCount) {
            this.InitializeIndexRange(this.Count,this.persistedCount);
            if(this.keyIndex is not null) {
                this.keyIndexStale=true;
            }
        }
        this.persistedCount=this.Count;
    }

    protected override void DisposeCore() {
        try {
            if(this.keyIndex is not null) {
                try {
                    // 古い索引は、開き直したときに再構築されるよう件数の不一致を記録する。
                    if(this.keyIndexStale) {
                        this.keyIndex.SetListCount(-1);
                    } else {
                        this.keyIndex.SetListCount(this.Count);
                    }
                } finally {
                    this.keyIndex.Dispose();
                    this.keyIndex=null;
                }
            }
        } finally {
            try {
                PersistedFile.Dispose(this.indexStream,this.indexAccessor);
            } finally {
                PersistedFile.Dispose(this.dataStream,this.dataAccessor);
            }
        }
    }

    private T DeserializeAt(long recordOffset) {
        using var record=this.OpenRecord(recordOffset);
        return TSerializer.Deserialize(record.Bytes);
    }

    /// <summary>1件の中身を押さえて見る。メモリにあれば写さない。離すまで、この一覧を伸ばさない。</summary>
    private protected PersistedRecord OpenRecord(long recordOffset) {
        var view=this.dataAccessor.Open();
        try {
            var length=this.ReadRecordLength(view,recordOffset,this.DataLength);
            if(WorkKeyComparison.Counters is{} counters){counters.PayloadBytes+=length;}
            var position=this.GetRecordPosition(recordOffset)+sizeof(int);
            if(view.TrySpan(position,length,out var bytes)) {
                return new(view,bytes);
            } else {
                var copied=new byte[length];
                view.Read(position,copied);
                return new(view,copied);
            }
        } catch {
            view.Dispose();
            throw;
        }
    }

    // データオフセットのレコード payload(TSerializer が扱うバイト列)を読む。
    protected byte[] ReadRecordPayload(long recordOffset) => this.ReadRecord(recordOffset);
    protected int GetRecordByteLength(long recordOffset)=>this.ReadRecordLength(recordOffset);

    // index 番目のレコードのデータオフセット。索引が指す最新レコードかどうかの判定(逐次走査)に使う。
    protected long GetRecordOffset(long index) {
        if((ulong)index>=(ulong)this.Count)
            throw new ArgumentOutOfRangeException(nameof(index));
        return this.ReadIndexUnchecked(index);
    }

    internal int GetSerializedByteLength(long index){
        this.ThrowIfDisposed();
        return this.ReadRecordLength(this.GetRecordOffset(index));
    }

    // The caller proves the identity string key, Ordinal comparer and standard MemoryPack formatter.
    internal unsafe bool TryCompareMappedOrdinalString(long index,string? key,out int comparison) {
        comparison=0;
        if(this.dataAccessor.MappedAccessor is not{} mapped)
            return false;

        var offset=this.GetRecordOffset(index);
        var length=this.ReadRecordLength(offset);
        var position=this.GetRecordPosition(offset)+sizeof(int);
        if(position>mapped.Capacity-length)
            return false;

        byte* pointer=null;
        var handle=mapped.SafeMemoryMappedViewHandle;
        handle.AcquirePointer(ref pointer);
        try {
            var payload=new ReadOnlySpan<byte>(pointer+mapped.PointerOffset+position,length);
            return TryCompareMemoryPackString(payload,key,out comparison);
        } finally {
            handle.ReleasePointer();
        }
    }

    internal static bool TryCompareMemoryPackString(ReadOnlySpan<byte> payload,string? key,out int comparison) {
        comparison=0;
        if(payload.Length<sizeof(int))
            return false;

        // MemoryPack stores a positive UTF-16 length, or a complemented UTF-8 byte length
        // followed by the UTF-16 length. Defer to its decoder for other accepted forms and errors.
        var length=BinaryPrimitives.ReadInt32LittleEndian(payload);
        payload=payload[sizeof(int)..];
        if(length is -1 or 0) {
            if(!payload.IsEmpty)
                return false;
            comparison=length==-1 ? (key is null ? 0 : -1) : (key is null ? 1 : -key.Length);
            return true;
        }

        if(length>0) {
            if((long)length*sizeof(char)!=payload.Length)
                return false;
            comparison=key is null ? 1 : MemoryMarshal.Cast<byte,char>(payload).SequenceCompareTo(key.AsSpan());
            return true;
        }

        if(payload.Length<sizeof(int)||~length!=payload.Length-sizeof(int))
            return false;
        var characters=BinaryPrimitives.ReadInt32LittleEndian(payload);
        payload=payload[sizeof(int)..];
        if(characters<=0||characters>payload.Length||payload.Length>int.MaxValue/3-sizeof(int)-1)
            return false;

        var needle=key.AsSpan();
        comparison=key is null ? 1 : 0;
        if(characters==payload.Length&&System.Text.Ascii.IsValid(payload)) {
            var count=Math.Min(payload.Length,needle.Length);
            for(var i=0;comparison==0&&i<count;i++)
                comparison=payload[i]-needle[i];

            if(comparison==0)
                comparison=payload.Length-needle.Length;
            return true;
        }

        // UTF-8 lexical order differs from Ordinal for supplementary characters.
        // Validate the whole record even after finding the first difference.
        var position=0;
        while(!payload.IsEmpty) {
            if(System.Text.Rune.DecodeFromUtf8(payload,out var rune,out var consumed)!=OperationStatus.Done)
                return false;

            payload=payload[consumed..];
            var scalar=rune.Value;
            if(rune.IsBmp) {
                CompareUnit((char)scalar,needle,ref position,ref comparison);
            } else {
                scalar-=0x10000;
                CompareUnit((char)((scalar >> 10)+0xd800),needle,ref position,ref comparison);
                CompareUnit((char)((scalar & 0x3ff)+0xdc00),needle,ref position,ref comparison);
            }
        }

        if(position!=characters)
            return false;
        if(comparison==0)
            comparison=position-needle.Length;
        return true;

        static void CompareUnit(char value,ReadOnlySpan<char> needle,ref int position,ref int result) {
            if(result==0)
                result=position<needle.Length ? value-needle[position] : 1;
            position++;
        }
    }

    internal unsafe bool TryCompareWorkKey(long index,SerializedWorkKey probe,SerializedWorkKeyKind kind,bool prefix,out int comparison){
        comparison=0;
        var mapping=this.dataAccessor.MappedAccessor;
        byte* pointer=null;
        if(mapping is not null){mapping.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);}
        try{
            var payload=this.ComparisonPayload(index,pointer,mapping);
            if(!SerializedWorkKey.TryReadMemoryPack(payload,kind,prefix,out var key)||!key.TryCompare(probe,out comparison)){
                return false;
            }
            WorkKeyComparison.Record(true,0,0,payload.Length);
            return true;
        }finally{
            if(mapping is not null){mapping.SafeMemoryMappedViewHandle.ReleasePointer();}
        }
    }

    internal unsafe bool TryCompareWorkKeys(long first,long second,SerializedWorkKeyKind kind,bool prefix,out int comparison){
        comparison=0;
        var mapping=this.dataAccessor.MappedAccessor;
        byte* pointer=null;
        if(mapping is not null){mapping.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);}
        try{
            var left=this.ComparisonPayload(first,pointer,mapping);
            var right=this.ComparisonPayload(second,pointer,mapping);
            if(!SerializedWorkKey.TryReadMemoryPack(left,kind,prefix,out var leftKey)
                ||!SerializedWorkKey.TryReadMemoryPack(right,kind,prefix,out var rightKey)
                ||!leftKey.TryCompare(rightKey,out comparison)){
                return false;
            }
            WorkKeyComparison.Record(true,0,0,(long)left.Length+right.Length);
            return true;
        }finally{
            if(mapping is not null){mapping.SafeMemoryMappedViewHandle.ReleasePointer();}
        }
    }

    private unsafe ReadOnlySpan<byte> ComparisonPayload(long index,byte* pointer,System.IO.MemoryMappedFiles.MemoryMappedViewAccessor? mapping){
        var offset=this.GetRecordOffset(index);
        if(mapping is null){return this.ReadRecord(offset);}
        var length=this.ReadRecordLength(offset);
        var position=this.GetRecordPosition(offset)+sizeof(int);
        if(position>mapping.Capacity-length){return this.ReadRecord(offset);}
        return new ReadOnlySpan<byte>(pointer+mapping.PointerOffset+position,length);
    }

    private byte[] ReadRecord(long recordOffset) {
        using var record=this.OpenRecord(recordOffset);
        return record.Bytes.ToArray();
    }

    private int ReadRecordLength(long recordOffset) {
        using var data=this.dataAccessor.Open();
        return this.ReadRecordLength(data,recordOffset,this.DataLength);
    }

    private int ReadRecordLength(PersistedView data,long recordOffset,long dataLength) {
        if(recordOffset<0||recordOffset>dataLength-sizeof(int))
            throw new InvalidDataException("The managed list record offset is invalid.");

        var length = data.Read<int>(this.GetRecordPosition(recordOffset));
        if(length<0||recordOffset+sizeof(int)+(long)length>dataLength)
            throw new InvalidDataException("The managed list record length is invalid.");
        return length;
    }

    private void WriteRecord(long recordOffset,ReadOnlySpan<byte> bytes) {
        var position = this.GetRecordPosition(recordOffset);
        using var data=this.dataAccessor.Open();
        data.Write(position,bytes.Length);
        if(bytes.Length!=0) {
            data.Write(position+sizeof(int),bytes);
        }
    }

    private long GetIndexFileLength(long capacity) => checked(capacity*sizeof(long));
    private long GetDataFileLength(long dataCapacity) => dataCapacity;
    private long GetIndexOffset(long index) => checked(index*sizeof(long));
    private long GetRecordPosition(long recordOffset) => recordOffset;

    private long AlignIndexCapacity(long capacity) => MemoryMappedListTuning.AlignElementCapacity(capacity,sizeof(long));
    private long AlignDataCapacity(long capacity) => MemoryMappedListTuning.AlignBytes(capacity);

    private Stream OpenStream(string path) {
        return PersistedFile.Open(path,this.Tuning);
    }

    private void ApplyTuning() {
        MemoryMappedListTuning.ApplyTuning(this.indexStream,this.indexAccessor,this.Tuning);
        MemoryMappedListTuning.ApplyTuning(this.dataStream,this.dataAccessor,this.Tuning);
        this.keyIndex?.SetTuning(this.Tuning);
    }

    private long ReadIndexUnchecked(long index) => this.indexAccessor.ReadInt64(this.GetIndexOffset(index));

    private long ReadIndexUnchecked(PersistedView indexes,long index) => indexes.Read<long>(this.GetIndexOffset(index));

    private void WriteIndexUnchecked(long index,long recordOffset) {
        this.indexAccessor.Write(this.GetIndexOffset(index),recordOffset);
    }
    private void WriteIndexUnchecked(PersistedView indexes,long index,long recordOffset) => indexes.Write(this.GetIndexOffset(index),recordOffset);

    // 保存(Commit)済みの部分は連続している。保存後に追記した未確定の部分は、強制終了でファイルへ書き戻された順序が歯抜けになりうるので、
    // 最初の未使用エントリまでを数える。それより先の有効に見えるエントリは未確定なので、RollbackTo が保存済みの件数へ戻すときに捨てる。
    // 保存済みの部分に歯抜けがあれば、数えた件数が保存済みの件数より少なくなり、RollbackTo が拒否する。
    private long LoadCount() {
        var count = 0L;
        using var indexes=this.indexAccessor.Open();
        for(var index = 0L;index<this.Capacity;index++) {
            var recordOffset = this.ReadIndexUnchecked(indexes,index);
            if(recordOffset==UnusedIndex) {
                break;
            }
            if(recordOffset<0)
                throw new InvalidDataException("The managed list index file contains an invalid offset.");
            count++;
        }
        return count;
    }

    private long LoadDataLength() {
        var dataLength = 0L;
        using var indexes=this.indexAccessor.Open();
        using var data=this.dataAccessor.Open();
        for(var index = 0L;index<this.Count;index++) {
            var recordOffset = this.ReadIndexUnchecked(indexes,index);
            long recordEnd;
            try {
                var recordLength = this.ReadRecordLength(data,recordOffset,this.DataCapacity);
                recordEnd=checked(recordOffset+sizeof(int)+(long)recordLength);
            } catch(InvalidDataException) {
                // 保存後に追記した未確定の記録は、強制終了で壊れうる。壊れた記録から先は未確定として数えない(保存済みの部分なら RollbackTo が拒否する)。
                this.Count=index;
                break;
            }
            if(recordEnd>dataLength)
                dataLength=recordEnd;
        }
        return dataLength;
    }

    private void InitializeIndexRange(long startIndex,long endIndexExclusive) {
        const int Most=1<<20;
        using var indexes=this.indexAccessor.Open();
        for(var index = startIndex;index<endIndexExclusive;index+=Most) {
            var count=(int)Math.Min(endIndexExclusive-index,Most);
            if(indexes.TrySpan(this.GetIndexOffset(index),count*sizeof(long),out var unused)) {
                MemoryMarshal.Cast<byte,long>(unused).Fill(UnusedIndex);
            } else {
                for(var at=index;at<index+count;at++) {
                    this.WriteIndexUnchecked(indexes,at,UnusedIndex);
                }
            }
        }
    }
}

public sealed class BlittableList<T>:RandomAccessList<T>
    where T : unmanaged {
    private const long HeaderLength = sizeof(long);
    private Stream stream = null!;
    private PersistedFileAccessor accessor = null!;
    private StorageTuning tuning;

    public override StorageTuning Tuning => this.tuning;

    public BlittableList(string path,long initialCapacity = 16,StorageTuning? tuning = null) : base(path) {
        StoredValue<T>.ThrowIfRefused();
        if(initialCapacity<1)
            throw new ArgumentOutOfRangeException(nameof(initialCapacity));
        this.tuning=tuning??StorageTuning.Default;
        try {
            this.stream=this.OpenStream(this.Path);
            var elementSize = Unsafe.SizeOf<T>();
            var initializeHeader = this.stream.Length==0;
            if(this.stream.Length==0) {
                this.Count=0;
                this.Capacity=this.AlignCapacity(initialCapacity,elementSize);
                this.stream.SetLength(this.GetFileLength(this.Capacity,elementSize));
            } else {
                if(this.stream.Length<HeaderLength||(this.stream.Length-HeaderLength)%elementSize!=0)
                    throw new InvalidDataException("The fixed list file length is invalid.");
                this.Capacity=(this.stream.Length-HeaderLength)/elementSize;
            }
            this.CreateMapping();
            if(initializeHeader)
                this.WriteCount();
            else {
                this.Count=this.LoadCount();
                if(this.Count<0||this.Count>this.Capacity)
                    throw new InvalidDataException("The fixed list count is invalid.");
            }
            this.ApplyTuning();
        } catch {
            this.accessor?.Dispose();
            this.stream?.Dispose();
            throw;
        }
    }

    /// <summary>値をそろえて足す。</summary>
    public override void Add(T item) => this.AddAsIs(StoredValue<T>.Normalize(item));

    internal override void AddAsIs(T item) {
        this.ThrowIfDisposed();
        this.EnsureCapacity(this.Count+1);
        this.accessor.Write(this.GetOffset(this.Count),ref item,0,this.Count+1);
        this.Count++;
    }

    public override void SetTuning(StorageTuning tuning) {
        this.ThrowIfDisposed();
        if(this.tuning.Equals(tuning))
            return;
        PersistedFile.ValidateTuning(tuning);
        var requiresReopen = MemoryMappedListTuning.RequiresReopen(this.tuning,tuning);
        this.tuning=tuning;
        if(requiresReopen) {
            this.ReopenMapping();
            return;
        }
        this.ApplyTuning();
    }

    protected override T GetItem(long index) => this.accessor.Read<T>(this.GetOffset(index));

    public override ReadOnlySpan<T> AsSpan(long start,int length) {
        this.ThrowIfDisposed();
        this.ValidateSpanRange(start,length);
        if(length==0)
            return ReadOnlySpan<T>.Empty;
        var items=new T[length];
        this.CopyTo(start,items);
        return items;
    }

    private void CopyTo(long start,Span<T> items) {
        // バイト数が int に収まる範囲に分ける
        var most=Math.Max(1,(1<<30)/Unsafe.SizeOf<T>());
        using var view=this.accessor.Open();
        while(!items.IsEmpty) {
            var count=Math.Min(items.Length,most);
            view.Read(this.GetOffset(start),MemoryMarshal.AsBytes(items[..count]));
            items=items[count..];
            start+=count;
        }
    }

    /// <summary>列挙が先に読んだ値。足した値は書き換わらないので、件数を戻すまで使える。</summary>
    private sealed class ReadWindow(T[] items) {
        internal readonly T[] Items=items;
        /// <summary>作ったスレッド。列挙を写してほかのスレッドで進めると、そのスレッドは自分の置き場を作る。</summary>
        internal readonly int Thread=Environment.CurrentManagedThreadId;
        internal long Start;
        internal int Count,Rollbacks;
    }
    private int rollbacks;

    internal override T ReadNext(long index,ref object? window) {
        if(this.accessor.InMemory) {
            return this[index];
        }
        this.ThrowIfDisposed();
        if((ulong)index>=(ulong)this.Count)
            throw new ArgumentOutOfRangeException(nameof(index));
        var read=window as ReadWindow;
        if(read is null||read.Thread!=Environment.CurrentManagedThreadId) {
            // 1件ごとに押さえると遅いので、4KBまで先に読む
            read=new(new T[Math.Min(this.Count-index,Math.Max(1,4096/Unsafe.SizeOf<T>()))]);
            window=read;
        } else if(read.Rollbacks==this.rollbacks&&(ulong)(index-read.Start)<(ulong)read.Count) {
            return read.Items[index-read.Start];
        } else {
        }
        // 途中で例外になっても、前の中身を今の番号の値として返さない
        read.Count=0;
        var count=(int)Math.Min(this.Count-index,read.Items.Length);
        this.CopyTo(index,read.Items.AsSpan(0,count));
        read.Start=index;
        read.Rollbacks=this.rollbacks;
        read.Count=count;
        return read.Items[0];
    }

    protected override void OnCountChanged() {
        this.WriteCount();
    }

    protected override void DisposeCore() => PersistedFile.Dispose(this.stream,this.accessor);

    internal override long StorageBytes => this.stream.Length;

    internal override PersistedCommitState Commit() {
        this.ThrowIfDisposed();
        this.accessor.Flush();
        PersistedFile.FlushToDisk(this.stream);
        return new(this.Count,this.Count*Unsafe.SizeOf<T>());
    }

    internal override void RollbackTo(PersistedCommitState state) {
        this.ThrowIfDisposed();
        if(state.Count<0||state.Count>this.Count)
            throw new InvalidDataException("The saved state does not match the list file.");
        this.rollbacks++;
        this.Count=state.Count;
        this.OnCountChanged();
    }

    private void EnsureCapacity(long minimumCapacity) {
        if(minimumCapacity<=this.Capacity)
            return;
        var elementSize = Unsafe.SizeOf<T>();
        var newCapacity = this.AlignCapacity(Math.Max(this.Capacity*2,minimumCapacity),elementSize);
        this.StorageQuota?.EnsureTotalBytes(this.GetFileLength(newCapacity,elementSize));
        this.accessor.Flush();
        this.accessor.Dispose();
        this.Capacity=newCapacity;
        this.stream.SetLength(this.GetFileLength(newCapacity,elementSize));
        this.CreateMapping();
        this.ApplyTuning();
    }

    private void CreateMapping() {
        this.accessor=new PersistedFileAccessor(this.stream);
    }

    private void ReopenMapping() {
        this.accessor.Flush();
        this.accessor.Dispose();
        this.stream.Dispose();
        this.stream=this.OpenStream(this.Path);
        this.CreateMapping();
        this.ApplyTuning();
    }

    private Stream OpenStream(string path) =>
        PersistedFile.Open(path,this.Tuning);

    private void ApplyTuning() =>
        MemoryMappedListTuning.ApplyTuning(this.stream,this.accessor,this.Tuning);

    private long LoadCount() => this.accessor.ReadInt64(0);
    private void WriteCount() => this.accessor.Write(0,this.Count);

    private long GetOffset(long index) => checked(HeaderLength+index*(long)Unsafe.SizeOf<T>());
    private long GetFileLength(long capacity,int elementSize) => checked(HeaderLength+capacity*(long)elementSize);
    private long AlignCapacity(long capacity,int elementSize) =>
        MemoryMappedListTuning.AlignElementCapacity(capacity,elementSize);
}
