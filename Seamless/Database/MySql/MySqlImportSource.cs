using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;
using Tsavorite.core;

namespace Seamless.Database.MySql;

/// <summary>
/// MySQL の行を、ある時点の中身のまま読む。接続の部品は、渡された <see cref="DbConnection"/> で決まる。
/// 同じ値にできない値があれば、変えたり切ったりせず、表と列と行を示して止める。
/// </summary>
/// <remarks>
/// 先に写す行は、サーバーの一時表ではなく、手元の一時ファイルに置く。
/// MySQL の INSERT … SELECT は、取引を始めた時点ではなく今の行を読み、ほかの人の書き込みも待たせるため。
/// </remarks>
internal sealed class MySqlImportSource:Transfer.FileStagedImportSource{
    // 行を保存する部品は、1行の長さを24ビットで持つ。超えると、長さがあふれて読めなくなる。
    private const int MaximumRow=RecordDataHeader.MaximumInlineValueSize;
    private const int MaximumKey=RecordDataHeader.MaximumInlineKeySize;
    private const string longKey="主キーに使える長さは、列を合わせて約490文字までです。Seamless は、行を探すためのキーを1022バイトまでで持ちます。バイト列は1バイトを1文字と数えます。元の DB で、短い番号の列を足して主キーにし、今の主キーの列には一意のキーを付けてください。";
    private const string tooLarge="1行の値は、合わせて約16MBまでです。文字は1文字、バイト列は1バイトを、どちらも2バイトと数えます。たとえば、8MBを超える画像のある行は取り込めません。元の DB で、大きな値を何行かに分けるか、DB の外のファイルへ移してください。";
    private readonly DbConnection connection;
    private readonly CancellationToken cancellationToken;

    /// <param name="connection">まだ開いていない接続。この型が閉じる。</param>
    /// <param name="capture">行を先に写して、途中で止められるようにするか。</param>
    internal MySqlImportSource(DbConnection connection,IEnumerable<GeneratedTableBinding> tables,bool capture,CancellationToken cancellationToken):base(tables,StringComparison.OrdinalIgnoreCase,cancellationToken){
        this.connection=connection;
        this.cancellationToken=cancellationToken;
        try{
            connection.OpenAsync(cancellationToken).GetAwaiter().GetResult();
            foreach(var statement in MySqlCatalogReader.Settings){this.Execute(statement,cancellationToken);}
            this.Execute("START TRANSACTION WITH CONSISTENT SNAPSHOT,READ ONLY",cancellationToken);
            // 読む前に作り直されると、その表は読めなくなる。0行を読んで、取引が終わるまで作り直しを待たせる。
            // 読む権限の無い列は、目録にも出ない。* と書いて、その列があれば止める。
            foreach(var table in this.Tables){this.Execute("SELECT * FROM "+Source(table)+" LIMIT 0",cancellationToken);}
            if(capture){this.PrepareFile();}
        }catch{
            connection.Dispose();
            throw;
        }
    }
    // timestamp は、時差の無い時刻として渡ってくる。接続の時間帯は UTC に決めてある。
    protected override object? ToRowValue(object value,DatabaseType type,Type target)=>SqlServerImportSource.ConvertValue(
        type.SqlTypeName=="datetimeoffset"?new DateTimeOffset(DateTime.SpecifyKind((DateTime)value,DateTimeKind.Utc)):value,target);
    protected override void EndRead()=>this.Execute("COMMIT",this.cancellationToken);
    protected override void Close()=>this.connection.Dispose();

    // ---- 行を読む ----
    protected override IEnumerable<object?[]> Rows(GeneratedTableBinding table,Func<bool> stop,CancellationToken token){
        var checks=this.Checks(table,token);
        var count=table.Columns.Count(static column=>!column.IsSynthetic);
        int? refused=null;
        using(var command=this.connection.CreateCommand()){
            command.CommandTimeout=0;
            command.CommandText="SELECT "+(checks.Length==0?"NULL":"CASE"+string.Concat(checks.Select(static (check,index)=>FormattableString.Invariant($" WHEN {check.Condition} THEN {index}")))+" END")
                +","+string.Join(",",table.Columns.Where(static column=>!column.IsSynthetic).Select(Expression))+" FROM "+Source(table);
            token.ThrowIfCancellationRequested();
            using var reader=Run(()=>command.ExecuteReaderAsync(token).GetAwaiter().GetResult(),token);
            using var registration=token.Register(command.Cancel);
            var finished=false;
            try{
                while(!stop()){
                    if(!Run(reader.Read,token)){
                        finished=true;
                        break;
                    }
                    if(!reader.IsDBNull(0)){
                        refused=Convert.ToInt32(reader.GetValue(0),CultureInfo.InvariantCulture);
                        break;
                    }
                    var values=new object?[count];
                    for(var index=0;index<count;index++){values[index]=reader.IsDBNull(index+1)?null:reader.GetValue(index+1);}
                    yield return values;
                }
            }finally{
                // 途中でやめるときは、残りの行を送らせない。
                if(!finished){command.Cancel();}
            }
        }
        token.ThrowIfCancellationRequested();
        if(refused is{} found){throw this.Refused(table,checks[found],token);}
    }

