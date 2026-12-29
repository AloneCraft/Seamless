using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.SqlServer.Types;
using Seamless.Database;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Types;

namespace Seamless.Management.Server;

/// <summary>実行中に決まる型の値を JSON から読む。<see cref="RuntimeValueWriter"/> と同じく、型ごとに1回だけ組み立てて使い回す。</summary>
internal abstract class RuntimeValueReader{
    private static readonly ConditionalWeakTable<Type,RuntimeValueReader> readers=new();
    internal static RuntimeValueReader For(Type type)=>readers.GetValue(type,static type=>
        (RuntimeValueReader)Activator.CreateInstance(typeof(RuntimeValueReader<>).MakeGenericType(type),nonPublic:true)!);
    internal static RuntimeValueReader<T> For<T>()=>(RuntimeValueReader<T>)For(typeof(T));
    internal abstract object? ReadObject(JsonElement value,int depth);
}

internal sealed class RuntimeValueReader<T>:RuntimeValueReader{
    private Func<JsonElement,int,T>? read;
    internal override object? ReadObject(JsonElement value,int depth)=>this.Read(value,depth);
    internal T Read(JsonElement value,int depth){
        RowValues.CheckDepth(depth);
        return (this.read??=RuntimeValueReading.Reader<T>())(value,depth);
    }
}

/// <summary>読み方を組み立てる処理と、組み立てたコードが使う繰り返し。</summary>
internal static class RuntimeValueReading{
    internal static Func<JsonElement,int,T> Reader<T>(){
        var type=typeof(T);
        var value=Expression.Parameter(typeof(JsonElement));
        var depth=Expression.Parameter(typeof(int));
        return Expression.Lambda<Func<JsonElement,int,T>>(Body(type,value,depth),value,depth).Compile();
    }

    private static Expression Body(Type type,ParameterExpression value,ParameterExpression depth){
        if(SqlServerImportSource.SqlValueType(type) is not null){
            var read=SqlValue(type,value);
            return type.IsValueType?read:Expression.Condition(IsNull(value),Expression.Default(type),read);
        }
        if(UseStandardReader(type)){return Expression.Call(typeof(RuntimeValueReading),nameof(ReadStandard),[type],value);}
        if(Nullable.GetUnderlyingType(type) is{} underlying){
            return Expression.Condition(IsNull(value),Expression.Default(type),Expression.Convert(Nested(underlying,value,depth,0),type));
        }
        var body=Content(type,value,depth);
        return type.IsValueType?body:Expression.Condition(IsNull(value),Expression.Default(type),body);
    }

    private static Expression Content(Type type,ParameterExpression value,ParameterExpression depth){
        if(type.IsEnum){return Expression.Call(typeof(RowValues),nameof(RowValues.ReadEnum),[type],value);}
        if(type.IsArray){
            if(type.GetArrayRank()!=1){return Unsupported(type);}
            var element=type.GetElementType()!;
            return Expression.Call(typeof(RuntimeValueReading),nameof(ReadArray),[element],value,depth,Reader(element));
        }
        if(type.IsInterface&&type.IsGenericType){
            var contract=type.GetGenericTypeDefinition();
            var arguments=type.GenericTypeArguments;
            Type? target=null;
            if(contract==typeof(IEnumerable<>)||contract==typeof(IReadOnlyCollection<>)||contract==typeof(IReadOnlyList<>)||contract==typeof(IList<>)||contract==typeof(ICollection<>)){target=typeof(List<>).MakeGenericType(arguments);}
            else if(contract==typeof(IDictionary<,>)||contract==typeof(IReadOnlyDictionary<,>)){target=typeof(Dictionary<,>).MakeGenericType(arguments);}
            return target is null?Unsupported(type):Expression.Convert(Content(target,value,depth),type);
        }
        if(type.IsAbstract){return Unsupported(type);}
        // コレクション式で作る型(FieldSet など)は、その型が示す作り方で作る。
        if(type.GetCustomAttribute<CollectionBuilderAttribute>() is{} builder&&type.IsGenericType&&type.GenericTypeArguments is [var item]
            &&builder.BuilderType.GetMethods(BindingFlags.Public|BindingFlags.Static).FirstOrDefault(method=>method.Name==builder.MethodName&&method.IsGenericMethod
                &&method.GetGenericArguments().Length==1&&method.GetParameters() is [{ParameterType:{IsGenericType:true} span}]&&span.GetGenericTypeDefinition()==typeof(ReadOnlySpan<>)) is{} method){
            var build=typeof(CollectionBuild<,>).MakeGenericType(item,type);
            return Expression.Call(typeof(RuntimeValueReading),nameof(ReadBuilt),[item,type],value,depth,Expression.Constant(method.MakeGenericMethod(item).CreateDelegate(build),build),Reader(item));
        }
        if(type.GetConstructor(Type.EmptyTypes) is{} empty){
            if(Contract(type,typeof(IDictionary<,>)) is{} pairs){
                return Expression.Call(typeof(RuntimeValueReading),nameof(ReadDictionary),[type,..pairs.GenericTypeArguments],
                    value,depth,Expression.New(empty),Reader(pairs.GenericTypeArguments[0]),Reader(pairs.GenericTypeArguments[1]));
            }
            if(Contract(type,typeof(ICollection<>)) is{} items){
                return Expression.Call(typeof(RuntimeValueReading),nameof(ReadList),[type,..items.GenericTypeArguments],value,depth,Expression.New(empty),Reader(items.GenericTypeArguments[0]));
            }
        }
        return Record(type,value,depth);
    }

