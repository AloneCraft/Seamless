using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;

namespace Seamless.Database.Compilation;

internal sealed record PublishedTableRule(string TablePath,string Schema,string Table,string Group,string Name,string? Column,
    SqlServerConstraintExpression? Expression,NativeSourceLocation? Location,SqlServerTriggerProgram? Trigger){
    internal bool IsDisabled{get;init;}

    internal static IReadOnlyList<PublishedTableRule> Read(CSharpCompilation compilation,INamedTypeSymbol database,
        IReadOnlyDictionary<string,NativeTable> tables,CancellationToken cancellationToken){
        var key="Seamless.TableRule."+database.ToDisplayString();
        var result=new List<PublishedTableRule>();
        foreach(var attribute in compilation.Assembly.GetAttributes().Where(static attribute=>
            attribute.AttributeClass?.ToDisplayString()=="System.Reflection.AssemblyMetadataAttribute")){
            cancellationToken.ThrowIfCancellationRequested();
            if(attribute.ConstructorArguments is not [{Value:string attributeKey},{Value:string value}]){continue;}
            if(attributeKey==key+".DeclaredTrigger"){
                var fields=value.Split('\n');
                if(fields is [_,_,_] or [_,_,_,"false"]&&int.TryParse(fields[1],out var events)&&
                    DocumentationCommentId.GetFirstSymbolForDeclarationId(fields[2],compilation) is IMethodSymbol handler){
                    var declaredPath=fields[0];
                    tables.TryGetValue(declaredPath,out var sourceTable);
                    var handlerSyntax=handler.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken) as MethodDeclarationSyntax;
                    var actions=new[]{TriggerActionType.Insert,TriggerActionType.Update,TriggerActionType.Delete}
                        .Where((_,index)=>(events&(1<<index))!=0).ToArray();
                    SqlServerTriggerProgram? declaredTrigger=null;
                    if(sourceTable is not null&&handlerSyntax is not null&&handler.Parameters.Length==2&&actions.Length>0){
                        var program=AfterInsert(compilation.GetSemanticModel(handlerSyntax.SyntaxTree),handlerSyntax,handler,sourceTable,tables,cancellationToken);
                        if(program is not null){declaredTrigger=program with{Events=actions};}
                    }
                    result.Add(new(declaredPath,sourceTable?.Schema??"",sourceTable?.Name??"","AFTER "+string.Join(", ",actions.Select(static action=>action.ToString().ToUpperInvariant())),
                        handler.Name,null,null,handlerSyntax is null?null:NativeDatabaseCompiler.Location(handlerSyntax.GetLocation()),declaredTrigger){
                        IsDisabled=fields.Length==4
                    });
                }
                continue;
            }
            if(attributeKey!=key+".Source"||value.Split('\n') is not [var path,var group,var type,var memberName]
                ||compilation.GetTypeByMetadataName(type)?.GetTypeMembers(group).SingleOrDefault()?.GetMembers(memberName).SingleOrDefault() is not{} member){continue;}
            var syntax=member.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken);
            ExpressionSyntax? body=group switch{
                "Default" when syntax is PropertyDeclarationSyntax property=>DefaultValue(property),
                "Check" when syntax is MethodDeclarationSyntax method=>method.ExpressionBody?.Expression??ReturnValue(method.Body),
                _=>null
            };
            while(body is ParenthesizedExpressionSyntax parenthesized){body=parenthesized.Expression;}
            tables.TryGetValue(path,out var table);
            var column=group=="Default"?table?.Columns.FirstOrDefault(item=>item.MemberName==member.Name)?.Name:null;
            SqlServerConstraintExpression? expression=null;
            if(table is not null&&body is not null&&compilation.GetSemanticModel(body.SyntaxTree).GetOperation(body,cancellationToken) is{} operation){
                expression=group=="Check"?Predicate(operation,table):column is null?null:Default(operation);
            }
            var trigger=table is not null&&group=="AfterInsert"&&syntax is MethodDeclarationSyntax declaration&&member is IMethodSymbol methodSymbol
                ?AfterInsert(compilation.GetSemanticModel(declaration.SyntaxTree),declaration,methodSymbol,table,tables,cancellationToken):null;
            result.Add(new(path,table?.Schema??"",table?.Name??"",group,member.Name,column,expression,
                syntax is null?null:NativeDatabaseCompiler.Location(syntax.GetLocation()),trigger));
        }
        return result;
    }

    private static ExpressionSyntax? DefaultValue(PropertyDeclarationSyntax property){
        if(property.ExpressionBody is{} arrow){return arrow.Expression;}
        var getter=property.AccessorList?.Accessors.SingleOrDefault(accessor=>accessor.IsKind(SyntaxKind.GetAccessorDeclaration));
        return getter?.ExpressionBody?.Expression??ReturnValue(getter?.Body);
    }

    private static ExpressionSyntax? ReturnValue(BlockSyntax? body)=>body?.Statements is [ReturnStatementSyntax returned]?returned.Expression:null;

    // The matching C# form aborts the write if the destination key already exists.
    private static SqlServerTriggerProgram? AfterInsert(SemanticModel model,MethodDeclarationSyntax syntax,IMethodSymbol method,NativeTable source,
        IReadOnlyDictionary<string,NativeTable> tables,CancellationToken cancellationToken){
        SqlServerTriggerProgram.Expression? predicate=null;
        ILocalSymbol? selected=null;
        if(syntax.Body is not{} methodBody||methodBody.Statements.Count is <1 or >2){return null;}
        if(methodBody.Statements.Count==2){
            if(methodBody.Statements[0] is not LocalDeclarationStatementSyntax{Declaration.Variables:[var declaration]}||
                model.GetDeclaredSymbol(declaration,cancellationToken) is not ILocalSymbol selectionLocal||
                declaration.Initializer?.Value is not{} initializer||
                model.GetOperation(initializer,cancellationToken) is not IInvocationOperation selection){return null;}
            IOperation collection=selection;
            if(selection is {TargetMethod.Name:"ToArray",Arguments:[{Value:var materialized}]}&&
                selection.TargetMethod.ContainingType.ToDisplayString()=="System.Linq.Enumerable"){collection=WithoutConversion(materialized);}
            if(collection is not IInvocationOperation{TargetMethod.Name:"Where",Arguments:[{Value:var inserted},
                    {Value:IDelegateCreationOperation{Target:IAnonymousFunctionOperation filter}}]} where||
                where.TargetMethod.ContainingType.ToDisplayString()!="System.Linq.Enumerable"||!IsInserted(inserted)||
                filter.Symbol.Parameters.Length!=1||filter.Body.Operations is not [IReturnOperation{ReturnedValue:{} condition}]){
                return null;
            }
            var bound=condition is IBinaryOperation{OperatorKind:BinaryOperatorKind.Equals,IsLifted:true,OperatorMethod:null} truth&&
                IsNullableBoolean(truth.LeftOperand.Type)&&WithoutConversion(truth.RightOperand).ConstantValue is{HasValue:true,Value:true}
                ?ThreeValuedPredicate(truth.LeftOperand,source):Predicate(condition,source);
            if(bound is null||SqlServerImportedInsertTriggers.WriteFilter(bound) is not{} sql){return null;}
            selected=selectionLocal;
            predicate=sql;
        }
        if(ReadInsert(methodBody.Statements[^1]) is not{} body){return null;}
        var (call,row,value)=body;
        if(call.TargetMethod.ContainingType.ContainingNamespace.ToDisplayString()!="Seamless.Database"
            ||Path(call.Instance,method.Parameters[0]) is not{} targetPath||!tables.TryGetValue(targetPath,out var target)
            ||(source.Schema,source.Name)==(target.Schema,target.Name)){return null;}
        var columns=new List<string>();
        var arguments=new List<SqlServerTriggerProgram.Expression>();
        if(!Append(value)||columns.Count!=target.Columns.Length||columns.Distinct(StringComparer.Ordinal).Count()!=columns.Count){return null;}
        var insert=new SqlServerTriggerProgram.Statement(SqlServerTriggerProgram.StatementKind.InsertFromInserted,
            Relations:[new(target.Name,target.Schema,null)],Arguments:arguments.ToArray(),Columns:columns.ToArray(),Predicate:predicate);
        return new([TriggerActionType.Insert],false,[insert]);

        (IInvocationOperation Call,ISymbol Row,IObjectCreationOperation Value)? ReadInsert(StatementSyntax statement){
            if(selected is null&&statement is ForEachStatementSyntax insertLoop&&
                model.GetDeclaredSymbol(insertLoop,cancellationToken) is ILocalSymbol insertedRow&&
                IsInserted(model.GetOperation(insertLoop.Expression,cancellationToken))&&
                OneStatement(insertLoop.Statement) is ExpressionStatementSyntax insert&&
                model.GetOperation(insert.Expression,cancellationToken) is IInvocationOperation{TargetMethod.Name:"Insert",
                    TargetMethod.ReturnsVoid:true,Arguments:[{Value:var rowInput}]} insertCall&&ObjectCreation(rowInput) is{} inserted){
                return (insertCall,insertedRow,inserted);
            }
            if(statement is ExpressionStatementSyntax range&&
                model.GetOperation(range.Expression,cancellationToken) is IInvocationOperation{TargetMethod.Name:"InsertRange",
                    TargetMethod.ReturnType.SpecialType:SpecialType.System_Int64,Arguments:[{Value:var rangeInput}]} rangeCall){
                return ProjectedRows(rangeCall,rangeInput);
            }
            if(selected is null&&statement is ForEachStatementSyntax loop&&model.GetDeclaredSymbol(loop,cancellationToken) is ILocalSymbol local&&
                IsInserted(model.GetOperation(loop.Expression,cancellationToken))&&
                OneStatement(loop.Statement) is IfStatementSyntax{Condition:PrefixUnaryExpressionSyntax condition} single&&
                ThrowsOnDuplicate(single)&&condition.IsKind(SyntaxKind.LogicalNotExpression)&&
                model.GetOperation(condition.Operand,cancellationToken) is IInvocationOperation{TargetMethod.Name:"Add",
                    TargetMethod.ReturnType.SpecialType:SpecialType.System_Boolean,Arguments:[{Value:var input}]} add&&ObjectCreation(input) is{} row){
                return (add,local,row);
            }
            if(statement is not IfStatementSyntax{Condition:BinaryExpressionSyntax comparison} bulk||!ThrowsOnDuplicate(bulk)||
                !comparison.IsKind(SyntaxKind.NotEqualsExpression)||
                model.GetOperation(comparison.Right,cancellationToken) is not IPropertyReferenceOperation{Instance:var countSource,Property.Name:var count}||
                count!=(selected is null?"Count":"Length")||!IsInput(countSource)||
                model.GetOperation(comparison.Left,cancellationToken) is not IInvocationOperation{TargetMethod.Name:"AddRange",
                    TargetMethod.ReturnType.SpecialType:SpecialType.System_Int32,Arguments:[{Value:var inputRows}]} addRange){return null;}
            return ProjectedRows(addRange,inputRows);
        }

        (IInvocationOperation Call,ISymbol Row,IObjectCreationOperation Value)? ProjectedRows(IInvocationOperation write,IOperation rows){
            if(WithoutConversion(rows) is not IInvocationOperation{Instance:null,TargetMethod.Name:"Select",
                    Arguments:[{Value:var inputSet},{Value:IDelegateCreationOperation{Target:IAnonymousFunctionOperation selector}}]} select||
                select.TargetMethod.ContainingType.ToDisplayString()!="System.Linq.Enumerable"||!IsInput(inputSet)||
                selector.Symbol.Parameters is not [var parameter]||
                selector.Body.Operations is not [IReturnOperation{ReturnedValue:{} projected}]||ObjectCreation(projected) is not{} projectedRow){
                return null;
            }
            return (write,parameter,projectedRow);
        }

        bool IsInserted(IOperation? value)=>value is not null&&WithoutConversion(value) is IPropertyReferenceOperation{
            Property.Name:"Inserted",Instance:IParameterReferenceOperation changes}&&
            SymbolEqualityComparer.Default.Equals(changes.Parameter,method.Parameters[1]);

        bool IsInput(IOperation? value)=>selected is null?IsInserted(value):
            value is not null&&WithoutConversion(value) is ILocalReferenceOperation reference&&
            SymbolEqualityComparer.Default.Equals(reference.Local,selected);

        bool ThrowsOnDuplicate(IfStatementSyntax guard)=>guard.Else is null&&
            OneStatement(guard.Statement) is ThrowStatementSyntax{Expression:{} failure}&&
            model.GetOperation(failure,cancellationToken) is IObjectCreationOperation{Arguments:[{Value.ConstantValue:{HasValue:true,Value:string}}]} exception&&
            exception.Type?.ToDisplayString()=="System.InvalidOperationException";

        bool Append(IObjectCreationOperation creation){
            if(creation.Initializer is not null||creation.Constructor is not{} constructor){return false;}
            var generated=constructor.GetAttributes().FirstOrDefault(static attribute=>
                attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.GeneratedRecordConstructorAttribute");
            foreach(var argument in creation.Arguments){
                if(argument.Parameter is not{} parameter||argument.IsImplicit){return false;}
                var member=generated?.ConstructorArguments[0].Values[parameter.Ordinal].Value as string??parameter.Name;
                if(member=="Key"&&ObjectCreation(argument.Value) is{} key){if(!Append(key)){return false;}continue;}
                var destination=target.Columns.SingleOrDefault(column=>column.MemberName==member);
                if(destination is null){return false;}
                var expression=Projection(argument.Value,destination);
                if(expression is null){return false;}
                columns.Add(destination.Name);
                arguments.Add(expression);
            }
            return true;
        }

        SqlServerTriggerProgram.Expression? Projection(IOperation value,NativeColumn destination){
            if(value is IPropertyReferenceOperation property&&SymbolEqualityComparer.Default.Equals(property.Instance switch{
                ILocalReferenceOperation reference=>reference.Local,
                IParameterReferenceOperation reference=>reference.Parameter,
                _=>null
            },row)
                &&source.Columns.SingleOrDefault(column=>column.MemberName==property.Property.Name) is{} input
                &&input.ClrType==destination.ClrType&&(!input.IsNullable||destination.IsNullable)){
                return new(SqlServerTriggerProgram.ExpressionKind.Column,Name:input.Name,Qualifier:"inserted");
            }
            return Constant(value) switch{
                {Operation:SqlConstraintOperation.Int32,Integer:{} integer}=>new(SqlServerTriggerProgram.ExpressionKind.Integer,Integer:integer),
                {Operation:SqlConstraintOperation.String,Literal:{} text}=>new(SqlServerTriggerProgram.ExpressionKind.Text,Name:text,Unicode:true),
                _=>null
            };
        }

        static StatementSyntax? OneStatement(StatementSyntax statement)=>statement is BlockSyntax block
            ?block.Statements is [var single]?single:null:statement;

        static IObjectCreationOperation? ObjectCreation(IOperation operation)=>operation switch{
            IObjectCreationOperation creation=>creation,
            IConversionOperation{IsImplicit:true,OperatorMethod:null,Operand:IObjectCreationOperation creation} conversion
                when SymbolEqualityComparer.Default.Equals(conversion.Type,creation.Type)=>creation,
            _=>null
        };

        static string? Path(IOperation? instance,IParameterSymbol database)=>instance switch{
            IParameterReferenceOperation parameter when SymbolEqualityComparer.Default.Equals(parameter.Parameter,database)=>"",
            IPropertyReferenceOperation property when Path(property.Instance,database) is{} owner=>owner.Length==0?property.Property.Name:owner+"."+property.Property.Name,
            _=>null
        };
    }

    private static SqlServerConstraintExpression? Predicate(IOperation operation,NativeTable table){
        if(operation is IParenthesizedOperation parenthesized){return Predicate(parenthesized.Operand,table);}
        if(operation.ConstantValue is {HasValue:true,Value:bool value}){
            return new(SqlConstraintOperation.Equal,new(SqlConstraintOperation.Int32,Integer:1),new(SqlConstraintOperation.Int32,Integer:value?1:0));
        }
        if(operation is IBinaryOperation{OperatorKind:BinaryOperatorKind.NotEquals,IsLifted:true,OperatorMethod:null} sqlTruth&&
            IsNullableBoolean(sqlTruth.LeftOperand.Type)&&WithoutConversion(sqlTruth.RightOperand).ConstantValue is{HasValue:true,Value:false}){
            return ThreeValuedPredicate(sqlTruth.LeftOperand,table);
        }
        if(operation is not IBinaryOperation{IsLifted:false} binary||
            binary.OperatorMethod is not null&&binary.OperatorMethod.ContainingType.SpecialType!=SpecialType.System_Decimal){return null;}
        var kind=binary.OperatorKind switch{
            BinaryOperatorKind.ConditionalAnd=>SqlConstraintOperation.And,BinaryOperatorKind.ConditionalOr=>SqlConstraintOperation.Or,
            BinaryOperatorKind.Equals=>SqlConstraintOperation.Equal,BinaryOperatorKind.NotEquals=>SqlConstraintOperation.NotEqual,
            BinaryOperatorKind.LessThan=>SqlConstraintOperation.Less,BinaryOperatorKind.LessThanOrEqual=>SqlConstraintOperation.LessOrEqual,
            BinaryOperatorKind.GreaterThan=>SqlConstraintOperation.Greater,BinaryOperatorKind.GreaterThanOrEqual=>SqlConstraintOperation.GreaterOrEqual,
            _=>(SqlConstraintOperation?)null
        };
        if(kind is null){return null;}
        if(kind is SqlConstraintOperation.And or SqlConstraintOperation.Or){
            return Predicate(binary.LeftOperand,table) is{} left&&Predicate(binary.RightOperand,table) is{} right?new(kind.Value,left,right):null;
        }
        return NumericOperand(binary.LeftOperand,table) is{} first&&NumericOperand(binary.RightOperand,table) is{} second?new(kind.Value,first,second):null;
    }

    private static SqlServerConstraintExpression? ThreeValuedPredicate(IOperation operation,NativeTable table){
        operation=WithoutConversion(operation);
        if(operation is IBinaryOperation{OperatorMethod:null,OperatorKind:BinaryOperatorKind.And or BinaryOperatorKind.Or} logical&&
            IsNullableBoolean(logical.Type)){
            if(ThreeValuedPredicate(logical.LeftOperand,table) is not{} left||ThreeValuedPredicate(logical.RightOperand,table) is not{} right){return null;}
            return new(logical.OperatorKind==BinaryOperatorKind.And?SqlConstraintOperation.And:SqlConstraintOperation.Or,left,right);
        }
        if(operation is IIsPatternOperation{Value:IPropertyReferenceOperation{Instance:IParameterReferenceOperation} property} test&&
            table.Columns.FirstOrDefault(column=>column.MemberName==property.Property.Name) is{} column){
            return test.Pattern switch{
                IConstantPatternOperation{Value.ConstantValue:{HasValue:true,Value:null}}=>new(SqlConstraintOperation.IsNull,new(SqlConstraintOperation.Column,Column:column.Name)),
                INegatedPatternOperation{Pattern:IConstantPatternOperation{Value.ConstantValue:{HasValue:true,Value:null}}}
                    =>new(SqlConstraintOperation.IsNotNull,new(SqlConstraintOperation.Column,Column:column.Name)),
                _=>null
            };
        }
        if(operation is IUnaryOperation{OperatorKind:UnaryOperatorKind.Not,OperatorMethod:null,Operand:IInvocationOperation negated}
            &&UnicodeLike(negated,SqlConstraintOperation.NotLike,table) is{} notLike){return notLike;}
        if(operation is IInvocationOperation match&&UnicodeLike(match,SqlConstraintOperation.Like,table) is{} like){return like;}
        if(operation is not IInvocationOperation {Instance:null,Arguments:[{Value:IInvocationOperation compare}]} comparison||
            !IsSqlCompare(comparison)||!IsSqlCompare(compare)){return null;}
        var kind=comparison.TargetMethod.Name switch{
            "Equal"=>SqlConstraintOperation.Equal,"NotEqual"=>SqlConstraintOperation.NotEqual,
            "Less"=>SqlConstraintOperation.Less,"LessOrEqual"=>SqlConstraintOperation.LessOrEqual,
            "Greater"=>SqlConstraintOperation.Greater,"GreaterOrEqual"=>SqlConstraintOperation.GreaterOrEqual,
            _=>(SqlConstraintOperation?)null
        };
        if(kind is null){return null;}
        if(compare.TargetMethod.Name=="CompareCheckText"){return TextComparison(compare,kind.Value,table);}
        if(compare.TargetMethod.Name!="Compare"||compare.TargetMethod.TypeArguments is not [var comparedType]||
            compare.Arguments is not [{Parameter.Ordinal:0,Value:var first},{Parameter.Ordinal:1,Value:var second}]){return null;}
        if(comparedType.SpecialType==SpecialType.System_Decimal&&NumericOperand(first,table,allowNull:true) is{} a&&
            NumericOperand(second,table,allowNull:true) is{} b){return new(kind.Value,a,b);}
        if(comparedType.SpecialType==SpecialType.System_DateTime&&DateOperand(first,table) is{} start&&DateOperand(second,table) is{} end){
            var useSqlDateTime=SqlServerImportedTableChecks.UsesClock(start.Expression)||SqlServerImportedTableChecks.UsesClock(end.Expression);
            if(start.CastDate!=(start.ColumnType==typeof(DateOnly)&&useSqlDateTime)||
                end.CastDate!=(end.ColumnType==typeof(DateOnly)&&useSqlDateTime)||
                !SqlServerImportedTableChecks.IsDateComparison(start.Expression,end.Expression,
                    name=>start.Expression.Column==name?start.ColumnType:end.ColumnType)){return null;}
            return new(kind.Value,start.Expression,end.Expression);
        }
        return null;
    }

    private static SqlServerConstraintExpression? UnicodeLike(IInvocationOperation call,SqlConstraintOperation kind,NativeTable table){
        if(call is not{Instance:null,TargetMethod:{Name:"IsUnicodeMatch",ContainingType:var matchType},
            Arguments:[{Parameter.Ordinal:0,Value:var value},{Parameter.Ordinal:1,Value:var pattern},
                {Parameter.Ordinal:2,Value:IInvocationOperation{Instance:null,TargetMethod:{Name:"Get",ContainingType:var collationType},
                    Arguments:[{Value.ConstantValue:{HasValue:true,Value:string name}}]}}]}
            ||matchType.ToDisplayString()!="Seamless.Database.SqlServer.Functions.SqlLike"
            ||collationType.ToDisplayString()!="Seamless.Database.SqlServer.Functions.SqlCollation"
            ||TextOperand(value,upper:false,table) is not{} input||TextOperand(pattern,upper:false,table) is not{} literal){return null;}
        var expression=new SqlServerConstraintExpression(kind,input,literal);
        var collation=SqlServerImportedTableChecks.UnicodeLikeCollation(expression,columnName=>{
            var column=table.Columns.First(item=>item.Name==columnName);
            return SqlServerImportedTableChecks.ReadTextCollation(column.SourceSqlTypeName??"nvarchar",column.SourceCollation);
        });
        return string.Equals(collation?.Name,name,StringComparison.OrdinalIgnoreCase)?expression:null;
    }

    private static SqlServerConstraintExpression? TextComparison(IInvocationOperation compare,SqlConstraintOperation kind,NativeTable table){
        if(compare.Arguments is not [{Parameter.Ordinal:0,Value:var first},{Parameter.Ordinal:1,Value:var second},
            {Parameter.Ordinal:2,Value:IInvocationOperation{Instance:null,TargetMethod:{Name:"Get",ContainingType:var collationType},
                Arguments:[{Value.ConstantValue:{HasValue:true,Value:string name}}]}},
            {Parameter.Ordinal:3,Value.ConstantValue:{HasValue:true,Value:bool upperFirst}},
            {Parameter.Ordinal:4,Value.ConstantValue:{HasValue:true,Value:bool upperSecond}}]
            ||collationType.ToDisplayString()!="Seamless.Database.SqlServer.Functions.SqlCollation"||
            TextOperand(first,upperFirst,table) is not{} left||TextOperand(second,upperSecond,table) is not{} right){return null;}
        var expression=new SqlServerConstraintExpression(kind,left,right);
        var collation=SqlServerImportedTableChecks.ComparisonCollation(expression,columnName=>{
            var column=table.Columns.First(item=>item.Name==columnName);
            // TextOperand は行の string と固定幅の文字列だけを受け付ける。標準の SQL 型は C# の型から nvarchar として復元する。
            return SqlServerImportedTableChecks.ReadTextCollation(column.SourceSqlTypeName??"nvarchar",column.SourceCollation);
        });
        if(!string.Equals(collation?.Name,name,StringComparison.OrdinalIgnoreCase)){return null;}
        return expression;
    }

    private static SqlServerConstraintExpression? TextOperand(IOperation operation,bool upper,NativeTable table){
        operation=FixedTextValue(WithoutConversion(operation));
        if(operation is IPropertyReferenceOperation{Instance:IParameterReferenceOperation} property&&
            (property.Property.Type.SpecialType==SpecialType.System_String||IsFixedText(property.Property.Type))&&
            table.Columns.FirstOrDefault(column=>column.MemberName==property.Property.Name) is{} column){
            var reference=new SqlServerConstraintExpression(SqlConstraintOperation.Column,Column:column.Name);
            if(upper){return new(SqlConstraintOperation.Upper,reference);}
            return reference;
        }
        if(upper){return null;}
        if(operation.ConstantValue is{HasValue:true,Value:null}){return new(SqlConstraintOperation.Null);}
        if(operation.ConstantValue is{HasValue:true,Value:string literal}){return new(SqlConstraintOperation.String,Literal:literal,Unicode:true);}
        if(operation is IInvocationOperation{Instance:null,TargetMethod.Name:"CheckAsciiLiteral",
            Arguments:[{Value.ConstantValue:{HasValue:true,Value:string ascii}}]} marker&&IsSqlCompare(marker)){
            return new(SqlConstraintOperation.String,Literal:ascii);
        }
        return null;
    }

    // 固定幅の列は ToString() で文字列にして渡す。列の参照まで戻し、string の列と同じ式として読む。
    private static IOperation FixedTextValue(IOperation operation)=>operation switch{
        // NULL を許す列の ToString() は NULL を空文字に変えるため、?. を付けない形は読まない。
        IInvocationOperation{TargetMethod:{Name:"ToString",Parameters.IsEmpty:true},Instance:{Type.OriginalDefinition.SpecialType:not SpecialType.System_Nullable_T} value}
            when IsFixedText(value.Type)=>WithoutConversion(value),
        IConditionalAccessOperation{Operation:{} value,WhenNotNull:IInvocationOperation{
            TargetMethod:{Name:"ToString",Parameters.IsEmpty:true},Instance:IConditionalAccessInstanceOperation}} when IsFixedText(value.Type)=>WithoutConversion(value),
        _=>operation
    };

    private static bool IsFixedText(ITypeSymbol? type)=>
        UnderlyingValueType(type) is INamedTypeSymbol{Name:"FixedText"} named&&named.ContainingNamespace.ToDisplayString()=="Seamless.Collections";

    private static (SqlServerConstraintExpression Expression,Type? ColumnType,bool CastDate)? DateOperand(IOperation operation,NativeTable table){
        const string temporal="Seamless.Database.SqlServer.Functions.SqlTemporal";
        const string dateFunctions="Seamless.Database.SqlServer.Functions.DateAndTimeFunctions";
        operation=WithoutConversion(operation);
        if(operation.ConstantValue is{HasValue:true,Value:null}){return (new(SqlConstraintOperation.Null),null,false);}
        if(StatementClock(operation)==SqlConstraintOperation.GetDate){return (new(SqlConstraintOperation.GetDate),null,false);}
        if(UnderlyingValueType(operation.Type)?.SpecialType==SpecialType.System_DateTime&&DateColumn(operation,table) is{} dateTime){
            return (dateTime,typeof(DateTime),false);
        }
        if(operation is not IInvocationOperation{Instance:null,Arguments:[{Value:var input}]} call||
            call.TargetMethod.ContainingType.ToDisplayString()!=temporal){return null;}
        input=WithoutConversion(input);
        if(call.TargetMethod.Name=="FromDateOnly"){
            if(UnderlyingValueType(input.Type)?.ToDisplayString()!="System.DateOnly"){return null;}
            if(DateColumn(input,table) is{} date){return (date,typeof(DateOnly),false);}
            if(input is IObjectCreationOperation{Arguments:[
                {Parameter.Ordinal:0,Value.ConstantValue:{HasValue:true,Value:int year}},
                {Parameter.Ordinal:1,Value.ConstantValue:{HasValue:true,Value:int month}},
                {Parameter.Ordinal:2,Value.ConstantValue:{HasValue:true,Value:int day}}]}){
                try{
                    var literal=new DateOnly(year,month,day).ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
                    return (new(SqlConstraintOperation.String,Literal:literal),null,false);
                }catch(ArgumentOutOfRangeException){return null;}
            }
            return null;
        }
        if(call.TargetMethod.Name!="ToDateTime"){return null;}
        if(input is IPropertyReferenceOperation{Instance:null,Property:{Name:"Now",ContainingType.SpecialType:SpecialType.System_DateTime}}){
            return (new(SqlConstraintOperation.GetDate),null,false);
        }
        if(input is IInvocationOperation add&&add.TargetMethod.Name=="DateAdd"&&add.TargetMethod.ContainingType.ToDisplayString()==dateFunctions&&
            add.Arguments is [{Parameter.Ordinal:0,Value:IFieldReferenceOperation part},{Parameter.Ordinal:1,Value:var amount},
                {Parameter.Ordinal:2,Value:var clock}]&&
            part.Field.Name is "Day" or "Year"&&Constant(WithoutConversion(amount)) is{} offset&&
            DateOperand(clock,table) is{Expression.Operation:SqlConstraintOperation.GetDate} current){
            var expression=new SqlServerConstraintExpression(part.Field.Name=="Day"?SqlConstraintOperation.DateAddDay:SqlConstraintOperation.DateAddYear,
                offset,current.Expression);
            if(SqlServerImportedTableChecks.TryReadDateAdd(expression,out _,out _)){return (expression,null,false);}
        }
        if(input is IInvocationOperation dateOnly&&dateOnly.TargetMethod.Name=="FromDateOnly"&&
            DateOperand(dateOnly,table) is{Expression.Operation:SqlConstraintOperation.Column,ColumnType:{} columnType} converted&&columnType==typeof(DateOnly)){
            return (converted.Expression,columnType,true);
        }
        return null;
    }

    private static SqlServerConstraintExpression? DateColumn(IOperation operation,NativeTable table){
        if(operation is IPropertyReferenceOperation{Instance:IParameterReferenceOperation} property&&
            table.Columns.FirstOrDefault(column=>column.MemberName==property.Property.Name) is{} column){
            return new(SqlConstraintOperation.Column,Column:column.Name);
        }
        return null;
    }

    private static bool IsSqlCompare(IInvocationOperation call)=>
        call.TargetMethod.ContainingType.ToDisplayString()=="Seamless.Database.SqlServer.Functions.SqlCompare";

    private static bool IsNullableBoolean(ITypeSymbol? type)=>
        type is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T,TypeArguments:[{SpecialType:SpecialType.System_Boolean}]};

    private static IOperation WithoutConversion(IOperation operation){
        while(true){
            if(operation is IParenthesizedOperation parentheses){operation=parentheses.Operand;continue;}
            if(operation is IConversionOperation{OperatorMethod:null} conversion){operation=conversion.Operand;continue;}
            return operation;
        }
    }

    private static SqlServerConstraintExpression? NumericOperand(IOperation operation,NativeTable table,bool allowNull=false){
        if(allowNull&&operation.ConstantValue is{HasValue:true,Value:null}){return new(SqlConstraintOperation.Null);}
        var type=allowNull?UnderlyingValueType(operation.Type):operation.Type;
        if(!Integer(type)&&type?.SpecialType!=SpecialType.System_Decimal&&!IsWrappedDecimal(type)){return null;}
        if(Constant(operation) is{} constant){return constant;}
        if(operation is IConversionOperation conversion&&
            (conversion.IsImplicit&&(conversion.OperatorMethod is null||conversion.OperatorMethod.ContainingType.SpecialType==SpecialType.System_Decimal)
                ||IsWrappedDecimal(conversion.OperatorMethod?.ContainingType)
                &&type?.SpecialType==SpecialType.System_Decimal)){
            return NumericOperand(conversion.Operand,table,allowNull);
        }
        if(operation is IParenthesizedOperation parenthesized){return NumericOperand(parenthesized.Operand,table,allowNull);}
        if(operation is IPropertyReferenceOperation{Instance:IParameterReferenceOperation} property
            &&table.Columns.FirstOrDefault(column=>column.MemberName==property.Property.Name) is{} column&&(allowNull||!column.IsNullable)){
            return new(SqlConstraintOperation.Column,Column:column.Name);
        }
        return null;
    }

    private static ITypeSymbol? UnderlyingValueType(ITypeSymbol? type)=>
        type is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T,TypeArguments:[var underlying]}?underlying:type;

    private static bool Integer(ITypeSymbol? type)=>type?.SpecialType is SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_Int32 or SpecialType.System_Int64;
    private static bool IsWrappedDecimal(ITypeSymbol? type)=>SqlServer.Types.FixedDecimal.IsType(type)||type?.ToDisplayString() is
        "Seamless.Database.SqlServer.Types.Money" or "Seamless.Database.SqlServer.Types.SmallMoney";

    private static SqlServerConstraintExpression? Default(IOperation operation)=>operation switch{
        _ when StatementClock(operation) is{} clock=>new(clock),
        IConversionOperation{OperatorMethod:null,Operand:var operand}
            when IsWrappedDecimal(operand.Type)=>Default(operand),
        IObjectCreationOperation{Constructor.ContainingType:{} type,Arguments:[{Value:var amount}]}
            when IsWrappedDecimal(type)=>Constant(amount),
        IPropertyReferenceOperation{Property.Name:"Value",Instance:IInvocationOperation
            {TargetMethod.Name:"ToDateTime",Arguments:[var clock]} temporal}
            when temporal.TargetMethod.ContainingType.ToDisplayString()=="Seamless.Database.SqlServer.Functions.SqlTemporal"&&
                WithoutConversion(clock.Value) is IPropertyReferenceOperation{Instance:null,Property:{Name:"Now",ContainingType.SpecialType:SpecialType.System_DateTime}}
                =>new(SqlConstraintOperation.GetDate),
        IPropertyReferenceOperation{Property.Name:"Value",Instance:IObjectCreationOperation creation} value
            when value.Property.ContainingType.ToDisplayString()=="System.Data.SqlTypes.SqlDateTime"&&
                creation.Arguments is [{Value:IPropertyReferenceOperation{Instance:null,Property:{Name:"Now",ContainingType.SpecialType:SpecialType.System_DateTime}}}]
                =>new(SqlConstraintOperation.GetDate),
        IPropertyReferenceOperation{Instance:null,Property.Name:"Zero" or "One"} bit
            when bit.Property.ContainingType.ToDisplayString()=="Seamless.Database.SqlServer.Types.Bit"
            =>new(SqlConstraintOperation.Int32,Integer:bit.Property.Name=="Zero"?0:1),
        IPropertyReferenceOperation{Instance:null,Property:{Name:"UtcNow",ContainingType.SpecialType:SpecialType.System_DateTime}}
            =>new(SqlConstraintOperation.SysUtcDateTime),
        IPropertyReferenceOperation{Instance:null,Property:{Name:"Now",ContainingType.SpecialType:SpecialType.System_DateTime}}
            =>new(SqlConstraintOperation.SysDateTime),
        IInvocationOperation{Instance:null,Arguments.IsEmpty:true,TargetMethod.Name:"NewGuid"} call
            when call.TargetMethod.ContainingType.ToDisplayString()=="System.Guid"=>new(SqlConstraintOperation.NewId),
        IInvocationOperation{Instance:null,Arguments.IsEmpty:true,TargetMethod.Name:"NewId"} call
            when call.TargetMethod.ContainingType.ToDisplayString()=="Seamless.Database.SqlServer.Functions.SystemFunctions"=>new(SqlConstraintOperation.NewId),
        _=>Constant(operation)
    };

    private static SqlConstraintOperation? StatementClock(IOperation operation){
        if(operation is not IInvocationOperation{Instance:null,Arguments:[{Value:IInvocationOperation
            {Instance:null,Arguments.IsEmpty:true,TargetMethod.Name:"ForCurrentStatement"} session}]} call||
            session.TargetMethod.ContainingType.ToDisplayString()!="Seamless.Database.SqlServer.Functions.SqlSession"||
            call.TargetMethod.ContainingType.ToDisplayString()!="Seamless.Database.SqlServer.Functions.DateAndTimeFunctions"){return null;}
        return call.TargetMethod.Name switch{
            "GetDate"=>SqlConstraintOperation.GetDate,
            "SysDateTime"=>SqlConstraintOperation.SysDateTime,
            "SysUtcDateTime"=>SqlConstraintOperation.SysUtcDateTime,
            _=>null
        };
    }

    private static SqlServerConstraintExpression? Constant(IOperation operation){
        if(!operation.ConstantValue.HasValue){return null;}
        return operation.ConstantValue.Value switch{
            null=>new(SqlConstraintOperation.Null),
            bool value=>new(SqlConstraintOperation.Int32,Integer:value?1:0),
            byte value=>new(SqlConstraintOperation.Int32,Integer:value),
            short value=>new(SqlConstraintOperation.Int32,Integer:value),
            int value when value>=0=>new(SqlConstraintOperation.Int32,Integer:value),
            int value=>new(SqlConstraintOperation.Negate,new(SqlConstraintOperation.Number,Literal:(-(long)value).ToString(CultureInfo.InvariantCulture))),
            long value when value>=0=>new(SqlConstraintOperation.Number,Literal:value.ToString(CultureInfo.InvariantCulture)),
            long value=>new(SqlConstraintOperation.Negate,new(SqlConstraintOperation.Number,Literal:(-(decimal)value).ToString(CultureInfo.InvariantCulture))),
            decimal value when value>=0=>new(SqlConstraintOperation.Number,Literal:value.ToString(CultureInfo.InvariantCulture)),
            decimal value=>new(SqlConstraintOperation.Negate,new(SqlConstraintOperation.Number,Literal:(-value).ToString(CultureInfo.InvariantCulture))),
            string value=>new(SqlConstraintOperation.String,Literal:value,Unicode:true),
            _=>null
        };
    }
}
