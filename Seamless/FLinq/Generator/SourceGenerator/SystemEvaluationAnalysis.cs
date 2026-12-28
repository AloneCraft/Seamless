using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Seamless.FLinq.Generator;

// Last や ElementAt のように位置で要素を選ぶ演算では、System.Linq は選ばない要素のラムダを呼ばないことがある。
// 呼ぶかどうかは、元の列の実行時の型と間の段の組み合わせで決まる。
//
//   例: a.Select(x=>x.Id*10+n++).Last()       System.Linq は最後の1件だけ Select のラムダを呼ぶ
//       a.Where(p).Select(x=>x.Id*10+n++).Skip(1).First()    飛ばす要素の Select も呼ぶ
//
// 手前のラムダが何かを書き換えるか例外を出しうるとき、呼ぶ要素が違うと結果が変わる。
// そのような問い合わせは、?. の続きにある問い合わせと同じく、元の System.Linq の呼び出しのまま残す。
internal static class SystemEvaluationAnalysis{
    private static readonly ConditionalWeakTable<InvocationExpressionSyntax,StrongBox<bool>> Results=new();
    private static readonly string[] OrderStages=["OrderBy","OrderByDescending","ThenBy","ThenByDescending","Order","OrderDescending"];

    private enum Root{Other,Array,List,Range}

    // 問い合わせの、ある段までの様子。
    private struct State{
        internal bool Hazard;
        internal bool Deferred;
        internal Root Root;
        internal EvaluationEffect Effect;
        // 元の列が取引の表か。
        internal bool Transaction;
        // Join の結果を、書き込みや例外がありうる Select で変えた後か。
        internal bool JoinProjected;
        // 直前の段が並べ替えか。
        internal bool Ordered;
        // 変数に入れた列を読んでいるか。読む側だけを展開しても、末尾だけを読むことはできない。
        internal bool Stored;
        // 全件を読み終えないと返せない段の結果より前に、先に返せる要素があるか。
        internal bool HasEarlierElements;
        // 位置で選ぶ段が、書き換わりうる値を読むラムダを後回しにするか。
        internal bool ReadsLater;
        // Select と AsEnumerable 以外の段の名前。
        internal HashSet<string> Stages;
    }

    /// <summary>元の System.Linq の呼び出しのまま残す問い合わせの中にある呼び出しか。</summary>
    internal static bool IsKept(InvocationExpressionSyntax invocation,SemanticModel model)=>
        invocation.AncestorsAndSelf().OfType<InvocationExpressionSyntax>().Any(query=>
            query.SyntaxTree==model.SyntaxTree&&IsKeptQuery(query,model,null));

    /// <summary>元のまま残す問い合わせの中にあるか、その問い合わせだけが読むクエリ式か。</summary>
    internal static bool IsKept(QueryExpressionSyntax query,SemanticModel model)=>
        query.Ancestors().OfType<InvocationExpressionSyntax>().Any(outer=>IsKeptQuery(outer,model,null))
        ||HasEffect(AnalyzeQuery(query,model,new(SymbolEqualityComparer.Default)).Effect)
            &&IsReadByKeptQuery(query,model,new(SymbolEqualityComparer.Default));

    private static bool IsKeptQuery(InvocationExpressionSyntax query,SemanticModel model,HashSet<ISymbol>? visited){
        if(visited is null&&Results.TryGetValue(query,out var known)){
            return known.Value;
        }else{
        }
        var result=false;
        if(TryGetCall(query,model,out _,out _,out _)){
            visited??=new(SymbolEqualityComparer.Default);
            var first=visited.Count==0;
            var state=Analyze(query,model,visited);
            result=state.Hazard||state.Deferred&&HasEffect(state.Effect)&&IsReadByKeptQuery(query,model,visited);
            if(first){
                Results.GetValue(query,_=>new(result));
            }else{
            }
        }else{
        }
        return result;
    }

