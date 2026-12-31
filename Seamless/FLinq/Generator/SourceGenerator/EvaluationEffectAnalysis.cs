using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using static Seamless.FLinq.Generator.CarrierAnalysis;

namespace Seamless.FLinq.Generator;

/// <summary>式を評価したときに起こりうること。順序や回数を変えてよいかの判定に使う。</summary>
[Flags]
internal enum EvaluationEffect{
    None=0,
    /// <summary>途中で書き換わりうる値(フィールド・配列の要素・書き換える変数)を読む。</summary>
    Reads=1,
    /// <summary>null の参照による例外だけがありうる。</summary>
    NullThrows=2,
    /// <summary>それ以外の例外がありうる。</summary>
    Throws=4,
    /// <summary>何かを書き換える。または、中身が分からないものを呼ぶ。</summary>
    Writes=8,
}

// Select のまとめと Where の移動は、式を評価する順序と回数を変える。
// 変えても結果・例外・書き込みの順序が展開しない場合と同じになると言い切れるときだけ true を返す。
//
//   例: Select(x=>new{x.Id,k=F()}).Select(z=>z.Id*n+z.k)
//     元の順序:     x.Id → F() → n
//     まとめた順序: x.Id → n → F()     F が n を書き換えると結果が変わるので、まとめない。
internal static class EvaluationEffectAnalysis{
    private const int MaximumCallDepth=4;

    // 消費側の本体を評価する順に並べたもの。Leaf があれば carrier のメンバーの読み出し、無ければ消費側の自前の計算。
    private readonly record struct Step(LeafCarrierShape? Leaf,EvaluationEffect Effect,bool Conditional,bool InLambda,bool Deferred);

    /// <summary>
    /// carrier を作ってから読む2つのラムダを1つの式にまとめても、順序・回数・例外が変わらないか。
    /// </summary>
    internal static bool CanMerge(LambdaExpressionSyntax consumer,LambdaExpressionSyntax producer,CarrierShape shape,SemanticModel model){
        if(!TryGetSteps(consumer,shape,model,crossElement:false,out var steps)
            ||!TryGetLeafEffects(producer,shape,model,crossElement:false,out var leaves,out var effects)){
            return false;
        }else{
        }
        for(var index=0;index<leaves.Count;index++){
            var occurrences=steps.Where(step=>ReferenceEquals(step.Leaf,leaves[index])).ToArray();
            var effect=effects[index];
            if((effect&EvaluationEffect.Writes)!=0&&(occurrences.Length!=1||occurrences[0].Conditional)){
                return false;
            }else if((effect&(EvaluationEffect.Throws|EvaluationEffect.NullThrows))!=0&&!occurrences.Any(static step=>!step.Conditional)){
                return false;
            }else if((effect&~EvaluationEffect.NullThrows)!=0&&occurrences.Any(static step=>step.Deferred)){
                return false;
            }else{
            }
        }
        return KeepsOrder(steps,leaves,effects);
    }

    /// <summary>
    /// carrier を読む述語を、carrier を作る前(同じ要素の中)へ移しても、順序・回数・例外が変わらないか。述語が偽の要素では carrier を作らなくなる。
    /// </summary>
    internal static bool CanFilterBeforeProjection(LambdaExpressionSyntax predicate,LambdaExpressionSyntax producer,SemanticModel model){
        if(!TryGetProducerShape(producer,model,out var shape)
            ||!TryGetSteps(predicate,shape,model,crossElement:false,out var steps)
            ||!TryGetLeafEffects(producer,shape,model,crossElement:false,out var leaves,out var effects)){
            return false;
        }else{
        }
        var predicateWrites=steps.Any(static step=>step.Leaf is null&&(step.Effect&EvaluationEffect.Writes)!=0);
        for(var index=0;index<leaves.Count;index++){
            var effect=effects[index];
            if((effect&EvaluationEffect.Writes)!=0||predicateWrites&&effect!=EvaluationEffect.None){
                return false;
            }else if((effect&(EvaluationEffect.Throws|EvaluationEffect.NullThrows))!=0
                &&!steps.Any(step=>ReferenceEquals(step.Leaf,leaves[index])&&!step.Conditional)){
                return false;
            }else{
            }
        }
        return KeepsOrder(steps,leaves,effects);
    }

    /// <summary>
    /// carrier を読む述語(またはその一部)を、別の要素の処理より前(結合の片側や SelectMany の入力)へ移しても、値と例外が変わらないか。
    /// </summary>
    internal static bool CanFilterBeforeCombination(
        ExpressionSyntax predicate,
        string parameterName,
        LambdaExpressionSyntax producer,
        InvocationExpressionSyntax filter,
        SemanticModel model,
        INamedTypeSymbol? enumerableType){
        if(!TryGetProducerShape(producer,model,out var shape)
            ||!TryGetSteps(predicate,parameterName,shape,model,crossElement:true,out var steps)
            ||!TryGetLeafEffects(producer,shape,model,crossElement:true,out var leaves,out var effects)){
            return false;
        }else{
        }
        var reads=false;
        foreach(var step in steps){
            var effect=step.Effect;
            if(step.Leaf is not null){
                effect=effects[leaves.IndexOf(step.Leaf)];
            }else{
            }
            // 組になる相手が無い要素でも評価することになるので、例外があってはならない。
            if((effect&~EvaluationEffect.Reads)!=0){
                return false;
            }else{
            }
            reads|=(effect&EvaluationEffect.Reads)!=0;
        }
        // 組を作らなくなるので、作るときの書き込みと例外があってはならない。
        if(effects.Any(static effect=>(effect&~EvaluationEffect.Reads)!=0)){
            return false;
        }else{
        }
        return !reads||IsSettledThroughQuery(filter,model,enumerableType);
    }

    /// <summary>引数に渡した関数・列を評価しなくても、値・書き込み・例外が変わらないか。</summary>
    internal static bool CanSkip(ExpressionSyntax expression,SemanticModel model){
        if(Strip(expression) is LambdaExpressionSyntax lambda){
            if(!TryGetLambdaBody(lambda,out var body)){
                return false;
            }else{
            }
            return (EffectOf(body,model,crossElement:false)&~EvaluationEffect.Reads)==0;
        }else{
        }
        return (EffectOf(expression,model,crossElement:false)&~EvaluationEffect.Reads)==0;
    }

    /// <summary>述語を別の要素の処理より前へ移しても、値と例外が変わらないか。</summary>
    internal static bool CanEvaluateEarly(LambdaExpressionSyntax predicate,InvocationExpressionSyntax filter,SemanticModel model,INamedTypeSymbol? enumerableType){
        if(!TryGetLambdaBody(predicate,out var body)){
            return false;
        }else{
        }
        var effect=EffectOf(body,model,crossElement:true);
        return (effect&~EvaluationEffect.Reads)==0&&(effect==EvaluationEffect.None||IsSettledThroughQuery(filter,model,enumerableType));
    }

