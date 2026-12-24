using System.Buffers.Binary;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Seamless.Database.Compilation;
using Seamless.Database.Oracle;
using Seamless.Database.Rdbms;

namespace Database.Verification.Tests;

/// <summary>1つの定義の、作る文と、答えの列が Oracle の NULL を何として返すか。</summary>
internal sealed record OracleDefinition(string Name,string[] Statements,IReadOnlyDictionary<string,OracleTextState> Results,NativeParameter[] Parameters);

/// <summary>
/// 試験用の表と定義を、使い捨ての Oracle の DB に作り、答えを読む。スキーマ dbo は利用者として作り、終わったら自分で作った利用者だけを消す。
/// 接続の部品を足さずに済むように、Oracle に付いてくる sqlplus を使う。文と値は16進の文字で渡し、画面の書式や文字コードに左右されないようにする。
/// </summary>
[global::Seamless.FLinq.LinqIntercept(false)]
internal sealed class OracleServer:IAsyncDisposable{
    private const string done="====seamless====";
    private const string owner="dbo";
    private readonly Process process;
    private readonly Task<string> errors;
    private bool created;
    // 作った利用者のパスワード。でたらめに決め、利用者と一緒に消える。
    private readonly string password=Guid.NewGuid().ToString("N");
    private static string Connect(string user,object password)=>"CONNECT "+user+"/\""+password+"\"@//"+Connection["Data Source"];
    private static DbConnectionStringBuilder Connection=>new(){ConnectionString=Environment.GetEnvironmentVariable(OracleFactAttribute.Variable)!};
    private static string Administrator=>Connect(Convert.ToString(Connection["User Id"],CultureInfo.InvariantCulture)!,Connection["Password"]);
    /// <summary>Oracle の版。</summary>
    internal string Version{get;private set;}="";
    /// <summary>作れなかった定義と、その理由。</summary>
    internal Dictionary<string,string> Failures{get;}=[];
    private OracleServer(){
        var start=new ProcessStartInfo("sqlplus"){RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false,
            StandardInputEncoding=new UTF8Encoding(false),StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8};
        foreach(var argument in new[]{"-S","-L","/nolog"}){start.ArgumentList.Add(argument);}
        start.Environment["NLS_LANG"]="AMERICAN_AMERICA.AL32UTF8";
        this.process=Process.Start(start)!;
        this.errors=this.process.StandardError.ReadToEndAsync();
    }

    internal static async Task<OracleServer> CreateAsync(IReadOnlyList<string> tables,IReadOnlyList<string> rows,IReadOnlyList<OracleDefinition> definitions,IReadOnlyList<string>? expressions=null){
        var result=new OracleServer();
        try{
            var lines=await result.Run("SET DEFINE OFF\nSET HEADING OFF\nSET FEEDBACK OFF\nSET PAGESIZE 0\nSET LINESIZE 32767\nSET TRIMOUT ON\nSET SERVEROUTPUT ON SIZE UNLIMITED FORMAT WRAPPED\n"+Administrator+"\nSELECT 'V|'||banner_full FROM v$version;");
            result.Version=lines.FirstOrDefault(static line=>line.StartsWith("V|",StringComparison.Ordinal))?[2..]??throw new InvalidOperationException("Oracle につながりません。\n"+string.Join("\n",lines));
            // 同じ名前の利用者が既にいれば、ここで失敗する。ほかの人が作った物は消さない。
            await result.Execute("CREATE USER \""+owner+"\" IDENTIFIED BY \""+result.password+"\"");
            result.created=true;
            await result.Execute("GRANT CREATE SESSION,UNLIMITED TABLESPACE TO \""+owner+"\"");
            await result.Execute(readerText);
            foreach(var statement in OracleSupport.Statements([..tables,..definitions.SelectMany(static definition=>definition.Statements),..expressions??[]]).Concat(tables).Concat(rows)){await result.Execute(statement);}
            foreach(var definition in definitions){
                try{
                    foreach(var statement in definition.Statements){await result.Execute(statement);}
                }catch(OracleException error){result.Failures.Add(definition.Name,error.Message);}
            }
            // 表を返す関数は、呼んだ人の権限で動く。管理者からは呼べないので、作った利用者で読む。
            await result.Run(Connect("\""+owner+"\"",result.password)+"\nSET SERVEROUTPUT ON SIZE UNLIMITED FORMAT WRAPPED");
        }catch{
            await result.DisposeAsync();
            throw;
        }
        return result;
    }

