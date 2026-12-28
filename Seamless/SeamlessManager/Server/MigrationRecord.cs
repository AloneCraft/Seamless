using System.Text.Json;
using System.Text.Json.Serialization;
namespace Seamless.Management.Server;
/// <summary>移した管理領域が、移行のどこまで進んだか。</summary>
internal enum MigrationState{
    /// <summary>作りかけ。移行の命令だけが開ける。</summary>
    Building,
    /// <summary>移し終えた。切り替えるまで、読み取りだけができる。</summary>
    Checking,
    /// <summary>新しい側に切り替えた。</summary>
    Switched,
    /// <summary>取り消した。もう開けない。</summary>
    Reverted,
    /// <summary>古い側を消している途中。</summary>
    SourceDeleting,
    /// <summary>古い側を消し終えた。</summary>
    SourceDeleted
}
/// <summary>
/// 移した新しい管理領域に置く、移行の記録。古い管理領域には何も書かない。
/// 設計：Document/refactoring-designs/20261226-版が変わったときのDBの移行.md の5章「管理領域ごとの移行」
/// </summary>
/// <param name="Source">古い管理領域。</param>
/// <param name="Work">古い管理領域の写しの置き場。移している間だけある。</param>
/// <param name="Fingerprint">移したときの、古い管理領域のファイルの一覧の値。切り替えと削除の前に、変わっていないことを確かめる。</param>
/// <param name="Notes">移さなかった物。</param>
/// <param name="Config">切り替えた起動設定ファイル。</param>
/// <param name="UsedAt">切り替えた後、初めて書き込める状態で開いた時刻。この後で取り消すと、新しい側の変更が失われる。</param>
internal sealed record MigrationRecord(MigrationState State,string Source,string Work,string Fingerprint,DateTimeOffset StartedAt,string[] Notes,string? Config=null,DateTimeOffset? UsedAt=null){
    internal const string FileName="migration.json";
    private static readonly JsonSerializerOptions Json=new(ManagementJson.Options){
        WriteIndented=true,Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,Converters={new JsonStringEnumConverter()}
    };
    /// <summary>移行の記録。移した管理領域でなければ null。</summary>
    internal static MigrationRecord? Read(string root){
        var path=Path.Combine(root,FileName);
        SourceWorkspace.CheckLinks(path);
        if(!File.Exists(path)){
            return null;
        }else{
        }
        try{
            var record=JsonSerializer.Deserialize<MigrationRecord>(File.ReadAllText(path),Json);
            if(record is not {Source.Length:>0,Work.Length:>0,Fingerprint:not null,Notes:not null}||!Enum.IsDefined(record.State)){
                throw new InvalidDataException($"移行の記録の中身が足りません。場所: {path}");
            }else{
                return record;
            }
        }catch(JsonException error){
            throw new InvalidDataException($"移行の記録を読めません。{error.Message} 場所: {path}",error);
        }
    }
    internal MigrationRecord Write(string root){
        SourceWorkspace.Atomic(Path.Combine(root,FileName),JsonSerializer.Serialize(this,Json));
        return this;
    }
    /// <summary>管理領域を開いてよいかを確かめる。</summary>
    /// <returns>書き込みを断る理由。断らないなら null。</returns>
    internal static string? CheckOpen(string root){
        switch(Read(root)?.State){
            case MigrationState.Building:
                throw new ManagementException("MigrationUnfinished",$"この管理領域は、移行の途中です。migrate-database をもう一度実行すると、最初からやり直します。古い管理領域は変わっていません。場所: {root}");
            case MigrationState.Reverted:
                throw new ManagementException("MigrationReverted",$"この管理領域への移行は取り消しました。古い管理領域を使ってください。取り消しの途中で止まったときは、revert-database-migration をもう一度実行してください。場所: {root}");
            case MigrationState.Checking:
                return "移行の後の確認中なので、読み取りだけができます。書き込むには、サーバーを止めて switch-database-migration で切り替えてください。";
            default:
                return null;
        }
    }
    /// <summary>切り替えた後に初めて書き込める状態で開いたことを残す。</summary>
    internal static void MarkUsed(string root){
        if(Read(root) is {State:MigrationState.Switched,UsedAt:null} record){
            _=(record with{UsedAt=DateTimeOffset.UtcNow}).Write(root);
        }else{
        }
    }
}
