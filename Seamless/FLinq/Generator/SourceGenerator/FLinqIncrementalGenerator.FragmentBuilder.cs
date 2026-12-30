using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

using Seamless.FLinq;

using Enumerable = Seamless.FLinq.Generator.Enumerable;

namespace Seamless.FLinq.Generator;

public sealed partial class FLinqIncrementalGenerator {
    private static bool HasReorderedRangeArguments(InvocationExpressionSyntax invocation,IMethodSymbol method)=>
        method.Name=="Range"&&method.ContainingType.ToDisplayString()=="System.Linq.Enumerable"
        &&invocation.ArgumentList.Arguments.Count==2
        &&invocation.ArgumentList.Arguments[0].NameColon?.Name.Identifier.ValueText=="count";

    internal sealed partial class GenerationPipeline {
    private bool CompareStandalonePrimaryKeyJoin=>(this.state.Target.StandaloneView is{MethodKind:MethodKind.PropertyGet}||this.state.校正判定型 is not null)
        &&(this.state.Configuration.Optimizations&LinqOptimizations.Rewrite)!=0;

    private 取り込み表の主キー探索の証明? ProveStandaloneJoinPrimaryKey(InvocationExpressionSyntax invocation,SemanticModel model){
        var proof=取り込み表の主キー探索を証明する(invocation,model);
        if(proof is not null&&this.state.校正判定型 is{} selector){return proof with{校正判定型=selector};}
        return proof;
    }

    // 呼び出し式から対応する Fragment を選び、再生成に必要な静的補助コードも回収する。
    /// <summary>
    /// source.Method(...)
    /// ↓
    /// Method に応じた Fragment 連結へ振り分ける
    /// 例:
    /// source.Any(x=>x > 0) → Where(x=>x > 0) → Any()
    /// source.Join(inner, outerKey, innerKey, result) → Join(...)
    /// </summary>
    private bool 呼び出し式からフラグメント生成(
        SemanticModel semanticModel,
        InvocationExpressionSyntax invocation,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        out Fragment fragment,
        out string staticMethods,
        List<string>? unsafeAccessorCollector = null) {
        fragment=null!;
        staticMethods=string.Empty;

        if(semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method) {
            return false;
        }

        if(PipelineBuilder.PreservesSystemUnionCall(semanticModel,invocation,method)){
            // 標準の集合演算で引数を検証し、キー選択と列挙順を維持した入力を後段に渡す。
            var built=単独列挙ソースフラグメント生成(semanticModel,invocation,containingType,ref uniqueNumber,out var unionRoot,out staticMethods,unsafeAccessorCollector);
            fragment=unionRoot;
            return built;
        }

        var definition = method.ReducedFrom??method;
        var methodName = definition.Name;

        // 返却AsEnumerableの内側に見えているarray OrderByをopaque Rootへ隠さない。
        // 既存の遅延sortとValueEnumerable返却を使い、key評価をMoveNextまで進めない。
        if(methodName=="AsEnumerable"
            &&definition.ContainingType.ToDisplayString()=="System.Linq.Enumerable"
            &&invocation.Parent is ArrowExpressionClauseSyntax or ReturnStatementSyntax
            &&TryGetInvocationArgumentExpression(definition,invocation,0,out var escapingSource)
            &&escapingSource is InvocationExpressionSyntax orderedInvocation
            &&semanticModel.GetSymbolInfo(orderedInvocation).Symbol is IMethodSymbol orderedMethod
            &&(orderedMethod.ReducedFrom??orderedMethod).ContainingType.ToDisplayString()=="System.Linq.Enumerable"
            &&orderedMethod.Name is "OrderBy" or "OrderByDescending"
            &&TryGetInvocationArgumentExpression(orderedMethod.ReducedFrom??orderedMethod,orderedInvocation,0,out var arrayExpression)
            &&semanticModel.GetTypeInfo(arrayExpression).Type is IArrayTypeSymbol){
            var escapingNumber=uniqueNumber;
            if(this.列挙式フラグメント生成(semanticModel,escapingSource,containingType,ref escapingNumber,
                out var orderedSource,out var orderedMethods,unsafeAccessorCollector)){
                if(orderedSource is OrderingBase{OwnSource:ArrayRoot,OwnIsThenBy:false} ordering){
                    orderedSource=ordering.BindEscapingArrayConsumer();
                }
                if(orderedSource is PipelineEnumerable{SupportsOrderedMaterialization:true}){
                    fragment=orderedSource;
                    uniqueNumber=escapingNumber;
                    staticMethods=静的メソッドコード連結(orderedMethods,orderedSource.StructMethod);
                    return true;
                }
            }
        }

        if(TryBuildKnownEnumerableRootFromSystemInvocation(
            semanticModel,
            invocation,
            definition,
            containingType,
            ref uniqueNumber,
            out var rootFragment,
            unsafeAccessorCollector,
            replacementMap: null)) {
            fragment=rootFragment;
            return true;
        }

        if(TryBuildSystemEnumerableCall(
            semanticModel,
            invocation,
            method,
            containingType,
            ref uniqueNumber,
            out fragment,
            out staticMethods,
            unsafeAccessorCollector)) {
            return true;
        }

        if(invocation.Expression is not MemberAccessExpressionSyntax { Expression: var sourceExpression }) {
            if(methodName=="Any"&&method.Parameters.Length==0) {
                return false;
            }
        }

        Action<string>? recordStageExpression=null;
        HashSet<string>? stageParameterNames=null;
        if(ReferenceEquals(invocation,this.state.LogicalStageRoot)){
            recordStageExpression=expression=>this.state.PipelineStageExpression=expression;
            stageParameterNames=new(semanticModel.LookupSymbols(invocation.SpanStart).OfType<IParameterSymbol>()
                .Select(static parameter=>parameter.Name),StringComparer.Ordinal);
        }
        if(PipelineBuilder.TryBuild(
            semanticModel,
            invocation,
            ref uniqueNumber,
            out fragment,
            out staticMethods,
            new PipelineBuildServices(
                完全修飾形式,
                (ExpressionSyntax expression,ref int number,out Enumerable enumerable,out string methods) =>
                    列挙式フラグメント生成(semanticModel,expression,containingType,ref number,out enumerable,out methods,unsafeAccessorCollector),
                (ExpressionSyntax expression,ITypeSymbol delegateType,ref int number,out FuncFragment func) =>
                    関数式フラグメント生成(expression,delegateType,ref number,out func,semanticModel,containingType),
                関数フラグメントが利用可能か,
                expression => this.RenderPipelineValue(expression,semanticModel,containingType,unsafeAccessorCollector),
                (ITypeSymbol type,out ITypeSymbol elementType) => {
                    if(列挙要素型取得(type,out elementType,out _)) {
                        return true;
                    }
                    elementType=null!;
                    return false;
                },
                ContainsAnonymousType,
                静的メソッドコード連結,
                this.state.ResolveOuterTypeParameters(containingType),
                this.state.Configuration,
                this.state.Trace,
                this.state.Target.CounterInstrumentation,
                this.CompareStandalonePrimaryKeyJoin?call=>this.ProveStandaloneJoinPrimaryKey(call,semanticModel):null),
            unsafeAccessorCollector,
            recordStageExpression,
            captureNamedTerminal:this.state.Target.StandaloneView is not null,
            stageParameterNames:stageParameterNames)) {
            return true;
        }

        // SelectMany selector の内部チェーンを struct にインライン化できる場合は専用パスへ。
        // レジストリ有効のまま試行することで内側チェーンの匿名型を record struct 化し、
        // 結果要素が匿名型なら SelectManyインライン化を試行 内の出口 Select で元の匿名型へ復元する。
        if(methodName=="SelectMany"
            &&SelectManyインライン化を試行(semanticModel,invocation,containingType,ref uniqueNumber,out fragment,out staticMethods,unsafeAccessorCollector)) {
            return true;
        }

        // 匿名型要素チェーン（TResult ファクトリ形）の ToList は要素型名を生成コードに書けないため、
        // Carrier の汎用 ToList へ型推論で委譲する直接実行文として生成する。
        // ソース構築はレジストリ有効のまま行い、内部の匿名型を record struct 置換できるようにする。
        if(methodName=="ToList"
            &&invocation.ArgumentList.Arguments.Count==0
            &&invocation.Expression is MemberAccessExpressionSyntax { Expression: var anonListSourceExpr }
            &&ContainsAnonymousType(method.ReturnType)) {
            var anonListSnapshot = uniqueNumber;
            if(列挙式フラグメント生成(semanticModel,anonListSourceExpr,containingType,ref uniqueNumber,out var anonListSource,out var anonListStatics,unsafeAccessorCollector)
                &&anonListSource.ElementType=="TResult") {
                fragment=new AnonymousExitToList(uniqueNumber++,anonListSource);
                staticMethods=anonListStatics;
                return true;
            }
            uniqueNumber=anonListSnapshot;
        }

        // ここから先は単発オペレーション等で「結果の匿名型がそのまま外へ逃げる」ケースが多い。
        // それらを record struct へ置換すると呼び出し元が期待する匿名型と型が合わなくなるため、
        // フォールバック経路では匿名型置換を抑止し、従来どおり匿名型を維持する。
            if(methodName=="Any") {
                return Any述語フラグメント生成(semanticModel,invocation,containingType,ref uniqueNumber,out fragment,out staticMethods,unsafeAccessorCollector);
            }

            return 登録済みフラグメント生成(semanticModel,invocation,containingType,ref uniqueNumber,out fragment,out staticMethods,unsafeAccessorCollector);
    }

    // 静的呼び出しと、比較子を検索値より先に記述した Contains を引数名に従って束縛する。
    private bool TryBuildSystemEnumerableCall(
        SemanticModel semanticModel,
        InvocationExpressionSyntax invocation,
        IMethodSymbol method,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        out Fragment fragment,
        out string staticMethods,
        List<string>? unsafeAccessorCollector) {
        fragment=null!;
        staticMethods=string.Empty;
        var arguments=invocation.ArgumentList.Arguments;
        var reduced=method.ReducedFrom is not null;
        var offset=reduced?0:1;
        var comparerFirst=method.Name=="Contains"&&arguments.Count==offset+2
            &&arguments[offset].NameColon?.Name.Identifier.ValueText=="comparer";
        if(reduced){
            if(!comparerFirst||!IsSupportedLinqEnumerableMethod(method)){return false;}
        }else if(method.ContainingType.Name!="Enumerable"
            ||method.ContainingNamespace.ToDisplayString()!="System.Linq"
            ||(method.Name switch {
                "Contains" => arguments.Count is not (2 or 3),
                "Reverse" => arguments.Count!=1,
                "ToArray" => !PipelineBuilder.IsStaticToArrayOfPreservedUnion(semanticModel,invocation,method),
                _ => true,
            })){
            return false;
        }
        var definition=method.ReducedFrom??method;
        if(!TryGetInvocationArgumentExpression(definition,invocation,0,out var sourceExpression)){return false;}

        var snapshot=uniqueNumber;
        if(!列挙式フラグメント生成(
                semanticModel,
                sourceExpression,
                containingType,
                ref uniqueNumber,
                out var source,
                out staticMethods,
                unsafeAccessorCollector)) {
            uniqueNumber=snapshot;
            staticMethods=string.Empty;
            return false;
        }

        if(method.Name=="Reverse") {
            fragment=new Reverse(uniqueNumber++,source);
            return true;
        }
        if(method.Name=="ToArray") {
            fragment=new ToArray(uniqueNumber++,source,method.ReturnType.ToDisplayString(完全修飾形式));
            return true;
        }

        var value=RenderExpressionForGeneratedMethod(
            arguments[comparerFirst?offset+1:offset].Expression,
            semanticModel,
            containingType,
            unsafeAccessorCollector);
        if(arguments.Count==offset+1) {
            value=RenderStoredSetKey(source,arguments[offset].Expression,semanticModel,value);
            fragment=new Contains(uniqueNumber++,source,value,"bool");
            return true;
        }

        var comparer=RenderExpressionForGeneratedMethod(
            arguments[comparerFirst?offset:offset+1].Expression,
            semanticModel,
            containingType,
            unsafeAccessorCollector);
        fragment=new Contains_comparer(uniqueNumber++,source,value,comparer,"bool"){ComparerFirst=comparerFirst};
        return true;
    }

    /// <summary>
    /// source.Any(x=>x > 0)
    /// ↓
    /// Where(x=>x > 0) → Any()
    /// </summary>
    private bool Any述語フラグメント生成(SemanticModel semanticModel,InvocationExpressionSyntax invocation,INamedTypeSymbol containingType,ref int uniqueNumber,out Fragment fragment,out string staticMethods,List<string>? unsafeAccessorCollector = null)
       => Any.TryBuildWithPredicate(
            semanticModel,invocation,containingType,ref uniqueNumber,
            out fragment,out staticMethods,unsafeAccessorCollector,
            列挙式フラグメント生成,
            関数式フラグメント生成,
            (name,variant,n,extraArgs) => {
                // ここで構築した Fragment の StructMethod は呼び出し元（Any.TryBuildWithPredicate）が
                // 直後に文字列化するため、他の候補生成経路と同様にここで外側型パラメータを確定させる。
                // 後段の PropagateContainingTypeName 呼び出しでは StructMethod 文字列化に間に合わない。
                Fragment? built = null;
                if(extraArgs.Length==1&&extraArgs[0] is Enumerable sourceFragment
                    &&TryCreateBackendNativeIterateFragment(new OperatorKey(name,variant),n,sourceFragment,null,new object?[] { n }.Concat(extraArgs).ToArray(),out var nativeFragment)) {
                    built=nativeFragment;
                } else if(extraArgs.Length==2&&extraArgs[0] is Enumerable sourceFragmentWithPredicate&&extraArgs[1] is FuncFragment predicateFragment
                    &&TryCreateBackendNativeIterateFragment(new OperatorKey(name,variant),n,sourceFragmentWithPredicate,predicateFragment,new object?[] { n }.Concat(extraArgs).ToArray(),out var nativePredicateFragment)) {
                    built=nativePredicateFragment;
                } else if(OperatorRegistry.TryCreateDirect(name,variant,new DirectFragmentArguments(n,extraArgs),out var directFragment)) {
                    built=directFragment;
                }
                built?.ApplyRenderContext(FragmentRenderContext.ForOuterTypeParameters(this.state.ResolveOuterTypeParameters(containingType)).WithCounterInstrumentation(this.state.Target.CounterInstrumentation));
                return built;
            });

    /// <summary>
    /// source.Method(arg1, arg2, ...)
    /// ↓
    /// Fragment 候補一覧から Method 名に対応する型
    /// 例:
    /// Aggregate_func / Aggregate_seed_func / Aggregate_seed_func_resultSelector
    /// Where_predicate / Where_indexPredicate
    /// Join / GroupJoin
    /// を順に試し、成立したチェーンへ正規化する。
    /// </summary>
    private bool 登録済みフラグメント生成(
        SemanticModel semanticModel,
        InvocationExpressionSyntax invocation,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        out Fragment fragment,
        out string staticMethods,
        List<string>? unsafeAccessorCollector = null) {
        fragment=null!;
        staticMethods=string.Empty;

        if(semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method) {
            return false;
        }

        if(!呼び出しソース式取得(semanticModel,invocation,method,out var sourceExpression,out var argumentStartIndex,out var fragmentMethod)) {
            return false;
        }

        var methodName = (fragmentMethod.ReducedFrom??fragmentMethod).Name;
        if(!OperatorRegistry.TryGetCandidates(methodName,out var candidates)) {
            return false;
        }

        foreach(var candidate in candidates) {
            var snapshot = uniqueNumber;
            if(登録済みフラグメント生成を試行(candidate,semanticModel,invocation,sourceExpression,argumentStartIndex,fragmentMethod,containingType,ref snapshot,out fragment,out staticMethods,unsafeAccessorCollector)) {
                uniqueNumber=snapshot;
                return true;
            }
        }
        return false;
    }

    private bool 呼び出しソース式取得(
        SemanticModel semanticModel,
        InvocationExpressionSyntax invocation,
        IMethodSymbol method,
        out ExpressionSyntax sourceExpression,
        out int argumentStartIndex,
        out IMethodSymbol fragmentMethod) {
        sourceExpression=null!;
        argumentStartIndex=0;
        fragmentMethod=method;

        // 拡張メソッド呼び出しのみを対象とする。
        // 静的呼び出し（SystemEnumerable.Method(source, ...)）は展開せず、
        // 列挙式フラグメント生成 が単独列挙ソースフラグメント生成 にフォールバックして不透明な Root として扱う。
        if(method.ReducedFrom is not null
            &&invocation.Expression is MemberAccessExpressionSyntax { Expression: var receiverExpression }) {
            sourceExpression=括弧除去(receiverExpression);
            return true;
        }

        return false;
    }

    /// <summary>
    /// source.SelectMany(p =&gt; innerChain) の内部チェーンを struct にインライン化する。
    /// <br/>selector が単一引数ラムダで本体が LINQ チェーンにパース可能な場合のみ成功する。
    /// 外側パラメータ名（例: p）を内側 Fragment の GetEnumeratorExpression 内で
    /// outerValue フィールド名に置換し、SelectMany_WithInlinedInner を生成する。
    /// </summary>
    private bool SelectManyインライン化を試行(
        SemanticModel semanticModel,
        InvocationExpressionSyntax invocation,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        out Fragment fragment,
        out string staticMethods,
        List<string>? unsafeAccessorCollector = null) {
        List<string?>? stageInputs=null;
        BuildEnumerableFragmentDelegate buildSequence=列挙式フラグメント生成;
        if(ReferenceEquals(invocation,this.state.LogicalStageRoot)){
            stageInputs=new(2);
            buildSequence=BuildAndRecordSequence;
        }
            if(!SelectManyBase.TryBuildInlined(
                semanticModel,invocation,containingType,ref uniqueNumber,
                out fragment,out staticMethods,unsafeAccessorCollector,
                buildSequence,
                TryGetLambdaExpressionBody,
                GetLambdaParameters)) {
                return false;
            }
        // 結果要素が匿名型でなければ struct インライン化結果をそのまま使う。
        if(semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method
            ||method.TypeArguments.Length==0) {
            return true;
        }
        var resultElementType = method.TypeArguments[method.TypeArguments.Length-1];
        if(!ContainsAnonymousType(resultElementType)) {
            if(stageInputs is {Count:2}&&stageInputs[0] is {} outer&&stageInputs[1] is {} inner){
                this.RecordSelectManyStage(invocation,semanticModel,containingType,method,outer,inner);
            }
            return true;
        }
        // 内側チェーンは record struct 置換で構築済みのため、要素を元の匿名型へ復元する
        // 出口 Select を被せる（トップレベル匿名型 Select と同じ TResult 推論形）。
        var registry = this.state.AnonymousRegistry;
        if(registry is null||fragment is not Enumerable selectManyFragment) {
            // レジストリ無効時は record struct 置換が行われず TryBuildInlined がここまで
            // 来ないはずだが、保険としてフォールバック経路へ委ねる。
            return false;
        }
        var recordTypeName = registry.ResolveClosedName(resultElementType);
        var exitParamName = $"__anonExit{uniqueNumber}";
        var exitBody = registry.ReconstructAnonymousCreation(resultElementType,exitParamName);
        var exitFragment = new AnonymousDelegateFuncFragment(
            $"global::System.Func<{recordTypeName},TResult>",
            $"_anonExitDel{uniqueNumber++}",
            $"({recordTypeName} {exitParamName})=>{exitBody}") {
            ReturnTypeName="TResult",
            ParameterTypeNames=new[] { recordTypeName },
            ParameterNames=new[] { exitParamName },
            CanGenerateMethod=false,
        };
        var exitSelect = new Select_selector(uniqueNumber++,selectManyFragment,exitFragment);
        fragment=exitSelect;
        staticMethods=静的メソッドコード連結(staticMethods,exitSelect.StructMethod);
        return true;

        bool BuildAndRecordSequence(SemanticModel model,ExpressionSyntax expression,INamedTypeSymbol enclosingType,ref int number,
            out Enumerable sequence,out string methods,List<string>? accessors){
            if(!this.BuildStageSequence(model,expression,enclosingType,ref number,out sequence,out methods,accessors,out var stage)){
                return false;
            }
            stageInputs!.Add(stage);
            return true;
        }
    }

    internal bool BuildStageSequence(SemanticModel model,ExpressionSyntax expression,INamedTypeSymbol enclosingType,ref int number,
        out Enumerable sequence,out string methods,List<string>? accessors,out string? stage){
        var previousRoot=this.state.LogicalStageRoot;
        var previousStage=this.state.PipelineStageExpression;
        this.state.LogicalStageRoot=括弧除去(expression);
        this.state.PipelineStageExpression=null;
        stage=null;
        try{
            if(!列挙式フラグメント生成(model,expression,enclosingType,ref number,out sequence,out methods,accessors)){return false;}
            stage=this.state.PipelineStageExpression;
            if(stage is null&&sequence is SourceRootBase&&TryRenderOptimizationStageExpression(expression,model,enclosingType,out var source)){
                stage=source;
            }
            return true;
        }finally{
            this.state.LogicalStageRoot=previousRoot;
            this.state.PipelineStageExpression=previousStage;
        }
    }

    private void RecordSelectManyStage(InvocationExpressionSyntax invocation,SemanticModel model,INamedTypeSymbol containingType,
        IMethodSymbol method,string source,string? normalizedInner=null){
        if(method.TypeArguments.Length is not (2 or 3)||method.TypeArguments.Any(ContainsAnonymousType)
            ||!TryRenderOptimizationStageExpression(invocation,model,containingType,out var rendered)
            ||SyntaxFactory.ParseExpression(rendered) is not InvocationExpressionSyntax stageCall
            ||stageCall.ArgumentList.Arguments.Count!=method.TypeArguments.Length-1){return;}
        var arguments=stageCall.ArgumentList.Arguments;
        if(normalizedInner is not null){
            if(arguments[0].Expression is not LambdaExpressionSyntax lambda){return;}
            arguments=arguments.Replace(arguments[0],arguments[0].WithExpression(lambda.WithBody(SyntaxFactory.ParseExpression(normalizedInner))));
        }
        var types=string.Join(",",method.TypeArguments.Select(type=>type.ToDisplayString(完全修飾形式)));
        this.state.PipelineStageExpression=$"global::System.Linq.Enumerable.SelectMany<{types}>({source}, {arguments})";
    }

