namespace Seamless.Management.Server;

internal sealed record RelationalConversionPreview(DefinitionVersion Source,Definition Target,
    RelationalTableConversion[] Tables,RelationalQueryConversion[] Queries);

internal interface IRelationalConversionOperations{
    bool CanConvertRelations{get;}
    Task<RelationalConversionPreview> PreviewRelationsAsync(string id,long version,string name,CancellationToken cancellationToken);
    Task<Draft> SaveRelationsAsync(RelationalConversionPreview preview,CancellationToken cancellationToken);
}

public sealed partial class ManagementService{
    internal RelationalConversionPreview PreviewRelations(UserAccount user,string id,long version,string name){
        if(!DatabaseDesigner.IsManagedDatabaseName(name)){
            throw new ManagementException("Validation","変換先の DB 名には C# の名前空間とファイル名に使える名前を入力してください。");
        }
        DefinitionVersion source;
        lock(this.store.Gate){
            var actor=this.CurrentActor(user);
            source=this.ReadRelationalSource(actor,new(id,version));
            this.CheckRelationalTarget(actor,name);
        }
        var conversion=this.runtime.ConvertDatabaseRelations(source.Definition,"db-"+Guid.NewGuid().ToString("N"),name);
        return new(source,conversion.Definition,conversion.Tables.Tables,conversion.Queries);
    }

    internal Draft SaveRelations(UserAccount user,RelationalConversionPreview preview){
        lock(this.store.Gate){
            var actor=this.CurrentActor(user);
            var origin=new RelationalSourceVersion(preview.Source.Definition.Id,preview.Source.Version);
            this.ReadRelationalSource(actor,origin);
            this.CheckRelationalTarget(actor,preview.Target.Database);
            if(!preview.Tables.Any(item=>item.UnsupportedReason is null)&&!preview.Queries.Any(item=>item.RelationalCode is not null)){
                throw new ManagementException("Validation","下書きに保存できる定義がありません。");
            }
            return this.SaveDraft(actor,new(preview.Target,0,0){DatabaseChange=new(null){RelationalSource=origin}});
        }
    }

    private DefinitionVersion ReadRelationalSource(UserAccount actor,RelationalSourceVersion origin){
        var source=this.Published(origin.Id);
        this.RequireSource(actor,source);
        if(source.Definition.Kind!=DefinitionKind.Database||source.Version!=origin.Version){
            throw new ManagementException("Conflict","変換元の公開版が変わりました。公開版を選び直してください。");
        }
        return source;
    }

    private void CheckRelationalTarget(UserAccount actor,string name){
        Require(actor,name,ManagementPermission.Edit);
        if(this.store.FindDatabase(name) is not null||this.store.DraftHeaders().Any(draft=>
            draft.BaseVersion==0&&draft.DatabaseChange is{ExpectedName:null}
            &&ManagementStore.Normalize(draft.Owner)==ManagementStore.Normalize(actor.Name)
            &&draft.Definition.Database.Equals(name,StringComparison.OrdinalIgnoreCase))){
            throw new ManagementException("Conflict","同じ名前の DB または下書きがあります。");
        }
    }
}
