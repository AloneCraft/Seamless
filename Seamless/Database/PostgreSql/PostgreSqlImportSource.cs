using System.Data.Common;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Xml;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;

namespace Seamless.Database.PostgreSql;

/// <summary>
/// PostgreSQL の行を、ある時点の中身のまま読む。接続の部品は、渡された <see cref="DbConnection"/> で決まる。
/// 同じ値にできない値があれば、変えたり切ったりせず、表と列と場所を示して止める。
/// </summary>
internal sealed class PostgreSqlImportSource:Transfer.IExternalImportSource{
    // 1回に写す量。1つ 8192 バイトの区画の数で数える。
    private const long BlocksPerBatch=256;
    private readonly DbConnection connection;
    private readonly CancellationToken cancellationToken;
    private readonly Dictionary<string,GeneratedTableBinding> tables;
    // 写す先の一時表。写し始めた表だけが、読む対象になる。
    private readonly Dictionary<(string Schema,string Table),string> copies=[];
    private readonly HashSet<(string Schema,string Table)> staged=[];
    private readonly Dictionary<string,long> rowsReadByTable=new(StringComparer.Ordinal);
    private Func<bool>? interruptRead;
    private bool captured;
    private bool completed;
    private bool disposed;
    public long CapturedRows{get;private set;}
    public IReadOnlyDictionary<string,long> RowsReadByTable=>this.rowsReadByTable;

    /// <param name="connection">まだ開いていない接続。この型が閉じる。</param>
    /// <param name="capture">行を先に写して、途中で止められるようにするか。</param>
    internal PostgreSqlImportSource(DbConnection connection,IEnumerable<GeneratedTableBinding> tables,bool capture,CancellationToken cancellationToken){
        this.connection=connection;
        this.cancellationToken=cancellationToken;
        this.tables=tables.ToDictionary(static table=>table.ObjectName,StringComparer.Ordinal);
        try{
            connection.OpenAsync(cancellationToken).GetAwaiter().GetResult();
            if(capture){
                // 読むだけの取引の中では、一時表を作れない。先に作っておく。
                foreach(var table in this.tables.Values){
                    var copy="pg_temp.\"seamless_"+this.copies.Count.ToString(CultureInfo.InvariantCulture)+"\"";
                    this.Execute("CREATE TEMP TABLE "+copy["pg_temp.".Length..]+" AS SELECT "+Names(table)+",0::bigint AS "+Ordinal(table)+" FROM "+Source(table)+" WITH NO DATA",cancellationToken);
                    this.copies.Add((table.SourceSchema,table.SourceTable),copy);
                }
            }
            foreach(var statement in PostgreSqlCatalogReader.Begin){this.Execute(statement,cancellationToken);}
            // 最初の問い合わせより前に表を押さえる。後から表が空にされたり作り直されたりすると、この取引からは空に見えてしまう。
            if(this.tables.Count>0){this.Execute("LOCK TABLE "+string.Join(",",this.tables.Values.Select(Source))+" IN ACCESS SHARE MODE",cancellationToken);}
        }catch{
            connection.Dispose();
            throw;
        }
    }

