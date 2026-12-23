using System.Reflection;
using System.Text;
using Seamless.Database;

namespace Seamless.Management.Server;

internal sealed partial class NativeRuntime{
    private AdHocQueryResult ExecuteDraftAdHocQuery(AdHocQueryRequest request,DefinitionVersion? version,Definition definition,
        CompiledSource artifact,Action authorize,CancellationToken cancellation){
        var context=new ManagedLoadContext(imported:artifact.ImportedBuild);
        try{
            using var image=new MemoryStream(artifact.AssemblyBytes,false);
            var assembly=context.LoadFromStream(image);
            var entry=assembly.GetType(definition.EntryType,true)!;
            var reader=entry.GetNestedType("IReader",BindingFlags.Public)
                ??throw new ManagementException("Unsupported","下書きに型付きの読み取り口がありません。");
            var adapter=BuildDraftReader(reader);
            if(request.DraftObject is{} target){
                if(target.Database!=request.Database||target.ExpectedVersion!=request.ExpectedVersion||target.Arguments is null){
                    throw new ManagementException("InvalidRequest","下書きの問い合わせと引数を指定してください。");
                }
                var item=NativeCatalog.Read(entry,null).SingleOrDefault(item=>item.Details.Object.Id==target.ObjectId&&item.QueryMethod is not null)
                    ??throw new ManagementException("NotFound","下書きに問い合わせがありません: "+target.ObjectId);
                var method=item.QueryMethod!;
                var parameters=method.GetParameters();
                if(parameters.Length!=target.Arguments.Length+1){throw new ManagementException("InvalidRequest","引数の数が一致しません。");}
                if(request.OptimizationStages is {} stages){
                    var catalog=entry.GetMethod("__ProjectedQueryCatalog",BindingFlags.Static|BindingFlags.NonPublic);
                    var queries=catalog is null?null:InvokeAdHoc(catalog,null,[]) as IReadOnlyList<DatabaseQuery>;
                    var query=queries?.SingleOrDefault(candidate=>candidate.Name==target.ObjectId)
                        ??throw new ManagementException("Unsupported","この下書きの成果物に段階別の読み取り口がありません。");
                    if(target.Limit is <1 or >MaximumRowBatch){throw new ManagementException("InvalidRequest","表示上限を指定してください。");}
                    if(target.Arguments.Sum(value=>(long)Encoding.UTF8.GetByteCount(value.GetRawText()))>MaximumRowResponseBytes){
                        throw new ManagementException("Limit","引数が要求上限を超えています。");
                    }
                    if(target.ExpectedArtifactHash is {} expected&&expected!=artifact.Result.ArtifactHash){
                        throw new ManagementException("SchemaMismatch","下書きの成果物が変更されました。開き直してください。");
                    }
                    var detail=target with{CaptureStageReplay=request.CaptureStageReplay,MeasureStages=request.MeasureStages,WhereSample=request.WhereSample,JoinSample=request.JoinSample,OperatorSample=request.OperatorSample};
                    return this.RunAdHocQuery(request with{Code="0",OptimizationStages=null,IncludePlan=false},request.ExpectedVersion,
                        definition,assembly,artifact,OpenReader,authorize,cancellation,adapter,compareObject:CompareObject);

                    QueryOptimizationComparison CompareObject(object input){
                        using var session=query.BindProjectedStages?.Invoke(input);
                        return this.CompareNamedOptimizationStages(query,session,detail,request.ExpectedVersion,artifact.Result.ArtifactHash,
                            artifact.Result.Plans,stages,authorize,cancellation);
                    }
                }
                return this.RunAdHocQuery(request with{Code="0"},request.ExpectedVersion,definition,assembly,artifact,OpenReader,authorize,cancellation,adapter,InvokeObject,
                    scalarObject:item.Details.Object.Kind is "ScalarFunction" or "Property");

                object? InvokeObject(object input){
                    var receiver=input;
                    foreach(var part in item.Details.Object.Schema.Split('.',StringSplitOptions.RemoveEmptyEntries)){
                        receiver=receiver.GetType().GetProperty(part)!.GetValue(receiver)!;
                    }
                    var arguments=new object?[parameters.Length];
                    arguments[0]=receiver;
                    for(var index=0;index<target.Arguments.Length;index++){
                        arguments[index+1]=RuntimeValueJson.ReadArgument(parameters[index+1].Name!,target.Arguments[index],parameters[index+1].ParameterType);
                    }
                    return InvokeAdHoc(method,null,arguments);
                }
            }
            return this.RunAdHocQuery(request,request.ExpectedVersion,definition,assembly,artifact,OpenReader,authorize,cancellation,adapter);

            (object Reader,IDisposable? Scope) OpenReader(Type adapterType){
                if(version is null){
                    return(Activator.CreateInstance(adapterType,new Func<string,object?>(_=>null))!,null);
                }
                var published=this.Open(version);
                var session=published.Database.BeginReadSession(cancellation);
                TypedMigration.ReadProjection? projection=null;
                try{
                    projection=new(published,entry,definition.Migration,cancellation);
                    var input=Activator.CreateInstance(adapterType,new Func<string,object?>(projection.Table))!;
                    return(input,new DraftReadScope(session,projection));
                }catch{try{projection?.Dispose();}finally{session.Dispose();}throw;}
            }
        }finally{context.Unload();}
    }

