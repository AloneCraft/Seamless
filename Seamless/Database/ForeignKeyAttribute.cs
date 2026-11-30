using Seamless.Collections.Tsavorite;
using Tsavorite.core;
namespace Seamless.Database;

/// <summary>同一DB内の主キーを参照する。最外取引の最終状態で検査する。</summary>
[AttributeUsage(AttributeTargets.Property,AllowMultiple=true)]
public sealed class ForeignKeyAttribute(string name,string referencedTable,string[] columns,string[] referencedColumns):Attribute{
    public string Name{get;}=name;
    public string ReferencedTable{get;}=referencedTable;
    public string[] Columns{get;}=columns;
    public string[] ReferencedColumns{get;}=referencedColumns;
}
public sealed class ForeignKeyViolationException(string constraint,string message):InvalidOperationException(message){public string Constraint{get;}=constraint;}

/// <summary>Manager のリレーションシップ図におけるテーブルの位置。</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class RelationshipDiagramPositionAttribute(int x,int y):Attribute{
    public int X{get;}=x;
    public int Y{get;}=y;
}
