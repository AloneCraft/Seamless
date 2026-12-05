using Seamless.Collections.Tsavorite;
using Tsavorite.core;
namespace Seamless.Database;

public sealed class ForeignKeyViolationException(string constraint,string message):InvalidOperationException(message){public string Constraint{get;}=constraint;}

/// <summary>Manager のリレーションシップ図におけるテーブルの位置。</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class RelationshipDiagramPositionAttribute(int x,int y):Attribute{
    public int X{get;}=x;
    public int Y{get;}=y;
}
