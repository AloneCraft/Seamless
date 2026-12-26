using System.Data.SqlTypes;
namespace Seamless.Database.SqlServer.Functions;
/// <summary>
/// 日付と時刻の型ごとの精度へ丸める。関数は CLR の精度(100ナノ秒)で計算し、翻訳器が式の SQL の型に合わせてここを通す。
/// </summary>
public static class SqlTemporal{
    private static readonly DateTime smallDateTimeMinimum=new(1900,1,1);
    private static readonly DateTime smallDateTimeMaximum=new(2079,6,6,23,59,0);
    private static readonly DateTime dateTimeMinimum=new(1753,1,1);
    private static readonly DateTime dateTimeMaximum=new(9999,12,31,23,59,59,997);
    private static int validDefaultDateTime;
    internal static bool DefaultDateTimeValid=>Volatile.Read(ref validDefaultDateTime)!=0;

    internal static void PublishDefaultDateTime(DateTime time){
        if(time>=dateTimeMinimum&&time<=dateTimeMaximum){Volatile.Write(ref validDefaultDateTime,1);}
    }

    /// <summary>既定の文時刻が既に確定し、datetime の範囲内にある場合に限り真。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public static bool CanUseDefaultDateTimeForPredicatePushdown(string site){
        var useExpanded=DefaultDateTimeValid;
        if(global::Seamless.Execution.QueryProfiler.Current is {} profiler){
            var reason=useExpanded?"ValidatedDefaultDateTime":"DefaultDateTimeNotValidated";
            var actual=useExpanded?"BeforeJoin":"AfterView";
            profiler.RecordDecision(new("ExpandedViewPredicate",site,actual,reason,[
                new("BeforeJoin",useExpanded?"Selected":"Excluded",reason),
                new("AfterView",useExpanded?"Available":"Selected",reason)
            ]){SelectedRoute=actual});
        }
        return useExpanded;
    }
    /// <summary>datetime の精度(1/300秒)へ丸める。範囲外は 242。</summary>
    public static DateTime? ToDateTime(DateTime? value){
        if(value is not{} date){
            return null;
        }
        if(date<dateTimeMinimum){
            // 1753年の直前で、丸めると 1753-01-01 になる値だけは範囲の中。
            if(ToThirds(date.Ticks%TimeSpan.TicksPerDay)==300L*86400&&date.Date==dateTimeMinimum.AddDays(-1)){return dateTimeMinimum;}
            throw OutOfRange();
        }
        if(date>dateTimeMaximum){
            // 範囲の最後の値より後ろへ丸められるときは、最後の値にする。
            return dateTimeMaximum;
        }
        try{
            return new SqlDateTime(date).Value;
        }catch(SqlTypeException){
            throw OutOfRange();
        }
    }
    /// <summary>smalldatetime の精度(分。29.998秒以下は切り捨て、それより上は切り上げ)へ丸める。範囲外は 242。</summary>
    public static DateTime? ToSmallDateTime(DateTime? value){
        if(value is not{} date){
            return null;
        }
        var minute=date.Ticks/TimeSpan.TicksPerMinute;
        var remainder=date.Ticks%TimeSpan.TicksPerMinute;
        if(remainder>=299_990_000){
            minute++;
        }
        if(minute<smallDateTimeMinimum.Ticks/TimeSpan.TicksPerMinute||minute>smallDateTimeMaximum.Ticks/TimeSpan.TicksPerMinute){
            throw OutOfRange();
        }
        return new DateTime(minute*TimeSpan.TicksPerMinute);
    }
    /// <summary>datetime2(scale)・time(scale) の精度へ四捨五入する。</summary>
    public static DateTime? ToDateTime2(DateTime? value,byte scale){
        if(value is not{} date){
            return null;
        }
        var quantum=Quantum(scale);
        var ticks=(date.Ticks+quantum/2)/quantum*quantum;
        if(ticks>DateTime.MaxValue.Ticks){
            // 9999年の最後で繰り上げると範囲の外になるときは、切り捨てる。
            ticks=date.Ticks/quantum*quantum;
        }
        return new DateTime(ticks);
    }
    /// <summary>
    /// 元の型の実際の値から datetime2(scale) へ変える。datetime は 1/300 秒刻みで、C# ではミリ秒へ丸めた値(.123)を持つが、
    /// 桁の多い datetime2 では本物と同じ .1233333 にする。
    /// </summary>
    public static DateTime? ToDateTime2(DateTime? value,byte scale,SqlTemporalType source){
        if(value is not{} date||source!=SqlTemporalType.DateTime){
            return ToDateTime2(value,scale);
        }
        var thirds=ToThirds(date.Ticks%TimeSpan.TicksPerDay);
        return ToDateTime2(date.Date.AddTicks((thirds*TimeSpan.TicksPerSecond+150)/300),scale);
    }
    // 1日の中の時刻を、datetime の刻み(1/300 秒)で数える。
    private static long ToThirds(long ticks)=>(ticks*300+TimeSpan.TicksPerSecond/2)/TimeSpan.TicksPerSecond;
    /// <summary>date へ(時刻を捨てる)。</summary>
    public static DateTime? ToDate(DateTime? value){
        if(value is not{} date){
            return null;
        }
        return date.Date;
    }
    /// <summary>datetimeoffset(scale) の精度へ四捨五入する。</summary>
    public static DateTimeOffset? ToDateTimeOffset(DateTimeOffset? value,byte scale){
        if(value is not{} offset){
            return null;
        }
        var quantum=Quantum(scale);
        return new DateTimeOffset((offset.Ticks+quantum/2)/quantum*quantum,offset.Offset);
    }
    /// <summary>time(scale) の精度へ四捨五入する。1日の終わりを越えるときは切り捨てる。</summary>
    public static TimeOnly? ToTime(TimeOnly? value,byte scale){
        if(value is not{} time){
            return null;
        }
        return new TimeOnly(RoundInDay(time.Ticks,Quantum(scale),TimeSpan.TicksPerDay));
    }
    /// <summary>1日の中の時刻 value を、刻み quantum へ四捨五入する。1日の長さ day に届くときは切り捨てる。</summary>
    internal static long RoundInDay(long value,long quantum,long day){
        var rounded=(value+quantum/2)/quantum*quantum;
        if(rounded>=day){
            rounded=value/quantum*quantum;
        }
        return rounded;
    }
    /// <summary>date の列(DateOnly)を、関数が受け取る DateTime へ。</summary>
    public static DateTime? FromDateOnly(DateOnly? value){
        if(value is not{} date){
            return null;
        }
        return date.ToDateTime(TimeOnly.MinValue);
    }
    /// <summary>関数が返した DateTime を、date の列(DateOnly)へ。時刻は捨てる。</summary>
    public static DateOnly? ToDateOnly(DateTime? value){
        if(value is not{} date){
            return null;
        }
        return DateOnly.FromDateTime(date);
    }
    internal static long Quantum(byte scale){
        if(scale>7){
            throw new SqlFunctionException("Specified scale is invalid.",1002);
        }
        long quantum=1;
        for(var index=scale;index<7;index++){
            quantum*=10;
        }
        return quantum;
    }
    private static SqlFunctionException OutOfRange()=>new("The conversion of a varchar data type to a datetime data type resulted in an out-of-range value.",242);
}
