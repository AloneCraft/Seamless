using System.Globalization;
using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;

namespace Seamless.Database.Gateway.Sql;

public sealed partial class SqlExecutionEngine{

    /// <summary>選択中のDBで、ネイティブの呼び出し元からSQL文を順に実行する。</summary>
    /// <remarks>次の結果に進む前に、現在の結果の行を読み終える。</remarks>
    public IEnumerable<QueryResult> Exec(string sql,SessionContext session,IReadOnlyList<SqlParameter>? parameters=null,
        IReadOnlyDictionary<string,object?>? values=null,SqlDialect? dialect=null){
        return this.Exec(sql,session,parameters,values,dialect,null);
    }
    internal 整数グループ集計校正? LocalGroupCalibration{get;init;}
    internal bool DiagnoseLocalGroupBy{get;init;}
    internal IEnumerable<QueryResult> Exec(string sql,SessionContext session,IReadOnlyList<SqlParameter>? parameters,
        IReadOnlyDictionary<string,object?>? values,SqlDialect? dialect,Action<bool>? authorizeStatement){
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        ArgumentNullException.ThrowIfNull(session);
        if(sql.Length>1048576){throw new SqlQueryException("SQL text exceeds the query limit.",103);}
        if(sql.Contains('\0')){throw new SqlQueryException("Exec SQL text contains a NUL character.",102);}
        var selected=dialect??session.Run(()=>this.Resolve(session).SqlOrigin?.Dialect??SqlDialect.SqlServer);
        if(selected!=SqlDialect.SqlServer){
            return this.RunDialectExec(sql,session,parameters,values,selected,authorizeStatement);
        }
        var parser=new TSql170Parser(true);
        var parsed=ScriptDomQuerySyntax.Parse(parser,sql,out var errors) as TSqlScript;
        var error=errors.OrderBy(item=>item.Offset).FirstOrDefault();
        if(error is not null){
            // ScriptDom can discard all statements when a later token is malformed.
            var errorOffset=Math.Clamp(error.Offset,0,sql.Length);
            var tokens=parser.GetTokenStream(new StringReader(sql[..errorOffset]),out _);
            var prefix=ConfirmedStatementEnd(tokens,errorOffset);
            if(prefix>0){
                parsed=ScriptDomQuerySyntax.Parse(parser,sql[..prefix],out var prefixErrors) as TSqlScript;
                error=prefixErrors.OrderBy(item=>item.Offset).FirstOrDefault()??error;
            }
        }
        if(parsed is null){
            throw new SqlQueryException($"Exec {selected} statement 1 (parse): {error?.Message??"The batch is unavailable."}",102,error?.Line??1);
        }
        return this.RunExec(parsed,sql,session,parameters,values,error,authorizeStatement);
    }

    private IEnumerable<QueryResult> RunDialectExec(string sql,SessionContext session,IReadOnlyList<SqlParameter>? parameters,
        IReadOnlyDictionary<string,object?>? values,SqlDialect dialect,Action<bool>? authorizeStatement){
        var statements=SqlParserCsAdapter.ReadExecStatements(sql,dialect);
        var database=session.Run(()=>this.Resolve(session));
        var (catalog,engine)=this.OpenExecCatalog(database);
        var number=0;
        foreach(var (kind,line,map) in statements){
            var statementNumber=++number;
            QueryResult result;
            try{
                var statement=map();
                session.CancellationToken.ThrowIfCancellationRequested();
                authorizeStatement?.Invoke(statement is SqlMutationSyntax);
                result=session.Run(()=>{
                    using var binding=DatabaseRegistry.EnterSqlSession(session);
                    var current=this.ResolveExecDatabase(session,catalog);
                    if(statement is SqlMutationSyntax mutation){
                        return this.RunDialectMutation(mutation,sql,statementNumber,session,current,catalog,engine,dialect,parameters,values);
                    }
                    var select=(SqlSelectStatementSyntax)statement;
                    QueryResult Read(){
                        var plan=engine.PrepareExecSelect(sql,current.Name,dialect,parameters,select.Query,statementNumber);
                        return this.SelectResult(plan.Execute(values,this.QueryOptions(session)),session).WithGroupBy(plan.GroupByNodes.Select(node=>(node.Offset,node.Length)).ToArray());
                    }
                    if(this.registry.GatewayTransactions is{IsVersioned:true} manager&&session.SnapshotTransaction is null){
                        return manager.ExecuteReadStatement(session,Read);
                    }
                    return Read();
                });
            }catch(InvalidOperationException error){
                throw ExecError(dialect,kind,statementNumber,line,error);
            }
            var failed=false;
            yield return result.WithRows(ReadExecRows(result,error=>ExecError(dialect,kind,statementNumber,line,error),()=>failed=true));
            if(failed){yield break;}
        }
    }

