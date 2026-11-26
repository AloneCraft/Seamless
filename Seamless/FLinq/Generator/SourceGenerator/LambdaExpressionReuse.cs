using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace Seamless.FLinq.Generator;

internal sealed class LambdaExpressionReuse{
    private readonly Dictionary<TextSpan,(string Name,bool First)> occurrences=new();
    private readonly HashSet<TextSpan> containers=new();

    internal static LambdaExpressionReuse? Analyze(ExpressionSyntax body,SemanticModel model,
        IReadOnlyCollection<ExpressionSyntax> hoisted,ref int number){
        var segments=new List<List<(ExpressionSyntax Expression,ValueKey Key)>>{new()};
        void EndSegment(){
            if(segments[segments.Count-1].Count!=0){segments.Add(new());}
        }
        void Walk(ExpressionSyntax expression){
            if(hoisted.Any(node=>node.Span==expression.Span)){return;}
            switch(expression){
                case ParenthesizedExpressionSyntax parentheses:
                    Walk(parentheses.Expression);
                    return;
                case MemberAccessExpressionSyntax access when EvaluationMarkAnalysis.IsNoHoistAccess(access,model):
                    if(EvaluationMarkAnalysis.IsNoReuseAccess(access,model)){EndSegment();}
                    else{Walk(access.Expression);}
                    return;
                case BinaryExpressionSyntax binary when model.GetOperation(binary) is IBinaryOperation operation
                    &&operation.OperatorMethod is null&&!operation.IsLifted
                    &&operation.OperatorKind is not (BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr):
                    Walk(binary.Left);
                    Walk(binary.Right);
                    break;
                case PrefixUnaryExpressionSyntax unary when model.GetOperation(unary) is IUnaryOperation operation
                    &&operation.OperatorMethod is null&&!operation.IsLifted:
                    Walk(unary.Operand);
                    break;
                case CastExpressionSyntax cast when model.GetOperation(cast) is IConversionOperation operation
                    &&!operation.Conversion.IsUserDefined:
                    Walk(cast.Expression);
                    break;
                case LiteralExpressionSyntax:
                case IdentifierNameSyntax when model.GetOperation(expression) is IParameterReferenceOperation or ILocalReferenceOperation:
                    return;
                case InvocationExpressionSyntax or MemberAccessExpressionSyntax or IdentifierNameSyntax
                    when IsReusableMember(model.GetOperation(expression))&&!EvaluationMarkAnalysis.ContainsNoHoist(expression,model):
                    break;
                default:
                    EndSegment();
                    return;
            }
            var bound=model.GetOperation(expression);
            if(bound?.ConstantValue.HasValue==false&&TryKey(bound) is{} key){
                segments[segments.Count-1].Add((expression,key));
            }
        }
        Walk(body);
        var result=new LambdaExpressionReuse();
        foreach(var segment in segments){
            foreach(var group in segment.GroupBy(item=>item.Key).Where(group=>group.Count()>1)
                .OrderByDescending(group=>group.Max(item=>item.Expression.Span.Length))){
                var usable=group.Select(item=>item.Expression).Where(expression=>!result.occurrences.Keys.Any(
                    existing=>existing.OverlapsWith(expression.Span))).ToArray();
                if(usable.Length<2){continue;}
                var name=GeneratedNames.Current?.AllocateLocal("reused")??$"__reused{number++}";
                for(var index=0;index<usable.Length;index++){
                    var expression=usable[index];
                    result.occurrences.Add(expression.Span,(name,index==0));
                    foreach(var ancestor in expression.Ancestors()){
                        if(ancestor is not ExpressionSyntax){break;}
                        result.containers.Add(ancestor.Span);
                    }
                }
            }
        }
        return result.occurrences.Count==0?null:result;
    }

    internal string Render(ExpressionSyntax body,Func<ExpressionSyntax,string> render)=>
        this.RenderNode(body,render).ToString();

    private ExpressionSyntax RenderNode(ExpressionSyntax expression,Func<ExpressionSyntax,string> render){
        if(this.occurrences.TryGetValue(expression.Span,out var occurrence)){
            var name=SyntaxFactory.IdentifierName(occurrence.Name);
            if(!occurrence.First){return name;}
            var value=SyntaxFactory.ParenthesizedExpression(SyntaxFactory.ParseExpression(render(expression)));
            var binding=SyntaxFactory.IsPatternExpression(value,SyntaxFactory.VarPattern(SyntaxFactory.SingleVariableDesignation(name.Identifier)));
            return SyntaxFactory.ParenthesizedExpression(SyntaxFactory.ConditionalExpression(binding,name,
                SyntaxFactory.PostfixUnaryExpression(SyntaxKind.SuppressNullableWarningExpression,
                    SyntaxFactory.LiteralExpression(SyntaxKind.DefaultLiteralExpression)))).NormalizeWhitespace();
        }
        if(!this.containers.Contains(expression.Span)){return SyntaxFactory.ParseExpression(render(expression));}
        switch(expression){
            case BinaryExpressionSyntax binary:
                return binary.WithLeft(this.RenderNode(binary.Left,render)).WithRight(this.RenderNode(binary.Right,render));
            case ParenthesizedExpressionSyntax parentheses:
                return parentheses.WithExpression(this.RenderNode(parentheses.Expression,render));
            case PrefixUnaryExpressionSyntax unary:
                return unary.WithOperand(this.RenderNode(unary.Operand,render));
            case CastExpressionSyntax cast:
                return ((CastExpressionSyntax)SyntaxFactory.ParseExpression(render(cast))).WithExpression(this.RenderNode(cast.Expression,render));
            case MemberAccessExpressionSyntax mark:
                return this.RenderNode(mark.Expression,render);
            default:
                throw new InvalidOperationException("Unsupported expression around a reusable value.");
        }
    }

