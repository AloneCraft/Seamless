using System;
using System.Collections.Generic;
using System.Numerics;
using Seamless.Execution;
namespace Seamless.Collections.Partitioned;
/// <summary>コンテナーの錠の種類。値は生成器も使う。<see cref="PartitionedContainerAttribute"/> で指定する。</summary>
public enum ContainerLockKind{
    /// <summary>表ごとの錠で守る。</summary>
    PerTable,
    /// <summary>全部の表を、DB全体の錠1つで守る。</summary>
    Database,
    /// <summary>錠なし。同時に使えるのは1人だけ。</summary>
    SingleUser,
}
/// <summary>表の錠の種類。値は生成器も使う。<see cref="TableLockAttribute"/> で指定する。</summary>
public enum TableLockKind{
    /// <summary>表の錠。指定しなければこれになる。</summary>
    Table,
    /// <summary>ハッシュの範囲の錠。</summary>
    Range,
}
/// <summary>
/// 独自の保存先の表を持つコンテナーを作る印。入れ子の <c>ITables</c> インターフェイスに、表をプロパティで宣言する。
/// 錠の型引数、表を開く順番、使用区間のオブジェクトは、生成したコードが受け持つ。
/// </summary>
[AttributeUsage(AttributeTargets.Class,Inherited=false)]
public sealed class PartitionedContainerAttribute(ContainerLockKind @lock=ContainerLockKind.PerTable):Attribute{
    public ContainerLockKind Lock{get;}=@lock;
}
/// <summary>表の錠の種類を選ぶ。DB全体の錠や1人専用のコンテナーでは指定できず、コード生成のエラーになる。</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class TableLockAttribute(TableLockKind kind):Attribute{
    public TableLockKind Kind{get;}=kind;
}
/// <summary>1つの表の、使用区間の中での入口。クエリーの作業用ファイルの置き場所を選べるように、元の表の置き場所と量も伝える。</summary>
internal interface ITableHandle:global::Seamless.Execution.IQueryStorageSource{
    global::Seamless.Execution.IQueryStorageSource Storage{get;}
    string? global::Seamless.Execution.IQueryStorageSource.StorageDirectory=>this.Storage.StorageDirectory;
    global::Seamless.Execution.ResourceBudget? global::Seamless.Execution.IQueryStorageSource.StorageBudget=>this.Storage.StorageBudget;
    bool global::Seamless.Execution.IQueryStorageSource.TryGetKnownRowCount(out long rows)=>this.Storage.TryGetKnownRowCount(out rows);
    bool global::Seamless.Execution.IQueryStorageSource.TryGetStorageWorkload(out long rows,out bool evicted)=>this.Storage.TryGetStorageWorkload(out rows,out evicted);
    bool global::Seamless.Execution.IQueryStorageSource.TryGetJoinStorageWorkload(out long rows,out global::Seamless.Execution.QueryStorageResidency residency)=>this.Storage.TryGetJoinStorageWorkload(out rows,out residency);
    /// <summary>使い終わったので、これより後の操作を例外にする。</summary>
    void End();
}
internal interface IContainerTable{
    TableUse Rent(bool writes,bool whole);
    /// <summary>範囲の錠の表か。</summary>
    bool UsesRanges{get;}
    ITableHandle Open(TableUse use);
    IMemorySharer Memory{get;}
}
/// <summary>同じコンテナーで、メモリの上限を分け合う表。</summary>
internal interface IMemorySharer{
    SharedLock? Gate{get;}
    /// <summary>範囲の錠の表か。</summary>
    bool UsesRanges{get;}
    /// <summary>ファイルへ移せる行の大きさの合計。錠を持たずに見るので、およその値。</summary>
    long MovableBytes{get;}
    /// <summary>行をファイルへ移して場所を空ける。書く側の錠を持って呼ぶ。</summary>
    void Evict(long need);
    /// <summary>次の人のために場所を空けておく。錠を1つも持たずに呼ぶ。</summary>
    void Relieve();
}
/// <summary>生成したコンテナーの土台。表の錠は、<typeparamref name="TLock"/> に合うものだけを使える。</summary>
public abstract class PartitionedContainer<TLock>:IDisposable where TLock:struct,IContainerLock{
    private readonly Store store;
    private readonly long expectedCount;
    /// <summary>表。錠を取る順番に並ぶ。</summary>
    private readonly List<IContainerTable> tables=[];
    private readonly List<IMemorySharer> sharers=[];
    private readonly SharedLock? gate;
    protected PartitionedContainer(Store store,long expectedCount){
        ArgumentNullException.ThrowIfNull(store);
        this.store=store;
        this.expectedCount=expectedCount;
        if(TLock.IsDatabase){
            this.gate=new();
        }else{
        }
    }
    protected SetStore<TKey,TRecord,TTable> CreateSet<TKey,TRecord,TTable>(string name) where TRecord:IRecord<TKey> where TTable:struct,ILockIn<TLock>{
        return this.Add(new SetStore<TKey,TRecord,TTable>(StoreExtensions.CreateTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,TTable>(this.store,name,this.expectedCount,PrefetchMode.Auto,this.gate,this.sharers)));
    }
    protected HashSetStore<T,TTable> CreateHashSet<T,TTable>(string name) where TTable:struct,ILockIn<TLock>{
        return this.Add(new HashSetStore<T,TTable>(StoreExtensions.CreateTable<T,T,T,WholeKeyRow<T>,TTable>(this.store,name,this.expectedCount,PrefetchMode.Auto,this.gate,this.sharers)));
    }
    protected DictionaryStore<TKey,TValue,TTable> CreateDictionary<TKey,TValue,TTable>(string name) where TTable:struct,ILockIn<TLock>{
        return this.Add(new DictionaryStore<TKey,TValue,TTable>(StoreExtensions.CreateTable<TKey,TValue,KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>,TTable>(this.store,name,this.expectedCount,PrefetchMode.Auto,this.gate,this.sharers)));
    }
    private TTable Add<TTable>(TTable table) where TTable:IContainerTable{
        this.tables.Add(table);
        this.sharers.Add(table.Memory);
        return table;
    }
    /// <summary>選んだ表を、宣言した順に使い始める。</summary>
    /// <param name="reads">読む表。宣言した順に、下の桁から1ビットずつ。</param>
    /// <param name="writes">変える表。読むこともできる。</param>
    /// <param name="whole">範囲の錠の表を、読む表も含めて全体で押さえる。</param>
    protected TableGroup Begin(ulong reads,ulong writes,bool whole=false){
        var all=reads|writes;
        if(all==0||BitOperations.Log2(all)>=this.tables.Count){
            throw new ArgumentException("Name the tables to use when starting.",nameof(reads));
        }else{
        }
        var uses=new TableUse[BitOperations.PopCount(all)];
        var handles=new ITableHandle?[this.tables.Count];
        var at=0;
        // 範囲の錠の表は、行の操作の切れ目で印を外して付け直す。そのときに待っても順番が狂わないように、最後まで離さない表を先に取る
        this.Take(all,writes,whole,false,uses,handles,ref at);
        var first=at;
        this.Take(all,writes,whole,true,uses,handles,ref at);
        if(!whole&&at-first>1){
            var companions=uses[first..];
            foreach(var use in companions){
                use.Companions=companions;
            }
        }else{
        }
        return new(uses,handles);
    }
    private void Take(ulong all,ulong writes,bool whole,bool ranges,TableUse[] uses,ITableHandle?[] handles,ref int at){
        for(var left=all;left!=0;left&=left-1){
            var number=BitOperations.TrailingZeroCount(left);
            var table=this.tables[number];
            if(table.UsesRanges==ranges){
                uses[at]=table.Rent((writes>>number&1)!=0,whole);
                handles[number]=table.Open(uses[at]);
                at++;
            }else{
            }
        }
    }
    public void Dispose(){
        foreach(var table in this.tables){
            ((IDisposable)table).Dispose();
        }
        GC.SuppressFinalize(this);
    }
}
/// <summary>まとめて使い始めた表。破棄すると、全部の表の錠を離す。生成したコードが使う。</summary>
public sealed class TableGroup:IDisposable{
    private readonly TableUse[] uses;
    private readonly ITableHandle?[] handles;
    private bool ended;
    internal TableGroup(TableUse[] uses,ITableHandle?[] handles){
        this.uses=uses;
        this.handles=handles;
        foreach(var use in uses){
            use.Group=this;
        }
        var shared=uses[0].Gate is not null;
        if(shared){
            ThreadUsage.Begin(this);
        }else{
        }
        var entered=0;
        try{
            while(entered!=uses.Length){
                var next=this.SameGate(entered);
                TableUse.Enter(uses.AsSpan()[entered..next]);
                entered=next;
            }
        }catch{
            this.Exit(entered);
            foreach(var use in uses.AsSpan(entered)){
                use.Cancel();
            }
            if(shared){
                ThreadUsage.End();
            }else{
            }
            TableUse.Finish(uses.AsSpan(0,entered));
            throw;
        }
    }
    /// <summary>使用区間の中の、1つの表。使い始めるときに選んでいなければ例外。</summary>
    /// <param name="number">宣言した順の番号。</param>
    public TTable Table<TTable>(int number) where TTable:class{
        ObjectDisposedException.ThrowIf(this.ended,this);
        if(this.handles[number] is TTable table){
            return table;
        }else{
            throw new InvalidOperationException("The table was not named when this use started.");
        }
    }
    /// <summary>同じ錠で守る表の並びの終わり。錠なしの表は1つずつ始める。</summary>
    private int SameGate(int start){
        var end=start+1;
        while(this.uses[start].Gate is not null&&end<this.uses.Length&&this.uses[end].Gate==this.uses[start].Gate){
            end++;
        }
        return end;
    }
    private void Exit(int count){
        for(var start=0;start<count;){
            var next=this.SameGate(start);
            TableUse.Exit(this.uses.AsSpan()[start..next]);
            start=next;
        }
    }
    public void Dispose(){
        if(this.ended){
            return;
        }else{
        }
        var shared=this.uses[0].Gate is not null;
        if(shared){
            ThreadUsage.CheckOwner(this);
        }else{
        }
        this.ended=true;
        foreach(var handle in this.handles){
            handle?.End();
        }
        try{
            this.Exit(this.uses.Length);
        }finally{
            if(shared){
                ThreadUsage.End();
            }else{
            }
        }
        TableUse.Finish(this.uses);
    }
}
