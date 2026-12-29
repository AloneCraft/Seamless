using System.Collections;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.SqlServer.Types;
using Seamless.Database;
using Seamless.Database.SqlServer;

namespace Seamless.Management.Server;

/// <summary>
/// 実行中に決まる型(その場のクエリの匿名型など)の値を JSON へ書く。列を調べるのは型ごとに1回だけで、書き方を型付きのコードに組み立てて使い回す。
/// DLL に入口がある行とビュー・関数は、生成したコード(IRowIO・QueryValues)が書くので、ここは通らない。
/// </summary>
internal abstract class RuntimeValueWriter{
    // 型が取り外されたら、組み立てたコードも一緒に消える。
    private static readonly ConditionalWeakTable<Type,RuntimeValueWriter> writers=new();
    internal static RuntimeValueWriter For(Type type)=>writers.GetValue(type,static type=>
        (RuntimeValueWriter)Activator.CreateInstance(typeof(RuntimeValueWriter<>).MakeGenericType(type),nonPublic:true)!);
    internal abstract void WriteObject(Utf8JsonWriter writer,object value,int depth);
    internal abstract QueryRowReader? Open(IEnumerable rows);
}

internal sealed class RuntimeValueWriter<T>:RuntimeValueWriter{
    private Action<Utf8JsonWriter,T,int>? write;

    internal override void WriteObject(Utf8JsonWriter writer,object value,int depth)=>this.Write(writer,(T)value,depth);
    internal override QueryRowReader? Open(IEnumerable rows)=>
        new QueryValues<T>([],(writer,row)=>this.Write(writer,row,0)).Open(rows);

    internal void Write(Utf8JsonWriter writer,T value,int depth){
        if(depth>64){throw new ManagementException("ResultLimit","結果の入れ子が深すぎます。");}
        if(value is null){writer.WriteNullValue();return;}
        // 列の型より詳しい型の値は、その値の型で書く。
        if(!typeof(T).IsValueType&&!typeof(T).IsSealed&&value.GetType() is var actual&&actual!=typeof(T)){For(actual).WriteObject(writer,value,depth);return;}
        // 組み立て中に同じ型が出てきてもよいように、入れ子の型は最初に書くときに組み立てる。
        (this.write??=RuntimeValueCode.Writer<T>())(writer,value,depth);
    }
}

/// <summary>書き方を組み立てる処理と、組み立てたコードが使う繰り返し。</summary>
internal static class RuntimeValueCode{
    private static readonly MethodInfo[] numbers=[..typeof(Utf8JsonWriter).GetMethods().Where(static method=>method.Name==nameof(Utf8JsonWriter.WriteNumberValue))];

    internal static Action<Utf8JsonWriter,T,int> Writer<T>(){
        var type=typeof(T);
        var writer=Expression.Parameter(typeof(Utf8JsonWriter));
        var value=Expression.Parameter(type);
        var depth=Expression.Parameter(typeof(int));
        return Expression.Lambda<Action<Utf8JsonWriter,T,int>>(Body(type,writer,value,depth),writer,value,depth).Compile();
    }

    private static Expression Body(Type type,Expression writer,Expression value,Expression depth){
        if(Scalar(type,writer,value) is{} scalar){return scalar;}
        if(type.IsEnum){
            var number=Enum.GetUnderlyingType(type)==typeof(ulong)?typeof(ulong):typeof(long);
            return Number(writer,Expression.Convert(value,number));
        }
        if(Nullable.GetUnderlyingType(type) is{} underlying){
            return Expression.IfThenElse(Expression.Property(value,"HasValue"),Nested(underlying,writer,Expression.Property(value,"Value"),depth,0),
                Expression.Call(writer,nameof(Utf8JsonWriter.WriteNullValue),null));
        }
        if(typeof(IDictionary).IsAssignableFrom(type)){
            return Contract(type,typeof(IDictionary<,>)) is{} pairs
                ?Repeat(nameof(WriteDictionary),pairs,pairs.GenericTypeArguments,pairs.GenericTypeArguments[1],writer,value,depth)
                :Expression.Call(typeof(RuntimeValueCode),nameof(WriteUntypedDictionary),null,writer,Expression.Convert(value,typeof(IDictionary)),depth);
        }
        if(typeof(IEnumerable).IsAssignableFrom(type)){
            return Contract(type,typeof(IEnumerable<>)) is{} items
                ?Repeat(nameof(WriteSequence),items,items.GenericTypeArguments,items.GenericTypeArguments[0],writer,value,depth)
                :Expression.Call(typeof(RuntimeValueCode),nameof(WriteUntypedSequence),null,writer,Expression.Convert(value,typeof(IEnumerable)),depth);
        }
        var steps=new List<Expression>{Expression.Call(writer,nameof(Utf8JsonWriter.WriteStartObject),null)};
        foreach(var member in RuntimeValueJson.Members(type)){
            steps.Add(Expression.Call(writer,nameof(Utf8JsonWriter.WritePropertyName),null,Expression.Constant(RuntimeValueJson.Name(member))));
            steps.Add(Nested(RuntimeValueJson.MemberType(member),writer,Expression.MakeMemberAccess(value,member),depth,1));
        }
        steps.Add(Expression.Call(writer,nameof(Utf8JsonWriter.WriteEndObject),null));
        return Expression.Block(typeof(void),steps);
    }

