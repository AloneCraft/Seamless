using System.Data;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;

namespace Database.Verification.Tests;

/// <summary>試験用の表と定義を、使い捨ての SQL Server の DB に作り、答えを読む。終わったら、自分で作った DB だけを消す。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
internal sealed class CrossProductServer:IAsyncDisposable{
    internal const string Collation="SQL_Latin1_General_CP1_CI_AS";
    private const int compatibilityLevel=170;
    // 手続きが書く表。呼ぶたびに初めの行へ戻す。参照される表を先に入れる。
    private static readonly string[] written=["Work","Journal"];
    // 手続きが書く表のうち、この DB にある物。
    private CrossTable[] WrittenTables=>[..written.SelectMany(name=>this.tables.Where(item=>item.Name==name))];
    private readonly string name="SeamlessCrossProduct_"+Guid.NewGuid().ToString("N");
    private readonly string master;
    private readonly CrossTable[] tables;
    // ゲートウェイは、変数の宣言と呼び出しを並べた文を受けない。そのときは、手続きの名前と引数だけを送る。
    private readonly bool nameOnly;
    internal CrossProductServer(string master,CrossTable[] tables,bool nameOnly=false){this.master=master;this.tables=tables;this.nameOnly=nameOnly;}
    internal string ConnectionString=>new SqlConnectionStringBuilder(this.master){InitialCatalog=this.name,Pooling=false}.ConnectionString;

