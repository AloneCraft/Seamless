using Seamless.Database.Compilation;
using Seamless.Database.PostgreSql;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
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

    // ---- 結果の表をカーソルで返す手続き ----
    /// <summary>結果の表を2つ以上返す手続きと、行と 0 でない戻り値を返す手続きは、カーソルの名前を順に返す関数になること。</summary>
    [PostgreSqlFact,Trait("Category","LivePostgreSql")]
    public async Task ProceduresWithSeveralResultsReturnCursors(){
        NativeProcedureResult Codes()=>new(Rows([Column("Code"),Column("Id")],1,false),[new("Code","nvarchar(10)")]);
        NativeProcedureResult Stocks()=>new(Rows([Column("Stock"),Column("Id")],1,false),[new("Stock","int")]);
        NativeProcedureResult Value(int number)=>Result(Constant(number));
        var table=new NativeProcedureNumberedWorkTable(new("#t",[new("No","int",false,null),new("V","int",false,null)],[],[]),"No",1,1);
        var kept=new NativeProcedureResult(new(new(new("","#t","#t",[Whole("No"),Whole("V")],[]),[]),[Column("No"),Column("V")]){Order=[new(0,false)]},[new("No","int"),new("V","int")]);
        var one=Compare("==",id,Constant(1));
        NativeQueryDefinition[] items=[
            Procedure("Two",[],Result([new("A","int"),new("B","nvarchar(5)")],Constant(1),Constant("x")),Codes()),
            Procedure("WithStatus",[],Value(7),new NativeProcedureExit(Constant(2))),
            // 戻り値が 0 の道でも、最後の表は戻り値。
            Procedure("SomeStatus",[Input("id","int")],new NativeScalarIf(one,[Value(5),new NativeProcedureExit(Constant(9))],[]),Value(6)),
            // 前に返した表は、後の書き込みの前の値のまま。行数は、直前の表の行の数。
            Procedure("Snapshot",[],declareN,Stocks(),Update("Stock",Constant(50)),Stocks(),Set("n",rowCount),Result(n)),
            Procedure("Kept",[],table,Fill("#t",Constant(4),Constant(5)),kept,kept),
            // 経路で、表の数が違う。
            Procedure("Uneven",[Input("id","int")],new NativeScalarIf(one,[Value(1),Value(2)],[Value(3)])),
            Procedure("Early",[Input("id","int")],new NativeScalarIf(one,[new NativeProcedureExit(null)],[]),Value(1),Value(2)),
            Procedure("Through",[],Call("Returns"),Value(8)),
            Procedure("Broken",[],Result(Divide(Constant(1),Constant(0))),Value(1))
        ];
        await using var server=await this.Create([called.Single(static item=>item.Name=="Returns"),..items]);
        Assert.Empty(server.Failures);
        await server.Run("DELETE FROM dbo.\"Journal\";DELETE FROM dbo.\"Work\";INSERT INTO dbo.\"Work\"(\"Id\",\"Code\",\"Stock\") VALUES(1,'b',10),(2,'a',20);");
        await using var connection=server.Connect();
        await connection.OpenAsync();
        Assert.Equal("A,B:1,x|Code:b;a",await Sets("Two"));
        Assert.Equal("V0:7|@@return:2",await Sets("WithStatus"));
        Assert.Equal("V0:5|@@return:9",await Sets("SomeStatus","1"));
        Assert.Equal("V0:6|@@return:0",await Sets("SomeStatus","2"));
        // 2回呼んでも、前の呼び出しのカーソルを閉じていれば、同じ結果になる。
        for(var call=0;call<2;call++){Assert.Equal("No,V:1,4;2,5|No,V:1,4;2,5",await Sets("Kept"));}
        Assert.Equal("V0:1|V0:2",await Sets("Uneven","1"));
        Assert.Equal("V0:3",await Sets("Uneven","2"));
        Assert.Equal("",await Sets("Early","1"));
        Assert.Equal("V0:1|V0:2",await Sets("Early","2"));
        Assert.Equal("A,B:1,x|V0:8",await Sets("Through"));
        Assert.Equal("Stock:10;20|Stock:50;50|V0:2",await Sets("Snapshot"));
        // 表を読むときのエラーは、後で読むときではなく、手続きの呼び出しで起きる。
        await using(var command=new Npgsql.NpgsqlCommand("SELECT c::text FROM dbo.\"Broken\"() AS c",connection)){
            Assert.Equal("22012",(await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>command.ExecuteScalarAsync())).SqlState);
        }

        // 取引の中で呼び、返った名前の順に全部読んで、閉じる。
        async Task<string> Sets(string name,string arguments=""){
            await using var transaction=await connection.BeginTransactionAsync();
            var cursors=(await Read("SELECT c::text FROM dbo.\""+name+"\"("+arguments+") AS c")).Rows.Select(static row=>"\""+row.Replace("\"","\"\"",StringComparison.Ordinal)+"\"").ToArray();
            var sets=new List<string>();
            foreach(var cursor in cursors){
                var (columns,rows)=await Read("FETCH ALL FROM "+cursor);
                sets.Add(columns+":"+string.Join(";",rows));
            }
            foreach(var cursor in cursors){await Read("CLOSE "+cursor);}
            await transaction.CommitAsync();
            return string.Join("|",sets);
        }
        async Task<(string Columns,List<string> Rows)> Read(string sql){
            await using var command=new Npgsql.NpgsqlCommand(sql,connection);
            await using var reader=await command.ExecuteReaderAsync();
            var columns=string.Join(",",Enumerable.Range(0,reader.FieldCount).Select(reader.GetName));
            var rows=new List<string>();
            while(await reader.ReadAsync()){rows.Add(string.Join(",",Enumerable.Range(0,reader.FieldCount).Select(index=>Convert.ToString(reader.GetValue(index),global::System.Globalization.CultureInfo.InvariantCulture))));}
            return (columns,rows);
        }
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

    // ---- 照合して書く文と、番号の列 ----
    private static NativeSqlOperator Item(string name)=>new(NativeProcedureMerge.Item,[new NativeConstantExpression(name)]);
    private static NativeProcedureMerge Merge(NativeExpression on,params NativeMergeRule[] rules)=>new("dbo","Work",new(database.Tables[0],[]),on,[..rules]);
    private static NativeMergeRule Change(string column,NativeExpression value,NativeExpression? test=null)=>new(true,true,test,"Update",[column],[value]);
    private static NativeProcedureNumberedWorkTable Counted(string name,string type,decimal start,decimal step)=>new(new(name,[new("No",type,false,null),new("V","int",false,null)],[],[]),"No",start,step);
    private static NativeProcedureLocal Fill(string name,params NativeExpression[] values)=>new(new NativeProcedureInsertRows("",name,["V"],[..values.Select(static value=>new NativeProcedureValues([value]))],null));
    private static readonly NativeSqlOperator scopeIdentity=new("Function",[Constant("SCOPE_IDENTITY")]),lastIdentity=new("GlobalVariable",[Constant("IDENTITY")]);
    /// <summary>MERGE の当たらない決まりの値は計算せず、失敗すれば、その MERGE の書き込みが全部残らないこと。番号は、取り消しても、続けて呼んでも決まりどおりに付くこと。</summary>
    [PostgreSqlFact,Trait("Category","LivePostgreSql")]
    public async Task MergesAndNumbersFollowTheRulesOfSqlServer(){
        var same=Compare("==",Column("Id"),Item("Id"));
        var row=new NativeProcedureResult(new(new(new("","#t","#t",[Whole("No"),Whole("V")],[]),[]),[Column("No"),Column("V")]){Order=[new(0,false)]},[new("No","int"),new("V","int")]);
        (NativeQueryDefinition Definition,string Expected)[] items=[
            // 0 で割る値は、当たらない決まりにだけある。
            (Procedure("Unused",[],declareN,Merge(same,Change("Stock",Divide(Constant(1),Subtract(Column("Id"),Item("Id"))),Compare("==",Column("Id"),Constant(99))),Change("Stock",Item("Id"))),Set("n",rowCount),Result(n)),"行 '3'"),
            (Procedure("Divided",[],Merge(same,Change("Stock",Divide(Constant(1),Subtract(Column("Id"),Constant(2)))))),"エラー divideByZero"),
            // 3行とも消した後に、同じキーで足す。1つの文なので、参照している行があってもよい。
            (Procedure("Replaced",[],declareN,Merge(Compare("==",Column("Id"),Add(Item("Id"),Constant(100))),new(true,false,null,"Delete",[],[]),new(false,true,null,"Insert",["Id","Code","Stock"],[Item("Id"),Item("Code"),Constant(7)])),
                Set("n",rowCount),Result(n)),"行 '6'"),
            // 参照されている行だけが無くなると、文の終わりにエラーになる。
            (Procedure("Lost",[],Merge(Compare("==",Column("Id"),Add(Item("Id"),Constant(100))),new NativeMergeRule(true,false,null,"Delete",[],[]))),"エラー foreignKey"),
            // 主キーをずらす。参照されている行のキーが残れば通り、残らなければエラーになる。
            (Procedure("Shifted",[],declareN,Merge(same,Change("Id",Subtract(Constant(4),Column("Id")))),Set("n",rowCount),Result(n)),"行 '3'"),
            (Procedure("Moved",[],Merge(same,Change("Id",Add(Column("Id"),Constant(10))))),"エラー foreignKey"),
            (Procedure("Collided",[],Merge(same,Change("Id",Constant(8)))),"エラー duplicate"),
            // 番号を読んで、変数へ入れる。行を足さなければ、前の番号のまま残る。
            (Procedure("Scoped",[],declareN,Declare("x"),Counted("#t","int",7,3),Fill("#t",Constant(1),Constant(2)),Set("n",scopeIdentity),
                new NativeProcedureLocal(new NativeProcedureInsertRows("","#t",["V"],[],Rows([Column("Id")],0,false,Compare(">",Column("Id"),Constant(99))))),Set("x",lastIdentity),Result(n,x)),"行 '10'|'10'"),
            (Procedure("Unscoped",[],declareN,Set("n",scopeIdentity),Result(n)),"行 NULL"),
            (Procedure("AfterMerge",[],declareN,Counted("#t","int",1,1),Fill("#t",Constant(1)),Merge(same,Change("Stock",Constant(1)),new(false,true,null,"Insert",["Id","Code","Stock"],[Item("Id"),Item("Code"),Constant(7)])),Set("n",scopeIdentity),Result(n)),"行 NULL"),
            // TRY の中の失敗で行が消えても、番号は戻らない。
            (Procedure("Kept",[],Counted("#t","int",1,1),new NativeProcedureCatch([begin,Fill("#t",Constant(1),Constant(2)),new NativeProcedureThrow(Constant(50001),Constant("a"),Constant(1))],[new NativeScalarIf(Compare(">",new NativeSqlOperator("GlobalVariable",[Constant("TRANCOUNT")]),Constant(0)),[rollback],[])]),
                Fill("#t",Constant(3)),new NativeProcedureLocal(row)),"行 '3'|'3'"),
            // いちばん大きい番号まで付けられ、次はエラーになる。
            (Procedure("Last",[],Counted("#t","tinyint",254,1),Fill("#t",Constant(1),Constant(2)),new NativeProcedureLocal(row with{Columns=[new("No","tinyint"),new("V","int")]})),"行 '254'|'1'|行 '255'|'2'"),
            (Procedure("Beyond",[],Counted("#t","decimal(2,0)",-98,-1),Fill("#t",Constant(1),Constant(2),Constant(3))),"エラー overflow")
        ];
        NativeQueryDefinition[] others=[Procedure("Waits",[],Merge(same,Change("Stock",Add(Column("Stock"),Constant(1)),Compare("==",Column("Id"),Constant(3))))),
            Procedure("WaitsAndMoves",[],Merge(same,Change("Id",Constant(4),Compare("==",Column("Id"),Constant(3)))))];
        // 番号の列のある本物の表。書いた行の番号を、書いた後に読む。
        var numbered=Procedure("ScopedTable",[],declareN,new NativeProcedureInsertRows("dbo","OnlyNumbers",[],[],null),Set("n",scopeIdentity),Result(n));
        await using var server=await this.Create([..items.Select(static item=>item.Definition),..others,numbered],catalog);
        Assert.Empty(server.Failures);
        foreach(var (definition,expected) in items){
            Assert.Equal(definition.Name+" "+expected,definition.Name+" "+await Read(server,definition.Name,null));
        }
        // ほかの接続が書き換えている行は、確定を待ってから、新しい値で直す。
        foreach(var (name,start,expected) in new[]{("Waits",50,"51"),("WaitsAndMoves",60,"60")}){
            await using var first=server.Connect();
            await using var second=server.Connect();
            await first.OpenAsync();
            await second.OpenAsync();
            await Execute(first,"BEGIN");
            await Execute(first,"UPDATE dbo.\"Work\" SET \"Stock\"="+start+" WHERE \"Id\"=3");
            var waiting=Execute(second,"CALL dbo.\""+name+"\"()");
            // 待ち始めたことを、サーバーの一覧で確かめる。
            while(await Execute(first,"SELECT count(*) FROM pg_stat_activity WHERE datname=current_database() AND wait_event_type='Lock'") is 0L){Assert.False(waiting.IsCompleted);}
            await Execute(first,"COMMIT");
            await waiting;
            Assert.Equal(expected,Convert.ToString(await Execute(first,"SELECT \"Stock\" FROM dbo.\"Work\" WHERE \"Id\">=3"),global::System.Globalization.CultureInfo.InvariantCulture));
        }
        static async Task<object?> Execute(Npgsql.NpgsqlConnection connection,string sql){
            await using var command=new Npgsql.NpgsqlCommand(sql,connection);
            return await command.ExecuteScalarAsync();
        }
        Assert.Equal("5\n7\n",await server.Run("""
            CREATE TABLE dbo."OnlyNumbers"("Id" integer GENERATED ALWAYS AS IDENTITY(START WITH 5 INCREMENT BY 2) PRIMARY KEY);
            COPY (SELECT * FROM dbo."ScopedTable"()) TO STDOUT;COPY (SELECT * FROM dbo."ScopedTable"()) TO STDOUT;
            """));
        // 同じ接続で2回呼んでも、番号は初めから付く。
        Assert.Equal("10\t10\n10\t10\n",await server.Run("COPY (SELECT * FROM dbo.\"Scoped\"()) TO STDOUT;COPY (SELECT * FROM dbo.\"Scoped\"()) TO STDOUT;"));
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
            ("返さないとき",[declareN,new NativeScalarIf(Compare("==",n,Constant(1)),[Result(Constant(1))],[])]),
            ("返さないとき",[declareN,new NativeScalarIf(Compare("==",n,Constant(1)),[new NativeProcedureExit(null)],[]),Result(Constant(1))]),
            ("繰り返しの中で行を",[declareN,new NativeProcedureWhile(Compare("==",n,Constant(1)),[Result(Constant(1))])]),
            ("違う列を返す",[declareN,new NativeScalarIf(Compare("==",n,Constant(1)),[Result([new("A","int")],Constant(1))],[Result([new("B","int")],Constant(1))])]),
            ("CATCH の後も続く",[new NativeProcedureCatch([Result(Constant(1))],[])]),
            ("取り消す取引の中で行を返し",[begin,Result(Constant(1)),rollback,Result(Constant(2))]),
            ("カーソルで返す手続きを呼ぶ",[Call("TwoSets")]),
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
            ("を書き出せません",[Call("Unknown")]),
            ("表の決まりが分からない",[Merge(Compare("==",Column("Id"),Item("Id")),Change("Id",Item("Stock")))]),
            ("手続きの中だけの表への MERGE",[work("#t"),Merge(Compare("==",Column("Id"),Item("Id")),new NativeMergeRule(true,true,null,"Delete",[],[])) with{Schema="",Table="#t"}]),
            ("列を書かずに",[Merge(Compare("==",Column("Id"),Item("Id")),new NativeMergeRule(false,true,null,"Insert",[],[]))]),
            ("前の書き込みが",[insert,Merge(Compare("==",Column("Id"),Item("Id")),new NativeMergeRule(true,true,null,"Delete",[],[]))]),
            ("SCOPE_IDENTITY() を使って",[declareN,Set("n",lastIdentity)]),
            ("SCOPE_IDENTITY() を使って",[declareN,new NativeScalarIf(Compare("==",n,Constant(1)),[insert],[]),Set("n",lastIdentity)]),
            ("最後に付けた番号",[declareN,insert,Set("n",scopeIdentity)]),
            ("SET IDENTITY_INSERT",[new NativeProcedureExplicitNumbers("dbo","Work",true)]),
            ("番号の始まり",[Counted("#t","tinyint",256,1)])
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
        // 主キーを変える MERGE は、行を消して入れ直すので、参照する側の行も一緒に消える決まりがあれば断る。
        var moves=Procedure("Refused",[],Merge(Compare("==",Column("Id"),Item("Id")),Change("Id",Item("Stock"))));
        Assert.NotEmpty(Write(moves,catalog));
        Assert.Contains("一緒に消えるか",Assert.Throws<NotSupportedException>(()=>Write(moves,Described("CASCADE"))).Message,StringComparison.Ordinal);
        // トリガーも番号を付けることがあると、最後に付けた番号が分からない。
        var scoped=Procedure("Refused",[],declareN,new NativeProcedureInsertRows("dbo","OnlyNumbers",[],[],null),Set("n",scopeIdentity));
        Assert.Contains("トリガーも番号を",Assert.Throws<NotSupportedException>(()=>new PostgreSqlWriter(new(catalog,database)){Triggered=new global::System.Collections.Generic.HashSet<(string Schema,string Table)>{("dbo","OnlyNumbers")}}.Object(scoped,[])).Message,StringComparison.Ordinal);
        Assert.Contains("トリガーのある表への MERGE",Assert.Throws<NotSupportedException>(()=>new PostgreSqlWriter(new(catalog,database)){Triggered=new global::System.Collections.Generic.HashSet<(string Schema,string Table)>{("dbo","Work")}}.Object(moves,[])).Message,StringComparison.Ordinal);
        Assert.Contains("既定値の無い引数",Assert.Throws<NotSupportedException>(()=>Write(Procedure("Refused",[Input("a","int") with{DefaultValue=Constant(1)},Input("b","int")],insert))).Message,StringComparison.Ordinal);
        foreach(var results in new[]{1,2}){
            Assert.Contains("出力引数",Assert.Throws<NotSupportedException>(()=>Write(Procedure("Refused",[Input("a","int") with{IsOutput=true}],[..Enumerable.Repeat(Result(Constant(1)),results)]))).Message,StringComparison.Ordinal);
        }
        Assert.Contains("所有者",Assert.Throws<NotSupportedException>(()=>Write(Procedure("Refused",[],insert) with{ExecuteAsOwner=true})).Message,StringComparison.Ordinal);
    }

    /// <summary>外した既定値の列を省くと、黙って違う値が入る。その列に値を書く INSERT と MERGE だけを書く。</summary>
    [Fact,Trait("Category","Unit")]
    public void AnInsertWithoutALeftOutDefaultIsRefused(){
        static ColumnCatalog Column(int ordinal,string name,string type,string? value)=>new(ordinal,name,SqlServerTypeMapper.Map(type,false,(short)(type=="int"?4:8),(byte)(type=="int"?10:27),(byte)(type=="int"?0:7)),false,value){
            DefaultExpression=value is null?null:SqlServerConstraintExpression.Parse(value,check:false)};
        var defaults=new DatabaseCatalog("Defaults",[new("dbo",[new("Dated",[Column(0,"Id","int",null),Column(1,"Lost","datetime2","('01/02/2026')"),Column(2,"Kept","int","((7))")],new("PK_Dated",[new("Id",false)]))])]);
        NativeTable table=new("dbo","Dated","Dated",[Whole("Id"),new("Lost","System.DateTime",false),Whole("Kept")],["Id"]);
        var source=new NativeTypeSource(defaults,new("Defaults","",[table],[]));
        string Text(NativeScalarStatement statement)=>string.Join("\n",new PostgreSqlWriter(source).Object(Procedure("Add",[],statement),[]));
        NativeExpression[] Values(string[] columns)=>[..columns.Select(static name=>name=="Lost"?(NativeExpression)new NativeSqlOperator("Function",[Constant("SYSDATETIME")]):Constant(1))];
        NativeScalarStatement Insert(params string[] columns)=>new NativeProcedureInsertRows("dbo","Dated",[..columns],columns.Length==0?[]:[new([..Values(columns)])],null);
        NativeScalarStatement Put(params string[] columns)=>new NativeProcedureMerge("dbo","Dated",new(table,[]),Compare("==",new NativeColumnExpression("Id"),Item("Id")),[new(false,true,null,"Insert",[..columns],[..Values(columns)])]);
        foreach(var statement in new[]{Insert(),Insert("Id"),Insert("Id","Kept"),Put("Id","Kept")}){
            var error=Assert.Throws<NotSupportedException>(()=>Text(statement));
            Assert.Contains("既定値を書き出せなかった列を省く INSERT",error.Message,StringComparison.Ordinal);
            Assert.EndsWith("dbo.Dated.Lost",error.Message,StringComparison.Ordinal);
        }
        foreach(var statement in new[]{Insert("Id","Lost"),Put("Id","Lost")}){Assert.Contains("INSERT INTO",Text(statement),StringComparison.Ordinal);}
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
        new("dbo","Work","Work",[Whole("Id"),new("Code","System.String",false){LogicalMaximumLength=10},new("Amount","System.Decimal",true){FixedDecimalPrecision=9,FixedDecimalScale=2},Whole("Stock")],["Id"]){SourceFeatures="[]"},
        new("dbo","Journal","Journal",[Whole("Id"),Whole("WorkId"),new("Note","System.String",true){LogicalMaximumLength=20}],["Id"])
    ],[..called,Procedure("Itself",[],Call("Itself")),Procedure("TwoSets",[],Result(Constant(1)),Result(Constant(2))),Procedure("Unknown",[],new NativeProcedureRaise(Constant("a"),Constant(16),Constant(1),[]))]);
    private static NativeColumn Whole(string name)=>new(name,"System.Int32",false);
    // 表の決まりを読む目録。
    private static readonly DatabaseCatalog catalog=Described("NO_ACTION");
    private static DatabaseCatalog Described(string deleteAction){
        static ColumnCatalog Number(int ordinal,string name)=>new(ordinal,name,new DatabaseType(DatabaseTypeKind.Int32,false){SqlTypeName="int"},false);
        static ColumnCatalog Letters(int ordinal,string name,int length)=>new(ordinal,name,new DatabaseType(DatabaseTypeKind.String,name=="Note",length,SqlTypeName:"nvarchar"),false);
        return new("CrossProduct",[new("dbo",[
            new("Work",[Number(0,"Id"),Letters(1,"Code",10),new(2,"Amount",new DatabaseType(DatabaseTypeKind.Decimal,true,null,9,2){SqlTypeName="decimal"},false),Number(3,"Stock")],new("PK_Work",[new("Id",false)])),
            new("Journal",[Number(0,"Id"),Number(1,"WorkId"),Letters(2,"Note",20)],new("PK_Journal",[new("Id",false)]),foreignKeys:[new("FK_Journal","dbo","Work",[("WorkId","Id")],deleteAction,"NO_ACTION")]),
            new("OnlyNumbers",[Number(0,"Id") with{IsIdentity=true,IdentitySeed=5,IdentityIncrement=2}],new("PK_OnlyNumbers",[new("Id",false)]))])],CrossProductServer.Collation);
    }
    private static string[] Write(NativeQueryDefinition definition)=>Write(definition,null);
    private static string[] Write(NativeQueryDefinition definition,DatabaseCatalog? catalog)=>[..SqlWriter.Create(SqlVendor.PostgreSql,new(catalog,database)).Object(definition,[])];
    private async Task<PostgreSqlServer> Create(NativeQueryDefinition[] definitions,DatabaseCatalog? catalog=null){
        (string Name,string[] Statements)[] written=[..definitions.Select(definition=>(definition.Name,Write(definition,catalog)))];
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
    private static NativeSqlOperator Subtract(NativeExpression left,NativeExpression right)=>new("Subtract",[left,right]);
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
