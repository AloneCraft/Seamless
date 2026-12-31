using System;
namespace Seamless.Database;
/// <summary>参照行の変更を子の行へどう反映するかを指定する。</summary>
public enum ForeignKeyAction{NoAction,Cascade,SetNull,SetDefault}
/// <summary>行型の列が、参照先の行型の主キーを指すことを宣言する(外部キー)。</summary>
/// <remarks>
/// 同じ外部キーに参加する列の宣言順で、親のキー列に対応する。順番を変えるときは <c>nameof(参照先.列)</c> を指定する。
/// 同じ参照先を2組以上で指すときは <see cref="Name"/> で組を分ける。<see cref="Name"/> を書かなければ制約名は自動で作る。
/// </remarks>
/// <typeparam name="TReferenced">参照先の行型(<c>Tables</c> に <c>[Key]</c> で宣言した型)。</typeparam>
[AttributeUsage(AttributeTargets.Property,AllowMultiple=true,Inherited=false)]
public sealed class ForeignKeyAttribute<TReferenced>(string? referencedColumn=null):Attribute where TReferenced:struct{
    /// <summary>指す参照先の列(参照先の行型のメンバー名)。省略時は組の中の同じ位置のキー列。</summary>
    public string? ReferencedColumn{get;}=referencedColumn;
    /// <summary>制約名。同じ名前の列で1本の外部キーになる。省略すると自動で作る。</summary>
    public string? Name{get;init;}
    /// <summary>子から親を読む拡張プロパティの名前。外部キーの組ごとに一度だけ指定する。</summary>
    public string? Parent{get;init;}
    /// <summary>親から子の集合を読む拡張プロパティの名前。外部キーの組ごとに一度だけ指定する。</summary>
    public string? Children{get;init;}
    public ForeignKeyAction OnDelete{get;init;}
    public ForeignKeyAction OnUpdate{get;init;}
}
