using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
namespace Seamless.Collections.Partitioned;
/// <summary><see cref="Dictionary{TKey,TValue}.TryAdd"/> の結果。メモリやファイルの上限に達したときは例外になる。</summary>
public enum TryAddResult{
    Success,
    KeyAlreadyExists,
}
/// <summary>
/// キーと値の辞書。キーが等しいかどうかは、書き出したバイトの列が同じかどうかで決める。
/// 列挙は始めた時点の内容を返し、列挙の途中で辞書を変えてもよい。同時に使えるのは1スレッドだけ。
/// </summary>
public sealed class Dictionary<TKey,TValue>:Dictionary<TKey,TValue,SingleUser>{
    internal Dictionary(RowTable<TKey,TValue,KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>,SingleUser> table):base(table,table.Begin(true)){
    }
}
/// <summary>
/// キーと値の辞書の、1つの使用区間。破棄すると使い終わる。始めたスレッドだけが使い、そのスレッドで破棄する。
/// 読むために始めたものは、変えようとすると例外になる。列挙は、使い終わると続けられない。
/// </summary>
public class Dictionary<TKey,TValue,TLock>:global::System.Collections.Generic.IDictionary<TKey,TValue>,IReadOnlyDictionary<TKey,TValue>,IDisposable,ITableHandle where TLock:struct,ILockStrategy{
    private readonly RowTable<TKey,TValue,KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>,TLock> table;
    private readonly RowTable<TKey,TValue,KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>,TLock>.Usage usage;
    private readonly bool group;
    internal Dictionary(RowTable<TKey,TValue,KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>,TLock> table,RowTable<TKey,TValue,KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>,TLock>.Usage usage,bool group=false){
        this.table=table;
        this.usage=usage;
        this.group=group;
    }
    private RowTable<TKey,TValue,KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>,TLock> Table{
        get{
            ObjectDisposedException.ThrowIf(this.IsDisposed,this);
            return this.table;
        }
    }
    private RowTable<TKey,TValue,KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>,TLock> Writable{
        get{
            if(this.IsDisposed||!this.usage.Writes){
                Refuse(this,this.IsDisposed);
            }else{
            }
            return this.table;
        }
    }
    private static void Refuse(object collection,bool disposed){
        ObjectDisposedException.ThrowIf(disposed,collection);
        throw new InvalidOperationException("The collection was opened for reading.");
    }
    public bool IsDisposed{get;private set;}
    void ITableHandle.End()=>this.IsDisposed=true;
    global::Seamless.Execution.IQueryStorageSource ITableHandle.Storage=>this.table;
    public bool IsReadOnly=>false;
    public int Count=>checked((int)this.Table.GetCount(this.usage));
    public long EntryCount=>this.Table.GetCount(this.usage);
    public long GetLongCount()=>this.Table.GetCount(this.usage);
    public TValue this[TKey key]{
        get{
            if(this.Table.TryGet(this.usage,key,out var value)){
                return value;
            }else{
                throw new KeyNotFoundException();
            }
        }
        set=>this.Writable.Put(this.usage,key,StoredValue<TValue>.Normalize(value));
    }
    public ICollection<TKey> Keys=>new View<TKey>(this,static pair=>pair.Key);
    public ICollection<TValue> Values=>new View<TValue>(this,static pair=>pair.Value);
    IEnumerable<TKey> IReadOnlyDictionary<TKey,TValue>.Keys=>this.Keys;
    IEnumerable<TValue> IReadOnlyDictionary<TKey,TValue>.Values=>this.Values;
    public TryAddResult TryAdd(TKey key,TValue value){
        if(this.Writable.Add(this.usage,key,StoredValue<TValue>.Normalize(value))){
            return TryAddResult.Success;
        }else{
            return TryAddResult.KeyAlreadyExists;
        }
    }
    /// <summary>同じ型の表から読んだ行を、値に直さずに足す。</summary>
    public TryAddResult TryAddStoredRow(StoredRow<TKey,KeyValuePair<TKey,TValue>> row){
        if(this.Writable.Add(this.usage,row)){
            return TryAddResult.Success;
        }else{
            return TryAddResult.KeyAlreadyExists;
        }
    }
    public void Add(TKey key,TValue value){
        if(!this.Writable.Add(this.usage,key,StoredValue<TValue>.Normalize(value))){
            throw new ArgumentException("An item with the same key has already been added.",nameof(key));
        }else{
        }
    }
    public void Add(KeyValuePair<TKey,TValue> item)=>this.Add(item.Key,item.Value);
    public bool ContainsKey(TKey key)=>this.Table.Contains(this.usage,key);
    public bool Contains(TKey key)=>this.Table.Contains(this.usage,key);
    public bool Contains(KeyValuePair<TKey,TValue> item)=>this.Table.TryGet(this.usage,item.Key,out var value)&&EqualityComparer<TValue>.Default.Equals(value,item.Value);
    public bool TryGetValue(TKey key,[MaybeNullWhen(false)]out TValue value)=>this.Table.TryGet(this.usage,key,out value);
    /// <summary>書き出した形のキーで引く。キーを値に戻さない。</summary>
    public bool ContainsKeyBytes(KeyBytes<TKey> key)=>this.Table.Contains(this.usage,key);
    /// <summary>書き出した形のキーで引く。キーを値に戻さない。</summary>
    public bool TryGetValueByKeyBytes(KeyBytes<TKey> key,[MaybeNullWhen(false)]out TValue value)=>this.Table.TryGet(this.usage,key,out value);
    /// <summary><see cref="TryReadStoredRow(TKey,StoredRow{TKey,KeyValuePair{TKey,TValue}})"/> で使い回す入れ物を作る。</summary>
    public static StoredRow<TKey,KeyValuePair<TKey,TValue>> CreateStoredRow()=>new StoredRow<TKey,TValue,KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>>();
    /// <summary>キーの行を、値に直さずに <paramref name="row"/> へ写す。なければ <paramref name="row"/> を空にして false。</summary>
    public bool TryReadStoredRow(TKey key,StoredRow<TKey,KeyValuePair<TKey,TValue>> row)=>this.Table.TryRead(this.usage,key,row);
    /// <summary>書き出した形のキーで引き、行を値に直さずに <paramref name="row"/> へ写す。</summary>
    public bool TryReadStoredRowByKeyBytes(KeyBytes<TKey> key,StoredRow<TKey,KeyValuePair<TKey,TValue>> row)=>this.Table.TryRead(this.usage,key,row);
    /// <summary>
    /// 全部の行を、値に直さずに1件ずつ返す。写すだけ、渡すだけのときに使う。
    /// 返すのはいつも同じ入れ物で、次へ進むと中身が入れ替わる。集めて残すことはできない。
    /// </summary>
    public IEnumerable<StoredRow<TKey,KeyValuePair<TKey,TValue>>> ReadStoredRows()=>new StoredRows<TKey,KeyValuePair<TKey,TValue>>(()=>this.Table.GetStoredEnumerator(this.usage));
    /// <summary>
    /// 複数のキーをまとめて引く。表の件数、キーの数、ファイルへ溢れた割合を見て、速い処理を選ぶ。どの処理でも結果は同じ。
    /// <paramref name="method"/> を渡すと、その処理に固定する。選んだ処理と統計は <see cref="LastLookup"/> で確かめられる。
    /// </summary>
    /// <returns>見つかったキーの数。</returns>
    public int TryGetValues(ReadOnlySpan<TKey> keys,Span<TValue> values,Span<bool> found,LookupMethod? method=null){
        if(values.Length<keys.Length){
            throw new ArgumentException("The result is shorter than the keys.",nameof(values));
        }else{
        }
        return this.Table.Find(this.usage,keys,values,found,method);
    }
    /// <summary>直前にまとめて引いたときの、区切りごとの処理と統計。</summary>
    public IReadOnlyList<LookupStep> LastLookup=>this.Table.LastLookup(this.usage);
    /// <summary>
    /// 更新する列の組を作る。<c>Dictionary&lt;int,Customer&gt;.Columns(static c=>c.Balance)</c> のように、一度作って使い回す。
    /// 列ごとに書けない型の列は指定できず、<see cref="NotSupportedException"/> になる。
    /// </summary>
    public static ColumnSet<TValue> Columns(params Expression<Func<TValue,object?>>[] columns)=>ColumnSet<TValue>.Create(PairRow<TKey,TValue>.Layout,PairRow<TKey,TValue>.Size,false,columns);
    /// <summary>キーの値の、選んだ列だけを <paramref name="value"/> の値に変える。ほかの列は変えず、読みもしない。</summary>
    /// <returns>キーがなければ false。</returns>
    public bool Update(TKey key,TValue value,ColumnSet<TValue> columns)=>this.Writable.Update(this.usage,key,StoredValue<TValue>.Normalize(value),columns);
    public bool Remove(TKey key)=>this.Writable.Remove(this.usage,key);
    public bool Remove(TKey key,[MaybeNullWhen(false)]out TValue value)=>this.Writable.Remove(this.usage,key,out value);
    public bool Remove(KeyValuePair<TKey,TValue> item)=>this.Contains(item)&&this.Writable.Remove(this.usage,item.Key);
    public void Clear()=>this.Writable.Clear(this.usage);
    public void CopyTo(KeyValuePair<TKey,TValue>[] array,int arrayIndex)=>CopyHelper.Copy(this,this.GetLongCount(),array,arrayIndex);
    public IEnumerator<KeyValuePair<TKey,TValue>> GetEnumerator()=>this.Table.GetEnumerator(this.usage);
    /// <summary>全件を1件ずつ <typeparamref name="TStrategy"/> に渡す。false が返ったら打ち切る。列挙より速い。</summary>
    public void Iterate<TStrategy>(ref TStrategy strategy) where TStrategy:struct,global::Seamless.Collections.Iteration.IStrategy<TStrategy,KeyValuePair<TKey,TValue>>{
        this.Table.Iterate(this.usage,ref strategy);
    }
    IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();
    public void Dispose(){
        if(this.IsDisposed){
            return;
        }else{
            if(this.group){
                throw new InvalidOperationException("The table was opened with others. Dispose the object that opened them.");
            }else{
            }
            this.table.CheckOwner(this.usage);
            this.IsDisposed=true;
            this.table.End(this.usage);
            GC.SuppressFinalize(this);
        }
    }
    /// <summary>キーだけ、または値だけの読み取り専用の眺め。</summary>
    private sealed class View<T>(Dictionary<TKey,TValue,TLock> dictionary,Func<KeyValuePair<TKey,TValue>,T> select):ICollection<T>{
        public int Count=>dictionary.Count;
        public bool IsReadOnly=>true;
        public void Add(T item)=>throw new NotSupportedException();
        public void Clear()=>throw new NotSupportedException();
        public bool Remove(T item)=>throw new NotSupportedException();
        public bool Contains(T item){
            foreach(var each in this){
                if(EqualityComparer<T>.Default.Equals(each,item)){
                    return true;
                }else{
                }
            }
            return false;
        }
        public void CopyTo(T[] array,int arrayIndex)=>CopyHelper.Copy(this,dictionary.GetLongCount(),array,arrayIndex);
        public IEnumerator<T> GetEnumerator(){
            foreach(var pair in dictionary){
                yield return select(pair);
            }
        }
        IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();
    }
}
