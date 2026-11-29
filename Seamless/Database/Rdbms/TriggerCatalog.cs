namespace Seamless.Database.Rdbms;

public sealed record TriggerCatalog(
    string Name,
    string Definition,
    bool IsInsteadOf,
    bool IsDisabled){
    [global::System.Text.Json.Serialization.JsonInclude]
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal SqlServer.SqlServerTriggerProgram? Program{get;init;}
    internal bool UsesPublishedTriggerRule{get;init;}
    internal bool UsesAuthoredTriggerBody{get;init;}
    internal Action<SqlServer.SqlServerTriggerContext>? CompiledBody{get;init;}
}
