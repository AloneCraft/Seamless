using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CSharp;

using Seamless.FLinq;

using Enumerable = Seamless.FLinq.Generator.Enumerable;

namespace Seamless.FLinq.Generator;

public sealed partial class FLinqIncrementalGenerator {
    internal sealed partial class GenerationPipeline {
    private readonly Dictionary<string,(string ElementType,string MaterializationName,string FirstName)> orderedLocalMaterializations=new(StringComparer.Ordinal);

    /// <summary>
    /// インターセプト対象メソッドの本体を丸ごと再構成し、文中の LINQ 呼び出しを Fragment 実行へ差し替える。
    /// <br/>アルゴリズム:
    /// <list type="number">
    ///   <item><description>メソッドの構文参照から <see cref="Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax"/> を取得する。式本体（<c>=&gt;</c>）の場合は <c>式本体式</c> として保持し、後段で専用処理に渡す。</description></item>
    ///   <item><description><see cref="CollectMethodBodyIdentifiers"/> でメソッドスコープの識別子をすべて収集し、生成変数名の衝突防止に使う。</description></item>
    ///   <item><description>各文を <see cref="文を生成コードへ変換"/> に渡して再構成する。1 文でも失敗したら false を返す。</description></item>
    ///   <item><description>式本体の場合は <see cref="LINQ呼び出し差し替え式本体生成"/> で処理する（ラムダ内に this. がある場合は対象外）。</description></item>
    ///   <item><description>LINQ 呼び出しが 1 件も置換されなかった場合は false を返す（再構成不要のメソッドを無駄にインターセプトしない）。</description></item>
    ///   <item><description>生成済み本体テキストの <c>this.</c> を <c>@this.</c> に置換して、インスタンスメソッドのレシーバー引数と整合させる。</description></item>
    ///   <item><description><see cref="補助メンバーをメソッド専用クラスへ退避"/> で補助 struct を専用クラスへ退避し名前衝突を回避する。</description></item>
    ///   <item><description>Fragment ツリーおよびソース式から UnsafeAccessor 宣言を収集し、クラス直下用の <c>静的メソッド群</c> に追記する。</description></item>
    /// </list>
    /// </summary>
    internal bool TryBuildLocalMethodBody(Linq傍受対象型 対象,out string 静的メソッド群,out string 本体,HashSet<string>? emittedUnsafeAccessors = null) {
        // 生成の間だけ、名前の割り当て役(GeneratedNames.Current)を有効にする。
        using var names = GeneratedNames.Begin(this.state);
        return this.TryBuildLocalMethodBodyCore(対象,out 静的メソッド群,out 本体,emittedUnsafeAccessors);
    }

    private bool TryBuildLocalMethodBodyCore(Linq傍受対象型 対象,out string 静的メソッド群,out string 本体,HashSet<string>? emittedUnsafeAccessors) {
        静的メソッド群=string.Empty;
        this.state.StaticMethods=string.Empty;
        this.orderedLocalMaterializations.Clear();
        本体=string.Empty;

        // 以前は識別子ハッシュから開始番号を作っていたため Struct1144748 のような読みにくい名前になっていた。
        // いまはメソッドごとに 0 から連番を振り、必要なら外側で補助クラスに包んで衝突を避ける。
        this.state.FragmentNumber = フラグメント番号初期値取得();
        if(対象.Method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not MethodDeclarationSyntax メソッド構文) {
            return false;
        }
        var セマンティックモデル = 対象.SemanticModel.Compilation.GetSemanticModel(メソッド構文.SyntaxTree);
        var 包含型 = 対象.Method.ContainingType;
        // [取り込み] ビュー(プロパティ)・関数(メソッド)など、名前を付けて書いたメンバーの本体を呼び出し側の式へ取り込む。
        // 取り込めなかったビュー・関数は InlineFailures に残り、呼び出し側でコンパイルエラーになる(展開せずに実行時へ回さない)。
        this.state.InlineFailures.Clear();
        if(MemberBodyInlining.TryInline(メソッド構文,セマンティックモデル,this.state.InlineFailures,out var 取り込んだメソッド,out var 取り込んだモデル,
                traceHoists:対象.Configuration.EmitOptimizationStages||対象.StandaloneView is not null)
            &&取り込んだモデル.GetDeclaredSymbol(取り込んだメソッド)?.ContainingType is {} 取り込んだ包含型){
            メソッド構文=取り込んだメソッド;
            セマンティックモデル=取り込んだモデル;
            包含型=取り込んだ包含型;
        }
        if(this.state.InlineFailures.Count>0){
            return false;
        }
        // [集合] Seamless.Linq.Set の呼び出し(ビュー・関数の本体の書き方)は、System.Linq の同じ演算へ下げてから展開する。
        // 射影後の一意性を証明できない演算には Distinct を足し、Set と同じ結果を保つ。
        // [関係代入] 表のプロパティへの代入は、形の分かった差分の処理の呼び出しへ書き換える。書き換えた数は展開した LINQ と同じく数える。
        var 関係代入の数=0;
        if(RelationalAssignmentLowering.TryLower(メソッド構文,セマンティックモデル,out var 代入を書き換えたメソッド,out var 代入を書き換えたモデル,out 関係代入の数)
            &&代入を書き換えたモデル.GetDeclaredSymbol(代入を書き換えたメソッド)?.ContainingType is {} 代入を書き換えた包含型){
            メソッド構文=代入を書き換えたメソッド;
            セマンティックモデル=代入を書き換えたモデル;
            包含型=代入を書き換えた包含型;
        }else{関係代入の数=0;}
        if(RelationalAssignmentLowering.ContainsBatch(メソッド構文,セマンティックモデル)){return false;}
        if(SetCallLowering.TryLower(メソッド構文,セマンティックモデル,out var 下げたメソッド,out var 下げたモデル)
            &&下げたモデル.GetDeclaredSymbol(下げたメソッド)?.ContainingType is {} 下げた包含型){
            メソッド構文=下げたメソッド;
            セマンティックモデル=下げたモデル;
            包含型=下げた包含型;
        }

        ExpressionSyntax? 式本体式 = null;
        IEnumerable<StatementSyntax> statements;
        if(メソッド構文.Body is { } ブロック本体) {
            statements=ブロック本体.Statements;
        } else if(メソッド構文.ExpressionBody is { Expression: var アロー式 }) {
            // 合成ノード SyntaxFactory.ReturnStatement(アロー式) を作ると SyntaxTree が null になり
            // semanticModel.GetSymbolInfo() が「構文ノードが構文ツリー内にありません」を投げる。
            // 元ツリーのノードを保持して後で専用関数に渡す。
            // インスタンスメソッドでも LINQ呼び出し差し替え式本体生成 が PropagateContainingTypeName と
            // this.→@this. 変換でソース式レベルの this. を処理できる。
            // lambda 内の this. は 関数式フラグメント生成 が capturesThis を検出して @this を struct closure の
            // キャプチャ変数として持ち回るため、fragment struct 内でも @this は定義される。
            式本体式=アロー式;
            statements=global::System.Linq.Enumerable.Empty<StatementSyntax>();
        } else {
            return false;
        }

        var usedNames=this.state.UsedIdentifiers;
        usedNames.Clear();
        this.state.BlockScopeIdentifiers.Clear();
        GeneratedNames.CollectUserIdentifiers(メソッド構文,対象.Method.Parameters.Select(static parameter => parameter.Name),usedNames,this.state.BlockScopeIdentifiers);
        this.state.UserIdentifiers.Clear();
        this.state.UserIdentifiers.UnionWith(usedNames);
        GeneratedNames.ReserveTemplateNames(usedNames,this.state.BlockScopeIdentifiers);
        var sourceUnsafeAccessorCollector = this.state.UnsafeAccessorCodes;
        sourceUnsafeAccessorCollector.Clear();
        var generatedFragments = this.state.GeneratedFragments;
        generatedFragments.Clear();
        this.state.PlanOrigins.Clear();
        var 本体ビルダー = new StringBuilder();
        this.state.LinqInvocationCount=0;
        var methodStatements=statements.ToArray();
        for(var index=0;index<methodStatements.Length;index++){
            var 文=methodStatements[index];
            if(対象.OptimizeLinq&&(対象.Optimizations&LinqOptimizations.PipelineFusion)!=0
                &&!対象.CounterInstrumentation&&index+1<methodStatements.Length&&GeneratedNames.Current is{} generatedNames
                &&SharedWhereProjection.TryRender(文,methodStatements[index+1],セマンティックモデル,generatedNames,out var sharedWhere)){
                本体ビルダー.Append(sharedWhere);
                this.state.LinqInvocationCount+=6;
                index++;
                continue;
            }
            if(!文を生成コードへ変換(文,セマンティックモデル,包含型,ref this.state.FragmentNumber,対象.Method.IsStatic,ref this.state.StaticMethods,sourceUnsafeAccessorCollector,generatedFragments,本体ビルダー,ref this.state.LinqInvocationCount,usedNames)) {
                return false;
            }
        }

        if(式本体式 is not null) {
            if(!LINQ呼び出し差し替え式本体生成(式本体式,セマンティックモデル,包含型,ref this.state.FragmentNumber,対象.Method.IsStatic,対象.Method.ReturnsVoid,ref this.state.StaticMethods,sourceUnsafeAccessorCollector,generatedFragments,本体ビルダー,ref this.state.LinqInvocationCount,usedNames)) {
                return false;
            }
        }

        this.state.LinqInvocationCount+=関係代入の数;
        if(this.state.LinqInvocationCount==0&&!OnlySystemCallsRemain(メソッド構文,セマンティックモデル)) {
            return false;
        }

        本体=本体ビルダー
            .ToString()
            .TrimEnd()
            .Replace("throw NoElements();","throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();",StringComparison.Ordinal);

        // 安全網: 匿名型→record struct 置換で取りこぼした生の匿名型表示が残ると不正な C# になるため、
        // その場合はインライン展開を諦めて呼び出し元の例外スタブ生成へフォールバックする。
        if(本体.IndexOf("<anonymous type",StringComparison.Ordinal)>=0
            ||this.state.StaticMethods.IndexOf("<anonymous type",StringComparison.Ordinal)>=0) {
            return false;
        }

        if(!対象.Method.IsStatic) {
            本体=GeneratedTextReferences.Replace(
                本体,
                @"(?<!@)\bthis\.",
                "@this.");
        }

        補助メンバーをメソッド専用クラスへ退避(対象.MethodName,ref this.state.StaticMethods,ref 本体);

        // 機械的な名前(__it2_1 など)を、人が書いたような名前に付け替える。UnsafeAccessor の宣言はこのあとで足すので、外部の名前は触らない。
        this.state.StaticMethods=GeneratedLocalInitializers.Simplify(this.state.StaticMethods);
        本体=GeneratedLocalInitializers.Simplify(本体,methodBody:true);
        this.state.StaticMethods=GeneratedReusedValueNames.Separate(this.state.StaticMethods,this.state.UsedIdentifiers);
        本体=GeneratedReusedValueNames.Separate(本体,this.state.UsedIdentifiers,methodBody:true);
        GeneratedNameRenamer.Rename(ref this.state.StaticMethods,ref 本体,this.state.UserIdentifiers,GeneratedNames.Current?.PreferredLocals,this.state.ProfileBodyRenames);
        // 構造体の中で自分のメンバーを使うときは this. を付けて揃える(付けると意味が変わる所は付けない)。
        this.state.StaticMethods=GeneratedThisQualifier.Qualify(this.state.StaticMethods);

        // フラグメントツリーおよびソース式から UnsafeAccessor 宣言を収集し、補助クラスの外（クラス直下）に追記する。
        // これにより、インターセプタメソッド本体から短い名前で直接参照できる。
        // emittedUnsafeAccessors が渡された場合はクラスレベルで重複しないようフィルタする。
        var generatedCodeWithoutAccessors = this.state.StaticMethods+"\n"+本体;
        var unsafeAccessorCodes = generatedFragments
            .SelectMany(static fragment => fragment.CollectAllUnsafeAccessorCodes())
            .Concat(sourceUnsafeAccessorCollector)
            .Where(code => UnsafeAccessorIsReferenced(code,generatedCodeWithoutAccessors))
            .Where(code => emittedUnsafeAccessors?.Add(code)??true)
            .ToList();
        if(unsafeAccessorCodes.Count>0) {
            this.state.StaticMethods=this.state.StaticMethods+"\n"+string.Join("\n",unsafeAccessorCodes);
        }

        静的メソッド群=this.state.StaticMethods;
        return true;
    }

