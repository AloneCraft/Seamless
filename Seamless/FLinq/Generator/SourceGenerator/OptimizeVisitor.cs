using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CSharp;
using static Seamless.FLinq.Generator.CarrierAnalysis;
namespace Seamless.FLinq.Generator;
// クエリ式を拡張メソッドの並びへ書き換える段(QueryToExtensionMethodRewriter)と、Where の押し下げなど
// 連鎖を書き換える最適化の訪問器。クエリ式の書き換えは C# コンパイラの変換に合わせる:
// 型付きの範囲変数は Cast<T>()、他の句に続く恒等の select は省く、let / from / join の透明識別子は
// 名前付きの ValueTuple(匿名型にしない)。
internal sealed class OptimizeVisitor:CSharpSyntaxRewriter {
    // クエリ式(from … select / group)を Where / OrderBy / Select / SelectMany / Join / GroupJoin / GroupBy の呼び出しへ書き換える。
    // 書き換えられない句を含む式は、そのまま残す。
    private sealed class QueryToExtensionMethodRewriter:CSharpSyntaxRewriter {
        private int transparentNumber;
        public override SyntaxNode? VisitQueryExpression(QueryExpressionSyntax node) =>
            CanLowerQuery(node) ? this.LowerQueryExpression(node) : base.VisitQueryExpression(node);
        private static bool CanLowerQuery(QueryExpressionSyntax query) => CanLowerQueryBody(query.Body)&&CanLowerAdvancedShape(query);
        private static bool CanLowerQueryBody(QueryBodySyntax body) {
            if(body.SelectOrGroup is not SelectClauseSyntax and not GroupClauseSyntax) {
                return false;
            }
            if(body.Clauses.Any(static clause => clause is not WhereClauseSyntax and not OrderByClauseSyntax and not LetClauseSyntax and not FromClauseSyntax and not JoinClauseSyntax)) {
                return false;
            }
            return body.Continuation is null||CanLowerQueryBody(body.Continuation.Body);
        }
        // 形の制限を足すときの入口。いまは書き換えられる形をすべて通す。
        private static bool CanLowerAdvancedShape(QueryExpressionSyntax query) => true;
        private ExpressionSyntax LowerQueryExpression(QueryExpressionSyntax query) {
            var from = query.FromClause;
            var source = CastIfTyped((ExpressionSyntax)this.Visit(from.Expression)!,from.Type);
            var state = QueryState.FromRange(from.Identifier.ValueText,null);
            return this.LowerQueryBody(source,state,query.Body);
        }
        private ExpressionSyntax LowerQueryBody(ExpressionSyntax source,QueryState state,QueryBodySyntax body) {
            foreach(var clause in body.Clauses) {
                switch(clause) {
                    case WhereClauseSyntax whereClause:
                        source=CreateSequenceCall(
                            source,
                            "Where",
                            CreateLambda(state.ParameterName,state.ParameterType,state.Rewrite((ExpressionSyntax)this.Visit(whereClause.Condition)!)));
                        break;
                    case OrderByClauseSyntax orderByClause:
                        source=this.LowerOrderByClause(source,state,orderByClause);
                        break;
                    case LetClauseSyntax letClause:
                        source=this.LowerLetClause(source,ref state,letClause);
                        break;
                    case FromClauseSyntax fromClause:
                        source=this.LowerFromClause(source,ref state,fromClause);
                        break;
                    case JoinClauseSyntax joinClause:
                        source=this.LowerJoinClause(source,ref state,joinClause);
                        break;
                    default:
                        return source;
                }
            }

            // C# の仕様どおり、他の句に続く恒等の select は呼び出しにしない(from x in s select x だけは Select を残す)。
            var identitySelect = body.Clauses.Count>0
                &&body.SelectOrGroup is SelectClauseSyntax identity
                &&IsRangeVariable(state,identity.Expression);
            if(!identitySelect) {
                source=this.LowerSelectOrGroup(source,state,body.SelectOrGroup);
            }
            if(body.Continuation is not { } continuation) {
                return source;
            }

            return this.LowerQueryBody(
                source,
                QueryState.FromRange(continuation.Identifier.ValueText,null),
                continuation.Body);
        }
        private ExpressionSyntax LowerOrderByClause(ExpressionSyntax source,QueryState state,OrderByClauseSyntax orderByClause) {
            var orderings = orderByClause.Orderings;
            for(var i = 0;i<orderings.Count;i++) {
                var ordering = orderings[i];
                var descending = ordering.AscendingOrDescendingKeyword.IsKind(SyntaxKind.DescendingKeyword);
                var method = i==0
                    ? descending ? "OrderByDescending" : "OrderBy"
                    : descending ? "ThenByDescending" : "ThenBy";
                source=CreateSequenceCall(
                    source,
                    method,
                    CreateLambda(state.ParameterName,state.ParameterType,state.Rewrite((ExpressionSyntax)this.Visit(ordering.Expression)!)));
            }
            return source;
        }
        private ExpressionSyntax LowerLetClause(ExpressionSyntax source,ref QueryState state,LetClauseSyntax letClause) {
            var newBindings = state.Bindings.ToDictionary(static pair => pair.Key,static pair => pair.Value,StringComparer.Ordinal);
            newBindings[letClause.Identifier.ValueText]=state.Rewrite((ExpressionSyntax)this.Visit(letClause.Expression)!);
            var selectorBody = CreateTransparentTuple(newBindings);
            source=CreateSequenceCall(source,"Select",CreateLambda(state.ParameterName,state.ParameterType,selectorBody.Expression));
            state=QueryState.FromTransparent(this.FreshTransparentName(),selectorBody.Members);
            return source;
        }
        private ExpressionSyntax LowerFromClause(ExpressionSyntax source,ref QueryState state,FromClauseSyntax fromClause) {
            var collectionSelector = CreateLambda(
                state.ParameterName,
                state.ParameterType,
                state.Rewrite(CastIfTyped((ExpressionSyntax)this.Visit(fromClause.Expression)!,fromClause.Type)));
            var resultBindings = state.Bindings.ToDictionary(static pair => pair.Key,static pair => pair.Value,StringComparer.Ordinal);
            resultBindings[fromClause.Identifier.ValueText]=SyntaxFactory.IdentifierName(fromClause.Identifier);
            var resultTuple = CreateTransparentTuple(resultBindings);
            var resultSelector = CreateLambda(
                new ParameterSyntax[] {
                    CreateParameter(state.ParameterName,state.ParameterType),
                    CreateParameter(fromClause.Identifier.ValueText,null)
                },
                resultTuple.Expression);
            source=CreateSequenceCall(source,"SelectMany",collectionSelector,resultSelector);
            state=QueryState.FromTransparent(this.FreshTransparentName(),resultTuple.Members);
            return source;
        }
        private ExpressionSyntax LowerJoinClause(ExpressionSyntax source,ref QueryState state,JoinClauseSyntax joinClause) {
            var innerSource = CastIfTyped((ExpressionSyntax)this.Visit(joinClause.InExpression)!,joinClause.Type);
            var outerKey = CreateLambda(
                state.ParameterName,
                state.ParameterType,
                state.Rewrite((ExpressionSyntax)this.Visit(joinClause.LeftExpression)!));
            var innerKey = CreateLambda(
                joinClause.Identifier.ValueText,
                null,
                (ExpressionSyntax)this.Visit(joinClause.RightExpression)!);
            var resultBindings = state.Bindings.ToDictionary(static pair => pair.Key,static pair => pair.Value,StringComparer.Ordinal);
            var method = joinClause.Into is null ? "Join" : "GroupJoin";
            var resultName = joinClause.Into?.Identifier.ValueText??joinClause.Identifier.ValueText;
            resultBindings[resultName]=SyntaxFactory.IdentifierName(resultName);
            var resultTuple = CreateTransparentTuple(resultBindings);
            var resultSelector = CreateLambda(
                new ParameterSyntax[] {
                    CreateParameter(state.ParameterName,state.ParameterType),
                    CreateParameter(resultName,null)
                },
                resultTuple.Expression);
            source=CreateSequenceCall(source,method,innerSource,outerKey,innerKey,resultSelector);
            state=QueryState.FromTransparent(this.FreshTransparentName(),resultTuple.Members);
            return source;
        }
        private ExpressionSyntax LowerSelectOrGroup(ExpressionSyntax source,QueryState state,SelectOrGroupClauseSyntax selectOrGroup) {
            return selectOrGroup switch {
                SelectClauseSyntax selectClause => CreateSequenceCall(
                    source,
                    "Select",
                    CreateLambda(state.ParameterName,state.ParameterType,state.Rewrite((ExpressionSyntax)this.Visit(selectClause.Expression)!))),
                GroupClauseSyntax groupClause when IsRangeVariable(state,groupClause.GroupExpression) => CreateSequenceCall(
                    source,
                    "GroupBy",
                    CreateLambda(state.ParameterName,state.ParameterType,state.Rewrite((ExpressionSyntax)this.Visit(groupClause.ByExpression)!))),
                GroupClauseSyntax groupClause => CreateSequenceCall(
                    source,
                    "GroupBy",
                    CreateLambda(state.ParameterName,state.ParameterType,state.Rewrite((ExpressionSyntax)this.Visit(groupClause.ByExpression)!)),
                    CreateLambda(state.ParameterName,state.ParameterType,state.Rewrite((ExpressionSyntax)this.Visit(groupClause.GroupExpression)!))),
                _ => source,
            };
        }
        // 型付きの範囲変数(from int x in objs)は、C# の仕様どおり Cast<T>() を挟む。ラムダの引数型にすると要素型と食い違う。
        private static ExpressionSyntax CastIfTyped(ExpressionSyntax source,TypeSyntax? type) =>
            type is null
                ? source
                : SyntaxFactory.InvocationExpression(
                    SyntaxFactory.MemberAccessExpression(
                        SyntaxKind.SimpleMemberAccessExpression,
                        Wrap(source),
                        SyntaxFactory.GenericName(SyntaxFactory.Identifier("Cast"))
                            .WithTypeArgumentList(SyntaxFactory.TypeArgumentList(SyntaxFactory.SingletonSeparatedList(type)))));
        // 式が、透明識別子を介さない範囲変数そのものか(group x by … や select x の x)。
        private static bool IsRangeVariable(QueryState state,ExpressionSyntax expression) =>
            expression is IdentifierNameSyntax name
            &&name.Identifier.ValueText==state.ParameterName
            &&state.Bindings.TryGetValue(name.Identifier.ValueText,out var binding)
            &&binding is IdentifierNameSyntax bound
            &&bound.Identifier.ValueText==state.ParameterName;
        private string FreshTransparentName() => $"__q{this.transparentNumber++}";
        private static (TupleExpressionSyntax Expression,Dictionary<string,string> Members) CreateTransparentTuple(IReadOnlyDictionary<string,ExpressionSyntax> bindings) {
            var arguments = new List<ArgumentSyntax>();
            var members = new Dictionary<string,string>(StringComparer.Ordinal);
            var index = 1;
            foreach(var pair in bindings) {
                var memberName = $"Item{index++}";
                var argument = IsReservedTupleElementName(pair.Key)
                    ? SyntaxFactory.Argument(SyntaxFactory.ParenthesizedExpression(pair.Value))
                    : SyntaxFactory.Argument(pair.Value);
                if(!IsReservedTupleElementName(pair.Key)) {
                    argument=argument.WithNameColon(SyntaxFactory.NameColon(SyntaxFactory.IdentifierName(pair.Key)));
                    memberName=pair.Key;
                }
                arguments.Add(argument);
                members[pair.Key]=memberName;
            }
            // 利用者が書いた Select と見分ける印。範囲変数は、保存先の行と列をそのまま運ぶ。
            return (SyntaxFactory.TupleExpression(SyntaxFactory.SeparatedList(arguments)).WithAdditionalAnnotations(new SyntaxAnnotation(KeyNormalization.RangeVariablesAnnotation)),members);
        }
        private static bool IsReservedTupleElementName(string name) =>
            name=="Rest"
            ||name.Length>4
            &&name.StartsWith("Item",StringComparison.Ordinal)
            &&name[4] is >='1' and <='9'
            &&name.Skip(5).All(static c => c is >='0' and <='9');
        private static LambdaExpressionSyntax CreateLambda(string parameterName,TypeSyntax? parameterType,ExpressionSyntax body) {
            if(parameterType is null) {
                return SyntaxFactory.SimpleLambdaExpression(SyntaxFactory.Parameter(SyntaxFactory.Identifier(parameterName)),body);
            }
            return SyntaxFactory.ParenthesizedLambdaExpression(
                SyntaxFactory.ParameterList(SyntaxFactory.SingletonSeparatedList(CreateParameter(parameterName,parameterType))),
                body);
        }
        private static LambdaExpressionSyntax CreateLambda(IEnumerable<ParameterSyntax> parameters,ExpressionSyntax body) =>
            SyntaxFactory.ParenthesizedLambdaExpression(
                SyntaxFactory.ParameterList(SyntaxFactory.SeparatedList(parameters)),
                body);
        private static ParameterSyntax CreateParameter(string name,TypeSyntax? type) =>
            SyntaxFactory.Parameter(SyntaxFactory.Identifier(name)).WithType(type);
        private sealed class QueryState(string parameterName,TypeSyntax? parameterType,Dictionary<string,ExpressionSyntax> bindings) {
            public string ParameterName { get; } = parameterName;
            public TypeSyntax? ParameterType { get; } = parameterType;
            public Dictionary<string,ExpressionSyntax> Bindings { get; } = bindings;
            public static QueryState FromRange(string parameterName,TypeSyntax? parameterType) =>
                new(parameterName,parameterType,new Dictionary<string,ExpressionSyntax>(StringComparer.Ordinal) {
                    [parameterName]=SyntaxFactory.IdentifierName(parameterName),
                });
            public static QueryState FromTransparent(string parameterName,IReadOnlyDictionary<string,string> members) =>
                new(parameterName,null,members.ToDictionary(
                    static pair => pair.Key,
                    pair => (ExpressionSyntax)SyntaxFactory.MemberAccessExpression(
                        SyntaxKind.SimpleMemberAccessExpression,
                        SyntaxFactory.IdentifierName(parameterName),
                        SyntaxFactory.IdentifierName(pair.Value)),
                    StringComparer.Ordinal));
            public ExpressionSyntax Rewrite(ExpressionSyntax expression) =>
                new QueryBindingRewriter(this.Bindings).Visit(expression) as ExpressionSyntax??expression;
        }
        private sealed class QueryBindingRewriter(IReadOnlyDictionary<string,ExpressionSyntax> bindings):CSharpSyntaxRewriter {
            public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node) {
                if(!bindings.TryGetValue(node.Identifier.ValueText,out var replacement)||IsNonValueIdentifier(node)) {
                    return base.VisitIdentifierName(node);
                }
                return replacement.WithTriviaFrom(node);
            }
            private static bool IsNonValueIdentifier(IdentifierNameSyntax node) =>
                node.Parent is MemberAccessExpressionSyntax memberAccess&&memberAccess.Name==node
                ||node.Parent is NameEqualsSyntax
                ||node.Parent is NameColonSyntax
                ||node.Parent is MemberBindingExpressionSyntax;
        }
    }
    // Distinct は要素そのものをキーにするため、同じキーの要素は必ず同じ述語結果を持つ。
    // どれが代表として残っても結果は変わらないので押し下げてよい。
    private static readonly HashSet<string> PushWhereThroughUnaryMethods = new(StringComparer.Ordinal){
        "Distinct","Order","OrderBy","OrderDescending","OrderByDescending","Reverse",
    };
    // 【再追加禁止】DistinctBy/ExceptBy/IntersectBy/UnionBy への押し下げは実装しない。
    // DistinctBy は一度実装していたが不健全だったため除去した(SetOperationPushdown.
    // DistinctByDuplicateKeyRegression が退行テスト)。By系はキーで代表を1つ選ぶ操作
    // (FIRST_VALUE() OVER (PARTITION BY key) 相当)を内包しており、同じキーでも値・述語の
    // 結果が異なる要素が存在しうるため、フィルタを先に通すと代表選択自体が変わり結果が変わる。
    //   src=[(Key:1,Val:1),(Key:1,Val:2)] に対し
    //   src.DistinctBy(x=>x.Key).Where(x=>x.Val==2) は 代表(1,1) が述語で落ちて []
    //   src.Where(x=>x.Val==2).DistinctBy(x=>x.Key) は (1,2) が代表になり [(1,2)]
    // keySelector の単射性は静的に判定できないため、By系は一律に対象外とする。
    // Except/Intersect(非By)は要素そのものがキーなので選択の分配則が成り立ち、押し下げてよい。
    private static readonly HashSet<string> PushWhereThroughFirstSourceMethods = new(StringComparer.Ordinal){
        "Except","Intersect",
    };
    // 【再追加禁止】Concat への押し下げは実装しない。一度実装して計測したが利得がゼロだった。
    // σ_p(A++B) = σ_p(A)++σ_p(B) は成り立つものの、述語評価回数も通過要素数も変わらないため
    // 実行時間は原理的に改善しない。一方で述語が両辺へ複製されて生成コードが倍増する。
    // 差し引きで損になる。
    // Union は残す。ハッシュ集合へ入る要素数が実際に減るので利得がある。
    // 注: 以前ここに「第2ソースは引数位置なのでフラグメント化されず素の System.Linq.Where へ落ちる」
    // と書いていたが、FragmentBuilder が引数位置の列挙ソースも 列挙式フラグメント生成 でほどくように
    // なったため成り立たない。除外の根拠は上の「利得ゼロ」だけである。
    private static readonly HashSet<string> PushWhereThroughBothSourceMethods = new(StringComparer.Ordinal){
        "Union",
    };
    public static TSyntax RewriteQueriesToExtensionMethods<TSyntax>(TSyntax syntax) where TSyntax : SyntaxNode {
        return new QueryToExtensionMethodRewriter().Visit(syntax) as TSyntax??syntax;
    }
    private readonly SemanticModel model;
    private readonly INamedTypeSymbol? enumerableType;
    private readonly List<(SyntaxNode Before,SyntaxNode After)>? changes;
    private OptimizeVisitor(SemanticModel model,List<(SyntaxNode Before,SyntaxNode After)>? changes) {
        this.model=model;
        this.enumerableType=model.Compilation.GetTypeByMetadataName("System.Linq.Enumerable");
        this.changes=changes;
    }
    /// <summary>
    // Query lowering and carrier optimization details.
    // Query lowering and carrier optimization details.
    /// </summary>
    public static TSyntax Optimize<TSyntax>(TSyntax node,SemanticModel model,List<(SyntaxNode Before,SyntaxNode After)>? changes) where TSyntax : SyntaxNode {
        return new OptimizeVisitor(model,changes).Visit(node) as TSyntax??node;
    }
    // Query lowering and carrier optimization details.
    public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node) {
        if(SystemEvaluationAnalysis.IsKept(node,this.model)){return node;}
        var optimized = this.TryOptimizeInvocation(node);
        if(optimized is null){return base.VisitInvocationExpression(node);}
        this.changes?.Add((node,optimized));
        return optimized;
    }
    // Query lowering and carrier optimization details.
    private InvocationExpressionSyntax? TryOptimizeInvocation(InvocationExpressionSyntax invocation) {
        if(!this.TryGetLinqSequenceCall(invocation,out var wc)
            ||wc.MethodName!="Where"||wc.Arguments.Count!=1
            ||wc.Arguments[0].Expression is not LambdaExpressionSyntax wl
            ||GetLambdaParameterNames(wl).Count!=1
            ||wc.Source is not InvocationExpressionSyntax ui
            ||!this.TryGetLinqSequenceCall(ui,out var uc)) return null;
        if(uc.MethodName=="Select") return this.TryPushWhereThroughSelect(uc,wl,invocation);
        if(uc.MethodName=="SelectMany") return this.TryPushWhereThroughSelectMany(uc,wl,invocation);
        if(uc.MethodName is "Join" or "LeftJoin") return this.TryPushWhereThroughBinaryCarrier(uc,wl,3,invocation);
        // 並べ替え・Reverse の後は元の順序で必要な分だけ述語を評価する。前倒しで
        // System.Linq が読まない要素へ評価を増やさないよう、下流の全件消費を要求する。
        if(uc.MethodName is "Order" or "OrderBy" or "OrderDescending" or "OrderByDescending" or "Reverse"){
            if(!OrderFilterReorderSafety.CanMoveFilter(ui,wl,this.model)
                ||!DemandAnalysis.IsEntireSequenceConsumed(invocation,this.model,this.enumerableType)){
                return null;
            }
        }
        // 並べ替えの前へも押し下げる(並べ替える要素が減る)。ソースが既に並んでいるときは、並べ替えの段が溜めた値を確かめて並べ替えを省く。
        if(uc.MethodName is "Distinct" or "Except" or "Intersect" or "Union"
            &&(uc.Arguments.Count!=RequiredArgumentCount(uc.MethodName)
                ||this.model.GetTypeInfo(invocation).Type is not INamedTypeSymbol{TypeArguments.Length:1} sequence||!EvaluationEffectAnalysis.IsSameForEqualElements(wl,sequence.TypeArguments[0],this.model)
                ||!EvaluationEffectAnalysis.CanEvaluateEarly(wl,invocation,this.model,this.enumerableType))){
            return null;
        }
        if(PushWhereThroughUnaryMethods.Contains(uc.MethodName)||PushWhereThroughFirstSourceMethods.Contains(uc.MethodName)) {
            return RebuildCall(uc,MoveFilter(invocation,uc.Source,wl),uc.Arguments.Select(static a => a.Expression));
        }
        if(PushWhereThroughBothSourceMethods.Contains(uc.MethodName)) return TryPushWhereThroughBothSources(uc,wl,invocation);
        return null;
    }
    // Query lowering and carrier optimization details.
    // Query lowering and carrier optimization details.
    private bool TryGetLinqSequenceCall(InvocationExpressionSyntax invocation,out SequenceCallInfo call) =>
        CarrierAnalysis.TryGetLinqSequenceCall(invocation,this.model,this.enumerableType,out call);
    // Query lowering and carrier optimization details.
    private InvocationExpressionSyntax? TryPushWhereThroughSelect(SequenceCallInfo sc,LambdaExpressionSyntax wl,InvocationExpressionSyntax originalFilter) {
        if(sc.Arguments.Count<1||sc.Arguments[0].Expression is not LambdaExpressionSyntax sl) return null;
        if(!TryLiftPredicate(wl,sl,out var lb,out var refs)||!EvaluationEffectAnalysis.CanFilterBeforeProjection(wl,sl,this.model)) return null;
        var sp = GetLambdaParameterNames(sl);
        if(sp.Count!=1||refs.Count>1) return null;
        if(refs.Count==1&&!refs.Contains(sp[0])) return null;
        return RebuildCall(sc,MoveFilter(originalFilter,sc.Source,RecreateLambda(sl,lb)),sc.Arguments.Select(static a => a.Expression));
    }
    // Query lowering and carrier optimization details.
    private InvocationExpressionSyntax? TryPushWhereThroughSelectMany(SequenceCallInfo smc,LambdaExpressionSyntax wl,InvocationExpressionSyntax originalFilter) {
        if(smc.Arguments.Count<2
            ||smc.Arguments[0].Expression is not LambdaExpressionSyntax cs
            ||smc.Arguments[1].Expression is not LambdaExpressionSyntax rs) return null;
        if(!TryLiftPredicate(wl,rs,out var lb,out var refs)) return null;
        var rp = GetLambdaParameterNames(rs);
        if(rp.Count!=2) return null;
        if(refs.Count==0||refs.SetEquals(new[] { rp[0] })) {
            // 外側の要素を先に落とすと、内側の列を作らず、組も作らない。
            if(!this.CanFilterEarly(GetLambdaParameterNames(wl)[0],wl.ExpressionBody!,rs,originalFilter)
                ||!TryGetLambdaBody(cs,out var skipped)||!EvaluationEffectAnalysis.CanSkipEnumeration(skipped,this.model)) return null;
            return RebuildCall(smc,MoveFilter(originalFilter,smc.Source,RecreateLambdaWithParameter(rp[0],lb)),smc.Arguments.Select(static a => a.Expression));
        }
        if(!refs.SetEquals(new[] { rp[1] })||!TryGetLambdaBody(cs,out var cb)
            ||!EvaluationEffectAnalysis.CanFilterBeforeProjection(wl,rs,this.model)) return null;
        var ra = smc.Arguments.Select(static a => a.Expression).ToArray();
        ra[0]=RecreateLambda(cs,MoveFilter(originalFilter,cb,RecreateLambdaWithParameter(rp[1],lb)));
        return RebuildCall(smc,smc.Source,ra);
    }
    // Query lowering and carrier optimization details.
    // Query lowering and carrier optimization details.
    private InvocationExpressionSyntax? TryPushWhereThroughBinaryCarrier(SequenceCallInfo c,LambdaExpressionSyntax wl,int rsi,InvocationExpressionSyntax originalFilter) {
        if(c.Arguments.Count<=rsi||c.Arguments[rsi].Expression is not LambdaExpressionSyntax rs) return null;
        var rp = GetLambdaParameterNames(rs);
        if(rp.Count!=2) return null;
        var canPushInner = string.Equals(c.MethodName,"Join",StringComparison.Ordinal);
        // 片側の要素を先に落とすと、落とした要素のキーを計算せず、内側の列を数えないこともある。
        if(!EvaluationEffectAnalysis.CanSkipEnumeration(c.Arguments[0].Expression,this.model)
            ||!EvaluationEffectAnalysis.CanSkip(c.Arguments[1].Expression,this.model)
            ||!EvaluationEffectAnalysis.CanSkip(c.Arguments[2].Expression,this.model)) return null;
        if(!TryLiftPredicate(wl,rs,out var lb,out var refs)) return this.TryPushConjunctsThroughBinaryCarrier(c,wl,rs,canPushInner,originalFilter);
        if(!this.CanFilterEarly(GetLambdaParameterNames(wl)[0],wl.ExpressionBody!,rs,originalFilter)) return this.TryPushConjunctsThroughBinaryCarrier(c,wl,rs,canPushInner,originalFilter);
        if(refs.Count==0||refs.SetEquals(new[] { rp[0] }))
            return RebuildCall(c,MoveFilter(originalFilter,c.Source,RecreateLambdaWithParameter(rp[0],lb)),c.Arguments.Select(static a => a.Expression));
        if(canPushInner&&refs.SetEquals(new[] { rp[1] })) {
            var ra = c.Arguments.Select(static a => a.Expression).ToArray();
            ra[0]=MoveFilter(originalFilter,ra[0],RecreateLambdaWithParameter(rp[1],lb));
            return RebuildCall(c,c.Source,ra);
        }
        return this.TryPushConjunctsThroughBinaryCarrier(c,wl,rs,canPushInner,originalFilter);
    }
    /// <summary>
    // Query lowering and carrier optimization details.
    // Query lowering and carrier optimization details.
    // Query lowering and carrier optimization details.
    /// </summary>
    private InvocationExpressionSyntax? TryPushConjunctsThroughBinaryCarrier(SequenceCallInfo c,LambdaExpressionSyntax wl,LambdaExpressionSyntax rs,bool canPushInner,InvocationExpressionSyntax originalFilter) {
        var rp = GetLambdaParameterNames(rs);
        if(!TryGetLambdaBody(wl,out var pb)||!TryGetLambdaBody(rs,out var rb)) return null;
        if(EvaluationMarkAnalysis.ContainsNoHoist(pb,null)||EvaluationMarkAnalysis.ContainsNoHoist(rb,null)) return null;
        var parts = new List<ExpressionSyntax>();
        CollectConjuncts(pb,parts);
        if(parts.Count<2) return null;
        var outerParts = new List<ExpressionSyntax>();
        var innerParts = new List<ExpressionSyntax>();
        var restParts = new List<ExpressionSyntax>();
        // 残した条件が例外を出したり何かを書き換えたりするなら、後ろの条件を先に評価してはならない。
        var blocked = false;
        foreach(var part in parts) {
            if(blocked) {
                restParts.Add(part);
            } else if(!TryLiftPredicate(RecreateLambda(wl,part),rs,out var lb,out var refs)||!this.CanFilterEarly(GetLambdaParameterNames(wl)[0],part,rs,originalFilter)) {
                restParts.Add(part);
                blocked=!EvaluationEffectAnalysis.CanSkip(part,this.model);
            } else if(refs.Count==0||refs.SetEquals(new[] { rp[0] })) {
                outerParts.Add(lb);
            } else if(canPushInner&&refs.SetEquals(new[] { rp[1] })) {
                innerParts.Add(lb);
            } else {
                restParts.Add(part);
                blocked=!EvaluationEffectAnalysis.CanSkip(part,this.model);
            }
        }
        if(outerParts.Count==0&&innerParts.Count==0) return null;
        var ra = c.Arguments.Select(static a => a.Expression).ToArray();
        var source = c.Source;
        if(outerParts.Count>0) {
            source=MoveFilter(originalFilter,source,RecreateLambdaWithParameter(rp[0],CombineConjuncts(outerParts)));
        }
        if(innerParts.Count>0) {
            ra[0]=MoveFilter(originalFilter,ra[0],RecreateLambdaWithParameter(rp[1],CombineConjuncts(innerParts)));
        }
        var joined = RebuildCall(c,source,ra);
        if(restParts.Count==0) return joined;
        return CreateSequenceCall(joined,"Where",RecreateLambda(wl,CombineConjuncts(restParts)));
    }
    // Query lowering and carrier optimization details.
    private static InvocationExpressionSyntax MoveFilter(InvocationExpressionSyntax originalFilter,ExpressionSyntax source,LambdaExpressionSyntax predicate) =>
        OptimizationStageGraphs.MarkMoved(CreateSequenceCall(source,"Where",predicate),originalFilter);
    // Query lowering and carrier optimization details.
    private static InvocationExpressionSyntax TryPushWhereThroughBothSources(SequenceCallInfo c,LambdaExpressionSyntax wl,InvocationExpressionSyntax originalFilter) {
        if(c.Arguments.Count==0) return c.Invocation;
        var ra = c.Arguments.Select(static a => a.Expression).ToArray();
        ra[0]=MoveFilter(originalFilter,ra[0],wl);
        return RebuildCall(c,MoveFilter(originalFilter,c.Source,wl),ra);
    }
    private bool CanFilterEarly(string parameterName,ExpressionSyntax predicate,LambdaExpressionSyntax rs,InvocationExpressionSyntax originalFilter) =>
        EvaluationEffectAnalysis.CanFilterBeforeCombination(predicate,parameterName,rs,originalFilter,this.model,this.enumerableType);
    // 比較器を渡していないときの引数の数。
    private static int RequiredArgumentCount(string methodName) {
        if(methodName=="Distinct") {
            return 0;
        } else {
            return 1;
        }
    }
    // 等しい要素が、どの述語でも同じ結果になる型。等しさを自分で決めた型では、どれが残るかで結果が変わる。
    // carrier から predicate を持ち上げるコア。carrier の逆解析は CarrierAnalysis と共有する。
    // 述語プッシュダウンは carrier メンバを IsLiftableLeaf に限る LeafOnly 方針で使う。
    private bool TryLiftPredicate(LambdaExpressionSyntax pl,LambdaExpressionSyntax sl,out ExpressionSyntax lb,out HashSet<string> refs) =>
        TryLift(pl,sl,this.model,LiftPolicy.LeafOnly,out lb,out refs);
    private static InvocationExpressionSyntax RebuildCall(SequenceCallInfo c,ExpressionSyntax src,IEnumerable<ExpressionSyntax> args) => CreateSequenceCall(src,c.MethodName,args);
}
