using Seamless.Database.Query;
using Seamless.Database.SqlServer.Functions;

namespace Database.Query.Tests;

public sealed partial class SqlQueryEngine{
    /// <summary>関数の中と、表の行を作る途中のエラーを、SQL Server と同じ番号で返す。</summary>
    [Fact]public void CalculationErrorsKeepTheirNumbers(){
        (Exception Error,int Number)[] cases=[
            (new SqlFunctionException("numeric",8115),8115),(new SqlFunctionException("tinyint",220),220),(new DivideByZeroException(),8134),
            (new OverflowException(),8115),(new FormatException(),245),(Assert.Throws<ArgumentOutOfRangeException>(()=>{_=DateTime.MaxValue.AddDays(1);}),517),
            (new InvalidOperationException("other"),50000)
        ];
        foreach(var (error,number) in cases){
            var engine=new Seamless.Database.Query.SqlQueryEngine(new FailingCatalog(error));
            Assert.Equal((error,number),(error,Assert.Throws<SqlQueryException>(()=>engine.Prepare("SELECT dbo.Fail()","Db").Execute().Rows.ToList()).Number));
            if(number==50000){continue;}
            Assert.Equal((error,number),(error,Assert.Throws<SqlQueryException>(()=>engine.Prepare("SELECT Id FROM dbo.Rows","Db").Execute().Rows.ToList()).Number));
        }
    }
    private sealed class FailingCatalog(Exception error):ISqlCatalog{
        public long Generation=>1;
        public SqlTable? FindTable(SqlObjectName name)=>name.Name=="Rows"?new(name,[new("Id",SqlType.Int,false,name)],_=>Enumerable.Range(0,1).Select(object?[] (_)=>throw error)):null;
        public SqlRoutine? FindRoutine(SqlObjectName name)=>name.Name=="Fail"?new(name,null,new([],SqlType.Int,true,_=>throw error)):null;
    }
}
