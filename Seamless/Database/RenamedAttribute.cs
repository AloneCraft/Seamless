namespace Seamless.Database;
/// <summary>表や列の名前を変えた記録。一覧で名前を変えると Schema プロジェクトに足し、DB は前の版にない記録を順に使ってデータを新しい名前へ移す。</summary>
/// <param name="stamp">記録した時刻。適用する順番と、適用済みかの判定に使う。</param>
/// <param name="table">名前を変える直前の表の経路。</param>
/// <param name="column">名前を変える直前の列の名前。表の名前を変えたときは null。</param>
/// <param name="newName">変えた後の名前。表は経路の最後の部分。</param>
[AttributeUsage(AttributeTargets.Assembly,AllowMultiple=true)]
public sealed class RenamedAttribute(long stamp,string table,string? column,string newName):Attribute{
    public long Stamp{get;}=stamp;
    public string Table{get;}=table;
    public string? Column{get;}=column;
    public string NewName{get;}=newName;
}
