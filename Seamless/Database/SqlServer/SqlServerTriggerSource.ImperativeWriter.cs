using System.Text;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;
using static Seamless.Database.SqlServer.SqlServerTriggerProgram;

namespace Seamless.Database.SqlServer;

internal sealed partial record AuthoredSqlTrigger{
    private sealed class ImperativeWriter(DatabaseCatalog catalog,string schema,TableCatalog owner){
        private readonly StringBuilder source=new();
        private readonly Dictionary<string,Variable> variables=new(StringComparer.OrdinalIgnoreCase);
        private bool handlingError;
        private bool trackingErrorLine;

        internal string Render(SqlServerTriggerProgram program,string method){
            this.Line(1,$"internal static void {method}(global::Seamless.Database.SqlServer.SqlServerTriggerContext context){{");
            var body=program.Body;
            if(body is [
                {Kind:StatementKind.Declare,Variables:[{Type:SqlDataTypeOption.Int,Special:null,Name:var counter}]},
                {Kind:StatementKind.SetVariable,Assignments:[{Name:var target,Value.Kind:ExpressionKind.RowCount}],SourceLine:var counterLine},.. var rest
            ]&&counter==target){
                this.variables.Add(counter,new(counter,SqlDataTypeOption.Int));
                if(counterLine is{} line){this.Line(2,SqlLineComment+Number(line));}
                this.Line(2,$"var {Name(counter)}=context.RowsAffected;");
                body=rest;
            }
            foreach(var statement in body){this.Write(statement,2);}
            this.Line(1,"}");
            return this.source.ToString();
        }

        private void Line(int depth,string code)=>this.source.Append(Indent(depth)).AppendLine(code);

