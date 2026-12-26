using Seamless.Database.Query;
using Seamless.Execution;

namespace Seamless.Database.Gateway.Hosting;

public sealed class SessionContext:IDisposable{
    private readonly Dictionary<string,(object? Value,bool IsReadOnly,int Bytes)> sqlSessionValues=new(StringComparer.Ordinal);
    private int sqlSessionValueBytes;

    internal object? ReadSqlSessionValue(string? key){
        if(key is null||!this.sqlSessionValues.TryGetValue(key,out var stored)){return null;}
        return stored.Value is byte[] binary?binary.ToArray():stored.Value;
    }

    internal void SetSqlSessionValue(string key,object? value,bool readOnly){
        if(key.Length is 0 or >128){throw new SqlQueryException("The session context key length is invalid.",15666);}
        var exists=this.sqlSessionValues.TryGetValue(key,out var previous);
        if(exists&&previous.IsReadOnly){throw new SqlQueryException("The session context key is read only.",15664);}
        if(value is null&&!readOnly){
            if(exists){this.sqlSessionValues.Remove(key);this.sqlSessionValueBytes-=previous.Bytes;}
            return;
        }
        var bytes=value switch{
            null=>0,
            string text=>checked(text.Length*2),
            SqlVariantText text=>Tds.TdsPacketWriter.VariantTextLength(text.Value,text.BaseType,text.Collation)*(text.BaseType is "nvarchar" or "nchar"?2:1),
            byte[] binary=>binary.Length,
            bool or byte=>1,
            short=>2,
            int or float or DateOnly=>4,
            long or double or DateTime or TimeOnly or TimeSpan=>8,
            Guid or decimal or DateTimeOffset or global::System.Data.SqlTypes.SqlDecimal=>16,
            _=>throw new SqlQueryException("This session context value type is unavailable.",40515)
        };
        if(bytes>8000||value is SqlVariantText textValue&&(textValue.Length<=0||textValue.Length>(textValue.BaseType is "nvarchar" or "nchar"?4000:8000))){
            throw new SqlQueryException("The session context value exceeds the supported sql_variant length.",15666);
        }
        var entryBytes=checked(bytes+key.Length*2+64);
        var totalBytes=checked(this.sqlSessionValueBytes-previous.Bytes+entryBytes);
        if(totalBytes>1024*1024){throw new SqlQueryException("The session context exceeds 1 MiB.",15665);}
        this.sqlSessionValues[key]=(value is byte[] copy?copy.ToArray():value,readOnly,entryBytes);
        this.sqlSessionValueBytes=totalBytes;
    }
    internal (int DatabaseId,int TableId)? IdentityInsertTarget{get;set;}
    internal decimal? LastIdentity{get;set;}
    internal sealed class IdentityScope{internal decimal? Value{get;set;}}
    internal IdentityScope CurrentIdentityScope{get;private set;}=new();
    internal IDisposable EnterIdentityScope(IdentityScope scope){var previous=this.CurrentIdentityScope;this.CurrentIdentityScope=scope;return new IdentityScopeLease(this,previous);}
    private sealed class IdentityScopeLease(SessionContext session,IdentityScope previous):IDisposable{
        private bool disposed;
        public void Dispose(){if(!this.disposed){session.CurrentIdentityScope=previous;this.disposed=true;}}
    }
    internal int ConstraintStatementDepth{get;set;}
    internal int RelationAssignmentDepth{get;set;}
    internal (IDatabaseAdapter Adapter,string Table,IReadOnlyDictionary<string,Func<object,object?>> Columns)? ConstraintUpdate{get;set;}
    private ForeignKeyChecks? foreignKeyChecks;
    internal bool HasDeferredForeignKeyChecks=>this.foreignKeyChecks is not null;
    internal bool HasPendingForeignKeyRow(object constraint,string key)=>
        this.foreignKeyChecks?.ContainsRow(constraint,key)==true;
    internal ForeignKeyChecks? BeginForeignKeyChecks(ResourceBudget? budget,bool nested=false){
        if(budget is null||!nested&&this.foreignKeyChecks is not null){return null;}
        return this.foreignKeyChecks=new(this,budget,this.foreignKeyChecks);
    }
    internal void CheckForeignKey(Action check,long bytes,(object Constraint,string Key)? row=null){
        if(this.foreignKeyChecks is{} pending){pending.Add(check,bytes,row);}
        else{check();}
    }
    internal void DiscardForeignKeyChecks()=>this.foreignKeyChecks?.Dispose();
    internal sealed class ForeignKeyChecks(SessionContext session,ResourceBudget budget,ForeignKeyChecks? previous):IDisposable{
        private readonly List<Action> checks=[];
        private HashSet<(object Constraint,string Key)>? rows;
        private ResourceReservation? memory;
        internal bool ContainsRow(object constraint,string key)=>this.rows?.Contains((constraint,key))==true||previous?.ContainsRow(constraint,key)==true;
        internal void Add(Action check,long bytes,(object Constraint,string Key)? row){
            this.memory??=budget.ReserveMemory(0);
            var rowBytes=row is{} identity?128+2L*identity.Key.Length:0L;
            this.memory.Resize(checked(this.memory.Bytes+bytes+rowBytes));
            this.checks.Add(check);
            if(row is{} pending){(this.rows??=[]).Add(pending);}
        }
        /// <summary>ここまでに書いた行だけを確かめる。後から書く行は、続けてためる。</summary>
        internal void ValidateWritten(){
            var active=session.foreignKeyChecks;
            this.Validate();
            this.checks.Clear();
            this.rows?.Clear();
            this.memory?.Resize(0);
            session.foreignKeyChecks=active;
        }
        internal void Validate(){
            if(ReferenceEquals(session.foreignKeyChecks,this)){session.foreignKeyChecks=previous;}
            using var binding=DatabaseRegistry.EnterSqlSession(session);
            foreach(var check in this.checks){session.CancellationToken.ThrowIfCancellationRequested();check();}
        }
        public void Dispose(){
            if(ReferenceEquals(session.foreignKeyChecks,this)){session.foreignKeyChecks=previous;}
            this.checks.Clear();
            this.rows?.Clear();
            this.memory?.Dispose();
            this.memory=null;
        }
    }
    internal int DynamicSqlDepth{get;set;}
    internal int ImportedProcedureDepth{get;set;}
    // 文ごとに実行する手続きが終わったときの、@@ROWCOUNT と @@ERROR。
    internal (int RowCount,int ErrorNumber) LastProcedureState{get;set;}
    private IDisposable? retainedResults;
    private IDisposable? currentTransaction;
    private ExecutionContext? transactionContext;
    private readonly object executionGate=new();
    public T Run<T>(Func<T> action){
        lock(this.executionGate){
            T result=default!;var context=this.transactionContext?.CreateCopy()??ExecutionContext.Capture()??throw new InvalidOperationException("Execution context flow is suppressed.");
            ExecutionContext.Run(context,_=>{try{result=action();}finally{if(this.Transaction?.Manager is not null){this.RefreshTransactionContext();}}},null);return result;
        }
    }
    public IEnumerable<object?[]> Enumerate(IEnumerable<object?[]> rows)=>this.Enumerate<object?[]>(rows);
    public IEnumerable<T> Enumerate<T>(IEnumerable<T> rows){
        var context=this.transactionContext?.CreateCopy()??ExecutionContext.Capture()??throw new InvalidOperationException("Execution context flow is suppressed.");IEnumerator<T>? iterator=null;
        TResult Invoke<TResult>(Func<TResult> action){
            lock(this.executionGate){
                TResult result=default!;ExecutionContext? next=null;
                try{ExecutionContext.Run(context.CreateCopy(),_=>{try{result=action();}finally{next=ExecutionContext.Capture();}},null);}
                finally{context=next??throw new InvalidOperationException("Execution context was lost.");if(this.Transaction?.Manager is not null){this.transactionContext=context.CreateCopy();}}
                return result;
            }
        }
        try{
            iterator=Invoke(rows.GetEnumerator);
            while(true){var step=Invoke(()=>{if(iterator.MoveNext()){return(HasValue:true,Value:iterator.Current);}return(HasValue:false,Value:default(T)!);});if(!step.HasValue){break;}yield return step.Value;}
        }
        finally{if(iterator is not null){Invoke(()=>{iterator.Dispose();return 0;});}}
    }

