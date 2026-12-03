using System.Globalization;
using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerKeyedUpdateProcedure(SqlServerKeyedUpdateProcedure.Parameter[] Parameters,
    SqlServerKeyedUpdateProcedure.Relation Table,SqlServerKeyedUpdateProcedure.Value[] Assignments,
    SqlServerKeyedUpdateProcedure.Value Key,SqlServerKeyedUpdateProcedure.Relation? InsertTable,
    SqlServerKeyedUpdateProcedure.Value[]? InsertValues,SqlServerKeyedUpdateProcedure.Relation ErrorHandler,int UpdateLine,int? InsertLine){
    internal sealed record Relation(string Schema,string Name);
    internal sealed record Value(string Column,string Parameter);
    internal sealed record Parameter(string Name,SqlDataTypeOption Type,int? Width,Relation? Alias,string StorageType);

    internal static SqlServerKeyedUpdateProcedure? ReadGateway(RoutineCatalog routine){
        if(routine is not{Kind:RoutineKind.StoredProcedure,SchemaName:"HumanResources",Name:"uspUpdateEmployeeHireInfo",Definition:{} definition}){
            return null;
        }
        var parser=new TSql160Parser(true);
        if(parser.Parse(new StringReader(definition),out var errors) is not TSqlScript{Batches:[{Statements:[ProcedureStatementBody procedure]}]}
            ||errors.Count!=0){return null;}
        return Read(routine,procedure) is {InsertTable:not null,ErrorHandler:{Schema:"dbo",Name:"uspLogError"}} program?program:null;
    }

    internal string UpdateSql()=>"UPDATE "+Qualified(this.Table)+" SET "+string.Join(",",this.Assignments.Select(Assignment))+" WHERE "+Assignment(this.Key)+";";

    internal string? InsertSql()=>this.InsertTable is{} table&&this.InsertValues is{} rows
        ?"INSERT INTO "+Qualified(table)+" ("+string.Join(",",rows.Select(value=>Identifier(value.Column)))+") VALUES ("+
            string.Join(",",rows.Select(value=>value.Parameter))+");"
        :null;

    internal static SqlServerKeyedUpdateProcedure? Read(RoutineCatalog routine,ProcedureStatementBody procedure){
        if(procedure.Options is not [ExecuteAsProcedureOption{ExecuteAs.ExecuteAsOption:ExecuteAsOption.Caller}]
            ||!routine.HasMutation||procedure.Parameters.Count==0||procedure.Parameters.Count!=routine.Parameters.Count){return null;}
        var statements=procedure.StatementList.Statements;
        while(statements is [BeginEndBlockStatement{StatementList.Statements:var body}]){statements=body;}
        if(statements is not [PredicateSetStatement{Options:SetOptions.NoCount,IsOn:true},TryCatchStatement block]){return null;}
        var atomic=block.TryStatements.Statements is [BeginTransactionStatement{Name:null},UpdateStatement,InsertStatement,CommitTransactionStatement{Name:null}];
        if(!atomic&&block.TryStatements.Statements is not [UpdateStatement]){return null;}
        if(atomic?block.CatchStatements.Statements is not [IfStatement{ElseStatement:null,Predicate:BooleanComparisonExpression{
                ComparisonType:BooleanComparisonType.GreaterThan,FirstExpression:GlobalVariableExpression{Name:"@@TRANCOUNT"},
                SecondExpression:IntegerLiteral{Value:"0"}},ThenStatement:BeginEndBlockStatement{
                    StatementList.Statements:[RollbackTransactionStatement{Name:null}]}},ExecuteStatement]
            :block.CatchStatements.Statements is not [ExecuteStatement]){return null;}
        if(block.CatchStatements.Statements[^1] is not ExecuteStatement{Options.Count:0,ExecuteSpecification:{
                Variable:null,LinkedServer:null,ExecuteContext:null,ExecutableEntity:ExecutableProcedureReference{
                    AdHocDataSource:null,Parameters.Count:0,ProcedureReference:{ProcedureVariable:null,
                        ProcedureReference:{Number:null,Name.Identifiers:[var handlerSchema,var handler]}}}}}){return null;}
        if(block.TryStatements.Statements[atomic?1:0] is not UpdateStatement{WithCtesAndXmlNamespaces:null,OptimizerHints.Count:0,
            UpdateSpecification:{TopRowFilter:null,OutputClause:null,OutputIntoClause:null,FromClause:null,
                Target:NamedTableReference{Alias:null,TableHints.Count:0,TableSampleClause:null,TemporalClause:null,
                    SchemaObject.Identifiers:[var schema,var table]},WhereClause:{Cursor:null,SearchCondition:BooleanComparisonExpression{
                    ComparisonType:BooleanComparisonType.Equals,FirstExpression:ColumnReferenceExpression{MultiPartIdentifier.Identifiers:[var key]},
                    SecondExpression:VariableReference{ Name:var keyParameter }}}} update}){return null;}
        var assignments=new List<Value>();
        foreach(var clause in update.SetClauses){
            if(clause is not AssignmentSetClause{AssignmentKind:AssignmentKind.Equals,Variable:null,
                Column.MultiPartIdentifier.Identifiers:[var column],NewValue:VariableReference{ Name:var parameter }}){return null;}
            assignments.Add(new(column.Value,parameter));
        }
        Relation? insertTable=null;
        Value[]? insertValues=null;
        if(atomic){
            if(block.TryStatements.Statements[2] is not InsertStatement{WithCtesAndXmlNamespaces:null,OptimizerHints.Count:0,
                InsertSpecification:{TopRowFilter:null,OutputClause:null,OutputIntoClause:null,
                    Target:NamedTableReference{Alias:null,TableHints.Count:0,TableSampleClause:null,TemporalClause:null,
                        SchemaObject.Identifiers:[var insertSchema,var insertName]},Columns:var columns,
                    InsertSource:ValuesInsertSource{IsDefaultValues:false,RowValues:[var row]}}}||columns.Count!=row.ColumnValues.Count){return null;}
            insertTable=new(insertSchema.Value,insertName.Value);
            insertValues=new Value[columns.Count];
            for(var index=0;index<columns.Count;index++){
                if(columns[index].MultiPartIdentifier.Identifiers is not [var column]||row.ColumnValues[index] is not VariableReference value){return null;}
                insertValues[index]=new(column.Value,value.Name);
            }
        }
        var declared=routine.Parameters.OrderBy(static parameter=>parameter.Ordinal).ToArray();
        var parameters=new Parameter[declared.Length];
        for(var index=0;index<declared.Length;index++){
            var item=procedure.Parameters[index];
            if(item.Modifier!=ParameterModifier.None||item.Value is not null||item.VariableName.Value!=declared[index].Name){return null;}
            var storage=SqlServerSchemaScript.TypeText(declared[index].Type);
            var parameter=item.DataType switch{
                SqlDataTypeReference{Parameters.Count:0} type when type.SqlDataTypeOption is SqlDataTypeOption.Int or SqlDataTypeOption.TinyInt
                    or SqlDataTypeOption.DateTime or SqlDataTypeOption.Money=>new Parameter(item.VariableName.Value,type.SqlDataTypeOption,null,null,storage),
                SqlDataTypeReference{Parameters:[IntegerLiteral width]} type when type.SqlDataTypeOption is SqlDataTypeOption.NVarChar or SqlDataTypeOption.NChar
                    &&int.TryParse(width.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var length)&&length is >0 and <=4000
                    =>new Parameter(item.VariableName.Value,type.SqlDataTypeOption,length,null,storage),
                UserDataTypeReference{Name.Identifiers:[var type]} when type.Value.Equals("hierarchyid",StringComparison.OrdinalIgnoreCase)
                    =>new Parameter(item.VariableName.Value,SqlDataTypeOption.None,null,null,storage),
                UserDataTypeReference{Name.Identifiers:[var typeSchema,var typeName]}
                    =>new Parameter(item.VariableName.Value,SqlDataTypeOption.None,null,new(typeSchema.Value,typeName.Value),storage),
                _=>null
            };
            if(parameter is null){return null;}
            parameters[index]=parameter;
        }
        try{
            var result=new SqlServerKeyedUpdateProcedure(parameters,new(schema.Value,table.Value),assignments.ToArray(),new(key.Value,keyParameter),
                insertTable,insertValues,new(handlerSchema.Value,handler.Value),block.TryStatements.Statements[atomic?1:0].StartLine,
                atomic?block.TryStatements.Statements[2].StartLine:null);
            _=result.ToSql(routine.SchemaName,routine.Name);
            return result;
        }catch(NotSupportedException){return null;}
    }

    internal string ToSql(string schema,string name){
        if(this.Parameters is not {Length:>0}||this.Parameters.Any(static parameter=>parameter is null||!ValidVariable(parameter.Name))
            ||this.Parameters.Select(static parameter=>parameter.Name).Distinct(StringComparer.Ordinal).Count()!=this.Parameters.Length
            ||this.Table is null||this.ErrorHandler is null||this.Key is null||this.Assignments is not {Length:>0}
            ||this.UpdateLine is <3 or >100000
            ||(this.InsertTable is null?this.InsertValues is not null||this.InsertLine.HasValue
                :this.InsertValues is not {Length:>0}||this.InsertLine is not >0 or >100000||this.InsertLine<=this.UpdateLine)){throw Unsupported();}
        var names=this.Parameters.Select(static parameter=>parameter.Name).ToHashSet(StringComparer.Ordinal);
        var values=this.Assignments.Append(this.Key).Concat(this.InsertValues??[]);
        if(values.Any(item=>item is null||!names.Contains(item.Parameter))
            ||this.Assignments.Select(static assignment=>assignment.Column).Distinct(StringComparer.Ordinal).Count()!=this.Assignments.Length
            ||this.InsertValues is{} inserted&&inserted.Select(static value=>value.Column).Distinct(StringComparer.Ordinal).Count()!=inserted.Length){throw Unsupported();}
        var parameters=string.Join(",",this.Parameters.Select(parameter=>parameter.Name+" "+ParameterType(parameter)));
        var update=this.UpdateSql();
        var atomic=this.InsertTable is not null;
        var sql=new StringBuilder($"CREATE PROCEDURE {Qualified(new(schema,name))} {parameters} WITH EXECUTE AS CALLER AS BEGIN SET NOCOUNT ON;\nBEGIN TRY");
        if(atomic){sql.Append(" BEGIN TRANSACTION;");}
        sql.Append('\n',this.UpdateLine-2).Append(update);
        if(this.InsertSql() is{} insert&&this.InsertLine is{} insertLine){
            sql.Append('\n',insertLine-this.UpdateLine).Append(insert).Append(" COMMIT TRANSACTION;");
        }
        sql.Append("\nEND TRY BEGIN CATCH\n");
        if(atomic){sql.Append("IF @@TRANCOUNT > 0 BEGIN ROLLBACK TRANSACTION; END ");}
        return sql.Append("EXECUTE ").Append(Qualified(this.ErrorHandler)).Append(";\nEND CATCH END;").ToString();
    }

    private static string ParameterType(Parameter parameter)=>parameter switch{
        {Alias:{} alias,Type:SqlDataTypeOption.None,Width:null,StorageType:"bit"}=>Qualified(alias),
        {Alias:null,Type:SqlDataTypeOption.None,Width:null,StorageType:"hierarchyid"}=>"hierarchyid",
        {Alias:null,Type:SqlDataTypeOption.Int,Width:null,StorageType:"int"}=>"int",
        {Alias:null,Type:SqlDataTypeOption.TinyInt,Width:null,StorageType:"tinyint"}=>"tinyint",
        {Alias:null,Type:SqlDataTypeOption.DateTime,Width:null,StorageType:"datetime"}=>"datetime",
        {Alias:null,Type:SqlDataTypeOption.Money,Width:null,StorageType:"money"}=>"money",
        {Alias:null,Type:SqlDataTypeOption.NVarChar or SqlDataTypeOption.NChar,Width:>0 and <=4000 and var width}
            when parameter.StorageType==(parameter.Type==SqlDataTypeOption.NVarChar?"nvarchar(":"nchar(")+width.ToString(CultureInfo.InvariantCulture)+")"
            =>parameter.StorageType,
        _=>throw Unsupported()
    };
    private static string Assignment(Value value)=>Identifier(value.Column)+" = "+value.Parameter;
    private static string Qualified(Relation relation)=>Identifier(relation.Schema)+"."+Identifier(relation.Name);
    private static string Identifier(string value)=>value is {Length:>0 and <=128}?SqlServerSchemaScript.Quote(value):throw Unsupported();
    private static bool ValidVariable(string value)=>value is {Length:>=2 and <=128}&&value[0]=='@'&&(char.IsAsciiLetter(value[1])||value[1]=='_')
        &&value.AsSpan(2).IndexOfAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_")<0;
    private static NotSupportedException Unsupported()=>new("キーで行を更新する手続きの SQL 型、識別子、または文の構成を保持できません。");
}
