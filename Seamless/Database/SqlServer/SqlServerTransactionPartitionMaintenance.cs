using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerTransactionPartitionMaintenance(
    SqlServerTransactionPartitionMaintenance.Function[] Functions,
    SqlServerTransactionPartitionMaintenance.Scheme[] Schemes,
    SqlServerTransactionPartitionMaintenance.Table[] Tables){
    internal sealed record Function(string Name,bool IncludesTime,DateOnly[] Boundaries);
    internal sealed record Scheme(string Name,string Function,string CloudFilegroup,string LocalFilegroup);
    internal sealed record Table(string Schema,string Name,string PrimaryKey,string KeyColumn,string ClusteredIndex,
        string Scheme,string PartitionColumn,Index[] OtherIndexes);
    internal sealed record Index(string Name,string Column);
    private const string Schema="Application";
    private const string Procedure="Configuration_ApplyPartitioning";

    internal static SqlServerTransactionPartitionMaintenance? Read(RoutineCatalog routine,ProcedureStatementBody procedure){
        if(routine.SchemaName!=Schema||routine.Name!=Procedure||procedure.Parameters.Count!=0){return null;}
        var literals=CommandsIn(procedure);
        if(literals.Length<=6){return null;}
        var statements=literals.Select(static literal=>Parse(literal.Value)).ToArray();
        var functions=new List<Function>();
        foreach(var item in statements.Take(2)){
            if(item is not CreatePartitionFunctionStatement{Name.Value:var name,ParameterType.DataType:SqlDataTypeReference{
                SqlDataTypeOption:SqlDataTypeOption.Date or SqlDataTypeOption.DateTime,Parameters.Count:0} type,
                Range:PartitionFunctionRange.Right,BoundaryValues:var boundaries}){return null;}
            var dates=new List<DateOnly>();
            foreach(var boundary in boundaries){
                if(boundary is not StringLiteral{Value:var value,IsNational:true}
                    ||!DateOnly.TryParseExact(value,"yyyyMMdd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var date)){return null;}
                dates.Add(date);
            }
            functions.Add(new(name,type.SqlDataTypeOption==SqlDataTypeOption.DateTime,dates.ToArray()));
        }
        var schemes=new List<Scheme>();
        for(var index=2;index<6;index+=2){
            if(statements[index] is not CreatePartitionSchemeStatement{IsAll:true,Name.Value:var name,PartitionFunction.Value:var function,FileGroups:[var cloud]}
                ||statements[index+1] is not CreatePartitionSchemeStatement{IsAll:true,Name.Value:var localName,
                    PartitionFunction.Value:var localFunction,FileGroups:[var local]}
                ||name!=localName||function!=localFunction){return null;}
            schemes.Add(new(name,function,cloud.Value,local.Value));
        }
        var tables=new List<Table>();
        var indexes=statements.Skip(6).ToArray();
        for(var start=0;start<indexes.Length;){
            if(indexes.Length-start<3||indexes[start] is not AlterTableDropTableElementStatement{
                SchemaObjectName.Identifiers:[var schema,var table],
                AlterTableDropTableElements:[{Name.Value:var key}]}
                ||indexes[start+1] is not AlterTableAddTableElementStatement{
                    Definition.TableConstraints:[UniqueConstraintDefinition{
                        ConstraintIdentifier.Value:var restoredKey,Columns:[{Column.MultiPartIdentifier.Identifiers:[var keyColumn]}],
                        IsPrimaryKey:true,Clustered:false}]}
                ||restoredKey!=key
                ||indexes[start+2] is not CreateIndexStatement{Clustered:true,Name.Value:var clustered,
                    OnFileGroupOrPartitionScheme:{Name.Identifier.Value:var scheme,PartitionSchemeColumns:[var partitionColumn]}}){
                return null;
            }
            start+=3;
            var other=new List<Index>();
            while(start<indexes.Length&&indexes[start] is CreateIndexStatement index&&index.Clustered!=true){
                if(index.Columns is not [{Column.MultiPartIdentifier.Identifiers:[var column],SortOrder:SortOrder.NotSpecified}]){return null;}
                other.Add(new(index.Name.Value,column.Value));
                start++;
            }
            tables.Add(new(schema.Value,table.Value,key,keyColumn.Value,clustered,scheme,partitionColumn.Value,other.ToArray()));
        }
        var model=new SqlServerTransactionPartitionMaintenance(functions.ToArray(),schemes.ToArray(),tables.ToArray());
        try{
            if(Parse(model.ToSql(routine.SchemaName,routine.Name)) is not ProcedureStatementBody rebuilt
                ||CommandsIn(rebuilt) is not{} restored||restored.Length!=literals.Length){return null;}
            for(var index=0;index<literals.Length;index++){
                if(statements[index] is not{} original||Parse(restored[index].Value) is not{} after
                    ||!SqlServerTemporalChangeProgram.SameDefinition(original,after,null)){return null;}
            }
            var originalLiterals=literals.Select(static literal=>literal.Value).ToArray();
            try{
                for(var index=0;index<literals.Length;index++){literals[index].Value=restored[index].Value;}
                return SqlServerTemporalChangeProgram.SameDefinition(procedure.StatementList,rebuilt.StatementList,null)?model:null;
            }finally{
                for(var index=0;index<literals.Length;index++){literals[index].Value=originalLiterals[index];}
            }
        }catch(NotSupportedException){return null;}
    }

    private static StringLiteral[] CommandsIn(ProcedureStatementBody procedure){
        var visitor=new DynamicCommands();
        procedure.StatementList.Accept(visitor);
        return visitor.Literals.ToArray();
    }

    private sealed class DynamicCommands:TSqlFragmentVisitor{
        internal List<StringLiteral> Literals{get;}=[];
        public override void ExplicitVisit(SetVariableStatement node){
            if(node is{Variable.Name:"@SQL",Expression:StringLiteral{IsNational:true} sql}){this.Literals.Add(sql);}
        }
    }

    private static TSqlStatement? Parse(string sql){
        using var reader=new StringReader(sql);
        var result=new TSql180Parser(true).Parse(reader,out var errors);
        return errors.Count==0&&result is TSqlScript{Batches:[{Statements:[var command]}]}?command:null;
    }

    internal string ToSql(string schema,string name){
        if(schema!=Schema||name!=Procedure||this.Functions is not{Length:2}||this.Functions.Any(static item=>item is null)
            ||this.Schemes is not{Length:2}||this.Schemes.Any(static item=>item is null)
            ||this.Tables is not{Length:>0}||this.Tables.Any(static item=>item is null)
            ||this.Functions.Select(static item=>item.Name).Distinct().Count()!=this.Functions.Length
            ||this.Schemes.Select(static item=>item.Name).Distinct().Count()!=this.Schemes.Length){
            throw Invalid();
        }
        var functions=this.Functions.Select(function=>{
            if(function.Boundaries is not{Length:>0}||!function.Boundaries.SequenceEqual(function.Boundaries.Order().Distinct())){throw Invalid();}
            var dates=string.Join(", ",function.Boundaries.Select(static day=>N(day.ToString("yyyyMMdd",CultureInfo.InvariantCulture))));
            var type=function.IncludesTime?"datetime":"date";
            var command=$"CREATE PARTITION FUNCTION {Q(function.Name)}({type}) AS RANGE RIGHT FOR VALUES ({dates});";
            return Guard("partition_functions",function.Name,"1",Execute(command));
        });
        var schemes=this.Schemes.Select((scheme,index)=>{
            if(!this.Functions.Any(function=>function.Name==scheme.Function)){throw Invalid();}
            var clause=$"CREATE PARTITION SCHEME {Q(scheme.Name)} AS PARTITION {Q(scheme.Function)} ALL TO ";
            var configuration=$"""
                IF SERVERPROPERTY('EngineEdition') = 5 SET @SQL = {N(clause+$"({Q(scheme.CloudFilegroup)});")};
                IF SERVERPROPERTY('EngineEdition') != 5 SET @SQL = {N(clause+$"({Q(scheme.LocalFilegroup)});")};
                EXECUTE (@SQL);
                """;
            return Guard("partition_schemes",scheme.Name,index==0?"*":"1",configuration);
        });
        var tables=this.Tables.Select(table=>{
            if(!this.Schemes.Any(scheme=>scheme.Name==table.Scheme)||table.OtherIndexes is null
                ||table.OtherIndexes.Any(static index=>index is null)){throw Invalid();}
            var relation=Q(table.Schema)+"."+Q(table.Name);
            var key=Q(table.PrimaryKey);
            var column=Q(table.PartitionColumn);
            var partition=$" ON {Q(table.Scheme)}({column});";
            var commands=new[]{
                $"ALTER TABLE {relation} DROP CONSTRAINT {key};",
                $"ALTER TABLE {relation} ADD CONSTRAINT {key} PRIMARY KEY NONCLUSTERED ({Q(table.KeyColumn)});",
                $"CREATE CLUSTERED INDEX {Q(table.ClusteredIndex)} ON {relation} ({column})"+partition
            }.Concat(table.OtherIndexes.Select(index=>$"CREATE INDEX {Q(index.Name)} ON {relation} ({Q(index.Column)}) WITH (DROP_EXISTING = ON)"+partition));
            return Guard("indexes",table.ClusteredIndex,"1",string.Join("\n",commands.Select(Execute)));
        });
        return $"""
            CREATE PROCEDURE [Application].[Configuration_ApplyPartitioning] WITH EXECUTE AS OWNER AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                IF SERVERPROPERTY(N'IsXTPSupported') = 0
                BEGIN
                    PRINT N'Warning: Partitions are not supported in this edition.';
                END ELSE BEGIN
                    BEGIN TRAN;
                    DECLARE @SQL nvarchar(max) = N'';
                    {string.Join("\n",functions.Concat(schemes).Concat(tables))}
                    COMMIT;
                    PRINT N'Partitioning successfully enabled';
                END;
            END;
            """;
    }

    private static string Guard(string catalog,string name,string columns,string commands)=>
        $"IF NOT EXISTS (SELECT {columns} FROM sys.{catalog} WHERE name = {N(name)})\nBEGIN\n{commands}\nEND;";
    private static string Execute(string command)=>"SET @SQL = "+N(command)+";\nEXECUTE (@SQL);";
    private static string N(string text)=>"N'"+text.Replace("'","''",StringComparison.Ordinal)+"'";
    private static string Q(string text)=>text is{Length:>0 and <=128}?SqlServerSchemaScript.Quote(text):throw Invalid();
    private static NotSupportedException Invalid()=>new("取引表のパーティション構成が不正です。");
}
