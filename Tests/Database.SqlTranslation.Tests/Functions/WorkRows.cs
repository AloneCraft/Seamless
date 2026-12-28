using System.Globalization;
using System.Reflection;
using Seamless.Database;
using Seamless.Database.SqlServer.Functions;
using Seamless.Execution;
namespace Database.SqlServer.Functions.Tests;
/// <summary>手続きの中だけの表。表変数(@t)と一時表(#t)の両方に同じ試験を行い、取引の扱いだけを分ける。</summary>
public sealed class WorkRows:IDisposable{
    private const string Collation="SQL_Latin1_General_CP1_CI_AS";
    private readonly string directory=Path.Combine(Path.GetTempPath(),"work-rows-"+Guid.NewGuid().ToString("N"));
    private readonly List<ExecutionScope> scopes=[];
    public void Dispose(){
        foreach(var scope in this.scopes){scope.Dispose();}
        //手続きが終わると、行もキーもファイルが残らない
        Assert.True(!Directory.Exists(this.directory)||!Directory.EnumerateFiles(this.directory,"*",SearchOption.AllDirectories).Any());
        if(Directory.Exists(this.directory)){Directory.Delete(this.directory,true);}
    }
    // DECLARE @t TABLE(Id int NOT NULL PRIMARY KEY,Code varchar(3) NOT NULL UNIQUE,Amount decimal(9,2) NULL,CHECK(Id>=0))
    public readonly record struct Item(int? Id,string? Code,decimal? Amount);
    // CREATE TABLE #n(No 型 IDENTITY(最初の番号,増やす数),V int NOT NULL)
    public readonly record struct Counted(int? No,int? V);
    public readonly record struct Mark(byte[]? Value);
    public readonly record struct Pair(int? A,string? B,byte[]? H,DateTime? At);
    public readonly record struct Day(DateTime? At,DateTime? Exact);
    public readonly record struct Wide(int? A,string? B,DateTime? C,decimal? D,bool? E,Guid? F,double? G,byte[]? H,DateTimeOffset? I,TimeSpan? J,long? K,string? L,short? M,byte? N,float? O,TimeOnly? P);

    /// <summary>作業表が使う分だけの、手続きの窓口。取引の状態を決め、知らせを覚える。</summary>
    public class Window:DispatchProxy{
        internal ExecutionScope Scope=null!;
        internal short State;
        internal decimal? Identity;
        private readonly List<Action> undo=[];
        internal void Rollback(){
            for(var index=this.undo.Count-1;index>=0;index--){this.undo[index]();}
            this.undo.Clear();
            this.State=0;
        }
        protected override object? Invoke(MethodInfo? method,object?[]? arguments){
            switch(method!.Name){
                case "get_WorkScope":return this.Scope;
                case "get_TransactionState":return this.State;
                case "get_TransactionCount":return this.State==0?0:1;
                case "RecordIdentity":this.Identity=(decimal?)arguments![0];return null;
                case "RestoreOnRollback":this.undo.Add((Action)arguments![1]!);return null;
                default:throw new NotSupportedException(method.Name);
            }
        }
    }
    /// <summary>表変数と一時表を、同じ書き方で試すための入口。</summary>
    internal sealed record Table<TRow>(Func<IEnumerable<TRow>> Read,Func<string[],IEnumerable<TRow>,int> Insert,Func<Func<TRow,bool>,Func<TRow,TRow>,int> UpdateWhere,
        Func<Func<TRow,bool>,int> DeleteWhere) where TRow:struct;
    private (IProcedureExecution Sql,Window Window) Open(long memory=256L<<20){
        var sql=DispatchProxy.Create<IProcedureExecution,Window>();
        var window=(Window)(object)sql;
        window.Scope=new(new(){TemporaryDirectory=this.directory,MemoryLimitBytes=memory});
        this.scopes.Add(window.Scope);
        return(sql,window);
    }
    //ファイルへ移った、行の並びと、キーごとの集合の数
    private int Spilled()=>Directory.EnumerateFiles(this.directory,"items.dat",SearchOption.AllDirectories).Count();
    private static Table<TRow> Create<TRow>(bool temporary,IProcedureExecution sql,ResultColumn[] columns,string[][] keys,Func<TRow,bool>[] broken,(string,decimal,decimal)? number=null) where TRow:struct{
        if(temporary){
            var table=new TemporaryTable<TRow>(sql,"#t",columns,keys,broken,number);
            return new(()=>table.Rows,table.Insert,table.UpdateWhere,table.DeleteWhere);
        }
        var variable=new TableVariable<TRow>(sql,"@t",columns,keys,broken,number);
        return new(()=>variable.Rows,variable.Insert,variable.UpdateWhere,variable.DeleteWhere);
    }
    private static readonly ResultColumn[] Columns=[
        ResultColumn.FromSql<int>("Id",false,"int",null,null,null,null),
        ResultColumn.FromSql<string>("Code",false,"varchar",3,null,null,Collation),
        ResultColumn.FromSql<decimal>("Amount",true,"decimal",null,9,2,null)];
    private static Table<Item> Items(bool temporary,IProcedureExecution sql)=>Create<Item>(temporary,sql,Columns,[["Id"],["Code"]],[static row=>row.Id<0]);
    private static readonly string[] All=["Id","Code","Amount"];
    private static int Number(Action action)=>Assert.Throws<SqlFunctionException>(action).Number;
    private static string Text(Table<Item> table)=>string.Join("|",table.Read().Select(static row=>$"{row.Id},{row.Code},{row.Amount?.ToString(CultureInfo.InvariantCulture)}"));

