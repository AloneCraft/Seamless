using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace Seamless.Management.Server;
/// <summary>画面(JavaScript)の数値では桁が変わる値だけを、文字にして送る。画面はその文字をそのまま返し、サーバーは数値として読む。</summary>
internal sealed class ExactNumberJson:JsonConverter<JsonElement>{
    internal static JsonSerializerOptions Options{get;}=new(ManagementJson.Options){Converters={new ExactNumberJson()}};
    public override JsonElement Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options)=>JsonElement.ParseValue(ref reader);
    public override void Write(Utf8JsonWriter writer,JsonElement value,JsonSerializerOptions options){
        switch(value.ValueKind){
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach(var item in value.EnumerateObject()){
                    writer.WritePropertyName(item.Name);
                    this.Write(writer,item.Value,options);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach(var item in value.EnumerateArray()){this.Write(writer,item,options);}
                writer.WriteEndArray();
                break;
            case JsonValueKind.Number when !IsExact(value.GetRawText()):
                writer.WriteStringValue(value.GetRawText());
                break;
            case JsonValueKind.Undefined:
                writer.WriteNullValue();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
    /// <summary>JavaScript の数値へ読んで、もう一度文字にしても同じか。</summary>
    internal static bool IsExact(string text){
        if(long.TryParse(text,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var whole)){return Math.Abs((decimal)whole)<=9007199254740991m;}
        return double.TryParse(text,NumberStyles.Float,CultureInfo.InvariantCulture,out var number)&&number.ToString("R",CultureInfo.InvariantCulture)==text;
    }
}
