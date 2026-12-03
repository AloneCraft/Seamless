using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerFullTextConfiguration(string Catalog,SqlServerFullTextConfiguration.Index[] Indexes,
    SqlServerFullTextConfiguration.Search[] Searches){
    internal sealed record Index(string Schema,string Table,string KeyIndex,string[] Columns);
    internal sealed record Search(string Name,SqlServerTransactionalProcedure Procedure);
    private const string Schema="Application";
    private const string Procedure="Configuration_ApplyFullTextIndexing";

    internal static SqlServerFullTextConfiguration? Read(RoutineCatalog routine,ProcedureStatementBody procedure){
        if(routine.SchemaName!=Schema||routine.Name!=Procedure||procedure.Parameters.Count!=0){return null;}
        var literals=CommandsIn(procedure);
        if(literals.Length!=15||Parse(literals[0].Value) is not CreateFullTextCatalogStatement{
            Name.Value:var catalog,IsDefault:true,Path:null,Owner:null,FileGroup:null,Options.Count:0}){return null;}
        var indexes=new List<Index>();
        foreach(var literal in literals.Skip(1).Take(4)){
            if(Parse(literal.Value) is not CreateFullTextIndexStatement{
                OnName.Identifiers:[var schema,var table],KeyIndexName.Value:var key,
                FullTextIndexColumns:var columns,CatalogAndFileGroup:null,
                Options:[ChangeTrackingFullTextIndexOption{Value:ChangeTrackingOption.Auto}]
            }||columns.Any(static column=>column.TypeColumn is not null||column.LanguageTerm is not null||column.StatisticalSemantics)){
                return null;
            }
            indexes.Add(new(schema.Value,table.Value,key,columns.Select(static column=>column.Name.Value).ToArray()));
        }
        var searches=new List<Search>();
        for(var offset=5;offset<literals.Length;offset+=2){
            if(Parse(literals[offset].Value) is not DropProcedureStatement{IsIfExists:true,Objects:[{Identifiers:[{Value:"Website"},var name]}]}
                ||Parse(literals[offset+1].Value) is not CreateProcedureStatement{
                    ProcedureReference.Name.Identifiers:[{Value:"Website"},var created]} search
                ||created.Value!=name.Value||SqlServerTransactionalProcedure.ReadFullTextJson(name.Value,search) is not{} program){
                return null;
            }
            searches.Add(new(name.Value,program));
        }
        var configuration=new SqlServerFullTextConfiguration(catalog,indexes.ToArray(),searches.ToArray());
        try{
            if(Parse(configuration.ToSql(Schema,Procedure)) is not ProcedureStatementBody rebuilt){return null;}
            var commands=CommandsIn(rebuilt);
            if(commands.Length!=literals.Length){return null;}
            for(var index=0;index<commands.Length;index++){
                if(Parse(literals[index].Value) is not{} original||Parse(commands[index].Value) is not{} generated
                    ||!SqlServerTemporalChangeProgram.SameDefinition(original,generated,null)){return null;}
            }
            var originalValues=literals.Select(static literal=>literal.Value).ToArray();
            try{
                for(var index=0;index<literals.Length;index++){literals[index].Value=commands[index].Value;}
                return SqlServerTemporalChangeProgram.SameDefinition(procedure.StatementList,rebuilt.StatementList,null)?configuration:null;
            }finally{
                for(var index=0;index<literals.Length;index++){literals[index].Value=originalValues[index];}
            }
        }catch(NotSupportedException){return null;}
    }

    private static StringLiteral[] CommandsIn(ProcedureStatementBody procedure){
        var walker=new DynamicCommands();
        procedure.StatementList.Accept(walker);
        return walker.Statements.ToArray();
    }

    private sealed class DynamicCommands:TSqlFragmentVisitor{
        internal List<StringLiteral> Statements{get;}=[];
        public override void ExplicitVisit(SetVariableStatement node){
            if(node is{Variable.Name:"@SQL",Expression:StringLiteral{IsNational:true} sql}){this.Statements.Add(sql);}
        }
    }

    private static TSqlStatement? Parse(string sql){
        using var reader=new StringReader(sql);
        var result=new TSql180Parser(true).Parse(reader,out var errors);
        return errors.Count==0&&result is TSqlScript{Batches:[{Statements:[var command]}]}?command:null;
    }

    internal string ToSql(string schema,string name){
        if(schema!=Schema||name!=Procedure||this.Indexes is not{Length:4}||this.Indexes.Any(static index=>index is null)
            ||this.Searches is not{Length:5}||this.Searches.Any(static search=>search is null||search.Procedure is null)
            ||this.Searches.Select(static search=>search.Name).Distinct().Count()!=5){
            throw Invalid();
        }
        var indexCommands=this.Indexes.Select(index=>{
            if(index.Columns is not{Length:>0}||!SimpleIdentifier(index.Schema)||!SimpleIdentifier(index.Table)){throw Invalid();}
            var relation=Q(index.Schema)+"."+Q(index.Table);
            var columns=string.Join(", ",index.Columns.Select(Q));
            var create=$"CREATE FULLTEXT INDEX ON {relation} ({columns}) KEY INDEX {Q(index.KeyIndex)} WITH CHANGE_TRACKING AUTO;";
            var objectName=(index.Schema==Schema?Q(index.Schema):index.Schema)+"."+index.Table;
            return $"""
                IF NOT EXISTS (SELECT 1 FROM sys.fulltext_indexes AS fti WHERE fti.object_id = OBJECT_ID({N(objectName)}))
                BEGIN
                    {Execute(create)}
                END;
                """;
        });
        var searchCommands=this.Searches.Select(search=>Execute("DROP PROCEDURE IF EXISTS [Website]."+Q(search.Name)+";")
            +"\n"+Execute(search.Procedure.ToFullTextJsonSql(search.Name)));
        return $"""
            CREATE PROCEDURE [Application].[Configuration_ApplyFullTextIndexing] WITH EXECUTE AS OWNER AS
            BEGIN
                IF SERVERPROPERTY(N'IsFullTextInstalled') = 0
                BEGIN
                    PRINT N'Warning: Full text options cannot be configured because full text indexing is not installed.';
                END ELSE BEGIN
                    DECLARE @SQL nvarchar(max) = N'';
                    IF NOT EXISTS (SELECT 1 FROM sys.fulltext_catalogs WHERE name = {N(this.Catalog)})
                    BEGIN
                        {Execute($"CREATE FULLTEXT CATALOG {Q(this.Catalog)} AS DEFAULT;")}
                    END;
                    {string.Join("\n",indexCommands.Concat(searchCommands))}
                    PRINT N'Full text successfully enabled';
                END;
            END;
            """;
    }

    private static string Execute(string command)=>"SET @SQL = "+N(command)+";\nEXECUTE (@SQL);";
    private static string N(string text)=>"N'"+text.Replace("'","''",StringComparison.Ordinal)+"'";
    private static string Q(string text)=>text is{Length:>0 and <=128}?SqlServerSchemaScript.Quote(text):throw Invalid();
    private static bool SimpleIdentifier(string text)=>text is{Length:>0 and <=128}
        &&text.All(static character=>char.IsAsciiLetterOrDigit(character)||character=='_');
    private static NotSupportedException Invalid()=>new("全文検索のカタログ、索引または検索手続きが不正です。");
}
