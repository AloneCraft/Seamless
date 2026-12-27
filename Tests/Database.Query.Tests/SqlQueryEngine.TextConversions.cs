using Database.Verification.Tests;
using Microsoft.Data.SqlClient;
using Seamless.Database.Query;

namespace Database.Query.Tests;

public sealed partial class SqlQueryEngine{
    // 数・日時・識別子を文字にした答え。値は [ ] で囲み、失敗はエラーの番号で書く。
    private static readonly (string Expression,string Answer)[] textConversions=[
        ("CONVERT(varchar(36),CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier))","[6F9619FF-8B86-D011-B42D-00C04FC964FF]"),
        ("CONVERT(nvarchar(max),CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier))","[6F9619FF-8B86-D011-B42D-00C04FC964FF]"),
        ("CONVERT(char(38),CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier))","[6F9619FF-8B86-D011-B42D-00C04FC964FF  ]"),
        ("CONVERT(nchar(40),CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier))","[6F9619FF-8B86-D011-B42D-00C04FC964FF    ]"),
        ("CONVERT(varchar(35),CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier))","E8170"),
        ("CONVERT(char(8),CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier))","E8170"),
        ("CONVERT(nvarchar(35),CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier))","E8115"),
        ("CONVERT(nchar(8),CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier))","E8115"),
        ("CONVERT(varchar,CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier))","E8170"),
        ("CONVERT(varchar(40),CAST('2004-07-01T15:04:05.123' AS datetime))","[Jul  1 2004  3:04PM]"),
        ("CONVERT(nvarchar(40),CAST('2004-07-01T15:04:05.123' AS datetime))","[Jul  1 2004  3:04PM]"),
        ("CONVERT(char(12),CAST('2004-07-01T15:04:05.123' AS datetime))","[Jul  1 2004 ]"),
        ("CONVERT(nvarchar(6),CAST('2004-07-01T15:04:05.123' AS datetime))","[Jul  1]"),
        ("CONVERT(varchar(40),CAST('2004-07-01T15:04:05' AS smalldatetime))","[Jul  1 2004  3:04PM]"),
        ("CONVERT(nvarchar(40),CAST('2004-07-01T15:04:05' AS smalldatetime))","[Jul  1 2004  3:04PM]"),
        ("CONVERT(char(12),CAST('2004-07-01T15:04:05' AS smalldatetime))","[Jul  1 2004 ]"),
        ("CONVERT(nvarchar(6),CAST('2004-07-01T15:04:05' AS smalldatetime))","[Jul  1]"),
        ("CONVERT(varchar(40),CAST('2004-07-01T15:04:05.1234567' AS datetime2(7)))","[2004-07-01 15:04:05.1234567]"),
        ("CONVERT(nvarchar(40),CAST('2004-07-01T15:04:05.1234567' AS datetime2(7)))","[2004-07-01 15:04:05.1234567]"),
        ("CONVERT(char(12),CAST('2004-07-01T15:04:05.1234567' AS datetime2(7)))","[2004-07-01 1]"),
        ("CONVERT(nvarchar(6),CAST('2004-07-01T15:04:05.1234567' AS datetime2(7)))","[2004-0]"),
        ("CONVERT(varchar(40),CAST('2004-07-01T15:04:05.12' AS datetime2(3)))","[2004-07-01 15:04:05.120]"),
        ("CONVERT(nvarchar(40),CAST('2004-07-01T15:04:05.12' AS datetime2(3)))","[2004-07-01 15:04:05.120]"),
        ("CONVERT(char(12),CAST('2004-07-01T15:04:05.12' AS datetime2(3)))","[2004-07-01 1]"),
        ("CONVERT(nvarchar(6),CAST('2004-07-01T15:04:05.12' AS datetime2(3)))","[2004-0]"),
        ("CONVERT(varchar(40),CAST('2004-07-01' AS date))","[2004-07-01]"),
        ("CONVERT(nvarchar(40),CAST('2004-07-01' AS date))","[2004-07-01]"),
        ("CONVERT(char(12),CAST('2004-07-01' AS date))","[2004-07-01  ]"),
        ("CONVERT(nvarchar(6),CAST('2004-07-01' AS date))","[2004-0]"),
        ("CONVERT(varchar(40),CAST('15:04:05.12' AS time(3)))","[15:04:05.120]"),
        ("CONVERT(nvarchar(40),CAST('15:04:05.12' AS time(3)))","[15:04:05.120]"),
        ("CONVERT(char(12),CAST('15:04:05.12' AS time(3)))","[15:04:05.120]"),
        ("CONVERT(nvarchar(6),CAST('15:04:05.12' AS time(3)))","[15:04:]"),
        ("CONVERT(varchar(20),CAST(1234.5678 AS money))","[1234.57]"),
        ("CONVERT(nvarchar(max),CAST(1234.5678 AS money))","[1234.57]"),
        ("CONVERT(char(12),CAST(1234.5678 AS money))","[     1234.57]"),
        ("CONVERT(nchar(12),CAST(1234.5678 AS money))","[     1234.57]"),
        ("CONVERT(varchar(3),CAST(1234.5678 AS money))","E234"),
        ("CONVERT(nvarchar(3),CAST(1234.5678 AS money))","E234"),
        ("CONVERT(varchar(20),CAST(-0.5 AS smallmoney))","[-0.50]"),
        ("CONVERT(nvarchar(max),CAST(-0.5 AS smallmoney))","[-0.50]"),
        ("CONVERT(char(12),CAST(-0.5 AS smallmoney))","[       -0.50]"),
        ("CONVERT(nchar(12),CAST(-0.5 AS smallmoney))","[       -0.50]"),
        ("CONVERT(varchar(3),CAST(-0.5 AS smallmoney))","E292"),
        ("CONVERT(nvarchar(3),CAST(-0.5 AS smallmoney))","E292"),
        ("CONVERT(varchar(20),CAST(-0.5 AS decimal(10,3)))","[-0.500]"),
        ("CONVERT(nvarchar(max),CAST(-0.5 AS decimal(10,3)))","[-0.500]"),
        ("CONVERT(char(12),CAST(-0.5 AS decimal(10,3)))","[-0.500      ]"),
        ("CONVERT(varchar(1),CAST(-0.5 AS decimal(10,3)))","E8115"),
        ("CONVERT(nvarchar(1),CAST(-0.5 AS decimal(10,3)))","E8115"),
        ("CONVERT(varchar(20),CAST(12 AS decimal(9,0)))","[12]"),
        ("CONVERT(nvarchar(max),CAST(12 AS decimal(9,0)))","[12]"),
        ("CONVERT(char(12),CAST(12 AS decimal(9,0)))","[12          ]"),
        ("CONVERT(varchar(1),CAST(12 AS decimal(9,0)))","E8115"),
        ("CONVERT(nvarchar(1),CAST(12 AS decimal(9,0)))","E8115"),
        ("CONVERT(varchar(20),CAST(1.50 AS numeric(5,2))*CAST(2 AS int))","[3.00]"),
        ("CONVERT(nvarchar(max),CAST(1.50 AS numeric(5,2))*CAST(2 AS int))","[3.00]"),
        ("CONVERT(char(12),CAST(1.50 AS numeric(5,2))*CAST(2 AS int))","[3.00        ]"),
        ("CONVERT(varchar(1),CAST(1.50 AS numeric(5,2))*CAST(2 AS int))","E8115"),
        ("CONVERT(nvarchar(1),CAST(1.50 AS numeric(5,2))*CAST(2 AS int))","E8115"),
        ("CONVERT(varchar(30),CAST(1234567.0 AS float))","[1.23457e+006]"),
        ("CONVERT(nvarchar(max),CAST(1234567.0 AS float))","[1.23457e+006]"),
        ("CONVERT(char(14),CAST(1234567.0 AS float))","[1.23457e+006  ]"),
        ("CONVERT(varchar(3),CAST(1234567.0 AS float))","E232"),
        ("CONVERT(nvarchar(3),CAST(1234567.0 AS float))","E8115"),
        ("CONVERT(varchar(30),CAST(0.00001234 AS float))","[1.234e-005]"),
        ("CONVERT(nvarchar(max),CAST(0.00001234 AS float))","[1.234e-005]"),
        ("CONVERT(char(14),CAST(0.00001234 AS float))","[1.234e-005    ]"),
        ("CONVERT(varchar(3),CAST(0.00001234 AS float))","E232"),
        ("CONVERT(nvarchar(3),CAST(0.00001234 AS float))","E8115"),
        ("CONVERT(varchar(30),CAST(0.1 AS real))","[0.1]"),
        ("CONVERT(nvarchar(max),CAST(0.1 AS real))","[0.1]"),
        ("CONVERT(char(14),CAST(0.1 AS real))","[0.1           ]"),
        ("CONVERT(varchar(3),CAST(0.1 AS real))","[0.1]"),
        ("CONVERT(nvarchar(3),CAST(0.1 AS real))","[0.1]"),
        ("CONCAT(CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier),N'|',CAST('2004-07-01T15:04:05.123' AS datetime))","[6F9619FF-8B86-D011-B42D-00C04FC964FF|Jul  1 2004  3:04PM]"),
        ("CONCAT(CAST(1234.5678 AS money),N'|',CAST(1234567.0 AS float))","[1234.57|1.23457e+006]"),
        ("CONCAT(CAST(-0.5 AS decimal(10,3)),N'|',CAST('2004-07-01' AS date))","[-0.500|2004-07-01]"),
        ("CONCAT(CAST('2004-07-01T15:04:05.1234567' AS datetime2(7)),N'|',CAST('2004-07-01T15:04:05' AS smalldatetime))","[2004-07-01 15:04:05.1234567|Jul  1 2004  3:04PM]"),
        ("CONCAT(CAST(0.1 AS real),N'|',CAST('15:04:05.12' AS time(3)))","[0.1|15:04:05.120]"),
        ("CONCAT(CAST(-0.5 AS smallmoney),N'|',CAST(1 AS bit))","[-0.50|1]"),
        ("LEFT(CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier),8)","[6F9619FF]"),
        ("RIGHT(CAST('2004-07-01T15:04:05.123' AS datetime),7)","[ 3:04PM]"),
        ("LEN(CAST(1234.5678 AS money))","[7]"),
        ("REPLACE(CAST(1234567.0 AS float),N'e',N'E')","[1.23457E+006]"),
        ("UPPER(CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier))","[6F9619FF-8B86-D011-B42D-00C04FC964FF]"),
        ("LOWER(CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier))","[6f9619ff-8b86-d011-b42d-00c04fc964ff]"),
        ("REVERSE(CAST(-0.5 AS decimal(10,3)))","[005.0-]"),
        ("CHARINDEX(N'Jul',CAST('2004-07-01T15:04:05.123' AS datetime))","[1]"),
        ("LTRIM(CAST('2004-07-01T15:04:05.1234567' AS datetime2(7)))","[2004-07-01 15:04:05.1234567]"),
        ("CAST(CAST('2004-07-01T15:04:05.123' AS datetime) AS nvarchar(30))+N'!'","[Jul  1 2004  3:04PM!]")
    ];
    [Fact]
    public void NumbersDatesAndIdentifiersBecomeTheTextOfSqlServer(){
        var engine=new Seamless.Database.Query.SqlQueryEngine(new SemanticCatalog());
        var failures=textConversions.Select(item=>(item.Expression,item.Answer,Actual:Answer(item.Expression))).Where(static item=>item.Answer!=item.Actual)
            .Select(static item=>$"{item.Expression}: {item.Answer} のはずが {item.Actual}").ToList();
        Assert.True(failures.Count==0,string.Join("\n",failures));

        string Answer(string expression){
            try{return "["+Convert.ToString(Assert.Single(engine.Prepare("SELECT "+expression,"Original DB").Execute().Rows)[0],System.Globalization.CultureInfo.InvariantCulture)+"]";}
            catch(SqlQueryException error){return "E"+error.Number;}
        }
    }
    [SqlServerFact,Trait("Category","SqlServer")]
    public void TextConversionAnswersComeFromSqlServer(){
        using var connection=new SqlConnection(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION"));
        connection.Open();
        using(var language=new SqlCommand("SET LANGUAGE us_english;",connection)){language.ExecuteNonQuery();}
        foreach(var (expression,answer) in textConversions){
            string actual;
            using var command=new SqlCommand("SELECT "+expression,connection);
            try{actual="["+command.ExecuteScalar()+"]";}catch(SqlException error){actual="E"+error.Number;}
            Assert.True(answer==actual,$"{expression}: {answer} のはずが {actual}");
        }
    }
}
