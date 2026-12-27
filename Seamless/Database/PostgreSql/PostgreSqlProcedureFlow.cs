using System.Collections.Immutable;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.PostgreSql;

/// <summary>書いた手続きの形。</summary>
/// <param name="Columns">返す行の列。行を返さなければ null。</param>
/// <param name="ReturnsStatus">0 でない戻り値を返すことがあるか。</param>
/// <param name="Writes">行を書き込むことがあるか。</param>
/// <param name="Transacts">自分で取引を始めるか。</param>
/// <param name="FiresTriggers">トリガーのある表へ書き込むか。</param>
internal sealed record PostgreSqlProcedureShape(ImmutableArray<NativeProcedureColumn>? Columns,bool ReturnsStatus,bool Writes,bool Transacts,bool FiresTriggers){
    /// <summary>引数の型。宣言の順に並ぶ。</summary>
    internal ImmutableArray<(string Name,SqlTypeDescriptor Type)> Parameters{get;init;}=[];
    /// <summary>結果の表を、カーソルの名前で返す形か。</summary>
    internal bool Cursors{get;init;}
}

/// <summary>
/// 手続きの文の流れを調べる。SQL Server は、取引の外の文を1つずつ確定する。PostgreSQL は、呼び出しの全体を1つの取引にし、失敗すると全部取り消す。
/// 失敗したときに残る行が違う形、返す結果の数が1つに決まらない形は、ここで断る。
/// </summary>
internal sealed class PostgreSqlProcedureFlow{
    private readonly ImmutableArray<NativeScalarStatement> statements;
    private readonly List<int> ends=[];
    private NativeExpressionTypes types=null!;
    private NativeTypeSource source=null!;
    // この手続きが行を足す表の、番号の列の型。
    private SqlTypeDescriptor[] numbers=[];
    private IReadOnlySet<(string Schema,string Table)> triggered=null!;
    private Func<NativeProcedureCall,PostgreSqlProcedureShape> callee=null!;
    // 中のエラーを受け取る TRY の、CATCH の形。TRY の外では null。
    private Rollback? guard;
    private bool returnsInTry;
    // 必ず取り消される区間の中か。
    private bool undone;
    private readonly Dictionary<string,NativeProcedureCursorOpen> cursors=new(StringComparer.Ordinal);
    // 繰り返しの1周が終わった所の状態。繰り返しの外では null。
    private State? loop;
    private enum Rollback{None,WhenOpen,Always}
    // Kept: ここで失敗したとき、SQL Server には残る書き込みがある。Depth: 開いている取引と、取り消すと決まっている区間の数。
    private record struct State(bool Kept,bool Pending,int Depth,int Results);

