using Seamless.Collections.Partitioned;
using Seamless.Collections.Serializers;
using static Seamless.Database.SqlServer.Functions.SqlServerUdtBinary;
namespace Seamless.Database;

/// <summary>取引で書く表の、保存先への操作。表の本体はこれだけに頼る。</summary>
internal interface ITableStorage<TKey,TRecord>:IDisposable,global::Seamless.Execution.IQueryStorageSource where TKey:notnull{
    long GetLongCount();
    bool TryAdd(TKey key,TRecord record);
    /// <summary>キーがあれば置き換え、なければ足す。</summary>
    void Set(TKey key,TRecord record);
    bool Remove(TKey key);
    void Clear();
    bool ContainsKey(TKey key);
    bool TryGetValue(TKey key,out TRecord record);
    /// <summary>始めた時点の行を列挙する。列挙の途中で表を読み書きできる。</summary>
    IEnumerator<TRecord> EnumerateValues();
    IEnumerator<TKey> EnumerateKeys();
    IEnumerable<KeyValuePair<TKey,TRecord>> Pairs{get;}
    /// <summary>始めた時点の行を、まとめて読む写し。</summary>
    TableSnapshot<TKey,TRecord> OpenSnapshot();
    /// <summary>保存先のストアに登録している部品。表を移すときに使う。</summary>
    global::Seamless.Execution.IStoreComponent Component{get;}
}

/// <summary>始めた時点の行を、区切りごとに読む。返した区切りの中身は、次に読むまで有効。</summary>
internal sealed class TableSnapshot<TKey,TRecord>(IEnumerator<KeyValuePair<TKey,TRecord>> rows,Func<KeyValuePair<TKey,TRecord>,long> measure):IDisposable{
    private const int BatchRows=1024;
    private readonly KeyValuePair<TKey,TRecord>[] batch=new KeyValuePair<TKey,TRecord>[BatchRows];
    /// <summary>読んだ行の、キーと行を保存先が書くときのバイト数の合計。</summary>
    internal long PayloadBytes{get;private set;}
    internal ReadOnlyMemory<KeyValuePair<TKey,TRecord>> ReadNext(){
        var count=0;
        while(count<BatchRows&&rows.MoveNext()){
            var item=rows.Current;
            this.PayloadBytes+=measure(item);
            this.batch[count++]=item;
        }
        return this.batch.AsMemory(0,count);
    }
    public void Dispose()=>rows.Dispose();
}

/// <summary>キーのない表の操作。行の全体をキーにする。</summary>
internal sealed class PartitionedKeyStorage<T,TStrategy>(RowTable<T,T,T,TStrategy,RangeLock> table) where T:notnull where TStrategy:struct,IRowStrategy<T,T,T>{
    internal StoredTable<T>.CurrentRows Rows() =>new(this.Enumerate(),this.Count,this.Add,this.Contains,this.Remove,this.Clear,static ()=>{});
    private long Count(){
        var use=table.Begin(false);
        try{
            return table.GetCount(use);
        }finally{
            table.End(use);
        }
    }
    private bool Add(T row){
        row=global::Seamless.Collections.StoredValue<T>.Normalize(row);
        var use=table.Begin(true);
        try{
            return table.Add(use,row,row);
        }finally{
            table.End(use);
            table.EnsureScanReserve();
        }
    }
    private bool Contains(T row){
        var use=table.Begin(false);
        try{
            return table.Contains(use,row);
        }finally{
            table.End(use);
        }
    }
    private bool Remove(T row){
        var use=table.Begin(true);
        try{
            return table.Remove(use,row);
        }finally{
            table.End(use);
        }
    }
    private void Clear(){
        var use=table.Begin(true,true);
        try{
            table.Clear(use);
        }finally{
            table.End(use);
        }
    }
    private IEnumerable<T> Enumerate(){
        using var rows=table.GetSnapshotEnumerator();
        while(rows.MoveNext()){
            yield return rows.Current;
        }
    }
}

