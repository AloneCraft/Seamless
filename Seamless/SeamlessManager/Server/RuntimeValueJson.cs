using System.Buffers;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Seamless.Database;

namespace Seamless.Management.Server;

/// <summary>実行中に決まる型の値を、管理 API の JSON と受け渡す。列の調べ方と名前の決まりを持ち、書き方と読み方は型ごとに1回だけ組み立てる。</summary>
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
    internal static JsonElement Serialize(object? value)=>Encode(writer=>{
        if(value is null){writer.WriteNullValue();}else{RuntimeValueWriter.For(value.GetType()).WriteObject(writer,value,0);}
    });
    internal static JsonElement Encode(Action<Utf8JsonWriter> write){
        var buffer=new ArrayBufferWriter<byte>();
        using(var writer=new Utf8JsonWriter(buffer)){write(writer);}
        return Parse(buffer.WrittenSpan);
    }
    // 入れ子は、読み書きのコードが数える 64 段まで通す。JSON の読み手の既定の上限は、列の分だけ足りない。
    internal static JsonElement Parse(ReadOnlySpan<byte> json){
        var reader=new Utf8JsonReader(json,new JsonReaderOptions{MaxDepth=ManagementJson.Options.MaxDepth});
        return JsonElement.ParseValue(ref reader);
    }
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
    /// <summary>問い合わせの引数を1つ読む。誤りは、引数の名前を付けて知らせる。</summary>
    internal static object? ReadArgument(string name,JsonElement value,Type type)=>Read(name,()=>RuntimeValueReader.For(type).ReadObject(value,0));
    internal static T Read<T>(string name,Func<T> read){
        try{return read();}
        catch(RowValueException error){throw new ManagementException("Validation","引数「"+name+"」に入れられない値です。"+(error.Column is null?error.Reason:error.Message));}
        catch(RowShapeException error){throw new ManagementException("Validation","引数「"+name+"」に入れられない値です。"+error.Message);}
    }
    /// <summary>組み込んだ側が型を指定して受け取る値。合わない型は、JSON の読み取りの誤りとして知らせる。</summary>
    internal static T Deserialize<T>(JsonElement value){
        try{return (T)RuntimeValueReader.For(typeof(T)).ReadObject(value,0)!;}
        catch(Exception error)when(error is RowValueException or RowShapeException){throw new JsonException(error.Message,error);}
    }
    internal static object? Deserialize(JsonElement value,Type type){
        try{return RuntimeValueReader.For(type).ReadObject(value,0);}
        catch(Exception error)when(error is RowValueException or RowShapeException){throw new ManagementException("Validation",error.Message);}
    }
    internal static IEnumerable<MemberInfo> Members(Type type){
        foreach(var property in type.GetProperties(BindingFlags.Public|BindingFlags.Instance)){
            if(property.Name=="Key"&&GeneratedRecordShape.IsDeclaredRecord(type)){continue;}
            if(property.GetMethod is not null&&property.GetIndexParameters().Length==0&&property.GetCustomAttribute<JsonIgnoreAttribute>()?.Condition!=JsonIgnoreCondition.Always){yield return property;}
        }
        foreach(var field in type.GetFields(BindingFlags.Public|BindingFlags.Instance)){
            if(field.GetCustomAttribute<JsonIgnoreAttribute>()?.Condition!=JsonIgnoreCondition.Always){yield return field;}
        }
    }
    internal static Type MemberType(MemberInfo member)=>member switch{PropertyInfo property=>property.PropertyType,FieldInfo field=>field.FieldType,_=>throw new InvalidOperationException()};
    internal static string Name(MemberInfo member)=>member.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name??ManagementJson.Options.PropertyNamingPolicy?.ConvertName(member.Name)??member.Name;
}
