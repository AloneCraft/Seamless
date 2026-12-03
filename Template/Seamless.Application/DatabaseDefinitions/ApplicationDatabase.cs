namespace Seamless.Application.ServerSchema;

internal static partial class DatabaseGenerator;

public sealed partial class ApplicationDatabase(global::Seamless.Database.DatabaseContainerOptions options):global::Seamless.Database.DatabaseContainer(options){
    public partial global::Seamless.Database.Table<global::Seamless.Application.Schema.Keys.Item,global::Seamless.Application.Schema.Tables.Item> Items{get;}
    public partial global::Seamless.Database.Table<global::Seamless.Application.Schema.Keys.NamedItem,global::Seamless.Application.Schema.Tables.NamedItem> Registrations{get;}
}
