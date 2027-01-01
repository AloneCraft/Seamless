namespace Seamless.Management;

public sealed record GatewaySchemaDraftRequest(string DatabaseId,long Version,string? ExpectedSourceHash=null);
public sealed record GatewaySchemaDraft(string Path,string TypeNamespace,string? SourceHash,bool Published);

/// <summary>公開 DB の省メモリ設定。未設定はリビジョン0と null で表す。</summary>
public sealed record DatabaseCalibrationSettings(long Revision,double? MaximumLowMemoryDelayPercent){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? AutomaticCalibration{get;init;}
}
/// <summary>別の管理者の保存を上書きしないよう、読んだ設定のリビジョンを指定する。</summary>
public sealed record DatabaseCalibrationSettingsEdit(string DatabaseId,long ExpectedRevision,double MaximumLowMemoryDelayPercent){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? AutomaticCalibration{get;init;}
}

public sealed record CatalogDatabase(string Id,string Name,string DefinitionId,long Version,string ArtifactHash,bool IsSystem){
    /// <summary>公開または保管されている定義に関係代数ソースがある DB の表示に使う。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasRelationalSource{get;init;}
    /// <summary>通常の削除操作を禁止する公開 DB。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool DeletionProtected{get;init;}
    public string? PlacementError{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? HostCompatibilityError{get;init;}
    public bool DeletionPending{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanManageSqlHistoryReaders{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanManageCalibrationSettings{get;init;}
}
public sealed record RenameDatabaseRequest(string DatabaseId,string ExpectedName,string Name,Guid OperationId);
public sealed record CatalogRequest(string DatabaseId,string VersionToken="",long Cursor=0,string? Schema=null,string? Kind=null,string? ObjectId=null,string? NameFilter=null,bool IncludeSystemObjects=true);
public sealed record CatalogPage<T>(T[] Items,long NextCursor,bool HasMore,string VersionToken);
public sealed record CatalogSchema(string Name);
public sealed record CatalogObject(string Id,string Name,string Schema,string Kind,string RecordType,string? KeyType=null){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CatalogField[]? Parameters{get;init;}
    /// <summary>関数と手続きの戻り値の型。一覧に引数と並べて出す。戻り値がないか、型が分からなければ null。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReturnType{get;init;}
    internal (string Path,int Start,int Length)? SourceDeclaration{get;init;}
    /// <summary>
    /// 関係の世界の物かを表す。表(Kind が Table)では宣言が Relation(集合代入)か、ビュー・関数では関係代数言語(.rel)から訳した物か(目印 RelationalDefinitionAttribute)。
    /// 左のツリーでは「リレーション」と「クエリ」の分類に使う。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool UsesRelation{get;init;}
}
public sealed record CatalogField(string Name,string Type){
    /// <summary>NameはJSONの値キー。宣言上の名前と異なる場合だけ、画面表示用にC#の宣言名を持つ。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public string? DisplayName{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public string? ClrMemberName{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public bool? IsNullable{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]public bool IsSqlUnsupported{get;init;}
}
public sealed record CatalogSource(string DefinitionId,long Version,string ArtifactHash,string? Path,int Start,int Length,bool Available){public string? UnavailableReason{get;init;}}
public sealed record CatalogObjectDetails(CatalogObject Object,CatalogField[] Columns,CatalogField[] KeyMembers,CatalogField[] Parameters,string? ReturnType,CatalogSource Source,ForeignKeyDesign[]? ForeignKeys=null){
    /// <summary>公開された C# の表で、集合代入を使うかを表す。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? UsesRelation{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CatalogViewSource? ViewSource{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CatalogTableConstraint[]? Constraints{get;init;}
}
public sealed record CatalogViewSource(string? OriginalCSharp,string? OptimizedCSharp,string? ImportedSql);
public sealed record CatalogTableConstraint(string Name,string Kind,bool IsDisabled);
public sealed record CatalogObjectSource(CatalogSource Location,DefinitionVersion? Definition);

internal static class DatabaseSystemObjects{
    internal const string Schema="System";
    internal const string Info="System.DatabaseInfo",Objects="System.DatabaseObjects",Location="System.StorageLocation",Permissions="System.Permissions";

    internal static string CanonicalId(string? id)=>id=="DatabaseObjects"?Objects:id??"";
    internal static bool Contains(string? id)=>CanonicalId(id) is Info or Objects or Location or Permissions;

    internal static IEnumerable<CatalogObject> Visible(bool storage,bool permissions){
        yield return new(Info,"DatabaseInfo",Schema,"SystemProperty","DatabaseRow");
        yield return new(Objects,"DatabaseObjects",Schema,"SystemView","ObjectRow");
        if(storage){yield return new(Location,"StorageLocation",Schema,"SystemView","LocationRow");}
        if(permissions){yield return new(Permissions,"Permissions",Schema,"SystemView","PermissionRow");}
    }
}
