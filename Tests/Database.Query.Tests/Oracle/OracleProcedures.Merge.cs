using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Oracle;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;

namespace Database.Verification.Tests;

// 照合して書く文(MERGE)。
public sealed partial class OracleProcedures{
    /// <summary>MERGE の形と答え。refused は、書く順で結果が変わるため、Oracle では止める形。</summary>
    private static (string Name,string Table,NativeScalarStatement[] Statements,string Feed,string Before,string Expected)[] MergeItems(){
        // 表の行は「番号,…」。Items は 番号,Code,V、Nodes は 番号,親,V、Parts は 番号,相手、Feed は N,Code,V。
        const string three="1,a,1;2,b,2;3,c,3";
        var byId=Compare("==",Column("Id"),From("N"));
        var gone=Rule(true,false,null,"Delete");
        var add=Rule(false,true,null,"Insert",("Id",From("N")),("Code",From("Code")),("V",From("V")));
        var raise=Rule(true,true,null,"Update",("V",From("V")));
        return [
            // 同じ行を2回直せば、値が同じでもエラー。条件で1つに絞られれば通る。
            ("Twice","Items",[Into("Items",byId,raise)],"1,x,9;1,y,9",three,"mergeTwice|"+three),
            ("Narrowed","Items",[Into("Items",byId,raise with{Test=Compare("==",From("Code"),Constant("y"))})],"1,x,8;1,y,9",three,"1,a,9;2,b,2;3,c,3|1"),
            ("UpdatedAndDeleted","Items",[Into("Items",byId,raise with{Test=Compare("==",From("V"),Constant(8))},Rule(true,true,null,"Delete"))],"1,x,8;1,y,9",three,"mergeTwice|"+three),
            ("DeletedTwice","Items",[Into("Items",byId,Rule(true,true,null,"Delete"))],"1,x,8;1,y,9;2,z,1",three,"3,c,3|2"),
            // 表に無い行が相手に2つあれば、2つとも足す。
            ("AddedTwice","Feed",[Into("Feed",Compare("==",Column("N"),Add(From("N"),Constant(5))),Rule(false,true,null,"Insert",("N",Add(From("N"),Constant(5))),("V",Constant(7))))],"1,x,8;1,y,9",three,"1,x,8;1,y,9;6,,7;6,,7|2"),
            ("SameNewKey","Items",[Into("Items",byId,add)],"4,x,8;4,y,9",three,"duplicate|"+three),
            // 決まりは上から見る。条件が「不明」なら、次の決まりへ進む。NULL どうしは合わない。
            ("Ordered","Items",[Into("Items",byId,Rule(true,true,Compare(">",From("V"),Constant(5)),"Update",("V",Constant(100))),Rule(true,true,Compare(">",Column("V"),Constant(1)),"Delete"),Rule(true,true,null,"Update",("Code",Constant("z"))),
                Rule(false,true,Compare(">",From("V"),Constant(5)),"Insert",("Id",From("N")),("Code",Constant("n")),("V",Constant(0))),add,gone)],"1,x,;2,y,;3,z,6;4,p,6;5,q,",three+";6,f,6","1,z,1;3,c,100;4,n,0;5,q,|6"),
            ("Nulls","Items",[Into("Items",Compare("==",Column("V"),From("V")),Rule(true,true,null,"Update",("Code",Constant("z"))),gone)],"1,x,;2,y,2","1,a,;2,b,2","2,z,2|2"),
            // 文字は、後ろの空白を無視して照合する。文字の値は、列の長さを調べる。
            ("Texts","Items",[Into("Items",Compare("==",Column("Code"),From("Code")),raise,Rule(false,true,null,"Insert",("Id",From("N")),("Code",From("Code"))))],"7,a  ,5;8,q,6",three,"1,a,5;2,b,2;3,c,3;8,q,|2"),
            ("TooLong","Items",[Into("Items",byId,Rule(true,true,null,"Update",("Code",Concat(From("Code"),Constant("0123")))))],"1,xy,5;2,z,6",three,"tooLong|"+three),
            // 照合に使う列と、一意の列を入れ替える。
            ("Swapped","Items",[Into("Items",byId,Rule(true,true,null,"Update",("Id",From("V")),("Code",From("Code"))))],"1,b,2;2,a,1",three,"1,a,2;2,b,1;3,c,3|2"),
            ("Freed","Items",[Into("Items",byId,Rule(true,true,null,"Update",("Code",From("Code"))),add)],"1,z,2;9,a,1",three,"1,z,1;2,b,2;3,c,3;9,a,1|2"),
            // 型の決まっていない NULL の列。
            ("NoType","Items",[Into("Items",new NativeQuery(mergeDatabase.Tables.Single(static item=>item.Name=="Feed"),[new NativeSelect([new("N",Column("N")),new("V",Constant(null))])]),byId,raise,Rule(false,true,null,"Insert",("Id",From("N")),("Code",Constant("n")),("V",From("V"))))],"1,x,8;9,y,9",three,"1,a,;2,b,2;3,c,3;9,n,|2"),
            // 相手が無い、当たる決まりが無い。
            ("Emptied","Items",[Into("Items",byId,raise,gone)],"",three,"|3"),
            ("Untouched","Items",[Into("Items",byId,raise with{Test=Compare("==",From("V"),Constant(99))},gone with{Test=Compare("==",Column("V"),Constant(99))})],"1,x,8",three,three+"|0"),
            // 指されている行を消して、同じ番号で足し直す形。指す行が無ければ通る。
            ("Replaced","Items",[Into("Items",Compare("==",Column("V"),From("V")),add,gone)],"2,x,8;3,c,3",three,"2,x,8;3,c,3|3"),
            ("ReplacedInUse","Items",[Used(2),Into("Items",Compare("==",Column("V"),From("V")),add,gone)],"2,x,8;3,c,3",three,"refused|"+three),
            ("RemovedInUse","Items",[Used(2),Into("Items",byId,gone)],"3,c,3",three,"foreignKey|"+three),
            ("KeptInUse","Items",[Used(2),Into("Items",byId,raise,add,gone)],"2,x,8;4,y,4",three,"2,b,8;4,y,4|4"),
            // 指されている番号を、別の行へ渡す。直す行どうしなら通り、足す行へ渡すと、書く順で変わる。
            ("SwappedInUse","Items",[Used(2),Into("Items",byId,Rule(true,true,null,"Update",("Id",From("V"))))],"1,b,2;2,a,1",three,"1,b,2;2,a,1;3,c,3|2"),
            ("HandedInUse","Items",[Used(2),
                Into("Items",byId,Rule(true,true,null,"Update",("Id",Constant(9))),Rule(false,true,null,"Insert",("Id",From("V")),("Code",From("Code")),("V",From("V"))))],"2,x,8;7,n,2",three,"refused|"+three),
            ("TakenInUse","Items",[Used(2),
                Into("Items",byId,Rule(true,true,null,"Update",("Id",Constant(2))),gone)],"3,x,8",three,"refused|"+three),
            // 自分を指す表。同じ文で足した行を指せば、書く順で変わる。もうある行か、自分を指すなら通る。
            ("Tree","Nodes",[Into("Nodes",byId,Rule(false,true,null,"Insert",("Id",From("N")),("ParentId",From("V"))))],"5,,4;4,,1",tree,"refused|"+tree),
            ("Leaves","Nodes",[Into("Nodes",byId,Rule(false,true,null,"Insert",("Id",From("N")),("ParentId",From("V"))))],"5,,5;4,,1;6,,",tree,"1,,1;2,1,2;3,2,3;4,1,;5,5,;6,,|3"),
            ("Grafted","Nodes",[Into("Nodes",byId,Rule(true,true,null,"Update",("ParentId",From("V"))),Rule(false,true,null,"Insert",("Id",From("N"))))],"3,,4;4,,",tree,"refused|"+tree),
            ("Cut","Nodes",[Into("Nodes",byId,Rule(true,true,Compare("==",Column("Id"),Constant(1)),"Delete"),Rule(true,true,null,"Update",("ParentId",Constant(null))))],"1,,;2,,",tree,"2,,2;3,2,3|2"),
            ("Felled","Nodes",[Into("Nodes",byId,gone)],"",tree,"|3"),
            // 番号の列。足した行だけが、番号を順に使う。
            ("Numbered","Numbers",[Into("Numbers",Compare("==",Column("V"),From("V")),Rule(false,true,null,"Insert",("V",From("V"))))],"1,,7;1,,8;1,,9","9","0;1;2|2"),
            ("NumberLost","Items",[declareN,begin,Into("Items",byId,add),Set("n",new NativeSqlOperator("IsNullValue",[lastNumber,Constant(5)])),Logged(n),commit],"4,x,8",three,three+";4,x,8|5"),
            // 同じ行を2回直すエラーは、取引を確定できなくする。全体を取り消せば、書ける。
            ("CaughtWhole","Items",[declareN,begin,Into("Items",byId,raise with{Test=Compare("==",From("N"),Constant(3))}),new NativeProcedureCatch([Into("Items",byId,raise,add)],[Set("n",errorNumber),rollback,begin]),Logged(n),commit],"1,x,8;1,y,9;3,z,30",three,three+"|8672"),
            // キーの重なりは、受け止めた後も続けられる。失敗した MERGE の書き込みだけが消える。
            ("CaughtKey","Items",[declareN,begin,new NativeProcedureCatch([Into("Items",byId,Rule(true,true,null,"Delete"),add)],[Set("n",errorNumber)]),Logged(n),commit],"1,x,8;7,b,9",three,three+"|2627"),
            ("HalfUndone","Items",[declareN,begin,Into("Items",byId,raise),save,Into("Items",byId,gone),Set("n",rowCount),undoHalf,Logged(n),commit],"1,x,8",three,"1,a,8;2,b,2;3,c,3|2"),
            // 手続きの中だけの表。
            ("Worked","Items",[whole,Work("#w",Constant(1),Constant(2)),new NativeProcedureLocal(Into("#w",Compare("==",Column("V"),From("N")),
                    Rule(true,true,null,"Update",("V",Add(Column("V"),Constant(10)))),Rule(false,true,null,"Insert",("V",From("N"))),gone) with{Schema=""}),
                new NativeProcedureInsertRows("dbo","Log",["V"],[],new(new(new("","#w","#w",[new("V","System.Int32",true)],[]),[]),[Column("V")]))],"1,x,8;5,y,9","","|5,11")
        ];
    }
    /// <summary>どの行をどう書くか、どこで失敗するか、失敗した後に何が残るかが、SQL Server の決まりどおりになること。</summary>
    [OracleFact,Trait("Category","LiveOracle")]
    public async Task MergesFollowTheRulesOfSqlServer(){
        var items=MergeItems();
        // 自分で記録しない手続きは、1つの取引の中で動かし、最後に行数を記録する。
        var merges=items.Select(static item=>MergeWritten(MergeProcedure(item.Name,item.Statements))).ToArray();
        foreach(var item in merges){output.WriteLine(string.Join("\n",item.Statements));}
        await using var server=await OracleServer.CreateAsync(MergeTables(),[],merges);
        Assert.True(server.Failures.Count==0,string.Join("\n",server.Failures));
        var different=new List<string>();
        foreach(var (name,table,_,feed,before,expected) in items){
            // 続けて2回、同じ行から始める。
            for(var round=1;round<=2;round++){
                await Reset(server,("Feed",feed),(table=="Feed"?"Items":table,before));
                var error=await server.TryAsync("BEGIN \"dbo\".\""+name+"\"; END;");
                await server.Execute("BEGIN COMMIT; END;");
                var actual=error is null?await Rows(server,table)+"|"+(await Rows(server,"Log")).Replace(';',','):error+"|"+await Rows(server,table);
                if(actual!=expected){different.Add($"{name} {round}回目\n  期待 {expected}\n  Oracle {actual}");}
            }
        }
        Assert.True(different.Count==0,string.Join("\n",different));
    }