    /// <summary>
    /// source.Method(arg1, arg2, ...)
    /// ↓
    /// candidate(番号, sourceFragment, ...)
    /// のコンストラクター形へ引数を並べ替えて、1 本の Fragment チェーンへ正規化する。
    /// 例:
    /// source.Aggregate(seed, func) → Aggregate_seed_func(sourceFragment, seed, funcFragment)
    /// source.Select(selector) → Select(sourceFragment, selectorFragment)
    /// source generator の生成コードを検証する。
    ///   → Join(outerFragment, innerFragment, outerKeyFragment, innerKeyFragment, resultFragment, comparer)
    /// </summary>
    private bool 登録済みフラグメント生成を試行(
        IOperatorDescriptor candidate,
        SemanticModel semanticModel,
        InvocationExpressionSyntax invocation,
        ExpressionSyntax sourceExpression,
        int argumentStartIndex,
        IMethodSymbol method,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        out Fragment fragment,
        out string staticMethods,
        List<string>? unsafeAccessorCollector = null) {
        fragment=null!;
        staticMethods=string.Empty;
        if(!candidate.IsApplicable(method)) {
            return false;
        }

        var captureStageSource=ReferenceEquals(invocation,this.state.LogicalStageRoot)
            &&method.ReducedFrom is {Name:"SelectMany"} definition&&definition.ContainingType.ToDisplayString()=="System.Linq.Enumerable";
        var context = new FragmentFactoryContext(
            semanticModel,
            invocation,
            sourceExpression,
            argumentStartIndex,
            method,
            containingType,
            uniqueNumber,
            unsafeAccessorCollector,
            null,
            this,captureStageSource);
        if(!candidate.TryCreate(context,out fragment)) {
            return false;
        }

        if(fragment is Join join&&this.CompareStandalonePrimaryKeyJoin){
            join.取り込み表の主キー探索を使う(this.ProveStandaloneJoinPrimaryKey(invocation,semanticModel));
        }
        if(fragment is SelectManyBase selectMany){
            selectMany.InnerWhere=context.SelectManyInnerWhere;
            if(context.StageSource is {} stage){
                this.RecordSelectManyStage(invocation,semanticModel,containingType,method,stage);
            }
        }
        context.ApplyRenderContext(fragment);
        staticMethods=静的メソッドコード連結(context.StaticMethods,fragment.StructMethod);
        uniqueNumber=context.UniqueNumber;
        return true;
    }
    internal static bool TryCreateBackendNativeIterateFragment(
        OperatorKey key,
        int number,
        Enumerable source,
        FuncFragment? predicate,
        IReadOnlyList<object?> constructorArguments,
        out Fragment fragment) {
        fragment=null!;
        if(!OperatorRegistry.TryGetProviderNativeProfile(key,out var profile)
            ||(profile.PredicateBinding!=ProviderNativePredicateBinding.None&&predicate is null)) {
            return false;
        }

        var root = source;
        var stages = new List<PipelineStage>();
        var currentElementType = source.ElementType;
        if(source is PipelineEnumerable existingPipeline) {
            root=existingPipeline.Source;
            stages.AddRange(existingPipeline.Stages);
            currentElementType=existingPipeline.ElementType;
        }

        var terminalPredicate = profile.PredicateBinding==ProviderNativePredicateBinding.Terminal ? predicate : null;
        if(predicate is not null) {
            switch(profile.PredicateBinding) {
                case ProviderNativePredicateBinding.Select:
                    stages.Add(new PipelineStage(PipelineStageKind.Select,predicate,null,currentElementType,predicate.ReturnTypeName));
                    currentElementType=predicate.ReturnTypeName;
                    break;
                case ProviderNativePredicateBinding.Filter:
                    stages.Add(new PipelineStage(PipelineStageKind.Where,predicate,null,currentElementType,currentElementType));
                    break;
            }
        }

        var containsValue = profile.ContainsValueIndex>=0&&constructorArguments.Count>profile.ContainsValueIndex
            ? constructorArguments[profile.ContainsValueIndex] as string
            : null;
        var containsComparer = profile.ContainsComparerIndex>=0&&constructorArguments.Count>profile.ContainsComparerIndex
            ? constructorArguments[profile.ContainsComparerIndex] as string
            : null;
        var pipeline = new PipelineEnumerable(number,root,stages,currentElementType);
        if(profile.PipelineTerminalKind is { } pipelineKind) {
            var funcs = profile.UsesTerminalFunctions ? constructorArguments.OfType<FuncFragment>().ToArray() : Array.Empty<FuncFragment>();
            var terminalFunc1 = funcs.Length>0 ? funcs[0] : null;
            var terminalFunc2 = funcs.Length>1 ? funcs[1] : null;
            var terminalComparer = profile.UsesTrailingComparer&&constructorArguments.Count>=2
                ? constructorArguments[constructorArguments.Count-2] as string
                : null;
            if(ProviderIterateTerminal.TryCreate(number,pipeline,pipelineKind,terminalFunc1,terminalFunc2,terminalComparer,out var materializeTerminal)) {
                fragment=materializeTerminal;
                return true;
            }
            return false;
        }
        if(profile.UsesNativeLookup
            &&profile.TerminalKind==ProviderIterateTerminalKind.Contains
            &&stages.All(stage => stage.Kind==PipelineStageKind.AsEnumerable)
            &&containsComparer is null
            &&containsValue is not null
            &&root is ProviderNativeRootBase nativeRoot
            &&nativeRoot.NativeContainsExpression(containsValue) is { } lookupExpression) {
            fragment=new ProviderNativeLookupTerminal(number,lookupExpression);
            return true;
        }
        if(ProviderIterateTerminal.TryCreate(number,pipeline,profile.TerminalKind,terminalPredicate,containsValue,containsComparer,out var providerTerminal)) {
            fragment=providerTerminal;
            return true;
        }

        return false;
    }
    internal bool 関数フラグメントが利用可能か(FuncFragment funcFragment) {
        if(funcFragment.CanGenerateMethod) {
            return true;
        }

        // キャプチャ付きラムダ/delegate 式は struct closure として primary constructor に閉じ込め、
        // source generator の生成コードを検証する。
        if(funcFragment is LambdaFunc) {
            return true;
        }

        // try-catch を含む複数文ブロック本体は BlockFunc で表現し、FuncAssign で文として展開する。
        // BlockFunc.RequiresStatementInlining = true のため FuncAssign 側が RenderInlineAssign を使う。
        if(funcFragment is BlockFunc) {
            return true;
        }

        if(funcFragment.CanInvokeAsDelegate) {
            return true;
        }

        return false;
    }

    /// <summary>
    /// source.Select(...).Where(...)
    /// ↓
    /// Select(...) → Where(...)
    /// のように、入れ子の LINQ 呼び出しなら再帰的に Fragment チェーンへほどく。
    /// LINQ 呼び出しでなければ Root(sourceExpression) として扱う。
    /// </summary>
    internal bool 列挙式フラグメント生成(SemanticModel semanticModel,ExpressionSyntax expression,INamedTypeSymbol containingType,ref int uniqueNumber,out Enumerable fragment,out string staticMethods,List<string>? unsafeAccessorCollector = null) {
        if(!this.BuildEnumerableCore(semanticModel,expression,containingType,ref uniqueNumber,out fragment,out staticMethods,unsafeAccessorCollector)){
            return false;
        }else if(KeyNormalization.PlanSequence(expression,semanticModel) is KeyStep.Whole key){
            // ExceptBy と IntersectBy の第2引数は、結果に出ないキーの列。読むときに1つずつそろえる。
            fragment=new Select_selector(uniqueNumber++,fragment,new LambdaFunc{
                ReturnTypeName=fragment.ElementType,
                ParameterTypeNames=[fragment.ElementType],
                ParameterNames=["__key"],
                CanInlineAssign=true,
                InlineBody=key.Wrap("__key"),
            });
            fragment.ApplyRenderContext(FragmentRenderContext.ForOuterTypeParameters(this.state.ResolveOuterTypeParameters(containingType)).WithCounterInstrumentation(this.state.Target.CounterInstrumentation));
            return true;
        }else{
            return true;
        }
    }

    private bool BuildEnumerableCore(SemanticModel semanticModel,ExpressionSyntax expression,INamedTypeSymbol containingType,ref int uniqueNumber,out Enumerable fragment,out string staticMethods,List<string>? unsafeAccessorCollector) {
        expression=括弧除去(expression);
        var outerTypeParameters=this.state.ResolveOuterTypeParameters(containingType);
        if(expression is InvocationExpressionSyntax invocation
            &&呼び出し式からフラグメント生成(semanticModel,invocation,containingType,ref uniqueNumber,out var nestedFragment,out staticMethods,unsafeAccessorCollector)
            &&nestedFragment is Enumerable enumerableFragment) {
            enumerableFragment.ApplyRenderContext(FragmentRenderContext.ForOuterTypeParameters(outerTypeParameters).WithCounterInstrumentation(this.state.Target.CounterInstrumentation));
            fragment=enumerableFragment;
            return true;
        }

        var built=単独列挙ソースフラグメント生成(semanticModel,expression,containingType,ref uniqueNumber,out fragment,out staticMethods,unsafeAccessorCollector);
        if(built) {
            fragment.ApplyRenderContext(FragmentRenderContext.ForOuterTypeParameters(outerTypeParameters).WithCounterInstrumentation(this.state.Target.CounterInstrumentation));
        }
        return built;
    }

    /// <summary>
    /// 式を包む <see cref="Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedExpressionSyntax"/> を再帰的に剥がし、内側の式を返す。
    /// Fragment 生成の前処理として呼ぶことで、<c>(source.Where(…))</c> のような余分な括弧を無視できる。
    /// </summary>
    private ExpressionSyntax 括弧除去(ExpressionSyntax expression) {
        while(expression is ParenthesizedExpressionSyntax parenthesized) {
            expression=parenthesized.Expression;
        }

        return expression;
    }

    /// <summary>
    /// Source() / Second() / rows
    /// ↓
    /// Root(sourceExpression)
    /// として、メソッドチェーンの起点になる列挙ソースへ正規化する。
    /// </summary>
    private bool 単独列挙ソースフラグメント生成(SemanticModel semanticModel,ExpressionSyntax expression,INamedTypeSymbol containingType,ref int uniqueNumber,out Enumerable fragment,out string staticMethods,List<string>? unsafeAccessorCollector = null) {
        staticMethods=string.Empty;
        if(TryBuildKnownEnumerableRoot(semanticModel,expression,containingType,ref uniqueNumber,out fragment,unsafeAccessorCollector)) {
            return true;
        }
        var typeInfo = semanticModel.GetTypeInfo(expression);
        var expressionType = typeInfo.Type??typeInfo.ConvertedType;
        if(!列挙要素型取得(expressionType,out var elementType,out var useEnumerableInterface)) {
            if(IsNonGenericIEnumerableType(expressionType)) {
                fragment=new NonGenericRoot(
                    uniqueNumber++,
                    RenderExpressionForGeneratedMethod(expression,semanticModel,containingType,unsafeAccessorCollector)) {
                    SourceContainsNoHoist=EvaluationMarkAnalysis.ContainsNoHoist(expression,semanticModel),
                };
                return true;
            }

            fragment=null!;
            return false;
        }

        // 具象型エニュメレータ名を取得する。具象 GetEnumerator() が値型を返す場合はその型名を使い、
        // インターフェース経由の場合は IEnumerator<T> 扱いに切り替える。
        var elementTypeName = elementType.ToDisplayString(完全修飾形式);
        var (concreteEnumeratorTypeName,isDuckTyping)=具象エニュメレータ型名取得(expressionType,elementType,useEnumerableInterface);
        var enumeratorTypeName = concreteEnumeratorTypeName
            ??$"global::System.Collections.Generic.IEnumerator<{elementTypeName}>";
        // 具象型が取れなかった場合はインターフェース IEnumerator<T> になるため struct 制約なし扱いにする。
        var effectiveUseEnumerableInterface = useEnumerableInterface||concreteEnumeratorTypeName is null;

        var _srcExpr = RenderExpressionForGeneratedMethod(expression,semanticModel,containingType,unsafeAccessorCollector);
        ResolveDatabaseTableSource(expression,semanticModel,ref expressionType,ref _srcExpr);
        var _num = uniqueNumber++;
        var 列挙計画=EnumeratedSourcePlan.Capture(expression,semanticModel);
        if(列挙計画 is not null){_srcExpr="("+EnumeratedSourcePlan.Marker(_num)+_srcExpr+")";}
        fragment=CreateSourceRoot(
            expressionType,
            _num,
            _srcExpr,
            elementTypeName,
            enumeratorTypeName,
            concreteEnumeratorTypeName,
            isDuckTyping,
            effectiveUseEnumerableInterface);
        if(fragment is SourceRootBase root){
            root.EnumeratedPlan=列挙計画;
        }
        fragment.SourceContainsNoHoist=EvaluationMarkAnalysis.ContainsNoHoist(expression,semanticModel);
        if(fragment is TransactionRowsRoot transactionRows){transactionRows.DeclaredJoinKey=FindDeclaredJoinKey(expression,semanticModel);}
        return true;
    }

    private bool TryHoistInvariantSubexpressions(
        ExpressionSyntax body,
        IReadOnlyCollection<string> parameterNames,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        out IReadOnlyDictionary<string,string>? renderReplacementMap,
        out HoistedLocal[] hoistedLocals,
        out string[] unsafeAccessorCodes,
        out IReadOnlyCollection<ExpressionSyntax> hoistedExpressions) {
        renderReplacementMap=null;
        hoistedLocals=Array.Empty<HoistedLocal>();
        unsafeAccessorCodes=Array.Empty<string>();
        hoistedExpressions=Array.Empty<ExpressionSyntax>();

        // 書込み先や、その書込みから読み戻す式を一時変数で置き換えない。
        if(body.DescendantNodesAndSelf(descendIntoChildren:node=>!IsNestedFunctionBoundary(node)).Any(static node=>
            node is AssignmentExpressionSyntax {Parent:not InitializerExpressionSyntax}
            ||node.IsKind(SyntaxKind.PreIncrementExpression)||node.IsKind(SyntaxKind.PreDecrementExpression)
            ||node.IsKind(SyntaxKind.PostIncrementExpression)||node.IsKind(SyntaxKind.PostDecrementExpression)
            ||node is ArgumentSyntax argument&&argument.RefKindKeyword.Kind() is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword)){
            return false;
        }

        var parameterSet = new HashSet<string>(parameterNames,StringComparer.Ordinal);
        var stableReferences=new Dictionary<ISymbol,bool>(SymbolEqualityComparer.Default);
        bool IsStableReference(ISymbol symbol){
            if(!stableReferences.TryGetValue(symbol,out var stable)){
                stable=IsStableInvariantReference(symbol,body,semanticModel);
                stableReferences.Add(symbol,stable);
            }
            return stable;
        }
        var expressions=body.DescendantNodesAndSelf(descendIntoChildren: node=>!IsNestedFunctionBoundary(node))
            .OfType<ExpressionSyntax>().ToArray();
        // 描画は式の文字列で置換する。同じ表記の保護対象も変えてしまう場合は置換しない。
        var protectedTexts=new HashSet<string>(StringComparer.Ordinal);
        foreach(var mark in expressions.OfType<MemberAccessExpressionSyntax>()
            .Where(expression=>EvaluationMarkAnalysis.IsNoHoistAccess(expression,semanticModel))){
            protectedTexts.UnionWith(mark.Expression.DescendantNodesAndSelf().OfType<ExpressionSyntax>()
                .Select(expression=>expression.ToString()));
        }
        var candidates = expressions
            .Where(expr => !ReferenceEquals(expr,body)||LambdaExpressionReuse.IsReusableMember(semanticModel.GetOperation(expr)))
            .Where(expr => IsMeaningfulHoistCandidate(expr,semanticModel))
            .Where(expr => !ContainsDisallowedHoistNode(expr))
            .Where(expr => !EvaluationMarkAnalysis.ContainsNoHoist(expr,semanticModel))
            .Where(expr => !IsInsideNoHoistAccess(expr,semanticModel))
            .Where(expr => !protectedTexts.Contains(expr.ToString()))
            .Where(expr => !ReferencesAnyLambdaParameter(expr,parameterSet,semanticModel))
            .Where(expr => IsSafeInvariantOperation(semanticModel.GetOperation(expr),IsStableReference))
            .Select(expr => (Expression: expr,Type: semanticModel.GetTypeInfo(expr).ConvertedType??semanticModel.GetTypeInfo(expr).Type))
            .Where(pair => IsUsableHoistedType(pair.Type))
            .ToArray();
        if(candidates.Length==0) {
            return false;
        }

        var selected = new List<(ExpressionSyntax Expression,ITypeSymbol Type)>();
        foreach(var candidate in candidates
            .OrderByDescending(pair => pair.Expression.Span.Length)
            .ThenBy(pair => pair.Expression.SpanStart)) {
            if(selected.Any(existing => SpansOverlap(existing.Expression.Span,candidate.Expression.Span))) {
                continue;
            }
            selected.Add((candidate.Expression,candidate.Type!));
        }
        if(selected.Count==0) {
            return false;
        }

        selected=selected.OrderBy(pair => pair.Expression.SpanStart).ToList();
        var replacements = new Dictionary<string,string>(StringComparer.Ordinal);
        var locals = new List<HoistedLocal>(selected.Count);
        var accessorCodes = new List<string>();
        var traceHoists=this.state.Configuration.EmitOptimizationStages||this.state.Target.StandaloneView is not null;
        SyntaxNode? originalMethod=null;
        if(traceHoists){
            originalMethod=(this.state.Target.StandaloneView??this.state.Target.Method).DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
        }
        foreach(var (expression,type) in selected) {
            var expressionKey = expression.ToString();
            if(replacements.ContainsKey(expressionKey)) {
                continue;
            }
            // 名前の割り当て役があるとき(メソッドの生成の間)は、式に合った自然な名前。ないとき(識別子を集めていない経路)は従来の機械的な名前。
            var name = GeneratedNames.Current is { } generatedNames
                ? generatedNames.Allocate(HoistedNameFor(expression))
                : $"__hoist{uniqueNumber}";
            uniqueNumber++;
            var expressionAccessorCodes = new List<string>();
            var expressionText = RenderExpressionForGeneratedMethod(expression,semanticModel,containingType,expressionAccessorCodes);
            var typeName=type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var deferred=semanticModel.GetOperation(expression)!.DescendantsAndSelf()
                .Any(operation=>operation is IInvocationOperation or IPropertyReferenceOperation);
            var localType=deferred?$"global::System.Lazy<{typeName}>":typeName;
            var initializer=deferred?$"new {localType}(()=>unchecked({expressionText}))":$"unchecked({expressionText})";
            var local=new HoistedLocal(
                name,
                localType,
                initializer,
                expressionText,
                deferred);
            if(traceHoists){
                string? sourceFile=null;
                int? sourceLine=null,sourceColumn=null;
                var original=FindInlinedHoistSource(expression,this.state.Target.SemanticModel.Compilation);
                if(original is null&&originalMethod?.SyntaxTree==expression.SyntaxTree&&originalMethod.Span.Contains(expression.Span)){
                    original=expression;
                }
                if(original is null&&originalMethod is not null){
                    var matches=originalMethod.DescendantNodes().OfType<ExpressionSyntax>()
                        .Where(item=>item.Ancestors().Any(node=>node is LambdaExpressionSyntax)&&item.IsEquivalentTo(expression))
                        .Take(2).ToArray();
                    if(matches.Length==1){original=matches[0];}
                }
                if(original is not null){
                    var start=original.GetLocation().GetLineSpan().StartLinePosition;
                    sourceFile=System.IO.Path.GetFileName(original.SyntaxTree.FilePath);
                    sourceLine=start.Line+1;
                    sourceColumn=start.Character+1;
                }
                var marker=FormattableString.Invariant($"{ExecutionPlanHoist.MarkerPrefix}{expression.SpanStart}:{name}");
                local=local with{Trace=new(marker,original?.ToString()??expressionKey,name,deferred,sourceFile,sourceLine,sourceColumn)};
            }
            locals.Add(local);
            replacements.Add(expressionKey,local.ValueExpression);
            accessorCodes.AddRange(expressionAccessorCodes);
        }

        if(locals.Count==0) {
            return false;
        }
        renderReplacementMap=replacements;
        hoistedLocals=locals.ToArray();
        unsafeAccessorCodes=accessorCodes.ToArray();
        hoistedExpressions=selected.Select(pair => pair.Expression).ToArray();
        return true;
    }

    private static ExpressionSyntax? FindInlinedHoistSource(ExpressionSyntax expression,Compilation compilation){
        var locations=PlanSourceLocation.Read(expression,ExecutionPlanHoist.SourceAnnotationKind).Distinct().Take(2).ToArray();
        if(locations.Length!=1){return null;}
        var location=locations[0];
        var trees=compilation.SyntaxTrees.Where(tree=>tree.FilePath==location.Path).Take(2).ToArray();
        if(trees.Length!=1||location.Start<0||location.Length<=0){return null;}
        var root=trees[0].GetRoot();
        if(location.Start>root.FullSpan.End-location.Length){return null;}
        var span=new Microsoft.CodeAnalysis.Text.TextSpan(location.Start,location.Length);
        return root.FindNode(span,getInnermostNodeForTie:true) is ExpressionSyntax original&&original.Span==span?original:null;
    }

    // parameter非参照だけでは、空入力や短絡の前へ評価を移してよいとは限らない。
    // 関数や getter の値は最初の参照時に確定するため、元の分岐を保てる。
    private static bool IsSafeInvariantOperation(IOperation? operation,Func<ISymbol,bool> isStableReference){
        if(LambdaExpressionReuse.IsReusableMember(operation)){
            return operation!.DescendantsAndSelf().All(child=>child switch{
                ILocalReferenceOperation local=>isStableReference(local.Local),
                IParameterReferenceOperation parameter=>isStableReference(parameter.Parameter),
                IPropertyReferenceOperation property when IsAutoProperty(property.Property)=>false,
                _=>true,
            });
        }
        if(operation is null||!IsPrimitiveInvariantType(operation.Type)){
            return false;
        }
        if(operation.ConstantValue.HasValue){
            return true;
        }
        return operation switch{
            ILocalReferenceOperation local=>isStableReference(local.Local),
            IParameterReferenceOperation parameter=>isStableReference(parameter.Parameter),
            IDefaultValueOperation=>true,
            IParenthesizedOperation parenthesized=>IsSafeInvariantOperation(parenthesized.Operand,isStableReference),
            IUnaryOperation unary=>!unary.IsChecked&&unary.OperatorMethod is null
                &&IsSafeInvariantOperation(unary.Operand,isStableReference),
            IBinaryOperation binary=>!binary.IsChecked&&binary.OperatorMethod is null
                &&binary.OperatorKind is not (BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder)
                &&IsSafeInvariantOperation(binary.LeftOperand,isStableReference)
                &&IsSafeInvariantOperation(binary.RightOperand,isStableReference),
            IConversionOperation conversion=>!conversion.IsChecked&&!conversion.IsTryCast&&conversion.OperatorMethod is null
                &&!conversion.Conversion.IsUserDefined&&IsSafeInvariantOperation(conversion.Operand,isStableReference),
            IConditionalOperation conditional=>!conditional.IsRef&&IsSafeInvariantOperation(conditional.Condition,isStableReference)
                &&IsSafeInvariantOperation(conditional.WhenTrue,isStableReference)
                &&IsSafeInvariantOperation(conditional.WhenFalse,isStableReference),
            _=>false,
        };
    }

    // インライン化しやすい自動 getter に遅延キャッシュを足すと、値の読取りより高くつく。
    private static bool IsAutoProperty(IPropertySymbol property)=>
        !property.IsVirtual&&!property.IsOverride&&!property.IsAbstract&&(
            property.GetMethod?.IsImplicitlyDeclared==true||
            property.DeclaringSyntaxReferences.Any(reference=>{
                var declaration=reference.GetSyntax();
                return declaration is ParameterSyntax||declaration is PropertyDeclarationSyntax{AccessorList:{} accessors}
                    &&accessors.Accessors.Any(accessor=>accessor.IsKind(SyntaxKind.GetAccessorDeclaration)&&
                        accessor.Body is null&&accessor.ExpressionBody is null);
            }));

    private static bool IsPrimitiveInvariantType(ITypeSymbol? type)=>type?.SpecialType is
        SpecialType.System_Boolean or SpecialType.System_Char
        or SpecialType.System_SByte or SpecialType.System_Byte
        or SpecialType.System_Int16 or SpecialType.System_UInt16
        or SpecialType.System_Int32 or SpecialType.System_UInt32
        or SpecialType.System_Int64 or SpecialType.System_UInt64
        or SpecialType.System_IntPtr or SpecialType.System_UIntPtr
        or SpecialType.System_Single or SpecialType.System_Double;

    private static bool IsStableInvariantReference(ISymbol symbol,ExpressionSyntax expression,SemanticModel semanticModel){
        if(symbol is IParameterSymbol parameter){
            if(parameter.RefKind!=RefKind.None){return false;}
        }else if(symbol is ILocalSymbol local){
            if(local.RefKind!=RefKind.None||!local.DeclaringSyntaxReferences.All(reference=>reference.GetSyntax() is VariableDeclaratorSyntax{Initializer:not null})){
                return false;
            }
        }else{
            return false;
        }
        return !IsWrittenInOuterScope(symbol,expression,semanticModel);
    }

    /// <summary><paramref name="lambda"/> を渡した問い合わせがその式の中で列挙し終わり、その間に <paramref name="symbol"/> へ書く所が無いか。</summary>
    private static bool IsSettledDuringQuery(ISymbol symbol,LambdaExpressionSyntax lambda,SemanticModel semanticModel){
        InvocationExpressionSyntax? query=null;
        for(SyntaxNode? node=lambda;node is not null;node=node.Parent){
            if(node is InvocationExpressionSyntax invocation){
                if(semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol{ContainingType:{Name:"Enumerable"} type}||type.ContainingNamespace.ToDisplayString()!="System.Linq"){
                    break;
                }else{
                    query=invocation;
                }
            }else if(node!=lambda&&node is not (ArgumentSyntax or ArgumentListSyntax or MemberAccessExpressionSyntax or ParenthesizedExpressionSyntax)){
                break;
            }else{
            }
        }
        if(query is null||semanticModel.GetTypeInfo(query).Type is not{} result||result.TypeKind==TypeKind.Interface&&result.Name is "IEnumerable" or "IOrderedEnumerable"){
            return false;
        }else{
        }
        // 別のラムダや局所関数の中の書き込みは、列挙の途中で動くことがある。
        return !WritesInOuterScope(symbol,lambda,semanticModel).Any(write=>query.Span.Contains(write.Span)
            ||write.Ancestors().Any(node=>node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax&&!node.Span.Contains(lambda.Span)));
    }

    private static bool IsWrittenInOuterScope(ISymbol symbol,ExpressionSyntax expression,SemanticModel semanticModel)=>
        WritesInOuterScope(symbol,expression,semanticModel).Any();