    [Theory,InlineData(false),InlineData(true),Trait("Category","Unit")]public void Insert(bool temporary){
        {
            //後ろの空白だけが長さを超えるときは、切って入る。同じ値の行も、別の行として残る
            var table=Create<Item>(temporary,this.Open().Sql,Columns,[],[]);
            Assert.Equal(2,table.Insert(All,[new(1,"abc  ",null),new(1,"abc",null)]));
            Assert.Equal("1,abc,|1,abc,",Text(table));
        }
        {
            //自分の行を読みながら足しても、足した行は読まない
            var table=Items(temporary,this.Open().Sql);
            table.Insert(All,[new(1,"a",1m),new(2,"b",2m)]);
            Assert.Equal(2,table.Insert(All,table.Read().Select(static row=>new Item(row.Id+10,row.Code+"x",row.Amount))));
            Assert.Equal("1,a,1|2,b,2|11,ax,1|12,bx,2",Text(table));
        }
        {
            //途中の行で失敗すると、1行も入らない。失敗した行のキーも残らない
            var table=Items(temporary,this.Open().Sql);
            table.Insert(All,[new(1,"a",null)]);
            Assert.Equal(2627,Number(()=>table.Insert(All,[new(2,"b",null),new(1,"c",null)])));
            Assert.Equal("1,a,",Text(table));
            Assert.Equal(1,table.Insert(All,[new(2,"b",null)]));
        }
        {
            //1行の中では、NULL、長さ、重なり、検査の順に調べる
            var table=Items(temporary,this.Open().Sql);
            table.Insert(All,[new(0,"a",null)]);
            Assert.Equal(515,Number(()=>table.Insert(All,[new(null,"abcd",null)])));
            Assert.Equal(2628,Number(()=>table.Insert(All,[new(0,"abcd",null)])));
            Assert.Equal(2627,Number(()=>table.Insert(All,[new(-1,"a",null)])));
            Assert.Equal(547,Number(()=>table.Insert(All,[new(-1,"b",null)])));
        }
        {
            //大文字と小文字、後ろの空白の違いは、重なりとみなす。別のキーどうしは比べない
            var table=Items(temporary,this.Open().Sql);
            table.Insert(All,[new(1,"a",null)]);
            var error=Assert.Throws<SqlFunctionException>(()=>table.Insert(All,[new(2,"A ",null)]));
            Assert.Equal(2627,error.Number);
            Assert.Contains("(A )",error.Message);
            Assert.Equal(1,table.Insert(All,[new(2,"1",null)]));
        }
        {
            //2進は、後ろの 0 を除いた中身で比べ、NULL どうしは同じとみなす
            var table=Create<Mark>(temporary,this.Open().Sql,[ResultColumn.FromSql<byte[]>("Value",true,"varbinary",4,null,null,null)],[["Value"]],[]);
            table.Insert(["Value"],[new([1,2]),new(null)]);
            Assert.Equal(2627,Number(()=>table.Insert(["Value"],[new([1,2,0])])));
            Assert.Equal(2627,Number(()=>table.Insert(["Value"],[new(null)])));
            Assert.Equal(2628,Number(()=>table.Insert(["Value"],[new([1,2,3,4,5])])));
            Assert.Equal(1,table.Insert(["Value"],[new([1,2,3,4,0])]));
        }
    }
    [Theory,InlineData(false),InlineData(true),Trait("Category","Unit")]public void UpdateWhere(bool temporary){
        {
            //値は、どれも変える前の行から決まる。キーを入れ替えても重ならない
            var table=Items(temporary,this.Open().Sql);
            table.Insert(All,[new(1,"a",1m),new(2,"b",2m)]);
            Assert.Equal(2,table.UpdateWhere(static _=>true,static row=>row with{Id=3-row.Id,Amount=(decimal?)row.Id}));
            Assert.Equal("2,a,1|1,b,2",Text(table));
            Assert.Equal(2627,Number(()=>table.Insert(All,[new(2,"c",null)])));
        }
        {
            //値の式が同じ表を読んでも、変える前の行を読む
            var table=Items(temporary,this.Open().Sql);
            table.Insert(All,[new(1,"a",1m),new(2,"b",2m)]);
            table.UpdateWhere(static _=>true,row=>row with{Amount=table.Read().Sum(static item=>item.Amount)});
            Assert.Equal("1,a,3|2,b,3",Text(table));
        }
        {
            //失敗すると、1行も変わらない。条件に合わない行は数えない
            var table=Items(temporary,this.Open().Sql);
            table.Insert(All,[new(1,"a",1m),new(2,"b",2m)]);
            Assert.Equal(2627,Number(()=>table.UpdateWhere(static _=>true,static row=>row with{Code="z"})));
            Assert.Equal(547,Number(()=>table.UpdateWhere(static row=>row.Id==2,static row=>row with{Id=-1})));
            Assert.Equal(515,Number(()=>table.UpdateWhere(static row=>row.Id==2,static row=>row with{Code=null})));
            Assert.Equal(2628,Number(()=>table.UpdateWhere(static row=>row.Id==2,static row=>row with{Code="wxyz"})));
            Assert.Equal(0,table.UpdateWhere(static row=>row.Id==9,static row=>row with{Code=null}));
            Assert.Equal("1,a,1|2,b,2",Text(table));
            Assert.Equal(1,table.Insert(All,[new(3,"z",null)]));
        }
        {
            //読んでいる途中で変えても、読んでいる側は始めの行を読み続ける
            var table=Items(temporary,this.Open().Sql);
            table.Insert(All,[new(1,"a",1m),new(2,"b",2m)]);
            var seen=new List<decimal?>();
            foreach(var row in table.Read()){
                seen.Add(row.Amount);
                table.UpdateWhere(static _=>true,static item=>item with{Amount=item.Amount+10});
                table.Insert(All,[new(row.Id+10,"x"+row.Id,null)]);
            }
            Assert.Equal([1m,2m],seen);
            Assert.Equal("1,a,21|2,b,22|11,x1,|12,x2,",Text(table));
        }
    }
    [Theory,InlineData(false),InlineData(true),Trait("Category","Unit")]public void DeleteWhere(bool temporary){
        var table=Items(temporary,this.Open().Sql);
        table.Insert(All,[new(1,"a",1m),new(2,"b",2m),new(3,"c",3m)]);
        Assert.Equal(2,table.DeleteWhere(static row=>row.Id!=2));
        Assert.Equal("2,b,2",Text(table));
        //消した値は、また使える
        Assert.Equal(1,table.Insert(All,[new(1,"a",null)]));
        Assert.Equal(2627,Number(()=>table.Insert(All,[new(2,"d",null)])));
        Assert.Equal(0,table.DeleteWhere(static _=>false));
    }
    [Theory,InlineData(false),InlineData(true),Trait("Category","Unit")]public void Spill(bool temporary){
        //使えるメモリーが少ないと、途中でファイルへ移る。答えは変わらない
        var (sql,window)=this.Open(1<<20);
        var table=Items(temporary,sql);
        const int count=9000;
        Item[] Rows(int start)=>[..Enumerable.Range(start,count).Select(static id=>new Item(id,Code(id),id))];
        static string Code(int id)=>string.Concat((char)('0'+id/900%30),(char)('a'+id/30%30),(char)('0'+id%30));
        Assert.Equal(count,table.Insert(All,Rows(0)));
        Assert.Equal(3,this.Spilled());
        Assert.Equal(count,table.Read().Count());
        Assert.Equal(2627,Number(()=>table.Insert(All,[new(count,"zzz",null),new(5,"yyy",null)])));
        Assert.Equal(count,table.Read().Count());
        Assert.Equal(1,table.Insert(All,[new(count,"zzz",null)]));
        Assert.Equal(1,table.DeleteWhere(static row=>row.Id==count));
        Assert.Equal(2627,Number(()=>table.UpdateWhere(static row=>row.Id==7,static row=>row with{Id=8})));
        Assert.Equal(count,table.UpdateWhere(static _=>true,static row=>row with{Id=count-1-row.Id,Amount=-row.Amount}));
        Assert.Equal(2627,Number(()=>table.Insert(All,[new(0,"zzz",null)])));
        Assert.Equal(Rows(0).Select(static row=>row with{Id=count-1-row.Id,Amount=-row.Amount}),table.Read());
        if(temporary){
            window.State=1;
            table.DeleteWhere(static row=>row.Id<count/2);
            table.UpdateWhere(static row=>row.Id<count-10,static row=>row with{Amount=null});
            table.Insert(All,[new(1,"zzz",null)]);
            window.Rollback();
            Assert.Equal(Rows(0).Select(static row=>row with{Id=count-1-row.Id,Amount=-row.Amount}),table.Read());
            Assert.Equal(2627,Number(()=>table.Insert(All,[new(1,"zzz",null)])));
        }
    }
    [Fact,Trait("Category","Unit")]public void InsertDate(){
        //date の列は時刻を持たない。日付が同じならキーは重なる
        var table=Create<Day>(false,this.Open(1<<20).Sql,[ResultColumn.FromSql<DateOnly>("At",true,"date",null,null,null,null),ResultColumn.FromSql<DateTime>("Exact",true,"datetime2",null,null,7,null)],[["At"]],[]);
        var noon=new DateTime(2026,1,1,12,0,0);
        table.Insert(["At","Exact"],[new(noon,noon)]);
        Assert.Equal([new Day(noon.Date,noon)],table.Read());
        Assert.Equal(2627,Number(()=>table.Insert(["At"],[new(noon.AddHours(1),null)])));
    }
    [Fact,Trait("Category","Unit")]public void SpillKeepsEveryColumn(){
        //8つ以上の列、NULL、2進、時差付きの日時も、ファイルへ移して同じ値で読める
        ResultColumn[] columns=[ResultColumn.FromSql<int>("A",true,"int",null,null,null,null),ResultColumn.FromSql<string>("B",true,"nvarchar",50,null,null,Collation),ResultColumn.FromSql<DateTime>("C",true,"datetime2",null,null,7,null),
            ResultColumn.FromSql<decimal>("D",true,"decimal",null,18,4,null),ResultColumn.FromSql<bool>("E",true,"bit",null,null,null,null),ResultColumn.FromSql<Guid>("F",true,"uniqueidentifier",null,null,null,null),
            ResultColumn.FromSql<double>("G",true,"float",null,null,null,null),ResultColumn.FromSql<byte[]>("H",true,"varbinary",20,null,null,null),ResultColumn.FromSql<DateTimeOffset>("I",true,"datetimeoffset",null,null,7,null),
            ResultColumn.FromSql<TimeSpan>("J",true,"time",null,null,7,null),ResultColumn.FromSql<long>("K",true,"bigint",null,null,null,null),ResultColumn.FromSql<string>("L",true,"varchar",50,null,null,Collation),
            ResultColumn.FromSql<short>("M",true,"smallint",null,null,null,null),ResultColumn.FromSql<byte>("N",true,"tinyint",null,null,null,null),ResultColumn.FromSql<float>("O",true,"real",null,null,null,null),ResultColumn.FromSql<TimeOnly>("P",true,"time",null,null,7,null)];
        var table=Create<Wide>(false,this.Open(1<<20).Sql,columns,[["A","B","H"]],[]);
        Wide Row(int id)=>id%5==0?new Wide() with{A=id}:new(id,"文字"+id,new DateTime(2026,1,1).AddTicks(id),id/10m,id%2==0,new Guid(id,0,0,new byte[8]),id/3.0,BitConverter.GetBytes(id|1<<30),
            new DateTimeOffset(2026,1,1,0,0,0,TimeSpan.FromHours(9)).AddTicks(id),new TimeSpan(id),id*10000000000L,new string('x',id%50),(short)id,(byte)id,id/7f,new TimeOnly(id));
        table.Insert([..columns.Select(static column=>column.Name)],Enumerable.Range(1,6000).Select(Row));
        Assert.Equal(2,this.Spilled());
        var index=0;
        foreach(var row in table.Read()){
            var expected=Row(++index);
            Assert.Equal(expected.H,row.H);
            Assert.Equal(expected with{H=null},row with{H=null});
        }
        Assert.Equal(6000,index);
        Assert.Equal(2627,Number(()=>table.Insert(["A"],[new Wide() with{A=5}])));
    }
    [Theory,InlineData(false,256L<<20),InlineData(false,1<<20),InlineData(true,256L<<20),InlineData(true,1<<20),Trait("Category","Unit")]public void CompositeKeys(bool temporary,long memory){
        //PRIMARY KEY(A) と UNIQUE(B,H,At)。メモリーでもファイルでも、同じ答えになる
        ResultColumn[] columns=[ResultColumn.FromSql<int>("A",true,"int",null,null,null,null),ResultColumn.FromSql<string>("B",true,"varchar",10,null,null,Collation),
            ResultColumn.FromSql<byte[]>("H",true,"varbinary",8,null,null,null),ResultColumn.FromSql<DateOnly>("At",true,"date",null,null,null,null)];
        string[] all=["A","B","H","At"];
        var table=Create<Pair>(temporary,this.Open(memory).Sql,columns,[["A"],["B","H","At"]],[]);
        const int count=6000;
        var day=new DateTime(2026,1,1);
        Pair Row(int id)=>new(id,"k"+id/10,BitConverter.GetBytes(id%10|1<<8),day.AddDays(id%3));
        Assert.Equal(count,table.Insert(all,Enumerable.Range(0,count).Select(Row)));
        Assert.Equal(memory==1<<20?3:0,Directory.Exists(this.directory)?this.Spilled():0);
        void Refused(Pair row)=>Assert.Equal(2627,Number(()=>table.Insert(all,[row])));
        //片方のキーだけが重なっても、入らない。大文字と小文字、後ろの 0、時刻の違いは同じとみなす
        Refused(new(5,"new",null,day));
        Refused(Row(15) with{A=count,B="K1 ",H=[..Row(15).H!,0],At=Row(15).At!.Value.AddHours(5)});
        //列が1つでも違えば、別のキー
        Assert.Equal(1,table.Insert(all,[Row(15) with{A=count,At=day.AddDays(3)}]));
        //NULL どうしは同じ。組の一部が NULL でも同じ
        Assert.Equal(1,table.Insert(all,[new(null,null,null,null)]));
        Refused(new(null,"other",null,null));
        Refused(new(count+1,null,null,null));
        Assert.Equal(1,table.Insert(all,[new(count+1,null,[0],null)]));
        Refused(new(count+2,null,[0,0],null));
        //キーを入れ替える更新は、重ならない。重なる更新は、1行も変えない
        Assert.Equal(2,table.UpdateWhere(static row=>row.A is 1 or 2,static row=>row with{A=3-row.A}));
        Assert.Equal(2627,Number(()=>table.UpdateWhere(static row=>row.A is 1 or 2,static row=>row with{A=1})));
        Assert.Equal(2627,Number(()=>table.UpdateWhere(static row=>row.A==3,row=>Row(4) with{A=3,B="K0"})));
        Assert.Equal(count,table.UpdateWhere(static row=>row.A<count,static row=>row with{A=count-1-row.A}));
        Refused(Row(0) with{A=count+9});
        Refused(new(0,"new",null,day));
        //消したキーは、また使える
        Assert.Equal(1,table.DeleteWhere(static row=>row.A is null));
        Assert.Equal(1,table.Insert(all,[new(null,null,null,null)]));
    }
    [Theory,InlineData(256L<<20),InlineData(1<<20),Trait("Category","Unit")]public void ManyKeyColumns(long memory){
        //8列目から先が違うだけでも別のキー。2進の列は中身で比べる
        ResultColumn Column(string name,string type,int? length=null)=>ResultColumn.FromSql<int>(name,true,type,length,null,null,null);
        ResultColumn[] columns=[Column("A","int"),ResultColumn.FromSql<string>("B",true,"nvarchar",50,null,null,Collation),Column("C","datetime2"),Column("D","decimal"),Column("E","bit"),Column("F","uniqueidentifier"),
            Column("G","float"),Column("H","varbinary",20),Column("I","datetimeoffset"),Column("J","time"),Column("K","bigint"),ResultColumn.FromSql<string>("L",true,"varchar",50,null,null,Collation),
            Column("M","smallint"),Column("N","tinyint"),Column("O","real"),Column("P","time")];
        string[] all=[..columns.Select(static column=>column.Name)];
        var table=Create<Wide>(false,this.Open(memory).Sql,columns,[all],[]);
        var same=new Wide(1,"a",new DateTime(2026,1,1),1.5m,true,Guid.Empty,1.0,[1],null,TimeSpan.Zero,1,"x",1,1,1f,null);
        Assert.Equal(6000,table.Insert(all,Enumerable.Range(0,6000).Select(id=>same with{K=id})));
        Assert.Equal(memory==1<<20?2:0,Directory.Exists(this.directory)?this.Spilled():0);
        Assert.Equal(2627,Number(()=>table.Insert(all,[same with{B="A",H=[1,0],D=1.50m}])));
        Assert.Equal(1,table.Insert(all,[same with{H=[2]}]));
        Assert.Equal(1,table.Insert(all,[same with{P=new TimeOnly(1)}]));
        Assert.Equal(2627,Number(()=>table.Insert(all,[same with{P=new TimeOnly(1)}])));
    }
    public readonly record struct Money(decimal? Price,double? Rate);
    [Theory,InlineData(false,false),InlineData(true,false),InlineData(false,true),InlineData(true,true),Trait("Category","Unit")]public void SpillKeepsForm(bool temporary,bool keyed){
        //数値だけの行は、値のままファイルへ移る。メモリーに収まったときと、桁も負の0も同じに見える
        const int count=20000;
        ResultColumn[] columns=[ResultColumn.FromSql<decimal>("Price",true,"decimal",null,9,2,null),ResultColumn.FromSql<double>("Rate",true,"float",null,null,null,null)];
        string[][] keys=[];
        if(keyed){
            keys=[["Price"]];
        }else{
        }
        var small=Fill(1<<20);
        //キーがなければ、移ったのは行
        var spilled=this.Spilled();
        Assert.True(spilled>0);
        var large=Fill(256L<<20);
        Assert.Equal(spilled,this.Spilled());
        Assert.Contains(large,static text=>text.StartsWith("1.00,",StringComparison.Ordinal));
        Assert.Contains(large,static text=>text.EndsWith(",-0",StringComparison.Ordinal));
        Assert.Equal(large,small);
        string[] Fill(long memory){
            var table=Create<Money>(temporary,this.Open(memory).Sql,columns,keys,[]);
            table.Insert(["Price","Rate"],Enumerable.Range(1,count).Select(static id=>new Money(id+0.00m,-0.0)));
            table.UpdateWhere(static row=>row.Price>count-10,static row=>row with{Rate=0});
            if(keyed){
                Assert.Equal(2627,Number(()=>table.Insert(["Price"],[new(1m,null)])));
            }else{
            }
            return [..table.Read().Select(static row=>row.Price!.Value.ToString(CultureInfo.InvariantCulture)+","+row.Rate!.Value.ToString(CultureInfo.InvariantCulture))];
        }
    }
    [Fact,Trait("Category","Unit")]public void TransactionState(){
        {
            //取り消ししかできない取引の中では、一時表に書けない
            var (sql,window)=this.Open();
            var table=Items(true,sql);
            table.Insert(All,[new(1,"a",null)]);
            window.State=-1;
            Assert.Equal(3930,Number(()=>table.Insert(All,[new(2,"b",null)])));
            Assert.Equal(3930,Number(()=>table.UpdateWhere(static _=>true,static row=>row with{Amount=1m})));
            Assert.Equal(3930,Number(()=>table.DeleteWhere(static _=>true)));
            Assert.Equal("1,a,",Text(table));
        }
        {
            //表変数は取引に入らないので書ける
            var (sql,window)=this.Open();
            window.State=-1;
            Assert.Equal(1,Items(false,sql).Insert(All,[new(1,"a",null)]));
        }
    }
    [Fact,Trait("Category","Unit")]public void Rollback(){
        {
            //取り消すと、一時表の追加・変更・削除は元へ戻り、表変数の行は残る
            var (sql,window)=this.Open();
            var (temporary,variable)=(Items(true,sql),Items(false,sql));
            temporary.Insert(All,[new(1,"a",1m),new(2,"b",2m)]);
            window.State=1;
            temporary.Insert(All,[new(3,"c",3m)]);
            temporary.UpdateWhere(static row=>row.Id==1,static row=>row with{Amount=9m});
            temporary.DeleteWhere(static row=>row.Id==2);
            variable.Insert(All,[new(7,"g",null)]);
            Assert.Equal("1,a,9|3,c,3",Text(temporary));
            window.Rollback();
            Assert.Equal("1,a,1|2,b,2",Text(temporary));
            Assert.Equal("7,g,",Text(variable));
            //戻した後のキーも、戻した行に合う
            Assert.Equal(1,temporary.Insert(All,[new(3,"c",null)]));
            Assert.Equal(2627,Number(()=>temporary.Insert(All,[new(2,"d",null)])));
        }
        {
            //行数が同じまま戻っても、キーは戻した行に合う
            var (sql,window)=this.Open();
            var table=Items(true,sql);
            table.Insert(All,[new(1,"a",null)]);
            window.State=1;
            table.DeleteWhere(static _=>true);
            table.Insert(All,[new(2,"b",null)]);
            window.Rollback();
            Assert.Equal(2627,Number(()=>table.Insert(All,[new(1,"c",null)])));
            Assert.Equal(1,table.Insert(All,[new(2,"b",null)]));
        }
        {
            //取引の中で作った一時表は、取り消すと無くなる
            var (sql,window)=this.Open();
            window.State=1;
            var table=Items(true,sql);
            window.Rollback();
            Assert.Equal(208,Number(()=>table.Insert(All,[new(1,"a",null)])));
            Assert.Equal(208,Number(()=>_=table.Read()));
        }
        {
            //手続きが先に終わっていても、取り消しは失敗しない
            var (sql,window)=this.Open(1<<20);
            var table=Items(true,sql);
            window.State=1;
            table.Insert(All,[new(1,"a",null)]);
            window.Scope.Dispose();
            window.Rollback();
        }
    }
    private static Table<Counted> Numbered(bool temporary,IProcedureExecution sql,decimal start,decimal step,string type="int")=>Create<Counted>(temporary,sql,[
        ResultColumn.FromSql<int>("No",false,type,null,null,null,null),
        ResultColumn.FromSql<int>("V",false,"int",null,null,null,null)],[],[],("No",start,step));
    private static string Numbers(Table<Counted> table)=>string.Join(" ",table.Read().Select(static row=>row.No));
    [Theory,InlineData(false),InlineData(true),Trait("Category","Unit")]public void RecordIdentity(bool temporary){
        {
            //並べた順に番号が付く。0行では、最後に採番した値は変わらない
            var (sql,window)=this.Open();
            var table=Numbered(temporary,sql,10,5);
            table.Insert(["V"],[new(null,1),new(null,2)]);
            table.Insert(["V"],[]);
            Assert.Equal("10 15",Numbers(table));
            Assert.Equal(15,window.Identity);
            //番号の列が無い表へ入れると、0行でも無くなる
            Items(temporary,sql).Insert(All,[]);
            Assert.Null(window.Identity);
        }
        {
            //取り消しても、失敗しても、使った番号は戻らない
            var (sql,window)=this.Open();
            var table=Numbered(temporary,sql,1,1);
            window.State=1;
            table.Insert(["V"],[new(null,1)]);
            window.Rollback();
            Assert.Equal(515,Number(()=>table.Insert(["V"],[new(null,2),new(),new(null,3)])));
            Assert.Equal(1,window.Identity);
            table.Insert(["V"],[new(null,4)]);
            Assert.Equal(temporary?"4":"1 4",Numbers(table));
        }
        {
            //型に入らない番号はエラーになる
            var table=Numbered(temporary,this.Open().Sql,254,1,"tinyint");
            table.Insert(["V"],[new(null,1),new(null,2)]);
            Assert.Equal(8115,Number(()=>table.Insert(["V"],[new(null,3)])));
        }
        {
            //書けないときに書くと 544
            Assert.Equal(544,Number(()=>Numbered(temporary,this.Open().Sql,1,1).Insert(["No","V"],[new(1,1)])));
        }
    }
    [Fact,Trait("Category","Unit")]public void AllowExplicitIdentity(){
        TemporaryTable<Counted> Table(IProcedureExecution sql,decimal start,decimal step)=>new(sql,"#n",[
            ResultColumn.FromSql<int>("No",false,"int",null,null,null,null),
            ResultColumn.FromSql<int>("V",false,"int",null,null,null,null)],[],[],("No",start,step));
        static string Text(TemporaryTable<Counted> table)=>string.Join(" ",table.Rows.AsEnumerable().Select(static row=>row.No));
        {
            //いちばん先の番号より先を書いたときだけ、続きが変わる
            var (sql,window)=this.Open();
            var table=Table(sql,10,5);
            table.AllowExplicitIdentity(true);
            table.Insert(["No","V"],[new(3,1)]);
            Assert.Equal(3,window.Identity);
            table.AllowExplicitIdentity(false);
            table.Insert(["V"],[new(null,2)]);
            table.AllowExplicitIdentity(true);
            table.Insert(["No","V"],[new(12,3),new(7,4)]);
            Assert.Equal(7,window.Identity);
            table.AllowExplicitIdentity(false);
            table.Insert(["V"],[new(null,5)]);
            Assert.Equal("3 10 12 7 17",Text(table));
        }
        {
            //減っていく番号では、小さい方が先になる
            var table=Table(this.Open().Sql,10,-5);
            table.Insert(["V"],[new(null,1)]);
            table.AllowExplicitIdentity(true);
            table.Insert(["No","V"],[new(20,2),new(-20,3)]);
            table.AllowExplicitIdentity(false);
            table.Insert(["V"],[new(null,4)]);
            Assert.Equal("10 20 -20 -25",Text(table));
        }
        {
            //書くときに書かないと 545、番号の列に NULL を書くと 515、番号の列が無いと 8106
            var table=Table(this.Open().Sql,1,1);
            table.AllowExplicitIdentity(true);
            Assert.Equal(545,Number(()=>table.Insert(["V"],[new(null,1)])));
            Assert.Equal(515,Number(()=>table.Insert(["No","V"],[new(null,1)])));
            Assert.Equal(8106,Number(()=>new TemporaryTable<Item>(this.Open().Sql,"#t",Columns,[],[]).AllowExplicitIdentity(true)));
        }
    }
}
