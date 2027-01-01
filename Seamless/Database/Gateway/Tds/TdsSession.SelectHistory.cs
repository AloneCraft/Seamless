using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Authentication;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Authorization;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;
using Seamless.Management;
using Seamless.Security;

namespace Seamless.Database.Gateway.Tds;

public sealed partial class TdsSession{
    private List<SelectHistoryEntry>? selectHistory;

    private static bool IsDatabaseNameProbe(SelectStatement statement){
        // JDBC が接続先を確認するために送る形。列名を変えた DB_NAME() や条件付きの SELECT は通常の実行とする。
        return statement is {Into:null,On:null,WithCtesAndXmlNamespaces:null,ComputeClauses.Count:0,OptimizerHints.Count:0,
            QueryExpression:QuerySpecification{
                FromClause:null,WhereClause:null,GroupByClause:null,HavingClause:null,TopRowFilter:null,
                OrderByClause:null,OffsetClause:null,ForClause:null,WindowClause:null,UniqueRowFilter:UniqueRowFilter.NotSpecified,
                SelectElements:[SelectScalarExpression{Expression:FunctionCall{CallTarget:null,Parameters:[],JsonParameters:[],
                    OverClause:null,WithinGroupClause:null,UniqueRowFilter:UniqueRowFilter.NotSpecified} function,ColumnName.Value:{} alias}]
            }
        }&&function.FunctionName.Value.Equals("DB_NAME",StringComparison.OrdinalIgnoreCase)&&alias.Equals("a",StringComparison.OrdinalIgnoreCase);
    }

    private SelectHistoryEntry? StartSelectHistory(string? sql,int offset,int length,AuthorizationLease authorization,
        IReadOnlyList<SqlParameter>? parameters,IReadOnlyDictionary<string,object?>? values,bool metadata,string phase,string label="SELECT"){
        var registry=this.sqlEngine.Databases;
        if(this.selectHistory is {Count:>=8}||registry.GatewayTransactions is not{} owner){return null;}
        var name=this.sessionContext.DatabaseName;
        var database=registry.Databases.FirstOrDefault(entry=>entry.Name.Equals(name,StringComparison.OrdinalIgnoreCase));
        if(database?.Adapter is not InProcessDatabaseAdapter{Database.Options.GatewayProfile.DatabaseId:var databaseId}){return null;}
        var arguments=parameters?.Take(32).Select(parameter=>ReadSelectArgument(parameter,values)).ToArray()??[];
        var sqlText=sql is not null&&length<=4096?TdsRequestLog.Mask(sql.Substring(offset,length)):null;
        var entry=new SelectHistoryEntry(owner,databaseId,authorization.Audit.Subject,sqlText,metadata,phase,arguments,(parameters?.Count??0)-arguments.Length,label);
        (this.selectHistory??=[]).Add(entry);
        return entry;
    }

    private void StartMetadataHistory(string label,AuthorizationLease authorization){
        var sql=this.sessionContext.SqlRequestText;
        this.StartSelectHistory(sql,0,sql?.Length??0,authorization,null,null,true,"Execute",label);
    }

    private TSqlStatement ParseSelectHistoryStatement(string sql,AuthorizationLease authorization,
        IReadOnlyList<SqlParameter>? parameters=null,IReadOnlyDictionary<string,object?>? values=null){
        try{return SqlExecutionEngine.ParseAuthorizedStatement(sql);}
        catch(SqlQueryException error) when(error.Number==102){
            this.TraceSelectParseFailure(sql,authorization,parameters,values);
            throw;
        }
    }

    private void TraceSelectParseFailure(string sql,AuthorizationLease authorization,
        IReadOnlyList<SqlParameter>? parameters=null,IReadOnlyDictionary<string,object?>? values=null){
        if(sql.Length>1048576){return;}
        var tokens=new TSql170Parser(true).GetTokenStream(new StringReader(sql),out _);
        var first=tokens.FirstOrDefault(static token=>!string.IsNullOrWhiteSpace(token.Text)
            &&!token.Text.StartsWith("--",StringComparison.Ordinal)&&!token.Text.StartsWith("/*",StringComparison.Ordinal));
        if(first?.TokenType==TSqlTokenType.Select){
            this.StartSelectHistory(sql,0,sql.Length,authorization,parameters,values,false,"Parse");
        }
    }