    private static IEnumerable<SyntaxNode> WritesInOuterScope(ISymbol symbol,ExpressionSyntax expression,SemanticModel semanticModel){
        var scope=expression.Ancestors().LastOrDefault(node=>node is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax);
        if(scope is null){yield return expression;yield break;}
        foreach(var identifier in scope.DescendantNodes().OfType<IdentifierNameSyntax>()){
            if(!SymbolEqualityComparer.Default.Equals(semanticModel.GetSymbolInfo(identifier).Symbol,symbol)){continue;}
            foreach(var ancestor in identifier.Ancestors().TakeWhile(node=>node!=scope)){
                if(ancestor is AssignmentExpressionSyntax assignment&&assignment.Left.Span.Contains(identifier.Span)
                    ||ancestor is ArgumentSyntax argument&&!argument.RefKindKeyword.IsKind(SyntaxKind.None)
                    ||ancestor is RefExpressionSyntax
                    ||ancestor is PrefixUnaryExpressionSyntax prefix&&prefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression or SyntaxKind.AddressOfExpression
                    ||ancestor is PostfixUnaryExpressionSyntax postfix&&postfix.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression){
                    yield return identifier;break;
                }
            }
        }
    }

    // 巻き上げた値の名前。式が名前(識別子・メンバー・呼び出し)ならその最後の名前、それ以外は invariant。
    // 例: this.rate → rate、Compute(x) → compute、x*x → invariant。
    private static string HoistedNameFor(ExpressionSyntax expression) {
        var text = expression switch {
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            MemberAccessExpressionSyntax memberAccess => memberAccess.Name.Identifier.ValueText,
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax memberAccess } => memberAccess.Name.Identifier.ValueText,
            InvocationExpressionSyntax { Expression: IdentifierNameSyntax identifier } => identifier.Identifier.ValueText,
            _ => string.Empty,
        };
        if(text.Length==0||!char.IsLetter(text[0])) {
            return "invariant";
        }
        return char.ToLowerInvariant(text[0])+text.Substring(1);
    }

    private bool IsNestedFunctionBoundary(SyntaxNode node) =>
        node is AnonymousFunctionExpressionSyntax
            or LocalFunctionStatementSyntax;

    private bool IsInsideNoHoistAccess(ExpressionSyntax expression,SemanticModel semanticModel) =>
        expression.Ancestors()
            .OfType<MemberAccessExpressionSyntax>()
            .Any(memberAccess => EvaluationMarkAnalysis.IsNoHoistAccess(memberAccess,semanticModel));

    private bool IsMeaningfulHoistCandidate(ExpressionSyntax expression,SemanticModel semanticModel) {
        if(IsInitializerAssignmentTarget(expression)){
            return false;
        }
        if(expression.Parent is InvocationExpressionSyntax invocation
            &&ReferenceEquals(invocation.Expression,expression)) {
            return false;
        }
        if(expression is MemberBindingExpressionSyntax) {
            return false;
        }
        // 型名(new global::A.B.C(...) の C、キャスト・default・typeof の型など)は値ではないので巻き上げない。
        // 完全修飾名(QualifiedName / AliasQualifiedName)は MemberAccess ではないため、下の判定をすり抜けて
        // 「型を値として巻き上げた __hoistN」になり、new this.__hoistN(...) というコンパイルできないコードを出していた(2026-10-22)。
        if(expression is TypeSyntax) {
            var typeSymbolInfo = semanticModel.GetSymbolInfo(expression);
            if(typeSymbolInfo.Symbol is INamespaceOrTypeSymbol
                ||typeSymbolInfo.CandidateSymbols.Any(symbol => symbol is INamespaceOrTypeSymbol)) {
                return false;
            }
        }
        // 代入の左辺(オブジェクト初期化子・with 式の { Price = ... } のメンバー名など)は値ではなく書き込み先なので巻き上げない。
        // 巻き上げると with{this.__hoistN=...} のようなコンパイルできないコードになる(2026-10-22)。
        if(expression is IdentifierNameSyntax
            &&expression.Parent is AssignmentExpressionSyntax assignment
            &&ReferenceEquals(assignment.Left,expression)) {
            return false;
        }
        if(expression is SimpleNameSyntax simpleName
            &&((simpleName.Parent is MemberAccessExpressionSyntax memberAccess&&ReferenceEquals(memberAccess.Name,simpleName))
                ||(simpleName.Parent is MemberBindingExpressionSyntax memberBinding&&ReferenceEquals(memberBinding.Name,simpleName)))) {
            return false;
        }
        if(IsPredefinedTypeAlias(expression.ToString())) {
            return false;
        }
        var symbolInfo = semanticModel.GetSymbolInfo(expression);
        if(expression is MemberAccessExpressionSyntax
            &&(symbolInfo.Symbol is INamespaceOrTypeSymbol or IMethodSymbol
                ||symbolInfo.CandidateSymbols.Any(symbol => symbol is INamespaceOrTypeSymbol or IMethodSymbol))) {
            return false;
        }
        if(expression is LiteralExpressionSyntax
            or ParenthesizedExpressionSyntax
            or ThisExpressionSyntax
            or BaseExpressionSyntax) {
            return false;
        }
        // -2 のような定数式(単項マイナス+リテラルなど)は巻き上げても得が無い。しかも Range の述語の閉形式などは、比較の相手を
        // 巻き上げ前の式として読み直すので、定義していない __hoistN を参照する不正なコードになる(CS0103)。
        if(semanticModel.GetConstantValue(expression).HasValue||IsConstantLiteralExpression(expression)) {
            return false;
        }
        if(expression is IdentifierNameSyntax identifier) {
            if(symbolInfo.Symbol is INamespaceOrTypeSymbol or IMethodSymbol
                ||symbolInfo.CandidateSymbols.Any(symbol => symbol is INamespaceOrTypeSymbol or IMethodSymbol)) {
                return false;
            }
            return symbolInfo.Symbol is IFieldSymbol or IPropertySymbol;
        }
        return true;
    }

