using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// 表の中の形のままの1行。値に直さずに、キーで別の表を引いたり、同じ型の表へ写したりするために使う。
/// 1つを使い回す入れ物で、読むたびに中身が入れ替わる。中身は表から写したものなので、表を変えても壊れない。
/// 同時に使えるのは1スレッドだけ。
/// </summary>
public abstract class StoredRow<TKey,TItem>{
    private protected StoredRow(){
    }
    /// <summary>行が入っているか。見つからなかったときは空になる。</summary>
    public abstract bool HasRow{get;}
    /// <summary>行のキー。次に読むまで使える。</summary>
    public abstract KeyBytes<TKey> Key{get;}
    /// <summary>行の全体。並びは表の中の形で、行の型ごとに決まる。次に読むまで使える。</summary>
    public abstract ReadOnlySpan<byte> Bytes{get;}
    /// <summary>行を値に直す。呼ぶたびに作る。</summary>
    public abstract TItem ToItem();
}
/// <summary>同じ <typeparamref name="TStrategy"/> の表なら、錠の種類が違っても受け渡しできる。</summary>
internal sealed unsafe class StoredRow<TKey,TRow,TItem,TStrategy>:StoredRow<TKey,TItem> where TStrategy:struct,IRowStrategy<TKey,TRow,TItem>{
    private byte[] buffer=[];
    private int length;
    private int keyLength;
    /// <summary>固定長の行のキー。行の中で続いているとは限らないので、別に取り出す。</summary>
    private TKey key=default!;
    /// <summary>変換して書き出した、固定長の行のキー。</summary>
    private byte[] keyBytes=[];
    public override bool HasRow=>this.length!=0;
    public override ReadOnlySpan<byte> Bytes{
        get{
            this.Check();
            return new(this.buffer,0,this.length);
        }
    }
    public override KeyBytes<TKey> Key{
        get{
            this.Check();
            if(TStrategy.Size!=0){
                this.key=TStrategy.ReadKey(ref this.buffer[0]);
                if(SavedForm<TKey>.IsMemory){
                    return new(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<TKey,byte>(ref this.key),Unsafe.SizeOf<TKey>()));
                }else{
                    if(this.keyBytes.Length==0){
                        this.keyBytes=new byte[SavedForm<TKey>.Length];
                    }else{
                    }
                    SavedForm<TKey>.Write(ref this.keyBytes[0],ref this.key);
                    return new(this.keyBytes);
                }
            }else{
                return new(new(this.buffer,0,this.keyLength));
            }
        }
    }
    /// <summary>長さの変わる行の、キーのほかの部分。</summary>
    internal ReadOnlySpan<byte> Rest=>new(this.buffer,this.keyLength,this.length-this.keyLength);
    /// <summary>固定長の行の値。</summary>
    internal TRow Row=>TStrategy.Read(ref this.buffer[0]);
    public override TItem ToItem(){
        this.Check();
        if(TStrategy.Size!=0){
            var item=default(TItem)!;
            TStrategy.ReadItem(ref this.buffer[0],ref item);
            return item;
        }else{
            return TStrategy.DecodeItem(new(this.buffer,0,this.keyLength),this.Rest);
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal void Load(byte* from,int keyLength,int length){
        if(this.buffer.Length<length){
            this.buffer=GC.AllocateUninitializedArray<byte>(Math.Max(length,checked(this.buffer.Length*2)));
        }else{
        }
        new ReadOnlySpan<byte>(from,length).CopyTo(this.buffer);
        this.keyLength=keyLength;
        this.length=length;
    }
    internal void Clear()=>this.length=0;
    private void Check(){
        if(this.length==0){
            Refuse();
        }else{
        }
        static void Refuse()=>throw new InvalidOperationException("No row has been read.");
    }
}
/// <summary>値に直さない列挙を、<c>foreach</c> で始められるようにする。</summary>
internal sealed class StoredRows<TKey,TItem>(Func<IEnumerator<StoredRow<TKey,TItem>>> start):IEnumerable<StoredRow<TKey,TItem>>{
    public IEnumerator<StoredRow<TKey,TItem>> GetEnumerator()=>start();
    IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();
}
