using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Seamless.Management.Components;

/// <remarks>
/// 左ツリーのメニューから、下書きのソースに対する生成コードを読取専用で表示する。
/// 「データベース」見出しは全DB、各DBはそのDBの全ソース(利用者ファイル＋生成ファイル)。
/// 分類・スキーマ・テーブル・ビュー・関数は、対象の名前を含む生成ファイルだけに絞る。
/// 表示するのは稼働DBではなく下書きから生成した結果で、編集権限で下書きを読めるDBだけが対象になる。
/// </remarks>
public partial class 管理ワークスペース{
    [Inject]private IServiceProvider サービス{get;set;}=default!;
    private 生成コード表示状態? 生成コード;
    private CancellationTokenSource? 生成コード取消;
    private 生成コード表示状態? 定義の生成コード;
    private CancellationTokenSource? 定義生成取消;
    private (string 文書,SourceSnapshot ソース,string? 成果物,生成コード表示状態 表示)? 対象の生成コード;
    private CancellationTokenSource? 対象生成取消;

    private async Task 対象CSharpを開くAsync(管理対象 対象){
        if(対象.種類=="オブジェクト分類"&&対象.追加種類 is{} 分類){
            await this.ツリー分類選択時Async(対象.ID,対象.スキーマ,分類);
            return;
        }
        if(対象.種類=="スキーマ"){
            await this.ツリースキーマ選択時(対象.ID,対象.スキーマ);
            return;
        }
        if(this.文書一覧.TryGetValue(対象.ID,out var DB)&&this.ツリーオブジェクト(DB).FirstOrDefault(項目=>項目.Id==対象.表) is{} 選択){
            await this.ツリー項目選択時(対象.ID,選択,表示:"C#");
        }
    }

    private async Task 対象の生成コードを更新Async(){
        if(this.現在対象文書 is not{表示:"C#",対象:{} 対象} 文書||this.公開情報表示か(文書.DBID)){
            this.対象生成取消?.Cancel();
            if(this.対象の生成コード is{表示.読込中か:true} or {表示.未対応か:true}){this.対象の生成コード=null;}
            return;
        }
        var 所有=this.対象の定義文書(文書);
        var ソース=所有.読取定義.Source;
        var 成果物=所有.選択成果物?.BundleHash;
        if(this.対象の生成コード is{} 表示&&表示.文書==文書.ID&&ReferenceEquals(表示.ソース,ソース)&&表示.成果物==成果物){return;}
        this.対象生成取消?.Cancel();
        using var 取消=CancellationTokenSource.CreateLinkedTokenSource(this.寿命.Token);
        this.対象生成取消=取消;
        var 状態=new 生成コード表示状態{題名=".g.cs",DBID=文書.DBID};
        this.対象の生成コード=(文書.ID,ソース,成果物,状態);
        await this.InvokeAsync(this.StateHasChanged);
        try{
            if(this.サービス.GetService<I生成ソース取得>() is not{} 取得){
                状態.案内=表示文言.取得("このホストは生成コードの表示に対応していません（未対応）。");
                状態.未対応か=true;
                return;
            }
            var ファイル=await 所有.生成ソースを用意Async(取得,this.寿命.Token).WaitAsync(取消.Token);
            if(取消.IsCancellationRequested||!ReferenceEquals(所有.読取定義.Source,ソース)||所有.選択成果物?.BundleHash!=成果物){return;}
            var 対象指定=new 管理対象("対象",文書.DBID,対象.Id,対象.Schema);
            状態.ファイル=絞り込み(ファイル,所有,対象指定)
                .OrderByDescending(項目=>項目.Path.EndsWith("."+対象.Name+".Record.g.cs",StringComparison.Ordinal)).ToArray();
        }catch(OperationCanceledException)when(取消.IsCancellationRequested){
        }catch(Exception 例外){
            状態.案内=表示文言.取得("生成コードを作成できません: ")+例外.Message;
            状態.未対応か=true;
        }finally{
            状態.読込中か=false;
            if(ReferenceEquals(this.対象生成取消,取消)){
                this.対象生成取消=null;
                if(!this.破棄済みか){await this.InvokeAsync(this.StateHasChanged);}
            }
        }
    }

