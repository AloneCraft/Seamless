using System.Globalization;
using System.Linq.Expressions;
using Seamless.Database.Query;

namespace Seamless.Database.SqlServer.Functions;

/// <summary>
/// SQL Server の表変数と一時表に共通の決まり。書き込みは1回ごとに全部か無しかで、違反はエラーの番号も本物と同じになる。
/// 取引の扱いだけが違うので、書き込みの入口は <see cref="TableVariable{TRow}"/> と <see cref="TemporaryTable{TRow}"/> が別々に持つ。
/// </summary>
/// <typeparam name="TRow">1行。作るときの引数が列の順に並ぶ record struct。</typeparam>
public abstract class SqlServerWorkRows<TRow>:WorkRows<TRow> where TRow:struct{
    private readonly WorkRules<TRow> rules;
    private readonly Func<TRow,bool>[] broken;
    private readonly int numbered=-1;
    private readonly (decimal Start,decimal Step,decimal Least,decimal Most) number;
    private decimal? lastNumber;
    private bool explicitNumber;

    private protected SqlServerWorkRows(IProcedureExecution sql,string name,ResultColumn[] columns,string[][] keys,Func<TRow,bool>[] broken,(string Column,decimal Start,decimal Step)? number)
        :this(sql,new WorkRules<TRow>(name,columns,keys),broken,number){}
    private SqlServerWorkRows(IProcedureExecution sql,WorkRules<TRow> rules,Func<TRow,bool>[] broken,(string Column,decimal Start,decimal Step)? number):base(sql.WorkScope,rules.KeyCount,rules.KeyOf){
        ArgumentNullException.ThrowIfNull(broken);
        (this.Sql,this.rules,this.broken)=(sql,rules,broken);
        if(number is{} counted){
            this.numbered=rules.Position(counted.Column);
            var type=rules.TypeOf(this.numbered);
            var (least,most)=type.Name switch{
                "tinyint"=>(0m,255m),
                "smallint"=>(short.MinValue,short.MaxValue),
                "int"=>(int.MinValue,int.MaxValue),
                "bigint"=>(long.MinValue,long.MaxValue),
                _ when Limit(type.Precision??18) is var limit=>(-limit,limit)
            };
            this.number=(counted.Start,counted.Step,least,most);
        }

        static decimal Limit(int precision){
            var limit=0m;
            for(var digit=0;digit<Math.Min(precision,28);digit++){limit=limit*10+9;}
            return limit;
        }
    }
    private protected IProcedureExecution Sql{get;}
    private protected string Name=>this.rules.Name;

    private protected void AllowNumbers(bool allow){
        if(this.numbered<0){throw new SqlFunctionException($"Table '{this.Name}' does not have the identity property. Cannot perform SET operation.",8106);}
        this.explicitNumber=allow;
    }

    /// <summary>行を足し、その数を返す。1行ごとに、NULL、長さ、キー、検査の順に調べる。</summary>
    private protected int InsertRows(string[] columns,IEnumerable<TRow> rows){
        if(this.numbered>=0&&Array.Exists(columns,column=>this.rules.Position(column)==this.numbered)!=this.explicitNumber){
            throw this.explicitNumber?new SqlFunctionException($"Explicit value must be specified for identity column in table '{this.Name}' either when IDENTITY_INSERT is set to ON or when a replication user is inserting into a NOT FOR REPLICATION identity column.",545)
                :new SqlFunctionException($"Cannot insert explicit value for identity column in table '{this.Name}' when IDENTITY_INSERT is set to OFF.",544);
        }
        // 自分の行を読んで入れることもあるので、全部読み終えてから足す。
        var copied=rows is TRow[]?null:this.Copy(rows);
        try{
            var before=this.Count;
            TRow last=default;
            try{
                foreach(var item in copied?.Read(copied.Count)??rows){
                    // 途中の行で失敗しても、そこまでに使った番号は戻らない。
                    last=this.rules.Store(this.numbered>=0?this.Numbered(item):item,"INSERT");
                    if(this.TryFindDuplicate(last,out var key)){throw this.rules.Duplicate(last,key);}
                    this.Check(last,"INSERT");
                    this.Append(last);
                }
            }catch{
                this.ForgetKeys();
                this.Truncate(before);
                throw;
            }
            var added=checked((int)(this.Count-before));
            // 番号の列が無い表へ入れると、0行でも、最後に採番した値は無くなる。
            if(this.numbered<0){this.Sql.RecordIdentity(null);}
            else if(added!=0){this.Sql.RecordIdentity(WorkRules<TRow>.NumberOf(last,this.numbered));}
            return added;
        }finally{copied?.Dispose();}
    }
    private TRow Numbered(TRow row){
        var (start,step,least,most)=this.number;
        if(this.explicitNumber){
            // 今までより先の番号を書いたときだけ、続きがその次からになる。
            if(WorkRules<TRow>.NumberOf(row,this.numbered) is{} value&&(this.lastNumber is{} last?(value-last)*step>0:(value-start)*step>=0)){this.lastNumber=value;}
            return row;
        }
        var next=this.lastNumber is{} used?used+step:start;
        if(next<least||next>most){throw new SqlFunctionException($"Arithmetic overflow error converting IDENTITY to data type {this.rules.TypeOf(this.numbered).Name}.",8115);}
        this.lastNumber=next;
        return WorkRules<TRow>.WithNumber(row,this.numbered,next);
    }