    private QueryResult RunDialectMutation(SqlMutationSyntax mutation,string batch,int statementNumber,SessionContext session,
        DatabaseRegistration current,ExecDatabaseCatalog catalog,SqlQueryEngine engine,SqlDialect dialect,
        IReadOnlyList<SqlParameter>? parameters,IReadOnlyDictionary<string,object?>? values){
        if(mutation.Target.Parts.Count is <1 or >3){throw new SqlQueryException("Unsupported mutation target name.",40515);}
        if(mutation.Target.Parts.Count==3){catalog.Require(mutation.Target.Parts[0].Value);}
        if(parameters is{Count:>2100}){throw new SqlQueryException("SQL parameter count exceeds the query limit.",103);}
        var parameterNames=new Dictionary<string,string>(StringComparer.Ordinal);
        var inputs=new List<SqlParameter>();
        var arguments=new Dictionary<string,object?>(StringComparer.OrdinalIgnoreCase);
        foreach(var parameter in parameters??[]){
            if(!SqlQueryEngine.ValidParameterName(parameter.Name,dialect)){
                throw new SqlQueryException("Invalid SQL parameter name: "+parameter.Name,137);
            }
            var name="@exec_"+parameter.Name[1..];
            if(!parameterNames.TryAdd(parameter.Name,name)){throw new SqlQueryException("Duplicate SQL parameter: "+parameter.Name,137);}
            inputs.Add(parameter with{Name=name});
            if(values is not null&&values.TryGetValue(parameter.Name,out var value)){arguments.Add(name,value);}
        }
        var target=mutation.Target.Parts.Count==3
            ?Identifier(mutation.Target.Parts[0] with{Value=current.Name})+"."+string.Join(".",mutation.Target.Parts.Skip(1).Select(Identifier))
            :Name(mutation.Target);
        Func<SqlQueryPlan>? source=null;
        SqlCommandKind kind;
        string sql;
        switch(mutation){
            case SqlInsertSyntax insert:{
                kind=SqlCommandKind.Insert;
                var columns="";
                if(insert.Columns.Count!=0){columns=" ("+string.Join(", ",insert.Columns.Select(Identifier))+")";}
                var prefix="INSERT INTO "+target+columns+" ";
                if(insert.Select is{} select){
                    source=()=>engine.PrepareExecSelect(batch,current.Name,dialect,parameters,select,statementNumber);
                    sql=prefix+"SELECT 0"; // The owned SELECT supplies the rows inside the mutation transaction.
                }else{
                    sql=prefix+"VALUES "+string.Join(", ",insert.Rows.Select(row=>"("+string.Join(", ",row.Select(Expression))+")"));
                }
                break;
            }
            case SqlUpdateSyntax update:{
                kind=SqlCommandKind.Update;
                if(dialect==SqlDialect.MySql&&update.Assignments.Count>1){
                    var assigned=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach(var assignment in update.Assignments){
                        if(UsesAssignedColumn(assignment.Value,assigned)){
                            throw new SqlQueryException("Unsupported MySQL UPDATE assignment reads a column written by an earlier assignment.",40515);
                        }
                        assigned.Add(assignment.Column.Parts[^1].Value);
                    }
                }
                sql="UPDATE "+target+" SET "+string.Join(", ",update.Assignments.Select(item=>{
                    if(item.Column.Parts.Count!=1){throw new SqlQueryException("Unsupported qualified UPDATE assignment target.",40515);}
                    return Identifier(item.Column.Parts[0])+" = "+Expression(item.Value);
                }))+Where(update.Where);
                break;
            }
            case SqlDeleteSyntax delete:
                kind=SqlCommandKind.Delete;sql="DELETE FROM "+target+Where(delete.Where);break;
            default:throw new SqlQueryException("Unsupported mutation syntax.",40515);
        }
        var script=new TSql170Parser(true).Parse(new StringReader(sql),out var errors) as TSqlScript;
        if(errors.Count!=0||script is null){throw new SqlQueryException("Unsupported mutation syntax: "+(errors.FirstOrDefault()?.Message??mutation.Kind.ToString()),40515);}
        var statement=script.Batches.SelectMany(batch=>batch.Statements).Single();
        var result=this.ExecuteMutation(statement,sql,session,current,inputs,arguments,engine,prepareInsertSource:source,insertSourceValues:values,
            dmlCompilation:DmlCompilation.NativeExec);
        return QueryResult.NonQuery(result.RowsAffected,kind);

        string Where(SqlExpressionSyntax? where){
            if(where is null){return "";}
            return " WHERE "+Expression(where);
        }
        string Expression(SqlExpressionSyntax expression)=>expression switch{
            SqlColumnSyntax column=>Name(column.Name),
            SqlParameterSyntax parameter=>parameterNames.TryGetValue(parameter.Name,out var name)?name:
                throw new SqlQueryException("Parameter '"+parameter.Name+"' is undeclared.",137),
            SqlLiteralSyntax{Kind:SqlLiteralKind.Null}=>"NULL",
            SqlLiteralSyntax{Kind:SqlLiteralKind.String or SqlLiteralKind.NationalString} text=>"N'"+text.Text!.Replace("'","''",StringComparison.Ordinal)+"'",
            SqlLiteralSyntax{Kind:SqlLiteralKind.Integer or SqlLiteralKind.Decimal or SqlLiteralKind.Real} number=>number.Text!,
            SqlBinarySyntax binary=>"("+Expression(binary.Left)+" "+Binary(binary.Operator)+" "+Expression(binary.Right)+")",
            SqlUnarySyntax{Operator:SqlSyntaxUnaryOperator.Not} unary=>"(NOT "+Expression(unary.Value)+")",
            SqlUnarySyntax{Operator:SqlSyntaxUnaryOperator.Positive} unary=>"(+"+Expression(unary.Value)+")",
            SqlUnarySyntax{Operator:SqlSyntaxUnaryOperator.Negative} unary=>"(-"+Expression(unary.Value)+")",
            SqlIsNullSyntax{Negate:false} test=>"("+Expression(test.Value)+" IS NULL)",
            SqlIsNullSyntax test=>"("+Expression(test.Value)+" IS NOT NULL)",
            _=>throw new SqlQueryException("Unsupported mutation expression: "+expression.GetType().Name,40515)
        };
        string Binary(SqlSyntaxBinaryOperator op)=>op switch{
            SqlSyntaxBinaryOperator.Add=>"+",SqlSyntaxBinaryOperator.Subtract=>"-",
            SqlSyntaxBinaryOperator.Multiply=>"*",SqlSyntaxBinaryOperator.Modulo=>"%",
            SqlSyntaxBinaryOperator.Divide when dialect==SqlDialect.PostgreSql=>"/",
            SqlSyntaxBinaryOperator.Equal=>"=",SqlSyntaxBinaryOperator.NotEqual=>"<>",SqlSyntaxBinaryOperator.Greater=>">",
            SqlSyntaxBinaryOperator.Less=>"<",SqlSyntaxBinaryOperator.GreaterOrEqual=>">=",SqlSyntaxBinaryOperator.LessOrEqual=>"<=",
            SqlSyntaxBinaryOperator.And=>"AND",SqlSyntaxBinaryOperator.Or=>"OR",
            _=>throw new SqlQueryException("Unsupported mutation operator: "+op,40515)
        };
        static bool UsesAssignedColumn(SqlExpressionSyntax expression,HashSet<string> columns)=>expression switch{
            SqlColumnSyntax column=>columns.Contains(column.Name.Parts[^1].Value),
            SqlBinarySyntax binary=>UsesAssignedColumn(binary.Left,columns)||UsesAssignedColumn(binary.Right,columns),
            SqlUnarySyntax unary=>UsesAssignedColumn(unary.Value,columns),
            SqlIsNullSyntax test=>UsesAssignedColumn(test.Value,columns),
            _=>false
        };
        static string Name(SqlNameSyntax name)=>string.Join(".",name.Parts.Select(Identifier));
        static string Identifier(SqlIdentifierSyntax name)=>"["+name.Value.Replace("]","]]",StringComparison.Ordinal)+"]";
    }

