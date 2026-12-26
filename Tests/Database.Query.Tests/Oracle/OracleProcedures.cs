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
            (Procedure("Present",[Input("code","nvarchar(30)")],Write(code)),new(){["code"]="a"},"戻り値 0|Journal 2")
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
        (string Reason,NativeScalarStatement[] Statements)[] items=[
            ("前の書き込みが",[insert,change]),
            ("前の書き込みが",[insert,Throw("a")]),
            ("前の書き込みが",[begin,insert,commit,change]),
            ("前の書き込みが",[insert,declareN,divide]),
            ("前の書き込みが",[declareN,Set("n",Constant(0)),new NativeProcedureWhile(Compare("<",n,Constant(3)),[insert,Set("n",Constant(3))])]),
            ("前の書き込みが",[new NativeProcedureCatch([insert,change],[new NativeProcedureThrow(null,null,null)])]),
            ("CATCH の最初で取り消さない",[new NativeProcedureCatch([begin,insert,commit],[])]),
            ("取引が始まっていないとき",[new NativeProcedureCatch([declareN,divide,begin,insert,commit],[rollback])]),
            ("取引か TRY の中にある TRY",[begin,new NativeProcedureCatch([insert],[]),commit]),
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
            ("ErrorNumber",[declareN,new NativeProcedureCatch([insert],[Set("n",new NativeSqlOperator("ErrorNumber",[]))])]),
            ("途中で切れる",[Throw(new string('あ',700))]),
            ("この文は",[new NativeProcedureRaise(Constant("a"),Constant(16),Constant(1),[])]),
            ("この文は",[new NativeProcedureCall("dbo","AddWork",[],null)]),
            // 空の文字列と NULL を見分けられない形。
            ("NULL を許す列へは",[new NativeProcedureInsertRows("dbo","Journal",["Id","WorkId","Note","Memo"],[new([Constant(2),Constant(1),Constant(""),Constant("a")])],null)]),
            ("空の文字列を持てない列へは",[Insert(Constant(4),Constant(""))]),
            ("必ず値の要る文字の列",[new NativeProcedureInsertRows("dbo","Journal",["Id","WorkId"],[new([Constant(2),Constant(1)])],null)]),
            ("見分けられない",[new NativeProcedureDeclare("t","nvarchar(5)"),new NativeScalarIf(Compare("==",Constant(1),Constant(1)),[Set("t",Constant(""))],[]),
                Result([new("T","nvarchar(5)")],new NativeParameterExpression("t"))]),
            ("CLOB",[new NativeProcedureDeclare("t","nvarchar(3000)")])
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

    // ---- 意味の並び ----
    private static readonly NativeDatabaseDefinition database=new("CrossProduct","",[
        new("dbo","Work","Work",[Whole("Id"),new("Code","System.String",false){LogicalMaximumLength=10},Whole("Stock")],["Id"]),
        new("dbo","Journal","Journal",[Whole("Id"),Whole("WorkId"),new("Note","System.String",true){LogicalMaximumLength=20},new("Memo","System.String",false){LogicalMaximumLength=20}],["Id"])
    ],[]);
    private static readonly string[] definitions=[
        "CREATE TABLE \"dbo\".\"Work\"(\"Id\" NUMBER(10) PRIMARY KEY,\"Code\" NVARCHAR2(10) NOT NULL,\"Stock\" NUMBER(10) NOT NULL)",
        "CREATE TABLE \"dbo\".\"Journal\"(\"Id\" NUMBER(10) PRIMARY KEY,\"WorkId\" NUMBER(10) NOT NULL,\"Note\" NVARCHAR2(20),\"Memo\" NVARCHAR2(20))"
    ];
    private static readonly CrossTable[] tables=[
        new("Work",["Id"],[new("Id","int","",false),new("Code","string","",false),new("Stock","int","",false)],[["1","one","10"],["2","two","5"],["3","three","0"]]),
        new("Journal",["Id"],[new("Id","int","",false),new("WorkId","int","",false),new("Note","string","",true),new("Memo","string","",true)],[["1","1","first","m"]])
    ];
    private static NativeColumn Whole(string name)=>new(name,"System.Int32",false);
    private static OracleDefinition Written(NativeQueryDefinition definition,params (string Schema,string Table)[] triggered){
        var writer=new OracleWriter(new(null,database),new global::System.Collections.Generic.HashSet<(string,string,string)>{("dbo","Work","Code")}){Triggered=new global::System.Collections.Generic.HashSet<(string,string)>(triggered)};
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
