using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

internal sealed class InlinedScalarFunc(Fragment scalarFragment):LambdaFunc {
    public Fragment ScalarFragment => scalarFragment;
    public string[] OuterParameterNames { get; init; } =Array.Empty<string>();
    // ラムダの本体の式の中で宣言し(パターンの変数・out var)、入れ子の LINQ が読む変数。
    // BodyName は本体の式の中での名前(ほかのラムダの同じ名前と重ならないように付け替えることがある)。
    public (string Name,string TypeName,string BodyName)[] BodyLocals { get; init; } =Array.Empty<(string Name,string TypeName,string BodyName)>();
    public string BodyExpression { get; init; } = string.Empty;
    internal sealed record ProjectedAny(PlanSourceLocation Condition,PlanSourceLocation WhenTrue,PlanSourceLocation WhenFalse);
    internal ProjectedAny? AnyBranches { get; init; }
    internal string AnyMarker(string part)=>FormattableString.Invariant(
        $"{PlanSourceLocation.PipelineStageMarkerPrefix}projection-any:{scalarFragment.FragmentIndex}:{part}");
    public string ScalarExpression { get; init; } = string.Empty;
    public string ScalarReturnTypeName { get; init; } = string.Empty;
    public string ScalarStaticMethods { get; init; } = string.Empty;

    public override string SupportingMemberSources {
        get {
            if(scalarFragment is Scalar scalar){
                return Fragment.JoinStaticMethods(this.ScalarStaticMethods,scalar.InlineSupportingMembers);
            }
            return Fragment.JoinStaticMethods(this.ScalarStaticMethods,scalarFragment.GetEnumeratorStruct);
        }
        set { }
    }

    private string? TryRenderInlineScalarStatement(string targetVar,string targetType,int number,params string[] arguments) {
        string? statement = null;
        if(scalarFragment is Scalar scalar) {
            statement=scalar.RenderInlineComputation(targetVar,targetType);
        }
        if(string.IsNullOrWhiteSpace(statement)&&scalarFragment is DirectExecutionFragment directExec) {
            statement=directExec.GetDirectExecutionStatement(targetVar,targetType);
        } else {
        }
        if(!string.IsNullOrWhiteSpace(statement)) {
            return ReplaceParameterReferences(statement!,this.OuterParameterNames,arguments);
        } else {
            return null;
        }
    }

    public override string RenderInlineAssign(string destination,int number,params string[] arguments) {
        var enumeratorName = $"__scalar_{number}_{SanitizeLocalName(destination)}";
        if(!string.IsNullOrWhiteSpace(this.BodyExpression)
            &&!string.IsNullOrWhiteSpace(this.ScalarExpression)
            &&this.BodyExpression!=this.ScalarExpression) {
            return this.RenderCompositeAssign(destination,number,arguments);
        }

        // RenderInlineComputation は出力先の変数を自分で宣言する。destination は呼び出し側が宣言済みなので、
        // 宣言し直すと同じスコープで二重定義になる。別名の変数へ計算させてから代入する。
        var directValueName = $"__scalarValue_{number}_{SanitizeLocalName(destination)}";
        if(this.TryRenderInlineScalarStatement(directValueName,this.ReturnTypeName,number,arguments) is { } directScalar) {
            // 一回のscalar計算のlocalとusing寿命をcallerへ漏らさない。
            return $$"""
                {
                    {{directScalar}}
                    {{destination}}={{directValueName}};
                }
                """;
        }

        var enumeratorExpression = this.RenderScalarEnumeratorExpression(arguments);
        var tempName = $"__scalarTmp_{number}";
        return $$"""
            using(var {{enumeratorName}}={{enumeratorExpression}}){
                {{enumeratorName}}.TryGetNext(out var {{tempName}});
                {{destination}}={{tempName}};
            }
            """;
    }

