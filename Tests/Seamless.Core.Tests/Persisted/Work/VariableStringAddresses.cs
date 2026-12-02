using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using Seamless.Collections;
using Seamless.Collections.Persisted;
using Tsavorite.core;
using PersistedWriter=Seamless.Collections.Persisted.VariableStringWriter;
using TsavoriteWriter=Seamless.Collections.Tsavorite.VariableStringWriter;

namespace Test.Persisted.Collections.Work;

public class VariableStringAddresses{
    [Fact]
    public void PersistedWritesOnlyNonEmptyPayloads(){
        var directory=Path.Combine(Path.GetTempPath(),"persisted-variable-string-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try{
            var path=Path.Combine(directory,"strings.dat");
            using var payload=PersistedFile.Open(path,StorageTuning.Default);
            var writer=new PersistedWriter(payload);
            Span<byte> positions=stackalloc byte[32];
            writer.Write(positions,null);
            writer.Write(positions[8..],"");
            Assert.Equal(0,payload.Length);
            writer.Write(positions[16..],"A\0😀");
            writer.Write(positions[24..],"\ud800");
            Assert.Equal(-2,BinaryPrimitives.ReadInt64LittleEndian(positions));
            Assert.Equal(-1,BinaryPrimitives.ReadInt64LittleEndian(positions[8..]));
            Assert.Equal(0,BinaryPrimitives.ReadInt64LittleEndian(positions[16..]));
            Assert.Equal(12,BinaryPrimitives.ReadInt64LittleEndian(positions[24..]));
            payload.Position=0;
            Span<byte> records=stackalloc byte[18];
            payload.ReadExactly(records);
            Assert.Equal(4,BinaryPrimitives.ReadInt32LittleEndian(records));
            Assert.True(records.Slice(4,8).SequenceEqual(MemoryMarshal.AsBytes("A\0😀".AsSpan())));
            Assert.Equal(1,BinaryPrimitives.ReadInt32LittleEndian(records[12..]));
            Assert.Equal((ushort)0xd800,BinaryPrimitives.ReadUInt16LittleEndian(records[16..]));
        }finally{Directory.Delete(directory,true);}
    }

    [Fact]
    public void TsavoriteWritesOnlyNonEmptyLogRecords(){
        var directory=Path.Combine(Path.GetTempPath(),"tsavorite-variable-string-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try{
            using var device=Devices.CreateLogDevice(Path.Combine(directory,"strings"));
            using var settings=new TsavoriteLogSettings{LogDevice=device,LogCommitDir=directory,PageSize=4096,MemorySize=1<<20,SegmentSize=1<<20};
            using var payload=new TsavoriteLog(settings);
            var writer=new TsavoriteWriter(payload);
            Span<byte> positions=stackalloc byte[24];
            var before=payload.TailAddress;
            writer.Write(positions,"");
            writer.Write(positions[8..],null);
            Assert.Equal(before,payload.TailAddress);
            writer.Write(positions[16..],"A\0😀");
            Assert.Equal(-1,BinaryPrimitives.ReadInt64LittleEndian(positions));
            Assert.Equal(-2,BinaryPrimitives.ReadInt64LittleEndian(positions[8..]));
            var address=BinaryPrimitives.ReadInt64LittleEndian(positions[16..]);
            Assert.True(address>=0);
            writer.Write(positions[16..],"\ud800");
            var surrogateAddress=BinaryPrimitives.ReadInt64LittleEndian(positions[16..]);
            Assert.True(surrogateAddress>address);
            payload.Commit(spinWait:true);
            using var scan=payload.Scan(payload.BeginAddress,payload.TailAddress);
            Assert.True(scan.GetNext(out var data,out var length,out var actualAddress));
            Assert.Equal(address,actualAddress);
            Assert.Equal(12,length);
            Assert.Equal(4,BinaryPrimitives.ReadInt32LittleEndian(data));
            Assert.True(data.AsSpan(sizeof(int),length-sizeof(int)).SequenceEqual(MemoryMarshal.AsBytes("A\0😀".AsSpan())));
            Assert.True(scan.GetNext(out data,out length,out actualAddress));
            Assert.Equal(surrogateAddress,actualAddress);
            Assert.Equal(6,length);
            Assert.Equal(1,BinaryPrimitives.ReadInt32LittleEndian(data));
            Assert.Equal((ushort)0xd800,BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(sizeof(int))));
            Assert.False(scan.GetNext(out _,out _,out _));
        }finally{Directory.Delete(directory,true);}
    }

    [Fact]
    public void AppendFailureDoesNotPublishAnAddress(){
        var field=new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(field,17);
        Assert.Throws<IOException>(()=>VariableStringField.Write(field,"x",new FailingWriter()));
        Assert.Equal(17,BinaryPrimitives.ReadInt64LittleEndian(field));
        Assert.Throws<ArgumentException>(()=>VariableStringField.Write(field.AsSpan(0,7),"x",new FailingWriter()));
        Assert.Equal(17,BinaryPrimitives.ReadInt64LittleEndian(field));
    }

    [Fact]
    public void PersistedPartialWriteRestoresThePreviousTail(){
        using var payload=new FailingPayload();
        var field=new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(field,17);
        Assert.Throws<IOException>(()=>new PersistedWriter(payload).Write(field,"abc"));
        Assert.Equal(0,payload.Length);
        Assert.Equal(0,payload.Position);
        Assert.Equal(17,BinaryPrimitives.ReadInt64LittleEndian(field));
    }

    private sealed class FailingPayload:MemoryStream{
        private int writes;

        public override void Write(ReadOnlySpan<byte> buffer){
            if(++this.writes==2){
                base.Write(buffer[..1]);
                throw new IOException("Injected partial write.");
            }
            base.Write(buffer);
        }
    }

    private readonly struct FailingWriter:IVariableStringPayloadWriter{
        public long Append(string value)=>throw new IOException("Injected write failure.");
    }
}