    /// <summary>
    /// Where(述語).First() を First(述語) にまとめると、System.Linq が手前のラムダを呼ぶ要素が変わるか。
    /// 変わるときにまとめると、残す対象でない問い合わせが残す対象に変わってしまう。
    /// </summary>
    internal static bool ChangesWhenPredicateIsFused(ExpressionSyntax source,ExpressionSyntax predicate,SemanticModel model){
        var state=Analyze(source,model,new(SymbolEqualityComparer.Default));
        return HasEffect(state.Effect|DelegateEffect(predicate,model))
            &&(state.Ordered||state.Stages.Contains("Reverse")||state.Stages.Contains("GroupBy")||state.Stages.Contains("Query"));
    }

    private static bool HasEffect(EvaluationEffect effect)=>(effect&(EvaluationEffect.Writes|EvaluationEffect.Throws))!=0;

    // 変数へ入れて、その変数を読む問い合わせを元のまま残すとき、変数へ入れる側も残す。
    // 展開した列は System.Linq の列ではないので、後ろの Last が全件を読んでしまう。
    private static bool IsReadByKeptQuery(ExpressionSyntax query,SemanticModel model,HashSet<ISymbol> visited){
        SyntaxNode value=query;
        while(value.Parent is ParenthesizedExpressionSyntax or CastExpressionSyntax or PostfixUnaryExpressionSyntax){
            value=value.Parent;
        }
        var target=value.Parent switch{
            EqualsValueClauseSyntax{Parent:VariableDeclaratorSyntax declarator}=>model.GetDeclaredSymbol(declarator),
            AssignmentExpressionSyntax assignment when assignment.Right==value=>model.GetSymbolInfo(assignment.Left).Symbol,
            _=>null,
        };
        if(target is not ILocalSymbol local||!visited.Add(local)){
            return false;
        }else{
        }
        foreach(var reference in References(local,query)){
            // 変数を読む問い合わせの、いちばん外側の呼び出し。
            InvocationExpressionSyntax? outer=null;
            foreach(var ancestor in reference.Ancestors()){
                if(ancestor is LambdaExpressionSyntax or StatementSyntax){
                    break;
                }else if(ancestor is InvocationExpressionSyntax call&&TryGetCall(call,model,out _,out _,out _)){
                    outer=call;
                }else{
                }
            }
            if(outer is not null&&outer!=query){
                // 相手の側からも変数をたどれるように、この変数は調べ直してよいことにする。
                var next=new HashSet<ISymbol>(visited,SymbolEqualityComparer.Default);
                next.Remove(local);
                if(Analyze(outer,model,next) is var state&&(state.Hazard||state.Deferred&&IsReadByKeptQuery(outer,model,visited))){
                    return true;
                }else{
                }
            }else{
            }
        }
        return false;
    }

    private static IEnumerable<IdentifierNameSyntax> References(ILocalSymbol local,SyntaxNode position){
        var scope=position.Ancestors().LastOrDefault(static node=>node is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or PropertyDeclarationSyntax or GlobalStatementSyntax);
        if(scope is null){
            return [];
        }else{
            return scope.DescendantNodes().OfType<IdentifierNameSyntax>().Where(name=>name.Identifier.ValueText==local.Name);
        }
    }

