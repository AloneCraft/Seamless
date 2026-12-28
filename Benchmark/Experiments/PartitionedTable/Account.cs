using System.Runtime.InteropServices;
using System.Text;
using Seamless.Collections.Iteration;
namespace PartitionedTable;

/// <summary>試験と比較に使う行。固定長60バイトと、長さの変わる文字列を持つ。</summary>
[MemoryPack.MemoryPackable]
public readonly partial record struct Account(long Id,long Balance,long Worker,long Sequence,decimal Price,DateTime Created,int Kind,string Note):global::Seamless.Collections.IRecord<long>{
    long global::Seamless.Collections.IRecord<long>.Key{
        get=>this.Id;
        init=>this.Id=value;
    }
}
internal readonly struct AccountLayout:IRowLayout<long,Account>{
    internal const int BalanceColumn=1;
    public static string Identity=>"account-v1";
    public static ReadOnlySpan<int> Widths=>[8,8,8,8,16,8,4];
    public static long KeyOf(in Account row)=>row.Id;
    public static int VariableLength(in Account row)=>Encoding.UTF8.GetByteCount(row.Note);
    public static void Write(in Account row,Span<byte> fixedPart,Span<byte> variable){
        var numbers=MemoryMarshal.Cast<byte,long>(fixedPart[..32]);numbers[0]=row.Id;numbers[1]=row.Balance;numbers[2]=row.Worker;numbers[3]=row.Sequence;
        MemoryMarshal.Write(fixedPart[32..],row.Price);MemoryMarshal.Write(fixedPart[48..],row.Created.ToBinary());MemoryMarshal.Write(fixedPart[56..],row.Kind);Encoding.UTF8.GetBytes(row.Note,variable);
    }
    public static Account Read(ReadOnlySpan<byte> fixedPart,ReadOnlySpan<byte> variable){
        var numbers=MemoryMarshal.Cast<byte,long>(fixedPart[..32]);
        return new(numbers[0],numbers[1],numbers[2],numbers[3],MemoryMarshal.Read<decimal>(fixedPart[32..]),DateTime.FromBinary(MemoryMarshal.Read<long>(fixedPart[48..])),MemoryMarshal.Read<int>(fixedPart[56..]),Encoding.UTF8.GetString(variable));
    }
}
internal record struct Total:IParallelStrategy<Total,Account>{
    internal long Rows,Balance,Characters;
    public static bool Invoke(ref Total self,Account item){self.Rows++;self.Balance+=item.Balance;self.Characters+=item.Note.Length;return true;}
    public static Total CreatePartial(in Total seed)=>default;
    public static void Merge(ref Total result,in Total partial){result.Rows+=partial.Rows;result.Balance+=partial.Balance;result.Characters+=partial.Characters;}
}