    // ---- 行を読む ----
    public IEnumerable<TRecord> ReadTable<TRecord>(global::Seamless.Database.System.Keys.DatabaseObject key){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        if(!this.tables.TryGetValue(key.Name,out var table)){throw new KeyNotFoundException($"取り込む表 {key.Name} が見つかりません。");}
        return this.Read<TRecord>(table);
    }
    private IEnumerable<TRecord> Read<TRecord>(GeneratedTableBinding table){
        if(!this.rowsReadByTable.TryAdd(table.ObjectName,0)){throw new InvalidOperationException($"表 {table.ObjectName} を2回読もうとしました。");}
        var address=(table.SourceSchema,table.SourceTable);
        if(this.captured&&!this.staged.Contains(address)){yield break;}
        var row=RowShape<TRecord>(table);
        using var command=this.connection.CreateCommand();
        command.CommandTimeout=0;
        // 写すときに確かめた行は、もう確かめない。
        command.CommandText=this.captured
            ?"SELECT NULL::text,"+Values(table)+" FROM "+this.copies[address]+" ORDER BY "+Ordinal(table)
            :"SELECT "+Problem(table)+","+Values(table)+" FROM "+Source(table);
        this.cancellationToken.ThrowIfCancellationRequested();
        using var reader=this.Run(()=>command.ExecuteReaderAsync(global::System.Data.CommandBehavior.SequentialAccess,this.cancellationToken).GetAwaiter().GetResult(),this.cancellationToken);
        using var registration=this.cancellationToken.Register(command.Cancel);
        var rowId=0L;
        while(Next()){
            if(!reader.IsDBNull(0)){throw Refused(table,reader.GetString(0));}
            var values=new object?[table.Columns.Count];
            var source=0;
            for(var index=0;index<values.Length;index++){
                if(table.Columns[index].IsSynthetic){
                    values[index]=checked(++rowId);
                    continue;
                }
                source++;
                if(reader.IsDBNull(source)){continue;}
                var value=reader.GetValue(source);
                if(value is string text&&text.Length>(table.Columns[index].Type.MaximumLength??int.MaxValue)){throw Refused(table,table.Columns[index],null);}
                try{values[index]=Value(value,table.Columns[index].Type,row.Types[index]);}
                catch(XmlException){throw Refused(table,table.Columns[index],null);}
            }
            var record=row.Create(values);
            this.rowsReadByTable[table.ObjectName]++;
            yield return record;
        }
        this.cancellationToken.ThrowIfCancellationRequested();

        bool Next(){
            if(this.interruptRead?.Invoke()==true){throw new OperationCanceledException("取り込みを中断しました。");}
            return this.Run(reader.Read,this.cancellationToken);
        }
    }
    // 生成した行は、列の名前から作る。手で書いた行は、列と同じ数の引数を持つコンストラクターで作る。
    private static (Type[] Types,Func<object?[],TRecord> Create) RowShape<TRecord>(GeneratedTableBinding table){
        if(global::Seamless.Database.GeneratedRecordShape.TryCreate(typeof(TRecord)) is{} shape){
            var ordinals=table.Columns.Select(static (column,index)=>(column.PropertyName,index)).ToDictionary(StringComparer.Ordinal);
            return ([..table.Columns.Select(static column=>typeof(TRecord).GetProperty(column.PropertyName)?.PropertyType??throw new InvalidOperationException($"行の型 {typeof(TRecord)} に列 {column.PropertyName} がありません。"))],
                values=>(TRecord)shape.Create(name=>values[ordinals[name]]));
        }
        var constructor=typeof(TRecord).GetConstructors(BindingFlags.Instance|BindingFlags.Public).SingleOrDefault(item=>item.GetParameters().Length==table.Columns.Count)
            ??throw new InvalidOperationException($"行の型 {typeof(TRecord)} に、引数が {table.Columns.Count} 個のコンストラクターがありません。");
        return ([..constructor.GetParameters().Select(static parameter=>parameter.ParameterType)],values=>(TRecord)constructor.Invoke(values));
    }
    private static object Value(object value,DatabaseType type,Type target)=>SqlServerImportSource.ConvertValue(type.SqlTypeName switch{
        // 時差の無い時刻として渡ってくる。接続の時間帯は UTC に決めてある。
        "datetimeoffset" when value is DateTime moment=>new DateTimeOffset(DateTime.SpecifyKind(moment,DateTimeKind.Utc)),
        // 後ろの空白は長さをそろえるための物で、値の一部ではない。長さは UTF-16 の数え方でそろえる。
        "nchar"=>((string)value).PadRight(type.MaximumLength!.Value),
        _=>value
    },target);

