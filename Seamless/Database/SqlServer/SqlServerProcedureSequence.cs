using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerProcedureSequence(SqlServerProcedureSequence.Call[] Calls,bool ExecuteStatisticsAsDbo=false){
    internal sealed record Call(string Schema,string Procedure);

    internal static SqlServerProcedureSequence? Read(RoutineCatalog routine,IList<TSqlStatement> statements){
        if(routine is not {SchemaName:"Application",Name:"Configuration_ConfigureForEnterpriseEdition",Parameters.Count:0}
            ||statements.Count==0){return null;}
        var calls=new List<Call>(statements.Count);
        foreach(var statement in statements){
            if(statement is not ExecuteStatement{Options.Count:0,ExecuteSpecification:{
                Variable:null,LinkedServer:null,ExecuteContext:null,
                ExecutableEntity:ExecutableProcedureReference{AdHocDataSource:null,Parameters.Count:0,ProcedureReference:{
                    ProcedureVariable:null,ProcedureReference:{Number:null,Name.Identifiers:[var schema,var procedure]}
                }}}}){return null;}
            calls.Add(new(schema.Value,procedure.Value));
        }
        return new(calls.ToArray());
    }

    internal static SqlServerProcedureSequence? ReadDboStatistics(RoutineCatalog routine,ProcedureStatementBody procedure)=>
        routine is {SchemaName:"dbo",Name:"sp_updstats",Parameters.Count:0}
        &&procedure.Options is [ExecuteAsProcedureOption{ExecuteAs:{ExecuteAsOption:ExecuteAsOption.String,Literal.Value:"dbo"}}]
        &&procedure.StatementList.Statements is [ExecuteStatement{Options.Count:0,ExecuteSpecification:{
            Variable:null,LinkedServer:null,ExecuteContext:null,
            ExecutableEntity:ExecutableProcedureReference{AdHocDataSource:null,Parameters.Count:0,ProcedureReference:{
                ProcedureVariable:null,ProcedureReference:{Number:null,Name.Identifiers:[{Value:"sp_updatestats"}]}
            }}}}]
        ?new([new("sys","sp_updatestats")],ExecuteStatisticsAsDbo:true):null;

    internal string ToSql(string schema,string procedure){
        if(this.Calls is not {Length:>0}||this.Calls.Any(static call=>call is null||
            call.Schema is not {Length:>0 and <=128}||call.Procedure is not {Length:>0 and <=128})){
            throw new NotSupportedException("SQL Server 手続きの呼び出し先が不正です。");
        }
        if(this.ExecuteStatisticsAsDbo){
            if(schema!="dbo"||procedure!="sp_updstats"||this.Calls is not [{Schema:"sys",Procedure:"sp_updatestats"}]){
                throw new NotSupportedException("dbo として実行できるのは元の統計更新手続きです。");
            }
            return $"CREATE PROCEDURE {Name(schema,procedure)} WITH EXECUTE AS 'dbo' AS EXEC sp_updatestats;";
        }
        var calls=string.Join("\n",this.Calls.Select(static call=>$"    EXEC {Name(call.Schema,call.Procedure)};"));
        return $"CREATE PROCEDURE {Name(schema,procedure)} AS\nBEGIN\n{calls}\nEND;";
    }

    private static string Name(string schema,string procedure)=>SqlServerSchemaScript.Quote(schema)+"."+SqlServerSchemaScript.Quote(procedure);
}
