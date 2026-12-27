using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Npgsql;
using Seamless.Database.Compilation;
using Seamless.Database.PostgreSql;

namespace Database.Verification.Tests;

/// <summary>
/// 試験用の表と定義を、使い捨ての PostgreSQL の DB に作り、答えを読む。終わったら、自分で作った DB だけを消す。
/// 定義と答えは、PostgreSQL に付いてくる psql でやり取りする。書き出した SQL を、利用者が psql で流すのと同じ道で確かめられる。
/// </summary>
[global::Seamless.FLinq.LinqIntercept(false)]
internal sealed partial class PostgreSqlServer:IAsyncDisposable{
    // 列の説明と値の間に出す行。
    private const string separator="----seamless----";
    // 手続きが書く表。呼ぶたびに初めの行へ戻す。参照される表が先。
    private static readonly string[] written=["Work","Journal"];
    private string name="seamless_cross_product_"+Guid.NewGuid().ToString("N");
    private readonly DbConnectionStringBuilder connection=new(){ConnectionString=Environment.GetEnvironmentVariable(PostgreSqlFactAttribute.Variable)!};
    // 引数の名前。定義の中の大文字と小文字のとおりに呼ぶ。
    private readonly Dictionary<string,string[]> parameters=[];
    // PROCEDURE として作った手続き。行を返す手続きは FUNCTION になる。
    private string[] procedures=[];
    // 結果の表をカーソルで返す手続き。
    private string[] cursors=[];
    private CrossTable[] tables=[];
    /// <summary>PostgreSQL の版。</summary>
    internal string Version{get;private set;}="";
    /// <summary>作れなかった定義と、その理由。</summary>
    internal Dictionary<string,string> Failures{get;}=[];

    internal static async Task<PostgreSqlServer> CreateAsync(CrossTable[] tables,IReadOnlyList<(string Name,string[] Statements)> definitions,IReadOnlyList<string>? expressions=null){
        var result=new PostgreSqlServer{tables=tables};
        // 既定の並べ方は使わない。文字の比べ方は、列と式に書いた照合順序で決まる。
        await result.Run($"CREATE DATABASE \"{result.name}\" TEMPLATE template0 ENCODING 'UTF8' LOCALE 'C'",administrator:true);
        try{
            // UTC に頼っている所を見つけるため、時間帯をずらしておく。
            await result.Run($"ALTER DATABASE \"{result.name}\" SET TimeZone='Asia/Tokyo'",administrator:true);
            result.Version=(await result.Run("COPY (SELECT version()) TO STDOUT")).Trim();
            string[] create=[..tables.Select(TableSql)];
            await result.Run(string.Join("\n",PostgreSqlSupport.Statements([..create,..definitions.SelectMany(static definition=>definition.Statements),..expressions??[]]).Prepend("CREATE SCHEMA dbo;").Concat(create).Concat(tables.Select(FillSql))));
            foreach(var (definition,statements) in definitions){
                try{await result.Run(string.Join("\n",statements));}catch(PostgreSqlException error){result.Failures.Add(definition,error.Message);}
            }
            foreach(var line in Lines(await result.Run("COPY (SELECT p.proname,n.name FROM pg_proc p CROSS JOIN LATERAL unnest(p.proargnames) WITH ORDINALITY AS n(name,place) WHERE p.pronamespace='dbo'::regnamespace AND n.place<=p.pronargs ORDER BY p.oid,n.place) TO STDOUT"))
                .Select(static line=>line.Split('\t')).GroupBy(static line=>line[0])){
                result.parameters.Add(line.Key,[..line.Select(static item=>item[1])]);
            }
            result.procedures=[..Lines(await result.Run("COPY (SELECT proname FROM pg_proc WHERE pronamespace='dbo'::regnamespace AND prokind='p') TO STDOUT"))];
            result.cursors=[..Lines(await result.Run("COPY (SELECT proname FROM pg_proc WHERE pronamespace='dbo'::regnamespace AND proretset AND prorettype='refcursor'::regtype) TO STDOUT"))];
        }catch{
            await result.DisposeAsync();
            throw;
        }
        return result;
    }