    // ---- 同じにできない値 ----
    private Check[] Checks(GeneratedTableBinding table,CancellationToken token){
        var checks=new List<Check>();
        // 計算列の値は写さず、取り込んだ後に計算する。sql_mode が厳しくないサーバーでは、列に入らない答えを黙って切った値が入っている。
        var formulas=(string?)this.Scalar("SELECT CAST(JSON_ARRAYAGG(JSON_ARRAY(COLUMN_NAME,GENERATION_EXPRESSION,CHARACTER_SET_NAME IS NOT NULL)) AS CHAR) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME="+Literal(table.SourceTable)+" AND GENERATION_EXPRESSION<>''",token);
        foreach(var item in formulas is null?[]:JsonSerializer.Deserialize<JsonElement[][]>(formulas)!){
            var (name,formula)=(item[0].GetString()!,"("+MySqlDefinitionReader.Written(item[1].GetString()!)+")");
            checks.Add(new(table.Columns.Single(column=>column.SourceName==name),$"NOT({Exact(Quote(name))}<=>{Exact(formula)})","計算列の値が、式の答えと違います。元の DB が、列に入らない答えを切って入れたためです。"));

            // 文字は、大文字と小文字や、アクセント記号だけの違いも見つける。
            string Exact(string value)=>item[2].GetBoolean()?"CAST(CONVERT("+value+" USING utf8mb4) AS BINARY)":value;
        }
        foreach(var column in table.Columns.Where(static column=>!column.IsSynthetic)){
            var name=Quote(column.SourceName);
            switch(column.Type.SqlTypeName){
                // 0000-00-00、2024-00-10、2024-02-31 も、設定によっては入っている。
                case "date" or "datetime2" or "datetimeoffset":
                    Add($"{name} IS NOT NULL AND (YEAR({name})>=1 AND DAY({name}) BETWEEN 1 AND DAY(LAST_DAY({name}))) IS NOT TRUE","暦に無い日付か、1年より前の日付です。");
                    break;
                case "time":
                    Add(name+" NOT BETWEEN TIME'00:00:00' AND TIME'23:59:59.999999'","0時から24時までに入らない時間です。");
                    break;
                case "nvarchar":
                    // MySQL の長さは文字の数。絵文字などは、UTF-16 では2つに数える。バイト数が上限以下なら、数えるまでもなく入る。
                    if(column.Type.MaximumLength is{} length){
                        Add(FormattableString.Invariant($"LENGTH({name})>{length} AND LENGTH(CONVERT({name} USING utf16)) DIV 2>{length}"),FormattableString.Invariant($"長さの上限 {length} を超えます。絵文字などは、取り込んだ後は2文字に数えるためです。"));
                    }
                    // Unicode に無い文字は、読むと ? に変わる。? の数が増えていないかを見る。
                    Add($"CHARSET({name}) NOT IN('utf8mb4','utf8mb3','ascii') AND {name} IS NOT NULL AND (CHAR_LENGTH(REPLACE(CONVERT({name} USING utf8mb4),'?',''))=CHAR_LENGTH(REPLACE({name},'?',''))) IS NOT TRUE",
                        "Unicode に直せない文字があります。");
                    break;
            }

            void Add(string condition,string reason)=>checks.Add(new(column,condition,reason));
        }
        GeneratedColumnBinding[] sized=[..table.Columns.Where(static column=>!column.IsSynthetic&&column.Type.Kind is DatabaseTypeKind.String or DatabaseTypeKind.Binary)];
        if(sized.Any(static column=>column.Type.MaximumLength is null)){
            // ほかの値は17バイト以下。キーは、行とは別にもう1度持つ。MySQL の索引は 3072 バイトまで。
            var rest=34*table.Columns.Count+3072*2+128;
            string Sum(Func<GeneratedColumnBinding,string> size)=>"("+string.Join("+",sized.Select(column=>"IF("+Quote(column.SourceName)+" IS NULL,0,"+size(column)+")"))+FormattableString.Invariant($"+{rest})");
            // どの文字コードでも、1バイトが UTF-16 の2バイト以下。大きい行だけを数え直す。長すぎて数えられなければ NULL になる。
            var fast=Sum(static column=>"LENGTH("+Quote(column.SourceName)+")*2");
            var exact=Sum(Kept);
            checks.Add(new(sized[0],FormattableString.Invariant($"{fast}>{MaximumRow} AND ({exact}<={MaximumRow}) IS NOT TRUE"),tooLarge));
        }
        // キーは、32バイトの印の後に、どの列も1バイトの印を付けて持つ。文字とバイト列には、長さの4バイトも付く。
        var names=this.Keys(table,token)??[];
        GeneratedColumnBinding[] key=[..table.Columns.Where(column=>names.Contains(column.SourceName))];
        var letters=key.Where(sized.Contains).ToArray();
        var plain=33+5*letters.Length+key.Except(letters).Sum(static column=>column.Type.SqlTypeName switch{"bit" or "tinyint"=>2,"smallint"=>3,"int" or "real"=>5,"bigint" or "float"=>9,"date" or "datetime2" or "time"=>10,_=>17});
        if(letters.Length!=0&&letters.Sum(static column=>2L*column.Type.MaximumLength??MaximumRow)+plain>MaximumKey){
            checks.Add(new(letters[0],FormattableString.Invariant($"{string.Join("+",letters.Select(Kept))}+{plain}>{MaximumKey}"),longKey));
        }
        return [..checks];

        // 保存したときのバイト数。
        static string Kept(GeneratedColumnBinding column)=>column.Type.Kind==DatabaseTypeKind.String?"LENGTH(CONVERT("+Quote(column.SourceName)+" USING utf16))":"LENGTH("+Quote(column.SourceName)+")*2";
    }
    // 主キーの列の名前。無ければ null。
    private string[]? Keys(GeneratedTableBinding table,CancellationToken token)=>this.Scalar("SELECT CAST(JSON_ARRAYAGG(COLUMN_NAME) AS CHAR) FROM information_schema.STATISTICS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME="+Literal(table.SourceTable)+" AND INDEX_NAME='PRIMARY'",token) is string names?JsonSerializer.Deserialize<string[]>(names):null;
    // 見つけた行を、主キーの値で示す。
    private NotSupportedException Refused(GeneratedTableBinding table,Check check,CancellationToken token){
        var keys=this.Keys(table,token);
        var place=keys is null?"この表には主キーがありません。元の DB で、次の条件の行を調べてください。 "+check.Condition
            :"元の DB で、次の行を調べてください。 "+(string)this.Scalar("SELECT CONCAT_WS(' AND ',"+string.Join(",",keys.Select(Condition))+") FROM "+Source(table)+" WHERE "+check.Condition+" LIMIT 1",token)!;
        return new(table.SourceTable+(check.Reason==tooLarge?" に、大きすぎて取り込めない行があります。":check.Reason==longKey?" に、主キーが長すぎて取り込めない行があります。":$" の列 {check.Column.SourceName} に、同じ値のまま取り込めない値があります。")+check.Reason+place);

        string Condition(string key)=>"CONCAT("+Literal(Quote(key)+"=")+","
            +(table.Columns.Any(column=>column.SourceName==key&&column.Type.Kind==DatabaseTypeKind.Binary)?"'0x',HEX("+Quote(key)+")":"QUOTE(CAST("+Quote(key)+" AS CHAR))")+")";
    }

