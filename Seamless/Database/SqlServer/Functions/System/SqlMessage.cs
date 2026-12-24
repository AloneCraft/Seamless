using System.Globalization;
using System.Text;
namespace Seamless.Database.SqlServer.Functions;

/// <summary>RAISERROR の文字列に値を埋め込む。</summary>
public static class SqlMessage{
    private const int MaximumLength=2047;
    /// <summary>%s・%d・%i・%u・%o・%x・%X と、幅・桁・*・フラグ(- + 0 # 空白)を SQL Server と同じに扱う。</summary>
    public static string? Format(string? format,params object?[] values){
        if(format is null){return null;}
        var result=new StringBuilder(format.Length);
        var next=0;
        for(var index=0;index<format.Length;index++){
            if(format[index]!='%'){
                result.Append(format[index]);
                continue;
            }
            var start=index++;
            if(index<format.Length&&format[index]=='%'){
                result.Append('%');
                continue;
            }
            bool left=false,plus=false,zero=false,sharp=false,space=false;
            for(;index<format.Length&&format[index] is '-' or '+' or '0' or '#' or ' ';index++){
                switch(format[index]){
                    case '-':left=true;break;
                    case '+':plus=true;break;
                    case '0':zero=true;break;
                    case '#':sharp=true;break;
                    default:space=true;break;
                }
            }
            var width=ReadNumber();
            if(width<0){
                left=true;
                width=-width;
            }
            int? precision=null;
            if(index<format.Length&&format[index]=='.'){
                index++;
                precision=ReadNumber()??0;
            }
            var wide=false;
            if(format.AsSpan(index).StartsWith("I64")){
                wide=true;
                index+=3;
            }else if(index<format.Length&&format[index] is 'h' or 'l'){index++;}
            if(index>=format.Length||format[index] is not('s' or 'd' or 'i' or 'u' or 'o' or 'x' or 'X')){
                throw new SqlFunctionException($"Invalid format specification: '{format[start..Math.Min(format.Length,index+1)]}'.",2787);
            }
            var kind=format[index];
            var value=Next();
            string text;
            if(value is null){text="(null)";}
            else if(kind=='s'){
                text=value as string??throw Mismatch();
                if(precision is{} limit&&text.Length>limit){text=text[..limit];}
            }else{text=Integer(value,kind);}
            if(width is{} size&&text.Length<size){text=left?text.PadRight(size):text.PadLeft(size);}
            result.Append(text);

            int? ReadNumber(){
                if(index<format.Length&&format[index]=='*'){
                    index++;
                    return Convert.ToInt32(Next()??0,CultureInfo.InvariantCulture);
                }
                var begin=index;
                while(index<format.Length&&char.IsAsciiDigit(format[index])){index++;}
                return begin==index?null:int.Parse(format.AsSpan(begin,index-begin),CultureInfo.InvariantCulture);
            }
            object? Next()=>next<values.Length?values[next++]:null;
            SqlFunctionException Mismatch()=>new($"The data type of substitution parameter {next} does not match the expected type of the format specification.",2786);
            string Integer(object source,char type){
                if(source is not(int or short or byte or long)||source is long&&!wide){throw Mismatch();}
                var number=Convert.ToInt64(source,CultureInfo.InvariantCulture);
                var digits=type switch{
                    'd' or 'i'=>Math.Abs((decimal)number).ToString(CultureInfo.InvariantCulture),
                    'u'=>(wide?(ulong)number:(uint)number).ToString(CultureInfo.InvariantCulture),
                    'o'=>Convert.ToString(wide?number:(uint)number,8),
                    'x'=>(wide?number:(uint)number).ToString("x",CultureInfo.InvariantCulture),
                    _=>(wide?number:(uint)number).ToString("X",CultureInfo.InvariantCulture)
                };
                if(precision is{} least){digits=digits.PadLeft(least,'0');}
                var sign=type is 'd' or 'i'?number<0?"-":plus?"+":space?" ":"":sharp&&number!=0?type switch{'o'=>"0",'x'=>"0x",'X'=>"0X",_=>""}:"";
                if(zero&&!left&&precision is null&&width is{} full){digits=digits.PadLeft(Math.Max(0,full-sign.Length),'0');}
                return sign+digits;
            }
        }
        return result.Length>MaximumLength?result.ToString(0,MaximumLength-3)+"...":result.ToString();
    }
}
