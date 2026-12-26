using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Http;
using Seamless.Database.Gateway.Tds;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Execution;
using Seamless.Management;

namespace Seamless.Database.Gateway.Sql;

public sealed partial class SqlExecutionEngine{
    private const int MaximumProcedureStatements=64;
    private static readonly IReadOnlyDictionary<string,object?> NoProcedureArguments=new Dictionary<string,object?>();
    private readonly DatabaseRegistry registry;
    private readonly SqlQueryEngine queries;
    private readonly CompiledSqlProjection.CodeCache authorizedExecCode=new();
    internal int AuthorizedExecCompilations=>this.authorizedExecCode.Compilations;
    public SqlExecutionEngine(IDatabaseAdapter adapter,SqlSchemaResolution resolution=SqlSchemaResolution.SqlServer):this(CreateRegistry(adapter,resolution)){}
    public SqlExecutionEngine(DatabaseRegistry registry){this.registry=registry;this.queries=new(registry);}
    internal Seamless.Execution.ExecutionOptions? LocalQueryOptions{get;init;}
    public DatabaseRegistry Databases=>this.registry;
    private Seamless.Execution.ExecutionOptions QueryOptions(SessionContext session)=>this.registry.GatewayTransactions?.QueryExecutionOptions(session.CancellationToken,session.StatementTimestamp)??(this.LocalQueryOptions??new()) with{CancellationToken=session.CancellationToken,StatementTimestamp=session.StatementTimestamp};
    public IReadOnlyList<QueryResult> ExecuteBatch(string sql,SessionContext session,IReadOnlyList<SqlParameter>? parameters=null,IReadOnlyDictionary<string,object?>? values=null){
        if(string.IsNullOrWhiteSpace(sql)){return [QueryResult.Empty];}
        if(TryReadExecuteLiteral(sql,out var innerSql)){return this.ExecuteModuleBatch(innerSql,session);}
        // 既知のSSMSバッチを全トークンで照合し、利用者の複文はAST境界で分割する。
        var parser=new TSql160Parser(true);
        var script=ScriptDomQuerySyntax.Parse(parser,sql,out var errors) as TSqlScript;
        if(errors.Count>0){throw new SqlQueryException(errors[0].Message,102,errors[0].Line);}
        if(script is null){throw new SqlQueryException("SQL script was not parsed.",102);}
        if(SqlServerFileTableProfile.TryBatch(script,sql,out var databaseUse,out var fileTableSelect)){
            return [QueryResult.Defer(()=>{if(databaseUse is not null){_=this.Execute(databaseUse,session,parameters,values);}return this.Execute(fileTableSelect,session,parameters,values);})];
        }
        if(SqlServerDatabaseAvailabilityProfile.IsPrefix(script)){
            return [QueryResult.Defer(()=>{session.DatabaseAvailabilityAvailable=true;session.DatabaseAvailabilityCleanupOrdinal=0;return QueryResult.Empty;})];
        }
        if(SqlServerDatabaseAvailabilityProfile.TryBatch(script,sql,out var availabilitySelect)){
            return [QueryResult.Defer(()=>this.Execute(availabilitySelect,session,parameters,values))];
        }
        if(SqlServerDatabaseQueryProfile.IsPrefix(script)){
            return [QueryResult.Defer(()=>{session.DatabaseOptionRetentionAvailable=true;return QueryResult.Empty;})];
        }
        if(SqlServerDatabaseQueryProfile.TryBatch(script,sql,out var optionSelect)){
            return [QueryResult.Defer(()=>this.Execute(optionSelect,session,parameters,values))];
        }
        if(SqlServerConnectionProbes.IsConnectionInitialization(script)&&SystemCatalogEmulator.TryEmulateBatch(sql,this.Resolve(session).Adapter,out var initialization)){return initialization;}
        if(SqlServerConnectionProbes.IsServerInformation(script)){
            return [QueryResult.Defer(()=>{
                if(!SystemCatalogEmulator.TryEmulate(sql,this.Resolve(session).Adapter,out var information)){throw new InvalidOperationException("Known server-information profile was not evaluated.");}
                session.ServerInformationCleanupAvailable=true;return information;
            })];
        }
        if(SqlServerConnectionProbes.TryContainedAuthentication(script,out var authenticationDatabase)){
            return [QueryResult.Defer(()=>{
                _=this.Execute("USE ["+authenticationDatabase.Replace("]","]]")+"]",session,parameters,values);
                // 現行ゲートウェイはサーバーログインのみを扱い、包含DB認証は提供しない。
                return new QueryResult([new ColumnMetadata("",typeof(int),"int",false,false,0)],[new object?[]{0}],1);
            })];
        }
        // 変数・制御文・一時表を含むバッチは、文ごとに順に実行する。
        if(SqlBatchInterpreter.Needs(script)){return new SqlBatchInterpreter(this,sql,session,parameters,values).Run(script);}
        var results=new List<QueryResult>();
        foreach(var batch in script.Batches){
            foreach(var statement in batch.Statements){var text=sql.Substring(statement.StartOffset,statement.FragmentLength);results.Add(QueryResult.Defer(()=>this.Execute(text,session,parameters,values)));}
        }
        if(results.Count==0){results.Add(QueryResult.Empty);}
        return results;
    }
    internal static bool TryReadExecuteLiteral(string sql,out string innerSql){
        innerSql=string.Empty;
        if(!sql.Contains("exec",StringComparison.OrdinalIgnoreCase)){return false;}
        var parser=new TSql160Parser(true);
        var tokens=parser.GetTokenStream(new StringReader(sql),out var errors);
        if(errors.Count!=0){return false;}
        var significant=tokens.Where(token=>token.TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment or TSqlTokenType.EndOfFile)).ToList();
        if(significant.Count>0&&significant[^1].TokenType==TSqlTokenType.Semicolon){significant.RemoveAt(significant.Count-1);}
        if(significant.Count is not (2 or 4)||!(significant[0].Text.Equals("EXEC",StringComparison.OrdinalIgnoreCase)||significant[0].Text.Equals("EXECUTE",StringComparison.OrdinalIgnoreCase))){return false;}
        if(significant.Count==4&&(significant[1].Text!="("||significant[3].Text!=")")){return false;}
        var literal=significant[significant.Count==4?2:1];
        if(literal.TokenType is not (TSqlTokenType.AsciiStringLiteral or TSqlTokenType.UnicodeStringLiteral)){return false;}
        var start=literal.TokenType==TSqlTokenType.UnicodeStringLiteral?2:1;
        innerSql=literal.Text[start..^1].Replace("''","'",StringComparison.Ordinal);
        return true;
    }
    internal static string? ReadDynamicSql(ExecuteStatement execute,Func<VariableReference,object?> readVariable){
        var strings=DynamicSqlParts(execute);
        var parts=new List<string>(strings.Count);
        foreach(var expression in strings){
            object? value=expression switch{
                StringLiteral literal=>literal.Value,
                VariableReference variable=>readVariable(variable),
                _=>throw new SqlQueryException("Dynamic EXEC requires a character string.",214),
            };
            if(value is null or DBNull){return null;}
            if(value is not string part){throw new SqlQueryException("Dynamic EXEC requires a character string.",214);}
            parts.Add(part);
        }
        return string.Concat(parts);
    }
    internal static IList<ValueExpression> DynamicSqlParts(ExecuteStatement execute){
        if(execute.Options.Count!=0||execute.ExecuteSpecification is not{
            Variable:null,LinkedServer:null,ExecuteContext:null,ExecutableEntity:ExecutableStringList{Parameters.Count:0} strings}){
            throw new SqlQueryException("Unsupported dynamic EXEC options.",40515);
        }
        return strings.Strings;
    }
    public QueryResult Execute(string sql,SessionContext session,IReadOnlyList<SqlParameter>? parameters=null,IReadOnlyDictionary<string,object?>? values=null){
        return session.Run(()=>{using var context=DatabaseRegistry.EnterSqlSession(session);if(this.registry.GatewayTransactions is{IsVersioned:true} manager&&session.SnapshotTransaction is null&&IsReadStatement(sql)){return manager.ExecuteReadStatement(session,()=>this.ExecuteCore(sql,session,parameters,values));}return this.ExecuteCore(sql,session,parameters,values);});
    }
    internal static TSqlStatement ParseAuthorizedStatement(string sql)=>ParseAuthorizedStatement(sql,false,out _);
    internal static TSqlStatement ParseAuthorizedStatement(string sql,bool allowMetadataBatch,out bool metadataOnly)
        =>ParseAuthorizedStatement(sql,allowMetadataBatch,out metadataOnly,false,out _,out _);
    internal static TSqlStatement ParseAuthorizedStatement(string sql,bool allowMetadataBatch,out bool metadataOnly,bool allowLocalProcedureBatch,
        out IList<TSqlStatement>? localBatch,out IList<TSqlStatement>? statementBatch){
        var parsed=ParseAuthorizedScript(sql);
        metadataOnly=false;
        localBatch=null;
        statementBatch=null;
        if(parsed?.Batches is [{Statements:[var statement]}]){return statement;}
        if(allowMetadataBatch&&parsed?.Batches is [{Statements:[PredicateSetStatement{IsOn:true,Options:SetOptions.FmtOnly},SelectStatement select,PredicateSetStatement{IsOn:false,Options:SetOptions.FmtOnly}]}]){
            metadataOnly=true;
            return select;
        }
        if(allowLocalProcedureBatch&&parsed?.Batches is [{Statements:{Count:>=2 and <=MaximumProcedureStatements} statements}]
            &&statements[0] is DeclareVariableStatement){
            localBatch=statements;
            return statements[0];
        }
        if(allowLocalProcedureBatch&&parsed?.Batches is [{Statements:{Count:>=2 and <=MaximumProcedureStatements} parsedStatements}]
            &&parsedStatements.All(static statement=>statement is SelectStatement or InsertStatement or UpdateStatement or DeleteStatement or TruncateTableStatement or ExecuteStatement
                ||SqlBatchInterpreter.IsLocalTemporaryStatement(statement))){
            statementBatch=parsedStatements;
            return parsedStatements[0];
        }
        var kinds=parsed?.Batches.SelectMany(static batch=>batch.Statements).Take(5).Select(static statement=>statement switch{
            PredicateSetStatement setting=>setting.Options.ToString(),
            _=>statement.GetType().Name,
        }).ToArray();
        var detail=kinds is {Length:>0}?" Received: "+string.Join(", ",kinds)+".":string.Empty;
        throw new SqlQueryException("Exactly one SQL statement is required."+detail,102);
    }
    private static TSqlScript? ParseAuthorizedScript(string sql){
        if(sql.Length>1048576){throw new SqlQueryException("SQL text exceeds the query limit.",103);}
        var script=ScriptDomQuerySyntax.Parse(new TSql170Parser(true),sql,out var errors) as TSqlScript;
        if(errors.Count>0){throw new SqlQueryException(errors[0].Message,102,errors[0].Line);}
        return script;
    }

    internal static IList<TSqlStatement>? ParseAuthorizedDynamicBatch(string sql,bool multipleOnly=false){
        var script=ParseAuthorizedScript(sql);
        if(multipleOnly&&script?.Batches is not [{Statements.Count:>1}]){return null;}
        if(script?.Batches is not [{Statements:{Count:<=MaximumProcedureStatements} statements}]){
            throw new SqlQueryException("Dynamic EXEC requires one SQL batch within the procedure statement limit.",40515);
        }
        if(statements.Any(static statement=>statement is not(SelectStatement or InsertStatement or UpdateStatement or DeleteStatement))){
            throw new SqlQueryException("Only SELECT, INSERT, UPDATE, and DELETE are supported in this dynamic EXEC batch.",40515);
        }
        return statements;
    }

    internal IReadOnlyList<QueryResult> ExecuteProtectedBatch(SessionContext session,IList<TSqlStatement> statements,Func<TSqlStatement,QueryResult> execute){
        var storage=new ExecutionScope(this.QueryOptions(session));
        session.RetainResults(storage);
        var results=new QueryResult[statements.Count];
        for(var index=0;index<statements.Count;index++){
            session.CancellationToken.ThrowIfCancellationRequested();
            var statement=statements[index];
            var result=execute(statement);
            results[index]=statement is SelectStatement?MaterializeSelect(result,storage):result;
        }
        return results;
    }

    internal IReadOnlyList<QueryResult> ExecuteProtectedReadTryCatch(SessionContext session,TryCatchStatement block,
        Func<TSqlStatement,IReadOnlyList<QueryResult>> execute){
        var body=block.TryStatements.Statements;
        var handler=block.CatchStatements.Statements;
        if(body.Count+handler.Count>MaximumProcedureStatements||body.Any(statement=>statement is not SelectStatement)
            ||handler.Any(statement=>statement is not(SelectStatement or ExecuteStatement))){
            throw new SqlQueryException("Protected TRY supports SELECT and its CATCH supports SELECT and EXEC.",40515);
        }
        var storage=session.RetainQueryResults(this.QueryOptions(session));
        var results=new List<QueryResult>();
        TSqlStatement? current=null;
        try{
            Add(body);
        }catch(SqlQueryException error) when(error.Number is 245 or 8114 or 8115 or 8134){
            using var scope=session.EnterProcedureCatch(error,null,current?.StartLine??1);
            Add(handler);
        }
        return results.Count==0?[QueryResult.Empty]:results;

        void Add(IList<TSqlStatement> statements){
            foreach(var statement in statements){
                session.CancellationToken.ThrowIfCancellationRequested();
                current=statement;
                var output=execute(statement);
                foreach(var result in output){
                    results.Add(statement is SelectStatement?MaterializeSelect(result,storage):result);
                }
            }
        }
    }

    private static QueryResult MaterializeSelect(QueryResult result,ExecutionScope storage,int rowLimit=0){
        TdsPacketWriter.ValidateMetadata(result.Columns);
        IEnumerable<object?[]> rows=ValidateRows();
        if(rowLimit>0){rows=rows.Take(rowLimit);}
        return result.WithRows(SqlQueryResult.StoreRows(storage,rows),statementKind:SqlCommandKind.Select);

        IEnumerable<object?[]> ValidateRows(){
            foreach(var row in result.Rows){
                TdsPacketWriter.ValidateRow(row,result.Columns.Count);
                yield return row;
            }
        }
    }
    internal QueryResult ExecuteAuthorizedStatement(string sql,TSqlStatement statement,SessionContext session,ISqlCatalog catalog,Action<string,IDatabaseAdapter,TableMetadata,SqlCommandKind> demandMutation,
        IReadOnlyList<SqlParameter>? parameters=null,IReadOnlyDictionary<string,object?>? values=null,bool metadataOnly=false,Action<string,string?>? observeSelect=null,bool authorizedExec=false){
        return session.Run(()=>{
            using var context=DatabaseRegistry.EnterSqlSession(session);
            return this.ExecuteAuthorizedStatementCore(sql,statement,session,catalog,demandMutation,parameters,values,metadataOnly,observeSelect:observeSelect,authorizedExec:authorizedExec);
        });
    }

    internal QueryResult ExecuteAuthorizedTemporaryStatement(string sql,TSqlStatement statement,SessionContext session,HttpAuthorizedSqlCatalog catalog,
        IReadOnlyList<SqlParameter>? parameters,IReadOnlyDictionary<string,object?>? values){
        var budget=this.QueryOptions(session).ParentBudget
            ??throw new SqlQueryException("A resource budget is required for local temporary tables.",40515);
        return session.Run(()=>{
            using var binding=DatabaseRegistry.EnterSqlSession(session);
            return new SqlBatchInterpreter(this,sql,session,parameters,values).ExecuteProtectedTemporaryStatement(statement,budget,select=>{
                var query=ParseAuthorizedStatement(select);
                if(query is not SelectStatement){throw new SqlQueryException("A temporary table requires a SELECT source.",40515);}
                return this.ExecuteAuthorizedStatementCore(select,query,session,catalog,catalog.DemandMutation,parameters,values);
            });
        });
    }

    private QueryResult ExecuteAuthorizedStatementCore(string sql,TSqlStatement statement,SessionContext session,ISqlCatalog catalog,
        Action<string,IDatabaseAdapter,TableMetadata,SqlCommandKind> demandMutation,IReadOnlyList<SqlParameter>? parameters=null,
        IReadOnlyDictionary<string,object?>? values=null,bool metadataOnly=false,Action<string>? onCompiled=null,Action<string,string?>? observeSelect=null,
        bool authorizedExec=false){
        if(metadataOnly&&statement is not SelectStatement){throw new SqlQueryException("Result metadata requires a SELECT statement.",40515);}
        if(authorizedExec){
            var registration=this.Resolve(session);
            RequireExecTransaction(session,registration);
            if(registration.SqlOrigin is{Dialect:SqlDialect.SqlServer} origin){
                var names=new ExecNameVisitor(registration.Name,origin.Database);
                statement.Accept(names);
                if(names.HasAliases){
                    sql=names.Rewrite(sql.Substring(statement.StartOffset,statement.FragmentLength),statement.StartOffset);
                    statement=ParseAuthorizedStatement(sql);
                }
            }
        }
        var protectedQueries=new SqlQueryEngine(catalog,cacheCapacity:0);
        if(statement is InsertStatement or UpdateStatement or DeleteStatement){
            var statementSql=sql.Substring(statement.StartOffset,statement.FragmentLength);
            Func<SqlQueryPlan>? prepareInsertSource=null;
            if(authorizedExec&&statement is InsertStatement{InsertSpecification.InsertSource:SelectInsertSource insert}){
                var source=insert.Select;
                var sourceSql=sql.Substring(source.StartOffset,source.FragmentLength);
                prepareInsertSource=()=>protectedQueries.PrepareAuthorizedExecCSharp(sourceSql,session.DatabaseName,parameters,this.authorizedExecCode);
            }
            return this.ExecuteMutation(statement,statementSql,session,this.Resolve(session),parameters,values,protectedQueries,demandMutation,
                triggerProcedureCatalog:catalog as HttpAuthorizedSqlCatalog,prepareInsertSource:prepareInsertSource,insertSourceValues:values,
                dmlCompilation:authorizedExec?DmlCompilation.AuthorizedExec:DmlCompilation.Default);
        }
        if(statement is UseStatement use&&use.DatabaseName.Value.Equals(session.DatabaseName,StringComparison.OrdinalIgnoreCase)){return QueryResult.Empty;}
        if(statement is TruncateTableStatement truncate&&catalog is HttpAuthorizedSqlCatalog truncateCatalog){
            return this.ExecuteTruncate(truncate,session,(registration,table)=>truncateCatalog.DemandAlterTable(registration.Name,registration.Adapter,table));
        }
        if(statement is SetIdentityInsertStatement identityInsert&&catalog is HttpAuthorizedSqlCatalog authorized){
            var database=identityInsert.Table.DatabaseIdentifier?.Value;
            if(database is not null&&!database.Equals(session.DatabaseName,StringComparison.OrdinalIgnoreCase)){
                throw new SqlQueryException("The table must belong to the selected database.",229);
            }
            return this.SetIdentityInsert(identityInsert,session,authorized.DemandAlterTable);
        }
        if(statement is PredicateSetStatement predicate){
            if((predicate.Options&~SqlServerSessionSettings.ExecutionOptions)==0&&
                SqlServerSessionSettings.TryExecute(predicate,session,out var executionSetting)){return executionSetting;}
            // SQL Server が生成する DDL の前置き。保護された接続ではこの設定で解析・実行する。
            const SetOptions enforced=SetOptions.AnsiNulls|SetOptions.QuotedIdentifier|SetOptions.AnsiPadding;
            if(predicate.IsOn&&predicate.Options!=0&&(predicate.Options&~enforced)==0){return QueryResult.Empty;}
            throw new SqlQueryException("The protected SQL endpoint does not support "+predicate.Options+(predicate.IsOn?" ON.":" OFF."),40515);
        }
        if(statement is not SelectStatement){throw new SqlQueryException("The protected SQL endpoint does not support "+statement.GetType().Name+".",40515);}
        var identity=catalog as HttpAuthorizedSqlCatalog;
        if(SqlServerSessionSettings.TryRead(statement,session,out var setting,values,metadataOnly,
            identity is null?null:()=>identity.CurrentDatabaseUser(session.DatabaseName,this.Resolve(session).Adapter),
            identity is null?null:role=>identity.CurrentDatabaseRole(session.DatabaseName,this.Resolve(session).Adapter,role))){
            observeSelect?.Invoke("Execute",null);
            return metadataOnly?new(setting.Columns,[],0):setting;
        }
        if(this.registry.GatewayTransactions is{IsVersioned:true} manager&&session.SnapshotTransaction is null){return manager.ExecuteReadStatement(session,Select,metadataOnly);}
        return Select();
        QueryResult Select(){
            Dictionary<string,SqlParameter>? errorParameters=null;
            Dictionary<string,object?>? selectValues=null;
            HashSet<string>? usedNames=null;
            var selectSql=catalog.SchemaResolution==SqlSchemaResolution.SqlServer
                ?SqlServerBuiltinRewriter.Rewrite(statement,sql,connectionDatabaseId:()=>this.registry.SqlDatabaseId(session.DatabaseName),
                    bindProcedureError:BindProcedureError)
                :sql.Substring(statement.StartOffset,statement.FragmentLength);
            IReadOnlyList<SqlParameter>? selectParameters=errorParameters is null?parameters:[..parameters??[],..errorParameters.Values];
            var plan=metadataOnly?protectedQueries.Prepare(selectSql,session.DatabaseName,selectParameters)
                :authorizedExec?protectedQueries.PrepareAuthorizedExecCSharp(selectSql,session.DatabaseName,selectParameters,this.authorizedExecCode,observeSelect)
                :protectedQueries.PrepareRuntimeCSharp(selectSql,session.DatabaseName,selectParameters,observeSelect);
            if(metadataOnly){return new(ResultColumns(plan.Columns,session.DatabaseName),[],0);}
            if(plan.GeneratedCSharp is{} source){onCompiled?.Invoke(source);}
            observeSelect?.Invoke("Execute",plan.GeneratedCSharp);
            var result=plan.Execute(selectValues??values,this.QueryOptions(session));
            return this.SelectResult(result,session);

            string BindProcedureError(string name){
                errorParameters??=new(StringComparer.OrdinalIgnoreCase);
                if(errorParameters.TryGetValue(name,out var existing)){return existing.Name;}
                if(usedNames is null){
                    usedNames=new(StringComparer.OrdinalIgnoreCase);
                    foreach(var parameter in parameters??[]){usedNames.Add(parameter.Name);}
                    for(var i=statement.FirstTokenIndex;i<=statement.LastTokenIndex;i++){
                        var token=statement.ScriptTokenStream[i].Text;
                        if(token is not null&&token.StartsWith('@')){usedNames.Add(token);}
                    }
                    selectValues=values is null?new(StringComparer.OrdinalIgnoreCase):new(values,StringComparer.OrdinalIgnoreCase);
                }
                var parameterName=name;
                for(var suffix=1;!usedNames.Add(parameterName);suffix++){
                    parameterName=name+"_"+suffix.ToString(global::System.Globalization.CultureInfo.InvariantCulture);
                }
                var error=session.CaughtProcedureError;
                (SqlType Type,object? Value) binding=name switch{
                    SqlServerBuiltinRewriter.ErrorNumber=>(SqlType.Int,error?.Number),
                    SqlServerBuiltinRewriter.ErrorSeverity=>(SqlType.Int,error?.Severity),
                    SqlServerBuiltinRewriter.ErrorState=>(SqlType.Int,error?.State),
                    SqlServerBuiltinRewriter.ErrorLine=>(SqlType.Int,error?.Line),
                    SqlServerBuiltinRewriter.ErrorProcedure=>(new SqlType("nvarchar",typeof(string),128),error?.Procedure),
                    SqlServerBuiltinRewriter.ErrorMessage=>(new SqlType("nvarchar",typeof(string),4000),error?.Message),
                    _=>throw new ArgumentOutOfRangeException(nameof(name))
                };
                errorParameters.Add(name,new(parameterName,binding.Type));
                selectValues!.Add(parameterName,binding.Value);
                return parameterName;
            }
        }
    }

    internal IReadOnlyList<QueryResult> ExecuteAuthorizedProcedure(SqlObjectName name,SessionContext session,HttpAuthorizedSqlCatalog catalog,
        Func<IReadOnlyList<SqlParameter>,IReadOnlySet<string>?,IReadOnlyDictionary<string,object?>> bindArguments,
        Action<IReadOnlyList<SqlParameter>,IReadOnlyDictionary<string,object?>>? publishOutputs=null,Action<int>? publishReturnStatus=null){
        return session.Run<IReadOnlyList<QueryResult>>(()=>{
            using var context=DatabaseRegistry.EnterSqlSession(session);
            var generation=catalog.Generation;
            using var scope=catalog.EnterProcedure(name,out var routine);
            if(routine.Author is{} authored){return this.ExecuteAuthorProcedure(name,authored,routine,session,catalog,bindArguments,publishOutputs,publishReturnStatus);}
            var definition=routine.Definition!;
            if(ParseAuthorizedStatement(definition) is not ProcedureStatementBody{Options.Count:0,IsForReplication:false} procedure){
                throw UnsupportedProcedure();
            }
            var statements=ProcedureStatements(procedure);
            var mutation=statements.Any(static statement=>statement is InsertStatement or UpdateStatement or DeleteStatement);
            var dynamicSql=statements.Any(static statement=>statement is ExecuteStatement{ExecuteSpecification.ExecutableEntity:ExecutableStringList});
            var assignments=statements.Any(IsOutputAssignment);
            var hasReturn=statements.Any(static statement=>statement is ReturnStatement);
            var hasLocalControl=statements.Any(statement=>ProcedureRowCount(statement) is not null||ConditionalProcedureAssignment(statement,definition) is not null);
            if(statements.Any(statement=>statement is not(SelectStatement or InsertStatement or UpdateStatement or DeleteStatement or ReturnStatement)
                    &&statement is not ExecuteStatement{ExecuteSpecification.ExecutableEntity:ExecutableStringList}
                    &&!IsOutputAssignment(statement)&&ProcedureRowCount(statement) is null&&ConditionalProcedureAssignment(statement,definition) is null)
                ||mutation!=routine.Catalog!.HasMutation||mutation&&hasLocalControl){throw UnsupportedProcedure();}
            var catalogParameters=routine.Catalog!.Parameters.OrderBy(parameter=>parameter.Ordinal).ToArray();
            if(catalogParameters.Length!=procedure.Parameters.Count||catalogParameters.Any(parameter=>parameter.IsTableValued)){
                throw UnsupportedProcedure();
            }
            var parameters=new SqlParameter[catalogParameters.Length];
            HashSet<string>? outputNames=null;
            for(var i=0;i<parameters.Length;i++){
                var parameter=catalogParameters[i];
                if(procedure.Parameters[i].Modifier!=(parameter.IsOutput?ParameterModifier.Output:ParameterModifier.None)
                    ||!string.Equals(procedure.Parameters[i].VariableName.Value,parameter.Name,StringComparison.OrdinalIgnoreCase)){throw UnsupportedProcedure();}
                var type=ComparisonHost.ToSqlType(parameter.Type);
                if(parameter.IsOutput){
                    if(!assignments||outputNames?.Count>=MaximumProcedureStatements||!SupportsOutput(type)){throw UnsupportedProcedure();}
                    if(type.ClrType==typeof(string)){type=type with{Collation=type.Collation??catalog.GetDatabaseCollation(session.DatabaseName)};}
                    (outputNames??=new(StringComparer.OrdinalIgnoreCase)).Add(parameter.Name);
                }
                var defaultExpression=routine.Catalog.CreatedBySchemaPublisher?procedure.Parameters[i].Value:null;
                parameters[i]=new(parameter.Name,type,parameter.Type.IsNullable||parameter.IsOutput){
                    HasDefault=defaultExpression is not null,DefaultValue=ProcedureDefault(defaultExpression,type)
                };
            }
            if(assignments&&outputNames is null){throw UnsupportedProcedure();}
            var values=bindArguments(parameters,outputNames);
            var queries=new SqlQueryEngine(catalog,cacheCapacity:0);
            var dynamicCatalog=dynamicSql?catalog.ForDynamicSql(name.Database):null;
            List<SqlProcedureChildExecution>? recordedChildren=null;
            var omittedChildren=0;
            if(dynamicSql){
                using var identity=session.EnterIdentityScope(new());
                var registration=this.Resolve(session);
                if(this.registry.GatewayTransactions is not{} traceManager
                    ||registration.Adapter is not InProcessDatabaseAdapter{Database.Options.GatewayProfile.DatabaseId:var databaseId}){
                    return ExecuteMutationBatch(registration);
                }
                recordedChildren=[];
                var executionId=Guid.NewGuid();
                var requestSql=TraceSql(session.SqlRequestText);
                var startedAt=DateTimeOffset.UtcNow;
                Exception? failure=null;
                try{return ExecuteMutationBatch(registration);}
                catch(Exception error){failure=error;throw;}
                finally{
                    traceManager.RecordSqlProcedure(databaseId,catalog.Subject,new(executionId,name.Schema+"."+name.Name,requestSql,startedAt,
                        Outcome(failure),ErrorNumber(failure),recordedChildren.ToArray(),omittedChildren));
                }
            }
            if(mutation){
                using var identity=session.EnterIdentityScope(new());
                var registration=this.Resolve(session);
                if(statements.Count==1){
                    return [this.ExecuteMutation(statements[0],StatementText(statements[0]),session,registration,parameters,values,queries,catalog.DemandMutation,RequireCurrent,
                        triggerProcedureCatalog:catalog)];
                }
                return ExecuteMutationBatch(registration);
            }
            var manager=this.registry.GatewayTransactions;
            if(assignments||hasReturn||hasLocalControl){
                return manager is not null&&session.SnapshotTransaction is null
                    ?manager.ExecuteReadResults(session,()=>RunBatch(null),materialized:true):RunBatch(null);
            }
            if(statements.Count>1){
                if(manager is not null&&session.SnapshotTransaction is null){return manager.ExecuteReadResults(session,()=>{RequireCurrent();return SelectAll();});}
                return SelectAll();
            }
            if(manager?.IsVersioned==true&&session.SnapshotTransaction is null){
                return [manager.ExecuteReadStatement(session,()=>{RequireCurrent();return Select(statements[0],values);})];
            }
            return [Select(statements[0],values)];

            object? EvaluateScalar(ScalarExpression expression,IReadOnlyDictionary<string,object?> currentValues,SqlType? type=null){
                return EvaluateScalarQuery("SELECT "+definition.Substring(expression.StartOffset,expression.FragmentLength),currentValues,type);
            }
            object? EvaluateScalarQuery(string sql,IReadOnlyDictionary<string,object?> currentValues,SqlType? type=null){
                var plan=queries.Prepare(sql,session.DatabaseName,parameters);
                if(catalog.Generation!=generation){throw ObsoleteProcedure();}
                using var row=plan.Execute(currentValues,this.QueryOptions(session)).Rows.GetEnumerator();
                if(!row.MoveNext()){throw UnsupportedProcedure();}
                return type is null?row.Current[0]:SqlValues.RoundMoney(row.Current[0],plan.Columns[0].Type,type);
            }

            void AssignOutput(SetVariableStatement statement,Dictionary<string,object?> assigned){
                var target=parameters.FirstOrDefault(parameter=>string.Equals(parameter.Name,statement.Variable.Name,StringComparison.OrdinalIgnoreCase));
                if(target is null||outputNames?.Contains(target.Name)!=true){throw UnsupportedProcedure();}
                assigned[target.Name]=SqlScalarConversion.Assign(EvaluateScalar(statement.Expression,assigned,target.Type),target.Type);
            }

            QueryResult[] SelectAll()=>statements.Select(statement=>Select(statement,values)).ToArray();
            QueryResult Select(TSqlStatement statement,IReadOnlyDictionary<string,object?> currentValues){
                var plan=queries.Prepare(StatementText(statement),session.DatabaseName,parameters);
                if(catalog.Generation!=generation){throw ObsoleteProcedure();}
                return this.SelectResult(plan.Execute(currentValues,this.QueryOptions(session)),session);
            }
            void RequireCurrent(){
                using var currentScope=catalog.EnterProcedure(name,out var current);
                if(!ReferenceEquals(routine,current)){throw ObsoleteProcedure();}
            }
            string StatementText(TSqlStatement statement)=>definition.Substring(statement.StartOffset,statement.FragmentLength);
            IReadOnlyList<QueryResult> ExecuteMutationBatch(DatabaseRegistration registration){
                if(mutation){this.EnsureWritable(registration);}
                var ownsTransaction=!session.IsInTransaction;
                string? savepoint=null;
                if(ownsTransaction){
                    registration.Adapter.BeginTransaction(session);
                }else{
                    savepoint="procedure/"+Guid.NewGuid().ToString("N");
                    session.CreateSavepoint(savepoint);
                }
                try{
                    var results=RunBatch(registration);
                    session.CancellationToken.ThrowIfCancellationRequested();
                    if(ownsTransaction){registration.Adapter.CommitTransaction(session);}
                    else{session.ReleaseSavepoint(savepoint!);}
                    return results;
                }catch{
                    if(ownsTransaction&&session.IsInTransaction){registration.Adapter.RollbackTransaction(session);}
                    else if(savepoint is not null&&session.TransactionState>0){
                        session.RollbackToSavepoint(savepoint);
                        session.ReleaseSavepoint(savepoint);
                    }
                    throw;
                }
            }
            IReadOnlyList<QueryResult> RunBatch(DatabaseRegistration? registration){
                RequireCurrent();
                ExecutionScope? resultStorage=null;
                if(dynamicSql||statements.Any(static statement=>statement is SelectStatement)){
                    resultStorage=session.RetainQueryResults(this.QueryOptions(session));
                }
                Dictionary<string,object?>? assigned=null;
                IReadOnlyDictionary<string,object?> currentValues=values;
                if(assignments||hasLocalControl){
                    assigned=new(StringComparer.OrdinalIgnoreCase);
                    foreach(var parameter in parameters){assigned.Add(parameter.Name,SqlScalarConversion.AssignArgument(values[parameter.Name],parameter.Type,parameter.Name));}
                    currentValues=assigned;
                }
                var results=new List<QueryResult>(statements.Count);
                var returnStatus=0;
                var rowLimit=0;
                foreach(var statement in statements){
                    session.CancellationToken.ThrowIfCancellationRequested();
                    if(statement is ReturnStatement returned){
                        if(returned.Expression is{} expression){
                            returnStatus=(int?)SqlScalarConversion.Assign(EvaluateScalar(expression,currentValues,SqlType.Int),SqlType.Int)??0;
                        }
                        break;
                    }
                    if(ProcedureRowCount(statement) is{} limit){rowLimit=limit;}
                    else if(ConditionalProcedureAssignment(statement,definition) is{} conditional){
                        var target=parameters.FirstOrDefault(parameter=>parameter.Name.Equals(conditional.Target,StringComparison.OrdinalIgnoreCase))
                            ??throw new SqlQueryException("Undeclared procedure variable.",137);
                        if(EvaluateScalarQuery(conditional.PredicateQuery,currentValues) is 1){
                            assigned![target.Name]=SqlScalarConversion.Assign(EvaluateScalarQuery(conditional.ValueQuery,currentValues,target.Type),target.Type);
                        }
                    }
                    else if(statement is SetVariableStatement assignment){AssignOutput(assignment,assigned!);}
                    else if(statement is SelectStatement){
                        var result=Select(statement,currentValues);
                        AddResult(result);
                    }else if(statement is ExecuteStatement execute){
                        string? text=null;
                        var phase="Evaluate";
                        var ordinal=0;
                        Exception? failure=null;
                        List<SqlGeneratedStatement>? generated=recordedChildren is {Count:<8}?[]:null;
                        var omittedGenerated=0;
                        Action<string>? onCompiled=generated is null?null:source=>{
                            if(generated.Count<8){generated.Add(new(ordinal,source));}
                            else{omittedGenerated++;}
                        };
                        try{
                            text=ReadDynamicSql(execute,variable=>EvaluateScalar(variable,currentValues));
                            if(string.IsNullOrWhiteSpace(text)){continue;}
                            phase="Parse";
                            var innerStatements=ParseAuthorizedDynamicBatch(text)!;
                            using var identity=session.EnterIdentityScope(new());
                            // 参加DBのコンテキストを外側の手続きと共有する。
                            phase="Execute";
                            foreach(var inner in innerStatements){
                                ordinal++;
                                session.CancellationToken.ThrowIfCancellationRequested();
                                var result=this.ExecuteAuthorizedStatementCore(text,inner,session,dynamicCatalog!,dynamicCatalog!.DemandMutation,
                                    onCompiled:onCompiled,authorizedExec:true);
                                if(inner is SelectStatement){AddResult(result);}
                                else{results.Add(result);}
                            }
                        }catch(Exception error){failure=error;throw;}
                        finally{
                            if(recordedChildren is {Count:<8}){
                                recordedChildren.Add(new(TraceSql(text),Outcome(failure),ErrorNumber(failure),failure is not null&&ordinal>0?ordinal:null,phase){
                                    GeneratedStatements=generated?.ToArray()??[],
                                    OmittedGeneratedStatements=omittedGenerated
                                });
                            }else if(recordedChildren is not null){omittedChildren++;}
                        }
                    }else{
                        results.Add(this.ExecuteMutation(statement,StatementText(statement),session,registration!,parameters,currentValues,queries,catalog.DemandMutation,
                            triggerProcedureCatalog:catalog));
                    }
                    void AddResult(QueryResult result){
                        results.Add(MaterializeSelect(result,resultStorage!,rowLimit));
                    }
                }
                var completed=new ProcedureResult<IReadOnlyList<QueryResult>>(results.Count==0?[QueryResult.Empty]:results,returnStatus);
                if(assigned is not null){publishOutputs?.Invoke(parameters,assigned);}
                publishReturnStatus?.Invoke(completed.ReturnStatus);
                return completed.Results;
            }
        });
        static SqlQueryException UnsupportedProcedure()=>new("This procedure body or parameter declaration is unavailable in protected TDS.",40515);
        static SqlQueryException ObsoleteProcedure()=>new("Catalog generation changed while binding the procedure.",3961);
        static string? TraceSql(string? sql)=>sql is {Length:<=4096}?TdsRequestLog.Mask(sql):null;
        static string Outcome(Exception? error)=>error switch{null=>"Succeeded",OperationCanceledException=>"Cancelled",_=>"Failed"};
        static int? ErrorNumber(Exception? error)=>error switch{null or OperationCanceledException=>null,SqlQueryException query=>query.Number,HttpSessionException=>229,_=>50000};
    }

    private IReadOnlyList<QueryResult> ExecuteAuthorProcedure(SqlObjectName name,AuthorProcedure author,DatabaseRoutineDefinition routine,SessionContext session,
        HttpAuthorizedSqlCatalog? catalog,Func<IReadOnlyList<SqlParameter>,IReadOnlySet<string>?,IReadOnlyDictionary<string,object?>> bindArguments,
        Action<IReadOnlyList<SqlParameter>,IReadOnlyDictionary<string,object?>>? publishOutputs,Action<int>? publishReturnStatus){
        if(author.RunsByStatement){
            return this.ExecuteStatementProcedure(name,author,routine,session,catalog,bindArguments,publishOutputs,publishReturnStatus);
        }
        var definition=routine.Catalog!;
        name=new(name.Database,definition.SchemaName,definition.Name);
        var parameters=author.Parameters(definition);
        var output=definition.Parameters.Where(parameter=>parameter.IsOutput).Select(parameter=>parameter.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var input=ConvertArguments(author,parameters,bindArguments(parameters,output),name,session);
        var manager=this.registry.GatewayTransactions??throw new SqlQueryException("A published Gateway database is required.",40515);
        var importedWriter=author.IsImported&&definition.HasMutation;
        var owns=!session.IsInTransaction;
        var initialTransactionCount=session.TransactionCount;
        var rolledBackByProcedure=false;
        using var foreignKeys=session.BeginForeignKeyChecks(definition.HasMutation?manager.QueryExecutionOptions(session.CancellationToken).ParentBudget:null);
        if(!definition.HasMutation){
            try{return session.SnapshotTransaction is null?manager.ExecuteReadResults(session,Run,materialized:true):Run();}
            catch(Exception error) when(ResolveProcedureDatabase().Adapter is InProcessDatabaseAdapter failed&&DescribeProcedureError(error,name.Schema+"."+name.Name,(error as SqlQueryException)?.Line??1) is{} described){
                throw StopProcedure(described,session,manager,failed);
            }
        }
        if(importedWriter&&session.TransactionState<0){return Run();}
        var registration=ResolveProcedureDatabase();
        this.EnsureWritable(registration);
        var savepoint="procedure/"+Guid.NewGuid().ToString("N");
        if(owns){registration.Adapter.BeginTransaction(session);}else{session.CreateSavepoint(savepoint);}
        using var identity=session.EnterIdentityScope(new());
        try{
            var results=Run();
            session.CancellationToken.ThrowIfCancellationRequested();
            if(owns&&session.IsInTransaction){
                if(author.IsImported&&session.TransactionState<0){registration.Adapter.RollbackTransaction(session);}
                else{registration.Adapter.CommitTransaction(session);}
            }else if(!owns&&session.IsInTransaction&&(!author.IsImported||session.TransactionState>0)){session.ReleaseSavepoint(savepoint);}
            if(rolledBackByProcedure&&initialTransactionCount>0){
                var error=new SqlQueryException($"Transaction count after EXECUTE indicates a mismatching number of BEGIN and COMMIT statements. Previous count = {initialTransactionCount}, current count = {session.TransactionCount}.",266){ProcedureState=2};
                return [..results,QueryResult.Failed(error)];
            }
            return results;
        }catch{
            if(owns&&session.IsInTransaction){registration.Adapter.RollbackTransaction(session);}
            else if(!owns&&session.TransactionState>0){session.RollbackToSavepoint(savepoint);session.ReleaseSavepoint(savepoint);}
            throw;
        }

        IReadOnlyList<QueryResult> Run(){
            using var current=EnterProcedure(name,out var active);
            if(!ReferenceEquals(active,routine)){throw new SqlQueryException("Catalog generation changed while binding the procedure.",3961);}
            if(ResolveProcedureDatabase().Adapter is not InProcessDatabaseAdapter adapter){throw new SqlQueryException("The procedure database is unavailable.",208);}
            // 従来方式は先に読み取りを開くと、手続き内の INSERT で書き込みへ参加できない。
            if(definition.HasMutation&&(!importedWriter||!manager.IsVersioned&&session.TransactionState>0)){
                manager.EnsureWrite(session,adapter);
            }
            IDisposable? read=manager.AcquireRead(session,adapter);
            // 書き込み手続きの中の各操作が保存点を作れるようにする。接続の実行ゲートは手続き全体を保護する。
            try{return definition.HasMutation?Invoke():manager.ExecuteNativeOperation(session,Invoke);}
            finally{read?.Dispose();}

            void RollbackWithReadReleased(){
                var lease=read;
                read=null;
                lease?.Dispose();
                Rollback();
            }

            IReadOnlyList<QueryResult> Invoke(){
                using var receiver=new RoutineReceiverLease(adapter,author.Receiver,session.SnapshotTransaction?.Scope,
                    (path,write)=>{
                        session.CancellationToken.ThrowIfCancellationRequested();
                        if(write&&!definition.HasMutation){throw new SqlQueryException("The procedure is read only.",229);}
                        catalog?.DemandProcedureTable(name.Database,adapter,path,write);
                    });
                var storage=session.RetainQueryResults(this.QueryOptions(session));
                using var result=new AuthorProcedureOutput(storage,session.CancellationToken,session,name.Schema+"."+name.Name,importedWriter&&owns,
                    importedWriter?Insert:null,author.IsImported?ExecuteNested:null,
                    author.IsImported?()=>catalog?.CurrentDatabaseUser(name.Database,adapter)??"dbo":null,
                    importedWriter?Mutate:null,importedWriter?RollbackWithReadReleased:null);
                var values=new Dictionary<string,object?>(StringComparer.OrdinalIgnoreCase);
                int InvokeAuthor()=>author.Invoke(receiver.Value,parameters,input,values,result);
                var status=definition.HasMutation&&!author.IsImported
                    ?adapter.Database.RunWithGatewayRelationAssignments(operation=>manager.ExecuteRelationAssignments(session,adapter,name.Database,operation),InvokeAuthor)
                    :InvokeAuthor();
                if(!importedWriter||session.TransactionState>=0){foreignKeys?.Validate();}
                session.CancellationToken.ThrowIfCancellationRequested();
                publishOutputs?.Invoke(parameters,values);
                publishReturnStatus?.Invoke(status);
                return result.Complete();
            }
        }

        IReadOnlyList<QueryResult> ExecuteNested(string schema,string procedure){
            if(session.ImportedProcedureDepth>=32){throw new SqlQueryException("The procedure nesting limit was exceeded.",217);}
            var target=new SqlObjectName(name.Database,schema,procedure);
            using var access=EnterProcedure(target,out var nested);
            if(nested.Catalog is not{HasMutation:false}||nested.Author is not{CanBeCalledWithoutResults:true} implementation){
                throw new SqlQueryException("A generated procedure may call a read-only imported procedure with no arguments or result sets.",40515);
            }
            session.ImportedProcedureDepth++;
            try{return this.ExecuteAuthorProcedure(target,implementation,nested,session,catalog,static (_,_)=>NoProcedureArguments,null,null);}
            finally{session.ImportedProcedureDepth--;}
        }

        void Insert(string schema,string table,string[] columns,object?[] values){
            var key=new TableMetadata(schema,table,[]).IdentifierKey;
            Action<string,IDatabaseAdapter,TableMetadata,SqlCommandKind>? demand=catalog is null?null:catalog.DemandMutation;
            _=this.ExecuteMutation(null,"",session,ResolveProcedureDatabase(),null,null,demandMutation:demand,
                preparedMutation:(adapter,authorize,markExecuting)=>{
                    var target=adapter.FindTable(key)??throw new SqlQueryException($"Invalid object name '{key}'.",208);
                    authorize?.Invoke(target);
                    markExecuting();
                    return ScriptDomParser.PreparedInsert(target,columns,values);
                },triggerProcedureCatalog:catalog);
        }

        int Mutate(ProcedureMutation mutation)=>this.ExecuteProcedureMutation(ResolveProcedureDatabase(),session,mutation,catalog);

        void Rollback(){
            if(!session.IsInTransaction){throw new SqlQueryException("The ROLLBACK TRANSACTION request has no corresponding BEGIN TRANSACTION.",3903);}
            ResolveProcedureDatabase().Adapter.RollbackTransaction(session);
            rolledBackByProcedure=true;
            session.LastTransactionOperation=10;
            session.DiscardForeignKeyChecks();
        }

        DatabaseRegistration ResolveProcedureDatabase()=>catalog is null?this.registry.Resolve(name.Database):this.Resolve(session);

        IDisposable? EnterProcedure(SqlObjectName target,out DatabaseRoutineDefinition active){
            if(catalog is not null){return catalog.EnterProcedure(target,out active);}
            active=this.registry.Resolve(target.Database).Routines.SingleOrDefault(candidate=>candidate.Catalog?.Kind==RoutineKind.StoredProcedure
                &&candidate.Schema.Equals(target.Schema,StringComparison.OrdinalIgnoreCase)&&candidate.Name.Equals(target.Name,StringComparison.OrdinalIgnoreCase))
                ??throw new SqlQueryException($"Could not find stored procedure '{target.Schema}.{target.Name}'.",2812);
            return null;
        }
    }
    private static bool IsOutputAssignment(TSqlStatement statement)=>statement is SetVariableStatement{
        AssignmentKind:AssignmentKind.Equals,FunctionCallExists:false,Expression:not null,Variable:not null};

    internal static IList<TSqlStatement> ProcedureStatements(ProcedureStatementBody procedure){
        var statements=procedure.StatementList?.Statements;
        if(statements is [BeginEndBlockStatement{StatementList:{} block}]){statements=block.Statements;}
        if(statements is null||statements.Count is <1 or >MaximumProcedureStatements){throw new SqlQueryException("Unsupported procedure body.",40515);}
        return statements;
    }
    internal static int? ProcedureRowCount(TSqlStatement statement)=>statement is SetRowCountStatement{NumberRows:IntegerLiteral literal}
        &&int.TryParse(literal.Value,global::System.Globalization.NumberStyles.None,global::System.Globalization.CultureInfo.InvariantCulture,out var count)?count:null;
    internal static (string Target,string PredicateQuery,string ValueQuery)? ConditionalProcedureAssignment(TSqlStatement statement,string definition){
        if(statement is not IfStatement{ElseStatement:null} branch){return null;}
        var then=branch.ThenStatement is BeginEndBlockStatement{StatementList.Statements:[var single]}?single:branch.ThenStatement;
        if(then is not SelectStatement{Into:null,On:null,WithCtesAndXmlNamespaces:null,ComputeClauses.Count:0,OptimizerHints.Count:0,
            QueryExpression:QuerySpecification{FromClause:null,WhereClause:null,OrderByClause:null,OffsetClause:null,TopRowFilter:null,
                GroupByClause:null,HavingClause:null,ForClause:null,WindowClause:null,UniqueRowFilter:UniqueRowFilter.NotSpecified,
                SelectElements:[SelectSetVariable{AssignmentKind:AssignmentKind.Equals,Variable.Name:var target,Expression:var expression}]}}){return null;}
        return(target,"SELECT CASE WHEN "+Text(branch.Predicate)+" THEN 1 ELSE 0 END","SELECT "+Text(expression));
        string Text(TSqlFragment fragment)=>definition.Substring(fragment.StartOffset,fragment.FragmentLength);
    }
    internal static object? ProcedureDefault(ScalarExpression? expression,SqlType type)=>SqlScalarConversion.AssignVariable(expression switch{
        null or NullLiteral=>null,
        StringLiteral text=>text.Value,
        // 引用符の無い名前は、文字の定数と同じ。
        IdentifierLiteral name=>name.Value,
        UnaryExpression{UnaryExpressionType:UnaryExpressionType.Negative,Expression:RealLiteral value}=>-double.Parse(value.Value,global::System.Globalization.CultureInfo.InvariantCulture),
        UnaryExpression{UnaryExpressionType:UnaryExpressionType.Negative,Expression:Literal{LiteralType:LiteralType.Integer or LiteralType.Numeric} value}=>-decimal.Parse(value.Value,global::System.Globalization.CultureInfo.InvariantCulture),
        IntegerLiteral value=>decimal.Parse(value.Value,global::System.Globalization.CultureInfo.InvariantCulture),
        NumericLiteral value=>decimal.Parse(value.Value,global::System.Globalization.CultureInfo.InvariantCulture),
        RealLiteral value=>double.Parse(value.Value,global::System.Globalization.CultureInfo.InvariantCulture),
        BinaryLiteral value=>Convert.FromHexString(value.Value[2..]),
        _=>throw new SqlQueryException("Unsupported procedure parameter default.",40515)
    },type);

    private static ColumnMetadata[] ResultColumns(IReadOnlyList<SqlColumn> columns,string database)
        =>columns.Select((c,i)=>new ColumnMetadata(c.Name,c.Type.ClrType,c.Type.Name,c.IsNullable,false,i,c.Type.Length,c.Type.Precision,c.Type.Scale,c.Type.Collation,sourceDatabase:c.Source?.Database??database,sourceSchema:c.Source?.Schema,sourceTable:c.Source?.Name)).ToArray();
    internal static bool SupportsOutput(SqlType type)=>type.Name.ToLowerInvariant() switch{
        "bit" or "tinyint" or "smallint" or "int" or "bigint" or "decimal" or "numeric" or "real" or "float" or "uniqueidentifier"=>true,
        "money" or "smallmoney" or "date" or "time" or "datetime" or "smalldatetime" or "datetime2" or "datetimeoffset"=>true,
        "nvarchar" or "nchar" or "varchar" or "char" or "binary" or "varbinary"=>type.Length is null or -1 or >0 and <=8000,
        _=>false
    };
    private QueryResult SetIdentityInsert(SetIdentityInsertStatement statement,SessionContext session,
        Action<string,IDatabaseAdapter,TableMetadata>? demand=null){
        if(this.registry.GatewayTransactions is not{TypedDdlEnabled:true} manager){
            throw new SqlQueryException("IDENTITY_INSERT requires the typed Gateway profile.",40515);
        }
        if(statement.Table.ServerIdentifier is not null){throw new SqlQueryException("IDENTITY_INSERT cannot target another server.",40515);}
        var registration=this.registry.Resolve(statement.Table.DatabaseIdentifier?.Value??session.DatabaseName);
        if(registration.Adapter is not InProcessDatabaseAdapter adapter){throw new SqlQueryException("The identity table is unavailable.",208);}
        using var read=manager.AcquireRead(session,adapter);
        var table=this.FindTable(adapter,statement.Table)??throw (demand is null
            ?new SqlQueryException("The table does not exist.",208)
            :new SqlQueryException("The identity is not permitted to use this SQL target.",229));
        demand?.Invoke(registration.Name,adapter,table);
        SetIdentityInsert(adapter,table,statement.IsOn,session);
        return QueryResult.NonQuery(0);
    }
    private static void SetIdentityInsert(InProcessDatabaseAdapter adapter,TableMetadata table,bool isOn,SessionContext session){
        if(!table.Columns.Any(static column=>column.IsIdentity)){throw new SqlQueryException("The table has no identity column.",8106);}
        var selected=(adapter.Database.Options.GatewayProfile!.DatabaseId,table.StableObjectId??throw new InvalidDataException("Missing table identity."));
        if(isOn){
            if(session.IdentityInsertTarget is{} previous&&previous!=selected){throw new SqlQueryException("IDENTITY_INSERT is already ON for another table.",8107);}
            session.IdentityInsertTarget=selected;
        }else if(session.IdentityInsertTarget==selected){session.IdentityInsertTarget=null;}
    }
    private QueryResult SelectResult(SqlQueryResult result,SessionContext session)=>new(
        ResultColumns(result.Columns,session.DatabaseName),
        session.Enumerate(this.registry.EnumerateSql(session,result.Rows)),-1);

    private static bool IsReadStatement(string sql){var script=ScriptDomQuerySyntax.Parse(new TSql160Parser(true),sql,out var errors) as TSqlScript;return errors.Count==0&&script is not null&&script.Batches.Sum(static batch=>batch.Statements.Count)==1&&script.Batches.SelectMany(static batch=>batch.Statements).Single() is SelectStatement or PrintStatement;}
    private QueryResult ExecuteCore(string sql,SessionContext session,IReadOnlyList<SqlParameter>? parameters,IReadOnlyDictionary<string,object?>? values){
        if(string.IsNullOrWhiteSpace(sql)){return QueryResult.Empty;}
        var parser=new TSql160Parser(true);
        var fragment=ScriptDomQuerySyntax.Parse(parser,sql,out var errors);
        if(errors.Count>0){throw new SqlQueryException(errors[0].Message,102,errors[0].Line);}
        if(fragment is not TSqlScript parsed||parsed.Batches.Sum(b=>b.Statements.Count)!=1){throw new SqlQueryException("Use ExecuteBatch for multiple statements.");}
        return this.ExecuteCore(parsed.Batches.SelectMany(b=>b.Statements).Single(),sql,session,parameters,values);
    }
    private QueryResult ExecuteCore(TSqlStatement statement,string sql,SessionContext session,IReadOnlyList<SqlParameter>? parameters,IReadOnlyDictionary<string,object?>? values){
        if(SqlTransactionExpressions.TryRewrite(statement,sql,session,out var transactionSql,name=>this.IdentityCurrent(session,name),values,()=>this.registry.GatewayTransactions?.CurrentRowVersion(session,session.DatabaseName)??throw new SqlQueryException("@@DBTS requires the typed Gateway profile.",40515))){return this.ExecuteCore(transactionSql,session,parameters,values);}
        if(SqlServerSessionSettings.TryExecute(statement,session,out var settings)){return settings;}
        if(session.ServerInformationCleanupAvailable&&SqlServerConnectionProbes.IsServerInformationCleanup(statement)){session.ServerInformationCleanupAvailable=false;return QueryResult.Empty;}
        if(session.DatabaseOptionRetentionAvailable&&SqlServerDatabaseQueryProfile.IsCleanup(statement)){session.DatabaseOptionRetentionAvailable=false;return QueryResult.Empty;}
        if(session.DatabaseAvailabilityAvailable&&SqlServerDatabaseAvailabilityProfile.IsCleanup(statement,session.DatabaseAvailabilityCleanupOrdinal)){
            session.DatabaseAvailabilityCleanupOrdinal++;if(session.DatabaseAvailabilityCleanupOrdinal==4){session.DatabaseAvailabilityAvailable=false;session.DatabaseAvailabilityCleanupOrdinal=0;}return QueryResult.Empty;
        }
        if(statement is SelectStatement availability&&session.DatabaseAvailabilityAvailable&&SqlServerDatabaseAvailabilityProfile.TrySelect(availability,sql,out var withoutTemporaryStates)){return this.ExecuteCore(withoutTemporaryStates,session,parameters,values);}
        if(statement is SelectStatement profile&&SqlServerDatabaseQueryProfile.TrySelect(profile,sql,session.DatabaseOptionRetentionAvailable,out var normalized)){return this.ExecuteCore(normalized,session,parameters,values);}
        if(statement is SelectStatement properties&&SqlServerCatalogProperties.TryRewrite(properties,sql,out var literalProperties)){return this.ExecuteCore(literalProperties,session,parameters,values);}
        if(statement is UseStatement use){
            if(session.IsInTransaction&&session.Transaction?.Manager is null){throw new SqlQueryException("Finish the transaction before changing databases.");}
            var database=this.registry.Resolve(use.DatabaseName.Value);
            session.DatabaseName=database.Name;
            return QueryResult.Empty;
        }
        var current=this.Resolve(session);
        if(statement is SetIdentityInsertStatement identityInsert){return this.SetIdentityInsert(identityInsert,session);}
        if(statement is SelectStatement){
            if(TryDatabaseName(sql,session,out var databaseName)){return databaseName;}

            // 既存SSMS/SMO専用カタログを先に扱う。一般の表/ビューSELECTは共通エンジンへ渡す。
            var emulated=!HasDatabaseCatalog(statement)&&!HasRelationalCatalog(statement)&&IsSystemQuery(statement);
            // 文ごとに実行するバッチ(SqlBatchInterpreter)の中では、SQL 本文の文字列一致で答える旧来の模擬は使わず、共通エンジンだけで実行する。
            // 模擬に戻すと、未対応の構文が無関係な模擬の答えで隠れてしまう。
            if(emulated&&!session.PreferQueryEngine){using var read=DatabaseRegistry.ReadSqlDatabase(current.Adapter,session);if(SystemCatalogEmulator.TryEmulate(sql,current.Adapter,out var system)){return system;}}
            var result=this.queries.Prepare(sql,current.Name,parameters).Execute(values,this.QueryOptions(session));
            return this.SelectResult(result,session);
        }
        if(statement is PrintStatement print){
            var expression=sql.Substring(print.Expression.StartOffset,print.Expression.FragmentLength);
            var original=this.queries.Prepare("SELECT "+expression,current.Name,parameters);var type=original.Columns.Single().Type;
            var target=type.Name.ToLowerInvariant() switch{"nvarchar" or "nchar" or "ntext"=>"nvarchar(4000)","varchar" or "char" or "text" or "tinyint" or "smallint" or "int" or "bigint" or "decimal" or "numeric"=>"varchar(8000)",_=>null};
            if(target is null&&print.Expression is NullLiteral){target="nvarchar(4000)";}
            if(target is null){throw new SqlQueryException("PRINT supports character, integer, decimal, and NULL expressions only.",40515);}
            var evaluated=this.queries.Prepare("SELECT CAST(("+expression+") AS "+target+")",current.Name,parameters).Execute(values,this.QueryOptions(session));
            using var iterator=session.Enumerate(evaluated.Rows).GetEnumerator();if(!iterator.MoveNext()){throw new SqlQueryException("PRINT expression produced no value.",40515);}
            var value=iterator.Current[0];if(iterator.MoveNext()){throw new SqlQueryException("PRINT expression produced multiple values.",40515);}
            if(value is not null&&value is not string){throw new SqlQueryException("PRINT expression is not a string.",40515);}
            var message=(string?)value;if(string.IsNullOrEmpty(message)){message=" ";}return QueryResult.Message(message);
        }
        if(statement is SetRowCountStatement rowCount){
            // このprofileは常に行数制限なし。未対応の制限値を黙って無視しない。
            if(rowCount.NumberRows is IntegerLiteral limit&&int.TryParse(limit.Value,global::System.Globalization.NumberStyles.None,global::System.Globalization.CultureInfo.InvariantCulture,out var count)&&count==0){return QueryResult.Empty;}
            throw new SqlQueryException("SET ROWCOUNT supports only the unlimited value 0. Use TOP to limit query results.",40515);
        }
        if(statement is SetOnOffStatement or PredicateSetStatement or SetTransactionIsolationLevelStatement){return QueryResult.Empty;}
        if(statement is BeginTransactionStatement begin){
            if(begin.Distributed||begin.MarkDefined){throw new SqlQueryException("Distributed and marked transactions are not supported.",40515);}
            var name=TransactionName(begin.Name,values);var outer=!session.IsInTransaction;
            if(this.registry.GatewayTransactions is{} manager){manager.Begin(session);}else{this.EnsureWritable(current);current.Adapter.BeginTransaction(session);}
            if(outer&&session.Transaction is not null){session.Transaction.Name=name;}
            session.LastTransactionOperation=8;return QueryResult.NonQuery(0);
        }
        if(statement is SaveTransactionStatement save){session.CreateSavepoint(TransactionName(save.Name,values)??throw new SqlQueryException("A savepoint name is required.",102));return QueryResult.NonQuery(0);}
        if(statement is CommitTransactionStatement){
            try{
                if(session.Transaction?.Manager is{} manager){manager.Commit(session);}else{current.Adapter.CommitTransaction(session);}
            }catch(global::Seamless.Transactions.TransactionCommitException error)when(error.Outcome==global::Seamless.Transactions.TransactionOutcomeKind.Aborted&&!session.IsInTransaction){
                session.LastTransactionOperation=10;
                throw;
            }
            session.LastTransactionOperation=9;
            return QueryResult.NonQuery(0);
        }
        if(statement is RollbackTransactionStatement rollback){
            var name=TransactionName(rollback.Name,values);
            if(name is not null&&!string.Equals(name,session.Transaction?.Name,StringComparison.Ordinal)){session.RollbackToSavepoint(name);return QueryResult.NonQuery(0);}
            if(session.Transaction?.Manager is{} manager){manager.Rollback(session);}else{current.Adapter.RollbackTransaction(session);}session.LastTransactionOperation=10;return QueryResult.NonQuery(0);
        }
        if(statement is CreateTableStatement or AlterTableStatement or DropTableStatement or FunctionStatementBody or DropFunctionStatement){
            if(this.registry.GatewayTransactions is{TypedDdlEnabled:true}){return this.ExecuteTypedDdl(statement,sql,session);}
            this.EnsureWritable(current);
            if(current.Adapter is not InProcessDatabaseAdapter adapter||adapter.Database is not RuntimeSqlDatabaseContainer){throw new SqlQueryException("Runtime SQL DDL is not enabled for this database.",40515);}
            var ddl=SqlDdlParser.Parse(sql);var implicitTransaction=!session.IsInTransaction;
            if(implicitTransaction){adapter.BeginTransaction(session);}
            try{
                adapter.PrepareGatewayWrite(session);
                if(ddl is SqlDropTableCommand){this.registry.ValidateStandaloneTableDrop(current,ddl.Schema,ddl.Name);}
                adapter.ExecuteDdl(ddl);
                if(implicitTransaction){adapter.CommitTransaction(session);}
                return QueryResult.NonQuery(0);
            }
            catch{if(implicitTransaction&&session.IsInTransaction){adapter.RollbackTransaction(session);}throw;}
        }
        if(statement is (CreateIndexStatement or CreateViewStatement or DropViewStatement)&&this.registry.GatewayTransactions is{TypedDdlEnabled:true}){
            return this.ExecuteTypedDdl(statement,sql,session,viewBinder:this.queries);
        }
        if(statement is TruncateTableStatement truncate){return this.ExecuteTruncate(truncate,session);}
        if(statement is InsertStatement or UpdateStatement or DeleteStatement){
            return this.ExecuteMutation(statement,sql,session,current,parameters,values);
        }
        throw new SqlQueryException($"SQL statement '{statement?.GetType().Name??"unknown"}' is not supported.",40515);
    }

    internal void ExecuteReferentialUpdate(DatabaseRegistration target,string table,
        IReadOnlyDictionary<string,Func<object,object?>> setters,Func<object,bool> predicate,SessionContext session){
        _=this.ExecuteMutation(new UpdateStatement{UpdateSpecification=new()},"",session,target,null,null,
            preparedMutation:(_,_,markExecuting)=>{
                markExecuting();
                return new ParsedCommand(SqlCommandKind.Update,table,null,null,predicate){UpdateValues=setters};
            },atomicUpdate:true);
    }

    internal int ExecuteProcedureMutation(DatabaseRegistration target,SessionContext session,ProcedureMutation mutation,HttpAuthorizedSqlCatalog? catalog=null,Action? rowsWritten=null,Action? releaseReads=null){
        var kind=mutation.Assignments is null?SqlCommandKind.Delete:SqlCommandKind.Update;
        return this.ExecuteMutation(null,"",session,target,null,null,demandMutation:catalog is null?null:catalog.DemandMutation,
            preparedMutation:(adapter,authorize,markExecuting)=>{
                if(adapter is not InProcessDatabaseAdapter declared){throw new SqlQueryException("A declared table is required.",40515);}
                var command=declared.BindProcedureMutation(mutation,authorize);
                markExecuting();
                return command;
            },triggerProcedureCatalog:catalog,preparedKind:kind,rowsWritten:rowsWritten,releaseReads:releaseReads).RowsAffected;
    }

    private QueryResult ExecuteMutation(TSqlStatement? statement,string sql,SessionContext session,DatabaseRegistration current,IReadOnlyList<SqlParameter>? parameters,IReadOnlyDictionary<string,object?>? values,SqlQueryEngine? protectedQueries=null,Action<string,IDatabaseAdapter,TableMetadata,SqlCommandKind>? demandMutation=null,Action? requireCurrentProcedure=null,
        Func<IDatabaseAdapter,Action<TableMetadata>?,Action,ParsedCommand>? preparedMutation=null,HttpAuthorizedSqlCatalog? triggerProcedureCatalog=null,bool atomicUpdate=false,
        Func<SqlQueryPlan>? prepareInsertSource=null,IReadOnlyDictionary<string,object?>? insertSourceValues=null,DmlCompilation dmlCompilation=DmlCompilation.Default,
        SqlCommandKind? preparedKind=null,Action? rowsWritten=null,Action? releaseReads=null,ProcedureMerge? merge=null){
            using var statementClock=session.BeginStatement();
            using var foreignKeys=session.BeginForeignKeyChecks(this.registry.GatewayTransactions?.QueryExecutionOptions(session.CancellationToken).ParentBudget);
            var previousConstraintUpdate=session.ConstraintUpdate;
            session.ConstraintUpdate=null;
            session.ConstraintStatementDepth++;try{
            if(demandMutation is not null&&statement is StatementWithCtesAndXmlNamespaces{WithCtesAndXmlNamespaces:not null}){throw new SqlQueryException("A CTE mutation is unavailable through the protected SQL endpoint.",40515);}
            if(demandMutation is not null&&statement is not null&&MutationTarget(statement) is NamedTableReference{SchemaObject.DatabaseIdentifier:{} database}
                &&!database.Value.Equals(current.Name,StringComparison.OrdinalIgnoreCase)){
                throw new SqlQueryException("A protected SQL mutation must target its selected database.",40515);
            }
            if(statement is not null){current=this.ResolveDmlTarget(statement,current);}
            if(session.IsInTransaction&&session.Transaction?.Manager is null&&!string.Equals(current.Name,session.DatabaseName,StringComparison.OrdinalIgnoreCase)){throw new SqlQueryException("A standalone SQL transaction cannot write another database.",40515);}
            this.EnsureWritable(current);
            var implicitTransaction=!session.IsInTransaction;var executing=false;
            SqlServer.SqlServerImportedAfterTriggers.Statement? triggerStatement=null;
            // 行を書く途中で失敗した文は、使った番号は戻らないが、最後の番号としては残らない。トリガーの中で失敗したときは残る。
            var numbers=(Last:session.LastIdentity,Scope:session.CurrentIdentityScope,session.CurrentIdentityScope.Value);
            var triggersRunning=false;
            if(implicitTransaction){current.Adapter.BeginTransaction(session);}
            string? statementSavepoint=null;
            if(!implicitTransaction&&current.Adapter is InProcessDatabaseAdapter){statementSavepoint="statement/"+Guid.NewGuid().ToString("N");session.CreateSavepoint(statementSavepoint);}
            try{
                requireCurrentProcedure?.Invoke();
                if(current.Adapter is InProcessDatabaseAdapter gateway){gateway.PrepareGatewayWrite(session);}
                var kind=preparedKind??(statement switch{null or InsertStatement=>SqlCommandKind.Insert,UpdateStatement=>SqlCommandKind.Update,_=>SqlCommandKind.Delete});
                Action<TableMetadata>? demand=null;
                if(demandMutation is not null){
                    demand=table=>demandMutation(current.Name,current.Adapter,table,kind);
                    if(triggerProcedureCatalog is{} catalog&&statement is DeleteStatement{DeleteSpecification:{
                        Target:NamedTableReference{Alias:null},WhereClause:null,FromClause:null,TopRowFilter:null,OutputClause:null,OutputIntoClause:null}}){
                        demand=table=>catalog.DemandDeleteAll(current.Name,current.Adapter,table);
                    }
                }
                if(merge is not null){
                    var merged=this.ApplyMerge(merge,(InProcessDatabaseAdapter)current.Adapter,current.Name,session,demandMutation,()=>executing=true,releaseReads,ValidateWritten,running=>{triggerStatement=running;triggersRunning=true;});
                    triggersRunning=false;
                    return Finish(merged,SqlCommandKind.Update);
                }
                using var insertSource=statement is InsertStatement{InsertSpecification.InsertSource:SelectInsertSource}
                    ?new ExecutionScope(this.QueryOptions(session)):null;
                var command=preparedMutation?.Invoke(current.Adapter,demand,()=>executing=true)??ScriptDomParser.Parse(sql,current.Adapter,values,current.Name,
                    (expression,table,target,allowColumn)=>this.CompileDmlScalar(expression,sql,current,table,target,allowColumn,session,parameters,values,()=>executing=true,protectedQueries,dmlCompilation),
                    (condition,table)=>this.CompileDmlPredicate(condition,sql,current,table,session,parameters,values,()=>executing=true,protectedQueries,dmlCompilation),
                    demand,this.registry.SchemaResolution,insertSource is null?null:ReadInsertSource);executing=true;
                IEnumerable<object?[]> ReadInsertSource(QueryExpression query,ColumnMetadata[] targets){
                    var sourceSql=sql.Substring(query.StartOffset,query.FragmentLength);
                    var plan=prepareInsertSource?.Invoke()??(protectedQueries??this.queries).Prepare(sourceSql,session.DatabaseName,parameters);
                    if(plan.Columns.Count!=targets.Length){throw new SqlQueryException("INSERT column and value counts differ.",213);}
                    executing=true;
                    var result=plan.Execute(prepareInsertSource is null?values:insertSourceValues,this.QueryOptions(session));
                    var storage=insertSource!;
                    storage.Codecs.Register<object?[]>(new SqlRowCodec());
                    var buffered=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<object?[]>(storage);
                    try{storage.Own(buffered);}
                    catch{buffered.Dispose();throw;}
                    var types=targets.Select(TargetType).ToArray();
                    foreach(var row in this.registry.EnumerateSql(session,result.Rows)){
                        // 読んだ行は表の中の行そのものかもしれないので、書き換えない。
                        buffered.Append([..row.Select((value,index)=>SqlValues.RoundMoney(value,plan.Columns[index].Type,types[index]))]);
                    }
                    buffered.Seal();
                    return buffered;
                }
                var count=0;IReadOnlyDictionary<string,Func<object,object?>>? pointUpdates=null;
                if(kind==SqlCommandKind.Update){
                    pointUpdates=command.UpdateValues;
                    session.ConstraintUpdate=(current.Adapter,command.TableName,pointUpdates);
                }
                if(current.Adapter is InProcessDatabaseAdapter triggerAdapter){
                    var action=kind switch{
                        SqlCommandKind.Insert=>TriggerActionType.Insert,
                        SqlCommandKind.Update=>TriggerActionType.Update,
                        _=>TriggerActionType.Delete
                    };
                    triggerStatement=triggerAdapter.BeginTriggerStatement(command.TableName,session,action,
                        pointUpdates?.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase),name=>this.registry.FindRoutine(name with{Database=current.Name}),
                        demandMutation is null?null:(table,insert)=>demandMutation(current.Name,current.Adapter,table,insert?SqlCommandKind.Insert:SqlCommandKind.Update));
                }
                using var triggerLease=triggerStatement;
                if(atomicUpdate){count=((InProcessDatabaseAdapter)current.Adapter).ExecuteAtomicUpdate(command.TableName,command.UpdateValues,command.Predicate!,session);}
                else if(current.Adapter is InProcessDatabaseAdapter point&&statement is not null&&this.registry.GatewayTransactions?.IsVersioned==true&&TryIntegerPoint(statement,values,out var keyColumn,out var key)&&point.TryExecutePointMutation(command.TableName,keyColumn,key,pointUpdates,command.Predicate,session,out var changed)){count=changed;}
                else if(kind==SqlCommandKind.Insert){foreach(var row in command.SelectedInsertRows??command.InsertRows){count=checked(count+current.Adapter.ExecuteInsert(command.TableName,row,session));}}
                else if(kind==SqlCommandKind.Update){count=current.Adapter.ExecuteUpdateExpressions(command.TableName,command.UpdateValues,command.Predicate,session);}
                else{count=current.Adapter.ExecuteDelete(command.TableName,command.Predicate,session);}
                // 行を選ぶ式が開いた読み取りを、トリガーと確定の前に閉じる。
                rowsWritten?.Invoke();
                if(kind==SqlCommandKind.Insert){ForgetNumbersWithoutIdentity(current.Adapter.FindTable(command.TableName),session);}
                if(triggerStatement is not null){
                    ValidateWritten();
                    using var triggerIdentity=session.EnterIdentityScope(new SessionContext.IdentityScope());
                    triggersRunning=true;
                    triggerStatement.Complete();
                    triggersRunning=false;
                }
                return Finish(count,kind);

                // SQL Server は、文が書いた行の制約を確かめてから、AFTER トリガーを動かす。トリガーは、制約に反する行を後から直せない。
                void ValidateWritten(){
                    ValidateRows();
                    foreignKeys?.ValidateWritten();
                }
                void ValidateRows(){
                    if(session.ConstraintStatementDepth==1&&session.Transaction?.Manager is{TypedDdlEnabled:true} constraints){constraints.ValidateConstraints(session,current.Name);}
                }
                QueryResult Finish(int written,SqlCommandKind command){
                    ValidateRows();
                    foreignKeys?.Validate();
                    if(implicitTransaction){if(demandMutation is not null){session.CancellationToken.ThrowIfCancellationRequested();}current.Adapter.CommitTransaction(session);}
                    return demandMutation is null?QueryResult.NonQuery(written):QueryResult.NonQuery(written,command);
                }
            }catch(Exception error){
                if(!triggersRunning){session.LastIdentity=numbers.Last;numbers.Scope.Value=numbers.Value;}
                // 行を選ぶ式や値の式が開いた読み取りを、取り消しの前に閉じる。
                releaseReads?.Invoke();
                if(triggerStatement is {IsRollbackOnly:true}&&session.IsInTransaction){
                    var canCallProcedures=demandMutation is null||triggerProcedureCatalog is not null;
                    var information=new List<string>();
                    var ranProcedure=false;
                    try{
                        RunTriggerErrorProcedures(afterRollback:false);
                    }finally{
                        current.Adapter.RollbackTransaction(session);
                        session.LastTransactionOperation=10;
                        session.DiscardForeignKeyChecks();
                    }
                    var interruptedDepth=session.ConstraintStatementDepth;
                    session.ConstraintStatementDepth=0;
                    try{RunTriggerErrorProcedures(afterRollback:true);}
                    finally{session.ConstraintStatementDepth=interruptedDepth;}
                    if(ranProcedure){throw new SqlQueryException("The transaction ended in the trigger. The batch has been aborted.",3609){TriggerInformation=information};}

                    void RunTriggerErrorProcedures(bool afterRollback){
                        if(!canCallProcedures||error is UnauthorizedAccessException or global::Seamless.Security.AuthorizationException
                            or HttpSessionException or SqlQueryException{Number:229}){return;}
                        foreach(var call in triggerStatement.ErrorProcedures.Where(call=>call.AfterRollback==afterRollback)){
                            ranProcedure|=this.ExecuteTriggerErrorProcedure(current.Name,call,session,triggerProcedureCatalog,information);
                        }
                    }
                }else if(error is SqlQueryException{TriggerRollbackNotice:not null}&&session.IsInTransaction){
                    current.Adapter.RollbackTransaction(session);
                    session.LastTransactionOperation=10;
                }else if(implicitTransaction&&session.IsInTransaction){current.Adapter.RollbackTransaction(session);}
                else if(session.IsInTransaction&&current.Adapter is InProcessDatabaseAdapter failed){
                    if(session.XactAbort&&(executing||error is OperationCanceledException||error is SqlQueryException{Number:1222})){
                        if(session.TryCatchDepth>0){if(statementSavepoint is not null&&session.TransactionState>0){session.RollbackToSavepoint(statementSavepoint);}failed.MarkTransactionFailed(session);}else{current.Adapter.RollbackTransaction(session);session.LastTransactionOperation=10;}
                    }else if(statementSavepoint is not null&&session.TransactionState>0){
                        try{session.RollbackToSavepoint(statementSavepoint);}catch{failed.MarkTransactionFailed(session);throw;}
                    }
                }
                if(error is TableCheckException check){throw new SqlQueryException(check.Message,547);}
                throw;
            }finally{
                if(statementSavepoint is not null&&session.IsInTransaction){
                    try{session.ReleaseSavepoint(statementSavepoint);}catch{if(current.Adapter is InProcessDatabaseAdapter failed){failed.MarkTransactionFailed(session);}throw;}
                }
            }
            }finally{session.ConstraintUpdate=previousConstraintUpdate;session.ConstraintStatementDepth--;}

    }

    private bool ExecuteTriggerErrorProcedure(string database,SqlServer.SqlServerImportedAfterTriggers.ErrorProcedure call,
        SessionContext session,HttpAuthorizedSqlCatalog? catalog,List<string> information){
        var name=new SqlObjectName(database,call.Routine.Schema!,call.Routine.Name);
        var error=call.Error as SqlQueryException??new SqlQueryException(call.Error.Message,call.Error is TableCheckException?547:50000);
        var line=call.Error.Data[SqlServer.SqlServerTriggerProgram.TriggerFailureLine] as int? ?? error.Line;
        var trigger=call.Error.Data[SqlServer.SqlServerTriggerProgram.TriggerFailureName] as string;
        // 計画のエラー行は生成された SELECT 内の位置なので、元のトリガーの行で置き換える。
        if(this.ExecuteImportedErrorProcedure(name,error,trigger,line,call.Error is TableCheckException?0:1,session,catalog,information)){
            return true;
        }
        call.Error.Data["Imported trigger procedure "+name.Schema+"."+name.Name]="省略可能な引数を持つ実行可能な取り込み手続きがありません。";
        return false;
    }

    private bool ExecuteImportedErrorProcedure(SqlObjectName name,SqlQueryException error,string? source,int line,int state,
        SessionContext session,HttpAuthorizedSqlCatalog? catalog,List<string> information){
        var registered=this.registry.Resolve(name.Database).Routines.FirstOrDefault(routine=>routine.Catalog?.Kind==RoutineKind.StoredProcedure
            &&routine.Schema.Equals(name.Schema,StringComparison.OrdinalIgnoreCase)&&routine.Name.Equals(name.Name,StringComparison.OrdinalIgnoreCase));
        if(registered?.Author is not{IsImported:true} procedure||registered.Catalog is not{ResultSetCount:0} definition
            ||procedure.Parameters(definition).Any(static parameter=>!parameter.HasDefault)){
            return false;
        }
        using var caught=session.EnterProcedureCatch(new(error.Message,error.Number,line),source,line,state);
        if(session.ImportedProcedureDepth>=32){throw new SqlQueryException("The procedure nesting limit was exceeded.",217);}
        session.ImportedProcedureDepth++;
        try{
            var results=this.ExecuteAuthorProcedure(name,procedure,registered,session,catalog,
                static (parameters,_)=>parameters.ToDictionary(static parameter=>parameter.Name,static parameter=>parameter.DefaultValue,StringComparer.OrdinalIgnoreCase),null,null);
            foreach(var result in results){if(result.Information is{} notice){information.Add(notice);}}
        }finally{session.ImportedProcedureDepth--;}
        return true;
    }
    private static TableReference? MutationTarget(TSqlStatement statement)=>statement switch{InsertStatement insert=>insert.InsertSpecification.Target,UpdateStatement update=>update.UpdateSpecification.Target,DeleteStatement delete=>delete.DeleteSpecification.Target,_=>null};
    private DatabaseRegistration ResolveDmlTarget(TSqlStatement statement,DatabaseRegistration current){
        if(MutationTarget(statement) is NamedTableReference named){
            if(named.SchemaObject.ServerIdentifier is not null){throw new SqlQueryException("Remote-server writes are not supported.",40515);}
            if(named.SchemaObject.DatabaseIdentifier is{} database){return this.registry.Resolve(database.Value);}
        }
        return current;
    }
    private static string? TransactionName(IdentifierOrValueExpression? expression,IReadOnlyDictionary<string,object?>? values){
        if(expression is null){return null;}
        string? name;
        if(expression.ValueExpression is VariableReference variable){
            if(values is null||!values.TryGetValue(variable.Name,out var value)||value is not string text){throw new SqlQueryException("A transaction or savepoint name must be a character value.",155);}
            name=text;
        }else{name=expression.Value;}
        if(string.IsNullOrEmpty(name)){throw new SqlQueryException("A transaction or savepoint name is required.",102);}
        if(name.Length>32){return name[..32];}
        return name;
    }
    private DatabaseRegistration Resolve(SessionContext session)=>this.registry.Resolve(session.DatabaseName);
    private void EnsureWritable(DatabaseRegistration database){if(database.IsReadOnly){throw new SqlQueryException($"Database '{database.Name}' is read only.",3906);}}
    private QueryResult DatabaseList(){
        var rows=new List<object?[]>{new object?[]{"master",1,"Japanese_CI_AS",(byte)0,"ONLINE",SqlServerVersion.CompatibilityLevel,false,(byte)0,"MULTI_USER",true,(byte)1,"FULL"}};
        var id=5;
        foreach(var db in this.registry.Databases){rows.Add([db.Name,id++,"Japanese_CI_AS",(byte)0,"ONLINE",SqlServerVersion.CompatibilityLevel,db.IsReadOnly,(byte)0,"MULTI_USER",true,(byte)1,"FULL"]);}
        var reference=this.registry.Databases.First();
        if(!SystemCatalogEmulator.TryEmulate("SELECT * FROM sys.databases",reference.Adapter,out var shape)){throw new InvalidOperationException("System catalog shape is unavailable.");}
        return new(shape.Columns,rows,rows.Count);
    }
    private static bool TryDatabaseName(string sql,SessionContext session,out QueryResult result){
        if(string.Equals(sql.Trim().TrimEnd(';').Trim(),"SELECT DB_NAME()",StringComparison.OrdinalIgnoreCase)){
            result=new([new ColumnMetadata("",typeof(string),"nvarchar",false,false,0)],[new object?[]{session.DatabaseName}],1);return true;
        }
        result=QueryResult.Empty;return false;
    }
    private static bool HasRelationalCatalog(TSqlStatement statement){var visitor=new RelationalCatalogVisitor();statement.Accept(visitor);return visitor.Found;}
    private sealed class RelationalCatalogVisitor:TSqlFragmentVisitor{
        public bool Found{get;private set;}
        public override void ExplicitVisit(NamedTableReference node){
            if(string.Equals(node.SchemaObject.SchemaIdentifier?.Value,"sys",StringComparison.OrdinalIgnoreCase)&&node.SchemaObject.BaseIdentifier.Value.ToLowerInvariant() is "schemas" or "tables" or "views" or "objects" or "columns" or "types" or "indexes" or "index_columns" or "procedures" or "sql_modules" or "parameters" or "all_objects" or "all_views" or "all_columns" or "all_sql_modules" or "system_sql_modules" or "extended_properties" or "data_spaces" or "identity_columns" or "computed_columns" or "check_constraints" or "default_constraints" or "key_constraints" or "foreign_keys" or "foreign_key_columns"){this.Found=true;}
        }

    }
    private static bool HasDatabaseCatalog(TSqlStatement statement){var visitor=new DatabaseCatalogVisitor();statement.Accept(visitor);return visitor.Found;}
    private sealed class DatabaseCatalogVisitor:TSqlFragmentVisitor{public bool Found{get;private set;}public override void ExplicitVisit(NamedTableReference node){if(string.Equals(node.SchemaObject.SchemaIdentifier?.Value,"sys",StringComparison.OrdinalIgnoreCase)&&string.Equals(node.SchemaObject.BaseIdentifier.Value,"databases",StringComparison.OrdinalIgnoreCase)){this.Found=true;}}}
    private static bool IsSystemQuery(TSqlStatement statement){var visitor=new SystemVisitor();statement.Accept(visitor);return visitor.Found;}
    private static DatabaseRegistry CreateRegistry(IDatabaseAdapter adapter,SqlSchemaResolution resolution){var registry=new DatabaseRegistry(){SchemaResolution=resolution};registry.Register(adapter.DatabaseName,adapter);return registry;}
    private sealed class SystemVisitor:TSqlFragmentVisitor{
        public bool Found{get;private set;}
        public override void ExplicitVisit(NamedTableReference node){
            if(string.Equals(node.SchemaObject.SchemaIdentifier?.Value,"sys",StringComparison.OrdinalIgnoreCase)||node.SchemaObject.BaseIdentifier.Value.StartsWith("#",StringComparison.Ordinal)){this.Found=true;}
        }
        public override void ExplicitVisit(FunctionCall node){
            if(node.FunctionName.Value.ToUpperInvariant() is "SERVERPROPERTY" or "CONNECTIONPROPERTY" or "DATABASEPROPERTYEX" or "SUSER_SNAME" or "SUSER_SID"){this.Found=true;}
            base.ExplicitVisit(node);
        }
    }
}
