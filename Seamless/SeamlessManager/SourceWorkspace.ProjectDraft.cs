namespace Seamless.Management;

public sealed partial class SourceWorkspace{
    internal void AlignProjectPublication(DefinitionVersion published){
        using var lease=this.Lock();this.AssertCurrent();
        if(published.Definition.Id!=this.Current.Definition.Id||published.Definition.Database!=this.Current.Definition.Database){
            throw new ManagementException("Conflict","作成元DBと公開定義が一致しません。");
        }
        if(published.Version==this.Current.BaseVersion){return;}
        var saved=this.State.SavedDraftDefinition;
        var latest=published.Definition.Freeze() with{Migration=null};
        if(published.Version!=this.Current.BaseVersion+1||saved is null||saved.Hash()!=this.State.SavedDraftHash||
            (saved with{Migration=null}).Hash()!=latest.Hash()){
            throw new ManagementException("Conflict","公開版が進んでいます。同期基準と公開版を確認してください。");
        }
        if(this.ActiveConflict() is not null||this.State.PendingTablePublication is not null){
            throw new ManagementException("Conflict","競合または公開操作の結果を確認してください。");
        }
        this.Commit(this.WithProjectPublication(saved,latest),[]);
    }

    private WorkspaceState WithProjectPublication(Definition saved,Definition latest){
        var current=MergeDefinitions(saved,this.Current.Definition,latest);
        // 公開後に個人下書きが消えることがある。次の下書きは新しい公開版で採番する。
        return this.State with{
            Current=this.Current with{Definition=current,BaseVersion=checked(this.Current.BaseVersion+1),DraftRevision=0},Published=latest.Source,
            SavedDraftDefinition=latest,SavedDraftHash=latest.Hash()
        };
    }
}
