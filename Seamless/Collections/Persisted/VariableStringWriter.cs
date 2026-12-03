using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;

namespace Seamless.Collections.Persisted;

/// <summary>専用の文字列ペイロードファイルへ長さと UTF-16LE を追記する。</summary>
internal readonly struct VariableStringWriter(Stream payload):IVariableStringPayloadWriter{
    internal void Write(Span<byte> field,string? value)=>VariableStringField.Write(field,value,this);

    long IVariableStringPayloadWriter.Append(string value){
        var utf16=MemoryMarshal.AsBytes(value.AsSpan());
        lock(payload){
            var address=payload.Length;
            _=checked(address+sizeof(int)+(long)utf16.Length);
            payload.Position=address;
            Span<byte> length=stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(length,value.Length);
            try{
                payload.Write(length);
                payload.Write(utf16);
            }catch(Exception writeFailure){
                try{
                    payload.SetLength(address);
                    payload.Position=address;
                }catch(Exception rollbackFailure){
                    throw new AggregateException("The string append and its rollback failed.",writeFailure,rollbackFailure);
                }
                throw;
            }
            return address;
        }
    }
}