    internal PostgreSqlProcedureFlow(ImmutableArray<NativeScalarStatement> statements){
        this.statements=statements;
        this.ReturnsStatus=Exits(statements).Any(static exit=>exit.Value is{} value&&!IsZero(value));
    }
    /// <summary>0 でない戻り値を返すことがあるか。</summary>
    internal bool ReturnsStatus{get;}
    /// <summary>返す行の列。行を返さなければ null。</summary>
    internal ImmutableArray<NativeProcedureColumn>? Columns{get;private set;}
    /// <summary>行を書き込むことがあるか。呼び出す手続きの分も含む。</summary>
    internal bool Writes{get;private set;}
    /// <summary>取引を始めるか。呼び出す手続きの分も含む。</summary>
    internal bool Transacts{get;private set;}
    /// <summary>トリガーのある表へ書き込むか。呼び出す手続きの分も含む。</summary>
    internal bool FiresTriggers{get;private set;}
    /// <summary>取り消すと決まっている区間の中で、行を返すか。</summary>
    internal bool ReturnsUndone{get;private set;}
    /// <summary>結果の表を、カーソルの名前で返す形か。</summary>
    internal bool Cursors{get;private set;}
    /// <summary>
    /// 返し方を決める。結果の表を2つ以上返すことがある手続きと、行と 0 でない戻り値の両方を返す手続きは、カーソルの形にする。
    /// 表の関数の形では、書けないため。
    /// </summary>
    internal bool ChooseForm(Func<NativeProcedureCall,PostgreSqlProcedureShape> callee){
        var most=0;
        var after=Count(this.statements,0);
        most=Math.Max(most,after);
        return this.Cursors=most>=2||most==1&&this.ReturnsStatus;

        // 終わりまで進んだときの結果の数。進まないなら -1。途中で抜けるときの数は most に入れる。
        int Count(ImmutableArray<NativeScalarStatement> list,int count){
            foreach(var statement in list){
                if(count<0){break;}
                switch(statement){
                    case NativeProcedureLocal local:count=Count([local.Statement],count);break;
                    case NativeProcedureResult:count++;break;
                    case NativeProcedureCall call when callee(call).Columns is not null:count++;break;
                    case NativeScalarIf branch:count=Math.Max(Count(branch.WhenTrue,count),Count(branch.WhenFalse,count));break;
                    case NativeProcedureWhile loop:count=Math.Max(count,Count(loop.Body,count));break;
                    case NativeProcedureCatch guarded:count=Math.Max(Count(guarded.Body,count),Count(guarded.Handler,count));break;
                    case NativeProcedureExit:most=Math.Max(most,count);return -1;
                    case NativeProcedureThrow:return -1;
                }
            }
            return count;
        }
    }
    internal static bool IsZero(NativeExpression value)=>value is NativeConstantExpression{Value:null or 0};
    private static IEnumerable<NativeProcedureExit> Exits(ImmutableArray<NativeScalarStatement> statements)=>statements.SelectMany(static statement=>statement switch{
        NativeProcedureExit exit=>[exit],
        NativeScalarIf branch=>Exits(branch.WhenTrue).Concat(Exits(branch.WhenFalse)),
        NativeProcedureWhile loop=>Exits(loop.Body),
        NativeProcedureCatch guarded=>Exits(guarded.Body).Concat(Exits(guarded.Handler)),
        _=>Enumerable.Empty<NativeProcedureExit>()
    });
    /// <summary>index の文から始まる区間が、必ず取り消されるなら、取り消す文の位置。</summary>
    internal static int? Undone(ImmutableArray<NativeScalarStatement> statements,int index,int end){
        if(statements[index] is not NativeProcedureTransaction{Action:NativeTransactionAction.Begin or NativeTransactionAction.Save} first){return null;}
        for(var position=index+1;position<end;position++){
            if(statements[position] is not NativeProcedureTransaction next){continue;}
            if(next.Action==NativeTransactionAction.RollbackToSavepoint&&first.Action==NativeTransactionAction.Save&&next.Savepoint==first.Savepoint){return position;}
            if(next.Action is NativeTransactionAction.Commit or NativeTransactionAction.Rollback){return first.Action==NativeTransactionAction.Begin&&next.Action==NativeTransactionAction.Rollback?position:null;}
        }
        return null;
    }
    // CATCH の最初で、取引の全体を取り消しているか。
    private static Rollback StartsWithRollback(ImmutableArray<NativeScalarStatement> handler)=>handler.FirstOrDefault(static statement=>statement is not NativeProcedurePosition) switch{
        NativeProcedureTransaction{Action:NativeTransactionAction.Rollback}=>Rollback.Always,
        NativeScalarIf{Condition:NativeBinaryExpression{Operator:">" or "!=",Left:NativeSqlOperator{Operator:"GlobalVariable",Operands:[NativeConstantExpression{Value:"TRANCOUNT"}]},Right:NativeConstantExpression{Value:0}},WhenFalse:[]} branch
            when branch.WhenTrue.Where(static statement=>statement is not NativeProcedurePosition).ToArray() is [NativeProcedureTransaction{Action:NativeTransactionAction.Rollback}]=>Rollback.WhenOpen,
        _=>Rollback.None
    };
    /// <summary>CATCH の文から、最初の取り消しを除いた物。</summary>
    internal static ImmutableArray<NativeScalarStatement> WithoutRollback(ImmutableArray<NativeScalarStatement> handler)=>
        StartsWithRollback(handler)==Rollback.None?handler:[..handler.SkipWhile(static statement=>statement is NativeProcedurePosition).Skip(1)];

