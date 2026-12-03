using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

// 指定年の欠けた日付だけを補う取引。元の SQL 文は公開 C# に保持しない。
internal sealed record SqlServerDateDimensionPopulation(string TableSchema,string Table,string DateColumn,
    string FunctionSchema,string Function,string[] Columns,string ErrorNotice){
    internal static SqlServerDateDimensionPopulation? Read(ProcedureStatementBody procedure,RoutineCatalog routine){
        if(procedure.Parameters.Count!=1||procedure.StatementList.Statements is not [BeginEndBlockStatement{StatementList.Statements:[_,_,_,
            TryCatchStatement{TryStatements.Statements:[_,WhileStatement{Statement:BeginEndBlockStatement{StatementList.Statements:[
                IfStatement{ThenStatement:BeginEndBlockStatement{StatementList.Statements:[InsertStatement{InsertSpecification:var insert}]}},_
            ]}},_],CatchStatements.Statements:[_,PrintStatement{Expression:StringLiteral{Value:var message}},_,_]},_
        ]}]){return null;}
        if(insert is not {Target:NamedTableReference{SchemaObject.Identifiers:[var tableSchema,var table]},
            InsertSource:SelectInsertSource{Select:QuerySpecification{FromClause.TableReferences:[SchemaObjectFunctionTableReference{
                SchemaObject.Identifiers:[var functionSchema,var function]
            }]}}}||insert.Columns is not [{MultiPartIdentifier.Identifiers:[var date]},..]
            ||insert.Columns.Any(static column=>column.MultiPartIdentifier?.Identifiers.Count!=1)){return null;}
        var program=new SqlServerDateDimensionPopulation(tableSchema.Value,table.Value,date.Value,functionSchema.Value,function.Value,
            insert.Columns.Select(static column=>column.MultiPartIdentifier.Identifiers[0].Value).ToArray(),message);
        string sql;
        try{sql=program.ToSql(routine.SchemaName,routine.Name);}
        catch(NotSupportedException){return null;}
        using var reader=new StringReader(sql);
        var generated=new TSql170Parser(true).Parse(reader,out var errors);
        return errors.Count==0&&generated is TSqlScript{Batches:[{Statements:[ProcedureStatementBody restored]}]}
            &&SqlServerTemporalChangeProgram.SameDefinition(procedure,restored,null)?program:null;
    }

    internal string ToSql(string schema,string name){
        if(this.Columns is not [var first,..]||first!=this.DateColumn||this.Columns.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=this.Columns.Length||
            this.ErrorNotice is null){throw new NotSupportedException("日付ディメンションの投入列またはエラー通知が不正です。");}
        var columns=string.Join(",",this.Columns.Select(Quote));
        var table=Quote(this.TableSchema)+"."+Quote(this.Table);
        var function=Quote(this.FunctionSchema)+"."+Quote(this.Function);
        var notice="N'"+this.ErrorNotice.Replace("'","''",StringComparison.Ordinal)+"'";
        return $"""
            CREATE PROCEDURE {Quote(schema)}.{Quote(name)} @YearNumber int
            WITH EXECUTE AS OWNER
            AS BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                DECLARE @DateCounter date = DATEFROMPARTS(@YearNumber, 1, 1);
                BEGIN TRY;
                    BEGIN TRAN;
                    WHILE YEAR(@DateCounter) = @YearNumber
                    BEGIN
                        IF NOT EXISTS (SELECT 1 FROM {table} WHERE {Quote(this.DateColumn)} = @DateCounter)
                        BEGIN
                            INSERT {table} ({columns}) SELECT {columns} FROM {function}(@DateCounter);
                        END;
                        SET @DateCounter = DATEADD(day, 1, @DateCounter);
                    END;
                    COMMIT;
                END TRY
                BEGIN CATCH
                    IF XACT_STATE() <> 0 ROLLBACK;
                    PRINT {notice};
                    THROW;
                    RETURN -1;
                END CATCH;
                RETURN 0;
            END;
            """;
    }

    private static string Quote(string name)=>name is{Length:>0 and <=128}
        ?SqlServerSchemaScript.Quote(name):throw new NotSupportedException("日付ディメンションの SQL 識別子が不正です。");
}
