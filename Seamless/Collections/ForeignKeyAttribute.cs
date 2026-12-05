using System;
namespace Seamless.Database;

/// <summary>行型の列が、参照先の行型の主キーを指すことを宣言する(外部キー)。</summary>
/// <remarks>
/// 参照先のキーが1列なら列を省略でき、付けた列1本で外部キー1本になる。
/// 参照先のキーが複数列なら、指す列を <c>nameof(参照先.列)</c> で書く。書いた順では対応させない(子の列の順は表の列の順で、外部キーごとに並べ替えられないため)。
/// 同じ参照先を2組以上で指すときは <see cref="Name"/> で組を分ける。<see cref="Name"/> を書かなければ制約名は自動で作る。
/// </remarks>
/// <typeparam name="TReferenced">参照先の行型(<c>Tables</c> に <c>[Key]</c> で宣言した型)。</typeparam>
[AttributeUsage(AttributeTargets.Property,AllowMultiple=true,Inherited=false)]
public sealed class ForeignKeyAttribute<TReferenced>(string? referencedColumn=null):Attribute where TReferenced:struct{
    /// <summary>指す参照先の列(参照先の行型のメンバー名)。参照先のキーが1列なら省略できる。</summary>
    public string? ReferencedColumn{get;}=referencedColumn;
    /// <summary>制約名。同じ名前の列で1本の外部キーになる。省略すると自動で作る。</summary>
    public string? Name{get;init;}
}
