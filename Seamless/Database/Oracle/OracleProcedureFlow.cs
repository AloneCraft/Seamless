using System.Collections.Immutable;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.Oracle;

/// <summary>
/// 手続きの文の流れを調べ、同じ結果にならない形を断る。
/// SQL Server は、取引の外の文を1つずつ確定する。Oracle は、手続きの外までエラーが出ると、その呼び出しが書いた行をすべて取り消す。
/// 手続きの中で受け止めたエラーなら、失敗した文だけが取り消され、前の書き込みは SQL Server と同じく残る。
/// </summary>
/// <param name="triggered">書き込むとトリガーが動く表。</param>
internal sealed class OracleProcedureFlow(NativeExpressionTypes types,OracleTextStates states,IReadOnlySet<(string Schema,string Table)> triggered){
    // 中のエラーを受け取る TRY。TRY の外では null。
    private Guard? guard;
    // 繰り返しの1周が終わった所の状態。繰り返しの外では null。
    private State? loop;
    private enum Rollback{None,WhenOpen,Always}
    // Kept: 失敗して CATCH へ移るとき、確定した書き込みが残る。
    private sealed class Guard(Rollback rollback){
        internal Rollback Rollback=>rollback;
        internal bool Kept{get;set;}
        internal bool Fails{get;set;}
    }
    /// <param name="Kept">SQL Server では、もう確定した書き込みがある。</param>
    /// <param name="Pending">開いている取引の中に、書き込みがある。</param>
    /// <param name="Depth">開いている取引の数。</param>
    /// <param name="Returned">開いている取引の中で、行を返した。</param>
    /// <param name="Late">返した行の計算が、読むときに失敗しうる。</param>
    private record struct State(bool Kept,bool Pending,int Depth,bool Returned,bool Late);

    internal static bool IsZero(NativeExpression value)=>value is NativeConstantExpression{Value:null or 0};
    /// <summary>0 でない戻り値を返すことがあるか。</summary>
    internal static bool ReturnsStatus(ImmutableArray<NativeScalarStatement> statements)=>All(statements).Any(static statement=>statement is NativeProcedureExit{Value:{} value}&&!IsZero(value));
    /// <summary>入れ子の中まで、すべての文。</summary>
    internal static IEnumerable<NativeScalarStatement> All(ImmutableArray<NativeScalarStatement> statements)=>statements.SelectMany(static statement=>(statement switch{
        NativeScalarIf branch=>All(branch.WhenTrue).Concat(All(branch.WhenFalse)),
        NativeProcedureWhile loop=>All(loop.Body),
        NativeProcedureCatch guarded=>All(guarded.Body).Concat(All(guarded.Handler)),
        _=>[]
    }).Prepend(statement));
    // CATCH の最初で、取引の全体を取り消しているか。
    private static Rollback StartsWithRollback(ImmutableArray<NativeScalarStatement> handler)=>handler.FirstOrDefault(static statement=>statement is not NativeProcedurePosition) switch{
        NativeProcedureTransaction{Action:NativeTransactionAction.Rollback}=>Rollback.Always,
        NativeScalarIf{Condition:NativeBinaryExpression{Operator:">" or "!=",Left:NativeSqlOperator{Operator:"GlobalVariable",Operands:[NativeConstantExpression{Value:"TRANCOUNT"}]},Right:NativeConstantExpression{Value:0}},WhenFalse:[]} branch
            when branch.WhenTrue.Where(static statement=>statement is not NativeProcedurePosition).ToArray() is [NativeProcedureTransaction{Action:NativeTransactionAction.Rollback}]=>Rollback.WhenOpen,
        _=>Rollback.None
    };