    private Task 定義の生成コード表示時Async(string DBID){
        if(!this.文書一覧.TryGetValue(DBID,out var 文書)||!this.DB定義操作の対象か(文書,this.対象選択世代)){return Task.CompletedTask;}
        if(this.定義の生成コード?.DBID==DBID){
            this.定義の生成コードを閉じる時();
            return Task.CompletedTask;
        }
        return this.生成コードを開くAsync(new("DB",DBID),true,埋め込みか:true);
    }

    private void 定義の生成コードを閉じる時(){
        this.定義生成取消?.Cancel();
        this.定義の生成コード=null;
    }

    private sealed class 生成コード表示状態{
        public required string 題名{get;init;}
        public string? DBID{get;init;}
        public GeneratedSourceFile[] ファイル{get;set;}=[];
        public List<(string DB,SourceSnapshot ソース,string? 成果物)>? 入力;
        public bool 読込中か{get;set;}=true;
        public string? 案内{get;set;}
        public bool 未対応か{get;set;}
    }

    private (GeneratedSourceFile[] ファイル,bool 読込中か,string? 案内) 生成表示内容(生成コード表示状態 表示){
        if(表示.入力 is not null)foreach(var (DB,ソース,成果物) in 表示.入力){
            if(!this.文書一覧.TryGetValue(DB,out var 文書)||!ReferenceEquals(ソース,文書.読取定義.Source)||
                成果物!=文書.選択成果物?.BundleHash||!this.権限があるか(文書.DB.Name,ManagementPermission.Edit)){
                return ([],false,表示文言.取得("下書きまたは権限が変わりました。生成コードを開き直してください。"));
            }
        }
        return (表示.ファイル,表示.読込中か,表示.案内);
    }

    private async Task 生成コードを開くAsync(管理対象 対象,bool 全ソースか,bool 埋め込みか=false){
        var 対象DB一覧=new List<CatalogDatabase>();
        string 題名;
        if(対象.種類=="分類"){
            対象DB一覧.AddRange(this.DB一覧.Where(DB=>!DB.IsSystem));
            題名=表示文言.取得("全データベースのソース");
        }else if(this.対象DB(対象) is{} DB){
            対象DB一覧.Add(DB);
            題名=DB.Name;
            var 名前=生成コード対象名(対象);
            if(名前.Length>0){題名+=" / "+名前;}
            if(全ソースか){題名+=" · "+表示文言.取得("全ソース");}else{題名+=" · "+表示文言.取得("生成コード");}
        }else{
            return;
        }
        var 状態=new 生成コード表示状態{題名=題名,DBID=対象DB一覧.Count==1?対象DB一覧[0].Id:null};
        using var 取消=CancellationTokenSource.CreateLinkedTokenSource(this.寿命.Token);
        if(埋め込みか){
            this.定義生成取消?.Cancel();
            this.定義生成取消=取消;
            this.定義の生成コード=状態;
        }else{
            this.生成コード取消?.Cancel();
            this.生成コード取消=取消;
            this.生成コード=状態;
        }
        bool 表示が一致するか()=>ReferenceEquals(埋め込みか?this.定義の生成コード:this.生成コード,状態);
        await this.InvokeAsync(this.StateHasChanged);
        var 取得=this.サービス.GetService<I生成ソース取得>();
        if(取得 is null){
            状態.読込中か=false;状態.未対応か=true;
            状態.案内=表示文言.取得("このホストは生成コードの表示に対応していません（未対応）。");
            if(埋め込みか){this.定義生成取消=null;}
            else{this.生成コード取消=null;}
            return;
        }
        var 結果=new List<GeneratedSourceFile>();var 読めないDB=new List<string>();
        try{
            foreach(var DB in 対象DB一覧){
                if(!this.権限があるか(DB.Name,ManagementPermission.Edit)){読めないDB.Add(DB.Name);continue;}
                if(!this.文書一覧.ContainsKey(DB.Id)){await this.DB文書を読み込むAsync(DB);}
                if(取消.IsCancellationRequested||!表示が一致するか()){return;}
                if(!this.文書一覧.TryGetValue(DB.Id,out var 文書)){読めないDB.Add(DB.Name);continue;}
                (状態.入力??=new(対象DB一覧.Count)).Add((DB.Id,文書.読取定義.Source,文書.選択成果物?.BundleHash));
                var ファイル=await 文書.生成ソースを用意Async(取得,this.寿命.Token).WaitAsync(取消.Token);
                if(取消.IsCancellationRequested||!表示が一致するか()){return;}
                if(埋め込みか){
                    ファイル=ファイル.Where(項目=>項目.Kind!="User"&&項目.Path.EndsWith(".g.cs",StringComparison.OrdinalIgnoreCase)).ToArray();
                }else if(!全ソースか){
                    ファイル=絞り込み(ファイル,文書,対象);
                }
                foreach(var 項目 in ファイル){
                    結果.Add(対象DB一覧.Count>1?項目 with{Path=DB.Name+"/"+項目.Path}:項目);
                }
            }
            if(取消.IsCancellationRequested||!表示が一致するか()){return;}
            状態.ファイル=結果.ToArray();
            if(読めないDB.Count>0){
                状態.未対応か=true;
                状態.案内=表示文言.取得("編集権限がないため下書きを読めないDBは表示していません（未対応）: {0}",string.Join(", ",読めないDB));
            }
        }catch(OperationCanceledException)when(取消.IsCancellationRequested){
            return;
        }catch(Exception 例外){
            状態.案内=表示文言.取得("生成コードを作成できません: ")+例外.Message;状態.未対応か=true;
        }finally{
            if(ReferenceEquals(this.定義生成取消,取消)){this.定義生成取消=null;}
            if(ReferenceEquals(this.生成コード取消,取消)){this.生成コード取消=null;}
            if(!this.破棄済みか&&表示が一致するか()){状態.読込中か=false;await this.InvokeAsync(this.StateHasChanged);}
        }
    }

