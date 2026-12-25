using System.Reflection;
using Seamless.Database;
using Seamless.Database.SqlServer.Functions;
namespace Database.SqlServer.Functions.Tests;
public sealed class WorkTable{
    private const string Collation="SQL_Latin1_General_CP1_CI_AS";
    /// <summary>作業表が使う分だけの、手続きの窓口。取引の状態を決め、知らせを覚える。</summary>
    public class Window:DispatchProxy{
        internal short State;
        internal decimal? Identity;
        private readonly List<Action> undo=[];
        internal static (IProcedureExecution Sql,Window Window) Create(){
            var sql=Create<IProcedureExecution,Window>();
            return(sql,(Window)(object)sql);
        }
        internal void Rollback(){
            for(var index=this.undo.Count-1;index>=0;index--){this.undo[index]();}
            this.undo.Clear();
            this.State=0;
        }
        protected override object? Invoke(MethodInfo? method,object?[]? arguments){
            switch(method!.Name){
                case "get_TransactionState":return this.State;
                case "get_TransactionCount":return this.State==0?0:1;
                case "RecordIdentity":this.Identity=(decimal?)arguments![0];return null;
                case "RestoreOnRollback":this.undo.Add((Action)arguments![1]!);return null;
                default:throw new NotSupportedException(method.Name);
            }
        }
    }
    // DECLARE @t TABLE(Id int NOT NULL PRIMARY KEY,Code varchar(3) NOT NULL UNIQUE,Amount decimal(9,2) NULL,CHECK(Id>=0))
    private static WorkTable<(int? Id,string? Code,decimal? Amount,object Row)> Create(string name="@t",IProcedureExecution? sql=null)=>new(sql??Window.Create().Sql,name,[
        ResultColumn.FromSql<int>("Id",false,"int",null,null,null,null),
        ResultColumn.FromSql<string>("Code",false,"varchar",3,null,null,Collation),
        ResultColumn.FromSql<decimal>("Amount",true,"decimal",null,9,2,null)],
        static row=>((int?)row[0],(string?)row[1],(decimal?)row[2],row),[["Id"],["Code"]],[static row=>row.Id<0]);
    private static readonly string[] All=["Id","Code","Amount"];
    private static int Number(Action action)=>Assert.Throws<SqlFunctionException>(action).Number;
    private static string Text(WorkTable<(int? Id,string? Code,decimal? Amount,object Row)> table)=>
        string.Join("|",table.Rows.OrderBy(static row=>row.Id).Select(static row=>$"{row.Id},{row.Code},{row.Amount?.ToString(System.Globalization.CultureInfo.InvariantCulture)}"));