    /// <summary>行を選んだ後で、ほかの接続がその行を変えても、変えた後の値で決め直すこと。書かない列を変えられたときも同じ。</summary>
    [OracleFact,Trait("Category","LiveOracle")]
    public async Task MergesReadTheRowsOfOtherConnectionsAgain(){
        var byId=Compare("==",Column("Id"),From("N"));
        (string Name,string Table,NativeMergeRule[] Rules,string Change,string Expected)[] items=[
            // 書く列の値。
            ("Raised","Items",[Rule(true,true,null,"Update",("V",Add(Column("V"),From("V"))))],"\"V\"=50","1,a,59;2,b,2"),
            // 読むだけの列の値。
            ("Judged","Items",[Rule(true,true,Compare("<",Column("V"),Constant(5)),"Update",("Code",Constant("low"))),Rule(true,true,null,"Update",("Code",Constant("high")))],"\"V\"=50","1,high,50;2,b,2"),
            ("Spared","Items",[Rule(true,true,Compare("<",Column("V"),Constant(5)),"Delete")],"\"V\"=50","1,a,50;2,b,2"),
            // 長い文字の列。
            ("Lengthened","Kinds",[Rule(true,true,null,"Update",("Body",Concat(Column("Body"),Constant("!"))))],"\"Body\"=N'two'","1,two!,"),
            ("Kept","Kinds",[Rule(true,true,new NativeSqlOperator("IsNull",[Column("Price")]),"Update",("Price",new NativeSqlOperator("Len",[Column("Body")])))],"\"Body\"=N'three'","1,three,5")
        ];
        var merges=items.Select(item=>MergeWritten(Procedure(item.Name,[],Into(item.Table,byId,item.Rules)))).ToArray();
        await using var server=await OracleServer.CreateAsync(MergeTables(),[],merges);
        Assert.True(server.Failures.Count==0,string.Join("\n",server.Failures));
        await using var other=await server.AgainAsync();
        foreach(var (name,table,_,change,expected) in items){
            await Reset(server,("Feed","1,x,9"),("Items","1,a,1;2,b,2"));
            await server.Execute("INSERT INTO \"dbo\".\"Kinds\"(\"Id\",\"Flag\",\"Body\") VALUES(1,TRUE,N'a')");
            await server.Execute("BEGIN COMMIT; END;");
            // ほかの接続が先に書き、確定しないうちに MERGE を始める。MERGE が待ち始めてから、確定する。
            await other.Execute("BEGIN UPDATE \"dbo\".\""+table+"\" SET "+change+" WHERE \"Id\"=1; END;");
            var call=server.TryAsync("BEGIN \"dbo\".\""+name+"\"; END;");
            var waited=await other.TryAsync("""
                DECLARE waiting NUMBER; BEGIN
                    FOR i IN 1..400 LOOP
                        SELECT COUNT(*) INTO waiting FROM v$session WHERE blocking_session=SYS_CONTEXT('USERENV','SID') AND username='dbo';
                        EXIT WHEN waiting>0;
                        DBMS_SESSION.SLEEP(0.05);
                    END LOOP;
                    COMMIT;
                    IF waiting=0 THEN RAISE_APPLICATION_ERROR(-20001,'MERGE が待っていません。'); END IF;
                END;
                """);
            Assert.Null(await call);
            Assert.Null(waited);
            await server.Execute("BEGIN COMMIT; END;");
            Assert.Equal(expected,await Rows(server,table));
        }
    }

