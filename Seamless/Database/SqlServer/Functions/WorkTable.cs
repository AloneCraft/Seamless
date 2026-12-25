using System.Text;

namespace Seamless.Database.SqlServer.Functions;

/// <summary>
/// 手続きの中だけで使う、行を入れておく表。SQL Server の表変数(@ で始まる名前)と一時表(# で始まる名前)に当たる。
/// 書き込みは1回ごとに全部か無しかで、違反はエラーの番号も本物と同じになる。
/// 取引を取り消すと、一時表の行は元へ戻り、表変数の行は残る。番号の列が付けた番号は、どちらも戻らない。
/// </summary>
/// <typeparam name="TRow">1行。列の値の組で、最後に、その行を区別する物を持つ。同じ値の行が2つあっても、別の行として残る。</typeparam>
public sealed class WorkTable<TRow>{
    private readonly IProcedureExecution sql;
    private readonly string name;
    private readonly ResultColumn[] columns;
    private readonly Func<object?[],TRow> read;
    private readonly int[][] keys;
    private readonly Func<TRow,bool>[] broken;
    private readonly int numbered=-1;
    private readonly (decimal Start,decimal Step,decimal Least,decimal Most) number;
    private List<object?[]> rows=[];
    private decimal? lastNumber;
    private bool explicitNumber;
    private bool removed;

    /// <param name="sql">手続きの窓口。取引の状態を読み、付けた番号を知らせる。</param>
    /// <param name="name">エラーに出す名前。@ か # を付けて書く。</param>
    /// <param name="columns">列の名前と型。</param>
    /// <param name="read">列の値の並びから、1行を作る。</param>
    /// <param name="keys">重なってはいけない列。主キーと一意の決まりごとに、列の名前を並べる。</param>
    /// <param name="broken">検査に反する行なら true を返す条件。</param>
    /// <param name="number">番号を自動で付ける列と、最初の番号と、増やす数。</param>
    public WorkTable(IProcedureExecution sql,string name,ResultColumn[] columns,Func<object?[],TRow> read,string[][] keys,Func<TRow,bool>[] broken,(string Column,decimal Start,decimal Step)? number=null){
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(broken);
        if(columns.Any(static column=>column.SqlType is null)){throw new ArgumentException("列には SQL の型が必要です。",nameof(columns));}
        (this.sql,this.name,this.columns,this.read,this.broken)=(sql,name,columns,read,broken);
        this.keys=Array.ConvertAll(keys,this.Positions);
        if(number is{} counted){
            this.numbered=this.Positions([counted.Column])[0];
            var type=columns[this.numbered].SqlType!;
            var (least,most)=type.Name switch{
                "tinyint"=>(0m,255m),
                "smallint"=>(short.MinValue,short.MaxValue),
                "int"=>(int.MinValue,int.MaxValue),
                "bigint"=>(long.MinValue,long.MaxValue),
                _ when Limit(type.Precision??18) is var limit=>(-limit,limit)
            };
            this.number=(counted.Start,counted.Step,least,most);
        }
        // 取引の中で作った一時表は、取り消すと表ごと無くなる。
        if(this.IsTemporary&&sql.TransactionCount>0){sql.RestoreOnRollback(this,()=>this.removed=true);}

        static decimal Limit(int precision){
            var limit=0m;
            for(var digit=0;digit<Math.Min(precision,28);digit++){limit=limit*10+9;}
            return limit;
        }
    }

    private bool IsTemporary=>this.name.StartsWith('#');

    /// <summary>いまの行。</summary>
    public global::Seamless.Collections.ISet<TRow> Rows{
        get{
            this.EnsureExists();
            return SqlProjection.ProjectRows(this.rows,this.read);
        }
    }

    /// <summary>番号の列へ、値を自分で書くか。書く間は番号を自動で付けない。</summary>
    public void AllowExplicitIdentity(bool allow){
        this.EnsureExists();
        if(this.numbered<0){throw new SqlFunctionException($"Table '{this.name}' does not have the identity property. Cannot perform SET operation.",8106);}
        this.explicitNumber=allow;
    }

