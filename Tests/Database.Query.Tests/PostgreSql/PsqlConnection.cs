using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Database.Verification.Tests;

/// <summary>接続の部品の代わりに、1つの psql を開いたまま使う接続。行の読み取りを、部品を足さずに実物で確かめる。値の型は Npgsql 10 に合わせる。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
internal sealed class PsqlConnection(Func<Process> start):DbConnection{
    private const string mark="----seamless-end----";
    private Process? process;
    /// <summary>行を読み終えていない答え。</summary>
    internal bool Reading{get;set;}
    public override ConnectionState State=>this.process is null?ConnectionState.Closed:ConnectionState.Open;
    public override void Open(){
        this.process=start();
        _=this.process.StandardError.ReadToEndAsync();
        this.Send("\\set ON_ERROR_STOP off\n\\pset format unaligned\n\\pset tuples_only on\n\\pset fieldsep '\\t'");
    }
    internal void Send(string text){
        if(this.Reading){throw new InvalidOperationException("前の答えを読み終えていません。");}
        this.process!.StandardInput.Write(text+"\n");
    }
    /// <summary>文を送り、終わりの印を頼む。</summary>
    internal void Ask(string text){
        this.Send(text+"\n\\echo "+mark+" :ERROR :ROW_COUNT :SQLSTATE :LAST_ERROR_MESSAGE");
        this.process!.StandardInput.Flush();
        this.Reading=true;
    }
    /// <summary>次の行。終わりなら null で、count に行の数を入れる。</summary>
    internal string? Next(out int count){
        count=0;
        var line=this.process!.StandardOutput.ReadLine()??throw new PsqlException("psql が終わりました。");
        if(!line.StartsWith(mark,StringComparison.Ordinal)){return line;}
        this.Reading=false;
        var parts=line.Split(' ',5);
        if(parts[1]!="false"){throw new PsqlException(parts[3]+" "+parts[4]);}
        count=int.Parse(parts[2],CultureInfo.InvariantCulture);
        return null;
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
    protected override DbCommand CreateDbCommand()=>new PsqlCommand(this);
    [AllowNull]public override string ConnectionString{get;set;}="";
    public override string Database=>"";
    public override string DataSource=>"";
    public override string ServerVersion=>"";
    public override void Close()=>this.Dispose();
    public override void ChangeDatabase(string databaseName)=>throw new NotSupportedException();
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)=>throw new NotSupportedException();

    private sealed class PsqlException(string message):DbException(message);

    private sealed class PsqlCommand(PsqlConnection connection):DbCommand{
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
            connection.Ask(this.CommandText+";");
            int count;
            while(connection.Next(out count) is not null){}
            return count;
        }
        public override object? ExecuteScalar(){
            using var reader=this.ExecuteReader();
            return reader.Read()?reader.GetValue(0):null;
        }
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior){
            connection.Ask(this.CommandText+"\n\\gdesc");
            var types=new List<string>();
            while(connection.Next(out _) is{} line){types.Add(line[(line.LastIndexOf('\t')+1)..]);}
            connection.Ask("COPY ("+this.CommandText+") TO STDOUT;");
            return new PsqlReader(connection,[..types]);
        }
    }

    private sealed class PsqlReader(PsqlConnection connection,string[] types):DbDataReader{
        private string[] values=[];
        public override int FieldCount=>types.Length;
        public override bool Read(){
            if(!connection.Reading||connection.Next(out _) is not{} line){return false;}
            this.values=line.Split('\t');
            return true;
        }
        public override bool IsDBNull(int ordinal)=>this.values[ordinal]=="\\N";
        public override object GetValue(int ordinal){
            if(this.IsDBNull(ordinal)){return DBNull.Value;}
            var text=Regex.Replace(this.values[ordinal],@"\\(.)",static match=>match.Groups[1].Value switch{"b"=>"\b","f"=>"\f","n"=>"\n","r"=>"\r","t"=>"\t","v"=>"\v",var other=>other});
            var culture=CultureInfo.InvariantCulture;
            return Regex.Replace(types[ordinal],@"\(.*?\)","") switch{
                "boolean"=>text=="t",
                "smallint"=>short.Parse(text,culture),"integer"=>int.Parse(text,culture),"bigint"=>long.Parse(text,culture),
                "real"=>float.Parse(text,culture),"double precision"=>double.Parse(text,culture),"numeric"=>decimal.Parse(text,culture),
                "uuid"=>Guid.Parse(text),"bytea"=>Convert.FromHexString(text[2..]),
                "date"=>DateOnly.Parse(text,culture),"time without time zone"=>TimeOnly.Parse(text,culture),
                "timestamp without time zone"=>DateTime.Parse(text,culture),
                "timestamp with time zone"=>DateTimeOffset.Parse(text,culture).UtcDateTime,
                "text" or "character varying" or "character"=>text,
                var other=>throw new NotSupportedException("値の読み方を決めていない型: "+other)
            };
        }
        protected override void Dispose(bool disposing){
            // 途中でやめた答えの残りを読み捨てる。
            while(connection.Reading&&this.Read()){}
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
        public override bool HasRows=>throw new NotSupportedException();
        public override bool IsClosed=>!connection.Reading;
        public override int RecordsAffected=>-1;
        public override bool NextResult()=>false;
        public override byte GetByte(int ordinal)=>throw new NotSupportedException();
        public override char GetChar(int ordinal)=>throw new NotSupportedException();
        public override long GetBytes(int ordinal,long dataOffset,byte[]? buffer,int bufferOffset,int length)=>throw new NotSupportedException();
        public override long GetChars(int ordinal,long dataOffset,char[]? buffer,int bufferOffset,int length)=>throw new NotSupportedException();
        public override string GetDataTypeName(int ordinal)=>types[ordinal];
        public override Type GetFieldType(int ordinal)=>throw new NotSupportedException();
        public override string GetName(int ordinal)=>throw new NotSupportedException();
        public override int GetOrdinal(string name)=>throw new NotSupportedException();
        public override int GetValues(object[] items)=>throw new NotSupportedException();
        public override IEnumerator GetEnumerator()=>throw new NotSupportedException();
    }
}
