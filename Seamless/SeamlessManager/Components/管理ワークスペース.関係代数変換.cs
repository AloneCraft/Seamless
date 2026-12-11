using Seamless.Management.Server;

namespace Seamless.Management.Components;

public partial class 管理ワークスペース{
    private CatalogDatabase? 関係代数変換元;
    private RelationalConversionPreview? 関係代数変換下見;
    private string 関係代数変換先名="";

    private bool 関係代数変換を開けるか(CatalogDatabase? DB)=>
        DB is{Version:>0,IsSystem:false,DefinitionId.Length:>0}&&this.DB一括適用対応か&&this.DB作成できるか
        &&this.管理操作 is IRelationalConversionOperations{CanConvertRelations:true}
        &&this.権限があるか(DB.Name,ManagementPermission.View|ManagementPermission.Edit);

    private Task 関係代数変換を開くAsync(CatalogDatabase DB){
        this.関係代数変換元=DB;
        this.関係代数変換先名=DB.Name+"_Rel";
        this.関係代数変換下見=null;
        return Task.CompletedTask;
    }

    private void 関係代数変換を閉じる(){
        this.関係代数変換元=null;
        this.関係代数変換下見=null;
    }

    private Task 関係代数変換を下見Async()=>this.処理Async(async()=>{
        if(this.関係代数変換元 is not{} DB||this.管理操作 is not IRelationalConversionOperations 操作){return;}
        this.関係代数変換下見=null;
        var 名前=this.関係代数変換先名.Trim();
        if(!this.DB名が使えるか(null,名前)){
            throw new ManagementException("Validation","変換先には、使用できる別の DB 名を入力してください。");
        }
        this.関係代数変換下見=await 操作.PreviewRelationsAsync(DB.DefinitionId,DB.Version,名前,this.寿命.Token);
    },"関係代数への変換内容を確認中…");

    private bool 関係代数下書き保存可能か=>this.関係代数変換下見 is{} 下見
        &&下見.Target.Database==this.関係代数変換先名.Trim()
        &&(下見.Tables.Any(項目=>項目.UnsupportedReason is null)||下見.Queries.Any(項目=>項目.RelationalCode is not null));

    private Task 関係代数下書きを保存Async()=>this.処理Async(async()=>{
        if(!this.関係代数下書き保存可能か||this.管理操作 is not IRelationalConversionOperations 操作){return;}
        var 保存=await 操作.SaveRelationsAsync(this.関係代数変換下見!,this.寿命.Token);
        this.関係代数変換を閉じる();
        await this.未公開DBを読むAsync();
        var ID="db:"+保存.Definition.Id;
        await this.DBを開くAsync(ID);
        await this.DBツリーを開閉Async(ID,true);
        this.案内=表示文言.取得("データベースを下書きに追加しました。");
    },"関係代数の下書きを保存中…");
}
