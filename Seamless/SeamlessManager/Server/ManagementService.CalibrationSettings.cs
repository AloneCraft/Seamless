using System.Collections.Concurrent;
using Seamless.Database;

namespace Seamless.Management.Server;

public sealed partial class ManagementService{
    internal DatabaseCalibrationSettings 校正設定を読む(UserAccount 操作者,string DB識別子){
        lock(this.store.Gate){
            var データベース=this.校正設定の対象DBを取得する(操作者,DB識別子);
            var 定義ID=データベース.Definition.Id;
            return 保存した校正設定を組み立てる(this.store.DB校正設定を読む(定義ID)) with{AutomaticCalibration=this.runtime.公開時の自動校正を使うか(定義ID)};
        }
    }

    internal DatabaseCalibrationSettings 校正設定を保存する(UserAccount 操作者,DatabaseCalibrationSettingsEdit 設定の更新内容){
        lock(this.store.Gate){
            var データベース=this.校正設定の対象DBを取得する(操作者,設定の更新内容.DatabaseId);
            var 定義ID=データベース.Definition.Id;
            if(設定の更新内容.AutomaticCalibration is{} 自動校正){
                this.runtime.公開時の自動校正を設定する(定義ID,自動校正);
                return 保存した校正設定を組み立てる(this.store.DB校正設定を読む(定義ID)) with{AutomaticCalibration=自動校正};
            }
            return 保存した校正設定を組み立てる(this.store.DB校正設定を保存する(定義ID,設定の更新内容)) with{AutomaticCalibration=this.runtime.公開時の自動校正を使うか(定義ID)};
        }
    }

    private DefinitionVersion 校正設定の対象DBを取得する(UserAccount 操作者,string DB識別子){
        操作者=this.CurrentActor(操作者);
        var データベース=this.CatalogVersion(操作者,DB識別子)??throw new ManagementException("NotFound","公開 DB がありません。");
        Require(操作者,データベース.Database,ManagementPermission.Manage);
        return データベース;
    }

    private static DatabaseCalibrationSettings 保存した校正設定を組み立てる(DB校正設定? 校正設定)=>
        new(校正設定?.設定版??0,校正設定?.許容遅延率);
}

public sealed partial class ManagementStore{
    private const string 校正設定の保存種別="databaseCalibrationSettings";
    private readonly ConcurrentDictionary<string,DB校正設定?> 校正設定一覧=new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string,bool> 自動校正一覧=new(StringComparer.Ordinal);

    internal DB校正設定? DB校正設定を読む(string 定義ID)=>
        this.校正設定一覧.GetOrAdd(定義ID,識別子=>{
            var 保存済み設定=this.Read<DatabaseCalibrationSettings>(校正設定の保存種別,識別子);
            // 自動校正の入り切りだけを保存した DB は、版が 0 で許容遅延率を持たない。
            if(保存済み設定 is null or{Revision:0,MaximumLowMemoryDelayPercent:null})
                return null;
            return new(保存済み設定.Revision,保存済み設定.MaximumLowMemoryDelayPercent
                ??throw new InvalidDataException("DB の省メモリ設定に許容遅延率がありません。"));
        });

    internal DB校正設定 DB校正設定を保存する(string 定義ID,DatabaseCalibrationSettingsEdit 設定の更新内容){
        lock(this.Gate){
            var 校正設定=DB校正設定を作成する(設定の更新内容,this.DB校正設定を読む(定義ID));
            this.Write(()=>this.Put(校正設定の保存種別,定義ID,
                new DatabaseCalibrationSettings(校正設定.設定版,校正設定.許容遅延率){
                    AutomaticCalibration=this.Read<DatabaseCalibrationSettings>(校正設定の保存種別,定義ID)?.AutomaticCalibration
                }));
            this.校正設定一覧[定義ID]=校正設定;
            this.公開校正の開始を通知する(定義ID);
            return 校正設定;
        }
    }

    /// <summary>入り切りを保存していない DB は自動校正を使う。</summary>
    internal bool 自動校正を使うか(string 定義ID)=>
        this.自動校正一覧.GetOrAdd(定義ID,識別子=>this.Read<DatabaseCalibrationSettings>(校正設定の保存種別,識別子)?.AutomaticCalibration??true);

    /// <summary>許容遅延率とその版は変えずに、自動校正の入り切りだけを同じ保存内容へ書く。</summary>
    internal void 自動校正を保存する(string 定義ID,bool 自動校正か){
        lock(this.Gate){
            this.Write(()=>this.Put(校正設定の保存種別,定義ID,
                (this.Read<DatabaseCalibrationSettings>(校正設定の保存種別,定義ID)??new(0,null)) with{AutomaticCalibration=自動校正か}));
            this.自動校正一覧[定義ID]=自動校正か;
        }
    }

    internal static DB校正設定 DB校正設定を作成する(DatabaseCalibrationSettingsEdit 設定の更新内容,DB校正設定? 現在の設定){
        if(!double.IsFinite(設定の更新内容.MaximumLowMemoryDelayPercent)||設定の更新内容.MaximumLowMemoryDelayPercent<0||設定の更新内容.ExpectedRevision<0){
            throw new ManagementException("Validation","許容遅延率には 0 以上の数値を指定してください。");
        }
        var 更新版=現在の設定?.設定版??0;
        if(設定の更新内容.ExpectedRevision!=更新版){
            throw new ManagementException("Conflict","DB 設定が更新されています。最新の設定を確認してください。");
        }
        return new(checked(更新版+1),設定の更新内容.MaximumLowMemoryDelayPercent);
    }
}
