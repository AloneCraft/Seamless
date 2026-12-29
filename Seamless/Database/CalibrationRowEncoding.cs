using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Seamless.Database;

internal static class CalibrationRowEncoding{
    internal static ReadOnlyMemory<byte> Encode(object? row)=>JsonSerializer.SerializeToUtf8Bytes(Project(row,new(ReferenceEqualityComparer.Instance),0));

    private static readonly ConditionalWeakTable<Type,Func<object,object?>[]> Getters=new();
    // 型ごとに1回だけ、読む列を決める。
    private static Func<object,object?>[] Columns(Type type)=>[
        ..type.GetProperties(BindingFlags.Instance|BindingFlags.Public).OrderBy(property=>property.Name,StringComparer.Ordinal)
            .Where(property=>property.GetMethod?.IsPublic==true&&property.GetIndexParameters().Length==0&&!(property.Name=="Key"&&GeneratedRecordShape.IsDeclaredRecord(type)))
            .Select(property=>RowGetters.Of(type,property.Name)),
        ..type.GetFields(BindingFlags.Instance|BindingFlags.Public).OrderBy(field=>field.Name,StringComparer.Ordinal).Select(field=>RowGetters.Of(type,field.Name))
    ];

    private static object? Project(object? value,HashSet<object> path,int depth){
        if(depth>64){throw new InvalidDataException("A calibrated row exceeds the supported nesting depth.");}
        if(value is null or string or bool or char or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal
            or DateTime or DateTimeOffset or DateOnly or TimeOnly or TimeSpan or Guid or byte[] or JsonElement){return value;}
        var type=value.GetType();
        if(type.IsEnum){return Convert.ChangeType(value,Enum.GetUnderlyingType(type),global::System.Globalization.CultureInfo.InvariantCulture);}
        if(!type.IsValueType&&!path.Add(value)){throw new InvalidDataException("A calibrated row contains a cycle.");}
        try{
            if(value is IEnumerable sequence){
                var items=new List<object?>();
                foreach(var item in sequence){
                    if(items.Count==10000){throw new InvalidDataException("A calibrated row contains a collection with more than 10000 elements.");}
                    items.Add(Project(item,path,depth+1));
                }
                return items;
            }
            var columns=Array.ConvertAll(Getters.GetValue(type,Columns),read=>Project(read(value),path,depth+1));
            if(columns.Length==0){throw new InvalidDataException($"Calibration cannot compare values of {type}.");}
            return columns;
        }finally{if(!type.IsValueType){path.Remove(value);}}
    }
}
