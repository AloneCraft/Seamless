using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using MemoryPack;
using Seamless.Collections.Partitioned;
namespace Seamless.Collections;
/// <summary>
/// 1つのフィールドに入れて、行と一緒に保存する集合。変更できない値で、同じ中身なら、足した順番が違っても必ず同じバイトになる。
/// キーは <typeparamref name="T"/> の <see cref="IRecord{TKey}.Key"/>。中身はバイトの列のまま持ち、探すときも変えるときも、ほかの行を値に戻さない。
/// 並び順は、書き出したキーのバイト順で、数の順ではない。整数は下の桁のバイトから比べるので、1、2、256 を入れると 256、1、2 の順に出る。小数や日時も大きさの順にはならない。文字列は UTF-8 のバイト順。
/// キーと列に使えるのは、参照を含まない型、文字列、1次元の配列、sealed なクラスと、それらを持つ構造体。ほかの型とキーを計算で作る型は、最初に使ったときに <see cref="NotSupportedException"/> になる。
/// 等しいのにバイトが違う値は、1つの形にそろえて持つ。-0.0 は 0.0、1.00m は 1m、日時の種類は UTC、時差は0になり、読み出すとそろえた後の値が返る。渡された配列やオブジェクトは書き換えない。
/// 足すたびに全体を写すので、まとめて足すときは <c>[..set,x,y]</c> と書く。
/// </summary>
[MemoryPackable][CollectionBuilder(typeof(FieldSet),nameof(FieldSet.Create))]
public readonly partial struct FieldSet<TKey,T>:ISet<TKey,T>,IEquatable<FieldSet<TKey,T>> where T:IRecord<TKey>{
    /// <summary>形の番号、件数、行の順に書き出したもの。0件なら null。</summary>
    [MemoryPackInclude]private readonly byte[]? bytes;
    /// <summary>読み戻したバイトは、形の番号と、件数と長さが合うかだけを調べる。並び順までは調べない。</summary>
    [MemoryPackConstructor]internal FieldSet(byte[]? bytes){
        if(bytes is not null){
            FieldRows<TKey,T>.Operations.Check(bytes);
        }else{
        }
        this.bytes=bytes;
    }
    [MemoryPackIgnore]public int Count{
        get{
            if(this.bytes is null){
                return 0;
            }else{
                return BinaryPrimitives.ReadInt32LittleEndian(this.bytes.AsSpan(FieldFormat.Bytes));
            }
        }
    }
    /// <summary>同じキーの行があり、中身も全部同じか。中身は、そろえて書き出したバイトで比べる。型に独自の Equals があっても使わない。</summary>
    public bool Contains(T item)=>FieldRows<TKey,T>.Operations.Contains(this.bytes,item);
    public bool ContainsKey(TKey key)=>FieldRows<TKey,T>.Operations.ContainsKey(this.bytes,key);
    public bool TryGetValue(TKey key,[MaybeNullWhen(false)]out T value)=>FieldRows<TKey,T>.Operations.TryGetValue(this.bytes,key,out value);
    /// <summary>行を足した集合を返す。同じ行があれば、元の集合を返す。同じキーで中身が違えば <see cref="Seamless.Database.PrimaryKeyViolationException"/>。</summary>
    public FieldSet<TKey,T> Add(T item)=>new(FieldRows<TKey,T>.Operations.Add(this.bytes,item));
    /// <summary>同じキーの行を置き換えた集合を返す。キーがなければ <see cref="KeyNotFoundException"/>。</summary>
    public FieldSet<TKey,T> Replace(T item)=>new(FieldRows<TKey,T>.Operations.Replace(this.bytes,item));
    /// <summary>キーの行を除いた集合を返す。キーがなければ、元の集合を返す。</summary>
    public FieldSet<TKey,T> Remove(TKey key)=>new(FieldRows<TKey,T>.Operations.Remove(this.bytes,key));
    /// <summary>行の全体で比べる。</summary>
    public bool Equals(FieldSet<TKey,T> other)=>this.bytes.AsSpan().SequenceEqual(other.bytes);
    public override bool Equals([NotNullWhen(true)]object? obj)=>obj is FieldSet<TKey,T> other&&this.Equals(other);
    public override int GetHashCode()=>(int)RowBytes.Hash(this.bytes);
    public static bool operator==(FieldSet<TKey,T> left,FieldSet<TKey,T> right)=>left.Equals(right);
    public static bool operator!=(FieldSet<TKey,T> left,FieldSet<TKey,T> right)=>!left.Equals(right);
    /// <summary>保存した順に列挙する。キーのバイト順で、数の順ではない。順番どおりに出したいときは並べ替える。</summary>
    public Enumerator GetEnumerator()=>new(this);
    IEnumerator<T> IEnumerable<T>.GetEnumerator(){
        foreach(var item in this){
            yield return item;
        }
    }
    IEnumerator IEnumerable.GetEnumerator()=>((IEnumerable<T>)this).GetEnumerator();
    /// <summary>メモリを確保しない列挙。</summary>
    public struct Enumerator{
        private readonly FieldSet<TKey,T> set;
        private readonly int count;
        private int next;
        internal Enumerator(FieldSet<TKey,T> set){
            this.set=set;
            this.count=set.Count;
            this.Current=default!;
        }
        public T Current{readonly get;private set;}
        public bool MoveNext(){
            if(this.next<this.count){
                this.Current=FieldRows<TKey,T>.Operations.Read(this.set.bytes,this.next);
                this.next++;
                return true;
            }else{
                return false;
            }
        }
    }
}
/// <summary>
/// 1つのフィールドに入れて、行と一緒に保存する、値の集合。値の全体がキーになる。
/// 並び順、使える型、値のそろえ方は <see cref="FieldSet{TKey,T}"/> と同じで、数の順には並ばない。参照型の null は入れられない。
/// </summary>
[MemoryPackable][CollectionBuilder(typeof(FieldSet),nameof(FieldSet.Create))]
public readonly partial struct FieldSet<T>:ISet<T>,IEquatable<FieldSet<T>>{
    /// <summary>本体の <see cref="FieldSet{TKey,T}"/> と同じもの。</summary>
    [MemoryPackInclude]private readonly byte[]? bytes;
    [MemoryPackConstructor]internal FieldSet(byte[]? bytes){
        this.bytes=bytes;
        // 本体が、形の番号と、件数と長さを調べる
        _=new FieldSet<T,ValueRow<T>>(bytes);
    }
    /// <summary>どちらもバイトの列を1つだけ持つので、調べ直さずに本体として使える。</summary>
    private FieldSet<T,ValueRow<T>> Rows=>Unsafe.BitCast<FieldSet<T>,FieldSet<T,ValueRow<T>>>(this);
    internal static FieldSet<T> From(FieldSet<T,ValueRow<T>> rows)=>Unsafe.BitCast<FieldSet<T,ValueRow<T>>,FieldSet<T>>(rows);
    [MemoryPackIgnore]public int Count=>this.Rows.Count;
    public bool Contains(T item)=>this.Rows.ContainsKey(item);
    /// <summary>値を足した集合を返す。同じ値があれば、元の集合を返す。</summary>
    public FieldSet<T> Add(T item)=>From(this.Rows.Add(new(item)));
    /// <summary>値を除いた集合を返す。値がなければ、元の集合を返す。</summary>
    public FieldSet<T> Remove(T item)=>From(this.Rows.Remove(item));
    public bool Equals(FieldSet<T> other)=>this.Rows.Equals(other.Rows);
    public override bool Equals([NotNullWhen(true)]object? obj)=>obj is FieldSet<T> other&&this.Equals(other);
    public override int GetHashCode()=>this.Rows.GetHashCode();
    public static bool operator==(FieldSet<T> left,FieldSet<T> right)=>left.Equals(right);
    public static bool operator!=(FieldSet<T> left,FieldSet<T> right)=>!left.Equals(right);
    /// <summary>保存した順に列挙する。値のバイト順で、数の順ではない。順番どおりに出したいときは並べ替える。</summary>
    public Enumerator GetEnumerator()=>new(this.Rows.GetEnumerator());
    IEnumerator<T> IEnumerable<T>.GetEnumerator(){
        foreach(var item in this){
            yield return item;
        }
    }
    IEnumerator IEnumerable.GetEnumerator()=>((IEnumerable<T>)this).GetEnumerator();
    /// <summary>メモリを確保しない列挙。</summary>
    public struct Enumerator{
        private FieldSet<T,ValueRow<T>>.Enumerator rows;
        internal Enumerator(FieldSet<T,ValueRow<T>>.Enumerator rows)=>this.rows=rows;
        public readonly T Current=>this.rows.Current.Key;
        public bool MoveNext()=>this.rows.MoveNext();
    }
}
/// <summary><see cref="FieldSet{TKey,T}"/> と <see cref="FieldSet{T}"/> を作る入口。コレクション式 <c>[a,b,c]</c> が呼ぶ。</summary>
public static class FieldSet{
    /// <summary>行から作る。同じ行の重複は1つにする。同じキーで中身が違えば <see cref="Seamless.Database.PrimaryKeyViolationException"/>。</summary>
    public static FieldSet<TKey,T> Create<TKey,T>(ReadOnlySpan<T> items) where T:IRecord<TKey> =>new(FieldRows<TKey,T>.Operations.Create(items));
    /// <summary>値から作る。同じ値の重複は1つにする。</summary>
    public static FieldSet<T> Create<T>(ReadOnlySpan<T> items){
        var rows=new ValueRow<T>[items.Length];
        for(var i=0;i<items.Length;i++){
            rows[i]=new(items[i]);
        }
        return FieldSet<T>.From(Create<T,ValueRow<T>>(rows));
    }
}
