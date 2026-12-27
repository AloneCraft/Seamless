using System.Collections.Immutable;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;

namespace Database.Verification.Tests;

// 自分自身を使う WITH。
public sealed partial class OracleProcedures{
    /// <summary>自分自身を使う WITH の形と答え。</summary>
    private static (string Name,string Table,NativeScalarStatement[] Statements,string Before,string Expected)[] RecursionItems(){
        const string chain="1,,1;2,1,2;3,2,3;4,3,4;5,2,5";
        var byParent=Compare("==",Column("Item1.ParentId"),Column("Item2.Id"));
        NativeRecursiveCte children(NativeExpression first)=>Repeated(Start("Nodes",first,("Id",Column("Id")),("Depth",Constant(0))),
            new NativeQuery(Known("Nodes"),[Joined(Previous("Id","Depth"),byParent),new NativeSelect([new("Id",Column("Item1.Id")),new("Depth",Add(Column("Item2.Depth"),Constant(1)))])]));
        return [
            // 段は100回まで。超えると、1行も入らない。
            ("Reached","Items",[Total(Count(101))],"","101,c,5151|"),
            ("Exceeded","Items",[Total(Count(102))],"","recursionLimit|"),
            ("Shorter","Items",[Total(Count(4,2))],"","recursionLimit|"),
            ("Limited","Items",[Total(Count(3,2))],"","3,c,6|"),
            ("Unlimited","Items",[Total(Count(3000,0))],"","3000,c,4501500|"),
            // 前の段と同じ値の行でも、循環とは見なさない。
            ("Same","Items",[Total(Counted(Previous("Id"),[],Column("Id"),3))],"","recursionLimit|"),
            ("Doubled","Items",[new NativeProcedureInsertRows("dbo","Log",["V"],[],new(Whole(Repeated(
                    new NativeQuery(null,[new NativeSelect([new("Id",Constant(1))]),new NativeSetOperation(One("Id"),"Concat")]){Singleton=0},
                    new NativeQuery(null,[new NativeFilter(Compare("<",Column("Id"),Constant(3))),new NativeSelect([new("Id",Add(Column("Id"),Constant(1)))])]){RecursiveSourceColumns=["Id"]})),[Column("Id")]))],"","|1,1,2,2,3,3"),
            // 親から子、子から親。前の段の行は、結合のどちら側でも読める。
            ("Down","Nodes",[new NativeProcedureInsertRows("dbo","Log",["V"],[],new(Whole(children(new NativeSqlOperator("IsNull",[Column("ParentId")]))),[Add(new NativeSqlOperator("Multiply",[Column("Depth"),Constant(100)]),Column("Id"))]))],chain,chain+"|1,102,203,205,304"),
            ("Up","Nodes",[new NativeProcedureInsertRows("dbo","Log",["V"],[],new(Whole(Repeated(Start("Nodes",Compare("==",Column("Id"),Constant(4)),("Id",Column("Id")),("ParentId",Column("ParentId"))),
                    new NativeQuery(null,[Joined(new NativeQuery(Known("Nodes"),[]),Compare("==",Column("Item1.ParentId"),Column("Item2.Id"))),new NativeSelect([new("Id",Column("Item2.Id")),new("ParentId",Column("Item2.ParentId"))])]){RecursiveSourceColumns=["Id","ParentId"]})),[Column("Id")]))],chain,chain+"|1,2,3,4"),
            // 自分を親に持つ行からの輪は、上限で止まる。
            ("Ring","Nodes",[new NativeProcedureInsertRows("dbo","Log",["V"],[],new(Whole(children(Compare("==",Column("Id"),Constant(1)))),[Column("Id")]))],"1,1,1;2,1,2","recursionLimit|1,1,1;2,1,2"),
            // 相手の無い行も残す結合と、3つの表の結合。
            ("Outer","Nodes",[new NativeProcedureInsertRows("dbo","Log",["V"],[],new(Whole(Repeated(One("Id"),
                    new NativeQuery(null,[new NativeJoin(new NativeQuery(Known("Nodes"),[]),[],true){On=Compare("==",Add(Column("Item1.Id"),Constant(3)),Column("Item2.Id"))},
                        new NativeFilter(Compare("<",Column("Item1.Id"),Constant(4))),new NativeSelect([new("Id",Add(Column("Item1.Id"),Constant(1)))])]){RecursiveSourceColumns=["Id"]})),[Column("Id")]))],chain,chain+"|1,2,3,4"),
            ("Three","Nodes",[new NativeProcedureInsertRows("dbo","Log",["V"],[],new(Whole(Repeated(One("Id"),
                    new NativeQuery(Known("Nodes"),[Joined(Previous("Id"),byParent),new NativeJoin(new NativeQuery(Known("Nodes"),[]),[],false){On=Compare("==",Column("Item1.Item1.Id"),Column("Item2.Id"))},
                        new NativeSelect([new("Id",Column("Item2.Id"))])]))),[Column("Id")]))],chain,chain+"|1,2,3,4,5"),
            // 変数へ入れる、1行ずつ読む、並べた先頭を取る。
            ("Assigned","Items",[declareN,new NativeProcedureAssignment(new(Whole(Count(6)),[Column("Id")]){Order=[new(0,false)]},["n"]),Logged(n)],"","|6"),
            ("Topmost","Items",[new NativeProcedureInsertRows("dbo","Log",["V"],[],new(Whole(Count(6)),[Column("Id")]){Order=[new(0,true)],Top=2})],"","|5,6"),
            ("Walked","Items",[declareN,new NativeProcedureDeclare("k","int"),Set("k",Constant(0)),new NativeProcedureCursorOpen("c",new(Whole(Count(3)),[Column("Id")]){Order=[new(0,true)]},1,false),
                new NativeProcedureWhile(Compare("==",Constant(1),Constant(1)),[new NativeProcedureCursorFetch("c",["n"]),Set("k",Add(new NativeSqlOperator("Multiply",[new NativeParameterExpression("k"),Constant(10)]),n))]),new NativeProcedureCursorClose("c"),Logged(new NativeParameterExpression("k"))],"","|321"),
            // 受け止めた番号。失敗した文の行だけが消える。
            ("CaughtDeep","Items",[new NativeProcedureCatch([Total(Count(200))],[Logged(errorNumber)])],"","|530"),
            // 文字。長さの決まった文字どうしをつなぎ、空の文字列と NULL を見分ける。
            ("Lettered","Items",[new NativeProcedureInsertRows("dbo","Items",["Id","Code","V"],[],new(Whole(Repeated(
                    new NativeQuery(null,[new NativeSelect([new("Id",Constant(1)),new("Code",Text(Constant("a")))])]){Singleton=0},
                    new NativeQuery(null,[new NativeFilter(Compare("<",Column("Id"),Constant(4))),new NativeSelect([new("Id",Add(Column("Id"),Constant(1))),new("Code",Text(Concat(Column("Code"),Constant("b"))))])]){RecursiveSourceColumns=["Id","Code"]})),
                    [Column("Id"),Column("Code"),new NativeSqlOperator("Len",[Column("Code")])]))],"","1,a,1;2,ab,2;3,abb,3;4,abbb,4|"),
            // 引数で決まる数。1つの取引の中で、取り消してから続ける。
            ("Undone","Items",[declareN,Set("n",Constant(3)),begin,save,new NativeProcedureInsertRows("dbo","Log",["V"],[],new(Whole(Count(n)),[Column("Id")])),undoHalf,Set("n",Constant(2)),new NativeProcedureInsertRows("dbo","Log",["V"],[],new(Whole(Count(n)),[Column("Id")])),commit],"","|1,2")
        ];
    }
    /// <summary>段の数の上限、同じ値の行、結合の向き、値の型が、SQL Server の決まりどおりになること。</summary>
    [OracleFact,Trait("Category","LiveOracle")]
    public async Task RecursionsFollowTheRulesOfSqlServer(){
        var items=RecursionItems();
        var written=items.Select(static item=>{try{return MergeWritten(Procedure(item.Name,[],item.Statements));}catch(NotSupportedException error){throw new InvalidOperationException(item.Name,error);}}).ToArray();
        foreach(var item in written){output.WriteLine(string.Join("\n",item.Statements));}
        await using var server=await OracleServer.CreateAsync(MergeTables(),[],written);
        Assert.True(server.Failures.Count==0,string.Join("\n",server.Failures));
        var different=new List<string>();
        foreach(var (name,table,_,before,expected) in items){
            for(var round=1;round<=2;round++){
                await Reset(server,(table,before));
                var error=await server.TryAsync("BEGIN \"dbo\".\""+name+"\"; END;");
                await server.Execute("BEGIN COMMIT; END;");
                var actual=error is null?await Rows(server,table)+"|"+(await Rows(server,"Log")).Replace(';',','):error+"|"+await Rows(server,table);
                if(actual!=expected){different.Add($"{name} {round}回目\n  期待 {expected}\n  Oracle {actual}");}
            }
        }
        Assert.True(different.Count==0,string.Join("\n",different));
    }