    private static State Analyze(ExpressionSyntax expression,SemanticModel model,HashSet<ISymbol> visited){
        while(expression is ParenthesizedExpressionSyntax or CastExpressionSyntax or PostfixUnaryExpressionSyntax{RawKind:(int)SyntaxKind.SuppressNullableWarningExpression}){
            expression=expression switch{
                ParenthesizedExpressionSyntax parentheses=>parentheses.Expression,
                CastExpressionSyntax cast=>cast.Expression,
                _=>((PostfixUnaryExpressionSyntax)expression).Operand,
            };
        }
        if(expression is not InvocationExpressionSyntax invocation||!TryGetCall(invocation,model,out var method,out var source,out var arguments)){
            return AnalyzeRoot(expression,model,visited);
        }else{
        }
        var name=method.Name;
        var state=new State{Stages=new(StringComparer.Ordinal)};
        if(source is null){
            state.Root=Root.Range;
        }else{
            state=Analyze(source,model,visited);
        }
        foreach(var argument in arguments){
            if(model.GetTypeInfo(argument.Expression).ConvertedType?.TypeKind==TypeKind.Delegate){
                continue;
            }else if(IsDeferredType(model.GetTypeInfo(argument.Expression).Type)){
                var other=Analyze(argument.Expression,model,visited);
                state.Hazard|=other.Hazard;
                state.Effect|=other.Effect;
                state.HasEarlierElements|=IsBuffered(other);
            }else{
            }
        }
        if(state.JoinProjected&&name is "Skip" or "Take"){
            // System.Linq は Join の後の Select と Skip・Take を1つにして、選ばない要素の Select を呼ばないことがある。
            state.Transaction=false;
        }else{
        }
        var sameOrder=IsTransactionTerminalAlike(name,arguments,state,model);
        state.Hazard|=!sameOrder&&ReadsDifferentElements(name,arguments,state,model);
        if((state.Effect&EvaluationEffect.Reads)!=0){
            var writing=state;
            writing.Effect|=EvaluationEffect.Writes;
            state.ReadsLater|=!sameOrder&&ReadsDifferentElements(name,arguments,writing,model);
        }else{
        }
        foreach(var argument in arguments){
            var effect=DelegateEffect(argument.Expression,model);
            state.Hazard|=state.ReadsLater&&(effect&EvaluationEffect.Writes)!=0
                ||!sameOrder&&OrderStages.Contains(name)&&DependsOnOrder(state.Effect,effect);
            state.Effect|=effect;
            state.JoinProjected|=name=="Select"&&state.Stages.Contains("Join")&&HasEffect(effect);
        }
        state.JoinProjected&=!OrderStages.Contains(name);
        state.HasEarlierElements|=name=="Prepend"&&IsBuffered(state);
        if(name=="GroupBy"){
            state.Stages.Add(name);
        }else{
        }
        if(name=="Select"&&state.Stages.Contains("GroupBy")&&arguments.Count==1&&IsGroupKeySelector(arguments[0].Expression)){
            // GroupBy(キー).Select(g=>g.Key) は Distinct に置き換わり、取引の終端にならない。
            state.Transaction=false;
        }else{
        }
        state.Deferred=IsDeferredType(method.ReturnType);
        if(!state.Deferred){
            // ToArray・ToList などは、その場で全件を評価し終える。
            state=new State{Hazard=state.Hazard,Root=RootOf(method.ReturnType),Stages=new(StringComparer.Ordinal)};
        }else if(name is not ("Select" or "AsEnumerable" or "Cast")){
            if(name=="Where"&&!state.Stages.Add(name)){
                state.Stages.Add("SecondWhere");
            }else{
                state.Stages.Add(name);
            }
        }else{
        }
        if(name!="AsEnumerable"){
            state.Ordered=state.Deferred&&OrderStages.Contains(name);
        }else{
        }
        return state;
    }

    // クエリ式。呼び出しの並びへ書き換える前に調べるときは、段の細かい違いは見ない。
    private static State AnalyzeQuery(QueryExpressionSyntax query,SemanticModel model,HashSet<ISymbol> visited){
        var state=Analyze(query.FromClause.Expression,model,visited);
        state.Stages.Add("Query");
        state.Deferred=true;
        state.Ordered=query.Body.DescendantNodes().OfType<OrderByClauseSyntax>().Any();
        if(state.Ordered){
            state.Stages.Add("OrderBy");
        }else{
        }
        foreach(var part in query.Body.DescendantNodes(static node=>node is not ExpressionSyntax).OfType<ExpressionSyntax>()){
            if(part is IdentifierNameSyntax&&model.GetSymbolInfo(part).Symbol is IRangeVariableSymbol){
                // select x のように要素をそのまま渡すだけ。対応する操作が無い。
                continue;
            }else{
            }
            state.Effect|=EvaluationEffectAnalysis.EffectOf(part,model,crossElement:false);
        }
        if(query.Body.DescendantNodes().OfType<GroupClauseSyntax>().Any()){
            state.Stages.Add("GroupBy");
        }else{
        }
        return state;
    }

