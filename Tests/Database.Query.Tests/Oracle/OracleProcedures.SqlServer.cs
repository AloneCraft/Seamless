using System.Collections.Immutable;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;

namespace Database.Verification.Tests;

// Oracle で確かめる形と答えが、SQL Server の実物でも同じになること。形は T-SQL に書き出して流す。
public sealed partial class OracleProcedures{
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task SqlServerGivesTheAnswersOfTheCalls(){
        // 呼び出しの引数に計算した値を直接渡す形は、T-SQL には無い。変数へ入れてから渡す。
        (NativeQueryDefinition Definition,string Expected)[] items=[..CallItems().Where(static item=>item.Definition.Name!="CallEach"),
            (Procedure("CallEachValue",[],[declareN,Declare("x"),Declare("k"),begin,..Each("n",[Set("k",Add(n,Constant(50))),Call("AddWork",null,[("id",k),("made",x)],"made")]),commit,Result(x)]),"行 '153'|Work 6")];
        await using var server=await this.CallServer(items.Select(static item=>item.Definition));
        var different=new List<string>();
        foreach(var (definition,expected) in items){
            var actual=Summary(Assert.Single(await server.AskAsync(new(definition.Name,"","procedure","","",true,null,[[]]))).Answer);
            if(actual!=expected){different.Add($"{definition.Name}\n  期待 {expected}\n  SQL Server {actual}");}
        }
        Assert.Equal(["abc"],await Printed(server,"CallSpoken"));
        Assert.True(different.Count==0,string.Join("\n",different));
    }
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task SqlServerGivesTheAnswersOfThePrintedTexts(){
        // 出す文の量に上限があるのは Oracle だけ。
        var items=PrintItems().Where(static item=>item.Capacity is null).ToArray();
        await using var server=await this.CallServer(items.Select(static item=>item.Definition));
        var different=new List<string>();
        foreach(var (definition,_,expected) in items){
            var actual=await Printed(server,definition.Name);
            if(!actual.SequenceEqual(expected)){different.Add($"{definition.Name}\n  期待 {string.Join("|",expected)}\n  SQL Server {string.Join("|",actual)}");}
        }
        Assert.True(different.Count==0,string.Join("\n",different));
    }
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task SqlServerGivesTheAnswersOfTheMerges(){
        // 直す、消すを2つより多く並べる形は、T-SQL には無い。1つずつにした形で、上から見ることを確かめる。
        var byId=Compare("==",Column("Id"),From("N"));
        (string Name,string Table,NativeScalarStatement[] Statements,string Feed,string Before,string Expected)[] items=[..MergeItems().Where(static item=>item.Name!="Ordered"),("OrderedOnce","Items",[Into("Items",byId,
            Rule(true,true,Compare(">",From("V"),Constant(5)),"Update",("V",Constant(100))),Rule(true,true,Compare(">",Column("V"),Constant(1)),"Delete"),
            Rule(false,true,Compare(">",From("V"),Constant(5)),"Insert",("Id",From("N")),("Code",Constant("n")),("V",Constant(0))),Rule(true,false,null,"Delete"))],
            "1,x,;2,y,;3,z,6;4,p,6;5,q,","1,a,1;2,b,2;3,c,3;6,f,6","1,a,1;3,c,100;4,n,0|4")];
        var answers=new Dictionary<string,string>{
            // 書く順で結果が変わるため、Oracle では止める形。SQL Server は、文の終わりの状態だけを調べるので通る。
            ["ReplacedInUse"]="2,x,8;3,c,3|3",["HandedInUse"]="1,a,1;2,n,2;3,c,3;9,b,2|2",["TakenInUse"]="2,c,3|3",["Tree"]=tree+";4,1,;5,4,|2",["Grafted"]="1,,1;2,1,2;3,4,3;4,,|2",
            // 同じ行を2回直すエラーは、受け止めても、開いている取引を確定できなくする。その後の書き込みは 3930 で失敗し、取引の全体が消える。
            ["Caught"]="doomed|1,a,1;2,b,2;3,c,3"
        };
        await this.Compare([..items.Select(item=>(item.Name,this.SqlServerText(MergeProcedure(item.Name,item.Statements)),item.Table,
            new[]{("Feed",item.Feed),(item.Table=="Feed"?"Items":item.Table,item.Before)},answers.GetValueOrDefault(item.Name,item.Expected)))]);
    }
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public Task SqlServerGivesTheAnswersOfTheRecursions()=>
        // くり返しの側の外部結合は、SQL Server が断る(462)。初めの行を UNION ALL で並べる形は、書き手が断るので、文を書いて確かめる。
        this.Compare([..RecursionItems().Where(static item=>item.Name!="Outer").Select(item=>(item.Name,item.Name=="Doubled"
            ?"CREATE PROCEDURE dbo.Doubled AS WITH c(Id) AS(SELECT 1 UNION ALL SELECT 1 UNION ALL SELECT Id+1 FROM c WHERE Id<3) INSERT dbo.Log(V) SELECT Id FROM c"
            :this.SqlServerText(Procedure(item.Name,[],item.Statements)),item.Table,new[]{(item.Table,item.Before)},item.Expected))]);
    /// <summary>MERGE と、自分自身を使う WITH が、いろいろな型の値をそのまま運ぶこと。</summary>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task SqlServerKeepsTheTypesOfTheColumns(){
        // 直す決まりが2つある形は、T-SQL には無い。2つの文に分ける。
        var kept=Kept();
        var merge=(NativeProcedureMerge)kept.ProcedureStatements[^1];
        var split=kept with{ProcedureStatements=[..kept.ProcedureStatements.SkipLast(1),merge with{Rules=[merge.Rules[0],merge.Rules[1],merge.Rules[3]]},
            merge with{Rules=[merge.Rules[2] with{Test=Compare("==",Column("Id"),Constant(2))}]}]};
        await using var server=await MergeServer([this.SqlServerText(split),this.SqlServerText(Carried())]);
        await using var connection=await Open(server);
        const string read="SELECT CONCAT(Id,'|',FORMAT(Day,'yyyy-MM-dd HH:mm:ss.fffffff'),'|',CONVERT(int,Flag),'|',CONVERT(float,Price),'|',DATALENGTH(Body)/2,'|',STUFF(CONCAT(' ',Rate),1,IIF(Rate<1,2,1),'')) FROM dbo.Kinds";
        await Run(connection,"""
            DECLARE @long nvarchar(3000)=N'a'+REPLICATE(N'b',1199);
            INSERT dbo.Kinds VALUES(1,NULL,0,NULL,N'one',NULL),(2,'2026-01-02',0,2.25,@long,0.5),(3,NULL,1,NULL,NULL,NULL),
                (11,'2026-03-04 05:06:07.1234567',1,9.75,NULL,1.25),(12,NULL,1,NULL,@long,NULL),(13,NULL,1,NULL,NULL,NULL),(15,NULL,0,NULL,@long,NULL);
            EXEC dbo.Kept;
            """);
        Assert.Equal(keptRows,await Column(connection,read+" WHERE Id<10 ORDER BY Id"));
        await Run(connection,"""
            DELETE dbo.Kinds;
            INSERT dbo.Kinds VALUES(1,NULL,0,NULL,N'one',NULL),(2,'2026-01-02 03:04:05.1234567',1,2.25,N'x'+REPLICATE(N'y',2999),0.5),(3,NULL,1,NULL,NULL,NULL);
            EXEC dbo.Carried;
            """);
        // SQL Server の列は3000文字までなので、長い文字を短くした。
        Assert.Equal(carriedRows.Select(static row=>row.Replace("5000","3000",StringComparison.Ordinal)),await Column(connection,read+" ORDER BY Id"));
    }

    /// <summary>SQL Server が受け付けない形を、理由を付けて断ること。SQL Server は要らない。</summary>
    [Fact]
    public void ShapesThatSqlServerCannotReadAreRefused(){
        var on=Compare("==",Column("Id"),From("N"));
        var test=Compare(">",From("V"),Constant(5));
        NativeMergeRule change=Rule(true,true,null,"Update",("V",From("V"))),remove=Rule(true,true,null,"Delete"),lost=Rule(true,false,null,"Update",("V",Constant(0))),
            add=Rule(false,true,null,"Insert",("Id",From("N")),("Code",From("Code")));
        NativeScalarStatement[] refused=[Into("Items",on,change with{Test=test},change),Into("Items",on,remove with{Test=test},remove),Into("Items",on,add with{Test=test},add),
            Into("Items",on,lost with{Test=Compare(">",Column("V"),Constant(5))},lost),Into("Items",on,change,remove with{Test=test}),Into("Items",on,change,remove),Call("AddWork",null,[("id",Add(n,Constant(50)))])];
        Assert.All(refused,static statement=>Assert.StartsWith("SQL Server の",Assert.Throws<NotSupportedException>(()=>new SqlServerWriter().Object(Procedure("Refused",[],statement),called)).Message,StringComparison.Ordinal));
        // 場合が違えば、同じ動きを書ける。並べる順も自由である。
        Assert.Contains("BY SOURCE THEN UPDATE",new SqlServerWriter().Object(Procedure("Taken",[],Into("Items",on,change with{Test=test},add,lost,remove)),[]).Single(),StringComparison.Ordinal);
    }

    // ---- 部品 ----
    private async Task Compare((string Name,string Text,string Table,(string Table,string Rows)[] Before,string Expected)[] items){
        await using var server=await MergeServer(items.Select(static item=>item.Text));
        await using var connection=await Open(server);
        var different=new List<string>();
        foreach(var (name,_,table,before,expected) in items){
            await Run(connection,Refill(before));
            string? error=null;
            try{await Run(connection,$"EXEC dbo.[{name}]");}catch(SqlException failure){error=failure.Number==3930?"doomed":CrossProductServer.ErrorKind(failure.Number,failure.Message);}
            await Run(connection,"IF @@TRANCOUNT>0 COMMIT");
            var found=await Column(connection,table switch{
                "Numbers"=>"SELECT CONCAT(Id-MIN(Id) OVER(),'') FROM dbo.Numbers ORDER BY Id",
                "Nodes"=>"SELECT CONCAT(Id,',',ParentId,',',V) FROM dbo.Nodes ORDER BY Id",
                _=>$"SELECT CONCAT({(table=="Feed"?"N":"Id")},',',Code,',',V) COLLATE Latin1_General_BIN2 FROM dbo.{table} ORDER BY 1"
            });
            var logged=await Column(connection,"SELECT CONCAT(V,'') FROM dbo.Log ORDER BY V");
            var rows=string.Join(";",found);
            var actual=error is null?rows+"|"+string.Join(",",logged):error+"|"+rows;
            if(actual!=expected){different.Add($"{name}\n  期待 {expected}\n  SQL Server {actual}");}
        }
        Assert.True(different.Count==0,string.Join("\n",different));
    }
    /// <summary>全部の表を空にして、書いた行だけを入れる文。1行は、列の値をコンマで区切る。空は NULL。</summary>
    private static string Refill((string Table,string Rows)[] filled)=>string.Concat(new[]{"Parts","Items","Nodes","Numbers","Feed","Log","Kinds"}.Select(static name=>"DELETE dbo."+name+";"))
        +string.Concat(filled.SelectMany(static item=>item.Rows.Split(';',StringSplitOptions.RemoveEmptyEntries).Select(row=>
            $"INSERT dbo.{item.Table} VALUES({string.Join(",",row.Split(',').Select(static value=>value.Length==0?"NULL":"N'"+value+"'"))});")));
    private Task<CrossProductServer> CallServer(IEnumerable<NativeQueryDefinition> definitions){
        CrossTable[] typed=[..tables.Select(static table=>table with{Columns=[..table.Columns.Select(static column=>column with{SqlServer=column.Type=="int"?"int":Text(column.Name)})]})];
        return CrossProductServer.CreateAsync(typed,["CREATE TABLE dbo.Rules(Id int PRIMARY KEY,Code nvarchar(5),Stock int CONSTRAINT CK_Rules CHECK(Stock>=0),WorkId int REFERENCES dbo.Work(Id),CHECK(Id<>99))",
            "CREATE UNIQUE INDEX IX_Rules ON dbo.Rules(Code)","CREATE TABLE dbo.Docs(Id int PRIMARY KEY,Body nvarchar(2100) NOT NULL,Extra nvarchar(3000))",..called.Concat(definitions).Select(this.SqlServerText)]);

        static string Text(string column)=>column=="Code"?"nvarchar(10)":"nvarchar(20)";
    }
    private static Task<CrossProductServer> MergeServer(IEnumerable<string> definitions)=>CrossProductServer.CreateAsync([],[
        "CREATE TABLE dbo.Items(Id int CONSTRAINT PK_Items PRIMARY KEY,Code nvarchar(5) NOT NULL CONSTRAINT UQ_Items UNIQUE,V int)",
        "CREATE TABLE dbo.Parts(Id int PRIMARY KEY,ItemId int NOT NULL CONSTRAINT FK_Parts REFERENCES dbo.Items(Id))",
        "CREATE TABLE dbo.Nodes(Id int PRIMARY KEY,ParentId int CONSTRAINT FK_Nodes REFERENCES dbo.Nodes(Id),V int)",
        "CREATE TABLE dbo.Numbers(Id int IDENTITY PRIMARY KEY,V int NOT NULL)","CREATE TABLE dbo.Feed(N int,Code nvarchar(5),V int)","CREATE TABLE dbo.Log(V int)",
        "CREATE TABLE dbo.Kinds(Id int PRIMARY KEY,Day datetime2(7),Flag bit NOT NULL,Price decimal(10,2),Body nvarchar(3000),Rate float)",..definitions]);
    private string SqlServerText(NativeQueryDefinition definition){
        var text=new SqlServerWriter().Object(definition.ProcedureStatements.IsDefaultOrEmpty?definition:definition with{ProcedureStatements=Marked(definition.ProcedureStatements)},called).Single();
        output.WriteLine(text);
        return text;
    }
    /// <summary>自分自身を使う WITH の前に、コンパイラーと同じ印を置く。SQL Server の書き手は、この印から WITH を書く。</summary>
    private static ImmutableArray<NativeScalarStatement> Marked(ImmutableArray<NativeScalarStatement> statements)=>[..statements.SelectMany(static statement=>statement switch{
        NativeProcedureCatch guarded=>[new NativeProcedureCatch(Marked(guarded.Body),Marked(guarded.Handler))],
        NativeProcedureInsertRows{Rows.Source.RecursiveCte:{} cte}=>[new NativeProcedureWith(cte),statement],
        NativeProcedureAssignment{Rows.Source.RecursiveCte:{} cte}=>[new NativeProcedureWith(cte),statement],
        _=>new[]{statement}
    })];
    /// <summary>手続きが PRINT で出した文を、出した順に読む。失敗すれば、最後にエラーの種類を足す。</summary>
    private static async Task<string[]> Printed(CrossProductServer server,string name){
        await using var connection=await Open(server);
        await Run(connection,"DELETE dbo.Work WHERE Id>3");
        var lines=new List<string>();
        // エラーも知らせとして受け取り、PRINT の文と出た順に並べる。3621 は「文を止めた」という知らせで、エラーではない。
        connection.FireInfoMessageEventOnUserErrors=true;
        connection.InfoMessage+=(_,message)=>lines.AddRange(message.Errors.Cast<SqlError>().Where(static item=>item.Number!=3621)
            .Select(static item=>item.Number==0?item.Message:"エラー "+CrossProductServer.ErrorKind(item.Number,item.Message)));
        await Run(connection,"EXEC dbo."+name);
        return [..lines];
    }
    private static async Task<SqlConnection> Open(CrossProductServer server){
        var connection=new SqlConnection(server.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }
    private static async Task Run(SqlConnection connection,string sql){
        await using var command=new SqlCommand(sql,connection);
        await command.ExecuteNonQueryAsync();
    }
    private static async Task<string[]> Column(SqlConnection connection,string sql){
        await using var command=new SqlCommand(sql,connection);
        await using var reader=await command.ExecuteReaderAsync();
        var result=new List<string>();
        while(await reader.ReadAsync()){result.Add(reader.GetString(0));}
        return [..result];
    }
}