    private static readonly string[] keptRows=["1|2026-03-04 05:06:07.1234567|1|1.25|3|9.75","2||0|2.25|2400|.5","5||1|1.5|1200|"];
    private static NativeQueryDefinition Kept(){
        // 番号が10大きい行を相手にする。1は値を写し、2は長い文字だけを直し、3は消し、5は足す。
        var source=new NativeQuery(mergeDatabase.Tables.Single(static table=>table.Name=="Kinds"),[new NativeFilter(Compare(">",Column("Id"),Constant(10)))]);
        var merge=Into("Kinds",source,Compare("==",Add(Column("Id"),Constant(10)),From("Id")),
            Rule(true,true,Compare("==",Column("Id"),Constant(1)),"Update",("Day",From("Day")),("Flag",From("Flag")),("Price",From("Rate")),("Rate",From("Price"))),
            Rule(true,true,new NativeSqlOperator("IsNull",[Column("Body")]),"Delete"),
            Rule(true,true,null,"Update",("Body",Concat(Column("Body"),From("Body"))),("Day",Constant(null))),
            Rule(false,true,null,"Insert",("Id",new NativeSqlOperator("Subtract",[From("Id"),Constant(10)])),("Flag",Constant(true)),("Body",From("Body")),("Price",Constant(1.5m))));
        return Procedure("Kept",[],merge);
    }
    /// <summary>日付、真偽、小数、長い文字を、決まりごとに違う列へ書いても、列の型のままで残ること。</summary>
    [OracleFact,Trait("Category","LiveOracle")]
    public async Task MergesKeepTheTypesOfTheColumns(){
        var written=MergeWritten(Kept());
        output.WriteLine(written.Statements[^1]);
        await using var server=await OracleServer.CreateAsync(MergeTables(),[],[written]);
        Assert.True(server.Failures.Count==0,string.Join("\n",server.Failures));
        await server.Execute("""
            DECLARE long_ NCLOB:=TO_NCLOB(RPAD(N'a',1200,N'b'));
            BEGIN
                INSERT INTO "dbo"."Kinds" VALUES(1,NULL,FALSE,NULL,N'one',NULL);
                INSERT INTO "dbo"."Kinds" VALUES(2,TIMESTAMP '2026-01-02 00:00:00',FALSE,2.25,long_,0.5);
                INSERT INTO "dbo"."Kinds" VALUES(3,NULL,TRUE,NULL,NULL,NULL);
                INSERT INTO "dbo"."Kinds" VALUES(11,TIMESTAMP '2026-03-04 05:06:07.1234567',TRUE,9.75,NULL,1.25);
                INSERT INTO "dbo"."Kinds" VALUES(12,NULL,TRUE,NULL,long_,NULL);
                INSERT INTO "dbo"."Kinds" VALUES(13,NULL,TRUE,NULL,NULL,NULL);
                INSERT INTO "dbo"."Kinds" VALUES(15,NULL,FALSE,NULL,long_,NULL);
                COMMIT;
            END;
            """);
        await server.Execute("BEGIN \"dbo\".\"Kept\"; COMMIT; END;");
        Assert.Equal(keptRows,await server.ColumnAsync("""
            SELECT "Id"||'|'||TO_CHAR("Day",'YYYY-MM-DD HH24:MI:SS.FF7')||'|'||CASE WHEN "Flag" THEN 1 ELSE 0 END||'|'||TO_CHAR("Price")||'|'||DBMS_LOB.GETLENGTH("Body")||'|'||TO_CHAR(TO_NUMBER("Rate")) FROM "dbo"."Kinds" WHERE "Id"<10 ORDER BY 1
            """));
    }

