using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.Compilation;

internal sealed record PublishedTableRule(string TablePath,string Schema,string Table,string Group,string Name,string? Column,
    SqlServerConstraintExpression? Expression,NativeSourceLocation? Location,SqlServerTriggerProgram? Trigger){
    internal bool IsDisabled{get;init;}

    internal static IReadOnlyList<PublishedTableRule> Read(CSharpCompilation compilation,INamedTypeSymbol database,
        IReadOnlyDictionary<string,NativeTable> tables,CancellationToken cancellationToken){
        var key="Seamless.TableRule."+Shared.Database.Generation.DatabaseGenerationHelpers.PlainName(database);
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
            var column=group=="Default"?table?.Columns.FirstOrDefault(item=>item.MemberName==member.Name):null;
            SqlServerConstraintExpression? expression=null;
            if(table is not null&&body is not null&&compilation.GetSemanticModel(body.SyntaxTree).GetOperation(body,cancellationToken) is{} operation){
                expression=group=="Check"?Condition(operation,table,unknown:true):column is null?null:Default(operation,column);
            }
            var trigger=table is not null&&group=="AfterInsert"&&syntax is MethodDeclarationSyntax declaration&&member is IMethodSymbol methodSymbol
                ?AfterInsert(compilation.GetSemanticModel(declaration.SyntaxTree),declaration,methodSymbol,table,tables,cancellationToken):null;
            result.Add(new(path,table?.Schema??"",table?.Name??"",group,member.Name,column?.Name,expression,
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
            if(Condition(condition,source,unknown:false) is not{} bound||SqlServerImportedInsertTriggers.WriteFilter(bound) is not{} sql){return null;}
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

    /// <summary>
    /// C# の条件を SQL の条件に読み替える。unknown は、SQL の答えが「不明」のときにどちらとして扱われるか(検査は true、トリガーの条件は false)。
    /// 行のどの値でも(NULL を含めて)C# と同じ答えになる SQL だけを返し、できないときは null を返す。
    /// </summary>
    internal static SqlServerConstraintExpression? Condition(IOperation operation,NativeTable table,bool unknown)=>
        Condition(operation,table,unknown,negate:false,[],[]);

    // nonNull は、ここでは NULL を考えなくてよい列。checkedColumns は、そのうち C# でも先に NULL を確かめてある列(.Value や .TrimEnd を呼べる)。
    private static SqlServerConstraintExpression? Condition(IOperation operation,NativeTable table,bool unknown,bool negate,
        ImmutableHashSet<string> nonNull,ImmutableHashSet<string> checkedColumns){
        while(true){
            if(operation is IParenthesizedOperation parentheses){operation=parentheses.Operand;}
            else if(operation is IUnaryOperation{OperatorKind:UnaryOperatorKind.Not,OperatorMethod:null,Type.SpecialType:SpecialType.System_Boolean} not){operation=not.Operand;negate=!negate;}
            else{break;}
        }
        if(operation.ConstantValue is {HasValue:true,Value:bool value}){
            return new(SqlConstraintOperation.Equal,new(SqlConstraintOperation.Int32,Integer:1),new(SqlConstraintOperation.Int32,Integer:value!=negate?1:0));
        }
        if(operation is IBinaryOperation{OperatorKind:BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr,OperatorMethod:null} list){
            return Conditions(list,table,unknown,negate,nonNull,checkedColumns);
        }
        if(NullTest(operation,table) is{} test){return new(test.IsNull!=negate?SqlConstraintOperation.IsNull:SqlConstraintOperation.IsNotNull,new(SqlConstraintOperation.Column,Column:test.Column));}
        if(TruthTest(operation) is{} truth){
            if(UnicodeLike(truth.Value,table) is{} like){
                // null!=false のように、NULL のときの答えは == か != かで決まる。
                var kind=like.Operation==SqlConstraintOperation.Like==truth.Expected==truth.IsEqual!=negate?SqlConstraintOperation.Like:SqlConstraintOperation.NotLike;
                return AtNull(like with{Operation=kind},[like.Left!.Column!],!truth.IsEqual!=negate,default,unknown,table,nonNull);
            }
            // 前に公開した C# の、NULL を含む3つの値で組み立てた式。
            return !negate&&(truth is{IsEqual:false,Expected:false}&&unknown||truth is{IsEqual:true,Expected:true}&&!unknown)?ThreeValuedPredicate(truth.Value,table):null;
        }
        if(operation is not IBinaryOperation comparison||Comparison(comparison.OperatorKind) is not{} symbol){return null;}
        if(comparison.OperatorMethod is{} method&&method.ContainingType.SpecialType!=SpecialType.System_Decimal&&!IsWrappedDecimal(method.ContainingType)
            &&method.ContainingType.ToDisplayString() is not("System.DateTime" or "System.DateOnly")){return null;}
        var read=TextComparison(comparison,symbol,table,checkedColumns)??DateComparison(comparison,symbol,table,checkedColumns);
        if(read is null&&NumericOperand(comparison.LeftOperand,table,allowNull:true) is{} left&&NumericOperand(comparison.RightOperand,table,allowNull:true) is{} right
            &&left.Operation!=SqlConstraintOperation.Null&&right.Operation!=SqlConstraintOperation.Null){read=new(symbol,left,right);}
        if(read is null){return null;}
        // C# の比較は、片方が NULL なら != だけが真、両方 NULL なら == だけが真(大小はどちらも偽)。
        var different=(symbol==SqlConstraintOperation.NotEqual)!=negate;
        var same=(symbol==SqlConstraintOperation.Equal)!=negate;
        var sql=negate?read with{Operation=Opposite(symbol)}:read;
        return AtNull(sql,[ColumnOf(sql.Left!),ColumnOf(sql.Right!)],different,same,unknown,table,nonNull);
    }

    // && と || の並び。NULL の確認がある列は、並びのほかの式では NULL にならないとみなす。
    private static SqlServerConstraintExpression? Conditions(IBinaryOperation list,NativeTable table,bool unknown,bool negate,
        ImmutableHashSet<string> nonNull,ImmutableHashSet<string> checkedColumns){
        var isOr=list.OperatorKind==BinaryOperatorKind.ConditionalOr!=negate;
        var items=new List<(IOperation Operation,bool Negate,string? Guard)>();
        Collect(list,negate);
        var others=nonNull.Union(items.Select(static item=>item.Guard).OfType<string>());
        var guards=new List<string>();
        var conditions=new List<SqlServerConstraintExpression>();
        foreach(var item in items){
            if(item.Guard is{} guard){
                if(!guards.Contains(guard)){guards.Add(guard);}
                checkedColumns=checkedColumns.Add(guard);
                continue;
            }
            if(Condition(item.Operation,table,unknown,item.Negate,others,checkedColumns) is not{} condition){return null;}
            conditions.Add(condition);
        }
        // NULL のときに SQL の答えが不明になり、それで C# と同じになるなら、NULL の確認は SQL に要らない。
        var needed=guards.Where(guard=>isOr!=unknown||!conditions.Any(condition=>IsUnknownAtNull(condition,guard,unknown)))
            .Select(guard=>new SqlServerConstraintExpression(isOr?SqlConstraintOperation.IsNull:SqlConstraintOperation.IsNotNull,new(SqlConstraintOperation.Column,Column:guard)));
        return Join(isOr?SqlConstraintOperation.Or:SqlConstraintOperation.And,[..needed,..conditions]);

        void Collect(IOperation operation,bool inverted){
            while(true){
                if(operation is IParenthesizedOperation parentheses){operation=parentheses.Operand;}
                else if(operation is IUnaryOperation{OperatorKind:UnaryOperatorKind.Not,OperatorMethod:null,Type.SpecialType:SpecialType.System_Boolean} not){operation=not.Operand;inverted=!inverted;}
                else{break;}
            }
            if(operation is IBinaryOperation{OperatorKind:BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr,OperatorMethod:null} inner
                &&inner.OperatorKind==BinaryOperatorKind.ConditionalOr!=inverted==isOr){
                Collect(inner.LeftOperand,inverted);
                Collect(inner.RightOperand,inverted);
                return;
            }
            var guard=NullTest(operation,table) is{} test&&test.IsNull!=inverted==isOr?test.Column:null;
            items.Add((operation,inverted,guard));
        }
    }

    // 列が NULL の行で、式の答えが必ず unknown になるか(不明を unknown とみなした答え)。
    private static bool IsUnknownAtNull(SqlServerConstraintExpression expression,string column,bool unknown)=>expression.Operation switch{
        SqlConstraintOperation.And or SqlConstraintOperation.Or=>expression.Operation==SqlConstraintOperation.Or==unknown
            ?IsUnknownAtNull(expression.Left!,column,unknown)||IsUnknownAtNull(expression.Right!,column,unknown)
            :IsUnknownAtNull(expression.Left!,column,unknown)&&IsUnknownAtNull(expression.Right!,column,unknown),
        SqlConstraintOperation.IsNull=>unknown&&expression.Left!.Column==column,
        SqlConstraintOperation.IsNotNull=>!unknown&&expression.Left!.Column==column,
        _=>ColumnOf(expression.Left!)==column||ColumnOf(expression.Right!)==column
    };

    /// <summary>
    /// 比べる列が NULL のとき、C# の答え(片方だけ NULL なら one、両方 NULL なら both)と SQL の答え(unknown)が違うなら、NULL の条件を足す。
    /// </summary>
    private static SqlServerConstraintExpression AtNull(SqlServerConstraintExpression comparison,string?[] operands,bool one,bool both,bool unknown,
        NativeTable table,ImmutableHashSet<string> nonNull){
        var columns=operands.Where(name=>name is not null&&!nonNull.Contains(name)&&table.Columns.First(column=>column.Name==name).IsNullable).ToArray();
        if(columns.Length==0){return comparison;}
        var (outer,inner)=unknown?(SqlConstraintOperation.And,SqlConstraintOperation.Or):(SqlConstraintOperation.Or,SqlConstraintOperation.And);
        // unknown が true なら「NULL でない」を && で、false なら「NULL である」を || で足す。
        SqlServerConstraintExpression First(string name)=>new(unknown?SqlConstraintOperation.IsNotNull:SqlConstraintOperation.IsNull,new(SqlConstraintOperation.Column,Column:name));
        SqlServerConstraintExpression Other(string name)=>new(unknown?SqlConstraintOperation.IsNull:SqlConstraintOperation.IsNotNull,new(SqlConstraintOperation.Column,Column:name));
        if(columns.Length==1||columns[0]==columns[1]){
            // 同じ列どうしを比べるときは、NULL なら両方とも NULL になる。
            var answer=columns.Length==1?one:both;
            return answer==unknown?comparison:new(outer,comparison,First(columns[0]!));
        }
        var (a,b)=(columns[0]!,columns[1]!);
        if(one!=unknown){comparison=both!=unknown
            ?Join(outer,[comparison,First(a),First(b)])
            :Join(outer,[comparison,new(inner,First(a),Other(b)),new(inner,Other(a),First(b))]);}
        else if(both!=unknown){comparison=new(outer,comparison,new(inner,First(a),First(b)));}
        return comparison;
    }

    private static SqlServerConstraintExpression Join(SqlConstraintOperation operation,IEnumerable<SqlServerConstraintExpression> items)=>
        items.Aggregate((left,right)=>new(operation,left,right));

    private static string? ColumnOf(SqlServerConstraintExpression operand)=>operand.Operation switch{
        SqlConstraintOperation.Column=>operand.Column,
        SqlConstraintOperation.Upper=>ColumnOf(operand.Left!),
        _=>null
    };

    private static SqlConstraintOperation? Comparison(BinaryOperatorKind kind)=>kind switch{
        BinaryOperatorKind.Equals=>SqlConstraintOperation.Equal,BinaryOperatorKind.NotEquals=>SqlConstraintOperation.NotEqual,
        BinaryOperatorKind.LessThan=>SqlConstraintOperation.Less,BinaryOperatorKind.LessThanOrEqual=>SqlConstraintOperation.LessOrEqual,
        BinaryOperatorKind.GreaterThan=>SqlConstraintOperation.Greater,BinaryOperatorKind.GreaterThanOrEqual=>SqlConstraintOperation.GreaterOrEqual,
        _=>null
    };

    private static SqlConstraintOperation Opposite(SqlConstraintOperation operation)=>operation switch{
        SqlConstraintOperation.Equal=>SqlConstraintOperation.NotEqual,SqlConstraintOperation.NotEqual=>SqlConstraintOperation.Equal,
        SqlConstraintOperation.Less=>SqlConstraintOperation.GreaterOrEqual,SqlConstraintOperation.GreaterOrEqual=>SqlConstraintOperation.Less,
        SqlConstraintOperation.Greater=>SqlConstraintOperation.LessOrEqual,_=>SqlConstraintOperation.Greater
    };

    // 左右を入れ替えたときの比較。
    private static SqlConstraintOperation Swap(SqlConstraintOperation operation)=>operation switch{
        SqlConstraintOperation.Less=>SqlConstraintOperation.Greater,SqlConstraintOperation.Greater=>SqlConstraintOperation.Less,
        SqlConstraintOperation.LessOrEqual=>SqlConstraintOperation.GreaterOrEqual,SqlConstraintOperation.GreaterOrEqual=>SqlConstraintOperation.LessOrEqual,
        _=>operation
    };

    // row.X==null、row.X is null と、その逆。
    private static (string Column,bool IsNull)? NullTest(IOperation operation,NativeTable table){
        if(operation is IBinaryOperation{OperatorKind:BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals} binary){
            var (value,other)=IsNull(binary.RightOperand)?(binary.LeftOperand,binary.RightOperand):(binary.RightOperand,binary.LeftOperand);
            return IsNull(other)&&RowColumn(WithoutConversion(value),table) is{} compared?(compared.Name,binary.OperatorKind==BinaryOperatorKind.Equals):null;
        }
        if(operation is not IIsPatternOperation test||RowColumn(WithoutConversion(test.Value),table) is not{} column){return null;}
        return test.Pattern switch{
            IConstantPatternOperation{Value:{} constant} when IsNull(constant)=>(column.Name,true),
            INegatedPatternOperation{Pattern:IConstantPatternOperation{Value:{} constant}} when IsNull(constant)=>(column.Name,false),
            _=>null
        };

        static bool IsNull(IOperation value)=>WithoutConversion(value).ConstantValue is{HasValue:true,Value:null};
    }

    private static NativeColumn? RowColumn(IOperation operation,NativeTable table)=>
        operation is IPropertyReferenceOperation{Instance:IParameterReferenceOperation} property
            ?table.Columns.FirstOrDefault(column=>column.MemberName==property.Property.Name):null;

    // bool? を true・false と比べる式。
    private static (IOperation Value,bool IsEqual,bool Expected)? TruthTest(IOperation operation)=>
        operation is IBinaryOperation{OperatorKind:BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals,OperatorMethod:null} binary&&IsNullableBoolean(binary.LeftOperand.Type)
            &&WithoutConversion(binary.RightOperand).ConstantValue is{HasValue:true,Value:bool expected}
            ?(WithoutConversion(binary.LeftOperand),binary.OperatorKind==BinaryOperatorKind.Equals,expected):null;

    // string.Compare(a,b,比べ方.Culture,比べ方.Options)==0 と string.CompareOrdinal(a,b)==0 と 比べ方.Compare(a,b)==0。
    private static SqlServerConstraintExpression? TextComparison(IBinaryOperation comparison,SqlConstraintOperation symbol,NativeTable table,ImmutableHashSet<string> checkedColumns){
        if(WithoutConversion(comparison.LeftOperand) is not IInvocationOperation{Instance:null,TargetMethod:{} method,Arguments:var arguments}
            ||comparison.RightOperand.ConstantValue is not{HasValue:true,Value:0}){return null;}
        string? culture=null;
        CompareOptions? options=null;
        string? rule=null;
        // 後ろの空白を取っていない値と、取った列があるか。
        var (keepsSpaces,trimsSpaces)=(false,false);
        var upperCultures=new HashSet<string>(StringComparer.Ordinal);
        if(method.ContainingType.SpecialType!=SpecialType.System_String){
            rule=method is{Name:"Compare",Parameters.Length:2}?RuleCollation(method,comparison.SemanticModel):null;
            if(rule is null){return null;}
        }else if(method.Name=="Compare"&&method.Parameters.Length==4&&method.Parameters[2].Type.Name==nameof(CultureInfo)){
            culture=CultureName(Argument(2));
            if(Argument(3).ConstantValue is{HasValue:true,Value:int flags}){options=(CompareOptions)flags;}
            if(culture is null||options is null){return null;}
        }else if(method.Name!="CompareOrdinal"||arguments.Length!=2){return null;}
        if(Text(Argument(0)) is not{} left||Text(Argument(1)) is not{} right){return null;}
        var expression=new SqlServerConstraintExpression(symbol,left,right);
        // 列の照合順序と同じ比べ方のときだけ、SQL の比較と同じ意味になる。
        return SqlServerImportedTableChecks.ComparisonCollation(expression,ReadCollation) is{} collation&&Matches(collation)?expression:null;

        IOperation Argument(int ordinal)=>WithoutConversion(arguments.First(argument=>argument.Parameter?.Ordinal==ordinal).Value);
        // 列の照合順序と違う文化の大文字は、SQL の UPPER と違うことがある。
        bool Matches(SqlCollation collation)=>upperCultures.All(name=>name==collation.CultureName)
            &&!(collation.IgnoresTrailingSpaces?keepsSpaces:trimsSpaces)
            &&(collation.SeparatesQuotes||rule is not null?collation.Name.Equals(rule,StringComparison.OrdinalIgnoreCase)
                :collation.IsBinary?options is null&&culture is null:options==collation.Options&&culture==collation.CultureName);
        SqlCollation? ReadCollation(string name){
            var column=table.Columns.First(item=>item.Name==name);
            // 標準の SQL 型は、C# の型から nvarchar として復元する。
            return SqlServerImportedTableChecks.ReadTextCollation(column.SourceSqlTypeName??"nvarchar",column.SourceCollation);
        }

        SqlServerConstraintExpression? Text(IOperation value){
            // SQL の比較は後ろの空白の違いを無視するので、後ろに空白のある定数や、空白を取らない列は同じ意味にならない。
            if(value.ConstantValue is{HasValue:true,Value:string literal}){
                keepsSpaces|=literal.EndsWith(' ');
                return new(SqlConstraintOperation.String,Literal:literal,Unicode:true);
            }
            var (trimmed,upper,optional)=(false,false,false);
            if(value is IConditionalAccessOperation{Operation:{} source,WhenNotNull:{} rest}){
                optional=true;
                if(!Calls(rest,out var end)||end is not IConditionalAccessInstanceOperation){return null;}
                value=WithoutConversion(source);
            }else{
                if(!Calls(value,out var end)){return null;}
                value=end;
                // Nullable の .Value は、先に NULL を確かめてあるときだけ値になる。
                if(value is IPropertyReferenceOperation{Property:{Name:"Value",ContainingType.OriginalDefinition.SpecialType:SpecialType.System_Nullable_T},Instance:{} wrapped}){value=WithoutConversion(wrapped);}
            }
            keepsSpaces|=!trimmed;
            trimsSpaces|=trimmed;
            if(RowColumn(value,table) is not{} column||value.Type?.SpecialType!=SpecialType.System_String&&!IsFixedText(value.Type)
                ||!optional&&column.IsNullable&&!checkedColumns.Contains(column.Name)){return null;}
            var reference=new SqlServerConstraintExpression(SqlConstraintOperation.Column,Column:column.Name);
            return upper?new(SqlConstraintOperation.Upper,reference):reference;

            // 列に続けて呼んだ TrimEnd(' ')、ToUpper(比べ方.Culture)、固定幅の列の ToString() をたどる。
            bool Calls(IOperation call,out IOperation end){
                end=WithoutConversion(call);
                while(end is IInvocationOperation{Instance:{} instance,TargetMethod:var target} step){
                    if(target.ContainingType.SpecialType==SpecialType.System_String&&target.Name=="TrimEnd"&&step.Arguments is [{Value.ConstantValue:{HasValue:true,Value:' '}}]){trimmed=true;}
                    else if(target.ContainingType.SpecialType==SpecialType.System_String&&target.Name=="ToUpper"&&step.Arguments is [{Value:var by}]&&CultureName(WithoutConversion(by)) is{} name){
                        upperCultures.Add(name);
                        upper=true;
                    }else if(target.Name!="ToString"||!target.Parameters.IsEmpty||!IsFixedText(instance.Type)){return false;}
                    end=WithoutConversion(instance);
                }
                return true;
            }
        }
    }

    // 取り込みが作る比べ方の型の Compare。中の SqlCollation.Get("名前") から照合順序の名前を読む。
    private static string? RuleCollation(IMethodSymbol method,SemanticModel? model)=>
        (method.ContainingType.Name==TextRuleSource.Name||method.ContainingType.ContainingType?.Name==TextRuleSource.Name)
            &&method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is MethodDeclarationSyntax{ExpressionBody.Expression:{} body}
            &&model?.Compilation.GetSemanticModel(body.SyntaxTree) is{} source
            ?body.DescendantNodes().OfType<InvocationExpressionSyntax>().Select(call=>source.GetOperation(call)).OfType<IInvocationOperation>()
                .Where(static call=>call is{TargetMethod:{Name:"Get",ContainingType:var type},Arguments:[{Value.ConstantValue:{HasValue:true,Value:string}}]}&&type.ToDisplayString()==typeof(SqlCollation).FullName)
                .Select(static call=>(string?)call.Arguments[0].Value.ConstantValue.Value).SingleOrDefault():null;

    // CultureInfo.GetCultureInfo("名前")、または、それを入れた static readonly の項目。
    private static string? CultureName(IOperation operation){
        if(operation is IFieldReferenceOperation{Field:{IsStatic:true,IsReadOnly:true} field}&&operation.SemanticModel is{} model
            &&field.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax{Initializer.Value:{} initial}){
            if(model.Compilation.GetSemanticModel(initial.SyntaxTree).GetOperation(initial) is not{} source){return null;}
            operation=WithoutConversion(source);
        }
        return operation is IInvocationOperation{Instance:null,TargetMethod:{Name:"GetCultureInfo",ContainingType:var type},Arguments:[{Value.ConstantValue:{HasValue:true,Value:string name}}]}
            &&type.ToDisplayString()=="System.Globalization.CultureInfo"?name:null;
    }

    // DateOnly・DateTime の列と、定数、DateTime.Now の比較。
    private static SqlServerConstraintExpression? DateComparison(IBinaryOperation comparison,SqlConstraintOperation symbol,NativeTable table,ImmutableHashSet<string> checkedColumns){
        if(Date(comparison.LeftOperand) is not{} left||Date(comparison.RightOperand) is not{} right){return null;}
        // DateOnly.FromDateTime(時刻) は時刻を切り捨てる。列<=日付 と 列>日付 だけが、時刻のまま比べる SQL と同じ答えになる。
        if(right.IsTruncated&&symbol is not(SqlConstraintOperation.LessOrEqual or SqlConstraintOperation.Greater)
            ||left.IsTruncated&&Swap(symbol) is not(SqlConstraintOperation.LessOrEqual or SqlConstraintOperation.Greater)){return null;}
        var (a,b)=(left.Expression,right.Expression);
        return SqlServerImportedTableChecks.IsDateComparison(a,b,name=>a.Column==name?left.ColumnType:right.ColumnType)?new(symbol,a,b):null;

        (SqlServerConstraintExpression Expression,Type? ColumnType,bool IsTruncated)? Date(IOperation operation){
            operation=WithoutConversion(operation);
            var type=UnderlyingValueType(operation.Type)?.ToDisplayString();
            if(type is not("System.DateTime" or "System.DateOnly")){return null;}
            if(RowColumn(operation,table) is{} column){
                return (new(SqlConstraintOperation.Column,Column:column.Name),type=="System.DateOnly"?typeof(DateOnly):typeof(DateTime),false);
            }
            if(DateLiteral(operation) is{} literal){return (literal,null,false);}
            if(Clock(operation) is{} clock){return (clock,null,false);}
            if(operation is not IInvocationOperation call){return null;}
            if(call is{Instance:null,TargetMethod:{Name:"FromDateTime",ContainingType:var owner},Arguments:[{Value:var time}]}&&owner.ToDisplayString()=="System.DateOnly"){
                return Clock(WithoutConversion(time)) is{} truncated?(truncated,null,true):null;
            }
            // 日付の列.ToDateTime(TimeOnly.MinValue) は、SQL が日付を時刻と比べるときの値。
            if(call is not{TargetMethod:{Name:"ToDateTime",ContainingType:var date},Instance:{} instance,Arguments:[{Value:IFieldReferenceOperation or IPropertyReferenceOperation} midnight]}
                ||date.ToDisplayString()!="System.DateOnly"||(midnight.Value as IPropertyReferenceOperation)?.Property.ToDisplayString()!="System.TimeOnly.MinValue"){return null;}
            instance=WithoutConversion(instance);
            var wrapped=instance is IPropertyReferenceOperation{Property:{Name:"Value",ContainingType.OriginalDefinition.SpecialType:SpecialType.System_Nullable_T},Instance:{} inner}?WithoutConversion(inner):instance;
            return RowColumn(wrapped,table) is{} converted&&(!converted.IsNullable||checkedColumns.Contains(converted.Name))
                ?(new(SqlConstraintOperation.Column,Column:converted.Name),typeof(DateOnly),false):null;
        }

        // DateTime.Now か SQL の文の時刻と、それに日・年を足したもの。
        static SqlServerConstraintExpression? Clock(IOperation operation){
            if(IsNow(operation)){return new(SqlConstraintOperation.GetDate);}
            if(operation is not IInvocationOperation{TargetMethod:{Name:"AddDays" or "AddYears",ContainingType.SpecialType:SpecialType.System_DateTime} add,Instance:{} instance,Arguments:[{Value:var amount}]}
                ||!IsNow(WithoutConversion(instance))||Constant(WithoutConversion(amount)) is not{} increment){return null;}
            var expression=new SqlServerConstraintExpression(add.Name=="AddDays"?SqlConstraintOperation.DateAddDay:SqlConstraintOperation.DateAddYear,increment,new(SqlConstraintOperation.GetDate));
            return SqlServerImportedTableChecks.TryReadDateAdd(expression,out _,out _)?expression:null;

            static bool IsNow(IOperation operation)=>IsClock(operation,"Now")||StatementClock(operation)==SqlConstraintOperation.GetDate;
        }
    }

    private static bool IsClock(IOperation operation,string name)=>
        operation is IPropertyReferenceOperation{Instance:null,Property:{ContainingType.SpecialType:SpecialType.System_DateTime} property}&&property.Name==name;

    private static SqlServerConstraintExpression? DateLiteral(IOperation operation){
        if(operation is not IObjectCreationOperation{Type:{} type,Arguments:[
            {Parameter.Ordinal:0,Value.ConstantValue:{HasValue:true,Value:int year}},
            {Parameter.Ordinal:1,Value.ConstantValue:{HasValue:true,Value:int month}},
            {Parameter.Ordinal:2,Value.ConstantValue:{HasValue:true,Value:int day}}]}||type.ToDisplayString()!="System.DateOnly"){return null;}
        try{return new(SqlConstraintOperation.String,Literal:new DateOnly(year,month,day).ToString("yyyy-MM-dd",CultureInfo.InvariantCulture));}
        catch(ArgumentOutOfRangeException){return null;}
    }

    // ここから下の SqlCompare・SqlTemporal を使う形は、もう生成しない。
    // 前に取り込んで保存した C# を組み立て直したり、SQL へ書き出したりするときに要るので、読めるままにする。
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
        if(UnicodeLike(operation,table) is{} like){return like;}
        if(operation is not IInvocationOperation {Instance:null,Arguments:[{Value:IInvocationOperation compare}]} comparison||
            !IsSqlCompare(comparison)||!IsSqlCompare(compare)){return null;}
        var kind=comparison.TargetMethod.Name switch{
            "Equal"=>SqlConstraintOperation.Equal,"NotEqual"=>SqlConstraintOperation.NotEqual,
            "Less"=>SqlConstraintOperation.Less,"LessOrEqual"=>SqlConstraintOperation.LessOrEqual,
            "Greater"=>SqlConstraintOperation.Greater,"GreaterOrEqual"=>SqlConstraintOperation.GreaterOrEqual,
            _=>(SqlConstraintOperation?)null
        };
        if(kind is null){return null;}
        if(compare.TargetMethod.Name=="CompareCheckText"){return CheckedTextComparison(compare,kind.Value,table);}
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

    private static SqlServerConstraintExpression? UnicodeLike(IOperation operation,NativeTable table){
        var kind=SqlConstraintOperation.Like;
        if(operation is IUnaryOperation{OperatorKind:UnaryOperatorKind.Not,OperatorMethod:null} not){
            operation=WithoutConversion(not.Operand);
            kind=SqlConstraintOperation.NotLike;
        }
        if(operation is not IInvocationOperation{Instance:null,TargetMethod:{Name:"IsUnicodeMatch",ContainingType:var matchType},
            Arguments:[{Parameter.Ordinal:0,Value:var value},{Parameter.Ordinal:1,Value:var pattern},
                {Parameter.Ordinal:2,Value:IInvocationOperation{Instance:null,TargetMethod:{Name:"Get",ContainingType:var collationType},
                    Arguments:[{Value.ConstantValue:{HasValue:true,Value:string name}}]}},..var escape]}
            // ESCAPE を書いていないものだけを読む。
            ||escape is not ([] or [{ArgumentKind:ArgumentKind.DefaultValue}])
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

    private static SqlServerConstraintExpression? CheckedTextComparison(IInvocationOperation compare,SqlConstraintOperation kind,NativeTable table){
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
            return DateLiteral(input) is{} literal?(literal,null,false):null;
        }
        if(call.TargetMethod.Name!="ToDateTime"){return null;}
        if(IsClock(input,"Now")){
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

    private static SqlServerConstraintExpression? DateColumn(IOperation operation,NativeTable table)=>
        RowColumn(operation,table) is{} column?new(SqlConstraintOperation.Column,Column:column.Name):null;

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

    private static SqlServerConstraintExpression? NumericOperand(IOperation operation,NativeTable table,bool allowNull){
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

    private static SqlServerConstraintExpression? Default(IOperation operation,NativeColumn column)=>operation switch{
        _ when StatementClock(operation) is{} clock=>new(clock),
        IConversionOperation{OperatorMethod:null,Operand:var operand}
            when IsWrappedDecimal(operand.Type)=>Default(operand,column),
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
        // 列の型の細かさに合う関数にする。datetime は GETDATE()、datetime2 は SYSDATETIME()。
        _ when IsClock(operation,"UtcNow")=>new(column.SourceSqlTypeName is "datetime" or "smalldatetime"?SqlConstraintOperation.GetUtcDate:SqlConstraintOperation.SysUtcDateTime),
        _ when IsClock(operation,"Now")=>new(column.SourceSqlTypeName is "datetime" or "smalldatetime"?SqlConstraintOperation.GetDate:SqlConstraintOperation.SysDateTime),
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
            "GetUtcDate"=>SqlConstraintOperation.GetUtcDate,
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