    // スカラーを式の前へ巻き上げると、条件分岐・短絡・左からの評価順が変わる。
    // 明示引数を取る static ローカル関数を元の式位置で呼び、closure の割当ても避ける。
    private string RenderCompositeAssign(string destination,int number,string[] arguments){
        var suffix=$"{number}_{SanitizeLocalName(destination)}";
        var function=$"__scalarCompute_{suffix}";
        var result=$"__scalarResult_{suffix}";
        var aliases=this.OuterParameterNames.Select((_,index)=>$"__scalarInput_{suffix}_{index}").ToArray();
        var parameters=aliases.Select((name,index)=>$"{this.ParameterTypeNames[index]} {name}").ToList();
        var calls=this.OuterParameterNames.ToList();
        var scalarType=this.ScalarReturnTypeName;
        var computation=this.TryRenderInlineScalarStatement(result,scalarType,number,aliases);
        if(computation is null){
            var enumerator=$"__scalarEnumerator_{suffix}";
            computation=$"{scalarType} {result}=default!;\nusing(var {enumerator}={this.RenderScalarEnumeratorExpression(aliases)}){{{enumerator}.TryGetNext(out {result});}}";
        }
        var captures=new Dictionary<string,string>(StringComparer.Ordinal);
        // 本体の式の中で宣言した変数は、ローカル関数の宣言の位置ではまだ無い。元の式の位置で値を引数として渡す。
        var inputs=this.CapturedLocals.Select(static local=>(local.Name,local.TypeName,BodyName:local.Name)).Concat(this.BodyLocals).ToArray();
        for(var index=0;index<inputs.Length;index++){
            var capture=inputs[index];
            var alias=$"__scalarCapture_{suffix}_{index}";
            parameters.Add($"{capture.TypeName} {alias}");
            calls.Add(capture.BodyName);
            captures.Add(capture.Name.TrimStart('@'),alias);
        }
        if(captures.Count!=0){
            var rewritten=new CaptureAliases(captures).Visit(SyntaxFactory.ParseStatement("{\n"+computation+"\n}"))!.ToFullString();
            computation=rewritten.Substring(1,rewritten.Length-2);
        }
        var invocation=function+"("+string.Join(",",calls)+")";
        var body=GeneratedTextReferences.Replace(this.BodyExpression,System.Text.RegularExpressions.Regex.Escape(this.ScalarExpression),invocation);
        body=ReplaceParameterReferences(body,this.OuterParameterNames,arguments);
        if(this.AnyBranches is not null && SyntaxFactory.ParseExpression(body) is {ContainsDiagnostics:false} expression
            && StripParentheses(expression) is ConditionalExpressionSyntax conditional
            && StripParentheses(conditional.WhenTrue) is InvocationExpressionSyntax{Expression:IdentifierNameSyntax call}
            && call.Identifier.ValueText==function) {
            // 条件の評価位置を保ち、展開した枝と残った呼び出しにそれぞれ生成範囲を付ける。
            computation=Marked("true",computation);
            body=expression.ReplaceNode(conditional,conditional
                .WithCondition(MarkExpression("condition",conditional.Condition))
                .WithWhenFalse(MarkExpression("false",conditional.WhenFalse))).ToFullString();
        }
        return $$"""
            [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            static {{scalarType}} {{function}}({{string.Join(",",parameters)}}){
                {{computation}}
                return {{result}};
            }
            {{destination}}={{body}};
            """;

        string Marked(string part,string code){
            var marker=this.AnyMarker(part);
            return $"/*{marker}:begin*/{code}/*{marker}:end*/";
        }
        ExpressionSyntax MarkExpression(string part,ExpressionSyntax expression)=>
            SyntaxFactory.ParseExpression("("+Marked(part,expression.WithoutTrivia().ToFullString())+")").WithTriviaFrom(expression);
        static ExpressionSyntax StripParentheses(ExpressionSyntax expression){
            while(expression is ParenthesizedExpressionSyntax parentheses){expression=parentheses.Expression;}
            return expression;
        }
    }

    private sealed class CaptureAliases(IReadOnlyDictionary<string,string> captures):CSharpSyntaxRewriter{
        public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node)=>
            node.Modifiers.Any(SyntaxKind.StaticKeyword)?node:base.VisitLocalFunctionStatement(node);

        public override SyntaxNode? VisitMemberAccessExpression(MemberAccessExpressionSyntax node)=>
            node.Expression is ThisExpressionSyntax&&captures.TryGetValue(node.Name.Identifier.ValueText,out var alias)
                ?SyntaxFactory.IdentifierName(alias).WithTriviaFrom(node)
                :base.VisitMemberAccessExpression(node);

        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)=>
            node.Parent is not (NameColonSyntax or NameEqualsSyntax)&&
            (node.Parent is not MemberAccessExpressionSyntax access||access.Name!=node)&&
            captures.TryGetValue(node.Identifier.ValueText,out var alias)
                ?SyntaxFactory.IdentifierName(alias).WithTriviaFrom(node)
                :node;
    }

    public override string RenderInlineExpression(params string[] arguments) {
        if(!string.IsNullOrWhiteSpace(this.InlineBody)) {
            return this.RenderInlineExpressionCore(arguments);
        }

        throw new InvalidOperationException("LINQ scalar lambda must be rendered as statements.");
    }

    private string RenderScalarEnumeratorExpression(params string[] arguments) {
        var expression = scalarFragment.GetEnumeratorExpression;
        return ReplaceParameterReferences(expression,this.OuterParameterNames,arguments);
    }
}