    private static State AnalyzeRoot(ExpressionSyntax expression,SemanticModel model,HashSet<ISymbol> visited){
        if(expression is QueryExpressionSyntax query){
            return AnalyzeQuery(query,model,visited);
        }else{
        }
        var type=model.GetTypeInfo(expression).Type;
        var state=new State{Root=RootOf(type),Stages=new(StringComparer.Ordinal),
            Transaction=IsTransactionTable(expression,model)};
        if(expression is IdentifierNameSyntax&&IsDeferredType(type)&&model.GetSymbolInfo(expression).Symbol is ILocalSymbol local&&visited.Add(local)){
            foreach(var value in AssignedValues(local,expression,model)){
                var assigned=Analyze(value,model,visited);
                state.Deferred=true;
                // 残した列をその場で終わる演算で読むときも、System.Linq どうしのやり取りにする。
                state.Hazard|=assigned.Hazard;
                state.Effect|=assigned.Effect;
                state.Root=assigned.Root;
                state.Stages.UnionWith(assigned.Stages);
                state.Ordered|=assigned.Ordered;
                state.Stored=true;
                state.Transaction|=assigned.Transaction;
                state.HasEarlierElements|=assigned.HasEarlierElements;
                state.ReadsLater|=assigned.ReadsLater;
            }
            visited.Remove(local);
        }else{
        }
        return state;
    }

    private static IEnumerable<ExpressionSyntax> AssignedValues(ILocalSymbol local,SyntaxNode position,SemanticModel model){
        foreach(var reference in local.DeclaringSyntaxReferences){
            if(reference.SyntaxTree==model.SyntaxTree&&reference.GetSyntax() is VariableDeclaratorSyntax{Initializer.Value:var value}){
                yield return value;
            }else{
            }
        }
        foreach(var reference in References(local,position)){
            if(reference.Parent is AssignmentExpressionSyntax assignment&&assignment.Left==reference){
                yield return assignment.Right;
            }else{
            }
        }
    }

