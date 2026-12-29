using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.ComponentModel;
using Seamless.Execution;
namespace Seamless.Database;

/// <summary>表の宣言で指定する DML トリガーの発火イベント。</summary>
[Flags]
public enum TriggerEvent{
    Insert=1,
    Update=2,
    Delete=4
}

/// <summary>SQL の処理系が、行を object のまま渡す表の操作。型付きの操作へ直接つなぐ。</summary>
internal interface IBoxedRows{
    void Insert(object row);
    void Delete(object key);
    /// <summary>キーも変わる書き換え。先のキーの行が既にあれば false。</summary>
    bool Replace(object key,object row);
    /// <summary>キーが変わらない書き換え。</summary>
    void Set(object row);
    object KeyOf(object row);
    object? Find(object key);
}

/// <summary>
/// 表(関係)。保存された表・取引の中の表・表の式(Where/Union/Except/Intersect の結果や行の集まり)を同じ型で表す。
/// </summary>
/// <remarks>
/// 関係代入(Document/refactoring-designs/20261117-関係代入.md)の型。
/// 表のプロパティは get と set が同じ型なので、<c>T = T.Union(rows)</c> を書けるよう、式もこの型で返す。
/// 行の等しさは行の型の Equals(全列の値の比較)に従う。主キーの一意性は代入の適用時に別に検査する。
/// 表ではない式へ書き込むと例外になる(解析器はコンパイルエラーにする)。
/// </remarks>
[CollectionBuilder(typeof(TableBuilder),nameof(TableBuilder.Create))]
public class Table<TKey,TRecord>:IEnumerable<TRecord>,IBoxedRows where TKey:notnull{
    void IBoxedRows.Insert(object row)=>this.Insert((TRecord)row);
    void IBoxedRows.Delete(object key)=>this.Delete((TKey)key);
    bool IBoxedRows.Replace(object key,object row)=>this.Replace((TKey)key,(TRecord)row);
    void IBoxedRows.Set(object row){var typed=(TRecord)row;this[this.GetKey(typed)]=typed;}
    object IBoxedRows.KeyOf(object row)=>this.GetKey((TRecord)row);
    object? IBoxedRows.Find(object key)=>this.TryGetValue((TKey)key,out var row)?row:null;
    private readonly TableExpression<TKey,TRecord>? expression;

    /// <summary>保存された表・取引の中の表(派生の型)が使う。</summary>
    protected Table(){}

    /// <summary>行の集まりを表す式。<c>T = new(query)</c> の置き換えに使う。重複した行は1行として扱う。</summary>
    public Table(IEnumerable<TRecord> rows){
        ArgumentNullException.ThrowIfNull(rows);
        this.expression=new TableExpression<TKey,TRecord>.Rows(rows);
    }

    private protected Table(TableExpression<TKey,TRecord> expression){this.expression=expression;}

    // 生成器が表のプロパティから発火先を作る。ゲッターを読むたびに登録すると、取引ごとの呼び出し回数が変わる。
    /// <summary>表の宣言で、挿入後のハンドラーを指定する。</summary>
    public Table<TKey,TRecord> AfterInsert<THandler>(THandler handler) where THandler:Delegate=>this;
    /// <summary>表の宣言で、更新後のハンドラーを指定する。</summary>
    public Table<TKey,TRecord> AfterUpdate<THandler>(THandler handler) where THandler:Delegate=>this;
    /// <summary>表の宣言で、削除後のハンドラーを指定する。</summary>
    public Table<TKey,TRecord> AfterDelete<THandler>(THandler handler) where THandler:Delegate=>this;
    /// <summary>表の宣言で、指定したイベントを一つのハンドラーに接続する。</summary>
    public Table<TKey,TRecord> After<THandler>(TriggerEvent events,THandler handler) where THandler:Delegate=>this;

    public Table<TKey,TRecord> AfterInsert<THandler>(THandler handler,bool enabled) where THandler:Delegate=>this;

    public Table<TKey,TRecord> AfterUpdate<THandler>(THandler handler,bool enabled) where THandler:Delegate=>this;

    public Table<TKey,TRecord> AfterDelete<THandler>(THandler handler,bool enabled) where THandler:Delegate=>this;

    public Table<TKey,TRecord> After<THandler>(TriggerEvent events,THandler handler,bool enabled) where THandler:Delegate=>this;