    /// <summary>行を追加し、その数を返す。書かない列は NULL になる。番号の列は、書かなければ次の番号になる。</summary>
    public int Insert(string[] columns,[global::Seamless.Linq.UnorderedEnumerable]IEnumerable<object?[]> rows){
        this.EnsureWritable();
        var positions=this.Positions(columns);
        if(this.numbered>=0&&positions.Contains(this.numbered)!=this.explicitNumber){
            throw this.explicitNumber?new SqlFunctionException($"Explicit value must be specified for identity column in table '{this.name}' either when IDENTITY_INSERT is set to ON or when a replication user is inserting into a NOT FOR REPLICATION identity column.",545)
                :new SqlFunctionException($"Cannot insert explicit value for identity column in table '{this.name}' when IDENTITY_INSERT is set to OFF.",544);
        }
        // 自分の行を読んで入れることもあるので、全部読み終えてから足す。
        var added=rows.ToArray();
        var seen=this.Seen(this.rows);
        var result=new List<object?[]>(this.rows.Count+added.Length);
        result.AddRange(this.rows);
        foreach(var values in added){
            if(values.Length!=positions.Length){throw new ArgumentException("列と値の数が違います。",nameof(rows));}
            var row=new object?[this.columns.Length];
            for(var index=0;index<positions.Length;index++){row[positions[index]]=values[index];}
            // 途中の行で失敗しても、そこまでに使った番号は戻らない。
            if(this.numbered>=0){this.Number(row);}
            this.Store(row,"INSERT",Enumerable.Range(0,row.Length));
            this.AddKeys(seen,row);
            this.Check(row,"INSERT");
            result.Add(row);
        }
        this.Replace(result);
        // 番号の列が無い表へ入れると、0行でも、最後に採番した値は無くなる。
        if(this.numbered<0){this.sql.RecordIdentity(null);}
        else if(added.Length!=0){this.sql.RecordIdentity(Convert.ToDecimal(result[^1][this.numbered],global::System.Globalization.CultureInfo.InvariantCulture));}
        return added.Length;
    }
    private void Number(object?[] row){
        var (start,step,least,most)=this.number;
        if(this.explicitNumber){
            // 今までより先の番号を書いたときだけ、続きがその次からになる。
            if(row[this.numbered] is{} written&&Convert.ToDecimal(written,global::System.Globalization.CultureInfo.InvariantCulture) is var value
                &&(this.lastNumber is{} last?(value-last)*step>0:(value-start)*step>=0)){this.lastNumber=value;}
            return;
        }
        var next=this.lastNumber is{} used?used+step:start;
        var type=this.columns[this.numbered].SqlType!.Name;
        if(next<least||next>most){throw new SqlFunctionException($"Arithmetic overflow error converting IDENTITY to data type {type}.",8115);}
        this.lastNumber=next;
        row[this.numbered]=type switch{"tinyint"=>(byte)next,"smallint"=>(short)next,"int"=>(int)next,"bigint"=>(long)next,_=>(object)next};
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
            var before=this.read(result[index]);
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
        this.Replace([..result]);
        return changed.Count;
    }

    /// <summary>条件に合う行を消し、その数を返す。</summary>
    public int DeleteWhere(Func<TRow,bool> predicate){
        this.EnsureWritable();
        var kept=this.rows.Where(row=>!predicate(this.read(row))).ToList();
        var count=this.rows.Count-kept.Count;
        this.Replace(kept);
        return count;
    }

    // 行の並びは書き換えずに取り替えるので、前の並びを覚えておくだけで元へ戻せる。
    private void Replace(List<object?[]> next){
        if(this.IsTemporary&&this.sql.TransactionCount>0){
            var before=this.rows;
            this.sql.RestoreOnRollback(this,()=>this.rows=before);
        }
        this.rows=next;
    }
    private void EnsureExists(){
        if(this.removed){throw new SqlFunctionException($"Invalid object name '{this.name}'.",208);}
    }
    // 表変数は取引に入らないので、取り消ししかできない取引の中でも書ける。
    private void EnsureWritable(){
        this.EnsureExists();
        if(this.IsTemporary&&this.sql.TransactionState<0){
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
        var value=this.read(row);
        if(this.broken.Any(test=>test(value))){
            throw new SqlFunctionException($"The {operation} statement conflicted with the CHECK constraint of table '{this.name}'.",547);
        }
    }
}
