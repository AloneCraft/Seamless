using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerLargeSalePopulation(string[] DropConstraints,string[] DropIndexes,string PrimaryKey,string[] PrimaryKeyColumns,
    SqlServerLargeSalePopulation.Reference[] References,SqlServerLargeSalePopulation.Index[] Indexes){
    internal sealed record Reference(string Name,string Column,string Table,string TargetColumn);
    internal sealed record Index(string Name,string Column);

    internal static SqlServerLargeSalePopulation? Read(ProcedureStatementBody procedure,RoutineCatalog routine,Action<string>? report=null){
        if(routine is not{SchemaName:"Application",Name:"Configuration_PopulateLargeSaleTable"}
            ||procedure.Parameters is not [{Value:IntegerLiteral value}]
            ||!long.TryParse(value.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var defaultRows)
            ||procedure.StatementList?.Statements is not [BeginEndBlockStatement{StatementList.Statements:var statements}]){return null;}
        var drops=new List<string>();
        var indexDrops=new List<string>();
        var references=new List<Reference>();
        var indexes=new List<Index>();
        UniqueConstraintDefinition? primary=null;
        foreach(var statement in statements){
            switch(statement){
                case AlterTableDropTableElementStatement{AlterTableDropTableElements:[{TableElementType:TableElementType.Constraint,Name.Value:var constraint}]}:
                    drops.Add(constraint);
                    break;
                case DropIndexStatement{DropIndexClauses:[DropIndexClause{Index.Value:var index}]}:
                    indexDrops.Add(index);
                    break;
                case AlterTableAddTableElementStatement{Definition.TableConstraints:[UniqueConstraintDefinition key]} when primary is null:
                    primary=key;
                    break;
                case AlterTableAddTableElementStatement{Definition.TableConstraints:[ForeignKeyConstraintDefinition{ConstraintIdentifier.Value:var name,
                    ReferenceTableName.Identifiers:[{Value:"Dimension"},var table],Columns:[var column],ReferencedTableColumns:[var target]}]}:
                    references.Add(new(name,column.Value,table.Value,target.Value));
                    break;
                case CreateIndexStatement{Name.Value:var name,Columns:[{Column.MultiPartIdentifier.Identifiers:[var column]}]}:
                    indexes.Add(new(name,column.Value));
                    break;
            }
        }
        if(primary?.ConstraintIdentifier?.Value is not{} primaryName||
            primary.Columns.Any(static column=>column.Column?.MultiPartIdentifier?.Identifiers.Count!=1)){return null;}
        var program=new SqlServerLargeSalePopulation(drops.ToArray(),indexDrops.ToArray(),primaryName,
            primary.Columns.Select(static column=>column.Column.MultiPartIdentifier.Identifiers[0].Value).ToArray(),references.ToArray(),indexes.ToArray());
        try{
            var parser=new TSql170Parser(true);
            using var reader=new StringReader(program.ToSql(routine.SchemaName,routine.Name,defaultRows));
            var restored=parser.Parse(reader,out var errors);
            return errors.Count==0&&restored is TSqlScript{Batches:[{Statements:[ProcedureStatementBody generated]}]}
                &&SqlServerTemporalChangeProgram.SameDefinition(procedure,generated,report)?program:null;
        }catch(NotSupportedException){return null;}
    }

    internal string ToSql(string schema,string name,long defaultRows){
        if(schema!="Application"||defaultRows<0||this.DropConstraints is not{Length:>0}||this.DropIndexes is null
            ||this.References is not{Length:>0}||this.PrimaryKeyColumns is not{Length:>0}||this.Indexes is null){
            throw new NotSupportedException("大規模売上表の投入定義が不正です。");
        }
        var dropConstraints=string.Join("\n",this.DropConstraints.Select(static key=>$"ALTER TABLE [Fact].[Sale] DROP CONSTRAINT {Quote(key)};"));
        var dropIndexes=string.Join("\n",this.DropIndexes.Select(static name=>$"DROP INDEX IF EXISTS {Quote(name)} ON [Fact].[Sale];"));
        var references=string.Join("\n",this.References.Select(static reference=>$"""
            ALTER TABLE [Fact].[Sale] WITH CHECK ADD CONSTRAINT {Quote(reference.Name)}
                FOREIGN KEY ({Quote(reference.Column)}) REFERENCES [Dimension].{Quote(reference.Table)} ({Quote(reference.TargetColumn)});
            ALTER TABLE [Fact].[Sale] CHECK CONSTRAINT {Quote(reference.Name)};
            """));
        var indexes=string.Join("\n",this.Indexes.Select(static index=>
            $"CREATE NONCLUSTERED INDEX {Quote(index.Name)} ON [Fact].[Sale] ({Quote(index.Column)} ASC);"));
        var primaryColumns=string.Join(", ",this.PrimaryKeyColumns.Select(static column=>Quote(column)+" ASC"));
        return $"""
            CREATE PROCEDURE [Application].{Quote(name)} @EstimatedRowsFor2012 bigint = {defaultRows.ToString(CultureInfo.InvariantCulture)}
            WITH EXECUTE AS OWNER
            AS BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                EXEC Integration.PopulateDateDimensionForYear 2012;
                DECLARE @ReturnValue int;
                EXEC @ReturnValue = [Application].Configuration_ApplyPartitionedColumnstoreIndexing;
                DECLARE @LineageKey int = NEXT VALUE FOR Sequences.LineageKey;
                INSERT Integration.Lineage ([Lineage Key], [Data Load Started], [Table Name], [Data Load Completed], [Was Successful], [Source System Cutoff Time])
                    VALUES (@LineageKey, SYSDATETIME(), N'Sale', NULL, 0, '20121231');
                DECLARE @OrderCounter bigint = 0;
                DECLARE @NumberOfSalesPerDay bigint = @EstimatedRowsFor2012 / 365;
                DECLARE @DateCounter date = '20120101';
                DECLARE @StartingSaleKey bigint;
                DECLARE @MaximumSaleKey bigint = (SELECT MAX([Sale Key]) FROM Fact.Sale);
                PRINT 'Targeting ' + CAST(@NumberOfSalesPerDay AS varchar(20)) + ' sales per day.';
                IF @NumberOfSalesPerDay > 50000
                BEGIN
                    PRINT 'WARNING: Limiting sales to 40000 per day';
                    SET @NumberOfSalesPerDay = 50000;
                END;
                DECLARE @OutputCounter varchar(20);
                {dropConstraints}
                {dropIndexes}
                WHILE @DateCounter < '20121231'
                BEGIN
                    SET @OutputCounter = CONVERT(varchar(20), @DateCounter, 112);
                    RAISERROR(@OutputCounter, 0, 1) WITH NOWAIT;
                    SET @StartingSaleKey = @MaximumSaleKey - @NumberOfSalesPerDay - FLOOR(RAND() * 20000);
                    SET @OrderCounter = 0;
                    INSERT Fact.Sale WITH (TABLOCK)
                        ([City Key], [Customer Key], [Bill To Customer Key], [Stock Item Key], [Invoice Date Key],
                        [Delivery Date Key], [Salesperson Key], [WWI Invoice ID], [Description], Package, Quantity,
                        [Unit Price], [Tax Rate], [Total Excluding Tax], [Tax Amount], Profit, [Total Including Tax],
                        [Total Dry Items], [Total Chiller Items], [Lineage Key])
                    SELECT TOP(@NumberOfSalesPerDay)
                        [City Key], [Customer Key], [Bill To Customer Key], [Stock Item Key], @DateCounter,
                        DATEADD(day, 1, @DateCounter), [Salesperson Key], [WWI Invoice ID], [Description], Package, Quantity,
                        [Unit Price], [Tax Rate], [Total Excluding Tax], [Tax Amount], Profit, [Total Including Tax],
                        [Total Dry Items], [Total Chiller Items], @LineageKey
                    FROM Fact.Sale
                    WHERE [Sale Key] > @StartingSaleKey AND [Invoice Date Key] >= '2013-01-01'
                    ORDER BY [Sale Key];
                    SET @DateCounter = DATEADD(day, 1, @DateCounter);
                END;
                RAISERROR('Compressing all open Rowgroups', 0, 1) WITH NOWAIT;
                ALTER INDEX CCX_Fact_Sale ON Fact.Sale REORGANIZE WITH (COMPRESS_ALL_ROW_GROUPS = ON);
                UPDATE Integration.Lineage SET [Data Load Completed] = SYSDATETIME(), [Was Successful] = 1;
                RAISERROR('Adding Constraints', 0, 1) WITH NOWAIT;
                ALTER TABLE [Fact].[Sale] ADD CONSTRAINT {Quote(this.PrimaryKey)} PRIMARY KEY NONCLUSTERED ({primaryColumns});
                {references}
                RAISERROR('Adding Non-clustered Indexes', 0, 1) WITH NOWAIT;
                {indexes}
                RETURN 0;
            END;
            """;
    }

    private static string Quote(string identifier)=>identifier is {Length:>0 and <=128}?SqlServerSchemaScript.Quote(identifier)
        :throw new NotSupportedException("大規模売上表の SQL 識別子が不正です。");
}
