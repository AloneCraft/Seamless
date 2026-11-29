using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using static Seamless.Database.SqlServer.SqlServerTriggerProgram;

namespace Seamless.Database.SqlServer;

internal sealed partial record AuthoredSqlTrigger{
    private const string SqlLineComment="// SQL line ";

    private sealed class ImperativeReader{
        private readonly Dictionary<string,Expression> constants=new(StringComparer.Ordinal);
        private readonly Dictionary<string,Variable> variables=new(StringComparer.Ordinal);

        internal Statement[] Read(BlockSyntax body)=>body.Statements.SelectMany(this.ReadStatement).ToArray();

        private IEnumerable<Statement> ReadStatement(StatementSyntax statement){
            if(statement is ExpressionStatementSyntax{
                Expression:InvocationExpressionSyntax{
                    Expression:MemberAccessExpressionSyntax{
                        Expression:IdentifierNameSyntax{Identifier.ValueText:"context"},Name.Identifier.ValueText:"SetSqlSourceLine"},
                    ArgumentList.Arguments:[{Expression:LiteralExpressionSyntax{Token.Value:int recordedLine}}]}
                }&&recordedLine>0){return [];}
            var line=SourceLine(statement);
            if(statement is LocalDeclarationStatementSyntax local){
                if(local.Declaration is{Type:IdentifierNameSyntax{Identifier.ValueText:"var"},Variables:[{Initializer.Value:{} initializer} counter]}
                    &&initializer is MemberAccessExpressionSyntax{Expression:IdentifierNameSyntax{Identifier.ValueText:"context"},
                        Name.Identifier.ValueText:"RowsAffected"}){
                    var name="@"+counter.Identifier.ValueText;
                    if(!this.variables.TryAdd(counter.Identifier.ValueText,new(name,SqlDataTypeOption.Int))){throw Unsupported();}
                    return [
                        new(StatementKind.Declare,Variables:[new(name,SqlDataTypeOption.Int)],SourceLine:line),
                        new(StatementKind.SetVariable,Assignments:[new(name,new(ExpressionKind.RowCount))],SourceLine:line)
                    ];
                }
                if(local.Modifiers.Any(SyntaxKind.ConstKeyword)){
                    foreach(var constant in local.Declaration.Variables){
                        if(constant.Initializer?.Value is not{} value){throw Unsupported();}
                        var scalar=this.ReadScalar(value);
                        if(scalar.Kind is not (ExpressionKind.Integer or ExpressionKind.Text)||
                            !this.constants.TryAdd(constant.Identifier.ValueText,scalar)){throw Unsupported();}
                    }
                    return [];
                }
                var type=local.Declaration.Type.ToString() switch{
                    "int?"=>SqlDataTypeOption.Int,"short?"=>SqlDataTypeOption.SmallInt,"byte?"=>SqlDataTypeOption.TinyInt,
                    "global::System.DateTime?"=>SqlDataTypeOption.DateTime,_=>throw Unsupported()
                };
                var declared=new List<Variable>();
                foreach(var variable in local.Declaration.Variables){
                    var name=variable.Identifier.ValueText;
                    var declaration=new Variable("@"+name,type);
                    if(variable.Initializer?.Value.IsKind(SyntaxKind.NullLiteralExpression)!=true||
                        !this.variables.TryAdd(name,declaration)){throw Unsupported();}
                    declared.Add(declaration);
                }
                return [new(StatementKind.Declare,Variables:declared.ToArray(),SourceLine:line)];
            }
            Statement result=statement switch{
                BlockSyntax block=>new(StatementKind.Block,Steps:this.Read(block)),
                ReturnStatementSyntax {Expression:null}=>new(StatementKind.Return),
                IfStatementSyntax conditional=>new(StatementKind.If,Predicate:this.ReadScalar(conditional.Condition),
                    Then:this.ReadBranch(conditional.Statement),Else:conditional.Else is{} otherwise?this.ReadBranch(otherwise.Statement):null),
                TryStatementSyntax {Finally:null,Catches:[{Declaration.Identifier.ValueText:"error",Filter:{} filter,Block:{} handler}]} guarded
                    when filter.FilterExpression is InvocationExpressionSyntax check&&Method(check,"context")=="IsCatchable"&&
                         handler.Statements.LastOrDefault() is ThrowStatementSyntax{Expression:null}
                    =>new(StatementKind.TryCatch,Steps:this.Read(guarded.Block),
                        Else:new(StatementKind.Block,Steps:handler.Statements.Take(handler.Statements.Count-1).SelectMany(this.ReadStatement).ToArray())),
                ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax assignment}=>this.ReadAssignment(assignment),
                ExpressionStatementSyntax{Expression:InvocationExpressionSyntax call}=>this.ReadCall(call),
                _=>throw Unsupported()
            };
            return [result with{SourceLine=line}];
        }

