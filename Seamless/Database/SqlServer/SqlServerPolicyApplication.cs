using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerPolicyApplication(string FunctionSchema,string FunctionName,SqlSecurityPolicy Policy){
    private const string Application="Application";
    private const string Procedure="Configuration_ApplyRowLevelSecurity";
    private const string Function="DetermineCustomerAccess";
    private const string PolicyName="FilterCustomersBySalesTerritoryRole";

    internal static SqlServerPolicyApplication? Read(RoutineCatalog routine,ProcedureStatementBody procedure,
        IList<TSqlStatement> statements,IEnumerable<RoutineCatalog> schemaRoutines){
        if(routine.SchemaName!=Application||routine.Name!=Procedure||procedure.Parameters.Count!=0
            ||ReadDynamicSql(statements) is not [var dropPolicy,var dropFunction,var createFunction,var createPolicy]){
            return null;
        }
        var sourceFunction=schemaRoutines.SingleOrDefault(static item=>item.SchemaName==Application&&item.Name==Function)?.Definition;
        if(sourceFunction is null||Parse(sourceFunction) is not CreateFunctionStatement function
            ||Parse(dropPolicy.Value) is not DropSecurityPolicyStatement{IsIfExists:true,Objects:[{Identifiers:[{Value:Application},{Value:PolicyName}]}]}
            ||Parse(dropFunction.Value) is not DropFunctionStatement{IsIfExists:true,Objects:[{Identifiers:[{Value:Application},{Value:Function}]}]}
            ||Parse(createFunction.Value) is not CreateFunctionStatement embeddedFunction
            ||!SqlServerTemporalChangeProgram.SameDefinition(embeddedFunction,function,null)
            ||Parse(createPolicy.Value) is not SecurityPolicyStatement embeddedPolicy
            ||Parse(CreatePolicy) is not SecurityPolicyStatement expectedPolicy
            ||!SqlServerTemporalChangeProgram.SameDefinition(embeddedPolicy,expectedPolicy,null)){
            return null;
        }
        var call=new SqlSecurityPredicateCall(Application,Function,["DeliveryCityID"]);
        var plan=new SqlServerPolicyApplication(Application,Function,new(Application,PolicyName,true,true,false,[
            new("Sales","Customers",call,false,null),new("Sales","Customers",call,true,"AFTER UPDATE")
        ]));
        if(Parse(plan.ToSql(Application,Procedure,sourceFunction)) is not ProcedureStatementBody rebuilt
            ||rebuilt.StatementList.Statements is not [BeginEndBlockStatement rebuiltBlock]
            ||procedure.StatementList.Statements is not [BeginEndBlockStatement originalBlock]
            ||ReadDynamicSql(rebuiltBlock.StatementList.Statements) is not{} sql){
            return null;
        }
        StringLiteral[] original=[dropPolicy,dropFunction,createFunction,createPolicy];
        var oldValues=original.Select(static literal=>literal.Value).ToArray();
        try{
            for(var index=0;index<original.Length;index++){original[index].Value=sql[index].Value;}
            return SqlServerTemporalChangeProgram.SameDefinition(originalBlock,rebuiltBlock,null)?plan:null;
        }finally{
            for(var index=0;index<original.Length;index++){original[index].Value=oldValues[index];}
        }
    }

    private static StringLiteral[]? ReadDynamicSql(IList<TSqlStatement> statements)=>statements is [
        PredicateSetStatement,PredicateSetStatement,DeclareVariableStatement,
        TryCatchStatement{TryStatements.Statements:[
            SetVariableStatement{Expression:StringLiteral dropPolicy},ExecuteStatement,
            SetVariableStatement{Expression:StringLiteral dropFunction},ExecuteStatement,
            SetVariableStatement{Expression:StringLiteral createFunction},ExecuteStatement,
            SetVariableStatement{Expression:StringLiteral createPolicy},ExecuteStatement,PrintStatement
        ]}
    ]?[dropPolicy,dropFunction,createFunction,createPolicy]:null;

    private static TSqlStatement? Parse(string sql){
        using var reader=new StringReader(sql);
        var fragment=new TSql180Parser(true).Parse(reader,out var errors);
        return errors.Count==0&&fragment is TSqlScript{Batches:[{Statements:[var statement]}]}?statement:null;
    }

    private const string CreatePolicy="""
        CREATE SECURITY POLICY [Application].FilterCustomersBySalesTerritoryRole
        ADD FILTER PREDICATE [Application].DetermineCustomerAccess(DeliveryCityID) ON Sales.Customers,
        ADD BLOCK PREDICATE [Application].DetermineCustomerAccess(DeliveryCityID) ON Sales.Customers AFTER UPDATE;
        """;

    internal string ToSql(string schema,string procedure,string functionSql){
        if(schema!=Application||procedure!=Procedure||this.FunctionSchema!=Application||this.FunctionName!=Function
            ||this.Policy is not{Schema:Application,Name:PolicyName,IsEnabled:true,IsSchemaBound:true,NotForReplication:false,
                Predicates:[
                    {Schema:"Sales",Table:"Customers",BlocksWrite:false,Operation:null,Call:{Schema:Application,Function:Function,Columns:["DeliveryCityID"]}},
                    {Schema:"Sales",Table:"Customers",BlocksWrite:true,Operation:"AFTER UPDATE",Call:{Schema:Application,Function:Function,Columns:["DeliveryCityID"]}}
                ]}
            ||Parse(functionSql) is not CreateFunctionStatement{Name.Identifiers:[{Value:Application},{Value:Function}]}){
            throw new NotSupportedException("作成手続きの行レベルセキュリティ定義または判定関数が不正です。");
        }
        static string Literal(string sql)=>"N'"+sql.Replace("'","''",StringComparison.Ordinal)+"'";
        return $"""
            CREATE PROCEDURE [Application].[Configuration_ApplyRowLevelSecurity] WITH EXECUTE AS OWNER AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                DECLARE @SQL nvarchar(max);
                BEGIN TRY;
                    SET @SQL = {Literal("DROP SECURITY POLICY IF EXISTS [Application].[FilterCustomersBySalesTerritoryRole];")};
                    EXECUTE (@SQL);
                    SET @SQL = {Literal("DROP FUNCTION IF EXISTS [Application].[DetermineCustomerAccess];")};
                    EXECUTE (@SQL);
                    SET @SQL = {Literal(functionSql)};
                    EXECUTE (@SQL);
                    SET @SQL = {Literal(SqlServerSchemaScript.SecurityPolicy(this.Policy))};
                    EXECUTE (@SQL);
                    PRINT N'Successfully applied row level security';
                END TRY
                BEGIN CATCH
                    PRINT N'Unable to apply row level security';
                    PRINT ERROR_MESSAGE();
                    THROW 51000, N'Unable to apply row level security', 1;
                END CATCH;
            END;
            """;
    }
}
