using Seamless.Database;
using Seamless.Database.SqlServer.Functions;
namespace Database.SqlServer.Functions.Tests;
public sealed class WorkTable{
    private const string Collation="SQL_Latin1_General_CP1_CI_AS";
    // DECLARE @t TABLE(Id int NOT NULL PRIMARY KEY,Code varchar(3) NOT NULL UNIQUE,Amount decimal(9,2) NULL,CHECK(Id>=0))
    private static WorkTable<(int? Id,string? Code,decimal? Amount)> Create(Func<short>? state=null)=>new("@t",[
        ResultColumn.FromSql<int>("Id",false,"int",null,null,null,null),
        ResultColumn.FromSql<string>("Code",false,"varchar",3,null,null,Collation),
        ResultColumn.FromSql<decimal>("Amount",true,"decimal",null,9,2,null)],
        [["Id"],["Code"]],[static row=>row.Id<0],state);
    private static readonly string[] All=["Id","Code","Amount"];
    private static (int?,string?,decimal?) Row(int? id,string? code,decimal? amount)=>(id,code,amount);
    private static int Number(Action action)=>Assert.Throws<SqlFunctionException>(action).Number;
    private static string Text(WorkTable<(int? Id,string? Code,decimal? Amount)> table)=>
        string.Join("|",table.Rows.OrderBy(static row=>row.Id).Select(static row=>$"{row.Id},{row.Code},{row.Amount?.ToString(System.Globalization.CultureInfo.InvariantCulture)}"));

    [Fact,Trait("Category","Unit")]public void Insert(){
        {
            //書かない列は NULL。後ろの空白だけが長さを超えるときは、切って入る
            var table=Create();
            Assert.Equal(2,table.Insert(["Id","Code"],[(1,"abc  "),(2,"b")]));
            Assert.Equal("1,abc,|2,b,",Text(table));
        }
        {
            //自分の行を読みながら足しても、足した行は読まない
            var table=Create();
            table.Insert(All,[Row(1,"a",1m),Row(2,"b",2m)]);
            Assert.Equal(2,table.Insert(All,table.Rows.Select(static row=>(row.Id+10,row.Code+"x",row.Amount))));
            Assert.Equal("1,a,1|2,b,2|11,ax,1|12,bx,2",Text(table));
        }
        {
            //途中の行で失敗すると、1行も入らない
            var table=Create();
            table.Insert(All,[Row(1,"a",null)]);
            Assert.Equal(2627,Number(()=>table.Insert(All,[Row(2,"b",null),Row(1,"c",null)])));
            Assert.Equal("1,a,",Text(table));
        }
        {
            //1行の中では、NULL、長さ、重なり、検査の順に調べる
            var table=Create();
            table.Insert(All,[Row(0,"a",null)]);
            Assert.Equal(515,Number(()=>table.Insert(All,[Row(null,"abcd",null)])));
            Assert.Equal(2628,Number(()=>table.Insert(All,[Row(0,"abcd",null)])));
            Assert.Equal(2627,Number(()=>table.Insert(All,[Row(-1,"a",null)])));
            Assert.Equal(547,Number(()=>table.Insert(All,[Row(-1,"b",null)])));
        }
        {
            //大文字と小文字、後ろの空白の違いは、重なりとみなす
            var table=Create();
            table.Insert(All,[Row(1,"a",null)]);
            Assert.Equal(2627,Number(()=>table.Insert(All,[Row(2,"A ",null)])));
        }
    }
    [Fact,Trait("Category","Unit")]public void UpdateWhere(){
        {
            //値は、どれも変える前の行から決まる。キーを入れ替えても重ならない
            var table=Create();
            table.Insert(All,[Row(1,"a",1m),Row(2,"b",2m)]);
            Assert.Equal(2,table.UpdateWhere(static _=>true,("Id",static row=>3-row.Id),("Amount",static row=>(decimal?)row.Id)));
            Assert.Equal("1,b,2|2,a,1",Text(table));
        }
        {
            //値の式が同じ表を読んでも、変える前の行を読む
            var table=Create();
            table.Insert(All,[Row(1,"a",1m),Row(2,"b",2m)]);
            table.UpdateWhere(static _=>true,("Amount",_=>table.Rows.Sum(static row=>row.Amount)));
            Assert.Equal("1,a,3|2,b,3",Text(table));
        }
        {
            //失敗すると、1行も変わらない。条件に合わない行は数えない
            var table=Create();
            table.Insert(All,[Row(1,"a",1m),Row(2,"b",2m)]);
            Assert.Equal(2627,Number(()=>table.UpdateWhere(static _=>true,("Code",static _=>"z"))));
            Assert.Equal(547,Number(()=>table.UpdateWhere(static row=>row.Id==2,("Id",static _=>-1))));
            Assert.Equal(515,Number(()=>table.UpdateWhere(static row=>row.Id==2,("Code",static _=>null))));
            Assert.Equal(2628,Number(()=>table.UpdateWhere(static row=>row.Id==2,("Code",static _=>"wxyz"))));
            Assert.Equal(0,table.UpdateWhere(static row=>row.Id==9,("Code",static _=>null)));
            Assert.Equal("1,a,1|2,b,2",Text(table));
        }
    }
    [Fact,Trait("Category","Unit")]public void DeleteWhere(){
        var table=Create();
        table.Insert(All,[Row(1,"a",1m),Row(2,"b",2m)]);
        Assert.Equal(1,table.DeleteWhere(static row=>row.Id==1));
        Assert.Equal("2,b,2",Text(table));
        //消した値は、また使える
        Assert.Equal(1,table.Insert(All,[Row(1,"a",null)]));
    }
    [Fact,Trait("Category","Unit")]public void TransactionState(){
        //取り消ししかできない取引の中では、一時表に書けない
        short state=1;
        var table=Create(()=>state);
        table.Insert(All,[Row(1,"a",null)]);
        state=-1;
        Assert.Equal(3930,Number(()=>table.Insert(All,[Row(2,"b",null)])));
        Assert.Equal(3930,Number(()=>table.UpdateWhere(static _=>true,("Amount",static _=>1m))));
        Assert.Equal(3930,Number(()=>table.DeleteWhere(static _=>true)));
        Assert.Equal("1,a,",Text(table));
    }
}
