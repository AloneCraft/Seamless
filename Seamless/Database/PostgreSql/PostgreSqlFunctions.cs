using System.ComponentModel;
using System.Globalization;
using System.Numerics;
using System.Text;
using Seamless.Database.SqlServer.Functions;

namespace Seamless.Database.PostgreSql;

/// <summary>
/// PostgreSQL から取り込んだ式が呼ぶ関数。C# や SQL Server の計算では答えが変わる所だけを、ここで PostgreSQL と同じ答えにする。
/// 引数のどれかが NULL なら、特に書いていない限り NULL を返す。C# の値に入りきらない答えは、丸めずに例外にする。
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class PostgreSqlFunctions{
    private static SqlFunctionException OutOfRange()=>new("The result is out of range.",8115);
    private static SqlFunctionException DivideByZero()=>new("Divide by zero error encountered.",8134);

    // ---- 桁の決まった数 ----
    // decimal は、桁が入りきらないと黙って末尾を丸める。小数の桁が減ったら、丸めたと分かる。
    private static decimal Exact(decimal value,int scale)=>value.Scale<scale&&value!=0m?throw OutOfRange():value;
    private static decimal Checked(Func<decimal> calculate){
        try{return calculate();}catch(OverflowException){throw OutOfRange();}
    }
    /// <summary>足し算。桁が入りきらなければ例外。</summary>
    public static decimal? Add(decimal? left,decimal? right)=>
        left is{} a&&right is{} b?Exact(Checked(()=>a+b),Math.Max(a.Scale,b.Scale)):null;
    /// <summary>引き算。桁が入りきらなければ例外。</summary>
    public static decimal? Subtract(decimal? left,decimal? right)=>
        left is{} a&&right is{} b?Exact(Checked(()=>a-b),Math.Max(a.Scale,b.Scale)):null;
    /// <summary>掛け算。桁が入りきらなければ例外。</summary>
    public static decimal? Multiply(decimal? left,decimal? right)=>
        left is{} a&&right is{} b?Exact(Checked(()=>a*b),a.Scale+b.Scale):null;
    /// <summary>符号を変える。</summary>
    public static decimal? Negate(decimal? value)=>value is{} number?0m-number:null;
    /// <summary>割り算。答えの小数の桁は、PostgreSQL と同じく、値の大きさと元の小数の桁から決めて四捨五入する。</summary>
    /// <param name="leftScale">割られる数の、型で決まる小数の桁。</param>
    /// <param name="rightScale">割る数の、型で決まる小数の桁。</param>
    public static decimal? Divide(decimal? left,decimal? right,int leftScale,int rightScale){
        if(left is not{} a||right is not{} b){return null;}
        if(b==0m){throw DivideByZero();}
        var (leftWeight,leftDigit)=Head(a);
        var (rightWeight,rightDigit)=Head(b);
        var weight=leftWeight-rightWeight;
        if(leftDigit<=rightDigit){weight--;}
        var scale=Math.Max(Math.Max(16-weight*4,0),Math.Max(leftScale,rightScale));
        var numerator=Unscaled(a)*BigInteger.Pow(10,scale+b.Scale);
        var denominator=Unscaled(b)*BigInteger.Pow(10,a.Scale);
        return Scaled(RoundedQuotient(numerator,denominator),scale);
    }
    // 4桁ずつ区切ったときの、先頭の区切りの位置と値。小数点のすぐ左の区切りが 0。
    private static (int Weight,int Digit) Head(decimal value){
        if(value==0m){return(0,0);}
        var number=BigInteger.Abs(Unscaled(value));
        var scale=(int)value.Scale;
        // 小数の桁を4の倍数にそろえると、区切りの位置が整数の桁数から決まる。
        var padding=(4-scale%4)%4;
        number*=BigInteger.Pow(10,padding);
        var digits=number.ToString(CultureInfo.InvariantCulture);
        var groups=(digits.Length+3)/4;
        var head=int.Parse(digits.AsSpan(0,digits.Length-(groups-1)*4),NumberStyles.None,CultureInfo.InvariantCulture);
        return(groups-1-(scale+padding)/4,head);
    }
    private static BigInteger Unscaled(decimal value){
        Span<int> parts=stackalloc int[4];
        decimal.GetBits(value,parts);
        var number=((BigInteger)(uint)parts[2]<<64)|((BigInteger)(uint)parts[1]<<32)|(uint)parts[0];
        return parts[3]<0?-number:number;
    }
    private static BigInteger RoundedQuotient(BigInteger numerator,BigInteger denominator){
        var quotient=BigInteger.DivRem(numerator,denominator,out var remainder);
        if(BigInteger.Abs(remainder)*2>=BigInteger.Abs(denominator)){quotient+=numerator.Sign*denominator.Sign;}
        return quotient;
    }
    private static decimal Scaled(BigInteger number,int scale){
        // 28桁より細かい末尾が 0 なら、落としても値は変わらない。
        while(scale>28||BigInteger.Abs(number)>Largest){
            var shorter=BigInteger.DivRem(number,10,out var last);
            if(!last.IsZero||scale==0){throw OutOfRange();}
            number=shorter;
            scale--;
        }
        var size=BigInteger.Abs(number);
        return new((int)(uint)(size&uint.MaxValue),(int)(uint)(size>>32&uint.MaxValue),(int)(uint)(size>>64),number.Sign<0,(byte)scale);
    }
    private static readonly BigInteger Largest=(BigInteger.One<<96)-1;
    /// <summary>四捨五入。桁が負なら、整数の位で丸める。</summary>
    public static decimal? Round(decimal? value,int digits)=>value is{} number?Place(number,digits,MidpointRounding.AwayFromZero):null;
    /// <summary>切り捨て。桁が負なら、整数の位で切り捨てる。</summary>
    public static decimal? Truncate(decimal? value,int digits)=>value is{} number?Place(number,digits,MidpointRounding.ToZero):null;
    private static decimal Place(decimal number,int digits,MidpointRounding rounding){
        if(digits>=0){return decimal.Round(number,Math.Min(digits,28),rounding);}
        if(digits<-28){return 0m;}
        var unit=1m;
        for(var index=digits;index<0;index++){unit*=10m;}
        return Checked(()=>decimal.Round(number/unit,0,rounding)*unit);
    }
    /// <summary>numeric(p,s) への変換。小数を四捨五入し、整数の桁が多ければ例外。</summary>
    public static decimal? ToNumeric(decimal? value,int precision,int scale){
        if(value is not{} number){return null;}
        var rounded=decimal.Round(number,scale,MidpointRounding.AwayFromZero);
        var limit=BigInteger.Pow(10,precision-scale);
        return BigInteger.Abs(new BigInteger(decimal.Truncate(rounded)))>=limit?throw OutOfRange():rounded;
    }
    /// <summary>numeric を、決まった小数の桁の文字にする。</summary>
    public static string? ToText(decimal? value,int scale)=>value is{} number?(number==0m?0m:number).ToString("F"+scale.ToString(CultureInfo.InvariantCulture),CultureInfo.InvariantCulture):null;
    /// <summary>符号を、-1、0、1 で返す。</summary>
    public static decimal? Sign(decimal? value)=>value is{} number?Math.Sign(number):null;

    // ---- 浮動小数 ----
    private static double Finite(double value)=>double.IsFinite(value)?value:throw OutOfRange();
    private static float Finite(float value)=>float.IsFinite(value)?value:throw OutOfRange();
    /// <summary>足し算。範囲を超えたら例外。</summary>
    public static double? Add(double? left,double? right)=>left is{} a&&right is{} b?Finite(a+b):null;
    /// <summary>引き算。範囲を超えたら例外。</summary>
    public static double? Subtract(double? left,double? right)=>left is{} a&&right is{} b?Finite(a-b):null;
    /// <summary>掛け算。範囲を超えるか、0 に近すぎて 0 になったら例外。</summary>
    public static double? Multiply(double? left,double? right){
        if(left is not{} a||right is not{} b){return null;}
        var result=Finite(a*b);
        return result==0d&&a!=0d&&b!=0d?throw OutOfRange():result;
    }
    /// <summary>割り算。0 で割るか、範囲を超えたら例外。</summary>
    public static double? Divide(double? left,double? right){
        if(left is not{} a||right is not{} b){return null;}
        if(b==0d){throw DivideByZero();}
        var result=Finite(a/b);
        return result==0d&&a!=0d?throw OutOfRange():result;
    }
    /// <summary>足し算。範囲を超えたら例外。</summary>
    public static float? Add(float? left,float? right)=>left is{} a&&right is{} b?Finite((float)(a+b)):null;
    /// <summary>引き算。範囲を超えたら例外。</summary>
    public static float? Subtract(float? left,float? right)=>left is{} a&&right is{} b?Finite((float)(a-b)):null;
    /// <summary>掛け算。範囲を超えるか、0 に近すぎて 0 になったら例外。</summary>
    public static float? Multiply(float? left,float? right){
        if(left is not{} a||right is not{} b){return null;}
        var result=Finite((float)(a*b));
        return result==0f&&a!=0f&&b!=0f?throw OutOfRange():result;
    }
    /// <summary>割り算。0 で割るか、範囲を超えたら例外。</summary>
    public static float? Divide(float? left,float? right){
        if(left is not{} a||right is not{} b){return null;}
        if(b==0f){throw DivideByZero();}
        var result=Finite((float)(a/b));
        return result==0f&&a!=0f?throw OutOfRange():result;
    }
    /// <summary>一番近い整数へ丸める。ちょうど中間なら偶数にする。</summary>
    public static double? RoundEven(double? value)=>value is{} number?Math.Round(number,MidpointRounding.ToEven):null;
    /// <summary>切り捨て。</summary>
    public static double? Truncate(double? value)=>value is{} number?Math.Truncate(number):null;
    /// <summary>平方根。負の数は例外。</summary>
    public static double? SquareRoot(double? value)=>value is{} number?number<0d?throw OutOfRange():Math.Sqrt(number):null;
    /// <summary>整数への変換。一番近い整数へ丸め、ちょうど中間なら偶数にする。</summary>
    public static long? ToInteger(double? value,long minimum,long maximum){
        if(value is not{} number){return null;}
        var rounded=Math.Round(number,MidpointRounding.ToEven);
        // long の最大値は double で表せず、1つ上の数になる。
        if(rounded<minimum||(maximum==long.MaxValue?rounded>=9223372036854775808d:rounded>maximum)){throw OutOfRange();}
        return (long)rounded;
    }
    /// <summary>numeric から double への変換。10進の文字から一番近い値を選ぶ。</summary>
    public static double? ToDouble(decimal? value)=>value is{} number?double.Parse(number.ToString(CultureInfo.InvariantCulture),CultureInfo.InvariantCulture):null;
    /// <summary>numeric から float への変換。10進の文字から一番近い値を選ぶ。</summary>
    public static float? ToSingle(decimal? value)=>value is{} number?float.Parse(number.ToString(CultureInfo.InvariantCulture),CultureInfo.InvariantCulture):null;
    /// <summary>double から float への変換。範囲を超えたら例外。</summary>
    public static float? ToSingle(double? value){
        if(value is not{} number){return null;}
        var result=Finite((float)number);
        return result==0f&&number!=0d?throw OutOfRange():result;
    }

    // ---- 整数 ----
    /// <summary>割った余り。</summary>
    public static int? Modulo(int? left,int? right)=>left is{} a&&right is{} b?b==0?throw DivideByZero():b==-1?0:a%b:null;
    /// <summary>割った余り。</summary>
    public static long? Modulo(long? left,long? right)=>left is{} a&&right is{} b?b==0?throw DivideByZero():b==-1?0:a%b:null;

    // ---- 大きい方と小さい方 ----
    /// <summary>大きい方。片方だけが NULL なら、もう片方を返す。</summary>
    public static T? Greatest<T>(T? left,T? right) where T:struct,IComparable<T>{
        return left is null?right:right is null?left:left.Value.CompareTo(right.Value)>=0?left:right;
    }
    /// <summary>小さい方。片方だけが NULL なら、もう片方を返す。</summary>
    public static T? Least<T>(T? left,T? right) where T:struct,IComparable<T>{
        return left is null?right:right is null?left:left.Value.CompareTo(right.Value)<=0?left:right;
    }

    // ---- 文字 ----
    // 長さと位置は、UTF-16 の単位ではなく、文字の番号の単位で数える。
    private static int Count(string text){
        var count=text.Length;
        foreach(var character in text){if(char.IsLowSurrogate(character)){count--;}}
        return count;
    }
    // 先頭から count 文字目の、UTF-16 での位置。足りなければ終わりの位置。
    private static int Offset(string text,long count){
        var index=0;
        for(;count>0&&index<text.Length;count--){index+=char.IsHighSurrogate(text[index])&&index+1<text.Length?2:1;}
        return index;
    }
    /// <summary>文字数。</summary>
    public static int? Length(string? text)=>text is null?null:Count(text);
    /// <summary>UTF-8 でのバイト数。</summary>
    public static int? OctetLength(string? text)=>text is null?null:Encoding.UTF8.GetByteCount(text);
    /// <summary>start 文字目から終わりまで。</summary>
    public static string? Substring(string? text,int? start)=>text is null||start is null?null:text[Offset(text,(long)start-1)..];
    /// <summary>start 文字目から length 文字。start が 1 より小さければ、その分だけ短くなる。</summary>
    public static string? Substring(string? text,int? start,int? length){
        if(text is null||start is null||length is null){return null;}
        if(length<0){throw new SqlFunctionException("Negative substring length is not allowed.",537);}
        var end=(long)start+(long)length;
        var from=Math.Max((long)start,1);
        if(end<=from){return "";}
        var rest=text[Offset(text,from-1)..];
        return rest[..Offset(rest,end-from)];
    }
    /// <summary>長さの決まった列か変数へ入れる文字。はみ出した所が空白だけなら切り、ほかの文字があれば例外。</summary>
    public static string? Fit(string? text,int length){
        if(text is null){return null;}
        var end=Offset(text,length);
        return text.AsSpan(end).TrimEnd(' ').IsEmpty?text[..end]:throw new SqlFunctionException($"value too long for type character varying({length})",8152);
    }
    /// <summary>左から count 文字。負なら、右の |count| 文字を除いた残り。</summary>
    public static string? Left(string? text,int? count)=>text is null||count is null?null:text[..Offset(text,count<0?Count(text)+(long)count:(long)count)];
    /// <summary>右から count 文字。負なら、左の |count| 文字を除いた残り。</summary>
    public static string? Right(string? text,int? count)=>text is null||count is null?null:text[Offset(text,count<0?-(long)count:Count(text)-(long)count)..];
    /// <summary>両端から、characters のどれかに当たる文字を除く。</summary>
    public static string? Trim(string? text,string? characters)=>TrimEnd(TrimStart(text,characters),characters);
    /// <summary>左の端から、characters のどれかに当たる文字を除く。</summary>
    public static string? TrimStart(string? text,string? characters){
        if(text is null||characters is null){return null;}
        var index=0;
        while(index<text.Length){
            var size=char.IsHighSurrogate(text[index])&&index+1<text.Length?2:1;
            if(!Contains(characters,text.AsSpan(index,size))){break;}
            index+=size;
        }
        return text[index..];
    }
    /// <summary>右の端から、characters のどれかに当たる文字を除く。</summary>
    public static string? TrimEnd(string? text,string? characters){
        if(text is null||characters is null){return null;}
        var end=text.Length;
        while(end>0){
            var size=char.IsLowSurrogate(text[end-1])&&end>1?2:1;
            if(!Contains(characters,text.AsSpan(end-size,size))){break;}
            end-=size;
        }
        return text[..end];
    }
    private static bool Contains(string characters,ReadOnlySpan<char> character)=>characters.AsSpan().IndexOf(character,StringComparison.Ordinal)>=0;
    /// <summary>文字の並びを置き換える。探す文字が空なら、そのまま返す。</summary>
    public static string? Replace(string? text,string? from,string? to)=>text is null||from is null||to is null?null:from.Length==0?text:text.Replace(from,to,StringComparison.Ordinal);
    /// <summary>探す文字の並びが始まる位置。先頭は 1、無ければ 0。</summary>
    public static int? Position(string? text,string? part){
        if(text is null||part is null){return null;}
        var index=text.IndexOf(part,StringComparison.Ordinal);
        return index<0?0:Count(text[..index])+1;
    }
    /// <summary>左に fill を繰り返して、length 文字にする。長ければ右を切る。</summary>
    public static string? PadLeft(string? text,int? length,string? fill)=>Fill(text,length,fill) is{} parts?parts.Fill+parts.Text:null;
    /// <summary>右に fill を繰り返して、length 文字にする。長ければ右を切る。</summary>
    public static string? PadRight(string? text,int? length,string? fill)=>Fill(text,length,fill) is{} parts?parts.Text+parts.Fill:null;
    private static (string Text,string Fill)? Fill(string? text,int? length,string? fill){
        if(text is null||length is not{} width||fill is null){return null;}
        var missing=width-Count(text);
        if(missing<=0){return(text[..Offset(text,width)],"");}
        if(fill.Length==0){return(text,"");}
        var size=Count(fill);
        var builder=new StringBuilder();
        for(var times=missing/size;times>0;times--){builder.Append(fill);}
        return(text,builder.Append(fill,0,Offset(fill,missing%size)).ToString());
    }
    /// <summary>同じ文字を、count 回つなぐ。</summary>
    public static string? Repeat(string? text,int? count)=>text is null||count is null?null:new StringBuilder().Insert(0,text,Math.Max((int)count,0)).ToString();
    /// <summary>文字を逆の順に並べる。</summary>
    public static string? Reverse(string? text)=>text is null?null:string.Concat(text.EnumerateRunes().Reverse().Select(static rune=>rune.ToString()));
    /// <summary>separator で区切った count 番目。負なら右から数える。無ければ空の文字。</summary>
    public static string? SplitPart(string? text,string? separator,int? count){
        if(text is null||separator is null||count is not{} position){return null;}
        if(position==0){throw new SqlFunctionException("The field position must not be zero.",8116);}
        var parts=separator.Length==0?text.Length==0?[]:[text]:text.Split(separator,StringSplitOptions.None);
        var index=position>0?position-1L:parts.Length+(long)position;
        return index>=0&&index<parts.Length?parts[index]:"";
    }
    /// <summary>text が part で始まるか。</summary>
    public static bool? StartsWith(string? text,string? part)=>text is null||part is null?null:text.StartsWith(part,StringComparison.Ordinal);
    /// <summary>値をつなぐ。NULL は空の文字として扱う。</summary>
    public static string Concat(params string?[] values)=>string.Concat(values);
    /// <summary>NULL でない値を、separator をはさんでつなぐ。</summary>
    public static string? ConcatWithSeparator(string? separator,params string?[] values)=>separator is null?null:string.Join(separator,values.Where(static value=>value is not null));
    /// <summary>true か false の文字にする。</summary>
    public static string? ToText(bool? value)=>value is{} flag?flag?"true":"false":null;
    /// <summary>COLLATE "C" の順で比べる。文字の番号の順になる。</summary>
    public static int? CompareCodePoints(string? left,string? right){
        if(left is null||right is null){return null;}
        for(var index=0;index<left.Length&&index<right.Length;index++){
            char a=left[index],b=right[index];
            if(a==b){continue;}
            // 2つ組で表す文字は、1つで表すどの文字よりも番号が大きい。
            return char.IsSurrogate(a)!=char.IsSurrogate(b)?char.IsSurrogate(a)?1:-1:a<b?-1:1;
        }
        return left.Length.CompareTo(right.Length);
    }
    /// <summary>LIKE。% は何文字でも、_ は1文字に当たり、\ の次の文字はそのままの文字として比べる。</summary>
    public static bool? Like(string? text,string? pattern){
        if(text is null||pattern is null){return null;}
        var value=text.EnumerateRunes().ToArray();
        var parts=new List<(char Kind,Rune Character)>();
        var escaped=false;
        foreach(var rune in pattern.EnumerateRunes()){
            if(!escaped&&rune.Value=='\\'){
                escaped=true;
                continue;
            }
            parts.Add((escaped?'=':rune.Value switch{'%'=>'%','_'=>'_',_=>'='},rune));
            escaped=false;
        }
        if(escaped){throw new SqlFunctionException("The LIKE pattern must not end with an escape character.",506);}
        int position=0,part=0,star=-1,resume=0;
        while(position<value.Length){
            if(part<parts.Count&&parts[part].Kind=='%'){
                star=part++;
                resume=position;
            }else if(part<parts.Count&&(parts[part].Kind=='_'||parts[part].Character==value[position])){
                part++;
                position++;
            }else if(star>=0){
                part=star+1;
                position=++resume;
            }else{return false;}
        }
        while(part<parts.Count&&parts[part].Kind=='%'){part++;}
        return part==parts.Count;
    }

    // ---- 日付と時刻 ----
    /// <summary>日付に日数を足す。</summary>
    public static DateTime? AddDays(DateTime? date,int? days){
        if(date is not{} value||days is not{} count){return null;}
        try{return value.AddDays(count);}catch(ArgumentOutOfRangeException){throw OutOfRange();}
    }
    /// <summary>2つの日付の間の日数。</summary>
    public static int? DaysBetween(DateTime? left,DateTime? right)=>left is{} a&&right is{} b?(a.Date-b.Date).Days:null;
    /// <summary>日付の、1つの項目。</summary>
    /// <param name="field">year、month などの名前。</param>
    public static int? DatePart(DateTime? date,string field)=>date is{} value?field switch{
        "year"=>value.Year,
        "month"=>value.Month,
        "day"=>value.Day,
        "hour"=>value.Hour,
        "minute"=>value.Minute,
        "quarter"=>(value.Month+2)/3,
        "doy"=>value.DayOfYear,
        "dow"=>(int)value.DayOfWeek,
        "isodow"=>value.DayOfWeek==DayOfWeek.Sunday?7:(int)value.DayOfWeek,
        "week"=>ISOWeek.GetWeekOfYear(value),
        "isoyear"=>ISOWeek.GetYear(value),
        "decade"=>value.Year/10,
        "century"=>(value.Year+99)/100,
        _=>throw new ArgumentOutOfRangeException(nameof(field),field,null)
    }:null;
    /// <summary>秒。小数は6桁。</summary>
    public static decimal? Seconds(DateTime? date)=>date is{} value?decimal.Round(value.Ticks%TimeSpan.TicksPerMinute/(decimal)TimeSpan.TicksPerSecond,6):null;
    /// <summary>field より細かい所を切り捨てる。</summary>
    /// <param name="field">year、month などの名前。</param>
    public static DateTime? DateTruncate(DateTime? date,string field)=>date is{} value?field switch{
        "year"=>new(value.Year,1,1),
        "quarter"=>new(value.Year,(value.Month-1)/3*3+1,1),
        "month"=>new(value.Year,value.Month,1),
        // 年 1 の最初の週は月曜から始まるので、範囲の下へは出ない。
        "week"=>value.Date.AddDays(-(((int)value.DayOfWeek+6)%7)),
        "day"=>value.Date,
        "hour"=>new(value.Ticks-value.Ticks%TimeSpan.TicksPerHour),
        "minute"=>new(value.Ticks-value.Ticks%TimeSpan.TicksPerMinute),
        "second"=>new(value.Ticks-value.Ticks%TimeSpan.TicksPerSecond),
        _=>throw new ArgumentOutOfRangeException(nameof(field),field,null)
    }:null;
}
