using System.Numerics;
using System.Globalization;
using Seamless.Database.SqlServer.Functions;
namespace Seamless.Database.Query;
internal static class SqlValues{
    private static string ConvertXml(object value,bool explicitConversion){
        if(value is global::System.Data.SqlTypes.SqlXml xml){return xml.Value;}
        if(value is not string&&value is not byte[]){throw new SqlQueryException("The source SQL type cannot be converted to xml.",explicitConversion?529:206);}
        var settings=new global::System.Xml.XmlReaderSettings{ConformanceLevel=global::System.Xml.ConformanceLevel.Fragment,IgnoreWhitespace=true,DtdProcessing=global::System.Xml.DtdProcessing.Prohibit,XmlResolver=null};
        try{
            using var reader=value is byte[] bytes?global::System.Xml.XmlReader.Create(new MemoryStream(bytes,false),settings):global::System.Xml.XmlReader.Create(new StringReader((string)value),settings);
            var normalized=new global::System.Data.SqlTypes.SqlXml(reader).Value;
            var content=global::System.Xml.Linq.XElement.Parse("<gateway_xml_content>"+normalized+"</gateway_xml_content>",global::System.Xml.Linq.LoadOptions.PreserveWhitespace);
            foreach(var data in content.DescendantNodes().OfType<global::System.Xml.Linq.XCData>().ToArray()){data.ReplaceWith(new global::System.Xml.Linq.XText(data.Value));}
            foreach(var element in content.Descendants()){if(!element.Nodes().Any()){element.RemoveNodes();}}
            return string.Concat(content.Nodes().Select(static node=>node.ToString(global::System.Xml.Linq.SaveOptions.DisableFormatting)));
        }catch(global::System.Xml.XmlException error){throw new SqlQueryException("XML parsing: "+error.Message,error.Message.Contains("DTD",StringComparison.OrdinalIgnoreCase)?6359:9400);}
    }
    internal static object?ConvertTo(object?value,SqlType type,bool explicitConversion=false){
        if(value is null||value is DBNull){return null;}
        if(type.Name.Equals("xml",StringComparison.OrdinalIgnoreCase)){return ConvertXml(value,explicitConversion);}
        if(type.ClrType==typeof(string)){return ConvertText(value,null,type,explicitConversion);}
        if(type.ClrType==typeof(byte[])){if(value is byte[]bytes){if(type.Length is{}length&&length>=0){if(bytes.Length>length){if(!explicitConversion){throw new SqlQueryException("Binary conversion would truncate.",8152);}return bytes[..length];}if(type.Name=="binary"&&bytes.Length<length){var padded=new byte[length];bytes.CopyTo(padded,0);return padded;}}return bytes;}if(value is byte or short or int or long){return SqlBinaryGuidConversions.IntegerBytes(value,type);}throw new SqlQueryException("Unsupported binary conversion.",245);}
        // 2進値から整数へ。SQL Server と同じく左(上位)側を詰めるか切り捨てる(0x0001 は 1、0xFFFF は int で 65535)。
        if(value is byte[] binary&&(type.ClrType==typeof(byte)||type.ClrType==typeof(short)||type.ClrType==typeof(int)||type.ClrType==typeof(long))){
            var width=8;
            if(type.ClrType==typeof(byte)){width=1;}
            else if(type.ClrType==typeof(short)){width=2;}
            else if(type.ClrType==typeof(int)){width=4;}
            long accumulated=0;
            for(var i=Math.Max(0,binary.Length-width);i<binary.Length;i++){accumulated=(accumulated<<8)|binary[i];}
            if(type.ClrType==typeof(byte)){return (byte)accumulated;}
            if(type.ClrType==typeof(short)){return unchecked((short)accumulated);}
            if(type.ClrType==typeof(int)){return unchecked((int)accumulated);}
            return accumulated;
        }
        if(value is string empty&&string.IsNullOrWhiteSpace(empty)&&type.ClrType!=typeof(Guid)&&type.ClrType!=typeof(TimeSpan)&&type.ClrType!=typeof(DateTimeOffset)){if(type.ClrType==typeof(DateTime)){return new DateTime(1900,1,1);}value=0;}
        if(type.ClrType==typeof(bool)){if(value is bool boolean){return boolean;}if(value is string text&&bool.TryParse(text,out var parsed)){return parsed;}return Convert.ToDecimal(value,CultureInfo.InvariantCulture)!=0;}
        if(type.ClrType==typeof(DateOnly)){if(value is DateOnly dateOnly){return dateOnly;}if(value is DateTime dateValue){return DateOnly.FromDateTime(dateValue);}return DateOnly.FromDateTime(ParseDateTime(Convert.ToString(value,CultureInfo.InvariantCulture)!));}
        if(type.ClrType==typeof(TimeOnly)){var time=value switch{TimeOnly clock=>clock,TimeSpan duration=>TimeOnly.FromTimeSpan(duration),DateTime date=>TimeOnly.FromDateTime(date),DateTimeOffset offset=>TimeOnly.FromDateTime(offset.DateTime),_=>TimeOnly.Parse(Convert.ToString(value,CultureInfo.InvariantCulture)!,CultureInfo.InvariantCulture)};var rounded=RoundTemporalTicks(time.Ticks,type.Scale);return new TimeOnly(Math.Min(rounded,TimeSpan.TicksPerDay-TemporalQuantum(type.Scale)));}
        if(type.ClrType==typeof(DateTime)){var date=value switch{DateOnly day=>day.ToDateTime(TimeOnly.MinValue),TimeOnly clock=>new DateTime(1900,1,1).Add(clock.ToTimeSpan()),DateTimeOffset offset=>offset.DateTime,string text=>ParseDateTime(text),_=>Convert.ToDateTime(value,CultureInfo.InvariantCulture)};return NormalizeDateTime(date,type);}
        if(type.ClrType==typeof(Guid)){return SqlBinaryGuidConversions.GuidValue(value,explicitConversion);}
        if(type.ClrType==typeof(TimeSpan)){if(value is TimeSpan span){return span;}if(value is TimeOnly timeOnly){return timeOnly.ToTimeSpan();}return TimeSpan.Parse(Convert.ToString(value,CultureInfo.InvariantCulture)!,CultureInfo.InvariantCulture);}
        if(type.ClrType==typeof(DateTimeOffset)){var offset=value switch{DateTimeOffset existing=>existing,DateTime date=>new DateTimeOffset(DateTime.SpecifyKind(date,DateTimeKind.Unspecified),TimeSpan.Zero),DateOnly day=>new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue),TimeSpan.Zero),_=>DateTimeOffset.Parse(Convert.ToString(value,CultureInfo.InvariantCulture)!,CultureInfo.InvariantCulture)};try{return new DateTimeOffset(RoundTemporalTicks(offset.Ticks,type.Scale),offset.Offset);}catch(ArgumentOutOfRangeException error){throw new SqlQueryException("Datetimeoffset conversion is outside its valid range: "+error.Message,242);}}
        if(type.ClrType==typeof(decimal)){
            if(value is float real){
                if(explicitConversion){return DecimalFromReal(real,type);}
                if(type.Name is "money" or "smallmoney"){value=(double)real;}
            }
            var number=Convert.ToDecimal(value,CultureInfo.InvariantCulture);
            if(type.Scale is{}scale&&scale<29&&decimal.Round(number,scale)!=number){
                if(explicitConversion){number=decimal.Round(number,scale,MidpointRounding.AwayFromZero);}else{throw new SqlQueryException("Decimal conversion would lose scale.",8115);}
            }
            CheckDecimalPrecision(number,type);return number;
        }
        if(type.ClrType==typeof(int)){return (int)Whole(value,int.MinValue,int.MaxValue,"int");}
        if(type.ClrType==typeof(long)){return (long)Whole(value,long.MinValue,long.MaxValue,"bigint");}
        if(type.ClrType==typeof(short)){return (short)Whole(value,short.MinValue,short.MaxValue,"smallint");}
        if(type.ClrType==typeof(byte)){return (byte)Whole(value,byte.MinValue,byte.MaxValue,"tinyint");}
        if(type.ClrType==typeof(float)){var number=Convert.ToSingle(value,CultureInfo.InvariantCulture);if(!float.IsFinite(number)){throw new SqlQueryException("A SQL real cannot contain NaN or infinity.",8114);}return number;}
        if(type.ClrType==typeof(double)){var number=Convert.ToDouble(value,CultureInfo.InvariantCulture);if(!double.IsFinite(number)){throw new SqlQueryException("A SQL float cannot contain NaN or infinity.",8114);}return number;}
        if(type.ClrType==typeof(object)){return value;}
        if(value.GetType()==type.ClrType){return value;}
        throw new SqlQueryException("SQL conversion from '"+value.GetType().Name+"' to '"+type.Name+"' is not supported.",245);
    }
    /// <summary>元の型を見て変換する。整数へ入れるとき、money と smallmoney は四捨五入し、ほかの小数は切り捨てる。</summary>
    internal static object? ConvertTo(object? value,SqlType source,SqlType type,bool explicitConversion=false){
        if(value is not(null or DBNull)&&type.ClrType==typeof(string)&&!type.Name.Equals("xml",StringComparison.OrdinalIgnoreCase)){
            return ConvertText(value,source,type,explicitConversion);
        }
        return ConvertTo(RoundMoney(value,source,type),type,explicitConversion);
    }
    // 元の型が分からないときは、値だけから決まる書き方にする。
    private static string ConvertText(object value,SqlType? source,SqlType type,bool explicitConversion){
        var width=int.MaxValue;
        if(type.Length is >0 and var limit){width=limit;}
        string text;
        try{
            text=value switch{
                byte[] encoded=>global::System.Text.Encoding.Unicode.GetString(encoded),
                true=>"1",
                false=>"0",
                decimal number when source?.Name is "money" or "smallmoney"=>ConversionFunctions.MoneyToString(number,0,source.Name,type.Name,width)!,
                decimal number=>ConversionFunctions.DecimalToString(number,source?.Scale??number.Scale,type.Name,width)!,
                float or double=>ConversionFunctions.FloatToString(Convert.ToDouble(value,CultureInfo.InvariantCulture),0,type.Name,width)!,
                Guid id=>ConversionFunctions.GuidToString(id,type.Name,width)!,
                DateTime date=>source?.Name switch{
                    "datetime"=>ConversionFunctions.DateTimeToString(date,SqlTemporalType.DateTime)!,
                    "smalldatetime"=>ConversionFunctions.DateTimeToString(date,SqlTemporalType.SmallDateTime)!,
                    "date"=>ConversionFunctions.DateTimeToString(date,SqlTemporalType.Date,121)!,
                    _=>ConversionFunctions.DateTimeToString(date,SqlTemporalType.DateTime2,121,source?.Scale??7)!
                },
                DateOnly day=>ConversionFunctions.DateTimeToString(day.ToDateTime(TimeOnly.MinValue),SqlTemporalType.Date,121)!,
                TimeOnly clock=>ConversionFunctions.DateTimeToString(new DateTime(1900,1,1).Add(clock.ToTimeSpan()),SqlTemporalType.Time,114,source?.Scale??7)!,
                TimeSpan clock=>ConversionFunctions.DateTimeToString(new DateTime(1900,1,1).Add(clock),SqlTemporalType.Time,114,source?.Scale??7)!,
                _=>Convert.ToString(value,CultureInfo.InvariantCulture)??"",
            };
        }catch(SqlFunctionException error){throw SqlQueryException.FromCalculation(error)!;}
        if(value is byte or short or int or long&&text.Length>width){
            if(value is not long&&type.Name is "char" or "varchar"){
                text="*";
            }else if(type.Name is "char" or "varchar" or "nchar" or "nvarchar"){
                throw new SqlQueryException($"Arithmetic overflow converting an integer to {type.Name}.",8115);
            }
        }
        return ConvertString(text,type,explicitConversion);
    }
    /// <summary>money と smallmoney を整数の型へ入れるときだけ、丸めて範囲を調べる。ほかの値はそのまま返す。</summary>
    internal static object? RoundMoney(object? value,SqlType source,SqlType type){
        if(value is not decimal number||source.Name is not("money" or "smallmoney")){return value;}
        var small=source.Name=="smallmoney";
        return type.Name switch{
            "tinyint"=>Rounded(byte.MinValue,byte.MaxValue),
            "smallint"=>Rounded(short.MinValue,short.MaxValue),
            "int"=>Rounded(int.MinValue,int.MaxValue),
            "bigint"=>Rounded(long.MinValue,long.MaxValue),
            _=>value
        };
        object? Rounded(long minimum,long maximum){
            try{return SqlServer.Functions.ConversionFunctions.MoneyToInteger(number,minimum,maximum,type.Name,small);}
            catch(SqlServer.Functions.SqlFunctionException error){throw SqlQueryException.FromCalculation(error)!;}
        }
    }
    // 整数の型へ入れる値。範囲を超えたときのエラーは、元の値の種類で決まる。
    private static decimal Whole(object value,long minimum,long maximum,string name){
        if(value is double or float){
            var real=Math.Truncate(Convert.ToDouble(value,CultureInfo.InvariantCulture));
            // 2の63乗は long に入らないが、double にした long の最大と同じ値になる。
            if(!(real>=minimum&&real<=maximum)||maximum==long.MaxValue&&real>=9223372036854775808d){
                throw new SqlQueryException($"Arithmetic overflow error for type {name}, value = {Convert.ToDouble(value,CultureInfo.InvariantCulture).ToString("F6",CultureInfo.InvariantCulture)}.",name=="bigint"?8115:232);
            }
            return (long)real;
        }
        var number=decimal.Truncate(Convert.ToDecimal(value,CultureInfo.InvariantCulture));
        return number>=minimum&&number<=maximum?number:throw(value is byte or short or int
            ?new SqlQueryException(FormattableString.Invariant($"Arithmetic overflow error for data type {name}, value = {number}."),220):IntegerOverflow(name));
    }
    private static long TemporalQuantum(byte? scale){var precision=scale??7;if(precision>7){throw new SqlQueryException("Invalid time precision.",2750);}long quantum=1;for(var index=precision;index<7;index++){quantum*=10;}return quantum;}
    private static long RoundTemporalTicks(long ticks,byte? scale){var quantum=TemporalQuantum(scale);return checked((ticks+quantum/2)/quantum*quantum);}
    private static DateTime NormalizeDateTime(DateTime value,SqlType type){
        try{
            if(type.Name.Equals("datetime",StringComparison.OrdinalIgnoreCase)){return new global::System.Data.SqlTypes.SqlDateTime(value).Value;}
            if(type.Name.Equals("smalldatetime",StringComparison.OrdinalIgnoreCase)){if(value<new DateTime(1900,1,1)||value>new DateTime(2079,6,6,23,59,59,999)){throw new ArgumentOutOfRangeException(nameof(value));}var minute=value.Ticks/TimeSpan.TicksPerMinute;var remainder=value.Ticks%TimeSpan.TicksPerMinute;if(remainder>=299_990_000){minute++;}var rounded=new DateTime(checked(minute*TimeSpan.TicksPerMinute));if(rounded>new DateTime(2079,6,6,23,59,0)){throw new ArgumentOutOfRangeException(nameof(value));}return rounded;}
            return new DateTime(RoundTemporalTicks(value.Ticks,type.Scale),DateTimeKind.Unspecified);
        }catch(Exception error)when(error is ArgumentOutOfRangeException or global::System.Data.SqlTypes.SqlTypeException){throw new SqlQueryException("Datetime conversion is outside its valid range: "+error.Message,242);}
    }
    // LIKE。% は任意の長さ、_ は1文字、[abc] [a-c] [^abc] は文字の集まり、ESCAPE で直後の記号を文字として扱う。
    // 大文字小文字などの扱いは比較と同じ照合順序に従う。どちらかが NULL なら NULL(不明)。
    internal static bool? Like(object? value,object? pattern,object? escape,bool hasEscape,string? collation){
        if(value is null||pattern is null||hasEscape&&escape is null){return null;}
        var text=Convert.ToString(value,CultureInfo.InvariantCulture)!.TrimEnd(' ');var like=Convert.ToString(pattern,CultureInfo.InvariantCulture)!;
        char? escapeCharacter=null;
        if(hasEscape){var raw=Convert.ToString(escape,CultureInfo.InvariantCulture)!;if(raw.Length!=1){throw new SqlQueryException("The invalid escape character \""+raw+"\" was specified in a LIKE predicate.",506);}escapeCharacter=raw[0];}
        var tokens=new List<(char Kind,string Value,bool Negated)>();
        for(var i=0;i<like.Length;i++){
            var c=like[i];
            if(escapeCharacter is char escaped&&c==escaped){
                if(i+1>=like.Length){throw new SqlQueryException("The escape character in a LIKE pattern must be followed by a character.",8179);}
                tokens.Add(('L',like[++i].ToString(),false));continue;
            }
            if(c=='%'){tokens.Add(('%',"",false));continue;}
            if(c=='_'){tokens.Add(('_',"",false));continue;}
            if(c=='['){
                var close=like.IndexOf(']',i+2<like.Length?i+2:like.Length);
                if(close<0){tokens.Add(('L',"[",false));continue;}
                var body=like.Substring(i+1,close-i-1);var negated=body.StartsWith('^');if(negated){body=body.Substring(1);}
                tokens.Add(('S',body,negated));i=close;continue;
            }
            tokens.Add(('L',c.ToString(),false));
        }
        bool Same(string a,string b)=>CompareText(a,b,collation)==0;
        bool InSet(string body,bool negated,string character){
            var matched=false;
            for(var i=0;i<body.Length&&!matched;i++){
                if(i+2<body.Length&&body[i+1]=='-'){
                    matched=CompareText(character,body[i].ToString(),collation)>=0&&CompareText(character,body[i+2].ToString(),collation)<=0;i+=2;
                }else{matched=Same(character,body[i].ToString());}
            }
            return matched!=negated;
        }
        // 後戻りする代わりに、位置ごとの「ここまで合う」集合を進める。
        var states=new HashSet<int>{0};
        void Expand(HashSet<int> set){
            var queue=new Queue<int>(set);
            while(queue.Count>0){var s=queue.Dequeue();if(s<tokens.Count&&tokens[s].Kind=='%'&&set.Add(s+1)){queue.Enqueue(s+1);}}
        }
        Expand(states);
        foreach(var element in StringInfoElements(text)){
            var next=new HashSet<int>();
            foreach(var s in states){
                if(s>=tokens.Count){continue;}
                var token=tokens[s];
                if(token.Kind=='%'){next.Add(s);continue;}
                if(token.Kind=='_'||token.Kind=='L'&&Same(element,token.Value)||token.Kind=='S'&&InSet(token.Value,token.Negated,element)){next.Add(s+1);}
            }
            Expand(next);states=next;
            if(states.Count==0){return false;}
        }
        return states.Contains(tokens.Count);
    }
    private static IEnumerable<string> StringInfoElements(string text){
        var enumerator=StringInfo.GetTextElementEnumerator(text);
        while(enumerator.MoveNext()){yield return (string)enumerator.Current;}
    }
    internal static bool IsSupportedCollation(string name)=>name.ToUpperInvariant() is
        "SQL_LATIN1_GENERAL_CP1_CI_AS" or "JAPANESE_CI_AS" or "LATIN1_GENERAL_100_CI_AS" or "LATIN1_GENERAL_BIN2" or "LATIN1_GENERAL_100_BIN2" or "LATIN1_GENERAL_100_BIN2_UTF8" or "ORDINAL"
        or "LATIN1_GENERAL_100_CI_AI_NOPAD" or "LATIN1_GENERAL_100_CI_AS_NOPAD" or "LATIN1_GENERAL_100_CS_AS_KS_WS_NOPAD" or "JAPANESE_CS_AS_WS_NOPAD";
    private static string SupportedCollation(string collation){if(IsSupportedCollation(collation)){return collation.ToUpperInvariant();}throw new SqlQueryException("Unsupported collation: "+collation,40515);}
    private static global::System.Text.Encoding?StringEncoding(SqlType type){
        if(type.Name is not("varchar" or "char" or "text")||type.Collation is null){return null;}
        var name=SupportedCollation(type.Collation);int codePage;
        if(name.StartsWith("JAPANESE",StringComparison.Ordinal)){codePage=932;}
        else if(name.StartsWith("LATIN1_GENERAL",StringComparison.Ordinal)||name.StartsWith("SQL_LATIN1_GENERAL_CP1_",StringComparison.Ordinal)){codePage=1252;}
        else if(name=="ORDINAL"){codePage=65001;}
        else{throw new SqlQueryException("Unsupported collation encoding: "+type.Collation,40515);}
        if(name.EndsWith("_UTF8",StringComparison.Ordinal)||name.EndsWith("_NOPAD",StringComparison.Ordinal)){codePage=65001;}
        global::System.Text.Encoding.RegisterProvider(global::System.Text.CodePagesEncodingProvider.Instance);
        return global::System.Text.Encoding.GetEncoding(codePage);
    }
    internal static int StringLength(string text,SqlType type){var encoding=StringEncoding(type);if(encoding is not null){return encoding.GetByteCount(text);}return text.Length;}
    internal static object?DataLength(object?value,SqlType type){if(value is null){return null;}if(value is byte[]bytes){return bytes.Length;}if(value is string text){if(type.Name is "nvarchar" or "nchar" or "ntext"){return checked(text.Length*2);}if(type.Name is "varchar" or "char" or "text"){return StringLength(text,type);}throw new SqlQueryException("Unsupported DATALENGTH input.",40515);}throw new SqlQueryException("Unsupported DATALENGTH input.",40515);}
    private static string ConvertString(string text,SqlType type,bool explicitConversion){
        var encoding=StringEncoding(type);var size=text.Length;
        if(encoding is not null){var bytes=encoding.GetBytes(text);size=bytes.Length;text=encoding.GetString(bytes);if(type.Length is{}limit&&limit>=0&&size>limit){if(!explicitConversion){throw new SqlQueryException("String conversion would truncate.",8152);}var count=limit;var strict=global::System.Text.Encoding.GetEncoding(encoding.CodePage,global::System.Text.EncoderFallback.ExceptionFallback,global::System.Text.DecoderFallback.ExceptionFallback);while(true){try{text=strict.GetString(bytes,0,count);break;}catch(global::System.Text.DecoderFallbackException){count--;}}size=count;}}
        else if(type.Length is{}limit&&limit>=0&&size>limit){if(!explicitConversion){throw new SqlQueryException("String conversion would truncate.",8152);}text=text[..limit];size=text.Length;}
        if(type.Name is "char" or "nchar"&&type.Length is{}length&&length>size){text+=new string(' ',length-size);}
        return text;
    }
    private static SqlType CommonStringType(SqlType left,SqlType right){
        int?length=-1;if(left.Length is{}first&&right.Length is{}second&&first>=0&&second>=0){length=Math.Max(first,second);}
        var name=left.Name;if(StringPrecedence(right.Name)>StringPrecedence(name)){name=right.Name;}
        var selected=left;if(left.Collation is null){selected=right;}else if(right.Collation is not null){
            if(left.Coercibility==SqlCollationCoercibility.CoercibleDefault&&right.Coercibility==SqlCollationCoercibility.Implicit){selected=right;}
            else if(left.Coercibility==right.Coercibility&&!string.Equals(left.Collation,right.Collation,StringComparison.OrdinalIgnoreCase)){throw new SqlQueryException("Collation conflict in scalar expression.",468);}
        }
        return new(name,typeof(string),length,null,null,selected.Collation){Coercibility=selected.Coercibility};
    }
    private static int StringPrecedence(string name)=>name switch{"ntext"=>6,"text"=>5,"nvarchar"=>4,"nchar"=>3,"varchar"=>2,"char"=>1,_=>0};
    internal static SqlType CommonType(IEnumerable<SqlType>types){
        using var iterator=types.GetEnumerator();SqlType?result=null;var hasUntypedNull=false;while(iterator.MoveNext()){if(iterator.Current.IsUntypedNull){hasUntypedNull=true;continue;}result=iterator.Current;break;}if(result is null){if(hasUntypedNull){return SqlType.Int;}throw new SqlQueryException("A CASE/COALESCE result requires a typed expression.",8133);}
        while(iterator.MoveNext()){
            var next=iterator.Current;if(next.IsUntypedNull){continue;}
            if(result.ClrType==typeof(string)&&next.ClrType==typeof(string)){
                result=CommonStringType(result,next);continue;
            }
            if(result.ClrType==typeof(byte[])&&next.ClrType==typeof(byte[])){int?length=-1;if(result.Length is{}first&&next.Length is{}second&&first>=0&&second>=0){length=Math.Max(first,second);}var name="binary";if(result.Name=="varbinary"||next.Name=="varbinary"){name="varbinary";}if(result.Name=="image"||next.Name=="image"){throw new SqlQueryException("Unsupported image common type.",40515);}result=new(name,typeof(byte[]),length);continue;}
            if(result.ClrType==next.ClrType){if(result.ClrType==typeof(decimal)){result=CommonDecimalType(result,next);}else if(result.ClrType==typeof(int)){byte?literal=null;if(result.LiteralPrecision is{}left&&next.LiteralPrecision is{}right){literal=Math.Max(left,right);}result=SqlType.Int with{LiteralPrecision=literal};}continue;}
            if(result.ClrType==typeof(string)){result=next;continue;}if(next.ClrType==typeof(string)){continue;}
            if(result.ClrType==typeof(DateTime)||next.ClrType==typeof(DateTime)){result=new("datetime",typeof(DateTime));continue;}
            if(result.ClrType==typeof(double)||next.ClrType==typeof(double)){result=new("float",typeof(double));continue;}if(result.ClrType==typeof(float)||next.ClrType==typeof(float)){result=new("real",typeof(float));continue;}
            if(result.ClrType==typeof(decimal)||next.ClrType==typeof(decimal)){result=CommonDecimalType(result,next);continue;}
            if(result.ClrType==typeof(long)||next.ClrType==typeof(long)){result=SqlType.BigInt;continue;}result=SqlType.Int;
        }
        return result;
    }
    private static SqlType CommonDecimalType(SqlType left,SqlType right){var(p1,s1)=DecimalShape(left);var(p2,s2)=DecimalShape(right);var integral=Math.Max(p1-s1,p2-s2);var scale=Math.Min(Math.Max(s1,s2),38-integral);return new("decimal",typeof(decimal),null,(byte)(integral+scale),(byte)scale);}
    internal static SqlType Promote(SqlType left,SqlType right,SqlBinaryOperator operation){
        if(left.ClrType==typeof(string)&&right.ClrType==typeof(string)&&operation==SqlBinaryOperator.Add){int?length=null;if(left.Length is{}a&&right.Length is{}b){length=-1;if(a>=0&&b>=0){length=checked(a+b);}}var name="varchar";if(left.Name.StartsWith('n')||right.Name.StartsWith('n')){name="nvarchar";}return CommonStringType(left,right) with{Name=name,Length=length};}
        if(left.ClrType==typeof(double)||right.ClrType==typeof(double)){return new("float",typeof(double));}
        if(left.ClrType==typeof(float)||right.ClrType==typeof(float)){return new("real",typeof(float));}
        if((left.Name is "money" or "smallmoney"||right.Name is "money" or "smallmoney")&&left.Name is not("decimal" or "numeric")&&right.Name is not("decimal" or "numeric")){var name="smallmoney";byte precision=10;if(left.Name=="money"||right.Name=="money"){name="money";precision=19;}return new(name,typeof(decimal),null,precision,4);}
        if(left.ClrType==typeof(decimal)||right.ClrType==typeof(decimal)){
            var(p1,s1)=DecimalShape(left);var(p2,s2)=DecimalShape(right);int precision,scale;
            switch(operation){case SqlBinaryOperator.Multiply:precision=p1+p2+1;scale=s1+s2;break;case SqlBinaryOperator.Divide:scale=Math.Max(6,s1+p2+1);precision=p1-s1+s2+scale;break;case SqlBinaryOperator.Modulo:scale=Math.Max(s1,s2);precision=Math.Min(p1-s1,p2-s2)+scale;break;default:scale=Math.Max(s1,s2);precision=Math.Max(p1-s1,p2-s2)+scale+1;break;}
            if(precision>38){var integral=precision-scale;if(operation is SqlBinaryOperator.Multiply or SqlBinaryOperator.Divide&&integral>=32){if(scale>6){scale=6;}}else{scale=Math.Max(0,Math.Min(scale,38-integral));}precision=38;}
            return new("decimal",typeof(decimal),null,(byte)precision,(byte)scale);
        }
        // 型の無い NULL は、相手の型として扱う。
        var (first,second)=(IntegerRank(left),IntegerRank(right));
        if(left.IsUntypedNull){first=right.IsUntypedNull?4:second;}
        if(right.IsUntypedNull){second=first;}
        if(first==0||second==0){return left.ClrType==typeof(long)||right.ClrType==typeof(long)?SqlType.BigInt:SqlType.Int;}
        if(first==1&&second==1&&OperatorName(operation) is{} symbol){
            var untyped=left.IsUntypedNull||right.IsUntypedNull;
            throw !untyped&&operation is SqlBinaryOperator.Multiply or SqlBinaryOperator.Divide?InvalidOperand(symbol)
                :new SqlQueryException($"The data types bit and {(untyped?"NULL":"bit")} are incompatible in the {symbol} operator.",402);
        }
        // 整数どうしの答えは、広い方の型になる。範囲を超えたらエラーになる。
        return Math.Max(first,second) switch{1=>SqlType.Bit,2=>tinyInt,3=>smallInt,4=>SqlType.Int,_=>SqlType.BigInt};
    }
    private static readonly SqlType tinyInt=new("tinyint",typeof(byte));
    private static readonly SqlType smallInt=new("smallint",typeof(short));
    private static int IntegerRank(SqlType type)=>type.Name switch{"bit"=>1,"tinyint"=>2,"smallint"=>3,"int"=>4,"bigint"=>5,_=>0};
    // bit どうしで計算できない演算の名前。
    private static string? OperatorName(SqlBinaryOperator operation)=>operation switch{
        SqlBinaryOperator.Add=>"add",SqlBinaryOperator.Subtract=>"subtract",SqlBinaryOperator.Multiply=>"multiply",
        SqlBinaryOperator.Divide=>"divide",SqlBinaryOperator.Modulo=>"modulo",_=>null
    };
    private static SqlQueryException InvalidOperand(string name)=>new($"Operand data type bit is invalid for {name} operator.",8117);
    private static object Integer(Int128 value,SqlType type)=>type.Name switch{
        "bit"=>value!=0,
        "tinyint" when value>=byte.MinValue&&value<=byte.MaxValue=>(byte)value,
        "smallint" when value>=short.MinValue&&value<=short.MaxValue=>(short)value,
        "bigint" when value>=long.MinValue&&value<=long.MaxValue=>(long)value,
        "tinyint" or "smallint" or "bigint"=>throw IntegerOverflow(type.Name),
        _=>value>=int.MinValue&&value<=int.MaxValue?(int)value:throw IntegerOverflow("int")
    };
    private static SqlQueryException IntegerOverflow(string name)=>new($"Arithmetic overflow error converting expression to data type {name}.",8115);
    /// <summary>符号を変えた答えの型。tinyint は負の数を持てないので、smallint になる。</summary>
    internal static SqlType UnaryType(SqlType type,SqlUnaryOperator operation)=>operation!=SqlUnaryOperator.Negative?type
        :type.Name=="bit"?throw InvalidOperand("minus"):type.Name=="tinyint"?smallInt:type;
    private static (int Precision,int Scale)DecimalShape(SqlType type){if(type.LiteralPrecision is{}literalPrecision){return(literalPrecision,0);}if(type.ClrType==typeof(decimal)){return(type.Precision??28,type.Scale??6);}if(type.ClrType==typeof(long)){return(19,0);}if(type.ClrType==typeof(short)){return(5,0);}if(type.ClrType==typeof(byte)){return(3,0);}return(10,0);}
    internal static object?Unary(object?value,SqlUnaryOperator operation,SqlType type){
        if(value is null){return null;}
        if(operation==SqlUnaryOperator.Positive){return value;}
        if(operation is not(SqlUnaryOperator.Negative or SqlUnaryOperator.BitwiseNot)){throw new SqlQueryException("Unsupported unary operation.",40515);}
        if(operation==SqlUnaryOperator.BitwiseNot){if(value is int bitInteger){return ~bitInteger;}if(value is short small){return(short)~small;}if(value is byte tiny){return(byte)~tiny;}if(value is bool flag){return !flag;}return ~Convert.ToInt64(value,CultureInfo.InvariantCulture);}
        if(value is decimal number){return -number;}if(value is double real){return -real;}if(value is float single){return -single;}
        return Integer(-(Int128)Convert.ToInt64(value,CultureInfo.InvariantCulture),type);
    }
    internal static object?Binary(object?left,object?right,SqlBinaryOperator operation,SqlType type){
        if(left is null||right is null){return null;}
        if(type.ClrType==typeof(string)&&operation==SqlBinaryOperator.Add){return Convert.ToString(left,CultureInfo.InvariantCulture)+Convert.ToString(right,CultureInfo.InvariantCulture);}
        if(type.ClrType==typeof(double)||type.ClrType==typeof(float)){
            var real=type.ClrType==typeof(float);
            double a,b;
            if(real){a=Convert.ToSingle(left,CultureInfo.InvariantCulture);b=Convert.ToSingle(right,CultureInfo.InvariantCulture);}
            else{a=Convert.ToDouble(left,CultureInfo.InvariantCulture);b=Convert.ToDouble(right,CultureInfo.InvariantCulture);}
            if(b==0&&operation is SqlBinaryOperator.Divide or SqlBinaryOperator.Modulo){throw new SqlQueryException("Divide by zero error encountered.",8134);}
            var number=operation switch{SqlBinaryOperator.Add=>a+b,SqlBinaryOperator.Subtract=>a-b,SqlBinaryOperator.Multiply=>a*b,SqlBinaryOperator.Divide=>a/b,SqlBinaryOperator.Modulo=>a%b,_=>throw new SqlQueryException("Unsupported floating operation.")};
            if(!double.IsFinite(number)){throw new SqlQueryException("Invalid floating point result.",8115);}
            if(real){var single=(float)number;if(!float.IsFinite(single)){throw new SqlQueryException("Floating point overflow.",8115);}return single;}
            return number;
        }
        if(type.ClrType==typeof(decimal)){return DecimalBinary(Convert.ToDecimal(left,CultureInfo.InvariantCulture),Convert.ToDecimal(right,CultureInfo.InvariantCulture),operation,type);}
        Int128 first=Convert.ToInt64(left,CultureInfo.InvariantCulture),second=Convert.ToInt64(right,CultureInfo.InvariantCulture);
        if(second==0&&operation is SqlBinaryOperator.Divide or SqlBinaryOperator.Modulo){throw new SqlQueryException("Divide by zero error encountered.",8134);}
        // SQL Server は、いちばん小さい数を -1 で割った余りも、あふれとして扱う。
        if(operation==SqlBinaryOperator.Modulo&&second==-1){_=Integer(-first,type);}
        return Integer(operation switch{
            SqlBinaryOperator.Add=>first+second,SqlBinaryOperator.Subtract=>first-second,SqlBinaryOperator.Multiply=>first*second,
            SqlBinaryOperator.Divide=>first/second,SqlBinaryOperator.Modulo=>first%second,
            SqlBinaryOperator.BitwiseAnd=>first&second,SqlBinaryOperator.BitwiseOr=>first|second,SqlBinaryOperator.BitwiseXor=>first^second,
            _=>throw new SqlQueryException("Unsupported integer operation.")
        },type);
    }
    private static decimal DecimalBinary(decimal left,decimal right,SqlBinaryOperator operation,SqlType type){
        var(a,firstScale)=DecimalParts(left);var(b,secondScale)=DecimalParts(right);BigInteger numerator,denominator;
        switch(operation){
            case SqlBinaryOperator.Add:case SqlBinaryOperator.Subtract:case SqlBinaryOperator.Modulo:{var common=Math.Max(firstScale,secondScale);a*=BigInteger.Pow(10,common-firstScale);b*=BigInteger.Pow(10,common-secondScale);denominator=BigInteger.Pow(10,common);if(operation==SqlBinaryOperator.Add){numerator=a+b;}else if(operation==SqlBinaryOperator.Subtract){numerator=a-b;}else{if(b.IsZero){throw new DivideByZeroException();}numerator=a%b;}break;}
            case SqlBinaryOperator.Multiply:numerator=a*b;denominator=BigInteger.Pow(10,firstScale+secondScale);break;
            case SqlBinaryOperator.Divide:if(b.IsZero){throw new DivideByZeroException();}numerator=a*BigInteger.Pow(10,secondScale);denominator=b*BigInteger.Pow(10,firstScale);break;
            default:throw new SqlQueryException("Unsupported decimal operation.",40515);
        }
        return RoundDecimal(numerator,denominator,type);
    }
    private static decimal DecimalFromReal(float value,SqlType type){
        if(!float.IsFinite(value)){throw new SqlQueryException("Invalid floating point value.",8115);}
        // 10進へ先に丸めると、変換先のスケールで丸める際に丸め境界がずれる。
        var bits=BitConverter.SingleToInt32Bits(value);
        var exponent=(bits>>23)&0xFF;
        var significand=bits&0x7FFFFF;
        if(exponent==0){exponent=1;}else{significand|=1<<23;}
        var numerator=new BigInteger(significand);
        if(bits<0){numerator=-numerator;}
        var shift=exponent-127-23;
        if(shift>=0){return RoundDecimal(numerator<<shift,BigInteger.One,type);}
        return RoundDecimal(numerator,BigInteger.One<<-shift,type);
    }
    private static decimal RoundDecimal(BigInteger numerator,BigInteger denominator,SqlType type){
        var scale=(int)(type.Scale??28);if(denominator.Sign<0){numerator=-numerator;denominator=-denominator;}var scaled=numerator*BigInteger.Pow(10,scale);var coefficient=BigInteger.DivRem(scaled,denominator,out var remainder);if(BigInteger.Abs(remainder)*2>=denominator){coefficient+=scaled.Sign;}
        while(scale>0&&coefficient%10==0){coefficient/=10;scale--;}
        var negative=coefficient.Sign<0;coefficient=BigInteger.Abs(coefficient);if(scale>28||coefficient>BigInteger.Pow(2,96)-1){throw new OverflowException("Decimal result exceeds the supported CLR decimal range.");}
        var mask=new BigInteger(uint.MaxValue);var lo=unchecked((int)(uint)(coefficient&mask));var mid=unchecked((int)(uint)((coefficient>>32)&mask));var hi=unchecked((int)(uint)((coefficient>>64)&mask));var result=new decimal(lo,mid,hi,negative,(byte)scale);CheckDecimalPrecision(result,type);return result;
    }
    private static (BigInteger Coefficient,int Scale)DecimalParts(decimal value){var bits=decimal.GetBits(value);var coefficient=(BigInteger)(uint)bits[0]|((BigInteger)(uint)bits[1]<<32)|((BigInteger)(uint)bits[2]<<64);if((bits[3]&int.MinValue)!=0){coefficient=-coefficient;}return(coefficient,(bits[3]>>16)&255);}
    private static void CheckDecimalPrecision(decimal value,SqlType type){if(type.Name=="money"&&(value>922337203685477.5807m||value< -922337203685477.5808m)||type.Name=="smallmoney"&&(value>214748.3647m||value< -214748.3648m)){throw new SqlQueryException("Money arithmetic overflow.",8115);}if(type.Precision is{}precision&&type.Scale is{}scale){var integral=decimal.Truncate(Math.Abs(value));var digits=0;if(integral!=0){digits=integral.ToString("0",CultureInfo.InvariantCulture).Length;}if(digits>precision-scale){throw new SqlQueryException("Arithmetic overflow converting decimal precision.",8115);}}}
    internal static bool?Compare(object?left,object?right,SqlComparisonOperator operation,SqlType?type=null){
        if(left is null||right is null){return null;}
        if(type is not null&&type.ClrType!=typeof(string)){
            if(left is string||left is bool&&type.ClrType!=typeof(bool)){left=ConvertTo(left,type,true);}
            if(right is string||right is bool&&type.ClrType!=typeof(bool)){right=ConvertTo(right,type,true);}
        }
        var result=CompareValue(left,right,type);
        return operation switch{SqlComparisonOperator.Equals=>result==0,SqlComparisonOperator.NotEqual=>result!=0,SqlComparisonOperator.GreaterThan=>result>0,SqlComparisonOperator.LessThan=>result<0,SqlComparisonOperator.GreaterThanOrEqualTo=>result>=0,SqlComparisonOperator.LessThanOrEqualTo=>result<=0,_=>throw new SqlQueryException("Unsupported comparison.")};
    }
    internal static int CompareValue(object?left,object?right,SqlType?type=null){
        if(left is DateOnly leftDate){left=leftDate.ToDateTime(TimeOnly.MinValue);}if(right is DateOnly rightDate){right=rightDate.ToDateTime(TimeOnly.MinValue);}
        if(left is TimeOnly leftTime){left=leftTime.ToTimeSpan();}if(right is TimeOnly rightTime){right=rightTime.ToTimeSpan();}
        if(ReferenceEquals(left,right)){return 0;}if(left is null){return -1;}if(right is null){return 1;}
        if(left is string a&&right is string b){return CompareText(Significant(a,type?.Collation),Significant(b,type?.Collation),type?.Collation);}
        if(left is byte[]first&&right is byte[]second){return new global::System.Data.SqlTypes.SqlBinary(first).CompareTo(new global::System.Data.SqlTypes.SqlBinary(second));}
        if(left is Guid firstGuid&&right is Guid secondGuid){return new global::System.Data.SqlTypes.SqlGuid(firstGuid).CompareTo(new global::System.Data.SqlTypes.SqlGuid(secondGuid));}
        if(IsNumber(left)&&IsNumber(right)){if(left is double or float||right is double or float){return Convert.ToDouble(left,CultureInfo.InvariantCulture).CompareTo(Convert.ToDouble(right,CultureInfo.InvariantCulture));}return Convert.ToDecimal(left,CultureInfo.InvariantCulture).CompareTo(Convert.ToDecimal(right,CultureInfo.InvariantCulture));}
        if(left is IComparable comparable){return comparable.CompareTo(right);}
        throw new SqlQueryException("Values cannot be compared: "+left.GetType());
    }
    private static int CompareText(string left,string right,string?collation){
        if(string.IsNullOrEmpty(collation)){return string.Compare(left,right,StringComparison.Ordinal);}
        return global::Seamless.Database.SqlServer.Functions.SqlCollation.Get(SupportedCollation(collation)).Compare(left,right);
    }
    // 比べるときに意味のある部分。照合順序が無いときは SQL Server と同じく後ろの空白を無視する。
    private static string Significant(string text,string?collation){
        if(string.IsNullOrEmpty(collation)){return text.TrimEnd(' ');}
        return global::Seamless.Database.SqlServer.Functions.SqlCollation.Get(SupportedCollation(collation)).Significant(text);
    }
    internal static object?ConvertDate(object?value,SqlType type,int style){
        if(value is null){return null;}if(value is not string text){return ConvertTo(value,type,true);}DateTime date;if(style==112){if(!DateTime.TryParseExact(text,"yyyyMMdd",CultureInfo.InvariantCulture,DateTimeStyles.AllowWhiteSpaces,out date)){if(!text.Contains('-',StringComparison.Ordinal)){throw new SqlQueryException("Conversion failed for date style 112.",241);}date=ParseDateTime(text);}}else{date=ParseDateTime(text);}if(type.ClrType==typeof(DateOnly)){return DateOnly.FromDateTime(date);}return date;
    }
    internal static string? FormatDate111(object? value)=>value is null?null:AsDateTime(value).ToString("yyyy'/'MM'/'dd",CultureInfo.InvariantCulture);
    private static DateTime ParseDateTime(string value){if(DateTime.TryParseExact(value,"yyyyMMdd",CultureInfo.InvariantCulture,DateTimeStyles.AllowWhiteSpaces,out var date)){return date;}return DateTime.Parse(value,CultureInfo.InvariantCulture,DateTimeStyles.AllowWhiteSpaces);}
    private static DateTime AsDateTime(object?value,bool normalizeOffset=false){if(value is DateOnly date){return date.ToDateTime(TimeOnly.MinValue);}if(value is TimeOnly time){return new DateTime(1900,1,1).Add(time.ToTimeSpan());}if(value is DateTimeOffset offset){if(normalizeOffset){return offset.UtcDateTime;}return offset.DateTime;}return Convert.ToDateTime(value,CultureInfo.InvariantCulture);}
    private static int DateDiff(string part,DateTime first,DateTime second){
        return part.ToUpperInvariant() switch{"YEAR" or "YY" or "YYYY"=>second.Year-first.Year,"MONTH" or "MM" or "M"=>checked((second.Year-first.Year)*12+second.Month-first.Month),"DAY" or "DD" or "D"=>checked((int)((second.Date.Ticks-first.Date.Ticks)/TimeSpan.TicksPerDay)),"HOUR" or "HH"=>checked((int)(second.Ticks/TimeSpan.TicksPerHour-first.Ticks/TimeSpan.TicksPerHour)),"MINUTE" or "MI" or "N"=>checked((int)(second.Ticks/TimeSpan.TicksPerMinute-first.Ticks/TimeSpan.TicksPerMinute)),"SECOND" or "SS" or "S"=>checked((int)(second.Ticks/TimeSpan.TicksPerSecond-first.Ticks/TimeSpan.TicksPerSecond)),_=>throw new SqlQueryException("Unsupported datepart.",40515)};
    }
    private static DateTime DateAdd(string part,int count,DateTime date)=>part.ToUpperInvariant() switch{"YEAR" or "YY" or "YYYY"=>date.AddYears(count),"MONTH" or "MM" or "M"=>date.AddMonths(count),"DAY" or "DD" or "D"=>date.AddDays(count),"HOUR" or "HH"=>date.AddHours(count),"MINUTE" or "MI" or "N"=>date.AddMinutes(count),"SECOND" or "SS" or "S"=>date.AddSeconds(count),"MILLISECOND" or "MS"=>date.AddMilliseconds(count),_=>throw new SqlQueryException("Unsupported datepart.",40515)};
    private static bool IsNumber(object value)=>value is byte or short or int or long or decimal or float or double;
    internal static object?Function(string name,object?[]args,string database,DateTime timestamp){
        if(name=="DB_NAME"){return database;}
        if(name is "GETDATE" or "SYSDATETIME" or "GETUTCDATE" or "SYSUTCDATETIME"){
            var session=SqlSession.ForTimestamp(timestamp);
            try{
                return name switch{
                    "GETDATE"=>DateAndTimeFunctions.GetDate(session),
                    "GETUTCDATE"=>DateAndTimeFunctions.GetUtcDate(session),
                    "SYSDATETIME"=>DateAndTimeFunctions.SysDateTime(session),
                    _=>DateAndTimeFunctions.SysUtcDateTime(session)
                };
            }catch(SqlFunctionException error){throw new SqlQueryException(error.Message,error.Number);}
        }
        if(name=="NEWID"){return SystemFunctions.NewId();}
        if(name=="ISNULL"){return args[0]??args[1];}
        if(name=="CONCAT"){return string.Concat(args.Select(x=>Convert.ToString(x,CultureInfo.InvariantCulture)));}
        if(args.Any(x=>x is null)){return null;}
        var text=Convert.ToString(args[0],CultureInfo.InvariantCulture)!;
        switch(name){
            case "DATEDIFF":return DateDiff(Convert.ToString(args[0],CultureInfo.InvariantCulture)!,AsDateTime(args[1],true),AsDateTime(args[2],true));
            case "DATEADD":{var part=Convert.ToString(args[0],CultureInfo.InvariantCulture)!;var count=checked((int)decimal.Truncate(Convert.ToDecimal(args[1],CultureInfo.InvariantCulture)));if(args[2] is DateTimeOffset offset){return new DateTimeOffset(DateAdd(part,count,offset.DateTime),offset.Offset);}return DateAdd(part,count,AsDateTime(args[2]));}
            case "DATEPART":{var date=AsDateTime(args[1]);return Convert.ToString(args[0],CultureInfo.InvariantCulture)!.ToUpperInvariant() switch{"YEAR" or "YY" or "YYYY"=>date.Year,"MONTH" or "MM" or "M"=>date.Month,"DAY" or "DD" or "D"=>date.Day,_=>throw new SqlQueryException("Unsupported datepart.",40515)};}
            case "DATENAME":return AsDateTime(args[1]).Year.ToString(CultureInfo.InvariantCulture);
            case "DECOMPRESS":{using var input=new MemoryStream((byte[])args[0]!);using var gzip=new global::System.IO.Compression.GZipStream(input,global::System.IO.Compression.CompressionMode.Decompress);using var output=new MemoryStream();gzip.CopyTo(output);return output.ToArray();}
            case "LEFT":{var count=Convert.ToInt32(args[1],CultureInfo.InvariantCulture);if(count<0){throw new SqlQueryException("Invalid length.",537);}return text[..Math.Min(count,text.Length)];}
            case "RIGHT":{var count=Convert.ToInt32(args[1],CultureInfo.InvariantCulture);if(count<0){throw new SqlQueryException("Invalid length.",537);}return text[Math.Max(0,text.Length-count)..];}
            case "SUBSTRING":{var start=Convert.ToInt32(args[1],CultureInfo.InvariantCulture);var count=Convert.ToInt32(args[2],CultureInfo.InvariantCulture);if(count<0){throw new SqlQueryException("Invalid length.",537);}if(start<1){count=Math.Max(0,count+start-1);start=1;}var offset=Math.Min(text.Length,start-1);return text.Substring(offset,Math.Min(count,text.Length-offset));}
            case "REPLACE":return text.Replace(Convert.ToString(args[1],CultureInfo.InvariantCulture)!,Convert.ToString(args[2],CultureInfo.InvariantCulture)!,StringComparison.Ordinal);
            case "REPLICATE":{var count=Convert.ToInt32(args[1],CultureInfo.InvariantCulture);if(count<0){return null;}return string.Concat(Enumerable.Repeat(text,count));}
            case "LEN":return text.TrimEnd(' ').Length;case "DATALENGTH":return checked(text.Length*2);
            case "REVERSE":{var characters=text.ToCharArray();Array.Reverse(characters);return new string(characters);}
            case "UPPER":return text.ToUpperInvariant();case "LOWER":return text.ToLowerInvariant();case "LTRIM":return text.TrimStart(' ');case "RTRIM":return text.TrimEnd(' ');
            case "CHARINDEX":return Convert.ToString(args[1],CultureInfo.InvariantCulture)!.IndexOf(text,StringComparison.Ordinal)+1;
            case "YEAR":return AsDateTime(args[0]).Year;case "MONTH":return AsDateTime(args[0]).Month;case "DAY":return AsDateTime(args[0]).Day;
            case "ABS":{if(args[0] is int i){return Math.Abs(i);}if(args[0] is long l){return Math.Abs(l);}if(args[0] is decimal d){return Math.Abs(d);}return Math.Abs(Convert.ToDouble(args[0],CultureInfo.InvariantCulture));}
            case "SIGN":return args[0] is decimal number?Math.Sign(number):Math.Sign((double)ConvertTo(args[0],new("float",typeof(double)),true)!);
            case "ROUND":return Math.Round(Convert.ToDecimal(args[0],CultureInfo.InvariantCulture),Convert.ToInt32(args[1],CultureInfo.InvariantCulture),MidpointRounding.AwayFromZero);
            default:throw new SqlQueryException("Unsupported function: "+name,40515);
        }
    }
}
internal sealed class SqlRowComparer(bool[]?descending=null,SqlType[]?types=null,bool?[]?nullsFirst=null):IComparer<object?[]>{
    private readonly bool[]?descending=descending;
    private readonly SqlType[]?types=types;
    private readonly bool?[]?nullsFirst=nullsFirst;
    public int Compare(object?[]?left,object?[]?right){if(ReferenceEquals(left,right)){return 0;}if(left is null){return -1;}if(right is null){return 1;}for(var i=0;i<Math.Min(left.Length,right.Length);i++){
        if(this.nullsFirst?[i] is bool first&&(left[i] is null)!=(right[i] is null)){
            if((left[i] is null)==first){return -1;}
            return 1;
        }
        SqlType?type=null;if(this.types is not null){type=this.types[i];}var result=SqlValues.CompareValue(left[i],right[i],type);if(result!=0){if(this.descending is not null&&this.descending[i]){return -result;}return result;}}return left.Length.CompareTo(right.Length);}
}