    /// <summary>同じ答えにならない MERGE を、理由を付けて断ること。Oracle は要らない。</summary>
    [Fact,Trait("Category","Unit")]
    public void MergesWithoutTheSameAnswerAreRefused(){
        var byId=Compare("==",Column("Id"),From("N"));
        var add=Rule(false,true,null,"Insert",("Id",From("N")),("Code",From("Code")));
        var raise=Rule(true,true,null,"Update",("V",From("V")));
        var gone=Rule(true,false,null,"Delete");
        (string Reason,NativeScalarStatement[] Statements)[] items=[
            ("列を書かずに",[Into("Items",byId,Rule(false,true,null,"Insert"))]),
            ("決まりごとに、書く列が違う",[Into("Items",byId,add with{Test=Compare("==",From("V"),Constant(1))},Rule(false,true,null,"Insert",("Id",From("N")),("Code",Constant("a")),("V",From("V"))))]),
            ("必ず値の要る文字の列",[Into("Words",byId,Rule(false,true,null,"Insert",("Id",From("N"))))]),
            ("番号の列へ値を書く",[Into("Numbers",byId,Rule(false,true,null,"Insert",("Id",From("N")),("V",From("V"))))]),
            ("番号が進みます",[Into("Numbers",byId,raise,Rule(false,true,null,"Insert",("V",From("V"))))]),
            ("番号の列がある一時表",[numbers,new NativeProcedureLocal(Into("#n",Compare("==",Column("V"),From("N")),Rule(false,true,null,"Insert",("V",From("V")))) with{Schema=""})]),
            ("番号(SCOPE_IDENTITY など)が",[declareN,begin,Into("Numbers",byId,Rule(false,true,null,"Insert",("V",From("V")))),Set("n",lastNumber),commit]),
            ("NULL を許す列へは",[Into("Feed",Compare("==",Column("N"),From("N")),Rule(true,true,null,"Update",("Code",Constant(""))))]),
            // 失敗しうる文なので、前後の書き込みと1つの取引に入れる。
            ("前の書き込みが",[Into("Items",byId,raise),Into("Items",byId,gone)]),
            ("開いたまま終わる",[begin,Into("Items",byId,raise)]),
            // SQL Server では、同じ行を2回直すエラーの後、取引に書けない。
            ("取引の全体を取り消さずに続ける",[declareN,begin,new NativeProcedureCatch([Into("Items",byId,raise,add)],[Set("n",errorNumber)]),Logged(n),commit])
        ];
        var unexpected=new List<string>();
        foreach(var (reason,statements) in items){
            var error=Record.Exception(()=>MergeWritten(Procedure("Refused",[],statements)));
            output.WriteLine(error?.Message??"断らない "+reason);
            if(error is not NotSupportedException||!error.Message.Contains(reason,StringComparison.Ordinal)){unexpected.Add(reason+"\n  "+(error?.Message??"断らない"));}
        }
        Assert.True(unexpected.Count==0,string.Join("\n",unexpected));
        Assert.Contains("トリガーの動く順",Assert.Throws<NotSupportedException>(()=>MergeWritten(Procedure("Refused",[],Into("Items",byId,raise)),("dbo","Items"))).Message,StringComparison.Ordinal);
        // 照合の条件から、足すキーが元の表に無いと分かれば、外部キーの検査は書かない。
        Assert.DoesNotContain("merge_order",MergeWritten(Procedure("Plain",[],Into("Items",byId,raise,add,gone))).Statements[^1],StringComparison.Ordinal);
        Assert.Contains("merge_order",MergeWritten(Procedure("Checked",[],Into("Items",Compare("==",Column("V"),From("V")),add,gone))).Statements[^1],StringComparison.Ordinal);
    }

