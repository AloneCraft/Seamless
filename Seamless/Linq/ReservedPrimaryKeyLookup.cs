using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Numerics;
using System.Runtime.CompilerServices;
using Seamless.Execution;

namespace Seamless.Linq;

/// <summary>確定上限を持つ一意キー結合の、拡張を伴わない予約付き探索表。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ReservedPrimaryKeyLookup<TKey,TRecord>:IDisposable where TKey:notnull{
    private const long ArrayReservationOverhead=32;
    private const long LookupReservationOverhead=128;
    private readonly Func<TRecord,TKey> keyOf;
    private readonly EqualityComparer<TKey> comparer=EqualityComparer<TKey>.Default;
    private ResourceReservation? reservation;
    private int[] buckets;
    private TKey[] keys;
    private TRecord[] records;
    private int count;

    private ReservedPrimaryKeyLookup(Func<TRecord,TKey> keyOf,int recordLimit,int capacity,ResourceReservation reservation){
        this.keyOf=keyOf;
        this.buckets=new int[capacity];
        this.keys=new TKey[recordLimit];
        this.records=new TRecord[recordLimit];
        this.reservation=reservation;
    }

    internal static ReservedPrimaryKeyLookup<TKey,TRecord>? TryCreate(Func<TRecord,TKey> keyOf,long upperRows,
        ResourceBudget budget,out bool denied){
        denied=false;
        // 行またはキーが別のヒープ領域を保持する型では、この式で予約量を証明できない。
        if(RuntimeHelpers.IsReferenceOrContainsReferences<TKey>()||RuntimeHelpers.IsReferenceOrContainsReferences<TRecord>()
            ||upperRows<0||upperRows>Array.MaxLength/2){
            return null;
        }
        var capacity=BitOperations.RoundUpToPowerOf2((uint)Math.Max(2,2*upperRows));
        if(capacity==0||capacity>Array.MaxLength){return null;}
        var bytes=checked(LookupReservationOverhead+3*ArrayReservationOverhead+sizeof(int)*(long)capacity+
            upperRows*((long)Unsafe.SizeOf<TKey>()+Unsafe.SizeOf<TRecord>()));
        ResourceReservation reservation;
        try{reservation=budget.ReserveMemory(bytes);}
        catch(ResourceLimitException error)when(error.Kind==ResourceLimitKind.Memory){denied=true;return null;}
        try{return new(keyOf,(int)upperRows,(int)capacity,reservation);}
        catch{reservation.Dispose();throw;}
    }

    internal long ReservedBytes=>this.reservation?.Bytes??0;
    internal long ArrayPayloadBytes=>(long)this.buckets.Length*sizeof(int)+
        (long)this.keys.Length*Unsafe.SizeOf<TKey>()+(long)this.records.Length*Unsafe.SizeOf<TRecord>();

    public void Add(TRecord record){
        ObjectDisposedException.ThrowIf(this.reservation is null,this);
        if(this.count==this.records.Length){throw new InvalidOperationException("The join input exceeded its proven row bound.");}
        var key=this.keyOf(record);
        var slot=this.FindSlot(key,out var existing);
        if(existing!=0){throw new InvalidOperationException("A proven unique join key appeared twice.");}
        this.keys[this.count]=key;
        this.records[this.count]=record;
        this.buckets[slot]=++this.count;
    }

    public bool TryGetValue(TKey key,out TRecord record){
        ObjectDisposedException.ThrowIf(this.reservation is null,this);
        this.FindSlot(key,out var existing);
        if(existing==0){record=default!;return false;}
        record=this.records[existing-1];
        return true;
    }

    private int FindSlot(TKey key,out int existing){
        var mask=this.buckets.Length-1;
        // 複合の混合で、キーの下位ビットだけが等しい値にも分散を持たせる。
        var hash=unchecked((uint)this.comparer.GetHashCode(key));
        hash^=hash>>16;
        hash=unchecked(hash*0x7feb352dU);
        hash^=hash>>15;
        var slot=(int)(hash&(uint)mask);
        while(true){
            existing=this.buckets[slot];
            if(existing==0||this.comparer.Equals(this.keys[existing-1],key)){return slot;}
            slot=(slot+1)&mask;
        }
    }

    public void Dispose(){
        var held=this.reservation;
        this.reservation=null;
        this.buckets=[];
        this.keys=[];
        this.records=[];
        held?.Dispose();
    }
}
