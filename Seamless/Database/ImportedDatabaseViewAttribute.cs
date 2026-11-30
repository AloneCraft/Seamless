using Seamless.Collections.Tsavorite;
using Tsavorite.core;
namespace Seamless.Database;

/// <summary>
/// 取り込んだビューの識別子。旧アセンブリでは原文も格納されている。
/// </summary>
[AttributeUsage(AttributeTargets.Assembly|AttributeTargets.Property,AllowMultiple=true)]
public sealed class ImportedDatabaseViewAttribute(string schema,string name,string definition=""):Attribute{
    /// <summary>元の DB のスキーマ名。</summary>
    public string Schema{get;}=schema;
    /// <summary>元の DB のビュー名。</summary>
    public string Name{get;}=name;
    /// <summary>元の定義(CREATE VIEW の文)。</summary>
    public string Definition{get;}=definition;
}
