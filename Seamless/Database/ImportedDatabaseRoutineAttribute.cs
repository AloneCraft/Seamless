using Seamless.Collections.Tsavorite;
using Tsavorite.core;
namespace Seamless.Database;

/// <summary>
/// 取り込んだ関数・手続きの識別子。旧アセンブリでは原文も格納されている。
/// </summary>
[AttributeUsage(AttributeTargets.Assembly|AttributeTargets.Method,AllowMultiple=true)]
public sealed class ImportedDatabaseRoutineAttribute(string schema,string name,string definition=""):Attribute{
    /// <summary>元の DB のスキーマ名。</summary>
    public string Schema{get;}=schema;
    /// <summary>元の DB の関数・手続きの名前。</summary>
    public string Name{get;}=name;
    /// <summary>元の定義(CREATE FUNCTION・CREATE PROCEDURE の文)。</summary>
    public string Definition{get;}=definition;
    /// <summary>取り込み時に CLR 型へ縮約された SQL Server の引数型。公開メソッドの引数順。</summary>
    public string[]? ParameterTypes{get;init;}
    /// <summary>元の SQL の引数名。公開メソッドの引数順。</summary>
    public string[]? ParameterNames{get;init;}
    /// <summary>SQL Server の整数 OUTPUT 引数の既定値。C# の ref 引数には既定値を指定できない。</summary>
    public int OutputParameterDefault{get;init;}
    /// <summary>スカラー関数の SQL Server 戻り型。</summary>
    public string? ReturnSqlType{get;init;}
    /// <summary>単一の問い合わせを返すインラインテーブル値関数。</summary>
    public bool IsInlineTableFunction{get;init;}
    /// <summary>インラインテーブル値関数を SQL Server のネイティブコンパイルで復元する。</summary>
    public bool IsNativeTableFunction{get;init;}
    /// <summary>複文テーブル値関数が返す列の SQL Server 型。戻り行のコンストラクター順。</summary>
    public string[]? ReturnTableTypes{get;init;}
    /// <summary>SQL Server の関数に WITH SCHEMABINDING を付ける。</summary>
    public bool IsSchemaBound{get;init;}
    /// <summary>SNAPSHOT 分離レベルのアトミックブロックを使うネイティブ関数の言語。</summary>
    public string? NativeSnapshotLanguage{get;init;}
    /// <summary>読み取り手続きの SQL Server セッション設定と明示的な戻り状態。</summary>
    public SqlServerProcedureOptions ProcedureOptions{get;init;}
}

/// <summary>SQL Server の必須引数より前に現れる既定値。C# 側の引数は必須として宣言する。</summary>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class ImportedDatabaseParameterDefaultAttribute(object? value):Attribute{
    public object? Value{get;}=value;
}

/// <summary>公開 C# から SQL Server へ復元する読み取り手続きのオプション。</summary>
[Flags]
public enum SqlServerProcedureOptions{
    None=0,
    NoCount=1,
    XactAbort=2,
    ReturnZero=4
}