    private IEnumerable<QueryResult> RunExec(TSqlScript script,string sql,SessionContext session,
        IReadOnlyList<SqlParameter>? parameters,IReadOnlyDictionary<string,object?>? values,ParseError? parseError,Action<bool>? authorizeStatement){
        var database=session.Run(()=>this.Resolve(session));
        var (catalog,engine)=this.OpenExecCatalog(database);
        var number=0;
        var confirmedEnd=parseError is null?sql.Length:ConfirmedStatementEnd(script.ScriptTokenStream??[],parseError.Offset);
        foreach(var batch in script.Batches){
            foreach(var statement in batch.Statements){
                if(statement.StartOffset+statement.FragmentLength>confirmedEnd){break;}
                number++;
                var statementNumber=number;
                session.CancellationToken.ThrowIfCancellationRequested();
                var transactionKind=authorizeStatement is null?null:statement switch{
                    BeginTransactionStatement=>(SqlCommandKind?)SqlCommandKind.BeginTransaction,
                    CommitTransactionStatement=>SqlCommandKind.CommitTransaction,
                    RollbackTransactionStatement=>SqlCommandKind.RollbackTransaction,
                    SaveTransactionStatement=>SqlCommandKind.Other,
                    _=>null
                };
                if(transactionKind is not null||statement is SelectStatement or InsertStatement or UpdateStatement or DeleteStatement){
                    authorizeStatement?.Invoke(statement is not SelectStatement);
                }
                QueryResult result;
                try{
                    result=session.Run(()=>{
                        using var binding=DatabaseRegistry.EnterSqlSession(session);
                        var current=this.ResolveExecDatabase(session,catalog);
                        if(transactionKind is{} command){
                            var transactionResult=this.ExecuteCore(statement,sql.Substring(statement.StartOffset,statement.FragmentLength),session,parameters,values);
                            return QueryResult.NonQuery(transactionResult.RowsAffected,command);
                        }
                        if(statement is not(SelectStatement or InsertStatement or UpdateStatement or DeleteStatement)){
                            throw new SqlQueryException("Unsupported syntax: "+statement.GetType().Name+".",40515);
                        }
                        var text=sql.Substring(statement.StartOffset,statement.FragmentLength);
                        var names=new ExecNameVisitor(catalog.Database,catalog.SourceDatabase,catalog);
                        statement.Accept(names);
                        if(statement is not SelectStatement){
                            Func<SqlQueryPlan>? prepareSource=null;
                            if(statement is InsertStatement{InsertSpecification.InsertSource:SelectInsertSource insert}){
                                var source=insert.Select;
                                var sourceSql=sql.Substring(source.StartOffset,source.FragmentLength);
                                prepareSource=()=>engine.PrepareExecCSharp(new SelectStatement{QueryExpression=source},sourceSql,current.Name,parameters);
                            }
                            var mutation=statement;
                            if(names.HasAliases){
                                text=names.Rewrite(text,statement.StartOffset);
                                var parser=new TSql170Parser(true);
                                var rewritten=parser.Parse(new StringReader(text),out var errors) as TSqlScript;
                                if(errors.Count!=0||rewritten is null){throw new SqlQueryException("Exec could not bind the imported database name.",102);}
                                mutation=rewritten.Batches.SelectMany(batch=>batch.Statements).Single();
                            }
                            var result=this.ExecuteMutation(mutation,text,session,current,parameters,values,engine,
                                prepareInsertSource:prepareSource,insertSourceValues:values,dmlCompilation:DmlCompilation.NativeExec);
                            var kind=statement switch{InsertStatement=>SqlCommandKind.Insert,UpdateStatement=>SqlCommandKind.Update,_=>SqlCommandKind.Delete};
                            return QueryResult.NonQuery(result.RowsAffected,kind);
                        }
                        QueryResult Read(){
                            var plan=engine.PrepareExecCSharp(statement,text,current.Name,parameters);
                            return this.SelectResult(plan.Execute(values,this.QueryOptions(session)),session).WithGroupBy(plan.GroupByNodes.Select(node=>(node.Offset,node.Length)).ToArray());
                        }
                        if(this.registry.GatewayTransactions is{IsVersioned:true} manager&&session.SnapshotTransaction is null){
                            return manager.ExecuteReadStatement(session,Read);
                        }
                        return Read();
                    });
                }catch(InvalidOperationException error){
                    throw ExecError(SqlDialect.SqlServer,statement.GetType().Name,statementNumber,statement.StartLine,error);
                }
                var failed=false;
                yield return result.WithRows(ReadExecRows(result,error=>ExecError(SqlDialect.SqlServer,statement.GetType().Name,statementNumber,statement.StartLine,error),()=>failed=true));
                if(failed){yield break;}
            }
        }
        if(parseError is not null){
            throw new SqlQueryException($"Exec {SqlDialect.SqlServer} statement {number+1} (parse): {parseError.Message}",102,parseError.Line);
        }
    }

