namespace Seamless.Database;

/// <summary>取り込んだビューから作った、ビューの定義のプロパティに付ける目印。</summary>
/// <remarks>名前は持たない。ビューの名前はプロパティ名、スキーマは拡張の受け手の型で決まり、SQL の名前が違うときだけ <see cref="SqlNameAttribute"/> で持つ。</remarks>
[AttributeUsage(AttributeTargets.Property,AllowMultiple=false)]
public sealed class ImportedDatabaseViewAttribute:Attribute;

/// <summary><see cref="ImportedDatabaseSourceAttribute"/> が記録するオブジェクトの種類。</summary>
public enum ImportedDatabaseSourceKind{
    /// <summary>ビュー。</summary>
    View,
    /// <summary>関数・手続き。</summary>
    Routine
}

/// <summary>
/// 取り込んだビュー・関数・手続きの名前と原文を、生成物のアセンブリに記録する。
/// C# に変換できなかったオブジェクトも名前を残し、書き出し時に欠落を検出する。
/// </summary>
/// <remarks>対応する C# の宣言(識別子)が無いオブジェクトも記録するので、名前を文字列で持つ。</remarks>
[AttributeUsage(AttributeTargets.Assembly,AllowMultiple=true)]
public sealed class ImportedDatabaseSourceAttribute(ImportedDatabaseSourceKind kind,string schema,string name,string definition=""):Attribute{
    /// <summary>オブジェクトの種類。</summary>
    public ImportedDatabaseSourceKind Kind{get;}=kind;
    /// <summary>元の DB のスキーマ名。</summary>
    public string Schema{get;}=schema;
    /// <summary>元の DB のオブジェクト名。</summary>
    public string Name{get;}=name;
    /// <summary>元の定義(CREATE VIEW・CREATE FUNCTION・CREATE PROCEDURE の文)。無ければ空。</summary>
    public string Definition{get;}=definition;
}
