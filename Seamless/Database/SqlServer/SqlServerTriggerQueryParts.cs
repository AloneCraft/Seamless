using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Query;

namespace Seamless.Database.SqlServer;

internal static class SqlServerTriggerQueryParts{
    internal static string Quote(string name)=>"["+name.Replace("]","]]",StringComparison.Ordinal)+"]";
    internal static string Table(SqlServerTriggerContext.Relation table)=>Quote(table.Schema??"dbo")+"."+Quote(table.Name);
    internal static string Select(IEnumerable<string> columns,string from,string? where)=>
        "SELECT "+string.Join(",",columns)+" FROM "+from+Where(where);
    internal static string Insert(SqlServerTriggerContext.Relation table,string[] columns,string[] values,string from,string? where)=>
        "INSERT INTO "+Table(table)+" ("+string.Join(",",columns.Select(Quote))+") "+Select(values,from,where);
    internal static string Update(SqlServerTriggerContext.Relation table,SqlServerTriggerContext.Assignment[] assignments,string? from,string where)=>
        "UPDATE "+Table(table)+" SET "+string.Join(",",assignments.Select(Assignment))+
        (from is null?"":" FROM "+from)+Where(where);
    internal static string VariableTypeName(SqlDataTypeOption type)=>type switch{
        SqlDataTypeOption.Int=>"int",
        SqlDataTypeOption.SmallInt=>"smallint",
        SqlDataTypeOption.TinyInt=>"tinyint",
        SqlDataTypeOption.DateTime=>"datetime",
        _=>throw new NotSupportedException("Unsupported trigger local variable type.")
    };
    internal static SqlType VariableType(string name)=>name switch{
        "int"=>new(name,typeof(int)),
        "smallint"=>new(name,typeof(short)),
        "tinyint"=>new(name,typeof(byte)),
        "datetime"=>new(name,typeof(DateTime)),
        _=>throw new NotSupportedException("Unsupported trigger local variable type.")
    };
    internal static IReadOnlySet<string> Variables(TSqlFragment sql){
        var references=new VariableReferences();
        sql.Accept(references);
        return references.Names;
    }
    private sealed class VariableReferences:TSqlFragmentVisitor{
        internal readonly HashSet<string> Names=new(StringComparer.OrdinalIgnoreCase);
        public override void ExplicitVisit(VariableReference node)=>this.Names.Add(node.Name);
    }

    private static string Where(string? where)=>where is null?"":" WHERE "+where;
    private static string Assignment(SqlServerTriggerContext.Assignment column)=>Quote(column.Column)+
        (column.Xml?".modify("+SqlServerTriggerProgram.Sql(new SqlServerTriggerProgram.Expression(
            SqlServerTriggerProgram.ExpressionKind.Text,Name:column.Expression,Unicode:true))+")":"="+column.Expression);
}
