using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
namespace Seamless.Database.SqlTranslation;

// カーソルを、行を全部読み終えてから1行ずつ動かす foreach にする。
// 始めた時の行を読む種類か、読む表と書く表が重ならないときだけ、本物と同じ行になる。
internal sealed partial class ProcedureTranslator{
    private enum CursorStage{Declared,Read,Closed}
    private sealed record Cursor(DeclareCursorStatement Declaration,IList<TSqlStatement> Owner,int Index){
        internal CursorStage Stage{get;set;}
        internal bool Has(params CursorOptionKind[] kinds)=>this.Declaration.CursorDefinition.Options.Any(option=>kinds.Contains(option.OptionKind));
    }
    private readonly Dictionary<string,Cursor> cursors=new(StringComparer.OrdinalIgnoreCase);
    private int loops;
    // 繰り返しの中の TRY の中か。失敗すると、カーソルを消す文まで進まずに、同じ宣言へ戻ることがある。
    private bool retried;

    /// <summary>並びの中の、カーソルの文を訳す。カーソルの文でなければ false。繰り返しまでをまとめて訳し、index を進める。</summary>
    private bool TryCursor(IList<TSqlStatement> statements,ref int index,Position position){
        switch(statements[index]){
            case DeclareCursorStatement declaration:{
                var name=declaration.Name.Value;
                foreach(var option in declaration.CursorDefinition.Options){
                    if(option.OptionKind is not(CursorOptionKind.Local or CursorOptionKind.Global or CursorOptionKind.Scroll or CursorOptionKind.ForwardOnly or CursorOptionKind.Insensitive
                        or CursorOptionKind.Keyset or CursorOptionKind.Dynamic or CursorOptionKind.FastForward or CursorOptionKind.ScrollLocks or CursorOptionKind.Optimistic
                        or CursorOptionKind.ReadOnly or CursorOptionKind.Static or CursorOptionKind.TypeWarning)){
                        throw Unsupported(declaration,$"カーソルの指定 {option.OptionKind} は変換できません。");
                    }
                }
                if(position.Reads){throw Unsupported(statements[index+1],"カーソルの宣言のすぐ後で、前の文の @@ROWCOUNT か @@ERROR を読む形は変換できません。");}
                if(!this.cursors.TryAdd(name,new(declaration,statements,index))){throw Unsupported(declaration,$"カーソル {name} を2度宣言しています。");}
                return true;
            }
            case OpenCursorStatement open:
                this.ReadCursor(this.Find(open.Cursor,open,statements,CursorStage.Declared),statements,ref index,position);
                return true;
            case CloseCursorStatement close:
                this.Find(close.Cursor,close,statements,CursorStage.Read).Stage=CursorStage.Closed;
                if(position.Reads){this.Line($"{Window}.Complete(0);");}
                return true;
            case DeallocateCursorStatement release:
                this.Find(release.Cursor,release,statements,CursorStage.Read,CursorStage.Closed);
                this.cursors.Remove(CursorName(release.Cursor)!);
                if(position.Reads){this.Line($"{Window}.Complete(0);");}
                return true;
            default:return false;
        }
    }
    private static string? CursorName(CursorId cursor)=>cursor.Name is{Identifier:{} name}?name.Value:null;
    private Cursor Find(CursorId id,TSqlStatement at,IList<TSqlStatement> statements,params CursorStage[] stages){
        if(CursorName(id) is not{} name){throw Unsupported(at,"カーソルの変数は変換できません。");}
        if(!this.cursors.TryGetValue(name,out var cursor)){throw Unsupported(at,$"カーソル {name} が、この場所では宣言されていません。");}
        if(!ReferenceEquals(cursor.Owner,statements)){throw Unsupported(at,$"カーソル {name} を、宣言した並びと別の並び (IF や TRY の中など) で開くか閉じる形は変換できません。");}
        return stages.Contains(cursor.Stage)?cursor:throw Unsupported(at,cursor.Stage==CursorStage.Declared
            ?$"カーソル {name} を、行を読む前に閉じる形は変換できません。":$"カーソル {name} を2回開く形は、まだ変換できません。");
    }

