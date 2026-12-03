using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerPolybaseConfiguration(string DataSource,string Endpoint,string FileFormat,string Terminator,
    string TableSchema,string Table,string TableLocation,int RejectCount,SqlServerPolybaseConfiguration.Column[] Columns,
    string UninstalledNotice,string HadoopNotice,string FailureNotice){
    internal enum ColumnKind { Int,BigInt,Unicode }
    internal sealed record Column(string Name,ColumnKind Kind,int? Length,bool Nullable);

    internal static SqlServerPolybaseConfiguration? Read(ProcedureStatementBody procedure,RoutineCatalog routine){
        if(routine.SchemaName!="Application"||procedure.Options.Count!=0||procedure.Parameters.Count!=0||
            procedure.StatementList.Statements is not [BeginEndBlockStatement{StatementList.Statements:[_,_,
                IfStatement{ThenStatement:BeginEndBlockStatement{StatementList.Statements:[PrintStatement{Expression:StringLiteral{Value:var uninstalled}}]},
                    ElseStatement:BeginEndBlockStatement{StatementList.Statements:[
                        IfStatement{ThenStatement:BeginEndBlockStatement{StatementList.Statements:[PrintStatement{Expression:StringLiteral{Value:var hadoop}}]},
                            ElseStatement:BeginEndBlockStatement{StatementList.Statements:[_,TryCatchStatement{
                                TryStatements.Statements:[SetVariableStatement{Expression:StringLiteral first},_,SetVariableStatement{Expression:StringLiteral second},_,
                                    SetVariableStatement{Expression:StringLiteral third},_],
                                CatchStatements.Statements:[PrintStatement{Expression:StringLiteral{Value:var failure}},_]
                            }]}}
                    ]}}
            ]}]){return null;}
        if(ParseSingle(first.Value) is not CreateExternalDataSourceStatement{Name.Value:var source,DataSourceType:ExternalDataSourceType.HADOOP,Location:var endpoint}
            ||ParseSingle(second.Value) is not CreateExternalFileFormatStatement{Name.Value:var format,FormatType:ExternalFileFormatType.DelimitedText,
                ExternalFileFormatOptions:[ExternalFileFormatContainerOption{Suboptions:[ExternalFileFormatLiteralOption{Value:StringLiteral{Value:var delimiter}}]}]}
            ||ParseSingle(third.Value) is not CreateExternalTableStatement{SchemaObjectName.Identifiers:[var schema,var table],ColumnDefinitions:var declarations,
                ExternalTableOptions:[ExternalTableLiteralOrIdentifierOption{OptionKind:ExternalTableOptionKind.Location,Value:var location},_,_,
                    ExternalTableLiteralOrIdentifierOption{OptionKind:ExternalTableOptionKind.RejectValue,Value:var rejected}]}
            ||!int.TryParse(rejected.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var rejectCount)){return null;}
        var columns=new List<Column>();
        foreach(var declaration in declarations){
            if(declaration is not {NullableConstraint.Nullable:var nullable,ColumnDefinition:{ColumnIdentifier.Value:var columnName,
                DataType:SqlDataTypeReference type}}){return null;}
            var column=type switch{
                {SqlDataTypeOption:SqlDataTypeOption.Int,Parameters.Count:0}=>new Column(columnName,ColumnKind.Int,null,nullable),
                {SqlDataTypeOption:SqlDataTypeOption.BigInt,Parameters.Count:0}=>new Column(columnName,ColumnKind.BigInt,null,nullable),
                {SqlDataTypeOption:SqlDataTypeOption.NVarChar,Parameters:[IntegerLiteral width]} when int.TryParse(width.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var length)
                    =>new Column(columnName,ColumnKind.Unicode,length,nullable),
                _=>null
            };
            if(column is null){return null;}
            columns.Add(column);
        }
        var program=new SqlServerPolybaseConfiguration(source,endpoint.Value,format,delimiter,schema.Value,table.Value,location.Value,rejectCount,
            columns.ToArray(),uninstalled,hadoop,failure);
        string[] commands;
        try{commands=program.Commands();}catch(NotSupportedException){return null;}
        StringLiteral[] original=[first,second,third];
        for(var index=0;index<commands.Length;index++){
            if(ParseSingle(original[index].Value) is not{} before||ParseSingle(commands[index]) is not{} after
                ||!SqlServerTemporalChangeProgram.SameDefinition(before,after,null)){return null;}
        }
        // 内側のDDLの空白とコメントは上で照合済み。外側の分岐と発行順序を比較する間だけ整形を統一する。
        var previous=original.Select(static literal=>literal.Value).ToArray();
        try{
            for(var index=0;index<commands.Length;index++){original[index].Value=commands[index];}
            return ParseSingle(program.ToSql(routine.SchemaName,routine.Name)) is ProcedureStatementBody restored
                &&SqlServerTemporalChangeProgram.SameDefinition(procedure,restored,null)?program:null;
        }finally{
            for(var index=0;index<commands.Length;index++){original[index].Value=previous[index];}
        }
    }

    private static TSqlStatement? ParseSingle(string sql){
        using var reader=new StringReader(sql);
        var result=new TSql170Parser(true).Parse(reader,out var errors);
        return errors.Count==0&&result is TSqlScript{Batches:[{Statements:[var statement]}]}?statement:null;
    }

    internal string ToSql(string schema,string name){
        if(schema!="Application"){throw new NotSupportedException("PolyBase 構成手続きの SQL スキーマが一致しません。");}
        var statements=string.Join("\n",this.Commands().Select(command=>"SET @SQL = N"+Text(command)+"; EXECUTE (@SQL);"));
        return $"""
            CREATE PROCEDURE [Application].{Quote(name)} AS BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                IF SERVERPROPERTY(N'IsPolybaseInstalled') = 0
                BEGIN
                    PRINT N{Text(this.UninstalledNotice)};
                END ELSE BEGIN
                    IF (SELECT value FROM sys.configurations WHERE name = 'hadoop connectivity') NOT IN (1, 4, 7)
                    BEGIN
                        PRINT N{Text(this.HadoopNotice)};
                    END ELSE BEGIN
                        DECLARE @SQL nvarchar(max) = N'';
                        BEGIN TRY
                            {statements}
                        END TRY
                        BEGIN CATCH
                            PRINT N{Text(this.FailureNotice)};
                            THROW;
                        END CATCH;
                    END;
                END;
            END;
            """;
    }

    private string[] Commands(){
        if(this.Columns is not{Length:>0}||this.Columns.Any(static column=>column is null)
            ||this.Columns.Select(static column=>column.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=this.Columns.Length
            ||this.Terminator is not{Length:>0}||this.RejectCount<0||this.TableLocation is not{Length:>0}||this.Endpoint is not{Length:>0}){
            throw new NotSupportedException("PolyBase の外部表、接続先、またはファイル形式が不正です。");
        }
        var source=Quote(this.DataSource);
        var format=Quote(this.FileFormat);
        var columns=string.Join(",",this.Columns.Select(static column=>Quote(column.Name)+" "+(column switch{
            {Kind:ColumnKind.Int,Length:null}=>"int",
            {Kind:ColumnKind.BigInt,Length:null}=>"bigint",
            {Kind:ColumnKind.Unicode,Length:>=1 and <=4000}=>"nvarchar("+column.Length.Value.ToString(CultureInfo.InvariantCulture)+")",
            _=>throw new NotSupportedException("PolyBase の外部表の列型が不正です。")
        })+(column.Nullable?" NULL":" NOT NULL")));
        return [
            $"CREATE EXTERNAL DATA SOURCE {source} WITH (TYPE=HADOOP, LOCATION={Text(this.Endpoint)});",
            $"CREATE EXTERNAL FILE FORMAT {format} WITH (FORMAT_TYPE=DELIMITEDTEXT, FORMAT_OPTIONS(FIELD_TERMINATOR={Text(this.Terminator)}));",
            $"CREATE EXTERNAL TABLE {Quote(this.TableSchema)}.{Quote(this.Table)} ({columns}) WITH (LOCATION={Text(this.TableLocation)}, DATA_SOURCE={source}, FILE_FORMAT={format}, REJECT_TYPE=VALUE, REJECT_VALUE={this.RejectCount.ToString(CultureInfo.InvariantCulture)});"
        ];
    }

    private static string Text(string text)=>text is not null?"'"+text.Replace("'","''",StringComparison.Ordinal)+"'"
        :throw new NotSupportedException("PolyBase の設定値がありません。");
    private static string Quote(string name)=>name is{Length:>0 and <=128}
        ?SqlServerSchemaScript.Quote(name):throw new NotSupportedException("PolyBase の SQL 識別子が不正です。");
}
