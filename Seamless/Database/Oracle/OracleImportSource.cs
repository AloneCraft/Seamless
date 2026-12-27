using System.Data.Common;
using System.Globalization;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;

namespace Seamless.Database.Oracle;

/// <summary>
/// Oracle の行を、ある時点の中身のまま読む。
/// 同じ値にできない値があれば、変えたり切ったりせず、表と列と行を示して止める。
/// </summary>
/// <remarks>
/// 読むだけの取引(READ ONLY)で読む。SERIALIZABLE は使わない。途中で表が空にされると、エラーにならずに0行になる。
/// 先に写す行は、手元の一時ファイルに置く。読むだけの取引の中では、サーバーの一時表に書けないため。
/// </remarks>
internal sealed class OracleImportSource:Transfer.FileStagedImportSource{
    private readonly DbConnection connection;
    private readonly Func<DbConnection,DbCommand> create;
    private readonly string owner;
    private readonly DbTransaction transaction;

    /// <param name="connection">まだ開いていない接続。この型が閉じる。</param>
    /// <param name="create">接続から命令を作る。<see cref="OracleCatalogReader.ReadAsync"/> と同じ物。</param>
    /// <param name="owner">表の持ち主の利用者。</param>
    /// <param name="capture">行を先に写して、途中で止められるようにするか。</param>
    internal OracleImportSource(DbConnection connection,Func<DbConnection,DbCommand> create,string owner,IEnumerable<GeneratedTableBinding> tables,bool capture,CancellationToken cancellationToken):base(tables,StringComparison.Ordinal,cancellationToken){
        this.connection=connection;
        this.create=create;
        this.owner=owner;
        try{
            connection.OpenAsync(cancellationToken).GetAwaiter().GetResult();
            // 接続の部品は、取引を始めないと1文ごとに確定する。読むだけの取引も、そこで終わってしまう。
            this.transaction=connection.BeginTransaction();
            using(var command=connection.CreateCommand()){
                command.CommandText="SET TRANSACTION READ ONLY";
                Run(command.ExecuteNonQuery,cancellationToken);
            }
            if(capture){this.PrepareFile();}
        }catch{
            connection.Dispose();
            throw;
        }
    }
    protected override object? ToRowValue(object value,DatabaseType type,Type target)=>SqlServerImportSource.ConvertValue(value,target);
    protected override void EndRead()=>this.transaction.Commit();
    protected override void Close(){
        this.transaction.Dispose();
        this.connection.Dispose();
    }

    // ---- 行を読む ----
    protected override IEnumerable<object?[]> Rows(GeneratedTableBinding table,Func<bool> stop,CancellationToken token){
        var checks=Checks(table);
        var columns=table.Columns.Where(static column=>!column.IsSynthetic).ToArray();
        using var command=this.create(this.connection);
        command.CommandTimeout=0;
        command.CommandText="SELECT "+(checks.Length==0?"NULL":"CASE"+string.Concat(checks.Select(static (check,index)=>FormattableString.Invariant($" WHEN {check.Condition} THEN '{index} '||ROWID")))+" END")
            +","+string.Join(",",columns.Select(static column=>Read(Quote(column.SourceName),column.Type)))+" FROM "+Source(this.owner,table);
        token.ThrowIfCancellationRequested();
        using var reader=Run(command.ExecuteReader,token);
        using var registration=token.Register(command.Cancel);
        while(!stop()&&Run(reader.Read,token)){
            if(!reader.IsDBNull(0)){
                var found=reader.GetString(0).Split(' ');
                var check=checks[int.Parse(found[0],CultureInfo.InvariantCulture)];
                throw new NotSupportedException($"{table.SourceTable} の列 {check.Column.SourceName} に、同じ値のまま取り込めない値があります。{check.Reason}元の DB で、次の行を調べてください。 ROWID='{found[1]}'");
            }
            var values=new object?[columns.Length];
            for(var (index,position)=(0,1);index<values.Length;index++){values[index]=Value(reader,ref position,columns[index].Type);}
            yield return values;
        }
        token.ThrowIfCancellationRequested();
    }
    // 接続の部品は、-13:00 以下の時差を読めない。その場所の時刻と、時差の分に分けて受け取る。
    private static string Read(string name,DatabaseType type)=>type.SqlTypeName=="datetimeoffset"?$"CAST({name} AS TIMESTAMP(9)),{Offset(name)}":name;
    private static string Offset(string name)=>$"EXTRACT(TIMEZONE_HOUR FROM {name})*60+EXTRACT(TIMEZONE_MINUTE FROM {name})";
    // 部品に任せると、桁の少ない NUMBER が double になり、値が変わる。型を決めて読む。
    private static object? Value(DbDataReader reader,ref int position,DatabaseType type){
        var index=position++;
        if(type.SqlTypeName!="datetimeoffset"){return Value(reader,index,type);}
        position++;
        return reader.IsDBNull(index)?type.IsNullable?null:throw Missing():new DateTimeOffset(reader.GetDateTime(index),TimeSpan.FromMinutes((double)reader.GetDecimal(index+1)));
    }
    private static InvalidDataException Missing()=>new("NULL を許さない列に、NULL がありました。");
    private static object? Value(DbDataReader reader,int index,DatabaseType type)=>reader.IsDBNull(index)
        // 空の文字列を NULL で持つ列。NULL を許さない列は、印のある列だけが NULL を返す。
        ?type.IsNullable?null:type.Kind==DatabaseTypeKind.String?Padded("",type):type.Kind==DatabaseTypeKind.Binary?Array.Empty<byte>():throw Missing()
        :type.SqlTypeName switch{
            "smallint" or "int" or "bigint"=>reader.GetInt64(index),
            "decimal"=>reader.GetDecimal(index),
            "bit"=>reader.GetBoolean(index)?1L:0L,
            "real"=>reader.GetFloat(index),
            "float"=>reader.GetDouble(index),
            "datetime2"=>reader.GetDateTime(index),
            "nvarchar" or "nchar"=>Padded(reader.GetString(index),type),
            "varbinary"=>(byte[])reader.GetValue(index),
            var name=>throw new NotSupportedException("読み方を決めていない型です。 "+name)
        };
    // バイトで数える CHAR は、日本語が入ると、文字の数が長さより少ない。
    private static string Padded(string text,DatabaseType type)=>type.SqlTypeName!="nchar"?text:text.Length>type.MaximumLength?text[..type.MaximumLength.Value]:text.PadRight(type.MaximumLength!.Value);

