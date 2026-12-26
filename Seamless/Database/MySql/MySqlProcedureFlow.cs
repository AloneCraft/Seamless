using System.Collections.Immutable;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.MySql;

/// <summary>
/// 手続きの文の流れを調べ、同じ結果にならない形を断る。
/// MySQL は、取引の外の文を1つずつ確定し、失敗した文だけを取り消す。ここは SQL Server と同じなので、調べるのは取引の始めと終わりだけでよい。
/// </summary>
internal sealed class MySqlProcedureFlow{
    // CATCH が、最初に取引を取り消すか。TRY の外では null。
    private Rollback? guard;
    // 中のエラーで、CATCH へ移ることがあるか。
    private bool fails;
    // 繰り返しに入ったときの、開いている取引の数。繰り返しの外では null。
    private int? loop;
    // 取引か、その途中までを取り消す文があるか。
    private bool undoes;
    // 呼び出す手続きが、取引を使うか。
    private Func<NativeProcedureCall,bool> transacts=static _=>false;
    // トリガーの動く表へ書くか、書く手続きを呼び出すか。
    private Func<NativeScalarStatement,bool> fires=static _=>false;
    private enum Rollback{None,WhenOpen,Always}

    internal static bool IsZero(NativeExpression value)=>value is NativeConstantExpression{Value:null or 0};
    /// <summary>0 でない戻り値を返すことがあるか。</summary>
    internal static bool ReturnsStatus(ImmutableArray<NativeScalarStatement> statements)=>All(statements).Any(static statement=>statement is NativeProcedureExit{Value:{} value}&&!IsZero(value));
    /// <summary>入れ子の中まで、すべての文。</summary>
    internal static IEnumerable<NativeScalarStatement> All(ImmutableArray<NativeScalarStatement> statements)=>statements.SelectMany(static statement=>(statement switch{
        NativeScalarIf branch=>All(branch.WhenTrue).Concat(All(branch.WhenFalse)),
        NativeProcedureWhile loop=>All(loop.Body),
        NativeProcedureCatch guarded=>All(guarded.Body).Concat(All(guarded.Handler)),
        NativeProcedureLocal local=>All([local.Statement]),
        _=>[]
    }).Prepend(statement));
    /// <summary>同じ結果にならない形を断る。</summary>
    internal static void Check(ImmutableArray<NativeScalarStatement> statements,Func<NativeProcedureCall,bool> transacts,Func<NativeScalarStatement,bool> fires){
        var depth=0;
        var flow=new MySqlProcedureFlow{transacts=transacts,fires=fires,undoes=All(statements).Any(static statement=>statement is NativeProcedureTransaction{Action:NativeTransactionAction.Rollback or NativeTransactionAction.RollbackToSavepoint})};
        if(flow.Run(statements,ref depth)){End(depth);}
    }
    private static void End(int depth){
        if(depth!=0){throw new NotSupportedException("取引を開いたまま終わる手続きは、MySQL の形で書けません。");}
    }
    private static int Same(int left,int right)=>left==right?left:throw new NotSupportedException("場合によって取引を開いたり閉じたりする手続きは、MySQL の形で書けません。");
    // CATCH の最初で、取引の全体を取り消しているか。
    private static Rollback StartsWithRollback(ImmutableArray<NativeScalarStatement> handler)=>handler.FirstOrDefault(static statement=>statement is not NativeProcedurePosition) switch{
        NativeProcedureTransaction{Action:NativeTransactionAction.Rollback}=>Rollback.Always,
        NativeScalarIf{Condition:NativeBinaryExpression{Operator:">" or "!=",Left:NativeSqlOperator{Operator:"GlobalVariable",Operands:[NativeConstantExpression{Value:"TRANCOUNT"}]},Right:NativeConstantExpression{Value:0}},WhenFalse:[]} branch
            when branch.WhenTrue.Where(static statement=>statement is not NativeProcedurePosition).ToArray() is [NativeProcedureTransaction{Action:NativeTransactionAction.Rollback}]=>Rollback.WhenOpen,
        _=>Rollback.None
    };
    // 失敗しうる文に来た。
    private void Fail(int depth){
        if(this.guard is not{} current){return;}
        // SQL Server では、エラーの種類によって、続きの文を実行できない取引になる。
        if(current==Rollback.None&&depth!=0){throw new NotSupportedException("TRY の中で始めた取引を、CATCH の最初で取り消さない手続きは、MySQL の形で書けません。");}
        if(current==Rollback.Always&&depth==0){throw new NotSupportedException("取引が始まっていないときにも CATCH で取り消す手続きは、MySQL の形で書けません。@@TRANCOUNT を調べてから取り消してください。");}
        this.fails=true;
    }
    // 続きの文へ進むなら true。
    private bool Run(ImmutableArray<NativeScalarStatement> statements,ref int depth){
        foreach(var statement in statements){
            if(!this.Run(statement,ref depth)){return false;}
        }
        return true;
    }
    private bool Run(NativeScalarStatement statement,ref int depth){
        // トリガーが失敗すると、SQL Server は取引の全体を取り消し、MySQL はその文だけを取り消す。
        if(this.guard==Rollback.None&&this.fires(statement)){
            throw new NotSupportedException("TRY の中でトリガーのある表へ書き込み、CATCH の最初で取り消さない手続きは、MySQL の形で書けません。トリガーが失敗すると、SQL Server は取引の全体を取り消しますが、MySQL は失敗した1文だけを取り消します。");
        }
        switch(statement){
            case NativeProcedurePosition or NativeProcedureOption or NativeProcedureDeclare or NativeProcedureWith or NativeProcedureCursorClose or NativeScalarIf{Condition:NativeSqlOperator{Operator:NativeProcedureLocal.Reads}} or NativeScalarSet{Value:NativeConstantExpression or NativeSqlConversion{Operand:NativeConstantExpression}}:return true;
            case NativeScalarIf branch:{
                this.Fail(depth);
                var other=depth;
                var first=this.Run(branch.WhenTrue,ref depth);
                var second=this.Run(branch.WhenFalse,ref other);
                if(first&&second){depth=Same(depth,other);}else if(second){depth=other;}
                return first||second;
            }
            case NativeProcedureWhile repeated:{
                this.Fail(depth);
                var enclosing=this.loop;
                this.loop=depth;
                var inner=depth;
                if(this.Run(repeated.Body,ref inner)){_=Same(depth,inner);}
                this.loop=enclosing;
                return true;
            }
            case NativeProcedureLocal local:return this.Run(local.Statement,ref depth);
            case NativeProcedureExplicitNumbers:return true;
            case NativeProcedureWorkTable or NativeProcedureNumberedWorkTable:
                // 取り消すと、前の回の行が戻ってしまう。
                if(this.loop is not null&&depth!=0){throw new NotSupportedException("繰り返しの中の取引で作る一時表は、MySQL の形で書けません。取引の前で作ってください。");}
                return true;
            case NativeProcedureCursorFetch:
                this.Fail(depth);
                _=Same(this.loop!.Value,depth);
                return true;
            case NativeProcedureInsertRows{Schema:"",Table:var name}:return this.WriteWork(name,depth);
            case NativeProcedureUpdate{Schema:"",Table:var name}:return this.WriteWork(name,depth);
            case NativeProcedureDelete{Schema:"",Table:var name}:return this.WriteWork(name,depth);
            case NativeProcedureCall call:
                if(this.transacts(call)){
                    if(depth!=0){throw new NotSupportedException("取引の中で、取引を使う手続きを呼び出す手続きは、MySQL の形で書けません。 "+call.Schema+"."+call.Name);}
                    // SQL Server では、呼び出した手続きの中で始めた取引が、CATCH まで残る。
                    if(this.guard==Rollback.None){throw new NotSupportedException("TRY の中で取引を使う手続きを呼び出し、CATCH の最初で取り消さない手続きは、MySQL の形で書けません。 "+call.Schema+"."+call.Name);}
                }
                this.Fail(depth);
                return true;
            case NativeProcedureLoopExit:
                _=Same(this.loop!.Value,depth);
                return false;
            case NativeProcedureExit exit:
                if(exit.Value is not (null or NativeConstantExpression)){this.Fail(depth);}
                End(depth);
                return false;
            case NativeProcedureTransaction transaction:
                if((transaction.Action==NativeTransactionAction.Begin)!=(depth==0)){
                    throw new NotSupportedException(depth==0?"始めた取引と、確定か取り消しをする取引が対応しない手続きは、MySQL の形で書けません。":"取引の中で、もう一度取引を始める手続きは、MySQL の形で書けません。");
                }
                depth=transaction.Action is NativeTransactionAction.Commit or NativeTransactionAction.Rollback?0:1;
                return true;
            case NativeProcedureThrow:
                this.Fail(depth);
                return false;
            case NativeProcedureCatch guarded:return this.Guarded(guarded,ref depth);
            default:
                this.Fail(depth);
                return true;
        }
    }
    // 手続きの中だけの表へ書く。
    private bool WriteWork(string name,int depth){
        this.Fail(depth);
        return name.StartsWith('@')&&depth!=0&&this.undoes?throw new NotSupportedException("取り消す取引の中で表変数へ書く手続きは、SQL Server では行が残り、MySQL では消えるため書けません。"):true;
    }
    private bool Guarded(NativeProcedureCatch guarded,ref int depth){
        if(this.guard is not null||depth!=0){throw new NotSupportedException("取引か TRY の中にある TRY は、まだ MySQL の形で書けません。");}
        var rollback=StartsWithRollback(guarded.Handler);
        (this.guard,this.fails)=(rollback,false);
        var completes=this.Run(guarded.Body,ref depth);
        var fails=this.fails;
        this.guard=null;
        // 取り消した後の続きを調べる。取り消しは、始めた取引が残っているときだけ動く。
        var caught=0;
        var handles=this.Run(rollback==Rollback.None?guarded.Handler:[..guarded.Handler.SkipWhile(static statement=>statement is NativeProcedurePosition).Skip(1)],ref caught)&&fails;
        if(completes&&handles){depth=Same(depth,caught);}else if(handles){depth=caught;}
        return completes||handles;
    }
}