    /// <summary>同じ結果にならない形を断る。式の型が決まった後に呼ぶ。</summary>
    /// <param name="triggered">書き込むとトリガーが動く表。</param>
    /// <param name="callee">呼び出す手続きの形。</param>
    internal void Check(NativeExpressionTypes types,NativeTypeSource source,IReadOnlySet<(string Schema,string Table)> triggered,Func<NativeProcedureCall,PostgreSqlProcedureShape> callee){
        this.callee=callee;
        this.triggered=triggered;
        this.types=types;
        this.source=source;
        this.numbers=[..PostgreSqlWriter.All(this.statements).SelectMany(statement=>statement switch{
            NativeProcedureNumberedWorkTable table=>[source.Column("",table.Table.Name,table.Column)!],
            NativeProcedureInsertRows{Schema.Length:>0} insert=>source.Catalog?.Schemas.Where(item=>item.Name==insert.Schema).SelectMany(static item=>item.Tables).Where(item=>item.Name==insert.Table)
                .SelectMany(static item=>item.Columns).Where(static column=>column.IsIdentity).Select(column=>source.Column(insert.Schema,insert.Table,column.Name)!)??[],
            _=>Enumerable.Empty<SqlTypeDescriptor>()
        })];
        var state=new State();
        if(this.Run(this.statements,0,this.statements.Length,ref state)){this.End(state);}
        if(!this.Cursors&&this.ends.Distinct().Count()>1){throw new NotSupportedException("行を返すときと返さないときがある手続きは、PostgreSQL の形で書けません。");}
    }
    private void End(State state){
        if(state.Depth!=0){throw new NotSupportedException("取引を開いたまま終わる手続きは、PostgreSQL の形で書けません。");}
        this.ends.Add(state.Results);
    }
    // 失敗しうる文に来た。
    private void Fail(State state){
        if(state.Kept){throw new NotSupportedException("途中で失敗したとき、前の書き込みが SQL Server では残り、PostgreSQL では消える手続きです。書き込みを1つの取引に入れてください。");}
        if(this.guard==Rollback.None&&state.Depth!=0){throw new NotSupportedException("TRY の中で始めた取引を、CATCH の最初で取り消さない手続きは、PostgreSQL の形で書けません。");}
        if(this.guard==Rollback.Always&&state.Depth==0){throw new NotSupportedException("取引が始まっていないときにも CATCH で取り消す手続きは、PostgreSQL の形で書けません。@@TRANCOUNT を調べてから取り消してください。");}
    }
    private void Use(State state,params IEnumerable<NativeExpression> expressions){if(!expressions.All(this.IsSafe)){this.Fail(state);}}
    // 続きの文へ進むなら true。
    private bool Run(ImmutableArray<NativeScalarStatement> list,int start,int end,ref State state){
        for(var index=start;index<end;index++){
            if(Undone(list,index,end) is{} last){
                if(list[index] is NativeProcedureTransaction{Action:NativeTransactionAction.Begin}&&state.Depth!=0){throw Nested();}
                this.Transacts=true;
                var inner=state with{Depth=state.Depth+1};
                var enclosing=this.undone;
                this.undone=true;
                try{if(!this.Run(list,index+1,last,ref inner)){return false;}}finally{this.undone=enclosing;}
                // 取り消した書き込みは、どちらの製品でも残らない。
                state=state with{Results=inner.Results};
                index=last;
                continue;
            }
            if(!this.Run(list[index],ref state)){return false;}
        }
        return true;
    }
    private static NotSupportedException Nested()=>new("取引の中で、もう一度取引を始める手続きは、PostgreSQL の形で書けません。");
    private bool Run(NativeScalarStatement statement,ref State state){
        switch(statement){
            case NativeProcedurePosition or NativeProcedureOption or NativeProcedureDeclare or NativeProcedureExplicitNumbers or NativeProcedureWith or NativeScalarIf{Condition:NativeSqlOperator{Operator:NativeProcedureLocal.Reads}}:return true;
            case NativeProcedureLocal local:return this.Run(local.Statement,ref state);
            case NativeProcedureWorkTable or NativeProcedureNumberedWorkTable:
                if(this.loop is not null||this.guard is not null){throw new NotSupportedException("繰り返しか TRY の中で作る一時表は、PostgreSQL の形で書けません。手続きの初めで作ってください。");}
                return true;
            case NativeProcedureCursorOpen open:
                this.cursors[open.Name]=open;
                if(!this.IsSafe(open.Rows)){this.Fail(state);}
                return true;
            case NativeProcedureCursorFetch fetch:
                this.Repeat(state);
                if(fetch.Targets.Where((target,index)=>!this.Fits(this.types.Get(this.cursors[fetch.Name].Rows.Items[index]),this.types.Variables[target])).Any()){this.Fail(state);}
                return true;
            case NativeProcedureCursorClose:return true;
            case NativeScalarSet assignment:
                this.Use(state,assignment.Value);
                if(!this.Fits(assignment.Value,this.types.Variables[assignment.Name])){this.Fail(state);}
                return true;
            case NativeScalarIf branch:{
                this.Use(state,branch.Condition);
                var other=state;
                var first=this.Run(branch.WhenTrue,0,branch.WhenTrue.Length,ref state);
                var second=this.Run(branch.WhenFalse,0,branch.WhenFalse.Length,ref other);
                if(first&&second){state=Join(state,other);}
                else if(second){state=other;}
                return first||second;
            }
            case NativeProcedureWhile loop:{
                // 2周目は、1周目の書き込みの後になる。
                for(var pass=0;pass<2;pass++){
                    this.Use(state,loop.Condition);
                    var inner=state;
                    var enclosing=this.loop;
                    this.loop=state;
                    if(this.Run(loop.Body,0,loop.Body.Length,ref inner)){this.Repeat(inner);}
                    state=this.loop.Value;
                    this.loop=enclosing;
                }
                return true;
            }
            case NativeProcedureLoopExit:this.Repeat(state);return false;
            case NativeProcedureExit exit:
                if(exit.Value is{} value){
                    this.Use(state,value);
                    if(!this.Fits(this.types.Get(value),SqlTypeRules.Int)){this.Fail(state);}
                }
                this.End(state);
                return false;
            case NativeProcedureTransaction{Action:NativeTransactionAction.Begin}:
                if(state.Depth!=0){throw Nested();}
                this.Transacts=true;
                state=state with{Depth=1,Pending=false};
                return true;
            case NativeProcedureTransaction{Action:NativeTransactionAction.Commit}:
                if(state.Depth!=1){throw new NotSupportedException("始めた取引と確定する取引が対応しない手続きは、PostgreSQL の形で書けません。");}
                state=state with{Depth=0,Kept=state.Kept||state.Pending,Pending=false};
                return true;
            // 取り消しに使わない途中の場所は、何もしない。
            case NativeProcedureTransaction{Action:NativeTransactionAction.Save}:return true;
            case NativeProcedureThrow:
                this.Fail(state);
                return false;
            case NativeProcedureCatch guarded:return this.Guarded(guarded,ref state);
            case NativeProcedureResult result:{
                this.Return(result.Columns,state);
                if(!this.IsSafe(result.Rows)||result.Columns.Where((column,index)=>!this.Fits(this.types.Get(result.Rows.Items[index]),NativeTypeSource.Parse(column.SqlType))).Any()){this.Fail(state);}
                state=state with{Results=state.Results+1};
                return true;
            }
            case NativeProcedureCall call:{
                var target=this.callee(call);
                if(target.Transacts&&state.Depth!=0){throw Nested();}
                // 呼び出した先で始めた取引と、トリガーの失敗は、CATCH に来たときに SQL Server では開いたままか、全部の取り消しになる。
                if(this.guard==Rollback.None&&(target.Transacts||target.FiresTriggers)){
                    throw new NotSupportedException("取引を使う手続きか、トリガーのある表へ書き込む手続きを TRY の中で呼び、CATCH の最初で取り消さない手続きは、PostgreSQL の形で書けません。");
                }
                this.Fail(state);
                if(target.Columns is{} columns){
                    this.Return(columns,state);
                    state=state with{Results=state.Results+1};
                }
                (this.Transacts,this.FiresTriggers)=(this.Transacts||target.Transacts,this.FiresTriggers||target.FiresTriggers);
                if(target.Writes){
                    this.Writes=true;
                    state=state.Depth==0?state with{Kept=true}:state with{Pending=true};
                }
                // 受け取った値が変数に入らなければ、書き込んだ後の失敗になる。
                if(call.Arguments.Where((argument,index)=>argument is{IsOutput:true,Value:NativeParameterExpression variable}&&!this.Fits(Passed(argument,index),this.types.Variables[variable.Name])).Any()){this.Fail(state);}
                return true;

                SqlTypeDescriptor Passed(NativeProcedureArgument argument,int index)=>argument.Name is{} name
                    ?target.Parameters.First(parameter=>parameter.Name.Equals(name.TrimStart('@'),StringComparison.OrdinalIgnoreCase)).Type:target.Parameters[index].Type;
            }
            case NativeProcedureAssignment assignment:
                if(!this.IsSafe(assignment.Rows)||assignment.Targets.Where((target,index)=>!this.Fits(this.types.Get(assignment.Rows.Items[index]),this.types.Variables[target])).Any()){this.Fail(state);}
                return true;
            case NativeProcedureInsertRows{Schema:"",Table:var name}:return this.WriteWork(name,ref state);
            case NativeProcedureUpdate{Schema:"",Table:var name}:return this.WriteWork(name,ref state);
            case NativeProcedureDelete{Schema:"",Table:var name}:return this.WriteWork(name,ref state);
            case NativeProcedureInsertRows or NativeProcedureUpdate or NativeProcedureDelete or NativeProcedureMerge:
                // SQL Server では、トリガーの失敗が取引の全体を取り消す。PostgreSQL は TRY の中だけを取り消す。
                var fires=this.triggered.Contains(statement switch{
                    NativeProcedureInsertRows insert=>(insert.Schema,insert.Table),
                    NativeProcedureUpdate update=>(update.Schema,update.Table),
                    NativeProcedureMerge merge=>(merge.Schema,merge.Table),
                    _=>(((NativeProcedureDelete)statement).Schema,((NativeProcedureDelete)statement).Table)
                });
                (this.Writes,this.FiresTriggers)=(true,this.FiresTriggers||fires);
                if(this.guard==Rollback.None&&fires){throw new NotSupportedException("トリガーのある表へ TRY の中で書き込み、CATCH の最初で取り消さない手続きは、PostgreSQL の形で書けません。");}
                this.Fail(state);
                state=state.Depth==0?state with{Kept=true}:state with{Pending=true};
                return true;
            // 書く側が先に断る。
            default:throw new InvalidOperationException(statement.GetType().Name);
        }
    }
    // 手続きの中だけの表へ書く文に来た。手続きが失敗すれば表も無くなるので、後の失敗で違いが出るのは、エラーを受け取った後に読める TRY の中だけ。
    private bool WriteWork(string name,ref State state){
        this.Fail(state);
        if(name.StartsWith('@')&&state.Depth!=0&&(this.undone||this.guard is not null)){
            throw new NotSupportedException("取り消す取引の中で表変数へ書く手続きは、SQL Server では行が残り、PostgreSQL では消えるため書けません。");
        }
        if(this.guard is not null){state=state.Depth==0?state with{Kept=true}:state with{Pending=true};}
        return true;
    }
    // 行を返す文に来た。
    private void Return(ImmutableArray<NativeProcedureColumn> columns,State state){
        if(state.Results!=0&&!this.Cursors){throw new NotSupportedException("行の集まりを2つ以上返す手続きは、PostgreSQL の形で書けません。");}
        if(this.loop is not null){throw new NotSupportedException("繰り返しの中で行を返す手続きは、PostgreSQL の形で書けません。");}
        // カーソルの形では、表ごとに列が違ってよい。
        if(!this.Cursors&&this.Columns is{} known&&!known.SequenceEqual(columns)){throw new NotSupportedException("場合によって違う列を返す手続きは、PostgreSQL の形で書けません。");}
        this.Columns=columns;
        this.returnsInTry|=this.guard is not null;
        this.ReturnsUndone|=this.undone;
    }
    private void Repeat(State state)=>this.loop=this.Join(this.loop!.Value,state);
    private State Join(State left,State right){
        if(left.Depth!=right.Depth){throw new NotSupportedException("場合によって取引を開いたり閉じたりする手続きは、PostgreSQL の形で書けません。");}
        if(!this.Cursors&&left.Results!=right.Results){throw new NotSupportedException("行を返すときと返さないときがある手続きは、PostgreSQL の形で書けません。");}
        return new(left.Kept||right.Kept,left.Pending||right.Pending,left.Depth,Math.Max(left.Results,right.Results));
    }
    private bool Guarded(NativeProcedureCatch guarded,ref State state){
        if(this.guard is not null||state.Depth!=0){throw new NotSupportedException("取引か TRY の中にある TRY は、まだ PostgreSQL の形で書けません。");}
        var rollback=StartsWithRollback(guarded.Handler);
        this.guard=rollback;
        // TRY の中で起きたエラーは、TRY の中の書き込みだけを取り消す。前の書き込みは、どちらの製品でも残る。
        var inner=state with{Kept=false};
        this.returnsInTry=false;
        var completes=this.Run(guarded.Body,0,guarded.Body.Length,ref inner);
        this.guard=null;
        var handler=WithoutRollback(guarded.Handler);
        var caught=state;
        var normal=this.ends.Count;
        var handles=this.Run(handler,0,handler.Length,ref caught);
        if(this.returnsInTry&&(handles||this.ends.Count!=normal)){throw new NotSupportedException("TRY の中で行を返し、CATCH の後も続く手続きは、PostgreSQL の形で書けません。");}
        inner=inner with{Kept=inner.Kept||state.Kept};
        if(completes&&handles){state=Join(inner,caught);}
        else if(completes){state=inner;}
        else if(handles){state=caught;}
        return completes||handles;
    }

