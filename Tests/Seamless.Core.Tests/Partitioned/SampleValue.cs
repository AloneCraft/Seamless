using System.Data.SqlTypes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
namespace Test.Seamless.Partitioned;
using global::Seamless.Collections.Partitioned;
/// <summary>利用者の計算に渡す値は、その型として正しい。壊れた decimal を足すと、試験のプロセスごと落ちる。</summary>
public sealed class SampleValue{
    private struct Buffer{
        internal unsafe fixed bool Flags[5];
    }
    [InlineArray(3)]private struct Prices{
        private decimal first;
    }
    private readonly record struct Nested(byte Kind,decimal Price,(bool,DateTime?) Pair,TimeOnly At);
    [Fact,Trait("Category","Unit")]public unsafe void Write(){
        Check<bool>(IsFlag);
        Check<bool?>(static value=>IsFlag(value.HasValue)&&IsFlag(value.GetValueOrDefault()));
        Check<decimal>(IsNumber);
        Check<decimal?>(static value=>IsFlag(value.HasValue)&&IsNumber(value.GetValueOrDefault()));
        Check<DateTime>(IsTime);
        Check<DateTimeOffset>(static value=>IsTime(value.UtcDateTime)&&IsTime(value.DateTime)&&value.Offset.Duration()<=TimeSpan.FromHours(14));
        Check<DateOnly>(static value=>value.DayNumber>=0&&value<=DateOnly.MaxValue);
        Check<TimeOnly>(static value=>value.Ticks>=0&&value<=TimeOnly.MaxValue);
        Check<Rune>(static value=>Rune.IsValid(value.Value));
        Check<SqlBoolean>(static value=>value.IsNull||value.ByteValue<=1);
        Check<SqlDecimal>(static value=>value.IsNull||value.Precision<=38&&value.Scale<=value.Precision&&SqlDecimal.Parse(value.ToString()).Equals(value));
        Check<SqlDateTime>(static value=>value.IsNull||IsTime(value.Value));
        Check<SqlInt32>(static value=>IsFlag(value.IsNull));
        Check<Nested>(static value=>IsNumber(value.Price)&&IsFlag(value.Pair.Item1)&&IsFlag(value.Pair.Item2.HasValue)&&IsTime(value.Pair.Item2.GetValueOrDefault())&&value.At<=TimeOnly.MaxValue);
        Check<Prices>(static value=>IsNumber(value[0])&&IsNumber(value[1])&&IsNumber(value[2]));
        Check<Buffer>(static value=>IsFlag(value.Flags[0])&&IsFlag(value.Flags[1])&&IsFlag(value.Flags[4]));
        static void Check<T>(Func<T,bool> isValid){
            var samples=global::Seamless.Collections.Partitioned.SampleValue.Of(typeof(T));
            Assert.NotEmpty(samples);
            var random=new Random(1);
            for(var mark=0;mark<=byte.MaxValue;mark++){
                // 呼ぶ側と同じように、先に全部のバイトを埋めておく
                var value=default(T)!;
                ref var place=ref Unsafe.As<T,byte>(ref value);
                MemoryMarshal.CreateSpan(ref place,Unsafe.SizeOf<T>()).Fill((byte)mark);
                foreach(var sample in samples){
                    sample.Write(ref place,(byte)mark,random);
                }
                Assert.True(isValid(value),typeof(T)+" "+mark);
                var small=(byte)(mark%100+1);
                MemoryMarshal.CreateSpan(ref place,Unsafe.SizeOf<T>()).Clear();
                place=small;
                foreach(var sample in samples){
                    sample.WriteSmall(ref place,small,random);
                }
                Assert.True(isValid(value),typeof(T)+" small "+small);
            }
        }
        static bool IsFlag(bool value)=>Unsafe.As<bool,byte>(ref value)<=1;
        static bool IsTime(DateTime value)=>value.Ticks>=0&&value<=DateTime.MaxValue;
        static bool IsNumber(decimal value){
            // 符号と、0から28の桁のほかのビットは0
            var flags=decimal.GetBits(value)[3];
            return (flags&0x7F00FFFF)==0&&(flags>>16&0xFF)<=28;
        }
    }
}