    internal static bool IsReusableMember(IOperation? operation)=>
        operation is IInvocationOperation or IPropertyReferenceOperation&&TryKey(operation) is not null;

    private static ValueKey? TryKey(IOperation? operation){
        if(operation is IParenthesizedOperation parentheses){return TryKey(parentheses.Operand);}
        if(operation?.Type is not{} type||type.IsRefLikeType||type.TypeKind is
            TypeKind.Error or TypeKind.Pointer or TypeKind.FunctionPointer or TypeKind.Dynamic||
            type.SpecialType==SpecialType.System_Void){return null;}
        var integer=type.SpecialType is SpecialType.System_SByte or SpecialType.System_Byte
            or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32
            or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Char;
        return operation switch{
            IParameterReferenceOperation {Parameter.RefKind:RefKind.None} reference=>
                new(type.SpecialType,OperationKind.ParameterReference,0,new SymbolIdentity(reference.Parameter),null,null,null),
            ILocalReferenceOperation {Local.RefKind:RefKind.None} reference=>
                new(type.SpecialType,OperationKind.LocalReference,0,new SymbolIdentity(reference.Local),null,null,null),
            ILiteralOperation literal when literal.ConstantValue.HasValue=>
                new(type.SpecialType,OperationKind.Literal,0,default,literal.ConstantValue.Value,null,null),
            IInstanceReferenceOperation {ReferenceKind:InstanceReferenceKind.ContainingTypeInstance} instance when instance.Syntax is not BaseExpressionSyntax=>
                new(type.SpecialType,OperationKind.InstanceReference,0,new SymbolIdentity(type),null,null,null),
            IFieldReferenceOperation {Field:{IsReadOnly:true,IsVolatile:false}} field=>
                MemberKey(field,field.Field,field.Instance,[]),
            IInvocationOperation {TargetMethod:{ReturnsByRef:false,ReturnsByRefReadonly:false} method} call
                when method.MethodKind is MethodKind.Ordinary or MethodKind.ReducedExtension
                &&(method.ReducedFrom is not{} extension||extension.Parameters[0].RefKind==RefKind.None)=>
                MemberKey(call,method,call.Instance,call.Arguments),
            IPropertyReferenceOperation {Property:{ReturnsByRef:false,ReturnsByRefReadonly:false,GetMethod:not null} property} access=>
                MemberKey(access,property,access.Instance,access.Arguments),
            IConversionOperation {IsChecked:false,Conversion:{IsUserDefined:false} conversionKind} conversion
                when (conversionKind.IsIdentity||conversionKind.IsReference||integer&&conversionKind.IsNumeric)
                &&TryKey(conversion.Operand) is{} operand=>
                new(type.SpecialType,OperationKind.Conversion,0,new SymbolIdentity(type),null,operand,null),
            IUnaryOperation {IsChecked:false,IsLifted:false,OperatorMethod:null} unary
                when integer&&unary.OperatorKind is UnaryOperatorKind.Plus or UnaryOperatorKind.Minus or UnaryOperatorKind.BitwiseNegation
                &&TryKey(unary.Operand) is{} operand=>
                new(type.SpecialType,OperationKind.Unary,(int)unary.OperatorKind,default,null,operand,null),
            IBinaryOperation {IsChecked:false,IsLifted:false,OperatorMethod:null} binary
                when integer&&binary.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.Multiply
                    or BinaryOperatorKind.And or BinaryOperatorKind.Or or BinaryOperatorKind.ExclusiveOr or BinaryOperatorKind.LeftShift
                    or BinaryOperatorKind.RightShift or BinaryOperatorKind.UnsignedRightShift
                &&TryKey(binary.LeftOperand) is{} left&&TryKey(binary.RightOperand) is{} right=>
                new(type.SpecialType,OperationKind.Binary,(int)binary.OperatorKind,default,null,left,right),
            _=>null,
        };
    }

    private static ValueKey? MemberKey(IOperation member,ISymbol symbol,IOperation? instance,IReadOnlyList<IArgumentOperation> arguments){
        var receiver=TryKey(instance);
        if(instance is not null&&receiver is null){return null;}
        ArgumentKey? inputs=null;
        for(var index=arguments.Count-1;index>=0;index--){
            var argument=arguments[index];
            if(argument.Parameter is not{RefKind:RefKind.None} parameter||TryKey(argument.Value) is not{} value){return null;}
            inputs=new(parameter.Ordinal,value,inputs);
        }
        return new(member.Type!.SpecialType,member.Kind,0,new SymbolIdentity(symbol),null,receiver,null,inputs);
    }

    private sealed record ValueKey(SpecialType Type,OperationKind Kind,int Operator,SymbolIdentity Symbol,object? Literal,ValueKey? Left,ValueKey? Right,ArgumentKey? Arguments=null);
    private sealed record ArgumentKey(int Parameter,ValueKey Value,ArgumentKey? Next);

    private readonly struct SymbolIdentity(ISymbol symbol):IEquatable<SymbolIdentity>{
        private readonly ISymbol? value=symbol;
        public bool Equals(SymbolIdentity other)=>SymbolEqualityComparer.Default.Equals(this.value,other.value);
        public override bool Equals(object? obj)=>obj is SymbolIdentity other&&this.Equals(other);
        public override int GetHashCode()=>this.value is null?0:SymbolEqualityComparer.Default.GetHashCode(this.value);
    }
}
