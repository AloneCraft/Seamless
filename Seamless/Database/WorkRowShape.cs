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

    // ---- 重なりを調べるキー ----
    private static readonly ConcurrentDictionary<string,WorkKeyShape<TRow>> keys=new();
    /// <summary>キーの列の組に合う、値の組の扱い方。組み立てた処理は、同じ列の組で使い回す。</summary>
    internal static WorkKeyShape<TRow> Key(int[] positions)=>keys.GetOrAdd(string.Join(',',positions),static (_,positions)=>{
        var row=Expression.Parameter(typeof(TRow));
        // 2進の列は、中身で比べられるように16進の文字にする。
        var key=Pack(Array.ConvertAll(positions,position=>columns[position].PropertyType==typeof(byte[])
            ?Expression.Call(typeof(WorkRowShape),nameof(WorkRowShape.Hex),null,Column(row,position))
            :Column(row,position)));
        var value=Expression.Parameter(key.Type);
        var extra=Enumerable.Range(0,positions.Length).Select(index=>Item(value,index)).Where(static item=>item.Type==typeof(string))
            .Aggregate((Expression)Expression.Constant(0L),static (total,item)=>Expression.Add(total,Expression.Call(typeof(WorkRowShape),nameof(WorkRowShape.TextBytes),null,item)));
        return (WorkKeyShape<TRow>)Activator.CreateInstance(typeof(WorkKeyShape<,>).MakeGenericType(typeof(TRow),key.Type),BindingFlags.Instance|BindingFlags.NonPublic,null,
            [Expression.Lambda(key,row).Compile(),Expression.Lambda(extra,value).Compile()],null)!;
    },positions);
    // 値の組は8つ目から入れ子になる。
    private static Expression Pack(Expression[] values){
        Expression[] parts=values.Length>7?[..values[..7],Pack(values[7..])]:values;
        var type=Type.GetType("System.ValueTuple`"+parts.Length)!.MakeGenericType(Array.ConvertAll(parts,static part=>part.Type));
        return Expression.New(type.GetConstructor(Array.ConvertAll(parts,static part=>part.Type))!,parts);
    }
    private static Expression Item(Expression value,int position){
        for(;position>=7;position-=7){value=Expression.Field(value,"Rest");}
        return Expression.Field(value,"Item"+(position+1));
    }

    // ---- ファイルでの形。行の型には属性が無いので、同じ列を持つ値の組にして書く。 ----
    internal static class Format{
        internal static readonly Func<TRow,byte[]> Write;
        internal static readonly FromBytes<TRow> Read;
        static Format(){
            var row=Expression.Parameter(typeof(TRow));
            var bytes=Expression.Parameter(typeof(ReadOnlySpan<byte>));
            var stored=Pack([..columns.Select(column=>(Expression)Expression.Property(row,column))]);
            Write=Expression.Lambda<Func<TRow,byte[]>>(Expression.Call(typeof(WorkRowShape),nameof(WorkRowShape.Serialize),[stored.Type],stored),row).Compile();
            var read=Expression.Variable(stored.Type);
            Read=Expression.Lambda<FromBytes<TRow>>(Expression.Block([read],Expression.Assign(read,Expression.Call(typeof(WorkRowShape),nameof(WorkRowShape.Deserialize),[stored.Type],bytes)),
                Expression.New(constructor,columns.Select((_,position)=>Item(read,position)))),bytes).Compile();
        }
    }
}

internal delegate T FromBytes<T>(ReadOnlySpan<byte> bytes);

internal static class WorkRowShape{
    internal static long TextBytes(string? value)=>value is null?0:24+2L*value.Length;
    internal static long BinaryBytes(byte[]? value)=>value is null?0:24+value.Length;
    internal static string? Hex(byte[]? value)=>value is null?null:Convert.ToHexString(value);
    internal static byte[] Serialize<T>(T value)=>MemoryPackSerializer.Serialize(value);
    internal static T Deserialize<T>(ReadOnlySpan<byte> bytes)=>MemoryPackSerializer.Deserialize<T>(bytes)!;
}

/// <summary>キー1つ分の、列の組。行からキーの列の値だけを取り出して比べる。</summary>
internal abstract class WorkKeyShape<TRow> where TRow:struct{
    /// <summary>2つの行のキーが同じか。行は、比べられる形にそろえてから渡す。</summary>
    internal abstract bool Same(TRow left,TRow right);
    internal abstract WorkKeyIndex<TRow> CreateIndex();
}
/// <typeparam name="TKey">キーの列の値を並べた値の組。1列でも組にするので、NULL を特別に扱わなくてよい。</typeparam>
internal sealed class WorkKeyShape<TRow,TKey>:WorkKeyShape<TRow> where TRow:struct{
    internal readonly Func<TRow,TKey> KeyFrom;
    /// <summary>値の組が指している文字の大きさ。</summary>
    internal readonly Func<TKey,long> ExtraBytes;
    internal WorkKeyShape(Func<TRow,TKey> keyFrom,Func<TKey,long> extraBytes)=>(this.KeyFrom,this.ExtraBytes)=(keyFrom,extraBytes);
    internal override bool Same(TRow left,TRow right)=>EqualityComparer<TKey>.Default.Equals(this.KeyFrom(left),this.KeyFrom(right));
    internal override WorkKeyIndex<TRow> CreateIndex()=>new WorkKeyIndex<TRow,TKey>(this);
}

internal readonly struct WorkRowFormat<TRow>:IStrategy<TRow> where TRow:struct{
    public static ReadOnlySpan<byte> Serialize(ref TRow value)=>WorkRowShape<TRow>.Format.Write(value);
    public static TRow Deserialize(ReadOnlySpan<byte> bytes)=>bytes.IsEmpty?default:WorkRowShape<TRow>.Format.Read(bytes);
}