    // ---- 部品 ----
    private static NativeQueryDefinition MergeProcedure(string name,NativeScalarStatement[] statements)=>
        Procedure(name,[],statements.Any(static statement=>statement is NativeProcedureInsertRows{Table:"Log"})?statements:[declareN,begin,..statements,Set("n",rowCount),Logged(n),commit]);
    private const string tree="1,,1;2,1,2;3,2,3";
    private static NativeSqlOperator From(string column)=>new(NativeProcedureMerge.Item,[Constant(column)]);
    private static NativeMergeRule Rule(bool row,bool item,NativeExpression? test,string action,params (string Column,NativeExpression Value)[] values)=>
        new(row,item,test,action,[..values.Select(static pair=>pair.Column)],[..values.Select(static pair=>pair.Value)]);
    private static NativeProcedureMerge Into(string table,NativeExpression on,params NativeMergeRule[] rules)=>Into(table,new NativeQuery(mergeDatabase.Tables.Single(static item=>item.Name=="Feed"),[]),on,rules);
    private static NativeProcedureMerge Into(string table,NativeQuery source,NativeExpression on,params NativeMergeRule[] rules)=>new("dbo",table,source,on,[..rules]);
    private static NativeProcedureInsertRows Logged(NativeExpression value)=>new("dbo","Log",["V"],[new([value])],null);
    private static NativeProcedureInsertRows Used(int item)=>new("dbo","Parts",["Id","ItemId"],[new([Constant(1),Constant(item)])],null);
    private static ColumnCatalog Number(int ordinal,string name,bool nullable=false)=>new(ordinal,name,SqlServerTypeMapper.Map("int",nullable,4,10,0),false);
    private static ColumnCatalog Word(int ordinal,string name,bool nullable,int length=5)=>new(ordinal,name,SqlServerTypeMapper.Map("nvarchar",nullable,(short)(length*2),0,0),false);
    private static PrimaryKeyCatalog Key(string table)=>new("PK_"+table,[new("Id",false)]);
    private static readonly DatabaseCatalog mergeCatalog=new("CrossProduct",[new("dbo",[
        new("Items",[Number(0,"Id"),Word(1,"Code",false),Number(2,"V",true)],Key("Items"),[new("UQ_Items",[new("Code",false)])]),
        new("Parts",[Number(0,"Id"),Number(1,"ItemId")],Key("Parts"),foreignKeys:[new("FK_Parts","dbo","Items",[("ItemId","Id")],"NO_ACTION","NO_ACTION")]),
        new("Nodes",[Number(0,"Id"),Number(1,"ParentId",true),Number(2,"V",true)],Key("Nodes"),foreignKeys:[new("FK_Nodes","dbo","Nodes",[("ParentId","Id")],"NO_ACTION","NO_ACTION")]),
        new("Numbers",[Number(0,"Id") with{IsIdentity=true},Number(1,"V")],Key("Numbers")),
        new("Feed",[Number(0,"N",true),Word(1,"Code",true),Number(2,"V",true)],null),
        new("Log",[Number(0,"V",true)],null),
        new("Words",[Number(0,"Id"),Word(1,"Text",false)],Key("Words")),
        new("Kinds",[Number(0,"Id"),new(1,"Day",SqlServerTypeMapper.Map("datetime2",true,8,27,7),false),new(2,"Flag",SqlServerTypeMapper.Map("bit",false,1,1,0),false),
            new(3,"Price",SqlServerTypeMapper.Map("decimal",true,9,10,2),false),Word(4,"Body",true,3000),new(5,"Rate",SqlServerTypeMapper.Map("float",true,8,53,0),false)],Key("Kinds"))
    ])]);
    private static readonly NativeDatabaseDefinition mergeDatabase=new("CrossProduct","",[..mergeCatalog.Schemas[0].Tables.Select(static table=>OracleWriter.Row("dbo",table))],[]);
    private static readonly NativeTypeSource mergeSource=new(mergeCatalog,mergeDatabase);
    private static readonly global::System.Collections.Generic.HashSet<(string,string,string)> mergeFilled=[("dbo","Items","Code")];
    private static string[] MergeTables()=>[..mergeCatalog.Schemas[0].Tables.SelectMany(static table=>new OracleWriter(mergeSource,mergeFilled).Table("dbo",table)),
        ..mergeCatalog.Schemas[0].Tables.SelectMany(static table=>new OracleWriter(mergeSource,mergeFilled).ForeignKeys("dbo",table))];
    private static OracleDefinition MergeWritten(NativeQueryDefinition definition,params (string Schema,string Table)[] triggered){
        var writer=new OracleWriter(mergeSource,mergeFilled){UniqueIndexes=OracleNames.UniqueIndexes(mergeCatalog),Triggered=new global::System.Collections.Generic.HashSet<(string,string)>(triggered)};
        string[] statements=[..writer.Object(definition,[])];
        return new(definition.Name,statements,writer.Results,[]);
    }
    /// <summary>全部の表を空にし、書いた行だけを入れて確定する。1行は、列の値をコンマで区切る。空は NULL。</summary>
    private static Task Reset(OracleServer server,params (string Table,string Rows)[] tables){
        static string Insert(string table,string row){
            string[] columns=table=="Numbers"?["V"]:[..mergeCatalog.Schemas[0].Tables.Single(item=>item.Name==table).Columns.Select(static column=>column.Name)];
            return "INSERT INTO \"dbo\".\""+table+"\"("+string.Join(",",columns.Select(static column=>"\""+column+"\""))+") VALUES("+string.Join(",",row.Split(',').Select(static value=>"'"+value+"'"))+");";
        }
        return server.Execute("BEGIN "+string.Concat(new[]{"Parts","Items","Nodes","Numbers","Feed","Log","Kinds"}.Select(static table=>"DELETE FROM \"dbo\".\""+table+"\";"))
            +string.Concat(tables.SelectMany(static item=>item.Rows.Split(';',StringSplitOptions.RemoveEmptyEntries).Select(row=>Insert(item.Table,row))))+"COMMIT; END;");
    }
    /// <summary>表の行を、番号の順に読む。番号の列は、いちばん小さい番号からの差で読む。</summary>
    private static async Task<string> Rows(OracleServer server,string table)=>string.Join(";",await server.ColumnAsync(table switch{
        "Numbers"=>"SELECT TO_CHAR(\"Id\"-MIN(\"Id\") OVER ()) FROM \"dbo\".\"Numbers\" ORDER BY \"Id\"",
        "Kinds"=>"SELECT \"Id\"||','||TO_CHAR(\"Body\")||','||TO_CHAR(\"Price\") FROM \"dbo\".\"Kinds\" ORDER BY 1",
        "Log"=>"SELECT TO_CHAR(\"V\") FROM \"dbo\".\"Log\" ORDER BY \"V\"",
        "Nodes"=>"SELECT \"Id\"||','||\"ParentId\"||','||\"V\" FROM \"dbo\".\"Nodes\" ORDER BY \"Id\"",
        _=>"SELECT \""+(table=="Feed"?"N":"Id")+"\"||','||\"Code\"||','||\"V\" FROM \"dbo\".\""+table+"\" ORDER BY 1"
    }));
}
