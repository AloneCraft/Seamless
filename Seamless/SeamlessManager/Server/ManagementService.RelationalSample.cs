namespace Seamless.Management.Server;
public sealed partial class ManagementService{
    internal void PublishRelationalSampleUpgrade(UserAccount owner,DefinitionVersion original,Definition definition,Definition[] queries,Definition source){
        var rename=original.Database!=definition.Database;
        if(rename){this.CheckDatabaseNameAvailable(original,definition.Database);}
        var replacements=queries.ToDictionary(query=>query.Id,StringComparer.Ordinal);
        var drafts=new List<Draft>();
        foreach(var header in this.store.DraftHeaders()){
            var id=header.Definition.Id;
            if(id!=definition.Id&&!replacements.ContainsKey(id)){continue;}
            var published=this.store.Read<DefinitionVersion>("active",id);
            var draft=this.store.ReadDraft(header.Owner,id);
            if(draft is null||published is null||draft.BaseVersion!=published.Version||draft.DatabaseChange is not null||
                draft.QueryRenames is {Length:>0}||draft.Definition.Hash()!=published.Definition.Hash()||this.store.IsEditingDraft(header.Owner,id)){
                throw new ManagementException("Conflict","編集中の下書きがあります: "+id);
            }
            drafts.Add(draft);
        }
        this.runtime.Publish(definition,default,publication=>{
            var at=DateTimeOffset.UtcNow;
            var updated=new DefinitionVersion(definition,checked(original.Version+1),owner.Name,at,publication.Primary.ArtifactHash,publication.Primary.StoragePath);
            this.store.WritePublication(publication.Primary,()=>{
                if(rename){this.WriteDatabaseName(original,definition.Database,default);}
                if(publication.Primary.AuditOrigin is{} origin){this.store.Put("auditOrigin",origin.WalId.ToString("N"),origin);}
                foreach(var dependent in publication.Dependents){
                    var query=dependent.Definition;
                    var version=new DefinitionVersion(query,checked(dependent.ExpectedVersion+1),owner.Name,at,dependent.ArtifactHash,dependent.StoragePath){Database=definition.Database};
                    this.store.Put("version",query.Id+":"+version.Version,version);
                    this.store.Put("active",query.Id,version);
                    this.store.AddHistory(owner.Name,definition.Database,"Rebuilt",query.Id,version.Version);
                }
                this.store.Put("version",definition.Id+":"+updated.Version,updated);
                this.store.Put("active",definition.Id,updated);
                this.store.AddHistory(owner.Name,definition.Database,"Applied",definition.Id,updated.Version);
            });
        },placementDatabase:definition.Database,offlineQueries:replacements,offlineSource:source);
        foreach(var draft in drafts){
            if(this.store.Read<DefinitionVersion>("active",draft.Definition.Id) is{} published){
                this.store.FinishPublishedDraft(draft with{Definition=published.Definition,BaseVersion=published.Version,SavedAt=published.CreatedAt},
                    local:ManagementStore.Normalize(draft.Owner)==ManagementStore.Normalize(owner.Name));
            }
        }
        if(rename){this.store.RenameUnpublishedQueryDrafts(original.Database,definition.Database);}
    }
}