    private void ReadCursor(Cursor cursor,IList<TSqlStatement> statements,ref int index,Position position){
        var (declaration,open)=(cursor.Declaration,statements[index]);
        var name=declaration.Name.Value;
        var select=declaration.CursorDefinition.Select;
        // 問い合わせの中の変数は、宣言した時の値で決まる。
        var used=References.In(select).Variables;
        for(var between=cursor.Index+1;between<index;between++){
            if(References.In(statements[between]).Variables.Overlaps(used)){throw Unsupported(statements[between],$"カーソル {name} の宣言と OPEN の間で、問い合わせに使う変数を使う形は変換できません。");}
        }
        var next=index+1;
        while(next<statements.Count&&statements[next] is DeclareVariableStatement){next++;}
        var declarations=statements.Skip(index+1).Take(next-index-1).ToArray();
        var first=next<statements.Count?statements[next] as FetchCursorStatement:null;
        if(first is not null){next++;}
        if(next>=statements.Count||statements[next] is not WhileStatement loop){throw Form(open);}
        IList<TSqlStatement> all=loop.Statement is BeginEndBlockStatement{StatementList:{} block} and not BeginEndAtomicBlockStatement?block.Statements:[loop.Statement];
        FetchCursorStatement fetch;
        TSqlStatement[] body;
        if(first is not null){
            if(!FetchStatus(loop.Predicate,BooleanComparisonType.Equals)||all is not [..,FetchCursorStatement last]){throw Form(loop);}
            (fetch,body)=(last,[..all.Take(all.Count-1)]);
            if(!Into(first).SequenceEqual(Into(fetch),StringComparer.OrdinalIgnoreCase)){throw Unsupported(fetch,"2つの FETCH で、入れる変数が違う形は変換できません。");}
        }else{
            if(!AlwaysTrue(loop.Predicate)||all is not [FetchCursorStatement head,IfStatement{ElseStatement:null} test,..]
                ||!FetchStatus(test.Predicate,BooleanComparisonType.NotEqualToBrackets,BooleanComparisonType.NotEqualToExclamation)
                ||!(test.ThenStatement is BreakStatement or BeginEndBlockStatement{StatementList.Statements:[BreakStatement]})){throw Form(loop);}
            (fetch,body)=(head,[..all.Skip(2)]);
        }
        var flow=new Flow();
        foreach(var statement in body){statement.Accept(flow);}
        if(first is not null&&flow.Continue is{} again){throw Unsupported(again,"カーソルの繰り返しの中の CONTINUE は、次の行を読まずに先頭へ戻るため変換できません。");}

        // 閉じ忘れた全体のカーソルは残り、次に宣言するとエラーになる。
        var end=next+1;
        while(end<statements.Count&&!(statements[end] is DeallocateCursorStatement release&&string.Equals(CursorName(release.Cursor),name,StringComparison.OrdinalIgnoreCase))){end++;}
        if(end==statements.Count&&(this.loops>0||!cursor.Has(CursorOptionKind.Local))){throw Unsupported(open,$"カーソル {name} に、同じ並びの中の DEALLOCATE がありません。LOCAL を付けるか、DEALLOCATE を書いてください。");}
        if(this.retried){throw Unsupported(open,$"繰り返しの中の TRY でカーソル {name} を使う形は変換できません。失敗するとカーソルが残り、次の宣言がエラーになります。TRY の外で宣言してください。");}
        var rest=new Flow();
        foreach(var statement in statements.Skip(next+1).Take(end-next-1)){statement.Accept(rest);}
        if(this.loops>0&&(rest.Continue??(TSqlStatement?)rest.Break) is{} jump){throw Unsupported(jump,$"カーソル {name} を消す前に、外側の繰り返しへ移る形は変換できません。");}
        if(!cursor.Has(CursorOptionKind.Local)){
            if((flow.Return??rest.Return) is{} exit){throw Unsupported(exit,$"カーソル {name} を閉じる前に RETURN で終わる形は変換できません。LOCAL を付けてください。");}
        }
        if(!cursor.Has(CursorOptionKind.Static,CursorOptionKind.Insensitive)){this.CheckCursorTables(name,select,body,open);}

        foreach(var statement in declarations){
            if(Usage.ReadsState(statement)){throw Unsupported(statement,"OPEN と FETCH の間で @@ROWCOUNT か @@ERROR を読む形は変換できません。");}
            this.Statement(statement,position with{Reads=false});
        }
        this.ReadClock(declaration);
        if(position.Lines){this.Line($"{Window}.Line={open.StartLine.ToString(CultureInfo.InvariantCulture)};");}
        this.Named(select,()=>{
            var row=this.emitter.Variable("row");
            var (rows,values)=this.CursorRows(select,row);
            var targets=Into(fetch).ToArray();
            if(targets.Length!=values.Count){throw Unsupported(fetch,$"FETCH で入れる変数の数 {targets.Length} が、カーソル {name} の列の数 {values.Count} と違います。");}
            this.Open($"foreach(var {row} in global::System.Linq.Enumerable.ToArray({rows}))");
            var converted=false;
            var assignments=targets.Select((target,item)=>{
                var variable=this.Variable(target,fetch);
                var (type,code)=values[item];
                var value=this.Value(new BoundLiteral(code,type),variable.Type,fetch);
                converted|=type.Name!=variable.Type.Name||type.Length!=variable.Type.Length||type.Precision!=variable.Type.Precision||type.Scale!=variable.Type.Scale;
                return $"{variable.Name}={value};";
            }).ToArray();
            if(converted&&first is not null&&position.Lines){throw Unsupported(fetch,"エラーの行番号を使う手続きで、カーソルの列と違う型の変数へ入れる形は、まだ変換できません。");}
            // 繰り返しの条件を調べた後なので、直前の文の行数は 0 になる。
            if(body.Length>0&&Usage.ReadsState(First(body[0]))){
                if(converted){throw Unsupported(body[0],"カーソルの列と違う型の変数へ入れたすぐ後で、@@ROWCOUNT か @@ERROR を読む形は変換できません。");}
                this.Line($"{Window}.Complete(0);");
            }
            this.Line(string.Concat(assignments));
        });
        this.loops++;
        this.Block(body,position.Inner with{Reads=false});
        this.loops--;
        this.Close();
        if(next+1<statements.Count?Usage.ReadsState(statements[next+1]):position.Reads){this.Line($"{Window}.Complete(0);");}
        cursor.Stage=CursorStage.Read;
        index=next;

        IEnumerable<string> Into(FetchCursorStatement statement){
            if(!string.Equals(CursorName(statement.Cursor),name,StringComparison.OrdinalIgnoreCase)){throw Form(statement);}
            if(statement.FetchType is{Orientation:not FetchOrientation.Next}){throw Unsupported(statement,"FETCH は、NEXT だけを変換できます。");}
            if(statement.IntoVariables is not{Count:>0} variables){throw Unsupported(statement,"INTO の無い FETCH は変換できません。");}
            return variables.Select(static variable=>variable.Name);
        }
        static TranslationUnsupportedException Form(TSqlStatement at)=>Unsupported(at,
            "カーソルは、「FETCH の後で WHILE @@FETCH_STATUS=0 を繰り返し、最後に FETCH」か「WHILE 1=1 の先頭で FETCH し、@@FETCH_STATUS<>0 なら BREAK」の形だけを変換できます。");
    }

