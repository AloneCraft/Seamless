using Seamless.Collections.Tsavorite;
using Tsavorite.core;
namespace Seamless.Database;

/// <summary>
/// 取り込み元の表の元の形(既定値・検査・外部キーなどの制約)。ネイティブ型の意味を変更する属性ではない。
/// Tables に宣言する行の型に付けると、DB の生成器がコンテナ(スキーマ)の表のプロパティへ同じ属性を写す(読む側は表のプロパティから読む)。
/// 名前は持たない。表の名前は行型の名前、スキーマ名はスキーマ型の名前で、SQL の名前が違うときだけ <see cref="SqlNameAttribute"/> で持つ。
/// </summary>
[AttributeUsage(AttributeTargets.Property|AttributeTargets.Method|AttributeTargets.Struct,AllowMultiple=false)]
public sealed class ImportedDatabaseObjectAttribute(string?sourceFeatures=null):Attribute{
    public string?SourceFeatures{get;}=sourceFeatures;
}