        private void Write(Statement statement,int depth){
            // 復元したトリガーが返す ERROR_LINE() を元 SQL の文の位置に合わせる。
            if(statement.SourceLine is{} sourceLine){
                if(this.trackingErrorLine&&!this.handlingError){this.Line(depth,$"context.SetSqlSourceLine({Number(sourceLine)});");}
                this.Line(depth,SqlLineComment+Number(sourceLine));
            }
            switch(statement){
                case{Kind:StatementKind.Block,Steps:{} steps}:
                    this.Line(depth,"{");
                    foreach(var step in steps){this.Write(step,depth+1);}
                    this.Line(depth,"}");
                    break;
                case{Kind:StatementKind.Declare,Variables:{Length:>0} variables}:
                    foreach(var variable in variables){
                        if(variable.Special is not null){throw Unsupported();}
                        this.variables.Add(variable.Name,variable);
                        this.Line(depth,$"{LocalType(variable.Type)} {Name(variable.Name)}=null;");
                    }
                    break;
                case{Kind:StatementKind.SetVariable,Assignments:[var assignment]}:
                    this.Line(depth,$"{Name(assignment.Name)}={this.Expression(assignment.Value,[])};");
                    break;
                case{Kind:StatementKind.If,Predicate:{} predicate,Then:{} yes}:
                    var condition=this.Expression(predicate,[]);
                    if(predicate.Kind is ExpressionKind.And or ExpressionKind.Or or ExpressionKind.NotBetween
                        ||predicate is{Kind:ExpressionKind.Not,Operands:[{Kind:ExpressionKind.Between}]}){
                        condition=condition[1..^1];
                    }
                    this.Line(depth,$"if({condition}){{");
                    this.WriteBranch(yes,depth+1);
                    if(statement.Else is{} no){
                        this.Line(depth,"}else{");
                        this.WriteBranch(no,depth+1);
                    }
                    this.Line(depth,"}");
                    break;
                case{Kind:StatementKind.SetNoCount}:
                    this.Line(depth,"context.SetNoCount();");
                    break;
                case{Kind:StatementKind.Return}:
                    this.Line(depth,"return;");
                    break;
                case{Kind:StatementKind.Rollback}:
                    this.Line(depth,this.handlingError?"context.MarkRollbackOnly();":"context.Rollback();");
                    break;
                case{Kind:StatementKind.TryCatch,Steps:{} guarded,Else:{Steps:{} handler}}:
                    this.Line(depth,"try{");
                    var previousTracking=this.trackingErrorLine;
                    this.trackingErrorLine=true;
                    foreach(var step in guarded){this.Write(step,depth+1);}
                    this.trackingErrorLine=previousTracking;
                    this.Line(depth,"}catch(global::System.Exception error) when(context.IsCatchable(error)){");
                    this.handlingError=true;
                    foreach(var step in handler){this.Write(step,depth+1);}
                    this.handlingError=false;
                    this.Line(depth+1,"throw;");
                    this.Line(depth,"}");
                    break;
                case{Kind:StatementKind.Execute,Relations:[{Schema:{} routineSchema,Name:var routine}]} when this.handlingError:
                    this.Line(depth,$"context.ReportError({Q(routineSchema)},{Q(routine)},error);");
                    break;
                case{Kind:StatementKind.RaiseError,Arguments:[{Kind:ExpressionKind.Text} message,..]}:
                    this.Line(depth,$"context.{(message.Unicode?"RaiseError":"RaiseAnsiError")}({string.Join(",",statement.Arguments.Select(value=>this.Expression(value,[])))});");
                    break;
                case{Kind:StatementKind.SelectIntoVariables,Assignments:{Length:>1} bindings,Relations:{} from,Predicate:{} filter}:
                    this.Line(depth,$"({string.Join(",",bindings.Select(binding=>Name(binding.Name)))})=context.ReadLast(");
                    this.Line(depth+1,List(from.Select(RelationCode))+",");
                    this.Line(depth+1,$"row=>{this.Expression(filter,from)},");
                    this.Line(depth+1,$"row=>({string.Join(",",bindings.Select(binding=>this.Expression(binding.Value,from)))})");
                    this.Line(depth,");");
                    break;
                case{Kind:StatementKind.SelectIntoVariables,Assignments:[{Name:var count,Value.Kind:ExpressionKind.CountAll}],
                    Relations:[{Name:"deleted",Schema:null,Alias:null}],Predicate:null}:
                    this.Line(depth,$"{Name(count)}=context.CountDeleted();");
                    break;
                case{Kind:StatementKind.InsertFromInserted,Relations:[var table],Columns:{} names,Arguments:{} values}:
                    var projections=values.Select(Sql).ToArray();
                    var source=statement.From is{} insertFrom?Sql(insertFrom):"[inserted]";
                    var insertFilter=statement.Predicate is{} insertWhere?Sql(insertWhere):null;
                    var select=Query.SqlQueryEngine.Parse(SqlServerTriggerQueryParts.Select(projections,source,insertFilter));
                    var variableBindings=SqlServerTriggerQueryParts.Variables(select).Select(name=>{
                        if(!this.variables.TryGetValue(name,out var variable)){throw Unsupported();}
                        return $",({Q(name)},{Q(SqlServerTriggerQueryParts.VariableTypeName(variable.Type))},{Name(variable.Name)})";
                    });
                    this.Line(depth,$"context.InsertSelect({RelationCode(table)},{List(names.Select(Q))},{List(projections.Select(Q))},"
                        +$"{Q(source)},{NullableText(insertFilter)}{string.Concat(variableBindings)});");
                    break;
                case{Kind:StatementKind.Update,Relations:[var target],Assignments:{} columns,From:{Table:{} rows},Predicate:{} where}
                    when columns.All(column=>column.XmlModify
                        ?column.Value.Name is{} xml&&XmlAdjustment.Read(xml)?.FirstChild is not null
                        :column.Value.Kind==ExpressionKind.Text):
                    Relation[] scope=[target,rows];
                    this.Line(depth,$"context.Update({RelationCode(target)},{RelationCode(rows)},");
                    this.Line(depth+1,$"row=>{this.Expression(where,scope)},");
                    this.Line(depth+1,"row=>{");
                    foreach(var column in columns){this.Line(depth+2,this.WriteColumn(column,scope));}
                    this.Line(depth+1,"}");
                    this.Line(depth,");");
                    break;
                case{Kind:StatementKind.Update,Relations:[var update],Assignments:{} assignments,Predicate:{} predicate}:
                    var selections=assignments.Select(assignment=>
                        $"new({Q(assignment.Name)},{Q(assignment.XmlModify?assignment.Value.Name!:Sql(assignment.Value))}{(assignment.XmlModify?",true":"")})");
                    var fromSql=statement.From is{} updateFrom?Sql(updateFrom):null;
                    if(statement.From is{Table:null}){fromSql="("+fromSql+")";}
                    var whereSql=Sql(predicate);
                    var executable=whereSql+" "+string.Join(" ",assignments.Select(assignment=>Sql(assignment.Value)))+" "+fromSql;
                    var parameters=this.variables.Values.Where(variable=>variable.Type==SqlDataTypeOption.DateTime&&
                        Regex.IsMatch(executable,Regex.Escape(variable.Name)+@"(?!\w)",RegexOptions.CultureInvariant))
                        .Select(variable=>$",({Q(variable.Name)},{Name(variable.Name)})");
                    this.Line(depth,$"context.UpdateSelect({RelationCode(update)},{List(selections)},{NullableText(fromSql)},{Q(whereSql)}{string.Concat(parameters)});");
                    break;
                default:
                    throw Unsupported();
            }
        }

