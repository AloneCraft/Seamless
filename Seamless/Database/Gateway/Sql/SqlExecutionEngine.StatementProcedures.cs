using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Http;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Seamless.Execution;

namespace Seamless.Database.Gateway.Sql;

// 文を1つずつ確定する手続き(IProcedureExecution を受け取るもの)の実行。決まりは本物の SQL Server を測って合わせている。
public sealed partial class SqlExecutionEngine{
    private const int MaximumProcedureDepth=32;
    private const int MaximumProcedureNotices=4096;

    private IReadOnlyList<QueryResult> ExecuteStatementProcedure(SqlObjectName name,AuthorProcedure author,DatabaseRoutineDefinition routine,SessionContext session,
        HttpAuthorizedSqlCatalog? catalog,Func<IReadOnlyList<SqlParameter>,IReadOnlySet<string>?,IReadOnlyDictionary<string,object?>> bindArguments,
        Action<IReadOnlyList<SqlParameter>,IReadOnlyDictionary<string,object?>>? publishOutputs,Action<int>? publishReturnStatus){
        var definition=routine.Catalog!;
        var manager=this.registry.GatewayTransactions??throw new SqlQueryException("A published Gateway database is required.",40515);
        using var entered=this.EnterProcedure(name,catalog,out var active);
        if(!ReferenceEquals(active,routine)){throw new SqlQueryException("Catalog generation changed while binding the procedure.",3961);}
        var registration=catalog is null?this.registry.Resolve(name.Database):this.Resolve(session);
        if(registration.Adapter is not InProcessDatabaseAdapter adapter){throw new SqlQueryException("The procedure database is unavailable.",208);}
        // エラーに載る名前は、呼び方の大文字・小文字に関係なく、定義した名前になる。
        name=new(name.Database,definition.SchemaName,definition.Name);
        var parameters=author.Parameters(definition);
        var output=definition.Parameters.Where(parameter=>parameter.IsOutput).Select(parameter=>parameter.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var input=ConvertArguments(author,parameters,bindArguments(parameters,output),name,session);
        var initialCount=session.TransactionCount;
        var stopOnError=session.XactAbort;
        var identityInsert=session.IdentityInsertTarget;
        using var identity=session.EnterIdentityScope(new());
        using var execution=new StatementProcedure(this,manager,registration,adapter,name,session,catalog);
        using var receiver=new RoutineReceiverLease(adapter,author.Receiver,()=>session.SnapshotTransaction?.Scope,execution.DemandTable);
        try{
            var values=new Dictionary<string,object?>(StringComparer.OrdinalIgnoreCase);
            int status;
            try{status=author.Invoke(receiver.Value,parameters,input,values,execution);}
            catch(Exception error) when(execution.Describe(error) is{} described){
                return Fail(described);
            }
            execution.ReleaseReads();
            session.CancellationToken.ThrowIfCancellationRequested();
            session.LastProcedureState=(execution.LastRowCount,execution.LastErrorNumber);
            // 呼んだ側の変数に入らない値は、手続きの後のエラーになる。続きの文は動かず、取引の中なら取り消す。
            try{publishOutputs?.Invoke(parameters,values);}
            catch(SqlQueryException error) when(execution.Describe(error) is{} described){return Fail(described);}
            publishReturnStatus?.Invoke(status);
            if(session.TransactionCount!=initialCount){
                var mismatch=new SqlQueryException($"Transaction count after EXECUTE indicates a mismatching number of BEGIN and COMMIT statements. Previous count = {initialCount}, current count = {session.TransactionCount}.",266){
                    ProcedureState=2,ProcedureName=execution.Name
                };
                // 呼び出し元が TRY の中なら、その CATCH が受ける。
                if(session.TryCatchDepth>0){throw mismatch.WithPrecedingResults(execution.Results.Count==0?null:execution.Results.Complete());}
                execution.Results.Add(QueryResult.Failed(mismatch));
            }
            return execution.Results.Complete();

            IReadOnlyList<QueryResult> Fail(SqlQueryException error){
                execution.ReleaseReads();
                error=execution.Stop(error);
                var completed=execution.Results.Complete();
                // 呼び出し元の TRY や手続きが無ければ、それまでの結果に続けてエラーを返す。
                if(session.ImportedProcedureDepth==0&&session.TryCatchDepth==0&&execution.Results.Count!=0){
                    return [..completed,..(error.TriggerInformation??[]).Select(QueryResult.Message),QueryResult.Failed(error)];
                }
                throw error.WithPrecedingResults(execution.Results.Count==0?null:completed);
            }
        }finally{
            execution.ReleaseReads();
            session.XactAbort=stopOnError;
            session.IdentityInsertTarget=identityInsert;
        }
    }

    private IDisposable? EnterProcedure(SqlObjectName target,HttpAuthorizedSqlCatalog? catalog,out DatabaseRoutineDefinition active){
        if(catalog is not null){return catalog.EnterProcedure(target,out active);}
        active=this.registry.Resolve(target.Database).Routines.SingleOrDefault(candidate=>candidate.Catalog?.Kind==RoutineKind.StoredProcedure
            &&candidate.Schema.Equals(target.Schema,StringComparison.OrdinalIgnoreCase)&&candidate.Name.Equals(target.Name,StringComparison.OrdinalIgnoreCase))
            ??throw new SqlQueryException($"Could not find stored procedure '{target.Schema}.{target.Name}'.",2812);
        return null;
    }

    // 引数は、宣言した型に合わせてから渡す。文字と2進は黙って切り詰め(列への代入と違い、エラーにならない)、
    // 型に入らない値は、手続きを始める前のエラーにする。
    private static Dictionary<string,object?> ConvertArguments(AuthorProcedure author,IReadOnlyList<SqlParameter> parameters,IReadOnlyDictionary<string,object?> bound,
        SqlObjectName name,SessionContext session){
        var input=bound.ToDictionary(static pair=>pair.Key,static pair=>pair.Value,StringComparer.OrdinalIgnoreCase);
        for(var index=0;index<parameters.Count;index++){
            var parameter=parameters[index];
            var value=input[parameter.Name];
            if(parameter.IsTable){
                // 接続から来た値には行の並びが無い。手続きどうしの呼び出しだけが渡せる。
                if(!author.AcceptsRows(index,value)){throw new SqlQueryException($"The table-valued parameter '{parameter.Name}' of procedure '{name.Schema}.{name.Name}' can only be passed from another procedure.",40515);}
                continue;
            }
            if(value is null||value.GetType()==parameter.Type.ClrType&&value is not(string or byte[] or decimal)){continue;}
            try{input[parameter.Name]=SqlValues.ConvertTo(value,parameter.Type,explicitConversion:true);}
            catch(Exception error) when(error is OverflowException or FormatException or InvalidCastException or SqlFunctionException or SqlQueryException){
                throw new SqlQueryException(SqlScalarConversion.ArgumentError(parameter.Type,parameter.Name).Message,8114,0){
                    ProcedureState=session.ImportedProcedureDepth>0?5:1,ProcedureSeverity=16,ProcedureName=name.Schema+"."+name.Name
                };
            }
        }
        return input;
    }

    /// <summary>CATCH で扱えるエラーを、番号・重さ・場所を持つ形にする。扱えないものは null。</summary>
    private static SqlQueryException? DescribeProcedureError(Exception error,string procedure,int line){
        switch(error){
            case SqlQueryException{Number:229 or 3609 or 3961 or 40515}:return null;
            case SqlQueryException{ProcedureName:not null} known:return known;
            case SqlQueryException query:
                var trigger=query.Data[SqlServer.SqlServerTriggerProgram.TriggerFailureName] as string;
                var triggerLine=query.Data[SqlServer.SqlServerTriggerProgram.TriggerFailureLine] as int?;
                return Create(query.Message,query.Number,query.ProcedureState,query.ProcedureSeverity,query.StopsBatch,query.TriggerInformation,trigger,triggerLine);
            case TableCheckException:return Create(error.Message,547);
            default:return SqlQueryException.FromCalculation(error) is{} failure?Create(failure.Message,failure.Number,failure.ProcedureState,failure.ProcedureSeverity):null;
        }

        SqlQueryException Create(string message,int number,int? state=null,int? severity=null,bool stops=false,IReadOnlyList<string>? notices=null,
            string? source=null,int? sourceLine=null)=>new(message,number,sourceLine??line){
                ProcedureState=state??StateOf(number),ProcedureSeverity=severity??SeverityOf(number),ProcedureName=source??procedure,
                StopsBatch=stops||IsRowLimit(number),TriggerInformation=notices
            };
    }
    private static int SeverityOf(int number)=>number switch{1205=>13,2601 or 2627=>14,_=>16};
    private static int StateOf(int number)=>number switch{235 or 547=>0,220 or 515 or 8169 or 8170=>2,242=>3,8114=>5,8152=>30,_=>1};
    // TOP の件数の誤り。TRY の外では続きを実行せず、取引は残る。TRY の中では、負の数(127)のほかは取引を確定できなくなる。
    private static bool IsRowLimit(int number)=>number is 127 or 1014 or 1031;
    private static bool BreaksInTry(int number)=>number is 1014 or 1031;
    // 文字から他の型への変換の失敗、uniqueidentifier が文字の長さに入らない失敗、SQRT(-1) のような求められない計算、再帰の回数切れ、TRUNCATE TABLE の失敗、
    // MERGE が同じ行を2回直す失敗は、XACT_ABORT が無くても取引を確定できなくする。
    private static bool BreaksTransaction(int number)=>number is 235 or 241 or 245 or 530 or 3623 or 4701 or 4712 or 8114 or 8169 or 8170 or 8672;

    /// <summary>この手続きの続きを実行しないと決まったときの、取引の始末。</summary>
    private static SqlQueryException StopProcedure(SqlQueryException error,SessionContext session,GatewayTransactionManager manager,InProcessDatabaseAdapter adapter){
        var breaks=session.TryCatchDepth>0?BreaksInTry(error.Number):error.AbortsTransaction;
        if(!session.XactAbort&&!BreaksTransaction(error.Number)&&!breaks){return error;}
        if(session.TryCatchDepth>0){
            if(session.TransactionState>0){adapter.MarkTransactionFailed(session);}
            return error;
        }
        if(session.IsInTransaction){RollBackAll(session,manager);}
        return error.WithBatchStopped();
    }

    private static void RollBackAll(SessionContext session,GatewayTransactionManager manager){
        manager.Rollback(session);
        session.LastTransactionOperation=10;
        session.DiscardForeignKeyChecks();
    }

    private sealed class StatementProcedure(SqlExecutionEngine engine,GatewayTransactionManager manager,DatabaseRegistration registration,InProcessDatabaseAdapter adapter,
        SqlObjectName name,SessionContext session,HttpAuthorizedSqlCatalog? catalog):IProcedureExecution,IMergeExecutor,IDisposable{
        private readonly Dictionary<int,(string Procedure,SqlType Type,object? Value)> outputs=[];
        private IDisposable? read;
        private bool suppressRowCountNotification;
        private int line;
        private int worstSeverity;
        private SqlSession? clock;
        private ExecutionScope? workScope;

        internal string Name=>name.Schema+"."+name.Name;
        internal AuthorProcedureOutput Results{get;}=new(session.RetainQueryResults(engine.QueryOptions(session)),session.CancellationToken,session,
            name.Schema+"."+name.Name,false,null,null,null,null,resultLimit:MaximumProcedureNotices);

        // ---- 表の読み取り。文が終わるまで開いておき、書き込みと取引の前に閉じる。 ----
        internal void DemandTable(string path,bool write){
            session.CancellationToken.ThrowIfCancellationRequested();
            if(write){throw new SqlQueryException("The procedure must write through its execution interface.",229);}
            catalog?.DemandProcedureTable(name.Database,adapter,path,false);
            this.read??=manager.AcquireRead(session,adapter);
        }
        internal void ReleaseReads(){
            var lease=this.read;
            this.read=null;
            lease?.Dispose();
        }

        // ---- エラー ----
        internal SqlQueryException? Describe(Exception error)=>DescribeProcedureError(error,this.Name,this.line);

        private void Record(SqlQueryException error){
            // 呼んだ手続きの中のエラーは、呼んだ側の戻り値を変えない。
            if(error.ProcedureName==this.Name){this.worstSeverity=Math.Max(this.worstSeverity,error.ProcedureSeverity??16);}
            this.LastErrorNumber=error.Number;
            this.LastRowCount=0;
            this.clock=null;
        }

        internal SqlQueryException Stop(SqlQueryException error)=>StopProcedure(error,session,manager,adapter);

        public void Complete(int rowCount){
            this.LastRowCount=rowCount;
            this.LastErrorNumber=0;
            this.clock=null;
        }
        // 結果をためる入れ物とは別にし、この手続きが終わるときに片付ける。
        public ExecutionScope WorkScope=>this.workScope??=new(engine.QueryOptions(session));
        public void CompleteWrite(int rowCount)=>this.Written(rowCount);
        public void RecordIdentity(decimal? value){
            session.LastIdentity=value;
            session.CurrentIdentityScope.Value=value;
        }
        public void RestoreOnRollback(object owner,Action restore){
            ArgumentNullException.ThrowIfNull(owner);
            ArgumentNullException.ThrowIfNull(restore);
            this.EnsureActive();
            session.Transaction?.RestoreOnRollback(owner,restore);
        }
        public IDisposable EnterTry(){
            this.EnsureActive();
            return session.EnterProcedureTry();
        }
        public bool CanCatch(Exception error)=>this.Describe(error) is not null;
        public IDisposable EnterCatch(Exception error){
            var described=this.Describe(error)??throw new ArgumentException("The error cannot be handled by a procedure.",nameof(error));
            this.ReleaseReads();
            this.Record(described);
            foreach(var notice in described.TriggerInformation??[]){this.Results.Print(notice);}
            if((session.XactAbort||BreaksTransaction(described.Number)||BreaksInTry(described.Number))&&session.TransactionState>0){adapter.MarkTransactionFailed(session);}
            return session.EnterProcedureCatch(described);
        }

        // ---- 状態 ----
        public SqlProcedureError? Error=>session.CaughtProcedureError;
        public int TransactionCount=>session.TransactionCount;
        public short TransactionState=>(short)session.TransactionState;
        // 手続きの中の時刻は、呼び出した文の時刻ではなく、手続きの文ごとに進む。
        public SqlSession Session=>this.clock??=SqlSession.ForTimestamp(DateTime.Now);
        public string CurrentUser=>catalog?.CurrentDatabaseUser(name.Database,adapter)??"dbo";
        public decimal? LastIdentity=>session.LastIdentity;
        public decimal? ScopeIdentity=>session.CurrentIdentityScope.Value;
        public int LastRowCount{get;private set;}
        public int LastErrorNumber{get;private set;}
        public int ReturnStatus=>this.worstSeverity<=10?0:10-this.worstSeverity;
        public int Line{set=>this.line=value;}
        public bool StopOnError{set=>session.XactAbort=value;}
        public void RunAsOwner()=>ProcedureOwnerRights.Enter(this.Name);
        public void SuppressRowCountNotification(){
            this.suppressRowCountNotification=true;
            this.Results.SuppressRowCountNotification();
        }

        // ---- 取引 ----
        public void BeginTransaction(){
            this.Prepare();
            manager.Begin(session);
            session.LastTransactionOperation=8;
            this.Complete(0);
        }
        public void CommitTransaction(){
            this.Prepare();
            if(!session.IsInTransaction){throw new SqlQueryException("The COMMIT TRANSACTION request has no corresponding BEGIN TRANSACTION.",3902);}
            try{manager.Commit(session);}
            catch(global::Seamless.Transactions.TransactionCommitException error)when(error.Outcome==global::Seamless.Transactions.TransactionOutcomeKind.Aborted&&!session.IsInTransaction){
                session.LastTransactionOperation=10;
                throw;
            }
            session.LastTransactionOperation=9;
            this.Complete(0);
        }
        public void RollbackTransaction(){
            this.Prepare();
            if(!session.IsInTransaction){throw new SqlQueryException("The ROLLBACK TRANSACTION request has no corresponding BEGIN TRANSACTION.",3903);}
            RollBackAll(session,manager);
            this.Complete(0);
        }
        public void SaveTransaction(string savepoint){
            this.Prepare();
            session.CreateSavepoint(SavepointName(savepoint));
            this.Complete(0);
        }
        public void RollbackTransaction(string savepoint){
            this.Prepare();
            if(!session.IsInTransaction){throw new SqlQueryException("The ROLLBACK TRANSACTION request has no corresponding BEGIN TRANSACTION.",3903);}
            session.RollbackToSavepoint(SavepointName(savepoint));
            this.Complete(0);
        }
        private static string SavepointName(string value){
            if(string.IsNullOrEmpty(value)){throw new SqlQueryException("A savepoint name is required.",102);}
            return value.Length>32?value[..32]:value;
        }

        // ---- 通知とエラーを起こす文 ----
        public void Print(string? text){
            this.EnsureActive();
            this.Results.Print(text);
            this.Complete(0);
        }
        public void Throw(int number,string message,int state){
            this.EnsureActive();
            throw new SqlQueryException(message,number,this.line){ProcedureState=state,ProcedureSeverity=16,ProcedureName=this.Name,StopsBatch=true};
        }
        public void Throw(){
            this.EnsureActive();
            var error=session.CaughtProcedureError??throw new SqlQueryException("THROW without parameters must be inside a CATCH block.",10704);
            throw new SqlQueryException(error.Message,error.Number,error.Line){
                ProcedureState=error.State,ProcedureSeverity=error.Severity,ProcedureName=error.Procedure??this.Name,StopsBatch=true
            };
        }
        public void RaiseError(string? message,int severity,int state){
            this.EnsureActive();
            if(severity<=10){
                this.Results.Print(message);
                this.Complete(0);
                return;
            }
            throw new SqlQueryException(message??"",50000,this.line){ProcedureState=state,ProcedureSeverity=severity,ProcedureName=this.Name};
        }

        // ---- 表の書き込み。制約・トリガー・権限の確認は、SQL の文と同じ道を通す。 ----
        public int Insert<TValues>(string schema,string table,string[] columns,[global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TValues> rows){
            this.EnsureActive();
            if(columns.Length!=RowValues<TValues>.Count){throw new ArgumentException("列と値の数が違います。",nameof(rows));}
            // 行を先に読み終えてから書く。挿入元と挿入先が同じ表でも、足した行を読まない。
            var values=rows.Select(RowValues<TValues>.Read).ToArray();
            this.Prepare();
            return this.Written(this.InsertRows(schema,table,columns,values));
        }
        private int InsertRows(string schema,string table,string[] columns,IReadOnlyList<object?[]> values){
            var key=new TableMetadata(schema,table,[]).IdentifierKey;
            return engine.ExecuteMutation(null,"",session,registration,null,null,demandMutation:catalog is null?null:catalog.DemandMutation,
                preparedMutation:(target,authorize,markExecuting)=>{
                    var metadata=target.FindTable(key)??throw new SqlQueryException($"Invalid object name '{key}'.",208);
                    authorize?.Invoke(metadata);
                    markExecuting();
                    var commands=values.Select(row=>ScriptDomParser.PreparedInsert(metadata,columns,Array.ConvertAll(row,SqlServerUdtBinary.Stored))).ToArray();
                    return new ParsedCommand(SqlCommandKind.Insert,metadata.IdentifierKey,null,commands.FirstOrDefault()?.InsertRows[0],null){
                        InsertRows=[..commands.SelectMany(static command=>command.InsertRows)]
                    };
                },triggerProcedureCatalog:catalog,preparedKind:SqlCommandKind.Insert).RowsAffected;
        }
        public int UpdateWhere<TRow>(string schema,string table,Func<TRow,bool> predicate,params (string Property,Func<TRow,object?> Value)[] values){
            return this.Update(schema,table,predicate,null,null,values);
        }
        public int UpdateWhere<TRow>(string schema,string table,Func<TRow,bool> predicate,Action<TRow> read,params (string Property,Func<TRow,object?> Value)[] values){
            ArgumentNullException.ThrowIfNull(read);
            return this.Update(schema,table,predicate,read,null,values);
        }
        public int UpdateWhere<TRow,TValues>(string schema,string table,Func<TRow,bool> predicate,Action<TRow>? read,
            (string Schema,string Table,string[] Columns,Func<TRow,TValues> Row) output,params (string Property,Func<TRow,object?> Value)[] values){
            var rows=new List<object?[]>();
            return this.Update(schema,table,predicate,row=>{
                read?.Invoke(row);
                rows.Add(RowValues<TValues>.Read(output.Row(row)));
            },()=>{
                // 更新した表のトリガーは、書き出した行も読める。
                if(rows.Count==0){return;}
                // 書き出した行に付く番号は、最後の番号として残らない。
                var (last,scope)=(session.LastIdentity,session.CurrentIdentityScope.Value);
                this.InsertRows(output.Schema,output.Table,output.Columns,rows);
                session.LastIdentity=last;
                session.CurrentIdentityScope.Value=scope;
            },values);
        }
        private int Update<TRow>(string schema,string table,Func<TRow,bool> predicate,Action<TRow>? read,Action? written,(string Property,Func<TRow,object?> Value)[] values){
            ArgumentNullException.ThrowIfNull(predicate);
            if(values.Length==0){throw new ArgumentException("At least one column is required.",nameof(values));}
            // 列の値は、1行につき1回だけ求める。行を渡すのは、最初の列の値を求める直前。
            return this.Mutate(new(schema,table,typeof(TRow),row=>predicate((TRow)row),
                [..values.Select((value,index)=>(value.Property,(Func<object,object?>)(row=>{
                    if(index==0){read?.Invoke((TRow)row);}
                    return value.Value((TRow)row);
                })))]),written);
        }
        public int DeleteWhere<TRow>(string schema,string table,Func<TRow,bool> predicate){
            ArgumentNullException.ThrowIfNull(predicate);
            return this.Mutate(new(schema,table,typeof(TRow),row=>predicate((TRow)row)));
        }
        public MergeTarget<TRow> Merge<TRow>(string schema,string table)=>new(this,schema,table);
        int IMergeExecutor.Execute(ProcedureMerge merge){
            this.Prepare();
            return this.Written(engine.ExecuteMutation(null,"",session,registration,null,null,demandMutation:catalog is null?null:catalog.DemandMutation,
                triggerProcedureCatalog:catalog,releaseReads:this.ReleaseReads,merge:merge).RowsAffected);
        }
        public void AllowExplicitIdentity(string schema,string table,bool allow){
            this.Prepare();
            using(manager.AcquireRead(session,adapter)){
                var key=new TableMetadata(schema,table,[]).IdentifierKey;
                var metadata=adapter.FindTable(key)??throw new SqlQueryException($"Invalid object name '{key}'.",208);
                catalog?.DemandAlterTable(name.Database,adapter,metadata);
                SetIdentityInsert(adapter,metadata,allow,session);
            }
            this.Complete(0);
        }
        public void Truncate(string schema,string table){
            this.Prepare();
            var target=new Microsoft.SqlServer.TransactSql.ScriptDom.SchemaObjectName();
            foreach(var part in new[]{name.Database,schema,table}){target.Identifiers.Add(new(){Value=part});}
            engine.ExecuteTruncate(new(){TableName=target},session,catalog is null?null:(owner,metadata)=>catalog.DemandAlterTable(owner.Name,owner.Adapter,metadata));
            this.Complete(0);
        }
        // 行を読む式の中からも呼ばれるので、開いている読み取りは閉じない。
        public T NextValue<T>(string schema,string sequence) where T:struct{
            this.EnsureActive();
            catalog?.DemandSequence(name.Database,adapter,schema,sequence);
            var value=manager.NextSequence(session,name.Database,schema,sequence);
            return value is T number?number:throw new InvalidOperationException($"順序 {schema}.{sequence} の番号の型は {value.GetType().Name} です。{typeof(T).Name} では受け取れません。");
        }
        private int Mutate(ProcedureMutation mutation,Action? written=null){
            this.Prepare();
            return this.Written(engine.ExecuteProcedureMutation(registration,session,mutation,catalog,()=>{
                this.ReleaseReads();
                written?.Invoke();
            },this.ReleaseReads));
        }
        private int Written(int count){
            this.Complete(count);
            if(!this.suppressRowCountNotification){this.Results.Add(QueryResult.NonQuery(count));}
            return count;
        }

        // ---- 結果と呼び出し ----
        public void Write<TRow>(ResultSet<TRow> result){
            this.EnsureActive();
            this.Results.Write(result);
            this.ReleaseReads();
            this.Complete(this.Results.RowsWritten);
        }
        public void Write(ResultSet result){
            this.EnsureActive();
            this.Results.Write(result);
            this.ReleaseReads();
            this.Complete(this.Results.RowsWritten);
        }
        public int Assign<TRow>([global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TRow> rows,Action<TRow> assign){
            ArgumentNullException.ThrowIfNull(rows);
            ArgumentNullException.ThrowIfNull(assign);
            this.EnsureActive();
            var count=0;
            foreach(var row in rows){
                session.CancellationToken.ThrowIfCancellationRequested();
                assign(row);
                count++;
            }
            this.ReleaseReads();
            this.Complete(count);
            return count;
        }
        public int Assign<TRow>(ResultSet<TRow> result,Action<TRow> assign){
            ArgumentNullException.ThrowIfNull(result);
            // 要求全体の結果をためる入れ物とは別にする。共有のものを閉じると、後の結果を返せなくなる。
            using var storage=new ExecutionScope(engine.QueryOptions(session));
            return this.Assign(result.ReadRows(storage),assign);
        }
        public int Execute(string schema,string procedure,params (string? Name,object? Value)[] arguments){
            this.Prepare();
            this.outputs.Clear();
            this.clock=null;
            if(session.ImportedProcedureDepth>=MaximumProcedureDepth){
                throw new SqlQueryException("Maximum stored procedure, function, trigger, or view nesting level exceeded (limit 32).",217);
            }
            var target=new SqlObjectName(name.Database,schema,procedure);
            DatabaseRoutineDefinition callee;
            using(engine.EnterProcedure(target,catalog,out callee)){}
            if(callee.Author is not{} implementation){
                throw new SqlQueryException($"The procedure '{schema}.{procedure}' has no executable C# body.",40515);
            }
            int? status=null;
            session.LastProcedureState=default;
            session.ImportedProcedureDepth++;
            try{
                foreach(var result in engine.ExecuteAuthorProcedure(target,implementation,callee,session,catalog,(parameters,_)=>BindArguments(parameters),Publish,value=>status=value)){
                    AddNested(result);
                }
            }catch(SqlQueryException error) when(error.PrecedingResults is not null||status is not null){
                foreach(var result in error.PrecedingResults?.Cast<QueryResult>()??[]){AddNested(result);}
                throw error.WithPrecedingResults(null);
            }finally{session.ImportedProcedureDepth--;}
            // 呼んだ手続きの最後の文の結果が、呼んだ側の行数とエラー番号になる。
            (this.LastRowCount,this.LastErrorNumber)=session.LastProcedureState;
            return status??0;

            // 行数の知らせを抑える指定は、呼んだ手続きの中にも効く。
            void AddNested(QueryResult result)=>this.Results.Add(this.suppressRowCountNotification?result.WithoutRowCount():result);
            IReadOnlyDictionary<string,object?> BindArguments(IReadOnlyList<SqlParameter> parameters){
                var bound=new Dictionary<string,object?>(StringComparer.OrdinalIgnoreCase);
                for(var index=0;index<arguments.Length;index++){
                    if(Formal(parameters,index) is not{} formal){throw new SqlQueryException($"Procedure or function {procedure} has too many arguments specified.",8144);}
                    if(!bound.TryAdd(formal.Name,SqlServerUdtBinary.Stored(arguments[index].Value))){throw new SqlQueryException($"Parameter '{formal.Name}' was supplied multiple times.",8143);}
                }
                foreach(var parameter in parameters){
                    if(bound.ContainsKey(parameter.Name)){continue;}
                    if(!parameter.HasDefault){
                        throw new SqlQueryException($"Procedure or function '{procedure}' expects parameter '{parameter.Name}', which was not supplied.",201);
                    }
                    bound.Add(parameter.Name,parameter.DefaultValue);
                }
                return bound;
            }
            void Publish(IReadOnlyList<SqlParameter> parameters,IReadOnlyDictionary<string,object?> values){
                for(var index=0;index<arguments.Length;index++){
                    if(Formal(parameters,index) is{} formal&&values.TryGetValue(formal.Name,out var value)){this.outputs[index]=(schema+"."+procedure,formal.Type,value);}
                }
            }
            SqlParameter? Formal(IReadOnlyList<SqlParameter> parameters,int index)=>arguments[index].Name is{} formal
                ?parameters.FirstOrDefault(parameter=>parameter.Name.TrimStart('@').Equals(formal.TrimStart('@'),StringComparison.OrdinalIgnoreCase))
                    ??throw new SqlQueryException($"@{formal.TrimStart('@')} is not a parameter for procedure {procedure}.",8145)
                :parameters.ElementAtOrDefault(index);
        }
        public T? Output<T>(int argument)=>this.Receive<T>(argument,null);
        public T? Output<T>(int argument,byte precision,byte scale)=>this.Receive<T>(argument,new("decimal",typeof(decimal),null,precision,scale));
        // 呼んだ手続きの引数と、受ける変数の型は違ってよい。変数へ入らない値は、呼んだ手続きのエラーになる。
        private T? Receive<T>(int argument,SqlType? target){
            if(!this.outputs.TryGetValue(argument,out var output)){throw new SqlQueryException("The procedure argument is not an output parameter.",8162);}
            var type=Nullable.GetUnderlyingType(typeof(T))??typeof(T);
            if(output.Value is null){return default;}
            if(SqlServerUdtBinary.IsUdt(type)){return (T)(output.Value is byte[] bytes?SqlServerUdtBinary.FromBinary(type,bytes):output.Value)!;}
            if(target is null&&output.Value.GetType()!=type&&Client.NativeColumnSqlTypes.Find(type) is{} sqlName){
                target=new(sqlName,type,type==typeof(string)||type==typeof(byte[])?-1:null,type==typeof(decimal)?(byte)38:null,type==typeof(decimal)?(byte)10:null);
            }
            if(target is null){return (T)output.Value;}
            return (T)SqlScalarConversion.AssignOutput(output.Value,output.Type,target,output.Procedure)!;
        }

        private void EnsureActive(){
            ObjectDisposedException.ThrowIf(this.disposed,this);
            session.CancellationToken.ThrowIfCancellationRequested();
        }
        private void Prepare(){
            this.EnsureActive();
            this.ReleaseReads();
        }
        private bool disposed;
        public void Dispose(){
            this.disposed=true;
            try{this.ReleaseReads();}
            finally{
                try{this.workScope?.Dispose();}
                finally{this.Results.Dispose();}
            }
        }
    }
}