    internal TableExpression<TKey,TRecord>? Expression=>this.expression;
    internal TableExpression<TKey,TRecord> AsExpression()=>this.expression??new TableExpression<TKey,TRecord>.Source(this);
    internal static Table<TKey,TRecord> FromExpression(TableExpression<TKey,TRecord> expression)=>new(expression);

    /// <summary>表ではなく式か。式には書き込めない。</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public bool IsExpression=>this.expression is not null;

    public static implicit operator Table<TKey,TRecord>(List<TRecord> rows)=>new(rows);
    public static implicit operator Table<TKey,TRecord>(TRecord[] rows)=>new(rows);
    public static implicit operator Table<TKey,TRecord>(global::System.Collections.Generic.HashSet<TRecord> rows)=>new(rows);
    public static Table<TKey,TRecord> operator +(Table<TKey,TRecord> table,IEnumerable<TRecord> rows)=>table.Union(rows);
    public static Table<TKey,TRecord> operator -(Table<TKey,TRecord> table,IEnumerable<TRecord> rows)=>table.Except(rows);
    public static Table<TKey,TRecord> operator &(Table<TKey,TRecord> table,IEnumerable<TRecord> rows)=>table.Intersect(rows);

    /// <summary>条件を満たす行だけの表。表へ代入すると、満たさない行を消す。</summary>
    public Table<TKey,TRecord> Where(Func<TRecord,bool> predicate){
        ArgumentNullException.ThrowIfNull(predicate);
        return new(new TableExpression<TKey,TRecord>.Filter(this.AsExpression(),predicate));
    }
    /// <summary>和集合。表へ代入すると、無い行だけを足す。同じキーで中身が違う行が残る結果は主キーの違反。</summary>
    public Table<TKey,TRecord> Union(IEnumerable<TRecord> rows){
        ArgumentNullException.ThrowIfNull(rows);
        return new(new TableExpression<TKey,TRecord>.Union(this.AsExpression(),rows));
    }
    /// <summary>差集合。表へ代入すると、rows にある行(全列が等しい行)だけを消す。</summary>
    public Table<TKey,TRecord> Except(IEnumerable<TRecord> rows){
        ArgumentNullException.ThrowIfNull(rows);
        return new(new TableExpression<TKey,TRecord>.Except(this.AsExpression(),rows));
    }
    /// <summary>積集合。表へ代入すると、rows に無い行を消す。</summary>
    public Table<TKey,TRecord> Intersect(IEnumerable<TRecord> rows){
        ArgumentNullException.ThrowIfNull(rows);
        return new(new TableExpression<TKey,TRecord>.Intersect(this.AsExpression(),rows));
    }

    public virtual TRecord this[TKey key]{
        get=>this.TryGetValue(key,out var row)?row:throw new KeyNotFoundException();
        set=>throw this.WriteError();
    }
    internal virtual void SetStorageRow(TKey key,TRecord row)=>this[key]=row;
    public virtual bool TryGetValue(TKey key,[MaybeNullWhen(false)] out TRecord row){
        if(this.expression is not null){throw new NotSupportedException("A table expression cannot be searched by key. Assign it to a table, or enumerate it.");}
        throw new NotSupportedException("This table does not support key lookup.");
    }
    public virtual bool ContainsKey(TKey key)=>this.TryGetValue(key,out _);
    /// <summary>行全体が等しい行を含むか。キーだけの一致では含まない。</summary>
    public virtual bool Contains(TRecord row){
        if(this.expression is not null){
            var comparer=EqualityComparer<TRecord>.Default;
            foreach(var current in this.expression.Evaluate()){if(comparer.Equals(current,row)){return true;}}
            return false;
        }
        return this.TryGetValue(this.KeyOf(row),out var existing)&&EqualityComparer<TRecord>.Default.Equals(existing,row);
    }
    /// <summary>行数。保存された表は保存先の件数、取引の中の表と式は全件を数える(O(n))。2026-11-17 利用者決定で基底に置く。</summary>
    public virtual long LongCount{get{long count=0;foreach(var _ in this){count++;}return count;}}
    public int Count=>checked((int)this.LongCount);
    /// <summary>行を足す。同じキーの行が既にあれば何もせず false を返す。</summary>
    internal virtual bool Add(TRecord row)=>throw this.WriteError();
    /// <summary>同じキーの行を除き、追加された行数を返す。</summary>
    internal virtual int AddRange(IEnumerable<TRecord> rows)=>throw this.WriteError();
    /// <summary>1行を挿入する。行キーが重複すると例外を送出する。</summary>
    public void Insert(TRecord row)=>this.InsertRange([row]);

