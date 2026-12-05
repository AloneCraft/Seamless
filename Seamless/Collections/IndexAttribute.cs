using System;
namespace Seamless.Database;

/// <summary>行型の列に、非一意・単列昇順の副索引を宣言する。</summary>
/// <remarks><see cref="Name"/> を書かなければ索引名は自動で作る。取り込みなどで元の名前を残すときだけ書く。</remarks>
[AttributeUsage(AttributeTargets.Property,AllowMultiple=true,Inherited=false)]
public sealed class IndexAttribute:Attribute{
    /// <summary>索引名。省略すると自動で作る。</summary>
    public string? Name{get;init;}
    /// <summary>文字列の列を、列の照合順序で比べる。</summary>
    public bool UseColumnCollation{get;init;}
}
