using Seamless.Database.Query;
using Seamless.Execution;

namespace Seamless.Database.Gateway.Hosting;

// 接続ごとの一時表(#名前)。tempdb 相当で、データベースが読み取り専用でも作れる。
internal sealed class TemporaryTable(IReadOnlyList<SqlColumn> columns,ResourceBudget? budget=null):IDisposable{
    private readonly ResourceReservation? memory=budget?.ReserveMemory(512+columns.Sum(static column=>256L+column.Name.Length*2L));
    public IReadOnlyList<SqlColumn> Columns{get;}=columns;
    public List<object?[]> Rows{get;}=[];

    internal int Append(IEnumerable<object?[]> rows){
        var initialCount=this.Rows.Count;
        var initialBytes=this.memory?.Bytes??0;
        try{
            foreach(var row in rows){
                if(this.memory is{} reservation){
                    reservation.Resize(checked(reservation.Bytes+64+row.Sum(static value=>value switch{
                        string text=>48L+text.Length*2L,
                        byte[] bytes=>48L+bytes.LongLength,
                        _=>48L
                    })));
                }
                this.Rows.Add(row);
            }
            return this.Rows.Count-initialCount;
        }catch{
            this.Rows.RemoveRange(initialCount,this.Rows.Count-initialCount);
            this.Rows.TrimExcess();
            this.memory?.Resize(initialBytes);
            throw;
        }
    }

    public void Dispose()=>this.memory?.Dispose();
}
