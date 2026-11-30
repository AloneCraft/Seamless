using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerTemporalReactivation(string PolicyProcedureSchema,string PolicyProcedure,SqlServerTemporalReactivation.Table[] Tables){
    internal sealed record Table(string Schema,string Name,string TriggerSchema,string Trigger,string HistorySchema,string History,string StartColumn,string EndColumn);

    internal static SqlServerTemporalReactivation? Read(RoutineCatalog routine,ProcedureStatementBody procedure,IList<TSqlStatement> statements){
        if(procedure.Parameters.Count!=0||statements is not [
            PredicateSetStatement{Options:SetOptions.NoCount,IsOn:true},
            IfStatement{ThenStatement:BeginEndBlockStatement{StatementList.Statements:[
                ExecuteStatement{ExecuteSpecification.ExecutableEntity:ExecutableProcedureReference{ProcedureReference.ProcedureReference.Name.Identifiers:
                    [var policySchema,var policyProcedure]}}]}},..]||
            statements.Count<=2||(statements.Count-2)%3!=0){
            return null;
        }
        var tables=new List<Table>();
        for(var index=2;index<statements.Count;index+=3){
            if(statements[index] is not DropTriggerStatement{IsIfExists:true,Objects:[{Identifiers:[var triggerSchema,var trigger]}]}||
                statements[index+1] is not AlterTableAddTableElementStatement{SchemaObjectName.Identifiers:[var schema,var table],
                    Definition.SystemTimePeriod:{StartTimeColumn:{} start,EndTimeColumn:{} end}}||
                statements[index+2] is not AlterTableSetStatement{SchemaObjectName.Identifiers:[var versionedSchema,var versionedTable],
                    Options:[SystemVersioningTableOption{OptionState:OptionState.On,ConsistencyCheckEnabled:OptionState.On,
                        HistoryTable.Identifiers:[var historySchema,var history]}]}||
                (schema.Value,table.Value)!=(versionedSchema.Value,versionedTable.Value)){
                return null;
            }
            tables.Add(new(schema.Value,table.Value,triggerSchema.Value,trigger.Value,historySchema.Value,history.Value,start.Value,end.Value));
        }
        var program=new SqlServerTemporalReactivation(policySchema.Value,policyProcedure.Value,tables.ToArray());
        using var source=new StringReader(program.ToSql(routine.SchemaName,routine.Name));
        var parsed=new TSql180Parser(true).Parse(source,out var errors);
        return errors.Count==0&&parsed is TSqlScript{Batches:[{Statements:[ProcedureStatementBody rebuilt]}]}&&
            SqlServerTemporalChangeProgram.SameDefinition(procedure.StatementList,rebuilt.StatementList,null)?program:null;
    }

    internal string ToSql(string schema,string name){
        static string Quote(string value)=>value is {Length:>0 and <=128}
            ?SqlServerSchemaScript.Quote(value)
            :throw new NotSupportedException("時系列テーブル再開の識別子が不正です。");
        static string Qualified(string schema,string name)=>Quote(schema)+"."+Quote(name);
        if(this.Tables is not {Length:>0}||this.Tables.Any(static table=>table is null)){
            throw new NotSupportedException("再開する時系列テーブルが指定されていません。");
        }
        var policy=Qualified(this.PolicyProcedureSchema,this.PolicyProcedure);
        var nameLiteral="N'"+this.PolicyProcedure.Replace("'","''",StringComparison.Ordinal)+"'";
        var statements=string.Join("\n",this.Tables.Select(table=>{
            var current=Qualified(table.Schema,table.Name);
            var history=Qualified(table.HistorySchema,table.History);
            return $"""
                DROP TRIGGER IF EXISTS {Qualified(table.TriggerSchema,table.Trigger)};
                ALTER TABLE {current} ADD PERIOD FOR SYSTEM_TIME({Quote(table.StartColumn)}, {Quote(table.EndColumn)});
                ALTER TABLE {current} SET (SYSTEM_VERSIONING = ON (HISTORY_TABLE = {history}, DATA_CONSISTENCY_CHECK = ON));
                """;
        }));
        return $"""
            CREATE PROCEDURE {Qualified(schema,name)} AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS (SELECT 1 FROM sys.procedures WHERE name = {nameLiteral})
                BEGIN
                    EXEC {policy};
                END;
                {statements}
            END;
            """;
    }
}