    // 行を作る式と、1行の中の値の型と読み方。
    private (string Rows,IReadOnlyList<(SqlTypeDescriptor Type,string Code)> Values) CursorRows(SelectStatement select,string row){
        var query=select.QueryExpression;
        if(select.Into is not null||query is QuerySpecification assigned&&assigned.SelectElements.Any(static element=>element is SelectSetVariable)){throw Unsupported(select,"カーソルのこの SELECT は変換できません。");}
        if(query is QuerySpecification{OrderByClause:null,OffsetClause:null,TopRowFilter:null,UniqueRowFilter:not UniqueRowFilter.Distinct}&&this.recursion is null&&!this.ReadsInside(query)
            &&this.binder.BindQuery(query,null) is BoundSelect bound){
            return(this.emitter.ScalarAssignmentRows(bound,inPlace:true),[..bound.Items.Select((item,index)=>
                (item.Expression.Type,bound.Items.Count==1?row:$"{row}.Item{(index+1).ToString(CultureInfo.InvariantCulture)}"))]);
        }
        var result=this.Results(query)+".Rows";
        var shape=this.binder.BindProcedureResult(query);
        return(result,[..shape.Query.Items.Take(shape.ResultColumns).Select((item,index)=>
            (item.Expression.Type,Read($"({CSharpEmitter.OutputType(item.Expression.Type)}){row}[{index.ToString(CultureInfo.InvariantCulture)}]",item.Expression.Type)))]);
    }
    // STATIC でないカーソルは、繰り返しの中で書いた行も読む。読む表へ書かないことを確かめる。
    private void CheckCursorTables(string name,SelectStatement select,IReadOnlyList<TSqlStatement> body,TSqlStatement at){
        const string advice="始めた時の行だけを読んでよければ、STATIC を付けてください。";
        if(this.database?.Writes(body,this.catalog.DefaultSchema) is not{} written){
            throw Unsupported(at,$"カーソル {name} の繰り返しの中で書く表を調べきれないため変換できません。{advice}");
        }
        if(written.Count==0){return;}
        if(this.database.Reads(select,this.catalog.DefaultSchema) is not{} read){
            throw Unsupported(at,$"カーソル {name} が読む表を調べきれないため変換できません。{advice}");
        }
        if(read.FirstOrDefault(written.Contains) is{} both){
            throw Unsupported(at,$"カーソル {name} は、繰り返しの中で書く表 {SourceDatabase.Describe(both)} を読みます。書いた行をまた読むことがあるため変換できません。{advice}");
        }
    }