    /// <summary>表の宣言を PostgreSQL の文にする。</summary>
    internal static string TableSql(CrossTable table){
        var parts=table.Columns.Select(static column=>{
            var text=column.Type=="string"?" COLLATE "+PostgreSqlSupport.Collation(column.Collation??CrossProductServer.Collation):"";
            return Quote(column.Name)+" "+PostgreSqlWriter.Type(NativeTypeSource.Parse(column.SqlServer))+text+(column.Nullable?"":" NOT NULL");
        }).ToList();
        parts.Add("PRIMARY KEY("+List(table.PrimaryKey)+")");
        foreach(var check in table.Checks??[]){
            parts.Add("CHECK("+table.Columns.Aggregate(check,static (text,column)=>Regex.Replace(text,$@"\b{column.Name}\b",Quote(column.Name)))+")");
        }
        foreach(var key in table.ForeignKeys??[]){parts.Add("FOREIGN KEY("+List(key.Columns)+") REFERENCES dbo."+Quote(key.Table));}
        // SQL Server の UNIQUE は、NULL も1つしか許さず、文字の後ろの空白の違いを無視する。
        var text=table.Columns.Where(static column=>column.Type=="string").Select(static column=>column.Name).ToHashSet();
        return "CREATE TABLE dbo."+Quote(table.Name)+"("+string.Join(",",parts)+");"
            +string.Concat((table.Unique??[]).Select(unique=>"\nCREATE UNIQUE INDEX ON dbo."+Quote(table.Name)+"("+string.Join(",",unique.Select(name=>text.Contains(name)?"rtrim("+Quote(name)+")":Quote(name)))+") NULLS NOT DISTINCT;"));
    }
    private static string FillSql(CrossTable table)=>table.Rows.Length==0?"":"INSERT INTO dbo."+Quote(table.Name)+"("+List(table.Columns.Select(static column=>column.Name))+") VALUES "
        +string.Join(",",table.Rows.Select(row=>"("+string.Join(",",row.Select((value,index)=>Value(value,table.Columns[index].Type)))+")"))+";";
    // 型の無い定数は、PostgreSQL が入れる先の型として読む。
    private static string Value(string? value,string type)=>value is null?"NULL":(value.Contains('\r')?"E'":"'")+type switch{
        "bytes"=>"\\x"+value,
        // PostgreSQL の日時は6桁まで。7桁目を丸めると 9999 年を超えるので、切り捨てて入れる。
        "datetime"=>SixDigits(value),
        // Windows の psql は、標準入力の CR LF を LF に変える。変わらない書き方で渡す。
        _ when value.Contains('\r')=>value.Replace("\\","\\\\",StringComparison.Ordinal).Replace("'","''",StringComparison.Ordinal).Replace("\r","\\r",StringComparison.Ordinal),
        _=>value.Replace("'","''",StringComparison.Ordinal)
    }+"'";
    /// <summary>日時の7桁目を落とす。</summary>
    internal static string SixDigits(string moment)=>moment.Length>26?moment[..26]:moment;
    private static string Quote(string text)=>"\""+text.Replace("\"","\"\"",StringComparison.Ordinal)+"\"";
    private static string List(IEnumerable<string> names)=>string.Join(",",names.Select(Quote));

