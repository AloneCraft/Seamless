using Seamless.Execution;
using Seamless.Management;
using Seamless.Security;

namespace Seamless.Database.Gateway.Hosting;

public sealed partial class GatewayTransactionManager{
    private readonly GatewayProcedureHistory procedureHistory=new();
    internal void RecordSqlProcedure(int databaseId,SecuritySubjectId subject,SqlProcedureExecution execution)
        =>this.procedureHistory.Record(databaseId,subject,execution,this.budget);
    internal SqlProcedureExecution[] ReadSqlProcedures(CatalogPublication database,SecuritySubjectId subject,Guid? executionId,CancellationToken cancellation){
        if(database.Adapter.Database.SqlHistoryReaders is not{} readers){return this.procedureHistory.Read(database.Id,subject,executionId);}
        using var session=new SessionContext(Interlocked.Decrement(ref this.nextNativeSessionId),database.Name){CancellationToken=cancellation};
        using var binding=DatabaseRegistry.EnterSqlSession(session);
        using var lease=this.AcquireRead(session,database.Adapter);
        var reader=new SqlHistoryReader(subject.AuthorityId,subject.Value);
        var readOthers=readers.TryGetValue(reader.Key(),out var stored)&&stored==reader;
        return this.procedureHistory.Read(database.Id,subject,executionId,readOthers);
    }
    internal bool SetSqlHistoryReader(CatalogPublication database,SecuritySubjectId subject,bool granted,CancellationToken cancellation){
        using var session=new SessionContext(Interlocked.Decrement(ref this.nextNativeSessionId),database.Name){CancellationToken=cancellation};
        this.Begin(session);
        try{
            using var binding=DatabaseRegistry.EnterSqlSession(session);
            var adapter=(InProcessDatabaseAdapter)this.generationRegistry!.Resolve(database.Name).Adapter;
            if(adapter.Database.Options.GatewayProfile!.DatabaseId!=database.Id){
                throw new ManagementException("Conflict","権限を変更する DB が公開版の確認後に置き換わりました。");
            }
            var readers=adapter.Database.SqlHistoryReaders
                ??throw new ManagementException("Unsupported","この保存世代には SQL 履歴閲覧者のシステムテーブルがありません。");
            this.EnsureWrite(session,adapter);
            var row=new SqlHistoryReader(subject.AuthorityId,subject.Value);
            var key=row.Key();
            var exists=readers.TryGetValue(key,out var current);
            if(exists&&current!=row){throw new ManagementException("Conflict","SQL 履歴の閲覧者を一意に識別できません。");}
            var changed=granted?!exists&&readers.Add(row):exists&&readers.Remove(key);
            cancellation.ThrowIfCancellationRequested();
            this.Commit(session);
            return changed;
        }catch{if(session.IsInTransaction){this.Rollback(session);}throw;}
    }
    internal ExecutionOptions QueryExecutionOptions(CancellationToken cancellationToken,DateTime? statementTimestamp=null)=>new(){ParentBudget=this.budget,TemporaryDirectory=Path.Combine(this.directory,"query-spool"),CancellationToken=cancellationToken,StatementTimestamp=statementTimestamp};
    internal ExecutionOptions LinkExecutionOptions(ExecutionOptions options){
        if(options.ParentBudget is null){return options with{ParentBudget=this.budget,TemporaryDirectory=Path.Combine(this.directory,"http-spool")};}
        for(var parent=options.ParentBudget;parent is not null;parent=parent.Parent){if(ReferenceEquals(parent,this.budget)){return options;}}
        throw new ArgumentException("The HTTP execution budget must descend from the owning Gateway budget.",nameof(options));
    }
}

internal sealed class GatewayProcedureHistory:IDisposable{
    private readonly object gate=new();
    private readonly Queue<Entry> entries=new();
    private readonly Queue<Entry> metadataEntries=new();
    private sealed record Entry(int DatabaseId,SecuritySubjectId Subject,SqlProcedureExecution Execution,ResourceReservation Memory);

    internal void Record(int databaseId,SecuritySubjectId subject,SqlProcedureExecution execution,ResourceBudget budget){
        var bytes=512L+execution.Procedure.Length*2L+(execution.RequestSql?.Length??0)*2L
            +execution.Children.Sum(static child=>256L+(child.Sql?.Length??0)*2L
                +child.GeneratedStatements.Sum(static statement=>96L+statement.CSharp.Length*2L));
        if(execution.Select is{} select){
            bytes+=256L+2L*((select.CSharp?.Length??0)+(select.ErrorMessage?.Length??0))
                +select.Arguments.Sum(static argument=>128L+2L*(argument.Name.Length+argument.SqlType.Length+(argument.Value?.Length??0)));
        }
        lock(this.gate){
            var history=execution.Select?.IsMetadata==true?this.metadataEntries:this.entries;
            if(history.Count==32){history.Dequeue().Memory.Dispose();}
            try{history.Enqueue(new(databaseId,subject,execution,budget.ReserveMemory(bytes)));}
            catch(ResourceLimitException){/* クエリの成否は任意の実行記録に依存させない。 */}
        }
    }

    internal SqlProcedureExecution[] Read(int databaseId,SecuritySubjectId subject,Guid? executionId,bool readOthers=false){
        lock(this.gate){
            return this.entries.Reverse().Concat(this.metadataEntries.Reverse()).Where(entry=>entry.DatabaseId==databaseId&&(readOthers||entry.Subject==subject)
                &&(executionId is null||entry.Execution.ExecutionId==executionId)).Select(entry=>entry.Execution)
                .OrderByDescending(static execution=>execution.StartedAtUtc).ToArray();
        }
    }

    public void Dispose(){
        lock(this.gate){
            while(this.entries.TryDequeue(out var entry)){entry.Memory.Dispose();}
            while(this.metadataEntries.TryDequeue(out var metadata)){metadata.Memory.Dispose();}
        }
    }
}
