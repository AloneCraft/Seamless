using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using Operations=Seamless.Collections.Tsavorite.TsavoriteSetOperations;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// キーを含む行の集合。行はキーで見分け、キーは1行に1回だけ置く。
/// 列挙は始めた時点の内容を返し、列挙の途中で集合を変えてもよい。同時に使えるのは1スレッドだけ。
/// </summary>
public class Set<TKey,TRecord>:Seamless.Collections.ISet<TKey,TRecord>,ICollection<TRecord>,IDisposable where TRecord:IRecord<TKey>{
    private readonly RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>> table;
    private readonly IDisposable? owned;
    internal Set(RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>> table,IDisposable? owned=null){
        table.Acquire();
        this.table=table;
        this.owned=owned;
    }
    private RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>> Table{
        get{
            ObjectDisposedException.ThrowIf(this.IsDisposed,this);
            return this.table;
        }
    }
    public bool IsDisposed{get;private set;}
    public bool IsReadOnly=>false;
    public int Count=>checked((int)this.Table.Count);
    public long GetLongCount()=>this.Table.Count;
    /// <summary>行を足す。同じ行があれば false。同じキーで中身の違う行があれば例外。</summary>
    public bool Add(TRecord item){
        if(this.Table.Add(item.Key,item)){
            return true;
        }else if(this.Contains(item)){
            return false;
        }else{
            throw new global::Seamless.Database.PrimaryKeyViolationException(item.Key!,$"An item with key '{item.Key}' has different values.");
        }
    }
    void ICollection<TRecord>.Add(TRecord item)=>this.Add(item);
    public bool Contains(TRecord item)=>this.TryGetValue(item.Key,out var existing)&&EqualityComparer<TRecord>.Default.Equals(existing,item);
    public bool ContainsKey(TKey key)=>this.Table.Contains(key);
    public bool TryGetValue(TKey key,[MaybeNullWhen(false)]out TRecord value)=>this.Table.TryGet(key,out value);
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
        return this.Table.Find(keys,values,found,method);
    }
    /// <summary>直前にまとめて引いたときの、区切りごとの処理と統計。</summary>
    public IReadOnlyList<LookupStep> LastLookup=>this.Table.LastLookup;
    /// <summary>
    /// 更新する列の組を作る。<c>Set&lt;int,Customer&gt;.Columns(static c=>c.Balance)</c> のように、一度作って使い回す。
    /// キーを計算で作る列と、列ごとに書けない型の列は指定できず、<see cref="NotSupportedException"/> になる。
    /// </summary>
    public static ColumnSet<TRecord> Columns(params Expression<Func<TRecord,object?>>[] columns)=>ColumnSet<TRecord>.Create(RecordKey<TKey,TRecord>.Layout,RecordRow<TKey,TRecord>.Size,RecordKey<TKey,TRecord>.BreaksKey,columns);
    /// <summary>同じキーの行の、選んだ列だけを <paramref name="item"/> の値に変える。ほかの列は変えず、読みもしない。</summary>
    /// <returns>キーの行がなければ false。</returns>
    public bool Update(TRecord item,ColumnSet<TRecord> columns)=>this.Table.Update(item.Key,item,columns);
    public bool Remove(TRecord item)=>this.Contains(item)&&this.Table.Remove(item.Key);
    public bool Remove(TKey key)=>this.Table.Remove(key);
    public bool Remove(TKey key,[MaybeNullWhen(false)]out TRecord value)=>this.Table.Remove(key,out value);
    public bool RemoveKey(TKey key)=>this.Table.Remove(key);
    public bool RemoveKey(TKey key,[MaybeNullWhen(false)]out TRecord value)=>this.Table.Remove(key,out value);
    public void Clear()=>this.Table.Clear();
    public void CopyTo(TRecord[] array,int arrayIndex)=>CopyHelper.Copy(this,this.GetLongCount(),array,arrayIndex);
    public IEnumerator<TRecord> GetEnumerator()=>this.Table.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();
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
            this.IsDisposed=true;
            this.table.Release();
            this.owned?.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}
