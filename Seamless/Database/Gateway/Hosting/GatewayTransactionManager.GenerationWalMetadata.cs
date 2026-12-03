using System.Buffers;
using System.Text.Json;
using MemoryPack;
namespace Seamless.Database.Gateway.Hosting;
public sealed partial class GatewayTransactionManager{
    private static ReadOnlySpan<byte> GenerationWalMagic=>"SGWM"u8;
    private const byte GenerationWalWireVersion=1;

    private static byte[] EncodeGenerationCommit(GenerationCommit commit){
        var output=new ArrayBufferWriter<byte>();
        var magic=GenerationWalMagic;
        var header=output.GetSpan(magic.Length+1);
        magic.CopyTo(header);
        header[magic.Length]=GenerationWalWireVersion;
        output.Advance(magic.Length+1);
        MemoryPackSerializer.Serialize(output,commit);
        return output.WrittenSpan.ToArray();
    }

    private static bool IsLegacyJsonCommit(ReadOnlySpan<byte> payload){
        while(!payload.IsEmpty&&payload[0] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'){
            payload=payload[1..];
        }
        if(payload.IsEmpty||payload[0]!=(byte)'{'){return false;}
        payload=payload[1..];
        while(!payload.IsEmpty&&payload[0] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'){
            payload=payload[1..];
        }
        return !payload.IsEmpty&&payload[0]==(byte)'"';
    }

    private static GenerationCommit ReadGenerationCommit(ReadOnlySpan<byte> payload){
        var magic=GenerationWalMagic;
        if(payload.StartsWith(magic)){
            if(payload.Length<=magic.Length||payload[magic.Length]!=GenerationWalWireVersion){
                throw new InvalidDataException("Unknown generation WAL metadata version.");
            }
            var body=payload[(magic.Length+1)..];
            GenerationCommit? decoded=null;
            try{
                var consumed=MemoryPackSerializer.Deserialize(body,ref decoded);
                if(consumed!=body.Length||decoded?.Changes is null){
                    throw new InvalidDataException("Invalid generation WAL metadata payload.");
                }
            }catch(MemoryPackSerializationException error){
                throw new InvalidDataException("Invalid generation WAL metadata payload.",error);
            }
            return decoded;
        }
        if(!IsLegacyJsonCommit(payload)){throw new InvalidDataException("Unknown generation WAL metadata format.");}
        return JsonSerializer.Deserialize<GenerationCommit>(payload)??throw new InvalidDataException("Missing generation commit metadata.");
    }
}
