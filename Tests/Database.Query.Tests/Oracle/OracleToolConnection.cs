using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Seamless.Database.Oracle;

namespace Database.Verification.Tests;

/// <summary>
/// 接続の部品の代わりに、1つの sqlplus を開いたまま使う接続。書き出しを、部品を足さずに実物で確かめる。
/// 1つの値だけを読め、値はいつも文字で返す。
/// </summary>
[global::Seamless.FLinq.LinqIntercept(false)]
internal sealed class OracleToolConnection(string connect):DbConnection{
    private const string mark="====seamless====";
    private Process? process;
    public override ConnectionState State=>this.process is null?ConnectionState.Closed:ConnectionState.Open;
    /// <summary>sqlplus を起こす。文と答えの文字は UTF-8 で渡す。</summary>
    internal static Process Start(){
        var start=new ProcessStartInfo("sqlplus"){RedirectStandardInput=true,RedirectStandardOutput=true,UseShellExecute=false,StandardInputEncoding=new UTF8Encoding(false),StandardOutputEncoding=Encoding.UTF8};
        foreach(var argument in new[]{"-S","-L","/nolog"}){start.ArgumentList.Add(argument);}
        start.Environment["NLS_LANG"]="AMERICAN_AMERICA.AL32UTF8";
        return Process.Start(start)!;
    }
    public override void Open(){
        this.process=Start();
        this.Ask("SET DEFINE OFF\nSET SQLBLANKLINES ON\nSET SQLTERMINATOR OFF\nSET BLOCKTERMINATOR OFF\nSET FEEDBACK OFF\nSET PAGESIZE 0\nSET LINESIZE 32767\nSET TRIMOUT ON\n"+connect+"\nSET SERVEROUTPUT ON SIZE UNLIMITED FORMAT WRAPPED");
    }
    private List<string> Ask(string script){
        this.process!.StandardInput.Write(script+"\nPROMPT "+mark+"\n");
        this.process.StandardInput.Flush();
        var lines=new List<string>();
        while(this.process.StandardOutput.ReadLine() is{} line){
            if(line.TrimEnd()==mark){
                return lines.FirstOrDefault(static item=>item.StartsWith("ORA-",StringComparison.Ordinal)||item.StartsWith("SP2-",StringComparison.Ordinal)) is not null?throw new ToolException(string.Join("\n",lines.SkipWhile(static item=>!item.StartsWith("ORA-",StringComparison.Ordinal)&&!item.StartsWith("SP2-",StringComparison.Ordinal)))):lines;
            }
            if(line.Length>0){lines.Add(line.TrimEnd());}
        }
        this.process=null;
        throw new ToolException("sqlplus が終わりました。 "+string.Join("\n",lines));
    }
    internal void Run(string sql)=>this.Ask(OracleExporter.ToolText(sql)+"\n/");
    /// <summary>1つの列を返す問い合わせの、全部の行。NULL は null で返す。</summary>
    internal string?[] Lines(string select)=>[..this.Ask(OracleExporter.ToolText("DECLARE\nrows_ SYS_REFCURSOR;\ntext_ NVARCHAR2(2000);\nBEGIN\nOPEN rows_ FOR '"+select.Replace("'","''",StringComparison.Ordinal)
            +"';\nLOOP FETCH rows_ INTO text_; EXIT WHEN rows_%NOTFOUND; DBMS_OUTPUT.PUT_LINE('V|'||RAWTOHEX(UTL_I18N.STRING_TO_RAW(text_,'AL16UTF16'))); END LOOP;\nCLOSE rows_;\nEND;")+"\n/")
        .Select(static line=>line.Length==2?null:Encoding.BigEndianUnicode.GetString(Convert.FromHexString(line[2..])))];
    protected override void Dispose(bool disposing){
        if(this.process is{} running){
            this.process=null;
            running.StandardInput.Close();
            running.WaitForExit();
            running.Dispose();
        }
        base.Dispose(disposing);
    }
    protected override DbCommand CreateDbCommand()=>new ToolCommand(this);
    [AllowNull]public override string ConnectionString{get;set;}="";
    public override string Database=>"";
    public override string DataSource=>"";
    public override string ServerVersion=>"";
    public override void Close()=>this.Dispose();
    public override void ChangeDatabase(string databaseName)=>throw new NotSupportedException();
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)=>new ToolTransaction(this);

    private sealed class ToolException(string message):DbException(message);
    private sealed class ToolTransaction(OracleToolConnection connection):DbTransaction{
        private bool ended;
        public override IsolationLevel IsolationLevel=>IsolationLevel.ReadCommitted;
        protected override DbConnection DbConnection=>connection;
        public override void Commit(){
            connection.Run("COMMIT");
            this.ended=true;
        }
        public override void Rollback(){
            connection.Run("ROLLBACK");
            this.ended=true;
        }
        protected override void Dispose(bool disposing){
            if(!this.ended&&connection.State==ConnectionState.Open){this.Rollback();}
            base.Dispose(disposing);
        }
    }
    private sealed class ToolCommand(OracleToolConnection connection):DbCommand{
        [AllowNull]public override string CommandText{get;set;}="";
        public override int CommandTimeout{get;set;}
        public override CommandType CommandType{get;set;}
        public override bool DesignTimeVisible{get;set;}
        public override UpdateRowSource UpdatedRowSource{get;set;}
        protected override DbConnection? DbConnection{get;set;}
        protected override DbParameterCollection DbParameterCollection=>throw new NotSupportedException();
        protected override DbTransaction? DbTransaction{get;set;}
        public override void Cancel(){}
        public override void Prepare(){}
        protected override DbParameter CreateDbParameter()=>throw new NotSupportedException();
        public override int ExecuteNonQuery(){
            connection.Run(this.CommandText);
            return -1;
        }
        public override object? ExecuteScalar()=>connection.Lines(this.CommandText).FirstOrDefault()??(object)DBNull.Value;
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)=>throw new NotSupportedException();
    }
}
