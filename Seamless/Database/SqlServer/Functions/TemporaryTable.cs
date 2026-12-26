using Seamless.Collections;

namespace Seamless.Database.SqlServer.Functions;

/// <summary>SQL Server の一時表(#t)。取引を取り消すと、行は元へ戻る。番号の列が付けた番号は戻らない。</summary>
/// <typeparam name="TRow">1行。作るときの引数が列の順に並ぶ record struct。</typeparam>
public sealed class TemporaryTable<TRow>:SqlServerWorkRows<TRow> where TRow:struct{
    private bool removed;

    /// <param name="sql">手続きの窓口。取引の状態を読み、付けた番号を知らせる。</param>
    /// <param name="name">エラーに出す名前。# を付けて書く。</param>
    /// <param name="columns">列の名前と型。行の型と同じ順に並べる。</param>
    /// <param name="keys">重なってはいけない列。主キーと一意の決まりごとに、列の名前を並べる。</param>
    /// <param name="broken">検査に反する行なら true を返す条件。</param>
    /// <param name="number">番号を自動で付ける列と、最初の番号と、増やす数。</param>
    public TemporaryTable(IProcedureExecution sql,string name,ResultColumn[] columns,string[][] keys,Func<TRow,bool>[] broken,(string Column,decimal Start,decimal Step)? number=null)
        :base(sql,name,columns,keys,broken,number){
        // 取引の中で作った一時表は、取り消すと表ごと無くなる。
        if(sql.TransactionCount>0){sql.RestoreOnRollback(this,()=>this.removed=true);}
    }

    /// <summary>いまの行。</summary>
    public IUnorderedEnumerable<TRow> Rows{
        get{
            this.EnsureExists();
            return this.Read();
        }
    }
    /// <summary>番号の列へ、値を自分で書くか。書く間は番号を自動で付けない。</summary>
    public void AllowExplicitIdentity(bool allow){
        this.EnsureExists();
        this.AllowNumbers(allow);
    }
    /// <summary>行を足し、その数を返す。<paramref name="columns"/> には、値を書く列を並べる。番号の列は、書かなければ次の番号になる。</summary>
    public int Insert(string[] columns,[global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TRow> rows){
        this.BeforeWrite();
        return this.InsertRows(columns,rows);
    }
    /// <summary>条件に合う行を変え、その数を返す。値は、どれも変える前の行から決まる。</summary>
    public int UpdateWhere(Func<TRow,bool> predicate,Func<TRow,TRow> change){
        this.BeforeWrite();
        return this.UpdateRows(predicate,change);
    }
    /// <summary>条件に合う行を消し、その数を返す。</summary>
    public int DeleteWhere(Func<TRow,bool> predicate){
        this.BeforeWrite();
        return this.DeleteRows(predicate);
    }
    /// <summary>TRUNCATE TABLE。行を全部消し、番号を最初の値に戻す。手続きの Complete に渡せるように、行数の 0 を返す。</summary>
    public int Truncate(){
        if(this.removed){throw new SqlFunctionException($"Cannot find the object \"{this.Name}\" because it does not exist or you do not have permissions.",4701);}
        this.BeforeWrite();
        return this.TruncateRows();
    }
    /// <summary>相手の行と照合して書く。続けて相手と決まりを書き、最後に Execute を呼ぶ。</summary>
    public MergeTarget<TRow> Merge()=>new(new Merger(merge=>{
        this.BeforeWrite();
        return this.MergeRows(merge);
    }),"",this.Name);

    private void EnsureExists(){
        if(this.removed){throw new SqlFunctionException($"Invalid object name '{this.Name}'.",208);}
    }
    private void BeforeWrite(){
        this.EnsureExists();
        if(this.Sql.TransactionState<0){
            throw new SqlFunctionException("The current transaction cannot be committed and cannot support operations that write to the log file. Roll back the transaction.",3930);
        }
        this.KeepsReplaced=this.Sql.TransactionCount>0;
        if(this.KeepsReplaced){
            var restore=this.Remember();
            // 行数が同じまま中身が戻ることもあるので、キーはいつも作り直す。
            this.Sql.RestoreOnRollback(this,()=>{
                restore();
                this.ForgetKeys();
            });
        }
    }
}
