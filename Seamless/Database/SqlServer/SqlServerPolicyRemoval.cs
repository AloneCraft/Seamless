using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerPolicyRemoval(string PolicySchema,string PolicyName,string FunctionSchema,string FunctionName){
    internal static SqlServerPolicyRemoval? Read(RoutineCatalog routine,ProcedureStatementBody procedure,IList<TSqlStatement> statements){
        if(procedure.Parameters.Count!=0||statements is not [_,_,_,TryCatchStatement{TryStatements.Statements:[
            SetVariableStatement{Expression:StringLiteral policyText},_,SetVariableStatement{Expression:StringLiteral functionText},_,_]}]){
            return null;
        }
        if(Parse(policyText.Value) is not DropSecurityPolicyStatement{IsIfExists:true,Objects:[{Identifiers:[var policySchema,var policy]}]}||
            Parse(functionText.Value) is not DropFunctionStatement{IsIfExists:true,Objects:[{Identifiers:[var functionSchema,var function]}]}){
            return null;
        }
        var removal=new SqlServerPolicyRemoval(policySchema.Value,policy.Value,functionSchema.Value,function.Value);
        if(Parse(removal.ToSql(routine.SchemaName,routine.Name)) is not ProcedureStatementBody expected||
            expected.StatementList.Statements is not [BeginEndBlockStatement generated]||
            procedure.StatementList.Statements is not [BeginEndBlockStatement source]||
            generated.StatementList.Statements is not [_,_,_,TryCatchStatement{TryStatements.Statements:[
                SetVariableStatement{Expression:StringLiteral expectedPolicy},_,SetVariableStatement{Expression:StringLiteral expectedFunction},_,_]}]){
            return null;
        }
        // 内側の2文はすでに構文で照合したので、引用記号の違いだけを外側の比較から除く。
        var originalPolicy=policyText.Value;
        var originalFunction=functionText.Value;
        try{
            policyText.Value=expectedPolicy.Value;
            functionText.Value=expectedFunction.Value;
            return SqlServerTemporalChangeProgram.SameDefinition(source,generated,null)?removal:null;
        }finally{
            policyText.Value=originalPolicy;
            functionText.Value=originalFunction;
        }
    }

    private static TSqlStatement? Parse(string sql){
        using var text=new StringReader(sql);
        var parsed=new TSql180Parser(true).Parse(text,out var errors);
        return errors.Count==0&&parsed is TSqlScript{Batches:[{Statements:[var statement]}]}?statement:null;
    }

    internal string ToSql(string schema,string procedure){
        static string Name(string schema,string name)=>schema is {Length:>0 and <=128}&&name is {Length:>0 and <=128}
            ?SqlServerSchemaScript.Quote(schema)+"."+SqlServerSchemaScript.Quote(name)
            :throw new NotSupportedException("行レベルセキュリティのオブジェクト名が不正です。");
        static string Literal(string value)=>"N'"+value.Replace("'","''",StringComparison.Ordinal)+"'";
        var policy=Literal("DROP SECURITY POLICY IF EXISTS "+Name(this.PolicySchema,this.PolicyName)+";");
        var function=Literal("DROP FUNCTION IF EXISTS "+Name(this.FunctionSchema,this.FunctionName)+";");
        return $"""
            CREATE PROCEDURE {Name(schema,procedure)} WITH EXECUTE AS OWNER AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                DECLARE @SQL nvarchar(max);
                BEGIN TRY;
                    SET @SQL = {policy};
                    EXECUTE (@SQL);
                    SET @SQL = {function};
                    EXECUTE (@SQL);
                    PRINT N'Successfully removed row level security';
                END TRY
                BEGIN CATCH
                    PRINT N'Unable to remove row level security';
                    THROW 51000, N'Unable to remove row level security', 1;
                END CATCH;
            END;
            """;
    }
}
