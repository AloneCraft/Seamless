using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Seamless.Collections;
namespace Seamless.Collections.Persisted;

internal interface IPersistedDictionary<TKey, TValue>:IReadOnlyDictionary<TKey,TValue>, IDisposable
    where TKey : notnull {
    string Path { get; }
    void Set(TKey key,TValue value);
    IPersistedDictionary<TKey,TValue> Compact();
    void SetDisposeAction(Action? action);
}

public sealed class HashDictionary<TKey,TValue>:IReadOnlyDictionary<TKey,TValue>,IDisposable where TKey:notnull{
    private readonly IPersistedDictionary<TKey,TValue> dictionary;
    public HashDictionary(string path,long initialCapacity=16,long initialDataCapacity=4096,StorageTuning? tuning=null)
        :this(CreateCore(path,initialCapacity,initialDataCapacity,tuning)){
    }
    private HashDictionary(IPersistedDictionary<TKey,TValue> dictionary){
        this.dictionary=dictionary;
    }
    /// <summary>キーと値の保存形式を指定して辞書を開く。既存ファイルには作成時と同じ形式を指定する。</summary>
    public static HashDictionary<TKey,TValue> CreateWithSerializers<TKeySerializer,TValueSerializer>(string path,long initialCapacity=16,long initialDataCapacity=4096,StorageTuning? tuning=null)
        where TKeySerializer:global::Seamless.Collections.Serializers.IStrategy<TKey>
        where TValueSerializer:global::Seamless.Collections.Serializers.IStrategy<TValue>
        =>new(new SerializedDictionary<TKey,TValue,TKeySerializer,TValueSerializer>(path,initialCapacity,initialDataCapacity,tuning));
    public           string                            Path   => this.dictionary.Path;
    public           IEnumerable<TKey>                 Keys   => this.dictionary.Keys;
    public           IEnumerable<TValue>               Values => this.dictionary.Values;
    public           int                               Count  => this.dictionary.Count;
    public TValue this[TKey key] => this.dictionary[key];

    public void Set(TKey key,TValue value) =>
        this.dictionary.Set(key,value);

    /// <summary>
    /// 同じキーの最新の値だけを残してキー順に並べ直し(ファイルをその場で書き換える)、そのまま保存する。
    /// 共通ストアから作った辞書ではストア全体を <see cref="global::Seamless.Execution.Store.Save"/> する(保存番号が 1 つ増える)。
    /// 単独で作った辞書ではこの辞書だけをコミットする。
    /// 書き換えは保存済みの内容を壊すので、書き換えたあと保存の前に閉じると保存した状態へ戻せない。それを起こさないよう、必ず保存までを 1 回で行う。
    /// この辞書の、書き換え前の保存(古い保存番号)は使えなくなる。
    /// </summary>
    public HashDictionary<TKey,TValue> CompactSave() {
        this.dictionary.Compact();
        if(this.saveAction is { } save) {
            save();
        } else {
            this.Committable.Commit();
        }
        return this;
    }

    // 共通ストアに接続されたとき、ストア全体の保存を呼ぶ口が入る。
    private Action? saveAction;
    internal void SetSaveAction(Action? action) => this.saveAction=action;

    public bool ContainsKey(TKey key) =>
        this.dictionary.ContainsKey(key);

    public bool TryGetValue(TKey key,[MaybeNullWhen(false)] out TValue value) =>
        this.dictionary.TryGetValue(key,out value);

    public IEnumerator<KeyValuePair<TKey,TValue>> GetEnumerator() =>
        this.dictionary.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() =>
        this.GetEnumerator();

    public void Dispose() =>
        this.dictionary.Dispose();

    internal void SetDisposeAction(Action? action) =>
        this.dictionary.SetDisposeAction(action);

    // 実体はどちらも SerializedList 派生なので、保存・復元・予算の口を持つ。
    internal IPersistedCommittable Committable => (IPersistedCommittable)this.dictionary;

    private static IPersistedDictionary<TKey,TValue> CreateCore(string path,long initialCapacity,long initialDataCapacity,StorageTuning? tuning) {
        // キーと値の両方が固定長なら、global::Seamless.Collections.Serializers.Auto は Blittable と同じ生バイトを書く(リフレクション不要)。
        // どちらかが参照を含むときは、従来どおり両方とも MemoryPack にしてレコード本体の形式を変えない。
        if(!RuntimeHelpers.IsReferenceOrContainsReferences<TKey>()&&!RuntimeHelpers.IsReferenceOrContainsReferences<TValue>()) {
            return new SerializedDictionary<TKey,TValue,global::Seamless.Collections.Serializers.Auto<TKey>,global::Seamless.Collections.Serializers.Auto<TValue>>(path,initialCapacity,initialDataCapacity,tuning);
        }

        return new SerializedDictionary<TKey,TValue,global::Seamless.Collections.Serializers.MemoryPack<TKey>,global::Seamless.Collections.Serializers.MemoryPack<TValue>>(path,initialCapacity,initialDataCapacity,tuning);
    }
}

