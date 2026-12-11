using System.Reflection;
using Seamless.Database.Rdbms;

namespace Seamless.Database;

internal static class SqlRestoreDeclarations{
    internal const string Collections="__SqlXmlCollections";

    private const BindingFlags Fields=BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.DeclaredOnly;

    internal static XmlSchemaCollectionCatalog[] ReadXmlCollections(Assembly assembly){
        return assembly.GetTypes().Where(static type=>type.IsSubclassOf(typeof(DatabaseContainer)))
            .SelectMany(type=>type.GetField(Collections,Fields)?.GetValue(null) as XmlSchemaCollectionCatalog[]??[]).ToArray();
    }
}