    private bool UnsafeAccessorIsReferenced(string accessorCode,string generatedCode) {
        var match = System.Text.RegularExpressions.Regex.Match(
            accessorCode,
            // 補助の名前には利用者の型名やメンバー名(日本語を含む)が入るので、英数字だけでなく Unicode の文字で読む。
            @"\b(__\w+)(?:<[^>\r\n]+>)?\s*\(",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        return match.Success&&generatedCode.Contains(match.Groups[1].Value,StringComparison.Ordinal);
    }

    /// <summary>
    /// Fragment を実行するコードを <paramref name="builder"/> に追記する。
    /// <br/>Fragment の種類に応じて 3 通りの出力を使い分ける:
    /// <list type="bullet">
    ///   <item><description><see cref="DirectExecutionFragment"/>: <c>GetDirectExecutionStatement</c> の結果をそのまま出力（例: <c>ToList()</c> など副作用付き終端操作）。</description></item>
    ///   <item><description><see cref="Enumerable"/>: <c>var {name} = {GetEnumerableExpression};</c> を出力（遅延評価の列挙結果を変数に束縛）。</description></item>
    ///   <item><description>その他の <see cref="Fragment"/>（スカラー等）: <c>GetEnumeratorExpression</c> で enumerator を取得し <c>TryGetNext</c> で 1 要素を取り出すパターンを出力。</description></item>
    /// </list>
    /// <see cref="AllocateName"/> で enumerator 変数名・current 変数名の衝突を避ける。
    /// </summary>
    private bool フラグメント実行文追加(StringBuilder builder,Fragment fragment,string actualVariableName,string actualTypeName,HashSet<string> usedNames) {
        if(fragment is Scalar){this.state.ProfileResultVariables[fragment]=actualVariableName;}
        var suffix = SanitizeIdentifier(actualVariableName);
        var enumeratorName = AllocateName(usedNames,$"{suffix}Enumerator");
        var currentName = AllocateName(usedNames,$"{suffix}Current");


        if(fragment is DirectExecutionFragment directExecutionFragment) {
            MethodBodyRenderPlan.Statement(directExecutionFragment.GetDirectExecutionStatement(actualVariableName,actualTypeName)).AppendTo(builder);
            return true;
        }

        if(fragment is Enumerable enumerableFragment) {
            try {
                MethodBodyRenderPlan.Statement($"var {actualVariableName}={enumerableFragment.GetEnumerableExpression};").AppendTo(builder);
            } catch(NotSupportedException) {
                return false;
            }
            return true;
        }

        // スカラー終端は単一要素 enumerator struct（Struct{番号}）を生成せず、畳み込みを destVar へ直書きできる。
        // RenderInlineComputation が非 null を返すなら Struct{番号}+TryGetNext を丸ごと省く。
        if(fragment is Scalar scalarFragment
            &&scalarFragment.RenderInlineComputation(actualVariableName,actualTypeName) is { } inlineComputation) {
            MethodBodyRenderPlan.Statement(inlineComputation).AppendTo(builder);
            return true;
        }

        string scalarEnumeratorExpression;
        try {
            scalarEnumeratorExpression=fragment.GetEnumeratorExpression;
        } catch(NotSupportedException) {
            return false;
        }
        MethodBodyRenderPlan.ScalarRead(actualTypeName,actualVariableName,enumeratorName,scalarEnumeratorExpression).AppendTo(builder);

        return true;
    }

    /// <summary>
    /// スカラー断片が <see cref="Scalar.RenderInlineComputation"/> を返す場合は Struct{番号}（単一要素 enumerator）を
    /// 含まない <see cref="Scalar.InlineSupportingMembers"/> を、そうでなければ従来の <c>GetEnumeratorStruct</c> を返す。
    /// <see cref="フラグメント実行文追加"/> のインライン判定と一致させて補助メンバの過不足を防ぐ。
    /// </summary>
    private string スカラー対応補助メンバー取得(Fragment fragment,string varName,string typeName) =>
        fragment is Scalar sc&&sc.RenderInlineComputation(varName,typeName) is not null
            ? sc.InlineSupportingMembers
            : fragment.GetEnumeratorStruct;

    private void ApplyCounterInstrumentation(Fragment fragment,SemanticModel semanticModel,SyntaxNode node) {
        if(!IsCounterInstrumentationEnabled(semanticModel,node)) {
            return;
        }

        fragment.ApplyRenderContext(fragment.RenderContext.WithCounterInstrumentation(true));
    }

    private bool IsCounterInstrumentationEnabled(SemanticModel semanticModel,SyntaxNode node) {
        var methodDeclaration = node.AncestorsAndSelf().OfType<MethodDeclarationSyntax>().FirstOrDefault();
        if(methodDeclaration is null
            ||semanticModel.GetDeclaredSymbol(methodDeclaration) is not IMethodSymbol method) {
            return false;
        }

        if(TryGetLinqInstrumentation(method.GetAttributes(),out var methodInstrumentation)) {
            return methodInstrumentation;
        }

        for(var type = method.ContainingType;type is not null;type=type.ContainingType) {
            if(TryGetLinqInstrumentation(type.GetAttributes(),out var typeInstrumentation)) {
                return typeInstrumentation;
            }
        }

        return TryGetLinqInstrumentation(semanticModel.Compilation.Assembly.GetAttributes(),out var assemblyInstrumentation)
            &&assemblyInstrumentation;
    }

    /// <summary>
    /// <c>expr.Consume(consumer)</c>（引数1個・文形）を直接消費ループへ展開する。
    /// <br/>演算子別の特殊処理は持たない（thin orchestrator）。<see cref="呼び出し式からフラグメント生成"/> で
    /// Fragment を構築し、消費ループの組み立ては <see cref="Enumerable.GetConsumeExecutionStatement"/> に委譲する。
    /// span 直走査などの最適化は各 Fragment 側に存在する（コード片は Fragment が持つ原則）。
    /// </summary>
    private bool 直接Consumeループ文生成(
        ExpressionStatementSyntax statement,
        InvocationExpressionSyntax linqInvocation,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        bool methodIsStatic,
        ref string staticMethods,
        List<string> unsafeAccessorCollector,
        List<Fragment> generatedFragments,
        StringBuilder builder,
        ref int linqInvocationCount,
        HashSet<string> usedNames) {
        if(statement.Expression is not InvocationExpressionSyntax consumeInvocation) {
            return false;
        }
        if(consumeInvocation.Expression is not MemberAccessExpressionSyntax memberAccess
            ||memberAccess.Name.Identifier.ValueText!="Consume"
            ||consumeInvocation.ArgumentList.Arguments.Count!=1) {
            return false;
        }

        if(!TryGetDirectConsumeConsumerExpression(consumeInvocation,linqInvocation,out var consumerExpression,out var linqIsConsumeReceiver)) {
            return false;
        }
        if(semanticModel.GetSymbolInfo(linqInvocation).Symbol is IMethodSymbol sourceMethod
            &&sourceMethod.ContainingType.Name=="UnorderedGuard") {
            return false;
        }

        var snapshot = uniqueNumber;
        var linqInvocationCountSnapshot = linqInvocationCount;
        var staticMethodsSnapshot = staticMethods;
        var builderLengthSnapshot = builder.Length;
        linqInvocationCount++;
        var tempName = AllocateName(usedNames,ResultNameFor(linqInvocation));
        var fragmentBuilt=呼び出し式からフラグメント生成(semanticModel,linqInvocation,containingType,ref uniqueNumber,out var fragment,out var invocationStaticMethods,unsafeAccessorCollector);
        if(!fragmentBuilt
            &&TryBuildKnownEnumerableRoot(semanticModel,linqInvocation,containingType,ref uniqueNumber,out var ordinaryRootFragment,unsafeAccessorCollector)) {
            fragment=ordinaryRootFragment;
            invocationStaticMethods=string.Empty;
            fragmentBuilt=true;
        }
        if(!fragmentBuilt) {
            if(!列挙式フラグメント生成(semanticModel,linqInvocation,containingType,ref uniqueNumber,out var enumerableFragmentFallback,out invocationStaticMethods,unsafeAccessorCollector)) {
                uniqueNumber=snapshot;
                linqInvocationCount=linqInvocationCountSnapshot;
                staticMethods=staticMethodsSnapshot;
                builder.Length=builderLengthSnapshot;
                return false;
            }
            fragment=enumerableFragmentFallback;
        }
        if(fragment is not Enumerable enumerableFragment) {
            uniqueNumber=snapshot;
            linqInvocationCount=linqInvocationCountSnapshot;
            staticMethods=staticMethodsSnapshot;
            builder.Length=builderLengthSnapshot;
            return false;
        }
        if(!methodIsStatic) {
            fragment.ApplyRenderContext(fragment.RenderContext.WithContainingTypeName(containingType.ToDisplayString(完全修飾形式),this.state.ResolveOuterTypeParameters(containingType).ToImmutableArray()));
        }
        ApplyCounterInstrumentation(fragment,semanticModel,linqInvocation);
        this.生成フラグメントを記録(fragment,linqInvocation,generatedFragments);
        staticMethods=静的メソッドコード連結(staticMethods,invocationStaticMethods);
        staticMethods=静的メソッドコード連結(staticMethods,fragment.GetEnumeratorStruct);

        var consumerName = AllocateName(usedNames,$"{tempName}Consumer");
        AppendConsumeSetup(
            builder,
            MethodBodyRenderPlan.Statement(enumerableFragment.GetConsumePreparationStatement()),
            MethodBodyRenderPlan.ConsumerAssignment(consumerName,RenderExpressionForGeneratedMethod(consumerExpression,semanticModel,containingType,unsafeAccessorCollector)),
            linqIsConsumeReceiver);
        // 演算子別の Consume 展開は Fragment（Enumerable.GetConsumeExecutionStatement）が担う。
        MethodBodyRenderPlan.Statement(enumerableFragment.GetConsumeExecutionStatement(consumerName)).AppendTo(builder);
        return true;
    }

    private bool 直接Consume式生成(
        InvocationExpressionSyntax consumeInvocation,
        InvocationExpressionSyntax linqInvocation,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        bool methodIsStatic,
        ref string staticMethods,
        List<string> unsafeAccessorCollector,
        List<Fragment> generatedFragments,
        StringBuilder builder,
        ref int linqInvocationCount,
        HashSet<string> usedNames) {
        if(consumeInvocation.Expression is not MemberAccessExpressionSyntax memberAccess
            ||memberAccess.Name.Identifier.ValueText!="Consume"
            ||consumeInvocation.ArgumentList.Arguments.Count!=1) {
            return false;
        }

        if(!TryGetDirectConsumeConsumerExpression(consumeInvocation,linqInvocation,out var consumerExpression,out var linqIsConsumeReceiver)) {
            return false;
        }
        if(semanticModel.GetSymbolInfo(linqInvocation).Symbol is IMethodSymbol sourceMethod
            &&sourceMethod.ContainingType.Name=="UnorderedGuard") {
            return false;
        }
        if(TryGetElidableMaterializeSource(linqInvocation,semanticModel,out var materializeSource)
            &&(!linqIsConsumeReceiver||IsEvaluationOrderFree(consumerExpression))
            &&直接Consume本体生成(consumerExpression,linqIsConsumeReceiver,materializeSource,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames)) {
            return true;
        }
        return 直接Consume本体生成(consumerExpression,linqIsConsumeReceiver,linqInvocation,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames);
    }

    // Consume へ渡すだけの ToArray()/ToList() は、作った配列・List を流しても元の列を流しても要素と順が同じ。
    // FLinq の契約(.NoHoist の無い式は副作用・例外なし)では途中の評価の順も観測されないので、作らずに元の列を直接流す。
    // 途中で例外を投げ得る演算子(Cast)を含む列は、例外の前に Consume が呼ばれる回数が変わるので省かない。
    // 列が Consume の受け手のときは、System.Linq では列(ソース式)を作り終えてから消費側の式を評価する。直接流すと
    // ソース式の評価が消費側の式より後になるので、消費側の式が評価順の観測できない形(変数・フィールド)のときだけ省く。
    private bool TryGetElidableMaterializeSource(InvocationExpressionSyntax invocation,SemanticModel semanticModel,out InvocationExpressionSyntax source) {
        source=null!;
        // 拡張メソッドの形 x.ToArray() と、静的呼び出しの形 Enumerable.ToArray(x)(List<T>.ToArray を避けるために書く)の両方。
        var receiverExpression = invocation.ArgumentList.Arguments.Count switch {
            0 when invocation.Expression is MemberAccessExpressionSyntax memberAccess => memberAccess.Expression,
            1 when semanticModel.GetSymbolInfo(invocation).Symbol is IMethodSymbol { IsStatic: true, ReducedFrom: null } => invocation.ArgumentList.Arguments[0].Expression,
            _ => null,
        };
        if(receiverExpression is null
            ||StripConsumeParentheses(receiverExpression) is not InvocationExpressionSyntax receiver
            ||semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method
            ||(method.ReducedFrom??method) is not { Name: "ToArray" or "ToList" } definition
            ||!IsSupportedLinqEnumerableMethod(definition)
            ||EvaluationMarkAnalysis.ContainsNoHoist(receiver,semanticModel)
            ||receiver.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any(static call => call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Cast" })) {
            return false;
        }
        source=receiver;
        return true;
    }

    private static bool IsEvaluationOrderFree(ExpressionSyntax expression) {
        while(expression is ParenthesizedExpressionSyntax parenthesized) {
            expression=parenthesized.Expression;
        }
        return expression switch {
            IdentifierNameSyntax or ThisExpressionSyntax => true,
            MemberAccessExpressionSyntax { Expression: var receiver } memberAccess when memberAccess.IsKind(SyntaxKind.SimpleMemberAccessExpression) => IsEvaluationOrderFree(receiver),
            _ => false,
        };
    }

    private bool 直接Consume本体生成(
        ExpressionSyntax consumerExpression,
        bool linqIsConsumeReceiver,
        InvocationExpressionSyntax linqInvocation,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        bool methodIsStatic,
        ref string staticMethods,
        List<string> unsafeAccessorCollector,
        List<Fragment> generatedFragments,
        StringBuilder builder,
        ref int linqInvocationCount,
        HashSet<string> usedNames) {
        var snapshot = uniqueNumber;
        var linqInvocationCountSnapshot = linqInvocationCount;
        var staticMethodsSnapshot = staticMethods;
        var builderLengthSnapshot = builder.Length;
        linqInvocationCount++;
        var tempName = AllocateName(usedNames,ResultNameFor(linqInvocation));
        var fragmentBuilt=呼び出し式からフラグメント生成(semanticModel,linqInvocation,containingType,ref uniqueNumber,out var fragment,out var invocationStaticMethods,unsafeAccessorCollector);
        if(!fragmentBuilt
            &&TryBuildKnownEnumerableRoot(semanticModel,linqInvocation,containingType,ref uniqueNumber,out var ordinaryRootFragment,unsafeAccessorCollector)) {
            fragment=ordinaryRootFragment;
            invocationStaticMethods=string.Empty;
            fragmentBuilt=true;
        }
        if(!fragmentBuilt) {
            if(!列挙式フラグメント生成(semanticModel,linqInvocation,containingType,ref uniqueNumber,out var enumerableFragmentFallback,out invocationStaticMethods,unsafeAccessorCollector)) {
                uniqueNumber=snapshot;
                linqInvocationCount=linqInvocationCountSnapshot;
                staticMethods=staticMethodsSnapshot;
                builder.Length=builderLengthSnapshot;
                return false;
            }
            fragment=enumerableFragmentFallback;
        }
        if(fragment is not Enumerable&&fragment is not Scalar) {
            uniqueNumber=snapshot;
            linqInvocationCount=linqInvocationCountSnapshot;
            staticMethods=staticMethodsSnapshot;
            builder.Length=builderLengthSnapshot;
            return false;
        }
        if(!methodIsStatic) {
            fragment.ApplyRenderContext(fragment.RenderContext.WithContainingTypeName(containingType.ToDisplayString(完全修飾形式),this.state.ResolveOuterTypeParameters(containingType).ToImmutableArray()));
        }
        ApplyCounterInstrumentation(fragment,semanticModel,linqInvocation);
        var isScalarMaterializeTerminal = IsScalarConsumeMaterializeTerminal(linqInvocation,semanticModel);
        var scalarResultTypeName = string.Empty;
        string? scalarInlineComputation = null;
        string? scalarConsumeEnumeratorExpression = null;
        string? materializeEnumeratorExpression = null;
        string? materializeInlineComputation = null;
        string? materializeResultTypeName = null;
        if(fragment is Scalar scalarPreflight&&!isScalarMaterializeTerminal) {
            var scalarResultTypeInfo = semanticModel.GetTypeInfo(linqInvocation);
            scalarResultTypeName=(scalarResultTypeInfo.Type??scalarResultTypeInfo.ConvertedType)?.ToDisplayString(完全修飾形式)
                ??"object";
            if(fragment is not DirectExecutionFragment) {
                scalarInlineComputation=scalarPreflight.RenderInlineComputation(tempName,scalarResultTypeName);
                if(scalarInlineComputation is null) {
                    try {
                        scalarConsumeEnumeratorExpression=fragment.GetEnumeratorExpression;
                    } catch(NotSupportedException) {
                        uniqueNumber=snapshot;
                        linqInvocationCount=linqInvocationCountSnapshot;
                        staticMethods=staticMethodsSnapshot;
                        builder.Length=builderLengthSnapshot;
                        return false;
                    }
                }
            }
        }
        if(fragment is Scalar&&isScalarMaterializeTerminal&&fragment is not DirectExecutionFragment) {
            var materializeResultTypeInfo=semanticModel.GetTypeInfo(linqInvocation);
            materializeResultTypeName=(materializeResultTypeInfo.Type??materializeResultTypeInfo.ConvertedType)?.ToDisplayString(完全修飾形式)
                ??"object";
            if(fragment is ToList { CanInlineMaterializeConsume: true } toList) {
                materializeInlineComputation=toList.RenderInlineComputation(tempName,materializeResultTypeName);
            }
            if(materializeInlineComputation is null) {
                try {
                    materializeEnumeratorExpression=fragment.GetEnumeratorExpression;
                } catch(NotSupportedException) {
                    uniqueNumber=snapshot;
                    linqInvocationCount=linqInvocationCountSnapshot;
                    staticMethods=staticMethodsSnapshot;
                    builder.Length=builderLengthSnapshot;
                    return false;
                }
            }
        }

        this.生成フラグメントを記録(fragment,linqInvocation,generatedFragments);
        staticMethods=静的メソッドコード連結(staticMethods,invocationStaticMethods);
        if(materializeInlineComputation is not null) {
            staticMethods=静的メソッドコード連結(staticMethods,((Scalar)fragment).InlineSupportingMembers);
        } else if(fragment is Scalar&&!isScalarMaterializeTerminal) {
            staticMethods=静的メソッドコード連結(staticMethods,スカラー対応補助メンバー取得(fragment,tempName,scalarResultTypeName));
        } else {
            staticMethods=静的メソッドコード連結(staticMethods,fragment.GetEnumeratorStruct);
        }

        var consumerName = AllocateName(usedNames,$"{tempName}Consumer");
        var consumerAssignment=MethodBodyRenderPlan.ConsumerAssignment(
            consumerName,
            RenderExpressionForGeneratedMethod(consumerExpression,semanticModel,containingType,unsafeAccessorCollector));
        if(fragment is Enumerable enumerableFragment) {
            AppendConsumeSetup(
                builder,
                MethodBodyRenderPlan.Statement(enumerableFragment.GetConsumePreparationStatement()),
                consumerAssignment,
                linqIsConsumeReceiver);
            MethodBodyRenderPlan.Statement(enumerableFragment.GetConsumeExecutionStatement(consumerName)).AppendTo(builder);
            return true;
        }

        if(fragment is Scalar&&!isScalarMaterializeTerminal) {
            MethodBodyRenderPlan scalarEvaluation;
            if(fragment is DirectExecutionFragment directExecutionFragment) {
                scalarEvaluation=MethodBodyRenderPlan.Statement(directExecutionFragment.GetDirectExecutionStatement(tempName,scalarResultTypeName));
            } else if(scalarInlineComputation is not null) {
                scalarEvaluation=MethodBodyRenderPlan.Statement(scalarInlineComputation);
            } else {
                var scalarEnumeratorName = AllocateName(usedNames,$"{tempName}Enumerator");
                scalarEvaluation=MethodBodyRenderPlan.ScalarRead(scalarResultTypeName,tempName,scalarEnumeratorName,scalarConsumeEnumeratorExpression!);
            }
            AppendConsumeSetup(builder,scalarEvaluation,consumerAssignment,linqIsConsumeReceiver);
            MethodBodyRenderPlan.Consume(consumerName,tempName).AppendTo(builder);
            return true;
        }

        // Consume へ流すだけの実体化で、作らずに要素を流しても同じになる形(Range の ToHashSet・恒等キーの ToDictionary)。
        // 列が受け手のときは、ソース式の評価が消費側の式より後になるので、消費側の式が評価順の観測できない形のときだけ。
        if(fragment is Scalar&&isScalarMaterializeTerminal
            &&fragment is IStreamingMaterializeConsume streamingMaterialize
            &&(!linqIsConsumeReceiver||IsEvaluationOrderFree(consumerExpression))
            &&streamingMaterialize.RenderStreamingConsume(consumerName) is { } streamingConsume) {
            AppendConsumeSetup(builder,MethodBodyRenderPlan.Statement(string.Empty),consumerAssignment,linqIsConsumeReceiver);
            MethodBodyRenderPlan.Statement(streamingConsume).AppendTo(builder);
            return true;
        }

        if(fragment is Scalar&&isScalarMaterializeTerminal&&fragment is DirectExecutionFragment materializeDirectExecutionFragment) {
            var resultTypeInfo = semanticModel.GetTypeInfo(linqInvocation);
            var resultTypeName = (resultTypeInfo.Type??resultTypeInfo.ConvertedType)?.ToDisplayString(完全修飾形式)
                ??"object";
            AppendConsumeSetup(
                builder,
                MethodBodyRenderPlan.Statement(materializeDirectExecutionFragment.GetDirectExecutionStatement(tempName,resultTypeName)),
                consumerAssignment,
                linqIsConsumeReceiver);
            MethodBodyRenderPlan.MaterializeLoop(tempName,consumerName).AppendTo(builder);
            return true;
        }

        if(fragment is Scalar&&isScalarMaterializeTerminal) {
            MethodBodyRenderPlan materializeEvaluation;
            if(materializeInlineComputation is not null) {
                materializeEvaluation=MethodBodyRenderPlan.Statement(materializeInlineComputation);
            } else {
                var scalarEnumeratorName = AllocateName(usedNames,$"{tempName}Enumerator");
                materializeEvaluation=MethodBodyRenderPlan.ScalarRead(materializeResultTypeName!,tempName,scalarEnumeratorName,materializeEnumeratorExpression!);
            }

            AppendConsumeSetup(builder,materializeEvaluation,consumerAssignment,linqIsConsumeReceiver);
            MethodBodyRenderPlan.MaterializeLoop(tempName,consumerName).AppendTo(builder);
            return true;
        }

        uniqueNumber=snapshot;
        linqInvocationCount=linqInvocationCountSnapshot;
        staticMethods=staticMethodsSnapshot;
        builder.Length=builderLengthSnapshot;
        return false;
    }

    private bool IsScalarConsumeMaterializeTerminal(InvocationExpressionSyntax invocation,SemanticModel semanticModel) {
        if(semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method) {
            return false;
        }

        var definition = method.ReducedFrom??method;
        if(!IsSupportedLinqEnumerableMethod(definition)) {
            return false;
        }

        return definition.Name is "ToArray" or "ToList" or "ToHashSet" or "ToDictionary" or "ToLookup";
    }

    private bool TryGetDirectConsumeConsumerExpression(
        InvocationExpressionSyntax consumeInvocation,
        InvocationExpressionSyntax linqInvocation,
        out ExpressionSyntax consumerExpression,
        out bool linqIsConsumeReceiver) {
        consumerExpression=null!;
        linqIsConsumeReceiver=false;
        if(consumeInvocation.Expression is not MemberAccessExpressionSyntax memberAccess
            ||memberAccess.Name.Identifier.ValueText!="Consume"
            ||consumeInvocation.ArgumentList.Arguments.Count!=1) {
            return false;
        }

        if(SyntaxExpressionMatches(memberAccess.Expression,linqInvocation)) {
            consumerExpression=consumeInvocation.ArgumentList.Arguments[0].Expression;
            linqIsConsumeReceiver=true;
            return true;
        }
        if(SyntaxExpressionMatches(consumeInvocation.ArgumentList.Arguments[0].Expression,linqInvocation)) {
            consumerExpression=memberAccess.Expression;
            linqIsConsumeReceiver=false;
            return true;
        }
        return false;
    }

    private static void AppendConsumeSetup(
        StringBuilder builder,
        MethodBodyRenderPlan linqEvaluation,
        MethodBodyRenderPlan consumerEvaluation,
        bool linqIsConsumeReceiver) {
        MethodBodyRenderPlan.Sequence(
            linqIsConsumeReceiver?linqEvaluation:consumerEvaluation,
            linqIsConsumeReceiver?consumerEvaluation:linqEvaluation)
            .AppendTo(builder);
    }

    private bool SyntaxExpressionMatches(ExpressionSyntax expression,ExpressionSyntax other) =>
        NormalizeExpressionText(StripConsumeParentheses(expression).ToString())==NormalizeExpressionText(StripConsumeParentheses(other).ToString());

    private bool TryGetConsumeSourceInvocation(
        InvocationExpressionSyntax consumeExpression,
        SemanticModel semanticModel,
        out InvocationExpressionSyntax sourceInvocation) {
        sourceInvocation=null!;
        if(consumeExpression.Expression is not MemberAccessExpressionSyntax consumeMember
            ||consumeMember.Name.Identifier.ValueText!="Consume") {
            return false;
        }

        var receiverInvocation=StripConsumeParentheses(consumeMember.Expression) as InvocationExpressionSyntax;
        var argumentInvocation=consumeExpression.ArgumentList.Arguments.Count==1
            ? StripConsumeParentheses(consumeExpression.ArgumentList.Arguments[0].Expression) as InvocationExpressionSyntax
            : null;

        // A System LINQ invocation is unambiguous even when the other side is a factory call.
        if(receiverInvocation is not null&&IsSupportedLinqInvocation(receiverInvocation,semanticModel)) {
            sourceInvocation=receiverInvocation;
            return true;
        }
        if(argumentInvocation is not null&&IsSupportedLinqInvocation(argumentInvocation,semanticModel)) {
            sourceInvocation=argumentInvocation;
            return true;
        }

        // Preserve the existing single-invocation behavior. Ordinary transparent wrapper
        // methods (for example RangeX.Create) are recognized later by the root builder.
        if(receiverInvocation is null) {
            if(argumentInvocation is null) {
                return false;
            }
            sourceInvocation=argumentInvocation;
            return true;
        }
        if(argumentInvocation is null) {
            sourceInvocation=receiverInvocation;
            return true;
        }

        // Both Consume operands are calls. Select the one whose static result is enumerable;
        // this distinguishes an ordinary LINQ wrapper from a consumer factory without
        // assuming that the wrapper itself is declared in System.Linq.Enumerable.
        var receiverIsEnumerable=this.IsEnumerableConsumeSourceInvocation(receiverInvocation,semanticModel);
        var argumentIsEnumerable=this.IsEnumerableConsumeSourceInvocation(argumentInvocation,semanticModel);
        if(receiverIsEnumerable==argumentIsEnumerable) {
            return false;
        }
        sourceInvocation=receiverIsEnumerable?receiverInvocation:argumentInvocation;
        return true;
    }

    private bool IsEnumerableConsumeSourceInvocation(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel) {
        var typeInfo=semanticModel.GetTypeInfo(invocation);
        return this.列挙要素型取得(typeInfo.Type??typeInfo.ConvertedType,out _,out _);
    }
    private ExpressionSyntax StripConsumeParentheses(ExpressionSyntax expression) {
        while(expression is ParenthesizedExpressionSyntax parenthesized) {
            expression=parenthesized.Expression;
        }
        return expression;
    }
    /// <summary>
    /// 1 文を受け取り、対応するコードを <paramref name="builder"/> に生成する。
    /// <br/>文の種類に応じて専用メソッドへディスパッチする:
    /// <list type="bullet">
    ///   <item><description><c>Block</c> → 子文を再帰的に処理してブレースで囲む。</description></item>
    ///   <item><description><c>Try</c> → <see cref="Try文生成"/>。catch/finally ブロックも再帰処理する。</description></item>
    ///   <item><description><c>Using</c> → <see cref="Using文生成"/>。</description></item>
    ///   <item><description><c>LocalDeclaration</c> / <c>ExpressionStatement</c> → <see cref="LINQ呼び出し差し替え文生成"/> で LINQ 呼び出しを差し替え。</description></item>
    ///   <item><description><c>For</c> / <c>ForEach</c> / <c>While</c> / <c>Do</c> / <c>If</c> / <c>Switch</c> → 各専用生成メソッドへ。</description></item>
    ///   <item><description>その他の文 → <see cref="LINQ呼び出し差し替え文生成"/> にフォールバック。</description></item>
    /// </list>
    /// 1 文でも false を返した時点でメソッド全体の再構成を中止する。
    /// </summary>
    private bool 文を生成コードへ変換(
        StatementSyntax statement,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        bool methodIsStatic,
        ref string staticMethods,
        List<string> unsafeAccessorCollector,
        List<Fragment> generatedFragments,
        StringBuilder builder,
        ref int linqInvocationCount,
        HashSet<string> usedNames) {
        switch(statement) {
            case BlockSyntax block:
                builder.AppendLine("{");
                foreach(var childStatement in block.Statements) {
                    if(!文を生成コードへ変換(childStatement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames)) {
                        return false;
                    }
                }
                builder.AppendLine("}");
                return true;
            case TryStatementSyntax tryStatement:
                return Try文生成(tryStatement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames);
            case UsingStatementSyntax usingStatement:
                return Using文生成(usingStatement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames);
            case LocalDeclarationStatementSyntax localDeclaration:
                return LINQ呼び出し差し替え文生成(localDeclaration,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames);
            case ExpressionStatementSyntax expressionStatement:
                return LINQ呼び出し差し替え文生成(expressionStatement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames);
            case ForStatementSyntax forStatement:
                return For文生成(forStatement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames);
            case ForEachStatementSyntax foreachStatement:
                return ForEach文生成(foreachStatement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames);
            case WhileStatementSyntax whileStatement:
                return While文生成(whileStatement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames);
            case DoStatementSyntax doStatement:
                return Do文生成(doStatement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames);
            case IfStatementSyntax ifStatement:
                return If文生成(ifStatement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames);
            case LocalFunctionStatementSyntax localFunction when this.TryRenderLocalFunctionWithExpandedBody(localFunction,semanticModel,containingType,ref uniqueNumber,unsafeAccessorCollector) is {} function:
                builder.AppendLine(function);
                return true;
            case SwitchStatementSyntax switchStatement:
                return Switch文生成(switchStatement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames);
            default:
                return LINQ呼び出し差し替え文生成(statement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames);
        }
    }

    /// <summary>
    /// 文や式の中にある、LINQ の引数ではないラムダ・delegate 構文(Task.Run(()=>…) に渡すものなど)の本体の LINQ を展開する。
    /// 展開した本体は目印に置き換えて <paramref name="replacementMap"/> へ入れ、文を描いた後に <see cref="CompleteNestedFunctionBodies"/> で戻す。
    /// LINQ の引数のラムダは各演算子の部品が扱うので、ここでは触らない。
    /// </summary>
    private List<(string Placeholder,string Body)> ExpandNestedFunctionBodies(
        SyntaxNode node,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        List<string> unsafeAccessorCollector,
        Dictionary<string,string> replacementMap){
        var bodies=new List<(string Placeholder,string Body)>();
        var functions=node.DescendantNodesAndSelf(static child=>child is not AnonymousFunctionExpressionSyntax).OfType<AnonymousFunctionExpressionSyntax>().ToArray();
        foreach(var function in functions){
            if(function.Ancestors().TakeWhile(ancestor=>ancestor!=node.Parent).OfType<InvocationExpressionSyntax>()
                .Any(invocation=>IsSupportedLinqInvocation(invocation,semanticModel))){
                continue;
            }
            var key=NormalizeExpressionText(function.ToString());
            if(replacementMap.ContainsKey(key)){continue;}
            if(function is LambdaExpressionSyntax{AttributeLists.Count:>0} attributed){
                // 属性は生成コードの中では名前を解決できないので、写す前に取り除く。[LinqIntercept(false)] のラムダは本体を展開しない。
                replacementMap[key]=NormalizeExpressionText(attributed.WithAttributeLists(default).ToString());
                if(IsExpansionDisabledLambda(attributed,semanticModel)){continue;}
            }
            if(this.TryRenderKeptDelegateWithExpandedBody(function,semanticModel,containingType,ref uniqueNumber,unsafeAccessorCollector) is not {} body){continue;}
            var placeholder=$"__FLINQ_NESTED_BODY_{uniqueNumber++}__";
            replacementMap[key]=placeholder;
            bodies.Add((placeholder,body));
        }
        return bodies;
    }

    private static string CompleteNestedFunctionBodies(string rendered,List<(string Placeholder,string Body)> bodies){
        foreach(var (placeholder,body) in bodies){
            rendered=rendered.Replace(placeholder,body,StringComparison.Ordinal);
        }
        return rendered;
    }

    /// <summary>
    /// デリゲートのまま呼ぶ関数(ラムダ・delegate 構文。キャストや括弧で包んだものを含む)でも、本体の中の LINQ は展開する。
    /// 本体を、差し替えメソッドの本体と同じ手順(文は <see cref="文を生成コードへ変換"/>、式は <see cref="LINQ呼び出し差し替え式本体生成"/>)で組み立て直し、
    /// 同じ引数のラムダとして返す。本体に対象の LINQ が無い、または展開できない形なら null を返す(呼び出し側は元の本文のまま使う)。
    /// </summary>
    private string? TryRenderKeptDelegateWithExpandedBody(
        ExpressionSyntax expression,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        List<string> unsafeAccessorCollector){
        var prefix=string.Empty;
        var current=expression;
        while(true){
            if(current is ParenthesizedExpressionSyntax parenthesized){current=parenthesized.Expression;continue;}
            if(current is CastExpressionSyntax cast&&semanticModel.GetTypeInfo(cast.Type).Type is {TypeKind:TypeKind.Delegate} castType
                &&!ContainsAnonymousType(castType)){
                prefix+="("+castType.ToDisplayString(完全修飾形式)+")";current=cast.Expression;continue;
            }
            break;
        }
        // 式木(Expression<Func<…>>)へ変換されるラムダは、本体を文にできないので対象にしない。
        if(current is not AnonymousFunctionExpressionSyntax function||function.Modifiers.Any(SyntaxKind.AsyncKeyword)
            ||semanticModel.GetTypeInfo(function).ConvertedType is not {TypeKind:TypeKind.Delegate}
            ||semanticModel.GetSymbolInfo(function).Symbol is not IMethodSymbol symbol
            ||symbol.Parameters.Any(static parameter=>parameter.RefKind!=RefKind.None)){
            return null;
        }
        // 利用者が [LinqIntercept(false)] を付けたラムダは、本体も展開しない。
        if(function is LambdaExpressionSyntax marked&&IsExpansionDisabledLambda(marked,semanticModel)){return null;}
        var body=(SyntaxNode?)function.Block??function.ExpressionBody;
        if(body is null||!body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any(invocation=>IsSupportedLinqInvocation(invocation,semanticModel))){
            return null;
        }
        if(this.TryRenderFunctionBody(function.Block,function.ExpressionBody,symbol.ReturnsVoid,semanticModel,containingType,ref uniqueNumber,unsafeAccessorCollector) is not {} rendered){return null;}
        // 型を名指しできる引数は型を書く(型推論に頼る呼び出しへ渡すことがある)。匿名型を含むときは名前だけにする。
        var typed=!symbol.Parameters.Any(static parameter=>ContainsAnonymousType(parameter.Type));
        var parameters=string.Join(",",symbol.Parameters.Select(parameter=>typed?parameter.Type.ToDisplayString(完全修飾形式)+" @"+parameter.Name:"@"+parameter.Name));
        return prefix+"(("+parameters+")=>{\n"+rendered+"\n})";
    }

    /// <summary>
    /// メソッドの中で宣言した関数を、本体の LINQ を関数の中で展開して書き出す。
    /// 関数の外へ出すと、関数の引数を参照できず、呼ばれる前の値で計算してしまう。
    /// 本体に対象の LINQ が無い、または展開できない形なら null を返す(呼び出し側は元の本文のまま使う)。
    /// </summary>
    private string? TryRenderLocalFunctionWithExpandedBody(
        LocalFunctionStatementSyntax function,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        List<string> unsafeAccessorCollector){
        // 型引数は補助の構造体から名前を参照できない。
        if(semanticModel.GetDeclaredSymbol(function) is not IMethodSymbol symbol||symbol.IsAsync||symbol.IsGenericMethod||symbol.RefKind!=RefKind.None
            ||TryGetLinqRewriteOverride(symbol.GetAttributes(),out var expand)&&!expand
            ||this.TryRenderFunctionBody(function.Body,function.ExpressionBody?.Expression,symbol.ReturnsVoid,semanticModel,containingType,ref uniqueNumber,unsafeAccessorCollector) is not {} body){
            return null;
        }
        var parameters=function.ParameterList.Parameters.Select((parameter,index)=>
            string.Concat(parameter.Modifiers.Select(static modifier=>modifier.ValueText+" "))+symbol.Parameters[index].Type.ToDisplayString(完全修飾形式)+" "+parameter.Identifier.Text+parameter.Default);
        return string.Concat(function.Modifiers.Select(static modifier=>modifier.ValueText+" "))+symbol.ReturnType.ToDisplayString(完全修飾形式)+" "+function.Identifier.Text
            +"("+string.Join(",",parameters)+"){\n"+body+"\n}";
    }

    /// <summary>
    /// ラムダやメソッドの中で宣言した関数の本体を、差し替えメソッドの本体と同じ手順で組み立てる。
    /// 対象の LINQ が無い、または展開できない形なら、途中まで組み立てた部品を捨てて null を返す。
    /// </summary>
    private string? TryRenderFunctionBody(
        BlockSyntax? block,
        ExpressionSyntax? expressionBody,
        bool returnsVoid,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        List<string> unsafeAccessorCollector){
        var numberSnapshot=uniqueNumber;
        var staticsSnapshot=this.state.StaticMethods;
        // 再帰のステップ等、ラムダ固有の引数を参照する式を外側の公開入口に持ち出さない。
        var stages=(this.state.OriginalStageExpression,this.state.OriginalStageSelectTypes,
            this.state.LogicalStageExpression,this.state.LogicalStageMethods,this.state.LogicalStageSelectTypes,
            this.state.LogicalStageRoot,this.state.PipelineStageExpression);
        var countSnapshot=this.state.LinqInvocationCount;
        var fragmentsSnapshot=this.state.GeneratedFragments.Count;
        var accessorsSnapshot=unsafeAccessorCollector.Count;
        var builder=new StringBuilder();
        var built=true;
        try{
            if(block is not null){
                foreach(var statement in block.Statements){
                    if(!文を生成コードへ変換(statement,semanticModel,containingType,ref uniqueNumber,this.state.Target.Method.IsStatic,ref this.state.StaticMethods,
                        unsafeAccessorCollector,this.state.GeneratedFragments,builder,ref this.state.LinqInvocationCount,this.state.UsedIdentifiers)){built=false;break;}
                }
            }else{
                built=LINQ呼び出し差し替え式本体生成(expressionBody!,semanticModel,containingType,ref uniqueNumber,this.state.Target.Method.IsStatic,returnsVoid,
                    ref this.state.StaticMethods,unsafeAccessorCollector,this.state.GeneratedFragments,builder,ref this.state.LinqInvocationCount,this.state.UsedIdentifiers);
            }
        }catch(Exception exception) when(exception is NotSupportedException or InvalidOperationException){
            built=false;
        }finally{
            (this.state.OriginalStageExpression,this.state.OriginalStageSelectTypes,
                this.state.LogicalStageExpression,this.state.LogicalStageMethods,this.state.LogicalStageSelectTypes,
                this.state.LogicalStageRoot,this.state.PipelineStageExpression)=stages;
        }
        if(!built||this.state.LinqInvocationCount==countSnapshot){
            // 途中まで組み立てた部品を捨て、元の本文のまま使う。
            uniqueNumber=numberSnapshot;
            this.state.StaticMethods=staticsSnapshot;
            this.state.LinqInvocationCount=countSnapshot;
            this.state.GeneratedFragments.RemoveRange(fragmentsSnapshot,this.state.GeneratedFragments.Count-fragmentsSnapshot);
            unsafeAccessorCollector.RemoveRange(accessorsSnapshot,unsafeAccessorCollector.Count-accessorsSnapshot);
            return null;
        }
        return builder.ToString().TrimEnd();
    }

    /// <summary>
    /// for/while/do/foreach/if/using などの本体文を生成する。
    /// <c>statement</c> が <see cref="BlockSyntax"/> でない場合、複数文への展開時に
    /// 親構文（for等）のヘッダ直後に裸の文が並んで構文エラーになるのを防ぐため、
    /// <c>{ }</c> で囲んでから <see cref="文を生成コードへ変換"/> に委譲する。
    /// 既に <see cref="BlockSyntax"/> の場合は <see cref="文を生成コードへ変換"/> 自身が <c>{ }</c> を出力するため、
    /// そのまま委譲する（二重 <c>{ }</c> を避ける）。
    /// </summary>
    private bool 本体文生成(
        StatementSyntax statement,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        bool methodIsStatic,
        ref string staticMethods,
        List<string> unsafeAccessorCollector,
        List<Fragment> generatedFragments,
        StringBuilder builder,
        ref int linqInvocationCount,
        HashSet<string> usedNames) {
        if(statement is BlockSyntax) {
            return 文を生成コードへ変換(statement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames);
        }
        builder.AppendLine("{");
        if(!文を生成コードへ変換(statement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames)) {
            return false;
        }
        builder.AppendLine("}");
        return true;
    }

    /// <summary>
    /// <c>try { … } catch(…) { … } finally { … }</c> 文を生成する。
    /// try ブロック・各 catch ブロック・finally ブロックをそれぞれ <see cref="文を生成コードへ変換"/> で再帰処理する。
    /// catch の型を元の意味解析で完全修飾し、識別子とフィルター (<c>when</c>) のソース表現を保持する。
    /// </summary>
    private bool Try文生成(
        TryStatementSyntax statement,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        bool methodIsStatic,
        ref string staticMethods,
        List<string> unsafeAccessorCollector,
        List<Fragment> generatedFragments,
        StringBuilder builder,
        ref int linqInvocationCount,
        HashSet<string> usedNames) {
        builder.AppendLine("try");
        if(!文を生成コードへ変換(statement.Block,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames)) {
            return false;
        }

        foreach(var catchClause in statement.Catches) {
            builder.Append("catch");
            if(catchClause.Declaration is not null) {
                var declaration=catchClause.Declaration;
                var catchType=semanticModel.GetTypeInfo(declaration.Type).Type;
                if(catchType is not null){
                    declaration=declaration.WithType(SyntaxFactory.ParseTypeName(catchType.ToDisplayString(完全修飾形式)).WithTriviaFrom(declaration.Type));
                }
                builder.Append(declaration.ToString());
            }
            if(catchClause.Filter is not null) {
                builder.Append(catchClause.Filter.ToString());
            }
            builder.AppendLine();
            if(!文を生成コードへ変換(catchClause.Block,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames)) {
                return false;
            }
        }

        if(statement.Finally is not null) {
            builder.AppendLine("finally");
            if(!文を生成コードへ変換(statement.Finally.Block,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames)) {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// <c>using (declaration) { … }</c> または <c>using (expression) { … }</c> 文を生成する。
    /// 変数宣言がある場合は <see cref="変数宣言生成"/> で型名を完全修飾し、
    /// 式の場合は <see cref="RenderExpressionForGeneratedMethod"/> でレンダリングする。
    /// await キーワードは宣言・式の両形式で保持する。
    /// 本体は <see cref="文を生成コードへ変換"/> で再帰処理する。
    /// </summary>
    private bool Using文生成(
        UsingStatementSyntax statement,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        bool methodIsStatic,
        ref string staticMethods,
        List<string> unsafeAccessorCollector,
        List<Fragment> generatedFragments,
        StringBuilder builder,
        ref int linqInvocationCount,
        HashSet<string> usedNames) {
        if(!statement.AwaitKeyword.IsKind(SyntaxKind.None)){
            builder.Append("await ");
        }
        if(statement.Declaration is not null) {
            builder.AppendLine($"using({変数宣言生成(statement.Declaration,semanticModel,containingType,unsafeAccessorCollector)})");
        } else if(statement.Expression is not null) {
            builder.AppendLine($"using({RenderExpressionForGeneratedMethod(statement.Expression,semanticModel,containingType,unsafeAccessorCollector)})");
        } else {
            return false;
        }
        return 本体文生成(statement.Statement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames);
    }

    /// <summary>
    /// <c>for (init; cond; incr) { … }</c> 文を生成する。
    /// 初期化部・条件部・増分部はそれぞれ <see cref="RenderExpressionForGeneratedMethod"/> でレンダリングし、
    /// 本体は <see cref="文を生成コードへ変換"/> で再帰処理する。
    /// 初期化部が変数宣言の場合は <see cref="変数宣言生成"/> で完全修飾する。
    /// </summary>
    private bool For文生成(
        ForStatementSyntax statement,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        bool methodIsStatic,
        ref string staticMethods,
        List<string> unsafeAccessorCollector,
        List<Fragment> generatedFragments,
        StringBuilder builder,
        ref int linqInvocationCount,
        HashSet<string> usedNames) {
        var init = statement.Declaration is not null
            ? 変数宣言生成(statement.Declaration,semanticModel,containingType,unsafeAccessorCollector)
            : string.Join(", ",statement.Initializers.Select(e => RenderExpressionForGeneratedMethod(e,semanticModel,containingType,unsafeAccessorCollector)));
        var cond = statement.Condition is not null
            ? RenderExpressionForGeneratedMethod(statement.Condition,semanticModel,containingType,unsafeAccessorCollector)
            : string.Empty;
        var incr = string.Join(", ",statement.Incrementors.Select(e => RenderExpressionForGeneratedMethod(e,semanticModel,containingType,unsafeAccessorCollector)));
        builder.AppendLine($"for({init}; {cond}; {incr})");
        return 本体文生成(statement.Statement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames);
    }

    /// <summary>
    /// <c>foreach (T x in expr) { … }</c> 文を生成する。
    /// 要素型をセマンティックモデルで解決して完全修飾名にする（<c>var</c> はそのまま残す）。
    /// 列挙対象式は <see cref="RenderExpressionForGeneratedMethod"/> でレンダリングする。
    /// 本体は <see cref="文を生成コードへ変換"/> で再帰処理する。
    /// </summary>
    private bool ForEach文生成(
        ForEachStatementSyntax statement,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        bool methodIsStatic,
        ref string staticMethods,
        List<string> unsafeAccessorCollector,
        List<Fragment> generatedFragments,
        StringBuilder builder,
        ref int linqInvocationCount,
        HashSet<string> usedNames) {
        var typeSymbol = semanticModel.GetTypeInfo(statement.Type).Type;
        var typeName = typeSymbol is not null
            ? typeSymbol.ToDisplayString(完全修飾形式)
            : (statement.Type is IdentifierNameSyntax { IsVar: true } ? "var" : NormalizeExpressionText(statement.Type.ToString()));
        var exprText = RenderExpressionForGeneratedMethod(statement.Expression,semanticModel,containingType,unsafeAccessorCollector);
        builder.AppendLine($"foreach({typeName} {statement.Identifier} in {exprText})");
        return 本体文生成(statement.Statement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames);
    }

    /// <summary>
    /// <c>while (cond) { … }</c> 文を生成する。
    /// 条件式を <see cref="RenderExpressionForGeneratedMethod"/> でレンダリングし、
    /// 本体を <see cref="文を生成コードへ変換"/> で再帰処理する。
    /// </summary>
    private bool While文生成(
        WhileStatementSyntax statement,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        bool methodIsStatic,
        ref string staticMethods,
        List<string> unsafeAccessorCollector,
        List<Fragment> generatedFragments,
        StringBuilder builder,
        ref int linqInvocationCount,
        HashSet<string> usedNames) {
        // 条件の中の LINQ は、条件の位置で呼ぶ局所関数へ展開する(反復ごとに評価し、短絡の順序を保つ)。
        if(!this.RenderConditionQueries(statement.Condition,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames,out var condText)){return false;}
        builder.AppendLine($"while({condText})");
        return 本体文生成(statement.Statement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames);
    }

    /// <summary>
    /// <c>do { … } while (cond);</c> 文を生成する。
    /// 本体を <see cref="文を生成コードへ変換"/> で先に再帰処理し、その後に条件式を出力する。
    /// </summary>
    private bool Do文生成(
        DoStatementSyntax statement,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        bool methodIsStatic,
        ref string staticMethods,
        List<string> unsafeAccessorCollector,
        List<Fragment> generatedFragments,
        StringBuilder builder,
        ref int linqInvocationCount,
        HashSet<string> usedNames) {
        // 条件の中の LINQ は、条件の位置で呼ぶ局所関数へ展開する。局所関数の宣言は do の前に置く。
        if(!this.RenderConditionQueries(statement.Condition,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames,out var condText)){return false;}
        builder.AppendLine("do");
        if(!本体文生成(statement.Statement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames)) return false;
        builder.AppendLine($"while({condText});");
        return true;
    }

    /// <summary>
    /// <c>if (cond) { … } else { … }</c> 文を生成する。
    /// 条件内の終端は元の評価位置で呼ぶローカル関数にし、短絡評価を保持する。
    /// then 節・else 節をそれぞれ <see cref="文を生成コードへ変換"/> で再帰処理する。
    /// </summary>
    private bool If文生成(
        IfStatementSyntax statement,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        bool methodIsStatic,
        ref string staticMethods,
        List<string> unsafeAccessorCollector,
        List<Fragment> generatedFragments,
        StringBuilder builder,
        ref int linqInvocationCount,
        HashSet<string> usedNames) {
        if(!this.TryRenderIfCondition(statement.Condition,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames,out var condText)){
            return false;
        }
        builder.AppendLine($"if({condText})");
        if(!本体文生成(statement.Statement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames)) return false;
        if(statement.Else is not null) {
            builder.AppendLine("else");
            if(!本体文生成(statement.Else.Statement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames)) return false;
        }
        return true;
    }

    /// <summary>
    /// <c>switch (expr) { case …: … }</c> 文を生成する。
    /// switch 対象式を <see cref="RenderExpressionForGeneratedMethod"/> でレンダリングし、
    /// 各 section のラベルはソーステキストをそのまま出力、
    /// 各 section の文は <see cref="文を生成コードへ変換"/> で再帰処理する。
    /// </summary>
    private bool Switch文生成(
        SwitchStatementSyntax statement,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        bool methodIsStatic,
        ref string staticMethods,
        List<string> unsafeAccessorCollector,
        List<Fragment> generatedFragments,
        StringBuilder builder,
        ref int linqInvocationCount,
        HashSet<string> usedNames) {
        if(!this.RenderConditionQueries(statement.Expression,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames,out var exprText)){return false;}
        builder.AppendLine($"switch({exprText})");
        builder.AppendLine("{");
        foreach(var section in statement.Sections) {
            foreach(var label in section.Labels) {
                builder.AppendLine(label.ToString());
            }
            foreach(var sectionStatement in section.Statements) {
                if(!文を生成コードへ変換(sectionStatement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames)) return false;
            }
        }
        builder.AppendLine("}");
        return true;
    }

    /// <summary>
    /// 文中の LINQ 呼び出しを Fragment 実行コードに置き換えた等価な文を生成する。
    /// <br/>アルゴリズム:
    /// <list type="number">
    ///   <item><description>クエリ式が含まれる場合は <see cref="TryLowerQueriesToExtensionMethods{TSyntax}"/> で拡張メソッドチェーンへ変換し、セマンティックモデルを差し替える。</description></item>
    ///   <item><description><c>ReturnStatement</c> の式がクエリ式なら <see cref="クエリ式本体生成"/> へ渡す。</description></item>
    ///   <item><description>文全体が単一 LINQ 呼び出しで戻り値を捨てる場合（列挙自体に副作用がない遅延評価）は文ごとスキップする。</description></item>
    ///   <item><description><see cref="外側LINQ呼び出し取得"/> で「ラムダ内部ではなく文直下の LINQ 呼び出し」を出現順に収集する。</description></item>
    ///   <item><description>各呼び出しに対して <see cref="呼び出し式からフラグメント生成"/> でFragment を生成し、<c>__linq0</c>, <c>__linq1</c>... という一時変数名に束縛するコードを出力する。</description></item>
    ///   <item><description>文のテキストを <c>replacementMap</c>（正規化済み LINQ 式テキスト → 一時変数名）で置換し、最終的な文を出力する。</description></item>
    ///   <item><description>匿名型をレシーバーに持つ LINQ 呼び出しは Fragment 化せず System.Linq に委譲するため、置換マップへの登録をスキップして続行する。</description></item>
    /// </list>
    /// </summary>
    private bool LINQ呼び出し差し替え文生成(
        StatementSyntax statement,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        bool methodIsStatic,
        ref string staticMethods,
        List<string> unsafeAccessorCollector,
        List<Fragment> generatedFragments,
        StringBuilder builder,
        ref int linqInvocationCount,
        HashSet<string> usedNames) {
        var originalStatementForQueryLowering = statement;
        if(TryLowerQueriesToExtensionMethods(statement,semanticModel,containingType,out var loweredStatement,out var loweredSemanticModel,out var loweredContainingType)) {
            statement=loweredStatement;
            semanticModel=loweredSemanticModel;
            containingType=loweredContainingType;
            builder.AppendLine(クエリLowering確認コメント生成(originalStatementForQueryLowering,loweredStatement));
        }
        if(this.state.Configuration.ConvergenceMode==LinqConvergenceMode.GlobalFixedPoint){
            if(TryOptimizeGlobalFixedPoint(statement,semanticModel,containingType,out var optimizedStatement,out var optimizedSemanticModel,out var optimizedContainingType)){
                statement=optimizedStatement;
                semanticModel=optimizedSemanticModel;
                containingType=optimizedContainingType;
            }
        }else if(TryOptimizeLegacy(statement,semanticModel,containingType,out var optimizedStatement,out var optimizedSemanticModel,out var optimizedContainingType)){
            statement=optimizedStatement;
            semanticModel=optimizedSemanticModel;
            containingType=optimizedContainingType;
        }
        if(TryRewriteTryGetNonEnumeratedCountStatement(statement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames)) {
            return true;
        }

        if(statement is ExpressionStatementSyntax consumeStatement
            &&consumeStatement.Expression is InvocationExpressionSyntax bareConsumeExpression
            &&TryGetConsumeSourceInvocation(bareConsumeExpression,semanticModel,out var consumeSourceInvocation)
            &&直接Consumeループ文生成(
                consumeStatement,
                consumeSourceInvocation,
                semanticModel,
                containingType,
                ref uniqueNumber,
                methodIsStatic,
                ref staticMethods,
                unsafeAccessorCollector,
                generatedFragments,
                builder,
                ref linqInvocationCount,
                usedNames)) {
            return true;
        }

        // ReturnStatement の式がクエリ式（括弧なしまたはあり）の場合は専用パスへ
        if(statement is ReturnStatementSyntax { Expression: { } retExpr }) {
            var retUnwrapped = retExpr;
            while(retUnwrapped is ParenthesizedExpressionSyntax retParen) {
                retUnwrapped=retParen.Expression;
            }
            if(retUnwrapped is QueryExpressionSyntax retQueryExpr) {
                return クエリ式本体生成(
                    retQueryExpr,semanticModel,containingType,ref uniqueNumber,
                    methodIsStatic,ref staticMethods,unsafeAccessorCollector,
                    generatedFragments,builder,ref linqInvocationCount,usedNames);
            }
        }
        // 式文の全体が単一 LINQ 呼び出しで結果が破棄される場合（e.g. Take(0).Select(...)）、
        // GetEnumerator() を呼ばないよう文ごとスキップする（元 LINQ の遅延評価と整合させる）。
        var outerLinqInvocations = 外側LINQ呼び出し取得(statement,semanticModel);
        if(statement is ExpressionStatementSyntax discardedExprStatement
            &&outerLinqInvocations.Count==1
            &&NormalizeExpressionText(discardedExprStatement.Expression.ToString())==NormalizeExpressionText(outerLinqInvocations[0].ToString())) {
            linqInvocationCount++;
            return true;
        }
        if(statement is ExpressionStatementSyntax expressionStatement
            &&expressionStatement.Expression is InvocationExpressionSyntax consumeExpression
            &&outerLinqInvocations.Count==1
            &&直接Consume式生成(
                consumeExpression,
                outerLinqInvocations[0],
                semanticModel,
                containingType,
                ref uniqueNumber,
                methodIsStatic,
                ref staticMethods,
                unsafeAccessorCollector,
                generatedFragments,
                builder,
                ref linqInvocationCount,
                usedNames)) {
            return true;
        }

        var replacementMap = new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var invocation in outerLinqInvocations) {
            var snapshot = uniqueNumber;
            linqInvocationCount++;
        var tempName = AllocateName(usedNames,ResultNameFor(invocation));
            if(!this.TryBuildOrderedLocalMaterializer(semanticModel,invocation,containingType,ref uniqueNumber,out var fragment,out var invocationStaticMethods)
                &&!呼び出し式からフラグメント生成(semanticModel,invocation,containingType,ref uniqueNumber,out fragment,out invocationStaticMethods,unsafeAccessorCollector)) {
                uniqueNumber=snapshot;
                // 匿名型がソースに含まれる場合 → Fragment化できないが元の System.Linq 式を維持して続行する。
                // これにより匿名型を返す LINQ の結果に対してチェーンする操作は System.Linq にフォールバックする。
                return false;
            }
            if(!methodIsStatic) {
                fragment.ApplyRenderContext(fragment.RenderContext.WithContainingTypeName(containingType.ToDisplayString(完全修飾形式),this.state.ResolveOuterTypeParameters(containingType).ToImmutableArray()));
            }
            ApplyCounterInstrumentation(fragment,semanticModel,invocation);
            this.生成フラグメントを記録(fragment,invocation,generatedFragments);

            staticMethods=静的メソッドコード連結(staticMethods,invocationStaticMethods);
            var resultTypeName = semanticModel.GetTypeInfo(invocation).Type?.ToDisplayString(完全修飾形式)
                ??semanticModel.GetTypeInfo(invocation).ConvertedType?.ToDisplayString(完全修飾形式)
                ??"object";
            staticMethods=静的メソッドコード連結(staticMethods,スカラー対応補助メンバー取得(fragment,tempName,resultTypeName));
            if(!フラグメント実行文追加(builder,fragment,tempName,resultTypeName,usedNames)) {
                return false;
            }
            if(fragment is PipelineEnumerable orderedPipeline){
                this.TrackOrderedLocalMaterialization(statement,invocation,orderedPipeline,tempName,semanticModel,builder,usedNames);
            }
            replacementMap[NormalizeExpressionText(invocation.ToString())]=tempName;
        }

        // LINQ の引数ではないラムダ(DB の関数定義など)の本体にある LINQ も展開する。
        var nestedStatementBodies=this.ExpandNestedFunctionBodies(statement,semanticModel,containingType,ref uniqueNumber,unsafeAccessorCollector,replacementMap);
        var generatedStatement = statement switch {
            LocalDeclarationStatementSyntax localDeclaration => ローカル変数宣言生成(localDeclaration,semanticModel,containingType,replacementMap,unsafeAccessorCollector),
            ExpressionStatementSyntax expressionStatement2 => $"{RenderExpressionForGeneratedMethod(expressionStatement2.Expression,semanticModel,containingType,unsafeAccessorCollector,replacementMap)};",
            ThrowStatementSyntax => RenderStatementForGeneratedMethod(statement,semanticModel,containingType,unsafeAccessorCollector,replacementMap),
            // return など LINQ の無い文も、非公開のメンバー(フィールドなど)を補助経由で読むよう、意味を見て書き出す。
            _ => RenderStatementForGeneratedMethod(statement,semanticModel,containingType,unsafeAccessorCollector,replacementMap),
        };
        builder.AppendLine(CompleteNestedFunctionBodies(generatedStatement,nestedStatementBodies));
        return true;
    }

    private void TrackOrderedLocalMaterialization(StatementSyntax statement,InvocationExpressionSyntax invocation,PipelineEnumerable pipeline,string enumerableName,SemanticModel semanticModel,StringBuilder builder,HashSet<string> usedNames){
        // 再代入/ref渡しや同名localのないplain ordered値にだけ需要を別束縛する。
        if(!pipeline.SupportsOrderedMaterialization
            ||statement is not LocalDeclarationStatementSyntax localDeclaration
            ||localDeclaration.Declaration.Variables.Count!=1){return;}
        var variable=localDeclaration.Declaration.Variables[0];
        if(variable.Initializer?.Value is not { } initializer
            ||!this.SyntaxExpressionMatches(initializer,invocation)
            ||semanticModel.GetDeclaredSymbol(variable) is not ILocalSymbol symbol
            ||!IsStableInvariantReference(symbol,initializer,semanticModel)){return;}
        var method=variable.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
        if(method is null||method.DescendantNodes().OfType<VariableDeclaratorSyntax>().Count(node=>node.Identifier.ValueText==symbol.Name)!=1){return;}
        var enumeratorName=AllocateName(usedNames,"orderedMaterializationEnumerator");
        var materializationName=AllocateName(usedNames,"orderedMaterialization");
        builder.AppendLine($"var {enumeratorName}={enumerableName}.Enumerator;");
        AppendOrderedSnapshotDemand(builder,pipeline,enumeratorName,PipelineEnumerable.OrderedConsumerDemand.Materialize,usedNames);
        builder.AppendLine($"var {materializationName}=new global::Seamless.Linq.ValueEnumerable<{pipeline.EnumeratorTypeName},{pipeline.ElementType}>({enumeratorName});");
        var firstEnumeratorName=AllocateName(usedNames,"orderedFirstEnumerator");
        var firstName=AllocateName(usedNames,"orderedFirst");
        builder.AppendLine($"var {firstEnumeratorName}={enumerableName}.Enumerator;");
        AppendOrderedSnapshotDemand(builder,pipeline,firstEnumeratorName,PipelineEnumerable.OrderedConsumerDemand.First,usedNames);
        builder.AppendLine($"var {firstName}=new global::Seamless.Linq.ValueEnumerable<{pipeline.EnumeratorTypeName},{pipeline.ElementType}>({firstEnumeratorName});");
        this.orderedLocalMaterializations[symbol.Name]=(pipeline.ElementType,materializationName,firstName);
    }

    private static void AppendOrderedSnapshotDemand(StringBuilder builder,PipelineEnumerable pipeline,string local,PipelineEnumerable.OrderedConsumerDemand demand,HashSet<string> usedNames){
        var materialize=demand==PipelineEnumerable.OrderedConsumerDemand.Materialize;
        var first=demand==PipelineEnumerable.OrderedConsumerDemand.First;
        builder.AppendLine($"{local}.{PipelineEnumerable.OrderedConsumerMethod}({materialize.ToString().ToLowerInvariant()},{first.ToString().ToLowerInvariant()});");
        if(pipeline.Source is not PipelineEnumerable{SupportsOrderedMaterialization:true} orderedSource){return;}
        // 閉じた型の local をコピーして内側から戻す。TEnum の解釈変更や source 式の再評価はしない。
        var sourceLocal=AllocateName(usedNames,"orderedSourceSnapshot");
        builder.AppendLine($"var {sourceLocal}={local}.{PipelineEnumerable.OrderedSourceProperty};");
        var sourceDemand=PipelineEnumerable.OrderedConsumerDemand.Materialize;
        if(first){sourceDemand=PipelineEnumerable.OrderedConsumerDemand.Enumerate;}
        AppendOrderedSnapshotDemand(builder,orderedSource,sourceLocal,sourceDemand,usedNames);
        builder.AppendLine($"{local}.{PipelineEnumerable.OrderedSourceProperty}={sourceLocal};");
    }

    private bool TryBuildOrderedLocalMaterializer(SemanticModel semanticModel,InvocationExpressionSyntax invocation,INamedTypeSymbol containingType,ref int uniqueNumber,out Fragment fragment,out string staticMethods){
        fragment=null!;
        staticMethods=string.Empty;
        if(invocation.ArgumentList.Arguments.Count!=0
            ||invocation.Expression is not MemberAccessExpressionSyntax{Expression:IdentifierNameSyntax receiver}
            ||semanticModel.GetSymbolInfo(receiver).Symbol is not ILocalSymbol
            ||!this.orderedLocalMaterializations.TryGetValue(receiver.Identifier.ValueText,out var binding)
            ||semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method){return false;}
        var definition=method.ReducedFrom??method;
        if(definition.ContainingType.ToDisplayString()!="System.Linq.Enumerable"||definition.Name is not ("ToArray" or "ToList" or "First" or "FirstOrDefault")){return false;}
        var sourceName=binding.MaterializationName;
        if(definition.Name is "First" or "FirstOrDefault"){sourceName=binding.FirstName;}
        var source=new Root(uniqueNumber++,sourceName,binding.ElementType,$"global::System.Collections.Generic.IEnumerator<{binding.ElementType}>",true);
        if(definition.Name=="ToArray"){
            fragment=new ToArray(uniqueNumber++,source,$"{binding.ElementType}[]");
        }else if(definition.Name=="ToList"){
            fragment=new ToList(uniqueNumber++,source,$"global::System.Collections.Generic.List<{binding.ElementType}>");
        }else if(definition.Name=="First"){
            fragment=new First(uniqueNumber++,source,binding.ElementType);
        }else{
            fragment=new FirstOrDefault(uniqueNumber++,source,binding.ElementType);
        }
        fragment.ApplyRenderContext(FragmentRenderContext.ForOuterTypeParameters(this.state.ResolveOuterTypeParameters(containingType)));
        staticMethods=fragment.StructMethod;
        return true;
    }

    private bool TryRewriteTryGetNonEnumeratedCountStatement(
        StatementSyntax statement,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        bool methodIsStatic,
        ref string staticMethods,
        List<string> unsafeAccessorCollector,
        List<Fragment> generatedFragments,
        StringBuilder builder,
        ref int linqInvocationCount,
        HashSet<string> usedNames) {
        if(statement is LocalDeclarationStatementSyntax {
            Declaration: {
                Variables: { Count: 1 } variables
            }
        }&&variables[0] is VariableDeclaratorSyntax { Initializer.Value: InvocationExpressionSyntax invocation } variable) {
            if(!TryGetNonEnumeratedCountInvocation(invocation,semanticModel,out var sourceExpression,out var outArgument,out var outTypeName)
                ||!TryRenderTryGetNonEnumeratedCountOutArgument(outArgument,semanticModel,containingType,unsafeAccessorCollector,outTypeName,out var outDeclaration,out var outTarget)
                ||!TryPrepareTryGetNonEnumeratedCountSource(sourceExpression,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,out var sourceFragment)) {
                return false;
            }

            if(!string.IsNullOrWhiteSpace(outDeclaration)) {
                builder.AppendLine(outDeclaration);
            }
            var resultName = variable.Identifier.ValueText;
            // Persisted/Tsavorite の直接型ルート(ProviderNativeRootBase)は Count プロパティで O(1) の
            // 件数を持つが、汎用 struct の TryGetNonEnumeratedCount はどのソースでも使える汎用実装のため
            // 常に false を返す。Tsavorite.HashSet<T> は ICollection<T> を実装しているため、素の
            // System.Linq.Enumerable.TryGetNonEnumeratedCount は true を返せる — 汎用 struct 経由に
            // 委ねると素の呼び出しより悪い(false になる)結果を返す退行になるため、ここで NativeCountExpression
            // を直接使う fast path へ分岐する。
            if(sourceFragment is ProviderNativeRootBase nativeRoot) {
                var nativeCounterCall = CounterCallForGeneratedMethod(semanticModel,invocation,"IncrementTryGetNonEnumeratedCount");
                if(nativeRoot.NativeCountExpression is { } nativeCount) {
                    builder.AppendLine($"bool {resultName}=true;");
                    if(!string.IsNullOrEmpty(nativeCounterCall)) {
                        builder.AppendLine(nativeCounterCall);
                    }
                    builder.AppendLine($"{outTarget}=checked((int)({nativeCount}));");
                } else {
                    // 件数を持たない根(マルチ用の Tsavorite 等)は、列挙子を開かずに素の System.Linq と同じ false を返す。
                    builder.AppendLine($"bool {resultName}=false;");
                    if(!string.IsNullOrEmpty(nativeCounterCall)) {
                        builder.AppendLine(nativeCounterCall);
                    }
                    builder.AppendLine($"{outTarget}=0;");
                }
                linqInvocationCount++;
                return true;
            }
            var enumeratorName = AllocateName(usedNames,"countEnumerator");
            builder.AppendLine($"bool {resultName}=default;");
            builder.AppendLine($"using var {enumeratorName}={sourceFragment.GetEnumeratorExpression};");
            var counterCall = CounterCallForGeneratedMethod(semanticModel,invocation,"IncrementTryGetNonEnumeratedCount");
            if(!string.IsNullOrEmpty(counterCall)) {
                builder.AppendLine(counterCall);
            }
            builder.AppendLine($"{resultName}={enumeratorName}.TryGetNonEnumeratedCount(out {outTarget});");
            linqInvocationCount++;
            return true;
        }

        if(statement is ExpressionStatementSyntax { Expression: InvocationExpressionSyntax expressionInvocation }) {
            if(!TryGetNonEnumeratedCountInvocation(expressionInvocation,semanticModel,out var sourceExpression,out var outArgument,out var outTypeName)
                ||!TryRenderTryGetNonEnumeratedCountOutArgument(outArgument,semanticModel,containingType,unsafeAccessorCollector,outTypeName,out var outDeclaration,out var outTarget)
                ||!TryPrepareTryGetNonEnumeratedCountSource(sourceExpression,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,out var sourceFragment)) {
                return false;
            }

            if(!string.IsNullOrWhiteSpace(outDeclaration)) {
                builder.AppendLine(outDeclaration);
            }
            if(sourceFragment is ProviderNativeRootBase nativeRoot) {
                var nativeCounterCall = CounterCallForGeneratedMethod(semanticModel,expressionInvocation,"IncrementTryGetNonEnumeratedCount");
                if(!string.IsNullOrEmpty(nativeCounterCall)) {
                    builder.AppendLine(nativeCounterCall);
                }
                if(nativeRoot.NativeCountExpression is { } nativeCount) {
                    builder.AppendLine($"{outTarget}=checked((int)({nativeCount}));");
                } else {
                    // 件数を持たない根は、列挙子を開かずに素の System.Linq と同じ結果(0 と false)にする。
                    builder.AppendLine($"{outTarget}=0;");
                }
                linqInvocationCount++;
                return true;
            }
            var enumeratorName = AllocateName(usedNames,"countEnumerator");
            builder.AppendLine($"using var {enumeratorName}={sourceFragment.GetEnumeratorExpression};");
            var counterCall = CounterCallForGeneratedMethod(semanticModel,expressionInvocation,"IncrementTryGetNonEnumeratedCount");
            if(!string.IsNullOrEmpty(counterCall)) {
                builder.AppendLine(counterCall);
            }
            builder.AppendLine($"{enumeratorName}.TryGetNonEnumeratedCount(out {outTarget});");
            linqInvocationCount++;
            return true;
        }

        if(statement is ReturnStatementSyntax { Expression: InvocationExpressionSyntax returnInvocation }) {
            if(!TryGetNonEnumeratedCountInvocation(returnInvocation,semanticModel,out var sourceExpression,out var outArgument,out var outTypeName)
                ||!TryRenderTryGetNonEnumeratedCountOutArgument(outArgument,semanticModel,containingType,unsafeAccessorCollector,outTypeName,out var outDeclaration,out var outTarget)
                ||!TryPrepareTryGetNonEnumeratedCountSource(sourceExpression,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,out var sourceFragment)) {
                return false;
            }

            if(!string.IsNullOrWhiteSpace(outDeclaration)) {
                builder.AppendLine(outDeclaration);
            }
            if(sourceFragment is ProviderNativeRootBase nativeRoot) {
                var nativeCounterCall = CounterCallForGeneratedMethod(semanticModel,returnInvocation,"IncrementTryGetNonEnumeratedCount");
                if(!string.IsNullOrEmpty(nativeCounterCall)) {
                    builder.AppendLine(nativeCounterCall);
                }
                if(nativeRoot.NativeCountExpression is { } nativeCount) {
                    builder.AppendLine($"{outTarget}=checked((int)({nativeCount}));");
                } else {
                    // 件数を持たない根は、列挙子を開かずに素の System.Linq と同じ結果(0 と false)にする。
                    builder.AppendLine($"{outTarget}=0;");
                }
                builder.AppendLine("return true;");
                linqInvocationCount++;
                return true;
            }
            var enumeratorName = AllocateName(usedNames,"countEnumerator");
            builder.AppendLine($"using var {enumeratorName}={sourceFragment.GetEnumeratorExpression};");
            var counterCall = CounterCallForGeneratedMethod(semanticModel,returnInvocation,"IncrementTryGetNonEnumeratedCount");
            if(!string.IsNullOrEmpty(counterCall)) {
                builder.AppendLine(counterCall);
            }
            builder.AppendLine($"return {enumeratorName}.TryGetNonEnumeratedCount(out {outTarget});");
            linqInvocationCount++;
            return true;
        }

        return false;
    }

    private bool TryPrepareTryGetNonEnumeratedCountSource(
        ExpressionSyntax sourceExpression,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        bool methodIsStatic,
        ref string staticMethods,
        List<string> unsafeAccessorCollector,
        List<Fragment> generatedFragments,
        out Enumerable sourceFragment) {
        var snapshot = uniqueNumber;
        if(!単独列挙ソースフラグメント生成(semanticModel,sourceExpression,containingType,ref uniqueNumber,out sourceFragment,out var sourceStaticMethods,unsafeAccessorCollector)) {
            uniqueNumber=snapshot;
            return false;
        }

        if(!methodIsStatic) {
            sourceFragment.ApplyRenderContext(sourceFragment.RenderContext.WithContainingTypeName(containingType.ToDisplayString(完全修飾形式),this.state.ResolveOuterTypeParameters(containingType).ToImmutableArray()));
        }
        ApplyCounterInstrumentation(sourceFragment,semanticModel,sourceExpression);
        this.生成フラグメントを記録(sourceFragment,sourceExpression,generatedFragments);
        staticMethods=静的メソッドコード連結(staticMethods,sourceStaticMethods);
        staticMethods=静的メソッドコード連結(staticMethods,sourceFragment.GetEnumeratorStruct);
        return true;
    }

    private void 生成フラグメントを記録(Fragment fragment,SyntaxNode source,List<Fragment> generatedFragments){
        generatedFragments.Add(fragment);
        var path=source.SyntaxTree.FilePath;
        this.state.PlanOrigins[fragment]=new(path+":"+source.SpanStart+":"+source.Span.Length,path,source.SpanStart,source.Span.Length,"Expression",source.ToString());
    }

    private bool TryGetNonEnumeratedCountInvocation(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        out ExpressionSyntax sourceExpression,
        out ArgumentSyntax outArgument,
        out string outTypeName) {
        sourceExpression=null!;
        outArgument=null!;
        outTypeName=string.Empty;
        if(semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method) {
            return false;
        }

        var definition = method.ReducedFrom??method;
        if(definition.Name!="TryGetNonEnumeratedCount"
            ||definition.ContainingType.ToDisplayString()!="System.Linq.Enumerable") {
            return false;
        }

        if(method.ReducedFrom is not null
            &&invocation.Expression is MemberAccessExpressionSyntax { Expression: var receiver }
            &&invocation.ArgumentList.Arguments.Count==1
            &&invocation.ArgumentList.Arguments[0].RefKindKeyword.IsKind(SyntaxKind.OutKeyword)) {
            sourceExpression=receiver;
            outArgument=invocation.ArgumentList.Arguments[0];
            outTypeName=method.Parameters[0].Type.ToDisplayString(完全修飾形式);
            return true;
        }

        if(method.ReducedFrom is null
            &&invocation.ArgumentList.Arguments.Count==2
            &&invocation.ArgumentList.Arguments[1].RefKindKeyword.IsKind(SyntaxKind.OutKeyword)) {
            sourceExpression=invocation.ArgumentList.Arguments[0].Expression;
            outArgument=invocation.ArgumentList.Arguments[1];
            outTypeName=method.Parameters[1].Type.ToDisplayString(完全修飾形式);
            return true;
        }

        return false;
    }

    private bool TryRenderTryGetNonEnumeratedCountOutArgument(
        ArgumentSyntax outArgument,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        List<string> unsafeAccessorCollector,
        string outTypeName,
        out string declaration,
        out string target) {
        declaration=string.Empty;
        target=string.Empty;
        if(outArgument.Expression is DeclarationExpressionSyntax { Designation: SingleVariableDesignationSyntax single }) {
            target=single.Identifier.ValueText;
            declaration=$"{outTypeName} {target};";
            return true;
        }

        target=RenderExpressionForGeneratedMethod(outArgument.Expression,semanticModel,containingType,unsafeAccessorCollector);
        return true;
    }

    private string CounterCallForGeneratedMethod(SemanticModel semanticModel,SyntaxNode node,string methodName) =>
        IsCounterInstrumentationEnabled(semanticModel,node)
            ? $"global::Seamless.Linq.LinqCounterScope.Counter.{methodName}();"
            : string.Empty;

    /// <summary>
    /// 式本体メソッド（<c>=> expr</c>）の LINQ 呼び出しを置き換え、値を返すメソッドでは <c>return <em>result</em>;</c>、<c>void</c> では式文を出力する。
    /// <br/><see cref="LINQ呼び出し差し替え文生成"/> の式専用版。
    /// <c>SyntaxFactory.ReturnStatement()</c> で合成ノードを作ると <c>SyntaxTree</c> が null になり
    /// <c>SemanticModel.GetSymbolInfo()</c> が失敗するため、元ツリーのノードをそのまま使う。
    /// <br/>Fragment 化結果が匿名型を含む場合は生成コードに不正な型名が埋まるため、
    /// その呼び出しはスナップショットに戻してスキップする（<see cref="LINQ呼び出し差し替え文生成"/> と同じ方針）。
    /// </summary>
    private bool LINQ呼び出し差し替え式本体生成(
        ExpressionSyntax expression,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        bool methodIsStatic,
        bool methodReturnsVoid,
        ref string staticMethods,
        List<string> unsafeAccessorCollector,
        List<Fragment> generatedFragments,
        StringBuilder builder,
        ref int linqInvocationCount,
        HashSet<string> usedNames) {
        var originalExpressionForQueryLowering = expression;
        if(this.state.Target.StandaloneView is not null&&TryRenderOptimizationStageExpression(expression,semanticModel,containingType,
            out var originalStage,StandaloneStageProjection(expression,semanticModel))){
            this.state.OriginalStageExpression=originalStage;
            this.state.OriginalStageSelectTypes=GetRenderedStageSelectTypes(expression,semanticModel,originalStage);
        }
        if(TryLowerQueriesToExtensionMethods(expression,semanticModel,containingType,out var loweredExpression,out var loweredSemanticModel,out var loweredContainingType)) {
            expression=loweredExpression;
            semanticModel=loweredSemanticModel;
            containingType=loweredContainingType;
            builder.AppendLine(クエリLowering確認コメント生成(originalExpressionForQueryLowering,loweredExpression));
        }
        if(this.state.Configuration.ConvergenceMode==LinqConvergenceMode.GlobalFixedPoint){
            if(TryOptimizeGlobalFixedPoint(expression,semanticModel,containingType,out var optimizedExpression,out var optimizedSemanticModel,out var optimizedContainingType)){
                expression=optimizedExpression;
                semanticModel=optimizedSemanticModel;
                containingType=optimizedContainingType;
            }
        }else if(TryOptimizeLegacy(expression,semanticModel,containingType,out var optimizedExpression,out var optimizedSemanticModel,out var optimizedContainingType)){
            expression=optimizedExpression;
            semanticModel=optimizedSemanticModel;
            containingType=optimizedContainingType;
        }
        // 括弧を剥がしてクエリ式かどうかを判定する（例: (from v in Source() select v*2)）
        var unwrapped = expression;
        while(unwrapped is ParenthesizedExpressionSyntax paren) {
            unwrapped=paren.Expression;
        }
        InvocationExpressionSyntax? stageProjection=null;
        if(this.state.Target.StandaloneView is not null){stageProjection=StandaloneStageProjection(expression,semanticModel);}
        if((this.state.Configuration.EmitOptimizationStages||this.state.Target.StandaloneView is not null)&&
            TryRenderOptimizationStageExpression(expression,semanticModel,containingType,out var stageExpression,stageProjection,
                verifyBindings:this.state.Target.StandaloneView is not null)){
            this.state.LogicalStageExpression=stageExpression;
            this.state.LogicalStageSelectTypes=GetRenderedStageSelectTypes(expression,semanticModel,stageExpression);
            this.state.LogicalStageRoot=unwrapped;
            if(stageProjection is not null){this.state.LogicalStageRoot=StripParentheses(stageProjection.ArgumentList.Arguments[0].Expression);}
            if(this.state.Target.StandaloneView is not null){
                this.state.LogicalStageMethods=GetStandaloneStageMethodBindings(expression,semanticModel);
            }
        }
        if(unwrapped is QueryExpressionSyntax queryExpression) {
            return クエリ式本体生成(
                queryExpression,semanticModel,containingType,ref uniqueNumber,
                methodIsStatic,ref staticMethods,unsafeAccessorCollector,
                generatedFragments,builder,ref linqInvocationCount,usedNames);
        }

        var outerLinqInvocations = 外側LINQ呼び出し取得_式(expression,semanticModel);
        if(methodReturnsVoid
            &&expression is InvocationExpressionSyntax consumeExpression
            &&consumeExpression.Expression is MemberAccessExpressionSyntax consumeMember
            &&consumeMember.Name.Identifier.ValueText=="Consume"
            &&TryGetConsumeSourceInvocation(consumeExpression,semanticModel,out var consumeSourceInvocation)) {
            if(consumeSourceInvocation is not null
                &&直接Consume式生成(
                    consumeExpression,
                    consumeSourceInvocation,
                    semanticModel,
                    containingType,
                    ref uniqueNumber,
                    methodIsStatic,
                    ref staticMethods,
                    unsafeAccessorCollector,
                    generatedFragments,
                    builder,
                    ref linqInvocationCount,
                    usedNames)) {
                return true;
            }
        }
        var replacementMap = new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var invocation in outerLinqInvocations) {
            var snapshot = uniqueNumber;
            linqInvocationCount++;
        var tempName = AllocateName(usedNames,ResultNameFor(invocation));
            if(!呼び出し式からフラグメント生成(semanticModel,invocation,containingType,ref uniqueNumber,out var fragment,out var invocationStaticMethods,unsafeAccessorCollector)) {
                uniqueNumber=snapshot;
                linqInvocationCount--;
                return false;
            }
            // fragment 生成が成功しても結果型が匿名型を含む場合は struct コードに不正な型名が埋まるためスキップ。
            // uniqueNumber をスナップショットに戻してカウントも戻す。
            var invResultType = semanticModel.GetTypeInfo(invocation).Type;
            if(invResultType is not null&&ContainsAnonymousType(invResultType)) {
                uniqueNumber=snapshot;
                linqInvocationCount--;
                continue;
            }
            if(!methodIsStatic) {
                fragment.ApplyRenderContext(fragment.RenderContext.WithContainingTypeName(containingType.ToDisplayString(完全修飾形式),this.state.ResolveOuterTypeParameters(containingType).ToImmutableArray()));
            }
            ApplyCounterInstrumentation(fragment,semanticModel,invocation);
            this.生成フラグメントを記録(fragment,invocation,generatedFragments);
            staticMethods=静的メソッドコード連結(staticMethods,invocationStaticMethods);
            var resultTypeName = semanticModel.GetTypeInfo(invocation).Type?.ToDisplayString(完全修飾形式)
                ??semanticModel.GetTypeInfo(invocation).ConvertedType?.ToDisplayString(完全修飾形式)
                ??"object";
            staticMethods=静的メソッドコード連結(staticMethods,スカラー対応補助メンバー取得(fragment,tempName,resultTypeName));
            if(!フラグメント実行文追加(builder,fragment,tempName,resultTypeName,usedNames)) {
                return false;
            }
            replacementMap[NormalizeExpressionText(invocation.ToString())]=tempName;
        }

        if(stageProjection is not null&&this.state.LogicalStageExpression is {} renderedProjection
            &&this.state.PipelineStageExpression is {} normalizedRows){
            this.state.PipelineStageExpression=WrapNormalizedStageProjection(renderedProjection,normalizedRows);
        }

        // LINQ の引数ではないラムダ(DB の関数定義など)の本体にある LINQ も展開する。
        var nestedBodies=this.ExpandNestedFunctionBodies(expression,semanticModel,containingType,ref uniqueNumber,unsafeAccessorCollector,replacementMap);
        var rendered = RenderExpressionForGeneratedMethod(
            expression,semanticModel,containingType,unsafeAccessorCollector,replacementMap);
        // RenderStatementForGeneratedMethod と同じ後処理：this. → @this. への変換
        rendered=NormalizeGeneratedExpressionText(rendered);
        rendered=CompleteNestedFunctionBodies(rendered,nestedBodies);
        builder.AppendLine(methodReturnsVoid ? $"{rendered};" : $"return {rendered};");
        return true;
    }

    /// <summary>
    /// クエリ式（<c>from … where … select …</c>）を拡張メソッドチェーン（<c>.Where(…).Select(…)</c>）へ
    /// 変換（Lowering）し、変換後ノードのセマンティックモデルと含む型シンボルを返す。
    /// <br/>アルゴリズム:
    /// <list type="number">
    ///   <item><description>ノードにクエリ式が含まれなければ false を即返す。</description></item>
    ///   <item><description><c>OptimizeVisitor.RewriteQueriesToExtensionMethods</c> で構文木を書き換える。等価なら false。</description></item>
    ///   <item><description>書き換え済みノードに <c>TsavoriteQueryLowering</c> アノテーションを付与し、元の構文ツリーを新ツリーで置き換えた新 <see cref="Microsoft.CodeAnalysis.Compilation"/> を作成する。</description></item>
    ///   <item><description>新ツリーからアノテーション付きノードを探し、そのセマンティックモデルと包含型シンボルを out パラメータで返す。</description></item>
    /// </list>
    /// 成功時は呼び出し元が <c>statement</c> / <c>semanticModel</c> / <c>containingType</c> を差し替えて続行する。
    /// </summary>
    private bool TryLowerQueriesToExtensionMethods<TSyntax>(
        TSyntax node,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        out TSyntax loweredNode,
        out SemanticModel loweredSemanticModel,
        out INamedTypeSymbol loweredContainingType)
        where TSyntax : SyntaxNode {
        loweredNode=node;
        loweredSemanticModel=semanticModel;
        loweredContainingType=containingType;

        if(!node.DescendantNodesAndSelf().OfType<QueryExpressionSyntax>().Any()) {
            return false;
        }

        var rewritten = OptimizeVisitor.RewriteQueriesToExtensionMethods(node);
        return TryRebindRewritten(node,rewritten,semanticModel,containingType,"TsavoriteQueryLowering",
            out loweredNode,out loweredSemanticModel,out loweredContainingType);
    }

    /// <summary>
    /// <see cref="AlgebraicRewriter"/> で §1 代数的書換（Where(p).Op()→Op(p)、OrderBy(k).First()→MinBy(k)、
    /// Count()&gt;0→Any()、恒等 Select / 冗長 AsEnumerable 除去、連続 Where の選択率順入替）を適用する。
    /// 合成書換（Count()&gt;0→Any() の後の Where(p).Any()→Any(p) 等）を取りこぼさないよう、変化が無くなるまで
    /// 「書換→再束縛」を繰り返す（拡張メソッド形の Enumerable 呼び出しのみが対象なので静的 SystemEnumerable 参照は不変）。
    /// </summary>
    private bool TryOptimizeLegacy<TSyntax>(
        TSyntax node,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        out TSyntax optimizedNode,
        out SemanticModel optimizedSemanticModel,
        out INamedTypeSymbol optimizedContainingType)
        where TSyntax:SyntaxNode{
        optimizedNode=node;
        optimizedSemanticModel=semanticModel;
        optimizedContainingType=containingType;
        var changed=false;
        var trace=this.state.Trace;
        var runId=trace?.BeginRun(OptimizationLayer.Syntax)??0;
        if(TryRewriteScalarAlgebra(optimizedNode,optimizedSemanticModel,optimizedContainingType,out var algebraNode,out var algebraModel,out var algebraType,runId,1)){
            optimizedNode=algebraNode;
            optimizedSemanticModel=algebraModel;
            optimizedContainingType=algebraType;
            changed=true;
        }
        if(TryPushDownPredicates(optimizedNode,optimizedSemanticModel,optimizedContainingType,out var pushedNode,out var pushedModel,out var pushedType,runId)){
            optimizedNode=pushedNode;
            optimizedSemanticModel=pushedModel;
            optimizedContainingType=pushedType;
            changed=true;
        }
        if(TryMergeProjections(optimizedNode,optimizedSemanticModel,optimizedContainingType,out var mergedNode,out var mergedModel,out var mergedType,runId)){
            optimizedNode=mergedNode;
            optimizedSemanticModel=mergedModel;
            optimizedContainingType=mergedType;
            changed=true;
            if(TryRewriteScalarAlgebra(optimizedNode,optimizedSemanticModel,optimizedContainingType,out var tidiedNode,out var tidiedModel,out var tidiedType,runId,4)){
                optimizedNode=tidiedNode;
                optimizedSemanticModel=tidiedModel;
                optimizedContainingType=tidiedType;
            }
        }
        return changed;
    }
    private readonly record struct SyntaxOptimizationState<TSyntax>(
        TSyntax Node,
        SemanticModel SemanticModel,
        INamedTypeSymbol ContainingType)
        where TSyntax:SyntaxNode;

    private bool TryOptimizeGlobalFixedPoint<TSyntax>(
        TSyntax node,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        out TSyntax optimizedNode,
        out SemanticModel optimizedSemanticModel,
        out INamedTypeSymbol optimizedContainingType)
        where TSyntax:SyntaxNode{
        var initial=new SyntaxOptimizationState<TSyntax>(node,semanticModel,containingType);
        var trace=this.state.Trace;
        var runId=trace?.BeginRun(OptimizationLayer.Syntax)??0;
        var result=FixedPointRunner.Run(
            initial,
            (state,round)=>RunGlobalOptimizationRound(state,round,runId,trace),
            static state=>OptimizationTraceText.Syntax(state.Node.WithoutTrivia()));
        trace?.EndRun(runId,OptimizationLayer.Syntax,result.RoundCount,result.Termination);
        optimizedNode=result.State.Node;
        optimizedSemanticModel=result.State.SemanticModel;
        optimizedContainingType=result.State.ContainingType;
        return !SyntaxFactory.AreEquivalent(node,optimizedNode);
    }

    private FixedPointRoundResult<SyntaxOptimizationState<TSyntax>> RunGlobalOptimizationRound<TSyntax>(
        SyntaxOptimizationState<TSyntax> state,
        int round,
        int runId,
        OptimizationTraceCollector? trace)
        where TSyntax:SyntaxNode{
        var checkpoint=trace?.Checkpoint??0;
        var current=state;
        var changed=false;
        var completedPasses=0;

        if((this.state.Configuration.Optimizations&LinqOptimizations.Rewrite)!=0){
            completedPasses++;
            var edits=trace is null?null:new List<(SyntaxNode Before,SyntaxNode After)>();
            var rewritten=AlgebraicRewriter.Rewrite(current.Node,current.SemanticModel,edits);
            if(!SyntaxFactory.AreEquivalent(current.Node,rewritten)){
                if(!TryRebindRewritten(current.Node,rewritten,current.SemanticModel,current.ContainingType,"TsavoriteGlobalAlgebraicRewrite",out var nextNode,out var nextModel,out var nextType)){
                    trace?.Rollback(checkpoint);
                    return FixedPointRoundResult<SyntaxOptimizationState<TSyntax>>.RebindFailure(state);
                }
                if(edits is not null){trace!.RecordSyntaxChanges(runId,nameof(AlgebraicRewriter),"Algebraic.Rewrite",round,1,current.Node,edits);}
                current=new(nextNode,nextModel,nextType);
                changed=true;
            }
        }

        if((this.state.Configuration.Optimizations&LinqOptimizations.PredicatePushdown)!=0){
            completedPasses++;
            var edits=trace is null?null:new List<(SyntaxNode Before,SyntaxNode After)>();
            var rewritten=OptimizeVisitor.Optimize(current.Node,current.SemanticModel,edits);
            if(!SyntaxFactory.AreEquivalent(current.Node,rewritten)){
                if(!TryRebindRewritten(current.Node,rewritten,current.SemanticModel,current.ContainingType,"TsavoriteGlobalPredicatePushdown",out var nextNode,out var nextModel,out var nextType)){
                    trace?.Rollback(checkpoint);
                    return FixedPointRoundResult<SyntaxOptimizationState<TSyntax>>.RebindFailure(state);
                }
                if(edits is not null){trace!.RecordSyntaxChanges(runId,nameof(OptimizeVisitor),"Optimize.PredicatePushdown",round,2,current.Node,edits);}
                current=new(nextNode,nextModel,nextType);
                changed=true;
            }
        }

        if((this.state.Configuration.Optimizations&LinqOptimizations.ProjectionMerge)!=0){
            completedPasses++;
            var edits=trace is null?null:new List<(SyntaxNode Before,SyntaxNode After)>();
            var rewritten=ProjectionMergeVisitor.Merge(current.Node,current.SemanticModel,edits);
            if(!SyntaxFactory.AreEquivalent(current.Node,rewritten)){
                if(!TryRebindRewritten(current.Node,rewritten,current.SemanticModel,current.ContainingType,"TsavoriteGlobalProjectionMerge",out var nextNode,out var nextModel,out var nextType)){
                    trace?.Rollback(checkpoint);
                    return FixedPointRoundResult<SyntaxOptimizationState<TSyntax>>.RebindFailure(state);
                }
                if(edits is not null){trace!.RecordSyntaxChanges(runId,nameof(ProjectionMergeVisitor),"Projection.Merge",round,3,current.Node,edits);}
                current=new(nextNode,nextModel,nextType);
                changed=true;
            }
        }

        for(var pass=0;pass<completedPasses;pass++){
            trace?.MarkPass();
        }
        if(changed){
            return FixedPointRoundResult<SyntaxOptimizationState<TSyntax>>.ChangedState(current);
        }
        return FixedPointRoundResult<SyntaxOptimizationState<TSyntax>>.Unchanged(current);
    }
    private bool TryRewriteScalarAlgebra<TSyntax>(
        TSyntax node,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        out TSyntax rewrittenNode,
        out SemanticModel rewrittenSemanticModel,
        out INamedTypeSymbol rewrittenContainingType,
        int runId,
        int pass)
        where TSyntax : SyntaxNode {
        rewrittenNode=node;
        rewrittenSemanticModel=semanticModel;
        rewrittenContainingType=containingType;
        var changed = false;
        for(var iteration = 0;iteration<8;iteration++) {
            if((this.state.Configuration.Optimizations&LinqOptimizations.Rewrite)==0) {
                break;
            }
            var trace=this.state.Trace;
            var edits=trace is null?null:new List<(SyntaxNode Before,SyntaxNode After)>();
            var rewritten = AlgebraicRewriter.Rewrite(rewrittenNode,rewrittenSemanticModel,edits);
            if(!TryRebindRewritten(rewrittenNode,rewritten,rewrittenSemanticModel,rewrittenContainingType,"TsavoriteAlgebraicRewrite",
                out var nextNode,out var nextModel,out var nextType)) {
                break;
            }
            if(edits is not null){
                trace!.RecordSyntaxChanges(runId,nameof(AlgebraicRewriter),"Algebraic.Rewrite",iteration+1,pass,rewrittenNode,edits);
                trace.MarkPass();
            }
            rewrittenNode=nextNode;
            rewrittenSemanticModel=nextModel;
            rewrittenContainingType=nextType;
            changed=true;
        }
        return changed;
    }

    /// <summary>
    /// <see cref="OptimizeVisitor"/> で Where を葉へ押し下げる（Select/SelectMany の carrier 逆解析、
    /// Join/LeftJoin の片側依存 predicate 移動と AND 連言分割、Distinct/OrderBy/Concat 等の前段挿入）。
    /// <see cref="OptimizeVisitor"/> は合成ノードに意味論ゲートを掛けられないため 1 パスにつき経路ごと 1 書換しか行わない。
    /// 取りこぼしを無くすよう、変化が無くなるまで「書換→再束縛」を繰り返す。
    /// </summary>
    private bool TryPushDownPredicates<TSyntax>(
        TSyntax node,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        out TSyntax pushedNode,
        out SemanticModel pushedSemanticModel,
        out INamedTypeSymbol pushedContainingType,
        int runId)
        where TSyntax : SyntaxNode {
        pushedNode=node;
        pushedSemanticModel=semanticModel;
        pushedContainingType=containingType;
        var changed = false;
        for(var iteration = 0;iteration<8;iteration++) {
            if((this.state.Configuration.Optimizations&LinqOptimizations.PredicatePushdown)==0) {
                break;
            }
            var trace=this.state.Trace;
            var edits=trace is null?null:new List<(SyntaxNode Before,SyntaxNode After)>();
            var rewritten = OptimizeVisitor.Optimize(pushedNode,pushedSemanticModel,edits);
            if(!TryRebindRewritten(pushedNode,rewritten,pushedSemanticModel,pushedContainingType,"TsavoritePredicatePushdown",
                out var nextNode,out var nextModel,out var nextType)) {
                break;
            }
            if(edits is not null){
                trace!.RecordSyntaxChanges(runId,nameof(OptimizeVisitor),"Optimize.PredicatePushdown",iteration+1,2,pushedNode,edits);
                trace.MarkPass();
            }
            pushedNode=nextNode;
            pushedSemanticModel=nextModel;
            pushedContainingType=nextType;
            changed=true;
        }
        return changed;
    }

    /// <summary>
    /// <see cref="ProjectionMergeVisitor"/> で射影を直下の selector / result selector へ吸収する
    /// （Select(f).Select(g)→Select(g∘f)、Join/SelectMany の result selector と後続 Select の融合）。
    /// 述語プッシュダウンより後に走らせること。Join(..).Where(..).Select(..) は Join と Select が
    /// 隣接していないため、Where を葉へ退けた後でないと透過 carrier が消えない。
    /// <see cref="ProjectionMergeVisitor"/> も 1 パスにつき経路ごと 1 書換しか行わないので、
    /// 変化が無くなるまで「書換→再束縛」を繰り返す。1 書換ごとに Select 呼び出しが 1 個減るので必ず止まる。
    /// </summary>
    private bool TryMergeProjections<TSyntax>(
        TSyntax node,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        out TSyntax mergedNode,
        out SemanticModel mergedSemanticModel,
        out INamedTypeSymbol mergedContainingType,
        int runId)
        where TSyntax : SyntaxNode {
        mergedNode=node;
        mergedSemanticModel=semanticModel;
        mergedContainingType=containingType;
        var changed = false;
        for(var iteration = 0;iteration<8;iteration++) {
            if((this.state.Configuration.Optimizations&LinqOptimizations.ProjectionMerge)==0) {
                break;
            }
            var trace=this.state.Trace;
            var edits=trace is null?null:new List<(SyntaxNode Before,SyntaxNode After)>();
            var rewritten = ProjectionMergeVisitor.Merge(mergedNode,mergedSemanticModel,edits);
            if(!TryRebindRewritten(mergedNode,rewritten,mergedSemanticModel,mergedContainingType,"TsavoriteProjectionMerge",
                out var nextNode,out var nextModel,out var nextType)) {
                break;
            }
            if(edits is not null){
                trace!.RecordSyntaxChanges(runId,nameof(ProjectionMergeVisitor),"Projection.Merge",iteration+1,3,mergedNode,edits);
                trace.MarkPass();
            }
            mergedNode=nextNode;
            mergedSemanticModel=nextModel;
            mergedContainingType=nextType;
            changed=true;
        }
        return changed;
    }

    /// <summary>
    /// 書き換え済みノード <paramref name="rewritten"/> を元ツリーへ差し込み、新 <see cref="Compilation"/> を作って
    /// セマンティックモデルと包含型を取り直す共通処理。<paramref name="node"/> と等価なら false を返し、out は元の値のまま。
    /// </summary>
    private bool TryRebindRewritten<TSyntax>(
        TSyntax node,
        SyntaxNode rewritten,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        string annotationKind,
        out TSyntax reboundNode,
        out SemanticModel reboundSemanticModel,
        out INamedTypeSymbol reboundContainingType)
        where TSyntax : SyntaxNode {
        reboundNode=node;
        reboundSemanticModel=semanticModel;
        reboundContainingType=containingType;
        if(SyntaxFactory.AreEquivalent(node,rewritten)) {
            return false;
        }

        var annotation = new SyntaxAnnotation(annotationKind);
        var annotated = rewritten.WithAdditionalAnnotations(annotation);
        var root = node.SyntaxTree.GetRoot();
        var newRoot = root.ReplaceNode(node,annotated);
        var newTree = newRoot.SyntaxTree;
        var newCompilation = semanticModel.Compilation.ReplaceSyntaxTree(node.SyntaxTree,newTree);
        var newModel = newCompilation.GetSemanticModel(newTree);
        var annotatedNode = newTree.GetRoot()
            .GetAnnotatedNodes(annotation)
            .OfType<TSyntax>()
            .SingleOrDefault();
        if(annotatedNode is null) {
            return false;
        }

        var typeDeclaration = annotatedNode.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().FirstOrDefault();
        if(typeDeclaration is null||newModel.GetDeclaredSymbol(typeDeclaration) is not INamedTypeSymbol newContainingType) {
            return false;
        }

        reboundNode=annotatedNode;
        reboundSemanticModel=newModel;
        reboundContainingType=newContainingType;
        return true;
    }

    private string クエリLowering確認コメント生成(SyntaxNode original,SyntaxNode lowered){
        // 式本体の改行は維持し、診断表示の全行をコメント内に閉じ込める。
        var text=$"Tsavorite query lowered: {NormalizeExpressionText(original.ToString())}=>{NormalizeExpressionText(lowered.ToString())}";
        return "// "+text.Replace("\r\n","\n",StringComparison.Ordinal)
            .Replace('\r','\n').Replace('\u0085','\n').Replace('\u2028','\n').Replace('\u2029','\n')
            .Replace("\n","\n// ",StringComparison.Ordinal);
    }

    // クエリ式を直接 Fragment チェーンへ変換し "return <result>;" を出力する旧フォールバック。
    // 通常は TryLowerQueriesToExtensionMethods でクエリ式を拡張メソッドチェーンへ下げてから既存の LINQ パスで処理する。
    private bool クエリ式本体生成(
        QueryExpressionSyntax queryExpression,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        ref int uniqueNumber,
        bool methodIsStatic,
        ref string staticMethods,
        List<string> unsafeAccessorCollector,
        List<Fragment> generatedFragments,
        StringBuilder builder,
        ref int linqInvocationCount,
        HashSet<string> usedNames) {
        var fromClause = queryExpression.FromClause;
        var body = queryExpression.Body;

        // let / join は未対応（フォールバック）。group は SelectOrGroup で別途チェック。
        if(body.Clauses.Any(static c => c is LetClauseSyntax or JoinClauseSyntax)) {
            return false;
        }
        if(body.SelectOrGroup is GroupClauseSyntax) {
            return false;
        }

        var paramName = fromClause.Identifier.ValueText;
        var sourceExpression = fromClause.Expression;

        // Source fragment を構築
        if(!単独列挙ソースフラグメント生成(semanticModel,sourceExpression,containingType,
            ref uniqueNumber,out var sourceFragment,out var sourceStaticMethods,unsafeAccessorCollector)) {
            return false;
        }
        staticMethods=静的メソッドコード連結(staticMethods,sourceStaticMethods);
        Enumerable currentFragment = sourceFragment;

        // Where 節
        foreach(var clause in body.Clauses.OfType<WhereClauseSyntax>()) {
            var predBody = RenderExpressionForGeneratedMethod(
                clause.Condition,semanticModel,containingType,unsafeAccessorCollector);
            var whereFunc = new LambdaFunc {
                InlineBody=predBody,
                ParameterNames=new[] { paramName },
                ParameterTypeNames=new[] { currentFragment.ElementType },
                ReturnTypeName="bool",
                CanInlineAssign=false,
                CanGenerateMethod=true,
            };
            if(!OperatorRegistry.TryCreateDirect("Where",string.Empty,new DirectFragmentArguments(uniqueNumber++,new object?[] { currentFragment,whereFunc }),out var whereDirect)
                ||whereDirect is not Enumerable whereFragment) {
                return false;
            }
            ApplyCounterInstrumentation(whereFragment,semanticModel,clause);
            staticMethods=静的メソッドコード連結(staticMethods,whereFragment.GetEnumeratorStruct);
            currentFragment=whereFragment;
        }

        // OrderBy / ThenBy 節
        foreach(var clause in body.Clauses.OfType<OrderByClauseSyntax>()) {
            var orderings = clause.Orderings.ToList();
            for(var i = 0;i<orderings.Count;i++) {
                var ordering = orderings[i];
                var keyBody = RenderExpressionForGeneratedMethod(
                    ordering.Expression,semanticModel,containingType,unsafeAccessorCollector);
                var keyTypeName = semanticModel.GetTypeInfo(ordering.Expression).Type?
                    .ToDisplayString(完全修飾形式)??"object";
                var orderFunc = new LambdaFunc {
                    InlineBody=keyBody,
                    ParameterNames=new[] { paramName },
                    ParameterTypeNames=new[] { currentFragment.ElementType },
                    ReturnTypeName=keyTypeName,
                    CanInlineAssign=false,
                    CanGenerateMethod=true,
                };
                var isDescending = ordering.AscendingOrDescendingKeyword.IsKind(SyntaxKind.DescendingKeyword);
                var obMethodName = i==0
                    ? (isDescending ? "OrderByDescending" : "OrderBy")
                    : (isDescending ? "ThenByDescending" : "ThenBy");
                if(!OperatorRegistry.TryCreateDirect(obMethodName,string.Empty,new DirectFragmentArguments(uniqueNumber++,new object?[] { currentFragment,orderFunc }),out var orderByDirect)
                    ||orderByDirect is not Enumerable obFragment) {
                    return false;
                }
                ApplyCounterInstrumentation(obFragment,semanticModel,ordering);
                staticMethods=静的メソッドコード連結(staticMethods,obFragment.GetEnumeratorStruct);
                currentFragment=obFragment;
            }
        }

        // Select 節（identity select は不要）
        if(body.SelectOrGroup is SelectClauseSyntax selectClause) {
            var selectExpr = selectClause.Expression;
            var isIdentitySelect = selectExpr is IdentifierNameSyntax { Identifier.ValueText: var sid }&&sid==paramName;
            if(!isIdentitySelect) {
                var selectorBody = RenderExpressionForGeneratedMethod(
                    selectExpr,semanticModel,containingType,unsafeAccessorCollector);
                var resultTypeName2 = semanticModel.GetTypeInfo(selectExpr).Type?
                    .ToDisplayString(完全修飾形式)??"object";
                var selectFunc = new LambdaFunc {
                    InlineBody=selectorBody,
                    ParameterNames=new[] { paramName },
                    ParameterTypeNames=new[] { currentFragment.ElementType },
                    ReturnTypeName=resultTypeName2,
                    CanInlineAssign=true,
                    CanGenerateMethod=true,
                };
                if(!OperatorRegistry.TryCreateDirect("Select",string.Empty,new DirectFragmentArguments(uniqueNumber++,new object?[] { currentFragment,selectFunc }),out var selectDirect)
                    ||selectDirect is not Enumerable selectFrag) {
                    return false;
                }
                ApplyCounterInstrumentation(selectFrag,semanticModel,selectClause);
                staticMethods=静的メソッドコード連結(staticMethods,selectFrag.GetEnumeratorStruct);
                currentFragment=selectFrag;
            }
        }

        linqInvocationCount++;
        var tempName2 = AllocateName(usedNames,"queryResult");
        ApplyCounterInstrumentation(currentFragment,semanticModel,queryExpression);
        this.生成フラグメントを記録(currentFragment,queryExpression,generatedFragments);
        var returnTypeName = semanticModel.GetTypeInfo(queryExpression).Type?.ToDisplayString(完全修飾形式)
            ??semanticModel.GetTypeInfo(queryExpression).ConvertedType?.ToDisplayString(完全修飾形式)
            ??"object";
        if(!フラグメント実行文追加(builder,currentFragment,tempName2,returnTypeName,usedNames)) {
            return false;
        }
        builder.AppendLine($"return {tempName2};");
        return true;
    }
    /// <summary>
    /// <c>T x = expr, y = expr2;</c> のようなローカル変数宣言文を生成する。
    /// 型名はセマンティックモデルで解決して完全修飾し、初期化式は
    /// <see cref="RenderExpressionForGeneratedMethod"/> と <paramref name="replacementMap"/> で LINQ 一時変数に置換する。
    /// <c>var</c> はそのまま出力する。
    /// using / await using 宣言のキーワードを保持し、元のブロック末尾で解放する。
    /// </summary>
    private string ローカル変数宣言生成(
        LocalDeclarationStatementSyntax statement,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        IReadOnlyDictionary<string,string>? replacementMap = null,
        List<string>? unsafeAccessorCollector = null) {
        var variables = statement.Declaration.Variables.Select(variable => {
            if(variable.Initializer?.Value is null) {
                return variable.ToString();
            }
            return $"{variable.Identifier.ValueText}={RenderExpressionForGeneratedMethod(variable.Initializer.Value,semanticModel,containingType,unsafeAccessorCollector,replacementMap)}";
        });
        var declType = statement.Declaration.Type;
        string typeName;
        if(declType is IdentifierNameSyntax { IsVar: true }) {
            typeName="var";
        } else {
            var typeSymbol = semanticModel.GetTypeInfo(declType).Type;
            typeName=typeSymbol is not null
                ? typeSymbol.ToDisplayString(完全修飾形式)
                : NormalizeExpressionText(declType.ToString());
        }
        var prefix=string.Empty;
        if(!statement.AwaitKeyword.IsKind(SyntaxKind.None)){
            prefix+="await ";
        }
        if(!statement.UsingKeyword.IsKind(SyntaxKind.None)){
            prefix+="using ";
        }
        return $"{prefix}{typeName} {string.Join(", ",variables)};";
    }

    // 取り込んだメンバーの LINQ が、すべて元の System.Linq の呼び出しのまま残すものだったか。展開するものが無くても、本体はそのまま正しい。
    private static bool OnlySystemCallsRemain(SyntaxNode body,SemanticModel semanticModel) {
        var calls = body.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(invocation => semanticModel.GetSymbolInfo(invocation).Symbol is IMethodSymbol method&&SystemLinqEnumerableメソッド判定(method.ReducedFrom??method))
            .ToArray();
        return calls.Length!=0&&calls.All(invocation => SystemEvaluationAnalysis.IsKept(invocation,semanticModel));
    }

    /// <summary>
    /// 文の直下にある「最も外側の」 LINQ 拡張メソッド呼び出しを出現順に列挙する。
    /// <br/>除外条件:
    /// <list type="bullet">
    ///   <item><description>ラムダ式の内部にある呼び出し（ラムダ内の LINQ は別の Fragment 生成パスで処理される）。</description></item>
    ///   <item><description>メソッドの中で宣言した関数の内部にある呼び出し（<see cref="TryRenderLocalFunctionWithExpandedBody"/> が関数の中で展開する）。</description></item>
    ///   <item><description>別の LINQ 呼び出しの内側にある呼び出し（メソッドチェーンの途中ノードは最外ノードとして扱う）。</description></item>
    ///   <item><description>静的呼び出し（<c>ReducedFrom == null</c>）および out/ref パラメータを持つメソッド。</description></item>
    /// </list>
    /// </summary>
    private List<InvocationExpressionSyntax> 外側LINQ呼び出し取得(StatementSyntax statement,SemanticModel semanticModel) {
        return statement.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            // 拡張メソッド呼び出し、または Range/Repeat/Empty root を対象とし、out/ref パラメータ持ちは除外する
            .Where(invocation => SystemLinqEnumerable呼び出し判定(invocation,semanticModel)
                &&!StaysSystemCall(invocation,semanticModel)
                &&semanticModel.GetSymbolInfo(invocation).Symbol is IMethodSymbol method
                &&(method.ReducedFrom is not null||IsKnownEnumerableRootMethod(method)||IsStaticSystemEnumerableLowerable(method)
                    ||PipelineBuilder.IsStaticRangeUnionCount(semanticModel,invocation,method)
                    ||PipelineBuilder.IsStaticToArrayOfPreservedUnion(semanticModel,invocation,method))
                &&!(method.ReducedFrom??method).Parameters.Any(static p => p.RefKind!=RefKind.None))
            .Where(invocation => !invocation.Ancestors()
                .TakeWhile(ancestor => ancestor!=statement)
                .OfType<LambdaExpressionSyntax>()
                .Any())
            .Where(invocation => !invocation.Ancestors()
                .TakeWhile(ancestor => ancestor!=statement.Parent)
                .OfType<LocalFunctionStatementSyntax>()
                .Any())
            .Where(invocation => !invocation.Ancestors()
                .TakeWhile(ancestor => ancestor!=statement)
                .OfType<InvocationExpressionSyntax>()
                .Any(ancestorInvocation => SystemLinqEnumerable呼び出し判定(ancestorInvocation,semanticModel)))
            // レシーバーが静的 System.Linq.Enumerable 呼び出しかつ Fragment 対応メソッドの場合は傍受しない。
            // Fragment 対応メソッドは拡張メソッド形式 source.X(...) でも呼ばれるため、
            // static 形式 Enumerable.X(source,...) は "正解値" として元コードのまま保持する。
            // Fragment 非対応メソッド（Repeat/Range/Empty 等）は DuckTypingRoot として展開を継続する。
            .Where(invocation =>
                !(invocation.Expression is MemberAccessExpressionSyntax { Expression: var receiver }
                &&括弧除去(receiver) is InvocationExpressionSyntax receiverInvocation
                &&semanticModel.GetSymbolInfo(receiverInvocation).Symbol is IMethodSymbol { ReducedFrom: null } receiverMethod
                &&SystemLinqEnumerableメソッド判定(receiverMethod)
                &&!IsKnownEnumerableRootMethod(receiverMethod)
                &&Enumerableメソッドがフラグメント対応済みか(receiverMethod.Name)
                // 検証と評価の順序を保つため元の呼び出しのまま残す静的な Union は、受け手として傍受を続ける(TargetDiscovery と同じ判定)。
                &&!PipelineBuilder.PreservesSystemUnionCall(semanticModel,receiverInvocation,receiverMethod)))
            .OrderBy(static invocation => invocation.SpanStart)
            .ToList();
    }
    /// <summary>
    /// 式本体版 <see cref="外側LINQ呼び出し取得"/>。
    /// <c>SyntaxFactory.ReturnStatement(アロー式)</c> のような合成ノードを避け、元ツリーのノードを直接 root として使う。
    /// <br/>境界を <c>expression.Parent</c> にする理由:
    /// expression（例: <c>.ToArray()</c>）自体が最外の LINQ 呼び出しであるとき、
    /// 祖先走査の境界を expression にすると expression 自身が TakeWhile から抜け落ち、
    /// その直下の <c>.Select()</c> が「外側に LINQ なし」と誤判定されて二重生成される。
    /// statement 版は statement が境界なので問題ない。
    /// </summary>
    private List<InvocationExpressionSyntax> 外側LINQ呼び出し取得_式(ExpressionSyntax expression,SemanticModel semanticModel) {
        // expression 自身が最外の LINQ 呼び出しになりうる（例: 式本体=>xxx.Where(...).Select(...).ToArray()）。
        // 祖先走査の境界を expression ではなく expression.Parent にしないと、expression(=.ToArray()) 自身が
        // TakeWhile から抜け落ち、その直下の .Select() が「外側に LINQ なし」と誤判定され __linq1 として
        // 二重生成される。statement 版は statement が境界なので問題ないが、式本体版はここで明示的に1段上げる。
        var boundary = expression.Parent;
        return expression.DescendantNodesAndSelf()
            .OfType<InvocationExpressionSyntax>()
            .Where(invocation => SystemLinqEnumerable呼び出し判定(invocation,semanticModel)
                &&!StaysSystemCall(invocation,semanticModel)
                &&semanticModel.GetSymbolInfo(invocation).Symbol is IMethodSymbol method
                &&(method.ReducedFrom is not null||IsKnownEnumerableRootMethod(method)||IsStaticSystemEnumerableLowerable(method)
                    ||PipelineBuilder.IsStaticRangeUnionCount(semanticModel,invocation,method)
                    ||PipelineBuilder.IsStaticToArrayOfPreservedUnion(semanticModel,invocation,method))
                &&!(method.ReducedFrom??method).Parameters.Any(static p => p.RefKind!=RefKind.None))
            .Where(invocation => !invocation.Ancestors()
                .TakeWhile(ancestor => ancestor!=boundary)
                .OfType<LambdaExpressionSyntax>()
                .Any())
            .Where(invocation => !invocation.Ancestors()
                .TakeWhile(ancestor => ancestor!=boundary)
                .OfType<InvocationExpressionSyntax>()
                .Any(ancestorInvocation => SystemLinqEnumerable呼び出し判定(ancestorInvocation,semanticModel)))
            // レシーバーが静的 System.Linq.Enumerable 呼び出しかつ Fragment 対応メソッドの場合は傍受しない。
            // Fragment 非対応メソッド（Repeat/Range/Empty 等）は DuckTypingRoot として展開を継続する。
            .Where(invocation =>
                !(invocation.Expression is MemberAccessExpressionSyntax { Expression: var receiver }
                &&括弧除去(receiver) is InvocationExpressionSyntax receiverInvocation
                &&semanticModel.GetSymbolInfo(receiverInvocation).Symbol is IMethodSymbol { ReducedFrom: null } receiverMethod
                &&SystemLinqEnumerableメソッド判定(receiverMethod)
                &&!IsKnownEnumerableRootMethod(receiverMethod)
                &&Enumerableメソッドがフラグメント対応済みか(receiverMethod.Name)
                // 検証と評価の順序を保つため元の呼び出しのまま残す静的な Union は、受け手として傍受を続ける(TargetDiscovery と同じ判定)。
                &&!PipelineBuilder.PreservesSystemUnionCall(semanticModel,receiverInvocation,receiverMethod)))
            .OrderBy(static invocation => invocation.SpanStart)
            .ToList();
    }
    /// <summary>
    /// 呼び出し式が <c>System.Linq.Enumerable</c> または <c>System.MemoryExtensions.Contains</c> の
    /// メソッドであるかを判定する。
    /// <c>MemoryExtensions.Contains</c> は <c>Span&lt;T&gt;</c>/<c>ReadOnlySpan&lt;T&gt;</c> の
    /// 拡張メソッドとして LINQ 的に使われるため対象に含める。
    /// </summary>
    private static bool IsStaticSystemEnumerableLowerable(IMethodSymbol method) =>
        method.ReducedFrom is null
        &&((method.Name=="Contains"&&method.Parameters.Length is 2 or 3)
            ||(method.Name=="Reverse"&&method.Parameters.Length==1))
        &&method.ContainingType.Name=="Enumerable"
        &&method.ContainingNamespace.ToDisplayString()=="System.Linq";

    private bool SystemLinqEnumerable呼び出し判定(InvocationExpressionSyntax invocation,SemanticModel semanticModel) {
        return IsSupportedLinqInvocation(invocation,semanticModel);
    }
}
}
