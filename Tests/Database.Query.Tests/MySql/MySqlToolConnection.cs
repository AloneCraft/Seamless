using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Database.Verification.Tests.MySql;

/// <summary>
/// 接続の部品の代わりに、1つの mysql を開いたまま使う接続。行の読み取りを、部品を足さずに実物で確かめる。
/// 値の型は、MySqlConnector 2.6.2 の初期の設定に合わせる(tinyint(1) は bool、char(36) は Guid)。
/// </summary>
[global::Seamless.FLinq.LinqIntercept(false)]
internal sealed partial class MySqlToolConnection(Func<Process> start,string initial):DbConnection{
    private const string mark="seamless_end_of_answer";
    private Process? process;
    public override ConnectionState State=>this.process is null?ConnectionState.Closed:ConnectionState.Open;
    public override void Open(){
        this.process=start();
        this.Ask(initial);
    }
    /// <summary>1つの文を実行し、出力の行を全部返す。</summary>
    internal List<string> Ask(string sql){
        // 知らない文を最後に流し、答えとエラーの、それぞれの終わりの印にする。
        this.process!.StandardInput.Write("DELIMITER //seamless//\n"+sql+"\n//seamless//\nSELECT '"+mark+"' AS `end`\n//seamless//\n"+mark+"\n//seamless//\n");
        this.process.StandardInput.Flush();
        var lines=new List<string>();
        while(this.process.StandardOutput.ReadLine() is{} line&&line!="| "+mark+" |"){lines.Add(line);}
        // 印の下の線を読み、印の列の説明と見出しを除く。
        this.process.StandardOutput.ReadLine();
        if(lines.FindLastIndex(static line=>line.EndsWith("`end`",StringComparison.Ordinal)) is>=0 and var end){lines.RemoveRange(end,lines.Count-end);}
        string? error=null;
        while(this.process.StandardError.ReadLine() is{} line&&!line.Contains(mark,StringComparison.Ordinal)){error??=line.StartsWith("ERROR",StringComparison.Ordinal)?line:null;}
        if(this.process.HasExited){throw new ToolException("mysql が終わりました。");}
        return error is null?lines:throw new ToolException(error);
    }
    protected override void Dispose(bool disposing){
        if(this.process is{} running){
            this.process=null;
            running.Kill();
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
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)=>throw new NotSupportedException();
    [GeneratedRegex(@"^Type: +(\w+)\nCollation: +\w+ \((\d+)\)\nLength: +(\d+)\n(?:.*\n)*?Flags: +(.*)$",RegexOptions.Multiline)]private static partial Regex FieldType();

    private sealed class ToolException(string message):DbException(message);
    private sealed record Field(string Type,bool IsBinary,long Length,bool IsUnsigned);

    private sealed class ToolCommand(MySqlToolConnection connection):DbCommand{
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
            connection.Ask(this.CommandText);
            return -1;
        }
        public override object? ExecuteScalar(){
            using var reader=this.ExecuteReader();
            return reader.Read()?reader.GetValue(0):null;
        }
        // 列の型を先に聞き、値は番号で受け取る。
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior){
            var described=string.Join("\n",connection.Ask("SELECT * FROM ("+this.CommandText+") AS q LIMIT 0"));
            Field[] fields=[..FieldType().Matches(described).Select(static match=>new Field(match.Groups[1].Value,match.Groups[2].Value=="63",long.Parse(match.Groups[3].Value,CultureInfo.InvariantCulture),match.Groups[4].Value.Contains("UNSIGNED",StringComparison.Ordinal)))];
            var values=string.Join(",",fields.Select(static (field,index)=>"IF(c"+index+" IS NULL,'-',HEX("+(IsBytes(field)?"c"+index:"CONVERT(CAST(c"+index+" AS CHAR) USING utf8mb4)")+"))"));
            var lines=connection.Ask("SELECT CONCAT_WS(',',"+values+") FROM ("+this.CommandText+") AS q("+string.Join(",",fields.Select(static (_,index)=>"c"+index))+")");
            // 列の説明、見出しと、上と下の線を除く。
            var first=lines.FindIndex(static line=>line.StartsWith("+-",StringComparison.Ordinal));
            return new ToolReader(fields,first<0?[]:[..lines.Skip(first+3).Where(static line=>line.StartsWith('|')).Select(static line=>line.Trim('|',' '))]);
        }
    }
    private static bool IsBytes(Field field)=>field.IsBinary&&field.Type is("BLOB" or "STRING" or "VAR_STRING");

    private sealed class ToolReader(Field[] fields,string[] rows):DbDataReader{
        private int row=-1;
        private string[] values=[];
        private bool closed;
        public override int FieldCount=>fields.Length;
        public override bool Read(){
            if(++this.row>=rows.Length){return false;}
            this.values=rows[this.row].Split(',');
            return true;
        }
        public override bool IsDBNull(int ordinal)=>this.values[ordinal]=="-";
        public override object GetValue(int ordinal){
            if(this.IsDBNull(ordinal)){return DBNull.Value;}
            var field=fields[ordinal];
            var bytes=Convert.FromHexString(this.values[ordinal]);
            if(IsBytes(field)){return bytes;}
            var text=Encoding.UTF8.GetString(bytes);
            var culture=CultureInfo.InvariantCulture;
            return field.Type switch{
                "TINY" when field.Length==1=>text!="0",
                "TINY"=>field.IsUnsigned?byte.Parse(text,culture):sbyte.Parse(text,culture),
                "SHORT"=>field.IsUnsigned?ushort.Parse(text,culture):short.Parse(text,culture),
                "YEAR"=>int.Parse(text,culture),
                "LONG" or "INT24"=>field.IsUnsigned?uint.Parse(text,culture):int.Parse(text,culture),
                "LONGLONG"=>field.IsUnsigned?ulong.Parse(text,culture):long.Parse(text,culture),
                "FLOAT"=>float.Parse(text,culture),"DOUBLE"=>double.Parse(text,culture),"NEWDECIMAL"=>decimal.Parse(text,culture),
                "DATE" or "DATETIME" or "TIMESTAMP"=>DateTime.Parse(text,culture),"TIME"=>TimeSpan.Parse(text,culture),
                "STRING" when field.Length==36*4=>Guid.Parse(text),
                "STRING" or "VAR_STRING" or "BLOB"=>text,
                var other=>throw new NotSupportedException("値の読み方を決めていない型: "+other)
            };
        }
        protected override void Dispose(bool disposing){
            this.closed=true;
            base.Dispose(disposing);
        }
        public override bool GetBoolean(int ordinal)=>(bool)this.GetValue(ordinal);
        public override short GetInt16(int ordinal)=>(short)this.GetValue(ordinal);
        public override int GetInt32(int ordinal)=>(int)this.GetValue(ordinal);
        public override long GetInt64(int ordinal)=>(long)this.GetValue(ordinal);
        public override float GetFloat(int ordinal)=>(float)this.GetValue(ordinal);
        public override double GetDouble(int ordinal)=>(double)this.GetValue(ordinal);
        public override decimal GetDecimal(int ordinal)=>(decimal)this.GetValue(ordinal);
        public override Guid GetGuid(int ordinal)=>(Guid)this.GetValue(ordinal);
        public override DateTime GetDateTime(int ordinal)=>(DateTime)this.GetValue(ordinal);
        public override string GetString(int ordinal)=>(string)this.GetValue(ordinal);
        public override object this[int ordinal]=>this.GetValue(ordinal);
        public override object this[string name]=>throw new NotSupportedException();
        public override int Depth=>0;
        public override bool HasRows=>rows.Length>0;
        public override bool IsClosed=>this.closed;
        public override int RecordsAffected=>-1;
        public override bool NextResult()=>false;
        public override byte GetByte(int ordinal)=>throw new NotSupportedException();
        public override char GetChar(int ordinal)=>throw new NotSupportedException();
        public override long GetBytes(int ordinal,long dataOffset,byte[]? buffer,int bufferOffset,int length)=>throw new NotSupportedException();
        public override long GetChars(int ordinal,long dataOffset,char[]? buffer,int bufferOffset,int length)=>throw new NotSupportedException();
        public override string GetDataTypeName(int ordinal)=>fields[ordinal].Type;
        public override Type GetFieldType(int ordinal)=>throw new NotSupportedException();
        public override string GetName(int ordinal)=>throw new NotSupportedException();
        public override int GetOrdinal(string name)=>throw new NotSupportedException();
        public override int GetValues(object[] items)=>throw new NotSupportedException();
        public override IEnumerator GetEnumerator()=>throw new NotSupportedException();
    }
}
