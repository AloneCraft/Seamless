using System.Collections.Immutable;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;

namespace Seamless.Database.Oracle;

/// <summary>変数の、宣言したときの NULL が読まれることがあるかを、文の流れから調べる。読まれなければ、その NULL を空の文字列と見分ける必要がない。</summary>
internal sealed class OracleInitialValues{
    private readonly string name;
    private bool read;
    private OracleInitialValues(string name)=>this.name=name;
    /// <param name="last">文の後に計算する値。</param>
    internal static bool AreRead(ImmutableArray<NativeScalarStatement> statements,string name,NativeExpression? last){
        var search=new OracleInitialValues(name);
        var assigned=search.Run(statements,false);
        if(last is not null){search.Use(assigned,last);}
        return search.read;
    }
    private bool Names(string target)=>target.Equals(this.name,StringComparison.OrdinalIgnoreCase);
    private void Use(bool assigned,params IEnumerable<NativeExpression?> expressions){
        if(assigned){return;}
        foreach(var expression in expressions){
            if(expression is not null){_=NativeExpressionMap.Map(expression,this.Find);}
        }
    }
    private void Use(bool assigned,NativeProcedureRows? rows){
        if(assigned||rows is null){return;}
        this.Use(assigned,rows.Items);
        _=NativeExpressionMap.Map(rows.Source,this.Find);
    }
    private NativeExpression? Find(NativeExpression expression,int depth){
        this.read|=expression is NativeParameterExpression parameter&&this.Names(parameter.Name);
        return null;
    }
    // assigned は、ここまでに必ず値を入れているか。文の並びの後の値を返す。
    private bool Run(ImmutableArray<NativeScalarStatement> statements,bool assigned){
        foreach(var statement in statements){assigned=this.Run(statement,assigned);}
        return assigned;
    }
    private bool Run(NativeScalarStatement statement,bool assigned){
        switch(statement){
            case NativeProcedureLocal local:return this.Run(local.Statement,assigned);
            case NativeProcedurePosition or NativeProcedureWith or NativeProcedureOption or NativeProcedureDeclare or NativeProcedureTransaction or NativeProcedureLoopExit or NativeProcedureWorkTable or NativeProcedureNumberedWorkTable
                or NativeProcedureExplicitNumbers or NativeProcedureTruncate or NativeProcedureCursorClose:return assigned;
            case NativeScalarSet assignment:
                this.Use(assigned,assignment.Value);
                return assigned||this.Names(assignment.Name);
            // 行が無ければ、この周はここで終わる。後の文へ来るのは、値が入ったときだけ。
            case NativeProcedureCursorFetch fetch:return assigned||fetch.Targets.Any(this.Names);
            case NativeProcedureCursorOpen open:this.Use(assigned,open.Rows);return assigned;
            // 行が無ければ、値は入らない。
            case NativeProcedureAssignment assignment:this.Use(assigned,assignment.Rows);return assigned;
            case NativeProcedureResult result:this.Use(assigned,result.Rows);return assigned;
            case NativeScalarIf branch:
                this.Use(assigned,branch.Condition);
                return this.Run(branch.WhenTrue,assigned)&this.Run(branch.WhenFalse,assigned);
            case NativeProcedureWhile loop:
                this.Use(assigned,loop.Condition);
                _=this.Run(loop.Body,assigned);
                return assigned;
            case NativeProcedureCatch guarded:{
                var completed=this.Run(guarded.Body,assigned);
                return this.Run(guarded.Handler,assigned)&completed;
            }
            case NativeScalarReturn exit:this.Use(assigned,exit.Value);return assigned;
            case NativeProcedureExit exit:this.Use(assigned,exit.Value);return assigned;
            case NativeProcedureThrow error:this.Use(assigned,error.Number,error.Message,error.State);return assigned;
            case NativeProcedureInsertRows insert:
                this.Use(assigned,insert.Values.SelectMany(static row=>row.Values));
                this.Use(assigned,insert.Rows);
                return assigned;
            case NativeProcedureUpdate{Reads.IsEmpty:true,Output:null} update:this.Use(assigned,update.Values.Append<NativeExpression?>(update.Predicate));return assigned;
            case NativeProcedurePrint print:this.Use(assigned,print.Value);return assigned;
            // 出力引数も、呼ぶ前の値を渡す。
            case NativeProcedureCall call:
                this.Use(assigned,call.Arguments.Select(static argument=>argument.Value));
                return assigned||call.Status is{} status&&this.Names(status)||call.Arguments.Any(argument=>argument is{IsOutput:true,Value:NativeParameterExpression variable}&&this.Names(variable.Name));
            case NativeProcedureDelete delete:this.Use(assigned,delete.Predicate);return assigned;
            case NativeProcedureMerge merge:
                this.Use(assigned,new NativeProcedureRows(merge.Source,[]));
                this.Use(assigned,merge.Rules.SelectMany(static rule=>rule.Values.Append(rule.Test)).Append(merge.On));
                return assigned;
            // 調べ方を決めていない文は、読むと見なす。
            default:
                this.read|=!assigned;
                return assigned;
        }
    }
}