    // ---- 同じにできない値 ----
    /// <summary>同じ値にできない列の名前と行の場所を返す式。無ければ NULL。</summary>
    internal static string Problem(GeneratedTableBinding table){
        var cases=new StringBuilder();
        foreach(var column in table.Columns){
            if(column.IsSynthetic||Unsupported(Quote(column.SourceName),column.Type) is not{} condition){continue;}
            cases.Append(" WHEN ").Append(condition).Append(" THEN ").Append(Literal(column.SourceName));
        }
        return cases.Length==0?"NULL::text":"(CASE"+cases+" END)||' '||ctid::text";
    }
    private static string? Unsupported(string name,DatabaseType type){
        return type.SqlTypeName switch{
            "decimal"=>name+"='NaN'::numeric",
            "real" or "float"=>name+"::float8 IN('NaN'::float8,'Infinity'::float8,'-Infinity'::float8)",
            "date"=>Outside("date"),
            "datetime2"=>Outside("timestamp"),
            "datetimeoffset"=>Outside("timestamptz"),
            "time"=>name+"='24:00:00'::time",
            // PostgreSQL の長さは文字の数。絵文字などは、UTF-16 では2つに数える。バイト数が上限以下なら、数えるまでもなく入る。
            // UTF-8 でない DB の文字の番号は、Unicode の番号と違う。そこでは、読んだ後の長さだけで確かめる。
            "nvarchar" or "nchar" when type.MaximumLength is{} length=>FormattableString.Invariant(
                $"getdatabaseencoding()='UTF8' AND octet_length({name}::text)>{length} AND char_length({name}::text)+char_length(regexp_replace({name}::text COLLATE \"C\",E'[\\\\u0001-\\\\uFFFF]','','g'))>{length}"),
            _=>null
        };
        // 無限と、1年から9999年に入らない日付。
        string Outside(string kind)=>$"({name}>='0001-01-01'::{kind} AND {name}<'10000-01-01'::{kind}) IS FALSE";
    }
    private static NotSupportedException Refused(GeneratedTableBinding table,string problem){
        var split=problem.LastIndexOf(' ');
        return Refused(table,table.Columns.Single(column=>!column.IsSynthetic&&column.SourceName==problem[..split]),problem[(split+1)..]);
    }
    private static NotSupportedException Refused(GeneratedTableBinding table,GeneratedColumnBinding column,string? place){
        var reason=column.Type.SqlTypeName switch{
            "decimal"=>"数でない値(NaN)です。",
            "real" or "float"=>"数でない値(NaN)か、無限です。",
            "time"=>"24:00:00 です。",
            "xml"=>"DTD か、宣言の無い名前空間の接頭辞を使う xml です。",
            "date" or "datetime2" or "datetimeoffset"=>"無限か、1年から9999年に入らない日付です。",
            _=>FormattableString.Invariant($"長さの上限 {column.Type.MaximumLength} を超えます。絵文字などは、取り込んだ後は2文字に数えるためです。")
        };
        return new($"{table.SourceSchema}.{table.SourceTable} の列 {column.SourceName} に、同じ値のまま取り込めない値があります。{reason}"+(place is null?"":$"元の DB で、行の場所 ctid={place} を調べてください。"));
    }

    // ---- 先に写す ----
    public void StageForImport(DatabaseCatalog catalog,Func<bool> stop,Action<string,long> progress,CancellationToken token,Action<string>? completed=null){
        if(this.copies.Count!=this.tables.Count){throw new InvalidOperationException("行を先に写す指定で開いていません。");}
        this.captured=true;
        foreach(var table in this.tables.Values){
            token.ThrowIfCancellationRequested();
            if(stop()){break;}
            var address=(table.SourceSchema,table.SourceTable);
            this.staged.Add(address);
            // 保存されている場所の順に、少しずつ写す。同じ取引の中なので、途中でほかの人が書き換えても行は抜けない。
            var blocks=(long)this.Scalar("SELECT GREATEST(pg_relation_size(t.id),(SELECT max(pg_relation_size(p.relid)) FROM pg_partition_tree(t.id) p))/current_setting('block_size')::bigint FROM (SELECT "
                +Literal(Source(table))+"::regclass AS id) t",token)!;
            var total=0L;
            var finished=true;
            for(var first=0L;first<blocks;first+=BlocksPerBatch){
                token.ThrowIfCancellationRequested();
                if(stop()){
                    finished=false;
                    break;
                }
                var range=FormattableString.Invariant($" WHERE ctid>='({first},0)'::tid AND ctid<'({Math.Min(first+BlocksPerBatch,uint.MaxValue)},0)'::tid");
                var problem=Problem(table);
                if(problem!="NULL::text"&&this.Scalar("SELECT "+problem+" FROM "+Source(table)+range+" AND "+problem+" IS NOT NULL LIMIT 1",token) is string found){throw Refused(table,found);}
                var copied=this.Execute("INSERT INTO "+this.copies[address]+" SELECT "+Names(table)+FormattableString.Invariant($",{total}+row_number() OVER () FROM ")+Source(table)+range,token);
                total=checked(total+copied);
                this.CapturedRows=checked(this.CapturedRows+copied);
                progress(table.ObjectName,total);
            }
            if(finished){
                if(blocks==0){progress(table.ObjectName,0);}
                completed?.Invoke(table.ObjectName);
            }
        }
        // 利用者の判断を待つ間、元の DB の取引を開いたままにしない。
        this.Complete();
    }
    public void InterruptCapturedReadWhen(Func<bool> interrupt)=>this.interruptRead=interrupt;
    public void KeepReadPrefix(CancellationToken token){
        if(!this.captured||!this.completed){throw new InvalidOperationException("取り込むための行が確定していません。");}
        this.interruptRead=null;
        foreach(var table in this.tables.Values.Where(table=>this.staged.Contains((table.SourceSchema,table.SourceTable)))){
            this.Execute("DELETE FROM "+this.copies[(table.SourceSchema,table.SourceTable)]+" WHERE "+Ordinal(table)+FormattableString.Invariant($">{this.rowsReadByTable.GetValueOrDefault(table.ObjectName)}"),token);
        }
        this.CapturedRows=this.rowsReadByTable.Values.Sum();
        this.rowsReadByTable.Clear();
    }
    public long MissingReferences(string schema,string table,ForeignKeyCatalog key,CancellationToken token){
        if(!this.captured||!this.completed){throw new InvalidOperationException("取り込み範囲が確定していません。");}
        if(!this.staged.Contains((schema,table))){return 0;}
        // 文字の比べ方は、列ごとに違うと決まらない。取り込む文字の列は、どれもバイト列が同じときだけ等しい。
        var text=this.tables.Values.Single(item=>item.SourceSchema==schema&&item.SourceTable==table).Columns.Where(static column=>column.Type.Kind==DatabaseTypeKind.String).Select(static column=>column.SourceName).ToHashSet();
        // 1つでも NULL の列がある行は、参照を調べない。
        var sql="SELECT count(*) FROM "+this.copies[(schema,table)]+" AS c WHERE "+string.Join(" AND ",key.Columns.Select(static pair=>"c."+Quote(pair.Column)+" IS NOT NULL"));
        if(this.staged.Contains((key.ReferencedSchema,key.ReferencedTable))){
            sql+=" AND NOT EXISTS(SELECT 1 FROM "+this.copies[(key.ReferencedSchema,key.ReferencedTable)]+" AS p WHERE "
                +string.Join(" AND ",key.Columns.Select(pair=>"p."+Quote(pair.ReferencedColumn)+"=c."+Quote(pair.Column)+(text.Contains(pair.Column)?" COLLATE \"C\"":"")))+")";
        }
        return (long)this.Scalar(sql,token)!;
    }
    public void Complete(){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        if(this.completed){throw new InvalidOperationException("元の DB の読み取りは、もう終わっています。");}
        this.Execute("COMMIT",this.cancellationToken);
        this.completed=true;
    }
    // 読むだけの取引なので、接続を閉じれば、取引も一時表も消える。
    public void Dispose(){
        if(this.disposed){return;}
        this.disposed=true;
        this.connection.Dispose();
    }

