using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Seamless.Management.Server;

internal interface IManagedDatabaseSourceOperations{
    bool CanOpenManagedDatabaseSource{get;}
    Task<string?> DevelopmentProjectAsync(string id,string? project,CancellationToken cancellationToken);
    Task<string> OpenManagedDatabaseSourceAsync(string id,bool visualStudio,CancellationToken cancellationToken);
    Task<bool> IsManagedSourceEditingAsync(string id,CancellationToken cancellationToken);
    Task<bool> EndManagedSourceEditingAsync(string id,CancellationToken cancellationToken);
}

public sealed partial class ManagementService{
    private static bool IsManagedSourceOwner(UserAccount user)=>user.PasswordHash.Length==0&&Can(user,"*",ManagementPermission.Manage);

    internal string ManagedSourcePath(UserAccount user,string id){
        if(!IsManagedSourceOwner(user)){throw new ManagementException("Permission","管理ソースを開くにはホスト所有者の権限が必要です。");}
        lock(this.store.Gate){
            var draft=this.FindDraft(user,id);
            var active=this.store.Read<DefinitionVersion>("active",id);
            var definition=draft?.Definition??active?.Definition??throw new ManagementException("NotFound","DBの定義がありません。");
            Require(user,this.store.CurrentDatabase(definition),ManagementPermission.Edit);
            if(draft?.DatabaseChange is{Delete:true}){throw new ManagementException("Conflict","削除予定のDBはソースを開けません。");}
            if(draft?.DatabaseChange?.RelationalSource is not null){
                throw new ManagementException("Unsupported","変換した下書きの定義は Manager で開いてください。");
            }
            if(definition.Kind!=DefinitionKind.Database||definition.Source.Files.Length!=1&&!ManagedDatabaseFiles.HasLayout(definition)){
                throw new ManagementException("Unsupported","管理ソースを開くには、DBのC#定義の先頭が DB名.cs で、ほかが追加ファイルである必要があります。");
            }
            return this.store.SaveDraftFile(draft??new(definition,user.Name,active!.AppliedDraftRevision??0,active.Version,active.CreatedAt),local:true,editing:true);
        }
    }

    internal bool IsManagedSourceEditing(UserAccount user,string id){
        lock(this.store.Gate){
            if(!IsManagedSourceOwner(user)){return false;}
            return this.store.IsEditingDraft(user.Name,id);
        }
    }

    internal bool EndManagedSourceEditing(UserAccount user,string id){
        if(!IsManagedSourceOwner(user)){throw new ManagementException("Permission","ソース編集を終了するにはホスト所有者の権限が必要です。");}
        lock(this.store.Gate){
            _=this.FindDraft(user,id);
            if(this.Records<OperationInfo>("operation").Any(item=>item.DefinitionId==id&&item.State==OperationState.Running&&this.running.ContainsKey(item.Id))){
                throw new ManagementException("Busy","公開処理の結果を確認してからソース編集を終了してください。");
            }
            return this.store.EndDraftEditing(user.Name,id);
        }
    }

