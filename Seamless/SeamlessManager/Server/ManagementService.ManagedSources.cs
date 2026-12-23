using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Seamless.Management.Server;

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
}