    private static int ConfirmedStatementEnd(IEnumerable<TSqlParserToken> tokens,int errorOffset)=>tokens
        .Where(token=>token.Offset<errorOffset&&token.TokenType is TSqlTokenType.Semicolon or TSqlTokenType.Go)
        .Select(token=>token.Offset+token.Text.Length).LastOrDefault();

    private (ExecDatabaseCatalog,SqlQueryEngine) OpenExecCatalog(DatabaseRegistration database){
        var id=(database.Adapter as InProcessDatabaseAdapter)?.Database.Options.GatewayProfile?.DatabaseId;
        var origin=database.SqlOrigin?.Database;
        var catalog=new ExecDatabaseCatalog(this.registry,database.Name,id,origin);
        var engine=new SqlQueryEngine(catalog,cacheCapacity:0){DiagnoseGroupBy=this.DiagnoseLocalGroupBy,整数グループ集計の校正=this.LocalGroupCalibration};
        return (catalog,engine);
    }

    private DatabaseRegistration ResolveExecDatabase(SessionContext session,ExecDatabaseCatalog catalog){
        var current=this.Resolve(session);
        var id=(current.Adapter as InProcessDatabaseAdapter)?.Database.Options.GatewayProfile?.DatabaseId;
        if(!current.Name.Equals(catalog.Database,StringComparison.OrdinalIgnoreCase)||id!=catalog.DatabaseId){
            throw new SqlQueryException("Exec cannot switch the selected database during a batch.",40515);
        }
        RequireExecTransaction(session,current);
        return current;
    }

