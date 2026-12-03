using System;
using System.Buffers.Binary;
using System.IO;

namespace Seamless.Collections;

internal enum VariableStringAddress : long{
    Empty=-1,
    Null=-2,
}

internal interface IVariableStringPayloadWriter{
    long Append(string value);
}

internal static class VariableStringField{
    /// <summary>位置欄には空・NULL の番兵または UTF-16LE 本体のアドレスを書く。</summary>
    internal static void Write<TWriter>(Span<byte> field,string? value,TWriter writer)
        where TWriter:struct,IVariableStringPayloadWriter{
        if(field.Length<sizeof(long)){
            throw new ArgumentException("The string position field requires eight bytes.",nameof(field));
        }

        long address;
        if(value is null){
            address=(long)VariableStringAddress.Null;
        }else if(value.Length==0){
            address=(long)VariableStringAddress.Empty;
        }else{
            if(!BitConverter.IsLittleEndian){
                throw new PlatformNotSupportedException("The variable string payload uses UTF-16LE.");
            }

            address=writer.Append(value);
            if(address<0){
                throw new InvalidDataException("A string payload address must be non-negative.");
            }
        }

        // 追加が失敗した場合は呼び出し側の位置欄を変更しない。
        BinaryPrimitives.WriteInt64LittleEndian(field,address);
    }
}
