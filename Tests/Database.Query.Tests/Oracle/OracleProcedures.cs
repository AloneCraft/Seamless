using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Oracle;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>共通の正解に出てこない手続きの形を、意味の並びから書いて確かめる。</summary>
[Collection(OracleCollection.Name),global::Seamless.FLinq.LinqIntercept(false)]
public sealed class OracleProcedures(ITestOutputHelper output){
    private static readonly NativeParameterExpression id=new("id"),code=new("code"),n=new("n"),x=new("x");
    private static readonly NativeProcedureDeclare declareN=new("n","int");
    private static readonly NativeSqlOperator rowCount=new("GlobalVariable",[Constant("ROWCOUNT")]),open=new("GlobalVariable",[Constant("TRANCOUNT")]);
    private static readonly NativeProcedureTransaction begin=new(NativeTransactionAction.Begin),commit=new(NativeTransactionAction.Commit),rollback=new(NativeTransactionAction.Rollback),
        save=new(NativeTransactionAction.Save,"half"),undoHalf=new(NativeTransactionAction.RollbackToSavepoint,"half");
    private static readonly NativeProcedureThrow again=new(null,null,null);
    private static readonly NativeProcedureDeclare letters=new("s","nvarchar(5)");
    private static readonly NativeScalarIf undoOpen=new(Compare(">",open,Constant(0)),[rollback],[]);

