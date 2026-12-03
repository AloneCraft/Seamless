using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerTemporalDeactivation(string PolicySchema,string PolicyProcedure,string StartColumn,string EndColumn,
    string HistorySuffix,SqlServerTemporalDeactivation.Table[] Tables){
    internal sealed record Table(string Schema,string Name,string Key,string? LastEditedBy,string[] Columns);
    private const string Schema="DataLoadSimulation";
    private const string Procedure="DeactivateTemporalTablesBeforeDataLoad";
    private const int PrefixLength=14;
    private const int PerTableLength=13;
    private const int TriggerBlockLength=11;

    internal static SqlServerTemporalDeactivation? Read(RoutineCatalog routine,ProcedureStatementBody procedure){
        if(routine.SchemaName!=Schema||routine.Name!=Procedure||procedure.Parameters.Count!=0||procedure.Options.Count!=0
            ||procedure.StatementList.Statements is not [BeginEndBlockStatement{StatementList.Statements:var statements}]
            ||statements.Count<=PrefixLength||(statements.Count-PrefixLength)%PerTableLength!=0
            ||statements[1] is not IfStatement{ThenStatement:BeginEndBlockStatement{StatementList.Statements:[
                ExecuteStatement{ExecuteSpecification.ExecutableEntity:ExecutableProcedureReference{
                    ProcedureReference.ProcedureReference.Name.Identifiers:[var policySchema,var policyProcedure]}}
            ]}}
            ||statements[10] is not DeclareVariableStatement{Declarations:[{Value:StringLiteral{Value:var start}}]}
            ||statements[11] is not DeclareVariableStatement{Declarations:[{Value:StringLiteral{Value:var end}}]}
            ||statements[12] is not DeclareVariableStatement{Declarations:[{Value:StringLiteral{Value:var suffix}}]}){
            return null;
        }
        var count=(statements.Count-PrefixLength)/PerTableLength;
        var tables=new Table[count];
        for(var index=0;index<count;index++){
            var alterIndex=PrefixLength+index*2;
            var triggerIndex=PrefixLength+count*2+index*TriggerBlockLength;
            if(statements[alterIndex] is not AlterTableSetStatement{
                SchemaObjectName.Identifiers:[var schema,var table],Options:[SystemVersioningTableOption{OptionState:OptionState.Off}]}
                ||Text(triggerIndex+1,"@SchemaName")!=schema.Value||Text(triggerIndex+2,"@TableName")!=table.Value
                ||Text(triggerIndex+3,"@PrimaryKeyColumn") is not{} key
                ||statements[triggerIndex+4] is not SetVariableStatement{Variable.Name:"@LastEditedByColumnName",Expression:NullLiteral or StringLiteral}
                ||Columns(Text(triggerIndex+5,"@NormalColumnList"),null) is not{} columns
                ||Columns(Text(triggerIndex+6,"@NormalColumnListWithDPrefix"),"d") is not{} prefixed
                ||!columns.SequenceEqual(prefixed)){
                return null;
            }
            tables[index]=new(schema.Value,table.Value,key,Text(triggerIndex+4,"@LastEditedByColumnName"),columns);
        }
        var plan=new SqlServerTemporalDeactivation(policySchema.Value,policyProcedure.Value,start,end,suffix,tables);
        try{
            return Parse(plan.ToSql(routine.SchemaName,routine.Name)) is ProcedureStatementBody rebuilt
                &&SqlServerTemporalChangeProgram.SameDefinition(procedure.StatementList,rebuilt.StatementList,null)?plan:null;
        }catch(NotSupportedException){return null;}

        string? Text(int index,string variable)=>statements[index] is SetVariableStatement{
            Variable.Name:var name,Expression:StringLiteral{Value:var value}}&&name==variable?value:null;
    }

    private static string[]? Columns(string? text,string? alias){
        if(string.IsNullOrEmpty(text)||!text.EndsWith(',')){return null;}
        if(Parse("SELECT "+text[..^1]) is not SelectStatement{QueryExpression:QuerySpecification{
            FromClause:null,SelectElements:var elements}}){return null;}
        var names=new List<string>();
        foreach(var element in elements){
            if(element is not SelectScalarExpression{ColumnName:null,Expression:ColumnReferenceExpression{MultiPartIdentifier.Identifiers:var parts}}
                ||!(alias is null?parts is [_]:parts is [var qualifier,_]&&qualifier.Value==alias)){
                return null;
            }
            names.Add(parts[^1].Value);
        }
        return names.ToArray();
    }

    private static TSqlStatement? Parse(string sql){
        using var reader=new StringReader(sql);
        var fragment=new TSql180Parser(true).Parse(reader,out var errors);
        return errors.Count==0&&fragment is TSqlScript{Batches:[{Statements:[var statement]}]}?statement:null;
    }

    internal string ToSql(string schema,string procedure){
        if(schema!=Schema||procedure!=Procedure||this.Tables is not {Length:>0}
            ||this.Tables.Any(static table=>table is null)||this.Tables.Select(static table=>(table.Schema,table.Name)).Distinct().Count()!=this.Tables.Length){
            throw Invalid();
        }
        static NotSupportedException Invalid()=>new("データ投入用の時系列テーブル停止定義が不正です。");
        static string Q(string text)=>text is{Length:>0 and <=128}?SqlServerSchemaScript.Quote(text):throw Invalid();
        static string N(string text)=>"N'"+text.Replace("'","''",StringComparison.Ordinal)+"'";
        static bool TriggerNamePart(string text)=>text is{Length:>0}&&text.All(static ch=>char.IsAsciiLetterOrDigit(ch)||ch=='_');
        var policy=Q(this.PolicySchema)+"."+Q(this.PolicyProcedure);
        _=Q(this.StartColumn);
        _=Q(this.EndColumn);
        _=Q(this.HistorySuffix);
        var alter=string.Join("\n",this.Tables.Select(table=>{
            if(!TriggerNamePart(table.Schema)||!TriggerNamePart(table.Name)||table.Schema.Length+table.Name.Length+21>128
                ||table.Name.Length+this.HistorySuffix.Length+1>128||table.Columns is not{Length:>0}
                ||!table.Columns.Contains(table.Key,StringComparer.Ordinal)||table.LastEditedBy is{Length:>0} editor&&table.Columns.Contains(editor,StringComparer.Ordinal)){
                throw Invalid();
            }
            var name=Q(table.Schema)+"."+Q(table.Name);
            return $"ALTER TABLE {name} SET (SYSTEM_VERSIONING = OFF);\nALTER TABLE {name} DROP PERIOD FOR SYSTEM_TIME;";
        }));
        var triggers=string.Join("\n",this.Tables.Select(table=>$$"""
            SET @SQL = N'';
            SET @SchemaName = {{N(table.Schema)}};
            SET @TableName = {{N(table.Name)}};
            SET @PrimaryKeyColumn = {{N(table.Key)}};
            SET @LastEditedByColumnName = {{(table.LastEditedBy is{} editor?N(editor):"NULL")}};
            SET @NormalColumnList = {{N(" "+string.Join(", ",table.Columns.Select(Q))+",")}};
            SET @NormalColumnListWithDPrefix = {{N(" "+string.Join(", ",table.Columns.Select(column=>"d."+Q(column)))+",")}};
            SET @SQL = N'DROP TRIGGER IF EXISTS ' + QUOTENAME(@SchemaName) + N'.[TR_' + @SchemaName + N'_' + @TableName + N'_DataLoad_Modify];';
            EXECUTE (@SQL);
            SET @SQL = N'CREATE TRIGGER ' + QUOTENAME(@SchemaName) + N'.[TR_' + @SchemaName + N'_' + @TableName + N'_DataLoad_Modify]' + @CrLf
                      + N'ON ' + QUOTENAME(@SchemaName) + N'.' + QUOTENAME(@TableName) + @CrLf
                      + N'AFTER INSERT, UPDATE' + @CrLf
                      + N'AS' + @CrLf
                      + N'BEGIN' + @CrLf
                      + @Indent + N'SET NOCOUNT ON;' + @CrLf + @CrLf
                      + @Indent + N'IF NOT UPDATE(' + QUOTENAME(@TemporalFromColumnName) + N')' + @CrLf
                      + @Indent + N'BEGIN' + @CrLf
                      + @Indent + @Indent + N'THROW 51000, ''' + QUOTENAME(@TemporalFromColumnName)
                                          + N' must be updated when simulating data loads'', 1;' + @CrLf
                      + @Indent + @Indent + N'ROLLBACK TRAN;' + @CrLf
                      + @Indent + N'END;' + @Crlf + @CrLf
                      + @Indent + N'INSERT ' + QUOTENAME(@SchemaName) + N'.' + QUOTENAME(@TableName + N'_' + @TemporalTableSuffix) + @CrLf
                      + @Indent + @Indent + N'(' + @NormalColumnList + CASE WHEN COALESCE(@LastEditedByColumnName, N'') <> N'' THEN QUOTENAME(@LastEditedByColumnName) + N', ' ELSE N'' END
                                          + QUOTENAME(@TemporalFromColumnName) + N',' + QUOTENAME(@TemporalToColumnName) + N')' + @CrLf
                      + @Indent + N'SELECT' + @NormalColumnListWithDPrefix + CASE WHEN COALESCE(@LastEditedByColumnName, N'') <> N'' THEN N'd.' + QUOTENAME(@LastEditedByColumnName) + N', ' ELSE N'' END
                                          + N' d.' + QUOTENAME(@TemporalFromColumnName) + N', i.' + QUOTENAME(@TemporalFromColumnName) + @CrLf
                      + @Indent + N'FROM inserted AS i' + @CrLf
                      + @Indent + N'INNER JOIN deleted AS d' + @CrLf
                      + @Indent + N'ON i.' + QUOTENAME(@PrimaryKeyColumn) + N' = d.' + QUOTENAME(@PrimaryKeyColumn) + N';' + @CrLf
                      + N'END;';
            IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = @TableName AND is_memory_optimized <> 0)
            BEGIN
                EXECUTE (@SQL);
            END;
            """));
        return $"""
            CREATE PROCEDURE {Q(schema)}.{Q(procedure)} AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS (SELECT 1 FROM sys.procedures WHERE name = {N(this.PolicyProcedure)})
                BEGIN
                    EXEC {policy};
                END;
                DECLARE @SQL nvarchar(max) = N'';
                DECLARE @CrLf nvarchar(2) = NCHAR(13) + NCHAR(10);
                DECLARE @Indent nvarchar(4) = N'    ';
                DECLARE @SchemaName sysname;
                DECLARE @TableName sysname;
                DECLARE @NormalColumnList nvarchar(max);
                DECLARE @NormalColumnListWithDPrefix nvarchar(max);
                DECLARE @PrimaryKeyColumn sysname;
                DECLARE @TemporalFromColumnName sysname = {N(this.StartColumn)};
                DECLARE @TemporalToColumnName sysname = {N(this.EndColumn)};
                DECLARE @TemporalTableSuffix nvarchar(max) = {N(this.HistorySuffix)};
                DECLARE @LastEditedByColumnName sysname;
                {alter}
                {triggers}
            END;
            """;
    }
}
