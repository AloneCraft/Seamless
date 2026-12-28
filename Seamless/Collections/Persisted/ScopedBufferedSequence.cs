using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Seamless.Execution;

namespace Seamless.Collections.Persisted;

internal sealed class ScopedBufferedSequence<T>:IReadOnlyList<T>,IDisposable{
    private readonly ExecutionScope scope;
    private readonly ResourceReservation memory;
    private readonly global::Seamless.Execution.Codecs.IAdapter<T>? codec;
    private readonly bool canSpill;
    private List<T>? rows=[];
    private ScopedStoredSequence<T>? disk;
    private bool disposed;

    internal ScopedBufferedSequence(ExecutionScope scope){
        this.scope=scope;
        this.codec=scope.Codecs.CanEncode<T>()?scope.Codecs.GetOriginal<T>():null;
        this.canSpill=scope.Budget.TemporaryStorageLimitBytes!=0&&this.codec is not null;
        this.memory=scope.Budget.ReserveMemory(0);
    }

    internal long LongCount{get{this.Check();return this.disk?.LongCount??this.rows!.Count;}}
    public int Count=>checked((int)this.LongCount);
    public T this[int index]{
        get{
            this.Check();
            if(index<0||index>=this.LongCount){throw new ArgumentOutOfRangeException(nameof(index));}
            return this.rows is{} rows?this.Copy(rows[index]):global::System.Linq.Enumerable.ElementAt(this.disk!,index);
        }
    }
    internal void Append(T row){
        this.Check();
        var retained=64L+Unsafe.SizeOf<T>();
        if(this.disk is null&&this.codec is{} codec){
            retained=checked(retained+(codec is global::Seamless.Execution.Codecs.IOwnedAdapter<T> owned?owned.GetRetainedSize(row):4L*codec.GetEncodedLength(row)));
        }
        this.Append(row,retained);
    }

    internal void Append(T row,long retainedBytes){
        this.Check();
        if(this.disk is not null){this.disk.Append(row);return;}
        var previous=this.memory.Bytes;
        var required=checked(previous+retainedBytes);
        if(!this.canSpill){
            this.memory.Resize(required);
        }else if(required>Math.Max(1,this.scope.Budget.MemoryLimitBytes/3)||!this.memory.TryResize(required)){
            this.Spill(row);
            return;
        }
        T copy;
        try{copy=this.Copy(row);}
        catch(ResourceLimitException error)when(this.canSpill&&error.Kind==ResourceLimitKind.Memory){
            // 保持量の予約が通っても、複製時には途中の符号化バッファーや復元用の領域が要る。
            this.memory.Resize(previous);
            this.Spill(row);
            return;
        }catch{
            this.memory.Resize(previous);
            throw;
        }
        this.rows!.Add(copy);
    }

    private void Spill(T row){
        var disk=new ScopedStoredSequence<T>(this.scope);
        try{
            foreach(var previous in this.rows!){disk.Append(previous);}
            disk.Append(row);
        }catch{disk.Dispose();throw;}
        this.disk=disk;
        this.rows=null;
        this.memory.Resize(0);
    }

    internal void Seal(){this.Check();this.disk?.Seal();}
    public IEnumerator<T> GetEnumerator()=>this.Read().GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();

    private IEnumerable<T> Read(){
        this.Check();
        IEnumerable<T> source=this.disk is{} stored?stored:this.rows!;
        using var rows=source.GetEnumerator();
        while(true){
            this.Check();
            if(!rows.MoveNext()){yield break;}
            yield return this.disk is null?this.Copy(rows.Current):rows.Current;
        }
    }

    private void Check(){ObjectDisposedException.ThrowIf(this.disposed,this);this.scope.ThrowIfUnavailable();}

    private T Copy(T row){
        if(this.codec is null||!RuntimeHelpers.IsReferenceOrContainsReferences<T>()){return row;}
        using var encoded=this.scope.Encode(row,this.codec);
        return this.codec.Decode(encoded.Memory.Span);
    }

    public void Dispose(){
        if(this.disposed){return;}
        this.disposed=true;
        try{this.disk?.Dispose();}
        finally{this.rows=null;this.memory.Dispose();}
    }
}