    private void 生成コードを閉じる時(){this.生成コード取消?.Cancel();this.生成コード=null;}

    private static string 生成コード対象名(管理対象 対象){
        if(対象.表 is{} 表){return 表;}
        if(対象.種類=="オブジェクト分類"){
            var 名前=対象.追加種類==ツリー展開状態.スキーマ分類?表示文言.取得("スキーマ"):表示文言.取得(対象.追加種類??"");
            if(対象.スキーマ.Length>0){return 対象.スキーマ+" / "+名前;}
            return 名前;
        }
        return 対象.スキーマ;
    }

    /// <summary>対象に関係する生成ファイルだけを残す。利用者ファイルは含めない。名前は識別子の単位で照合する。</summary>
    private static GeneratedSourceFile[] 絞り込み(GeneratedSourceFile[] ファイル,文書状態 文書,管理対象 対象){
        var 名前一覧=new List<string>();
        if(対象.表 is{} 表){
            名前一覧.Add(表.Split('.').Last());
        }else if(対象.種類=="オブジェクト分類"&&対象.追加種類==ツリー展開状態.スキーマ分類){
            // 見出し「スキーマ」はすべてのスキーマの生成コード。
            名前一覧.AddRange(DatabaseDesigner.Schemas(文書.定義).Select(名前=>名前.Split('.').Last()));
        }else if(対象.種類=="オブジェクト分類"){
            var 種類=対象.追加種類??"";
            名前一覧.AddRange(DatabaseDesigner.Objects(文書.定義).Where(項目=>項目.Schema==対象.スキーマ&&(項目.Kind==種類||種類=="Function"&&項目.Kind.EndsWith("Function",StringComparison.Ordinal))).Select(項目=>項目.Name));
        }else if(対象.スキーマ.Length>0){
            名前一覧.Add(対象.スキーマ);
        }
        if(名前一覧.Count==0){return [];}
        var 照合=new Regex(@"\b("+string.Join("|",名前一覧.Distinct(StringComparer.Ordinal).Select(Regex.Escape))+@")\b",RegexOptions.CultureInvariant);
        return ファイル.Where(項目=>項目.Kind!="User"&&照合.IsMatch(項目.Text)).ToArray();
    }
}
