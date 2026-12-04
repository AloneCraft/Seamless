using Seamless.Database.Gateway.Hosting;

namespace Seamless.Management.Server;

public sealed partial class ManagementStore{
    private const string 公開校正予約の保存種別="published-calibration-reservation";
    private const string 公開結合校正の保存種別="published-join-calibration";
    private const string 最新の公開結合校正の保存種別="published-join-calibration-latest";
    private const string 再開用の公開結合校正の保存種別="published-join-calibration-resume";
    private const string 公開結合校正索引の保存種別="published-join-calibration-index";
    internal 前景クエリの活動 前景クエリの活動状態{get;}=new();
    internal event Action<string>? 公開校正を予約したとき;

    internal void 公開校正の開始を通知する(string 定義ID)=>this.公開校正を予約したとき?.Invoke(定義ID);

    internal string[] 公開校正対象の定義一覧(){
        lock(this.gate){return this.PlacementRecords<公開校正予約>(公開校正予約の保存種別)
            .Select(記録=>記録.DefinitionId).Where(識別子=>this.公開校正の予約を読む(識別子) is not null).ToArray();}
    }

    private void 公開校正を予約する(DefinitionVersion 公開版){
        var 識別子=公開版.Definition.Id;
        this.Put(公開校正予約の保存種別,識別子,new 公開校正予約(1,識別子,公開版.Version,公開版.ArtifactHash));
    }

    internal 公開校正予約? 公開校正の予約を読む(string 定義ID){
        lock(this.gate){
            var 校正予約=this.Read<公開校正予約>(公開校正予約の保存種別,定義ID);
            if(校正予約 is null)
                return null;
            if(校正予約.SchemaVersion!=1||校正予約.DefinitionId!=定義ID){
                throw new InvalidDataException("公開クエリの校正予約の版または定義IDが不正です。");
            }
            var 有効な値=this.Read<DefinitionVersion>("active",定義ID);
            if(有効な値 is not{Definition.Kind:DefinitionKind.Database}||
                校正予約.Version!=有効な値.Version||校正予約.ArtifactHash!=有効な値.ArtifactHash||
                this.Read<GenerationPromotion>("generationPromotion",定義ID) is not null||
                this.placementErrors.ContainsKey(定義ID)||!IsPublishedDatabasePath(有効な値)||!this.IsPresentDatabase(有効な値)){
                return null;
            }
            return 校正予約;
        }
    }

    internal 公開結合校正試行? 公開結合校正の試行を読む(公開校正対象 対象){
        lock(this.gate){return this.索引から公開結合校正を読む(最新の公開結合校正の保存種別,対象.比較の保存キーを取得する());}
    }

    internal 公開結合校正試行? 再開できる公開結合校正を読む(公開校正対象 対象){
        lock(this.gate){return this.索引から公開結合校正を読む(再開用の公開結合校正の保存種別,対象.比較の保存キーを取得する());}
    }

    private 公開結合校正試行? 索引から公開結合校正を読む(string 種別,string キー){
        if(this.Read<Guid?>(種別,キー) is not{} 識別子)
            return null;
        var 保存済み試行=this.Read<公開結合校正試行>(公開結合校正の保存種別,識別子.ToString("N"));
        return 保存済み試行?.RunId==識別子&&保存済み試行.Target.比較の保存キーを取得する()==キー?保存済み試行:
            throw new InvalidDataException("保存した公開ビューの結合校正の識別子が一致しません。");
    }

    internal 公開結合校正試行[] 公開結合校正の試行一覧を読む(DefinitionVersion 公開版){
        lock(this.gate){
            if(this.公開校正の予約を読む(公開版.Definition.Id) is not{} 校正予約||
                校正予約.Version!=公開版.Version||校正予約.ArtifactHash!=公開版.ArtifactHash)
                return [];
            var 試行履歴=this.Read<string[]>(公開結合校正索引の保存種別,索引キーを取得する(校正予約))??[];
            return 試行履歴.Select(キー=>this.索引から公開結合校正を読む(最新の公開結合校正の保存種別,キー)).OfType<公開結合校正試行>()
                .Where(校正試行=>校正試行.Target.DefinitionId==校正予約.DefinitionId&&校正試行.Target.Version==校正予約.Version&&
                    校正試行.Target.ArtifactHash==校正予約.ArtifactHash).ToArray();
        }
    }

    internal bool 公開結合校正の試行を保存する(公開校正予約 校正予約,公開結合校正試行 校正試行){
        lock(this.gate){
            if(this.公開校正の予約を読む(校正予約.DefinitionId)!=校正予約||校正試行.Target.DefinitionId!=校正予約.DefinitionId||
                校正試行.Target.Version!=校正予約.Version||校正試行.Target.ArtifactHash!=校正予約.ArtifactHash)
                return false;
            this.Write(()=>{
                this.Put(公開結合校正の保存種別,校正試行.RunId.ToString("N"),校正試行);
                var キー=校正試行.Target.比較の保存キーを取得する();
                if(校正試行.State==公開結合校正の状態.中断){
                    if(校正試行.Checkpoint is not null){this.Put(再開用の公開結合校正の保存種別,キー,校正試行.RunId);}
                    return;
                }
                if(this.Read<Guid?>(再開用の公開結合校正の保存種別,キー) is not null){
                    this.Put<Guid?>(再開用の公開結合校正の保存種別,キー,null);
                }
                var 位置=索引キーを取得する(校正予約);
                var 項目一覧=this.Read<string[]>(公開結合校正索引の保存種別,位置)??[];
                this.Put(最新の公開結合校正の保存種別,キー,校正試行.RunId);
                if(!項目一覧.Contains(キー,StringComparer.Ordinal)){this.Put(公開結合校正索引の保存種別,位置,項目一覧.Append(キー).ToArray());}
            });
            return true;
        }
    }

    private static string 索引キーを取得する(公開校正予約 校正予約)=>
        FormattableString.Invariant($"{校正予約.DefinitionId}:{校正予約.Version}:{校正予約.ArtifactHash}");
}
