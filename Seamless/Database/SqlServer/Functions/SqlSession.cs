namespace Seamless.Database.SqlServer.Functions;
/// <summary>
/// 結果がセッションの設定や接続者で変わる関数(DATEPART の週・DATENAME・GETDATE・USER_NAME など)に渡す状態。
/// 既定値は SQL Server を us_english・DATEFIRST 7・DATEFORMAT mdy で使ったときと同じ。
/// </summary>
public sealed class SqlSession{
    private static readonly AsyncLocal<DateTime?> statementTime=new();
    private readonly DateTime time=DateTime.Now,utcTime=DateTime.UtcNow;
    // 1つの文より長く使う設定。時刻を持たず、読むたびに今の文の時刻を返す。
    private readonly bool followsStatement;
    /// <summary>週の始まりの曜日(1=月曜 … 7=日曜)。SET DATEFIRST。</summary>
    public byte DateFirst{get;init;}=7;
    /// <summary>SET LANGUAGE の名前。月名・曜日名に使う。</summary>
    public string Language{get;init;}="us_english";
    /// <summary>SET DATEFORMAT。文字列から日付への変換で、区切りのある数字の並びの読み方に使う。</summary>
    public string DateFormat{get;init;}="mdy";
    /// <summary>文の開始時刻(ローカル)。同じ文の中の GETDATE は同じ値を返す。</summary>
    public DateTime StatementTime{get=>this.Times.Local;init=>this.time=value;}
    /// <summary>文の開始時刻(UTC)。</summary>
    public DateTime StatementUtcTime{get=>this.Times.Utc;init=>this.utcTime=value;}
    /// <summary>同じ瞬間の、ローカルと UTC の時刻。</summary>
    internal (DateTime Local,DateTime Utc) Times{
        get{
            if(!this.followsStatement){return (this.time,this.utcTime);}
            var now=CurrentTime;
            return (now,ToUtc(now));
        }
    }
    /// <summary>データベースの利用者名。USER_NAME()。</summary>
    public string UserName{get;init;}="dbo";
    /// <summary>接続したときのログイン名。ORIGINAL_LOGIN()。</summary>
    public string OriginalLogin{get;init;}="sa";
    /// <summary>利用者が属するデータベースのロールと Windows グループ。IS_MEMBER・IS_ROLEMEMBER。</summary>
    public IReadOnlySet<string> Roles{get;init;}=new HashSet<string>(StringComparer.OrdinalIgnoreCase){"public","db_owner"};
    /// <summary>sp_set_session_context で置いた値。SESSION_CONTEXT。</summary>
    public IReadOnlyDictionary<string,object?> SessionContext{get;init;}=new Dictionary<string,object?>(StringComparer.Ordinal);
    /// <summary>既定の設定。時刻は、読むたびに今の文の時刻になる。</summary>
    public static SqlSession Default{get;}=CreateDefault();

    private SqlSession(bool followsStatement)=>this.followsStatement=followsStatement;
    public SqlSession(){}

    private static SqlSession CreateDefault(){
        var session=new SqlSession(followsStatement:true);
        SqlTemporal.PublishDefaultDateTime(session.StatementTime);
        return session;
    }

    /// <summary>SQL 文に固定した時刻を取得する。C# から直接呼ぶ場合は呼び出し時刻を取得する。</summary>
    public static SqlSession ForCurrentStatement()=>ForTimestamp(CurrentTime);
    private static DateTime CurrentTime=>statementTime.Value??DateTime.Now;
    private static DateTime ToUtc(DateTime time)=>DateTime.SpecifyKind(time.ToUniversalTime(),DateTimeKind.Unspecified);

    internal static SqlSession ForTimestamp(DateTime time)=>
        new(){StatementTime=time,StatementUtcTime=ToUtc(time)};

    internal static IDisposable EnterStatement(DateTime time){
        var previous=statementTime.Value;
        statementTime.Value=time;
        return new StatementClock(previous);
    }

    private sealed class StatementClock(DateTime? previous):IDisposable{
        public void Dispose()=>statementTime.Value=previous;
    }
}
