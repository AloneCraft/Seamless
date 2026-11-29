using System;

namespace Seamless.Database;

/// <summary>書き込もうとした行がテーブルの CHECK 制約に違反した。</summary>
public sealed class TableCheckException(string tableName,string constraintName)
    :InvalidOperationException($"{tableName} の CHECK 制約 {constraintName} に違反しました。"){
    public string TableName{get;}=tableName;
    public string ConstraintName{get;}=constraintName;
}
