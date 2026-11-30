using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerColumnstoreMaintenance(SqlServerColumnstoreMaintenance.Index[] Nonclustered,
    SqlServerColumnstoreMaintenance.Index Clustered,string PrimaryKey,string[] KeyColumns,string[] Notices){
    internal sealed record Index(string Schema,string Table,string Name,string[] Columns);
    private const string Procedure="Configuration_ApplyColumnstoreIndexing";

    internal static SqlServerColumnstoreMaintenance? Read(RoutineCatalog routine,ProcedureStatementBody procedure,Action<string>? report=null){
        if(routine.SchemaName!="Application"||routine.Name!=Procedure||procedure.Parameters.Count!=0){return null;}
        var body=new Body();
        procedure.Accept(body);
        if(body.Commands is not [var first,var second,_,var add,var clustered,_]||body.Notices.Count!=3||
            ReadIndex(first.Value,false) is not{} firstIndex||ReadIndex(second.Value,false) is not{} secondIndex||
            ReadIndex(clustered.Value,true) is not{} clusteredIndex||
            Parse(add.Value) is not [AlterTableAddTableElementStatement{Definition.TableConstraints:[UniqueConstraintDefinition primary]}]||
            primary.Columns.Any(static item=>item.SortOrder!=SortOrder.NotSpecified||item.Column.MultiPartIdentifier.Identifiers.Count!=1)){
            return null;
        }
        var plan=new SqlServerColumnstoreMaintenance([firstIndex,secondIndex],clusteredIndex,primary.ConstraintIdentifier.Value,
            primary.Columns.Select(static item=>item.Column.MultiPartIdentifier.Identifiers[0].Value).ToArray(),body.Notices.ToArray());
        string[] commands;
        try{commands=plan.Commands();}catch(NotSupportedException){return null;}
        var originals=body.Commands.Select(static item=>item.Value).ToArray();
        for(var index=0;index<commands.Length;index++){
            if(Parse(originals[index]) is not [var source]||Parse(commands[index]) is not [var generated]||
                !SqlServerTemporalChangeProgram.SameDefinition(source,generated,report)){return null;}
        }
        try{
            for(var index=0;index<commands.Length;index++){body.Commands[index].Value=commands[index];}
            if(Parse(plan.ToSql(routine.SchemaName,routine.Name)) is not [ProcedureStatementBody restored]){return null;}
            var rebuilt=new Body();
            restored.Accept(rebuilt);
            foreach(var literal in body.ArchiveFragments.Concat(rebuilt.ArchiveFragments)){literal.Node.Value=literal.Value.Replace("\r\n","\n");}
            return SqlServerTemporalChangeProgram.SameDefinition(procedure,restored,report)?plan:null;
        }finally{
            for(var index=0;index<commands.Length;index++){body.Commands[index].Value=originals[index];}
            foreach(var literal in body.ArchiveFragments){literal.Node.Value=literal.Value;}
        }
    }

    private static Index? ReadIndex(string command,bool clustered)=>
        Parse(command) is [CreateColumnStoreIndexStatement{OnName.Identifiers:[var schema,var table],Name.Value:var name} store]&&
        store.Clustered==clustered&&store.Columns.All(static item=>item.MultiPartIdentifier.Identifiers.Count==1)
        ?new(schema.Value,table.Value,name,store.Columns.Select(static item=>item.MultiPartIdentifier.Identifiers[0].Value).ToArray()):null;

    internal string ToSql(string schema,string name){
        if(schema!="Application"||name!=Procedure||this.Notices is not [var unsupported,var applied,var failed]||
            this.Nonclustered is not [var first,var second]){
            throw new NotSupportedException("列ストア構成の対象または通知が不正です。");
        }
        var commands=this.Commands();
        return $"""
            CREATE PROCEDURE [Application].{Quote(name)} WITH EXECUTE AS OWNER AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                IF SERVERPROPERTY(N'IsXTPSupported') = 0
                BEGIN PRINT {Text(unsupported)}; END
                ELSE BEGIN
                    DECLARE @SQL nvarchar(max) = N'';
                    BEGIN TRY;
                        BEGIN TRAN;
                        SET @SQL = N'';
                        SELECT @SQL += N'
            ALTER INDEX [' + i.name + N'] ON [' + schema_name(o.schema_id) + N'].[' + o.name + N'] REBUILD PARTITION = ALL WITH (PAD_INDEX = OFF, STATISTICS_NORECOMPUTE = OFF, SORT_IN_TEMPDB = OFF, ONLINE = OFF, ALLOW_ROW_LOCKS = ON, ALLOW_PAGE_LOCKS = ON, DATA_COMPRESSION = PAGE);  '
                        FROM sys.indexes i JOIN sys.tables o ON i.object_id=o.object_id
                        WHERE o.temporal_type = 1 AND i.type=1;
                        EXECUTE (@SQL);
                        {NonclusteredIndex(first,commands[0])}
                        {NonclusteredIndex(second,commands[1])}
                        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = {Text(this.Clustered.Name)})
                        BEGIN
                            {string.Join("\n",commands.Skip(2).Select(command=>$"SET @SQL = {Text(command)}; EXECUTE (@SQL);"))}
                            PRINT {Text(applied)};
                        END;
                        COMMIT;
                    END TRY
                    BEGIN CATCH PRINT {Text(failed)}; THROW; END CATCH;
                END;
            END;
            """;

        static string NonclusteredIndex(Index index,string sql)=>$"""
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = {Text(index.Name)})
            BEGIN
                SET @SQL = {Text(sql)};
                SET @SQL += N';';
                EXECUTE (@SQL);
            END;
            """;
    }

    private string[] Commands(){
        if(this.Nonclustered is not [var first,var second]||first is not {Columns.Length:>0}||second is not {Columns.Length:>0}||
            this.Clustered is not {Columns.Length:0}||this.KeyColumns is not {Length:>0}){
            throw new NotSupportedException("列ストアの索引または主キー列が不正です。");
        }
        var table=Relation(this.Clustered);
        var store=Quote(this.Clustered.Name);
        var key=Quote(this.PrimaryKey);
        return [Create(first),Create(second),
            $"ALTER TABLE {table} DROP CONSTRAINT {key};",
            $"ALTER TABLE {table} ADD CONSTRAINT {key} PRIMARY KEY NONCLUSTERED ({string.Join(",",this.KeyColumns.Select(Quote))});",
            $"CREATE CLUSTERED COLUMNSTORE INDEX {store} ON {table};",
            $"ALTER INDEX {store} ON {table} REORGANIZE WITH (COMPRESS_ALL_ROW_GROUPS = ON);"];

        static string Create(Index index)=>$"CREATE NONCLUSTERED COLUMNSTORE INDEX {Quote(index.Name)} ON {Relation(index)} ({string.Join(",",index.Columns.Select(Quote))})";
        static string Relation(Index index)=>Quote(index.Schema)+"."+Quote(index.Table);
    }

    private static string Text(string value)=>value is not null?"N'"+value.Replace("'","''",StringComparison.Ordinal)+"'"
        :throw new NotSupportedException("列ストア構成の通知が不正です。");
    private static string Quote(string value)=>value is{Length:>0 and <=128}?SqlServerSchemaScript.Quote(value)
        :throw new NotSupportedException("列ストア構成の識別子が不正です。");
    private static IList<TSqlStatement>? Parse(string sql){
        using var text=new StringReader(sql);
        return new TSql170Parser(true).Parse(text,out var errors) is TSqlScript{Batches:[var batch]}&&errors.Count==0?batch.Statements:null;
    }

    private sealed class Body:TSqlFragmentVisitor{
        internal List<StringLiteral> Commands{get;}=[];
        internal List<string> Notices{get;}=[];
        internal List<(StringLiteral Node,string Value)> ArchiveFragments{get;}=[];

        public override void ExplicitVisit(StringLiteral node){
            if(node.Value.TrimStart('\r','\n').StartsWith("ALTER INDEX [",StringComparison.Ordinal)){
                this.ArchiveFragments.Add((node,node.Value));
            }
        }

        public override void ExplicitVisit(SetVariableStatement node){
            if(node.Variable.Name=="@SQL"&&node.Expression is StringLiteral{IsNational:true,Value.Length:>0} literal&&
                node.AssignmentKind==AssignmentKind.Equals){
                this.Commands.Add(literal);
            }
        }

        public override void ExplicitVisit(PrintStatement node){
            if(node.Expression is StringLiteral{IsNational:true} literal){this.Notices.Add(literal.Value);}
        }
    }
}
