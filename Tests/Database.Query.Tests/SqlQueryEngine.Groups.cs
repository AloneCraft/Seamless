using Seamless.Execution;
using Seamless.Database;
using Seamless.Database.Query;
namespace Database.Query.Tests;
/// <summary>行を持たずに集計しても、メモリに入ってもあふれても、キーの順番・値・例外の出方が変わらないこと。</summary>
public sealed partial class SqlQueryEngine{
    private sealed class GroupCatalog(object?[][] rows):ISqlCatalog{
        public long Generation=>1;
        public SqlTable? FindTable(SqlObjectName name)=>new(name,[
            new("Id",SqlType.Int,false,name,0),
            new("Number",SqlType.Int,true,name,1),
            new("Name",new("nvarchar",typeof(string),40){Collation="SQL_Latin1_General_CP1_CI_AS"},true,name,2),
            new("Amount",new("decimal",typeof(decimal),null,12,2),true,name,3),
            new("Score",new("float",typeof(double)),true,name,4),
            new("Long",SqlType.String,true,name,5),
        ],_=>rows);
    }
    private static object?[][] GroupInput(int keys){
        var random=new Random(keys);
        return Enumerable.Range(0,3000).Select(i=>{
            var key=random.Next(keys);
            object? number=key;
            object? name=(key%3) switch{0=>"Name"+key,1=>"name"+key+"  ",_=>"NAME"+key};
            if(random.Next(2)==0){name=((string)name).ToLowerInvariant();}
            object? amount=random.Next(-1000,1000)/4m;
            object? score=random.NextDouble()*Math.Pow(10,random.Next(-10,10));
            if(key==5){number=null;name=null;}
            if(random.Next(10)==0){amount=null;score=null;}
            return new object?[]{i,number,name,amount,score,"text"+random.Next(100)};
        }).ToArray();
    }
    private static object?[][] RunGroups(ISqlCatalog catalog,string sql,int limit,out long written,bool basic=false){
        var budget=new ResourceBudget(limit,64<<20);
        var engine=new Seamless.Database.Query.SqlQueryEngine(catalog);
        SqlQueryPlan plan;
        if(basic){
            plan=engine.PrepareBasic(sql,"Original DB",SqlDialect.SqlServer);
        }else{
            plan=engine.Prepare(sql,"Original DB");
        }
        var rows=plan.Execute(options:new(){ParentBudget=budget,MemoryLimitBytes=limit,TemporaryStorageLimitBytes=64<<20}).Rows.ToArray();
        Assert.Equal(0,budget.MemoryBytes);
        Assert.Equal(0,budget.TemporaryStorageBytes);
        Assert.InRange(budget.PeakMemoryBytes,1,limit);
        written=budget.TemporaryWrittenBytes;
        return rows;
    }
    // COUNT(DISTINCT …) を足した文は、全部の行を並べ替えて集計する。2つの処理の結果を比べる
    [Theory]
    [InlineData("Number",40,16<<20)]
    [InlineData("Number",900,16<<20)]
    [InlineData("Number",900,200_000)]
    [InlineData("Name",40,16<<20)]
    [InlineData("Name",900,16<<20)]
    [InlineData("Name",900,200_000)]
    [InlineData("Name,Number",900,200_000)]
    [InlineData("Id%7,Name",900,200_000)]
    public void GroupsWithoutRowsMatchTheSortedRows(string key,int keys,int limit){
        var catalog=new GroupCatalog(GroupInput(keys));
        const string aggregates="COUNT(*) AS A,COUNT(Amount) AS B,SUM(Amount) AS C,AVG(Amount) AS D,SUM(Score) AS E,AVG(Score) AS F,MIN(Name) AS G,MAX(Name) AS H,MIN(Score) AS I,MAX(Id) AS J,SUM(Id) AS K";
        var expected=RunGroups(catalog,$"SELECT {key.Replace("Id%7","Id%7 AS R")},{aggregates},COUNT(DISTINCT Id) AS Z FROM dbo.Data GROUP BY {key}",16<<20,out _);
        var actual=RunGroups(catalog,$"SELECT {key.Replace("Id%7","Id%7 AS R")},{aggregates} FROM dbo.Data GROUP BY {key}",limit,out var written);
        Assert.Equal(expected.Select(static row=>row[..^1]),actual);
        Assert.Equal(limit<1<<20,written!=0);
        Assert.Equal(actual,RunGroups(catalog,$"SELECT {key.Replace("Id%7","Id%7 AS R")},{aggregates} FROM dbo.Data GROUP BY {key}",limit,out written,basic:true));
        Assert.Equal(limit<1<<20,written!=0);
        var having=RunGroups(catalog,$"SELECT {aggregates} FROM dbo.Data GROUP BY {key} HAVING COUNT(*)>3",limit,out _);
        var column=key.Split(',').Length;
        Assert.Equal(expected.Where(row=>(int)row[column]!>3).Select(row=>row[column..^1]),having);
        Assert.Equal(expected.Select(row=>row[..column]),RunGroups(catalog,$"SELECT {key.Replace("Id%7","Id%7 AS R")} FROM dbo.Data GROUP BY {key}",limit,out _));
    }
    // 途中のキーの集計で例外が起きるとき、それより前のキーの結果は返る。後のキーの例外は出ない
    [Theory,InlineData(16<<20),InlineData(200_000)]
    public void AGroupFailsOnlyWhenItsTurnComes(int limit){
        var rows=GroupInput(900);
        for(var i=0;i<rows.Length;i++){
            rows[i][1]=899-i%900;
            rows[i][3]=1m;
        }
        rows[2990-2990%900+899-700][3]=0m;
        rows[2990-2990%900+899-800][3]=0m;
        var engine=new Seamless.Database.Query.SqlQueryEngine(new GroupCatalog(rows));
        foreach(var distinct in (string[])["",",COUNT(DISTINCT Id) AS Z"]){
            var budget=new ResourceBudget(limit,64<<20);
            var read=new List<int>();
            var error=Assert.Throws<SqlQueryException>(()=>{
                foreach(var row in engine.Prepare($"SELECT Number,SUM(1/Amount) AS S{distinct} FROM dbo.Data GROUP BY Number","Original DB")
                    .Execute(options:new(){ParentBudget=budget,MemoryLimitBytes=limit,TemporaryStorageLimitBytes=64<<20}).Rows){
                    read.Add((int)row[0]!);
                }
            });
            Assert.Equal(8134,error.Number);
            Assert.Equal(Enumerable.Range(0,700),read);
            Assert.Equal(0,budget.MemoryBytes);
            Assert.Equal(0,budget.TemporaryStorageBytes);
        }
    }
    // 大きさに上限のない文字列の最小・最大は、キーごとに持たず、行を並べ替えて集計する
    [Fact]
    public void UnboundedTextIsStillAggregatedFromSortedRows(){
        var input=GroupInput(900);
        var rows=RunGroups(new GroupCatalog(input),"SELECT Number,MIN(Long) AS A,MAX(Long) AS B FROM dbo.Data GROUP BY Number",200_000,out _);
        Assert.Equal(input.GroupBy(static row=>(int?)row[1]).OrderBy(static group=>group.Key)
            .Select(static group=>new object?[]{group.Key,group.Select(static row=>(string)row[5]!).Min(StringComparer.Ordinal),group.Select(static row=>(string)row[5]!).Max(StringComparer.Ordinal)}),rows);
    }
    // 宣言と違う型の値が混じっても、比べて等しいキーは1つにまとまる
    [Theory,InlineData(0),InlineData(3)]
    public void KeysOfAnotherTypeStillShareAGroup(int first){
        object?[][] rows=[[0,1,null,1m,null,null],[1,2,null,1m,null,null],[2,3,null,1m,null,null],[3,1,null,1m,null,null],[4,2,null,1m,null,null]];
        rows[first][1]=1L;
        Assert.Equal([[1L,2],[2L,2],[3L,1]],RunGroups(new GroupCatalog(rows),"SELECT Number,COUNT(*) AS C FROM dbo.Data GROUP BY Number",16<<20,out _)
            .Select(static row=>new object?[]{Convert.ToInt64(row[0]),row[1]}));
    }
}