        private static int SourceLine(StatementSyntax statement){
            if(OriginalSqlLine(statement) is{} line){return line;}
            if(statement is BlockSyntax){
                var conditional=statement.Parent switch{
                    IfStatementSyntax owner=>owner,
                    ElseClauseSyntax{Parent:IfStatementSyntax owner}=>owner,
                    _=>null,
                };
                if(conditional is not null&&OriginalSqlLine(conditional) is{} branchLine){return branchLine;}
            }
            return statement.GetLocation().GetLineSpan().StartLinePosition.Line+1;
        }

        private static int? OriginalSqlLine(StatementSyntax statement){
            foreach(var trivia in statement.GetLeadingTrivia()){
                if(!trivia.IsKind(SyntaxKind.SingleLineCommentTrivia)){continue;}
                var comment=trivia.ToString();
                if(comment.StartsWith(SqlLineComment,StringComparison.Ordinal)&&
                    int.TryParse(comment.AsSpan(SqlLineComment.Length),NumberStyles.None,CultureInfo.InvariantCulture,out var line)){
                    return line;
                }
            }
            return null;
        }

        private Statement ReadBranch(StatementSyntax body){
            var statements=this.ReadStatement(body).ToArray();
            if(statements is [var block]&&block.Steps is [{Kind:StatementKind.Return} returned]){return returned;}
            if(statements is [var single]){return single;}
            throw Unsupported();
        }

