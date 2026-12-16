using System.Reflection;
using System.Runtime.CompilerServices;
namespace Seamless.FLinq.Generator;

internal static class NetStandardJson {
    // 生成器を読み直したときも、型とそのアセンブリをキャッシュだけで保持しない。
    private static readonly ConditionalWeakTable<Type,PropertyInfo[]> Properties=new();
    public static string Serialize(object? value) {
        var builder=new StringBuilder();
        AppendValue(builder,value);
        return builder.ToString();
    }

    private static void AppendValue(StringBuilder builder,object? value) {
        if(value is null) {
            builder.Append("null");
            return;
        }
        switch(value) {
            case string text:
                AppendString(builder,text);
                return;
            case char character:
                AppendString(builder,character.ToString());
                return;
            case bool boolean:
                builder.Append(boolean ? "true" : "false");
                return;
        }

        var type=value.GetType();
        if(type.IsEnum) {
            AppendString(builder,value.ToString()!);
            return;
        }
        if(value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal) {
            builder.Append(Convert.ToString(value,System.Globalization.CultureInfo.InvariantCulture));
            return;
        }
        if(value is System.Collections.IDictionary dictionary){
            builder.Append('{');var firstEntry=true;
            foreach(System.Collections.DictionaryEntry entry in dictionary){
                if(entry.Key is not string key){throw new InvalidOperationException("JSON object keys must be strings.");}
                if(!firstEntry){builder.Append(',');}AppendString(builder,key);builder.Append(':');AppendValue(builder,entry.Value);firstEntry=false;
            }
            builder.Append('}');return;
        }
        if(value is System.Collections.IEnumerable enumerable) {
            builder.Append('[');
            var first=true;
            foreach(var item in enumerable) {
                if(!first) {
                    builder.Append(',');
                }
                AppendValue(builder,item);
                first=false;
            }
            builder.Append(']');
            return;
        }

        builder.Append('{');
        var properties=Properties.GetValue(type,static key=>key.GetProperties(BindingFlags.Instance|BindingFlags.Public)
            .OrderBy(static property=>property.MetadataToken).ToArray());
        for(var index=0;index<properties.Length;index++) {
            if(index>0) {
                builder.Append(',');
            }
            AppendString(builder,properties[index].Name);
            builder.Append(':');
            AppendValue(builder,properties[index].GetValue(value,null));
        }
        builder.Append('}');
    }

    private static void AppendString(StringBuilder builder,string value) {
        builder.Append('"');
        foreach(var character in value) {
            switch(character) {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\b':
                    builder.Append("\\b");
                    break;
                case '\f':
                    builder.Append("\\f");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    if(character<32) {
                        builder.Append("\\u");
                        builder.Append(((int)character).ToString("x4",System.Globalization.CultureInfo.InvariantCulture));
                    }else{
                        builder.Append(character);
                    }
                    break;
            }
        }
        builder.Append('"');
    }
}
