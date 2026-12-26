using System.Globalization;
using Seamless.Database.SqlServer.Functions;
using F=Seamless.Database.SqlServer.Functions.ConversionFunctions;
using static Database.SqlServer.Functions.Tests.SqlServerOracle;
namespace Database.SqlServer.Functions.Tests;
public sealed class ConversionFunctions{
    private static DateTime D(string text)=>DateTime.Parse(text,CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind);
    private static (string,Func<object?>) Style(int style,string text,SqlTemporalType type,string sqlType,byte scale=7)=>
        ($"CONVERT(varchar(40),CAST('{text}' AS {sqlType}),{style})",()=>F.DateTimeToString(D(text),type,style,scale));
    /// <summary>文字から time への変換が、どの書式の番号でも、本物と同じ答えかエラーになること。</summary>
    [SqlServerFact,Trait("Category","SqlServer")]public void TimesWithStylesMatchSqlServer(){
        string[] texts=["12:34","1:02:03.1234567 PM","25:00","","2024-02-29","2024 - 2 - 29 1:02","2024/02/29 3PM","2/29/2024","29.02.2024 12:34:56:789","02/29/24","29-2-24 1:02","24/2/29","1/2/3","13/13/2024",
            "2024/2","20240229 1:02","240229","0229","2024-2-29T12:34:56.5","2024-02-29 T12:34:56Z","2024-2-29+09:00","2024-02-29 +09:00","02-29-2024T12:34:56","2024/02/29Z","1/2/3/4 1:02",
            "29 Feb 24","Feb 29, 24 1PM","29-Feb-2024","2024/February/29","2024 29 feb","29 24 Feb","29 23 Feb","Feb 2024","2024 Feb 1:02","Feb,29 2024","Feb 30 2024","Feb 30","Feb 30 1:02","Sept 1 2024","noon"];
        int[] styles=[0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,20,21,22,23,24,25,100,101,102,103,104,105,106,107,108,109,110,111,112,113,114,120,121,126,127];
        Check([..styles.SelectMany(style=>texts.Select(text=>($"CONVERT(varchar(20),CONVERT(time(7),N'{text}',{style}))",(Func<object?>)(()=>F.StringToTime(text,7,style)?.ToString("HH:mm:ss.fffffff",CultureInfo.InvariantCulture))))),
            ..new[]{-1,15,19,26,99,115,125,128,132}.Select(static style=>($"CONVERT(time,'12:34',{style})",(Func<object?>)(()=>F.StringToTime("12:34",7,style))))]);
    }
    [SqlServerFact,Trait("Category","SqlServer")]public void MatchesSqlServer(){
        var styles=new[]{0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,20,21,22,23,24,25,100,101,102,103,104,105,106,107,108,109,110,111,112,113,114,120,121,126,127};
        var cases=new List<(string,Func<object?>)>();
        foreach(var style in styles){
            cases.Add(Style(style,"2004-07-01T15:04:05.123",SqlTemporalType.DateTime,"datetime"));
            cases.Add(Style(style,"2004-07-01T00:00:00",SqlTemporalType.DateTime,"datetime"));
            if(style!=24&&style!=8&&style!=108){cases.Add(Style(style,"2004-07-01",SqlTemporalType.Date,"date"));}
        }
        foreach(var style in new[]{0,100,9,109,13,113,20,21,23,120,121,126,127}){
            cases.Add(Style(style,"2004-07-01T15:04:05.1234567",SqlTemporalType.DateTime2,"datetime2(7)"));
            cases.Add(Style(style,"2004-07-01T15:04:05.12",SqlTemporalType.DateTime2,"datetime2(3)",3));
        }
        cases.AddRange([
            ("CONVERT(datetime,'99991231',112)",()=>SqlTemporal.ToDateTime(F.StringToDateTime(Session,"99991231",112))),
            ("CONVERT(datetime,'20030701',112)",()=>SqlTemporal.ToDateTime(F.StringToDateTime(Session,"20030701",112))),
            ("CONVERT(datetime,'2004-07-01')",()=>SqlTemporal.ToDateTime(F.StringToDateTime(Session,"2004-07-01"))),
            ("CONVERT(datetime,'07/01/2004')",()=>SqlTemporal.ToDateTime(F.StringToDateTime(Session,"07/01/2004"))),
            ("CONVERT(datetime,'Jul 1 2004 3:04PM')",()=>SqlTemporal.ToDateTime(F.StringToDateTime(Session,"Jul 1 2004 3:04PM"))),
            ("CONVERT(datetime,'not a date')",()=>SqlTemporal.ToDateTime(F.StringToDateTime(Session,"not a date"))),
            ("CONVERT(datetime,'01/07/2004',103)",()=>SqlTemporal.ToDateTime(F.StringToDateTime(Session,"01/07/2004",103))),
            ("CONVERT(varchar(30),CAST(1234567.0 AS float))",()=>F.FloatToString(1234567.0)),
            ("CONVERT(varchar(30),CAST(123.456 AS float))",()=>F.FloatToString(123.456)),
            ("CONVERT(varchar(30),CAST(0.0001234 AS float))",()=>F.FloatToString(0.0001234)),
            ("CONVERT(varchar(30),CAST(0.00001234 AS float))",()=>F.FloatToString(0.00001234)),
            ("CONVERT(varchar(30),CAST(123456.7 AS float))",()=>F.FloatToString(123456.7)),
            ("CONVERT(varchar(30),CAST(1234.5678 AS float),1)",()=>F.FloatToString(1234.5678,1)),
            ("CONVERT(varchar(30),CAST(1234.5678 AS float),2)",()=>F.FloatToString(1234.5678,2)),
            ("CONVERT(varchar(30),CAST(1234.5678 AS money))",()=>F.MoneyToString(1234.5678m)),
            ("CONVERT(varchar(30),CAST(1234567.5 AS money),1)",()=>F.MoneyToString(1234567.5m,1)),
            ("CONVERT(varchar(30),CAST(1234.5 AS money),2)",()=>F.MoneyToString(1234.5m,2)),
            ("CONVERT(money,NULL)",()=>F.ToMoney(null,false)),
            ("CONVERT(money,1.23455)",()=>F.ToMoney(1.23455m,false)),
            ("CONVERT(money,-1.23455)",()=>F.ToMoney(-1.23455m,false)),
            ("CONVERT(money,922337203685477.58074)",()=>F.ToMoney(922337203685477.58074m,false)),
            ("CONVERT(money,922337203685477.58075)",()=>F.ToMoney(922337203685477.58075m,false)),
            ("CONVERT(money,-922337203685477.58084)",()=>F.ToMoney(-922337203685477.58084m,false)),
            ("CONVERT(smallmoney,214748.36475)",()=>F.ToMoney(214748.36475m,true)),
            ("CONVERT(smallmoney,-214748.36484)",()=>F.ToMoney(-214748.36484m,true)),
            ("CONVERT(varchar(30),CAST(1.5 AS decimal(10,3)))",()=>F.DecimalToString(1.5m,3)),
            ("CONVERT(varchar(30),CAST(-0.5 AS decimal(10,2)))",()=>F.DecimalToString(-0.5m,2)),
            ("CONVERT(varchar(30),CAST(1 AS bit))",()=>F.BitToString(true)),
            ("CONVERT(int,' 42 ')",()=>F.StringToInt32(" 42 ")),
            ("CONVERT(int,'4.2')",()=>F.StringToInt32("4.2")),
            ("CONVERT(int,'')",()=>F.StringToInt32("")),
            ("CONVERT(int,'3000000000')",()=>F.StringToInt32("3000000000")),
            ("CONVERT(decimal(10,2),'1.235')",()=>F.StringToDecimal("1.235",2)),
            ("CONVERT(bit,'true')",()=>F.StringToBit("true")),
            ("CONVERT(bit,'5')",()=>F.StringToBit("5")),
            ("CONVERT(uniqueidentifier,'x')",()=>F.StringToGuid("x"))
        ]);
        cases.AddRange([
            ("CONVERT(varchar(30),CAST('2004-07-01' AS date),108)",()=>F.DateTimeToString(D("2004-07-01"),SqlTemporalType.Date,108)),
            ("CONVERT(varchar(3),CAST(12345 AS bigint))",()=>F.IntegerToString(12345L,3)),
            ("CONVERT(varchar(3),12345)",()=>F.IntegerToString(12345,3))
        ]);
        foreach(var text in new[]{""," ","-","+","+5","- 5"," -5 ","5-","1.5","\t5","99999999999999999999","-99999999999999999999","1 1"}){
            cases.Add(($"CONVERT(int,'{text}')",()=>F.StringToInt32(text)));
        }
        foreach(var text in new[]{"9223372036854775807","9223372036854775808","-9223372036854775808","99999999999999999999","99999999999999999999999999999999999999999999","- 5",""}){
            cases.Add(($"CONVERT(bigint,'{text}')",()=>F.StringToInt64(text)));
        }
        foreach(var text in new[]{""," ","-","+",".","-.","- 5","+5",".5","5."," 5 ","-1.235","1e3","1,000","$5","\t5","1..2","99999999999999999999999999999999999999999999"}){
            cases.Add(($"CONVERT(decimal(20,2),'{text}')",()=>SqlArithmetic.Fit(F.StringToDecimal(text,2),20,2)));
        }
        foreach(var text in new[]{""," ","1e3","1d3","1D-3",".5","5.","+1","+.5E-2","  1.5  ","\t1","1e","e",".","-","- 1","1,000","Infinity","NaN","1e400","1e-400"}){
            cases.Add(($"CONVERT(float,'{text}')",()=>F.StringToDouble(text)));
        }
        foreach(var text in new[]{""," ","-","+","00"," true ","2","-1","- 1","99999999999999999999","0.5","1.0","1e0","yes","1 1","\t1"}){
            cases.Add(($"CONVERT(bit,'{text}')",()=>F.StringToBit(text)));
        }
        const string guid="6F9619FF-8B86-D011-B42D-00C04FC964FF";
        foreach(var text in new[]{guid,guid+"xyz",guid+" ",guid+"}","{"+guid+"}","{"+guid+"}x"," "+guid,"{"+guid,guid.Replace("-","",StringComparison.Ordinal),""}){
            cases.Add(($"CONVERT(uniqueidentifier,'{text}')",()=>F.StringToGuid(text)));
        }
        foreach(var text in new[]{"12:30","12:30:15.123","12:30 PM","1:30PM","1:30:05PM","1:30:05.5 PM","1 PM","2020","1230","200101","490101","500101","2020-1-5","2020/1/5","2020.1.5","2020-1-5 1:02:03","2020/1/5 13:02","1/5/2020","Jan 5 2020","5 Jan 2020","12","abc",""}){
            cases.Add(($"CONVERT(datetime2(7),'{text}')",()=>SqlTemporal.ToDateTime2(F.StringToDateTime(Session,text),7)));
        }
        // datetime と smalldatetime は、存在しない日時と読めない文字とで、エラーの番号が違う。
        foreach(var text in new[]{"2020-13-45","abc","","2020-02-30","1700-01-01","2020-01-01 25:00","12:61","2020-01-01T10:00:00.1234","20201345","99999999","2020-01-01 10:00:00.123",
            "13/45/2020","2020-1-32","Jan 32 2020","0001-01-01","2080-01-01","1899-12-31","2020-00-10","20200230","2020-01-01x","10:30"}){
            cases.Add(($"CONVERT(datetime,'{text}')",()=>SqlTemporal.ToDateTime(F.StringToDateTime(Session,text,0,SqlTemporalType.DateTime))));
            cases.Add(($"CONVERT(smalldatetime,'{text}')",()=>SqlTemporal.ToSmallDateTime(F.StringToDateTime(Session,text,0,SqlTemporalType.SmallDateTime))));
        }
        foreach(var number in new[]{1.005,2.675,0.1,-1.00115,1.00015,123456789.12345,1e-10,0,-0.5,0.00005}){
            var literal=number.ToString("E17",CultureInfo.InvariantCulture);
            cases.Add(($"CONVERT(decimal(38,20),CAST({literal} AS float))",()=>SqlArithmetic.Fit(F.ToDecimal(number),38,20)));
            cases.Add(($"CONVERT(decimal(20,2),CAST({literal} AS float))",()=>SqlArithmetic.Fit(F.ToDecimal(number),20,2)));
            cases.Add(($"CONVERT(money,CAST({literal} AS float))",()=>F.ToMoney(F.ToDecimal(number),false)));
        }
        Check([..cases]);
    }
}