    private static readonly string[] carriedRows=[..new[]{"","1","2"}.SelectMany(static prefix=>new[]{"1||0||3|","2|2026-01-02 03:04:05.1234567|1|2.25|5000|.5","3||1|||"}.Select(row=>prefix+row))];
    private static NativeQueryDefinition Carried(){
        string[] names=["Id","Day","Flag","Price","Body","Rate"];
        var step=new NativeQuery(null,[new NativeFilter(Compare("<",Column("Id"),Constant(20))),new NativeSelect([new("Id",Add(Column("Id"),Constant(10))),..names.Skip(1).Select(static name=>new NativeProjection(name,Column(name)))])]){RecursiveSourceColumns=[..names]};
        var anchor=Start("Kinds",Compare("<",Column("Id"),Constant(10)),[..names.Select(static name=>(name,(NativeExpression)Column(name)))]);
        return Procedure("Carried",[],new NativeProcedureInsertRows("dbo","Kinds",[..names],[],new(Whole(Repeated(anchor,step)) with{Stages=[new NativeFilter(Compare(">",Column("Id"),Constant(10)))]},[..names.Select(Column)])));
    }
    /// <summary>日付、真偽、小数、長い文字の列を、NULL も含めて、次の段へそのまま運ぶこと。</summary>
    [OracleFact,Trait("Category","LiveOracle")]
    public async Task RecursionsCarryEveryKindOfValue(){
        var written=MergeWritten(Carried());
        output.WriteLine(string.Join("\n",written.Statements));
        await using var server=await OracleServer.CreateAsync(MergeTables(),[],[written]);
        Assert.Empty(server.Failures);
        await server.Execute("""
            DECLARE
                long_ NCLOB:=RPAD(TO_NCLOB(N'x'),5000,N'y');
            BEGIN
                INSERT INTO "dbo"."Kinds" VALUES(1,NULL,FALSE,NULL,N'one',NULL);
                INSERT INTO "dbo"."Kinds" VALUES(2,TIMESTAMP '2026-01-02 03:04:05.1234567',TRUE,2.25,long_,0.5);
                INSERT INTO "dbo"."Kinds" VALUES(3,NULL,TRUE,NULL,NULL,NULL);
                COMMIT;
            END;
            """);
        await server.Execute("BEGIN \"dbo\".\"Carried\"; COMMIT; END;");
        Assert.Equal(carriedRows,await server.ColumnAsync("""
            SELECT "Id"||'|'||TO_CHAR("Day",'YYYY-MM-DD HH24:MI:SS.FF7')||'|'||CASE WHEN "Flag" THEN 1 ELSE 0 END||'|'||TO_CHAR("Price")||'|'||DBMS_LOB.GETLENGTH("Body")||'|'||TO_CHAR(TO_NUMBER("Rate")) FROM "dbo"."Kinds" ORDER BY "Id"
            """));
    }

