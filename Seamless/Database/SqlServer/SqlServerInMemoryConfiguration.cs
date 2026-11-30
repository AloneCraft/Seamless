using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerInMemoryConfiguration(SqlServerInMemoryConfiguration.StagingTable[] Tables,string UnsupportedNotice,string FailureNotice){
    internal sealed record Column(string Name,SqlDataTypeOption Type,int[] Arguments,bool Max,bool Nullable,bool Identity);
    internal sealed record StagingTable(string Name,Column[] Columns,string PrimaryKey,string KeyColumn,int? AttachedColumn);

    private const string FileGroup="WWIDW_InMemory_Data";
    private const string AddFilePrefix="ALTER DATABASE CURRENT ADD FILE (name = N'WWIDW_InMemory_Data_1', filename = '";
    private const string AddFileSuffix="') TO FILEGROUP WWIDW_InMemory_Data;";
    private const string AddGroup="ALTER DATABASE CURRENT ADD FILEGROUP WWIDW_InMemory_Data CONTAINS MEMORY_OPTIMIZED_DATA;";
    private const string EnableSnapshot="ALTER DATABASE CURRENT SET MEMORY_OPTIMIZED_ELEVATE_TO_SNAPSHOT = ON;";

    internal static SqlServerInMemoryConfiguration? Read(ProcedureStatementBody procedure,RoutineCatalog routine,Action<string>? report=null){
        if(routine is not {SchemaName:"Application",Name:"Configuration_EnableInMemory",Parameters.Count:0}){return null;}
        var literals=new BodyLiterals();
        procedure.Accept(literals);
        if(literals.Assignments.Count<5||literals.Notices is not [var unsupported,var failure]
            ||literals.Assignments[1] is not BinaryExpression{
                BinaryExpressionType:BinaryExpressionType.Add,SecondExpression:StringLiteral tail,
                FirstExpression:BinaryExpression{BinaryExpressionType:BinaryExpressionType.Add,FirstExpression:StringLiteral head,
                    SecondExpression:VariableReference{Name:"@MemoryOptimizedFilegroupFolder"}}
            }||!SameSql(head.Value+"filename"+tail.Value,AddFilePrefix+"filename"+AddFileSuffix,report)){return null;}
        var statements=literals.Assignments.Where((_,index)=>index!=1).OfType<StringLiteral>().ToArray();
        if(statements.Length+1!=literals.Assignments.Count||statements.Length%2!=0){return null;}
        var tables=new List<StagingTable>();
        for(var i=3;i<statements.Length;i+=2){
            if(ParseOne(statements[i].Value) is not CreateTableStatement{SchemaObjectName.Identifiers:[{Value:"Integration"},var name],Definition:{} definition}
                ||ReadTable(name.Value,definition) is not{} table){return null;}
            tables.Add(table);
        }
        var program=new SqlServerInMemoryConfiguration(tables.ToArray(),unsupported,failure);
        string[] commands;
        string sql;
        try{commands=program.Commands();sql=program.ToSql(routine.SchemaName,routine.Name);}
        catch(NotSupportedException){return null;}
        for(var i=0;i<commands.Length;i++){
            if(!SameSql(statements[i].Value,commands[i],report)){return null;}
        }
        var original=statements.Select(static literal=>literal.Value).ToArray();
        var prefix=head.Value;
        var suffix=tail.Value;
        try{
            for(var i=0;i<commands.Length;i++){statements[i].Value=commands[i];}
            head.Value=AddFilePrefix;
            tail.Value=AddFileSuffix;
            return ParseOne(sql) is ProcedureStatementBody restored&&SqlServerTemporalChangeProgram.SameDefinition(procedure,restored,report)?program:null;
        }finally{
            for(var i=0;i<original.Length;i++){statements[i].Value=original[i];}
            head.Value=prefix;
            tail.Value=suffix;
        }
    }

    private static StagingTable? ReadTable(string name,TableDefinition definition){
        UniqueConstraintDefinition? primary=null;
        int? attached=null;
        if(definition.TableConstraints is [UniqueConstraintDefinition key]){primary=key;}
        else if(definition.TableConstraints.Count!=0){return null;}
        var columns=new List<Column>();
        foreach(var column in definition.ColumnDefinitions){
            if(column.Constraints is not [NullableConstraintDefinition{Nullable:var nullable},..]
                ||column.DataType is not SqlDataTypeReference type){return null;}
            if(column.Constraints.Count!=1){
                if(primary is not null||column.Constraints is not [_,UniqueConstraintDefinition columnKey]){return null;}
                primary=columnKey;
                attached=columns.Count;
            }
            var args=new List<int>();
            var max=type.Parameters is [MaxLiteral];
            if(!max){
                foreach(var parameter in type.Parameters){
                    if(parameter is not IntegerLiteral value||!int.TryParse(value.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var number)){return null;}
                    args.Add(number);
                }
            }
            if(column.IdentityOptions is not(null or {IdentitySeed:IntegerLiteral{Value:"1"},IdentityIncrement:IntegerLiteral{Value:"1"},IsIdentityNotForReplication:false})){return null;}
            columns.Add(new(column.ColumnIdentifier.Value,type.SqlDataTypeOption,args.ToArray(),max,nullable,column.IdentityOptions is not null));
        }
        return primary is{ConstraintIdentifier.Value:var keyName,IsPrimaryKey:true,Clustered:false,
            Columns:[{Column.MultiPartIdentifier.Identifiers:[var keyColumn],SortOrder:SortOrder.NotSpecified}]}
            ?new(name,columns.ToArray(),keyName,keyColumn.Value,attached):null;
    }

    internal string ToSql(string schema,string name){
        if(schema!="Application"){throw new NotSupportedException("メモリ最適化構成のスキーマが不正です。");}
        var commands=this.Commands();
        var tables=string.Join("\n",this.Tables.Select((table,index)=>$"""
            IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = N{Text(table.Name)} AND is_memory_optimized <> 0)
            BEGIN
                SET @SQL = N{Text(commands[2+index*2])};
                EXECUTE (@SQL);
                SET @SQL = N{Text(commands[3+index*2])};
                EXECUTE (@SQL);
            END;
            """));
        return $"""
            CREATE PROCEDURE [Application].{Quote(name)}
            AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                IF SERVERPROPERTY(N'IsXTPSupported') = 0
                BEGIN
                    PRINT N{Text(this.UnsupportedNotice)};
                END ELSE BEGIN
                    DECLARE @SQL nvarchar(max) = N'';
                    BEGIN TRY
                        IF CAST(SERVERPROPERTY(N'EngineEdition') AS int) <> 5
                        BEGIN
                            DECLARE @SQLDataFolder nvarchar(max) = (SELECT SUBSTRING(df.physical_name, 1, CHARINDEX(N'WideWorldImportersDW.mdf', df.physical_name, 1) - 1)
                                                                    FROM sys.database_files AS df
                                                                    WHERE df.file_id = 1);
                            DECLARE @MemoryOptimizedFilegroupFolder nvarchar(max) = @SQLDataFolder + N'WideWorldImportersDW_InMemory_Data_1';
                            IF NOT EXISTS (SELECT 1 FROM sys.filegroups WHERE name = N'{FileGroup}')
                            BEGIN
                                SET @SQL = N{Text(commands[0])};
                                EXECUTE (@SQL);
                                SET @SQL = N{Text(AddFilePrefix)} + @MemoryOptimizedFilegroupFolder + N{Text(AddFileSuffix)};
                                EXECUTE (@SQL);
                            END;
                        END;
                        SET @SQL = N{Text(commands[1])};
                        EXECUTE (@SQL);
                        {tables}
                    END TRY
                    BEGIN CATCH
                        PRINT N{Text(this.FailureNotice)};
                        THROW;
                    END CATCH;
                END;
            END;
            """;
    }

    private string[] Commands(){
        if(this.Tables is not {Length:>0}||this.Tables.Any(static table=>table is null)
            ||this.Tables.Select(static table=>table.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=this.Tables.Length){
            throw new NotSupportedException("メモリ最適化するステージング表が不正です。");
        }
        var statements=new List<string>{AddGroup,EnableSnapshot};
        foreach(var table in this.Tables){
            if(table.Columns is not {Length:>0}||table.Columns.Any(static column=>column is null)
                ||!table.Columns.Any(column=>column.Name==table.KeyColumn)||table.AttachedColumn is{} index&&(index<0||index>=table.Columns.Length)){
                throw new NotSupportedException("ステージング表の列または主キーが不正です。");
            }
            var name="[Integration]."+Quote(table.Name);
            var primary=$"CONSTRAINT {Quote(table.PrimaryKey)} PRIMARY KEY NONCLUSTERED ({Quote(table.KeyColumn)})";
            var columns=table.Columns.Select((column,ordinal)=>Quote(column.Name)+" "+ColumnType(column)
                +(column.Identity?" IDENTITY(1,1)":"")+(column.Nullable?" NULL":" NOT NULL")
                +(ordinal==table.AttachedColumn?" "+primary:"")).ToList();
            if(table.AttachedColumn is null){columns.Add(primary);}
            statements.Add($"DROP TABLE IF EXISTS {name};");
            statements.Add($"CREATE TABLE {name} ({string.Join(", ",columns)}) WITH (MEMORY_OPTIMIZED = ON, DURABILITY = SCHEMA_ONLY);");
        }
        return statements.ToArray();
    }

    private static string ColumnType(Column column)=>(column.Type,column.Arguments,column.Max) switch{
        (SqlDataTypeOption.Int,[],false)=>"int",
        (SqlDataTypeOption.BigInt,[],false)=>"bigint",
        (SqlDataTypeOption.Bit,[],false)=>"bit",
        (SqlDataTypeOption.Date,[],false)=>"date",
        (SqlDataTypeOption.DateTime2,[>=0 and <=7 and var scale],false)=>FormattableString.Invariant($"datetime2({scale})"),
        (SqlDataTypeOption.Decimal,[>=1 and <=38 and var precision,>=0 and var scale],false) when scale<=precision=>FormattableString.Invariant($"decimal({precision},{scale})"),
        (SqlDataTypeOption.NVarChar,[>=1 and <=4000 and var width],false)=>FormattableString.Invariant($"nvarchar({width})"),
        (SqlDataTypeOption.VarBinary,[],true)=>"varbinary(max)",
        _=>throw new NotSupportedException("ステージング表の列型が不正です。")
    };

    private static bool SameSql(string left,string right,Action<string>? report)=>
        ParseOne(left) is{} original&&ParseOne(right) is{} generated&&SqlServerTemporalChangeProgram.SameDefinition(original,generated,report);

    private static TSqlStatement? ParseOne(string sql){
        using var reader=new StringReader(sql);
        var parsed=new TSql170Parser(true).Parse(reader,out var errors);
        return errors.Count==0&&parsed is TSqlScript{Batches:[{Statements:[var statement]}]}?statement:null;
    }

    private static string Quote(string name)=>name is{Length:>0 and <=128}?SqlServerSchemaScript.Quote(name)
        :throw new NotSupportedException("メモリ最適化構成の識別子が不正です。");
    private static string Text(string text)=>text is not null?"'"+text.Replace("'","''",StringComparison.Ordinal)+"'"
        :throw new NotSupportedException("メモリ最適化構成の通知が不正です。");

    private sealed class BodyLiterals:TSqlFragmentVisitor{
        internal List<ScalarExpression> Assignments{get;}=[];
        internal List<string> Notices{get;}=[];
        public override void ExplicitVisit(SetVariableStatement node){this.Assignments.Add(node.Expression);}
        public override void ExplicitVisit(PrintStatement node){
            if(node.Expression is StringLiteral literal){this.Notices.Add(literal.Value);}
        }
    }
}
