using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace Seamless.Management.Server;
public static partial class Program{
    private const string MigrationHelp="""
        別の版の .NET や保存形式の管理領域を、まるごと移す: migrate-database --root <停止中の古い管理領域> --destination <隣の、まだないフォルダー> --verifier <古い版の .NET と依存 DLL で動かす実行ファイル>。古い管理領域は変えません。途中で止まったら、同じ命令で最初からやり直します。
        移した後の確認: 新しい管理領域で serve を実行します。切り替えるまでは読み取りだけができます。
        切り替え: switch-database-migration --root <停止中の新しい管理領域> [--config <起動設定ファイル>]。起動設定ファイルの管理領域と証明書の場所を書き換えます。
        取り消し: revert-database-migration --root <停止中の新しい管理領域> [--discard-new-changes]。起動設定も古い管理領域に戻します。
        切り替えた後に古い管理領域を消す: delete-migrated-source --root <停止中の新しい管理領域>。バックアップは残します。自動では消しません。
        """;
    /// <summary>移行の命令なら実行して、終了コードを返す。ほかの命令なら null。</summary>
    private static int? RunMigration(string command,Func<string,string> required,Func<string,string?> optional,bool discardsChanges){
        if(command is not ("migrate-database" or "switch-database-migration" or "revert-database-migration" or "delete-migrated-source" or DatabaseMigration.SettleCommand or DatabaseMigration.ExportCommand)){
            return null;
        }else{
        }
        Console.OutputEncoding=new UTF8Encoding(false);
        var root=required("--root");
        if(command==DatabaseMigration.ExportCommand){
            // 標準出力は行を渡すのに使うので、ほかの部品が書く文字は標準エラーへ回す
            using var output=Console.OpenStandardOutput();
            using var requests=Console.OpenStandardInput();
            Console.SetOut(Console.Error);
            DatabaseMigration.ServeSystem(root,requests,output);
            return 0;
        }else{
        }
        using var cancellation=new CancellationTokenSource();
        ConsoleCancelEventHandler cancel=(_,eventArgs)=>{
            eventArgs.Cancel=true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress+=cancel;
        try{
            if(command==DatabaseMigration.SettleCommand){
                var output=Console.Out;
                Console.SetOut(Console.Error);
                output.WriteLine(DatabaseMigration.Settle(root,cancellation.Token));
                output.Flush();
                return 0;
            }else{
            }
            var result=command switch{
                "migrate-database"=>DatabaseMigration.Run(root,required("--destination"),required("--verifier"),static text=>Console.Error.WriteLine(text),cancellation.Token),
                "switch-database-migration"=>DatabaseMigration.Switch(root,optional("--config")),
                "revert-database-migration"=>DatabaseMigration.Revert(root,discardsChanges),
                _=>DatabaseMigration.DeleteSource(root,cancellation.Token)
            };
            Console.WriteLine(JsonSerializer.Serialize(result,new JsonSerializerOptions(ManagementJson.Options){
                WriteIndented=true,Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,Converters={new JsonStringEnumConverter()}
            }));
            return 0;
        }finally{
            Console.CancelKeyPress-=cancel;
        }
    }
}
