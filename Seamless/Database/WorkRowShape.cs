using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using MemoryPack;
using Seamless.Collections.Serializers;

namespace Seamless.Database;

/// <summary>作業表の1行の型を、列の並びとして扱う。列の値を箱に入れないように、列ごとの処理は型から組み立てて使い回す。</summary>
/// <typeparam name="TRow">1行。作るときの引数が列の順に並び、同じ名前のプロパティで読める struct。</typeparam>
internal static class WorkRowShape<TRow> where TRow:struct{
    private static readonly ConstructorInfo constructor=typeof(TRow).GetConstructors().Where(static item=>item.GetParameters().Length!=0).MaxBy(static item=>item.GetParameters().Length)
        ??throw new InvalidOperationException(typeof(TRow)+" には列がありません。");
    private static readonly PropertyInfo[] columns=Array.ConvertAll(constructor.GetParameters(),static parameter=>typeof(TRow).GetProperty(parameter.Name!) is{} property&&property.PropertyType==parameter.ParameterType
        ?property:throw new InvalidOperationException($"{typeof(TRow)} の列 {parameter.Name} を読めません。"));
    internal static int Count=>columns.Length;
    internal static Expression Column(Expression row,int column)=>Expression.Property(row,columns[column]);
    internal static Type TypeOf(int column)=>columns[column].PropertyType;
    /// <summary>箱に入れた列の値。エラーの文を作るときだけ使う。</summary>
    internal static object? ValueOf(TRow row,int column)=>columns[column].GetValue(row);

    /// <summary>列ごとに新しい値を決めて、行を作り直す処理を組み立てる。null を返した列は、そのままにする。</summary>
    internal static Expression<TDelegate> Rebuild<TDelegate>(ParameterExpression row,IEnumerable<ParameterExpression> arguments,Func<int,Expression,Expression?> value)=>
        Expression.Lambda<TDelegate>(Expression.New(constructor,columns.Select((column,index)=>{
            var current=Expression.Property(row,column);
            return value(index,current)??current;
        })),arguments);
    /// <summary>列を順に畳んで、1つの値にする処理を組み立てる。</summary>
    internal static Expression<TDelegate> Fold<TDelegate>(IEnumerable<ParameterExpression> arguments,Expression seed,Func<int,Expression,PropertyInfo,Expression> step)=>
        Expression.Lambda<TDelegate>(columns.Select(static (column,index)=>(column,index)).Aggregate(seed,(result,item)=>step(item.index,result,item.column)),arguments);

    // ---- メモリーに置いたときの大きさ ----
    private static class Sizes{internal static readonly Func<TRow,long>? Extra=Create();
        private static Func<TRow,long>? Create(){
            if(!RuntimeHelpers.IsReferenceOrContainsReferences<TRow>()){return null;}
            var row=Expression.Parameter(typeof(TRow));
            return Fold<Func<TRow,long>>([row],Expression.Constant(0L),(_,total,column)=>
                column.PropertyType==typeof(string)?Expression.Add(total,Call(nameof(WorkRowShape.TextBytes),column))
                    :column.PropertyType==typeof(byte[])?Expression.Add(total,Call(nameof(WorkRowShape.BinaryBytes),column)):total).Compile();

            Expression Call(string method,PropertyInfo column)=>Expression.Call(typeof(WorkRowShape),method,null,Expression.Property(row,column));
        }
    }
    /// <summary>行の中身が指している文字と2進の大きさ。</summary>
    internal static long ExtraBytes(TRow row)=>Sizes.Extra?.Invoke(row)??0;

    // ---- 重なりを調べるときの比べ方 ----
    /// <summary>キーの行の比べ方。2進の列は、入れ物ではなく中身で比べる。</summary>
    internal static readonly IEqualityComparer<WorkKey<TRow>> KeyComparer=columns.Any(static column=>column.PropertyType==typeof(byte[]))?new BinaryComparer():EqualityComparer<WorkKey<TRow>>.Default;
    private sealed class BinaryComparer:IEqualityComparer<WorkKey<TRow>>{
        private readonly Func<TRow,TRow,bool> equal;
        private readonly Func<TRow,int> hash;
        internal BinaryComparer(){
            var (left,right)=(Expression.Parameter(typeof(TRow)),Expression.Parameter(typeof(TRow)));
            this.equal=Fold<Func<TRow,TRow,bool>>([left,right],Expression.Constant(true),(_,result,column)=>Expression.AndAlso(result,
                Expression.Call(typeof(WorkRowShape),nameof(WorkRowShape.Same),[column.PropertyType],Expression.Property(left,column),Expression.Property(right,column)))).Compile();
            this.hash=Fold<Func<TRow,int>>([left],Expression.Constant(17),(_,result,column)=>
                Expression.Call(typeof(WorkRowShape),nameof(WorkRowShape.Mix),[column.PropertyType],result,Expression.Property(left,column))).Compile();
        }
        public bool Equals(WorkKey<TRow> left,WorkKey<TRow> right)=>left.Index==right.Index&&this.equal(left.Columns,right.Columns);
        public int GetHashCode(WorkKey<TRow> key)=>HashCode.Combine(key.Index,this.hash(key.Columns));
    }