    // リテラル(符号つき・括弧つきを含む)は、ユーザー定義の暗黙変換(int から Int256 など)で型が変わっても定数のまま。
    // 変換後の式は GetConstantValue が値を持たないので、リテラルの形で見分ける。巻き上げると、述語を別の場所へ展開する描画で
    // 巻き上げた変数の宣言が届かず CS0103 になることがある(2026-10-22)。
    private static bool IsConstantLiteralExpression(ExpressionSyntax expression) =>
        expression switch {
            LiteralExpressionSyntax => true,
            ParenthesizedExpressionSyntax parenthesized => IsConstantLiteralExpression(parenthesized.Expression),
            PrefixUnaryExpressionSyntax prefix when prefix.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.UnaryMinusExpression)
                || prefix.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.UnaryPlusExpression) => IsConstantLiteralExpression(prefix.Operand),
            _ => false,
        };

    private bool IsPredefinedTypeAlias(string text) =>
        text is "bool"
            or "byte"
            or "sbyte"
            or "short"
            or "ushort"
            or "int"
            or "uint"
            or "long"
            or "ulong"
            or "double"
            or "float"
            or "decimal"
            or "string"
            or "char"
            or "object";

    private bool ContainsDisallowedHoistNode(ExpressionSyntax expression) =>
        expression.DescendantNodesAndSelf(descendIntoChildren: node => !IsNestedFunctionBoundary(node))
            .Any(node => node is AssignmentExpressionSyntax
                or AwaitExpressionSyntax
                or ThrowExpressionSyntax
                or AnonymousFunctionExpressionSyntax
                or QueryExpressionSyntax
                or DeclarationExpressionSyntax
                or PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.PreIncrementExpression or (int)SyntaxKind.PreDecrementExpression }
                or PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.PostIncrementExpression or (int)SyntaxKind.PostDecrementExpression });

    private bool ReferencesAnyLambdaParameter(
        ExpressionSyntax expression,
        HashSet<string> parameterNames,
        SemanticModel semanticModel) =>
        expression.DescendantNodesAndSelf(descendIntoChildren: node => !IsNestedFunctionBoundary(node))
            .OfType<IdentifierNameSyntax>()
            .Any(identifier => semanticModel.GetSymbolInfo(identifier).Symbol is IParameterSymbol parameter
                &&parameterNames.Contains(parameter.Name));

    private bool IsUsableHoistedType(ITypeSymbol? type) =>
        type is not null
        &&type.SpecialType!=SpecialType.System_Void
        &&type is not IErrorTypeSymbol
        &&!ContainsAnonymousType(type);

    private bool SpansOverlap(TextSpan left,TextSpan right) =>
        left.Start<right.End&&right.Start<left.End;

    private bool SymbolReferencedOutsideHoistedExpressions(
        ISymbol symbol,
        ExpressionSyntax body,
        IReadOnlyCollection<ExpressionSyntax> hoistedExpressions,
        SemanticModel semanticModel) {
        if(hoistedExpressions.Count==0) {
            return true;
        }
        if(symbol is IParameterSymbol { Name: "this" }) {
            return UsesThisOutsideHoistedExpressions(body,hoistedExpressions,semanticModel);
        }
        // 入れ子のラムダの中での参照も数える(外側のラムダの引数・取り込み変数を、内側のラムダだけが使う形がある。
        // 数えないと、構造体のフィールドへ取り込まれず、生成コードで名前が見つからない CS0103 になる)。
        foreach(var identifier in body.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()) {
            if(IsInsideHoistedExpression(identifier,hoistedExpressions)) {
                continue;
            }
            if(SymbolEqualityComparer.Default.Equals(semanticModel.GetSymbolInfo(identifier).Symbol,symbol)) {
                return true;
            }
        }
        return false;
    }

    private bool UsesThisOutsideHoistedExpressions(
        ExpressionSyntax body,
        IReadOnlyCollection<ExpressionSyntax> hoistedExpressions,
        SemanticModel semanticModel) {
        foreach(var node in body.DescendantNodesAndSelf()) {
            if(IsInsideHoistedExpression(node,hoistedExpressions)) {
                continue;
            }
            if(node is ThisExpressionSyntax or BaseExpressionSyntax) {
                return true;
            }
            if(node is IdentifierNameSyntax identifier
                &&semanticModel.GetSymbolInfo(identifier).Symbol is ISymbol identifierSymbol
                &&IsInstanceMember(identifierSymbol)) {
                return true;
            }
            if(node is MemberAccessExpressionSyntax memberAccess
                &&semanticModel.GetSymbolInfo(memberAccess).Symbol is ISymbol memberSymbol
                &&IsInstanceMember(memberSymbol)) {
                return true;
            }
        }
        return false;
    }

    private bool IsInstanceMember(ISymbol symbol) =>
        symbol switch {
            IFieldSymbol field => !field.IsStatic,
            IPropertySymbol property => !property.IsStatic,
            IMethodSymbol method => !method.IsStatic,
            IEventSymbol @event => !@event.IsStatic,
            _ => false
        };

    private bool IsInsideHoistedExpression(SyntaxNode node,IReadOnlyCollection<ExpressionSyntax> hoistedExpressions) =>
        hoistedExpressions.Any(expression =>
            node.SpanStart>=expression.SpanStart
            &&node.Span.End<=expression.Span.End);

    /// <summary>
    /// ソース型の public な非明示的実装 <c>GetEnumerator()</c> を探し、具象エニュメレータ型名と
    /// duck-typing フラグを返す。
    /// source generator の生成コードを検証する。
    /// <br/><c>isDuckTyping=true</c>: エニュメレータが <c>IEnumerator&lt;T&gt;</c> を実装しない
    /// duck-typing struct（例: <c>ImmutableArray&lt;T&gt;.Enumerator</c>）。
    /// この場合 struct 制約 (<c>where TEnum : struct, IEnumerator&lt;T&gt;</c>) に渡せず
    /// <see cref="Linq.Fragments.DuckTypingRoot"/> で直接展開する必要がある。
    /// </summary>
    private (string? typeName,bool isDuckTyping) 具象エニュメレータ型名取得(ITypeSymbol? sourceType,ITypeSymbol elementType,bool useEnumerableInterface) {
        if(useEnumerableInterface||sourceType is not INamedTypeSymbol namedSource) {
            return (null,false);
        }
        // 明示的インターフェース実装を除いた public GetEnumerator() を探す。
        // GetMembers は宣言メンバーしか返さないため、Table<T>:HashSet<T> のような
        // 派生コレクション型でも見つかるよう基底型チェーンを辿る。
        IMethodSymbol? getEnumerator = null;
        for(var current = namedSource;current is not null&&getEnumerator is null;current=current.BaseType) {
            getEnumerator=current.GetMembers("GetEnumerator")
                .OfType<IMethodSymbol>()
                .FirstOrDefault(m =>
                    m.Parameters.IsEmpty
                    &&m.DeclaredAccessibility==Accessibility.Public
                    &&m.MethodKind!=MethodKind.ExplicitInterfaceImplementation
                    &&!m.IsStatic);
        }
        if(getEnumerator is null) {
            return (null,false);
        }
        // 戻り値が値型であれば使う。string の CharEnumerator のようなクラスは struct 制約 (where TEnum : struct) に渡せないので、
        // LINQ と同じく IEnumerable<T> として列挙する。
        if(getEnumerator.ReturnType is not INamedTypeSymbol{IsValueType:true} returnType) {
            return (null,false);
        }
        var typeName = returnType.ToDisplayString(完全修飾形式);
        // IEnumerator<elementType> を実装しているかチェック。
        // ImmutableArray<T>.Enumerator などは duck-typing パターンのみで IEnumerator<T> を実装しない。
        // そのような型を struct 制約 (where TEnum : struct, IEnumerator<T>) に渡すと CS0315 が発生する。
        var implementsIEnumerator = returnType.AllInterfaces.Any(i =>
            i.ContainingNamespace?.ToDisplayString()=="System.Collections.Generic"
            &&i.MetadataName=="IEnumerator`1"
            &&i.TypeArguments.Length==1
            &&SymbolEqualityComparer.Default.Equals(i.TypeArguments[0],elementType));
        return (typeName,isDuckTyping: !implementsIEnumerator);
    }

    /// <summary>
    /// 型がちょうど <c>System.Collections.Generic.List&lt;T&gt;</c> かを判定する。
    /// 継承クラスは内部配列の意味が同じでも別物として扱い、従来の Root パスへ流す。
    /// <c>List&lt;T&gt;</c> と判定された場合は <see cref="Linq.Fragments.ListRoot"/> で
    /// <c>CollectionsMarshal.AsSpan</c> ベースの直走査を使える。
    /// </summary>
    private bool IsListType(ITypeSymbol? type) =>
        type is INamedTypeSymbol named
        &&named.OriginalDefinition.ToDisplayString()=="System.Collections.Generic.List<T>";

    /// <summary>
    /// 型シンボルから列挙要素型（<c>T</c>）を解決する。
    /// <br/>解決順序:
    /// <list type="number">
    ///   <item><description>配列型 (<c>T[]</c>) → 要素型を直接取得。<c>useEnumerableInterface=true</c>（配列は <c>GetEnumerator()</c> が interface 実装）。</description></item>
    ///   <item><description>型自体が <c>IEnumerable&lt;T&gt;</c> → 型引数を取得。<c>useEnumerableInterface=true</c>。</description></item>
    ///   <item><description>上記以外の名前付き型 → <c>AllInterfaces</c> から <c>IEnumerable&lt;T&gt;</c> を探す。見つかれば <c>useEnumerableInterface=false</c>（具象 <c>GetEnumerator()</c> が使える可能性あり）。</description></item>
    /// </list>
    /// <c>useEnumerableInterface=false</c> の場合、<see cref="具象エニュメレータ型名取得"/> でさらに具象エニュメレータ型を探す。
    /// </summary>
    internal bool 列挙要素型取得(ITypeSymbol? type,out ITypeSymbol elementType,out bool useEnumerableInterface) {
        switch(type) {
            case IArrayTypeSymbol arrayType:
                elementType=arrayType.ElementType;
                useEnumerableInterface=true;
                return true;
            case INamedTypeSymbol namedType when IsIEnumerableType(namedType)&&namedType.TypeArguments.Length==1:
                elementType=namedType.TypeArguments[0];
                useEnumerableInterface=true;
                return true;
            case INamedTypeSymbol namedType:
                var enumerableInterface = namedType.AllInterfaces.FirstOrDefault(candidate => IsIEnumerableType(candidate)&&candidate.TypeArguments.Length==1);
                if(enumerableInterface is not null) {
                    elementType=enumerableInterface.TypeArguments[0];
                    useEnumerableInterface=false;
                    return true;
                }
                break;
        }

        elementType=null!;
        useEnumerableInterface=false;
        return false;
    }

    private bool TryCreateDelegateFuncFragment(
        ExpressionSyntax expression,
        ITypeSymbol delegateType,
        ref int uniqueNumber,
        out FuncFragment fragment,
        SemanticModel? semanticModel,
        INamedTypeSymbol? containingType) {
        fragment=null!;
        if(delegateType is not INamedTypeSymbol namedDelegate) {
            return false;
        }

        var invoke = namedDelegate.DelegateInvokeMethod
            ??namedDelegate.GetMembers("Invoke").OfType<IMethodSymbol>().FirstOrDefault();
        if(invoke is null||invoke.ReturnsVoid) {
            return false;
        }

        var delegateTypeName = delegateType.ToDisplayString(完全修飾形式);
        var delegateFieldName = $"_del{uniqueNumber++}";
        string delegateConstructorArg;
        var delegateConstructorAccessorCodes = Array.Empty<string>();
        if(semanticModel is not null&&containingType is not null) {
            var delegateConstructorCollector = new List<string>();
            // デリゲートのまま呼ぶ場合でも、本体の中の LINQ は展開する(利用者の判断 2026-11-14)。
            delegateConstructorArg=this.TryRenderKeptDelegateWithExpandedBody(expression,semanticModel,containingType,ref uniqueNumber,delegateConstructorCollector)
                ??RenderExpressionForGeneratedMethod(expression,semanticModel,containingType,delegateConstructorCollector);
            // [LinqIntercept(false)] を付けたラムダは本体も展開しない(下の関数が null を返す)。属性は生成コードへ写さない。
            if(expression is LambdaExpressionSyntax{AttributeLists.Count:>0}){delegateConstructorArg=StripLeadingAttributeLists(delegateConstructorArg);}
            delegateConstructorAccessorCodes=delegateConstructorCollector.ToArray();
        } else {
            delegateConstructorArg=NormalizeExpressionText(expression.ToString());
        }
        fragment=new DelegateFuncFragment(delegateTypeName,delegateFieldName,delegateConstructorArg) {
            ReturnTypeName=invoke.ReturnType.ToDisplayString(完全修飾形式),
            ParameterTypeNames=invoke.Parameters.Select(p => p.Type.ToDisplayString(完全修飾形式)).ToArray(),
            ParameterNames=invoke.Parameters.Select(p => p.Name).ToArray(),
            CanGenerateMethod=false,
            CanInlineAssign=false,
            ExecutionNote="[delegate] 呼び出し時のデリゲート値を保持し、本体をインライン展開しない。",
            BodyUnsafeAccessorCodes=delegateConstructorAccessorCodes,
            ContainsNoHoist=EvaluationMarkAnalysis.ContainsNoHoist(expression,semanticModel),
            IsDirectJoinKeyMethod=delegateConstructorAccessorCodes.Length==0&&IsDirectJoinKeyMethod(expression,semanticModel),
        };
        return true;
    }

    private static bool IsDirectJoinKeyMethod(ExpressionSyntax expression,SemanticModel? model)=>
        DirectJoinKeyMethodMember(expression,model) is not null;

    private static ISymbol? DirectJoinKeyMethodMember(ExpressionSyntax expression,SemanticModel? model){
        if(model?.GetSymbolInfo(expression).Symbol is not IMethodSymbol{
            IsStatic:true,IsGenericMethod:false,Parameters.Length:1,DeclaredAccessibility:Accessibility.Public or Accessibility.Internal
        } method||!method.Parameters[0].Type.IsValueType||method.ContainingType.StaticConstructors.Any(static constructor=>!constructor.IsImplicitlyDeclared)
            ||method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not MethodDeclarationSyntax declaration
            ||declaration.ExpressionBody?.Expression is not{} body){
            return null;
        }
        var declarationModel=model.Compilation.GetSemanticModel(body.SyntaxTree);
        // 索引と一致する場合、内側全行でのキー関数実行を省略できる直接メンバー読取りに限定する。
        return DirectJoinKeyMember(declarationModel.GetOperation(body),method.Parameters[0]);
    }

    private static ISymbol? DirectJoinKeyMember(IOperation? operation,IParameterSymbol parameter){
        if(!parameter.Type.IsValueType){return null;}
        if(operation is IFieldReferenceOperation{Instance:IParameterReferenceOperation fieldParameter} field
            &&SymbolEqualityComparer.Default.Equals(fieldParameter.Parameter,parameter)){return field.Field;}
        if(operation is IPropertyReferenceOperation{Instance:IParameterReferenceOperation propertyParameter,Property.GetMethod.IsExtern:false} property
                &&SymbolEqualityComparer.Default.Equals(propertyParameter.Parameter,parameter)
                &&(property.Property.ContainingType.IsRecord&&property.Property.GetMethod?.IsImplicitlyDeclared==true
                    ||property.Property.DeclaringSyntaxReferences.Any(reference=>reference.GetSyntax() is ParameterSyntax
                    ||reference.GetSyntax() is PropertyDeclarationSyntax{AccessorList.Accessors:var accessors}
                    &&accessors.Any(static accessor=>accessor.IsKind(SyntaxKind.GetAccessorDeclaration)&&accessor.Body is null&&accessor.ExpressionBody is null)))){
            return property.Property;
        }
        return null;
    }

    // [関係代入] 表のプロパティは「=> this.Table<K,R>(…)」の形と、「{ get => this.Table<K,R>(…); set => … }」の形がある。
    internal static InvocationExpressionSyntax? TableGetterInvocation(SyntaxNode? syntax)=>syntax switch{
        PropertyDeclarationSyntax{ExpressionBody.Expression:InvocationExpressionSyntax body}=>body,
        PropertyDeclarationSyntax{AccessorList:{ } accessors}=>accessors.Accessors.FirstOrDefault(static accessor=>accessor.IsKind(SyntaxKind.GetAccessorDeclaration))?.ExpressionBody?.Expression as InvocationExpressionSyntax,
        _=>null,
    };
    private static PropertyDeclarationSyntax? TableGetterProperty(InvocationExpressionSyntax declaration)=>declaration.Parent switch{
        ArrowExpressionClauseSyntax{Parent:PropertyDeclarationSyntax property}=>property,
        ArrowExpressionClauseSyntax{Parent:AccessorDeclarationSyntax{RawKind:(int)SyntaxKind.GetAccessorDeclaration,Parent.Parent:PropertyDeclarationSyntax property}}=>property,
        _=>null,
    };

    private static (ISymbol Member,string Method)? FindDeclaredJoinKey(ExpressionSyntax expression,SemanticModel model){
        if(expression is MemberAccessExpressionSyntax {Name.Identifier.ValueText:"Rows"} rows){expression=rows.Expression;}
        while(expression is ParenthesizedExpressionSyntax or CastExpressionSyntax){expression=expression is ParenthesizedExpressionSyntax parenthesized?parenthesized.Expression:((CastExpressionSyntax)expression).Expression;}
        if(model.GetSymbolInfo(expression).Symbol is not IPropertySymbol transactionTable
            ||transactionTable.ContainingType is not {Name:"TypedTransaction",ContainingType:{} owner}){
            return null;
        }
        foreach(var candidate in owner.GetMembers(transactionTable.Name).OfType<IPropertySymbol>()){
            if(TableGetterInvocation(candidate.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax()) is not { } declaration||declaration.ArgumentList.Arguments.Count==0){continue;}
            var declarationModel=model.Compilation.GetSemanticModel(declaration.SyntaxTree);
            if(declarationModel.GetSymbolInfo(declaration).Symbol is not IMethodSymbol {Name:"Table"} tableMethod
                ||tableMethod.ContainingType.ToDisplayString()!="Seamless.Database.DatabaseContainer"){continue;}
            var key=declaration.ArgumentList.Arguments[0].Expression;
            if(DirectJoinKeyMethodMember(key,declarationModel) is{} member
                &&declarationModel.GetSymbolInfo(key).Symbol is IMethodSymbol method
                &&model.Compilation.IsSymbolAccessibleWithin(method,model.Compilation.Assembly)){
                return (member,$"{method.ContainingType.ToDisplayString(完全修飾形式)}.@{method.Name}");
            }
            if(GetDeclaredLambdaKey(declarationModel,declaration,default) is{} lambda){
                return (lambda.Member,$"global::Intercept.{lambda.Name}.Key");
            }
        }
        return null;
    }

    private static (ISymbol Member,string Name,IMethodSymbol Table)? GetDeclaredLambdaKey(
        SemanticModel model,InvocationExpressionSyntax declaration,CancellationToken cancellationToken){
        if(declaration.SyntaxTree.Options is not CSharpParseOptions parseOptions
            ||!parseOptions.Features.Any(static feature=>feature.Key is "InterceptorsNamespaces" or "InterceptorsPreviewNamespaces"
                &&feature.Value.Split(';').Contains("Intercept",StringComparer.Ordinal))
            ||TableGetterProperty(declaration) is not { } property
            ||model.GetDeclaredSymbol(property,cancellationToken) is not IPropertySymbol tableProperty
            ||tableProperty.ContainingType.IsGenericType
            ||model.GetSymbolInfo(declaration,cancellationToken).Symbol is not IMethodSymbol{ Name:"Table",TypeArguments.Length:2 } table
            ||table.ContainingType.ToDisplayString()!="Seamless.Database.DatabaseContainer"
            ||declaration.ArgumentList.Arguments.Count==0
            ||declaration.ArgumentList.Arguments[0].Expression is not LambdaExpressionSyntax lambda
            ||lambda.Body is not ExpressionSyntax body
            ||model.GetOperation(lambda,cancellationToken) is not IAnonymousFunctionOperation{Symbol.Parameters.Length:1} operation
            ||DirectJoinKeyMember(model.GetOperation(body,cancellationToken),operation.Symbol.Parameters[0]) is not{} member
            ||member.ContainingType.IsGenericType
            ||!model.Compilation.IsSymbolAccessibleWithin(member,model.Compilation.Assembly)
            ||!SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(body,cancellationToken).Type,table.TypeArguments[0])
            ||table.TypeArguments[0].SpecialType is not (SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_UInt16
                or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64)){
            return null;
        }
        using var hash=global::System.Security.Cryptography.SHA256.Create();
        var identity=tableProperty.ContainingType.ToDisplayString(完全修飾形式)+"."+tableProperty.MetadataName;
        var suffix=BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(identity))).Replace("-","");
        return (member,"DatabaseJoinKey_"+suffix,table);
    }

    internal static (string Name,string Source)? RenderDeclaredJoinKey(SemanticModel model,InvocationExpressionSyntax declaration,CancellationToken cancellationToken){
        if(GetDeclaredLambdaKey(model,declaration,cancellationToken) is not{} proof
            ||global::Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetInterceptableLocation(model,declaration,cancellationToken) is not{} location){
            return null;
        }
        var attribute=global::Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetInterceptsLocationAttributeSyntax(location);
        var key=proof.Table.TypeArguments[0].ToDisplayString(完全修飾形式);
        var row=proof.Table.TypeArguments[1].ToDisplayString(完全修飾形式);
        return (proof.Name,$$"""
            // <auto-generated/>
            #nullable enable
            namespace Intercept{
            internal static class {{proof.Name}}{
                internal static {{key}} Key({{row}} row)=>row.@{{proof.Member.Name}};
                [global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind.Method,Name="Table")]
                private static extern global::Seamless.Database.StoredTable<TKey,TRecord> OpenTable<TKey,TRecord>(global::Seamless.Database.DatabaseContainer receiver,global::System.Func<TRecord,TKey> keySelector,string name)
                    where TKey:struct where TRecord:struct;
                {{attribute}}
                public static global::Seamless.Database.StoredTable<{{key}},{{row}}> Open(this global::Seamless.Database.DatabaseContainer receiver,global::System.Func<{{row}},{{key}}> keySelector,string name){
                    // 表が新規作成された場合だけ、この関数が表実体のキー関数になる。
                    return OpenTable<{{key}},{{row}}>(receiver,Key,name);
                }
            }
            }
            """);
    }

    /// <summary>
    /// x=>x * 2 / (left, right)=>left + right
    /// ↓
    /// Select や Aggregate に渡せる FuncFragment へ正規化する。
    /// 生成可能な static ラムダなら補助メソッド化し、
    /// 閉包付きラムダならインライン代入だけ許可する。
    /// delegate 変数・フィールド・キャスト・メソッドグループは呼び出し時の値を保持する。
    /// </summary>
    internal bool 関数式フラグメント生成(
        ExpressionSyntax expression,
        ITypeSymbol delegateType,
        ref int uniqueNumber,
        out FuncFragment fragment,
        SemanticModel? semanticModel = null,
        INamedTypeSymbol? containingType = null) {
        if(!this.BuildFunctionCore(expression,delegateType,ref uniqueNumber,out fragment,semanticModel,containingType)){
            return false;
        }
        if(semanticModel is not null){NormalizeKey(expression,fragment,semanticModel,containingType);}
        if(expression is LambdaExpressionSyntax directKey&&TryGetLambdaExpressionBody(directKey,out var directBody)
            &&括弧除去(directBody) is MemberAccessExpressionSyntax
            &&semanticModel?.GetOperation(expression) is IAnonymousFunctionOperation {Symbol.Parameters.Length:1} anonymous){
            fragment.DirectJoinKeyMember=DirectJoinKeyMember(semanticModel.GetOperation(directBody),anonymous.Symbol.Parameters[0]);
        }
        if(semanticModel is not null&&expression is LambdaExpressionSyntax lambda
            &&delegateType is INamedTypeSymbol {TypeArguments.Length:3} function
            &&function.TypeArguments[1] is INamedTypeSymbol sequence
            &&sequence.OriginalDefinition.SpecialType==SpecialType.System_Collections_Generic_IEnumerable_T){
            (fragment.BorrowsGroupOnly,fragment.ReadsGroupCountOnly)=AnalyzeGroupUse(lambda,semanticModel);
            fragment.ReturnsGroupLongCount=fragment.ReturnTypeName=="long"&&this.ReturnsGroupLongCount(lambda,semanticModel);
        }
        if(semanticModel is not null&&expression is LambdaExpressionSyntax keyLambda
            &&fragment.ParameterTypeNames.Length==1&&TryGetLambdaExpressionBody(keyLambda,out var keyBody)){
            var keyOp=semanticModel.GetOperation(keyBody);
            if(keyOp is IBinaryOperation{
                Type.SpecialType:SpecialType.System_Int32,OperatorMethod:null,IsLifted:false
            } keyOperation){
                // 範囲だけを求める。生成するキー式は元の評価順を保つ。
                fragment.SmallIntKeyRange=keyOperation switch{
                    {OperatorKind:BinaryOperatorKind.Remainder,RightOperand.ConstantValue:{HasValue:true,Value:int divisor}}
                        when divisor is >0 and <=128=>IsNonNegativeOperation(keyOperation.LeftOperand)?(0,divisor-1):(1-divisor,divisor-1),
                    {OperatorKind:BinaryOperatorKind.And,RightOperand.ConstantValue:{HasValue:true,Value:int mask}}
                        when mask is >=0 and <=255=>(0,mask),
                    {OperatorKind:BinaryOperatorKind.And,LeftOperand.ConstantValue:{HasValue:true,Value:int mask}}
                        when mask is >=0 and <=255=>(0,mask),
                    _=>null,
                };
            }else if(keyOp?.Type?.SpecialType==SpecialType.System_Byte){
                fragment.SmallIntKeyRange=(0,255);
            }else if(keyOp?.Type?.SpecialType==SpecialType.System_SByte){
                fragment.SmallIntKeyRange=(-128,127);
            }
        }
        return true;
    }

    /// <summary>
    /// 結果に出ないキーを求める関数なら、必要な所にそろえる処理を付け、判断が済んだ印を付ける。
    /// キーを変数へ入れるコードは、どの演算でもこの関数から作るので、付ける場所はここだけでよい。
    /// </summary>
    private static void NormalizeKey(ExpressionSyntax expression,FuncFragment fragment,SemanticModel model,INamedTypeSymbol? containingType){
        if(!KeyNormalization.TryPlanSelector(expression,model,FunctionBody(expression,model,containingType),out var plan)){
            return;
        }else{
        }
        fragment.IsNormalizedKey=true;
        if(plan.IsNone){
            return;
        }else{
        }
        // 索引は、元のキー関数と同じ値で引く所だけが使う。
        fragment.IsDirectJoinKeyMethod=false;
        switch(fragment){
            case BlockFunc block:
                var body=SyntaxFactory.ParseStatement("{"+block.BlockBody+"}",options:GeneratedExpressionParseOptions);
                var results=body.DescendantNodes().OfType<AssignmentExpressionSyntax>().Where(static assignment=>assignment.Left is IdentifierNameSyntax{Identifier.ValueText:"__Tsavorite_DEST__"}).Select(static assignment=>assignment.Right).ToArray();
                var text=Rewrite(body,results,plan).ToFullString();
                block.BlockBody=text.Substring(1,text.Length-2);
                break;
            case AnonymousDelegateFuncFragment anonymous:
                var function=KeyStep.Parse(anonymous.DelegateConstructorArg!);
                var kept=StripParentheses(function) as AnonymousFunctionExpressionSyntax??throw new InvalidOperationException("匿名型のキーを、中の値ごとにそろえられません: "+function);
                anonymous.ReplaceDelegate(Rewrite(function,kept.ExpressionBody is{} value?[value]:KeyNormalization.ReturnedByBlock(kept.Block!).ToArray(),plan).ToFullString());
                break;
            case DelegateFuncFragment callback:
                if(plan.Whole is KeyStep.Whole whole){callback.NormalizeResult(whole);}
                break;
            case InlinedScalarFunc scalar:
                scalar.BodyExpression=Single(plan).Apply(scalar.BodyExpression.Length==0?scalar.ScalarExpression:scalar.BodyExpression);
                break;
            case LambdaFunc lambda:
                lambda.InlineBody=Single(plan).Apply(lambda.InlineBody);
                lambda.PipelineStageBody=lambda.PipelineStageBody is{} stage?Single(plan).Apply(stage):null;
                lambda.BodyIsWrappedParameter=false;
                break;
            default:
                throw new InvalidOperationException("キーを求める関数をそろえられません: "+fragment.GetType().Name);
        }
        static KeyStep Single(KeyNormalization.Plan plan)=>plan.Returns is null?plan.Whole:plan.Returns.Length==1?plan.Returns[0]:throw new InvalidOperationException("キーを求める関数の戻り値が1つに決まりません。");
        static SyntaxNode Rewrite(SyntaxNode root,ExpressionSyntax[] values,KeyNormalization.Plan plan){
            if(plan.Returns is not null&&plan.Returns.Length!=values.Length){
                throw new InvalidOperationException("キーを求める関数の戻り値を、元の式と対応付けられません: "+root);
            }else{
            }
            var replacements=values.Select((value,index)=>(value,index)).ToDictionary(static pair=>pair.value,pair=>KeyStep.Parse((plan.Returns is null?plan.Whole:plan.Returns[pair.index]).Apply(pair.value.ToFullString())));
            return root.ReplaceNodes(replacements.Keys,(original,_)=>replacements[original]);
        }
    }

    /// <summary>関数の中身が見えていれば、それを返す。ラムダ・delegate 構文・中身の決まったデリゲートの変数・式1つのメソッドが当たる。</summary>
    private static (SyntaxNode Function,SemanticModel Model,IParameterSymbol? Parameter)? FunctionBody(ExpressionSyntax expression,SemanticModel model,INamedTypeSymbol? containingType){
        while(expression is ParenthesizedExpressionSyntax or CastExpressionSyntax){
            expression=expression is ParenthesizedExpressionSyntax parenthesized?parenthesized.Expression:((CastExpressionSyntax)expression).Expression;
        }
        if(TryGetFixedDelegateInitializer(expression,model,containingType,out var initializer,out var initializerModel)){
            expression=initializer;
            model=initializerModel;
        }else{
        }
        if(expression is AnonymousFunctionExpressionSyntax function){
            return model.GetSymbolInfo(function).Symbol is IMethodSymbol{Parameters:{Length:1} row}?(function,model,row[0]):null;
        }else if(model.GetSymbolInfo(expression).Symbol is IMethodSymbol{IsVirtual:false,IsAbstract:false,IsOverride:false,Parameters:{Length:1} parameters,DeclaringSyntaxReferences:{Length:1} references}
            &&references[0].GetSyntax() is MethodDeclarationSyntax{ExpressionBody.Expression:{} body}){
            return (body,body.SyntaxTree==model.SyntaxTree?model:model.Compilation.GetSemanticModel(body.SyntaxTree),parameters[0]);
        }else{
            return null;
        }
    }

    // uint から int への unchecked 変換やユーザー定義演算は負の値を返し得る。
    private static bool IsNonNegativeOperation(IOperation operation)=>operation switch{
        {ConstantValue:{HasValue:true,Value:int value}}=>value>=0,
        IInvocationOperation {TargetMethod.Name:"Abs"} call=>call.TargetMethod.ContainingType?.ToDisplayString()=="System.Math",
        IBinaryOperation {OperatorKind:BinaryOperatorKind.And,OperatorMethod:null,IsLifted:false} binary=>
            binary.LeftOperand.ConstantValue is {HasValue:true,Value:int and >=0}
            ||binary.RightOperand.ConstantValue is {HasValue:true,Value:int and >=0},
        IConversionOperation {OperatorMethod:null,Operand.Type.SpecialType:SpecialType.System_UInt16 or SpecialType.System_Byte}=>true,
        _=>false,
    };

    private bool ReturnsGroupLongCount(LambdaExpressionSyntax lambda,SemanticModel model){
        if(lambda is not ParenthesizedLambdaExpressionSyntax {ParameterList.Parameters.Count:2} pair
            ||!TryGetLambdaExpressionBody(lambda,out var body)
            ||括弧除去(body) is not InvocationExpressionSyntax invocation
            ||model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method
            ||(method.ReducedFrom??method) is not {Name:"LongCount",Parameters.Length:1} definition
            ||definition.ContainingType.ToDisplayString()!="System.Linq.Enumerable"){
            return false;
        }
        var source=method.ReducedFrom is null
            ?invocation.ArgumentList.Arguments[0].Expression
            :(invocation.Expression as MemberAccessExpressionSyntax)?.Expression;
        return source is not null&&SymbolEqualityComparer.Default.Equals(
            model.GetSymbolInfo(括弧除去(source)).Symbol,model.GetDeclaredSymbol(pair.ParameterList.Parameters[1]));
    }

    private static (bool Borrowed,bool CountOnly) AnalyzeGroupUse(LambdaExpressionSyntax lambda,SemanticModel model){
        if(lambda is not ParenthesizedLambdaExpressionSyntax {ParameterList.Parameters.Count:2} pair
            ||model.GetDeclaredSymbol(pair.ParameterList.Parameters[1]) is not IParameterSymbol group){
            return default;
        }
        var hasCount=false;
        var countOnly=true;
        foreach(var reference in lambda.Body.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()){
            if(!SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(reference).Symbol,group)){
                continue;
            }
            if(reference.Ancestors().OfType<AnonymousFunctionExpressionSyntax>().FirstOrDefault()!=lambda
                ||reference.Parent is not MemberAccessExpressionSyntax member
                ||member.Expression!=reference
                ||member.Parent is not InvocationExpressionSyntax call
                ||model.GetSymbolInfo(call).Symbol is not IMethodSymbol method
                ||method.ReducedFrom?.ContainingType.ToDisplayString()!="System.Linq.Enumerable"
                ||method.Name is not ("Count" or "LongCount" or "Any" or "Sum" or "Min" or "Max" or "Average")){
                return default;
            }
            var isCount=method.Name=="Count"&&method.Parameters.Length==0;
            hasCount|=isCount;
            countOnly&=isCount;
        }
        return (true,hasCount&&countOnly);
    }

    private bool BuildFunctionCore(
        ExpressionSyntax expression,
        ITypeSymbol delegateType,
        ref int uniqueNumber,
        out FuncFragment fragment,
        SemanticModel? semanticModel = null,
        INamedTypeSymbol? containingType = null) {
        fragment=null!;
        // delegate castの型は呼出し側から受け取る。lambda本体の認識だけを妨げないよう剥がす。
        var castCandidate=expression;
        while(castCandidate is ParenthesizedExpressionSyntax castParentheses){castCandidate=castParentheses.Expression;}
        if(castCandidate is CastExpressionSyntax cast
            &&semanticModel?.GetTypeInfo(cast.Type).Type?.TypeKind==TypeKind.Delegate){
            var operand=cast.Expression;
            while(operand is ParenthesizedExpressionSyntax operandParentheses){operand=operandParentheses.Expression;}
            if(operand is LambdaExpressionSyntax or AnonymousMethodExpressionSyntax){expression=operand;}
        }
        // [決まり 2026-11-14] 呼び出し時の中身が確定しているデリゲートは、直接渡したラムダと同じに扱う。
        // 代入が宣言時の1回だけの変数と、初期化式だけで決まる readonly のフィールドが当たる。キャストで包んだ直接のラムダも上で剥がしてある。
        // 再代入のある変数と readonly でないフィールドは、下の DelegateFuncFragment で呼び出し時の値を保持する。
        // 自分自身を渡すフィールド(All=n=>n.Children.SelectMany(All))は、取り込んでいる途中でもう一度取り込まず、フィールドのデリゲートを呼ぶ。
        if(semanticModel is not null&&TryGetFixedDelegateInitializer(expression,semanticModel,containingType,out var fixedInitializer,out var fixedModel)
            &&this.state.ExpandingBodies.Add(fixedInitializer)){
            try{
                return this.BuildFunctionCore(fixedInitializer,delegateType,ref uniqueNumber,out fragment,fixedModel,containingType);
            }finally{this.state.ExpandingBodies.Remove(fixedInitializer);}
        }
        // 利用者が [LinqIntercept(false)] を付けたラムダは、展開せずデリゲートのまま呼ぶ。
        if(expression is LambdaExpressionSyntax disabledLambda&&semanticModel is not null&&IsExpansionDisabledLambda(disabledLambda,semanticModel)){
            return TryCreateDelegateFuncFragment(expression,delegateType,ref uniqueNumber,out fragment,semanticModel,containingType);
        }

        if(expression is LambdaExpressionSyntax lambda) {
            // 外側のlocal functionはメソッド内の字句scopeに属し、helper structから名前で呼べない。
            // callbackの構築を元scopeに残し、local functionが参照するclosureセルも維持する。
            if(semanticModel is not null&&!ContainsAnonymousType(delegateType)&&ReferencesOuterLocalFunction(lambda,semanticModel)
                &&TryCreateDelegateFuncFragment(expression,delegateType,ref uniqueNumber,out fragment,semanticModel,containingType)){
                fragment.ExecutionNote="[scope] 外側のlocal functionを参照するcallbackは元の字句scopeでdelegateを構築。helperへの本文持出しを避け、closureセルと呼出し順を維持する。LINQの走査・融合は展開する。";
                return true;
            }
            // 可変の外側local/parameterをstructの値コピーに変えると、元のclosureセルへの書込みが失われる。
            // このcallbackだけdelegateで同じセルを参照し、外側の走査/演算融合は維持する。
            var sharesOuterVariable=false;
            if(semanticModel is not null){
                var flow=semanticModel.AnalyzeDataFlow(lambda.Body);
                bool IsExternal(ISymbol symbol)=>symbol is ILocalSymbol or IParameterSymbol&&symbol.Name!="this"
                    &&!symbol.DeclaringSyntaxReferences.Any(reference=>reference.SyntaxTree==lambda.SyntaxTree&&lambda.Span.Contains(reference.Span));
                sharesOuterVariable=flow?.Succeeded==true&&(flow.WrittenInside.Any(IsExternal)
                    ||flow.DataFlowsIn.Any(symbol=>IsExternal(symbol)&&IsWrittenInOuterScope(symbol,lambda,semanticModel)));
                if(sharesOuterVariable&&ContainsAnonymousType(delegateType)){
                    // 読むだけの変数は、列挙が終わるまで書き換わらないなら、値の写しでも結果が同じ。
                    sharesOuterVariable=flow!.WrittenInside.Any(IsExternal)
                        ||flow.DataFlowsIn.Any(symbol=>IsExternal(symbol)&&!IsSettledDuringQuery(symbol,lambda,semanticModel));
                    // 局所関数は元の場所でしか呼べないので、デリゲートも元の場所で作る。
                    sharesOuterVariable|=ReferencesOuterLocalFunction(lambda,semanticModel);
                }else if(ContainsAnonymousType(delegateType)){
                    sharesOuterVariable=ReferencesOuterLocalFunction(lambda,semanticModel);
                }else if(sharesOuterVariable){
                    if(TryCreateDelegateFuncFragment(expression,delegateType,ref uniqueNumber,out fragment,semanticModel,containingType)){
                        fragment.ExecutionNote="[capture] 外側の可変local/parameterは元のclosureセルをdelegate経由で共有。値コピーへの変形と自動並列化を行わない。";
                        if(fragment is DelegateFuncFragment callback&&containingType is not null
                            &&(this.state.Configuration.EmitOptimizationStages||this.state.Target.StandaloneView is not null)
                            &&TryRenderOptimizationStageExpression(lambda,semanticModel,containingType,out var stageLambda)){
                            callback.PipelineStageLambda=stageLambda;
                            callback.PipelineStageCaptures=flow!.DataFlowsIn.Concat(flow.WrittenInside).Where(IsExternal)
                                .Select(symbol=>symbol.Name).Distinct(StringComparer.Ordinal).ToArray();
                        }
                        return true;
                    }
                }
            }
            if(sharesOuterVariable&&containingType is not null&&this.TryBuildProjectedAnonymousDelegate(lambda,delegateType,ref uniqueNumber,out var sharedFragment,semanticModel!,containingType)){
                fragment=sharedFragment;
                return true;
            }else{
            }
            // 複数文ブロック本体（=>{ ...; return x; ... }、try-catch 含む）は BlockFunc で文インライン化する。
            // source generator の生成コードを検証する。
            if(lambda.Body is BlockSyntax lambdaBlock
                &&!IsSingleReturnBlock(lambdaBlock)
                &&TryBuildBlockFunc(lambdaBlock,GetLambdaParameters(lambda),delegateType,semanticModel,containingType,out var lambdaBlockFunc)) {
                fragment=lambdaBlockFunc;
                if(sharesOuterVariable){
                    fragment=RenderMappedDelegate(fragment,"{"+System.Text.RegularExpressions.Regex.Replace(
                        System.Text.RegularExpressions.Regex.Replace(lambdaBlockFunc.BlockBody,@"__Tsavorite_DEST__\s*=","return "),@"goto\s+__Tsavorite_LABEL__\s*;","")+"}",ref uniqueNumber);
                }else{
                }
                return true;
            }

            // 匿名型を含む delegate 型は、匿名型→ジェネリック record struct 透過置換で「名指し可能な型」へ写像して
            // 通常の LambdaFunc としてインライン展開する（delegate 保持に頼らない）。
            // これによりメソッドチェーン中間の匿名型が後続ステージへ展開できるようになる。
            if(TryBuildRegistryMappedLambdaFunc(lambda,delegateType,semanticModel,containingType,out var registryFragment)) {
                fragment=registryFragment;
                if(sharesOuterVariable){
                    fragment=RenderMappedDelegate(fragment,((LambdaFunc)registryFragment).InlineBody,ref uniqueNumber);
                }else{
                }
                return true;
            }

            // source generator の生成コードを検証する。
            // TryBuildRegistryMappedLambdaFunc がこのケースを除外するため、ここで専用フラグメントを生成する。
            if(TryBuildAnonExitDelegateFuncFragment(lambda,delegateType,ref uniqueNumber,out var anonExitFragment,semanticModel,containingType)) {
                fragment=anonExitFragment;
                return true;
            }

            // 組として書き直せない本体(匿名型の変数を返すなど)は、元のデリゲートを呼んだ後に組へ写す。
            if(semanticModel is not null&&containingType is not null
                &&this.TryBuildProjectedAnonymousDelegate(lambda,delegateType,ref uniqueNumber,out var projectedFragment,semanticModel,containingType)){
                fragment=projectedFragment;
                return true;
            }else{
            }
            // ラムダが匿名型（または匿名型を含む型）を「返す」場合 → AnonymousDelegateFuncFragment を生成。
            // 引数型のみ匿名型の場合（ソースが匿名型）は対象外：TryCreateLambdaFuncFragment 失敗で return false。
            // TryCreateLambdaFuncFragment より先にチェック（匿名型は delegate 型解決に失敗するため）。
            if(semanticModel is not null
                &&containingType is not null
                &&delegateType is INamedTypeSymbol { TypeArguments.Length:>0 } funcTypeSym
                &&ContainsAnonymousType(funcTypeSym.TypeArguments[funcTypeSym.TypeArguments.Length-1])) {
                var returnTypeSym = funcTypeSym.TypeArguments[funcTypeSym.TypeArguments.Length-1];
                var returnTypeName = ReplaceAnonymousTypesWithTResult(returnTypeSym);
                var paramTypeNames = funcTypeSym.TypeArguments.Take(funcTypeSym.TypeArguments.Length-1)
                    .Select(t => t.ToDisplayString(完全修飾形式)).ToArray();
                var lambdaParamNames = GetLambdaParameters(lambda).ToArray();
                var anonCapturedLocals = Array.Empty<(string Name,string TypeName)>();
                var anonBodyAccessorCodes = Array.Empty<string>();
                if(TryGetLambdaExpressionBody(lambda,out var anonBodyExpr)) {
                    {
                        var anonBodyCollector = new List<string>();
                        RenderExpressionForGeneratedMethod(anonBodyExpr,semanticModel,containingType!,anonBodyCollector);
                        anonBodyAccessorCodes=anonBodyCollector.ToArray();
                    }
                    var anonDataFlow = semanticModel.AnalyzeDataFlow(anonBodyExpr);
                    if(anonDataFlow?.Succeeded==true) {
                        var anonParamSet = new HashSet<string>(lambdaParamNames,StringComparer.Ordinal);
                        anonCapturedLocals=anonDataFlow.DataFlowsIn
                            .Where(sym => (sym is ILocalSymbol||sym is IParameterSymbol)&&!anonParamSet.Contains(sym.Name)&&sym.Name!="this")
                            .Select(sym => (sym.Name,sym is ILocalSymbol loc
                                ? loc.Type.ToDisplayString(完全修飾形式)
                                : ((IParameterSymbol)sym).Type.ToDisplayString(完全修飾形式)))
                            .ToArray();
                    }
                }
                var allTypeNames = paramTypeNames.Append(returnTypeName);
                var delegateTypeName = $"global::System.Func<{string.Join(", ",allTypeNames)}>";
                var delegateFieldName = $"_anonDel{uniqueNumber++}";
                var delegateConstructorCollector = new List<string>();
                var delegateConstructorArg = RenderExpressionForGeneratedMethod(lambda,semanticModel,containingType,delegateConstructorCollector);
                if(this.state.Target.CounterInstrumentation){
                    delegateConstructorArg=RenderCounterOnlyDelegateExpression(lambda,delegateConstructorArg,semanticModel,containingType,delegateConstructorCollector);
                }
                fragment=new AnonymousDelegateFuncFragment(delegateTypeName,delegateFieldName,delegateConstructorArg) {
                    ReturnTypeName=returnTypeName,
                    ParameterTypeNames=paramTypeNames,
                    ParameterNames=lambdaParamNames,
                    CanGenerateMethod=false,
                    CapturedLocals=anonCapturedLocals,
                    BodyUnsafeAccessorCodes=anonBodyAccessorCodes
                    .Concat(delegateConstructorCollector)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray(),
                    ContainsNoHoist=EvaluationMarkAnalysis.ContainsNoHoist(lambda,semanticModel),
                };
                return true;
            }

            if(!TryCreateLambdaFuncFragment(lambda,delegateType,out var lambdaSpec)) {
                // delegate 型の引数に匿名型が含まれる場合（ソースが匿名型など）は投げずに return false。
                // 呼び出し元が元の System.Linq 式を維持する処理を行う。
                if(delegateType is INamedTypeSymbol { TypeArguments.Length:>0 } ft
                    &&ft.TypeArguments.Any(ContainsAnonymousType)) {
                    fragment=null!;
                    return false;
                }
                throw LambdaInlineException(lambda,semanticModel,"ラムダ本体が式または単一 return 文ではないか、delegate 型を解決できませんでした。");
            }

            // 以降は delegate 構文・メソッドグループと共通の処理(本体の中の LINQ の展開を含む)。
            var lambdaBodyExpression=TryGetLambdaExpressionBody(lambda,out var foundLambdaBody)?foundLambdaBody:null;
            fragment=this.BuildInlinedFunctionFromSpec(lambdaSpec,lambdaBodyExpression,lambda,lambda.Modifiers.Any(SyntaxKind.StaticKeyword),lambda.Body as ExpressionSyntax,ref uniqueNumber,semanticModel,containingType);
            return true;
        }

        // delegate 構文の匿名メソッドも、ラムダと同じく本体をその場へ展開する(利用者の判断 2026-11-14)。
        // 展開できない形(匿名型を含む・引数が多い・外側の可変 local へ書く・外側の local function を呼ぶ)は、下のデリゲートのまま呼ぶ経路へ進む。
        if(expression is AnonymousMethodExpressionSyntax inlineAnonymous
            &&this.TryBuildInlinedAnonymousMethod(inlineAnonymous,delegateType,ref uniqueNumber,out var inlinedAnonymous,semanticModel,containingType)){
            fragment=inlinedAnonymous;
            return true;
        }
        if(expression is AnonymousMethodExpressionSyntax anonymousMethod
            &&delegateType is INamedTypeSymbol {TypeArguments.Length:>0} anonFuncType
            &&anonFuncType.TypeArguments.Any(ContainsAnonymousType)
            &&semanticModel is not null&&containingType is not null){
            return this.TryBuildProjectedAnonymousDelegate(anonymousMethod,delegateType,ref uniqueNumber,out fragment,semanticModel,containingType);
        }
        // メソッドグループは書き換えられないので、本体を呼び出し側へ取り込む。Join のキーとして索引に使う直接のキー関数は、関数のまま渡す必要があるので除く。
        if(!IsDirectJoinKeyMethod(expression,semanticModel)
            &&this.TryBuildInlinedMethodGroup(expression,delegateType,ref uniqueNumber,out var inlinedMethodGroup,semanticModel,containingType)){
            fragment=inlinedMethodGroup;
            return true;
        }
        if(TryCreateDelegateFuncFragment(expression,delegateType,ref uniqueNumber,out fragment,semanticModel,containingType)) {
            return true;
        }

        return false;
    }

    /// <summary>匿名型を返す関数を、元のデリゲートのまま呼び、戻り値を内部の表現(組)へ写す。本体はインライン展開しない。</summary>
    private bool TryBuildProjectedAnonymousDelegate(
        AnonymousFunctionExpressionSyntax function,
        ITypeSymbol delegateType,
        ref int uniqueNumber,
        out FuncFragment fragment,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType){
        fragment=null!;
        if(delegateType is not INamedTypeSymbol{TypeArguments.Length:>1} funcType||!IsInlineDelegateType(funcType)){return false;}
        var returnType=funcType.TypeArguments[funcType.TypeArguments.Length-1];
        var parameterTypes=funcType.TypeArguments.Take(funcType.TypeArguments.Length-1).ToArray();
        // 値を写す補助(MapDelegateResult)があるのは、引数が1つか、2つ目が添字のときだけ。
        if(parameterTypes.Length>2||parameterTypes.Length==2&&parameterTypes[1].SpecialType!=SpecialType.System_Int32){
            return false;
        }else{
        }
        if(this.state.AnonymousRegistry is not{} registry||!ContainsAnonymousType(returnType)||parameterTypes.Any(ContainsAnonymousType)
            ||registry.ProjectAnonymousValue(returnType,"result") is not{} projection){
            return false;
        }else{
        }
        var returnTypeName=registry.ResolveClosedName(returnType);
        var parameterTypeNames=parameterTypes.Select(static type=>type.ToDisplayString(完全修飾形式)).ToArray();
        var parameterNames=function switch{
            AnonymousMethodExpressionSyntax anonymousMethod=>GetAnonymousMethodParameters(anonymousMethod).ToArray(),
            LambdaExpressionSyntax lambda=>GetLambdaParameters(lambda).ToArray(),
            _=>[],
        };
        var fieldName=$"_anonDel{uniqueNumber++}";
        var collector=new List<string>();
        var kept=this.TryRenderKeptDelegateWithExpandedBody(function,semanticModel,containingType,ref uniqueNumber,collector)
            ??RenderExpressionForGeneratedMethod(function,semanticModel,containingType,collector);
        if(this.state.Target.CounterInstrumentation){
            kept=RenderCounterOnlyDelegateExpression(function,kept,semanticModel,containingType,collector);
        }else{
        }
        fragment=new DelegateFuncFragment($"global::System.Func<{string.Join(", ",parameterTypeNames.Append(returnTypeName))}>",fieldName,
            $"global::Seamless.Linq.GeneratedCodeHelpers.MapDelegateResult({WithParameterTypes(kept,parameterTypeNames)},static result=>{projection})"){
            ReturnTypeName=returnTypeName,
            ParameterTypeNames=parameterTypeNames,
            ParameterNames=parameterNames,
            CanGenerateMethod=false,
            CanInlineAssign=false,
            ExecutionNote="[delegate] 匿名型を返す関数の本体を保持し、インライン展開しない。",
            BodyUnsafeAccessorCodes=collector.Distinct(StringComparer.Ordinal).ToArray(),
            ContainsNoHoist=EvaluationMarkAnalysis.ContainsNoHoist(function,semanticModel),
        };
        return true;
    }

    /// <summary>
    /// 匿名型を組へ写した関数を、元の場所で作るデリゲートとして書く。外側の可変の変数は、値の写しではなく元の変数を共有する。
    /// </summary>
    private static DelegateFuncFragment RenderMappedDelegate(FuncFragment mapped,string body,ref int uniqueNumber){
        var type=$"global::System.Func<{string.Join(", ",mapped.ParameterTypeNames.Append(mapped.ReturnTypeName))}>";
        var parameters=string.Join(",",mapped.ParameterTypeNames.Zip(mapped.ParameterNames,static (type,name)=>type+" "+name));
        return new DelegateFuncFragment(type,$"_anonDel{uniqueNumber++}",$"(({type})(({parameters})=>{body}))"){
            ReturnTypeName=mapped.ReturnTypeName,
            ParameterTypeNames=mapped.ParameterTypeNames,
            ParameterNames=mapped.ParameterNames,
            CanGenerateMethod=false,
            CanInlineAssign=false,
            TupleHashMembers=mapped.TupleHashMembers,
            BodyUnsafeAccessorCodes=mapped.BodyUnsafeAccessorCodes,
            ContainsNoHoist=mapped.ContainsNoHoist,
            ExecutionNote="[capture] 外側の可変local/parameterは元のclosureセルをdelegate経由で共有。匿名型はValueTupleへ展開。",
        };
    }

    /// <summary>型を省いたラムダの引数に型を書く。MapDelegateResult の型引数は、引数の型が無いと推論できない。</summary>
    private static string WithParameterTypes(string function,string[] types){
        var parsed=KeyStep.Parse(function);
        if(StripParentheses(parsed) is not LambdaExpressionSyntax lambda){
            return function;
        }else{
        }
        ParameterSyntax[] parameters=lambda switch{
            SimpleLambdaExpressionSyntax simple=>[simple.Parameter],
            ParenthesizedLambdaExpressionSyntax parenthesized=>parenthesized.ParameterList.Parameters.ToArray(),
            _=>[],
        };
        if(parameters.Length==0||parameters.Any(static parameter=>parameter.Type is not null)){
            return function;
        }else{
        }
        var list=string.Join(",",parameters.Select((parameter,index)=>types[index]+" "+parameter.Identifier.Text));
        return lambda.AttributeLists.ToFullString()+lambda.Modifiers.ToFullString()+"("+list+")=>"+lambda.Body.ToFullString();
    }

    private bool TryBuildInlinedAnonymousMethod(
        AnonymousMethodExpressionSyntax anonymousMethod,
        ITypeSymbol delegateType,
        ref int uniqueNumber,
        out FuncFragment fragment,
        SemanticModel? semanticModel,
        INamedTypeSymbol? containingType){
        fragment=null!;
        if(semanticModel is not null){
            // ラムダと同じ決まり: 外側の local function を呼ぶ本体と、外側の可変 local/parameter へ書く本体は、元の字句 scope の closure を保つ。
            if(ReferencesOuterLocalFunction(anonymousMethod,semanticModel)){return false;}
            var flow=semanticModel.AnalyzeDataFlow(anonymousMethod.Block);
            if(flow?.Succeeded==true&&flow.WrittenInside.Any(symbol=>symbol is ILocalSymbol or IParameterSymbol&&symbol.Name!="this"
                &&!symbol.DeclaringSyntaxReferences.Any(reference=>reference.SyntaxTree==anonymousMethod.SyntaxTree&&anonymousMethod.Span.Contains(reference.Span)))){
                return false;
            }
        }
        // delegate(){ ...; return x; ... }(try-catch を含む複数文)は BlockFunc で文として展開する。
        if(!IsSingleReturnBlock(anonymousMethod.Block)
            &&TryBuildBlockFunc(anonymousMethod.Block,GetAnonymousMethodParameters(anonymousMethod),delegateType,semanticModel,containingType,out var blockFunc)){
            fragment=blockFunc;
            return true;
        }
        if(!TryCreateAnonymousMethodFuncFragment(anonymousMethod,delegateType,out var spec,out var bodyExpression)){
            return false;
        }
        fragment=this.BuildInlinedFunctionFromSpec(spec,bodyExpression,bodyExpression,false,bodyExpression,ref uniqueNumber,semanticModel,containingType);
        return true;
    }

    /// <summary>
    /// メソッドグループで渡したメソッドの本体を、直接渡したラムダと同じく呼び出し側へ取り込む(利用者の判断 2026-11-14)。
    /// メソッドは書き換えられないので、呼び出し時の中身は確定している。取り込むのは、本体が式1つで、呼び出し側と同じ型にあり、
    /// 仮想でも総称でもなく、[LinqIntercept(false)] が付いていないメソッドだけ。それ以外はデリゲートのまま呼ぶ。
    /// </summary>
    private bool TryBuildInlinedMethodGroup(
        ExpressionSyntax expression,
        ITypeSymbol delegateType,
        ref int uniqueNumber,
        out FuncFragment fragment,
        SemanticModel? semanticModel,
        INamedTypeSymbol? containingType){
        fragment=null!;
        while(expression is ParenthesizedExpressionSyntax parenthesized){expression=parenthesized.Expression;}
        if(semanticModel is null||containingType is null||expression is not (IdentifierNameSyntax or MemberAccessExpressionSyntax)){return false;}
        // 受け手の式を評価しなくてよい形だけ(名前だけ・this.名前・型名.名前)。
        if(expression is MemberAccessExpressionSyntax access
            &&access.Expression is not ThisExpressionSyntax&&semanticModel.GetSymbolInfo(access.Expression).Symbol is not INamedTypeSymbol){return false;}
        if(semanticModel.GetSymbolInfo(expression).Symbol is not IMethodSymbol{MethodKind:MethodKind.Ordinary,IsGenericMethod:false,IsVirtual:false,IsAbstract:false,IsOverride:false,IsAsync:false,IsExtern:false} method
            ||!SymbolEqualityComparer.Default.Equals(method.ContainingType,containingType)
            ||method.Parameters.Any(static parameter=>parameter.RefKind!=RefKind.None||parameter.IsParams)
            ||method.DeclaringSyntaxReferences.Length!=1
            ||method.DeclaringSyntaxReferences[0].GetSyntax() is not MethodDeclarationSyntax declaration
            ||!TryGetSingleExpressionBody(declaration,out var bodyExpression)
            ||!LinqRewrite判定(method,semanticModel.Compilation)
            ||delegateType is not INamedTypeSymbol funcType||!IsInlineDelegateType(funcType)||funcType.TypeArguments.Any(ContainsAnonymousType)
            ||funcType.TypeArguments.Length-1!=method.Parameters.Length){
            return false;
        }
        var declarationModel=declaration.SyntaxTree==semanticModel.SyntaxTree?semanticModel:semanticModel.Compilation.GetSemanticModel(declaration.SyntaxTree);
        // 自分自身を使う本体は、呼び出し(Nodes(x))でもメソッドグループ(SelectMany(Nodes))でも取り込まない(取り込んでも呼び出しが残るだけで、利点が無い)。
        if(bodyExpression.DescendantNodesAndSelf().OfType<SimpleNameSyntax>()
            .Any(name=>name.Identifier.ValueText==method.Name&&SymbolEqualityComparer.Default.Equals(declarationModel.GetSymbolInfo(name).Symbol?.OriginalDefinition,method))){
            return false;
        }
        var typeArguments=funcType.TypeArguments.Select(static typeArgument=>typeArgument.ToDisplayString(完全修飾形式)).ToArray();
        var spec=new LambdaSpec(typeArguments[typeArguments.Length-1],typeArguments.Take(typeArguments.Length-1).ToArray(),
            method.Parameters.Select(static parameter=>parameter.Name).ToArray(),NormalizeExpressionText(bodyExpression.ToString()));
        // 互いに渡し合うメソッド(A の中に SelectMany(B)、B の中に SelectMany(A))は、取り込んでいる途中のものをもう一度取り込まない。
        if(!this.state.ExpandingBodies.Add(bodyExpression)){return false;}
        try{
            fragment=this.BuildInlinedFunctionFromSpec(spec,bodyExpression,bodyExpression,false,bodyExpression,ref uniqueNumber,declarationModel,containingType);
        }finally{this.state.ExpandingBodies.Remove(bodyExpression);}
        return true;
    }

    // 引数の名前・型と本体の式から、その場へ展開する関数を作る。直接のラムダ・delegate 構文・メソッドグループ・中身が確定した変数とフィールドで共通に使う。
    // 本体の中に LINQ があれば、その LINQ も展開する(InlinedScalarFunc)。
    private FuncFragment BuildInlinedFunctionFromSpec(
        LambdaSpec spec,
        ExpressionSyntax? bodyExpression,
        ExpressionSyntax anchorExpression,
        bool isStaticFunction,
        ExpressionSyntax? wrappedBodyCandidate,
        ref int uniqueNumber,
        SemanticModel? semanticModel,
        INamedTypeSymbol? containingType){
        var body = spec.Body;
        var capturedLocals = Array.Empty<(string Name,string TypeName)>();
        var hoistedLocals = Array.Empty<HoistedLocal>();
        var bodyAccessorCodes = Array.Empty<string>();
        var capturesThis = false;
        ExpressionSyntax? lambdaBodyExpr = null;
        ExpressionSyntax? originalLambdaBodyExpr = null;
        IReadOnlyCollection<ExpressionSyntax> hoistedExpressions = Array.Empty<ExpressionSyntax>();
        IReadOnlyDictionary<string,string>? hoistReplacementMap = null;
        LambdaExpressionReuse? reuse = null;
        InvocationExpressionSyntax? scalarInvocation=null;
        IMethodSymbol? scalarMethod=null;
        if(semanticModel is not null&&(lambdaBodyExpr=bodyExpression) is not null) {
            originalLambdaBodyExpr=lambdaBodyExpr;
            if(TryFindSystemLinqInvocation(lambdaBodyExpr,semanticModel,out var nestedInvocation,out var nestedMethod)){
                scalarInvocation=nestedInvocation;
                scalarMethod=nestedMethod;
            }
            if(containingType is not null) {
                // 入れ子の query は自身の走査と計測を展開する。外側のラムダの巻き上げでその境界を越えない。
                if(scalarInvocation is null&&this.state.Configuration.Hoist&&TryHoistInvariantSubexpressions(
                    lambdaBodyExpr,
                    spec.ParameterNames,
                    semanticModel,
                    containingType,
                    ref uniqueNumber,
                    out hoistReplacementMap,
                    out hoistedLocals,
                    out var hoistAccessorCodes,
                    out hoistedExpressions)) {
                    bodyAccessorCodes=hoistAccessorCodes;
                }
                var bodyCollector = new List<string>();
                if(scalarInvocation is null&&this.state.Configuration.Reuse){
                    reuse=LambdaExpressionReuse.Analyze(lambdaBodyExpr,semanticModel,hoistedExpressions,ref uniqueNumber);
                }
                string Render(ExpressionSyntax expression)=>RenderExpressionForGeneratedMethod(expression,semanticModel,containingType,bodyCollector,hoistReplacementMap);
                body=reuse is null?Render(lambdaBodyExpr):reuse.Render(lambdaBodyExpr,Render);
                bodyAccessorCodes=bodyAccessorCodes.Concat(bodyCollector).ToArray();
            }
            // source generator の生成コードを検証する。
            // lambda 自身のパラメータと暗黙の this は除外する。
            var dataFlow = semanticModel.AnalyzeDataFlow(originalLambdaBodyExpr);
            if(dataFlow?.Succeeded==true) {
                var paramSet = new HashSet<string>(spec.ParameterNames,StringComparer.Ordinal);
                var thisSymbol = dataFlow.DataFlowsIn.FirstOrDefault(sym => sym.Name=="this") as IParameterSymbol;
                capturesThis=thisSymbol is not null
                    &&SymbolReferencedOutsideHoistedExpressions(thisSymbol,originalLambdaBodyExpr!,hoistedExpressions,semanticModel);
                capturedLocals=dataFlow.DataFlowsIn
                    .Where(sym => (sym is ILocalSymbol||sym is IParameterSymbol)&&!paramSet.Contains(sym.Name)&&sym.Name!="this")
                    .Where(sym => SymbolReferencedOutsideHoistedExpressions(sym,originalLambdaBodyExpr!,hoistedExpressions,semanticModel))
                    .Select(sym => (sym.Name,sym is ILocalSymbol loc
                        ? loc.Type.ToDisplayString(完全修飾形式)
                        : ((IParameterSymbol)sym).Type.ToDisplayString(完全修飾形式)))
                    .ToArray();
                // ラムダ内の this. は Fragment struct 内では @this として参照されるため、
                // struct closure のキャプチャ変数として明示的に持ち回る。
                // 型は containingType（呼び出し元の囲み型。Full Fusion 時は呼び出し先と異なりうる）ではなく
                // 実際の暗黙 this パラメーターの型（ラムダの宣言元インスタンスの型）を用いる。
                if(capturesThis&&thisSymbol is not null) {
                    capturedLocals=capturedLocals
                        .Append(("@this",thisSymbol.Type.ToDisplayString(完全修飾形式)))
                        .ToArray();
                }
            }
        }

        var bodyLocalNames=lambdaBodyExpr is null?Array.Empty<(string Name,string BodyName)>():RenamedBodyLocals(lambdaBodyExpr);
        if(semanticModel is not null
            &&containingType is not null
            &&lambdaBodyExpr is not null
            &&scalarInvocation is not null&&scalarMethod is not null) {
            var snapshot = uniqueNumber;
            var scalarUnsafeAccessorCollector = new List<string>();
            if(呼び出し式からフラグメント生成(
                    semanticModel,
                    scalarInvocation,
                    containingType,
                    ref snapshot,
                    out var scalarFragment,
                    out var scalarStaticMethods,
                    scalarUnsafeAccessorCollector)
                &&scalarFragment is Scalar
                &&((scalarMethod.Name=="Sum"&&scalarFragment is DirectExecutionFragment)||ScalarFragmentSupportsInlineEnumeration(scalarFragment))) {
                uniqueNumber=snapshot;
                var bodyExpressionCollector = new List<string>();
                var renderedBodyExpression = this.RenderExpressionWithNestedCounters(
                    lambdaBodyExpr,
                    semanticModel,
                    containingType,
                    bodyExpressionCollector,
                    hoistReplacementMap,
                    scalarInvocation);
                var scalarExpressionCollector = new List<string>();
                var renderedScalarExpression = RenderExpressionForGeneratedMethod(
                    scalarInvocation,
                    semanticModel,
                    containingType,
                    scalarExpressionCollector,
                    hoistReplacementMap);
                InlinedScalarFunc.ProjectedAny? projectedAny=null;
                if((this.state.Configuration.EmitOptimizationStages||this.state.Target.StandaloneView is not null)
                    &&scalarMethod.Name=="Any"&&StripParentheses(lambdaBodyExpr) is ConditionalExpressionSyntax conditional
                    &&StripParentheses(conditional.WhenTrue) is InvocationExpressionSyntax first&&first.Span==scalarInvocation.Span
                    &&StripParentheses(conditional.WhenFalse) is InvocationExpressionSyntax second
                    &&semanticModel.GetSymbolInfo(second).Symbol is IMethodSymbol{Name:"Any"} other
                    &&SystemLinqEnumerableメソッド判定(other)){
                    projectedAny=new(Origin(conditional.Condition),Origin(first),Origin(second));
                }
                foreach(var (name,bodyName) in bodyLocalNames) {
                    renderedBodyExpression=GeneratedTextReferences.ReplaceName(renderedBodyExpression,name,bodyName);
                    renderedScalarExpression=GeneratedTextReferences.ReplaceName(renderedScalarExpression,name,bodyName);
                }
                return new InlinedScalarFunc(scalarFragment) {
                    ReturnTypeName=spec.ReturnTypeName,
                    ParameterTypeNames=spec.ParameterTypeNames,
                    ParameterNames=spec.ParameterNames,
                    CanGenerateMethod=false,
                    CanInlineAssign=true,
                    RequiresStatementInlining=true,
                    InlineBody=string.Empty,
                    BodyLocals=BodyLocalsRead(lambdaBodyExpr,scalarInvocation,semanticModel,bodyLocalNames),
                    BodyExpression=renderedBodyExpression,
                    PipelineStageBody=(this.state.Configuration.EmitOptimizationStages||this.state.Target.StandaloneView is not null)
                        &&TryRenderOptimizationStageExpression(lambdaBodyExpr,semanticModel,containingType,out var stageBody)?stageBody:null,
                    AnyBranches=projectedAny,
                    ScalarExpression=renderedScalarExpression,
                    ScalarReturnTypeName=semanticModel.GetTypeInfo(scalarInvocation).Type?.ToDisplayString(完全修飾形式)??scalarFragment.GetType().Name,
                    CapturedLocals=capturedLocals,
                    HoistedLocals=hoistedLocals,
                    BodyUnsafeAccessorCodes=bodyAccessorCodes
                        .Concat(scalarUnsafeAccessorCollector)
                        .Concat(bodyExpressionCollector)
                        .Concat(scalarExpressionCollector)
                        .Concat(scalarFragment.CollectAllUnsafeAccessorCodes())
                        .Distinct(StringComparer.Ordinal)
                        .ToArray(),
                    ScalarStaticMethods=scalarStaticMethods,
                    OuterParameterNames=spec.ParameterNames,
                    ContainsNoHoist=EvaluationMarkAnalysis.ContainsNoHoist(anchorExpression,semanticModel),
                };

                static PlanSourceLocation Origin(SyntaxNode syntax)=>PlanSourceLocation.Read(syntax).FirstOrDefault() is {Path:not null} origin
                    ?origin:new(syntax.SyntaxTree.FilePath,syntax.SpanStart,syntax.Span.Length);
            }

            // シーケンスを返す LINQ は SelectMany などの collection selector として有効なので、
            // スカラー Fragment 化できない場合は通常ラムダとして残す。
        }

        // キャプチャなし（this 含む）なら実質 static → struct ゼロコピーでメソッド生成可能。
        if(semanticModel is not null&&containingType is not null&&lambdaBodyExpr is not null&&this.state.Target.CounterInstrumentation){
            var nestedBodyCollector=new List<string>();
            string Render(ExpressionSyntax expression)=>this.RenderExpressionWithNestedCounters(expression,semanticModel,containingType,nestedBodyCollector,hoistReplacementMap);
            body=reuse is null?Render(lambdaBodyExpr):reuse.Render(lambdaBodyExpr,Render);
            bodyAccessorCodes=bodyAccessorCodes.Concat(nestedBodyCollector).Distinct(StringComparer.Ordinal).ToArray();
        }
        foreach(var (name,bodyName) in bodyLocalNames) {
            body=GeneratedTextReferences.ReplaceName(body,name,bodyName);
        }
        if(lambdaBodyExpr is ThrowExpressionSyntax){
            // ラムダ本体では許される throw 式を、生成先の代入や引数でも有効な条件演算子の枝に置く。
            body=$"(true?{body}:default({spec.ReturnTypeName})!)";
        }
        var canGenerateMethod = isStaticFunction
            ||(!capturesThis&&capturedLocals.Length==0);
        string? pipelineStageBody=null;
        if(hoistedLocals.Length!=0&&(this.state.Configuration.EmitOptimizationStages||this.state.Target.StandaloneView is not null)
            &&lambdaBodyExpr is not null&&semanticModel is not null&&containingType is not null
            &&TryRenderOptimizationStageExpression(lambdaBodyExpr,semanticModel,containingType,out var beforeHoist)){
            pipelineStageBody=beforeHoist;
        }
        return new LambdaFunc {
            ReturnTypeName=spec.ReturnTypeName,
            ParameterTypeNames=spec.ParameterTypeNames,
            ParameterNames=spec.ParameterNames,
            CanGenerateMethod=canGenerateMethod,
            CanInlineAssign=true,
            InlineBody=body,
            PipelineStageBody=pipelineStageBody,
            CapturedLocals=capturedLocals,
            HoistedLocals=hoistedLocals,
            BodyUnsafeAccessorCodes=bodyAccessorCodes,
            ContainsNoHoist=EvaluationMarkAnalysis.ContainsNoHoist(anchorExpression,semanticModel),
            BodyIsWrappedParameter=spec.ParameterNames.Length==1
                &&wrappedBodyCandidate is {} wrappedBody
                &&TransparentCalls.IsWrappedParameter(wrappedBody,spec.ParameterNames[0],semanticModel),
        };
    }

    // 本体の式の中で宣言する変数(パターンの変数・out var)に、このメソッドの生成コードの中で重ならない名前を割り当てる。
    // ラムダの本体は同じブロックへ並べて展開するので、別々のラムダが同じ名前を使うと、宣言が重なる。
    private static (string Name,string BodyName)[] RenamedBodyLocals(ExpressionSyntax body) {
        if(GeneratedNames.Current is not { } names) {
            return Array.Empty<(string Name,string BodyName)>();
        }
        return body.DescendantNodesAndSelf(static node => node is not AnonymousFunctionExpressionSyntax)
            .OfType<SingleVariableDesignationSyntax>().Select(static designation => designation.Identifier.ValueText).Distinct()
            .Select(name => (Name:name,BodyName:names.BodyLocal(name))).ToArray();
    }

    // body の中の、query の外で宣言した変数(パターンの変数・out var)のうち、query が読むもの。
    private static (string Name,string TypeName,string BodyName)[] BodyLocalsRead(ExpressionSyntax body,ExpressionSyntax query,SemanticModel semanticModel,(string Name,string BodyName)[] bodyNames) {
        var dataFlow=semanticModel.AnalyzeDataFlow(query);
        if(dataFlow?.Succeeded!=true) {
            return Array.Empty<(string Name,string TypeName,string BodyName)>();
        }
        string BodyName(string name) => bodyNames.FirstOrDefault(pair => pair.Name==name).BodyName??name;
        return dataFlow.DataFlowsIn.OfType<ILocalSymbol>()
            .Where(local => local.DeclaringSyntaxReferences.Any(reference => reference.SyntaxTree==body.SyntaxTree&&body.Span.Contains(reference.Span)))
            .Select(local => (local.Name,local.Type.ToDisplayString(完全修飾形式),BodyName(local.Name)))
            .ToArray();
    }

    // 本体が return 式; の1文だけの delegate 構文を、ラムダと同じ形(引数名・型・本体の式)として読む。
    private bool TryCreateAnonymousMethodFuncFragment(
        AnonymousMethodExpressionSyntax anonymousMethod,
        ITypeSymbol delegateType,
        out LambdaSpec fragment,
        out ExpressionSyntax body){
        fragment=null!;
        body=null!;
        if(anonymousMethod.Block.Statements.Count!=1
            ||anonymousMethod.Block.Statements[0] is not ReturnStatementSyntax{Expression:{} returnExpression}){
            return false;
        }
        if(delegateType is not INamedTypeSymbol funcType||!IsInlineDelegateType(funcType)||funcType.TypeArguments.Any(ContainsAnonymousType)){
            return false;
        }
        var parameters=anonymousMethod.ParameterList?.Parameters.Select(static parameter=>parameter.Identifier.ValueText).ToArray()??Array.Empty<string>();
        var typeArguments=funcType.TypeArguments.Select(static typeArgument=>typeArgument.ToDisplayString(完全修飾形式)).ToArray();
        var parameterTypeNames=typeArguments.Take(typeArguments.Length-1).ToArray();
        if(parameters.Length!=parameterTypeNames.Length){
            return false;
        }
        body=returnExpression;
        fragment=new LambdaSpec(typeArguments[typeArguments.Length-1],parameterTypeNames,parameters,NormalizeExpressionText(returnExpression.ToString()));
        return true;
    }

    /// <summary>
    /// 呼び出し時の中身が確定しているデリゲートの、元のラムダ・delegate 構文を返す(利用者の判断 2026-11-14)。
    /// 当たるのは、宣言時の初期化式のほかに代入の無い変数と、初期化式だけで決まる readonly のフィールド。
    /// 再代入のある変数と readonly でないフィールドは、呼び出し時に別のデリゲートが入っていることがあるので当たらない。
    /// </summary>
    private static bool TryGetFixedDelegateInitializer(ExpressionSyntax expression,SemanticModel model,INamedTypeSymbol? containingType,out ExpressionSyntax initializer,out SemanticModel initializerModel){
        initializer=null!;initializerModel=model;
        while(expression is ParenthesizedExpressionSyntax parenthesized){expression=parenthesized.Expression;}
        // 受け手の式を評価しなくてよい形だけ(名前だけ・this.名前・型名.名前)。
        if(expression is MemberAccessExpressionSyntax access
            &&access.Expression is not ThisExpressionSyntax&&model.GetSymbolInfo(access.Expression).Symbol is not INamedTypeSymbol){return false;}
        if(expression is not (IdentifierNameSyntax or MemberAccessExpressionSyntax)){return false;}
        var symbol=model.GetSymbolInfo(expression).Symbol;
        if(symbol is not (ILocalSymbol or IFieldSymbol{IsReadOnly:true})
            ||symbol.DeclaringSyntaxReferences.Length!=1
            ||symbol.DeclaringSyntaxReferences[0].GetSyntax() is not VariableDeclaratorSyntax{Initializer.Value:{} value} declarator){return false;}
        while(true){
            if(value is ParenthesizedExpressionSyntax inner){value=inner.Expression;continue;}
            if(value is CastExpressionSyntax cast){value=cast.Expression;continue;}
            break;
        }
        if(value is not AnonymousFunctionExpressionSyntax function){return false;}
        var compilation=model.Compilation;
        var declarationModel=declarator.SyntaxTree==model.SyntaxTree?model:compilation.GetSemanticModel(declarator.SyntaxTree);
        if(function is LambdaExpressionSyntax lambda&&IsExpansionDisabledLambda(lambda,declarationModel)){return false;}
        // フィールドに(または型・アセンブリに)[LinqIntercept(false)] があれば取り込まない。
        // 別の型のフィールドは、本体が持ち主の型の非公開のメンバーを使うことがあるので取り込まない。
        if(symbol is IFieldSymbol field&&(!LinqRewrite判定(field,compilation)||!SymbolEqualityComparer.Default.Equals(field.ContainingType,containingType))){return false;}
        IEnumerable<SyntaxNode> writers;
        if(symbol is ILocalSymbol){
            // 変数が見える範囲を含む、いちばん外側のメンバーの本体を調べる。
            var owner=declarator.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault();
            if(owner is null){return false;}
            writers=[owner];
        }else{
            // readonly のフィールドは、コンストラクターの中でだけ書き換えられる。
            writers=symbol.ContainingType.DeclaringSyntaxReferences.SelectMany(static reference=>reference.GetSyntax().DescendantNodes().OfType<ConstructorDeclarationSyntax>());
        }
        foreach(var writer in writers){
            var writerModel=writer.SyntaxTree==model.SyntaxTree?model:compilation.GetSemanticModel(writer.SyntaxTree);
            bool Refers(SyntaxNode node)=>node.DescendantNodesAndSelf().OfType<SimpleNameSyntax>()
                .Any(name=>name.Identifier.ValueText==symbol.Name&&SymbolEqualityComparer.Default.Equals(writerModel.GetSymbolInfo(name).Symbol,symbol));
            foreach(var node in writer.DescendantNodes()){
                // 代入(複合代入・分解を含む)、ref/out の引数、ref での参照があれば、中身は確定しない。
                if(node is AssignmentExpressionSyntax assignment&&Refers(assignment.Left)
                    ||node is ArgumentSyntax{RefOrOutKeyword.RawKind:not 0} argument&&Refers(argument.Expression)
                    ||node is RefExpressionSyntax reference&&Refers(reference.Expression)){
                    return false;
                }
            }
        }
        initializer=function;initializerModel=declarationModel;
        return true;
    }

    /// <summary>利用者が [LinqIntercept(false)] を付けたラムダか。付いていれば、展開せずデリゲートのまま呼ぶ。</summary>
    internal static bool IsExpansionDisabledLambda(LambdaExpressionSyntax lambda,SemanticModel model)=>
        lambda.AttributeLists.Count!=0&&model.GetOperation(lambda) is IAnonymousFunctionOperation function
        &&TryGetLinqRewriteOverride(function.Symbol.GetAttributes(),out var expand)&&!expand;

    /// <summary>生成コードへ写すラムダの頭から、属性の並びを取り除く(生成コードの中では属性の名前を解決できない)。</summary>
    internal static string StripLeadingAttributeLists(string text)=>
        System.Text.RegularExpressions.Regex.Replace(text,@"^\s*(\[[^\]]*\]\s*)+","");

    private static bool ReferencesOuterLocalFunction(AnonymousFunctionExpressionSyntax lambda,SemanticModel model){
        foreach(var name in lambda.DescendantNodes().OfType<SimpleNameSyntax>()){
            if(model.GetSymbolInfo(name).Symbol is not IMethodSymbol{MethodKind:MethodKind.LocalFunction} function){continue;}
            if(!function.DeclaringSyntaxReferences.Any(reference=>reference.SyntaxTree==lambda.SyntaxTree&&lambda.Span.Contains(reference.Span))){return true;}
        }
        return false;
    }

    /// <summary>段や終端へ渡す値(Append の要素など)を書く。匿名型の値は、列の要素と同じ組へ写す。</summary>
    internal string RenderPipelineValue(ExpressionSyntax expression,SemanticModel semanticModel,INamedTypeSymbol containingType,List<string>? unsafeAccessorCollector,
        IReadOnlyDictionary<string,string>? replacementMap=null){
        string Render(ExpressionSyntax value)=>RenderExpressionForGeneratedMethod(value,semanticModel,containingType,unsafeAccessorCollector,replacementMap);
        if(this.state.AnonymousRegistry is not{} registry||semanticModel.GetTypeInfo(expression).Type is not{} type||!ContainsAnonymousType(type)){
            return Render(expression);
        }else if(CanRenderTupleValue(expression,semanticModel,[])){
            return RenderTupleValue(expression,semanticModel,registry,Render);
        }else if(registry.ProjectAnonymousValue(type,"__value") is{} projection){
            if(StripParentheses(expression) is IdentifierNameSyntax){
                return registry.ProjectAnonymousValue(type,Render(expression))!;
            }else{
                return $"(({Render(expression)}) switch{{var __value=>{projection}}})";
            }
        }else{
            return Render(expression);
        }
    }
    /// <summary>匿名型を含む値を、その場で作る形かラムダの引数から読む形だけで書いてあり、組(ValueTuple)として書き直せるか。</summary>
    private static bool CanRenderTupleValue(ExpressionSyntax expression,SemanticModel semanticModel,IReadOnlyList<string> parameters){
        expression=StripParentheses(expression);
        if(semanticModel.GetTypeInfo(expression).Type is not{} type||!ContainsAnonymousType(type)){
            return true;
        }else{
        }
        return expression switch{
            AnonymousObjectCreationExpressionSyntax anonymous=>anonymous.Initializers.All(item=>CanRenderTupleValue(item.Expression,semanticModel,parameters)),
            ImplicitArrayCreationExpressionSyntax array=>array.Initializer.Expressions.All(item=>CanRenderTupleValue(item,semanticModel,parameters)),
            TupleExpressionSyntax tuple=>tuple.Arguments.All(item=>CanRenderTupleValue(item.Expression,semanticModel,parameters)),
            IdentifierNameSyntax identifier=>parameters.Contains(identifier.Identifier.ValueText),
            MemberAccessExpressionSyntax member=>CanRenderTupleValue(member.Expression,semanticModel,parameters)&&RootedInParameter(member.Expression),
            _=>false,
        };
        bool RootedInParameter(ExpressionSyntax receiver){
            while(receiver is MemberAccessExpressionSyntax member){
                receiver=member.Expression;
            }
            return receiver is IdentifierNameSyntax id&&parameters.Contains(id.Identifier.ValueText);
        }
    }
    /// <summary><see cref="CanRenderTupleValue"/> が真の式を、組として書く。匿名型を含まない部分は <paramref name="renderLeaf"/> で書く。</summary>
    private static string RenderTupleValue(ExpressionSyntax expression,SemanticModel semanticModel,AnonymousTupleRegistry registry,Func<ExpressionSyntax,string> renderLeaf){
        expression=StripParentheses(expression);
        string Next(ExpressionSyntax item)=>RenderTupleValue(item,semanticModel,registry,renderLeaf);
        if(expression is AnonymousObjectCreationExpressionSyntax anonymous){
            return registry.RenderAnonymousCreation(anonymous,semanticModel,Next);
        }else if(expression is ImplicitArrayCreationExpressionSyntax array
            &&semanticModel.GetTypeInfo(array).Type is{} arrayType&&ContainsAnonymousType(arrayType)){
            return "new[]{"+string.Join(",",array.Initializer.Expressions.Select(Next))+"}";
        }else if(expression is TupleExpressionSyntax tuple
            &&semanticModel.GetTypeInfo(tuple).Type is{} tupleType&&ContainsAnonymousType(tupleType)){
            return "("+string.Join(",",tuple.Arguments.Select(item=>item.NameColon?.ToString()+Next(item.Expression)))+")";
        }else{
            return renderLeaf(expression);
        }
    }

    /// <summary>
    /// delegate 型に匿名型が含まれるラムダを、匿名型→ジェネリック record struct 透過置換で
    /// 名指し可能な型へ写像し、通常の <see cref="LambdaFunc"/>（インライン展開）として構築する。
    /// source generator の生成コードを検証する。
    /// source generator の生成コードを検証する。
    /// source generator の生成コードを検証する。
    /// </summary>
    private bool TryBuildRegistryMappedLambdaFunc(
        LambdaExpressionSyntax lambda,
        ITypeSymbol delegateType,
        SemanticModel? semanticModel,
        INamedTypeSymbol? containingType,
        out FuncFragment fragment) {
        fragment=null!;
        var registry = this.state.AnonymousRegistry;
        if(registry is null||semanticModel is null||containingType is null) {
            return false;
        }
        if(delegateType is not INamedTypeSymbol funcType
            ||funcType.TypeArguments.Length==0
            ||!funcType.TypeArguments.Any(ContainsAnonymousType)
            ||!IsInlineDelegateType(funcType)) {
            return false;
        }
        if(!TryGetLambdaExpressionBody(lambda,out var body)) {
            return false;
        }

        var parameters = GetLambdaParameters(lambda);
        var paramTypeSyms = funcType.TypeArguments.Take(funcType.TypeArguments.Length-1).ToArray();
        if(parameters.Count!=paramTypeSyms.Length) {
            return false;
        }
        var returnTypeSym = funcType.TypeArguments[funcType.TypeArguments.Length-1];

        var strippedBody = StripParentheses(body);
        if(ContainsAnonymousType(returnTypeSym)&&!CanRenderTupleValue(strippedBody,semanticModel,parameters)){
            return false;
        }

        var parameterTypeNames = paramTypeSyms.Select(registry.ResolveClosedName).ToArray();
        var returnTypeName = registry.ResolveClosedName(returnTypeSym);

        var bodyCollector = new List<string>();
        var bodyText=RenderTupleValue(strippedBody,semanticModel,registry,expression=>
            AnonymousTupleRegistry.RewriteMembers(expression,semanticModel,this.RenderExpressionWithNestedCounters(expression,semanticModel,containingType,bodyCollector)));
        var capturedLocals = Array.Empty<(string Name,string TypeName)>();
        var capturesThis = false;
        var dataFlow = semanticModel.AnalyzeDataFlow(body);
        if(dataFlow?.Succeeded==true) {
            var paramSet = new HashSet<string>(parameters,StringComparer.Ordinal);
            var thisSymbol = dataFlow.DataFlowsIn.FirstOrDefault(sym => sym.Name=="this") as IParameterSymbol;
            capturesThis=thisSymbol is not null;
            capturedLocals=dataFlow.DataFlowsIn
                .Where(sym => (sym is ILocalSymbol||sym is IParameterSymbol)&&!paramSet.Contains(sym.Name)&&sym.Name!="this")
                .Select(sym => (sym.Name,sym is ILocalSymbol loc
                    ? loc.Type.ToDisplayString(完全修飾形式)
                    : ((IParameterSymbol)sym).Type.ToDisplayString(完全修飾形式)))
                .ToArray();
            // ラムダ内の this. は Fragment struct 内では @this として参照されるため、
            // 実際の暗黙 this パラメーターの型（ラムダの宣言元インスタンスの型）でキャプチャする。
            if(thisSymbol is not null) {
                capturedLocals=capturedLocals
                    .Append(("@this",thisSymbol.Type.ToDisplayString(完全修飾形式)))
                    .ToArray();
            }
        }

        var canGenerateMethod = lambda.Modifiers.Any(SyntaxKind.StaticKeyword)
            ||(!capturesThis&&capturedLocals.Length==0);

        fragment=new LambdaFunc {
            ReturnTypeName=returnTypeName,
            ParameterTypeNames=parameterTypeNames,
            ParameterNames=parameters.ToArray(),
            CanGenerateMethod=canGenerateMethod,
            CanInlineAssign=true,
            InlineBody=bodyText,
            CapturedLocals=capturedLocals,
            BodyUnsafeAccessorCodes=bodyCollector.ToArray(),
            ContainsNoHoist=EvaluationMarkAnalysis.ContainsNoHoist(lambda,semanticModel),
            TupleHashMembers=AnonymousTupleRegistry.HashMembers(returnTypeSym),
            ExecutionNote="[中間値] 匿名型の内部受渡しをValueTupleへ展開。外部署名は元の型を使用。",
        };
        return true;
    }

    /// <summary>
    /// source generator の生成コードを検証する。
    /// <see cref="AnonymousDelegateFuncFragment"/> として構築する。
    /// <br/>対象: 引数が struct record に置換済みで、戻り値は実際の匿名型を返す必要がある「出口ステップ」。
    /// <br/>例1: GroupBy key selector <c>p=&gt;p</c> (identity) → <c>(struct_rec p)=&gt;new{p.field,...}</c>
    /// <br/>例2: GroupBy element selector <c>p=&gt;new{{x=p}}</c> → <c>(struct_rec p)=&gt;new{{x=new{{p.field,...}}}}</c>
    /// </summary>
    private bool TryBuildAnonExitDelegateFuncFragment(
        LambdaExpressionSyntax lambda,
        ITypeSymbol delegateType,
        ref int uniqueNumber,
        out FuncFragment fragment,
        SemanticModel? semanticModel,
        INamedTypeSymbol? containingType) {
        fragment=null!;
        var registry = this.state.AnonymousRegistry;
        if(registry is null||semanticModel is null||containingType is null) {
            return false;
        }
        if(delegateType is not INamedTypeSymbol funcType
            ||funcType.TypeArguments.Length==0
            ||!IsInlineDelegateType(funcType)) {
            return false;
        }
        var paramTypeSyms = funcType.TypeArguments.Take(funcType.TypeArguments.Length-1).ToArray();
        var returnTypeSym = funcType.TypeArguments[funcType.TypeArguments.Length-1];
        // このパスは: 戻り値が匿名型の identity lambda (p=>p) など、
        // TryBuildRegistryMappedLambdaFunc が struct record ファクトリへ変換できなかった場合に限定する。
        if(!ContainsAnonymousType(returnTypeSym)) {
            return false;
        }
        if(!TryGetLambdaExpressionBody(lambda,out var body)) {
            return false;
        }
        var parameters = GetLambdaParameters(lambda);
        if(parameters.Count!=paramTypeSyms.Length) {
            return false;
        }
        var strippedBody = StripParentheses(body);
        // identity: p=>p → 戻り値の匿名型全体を struct record のメンバーから再構成する。
        if(strippedBody is not IdentifierNameSyntax identId||!parameters.Contains(identId.Identifier.ValueText)) {
            return false;
        }
        var bodyCollector = new List<string>();
        var bodyText = registry.ReconstructAnonymousCreation(returnTypeSym,identId.Identifier.ValueText);
        var paramTypeNames = paramTypeSyms.Select(registry.ResolveClosedName).ToArray();
        // キャプチャローカルを収集する。
        var capturedLocals = Array.Empty<(string Name,string TypeName)>();
        var dataFlow = semanticModel.AnalyzeDataFlow(body);
        if(dataFlow?.Succeeded==true) {
            var paramSet = new HashSet<string>(parameters,StringComparer.Ordinal);
            capturedLocals=dataFlow.DataFlowsIn
                .Where(sym => (sym is ILocalSymbol||sym is IParameterSymbol)&&!paramSet.Contains(sym.Name)&&sym.Name!="this")
                .Select(sym => (sym.Name,sym is ILocalSymbol loc
                    ? loc.Type.ToDisplayString(完全修飾形式)
                    : ((IParameterSymbol)sym).Type.ToDisplayString(完全修飾形式)))
                .ToArray();
        }
        // 引数を struct record 型で明示したラムダ式を組み立てて、デリゲートとして格納する。
        var paramDecls = parameters.Zip(paramTypeNames,(n,t) => $"{t} {n}");
        var delegateLambda = $"({string.Join(",",paramDecls)})=>{bodyText}";
        var allTypeNames = paramTypeNames.Append("TResult");
        var delegateTypeName2 = $"global::System.Func<{string.Join(",",allTypeNames)}>";
        var delegateFieldName = $"_anonExitDel{uniqueNumber++}";
        fragment=new AnonymousDelegateFuncFragment(delegateTypeName2,delegateFieldName,delegateLambda) {
            ReturnTypeName="TResult",
            ParameterTypeNames=paramTypeNames,
            ParameterNames=parameters.ToArray(),
            CanGenerateMethod=false,
            CapturedLocals=capturedLocals,
            BodyUnsafeAccessorCodes=bodyCollector.ToArray(),
            ContainsNoHoist=EvaluationMarkAnalysis.ContainsNoHoist(lambda,semanticModel),
        };
        return true;
    }

    private InvalidOperationException LambdaInlineException(
        LambdaExpressionSyntax lambda,
        SemanticModel? semanticModel,
        string reason,
        InvocationExpressionSyntax? linqInvocation = null) {
        var linqText = linqInvocation is not null
            ? NormalizeExpressionText(linqInvocation.ToString())
            : semanticModel is not null&&TryFindSystemLinqInvocation(lambda,semanticModel,out var foundInvocation,out _)
                ? NormalizeExpressionText(foundInvocation.ToString())
                : NormalizeExpressionText(lambda.ToString());
        return new InvalidOperationException($"ラムダ式をインライン展開できませんでした。LINQ: '{linqText}'。理由: {reason}");
    }

    // 直接実行できないスカラー subquery に、単一結果 enumerator の経路があるかを判定する。
    // 入れ子 Sum の DirectExecutionFragment は別に許可し、enumerator 式を要求せず文として展開する。
    private bool ScalarFragmentSupportsInlineEnumeration(Fragment scalarFragment) {
        try {
            _=scalarFragment.GetEnumeratorExpression;
            return true;
        } catch(NotSupportedException) {
            return false;
        }
    }
    /// <summary>
    /// <c>text?.Where(…).ToArray()</c> のように、受け手をたどると <c>?.</c> の続きに着く呼び出しか。
    /// 受け手だけを取り出すと式にならず、null のときは後ろの呼び出しも評価しないので、<c>text?.Any()</c> と同じく元の呼び出しのまま残す。
    /// </summary>
    internal static bool ContinuesConditionalAccess(InvocationExpressionSyntax invocation) {
        ExpressionSyntax? receiver=invocation;
        while(receiver is not null) {
            switch(receiver) {
                case MemberBindingExpressionSyntax or ElementBindingExpressionSyntax:
                    return true;
                case InvocationExpressionSyntax call:
                    receiver=call.Expression;
                    break;
                case MemberAccessExpressionSyntax member:
                    receiver=member.Expression;
                    break;
                case ElementAccessExpressionSyntax element:
                    receiver=element.Expression;
                    break;
                case PostfixUnaryExpressionSyntax suppress:
                    receiver=suppress.Operand;
                    break;
                default:
                    receiver=null;
                    break;
            }
        }
        return false;
    }
    /// <summary>展開せず、元の System.Linq の呼び出しのまま残す呼び出しか。</summary>
    internal static bool StaysSystemCall(InvocationExpressionSyntax invocation,SemanticModel semanticModel) =>
        ContinuesConditionalAccess(invocation)||SystemEvaluationAnalysis.IsKept(invocation,semanticModel);

    private bool TryFindSystemLinqInvocation(
        SyntaxNode node,
        SemanticModel semanticModel,
        out InvocationExpressionSyntax invocation,
        out IMethodSymbol method) {
        foreach(var candidate in node.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()) {
            if(semanticModel.GetSymbolInfo(candidate).Symbol is IMethodSymbol candidateMethod
                &&SystemLinqEnumerableメソッド判定(candidateMethod)
                &&!StaysSystemCall(candidate,semanticModel)) {
                invocation=candidate;
                method=candidateMethod;
                return true;
            }
        }

        invocation=null!;
        method=null!;
        return false;
    }

    internal static List<string> 未対応Enumerableメソッド一覧取得(Linq傍受対象型 target) {
        // ローカルメソッド全体を再構成する前に、Fragment クラス自体が存在しない Enumerable メソッド名を列挙する。
        // 「System.Linq.Enumerable を含むメソッドは全部 intercept する」が前提なので、
        // 未対応メソッドは target から落とすのではなく、生成 interceptor から例外で見えるようにする。
        return target.LinqAnalysis.UnsupportedMethods.ToList();
    }

    internal static bool Enumerableメソッドがフラグメント対応済みか(string methodName)
       => methodName=="Any"||methodName=="TryGetNonEnumeratedCount"||IsKnownEnumerableRootMethod(methodName)||OperatorRegistry.IsKnownEnumerableMethodName(methodName);

    internal static bool IsKnownEnumerableRootMethod(string methodName) => OperatorRegistry.IsRootMethodName(methodName);

    internal static bool IsKnownEnumerableRootMethod(IMethodSymbol method) =>
        method.ContainingType.ToDisplayString()=="System.Linq.Enumerable"
        &&OperatorRegistry.IsRootMethodName(method.Name);

    private Enumerable CreateRootEnumerableFragment(string sourceExpression,string elementType,string enumeratorTypeName,bool useEnumerableInterface,int 番号) {
        return new Root(
            番号,
            sourceExpression,
            elementType,
            enumeratorTypeName,
            useEnumerableInterface);
    }

    private bool TryBuildKnownEnumerableRoot(
        SemanticModel semanticModel,
        ExpressionSyntax expression,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        out Enumerable fragment,
        List<string>? unsafeAccessorCollector,
        IReadOnlyDictionary<string,string>? replacementMap = null) {
        fragment=null!;
        if(expression is not InvocationExpressionSyntax invocation
            ||semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method) {
            return false;
        }

        if(TryBuildKnownEnumerableRootFromSystemInvocation(
            semanticModel,
            invocation,
            method.ReducedFrom??method,
            containingType,
            ref uniqueNumber,
            out fragment,
            unsafeAccessorCollector,
            replacementMap)) {
            return true;
        }

        return TryBuildKnownEnumerableRootFromOrdinaryMethod(
            semanticModel,
            invocation,
            method,
            containingType,
            ref uniqueNumber,
            out fragment,
            unsafeAccessorCollector,
            replacementMap);
    }

    private bool TryBuildKnownEnumerableRootFromSystemInvocation(
        SemanticModel semanticModel,
        InvocationExpressionSyntax invocation,
        IMethodSymbol method,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        out Enumerable fragment,
        List<string>? unsafeAccessorCollector,
        IReadOnlyDictionary<string,string>? replacementMap) {
        fragment=null!;
        if(method.ContainingType.ToDisplayString()!="System.Linq.Enumerable"
            ||!OperatorRegistry.IsRootMethodName(method.Name)) {
            return false;
        }

        if(HasReorderedRangeArguments(invocation,method)) {
            // 名前付き引数は束縛先と記述順の両方を保持する。
            fragment=new Root(uniqueNumber++,
                RenderExpressionForGeneratedMethod(invocation,semanticModel,containingType,unsafeAccessorCollector,replacementMap),
                "int","global::System.Collections.Generic.IEnumerator<int>",true) {
                SourceContainsNoHoist=EvaluationMarkAnalysis.ContainsNoHoist(invocation,semanticModel),
            };
            return true;
        }

        var context = new RootFactoryContext(
            semanticModel,
            invocation,
            method,
            containingType,
            uniqueNumber,
            unsafeAccessorCollector,
            replacementMap,
            this);
        if(!OperatorRegistry.TryCreateRoot(context,out fragment)) {
            return false;
        }
        uniqueNumber=context.UniqueNumber;
        return true;
    }

    private bool TryBuildKnownEnumerableRootFromOrdinaryMethod(
        SemanticModel semanticModel,
        InvocationExpressionSyntax invocation,
        IMethodSymbol method,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        out Enumerable fragment,
        List<string>? unsafeAccessorCollector,
        IReadOnlyDictionary<string,string>? outerReplacementMap = null) {
        fragment=null!;
        var definition = method.ReducedFrom??method;
        if(definition.ContainingType.Name=="UnorderedGuard") {
            return false;
        }
        if(definition.MethodKind!=MethodKind.Ordinary
            ||!CanInlineOrdinaryEnumerableRootMethod(definition)
            ||definition.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not MethodDeclarationSyntax methodSyntax
            ||invocation.ArgumentList.Arguments.Any(argument => !argument.RefKindKeyword.IsKind(SyntaxKind.None))
            ||!TryGetSingleExpressionBody(methodSyntax,out var bodyExpression)) {
            return false;
        }

        List<string> actualArguments;
        if(definition.IsExtensionMethod
            &&invocation.Expression is MemberAccessExpressionSyntax extensionMemberAccess
            &&invocation.ArgumentList.Arguments.Count<definition.Parameters.Length) {
            if(!TryCreateExtensionActualArgumentList(
                definition,
                invocation,
                extensionMemberAccess,
                semanticModel,
                containingType,
                unsafeAccessorCollector,
                outerReplacementMap,
                out actualArguments)) {
                return false;
            }
        } else if(!TryCreateOrdinaryActualArgumentList(
            method,
            invocation,
            semanticModel,
            containingType,
            unsafeAccessorCollector,
            outerReplacementMap,
            out actualArguments)) {
            return false;
        }

        var bodySemanticModel = semanticModel.Compilation.GetSemanticModel(methodSyntax.SyntaxTree);
        var replacementMap = BuildInlineEnumerableRootReplacementMap(
            definition,
            invocation,
            methodSyntax,
            bodyExpression,
            bodySemanticModel,
            semanticModel,
            containingType,
            actualArguments,
            unsafeAccessorCollector);

        if(TryBuildTransparentParameterEnumerableRoot(
            semanticModel,
            invocation,
            definition,
            containingType,
            bodyExpression,
            bodySemanticModel,
            ref uniqueNumber,
            out fragment,
            unsafeAccessorCollector,
            outerReplacementMap)) {
            return true;
        }

        if(bodyExpression is InvocationExpressionSyntax bodyInvocation
            &&bodySemanticModel.GetSymbolInfo(bodyInvocation).Symbol is IMethodSymbol bodyMethod
            &&bodyMethod.ContainingType.ToDisplayString()=="System.Linq.Enumerable") {
            return TryBuildKnownEnumerableRootFromSystemInvocation(
                bodySemanticModel,
                bodyInvocation,
                bodyMethod,
                definition.ContainingType,
                ref uniqueNumber,
                out fragment,
                unsafeAccessorCollector,
                replacementMap);
        }

        if(bodyExpression is CollectionExpressionSyntax collectionExpression) {
            return TryBuildKnownEnumerableRootFromCollectionExpression(
                bodySemanticModel,
                collectionExpression,
                definition,
                definition.ContainingType,
                ref uniqueNumber,
                out fragment,
                unsafeAccessorCollector,
                replacementMap);
        }

        return false;
    }

    private bool CanInlineOrdinaryEnumerableRootMethod(IMethodSymbol method) {
        if(method.IsAbstract) {
            return false;
        }

        if(method.IsVirtual||method.IsOverride) {
            return method.IsSealed||method.ContainingType.IsSealed;
        }

        return true;
    }

    private bool TryBuildTransparentParameterEnumerableRoot(
        SemanticModel invocationSemanticModel,
        InvocationExpressionSyntax invocation,
        IMethodSymbol methodDefinition,
        INamedTypeSymbol invocationContainingType,
        ExpressionSyntax bodyExpression,
        SemanticModel bodySemanticModel,
        ref int uniqueNumber,
        out Enumerable fragment,
        List<string>? unsafeAccessorCollector,
        IReadOnlyDictionary<string,string>? replacementMap) {
        fragment=null!;
        bodyExpression=StripParenthesesForRootInlining(bodyExpression);
        if(bodyExpression is not IdentifierNameSyntax identifier
            ||bodySemanticModel.GetSymbolInfo(identifier).Symbol is not IParameterSymbol parameter) {
            return false;
        }

        var parameterIndex = -1;
        for(var i = 0;i<methodDefinition.Parameters.Length;i++) {
            if(SymbolEqualityComparer.Default.Equals(methodDefinition.Parameters[i],parameter)
                ||methodDefinition.Parameters[i].Name==parameter.Name) {
                parameterIndex=i;
                break;
            }
        }
        if(parameterIndex<0
            ||!TryGetInvocationArgumentExpression(methodDefinition,invocation,parameterIndex,out var sourceExpression)) {
            return false;
        }

        return TryBuildEnumerableRootFromExpressionWithReplacement(
            invocationSemanticModel,
            sourceExpression,
            invocationContainingType,
            ref uniqueNumber,
            out fragment,
            unsafeAccessorCollector,
            replacementMap);
    }

    internal static bool TryGetInvocationArgumentExpression(
        IMethodSymbol methodDefinition,
        InvocationExpressionSyntax invocation,
        int parameterIndex,
        out ExpressionSyntax expression) {
        expression=null!;
        if(parameterIndex<0||parameterIndex>=methodDefinition.Parameters.Length) {
            return false;
        }

        var hasReducedExtensionReceiver =
            methodDefinition.IsExtensionMethod
            &&invocation.Expression is MemberAccessExpressionSyntax
            &&invocation.ArgumentList.Arguments.Count<methodDefinition.Parameters.Length;
        if(hasReducedExtensionReceiver
            &&parameterIndex==0
            &&invocation.Expression is MemberAccessExpressionSyntax extensionMemberAccess) {
            expression=extensionMemberAccess.Expression;
            return true;
        }

        var nextParameterIndex = hasReducedExtensionReceiver ? 1 : 0;
        foreach(var argument in invocation.ArgumentList.Arguments) {
            var targetParameterIndex = -1;
            if(argument.NameColon is { Name.Identifier.ValueText: var argumentName }) {
                for(var i = 0;i<methodDefinition.Parameters.Length;i++) {
                    if(methodDefinition.Parameters[i].Name==argumentName) {
                        targetParameterIndex=i;
                        break;
                    }
                }
            } else {
                targetParameterIndex=nextParameterIndex++;
            }

            if(targetParameterIndex==parameterIndex) {
                expression=argument.Expression;
                return true;
            }
        }

        return false;
    }

    private ExpressionSyntax StripParenthesesForRootInlining(ExpressionSyntax expression) {
        while(expression is ParenthesizedExpressionSyntax parenthesized) {
            expression=parenthesized.Expression;
        }

        return expression;
    }

    private bool TryGetEnumerableElementTypeForRootInlining(ITypeSymbol? type,out ITypeSymbol elementType,out bool useEnumerableInterface) {
        switch(type) {
            case IArrayTypeSymbol arrayType:
                elementType=arrayType.ElementType;
                useEnumerableInterface=true;
                return true;
            case INamedTypeSymbol namedType when IsIEnumerableType(namedType)&&namedType.TypeArguments.Length==1:
                elementType=namedType.TypeArguments[0];
                useEnumerableInterface=true;
                return true;
            case INamedTypeSymbol namedType:
                var enumerableInterface = namedType.AllInterfaces.FirstOrDefault(candidate => IsIEnumerableType(candidate)&&candidate.TypeArguments.Length==1);
                if(enumerableInterface is not null) {
                    elementType=enumerableInterface.TypeArguments[0];
                    useEnumerableInterface=false;
                    return true;
                }
                break;
        }

        elementType=null!;
        useEnumerableInterface=false;
        return false;
    }

    private (string? typeName,bool isDuckTyping) GetConcreteEnumeratorTypeForRootInlining(ITypeSymbol? sourceType,ITypeSymbol elementType,bool useEnumerableInterface) {
        if(useEnumerableInterface||sourceType is not INamedTypeSymbol namedSource) {
            return (null,false);
        }

        var getEnumerator = namedSource.GetMembers("GetEnumerator")
            .OfType<IMethodSymbol>()
            .FirstOrDefault(m =>
                m.Parameters.IsEmpty
                &&m.DeclaredAccessibility==Accessibility.Public
                &&m.MethodKind!=MethodKind.ExplicitInterfaceImplementation
                &&!m.IsStatic);
        // クラスの列挙子は struct 制約に渡せないので使わない(具象エニュメレータ型名取得 と同じ決まり)。
        if(getEnumerator is null
            ||getEnumerator.ReturnType is not INamedTypeSymbol{IsValueType:true} returnType) {
            return (null,false);
        }

        var typeName = returnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var implementsIEnumerator = returnType.AllInterfaces.Any(i =>
            i.ContainingNamespace?.ToDisplayString()=="System.Collections.Generic"
            &&i.MetadataName=="IEnumerator`1"
            &&i.TypeArguments.Length==1
            &&SymbolEqualityComparer.Default.Equals(i.TypeArguments[0],elementType));
        return (typeName,isDuckTyping: !implementsIEnumerator);
    }

    private string RenderExpressionForRootInlining(
        ExpressionSyntax expression,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        List<string>? unsafeAccessorCollector,
        IReadOnlyDictionary<string,string>? replacementMap) {
        var text = RenderExpressionForGeneratedMethod(expression,semanticModel,containingType,unsafeAccessorCollector);
        return ApplyExpressionReplacementMap(text,replacementMap);
    }

    internal bool TryBuildEnumerableRootFromExpressionWithReplacement(
        SemanticModel semanticModel,
        ExpressionSyntax expression,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        out Enumerable fragment,
        List<string>? unsafeAccessorCollector,
        IReadOnlyDictionary<string,string>? replacementMap) {
        fragment=null!;
        expression=StripParenthesesForRootInlining(expression);
        if(TryBuildKnownEnumerableRoot(semanticModel,expression,containingType,ref uniqueNumber,out fragment,unsafeAccessorCollector,replacementMap)) {
            return true;
        }

        var typeInfo = semanticModel.GetTypeInfo(expression);
        var expressionType = typeInfo.Type??typeInfo.ConvertedType;
        if(!TryGetEnumerableElementTypeForRootInlining(expressionType,out var elementType,out var useEnumerableInterface)) {
            if(IsNonGenericIEnumerableType(expressionType)) {
                fragment=new NonGenericRoot(
                    uniqueNumber++,
                    RenderExpressionForRootInlining(expression,semanticModel,containingType,unsafeAccessorCollector,replacementMap)) {
                    SourceContainsNoHoist=EvaluationMarkAnalysis.ContainsNoHoist(expression,semanticModel),
                };
                return true;
            }

            return false;
        }

        var elementTypeName = elementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var (concreteEnumeratorTypeName,isDuckTyping)=GetConcreteEnumeratorTypeForRootInlining(expressionType,elementType,useEnumerableInterface);
        var enumeratorTypeName = concreteEnumeratorTypeName
            ??$"global::System.Collections.Generic.IEnumerator<{elementTypeName}>";
        var effectiveUseEnumerableInterface = useEnumerableInterface||concreteEnumeratorTypeName is null;
        var sourceExpression = RenderExpressionForRootInlining(expression,semanticModel,containingType,unsafeAccessorCollector,replacementMap);
        ResolveDatabaseTableSource(expression,semanticModel,ref expressionType,ref sourceExpression);
        var number = uniqueNumber++;
        fragment=CreateSourceRoot(
            expressionType,
            number,
            sourceExpression,
            elementTypeName,
            enumeratorTypeName,
            concreteEnumeratorTypeName,
            isDuckTyping,
            effectiveUseEnumerableInterface);
        fragment.SourceContainsNoHoist=EvaluationMarkAnalysis.ContainsNoHoist(expression,semanticModel);
        return true;
    }

    private Enumerable CreateSourceRoot(
        ITypeSymbol? expressionType,
        int number,
        string sourceExpression,
        string elementTypeName,
        string enumeratorTypeName,
        string? concreteEnumeratorTypeName,
        bool isDuckTyping,
        bool useEnumerableInterface) {
        if(expressionType is IArrayTypeSymbol) {
            return new ArrayRoot(number,sourceExpression,elementTypeName);
        }
        if(IsListType(expressionType)) {
            return new ListRoot(number,sourceExpression,elementTypeName);
        }
        if(IsTransactionRowsType(expressionType,out _)){
            return new TransactionRowsRoot(number,sourceExpression,elementTypeName,enumeratorTypeName,((INamedTypeSymbol)expressionType!).TypeArguments[0].ToDisplayString(完全修飾形式));
        }
        if(IsDatabaseTableType(expressionType)){
            return new DatabaseRowsRoot(number,"("+sourceExpression+").GetQueryRows()",elementTypeName,enumeratorTypeName);
        }
        if(IsDatabaseRowsType(expressionType)){
            return new DatabaseRowsRoot(number,sourceExpression,elementTypeName,enumeratorTypeName);
        }
        if(IsTransactionCollectionType(expressionType)){
            return new TransactionRowsRoot(number,"("+sourceExpression+").Rows",elementTypeName,enumeratorTypeName,((INamedTypeSymbol)expressionType!).TypeArguments[0].ToDisplayString(完全修飾形式));
        }
        if(IsDatabaseDirectSetType(expressionType,out _)) {
            return new DatabaseDirectSetRoot(number,sourceExpression,elementTypeName,enumeratorTypeName);
        }
        if(IsPartitionedSetType(expressionType,out _)) {
            return new PartitionedSetRoot(number,sourceExpression,elementTypeName,enumeratorTypeName);
        }
        if(IsTsavoriteParallelSetType(expressionType,out _)) {
            return new TsavoriteParallelSetRoot(number,sourceExpression,elementTypeName,enumeratorTypeName);
        }
        if(IsTsavoriteParallelHashSetType(expressionType,out _)) {
            return new TsavoriteParallelHashSetRoot(number,sourceExpression,elementTypeName,enumeratorTypeName);
        }
        if(IsTsavoriteConcreteSetType(expressionType,out _)) {
            return new TsavoriteSetRoot(number,sourceExpression,elementTypeName,enumeratorTypeName);
        }
        if(IsTsavoriteConcreteHashSetType(expressionType,out _)) {
            return new TsavoriteHashSetRoot(number,sourceExpression,elementTypeName,enumeratorTypeName);
        }
        if(IsPersistedConcreteListType(expressionType,out _)) {
            return new RandomAccessListRoot(number,sourceExpression,elementTypeName);
        }
        if(IsPersistedConcreteSetType(expressionType,out _)) {
            return new PersistedSetRoot(number,sourceExpression,elementTypeName,enumeratorTypeName);
        }
        if(isDuckTyping&&concreteEnumeratorTypeName is not null) {
            return new DuckTypingRoot(number,sourceExpression,elementTypeName,concreteEnumeratorTypeName);
        }
        return CreateRootEnumerableFragment(sourceExpression,elementTypeName,enumeratorTypeName,useEnumerableInterface,number);
    }

    private bool TryBuildKnownEnumerableRootFromCollectionExpression(
        SemanticModel semanticModel,
        CollectionExpressionSyntax collectionExpression,
        IMethodSymbol method,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        out Enumerable fragment,
        List<string>? unsafeAccessorCollector,
        IReadOnlyDictionary<string,string>? replacementMap) {
        fragment=null!;
        if(!TryGetCollectionExpressionElementType(method.ReturnType,out var elementType)) {
            return false;
        }

        var elementTypeName = elementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if(collectionExpression.Elements.Count==0) {
            fragment=new EmptyRoot(uniqueNumber++,elementTypeName);
            return true;
        }

        if(collectionExpression.Elements.Count==1
            &&collectionExpression.Elements[0] is ExpressionElementSyntax { Expression: var elementExpression }) {
            fragment=new RepeatRoot(
                uniqueNumber++,
                RenderExpressionForGeneratedMethod(elementExpression,semanticModel,containingType,unsafeAccessorCollector,replacementMap),
                "1",
                elementTypeName);
            return true;
        }

        return false;
    }

    private bool TryGetCollectionExpressionElementType(ITypeSymbol type,out ITypeSymbol elementType) {
        switch(type) {
            case IArrayTypeSymbol arrayType:
                elementType=arrayType.ElementType;
                return true;
            case INamedTypeSymbol namedType when IsIEnumerableType(namedType)&&namedType.TypeArguments.Length==1:
                elementType=namedType.TypeArguments[0];
                return true;
            case INamedTypeSymbol namedType:
                var enumerableInterface = namedType.AllInterfaces.FirstOrDefault(candidate => IsIEnumerableType(candidate)&&candidate.TypeArguments.Length==1);
                if(enumerableInterface is not null) {
                    elementType=enumerableInterface.TypeArguments[0];
                    return true;
                }
                break;
        }

        elementType=null!;
        return false;
    }

    private bool TryGetSingleExpressionBody(MethodDeclarationSyntax methodSyntax,out ExpressionSyntax expression) {
        if(methodSyntax.ExpressionBody is { Expression: var expressionBody }) {
            expression=expressionBody;
            return true;
        }

        if(methodSyntax.Body is { } bodySyntax
            &&bodySyntax.Statements.Count==1
            &&bodySyntax.Statements[0] is ReturnStatementSyntax { Expression: { } returnExpression }) {
            expression=returnExpression;
            return true;
        }

        expression=null!;
        return false;
    }

    private Dictionary<string,string> BuildInlineEnumerableRootReplacementMap(
        IMethodSymbol method,
        InvocationExpressionSyntax invocation,
        MethodDeclarationSyntax methodSyntax,
        ExpressionSyntax bodyExpression,
        SemanticModel bodySemanticModel,
        SemanticModel invocationSemanticModel,
        INamedTypeSymbol invocationContainingType,
        IReadOnlyList<string> actualArguments,
        List<string>? unsafeAccessorCollector) {
        var replacementMap = new Dictionary<string,string>(StringComparer.Ordinal);
        for(var i = 0;i<method.Parameters.Length&&i<actualArguments.Count;i++) {
            replacementMap[method.Parameters[i].Name]=actualArguments[i];
        }

        var receiverText = GetInlineEnumerableRootReceiverText(
            invocation,
            invocationSemanticModel,
            invocationContainingType,
            unsafeAccessorCollector);
        foreach(var identifier in bodyExpression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()) {
            if(identifier.Parent is MemberAccessExpressionSyntax { Name: var name }&&name==identifier) {
                continue;
            }

            if(bodySemanticModel.GetSymbolInfo(identifier).Symbol is IFieldSymbol field
                &&!field.IsStatic
                &&!CanAccessFromGeneratedCode(field)) {
                replacementMap[identifier.Identifier.ValueText]=RenderFieldAccessorCall(field,receiverText,unsafeAccessorCollector);
            }
        }

        foreach(var memberAccess in bodyExpression.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>()) {
            if(bodySemanticModel.GetSymbolInfo(memberAccess).Symbol is IFieldSymbol field
                &&!field.IsStatic
                &&!CanAccessFromGeneratedCode(field)) {
                var memberText = NormalizeExpressionText(memberAccess.ToString());
                replacementMap[memberText]=RenderFieldAccessorCall(field,receiverText,unsafeAccessorCollector);
            }
        }

        return replacementMap;
    }

    private string GetInlineEnumerableRootReceiverText(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        List<string>? unsafeAccessorCollector) {
        return invocation.Expression is MemberAccessExpressionSyntax memberAccess
            ? RenderExpressionForGeneratedMethod(memberAccess.Expression,semanticModel,containingType,unsafeAccessorCollector)
            : "@this";
    }

    private string RenderFieldAccessorCall(IFieldSymbol field,string receiverText,List<string>? unsafeAccessorCollector) {
        var accessorName = $"__Field_{SanitizeIdentifier(field.ContainingType.Name)}_{SanitizeIdentifier(field.Name)}";
        var targetTypeName = field.ContainingType.ToDisplayString(完全修飾形式);
        var fieldTypeName = field.Type.ToDisplayString(完全修飾形式);
        var accessorCode = $"[global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = \"{field.Name}\")]\nprivate extern ref {fieldTypeName} {accessorName}({targetTypeName} @this);";
        unsafeAccessorCollector?.Add(accessorCode);
        return $"{accessorName}({receiverText})";
    }

    // ブロックが「単一の値付き return 文だけ」かどうか。これに該当するものは式インライン（LambdaFunc）で扱う。
    private bool IsSingleReturnBlock(BlockSyntax block) =>
        block.Statements.Count==1&&block.Statements[0] is ReturnStatementSyntax { Expression: not null };

    /// <summary><c>delegate(params) {}</c> のパラメータ名リストを返す。引数リストがない場合は空リスト。</summary>
    private List<string> GetAnonymousMethodParameters(AnonymousMethodExpressionSyntax anonymousMethod) =>
        anonymousMethod.ParameterList?.Parameters
            .Select(parameter => parameter.Identifier.ValueText)
            .ToList()??new List<string>();

    // 既にscalar Fragmentで展開する式以外は元の実行形を維持し、bare queryのdelegate計測だけを加える。
    private string RenderExpressionWithNestedCounters(
        ExpressionSyntax expression,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        List<string> unsafeAccessors,
        IReadOnlyDictionary<string,string>? replacementMap=null,
        InvocationExpressionSyntax? excludedInvocation=null){
        if(!this.state.Target.CounterInstrumentation){
            return RenderExpressionForGeneratedMethod(expression,semanticModel,containingType,unsafeAccessors,replacementMap);
        }
        var plan=CreateCounterOnlyNestedQueryReplacements(expression,semanticModel,containingType,unsafeAccessors,excludedInvocation);
        var replacements=new Dictionary<string,string>(StringComparer.Ordinal);
        if(replacementMap is not null){
            foreach(var pair in replacementMap){replacements[pair.Key]=pair.Value;}
        }
        foreach(var pair in plan.Map){replacements[pair.Key]=pair.Value;}
        var rendered=plan.Complete(RenderExpressionForGeneratedMethod(expression,semanticModel,containingType,unsafeAccessors,replacements));
        return ApplyExpressionReplacementMap(rendered,replacementMap);
    }

    // 複数文ブロック本体（try-catch 含む）を文インライン展開する BlockFunc を構築する。
    // return 文は __Tsavorite_DEST__ への代入 + goto __Tsavorite_LABEL__ へ書き換える。
    private bool TryBuildBlockFunc(
        BlockSyntax block,
        IReadOnlyList<string> parameters,
        ITypeSymbol delegateType,
        SemanticModel? semanticModel,
        INamedTypeSymbol? containingType,
        out BlockFunc fragment) {
        fragment=null!;
        if(delegateType is not INamedTypeSymbol funcType
            ||!IsInlineDelegateType(funcType)) {
            return false;
        }

        string[] typeArguments;
        AnonymousTupleRegistry? tupleRegistry=null;
        string[] tupleHashMembers=[];
        if(funcType.TypeArguments.Any(ContainsAnonymousType)) {
            if(this.state.AnonymousRegistry is not {} registry||semanticModel is null){return false;}
            var returned=funcType.TypeArguments[funcType.TypeArguments.Length-1];
            if(ContainsAnonymousType(returned)){
                // 匿名型を返すブロックは、どの return も組として書き直せるときだけ文として展開する。
                if(!KeyNormalization.ReturnedByBlock(block).All(value=>CanRenderTupleValue(value,semanticModel,parameters))){return false;}
                tupleRegistry=registry;
                tupleHashMembers=AnonymousTupleRegistry.HashMembers(returned);
            }else{
            }
            typeArguments=funcType.TypeArguments.Select(registry.ResolveClosedName).ToArray();
        }else{
            typeArguments=funcType.TypeArguments.Select(typeArgument=>typeArgument.ToDisplayString(完全修飾形式)).ToArray();
        }
        var parameterTypeNames = typeArguments.Take(typeArguments.Length-1).ToArray();
        if(parameters.Count!=parameterTypeNames.Length) {
            return false;
        }

        // return をプレースホルダ代入 + goto に書き換える。ネストした lambda/local function には降りない。
        var bodyAccessorCodes = new List<string>();
        CounterOnlyNestedQueryRenderPlan? nestedCounters=null;
        if(this.state.Target.CounterInstrumentation&&semanticModel is not null&&containingType is not null){
            nestedCounters=CreateCounterOnlyNestedQueryReplacements(block,semanticModel,containingType,bodyAccessorCodes);
        }
        var anonymousParameters=funcType.TypeArguments.Take(parameterTypeNames.Length).Any(ContainsAnonymousType)
            &&block.Parent is AnonymousFunctionExpressionSyntax parent
            &&semanticModel?.GetOperation(parent) is IAnonymousFunctionOperation lambda
            ?lambda.Symbol.Parameters:default;
        if(!anonymousParameters.IsDefaultOrEmpty&&semanticModel!.AnalyzeDataFlow(block) is{Succeeded:true} parameterFlow
            &&anonymousParameters.Any(parameter=>ContainsAnonymousType(parameter.Type)&&parameterFlow.WrittenInside.Contains(parameter,SymbolEqualityComparer.Default))){
            // 組に置き換えた引数へ、元の匿名型の値は代入できない。
            return false;
        }else{
        }
        var rewritten = (BlockSyntax)new ReturnToResultRewriter(semanticModel,containingType,bodyAccessorCodes,nestedCounters?.Map,anonymousParameters,tupleRegistry).Visit(block)!;
        // rewriterが描画済みの文を再bindingしない。this正規化も既存@thisを再変換しない。
        var bodyText=string.Join("\n",rewritten.Statements.Select(statement=>NormalizeExpressionText(statement.ToString())));
        bodyText=NormalizeGeneratedExpressionText(bodyText);
        bodyText=ApplyExpressionReplacementMap(bodyText,nestedCounters?.Map);
        if(nestedCounters is not null){bodyText=nestedCounters.Complete(bodyText);}

        var capturedLocals = Array.Empty<(string Name,string TypeName)>();
        if(semanticModel is not null&&block.Statements.Count>0) {
            var dataFlow = semanticModel.AnalyzeDataFlow(block.Statements[0],block.Statements[block.Statements.Count-1]);
            if(dataFlow?.Succeeded==true) {
                var paramSet = new HashSet<string>(parameters,StringComparer.Ordinal);
                capturedLocals=dataFlow.DataFlowsIn
                    .Where(sym => (sym is ILocalSymbol||sym is IParameterSymbol)&&!paramSet.Contains(sym.Name)&&sym.Name!="this")
                    .Select(sym => (sym.Name,sym is ILocalSymbol loc
                        ? loc.Type.ToDisplayString(完全修飾形式)
                        : ((IParameterSymbol)sym).Type.ToDisplayString(完全修飾形式)))
                    .Distinct()
                    .ToArray();
                if(dataFlow.DataFlowsIn.FirstOrDefault(symbol=>symbol.Name=="this") is IParameterSymbol thisSymbol){
                    capturedLocals=capturedLocals.Append(("@this",thisSymbol.Type.ToDisplayString(完全修飾形式))).ToArray();
                }
            }
        }

        string? stageLambda=null;
        if((this.state.Configuration.EmitOptimizationStages||this.state.Target.StandaloneView is not null)
            &&block.Parent is LambdaExpressionSyntax lambdaSyntax&&semanticModel is not null&&containingType is not null
            &&TryRenderOptimizationStageExpression(lambdaSyntax,semanticModel,containingType,out var renderedLambda)){
            stageLambda=renderedLambda;
        }
        fragment=new BlockFunc {
            PipelineStageLambda=stageLambda,
            ReturnTypeName=typeArguments[typeArguments.Length-1],
            ParameterTypeNames=parameterTypeNames,
            ParameterNames=parameters.ToArray(),
            CanGenerateMethod=false,
            CanInlineAssign=true,
            RequiresStatementInlining=true,
            TupleHashMembers=tupleHashMembers,
            BlockBody=bodyText,
            CapturedLocals=capturedLocals,
            BodyUnsafeAccessorCodes=bodyAccessorCodes
                .Distinct(StringComparer.Ordinal)
                .ToArray(),
        };
        return true;
    }

    // ブロック本体内の return 文を __Tsavorite_DEST__ = (expr); goto __Tsavorite_LABEL__; へ書き換える。
    // ネストした lambda / 匿名メソッド / local function の return は対象外（中へ降りない）。
    private sealed class ReturnToResultRewriter(
        SemanticModel? semanticModel,
        INamedTypeSymbol? containingType,
        List<string>? unsafeAccessorCollector,
        IReadOnlyDictionary<string,string>? replacementMap=null,
        ImmutableArray<IParameterSymbol> anonymousParameters=default,
        AnonymousTupleRegistry? tupleRegistry=null):CSharpSyntaxRewriter {
        public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node) => node;
        public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node) => node;
        public override SyntaxNode? VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax node) => node;
        public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node) => node;
        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
            => this.TryRewriteGeneratedExpression(node,out var rewritten)
                ? rewritten
                : base.VisitInvocationExpression(node);
        public override SyntaxNode? VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
            => this.TryRewriteGeneratedExpression(node,out var rewritten)
                ? rewritten
                : base.VisitMemberAccessExpression(node);
        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node){
            if(node.IsVar||node.Parent is QualifiedNameSyntax or AliasQualifiedNameSyntax
                ||node.Parent is MemberAccessExpressionSyntax access&&access.Name==node){return node;}
            if(this.RewriteTypeName(node) is{} type){return type;}
            return this.TryRewriteGeneratedExpression(node,out var rewritten)?rewritten:base.VisitIdentifierName(node);
        }
        public override SyntaxNode? VisitGenericName(GenericNameSyntax node){
            if(node.Parent is QualifiedNameSyntax or AliasQualifiedNameSyntax or MemberBindingExpressionSyntax
                ||node.Parent is MemberAccessExpressionSyntax access&&access.Name==node){return base.VisitGenericName(node);}
            if(this.RewriteTypeName(node) is{} type){return type;}
            if(this.TryRewriteGeneratedExpression(node,out var rewritten)){
                return rewritten;
            }else{
                return base.VisitGenericName(node);
            }
        }
        public override SyntaxNode? VisitInterpolation(InterpolationSyntax node)=>ParenthesizeHole((InterpolationSyntax)base.VisitInterpolation(node)!);
        public override SyntaxNode? VisitQualifiedName(QualifiedNameSyntax node)
            => this.RewriteTypeName(node)??base.VisitQualifiedName(node);
        public override SyntaxNode? VisitAliasQualifiedName(AliasQualifiedNameSyntax node)
            => this.RewriteTypeName(node)??base.VisitAliasQualifiedName(node);

        // 修飾名は型全体を置き換える。右側だけを完全修飾すると SimpleNameSyntax の位置へ戻せない。
        private TypeSyntax? RewriteTypeName(NameSyntax node){
            if(semanticModel?.GetSymbolInfo(node).Symbol is not ITypeSymbol type){return null;}
            return SyntaxFactory.ParseTypeName(type.ToDisplayString(完全修飾形式)).WithTriviaFrom(node);
        }
        public override SyntaxNode? VisitObjectCreationExpression(ObjectCreationExpressionSyntax node)
            => this.TryRewriteGeneratedExpression(node,out var rewritten)
                ? rewritten
                : base.VisitObjectCreationExpression(node);
        public override SyntaxNode? VisitReturnStatement(ReturnStatementSyntax node) {
            var returnExpression = node.Expression is { } expr
                ? semanticModel is not null&&containingType is not null
                    ? this.RenderReturned(expr,semanticModel,containingType)
                    : NormalizeGeneratedExpressionText(expr.ToString())
                : null;
            var statementText = returnExpression is not null
                ? $"{{ __Tsavorite_DEST__ = ({returnExpression}); goto __Tsavorite_LABEL__; }}"
                : "{ goto __Tsavorite_LABEL__; }";
            return SyntaxFactory.ParseStatement(statementText);
        }

        private bool TryRewriteGeneratedExpression(ExpressionSyntax expression,out SyntaxNode? rewritten) {
            rewritten=null;
            if(semanticModel is null
                ||containingType is null
                ||!ReferenceEquals(expression.SyntaxTree,semanticModel.SyntaxTree)) {
                return false;
            }

            var rendered = this.Render(expression,semanticModel,containingType);
            if(rendered==NormalizeGeneratedExpressionText(expression.ToString())) {
                return false;
            }

            rewritten=SyntaxFactory.ParseExpression(rendered).WithTriviaFrom(expression);
            return true;
        }

        private string RenderReturned(ExpressionSyntax expression,SemanticModel model,INamedTypeSymbol type){
            if(tupleRegistry is null){
                return this.Render(expression,model,type);
            }else{
                return RenderTupleValue(expression,model,tupleRegistry,leaf=>this.Render(leaf,model,type));
            }
        }

        private string Render(ExpressionSyntax expression,SemanticModel model,INamedTypeSymbol type){
            var rendered=RenderExpressionForGeneratedMethod(expression,model,type,unsafeAccessorCollector,replacementMap);
            return anonymousParameters.IsDefaultOrEmpty?rendered:
                AnonymousTupleRegistry.RewriteMembers(expression,model,rendered,access=>{
                    ExpressionSyntax receiver=access.Expression;
                    while(receiver is MemberAccessExpressionSyntax or ParenthesizedExpressionSyntax){
                        receiver=receiver is MemberAccessExpressionSyntax member?member.Expression:((ParenthesizedExpressionSyntax)receiver).Expression;
                    }
                    var symbol=model.GetSymbolInfo(receiver).Symbol;
                    return anonymousParameters.Any(parameter=>SymbolEqualityComparer.Default.Equals(parameter,symbol));
                });
        }
    }

    /// <summary>
    /// source generator の生成コードを検証する。
    /// 本体が式本体か単一 <c>return</c> 文の場合のみ成功する。
    /// source generator の生成コードを検証する。
    /// </summary>
    private bool TryCreateLambdaFuncFragment(LambdaExpressionSyntax lambda,ITypeSymbol delegateType,out LambdaSpec fragment) {
        fragment=null!;
        if(!TryGetLambdaExpressionBody(lambda,out var body)) {
            return false;
        }

        var parameters = GetLambdaParameters(lambda);
        if(delegateType is not INamedTypeSymbol funcType
            ||!IsInlineDelegateType(funcType)) {
            return false;
        }

        if(funcType.TypeArguments.Any(ContainsAnonymousType)) {
            return false;
        }

        var typeArguments = funcType.TypeArguments.Select(typeArgument => typeArgument.ToDisplayString(完全修飾形式)).ToArray();
        var parameterTypeNames = typeArguments.Take(typeArguments.Length-1).ToArray();
        if(parameters.Count!=parameterTypeNames.Length) {
            return false;
        }

        fragment=new LambdaSpec(
            typeArguments[typeArguments.Length-1],
            parameterTypeNames,
            parameters.ToArray(),
            NormalizeExpressionText(body.ToString()));
        return true;
    }

    internal static bool IsInlineDelegateType(INamedTypeSymbol namedType) {
        // SelectMany では selector が IEnumerable<T> を返すため、
        // 戻り値がシーケンスでも FuncFragment 化できるようにしておく。
        // 実際にどの Fragment で受け入れるかは後段の候補選択側で決まる。
        return namedType.ContainingNamespace.ToDisplayString()=="System"
            &&namedType.MetadataName is "Func`2" or "Func`3";
    }

    /// <summary>型が <c>System.Collections.Generic.IEnumerable&lt;T&gt;</c> そのものかを判定する。</summary>
    internal static bool IsIEnumerableType(INamedTypeSymbol namedType)
       => namedType.ContainingNamespace.ToDisplayString()=="System.Collections.Generic"
            &&namedType.MetadataName=="IEnumerable`1";

    /// <summary>型またはその実装インターフェースに非ジェネリック <c>System.Collections.IEnumerable</c> が含まれるかを判定する。</summary>
    internal static bool IsNonGenericIEnumerableType(ITypeSymbol? type)
       => type is INamedTypeSymbol namedType
            &&(IsNonGenericIEnumerableType(namedType)
                ||namedType.AllInterfaces.Any(IsNonGenericIEnumerableType));

    /// <summary>型が <c>System.Collections.IEnumerable</c>（非ジェネリック）そのものかを判定する。</summary>
    internal static bool IsNonGenericIEnumerableType(INamedTypeSymbol namedType)
       => namedType.ContainingNamespace.ToDisplayString()=="System.Collections"
            &&namedType.MetadataName=="IEnumerable";

    internal static bool ContainsAnonymousType(ITypeSymbol type) {
        if(type.IsAnonymousType) {
            return true;
        }

        // 配列やジェネリックの内側に匿名型が埋まっていても生成署名には出せないので再帰的に見る。
        return type switch {
            IArrayTypeSymbol arrayType => ContainsAnonymousType(arrayType.ElementType),
            INamedTypeSymbol namedType => namedType.TypeArguments.Any(ContainsAnonymousType),
            _ => false,
        };
    }

    // 匿名型を "TResult" ジェネリック型パラメータに置き換えた型名を返す。
    // 例: TAnon → "TResult", IEnumerable<TAnon> → "global::System.Collections.Generic.IEnumerable<TResult>"
    private string ReplaceAnonymousTypesWithTResult(ITypeSymbol type) {
        if(type.IsAnonymousType) return "TResult";
        if(type is INamedTypeSymbol named&&named.TypeArguments.Any(ContainsAnonymousType)) {
            var openName = OpenGenericTypeName(named);
            var args = string.Join(", ",named.TypeArguments.Select(a =>
                ContainsAnonymousType(a) ? ReplaceAnonymousTypesWithTResult(a) : a.ToDisplayString(完全修飾形式)));
            return $"{openName}<{args}>";
        }
        return type.ToDisplayString(完全修飾形式);
    }

    private static bool ContainsTypeParameter(ITypeSymbol type) {
        // 開いた型パラメータが残っていると生成メソッド側の署名が閉じないため再帰的に検査する。
        return type switch {
            ITypeParameterSymbol => true,
            IArrayTypeSymbol arrayType => ContainsTypeParameter(arrayType.ElementType),
            INamedTypeSymbol namedType => namedType.TypeArguments.Any(ContainsTypeParameter),
            IPointerTypeSymbol pointerType => ContainsTypeParameter(pointerType.PointedAtType),
            _ => false,
        };
    }

    private static bool ContainsExternalTypeParameterCore(ITypeSymbol type,HashSet<string> ownNames) => type switch {
        ITypeParameterSymbol tp => !ownNames.Contains(tp.Name),
        IArrayTypeSymbol arr => ContainsExternalTypeParameterCore(arr.ElementType,ownNames),
        INamedTypeSymbol named => named.TypeArguments.Any(a => ContainsExternalTypeParameterCore(a,ownNames)),
        _ => false,
    };

    internal static bool ContainsGeneratedTypeAccessibilityRisk(ITypeSymbol type) {
        // 生成クラスから見えない型がどこかに混ざると署名生成時点でコンパイル不能になる。
        return type switch {
            IArrayTypeSymbol arrayType => ContainsGeneratedTypeAccessibilityRisk(arrayType.ElementType),
            IPointerTypeSymbol pointerType => ContainsGeneratedTypeAccessibilityRisk(pointerType.PointedAtType),
            INamedTypeSymbol namedType => NamedTypeAccessibilityRisk(namedType)||namedType.TypeArguments.Any(ContainsGeneratedTypeAccessibilityRisk),
            _ => false,
        };
    }

    private static bool NamedTypeAccessibilityRisk(INamedTypeSymbol namedType) {
        if(namedType.IsAnonymousType) {
            return true;
        }

        if(namedType.DeclaredAccessibility is Accessibility.Private or Accessibility.Protected or Accessibility.ProtectedAndInternal or Accessibility.ProtectedOrInternal) {
            return true;
        }

        return namedType.ContainingType is not null&&NamedTypeAccessibilityRisk(namedType.ContainingType);
    }

    /// <summary>
    /// ラムダの本体を式として取り出す。
    /// 式本体ラムダ（<c>x =&gt; expr</c>）はそのまま、単一 <c>return</c> 文ブロック（<c>x =&gt; { return expr; }</c>）は
    /// return の式を返す。それ以外は false。
    /// </summary>
    private bool TryGetLambdaExpressionBody(LambdaExpressionSyntax lambda,out ExpressionSyntax body) {
        body=null!;
        if(lambda.Body is ExpressionSyntax expressionBody) {
            body=expressionBody;
            return true;
        }
        var blockSyntax=lambda.Body as BlockSyntax;
        if(blockSyntax is not null) {
            var statements=blockSyntax.Statements.ToArray();
            if(statements.Length==1
                &&statements.First() is ReturnStatementSyntax { Expression: { } returnExpression }) {
                body=returnExpression;
                return true;
            }
        }
        return false;
    }
    /// <summary>ラムダ式のパラメータ名リストを返す。単純ラムダは 1 要素、括弧ラムダは全パラメータ名。</summary>
    private List<string> GetLambdaParameters(LambdaExpressionSyntax lambda) {
        if(lambda is SimpleLambdaExpressionSyntax simpleLambda) {
            return new List<string> { simpleLambda.Parameter.Identifier.ValueText };
        }
        if(lambda is ParenthesizedLambdaExpressionSyntax parenthesizedLambda) {
            return parenthesizedLambda.ParameterList.Parameters.Select(parameter => parameter.Identifier.ValueText).ToList();
        }
        return new List<string>();
    }
}
}
