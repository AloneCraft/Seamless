using Seamless.Database.Compilation;
using Seamless.Database.PostgreSql;
using Seamless.Database.Rdbms;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>共通の C# からまだ作れない手続きと、共通の正解に出てこない形を、意味の並びから書いて確かめる。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class PostgreSqlProcedures(ITestOutputHelper output){
    private static readonly NativeParameterExpression id=new("id"),code=new("code"),amount=new("amount"),stock=new("stock"),n=new("n"),x=new("x");
    private static readonly NativeProcedureDeclare declareN=new("n","int");
    private static readonly NativeSqlOperator rowCount=new("GlobalVariable",[Constant("ROWCOUNT")]);
    private static readonly NativeProcedureTransaction begin=new(NativeTransactionAction.Begin),commit=new(NativeTransactionAction.Commit),rollback=new(NativeTransactionAction.Rollback);

    private static NativeProcedureCall Call(string name,params NativeExpression[] values)=>new("dbo",name,[..values.Select(static value=>new NativeProcedureArgument(null,value,false))],null);

    // ---- 共通の正解がある手続き ----
    private static readonly NativeQueryDefinition[] common=[
        Procedure("AddWork",[Input("id","int"),Input("code","nvarchar(30)"),Input("amount","decimal(9,2)"),Input("stock","int")],
            Insert("Work",["Id","Code","Amount","Stock"],id,code,amount,stock)),
        Procedure("AddJournal",[Input("id","int"),Input("work","int")],Insert("Journal",["Id","WorkId","Note"],id,new NativeParameterExpression("work"),Constant("added"))),
        Procedure("AddAndReturn",[Input("a","int"),Input("b","int") with{DefaultValue=Constant(5)},Input("sum","int") with{IsOutput=true}],
            new NativeScalarSet("sum",Add(new NativeParameterExpression("a"),new NativeParameterExpression("b"))),
            new NativeScalarIf(new NativeBinaryExpression(">",new NativeParameterExpression("sum"),Constant(10)){UsesSqlNullSemantics=true},[new NativeProcedureExit(Constant(1))],[]),
            new NativeProcedureExit(Constant(0)))
    ];
    // ほかの手続きから呼ぶ手続き。
    private static readonly NativeQueryDefinition[] called=[..common,
        Procedure("InTransaction",[],begin,Insert("Work",["Id","Code","Stock"],Constant(4),Constant("four"),Constant(1)),commit),
        Procedure("Returns",[],Result([new("A","int"),new("B","nvarchar(5)")],Constant(1),Constant("x")))];
    [PostgreSqlFact,Trait("Category","LivePostgreSql")]
    public async Task ProceduresGiveTheAnswersOfSqlServer(){
        await using var server=await this.Create(common);
        foreach(var item in CrossProductFiles.Answers().Cases.Where(static item=>common.Any(definition=>definition.Name==item.Name))){
            foreach(var call in item.Calls){
                var difference=CrossProductFiles.Difference(call.Stopped??call.Answer,await server.AskAsync(item,call.Arguments));
                Assert.True(difference is null,item.Name+" "+string.Join(",",call.Arguments!)+"\n"+difference);
            }
        }
    }

    // ---- SQL Server の決まりから答えの決まる形 ----
    [PostgreSqlFact,Trait("Category","LivePostgreSql")]
    public async Task StatementsFollowTheRulesOfSqlServer(){
        (NativeQueryDefinition Definition,Dictionary<string,string?>? Arguments,string Expected)[] items=[
            // 1から5を足す。3は飛ばし、5で抜ける。
            (Procedure("Loops",[],declareN,Declare("x"),Set("n",Constant(0)),Set("x",Constant(0)),
                new NativeProcedureWhile(Compare("<",n,Constant(9)),[Set("n",Add(n,Constant(1))),new NativeScalarIf(Compare("==",n,Constant(3)),[new NativeProcedureLoopExit(true)],[]),
                    new NativeScalarIf(Compare("==",n,Constant(5)),[new NativeProcedureLoopExit(false)],[]),Set("x",Add(x,n))]),Result(x)),null,"行 '7'"),
            // 行が多ければ最後の行の値。行数も数える。
            (Procedure("LastRow",[],declareN,Declare("x"),Assign("x",Column("Stock"),"Id",descending:false),Set("n",rowCount),Result(x,n)),null,"行 '0'|'3'"),
            (Procedure("NoRow",[Input("id","int")],declareN,Declare("x"),Set("x",Constant(8)),Assign("x",Column("Stock"),"Id",false,Compare("==",Column("Id"),id)),Set("n",rowCount),Result(x,n)),
                new(){["id"]="99"},"行 '8'|'0'"),
            // 取り消した区間の書き込みは残らず、変数は残る。
            (Procedure("Undone",[],declareN,begin,new NativeProcedureDelete("dbo","Journal",null),new NativeProcedureDelete("dbo","Work",null),Set("n",rowCount),rollback,Result(n)),null,"行 '3'"),
            // 取り消す区間の中で返した行は、取り消した後も残る。
            (Procedure("UndoneResult",[],begin,new NativeProcedureDelete("dbo","Journal",null),Result(Rows([Column("Id")],0,true) with{Top=1},"Id"),rollback),null,"行 '3'"),
            // TRY の最後の1文だけが書き込む形は、受け取ったエラーの後も続く。
            (Procedure("Caught",[Input("id","int")],declareN,Set("n",Constant(1)),
                new NativeProcedureCatch([Insert("Work",["Id","Code","Stock"],id,Constant("new"),Constant(1))],[Set("n",Constant(2))]),Result(n)),new(){["id"]="1"},"行 '2'"),
            (Procedure("Written",[Input("id","int")],declareN,Set("n",Constant(1)),
                new NativeProcedureCatch([Insert("Work",["Id","Code","Stock"],id,Constant("new"),Constant(1))],[Set("n",Constant(2))]),Result(n)),new(){["id"]="7"},"行 '1'|Work 4"),
            // 引数と同じ名前の列を返す。
            (Procedure("SameName",[Input("id","int")],Result([new("id","int")],id)),new(){["id"]="6"},"行 '6'"),
            // 列の長さは UTF-16 で数える。はみ出すのが空白だけなら切る。
            (Procedure("Long",[Input("code","nvarchar(30)")],Insert("Work",["Id","Code","Stock"],Constant(8),code,Constant(1))),new(){["code"]="😀😀😀😀😀"},"戻り値 0|Work 4"),
            (Procedure("Longer",[Input("code","nvarchar(30)")],Insert("Work",["Id","Code","Stock"],Constant(8),code,Constant(1))),new(){["code"]="😀😀😀😀😀a"},"エラー tooLong"),
            (Procedure("Spaces",[Input("code","nvarchar(30)")],Insert("Work",["Id","Code","Stock"],Constant(8),code,Constant(1))),new(){["code"]="0123456789   "},"戻り値 0|Work 4"),
            // NULL を返そうとすると 0 になる。
            (Procedure("NullStatus",[Input("id","int")],new NativeProcedureExit(id)),new(){["id"]=null},"戻り値 0"),
            (Procedure("Status",[Input("id","int")],new NativeProcedureExit(id)),new(){["id"]="-3"},"戻り値 -3"),
            // 行を読んで、並べた先頭の分だけを足す。
            (Procedure("Copied",[],new NativeProcedureInsertRows("dbo","Journal",["Id","WorkId","Note"],[],
                Rows([Add(Column("Id"),Constant(10)),Column("Id"),Column("Code"),Column("Stock")],3,true) with{Top=2})),null,"戻り値 0|Journal 3")
        ];
        await using var server=await this.Create([..items.Select(static item=>item.Definition)]);
        Assert.Empty(server.Failures);
        foreach(var (definition,arguments,expected) in items){
            Assert.Equal(definition.Name+" "+expected,definition.Name+" "+await Read(server,definition.Name,arguments));
        }
    }
    // 返した行か戻り値と、行の数の変わった表。
    private static async Task<string> Read(PostgreSqlServer server,string name,Dictionary<string,string?>? arguments){
        var answer=await server.AskAsync(new(name,"","procedure","",[]),arguments,true);
        var parts=new List<string>();
        if(answer.Error is{} error){parts.Add("エラー "+error.Kind);}
        else if(answer.Results is [var set]){parts.AddRange(set.Rows.Select(static row=>"行 "+CrossValue.Row(row)));}
        else{parts.Add("戻り値 "+answer.Returned);}
        foreach(var (table,count) in new[]{("Work",3),("Journal",1)}){if(answer.Tables![table].Length!=count){parts.Add($"{table} {answer.Tables[table].Length}");}}
        return string.Join("|",parts);
    }

    // ---- 手続きから呼ぶ手続き ----
    /// <summary>引数の省略、出力引数、戻り値、返す行、失敗を、呼び出した先から受け取ること。</summary>
    [PostgreSqlFact,Trait("Category","LivePostgreSql")]
    public async Task CalledProceduresPassTheirValues(){
        var (sum,answer)=(new NativeParameterExpression("sum"),new NativeParameterExpression("answer"));
        NativeProcedureArgument One(string name,NativeExpression value,bool output=false)=>new("@"+name,value,output);
        (NativeQueryDefinition Definition,string Expected)[] items=[
            // 省いた b は、既定の 5 になる。10 を超えたときだけ 1 を返す。
            (Procedure("Omitted",[],Declare("sum"),Declare("answer"),new NativeProcedureCall("dbo","AddAndReturn",[One("a",Constant(3)),One("sum",sum,true)],"answer"),Result(sum,answer)),"行 '8'|'0'"),
            (Procedure("Given",[],Declare("sum"),Declare("answer"),new NativeProcedureCall("dbo","AddAndReturn",[new(null,Constant(6),false),new(null,Constant(7),false),new(null,sum,true)],"answer"),Result(sum,answer)),"行 '13'|'1'"),
            // OUTPUT を付けずに渡した変数は、変わらない。
            (Procedure("Ignored",[],Declare("sum"),Set("sum",Constant(4)),new NativeProcedureCall("dbo","AddAndReturn",[One("a",Constant(3)),One("sum",sum)],null),Result(sum)),"行 '4'"),
            (Procedure("Written",[],Call("AddJournal",Constant(9),Constant(1))),"戻り値 0|Journal 2"),
            (Procedure("Together",[],begin,Insert("Work",["Id","Code","Stock"],Constant(4),Constant("four"),Constant(1)),Call("AddJournal",Constant(9),Constant(4)),commit),"戻り値 0|Work 4|Journal 2"),
            (Procedure("Transacted",[],Call("InTransaction")),"戻り値 0|Work 4"),
            // 呼び出した先の失敗を受け取ると、書き込みは残らない。
            (Procedure("Failed",[],declareN,Set("n",Constant(1)),new NativeProcedureCatch([Call("AddJournal",Constant(9),Constant(999))],[Set("n",Constant(2))]),Result(n)),"行 '2'"),
            (Procedure("Passed",[],Call("Returns")),"行 '1'|'x'"),
            // 列を書かない INSERT。既定値の無い必須の列があるので、NULL を入れられないエラーになる。
            (Procedure("Blank",[],new NativeProcedureInsertRows("dbo","Work",[],[],null)),"エラー notNull")
        ];
        var numbered=Procedure("Numbered",[],new NativeProcedureInsertRows("dbo","OnlyNumbers",[],[],null));
        await using var server=await this.Create([..called,..items.Select(static item=>item.Definition),numbered]);
        Assert.Empty(server.Failures);
        foreach(var (definition,expected) in items){
            Assert.Equal(definition.Name+" "+expected,definition.Name+" "+await Read(server,definition.Name,null));
        }
        // 番号の列だけの表。列を書かない INSERT は、呼ぶたびに次の番号を付ける。
        Assert.Equal("5\n7\n",await server.Run("""
            CREATE TABLE dbo."OnlyNumbers"("Id" integer GENERATED BY DEFAULT AS IDENTITY(START WITH 5 INCREMENT BY 2) PRIMARY KEY);
            CALL dbo."Numbered"();CALL dbo."Numbered"();
            COPY (SELECT "Id" FROM dbo."OnlyNumbers" ORDER BY 1) TO STDOUT;
            """));
    }

    // ---- 断る形 ----
    /// <summary>失敗したときに残る行や、返す結果が違ってしまう形を、理由を付けて断ること。PostgreSQL は要らない。</summary>
    [Fact,Trait("Category","Unit")]
    public void ProceduresWithoutTheSameAnswerAreRefused(){
        var insert=Insert("Work",["Id","Code","Stock"],Constant(4),Constant("four"),Constant(1));
        var change=Update("Stock",Constant(2));
        var thrown=new NativeProcedureThrow(Constant(50001),Constant("a"),Constant(1));
        var undo=new NativeScalarIf(Compare("==",n,Constant(1)),[rollback],[]);
        NativeProcedureWorkTable work(string name)=>new(name,[new("Id","int",false,null)],[],[]);
        NativeProcedureLocal fill(string name)=>new(new NativeProcedureInsertRows("",name,["Id"],[new([Constant(1)])],null));
        (string Reason,NativeScalarStatement[] Statements)[] items=[
            ("前の書き込みが",[insert,change]),
            ("前の書き込みが",[insert,thrown]),
            ("前の書き込みが",[begin,insert,commit,change]),
            ("前の書き込みが",[insert,declareN,Set("n",Divide(Constant(1),Constant(0)))]),
            ("前の書き込みが",[declareN,Set("n",Constant(0)),new NativeProcedureWhile(Compare("<",n,Constant(3)),[insert,Set("n",Constant(3))])]),
            ("前の書き込みが",[new NativeProcedureCatch([insert,change],[])]),
            ("前の書き込みが",[insert,new NativeProcedureCatch([change],[new NativeProcedureThrow(null,null,null)])]),
            ("CATCH の最初で取り消さない",[new NativeProcedureCatch([begin,insert,commit],[])]),
            ("表変数へ書く",[work("@t"),begin,fill("@t"),rollback]),
            ("表変数へ書く",[work("@t"),new NativeProcedureCatch([begin,fill("@t"),commit],[rollback])]),
            ("前の書き込みが",[work("#t"),new NativeProcedureCatch([fill("#t"),change],[])]),
            ("TRY の中で作る一時表",[new NativeProcedureCatch([work("#t")],[])]),
            ("TRY の中で作る一時表",[declareN,Set("n",Constant(0)),new NativeProcedureWhile(Compare("<",n,Constant(3)),[work("#t"),Set("n",Constant(3))])]),
            ("取引が始まっていないとき",[new NativeProcedureCatch([declareN,Set("n",Divide(Constant(1),Constant(0))),begin,insert,commit],[rollback])]),
            ("もう一度取引を始める",[begin,begin,insert,commit,commit]),
            ("開いたまま終わる",[begin,insert]),
            ("対応しない",[insert,commit]),
            ("場合によって取引を",[declareN,begin,insert,new NativeScalarIf(Compare("==",n,Constant(1)),[commit],[]),commit]),
            ("同じ並びの中にある",[declareN,begin,insert,undo]),
            ("2つ以上返す",[Result(Constant(1)),Result(Constant(2))]),
            ("返さないとき",[declareN,new NativeScalarIf(Compare("==",n,Constant(1)),[Result(Constant(1))],[])]),
            ("返さないとき",[declareN,new NativeScalarIf(Compare("==",n,Constant(1)),[new NativeProcedureExit(null)],[]),Result(Constant(1))]),
            ("繰り返しの中で行を",[declareN,new NativeProcedureWhile(Compare("==",n,Constant(1)),[Result(Constant(1))])]),
            ("違う列を返す",[declareN,new NativeScalarIf(Compare("==",n,Constant(1)),[Result([new("A","int")],Constant(1))],[Result([new("B","int")],Constant(1))])]),
            ("CATCH の後も続く",[new NativeProcedureCatch([Result(Constant(1))],[])]),
            ("0 でない戻り値も",[Result(Constant(1)),new NativeProcedureExit(Constant(2))]),
            ("名前の無い列",[Result([new("","int")],Constant(1))]),
            ("同じ名前の列",[Result([new("A","int"),new("A","int")],Constant(1),Constant(2))]),
            ("一意の列を",[Update("Id",Add(Column("Id"),Constant(1)))]),
            ("一意の列を",[Update("Code",Column("Code"))]),
            ("@@ROWCOUNT",[declareN,insert,Set("n",Constant(1)),Set("n",rowCount)]),
            ("@@ROWCOUNT",[declareN,insert,new NativeScalarIf(Compare("==",n,Constant(1)),[Set("n",rowCount)],[])]),
            ("同じ文の中で読む",[Declare("x"),Assign("x",Add(x,Column("Stock")),"Id",false)]),
            ("ErrorNumber",[declareN,new NativeProcedureCatch([insert],[Set("n",new NativeSqlOperator("ErrorNumber",[]))])]),
            ("この文は",[new NativeProcedureRaise(Constant("a"),Constant(16),Constant(1),[])]),
            ("呼び出す手続きの宣言",[new NativeProcedureCall("dbo","Nowhere",[],null)]),
            ("省けない引数",[new NativeProcedureCall("dbo","AddWork",[],null)]),
            ("引数と合いません",[new NativeProcedureCall("dbo","AddJournal",[new("@other",Constant(1),false)],null)]),
            ("前の書き込みが",[insert,Call("AddJournal",Constant(9),Constant(1))]),
            ("前の書き込みが",[Call("AddJournal",Constant(9),Constant(1)),insert]),
            ("もう一度取引を始める",[begin,Call("InTransaction"),commit]),
            ("CATCH の最初で取り消さない",[new NativeProcedureCatch([Call("InTransaction")],[])]),
            ("互いを呼び合う",[Call("Itself")]),
            ("2つ以上返す",[Result(Constant(1)),Call("Returns")]),
            ("を書き出せません",[Call("Unknown")])
        ];
        foreach(var (reason,statements) in items){
            var error=Assert.Throws<NotSupportedException>(()=>Write(Procedure("Refused",[],statements)));
            output.WriteLine(error.Message);
            Assert.Contains(reason,error.Message,StringComparison.Ordinal);
        }
        // トリガーの失敗は、SQL Server では取引の全体を取り消す。CATCH の最初で取り消していれば、どちらの製品でも同じになる。
        foreach(var (handler,refused) in new[]{(new NativeScalarStatement[]{},true),([new NativeScalarIf(Compare(">",new NativeSqlOperator("GlobalVariable",[Constant("TRANCOUNT")]),Constant(0)),[rollback],[])],false)}){
            string[] Written()=>[..new PostgreSqlWriter(new(null,database)){Triggered=new global::System.Collections.Generic.HashSet<(string Schema,string Table)>{("dbo","Work")}}.Object(Procedure("Guarded",[],new NativeProcedureCatch([insert],[..handler])),[])];
            if(refused){Assert.Contains("トリガーのある表",Assert.Throws<NotSupportedException>(Written).Message);}else{Assert.NotEmpty(Written());}
        }
        Assert.Contains("既定値の無い引数",Assert.Throws<NotSupportedException>(()=>Write(Procedure("Refused",[Input("a","int") with{DefaultValue=Constant(1)},Input("b","int")],insert))).Message,StringComparison.Ordinal);
        Assert.Contains("出力引数",Assert.Throws<NotSupportedException>(()=>Write(Procedure("Refused",[Input("a","int") with{IsOutput=true}],Result(Constant(1))))).Message,StringComparison.Ordinal);
        Assert.Contains("所有者",Assert.Throws<NotSupportedException>(()=>Write(Procedure("Refused",[],insert) with{ExecuteAsOwner=true})).Message,StringComparison.Ordinal);
    }

    /// <summary>まとめて書き出す SQL に、書いた文の中で使う補助の物も入ること。PostgreSQL は要らない。</summary>
    [Fact,Trait("Category","Unit")]
    public void GeneratedSqlContainsTheSupportObjects(){
        var generated=new VendorSqlGenerator().Generate(database with{Tables=[],Queries=[common[0]]},SqlVendor.PostgreSql);
        Assert.Single(generated.Diagnostics);
        var plain=database with{Tables=[..database.Tables.Select(static table=>table with{SourceFeatures=null})],Queries=[common[0]]};
        generated=new VendorSqlGenerator().Generate(plain,SqlVendor.PostgreSql);
        output.WriteLine(generated.SchemaSql);
        Assert.Empty(generated.Diagnostics);
        Assert.Equal("CREATE SCHEMA seamless;",generated.Statements[0]);
        Assert.Single(generated.Statements,static statement=>statement.StartsWith("CREATE FUNCTION seamless.to_length(",StringComparison.Ordinal));
        Assert.StartsWith("CREATE PROCEDURE \"dbo\".\"AddWork\"(",generated.Statements[^1],StringComparison.Ordinal);
    }

    // ---- 意味の並び ----
    private static readonly NativeDatabaseDefinition database=new("CrossProduct","",[
        new("dbo","Work","Work",[Whole("Id"),new("Code","System.String",false){TextCapacity=10},new("Amount","System.Decimal",true){FixedDecimalPrecision=9,FixedDecimalScale=2},Whole("Stock")],["Id"]){SourceFeatures="[]"},
        new("dbo","Journal","Journal",[Whole("Id"),Whole("WorkId"),new("Note","System.String",true){TextCapacity=20}],["Id"])
    ],[..called,Procedure("Itself",[],Call("Itself")),Procedure("Unknown",[],new NativeProcedureRaise(Constant("a"),Constant(16),Constant(1),[]))]);
    private static NativeColumn Whole(string name)=>new(name,"System.Int32",false);
    private static string[] Write(NativeQueryDefinition definition)=>[..SqlWriter.Create(SqlVendor.PostgreSql,new(null,database)).Object(definition,[])];
    private async Task<PostgreSqlServer> Create(NativeQueryDefinition[] definitions){
        (string Name,string[] Statements)[] written=[..definitions.Select(static definition=>(definition.Name,Write(definition)))];
        foreach(var (_,statements) in written){output.WriteLine(string.Join("\n",statements));}
        var server=await PostgreSqlServer.CreateAsync(CrossProductFiles.Tables(),written);
        foreach(var (name,message) in server.Failures){output.WriteLine(name+" "+message);}
        return server;
    }
    private static NativeQueryDefinition Procedure(string name,NativeParameter[] parameters,params NativeScalarStatement[] statements)=>
        new(name,"dbo",[..parameters],new(null,[]),new("",0,0,0,0)){IsProcedure=true,ProcedureStatements=[new NativeProcedureOption(NativeProcedureSetting.SuppressRowCount,true),..statements]};
    private static NativeParameter Input(string name,string type)=>new(name,"",true){SqlServerType=type};
    private static NativeConstantExpression Constant(object? value)=>new(value);
    private static NativeColumnExpression Column(string name)=>new(name);
    private static NativeSqlOperator Add(NativeExpression left,NativeExpression right)=>new("Add",[left,right]);
    private static NativeSqlOperator Divide(NativeExpression left,NativeExpression right)=>new("Divide",[left,right]);
    private static NativeBinaryExpression Compare(string operation,NativeExpression left,NativeExpression right)=>new(operation,left,right){UsesSqlNullSemantics=true};
    private static NativeProcedureDeclare Declare(string name)=>new(name,"int");
    private static NativeScalarSet Set(string name,NativeExpression value)=>new(name,value);
    private static NativeProcedureInsertRows Insert(string table,string[] columns,params NativeExpression[] values)=>new("dbo",table,[..columns],[new([..values])],null);
    private static NativeProcedureUpdate Update(string column,NativeExpression value)=>new("dbo","Work",[column],[value],null);
    private static NativeProcedureRows Rows(NativeExpression[] items,int order,bool descending,NativeExpression? predicate=null)=>
        new(new(database.Tables[0],predicate is null?[]:[new NativeFilter(predicate)]),[..items]){Order=[new(order,descending)]};
    private static NativeProcedureAssignment Assign(string target,NativeExpression value,string order,bool descending,NativeExpression? predicate=null)=>new(Rows([value,Column(order)],1,descending,predicate),[target]);
    private static NativeProcedureResult Result(params NativeExpression[] values)=>Result([..values.Select(static (_,index)=>new NativeProcedureColumn("V"+index,"int"))],values);
    private static NativeProcedureResult Result(NativeProcedureRows rows,string name)=>new(rows,[new(name,"int")]);
    private static NativeProcedureResult Result(NativeProcedureColumn[] columns,params NativeExpression[] values)=>new(new(new(null,[]){Singleton=0},[..values]),[..columns]);
}
