using System.Text;
using Seamless.Database.Query;

namespace Seamless.Database.SqlServer.Functions;

/// <summary>
/// 手続きの中だけで使う、行を入れておく表。SQL Server の表変数(@ で始まる名前)と一時表(# で始まる名前)に当たる。
/// 書き込みは1回ごとに全部か無しかで、違反はエラーの番号も本物と同じになる。取引を取り消しても、行は戻らない。
/// </summary>
/// <typeparam name="TRow">1行。列の値の組。列が1つだけなら <see cref="ValueTuple{T}"/>。</typeparam>
public sealed class WorkTable<TRow>{
    private readonly string name;
    private readonly ResultColumn[] columns;
    private readonly int[][] keys;
    private readonly Func<TRow,bool>[] broken;
    private readonly Func<short>? transactionState;
    // 値は、列の SQL の型(長さ、照合順序、空白の扱い)に合わせてから入れる。どの型かは実行時の列の指定で決まるので、列の順の値の並びで持つ。
    private List<object?[]> rows=[];

    /// <param name="name">エラーに出す名前。@ か # を付けて書く。</param>
    /// <param name="columns">列の名前と型。</param>
    /// <param name="keys">重なってはいけない列。主キーと一意の決まりごとに、列の名前を並べる。</param>
    /// <param name="broken">検査に反する行なら true を返す条件。</param>
    /// <param name="transactionState">いまの取引の状態。負なら書き込めない。表変数は取引に入らないので渡さない。</param>
    public WorkTable(string name,ResultColumn[] columns,string[][] keys,Func<TRow,bool>[] broken,Func<short>? transactionState=null){
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(broken);
        if(columns.Any(static column=>column.SqlType is null)){throw new ArgumentException("列には SQL の型が必要です。",nameof(columns));}
        if(columns.Length!=RowValues<TRow>.Count){throw new ArgumentException($"列が {columns.Length} 個、行の値が {RowValues<TRow>.Count} 個です。",nameof(columns));}
        (this.name,this.columns,this.broken,this.transactionState)=(name,columns,broken,transactionState);
        this.keys=Array.ConvertAll(keys,this.Positions);
    }

    /// <summary>いまの行。値が同じ行も、別の行として残る。</summary>
    [global::Seamless.Linq.UnorderedEnumerable]
    public IEnumerable<TRow> Rows=>this.rows.Select(RowValues<TRow>.Create);