    /// <summary>条件に合う行を変え、その数を返す。値は、どれも変える前の行から決まる。</summary>
    private protected int UpdateRows(Func<TRow,bool> predicate,Func<TRow,TRow> change){
        using var positions=this.Find(predicate);
        if(positions.Count==0){return 0;}
        using var changed=this.Copy(Changed());
        // キーを変えるときは、行を入れ替えただけなら重ならないように、全部の行を変えた後で比べる。
        using var compared=this.HasKeys?this.Copy(changed.Read(changed.Count).Select(this.rules.Fit)):null;
        try{
            if(compared is not null&&this.TryFindDuplicate(positions,compared,out var key,out var duplicate)){throw this.rules.Duplicate(duplicate,key);}
            using var stored=this.Copy(Stored());
            this.Replace(positions,stored);
        }catch{
            this.ForgetKeys();
            throw;
        }
        return checked((int)positions.Count);

        IEnumerable<TRow> Changed(){
            foreach(var position in positions.Read(positions.Count)){yield return change(this.At(position));}
        }
        IEnumerable<TRow> Stored(){
            foreach(var row in changed.Read(changed.Count)){
                var stored=this.rules.Store(row,"UPDATE");
                this.Check(stored,"UPDATE");
                yield return stored;
            }
        }
    }

    /// <summary>条件に合う行を消し、その数を返す。</summary>
    private protected int DeleteRows(Func<TRow,bool> predicate){
        using var positions=this.Find(predicate);
        this.Remove(positions);
        return checked((int)positions.Count);
    }
    private void Check(TRow row,string operation){
        foreach(var test in this.broken){
            if(test(row)){throw new SqlFunctionException($"The {operation} statement conflicted with the CHECK constraint of table '{this.Name}'.",547);}
        }
    }
}

/// <summary>SQL Server の列の決まり。値を列の型に合わせ、比べる形にそろえる。</summary>
internal sealed class WorkRules<TRow> where TRow:struct{
    private static readonly Func<TRow,bool[],int> firstNull;
    private static readonly Func<TRow,WorkRules<TRow>,bool,TRow>? fit;
    private static readonly Func<TRow,WorkRules<TRow>,bool[],TRow> project;
    static WorkRules(){
        var row=Expression.Parameter(typeof(TRow));
        var rules=Expression.Parameter(typeof(WorkRules<TRow>));
        var strict=Expression.Parameter(typeof(bool));
        var chosen=Expression.Parameter(typeof(bool[]));
        // 後ろの列から組み立てると、前の列から順に調べる式になる。
        Expression missing=Expression.Constant(-1);
        for(var index=WorkRowShape<TRow>.Count-1;index>=0;index--){
            var value=WorkRowShape<TRow>.Column(row,index);
            if(value.Type.IsValueType&&Nullable.GetUnderlyingType(value.Type) is null){continue;}
            missing=Expression.Condition(Expression.AndAlso(Expression.ArrayIndex(chosen,Expression.Constant(index)),Expression.Equal(value,Expression.Constant(null,value.Type))),Expression.Constant(index),missing);
        }
        firstNull=Expression.Lambda<Func<TRow,bool[],int>>(missing,row,chosen).Compile();
        fit=Enumerable.Range(0,WorkRowShape<TRow>.Count).Any(static index=>Method(index) is not null)?WorkRowShape<TRow>.Rebuild<Func<TRow,WorkRules<TRow>,bool,TRow>>(row,[row,rules,strict],(index,value)=>
            Method(index) is{} method?Expression.Call(rules,method,null,value,Expression.Constant(index),strict):null).Compile():null;
        project=WorkRowShape<TRow>.Rebuild<Func<TRow,WorkRules<TRow>,bool[],TRow>>(row,[row,rules,chosen],(index,value)=>
            Expression.Condition(Expression.ArrayIndex(chosen,Expression.Constant(index)),Method(index) is null?value:Expression.Call(rules,nameof(Comparable),null,value,Expression.Constant(index)),Expression.Default(value.Type))).Compile();

        static string? Method(int index)=>WorkRowShape<TRow>.TypeOf(index)==typeof(string)?nameof(FitText):WorkRowShape<TRow>.TypeOf(index)==typeof(byte[])?nameof(FitBinary)
            :WorkRowShape<TRow>.TypeOf(index)==typeof(DateTime?)?nameof(FitDate):null;
    }
    private readonly ResultColumn[] columns;
    private readonly bool[] required;
    private readonly int[][] keys;
    private readonly bool[][] chosen;

