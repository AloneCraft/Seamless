using System;
using System.Collections.Generic;
using System.IO;
using Seamless.Execution;

namespace Seamless.Transactions.Collections;

public sealed partial class TransactionChangeSet<TKey,TRecord> where TKey:notnull{
    private TransactionChangeMap<ReadOnlyMemory<byte>,EncodedEntry>? encodedChanges;
    internal bool UsesEncodedRecords{get;}
    private readonly record struct EncodedEntry(OwnedBuffer Key,OwnedBuffer Change):ITransactionChangeValue{
        public long KeyBytes=>this.Key.MemoryBytes;
        public long ChangeBytes=>this.Change.MemoryBytes;
        public void DisposeKey()=>this.Key.Dispose();
        public void DisposeChange()=>this.Change.Dispose();
    }
    /// <summary>行と、戻すために残した値を管理する分。バッファは自分で予約を持つ。</summary>
    private static long EncodedMetadata(int count,int retained)=>checked(256L+count*384L+retained*128L);

    private sealed class EncodedKeyComparer:IEqualityComparer<ReadOnlyMemory<byte>>{
        internal static readonly EncodedKeyComparer Instance=new();
        public bool Equals(ReadOnlyMemory<byte> first,ReadOnlyMemory<byte> second)=>first.Span.SequenceEqual(second.Span);
        public int GetHashCode(ReadOnlyMemory<byte> value){var hash=new HashCode();hash.AddBytes(value.Span);return hash.ToHashCode();}
    }

    private bool TryReadEncoded(TKey key,out TransactionChange<TRecord> change){
        using var encodedKey=this.resources.Encode(key);
        if(this.spill is{} spilled){
            if(!spilled.TryGet(encodedKey.Memory.Span,out var offset)){change=default;return false;}
            change=this.ReadChange(offset);return true;
        }
        var index=this.encodedChanges!.IndexOf(encodedKey.Memory);
        if(index<0){change=default;return false;}
        change=this.Decode(this.encodedChanges.At(index).Value.Change.Memory.Span);return true;
    }

    private void SetEncoded(TKey key,TransactionChange<TRecord> change){
        var encodedKey=this.resources.Encode(key);OwnedBuffer? encodedChange=null;var retained=false;
        try{encodedChange=this.Encode(change);retained=this.StoreEncoded(encodedKey,encodedChange);}
        finally{if(!retained){encodedChange?.Dispose();encodedKey.Dispose();}}
    }

    /// <summary>true の場合はバッファの所有を引き取る。上書きでは保存済みのキーを維持する。</summary>
    private bool StoreEncoded(OwnedBuffer key,OwnedBuffer change){
        if(this.spill is{} spilled){spilled.Set(key.Memory.Span,change.Memory.Span);return false;}
        var changes=this.encodedChanges!;
        var index=changes.IndexOf(key.Memory);
        var count=changes.Count;var retained=changes.RetainedCount;
        var payload=checked(changes.Bytes+change.MemoryBytes);
        // 保存点のために残す値は、上書きの後もメモリーに居るので引かない。
        if(index<0){count=checked(count+1);payload=checked(payload+key.MemoryBytes);}
        else if(changes.MustRetain(index)){retained=checked(retained+1);}
        else{payload-=changes.At(index).Value.ChangeBytes;}
        var metadata=checked(this.undoPoints.Count*UndoPointBytes+EncodedMetadata(count,retained));
        if(checked(metadata+payload)>this.memoryLimit){this.Spill();this.spill!.Set(key.Memory.Span,change.Memory.Span);return false;}
        var before=this.memory.Bytes;
        try{this.memory.Resize(metadata);}
        catch(ResourceLimitException){this.Spill();this.spill!.Set(key.Memory.Span,change.Memory.Span);return false;}
        try{
            if(index<0){changes.Add(key.Memory,new(key,change));}
            else{changes.Overwrite(index,new(changes.At(index).Value.Key,change));}
        }catch{this.memory.Resize(before);throw;}
        if(index>=0){key.Dispose();}
        return true;
    }

    private TransactionChangeSet<TKey,TRecord> SnapshotEncoded(){
        var snapshot=new TransactionChangeSet<TKey,TRecord>(this.resources,this.memoryLimit);
        try{
            foreach(var entry in this.EncodedEntries()){
                var key=this.resources.Rent(entry.Key.Memory.Length);OwnedBuffer? change=null;var retained=false;
                try{
                    entry.Key.Memory.Span.CopyTo(key.Memory.Span);change=this.resources.Rent(entry.Change.Memory.Length);
                    entry.Change.Memory.Span.CopyTo(change.Memory.Span);retained=snapshot.StoreEncoded(key,change);
                }finally{if(!retained){change?.Dispose();key.Dispose();}}
            }
            return snapshot;
        }catch{snapshot.Dispose();throw;}
    }

    private IEnumerable<EncodedEntry> EncodedEntries(){
        var rewinds=this.rewinds;
        var index=0;
        if(this.encodedChanges is{} changes){
            var count=changes.Count;
            while(this.encodedChanges is not null){
                if(index==count){yield break;}
                yield return changes.At(index++).Value;
                this.CheckEnumeration(rewinds,count);
            }
        }
        foreach(var entry in this.spill!.Entries(index)){
            yield return new(entry.Key,entry.Change);
            this.CheckEnumeration(rewinds,null);
        }
    }

    private IEnumerable<KeyValuePair<TKey,TransactionChange<TRecord>>> EnumerateEncodedValues(){
        foreach(var entry in this.EncodedEntries()){
            using var key=this.resources.DecodeOwned<TKey>(entry.Key.Memory.Span);
            using var row=this.DecodeOwnedChange(entry.Change);
            var change=new TransactionChange<TRecord>(true,default!);if(row is not null){change=new(false,row.Value);}
            yield return new(key.Value,change);
        }
    }

    private OwnedValue<TRecord>? DecodeOwnedChange(OwnedBuffer buffer){
        var bytes=buffer.Memory.Span;
        if(bytes.Length==0){throw new InvalidDataException("The transaction spill store contains an empty change.");}
        if(bytes[0]!=0){return null;}
        return this.resources.DecodeOwned<TRecord>(bytes[1..]);
    }

    private void ReleaseEncodedMemory(){
        this.encodedChanges?.Clear();
        this.encodedChanges=null;
    }
}
