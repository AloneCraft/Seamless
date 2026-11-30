using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

// 履歴を閉じてステージング行を取り込む1回の ETL 取引。
internal sealed record SqlServerStagedDimensionMigration(string StagingTable,string DimensionTable,string BusinessKey,
    string Alias,string[] Columns,string LineageTableName,DateTime EndOfTime){
    private const string TimestampFormat="yyyyMMdd HH:mm:ss.fffffff";

    internal static SqlServerStagedDimensionMigration? Read(ProcedureStatementBody procedure,RoutineCatalog routine){
        if(routine.SchemaName!="Integration"||procedure.Parameters.Count!=0||procedure.StatementList.Statements is not [
            BeginEndBlockStatement{StatementList.Statements:[_,_,DeclareVariableStatement{Declarations:[{Value:StringLiteral{Value:var timestamp}}]},_,_,
                UpdateStatement{WithCtesAndXmlNamespaces.CommonTableExpressions:[{QueryExpression:QuerySpecification{
                    FromClause.TableReferences:[NamedTableReference{Alias.Value:var alias,SchemaObject.Identifiers:[{Value:"Integration"},var staging]}],
                    GroupByClause.GroupingSpecifications:[ExpressionGroupingSpecification{Expression:ColumnReferenceExpression{
                        MultiPartIdentifier.Identifiers:[_,var key]}}]
                }}]},
                InsertStatement{InsertSpecification:{Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Dimension"},var dimension]},Columns:var columns}},_,
                UpdateStatement{UpdateSpecification.WhereClause.SearchCondition:BooleanComparisonExpression{SecondExpression:StringLiteral{Value:var lineageName}}},_,_
            ]}
        ]||!DateTime.TryParseExact(timestamp,TimestampFormat,CultureInfo.InvariantCulture,DateTimeStyles.None,out var endOfTime)
            ||columns.Count<2||columns.Any(static column=>column.MultiPartIdentifier?.Identifiers.Count!=1)){return null;}
        var program=new SqlServerStagedDimensionMigration(staging.Value,dimension.Value,key.Value,alias,
            columns.Select(static column=>column.MultiPartIdentifier.Identifiers[0].Value).ToArray(),lineageName,endOfTime);
        string sql;
        try{sql=program.ToSql(routine.SchemaName,routine.Name);}
        catch(NotSupportedException){return null;}
        using var reader=new StringReader(sql);
        var generated=new TSql170Parser(true).Parse(reader,out var errors);
        return errors.Count==0&&generated is TSqlScript{Batches:[{Statements:[ProcedureStatementBody restored]}]}
            &&SqlServerTemporalChangeProgram.SameDefinition(procedure,restored,null)?program:null;
    }

    internal string ToSql(string schema,string name){
        if(schema!="Integration"||this.Columns is not [..,"Lineage Key"]||this.Columns.Length<2||
            this.Columns.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=this.Columns.Length||
            !this.Columns.Contains(this.BusinessKey)||!this.Columns.Contains("Valid From")||!this.Columns.Contains("Valid To")||
            this.LineageTableName is not{Length:>0 and <=128}){
            throw new NotSupportedException("ステージング移行の列または取り込み履歴名が不正です。");
        }
        var staging="[Integration]."+Quote(this.StagingTable);
        var dimension="[Dimension]."+Quote(this.DimensionTable);
        var alias=Quote(this.Alias);
        var key=Quote(this.BusinessKey);
        var columns=string.Join(",",this.Columns.Select(Quote));
        var sourceColumns=string.Join(",",this.Columns.SkipLast(1).Select(Quote));
        var lineage="N'"+this.LineageTableName.Replace("'","''",StringComparison.Ordinal)+"'";
        return $"""
            CREATE PROCEDURE [Integration].{Quote(name)}
            WITH EXECUTE AS OWNER
            AS BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                DECLARE @EndOfTime datetime2(7) = '{this.EndOfTime.ToString(TimestampFormat,CultureInfo.InvariantCulture)}';
                BEGIN TRAN;
                DECLARE @LineageKey int = (SELECT TOP(1) [Lineage Key] FROM Integration.Lineage
                    WHERE [Table Name] = {lineage} AND [Data Load Completed] IS NULL ORDER BY [Lineage Key] DESC);
                WITH RowsToCloseOff AS (
                    SELECT {alias}.{key}, MIN({alias}.[Valid From]) AS [Valid From]
                    FROM {staging} AS {alias}
                    GROUP BY {alias}.{key}
                )
                UPDATE {alias} SET {alias}.[Valid To] = rtco.[Valid From]
                FROM {dimension} AS {alias}
                INNER JOIN RowsToCloseOff AS rtco ON {alias}.{key} = rtco.{key}
                WHERE {alias}.[Valid To] = @EndOfTime;
                INSERT {dimension} ({columns}) SELECT {sourceColumns}, @LineageKey FROM {staging};
                UPDATE Integration.Lineage SET [Data Load Completed] = SYSDATETIME(), [Was Successful] = 1
                WHERE [Lineage Key] = @LineageKey;
                UPDATE Integration.[ETL Cutoff]
                SET [Cutoff Time] = (SELECT [Source System Cutoff Time] FROM Integration.Lineage WHERE [Lineage Key] = @LineageKey)
                FROM Integration.[ETL Cutoff] WHERE [Table Name] = {lineage};
                COMMIT;
                RETURN 0;
            END;
            """;
    }

    private static string Quote(string name)=>name is{Length:>0 and <=128}
        ?SqlServerSchemaScript.Quote(name):throw new NotSupportedException("ステージング移行の SQL 識別子が不正です。");
}