    /// <summary>行を1操作で挿入し、挿入件数を返す。行キーが重複すると操作全体を取り消す。</summary>
    public virtual long InsertRange(IEnumerable<TRecord> rows)=>throw this.WriteError();
    public bool Delete(TKey key)=>this.DeleteRange([key])!=0;
    public virtual long DeleteRange([global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TKey> keys)=>throw this.WriteError();
    public virtual long DeleteAll()=>throw this.WriteError();
    /// <summary>同じ取引で全行を消去し、削除トリガーは呼び出さない。</summary>
    public virtual void Truncate()=>throw this.WriteError();
    public virtual long UpdateRange([global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TKey> keys,Func<TRecord,TRecord> updater)=>throw this.WriteError();
    internal virtual bool Remove(TKey key)=>throw this.WriteError();

    // [共通の操作] 保存された表だけが持っていた操作を、2026-11-17 利用者決定で基底に置く。
    // 基底の実装は TryGetValue・添字・Add・Remove の組み合わせ。保存された表は今の実装で上書きする。

    /// <summary>全行のキー。</summary>
    public virtual IEnumerable<TKey> Keys{get{foreach(var row in this){yield return this.KeyOf(row);}}}

    /// <summary>行のキー。</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public TKey GetKey(TRecord row)=>this.KeyOf(row);

    /// <summary>2つのキーが同じ行を指すか。</summary>
    protected internal virtual bool AreSameKey(TKey first,TKey second)=>EqualityComparer<TKey>.Default.Equals(first,second);

    /// <summary>キーの変更も一つの更新として扱う。重複先または存在しない元では変更しない。</summary>
    public virtual bool Replace(TKey previousKey,TRecord record){
        if(!this.TryGetValue(previousKey,out _)){return false;}
        var next=this.KeyOf(record);
        if(this.AreSameKey(previousKey,next)){this[next]=record;return true;}
        if(this.ContainsKey(next)){return false;}
        _=this.Remove(previousKey);
        if(!this.Add(record)){throw new InvalidOperationException("The replacement key changed during the operation.");}
        return true;
    }

    public virtual bool Update(TKey key,Func<TRecord,TRecord> updater)=>this.UpdateRange([key],updater)!=0;
    internal void PlanUpdates(ExecutionScope resources,IEnumerable<TKey> keys,Func<TRecord,TRecord> updater,IEqualityComparer<TKey> comparer,
        Action<TRecord>? check,global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRecord> original,
        global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRecord> updated){
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(updater);
        using var selected=new BufferedKeys<TKey>(resources,comparer);
        foreach(var key in keys){
            if(!selected.Contains(key)&&this.TryGetValue(key,out var row)){
                selected.Add(key);
                original.Append(row);
            }
        }
        original.Seal();
        using var destinations=new BufferedKeys<TKey>(resources,comparer);
        foreach(var before in original){
            // 検査、副索引、トリガーにも、保存するのと同じ値を渡す
            var row=global::Seamless.Collections.StoredValue<TRecord>.NormalizeStruct(updater(before));
            var destination=this.KeyOf(row);
            if(destinations.Contains(destination)){throw DuplicateKey(destination);}
            destinations.Add(destination);
            check?.Invoke(row);
            updated.Append(row);
        }
        updated.Seal();
        foreach(var row in updated){
            var key=this.KeyOf(row);
            if(!selected.Contains(key)&&this.ContainsKey(key)){throw DuplicateKey(key);}
        }
    }

    internal IEnumerable<TKey> ReplacedKeys(IEnumerable<TRecord> original,IEnumerable<TRecord> updated,IEqualityComparer<TKey> comparer){
        foreach(var (before,after) in original.Zip(updated)){
            var key=this.KeyOf(before);
            if(!comparer.Equals(key,this.KeyOf(after))){yield return key;}
        }
    }

    private static PrimaryKeyViolationException DuplicateKey(TKey key)=>new(key,$"An item with key '{key}' already exists.");

    public virtual MergeResult Merge(TKey key,Func<TKey,TRecord> create,Func<TRecord,TRecord> update){
        ArgumentNullException.ThrowIfNull(create);ArgumentNullException.ThrowIfNull(update);
        if(this.ContainsKey(key)){
            this.Update(key,update);
            return MergeResult.Updated;
        }
        this.Insert(create(key));
        return MergeResult.Added;
    }

    /// <summary>行のキー。保存された表・取引の中の表が持つ。</summary>
    protected internal virtual TKey KeyOf(TRecord row){
        if(this.expression is not null){throw new NotSupportedException("A table expression has no key selector.");}
        throw new NotSupportedException("This table does not define a key selector.");
    }

    /// <summary>other がこの表と同じ表(同じ保存先、取引の中なら同じ取引)を指すか。関係代入で「左辺と同じ表を根に持つ式」を見分ける。</summary>
    protected internal virtual bool RefersToSameTable(Table<TKey,TRecord> other)=>ReferenceEquals(this,other);

    /// <summary>関係代入の入口。表のプロパティの set から呼ぶ。中身を value にするための差分(追加・削除・上書き)だけを書く。</summary>
    internal virtual void Assign(Table<TKey,TRecord> value){
        ArgumentNullException.ThrowIfNull(value);
        if(this.expression is not null){throw this.WriteError();}
        TableAssignment.Apply(this,this,value);
    }

    /// <summary>派生の表が、書き込み先(target)を取引の中の表に替えて関係代入を適用するときに使う。identity は「左辺と同じ表」を見分ける表。</summary>
    internal static void ApplyAssignment(Table<TKey,TRecord> target,Table<TKey,TRecord> identity,Table<TKey,TRecord> value){
        ArgumentNullException.ThrowIfNull(target);ArgumentNullException.ThrowIfNull(identity);ArgumentNullException.ThrowIfNull(value);
        if(target.expression is not null){throw target.WriteError();}
        TableAssignment.Apply(target,identity,value);
    }

    public virtual IEnumerator<TRecord> GetEnumerator(){
        if(this.expression is not null){return this.expression.Evaluate().GetEnumerator();}
        throw new NotSupportedException("This table does not support enumeration.");
    }
    IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();

    private protected Exception WriteError()=>this.expression is not null
        ?new InvalidOperationException("This value is a table expression, not a table, so it cannot be written. Assign the expression to a table property instead.")
        :new NotSupportedException("This table does not support writing.");
}

/// <summary>キーの無い表。行そのものをキーとして扱う。</summary>
[CollectionBuilder(typeof(TableBuilder),nameof(TableBuilder.Create))]
public class Table<TRecord>:Table<TRecord,TRecord> where TRecord:notnull{
    protected Table(){}
    public Table(IEnumerable<TRecord> rows):base(rows){}
    private protected Table(TableExpression<TRecord,TRecord> expression):base(expression){}

    public static implicit operator Table<TRecord>(List<TRecord> rows)=>new(rows);
    public static implicit operator Table<TRecord>(TRecord[] rows)=>new(rows);
    public static implicit operator Table<TRecord>(global::System.Collections.Generic.HashSet<TRecord> rows)=>new(rows);
    public static Table<TRecord> operator +(Table<TRecord> table,IEnumerable<TRecord> rows)=>table.Union(rows);
    public static Table<TRecord> operator -(Table<TRecord> table,IEnumerable<TRecord> rows)=>table.Except(rows);
    public static Table<TRecord> operator &(Table<TRecord> table,IEnumerable<TRecord> rows)=>table.Intersect(rows);

    /// <inheritdoc/>
    public new Table<TRecord> AfterInsert<THandler>(THandler handler) where THandler:Delegate=>this;
    /// <inheritdoc/>
    public new Table<TRecord> AfterUpdate<THandler>(THandler handler) where THandler:Delegate=>this;
    /// <inheritdoc/>
    public new Table<TRecord> AfterDelete<THandler>(THandler handler) where THandler:Delegate=>this;
    /// <inheritdoc/>
    public new Table<TRecord> After<THandler>(TriggerEvent events,THandler handler) where THandler:Delegate=>this;

    public new Table<TRecord> AfterInsert<THandler>(THandler handler,bool enabled) where THandler:Delegate=>this;

    public new Table<TRecord> AfterUpdate<THandler>(THandler handler,bool enabled) where THandler:Delegate=>this;

    public new Table<TRecord> AfterDelete<THandler>(THandler handler,bool enabled) where THandler:Delegate=>this;

    public new Table<TRecord> After<THandler>(TriggerEvent events,THandler handler,bool enabled) where THandler:Delegate=>this;

    public new Table<TRecord> Where(Func<TRecord,bool> predicate){
        ArgumentNullException.ThrowIfNull(predicate);
        return new(new TableExpression<TRecord,TRecord>.Filter(this.AsExpression(),predicate));
    }
    public new Table<TRecord> Union(IEnumerable<TRecord> rows){
        ArgumentNullException.ThrowIfNull(rows);
        return new(new TableExpression<TRecord,TRecord>.Union(this.AsExpression(),rows));
    }
    public new Table<TRecord> Except(IEnumerable<TRecord> rows){
        ArgumentNullException.ThrowIfNull(rows);
        return new(new TableExpression<TRecord,TRecord>.Except(this.AsExpression(),rows));
    }
    public new Table<TRecord> Intersect(IEnumerable<TRecord> rows){
        ArgumentNullException.ThrowIfNull(rows);
        return new(new TableExpression<TRecord,TRecord>.Intersect(this.AsExpression(),rows));
    }

    public override TRecord this[TRecord key]{
        get=>this.TryGetValue(key,out var row)?row:throw new KeyNotFoundException();
        set=>_=this.Update(key,_=>value);
    }
    public override bool TryGetValue(TRecord key,[MaybeNullWhen(false)] out TRecord row){
        // 等しい値でも、保存した形を返す
        if(this.Contains(key)){row=global::Seamless.Collections.StoredValue<TRecord>.Normalize(key);return true;}
        row=default;return false;
    }
    public override bool ContainsKey(TRecord key)=>this.Contains(key);
    protected internal override TRecord KeyOf(TRecord row)=>row;
}

/// <summary>コレクション式(<c>T = [a, b]</c>・<c>T = [..rows]</c>)から表の式を作る。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class TableBuilder{
    public static Table<TKey,TRecord> Create<TKey,TRecord>(ReadOnlySpan<TRecord> rows) where TKey:notnull=>new(rows.ToArray());
    public static Table<TRecord> Create<TRecord>(ReadOnlySpan<TRecord> rows) where TRecord:notnull=>new(rows.ToArray());
}

/// <summary>関係代入の結果で、同じ主キーに中身の違う行が2つ以上残るとき。代入による変更は1行も書かない。</summary>
public sealed class PrimaryKeyViolationException(object key,string message):InvalidOperationException(message){
    public object Key{get;}=key;
}

internal sealed class BufferedKeys<TKey>(ExecutionScope resources,IEqualityComparer<TKey> comparer,long? maximumRetainedBytes):IDisposable where TKey:notnull{
    internal BufferedKeys(ExecutionScope resources,IEqualityComparer<TKey> comparer):this(resources,comparer,null){}
    private HashSet<TKey>? keys=new(comparer);
    private readonly ResourceReservation memory=resources.Budget.ReserveMemory(0);
    private readonly bool canSpill=resources.Budget.TemporaryStorageLimitBytes!=0&&resources.Codecs.CanEncode<TKey>();
    private global::Seamless.Linq.DiskLookup<TKey,global::Seamless.Linq.NoElement>? disk;

    internal bool Contains(TKey key)=>this.disk?.ContainsKey(key)??this.keys!.Contains(key);
    internal void Add(TKey key){
        if(this.disk is not null){this.disk.Add(key,default);return;}
        var bytes=checked(this.memory.Bytes+96+Unsafe.SizeOf<TKey>());
        if(this.canSpill&&RuntimeHelpers.IsReferenceOrContainsReferences<TKey>()){
            bytes=checked(bytes+4L*resources.Codecs.Get<TKey>().GetEncodedLength(key));
        }
        if(this.canSpill&&(bytes>(maximumRetainedBytes??Math.Max(1,resources.Budget.MemoryLimitBytes/4))||!this.memory.TryResize(bytes))){
            this.disk=new(resources,comparer);
            foreach(var existing in this.keys!){this.disk.Add(existing,default);}
            this.keys=null;
            this.memory.Resize(0);
            this.disk.Add(key,default);
            return;
        }
        if(!this.canSpill){this.memory.Resize(bytes);}
        this.keys!.Add(key);
    }
    public void Dispose(){try{this.disk?.Dispose();}finally{this.keys=null;this.memory.Dispose();}}
}
