using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerPartitionedColumnstoreConfiguration(string Function,string Scheme,DateOnly[] Boundaries,
    string CloudFileGroup,string LocalFileGroup,SqlServerPartitionedColumnstoreConfiguration.Fact[] Facts,string[] Notices){
    internal sealed record Fact(string Table,string Columnstore,string PrimaryKey,string[] PrimaryKeyColumns,
        string? PartitionColumn,Index[] Indexes);
    internal sealed record Index(string Name,string Column,bool ExplicitAscending);

    internal static SqlServerPartitionedColumnstoreConfiguration? Read(ProcedureStatementBody procedure,RoutineCatalog routine){
        if(routine.SchemaName!="Application"||procedure.Parameters.Count!=0){return null;}
        var literals=new BodyLiterals();
        procedure.Accept(literals);
        if(literals.Commands is not [var createFunction,var createCloudScheme,var createLocalScheme,var createIndexes]||literals.Notices.Count!=5
            ||Parse(createFunction.Value) is not [CreatePartitionFunctionStatement{Name.Value:var function,BoundaryValues:var values}]
            ||Parse(createCloudScheme.Value) is not [CreatePartitionSchemeStatement{Name.Value:var scheme,FileGroups:[var cloud]}]
            ||Parse(createLocalScheme.Value) is not [CreatePartitionSchemeStatement{FileGroups:[var local]}]
            ||Parse(createIndexes.Value) is not {Count:>0} indexStatements){return null;}
        var dates=new List<DateOnly>();
        foreach(var value in values){
            if(value is not StringLiteral{IsNational:true,Value:var date}||
                !DateOnly.TryParseExact(date,"yyyyMMdd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var day)){return null;}
            dates.Add(day);
        }
        var facts=new List<Fact>();
        foreach(var group in indexStatements.GroupBy(TableName)){
            if(group.Key is not{} table||group.OfType<CreateColumnStoreIndexStatement>().ToArray() is not [var store]
                ||group.OfType<AlterTableAddTableElementStatement>().ToArray() is not [{Definition.TableConstraints:[UniqueConstraintDefinition primary]}]
                ||ReadKey(primary.Columns) is not{} primaryColumns){return null;}
            var partitioned=group.OfType<CreateIndexStatement>().Where(static item=>item.Clustered==true).ToArray();
            if(partitioned.Length>1){return null;}
            string? partitionColumn=null;
            if(partitioned is [var partition]){
                if(ReadKey(partition.Columns) is not [var column]){return null;}
                partitionColumn=column;
            }
            var indexes=new List<Index>();
            foreach(var index in group.OfType<CreateIndexStatement>().Where(static item=>item.Clustered!=true)){
                if(index.Columns is not [{Column.MultiPartIdentifier.Identifiers:[var column],SortOrder:var order}]
                    ||order==SortOrder.Descending){return null;}
                indexes.Add(new(index.Name.Value,column.Value,order==SortOrder.Ascending));
            }
            facts.Add(new(table,store.Name.Value,primary.ConstraintIdentifier.Value,primaryColumns,partitionColumn,indexes.ToArray()));
        }
        var program=new SqlServerPartitionedColumnstoreConfiguration(function,scheme,dates.ToArray(),cloud.Value,local.Value,facts.ToArray(),literals.Notices.ToArray());
        string[] commands;
        try{commands=program.Commands();}catch(NotSupportedException){return null;}
        var original=literals.Commands.Select(static item=>item.Value).ToArray();
        for(var i=0;i<commands.Length;i++){
            if(Parse(original[i]) is not{} before||Parse(commands[i]) is not{} after||before.Count!=after.Count
                ||!before.Zip(after).All(static pair=>SqlServerTemporalChangeProgram.SameDefinition(pair.First,pair.Second,null))){return null;}
        }
        try{
            for(var i=0;i<commands.Length;i++){literals.Commands[i].Value=commands[i];}
            return Parse(program.ToSql(routine.SchemaName,routine.Name)) is [ProcedureStatementBody restored]
                &&SqlServerTemporalChangeProgram.SameDefinition(procedure,restored,null)?program:null;
        }finally{
            for(var i=0;i<commands.Length;i++){literals.Commands[i].Value=original[i];}
        }
    }

    private static string[]? ReadKey(IList<ColumnWithSortOrder> columns)=>columns.All(static column=>column.SortOrder==SortOrder.NotSpecified
        &&column.Column?.MultiPartIdentifier?.Identifiers.Count==1)
        ?columns.Select(static column=>column.Column.MultiPartIdentifier.Identifiers[0].Value).ToArray():null;
    private static string? TableName(TSqlStatement statement){
        var name=statement switch{
            DropIndexStatement{DropIndexClauses:[DropIndexClause drop]}=>drop.Object,
            AlterTableStatement alter=>alter.SchemaObjectName,
            CreateIndexStatement index=>index.OnName,
            CreateColumnStoreIndexStatement store=>store.OnName,
            _=>null
        };
        return name is SchemaObjectName{Identifiers:[{Value:"Fact"},var table]}?table.Value:null;
    }

    private static IList<TSqlStatement>? Parse(string sql){
        using var reader=new StringReader(sql);
        var fragment=new TSql170Parser(true).Parse(reader,out var errors);
        return errors.Count==0&&fragment is TSqlScript{Batches:[var batch]}?batch.Statements:null;
    }

    internal string ToSql(string schema,string name){
        if(schema!="Application"||this.Notices is not [var unsupported,var functionNotice,var schemeNotice,var applied,var failure]){
            throw new NotSupportedException("パーティション構成手続きのスキーマまたは通知が不正です。");
        }
        var commands=this.Commands();
        return $"""
            CREATE PROCEDURE [Application].{Quote(name)} WITH EXECUTE AS OWNER AS BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                IF SERVERPROPERTY(N'IsXTPSupported') = 0
                BEGIN PRINT N{Text(unsupported)}; END
                ELSE BEGIN
                    DECLARE @SQL nvarchar(max) = N'';
                    BEGIN TRY;
                        IF NOT EXISTS (SELECT 1 FROM sys.partition_functions WHERE name = N{Text(this.Function)})
                        BEGIN SET @SQL = N{Text(commands[0])}; EXECUTE (@SQL); PRINT N{Text(functionNotice)}; END;
                        IF NOT EXISTS (SELECT 1 FROM sys.partition_schemes WHERE name = N{Text(this.Scheme)})
                        BEGIN
                            IF SERVERPROPERTY('EngineEdition') = 5 SET @SQL = N{Text(commands[1])};
                            IF SERVERPROPERTY('EngineEdition') != 5 SET @SQL = N{Text(commands[2])};
                            EXECUTE (@SQL); PRINT N{Text(schemeNotice)};
                        END;
                        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N{Text(this.Facts[0].Columnstore)})
                        BEGIN
                            BEGIN TRAN;
                            SET @SQL = N{Text(commands[3])}; EXECUTE (@SQL);
                            COMMIT;
                            PRINT N{Text(applied)};
                        END;
                    END TRY
                    BEGIN CATCH PRINT N{Text(failure)}; THROW; END CATCH;
                END;
            END;
            """;
    }

    private string[] Commands(){
        if(this.Boundaries is not{Length:>0}||!this.Boundaries.AsSpan().SequenceEqual(this.Boundaries.Order().Distinct().ToArray())
            ||this.Facts is not{Length:>0}||this.Facts.Any(static fact=>fact is null)
            ||this.Facts.Select(static fact=>fact.Table).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=this.Facts.Length){
            throw new NotSupportedException("パーティション境界または対象ファクト表が不正です。");
        }
        var function=Quote(this.Function);
        var scheme=Quote(this.Scheme);
        var dates=string.Join(",",this.Boundaries.Select(static day=>"N"+Text(day.ToString("yyyyMMdd",CultureInfo.InvariantCulture))));
        return [$"CREATE PARTITION FUNCTION {function}(date) AS RANGE RIGHT FOR VALUES ({dates});",
            $"CREATE PARTITION SCHEME {scheme} AS PARTITION {function} ALL TO ({Quote(this.CloudFileGroup)});",
            $"CREATE PARTITION SCHEME {scheme} AS PARTITION {function} ALL TO ({Quote(this.LocalFileGroup)});",
            string.Join("\n",this.Facts.Select(FactSql))];

        string FactSql(Fact fact){
            if(fact.PrimaryKeyColumns is not{Length:>0}||fact.Indexes is null||fact.Indexes.Any(static index=>index is null)){
                throw new NotSupportedException("ファクト表の索引または主キー列が不正です。");
            }
            var table="[Fact]."+Quote(fact.Table);
            var columnstore=Quote(fact.Columnstore);
            var key=Quote(fact.PrimaryKey);
            var keys=string.Join(",",fact.PrimaryKeyColumns.Select(Quote));
            var commands=fact.Indexes.Select(index=>$"DROP INDEX {Quote(index.Name)} ON {table};").ToList();
            commands.Add($"ALTER TABLE {table} DROP CONSTRAINT {key};");
            if(fact.PartitionColumn is{} date){
                var column=Quote(date);
                var partition=$" ON {scheme}({column})";
                commands.Add($"CREATE CLUSTERED INDEX {columnstore} ON {table} ({column}){partition};");
                commands.Add($"CREATE CLUSTERED COLUMNSTORE INDEX {columnstore} ON {table} WITH (DROP_EXISTING = ON){partition};");
                commands.Add($"ALTER TABLE {table} ADD CONSTRAINT {key} PRIMARY KEY NONCLUSTERED ({keys}){partition};");
                commands.AddRange(fact.Indexes.Select(index=>$"CREATE NONCLUSTERED INDEX {Quote(index.Name)} ON {table} ({Quote(index.Column)}"+
                    (index.ExplicitAscending?" ASC":"")+$"){partition};"));
            }else{
                if(fact.Indexes.Length!=0){throw new NotSupportedException("非パーティション表の副索引を復元できません。");}
                commands.Add($"ALTER TABLE {table} ADD CONSTRAINT {key} PRIMARY KEY NONCLUSTERED ({keys});");
                commands.Add($"CREATE CLUSTERED COLUMNSTORE INDEX {columnstore} ON {table};");
            }
            return string.Join("\n",commands);
        }
    }

    private static string Quote(string name)=>name is{Length:>0 and <=128}?SqlServerSchemaScript.Quote(name)
        :throw new NotSupportedException("パーティション構成の SQL 識別子が不正です。");
    private static string Text(string text)=>text is not null?"'"+text.Replace("'","''",StringComparison.Ordinal)+"'"
        :throw new NotSupportedException("パーティション構成の通知が不正です。");

    private sealed class BodyLiterals:TSqlFragmentVisitor{
        internal List<StringLiteral> Commands{get;}=[];
        internal List<string> Notices{get;}=[];
        public override void ExplicitVisit(SetVariableStatement node){
            if(node.Expression is StringLiteral literal){this.Commands.Add(literal);}
        }
        public override void ExplicitVisit(PrintStatement node){
            if(node.Expression is StringLiteral literal){this.Notices.Add(literal.Value);}
        }
    }
}
