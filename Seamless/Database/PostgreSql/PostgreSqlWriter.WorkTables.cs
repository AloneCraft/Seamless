using System.Collections.Immutable;
using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.PostgreSql;

// 手続きの中だけの表と、行を1行ずつ読むカーソルを書く。
internal sealed partial class PostgreSqlWriter{
    // 書いている手続きの名前。一時表の名前に付けて、呼び出した先の一時表とぶつからないようにする。
    private string procedure="";
    // 開いていて、まだ閉じる文に来ていないカーソル。
    private readonly List<string> openCursors=[];
    private readonly Dictionary<string,SqlTypeDescriptor[]> cursors=new(StringComparer.Ordinal);

    private string WorkRelation(string name)=>"pg_temp."+this.Quote(this.procedure+name);
    private static string Cursor(string name)=>Variable("@"+name);
    private static string CursorRow(string name)=>Variable("@"+name+"_row");
    /// <summary>中に入った文も含めた、全部の文。</summary>
    internal static IEnumerable<NativeScalarStatement> All(ImmutableArray<NativeScalarStatement> statements)=>statements.SelectMany(static statement=>statement switch{
        NativeProcedureLocal local=>All([local.Statement]),
        NativeScalarIf branch=>All(branch.WhenTrue).Concat(All(branch.WhenFalse)).Prepend(statement),
        NativeProcedureWhile loop=>All(loop.Body).Prepend(statement),
        NativeProcedureCatch guarded=>All(guarded.Body).Concat(All(guarded.Handler)).Prepend(statement),
        _=>All([..statement.InnerStatements()]).Prepend(statement)
    });
    internal static IEnumerable<NativeProcedureWorkTable> WorkTables(ImmutableArray<NativeScalarStatement> statements)=>All(statements).SelectMany(static statement=>statement switch{
        NativeProcedureWorkTable table=>[table],
        NativeProcedureNumberedWorkTable numbered=>[numbered.Table],
        _=>Enumerable.Empty<NativeProcedureWorkTable>()
    });
    // SQL Server では1回の呼び出しの中だけの表。初めに全部作り、終わる所で消す。エラーで終われば、作ったことも取り消される。
    private void CreateWorkTables(){
        // カーソルで返す形では、返すときに表を消せない。前の呼び出しの分を、初めに消す。
        if(this.cursorResults){
            foreach(var table in source.WorkTables){this.DropLeft("TABLE",this.WorkRelation(table.Name));}
            foreach(var name in this.numbered.Keys){this.DropLeft("SEQUENCE",this.NumberRelation(name));}
        }
        foreach(var table in source.WorkTables){
            this.TableRow("",table.Name,[..table.Broken]);
            var name=this.WorkRelation(table.Name);
            var numbers=this.CreateNumbers(table.Name);
            var parts=table.Columns.Select(column=>this.Quote(column.Name)+" "+this.ColumnType(this.ColumnType("",table.Name,column.Name))
                    +(numbers?.Column==column.Name?" DEFAULT nextval("+numbers.Value.Sequence+") NOT NULL":column.IsNullable?"":" NOT NULL"))
                .Concat(table.Broken.Select(broken=>"CHECK (NOT "+this.Expression(broken)+")"));
            this.Line("CREATE TEMPORARY TABLE "+name+" ("+string.Join(",",parts)+")"+(this.cursorResults?" ON COMMIT DROP;":";"));
            foreach(var key in table.Keys){
                this.Line("CREATE UNIQUE INDEX ON "+name+" ("+string.Join(",",key.Columns.Select(column=>this.IndexKey(column,this.ColumnType("",table.Name,column))))+") NULLS NOT DISTINCT;");
            }
        }
    }
    // 手続きを終える前の後片付け。開いたカーソルが読んでいる表は消せないので、先に閉じる。
    private void LeaveProcedure(){
        if(!source.WorkTables.IsEmpty){
            foreach(var name in Enumerable.Reverse(this.openCursors)){this.Line("CLOSE "+Cursor(name)+";");}
            // 返したカーソルが読んでいる表は、消せない。取引の終わりか、次の呼び出しで消える。
            if(!this.cursorResults){
                this.Line("DROP TABLE "+string.Join(",",source.WorkTables.Select(table=>this.WorkRelation(table.Name)))+";");
                if(this.numbered.Count!=0){this.Line("DROP SEQUENCE "+string.Join(",",this.numbered.Keys.Select(this.NumberRelation))+";");}
            }
        }
        if(this.cursorStatus){
            this.Declare("\"@@status\" refcursor;");
            this.Line("OPEN \"@@status\" FOR SELECT "+status+" AS "+status+";");
            this.Line("RETURN NEXT \"@@status\";");
        }
    }
    private void DropLeft(string kind,string relation)=>this.Line("IF to_regclass("+this.Literal(relation)+") IS NOT NULL THEN DROP "+kind+" "+relation+"; END IF;");

    private void OpenCursor(NativeProcedureCursorOpen open){
        this.types.Rows(open.Rows.Source,open.Rows.Items);
        var types=open.Rows.Items.Take(open.Columns).Select(this.types.Get).ToArray();
        var select=this.Lines(open.Rows,types,static (_,text,_)=>text);
        if(open.Rows.Order.IsEmpty){select=Named(select,types.Length);}
        this.cursors[open.Name]=types;
        this.openCursors.Add(open.Name);
        this.Declare(Cursor(open.Name)+" refcursor;");
        this.Declare(CursorRow(open.Name)+" record;");
        // PostgreSQL のカーソルは、開いた時の行を読む。後の書き込みは見えない。
        this.Line("OPEN "+Cursor(open.Name)+" NO SCROLL FOR "+select+";");
    }
    private void FetchCursor(NativeProcedureCursorFetch fetch){
        // 行が無ければ、変数は前の行の値のまま残る。
        this.Line("FETCH "+Cursor(fetch.Name)+" INTO "+CursorRow(fetch.Name)+";");
        this.Line("EXIT WHEN NOT FOUND;");
        var types=this.cursors[fetch.Name];
        for(var index=0;index<fetch.Targets.Length;index++){
            var value=FormattableString.Invariant($"{CursorRow(fetch.Name)}.v{index+1}");
            this.Line(this.Parameter(fetch.Targets[index])+":="+this.ConvertValue(this.types.Add(new NativeColumnExpression(value),types[index]),value,types[index],this.types.Variables[fetch.Targets[index]])+";");
        }
    }
    // 直前の繰り返しが、行を最後まで読んだときにだけ終わるか。
    private bool readsAll;
    private Action? CloseCursor(string name){
        _=this.openCursors.Remove(name);
        this.Line("CLOSE "+Cursor(name)+";");
        // 閉じても @@ROWCOUNT は変わらない。最後の、行の無い読み取りの 0 が残る。
        return this.readsAll?this.After((this.body.Count,this.Spaces()+rowCount+":=0;")):null;
    }
    private static bool Breaks(ImmutableArray<NativeScalarStatement> statements)=>statements.Any(static statement=>statement switch{
        NativeProcedureLoopExit exit=>!exit.Continues,
        NativeScalarIf branch=>Breaks(branch.WhenTrue)||Breaks(branch.WhenFalse),
        NativeProcedureCatch guarded=>Breaks(guarded.Body)||Breaks(guarded.Handler),
        _=>false
    });
    // 名前の無い列に、v1 から順の名前を付ける。
    private static string Named(string select,int count)=>"SELECT * FROM ("+select+") AS a("+string.Join(",",Enumerable.Range(1,count).Select(static index=>"v"+index.ToString(CultureInfo.InvariantCulture)))+")";
}