    // ---- SQL Server の決まりから答えの決まる形 ----
    [OracleFact,Trait("Category","LiveOracle")]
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
            // 取り消した区間の書き込みは残らず、変数は残る。
            (Procedure("Undone",[],declareN,begin,new NativeProcedureDelete("dbo","Journal",null),new NativeProcedureDelete("dbo","Work",null),Set("n",rowCount),rollback,Result(n)),null,"行 '3'"),
            (Procedure("HalfUndone",[],begin,Insert(Constant(4),Constant("four")),save,Insert(Constant(5),Constant("five")),undoHalf,Insert(Constant(6),Constant("six")),commit),null,"戻り値 0|Work 5"),
            // 受け止めたエラーの前の書き込みは残り、失敗した文だけが消える。
            (Procedure("Caught",[],declareN,Set("n",Constant(1)),new NativeProcedureCatch([Insert(Constant(7),Constant("seven")),duplicate,Set("n",Constant(3))],[Set("n",Constant(2))]),Result(n)),null,"行 '2'|Work 4"),
            (Procedure("CaughtInTransaction",[],new NativeProcedureCatch([begin,Insert(Constant(7),Constant("seven")),duplicate,commit],[undoOpen,new NativeProcedureExit(Constant(9))])),null,"戻り値 9"),
            (Procedure("CaughtThrow",[],declareN,new NativeProcedureCatch([Throw("a")],[Set("n",Constant(4))]),Result(n)),null,"行 '4'"),
            (Procedure("Rethrown",[],new NativeProcedureCatch([duplicate],[new NativeProcedureThrow(null,null,null)])),null,"エラー duplicate"),
            // 結果は何組でも、場合によっても返せる。返した後の書き込みは、返した行を変えない。
            (Procedure("TwoResults",[],Result(Rows([Column("Id")]) with{Top=2},"Id"),begin,Update("Stock",Constant(0)),new NativeProcedureDelete("dbo","Journal",null),commit,Result(Rows([Column("Stock")]) with{Top=1},"Id")),null,"行 '1'|行 '2'|行 '0'|Journal 0"),
            (Procedure("Sometimes",[Input("id","int")],new NativeScalarIf(Compare("==",id,Constant(1)),[Result(id)],[])),new(){["id"]="2"},"戻り値 0"),
            // 並べる値が結果に無くてもよい。引数と同じ名前の列も返せる。
            (Procedure("Hidden",[],new NativeProcedureResult(new(new(database.Tables[0],[]),[Column("Id"),Column("Stock")]){Order=[new(1,true)],Top=1},[new("Id","int")])),null,"行 '1'"),
            (Procedure("SameName",[Input("id","int")],Result([new("id","int")],id)),new(){["id"]="6"},"行 '6'"),
            // 列の長さは UTF-16 で数える。はみ出すのが空白だけなら切る。
            (Procedure("Long",[Input("code","nvarchar(30)")],Insert(Constant(8),code)),new(){["code"]="😀😀😀😀😀"},"戻り値 0|Work 4"),
            (Procedure("Longer",[Input("code","nvarchar(30)")],Insert(Constant(8),code)),new(){["code"]="😀😀😀😀😀a"},"エラー tooLong"),
            (Procedure("Spaces",[Input("code","nvarchar(30)")],Insert(Constant(8),code)),new(){["code"]="0123456789   "},"戻り値 0|Work 4"),
            // NULL を返そうとすると 0 になる。
            (Procedure("NullStatus",[Input("id","int")],new NativeProcedureExit(id)),new(){["id"]=null},"戻り値 0"),
            (Procedure("Status",[Input("id","int")],new NativeProcedureExit(id)),new(){["id"]="-3"},"戻り値 -3"),
            // 行を読んで、並べた先頭の分だけを足す。
            (Procedure("Copied",[],new NativeProcedureInsertRows("dbo","Journal",["Id","WorkId","Note","Memo"],[],
                new(new(database.Tables[0],[]),[Add(Column("Id"),Constant(10)),Column("Id"),Column("Code"),Column("Code"),Column("Stock")]){Order=[new(4,true)],Top=2})),null,"戻り値 0|Journal 3"),
            // 空の文字列は、NULL を許さない列なら入る。元が NULL なら、SQL Server と同じく止まる。
            (Procedure("Empty",[],Write(Constant(""))),null,"戻り値 0|Journal 2"),
            (Procedure("Missing",[Input("code","nvarchar(30)")],Write(code)),new(){["code"]=null},"エラー notNull"),
            (Procedure("Present",[Input("code","nvarchar(30)")],Write(code)),new(){["code"]="a"},"戻り値 0|Journal 2"),
            // 取引の中の TRY。失敗した文だけが消え、取引は開いたまま続く。
            (Procedure("InnerCaught",[],declareN,begin,new NativeProcedureCatch([Insert(Constant(7),Constant("seven")),duplicate],[Set("n",open)]),Insert(Constant(8),Constant("eight")),commit,Result(n)),null,"行 '1'|Work 5"),
            (Procedure("InnerDivided",[],declareN,begin,new NativeProcedureCatch([Set("n",Divide(Constant(1),Constant(0)))],[Set("n",Constant(5))]),Insert(Constant(4),Constant("four")),commit,Result(n)),null,"行 '5'|Work 4"),
            (Procedure("InnerRows",[],begin,Result(Constant(1)),new NativeProcedureCatch([duplicate],[]),commit),null,"行 '1'"),
            (Procedure("AllUndone",[],begin,new NativeProcedureCatch([Insert(Constant(7),Constant("seven")),duplicate,commit],[undoOpen,again]),new NativeProcedureExit(Constant(1))),null,"エラー duplicate"),
            (Procedure("PartUndone",[],begin,Insert(Constant(7),Constant("seven")),save,new NativeProcedureCatch([Insert(Constant(8),Constant("eight")),duplicate],[undoHalf]),Insert(Constant(9),Constant("nine")),commit),null,"戻り値 0|Work 5"),
            // 内側でもう一度起こしたエラーは、外側が受け止める。
            (Procedure("Outward",[],declareN,new NativeProcedureCatch([begin,new NativeProcedureCatch([Insert(Constant(7),Constant("seven")),duplicate],[Set("n",Constant(1)),again]),commit],[undoOpen,Set("n",Add(n,Constant(10)))]),Result(n)),null,"行 '11'"),
            (Procedure("InHandler",[],declareN,new NativeProcedureCatch([duplicate],[new NativeProcedureCatch([Throw("a")],[Set("n",Constant(1))]),Set("n",Add(n,Constant(1)))]),Result(n)),null,"行 '2'"),
            (Procedure("LeftInside",[],new NativeProcedureCatch([new NativeProcedureCatch([Throw("a")],[new NativeProcedureExit(Constant(3))])],[])),null,"戻り値 3"),
            // 確定した後の失敗でも、その前の失敗でも、同じ CATCH が動く。
            (Procedure("AfterCommit",[Input("id","int")],declareN,new NativeProcedureCatch([begin,Insert(Constant(7),Constant("seven")),new NativeScalarIf(Compare("==",id,Constant(1)),[duplicate],[]),commit,Throw("a")],[undoOpen,Set("n",Constant(4))]),Result(n)),new(){["id"]="0"},"行 '4'|Work 4"),
            (Procedure("BeforeCommit",[Input("id","int")],declareN,new NativeProcedureCatch([begin,Insert(Constant(7),Constant("seven")),new NativeScalarIf(Compare("==",id,Constant(1)),[duplicate],[]),commit,Throw("a")],[undoOpen,Set("n",Constant(4))]),Result(n)),new(){["id"]="1"},"行 '4'"),
            // 文字を数に直せないと、取引は取り消ししかできない。CATCH で全部取り消すなら同じ。
            (Procedure("NotNumber",[Input("code","nvarchar(30)")],declareN,new NativeProcedureCatch([begin,Insert(Constant(7),Constant("seven")),Set("n",code),commit],[undoOpen,Set("n",Constant(9))]),Result(n)),new(){["code"]="abc"},"行 '9'"),
            // 1行ごとの失敗を受け止めて、次の行へ進む。
            (Procedure("EachCaught",[],[declareN,Declare("x"),Set("x",Constant(0)),begin,..Each("n",[new NativeProcedureCatch([Insert(Add(n,Constant(10)),Constant("a")),Insert(Add(n,Constant(1)),Constant("b"))],[Digits])]),commit,Result(x)]),null,"行 '12'|Work 7"),
            // 失敗したのが表変数へ書く文だけなら、取り消しても残る行は無い。
            (Procedure("VariableKept",[],declareN,variable,new NativeProcedureCatch([begin,Work("@v",Constant(1)),commit],[undoOpen]),Count("@v"),Result(n)),null,"行 '1'"),
            // 失敗の種類ごとの番号と状態。
            ..new[]{(1,"2627","1"),(2,"2601","1"),(3,"515","2"),(4,"2628","1"),(5,"547","0"),(6,"547","0"),(7,"8134","1"),(8,"50001","3")}
                .Select(static item=>((NativeQueryDefinition,Dictionary<string,string?>?,string))(Numbered(FormattableString.Invariant($"Number{item.Item1}"),item.Item1),null,$"行 '{item.Item2}'|'{item.Item3}'")),
            // 中の CATCH が終わると、外側で受け止めたエラーの番号に戻る。中の TRY の本体でも、外側の番号を読む。
            (Procedure("NumberInside",[],declareN,Declare("x"),new NativeProcedureCatch([duplicate],[new NativeProcedureCatch([Set("n",errorNumber),Set("x",Divide(n,Constant(0)))],[Set("x",errorNumber)]),
                Set("n",Add(n,errorNumber))]),Result(n,x)),null,"行 '5254'|'8134'"),
            // 番号が1つに決まらない失敗でも、ほかの番号と違うことは分かる。
            (Procedure("NumberCompared",[Input("id","int")],declareN,new NativeProcedureCatch([Set("n",overflowing)],[new NativeScalarIf(new NativeBinaryExpression("||",Compare("==",errorNumber,Constant(2601)),Compare("==",errorNumber,Constant(2627))),
                [Set("n",Constant(1))],[new NativeScalarIf(new NativeBinaryExpression("&&",Compare(">=",errorNumber,Constant(50000)),Compare("==",errorState,Constant(1))),[Set("n",Constant(2))],[Set("n",Constant(3))])])]),Result(n)),
                new(){["id"]="2147483647"},"行 '3'"),
            // 番号そのものを読むと止まる。外側の CATCH も、受け止めて続けない。
            (Procedure("NumberUndecided",[Input("id","int")],declareN,new NativeProcedureCatch([new NativeProcedureCatch([Set("n",overflowing)],[Set("n",errorNumber)])],[Set("n",Constant(1))]),Result(n)),new(){["id"]="2147483647"},"エラー refused"),
            // 書く側が足した決まりが止めたエラーには、番号が無い。受け止めずに外へ出す。
            (Procedure("NumberMissing",[],declareN,new NativeProcedureCatch([Rule(99,"z",1,1)],[Set("n",errorNumber)]),Result(n)),null,"エラー check"),
            // THROW の文は、日本語も改行もそのまま。中の CATCH が終わると、外側で受け止めたエラーの文に戻る。
            (Procedure("MessageInside",[],told,new NativeProcedureDeclare("k","nvarchar(100)"),new NativeProcedureCatch([Throw("在庫が\n足りない")],[new NativeProcedureCatch([Throw("inner")],[Set("k",errorMessage)]),
                Set("m",Concat(k,Concat(Constant("/"),errorMessage)))]),Words(m)),null,"行 'inner/在庫が\n足りない'"),
            // SQLERRM が切る512バイトより長い文。
            (Procedure("MessageLong",[],declareN,new NativeProcedureCatch([Throw(new string('あ',600)+"END")],[Set("n",new NativeSqlOperator("Len",[errorMessage]))]),Result(n)),null,"行 '603'"),
            // 文の決まっているエラー。
            (Procedure("MessageDivide",[],declareN,told,new NativeProcedureCatch([Set("n",Divide(Constant(1),Constant(0)))],[Set("m",errorMessage)]),Words(m)),null,"行 'Divide by zero error encountered.'"),
            // DB が付ける文は、製品で違う。利用者の決定により、Oracle の文を返す。
            (Procedure("MessageOther",[],told,new NativeProcedureCatch([duplicate],[Set("m",Concat(Constant("m="),new NativeSqlOperator("Left",[errorMessage,Constant(17)])))]),Words(m)),null,"行 'm=ORA-00001: unique'"),
            // 空の文は、必ず何かの文字とつなぐときだけ読める。
            (Procedure("MessageEmpty",[],told,new NativeProcedureCatch([Throw("")],[Set("m",Concat(Constant("m="),errorMessage))]),Words(m)),null,"行 'm='"),
            (Procedure("MessageEmptyAlone",[],told,new NativeProcedureCatch([Throw("")],[Set("m",errorMessage)]),Words(m)),null,"エラー refused"),
            // 1行ずつの繰り返しは、開いた時の行を読む。読んでいる表へ書いた分は出てこない。
            (Procedure("CursorWrites",[],[declareN,Declare("x"),Set("x",Constant(0)),begin,..Each("n",[Digits,Update("Stock",Constant(9)),Insert(Add(n,Constant(10)),Constant("more"))]),commit,Result(x)]),null,"行 '123'|Work 6"),
            // 繰り返しの中で始めた取引と、作った場所なら、取り消しても続きの行を読める。
            (Procedure("CursorUndone",[],[declareN,Declare("x"),Set("x",Constant(0)),..Each("n",[Digits,begin,new NativeProcedureDelete("dbo","Journal",null),save,new NativeProcedureDelete("dbo","Work",null),undoHalf,rollback]),Result(x)]),null,"行 '123'"),
            (Procedure("CursorCaught",[],[declareN,Declare("x"),Set("x",Constant(0)),..Each("n",[new NativeProcedureCatch([begin,Insert(Constant(7),Constant("seven")),Insert(n,Constant("same")),commit],[undoOpen,Set("x",n)])]),Result(x)]),null,"行 '3'"),
            // 1行も無ければ、変数は変わらない。読み終わった後の行数は 0。
            (Procedure("CursorEmpty",[],[declareN,Declare("x"),Set("n",Constant(5)),Set("x",Constant(8)),..Each("n",[Digits],Compare(">",Column("Id"),Constant(9))),Set("x",rowCount),Result(n,x)]),null,"行 '5'|'0'"),
            // 一意は、大文字と小文字、後ろの空白を区別しない。空の文字列と空白だけの文字も同じ。NULL は1つだけ。
            (Procedure("KeyCase",[],text,Work("#t",Constant("a")),Work("#t",Constant("A "))),null,"エラー duplicate"),
            (Procedure("KeyEmpty",[],text,Work("#t",Constant("")),Work("#t",Constant("  "))),null,"エラー duplicate"),
            (Procedure("KeyOnce",[],declareN,text,Work("#t",Constant("")),Work("#t",Constant("a")),Count("#t"),Result(n)),null,"行 '2'"),
            (Procedure("KeyMissing",[Input("code","nvarchar(30)")],text,Work("#t",code)),new(){["code"]=null},"エラー notNull"),
            (Procedure("KeyLong",[Input("code","nvarchar(30)")],text,Work("#t",code)),new(){["code"]="abcdef"},"エラー tooLong"),
            (Procedure("KeyNulls",[],whole,Work("#w",Constant(null)),Work("#w",Constant(null))),null,"エラー duplicate"),
            // 検査は、分からない値を通す。
            (Procedure("CheckUnknown",[],declareN,whole,Work("#w",Constant(null)),Work("#w",Constant(0)),Count("#w"),Result(n)),null,"行 '2'"),
            (Procedure("CheckBroken",[],whole,Work("#w",Constant(-1))),null,"エラー check"),
            // 失敗した文の行は1つも入らない。
            (Procedure("WorkCaught",[],declareN,whole,Work("#w",Constant(1)),new NativeProcedureCatch([Work("#w",Constant(2),Constant(1))],[]),Count("#w"),Result(n)),null,"行 '1'"),
            // 全部を消すと、番号は初めに戻る。取り消しでは戻らない。
            (Procedure("NumberAgain",[],declareN,numbers,Work("#n",Constant(1),Constant(2)),new NativeProcedureLocal(new NativeProcedureTruncate("","#n")),begin,Work("#n",Constant(3)),rollback,Work("#n",Constant(4)),Set("n",lastNumber),Result(n)),null,"行 '13'"),
            // 番号を自分で書いた行を読んで入れても、続きの番号は、その先からになる。
            (Procedure("NumberCopied",[],declareN,numbers,new NativeProcedureExplicitNumbers("","#n",true),
                new NativeProcedureInsertRows("","#n",["No","V"],[],new(new(database.Tables[0],[]),[Add(Column("Id"),Constant(20)),Column("Stock")])),new NativeProcedureExplicitNumbers("","#n",false),
                Work("#n",Constant(4)),Read("#n","No","MAX"),Result(n)),null,"行 '26'"),
            // 並べた順に番号を付ける。0行なら、最後の番号は変わらない。
            (Procedure("NumberSorted",[],declareN,Declare("x"),numbers,new NativeProcedureInsertRows("","#n",["V"],[],new(new(database.Tables[0],[]),[Column("Id")]){Order=[new(0,true)]}),
                new NativeProcedureInsertRows("","#n",["V"],[],new(new(database.Tables[0],[new NativeFilter(Compare("<",Column("Id"),Constant(0)))]),[Column("Id")])),Set("x",lastNumber),Read("#n","V","MAX",Compare("==",Column("No"),Constant(16))),Result(n,x)),null,"行 '1'|'16'"),
            // 長い文字(CLOB)の変数。つないで長くなっても残り、宣言の長さで切れる。
            (Procedure("LargeKept",[],declareN,large,Set("t",Constant(new string('あ',1200))),Set("t",Concat(t,Concat(t,Constant("END")))),Set("n",Length(t)),Result([..number,new("V","nvarchar(100)")],n,new NativeSqlOperator("Right",[t,Constant(5)]))),null,"行 '2403'|'ああEND'"),
            (Procedure("LargeCut",[],declareN,large,Set("t",Constant(new string('a',1600))),Set("t",Concat(t,t)),Set("n",Length(t)),Result(n)),null,"行 '3000'"),
            // 長さの決まった文字どうしをつなぐと、4000文字で切れる。
            (Procedure("LargeJoined",[],declareN,large,Set("t",Constant(new string('a',1500))),Set("t",Concat(t,t)),Set("n",Length(Concat(t,Concat(t,t)))),Result(n)),null,"行 '4000'"),
            // 空の文字列と NULL は、長い文字の変数では別の値。
            (Procedure("LargeEmpty",[],declareN,Declare("x"),large,Set("t",Constant("")),Set("n",Length(t)),Unless(t),Result(n,x)),null,"行 '0'|'2'"),
            (Procedure("LargeUnset",[],declareN,Declare("x"),large,Set("n",Length(t)),Unless(t),Result(n,x)),null,"行 NULL|'1'"),
            (Procedure("LargeNull",[Input("code","nvarchar(30)")],declareN,Declare("x"),large,Set("t",Concat(code,Constant("a"))),Set("t",Concat(t,Constant("b"))),Set("n",Length(t)),Unless(t),Result(n,x)),new(){["code"]=null},"行 NULL|'1'"),
            (Procedure("LargeBlank",[Input("code","nvarchar(30)")],declareN,Declare("x"),large,Set("t",new NativeSqlOperator("RTrim",[code])),Set("n",Length(t)),Unless(t),Result(n,x)),new(){["code"]="   "},"行 '0'|'2'"),
            // 長い文字と短い文字を、1つの式で選ぶ。
            (Procedure("LargeChosen",[],declareN,Declare("x"),large,Set("t",new NativeSqlOperator("Coalesce",[t,Constant("")])),Set("n",Length(t)),
                Set("t",new NativeSqlOperator("Case",[Compare("==",t,Constant("")),Concat(t,Constant("ab")),Constant("c")])),Set("x",Length(t)),Result(n,x)),null,"行 '0'|'2'"),
            (Procedure("LargeCompared",[],declareN,Declare("x"),large,Set("n",Constant(0)),Set("x",Constant(0)),new NativeScalarIf(Compare("!=",t,Constant("")),[Set("n",Constant(1))],[Set("n",Constant(2))]),
                Set("t",Constant("  ")),new NativeScalarIf(Compare("==",t,Constant("")),[Set("x",Constant(1))],[]),Result(n,x)),null,"行 '2'|'1'"),
            // 長さの決まっていない変数にも、長い値が入る。別の変数を通しても同じ。
            (Procedure("LargeOpen",[],declareN,new NativeProcedureDeclare("o","nvarchar(max)"),new NativeProcedureDeclare("p","nvarchar(max)"),large,Set("t",Constant(new string('a',1500))),Set("t",Concat(t,t)),Set("o",t),Set("p",new NativeParameterExpression("o")),
                Set("p",Concat(new NativeParameterExpression("p"),new NativeParameterExpression("o"))),Set("n",Length(new NativeParameterExpression("p"))),Result(n)),null,"行 '6000'"),
            // 長い文字の列。
            (Procedure("LargeStored",[],[declareN,Declare("x"),large,..longer,begin,noDocs,Doc(t,t),ReadDoc("n",Length(Column("Body"))),new NativeProcedureUpdate("dbo","Docs",["Extra"],[Concat(Column("Extra"),Constant("x"))],null),ReadDoc("x",Length(Column("Extra"))),commit,Result(n,x)]),null,"行 '2000'|'2001'"),
            (Procedure("LargeRead",[],[declareN,large,..longer,begin,noDocs,Doc(t,Constant(null)),Set("t",Constant("")),ReadDoc("t",Column("Body")),Set("n",Length(t)),commit,Result(n)]),null,"行 '2000'"),
            (Procedure("LargeShort",[],declareN,Declare("x"),large,begin,noDocs,Doc(Constant(""),Constant("ab")),ReadDoc("n",Length(Column("Body"))),ReadDoc("x",Length(Column("Extra"))),commit,Result(n,x)),null,"行 '0'|'2'"),
            (Procedure("LargeReturned",[],large,Set("t",Constant("abc")),Result([new("V","nvarchar(3000)")],Concat(t,Constant("d")))),null,"行 'abcd'"),
            // 列の長さを超えると止まる。はみ出すのが空白だけなら切る。
            (Procedure("LargeOver",[],large,Set("t",Constant(new string('a',1100))),Set("t",Concat(t,t)),Doc(t,Constant(null))),null,"エラー tooLong"),
            (Procedure("LargeOverBlank",[],declareN,large,Set("t",Constant("a"+new string(' ',1100))),Set("t",Concat(t,new NativeSqlOperator("Substring",[t,Constant(2),Constant(1100)]))),begin,noDocs,Doc(t,Constant(null)),
                ReadDoc("n",Length(Concat(Column("Body"),Constant("z")))),commit,Result(n)),null,"行 '2101'"),
            (Procedure("LargeOverCaught",[],declareN,large,Set("t",Constant(new string('a',1100))),Set("t",Concat(t,t)),new NativeProcedureCatch([Doc(t,Constant(null))],[Set("n",errorNumber)]),Result(n)),null,"行 '2628'"),
            (Procedure("LargeMissing",[],large,Doc(t,Constant(null))),null,"エラー notNull"),
            (Procedure("LargeToShort",[],large,Set("t",Constant("0123456789   ")),Insert(Constant(8),Concat(t,Constant(" ")))),null,"戻り値 0|Work 4"),
            (Procedure("LargeToShortOver",[],large,Set("t",Constant("0123456789a")),Insert(Constant(8),Concat(t,Constant("")))),null,"エラー tooLong"),
            // エラーの文を長い変数に受けて、もう一度起こす。
            (Procedure("LargeThrown",[],told,large,new NativeProcedureCatch([new NativeProcedureCatch([Throw("在庫が\n足りない")],[Set("t",Concat(Constant("again: "),errorMessage)),new NativeProcedureThrow(Constant(50002),t,Constant(1))])],[Set("m",errorMessage)]),Words(m)),null,"行 'again: 在庫が\n足りない'"),
            (Procedure("LargeThrownOver",[],declareN,large,Set("t",Constant(new string('あ',700))),new NativeProcedureCatch([new NativeProcedureThrow(Constant(50002),t,Constant(1))],[Set("n",Constant(1))]),Result(n)),null,"エラー refused"),
            // 1行ずつ読む繰り返し。
            (Procedure("LargeEach",[],[declareN,Declare("x"),large,..longer,begin,noDocs,Doc(t,Constant(null)),Set("x",Constant(0)),
                new NativeProcedureCursorOpen("c",new(new(database.Tables[3],[]),[Column("Body")]),1,false),new NativeProcedureWhile(Compare("==",Constant(1),Constant(1)),[new NativeProcedureCursorFetch("c",["t"]),Set("x",Add(x,Length(t)))]),new NativeProcedureCursorClose("c"),commit,Result(x)]),null,"行 '2000'"),
            // 手続きの中だけの表の、長い文字の列。
            (Procedure("LargeWork",[],[declareN,large,new NativeProcedureWorkTable("#l",[new("V","nvarchar(3000)",true,null)],[],[]),..longer,Work("#l",t),Read("#l","V","COUNT"),Result(n)]),null,"行 '1'")
        ];
        await using var server=await this.Create([..items.Select(static item=>item.Definition)]);
        Assert.Empty(server.Failures);
        var different=new List<string>();
        foreach(var (definition,arguments,expected) in items){
            var answer=await server.CallAsync(new(definition.Name,"","procedure","",[]),Written(definition),arguments,new([]),tables);
            var parts=new List<string>();
            if(answer.Error is{} error){parts.Add("エラー "+error.Kind);}
            else if(answer.Results is{Length:>0} sets){parts.AddRange(sets.SelectMany(static set=>set.Rows).Select(static row=>"行 "+CrossValue.Row(row)));}
            else{parts.Add("戻り値 "+answer.Returned);}
            foreach(var (table,count) in new[]{("Work",3),("Journal",1)}){if(answer.Tables![table].Length!=count){parts.Add($"{table} {answer.Tables[table].Length}");}}
            // 同じ接続でもう一度呼んでも、前の呼び出しの行は残っていない。
            var again=await server.CallAsync(new(definition.Name,"","procedure","",[]),Written(definition),arguments,new([]),tables);
            if(CrossProductFiles.Difference(answer,again) is{} difference){different.Add(definition.Name+"\n  2回目 "+difference);}
            if(string.Join("|",parts)!=expected){different.Add(definition.Name+"\n  期待 "+expected+"\n  Oracle "+string.Join("|",parts));}
        }
        Assert.True(different.Count==0,string.Join("\n",different));
    }

    // ---- 断る形 ----
    /// <summary>失敗したときに残る行や、返す結果が違ってしまう形を、理由を付けて断ること。Oracle は要らない。</summary>
    /// <summary>途中で値を返す関数と、くり返しのある関数。</summary>
    [OracleFact,Trait("Category","LiveOracle")]
    public async Task FunctionsLeaveEarly(){
        NativeScalarFunction[] functions=[
            // 0 と NULL は、途中で返る。
            Function("Early",Divide(n,x),new NativeScalarIf(Compare("==",x,Constant(0)),[new NativeScalarReturn(Constant(null))],[]),
                new NativeScalarIf(Compare("<",x,Constant(0)),[new NativeScalarIf(Compare("<",n,Constant(0)),[new NativeScalarReturn(Constant(-1))],[]),new NativeScalarReturn(Constant(-2))],[])),
            // 1 から n までを足す。10 を超えたら、くり返しの中から返る。
            Function("Summed",new NativeParameterExpression("total"),Declare("i"),Declare("total"),Set("i",Constant(0)),Set("total",Constant(0)),
                new NativeProcedureWhile(Compare("<",new NativeParameterExpression("i"),n),[Set("i",Add(new NativeParameterExpression("i"),Constant(1))),Set("total",Add(new NativeParameterExpression("total"),new NativeParameterExpression("i"))),
                    new NativeScalarIf(Compare(">",new NativeParameterExpression("total"),Constant(10)),[new NativeScalarReturn(Constant(-9))],[])]))
        ];
        (string Name,int? N,int? X,string? Expected)[] calls=[("Early",7,2,"3"),("Early",7,0,null),("Early",-7,-2,"-1"),("Early",7,-2,"-2"),("Early",7,null,null),
            ("Summed",4,null,"10"),("Summed",0,null,"0"),("Summed",null,null,"0"),("Summed",9,null,"-9")];
        OracleDefinition[] written=[..functions.Select(static function=>{
            var writer=new OracleWriter(new(null,database),new global::System.Collections.Generic.HashSet<(string,string,string)>());
            string[] statements=[..writer.Scalar(function)];
            return new OracleDefinition(function.Name,statements,writer.Results,[..function.Parameters]);
        })];
        foreach(var item in written){output.WriteLine(string.Join("\n",item.Statements));}
        await using var server=await OracleServer.CreateAsync(definitions,[],written);
        Assert.Empty(server.Failures);
        foreach(var call in calls){
            var answer=await server.AskAsync(new(call.Name,"","function","",[new(null,new(ValueType:"int"))]),written.Single(item=>item.Name==call.Name),
                new(){["n"]=call.N?.ToString(CultureInfo.InvariantCulture),["x"]=call.X?.ToString(CultureInfo.InvariantCulture)},new(ValueType:"int"));
            Assert.True(answer.Error is null&&answer.Value==call.Expected,FormattableString.Invariant($"{call} {answer.Error} {answer.Value}"));
        }

        static NativeScalarFunction Function(string name,NativeExpression result,params NativeScalarStatement[] statements)=>
            new("dbo",name,[Input("n","int"),Input("x","int")],"System.Int32","int",result,new("",0,0,0,0)){Statements=[..statements]};
    }
    [Fact,Trait("Category","Unit")]
    public void ProceduresWithoutTheSameAnswerAreRefused(){
        var insert=Insert(Constant(4),Constant("four"));
        var change=Update("Stock",Constant(2));
        var divide=Set("n",Divide(Constant(1),Constant(0)));
        var undo=new NativeScalarIf(Compare("==",n,Constant(1)),[rollback],[]);
        var other=new NativeProcedureTransaction(NativeTransactionAction.Save,"other");
        (string Reason,NativeScalarStatement[] Statements)[] items=[
            ("前の書き込みが",[insert,change]),
            ("前の書き込みが",[insert,Throw("a")]),
            ("前の書き込みが",[begin,insert,commit,change]),
            ("前の書き込みが",[insert,declareN,divide]),
            ("前の書き込みが",[declareN,Set("n",Constant(0)),new NativeProcedureWhile(Compare("<",n,Constant(3)),[insert,Set("n",Constant(3))])]),
            ("前の書き込みが",[new NativeProcedureCatch([insert,change],[new NativeProcedureThrow(null,null,null)])]),
            ("CATCH で終わらせない",[new NativeProcedureCatch([begin,insert,commit],[])]),
            ("取引が始まっていないとき",[new NativeProcedureCatch([declareN,divide,begin,insert,commit],[rollback])]),
            // 受け止めた後に、SQL Server では取引を確定できなくなっていることがある。
            ("取り消さずに続ける",[declareN,letters,begin,new NativeProcedureCatch([Set("n",new NativeParameterExpression("s"))],[]),insert,commit]),
            ("取り消さずに続ける",[declareN,letters,begin,new NativeProcedureCatch([Set("n",new NativeParameterExpression("s"))],[]),commit]),
            ("取り消さずに続ける",[declareN,letters,begin,save,new NativeProcedureCatch([Set("n",new NativeParameterExpression("s"))],[undoHalf]),commit]),
            ("取り消さずに続ける",[declareN,letters,begin,new NativeProcedureCatch([new NativeProcedureCatch([Set("n",new NativeParameterExpression("s"))],[again])],[]),commit]),
            ("取り消さずに続ける",[new NativeProcedureOption(NativeProcedureSetting.StopOnError,true),begin,new NativeProcedureCatch([insert],[]),commit]),
            ("元のエラーをもう一度起こす",[new NativeProcedureCatch([insert],[new NativeProcedureCatch([Throw("a")],[]),again])]),
            ("まだ作っていない",[declareN,begin,new NativeScalarIf(Compare("==",n,Constant(1)),[save],[]),undoHalf,commit]),
            ("まだ作っていない",[begin,save,commit,begin,undoHalf,commit]),
            // 作った順番が道によって違うと、片方へ取り消した後に、もう片方が残っているとは限らない。
            ("まだ作っていない",[declareN,begin,new NativeScalarIf(Compare("==",n,Constant(1)),[save,other],[other,save]),undoHalf,commit]),
            ("前の書き込みが",[begin,new NativeProcedureCatch([insert],[]),commit,change]),
            ("前の書き込みが",[declareN,begin,new NativeProcedureWhile(Compare("==",n,Constant(1)),[divide,commit,begin,insert]),commit]),
            ("取り消すことのある取引の中で",[new NativeProcedureCatch([begin,Result(Constant(1)),insert,commit],[undoOpen])]),
            ("もう一度取引を始める",[begin,begin,insert,commit,commit]),
            ("開いたまま終わる",[begin,insert]),
            ("対応しない",[insert,commit]),
            ("対応しない",[save]),
            ("場合によって取引を",[declareN,begin,insert,new NativeScalarIf(Compare("==",n,Constant(1)),[commit],[]),commit]),
            ("場合によって取引を",[declareN,begin,insert,undo,commit]),
            ("取り消すことのある取引の中で",[begin,Result(Constant(1)),rollback]),
            ("取り消すことのある取引の中で",[begin,save,Result(Constant(1)),undoHalf,commit]),
            ("繰り返しの中で行を",[declareN,new NativeProcedureWhile(Compare("==",n,Constant(1)),[Result(Constant(1))])]),
            ("その後にも文がある",[Result(Divide(Constant(1),Constant(0))),insert]),
            ("TRY の中で、計算の失敗しうる",[new NativeProcedureCatch([Result(Divide(Constant(1),Constant(0)))],[])]),
            ("名前の無い列",[Result([new("","int")],Constant(1))]),
            ("@@ROWCOUNT",[declareN,insert,Set("n",Constant(1)),Set("n",rowCount)]),
            ("@@ROWCOUNT",[declareN,insert,new NativeScalarIf(Compare("==",n,Constant(1)),[Set("n",rowCount)],[])]),
            ("同じ文の中で読む",[Declare("x"),Assign("x",Add(x,Column("Stock")),"Id")]),
            ("ErrorSeverity",[declareN,new NativeProcedureCatch([insert],[Set("n",new NativeSqlOperator("ErrorSeverity",[]))])]),
            ("CATCH の外",[declareN,Set("n",errorNumber)]),
            ("CATCH の外",[told,Set("m",errorMessage)]),
            ("エラーの番号 8115 は",[declareN,new NativeProcedureCatch([insert],[new NativeScalarIf(Compare("==",Constant(8115),errorNumber),[Set("n",Constant(1))],[])])]),
            ("途中で切れる",[Throw(new string('あ',700))]),
            ("この文は",[new NativeProcedureRaise(Constant("a"),Constant(16),Constant(1),[])]),
            ("この文は",[new NativeProcedureCall("dbo","AddWork",[],null)]),
            // 空の文字列と NULL を見分けられない形。
            ("NULL を許す列へは",[new NativeProcedureInsertRows("dbo","Journal",["Id","WorkId","Note","Memo"],[new([Constant(2),Constant(1),Constant(""),Constant("a")])],null)]),
            ("空の文字列を持てない列へは",[Insert(Constant(4),Constant(""))]),
            ("必ず値の要る文字の列",[new NativeProcedureInsertRows("dbo","Journal",["Id","WorkId"],[new([Constant(2),Constant(1)])],null)]),
            ("見分けられない",[new NativeProcedureDeclare("t","nvarchar(5)"),new NativeScalarIf(Compare("==",Constant(1),Constant(1)),[Set("t",Constant(""))],[]),
                Result([new("T","nvarchar(5)")],new NativeParameterExpression("t"))]),
            ("BLOB",[new NativeProcedureDeclare("t","varbinary(3000)")]),
            ("CLOB",[declareN,large,new NativeScalarIf(Compare("==",t,Constant("a")),[Set("n",Constant(1))],[])]),
            ("1以上の定数でない",[declareN,large,Set("t",new NativeSqlOperator("Left",[t,n]))]),
            // 1行ずつの繰り返しと、手続きの中だけの表。
            ("続きの行を読めなくなります",[declareN,begin,..Each("n",[new NativeScalarIf(Compare("==",n,Constant(2)),[rollback,new NativeProcedureExit(null)],[])]),commit]),
            ("続きの行を読めなくなります",[declareN,begin,save,..Each("n",[undoHalf]),commit]),
            ("前の書き込みが",[declareN,..Each("n",[insert])]),
            ("前の書き込みが",[declareN,insert,new NativeProcedureDeclare("s","smallint"),..Each("s",[])]),
            ("何行目まで進んで",[declareN,new NativeProcedureCatch([..Each("n",[],Compare("==",Divide(Constant(1),Column("Id")),Constant(1)))],[])]),
            ("@@ROWCOUNT",[declareN,..Each("n",[new NativeProcedureLoopExit(false)]),Set("n",rowCount)]),
            ("表変数へ書く",[variable,begin,Work("@v",Constant(1)),rollback]),
            ("表変数へ書く",[variable,begin,save,Work("@v",Constant(1)),undoHalf,commit]),
            ("表変数へ書く",[variable,new NativeProcedureCatch([begin,Work("@v",Constant(1)),insert,commit],[undoOpen])]),
            ("TRY の中で作る一時表",[new NativeProcedureCatch([whole],[])]),
            ("繰り返しか",[declareN,new NativeProcedureWhile(Compare("==",n,Constant(1)),[whole])]),
            ("失敗した後の番号",[numbers,new NativeProcedureCatch([Work("#n",Constant(1))],[])]),
            ("@@IDENTITY",[declareN,numbers,new NativeScalarIf(Compare("==",n,Constant(1)),[Work("#n",Constant(1))],[]),Set("n",new NativeSqlOperator("GlobalVariable",[Constant("IDENTITY")]))]),
            ("番号の列があるか",[declareN,insert,Set("n",lastNumber)]),
            ("SET IDENTITY_INSERT",[new NativeProcedureExplicitNumbers("dbo","Work",true)]),
            ("この文は",[new NativeProcedureTruncate("dbo","Work")])
        ];
        var unexpected=new List<string>();
        foreach(var (reason,statements) in items){
            var error=Record.Exception(()=>Written(Procedure("Refused",[],statements)));
            output.WriteLine(error?.Message??"断らない "+reason);
            if(error is not NotSupportedException||!error.Message.Contains(reason,StringComparison.Ordinal)){unexpected.Add(reason+"\n  "+(error?.Message??"断らない"));}
        }
        Assert.True(unexpected.Count==0,string.Join("\n",unexpected));
        // 書き込みは成り立つが、トリガーのある表へ書くと、失敗したときに取り消す範囲が変わる。
        var continued=Procedure("Refused",[],new NativeProcedureCatch([insert],[]));
        _=Written(continued);
        // 書く途中で使う印と同じ文字が、定数の文字にあっても消えない。
        Assert.Contains("'\u0002a\u0002'",Written(Procedure("Marks",[],Insert(Constant(8),Constant("\u0002a\u0002")))).Statements[^1],StringComparison.Ordinal);
        Assert.Contains("取り消さずに続ける",Assert.Throws<NotSupportedException>(()=>Written(Procedure("Refused",[],begin,continued.ProcedureStatements[^1],commit),("dbo","Work"))).Message,StringComparison.Ordinal);
        Assert.Contains("トリガーのある表へ",Assert.Throws<NotSupportedException>(()=>Written(continued,("dbo","Work"))).Message,StringComparison.Ordinal);
        Assert.Contains("出力引数",Assert.Throws<NotSupportedException>(()=>Written(Procedure("Refused",[Input("a","int") with{IsOutput=true,DefaultValue=Constant(1)}],insert))).Message,StringComparison.Ordinal);
        Assert.Contains("所有者",Assert.Throws<NotSupportedException>(()=>Written(Procedure("Refused",[],insert) with{ExecuteAsOwner=true})).Message,StringComparison.Ordinal);
    }
    /// <summary>外した既定値の列を省くと、黙って違う値が入る。その列に値を書く INSERT だけを書く。</summary>
    [Fact,Trait("Category","Unit")]
    public void AnInsertWithoutALeftOutDefaultIsRefused(){
        static ColumnCatalog Column(int ordinal,string name,string type,string? value)=>new(ordinal,name,SqlServerTypeMapper.Map(type,false,(short)(type=="int"?4:8),(byte)(type=="int"?10:27),(byte)(type=="int"?0:7)),false,value){
            DefaultExpression=value is null?null:SqlServerConstraintExpression.Parse(value,check:false)};
        var catalog=new DatabaseCatalog("Defaults",[new("dbo",[new("Dated",[Column(0,"Id","int",null),Column(1,"Lost","datetime2","('01/02/2026')"),Column(2,"Kept","int","((7))")],null)])]);
        var source=new NativeTypeSource(catalog,new("Defaults","",[OracleWriter.Row("dbo",catalog.Schemas[0].Tables[0])],[]));
        string Text(params string[] columns)=>string.Join("\n",new OracleWriter(source).Object(Procedure("Add",[],new NativeProcedureInsertRows("dbo","Dated",[..columns],[new([..columns.Select(static _=>Constant(null))])],null)),[]));
        foreach(string[] columns in new string[][]{["Id"],["Id","Kept"]}){
            var error=Assert.Throws<NotSupportedException>(()=>Text(columns));
            Assert.Contains("既定値を書き出せなかった列を省く INSERT",error.Message,StringComparison.Ordinal);
            Assert.EndsWith("Dated.Lost",error.Message,StringComparison.Ordinal);
        }
        Assert.Contains("INSERT INTO",Text("Id","Lost"),StringComparison.Ordinal);
    }
    /// <summary>消したときに NULL を入れる外部キーは、書いていない表の、一意の索引でも重なりを起こす。</summary>
    [Fact,Trait("Category","Unit")]
    public void ADeleteCanRepeatAKeyOfAnotherTable(){
        static ColumnCatalog Column(int ordinal,string name,bool nullable)=>new(ordinal,name,SqlServerTypeMapper.Map("int",nullable,4,10,0),false,null);
        static TableCatalog Table(string name,string action)=>new(name,[Column(0,"Id",false),Column(1,"ParentId",true)],new("PK_"+name,[new("Id",false)]),[],
            action.Length==0?[]:[new("FK_"+name,"dbo","Parent",[("ParentId","Id")],action,"NO_ACTION")],[]){
            AdditionalIndexes=[new("IX_"+name,null,new(SqlAdditionalIndexKind.Nonclustered,true,[new("ParentId",false)],[],new(0,false,false,true,true)))]};
        string Text(string action){
            var catalog=new DatabaseCatalog("Keys",[new("dbo",[Table("Parent",""),Table("Child",action)])]);
            var writer=new OracleWriter(new(catalog,new("Keys","",[..catalog.Schemas[0].Tables.Select(static table=>OracleWriter.Row("dbo",table))],[]))){UniqueIndexes=OracleNames.UniqueIndexes(catalog)};
            return string.Join("\n",writer.Object(Procedure("Remove",[],declareN,new NativeProcedureCatch([new NativeProcedureDelete("dbo","Parent",null)],[Set("n",errorNumber)])),[]));
        }
        Assert.Contains("(dbo.IX_Child)",Text("SET_NULL"),StringComparison.Ordinal);
        Assert.DoesNotContain("IX_",Text("NO_ACTION"),StringComparison.Ordinal);
    }

    // ---- 意味の並び ----
    private static readonly NativeDatabaseDefinition database=new("CrossProduct","",[
        new("dbo","Work","Work",[Whole("Id"),new("Code","System.String",false){LogicalMaximumLength=10},Whole("Stock")],["Id"]),
        new("dbo","Journal","Journal",[Whole("Id"),Whole("WorkId"),new("Note","System.String",true){LogicalMaximumLength=20},new("Memo","System.String",false){LogicalMaximumLength=20}],["Id"]),
        new("dbo","Rules","Rules",[Whole("Id"),new("Code","System.String",true){LogicalMaximumLength=5},Whole("Stock"),Whole("WorkId")],["Id"]),
        new("dbo","Docs","Docs",[Whole("Id"),new("Body","System.String",false){LogicalMaximumLength=2100},new("Extra","System.String",true){LogicalMaximumLength=3000}],["Id"])
    ],[]);
    private static readonly string[] definitions=[
        "CREATE TABLE \"dbo\".\"Work\"(\"Id\" NUMBER(10) PRIMARY KEY,\"Code\" NVARCHAR2(10) NOT NULL,\"Stock\" NUMBER(10) NOT NULL)",
        "CREATE TABLE \"dbo\".\"Journal\"(\"Id\" NUMBER(10) PRIMARY KEY,\"WorkId\" NUMBER(10) NOT NULL,\"Note\" NVARCHAR2(20),\"Memo\" NVARCHAR2(20))",
        // 名前の無い CHECK は、書き出す部品が足す決まり。
        "CREATE TABLE \"dbo\".\"Rules\"(\"Id\" NUMBER(10) PRIMARY KEY,\"Code\" NVARCHAR2(5),\"Stock\" NUMBER(10) CONSTRAINT \"CK_Rules\" CHECK(\"Stock\">=0),\"WorkId\" NUMBER(10) REFERENCES \"dbo\".\"Work\"(\"Id\"),CHECK(\"Id\"<>99))",
        "CREATE UNIQUE INDEX \"dbo\".\"IX_Rules\" ON \"dbo\".\"Rules\"(\"Code\")",
        "CREATE TABLE \"dbo\".\"Docs\"(\"Id\" NUMBER(10) PRIMARY KEY,\"Body\" NCLOB NOT NULL,\"Extra\" NCLOB)"
    ];
    private static readonly CrossTable[] tables=[
        new("Work",["Id"],[new("Id","int","",false),new("Code","string","",false),new("Stock","int","",false)],[["1","one","10"],["2","two","5"],["3","three","0"]]),
        new("Journal",["Id"],[new("Id","int","",false),new("WorkId","int","",false),new("Note","string","",true),new("Memo","string","",true)],[["1","1","first","m"]])
    ];
    // 長い文字(CLOB)の変数と、長い文字の列のある表。
    private static readonly NativeProcedureDeclare large=new("t","nvarchar(3000)");
    private static readonly NativeParameterExpression t=new("t");
    private static readonly NativeProcedureColumn[] number=[new("N","int")];
    private static readonly NativeScalarStatement[] longer=[Set("t",Constant(new string('a',1000))),Set("t",Concat(t,t))];
    // 表 Docs の行は、呼ぶ側が戻さない。書く手続きが、初めに消す。
    private static readonly NativeProcedureDelete noDocs=new("dbo","Docs",null);
    private static NativeSqlOperator Length(NativeExpression value)=>new("Len",[value]);
    private static NativeScalarIf Unless(NativeExpression value)=>new(new NativeSqlOperator("IsNull",[value]),[Set("x",Constant(1))],[Set("x",Constant(2))]);
    private static NativeProcedureInsertRows Doc(NativeExpression body,NativeExpression extra)=>new("dbo","Docs",["Id","Body","Extra"],[new([Constant(1),body,extra])],null);
    private static NativeProcedureAssignment ReadDoc(string target,NativeExpression value)=>new(new(new(database.Tables[3],[]),[value]),[target]);
    private static readonly NativeSqlOperator errorNumber=new("ErrorNumber",[]),errorState=new("ErrorState",[]),errorMessage=new("ErrorMessage",[]);
    private static readonly NativeProcedureDeclare told=new("m","nvarchar(100)");
    private static readonly NativeParameterExpression m=new("m"),k=new("k");
    private static NativeSqlOperator Concat(NativeExpression left,NativeExpression right)=>new("Concat",[left,right]);
    private static NativeProcedureResult Words(NativeExpression value)=>Result([new NativeProcedureColumn("V","nvarchar(100)")],value);
    private static readonly NativeExpression overflowing=Add(id,Constant(1));
    private static NativeProcedureInsertRows Rule(int key,string? code,int stock,int work)=>new("dbo","Rules",["Id","Code","Stock","WorkId"],[new([Constant(key),Constant(code),Constant(stock),Constant(work)])],null);
    /// <summary>種類ごとに失敗させ、番号と状態を返す。</summary>
    private static NativeQueryDefinition Numbered(string name,int kind)=>Procedure(name,[],declareN,Declare("x"),begin,Rule(1,"a",1,1),new NativeProcedureCatch([kind switch{
        1=>Rule(1,"b",1,1),2=>Rule(2,"a",1,1),3=>Update("Code",new NativeParameterExpression("s")),4=>Update("Code",Constant("0123456789a")),5=>Rule(2,"b",-1,1),6=>Rule(2,"b",1,9),
        7=>Set("n",Divide(Constant(1),Constant(0))),_=>new NativeProcedureThrow(Constant(50001),Constant("a"),Constant(3))
    }],[Set("n",errorNumber),Set("x",errorState)]),rollback,Result(n,x)) is var made&&kind==3?made with{ProcedureStatements=made.ProcedureStatements.Insert(0,letters)}:made;
    // 手続きの中だけの表。
    private static readonly NativeProcedureWorkTable text=new("#t",[new("Code","nvarchar(5)",false,null)],[new(["Code"])],[]),
        whole=new("#w",[new("V","int",true,null)],[new(["V"])],[Compare("<",Column("V"),Constant(0))]),variable=new("@v",[new("V","int",false,null)],[],[]);
    private static readonly NativeProcedureNumberedWorkTable numbers=new(new("#n",[new("No","int",false,null),new("V","int",false,null)],[],[]),"No",10,3);
    private static readonly NativeSqlOperator lastNumber=new("Function",[Constant("SCOPE_IDENTITY")]);
    private static readonly NativeScalarSet Digits=Set("x",Add(new NativeSqlOperator("Multiply",[x,Constant(10)]),n));
    private static NativeProcedureLocal Work(string table,params NativeExpression[] values)=>new(new NativeProcedureInsertRows("",table,[table=="#t"?"Code":"V"],[..values.Select(static value=>new NativeProcedureValues([value]))],null));
    private static NativeProcedureLocal Read(string table,string column,string function,NativeExpression? predicate=null)=>new(new NativeProcedureAssignment(
        new(new(new("",table,table,[..new[]{column,"No"}.Distinct().Select(static name=>new NativeColumn(name,"System.Int32",name!="No"))],[]),[..predicate is null?Array.Empty<NativeQueryStage>():[new NativeFilter(predicate)],
            new NativeSelect([new("Value",new NativeGroupedAggregate(function,function=="COUNT"?null:Column(column),false))])]),[Column("Value")]),["n"]));
    private static NativeProcedureLocal Count(string table)=>Read(table,"V","COUNT");
    /// <summary>表 Work の Id を、番号の順に1行ずつ変数へ読む。</summary>
    private static NativeScalarStatement[] Each(string target,NativeScalarStatement[] body,NativeExpression? predicate=null)=>[
        new NativeProcedureCursorOpen("c",new(new(database.Tables[0],predicate is null?[]:[new NativeFilter(predicate)]),[Column("Id")]){Order=[new(0,false)]},1,false),
        new NativeProcedureWhile(Compare("==",Constant(1),Constant(1)),[new NativeProcedureCursorFetch("c",[target]),..body]),new NativeProcedureCursorClose("c")];
    private static NativeColumn Whole(string name)=>new(name,"System.Int32",false);
    private static OracleDefinition Written(NativeQueryDefinition definition,params (string Schema,string Table)[] triggered){
        var writer=new OracleWriter(new(null,database),new global::System.Collections.Generic.HashSet<(string,string,string)>{("dbo","Work","Code")}){UniqueIndexes=[("dbo","Rules","IX_Rules")],Triggered=new global::System.Collections.Generic.HashSet<(string,string)>(triggered)};
        string[] statements=[..writer.Object(definition,[])];
        return new(definition.Name,statements,writer.Results,[..definition.Parameters]);
    }
    private async Task<OracleServer> Create(NativeQueryDefinition[] procedures){
        OracleDefinition[] written=[..procedures.Select(static procedure=>Written(procedure))];
        foreach(var item in written){output.WriteLine(string.Join("\n",item.Statements));}
        var server=await OracleServer.CreateAsync(definitions,[],written);
        foreach(var (name,message) in server.Failures){output.WriteLine(name+" "+message);}
        return server;
    }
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
