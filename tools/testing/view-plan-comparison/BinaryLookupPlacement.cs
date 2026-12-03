using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using Seamless.Execution;

// 同じ固定幅のソート済み索引を使う配置対照。入力の整列費は呼び出し側で計る。
internal sealed class BinaryLookupPlacement:IDisposable {
    internal readonly record struct Row(int Key,int Value);
    private const int RowBytes=2*sizeof(int);
    private readonly ExecutionScope scope;
    private readonly int count;
    private TemporaryFile? file;
    private byte[]? buffer;
    private ResourceReservation? memory;
    private bool disposed;

    internal BinaryLookupPlacement(ExecutionScope scope,IReadOnlyList<Row> rows,bool onDisk){
        this.scope=scope;
        this.count=rows.Count;
        try{
            if(onDisk){this.file=scope.CreateTemporaryFile();}
            else{
                this.memory=scope.Budget.ReserveMemory(ReservationBytes(rows.Count));
                this.buffer=new byte[checked(rows.Count*RowBytes)];
            }
            using var staging=onDisk&&rows.Count>0?scope.Rent((int)Math.Min(8192L,(long)rows.Count*RowBytes)):null;
            var pending=staging is null?Span<byte>.Empty:staging.Memory.Span;
            var used=0;
            Span<byte> record=stackalloc byte[RowBytes];
            for(var i=0;i<rows.Count;i++){
                scope.ThrowIfUnavailable();
                var row=rows[i];
                if(i>0&&rows[i-1].Key>row.Key){throw new ArgumentException("Lookup rows must be sorted by key.",nameof(rows));}
                BinaryPrimitives.WriteInt32LittleEndian(record,row.Key);
                BinaryPrimitives.WriteInt32LittleEndian(record[sizeof(int)..],row.Value);
                if(this.file is {} destination){
                    record.CopyTo(pending[used..]);
                    used+=RowBytes;
                    if(used==pending.Length){destination.Write(pending);used=0;}
                }
                else{record.CopyTo(this.buffer.AsSpan(i*RowBytes,RowBytes));}
            }
            if(used!=0){this.file!.Write(pending[..used]);}
            scope.Own(this);
        }catch{this.Dispose();throw;}
    }

    internal bool TryPromote(){
        this.Check();
        if(this.file is not {} source){return false;}
        ResourceReservation destinationReservation;
        try{destinationReservation=this.scope.Budget.ReserveMemory(ReservationBytes(this.count));}
        catch(ResourceLimitException error) when(error.Kind==ResourceLimitKind.Memory){return false;}
        try{
            var destination=new byte[checked(this.count*RowBytes)];
            source.Position=0;
            source.ReadExactly(destination);
            this.scope.ThrowIfUnavailable();
            this.buffer=destination;
            this.memory=destinationReservation;
        }catch{destinationReservation.Dispose();throw;}
        this.file=null;
        source.Dispose();
        return true;
    }

    internal int VisitMatches(int? key,Action<int> consume){
        this.Check();
        if(key is not {} target){return 0;}
        var first=this.LowerBound(target);
        var matches=0;
        for(var i=first;i<this.count;i++){
            var row=this.Read(i);
            if(row.Key!=target){break;}
            consume(row.Value);
            matches++;
        }
        return matches;
    }

    private int LowerBound(int target){
        var low=0;
        var high=this.count;
        while(low<high){
            var middle=low+(high-low)/2;
            if(this.Read(middle).Key<target){low=middle+1;}
            else{high=middle;}
        }
        return low;
    }

    private Row Read(int index){
        this.Check();
        if(this.buffer is {} data){return Decode(data.AsSpan(index*RowBytes,RowBytes));}
        Span<byte> record=stackalloc byte[RowBytes];
        this.file!.Position=(long)index*RowBytes;
        this.file.ReadExactly(record);
        return Decode(record);
    }

    private static Row Decode(ReadOnlySpan<byte> record)=>new(
        BinaryPrimitives.ReadInt32LittleEndian(record),BinaryPrimitives.ReadInt32LittleEndian(record[sizeof(int)..]));
    private static long ReservationBytes(int rows)=>checked((long)rows*RowBytes+24);
    private void Check(){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        this.scope.ThrowIfUnavailable();
    }

    public void Dispose(){
        if(this.disposed){return;}
        this.disposed=true;
        try{this.file?.Dispose();}
        finally{this.buffer=null;this.memory?.Dispose();this.scope.Release(this);}
    }
}