        private void WriteBranch(Statement body,int depth){
            if(body is{Kind:StatementKind.Block,Steps:{} steps}){
                foreach(var step in steps){this.Write(step,depth);}
                return;
            }
            this.Write(body,depth);
        }

        private string WriteColumn(Assignment column,Relation[] scope){
            if(!column.XmlModify){return $"row.Set({Q(column.Name)},{this.Expression(column.Value,scope)});";}
            if(column.Value.Name is not{} query||XmlAdjustment.Read(query) is not{FirstChild:{} child,ChildValue:{} text} xml){throw Unsupported();}
            return $"row.InsertFirstXml({Q(column.Name)},{Q(xml.Namespace)},{List(xml.Path.Select(Q))},{Q(child)},{Q(text)});";
        }

        private string Expression(Expression value,Relation[] scope)=>value switch{
            {Kind:ExpressionKind.Integer}=>Number(value.Integer),
            {Kind:ExpressionKind.Text,Name:{} text}=>Q(text),
            {Kind:ExpressionKind.Variable,Name:{} name}=>Name(name),
            {Kind:ExpressionKind.Column,Name:{} name}=>$"row.Get<{this.ColumnType(value,scope)}>({Q(name)}{Optional(value.Qualifier,value.Schema)})",
            {Kind:ExpressionKind.RowCount}=>"context.RowsAffected",
            {Kind:ExpressionKind.TransactionCount}=>"context.TransactionCount",
            {Kind:ExpressionKind.ColumnUpdated,Name:{} name}=>$"context.Updated({Q(name)})",
            {Kind:ExpressionKind.ScalarFunction,Schema:{} schema,Name:{} name}=>$"context.ReadDate({Q(schema)},{Q(name)})",
            {Kind:ExpressionKind.Compare,Operands:[var left,var right]}=>this.Compare(value.Comparison,left,right,scope),
            {Kind:ExpressionKind.And,Operands:[var left,var right]}=>$"({this.Expression(left,scope)}&&{this.Expression(right,scope)})",
            {Kind:ExpressionKind.Or,Operands:[var left,var right]}=>$"({this.Expression(left,scope)}||{this.Expression(right,scope)})",
            {Kind:ExpressionKind.IsNull,Operands:[var operand]}=>$"{this.Expression(operand,scope)}==null",
            {Kind:ExpressionKind.IsNotNull,Operands:[var operand]}=>$"{this.Expression(operand,scope)}!=null",
            {Kind:ExpressionKind.Not,Operands:[{Kind:ExpressionKind.Between,Operands:[var item,var min,var max]}]}
                =>this.Outside(item,min,max,scope),
            {Kind:ExpressionKind.Not,Operands:[var negated]}=>$"!({this.Expression(negated,scope)})",
            {Kind:ExpressionKind.NotBetween,Operands:[var item,var min,var max]}=>this.Outside(item,min,max,scope),
            {Kind:ExpressionKind.Between,Operands:[var item,var min,var max]}
                =>$"({this.Expression(item,scope)}>={this.Expression(min,scope)}&&{this.Expression(item,scope)}<={this.Expression(max,scope)})",
            {Kind:ExpressionKind.XmlExists,Operands:[var column,{Kind:ExpressionKind.Text,Name:{} query}]}=>XmlExistsCode(column,query),
            _=>throw Unsupported()
        };

