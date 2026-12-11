using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Query;

namespace Seamless.Database.Gateway.Sql;

internal static class SqlServerSessionSettings{
    internal const SetOptions ExecutionOptions=SetOptions.XactAbort|SetOptions.ArithAbort;

    internal static bool TryExecute(TSqlStatement statement,SessionContext session,out QueryResult result){
        result=QueryResult.Empty;
        if(statement is PredicateSetStatement predicate){
            var executionOptions=predicate.Options&ExecutionOptions;
            if((executionOptions&SetOptions.XactAbort)!=0){session.XactAbort=predicate.IsOn;}
            if((executionOptions&SetOptions.ArithAbort)!=0){session.ArithAbort=predicate.IsOn;}
            if(executionOptions!=0){return true;}
        }
        if(statement is SetTextSizeStatement textSize){
            if(textSize.TextSize is IntegerLiteral{Value:"2147483647"}){return true;}
            throw new SqlQueryException("SET TEXTSIZE supports only the unlimited profile value 2147483647. Values that would truncate results are not supported.",40515);
        }
        if(statement is SetCommandStatement{Commands.Count:1} defaults&&defaults.Commands[0] is GeneralSetCommand defaultCommand){
            if(defaultCommand.CommandType==GeneralSetCommandType.QueryGovernorCostLimit&&defaultCommand.Parameter is IntegerLiteral{Value:"0"}){return true;}
            if(defaultCommand.CommandType==GeneralSetCommandType.DeadlockPriority&&(defaultCommand.Parameter is IntegerLiteral{Value:"0"}||defaultCommand.Parameter is IdentifierLiteral priority&&priority.Value.Equals("NORMAL",StringComparison.OrdinalIgnoreCase))){return true;}
        }
        if(statement is SetCommandStatement{Commands.Count:1} settings&&settings.Commands[0] is GeneralSetCommand{CommandType:GeneralSetCommandType.LockTimeout} command){
            var value=-2;
            if(command.Parameter is IntegerLiteral literal&&int.TryParse(literal.Value,global::System.Globalization.NumberStyles.None,global::System.Globalization.CultureInfo.InvariantCulture,out var number)){value=number;}
            else if(command.Parameter is UnaryExpression{UnaryExpressionType:UnaryExpressionType.Negative,Expression:IntegerLiteral{Value:"1"}}){value=-1;}
            if(value!=-1&&value<=0){throw new SqlQueryException("SET LOCK_TIMEOUT supports -1 or a positive Int32 integer literal. Immediate acquisition (0) and expressions are not supported.",40515);}
            session.LockTimeoutMilliseconds=value;return true;
        }
        return TryRead(statement,session,out result);
    }
    internal static bool TryRead(TSqlStatement statement,SessionContext session,out QueryResult result,IReadOnlyDictionary<string,object?>? values=null,bool metadataOnly=false,
        Func<string>? databaseUser=null,Func<string?,int?>? databaseRole=null){
        result=QueryResult.Empty;
        if(statement is SelectStatement{Into:null,WithCtesAndXmlNamespaces:null,ComputeClauses.Count:0,OptimizerHints.Count:0,QueryExpression:QuerySpecification{SelectElements.Count:1,FromClause:null,WhereClause:null,GroupByClause:null,HavingClause:null,WindowClause:null,TopRowFilter:null,OrderByClause:null,OffsetClause:null,ForClause:null,UniqueRowFilter:UniqueRowFilter.NotSpecified} query}&&query.SelectElements[0] is SelectScalarExpression selected){
            var name=selected.ColumnName?.Value??"";
            if(databaseUser is not null&&selected.Expression is FunctionCall{CallTarget:null,OverClause:null,WithinGroupClause:null,
                UniqueRowFilter:UniqueRowFilter.NotSpecified,Parameters.Count:0} user
                &&user.FunctionName.Value.Equals("USER_NAME",StringComparison.OrdinalIgnoreCase)){
                result=new([new ColumnMetadata(name,typeof(string),"nvarchar",false,false,0,128)],metadataOnly?[]:[[databaseUser()]],metadataOnly?0:1);
                return true;
            }
            if(databaseRole is not null&&selected.Expression is FunctionCall{CallTarget:null,OverClause:null,WithinGroupClause:null,
                UniqueRowFilter:UniqueRowFilter.NotSpecified,Parameters:[StringLiteral or NullLiteral]} member
                &&(member.FunctionName.Value.Equals("IS_MEMBER",StringComparison.OrdinalIgnoreCase)||member.FunctionName.Value.Equals("IS_ROLEMEMBER",StringComparison.OrdinalIgnoreCase))){
                var role=(member.Parameters[0] as StringLiteral)?.Value;
                result=new([new ColumnMetadata(name,typeof(int),"int",true,false,0)],metadataOnly?[]:[[databaseRole(role)]],metadataOnly?0:1);
                return true;
            }
            if(selected.Expression is FunctionCall{CallTarget:null,OverClause:null,WithinGroupClause:null,
                UniqueRowFilter:UniqueRowFilter.NotSpecified,Parameters:[var argument]} function
                &&function.FunctionName.Value.Equals("SESSION_CONTEXT",StringComparison.OrdinalIgnoreCase)){
                var key=argument switch{
                    StringLiteral literal=>literal.Value,
                    NullLiteral=>null,
                    VariableReference reference when values?.TryGetValue(reference.Name,out var bound)==true=>bound,
                    VariableReference when metadataOnly=>null,
                    VariableReference=>throw new SqlQueryException("The session context key variable is undeclared.",137),
                    _=>throw new SqlQueryException("A session context key must be a string.",15666)
                };
                if(key is not(null or string)){throw new SqlQueryException("A session context key must be a string.",15666);}
                result=new([new ColumnMetadata(name,typeof(object),"sql_variant",true,false,0)],[[session.ReadSqlSessionValue((string?)key)]],1);
                return true;
            }
            if(selected.Expression is not GlobalVariableExpression variable){return false;}
            (string? Text,int Length) serverValue=variable.Name.ToUpperInvariant() switch{
                "@@VERSION"=>(SqlServerVersion.Banner,300),
                "@@SERVICENAME"=>(SqlServerVersion.ServiceName,128),
                _=>default
            };
            if(serverValue.Text is{} text){
                result=new([new ColumnMetadata(name,typeof(string),"nvarchar",false,false,0,serverValue.Length)],[[text]],1);
                return true;
            }
            int value;if(variable.Name.Equals("@@TRANCOUNT",StringComparison.OrdinalIgnoreCase)){value=session.TransactionCount;}else if(variable.Name.Equals("@@LOCK_TIMEOUT",StringComparison.OrdinalIgnoreCase)){value=session.LockTimeoutMilliseconds;}else if(variable.Name.Equals("@@TEXTSIZE",StringComparison.OrdinalIgnoreCase)){value=int.MaxValue;}else{return false;}
            result=new([new ColumnMetadata(name,typeof(int),"int",false,false,0)],[new object?[]{value}],1);return true;
        }
        return false;
    }
}
