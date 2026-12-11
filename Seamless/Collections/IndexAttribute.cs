using System;
namespace Seamless.Database;

/// <summary>行型の列を副索引のキーとして宣言する。</summary>
/// <remarks><see cref="Name"/> を書かなければ索引名は自動で作る。取り込みなどで元の名前を残すときだけ書く。</remarks>
[AttributeUsage(AttributeTargets.Property,AllowMultiple=true,Inherited=false)]
public sealed class IndexAttribute(int order=0):Attribute{
    /// <summary>索引内のキー列の位置。先頭は 0。</summary>
    public int Order{get;}=order;
    /// <summary>索引名。省略すると自動で作る。</summary>
    public string? Name{get;init;}
    /// <summary>文字列の列を、列の照合順序で比べる。</summary>
    public bool UseColumnCollation{get;init;}
    /// <summary>複合キーの重複を許さない。</summary>
    public bool IsUnique{get;init;}
    /// <summary>書き出し時のキー列を降順にする。</summary>
    public bool IsDescending{get;init;}
}
