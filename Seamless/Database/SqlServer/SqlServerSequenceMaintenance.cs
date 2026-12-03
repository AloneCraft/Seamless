using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerSequenceMaintenance(SqlServerSequenceMaintenance.Call[]? Calls,int? Advance=null){
    internal sealed record Call(string Sequence,string Schema,string Table,string Column);
    internal const string WorkerName="ReseedSequenceBeyondTableValues";
    internal const string SequenceSchema="Sequences";

    internal static SqlServerSequenceMaintenance? Read(ProcedureStatementBody procedure,RoutineCatalog routine){
        if(routine.SchemaName!=SequenceSchema||procedure.Options.Count!=0){return null;}
        SqlServerSequenceMaintenance program;
        if(routine.Name==WorkerName&&procedure.Parameters.Count==4&&procedure.StatementList.Statements is [
            BeginEndBlockStatement{StatementList.Statements.Count:>0} worker]&&
            worker.StatementList.Statements[^1] is IfStatement{ThenStatement:BeginEndBlockStatement{StatementList.Statements:[
                SetVariableStatement{Expression:BinaryExpression{BinaryExpressionType:BinaryExpressionType.Add,SecondExpression:IntegerLiteral increment}},_,_]
            }}&&int.TryParse(increment.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var advance)&&advance>0){
            program=new(Calls:null,Advance:advance);
        }else if(routine.Name=="ReseedAllSequences"&&procedure.Parameters.Count==0&&
            procedure.StatementList.Statements is [BeginEndBlockStatement block]){
            var calls=new List<Call>();
            foreach(var statement in block.StatementList.Statements.Skip(1)){
                if(statement is not ExecuteStatement{ExecuteSpecification.ExecutableEntity:ExecutableProcedureReference execution}
                    ||execution.Parameters is not [
                        {Variable.Name:"@SequenceName",ParameterValue:StringLiteral sequence},
                        {Variable.Name:"@SchemaName",ParameterValue:StringLiteral schema},
                        {Variable.Name:"@TableName",ParameterValue:StringLiteral table},
                        {Variable.Name:"@ColumnName",ParameterValue:StringLiteral column}]){
                    return null;
                }
                calls.Add(new(sequence.Value,schema.Value,table.Value,column.Value));
            }
            if(calls.Count==0){return null;}
            program=new(calls.ToArray());
        }else{return null;}
        string sql;
        try{sql=program.ToSql(routine.SchemaName,routine.Name);}
        catch(NotSupportedException){return null;}
        using var reader=new StringReader(sql);
        var generated=new TSql170Parser(true).Parse(reader,out var errors);
        return errors.Count==0&&generated is TSqlScript{Batches:[{Statements:[ProcedureStatementBody restored]}]}&&
            SqlServerTemporalChangeProgram.SameDefinition(procedure,restored,null)?program:null;
    }

    internal string ToSql(string schema,string name){
        if(schema!=SequenceSchema){throw new NotSupportedException("採番補正の SQL スキーマが一致しません。");}
        if(this.Calls is{} calls){
            if(name!="ReseedAllSequences"||calls.Length==0||this.Advance is not null){throw new NotSupportedException("採番補正の呼び出し一覧が不正です。");}
            var statements=calls.Select(call=>$"EXEC [Sequences].[{WorkerName}] @SequenceName = {Text(call.Sequence)}, "+
                $"@SchemaName = {Text(call.Schema)}, @TableName = {Text(call.Table)}, @ColumnName = {Text(call.Column)};");
            return $"CREATE PROCEDURE [Sequences].[{name}] AS BEGIN SET NOCOUNT ON;\n{string.Join("\n",statements)}\nEND;";
        }
        if(name!=WorkerName||this.Advance is not >0){throw new NotSupportedException("採番補正の手続き名または加算値が不正です。");}
        return $"""
            CREATE PROCEDURE [Sequences].[ReseedSequenceBeyondTableValues]
                @SequenceName sysname, @SchemaName sysname, @TableName sysname, @ColumnName sysname
            AS BEGIN
                SET NOCOUNT ON;
                DECLARE @SQL nvarchar(max);
                DECLARE @CurrentTableMaximumValue bigint;
                DECLARE @NewSequenceValue bigint;
                DECLARE @CurrentSequenceMaximumValue bigint
                    = (SELECT CAST(current_value AS bigint) FROM sys.sequences
                        WHERE name = @SequenceName AND SCHEMA_NAME(schema_id) = N'Sequences');
                CREATE TABLE #CurrentValue (CurrentValue bigint);
                SET @SQL = N'INSERT #CurrentValue (CurrentValue) SELECT COALESCE(MAX(' + QUOTENAME(@ColumnName) + N'), 0) FROM ' + QUOTENAME(@SchemaName) + N'.' + QUOTENAME(@TableName) + N';';
                EXECUTE (@SQL);
                SET @CurrentTableMaximumValue = (SELECT CurrentValue FROM #CurrentValue);
                DROP TABLE #CurrentValue;
                IF @CurrentTableMaximumValue >= @CurrentSequenceMaximumValue
                BEGIN
                    SET @NewSequenceValue = @CurrentTableMaximumValue + {this.Advance.Value.ToString(CultureInfo.InvariantCulture)};
                    SET @SQL = N'ALTER SEQUENCE Sequences.' + QUOTENAME(@SequenceName) + N' RESTART WITH ' + CAST(@NewSequenceValue AS nvarchar(20)) + N';';
                    EXECUTE (@SQL);
                END;
            END;
            """;
    }
    private static string Text(string value)=>value is {Length:>0 and <=128}
        ?"'"+value.Replace("'","''",StringComparison.Ordinal)+"'"
        :throw new NotSupportedException("採番補正の識別子が不正です。");
}