    // ---- 同じにできない値 ----
    private static Check[] Checks(GeneratedTableBinding table){
        var checks=new List<Check>();
        foreach(var column in table.Columns.Where(static column=>!column.IsSynthetic)){
            var name=Quote(column.SourceName);
            switch(column.Type.SqlTypeName){
                case "datetime2":
                    Calendar(name);
                    Digits(name);
                    break;
                case "datetimeoffset":
                    Add($"EXTRACT(YEAR FROM SYS_EXTRACT_UTC({name})) NOT BETWEEN 1 AND 9999","世界共通の時刻に直すと、1年から9999年までに入りません。");
                    Calendar($"CAST({name} AS TIMESTAMP(9))");
                    Digits(name);
                    Add($"EXTRACT(TIMEZONE_REGION FROM {name})<>'UNKNOWN'","時差ではなく、地域の名前を持つ日時です。");
                    Add($"ABS({Offset(name)})>840","時差が14時間を超えます。");
                    break;
                // 桁を書かない数。
                case "decimal" when column.Type.Precision==38:
                    Add($"ABS({name})>=1E19 OR {name}<>ROUND({name},19) OR {name}<>ROUND({name},{OracleTypes.Digits}-LENGTH(TO_CHAR(TRUNC(ABS({name})))))","C# の decimal(28桁)に、入りきらない値です。桁を書かない NUMBER は、整数19桁、小数19桁までを取り込めます。");
                    break;
                case "decimal" when column.Type is{Precision:OracleTypes.Digits,Scale:{} scale}:
                    Add(FormattableString.Invariant($"ABS({name})>=1E{OracleTypes.Digits-scale} OR {name}<>ROUND({name},{scale})"),"C# の decimal(28桁)に、入りきらない値です。");
                    break;
                case "real" or "float":
                    Add($"{name} IS NAN OR {name} IS INFINITE","無限大か、数でない値です。");
                    break;
                // LENGTH2 は、絵文字などを、C# と同じく2つに数える。
                case "nvarchar" when column.Type.MaximumLength is{} length:
                    Long($"LENGTH2({name})>{length.ToString(CultureInfo.InvariantCulture)}",length);
                    break;
                case "nchar":
                    Long($"LENGTH2(RTRIM({name}))>{column.Type.MaximumLength!.Value.ToString(CultureInfo.InvariantCulture)}",column.Type.MaximumLength.Value);
                    break;
            }

            void Add(string condition,string reason)=>checks.Add(new(column,condition,reason));
            void Long(string condition,int length)=>Add(condition,FormattableString.Invariant($"長さの上限 {length} を超えます。絵文字などは、取り込んだ後は2文字に数えるためです。"));
            // 1582年10月4日までは、100 で割り切れる年がいつもうるう年になる、別の暦で数えている。
            void Calendar(string value)=>Add($"EXTRACT(YEAR FROM {value})<1 OR EXTRACT(MONTH FROM {value})=2 AND EXTRACT(DAY FROM {value})=29 AND MOD(EXTRACT(YEAR FROM {value}),100)=0 AND MOD(EXTRACT(YEAR FROM {value}),400)<>0",
                "1年より前の日付か、C# の暦に無い日付です。");
            void Digits(string value){
                if(column.Type.Scale==7){Add($"TO_CHAR({value},'FF9') NOT LIKE '%00'","秒の小数の8桁目か9桁目が、0ではありません。");}
            }
        }
        return [..checks];
    }

    // ---- SQL ----
    internal static string Quote(string name)=>"\""+name+"\"";
    internal static string Source(string owner,GeneratedTableBinding table)=>Quote(owner)+"."+Quote(table.SourceTable);
}
