using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using Operations=Seamless.Collections.SetOperations;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// キーを含む行の集合。行はキーで見分け、キーは1行に1回だけ置く。
/// 列挙は始めた時点の内容を返し、列挙の途中で集合を変えてもよい。同時に使えるのは1スレッドだけ。
/// </summary>
public class Set<TKey,TRecord>:Set<TKey,TRecord,SingleUser> where TRecord:IRecord<TKey>{
    internal Set(RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,SingleUser> table,IDisposable? owned=null):base(table,table.Begin(true),owned){
    }
}
/// <summary>
/// キーを含む行の集合の、1つの使用区間。破棄すると使い終わる。始めたスレッドだけが使い、そのスレッドで破棄する。
/// 読むために始めたものは、変えようとすると例外になる。列挙は、使い終わると続けられない。
/// </summary>
public class Set<TKey,TRecord,TLock>:Seamless.Collections.ISet<TKey,TRecord>,ICollection<TRecord>,IDisposable,ITableHandle where TRecord:IRecord<TKey> where TLock:struct,ILockStrategy{
    private readonly RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,TLock> table;
    private readonly RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,TLock>.Usage usage;
    private readonly bool group;
    private readonly IDisposable? owned;
    internal Set(RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,TLock> table,RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,TLock>.Usage usage,IDisposable? owned=null,bool group=false){
        this.table=table;
        this.usage=usage;
        this.group=group;
        this.owned=owned;
    }
    private RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,TLock> Table{
        get{
            ObjectDisposedException.ThrowIf(this.IsDisposed,this);
            return this.table;
        }
    }
    private RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,TLock> Writable{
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
    public long GetLongCount()=>this.Table.GetCount(this.usage);
    /// <summary>行を足す。同じ行があれば false。同じキーで中身の違う行があれば例外。</summary>
    public bool Add(TRecord item){
        // キーは、そろえた行から作る。元の行から計算すると、保存した行のキーと違うことがある
        item=StoredValue<TRecord>.Normalize(item);
        if(this.Writable.Add(this.usage,item.Key,item)){
            return true;
        }else if(this.Holds(item)){
            return false;
        }else{
            throw new global::Seamless.Database.PrimaryKeyViolationException(item.Key!,$"An item with key '{item.Key}' has different values.");
        }
    }
    /// <summary>同じ型の表から読んだ行を、値に直さずに足す。結果と例外は、値で足したときと同じ。</summary>
    public bool AddStoredRow(StoredRow<TKey,TRecord> row)=>this.Writable.Add(this.usage,row)||this.Add(row.ToItem());
    void ICollection<TRecord>.Add(TRecord item)=>this.Add(item);
    public bool Contains(TRecord item)=>this.Holds(StoredValue<TRecord>.Normalize(item));
    /// <summary>そろえた行と、同じ行があるか。</summary>
    private bool Holds(TRecord item)=>this.TryGetValue(item.Key,out var existing)&&EqualityComparer<TRecord>.Default.Equals(existing,item);
    public bool ContainsKey(TKey key)=>this.Table.Contains(this.usage,key);
    public bool TryGetValue(TKey key,[MaybeNullWhen(false)]out TRecord value)=>this.Table.TryGet(this.usage,key,out value);
    /// <summary>書き出した形のキーで引く。キーを値に戻さない。</summary>
    public bool ContainsKeyBytes(KeyBytes<TKey> key)=>this.Table.Contains(this.usage,key);
    /// <summary>書き出した形のキーで引く。キーを値に戻さない。</summary>
    public bool TryGetValueByKeyBytes(KeyBytes<TKey> key,[MaybeNullWhen(false)]out TRecord value)=>this.Table.TryGet(this.usage,key,out value);
    /// <summary><see cref="TryReadStoredRow(TKey,StoredRow{TKey,TRecord})"/> で使い回す入れ物を作る。</summary>
    public static StoredRow<TKey,TRecord> CreateStoredRow()=>new StoredRow<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>>();
    /// <summary>キーの行を、値に直さずに <paramref name="row"/> へ写す。なければ <paramref name="row"/> を空にして false。</summary>
    public bool TryReadStoredRow(TKey key,StoredRow<TKey,TRecord> row)=>this.Table.TryRead(this.usage,key,row);
    /// <summary>書き出した形のキーで引き、行を値に直さずに <paramref name="row"/> へ写す。</summary>
    public bool TryReadStoredRowByKeyBytes(KeyBytes<TKey> key,StoredRow<TKey,TRecord> row)=>this.Table.TryRead(this.usage,key,row);
    /// <summary>
    /// 全部の行を、値に直さずに1件ずつ返す。写すだけ、渡すだけのときに使う。
    /// 返すのはいつも同じ入れ物で、次へ進むと中身が入れ替わる。集めて残すことはできない。
    /// </summary>
    public IEnumerable<StoredRow<TKey,TRecord>> ReadStoredRows()=>new StoredRows<TKey,TRecord>(()=>this.Table.GetStoredEnumerator(this.usage));
    /// <summary>
    /// 複数のキーをまとめて引く。表の件数、キーの数、ファイルへ溢れた割合を見て、速い処理を選ぶ。どの処理でも結果は同じ。
    /// <paramref name="method"/> を渡すと、その処理に固定する。選んだ処理と統計は <see cref="LastLookup"/> で確かめられる。
    /// </summary>
    /// <returns>見つかったキーの数。</returns>
    public int TryGetValues(ReadOnlySpan<TKey> keys,Span<TRecord> values,Span<bool> found,LookupMethod? method=null){
        if(values.Length<keys.Length){
            throw new ArgumentException("The result is shorter than the keys.",nameof(values));
        }else{
        }
        return this.Table.Find(this.usage,keys,values,found,method);
    }
    /// <summary>直前にまとめて引いたときの、区切りごとの処理と統計。</summary>
    public IReadOnlyList<LookupStep> LastLookup=>this.Table.LastLookup(this.usage);
    /// <summary>
    /// 更新する列の組を作る。<c>Set&lt;int,Customer&gt;.Columns(static c=>c.Balance)</c> のように、一度作って使い回す。
    /// キーが行の列そのもの（か、列を並べただけの構造体）でない行と、列ごとに書けない型の行では、<see cref="NotSupportedException"/> になる。行の全体を更新する。
    /// </summary>
    public static ColumnSet<TRecord> Columns(params Expression<Func<TRecord,object?>>[] columns)=>ColumnSet<TRecord>.Create(RecordKey<TKey,TRecord>.Layout,RecordRow<TKey,TRecord>.Size,RecordKey<TKey,TRecord>.IsComputed,columns);
    /// <summary>同じキーの行の、選んだ列だけを <paramref name="item"/> の値に変える。ほかの列は変えず、読みもしない。</summary>
    /// <returns>キーの行がなければ false。</returns>
    public bool Update(TRecord item,ColumnSet<TRecord> columns){
        item=StoredValue<TRecord>.Normalize(item);
        return this.Writable.Update(this.usage,item.Key,item,columns);
    }
    public bool Remove(TRecord item){
        item=StoredValue<TRecord>.Normalize(item);
        return this.Holds(item)&&this.Writable.Remove(this.usage,item.Key);
    }
    public bool Remove(TKey key)=>this.Writable.Remove(this.usage,key);
    public bool Remove(TKey key,[MaybeNullWhen(false)]out TRecord value)=>this.Writable.Remove(this.usage,key,out value);
    public bool RemoveKey(TKey key)=>this.Writable.Remove(this.usage,key);
    public bool RemoveKey(TKey key,[MaybeNullWhen(false)]out TRecord value)=>this.Writable.Remove(this.usage,key,out value);
    public void Clear()=>this.Writable.Clear(this.usage);
    public void CopyTo(TRecord[] array,int arrayIndex)=>CopyHelper.Copy(this,this.GetLongCount(),array,arrayIndex);
    public IEnumerator<TRecord> GetEnumerator()=>this.Table.GetEnumerator(this.usage);
    IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();
    /// <summary>全件を1件ずつ <typeparamref name="TStrategy"/> に渡す。false が返ったら打ち切る。列挙より速い。</summary>
    public void Iterate<TStrategy>(ref TStrategy strategy) where TStrategy:struct,global::Seamless.Collections.Iteration.IStrategy<TStrategy,TRecord>{
        this.Table.Iterate(this.usage,ref strategy);
    }
    public void ExceptWith(Seamless.Collections.ISet<TKey,TRecord> other)=>Operations.ExceptWith(this,other);
    public void IntersectWith(Seamless.Collections.ISet<TKey,TRecord> other){
        ArgumentNullException.ThrowIfNull(other);
        foreach(var item in this){
            if(!other.Contains(item)){
                this.Remove(item.Key);
            }else{
            }
        }
    }
    public void SymmetricExceptWith(Seamless.Collections.ISet<TKey,TRecord> other){
        ArgumentNullException.ThrowIfNull(other);
        foreach(var item in other){
            if(!this.Remove(item)){
                this.Add(item);
            }else{
            }
        }
    }
    public void UnionWith(Seamless.Collections.ISet<TKey,TRecord> other)=>Operations.UnionWith(this,other);
    public bool IsSubsetOf(Seamless.Collections.ISet<TKey,TRecord> other)=>Operations.IsSubsetOf(this,other);
    public bool IsSupersetOf(Seamless.Collections.ISet<TKey,TRecord> other)=>Operations.IsSupersetOf(this,other);
    public bool IsProperSubsetOf(Seamless.Collections.ISet<TKey,TRecord> other)=>Operations.IsProperSubsetOf(this,other);
    public bool IsProperSupersetOf(Seamless.Collections.ISet<TKey,TRecord> other)=>Operations.IsProperSupersetOf(this,other);
    public bool Overlaps(Seamless.Collections.ISet<TKey,TRecord> other)=>Operations.Overlaps(this,other);
    public bool SetEquals(Seamless.Collections.ISet<TKey,TRecord> other)=>Operations.SetEquals(this,other);
    public Set<TKey,TRecord> Except(Seamless.Collections.ISet<TKey,TRecord> other){
        ArgumentNullException.ThrowIfNull(other);
        var result=StoreExtensions.CreateOwnedSet<TKey,TRecord>();
        try{
            foreach(var item in this){
                if(!other.ContainsKey(item.Key)){
                    result.Add(item);
                }else{
                }
            }
            return result;
        }catch{
            result.Dispose();
            throw;
        }
    }
    /// <summary>キーだけの集合と比べた結果を、キーの集合で返す。</summary>
    public HashSet<TKey> Except(Seamless.Collections.ISet<TKey> other){
        ArgumentNullException.ThrowIfNull(other);
        var result=StoreExtensions.CreateOwnedHashSet<TKey>();
        try{
            foreach(var item in this){
                if(!other.Contains(item.Key)){
                    result.Add(item.Key);
                }else{
                }
            }
            return result;
        }catch{
            result.Dispose();
            throw;
        }
    }
    public Set<TKey,TRecord> Intersect(Seamless.Collections.ISet<TKey,TRecord> other){
        ArgumentNullException.ThrowIfNull(other);
        var result=StoreExtensions.CreateOwnedSet<TKey,TRecord>();
        try{
            foreach(var item in this){
                if(other.ContainsKey(item.Key)){
                    result.Add(item);
                }else{
                }
            }
            return result;
        }catch{
            result.Dispose();
            throw;
        }
    }
    /// <summary>キーだけの集合と比べた結果を、キーの集合で返す。</summary>
    public HashSet<TKey> Intersect(Seamless.Collections.ISet<TKey> other){
        ArgumentNullException.ThrowIfNull(other);
        var result=StoreExtensions.CreateOwnedHashSet<TKey>();
        try{
            foreach(var item in this){
                if(other.Contains(item.Key)){
                    result.Add(item.Key);
                }else{
                }
            }
            return result;
        }catch{
            result.Dispose();
            throw;
        }
    }
    public Set<TKey,TRecord> SymmetricExcept(Seamless.Collections.ISet<TKey,TRecord> other){
        ArgumentNullException.ThrowIfNull(other);
        var result=StoreExtensions.CreateOwnedSet<TKey,TRecord>();
        try{
            foreach(var item in this){
                if(!other.ContainsKey(item.Key)){
                    result.Add(item);
                }else{
                }
            }
            foreach(var item in other){
                if(!this.ContainsKey(item.Key)){
                    result.Add(item);
                }else{
                }
            }
            return result;
        }catch{
            result.Dispose();
            throw;
        }
    }
    /// <summary>キーだけの集合と比べた結果を、キーの集合で返す。</summary>
    public HashSet<TKey> SymmetricExcept(Seamless.Collections.ISet<TKey> other){
        ArgumentNullException.ThrowIfNull(other);
        var result=StoreExtensions.CreateOwnedHashSet<TKey>();
        try{
            foreach(var item in this){
                if(!other.Contains(item.Key)){
                    result.Add(item.Key);
                }else{
                }
            }
            foreach(var key in other){
                if(!this.ContainsKey(key)){
                    result.Add(key);
                }else{
                }
            }
            return result;
        }catch{
            result.Dispose();
            throw;
        }
    }
    public Set<TKey,TRecord> Union(Seamless.Collections.ISet<TKey,TRecord> other){
        ArgumentNullException.ThrowIfNull(other);
        var result=StoreExtensions.CreateOwnedSet<TKey,TRecord>();
        try{
            foreach(var item in this){
                result.Add(item);
            }
            foreach(var item in other){
                result.Add(item);
            }
            return result;
        }catch{
            result.Dispose();
            throw;
        }
    }
    /// <summary>キーだけの集合と比べた結果を、キーの集合で返す。</summary>
    public HashSet<TKey> Union(Seamless.Collections.ISet<TKey> other){
        ArgumentNullException.ThrowIfNull(other);
        var result=StoreExtensions.CreateOwnedHashSet<TKey>();
        try{
            foreach(var item in this){
                result.Add(item.Key);
            }
            foreach(var key in other){
                result.Add(key);
            }
            return result;
        }catch{
            result.Dispose();
            throw;
        }
    }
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
            this.owned?.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}