    /// <summary>1つのビューか関数を呼び、答えを読む。</summary>
    internal async Task<CrossAnswer> AskAsync(CrossCase item,Dictionary<string,string?>? arguments,bool ordered=false){
        if(item.Kind!="procedure"){return await this.Ask(item,arguments,ordered);}
        await this.Run(string.Join("\n",written.Reverse().Select(static table=>"DELETE FROM dbo."+Quote(table)+";").Concat(written.Select(table=>FillSql(this.Table(table))))));
        var answer=await this.Ask(item,arguments,ordered);
        var after=new Dictionary<string,string?[][]>();
        foreach(var table in written.Select(this.Table)){
            after.Add(table.Name,[..Lines(await this.Run("COPY (SELECT "+List(table.Columns.Select(static column=>column.Name))+" FROM dbo."+Quote(table.Name)+" ORDER BY \"Id\") TO STDOUT"))
                .Select(line=>line.Split('\t').Select((value,index)=>Read(value,table.Columns[index].Type)).ToArray())]);
        }
        // 呼び出しのたびに接続し直すので、開いたままの取引は残らない。
        return answer with{OpenTransactions="0",Tables=after};
    }
    private CrossTable Table(string name)=>this.tables.Single(table=>table.Name==name);
    /// <summary>行を返さない手続きを呼び、戻り値と出力引数を読む。</summary>
    private async Task<CrossAnswer> Call(string call){
        string[] lines;
        try{
            lines=[..Lines(await this.Run("\\pset format unaligned\n\\pset fieldsep '\\t'\n\\pset null '\\\\N'\n\\pset footer off\nCALL "+call+";"))];
        }catch(PostgreSqlException error){return new(Error:new(ErrorKind(error),0));}
        var values=lines.Length==0?[]:lines[0].Split('\t').Zip(lines[1].Split('\t').Select(static value=>Read(value,"string"))).ToDictionary();
        var returned=values.Remove("@@return",out var status)?status:"0";
        return new([],Outputs:values.Count==0?null:values,Returned:returned);
    }
    private async Task<CrossAnswer> Ask(CrossCase item,Dictionary<string,string?>? arguments,bool ordered){
        var call="dbo."+Quote(item.Name);
        var scalar=item.Kind=="function"&&item.Calls[0].Answer.Results is null;
        if(item.Kind!="view"){
            var names=this.parameters.GetValueOrDefault(item.Name)??[];
            call+="("+string.Join(",",(arguments??[]).Select(argument=>Quote(names.Single(name=>name.TrimStart('@').Equals(argument.Key,StringComparison.OrdinalIgnoreCase)))+"=>"+(argument.Value is null?"NULL":"'"+argument.Value.Replace("'","''",StringComparison.Ordinal)+"'")))+")";
        }
        if(this.procedures.Contains(item.Name)){return await this.Call(call);}
        if(this.cursors.Contains(item.Name)){return await this.Fetch(call,ordered);}
        var select="SELECT "+(scalar?call+" AS \"Value\"":"* FROM "+call);
        string output;
        try{
            // 作った型(tinyint)は、結果の説明では元の型になる。列の型は、その場だけのビューに聞く。
            output=await this.Run($"CREATE TEMP VIEW answer AS {select};\nCOPY (SELECT attname,format_type(atttypid,atttypmod) FROM pg_attribute WHERE attrelid='answer'::regclass AND attnum>0 ORDER BY attnum) TO STDOUT;\n\\echo {separator}\nCOPY ({select}) TO STDOUT;");
        }catch(PostgreSqlException error){
            return new(Error:new(ErrorKind(error),0));
        }
        var parts=output.Split(separator+"\n");
        var columns=Lines(parts[0]).Select(static line=>line.Split('\t')).Select(static line=>new CrossResultColumn(line[0],Neutral(line[1]),line[1],true)).ToArray();
        string?[][] rows=[..Lines(parts[1]).Select(line=>line.Split('\t').Select((value,index)=>Read(value,columns[index].Type)).ToArray())];
        return scalar?new(ValueType:columns[0].Type,ValueSqlServer:columns[0].SqlServer,Value:rows[0][0]):new([new(columns,ordered,rows)],Returned:item.Kind=="procedure"?"0":null);
    }
    // 呼ぶ側の決まった形。取引の中で呼び、返った名前の順に FETCH ALL で読む。最後の "@@return" の表は戻り値。
    private async Task<CrossAnswer> Fetch(string call,bool ordered){
        await using var connection=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(this.connection.ConnectionString){Database=this.name,Pooling=false}.ConnectionString);
        await connection.OpenAsync();
        var sets=new List<CrossResult>();
        var returned="0";
        try{
            await using var transaction=await connection.BeginTransactionAsync();
            foreach(var name in (await Rows("SELECT * FROM "+call)).Rows.Select(static row=>row[0]!).ToArray()){
                var (columns,rows)=await Rows("FETCH ALL FROM "+Quote(name));
                if(columns is[{Name:"@@return"}]){returned=rows.Single()[0]!;continue;}
                sets.Add(new(columns,ordered&&sets.Count==0,[..rows.Select(row=>row.Select((value,index)=>value is null?null:Typed(value,columns[index].Type)).ToArray())]));
            }
            await transaction.CommitAsync();
        }catch(PostgresException error){
            return new(Error:new(ErrorKind(new(error.SqlState,"ERROR:  "+error.MessageText+"\nDETAIL:  "+error.Detail)),0));
        }
        return new([..sets],Returned:returned);

