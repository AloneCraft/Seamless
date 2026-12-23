using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Seamless.Database;
using Seamless.Database.SqlServer;

namespace Seamless.Management.Server;

/// <summary>生成型を共有JSONメタデータへ登録せず、安定した値の木へ投影してから送信する。</summary>
internal static class RuntimeValueJson{
    internal static CatalogField[] Columns(Type type){
        var nullability=new NullabilityInfoContext();
        return Members(type).Select(member=>Column(member,nullability)).ToArray();
    }
    // 値のキーは管理JSONの命名規則に従う公開契約なので変えず、画面には構造画面と同じ宣言名を出す。
    private static CatalogField Column(MemberInfo member,NullabilityInfoContext nullability){
        var key=Name(member);
        var type=MemberType(member);
        var allowsNull=type.IsValueType?Nullable.GetUnderlyingType(type) is not null:member switch{
            PropertyInfo property=>nullability.Create(property).ReadState!=NullabilityState.NotNull,
            FieldInfo field=>nullability.Create(field).ReadState!=NullabilityState.NotNull,
            _=>throw new InvalidOperationException()
        };
        return new(key,type.ToString()){DisplayName=key==member.Name?null:member.Name,IsNullable=allowsNull};
    }
    internal static JsonElement Serialize(object? value)=>JsonSerializer.SerializeToElement(Project(value,new HashSet<object>(ReferenceEqualityComparer.Instance),0),ManagementJson.Options);
    internal static string? StageSample(object? value){
        try{
            var remaining=24;
            if(!TryReadSample(value,0,ref remaining,out var projected)){return null;}
            var json=JsonSerializer.Serialize(projected,ManagementJson.Options);
            return global::System.Text.Encoding.UTF8.GetByteCount(json)<=1024?json:null;
        }catch(Exception error)when(error is ArgumentException or InvalidOperationException or NotSupportedException or FieldAccessException or InvalidDataException){return null;}
    }
    private static bool TryReadSample(object? value,int depth,ref int remaining,out object? projected){
        projected=null;
        if(depth>3||remaining--==0){return false;}
        if(value is null or string{Length:<=256} or byte[]{Length:<=256} or bool or char or byte or sbyte or short or ushort or int or uint or long or ulong
            or float or double or decimal or DateTime or DateTimeOffset or DateOnly or TimeOnly or TimeSpan or Guid){projected=value;return true;}
        var type=value.GetType();
        if(type.IsEnum){projected=Convert.ChangeType(value,Enum.GetUnderlyingType(type),CultureInfo.InvariantCulture);return true;}
        if(type.Assembly==typeof(ValueTuple).Assembly&&type.IsValueType&&type.Namespace=="System"
            &&type.Name.StartsWith("ValueTuple\x60",StringComparison.Ordinal)){
            var tuple=new Dictionary<string,object?>();
            foreach(var field in type.GetFields(BindingFlags.Instance|BindingFlags.Public)){
                if(!TryReadSample(field.GetValue(value),depth+1,ref remaining,out var item)){return false;}
                tuple.Add(field.Name,item);
            }
            projected=tuple;
            return true;
        }
        var shape=GeneratedRecordShape.TryCreate(type);
        if(shape is null&&!type.GetInterfaces().Any(contract=>contract.IsGenericType
                &&contract.GetGenericTypeDefinition().FullName=="Seamless.Collections.IRecord`1")){return false;}
        var storedColumns=shape?.Columns.ToHashSet(StringComparer.Ordinal);
        var fields=new Dictionary<string,object?>();
        foreach(var member in Members(type)){
            var name=Name(member);
            if(name.Length>128){return false;}
            if(storedColumns?.Contains(member.Name)==true){
                if(member is PropertyInfo{GetMethod.IsPublic:false}){continue;}
                if(!TryReadSample(shape!.ReadStoredColumn(value,member.Name),depth+1,ref remaining,out var stored)){return false;}
                fields.Add(name,stored);
                continue;
            }
            var field=member as FieldInfo;
            if(member is PropertyInfo property){
                if(property.GetMethod?.IsPublic!=true){continue;}
                field=property.DeclaringType?.GetField("<"+property.Name+">k__BackingField",BindingFlags.Instance|BindingFlags.NonPublic);
                if(field?.IsDefined(typeof(global::System.Runtime.CompilerServices.CompilerGeneratedAttribute),false)!=true){continue;}
            }
            if(field is null||!TryReadSample(field.GetValue(value),depth+1,ref remaining,out var item)){return false;}
            fields.Add(name,item);
        }
        if(fields.Count==0){return false;}
        projected=fields;
        return true;
    }
    /// <summary>
    /// 標準の変換は、読み取り専用の列と値タプルの項目を黙って捨てる。利用者の型を含むものは、取り外せない型でも自前で組み立てる。
    /// </summary>
    private static bool UseStandardReader(Type type){
        if(type.IsCollectible||type.IsAssignableTo(typeof(System.Runtime.CompilerServices.ITuple))){return false;}
        if(type.IsArray){return UseStandardReader(type.GetElementType()!);}
        if(type.GenericTypeArguments.Any(argument=>!UseStandardReader(argument))){return false;}
        return type.Namespace is{} name&&(name=="System"||name.StartsWith("System.",StringComparison.Ordinal))
            ||type.Assembly==typeof(RuntimeValueJson).Assembly||type.Assembly==typeof(CollationAttribute).Assembly;
    }
    private static object? ReadColumn(string name,JsonElement value,Type type,int depth)=>ReadNamed("列",name,value,type,depth+1);
    internal static object? ReadArgument(string name,JsonElement value,Type type)=>ReadNamed("引数",name,value,type,0);
    private static object? ReadNamed(string kind,string name,JsonElement value,Type type,int depth){
        try{return Deserialize(value,type,depth);}
        catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException or OverflowException){
            throw new ManagementException("Validation",kind+"「"+name+"」に入れられない値です。型は "+(Nullable.GetUnderlyingType(type)??type).Name+" です。");
        }
    }
    internal static object? Deserialize(JsonElement value,Type type,int depth=0){
        if(depth>64){throw new ManagementException("Validation","引数の入れ子が深すぎます。");}
        var valueType=Nullable.GetUnderlyingType(type)??type;
        if(SqlServerImportSource.SqlValueType(valueType) is{} sqlType&&value.ValueKind!=JsonValueKind.Null){return ReadSqlValue(value,valueType,sqlType);}
        if(UseStandardReader(type)){return value.Deserialize(type,ReadOptions);}
        if(value.ValueKind==JsonValueKind.Null){if(type.IsValueType&&Nullable.GetUnderlyingType(type) is null){throw new ManagementException("Validation","nullにできない型です: "+type.Name);}return null;}
        if(Nullable.GetUnderlyingType(type) is{} nullable){return Deserialize(value,nullable,depth+1);}
        if(type.IsEnum){if(value.TryGetInt64(out var number)){return Enum.ToObject(type,number);}return Enum.ToObject(type,value.GetUInt64());}
        if(type.IsArray){if(type.GetArrayRank()!=1){throw new ManagementException("Unsupported","多次元配列の引数は対応範囲外です。");}var elements=value.EnumerateArray().ToArray();if(elements.Length>10000){throw new ManagementException("Limit","引数配列が大きすぎます。");}var element=type.GetElementType()!;var array=Array.CreateInstance(element,elements.Length);for(var index=0;index<elements.Length;index++){array.SetValue(Deserialize(elements[index],element,depth+1),index);}return array;}
        if(type.IsInterface&&type.IsGenericType){var generic=type.GetGenericTypeDefinition();if(generic==typeof(IEnumerable<>)||generic==typeof(IReadOnlyList<>)||generic==typeof(IList<>)||generic==typeof(ICollection<>)){type=typeof(List<>).MakeGenericType(type.GenericTypeArguments);}else if(generic==typeof(IDictionary<,>)||generic==typeof(IReadOnlyDictionary<,>)){type=typeof(Dictionary<,>).MakeGenericType(type.GenericTypeArguments);}}
        if(value.ValueKind==JsonValueKind.Array&&typeof(IList).IsAssignableFrom(type)){var list=(IList)Activator.CreateInstance(type)!;var element=type.GenericTypeArguments[0];foreach(var item in value.EnumerateArray()){if(list.Count>=10000){throw new ManagementException("Limit","引数配列が大きすぎます。");}list.Add(Deserialize(item,element,depth+1));}return list;}
        if(value.ValueKind==JsonValueKind.Object&&typeof(IDictionary).IsAssignableFrom(type)){var dictionary=(IDictionary)Activator.CreateInstance(type)!;var types=type.GenericTypeArguments;foreach(var item in value.EnumerateObject()){if(dictionary.Count>=10000){throw new ManagementException("Limit","引数辞書が大きすぎます。");}object key;if(types[0]==typeof(string)){key=item.Name;}else if(types[0]==typeof(Guid)){key=Guid.Parse(item.Name);}else if(types[0].IsEnum){key=Enum.Parse(types[0],item.Name);}else{key=Convert.ChangeType(item.Name,types[0],CultureInfo.InvariantCulture);}dictionary.Add(key,Deserialize(item.Value,types[1],depth+1));}return dictionary;}
        if(value.ValueKind!=JsonValueKind.Object){throw new ManagementException("Validation","オブジェクトの引数が必要です: "+type.Name);}
        var values=new Dictionary<string,JsonElement>(StringComparer.OrdinalIgnoreCase);foreach(var item in value.EnumerateObject()){if(!values.TryAdd(item.Name,item.Value)){throw new ManagementException("Validation","引数の列名が重複しています: "+item.Name);}}
        // [生成した行] キーの型を先に作るので、列の名前と値から生成した作り方で作る(Key プロパティは列ではない)。
        if(GeneratedRecordShape.TryCreate(type) is{IsKeyed:true} shape){
            var created=shape.Create(column=>{var property=type.GetProperty(column)!;if(!values.Remove(Name(property),out var item)){throw new ManagementException("Validation","値が必要な列です: "+Name(property));}return ReadColumn(Name(property),item,property.PropertyType,depth);});
            if(values.Count!=0){throw new ManagementException("Validation","不明または書き込めない列です: "+values.Keys.First());}
            return created;
        }
        var properties=type.GetProperties(BindingFlags.Public|BindingFlags.Instance).Where(property=>property.GetIndexParameters().Length==0).ToArray();var fields=type.GetFields(BindingFlags.Public|BindingFlags.Instance);var constructors=type.GetConstructors();var constructor=constructors.FirstOrDefault(item=>item.GetCustomAttribute<JsonConstructorAttribute>() is not null)??constructors.OrderByDescending(item=>item.GetParameters().Length).FirstOrDefault();var parameters=constructor?.GetParameters()??[];var arguments=new object?[parameters.Length];
        var constructorMembers=constructor?.GetCustomAttribute<GeneratedRecordConstructorAttribute>()?.Members;
        if(constructorMembers is not null&&constructorMembers.Count!=parameters.Length){throw new ManagementException("Validation","生成コンストラクターと列の対応が不正です。");}
        for(var index=0;index<parameters.Length;index++){
            var parameter=parameters[index];var name=parameter.Name!;
            if(constructorMembers is not null){name=constructorMembers[index];}
            MemberInfo? member=properties.FirstOrDefault(item=>string.Equals(item.Name,name,StringComparison.OrdinalIgnoreCase));
            member??=fields.FirstOrDefault(item=>string.Equals(item.Name,name,StringComparison.OrdinalIgnoreCase));
            if(member is not null){name=Name(member);}
            else if(constructorMembers is not null){throw new ManagementException("Validation","生成コンストラクターの列がありません: "+name);}
            if(values.Remove(name,out var item)){arguments[index]=ReadColumn(name,item,parameter.ParameterType,depth);}
            else if(parameter.HasDefaultValue){arguments[index]=parameter.DefaultValue;}
            else{throw new ManagementException("Validation","値が必要な列です: "+name);}
        }
        object result;if(constructor is not null){result=constructor.Invoke(arguments);}else{result=Activator.CreateInstance(type)??throw new ManagementException("Validation","引数を構築できません。");}
        foreach(var item in values){var property=properties.FirstOrDefault(candidate=>string.Equals(Name(candidate),item.Key,StringComparison.OrdinalIgnoreCase));if(property?.SetMethod?.IsPublic==true){property.SetValue(result,ReadColumn(item.Key,item.Value,property.PropertyType,depth));continue;}var field=fields.FirstOrDefault(candidate=>string.Equals(Name(candidate),item.Key,StringComparison.OrdinalIgnoreCase));if(field is not null&&!field.IsInitOnly){field.SetValue(result,ReadColumn(item.Key,item.Value,field.FieldType,depth));continue;}throw new ManagementException("Validation","不明または書き込めない列です: "+item.Key);}
        return result;
    }
    // 通貨・固定幅の文字・XML・階層・座標は、公開された項目を持たない型なので、中身の値で送り、受け取るときに元の型へ戻す。
    private static object ReadSqlValue(JsonElement value,Type type,Type sqlType){
        try{return SqlServerImportSource.ConvertValue(value.Deserialize(sqlType,ManagementJson.Options)!,type);}
        catch(Exception error)when(error is not OperationCanceledException){
            throw new ManagementException("Validation",type.Name+" の値にできません: "+error.GetBaseException().Message);
        }
    }
    private static readonly JsonSerializerOptions ReadOptions=new(ManagementJson.Options){Converters={new SqlValueConverterFactory()}};
    /// <summary>生成型ではない行の中にある SQL の値を読む。</summary>
    private sealed class SqlValueConverterFactory:JsonConverterFactory{
        public override bool CanConvert(Type type)=>SqlServerImportSource.SqlValueType(type) is not null;
        public override JsonConverter CreateConverter(Type type,JsonSerializerOptions options)=>
            (JsonConverter)Activator.CreateInstance(typeof(SqlValueConverter<>).MakeGenericType(type))!;
    }
    private sealed class SqlValueConverter<T>:JsonConverter<T>{
        public override T Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options)=>
            (T)ReadSqlValue(JsonElement.ParseValue(ref reader),type,SqlServerImportSource.SqlValueType(type)!);
        public override void Write(Utf8JsonWriter writer,T value,JsonSerializerOptions options)=>throw new NotSupportedException();
    }
    private static object? Project(object? value,HashSet<object> path,int depth){
        if(depth>64){throw new ManagementException("ResultLimit","結果の入れ子が深すぎます。");}
        if(value is null||value is string or bool or char or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal or DateTime or DateTimeOffset or DateOnly or TimeOnly or TimeSpan or Guid or byte[] or JsonElement){return value;}
        var type=value.GetType();if(type.IsEnum){return Convert.ChangeType(value,Enum.GetUnderlyingType(type),CultureInfo.InvariantCulture);}
        if(SqlServerImportSource.SqlValueType(type) is not null){return SqlServerImportSource.ToSqlValue(value);}
        if(!type.IsValueType&&!path.Add(value)){throw new ManagementException("Validation","結果に循環参照があります。");}
        try{
            if(value is IDictionary dictionary){var result=new Dictionary<string,object?>();foreach(DictionaryEntry item in dictionary){var key=Convert.ToString(item.Key,CultureInfo.InvariantCulture)??throw new ManagementException("Validation","JSONのキーがありません。");result.Add(key,Project(item.Value,path,depth+1));}return result;}
            if(value is IEnumerable sequence){var result=new List<object?>();foreach(var item in sequence){if(result.Count>=10000){throw new ManagementException("ResultLimit","1セルの配列は10000要素以下にしてください。");}result.Add(Project(item,path,depth+1));}return result;}
            var record=new Dictionary<string,object?>();
            foreach(var member in Members(type)){
                object? memberValue;
                if(member is PropertyInfo property){memberValue=property.GetValue(value);}
                else{memberValue=((FieldInfo)member).GetValue(value);}
                record.Add(Name(member),Project(memberValue,path,depth+1));
            }
            return record;
        }finally{if(!type.IsValueType){path.Remove(value);}}
    }
    private static IEnumerable<MemberInfo> Members(Type type){
        foreach(var property in type.GetProperties(BindingFlags.Public|BindingFlags.Instance)){
            if(property.Name=="Key"&&GeneratedRecordShape.IsDeclaredRecord(type)){continue;}
            if(property.GetMethod is not null&&property.GetIndexParameters().Length==0&&property.GetCustomAttribute<JsonIgnoreAttribute>()?.Condition!=JsonIgnoreCondition.Always){yield return property;}
        }
        foreach(var field in type.GetFields(BindingFlags.Public|BindingFlags.Instance)){
            if(field.GetCustomAttribute<JsonIgnoreAttribute>()?.Condition!=JsonIgnoreCondition.Always){yield return field;}
        }
    }
    private static Type MemberType(MemberInfo member)=>member switch{PropertyInfo property=>property.PropertyType,FieldInfo field=>field.FieldType,_=>throw new InvalidOperationException()};
    private static string Name(MemberInfo member)=>member.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name??ManagementJson.Options.PropertyNamingPolicy?.ConvertName(member.Name)??member.Name;
}
