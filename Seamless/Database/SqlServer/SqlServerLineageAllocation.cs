using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerLineageAllocation(string Table,string ResultColumn){
    internal static SqlServerLineageAllocation? Read(ProcedureStatementBody procedure,RoutineCatalog routine){
        if(routine.SchemaName!="Integration"||procedure.Parameters.Count!=2||procedure.StatementList.Statements is not [
            BeginEndBlockStatement{StatementList.Statements:[_,_,_,InsertStatement{InsertSpecification.Target:
                NamedTableReference{SchemaObject.Identifiers:[{Value:"Integration"},var table]}},
                SelectStatement{QueryExpression:QuerySpecification{SelectElements:[SelectScalarExpression{ColumnName.Identifier.Value:var name}]}},_]}]){
            return null;
        }
        var program=new SqlServerLineageAllocation(table.Value,name);
        using var reader=new StringReader(program.ToSql(routine.SchemaName,routine.Name));
        var generated=new TSql170Parser(true).Parse(reader,out var errors);
        return errors.Count==0&&generated is TSqlScript{Batches:[{Statements:[ProcedureStatementBody restored]}]}
            &&SqlServerTemporalChangeProgram.SameDefinition(procedure,restored,null)?program:null;
    }

    internal string ToSql(string schema,string name){
        if(schema!="Integration"){throw new NotSupportedException("取り込み履歴の SQL スキーマが一致しません。");}
        var table="[Integration]."+Quote(this.Table);
        var result=Quote(this.ResultColumn);
        return $"""
            CREATE PROCEDURE [Integration].{Quote(name)} @TableName sysname, @NewCutoffTime datetime2(7)
            WITH EXECUTE AS OWNER AS BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                DECLARE @DataLoadStartedWhen datetime2(7) = SYSDATETIME();
                INSERT {table} ([Data Load Started], [Table Name], [Data Load Completed], [Was Successful], [Source System Cutoff Time])
                VALUES (@DataLoadStartedWhen, @TableName, NULL, 0, @NewCutoffTime);
                SELECT TOP(1) [Lineage Key] AS {result} FROM {table}
                WHERE [Table Name] = @TableName AND [Data Load Started] = @DataLoadStartedWhen ORDER BY {result} DESC;
                RETURN 0;
            END;
            """;
    }

    private static string Quote(string name)=>name is{Length:>0 and <=128}
        ?SqlServerSchemaScript.Quote(name):throw new NotSupportedException("取り込み履歴の SQL 識別子が不正です。");
}