    // ---- 失敗しない式 ----
    private bool IsSafe(NativeProcedureRows rows)=>rows.Items.All(this.IsSafe)&&this.IsSafe(rows.Source);
    private bool IsSafe(NativeQuery query)=>query is{RecursiveCte:null,SystemTimeAsOf:null}&&query.Stages.All(stage=>stage switch{
        NativeFilter filter=>this.IsSafe(filter.Predicate),
        NativeSelect select=>select.Columns.All(column=>this.IsSafe(column.Expression)),
        NativeOrder order=>this.IsSafe(order.Ordering.Expression),
        NativeTake=>true,
        _=>false
    });
    /// <summary>どんな値でもエラーにならない式。分からない式は、失敗しうると見なす。</summary>
    private bool IsSafe(NativeExpression expression)=>expression switch{
        NativeConstantExpression or NativeParameterExpression or NativeColumnExpression=>true,
        NativeUnaryExpression{Operator:"!"} not=>this.IsSafe(not.Operand),
        NativeLocalExpression local=>this.IsSafe(local.Expression),
        // 文字と数を比べると、文字を数に変換する所で失敗しうる。
        NativeBinaryExpression{Operator:"&&" or "||"} both=>this.IsSafe(both.Left)&&this.IsSafe(both.Right),
        NativeBinaryExpression binary=>this.IsSafe(binary.Left)&&this.IsSafe(binary.Right)&&this.types.Find(binary.Left) is{} left&&this.types.Find(binary.Right) is{} right
            &&(SqlTypeRules.IsString(left)==SqlTypeRules.IsString(right)||SqlTypeRules.IsNull(left)||SqlTypeRules.IsNull(right)),
        NativeSqlConversion{Style:null} conversion=>this.IsSafe(conversion.Operand)&&this.types.Find(conversion.Operand) is not null&&this.types.Find(conversion) is{} to&&this.Fits(conversion.Operand,to),
        NativeSqlOperator{Operator:"GlobalVariable"}=>true,
        _ when ReadsIdentity(expression)=>true,
        NativeSqlOperator{Operator:"IsNull"} missing=>missing.Operands.All(this.IsSafe),
        _=>false
    };
    private static bool ReadsIdentity(NativeExpression expression)=>expression is NativeSqlOperator{Operator:"GlobalVariable",Operands:[NativeConstantExpression{Value:"IDENTITY"}]}
        or NativeSqlOperator{Operator:"Function",Operands:[NativeConstantExpression{Value:"SCOPE_IDENTITY"}]}
        // 番号は整数なので、丸めても変わらない。
        ||expression is NativeSqlOperator{Operator:"Round",Operands:[var rounded,..]}&&ReadsIdentity(rounded);
    // 最後に付けた番号の型は decimal(38,0) でも、値は番号の列の型に入っている。
    private bool Fits(NativeExpression value,SqlTypeDescriptor to)=>ReadsIdentity(value)?this.numbers.All(type=>this.Fits(type,to)):this.Fits(this.types.Get(value),to);
    // from の値が、必ず to に入るか。
    private bool Fits(SqlTypeDescriptor from,SqlTypeDescriptor to){
        if(SqlTypeRules.IsNull(from)){return true;}
        if(SqlTypeRules.IsString(from)&&SqlTypeRules.IsString(to)){
            // varchar に無い文字と、絵文字の途中で切れる文字は、実行したときのエラーになる。
            return (SqlTypeRules.IsUnicode(to)||!SqlTypeRules.IsUnicode(from))&&(to.Length is null or -1||from.Length is>0&&from.Length<=to.Length);
        }
        if(from.Name==to.Name&&from.Name!="decimal"){return !SqlTypeRules.IsBinary(from)&&(from.Scale??7)<=(to.Scale??7);}
        return Digits(from) is{} digits&&Digits(to) is{} limit&&digits<=limit||from.Name=="decimal"&&to.Name=="decimal"&&Whole(from)<=Whole(to)&&from.Scale<=to.Scale;

        static int? Digits(SqlTypeDescriptor type)=>type.Name switch{"bit"=>0,"tinyint"=>1,"smallint"=>2,"int"=>3,"bigint"=>4,_=>null};
        static int Whole(SqlTypeDescriptor type)=>(type.Precision??18)-(type.Scale??0);
    }
}