    /// <summary>Oracle の再帰で読めない形を、理由を付けて断ること。Oracle は要らない。</summary>
    [Fact,Trait("Category","Unit")]
    public void RecursionsThatOracleCannotReadAreRefused(){
        var next=new NativeSelect([new("Id",Add(Column("Id"),Constant(1)))]);
        (string Reason,NativeQuery Step)[] items=[
            ("前の段の行をまとめたり",Previous("Id") with{Stages=[new NativeGroup([Column("Id")]),next]}),
            ("前の段の行をまとめたり",Previous("Id") with{Stages=[new NativeSelect([new("Id",Column("Id"))]),next]}),
            ("前の段の行をまとめたり",new NativeQuery(Known("Nodes"),[new NativeJoin(Previous("Id"),[],true){On=Compare("==",Column("Item1.Id"),Column("Item2.Id"))},new NativeSelect([new("Id",Column("Item1.Id"))])])),
            ("前の段の行をまとめたり",new NativeQuery(Known("Nodes"),[Joined(Previous("Id") with{Stages=[next]},Compare("==",Column("Item1.Id"),Column("Item2.Id"))),new NativeSelect([new("Id",Column("Item1.Id"))])])),
            ("始まりの行と次の段の行とで違います",Previous("Id") with{Stages=[new NativeSelect([new("Id",new NativeSqlConversion("bigint",Column("Id")))])]})
        ];
        foreach(var (reason,step) in items){
            var error=Record.Exception(()=>MergeWritten(Procedure("Refused",[],new NativeProcedureInsertRows("dbo","Log",["V"],[],new(Whole(Repeated(One("Id"),step)),[Column("Id")])))));
            output.WriteLine(error?.Message??"断らない "+reason);
            Assert.Contains(reason,Assert.IsType<NotSupportedException>(error).Message,StringComparison.Ordinal);
        }
        // 回数切れの後は、SQL Server では取引を確定できない。取り消さずに続ける手続きは断る。
        var kept=Assert.Throws<NotSupportedException>(()=>MergeWritten(Procedure("Doomed",[],begin,new NativeProcedureCatch([new NativeProcedureInsertRows("dbo","Log",["V"],[],new(Whole(Count(200)),[Column("Id")]))],[Logged(Constant(1))]),commit)));
        output.WriteLine(kept.Message);
        Assert.Contains("確定できな",kept.Message,StringComparison.Ordinal);
    }