    // ---- SQL ----
    private void Execute(string sql,CancellationToken token)=>this.Ask(sql,command=>command.ExecuteNonQueryAsync(token).GetAwaiter().GetResult(),token);
    private object? Scalar(string sql,CancellationToken token)=>this.Ask(sql,command=>command.ExecuteScalarAsync(token).GetAwaiter().GetResult() is{} value and not DBNull?value:null,token);
    private T Ask<T>(string sql,Func<DbCommand,T> action,CancellationToken token){
        using var command=this.connection.CreateCommand();
        command.CommandTimeout=0;
        command.CommandText=sql;
        return Run(()=>action(command),token);
    }
    internal static string Quote(string name)=>"`"+name.Replace("`","``",StringComparison.Ordinal)+"`";
    // 逆斜線の扱いは、接続先の設定で変わる。番号で書いて、いつも同じ文字にする。
    private static string Literal(string value)=>"_utf8mb4 X'"+Convert.ToHexString(Encoding.UTF8.GetBytes(value))+"'";
    internal static string Source(GeneratedTableBinding table)=>Quote(table.SourceTable);
    // 接続の部品は、列の宣言によって、違う型で返すことがある(tinyint(1) を bool、char(36) を Guid など)。宣言の残らない式にして、いつも同じ型で受け取る。
    private static string Expression(GeneratedColumnBinding column)=>column.Type.SqlTypeName switch{
        "bit" or "tinyint" or "smallint" or "decimal"=>Quote(column.SourceName)+"+0",
        // float のまま読むと、6桁に丸めた文字で届く。
        "real"=>"CAST("+Quote(column.SourceName)+" AS DOUBLE)",
        "nvarchar" when column.Type.MaximumLength is 32 or 36=>"CONCAT("+Quote(column.SourceName)+")",
        _=>Quote(column.SourceName)
    };
}
