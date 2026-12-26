using Seamless.Database.Query;
using Seamless.Execution;

namespace Seamless.Database.SqlServer.Functions;

/// <summary>行を消さずに、同じ組の中の番号や集計を読めるようにする。SQL の OVER に当たる。</summary>
public static class SqlWindow{
    /// <summary>
    /// 行を partition の値ごとの組に分け、組の中を order の順に並べる。どの行も1回ずつ返す。
    /// </summary>
    /// <param name="rows">元の行。</param>
    /// <param name="partition">組に分ける値。null なら、全部の行が1つの組になる。NULL どうしは同じ組になる。</param>
    /// <param name="order">並べる値。文字の並び順は、指定した照合順序で決まる。</param>
    public static IEnumerable<WindowRow<TRow>> Over<TRow>([global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TRow> rows,Func<TRow,object?>? partition,
        params (Func<TRow,object?> Key,bool Descending,SqlCollation? Collation)[] order){
        using var scope=new ExecutionScope();
        // 順序の無い行も、ここで読んだ順に並んだ列として扱う。
        var read=rows.AsEnumerable();
        foreach(var group in partition is null?[read.ToArray()]:read.GroupBy(partition).Select(static group=>group.ToArray())){
            var window=new Window<TRow>(SqlTop.Sort(scope,group,order).ToArray(),order);
            for(var index=0;index<window.Rows.Length;index++){yield return new(window,index);}
        }
    }

    /// <summary>並べ終えた1つの組。</summary>
    internal sealed class Window<TRow>{
        // 同じ順位の行の、最初の番号と最後の番号。
        private readonly int[] first;
        private readonly int[] last;
        private readonly int[] dense;
        // 同じ範囲の集計は、同じ順位の行の間で1度だけ計算する。
        private readonly Dictionary<Delegate,(int From,int To,object? Value)> known=[];
        internal Window(TRow[] rows,(Func<TRow,object?> Key,bool Descending,SqlCollation? Collation)[] order){
            this.Rows=rows;
            (this.first,this.last,this.dense)=(new int[rows.Length],new int[rows.Length],new int[rows.Length]);
            var comparer=SqlTop.Comparer(order);
            var keys=Array.ConvertAll(rows,row=>Array.ConvertAll(order,key=>key.Key(row)));
            for(var index=1;index<rows.Length;index++){
                var same=comparer.Compare(keys[index-1],keys[index])==0;
                this.first[index]=same?this.first[index-1]:index;
                this.dense[index]=this.dense[index-1]+(same?0:1);
            }
            for(var index=rows.Length-1;index>=0;index--){
                this.last[index]=index+1<rows.Length&&this.first[index+1]==this.first[index]?this.last[index+1]:index;
            }
        }
        internal TRow[] Rows{get;}
        internal int First(int index)=>this.first[index];
        internal int Last(int index)=>this.last[index];
        internal int Dense(int index)=>this.dense[index];
        internal TResult Read<TResult>(int from,int to,Func<IEnumerable<TRow>,TResult> value){
            if(this.known.TryGetValue(value,out var saved)&&saved.From==from&&saved.To==to){return (TResult)saved.Value!;}
            var result=value(new ArraySegment<TRow>(this.Rows,from,Math.Max(to-from+1,0)));
            this.known[value]=(from,to,result);
            return result;
        }
    }
}

/// <summary>同じ組の行の中での、1つの行の位置。</summary>
public readonly struct WindowRow<TRow>{
    private readonly SqlWindow.Window<TRow> window;
    private readonly int index;
    internal WindowRow(SqlWindow.Window<TRow> window,int index)=>(this.window,this.index)=(window,index);
    /// <summary>元の行。</summary>
    public TRow Row=>this.window.Rows[this.index];
    /// <summary>組の中の、1から始まる番号。SQL の ROW_NUMBER。</summary>
    public long RowNumber=>this.index+1L;
    /// <summary>順位。同じ値の行は同じ順位で、次の順位はその数だけ飛ぶ。SQL の RANK。</summary>
    public long Rank=>this.window.First(this.index)+1L;
    /// <summary>順位。同じ値の行は同じ順位で、次の順位は飛ばない。SQL の DENSE_RANK。</summary>
    public long DenseRank=>this.window.Dense(this.index)+1L;
    /// <summary>offset 行だけ前の行の値。その行が無ければ missing。SQL の LAG。</summary>
    public TValue Lag<TValue>(Func<TRow,TValue> value,int offset,TValue missing)=>this.At(value,-(long)Checked(offset),missing);
    /// <summary>offset 行だけ後の行の値。その行が無ければ missing。SQL の LEAD。</summary>
    public TValue Lead<TValue>(Func<TRow,TValue> value,int offset,TValue missing)=>this.At(value,Checked(offset),missing);
    /// <summary>組の全部の行を集計する。</summary>
    public TResult Partition<TResult>(Func<IEnumerable<TRow>,TResult> value)=>this.window.Read(0,this.window.Rows.Length-1,value);
    /// <summary>行の数で決めた範囲を集計する。SQL の ROWS BETWEEN。</summary>
    /// <param name="first">範囲の始め。0 は今の行、負の数は前の行、正の数は後の行、null は組の最初。</param>
    /// <param name="last">範囲の終わり。null は組の最後。</param>
    /// <param name="value">範囲の行から求める値。</param>
    public TResult Rows<TResult>(int? first,int? last,Func<IEnumerable<TRow>,TResult> value){
        var end=this.window.Rows.Length-1;
        return this.window.Read((int)Math.Clamp(first is{} from?(long)this.index+from:0,0,end+1L),(int)Math.Clamp(last is{} to?(long)this.index+to:end,-1,end),value);
    }
    /// <summary>並べる値で決めた範囲を集計する。同じ値の行は、いつも一緒に入る。SQL の RANGE BETWEEN。</summary>
    /// <param name="fromStart">組の最初からか。false なら、今の行と同じ値の行から。</param>
    /// <param name="toEnd">組の最後までか。false なら、今の行と同じ値の行まで。</param>
    /// <param name="value">範囲の行から求める値。</param>
    public TResult Range<TResult>(bool fromStart,bool toEnd,Func<IEnumerable<TRow>,TResult> value)=>
        this.window.Read(fromStart?0:this.window.First(this.index),toEnd?this.window.Rows.Length-1:this.window.Last(this.index),value);

    private TValue At<TValue>(Func<TRow,TValue> value,long offset,TValue missing)=>
        this.index+offset is>=0 and var position&&position<this.window.Rows.Length?value(this.window.Rows[position]):missing;
    private static int Checked(int offset)=>offset>=0?offset
        :throw new SqlFunctionException("Offset parameter for Lag and Lead functions cannot be a negative value.",8730);
}