    /// <summary>1つのビューか関数を呼び、答えを読む。</summary>
    internal async Task<CrossAnswer> AskAsync(CrossCase item,OracleDefinition definition,Dictionary<string,string?>? arguments,CrossAnswer expected){
        var call="\""+owner+"\".\""+item.Name+"\"";
        if(item.Kind!="view"&&definition.Parameters.Length>0){
            call+="("+string.Join(",",definition.Parameters.Select(parameter=>"\""+parameter.Name+"\"=>"+Literal(arguments!.Single(argument=>argument.Key.TrimStart('@').Equals(parameter.Name.TrimStart('@'),StringComparison.OrdinalIgnoreCase)).Value,parameter.ClrType)))+")";
        }
        var scalar=item.Kind=="function"&&item.Calls[0].Answer.Results is null;
        string[] lines;
        try{lines=await this.Read("SELECT "+(scalar?call+" AS \"Value\" FROM dual":"* FROM "+call));}
        catch(OracleException error){return new(Error:new(ErrorKind(error),0));}
        // 列の説明は「C|名前|型|文字の種類|長さ|桁|小数の桁」。
        var columns=lines.TakeWhile(static line=>line.StartsWith("C|",StringComparison.Ordinal)).Select(static line=>line.Split('|')).Select(static line=>(Name:FromHex(line[1]),Type:Neutral(line))).ToArray();
        // 関数の戻り値の NUMBER には、桁の情報が付かない。
        if(scalar&&columns[0].Type=="number"){columns[0].Type=expected.ValueType!;}
        string?[][] rows=[..lines.Skip(columns.Length).Select(line=>line.Split('|').Skip(1).Select((value,index)=>{
            var text=Value(value,columns[index].Type);
            // 空の文字列は NULL で返る。列の C# の型が NULL を許さなければ、空の文字列として読む。
            return text is null&&definition.Results.GetValueOrDefault(columns[index].Name).Empty?"":text;
        }).ToArray())];
        return scalar?new(ValueType:columns[0].Type,Value:rows[0][0]):new([new([..columns.Select(static column=>new CrossResultColumn(column.Name,column.Type,"",true))],false,rows)]);
    }
    /// <summary>式を1つずつ計算し、値の文字を返す。失敗した式は、エラーの種類を返す。</summary>
    internal async Task<(string Type,string? Value)[]> CalculateAsync(IReadOnlyList<string> expressions){
        var result=new List<(string,string?)>();
        foreach(var expression in expressions){
            try{
                var lines=await this.Read("SELECT "+expression+" AS \"Value\" FROM dual");
                var type=Neutral(lines[0].Split('|'));
                if(type=="number"){type="decimal";}
                result.Add((type,Value(lines[1].Split('|')[1],type)));
            }catch(OracleException error){result.Add(("エラー","エラー "+ErrorKind(error)));}
        }
        return [..result];
    }
    /// <summary>1列だけの問い合わせの答えを読む。</summary>
    internal async Task<string?[]> ColumnAsync(string select){
        var lines=await this.Read(select);
        var type=Neutral(lines[0].Split('|'));
        if(type=="number"){type="decimal";}
        return [..lines.Skip(1).Select(line=>Value(line.Split('|')[1],type))];
    }
    /// <summary>文を動かし、失敗すればエラーの種類を返す。</summary>
    internal async Task<string?> TryAsync(string statement){
        try{await this.Execute(statement);return null;}catch(OracleException error){return ErrorKind(error);}
    }
    /// <summary>値を、SQL の定数にする。</summary>
    internal static string Literal(string? value,string type)=>value is null?"NULL":type switch{
        "string" or "System.String" or "System.Decimal" or "decimal" or "bool" or "byte" or "short" or "int" or "long" or "float" or "double" or "bytes"=>
            new OracleWriter(new(null,new("","",[],[]))).Literal(CrossValue.Parse(value,type switch{"System.String"=>"string","System.Decimal"=>"decimal",_=>type})),
        "System.Int32"=>value,
        "guid"=>"HEXTORAW('"+Guid.Parse(value).ToString("N")+"')",
        "date"=>"DATE '"+value+"'",
        "datetime"=>"TIMESTAMP '"+value.Replace('T',' ')+"'",
        _=>throw new NotSupportedException("種類を決めていない型: "+type)
    };
    private static string FromHex(string text)=>Encoding.BigEndianUnicode.GetString(Convert.FromHexString(text));
    private static string? Value(string text,string type)=>text=="N"?null:type switch{
        // 片方だけの補助文字も、番号のまま文字に戻す。
        "string"=>string.Concat(Convert.FromHexString(text).Chunk(2).Select(static unit=>(char)BinaryPrimitives.ReadUInt16BigEndian(unit))),
        "decimal"=>CrossValue.Text(global::System.Data.SqlTypes.SqlDecimal.Parse(text),type),
        "double"=>CrossValue.Text(BinaryPrimitives.ReadDoubleBigEndian(Convert.FromHexString(text)),type),
        "float"=>CrossValue.Text(BinaryPrimitives.ReadSingleBigEndian(Convert.FromHexString(text)),type),
        "guid"=>Guid.ParseExact(text,"N").ToString("D"),
        "bytes"=>text,
        _=>CrossValue.Text(CrossValue.Parse(text,type),type)
    };
    // 番号は DBMS_SQL の型の番号。
    private static string Neutral(string[] column)=>(column[2],column[5],column[6]) switch{
        ("1" or "96" or "112",_,_)=>"string",
        ("2","3","0")=>"byte",("2","5","0")=>"short",("2","10","0")=>"int",("2","19","0")=>"long",("2","0",_)=>"number",("2",_,_)=>"decimal",
        ("100",_,_)=>"float",("101",_,_)=>"double",("12",_,_)=>"date",("180",_,_)=>"datetime",("252",_,_)=>"bool",
        ("23",_,_)=>column[4]=="16"?"guid":"bytes",
        _=>throw new NotSupportedException("種類を決めていない型: "+string.Join("|",column))
    };
    /// <summary>エラーの番号を、製品に依らない種類にする。</summary>
    private static string ErrorKind(OracleException error)=>error.Code switch{
        -1476=>"divideByZero",
        -1426 or -1438 or -1841=>"overflow",
        -1722=>"conversion",
        -1427=>"manyRows",
        -1=>"duplicate",
        -2290=>"check",
        -2291 or -2292=>"foreignKey",
        -1400 or -1407=>"notNull",
        -12899=>"tooLong",
        // 補助の関数が、同じ答えにできない値を断った。
        -20999=>"refused",
        // 種類の決まっていないエラーは、期待したエラーと同じにならないように、文のまま返す。
        _=>error.Message
    };