    private static void RequireExecTransaction(SessionContext session,DatabaseRegistration current){
        if(session.Transaction?.Participants is{Count:>0} participants
            &&current.Adapter is InProcessDatabaseAdapter adapter
            &&adapter.Database.Options.GatewayProfile is{} profile
            &&participants.Keys.Any(id=>id!=profile.DatabaseId)){
            throw new SqlQueryException("Exec requires an outer transaction that uses only the selected database.",40515);
        }
    }

    private static IEnumerable<object?[]> ReadExecRows(QueryResult result,Func<InvalidOperationException,SqlQueryException> annotate,Action interrupted){
        using var rows=result.Rows.GetEnumerator();
        var complete=false;
        try{
            while(true){
                bool next;
                try{next=rows.MoveNext();}
                catch(InvalidOperationException error){throw annotate(error);}
                if(!next){complete=true;yield break;}
                yield return rows.Current;
            }
        }finally{
            if(!complete){interrupted();}
        }
    }

    private static SqlQueryException ExecError(SqlDialect dialect,string kind,int number,int line,InvalidOperationException error){
        var sqlError=error as SqlQueryException;
        return new($"Exec {dialect} statement {number} ({kind}): {error.Message}",sqlError?.Number??50000,line+Math.Max(1,sqlError?.Line??1)-1){
            TriggerInformation=sqlError?.TriggerInformation,
            TriggerReportedError=sqlError?.TriggerReportedError,
            TriggerRollbackNotice=sqlError?.TriggerRollbackNotice
        };
    }

