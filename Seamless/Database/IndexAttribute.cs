namespace Seamless.Database;

/// <summary>表の非一意・単列昇順の副索引を宣言する。列は行型のプロパティ名で指定する。</summary>
[AttributeUsage(AttributeTargets.Property,AllowMultiple=true)]
public sealed class IndexAttribute(string name,string column):Attribute{
    public string Name{get;}=name;
    public string Column{get;}=column;
    public bool UseColumnCollation{get;set;}
}
