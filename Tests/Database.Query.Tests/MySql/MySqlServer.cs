using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Seamless.Database.Compilation;
using Seamless.Database.MySql;
using Seamless.Database.SqlTranslation;
using Writer=Seamless.Database.MySql.MySqlWriter;

namespace Database.Verification.Tests.MySql;

/// <summary>
/// 試験用の表と定義を、使い捨ての MySQL の DB に作り、答えを読む。終わったら、自分で作った DB だけを消す。
/// 答えは、値を文字のまま返す mysql で読む。手続きと <see cref="Connect(string)"/> は、製品と同じ接続の部品を使う。
/// </summary>
[global::Seamless.FLinq.LinqIntercept(false)]
internal sealed partial class MySqlServer(string? existing=null):IAsyncDisposable{
    // 文の区切り。関数の中の ; では区切らない。
    private const string delimiter="//seamless//";
    private readonly string name=existing??"seamless_cross_product_"+Guid.NewGuid().ToString("N");
    private readonly DbConnectionStringBuilder connection=new(){ConnectionString=Environment.GetEnvironmentVariable(MySqlFactAttribute.Variable)!};
    // 引数の名前。宣言の順。
    private readonly Dictionary<string,string[]> parameters=new(StringComparer.OrdinalIgnoreCase);
    // ビューの列の名前と型。
    private readonly Dictionary<string,(string Name,string Type)[]> columns=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,string> returns=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Routine,string Name),(string Type,bool IsOutput)> types=[];
    // 省いた引数の値。MySQL の引数は省けないので、定義の説明に書いた元の既定値を渡す。
    private readonly Dictionary<(string Routine,string Name),string> defaults=[];
    // 手続きが書く表。呼ぶたびに初めの行へ戻す。参照される表が先。
    private static readonly string[] written=["Work","Journal"];
    private CrossTable[] tables=[];
    /// <summary>MySQL の版。</summary>
    internal string Version{get;private set;}="";
    /// <summary>作れなかった定義と、その理由。</summary>
    internal Dictionary<string,string> Failures{get;}=[];

    internal static async Task<MySqlServer> CreateAsync(CrossTable[] tables,IReadOnlyList<(string Name,string[] Statements)> definitions,IReadOnlyList<string>? expressions=null,NativeTypeSource? types=null){
        var result=new MySqlServer{tables=tables};
        await result.Run([$"CREATE DATABASE `{result.name}`"],administrator:true);
        try{
            result.Version=(await result.Run(["SELECT VERSION()"])).Trim();
            await result.Run([MySqlSupport.Session,..MySqlSupport.Statements([..definitions.SelectMany(static definition=>definition.Statements),..expressions??[]]),..tables.Select(table=>TableSql(table,types)),..tables.Select(FillSql).Where(static sql=>sql.Length!=0)]);
            foreach(var (definition,statements) in definitions){
                try{await result.Run([MySqlSupport.Session,..statements]);}catch(MySqlException error){result.Failures.Add(definition,error.Message);}
            }
            foreach(var group in Lines(await result.Run(["SELECT table_name,column_name,column_type FROM information_schema.columns WHERE table_schema=DATABASE() ORDER BY table_name,ordinal_position"])).GroupBy(static line=>line[0])){
                result.columns.Add(group.Key,[..group.Select(static line=>(line[1],line[2]))]);
            }
            foreach(var group in Lines(await result.Run(["SELECT specific_name,parameter_name,dtd_identifier,parameter_mode FROM information_schema.parameters WHERE specific_schema=DATABASE() ORDER BY specific_name,ordinal_position"])).GroupBy(static line=>line[0])){
                // 戻り値は、名前の無い引数として最初に出る。
                result.parameters.Add(group.Key,[..group.Where(static line=>line[1]!="NULL").Select(static line=>line[1])]);
                if(group.FirstOrDefault(static line=>line[1]=="NULL") is{} type){result.returns.Add(group.Key,type[2]);}
                foreach(var line in group.Where(static line=>line[1]!="NULL")){result.types.Add((group.Key,line[1]),(line[2],line[3]!="IN"));}
            }
            foreach(var line in Lines(await result.Run(["SELECT routine_name,routine_comment FROM information_schema.routines WHERE routine_schema=DATABASE() AND routine_comment<>''"]))){
                foreach(var item in line[1].Split(": ",2)[1].Split(", ").Select(static item=>item.Split('=',2))){result.defaults.Add((line[0],"p_"+item[0].ToLowerInvariant()),item[1].Trim('\''));}
            }
        }catch{
            await result.DisposeAsync();
            throw;
        }
        return result;
    }

    /// <summary>表の宣言を MySQL の文にする。C# の DB は、元が char(n) だったことなどを持たないので、文字の列の型は書き手が見る型にする。</summary>
    private static string TableSql(CrossTable table,NativeTypeSource? types){
        string[] keys=[..table.PrimaryKey,..(table.Unique??[]).SelectMany(static unique=>unique)];
        // 長さの決まっていない文字は、キーにできない。
        SqlTypeDescriptor TypeOf(CrossColumn column)=>column.Type=="string"&&types?.Column("dbo",table.Name,column.Name) is{} type&&(type.Length>0||!keys.Contains(column.Name))
            ?type:NativeTypeSource.Parse(column.SqlServer,column.Collation??CrossProductServer.Collation);
        var parts=table.Columns.Select(column=>Quote(column.Name)+" "+Writer.Type(TypeOf(column))+(column.Nullable?" NULL":" NOT NULL")).ToList();
        parts.Add("PRIMARY KEY("+List(table.PrimaryKey)+")");
        foreach(var unique in table.Unique??[]){
            parts.Add("UNIQUE("+List(unique)+")");
            // 後ろの空白だけが違う文字も断る。書き出しが足す索引と同じ。
            if(unique.Any(name=>table.Columns.Single(column=>column.Name==name).Type=="string")){parts.Add("UNIQUE("+string.Join(",",unique.Select(name=>table.Columns.Single(column=>column.Name==name).Type=="string"?"(RTRIM("+Quote(name)+"))":Quote(name)))+")");}
        }
        foreach(var check in table.Checks??[]){
            parts.Add("CHECK("+table.Columns.Aggregate(check,static (text,column)=>Regex.Replace(text,$@"\b{column.Name}\b",Quote(column.Name)))+")");
        }
        foreach(var key in table.ForeignKeys??[]){parts.Add("FOREIGN KEY("+List(key.Columns)+") REFERENCES "+Quote(key.Table)+"("+List(CrossProductFiles.Tables().Single(item=>item.Name==key.Table).PrimaryKey)+")");}
        return "CREATE TABLE "+Quote(table.Name)+"("+string.Join(",",parts)+")";
    }
    private static string FillSql(CrossTable table)=>table.Rows.Length==0?"":"INSERT INTO "+Quote(table.Name)+"("+List(table.Columns.Select(static column=>column.Name))+") VALUES "
        +string.Join(",",table.Rows.Select(row=>"("+string.Join(",",row.Select((value,index)=>Value(value,table.Columns[index].Type)))+")"));
    private static string Value(string? value,string type)=>value is null?"NULL":type switch{
        "string"=>TextValue(value),
        "bytes"=>"X'"+value+"'",
        "guid"=>"X'"+Convert.ToHexString(Guid.Parse(value).ToByteArray())+"'",
        "bool"=>value=="true"?"1":"0",
        // MySQL の日時は6桁まで。7桁目を丸めると 9999 年を超えるので、切り捨てて入れる。
        "date" or "datetime"=>"'"+PostgreSqlServer.SixDigits(value)+"'",
        // float のいちばん大きい数は、短い書き方だと範囲を超える。
        "float"=>Value(((double)float.Parse(value,CultureInfo.InvariantCulture)).ToString("R",CultureInfo.InvariantCulture),"double"),
        "double"=>value.Contains('E',StringComparison.Ordinal)?value:value+"E0",
        _=>value
    };
    internal static string TextValue(string text)=>"_utf8mb4 X'"+Convert.ToHexString(Encoding.UTF8.GetBytes(text))+"'";
    private static string Quote(string text)=>"`"+text.Replace("`","``",StringComparison.Ordinal)+"`";
    private static string List(IEnumerable<string> names)=>string.Join(",",names.Select(Quote));

    /// <summary>1つの定義を呼び、答えを読む。手続きは、後の表の行も読む。表を戻すので、手続きは同時に呼ばない。</summary>
    /// <param name="mode">呼ぶ側の sql_mode。作ったときと違っても、答えは変わらない。</param>
    internal async Task<CrossAnswer> AskAsync(CrossCase item,Dictionary<string,string?>? arguments,string mode,bool ordered=false){
        if(item.Kind!="procedure"){return await this.Ask(item,arguments,mode,ordered);}
        await this.Run([MySqlSupport.Session,..written.Reverse().Select(static table=>"DELETE FROM "+Quote(table)),..written.Select(table=>FillSql(this.Table(table)))]);
        var answer=await this.Ask(item,arguments,mode,ordered);
        var after=new Dictionary<string,string?[][]>();
        foreach(var table in written.Select(this.Table)){
            var columns=this.columns[table.Name];
            after.Add(table.Name,[..Lines(await this.Run(["SELECT "+string.Join(",",columns.Select(static column=>Readable(Quote(column.Name),column.Type)))+" FROM "+Quote(table.Name)+" ORDER BY `Id`"]))
                .Select(line=>line.Select((value,index)=>Read(value,columns[index].Type)).ToArray())]);
        }
        // 呼び出しのたびに接続し直すので、開いたままの取引は残らない。
        return answer with{OpenTransactions="0",Tables=after};
    }
    private CrossTable Table(string name)=>this.tables.Single(table=>table.Name==name);
    private async Task<CrossAnswer> Ask(CrossCase item,Dictionary<string,string?>? arguments,string mode,bool ordered){
        var setting="SET NAMES utf8mb4,sql_mode='"+mode+"'";
        if(item.Kind=="procedure"){return await this.Call(item,arguments,setting,ordered);}
        var inputs=item.Kind=="view"?"":"("+string.Join(",",(this.parameters.GetValueOrDefault(item.Name)??[]).Select(name=>this.Input(item.Name,name,arguments)))+")";
        try{
            var fields=item.Kind=="view"?this.columns[item.Name]:[("Value",this.returns[item.Name])];
            var from=item.Kind=="view"?Quote(item.Name):"(SELECT "+Quote(item.Name)+inputs+" AS `Value`) AS q";
            var rows=Lines(await this.Run([setting,"SELECT "+string.Join(",",fields.Select(static field=>Readable(Quote(field.Name),field.Type)))+" FROM "+from]))
                .Select(row=>row.Select((value,index)=>Read(value,fields[index].Type)).ToArray()).ToArray();
            var described=fields.Select(static field=>new CrossResultColumn(field.Name,Neutral(field.Type),field.Type,true)).ToArray();
            return item.Kind=="view"?new([new(described,false,rows)]):new(ValueType:described[0].Type,ValueSqlServer:described[0].SqlServer,Value:rows[0][0]);
        }catch(MySqlException error){
            return new(Error:new(ErrorKind(error.Number,error.State,error.Message),error.Number));
        }
    }
    /// <summary>式を1つずつ計算し、値の文字を返す。失敗した式は、エラーの種類を返す。</summary>
    internal async Task<string?[]> CalculateAsync(IReadOnlyList<string> expressions){
        const string attempt="CREATE PROCEDURE attempt(expression longtext CHARACTER SET utf8mb4) BEGIN DECLARE state,number text; DECLARE EXIT HANDLER FOR SQLEXCEPTION BEGIN "
            +"GET DIAGNOSTICS CONDITION 1 state=RETURNED_SQLSTATE,number=MYSQL_ERRNO; SELECT CONCAT('!',number,'!',state); END; "
            +"SET @statement=CONCAT('SELECT HEX(CONVERT(CAST((',expression,') AS CHAR) USING utf8mb4))'); PREPARE item FROM @statement; EXECUTE item; DEALLOCATE PREPARE item; END";
        return [..Lines(await this.Run([MySqlSupport.Session,"DROP PROCEDURE IF EXISTS attempt",attempt,..expressions.Select(static expression=>"CALL attempt("+TextValue(expression)+")")])).Select(static line=>{
            var parts=line[0].Split('!');
            return parts.Length==3?"エラー "+ErrorKind(int.Parse(parts[1],CultureInfo.InvariantCulture),parts[2],parts[2]):Read(line[0],"varchar");
        })];
    }
    private static IEnumerable<string[]> Lines(string text)=>text.Split('\n').SkipLast(1).Select(static line=>line.Split('\t'));
    // 文字は番号で、2進の小数は全部の桁で読む。
    private static string Readable(string column,string type)=>Neutral(type) switch{
        "string"=>"HEX(CONVERT("+column+" USING utf8mb4))","bytes" or "guid"=>"HEX("+column+")","float" or "double"=>column+"+0e0","bool"=>column+"+0",_=>column
    };
    private static string? Read(string text,string type)=>text=="NULL"?null:Neutral(type) switch{
        "string"=>Encoding.UTF8.GetString(Convert.FromHexString(text)),
        "bytes"=>text,
        "guid"=>new Guid(Convert.FromHexString(text)).ToString("D"),
        "bool"=>text=="1"?"true":"false",
        "decimal"=>CrossValue.Text(global::System.Data.SqlTypes.SqlDecimal.Parse(text),"decimal"),
        var neutral=>CrossValue.Text(CrossValue.Parse(text,neutral),neutral)
    };
    private string Input(string routine,string name,Dictionary<string,string?>? arguments){
        var given=(arguments??[]).Where(argument=>name.Equals("p_"+argument.Key,StringComparison.OrdinalIgnoreCase)).ToArray();
        return (given.Length==1?given[0].Value:this.defaults[(routine,name)]) is not{} value?"NULL":this.types[(routine,name)].Type=="bit(1)"?Value(value,"bool"):TextValue(value);
    }
    /// <summary>手続きを、製品と同じ接続の部品で呼び、すべての結果と、出力引数と戻り値を読む。</summary>
    private async Task<CrossAnswer> Call(CrossCase item,Dictionary<string,string?>? arguments,string setting,bool ordered){
        await using var connection=this.Connect(administrator:false,setting);
        await connection.OpenAsync();
        await using var command=connection.CreateCommand();
        var names=this.parameters.GetValueOrDefault(item.Name)??[];
        string[] outputs=[..names.Where(name=>this.types[(item.Name,name)].IsOutput)];
        foreach(var name in outputs.Where(static name=>name!="@@return")){
            command.CommandText="SET @"+Quote(name)+"="+this.Input(item.Name,name,arguments);
            await command.ExecuteNonQueryAsync();
        }
        command.CommandText="CALL "+Quote(item.Name)+"("+string.Join(",",names.Select(name=>outputs.Contains(name)?"@"+Quote(name):this.Input(item.Name,name,arguments)))+")";
        var results=new List<CrossResult>();
        try{
            // 準備した文でないと、FLOAT が6桁の文字で返る。出力引数に使う @名前 は、準備した文に書けない。
            if(outputs.Length==0){await command.PrepareAsync();}
            await using var reader=await command.ExecuteReaderAsync();
            do{
                if(reader.FieldCount==0){continue;}
                // 型の名前には、符号の有無と bit の幅が入らない。値の型と、列の大きさで見分ける。
                var columns=reader.GetColumnSchema().Select(static column=>(Name:column.ColumnName,Type:column.DataTypeName!.ToLowerInvariant() switch{
                    "tinyint" when column.DataType==typeof(byte)=>"tinyint unsigned",
                    "bit"=>"bit("+column.ColumnSize+")",
                    var type=>type
                })).ToArray();
                var rows=new List<string?[]>();
                while(await reader.ReadAsync()){
                    rows.Add([..columns.Select((column,index)=>reader.IsDBNull(index)?null:Neutral(column.Type)=="decimal"?Read(reader.GetMySqlDecimal(index).ToString(),column.Type):column.Type=="bit(1)"?reader.GetUInt64(index)!=0?"true":"false":CrossValue.Text(reader.GetValue(index),Neutral(column.Type)))]);
                }
                results.Add(new([..columns.Select(static column=>new CrossResultColumn(column.Name,Neutral(column.Type),column.Type,true))],ordered,[..rows]));
            }while(await reader.NextResultAsync());
        }catch(MySqlConnector.MySqlException error){return new(Error:new(ErrorKind(error.Number,error.SqlState??"",error.Message),error.Number));}
        var values=new Dictionary<string,string?>();
        foreach(var name in outputs){
            var type=this.types[(item.Name,name)].Type;
            command.CommandText="SELECT CAST("+Readable("@"+Quote(name),type)+" AS CHAR)";
            values.Add(name=="@@return"?name:name[2..],await command.ExecuteScalarAsync() is string text?Read(text,type):null);
        }
        var returned=values.Remove("@@return",out var status)?status:"0";
        return new([..results],Outputs:values.Count==0?null:values,Returned:returned);
    }
    /// <summary>書き出した定義の引数の名前で、省いた引数の既定値も入れた、呼び出しの引数。もう一度取り込んだ後は、この名前になる。</summary>
    internal Dictionary<string,string?>? Written(string routine,Dictionary<string,string?>? arguments)=>this.parameters.GetValueOrDefault(routine) is not{Length:>0} names?null:names.Where(static name=>name!="@@return").ToDictionary(static name=>name,
        name=>(arguments??[]).Where(argument=>name.Equals("p_"+argument.Key,StringComparison.OrdinalIgnoreCase)).Select(static argument=>argument.Value).DefaultIfEmpty(this.defaults.GetValueOrDefault((routine,name))).First());
    private static string Neutral(string type)=>type switch{
        "tinyint unsigned"=>"byte","smallint"=>"short","int"=>"int","bigint"=>"long","bit(1)"=>"bool","float"=>"float","double"=>"double","date"=>"date","binary(16)"=>"guid",
        _ when type.StartsWith("decimal",StringComparison.Ordinal)=>"decimal",
        _ when type.StartsWith("datetime",StringComparison.Ordinal)=>"datetime",
        _ when type.StartsWith("varchar",StringComparison.Ordinal)||type.StartsWith("char",StringComparison.Ordinal)||type is "longtext" or "mediumtext" or "text"=>"string",
        _ when type.StartsWith("varbinary",StringComparison.Ordinal)||type=="longblob"=>"bytes",
        _=>throw new NotSupportedException("種類を決めていない型: "+type)
    };
    /// <summary>エラーの番号を、製品に依らない種類にする。</summary>
    private static string ErrorKind(int number,string state,string message)=>(number,state) switch{
        (8672,_)=>"mergeTwice",(1062,_)=>"duplicate",(1451 or 1452,_)=>"foreignKey",(3819,_)=>"check",(1048 or 1364,_)=>"notNull",(1406,_)=>"tooLong",(3636,_)=>"recursionLimit",(544,_)=>"numberGiven",(545,_)=>"numberMissing",
        (_,"22012")=>"divideByZero",(_,"22003" or "22008")=>"overflow",(_,"22018")=>"conversion",(_,"21000")=>"manyRows",(_,"45000")=>"user",(_,"2201W")=>"rowLimit",
        // 種類の決まっていないエラーは、期待したエラーと同じにならないように、文のまま返す。
        _=>message
    };

    /// <summary>この DB への、まだ開いていない接続。</summary>
    /// <param name="initial">開いたときに流す文。</param>
    internal DbConnection Connect(string initial="SELECT 1")=>this.Connect(administrator:false,initial);
    /// <summary>どの DB も選んでいない、まだ開いていない接続。</summary>
    internal static DbConnection Administer()=>new MySqlServer().Connect(administrator:true,"SELECT 1");
    private MySqlConnector.MySqlConnection Connect(bool administrator,string initial){
        var builder=new MySqlConnector.MySqlConnectionStringBuilder(this.connection.ConnectionString){Pooling=false,AllowUserVariables=true};
        if(!administrator){builder.Database=this.name;}
        var opened=new MySqlConnector.MySqlConnection(builder.ConnectionString);
        opened.StateChange+=(_,change)=>{
            if(change.CurrentState!=System.Data.ConnectionState.Open){return;}
            using var command=opened.CreateCommand();
            command.CommandText=initial;
            command.ExecuteNonQuery();
        };
        return opened;
    }
    /// <summary>目録の読み取りと同じ設定で SQL を実行し、1行1列の文字を返す。</summary>
    internal async Task<string> ReadText(string sql){
        await using var connection=this.Connect();
        await connection.OpenAsync();
        await using var command=connection.CreateCommand();
        foreach(var statement in MySqlCatalogReader.Settings){
            command.CommandText=statement;
            await command.ExecuteNonQueryAsync();
        }
        command.CommandText=sql;
        return await MySqlCatalogReader.ReadTextAsync(command);
    }
    private ProcessStartInfo Tool(bool administrator,params string[] options){
        var start=new ProcessStartInfo("mysql"){RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false,
            StandardInputEncoding=new UTF8Encoding(false),StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8};
        foreach(var argument in (string[])["--no-defaults","--batch","--default-character-set=utf8mb4","--protocol=TCP","--skip-column-names",..options]){start.ArgumentList.Add(argument);}
        foreach(var (keys,option) in new[]{(new[]{"Server","Host"},"--host="),(["Port"],"--port="),(["User ID","Uid","User","Username"],"--user=")}){
            foreach(var key in keys){if(this.connection.TryGetValue(key,out var value)){start.ArgumentList.Add(option+Convert.ToString(value,CultureInfo.InvariantCulture));}}
        }
        // パスワードは、ほかの利用者にも見える引数には書かない。
        foreach(var key in new[]{"Password","Pwd"}){if(this.connection.TryGetValue(key,out var value)){start.Environment["MYSQL_PWD"]=Convert.ToString(value,CultureInfo.InvariantCulture);}}
        if(!administrator){start.ArgumentList.Add(this.name);}
        return start;
    }
    /// <summary>SQL ファイルを、利用者がするのと同じように mysql に読ませる。</summary>
    internal static async Task RunFile(string path){
        using var process=Process.Start(new MySqlServer().Tool(administrator:true))!;
        var output=process.StandardOutput.ReadToEndAsync();
        var errors=process.StandardError.ReadToEndAsync();
        try{
            await using var file=File.OpenRead(path);
            await file.CopyToAsync(process.StandardInput.BaseStream);
            process.StandardInput.Close();
        }catch(IOException){
            // 途中の文が失敗すると、残りを読まずに終わる。理由は下で返す。
        }
        await process.WaitForExitAsync();
        _=await output;
        if(process.ExitCode!=0){throw new MySqlException(0,"",await errors);}
    }
    /// <summary>文を続けて実行する。1つでも失敗したら、そこで止めて、その失敗を返す。</summary>
    internal async Task<string> Run(IEnumerable<string> statements,bool administrator=false){
        using var process=Process.Start(this.Tool(administrator))!;
        var output=process.StandardOutput.ReadToEndAsync();
        var errors=process.StandardError.ReadToEndAsync();
        try{
            await process.StandardInput.WriteAsync("DELIMITER "+delimiter+"\n"+string.Concat(statements.Select(static statement=>statement+"\n"+delimiter+"\n")));
            process.StandardInput.Close();
        }catch(IOException){
            // 途中の文が失敗すると、残りを読まずに終わる。理由は下で返す。
        }
        await process.WaitForExitAsync();
        var message=await errors;
        if(process.ExitCode!=0){
            var match=ErrorName().Match(message);
            throw new MySqlException(match.Success?int.Parse(match.Groups[1].Value,CultureInfo.InvariantCulture):0,match.Groups[2].Value,message);
        }
        return (await output).ReplaceLineEndings("\n");
    }
    [GeneratedRegex(@"ERROR (\d+) \(([0-9A-Z]{5})\)")]private static partial Regex ErrorName();
    public async ValueTask DisposeAsync()=>await this.Run([$"DROP DATABASE `{this.name}`"],administrator:true);
}
internal sealed class MySqlException(int number,string state,string message):Exception(message){
    /// <summary>MySQL のエラーの番号。つながらないときは0。</summary>
    internal int Number=>number;
    internal string State=>state;
}
