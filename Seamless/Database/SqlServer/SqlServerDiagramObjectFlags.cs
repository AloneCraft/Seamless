using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerDiagramObjectFlags(SqlServerDiagramObjectFlags.Flag[] Flags){
    internal sealed record Flag(string Object,int Value);
    internal static bool IsDiagramFunction(string schema,string name)=>schema=="dbo"&&name=="fn_diagramobjects";

    internal static SqlServerDiagramObjectFlags? Read(FunctionStatementBody function){
        if(!IsDiagramFunction(function.Name.SchemaIdentifier?.Value??"dbo",function.Name.BaseIdentifier.Value)
            ||function.Parameters.Count!=0||function.ReturnType is not ScalarFunctionReturnType{DataType:SqlDataTypeReference{SqlDataTypeOption:SqlDataTypeOption.Int}}
            ||function.Options is not [ExecuteAsFunctionOption{ExecuteAs:{ExecuteAsOption:ExecuteAsOption.String,Literal:StringLiteral{Value:"dbo"}}}]
            ||function.StatementList?.Statements is not [BeginEndBlockStatement{StatementList.Statements:var statements}]){return null;}
        var declarations=statements.TakeWhile(static statement=>statement is DeclareVariableStatement).Cast<DeclareVariableStatement>().ToArray();
        if(declarations.Length<2||declarations.Any(static statement=>statement.Declarations is not [{
                Value:null,DataType:SqlDataTypeReference{SqlDataTypeOption:SqlDataTypeOption.Int,Parameters.Count:0}}])
            ||declarations.Select(static statement=>statement.Declarations[0].VariableName.Value).Distinct().Count()!=declarations.Length
            ||statements.Skip(declarations.Length).ToArray() is not [var initial,var lookups,..var conditions,ReturnStatement{
                Expression:VariableReference{Name:var result}}]
            ||Assignments(initial) is not [{Variable.Name:var initialized,Expression:IntegerLiteral{Value:"0"}}]||initialized!=result
            ||Assignments(lookups) is not{} assignments||assignments.Length!=conditions.Length||conditions.Length!=declarations.Length-1){
            return null;
        }
        var lookup=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var assignment in assignments){
            if(assignment.Expression is not FunctionCall{CallTarget:null,Parameters:[StringLiteral{IsNational:true,Value:var name}]}
                call||!string.Equals(call.FunctionName.Value,"OBJECT_ID",StringComparison.OrdinalIgnoreCase)
                ||!ObjectName(name)||!lookup.TryAdd(assignment.Variable.Name,name)){return null;}
        }
        var flags=new List<Flag>();
        foreach(var condition in conditions){
            if(condition is not IfStatement{ElseStatement:null,Predicate:BooleanIsNullExpression{IsNot:true,Expression:VariableReference{Name:var variable}},
                    ThenStatement:var then}
                ||!lookup.Remove(variable,out var name)
                ||Assignments(then) is not [{Variable.Name:var target,Expression:BinaryExpression{BinaryExpressionType:BinaryExpressionType.Add,
                    FirstExpression:VariableReference{Name:var left},SecondExpression:IntegerLiteral{Value:var value}}}]
                ||target!=result||left!=result||!int.TryParse(value,out var flag)){return null;}
            flags.Add(new(name,flag));
        }
        var defined=declarations.Select(static item=>item.Declarations[0].VariableName.Value).ToHashSet(StringComparer.Ordinal);
        return defined.SetEquals(assignments.Select(static item=>item.Variable.Name).Append(result))&&Valid(flags)
            ?new(flags.ToArray()):null;
    }

    private static SelectSetVariable[]? Assignments(TSqlStatement statement)=>statement is SelectStatement{
        Into:null,On:null,WithCtesAndXmlNamespaces:null,OptimizerHints.Count:0,
        QueryExpression:QuerySpecification{FromClause:null,WhereClause:null,GroupByClause:null,HavingClause:null,TopRowFilter:null,ForClause:null,
            OrderByClause:null,SelectElements:var items}
    }&&items.All(static item=>item is SelectSetVariable{AssignmentKind:AssignmentKind.Equals})
        ?items.Cast<SelectSetVariable>().ToArray():null;

    internal string ToSql(string schema,string name){
        if(!IsDiagramFunction(schema,name)||this.Flags is null||!Valid(this.Flags)){
            throw new NotSupportedException("ダイアグラムのオブジェクト名とビット値を復元できません。");
        }
        var flags=string.Join(" + ",this.Flags.Select(flag=>$"CASE WHEN OBJECT_ID(N'{flag.Object}') IS NULL THEN 0 ELSE "
            +flag.Value.ToString(CultureInfo.InvariantCulture)+" END"));
        return $"CREATE FUNCTION [dbo].[fn_diagramobjects]() RETURNS int WITH EXECUTE AS N'dbo' AS BEGIN RETURN {flags}; END;";
    }

    private static bool Valid(IReadOnlyCollection<Flag> flags)=>flags.Count is >0 and <=31
        &&flags.All(static flag=>flag is not null&&ObjectName(flag.Object)&&flag.Value>0&&(flag.Value&(flag.Value-1))==0)
        &&flags.Select(static flag=>flag.Object).Distinct(StringComparer.OrdinalIgnoreCase).Count()==flags.Count
        &&flags.Select(static flag=>flag.Value).Distinct().Count()==flags.Count;

    private static bool ObjectName(string name)=>name is{Length:>4 and <=132}&&name.StartsWith("dbo.",StringComparison.Ordinal)
        &&name.AsSpan(4).IndexOfAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_")<0;
}
