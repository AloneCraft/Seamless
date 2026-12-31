using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using Seamless.Execution;
namespace Seamless.Collections.Partitioned;
internal sealed unsafe partial class RowTable<TKey,TRow,TItem,TStrategy,TLock>{
    /// <summary>処理を選び直す間隔。</summary>
    private const int LookupChunk=4096;
    /// <summary>先読みを頼んでから使うまでに進める件数。</summary>
    private const int GroupSize=16;
    // 以下の境目と費用は Benchmark/Experiments/LookupMethods の測定で決めた。ファイルの費用は、OS の控えに載っているファイルで測った
    /// <summary>これより少ないまとまりでは、先読みを頼んでも待ち時間が重ならない。</summary>
    private const int PrefetchKeys=8;
    /// <summary>固定長の行で、索引とメモリの行の合計がこれより小さいと、先読みしなくてもキャッシュに載っている。</summary>
    private const long PrefetchBytes=2L<<20;
    private const double FileRowNanoseconds=600;
    private const double ScanRowNanoseconds=15;
    private const double ScanFileByteNanoseconds=0.4;
    private const double ScanKeyNanoseconds=70;
    [InlineArray(GroupSize)]private struct Group<T>{
        private T first;
    }
    internal IReadOnlyList<LookupStep> LastLookup(Usage u)=>u.Steps.ToArray();
    /// <summary>生きた行の大きさの合計と、そのうちファイルにある分。</summary>
    private long liveBytes;
    private long spilledBytes;
    /// <summary>メモリからファイルへ移した行の大きさ。錠を持たずに読むので、およその値。</summary>
    internal long SpilledBytes=>global::System.Threading.Volatile.Read(ref this.spilledBytes);
    /// <summary>行が、全部メモリにあるか、一部か、全部ファイルか。錠を持たずに読むので、およその値。</summary>
    internal global::Seamless.Execution.QueryStorageResidency Residency{
        get{
            var spilled=this.SpilledBytes;
            if(spilled==0){
                return global::Seamless.Execution.QueryStorageResidency.Resident;
            }else if(spilled<this.LiveBytes){
                return global::Seamless.Execution.QueryStorageResidency.PartiallyResident;
            }else{
                return global::Seamless.Execution.QueryStorageResidency.Evicted;
            }
        }
    }
    string? IQueryStorageSource.StorageDirectory=>this.owner?.DirectoryPath;
    ResourceBudget? IQueryStorageSource.StorageBudget=>this.budget;
    bool IQueryStorageSource.TryGetKnownRowCount(out long rows){
        rows=this.Count;
        return true;
    }
    /// <summary>一部だけがファイルにあるときは、読み込みの量を言えないので false。</summary>
    bool IQueryStorageSource.TryGetStorageWorkload(out long rows,out bool evicted){
        var residency=this.Residency;
        evicted=residency==QueryStorageResidency.Evicted;
        if(residency==QueryStorageResidency.PartiallyResident){
            rows=0;
            return false;
        }else{
            rows=this.Count;
            return true;
        }
    }
    bool IQueryStorageSource.TryGetJoinStorageWorkload(out long rows,out QueryStorageResidency residency){
        rows=this.Count;
        residency=this.Residency;
        return true;
    }
    /// <summary>範囲の錠では、同じ場所を書き合わないように、区画ごとに数えて足す。</summary>
    private long LiveBytes{
        get{
            if(TLock.Ranges!=0){
                var sum=0L;
                foreach(var p in this.partitions){
                    sum+=p.LiveBytes;
                }
                return sum;
            }else{
                return this.liveBytes;
            }
        }
    }
    private long indexBytes;
    private long mappedIndexBytes;
    /// <summary>索引のうち、メモリマップしたファイルに置いている量。</summary>
    internal long MappedIndexBytes=>this.mappedIndexBytes;
    private double SpilledFraction{
        get{
            if(this.LiveBytes==0){
                return 0;
            }else{
                return (double)this.spilledBytes/this.LiveBytes;
            }
        }
    }
    /// <summary>
    /// キーをまとめて引く。区切りごとに1回だけ設定と統計を見て処理を選び、選んだ後のループでは調べない。キーだけの行では <paramref name="rows"/> を使わず、あるかどうかだけを答える。
    /// </summary>
    internal int Find(Usage u,ReadOnlySpan<TKey> keys,Span<TRow> rows,Span<bool> found,LookupMethod? forced){
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        if(found.Length<keys.Length){
            throw new ArgumentException("The result is shorter than the keys.",nameof(found));
        }else{
        }
        if(UsesRanges(u)){
            if(forced==LookupMethod.Scan){
                // ほかの人が書き換えている行は、範囲の錠なしでは読めない
                this.EnterWhole(u);
                try{
                    return this.Find(u,keys,rows,found,forced);
                }finally{
                    this.ExitWhole(u);
                }
            }else{
                this.Refresh(u);
            }
        }else{
        }
        u.Steps.Clear();
        var total=0;
        var observed=-1.0;
        var absent=false;
        for(var start=0;start<keys.Length;){
            var remaining=keys.Length-start;
            var fraction=this.SpilledFraction;
            if(observed>=0){
                fraction=observed;
            }else{
            }
            var tableCount=this.Count;
            LookupMethod method;
            if(forced is {} given){
                method=given;
            }else{
                method=this.Choose(u,keys[start..],fraction,absent,start!=0);
            }
            int length;
            if(method==LookupMethod.Scan){
                length=this.ScanKeys(u,keys[start..]);
            }else{
                length=Math.Min(LookupChunk,remaining);
            }
            var chunkKeys=keys.Slice(start,length);
            var chunkFound=found.Slice(start,length);
            var chunkRows=rows;
            if(TStrategy.HasRow){
                chunkRows=rows.Slice(start,length);
            }else{
            }
            var before=u.FileReads;
            int hits;
            if(method==LookupMethod.OneByOne){
                hits=this.FindOneByOne(u,chunkKeys,chunkRows,chunkFound);
            }else if(method==LookupMethod.Prefetch){
                hits=this.FindWithPrefetch(u,chunkKeys,chunkRows,chunkFound);
            }else{
                hits=this.FindByScan(u,chunkKeys,chunkRows,chunkFound);
            }
            var actual=u.FileReads-before;
            var expected=(long)(length*fraction);
            // 数が少ないと偶然でずれるので、下駄をはかせて比べる
            var missed=false;
            if(method!=LookupMethod.Scan&&length==LookupChunk){
                if(actual+64>(expected+64)*2||expected+64>(actual+64)*2){
                    missed=true;
                    observed=(double)actual/length;
                }else{
                }
                // キーは表にあると見込んでいる。半分もなければ、行の先読みが無駄になる
                if(hits*2<length!=absent){
                    missed=true;
                    absent=!absent;
                }else{
                }
            }else{
            }
            u.Steps.Add(new(method,start,length,tableCount,remaining,fraction,expected,actual,hits,missed));
            total+=hits;
            start+=length;
        }
        return total;
    }
    /// <summary>次の区切りの処理を選ぶ。先読みの設定は、1件ずつ引くときの引き方だけを決める。全件読みにするかは、いつも統計で決める。</summary>
    private LookupMethod Choose(Usage u,ReadOnlySpan<TKey> keys,double fraction,bool absent,bool observed){
        // 全件読みは残りを一度に進めるので、見込みが外れても途中で変えられない。最初の区切りを引いて、溢れた割合を確かめてから選ぶ。
        // 長さの変わる行では、測った範囲で全件読みが速くならなかったので選ばない
        if(TStrategy.Size!=0&&observed&&fraction>0&&!UsesRanges(u)){
            var each=fraction*FileRowNanoseconds-ScanKeyNanoseconds;
            var scan=this.Count*ScanRowNanoseconds+this.spilledBytes*ScanFileByteNanoseconds;
            if(keys.Length*each>scan&&this.ScanKeys(u,keys)*each>scan){
                return LookupMethod.Scan;
            }else{
            }
        }else{
        }
        if(!Sse.IsSupported||this.prefetch==PrefetchMode.Never){
            return LookupMethod.OneByOne;
        }else if(this.prefetch==PrefetchMode.Always){
            return LookupMethod.Prefetch;
        }else if(keys.Length<PrefetchKeys){
            return LookupMethod.OneByOne;
        }else if(TStrategy.Size!=0&&(absent||this.indexBytes+this.LiveBytes-this.spilledBytes<PrefetchBytes)){
            return LookupMethod.OneByOne;
        }else{
            return LookupMethod.Prefetch;
        }
    }
    /// <summary>1回の全件読みで拾えるキーの数。作業用の表は、空いているメモリと、ファイルへ移せる行の分の、半分までにする。</summary>
    private int ScanKeys(Usage u,ReadOnlySpan<TKey> keys){
        // 索引の枠は、キーの数の2倍を2のべき乗に切り上げる
        var each=16L+12+Unsafe.SizeOf<TKey>();
        if(TStrategy.Size==0){
            var first=keys[0];
            each+=40+BytesOf(ref first).Length*2L;
        }else{
        }
        var room=this.budget.AvailableMemoryBytes+u.Spare;
        if(CanMove(u)){
            room+=this.LiveBytes-this.spilledBytes-SpareBytes;
        }else{
        }
        return (int)Math.Clamp(room/2/each,1,keys.Length);
    }
    private int FindOneByOne(Usage u,ReadOnlySpan<TKey> keys,Span<TRow> rows,Span<bool> found){
        var hits=0;
        for(var i=0;i<keys.Length;i++){
            var key=keys[i];
            var bytes=BytesOf(ref key);
            if(this.Answer(u,ref key,HashOf(ref key,bytes),bytes,rows,found,i)){
                hits++;
            }else{
            }
        }
        return hits;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private bool Answer(Usage u,ref TKey key,ulong hash,scoped ReadOnlySpan<byte> bytes,Span<TRow> rows,Span<bool> found,int i){
        if(UsesRanges(u)){
            if(TStrategy.HasRow){
                var reader=new ValueReader(ref rows[i]);
                found[i]=this.TryReadByRange(u,ref key,hash,bytes,ref reader);
                if(!found[i]){
                    rows[i]=default!;
                }else{
                }
            }else{
                var reader=default(NoReader);
                found[i]=this.TryReadByRange(u,ref key,hash,bytes,ref reader);
            }
            return found[i];
        }else{
        }
        var p=this.partitions[hash&(PartitionCount-1)];
        if(this.Find(u,p,hash,ref key,bytes,out var slot,out var address,out var at)){
            found[i]=true;
            if(TStrategy.HasRow){
                Read(at,ref rows[i]);
            }else{
            }
            if(p.Blocks[(int)(address>>16)].Memory==null){
                this.MoveOrRemember(u,p,slot,hash,address,at);
            }else{
            }
            return true;
        }else{
            found[i]=false;
            if(TStrategy.HasRow){
                rows[i]=default!;
            }else{
            }
            return false;
        }
    }
    /// <summary>
    /// 組ごとに、索引の場所、行の場所の順に読み込みを頼み、最後に1件ずつ引く。
    /// 頼んだ後で行が移っても、最後に索引から引き直すので、結果は1件ずつ引くのと同じになる。
    /// </summary>
    private int FindWithPrefetch(Usage u,ReadOnlySpan<TKey> keys,Span<TRow> rows,Span<bool> found){
        Group<TKey> group=default;
        Group<ulong> hashes=default;
        Group<int> ends=default;
        var encoded=Array.Empty<byte>();
        var hits=0;
        try{
            for(var start=0;start<keys.Length;start+=GroupSize){
                var length=Math.Min(GroupSize,keys.Length-start);
                var end=0;
                for(var i=0;i<length;i++){
                    group[i]=keys[start+i];
                    var bytes=BytesOf(ref group[i]);
                    var hash=HashOf(ref group[i],bytes);
                    hashes[i]=hash;
                    if(TStrategy.Size==0){
                        // 書き出したキーは、引くときにもう一度使う
                        if(encoded.Length-end<bytes.Length){
                            var larger=ArrayPool<byte>.Shared.Rent(Math.Max(1024,checked((end+bytes.Length)*2)));
                            encoded.AsSpan(0,end).CopyTo(larger);
                            Return(encoded);
                            encoded=larger;
                        }else{
                        }
                        bytes.CopyTo(encoded.AsSpan(end));
                        end+=bytes.Length;
                        ends[i]=end;
                    }else{
                    }
                    var p=this.partitions[hash&(PartitionCount-1)];
                    if(p.Index!=null){
                        Sse.Prefetch0(p.Index+((int)(hash>>6)&p.Mask));
                    }else{
                    }
                }
                for(var i=0;i<length;i++){
                    this.PrefetchRow(hashes[i]);
                }
                for(var i=0;i<length;i++){
                    ReadOnlySpan<byte> bytes=default;
                    if(TStrategy.Size==0){
                        var from=0;
                        if(i!=0){
                            from=ends[i-1];
                        }else{
                        }
                        bytes=encoded.AsSpan(from,ends[i]-from);
                    }else{
                    }
                    if(this.Answer(u,ref group[i],hashes[i],bytes,rows,found,start+i)){
                        hits++;
                    }else{
                    }
                }
            }
        }finally{
            Return(encoded);
        }
        return hits;
        static void Return(byte[] buffer){
            if(buffer.Length!=0){
                ArrayPool<byte>.Shared.Return(buffer);
            }else{
            }
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private void PrefetchRow(ulong hash){
        var p=this.partitions[hash&(PartitionCount-1)];
        if(p.Index==null){
            return;
        }else{
        }
        var tag=hash&~AddressMask;
        for(var i=(int)(hash>>6)&p.Mask;;i=(i+1)&p.Mask){
            var entry=p.Index[i];
            if(entry==0){
                return;
            }else if(entry!=Removed&&(entry&~AddressMask)==tag){
                var address=(long)(entry&AddressMask);
                var memory=p.Blocks[(int)(address>>16)].Memory;
                if(memory!=null){
                    Sse.Prefetch0(memory+(address&0xFFFF)*8);
                }else{
                }
                return;
            }else{
            }
        }
    }
    /// <summary>頼まれたキーの小さな索引を作り、全件を読んで拾う。ファイルの塊は、塊ごとに1回だけ読む。</summary>
    private int FindByScan(Usage u,ReadOnlySpan<TKey> keys,Span<TRow> rows,Span<bool> found){
        found[..keys.Length].Clear();
        if(TStrategy.HasRow){
            rows[..keys.Length].Clear();
        }else{
        }
        var slots=(int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(16,checked(keys.Length*2)));
        var bytes=slots*4L+keys.Length*(12L+Unsafe.SizeOf<TKey>());
        this.Take(u,bytes,SpareBytes);
        var charged=bytes;
        try{
            // heads は1から始まる番号、next は同じ枠の次のキー
            var heads=new int[slots];
            var next=new int[keys.Length];
            var hashes=new ulong[keys.Length];
            var clean=keys.ToArray();
            byte[][] encoded=[];
            if(TStrategy.Size==0){
                encoded=new byte[keys.Length][];
            }else{
            }
            for(var i=0;i<clean.Length;i++){
                var key=BytesOf(ref clean[i]);
                hashes[i]=HashOf(ref clean[i],key);
                if(TStrategy.Size==0){
                    encoded[i]=key.ToArray();
                    charged+=32+key.Length;
                }else{
                }
                ref var head=ref heads[hashes[i]>>6&(ulong)(slots-1)];
                next[i]=head;
                head=i+1;
            }
            this.Take(u,charged-bytes,SpareBytes);
            bytes=charged;
            var hits=0;
            foreach(var p in this.partitions){
                for(var b=1;b<p.Top;b++){
                    ref var block=ref p.Blocks[b];
                    if(block.Size==0){
                        continue;
                    }else{
                    }
                    var data=this.Whole(u,ref block);
                    for(var offset=0;offset<block.Used;){
                        var at=offset;
                        var row=data+at;
                        offset+=SizeOf(row);
                        if(IsDead(ref block,at)||IsEnded(p,(long)b<<16|(uint)at>>3)){
                            continue;
                        }else{
                        }
                        var hash=HashOf(row);
                        for(var i=heads[hash>>6&(ulong)(slots-1)]-1;i>=0;i=next[i]-1){
                            ReadOnlySpan<byte> key=default;
                            if(TStrategy.Size==0){
                                key=encoded[i];
                            }else{
                            }
                            if(hashes[i]==hash&&Matches(row,ref clean[i],key)){
                                found[i]=true;
                                hits++;
                                if(TStrategy.HasRow){
                                    Read(row,ref rows[i]);
                                }else{
                                }
                            }else{
                            }
                        }
                    }
                }
            }
            return hits;
        }finally{
            this.Give(u,bytes);
        }
    }
}
