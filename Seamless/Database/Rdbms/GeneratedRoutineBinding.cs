namespace Seamless.Database.Rdbms;

public sealed record GeneratedRoutineBinding(
    string SourceDatabaseName,
    string SourceSchemaName,
    string SourceName,
    RoutineKind Kind,
    string DeclaringTypeName,
    string MethodName,
    string SourceFile,
    string CSharpSource,
    bool IsStub){
    internal string? CompilationDiagnostic{get;init;}
    internal bool OwnerRestore{get;init;}
    internal bool SqlServerRestoreOnly{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    internal bool RequiresReader{get;init;}
}