    internal WorkRules(string name,ResultColumn[] columns,string[][] keys){
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(keys);
        if(columns.Any(static column=>column.SqlType is null)){throw new ArgumentException("列には SQL の型が必要です。",nameof(columns));}
        if(columns.Length!=WorkRowShape<TRow>.Count){throw new ArgumentException($"{name} の列の数が、行の型 {typeof(TRow)} と違います。",nameof(columns));}
        (this.Name,this.columns)=(name,columns);
        this.required=Array.ConvertAll(columns,static column=>!column.IsNullable);
        this.keys=Array.ConvertAll(keys,key=>Array.ConvertAll(key,this.Position));
        this.chosen=Array.ConvertAll(this.keys,key=>Array.ConvertAll([..Enumerable.Range(0,columns.Length)],index=>key.Contains(index)));
    }
    internal string Name{get;}
    internal int KeyCount=>this.keys.Length;
    internal int Position(string name)=>Array.FindIndex(this.columns,column=>column.Name==name) is>=0 and var position
        ?position:throw new ArgumentException($"列 {name} が {this.Name} にありません。",nameof(name));
    internal SqlType TypeOf(int index)=>this.columns[index].SqlType!;

    /// <summary>列の型に合わせた行。合わなければエラーにする。</summary>
    internal TRow Store(TRow row,string operation){
        if(firstNull(row,this.required) is>=0 and var missing){
            throw new SqlFunctionException($"Cannot insert the value NULL into column '{this.columns[missing].Name}', table '{this.Name}'; column does not allow nulls. {operation} fails.",515);
        }
        return fit is null?row:fit(row,this,true);
    }
    /// <summary>キーを比べるためだけに、列の型に合わせた行。合わない値は、そのままにする。</summary>
    internal TRow Fit(TRow row)=>fit is null?row:fit(row,this,false);
    /// <summary>何番目かのキーの列だけを、列の照合順序で比べられる形にして残した行。NULL どうしは同じになる。</summary>
    internal TRow KeyOf(TRow row,int key)=>project(row,this,this.chosen[key]);
    internal SqlFunctionException Duplicate(TRow row,int key){
        var values=string.Join(", ",this.keys[key].Select(column=>WorkRowShape<TRow>.ValueOf(row,column) switch{null=>"<NULL>",IFormattable value=>value.ToString(null,CultureInfo.InvariantCulture),var value=>value}));
        return new($"Violation of PRIMARY KEY or UNIQUE KEY constraint. Cannot insert duplicate key in object '{this.Name}'. The duplicate key value is ({values}).",2627){Severity=14};
    }

