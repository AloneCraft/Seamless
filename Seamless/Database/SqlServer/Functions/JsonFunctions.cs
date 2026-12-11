using System.Text;
using System.Text.Json;

namespace Seamless.Database.SqlServer.Functions;

/// <summary>SQL Server の JSON 関数が持つ lax モードで、ルート直下のプロパティを読む。</summary>
public static class JsonFunctions{
    /// <summary>JSON_VALUE。文字列、数値、真偽値を最大4000文字まで返す。</summary>
    public static string? ValueProperty(string? json,string property)=>ReadProperty(json,property,fragment:false);

    /// <summary>JSON_QUERY。オブジェクトと配列の元のテキストを返す。</summary>
    public static string? QueryProperty(string? json,string property)=>ReadProperty(json,property,fragment:true);

    private static string? ReadProperty(string? json,string property,bool fragment){
        if(json is null){return null;}
        try{
            var bytes=Encoding.UTF8.GetBytes(json);
            var reader=new Utf8JsonReader(bytes,new JsonReaderOptions{MaxDepth=128});
            if(!reader.Read()||reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray)){
                throw new SqlFunctionException("JSON テキストのルートがオブジェクトまたは配列ではありません。",13609);
            }
            if(reader.TokenType==JsonTokenType.StartObject){
                while(reader.Read()&&reader.TokenType==JsonTokenType.PropertyName){
                    var matches=reader.ValueTextEquals(property);
                    if(!reader.Read()){break;}
                    var start=(int)reader.TokenStartIndex;
                    var container=reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray;
                    if(matches&&fragment==container){
                        if(fragment){
                            reader.Skip();
                            return Encoding.UTF8.GetString(bytes.AsSpan(start,(int)reader.BytesConsumed-start));
                        }
                        var value=reader.TokenType switch{
                            JsonTokenType.String=>reader.GetString(),
                            JsonTokenType.Number or JsonTokenType.True or JsonTokenType.False=>Encoding.UTF8.GetString(reader.ValueSpan),
                            _=>null
                        };
                        return value is {Length:<=4000}?value:null;
                    }
                    reader.Skip();
                    if(matches){return null;}
                }
            }else{reader.Skip();}
            // 一致しない場合は残りの入力まで検査する。
            _=reader.Read();
            return null;
        }catch(JsonException error){
            throw new SqlFunctionException(error.Message,13609);
        }
    }
}
