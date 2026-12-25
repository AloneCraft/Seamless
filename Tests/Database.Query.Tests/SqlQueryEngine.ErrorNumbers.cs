using Seamless.Database.Query;
using Seamless.Database.SqlServer.Functions;

namespace Database.Query.Tests;

public sealed partial class SqlQueryEngine{
    /// <summary>関数の中と、表の行を作る途中のエラーを、SQL Server と同じ番号で返す。</summary>
    [Fact]public void CalculationErrorsKeepTheirNumbers(){
        // 日時の範囲外は、どこで投げられたかで見分ける。投げ直すと場所が変わるので、毎回計算して起こす。
        (string Name,Func<object?> Calculate,int Number)[] cases=[
            ("numeric",static ()=>throw new SqlFunctionException("numeric",8115),8115),("tinyint",static ()=>throw new SqlFunctionException("tinyint",220),220),("0で割る",static ()=>throw new DivideByZeroException(),8134),
            ("あふれる",static ()=>throw new OverflowException(),8115),("読めない文字",static ()=>throw new FormatException(),245),("日時",static ()=>DateTime.MaxValue.AddDays(1),517),
            ("ほか",static ()=>throw new InvalidOperationException("other"),50000)
        ];
        foreach(var (name,calculate,number) in cases){
            var engine=new Seamless.Database.Query.SqlQueryEngine(new FailingCatalog(calculate));
            Assert.Equal((name,number),(name,Assert.Throws<SqlQueryException>(()=>engine.Prepare("SELECT dbo.Fail()","Db").Execute().Rows.ToList()).Number));
            if(number==50000){continue;}
            Assert.Equal((name,number),(name,Assert.Throws<SqlQueryException>(()=>engine.Prepare("SELECT Id FROM dbo.Rows","Db").Execute().Rows.ToList()).Number));
        }
    }
    private sealed class FailingCatalog(Func<object?> calculate):ISqlCatalog{
        public long Generation=>1;
        public SqlTable? FindTable(SqlObjectName name)=>name.Name=="Rows"?new(name,[new("Id",SqlType.Int,false,name)],_=>Enumerable.Range(0,1).Select(object?[] (_)=>[calculate()])):null;
        public SqlRoutine? FindRoutine(SqlObjectName name)=>name.Name=="Fail"?new(name,null,new([],SqlType.Int,true,_=>calculate())):null;
    }
}
