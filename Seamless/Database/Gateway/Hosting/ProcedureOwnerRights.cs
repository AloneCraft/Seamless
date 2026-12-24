using Seamless.Database.Query;
namespace Seamless.Database.Gateway.Hosting;

/// <summary>
/// 所有者の権限で動く手続き(EXECUTE AS OWNER)の差し込み口。権限を切り替える機能はまだ無いので、いまは必ず断る。
/// 機能を作るときは <see cref="Implementation"/> に中身を入れる。変換済みの C# は変えなくてよい。
/// </summary>
internal static class ProcedureOwnerRights{
    /// <summary>手続きの名前を受け取り、所有者の権限へ切り替える。null の間は実行を断る。</summary>
    internal static AsyncLocal<Action<string>?> Implementation{get;}=new();

    internal static void Enter(string procedure){
        if(Implementation.Value is not{} enter){
            throw new SqlQueryException($"The procedure '{procedure}' runs with the rights of its owner. This feature is not available.",40515);
        }
        enter(procedure);
    }
}
