using System.ComponentModel;
using Seamless.Database.Query;
using Seamless.Database.SqlServer.Functions;

namespace Seamless.Database.PostgreSql;

/// <summary>PostgreSQL の PL/pgSQL から取り込んだ C# が呼ぶ、文の動きの部品。C# の文だけでは同じ動きにならない所を受け持つ。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class PlpgsqlFunctions{
    internal const int NoData=50002,TooMany=50003,NoBranch=50004,NoReturn=50005,NullBound=50006,BadStep=50007,Unassigned=50008,Undecided=50009,NullVariable=50010;

    // ---- 行から変数へ ----
    /// <summary>INTO に使う行。並べ替えの無い問い合わせで、値の違う行が2行以上あるときは、どの行を使うか決まらないので止める。</summary>
    public static T[] First<T>(T[] rows){
        ArgumentNullException.ThrowIfNull(rows);
        T[] first=[];
        foreach(var row in rows){
            if(first.Length==0){first=[row];}
            else if(!EqualityComparer<T>.Default.Equals(first[0],row)){throw new SqlFunctionException("INTO の問い合わせが、値の違う行を2行以上返しました。ORDER BY が無いため、どの行を使うか決まりません。",Undecided);}
        }
        return first;
    }
    /// <summary>INTO STRICT に使う行。2行まで読んだ物を受け取り、ちょうど1行でなければ止める。</summary>
    public static T[] Single<T>(T[] rows){
        ArgumentNullException.ThrowIfNull(rows);
        return rows.Length switch{
            0=>throw new SqlFunctionException("query returned no rows",NoData),
            1=>rows,
            _=>throw new SqlFunctionException("query returned more than one row",TooMany)
        };
    }
    /// <summary>行を1つずつ変数へ入れ、行の数を返す。</summary>
    public static int Assign<T>(T[] rows,Action<T> assign){
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(assign);
        foreach(var row in rows){assign(row);}
        return rows.Length;
    }
    /// <summary>値を使わずに読んだ行の数。</summary>
    public static int Count<T>(T[] rows){
        ArgumentNullException.ThrowIfNull(rows);
        return rows.Length;
    }
    /// <summary>返す行を足し、足した数を返す。</summary>
    public static int Append<T>(ICollection<T> result,T[] rows){
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(rows);
        foreach(var row in rows){result.Add(row);}
        return rows.Length;
    }

    // ---- 値 ----
    /// <summary>まだ行を入れていない record の列は読めない。</summary>
    public static T Read<T>(bool isAssigned,string name,T value)=>isAssigned?value:throw new SqlFunctionException($"record \"{name}\" is not assigned yet",Unassigned);
    /// <summary>NOT NULL と宣言した変数へ入れる値。</summary>
    public static T NotNull<T>(string name,T value)=>value is not null?value:throw new SqlFunctionException($"null value cannot be assigned to variable \"{name}\" declared NOT NULL",NullVariable);
    /// <summary>整数の繰り返しの値。境界は、始めに1回だけ決まる。</summary>
    public static IEnumerable<int> Range(int? from,int? to,int? step,bool isReverse){
        var first=from??throw new SqlFunctionException("lower bound of FOR loop cannot be null",NullBound);
        var last=to??throw new SqlFunctionException("upper bound of FOR loop cannot be null",NullBound);
        var by=step??throw new SqlFunctionException("BY value of FOR loop cannot be null",NullBound);
        if(by<=0){throw new SqlFunctionException("BY value of FOR loop must be greater than zero",BadStep);}
        return Values();

        IEnumerable<int> Values(){
            for(long value=first;isReverse?value>=last:value<=last;value+=isReverse?-(long)by:by){yield return (int)value;}
        }
    }

    /// <summary>取引の始まりの日時。PostgreSQL と同じく、マイクロ秒までにする。</summary>
    public static DateTimeOffset Now(){
        var now=DateTimeOffset.UtcNow;
        return now.AddTicks(-(now.Ticks%TimeSpan.TicksPerMicrosecond));
    }

    // ---- エラー ----
    /// <summary>RAISE EXCEPTION のエラー。</summary>
    public static Exception Raise(string? message)=>new SqlFunctionException(message??"",50000);
    /// <summary>ELSE の無い CASE の文で、どの WHEN にも当たらなかった。</summary>
    public static Exception CaseNotFound()=>new SqlFunctionException("case not found",NoBranch);
    /// <summary>RETURN を通らずに、関数の終わりまで来た。</summary>
    public static Exception MissingReturn()=>new SqlFunctionException("control reached end of function without RETURN",NoReturn);
    /// <summary>EXCEPTION の区間で受けるエラーか。番号が無ければ、どのエラーでも受ける。中止と権限の拒否は受けない。</summary>
    public static bool Catches(Exception error,params int[] numbers){
        ArgumentNullException.ThrowIfNull(numbers);
        int? number=error switch{
            SqlQueryException{Number:229 or 3609 or 3961 or 40515}=>null,
            SqlQueryException query=>query.Number,
            SqlFunctionException function=>function.Number,
            DivideByZeroException=>8134,
            OverflowException=>8115,
            TableCheckException=>547,
            _=>null
        };
        return number is{} known&&(numbers.Length==0||numbers.Contains(known));
    }
}
