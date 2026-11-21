using Seamless.Collections.Tsavorite;
using Tsavorite.core;
namespace Seamless.Database;

/// <summary>呼び出し時に実行済みとなるストアドプロシージャの結果。</summary>
public sealed class StoredProcedure<TResult> {
    internal StoredProcedure(TResult result,string name) {
        this.Result=result;
        this.Name=name;
    }

    public string Name { get; }
    public TResult Result { get; }
}

/// <summary>固定個数の結果セットと SQL の整数終了コードを返すプロシージャの戻り値。</summary>
public readonly record struct ProcedureResult<TResult>(TResult Results,int ReturnStatus);

/// <summary>C# の拡張メソッドを SQL のストアドプロシージャとして公開する。</summary>
[AttributeUsage(AttributeTargets.Method,Inherited=false)]
public sealed class ProcedureAttribute:Attribute;

/// <summary>名前付きの列を持つ型で結果行を返す。</summary>
public sealed record ResultSet<TRow>(IEnumerable<TRow> Rows);

/// <summary>実行時に見出しと型を決める結果セットの列。</summary>
public sealed record ResultColumn(string Name,Type Type,bool IsNullable=false);

/// <summary>実行時に列が決まる結果セット。</summary>
public sealed record ResultSet(IReadOnlyList<ResultColumn> Columns,IEnumerable<object?[]> Rows);

/// <summary>一回の呼び出しで生成した結果セットを実行順に返す。</summary>
public interface IProcedureOutput{
    void Write<TRow>(ResultSet<TRow> result);
    void Write(ResultSet result);
}
