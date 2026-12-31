using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Seamless.Execution;
namespace Seamless.Linq;
/// <summary>検索表の一時ファイルが、この大きさを超えたら、1行ずつ引くのをやめる。</summary>
internal static class DeferredJoinLimit{
    /// <summary>試験で境目を下げる。</summary>
    internal static long? ForTest;
    /// <summary>
    /// OS がファイルの中身を載せておける間は、1行ずつ引くほうが速い。書く側の行やほかの仕事の分を残して、空いているメモリの4分の1までにする。
    /// 載らなくなったときの差は、SSD でも100倍ほどあるので、ドライブの速さでは変えない。
    /// </summary>
    internal static long Bytes=>ForTest??PhysicalMemory.AvailableBytes/4;
}
/// <summary>
/// 生成器用。相手の行が大きく溢れた結合を、1行ずつ引かずに、後でまとめてつなぐ。
/// 溢れた検索表は、索引も行もばらばらの位置で読み書きするので、OS がメモリに載せきれない大きさになると、1行ごとにディスクを待つ。
/// そこで両方の行をキーで組に分けて順に書き、組ごとにメモリでつなぎ、結果を引く側の順番に戻す。測定は Benchmark/Experiments/SpilledJoin。
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class DeferredJoin<TKey,TOuter,TElement>:IDisposable{
    private readonly ExecutionScope scope;
    private readonly IEqualityComparer<TKey> comparer;
    private readonly PartitionedLookupBuilder<TKey,TElement> lookup;
    private RowPartitions<(long Ordinal,TKey Key,TOuter Outer)>? outers;
    private long ordinal;
    private bool disposed;
    /// <summary><paramref name="lookup"/> を作り始める前に呼ぶ。</summary>
    public DeferredJoin(ExecutionScope scope,PartitionedLookupBuilder<TKey,TElement> lookup,IEqualityComparer<TKey>? comparer):this(scope,lookup,comparer,DeferredJoinLimit.Bytes){}
    /// <param name="limit">検索表の一時ファイルがこれを超えたら、組に分ける。</param>
    internal DeferredJoin(ExecutionScope scope,PartitionedLookupBuilder<TKey,TElement> lookup,IEqualityComparer<TKey>? comparer,long limit){
        this.scope=scope;
        this.lookup=lookup;
        this.comparer=comparer??EqualityComparer<TKey>.Default;
        // 参照を持つ行は、書いて読み直すと別の物になるので、分けない
        if(!RuntimeHelpers.IsReferenceOrContainsReferences<TOuter>()&&scope.Codecs.CanEncode<TKey>()&&scope.Codecs.CanEncode<TOuter>()){
            lookup.PartitionWhenLarger(limit);
        }else{
        }
        scope.Own(this);
    }
    /// <summary>引く側の行を、後でつなぐために預かる。</summary>
    /// <returns>検索表をそのまま引けるなら false。</returns>
    public bool TryAdd(TKey key,TOuter outer){
        if(!this.lookup.IsPartitioned){
            return false;
        }else{
        }
        this.outers??=new(this.scope,this.lookup.PartitionCount);
        this.outers.Add(this.lookup.PartitionOf(key),(this.ordinal,key,outer));
        this.ordinal++;
        return true;
    }
    /// <summary>預かった行と相手の行の組を、引く側の順、相手の足した順に返す。</summary>
    public IEnumerable<(TOuter Outer,TElement Inner)> Read(){
        if(this.outers is null){
            yield break;
        }else{
        }
        this.outers.Finish();
        var count=this.outers.Count;
        using var joined=new RowPartitions<(long Ordinal,TOuter Outer,TElement Inner)>(this.scope,count);
        for(var part=0;part<count;part++){
            this.Join(part,joined);
            joined.Finish(part);
        }
        this.outers.Dispose();
        this.outers=null;
        // 同じ行の結果は1つの組にしかないので、番号だけで元の順番に戻る
        var readers=new RowPartitions<(long Ordinal,TOuter Outer,TElement Inner)>.Reader[count];
        var order=new PriorityQueue<int,long>(count);
        using var memory=this.scope.Budget.ReserveMemory(count*(long)(Unsafe.SizeOf<(long,TOuter,TElement)>()+64));
        try{
            for(var part=0;part<count;part++){
                readers[part]=joined.Read(part);
                if(readers[part].MoveNext()){
                    order.Enqueue(part,readers[part].Current.Ordinal);
                }else{
                }
            }
            while(order.TryPeek(out var part,out var current)){
                var reader=readers[part];
                bool more;
                do{
                    yield return (reader.Current.Outer,reader.Current.Inner);
                    more=reader.MoveNext();
                }while(more&&reader.Current.Ordinal==current);
                if(more){
                    order.DequeueEnqueue(part,reader.Current.Ordinal);
                }else{
                    order.Dequeue();
                    reader.Dispose();
                }
            }
        }finally{
            foreach(var reader in readers){
                reader?.Dispose();
            }
        }
    }
    private void Join(int part,RowPartitions<(long,TOuter,TElement)> joined){
        using var outer=this.outers!.Read(part);
        if(!outer.MoveNext()){
            return;
        }else{
        }
        // 1つのキーに偏って組が大きいときは、この検索表がファイルへ移る
        using var inner=ScopedLookup<TKey,TElement>.Create(this.scope,this.comparer);
        using(var rows=this.lookup.ReadPartition(part)){
            while(rows.MoveNext()){
                inner.Add(rows.Current.Key,rows.Current.Value);
            }
        }
        do{
            var row=outer.Current;
            for(var at=inner.FindFirst(row.Key);at!=0;){
                joined.Add(part,(row.Ordinal,row.Outer,inner.ReadNext(ref at)));
            }
        }while(outer.MoveNext());
    }
    public void Dispose(){
        if(this.disposed){
            return;
        }else{
            this.disposed=true;
            this.outers?.Dispose();
            this.scope.Release(this);
        }
    }
}
