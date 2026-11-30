using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerSimulationCleanup(string[] Procedures,string Function){
    private const string Schema="DataLoadSimulation";
    private const string Name="Configuration_RemoveDataLoadSimulationProcedures";

    internal static SqlServerSimulationCleanup? Read(RoutineCatalog routine,ProcedureStatementBody procedure,IList<TSqlStatement> statements){
        if(routine.SchemaName!=Schema||routine.Name!=Name||procedure.Parameters.Count!=0||statements.Count<4||
            statements[0] is not PredicateSetStatement{Options:SetOptions.NoCount,IsOn:true}||
            statements[1] is not PredicateSetStatement{Options:SetOptions.XactAbort,IsOn:true}||
            statements[^1] is not DropFunctionStatement{IsIfExists:true,Objects:[{Identifiers:[{Value:Schema},var function]}]}){
            return null;
        }
        var names=new List<string>();
        foreach(var statement in statements.Skip(2).Take(statements.Count-3)){
            if(statement is not DropProcedureStatement{IsIfExists:true,Objects:[{Identifiers:[{Value:Schema},var dropped]}]}){
                return null;
            }
            names.Add(dropped.Value);
        }
        return new(names.ToArray(),function.Value);
    }

    internal string ToSql(string schema,string name){
        if(schema!=Schema||name!=Name||this.Procedures is not {Length:>0}||
            this.Procedures.Any(static procedure=>procedure is not {Length:>0 and <=128}||procedure.Equals(Name,StringComparison.OrdinalIgnoreCase))||
            this.Function is not {Length:>0 and <=128}){
            throw new NotSupportedException("データ投入用の手続きと関数の削除定義が不正です。");
        }
        var qualifiedSchema=SqlServerSchemaScript.Quote(schema);
        var procedures=string.Join("\n",this.Procedures.Select(procedure=>
            $"    DROP PROCEDURE IF EXISTS {qualifiedSchema}.{SqlServerSchemaScript.Quote(procedure)};"));
        return $"""
            CREATE PROCEDURE {qualifiedSchema}.{SqlServerSchemaScript.Quote(name)} WITH EXECUTE AS OWNER AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
            {procedures}
                DROP FUNCTION IF EXISTS {qualifiedSchema}.{SqlServerSchemaScript.Quote(this.Function)};
            END;
            """;
    }
}