    // ---- ファイルでの形。行の型には属性が無いので、同じ列を持つ値の組にして書く。 ----
    internal static class Format{
        internal static readonly Func<TRow,byte[]> Write;
        internal static readonly FromBytes<TRow> Read;
        internal static readonly Func<int,TRow,byte[]> WriteKey;
        internal static readonly FromBytes<WorkKey<TRow>> ReadKey;
        static Format(){
            var row=Expression.Parameter(typeof(TRow));
            var index=Expression.Parameter(typeof(int));
            var bytes=Expression.Parameter(typeof(ReadOnlySpan<byte>));
            var stored=Pack([..columns.Select(column=>(Expression)Expression.Property(row,column))]);
            Write=Expression.Lambda<Func<TRow,byte[]>>(Expression.Call(typeof(WorkRowShape),nameof(WorkRowShape.Serialize),[stored.Type],stored),row).Compile();
            Read=Expression.Lambda<FromBytes<TRow>>(Unpacked(stored.Type,static value=>value),bytes).Compile();
            var key=Expression.New(typeof(ValueTuple<,>).MakeGenericType(typeof(int),stored.Type).GetConstructor([typeof(int),stored.Type])!,index,stored);
            WriteKey=Expression.Lambda<Func<int,TRow,byte[]>>(Expression.Call(typeof(WorkRowShape),nameof(WorkRowShape.Serialize),[key.Type],key),index,row).Compile();
            var value=Expression.Variable(key.Type);
            ReadKey=Expression.Lambda<FromBytes<WorkKey<TRow>>>(Expression.Block([value],Expression.Assign(value,Expression.Call(typeof(WorkRowShape),nameof(WorkRowShape.Deserialize),[key.Type],bytes)),
                Expression.New(typeof(WorkKey<TRow>).GetConstructor([typeof(int),typeof(TRow)])!,Expression.Field(value,"Item1"),Unpack(Expression.Field(value,"Item2")))),bytes).Compile();

            Expression Unpacked(Type type,Func<Expression,Expression> part){
                var read=Expression.Variable(type);
                return Expression.Block([read],Expression.Assign(read,Expression.Call(typeof(WorkRowShape),nameof(WorkRowShape.Deserialize),[type],bytes)),Unpack(part(read)));
            }
            // 値の組は8つ目から入れ子になる。
            static Expression Pack(Expression[] values){
                Expression[] parts=values.Length>7?[..values[..7],Pack(values[7..])]:values;
                var type=Type.GetType("System.ValueTuple`"+parts.Length)!.MakeGenericType(Array.ConvertAll(parts,static part=>part.Type));
                return Expression.New(type.GetConstructor(Array.ConvertAll(parts,static part=>part.Type))!,parts);
            }
            static Expression Unpack(Expression value)=>Expression.New(constructor,columns.Select((_,position)=>{
                var part=value;
                for(;position>=7;position-=7){part=Expression.Field(part,"Rest");}
                return Expression.Field(part,"Item"+(position+1));
            }));
        }
    }
}

internal delegate T FromBytes<T>(ReadOnlySpan<byte> bytes);

internal static class WorkRowShape{
    internal static long TextBytes(string? value)=>value is null?0:24+2L*value.Length;
    internal static long BinaryBytes(byte[]? value)=>value is null?0:24+value.Length;
    internal static bool Same<T>(T left,T right)=>typeof(T)==typeof(byte[])
        ?left is null||right is null?left is null&&right is null:((byte[])(object)left).AsSpan().SequenceEqual((byte[])(object)right)
        :EqualityComparer<T>.Default.Equals(left,right);
    internal static int Mix<T>(int hash,T value){
        if(value is not byte[] bytes){return HashCode.Combine(hash,value);}
        var code=new HashCode();
        code.Add(hash);
        code.AddBytes(bytes);
        return code.ToHashCode();
    }
    internal static byte[] Serialize<T>(T value)=>MemoryPackSerializer.Serialize(value);
    internal static T Deserialize<T>(ReadOnlySpan<byte> bytes)=>MemoryPackSerializer.Deserialize<T>(bytes)!;
}

/// <summary>作業表のキー1つ。<paramref name="Columns"/> は、キーに入らない列を空にし、キーの列を比べられる形にそろえた行。</summary>
/// <param name="Index">何番目のキーか。</param>
/// <param name="Columns">キーの列だけに値がある行。</param>
internal readonly record struct WorkKey<TRow>(int Index,TRow Columns) where TRow:struct;

internal readonly struct WorkRowFormat<TRow>:IStrategy<TRow> where TRow:struct{
    public static ReadOnlySpan<byte> Serialize(ref TRow value)=>WorkRowShape<TRow>.Format.Write(value);
    public static TRow Deserialize(ReadOnlySpan<byte> bytes)=>bytes.IsEmpty?default:WorkRowShape<TRow>.Format.Read(bytes);
}
internal readonly struct WorkKeyFormat<TRow>:IStrategy<WorkKey<TRow>> where TRow:struct{
    public static ReadOnlySpan<byte> Serialize(ref WorkKey<TRow> value)=>WorkRowShape<TRow>.Format.WriteKey(value.Index,value.Columns);
    public static WorkKey<TRow> Deserialize(ReadOnlySpan<byte> bytes)=>bytes.IsEmpty?default:WorkRowShape<TRow>.Format.ReadKey(bytes);
}