    // ---- 番号の列 ----
    private static class Numbers{
        internal static readonly Func<TRow,int,decimal?> Read;
        internal static readonly Func<TRow,int,decimal,TRow> Write;
        static Numbers(){
            var row=Expression.Parameter(typeof(TRow));
            var chosen=Expression.Parameter(typeof(int));
            var number=Expression.Parameter(typeof(decimal));
            Expression read=Expression.Constant(null,typeof(decimal?));
            for(var index=0;index<WorkRowShape<TRow>.Count;index++){
                var value=WorkRowShape<TRow>.Column(row,index);
                if(IsNumber(value.Type)){read=Expression.Condition(Expression.Equal(chosen,Expression.Constant(index)),Expression.Convert(value,typeof(decimal?)),read);}
            }
            Read=Expression.Lambda<Func<TRow,int,decimal?>>(read,row,chosen).Compile();
            Write=WorkRowShape<TRow>.Rebuild<Func<TRow,int,decimal,TRow>>(row,[row,chosen,number],(index,value)=>IsNumber(value.Type)
                ?Expression.Condition(Expression.Equal(chosen,Expression.Constant(index)),Expression.Convert(Expression.Convert(number,Nullable.GetUnderlyingType(value.Type)??value.Type),value.Type),value):null).Compile();
        }
        private static bool IsNumber(Type type){
            type=Nullable.GetUnderlyingType(type)??type;
            return type==typeof(byte)||type==typeof(short)||type==typeof(int)||type==typeof(long)||type==typeof(decimal);
        }
    }
    internal static decimal? NumberOf(TRow row,int column)=>Numbers.Read(row,column);
    internal static TRow WithNumber(TRow row,int column,decimal value)=>Numbers.Write(row,column,value);

    // ---- 列の型に合わせる ----
    private string? FitText(string? text,int index,bool strict){
        if(text is null){return null;}
        var type=this.TypeOf(index);
        var length=type.Length is>=0 and var limit?limit:int.MaxValue;
        if(type.Name is "varchar" or "char"&&text.Any(static letter=>letter>'\x7F')){
            // 文字コードに無い文字は ? になる。
            var encoding=SqlCollation.Get(type.Collation!).Encoding;
            var bytes=encoding.GetBytes(text);
            if(bytes.Length>length&&bytes.AsSpan(length).ContainsAnyExcept((byte)' ')){return strict?throw this.Truncated(index,text):text;}
            text=encoding.GetString(bytes);
            if(type.Name=="char"&&bytes.Length<length){text+=new string(' ',length-bytes.Length);}
            else if(bytes.Length>length){text=text.TrimEnd(' ')+new string(' ',length-encoding.GetByteCount(text.TrimEnd(' ')));}
            return text;
        }
        if(text.Length>length){
            // 後ろの空白だけが入らないときは、切って入れる。
            if(text.AsSpan(length).ContainsAnyExcept(' ')){return strict?throw this.Truncated(index,text):text;}
            text=text[..length];
        }
        return type.Name is "char" or "nchar"?text.PadRight(length):text;
    }
    private byte[]? FitBinary(byte[]? bytes,int index,bool strict){
        if(bytes is null){return null;}
        var type=this.TypeOf(index);
        var length=type.Length is>=0 and var limit?limit:int.MaxValue;
        if(bytes.Length>length){
            if(bytes.AsSpan(length).ContainsAnyExcept((byte)0)){return strict?throw this.Truncated(index,"0x"+Convert.ToHexString(bytes)):bytes;}
            return bytes[..length];
        }
        return type.Name=="binary"?SqlVariable.Binary(bytes,length):bytes;
    }
    // 行の date の列は DateTime なので、時刻を落とす。
    private DateTime? FitDate(DateTime? value,int index,bool strict)=>this.TypeOf(index).Name=="date"?value?.Date:value;
    private SqlFunctionException Truncated(int index,string value){
        var limit=Math.Max(this.TypeOf(index).Length??0,0);
        return new($"String or binary data would be truncated in table '{this.Name}', column '{this.columns[index].Name}'. Truncated value: '{(value.Length>limit?value[..limit]:value)}'.",2628);
    }

    // ---- 比べられる形にそろえる ----
    private string? Comparable(string? text,int index)=>SqlCollation.Get(this.TypeOf(index).Collation!).GroupKey(text);
    private DateTime? Comparable(DateTime? value,int index)=>this.FitDate(value,index,false);
    // 2進は、短い方の後ろに 0 があるとみなして比べる。
    private byte[]? Comparable(byte[]? bytes,int index)=>bytes?.AsSpan().TrimEnd((byte)0).ToArray();
}
