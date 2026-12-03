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
            throw OutOfRange();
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
        var rounded=new DateTime(minute*TimeSpan.TicksPerMinute);
        if(rounded<smallDateTimeMinimum||rounded>smallDateTimeMaximum){
            throw OutOfRange();
        }
        return rounded;
    }
    /// <summary>datetime2(scale)・time(scale) の精度へ四捨五入する。</summary>
    public static DateTime? ToDateTime2(DateTime? value,byte scale){
        if(value is not{} date){
            return null;
        }
        var quantum=Quantum(scale);
        var ticks=(date.Ticks+quantum/2)/quantum*quantum;
        if(ticks>DateTime.MaxValue.Ticks){
            throw OutOfRange();
        }
        return new DateTime(ticks);
    }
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
