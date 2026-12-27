using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
namespace Seamless.FLinq.Generator;
/// <summary>
/// そろえるかどうかの判断を済ませた、結果に出ないキーを求める関数。
/// 結合と <c>DistinctBy</c> などのコードを出す型は、<see cref="FuncFragment"/> ではなくこの型だけを受け取るので、判断を通していないキーを渡せない。
/// </summary>
internal sealed class KeySelector{
    private KeySelector(FuncFragment function)=>this.Function=function;
    internal FuncFragment Function{get;}
    internal static KeySelector Of(FuncFragment function){
        if(!function.IsNormalizedKey){
            throw new InvalidOperationException("キーを求める関数が、そろえる判断を通っていません。");
        }else{
            return new(function);
        }
    }
}
/// <summary>キーの式1つに、何を付けるか。</summary>
internal abstract class KeyStep{
    /// <summary>何も付けない。描画した文字列は変わらない。</summary>
    internal static readonly KeyStep None=new NoStep();
    internal bool IsNone=>this is NoStep;
    internal string Apply(string rendered)=>this.IsNone?rendered:this.Apply(Parse(rendered)).ToFullString();
    protected abstract ExpressionSyntax Apply(ExpressionSyntax rendered);
    internal static ExpressionSyntax Parse(string text)=>SyntaxFactory.ParseExpression(text,options:new CSharpParseOptions(LanguageVersion.Preview));
    private static ExpressionSyntax Unwrap(ExpressionSyntax expression){
        while(expression is ParenthesizedExpressionSyntax parenthesized){
            expression=parenthesized.Expression;
        }
        return expression;
    }
    private sealed class NoStep:KeyStep{
        protected override ExpressionSyntax Apply(ExpressionSyntax rendered)=>rendered;
    }
    /// <summary>値の全体を、そろえる呼び出しで包む。</summary>
    internal sealed class Whole(string open,string close):KeyStep{
        internal string Wrap(string value)=>open+value+close;
        protected override ExpressionSyntax Apply(ExpressionSyntax rendered)=>Parse(this.Wrap(Unwrap(rendered).ToFullString().Trim()));
    }
    /// <summary>そろえた形の定数に置き換える。</summary>
    internal sealed class Constant(string text):KeyStep{
        protected override ExpressionSyntax Apply(ExpressionSyntax rendered)=>Parse(text);
    }
    /// <summary>組と匿名型の作成。中の値ごとに付ける。</summary>
    internal sealed class Members((string Name,KeyStep Step)[] members):KeyStep{
        protected override ExpressionSyntax Apply(ExpressionSyntax rendered){
            var creation=Unwrap(rendered);
            // 匿名型は、内部では組か ValueTuple.Create の呼び出しとして描画されることがある。
            ExpressionSyntax[] values=creation switch{
                TupleExpressionSyntax tuple=>tuple.Arguments.Select(static argument=>argument.Expression).ToArray(),
                InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Create"}} create=>create.ArgumentList.Arguments.Select(static argument=>argument.Expression).ToArray(),
                AnonymousObjectCreationExpressionSyntax anonymous=>anonymous.Initializers.Select(static initializer=>initializer.Expression).ToArray(),
                _=>[],
            };
            if(values.Length!=members.Length){
                throw new InvalidOperationException("組か匿名型のキーを、中の値ごとにそろえられません: "+rendered);
            }else{
            }
            var replacements=new Dictionary<SyntaxNode,SyntaxNode>();
            for(var index=0;index<values.Length;index++){
                var (name,step)=members[index];
                if(step.IsNone){
                    continue;
                }else{
                }
                var value=values[index];
                var replaced=step.Apply(value).WithTriviaFrom(value);
                if(value.Parent is AnonymousObjectMemberDeclaratorSyntax{NameEquals:null} declarator){
                    // new{o.Total} の名前は式から決まるので、包むときに名前を書く。
                    replacements.Add(declarator,Parse("new{@"+name+"="+replaced.ToFullString()+"}") is AnonymousObjectCreationExpressionSyntax named
                        ?named.Initializers[0]
                        :declarator);
                }else{
                    replacements.Add(value,replaced);
                }
            }
            return rendered.ReplaceNodes(replacements.Keys,(original,_)=>replacements[original]);
        }
    }
    /// <summary>条件式。枝ごとに付ける。</summary>
    internal sealed class Branches(KeyStep whenTrue,KeyStep whenFalse):KeyStep{
        protected override ExpressionSyntax Apply(ExpressionSyntax rendered){
            if(Unwrap(rendered) is not ConditionalExpressionSyntax conditional){
                throw new InvalidOperationException("条件式のキーを、枝ごとにそろえられません: "+rendered);
            }else{
                return conditional.WithWhenTrue(whenTrue.Apply(conditional.WhenTrue)).WithWhenFalse(whenFalse.Apply(conditional.WhenFalse));
            }
        }
    }
}
/// <summary>
/// 結果に出ないキー(結合の相手を探すキーと、<c>DistinctBy</c> などのキー)を、比べる前にそろえるかどうかを、型と式から決める。
/// 判断はコードを作るときに済ませる。行のループの中では分岐しない。分からない式は、そろえる側に倒す。
/// 決まりは Document/refactoring-designs/20261226-値をそろえる設計.md の4章と5章。
/// </summary>
internal sealed class KeyNormalization{
    /// <summary>クエリ構文の範囲変数を運ぶ組に付ける印。利用者が書いた Select と見分ける。</summary>
    internal const string RangeVariablesAnnotation="SeamlessRangeVariables";
    private const string Helper="global::Seamless.Collections.ScalarNormalization.";
    private const string Scalar=Helper+"Normalize(";
    private const string Value=Helper+"NormalizeValue(";
    private static readonly SymbolDisplayFormat TypeFormat=SymbolDisplayFormat.FullyQualifiedFormat;
    private readonly SemanticModel model;
    /// <summary>取り込んだメソッドの引数など、ラムダの引数ではないが出どころの分かるもの。</summary>
    private readonly IParameterSymbol? row;
    private readonly KeySource rowSource;
    private readonly Dictionary<SyntaxNode,KeySource> elements=new();
    private KeyNormalization(SemanticModel model,IParameterSymbol? row,KeySource rowSource){
        this.model=model;
        this.row=row;
        this.rowSource=rowSource;
    }
    /// <summary>キーを求める関数の、戻り値1つごとの手順。</summary>
    internal sealed class Plan(KeyStep[]? returns,KeyStep whole){
        /// <summary>関数の中が見えているときの、戻り値ごとの手順。見えないときは null。</summary>
        internal KeyStep[]? Returns{get;}=returns;
        /// <summary>関数の中へ手を入れられないときに、戻り値に付ける手順。</summary>
        internal KeyStep Whole{get;}=whole;
        internal bool IsNone=>this.Returns is null?this.Whole.IsNone:this.Returns.All(static step=>step.IsNone);
    }
    /// <summary>
    /// <paramref name="expression"/> が、結果に出ないキーを求める関数の引数なら true。
    /// 利用者が比較器を渡した演算では、比較器に元の値を見せるので、手順は空になる。
    /// </summary>
    /// <param name="body">関数の中身の式。中が見えない(デリゲートの変数など)なら null。</param>
    internal static bool TryPlanSelector(ExpressionSyntax expression,SemanticModel model,(SyntaxNode Function,SemanticModel Model,IParameterSymbol? Parameter)? body,out Plan plan){
        plan=null!;
        if(!TryGetArgument(expression,model,out var argument,out var call,out var method)||argument.Parameter is not{Name:"outerKeySelector" or "innerKeySelector" or "keySelector"} parameter
            ||method.Name is not ("Join" or "GroupJoin" or "LeftJoin" or "RightJoin" or "DistinctBy" or "UnionBy" or "ExceptBy" or "IntersectBy")
            ||parameter.Type is not INamedTypeSymbol{TypeArguments.Length:2} function){
            return false;
        }else{
        }
        plan=new([KeyStep.None],KeyStep.None);
        var type=function.TypeArguments[1];
        if(HasComparer(call,model)||Need(type)==KeyNeed.None&&!ContainsMembers(type)){
            return true;
        }else{
        }
        var owner=new KeyNormalization(model,null,KeySource.Unknown);
        var source=owner.SelectorSource(call,method,parameter.Name);
        if(source.IsPlain){
            return true;
        }else{
        }
        var whole=WholeStep(type,null);
        if(body is not{} found){
            plan=new(null,whole);
            return true;
        }else{
        }
        // メソッドの引数とデリゲートの変数の引数は、呼び出し側の行を受け取る。
        var planner=new KeyNormalization(found.Model,found.Parameter,source);
        plan=new(Returned(found.Function).Select(value=>planner.Step(value,type)).ToArray(),whole);
        return true;
    }
    /// <summary><c>ExceptBy</c>・<c>IntersectBy</c> の第2引数(キーの列)に付ける手順。キーの列でなければ、空の手順。</summary>
    internal static KeyStep PlanSequence(ExpressionSyntax expression,SemanticModel model){
        if(!TryGetArgument(expression,model,out var argument,out var call,out var method)||argument.Parameter is not{Name:"second"} parameter
            ||method.Name is not ("ExceptBy" or "IntersectBy")||parameter.Type is not INamedTypeSymbol{TypeArguments.Length:1} sequence
            ||HasComparer(call,model)||Need(sequence.TypeArguments[0])==KeyNeed.None){
            return KeyStep.None;
        }else{
        }
        var source=new KeyNormalization(model,null,KeySource.Unknown).Element(expression);
        if(source.IsPlain||source.IsNormalized){
            return KeyStep.None;
        }else{
            return WholeStep(sequence.TypeArguments[0],null);
        }
    }
    /// <summary>関数の構文から、戻り値の式を書いた順に取り出す。中の関数へは降りない。</summary>
    private static IEnumerable<ExpressionSyntax> Returned(SyntaxNode function)=>function switch{
        LambdaExpressionSyntax{ExpressionBody:{} body}=>[body],
        ExpressionSyntax body and not AnonymousFunctionExpressionSyntax=>[body],
        AnonymousFunctionExpressionSyntax{Block:{} block}=>ReturnedByBlock(block),
        _=>[],
    };
    internal static IEnumerable<ExpressionSyntax> ReturnedByBlock(BlockSyntax block)=>block
        .DescendantNodes(static node=>node is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
        .OfType<ReturnStatementSyntax>().Where(static statement=>statement.Expression is not null).Select(static statement=>statement.Expression!);
    private static bool TryGetArgument(ExpressionSyntax expression,SemanticModel model,out IArgumentOperation argument,out InvocationExpressionSyntax call,out IMethodSymbol method){
        argument=null!;
        call=null!;
        method=null!;
        SyntaxNode current=expression;
        while(current.Parent is ParenthesizedExpressionSyntax or CastExpressionSyntax){
            current=current.Parent;
        }
        if(current.SyntaxTree!=model.SyntaxTree||current.Parent is not ArgumentSyntax{Parent:ArgumentListSyntax{Parent:InvocationExpressionSyntax invocation}} syntax
            ||!TryGetOperator(invocation,model,out method)||model.GetOperation(syntax) is not IArgumentOperation found){
            return false;
        }else{
        }
        argument=found;
        call=invocation;
        return true;
    }
    private static bool TryGetOperator(InvocationExpressionSyntax call,SemanticModel model,out IMethodSymbol method){
        method=null!;
        if(model.GetSymbolInfo(call).Symbol is not IMethodSymbol symbol){
            return false;
        }else{
        }
        method=symbol.ReducedFrom??symbol;
        return method.ContainingType?.ToDisplayString() is "System.Linq.Enumerable" or "Seamless.Linq.Enumerable";
    }
    /// <summary>null と書いた比較器は、省いたのと同じ。</summary>
    private static bool HasComparer(InvocationExpressionSyntax call,SemanticModel model)=>call.ArgumentList.Arguments.Any(argument=>
        model.GetOperation(argument) is IArgumentOperation{Parameter.Name:"comparer"}&&model.GetConstantValue(argument.Expression) is not{HasValue:true,Value:null});
    // ---- 型 ----
    private enum KeyNeed{None,Scalar,Value}
    /// <summary>
    /// 等しいのにバイトの違う値を持つ型か。実行時の <c>StoredValue</c> と同じ線引きにする。
    /// 実体の分からない型は、そろえる側に倒す(そろえる物が無ければ、呼び出しは実行時に消える)。
    /// </summary>
    private static KeyNeed Need(ITypeSymbol type){
        if(IsNullable(type,out var underlying)){
            type=underlying;
        }else{
        }
        if(IsScalar(type)){
            return KeyNeed.Scalar;
        }else if(type is ITypeParameterSymbol parameter){
            return parameter.IsReferenceType||parameter.ConstraintTypes.Any(static constraint=>constraint.SpecialType==SpecialType.System_Enum)?KeyNeed.None:KeyNeed.Value;
        }else if(!type.IsValueType||type.TypeKind is TypeKind.Enum or TypeKind.Pointer or TypeKind.FunctionPointer||type is not INamedTypeSymbol named||type.SpecialType!=SpecialType.None){
            return KeyNeed.None;
        }else if(type.IsTupleType||named.OriginalDefinition.ToDisplayString()=="System.Collections.Generic.KeyValuePair<TKey, TValue>"){
            return named.TypeArguments.Any(static member=>Need(member)!=KeyNeed.None)?KeyNeed.Value:KeyNeed.None;
        }else if(IsNumericGroup(type)){
            return KeyNeed.Value;
        }else if(type.ContainingNamespace?.ToDisplayString() is "System.Runtime.Intrinsics" or "System.Numerics"&&named.TypeArguments.Length==1){
            return Need(named.TypeArguments[0])==KeyNeed.None?KeyNeed.None:KeyNeed.Value;
        }else if(HasOwnEquality(named)){
            return KeyNeed.None;
        }else if(named.DeclaringSyntaxReferences.Length==0){
            // 参照したアセンブリの構造体は、非公開のフィールドが見えない。
            return KeyNeed.Value;
        }else{
            return named.GetMembers().OfType<IFieldSymbol>().Any(static field=>!field.IsStatic&&!field.IsConst&&Need(field.Type)!=KeyNeed.None)?KeyNeed.Value:KeyNeed.None;
        }
    }
    /// <summary>組と匿名型は、中の値ごとに判断する。匿名型はクラスだが、その場で作った値だけは中を見る。</summary>
    private static bool ContainsMembers(ITypeSymbol type)=>type.IsAnonymousType||type is INamedTypeSymbol{IsTupleType:true} tuple&&tuple.TypeArguments.Any(ContainsMembers);
    private static bool IsNullable(ITypeSymbol type,out ITypeSymbol underlying){
        if(type is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T} nullable){
            underlying=nullable.TypeArguments[0];
            return true;
        }else{
            underlying=type;
            return false;
        }
    }
    private static ITypeSymbol Underlying(ITypeSymbol type)=>IsNullable(type,out var underlying)?underlying:type;
    private static bool IsScalar(ITypeSymbol type)=>type.SpecialType is SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal or SpecialType.System_DateTime
        ||type.ToDisplayString() is "System.Half" or "System.DateTimeOffset";
    private static bool IsInteger(ITypeSymbol type)=>type.TypeKind==TypeKind.Enum||type.SpecialType is SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Char
        or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
        or SpecialType.System_IntPtr or SpecialType.System_UIntPtr||type.ToDisplayString() is "System.Int128" or "System.UInt128";
    private static bool IsNumericGroup(ITypeSymbol type)=>type.ToDisplayString() is "System.Numerics.Vector2" or "System.Numerics.Vector3" or "System.Numerics.Vector4" or "System.Numerics.Quaternion"
        or "System.Numerics.Plane" or "System.Numerics.Matrix3x2" or "System.Numerics.Matrix4x4" or "System.Numerics.Complex";
    /// <summary><c>Equals</c> を自分で書いた型か。コンパイラーが作った物(record)と、生成した行型は除く。</summary>
    private static bool HasOwnEquality(INamedTypeSymbol type){
        if(type.IsTupleType||type.IsAnonymousType||IsNumericGroup(type)||type.GetTypeMembers("Strategy").Any(static strategy=>strategy.AllInterfaces.Any(static contract=>contract.Name=="IRecordStrategy"))){
            return false;
        }else{
        }
        return type.GetMembers().OfType<IMethodSymbol>().Any(method=>!method.IsStatic&&!IsCompilerGenerated(method)&&method.Parameters.Length==1&&(method.Name=="Equals"
            ?method.IsOverride&&method.Parameters[0].Type.SpecialType==SpecialType.System_Object||SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type,type)&&IsEquatable(type)
            :method.ExplicitInterfaceImplementations.Any(contract=>contract.Name=="Equals"&&contract.ContainingType.Name=="IEquatable"&&SymbolEqualityComparer.Default.Equals(contract.ContainingType.TypeArguments[0],type))));
    }
    private static bool IsEquatable(INamedTypeSymbol type)=>type.AllInterfaces.Any(contract=>contract is{Name:"IEquatable",TypeArguments.Length:1}&&SymbolEqualityComparer.Default.Equals(contract.TypeArguments[0],type));
    private static bool IsCompilerGenerated(ISymbol symbol)=>symbol.IsImplicitlyDeclared||symbol.GetAttributes().Any(static attribute=>attribute.AttributeClass?.Name=="CompilerGeneratedAttribute");
    /// <summary>値の全体を包む手順。式の型がキーの型と違うときは、先にキーの型へ変換する。</summary>
    private static KeyStep WholeStep(ITypeSymbol type,ITypeSymbol? expressionType){
        var need=Need(type);
        if(need==KeyNeed.None){
            return KeyStep.None;
        }else{
        }
        var convert=string.Empty;
        var close=")";
        if(expressionType is null||!SymbolEqualityComparer.Default.Equals(expressionType,type)){
            convert="("+type.ToDisplayString(TypeFormat)+")(";
            close="))";
        }else{
        }
        if(need==KeyNeed.Scalar){
            return new KeyStep.Whole(Scalar+convert,close);
        }else if(IsNullable(type,out _)||type is ITypeParameterSymbol){
            // NormalizeValue は構造体だけを受け取る。Nullable と型引数は、1個の組に入れて渡す(生成した型は、元の型引数の制約を持たない)。
            return new KeyStep.Whole(Value+"global::System.ValueTuple.Create("+convert,close+").Item1");
        }else{
            return new KeyStep.Whole(Value+convert,close);
        }
    }
    // ---- キーの式 ----
    private KeyStep Step(ExpressionSyntax expression,ITypeSymbol type){
        expression=this.Peel(expression);
        if(expression is ThrowExpressionSyntax||Need(type)==KeyNeed.None&&!ContainsMembers(type)||this.ReadsOnlyPlain(expression)){
            return KeyStep.None;
        }else if(expression is TupleExpressionSyntax tuple&&type is INamedTypeSymbol{IsTupleType:true} tupleType&&tupleType.TupleElements.Length==tuple.Arguments.Count){
            return Combine(tuple.Arguments.Select((argument,index)=>(tupleType.TupleElements[index].Name,this.Step(argument.Expression,tupleType.TupleElements[index].Type))));
        }else if(type.IsAnonymousType){
            if(expression is AnonymousObjectCreationExpressionSyntax anonymous){
                var properties=type.GetMembers().OfType<IPropertySymbol>().ToArray();
                return Combine(anonymous.Initializers.Select((initializer,index)=>(properties[index].Name,this.Step(initializer.Expression,properties[index].Type))));
            }else if(expression is ConditionalExpressionSyntax branches){
                var whenTrue=this.Step(branches.WhenTrue,type);
                var whenFalse=this.Step(branches.WhenFalse,type);
                return whenTrue.IsNone&&whenFalse.IsNone?KeyStep.None:new KeyStep.Branches(whenTrue,whenFalse);
            }else{
                // もうある匿名型の値は、クラス型のキー。中はそろえない。
                return KeyStep.None;
            }
        }else if(this.CanOmit(expression,type)){
            return KeyStep.None;
        }else if(this.model.GetConstantValue(expression) is{HasValue:true,Value:{} constant}&&FLinqIncrementalGenerator.NormalizedConstant(constant) is{} text
            &&SymbolEqualityComparer.Default.Equals(this.model.GetTypeInfo(expression).Type,Underlying(type))){
            return new KeyStep.Constant(SymbolEqualityComparer.Default.Equals(Underlying(type),type)?text:"("+type.ToDisplayString(TypeFormat)+")("+text+")");
        }else{
            return WholeStep(type,this.model.GetTypeInfo(expression).Type);
        }
    }
    private static KeyStep Combine(IEnumerable<(string Name,KeyStep Step)> members){
        var steps=members.ToArray();
        return steps.All(static member=>member.Step.IsNone)?KeyStep.None:new KeyStep.Members(steps);
    }
    /// <summary>5章の表の「省く」。入力の値をそのまま返すものと、型だけで決まるものだけ。</summary>
    private bool CanOmit(ExpressionSyntax expression,ITypeSymbol type){
        expression=this.Peel(expression);
        if(Need(type)==KeyNeed.None||expression is ThrowExpressionSyntax){
            return true;
        }else{
        }
        var own=this.model.GetTypeInfo(expression).Type;
        if(own is not null&&IsInteger(Underlying(own))&&IsScalar(Underlying(type))){
            return this.IsStandardConversion(expression);
        }else{
        }
        if(this.model.GetConstantValue(expression) is{HasValue:true} constant){
            // null は、値が無いことだけを表す。型の違う定数は、変換した後の形が分からない。
            return constant.Value is null||own is not null&&SymbolEqualityComparer.Default.Equals(Underlying(own),Underlying(type))&&FLinqIncrementalGenerator.NormalizedConstant(constant.Value) is null;
        }else{
        }
        if(own is null||!SymbolEqualityComparer.Default.Equals(Underlying(own),Underlying(type))){
            return expression is ConditionalExpressionSyntax typeless&&own is null&&this.CanOmit(typeless.WhenTrue,type)&&this.CanOmit(typeless.WhenFalse,type);
        }else{
        }
        switch(expression){
            case ConditionalExpressionSyntax conditional:
                return this.CanOmit(conditional.WhenTrue,type)&&this.CanOmit(conditional.WhenFalse,type);
            case BinaryExpressionSyntax{RawKind:(int)SyntaxKind.CoalesceExpression} coalesce:
                return this.CanOmit(coalesce.Left,type)&&this.CanOmit(coalesce.Right,type);
            case CastExpressionSyntax cast:
                var operand=this.model.GetTypeInfo(cast.Expression).Type;
                if(operand is null||!this.IsStandardConversion(cast)){
                    return false;
                }else if(IsInteger(Underlying(operand))){
                    return IsScalar(Underlying(type));
                }else{
                    return SymbolEqualityComparer.Default.Equals(Underlying(operand),Underlying(type))&&this.CanOmit(cast.Expression,type);
                }
            case InvocationExpressionSyntax call when this.model.GetSymbolInfo(call).Symbol is IMethodSymbol method:
                if(method is{Name:"Min" or "Max",Parameters.Length:2}&&method.ContainingType.ToDisplayString()=="System.Math"){
                    return call.ArgumentList.Arguments.All(argument=>this.CanOmit(argument.Expression,type));
                }else{
                    // default(DateTime) は種類が「指定なし」なので、そろっていない。
                    return method is{Name:"GetValueOrDefault",Parameters.Length:0,ContainingType.OriginalDefinition.SpecialType:SpecialType.System_Nullable_T}
                        &&type.SpecialType!=SpecialType.System_DateTime&&IsScalar(type)&&call.Expression is MemberAccessExpressionSyntax receiver&&this.CanOmit(receiver.Expression,type);
                }
            default:
                return this.Origin(expression).IsNormalized;
        }
    }
    /// <summary>利用者が書いた変換ではないか。</summary>
    private bool IsStandardConversion(ExpressionSyntax expression)=>!this.model.GetConversion(expression).IsUserDefined
        &&(expression is not CastExpressionSyntax cast||!this.model.ClassifyConversion(cast.Expression,this.model.GetTypeInfo(cast).Type!).IsUserDefined);
    private ExpressionSyntax Peel(ExpressionSyntax expression){
        while(true){
            var next=expression switch{
                ParenthesizedExpressionSyntax parenthesized=>parenthesized.Expression,
                CheckedExpressionSyntax context=>context.Expression,
                PostfixUnaryExpressionSyntax{RawKind:(int)SyntaxKind.SuppressNullableWarningExpression} suppressed=>suppressed.Operand,
                _=>TransparentCalls.Peel(expression,this.model),
            };
            if(ReferenceEquals(next,expression)){
                return expression;
            }else{
                expression=next;
            }
        }
    }
    /// <summary>行から読む値がすべて、配列か List の要素から来ているか。行を読まない式は false。</summary>
    private bool ReadsOnlyPlain(ExpressionSyntax expression){
        var found=false;
        foreach(var name in expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()){
            if(this.model.GetSymbolInfo(name).Symbol is not IParameterSymbol parameter||!this.IsRow(parameter)
                ||parameter.DeclaringSyntaxReferences.Any(reference=>reference.SyntaxTree==expression.SyntaxTree&&expression.Span.Contains(reference.Span))){
                // 外の変数と、式の中のラムダの引数は、行ではない。
                continue;
            }else{
            }
            ExpressionSyntax read=name;
            var origin=this.Origin(read);
            while(origin.Members is not null&&read.Parent is MemberAccessExpressionSyntax access&&access.Expression==read&&access!=expression.Parent){
                read=access;
                origin=this.Origin(read);
            }
            if(!origin.IsPlain){
                return false;
            }else{
                found=true;
            }
        }
        return found;
    }
    private bool IsRow(IParameterSymbol parameter)=>SymbolEqualityComparer.Default.Equals(parameter,this.row)||parameter.ContainingSymbol is IMethodSymbol{MethodKind:MethodKind.AnonymousFunction};
    // ---- 値の出どころ ----
    /// <summary>キーを求める関数が受け取る行の出どころ。</summary>
    private KeySource SelectorSource(InvocationExpressionSyntax call,IMethodSymbol method,string parameterName){
        if(parameterName=="innerKeySelector"){
            return this.ArgumentElement(call,"inner");
        }else if(method.Name=="UnionBy"){
            return KeySource.Merge(this.ArgumentElement(call,"first"),this.ArgumentElement(call,"second"));
        }else{
            return this.FirstElement(call,method);
        }
    }
    private KeySource FirstElement(InvocationExpressionSyntax call,IMethodSymbol method)=>this.ArgumentElement(call,method.Parameters[0].Name);
    private ExpressionSyntax? Argument(InvocationExpressionSyntax call,string parameterName){
        if(this.model.GetSymbolInfo(call).Symbol is IMethodSymbol{ReducedFrom:{} definition}&&definition.Parameters[0].Name==parameterName){
            return (call.Expression as MemberAccessExpressionSyntax)?.Expression;
        }else{
            return call.ArgumentList.Arguments.FirstOrDefault(argument=>this.model.GetOperation(argument) is IArgumentOperation{Parameter:{} parameter}&&parameter.Name==parameterName)?.Expression;
        }
    }
    private KeySource ArgumentElement(InvocationExpressionSyntax call,string parameterName)=>this.Argument(call,parameterName) is{} argument?this.Element(argument):KeySource.Unknown;
    /// <summary>並びの要素の出どころ。</summary>
    private KeySource Element(ExpressionSyntax sequence){
        if(!this.elements.TryGetValue(sequence,out var found)){
            found=this.FindElement(sequence);
            this.elements[sequence]=found;
        }else{
        }
        return found;
    }
    private KeySource FindElement(ExpressionSyntax sequence){
        while(true){
            sequence=this.Peel(sequence);
            if(sequence is CastExpressionSyntax cast){
                sequence=cast.Expression;
            }else{
                break;
            }
        }
        if(IsPlainType(this.model.GetTypeInfo(sequence).Type)){
            // 行の中の配列は、保存先が中をそろえない。
            return this.IsRootedInRow(sequence)?KeySource.Unknown:KeySource.Plain;
        }else if(this.IsStored(sequence)){
            return KeySource.Row;
        }else{
        }
        if(sequence is not InvocationExpressionSyntax call||!TryGetOperator(call,this.model,out var method)){
            return this.Origin(sequence).Elements??KeySource.Unknown;
        }else{
        }
        switch(method.Name){
            case "Where" or "Skip" or "SkipLast" or "SkipWhile" or "Take" or "TakeLast" or "TakeWhile" or "Order" or "OrderDescending" or "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending"
                or "Reverse" or "AsEnumerable" or "Distinct" or "DistinctBy" or "Except" or "ExceptBy" or "Intersect" or "IntersectBy":
                return this.FirstElement(call,method);
            case "Concat" or "Union" or "UnionBy":
                return KeySource.Merge(this.ArgumentElement(call,"first"),this.ArgumentElement(call,"second"));
            case "Join" or "GroupJoin" or "LeftJoin" or "RightJoin":
                return this.Result(call,"resultSelector",KeySource.Merge(this.ArgumentElement(call,"outer"),this.ArgumentElement(call,"inner")));
            case "SelectMany":
                var collection=this.Argument(call,"collectionSelector")??this.Argument(call,"selector");
                var items=collection is LambdaExpressionSyntax{ExpressionBody:{} body}?this.Element(body):KeySource.Unknown;
                return this.Argument(call,"resultSelector") is null?items:this.Result(call,"resultSelector",KeySource.Merge(this.FirstElement(call,method),items));
            case "Select":
                // 利用者が書いた Select はまたがない。クエリ構文の let だけは、範囲変数をそのまま運ぶ。
                var rows=this.FirstElement(call,method);
                return this.Argument(call,"selector") is LambdaExpressionSyntax{ExpressionBody:TupleExpressionSyntax carrier}&&carrier.HasAnnotations(RangeVariablesAnnotation)?this.Origin(carrier):rows.IsPlain?rows:KeySource.Unknown;
            default:
                // 配列と List だけから作った並びは、作った後も .NET の普通の LINQ として扱う。
                var inputs=method.Parameters.Where(static parameter=>parameter.Type is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Collections_Generic_IEnumerable_T}).Select(parameter=>this.ArgumentElement(call,parameter.Name)).ToArray();
                return inputs.Length!=0&&inputs.All(static input=>input.IsPlain)?KeySource.Plain:KeySource.Unknown;
        }
    }
    private KeySource Result(InvocationExpressionSyntax call,string parameterName,KeySource inputs){
        if(inputs.IsPlain){
            return inputs;
        }else{
            return this.Argument(call,parameterName) is LambdaExpressionSyntax{ExpressionBody:{} body}?this.Origin(body):KeySource.Unknown;
        }
    }
    private static bool IsPlainType(ITypeSymbol? type)=>type is IArrayTypeSymbol||type?.OriginalDefinition.ToDisplayString()=="System.Collections.Generic.List<T>";
    private bool IsRootedInRow(ExpressionSyntax sequence){
        while(true){
            sequence=this.Peel(sequence);
            if(sequence is MemberAccessExpressionSyntax access){
                sequence=access.Expression;
            }else if(sequence is ElementAccessExpressionSyntax element){
                sequence=element.Expression;
            }else{
                break;
            }
        }
        return this.model.GetSymbolInfo(sequence).Symbol is IParameterSymbol parameter&&this.IsRow(parameter)&&!this.Origin(sequence).IsPlain;
    }
    /// <summary>式の値の出どころ。</summary>
    private KeySource Origin(ExpressionSyntax expression){
        expression=this.Peel(expression);
        switch(expression){
            case IdentifierNameSyntax name when this.model.GetSymbolInfo(name).Symbol is IParameterSymbol parameter:
                return SymbolEqualityComparer.Default.Equals(parameter,this.row)?this.rowSource:this.ParameterOrigin(parameter);
            case TupleExpressionSyntax tuple when this.model.GetTypeInfo(tuple).Type is INamedTypeSymbol{IsTupleType:true} type:
                return KeySource.Of(tuple.Arguments.Select((argument,index)=>(PositionName(type.TupleElements[index]),this.Origin(argument.Expression))));
            case AnonymousObjectCreationExpressionSyntax anonymous when this.model.GetTypeInfo(anonymous).Type is{} type:
                var properties=type.GetMembers().OfType<IPropertySymbol>().ToArray();
                return KeySource.Of(anonymous.Initializers.Select((initializer,index)=>(properties[index].Name,this.Origin(initializer.Expression))));
            case MemberAccessExpressionSyntax access when this.model.GetSymbolInfo(access).Symbol is{} member:
                return this.MemberOrigin(this.Origin(access.Expression),member);
            default:
                return KeySource.Unknown;
        }
    }
    private KeySource MemberOrigin(KeySource owner,ISymbol member){
        if(owner.IsPlain){
            return owner;
        }else if(owner.Members is{} members){
            return members.TryGetValue(PositionName(member),out var found)?found:KeySource.Unknown;
        }else if(!owner.IsNormalized||member.ContainingType is not{} container){
            return KeySource.Unknown;
        }else if(member.Name is "Key" or "Value"&&container.OriginalDefinition.ToDisplayString()=="System.Collections.Generic.KeyValuePair<TKey, TValue>"){
            // Dictionary の1件。キーと値は、それぞれが保存先から読んだ行にあたる。
            return owner;
        }else if(member.Name=="Value"&&container.OriginalDefinition.SpecialType==SpecialType.System_Nullable_T){
            return KeySource.Column;
        }else if(container.IsReferenceType&&!owner.IsRow||HasOwnEquality(container)||!IsColumn(member)){
            return KeySource.Unknown;
        }else{
            return KeySource.Column;
        }
    }
    /// <summary>組の要素は、付けた名前ではなく位置(Item1 など)で見分ける。</summary>
    private static string PositionName(ISymbol member)=>member is IFieldSymbol{CorrespondingTupleField:{} position}?position.Name:member.Name;
    /// <summary>行の列をそのまま取り出すメンバーか。手書きの計算プロパティは含まない。</summary>
    private static bool IsColumn(ISymbol member){
        if(member.IsStatic){
            return false;
        }else if(member is IFieldSymbol){
            return true;
        }else if(member is not IPropertySymbol{IsIndexer:false,IsAbstract:false,GetMethod:{} getter} property||property.ContainingType.TypeKind==TypeKind.Interface){
            return false;
        }else if(property.DeclaringSyntaxReferences.Length==0){
            return IsCompilerGenerated(getter);
        }else{
            return property.DeclaringSyntaxReferences.Any(static reference=>reference.GetSyntax() switch{
                ParameterSyntax=>true,
                PropertyDeclarationSyntax{AccessorList.Accessors:var accessors}=>accessors.Any(static accessor=>accessor.IsKind(SyntaxKind.GetAccessorDeclaration)&&accessor.Body is null&&accessor.ExpressionBody is null),
                _=>false,
            });
        }
    }
    /// <summary>ラムダの引数が受け取る値の出どころ。ラムダを渡した演算から決める。</summary>
    private KeySource ParameterOrigin(IParameterSymbol parameter){
        if(parameter.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not ParameterSyntax syntax||syntax.SyntaxTree!=this.model.SyntaxTree
            ||syntax.FirstAncestorOrSelf<AnonymousFunctionExpressionSyntax>() is not{} function||!TryGetArgument(function,this.model,out var argument,out var call,out var method)||argument.Parameter is not{} role){
            return KeySource.Unknown;
        }else{
        }
        switch(role.Name){
            case "outerKeySelector" or "innerKeySelector" or "keySelector" when parameter.Ordinal==0:
                return this.SelectorSource(call,method,role.Name);
            case "resultSelector" when method.Name is "Join" or "GroupJoin" or "LeftJoin" or "RightJoin":
                if(parameter.Ordinal==0){
                    // 右外部結合の左側は、相手が無いと default になる。
                    return KeySource.OrDefault(this.ArgumentElement(call,"outer"),method.Name=="RightJoin");
                }else if(method.Name=="GroupJoin"){
                    return KeySource.Sequence(this.ArgumentElement(call,"inner"));
                }else{
                    return KeySource.OrDefault(this.ArgumentElement(call,"inner"),method.Name=="LeftJoin");
                }
            case "resultSelector" when method.Name=="SelectMany":
                if(parameter.Ordinal==0){
                    return this.FirstElement(call,method);
                }else{
                    return this.Argument(call,"collectionSelector") is LambdaExpressionSyntax{ExpressionBody:{} body}?this.Element(body):KeySource.Unknown;
                }
            case "selector" or "collectionSelector" or "predicate" or "elementSelector" when parameter.Ordinal==0:
                return this.FirstElement(call,method);
            default:
                return KeySource.Unknown;
        }
    }
    /// <summary>保存先を直接読む式か。型の一覧で決める。途中結果の <c>ScopedStoredSequence</c> などと、中を書き換えられる <c>InMemoryList</c> は入れない。</summary>
    private bool IsStored(ExpressionSyntax sequence){
        for(var type=this.model.GetTypeInfo(sequence).Type as INamedTypeSymbol;type is not null;type=type.BaseType){
            var definition=type.OriginalDefinition;
            if((definition.ContainingNamespace?.ToDisplayString(),definition.MetadataName) is
                ("Seamless.Collections.Tsavorite","HashSet`1" or "Set`1" or "Set`2" or "Dictionary`4" or "ParallelHashSet`1" or "ParallelSet`2" or "ParallelDictionary`4")
                or ("Seamless.Collections.Partitioned","HashSet`1" or "HashSet`2" or "Set`1" or "Set`2" or "Set`3" or "Dictionary`2" or "Dictionary`3")
                or ("Seamless.Collections.Persisted","SerializedList`1" or "SerializedList`2" or "BlittableList`1" or "SequentialList`1" or "SequentialList`2" or "HashDictionary`2" or "Set`1" or "HashSet`1" or "HashSet`2" or "SortedDictionary`2" or "SortedSet`1" or "SortedList`1")
                or ("Seamless.Transactions.Collections","TransactionRows`2" or "TransactionCollection`2" or "ReadOnlyTransactionCollection`2")
                or ("Seamless.Database","StoredTable`2" or "StoredTable`1" or "DatabaseRows`2" or "Set`2" or "Set`1")){
                return true;
            }else if(definition.ContainingNamespace?.ToDisplayString()=="Seamless.Database"&&definition.MetadataName is "Table`2" or "Table`1" or "Relation`2" or "Relation`1"){
                // 表の型は、行を足す式も表す。表そのものを返すプロパティだけを保存先とみなす。
                return this.model.GetSymbolInfo(sequence).Symbol is IPropertySymbol property&&FLinqIncrementalGenerator.IsStoredTableProperty(property,this.model.Compilation);
            }else{
            }
        }
        return false;
    }
}
/// <summary>値の出どころ。そろっていると言えるのは、保存先から直接読んだ行と列だけ。</summary>
internal sealed class KeySource{
    private KeySource(){}
    internal static readonly KeySource Unknown=new();
    /// <summary>静的に配列か List と分かる入力の要素。何も足さない。</summary>
    internal static readonly KeySource Plain=new(){IsPlain=true};
    /// <summary>保存先から直接読んだ行。</summary>
    internal static readonly KeySource Row=new(){IsNormalized=true,IsRow=true};
    /// <summary>保存先から直接読んだ列。参照しているクラスの中は、そろっていない。</summary>
    internal static readonly KeySource Column=new(){IsNormalized=true};
    internal bool IsPlain{get;private init;}
    /// <summary>そろえる処理を付けなくてよいか。</summary>
    internal bool IsNormalized{get;private init;}
    internal bool IsRow{get;private init;}
    /// <summary>行と列を名前ごとに運ぶ組と匿名型の中身。</summary>
    internal IReadOnlyDictionary<string,KeySource>? Members{get;private init;}
    /// <summary>値が並びのときの、要素の出どころ。</summary>
    internal KeySource? Elements{get;private init;}
    internal static KeySource Of(IEnumerable<(string Name,KeySource Source)> members){
        var found=members.ToDictionary(static member=>member.Name,static member=>member.Source,StringComparer.Ordinal);
        return new(){Members=found,IsNormalized=found.Count!=0&&found.Values.All(static member=>member.IsNormalized&&!member.IsPlain),IsPlain=found.Count!=0&&found.Values.All(static member=>member.IsPlain)};
    }
    internal static KeySource Sequence(KeySource elements)=>new(){Elements=elements,IsPlain=elements.IsPlain};
    /// <summary>default になりうる値は、保存先の行でもそろっているとは言えない。</summary>
    internal static KeySource OrDefault(KeySource source,bool canBeMissing)=>canBeMissing&&!source.IsPlain?Unknown:source;
    internal static KeySource Merge(KeySource first,KeySource second)=>ReferenceEquals(first,second)?first:Unknown;
}
