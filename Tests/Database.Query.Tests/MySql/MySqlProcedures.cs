using System.Collections.Immutable;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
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
            (Procedure("ReadTwice",[],Work("#t"),Fill("#t",Constant(1),Constant(4)),new NativeScalarIf(Compare(">",Largest("#t"),Add(Largest("#t"),Constant(-1))),[new NativeProcedureLocal(new NativeProcedureDelete("","#t",Compare("==",Column("Id"),Largest("#t"))))],[]),ReturnWork("#t")),null,"行 '1'"),
            // 書き換える表を、同じ文の副問い合わせで読む。1行目では読まない条件でも、書き換える前の値を読む。
            (Procedure("SelfUpdated",[],declareN,new NativeProcedureUpdate("dbo","Work",["Stock"],[Constant(99)],
                new NativeBinaryExpression("||",Compare("==",Column("Id"),Constant(1)),Compare(">",Add(Column("Stock"),Constant(10)),LargestStock))),Set("n",rowCount),Result(n)),null,"行 '2'"),
            (Procedure("SelfValue",[],Update("Stock",Add(LargestStock,Add(Column("Id"),LargestStock))),Result(Rows([Column("Stock")]),"Stock")),null,"行 '21'|行 '22'|行 '23'"),
            (Procedure("SelfDeleted",[],declareN,begin,new NativeProcedureDelete("dbo","Work",Compare("==",Column("Stock"),LargestStock)),new NativeProcedureDelete("dbo","Work",Compare("==",Column("Stock"),LargestStock)),
                Set("n",rowCount),commit,Result(n)),null,"行 '1'|Work 1"),
            // 互いに相手の列を読む書き換え。
            (Procedure("Swapped",[],declareN,Update("Other",Column("Id")),new NativeProcedureUpdate("dbo","Work",["Stock","Other"],[Column("Other"),Column("Stock")],null),Set("n",rowCount),
                Result(Rows([Add(Column("Other"),Add(Column("Stock"),n))]),"Stock")),null,"行 '6'|行 '10'|行 '14'"),
            // 書き込む表を読む関数は、この文が書き換えた行や消した行を見ない。
            (Procedure("CalledValue",[],Update("Stock",Add(new NativeScalarCall("dbo","TotalAgain",[]),Column("Id"))),Result(Rows([Column("Stock")]),"Stock")),null,"行 '12'|行 '13'|行 '14'"),
            (Procedure("CalledDelete",[],declareN,new NativeProcedureDelete("dbo","Work",Compare(">",new NativeScalarCall("dbo","TotalStock",[]),Constant(5))),Set("n",rowCount),Result(n)),null,"行 '3'|Work 0"),
            // 書き込む表を読む関数は、この文が足した行を数えない。
            (Procedure("CountedRows",[],new NativeProcedureInsertRows("dbo","Work",["Id","Code","Stock"],[],new(new(database.Tables[0],[]),[Add(Column("Id"),Constant(10)),Constant("a"),Add(new NativeScalarCall("dbo","TotalStock",[]),Constant(1))])),
                Result(Rows([Column("Stock")]) with{Source=new(database.Tables[0],[new NativeFilter(Compare(">",Column("Id"),Constant(9)))])},"Stock")),null,"行 '11'|行 '11'|行 '11'|Work 6"),
            (Procedure("CountedValues",[],new NativeProcedureInsertRows("dbo","Work",["Id","Code","Stock"],[new([Constant(11),Constant("a"),Add(new NativeScalarCall("dbo","TotalStock",[]),Constant(1))]),
                new([Constant(12),Constant("b"),Add(new NativeScalarCall("dbo","TotalStock",[]),Constant(1))])],null),
                Result(Rows([Column("Stock")]) with{Source=new(database.Tables[0],[new NativeFilter(Compare(">",Column("Id"),Constant(9)))])},"Stock")),null,"行 '11'|行 '11'|Work 5"),
            // 先頭の行の数を引数で決める。NULL と負の数は失敗する。
            ..new[]{("2","行 '1'|行 '2'"),("0",""),("99","行 '1'|行 '2'|行 '3'"),("-1","エラー rowLimit"),(null,"エラー rowLimit")}.Select(item=>
                (Procedure("First",[Input("id","int")],Result(First(id),"Id")),(Dictionary<string,string?>?)new(){["id"]=item.Item1},item.Item2)),
            (Procedure("FirstInto",[Input("id","int")],declareN,new NativeProcedureInsertRows("dbo","Journal",["Id","WorkId","Memo"],[],new(First(Add(id,Constant(1))).Source,[Add(Column("Id"),Constant(10)),Column("Id"),Constant("a")])),
                Set("n",rowCount),Result(n)),new(){["id"]="1"},"行 '2'|Journal 3"),
            (Procedure("FirstEach",[Input("id","int")],[declareN,Declare("x"),Set("n",Constant(0)),..Cursor("c",First(id),"x",[Set("n",Add(n,x))]),Result(n)]),new(){["id"]="2"},"行 '3'"),
            // 手続きを呼び出す。省いた引数は宣言の既定値になり、出力引数と戻り値を受け取る。
            (Procedure("Calls",[],declareN,Declare("x"),Set("x",Constant(5)),Call("Doubled","n",Give("@id",x,true)),Result(x,n)),null,"行 '10'|'7'"),
            (Procedure("CallsOmitted",[],Call("Defaulted",null)),null,"行 '3'"),
            (Procedure("CallsTwice",[],declareN,Set("n",Constant(1)),Call("Defaulted",null,Give(null,n,false)),Call("Defaulted",null,Give("@id",Add(n,Constant(1)),false))),null,"行 '1'|行 '2'"),
            (Procedure("CallsWork",[],Work("#t"),Fill("#t",Constant(1)),Call("OwnWork",null),ReturnWork("#t")),null,"行 '8'|行 '1'"),
            (Procedure("CallsFailing",[],declareN,new NativeProcedureCatch([Call("Failing",null)],[undoOpen,Set("n",Constant(4))]),Result(n)),null,"行 '4'"),
            (Procedure("CallsFailingAlone",[],Call("Failing",null),Insert(Constant(9),Constant("nine"))),null,"エラー duplicate"),
            (Procedure("CallsInTransaction",[],begin,Call("Adds",null),rollback,begin,Call("Adds",null),commit),null,"戻り値 0|Work 4")
        ];
        await using var server=await this.Create([..items.Select(static item=>item.Definition).DistinctBy(static item=>item.Name),..library.Queries],library.ScalarFunctions);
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
        await using var server=await this.Create([Procedure("Leaves",[Input("id","int")],Work("#t"),begin,Fill("#t",Constant(1)),Update("Stock",LargestStock),fail,commit,leave,ReturnWork("#t"))]);
        Assert.Empty(server.Failures);
        await using var connection=server.Connect();
        await connection.OpenAsync();
        // 呼び出しを途中で止められて、表が残っていた形。
        await Execute("CREATE TEMPORARY TABLE `Leaves#t`(Id int)");
        await Execute("INSERT INTO `Leaves#t` VALUES(9),(9)");
        foreach(var (argument,error) in new[]{(1,null),(2,"45000"),(0,null),(0,(string?)null)}){
            var failure=await Record.ExceptionAsync(()=>Execute("CALL Leaves("+argument+",@status)"));
            Assert.Equal(error,(failure as MySqlConnector.MySqlException)?.SqlState);
            foreach(var name in new[]{"Leaves#t","Leaves Work 2"}){Assert.Equal("42S02",(await Assert.ThrowsAsync<MySqlConnector.MySqlException>(()=>Execute("SELECT * FROM `"+name+"`"))).SqlState);}
            Assert.Equal(0L,await Execute("SELECT COUNT(*) FROM performance_schema.events_transactions_current WHERE THREAD_ID=PS_CURRENT_THREAD_ID() AND STATE='ACTIVE' AND AUTOCOMMIT='NO'"));
        }
        Assert.Equal(1,await Execute("CALL Leaves(0,@status)"));

        async Task<object?> Execute(string sql){
            await using var command=connection.CreateCommand();
            command.CommandText=sql;
            return await command.ExecuteScalarAsync();
        }
    }

    /// <summary>書き換える表を、ビューを通して読む文も、書き換える前の行を読むこと。</summary>
    [MySqlFact,Trait("Category","LiveMySql")]
    public async Task ViewsAreReadBeforeTheTableIsChanged(){
        ColumnCatalog Number(int ordinal,string name)=>new(ordinal,name,new DatabaseType(DatabaseTypeKind.Int32,false){SqlTypeName="int"},false);
        var catalog=new DatabaseCatalog("CrossProduct",[new("dbo",[],[new("Stocks",[Number(0,"Id"),Number(1,"Stock")],null)])],CrossProductServer.Collation);
        var stocks=new NativeTable("dbo","Stocks","Stocks",[Whole("Id"),Whole("Stock")],[]);
        // 3行のビュー。Stock は、Work のいちばん大きい Stock に、Id を足した値。書き換えの途中で読むと、値が増えていく。
        var largest=new NativeScalarQuery(new(stocks,[new NativeAggregate("SqlMax",Column("Stock"))]));
        var changed=Procedure("Changed",[],Update("Stock",Add(largest,Column("Id"))),new NativeProcedureDelete("dbo","Work",Compare(">",largest,Add(Column("Stock"),Constant(3)))),
            new NativeProcedureInsertRows("dbo","Work",["Id","Code","Stock"],[],new(new(stocks,[]),[Add(Column("Id"),Constant(10)),Constant("a"),Column("Stock")])),Result(Rows([Column("Stock")]),"Stock"));
        var written=Written(changed,catalog);
        output.WriteLine(string.Join("\n",written));
        await using var server=await MySqlServer.CreateAsync(tables,[("Stocks",["CREATE FUNCTION Largest() RETURNS int READS SQL DATA RETURN (SELECT MAX(Stock) FROM `Work`)","CREATE VIEW Stocks AS SELECT Id,Largest()+Id AS Stock FROM (SELECT 1 AS Id UNION ALL SELECT 2 UNION ALL SELECT 3) AS n"]),("Changed",written)]);
        Assert.Empty(server.Failures);
        var answer=await server.AskAsync(new("Changed","","procedure","",[]),null,"");
        Assert.Null(answer.Error);
        // 14・15・16 に変え、19 より 3 以上小さい2行を消し、17・18・19 を足す。
        Assert.Equal(["'16'","'17'","'18'","'19'"],answer.Results!.Single().Rows.Select(CrossValue.Row));
    }

    /// <summary>MERGE が途中で失敗したら、その MERGE が書いた物だけを戻し、呼ぶ側の取引と設定は変えないこと。</summary>
    [MySqlFact,Trait("Category","LiveMySql")]
    public async Task FailedMergeLeavesTheRestOfTheTransaction(){
        ColumnCatalog Number(int ordinal,string name)=>new(ordinal,name,new DatabaseType(DatabaseTypeKind.Int32,name=="Other"){SqlTypeName="int"},false);
        var catalog=new DatabaseCatalog("CrossProduct",[new("dbo",[new("Work",[Number(0,"Id"),new(1,"Code",new DatabaseType(DatabaseTypeKind.String,false,10,SqlTypeName:"nvarchar"),false),Number(2,"Stock"),Number(3,"Other")],new("PK",[new("Id",false)])),
            new("Journal",[Number(0,"Id"),Number(1,"WorkId")],new("PK",[new("Id",false)]),foreignKeys:[new("FK","dbo","Work",[("WorkId","Id")],"NO_ACTION","NO_ACTION")])])],CrossProductServer.Collation);
        var item=new NativeSqlOperator(NativeProcedureMerge.Item,[new NativeConstantExpression("Id")]);
        NativeQueryDefinition Merge(string name,string column,NativeExpression value)=>Procedure(name,[],new NativeProcedureMerge("dbo","Work",new(database.Tables[0],[]),Compare("==",Column("Id"),item),
            [new(true,true,Compare("==",Column("Id"),Constant(1)),"Delete",[],[]),new(true,true,null,"Update",[column],[value])]));
        // 番号が above より大きい行だけを、Stock を変えて足し直す。元の行は、Stock が合わないので全部消える。
        NativeQueryDefinition Replace(string name,int above){
            static NativeSqlOperator Read(string column)=>new(NativeProcedureMerge.Item,[new NativeConstantExpression(column)]);
            return Procedure(name,[],new NativeProcedureMerge("dbo","Work",new(database.Tables[0],[new NativeFilter(Compare(">",Column("Id"),Constant(above))),
                new NativeSelect([new("Id",Column("Id")),new("Code",Column("Code")),new("Stock",Add(Column("Stock"),Constant(100)))])]),Compare("==",Column("Stock"),Read("Stock")),
                [new(false,true,null,"Insert",["Id","Code","Stock"],[Read("Id"),Read("Code"),Read("Stock")]),new(true,false,null,"Delete",[],[])]));
        }
        // 1行目を消してから、NULL か、ぶつかる主キーを書いて失敗する。
        (string Name,string[] Statements)[] written=[("Emptied",Written(Merge("Emptied","Stock",Column("Other")),catalog)),("Collided",Written(Merge("Collided","Id",Constant(8)),catalog)),
            ("Shifted",Written(Merge("Shifted","Id",Add(Column("Id"),Constant(1))),catalog)),("Replaced",Written(Replace("Replaced",0),catalog)),("Lost",Written(Replace("Lost",1),catalog))];
        foreach(var part in written){output.WriteLine(string.Join("\n",part.Statements));}
        await using var server=await MySqlServer.CreateAsync(tables,written);
        Assert.Empty(server.Failures);
        await using var connection=server.Connect();
        await connection.OpenAsync();
        await Execute("DELETE FROM Work");
        await Execute("INSERT INTO Work(Id,Code,Stock,Other) VALUES(1,'one',1,NULL),(2,'two',1,NULL),(3,'three',1,NULL)");
        foreach(var (name,number) in new[]{("Emptied",1048),("Collided",1062)}){
            foreach(var open in new[]{false,true}){
                if(open){
                    await Execute("START TRANSACTION");
                    await Execute("INSERT INTO Work(Id,Code,Stock,Other) VALUES(9,'nine',1,1)");
                }
                Assert.Equal(number,(int)(await Assert.ThrowsAsync<MySqlConnector.MySqlException>(()=>Execute("CALL "+name+"()"))).Number);
                Assert.Equal(open?"1,2,3,9":"1,2,3",await Execute("SELECT GROUP_CONCAT(Id ORDER BY Id) FROM Work"));
                Assert.Equal(1L,Convert.ToInt64(await Execute("SELECT @@foreign_key_checks")));
                if(open){await Execute("ROLLBACK");}
                Assert.Equal("1,2,3",await Execute("SELECT GROUP_CONCAT(Id ORDER BY Id) FROM Work"));
            }
        }
        // 参照されている行を消して、同じキーの行を足し直す。足し直さなければ、参照が切れるので全部を戻す。
        await Execute("ALTER TABLE Journal ADD FOREIGN KEY(WorkId) REFERENCES Work(Id)");
        Assert.Equal(1451,(int)(await Assert.ThrowsAsync<MySqlConnector.MySqlException>(()=>Execute("CALL Lost()"))).Number);
        Assert.Equal("1:1,2:1,3:1",await Execute("SELECT GROUP_CONCAT(Id,':',Stock ORDER BY Id) FROM Work"));
        await Execute("CALL Replaced()");
        Assert.Equal("1:101,2:101,3:101",await Execute("SELECT GROUP_CONCAT(Id,':',Stock ORDER BY Id) FROM Work"));
        Assert.Equal("1:1",await Execute("SELECT GROUP_CONCAT(Id,':',WorkId) FROM Journal"));
        Assert.Equal(1L,Convert.ToInt64(await Execute("SELECT @@foreign_key_checks")));
        await Execute("DELETE FROM Journal");
        // 成功した MERGE も、呼ぶ側の取引を確定しない。
        await Execute("START TRANSACTION");
        await Execute("CALL Shifted()");
        Assert.Equal("3,4",await Execute("SELECT GROUP_CONCAT(Id ORDER BY Id) FROM Work"));
        await Execute("ROLLBACK");
        Assert.Equal("1,2,3",await Execute("SELECT GROUP_CONCAT(Id ORDER BY Id) FROM Work"));
        await Execute("CALL Shifted()");
        await Execute("ROLLBACK");
        Assert.Equal("3,4",await Execute("SELECT GROUP_CONCAT(Id ORDER BY Id) FROM Work"));

        async Task<object?> Execute(string sql){
            await using var command=connection.CreateCommand();
            command.CommandText=sql;
            return await command.ExecuteScalarAsync();
        }
    }

    /// <summary>同時に動く MERGE が、互いの書き込みを消さないこと。失敗した分は、1行も残らないこと。</summary>
    [MySqlFact,Trait("Category","LiveMySql")]
    public async Task MergesFromManyConnectionsLoseNothing(){
        foreach(var (open,shared) in new[]{(false,false),(false,true),(true,false),(true,true)}){await this.MergeTogether(open,shared);}
    }
    /// <summary>MERGE が行を選んだ直後に、ほかの接続が書き込んでも、何もしないまま成功にならないこと。</summary>
    [MySqlFact,Trait("Category","LiveMySql")]
    public async Task MergesDecideEveryRowOnce(){
        var item=new NativeSqlOperator(NativeProcedureMerge.Item,[Constant("WorkId")]);
        var journal=database.Tables.Single(static table=>table.Name=="Journal");
        string[] Paused(string name,params NativeMergeRule[] rules){
            var statements=Written(Procedure(name,[],new NativeProcedureMerge("dbo","Work",new(journal,[]),Compare("==",Column("Id"),item),[..rules])));
            // 初めに行を選んだ文のすぐ後で、試験が鍵を放すまで待たせる。
            const string chosen="FOR UPDATE OF q;";
            return [..statements.Select(static text=>text.IndexOf(chosen,StringComparison.Ordinal) is>=0 and var at?text.Insert(at+chosen.Length,"DO GET_LOCK('between',30);DO RELEASE_LOCK('between');"):text)];
        }
        await using var server=await MySqlServer.CreateAsync(tables,[
            ("Added",Paused("Added",new(true,true,null,"Update",["Stock"],[Add(Column("Stock"),Constant(1))]),new(false,true,null,"Insert",["Id","Code","Stock"],[item,Constant("new"),Constant(1)]))),
            ("Changed",Paused("Changed",new(true,true,Compare("<",Column("Stock"),Constant(5)),"Update",["Stock"],[Add(Column("Stock"),Constant(1))]),new(true,true,null,"Update",["Stock"],[Constant(0)])))
        ]);
        Assert.Empty(server.Failures);
        await using var first=server.Connect();
        await first.OpenAsync();
        await Execute(first,"DELETE FROM Journal");
        await Execute(first,"DELETE FROM Work");
        await Execute(first,"INSERT INTO Work(Id,Code,Stock,Other) VALUES(1,'one',7,NULL)");
        // 無かった行が、途中で足される。SQL Server と同じく、足そうとして、キーの重なりのエラーになる。
        await Execute(first,"INSERT INTO Journal(Id,WorkId,Memo) VALUES(1,5,'')");
        Assert.Equal(1062,await Between("Added","INSERT INTO Work(Id,Code,Stock,Other) VALUES(5,'five',1,NULL)"));
        Assert.Equal("1:7,5:1",await Execute(first,"SELECT GROUP_CONCAT(Id,':',Stock ORDER BY Id) FROM Work"));
        // どの決まりが当たるかの値が、途中で変わる。MERGE が終わるまで、待たせる。
        await Execute(first,"UPDATE Journal SET WorkId=1");
        Assert.Equal(0,await Between("Changed","UPDATE Work SET Stock=Stock-6 WHERE Id=1"));
        Assert.Equal("1:-6,5:1",await Execute(first,"SELECT GROUP_CONCAT(Id,':',Stock ORDER BY Id) FROM Work"));

        async Task<int> Between(string procedure,string sql){
            await using var calling=server.Connect();
            await using var writing=server.Connect();
            await calling.OpenAsync();
            await writing.OpenAsync();
            await Execute(first,"DO GET_LOCK('between',10)");
            var call=Execute(calling,$"CALL {procedure}()");
            while(Convert.ToInt32(await Execute(first,"SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE STATE='User lock' AND DB=DATABASE()"),global::System.Globalization.CultureInfo.InvariantCulture)==0){
                Assert.False(call.IsCompleted);
                await Task.Delay(10);
            }
            var write=Execute(writing,sql);
            // 待たされない書き込みなら、ここで終わる。
            await Task.WhenAny(write,Task.Delay(500));
            await Execute(first,"DO RELEASE_LOCK('between')");
            await write;
            try{await call;}catch(MySqlConnector.MySqlException error){return (int)error.Number;}
            return 0;
        }
        static async Task<object?> Execute(global::System.Data.Common.DbConnection connection,string sql){
            await using var command=connection.CreateCommand();
            command.CommandText=sql;
            return await command.ExecuteScalarAsync();
        }
    }
    // open は、呼ぶ側の取引の中で動かすか。shared は、もうある行も一緒に書き換えるか。無い行だけなら、順番を待たずに足し合う。
    private async Task MergeTogether(bool open,bool shared){
        // Journal が指す行の Stock を1増やし、無ければ Stock が1の行を足す。どの行も、成功した回数だけ増える。
        var item=new NativeSqlOperator(NativeProcedureMerge.Item,[Constant("WorkId")]);
        var journal=database.Tables.Single(static table=>table.Name=="Journal");
        var statements=Written(Procedure("Raise",[],new NativeProcedureMerge("dbo","Work",new(journal,[]),Compare("==",Column("Id"),item),
            [new(true,true,null,"Update",["Stock"],[Add(Column("Stock"),Constant(1))]),new(false,true,null,"Insert",["Id","Code","Stock"],[item,Constant("new"),Constant(1)])])));
        await using var server=await MySqlServer.CreateAsync(tables,[("Raise",statements)]);
        Assert.Empty(server.Failures);
        await using var first=server.Connect();
        await first.OpenAsync();
        await Execute(first,"DELETE FROM Journal");
        await Execute(first,"DELETE FROM Work");
        await Execute(first,"INSERT INTO Work(Id,Code,Stock,Other) VALUES(1,'one',0,NULL),(2,'two',0,NULL)");
        if(shared){await Execute(first,"INSERT INTO Journal(Id,WorkId,Memo) VALUES(1,1,''),(2,2,'')");}
        // 毎回、まだ無い行を1つ増やす。4つの接続が、同じ行を同時に足そうとする。
        using var barrier=new Barrier(4,turn=>Execute(first,(shared?"":"DELETE FROM Journal;")+FormattableString.Invariant($"INSERT INTO Journal(Id,WorkId,Memo) VALUES({turn.CurrentPhaseNumber+100},{turn.CurrentPhaseNumber+100},'')")).GetAwaiter().GetResult());
        var results=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>Task.Factory.StartNew(()=>Repeat().GetAwaiter().GetResult(),TaskCreationOptions.LongRunning)));
        var errors=results.SelectMany(static result=>result).Where(static number=>number!=0).CountBy(static number=>number).ToDictionary();
        int Done(int from,int count=25)=>results.Sum(result=>result.Skip(from).Take(count).Count(static number=>number==0));
        output.WriteLine($"取引の中 {open} もうある行も {shared} 成功 {Done(0)} 失敗 {string.Join(",",errors.Select(static pair=>pair.Key+":"+pair.Value))}");
        // 1062 は同じ行を同時に足した方、1213 は互いに待ち合って取り消された方。
        Assert.Empty(errors.Keys.Except([1062,1213]));
        Assert.True(Done(0)>=25);
        Assert.Equal(string.Join(",",Enumerable.Range(1,2).Select(id=>id+":"+(shared?Done(0):0)).Concat(Enumerable.Range(0,25).Select(turn=>turn+100+":"+(shared?Done(turn):Done(turn,1))))),await Execute(first,"SELECT GROUP_CONCAT(Id,':',Stock ORDER BY Id) FROM Work"));

        async Task<List<int>> Repeat(){
            await using var connection=server.Connect();
            await connection.OpenAsync();
            var numbers=new List<int>();
            for(var turn=0;turn<25;turn++){
                barrier.SignalAndWait();
                try{
                    if(open){await Execute(connection,"START TRANSACTION");}
                    await Execute(connection,"CALL Raise()");
                    if(open){await Execute(connection,"COMMIT");}
                    numbers.Add(0);
                }catch(MySqlConnector.MySqlException error){
                    numbers.Add((int)error.Number);
                    if(open){await Execute(connection,"ROLLBACK");}
                }
            }
            return numbers;
        }
        static async Task<object?> Execute(global::System.Data.Common.DbConnection connection,string sql){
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
            ("定数でしか",[declareN,new NativeProcedureResult(new(new(null,[]){Singleton=0},[new NativeScalarQuery(new(database.Tables[0],[new NativeSelect([new("Id",Column("Id"))]),new NativeLimit(n,false,[])]))]),[new("Id","int")])]),
            ("表変数へ書く",[Work("@t"),begin,Fill("@t",Constant(1)),rollback]),
            ("表変数へ書く",[Work("@t"),new NativeProcedureCatch([begin,Fill("@t",Constant(1)),commit],[rollback])]),
            ("2回以上読む",[Work("#t"),new NativeProcedureWhile(new NativeLocalExpression(Compare(">",Largest("#t"),Largest("#t"))),[Fill("#t",Constant(1))])]),
            ("64 文字を超えます",[Work("#"+new string('t',60))]),
            ("型が、始まりの行と次の段の行とで違います",[new NativeProcedureResult(new(Counting(3,5,new(null,[new NativeSelect([new("N",new NativeSqlConversion("bigint",Column("N")))])]){RecursiveSourceColumns=["N"]}),[Column("N")]),[new("N","int")])]),
            ("前の段の行をまとめたり",[new NativeProcedureResult(new(Counting(3,5,new(null,[new NativeLimit(Constant(1),false,[])]){RecursiveSourceColumns=["N"]}),[Column("N")]),[new("N","int")])]),
            ("繰り返しの中の取引で作る",[declareN,begin,new NativeProcedureWhile(Compare("==",n,Constant(1)),[Work("#t")]),commit]),
            ("この文は",[new NativeProcedureRaise(Constant("a"),Constant(16),Constant(1),[])]),
            ("宣言が見つかりません",[Call("AddWork",null)]),
            ("引数と合いません",[Call("Defaulted",null,Give("@other",Constant(1),false))]),
            ("省けない引数",[Call("Doubled",null)]),
            ("出力でない引数",[declareN,Call("Defaulted",null,Give("@id",n,true))]),
            ("互いを呼び合う",[Call("Endless",null)]),
            ("取引を使う手続きを呼び出す",[begin,Call("Failing",null),commit]),
            ("取引を使う手続きを呼び出し",[new NativeProcedureCatch([Call("Failing",null)],[])])
        ];
        var unexpected=new List<string>();
        foreach(var (reason,statements) in items){
            var error=Record.Exception(()=>Written(Procedure("Refused",[],statements)));
            output.WriteLine(error?.Message??"断らない "+reason);
            if(error is not NotSupportedException||!error.Message.Contains(reason,StringComparison.Ordinal)){unexpected.Add(reason+"\n  "+(error?.Message??"断らない"));}
        }
        Assert.True(unexpected.Count==0,string.Join("\n",unexpected));
        Assert.Contains("所有者",Assert.Throws<NotSupportedException>(()=>Written(Procedure("Refused",[],insert) with{ExecuteAsOwner=true})).Message,StringComparison.Ordinal);
        // MySQL の TRUNCATE は、一時表でも取引を確定する。DELETE は書ける。
        foreach(var (schema,table) in new[]{("dbo","Work"),("","#t")}){
            Assert.Contains($"DELETE FROM {table} に書き換えると",Assert.Throws<NotSupportedException>(()=>Written(Procedure("Refused",[],Work("#t"),new NativeProcedureTruncate(schema,table)))).Message,StringComparison.Ordinal);
            Assert.NotEmpty(Written(Procedure("Emptied",[],Work("#t"),new NativeProcedureDelete(schema,table,null))));
        }
        // 自分を参照する表は、2行以上を1つの文で変えられない。
        ColumnCatalog Number(int ordinal,string name)=>new(ordinal,name,new DatabaseType(DatabaseTypeKind.Int32,false){SqlTypeName="int"},false);
        var catalog=new DatabaseCatalog("CrossProduct",[new("dbo",[new("Work",[Number(0,"Id"),Number(1,"Stock")],new("PK",[new("Id",false)]),foreignKeys:[new("FK","dbo","Work",[("Stock","Id")],"NO_ACTION","NO_ACTION")])])],"Latin1_General_CI_AS");
        Assert.Contains("自分を参照",Assert.Throws<NotSupportedException>(()=>Written(Procedure("Refused",[],new NativeProcedureDelete("dbo","Work",null)),catalog)).Message,StringComparison.Ordinal);
        Assert.NotEmpty(Written(Procedure("Written",[Input("id","int")],new NativeProcedureDelete("dbo","Work",Compare("==",Column("Id"),id))),catalog));
        // 参照されている行を消して、同じキーの行を足すことがある MERGE は、参照する側の行も一緒に消えるなら断る。キーだけで突き合わせるなら、起きないので書く。
        catalog=new DatabaseCatalog("CrossProduct",[new("dbo",[new("Work",[Number(0,"Id"),Number(1,"Stock")],new("PK",[new("Id",false)])),
            new("Journal",[Number(0,"Id"),Number(1,"WorkId")],new("PK",[new("Id",false)]),foreignKeys:[new("FK","dbo","Work",[("WorkId","Id")],"NO_ACTION","NO_ACTION")]),
            new("Detail",[Number(0,"Id"),Number(1,"WorkId")],new("PK",[new("Id",false)]),foreignKeys:[new("FK","dbo","Work",[("WorkId","Id")],"CASCADE","NO_ACTION")])])],"Latin1_General_CI_AS");
        Assert.Contains("同じキーの行を足す",Assert.Throws<NotSupportedException>(()=>Written(Replace("Stock"),catalog)).Message,StringComparison.Ordinal);
        Assert.NotEmpty(Written(Replace("Id"),catalog));
        Assert.Contains("手続きの中だけの表への MERGE",Assert.Throws<NotSupportedException>(()=>Written(Procedure("Refused",[],Work("#t"),new NativeProcedureMerge("","#t",new(database.Tables[0],[]),Compare("==",Column("Id"),Item("Id")),[new(true,true,null,"Delete",[],[])])))).Message,StringComparison.Ordinal);

        static NativeSqlOperator Item(string name)=>new(NativeProcedureMerge.Item,[new NativeConstantExpression(name)]);
        static NativeQueryDefinition Replace(string key)=>Procedure("Replaced",[],new NativeProcedureMerge("dbo","Work",new(database.Tables[0],[]),Compare("==",Column(key),Item(key)),
            [new(true,false,null,"Delete",[],[]),new(false,true,null,"Insert",["Id","Stock"],[Item("Id"),Item("Stock")])]));
    }

    // ---- 意味の並び ----
    private static readonly NativeDatabaseDefinition database=new("CrossProduct","",[
        new("dbo","Work","Work",[Whole("Id"),new("Code","System.String",false){LogicalMaximumLength=10},Whole("Stock"),new("Other","System.Int32",true)],["Id"]),
        new("dbo","Journal","Journal",[Whole("Id"),Whole("WorkId"),new("Memo","System.String",false){LogicalMaximumLength=20}],["Id"])
    ],[]);
    // 呼び出される手続きと関数。
    private static readonly NativeDatabaseDefinition library=database with{
        Queries=[
            Procedure("Doubled",[Input("id","int") with{IsOutput=true}],Set("id",Add(id,id)),new NativeProcedureExit(Constant(7))),
            Procedure("Defaulted",[Input("id","int") with{DefaultValue=Constant(3)}],Result(id)),
            Procedure("OwnWork",[],Work("#t"),Fill("#t",Constant(8)),ReturnWork("#t")),
            Procedure("Failing",[],begin,Insert(Constant(7),Constant("seven")),Insert(Constant(1),Constant("new")),commit),
            Procedure("Adds",[],Insert(Constant(8),Constant("eight"))),
            Procedure("Endless",[],Call("Endless",null))
        ],
        ScalarFunctions=[
            new("dbo","TotalStock",[],"System.Int32","int",LargestStock,new("",0,0,0,0)),
            new("dbo","TotalAgain",[],"System.Int32","int",Add(new NativeScalarCall("dbo","TotalStock",[]),Constant(1)),new("",0,0,0,0))
        ]
    };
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
    private static NativeScalarQuery LargestStock=>new(new(database.Tables[0],[new NativeAggregate("SqlMax",Column("Stock"))]));
    private static NativeProcedureRows First(NativeExpression count)=>new(new(database.Tables[0],[new NativeSelect([new("Id",Column("Id"))]),new NativeLimit(count,false,[new(Column("Id"),false)])]),[Column("Id")]){Order=[new(0,false)]};
    private static NativeProcedureCall Call(string name,string? returned,params NativeProcedureArgument[] arguments)=>new("dbo",name,[..arguments],returned);
    private static NativeProcedureArgument Give(string? name,NativeExpression value,bool receives)=>new(name,value,receives);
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
    private async Task<MySqlServer> Create(NativeQueryDefinition[] procedures,params IEnumerable<NativeScalarFunction> functions){
        (string Name,string[] Statements)[] written=[..functions.Select(static function=>(function.Name,(string[])[..new Writer(new(null,library)).Scalar(function)])),
            ..procedures.Where(static procedure=>procedure.Name!="Endless").Select(static procedure=>(procedure.Name,Written(procedure)))];
        foreach(var item in written){output.WriteLine(string.Join("\n",item.Statements));}
        return await MySqlServer.CreateAsync(tables,written);
    }
    /// <summary>既定値を外した列を省く INSERT と MERGE を断り、その列に値を書く物は書くこと。</summary>
    [Fact,Trait("Category","Unit")]
    public void InsertsThatNeedALostDefaultAreRefused(){
        static ColumnCatalog Column(string name,string? preset)=>new(1,name,SqlServerTypeMapper.Map(name=="Lost"?"tinyint":"int",false,name=="Lost"?(short)1:(short)4,name=="Lost"?(byte)3:(byte)10,0),false,preset){
            DefaultExpression=preset is null?null:SqlServerConstraintExpression.Parse(preset,check:false)};
        var catalog=new DatabaseCatalog("Defaults",[new("dbo",[new("Item",[Column("Id",null),Column("Lost","((300))"),Column("Kept","((7))")],new("PK_Item",[new("Id",false)]))])]);
        var item=new NativeTable("dbo","Item","Item",[Whole("Id"),Whole("Lost"),Whole("Kept")],["Id"]);
        var source=new NativeTypeSource(catalog,new("Defaults","",[item],[]));
        string Text(NativeScalarStatement statement)=>string.Join("\n",new Writer(source).Object(Procedure("Add",[],statement),[]));
        NativeScalarStatement[] Statements(params string[] columns)=>[new NativeProcedureInsertRows("dbo","Item",[..columns],[new([..columns.Select(static _=>Constant(1))])],null),
            new NativeProcedureMerge("dbo","Item",new(item,[]),Compare("==",MySqlProcedures.Column("Id"),new NativeSqlOperator(NativeProcedureMerge.Item,[Constant("Id")])),[new(false,true,null,"Insert",[..columns],[..columns.Select(static _=>Constant(1))])])];
        foreach(string[] columns in new string[][]{["Id"],["Id","Kept"]}){
            Assert.All(Statements(columns),statement=>Assert.Contains("列 Lost の既定値 ((300)) を MySQL へ書き出せない",Assert.Throws<NotSupportedException>(()=>Text(statement)).Message,StringComparison.Ordinal));
        }
        Assert.All(Statements("Id","Lost"),statement=>Assert.Contains("INSERT INTO `Item`",Text(statement),StringComparison.Ordinal));
    }
    private static NativeColumn Whole(string name)=>new(name,"System.Int32",false);
    private static string[] Written(NativeQueryDefinition definition,DatabaseCatalog? catalog=null)=>[..new Writer(new(catalog,library)).Object(definition,[])];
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
    /// <summary>途中で値を返す関数と、くり返しのある関数を書き出し、同じ答えになること。取り込みはまだ本体を作らないので、C# の本体を書いて渡す。</summary>
    [MySqlFact]public async Task FunctionsReturningEarlyGiveTheSameAnswers(){
        (string Name,string Body,(string Given,string? Answer)[] Calls)[] functions=[
            ("SafeQuotient","if(b==0){return null;} return a/b;",[("7,2","3"),("-7,2","-3"),("7,0",null),("7,NULL",null)]),
            ("SumTo","int? i=0; int? total=0; while(i<a){i=checked(i+1); total=checked(total+i);} return total;",[("10,0","55"),("0,0","0"),("NULL,0","0"),("100000,0","エラー")]),
            ("DoubledTo","int? i=1; while(i<b){if(i>=a){return i;} i=checked(i*2);} return null;",[("5,100","8"),("1,100","1"),("70,200","128"),("70,100",null),("NULL,100",null)])
        ];
        var integer=new DatabaseType(DatabaseTypeKind.Int32,true,SqlTypeName:"int");
        var catalog=new DatabaseCatalog("Early",[new("dbo",[new TableCatalog("Items",[new(0,"Value",integer with{IsNullable=false},false)],new("PK_Items",[new("Value",false)]))],
            routines:[..functions.Select(item=>new RoutineCatalog("dbo",item.Name,RoutineKind.ScalarFunction,integer,[new(1,"@a",integer,false),new(2,"@b",integer,false)],[],
                $"CREATE FUNCTION dbo.{item.Name}(@a int,@b int) RETURNS int AS BEGIN IF @b=0 RETURN NULL; RETURN @a; END",false,1,1){SourceObjectType="FN"})])],"Latin1_General_100_CI_AS");
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(new global::Seamless.Database.SqlServer.SqlServerViewTranslator()){PreserveDuplicateRows=true});
        var source=Assert.Single(generated.Files,static file=>file.Content.Contains("SafeQuotient(",StringComparison.Ordinal));
        var text=source.Content;
        foreach(var (name,body,_) in functions){
            var missing=$"throw new global::System.NotSupportedException(\"Imported SQL Server scalar function 'dbo.{name}' requires relational-algebra execution.\");";
            Assert.Contains(missing,text);
            text=text.Replace(missing,body,StringComparison.Ordinal);
        }
        var analysis=new NativeDatabaseCompiler().Analyze(NativeCompilationSnapshot.Create("early",[..generated.Files.Select(file=>new NativeSourceFile(file.RelativePath,file==source?text:file.Content))]),generated.TypeFullName);
        Assert.Empty(analysis.Diagnostics);
        var types=new NativeTypeSource(catalog,analysis.Database);
        await using var server=await MySqlServer.CreateAsync([],[("early",[..analysis.Database.ScalarFunctions.SelectMany(function=>new Writer(types).Scalar(function))])]);
        Assert.Empty(server.Failures);
        await using var connection=server.Connect();
        await connection.OpenAsync();
        foreach(var (name,_,calls) in functions){
            foreach(var (given,answer) in calls){
                await using var command=connection.CreateCommand();
                command.CommandText=$"SELECT `{name}`({given})";
                string? actual;
                try{actual=await command.ExecuteScalarAsync() is{} value and not DBNull?Convert.ToString(value,global::System.Globalization.CultureInfo.InvariantCulture):null;}
                catch(MySqlConnector.MySqlException error) when(error.Number==1264){actual="エラー";}
                Assert.True(answer==actual,$"{name}({given}) は {answer??"NULL"} のはずが {actual??"NULL"}");
            }
        }
    }
}