    // ---- sqlplus とのやり取り ----
    // 長い文は、1行に入る長さに切って渡す。
    private static string Assign(string statement)=>string.Concat(statement.Chunk(300).Select(static part=>"text:=text||TO_NCLOB(UTL_I18N.RAW_TO_NCHAR(HEXTORAW('"+Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(part))+"'),'AL16UTF16'));\n"));
    private const string caught="EXCEPTION WHEN OTHERS THEN DBMS_OUTPUT.PUT_LINE('E|'||SQLCODE||'|'||RAWTOHEX(UTL_I18N.STRING_TO_RAW(TO_NCHAR(SQLERRM),'AL16UTF16')));\nEND;\n/";
    internal async Task Execute(string statement){
        try{_=await this.Block("DECLARE text NCLOB; BEGIN\n"+Assign(statement)+"EXECUTE IMMEDIATE TO_CLOB(text);\n"+caught);}
        catch(OracleException error) when(error.Code==-24344){
            // 作れたが、中身に誤りがある。
            var lines=await this.Read("SELECT line||':'||position||' '||text AS text FROM all_errors WHERE owner='"+owner+"' ORDER BY name,type,sequence");
            throw new OracleException(error.Code,string.Join("\n",lines.Skip(1).Select(static line=>Value(line.Split('|')[1],"string")))+"\n"+statement);
        }catch(OracleException error){throw new OracleException(error.Code,error.Message+"\n"+statement);}
    }
    // 読み取りの手続きは1回だけ作る。文ごとに組み立て直すと、それだけで時間のほとんどを使う。
    private const string reader="seamless_test_read";
    private Task<string[]> Read(string select)=>this.Block("DECLARE text NCLOB; BEGIN\n"+Assign(select)+"\""+owner+"\"."+reader+"(text);\n"+caught);
    private const string readerText="CREATE PROCEDURE \""+owner+"\"."+reader+"(text IN NCLOB) AUTHID CURRENT_USER IS c INTEGER; ignored INTEGER; n INTEGER; d DBMS_SQL.DESC_TAB3; line VARCHAR2(32767);\n"
        +"num NUMBER; nch NVARCHAR2(4000); chr_ VARCHAR2(4000); dat DATE; tim TIMESTAMP_UNCONSTRAINED; bin RAW(2000); flo BINARY_FLOAT; dou BINARY_DOUBLE; boo BOOLEAN; big NCLOB;\n"
        +"FUNCTION hex(v NVARCHAR2) RETURN VARCHAR2 IS BEGIN RETURN NVL(RAWTOHEX(UTL_I18N.STRING_TO_RAW(v,'AL16UTF16')),'N'); END;\nBEGIN\n"
        +"""
        c:=DBMS_SQL.OPEN_CURSOR;
        DBMS_SQL.PARSE(c,TO_CLOB(text),DBMS_SQL.NATIVE);
        DBMS_SQL.DESCRIBE_COLUMNS3(c,n,d);
        FOR i IN 1..n LOOP
            DBMS_OUTPUT.PUT_LINE('C|'||hex(TO_NCHAR(d(i).col_name))||'|'||d(i).col_type||'|'||d(i).col_charsetform||'|'||d(i).col_max_len||'|'||d(i).col_precision||'|'||d(i).col_scale);
            CASE WHEN d(i).col_type=2 THEN DBMS_SQL.DEFINE_COLUMN(c,i,num);
                WHEN d(i).col_type IN (1,96) AND d(i).col_charsetform=2 THEN DBMS_SQL.DEFINE_COLUMN(c,i,nch,4000);
                WHEN d(i).col_type IN (1,96) THEN DBMS_SQL.DEFINE_COLUMN(c,i,chr_,4000);
                WHEN d(i).col_type=12 THEN DBMS_SQL.DEFINE_COLUMN(c,i,dat);
                WHEN d(i).col_type=180 THEN DBMS_SQL.DEFINE_COLUMN(c,i,tim);
                WHEN d(i).col_type=23 THEN DBMS_SQL.DEFINE_COLUMN_RAW(c,i,bin,2000);
                WHEN d(i).col_type=100 THEN DBMS_SQL.DEFINE_COLUMN(c,i,flo);
                WHEN d(i).col_type=101 THEN DBMS_SQL.DEFINE_COLUMN(c,i,dou);
                WHEN d(i).col_type=252 THEN DBMS_SQL.DEFINE_COLUMN(c,i,boo);
                WHEN d(i).col_type=112 THEN DBMS_SQL.DEFINE_COLUMN(c,i,big);
            END CASE;
        END LOOP;
        ignored:=DBMS_SQL.EXECUTE(c);
        WHILE DBMS_SQL.FETCH_ROWS(c)>0 LOOP
            line:='R';
            FOR i IN 1..n LOOP
                CASE WHEN d(i).col_type=2 THEN DBMS_SQL.COLUMN_VALUE(c,i,num); line:=line||'|'||NVL(TO_CHAR(num,'TM9','NLS_NUMERIC_CHARACTERS=''.,'''),'N');
                    WHEN d(i).col_type IN (1,96) AND d(i).col_charsetform=2 THEN DBMS_SQL.COLUMN_VALUE(c,i,nch); line:=line||'|'||hex(nch);
                    WHEN d(i).col_type IN (1,96) THEN DBMS_SQL.COLUMN_VALUE(c,i,chr_); line:=line||'|'||hex(TO_NCHAR(chr_));
                    WHEN d(i).col_type=12 THEN DBMS_SQL.COLUMN_VALUE(c,i,dat); line:=line||'|'||NVL(TO_CHAR(dat,'YYYY-MM-DD"T"HH24:MI:SS'),'N');
                    WHEN d(i).col_type=180 THEN DBMS_SQL.COLUMN_VALUE(c,i,tim); line:=line||'|'||NVL(TO_CHAR(tim,'YYYY-MM-DD"T"HH24:MI:SS.FF7'),'N');
                    WHEN d(i).col_type=23 THEN DBMS_SQL.COLUMN_VALUE_RAW(c,i,bin); line:=line||'|'||NVL(RAWTOHEX(bin),'N');
                    WHEN d(i).col_type=100 THEN DBMS_SQL.COLUMN_VALUE(c,i,flo); line:=line||'|'||NVL(RAWTOHEX(UTL_RAW.CAST_FROM_BINARY_FLOAT(flo,1)),'N');
                    WHEN d(i).col_type=101 THEN DBMS_SQL.COLUMN_VALUE(c,i,dou); line:=line||'|'||NVL(RAWTOHEX(UTL_RAW.CAST_FROM_BINARY_DOUBLE(dou,1)),'N');
                    WHEN d(i).col_type=252 THEN DBMS_SQL.COLUMN_VALUE(c,i,boo); line:=line||'|'||CASE WHEN boo THEN 'true' WHEN NOT boo THEN 'false' ELSE 'N' END;
                    WHEN d(i).col_type=112 THEN DBMS_SQL.COLUMN_VALUE(c,i,big); line:=line||'|'||CASE WHEN DBMS_LOB.GETLENGTH(big)=0 THEN '' ELSE hex(TO_NCHAR(big)) END;
                END CASE;
            END LOOP;
            DBMS_OUTPUT.PUT_LINE(line);
        END LOOP;
        DBMS_SQL.CLOSE_CURSOR(c);
        EXCEPTION WHEN OTHERS THEN
            IF DBMS_SQL.IS_OPEN(c) THEN DBMS_SQL.CLOSE_CURSOR(c); END IF;
            RAISE;
        END;
        """;
    private async Task<string[]> Block(string block){
        var lines=await this.Run(block);
        if(lines.FirstOrDefault(static line=>line.StartsWith("E|",StringComparison.Ordinal))?.Split('|') is{} error){throw new OracleException(int.Parse(error[1],CultureInfo.InvariantCulture),FromHex(error[2]));}
        // 決めた形でない行は、試験の側の誤り。
        return lines.All(static line=>line.StartsWith("C|",StringComparison.Ordinal)||line.StartsWith("R|",StringComparison.Ordinal))?lines:throw new InvalidOperationException(string.Join("\n",lines)+"\n"+block);
    }
    private async Task<string[]> Run(string script){
        await this.process.StandardInput.WriteAsync(script+"\nPROMPT "+done+"\n");
        await this.process.StandardInput.FlushAsync();
        var lines=new List<string>();
        while(await this.process.StandardOutput.ReadLineAsync() is{} line){
            line=line.TrimEnd();
            if(line==done){return [..lines];}
            if(line.Length>0){lines.Add(line);}
        }
        throw new InvalidOperationException("sqlplus が終わりました。\n"+string.Join("\n",lines)+await this.errors);
    }
    public async ValueTask DisposeAsync(){
        try{
            if(this.created){
                await this.Run(Administrator+"\nSET SERVEROUTPUT ON SIZE UNLIMITED FORMAT WRAPPED");
                await this.Execute("DROP USER \""+owner+"\" CASCADE");
            }
        }finally{
            this.process.StandardInput.Close();
            await this.process.WaitForExitAsync();
            this.process.Dispose();
        }
    }
}
internal sealed class OracleException(int code,string message):Exception(message){
    /// <summary>ORA- の番号を、負の数で持つ。</summary>
    internal int Code=>code;
}
