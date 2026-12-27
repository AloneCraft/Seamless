using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Seamless.Collections;
using Seamless.Collections.Partitioned;
using Seamless.Execution;
namespace Seamless.Linq;
/// <summary>検索表がメモリの中でキーを比べる方法。型引数として渡し、行ごとには選び直さない。</summary>
internal interface ILookupKeys<TKey>{
    /// <summary>キーを、書き出したバイトで比べるか。</summary>
    internal static abstract bool UsesBytes{get;}
    /// <summary>探すキーを決めて、ハッシュ値を返す。</summary>
    uint Prepare(TKey key);
    /// <summary>決めたキーが、<paramref name="group"/> 番目のグループのキー <paramref name="stored"/> と同じか。</summary>
    bool Matches(int group,TKey key,TKey stored);
    /// <summary>決めたキーを、次のグループのキーとして覚える。</summary>
    void Keep(int group);
    /// <summary>次のグループのキーを覚えるために増えるメモリ。</summary>
    long GrowthBytes(int group);
    /// <summary>覚えたキーのバイト。</summary>
    ReadOnlySpan<byte> BytesOf(int group);
    /// <summary>覚えたキーを手放す。</summary>
    void Clear();
}
internal static class LookupKeys{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal static uint Spread(int hash)=>(uint)((uint)hash*0x9E3779B97F4A7C15UL>>32);
    /// <summary>既定の形で書き出すと、同じ値だけが同じバイトになる型か。小数や日時のように、等しくても違うバイトになる型は含めない。</summary>
    internal static bool AreBytesEquality<TKey>()=>typeof(TKey)==typeof(int)||typeof(TKey)==typeof(long)||typeof(TKey)==typeof(uint)||typeof(TKey)==typeof(ulong)
        ||typeof(TKey)==typeof(short)||typeof(TKey)==typeof(ushort)||typeof(TKey)==typeof(byte)||typeof(TKey)==typeof(sbyte)||typeof(TKey)==typeof(char)||typeof(TKey)==typeof(Guid);
}
/// <summary>
/// 比較器を省いたクエリがキーを比べるときの、そろえた形。C# で等しい値（<c>1.0m</c> と <c>1.00m</c> など）を同じバイトにする。
/// 比べるためだけに使い、結果に返すキーは元の値のまま。
/// </summary>
internal static class ComparedForm<TKey>{
    /// <summary>
    /// そろえる物があるか。値型と匿名型が対象で、匿名型は直接の列だけをそろえる。ほかのクラスと配列は、利用者の変換が書く形のまま比べる。
    /// 同じ場所に列を重ねていて保存できない構造体は、そろえると値が壊れるので、そのまま比べる。
    /// </summary>
    internal static readonly bool Differs=!StoredValue<TKey>.IsRefused&&StoredValue<TKey>.HasSteps&&(typeof(TKey).IsValueType||CodecRegistry.IsAnonymous(typeof(TKey)));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal static TKey Of(TKey key){
        if(Differs){
            return StoredValue<TKey>.Normalize(key);
        }else{
            return key;
        }
    }
}
/// <summary>型の標準の比べ方。</summary>
internal struct DefaultKeys<TKey>:ILookupKeys<TKey>{
    public static bool UsesBytes=>false;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public readonly uint Prepare(TKey key){
        if(key is null){
            return 0;
        }else{
            return LookupKeys.Spread(EqualityComparer<TKey>.Default.GetHashCode(key));
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public readonly bool Matches(int group,TKey key,TKey stored)=>EqualityComparer<TKey>.Default.Equals(key,stored);
    public readonly void Keep(int group){
    }
    public readonly long GrowthBytes(int group)=>0;
    public readonly ReadOnlySpan<byte> BytesOf(int group)=>default;
    public readonly void Clear(){
    }
}
/// <summary>クエリが指定した比較器。</summary>
internal struct ComparedKeys<TKey>(IEqualityComparer<TKey> comparer):ILookupKeys<TKey>{
    public static bool UsesBytes=>false;
    public readonly uint Prepare(TKey key){
        if(key is null){
            return 0;
        }else{
            return LookupKeys.Spread(comparer.GetHashCode(key));
        }
    }
    public readonly bool Matches(int group,TKey key,TKey stored)=>comparer.Equals(key,stored);
    public readonly void Keep(int group){
    }
    public readonly long GrowthBytes(int group)=>0;
    public readonly ReadOnlySpan<byte> BytesOf(int group)=>default;
    public readonly void Clear(){
    }
}
/// <summary>そろえた形を書き出したバイトが同じなら、同じキーとみなす。キーのバイトは1本の配列に続けて覚える。</summary>
internal struct EncodedKeys<TKey>(ExecutionScope scope):ILookupKeys<TKey>{
    private readonly global::Seamless.Execution.Codecs.IAdapter<TKey> codec=scope.Codecs.Get<TKey>();
    /// <summary>探すキーを書き出す場所。足りなくなるまで使い回す。</summary>
    private OwnedBuffer? buffer;
    private int length;
    private byte[] bytes=[];
    /// <summary>グループごとの、キーの終わりの位置。</summary>
    private int[] ends=[];
    public static bool UsesBytes=>true;
    private readonly ReadOnlySpan<byte> Prepared=>this.buffer!.Memory.Span[..this.length];
    public uint Prepare(TKey key){
        key=ComparedForm<TKey>.Of(key);
        this.length=this.codec.GetEncodedLength(key);
        if(this.buffer is null||this.buffer.Memory.Length<this.length){
            var larger=scope.Rent(Math.Max(this.length,16));
            this.buffer?.Dispose();
            this.buffer=larger;
        }else{
        }
        var to=this.buffer.Memory.Span[..this.length];
        to.Clear();
        this.codec.Encode(key,to);
        return (uint)(RowBytes.Hash(to)>>32);
    }
    public readonly bool Matches(int group,TKey key,TKey stored)=>this.BytesOf(group).SequenceEqual(this.Prepared);
    private readonly int Start(int group){
        if(group==0){
            return 0;
        }else{
            return this.ends[group-1];
        }
    }
    public readonly ReadOnlySpan<byte> BytesOf(int group)=>this.bytes.AsSpan(this.Start(group)..this.ends[group]);
    /// <summary>入る大きさまで倍にする。</summary>
    private static int Grown(int now,long need){
        if(need>now){
            return (int)Math.Min(Math.Max(Math.Max(need,16),now*2L),Math.Max(need,Array.MaxLength));
        }else{
            return now;
        }
    }
    public readonly long GrowthBytes(int group)=>Grown(this.bytes.Length,(long)this.Start(group)+this.length)-this.bytes.Length+(Grown(this.ends.Length,group+1L)-this.ends.Length)*4L;
    public void Keep(int group){
        var start=this.Start(group);
        var size=Grown(this.bytes.Length,(long)start+this.length);
        if(size!=this.bytes.Length){
            Array.Resize(ref this.bytes,size);
        }else{
        }
        size=Grown(this.ends.Length,group+1L);
        if(size!=this.ends.Length){
            Array.Resize(ref this.ends,size);
        }else{
        }
        this.Prepared.CopyTo(this.bytes.AsSpan(start));
        this.ends[group]=start+this.length;
    }
    public void Clear(){
        this.buffer?.Dispose();
        this.buffer=null;
        this.bytes=[];
        this.ends=[];
    }
}