    internal static async Task<CrossProductServer> CreateAsync(CrossTable[] tables,IEnumerable<string> definitions,string collation=Collation){
        var master=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){InitialCatalog="master",Pooling=false}.ConnectionString;
        var result=new CrossProductServer(master,tables);
        await using(var connection=new SqlConnection(master)){
            await connection.OpenAsync();
            await Run(connection,$"CREATE DATABASE [{result.name}] COLLATE {collation}");
        }
        try{
            await using var connection=new SqlConnection(result.ConnectionString);
            await connection.OpenAsync();
            await Run(connection,$"ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL={compatibilityLevel.ToString(CultureInfo.InvariantCulture)}");
            await Run(connection,"ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON");
            foreach(var table in tables){await Run(connection,TableSql(table));}
            foreach(var table in tables){await result.Fill(connection,table);}
            foreach(var type in CrossProductFiles.TableTypes()){await Run(connection,TableTypeSql(type));}
            var failures=new List<string>();
            foreach(var definition in definitions){
                try{await Run(connection,definition);}catch(SqlException error){failures.Add($"{error.Number} {error.Message}\n{definition}");}
            }
            if(failures.Count>0){throw new InvalidDataException("SQL Server に作れない定義があります。\n"+string.Join("\n\n",failures));}
        }catch{
            await result.DisposeAsync();
            throw;
        }
        return result;
    }

    private static string ColumnSql(CrossColumn column)=>$"[{column.Name}] {column.SqlServer}{(column.Collation is null?"":" COLLATE "+column.Collation)} {(column.Nullable?"NULL":"NOT NULL")}";
    /// <summary>表の型の宣言を SQL Server の文にする。表の型の制約には名前を付けられない。</summary>
    private static string TableTypeSql(CrossTable type)=>$"CREATE TYPE dbo.{type.Name} AS TABLE({string.Join(",",[..type.Columns.Select(ColumnSql),$"PRIMARY KEY({string.Join(",",type.PrimaryKey)})",..(type.Checks??[]).Select(static check=>$"CHECK({check})")])})";
    /// <summary>表の宣言を SQL Server の文にする。</summary>
    internal static string TableSql(CrossTable table){
        var parts=table.Columns.Select(ColumnSql).ToList();
        parts.Add($"CONSTRAINT PK_{table.Name} PRIMARY KEY({string.Join(",",table.PrimaryKey)})");
        foreach(var unique in table.Unique??[]){parts.Add($"CONSTRAINT UQ_{table.Name}_{string.Join("_",unique)} UNIQUE({string.Join(",",unique)})");}
        var number=0;
        foreach(var check in table.Checks??[]){parts.Add($"CONSTRAINT CK_{table.Name}_{(++number).ToString(CultureInfo.InvariantCulture)} CHECK({check})");}
        foreach(var key in table.ForeignKeys??[]){parts.Add($"CONSTRAINT FK_{table.Name}_{key.Table} FOREIGN KEY({string.Join(",",key.Columns)}) REFERENCES dbo.{key.Table}");}
        return $"CREATE TABLE dbo.{table.Name}({string.Join(",",parts)})";
    }

    internal async Task Fill(SqlConnection connection,CrossTable table){
        foreach(var row in table.Rows){
            await using var command=new SqlCommand($"INSERT dbo.{table.Name}({string.Join(",",table.Columns.Select(static column=>$"[{column.Name}]"))}) VALUES({string.Join(",",table.Columns.Select(static (_,index)=>"@p"+index.ToString(CultureInfo.InvariantCulture)))})",connection);
            for(var index=0;index<row.Length;index++){
                var column=table.Columns[index];
                var parameter=Parameter("@p"+index.ToString(CultureInfo.InvariantCulture),column.Type,row[index]);
                if(column.SqlServer=="money"){parameter.SqlDbType=SqlDbType.Money;}
                command.Parameters.Add(parameter);
            }
            await command.ExecuteNonQueryAsync();
        }
    }

    private static SqlParameter Parameter(string name,string type,string? value){
        var parameter=new SqlParameter(name,type switch{
            "byte"=>SqlDbType.TinyInt,"short"=>SqlDbType.SmallInt,"int"=>SqlDbType.Int,"long"=>SqlDbType.BigInt,"bool"=>SqlDbType.Bit,"decimal"=>SqlDbType.Decimal,
            "float"=>SqlDbType.Real,"double"=>SqlDbType.Float,"string"=>SqlDbType.NVarChar,"date"=>SqlDbType.Date,"datetime"=>SqlDbType.DateTime2,
            "guid"=>SqlDbType.UniqueIdentifier,"bytes"=>SqlDbType.VarBinary,_=>throw new NotSupportedException("知らない型: "+type)
        }){Value=CrossValue.Parse(value,type)??DBNull.Value};
        if(type is "string" or "bytes"){parameter.Size=4000;}
        return parameter;
    }

    internal async Task<CrossEnvironment> EnvironmentAsync(){
        await using var connection=new SqlConnection(this.ConnectionString);
        await connection.OpenAsync();
        await using var command=new SqlCommand("SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(40)),CAST(SERVERPROPERTY('Edition') AS nvarchar(80)),(SELECT host_platform FROM sys.dm_os_host_info),CAST(SERVERPROPERTY('Collation') AS nvarchar(80)),collation_name,CAST(compatibility_level AS int) FROM sys.databases WHERE database_id=DB_ID()",connection);
        await using var reader=await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return new("SQL Server",reader.GetString(0),reader.GetString(1),reader.GetString(2),reader.GetString(3),reader.GetString(4),reader.GetInt32(5));
    }

    /// <summary>1つの定義を、決めた引数の組ごとに呼び、答えを読む。</summary>
    internal async Task<CrossCall[]> AskAsync(CrossSource source){
        await using var connection=new SqlConnection(this.ConnectionString);
        await connection.OpenAsync();
        var parameters=await Parameters(connection,source.Name);
        var calls=new List<CrossCall>();
        foreach(var arguments in source.Calls){
            foreach(var unknown in arguments.Keys.Where(key=>parameters.All(parameter=>parameter.Name!="@"+key))){throw new InvalidDataException($"{source.Name} に引数 {unknown} がありません。");}
            var answer=await this.Ask(connection,source,parameters,arguments,false);
            CrossAnswer? stopped=null;
            if(source.Kind=="procedure"&&answer.Error is not null){
                stopped=await this.Ask(connection,source,parameters,arguments,true);
                if(CrossProductFiles.Same(answer,stopped)){stopped=null;}
            }
            calls.Add(new(arguments.Count==0?null:arguments,answer,stopped));
        }
        return [..calls];
    }

    internal sealed record Declared(string Name,string Type,string SqlServer,bool Output);
    internal static async Task<Declared[]> Parameters(SqlConnection connection,string name){
        await using var command=new SqlCommand("SELECT p.name,t.name,p.max_length,p.precision,p.scale,p.is_output,t.is_table_type FROM sys.parameters p JOIN sys.types t ON t.user_type_id=p.user_type_id WHERE p.object_id=OBJECT_ID('dbo.'+@name) ORDER BY p.parameter_id",connection);
        command.Parameters.AddWithValue("@name",name);
        await using var reader=await command.ExecuteReaderAsync();
        var result=new List<Declared>();
        while(await reader.ReadAsync()){
            var type=reader.GetString(1);
            var length=reader.GetInt16(2);
            if(type is "nchar" or "nvarchar"){length/=2;}
            // 表の形の引数は、この試験からは渡さない。渡さなければ空の表になる。
            if(reader.GetBoolean(6)){continue;}
            result.Add(new(reader.GetString(0),Neutral(type),Declare(type,length,reader.GetByte(3),reader.GetByte(4)),reader.GetBoolean(5)));
        }
        return [..result];
    }

    internal async Task<CrossAnswer> Ask(SqlConnection connection,CrossSource source,Declared[] parameters,Dictionary<string,string?> arguments,bool stopsOnError){
        await Run(connection,"IF @@TRANCOUNT>0 ROLLBACK");
        if(source.Kind=="procedure"){
            foreach(var table in this.WrittenTables.Reverse()){await Run(connection,"DELETE FROM dbo."+table.Name);}
            foreach(var table in this.WrittenTables){await this.Fill(connection,table);}
        }
        await using var command=new SqlCommand{Connection=connection};
        var used=parameters.Where(parameter=>arguments.ContainsKey(parameter.Name.TrimStart('@'))).ToArray();
        // 関数の戻り値は、名前の無い1番目の引数として記録されている。
        var returned=source.Kind=="function"?parameters.FirstOrDefault(static parameter=>parameter.Name.Length==0):null;
        var declare=new StringBuilder();
        foreach(var parameter in used){
            // 引数の型への変換も、呼び出しと同じ SQL Server に任せる。
            var plain=parameter.Name.TrimStart('@');
            command.Parameters.Add(Parameter("@in_"+plain,parameter.Type,arguments[plain]));
            declare.Append(CultureInfo.InvariantCulture,$"DECLARE {parameter.Name} {parameter.SqlServer}=@in_{plain};");
        }
        var list=string.Join(",",used.Select(parameter=>source.Kind=="procedure"?$"{parameter.Name}={parameter.Name}{(parameter.Output?" OUTPUT":"")}":parameter.Name));
        var outputs=used.Where(static parameter=>parameter.Output).ToArray();
        switch(source.Kind){
            case "view":command.CommandText=$"SELECT * FROM dbo.{source.Name}";break;
            case "function":command.CommandText=declare+(returned is null?$"SELECT * FROM dbo.{source.Name}({list})":$"SELECT dbo.{source.Name}({list}) AS Value");break;
            default:
                var call=$"EXEC @return=dbo.{source.Name} {list};";
                if(stopsOnError){call="BEGIN TRY "+call+" END TRY BEGIN CATCH THROW; END CATCH;";}
                command.CommandText=$"DECLARE @return int;{declare}{call}SELECT @return AS [return]{string.Concat(outputs.Select(static parameter=>","+parameter.Name+" AS ["+parameter.Name.TrimStart('@')+"]"))};";
                break;
        }
        SqlParameter? returnedValue=null;
        if(this.nameOnly&&source.Kind=="procedure"){
            command.CommandType=System.Data.CommandType.StoredProcedure;
            command.CommandText="dbo."+source.Name;
            foreach(SqlParameter parameter in command.Parameters){parameter.ParameterName="@"+parameter.ParameterName["@in_".Length..];}
            foreach(var output in outputs){command.Parameters[output.Name].Direction=System.Data.ParameterDirection.InputOutput;}
            returnedValue=command.Parameters.Add(new SqlParameter{ParameterName="@__status",SqlDbType=System.Data.SqlDbType.Int,Direction=System.Data.ParameterDirection.ReturnValue});
        }
        var results=new List<CrossResult>();
        // 通知の中で投げた例外は SqlClient が捨てる。種類の決まっていないエラーを見落とさないように、種類は読み終わってから決める。
        SqlError? failed=null;
        void Fail(SqlError error){if(error.Class>10){failed??=error;}}
        void Receive(object sender,SqlInfoMessageEventArgs message){foreach(SqlError error in message.Errors){Fail(error);}}
        // 重さ16までのエラーを通知として受け取り、SQL Server が次の文へ進んだ後の答えも読む。
        connection.FireInfoMessageEventOnUserErrors=true;
        connection.InfoMessage+=Receive;
        try{
            await using var reader=await command.ExecuteReaderAsync();
            do{
                if(reader.FieldCount==0){continue;}
                var before=failed;
                var columns=(await reader.GetColumnSchemaAsync()).Select(static column=>{
                    var type=column.DataTypeName!;
                    return new CrossResultColumn(column.ColumnName,Neutral(type),Declare(type,column.ColumnSize??0,(byte)(column.NumericPrecision??0),(byte)(column.NumericScale??0)),column.AllowDBNull??true);
                }).ToArray();
                var rows=new List<string?[]>();
                while(await reader.ReadAsync()){
                    rows.Add([..columns.Select((column,index)=>reader.IsDBNull(index)?null:CrossValue.Text(column.Type=="decimal"&&column.SqlServer!="money"?reader.GetSqlDecimal(index):reader.GetValue(index),column.Type))]);
                }
                // 途中の行で失敗した結果は、行が決まっていないので書かない。
                if(!ReferenceEquals(before,failed)){rows.Clear();}
                if(!source.Ordered){rows=[..rows.OrderBy(static row=>CrossValue.Row(row),StringComparer.Ordinal)];}
                results.Add(new(columns,source.Ordered,[..rows]));
            }while(await reader.NextResultAsync());
        }catch(SqlException error){
            foreach(SqlError item in error.Errors){Fail(item);}
        }finally{
            connection.InfoMessage-=Receive;
            connection.FireInfoMessageEventOnUserErrors=false;
        }
        var failure=failed is null?null:new CrossError(ErrorKind(failed.Number,failed.Message),failed.Number);
        if(source.Kind=="view"||source.Kind=="function"&&returned is null){return new([..results],Error:failure);}
        if(source.Kind=="function"){return failure is null?new(ValueType:returned!.Type,ValueSqlServer:returned.SqlServer,Value:results[0].Rows[0][0]):new(ValueType:returned!.Type,ValueSqlServer:returned.SqlServer,Error:failure);}
        string? status=null;
        Dictionary<string,string?>? values=null;
        if(failure is null&&returnedValue is not null){
            status=returnedValue.Value is DBNull or null?null:Convert.ToString(returnedValue.Value,CultureInfo.InvariantCulture);
            if(outputs.Length>0){values=outputs.ToDictionary(static parameter=>parameter.Name.TrimStart('@'),parameter=>command.Parameters[parameter.Name].Value is var value&&value is null or DBNull?null:CrossValue.Text(value,parameter.Type));}
        }
        // 最後の1行は、この試験が足した戻り値と出力引数。止まったときは無い。
        if(results.Count>0&&results[^1].Columns[0].Name=="return"){
            var last=results[^1];
            results.RemoveAt(results.Count-1);
            status=last.Rows[0][0];
            if(outputs.Length>0){values=outputs.Select((parameter,index)=>(parameter.Name.TrimStart('@'),last.Rows[0][index+1])).ToDictionary(static item=>item.Item1,static item=>item.Item2);}
        }
        var open=await Scalar(connection,"SELECT @@TRANCOUNT");
        await Run(connection,"IF @@TRANCOUNT>0 ROLLBACK");
        var after=new Dictionary<string,string?[][]>();
        foreach(var before in this.WrittenTables){
            await using var read=new SqlCommand($"SELECT {string.Join(",",before.Columns.Select(static column=>$"[{column.Name}]"))} FROM dbo.{before.Name} ORDER BY Id",connection);
            await using var reader=await read.ExecuteReaderAsync();
            var rows=new List<string?[]>();
            while(await reader.ReadAsync()){rows.Add([..before.Columns.Select((column,index)=>CrossValue.Text(reader.GetValue(index),column.Type))]);}
            after.Add(before.Name,[..rows]);
        }
        return new([..results],Outputs:values,Returned:status,Error:failure,OpenTransactions:open,Tables:after);
    }

    /// <summary>エラーの番号を、製品に依らない種類にする。</summary>
    internal static string ErrorKind(int number,string message)=>number switch{
        8134=>"divideByZero",
        220 or 232 or 234 or 237 or 292 or 517 or 8115=>"overflow",
        2601 or 2627=>"duplicate",
        547=>message.Contains("CHECK",StringComparison.Ordinal)?"check":"foreignKey",
        515=>"notNull",
        2628 or 8152=>"tooLong",
        241 or 242 or 245 or 8114=>"conversion",
        512=>"manyRows",
        530=>"recursionLimit",
        8672=>"mergeTwice",
        544=>"numberGiven",
        545=>"numberMissing",
        8107=>"numberTwoTables",
        208=>"missingTable",
        1014=>"rowLimit",
        >=50000=>"user",
        _=>throw new NotSupportedException($"種類を決めていないエラー {number}: {message}")
    };
    private static string Neutral(string type)=>type switch{
        "tinyint"=>"byte","smallint"=>"short","int"=>"int","bigint"=>"long","bit"=>"bool","decimal" or "numeric" or "money" or "smallmoney"=>"decimal","real"=>"float","float"=>"double",
        "char" or "varchar" or "nchar" or "nvarchar"=>"string","date"=>"date","time"=>"time","datetime" or "datetime2" or "smalldatetime"=>"datetime","uniqueidentifier"=>"guid","varbinary" or "binary"=>"bytes",
        _=>throw new NotSupportedException("種類を決めていない型: "+type)
    };
    private static string Declare(string type,int length,byte precision,byte scale)=>type switch{
        "decimal" or "numeric"=>$"decimal({precision.ToString(CultureInfo.InvariantCulture)},{scale.ToString(CultureInfo.InvariantCulture)})",
        "datetime2" or "time"=>$"{type}({scale.ToString(CultureInfo.InvariantCulture)})",
        "char" or "varchar" or "nchar" or "nvarchar" or "varbinary" or "binary"=>$"{type}({(length is -1 or int.MaxValue?"max":length.ToString(CultureInfo.InvariantCulture))})",
        _=>type
    };
    private static async Task Run(SqlConnection connection,string sql){
        await using var command=new SqlCommand(sql,connection);
        await command.ExecuteNonQueryAsync();
    }
    private static async Task<string> Scalar(SqlConnection connection,string sql){
        await using var command=new SqlCommand(sql,connection);
        return Convert.ToString(await command.ExecuteScalarAsync(),CultureInfo.InvariantCulture)!;
    }
    public async ValueTask DisposeAsync(){
        await using var connection=new SqlConnection(this.master);
        await connection.OpenAsync();
        await Run(connection,$"ALTER DATABASE [{this.name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;DROP DATABASE [{this.name}]");
    }
}