    /// <summary>行を追加し、その数を返す。書かない列は NULL になる。行は、書く列が2つ以上なら値の組、1つならその値そのもの、無ければ <see cref="ValueTuple"/>。</summary>
    public int Insert<TValues>(string[] columns,[global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TValues> rows){
        this.EnsureWritable();
        var positions=this.Positions(columns);
        if(positions.Length!=RowValues<TValues>.Count){throw new ArgumentException("列と値の数が違います。",nameof(rows));}
        // 自分の行を読んで入れることもあるので、全部読み終えてから足す。
        var added=rows.Select(RowValues<TValues>.Read).ToArray();
        var seen=this.Seen(this.rows);
        var result=new List<object?[]>(this.rows.Count+added.Length);
        result.AddRange(this.rows);
        foreach(var values in added){
            var row=new object?[this.columns.Length];
            for(var index=0;index<positions.Length;index++){row[positions[index]]=values[index];}
            this.Store(row,"INSERT",Enumerable.Range(0,row.Length));
            this.AddKeys(seen,row);
            this.Check(row,"INSERT");
            result.Add(row);
        }
        this.rows=result;
        return added.Length;
    }

    /// <summary>条件に合う行の列を変え、その数を返す。値は、どれも変える前の行から決まる。</summary>
    public int UpdateWhere(Func<TRow,bool> predicate,params (string Column,Func<TRow,object?> Value)[] values)=>this.UpdateWhere(predicate,null,values);

    /// <summary>条件に合う行の列を変え、その数を返す。変える前の行ごとに、先に each を呼ぶ。</summary>
    public int UpdateWhere(Func<TRow,bool> predicate,Action<TRow>? each,params (string Column,Func<TRow,object?> Value)[] values){
        this.EnsureWritable();
        var positions=this.Positions(Array.ConvertAll(values,static item=>item.Column));
        var result=this.rows.ToArray();
        var changed=new List<int>();
        for(var index=0;index<result.Length;index++){
            var before=RowValues<TRow>.Create(result[index]);
            if(!predicate(before)){continue;}
            each?.Invoke(before);
            var row=(object?[])result[index].Clone();
            for(var item=0;item<values.Length;item++){row[positions[item]]=values[item].Value(before);}
            result[index]=row;
            changed.Add(index);
        }
        // キーを変えるときは、行を入れ替えただけなら重ならないように、全部の行を変えた後で比べる。
        var keyed=this.keys.Any(key=>key.Any(positions.Contains));
        if(keyed){
            foreach(var index in changed){this.Store(result[index],null,positions);}
            this.Seen(result);
        }
        foreach(var index in changed){
            this.Store(result[index],"UPDATE",positions);
            this.Check(result[index],"UPDATE");
        }
        this.rows=[..result];
        return changed.Count;
    }

    /// <summary>条件に合う行を消し、その数を返す。</summary>
    public int DeleteWhere(Func<TRow,bool> predicate){
        this.EnsureWritable();
        var kept=this.rows.Where(row=>!predicate(RowValues<TRow>.Create(row))).ToList();
        var count=this.rows.Count-kept.Count;
        this.rows=kept;
        return count;
    }

    private void EnsureWritable(){
        if(this.transactionState?.Invoke()<0){
            throw new SqlFunctionException("The current transaction cannot be committed and cannot support operations that write to the log file. Roll back the transaction.",3930);
        }
    }
    private int[] Positions(string[] names)=>Array.ConvertAll(names,name=>Array.FindIndex(this.columns,column=>column.Name==name) is>=0 and var position
        ?position:throw new ArgumentException($"列 {name} が {this.name} にありません。",nameof(names)));

    // 値を列の型に合わせる。operation が null なら、キーを比べるためだけに合わせ、エラーにしない。
    private void Store(object?[] row,string? operation,IEnumerable<int> positions){
        var written=positions.Order().Distinct().ToArray();
        if(operation is not null){
            foreach(var index in written){
                if(row[index] is null&&!this.columns[index].IsNullable){
                    throw new SqlFunctionException($"Cannot insert the value NULL into column '{this.columns[index].Name}', table '{this.name}'; column does not allow nulls. {operation} fails.",515);
                }
            }
        }
        foreach(var index in written){row[index]=this.Fit(row[index],this.columns[index],operation is not null);}
    }
    private object? Fit(object? value,ResultColumn column,bool strict){
        var type=column.SqlType!;
        var length=type.Length is>=0 and var limit?limit:int.MaxValue;
        switch(value){
            // 式の中では、日付は DateTime で計算する。
            case DateOnly date:return date.ToDateTime(TimeOnly.MinValue);
            case string text:{
                if(type.Name is "varchar" or "char"&&text.Any(static letter=>letter>'\x7F')){
                    // 文字コードに無い文字は ? になる。
                    var encoding=SqlCollation.Get(type.Collation!).Encoding;
                    var bytes=encoding.GetBytes(text);
                    if(bytes.Length>length&&bytes.AsSpan(length).ContainsAnyExcept((byte)' ')){return strict?throw this.Truncated(column,text):text;}
                    text=encoding.GetString(bytes);
                    if(type.Name=="char"&&bytes.Length<length){text+=new string(' ',length-bytes.Length);}
                    else if(bytes.Length>length){text=text.TrimEnd(' ')+new string(' ',length-encoding.GetByteCount(text.TrimEnd(' ')));}
                    return text;
                }
                if(text.Length>length){
                    // 後ろの空白だけが入らないときは、切って入れる。
                    if(text.AsSpan(length).ContainsAnyExcept(' ')){return strict?throw this.Truncated(column,text):text;}
                    text=text[..length];
                }
                return type.Name is "char" or "nchar"?text.PadRight(length):text;
            }
            case byte[] bytes:{
                if(bytes.Length>length){
                    if(bytes.AsSpan(length).ContainsAnyExcept((byte)0)){return strict?throw this.Truncated(column,"0x"+Convert.ToHexString(bytes)):bytes;}
                    return bytes[..length];
                }
                return type.Name=="binary"?SqlVariable.Binary(bytes,length):bytes;
            }
            default:return value;
        }
    }
    private SqlFunctionException Truncated(ResultColumn column,string value){
        var limit=Math.Max(column.SqlType!.Length??0,0);
        return new($"String or binary data would be truncated in table '{this.name}', column '{column.Name}'. Truncated value: '{(value.Length>limit?value[..limit]:value)}'.",2628);
    }

    private HashSet<string>[] Seen(IEnumerable<object?[]> rows){
        var seen=Array.ConvertAll(this.keys,static _=>new HashSet<string>(StringComparer.Ordinal));
        foreach(var row in rows){this.AddKeys(seen,row);}
        return seen;
    }
    // 重なりは、列の照合順序で比べる。NULL どうしも同じとみなす。
    private void AddKeys(HashSet<string>[] seen,object?[] row){
        for(var index=0;index<seen.Length;index++){
            var text=new StringBuilder();
            foreach(var column in this.keys[index]){
                var part=this.Comparable(row[column],this.columns[column]);
                text.Append(part?.Length??-1).Append(':').Append(part);
            }
            if(!seen[index].Add(text.ToString())){
                var values=string.Join(", ",this.keys[index].Select(column=>row[column] switch{null=>"<NULL>",IFormattable value=>value.ToString(null,global::System.Globalization.CultureInfo.InvariantCulture),var value=>value}));
                throw new SqlFunctionException($"Violation of PRIMARY KEY or UNIQUE KEY constraint. Cannot insert duplicate key in object '{this.name}'. The duplicate key value is ({values}).",2627){Severity=14};
            }
        }
    }
    private string? Comparable(object? value,ResultColumn column)=>value switch{
        null=>null,
        string text=>SqlCollation.Get(column.SqlType!.Collation!).GroupKey(text),
        // 2進は、短い方の後ろに 0 があるとみなして比べる。
        byte[] bytes=>Convert.ToHexString(bytes.AsSpan().TrimEnd((byte)0)),
        decimal number=>(number/1.0000000000000000000000000000m).ToString(global::System.Globalization.CultureInfo.InvariantCulture),
        double number=>(number==0?0:number).ToString("R",global::System.Globalization.CultureInfo.InvariantCulture),
        float number=>(number==0?0:number).ToString("R",global::System.Globalization.CultureInfo.InvariantCulture),
        DateTime time=>time.Ticks.ToString(global::System.Globalization.CultureInfo.InvariantCulture),
        DateTimeOffset time=>time.UtcTicks.ToString(global::System.Globalization.CultureInfo.InvariantCulture),
        IFormattable other=>other.ToString(null,global::System.Globalization.CultureInfo.InvariantCulture),
        _=>value.ToString()
    };
    private void Check(object?[] row,string operation){
        if(this.broken.Length==0){return;}
        var value=RowValues<TRow>.Create(row);
        if(this.broken.Any(test=>test(value))){
            throw new SqlFunctionException($"The {operation} statement conflicted with the CHECK constraint of table '{this.name}'.",547);
        }
    }
}