    // この段までのラムダを、展開した形と System.Linq とで、違う要素に呼ぶことがあるか。
    // 許す組み合わせは、全組み合わせを System.Linq と比べて、同じ要素に呼ぶことを確かめたもの。
    private static bool ReadsDifferentElements(string name,IReadOnlyList<ArgumentSyntax> arguments,State state,SemanticModel model){
        if(name is "Last" or "LastOrDefault"&&arguments.Any(argument=>HasEffect(DelegateEffect(argument.Expression,model)))){
            // 述語つきの Last は、後ろから探すときと前から全件を見るときがある。
            return state.Stages.Count!=0||state.Root is not (Root.Array or Root.List);
        }else if(!HasEffect(state.Effect)){
            return false;
        }else{
        }
        var writes=(state.Effect&EvaluationEffect.Writes)!=0;
        var reversed=state.Stages.Contains("Reverse");
        var plain=state.Stages.Count==0;
        if(name=="Contains"&&(state.Stages.Overlaps(OrderStages)||state.Stages.Contains("Append"))){
            // 並べ替えた列の Contains は並べ替えず、Append した列の Contains は足した要素から調べる。
            return true;
        }else if(state.Ordered&&name is "First" or "FirstOrDefault" or "Last" or "LastOrDefault"&&HasPredicate(arguments,model)){
            // 並べ替えた列の述語つきの First・Last は、述語に合う要素のキーだけを評価する。
            return true;
        }else if(name is "First" or "FirstOrDefault"&&state.Stages.Contains("Skip")&&state.Stages.Contains("Where")){
            // 絞り込んだ列を飛ばした先頭は、飛ばす要素の射影を評価せずに選ばれることがある。
            return true;
        }else if(state.HasEarlierElements&&name is "First" or "FirstOrDefault" or "Contains" or "Any" or "Take" or "TakeWhile" or "SequenceEqual" or "All"){
            // 先に返せる要素で終わるとき、後ろの並べ替えなどは始まらない。
            return true;
        }else if(state.Stored&&(name is "Last" or "LastOrDefault" or "ElementAt" or "ElementAtOrDefault" or "Skip"||reversed&&name is "First" or "FirstOrDefault")){
            return true;
        }else{
        }
        switch(name){
            case "Last" or "LastOrDefault" when !HasPredicate(arguments,model):
                return writes||reversed||!IsReadFromEndAlike(state);
            case "First" or "FirstOrDefault" when reversed&&!HasPredicate(arguments,model):
                return writes||!IsReadFromEndAlike(state);
            case "ElementAt" or "ElementAtOrDefault":
                return writes||!plain||state.Root!=Root.Array||!IsInteger(arguments,model);
            case "TakeLast" when arguments.Count==1&&model.GetConstantValue(arguments[0].Expression) is{HasValue:true,Value:<=0}:
                // 1件も要らないときは、どちらも手前のラムダを呼ばない。
                return false;
            case "TakeLast" or "SkipLast":
                return true;
            case "Take" when !IsInteger(arguments,model):
                return true;
            case "Take" when state.Stages.Contains("Concat")||state.Stages.Contains("Append")||state.Stages.Contains("Prepend"):
                // 展開した形は、つないだ列の次の要素を1つ余分に評価してから止まることがある。
                return true;
            case "Skip":
                // 絞り込みだけの列は、どちらも飛ばす要素まで前から読む。ただし展開した形は、例外だけがありうる射影を飛ばす要素では評価しない。
                return state.Root==Root.Other&&plain||!plain&&(state.Effect&EvaluationEffect.Throws)!=0
                    ||state.Stages.Any(static stage=>stage is not ("Where" or "SecondWhere"));
            case "Reverse":
                // 1件だけの列を並べ替えるとき、キーを評価しないことがある。
                return state.Ordered||reversed||state.Root==Root.Range;
            case "First" or "FirstOrDefault" or "Single" or "SingleOrDefault" or "SequenceEqual" or "Contains" or "Any" or "Take":
                // GroupBy は、最初のまとまりを返す前に全件のキーを評価する。
                // Reverse は全件を読んでから返すが、展開した First(述語) は後ろから読み、見つかったところで止まる。
                // Reverse を2回重ねると、Contains は前から読んで途中で止まる。
                return state.Stages.Contains("GroupBy")||reversed&&name is "First" or "FirstOrDefault" or "Contains";
            default:
                return false;
        }
    }

    // 並べ替えは、手前の列を全件読み終えてからキーを評価する。展開した形は1つのループで両方を評価することがある。
    private static bool DependsOnOrder(EvaluationEffect source,EvaluationEffect key)=>
        source!=EvaluationEffect.None&&(key&EvaluationEffect.Writes)!=0
        ||key!=EvaluationEffect.None&&(source&EvaluationEffect.Writes)!=0
        ||(source&EvaluationEffect.Throws)!=0&&(key&EvaluationEffect.Throws)!=0;

    // 最初の要素を返す前に、手前の列を全件読み終える段があるか。
    private static bool IsBuffered(State state)=>
        state.Stages.Overlaps(OrderStages)||state.Stages.Contains("Reverse")||state.Stages.Contains("GroupBy");

    private static bool IsReadFromEndAlike(State state)=>
        state.Root!=Root.Range&&state.Stages.All(static stage=>stage is "Where" or "Reverse")
        ||state.Root==Root.Array&&state.Stages.All(static stage=>stage is "Skip" or "Reverse");

    private static bool HasPredicate(IReadOnlyList<ArgumentSyntax> arguments,SemanticModel model)=>
        arguments.Any(argument=>model.GetTypeInfo(argument.Expression).ConvertedType?.TypeKind==TypeKind.Delegate);