    private static ScalarExpression Bare(ScalarExpression value)=>value is ParenthesisExpression inner?Bare(inner.Expression):value;
    private static BooleanComparisonExpression? Comparison(BooleanExpression test)=>
        test is BooleanParenthesisExpression inner?Comparison(inner.Expression):test as BooleanComparisonExpression;
    private static bool FetchStatus(BooleanExpression test,params BooleanComparisonType[] kinds)=>Comparison(test) is{} compared&&kinds.Contains(compared.ComparisonType)
        &&(Status(compared.FirstExpression)&&Zero(compared.SecondExpression)||Status(compared.SecondExpression)&&Zero(compared.FirstExpression));
    private static bool Status(ScalarExpression value)=>Bare(value) is GlobalVariableExpression{Name:var name}&&name.Equals("@@FETCH_STATUS",StringComparison.OrdinalIgnoreCase);
    private static bool Zero(ScalarExpression value)=>Bare(value) is IntegerLiteral{Value:"0"};
    private static bool AlwaysTrue(BooleanExpression test)=>Comparison(test) is{ComparisonType:BooleanComparisonType.Equals} same
        &&Bare(same.FirstExpression) is IntegerLiteral left&&Bare(same.SecondExpression) is IntegerLiteral right&&left.Value==right.Value;
    private sealed class Flow:TSqlFragmentVisitor{
        private int inner;
        internal ContinueStatement? Continue{get;private set;}
        internal ReturnStatement? Return{get;private set;}
        public override void ExplicitVisit(WhileStatement node){
            this.inner++;
            base.ExplicitVisit(node);
            this.inner--;
        }
        public override void Visit(ContinueStatement node){if(this.inner==0){this.Continue??=node;}}
        internal BreakStatement? Break{get;private set;}
        public override void Visit(BreakStatement node){if(this.inner==0){this.Break??=node;}}
        public override void Visit(ReturnStatement node)=>this.Return??=node;
    }
    // 行の値や条件の中で、ほかの表を読むか。その行を ToArray で読むと、公開前の DB アクセスの検査が断るので、結果の列の形で書く。
    private bool ReadsInside(TSqlFragment query){
        HashSet<CommonTableExpression> seen=[];
        return Inside(query);

        bool Inside(TSqlFragment part){
            var visitor=new Subqueries();
            part.Accept(visitor);
            return visitor.Found||visitor.Tables.Select(table=>this.binder.NamedDefinition(table)).Any(written=>written is not null&&seen.Add(written)&&Inside(written.QueryExpression));
        }
    }
    private sealed class Subqueries:TSqlFragmentVisitor{
        internal bool Found{get;private set;}
        internal List<SchemaObjectName> Tables{get;}=[];
        public override void Visit(ScalarSubquery node)=>this.Found=true;
        public override void Visit(FunctionCall node)=>this.Found|=node.CallTarget is not null;
        public override void Visit(NamedTableReference node)=>this.Tables.Add(node.SchemaObject);
    }
}
