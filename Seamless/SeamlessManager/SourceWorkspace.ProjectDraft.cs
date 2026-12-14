using System.Text.Json;

namespace Seamless.Management;

public sealed partial class SourceWorkspace{
    private WorkspaceState WithManagerDraft(Draft saved)=>this.State with{
        Current=this.Current with{DraftRevision=saved.Revision},
        SavedDraftDefinition=saved.Definition.Freeze(),SavedDraftHash=saved.Definition.Hash()
    };
    // IDE と同期した最新ファイルと、双方が最後に共有した個人下書きは別の版になり得る。
    internal void RefreshDevelopmentDraft(Draft draft){
        using var lease=this.Lock();this.AssertCurrent();
        if(this.ActiveConflict() is not null){return;}
        var previous=this.State.SavedDraftDefinition;
        if(previous is null||previous.Hash()!=this.State.SavedDraftHash||draft.Definition.Id!=this.Current.Definition.Id||
            draft.BaseVersion!=this.Current.BaseVersion||draft.Revision<this.Current.DraftRevision||this.State.PendingTablePublication is not null){
            throw new ManagementException("Conflict","公開版と下書きの同期基準を確認してください。");
        }
        if(draft.Revision==this.Current.DraftRevision){
            if(draft.Definition.Hash()!=this.State.SavedDraftHash){throw new ManagementException("Conflict","同じ版の下書きの内容が変わりました。");}
            return;
        }
        var manager=draft.Definition;
        var local=this.Current.Definition;
        if(!manager.Source.Files.Select(file=>file.Path).Order(StringComparer.Ordinal).SequenceEqual(previous.Source.Files.Select(file=>file.Path).Order(StringComparer.Ordinal))){
            throw new ManagementException("Conflict","Manager でのファイル構成の変更を確認してください。開発ソリューションのファイルは保持しています。");
        }
        var disk=this.ReadDisk();
        var header=MergeDefinitions(previous,local with{Source=previous.Source},manager);
        var incoming=header with{Source=local.Source with{Files=manager.Source.Files}};
        var conflict=new WorkspaceConflict(Guid.NewGuid(),previous.Source,null,incoming,disk,draft);
        var plan=this.PlanConflict(conflict,disk);
        if(plan.Conflicts.Length!=0){this.RecordConflict(conflict);return;}
        var source=local.Source with{Files=plan.Merged.ToArray()};
        SourceEditor.Validate(source);
        var state=this.WithManagerDraft(draft);
        this.Commit(state with{Current=state.Current with{Definition=incoming with{Source=source}},Synchronized=source},Writes(disk,source));
    }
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

    internal void RefreshProjectPublication(){
        if(!this.IsDatabaseProject||this.State.SavedDraftDefinition is not{} saved||this.State.PendingTablePublication is not null){return;}
        using var lease=this.Lock();
        if(File.Exists(Path.Combine(this.Metadata,"pending.json"))||this.ActiveConflict() is not null){return;}
        var updated=Read<WorkspaceState>(Path.Combine(this.Metadata,"workspace.json"));
        if(updated.Current.BaseVersion!=this.Current.BaseVersion+1||updated.Current.DraftRevision!=0||saved.Hash()!=this.State.SavedDraftHash){return;}
        // 開いたままの Manager では、同じ下書きの公開だけで説明できる更新に限り取り込む。
        // 構成・ファイル・追加編集が別の場所で変わっていれば、通常の AssertCurrent で競合を伝える。
        var expected=this.WithProjectPublication(saved,saved with{Migration=null});
        if(JsonSerializer.Serialize(updated,ManagementJson.Options)==JsonSerializer.Serialize(expected,ManagementJson.Options)){
            this.State=updated;
        }
    }
}