        private string Outside(Expression item,Expression min,Expression max,Relation[] scope)=>
            $"({this.Expression(item,scope)}<{this.Expression(min,scope)}||{this.Expression(item,scope)}>{this.Expression(max,scope)})";

        private string Compare(BooleanComparisonType comparison,Expression left,Expression right,Relation[] scope){
            var op=comparison switch{
                BooleanComparisonType.Equals=>"==",
                BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation=>"!=",
                BooleanComparisonType.GreaterThan=>">",
                BooleanComparisonType.LessThan=>"<",
                BooleanComparisonType.GreaterThanOrEqualTo=>">=",
                BooleanComparisonType.LessThanOrEqualTo=>"<=",
                _=>throw Unsupported()
            };
            var lhs=this.Expression(left,scope);
            var rhs=this.Expression(right,scope);
            if(op=="!="&&left.Kind==ExpressionKind.Variable&&right.Kind==ExpressionKind.Integer){return $"({lhs}!=null&&{lhs}!={rhs})";}
            return lhs+op+rhs;
        }

        private string ColumnType(Expression column,Relation[] scope){
            var types=scope.Where(relation=>column.Qualifier is null||(relation.Alias??relation.Name)==column.Qualifier)
                .SelectMany(relation=>this.Resolve(relation).Columns)
                .Where(item=>item.Name==column.Name).ToArray();
            if(types is not [var type]){throw Unsupported();}
            return type.Type.Kind switch{
                DatabaseTypeKind.Byte=>"byte?",DatabaseTypeKind.Int16=>"short?",DatabaseTypeKind.Int32=>"int?",
                DatabaseTypeKind.Int64=>"long?",DatabaseTypeKind.String or DatabaseTypeKind.Xml=>"string?",
                _=>throw Unsupported()
            };
        }

        private TableCatalog Resolve(Relation relation){
            if(relation.Schema is null&&relation.Name is "inserted" or "deleted"){return owner;}
            return catalog.Schemas.FirstOrDefault(candidate=>candidate.Name==(relation.Schema??schema))?
                .Tables.FirstOrDefault(candidate=>candidate.Name==relation.Name)??throw Unsupported();
        }

        private static string XmlExistsCode(Expression column,string query){
            var match=xmlPath.Match(query);
            if(column.Name is not{} name||!match.Success){throw Unsupported();}
            var path=match.Groups["path"].Value[1..].Split('/');
            return $"row.XmlExists({Q(name)},{NullableText(column.Qualifier)},{NullableText(column.Schema)},{Q(match.Groups["ns"].Value)},{string.Join(",",path.Select(Q))})";
        }

        private static string RelationCode(Relation relation)=>$"new({Q(relation.Name)}{Optional(relation.Schema,relation.Alias)})";
        private static string NullableText(string? value)=>value is null?"null":Q(value);
        private static string Name(string sqlName)=>CSharpIdentifier.Normalize(sqlName.TrimStart('@'));
        private static string LocalType(SqlDataTypeOption type)=>type switch{
            SqlDataTypeOption.Int=>"int?",SqlDataTypeOption.SmallInt=>"short?",SqlDataTypeOption.TinyInt=>"byte?",
            SqlDataTypeOption.DateTime=>"global::System.DateTime?",_=>throw Unsupported()
        };
    }
}