    private static Expression Nested(Type type,Expression writer,Expression value,Expression depth,int deeper){
        if(type.IsValueType&&Scalar(type,writer,value) is{} scalar){return scalar;}
        var target=RuntimeValueWriter.For(type);
        return Expression.Call(Expression.Constant(target,target.GetType()),"Write",null,writer,value,Expression.Add(depth,Expression.Constant(deeper)));
    }

    private static Expression Repeat(string method,Type contract,Type[] arguments,Type element,Expression writer,Expression value,Expression depth){
        var target=RuntimeValueWriter.For(element);
        return Expression.Call(typeof(RuntimeValueCode),method,arguments,writer,Expression.Convert(value,contract),depth,Expression.Constant(target,target.GetType()));
    }

    private static Type? Contract(Type type,Type definition)=>type.GetInterfaces().Prepend(type).FirstOrDefault(item=>item.IsGenericType&&item.GetGenericTypeDefinition()==definition);
    private static Expression Number(Expression writer,Expression value)=>
        Expression.Call(writer,numbers.Single(method=>method.GetParameters()[0].ParameterType==value.Type),value);

    private static Expression? Scalar(Type type,Expression writer,Expression value){
        if(type==typeof(string)||type==typeof(Guid)||type==typeof(DateTime)||type==typeof(DateTimeOffset)){
            return Expression.Call(writer,typeof(Utf8JsonWriter).GetMethod(nameof(Utf8JsonWriter.WriteStringValue),[type])!,value);
        }
        if(type==typeof(char)){return Scalar(typeof(string),writer,Expression.Call(value,nameof(char.ToString),null));}
        if(type==typeof(bool)){return Expression.Call(writer,nameof(Utf8JsonWriter.WriteBooleanValue),null,value);}
        if(type==typeof(sbyte)||type==typeof(byte)||type==typeof(short)||type==typeof(ushort)){return Number(writer,Expression.Convert(value,typeof(int)));}
        if(type==typeof(int)||type==typeof(uint)||type==typeof(long)||type==typeof(ulong)||type==typeof(float)||type==typeof(double)||type==typeof(decimal)){return Number(writer,value);}
        if(type==typeof(byte[])){return Expression.Call(typeof(RowValues),nameof(RowValues.WriteBytes),null,writer,value);}
        if(type==typeof(JsonElement)){return Expression.Call(value,nameof(JsonElement.WriteTo),null,writer);}
        if(typeof(ISchemaXmlValue).IsAssignableFrom(type)){
            return Expression.Call(typeof(RowValues),nameof(RowValues.Write),null,writer,Expression.Property(Expression.Convert(value,typeof(ISchemaXmlValue)),nameof(ISchemaXmlValue.Value)));
        }
        if(type==typeof(SqlHierarchyId)){return Expression.Call(typeof(RowValues),nameof(RowValues.WriteHierarchyId),null,writer,value);}
        if(type==typeof(SqlGeometry)){return Expression.Call(typeof(RowValues),nameof(RowValues.WriteGeometry),null,writer,value);}
        if(type==typeof(SqlGeography)){return Expression.Call(typeof(RowValues),nameof(RowValues.WriteGeography),null,writer,value);}
        if(type==typeof(DateOnly)||type==typeof(TimeOnly)||type==typeof(TimeSpan)||type==typeof(Half)||type==typeof(Int128)||type==typeof(UInt128)
            ||SqlServerImportSource.SqlValueType(type) is not null){
            var arguments=type.IsGenericType?type.GenericTypeArguments:null;
            return Expression.Call(typeof(RowValues),nameof(RowValues.Write),arguments,writer,value);
        }
        return null;
    }

    private static void CheckCount(int count){
        if(count>10000){throw new ManagementException("ResultLimit","1セルの配列は10000要素以下にしてください。");}
    }
    private static string Key(object? key)=>Convert.ToString(key,CultureInfo.InvariantCulture)??throw new ManagementException("Validation","JSONのキーを読めません。");

    private static void WriteSequence<TItem>(Utf8JsonWriter writer,IEnumerable<TItem> rows,int depth,RuntimeValueWriter<TItem> item){
        var count=0;
        writer.WriteStartArray();
        foreach(var row in rows){CheckCount(++count);item.Write(writer,row,depth+1);}
        writer.WriteEndArray();
    }
    private static void WriteUntypedSequence(Utf8JsonWriter writer,IEnumerable rows,int depth)=>
        WriteSequence(writer,rows.Cast<object?>(),depth,(RuntimeValueWriter<object?>)RuntimeValueWriter.For(typeof(object)));
    private static void WriteDictionary<TKey,TValue>(Utf8JsonWriter writer,IDictionary<TKey,TValue> rows,int depth,RuntimeValueWriter<TValue> item){
        var count=0;
        writer.WriteStartObject();
        foreach(var row in rows){CheckCount(++count);writer.WritePropertyName(Key(row.Key));item.Write(writer,row.Value,depth+1);}
        writer.WriteEndObject();
    }
    private static void WriteUntypedDictionary(Utf8JsonWriter writer,IDictionary rows,int depth){
        var item=(RuntimeValueWriter<object?>)RuntimeValueWriter.For(typeof(object));
        var count=0;
        writer.WriteStartObject();
        foreach(DictionaryEntry row in rows){CheckCount(++count);writer.WritePropertyName(Key(row.Key));item.Write(writer,row.Value,depth+1);}
        writer.WriteEndObject();
    }
}
