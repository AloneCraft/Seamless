using System;
using System.Collections;
using System.Collections.Generic;
using Operations=Seamless.Collections.SetOperations;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// 重複のない集合。等しいかどうかは、書き出したバイトの列が同じかどうかで決める。
/// 列挙は始めた時点の内容を返し、列挙の途中で集合を変えてもよい。同時に使えるのは1スレッドだけ。
/// </summary>
public class HashSet<T>:HashSet<T,SingleUser>{
    internal HashSet(RowTable<T,T,T,WholeKeyRow<T>,SingleUser> table,IDisposable? owned=null):base(table,table.Begin(true),owned){
    }
}
/// <summary>
/// 重複のない集合の、1つの使用区間。破棄すると使い終わる。始めたスレッドだけが使い、そのスレッドで破棄する。
/// 読むために始めたものは、変えようとすると例外になる。列挙は、使い終わると続けられない。
/// </summary>
public class HashSet<T,TLock>:global::System.Collections.Generic.ISet<T>,Seamless.Collections.ISet<T>,IDisposable,ITableHandle where TLock:struct,ILockStrategy{
    private readonly RowTable<T,T,T,WholeKeyRow<T>,TLock> table;
    private readonly RowTable<T,T,T,WholeKeyRow<T>,TLock>.Usage usage;
    private readonly bool group;
    private readonly IDisposable? owned;
    internal HashSet(RowTable<T,T,T,WholeKeyRow<T>,TLock> table,RowTable<T,T,T,WholeKeyRow<T>,TLock>.Usage usage,IDisposable? owned=null,bool group=false){
        this.table=table;
        this.usage=usage;
        this.group=group;
        this.owned=owned;
    }
    private RowTable<T,T,T,WholeKeyRow<T>,TLock> Table{
        get{
            ObjectDisposedException.ThrowIf(this.IsDisposed,this);
            return this.table;
        }
    }
    private RowTable<T,T,T,WholeKeyRow<T>,TLock> Writable{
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
    public bool Add(T item)=>this.Writable.Add(this.usage,item,item);
    void ICollection<T>.Add(T item)=>this.Add(item);
    /// <summary>書き出した形のままの値を足す。</summary>
    public bool AddKeyBytes(KeyBytes<T> item)=>this.Writable.Add(this.usage,item);
    public bool Contains(T item)=>this.Table.Contains(this.usage,item);
    /// <summary>書き出した形のままの値があるかを調べる。</summary>
    public bool ContainsKeyBytes(KeyBytes<T> item)=>this.Table.Contains(this.usage,item);
    /// <summary>
    /// 全部の行を、値に直さずに1件ずつ返す。写すだけ、渡すだけのときに使う。
    /// 返すのはいつも同じ入れ物で、次へ進むと中身が入れ替わる。集めて残すことはできない。
    /// </summary>
    public IEnumerable<StoredRow<T,T>> ReadStoredRows()=>new StoredRows<T,T>(()=>this.Table.GetStoredEnumerator(this.usage));
    /// <summary>
    /// 複数の値があるかどうかをまとめて調べる。表の件数、キーの数、ファイルへ溢れた割合を見て、速い処理を選ぶ。どの処理でも結果は同じ。
    /// <paramref name="method"/> を渡すと、その処理に固定する。選んだ処理と統計は <see cref="LastLookup"/> で確かめられる。
    /// </summary>
    /// <returns>見つかった値の数。</returns>
    public int Contains(ReadOnlySpan<T> items,Span<bool> found,LookupMethod? method=null)=>this.Table.Find(this.usage,items,default,found,method);
    /// <summary>直前にまとめて引いたときの、区切りごとの処理と統計。</summary>
    public IReadOnlyList<LookupStep> LastLookup=>this.Table.LastLookup(this.usage);
    public bool Remove(T item)=>this.Writable.Remove(this.usage,item);
    public void Clear()=>this.Writable.Clear(this.usage);
    public void CopyTo(T[] array,int arrayIndex)=>CopyHelper.Copy(this,this.GetLongCount(),array,arrayIndex);
    public IEnumerator<T> GetEnumerator()=>this.Table.GetEnumerator(this.usage);
    IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();
    /// <summary>全件を1件ずつ <typeparamref name="TStrategy"/> に渡す。false が返ったら打ち切る。列挙より速い。</summary>
    public void Iterate<TStrategy>(ref TStrategy strategy) where TStrategy:struct,global::Seamless.Collections.Iteration.IStrategy<TStrategy,T>{
        this.Table.Iterate(this.usage,ref strategy);
    }
    public void ExceptWith(Seamless.Collections.ISet<T> other)=>this.ExceptWith((IEnumerable<T>)other);
    public void ExceptWith(IEnumerable<T> other){
        ArgumentNullException.ThrowIfNull(other);
        foreach(var item in other){
            this.Remove(item);
        }
    }
    public void IntersectWith(Seamless.Collections.ISet<T> other)=>this.IntersectWith((IEnumerable<T>)other);
    public void IntersectWith(IEnumerable<T> other){
        ArgumentNullException.ThrowIfNull(other);
        var set=other as IReadOnlySet<T>??new global::System.Collections.Generic.HashSet<T>(other);
        foreach(var item in this){
            if(!set.Contains(item)){
                this.Remove(item);
            }else{
            }
        }
    }
    public void SymmetricExceptWith(Seamless.Collections.ISet<T> other)=>this.SymmetricExceptWith((IEnumerable<T>)other);
    public void SymmetricExceptWith(IEnumerable<T> other){
        ArgumentNullException.ThrowIfNull(other);
        var set=other as IReadOnlySet<T>??new global::System.Collections.Generic.HashSet<T>(other);
        foreach(var item in set){
            if(!this.Remove(item)){
                this.Add(item);
            }else{
            }
        }
    }
    public void UnionWith(Seamless.Collections.ISet<T> other)=>this.UnionWith((IEnumerable<T>)other);
    public void UnionWith(IEnumerable<T> other){
        ArgumentNullException.ThrowIfNull(other);
        foreach(var item in other){
            this.Add(item);
        }
    }
    public bool IsSubsetOf(Seamless.Collections.ISet<T> other)=>Operations.IsSubsetOf(this,other);
    public bool IsSubsetOf(IEnumerable<T> other){
        ArgumentNullException.ThrowIfNull(other);
        return SetRelationHelpers.IsSubsetOf(this,other);
    }
    public bool IsSupersetOf(Seamless.Collections.ISet<T> other)=>Operations.IsSupersetOf(this,other);
    public bool IsSupersetOf(IEnumerable<T> other){
        ArgumentNullException.ThrowIfNull(other);
        return SetRelationHelpers.IsSupersetOf(this,other);
    }
    public bool IsProperSubsetOf(Seamless.Collections.ISet<T> other)=>Operations.IsProperSubsetOf(this,other);
    public bool IsProperSubsetOf(IEnumerable<T> other){
        ArgumentNullException.ThrowIfNull(other);
        return SetRelationHelpers.IsProperSubsetOf(this,other);
    }
    public bool IsProperSupersetOf(Seamless.Collections.ISet<T> other)=>Operations.IsProperSupersetOf(this,other);
    public bool IsProperSupersetOf(IEnumerable<T> other){
        ArgumentNullException.ThrowIfNull(other);
        return SetRelationHelpers.IsProperSupersetOf(this,other);
    }
    public bool Overlaps(Seamless.Collections.ISet<T> other)=>Operations.Overlaps(this,other);
    public bool Overlaps(IEnumerable<T> other){
        ArgumentNullException.ThrowIfNull(other);
        return SetRelationHelpers.Overlaps(this,other);
    }
    public bool SetEquals(Seamless.Collections.ISet<T> other)=>Operations.SetEquals(this,other);
    public bool SetEquals(IEnumerable<T> other){
        ArgumentNullException.ThrowIfNull(other);
        return SetRelationHelpers.SetEquals(this,other);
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
/// <summary>行の全体がキーの集合。</summary>
public class Set<TRecord>:HashSet<TRecord>{
    internal Set(RowTable<TRecord,TRecord,TRecord,WholeKeyRow<TRecord>,SingleUser> table):base(table){
    }
}
internal static class CopyHelper{
    internal static void Copy<T>(IEnumerable<T> source,long count,T[] array,int arrayIndex){
        ArgumentNullException.ThrowIfNull(array);
        ArgumentOutOfRangeException.ThrowIfNegative(arrayIndex);
        if(array.Length-arrayIndex<count){
            throw new ArgumentException("The destination array is too small.",nameof(array));
        }else{
        }
        foreach(var item in source){
            array[arrayIndex++]=item;
        }
    }
}
