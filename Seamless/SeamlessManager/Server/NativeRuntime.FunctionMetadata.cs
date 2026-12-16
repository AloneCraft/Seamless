using System.Collections;
using System.Reflection;
using System.Text.Json;

namespace Seamless.Management.Server;

internal sealed partial class NativeRuntime{
    internal string? QueryDatabaseArtifact(DefinitionVersion query){
        var manifestPath=Path.Combine(this.Full(query.StoragePath),"manifest.json");SourceWorkspace.CheckLinks(manifestPath);
        using(var manifestFile=File.OpenRead(manifestPath)){
            if(manifestFile.Length>64L<<20){throw new ManagementException("Limit","ビルド情報が上限を超えています。");}
            var manifest=JsonSerializer.Deserialize<ArtifactManifest>(manifestFile,ManagementJson.Options)??throw new ManagementException("Validation","ビルド情報がありません。");
            if(manifest.Sha256!=query.ArtifactHash||manifest.Definition.Id!=query.Definition.Id){throw new ManagementException("SchemaMismatch","登録クエリの成果物が異なります。");}
            return manifest.DatabaseArtifact;
        }
    }
    internal FunctionDetails RegisteredFunctionDetails(DefinitionVersion query,DefinitionVersion database,FunctionTarget target){
        using var databaseBuild=this.ReadArtifact(database);using var queryBuild=this.ReadArtifact(query);
        if(this.QueryDatabaseArtifact(query)!=database.ArtifactHash){throw new ManagementException("SchemaMismatch","登録関数の参照DB世代が異なります。");}
        var databaseContext=new ManagedLoadContext(imported:databaseBuild.ImportedBuild);ManagedLoadContext? queryContext=null;
        try{
            using var databaseStream=new MemoryStream(databaseBuild.AssemblyBytes);var databaseAssembly=databaseContext.LoadFromStream(databaseStream);
            queryContext=new(databaseAssembly,queryBuild.ImportedBuild);
            using var queryStream=new MemoryStream(queryBuild.AssemblyBytes);var assembly=queryContext.LoadFromStream(queryStream);
            var audit=this.store.ReadAuditMethod(query.ArtifactHash,query.Definition.Source.Hash());
            var method=RegisteredQueryBridge(assembly);
            if(method is null||audit is null||audit.MetadataToken!=method.MetadataToken){
                var type=assembly.GetType(query.Definition.EntryType,true)!;
                var methods=type.GetMethods(BindingFlags.Public|BindingFlags.Static)
                    .Where(candidate=>candidate.Name==query.Definition.EntryMember&&!candidate.IsGenericMethod&&candidate.GetParameters().All(parameter=>!parameter.ParameterType.IsByRef)).Take(2).ToArray();
                if(methods.Length!=1){throw new ManagementException("Validation","公開された一意の登録入口を確認してください。");}
                method=methods[0];
            }
            if(audit is not null&&(audit.ModuleId!=method.Module.ModuleVersionId||audit.MetadataToken!=method.MetadataToken)){throw new ManagementException("ArtifactMismatch","公開入口と監査メタデータが一致しません。");}
            var parameters=method.GetParameters().Where(parameter=>parameter.ParameterType!=typeof(ManagementExecutionContext)).Select(parameter=>new CatalogField(parameter.Name??throw new ManagementException("Validation","引数名がありません。"),TypeName(parameter.ParameterType))).ToArray();
            var returns=method.ReturnType;var sequence=typeof(IEnumerable).IsAssignableFrom(returns)&&returns!=typeof(string);
            Type? row=null;
            if(sequence){row=returns.GetInterfaces().Append(returns).FirstOrDefault(item=>item.IsGenericType&&item.GetGenericTypeDefinition()==typeof(IEnumerable<>))?.GenericTypeArguments[0];}
            var columns=Array.Empty<CatalogField>();if(row is not null){columns=RuntimeValueJson.Columns(row);}
            var unsupported=typeof(Task).IsAssignableFrom(returns)||returns==typeof(ValueTask)||returns.IsGenericType&&(returns.GetGenericTypeDefinition()==typeof(ValueTask<>)||returns.GetGenericTypeDefinition()==typeof(IAsyncEnumerable<>));
            string? reason=null;if(unsupported){reason="AsyncEntryUnsupported";}
            var summary=new FunctionSummary(target,query.Definition.Id,"",query.Version,query.ArtifactHash,query.Definition.WritesData){DeclaringType=query.Definition.EntryType,EntryMember=query.Definition.EntryMember};
            string? element=null;if(row is not null){element=TypeName(row);}
            return new(summary,parameters,TypeName(returns),sequence,columns,new(query.Definition.Id,query.Version,query.ArtifactHash,null,0,0,false){UnavailableReason="SourceNotCollected"}){ElementType=element,UnavailableReason=reason};
        }finally{queryContext?.Unload();databaseContext.Unload();}
    }
    private static MethodInfo? RegisteredQueryBridge(Assembly assembly){
        if(assembly.GetType("Seamless.Management.Generated.QueryEntry",false) is not{} type){return null;}
        return type.GetMethod("Invoke",BindingFlags.Public|BindingFlags.Static)
            ??throw new ManagementException("Validation","生成された登録入口がありません。");
    }
    private static string TypeName(Type type)=>type.FullName??type.ToString();
}
