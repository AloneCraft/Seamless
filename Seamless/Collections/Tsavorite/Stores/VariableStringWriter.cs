using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Tsavorite.core;

namespace Seamless.Collections.Tsavorite;

/// <summary>専用の TsavoriteLog へ UTF-16LE を追記し、論理アドレスを位置欄へ渡す。</summary>
internal readonly struct VariableStringWriter(TsavoriteLog payload):IVariableStringPayloadWriter{
    internal void Write(Span<byte> field,string? value)=>VariableStringField.Write(field,value,this);

    long IVariableStringPayloadWriter.Append(string value)=>payload.Enqueue(new StringEntry(value));

    private readonly struct StringEntry(string value):ILogEnqueueEntry{
        public int SerializedLength=>checked(sizeof(int)+value.Length*sizeof(char));

        public void SerializeTo(Span<byte> destination){
            BinaryPrimitives.WriteInt32LittleEndian(destination,value.Length);
            MemoryMarshal.AsBytes(value.AsSpan()).CopyTo(destination[sizeof(int)..]);
        }
    }
}