    private static bool IsInteger(IReadOnlyList<ArgumentSyntax> arguments,SemanticModel model)=>
        arguments.Count!=0&&model.GetTypeInfo(arguments[0].Expression).ConvertedType?.SpecialType==SpecialType.System_Int32;

    private static EvaluationEffect DelegateEffect(ExpressionSyntax argument,SemanticModel model){
        if(model.GetTypeInfo(argument).ConvertedType?.TypeKind!=TypeKind.Delegate){
            return EvaluationEffect.None;
        }else{
            return EvaluationEffectAnalysis.EffectOfDelegate(argument,model);
        }
    }

    // 取引の表の GroupBy・Join は、専用の展開が、ラムダを呼ぶ順序と回数を元の LINQ と同じに保つ。
    private static bool IsTransactionTerminalAlike(string name,IReadOnlyList<ArgumentSyntax> arguments,State state,SemanticModel model){
        if(!state.Transaction||!state.Stages.Contains("GroupBy")&&!state.Stages.Contains("Join")
            ||state.Stages.Any(static stage=>stage is not ("GroupBy" or "Join" or "Where" or "SecondWhere" or "Skip" or "Take")&&!OrderStages.Contains(stage))){
            return false;
        }else if(name is "Last" or "LastOrDefault"){
            return !HasPredicate(arguments,model);
        }else if(name=="Take"){
            return IsInteger(arguments,model);
        }else{
            return OrderStages.Contains(name)||name is "Skip" or "First" or "FirstOrDefault" or "Any";
        }
    }

    private static bool IsTransactionTable(ExpressionSyntax expression,SemanticModel model){
        while(expression is CastExpressionSyntax or ParenthesizedExpressionSyntax){
            if(expression is CastExpressionSyntax cast){
                expression=cast.Expression;
            }else{
                expression=((ParenthesizedExpressionSyntax)expression).Expression;
            }
        }
        return model.GetSymbolInfo(expression).Symbol is IPropertySymbol property&&FLinqIncrementalGenerator.IsTransactionEntryType(property.ContainingType);
    }

    private static bool IsGroupKeySelector(ExpressionSyntax selector)=>
        selector is SimpleLambdaExpressionSyntax{ExpressionBody:MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Key",Expression:IdentifierNameSyntax group}} lambda
        &&group.Identifier.ValueText==lambda.Parameter.Identifier.ValueText;

    private static Root RootOf(ITypeSymbol? type){
        if(type is IArrayTypeSymbol){
            return Root.Array;
        }else if(type is INamedTypeSymbol{Name:"List",ContainingNamespace:var space}&&space.ToDisplayString()=="System.Collections.Generic"){
            return Root.List;
        }else{
            return Root.Other;
        }
    }

    private static bool IsDeferredType(ITypeSymbol? type)=>type is INamedTypeSymbol{Name:"IEnumerable" or "IOrderedEnumerable",TypeArguments.Length:1};

    // 拡張メソッドの形と、Enumerable.Last(source) の形の両方を読む。
    private static bool TryGetCall(InvocationExpressionSyntax invocation,SemanticModel model,out IMethodSymbol method,out ExpressionSyntax? source,
        out IReadOnlyList<ArgumentSyntax> arguments){
        source=null;
        arguments=invocation.ArgumentList.Arguments;
        method=null!;
        if(model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol symbol
            ||(symbol.ReducedFrom??symbol).ContainingType is not{Name:"Enumerable",ContainingNamespace:var space}||space.ToDisplayString()!="System.Linq"){
            return false;
        }else{
        }
        method=symbol;
        if(symbol.ReducedFrom is not null){
            if(invocation.Expression is not MemberAccessExpressionSyntax access){
                return false;
            }else{
            }
            source=access.Expression;
        }else if(symbol.IsExtensionMethod&&arguments.Count!=0){
            source=arguments[0].Expression;
            arguments=arguments.Skip(1).ToArray();
        }else{
        }
        return true;
    }
}
