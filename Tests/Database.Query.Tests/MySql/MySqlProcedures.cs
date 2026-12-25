using System.Collections.Immutable;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Xunit.Abstractions;
using Writer=Seamless.Database.MySql.MySqlWriter;

namespace Database.Verification.Tests.MySql;

/// <summary>共通の正解に出てこない手続きの形を、意味の並びから書いて確かめる。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class MySqlProcedures(ITestOutputHelper output){
    private static readonly NativeParameterExpression id=new("id"),code=new("code"),n=new("n"),x=new("x");
    private static readonly NativeProcedureDeclare declareN=new("n","int");
    private static readonly NativeSqlOperator rowCount=new("GlobalVariable",[Constant("ROWCOUNT")]),open=new("GlobalVariable",[Constant("TRANCOUNT")]);
    private static readonly NativeProcedureTransaction begin=new(NativeTransactionAction.Begin),commit=new(NativeTransactionAction.Commit),rollback=new(NativeTransactionAction.Rollback),
        save=new(NativeTransactionAction.Save,"half"),undoHalf=new(NativeTransactionAction.RollbackToSavepoint,"half");
    private static readonly NativeScalarIf undoOpen=new(Compare(">",open,Constant(0)),[rollback],[]);

    // ---- SQL Server の決まりから答えの決まる形 ----
    [MySqlFact,Trait("Category","LiveMySql")]
    public async Task StatementsFollowTheRulesOfSqlServer(){
        var duplicate=Insert(Constant(1),Constant("new"));
        (NativeQueryDefinition Definition,Dictionary<string,string?>? Arguments,string Expected)[] items=[
            // 1から5を足す。3は飛ばし、5で抜ける。
            (Procedure("Loops",[],declareN,Declare("x"),Set("n",Constant(0)),Set("x",Constant(0)),
                new NativeProcedureWhile(Compare("<",n,Constant(9)),[Set("n",Add(n,Constant(1))),new NativeScalarIf(Compare("==",n,Constant(3)),[new NativeProcedureLoopExit(true)],[]),
                    new NativeScalarIf(Compare("==",n,Constant(5)),[new NativeProcedureLoopExit(false)],[]),Set("x",Add(x,n))]),Result(x)),null,"行 '7'"),
            // 条件が「不明」なら、繰り返しも IF も動かない。
            (Procedure("Unknown",[],declareN,new NativeProcedureWhile(Compare("<",n,Constant(9)),[new NativeProcedureExit(Constant(5))]),new NativeScalarIf(Compare("<",n,Constant(9)),[new NativeProcedureExit(Constant(6))],[]),new NativeProcedureExit(Constant(7))),null,"戻り値 7"),
            // 行が多ければ最後の行の値。行数も数える。行が無ければ、変数は変わらない。
            (Procedure("LastRow",[],declareN,Declare("x"),Assign("x",Column("Stock"),"Id"),Set("n",rowCount),Result(x,n)),null,"行 '0'|'3'"),
            (Procedure("NoRow",[Input("id","int")],declareN,Declare("x"),Set("x",Constant(8)),Assign("x",Column("Stock"),"Id",Compare("==",Column("Id"),id)),Set("n",rowCount),Result(x,n)),new(){["id"]="99"},"行 '8'|'0'"),
            (Procedure("NoRows",[Input("id","int")],declareN,Declare("x"),Set("x",Constant(8)),Assign("x",Column("Stock"),"Id",Compare(">",Column("Id"),id)),Set("n",rowCount),Result(x,n)),new(){["id"]="99"},"行 '8'|'0'"),
            // 値の変わらない行も数える。
            (Procedure("SameValue",[],declareN,Update("Stock",Column("Stock")),Set("n",rowCount),Result(n)),null,"行 '3'"),
            // どの式も、書き換える前の値を読む。
            (Procedure("OldValues",[],new NativeProcedureUpdate("dbo","Work",["Stock","Other"],[Constant(7),Column("Stock")],null),Result(Rows([Column("Other")]) with{Order=[new(0,true)],Top=1},"Other")),null,"行 '10'"),
            // 文は1つずつ確定する。失敗した文だけが消える。
            (Procedure("Stopped",[],Insert(Constant(7),Constant("seven")),duplicate,Insert(Constant(8),Constant("eight"))),null,"エラー duplicate|Work 4"),
            (Procedure("StoppedInTransaction",[],begin,Insert(Constant(7),Constant("seven")),duplicate,commit),null,"エラー duplicate"),
            // 取り消した区間の書き込みは残らず、変数は残る。
            (Procedure("Undone",[],declareN,begin,new NativeProcedureDelete("dbo","Journal",null),new NativeProcedureDelete("dbo","Work",null),Set("n",rowCount),rollback,Result(n)),null,"行 '3'"),
            (Procedure("HalfUndone",[],begin,Insert(Constant(4),Constant("four")),save,Insert(Constant(5),Constant("five")),undoHalf,Insert(Constant(6),Constant("six")),commit),null,"戻り値 0|Work 5"),
            // 受け止めたエラーの前の書き込みは残り、失敗した文だけが消える。
            (Procedure("Caught",[],declareN,Set("n",Constant(1)),new NativeProcedureCatch([Insert(Constant(7),Constant("seven")),duplicate,Set("n",Constant(3))],[Set("n",Constant(2))]),Result(n)),null,"行 '2'|Work 4"),
            (Procedure("CaughtInTransaction",[],new NativeProcedureCatch([begin,Insert(Constant(7),Constant("seven")),duplicate,commit],[undoOpen,new NativeProcedureExit(Constant(9))]),Result(Constant(1))),null,"戻り値 9"),
            (Procedure("CaughtThrow",[],declareN,new NativeProcedureCatch([Throw("a")],[Set("n",Constant(4))]),Result(n)),null,"行 '4'"),
            (Procedure("Rethrown",[],new NativeProcedureCatch([duplicate],[new NativeProcedureThrow(null,null,null)])),null,"エラー duplicate"),
            (Procedure("Thrown",[],Throw("だめ")),null,"エラー user"),
            // 結果は何組でも、場合によっても返せる。
            (Procedure("TwoResults",[],Result(Rows([Column("Id")]) with{Top=2},"Id"),begin,Update("Stock",Constant(0)),new NativeProcedureDelete("dbo","Journal",null),commit,Result(Rows([Column("Stock")]) with{Top=1},"Id")),null,"行 '1'|行 '2'|行 '0'|Journal 0"),
            (Procedure("Sometimes",[Input("id","int")],new NativeScalarIf(Compare("==",id,Constant(1)),[Result(id)],[])),new(){["id"]="2"},"戻り値 0"),
            // 並べる値が結果に無くてもよい。引数と同じ名前の列も返せる。
            (Procedure("Hidden",[],new NativeProcedureResult(new(new(database.Tables[0],[]),[Column("Id"),Column("Stock")]){Order=[new(1,true)],Top=1},[new("Id","int")])),null,"行 '1'"),
            (Procedure("SameName",[Input("id","int")],Result([new("id","int")],id)),new(){["id"]="6"},"行 '6'"),
            // 引数の長さは宣言で切り、列の長さは UTF-16 で数える。はみ出すのが空白だけなら切る。
            (Procedure("Cut",[Input("code","nvarchar(3)")],Insert(Constant(8),code)),new(){["code"]="0123456789ab"},"戻り値 0|Work 4"),
            (Procedure("Long",[Input("code","nvarchar(30)")],Insert(Constant(8),code)),new(){["code"]="😀😀😀😀😀"},"戻り値 0|Work 4"),
            (Procedure("Longer",[Input("code","nvarchar(30)")],Insert(Constant(8),code)),new(){["code"]="😀😀😀😀😀a"},"エラー tooLong"),
            (Procedure("Spaces",[Input("code","nvarchar(30)")],Insert(Constant(8),code)),new(){["code"]="0123456789   "},"戻り値 0|Work 4"),
            // NULL を返そうとすると 0 になる。
            (Procedure("NullStatus",[Input("id","int")],new NativeProcedureExit(id)),new(){["id"]=null},"戻り値 0"),
            (Procedure("Status",[Input("id","int")],new NativeProcedureExit(id)),new(){["id"]="-3"},"戻り値 -3"),
            // 行を読んで、並べた先頭の分だけを足す。書き込む表も読める。
            (Procedure("Copied",[],new NativeProcedureInsertRows("dbo","Journal",["Id","WorkId","Memo"],[],
                new(new(database.Tables[0],[]),[Add(Column("Id"),Constant(10)),Column("Id"),Column("Code"),Column("Stock")]){Order=[new(3,true)],Top=2})),null,"戻り値 0|Journal 3"),
            (Procedure("SelfCopied",[],new NativeProcedureInsertRows("dbo","Work",["Id","Code","Stock"],[],new(new(database.Tables[0],[]),[Add(Column("Id"),Constant(10)),Constant("a"),Column("Stock")]))),null,"戻り値 0|Work 6"),
            (Procedure("Missing",[Input("code","nvarchar(30)")],Write(code)),new(){["code"]=null},"エラー notNull"),
            // 手続きの中だけの表の NULL は、一意の列でも1つの値。後ろの空白だけが違う文字も同じ。
            (Procedure("NullTwice",[],Work("#t","Id"),Fill("#t",Constant(null)),Fill("#t",Constant(null))),null,"エラー duplicate"),
            (Procedure("SpaceTwice",[],new NativeProcedureWorkTable("#t",[new("Code","nvarchar(5)",true,CrossProductServer.Collation)],[new(["Code"])],[]),FillText("a"),FillText("A  ")),null,"エラー duplicate"),
            // 自分を読みながら自分へ足す。足す前の行だけを読む。
            (Procedure("SelfFilled",[],Work("#t"),Fill("#t",Constant(1),Constant(2)),
                new NativeProcedureLocal(new NativeProcedureInsertRows("","#t",["Id"],[],WorkRows("#t",Add(Column("Id"),Constant(5))))),ReturnWork("#t")),null,"行 '1'|行 '2'|行 '6'|行 '7'"),
            // 取り消すと、一時表の行も戻る。
            (Procedure("WorkUndone",[],Work("#t"),Fill("#t",Constant(1)),begin,Fill("#t",Constant(2)),rollback,ReturnWork("#t")),null,"行 '1'"),
            (Procedure("WorkCaught",[],Work("@t","Id"),new NativeProcedureCatch([Fill("@t",Constant(1)),Fill("@t",Constant(1))],[]),ReturnWork("@t")),null,"行 '1'"),
            // カーソルは、終わった後も最後の行の値が残る。行が無ければ、変数は変わらない。
            (Procedure("Fetched",[],[declareN,Declare("x"),Set("n",Constant(0)),..Cursor("c",Rows([Column("Id")]),"x",[Set("n",Add(n,x))]),Set("n",Add(n,Constant(0))),Result(n,x)]),null,"行 '6'|'3'"),
            (Procedure("FetchedNone",[],[Declare("x"),Set("x",Constant(8)),..Cursor("c",Rows([Column("Id")]) with{Source=new(database.Tables[0],[new NativeFilter(Compare(">",Column("Id"),Constant(90)))])},"x",[]),Result(x)]),null,"行 '8'"),
            // 自分自身を使う WITH。上限の数だけ段を重ねた行までは返し、超えたら失敗する。0 は上限が無いこと。
            (Procedure("Counted",[],Counted(6,5)),null,"行 '6'"),
            (Procedure("CountedOver",[],Counted(7,5)),null,"エラー recursionLimit"),
            (Procedure("CountedLong",[],Counted(5000,0)),null,"行 '5000'"),
            (Procedure("CountedInto",[],new NativeProcedureInsertRows("dbo","Work",["Id","Code","Stock"],[],new(Counting(8,8,Step(8)),[Add(Column("N"),Constant(10)),Constant("a"),Column("N")]))),null,"戻り値 0|Work 11"),
            (Procedure("CountedOverInto",[],new NativeProcedureInsertRows("dbo","Work",["Id","Code","Stock"],[],new(Counting(8,6,Step(8)),[Add(Column("N"),Constant(10)),Constant("a"),Column("N")]))),null,"エラー recursionLimit"),
            // 始まりの値が整数でも、次の段の小数は丸めない。
            (Procedure("CountedHalf",[],new NativeProcedureResult(new(Halves(),[Column("N")]){Order=[new(0,false)],Top=2},[new("N","decimal(9,2)")])),null,"行 '1'|行 '1.5'"),
            // 一時表を、同じ条件や、同じ文の副問い合わせで何度も読む。
            (Procedure("ReadTwice",[],Work("#t"),Fill("#t",Constant(1),Constant(4)),new NativeScalarIf(Compare(">",Largest("#t"),Add(Largest("#t"),Constant(-1))),[new NativeProcedureLocal(new NativeProcedureDelete("","#t",Compare("==",Column("Id"),Largest("#t"))))],[]),ReturnWork("#t")),null,"行 '1'")
        ];
        await using var server=await this.Create([..items.Select(static item=>item.Definition)]);
        Assert.Empty(server.Failures);
        var different=new List<string>();
        foreach(var mode in new[]{"STRICT_TRANS_TABLES","","ANSI,PIPES_AS_CONCAT,NO_BACKSLASH_ESCAPES"}){
            foreach(var (definition,arguments,expected) in items){
                var answer=await server.AskAsync(new(definition.Name,"","procedure","",[]),arguments,mode);
                var parts=new List<string>();
                if(answer.Error is{} error){parts.Add("エラー "+error.Kind);}
                else if(answer.Results is{Length:>0} sets){parts.AddRange(sets.SelectMany(static set=>set.Rows).Select(static row=>"行 "+CrossValue.Row(row)));}
                else{parts.Add("戻り値 "+answer.Returned);}
                foreach(var (table,count) in new[]{("Work",3),("Journal",1)}){if(answer.Tables![table].Length!=count){parts.Add($"{table} {answer.Tables[table].Length}");}}
                if(string.Join("|",parts)!=expected){different.Add(definition.Name+"\n  期待 "+expected+"\n  MySQL "+string.Join("|",parts));}
            }
        }
        Assert.True(different.Count==0,string.Join("\n",different));
    }
    /// <summary>取引を使う手続きは、開いている取引を黙って確定しないで断ること。エラーで終わった手続きは、始めた取引を残さないこと。</summary>
    [MySqlFact,Trait("Category","LiveMySql")]
    public async Task OpenTransactionsAreNotCommittedSilently(){
        await using var server=await this.Create([Procedure("Kept",[],begin,Insert(Constant(4),Constant("four")),commit),Procedure("Failed",[],begin,Insert(Constant(5),Constant("five")),Insert(Constant(1),Constant("new")),commit)]);
        await using var connection=server.Connect();
        await connection.OpenAsync();
        await Execute("DELETE FROM Work");
        await Execute("INSERT INTO Work(Id,Code,Stock,Other) VALUES(1,'one',1,1)");
        await Execute("START TRANSACTION");
        await Execute("INSERT INTO Work(Id,Code,Stock,Other) VALUES(2,'two',1,1)");
        Assert.Equal("25001",(await Assert.ThrowsAsync<MySqlConnector.MySqlException>(()=>Execute("CALL Kept()"))).SqlState);
        await Execute("ROLLBACK");
        Assert.Equal(1L,await Execute("SELECT COUNT(*) FROM Work"));
        await Assert.ThrowsAsync<MySqlConnector.MySqlException>(()=>Execute("CALL Failed()"));
        // 取引が開いていなければ、また呼べる。
        await Execute("CALL Kept()");
        Assert.Equal(2L,await Execute("SELECT COUNT(*) FROM Work"));

        async Task<object?> Execute(string sql){
            await using var command=connection.CreateCommand();
            command.CommandText=sql;
            return await command.ExecuteScalarAsync();
        }
    }

    /// <summary>手続きの中だけの表は、途中で終わっても、失敗しても、接続に残らないこと。前に残った物があっても、空の表から始まること。</summary>
    [MySqlFact,Trait("Category","LiveMySql")]
    public async Task WorkTablesAreRemovedFromTheConnection(){
        var leave=new NativeScalarIf(Compare("==",id,Constant(1)),[new NativeProcedureExit(Constant(4))],[]);
        var fail=new NativeScalarIf(Compare("==",id,Constant(2)),[Throw("a")],[]);
        await using var server=await this.Create([Procedure("Leaves",[Input("id","int")],Work("#t"),begin,Fill("#t",Constant(1)),fail,commit,leave,ReturnWork("#t"))]);
        Assert.Empty(server.Failures);
        await using var connection=server.Connect();
        await connection.OpenAsync();
        // 呼び出しを途中で止められて、表が残っていた形。
        await Execute("CREATE TEMPORARY TABLE `Leaves#t`(Id int)");
        await Execute("INSERT INTO `Leaves#t` VALUES(9),(9)");
        foreach(var (argument,error) in new[]{(1,null),(2,"45000"),(0,null),(0,(string?)null)}){
            var failure=await Record.ExceptionAsync(()=>Execute("CALL Leaves("+argument+",@status)"));
            Assert.Equal(error,(failure as MySqlConnector.MySqlException)?.SqlState);
            Assert.Equal("42S02",(await Assert.ThrowsAsync<MySqlConnector.MySqlException>(()=>Execute("SELECT * FROM `Leaves#t`"))).SqlState);
            Assert.Equal(0L,await Execute("SELECT COUNT(*) FROM performance_schema.events_transactions_current WHERE THREAD_ID=PS_CURRENT_THREAD_ID() AND STATE='ACTIVE' AND AUTOCOMMIT='NO'"));
        }
        Assert.Equal(1,await Execute("CALL Leaves(0,@status)"));

        async Task<object?> Execute(string sql){
            await using var command=connection.CreateCommand();
            command.CommandText=sql;
            return await command.ExecuteScalarAsync();
        }
    }

    // ---- 断る形 ----
    /// <summary>失敗したときに残る行や、返す結果が違ってしまう形を、理由を付けて断ること。MySQL は要らない。</summary>
    [Fact,Trait("Category","Unit")]
    public void ProceduresWithoutTheSameAnswerAreRefused(){
        var insert=Insert(Constant(4),Constant("four"));
        var undo=new NativeScalarIf(Compare("==",n,Constant(1)),[rollback],[]);
        (string Reason,NativeScalarStatement[] Statements)[] items=[
            ("CATCH の最初で取り消さない",[new NativeProcedureCatch([begin,insert,commit],[])]),
            ("取引が始まっていないとき",[new NativeProcedureCatch([insert,begin,insert,commit],[rollback])]),
            ("取引か TRY の中にある TRY",[begin,new NativeProcedureCatch([insert],[]),commit]),
            ("もう一度取引を始める",[begin,begin,insert,commit,commit]),
            ("開いたまま終わる",[begin,insert]),
            ("対応しない",[insert,commit]),
            ("対応しない",[save]),
            ("場合によって取引を",[declareN,begin,insert,new NativeScalarIf(Compare("==",n,Constant(1)),[commit],[]),commit]),
            ("場合によって取引を",[declareN,begin,insert,undo,commit]),
            ("外の繰り返しを抜ける",[declareN,new NativeProcedureWhile(Compare("==",n,Constant(1)),[new NativeProcedureCatch([insert],[new NativeProcedureLoopExit(false)])])]),
            ("名前の無い列",[Result([new("","int")],Constant(1))]),
            ("@@ROWCOUNT",[declareN,insert,Set("n",Constant(1)),Set("n",rowCount)]),
            ("@@ROWCOUNT",[declareN,insert,new NativeScalarIf(Compare("==",n,Constant(1)),[Set("n",rowCount)],[])]),
            ("同じ文の中で読む",[Declare("x"),Assign("x",Add(x,Column("Stock")),"Id")]),
            ("ErrorNumber",[declareN,new NativeProcedureCatch([insert],[Set("n",new NativeSqlOperator("ErrorNumber",[]))])]),
            ("128 文字まで",[Throw(new string('あ',129))]),
            ("65535 まで",[new NativeProcedureThrow(Constant(65536),Constant("a"),Constant(1))]),
            ("一意の列",[Update("Id",Add(Column("Id"),Constant(1)))]),
            ("互いに相手の列",[new NativeProcedureUpdate("dbo","Work",["Stock","Other"],[Column("Other"),Column("Stock")],null)]),
            ("同じ文の副問い合わせ",[new NativeProcedureDelete("dbo","Work",Compare("==",Column("Id"),new NativeScalarQuery(new(database.Tables[0],[new NativeSelect([new("Id",Column("Id"))]),new NativeLimit(Constant(1),false,[])]))))]),
            ("表変数へ書く",[Work("@t"),begin,Fill("@t",Constant(1)),rollback]),
            ("表変数へ書く",[Work("@t"),new NativeProcedureCatch([begin,Fill("@t",Constant(1)),commit],[rollback])]),
            ("2回以上読む",[Work("#t"),new NativeProcedureWhile(new NativeLocalExpression(Compare(">",Largest("#t"),Largest("#t"))),[Fill("#t",Constant(1))])]),
            ("64 文字を超えます",[Work("#"+new string('t',60))]),
            ("型が、始まりの行と次の段の行とで違います",[new NativeProcedureResult(new(Counting(3,5,new(null,[new NativeSelect([new("N",new NativeSqlConversion("bigint",Column("N")))])]){RecursiveSourceColumns=["N"]}),[Column("N")]),[new("N","int")])]),
            ("前の段の行をまとめたり",[new NativeProcedureResult(new(Counting(3,5,new(null,[new NativeLimit(Constant(1),false,[])]){RecursiveSourceColumns=["N"]}),[Column("N")]),[new("N","int")])]),
            ("繰り返しの中の取引で作る",[declareN,begin,new NativeProcedureWhile(Compare("==",n,Constant(1)),[Work("#t")]),commit]),
            ("この文は",[new NativeProcedureRaise(Constant("a"),Constant(16),Constant(1),[])]),
            ("この文は",[new NativeProcedureCall("dbo","AddWork",[],null)])
        ];
        var unexpected=new List<string>();
        foreach(var (reason,statements) in items){
            var error=Record.Exception(()=>Written(Procedure("Refused",[],statements)));
            output.WriteLine(error?.Message??"断らない "+reason);
            if(error is not NotSupportedException||!error.Message.Contains(reason,StringComparison.Ordinal)){unexpected.Add(reason+"\n  "+(error?.Message??"断らない"));}
        }
        Assert.True(unexpected.Count==0,string.Join("\n",unexpected));
        Assert.Contains("所有者",Assert.Throws<NotSupportedException>(()=>Written(Procedure("Refused",[],insert) with{ExecuteAsOwner=true})).Message,StringComparison.Ordinal);
        // 自分を参照する表は、2行以上を1つの文で変えられない。
        ColumnCatalog Number(int ordinal,string name)=>new(ordinal,name,new DatabaseType(DatabaseTypeKind.Int32,false){SqlTypeName="int"},false);
        var catalog=new DatabaseCatalog("CrossProduct",[new("dbo",[new("Work",[Number(0,"Id"),Number(1,"Stock")],new("PK",[new("Id",false)]),foreignKeys:[new("FK","dbo","Work",[("Stock","Id")],"NO_ACTION","NO_ACTION")])])],"Latin1_General_CI_AS");
        Assert.Contains("自分を参照",Assert.Throws<NotSupportedException>(()=>Written(Procedure("Refused",[],new NativeProcedureDelete("dbo","Work",null)),catalog)).Message,StringComparison.Ordinal);
        Assert.NotEmpty(Written(Procedure("Written",[Input("id","int")],new NativeProcedureDelete("dbo","Work",Compare("==",Column("Id"),id))),catalog));
    }

    // ---- 意味の並び ----
    private static readonly NativeDatabaseDefinition database=new("CrossProduct","",[
        new("dbo","Work","Work",[Whole("Id"),new("Code","System.String",false){TextCapacity=10},Whole("Stock"),new("Other","System.Int32",true)],["Id"]),
        new("dbo","Journal","Journal",[Whole("Id"),Whole("WorkId"),new("Memo","System.String",false){TextCapacity=20}],["Id"])
    ],[]);
    private static readonly CrossTable[] tables=[
        new("Work",["Id"],[new("Id","int","int",false),new("Code","string","nvarchar(10)",false),new("Stock","int","int",false),new("Other","int","int",true)],[["1","one","10",null],["2","two","5",null],["3","three","0",null]]),
        new("Journal",["Id"],[new("Id","int","int",false),new("WorkId","int","int",false),new("Memo","string","nvarchar(20)",false)],[["1","1","m"]])
    ];
    private static NativeProcedureWorkTable Work(string name,params string[] unique)=>new(name,[new("Id","int",true,null)],[..unique.Select(static column=>new NativeProcedureWorkKey([column]))],[]);
    private static NativeProcedureLocal Fill(string name,params NativeExpression[] values)=>new(new NativeProcedureInsertRows("",name,["Id"],[..values.Select(static value=>new NativeProcedureValues([value]))],null));
    private static NativeProcedureLocal FillText(string value)=>new(new NativeProcedureInsertRows("","#t",["Code"],[new([Constant(value)])],null));
    private static NativeProcedureRows WorkRows(string name,NativeExpression value)=>new(new(new("",name,name,[new("Id","System.Int32",true)],[]),[]),[value]);
    private static NativeProcedureLocal ReturnWork(string name)=>new(new NativeProcedureResult(WorkRows(name,Column("Id")) with{Order=[new(0,false)]},[new("Id","int")]));
    private static NativeScalarQuery Largest(string name)=>new(new(new("",name,name,[new("Id","System.Int32",true)],[]),[new NativeAggregate("SqlMax",Column("Id"))]));
    // 1からの番号を、自分自身を使う WITH で作る。
    private static NativeQuery Step(int last)=>new(null,[new NativeFilter(Compare("<",Column("N"),Constant(last))),new NativeSelect([new("N",Add(Column("N"),Constant(1)))])]){RecursiveSourceColumns=["N"]};
    private static NativeQuery Counting(int last,int limit,NativeQuery step)=>new(null,[]){RecursiveSourceColumns=["N"],RecursiveCte=new(new(null,[new NativeSelect([new("N",Constant(1))])]){Singleton=0},step,["N"],limit)};
    private static NativeQuery Halves(){
        static NativeExpression number(NativeExpression value)=>new NativeSqlConversion("decimal(9,2)",value);
        return new(null,[]){RecursiveSourceColumns=["N"],RecursiveCte=new(new(null,[new NativeSelect([new("N",number(Constant(1)))])]){Singleton=0},
            new(null,[new NativeFilter(Compare("<",Column("N"),Constant(3))),new NativeSelect([new("N",number(Add(Column("N"),Constant(0.5m))))])]){RecursiveSourceColumns=["N"]},["N"],100)};
    }
    private static NativeProcedureResult Counted(int last,int limit)=>new(new(Counting(last,limit,Step(last)),[Column("N")]){Order=[new(0,true)],Top=1},[new("N","int")]);
    private static NativeScalarStatement[] Cursor(string name,NativeProcedureRows rows,string target,ImmutableArray<NativeScalarStatement> body)=>
        [new NativeProcedureCursorOpen(name,rows,1,false),new NativeProcedureWhile(Compare("==",Constant(1),Constant(1)),[new NativeProcedureCursorFetch(name,[target]),..body]),new NativeProcedureCursorClose(name)];
    private async Task<MySqlServer> Create(NativeQueryDefinition[] procedures){
        (string Name,string[] Statements)[] written=[..procedures.Select(static procedure=>(procedure.Name,Written(procedure)))];
        foreach(var item in written){output.WriteLine(string.Join("\n",item.Statements));}
        return await MySqlServer.CreateAsync(tables,written);
    }
    private static NativeColumn Whole(string name)=>new(name,"System.Int32",false);
    private static string[] Written(NativeQueryDefinition definition,DatabaseCatalog? catalog=null)=>[..new Writer(new(catalog,database)).Object(definition,[])];
    private static NativeQueryDefinition Procedure(string name,NativeParameter[] parameters,params NativeScalarStatement[] statements)=>
        new(name,"dbo",[..parameters],new(null,[]),new("",0,0,0,0)){IsProcedure=true,ProcedureStatements=[new NativeProcedureOption(NativeProcedureSetting.SuppressRowCount,true),..statements]};
    private static NativeParameter Input(string name,string type)=>new(name,type=="int"?"System.Int32":"System.String",true){SqlServerType=type};
    private static NativeConstantExpression Constant(object? value)=>new(value);
    private static NativeColumnExpression Column(string name)=>new(name);
    private static NativeSqlOperator Add(NativeExpression left,NativeExpression right)=>new("Add",[left,right]);
    private static NativeSqlOperator Divide(NativeExpression left,NativeExpression right)=>new("Divide",[left,right]);
    private static NativeBinaryExpression Compare(string operation,NativeExpression left,NativeExpression right)=>new(operation,left,right){UsesSqlNullSemantics=true};
    private static NativeProcedureThrow Throw(string message)=>new(Constant(50001),Constant(message),Constant(1));
    private static NativeProcedureDeclare Declare(string name)=>new(name,"int");
    private static NativeScalarSet Set(string name,NativeExpression value)=>new(name,value);
    private static NativeProcedureInsertRows Insert(NativeExpression id,NativeExpression code)=>new("dbo","Work",["Id","Code","Stock"],[new([id,code,Constant(1)])],null);
    private static NativeProcedureInsertRows Write(NativeExpression memo)=>new("dbo","Journal",["Id","WorkId","Memo"],[new([Constant(2),Constant(1),memo])],null);
    private static NativeProcedureUpdate Update(string column,NativeExpression value)=>new("dbo","Work",[column],[value],null);
    private static NativeProcedureRows Rows(NativeExpression[] items)=>new(new(database.Tables[0],[]),[..items]){Order=[new(0,false)]};
    private static NativeProcedureAssignment Assign(string target,NativeExpression value,string order,NativeExpression? predicate=null)=>
        new(new(new(database.Tables[0],predicate is null?[]:[new NativeFilter(predicate)]),[value,Column(order)]){Order=[new(1,false)]},[target]);
    private static NativeProcedureResult Result(params NativeExpression[] values)=>Result([..values.Select(static (_,index)=>new NativeProcedureColumn("V"+index,"int"))],values);
    private static NativeProcedureResult Result(NativeProcedureRows rows,string name)=>new(rows,[new(name,"int")]);
    private static NativeProcedureResult Result(NativeProcedureColumn[] columns,params NativeExpression[] values)=>new(new(new(null,[]){Singleton=0},[..values]),[..columns]);
}
