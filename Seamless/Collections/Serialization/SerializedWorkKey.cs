using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;

namespace Seamless.Collections;

internal enum SerializedWorkKeyKind{
    None,
    Int32,
    OrdinalString,
}

/// <summary>比較が終わるまでだけ保存キーを借りる。文字列は UTF-16 コード単位で比較する。</summary>
internal readonly ref struct SerializedWorkKey{
    private const int StackCharacters=256;
    private readonly ReadOnlySpan<byte> utf8;
    private readonly ReadOnlySpan<char> utf16;
    private readonly int units;
    private readonly bool isNull;
    private readonly bool isInteger;
    private readonly int integer;

    private SerializedWorkKey(int integer){
        this.isInteger=true;
        this.integer=integer;
    }
    private SerializedWorkKey(ReadOnlySpan<char> utf16,bool isNull){
        this.utf16=utf16;
        this.isNull=isNull;
    }
    private SerializedWorkKey(ReadOnlySpan<byte> utf8,int units){
        this.utf8=utf8;
        this.units=units;
    }

    internal static SerializedWorkKey FromString(string? value)=>new(value.AsSpan(),value is null);
    internal static SerializedWorkKey FromInt32(int value)=>new(value);

    internal static bool TryReadMemoryPack(ReadOnlySpan<byte> source,SerializedWorkKeyKind kind,bool prefix,out SerializedWorkKey key){
        key=default;
        if(!BitConverter.IsLittleEndian||source.Length<4){return false;}
        var length=BinaryPrimitives.ReadInt32LittleEndian(source);
        if(kind==SerializedWorkKeyKind.Int32){
            if(!prefix&&source.Length!=4){return false;}
            key=new(length);
            return true;
        }
        if(kind!=SerializedWorkKeyKind.OrdinalString){return false;}
        source=source[4..];
        if(length is -1 or 0){
            if(!prefix&&!source.IsEmpty){return false;}
            key=new(default(ReadOnlySpan<char>),length==-1);
            return true;
        }
        if(length>0){return TryReadUtf16(source,length,prefix,out key);}
        var bytes=~length;
        if(source.Length<4||bytes>source.Length-4||!prefix&&bytes!=source.Length-4){return false;}
        var chars=BinaryPrimitives.ReadInt32LittleEndian(source);
        if(chars<=0||chars>bytes){return false;}
        key=new(source.Slice(4,bytes),chars);
        return true;
    }

    internal static bool TryReadCanonical(ReadOnlySpan<byte> source,ReadOnlySpan<byte> header,SerializedWorkKeyKind kind,out SerializedWorkKey key){
        key=default;
        if(!BitConverter.IsLittleEndian||!source.StartsWith(header)||source.Length<=header.Length){return false;}
        source=source[header.Length..];
        if(source[0]==0&&source.Length==1&&kind==SerializedWorkKeyKind.OrdinalString){
            key=FromString(null);
            return true;
        }
        if(source.Length<5||source[0]!=1){return false;}
        int value=BinaryPrimitives.ReadInt32LittleEndian(source[1..]);
        if(kind==SerializedWorkKeyKind.OrdinalString){return TryReadUtf16(source[5..],value,false,out key);}
        if(kind!=SerializedWorkKeyKind.Int32||source.Length!=5){return false;}
        key=new(value);
        return true;
    }

    private static bool TryReadUtf16(ReadOnlySpan<byte> bytes,int count,bool prefix,out SerializedWorkKey key){
        key=default;
        if(count<0||count>bytes.Length/2||!prefix&&count*2!=bytes.Length){return false;}
        key=new(MemoryMarshal.Cast<byte,char>(bytes[..(count*2)]),false);
        return true;
    }

    internal bool TryCompare(SerializedWorkKey other,out int result){
        if(this.isInteger){
            result=this.integer.CompareTo(other.integer);
            return true;
        }
        result=0;
        if(this.utf8.IsEmpty&&other.utf8.IsEmpty){
            result=CompareText(this.isNull,this.utf16,other.isNull,other.utf16);
            return true;
        }
        if(!this.utf8.IsEmpty&&!other.utf8.IsEmpty&&this.units==this.utf8.Length&&other.units==other.utf8.Length
            &&Ascii.IsValid(this.utf8)&&Ascii.IsValid(other.utf8)){
            result=this.utf8.SequenceCompareTo(other.utf8);
            return true;
        }
        if(this.units>StackCharacters||other.units>StackCharacters){return false;}
        Span<char> left=stackalloc char[this.units];
        Span<char> right=stackalloc char[other.units];
        if(!this.TryDecodeUtf8(left)||!other.TryDecodeUtf8(right)){return false;}
        result=CompareText(this.isNull,this.utf8.IsEmpty?this.utf16:left,other.isNull,other.utf8.IsEmpty?other.utf16:right);
        return true;
    }

    internal bool TryHash(out uint hash){
        if(this.isInteger){hash=unchecked((uint)this.integer);return true;}
        if(this.isNull){hash=0;return true;}
        hash=0;
        if(this.units>StackCharacters){return false;}
        Span<char> buffer=stackalloc char[this.units];
        if(!this.TryDecodeUtf8(buffer)){return false;}
        hash=unchecked((uint)string.GetHashCode(this.utf8.IsEmpty?this.utf16:buffer,StringComparison.Ordinal));
        return true;
    }

    private bool TryDecodeUtf8(Span<char> target){
        if(this.utf8.IsEmpty){return true;}
        return Utf8.ToUtf16(this.utf8,target,out _,out var written,replaceInvalidSequences:false)==OperationStatus.Done&&written==target.Length;
    }

    private static int CompareText(bool leftNull,ReadOnlySpan<char> left,bool rightNull,ReadOnlySpan<char> right){
        if(leftNull){return rightNull?0:-1;}
        if(rightNull){return 1;}
        return left.SequenceCompareTo(right);
    }
}

internal static class WorkKeyComparison{
    [ThreadStatic] internal static bool UseLegacy;
    [ThreadStatic] internal static WorkKeyComparisonCounters? Counters;

    internal static void Record(bool direct,int keys,int values,long bytes){
        if(Counters is not{} counters){return;}
        if(direct){counters.Direct++;}else{counters.Typed++;}
        counters.DecodedKeys+=keys;
        counters.DecodedValues+=values;
        counters.ComparedBytes+=bytes;
    }
}

internal sealed class WorkKeyComparisonCounters{
    public long Direct;
    public long Typed;
    public long DecodedKeys;
    public long DecodedValues;
    public long ComparedBytes;
    public long PayloadBytes;
    public long DirectReadRequests;
    public long DirectReadBytes;
    public long DirectReadTicks;
    public long Hashes;
    public long DecodedHashes;
}

