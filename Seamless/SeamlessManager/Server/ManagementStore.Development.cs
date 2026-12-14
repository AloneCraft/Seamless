using System.Text.Json;
namespace Seamless.Management.Server;

public sealed partial class ManagementStore{
    // 初回公開前の .cs は DB ID と版を持たない。関連付けた所有者のソリューションと同じ ID で復元する。
    private sealed record DevelopmentDraft(string Id,string Owner,string Database,long Revision,string SourceHash);
    private string DevelopmentDraftPath(string owner,string database){
        var key=DraftHash(Normalize(owner)+"\0"+Normalize(database));
        var path=Path.Combine(this.Root,"development",key+".draft");
        SourceWorkspace.CheckLinks(path);
        return path;
    }
    internal void RememberDevelopmentDraft(Draft draft){
        var path=this.DevelopmentDraftPath(draft.Owner,draft.Definition.Database);
        var identity=new DevelopmentDraft(draft.Definition.Id,draft.Owner,draft.Definition.Database,draft.Revision,draft.Definition.Source.Hash());
        SourceWorkspace.Atomic(path,JsonSerializer.Serialize(identity,ManagementJson.Options));
    }
    private DevelopmentDraft? ReadDevelopmentDraft(string owner,string database){
        var path=this.DevelopmentDraftPath(owner,database);
        if(!File.Exists(path)){return null;}
        var record=JsonSerializer.Deserialize<DevelopmentDraft>(File.ReadAllBytes(path),ManagementJson.Options);
        if(record is not{Revision:>0,Id.Length:>0}||Normalize(record.Owner)!=Normalize(owner)||
            !SameDraftPath(record.Database,database)||this.Read<string>("retiredDatabase",record.Id) is not null||
            this.Read<DefinitionVersion>("active",record.Id) is not null){
            throw new ManagementException("Conflict","未公開の開発ソリューションと下書きの対応を確認してください。");
        }
        return record;
    }
    private void ForgetDevelopmentDraft(Draft draft){
        var path=this.DevelopmentDraftPath(draft.Owner,draft.Definition.Database);
        if(File.Exists(path)&&JsonSerializer.Deserialize<DevelopmentDraft>(File.ReadAllBytes(path),ManagementJson.Options)?.Id==draft.Definition.Id){
            File.Delete(path);
        }
    }
}
