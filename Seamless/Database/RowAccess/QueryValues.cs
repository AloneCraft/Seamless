using System.Collections;
using System.ComponentModel;
using System.Text.Json;

namespace Seamless.Database;

/// <summary>ビュー・関数の結果を JSON へ書く、型付きの処理。DB の生成器が結果の型ごとに作る。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class QueryValues(RowFieldInfo[] columns){
    public RowFieldInfo[] Columns{get;}=columns;
    /// <summary>スカラー関数の戻り値を1つ書く。</summary>
    public abstract void WriteValue(Utf8JsonWriter writer,object? value);
    /// <summary>結果の行を1行ずつ書く口を開く。行の型が違うときは null。</summary>
    public abstract QueryRowReader? Open(IEnumerable rows);
}

/// <summary>結果の行を順に書く。行は object に入れない。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class QueryRowReader:IDisposable{
    public abstract bool MoveNext();
    public abstract void Write(Utf8JsonWriter writer);
    public abstract void Dispose();
}

[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class QueryValues<T>(RowFieldInfo[] columns,Action<Utf8JsonWriter,T> write):QueryValues(columns){
    public override void WriteValue(Utf8JsonWriter writer,object? value)=>write(writer,(T)value!);
    public override QueryRowReader? Open(IEnumerable rows)=>rows is IEnumerable<T> typed?new Reader(typed.GetEnumerator(),write):null;

    private sealed class Reader(IEnumerator<T> rows,Action<Utf8JsonWriter,T> write):QueryRowReader{
        public override bool MoveNext()=>rows.MoveNext();
        public override void Write(Utf8JsonWriter writer)=>write(writer,rows.Current);
        public override void Dispose()=>rows.Dispose();
    }
}
