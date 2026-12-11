using Microsoft.SqlServer.Types;

namespace Seamless.Database.SqlServer.Functions;

/// <summary>SQL Server の hierarchyid に対する組み込みメソッド。</summary>
public static class SqlHierarchyFunctions{
    internal static short? GetLevel(byte[]? value)=>value is null?null:Read(value).GetLevel().Value;

    /// <summary>SQL Server の階層ノードの深さを返す。</summary>
    public static short? GetLevel(SqlHierarchyId? value)=>value is{} node&&!node.IsNull?node.GetLevel().Value:null;

    /// <summary>階層ノードから指定段数だけ親をたどる。</summary>
    public static byte[]? GetAncestor(byte[]? value,int? levels){
        if(value is null||levels is null){return null;}
        if(levels.Value<0){throw new SqlFunctionException("The GetAncestor argument must be non-negative.",6522);}
        var ancestor=Read(value).GetAncestor(levels.Value);
        if(ancestor.IsNull){return null;}
        using var stream=new MemoryStream();
        using var writer=new BinaryWriter(stream);
        ancestor.Write(writer);
        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>階層ノードを SQL Server のパス文字列にする。</summary>
    public static string? ToPath(byte[]? value)=>value is null?null:Read(value).ToString();

    /// <summary>SQL Server の hierarchyid と同じ順序で比較する。</summary>
    public static int? Compare(byte[]? left,byte[]? right)=>
        left is null||right is null?null:Read(left).CompareTo(Read(right));

    internal static SqlHierarchyId Read(byte[] value){
        using var stream=new MemoryStream(value,writable:false);
        using var reader=new BinaryReader(stream);
        var node=new SqlHierarchyId();
        node.Read(reader);
        return node;
    }
}