        async Task<(CrossResultColumn[] Columns,List<string?[]> Rows)> Rows(string sql){
            // 値は、psql と同じ文字の形で受け取る。
            await using var command=new NpgsqlCommand(sql,connection){AllResultTypesAreUnknown=true};
            await using var reader=await command.ExecuteReaderAsync();
            CrossResultColumn[] columns=[..Enumerable.Range(0,reader.FieldCount).Select(index=>{
                var type=reader.GetDataTypeName(index);
                return new CrossResultColumn(reader.GetName(index),type is "refcursor"?"string":Neutral(type),type,true);
            })];
            var rows=new List<string?[]>();
            while(await reader.ReadAsync()){rows.Add([..Enumerable.Range(0,reader.FieldCount).Select(index=>reader.IsDBNull(index)?null:reader.GetString(index))]);}
            return (columns,rows);
        }
    }
    /// <summary>式を1つずつ計算し、値の文字を返す。失敗した式は、エラーの種類を返す。</summary>
    internal async Task<string?[]> CalculateAsync(IReadOnlyList<string> expressions){
        const string attempt="CREATE FUNCTION pg_temp.attempt(expression text) RETURNS text LANGUAGE plpgsql AS $$ DECLARE result text; BEGIN EXECUTE 'SELECT ('||expression||')::text' INTO result; RETURN result; EXCEPTION WHEN OTHERS THEN RETURN 'エラー '||SQLSTATE; END $$;";
        var list=string.Join(",",expressions.Select(static expression=>Value(expression,"string")));
        return [..Lines(await this.Run(attempt+"\nCOPY (SELECT pg_temp.attempt(item.text) FROM unnest(ARRAY["+list+"]) WITH ORDINALITY AS item(text,place) ORDER BY place) TO STDOUT;"))
            .Select(static line=>Read(line,"string")).Select(static value=>value?.StartsWith("エラー ",StringComparison.Ordinal)==true?"エラー "+ErrorKind(new(value[4..],value.Contains("23514",StringComparison.Ordinal)?"tinyint_range":value)):value)];
    }
    /// <summary>式の値が変わりうると、PostgreSQL が見なすか。計算列に使えるかどうかで調べる。必ずエラーになる式は、調べられないので null。</summary>
    internal async Task<bool?[]> VariesAsync(IReadOnlyList<string> expressions){
        const string check="""
            CREATE FUNCTION pg_temp.varies(expression text) RETURNS boolean LANGUAGE plpgsql AS $$ DECLARE kind text; BEGIN
                EXECUTE 'CREATE TEMP VIEW varying AS SELECT '||expression||' AS value';
                SELECT format_type(atttypid,atttypmod) INTO kind FROM pg_attribute WHERE attrelid='varying'::regclass AND attnum=1;
                DROP VIEW varying;
                EXECUTE 'CREATE TEMP TABLE varying(id integer,value '||kind||' GENERATED ALWAYS AS ('||expression||') STORED)';
                DROP TABLE varying;
                RETURN false;
            EXCEPTION WHEN invalid_object_definition THEN RETURN true; WHEN data_exception OR check_violation OR indeterminate_collation THEN RETURN NULL; END $$;
            """;
        var list=string.Join(",",expressions.Select(static expression=>Value(expression,"string")));
        return [..Lines(await this.Run(check+"\nCOPY (SELECT pg_temp.varies(item.text) FROM unnest(ARRAY["+list+"]) WITH ORDINALITY AS item(text,place) ORDER BY place) TO STDOUT;")).Select(static line=>line switch{"t"=>true,"f"=>false,_=>(bool?)null})];
    }
    private static IEnumerable<string> Lines(string text)=>text.Split('\n').SkipLast(1);
    // COPY の文字の形を、値に戻す。
    private static string? Read(string text,string type){
        if(text=="\\N"){return null;}
        return Typed(Regex.Replace(text,@"\\(.)",static match=>match.Groups[1].Value switch{"b"=>"\b","f"=>"\f","n"=>"\n","r"=>"\r","t"=>"\t","v"=>"\v",var other=>other}),type);
    }
    private static string? Typed(string text,string type){
        return type switch{
            "bool"=>text=="t"?"true":"false",
            "decimal"=>CrossValue.Text(global::System.Data.SqlTypes.SqlDecimal.Parse(text),type),
            "bytes"=>text[2..].ToUpperInvariant(),
            _=>CrossValue.Text(CrossValue.Parse(text,type),type)
        };
    }
    private static string Neutral(string type)=>TypeName().Match(type).Value switch{
        PostgreSqlSupport.Schema+".tinyint"=>"byte","smallint"=>"short","integer"=>"int","bigint"=>"long","boolean"=>"bool","numeric"=>"decimal","real"=>"float","double precision"=>"double",
        "text" or "character" or "character varying"=>"string","date"=>"date","timestamp"=>"datetime","uuid"=>"guid","bytea"=>"bytes",
        _=>throw new NotSupportedException("種類を決めていない型: "+type)
    };
    [GeneratedRegex(@"\A(?:double precision|character varying|[a-z.]+)")]private static partial Regex TypeName();
    [GeneratedRegex(@"DETAIL:\s+Number (\d+), State ")]private static partial Regex Numbered();
    /// <summary>エラーの番号を、製品に依らない種類にする。</summary>
    private static string ErrorKind(PostgreSqlException error)=>error.State switch{
        "22012"=>"divideByZero",
        // 2200H は、番号が列の型に入らないとき。
        "22003" or "22008" or "2200H"=>"overflow",
        "23514"=>error.Message.Contains("tinyint_range",StringComparison.Ordinal)?"overflow":"check",
        "23505"=>"duplicate",
        "23503"=>"foreignKey",
        "23502"=>"notNull",
        "22001"=>"tooLong",
        "22P02" or "22007"=>"conversion",
        "21000"=>"manyRows",
        "2201W"=>"rowLimit",
        "P0001" when error.Message.Contains("The maximum recursion ",StringComparison.Ordinal)=>"recursionLimit",
        // 書き出しが足すエラーには、SQL Server の番号が付いている。
        "P0001" when Numbered().Match(error.Message) is{Success:true} number&&int.Parse(number.Groups[1].Value,CultureInfo.InvariantCulture) is<50000 and var known=>CrossProductServer.ErrorKind(known,error.Message),
        // 手続きが自分で決めたエラー。
        "P0001"=>"user",
        // 種類の決まっていないエラーは、期待したエラーと同じにならないように、文のまま返す。
        _=>error.Message
    };

    /// <summary>書き出しに使う接続文字列。</summary>
    internal static string Administrator=>Environment.GetEnvironmentVariable(PostgreSqlFactAttribute.Variable)!;
    /// <summary>試験の中で作った、または、これから作る DB を開く。終わったら、その DB を消す。</summary>
    internal static PostgreSqlServer Open(string name)=>new(){name=name};
    /// <summary>試験に使う PostgreSQL の版。版で答えの違う形を、版ごとに決めて確かめるときに使う。</summary>
    internal static async Task<int> MajorVersionAsync(){
        await using var server=await CreateAsync([],[]);
        return int.Parse(await server.Run("COPY (SELECT current_setting('server_version_num')::integer/10000) TO STDOUT;"),CultureInfo.InvariantCulture);
    }
    internal string Name=>this.name;
    /// <summary>行の読み取りに渡す、まだ開いていない接続。</summary>
    internal Npgsql.NpgsqlConnection Connect()=>new(new Npgsql.NpgsqlConnectionStringBuilder(this.connection.ConnectionString){Database=this.name,Pooling=false}.ConnectionString);
    /// <summary>SQL を実行し、1行1列の文字を返す。目録の読み取りに渡す。</summary>
    internal async Task<string> ReadText(string sql)=>(await this.Run("\\pset format unaligned\n\\pset tuples_only on\n"+string.Join(";\n",PostgreSqlCatalogReader.Begin)+";\n"+sql+";\nCOMMIT;")).TrimEnd('\n');
    /// <summary>文を続けて実行する。1つでも失敗したら、そこで止めて、その失敗を返す。</summary>
    internal async Task<string> Run(string script,bool administrator=false){
        var start=new ProcessStartInfo("psql"){RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false,
            StandardInputEncoding=new UTF8Encoding(false),StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8};
        foreach(var argument in new[]{"-X","-q","-v","ON_ERROR_STOP=1","-v","VERBOSITY=verbose"}){start.ArgumentList.Add(argument);}
        foreach(var (key,variable) in new[]{("Host","PGHOST"),("Port","PGPORT"),("Username","PGUSER"),("Password","PGPASSWORD"),("Database","PGDATABASE")}){
            if(this.connection.TryGetValue(key,out var value)){start.Environment[variable]=Convert.ToString(value,CultureInfo.InvariantCulture);}
        }
        if(!administrator){start.Environment["PGDATABASE"]=this.name;}
        start.Environment["PGCLIENTENCODING"]="UTF8";
        // 値の書き方、エラーの文の言葉、名前に付くスキーマを、利用者の設定と名前に左右されないようにする。
        start.Environment["PGOPTIONS"]="-c client_min_messages=warning -c datestyle=ISO,YMD -c lc_messages=C -c search_path=pg_catalog";
        using var process=Process.Start(start)!;
        var output=process.StandardOutput.ReadToEndAsync();
        var errors=process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(script+(administrator?";":"")+"\n");
        process.StandardInput.Close();
        await process.WaitForExitAsync();
        var message=await errors;
        if(process.ExitCode!=0){
            throw new PostgreSqlException(StateName().Match(message).Groups[1].Value,message);
        }
        // Windows の psql は、行の終わりを CR と LF で書く。値の中の CR は \r と書かれるので、混ざらない。
        return (await output).Replace("\r\n","\n",StringComparison.Ordinal);
    }
    [GeneratedRegex(@"(?:ERROR|FATAL):  ([0-9A-Z]{5}): ")]private static partial Regex StateName();
    public async ValueTask DisposeAsync()=>await this.Run($"DROP DATABASE IF EXISTS \"{this.name}\" WITH (FORCE)",administrator:true);
}
internal sealed class PostgreSqlException(string state,string message):Exception(message){
    /// <summary>PostgreSQL のエラーの番号。つながらないときは空。</summary>
    internal string State=>state;
}