/// <summary>独自の保存先の、範囲の錠の表を使う実装。1つの操作ごとに使用区間を始めて終える。</summary>
internal sealed class PartitionedTableStorage<TKey,TRecord,TStrategy>(RowTable<TKey,TRecord,KeyValuePair<TKey,TRecord>,TStrategy,RangeLock> table,string? directory,global::Seamless.Execution.ResourceBudget budget)
    :ITableStorage<TKey,TRecord> where TKey:notnull where TStrategy:struct,IRowStrategy<TKey,TRecord,KeyValuePair<TKey,TRecord>>{
    public global::Seamless.Execution.IStoreComponent Component=>table;
    public long GetLongCount(){
        var use=table.Begin(false);
        try{
            return table.GetCount(use);
        }finally{
            table.End(use);
        }
    }
    public bool TryAdd(TKey key,TRecord record){
        record=global::Seamless.Collections.StoredValue<TRecord>.Normalize(record);
        var use=table.Begin(true);
        try{
            return table.Add(use,key,record);
        }finally{
            table.End(use);
            table.EnsureScanReserve();
        }
    }
    public void Set(TKey key,TRecord record){
        record=global::Seamless.Collections.StoredValue<TRecord>.Normalize(record);
        var use=table.Begin(true);
        try{
            table.Put(use,key,record);
        }finally{
            table.End(use);
            table.EnsureScanReserve();
        }
    }
    public bool Remove(TKey key){
        var use=table.Begin(true);
        try{
            return table.Remove(use,key);
        }finally{
            table.End(use);
        }
    }
    public void Clear(){
        var use=table.Begin(true,true);
        try{
            table.Clear(use);
        }finally{
            table.End(use);
        }
    }
    public bool ContainsKey(TKey key){
        var use=table.Begin(false);
        try{
            return table.Contains(use,key);
        }finally{
            table.End(use);
        }
    }
    public bool TryGetValue(TKey key,out TRecord record){
        var use=table.Begin(false);
        try{
            if(typeof(TStrategy)==typeof(CodecRow<TKey,TRecord,StoreSerializer<TKey>,StoreSerializer<TRecord>>)){
                ObjectDisposedException.ThrowIf(table.IsDisposed,table);
                key=global::Seamless.Collections.StoredValue<TKey>.Normalize(key);
                // キーの寿命はこの探索だけ。長いキーは従来と同じ長さの配列に書く。
                var bytes=StoreSerializer<TKey>.EncodeLookup(key,stackalloc byte[128],out var hash);
                return table.TryGetNormalized(use,ref key,bytes,hash,out record!);
            }
            return table.TryGet(use,key,out record!);
        }finally{
            table.End(use);
        }
    }
    public IEnumerator<TRecord> EnumerateValues(){
        using var rows=table.GetSnapshotEnumerator();
        while(rows.MoveNext()){
            yield return rows.Current.Value;
        }
    }
    public IEnumerator<TKey> EnumerateKeys(){
        using var rows=table.GetSnapshotEnumerator();
        while(rows.MoveNext()){
            yield return rows.Current.Key;
        }
    }
    public IEnumerable<KeyValuePair<TKey,TRecord>> Pairs{
        get{
            using var rows=table.GetSnapshotEnumerator();
            while(rows.MoveNext()){
                yield return rows.Current;
            }
        }
    }
    public TableSnapshot<TKey,TRecord> OpenSnapshot()=>new(table.GetSnapshotEnumerator(),Measure);
    private static long Measure(KeyValuePair<TKey,TRecord> item){
        var key=item.Key;
        var row=item.Value;
        var encoded=TStrategy.EncodeKey(ref key);
        var length=(long)encoded.Length;
        return length+TStrategy.EncodeRow(encoded,ref row).Length;
    }
    string? global::Seamless.Execution.IQueryStorageSource.StorageDirectory=>directory;
    global::Seamless.Execution.ResourceBudget? global::Seamless.Execution.IQueryStorageSource.StorageBudget=>budget;
    bool global::Seamless.Execution.IQueryStorageSource.TryGetKnownRowCount(out long rows){
        rows=table.Count;
        return true;
    }
    /// <summary>一部だけがファイルにあるときは、読み込みの量を言えないので false。</summary>
    bool global::Seamless.Execution.IQueryStorageSource.TryGetStorageWorkload(out long rows,out bool evicted){
        var residency=table.Residency;
        evicted=residency==global::Seamless.Execution.QueryStorageResidency.Evicted;
        if(residency==global::Seamless.Execution.QueryStorageResidency.PartiallyResident){
            rows=0;
            return false;
        }else{
            rows=table.Count;
            return true;
        }
    }
    bool global::Seamless.Execution.IQueryStorageSource.TryGetJoinStorageWorkload(out long rows,out global::Seamless.Execution.QueryStorageResidency residency){
        rows=table.Count;
        residency=table.Residency;
        return true;
    }
    /// <summary>表のデータは保存先の持ち物なので、片付けるものはない。</summary>
    public void Dispose(){
    }
}