    /// <summary>
    /// 等しいと判定される2つの要素に、述語が必ず同じ答えを返すか。重複を除く段は等しい要素の最初の1つだけを残すので、
    /// 答えが違いうるときに述語を前へ移すと、残る要素が変わる。
    /// 1.0m と 1.00m のように等しくても区別できる値は、述語が大小と等値の比較だけに使う場合に限って認める。
    /// </summary>
    internal static bool IsSameForEqualElements(LambdaExpressionSyntax predicate,ITypeSymbol element,SemanticModel model){
        if(HasExactEquality(element)){
            return true;
        }else{
        }
        if(!HasMemberEquality(element)||!TryGetLambdaBody(predicate,out var body)||model.GetOperation(body) is not{} root){
            return false;
        }else{
        }
        foreach(var operation in root.DescendantsAndSelf()){
            if(operation is not (IParameterReferenceOperation or IPropertyReferenceOperation or IFieldReferenceOperation or IInstanceReferenceOperation)
                ||operation.Type is null||HasExactEquality(operation.Type)){
                continue;
            }else{
            }
            var parent=operation.Parent;
            while(parent is IParenthesizedOperation or IConversionOperation{OperatorMethod:null,Conversion.IsImplicit:true}){
                parent=parent.Parent;
            }
            var compared=IsPlainValue(operation.Type)&&parent is IBinaryOperation{OperatorKind:BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals
                or BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual or BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual};
            var opened=HasMemberEquality(operation.Type)&&parent switch{
                IFieldReferenceOperation field=>field.Field.ContainingType.IsTupleType,
                IPropertyReferenceOperation{Property:var property}=>property.ContainingType.IsAnonymousType||IsStoredColumn(property)||IsAutoProperty(property),
                _=>false,
            };
            if(!compared&&!opened){
                return false;
            }else{
            }
        }
        return true;
    }

    // 等しければ、どこから見ても区別できない型か。
    private static bool HasExactEquality(ITypeSymbol type){
        if(type.TypeKind==TypeKind.Enum||type.SpecialType is SpecialType.System_String or SpecialType.System_Boolean or SpecialType.System_Char
            or SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_UInt16
            or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64){
            return true;
        }else if(type is IArrayTypeSymbol){
            return true;
        }else if(TryGetEqualityMembers(type,out var members)){
            return members.All(HasExactEquality);
        }else{
            // Equals を書き換えていないクラスは、同じ実体だけが等しい。派生した型が書き換えていることもあるので、sealed に限る。
            return type is INamedTypeSymbol{TypeKind:TypeKind.Class,IsRecord:false,IsSealed:true}
                &&!type.AllInterfaces.Any(static contract=>contract.Name=="IEquatable")
                &&type.GetMembers("Equals").Length==0&&type.BaseType?.SpecialType==SpecialType.System_Object;
        }
    }

    // 等しいかどうかを、メンバーごとの等値だけで決める型か。
    private static bool HasMemberEquality(ITypeSymbol type)=>HasExactEquality(type)||IsPlainValue(type)
        ||TryGetEqualityMembers(type,out var members)&&members.All(HasMemberEquality);

    private static bool TryGetEqualityMembers(ITypeSymbol type,out IEnumerable<ITypeSymbol> members){
        members=[];
        if(type is not INamedTypeSymbol named){
            return false;
        }else if(named.IsTupleType){
            members=named.TupleElements.Select(static field=>field.Type);
            return true;
        }else if(named.OriginalDefinition.SpecialType==SpecialType.System_Nullable_T){
            members=named.TypeArguments;
            return true;
        }else if(named.IsAnonymousType){
            members=named.GetMembers().OfType<IPropertySymbol>().Select(static property=>property.Type);
            return true;
        }else if(HasGeneratedConstructor(named,null)){
            // DB の行とキー。保存する列をすべて比べる。
            members=named.GetMembers().OfType<IPropertySymbol>().Where(IsStoredColumn).Select(static property=>property.Type);
            return true;
        }else{
            return false;
        }
    }

    /// <summary>列を数え上げること自体が、書き込みや例外を起こさないか。</summary>
    internal static bool CanSkipEnumeration(ExpressionSyntax source,SemanticModel model){
        if(!CanSkip(source,model)){
            return false;
        }else{
        }
        return model.GetOperation(Strip(source)) is{} operation
            &&(new Walker(model,null,null,false,0).EnumerationEffect(operation)&EvaluationEffect.Writes)==0;
    }

    /// <summary>式を評価する時点と回数を変えても、値・書き込み・例外が変わらないか。</summary>
    internal static bool IsSettled(ExpressionSyntax expression,SemanticModel model)=>EffectOf(expression,model,crossElement:false)==EvaluationEffect.None;

    /// <summary>呼び出しの手前の段に、何かを書き換えるか例外を出しうるラムダがあるか。</summary>
    internal static bool HasEffectBefore(InvocationExpressionSyntax invocation,SemanticModel model)=>
        HasLambdaWith(invocation,model,EvaluationEffect.Writes|EvaluationEffect.Throws);

    /// <summary>呼び出しとその手前の段に、何かを書き換えるラムダがあるか。</summary>
    internal static bool HasWriteBefore(InvocationExpressionSyntax invocation,SemanticModel model)=>HasLambdaWith(invocation,model,EvaluationEffect.Writes);

    /// <summary>呼び出しを含む問い合わせのどこかに、何かを書き換えるラムダがあるか。後ろの段と終端も含む。</summary>
    internal static bool HasWriteInQuery(InvocationExpressionSyntax invocation,SemanticModel model){
        var query=invocation;
        while(query.Parent is MemberAccessExpressionSyntax{Parent:InvocationExpressionSyntax next}){
            query=next;
        }
        return HasWriteBefore(query,model);
    }

    /// <summary>ラムダが何かを書き換えるか。中身が分からないものを呼ぶときも true。</summary>
    internal static bool HasWrite(LambdaExpressionSyntax lambda,SemanticModel model)=>
        !TryGetLambdaBody(lambda,out var body)||(EffectOf(body,model,crossElement:false)&EvaluationEffect.Writes)!=0;

    /// <summary>デリゲートの引数を1回呼んだときに起こりうること。中身が分からないものは、何かを書き換えるとみなす。</summary>
    internal static EvaluationEffect EffectOfDelegate(ExpressionSyntax argument,SemanticModel model){
        if(argument is LambdaExpressionSyntax lambda&&TryGetLambdaBody(lambda,out var body)){
            return EffectOf(body,model,crossElement:false);
        }else if(model.GetSymbolInfo(argument).Symbol is IMethodSymbol{IsStatic:true,MethodKind:MethodKind.Ordinary} method){
            return new Walker(model,null,null,false,0).BodyEffect(method);
        }else{
            return EvaluationEffect.Writes;
        }
    }