internal sealed class SerializedDictionary<TKey, TValue, TKeySerializer, TValueSerializer>
    :SerializedList<SerializedDictionary<TKey,TValue,TKeySerializer,TValueSerializer>.Entry,SerializedDictionary<TKey,TValue,TKeySerializer,TValueSerializer>.EntrySerializer>, IPersistedDictionary<TKey,TValue>
    where TKey : notnull
    where TKeySerializer : global::Seamless.Collections.Serializers.IStrategy<TKey>
    where TValueSerializer : global::Seamless.Collections.Serializers.IStrategy<TValue> {
    public readonly record struct Entry(TKey Key,TValue Value);

    public readonly struct EntrySerializer:global::Seamless.Collections.Serializers.IStrategy<Entry> {
        public static ReadOnlySpan<byte> Serialize(ref Entry value)=>SerializeOwned(ref value);

        internal static byte[] SerializeOwned(ref Entry value){
            var key = value.Key;
            var item = value.Value;
            // key/value のバイト列は別々のローカルを指す(または MemoryPack の新規配列)ため
            // 同時に有効。中間の .ToArray() を挟まず直接 record バッファへ書き込む(技法b:確保削減)。
            var keyBytes = TKeySerializer.Serialize(ref key);
            var valueBytes = TValueSerializer.Serialize(ref item);
            var bytes = new byte[sizeof(int)+keyBytes.Length+sizeof(int)+valueBytes.Length];
            var span = bytes.AsSpan();
            global::System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(span[..sizeof(int)],keyBytes.Length);
            keyBytes.CopyTo(span[sizeof(int)..]);
            var valueLengthOffset = sizeof(int)+keyBytes.Length;
            global::System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(span.Slice(valueLengthOffset,sizeof(int)),valueBytes.Length);
            valueBytes.CopyTo(span[(valueLengthOffset+sizeof(int))..]);
            return bytes;
        }

        public static Entry Deserialize(ReadOnlySpan<byte> bytes) {
            if(bytes.Length<sizeof(int)*2) {
                throw new InvalidDataException("The persisted dictionary entry is too short.");
            }
            var keyLength = global::System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes[..sizeof(int)]);
            if(keyLength<0||sizeof(int)+keyLength+sizeof(int)>bytes.Length) {
                throw new InvalidDataException("The persisted dictionary entry contains an invalid key length.");
            }
            var keyBytes = bytes.Slice(sizeof(int),keyLength);
            var valueLengthOffset = sizeof(int)+keyLength;
            var valueLength = global::System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(valueLengthOffset,sizeof(int)));
            if(valueLength<0||valueLengthOffset+sizeof(int)+valueLength>bytes.Length) {
                throw new InvalidDataException("The persisted dictionary entry contains an invalid value length.");
            }
            var valueBytes = bytes.Slice(valueLengthOffset+sizeof(int),valueLength);
            return new(TKeySerializer.Deserialize(keyBytes),TValueSerializer.Deserialize(valueBytes));
        }
    }

    public SerializedDictionary(string path,long initialCapacity = 16,long initialDataCapacity = 4096)
        : this(path,initialCapacity,initialDataCapacity,null) {
    }

    public SerializedDictionary(string path,long initialCapacity,long initialDataCapacity,StorageTuning? tuning)
        : base(Checked(path),initialCapacity,initialDataCapacity,tuning) {
    }

    // 保存できない型は、ファイルを作る前に断る。Entry からは、クラスのキーや値の中が見えない。
    private static string Checked(string path) {
        StoredValue<TKey>.ThrowIfRefused();
        StoredValue<TValue>.ThrowIfRefused();
        MemoryPackShape.ThrowIfTruncated<TKey,TKeySerializer>();
        MemoryPackShape.ThrowIfTruncated<TValue,TValueSerializer>();
        return path;
    }

    // Entry payload=[keyLen][keyBytes][valLen][valBytes]。キーのバイト範囲を索引キーにする。
    protected override bool UsesKeyIndex => true;

    protected override ReadOnlySpan<byte> ExtractKeyBytes(ReadOnlySpan<byte> recordPayload) {
        var keyLength = global::System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(recordPayload[..sizeof(int)]);
        return recordPayload.Slice(sizeof(int),keyLength);
    }

    private static TValue ExtractValue(ReadOnlySpan<byte> recordPayload) {
        var keyLength = global::System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(recordPayload[..sizeof(int)]);
        var valueLengthOffset = sizeof(int)+keyLength;
        var valueLength = global::System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(recordPayload.Slice(valueLengthOffset,sizeof(int)));
        return TValueSerializer.Deserialize(recordPayload.Slice(valueLengthOffset+sizeof(int),valueLength));
    }

    public IEnumerable<TKey> Keys => this.EnumerateLatest().Select(static pair => pair.Key);
    public IEnumerable<TValue> Values => this.EnumerateLatest().Select(static pair => pair.Value);
    // 索引の相異キー数=BCL Dictionary.Count と同義。フル辞書構築を避け O(1) で返す。
    public new int Count => checked((int)this.KeyIndexEntryCount);

    public TValue this[TKey key] => this.TryGetValue(key,out var value)
        ? value
        : throw new KeyNotFoundException();

    public void Set(TKey key,TValue value) => this.Add(new Entry(key,value));
    // Entry のままでは、キーや値がクラスのときに中がそろわない。
    public override void Add(Entry item) =>
        this.AddAsIs(new Entry(StoredValue<TKey>.Normalize(item.Key),StoredValue<TValue>.Normalize(item.Value)));

    public bool ContainsKey(TKey key) {
        key=StoredValue<TKey>.Normalize(key);
        var keyBytes = TKeySerializer.Serialize(ref key);
        return this.TryLookupKey(keyBytes,out _);
    }

    // O(1) 索引 lookup → 一致時のみ値のみ deserialize(キーは索引側でバイト透過比較=技法d)。
    public bool TryGetValue(TKey key,[MaybeNullWhen(false)] out TValue value) {
        key=StoredValue<TKey>.Normalize(key);
        var keyBytes = TKeySerializer.Serialize(ref key);
        if(this.TryLookupKey(keyBytes,out var recordOffset)) {
            using var record=this.OpenRecord(recordOffset);
            value=ExtractValue(record.Bytes);
            return true;
        }
        value=default;
        return false;
    }

    public SerializedDictionary<TKey,TValue,TKeySerializer,TValueSerializer> Compact() {
        var latest = new global::System.Collections.Generic.Dictionary<TKey,TValue>();
        foreach(var entry in this) {
            latest[entry.Key]=entry.Value;
        }
        var entries = latest
            .Select(static pair => new Entry(pair.Key,pair.Value))
            .OrderBy(static entry => entry.Key,new SerializedKeyComparer())
            .ToArray();
        this.Rewrite(entries);
        return this;
    }

    IEnumerator<KeyValuePair<TKey,TValue>> IEnumerable<KeyValuePair<TKey,TValue>>.GetEnumerator() => this.EnumerateLatest().GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => this.EnumerateLatest().GetEnumerator();

    // 同じキーを後から Add すると後勝ちで、古いレコードもファイルに残る。全件を辞書に載せる代わりに、
    // レコードを順に読み、キー索引が指す最新のオフセットと一致するレコードだけを返す(メモリに全件を持たない)。
    private IEnumerable<KeyValuePair<TKey,TValue>> EnumerateLatest() {
        // Count(int) は相異キー数を返すよう隠しているので、レコード数は基底の long Count から読む。
        var count = ((RandomAccessList<Entry>)this).Count;
        for(var index = 0L;index<count;index++) {
            var recordOffset = this.GetRecordOffset(index);
            if(this.TryReadLatest(recordOffset,out var entry)) {
                yield return new(entry.Key,entry.Value);
            }
        }
    }

    /// <summary>このレコードが、そのキーの最新なら読む。</summary>
    private bool TryReadLatest(long recordOffset,out Entry entry) {
        using var record=this.OpenRecord(recordOffset);
        if(this.TryLookupKey(this.ExtractKeyBytes(record.Bytes),out var latestOffset,recordOffset)&&latestOffset==recordOffset) {
            entry=EntrySerializer.Deserialize(record.Bytes);
            return true;
        } else {
            entry=default;
            return false;
        }
    }

    private sealed class SerializedKeyComparer:IComparer<TKey> {
        public int Compare(TKey? x,TKey? y) {
            if(x is null) {
                return y is null ? 0 : -1;
            }
            if(y is null) {
                return 1;
            }
            var left = x;
            var right = y;
            var leftBytes = TKeySerializer.Serialize(ref left);
            var rightBytes = TKeySerializer.Serialize(ref right);
            var length = Math.Min(leftBytes.Length,rightBytes.Length);
            for(var index = 0;index<length;index++) {
                var comparison = leftBytes[index].CompareTo(rightBytes[index]);
                if(comparison!=0) {
                    return comparison;
                }
            }
            return leftBytes.Length.CompareTo(rightBytes.Length);
        }
    }

    IPersistedDictionary<TKey,TValue> IPersistedDictionary<TKey,TValue>.Compact() {
        this.Compact();
        return this;
    }

    void IPersistedDictionary<TKey,TValue>.SetDisposeAction(Action? action) =>
        this.SetDisposeAction(action);
}