    [Fact,Trait("Category","Unit")]public void Insert(){
        {
            //書かない列は NULL。後ろの空白だけが長さを超えるときは、切って入る
            var table=Create();
            Assert.Equal(2,table.Insert(["Id","Code"],[[1,"abc  "],[2,"b"]]));
            Assert.Equal("1,abc,|2,b,",Text(table));
        }
        {
            //自分の行を読みながら足しても、足した行は読まない
            var table=Create();
            table.Insert(All,[[1,"a",1m],[2,"b",2m]]);
            Assert.Equal(2,table.Insert(All,table.Rows.Select(static row=>new object?[]{row.Id+10,row.Code+"x",row.Amount})));
            Assert.Equal("1,a,1|2,b,2|11,ax,1|12,bx,2",Text(table));
        }
        {
            //途中の行で失敗すると、1行も入らない
            var table=Create();
            table.Insert(All,[[1,"a",null]]);
            Assert.Equal(2627,Number(()=>table.Insert(All,[[2,"b",null],[1,"c",null]])));
            Assert.Equal("1,a,",Text(table));
        }
        {
            //1行の中では、NULL、長さ、重なり、検査の順に調べる
            var table=Create();
            table.Insert(All,[[0,"a",null]]);
            Assert.Equal(515,Number(()=>table.Insert(All,[[null,"abcd",null]])));
            Assert.Equal(2628,Number(()=>table.Insert(All,[[0,"abcd",null]])));
            Assert.Equal(2627,Number(()=>table.Insert(All,[[-1,"a",null]])));
            Assert.Equal(547,Number(()=>table.Insert(All,[[-1,"b",null]])));
        }
        {
            //大文字と小文字、後ろの空白の違いは、重なりとみなす
            var table=Create();
            table.Insert(All,[[1,"a",null]]);
            Assert.Equal(2627,Number(()=>table.Insert(All,[[2,"A ",null]])));
        }
    }
    [Fact,Trait("Category","Unit")]public void UpdateWhere(){
        {
            //値は、どれも変える前の行から決まる。キーを入れ替えても重ならない
            var table=Create();
            table.Insert(All,[[1,"a",1m],[2,"b",2m]]);
            Assert.Equal(2,table.UpdateWhere(static _=>true,("Id",static row=>3-row.Id),("Amount",static row=>(decimal?)row.Id)));
            Assert.Equal("1,b,2|2,a,1",Text(table));
        }
        {
            //値の式が同じ表を読んでも、変える前の行を読む
            var table=Create();
            table.Insert(All,[[1,"a",1m],[2,"b",2m]]);
            table.UpdateWhere(static _=>true,("Amount",_=>table.Rows.Sum(static row=>row.Amount)));
            Assert.Equal("1,a,3|2,b,3",Text(table));
        }
        {
            //失敗すると、1行も変わらない。条件に合わない行は数えない
            var table=Create();
            table.Insert(All,[[1,"a",1m],[2,"b",2m]]);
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
        table.Insert(All,[[1,"a",1m],[2,"b",2m]]);
        Assert.Equal(1,table.DeleteWhere(static row=>row.Id==1));
        Assert.Equal("2,b,2",Text(table));
        //消した値は、また使える
        Assert.Equal(1,table.Insert(All,[[1,"a",null]]));
    }
    [Fact,Trait("Category","Unit")]public void TransactionState(){
        {
            //取り消ししかできない取引の中では、一時表に書けない
            var (sql,window)=Window.Create();
            var table=Create("#t",sql);
            table.Insert(All,[[1,"a",null]]);
            window.State=-1;
            Assert.Equal(3930,Number(()=>table.Insert(All,[[2,"b",null]])));
            Assert.Equal(3930,Number(()=>table.UpdateWhere(static _=>true,("Amount",static _=>1m))));
            Assert.Equal(3930,Number(()=>table.DeleteWhere(static _=>true)));
            Assert.Equal("1,a,",Text(table));
        }
        {
            //表変数は取引に入らないので書ける
            var (sql,window)=Window.Create();
            window.State=-1;
            var table=Create("@t",sql);
            Assert.Equal(1,table.Insert(All,[[1,"a",null]]));
        }
    }
    [Fact,Trait("Category","Unit")]public void Rollback(){
        {
            //取り消すと、一時表の追加・変更・削除は元へ戻り、表変数の行は残る
            var (sql,window)=Window.Create();
            var temporary=Create("#t",sql);
            var variable=Create("@t",sql);
            temporary.Insert(All,[[1,"a",1m],[2,"b",2m]]);
            window.State=1;
            temporary.Insert(All,[[3,"c",3m]]);
            temporary.UpdateWhere(static row=>row.Id==1,("Amount",static _=>9m));
            temporary.DeleteWhere(static row=>row.Id==2);
            variable.Insert(All,[[7,"g",null]]);
            Assert.Equal("1,a,9|3,c,3",Text(temporary));
            window.Rollback();
            Assert.Equal("1,a,1|2,b,2",Text(temporary));
            Assert.Equal("7,g,",Text(variable));
        }
        {
            //取引の中で作った一時表は、取り消すと無くなる
            var (sql,window)=Window.Create();
            window.State=1;
            var table=Create("#t",sql);
            window.Rollback();
            Assert.Equal(208,Number(()=>table.Insert(All,[[1,"a",null]])));
            Assert.Equal(208,Number(()=>_=table.Rows));
        }
    }
    // CREATE TABLE #n(No 型 IDENTITY(最初の番号,増やす数),V int NOT NULL)
    private static WorkTable<(int? No,int? V,object Row)> Numbered(IProcedureExecution sql,decimal start,decimal step,string type="int")=>new(sql,"#n",[
        ResultColumn.FromSql<int>("No",false,type,null,null,null,null),
        ResultColumn.FromSql<int>("V",false,"int",null,null,null,null)],
        static row=>(Convert.ToInt32(row[0]),(int?)row[1],row),[],[],("No",start,step));
    private static string Numbers(WorkTable<(int? No,int? V,object Row)> table)=>string.Join(" ",table.Rows.OrderBy(static row=>row.V).Select(static row=>row.No));
    [Fact,Trait("Category","Unit")]public void RecordIdentity(){
        {
            //並べた順に番号が付く。0行では、最後に採番した値は変わらない
            var (sql,window)=Window.Create();
            var table=Numbered(sql,10,5);
            table.Insert(["V"],[[1],[2]]);
            table.Insert(["V"],[]);
            Assert.Equal("10 15",Numbers(table));
            Assert.Equal(15,window.Identity);
            //番号の列が無い表へ入れると、0行でも無くなる
            Create("@t",sql).Insert(All,[]);
            Assert.Null(window.Identity);
        }
        {
            //取り消しても、失敗しても、使った番号は戻らない
            var (sql,window)=Window.Create();
            var table=Numbered(sql,1,1);
            window.State=1;
            table.Insert(["V"],[[1]]);
            window.Rollback();
            Assert.Equal(515,Number(()=>table.Insert(["V"],[[2],[null],[3]])));
            Assert.Equal(1,window.Identity);
            table.Insert(["V"],[[4]]);
            Assert.Equal("4",Numbers(table));
        }
        {
            //型に入らない番号はエラーになる
            var table=Numbered(Window.Create().Sql,254,1,"tinyint");
            table.Insert(["V"],[[1],[2]]);
            Assert.Equal(8115,Number(()=>table.Insert(["V"],[[3]])));
        }
    }
    [Fact,Trait("Category","Unit")]public void AllowExplicitIdentity(){
        {
            //いちばん先の番号より先を書いたときだけ、続きが変わる
            var (sql,window)=Window.Create();
            var table=Numbered(sql,10,5);
            table.AllowExplicitIdentity(true);
            table.Insert(["No","V"],[[3,1]]);
            Assert.Equal(3,window.Identity);
            table.AllowExplicitIdentity(false);
            table.Insert(["V"],[[2]]);
            table.AllowExplicitIdentity(true);
            table.Insert(["No","V"],[[12,3],[7,4]]);
            Assert.Equal(7,window.Identity);
            table.AllowExplicitIdentity(false);
            table.Insert(["V"],[[5]]);
            Assert.Equal("3 10 12 7 17",Numbers(table));
        }
        {
            //減っていく番号では、小さい方が先になる
            var table=Numbered(Window.Create().Sql,10,-5);
            table.Insert(["V"],[[1]]);
            table.AllowExplicitIdentity(true);
            table.Insert(["No","V"],[[20,2],[-20,3]]);
            table.AllowExplicitIdentity(false);
            table.Insert(["V"],[[4]]);
            Assert.Equal("10 20 -20 -25",Numbers(table));
        }
        {
            //書けないときに書くと 544、書くときに書かないと 545、番号の列が無いと 8106
            var table=Numbered(Window.Create().Sql,1,1);
            Assert.Equal(544,Number(()=>table.Insert(["No","V"],[[1,1]])));
            table.AllowExplicitIdentity(true);
            Assert.Equal(545,Number(()=>table.Insert(["V"],[[1]])));
            Assert.Equal(515,Number(()=>table.Insert(["No","V"],[[null,1]])));
            Assert.Equal(8106,Number(()=>Create().AllowExplicitIdentity(true)));
        }
    }
}