    private sealed class DraftReadScope(IDisposable reader,IDisposable projection):IDisposable{
        public void Dispose(){try{projection.Dispose();}finally{reader.Dispose();}}
    }

    private static string BuildDraftReader(Type reader){
        var code=new StringBuilder("namespace SeamlessAdHoc{");
        var index=0;
        Append(reader,"Reader","",true);
        return code.Append('}').ToString();

        void Append(Type type,string name,string path,bool root){
            var rootParameter=root?"":"Reader root,";
            code.Append("internal sealed class ").Append(name).Append('(').Append(rootParameter)
                .Append("global::System.Func<string,object?> table):").Append(SourceTypeName(type)).Append('{');
            var schemas=new List<(Type Type,string Name,string Path)>();
            foreach(var member in type.GetProperties()){
                var memberType=member.PropertyType;
                var pathToMember=path+member.Name;
                var memberHead=" @"+member.Name+"=>";
                if(member.Name=="Database"&&memberType==reader){
                    code.Append("public ").Append(SourceTypeName(reader)).Append(memberHead).Append(root?"this;":"root;");
                }else if(memberType.IsGenericType&&memberType.GetGenericTypeDefinition()==typeof(global::Seamless.Collections.ISet<>)){
                    var row=TypedMigration.AdHocTypeName(memberType.GenericTypeArguments[0]);
                    var set="global::Seamless.Collections.ISet<"+row+">";
                    var pathLiteral=Microsoft.CodeAnalysis.CSharp.SyntaxFactory.Literal(pathToMember).Text;
                    code.Append("public ").Append(set).Append(memberHead).Append('(').Append(set).Append("?)table(")
                        .Append(pathLiteral).Append(")??global::Seamless.Linq.Set.Empty<").Append(row).Append(">();");
                }else if(memberType.IsInterface&&memberType.DeclaringType==reader.DeclaringType){
                    var child="SchemaReader"+(++index);
                    schemas.Add((memberType,child,pathToMember+"."));
                    code.Append("public ").Append(SourceTypeName(memberType)).Append(memberHead).Append("new ").Append(child)
                        .Append(root?"(this,table);":"(root,table);");
                }else{
                    throw new ManagementException("Unsupported","下書きの読み取り口に未対応の定義があります: "+pathToMember);
                }
            }
            code.Append('}');
            foreach(var schema in schemas){Append(schema.Type,schema.Name,schema.Path,false);}
        }
    }
}
