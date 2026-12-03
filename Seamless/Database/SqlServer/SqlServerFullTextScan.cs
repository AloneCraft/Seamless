using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;
using Seamless.Database.Transfer;

namespace Seamless.Database.SqlServer;

internal static class SqlServerFullTextScan{
    internal static ExportSourceDefinition Rewrite(ExportSourceDefinition definition,DatabaseCatalog catalog){
        var parser=new TSql180Parser(true);
        var syntax=parser.Parse(new StringReader(definition.Definition),out var errors);
        if(errors.Count!=0){throw new InvalidDataException($"全文検索の全行走査を準備できません。 {definition.Schema}.{definition.Name}");}
        var visitor=new References();
        syntax.Accept(visitor);
        if(visitor.Tables.Count==0&&!visitor.HasPredicate){return definition;}
        var candidateIndex=catalog.ImportedSqlFullText?.Indexes.SingleOrDefault(static index=>
            index.Schema=="HumanResources"&&index.Table=="JobCandidate");
        if(visitor.HasPredicate||!SqlServerTransactionalProcedure.IsFullTextSearch(definition.Schema,definition.Name)||
            candidateIndex is not {Enabled:true,Columns:[{Name:"Resume",Language:1033,TypeColumn:null,StatisticalSemantics:false}]}||
            visitor.Tables.Any(static table=>table is not{
                TableName.Identifiers:[{Value:"HumanResources"},{Value:"JobCandidate"}],
                Columns:[{ColumnType:ColumnType.Wildcard}],Language:VariableReference{Name:"@language"},
                SearchCondition:VariableReference{Name:"@string" or "@searchString"},TopN:null,PropertyName:null,ForPath:false,Alias:not null
            })){
            throw new InvalidDataException($"全文検索を全行走査へ変換できません。 {definition.Schema}.{definition.Name}");
        }
        var sql=definition.Definition;
        foreach(var reference in visitor.Tables.OrderByDescending(static table=>table.StartOffset)){
            var variable=((VariableReference)reference.SearchCondition).Name;
            var text=variable=="@string"
                ?"""
                   CASE WHEN LEFT(@string,8)=N'FORMSOF(' AND RIGHT(@string,2)=N'")' AND CHARINDEX(N'"',@string)>0
                        THEN SUBSTRING(@string,CHARINDEX(N'"',@string)+1,LEN(@string)-CHARINDEX(N'"',@string)-2)
                        WHEN LEFT(@string,1)=N'"' AND RIGHT(@string,1)=N'"' AND LEN(@string)>=2
                        THEN SUBSTRING(@string,2,LEN(@string)-2)
                        ELSE @string END
                   """
                :variable;
            var scan=$"""
                (SELECT candidate.[JobCandidateID] AS [KEY], 1000 AS [RANK]
                 FROM [HumanResources].[JobCandidate] AS candidate
                 CROSS APPLY (VALUES(CONVERT(xml,candidate.[Resume]))) AS untyped(resume)
                 WHERE EXISTS(
                    SELECT 1 FROM untyped.resume.nodes('//text()') AS body(part)
                    WHERE NULLIF(({text}),N'') IS NOT NULL
                      AND CHARINDEX(({text}) COLLATE Latin1_General_100_CI_AI,
                          body.part.value('.', 'nvarchar(max)') COLLATE Latin1_General_100_CI_AI)>0
                 )) AS {SqlServerSchemaScript.Quote(reference.Alias!.Value)}
                """;
            sql=sql.Remove(reference.StartOffset,reference.FragmentLength).Insert(reference.StartOffset,scan);
        }
        return definition with{Definition=sql};
    }

    private sealed class References:TSqlFragmentVisitor{
        internal List<FullTextTableReference> Tables{get;}=[];
        internal bool HasPredicate{get;private set;}
        public override void ExplicitVisit(FullTextTableReference node)=>this.Tables.Add(node);
        public override void ExplicitVisit(FullTextPredicate node)=>this.HasPredicate=true;
    }
}