    /// <summary>同じ結果にならない形を断る。式の型が決まった後に呼ぶ。</summary>
    internal void Check(ImmutableArray<NativeScalarStatement> statements){
        var state=new State();
        if(this.Run(statements,0,ref state)){End(state);}
    }
    private static void End(State state){
        if(state.Depth!=0){throw new NotSupportedException("取引を開いたまま終わる手続きは、Oracle の形で書けません。");}
    }
    // 失敗しうる文に来た。
    private void Fail(State state){
        if(this.guard is not{} current){
            if(state.Kept){throw new NotSupportedException("途中で失敗したとき、前の書き込みが SQL Server では残り、Oracle では消える手続きです。書き込みを1つの取引に入れてください。");}
            return;
        }
        if(current.Rollback==Rollback.None&&state.Depth!=0){throw new NotSupportedException("TRY の中で始めた取引を、CATCH の最初で取り消さない手続きは、まだ Oracle の形で書けません。");}
        if(current.Rollback==Rollback.Always&&state.Depth==0){throw new NotSupportedException("取引が始まっていないときにも CATCH で取り消す手続きは、Oracle の形で書けません。@@TRANCOUNT を調べてから取り消してください。");}
        if(state.Returned){throw Invalidated();}
        current.Fails=true;
        current.Kept|=state.Kept;
    }
    private static NotSupportedException Invalidated()=>new("取り消すことのある取引の中で行を返す手続きは、Oracle の形で書けません。取り消すと、返した行も読めなくなります。");
    private void Use(State state,NativeExpression expression){if(!this.IsSafe(expression)){this.Fail(state);}}
    // 続きの文へ進むなら true。
    private bool Run(ImmutableArray<NativeScalarStatement> list,int start,ref State state){
        for(var index=start;index<list.Length;index++){
            if(state.Late&&list[index] is not (NativeProcedurePosition or NativeProcedureOption or NativeProcedureExit{Value:null or NativeConstantExpression})){
                throw new NotSupportedException("返す行の計算が失敗しうるとき、その後にも文がある手続きは、Oracle の形で書けません。Oracle では、手続きが終わって行を読むときに失敗します。");
            }
            if(!this.Run(list[index],ref state)){return false;}
        }
        return true;
    }
    private bool Run(NativeScalarStatement statement,ref State state){
        switch(statement){
            case NativeProcedurePosition or NativeProcedureOption or NativeProcedureDeclare:return true;
            case NativeScalarSet assignment:
                this.Use(state,assignment.Value);
                if(!this.Fits(types.Get(assignment.Value),types.Variables[assignment.Name])){this.Fail(state);}
                return true;
            case NativeScalarIf branch:{
                this.Use(state,branch.Condition);
                var other=state;
                var first=this.Run(branch.WhenTrue,0,ref state);
                var second=this.Run(branch.WhenFalse,0,ref other);
                if(first&&second){state=Join(state,other);}
                else if(second){state=other;}
                return first||second;
            }
            case NativeProcedureWhile repeated:{
                // 2周目は、1周目の書き込みの後になる。
                for(var pass=0;pass<2;pass++){
                    this.Use(state,repeated.Condition);
                    var inner=state;
                    var enclosing=this.loop;
                    this.loop=state;
                    if(this.Run(repeated.Body,0,ref inner)){this.Repeat(inner);}
                    state=this.loop.Value;
                    this.loop=enclosing;
                }
                return true;
            }
            case NativeProcedureLoopExit:this.Repeat(state);return false;
            case NativeScalarReturn:return false;
            case NativeProcedureExit exit:
                if(exit.Value is{} value){
                    this.Use(state,value);
                    if(!this.Fits(types.Get(value),SqlTypeRules.Int)){this.Fail(state);}
                }
                End(state);
                return false;
            case NativeProcedureTransaction transaction:Run(transaction.Action,ref state);return true;
            case NativeProcedureThrow:
                this.Fail(state);
                return false;
            case NativeProcedureCatch guarded:return this.Guarded(guarded,ref state);
            case NativeProcedureResult result:
                // 開いたままの問い合わせの数には、DB の設定で決まる上限がある。
                if(this.loop is not null){throw new NotSupportedException("繰り返しの中で行を返す手続きは、Oracle の形で書けません。返せる結果の数に上限があります。");}
                if(!this.IsSafe(result.Rows)||result.Columns.Where((column,index)=>!this.Fits(types.Get(result.Rows.Items[index]),NativeTypeSource.Parse(column.SqlType))).Any()){
                    if(this.guard is not null){throw new NotSupportedException("TRY の中で、計算の失敗しうる行を返す手続きは、Oracle の形で書けません。手続きが終わって行を読むときに失敗するので、CATCH が動きません。");}
                    state=state with{Late=true};
                }
                state=state with{Returned=state.Returned||state.Depth!=0};
                return true;
            case NativeProcedureAssignment assignment:
                if(!this.IsSafe(assignment.Rows)||assignment.Targets.Where((target,index)=>!this.Fits(types.Get(assignment.Rows.Items[index]),types.Variables[target])).Any()){this.Fail(state);}
                return true;
            case NativeProcedureInsertRows or NativeProcedureUpdate or NativeProcedureDelete:
                // SQL Server は、トリガーが失敗すると取引の全体を取り消す。CATCH が続けると、呼んだ側は、前の書き込みが残っていることに気付けない。
                if(this.guard is{Rollback:Rollback.None}&&triggered.Contains(statement switch{
                    NativeProcedureInsertRows insert=>(insert.Schema,insert.Table),
                    NativeProcedureUpdate update=>(update.Schema,update.Table),
                    NativeProcedureDelete delete=>(delete.Schema,delete.Table),
                    _=>throw new InvalidOperationException(statement.GetType().Name)
                })){throw new NotSupportedException("トリガーのある表へ TRY の中で書き込み、CATCH の最初で取り消さない手続きは、Oracle の形で書けません。");}
                this.Fail(state);
                state=state.Depth==0?state with{Kept=true}:state with{Pending=true};
                return true;
            // 書く側が先に断る。
            default:throw new InvalidOperationException(statement.GetType().Name);
        }
    }
    private static void Run(NativeTransactionAction action,ref State state){
        switch(action){
            case NativeTransactionAction.Begin:
                if(state.Depth!=0){throw new NotSupportedException("取引の中で、もう一度取引を始める手続きは、Oracle の形で書けません。");}
                state=state with{Depth=1,Pending=false};
                return;
            case NativeTransactionAction.Commit:
                if(state.Depth!=1){throw Unmatched();}
                state=state with{Depth=0,Kept=state.Kept||state.Pending,Pending=false,Returned=false};
                return;
            case NativeTransactionAction.Save:
                if(state.Depth!=1){throw Unmatched();}
                return;
            case NativeTransactionAction.RollbackToSavepoint:
                if(state.Depth!=1){throw Unmatched();}
                if(state.Returned){throw Invalidated();}
                return;
            default:
                if(state.Depth!=1){throw Unmatched();}
                if(state.Returned){throw Invalidated();}
                state=state with{Depth=0,Pending=false};
                return;
        }
        static NotSupportedException Unmatched()=>new("始めた取引と、確定か取り消しをする取引が対応しない手続きは、Oracle の形で書けません。");
    }
    private void Repeat(State state)=>this.loop=Join(this.loop!.Value,state);
    private static State Join(State left,State right)=>left.Depth==right.Depth
        ?new(left.Kept||right.Kept,left.Pending||right.Pending,left.Depth,left.Returned||right.Returned,left.Late||right.Late)
        :throw new NotSupportedException("場合によって取引を開いたり閉じたりする手続きは、Oracle の形で書けません。");
    private bool Guarded(NativeProcedureCatch guarded,ref State state){
        if(this.guard is not null||state.Depth!=0){throw new NotSupportedException("取引か TRY の中にある TRY は、まだ Oracle の形で書けません。");}
        var rollback=StartsWithRollback(guarded.Handler);
        var current=this.guard=new(rollback);
        var inner=state;
        var completes=this.Run(guarded.Body,0,ref inner);
        this.guard=null;
        // 失敗しない TRY でも、CATCH の形は調べておく。取り消しは、始めた取引が残っているときだけ動く。
        var caught=state with{Kept=state.Kept||current.Kept};
        var handler=guarded.Handler;
        if(rollback!=Rollback.None){handler=[..handler.SkipWhile(static statement=>statement is NativeProcedurePosition).Skip(1)];}
        var handles=this.Run(handler,0,ref caught)&&current.Fails;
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
        NativeBinaryExpression{Operator:"&&" or "||"} both=>this.IsSafe(both.Left)&&this.IsSafe(both.Right),
        // 文字と数を比べると、文字を数に変換する所で失敗しうる。長い文字どうしは、比べられずにエラーになることがある。
        NativeBinaryExpression binary=>this.IsSafe(binary.Left)&&this.IsSafe(binary.Right)&&types.Find(binary.Left) is{} left&&types.Find(binary.Right) is{} right
            &&(SqlTypeRules.IsString(left)==SqlTypeRules.IsString(right)||SqlTypeRules.IsNull(left)||SqlTypeRules.IsNull(right))&&!(states.Get(binary.Left).Long&&states.Get(binary.Right).Long),
        NativeSqlConversion{Style:null} conversion=>this.IsSafe(conversion.Operand)&&types.Find(conversion.Operand) is{} from&&types.Find(conversion) is{} to&&this.Fits(from,to),
        NativeSqlOperator{Operator:"GlobalVariable"}=>true,
        NativeSqlOperator{Operator:"IsNull"} missing=>missing.Operands.All(this.IsSafe),
        _=>false
    };
    // from の値が、必ず to に入るか。
    private bool Fits(SqlTypeDescriptor from,SqlTypeDescriptor to){
        if(SqlTypeRules.IsNull(from)){return true;}
        if(SqlTypeRules.IsString(from)&&SqlTypeRules.IsString(to)){
            // varchar に無い文字は、実行したときのエラーになる。
            return (SqlTypeRules.IsUnicode(to)||!SqlTypeRules.IsUnicode(from))&&from.Length is>0&&from.Length<=OracleWriter.Capacity(to);
        }
        if(from.Name==to.Name&&from.Name!="decimal"){return !SqlTypeRules.IsBinary(from)&&(from.Scale??7)<=(to.Scale??7);}
        return Digits(from) is{} digits&&Digits(to) is{} limit&&digits<=limit||from.Name=="decimal"&&to.Name=="decimal"&&Whole(from)<=Whole(to)&&from.Scale<=to.Scale;

        static int? Digits(SqlTypeDescriptor type)=>type.Name switch{"bit"=>0,"tinyint"=>1,"smallint"=>2,"int"=>3,"bigint"=>4,_=>null};
        static int Whole(SqlTypeDescriptor type)=>(type.Precision??18)-(type.Scale??0);
    }
}
