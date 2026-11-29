using Microsoft.SqlServer.TransactSql.ScriptDom;
using System.Xml;
using System.Xml.Linq;
using static Seamless.Database.SqlServer.SqlServerTriggerProgram;

namespace Seamless.Database.SqlServer;

/// <summary>取り込んだ SQL Server トリガーを C# で編集するための文と式。</summary>
public static class SqlServerTriggerSource{
    public sealed class Value{
        internal Value(Expression expression){this.Expression=expression;}
        internal Expression Expression{get;}
    }
    public sealed class Instruction{
        internal Instruction(Statement statement){this.Statement=statement;}
        internal Statement Statement{get;}
    }
    public sealed class Binding{
        internal Binding(Assignment assignment){this.Assignment=assignment;}
        internal Assignment Assignment{get;}
    }
    public sealed class Table{
        internal Table(Relation relation){this.Relation=relation;}
        internal Relation Relation{get;}
    }

    public static Value Number(int value)=>new(new(ExpressionKind.Integer,Integer:value));
    public static Value Text(string value)=>new(new(ExpressionKind.Text,Name:value,Unicode:true));
    public static Value AnsiText(string value)=>new(new(ExpressionKind.Text,Name:value));
    public static Value Variable(string name)=>new(new(ExpressionKind.Variable,Name:Parameter(name)));
    public static Value Column(string name,string? table=null,string? schema=null)=>new(new(ExpressionKind.Column,Name:name,Qualifier:table,Schema:schema));
    public static Value RowsAffected()=>new(new(ExpressionKind.RowCount));
    public static Value TransactionCount()=>new(new(ExpressionKind.TransactionCount));
    public static Value Updated(string column)=>new(new(ExpressionKind.ColumnUpdated,Name:column));
    public static Value Equal(Value left,Value right)=>Compare(BooleanComparisonType.Equals,left,right);
    public static Value NotEqual(Value left,Value right)=>Compare(BooleanComparisonType.NotEqualToBrackets,left,right);
    public static Value GreaterThan(Value left,Value right)=>Compare(BooleanComparisonType.GreaterThan,left,right);
    public static Value And(Value left,Value right)=>Binary(ExpressionKind.And,left,right);
    public static Value Or(Value left,Value right)=>Binary(ExpressionKind.Or,left,right);
    public static Value Not(Value value)=>new(new(ExpressionKind.Not,Operands:[value.Expression]));
    public static Value Between(Value value,Value min,Value max)=>new(new(ExpressionKind.Between,Operands:[value.Expression,min.Expression,max.Expression]));
    public static Value Outside(Value value,Value min,Value max)=>new(new(ExpressionKind.NotBetween,Operands:[value.Expression,min.Expression,max.Expression]));
    public static Value IsNull(Value value)=>new(new(ExpressionKind.IsNull,Operands:[value.Expression]));
    public static Value IsNotNull(Value value)=>new(new(ExpressionKind.IsNotNull,Operands:[value.Expression]));
    public static Value XmlExists(Value column,string xmlNamespace,params string[] path)=>
        new(new(ExpressionKind.XmlExists,Operands:[column.Expression,Text(XmlExistQuery(xmlNamespace,path)).Expression]));
    internal static string XmlExistQuery(string xmlNamespace,string[] path)=>XmlNamespace(xmlNamespace)+XmlPath(path);
    public static Table From(string name,string? schema=null,string? alias=null)=>new(new(name,schema,alias));
    public static Binding Assign(string name,Value value)=>new(new(name,value.Expression));
    public static Binding InsertFirstXml(string column,string xmlNamespace,string[] path,string child,string text){
        var element=new XElement(XmlConvert.VerifyNCName(child),text).ToString(SaveOptions.DisableFormatting);
        var operation=XmlNamespace(xmlNamespace)+"insert "+element+" as first into ("+XmlPath(path)+")[1]";
        return new(new(column,Text(operation).Expression,true));
    }

    public static Instruction Local(string type,params string[] names)=>new(new(StatementKind.Declare,Variables:names.Select(name=>
        new SqlServerTriggerProgram.Variable(Parameter(name),type switch{
            "int"=>SqlDataTypeOption.Int,"smallint"=>SqlDataTypeOption.SmallInt,"tinyint"=>SqlDataTypeOption.TinyInt,
            "datetime"=>SqlDataTypeOption.DateTime,
            _=>throw new InvalidDataException("Unsupported SQL trigger local type: "+type)
        })).ToArray()));
    public static Instruction Declarations(params Instruction[] locals)=>new(new(StatementKind.Declare,
        Variables:locals.SelectMany(local=>local.Statement is{Kind:StatementKind.Declare,Variables:{} variables}
            ?variables:throw new InvalidDataException("Expected a trigger local declaration.")).ToArray()));
    public static Instruction Set(string name,Value value)=>new(new(StatementKind.SetVariable,Assignments:[new(Parameter(name),value.Expression)]));
    public static Instruction If(Value condition,Instruction then,Instruction? otherwise=null)=>
        new(new(StatementKind.If,Predicate:condition.Expression,Then:then.Statement,Else:otherwise?.Statement));
    public static Instruction Block(params Instruction[] steps)=>new(new(StatementKind.Block,Steps:steps.Select(step=>step.Statement).ToArray()));
    public static Instruction Return()=>new(new(StatementKind.Return));
    public static Instruction NoCount()=>new(new(StatementKind.SetNoCount));
    public static Instruction Rollback()=>new(new(StatementKind.Rollback));
    public static Instruction Raise(Value message,int severity,int state,params Value[] arguments)=>new(new(StatementKind.RaiseError,
        Arguments:[message.Expression,Number(severity).Expression,Number(state).Expression,..arguments.Select(value=>value.Expression)]));
    public static Instruction SelectInto(Binding[] variables,Table[] source,Value condition)=>new(new(StatementKind.SelectIntoVariables,
        Assignments:variables.Select(binding=>binding.Assignment with{Name=Parameter(binding.Assignment.Name)}).ToArray(),
        Relations:source.Select(table=>table.Relation).ToArray(),Predicate:condition.Expression));
    public static Instruction Update(Table table,Binding[] columns,Table source,Value condition)=>new(new(StatementKind.Update,
        Relations:[table.Relation],Assignments:columns.Select(binding=>binding.Assignment).ToArray(),From:new(source.Relation),Predicate:condition.Expression));

    private static string Parameter(string name)=>name.StartsWith('@')?name:"@"+name;
    private static string XmlNamespace(string value)=>!value.Contains('"')
        ?$"declare default element namespace \"{value}\"; "
        :throw new InvalidDataException("The XML namespace contains a quote.");
    private static string XmlPath(string[] path)=>path.Length>0?"/"+string.Join("/",path.Select(XmlConvert.VerifyNCName)):
        throw new InvalidDataException("The XML target path is empty.");
    private static Value Compare(BooleanComparisonType type,Value left,Value right)=>
        new(new(ExpressionKind.Compare,Comparison:type,Operands:[left.Expression,right.Expression]));
    private static Value Binary(ExpressionKind kind,Value left,Value right)=>new(new(kind,Operands:[left.Expression,right.Expression]));
}
