using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerEtlReseed(DateTime Cutoff,DateTime Start,DateTime End,string[] Facts,string[] Dimensions,
    SqlServerEtlReseed.Seed[] Seeds){
    internal sealed record Seed(string Table,string[] Columns,Value[] Values);
    internal sealed record Value(ValueKind Kind,int? Number=null,string? Text=null);
    internal enum ValueKind { Null,Integer,Unicode,Start,End }
    private const string DayFormat="yyyyMMdd";
    private const string TimeFormat="yyyyMMdd HH:mm:ss.fffffff";

    internal static SqlServerEtlReseed? Read(ProcedureStatementBody procedure,RoutineCatalog routine){
        if(routine.SchemaName!="Application"||procedure.Parameters.Count!=0||procedure.StatementList.Statements is not [BeginEndBlockStatement block]
            ||block.StatementList.Statements is not [PredicateSetStatement{Options:SetOptions.NoCount,IsOn:true},
                DeclareVariableStatement{Declarations:[{Value:StringLiteral{Value:var cutoff}}]},
                DeclareVariableStatement{Declarations:[{Value:StringLiteral{Value:var start}}]},
                DeclareVariableStatement{Declarations:[{Value:StringLiteral{Value:var end}}]},UpdateStatement,..]
            ||!Parse(cutoff,DayFormat,out var cutoffTime)||!Parse(start,DayFormat,out var startTime)||!Parse(end,TimeFormat,out var endTime)){return null;}
        var facts=new List<string>();
        var dimensions=new List<string>();
        var seeds=new List<Seed>();
        foreach(var statement in block.StatementList.Statements.Skip(5)){
            switch(statement){
                case TruncateTableStatement{TableName.Identifiers:[{Value:"Fact"},var fact]}:
                    facts.Add(fact.Value);
                    break;
                case DeleteStatement{DeleteSpecification.Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Dimension"},var dimension]}}:
                    dimensions.Add(dimension.Value);
                    break;
                case InsertStatement{InsertSpecification:{Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Dimension"},var table]},
                    Columns:var columns,InsertSource:ValuesInsertSource{RowValues:[{ColumnValues:var values}]}}}
                    when columns.All(static column=>column.MultiPartIdentifier?.Identifiers.Count==1):
                    var row=values.Select(ReadValue).ToArray();
                    if(row.Any(static value=>value is null)){return null;}
                    seeds.Add(new(table.Value,columns.Select(static column=>column.MultiPartIdentifier.Identifiers[0].Value).ToArray(),row.Select(static value=>value!).ToArray()));
                    break;
                default:return null;
            }
        }
        var program=new SqlServerEtlReseed(cutoffTime,startTime,endTime,facts.ToArray(),dimensions.ToArray(),seeds.ToArray());
        string sql;
        try{sql=program.ToSql(routine.SchemaName,routine.Name);}
        catch(NotSupportedException){return null;}
        using var reader=new StringReader(sql);
        var parsed=new TSql170Parser(true).Parse(reader,out var errors);
        return errors.Count==0&&parsed is TSqlScript{Batches:[{Statements:[ProcedureStatementBody restored]}]}
            &&SqlServerTemporalChangeProgram.SameDefinition(procedure,restored,null)?program:null;

        static bool Parse(string text,string format,out DateTime result)=>DateTime.TryParseExact(text,format,CultureInfo.InvariantCulture,DateTimeStyles.None,out result);
        static Value? ReadValue(ScalarExpression node)=>node switch{
            NullLiteral=>new(ValueKind.Null),
            IntegerLiteral literal when int.TryParse(literal.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var number)=>new(ValueKind.Integer,Number:number),
            StringLiteral{IsNational:true,Value:var text}=>new(ValueKind.Unicode,Text:text),
            VariableReference{Name:"@StartOfTime"}=>new(ValueKind.Start),
            VariableReference{Name:"@EndOfTime"}=>new(ValueKind.End),
            _=>null
        };
    }

    internal string ToSql(string schema,string name){
        if(schema!="Application"||this.Facts is not{Length:>0}||this.Dimensions is not{Length:>0}||this.Seeds is null
            ||this.Seeds.Any(static seed=>seed is null)||!this.Dimensions.SequenceEqual(this.Seeds.Select(static seed=>seed.Table),StringComparer.Ordinal)
            ||this.Facts.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=this.Facts.Length
            ||this.Dimensions.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=this.Dimensions.Length
            ||this.Cutoff!=this.Cutoff.Date||this.Start!=this.Start.Date||this.End<this.Start){
            throw new NotSupportedException("ETL 再初期化の対象表、時刻、または初期行が不正です。");
        }
        var clearFacts=string.Join("\n",this.Facts.Select(table=>"TRUNCATE TABLE [Fact]."+Quote(table)+";"));
        var clearDimensions=string.Join("\n",this.Dimensions.Select(table=>"DELETE [Dimension]."+Quote(table)+";"));
        var seeds=string.Join("\n",this.Seeds.Select(Insert));
        return $"""
            CREATE PROCEDURE [Application].{Quote(name)} WITH EXECUTE AS OWNER AS BEGIN
                SET NOCOUNT ON;
                DECLARE @StartingETLCutoffTime datetime2(7) = '{this.Cutoff.ToString(DayFormat,CultureInfo.InvariantCulture)}';
                DECLARE @StartOfTime datetime2(7) = '{this.Start.ToString(DayFormat,CultureInfo.InvariantCulture)}';
                DECLARE @EndOfTime datetime2(7) = '{this.End.ToString(TimeFormat,CultureInfo.InvariantCulture)}';
                UPDATE Integration.[ETL Cutoff] SET [Cutoff Time] = @StartingETLCutoffTime;
                {clearFacts}
                {clearDimensions}
                {seeds}
            END;
            """;
    }

    private static string Insert(Seed seed){
        if(seed.Columns is not{Length:>0}||seed.Values is null||seed.Columns.Length!=seed.Values.Length
            ||seed.Columns.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=seed.Columns.Length){
            throw new NotSupportedException("ETL の初期行の列と値が一致しません。");
        }
        var values=seed.Values.Select(value=>value switch{
            {Kind:ValueKind.Null,Number:null,Text:null}=>"NULL",
            {Kind:ValueKind.Integer,Number:int number and >=0,Text:null}=>number.ToString(CultureInfo.InvariantCulture),
            {Kind:ValueKind.Unicode,Number:null,Text:{} text}=>"N'"+text.Replace("'","''",StringComparison.Ordinal)+"'",
            {Kind:ValueKind.Start,Number:null,Text:null}=>"@StartOfTime",
            {Kind:ValueKind.End,Number:null,Text:null}=>"@EndOfTime",
            _=>throw new NotSupportedException("ETL の初期行の値を復元できません。")
        });
        return $"INSERT [Dimension].{Quote(seed.Table)} ({string.Join(",",seed.Columns.Select(Quote))}) VALUES ({string.Join(",",values)});";
    }

    private static string Quote(string name)=>name is{Length:>0 and <=128}
        ?SqlServerSchemaScript.Quote(name):throw new NotSupportedException("ETL 再初期化の SQL 識別子が不正です。");
}
