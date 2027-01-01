namespace Seamless.Management.Server;

public sealed partial class ManagementService{
    public Task<AdHocQueryAssistResult> AssistAdHocQueryAsync(UserAccount user,AdHocQueryAssistRequest request,CancellationToken cancellation=default){
        var id=this.AuthorizeRowDatabase(user,request.Database,ManagementPermission.View,false);
        return this.runtime.AssistAdHocQueryAsync(request,id,cancellation);
    }
    public Task<AdHocQueryResult> ExecuteAdHocQueryAsync(UserAccount user,AdHocQueryRequest request,CancellationToken cancellation=default){
        request=request with{
            DraftObject=request.DraftObject?.Freeze(),
            OptimizationStages=request.OptimizationStages?.ToArray()
        };
        var permissions=ManagementPermission.View|ManagementPermission.ReadRows|ManagementPermission.Execute|ManagementPermission.Apply;
        if(request.IncludePlan||request.DraftObject?.IncludeOptimizationCode==true){permissions|=ManagementPermission.Edit;}
        if(request.ExpectedVersion==0&&request.Draft is{} newDraft){
            if(newDraft.Snapshot?.Definition.Database!=request.Database||newDraft.Snapshot is null||newDraft.BundleHash is null){
                throw new ManagementException("InvalidRequest","対象DBの検証済み下書きを指定してください。");
            }
            void AuthorizeNewDraft(){
                lock(this.store.Gate){
                    Require(this.CurrentActor(user),request.Database,permissions);
                    if(this.store.Read<DefinitionVersion>("active",newDraft.Id) is not null){
                        throw new ManagementException("SchemaMismatch","DBが公開されました。開き直してください。");
                    }
                }
            }
            AuthorizeNewDraft();
            return this.runtime.ExecuteAdHocQueryAsync(request,newDraft.Id,AuthorizeNewDraft,
                ()=>this.CapturePlanSnapshot(user,newDraft,null,0),cancellation);
        }
        var id=this.AuthorizeRowDatabase(user,request.Database,permissions,false);
        void Authorize(){
            if(this.AuthorizeRowDatabase(user,request.Database,permissions,false)!=id){
                throw new ManagementException("CatalogChanged","問い合わせのDB識別が変わりました。");
            }
        }
        (Definition,CompiledSource)? CaptureDraft(){
            if(request.Draft is not{} key){return null;}
            if(key.Id!=id||key.Snapshot is null||key.BundleHash is null){
                throw new ManagementException("InvalidRequest","対象DBの検証済み下書きを指定してください。");
            }
            return this.CapturePlanSnapshot(user,key,null,request.ExpectedVersion);
        }
        return this.runtime.ExecuteAdHocQueryAsync(request,id,Authorize,CaptureDraft,cancellation);
    }
}
