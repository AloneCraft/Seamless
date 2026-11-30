using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerStagedFactMigration(string StagingTable,string FactTable,string Alias,string LineageTableName,
    string[] Columns,SqlServerStagedFactMigration.Lookup[] Lookups,string? ReplaceKey,bool Truncate,SqlServerStagedFactMigration.MergePlan? Merge=null){
    internal sealed record Lookup(string Target,string Table,string Alias,string Key,string BusinessKey,string StagingBusinessKey,bool AsOf,
        string? TimeColumn=null);
    internal sealed record MergePlan(string Key,string TargetAlias,string SourceAlias,string[] UpdateColumns);

    internal static SqlServerStagedFactMigration? Read(ProcedureStatementBody procedure,RoutineCatalog routine){
        if(routine.SchemaName!="Integration"||procedure.Parameters.Count!=0||procedure.StatementList.Statements is not [BeginEndBlockStatement block]
            ||block.StatementList.Statements is not [_,_,_,_,UpdateStatement{UpdateSpecification:{
                FromClause.TableReferences:[NamedTableReference{Alias.Value:var alias,SchemaObject.Identifiers:[{Value:"Integration"},var staging]}],
                SetClauses:var assignments}},..,var writer,_,
                UpdateStatement{UpdateSpecification.WhereClause.SearchCondition:BooleanComparisonExpression{SecondExpression:StringLiteral{Value:var lineage}}},_,_]
            ||ReadWrite(writer) is not{} write){return null;}
        string? replaceKey=null;
        var truncate=false;
        if(block.StatementList.Statements.Count==11){
            switch(block.StatementList.Statements[5]){
                case DeleteStatement{DeleteSpecification.WhereClause.SearchCondition:InPredicate{Expression:ColumnReferenceExpression{
                    MultiPartIdentifier.Identifiers:[_,var key]}}}: replaceKey=key.Value;break;
                case TruncateTableStatement:truncate=true;break;
                default:return null;
            }
        }else if(block.StatementList.Statements.Count!=10){return null;}
        var lookups=new List<Lookup>();
        foreach(var entry in assignments){
            if(entry is not AssignmentSetClause{Column.MultiPartIdentifier.Identifiers:[_,var target],
                NewValue:CoalesceExpression{Expressions:[ScalarSubquery{QueryExpression:QuerySpecification{
                    SelectElements:[SelectScalarExpression{Expression:ColumnReferenceExpression{MultiPartIdentifier.Identifiers:[_,var value]}}],
                    FromClause.TableReferences:[NamedTableReference{Alias.Value:var dimensionAlias,SchemaObject.Identifiers:[{Value:"Dimension"},var table]}],
                    WhereClause.SearchCondition:var condition,OrderByClause.OrderByElements:[var order]
                }},IntegerLiteral{Value:"0"}]}}){return null;}
            var asOf=order.SortOrder!=SortOrder.Descending;
            string? timeColumn=null;
            if(asOf){
                if(condition is not BooleanBinaryExpression{FirstExpression:BooleanBinaryExpression{SecondExpression:BooleanComparisonExpression{
                    FirstExpression:ColumnReferenceExpression{MultiPartIdentifier.Identifiers:[_,var time]}}}}){return null;}
                timeColumn=time.Value=="Last Modified When"?null:time.Value;
            }
            while(condition is BooleanBinaryExpression binary){condition=binary.FirstExpression;}
            if(condition is not BooleanComparisonExpression{
                FirstExpression:ColumnReferenceExpression{MultiPartIdentifier.Identifiers:[_,var dimensionKey]},
                SecondExpression:ColumnReferenceExpression{MultiPartIdentifier.Identifiers:[_,var stagingKey]}}){return null;}
            lookups.Add(new(target.Value,table.Value,dimensionAlias,value.Value,dimensionKey.Value,stagingKey.Value,asOf,timeColumn));
        }
        var program=new SqlServerStagedFactMigration(staging.Value,write.Table,alias,lineage,
            write.Columns,lookups.ToArray(),replaceKey,truncate,write.Merge);
        string sql;
        try{sql=program.ToSql(routine.SchemaName,routine.Name);}
        catch(NotSupportedException){return null;}
        using var reader=new StringReader(sql);
        var parsed=new TSql170Parser(true).Parse(reader,out var errors);
        return errors.Count==0&&parsed is TSqlScript{Batches:[{Statements:[ProcedureStatementBody restored]}]}
            &&SqlServerTemporalChangeProgram.SameDefinition(procedure,restored,null)?program:null;
    }

    private static (string Table,string[] Columns,MergePlan? Merge)? ReadWrite(TSqlStatement statement){
        if(statement is InsertStatement{InsertSpecification:{Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Fact"},var fact]},Columns:var columns}}
            &&ReadColumns(columns) is{} inserted){return (fact.Value,inserted,null);}
        if(statement is not MergeStatement{MergeSpecification:{
            Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Fact"},var mergeTable]},TableAlias.Value:var targetAlias,
            TableReference:NamedTableReference{Alias.Value:var sourceAlias},
            SearchCondition:BooleanComparisonExpression{FirstExpression:ColumnReferenceExpression{MultiPartIdentifier.Identifiers:[_,var key]}},
            ActionClauses:[{Action:UpdateMergeAction{SetClauses:var changes}},{Action:InsertMergeAction{Columns:var mergeColumns}}]
        }}||changes.Any(static change=>change is not AssignmentSetClause)||ReadColumns(mergeColumns) is not{} mergeInsert
            ||ReadColumns(changes.Cast<AssignmentSetClause>().Select(static change=>change.Column)) is not{} mergeUpdate){return null;}
        return (mergeTable.Value,mergeInsert,new(key.Value,targetAlias,sourceAlias,mergeUpdate));

        static string[]? ReadColumns(IEnumerable<ColumnReferenceExpression> values)=>values.All(static column=>column.MultiPartIdentifier?.Identifiers.Count==1
            ||column.MultiPartIdentifier?.Identifiers.Count==2)
                ?values.Select(static column=>column.MultiPartIdentifier.Identifiers[^1].Value).ToArray():null;
    }

    internal string ToSql(string schema,string name){
        if(schema!="Integration"||this.Columns is not [..,"Lineage Key"]||this.Columns.Length<2||
            this.Columns.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=this.Columns.Length||
            this.Lookups is not {Length:>0}||this.Lookups.Any(item=>item is null||!this.Columns.Contains(item.Target))||
            this.Lookups.Select(static item=>item.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=this.Lookups.Length||
            this.ReplaceKey is{} replace&&(this.Truncate||!this.Columns.Contains(replace))||this.LineageTableName is not{Length:>0 and <=128}){
            throw new NotSupportedException("ファクト移行の列、キー照合、または入れ替え方法が不正です。");
        }
        var staging="[Integration]."+Quote(this.StagingTable);
        var fact="[Fact]."+Quote(this.FactTable);
        var alias=Quote(this.Alias);
        var lineage="N'"+this.LineageTableName.Replace("'","''",StringComparison.Ordinal)+"'";
        var columns=string.Join(",",this.Columns.Select(Quote));
        var source=string.Join(",",this.Columns.SkipLast(1).Select(Quote));
        var assignments=string.Join(",\n",this.Lookups.Select(item=>{
            var dimension=Quote(item.Alias);
            var time=Quote(item.TimeColumn??"Last Modified When");
            var timing=item.AsOf?$" AND {alias}.{time} > {dimension}.[Valid From] AND {alias}.{time} <= {dimension}.[Valid To]":"";
            var order=item.AsOf?$"{dimension}.[Valid From]":$"{dimension}.[Valid To] DESC";
            return $"{alias}.{Quote(item.Target)} = COALESCE((SELECT TOP(1) {dimension}.{Quote(item.Key)} "+
                $"FROM [Dimension].{Quote(item.Table)} AS {dimension} WHERE {dimension}.{Quote(item.BusinessKey)} = {alias}.{Quote(item.StagingBusinessKey)}"+
                $"{timing} ORDER BY {order}), 0)";
        }));
        var replacement=this.ReplaceKey is{} key?$"DELETE {alias} FROM {fact} AS {alias} WHERE {alias}.{Quote(key)} IN (SELECT {Quote(key)} FROM {staging});"
            :this.Truncate?$"TRUNCATE TABLE {fact};":"";
        var write=this.Merge is{} merge?MergeSql(merge):$"INSERT {fact} ({columns}) SELECT {source}, @LineageKey FROM {staging};";
        return $"""
            CREATE PROCEDURE [Integration].{Quote(name)} WITH EXECUTE AS OWNER AS BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                BEGIN TRAN;
                DECLARE @LineageKey int = (SELECT TOP(1) [Lineage Key] FROM Integration.Lineage
                    WHERE [Table Name] = {lineage} AND [Data Load Completed] IS NULL ORDER BY [Lineage Key] DESC);
                UPDATE {alias} SET {assignments} FROM {staging} AS {alias};
                {replacement}
                {write}
                UPDATE Integration.Lineage SET [Data Load Completed] = SYSDATETIME(), [Was Successful] = 1
                WHERE [Lineage Key] = @LineageKey;
                UPDATE Integration.[ETL Cutoff]
                SET [Cutoff Time] = (SELECT [Source System Cutoff Time] FROM Integration.Lineage WHERE [Lineage Key] = @LineageKey)
                FROM Integration.[ETL Cutoff] WHERE [Table Name] = {lineage};
                COMMIT;
                RETURN 0;
            END;
            """;

        string MergeSql(MergePlan merge){
            if(this.ReplaceKey is not null||this.Truncate||!this.Columns.Contains(merge.Key)||merge.Key=="Lineage Key"
                ||merge.UpdateColumns is not [..,"Lineage Key"]||merge.UpdateColumns.Any(column=>column==merge.Key||!this.Columns.Contains(column))
                ||merge.UpdateColumns.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=merge.UpdateColumns.Length){
                throw new NotSupportedException("ファクト移行の MERGE キーまたは更新列が不正です。");
            }
            var target=Quote(merge.TargetAlias);
            var input=Quote(merge.SourceAlias);
            var key=Quote(merge.Key);
            var updates=string.Join(",",merge.UpdateColumns.Select(column=>$"{target}.{Quote(column)} = {Value(column)}"));
            var values=string.Join(",",this.Columns.Select(Value));
            return $"MERGE {fact} AS {target} USING {staging} AS {input} ON {target}.{key} = {input}.{key}\n"+
                $"WHEN MATCHED THEN UPDATE SET {updates}\nWHEN NOT MATCHED THEN INSERT ({columns}) VALUES ({values});";
            string Value(string column)=>column=="Lineage Key"?"@LineageKey":$"{input}.{Quote(column)}";
        }
    }

    private static string Quote(string name)=>name is{Length:>0 and <=128}
        ?SqlServerSchemaScript.Quote(name):throw new NotSupportedException("ファクト移行の SQL 識別子が不正です。");
}
