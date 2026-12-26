using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
namespace Seamless.Collections.Partitioned;
/// <remarks>行を値に直さずに扱う入口。値で扱うか、書き出した形のまま扱うかは型引数で決まり、行ごとには調べない。</remarks>
internal sealed unsafe partial class RowTable<TKey,TRow,TItem,TStrategy,TLock>{
    /// <summary>見つけた行の受け取り方。</summary>
    private interface IRowReader{
        void Read(byte* row);
    }
    private struct NoReader:IRowReader{
        [MethodImpl(MethodImplOptions.AggressiveInlining)]public void Read(byte* row){
        }
    }
    /// <summary>行を値に直して、受け取る場所へ直接書く。</summary>
    private readonly ref struct ValueReader(ref TRow target):IRowReader{
        private readonly ref TRow target=ref target;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]public void Read(byte* row)=>this.target=RowTable<TKey,TRow,TItem,TStrategy,TLock>.Read(row);
    }
    /// <summary>行を、書き出した形のまま写す。</summary>
    private struct StoredReader(StoredRow<TKey,TRow,TItem,TStrategy> target):IRowReader{
        [MethodImpl(MethodImplOptions.AggressiveInlining)]public void Read(byte* row)=>CopyTo(row,target);
    }
    /// <summary>足す行の、キーのほかの部分の作り方。</summary>
    private interface IRowSource{
        static abstract ReadOnlySpan<byte> Encode(scoped ReadOnlySpan<byte> key,ref TRow row,ReadOnlySpan<byte> rest);
    }
    private readonly struct NewRow:IRowSource{
        [MethodImpl(MethodImplOptions.AggressiveInlining)]public static ReadOnlySpan<byte> Encode(scoped ReadOnlySpan<byte> key,ref TRow row,ReadOnlySpan<byte> rest)=>TStrategy.EncodeRow(key,ref row);
    }
    private readonly struct EncodedRow:IRowSource{
        [MethodImpl(MethodImplOptions.AggressiveInlining)]public static ReadOnlySpan<byte> Encode(scoped ReadOnlySpan<byte> key,ref TRow row,ReadOnlySpan<byte> rest)=>rest;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static void CopyTo(byte* row,StoredRow<TKey,TRow,TItem,TStrategy> target){
        if(TStrategy.Size!=0){
            target.Load(row,0,TStrategy.Size);
        }else{
            target.Load(row+Header,KeyLength(row),KeyLength(row)+RestLength(row));
        }
    }
    /// <summary>
    /// 書き出した形のキーを、引ける形にする。長さの決まっている型では、列のすき間を0にするために値へ写す。
    /// 参照を含む型では値を作らず、バイトの列をそのまま使う。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static ReadOnlySpan<byte> BytesOf(KeyBytes<TKey> from,ref TKey key){
        var bytes=from.Bytes;
        KeyBytes<TKey>.Check(bytes);
        if(RuntimeHelpers.IsReferenceOrContainsReferences<TKey>()){
            return bytes;
        }else{
            key=Unsafe.ReadUnaligned<TKey>(in bytes[0]);
            return BytesOf(ref key);
        }
    }
    private static StoredRow<TKey,TRow,TItem,TStrategy> Own(StoredRow<TKey,TItem> row){
        ArgumentNullException.ThrowIfNull(row);
        if(row is StoredRow<TKey,TRow,TItem,TStrategy> own){
            return own;
        }else{
            throw new ArgumentException("The row belongs to another kind of collection.",nameof(row));
        }
    }
    internal bool Contains(Usage u,KeyBytes<TKey> key){
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        var value=default(TKey)!;
        var bytes=BytesOf(key,ref value);
        var reader=default(NoReader);
        return this.TryRead(u,ref value,HashOf(ref value,bytes),bytes,ref reader);
    }
    internal bool TryGet(Usage u,KeyBytes<TKey> key,[MaybeNullWhen(false)]out TRow row){
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        var value=default(TKey)!;
        var bytes=BytesOf(key,ref value);
        row=default!;
        var reader=new ValueReader(ref row);
        if(this.TryRead(u,ref value,HashOf(ref value,bytes),bytes,ref reader)){
            return true;
        }else{
            row=default!;
            return false;
        }
    }
    /// <summary>行を値に直さずに写す。なければ <paramref name="row"/> を空にする。<paramref name="key"/> は <paramref name="row"/> の今のキーでもよい。</summary>
    internal bool TryRead(Usage u,KeyBytes<TKey> key,StoredRow<TKey,TItem> row){
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        var value=default(TKey)!;
        var bytes=BytesOf(key,ref value);
        return this.TryRead(u,ref value,HashOf(ref value,bytes),bytes,Own(row));
    }
    internal bool TryRead(Usage u,TKey key,StoredRow<TKey,TItem> row){
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        var bytes=BytesOf(ref key);
        return this.TryRead(u,ref key,HashOf(ref key,bytes),bytes,Own(row));
    }
    private bool TryRead(Usage u,ref TKey key,ulong hash,scoped ReadOnlySpan<byte> bytes,StoredRow<TKey,TRow,TItem,TStrategy> target){
        var reader=new StoredReader(target);
        if(this.TryRead(u,ref key,hash,bytes,ref reader)){
            return true;
        }else{
            target.Clear();
            return false;
        }
    }
    /// <summary>書き出した形のままの行を足す。キーがあれば何も変えずに false。</summary>
    internal bool Add(Usage u,StoredRow<TKey,TItem> row){
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        var source=Own(row);
        var key=default(TKey)!;
        var bytes=BytesOf(source.Key,ref key);
        if(TStrategy.Size!=0){
            var value=source.Row;
            return this.Add<NewRow>(u,ref key,HashOf(ref key,bytes),bytes,ref value,default);
        }else{
            var none=default(TRow)!;
            return this.Add<EncodedRow>(u,ref key,HashOf(ref key,bytes),bytes,ref none,source.Rest);
        }
    }
    /// <summary>行の全体がキーの表に、書き出した形のままのキーを足す。</summary>
    internal bool Add(Usage u,KeyBytes<TKey> key){
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        var value=default(TKey)!;
        var bytes=BytesOf(key,ref value);
        if(TStrategy.Size!=0){
            var row=TStrategy.Read(ref Unsafe.As<TKey,byte>(ref value));
            return this.Add<NewRow>(u,ref value,HashOf(ref value,bytes),bytes,ref row,default);
        }else{
            var none=default(TRow)!;
            return this.Add<EncodedRow>(u,ref value,HashOf(ref value,bytes),bytes,ref none,default);
        }
    }
}
