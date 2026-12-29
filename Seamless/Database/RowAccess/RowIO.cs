using System.ComponentModel;
using System.Text.Json;

namespace Seamless.Database;

/// <summary>画面と受け渡す列の説明。名前は JSON の項目名。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record RowFieldInfo(string Name,string Type,string? DisplayName,bool IsNullable);

/// <summary>生成器が型ごとに作る、JSON との読み書き。列はすべて型の分かった直接の呼び出しで扱う。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IRowIO<T>{
    static abstract RowFieldInfo[] Columns{get;}
    static abstract void Write(Utf8JsonWriter writer,T value);
    /// <summary>行が変わったことを見分けるための書き出し。画面に出さない列も含む。</summary>
    static abstract void WriteStamp(Utf8JsonWriter writer,T value);
    /// <summary>読み戻せる項目だけの書き出し。形の合う別の版の行へ写すときに使う。</summary>
    static abstract void WriteStored(Utf8JsonWriter writer,T value);
    static abstract T Read(JsonElement value);
}

/// <summary>入力を列の型へ変えられないことを表す。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class RowValueException(string reason,string? column=null,Exception? inner=null)
    :Exception(column is null?reason:"列「"+column+"」に入れられない値です。"+reason,inner){
    public string Reason{get;}=reason;
    /// <summary>誤りのある列。まだ列が分からない所で投げたときは null。</summary>
    public string? Column{get;}=column;
}

/// <summary>1行分の入力を、生成した列の番号で引けるようにしたもの。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public struct RowFields{
    private readonly string[] names;
    private readonly JsonElement?[] values;
    private int current;

    private RowFields(string[] names,JsonElement?[] values){
        this.names=names;
        this.values=values;
        this.current=-1;
    }

    public static RowFields Read(JsonElement value,string[] names,int depth){
        RowValues.CheckDepth(depth);
        if(value.ValueKind!=JsonValueKind.Object){throw new RowValueException("列と値の組が必要です。");}
        var values=new JsonElement?[names.Length];
        foreach(var item in value.EnumerateObject()){
            var index=0;
            while(index<names.Length&&!string.Equals(names[index],item.Name,StringComparison.OrdinalIgnoreCase)){index++;}
            if(index==names.Length){throw new RowShapeException("不明または書き込めない列です: "+item.Name);}
            if(values[index] is not null){throw new RowShapeException("列の名前が重複しています: "+item.Name);}
            values[index]=item.Value;
        }
        return new(names,values);
    }

    public readonly bool Has(int index)=>this.values[index] is not null;

    /// <summary>列の入力を取り出す。この後の変換の誤りは、この列の誤りとして扱う。</summary>
    public JsonElement Take(int index){
        this.current=index;
        return this.values[index]??throw new RowShapeException("値が必要な列です: "+this.names[index]);
    }

    public readonly RowValueException Locate(RowValueException error)=>
        error.Column is null&&this.current>=0?new(error.Reason,this.names[this.current],error):error;
}

/// <summary>入力の列の並びが、表の定義と合わないことを表す。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class RowShapeException(string message):Exception(message);