    public SessionContext(long sessionId,string databaseName){
        this.SessionId=sessionId;
        this.DatabaseName=databaseName;
    }

    public long SessionId{get;}
    internal Guid ReadLockOwner{get;}=Guid.NewGuid();
    public string DatabaseName{get;set;}
    public CancellationToken CancellationToken{get;set;}
    internal string? SqlRequestText{get;set;}
    internal DateTime? StatementTimestamp{get;private set;}
    internal IDisposable BeginStatement(){
        var previous=this.StatementTimestamp;
        this.StatementTimestamp??=DateTime.Now;
        var clock=global::Seamless.Database.SqlServer.Functions.SqlSession.EnterStatement(this.StatementTimestamp.Value);
        return new StatementClock(this,previous,clock);
    }
    private sealed class StatementClock(SessionContext session,DateTime? previous,IDisposable clock):IDisposable{
        public void Dispose(){clock.Dispose();session.StatementTimestamp=previous;}
    }
    public int LockTimeoutMilliseconds{get;internal set;}=-1;
    public bool XactAbort{get;internal set;}
    internal bool ArithAbort{get;set;}
    internal int TryCatchDepth{get;set;}
    internal SqlProcedureError? CaughtProcedureError{get;private set;}
    internal IDisposable EnterProcedureTry(){
        this.TryCatchDepth++;
        return new ProcedureTryLease(this);
    }
    internal IDisposable EnterProcedureCatch(SqlQueryException error,string? procedure,int statementLine,int state=1){
        var previous=this.CaughtProcedureError;
        this.CaughtProcedureError=new(error.Number,16,state,procedure,Math.Max(error.Line,statementLine),error.Message);
        return new ProcedureCatchLease(this,previous);
    }
    internal IDisposable EnterProcedureCatch(SqlQueryException error){
        var previous=this.CaughtProcedureError;
        this.CaughtProcedureError=new(error.Number,error.ProcedureSeverity??16,error.ProcedureState??1,error.ProcedureName,error.Line,error.Message);
        return new ProcedureCatchLease(this,previous);
    }
    private sealed class ProcedureTryLease(SessionContext session):IDisposable{
        public void Dispose()=>session.TryCatchDepth--;
    }
    private sealed class ProcedureCatchLease(SessionContext session,SqlProcedureError? previous):IDisposable{
        public void Dispose()=>session.CaughtProcedureError=previous;
    }
    internal bool ServerInformationCleanupAvailable{get;set;}
    internal bool DatabaseOptionRetentionAvailable{get;set;}
    internal bool DatabaseAvailabilityAvailable{get;set;}
    internal int DatabaseAvailabilityCleanupOrdinal{get;set;}
    internal T AcquireLock<T>(Func<CancellationToken,T> acquire){
        if(this.LockTimeoutMilliseconds<0){return acquire(this.CancellationToken);}
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(this.CancellationToken);
        timeout.CancelAfter(this.LockTimeoutMilliseconds);
        try{return acquire(timeout.Token);}
        catch(OperationCanceledException)when(timeout.IsCancellationRequested&&!this.CancellationToken.IsCancellationRequested){throw new SqlQueryException("Lock request time out period exceeded.",1222);}
    }
    public byte LastTransactionOperation{get;set;}=9;
    // 一時表(#名前)。接続ごとに持ち、接続の再利用(sp_reset_connection)で消える。
    internal Dictionary<string,TemporaryTable> TemporaryTables{get;}=new(StringComparer.OrdinalIgnoreCase);
    internal void ClearTemporaryTables(){
        foreach(var table in this.TemporaryTables.Values){table.Dispose();}
        this.TemporaryTables.Clear();
    }
    // 文ごとに実行するバッチの中では、旧来の文字列一致の模擬より共通エンジンを先に使う。
    internal bool PreferQueryEngine{get;set;}
    public void Reset(){this.ClearTemporaryTables();this.Dispose();this.sqlSessionValues.Clear();this.sqlSessionValueBytes=0;this.LastIdentity=null;this.CurrentIdentityScope=new();this.IdentityInsertTarget=null;this.LastTransactionOperation=10;this.LockTimeoutMilliseconds=-1;this.XactAbort=false;this.ArithAbort=false;this.TryCatchDepth=0;this.CaughtProcedureError=null;this.ServerInformationCleanupAvailable=false;this.DatabaseOptionRetentionAvailable=false;this.DatabaseAvailabilityAvailable=false;this.DatabaseAvailabilityCleanupOrdinal=0;}
    public bool IsInTransaction=>this.currentTransaction is not null;
    public LogicalTransaction? Transaction{get;private set;}
    internal LogicalTransaction? StatementTransaction;
    internal LogicalTransaction? SnapshotTransaction=>this.Transaction??this.StatementTransaction;
    internal void EndStatementTransaction(LogicalTransaction transaction){if(ReferenceEquals(Interlocked.CompareExchange(ref this.StatementTransaction,null,transaction),transaction)&&this.currentTransaction is null){this.transactionContext=null;}}
    public int TransactionCount=>this.Transaction?.Depth??0;
    public int TransactionState{
        get{
            if(this.currentTransaction is null){return 0;}
            if(this.currentTransaction is LogicalTransaction managed&&managed.IsRollbackOnly){return -1;}
            if(this.currentTransaction is RuntimeSqlCatalog.RuntimeSqlTransaction runtime&&runtime.IsRollbackOnly||this.currentTransaction is DatabaseTransaction typed&&typed.IsRollbackOnly){return -1;}
            return 1;
        }
    }
    internal void BeginNestedTransaction(){
        var transaction=this.Transaction??throw new InvalidOperationException("There is no active transaction.");
        transaction.Depth=checked(transaction.Depth+1);
    }
    internal bool CommitNestedTransaction(){
        if(this.Transaction is not{Depth:>1} transaction){return false;}
        transaction.Depth--;return true;
    }
    internal void CreateSavepoint(string name){
        if(this.TransactionState<0){throw new SqlQueryException("The transaction is rollback-only.",3930);}
        if(this.Transaction?.Manager is{} manager){manager.CreateSavepoint(this,name);}
        else if(this.currentTransaction is RuntimeSqlCatalog.RuntimeSqlTransaction runtime){runtime.CreateSavepoint(name);}
        else if(this.currentTransaction is DatabaseTransaction typed){typed.CreateSavepoint(name);}
        else{throw new SqlQueryException("SAVE TRANSACTION requires an active transaction.",628);}
    }
    internal void ReleaseSavepoint(string name){
        if(this.Transaction?.Manager is{} manager){manager.ReleaseSavepoint(this,name);}
        else if(this.currentTransaction is RuntimeSqlCatalog.RuntimeSqlTransaction runtime){runtime.ReleaseSavepoint(name);}
        else if(this.currentTransaction is DatabaseTransaction typed){typed.ReleaseSavepoint(name);}
    }
    internal void MarkRollbackOnly(){
        if(this.currentTransaction is LogicalTransaction managed){managed.Doomed=true;}
        if(this.currentTransaction is DatabaseTransaction typed){typed.Rollback();}
    }
    internal void RollbackToSavepoint(string name){
        if(this.TransactionState<0){throw new SqlQueryException("The transaction cannot be rolled back to a savepoint; roll back the entire transaction.",3931);}
        try{
            if(this.Transaction?.Manager is{} manager){manager.RollbackToSavepoint(this,name);}
            else if(this.currentTransaction is RuntimeSqlCatalog.RuntimeSqlTransaction runtime){runtime.RollbackToSavepoint(name);}
            else if(this.currentTransaction is DatabaseTransaction typed){typed.RollbackToSavepoint(name);}
            else{throw new SqlQueryException("There is no active transaction.",3903);}
        }catch(KeyNotFoundException){throw new SqlQueryException("Cannot roll back to '"+name+"'. No transaction or savepoint of that name was found.",6401);}
    }