    private string DevelopmentProjectRecord(string id)=>Path.Combine(this.store.Root,"development",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))+".path");

    private static SourceWorkspace OpenDevelopmentProject(string id,string selected){
        var root=DevelopmentSolution.RootFor(selected)??throw new ManagementException("NotFound","開発ソリューションを確認してください: "+selected);
        SourceWorkspace.CheckLinks(selected);
        var workspace=SourceWorkspace.Open(root);
        if(!File.Exists(selected)||workspace.Current.Definition.Id!=id||workspace.State.ProjectBinding?.ProjectPath!=selected){
            throw new ManagementException("Conflict","開発ソリューションと選択した DB の対応が一致しません。");
        }
        return workspace;
    }

    private void AlignDevelopmentPublication(UserAccount user,Draft applied,OperationInfo operation){
        if(this.TestDatabaseId is not null||!IsManagedSourceOwner(user)||applied.Owner!=user.Name||
            applied.Definition.Kind!=DefinitionKind.Database||operation.PublishedVersion is not{} version){return;}
        var id=applied.Definition.Id;
        // 公開はすでに確定している。別の版や次の下書きがあれば、再オープン時の同期に任せる。
        try{
            lock(this.store.Gate){
                var record=this.DevelopmentProjectRecord(id);
                SourceWorkspace.CheckLinks(record);
                if(!File.Exists(record)){return;}
                var active=this.store.Read<DefinitionVersion>("active",id);
                if(active is null||active.Owner!=user.Name||active.Version!=version||version!=applied.BaseVersion+1||
                    active.AppliedDraftRevision!=applied.Revision||this.store.ReadDraft(user.Name,id) is not null){return;}
                var workspace=OpenDevelopmentProject(id,File.ReadAllText(record));
                if(workspace.Current.BaseVersion!=applied.BaseVersion||workspace.Current.DraftRevision!=applied.Revision||
                    workspace.State.SavedDraftHash!=applied.Definition.Hash()){return;}
                workspace.AlignProjectPublication(active);
            }
        }catch(Exception error){
            Trace.TraceWarning("DB {0} v{1} は公開済みです。開発ソリューションを開き直して同期してください。{2}",id,version,error.Message);
        }
    }

    internal string? DevelopmentProject(UserAccount user,string id,string? project=null){
        if(!IsManagedSourceOwner(user)){throw new ManagementException("Permission","開発ソリューションはローカル所有者だけが利用できます。");}
        var record=this.DevelopmentProjectRecord(id);
        lock(this.store.Gate){
            var draft=this.FindDraft(user,id);
            var definition=draft?.Definition??this.store.Read<DefinitionVersion>("active",id)?.Definition??throw new ManagementException("NotFound","DBの定義がありません。");
            Require(user,this.store.CurrentDatabase(definition),ManagementPermission.Edit);
            if(draft?.DatabaseChange is{Delete:true}){throw new ManagementException("Conflict","削除予定の DB は開けません。");}
            SourceWorkspace.CheckLinks(record);
            var previous=File.Exists(record)?File.ReadAllText(record):null;
            var selected=project??previous;
            if(selected is null){return null;}
            _=OpenDevelopmentProject(id,selected);
            if(project is not null&&previous!=project){
                if(previous is not null&&File.Exists(previous)){throw new ManagementException("Conflict","この DB の開発ソリューションは既にあります: "+previous);}
                Directory.CreateDirectory(Path.GetDirectoryName(record)!);
                SourceWorkspace.Atomic(record,project);
            }
            if(project is not null&&draft is{BaseVersion:0}&&ManagementStore.IsPlainDatabase(draft.Definition)){
                this.store.RememberDevelopmentDraft(draft);
            }
            return selected;
        }
    }
    internal string OpenManagedDatabaseSource(UserAccount user,string id,bool visualStudio){
        var project=this.DevelopmentProject(user,id)??throw new ManagementException("NotFound","開発ソリューションを先に作成してください。");
        var root=DevelopmentSolution.RootFor(project)!;
        if(visualStudio){
            var solutions=Directory.EnumerateFiles(root,"*.slnx").Take(2).ToArray();
            if(solutions.Length!=1){throw new ManagementException("SourceEditor","開発フォルダー直下の .slnx を一つにしてください。");}
            SourceWorkspace.CheckLinks(solutions[0]);
            try{using var opened=Process.Start(new ProcessStartInfo(solutions[0]){UseShellExecute=true});}
            catch(System.ComponentModel.Win32Exception error){throw new ManagementException("SourceEditor","Visual Studio で開けませんでした。"+error.Message);}
            return solutions[0];
        }
        var executable="code";
        if(OperatingSystem.IsWindows()){
            using var registration=Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@"vscode\shell\open\command");
            var command=registration?.GetValue(null) as string;
            var end=command is not null&&command.StartsWith('"')?command.IndexOf('"',1):-1;
            if(end<=1){throw new ManagementException("SourceEditor","VS Codeのインストールを確認してください。");}
            executable=command![1..end];
            if(!Path.IsPathFullyQualified(executable)||!Path.GetFileName(executable).Equals("Code.exe",StringComparison.OrdinalIgnoreCase)||!File.Exists(executable)){
                throw new ManagementException("SourceEditor","登録されたVS Codeの実行ファイルを確認できません。");
            }
        }
        var start=new ProcessStartInfo(executable){UseShellExecute=false};
        start.ArgumentList.Add("--new-window");
        start.ArgumentList.Add("--");
        start.ArgumentList.Add(root);
        try{using var process=Process.Start(start);}
        catch(System.ComponentModel.Win32Exception error){throw new ManagementException("SourceEditor","VS Codeで開けませんでした。"+error.Message);}
        return root;
    }
}