    // ---- 部品 ----
    // 行の数と合計を、表に1行で残す。
    private static NativeProcedureInsertRows Total(NativeRecursiveCte cte)=>new("dbo","Items",["Id","Code","V"],[],new(Whole(cte) with{Stages=[
        new NativeSelect([new("Rows",new NativeGroupedAggregate("COUNT",null,false)),new("Sum",new NativeGroupedAggregate("SUM",Column("Id"),false))])]},[Column("Rows"),Constant("c"),Column("Sum")]));
    private static NativeTable Known(string name)=>mergeDatabase.Tables.Single(table=>table.Name==name);
    private static NativeSqlConversion Text(NativeExpression value)=>new("nvarchar(10)",value);
    private static NativeRecursiveCte Repeated(NativeQuery anchor,NativeQuery step,int maximum=100)=>new(anchor,step,[..((NativeSelect)step.Stages[^1]).Columns.Select(static column=>column.Name)],maximum);
    private static NativeQuery Whole(NativeRecursiveCte cte)=>new(null,[]){RecursiveSourceColumns=cte.Columns,RecursiveCte=cte};
    private static NativeQuery Previous(params string[] columns)=>new(null,[]){RecursiveSourceColumns=[..columns]};
    private static NativeJoin Joined(NativeQuery right,NativeExpression on)=>new(right,[],false){On=on};
    private static NativeQuery One(string name)=>new(null,[new NativeSelect([new(name,Constant(1))])]){Singleton=0};
    private static NativeQuery Start(string table,NativeExpression filter,params (string Name,NativeExpression Value)[] columns)=>new(Known(table),[new NativeFilter(filter),new NativeSelect([..columns.Select(static column=>new NativeProjection(column.Name,column.Value))])]);
    /// <summary>1から last までの番号。</summary>
    private static NativeRecursiveCte Count(object last,int maximum=100)=>Counted(Previous("Id"),[new NativeFilter(Compare("<",Column("Id"),last as NativeExpression??Constant(last)))],Add(Column("Id"),Constant(1)),maximum);
    private static NativeRecursiveCte Counted(NativeQuery previous,ImmutableArray<NativeQueryStage> stages,NativeExpression value,int maximum)=>Repeated(One("Id"),previous with{Stages=stages.Add(new NativeSelect([new("Id",value)]))},maximum);
}
