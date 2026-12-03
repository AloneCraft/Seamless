using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;

namespace Seamless.Database;

/// <summary>1回の書き込み操作で変わった行。トリガーの実行中に列挙できる。</summary>
public sealed class RowChanges<TRow>{
    internal RowChanges(IReadOnlyList<TRow> inserted):this(inserted,[]){ }
    internal RowChanges(IReadOnlyList<TRow> inserted,IReadOnlyList<TRow> deleted){
        this.Inserted=inserted;
        this.Deleted=deleted;
    }

    internal static Action<RowChanges<TRow>>? ScopeEachInvocation(Action<RowChanges<TRow>>? callbacks){
        if(callbacks is null){return null;}
        var handlers=callbacks.GetInvocationList();
        return changes=>{
            foreach(Action<RowChanges<TRow>> handler in handlers){
                using var invocation=new Invocation(changes);
                handler(new RowChanges<TRow>(new TransitionRows(invocation,true),new TransitionRows(invocation,false)));
            }
        };
    }

    private sealed class Invocation(RowChanges<TRow> changes):IDisposable{
        private readonly object gate=new();
        private RowChanges<TRow>? changes=changes;
        private HashSet<TransitionEnumerator>? readers;

        internal IReadOnlyList<TRow> GetRows(bool inserted){
            var current=Volatile.Read(ref this.changes);
            ObjectDisposedException.ThrowIf(current is null,this);
            return inserted?current.Inserted:current.Deleted;
        }

        internal TransitionEnumerator Open(bool inserted){
            lock(this.gate){
                var reader=new TransitionEnumerator(this,this.GetRows(inserted).GetEnumerator());
                (this.readers??=[]).Add(reader);
                return reader;
            }
        }

        internal void Close(TransitionEnumerator reader){
            lock(this.gate){this.readers?.Remove(reader);}
            reader.DisposeSource();
        }

        internal void Check()=>ObjectDisposedException.ThrowIf(Volatile.Read(ref this.changes) is null,this);

        public void Dispose(){
            HashSet<TransitionEnumerator>? open;
            lock(this.gate){
                Volatile.Write(ref this.changes,null);
                open=this.readers;
                this.readers=null;
            }
            if(open is null){return;}
            foreach(var reader in open){reader.DisposeSource();}
        }
    }

    private sealed class TransitionRows(Invocation invocation,bool inserted):IReadOnlyList<TRow>{
        public int Count=>invocation.GetRows(inserted).Count;
        public TRow this[int index]=>invocation.GetRows(inserted)[index];
        public IEnumerator<TRow> GetEnumerator()=>invocation.Open(inserted);
        IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();
    }

    private sealed class TransitionEnumerator(Invocation invocation,IEnumerator<TRow> source):IEnumerator<TRow>{
        private IEnumerator<TRow>? source=source;

        public TRow Current=>this.GetSource().Current;
        object? IEnumerator.Current=>this.Current;
        public bool MoveNext()=>this.GetSource().MoveNext();
        public void Reset()=>this.GetSource().Reset();
        public void Dispose()=>invocation.Close(this);
        internal void DisposeSource()=>Interlocked.Exchange(ref this.source,null)?.Dispose();

        private IEnumerator<TRow> GetSource(){
            invocation.Check();
            var current=Volatile.Read(ref this.source);
            ObjectDisposedException.ThrowIf(current is null,this);
            return current;
        }
    }

    public IReadOnlyList<TRow> Inserted{get;}
    public IReadOnlyList<TRow> Deleted{get;}
}

/// <summary>列の省略と明示値を区別する、生成された追加メソッドの引数。</summary>
public readonly struct InsertValue<T>{
    private readonly T value;
    public InsertValue(T value){this.value=value;this.IsSpecified=true;}
    public bool IsSpecified{get;}
    public T Value=>this.IsSpecified?this.value:throw new global::System.InvalidOperationException("The column was omitted.");
    public static implicit operator InsertValue<T>(T value)=>new(value);
}

