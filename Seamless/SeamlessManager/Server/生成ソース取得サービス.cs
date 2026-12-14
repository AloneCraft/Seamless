namespace Seamless.Management.Server;

/// <summary>Managerの画面から、下書きのソースに対する生成コードを取得する。</summary>
/// <remarks>製品では下書きの SDK のビルドが書き出した生成ファイルを読む。SDK のビルドが無効なら内蔵の生成器で作る。利用者のコードは実行しない。</remarks>
internal sealed class 生成ソース取得サービス(Func<DraftSdkBuilder?>? SDKビルド=null):global::Seamless.Management.Components.I生成ソース取得{
    public Task<GeneratedSourceFile[]> 取得Async(SourceSnapshot ソース,CancellationToken 取消)=>Task.Run(()=>{
        try{
            GeneratedSourceFile[] ファイル;
            if(SDKビルド?.Invoke() is{} ビルド){ファイル=ビルド.GenerateSources(ソース,取消);}
            else{ファイル=new RuntimeCompiler().GenerateSources(ソース);}
            if(!取消.IsCancellationRequested){return Task.FromResult(ファイル);}
        }catch(OperationCanceledException)when(取消.IsCancellationRequested){}
        return Task.FromCanceled<GeneratedSourceFile[]>(取消);
    },取消);
}