    internal static string ResolveImportedSqlNames(string sql,string database,ImportedSqlOrigin? origin){
        if(origin is not{Dialect:SqlDialect.SqlServer}||origin.Database.Equals(database,StringComparison.OrdinalIgnoreCase)){return sql;}
        var script=new TSql170Parser(true).Parse(new StringReader(sql),out var errors);
        if(errors.Count!=0){return sql;}
        var names=new ExecNameVisitor(database,origin.Database);
        script.Accept(names);
        return names.Rewrite(sql,0);
    }

    private sealed class ExecNameVisitor(string database,string? sourceDatabase,ExecDatabaseCatalog? catalog=null):TSqlFragmentVisitor{
        private readonly List<Identifier> aliases=[];
        internal bool HasAliases=>this.aliases.Count!=0;
        public override void ExplicitVisit(SchemaObjectName node){
            if(catalog is not null&&node.ServerIdentifier is not null){throw new SqlQueryException("Exec cannot reference another server.",40515);}
            if(node.ServerIdentifier is null&&node.DatabaseIdentifier is{} identifier){
                catalog?.Require(identifier.Value);
                if(identifier.Value.Equals(sourceDatabase,StringComparison.OrdinalIgnoreCase)
                    &&!identifier.Value.Equals(database,StringComparison.OrdinalIgnoreCase)){this.aliases.Add(identifier);}
            }
            base.ExplicitVisit(node);
        }
        internal string Rewrite(string sql,int offset){
            if(this.aliases.Count==0){return sql;}
            var text=new StringBuilder(sql);
            foreach(var identifier in this.aliases.DistinctBy(name=>name.StartOffset).OrderByDescending(name=>name.StartOffset)){
                text.Remove(identifier.StartOffset-offset,identifier.FragmentLength);
                text.Insert(identifier.StartOffset-offset,"["+database.Replace("]","]]",StringComparison.Ordinal)+"]");
            }
            return text.ToString();
        }
    }

    private sealed class ExecDatabaseCatalog(DatabaseRegistry registry,string database,int? databaseId,string? sourceDatabase):ISqlCatalog{
        private readonly ISqlCatalog source=registry;
        internal string Database=>database;
        internal int? DatabaseId=>databaseId;
        internal string? SourceDatabase=>sourceDatabase;
        public long Generation=>registry.Generation;
        public bool CanCachePlans=>registry.CanCachePlans;
        public SqlSchemaResolution SchemaResolution=>registry.SchemaResolution;
        internal void Require(string name){
            if(!name.Equals(database,StringComparison.OrdinalIgnoreCase)&&!name.Equals(sourceDatabase,StringComparison.OrdinalIgnoreCase)){
                throw new SqlQueryException($"Exec cannot reference database '{name}' from '{database}'.",40515);
            }
        }
        public long GetGeneration(string name){this.Require(name);return registry.GetGeneration(database);}
        public string? GetDatabaseCollation(string name){this.Require(name);return registry.GetDatabaseCollation(database);}
        private SqlObjectName Resolve(SqlObjectName name){this.Require(name.Database);return name with{Database=database};}
        public SqlTable? FindTable(SqlObjectName name)=>registry.FindTable(this.Resolve(name));
        public SqlRoutine? FindRoutine(SqlObjectName name)=>registry.FindRoutine(this.Resolve(name));
        SqlNativeTableRoutine? ISqlCatalog.FindTableRoutine(SqlObjectName name)=>this.source.FindTableRoutine(this.Resolve(name));
        public IDisposable? EnterDefinition(SqlObjectName name,SqlDefinitionKind kind)=>this.source.EnterDefinition(this.Resolve(name),kind);
        public IDisposable? AcquireRead(IReadOnlyCollection<string> names,CancellationToken cancellationToken=default){
            foreach(var name in names){this.Require(name);}
            return this.source.AcquireRead(names.Count==0?names:[database],cancellationToken);
        }
        public void TrackPlan(SqlQueryPlan plan)=>registry.TrackPlan(plan);
    }
}
