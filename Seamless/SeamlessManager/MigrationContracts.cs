namespace Seamless.Management;

public sealed record ColumnMigration(string Target,string? Source=null,string? Expression=null);
public sealed record TableMigration(string Target,string Source,ColumnMigration[] Columns,string[] DroppedColumns){
    /// <summary>列の値を作る利用者の Migration クラス。Migration プロジェクトの DLL から読む。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Method{get;init;}
}
public sealed record MigrationDefinition(int Version,TableMigration[] Tables,string[] DroppedTables,string[]? NewTables=null){
    /// <summary>行がないため、値の変換を調べずに新しい形で作り直す表。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? EmptyTables{get;init;}
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasDataLoss=>this.DroppedTables.Length>0||this.Tables.Any(table=>table.DroppedColumns.Length>0);
    public MigrationDefinition Freeze(){
        if(this.Version!=1||this.Tables is null||this.DroppedTables is null||this.Tables.Length>256||this.DroppedTables.Length>256||this.Tables.Any(table=>table is null||table.Columns is null||table.DroppedColumns is null||table.Columns.Length>4096||table.Columns.Any(column=>column is null))){throw new ManagementException("InvalidRequest","移行定義の版・件数・内容が不正です。");}
        return this with{Tables=this.Tables.Select(table=>table with{Columns=table.Columns.ToArray(),DroppedColumns=table.DroppedColumns.ToArray()}).ToArray(),DroppedTables=this.DroppedTables.ToArray(),NewTables=this.NewTables?.ToArray(),EmptyTables=this.EmptyTables?.ToArray()};
    }
}
