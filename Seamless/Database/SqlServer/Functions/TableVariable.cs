using Seamless.Collections;

namespace Seamless.Database.SqlServer.Functions;

/// <summary>SQL Server の表変数(@t)。取引に入らないので、取り消しても行は残り、取り消ししかできない取引の中でも書ける。</summary>
/// <typeparam name="TRow">1行。作るときの引数が列の順に並ぶ record struct。</typeparam>
public sealed class TableVariable<TRow>:SqlServerWorkRows<TRow> where TRow:struct{
    /// <param name="sql">手続きの窓口。付けた番号を知らせる。</param>
    /// <param name="name">エラーに出す名前。@ を付けて書く。</param>
    /// <param name="columns">列の名前と型。行の型と同じ順に並べる。</param>
    /// <param name="keys">重なってはいけない列。主キーと一意の決まりごとに、列の名前を並べる。</param>
    /// <param name="broken">検査に反する行なら true を返す条件。</param>
    /// <param name="number">番号を自動で付ける列と、最初の番号と、増やす数。</param>
    public TableVariable(IProcedureExecution sql,string name,ResultColumn[] columns,string[][] keys,Func<TRow,bool>[] broken,(string Column,decimal Start,decimal Step)? number=null)
        :base(sql,name,columns,keys,broken,number){}

    /// <summary>いまの行。</summary>
    public IUnorderedEnumerable<TRow> Rows=>this.Read();
    /// <summary>行を足し、その数を返す。<paramref name="columns"/> には、値を書く列を並べる。番号の列は、書かなければ次の番号になる。</summary>
    public int Insert(string[] columns,[global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TRow> rows)=>this.InsertRows(columns,rows);
    /// <summary>条件に合う行を変え、その数を返す。値は、どれも変える前の行から決まる。</summary>
    public int UpdateWhere(Func<TRow,bool> predicate,Func<TRow,TRow> change)=>this.UpdateRows(predicate,change);
    /// <summary>条件に合う行を消し、その数を返す。</summary>
    public int DeleteWhere(Func<TRow,bool> predicate)=>this.DeleteRows(predicate);
    /// <summary>相手の行と照合して書く。続けて相手と決まりを書き、最後に Execute を呼ぶ。</summary>
    public MergeTarget<TRow> Merge()=>new(new Merger(this.MergeRows),"",this.Name);
}