    private static bool HasLambdaWith(InvocationExpressionSyntax invocation,SemanticModel model,EvaluationEffect wanted){
        ExpressionSyntax current=invocation;
        while(Strip(current) is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax access} call){
            foreach(var argument in call.ArgumentList.Arguments){
                if(argument.Expression is not LambdaExpressionSyntax lambda){
                    if(model.GetTypeInfo(argument.Expression).ConvertedType?.TypeKind==TypeKind.Delegate){
                        return true;
                    }else{
                    }
                }else if(!TryGetLambdaBody(lambda,out var body)||(EffectOf(body,model,crossElement:false)&wanted)!=0){
                    return true;
                }else{
                }
            }
            current=access.Expression;
        }
        return false;
    }

    // 問い合わせ全体がその場で終わり、途中で何も書き換えないなら、途中で書き換わりうる値もいつ読んでも同じになる。
    private static bool IsSettledThroughQuery(InvocationExpressionSyntax filter,SemanticModel model,INamedTypeSymbol? enumerableType){
        if(!DemandAnalysis.IsEntireSequenceConsumed(filter,model,enumerableType)){
            return false;
        }else{
        }
        ExpressionSyntax query=filter;
        while(query.Parent is MemberAccessExpressionSyntax{Parent:InvocationExpressionSyntax next}){
            query=next;
        }
        return (EffectOf(query,model,crossElement:false)&EvaluationEffect.Writes)==0;
    }

    internal static EvaluationEffect EffectOf(ExpressionSyntax expression,SemanticModel model,bool crossElement){
        if(expression.SyntaxTree!=model.SyntaxTree||model.GetOperation(expression) is not{} operation){
            return EvaluationEffect.Writes;
        }else{
        }
        var walker=new Walker(model,null,null,crossElement,0);
        walker.Walk(operation);
        return walker.Combined;
    }

    // まとめた後の順序で、元の順序と入れ替わる組がすべて、入れ替えても同じものか。
    private static bool KeepsOrder(List<Step> steps,List<LeafCarrierShape> leaves,EvaluationEffect[] effects){
        var evaluated=new bool[leaves.Count];
        for(var position=0;position<steps.Count;position++){
            if(steps[position].Leaf is not{} leaf){
                continue;
            }else{
            }
            var index=leaves.IndexOf(leaf);
            var effect=effects[index];
            if(evaluated[index]){
                // 前に例外なく評価できた値の読み直し。
                effect&=~(EvaluationEffect.Throws|EvaluationEffect.NullThrows);
            }else{
            }
            for(var before=0;before<position;before++){
                var earlier=steps[before].Effect;
                if(steps[before].Leaf is{} earlierLeaf){
                    var earlierIndex=leaves.IndexOf(earlierLeaf);
                    if(earlierIndex<=index){
                        continue;
                    }else{
                    }
                    earlier=effects[earlierIndex];
                }else{
                }
                if(Conflicts(earlier,effect)){
                    return false;
                }else{
                }
            }
            evaluated[index]|=!steps[position].Conditional;
        }
        return true;
    }

    private static bool Conflicts(EvaluationEffect left,EvaluationEffect right){
        const EvaluationEffect anyThrow=EvaluationEffect.Throws|EvaluationEffect.NullThrows;
        if(left==EvaluationEffect.None||right==EvaluationEffect.None){
            return false;
        }else if(((left|right)&EvaluationEffect.Writes)!=0){
            return true;
        }else{
        }
        // どちらも null の例外なら、先に起きた方がどちらでも同じ例外になる。
        return (left&anyThrow)!=0&&(right&anyThrow)!=0&&((left|right)&EvaluationEffect.Throws)!=0;
    }

    private static bool TryGetProducerShape(LambdaExpressionSyntax producer,SemanticModel model,out CarrierShape shape){
        shape=null!;
        return TryGetLambdaBody(producer,out var body)&&TryCreateShape(body,model,LiftPolicy.LeafOnly,out shape);
    }

    private static bool TryGetLeafEffects(
        LambdaExpressionSyntax producer,
        CarrierShape shape,
        SemanticModel model,
        bool crossElement,
        out List<LeafCarrierShape> leaves,
        out EvaluationEffect[] effects){
        leaves=[];
        shape.CollectLeaves(leaves);
        leaves=leaves.Distinct().OrderBy(static leaf=>leaf.Expression.SpanStart).ToList();
        effects=new EvaluationEffect[leaves.Count];
        if(producer.SyntaxTree!=model.SyntaxTree){
            return false;
        }else{
        }
        for(var index=0;index<leaves.Count;index++){
            // メンバーの型へ変換して渡す値(int を long のメンバーへ渡すなど)は、式のまま置き換えると計算の型が変わる。
            var type=model.GetTypeInfo(leaves[index].Expression);
            if(type.Type is null||!SymbolEqualityComparer.Default.Equals(type.Type,type.ConvertedType)){
                return false;
            }else{
            }
            effects[index]=EffectOf(leaves[index].Expression,model,crossElement);
            if(shape is LeafCarrierShape&&(effects[index]&~EvaluationEffect.Reads)!=0){
                // メンバーに分けず値1つだけを渡す形は、書き込みや例外がありうればまとめない。
                return false;
            }else{
            }
        }
        return true;
    }

    private static bool TryGetSteps(LambdaExpressionSyntax consumer,CarrierShape shape,SemanticModel model,bool crossElement,out List<Step> steps){
        steps=[];
        var parameters=GetLambdaParameterNames(consumer);
        return parameters.Count==1&&TryGetLambdaBody(consumer,out var body)&&TryGetSteps(body,parameters[0],shape,model,crossElement,out steps);
    }

    private static bool TryGetSteps(ExpressionSyntax body,string parameterName,CarrierShape shape,SemanticModel model,bool crossElement,out List<Step> steps){
        steps=[];
        if(body.SyntaxTree!=model.SyntaxTree||model.GetOperation(body) is not{} operation){
            return false;
        }else{
        }
        var walker=new Walker(model,parameterName,shape,crossElement,0);
        walker.Walk(operation);
        steps=walker.Steps;
        return true;
    }

    // 操作を評価の順にたどり、起こりうることを並べる。分からない操作はすべて Writes にする(まとめない側へ倒す)。
    private sealed class Walker(SemanticModel model,string? carrierName,CarrierShape? shape,bool crossElement,int depth){
        private bool conditional;
        private int lambdaDepth;
        private bool deferred;
        internal List<Step> Steps{get;}=[];

        internal EvaluationEffect Combined{
            get{
                var combined=EvaluationEffect.None;
                foreach(var step in this.Steps){
                    combined|=step.Effect;
                }
                return combined;
            }
        }

        internal void Walk(IOperation? operation){
            if(operation is null){
                return;
            }else if(this.TryAddCarrierRead(operation)){
                return;
            }else if(operation.ConstantValue.HasValue){
                return;
            }else{
            }
            switch(operation){
                case ILiteralOperation or IDefaultValueOperation or ITypeOfOperation or ISizeOfOperation or INameOfOperation
                    or IInstanceReferenceOperation or IConditionalAccessInstanceOperation or IDiscardOperation or IOmittedArgumentOperation
                    or IDiscardPatternOperation:
                    break;
                case IParameterReferenceOperation parameter:
                    if(parameter.Parameter.RefKind is not (RefKind.None or RefKind.In or RefKind.RefReadOnlyParameter)||this.IsWritten(parameter.Parameter,parameter.Syntax)){
                        this.Add(EvaluationEffect.Reads);
                    }else{
                    }
                    break;
                case ILocalReferenceOperation local:
                    if(!local.Local.IsConst&&(local.Local.IsRef||this.IsWritten(local.Local,local.Syntax))){
                        this.Add(EvaluationEffect.Reads);
                    }else{
                    }
                    break;
                case IFieldReferenceOperation field:
                    this.WalkReceiver(field.Instance);
                    if(!field.Field.IsReadOnly&&!field.Field.IsConst&&!IsUnchangedValue(field.Instance)){
                        this.Add(EvaluationEffect.Reads);
                    }else{
                    }
                    break;
                case IPropertyReferenceOperation property:
                    this.WalkReceiver(property.Instance);
                    this.WalkAll(property.Arguments);
                    this.Add(this.GetterEffect(property.Property,property.Instance));
                    break;
                case IArrayElementReferenceOperation element:
                    this.WalkReceiver(element.ArrayReference);
                    this.WalkAll(element.Indices);
                    this.Add(EvaluationEffect.Reads|EvaluationEffect.Throws);
                    break;
                case IImplicitIndexerReferenceOperation indexer:
                    this.WalkReceiver(indexer.Instance);
                    this.Walk(indexer.Argument);
                    this.Add(EvaluationEffect.Reads|EvaluationEffect.Throws);
                    break;
                case IMethodReferenceOperation method:
                    this.WalkReceiver(method.Instance);
                    break;
                case IDelegateCreationOperation creation:
                    this.Walk(creation.Target);
                    break;
                case IParenthesizedOperation parenthesized:
                    this.Walk(parenthesized.Operand);
                    break;
                case IConversionOperation conversion:
                    this.Walk(conversion.Operand);
                    this.Add(ConversionEffect(conversion));
                    break;
                case IUnaryOperation unary:
                    this.Walk(unary.Operand);
                    if(unary.OperatorMethod is{} unaryMethod){
                        this.Add(OperatorEffect(unaryMethod));
                    }else if(unary.IsChecked){
                        this.Add(EvaluationEffect.Throws);
                    }else{
                    }
                    break;
                case IBinaryOperation binary:
                    this.WalkBinary(binary);
                    break;
                case IConditionalOperation choice:
                    this.Walk(choice.Condition);
                    this.WalkConditionally(choice.WhenTrue);
                    this.WalkConditionally(choice.WhenFalse);
                    break;
                case ICoalesceOperation coalesce:
                    this.Walk(coalesce.Value);
                    this.WalkConditionally(coalesce.WhenNull);
                    break;
                case IConditionalAccessOperation access:
                    this.Walk(access.Operation);
                    this.WalkConditionally(access.WhenNotNull);
                    break;
                case ISwitchExpressionOperation selection:
                    this.Walk(selection.Value);
                    foreach(var arm in selection.Arms){
                        this.WalkConditionally(arm.Pattern);
                        this.WalkConditionally(arm.Guard);
                        this.WalkConditionally(arm.Value);
                    }
                    this.Add(EvaluationEffect.Throws);
                    break;
                case IThrowOperation exception:
                    this.Walk(exception.Exception);
                    this.Add(EvaluationEffect.Throws);
                    break;
                case IIsTypeOperation isType:
                    this.Walk(isType.ValueOperand);
                    break;
                case IIsPatternOperation isPattern:
                    this.Walk(isPattern.Value);
                    this.Walk(isPattern.Pattern);
                    break;
                case IConstantPatternOperation or IDeclarationPatternOperation or ITypePatternOperation or IRelationalPatternOperation:
                    break;
                case INegatedPatternOperation negated:
                    this.Walk(negated.Pattern);
                    break;
                case IBinaryPatternOperation both:
                    this.Walk(both.LeftPattern);
                    this.WalkConditionally(both.RightPattern);
                    break;
                case IRecursivePatternOperation{DeconstructSymbol:null} recursive:
                    foreach(var part in recursive.DeconstructionSubpatterns){
                        this.Walk(part);
                    }
                    foreach(var part in recursive.PropertySubpatterns){
                        if(part.Member is IPropertyReferenceOperation{Property:var member}){
                            this.Add(this.GetterEffect(member,null)&~EvaluationEffect.NullThrows);
                        }else{
                            this.Add(EvaluationEffect.Reads);
                        }
                        this.Walk(part.Pattern);
                    }
                    break;
                case IInterpolatedStringOperation interpolated:
                    foreach(var part in interpolated.Parts){
                        if(part is IInterpolationOperation interpolation){
                            this.Walk(interpolation.Expression);
                            this.Add(FormattingEffect(interpolation.Expression));
                            if(interpolation.FormatString is not null){
                                this.Add(EvaluationEffect.Throws);
                            }else{
                            }
                        }else if(part is not IInterpolatedStringTextOperation){
                            this.Add(EvaluationEffect.Writes);
                        }else{
                        }
                    }
                    break;
                case ITupleOperation tuple:
                    this.WalkAll(tuple.Elements);
                    break;
                case IAnonymousObjectCreationOperation anonymous:
                    foreach(var initializer in anonymous.Initializers){
                        if(initializer is ISimpleAssignmentOperation assignment){
                            this.Walk(assignment.Value);
                        }else{
                            this.Walk(initializer);
                        }
                    }
                    break;
                case IArrayCreationOperation array:
                    this.WalkAll(array.DimensionSizes);
                    if(array.DimensionSizes.Any(static size=>!size.ConstantValue.HasValue)){
                        this.Add(EvaluationEffect.Throws);
                    }else{
                    }
                    this.Walk(array.Initializer);
                    break;
                case IArrayInitializerOperation elements:
                    this.WalkAll(elements.ElementValues);
                    break;
                case IObjectCreationOperation creation:
                    this.WalkAll(creation.Arguments);
                    this.Add(ConstructorEffect(creation.Constructor));
                    this.WalkInitializer(creation.Initializer);
                    break;
                case IArgumentOperation argument:
                    this.Walk(argument.Value);
                    if(argument.Parameter?.RefKind is RefKind.Ref or RefKind.Out){
                        this.Add(EvaluationEffect.Writes);
                    }else{
                    }
                    break;
                case IInvocationOperation invocation:
                    this.WalkInvocation(invocation);
                    break;
                case ITranslatedQueryOperation query:
                    this.Walk(query.Operation);
                    break;
                case IAnonymousFunctionOperation function:
                    this.WalkFunction(function);
                    break;
                case IBlockOperation{Operations.Length:1} block when block.Operations[0] is IReturnOperation returning:
                    this.Walk(returning.ReturnedValue);
                    break;
                default:
                    foreach(var child in operation.ChildOperations){
                        this.Walk(child);
                    }
                    this.Add(EvaluationEffect.Writes);
                    break;
            }
        }

        private void Add(EvaluationEffect effect){
            if(effect!=EvaluationEffect.None){
                this.Steps.Add(new Step(null,effect,this.conditional,this.lambdaDepth>0,this.deferred));
            }else{
            }
        }

        private void WalkAll<TOperation>(ImmutableArray<TOperation> operations) where TOperation:IOperation{
            foreach(var operation in operations){
                this.Walk(operation);
            }
        }

        private void WalkConditionally(IOperation? operation){
            var outer=this.conditional;
            this.conditional=true;
            this.Walk(operation);
            this.conditional=outer;
        }

        private void WalkReceiver(IOperation? receiver){
            if(receiver is null){
                return;
            }else{
            }
            this.Walk(receiver);
            if(receiver is not (IInstanceReferenceOperation or IConditionalAccessInstanceOperation)&&receiver.Type is not{IsValueType:true}
                &&!MemberBodyInlining.IsDatabaseEntryType(receiver.Type)
                &&(receiver.Syntax is not ExpressionSyntax syntax||receiver.SemanticModel?.GetTypeInfo(syntax).Nullability.FlowState!=NullableFlowState.NotNull)){
                this.Add(EvaluationEffect.NullThrows);
            }else{
            }
        }

        private bool TryAddCarrierRead(IOperation operation){
            if(shape is null||operation.Syntax is not ExpressionSyntax syntax||!TryGetPath(syntax,out var path)){
                return false;
            }else{
            }
            if(!shape.TryResolve(path,out var leaf)){
                return false;
            }else{
            }
            this.Steps.Add(new Step(leaf,EvaluationEffect.None,this.conditional,this.lambdaDepth>0,this.deferred));
            return true;
        }

        private bool TryGetPath(ExpressionSyntax expression,out List<string> path){
            expression=Strip(expression);
            if(expression is IdentifierNameSyntax identifier&&identifier.Identifier.ValueText==carrierName
                &&model.GetSymbolInfo(identifier).Symbol is IParameterSymbol){
                path=[];
                return true;
            }else if(expression is MemberAccessExpressionSyntax access&&this.TryGetPath(access.Expression,out path)){
                path.Add(access.Name.Identifier.ValueText);
                return true;
            }else{
                path=null!;
                return false;
            }
        }

        private void WalkBinary(IBinaryOperation binary){
            this.Walk(binary.LeftOperand);
            if(binary.OperatorKind is BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr){
                this.WalkConditionally(binary.RightOperand);
            }else{
                this.Walk(binary.RightOperand);
            }
            if(binary.OperatorMethod is{} method){
                this.Add(OperatorEffect(method));
            }else if(binary.IsChecked){
                this.Add(EvaluationEffect.Throws);
            }else if(binary.OperatorKind is BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder&&!IsFloating(binary.Type)
                &&!(binary.RightOperand.ConstantValue is{HasValue:true,Value:{} divisor}&&divisor.ToString() is not ("0" or "-1"))){
                this.Add(EvaluationEffect.Throws);
            }else if(binary.OperatorKind==BinaryOperatorKind.Add&&binary.Type?.SpecialType==SpecialType.System_String){
                this.Add(FormattingEffect(binary.LeftOperand)|FormattingEffect(binary.RightOperand));
            }else{
            }
        }

        private void WalkInitializer(IObjectOrCollectionInitializerOperation? initializer){
            if(initializer is null){
                return;
            }else{
            }
            foreach(var part in initializer.Initializers){
                if(part is ISimpleAssignmentOperation{Target:IMemberReferenceOperation{Instance:IInstanceReferenceOperation} target} assignment){
                    this.Walk(assignment.Value);
                    if(target is IPropertyReferenceOperation{Property:var property}&&!IsAutoProperty(property)){
                        this.Add(EvaluationEffect.Writes);
                    }else{
                    }
                }else{
                    this.Walk(part);
                }
            }
        }

        private void WalkFunction(IAnonymousFunctionOperation function){
            var outer=(this.conditional,this.deferred);
            this.conditional=true;
            this.lambdaDepth++;
            this.deferred|=!IsUsedImmediately(function.Syntax);
            if(function.Body.Operations.Length==1&&function.Body.Operations[0] is IReturnOperation returning){
                this.Walk(returning.ReturnedValue);
            }else{
                this.Walk(function.Body);
                this.Add(EvaluationEffect.Writes);
            }
            this.lambdaDepth--;
            (this.conditional,this.deferred)=outer;
        }

        // ラムダを渡した LINQ が、式の評価の中で数え終わるか。
        private bool IsUsedImmediately(SyntaxNode function){
            if(function.Parent is not ArgumentSyntax{Parent.Parent:InvocationExpressionSyntax invocation}){
                return false;
            }else{
            }
            while(model.GetSymbolInfo(invocation).Symbol is IMethodSymbol method&&IsEnumerableMethod(method)){
                if(!IsLazySequence(method.ReturnType)){
                    return true;
                }else if(invocation.Parent is MemberAccessExpressionSyntax{Parent:InvocationExpressionSyntax next}){
                    invocation=next;
                }else{
                    return false;
                }
            }
            return false;
        }

        private void WalkInvocation(IInvocationOperation invocation){
            this.WalkReceiver(invocation.Instance);
            this.WalkAll(invocation.Arguments);
            var method=invocation.TargetMethod;
            var definition=method.ReducedFrom??method;
            if(IsEnumerableMethod(definition)){
                var effect=EvaluationEffect.Throws;
                if(!IsLazySequence(method.ReturnType)){
                    foreach(var argument in invocation.Arguments){
                        effect|=this.EnumerationEffect(argument.Value);
                    }
                }else{
                }
                this.Add(effect);
            }else if(IsPureFrameworkMethod(definition)){
                foreach(var argument in invocation.Arguments){
                    this.Add(FormattingEffect(argument.Value));
                }
                this.Add(EvaluationEffect.Throws);
            }else if(invocation.Instance is{} instance&&definition.Name is "ToString" or "Equals" or "GetHashCode" or "CompareTo"&&IsPlainValue(invocation.Instance?.Type)
                &&invocation.Arguments.All(static argument=>IsPlainValue(Unconverted(argument.Value).Type))){
                this.Add(EvaluationEffect.Throws);
            }else if(IsFrameworkCollection(definition.ContainingType)
                &&definition.Name is "Contains" or "ContainsKey" or "GetValueOrDefault" or "IndexOf" or "ToArray"){
                this.Add(EvaluationEffect.Reads|EvaluationEffect.Throws);
            }else if(!definition.IsVirtual&&!definition.IsAbstract&&!definition.IsOverride&&!definition.IsAsync){
                this.Add(this.BodyEffect(definition));
            }else{
                this.Add(EvaluationEffect.Writes);
            }
        }

        /// <summary>列を数え上げたときに起こりうること。</summary>
        internal EvaluationEffect EnumerationEffect(IOperation value){
            value=Unconverted(value);
            if(value.Type is null||value.Type.SpecialType==SpecialType.System_String||value is IAnonymousFunctionOperation or IDelegateCreationOperation){
                return EvaluationEffect.None;
            }else if(value is IInvocationOperation invocation&&IsEnumerableMethod(invocation.TargetMethod.ReducedFrom??invocation.TargetMethod)){
                var effect=EvaluationEffect.None;
                foreach(var argument in invocation.Arguments){
                    effect|=this.EnumerationEffect(argument.Value);
                }
                return effect;
            }else if(value.Type is IArrayTypeSymbol){
                return EvaluationEffect.Reads;
            }else if(IsDatabaseTable(value)||IsLibraryCollection(value.Type)){
                return EvaluationEffect.Reads|EvaluationEffect.Throws;
            }else if(value.Type.AllInterfaces.Append(value.Type).Any(static type=>type.SpecialType==SpecialType.System_Collections_IEnumerable)){
                if(IsFrameworkType(value.Type)&&value.Type.Name is not ("IEnumerable" or "IOrderedEnumerable" or "IQueryable")){
                    return EvaluationEffect.Reads|EvaluationEffect.Throws;
                }else{
                    return EvaluationEffect.Writes;
                }
            }else{
                return EvaluationEffect.None;
            }
        }

        private EvaluationEffect GetterEffect(IPropertySymbol property,IOperation? instance){
            var type=property.ContainingType;
            if(type.IsAnonymousType||type.IsTupleType){
                return EvaluationEffect.None;
            }else if(type.SpecialType is SpecialType.System_String or SpecialType.System_Array&&property.Name=="Length"){
                return EvaluationEffect.None;
            }else if(type.OriginalDefinition.SpecialType==SpecialType.System_Nullable_T){
                if(property.Name=="HasValue"){
                    return EvaluationEffect.None;
                }else{
                    return EvaluationEffect.Throws;
                }
            }else if(type.Name=="IGrouping"&&property.Name=="Key"){
                return EvaluationEffect.None;
            }else if(IsFrameworkType(type)){
                if(property.IsIndexer){
                    return EvaluationEffect.Reads|EvaluationEffect.Throws;
                }else if(IsPlainValue(type)&&!property.IsStatic){
                    return EvaluationEffect.None;
                }else{
                    return EvaluationEffect.Reads;
                }
            }else if(IsStoredColumn(property)){
                return EvaluationEffect.None;
            }else if(MemberBodyInlining.IsDatabaseEntryType(type)&&IsLibraryType(property.Type)){
                // DB の入口にある表。どこで何回読んでも同じ表を指す。
                return EvaluationEffect.None;
            }else if(IsAutoProperty(property)){
                if(property.SetMethod is null or{IsInitOnly:true}||IsUnchangedValue(instance)){
                    return EvaluationEffect.None;
                }else{
                    return EvaluationEffect.Reads;
                }
            }else if((property.IsVirtual||property.IsAbstract||property.IsOverride)&&!property.IsSealed&&!type.IsSealed||property.GetMethod is null){
                return EvaluationEffect.Writes;
            }else{
                return this.BodyEffect(property);
            }
        }

        // ソースにある、本体が式1つのメンバーは、中まで見る。
        internal EvaluationEffect BodyEffect(ISymbol member){
            if(member is IPropertySymbol{OriginalDefinition.PartialImplementationPart:{} implementation}){
                member=implementation;
            }else{
            }
            if(depth>=MaximumCallDepth||member.OriginalDefinition.DeclaringSyntaxReferences.Length!=1){
                return EvaluationEffect.Writes;
            }else{
            }
            var body=member.OriginalDefinition.DeclaringSyntaxReferences[0].GetSyntax() switch{
                PropertyDeclarationSyntax{ExpressionBody.Expression:var expression}=>expression,
                PropertyDeclarationSyntax{AccessorList:{} accessors}=>GetterBody(accessors),
                IndexerDeclarationSyntax{ExpressionBody.Expression:var expression}=>expression,
                MethodDeclarationSyntax method=>method.ExpressionBody?.Expression??SingleReturn(method.Body),
                LocalFunctionStatementSyntax function=>function.ExpressionBody?.Expression??SingleReturn(function.Body),
                _=>null,
            };
            if(body is null||!model.Compilation.ContainsSyntaxTree(body.SyntaxTree)){
                return EvaluationEffect.Writes;
            }else{
            }
            var bodyModel=model;
            if(body.SyntaxTree!=model.SyntaxTree){
                bodyModel=model.Compilation.GetSemanticModel(body.SyntaxTree);
            }else{
            }
            if(bodyModel.GetOperation(body) is not{} operation){
                return EvaluationEffect.Writes;
            }else{
            }
            var walker=new Walker(bodyModel,null,null,crossElement,depth+1);
            walker.Walk(operation);
            return walker.Combined;
        }

        // 問い合わせの途中で動く場所(ラムダ・局所関数)に書き込みがあるか。crossElement では、宣言のほかの書き込みをすべて数える。
        private bool IsWritten(ISymbol symbol,SyntaxNode reference){
            if(symbol.DeclaringSyntaxReferences.Length!=1||symbol.DeclaringSyntaxReferences[0].SyntaxTree!=reference.SyntaxTree){
                return true;
            }else{
            }
            var tree=reference.SyntaxTree;
            var referenceModel=model;
            if(tree!=model.SyntaxTree){
                referenceModel=model.Compilation.GetSemanticModel(tree);
            }else{
            }
            var scope=reference.AncestorsAndSelf().LastOrDefault(static node=>node is MemberDeclarationSyntax and not BaseTypeDeclarationSyntax and not BaseNamespaceDeclarationSyntax);
            if(scope is null){
                return true;
            }else{
            }
            foreach(var identifier in scope.DescendantNodes().OfType<IdentifierNameSyntax>()){
                if(identifier.Identifier.ValueText!=symbol.Name||!IsWriteTarget(identifier)
                    ||!SymbolEqualityComparer.Default.Equals(referenceModel.GetSymbolInfo(identifier).Symbol,symbol)){
                    continue;
                }else{
                }
                if(crossElement||identifier.Ancestors().Any(static node=>node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)){
                    return true;
                }else{
                }
            }
            return false;
        }

        private static bool IsWriteTarget(IdentifierNameSyntax identifier){
            foreach(var ancestor in identifier.Ancestors()){
                switch(ancestor){
                    case AssignmentExpressionSyntax assignment:
                        return assignment.Left.Span.Contains(identifier.Span);
                    case ArgumentSyntax argument when !argument.RefKindKeyword.IsKind(SyntaxKind.None):
                    case RefExpressionSyntax:
                        return true;
                    case PrefixUnaryExpressionSyntax prefix when prefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression or SyntaxKind.AddressOfExpression:
                    case PostfixUnaryExpressionSyntax postfix when postfix.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression:
                        return true;
                    case StatementSyntax or AnonymousFunctionExpressionSyntax or MemberDeclarationSyntax:
                        return false;
                    default:
                        break;
                }
            }
            return false;
        }

        // 書き換えない引数・変数に入った値型の中の値。値の写しなので、外から書き換わらない。
        private bool IsUnchangedValue(IOperation? instance)=>instance?.Type is{IsValueType:true}&&instance switch{
            IParameterReferenceOperation parameter=>parameter.Parameter.RefKind==RefKind.None&&!this.IsWritten(parameter.Parameter,parameter.Syntax),
            ILocalReferenceOperation local=>!local.Local.IsRef&&!this.IsWritten(local.Local,local.Syntax),
            IFieldReferenceOperation field=>this.IsUnchangedValue(field.Instance),
            IPropertyReferenceOperation property=>IsAutoProperty(property.Property)&&this.IsUnchangedValue(property.Instance),
            _=>false,
        };
    }

    private static IOperation Unconverted(IOperation operation){
        while(operation is IConversionOperation{OperatorMethod:null} or IParenthesizedOperation or IArgumentOperation){
            operation=operation switch{
                IConversionOperation conversion=>conversion.Operand,
                IArgumentOperation argument=>argument.Value,
                _=>((IParenthesizedOperation)operation).Operand,
            };
        }
        return operation;
    }

    private static ExpressionSyntax? GetterBody(AccessorListSyntax accessors){
        var getter=accessors.Accessors.FirstOrDefault(static accessor=>accessor.IsKind(SyntaxKind.GetAccessorDeclaration));
        return getter?.ExpressionBody?.Expression??SingleReturn(getter?.Body);
    }

    private static ExpressionSyntax? SingleReturn(BlockSyntax? block){
        if(block is{Statements.Count:1}&&block.Statements[0] is ReturnStatementSyntax returning){
            return returning.Expression;
        }else{
            return null;
        }
    }

    // 組み込みの型と、読むだけの演算しか持たない標準の値の型。
    private static bool IsPlainValue(ITypeSymbol? type){
        if(type is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T} nullable){
            return IsPlainValue(nullable.TypeArguments[0]);
        }else{
        }
        return type is not null&&(type.TypeKind==TypeKind.Enum||type.SpecialType is SpecialType.System_String or SpecialType.System_Boolean or SpecialType.System_Char
                or SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_UInt16
                or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
                or SpecialType.System_IntPtr or SpecialType.System_UIntPtr or SpecialType.System_Single or SpecialType.System_Double
                or SpecialType.System_Decimal or SpecialType.System_DateTime
            ||type.ContainingNamespace?.ToDisplayString()=="System"
                &&type.Name is "DateTimeOffset" or "TimeSpan" or "DateOnly" or "TimeOnly" or "Guid" or "Int128" or "UInt128" or "Half" or "Range" or "Index");
    }

    private static bool IsFloating(ITypeSymbol? type)=>type?.SpecialType is SpecialType.System_Single or SpecialType.System_Double;

    private static bool IsFrameworkType(ITypeSymbol type)=>type.Locations.All(static location=>location.IsInMetadata)
        &&(type.ContainingNamespace?.ToDisplayString() is "System"||type.ContainingNamespace?.ToDisplayString().StartsWith("System.",StringComparison.Ordinal)==true);

    private static bool IsFrameworkCollection(ITypeSymbol? type)=>type is not null&&IsFrameworkType(type)
        &&type.ContainingNamespace.ToDisplayString().StartsWith("System.Collections",StringComparison.Ordinal);

    // DB の生成器が作った行とキーの列。生成したコンストラクターが受け取る値を、そのまま読み出すだけになる。
    // 参照先のアセンブリにある行は本体が見えないので、コンストラクターに付いた列名の一覧で見分ける。
    private static bool IsStoredColumn(IPropertySymbol property)=>
        !property.IsStatic&&property.SetMethod is null or{IsInitOnly:true}&&property.ContainingType is{TypeKind:TypeKind.Struct} row
        &&(property.Name=="Key"&&HasGeneratedConstructor(row,null)||HasGeneratedConstructor(row,property.Name)
            ||row.GetMembers("Key").OfType<IPropertySymbol>().Any(key=>HasGeneratedConstructor(row,null)&&HasGeneratedConstructor(key.Type,property.Name)));

    private static bool HasGeneratedConstructor(ITypeSymbol type,string? column)=>
        type is INamedTypeSymbol{IsValueType:true} named&&named.InstanceConstructors.Any(constructor=>constructor.GetAttributes().Any(attribute=>
            attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.GeneratedRecordConstructorAttribute"
            &&(column is null||attribute.ConstructorArguments.Length==1&&attribute.ConstructorArguments[0] is{Kind:TypedConstantKind.Array} names
                &&names.Values.Any(name=>name.Value as string==column))));

    private static bool IsDatabaseTable(IOperation value)=>
        value is IPropertyReferenceOperation{Property:var property}&&MemberBodyInlining.IsDatabaseEntryType(property.ContainingType)&&IsLibraryType(property.Type);

    // 列挙しても何も書き換えない、このライブラリの集合。インターフェイスは利用者が実装できるので含めない。
    private static bool IsLibraryCollection(ITypeSymbol type)=>type.TypeKind is TypeKind.Class or TypeKind.Struct&&IsLibraryType(type);

    private static bool IsLibraryType(ITypeSymbol type)=>type.Locations.All(static location=>location.IsInMetadata)
        &&type.ContainingNamespace?.ToDisplayString() is{} space&&(space=="Seamless.Database"
            ||space.StartsWith("Seamless.Collections",StringComparison.Ordinal)||space.StartsWith("Seamless.Transactions",StringComparison.Ordinal));

    private static bool IsEnumerableMethod(IMethodSymbol method)=>
        method.ContainingType is{Name:"Enumerable",ContainingNamespace:var space}&&space.ToDisplayString()=="System.Linq";

    private static bool IsLazySequence(ITypeSymbol type)=>type.Name is "IEnumerable" or "IOrderedEnumerable";

    private static bool IsPureFrameworkMethod(IMethodSymbol method){
        var type=method.ContainingType;
        if(type is null){
            return false;
        }else if(type.ContainingNamespace?.ToDisplayString()=="System"&&type.Name is "Math" or "MathF" or "Convert"){
            return true;
        }else{
        }
        return IsPlainValue(type)&&IsFrameworkType(type)&&method.Name is not ("NewGuid" or "CreateVersion7" or "CopyTo" or "TryCopyTo" or "TryFormat" or "TryParse" or "Create")
            &&method.Parameters.All(static parameter=>parameter.Type.TypeKind!=TypeKind.Delegate);
    }

    // 文字列にするとき、利用者の ToString を呼ぶか。
    private static EvaluationEffect FormattingEffect(IOperation value){
        var type=Unconverted(value).Type;
        if(type is null||IsPlainValue(type)||type is IArrayTypeSymbol{ElementType:var element}&&IsPlainValue(element)||type.TypeKind==TypeKind.Enum){
            return EvaluationEffect.None;
        }else{
            return EvaluationEffect.Writes;
        }
    }

    private static EvaluationEffect OperatorEffect(IMethodSymbol method){
        if(!IsPlainValue(method.ContainingType)){
            return EvaluationEffect.Writes;
        }else if(method.ContainingType.SpecialType==SpecialType.System_String
            ||method.Name is "op_Equality" or "op_Inequality" or "op_LessThan" or "op_GreaterThan" or "op_LessThanOrEqual" or "op_GreaterThanOrEqual"){
            return EvaluationEffect.None;
        }else{
            return EvaluationEffect.Throws;
        }
    }

    private static EvaluationEffect ConversionEffect(IConversionOperation conversion){
        if(conversion.OperatorMethod is{} method){
            if(IsPlainValue(method.ContainingType)||IsFrameworkType(method.ContainingType)&&method.ContainingType.Name is "Span" or "ReadOnlySpan" or "Memory" or "ReadOnlyMemory"){
                if(method.Name=="op_Implicit"){
                    return EvaluationEffect.None;
                }else{
                    return EvaluationEffect.Throws;
                }
            }else{
                return EvaluationEffect.Writes;
            }
        }else if(conversion.IsTryCast||conversion.Conversion.IsImplicit&&!conversion.IsChecked){
            return EvaluationEffect.None;
        }else if(!conversion.IsChecked&&conversion.Operand.Type is{} source&&conversion.Type is{} target&&!IsNullable(source)
            &&(IsPlainValue(source)||source.TypeKind==TypeKind.Enum)&&(IsPlainValue(target)||target.TypeKind==TypeKind.Enum)
            &&source.SpecialType!=SpecialType.System_Decimal&&target.SpecialType!=SpecialType.System_Decimal){
            return EvaluationEffect.None;
        }else if(SymbolEqualityComparer.Default.Equals(conversion.Operand.Type,conversion.Type)){
            return EvaluationEffect.None;
        }else{
            return EvaluationEffect.Throws;
        }
    }

    private static bool IsNullable(ITypeSymbol type)=>type.OriginalDefinition.SpecialType==SpecialType.System_Nullable_T;

    // 本体を書かないプロパティ(位置 record の分を含む)。参照先のアセンブリでは、コンパイラが付ける印で見分ける。
    internal static bool IsAutoProperty(IPropertySymbol property){
        if(property.IsAbstract||(property.IsVirtual||property.IsOverride)&&!property.IsSealed&&!property.ContainingType.IsSealed||property.IsIndexer){
            return false;
        }else if(property.OriginalDefinition.PartialImplementationPart is not null){
            return false;
        }else if(property.OriginalDefinition.DeclaringSyntaxReferences.Length>0){
            return property.OriginalDefinition.DeclaringSyntaxReferences[0].GetSyntax() switch{
                ParameterSyntax=>true,
                PropertyDeclarationSyntax{ExpressionBody:null,AccessorList:{} accessors}=>
                    accessors.Accessors.All(static accessor=>accessor.Body is null&&accessor.ExpressionBody is null),
                _=>false,
            };
        }else{
            return property.GetMethod?.GetAttributes().Any(static attribute=>attribute.AttributeClass?.Name=="CompilerGeneratedAttribute")==true;
        }
    }

    private static EvaluationEffect ConstructorEffect(IMethodSymbol? constructor){
        if(constructor is null){
            return EvaluationEffect.Writes;
        }else{
        }
        var type=constructor.ContainingType;
        if(type.IsTupleType||type.IsValueType&&constructor.IsImplicitlyDeclared&&constructor.Parameters.Length==0){
            return EvaluationEffect.None;
        }else if(IsFrameworkType(type)&&(IsPlainValue(type)||type.Name is "Tuple" or "KeyValuePair"||IsFrameworkCollection(type)&&constructor.Parameters.Length==0)){
            return EvaluationEffect.Throws;
        }else if(type.BaseType is{SpecialType:not (SpecialType.System_Object or SpecialType.System_ValueType)}||type.DeclaringSyntaxReferences.Length==0){
            return EvaluationEffect.Writes;
        }else{
        }
        // 自分で本体を書いたコンストラクターと、初期化式のあるメンバーは中身が分からない。
        foreach(var reference in type.DeclaringSyntaxReferences){
            if(reference.GetSyntax() is not TypeDeclarationSyntax declaration
                ||declaration.Members.Any(static member=>member is ConstructorDeclarationSyntax
                    or PropertyDeclarationSyntax{Initializer.Value:not LiteralExpressionSyntax}
                    ||member is FieldDeclarationSyntax field&&!field.Modifiers.Any(SyntaxKind.StaticKeyword)
                        &&field.Declaration.Variables.Any(static variable=>variable.Initializer is{Value:not LiteralExpressionSyntax}))){
                return EvaluationEffect.Writes;
            }else{
            }
        }
        return EvaluationEffect.None;
    }
}