    private void FinishSelectHistory(Exception? error){
        var entries=this.selectHistory;
        this.selectHistory=null;
        if(entries is null){return;}
        foreach(var entry in entries){entry.Record(error);}
    }

    private static SqlSelectArgument ReadSelectArgument(SqlParameter parameter,IReadOnlyDictionary<string,object?>? values){
        var type=TdsRequestLog.TypeText(parameter.Type);
        if(values is null||!values.TryGetValue(parameter.Name,out var value)){return new(parameter.Name,type,null,"Missing");}
        if(value is null or DBNull){return new(parameter.Name,type,null,"Null");}
        var text=value switch{
            string {Length:>1024} or byte[] {Length:>511}=>null,
            string sqlText=>sqlText,
            byte[] binary=>"0x"+Convert.ToHexString(binary),
            DateTime date=>date.ToString("O",CultureInfo.InvariantCulture),
            DateTimeOffset date=>date.ToString("O",CultureInfo.InvariantCulture),
            DateOnly date=>date.ToString("O",CultureInfo.InvariantCulture),
            TimeOnly time=>time.ToString("O",CultureInfo.InvariantCulture),
            IFormattable scalar=>scalar.ToString(null,CultureInfo.InvariantCulture),
            _=>value.ToString()
        };
        return text is {Length:<=1024}?new(parameter.Name,type,text,"Value"):new(parameter.Name,type,null,"Omitted");
    }

    private sealed class SelectHistoryEntry(GatewayTransactionManager owner,int databaseId,SecuritySubjectId subject,string? sql,
        bool metadata,string phase,SqlSelectArgument[] arguments,int omittedArguments,string label){
        private readonly Guid id=Guid.NewGuid();
        private readonly DateTimeOffset started=DateTimeOffset.UtcNow;
        private string phase=phase;
        private string? csharp;

        internal void Observe(string stage,string? source){
            this.phase=stage;
            this.csharp=source??this.csharp;
        }

        internal void Record(Exception? error){
            var cancelled=error is OperationCanceledException;
            (int? Number,int? Line,string? Message) sentError=error switch{
                null or OperationCanceledException or TdsPacketWriter.WriteAborted=>(null,null,null),
                AuthorizationException or OidcAuthenticationException=>(229,1,"Operation authorization is unavailable."),
                SqlAccessDeniedException=>(229,1,"The identity is not permitted to use this SQL target."),
                SqlQueryException sqlError=>(sqlError.Number,Math.Max(1,sqlError.Line),sqlError.Message),
                _=>(50000,1,error.Message)
            };
            var (number,line,message)=sentError;
            owner.RecordSqlProcedure(databaseId,subject,new(this.id,label,sql,this.started,
                error is null?"Succeeded":cancelled?"Cancelled":"Failed",number,[],0){
                Select=new(this.phase,this.csharp,line,message is {Length:<=4096}?TdsRequestLog.Mask(message):null,metadata,arguments,omittedArguments)
            });
        }
    }

    private sealed class SelectHistoryMetadata:TSqlFragmentVisitor{
        internal bool HasSystemTable{get;private set;}
        internal bool HasUserTable{get;private set;}

        public override void ExplicitVisit(NamedTableReference node){
            var schema=node.SchemaObject.SchemaIdentifier?.Value;
            if(schema is not null&&(schema.Equals("sys",StringComparison.OrdinalIgnoreCase)||SystemCatalogEmulator.IsMetadataSchema(schema))){
                this.HasSystemTable=true;
            }else{this.HasUserTable=true;}
            base.ExplicitVisit(node);
        }
    }
}
