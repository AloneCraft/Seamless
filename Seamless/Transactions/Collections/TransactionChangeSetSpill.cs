using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using Seamless.Execution;
namespace Seamless.Transactions.Collections;
internal sealed class TransactionChangeSetSpill:IDisposable{
    private const int HeaderSize=16,SlotSize=16;
    private const ulong InitialHash=14695981039346656037;
    private readonly ExecutionScope scope;
    private readonly TemporaryFile data,index;
    private int capacity=256,count;
    private long indexStart;
    private bool faulted;
    private readonly record struct Slot(ulong Hash,long Address);
    private readonly record struct Header(int KeyLength,int ValueLength,long Previous){
        internal int Size=>checked(HeaderSize+this.KeyLength+this.ValueLength+sizeof(int));
    }
    internal TransactionChangeSetSpill(ExecutionScope scope){
        this.scope=scope;
        this.data=scope.CreateTemporaryFile();
        try{
            this.index=scope.CreateTemporaryFile();
            try{this.index.SetLength(this.capacity*SlotSize);}catch{this.index.Dispose();throw;}
        }catch{this.data.Dispose();throw;}
    }
    internal long Position{get{this.Check();return this.data.Length;}}
    internal int Count=>this.count;
    private void Check(){if(this.faulted){throw new InvalidOperationException("The transaction spill is faulted.");}}
    private static ulong Hash(ReadOnlySpan<byte> key,ulong hash=InitialHash){
        foreach(var value in key){hash=unchecked((hash^value)*1099511628211);}
        return hash;
    }
    private ulong ReadKeyHash(int length){
        Span<byte> buffer=stackalloc byte[256];
        var hash=InitialHash;
        while(length>0){
            var size=Math.Min(length,buffer.Length);
            this.data.ReadExactly(buffer[..size]);hash=Hash(buffer[..size],hash);length-=size;
        }
        return hash;
    }
    private Slot ReadSlot(long start,int position){
        Span<byte> bytes=stackalloc byte[SlotSize];
        this.index.Position=start+(long)position*SlotSize;this.index.ReadExactly(bytes);
        return new(BinaryPrimitives.ReadUInt64LittleEndian(bytes),BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]));
    }
    private void WriteSlot(int position,Slot slot){
        Span<byte> bytes=stackalloc byte[SlotSize];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes,slot.Hash);BinaryPrimitives.WriteInt64LittleEndian(bytes[8..],slot.Address);
        this.index.Position=this.indexStart+(long)position*SlotSize;this.index.Write(bytes);
    }
    private Header ReadHeader(long offset){
        Span<byte> bytes=stackalloc byte[HeaderSize];
        this.data.Position=offset;this.data.ReadExactly(bytes);
        var header=new Header(BinaryPrimitives.ReadInt32LittleEndian(bytes),BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]),BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]));
        if(header.KeyLength<0||header.ValueLength<=0||header.Size>this.data.Length-offset){
            throw new InvalidDataException("Invalid transaction spill record length.");
        }
        return header;
    }
    private bool KeyEquals(long offset,ReadOnlySpan<byte> key){
        if(this.ReadHeader(offset).KeyLength!=key.Length){return false;}
        Span<byte> bytes=stackalloc byte[256];
        while(!key.IsEmpty){
            var size=Math.Min(key.Length,bytes.Length);this.data.ReadExactly(bytes[..size]);
            if(!key[..size].SequenceEqual(bytes[..size])){return false;}
            key=key[size..];
        }
        return true;
    }
    private int Find(ulong hash,ReadOnlySpan<byte> key,out Slot slot){
        var mask=this.capacity-1;
        var position=(int)(hash&(ulong)mask);
        while(true){
            slot=this.ReadSlot(this.indexStart,position);
            if(slot.Address==0||(hash==slot.Hash&&this.KeyEquals(slot.Address-1,key))){return position;}
            position=(position+1)&mask;
        }
    }
    private int FindAddress(ulong hash,long address){
        var mask=this.capacity-1;
        for(var position=(int)(hash&(ulong)mask);;position=(position+1)&mask){
            var slot=this.ReadSlot(this.indexStart,position);
            if(slot.Address==0){throw new InvalidDataException("Transaction spill index is out of sequence.");}
            if(slot.Address==address&&slot.Hash==hash){return position;}
        }
    }
    private void InsertKnown(Slot slot){
        var mask=this.capacity-1;
        var position=(int)(slot.Hash&(ulong)mask);
        while(this.ReadSlot(this.indexStart,position).Address!=0){position=(position+1)&mask;}
        this.WriteSlot(position,slot);
    }
    private void Grow(){
        var previousStart=this.indexStart;var previousCapacity=this.capacity;
        var nextCapacity=checked(previousCapacity*2);var nextStart=this.index.Length;
        this.index.SetLength(checked(nextStart+(long)nextCapacity*SlotSize));
        this.indexStart=nextStart;this.capacity=nextCapacity;
        try{
            for(var i=0;i<previousCapacity;i++){
                var slot=this.ReadSlot(previousStart,i);
                if(slot.Address!=0){this.InsertKnown(slot);}
            }
        }catch{
            this.indexStart=previousStart;this.capacity=previousCapacity;
            this.index.SetLength(nextStart);throw;
        }
    }
    internal bool TryGet(ReadOnlySpan<byte> key,out long offset){
        this.Check();
        this.Find(Hash(key),key,out var slot);
        offset=slot.Address-1;return offset>=0;
    }
    internal void Set(ReadOnlySpan<byte> key,ReadOnlySpan<byte> change){
        this.Check();
        var hash=Hash(key);
        var position=this.Find(hash,key,out var previous);
        if(previous.Address==0&&this.count>=this.capacity/2){
            this.Grow();position=this.Find(hash,key,out previous);
        }
        var end=this.data.Length;
        var header=new Header(key.Length,change.Length,previous.Address);
        Span<byte> bytes=stackalloc byte[HeaderSize];
        BinaryPrimitives.WriteInt32LittleEndian(bytes,key.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[4..],change.Length);
        BinaryPrimitives.WriteInt64LittleEndian(bytes[8..],previous.Address);
        try{
            this.data.SetLength(checked(end+header.Size));
            this.data.Position=end;this.data.Write(bytes);this.data.Write(key);this.data.Write(change);
            BinaryPrimitives.WriteInt32LittleEndian(bytes,header.Size);this.data.Write(bytes[..sizeof(int)]);
        }catch{
            try{this.data.SetLength(end);}catch{this.faulted=true;throw;}
            throw;
        }
        try{this.WriteSlot(position,new(hash,end+1));}catch{this.faulted=true;throw;}
        if(previous.Address==0){this.count++;}
    }
    internal OwnedBuffer ReadValue(long offset){
        this.Check();var header=this.ReadHeader(offset);
        this.data.Position=offset+HeaderSize+header.KeyLength;
        var value=this.scope.Rent(header.ValueLength);
        try{this.data.ReadExactly(value.Memory.Span);return value;}catch{value.Dispose();throw;}
    }
    internal IEnumerable<(OwnedBuffer Key,OwnedBuffer Change)> Entries(int skip=0){
        var end=this.Position;
        for(long offset=0;offset<end;){
            this.Check();var header=this.ReadHeader(offset);offset+=header.Size;
            if(header.Previous!=0){continue;}
            if(skip>0){skip--;continue;}
            using var key=this.scope.Rent(header.KeyLength);this.data.ReadExactly(key.Memory.Span);
            if(!this.TryGet(key.Memory.Span,out var address)){throw new InvalidDataException("Missing transaction spill key.");}
            using var change=this.ReadValue(address);yield return(key,change);
        }
    }
    internal void Rewind(long end){
        this.Check();
        if(end<0||end>this.data.Length){throw new InvalidOperationException("Invalid transaction spill position.");}
        Span<byte> footer=stackalloc byte[sizeof(int)];
        try{
            for(var cursor=this.data.Length;cursor>end;){
                this.data.Position=cursor-sizeof(int);this.data.ReadExactly(footer);
                var size=BinaryPrimitives.ReadInt32LittleEndian(footer);
                if(size<HeaderSize+sizeof(int)||size>cursor-end){throw new InvalidDataException("Invalid transaction spill trailer.");}
                cursor-=size;
                var header=this.ReadHeader(cursor);
                if(header.Size!=size){throw new InvalidDataException("Transaction spill record and trailer disagree.");}
                // このレコードが最新なので、ハッシュの衝突もレコード位置で区別できる。
                // 取り消しは共有メモリ予算を使い切っていても実行できる。
                var hash=this.ReadKeyHash(header.KeyLength);
                var position=this.FindAddress(hash,cursor+1);
                if(header.Previous!=0){this.WriteSlot(position,new(hash,header.Previous));}
                else{this.RemoveSlot(position);this.count--;}
            }
            this.data.SetLength(end);
        }catch{this.faulted=true;throw;}
    }
    private void RemoveSlot(int position){
        this.WriteSlot(position,default);
        var mask=this.capacity-1;
        for(var next=(position+1)&mask;;next=(next+1)&mask){
            var slot=this.ReadSlot(this.indexStart,next);
            if(slot.Address==0){return;}
            this.WriteSlot(next,default);this.InsertKnown(slot);
        }
    }
    public void Dispose(){try{this.index.Dispose();}finally{this.data.Dispose();}}
}