    public void AttachTransaction(IDisposable transaction){
        if(this.currentTransaction is not null){
            throw new InvalidOperationException("Transaction is already active in this session.");
        }else{
        }
        this.currentTransaction=transaction;this.Transaction=new(this.SessionId);this.transactionContext=ExecutionContext.Capture();
    }
    internal void AttachGatewayTransaction(LogicalTransaction transaction){
        if(this.currentTransaction is not null){throw new InvalidOperationException("A transaction is already attached.");}
        this.currentTransaction=transaction;this.Transaction=transaction;this.RefreshTransactionContext();
    }
    internal void RefreshTransactionContext()=>this.transactionContext=ExecutionContext.Capture()??throw new InvalidOperationException("Execution context flow is suppressed.");

    public IDisposable? DetachTransaction(){
        var tx=this.currentTransaction;
        this.currentTransaction=null;this.Transaction=null;this.transactionContext=null;
        return tx;
    }

    internal void RetainResults(IDisposable results){
        if(this.retainedResults is not null){throw new InvalidOperationException("The current request already retains results.");}
        this.retainedResults=results;
    }
    internal ExecutionScope RetainQueryResults(ExecutionOptions options){
        if(this.retainedResults is ExecutionScope existing){return existing;}
        var scope=new ExecutionScope(options);
        try{this.RetainResults(scope);return scope;}
        catch{scope.Dispose();throw;}
    }
    internal void FinishRequest(){
        try{Interlocked.Exchange(ref this.retainedResults,null)?.Dispose();}
        finally{this.FinishReadStatement();}
    }
    private void FinishReadStatement(){
        if(this.StatementTransaction is{} statement){this.Run(()=>{statement.Manager!.EndReadStatement(this,statement);return 0;});}
    }
    public void Dispose(){
        try{this.FinishRequest();}
        finally{if(this.currentTransaction is not null){
            this.Run(()=>{this.currentTransaction.Dispose();return 0;});
            this.currentTransaction=null;this.Transaction=null;this.transactionContext=null;
        }}
    }
}