        private Statement ReadAssignment(AssignmentExpressionSyntax assignment){
            if(!assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)){throw Unsupported();}
            if(assignment.Left is IdentifierNameSyntax variable){
                if(assignment.Right is InvocationExpressionSyntax count&&Method(count,"context")=="CountDeleted"&&Arguments(count).Length==0){
                    return new(StatementKind.SelectIntoVariables,Assignments:[new(this.Resolve(variable),new(ExpressionKind.CountAll))],
                        Relations:[new("deleted",null,null)]);
                }
                return new(StatementKind.SetVariable,Assignments:[new(this.Resolve(variable),this.ReadScalar(assignment.Right))]);
            }
            if(assignment.Left is not TupleExpressionSyntax target||assignment.Right is not InvocationExpressionSyntax call||
                Method(call,"context")!="ReadLast"||Arguments(call) is not
                [CollectionExpressionSyntax tables,var filter,var projection]||Lambda(projection) is not TupleExpressionSyntax select||
                target.Arguments.Count!=select.Arguments.Count){throw Unsupported();}
            var bindings=target.Arguments.Zip(select.Arguments,(left,right)=>new Assignment(this.Resolve(left.Expression),this.ReadScalar(right.Expression)));
            return new(StatementKind.SelectIntoVariables,Assignments:bindings.ToArray(),Relations:Elements(tables).Select(ReadRelation).ToArray(),
                Predicate:this.ReadScalar(Lambda(filter)));
        }

        private Statement ReadCall(InvocationExpressionSyntax call){
            var args=Arguments(call);
            switch(Method(call,"context")){
                case "SetNoCount" when args.Length==0:
                    return new(StatementKind.SetNoCount);
                case "Rollback" or "MarkRollbackOnly" when args.Length==0:
                    return new(StatementKind.Rollback);
                case "ReportError" when args is [var schema,var procedure,IdentifierNameSyntax{Identifier.ValueText:"error"}]:
                    return new(StatementKind.Execute,Relations:[new(this.Text(procedure),this.Text(schema),null)]);
                case "InsertSelect" when args is [var target,CollectionExpressionSyntax columns,CollectionExpressionSyntax projections,var from,var where,.. var variables]:
                    var insert=SqlServerTriggerQueryParts.Insert(ContextRelation(target),Elements(columns).Select(this.Text).ToArray(),
                        Elements(projections).Select(this.Text).ToArray(),this.Text(from),this.OptionalText(where));
                    var sql=Query.SqlQueryEngine.Parse(insert);
                    if(variables.Length>0){this.ValidateInsertVariables(sql,variables);}
                    var statement=SqlServerTriggerProgram.ReadStatement(sql);
                    return statement.Kind==StatementKind.InsertFromInserted?statement:throw Unsupported();
                case "UpdateSelect" when args is [var update,CollectionExpressionSyntax assignments,var joined,var condition,.. var dates]:
                    foreach(var date in dates){
                        if(date is not TupleExpressionSyntax {Arguments:[{Expression:var name},{Expression:var value}]}||
                            this.Text(name)!=this.Resolve(value)){throw Unsupported();}
                    }
                    return ParseOperation(SqlServerTriggerQueryParts.Update(ContextRelation(update),Elements(assignments).Select(this.RelationalAssignment).ToArray(),
                        this.OptionalText(joined),this.Text(condition)),StatementKind.Update);
                case "RaiseError" or "RaiseAnsiError" when args.Length>=3:
                    var values=args.Select(this.ReadScalar).ToArray();
                    if(values[0].Kind!=ExpressionKind.Text){throw Unsupported();}
                    values[0]=values[0] with{Unicode=Method(call,"context")=="RaiseError"};
                    return new(StatementKind.RaiseError,Arguments:values);
                case "Update" when args is [var table,var source,var filter,var writer]&&Lambda(writer) is BlockSyntax body:
                    return new(StatementKind.Update,Relations:[ReadRelation(table)],From:new(ReadRelation(source)),
                        Assignments:body.Statements.Select(this.ReadColumnWrite).ToArray(),Predicate:this.ReadScalar(Lambda(filter)));
                default:
                    throw Unsupported();
            }
        }

        private SqlServerTriggerContext.Assignment RelationalAssignment(ExpressionSyntax expression){
            if(expression is not ImplicitObjectCreationExpressionSyntax {Initializer:null,ArgumentList:{} list}){throw Unsupported();}
            var args=Arguments(list);
            return args switch{
                [var column,var value]=>new(this.Text(column),this.Text(value)),
                [var column,var value,LiteralExpressionSyntax xml] when xml.IsKind(SyntaxKind.TrueLiteralExpression)=>new(this.Text(column),this.Text(value),true),
                _=>throw Unsupported()
            };
        }

        private static SqlServerTriggerContext.Relation ContextRelation(ExpressionSyntax expression){
            var relation=ReadRelation(expression);
            return new(relation.Name,relation.Schema,relation.Alias);
        }

        private void ValidateInsertVariables(TSqlStatement sql,IEnumerable<ExpressionSyntax> variables){
            var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var argument in variables){
                if(argument is not TupleExpressionSyntax{Arguments:[{Expression:var name},{Expression:var type},{Expression:var local}]}){
                    throw Unsupported();
                }
                var binding=this.ResolveVariable(local);
                var sqlName=this.Text(name);
                if(!string.Equals(sqlName,binding.Name,StringComparison.OrdinalIgnoreCase)||
                    this.Text(type)!=SqlServerTriggerQueryParts.VariableTypeName(binding.Type)||!names.Add(sqlName)){
                    throw Unsupported();
                }
            }
            if(!names.SetEquals(SqlServerTriggerQueryParts.Variables(sql))){throw Unsupported();}
        }

        private static Statement ParseOperation(string sql,StatementKind kind){
            var statement=SqlServerTriggerProgram.ReadStatement(Query.SqlQueryEngine.Parse(sql));
            return statement.Kind==kind?statement:throw Unsupported();
        }

        private Assignment ReadColumnWrite(StatementSyntax statement){
            if(statement is not ExpressionStatementSyntax{Expression:InvocationExpressionSyntax call}){throw Unsupported();}
            var args=Arguments(call);
            switch(Method(call,"row")){
                case "Set" when args is [var name,var value]:
                    return new(this.Text(name),this.ReadScalar(value));
                case "InsertFirstXml" when args is [var column,var ns,CollectionExpressionSyntax path,var child,var text]:
                    return SqlServerTriggerSource.InsertFirstXml(this.Text(column),this.Text(ns),Elements(path).Select(this.Text).ToArray(),
                        this.Text(child),this.Text(text)).Assignment;
                default:
                    throw Unsupported();
            }
        }

        private Expression ReadScalar(SyntaxNode node){
            switch(node){
                case ParenthesizedExpressionSyntax group:
                    return this.ReadScalar(group.Expression);
                case LiteralExpressionSyntax{Token.Value:int number}:
                    return new(ExpressionKind.Integer,Integer:number);
                case LiteralExpressionSyntax{Token.Value:string text}:
                    return new(ExpressionKind.Text,Name:text,Unicode:true);
                case PrefixUnaryExpressionSyntax{Operand:LiteralExpressionSyntax{Token.Value:int magnitude}} negative
                    when negative.IsKind(SyntaxKind.UnaryMinusExpression):
                    return new(ExpressionKind.Integer,Integer:-magnitude);
                case PrefixUnaryExpressionSyntax negative when negative.IsKind(SyntaxKind.LogicalNotExpression):
                    return new(ExpressionKind.Not,Operands:[this.ReadScalar(negative.Operand)]);
                case IdentifierNameSyntax identifier:
                    if(this.constants.TryGetValue(identifier.Identifier.ValueText,out var constant)){return constant;}
                    return new(ExpressionKind.Variable,Name:this.Resolve(identifier));
                case MemberAccessExpressionSyntax {Expression:IdentifierNameSyntax{Identifier.ValueText:"context"}} member:
                    return member.Name.Identifier.ValueText switch{
                        "RowsAffected"=>new(ExpressionKind.RowCount),"TransactionCount"=>new(ExpressionKind.TransactionCount),_=>throw Unsupported()
                    };
                case BinaryExpressionSyntax binary:
                    return this.ReadBinary(binary);
                case InvocationExpressionSyntax call:
                    var args=Arguments(call);
                    if(Method(call,"context")=="Updated"&&args is [var column]){return new(ExpressionKind.ColumnUpdated,Name:this.Text(column));}
                    if(Method(call,"context")=="ReadDate"&&args is [var owner,var routine]){
                        return new(ExpressionKind.ScalarFunction,Name:this.Text(routine),Schema:this.Text(owner));
                    }
                    if(Method(call,"row")=="Get"&&args.Length is >=1 and <=3){
                        return new(ExpressionKind.Column,Name:this.Text(args[0]),Qualifier:this.OptionalText(args.ElementAtOrDefault(1)),
                            Schema:this.OptionalText(args.ElementAtOrDefault(2)));
                    }
                    if(Method(call,"row")=="XmlExists"&&args is [var xmlColumn,var table,var schema,var ns,.. var path]){
                        return SqlServerTriggerSource.XmlExists(SqlServerTriggerSource.Column(this.Text(xmlColumn),this.OptionalText(table),
                                this.OptionalText(schema)),this.Text(ns),path.Select(this.Text).ToArray()).Expression;
                    }
                    throw Unsupported();
                default:
                    throw Unsupported();
            }
        }

        private Expression ReadBinary(BinaryExpressionSyntax binary){
            var kind=binary.Kind();
            if(kind is SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression){
                var leftNull=binary.Left.IsKind(SyntaxKind.NullLiteralExpression);
                var rightNull=binary.Right.IsKind(SyntaxKind.NullLiteralExpression);
                if(leftNull!=rightNull){
                    return new(kind==SyntaxKind.EqualsExpression?ExpressionKind.IsNull:ExpressionKind.IsNotNull,
                        Operands:[this.ReadScalar(leftNull?binary.Right:binary.Left)]);
                }
            }
            Expression[] operands=[this.ReadScalar(binary.Left),this.ReadScalar(binary.Right)];
            if(kind is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression){
                return new(kind==SyntaxKind.LogicalAndExpression?ExpressionKind.And:ExpressionKind.Or,Operands:operands);
            }
            var comparison=kind switch{
                SyntaxKind.EqualsExpression=>BooleanComparisonType.Equals,SyntaxKind.NotEqualsExpression=>BooleanComparisonType.NotEqualToBrackets,
                SyntaxKind.GreaterThanExpression=>BooleanComparisonType.GreaterThan,SyntaxKind.LessThanExpression=>BooleanComparisonType.LessThan,
                SyntaxKind.GreaterThanOrEqualExpression=>BooleanComparisonType.GreaterThanOrEqualTo,
                SyntaxKind.LessThanOrEqualExpression=>BooleanComparisonType.LessThanOrEqualTo,_=>throw Unsupported()
            };
            return new(ExpressionKind.Compare,Comparison:comparison,Operands:operands);
        }

        private static string? Method(InvocationExpressionSyntax call,string receiver)=>
            call.Expression is MemberAccessExpressionSyntax{Expression:IdentifierNameSyntax identifier,Name:{} method}&&
            identifier.Identifier.ValueText==receiver?method.Identifier.ValueText:null;

        private static ExpressionSyntax[] Arguments(InvocationExpressionSyntax call)=>Arguments(call.ArgumentList);
        private static ExpressionSyntax[] Arguments(ArgumentListSyntax args)=>args.Arguments.Select(arg=>
            arg.NameColon is null&&arg.RefKindKeyword.RawKind==0?arg.Expression:throw Unsupported()).ToArray();
        private static SyntaxNode Lambda(ExpressionSyntax expression)=>expression is SimpleLambdaExpressionSyntax{Parameter.Identifier.ValueText:"row"} lambda
            &&!lambda.AsyncKeyword.IsKind(SyntaxKind.AsyncKeyword)?lambda.Body:throw Unsupported();
        private static IEnumerable<ExpressionSyntax> Elements(CollectionExpressionSyntax collection)=>
            collection.Elements.Select(element=>element is ExpressionElementSyntax value?value.Expression:throw Unsupported());

        private static Relation ReadRelation(ExpressionSyntax expression){
            if(expression is not ImplicitObjectCreationExpressionSyntax{Initializer:null,ArgumentList:{} list}){throw Unsupported();}
            var args=Arguments(list);
            if(args is not [{},..]||args.Length>3){throw Unsupported();}
            string? Read(int index)=>args.ElementAtOrDefault(index) switch{
                null=>null,LiteralExpressionSyntax{Token.Value:string value}=>value,
                LiteralExpressionSyntax empty when empty.IsKind(SyntaxKind.NullLiteralExpression)=>null,_=>throw Unsupported()
            };
            return new(Read(0)??throw Unsupported(),Read(1),Read(2));
        }

        private string Resolve(ExpressionSyntax variable)=>this.ResolveVariable(variable).Name;
        private Variable ResolveVariable(ExpressionSyntax variable)=>variable is IdentifierNameSyntax identifier&&
            this.variables.TryGetValue(identifier.Identifier.ValueText,out var binding)?binding:throw Unsupported();
        private string Text(ExpressionSyntax node)=>this.ReadScalar(node) is{Kind:ExpressionKind.Text,Name:{} text}?text:throw Unsupported();
        private string? OptionalText(ExpressionSyntax? node)=>node is null||node.IsKind(SyntaxKind.NullLiteralExpression)?null:this.Text(node);
    }
}