    // ---- SQL ----
    private T Run<T>(Func<T> action,CancellationToken token){
        // 取り消しを頼んだ後の失敗は、接続の部品ごとに形が違う。
        try{return action();}catch(DbException)when(token.IsCancellationRequested){throw new OperationCanceledException(token);}
    }
    private int Execute(string sql,CancellationToken token)=>this.Ask(sql,command=>command.ExecuteNonQueryAsync(token).GetAwaiter().GetResult(),token);
    private object? Scalar(string sql,CancellationToken token)=>this.Ask(sql,command=>command.ExecuteScalarAsync(token).GetAwaiter().GetResult() is{} value and not DBNull?value:null,token);
    private T Ask<T>(string sql,Func<DbCommand,T> action,CancellationToken token){
        using var command=this.connection.CreateCommand();
        command.CommandTimeout=0;
        command.CommandText=sql;
        return this.Run(()=>action(command),token);
    }
    internal static string Quote(string name)=>"\""+name.Replace("\"","\"\"",StringComparison.Ordinal)+"\"";
    // 逆斜線の扱いは、接続先の設定で変わる。E を付けて、いつも同じ読み方にさせる。
    private static string Literal(string value)=>"E'"+value.Replace("\\","\\\\",StringComparison.Ordinal).Replace("'","''",StringComparison.Ordinal)+"'";
    internal static string Source(GeneratedTableBinding table)=>Quote(table.SourceSchema)+"."+Quote(table.SourceTable);
    private static string Names(GeneratedTableBinding table)=>string.Join(",",table.Columns.Where(static column=>!column.IsSynthetic).Select(static column=>Quote(column.SourceName)));
    private static string Values(GeneratedTableBinding table)=>string.Join(",",table.Columns.Where(static column=>!column.IsSynthetic).Select(static column=>Quote(column.SourceName)+column.Type.SqlTypeName switch{
        // 長さをそろえる空白を落とす。
        "nchar"=>"::text",
        // 名前を付けた型は、接続の部品が知らない。
        "tinyint"=>"::smallint",
        _=>""
    }));
    private static string Ordinal(GeneratedTableBinding table){
        var name="__SeamlessImportOrdinal";
        while(table.Columns.Any(column=>column.SourceName==name)){name+="_";}
        return Quote(name);
    }
}
