using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
namespace Seamless.Database.Query;

/// <summary>
/// 手続きが読み書きする行を、列の値の並びと入れ替える。行は、列が2つ以上なら値の組、1つならその値そのもの、無ければ <see cref="ValueTuple"/>。
/// 生成した C# と公開の窓口は、行の型をそのまま持つ。表への書き込みと通信の出口だけが、実行時の SQL の型で値を扱うので、ここを通る。
/// </summary>
internal static class RowValues<TRow>{
    /// <summary>列の数。</summary>
    internal static int Count{get;}=RowValues.Count(typeof(TRow))??1;
    /// <summary>1行の値を、列の順に取り出す。</summary>
    internal static Func<TRow,object?[]> Read{get;}=CompileRead();
    /// <summary>列の順に並べた値から、1行を作る。</summary>
    internal static Func<object?[],TRow> Create{get;}=CompileCreate();

    private static Func<TRow,object?[]> CompileRead(){
        var row=Expression.Parameter(typeof(TRow),"row");
        var values=new List<Expression>();
        if(RowValues.Count(typeof(TRow)) is null){values.Add(row);}else{Fields(row);}
        return Expression.Lambda<Func<TRow,object?[]>>(Expression.NewArrayInit(typeof(object),values.Select(static value=>Expression.Convert(value,typeof(object)))),row).Compile();

        void Fields(Expression tuple){
            foreach(var field in RowValues.Fields(tuple.Type)){
                var value=Expression.Field(tuple,field);
                if(field.Name=="Rest"){Fields(value);}else{values.Add(value);}
            }
        }
    }
    private static Func<object?[],TRow> CompileCreate(){
        var values=Expression.Parameter(typeof(object?[]),"values");
        var position=0;
        return Expression.Lambda<Func<object?[],TRow>>(RowValues.Count(typeof(TRow)) is null?Next(typeof(TRow)):Tuple(typeof(TRow)),values).Compile();

        Expression Next(Type type)=>Expression.Convert(Expression.ArrayIndex(values,Expression.Constant(position++)),type);
        Expression Tuple(Type type){
            var fields=RowValues.Fields(type);
            if(fields.Length==0){return Expression.Default(type);}
            var items=fields.Select(field=>field.Name=="Rest"?Tuple(field.FieldType):Next(field.FieldType)).ToArray();
            return Expression.New(type.GetConstructor(Array.ConvertAll(fields,static field=>field.FieldType))!,items);
        }
    }
}

internal static class RowValues{
    /// <summary>値の組なら、その中の値の数。1つの値なら null。どちらでもない行の型は断る。</summary>
    internal static int? Count(Type row){
        if(row==typeof(ValueTuple)||row.IsGenericType&&row.FullName!.StartsWith("System.ValueTuple`",StringComparison.Ordinal)){
            return Fields(row).Sum(static field=>field.Name=="Rest"?Count(field.FieldType)!.Value:1);
        }
        // 値の並びを1行として渡すと、列の型が分からない。1つの値として扱うと、表に入れるまで誤りに気付けない。
        if(row.IsArray&&row!=typeof(byte[])){throw new ArgumentException("手続きの行は、(1,\"a\") のような値の組で書いてください。",nameof(row));}
        return null;
    }
    // Item1 から Item7 と、8つ目から後を入れた Rest。
    internal static FieldInfo[] Fields(Type tuple)=>[..tuple.GetFields(BindingFlags.Instance|BindingFlags.Public).OrderBy(static field=>
        field.Name=="Rest"?int.MaxValue:int.Parse(field.Name.AsSpan(4),CultureInfo.InvariantCulture))];
}
