using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Query;
using Seamless.Database.SqlServer;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Seamless.Database.Gateway.Sql;

// 1つの文で追加・更新・削除を行う書き込み。どの決まりも、SQL Server の MERGE を測って合わせている。
public sealed partial class SqlExecutionEngine{
    private int ApplyMerge(ProcedureMerge merge,InProcessDatabaseAdapter adapter,string database,SessionContext session,
        Action<string,IDatabaseAdapter,TableMetadata,SqlCommandKind>? demand,Action markExecuting,Action? releaseReads,Action validateWritten,
        Action<SqlServerImportedAfterTriggers.Statement> running){
        // 権限は、行の有無に関係なく、決まりに書いた操作ごとに調べる。
        var table=adapter.BindProcedureMerge(merge);
        if(merge.Inserts){demand?.Invoke(database,adapter,table,SqlCommandKind.Insert);}
        if(merge.Updates){demand?.Invoke(database,adapter,table,SqlCommandKind.Update);}
        if(merge.Deletes){demand?.Invoke(database,adapter,table,SqlCommandKind.Delete);}
        markExecuting();
        var prepared=adapter.PrepareMerge(merge,session);
        releaseReads?.Invoke();
        var name=table.IdentifierKey;
        var count=0;
        // 消す、変える、足すの順に書くと、最後の形で重ならない行は、途中でもぶつからない。
        // トリガーは全部の行を書いた後に、追加・更新・削除の順に動く。行が無くても、決まりに書いた操作の分は動く。
        var triggers=new Stack<SqlServerImportedAfterTriggers.Statement>();
        try{
            if(merge.Deletes){
                Collect(TriggerActionType.Delete,null);
                if(prepared.HasDeletes){count+=adapter.ExecuteDelete(name,prepared.Deletes,session);}
            }
            if(merge.Updates){
                Collect(TriggerActionType.Update,prepared.Values.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase));
                if(prepared.HasUpdates){
                    session.ConstraintUpdate=(adapter,name,prepared.Values);
                    count+=adapter.ExecuteUpdateExpressions(name,prepared.Values,prepared.Updates,session);
                    session.ConstraintUpdate=null;
                }
            }
            if(merge.Inserts){
                Collect(TriggerActionType.Insert,null);
                foreach(var row in prepared.Inserts){count=checked(count+adapter.ExecuteInsert(name,row,session));}
                ForgetNumbersWithoutIdentity(table,session);
            }
            if(triggers.Count!=0){validateWritten();}
            while(triggers.TryPeek(out var trigger)){
                running(trigger);
                using(session.EnterIdentityScope(new SessionContext.IdentityScope())){trigger.Complete();}
                triggers.Pop().Dispose();
            }
        }finally{
            while(triggers.TryPop(out var trigger)){trigger.Dispose();}
        }
        return count;

        void Collect(TriggerActionType action,IReadOnlySet<string>? columns){
            if(adapter.BeginTriggerStatement(name,session,action,columns,routine=>this.registry.FindRoutine(routine with{Database=database}),
                demand is null?null:(target,insert)=>demand(database,adapter,target,insert?SqlCommandKind.Insert:SqlCommandKind.Update)) is{} trigger){triggers.Push(trigger);}
        }
    }
}