    private sealed record Input(string Name,Type Type,object? Fallback,bool Required,MemberInfo? Assign);

    private static Expression Record(Type type,ParameterExpression value,ParameterExpression depth){
        var inputs=new List<Input>();
        Func<ParameterExpression[],Expression> create;
        // [生成した行] キーの型を先に作るので、生成した作り方で作る(Key プロパティは列ではない)。
        if(GeneratedRecordShape.TryCreate(type) is{IsKeyed:true} shape){
            var columns=shape.Columns.ToArray();
            inputs.AddRange(columns.Select(column=>type.GetProperty(column)!).Select(static property=>new Input(RuntimeValueJson.Name(property),property.PropertyType,null,true,null)));
            create=variables=>shape.New(column=>variables[Array.IndexOf(columns,column)]);
        }else{
            var members=type.GetProperties(BindingFlags.Public|BindingFlags.Instance).Where(static property=>property.GetIndexParameters().Length==0).Cast<MemberInfo>()
                .Concat(type.GetFields(BindingFlags.Public|BindingFlags.Instance)).ToArray();
            var constructors=type.GetConstructors();
            var constructor=constructors.FirstOrDefault(static item=>item.GetCustomAttribute<JsonConstructorAttribute>() is not null)
                ??constructors.OrderByDescending(static item=>item.GetParameters().Length).FirstOrDefault();
            if(constructor is null&&!type.IsValueType){return Unsupported(type);}
            var parameters=constructor?.GetParameters()??[];
            var generated=constructor?.GetCustomAttribute<GeneratedRecordConstructorAttribute>()?.Members;
            if(generated is not null&&generated.Count!=parameters.Length){throw new ManagementException("Validation","生成コンストラクターと列の対応が不正です。");}
            for(var index=0;index<parameters.Length;index++){
                var parameter=parameters[index];
                var name=generated?[index]??parameter.Name!;
                var member=members.FirstOrDefault(item=>string.Equals(item.Name,name,StringComparison.OrdinalIgnoreCase));
                if(member is null&&generated is not null){throw new ManagementException("Validation","生成コンストラクターの列がありません: "+name);}
                inputs.Add(new(member is null?name:RuntimeValueJson.Name(member),parameter.ParameterType,parameter.HasDefaultValue?parameter.DefaultValue:null,!parameter.HasDefaultValue,null));
            }
            var used=inputs.Select(static input=>input.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach(var member in members){
                if(member is PropertyInfo{SetMethod.IsPublic:true} or FieldInfo{IsInitOnly:false}&&used.Add(RuntimeValueJson.Name(member))){
                    inputs.Add(new(RuntimeValueJson.Name(member),RuntimeValueJson.MemberType(member),null,false,member));
                }
            }
            create=variables=>constructor is null?Expression.New(type):Expression.New(constructor,variables.Take(parameters.Length));
        }
        var fields=Expression.Variable(typeof(RowFields));
        var result=Expression.Variable(type);
        var error=Expression.Parameter(typeof(RowValueException));
        var values=inputs.Select(static input=>Expression.Variable(input.Type)).ToArray();
        var reads=new List<Expression>();
        for(var index=0;index<inputs.Count;index++){
            var input=inputs[index];
            var read=Expression.Assign(values[index],Expression.Call(Reader(input.Type),"Read",null,Take(index),Deeper(depth)));
            // 省ける引数の既定値は、列が無いときだけ使う。
            var fallback=Expression.Assign(values[index],input.Fallback is null?Expression.Default(input.Type):Expression.Convert(Expression.Constant(input.Fallback),input.Type));
            reads.Add(input.Required?read:Expression.IfThenElse(Has(index),read,fallback));
        }
        reads.Add(Expression.Empty());
        var located=Expression.MakeCatchBlock(typeof(RowValueException),error,
            Expression.Throw(Expression.Call(fields,nameof(RowFields.Locate),null,error)),Expression.Equal(Expression.Property(error,nameof(RowValueException.Column)),Expression.Constant(null,typeof(string))));
        var assigns=inputs.Select((input,index)=>input.Assign is null?null:
            Expression.IfThen(Has(index),Expression.Assign(Expression.MakeMemberAccess(result,input.Assign),values[index]))).OfType<Expression>();
        return Expression.Block(type,[fields,result,..values],[
            Expression.Assign(fields,Expression.Call(typeof(RowFields),nameof(RowFields.Read),null,value,Expression.Constant(inputs.Select(static input=>input.Name).ToArray()),depth)),
            Expression.TryCatch(Expression.Block(typeof(void),reads),located),
            Expression.Assign(result,create(values)),..assigns,result]);

        Expression Has(int index)=>Expression.Call(fields,nameof(RowFields.Has),null,Expression.Constant(index));
        Expression Take(int index)=>Expression.Call(fields,nameof(RowFields.Take),null,Expression.Constant(index));
    }

    private static Expression SqlValue(Type type,Expression value){
        if(typeof(ISchemaXmlValue).IsAssignableFrom(type)){return Expression.New(type.GetConstructor([typeof(SqlXmlValue)])!,Library(nameof(RowValues.ReadXml)));}
        if(type.IsGenericType){return Library(nameof(RowValues.ReadFixedDecimal),type.GenericTypeArguments);}
        if(type==typeof(Money)){return Library(nameof(RowValues.ReadMoney));}
        if(type==typeof(SmallMoney)){return Library(nameof(RowValues.ReadSmallMoney));}
        if(type==typeof(Bit)){return Library(nameof(RowValues.ReadBit));}
        if(type==typeof(SqlXmlValue)){return Library(nameof(RowValues.ReadXml));}
        if(type==typeof(SqlHierarchyId)){return Library(nameof(RowValues.ReadHierarchyId));}
        if(type==typeof(SqlGeometry)){return Library(nameof(RowValues.ReadGeometry));}
        return type==typeof(SqlGeography)?Library(nameof(RowValues.ReadGeography)):Unsupported(type);

        Expression Library(string method,params Type[] arguments)=>Expression.Call(typeof(RowValues),method,arguments.Length==0?null:arguments,value);
    }

    private static Expression IsNull(Expression value)=>Expression.Call(typeof(RowValues),nameof(RowValues.IsNull),null,value);
    private static Expression Deeper(Expression depth)=>Expression.Add(depth,Expression.Constant(1));
    private static Expression Unsupported(Type type)=>Expression.Throw(Expression.Constant(RowValues.Unsupported(type.Name)),type);
    private static Expression Reader(Type type){
        var target=RuntimeValueReader.For(type);
        return Expression.Constant(target,target.GetType());
    }
    private static Expression Nested(Type type,Expression value,Expression depth,int deeper)=>
        Expression.Call(Reader(type),"Read",null,value,Expression.Add(depth,Expression.Constant(deeper)));
    private static Type? Contract(Type type,Type definition)=>type.GetInterfaces().FirstOrDefault(item=>item.IsGenericType&&item.GetGenericTypeDefinition()==definition);

    private static TItem[] ReadArray<TItem>(JsonElement value,int depth,RuntimeValueReader<TItem> item)=>[..ReadList<List<TItem>,TItem>(value,depth,[],item)];
    private delegate TResult CollectionBuild<TItem,out TResult>(ReadOnlySpan<TItem> items);
    private static TResult ReadBuilt<TItem,TResult>(JsonElement value,int depth,CollectionBuild<TItem,TResult> build,RuntimeValueReader<TItem> item)=>build(ReadArray(value,depth,item));
    private static TList ReadList<TList,TItem>(JsonElement value,int depth,TList result,RuntimeValueReader<TItem> item) where TList:ICollection<TItem>{
        if(value.ValueKind!=JsonValueKind.Array){throw RowValues.Expected("値の並び");}
        var count=0;
        foreach(var element in value.EnumerateArray()){CheckCount(++count);result.Add(item.Read(element,depth+1));}
        return result;
    }
    private static TMap ReadDictionary<TMap,TKey,TValue>(JsonElement value,int depth,TMap result,RuntimeValueReader<TKey> key,RuntimeValueReader<TValue> item) where TMap:IDictionary<TKey,TValue>{
        if(value.ValueKind!=JsonValueKind.Object){throw RowValues.Expected("名前と値の組");}
        var count=0;
        foreach(var element in value.EnumerateObject()){
            CheckCount(++count);
            result.Add(key.Read(JsonSerializer.SerializeToElement(element.Name),depth+1),item.Read(element.Value,depth+1));
        }
        return result;
    }
    private static void CheckCount(int count){
        if(count>10000){throw new ManagementException("Limit","引数の要素が多すぎます。");}
    }

    /// <summary>
    /// 標準の変換は、読み取り専用の列と値タプルの項目を黙って捨てる。利用者の型を含むものは、取り外せない型でも自前で組み立てる。
    /// </summary>
    private static bool UseStandardReader(Type type){
        if(type.IsCollectible||type.IsAssignableTo(typeof(ITuple))){return false;}
        if(type.IsArray){return UseStandardReader(type.GetElementType()!);}
        if(type.GenericTypeArguments.Any(static argument=>!UseStandardReader(argument))){return false;}
        return type.Namespace is{} name&&(name=="System"||name.StartsWith("System.",StringComparison.Ordinal))
            ||type.Assembly==typeof(RuntimeValueReading).Assembly||type.Assembly==typeof(CollationAttribute).Assembly;
    }
    private static T ReadStandard<T>(JsonElement value){
        try{return value.Deserialize<T>(options)!;}
        catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException or OverflowException){
            throw new RowValueException("型は "+(Nullable.GetUnderlyingType(typeof(T))??typeof(T)).Name+" です。",inner:error);
        }
    }
    private static readonly JsonSerializerOptions options=new(ManagementJson.Options){Converters={new SqlValueConverterFactory()}};
    /// <summary>標準の変換が読む型の中にある SQL の値を読む。</summary>
    private sealed class SqlValueConverterFactory:JsonConverterFactory{
        public override bool CanConvert(Type type)=>SqlServerImportSource.SqlValueType(type) is not null;
        public override JsonConverter CreateConverter(Type type,JsonSerializerOptions options)=>
            (JsonConverter)Activator.CreateInstance(typeof(SqlValueConverter<>).MakeGenericType(type))!;
    }
    private sealed class SqlValueConverter<T>:JsonConverter<T>{
        public override T Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options)=>RuntimeValueReader.For<T>().Read(JsonElement.ParseValue(ref reader),0);
        public override void Write(Utf8JsonWriter writer,T value,JsonSerializerOptions options)=>throw new NotSupportedException();
    }
}
