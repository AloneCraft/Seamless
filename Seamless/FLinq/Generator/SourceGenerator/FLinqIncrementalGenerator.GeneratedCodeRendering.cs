using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

public sealed partial class FLinqIncrementalGenerator {

    private static readonly CSharpParseOptions GeneratedExpressionParseOptions=new(LanguageVersion.Preview);

    /// <summary>
    /// source generator の生成コードを検証する。
    /// Fragment 構築中に積み上がる <c>staticMethods</c> を逐次マージするために使う。
    /// </summary>
    private static string 静的メソッドコード連結(string left,string right) {
        return string.Join("\n",new[] { left,right }.Where(static text => !string.IsNullOrWhiteSpace(text)));
    }
    private static string OpenGenericTypeName(INamedTypeSymbol namedType) {
        var definitionName = namedType.OriginalDefinition.ToDisplayString(完全修飾形式);
        var typeArgumentStart = definitionName.IndexOf("<",StringComparison.Ordinal);
        return typeArgumentStart<0 ? definitionName : definitionName.Substring(0,typeArgumentStart);
    }
    /// <summary>
    /// 変数宣言部（<c>T x = expr</c>）のテキストを生成する。
    /// <see cref="ローカル変数宣言生成"/> と同様だが、文末セミコロンを付けない点が異なる。
    /// <c>using (…)</c> や <c>for (…; …; …)</c> の初期化部で使う。
    /// </summary>
    private static string 変数宣言生成(
        VariableDeclarationSyntax declaration,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        List<string>? unsafeAccessorCollector = null,
        IReadOnlyDictionary<string,string>? replacementMap = null) {
        var variables = declaration.Variables.Select(variable => {
            if(variable.Initializer?.Value is null) {
                return variable.ToString();
            }
            return $"{variable.Identifier.ValueText}={RenderExpressionForGeneratedMethod(variable.Initializer.Value,semanticModel,containingType,unsafeAccessorCollector,replacementMap)}";
        });
        string typeName;
        if(declaration.Type is IdentifierNameSyntax { IsVar: true }) {
            typeName="var";
        } else {
            var typeSymbol = semanticModel.GetTypeInfo(declaration.Type).Type;
            typeName=typeSymbol is not null
                ? typeSymbol.ToDisplayString(完全修飾形式)
                : NormalizeExpressionText(declaration.Type.ToString());
        }
        return $"{typeName} {string.Join(", ",variables)}";
    }
    /// <summary>
    /// 文のテキストを <paramref name="replacementMap"/>（LINQ 式テキスト → 一時変数名）で置換し、
    /// <c>this.</c> を <c>@this.</c> に変換して返す。
    /// キーは長い順に置換することで部分一致による誤置換を防ぐ。
    /// </summary>
    private static string RenderStatementForGeneratedMethod(
        StatementSyntax statement,
        IReadOnlyDictionary<string,string>? replacementMap) {
        // replacementMap のキーは NormalizeExpressionText 済みなので text も正規化して照合する。
        var text = NormalizeExpressionText(statement.ToString());
        if(replacementMap is not null) {
            foreach(var pair in replacementMap.OrderByDescending(static pair => pair.Key.Length)) {
                text=text.Replace(pair.Key,pair.Value,StringComparison.Ordinal);
            }
        }
        return NormalizeGeneratedExpressionText(text);
    }
    private static string RenderStatementForGeneratedMethod(
        StatementSyntax statement,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        List<string>? unsafeAccessorCollector = null,
        IReadOnlyDictionary<string,string>? replacementMap = null) {
        var text = NormalizeGeneratedExpressionText(statement.ToString());
        var processedExpressions = new HashSet<string>(StringComparer.Ordinal);
        foreach(var expression in OutermostStatementExpressions(statement)
            .OrderByDescending(static expression => NormalizeGeneratedExpressionText(expression.ToString()).Length)) {
            if(!ReferenceEquals(expression.SyntaxTree,semanticModel.SyntaxTree)) {
                continue;
            }

            var expressionText = NormalizeGeneratedExpressionText(expression.ToString());
            if(!processedExpressions.Add(expressionText)) {
                continue;
            }

            var renderedExpression = RenderExpressionForGeneratedMethod(
                expression,
                semanticModel,
                containingType,
                unsafeAccessorCollector,
                replacementMap);
            text=ReplaceExpressionFragment(text,expressionText,renderedExpression);
        }

        if(replacementMap is not null) {
            foreach(var pair in replacementMap.OrderByDescending(static pair => pair.Key.Length)) {
                text=text.Replace(pair.Key,pair.Value,StringComparison.Ordinal);
            }
        }

        return NormalizeGeneratedExpressionText(text);
    }

    private static IEnumerable<ExpressionSyntax> OutermostStatementExpressions(StatementSyntax statement) {
        foreach(var expression in statement.DescendantNodes().OfType<ExpressionSyntax>()) {
            if(expression is LambdaExpressionSyntax or AnonymousMethodExpressionSyntax
                ||IsInsideNestedFunction(expression,statement)
                ||HasExpressionAncestorBefore(expression,statement)) {
                continue;
            }

            yield return expression;
        }
    }

    private static bool HasExpressionAncestorBefore(SyntaxNode node,SyntaxNode root) {
        for(var current = node.Parent;current is not null&&!ReferenceEquals(current,root);current=current.Parent) {
            if(current is ExpressionSyntax) {
                return true;
            }
        }

        return false;
    }

    private static bool IsInsideNestedFunction(SyntaxNode node,SyntaxNode root) {
        for(var current = node.Parent;current is not null&&!ReferenceEquals(current,root);current=current.Parent) {
            if(current is LambdaExpressionSyntax or AnonymousMethodExpressionSyntax or LocalFunctionStatementSyntax) {
                return true;
            }
        }

        return false;
    }
    /// <summary>Fragment 識別番号をメソッドごとに 0 からリセットする。</summary>
    private static int フラグメント番号初期値取得() => 0;

    /// <summary>
    /// <c>Struct0</c>, <c>Struct1</c> のような補助型をメソッド単位の補助クラス
    /// <c>{methodName}_補助0_Struct0</c> 等にリネームし、クラス直下での名前衝突を回避する。
    /// <br/>アルゴリズム:
    /// <list type="number">
    ///   <item><description>補助メソッド群が空なら何もしない。</description></item>
    /// source generator の生成コードを検証する。
    ///   <item><description><see cref="補助Struct関数へAggressiveInlining付与"/> で <c>Compute</c>/<c>Build</c> メソッドに <c>AggressiveInlining</c> を付与する。</description></item>
    /// </list>
    /// </summary>
    private static void 補助メンバーをメソッド専用クラスへ退避(string methodName,ref string staticMethods,ref string body) {
        if(string.IsNullOrWhiteSpace(staticMethods)) {
            return;
        }
        staticMethods=重複メンバー宣言を除去(staticMethods);
        var prefix = $"{SanitizeIdentifier(methodName)}_補助0_";
        const string pattern = @"\bStruct(?<番号>\d+)(?<接尾辞>_[A-Za-z_][A-Za-z0-9_]*)?\b";
        var structName = new System.Text.RegularExpressions.Regex(pattern,System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        string Qualify(System.Text.RegularExpressions.Match match) => prefix+match.Value;
        staticMethods=GeneratedTextReferences.Replace(staticMethods,structName,Qualify);
        body=GeneratedTextReferences.Replace(body,structName,Qualify);
        staticMethods=補助Struct関数へAggressiveInlining付与(staticMethods);
        staticMethods=重複メンバー宣言を除去(staticMethods);
    }

    /// <summary>
    /// 静的メソッド・補助構造体群から、同一型名・同一シグネチャの重複宣言を除去する。
    /// </summary>
    private static string 重複メンバー宣言を除去(string source) {
        if(string.IsNullOrWhiteSpace(source)) {
            return source;
        }
        var wrapped = "class __DeduplicationWrapper {\n"+source+"\n}";
        var tree = CSharpSyntaxTree.ParseText(wrapped);
        var root = tree.GetRoot();
        if(root is not CompilationUnitSyntax cu||cu.Members.Count==0||cu.Members[0] is not ClassDeclarationSyntax cls) {
            return source;
        }

        var uniqueKeys = new HashSet<string>(StringComparer.Ordinal);
        var resultBuilder = new StringBuilder(source.Length);

        foreach(var member in cls.Members) {
            string key;
            if(member is StructDeclarationSyntax s) {
                var paramCount = 0;
                if(s.TypeParameterList is not null) {
                    paramCount=s.TypeParameterList.Parameters.Count;
                }
                key=$"struct:{s.Identifier.ValueText}`{paramCount}";
            } else if(member is RecordDeclarationSyntax r) {
                var paramCount = 0;
                if(r.TypeParameterList is not null) {
                    paramCount=r.TypeParameterList.Parameters.Count;
                }
                key=$"record:{r.Identifier.ValueText}`{paramCount}";
            } else if(member is MethodDeclarationSyntax m) {
                var paramTypes = new List<string>();
                foreach(var p in m.ParameterList.Parameters) {
                    if(p.Type is not null) {
                        paramTypes.Add(p.Type.ToString());
                    } else {
                        paramTypes.Add(string.Empty);
                    }
                }
                var typeParamCount = 0;
                if(m.TypeParameterList is not null) {
                    typeParamCount=m.TypeParameterList.Parameters.Count;
                }
                key=$"method:{m.Identifier.ValueText}`{typeParamCount}({string.Join(",",paramTypes)})";
            } else {
                key=member.ToString();
            }

            if(uniqueKeys.Add(key)) {
                resultBuilder.AppendLine(member.ToFullString().Trim());
            }
        }

        return resultBuilder.ToString().Trim();
    }
    /// <summary>
    /// 生成済み補助コード内の <c>private static … Compute(…)</c> / <c>private static … Build(…)</c>
    /// メソッドに <c>[MethodImpl(AggressiveInlining)]</c> 属性が付いていなければ挿入する。
    /// 正規表現で前行を確認し、既に属性がある場合は重複を避ける。
    /// </summary>
    private static string 補助Struct関数へAggressiveInlining付与(string source) {
        const string attribute = "[global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]";
        return System.Text.RegularExpressions.Regex.Replace(
            source,
            @"(?m)^(?<indent>\s*)private static (?<declaration>.+\b(?:Compute|Build)\s*\()",
            match => {
                var index = match.Index;
                var previousLineEnd = index>1 ? source.LastIndexOf('\n',index-2) : -1;
                var previousLine = source.Substring(previousLineEnd+1,index-(previousLineEnd+1)).Trim();
                if(previousLine==attribute) {
                    return match.Value;
                }
                return $"{match.Groups["indent"].Value}{attribute}\n{match.Value}";
            },
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    }
    // source generator の生成コードを検証する。
    // 生成コードの変数名がユーザーコードと衝突しないようにするための前処理。
    // ラムダ/匿名メソッドの内部はラムダスコープであるため再帰を止め収集しない。
    // (メソッド全体の範囲とブロックの範囲の2種類の識別子は GeneratedNames.CollectUserIdentifiers が集める。)

    /// <summary>自然な名前を割り当てる。空いていればそのまま、使用済みなら 2・3… を足す(<see cref="GeneratedNames.Allocate"/>)。</summary>
    private static string AllocateName(HashSet<string> usedNames,string preferred) => (GeneratedNames.Current??new GeneratedNames(usedNames,usedNames)).Allocate(preferred);

    /// <summary>LINQ 呼び出しの結果を受ける変数の名前。終端の名前から決める(ToArray なら arrayResult、Count なら countResult、不明なら linqResult)。</summary>
    private static string ResultNameFor(InvocationExpressionSyntax linqInvocation) {
        var method = linqInvocation.Expression switch {
            MemberAccessExpressionSyntax memberAccess => memberAccess.Name.Identifier.ValueText,
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            _ => string.Empty,
        };
        // 結果の変数は <名前>Result(arrayResult・sumResult など)にする。Sum の展開の中の sum のように、
        // テンプレートが固定の名前で宣言するローカルと衝突しにくくするため。
        return method switch {
            "ToArray" => "arrayResult",
            "ToList" => "listResult",
            "ToHashSet" => "setResult",
            "ToDictionary" => "dictionaryResult",
            "ToLookup" => "lookupResult",
            "Count" or "LongCount" => "countResult",
            "Sum" => "sumResult",
            "Average" => "averageResult",
            "Min" or "MinBy" => "minResult",
            "Max" or "MaxBy" => "maxResult",
            "Any" => "anyResult",
            "All" => "allResult",
            "Contains" => "containsResult",
            "First" or "FirstOrDefault" => "firstResult",
            "Last" or "LastOrDefault" => "lastResult",
            "Single" or "SingleOrDefault" => "singleResult",
            "ElementAt" or "ElementAtOrDefault" => "elementResult",
            "Aggregate" => "aggregateResult",
            _ => "linqResult",
        };
    }
    /// <summary>
    /// ノード以下の識別子をすべて <paramref name="names"/> に収集する再帰ヘルパー。
    /// ラムダ／匿名メソッドに入ったら再帰を止める（別スコープなので生成変数の衝突に使わない）。
    /// source generator の生成コードを検証する。
    /// </summary>
    private static void CollectMethodScopeIdentifiers(SyntaxNode node,HashSet<string> names) {
        // ラムダ/匿名メソッドは別スコープなので子孫まで降りない
        if(node is LambdaExpressionSyntax or AnonymousMethodExpressionSyntax) return;
        switch(node) {
            case VariableDeclaratorSyntax v:
                names.Add(v.Identifier.ValueText); break;
            case ForEachStatementSyntax fe:
                names.Add(fe.Identifier.ValueText); break;
            case CatchDeclarationSyntax cd when cd.Identifier.ValueText is { Length:>0 } cid:
                names.Add(cid); break;
            case SingleVariableDesignationSyntax svd:
                names.Add(svd.Identifier.ValueText); break;
        }
        foreach(var child in node.ChildNodes())
            CollectMethodScopeIdentifiers(child,names);
    }

    /// <summary>
    /// 文字列を C# 識別子として使えるようにサニタイズする。
    /// 非英数字を <c>_</c> に置換し、先頭が識別子開始文字でない場合は先頭に <c>_</c> を挿入する。
    /// 空または空白のみの場合は <c>"Aggregate"</c> にフォールバックする。
    /// </summary>
    private static string SanitizeIdentifier(string value) {
        if(string.IsNullOrWhiteSpace(value)) {
            return "Aggregate";
        }

        var builder = new StringBuilder(value.Length);
        foreach(var c in value) {
            //不正な文字列は_に置換する
            builder.Append(char.IsLetterOrDigit(c) ? c : '_');
        }

        if(builder.Length==0||!SyntaxFacts.IsIdentifierStartCharacter(builder[0])) {
            builder.Insert(0,'_');
        }

        return builder.ToString();
    }

    /// <summary>
    /// <paramref name="value"/> の各行先頭に <paramref name="indent"/> を付けて
    /// <paramref name="builder"/> に追記する。空行はインデントなしで出力する。
    /// source generator の生成コードを検証する。
    /// </summary>
    private static void インデント付き追記(StringBuilder builder,string value,string indent) {
        if(GeneratedTextFormatting.TryIndentPreservingTokens(value,indent,out var preserved)) {
            builder.AppendLine(preserved);
            return;
        }
        foreach(var line in value.Replace("\r\n","\n").Split('\n')) {
            if(line.Length==0) {
                builder.AppendLine();
                continue;
            }

            builder.Append(indent);
            builder.AppendLine(line);
        }
    }

    /// <summary>前後だけをトリミングする。literal値とcomment境界の改行をkey/本文の両方で保つ。</summary>
    private static string NormalizeExpressionText(string value) {
        return value.Trim();
    }

    /// <summary>
    /// <see cref="NormalizeExpressionText"/> に加え、実際のthis tokenだけを@thisへ変換する。
    /// 生成コードへ埋め込む式テキストの標準化に使う。
    /// </summary>
    private static string NormalizeGeneratedExpressionText(string value){
        var text=NormalizeExpressionText(value);
        if(text.IndexOf("this",StringComparison.Ordinal)<0&&text.IndexOf("$",StringComparison.Ordinal)<0){return text;}
        var builder=new StringBuilder(text.Length);
        foreach(var token in SyntaxFactory.ParseTokens(text,options:GeneratedExpressionParseOptions)){
            if(token.IsKind(SyntaxKind.ThisKeyword)){
                builder.Append(token.LeadingTrivia.ToFullString()).Append("@this").Append(token.TrailingTrivia.ToFullString());
            }else if(token.IsKind(SyntaxKind.InterpolatedStringToken)){
                // lexerでは補間全体が1token。text/formatを保ち、parserでhole内のthisだけを見る。
                var expression=SyntaxFactory.ParseExpression(token.Text,options:GeneratedExpressionParseOptions);
                var rewritten=new GeneratedThisExpressionRewriter().Visit(expression)!;
                builder.Append(token.LeadingTrivia.ToFullString()).Append(rewritten.ToFullString()).Append(token.TrailingTrivia.ToFullString());
            }else{
                builder.Append(token.ToFullString());
            }
        }
        return builder.ToString();
    }

    /// <summary>
    /// 補間文字列の穴の式を括弧で囲む。穴の中の名前を global:: で始まる名前へ書き換えると、括弧の外の : から後ろが書式として読まれるため。
    /// </summary>
    private static InterpolationSyntax ParenthesizeHole(InterpolationSyntax node){
        if(node.Expression is ParenthesizedExpressionSyntax or LiteralExpressionSyntax){
            return node;
        }else{
            return node.WithExpression(SyntaxFactory.ParenthesizedExpression(node.Expression.WithoutTrivia()).WithTriviaFrom(node.Expression));
        }
    }

    private sealed class GeneratedThisExpressionRewriter:CSharpSyntaxRewriter{
        public override SyntaxNode? VisitThisExpression(ThisExpressionSyntax node)=>SyntaxFactory.IdentifierName("@this").WithTriviaFrom(node);
        public override SyntaxNode? VisitInterpolation(InterpolationSyntax node)=>ParenthesizeHole((InterpolationSyntax)base.VisitInterpolation(node)!);
    }

    private static string RenderArgumentForGeneratedMethod(
        ArgumentSyntax argument,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        List<string>? unsafeAccessorCollector = null,
        IReadOnlyDictionary<string,string>? replacementMap = null) {
        var prefix = RefKind接頭辞取得(argument.RefKindKeyword.Kind());
        return $"{prefix}{RenderExpressionForGeneratedMethod(argument.Expression,semanticModel,containingType,unsafeAccessorCollector,replacementMap)}";
    }

    private static string RenderTypeArgumentList(IMethodSymbol method) {
        if(method.TypeArguments.Length==0) {
            return string.Empty;
        }

        return $"<{string.Join(", ",method.TypeArguments.Select(static type => type.ToDisplayString(完全修飾形式)))}>";
    }

    /// <summary>
    /// コンパイル時定数値を C# リテラルテキストに変換する。
    /// 浮動小数は <c>"R"</c> 書式でラウンドトリップ保証、文字列は逐語的文字列リテラル (<c>@"…"</c>) に変換する。
    /// </summary>
    internal static string RenderConstantValue(object? value){
        var text=RenderBareConstant(value);
        // x-C の C を -1 に置き換えると x--1 になる。負の値は括弧で囲む。
        if(text[0]=='-'){
            return "("+text+")";
        }else{
            return text;
        }
    }

    private static string RenderBareConstant(object? value) => value switch {
        null => "null",
        string text => "@\""+text.Replace("\"","\"\"",StringComparison.Ordinal)+"\"",
        char ch => "'"+ch.ToString().Replace("\\","\\\\",StringComparison.Ordinal).Replace("'","\\'",StringComparison.Ordinal)+"'",
        bool boolean => boolean ? "true" : "false",
        // NaN と無限大は数字のリテラルで書けない("NaNd" はコンパイルできない)。
        float single when float.IsNaN(single) => "float.NaN",
        float single when float.IsInfinity(single) => single>0 ? "float.PositiveInfinity" : "float.NegativeInfinity",
        double number when double.IsNaN(number) => "double.NaN",
        double number when double.IsInfinity(number) => number>0 ? "double.PositiveInfinity" : "double.NegativeInfinity",
        // 0 の符号は、文字列にすると消える環境と型(decimal)がある。
        float single when single==0&&1/single<0 => "-0f",
        double number when number==0&&1/number<0 => "-0d",
        decimal number when number==0&&decimal.GetBits(number)[3]<0 => "-"+decimal.Negate(number).ToString(System.Globalization.CultureInfo.InvariantCulture)+"m",
        float single => single.ToString("R",System.Globalization.CultureInfo.InvariantCulture)+"f",
        double number => number.ToString("R",System.Globalization.CultureInfo.InvariantCulture)+"d",
        decimal number => number.ToString(System.Globalization.CultureInfo.InvariantCulture)+"m",
        long number => number.ToString(System.Globalization.CultureInfo.InvariantCulture)+"L",
        ulong number => number.ToString(System.Globalization.CultureInfo.InvariantCulture)+"UL",
        uint number => number.ToString(System.Globalization.CultureInfo.InvariantCulture)+"U",
        _ => Convert.ToString(value,System.Globalization.CultureInfo.InvariantCulture)??"default!",
    };

    /// <summary>
    /// 保存先の集合を引くキーを描画する。定数は、保存先の入口がそろえた後の形で書く(<c>1.00m</c> は <c>1m</c>)。
    /// 定数でない式と、もうそろっている定数は、<paramref name="rendered"/> のまま返す。
    /// 保存先と静的に分かる入力だけを対象にする。<c>IEnumerable&lt;T&gt;</c> の実体は、桁まで比べる比較子を持つ集合かもしれず、キーを変えると結果が変わる。
    /// </summary>
    private static string RenderStoredSetKey(Enumerable source,ExpressionSyntax expression,SemanticModel semanticModel,string rendered){
        var root=source;
        if(source is PipelineEnumerable pipeline&&pipeline.Stages.All(static stage=>stage.Kind==PipelineStageKind.AsEnumerable)){
            root=pipeline.Source;
        }else{
        }
        if(root is not ProviderNativeRootBase native||native.NativeContainsExpression(rendered) is null){
            return rendered;
        }else{
        }
        // 利用者が定義した変換は、1.00m と 1m を別の値にすることがある。数値どうしと Nullable への変換だけを通す。
        var keyType=semanticModel.GetTypeInfo(expression).ConvertedType;
        if(keyType is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T} nullable){
            keyType=nullable.TypeArguments[0];
        }else{
        }
        if(keyType?.SpecialType is not (SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal)){
            return rendered;
        }else{
        }
        return NormalizedConstant(semanticModel.GetConstantValue(expression).Value)??rendered;
    }

    /// <summary>そろえた形がバイトの違う値になる定数だけ、そろえた形を返す。形は <c>ScalarNormalization</c> と同じ。</summary>
    internal static string? NormalizedConstant(object? value)=>value switch{
        // C# の double.NaN は符号の付いた NaN なので、そろえた形はビットで書く。
        float single when float.IsNaN(single)=>"global::System.BitConverter.Int32BitsToSingle(0x7fc00000)",
        double number when double.IsNaN(number)=>"global::System.BitConverter.Int64BitsToDouble(0x7ff8000000000000L)",
        float single when single==0&&1/single<0=>"0f",
        double number when number==0&&1/number<0=>"0d",
        decimal number=>NormalizedDecimal(number),
        _=>null,
    };

    private static string? NormalizedDecimal(decimal value){
        // 要素3は桁数と符号。どちらも無い値は、もうそろっている。
        if(decimal.GetBits(value)[3]==0){
            return null;
        }else{
        }
        if(value==0){
            return "0m";
        }else{
        }
        var text=value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if(text.IndexOf('.')<0||text[text.Length-1]!='0'){
            return null;
        }else{
        }
        return text.TrimEnd('0').TrimEnd('.')+"m";
    }

    private static string RenderParameterDefault(IParameterSymbol parameter){
        var type=parameter.Type.ToDisplayString(完全修飾形式);
        // RoslynはCancellationToken等のdefault(struct)もnullで表す。型情報を失ってnullを渡さない。
        if(parameter.ExplicitDefaultValue is null){return "default("+type+")";}
        var literal=RenderConstantValue(parameter.ExplicitDefaultValue);
        if(parameter.Type.TypeKind==TypeKind.Enum){return "("+type+")("+literal+")";}
        return literal;
    }

    /// <summary>
    /// <paramref name="type"/> 自身、またはその基底クラスチェーン上に <paramref name="target"/> が存在するかを判定する。
    /// 基底クラスで宣言された static const フィールドの参照をインライン展開するために使用する。
    /// </summary>
    private static bool IsSameOrBaseType(INamedTypeSymbol type,INamedTypeSymbol target) {
        for(var t = type;t is not null;t=t.BaseType) {
            if(SymbolEqualityComparer.Default.Equals(t,target)) return true;
        }
        return false;
    }

    private static string RefKind接頭辞取得(SyntaxKind syntaxKind) => syntaxKind switch {
        SyntaxKind.RefKeyword => "ref ",
        SyntaxKind.OutKeyword => "out ",
        SyntaxKind.InKeyword => "in ",
        _ => string.Empty,
    };

    /// <summary>
    /// 式の構文ノードを生成コードとして出力可能なテキストに変換する。
    /// <br/>アルゴリズム（ノード種別ごとの処理を 1 回の <c>DescendantNodesAndSelf()</c> 走査でまとめて行う）:
    /// <list type="number">
    ///   <item><description>テキストを <see cref="NormalizeGeneratedExpressionText"/> で正規化し、<paramref name="replacementMap"/> で LINQ 一時変数に置換する（長いキーを先に処理して部分一致誤置換を防ぐ）。</description></item>
    ///   <item><description><b>呼び出し式</b>: <c>nameof(…)</c> は評価済み文字列リテラルに変換。
    ///     非拡張メソッドは <see cref="TryRenderOrdinaryMethodInvocationExpression"/> でインライン化または UnsafeAccessor 化。
    ///     非 System.Linq 拡張メソッドは <see cref="TryRenderExtensionMethodInvocationExpression"/> でインライン化。
    ///     失敗した場合は <see cref="RenderInlineFailureInvocationExpression"/> で例外式に置換し、置き換えを記録する(書き出すときに診断にする)。</description></item>
    ///   <item><description><b>識別子</b>: 非 public 静的フィールドはコンスタントなら値展開し、それ以外は UnsafeAccessor 経由の参照に変換する。</description></item>
    ///   <item><description><b>メンバーアクセス（メソッドグループ）</b>: 非 public メソッドへのデリゲート参照を UnsafeAccessor ラムダに変換する。</description></item>
    ///   <item><description><b>オブジェクト生成</b>: 型名を完全修飾名に置換して生成 namespace での参照エラーを防ぐ。</description></item>
    ///   <item><description><b>メンバーアクセス（フィールド）</b>: 非 public フィールドを UnsafeAccessor 経由の参照に変換する。</description></item>
    ///   <item><description><b>メンバーアクセス（プロパティ）</b>: 非 public インスタンスプロパティの getter を <c>get_X</c> UnsafeAccessor 呼び出しに変換する。</description></item>
    ///   <item><description><b>パラメータ型</b>: ネストしたラムダのパラメータ型名を完全修飾名に置換する。</description></item>
    /// </list>
    /// </summary>
    private static string RenderExpressionForGeneratedMethod(
        ExpressionSyntax expression,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        List<string>? unsafeAccessorCollector = null,
        IReadOnlyDictionary<string,string>? replacementMap = null) {
        if(expression is ThisExpressionSyntax) {
            return "@this";
        }
        if(expression is BaseExpressionSyntax) {
            return "@this";
        }

        var text = NormalizeGeneratedExpressionText(expression.ToString());

        text=ApplyExpressionReplacementMap(text,replacementMap);

        // 仕様メモ:
        // - 拡張メソッド呼び出し（ReducedFrom != null, Enumerable以外）は本文を式へインライン化する。
        // - 普通メソッド呼び出し（非拡張）はインライン化しない。生成コードから呼べない非 public は UnsafeAccessor で元呼び出しを維持する。
        // - インライン化対象を元呼び出しへ黙って戻す経路は作らず、未対応は生成コード上の例外式にする。例外式は必ずコンパイル時の診断を伴う(ExpressionInlineFailures)。
        // 最適化: DescendantNodesAndSelf() を 1 回だけ実行し、すべてのノード種別を一括収集する。
        var allNodes = expression.DescendantNodesAndSelf().ToList();
        var allInvocations = new List<InvocationExpressionSyntax>(allNodes.Count);
        var allIdentifiers = new List<IdentifierNameSyntax>(allNodes.Count);
        var allMemberAccesses = new List<MemberAccessExpressionSyntax>(allNodes.Count);
        var allObjectCreations = new List<ObjectCreationExpressionSyntax>(allNodes.Count);
        var explicitTypes = new List<TypeSyntax>(allNodes.Count);
        foreach(var node in allNodes) {
            switch(node) {
                case InvocationExpressionSyntax inv: allInvocations.Add(inv); break;
                case IdentifierNameSyntax id: allIdentifiers.Add(id); break;
                case MemberAccessExpressionSyntax ma: allMemberAccesses.Add(ma); break;
                case ObjectCreationExpressionSyntax oc: allObjectCreations.Add(oc); break;
                case ParameterSyntax {Type:not null} param: explicitTypes.Add(param.Type); break;
                case CastExpressionSyntax cast: explicitTypes.Add(cast.Type); break;
            }
        }

        var processedInvocations = new HashSet<InvocationExpressionSyntax>(InvocationSyntaxReferenceComparer.Instance);
        var processedInvocationTexts = new HashSet<string>(StringComparer.Ordinal);
        foreach(var invocation in allInvocations) {
            if(processedInvocations.Contains(invocation)) continue;
            if(IsExpressionReplaced(invocation,replacementMap)) {
                foreach(var desc in invocation.DescendantNodes().OfType<InvocationExpressionSyntax>()) processedInvocations.Add(desc);
                continue;
            }

            // nameof() は生成 namespace ではスコープ外になる識別子を参照しうるため、文字列リテラルへ評価する。
            if(invocation.Expression is IdentifierNameSyntax { Identifier.Text: "nameof" }
                &&invocation.ArgumentList.Arguments.Count==1) {
                var nameofArg = invocation.ArgumentList.Arguments[0].Expression;
                var nameofSymbol = semanticModel.GetSymbolInfo(nameofArg).Symbol;
                var nameString = nameofSymbol?.Name
                    ??(nameofArg is MemberAccessExpressionSyntax maMember ? maMember.Name.Identifier.Text : nameofArg.ToString());
                var nameofText = NormalizeGeneratedExpressionText(invocation.ToString());
                text=text.Replace(nameofText,$"\"{nameString}\"",StringComparison.Ordinal);
                continue;
            }

            if(semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method
                ||(method.ReducedFrom is null&&method.MethodKind!=MethodKind.Ordinary)) {
                continue;
            }

            // text は先頭で this. → @this. 変換済みなので invocationText も同様に変換する。
            var invocationText = ApplyExpressionReplacementMap(
                NormalizeGeneratedExpressionText(invocation.ToString()),
                replacementMap);

            // 同じ invocationText を2回以上処理すると二重置換が発生するため、1回だけ処理する。
            if(!processedInvocationTexts.Add(invocationText)) {
                continue;
            }

            if(method.ReducedFrom is null) {
                if(TryRenderOrdinaryMethodInvocationExpression(method,invocation,semanticModel,containingType,unsafeAccessorCollector,replacementMap,out var ordinaryInvocationText)) {
                    // 本体を別の生成位置へ移すと、元のBegin呼出しのInterceptsLocationは適用されない。
                    // 同じ境界解析の結果をこの実呼出しへも反映し、引数の評価順と非async入口を保つ。
                    if(method.Name=="BeginTransactionAsync"){
                        ordinaryInvocationText=DatabaseTransactionAccessAnalysis.RewriteBegin(semanticModel,invocation,ordinaryInvocationText);
                    }
                    text=ReplaceExpressionFragment(text,invocationText,ordinaryInvocationText);
                    foreach(var desc in invocation.DescendantNodes().OfType<InvocationExpressionSyntax>()) processedInvocations.Add(desc);
                    continue;
                }

                text=ReplaceExpressionFragment(text,invocationText,RenderInlineFailureInvocationExpression(method,invocation));
                foreach(var desc in invocation.DescendantNodes().OfType<InvocationExpressionSyntax>()) processedInvocations.Add(desc);
            } else if(method.ReducedFrom is not null
                &&(method.ReducedFrom??method).ContainingType.ToDisplayString()!="System.Linq.Enumerable"
                &&invocation.Expression is MemberAccessExpressionSyntax extensionMemberAccess) {
                var extensionDefinition=method.ReducedFrom??method;
                // ISet 型の引数として渡す Set の呼び出し(SetCallLowering.IsKeptAsSetCall)も、Set の公開メソッドの呼び出しとして書く(2026-12-06 利用者の決定 A')。
                // SelectWindow は、展開できる形なら範囲の集計を書き写した型と一緒に生成する。できない形は下の公開呼び出しのままにする。
                if(IsWindowProjection(extensionDefinition)
                    &&TryRenderWindowExpansion(method,extensionDefinition,invocation,extensionMemberAccess,semanticModel,containingType,unsafeAccessorCollector,replacementMap,out var windowText)){
                    text=ReplaceExpressionFragment(text,invocationText,windowText);
                    foreach(var desc in invocation.DescendantNodes().OfType<InvocationExpressionSyntax>()) processedInvocations.Add(desc);
                    continue;
                }
                if(IsWindowProjection(extensionDefinition)
                    ||extensionDefinition is {Name:"LeftJoinPairs"}
                    &&extensionDefinition.ContainingType.ToDisplayString()=="Seamless.Linq.Set"
                    ||SetCallLowering.IsKeptAsSetCall(invocation,semanticModel)){
                    // 公開演算を列挙の起点として生成する。名前付き実引数は記述順に評価する。
                    text=ReplaceExpressionFragment(text,invocationText,RenderPublicExtensionCall(method,extensionDefinition,invocation,extensionMemberAccess,semanticModel,containingType,unsafeAccessorCollector,replacementMap));
                    foreach(var desc in invocation.DescendantNodes().OfType<InvocationExpressionSyntax>()) processedInvocations.Add(desc);
                    continue;
                }
                var isIEnumerableRoute=extensionDefinition.Name=="AsX"
                    &&method.ReturnType is INamedTypeSymbol { OriginalDefinition: var routeReturnDefinition }
                    &&routeReturnDefinition.ToDisplayString()=="System.Collections.Generic.IEnumerable<T>";
                if(isIEnumerableRoute
                    &&TryCreateExtensionActualArgumentList(extensionDefinition,invocation,extensionMemberAccess,semanticModel,containingType,unsafeAccessorCollector,replacementMap,out var routeArguments)) {
                    var typeArguments=method.TypeArguments.Length==0
                        ?string.Empty
                        :"<"+string.Join(",",method.TypeArguments.Select(static type=>type.ToDisplayString(完全修飾形式)))+">";
                    var routeCall=extensionDefinition.ContainingType.ToDisplayString(完全修飾形式)+"."+EscapeIdentifier(extensionDefinition.Name)+typeArguments+"("+string.Join(",",routeArguments)+")";
                    text=ReplaceExpressionFragment(text,invocationText,routeCall);
                } else if(TryRenderExtensionMethodInvocationExpression(method,invocation,extensionMemberAccess,semanticModel,containingType,unsafeAccessorCollector,replacementMap,out var inlineExtensionText)) {
                    text=ReplaceExpressionFragment(text,invocationText,inlineExtensionText);
                } else if(extensionDefinition.ContainingType.ToDisplayString()=="Seamless.Linq.Set"
                    &&!invocation.Ancestors().Any(static ancestor=>ancestor is AnonymousFunctionExpressionSyntax)) {
                    // 列挙の起点として丸ごと評価する集合の式(集合演算の右側の JoinPairs(…).Select(…) の JoinPairs など、
                    // 組み立ての部品が無い Set の演算)。Set の演算の本体は内部の型を作るので取り込めない。
                    // ラムダの外なら、ビューを名前で渡したときと同じく Set の公開メソッドの呼び出しとして書く(関係代数言語の段階4、2026-12-07)。
                    // ラムダの中の集合の式は今までどおり書き写せない式にする(FLINQ007・FLINQ002)。
                    text=ReplaceExpressionFragment(text,invocationText,RenderPublicExtensionCall(method,extensionDefinition,invocation,extensionMemberAccess,semanticModel,containingType,unsafeAccessorCollector,replacementMap));
                } else {
                    text=ReplaceExpressionFragment(text,invocationText,RenderInlineFailureInvocationExpression(method,invocation));
                }
                foreach(var desc in invocation.DescendantNodes().OfType<InvocationExpressionSyntax>()) processedInvocations.Add(desc);
            }
        }

        // メソッド名だけを渡す所(メソッドグループ)は、引数でも条件式の枝でも、同じ形でデリゲートを作る。
        // 後の置き換えは名前や型引数の一部だけを書き換えるので、全体が元の形のうちに置き換える。
        var groupTexts=new HashSet<string>(StringComparer.Ordinal);
        foreach(var node in allNodes.OrderByDescending(static node=>node.Span.Length)){
            if(node is ExpressionSyntax group&&TryRenderMethodGroup(group,semanticModel,containingType,unsafeAccessorCollector,replacementMap,out var delegateText)
                &&groupTexts.Add(NormalizeGeneratedExpressionText(group.ToString()))){
                text=ReplaceExpressionFragment(text,NormalizeGeneratedExpressionText(group.ToString()),delegateText);
                if(group is MemberAccessExpressionSyntax{Expression:InvocationExpressionSyntax receiver} access){
                    // Next().Sum の Next() は、前の置き換えで既に書き換わっている。
                    text=ReplaceExpressionFragment(text,RenderExpressionForGeneratedMethod(receiver,semanticModel,containingType,unsafeAccessorCollector,replacementMap)+"."+access.Name,delegateText);
                }else{
                }
            }else{
            }
        }
        // 生成コードから見えない型の静的メンバー(Target.K)。先に Target だけを書き換えると、置き換えた後に global:: が残る。
        foreach(var memberAccess in allMemberAccesses.OrderByDescending(static memberAccess=>memberAccess.Span.Length)){
            var member=semanticModel.GetSymbolInfo(memberAccess).Symbol;
            if(member is not (IFieldSymbol{IsStatic:true} or IPropertySymbol{IsStatic:true,GetMethod:not null})
                ||CanAccessFromGeneratedCode(member)||IsInsideNameof(memberAccess)){
                continue;
            }else{
            }
            var staticMember=member switch{
                IFieldSymbol{HasConstantValue:true} constant=>RenderConstantValue(constant.ConstantValue),
                IFieldSymbol staticField=>RenderFieldForwardExpression(staticField,memberAccess,semanticModel,unsafeAccessorCollector),
                _=>RenderStaticPropertyForwardExpression((IPropertySymbol)member,unsafeAccessorCollector),
            };
            text=ReplaceExpressionFragment(text,NormalizeGeneratedExpressionText(memberAccess.ToString()),staticMember);
        }
        // List<Order> のような型は、型引数だけを先に書き換えると List が残って見つからなくなる。長いものから、型の全体を書き換える。
        foreach(var generic in allNodes.OfType<GenericNameSyntax>().OrderByDescending(static generic=>generic.Span.Length)){
            if(!IsQualifiedName(generic)&&!IsInsideNameof(generic)&&semanticModel.GetSymbolInfo(generic).Symbol is INamedTypeSymbol genericType&&!GenerationPipeline.ContainsAnonymousType(genericType)){
                text=ReplaceTypeNameForGeneratedMethod(text,NormalizeExpressionText(generic.ToString()),QualifiedNameForCreation(generic,genericType));
            }else{
            }
        }

        foreach(var identifier in allIdentifiers) {
            // var は書き換えない。変数ごとに型が違い、匿名型は名前を書けない。
            if(IsMemberAccessName(identifier)||IsInsideNameof(identifier)||identifier.IsVar) {
                continue;
            }

            var identifierText = NormalizeExpressionText(identifier.ToString());
            if(semanticModel.GetSymbolInfo(identifier).Symbol is INamedTypeSymbol namedType){
                text=ReplaceIdentifierReference(text,identifierText,namedType.ToDisplayString(完全修飾形式));continue;
            }
            if(semanticModel.GetSymbolInfo(identifier).Symbol is IFieldSymbol instanceField
                &&!instanceField.IsStatic
                &&IsSameOrBaseType(containingType,instanceField.ContainingType)) {
                var instanceMemberAccess = SyntaxFactory.MemberAccessExpression(
                    SyntaxKind.SimpleMemberAccessExpression,
                    SyntaxFactory.ThisExpression(),
                    SyntaxFactory.IdentifierName(instanceField.Name));
                var instanceFieldExpression = CanAccessFromGeneratedCode(instanceField)
                    ? $"@this.{EscapeIdentifier(instanceField.Name)}"
                    : RenderFieldForwardExpression(instanceField,instanceMemberAccess,semanticModel,unsafeAccessorCollector);
                text=ReplaceIdentifierReference(text,identifierText,instanceFieldExpression);
                continue;
            }

            if(semanticModel.GetSymbolInfo(identifier).Symbol is IPropertySymbol instanceProperty
                &&!instanceProperty.IsStatic
                &&instanceProperty.GetMethod is not null
                &&IsSameOrBaseType(containingType,instanceProperty.ContainingType)) {
                var propertyExpression = CanAccessFromGeneratedCode(instanceProperty)
                    ? $"@this.{EscapeIdentifier(instanceProperty.Name)}"
                    : RenderPropertyForwardExpression(instanceProperty,"@this",unsafeAccessorCollector);
                text=ReplaceIdentifierReference(text,identifierText,propertyExpression);
                continue;
            }

            if(semanticModel.GetSymbolInfo(identifier).Symbol is IPropertySymbol staticProperty
                &&staticProperty.IsStatic
                &&staticProperty.GetMethod is not null) {
                var staticPropertyExpression = CanAccessFromGeneratedCode(staticProperty)
                    ? $"{staticProperty.ContainingType.ToDisplayString(完全修飾形式)}.{EscapeIdentifier(staticProperty.Name)}"
                    : RenderStaticPropertyForwardExpression(staticProperty,unsafeAccessorCollector);
                text=ReplaceIdentifierReference(text,identifierText,staticPropertyExpression);
                continue;
            }

            if(semanticModel.GetSymbolInfo(identifier).Symbol is not IFieldSymbol field
                ||!field.IsStatic) {
                continue;
            }

            if(CanAccessFromGeneratedCode(field)) {
                var qualifiedField = $"{field.ContainingType.ToDisplayString(完全修飾形式)}.{EscapeIdentifier(field.Name)}";
                text=ReplaceIdentifierReference(text,identifierText,qualifiedField);
                continue;
            }

            if(field.HasConstantValue) {
                text=ReplaceIdentifierReference(text,identifierText,RenderConstantValue(field.ConstantValue));
                continue;
            }

            var memberAccess = SyntaxFactory.MemberAccessExpression(
                SyntaxKind.SimpleMemberAccessExpression,
                SyntaxFactory.ParseExpression(field.ContainingType.ToDisplayString(完全修飾形式)),
                SyntaxFactory.IdentifierName(field.Name));
            var fieldExpression = RenderFieldForwardExpression(field,memberAccess,semanticModel,unsafeAccessorCollector);
            text=ReplaceIdentifierReference(text,identifierText,fieldExpression);
        }

        foreach(var objectCreation in allObjectCreations) {
            var typeSymbol = semanticModel.GetTypeInfo(objectCreation.Type).Type;
            if(typeSymbol is null) {
                continue;
            }

            var originalTypeText = NormalizeExpressionText(objectCreation.Type.ToString());
            var qualifiedTypeText = typeSymbol.ToDisplayString(完全修飾形式);
            if(originalTypeText==qualifiedTypeText||originalTypeText.StartsWith("global::",StringComparison.Ordinal)) {
                continue;
            }

            text=ReplaceTypeNameForGeneratedMethod(text,originalTypeText,qualifiedTypeText);
        }

        foreach(var memberAccess in allMemberAccesses.OrderByDescending(static memberAccess => memberAccess.ToString().Length)) {
            if(!EvaluationMarkAnalysis.IsNoHoistAccess(memberAccess,semanticModel)) {
                continue;
            }

            var memberText = NormalizeGeneratedExpressionText(memberAccess.ToString());
            var receiverText = RenderExpressionForGeneratedMethod(memberAccess.Expression,semanticModel,containingType,unsafeAccessorCollector,replacementMap);
            text=text.Replace($"{receiverText}.{memberAccess.Name.Identifier.ValueText}",receiverText,StringComparison.Ordinal);
            text=text.Replace(memberText,receiverText,StringComparison.Ordinal);
        }

        foreach(var memberAccess in allMemberAccesses) {
            if(semanticModel.GetSymbolInfo(memberAccess).Symbol is not IFieldSymbol{IsStatic:false} field
                ||CanAccessFromGeneratedCode(field)) {
                continue;
            }

            var memberText = NormalizeGeneratedExpressionText(memberAccess.ToString());
            var replacement = RenderFieldForwardExpression(field,memberAccess,semanticModel,unsafeAccessorCollector);
            text=text.Replace(
                memberText,
                replacement,
                StringComparison.Ordinal);
        }

        // private インスタンスプロパティへのアクセスを UnsafeAccessor (Method "get_X") 経由に変換する。
        foreach(var memberAccess in allMemberAccesses) {
            if(semanticModel.GetSymbolInfo(memberAccess).Symbol is not IPropertySymbol property
                ||property.IsStatic
                ||CanAccessFromGeneratedCode(property)
                ||!SymbolEqualityComparer.Default.Equals(property.ContainingType,containingType)
                ||property.GetMethod is null) {
                continue;
            }
            var memberText = NormalizeGeneratedExpressionText(memberAccess.ToString());
            var accessorName = $"__Property_{SanitizeIdentifier(property.ContainingType.Name)}_{SanitizeIdentifier(property.Name)}";
            var targetTypeName = property.ContainingType.ToDisplayString(完全修飾形式);
            var propTypeName = property.Type.ToDisplayString(完全修飾形式);
            var accessorCode = $"[global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind.Method, Name = \"get_{property.Name}\")]\nprivate static extern {propTypeName} {accessorName}({targetTypeName} @this);";
            unsafeAccessorCollector?.Add(accessorCode);
            var receiverText = NormalizeGeneratedExpressionText(memberAccess.Expression.ToString());
            text=text.Replace(memberText,$"{accessorName}({receiverText})",StringComparison.Ordinal);
        }
        foreach(var type in explicitTypes) {
            var typeSymbol = semanticModel.GetTypeInfo(type).Type;
            if(typeSymbol is null) continue;
            var qualifiedName = typeSymbol.ToDisplayString(完全修飾形式);
            var originalName = NormalizeExpressionText(type.ToString());
            if(originalName==qualifiedName||originalName.StartsWith("global::",StringComparison.Ordinal)) continue;
            text=ReplaceTypeNameForGeneratedMethod(text,originalName,qualifiedName);
        }
        return text;
    }
    /// <summary>呼び出し式が明示的な型引数リストを持つかどうか（例: <c>Cast&lt;int&gt;(…)</c>）。</summary>
    private static bool InvocationHasExplicitTypeArguments(InvocationExpressionSyntax invocation) =>
        invocation.Expression is GenericNameSyntax
        ||invocation.Expression is MemberAccessExpressionSyntax { Name: GenericNameSyntax };

    private static bool IsWindowProjection(IMethodSymbol method)=>
        method.Name=="SelectWindow"&&method.ContainingType.ToDisplayString() is "Seamless.Linq.Enumerable" or "Seamless.Linq.Set";

    /// <summary>
    /// キーを長い順に置換する。値が他のキーの一部分（フィールドアクセサ名に元の識別子が
    /// そのまま埋め込まれる等）を含むことがあるため、語境界 (<c>\b</c>) を必須にして
    /// 既に置換済みの箇所を再置換してしまう事故（二重ラップ）を防ぐ。
    /// </summary>
    private static string ApplyExpressionReplacementMap(string text,IReadOnlyDictionary<string,string>? replacementMap) {
        if(replacementMap is null) {
            return text;
        }

        foreach(var pair in replacementMap.OrderByDescending(static pair => pair.Key.Length)) {
            var normalizedKey = NormalizeGeneratedExpressionText(pair.Key);
            if(SyntaxFacts.IsValidIdentifier(normalizedKey)){
                text=ReplaceIdentifierReference(text,normalizedKey,pair.Value);
                continue;
            }
            // \b は両端が単語文字であることを要求するため、`...Aggregate(x=>x)` のように
            // キーが括弧などの非単語文字で終わる（メソッド呼び出し式は常にこの形）場合、
            // 直後が `;`/`,`/`)`/文字列終端などの非単語文字だと \b が一致せず置換が無発火になる。
            // source generator の生成コードを検証する。
            var pattern=$@"(?<!\w){System.Text.RegularExpressions.Regex.Escape(normalizedKey)}(?!\w)";
            text=ReplaceValueReferences(text,pattern,pair.Value);
        }

        return text;
    }

    private static bool IsExpressionReplaced(ExpressionSyntax expression,IReadOnlyDictionary<string,string>? replacementMap) =>
        replacementMap is not null
        &&(replacementMap.ContainsKey(NormalizeExpressionText(expression.ToString()))
            ||replacementMap.ContainsKey(NormalizeGeneratedExpressionText(expression.ToString())));

    /// <summary>
    /// 通常メソッド呼び出し（非拡張）を生成コード用にレンダリングする。
    /// <br/>public/internal メソッドは完全修飾名で直接呼び出し、
    /// 非 public メソッドは <c>UnsafeAccessor</c> 経由のアクセサ宣言を生成して呼び出す。
    /// static / インスタンスでアクセサの生成方法が異なる（<c>StaticMethod</c> / <c>Method</c>）。
    /// 型引数を持つ非 public のメソッドは、同じ型引数を持つアクセサを宣言する。
    /// </summary>
    private static bool TryRenderOrdinaryMethodInvocationExpression(
        IMethodSymbol method,
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        List<string>? unsafeAccessorCollector,
        IReadOnlyDictionary<string,string>? replacementMap,
        out string expressionText) {
        expressionText=string.Empty;
        var explicitTypeArgs = InvocationHasExplicitTypeArguments(invocation) ? RenderTypeArgumentList(method) : string.Empty;
        var declaringType = method.ContainingType.ToDisplayString(完全修飾形式);
        if(method.IsStatic&&invocation.ArgumentList.Arguments.Any(static argument => argument.NameColon is not null)
            &&(PipelineBuilder.PreservesSystemUnionCall(semanticModel,invocation,method)||HasReorderedRangeArguments(invocation,method)||IsWindowProjection(method))) {
            // 名前付き引数の評価と検証の順序を維持する。
            var originalOrder=invocation.ArgumentList.Arguments.Select(argument =>
                argument.NameColon?.ToString()+RenderArgumentForGeneratedMethod(argument,semanticModel,containingType,unsafeAccessorCollector,replacementMap));
            expressionText=$"{declaringType}.{EscapeIdentifier(method.Name)}{explicitTypeArgs}({string.Join(", ",originalOrder)})";
            return true;
        }
        if(!TryCreateOrdinaryActualArgumentList(method,invocation,semanticModel,containingType,unsafeAccessorCollector,replacementMap,out var actualArguments)) {
            return false;
        }
        var argumentList = string.Join(", ",actualArguments);
        var canCallDirectly = method.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal;
        if(method.IsStatic) {
            if(canCallDirectly) {
                // 生成 namespace は元 namespace と異なるため、静的メソッド呼び出しは型名を完全修飾する。
                expressionText=$"{declaringType}.{EscapeIdentifier(method.Name)}{explicitTypeArgs}({argumentList})";
                return true;
            }
            var accessorName = $"__StaticMethod_{SanitizeIdentifier(method.ContainingType.Name)}_{SanitizeIdentifier(method.Name)}";
            var (staticSignature,staticAccessorTypeParameters,staticAccessorConstraints,staticAccessorTypeArguments)=アクセサ署名(method);
            var returnTypeName = staticSignature.ReturnsVoid ? "void" : staticSignature.ReturnType.ToDisplayString(完全修飾形式);
            string targetType;
            string targetValue;
            if(method.ContainingType.IsValueType){
                targetType=declaringType;
                targetValue="default";
            }else{
                targetType=declaringType+"?";
                targetValue="null";
            }
            var paramParts = new List<string> { $"{targetType} _" };
            foreach(var param in staticSignature.Parameters) {
                paramParts.Add(ParameterDeclarationForAccessor(param));
            }
            // 含有型/戻り値/引数がジェネリック（例: Base<T> の非公開 static）ならアクセサをジェネリック extern にする。
            var accessorCode = $"[global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind.StaticMethod, Name = \"{method.Name}\")]\nprivate static extern {returnTypeName} {accessorName}{staticAccessorTypeParameters}({string.Join(", ",paramParts)}){staticAccessorConstraints};";
            unsafeAccessorCollector?.Add(accessorCode);
            expressionText=$"{accessorName}{staticAccessorTypeArguments}({targetValue}{(actualArguments.Count>0 ? ", "+argumentList : string.Empty)})";
            return true;
        }
        if(invocation.Expression is MemberBindingExpressionSyntax) {
            if(canCallDirectly) {
                expressionText=$".{EscapeIdentifier(method.Name)}{explicitTypeArgs}({argumentList})";
                return true;
            }
        }
        if(!TryRenderOrdinaryReceiverExpression(invocation,semanticModel,containingType,unsafeAccessorCollector,replacementMap,out var receiverText)) {
            return false;
        }
        if(canCallDirectly) {
            expressionText=$"{receiverText}.{EscapeIdentifier(method.Name)}{explicitTypeArgs}({argumentList})";
            return true;
        }
        var instanceAccessorName = $"__Method_{SanitizeIdentifier(method.ContainingType.Name)}_{SanitizeIdentifier(method.Name)}";
        var (instanceSignature,instanceAccessorTypeParameters,instanceAccessorConstraints,instanceAccessorTypeArguments)=アクセサ署名(method);
        var instanceReturnTypeName = instanceSignature.ReturnsVoid ? "void" : instanceSignature.ReturnType.ToDisplayString(完全修飾形式);
        var instanceParamParts = new List<string> { $"{declaringType} @this" };
        foreach(var param in instanceSignature.Parameters) {
            instanceParamParts.Add(ParameterDeclarationForAccessor(param));
        }
        // 含有型/戻り値/引数がジェネリック（例: Base<T> の protected インスタンス）ならアクセサをジェネリック extern にする。
        var instanceAccessorCode = $"[global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind.Method, Name = \"{method.Name}\")]\nprivate static extern {instanceReturnTypeName} {instanceAccessorName}{instanceAccessorTypeParameters}({string.Join(", ",instanceParamParts)}){instanceAccessorConstraints};";
        unsafeAccessorCollector?.Add(instanceAccessorCode);
        expressionText=$"{instanceAccessorName}{instanceAccessorTypeArguments}({receiverText}{(actualArguments.Count>0 ? ", "+argumentList : string.Empty)})";
        return true;
    }
    /// <summary>
    /// 通常メソッドの実引数リストを構築する。
    /// <br/>名前付き引数に対応するため位置引数とスロット配列で処理する。
    /// 省略可能パラメータは params 配列を空配列で補い、デフォルト値は <see cref="RenderConstantValue"/> で展開する。
    /// スロットが埋まらない必須パラメータがある場合は false を返す。
    /// </summary>
    private static bool TryCreateOrdinaryActualArgumentList(
        IMethodSymbol method,
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        List<string>? unsafeAccessorCollector,
        IReadOnlyDictionary<string,string>? replacementMap,
        out List<string> actualArguments) {
        actualArguments=new List<string>();
        var parameters = method.Parameters;
        var slots = new string?[parameters.Length];
        var paramsIndex = parameters.Length>0&&parameters[parameters.Length-1].IsParams ? parameters.Length-1 : -1;

        // params 展開呼び出し（例: Row(1, a, b, c)）は、固定引数を超える位置引数、または
        // 末尾の単一引数が配列型へ直接変換されない場合に該当する。その場合は末尾をまとめて配列生成式にする。
        if(paramsIndex>=0) {
            var positionalArgs = invocation.ArgumentList.Arguments.Where(static a => a.NameColon is null).ToList();
            var isExpandedParamsCall = positionalArgs.Count>parameters.Length
                ||(positionalArgs.Count==parameters.Length
                    &&!SymbolEqualityComparer.Default.Equals(
                        semanticModel.GetTypeInfo(positionalArgs[positionalArgs.Count-1].Expression).ConvertedType,
                        parameters[paramsIndex].Type));
            if(isExpandedParamsCall) {
                if(positionalArgs.Count<paramsIndex||invocation.ArgumentList.Arguments.Any(a => a.NameColon is not null)) {
                    return false;
                }
                var elements = positionalArgs.Skip(paramsIndex)
                    .Select(a => RenderArgumentForGeneratedMethod(a,semanticModel,containingType,unsafeAccessorCollector,replacementMap));
                for(var i = 0;i<paramsIndex;i++) {
                    slots[i]=RenderArgumentForGeneratedMethod(positionalArgs[i],semanticModel,containingType,unsafeAccessorCollector,replacementMap);
                }
                slots[paramsIndex]=RenderParamsCollection(parameters[paramsIndex].Type,elements.ToArray());
                actualArguments=slots.Select(static slot => slot!).ToList();
                return true;
            }
        }

        var nextParameterIndex = 0;
        foreach(var argument in invocation.ArgumentList.Arguments) {
            var targetParameterIndex = -1;
            if(argument.NameColon is { Name.Identifier.ValueText: var argumentName }) {
                for(var i = 0;i<method.Parameters.Length;i++) {
                    if(method.Parameters[i].Name==argumentName) {
                        targetParameterIndex=i;
                        break;
                    }
                }
            } else {
                while(nextParameterIndex<slots.Length&&slots[nextParameterIndex] is not null) {
                    nextParameterIndex++;
                }
                targetParameterIndex=nextParameterIndex++;
            }
            if(targetParameterIndex<0
                ||targetParameterIndex>=slots.Length
                ||slots[targetParameterIndex] is not null) {
                return false;
            }
            slots[targetParameterIndex]=RenderArgumentForGeneratedMethod(argument,semanticModel,containingType,unsafeAccessorCollector,replacementMap);
        }
        for(var i = 0;i<slots.Length;i++) {
            if(slots[i] is not null) {
                continue;
            }
            var parameter = method.Parameters[i];
            if(parameter.IsParams) {
                slots[i]=RenderParamsCollection(parameter.Type,[]);
            } else if(parameter.HasExplicitDefaultValue) {
                slots[i]=RenderParameterDefault(parameter);
            } else {
                return false;
            }
        }
        actualArguments=slots.Select(static slot => slot!).ToList();
        return true;
    }
    /// <summary>
    /// params の引数へ渡す値を、並べて書いた引数から作る。配列でない params(ReadOnlySpan など)は、コンパイラーが作る値と同じになるコレクション式で書く。
    /// </summary>
    private static string RenderParamsCollection(ITypeSymbol type,IReadOnlyList<string> elements){
        if(type is not IArrayTypeSymbol array){
            return $"(({type.ToDisplayString(完全修飾形式)})[{string.Join(", ",elements)}])";
        }else{
        }
        var elementTypeName=array.ElementType.ToDisplayString(完全修飾形式);
        if(elements.Count==0){
            return $"global::System.Array.Empty<{elementTypeName}>()";
        }else{
            return $"new {elementTypeName}[] {{ {string.Join(", ",elements)} }}";
        }
    }
    /// <summary>
    /// 通常メソッド呼び出しのレシーバー式テキストを解決する。
    /// <c>obj.Method(…)</c> → <c>obj</c> のレンダリング結果、
    /// <c>Method(…)</c>（暗黙の this）→ <c>@this</c>。
    /// </summary>
    private static bool TryRenderOrdinaryReceiverExpression(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        List<string>? unsafeAccessorCollector,
        IReadOnlyDictionary<string,string>? replacementMap,
        out string receiverText) {
        receiverText=string.Empty;
        if(invocation.Expression is MemberAccessExpressionSyntax memberAccess) {
            receiverText=RenderExpressionForGeneratedMethod(memberAccess.Expression,semanticModel,containingType,unsafeAccessorCollector,replacementMap);
            return true;
        }
        if(invocation.Expression is SimpleNameSyntax) {
            receiverText="@this";
            return true;
        }
        return false;
    }
    private static string ParameterDeclarationForAccessor(IParameterSymbol parameter) {
        var prefix = parameter.RefKind switch {
            RefKind.Ref => "ref ",
            RefKind.Out => "out ",
            RefKind.In => "in ",
            _ => string.Empty,
        };
        return $"{prefix}{parameter.Type.ToDisplayString(完全修飾形式)} {parameter.Name}";
    }
    /// <summary>
    /// 式中の型名を完全修飾し、同じ文字列を含むリテラルや補間文字列のテキストを保つ。
    /// </summary>
    private static string ReplaceTypeNameForGeneratedMethod(string text,string originalName,string qualifiedName) {
        if(originalName==qualifiedName||originalName.StartsWith("global::",StringComparison.Ordinal)) {
            return text;
        }
        var pattern=$@"(?<![\w:]|(?<!\.)\.){System.Text.RegularExpressions.Regex.Escape(originalName)}(?![\w])";
        return ReplaceValueReferences(text,pattern,qualifiedName,preserveLiterals:true);
    }

    private static string ReplaceExpressionFragment(string text,string oldText,string newText){
        var pattern=$@"(?<!\w|(?<!\.)\.){System.Text.RegularExpressions.Regex.Escape(oldText)}";
        if(SyntaxFacts.IsIdentifierPartCharacter(oldText[oldText.Length-1])){
            // Sum を置き換えるときに、SumOf の先頭を置き換えない。
            pattern+=@"(?!\w)";
        }else{
        }
        return GeneratedTextReferences.Replace(text,pattern,newText);
    }

    // new ValueTuple<long,int>(…) を new (long,int)(…) と書くと構文エラーになるので、作る式の型は組の書き方にしない。
    private static string QualifiedNameForCreation(GenericNameSyntax name,INamedTypeSymbol type){
        if(type.IsTupleType&&name.Ancestors().TakeWhile(static node=>node is NameSyntax or ObjectCreationExpressionSyntax).Any(static node=>node is ObjectCreationExpressionSyntax)){
            return "global::System.ValueTuple<"+string.Join(", ",type.TypeArguments.Select(static argument=>argument.ToDisplayString(完全修飾形式)))+">";
        }else{
            return type.ToDisplayString(完全修飾形式);
        }
    }

    internal static bool IsVisibleFromGeneratedCode(INamedTypeSymbol type)=>!type.IsFileLocal&&CanAccessFromGeneratedCode(type);

    private static bool CanAccessFromGeneratedCode(ISymbol symbol) {
        for(var current = symbol;current is not null&&current is not INamespaceSymbol;current=current.ContainingSymbol) {
            if(current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal)) {
                return false;
            }
        }
        return true;
    }

    /// <summary><c>N.List&lt;T&gt;</c> の右側か。右側だけを完全な名前に書き換えると、名前が二重になる。</summary>
    private static bool IsQualifiedName(SimpleNameSyntax name)=>
        name.Parent is QualifiedNameSyntax qualified&&qualified.Right==name
        ||name.Parent is AliasQualifiedNameSyntax alias&&alias.Name==name
        ||name.Parent is MemberAccessExpressionSyntax access&&access.Name==name
        ||name.Parent is MemberBindingExpressionSyntax;

    /// <summary>
    /// <paramref name="expression"/> がデリゲートへ変換するメソッドの名前(<c>Sum</c>・<c>Generic&lt;Order&gt;</c>・<c>Target.Sum</c>)なら、生成コードから作れるデリゲートの式を返す。
    /// </summary>
    private static bool TryRenderMethodGroup(ExpressionSyntax expression,SemanticModel semanticModel,INamedTypeSymbol containingType,List<string>? unsafeAccessorCollector,
        IReadOnlyDictionary<string,string>? replacementMap,out string rendered){
        rendered=string.Empty;
        if(expression is not (SimpleNameSyntax or MemberAccessExpressionSyntax{RawKind:(int)SyntaxKind.SimpleMemberAccessExpression})
            ||expression is SimpleNameSyntax name&&IsQualifiedName(name)
            ||expression.Parent is InvocationExpressionSyntax||IsInsideNameof(expression)
            ||semanticModel.GetSymbolInfo(expression).Symbol is not IMethodSymbol{MethodKind:MethodKind.Ordinary,ReducedFrom:null} method
            ||(semanticModel.GetTypeInfo(expression).ConvertedType??CastType()) is not INamedTypeSymbol{TypeKind:TypeKind.Delegate} delegateType
            ||GenerationPipeline.ContainsAnonymousType(delegateType)
            ||method.Parameters.Any(static parameter=>parameter.RefKind!=RefKind.None)&&!CanAccessFromGeneratedCode(method)){
            return false;
        }else{
        }
        string? receiver;
        if(method.IsStatic){
            receiver=null;
        }else if(expression is MemberAccessExpressionSyntax access){
            receiver=RenderExpressionForGeneratedMethod(access.Expression,semanticModel,containingType,unsafeAccessorCollector,replacementMap);
        }else{
            receiver="@this";
        }
        rendered=RenderDelegateCreateExpression(method,delegateType,receiver,unsafeAccessorCollector);
        return true;
        // (Func<Order,int>)Sum の Sum は、キャストの型だけが変換先を示す。
        ITypeSymbol? CastType(){
            var parent=expression.Parent;
            while(parent is ParenthesizedExpressionSyntax){
                parent=parent.Parent;
            }
            if(parent is CastExpressionSyntax cast){
                return semanticModel.GetTypeInfo(cast.Type).Type;
            }else{
                return null;
            }
        }
    }

    private static bool IsMemberAccessName(IdentifierNameSyntax identifier) =>
        (identifier.Parent is MemberAccessExpressionSyntax memberAccess
            &&ReferenceEquals(memberAccess.Name,identifier))
        ||(identifier.Parent is MemberBindingExpressionSyntax memberBinding
            &&ReferenceEquals(memberBinding.Name,identifier))
        ||identifier.Parent is NameColonSyntax or NameEqualsSyntax
        ||IsInitializerMemberName(identifier);

    private static bool IsInitializerMemberName(IdentifierNameSyntax identifier)=>IsInitializerAssignmentTarget(identifier);

    private static bool IsInitializerAssignmentTarget(ExpressionSyntax expression)=>
        expression.Parent is AssignmentExpressionSyntax assignment&&ReferenceEquals(assignment.Left,expression)
        &&assignment.Parent is InitializerExpressionSyntax initializer
        &&initializer.Kind() is SyntaxKind.ObjectInitializerExpression or SyntaxKind.WithInitializerExpression;

    private static bool IsInsideNameof(SyntaxNode node) {
        for(var current = node.Parent;current is not null;current=current.Parent) {
            if(current is InvocationExpressionSyntax {
                Expression: IdentifierNameSyntax { Identifier.Text: "nameof" }
            }) {
                return true;
            }
        }
        return false;
    }

    private static string ReplaceIdentifierReference(string text,string identifierText,string replacement) {
        var pattern=$@"(?<![\w:]|(?<!\.)\.)\b{System.Text.RegularExpressions.Regex.Escape(identifierText)}\b";
        text=ReplaceValueReferences(text,pattern,replacement,preserveLiterals:true);
        if(!text.Contains(":"+identifierText,StringComparison.Ordinal)){return text;}

        // : に続く識別子は構文で確認し、名前空間の :: や補間文字列の書式と区別する。
        var root=SyntaxFactory.ParseExpression(text);
        foreach(var identifier in root.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Reverse()){
            var start=identifier.SpanStart;
            if(start==0||text[start-1]!=':'||identifier.Parent is AliasQualifiedNameSyntax
                ||identifier.Identifier.Text!=identifierText||IsInitializerMemberName(identifier)){continue;}
            text=text.Remove(start,identifier.Span.Length).Insert(start,replacement);
        }
        return text;
    }

    private static string ReplaceValueReferences(string text,string pattern,string replacement,bool preserveLiterals=false){
        var protectInitializerMembers=text.IndexOf('{')>=0;
        var protectLiteralTokens=preserveLiterals&&(text.IndexOf('"')>=0||text.IndexOf('\'')>=0);
        const System.Text.RegularExpressions.RegexOptions options=System.Text.RegularExpressions.RegexOptions.CultureInvariant;
        if(!protectInitializerMembers&&!protectLiteralTokens){
            return System.Text.RegularExpressions.Regex.Replace(text,pattern,replacement.Replace("$","$$",StringComparison.Ordinal),options);
        }

        var root=SyntaxFactory.ParseExpression(text,options:GeneratedExpressionParseOptions);
        // { P=P } の左辺はメンバー名。式の識別子を置換しても、左辺やリテラルの値は保つ。
        var memberNames=root.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
            .Where(IsInitializerMemberName).Select(static identifier=>identifier.Span).ToArray();
        Microsoft.CodeAnalysis.Text.TextSpan[] literalSpans=[];
        if(protectLiteralTokens){
            literalSpans=root.DescendantTokens()
                .Where(static token=>token.Parent is LiteralExpressionSyntax or InterpolatedStringTextSyntax or InterpolationFormatClauseSyntax)
                .Select(static token=>token.Span).ToArray();
        }

        return System.Text.RegularExpressions.Regex.Replace(text,pattern,match=>{
            if(memberNames.Any(span=>span.Start==match.Index&&span.Length==match.Length)){
                return match.Value;
            }
            foreach(var span in literalSpans){
                if(match.Index<span.End&&span.Start<match.Index+match.Length){
                    return match.Value;
                }
            }
            return replacement;
        },options);
    }

    private static string RenderPropertyForwardExpression(IPropertySymbol property,string receiverText,List<string>? unsafeAccessorCollector) {
        var accessorName = $"__Property_{SanitizeIdentifier(property.ContainingType.Name)}_{SanitizeIdentifier(property.Name)}";
        var targetTypeName = property.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var propTypeName = property.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var accessorCode = $"[global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind.Method, Name = \"get_{property.Name}\")]\nprivate static extern {propTypeName} {accessorName}({targetTypeName} @this);";
        unsafeAccessorCollector?.Add(accessorCode);
        return $"{accessorName}({receiverText})";
    }

    private static string RenderStaticPropertyForwardExpression(IPropertySymbol property,List<string>? unsafeAccessorCollector) {
        var accessorName = $"__StaticProperty_{SanitizeIdentifier(property.ContainingType.Name)}_{SanitizeIdentifier(property.Name)}";
        var targetTypeName = property.ContainingType.ToDisplayString(完全修飾形式);
        var propTypeName = property.Type.ToDisplayString(完全修飾形式);
        var (accessorTypeParameters,accessorConstraints)=アクセサ型パラメータ(property.ContainingType,property.Type);
        var accessorCode = $"[global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind.StaticMethod, Name = \"get_{property.Name}\")]\nprivate static extern {propTypeName} {accessorName}{accessorTypeParameters}({targetTypeName}? _){accessorConstraints};";
        unsafeAccessorCollector?.Add(accessorCode);
        return $"{accessorName}{accessorTypeParameters}(null)";
    }

    /// <summary>
    /// 非 System.Linq 拡張メソッド呼び出しを、その本体をインライン展開した式に置き換える。
    /// <br/>成功条件: 拡張メソッドのソースが取得でき、本体が式本体か単一 <c>return</c> 文であること。
    /// <br/>実引数リストを <see cref="TryCreateExtensionActualArgumentList"/> で構築し、
    /// <see cref="RenderInlineMethodBodyExpression"/> でパラメータ参照を実引数に置換してインライン化する。
    /// </summary>
    private static bool TryRenderExtensionMethodInvocationExpression(
        IMethodSymbol method,
        InvocationExpressionSyntax invocation,
        MemberAccessExpressionSyntax extensionMemberAccess,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        List<string>? unsafeAccessorCollector,
        IReadOnlyDictionary<string,string>? replacementMap,
        out string expressionText) {
        expressionText=string.Empty;
        if(method.ReducedFrom is not { } definition
            ||!definition.IsExtensionMethod
            ||definition.Parameters.Length==0
            ||definition.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not MethodDeclarationSyntax methodSyntax
            ||invocation.ArgumentList.Arguments.Any(static argument => !argument.RefKindKeyword.IsKind(SyntaxKind.None))) {
            return false;
        }
        if(!TryCreateExtensionActualArgumentList(
            definition,
            invocation,
            extensionMemberAccess,
            semanticModel,
            containingType,
            unsafeAccessorCollector,
            replacementMap,
            out var actualArguments)) {
            return false;
        }
        var bodySemanticModel = semanticModel.Compilation.GetSemanticModel(methodSyntax.SyntaxTree);
        if(methodSyntax.ExpressionBody is { Expression: var expressionBody }) {
            expressionText=RenderInlineMethodBodyExpression(expressionBody,definition.Parameters,actualArguments,bodySemanticModel,definition.ContainingType,unsafeAccessorCollector);
            return true;
        }
        if(methodSyntax.Body is { } bodySyntax
            &&bodySyntax.Statements.Count==1
            &&bodySyntax.Statements[0] is ReturnStatementSyntax { Expression: { } returnExpression }) {
            expressionText=RenderInlineMethodBodyExpression(returnExpression,definition.Parameters,actualArguments,bodySemanticModel,definition.ContainingType,unsafeAccessorCollector);
            return true;
        }
        return false;
    }
    /// <summary>
    /// 拡張メソッドのインライン展開用実引数リストを構築する。
    /// スロット[0] にレシーバー式（<c>source</c>）をセットし、
    /// 以降はソース呼び出しの引数リストを名前付き引数対応でスロットに当てはめる。
    /// <see cref="TryCreateOrdinaryActualArgumentList"/> の拡張メソッド版。
    /// </summary>
    private static bool TryCreateExtensionActualArgumentList(
        IMethodSymbol definition,
        InvocationExpressionSyntax invocation,
        MemberAccessExpressionSyntax extensionMemberAccess,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        List<string>? unsafeAccessorCollector,
        IReadOnlyDictionary<string,string>? replacementMap,
        out List<string> actualArguments) {
        var actualArgumentSlots = new string?[definition.Parameters.Length];
        actualArgumentSlots[0]=RenderExpressionForGeneratedMethod(extensionMemberAccess.Expression,semanticModel,containingType,unsafeAccessorCollector,replacementMap);
        var nextParameterIndex = 1;
        foreach(var argument in invocation.ArgumentList.Arguments) {
            var targetParameterIndex = -1;
            if(argument.NameColon is { Name.Identifier.ValueText: var argumentName }) {
                for(var i = 1;i<definition.Parameters.Length;i++) {
                    if(definition.Parameters[i].Name==argumentName) {
                        targetParameterIndex=i;
                        break;
                    }
                }
            } else {
                while(nextParameterIndex<actualArgumentSlots.Length&&actualArgumentSlots[nextParameterIndex] is not null) {
                    nextParameterIndex++;
                }
                targetParameterIndex=nextParameterIndex++;
            }
            if(targetParameterIndex<=0
                ||targetParameterIndex>=actualArgumentSlots.Length
                ||actualArgumentSlots[targetParameterIndex] is not null) {
                actualArguments=new List<string>();
                return false;
            }
            actualArgumentSlots[targetParameterIndex]=RenderArgumentForGeneratedMethod(argument,semanticModel,containingType,unsafeAccessorCollector,replacementMap);
        }
        for(var i = 1;i<actualArgumentSlots.Length;i++) {
            if(actualArgumentSlots[i] is not null) {
                continue;
            }
            var parameter = definition.Parameters[i];
            if(parameter.IsParams) {
                actualArgumentSlots[i]=RenderParamsCollection(parameter.Type,[]);
            } else if(parameter.HasExplicitDefaultValue) {
                actualArgumentSlots[i]=RenderParameterDefault(parameter);
            } else {
                actualArguments=new List<string>();
                return false;
            }
        }
        actualArguments=actualArgumentSlots.Select(static argument => argument!).ToList();
        return true;
    }
    /// <summary>
    /// メソッド本体式をインライン化する。
    /// <see cref="RenderExpressionForGeneratedMethod"/> で本体テキストを生成した後、
    /// <see cref="ReplaceInlineParameterReferences"/> でパラメータ参照を実引数テキストに置換する。
    /// コレクション式や暗黙の配列生成は変換先の型にキャストする（型推論が使えないため）。
    /// </summary>
    private static string RenderInlineMethodBodyExpression(
        ExpressionSyntax bodyExpression,
        ImmutableArray<IParameterSymbol> parameters,
        IReadOnlyList<string> actualArguments,
        SemanticModel semanticModel,
        INamedTypeSymbol containingType,
        List<string>? unsafeAccessorCollector) {
        var expressionText = RenderExpressionForGeneratedMethod(bodyExpression,semanticModel,containingType,unsafeAccessorCollector);
        expressionText=ReplaceInlineParameterReferences(expressionText,parameters,actualArguments);
        if(bodyExpression is CollectionExpressionSyntax or ImplicitArrayCreationExpressionSyntax) {
            var returnType = semanticModel.GetTypeInfo(bodyExpression).ConvertedType?.ToDisplayString(完全修飾形式);
            if(!string.IsNullOrEmpty(returnType)) {
                expressionText=$"(({returnType}){expressionText})";
            }
        }
        return expressionText;
    }
    /// <summary>
    /// 式テキスト内のパラメータ名を実引数テキストに置換する。
    /// <see cref="InlineParameterReferenceRewriter"/> で構文木を書き換えることで、
    /// source generator の生成コードを検証する。
    /// </summary>
    private static string ReplaceInlineParameterReferences(string expressionText,ImmutableArray<IParameterSymbol> parameters,IReadOnlyList<string> actualArguments) {
        var replacements = new Dictionary<string,string>(StringComparer.Ordinal);
        for(var i = 0;i<parameters.Length;i++) {
            replacements[parameters[i].Name]=actualArguments[i];
        }
        var expression = SyntaxFactory.ParseExpression(expressionText);
        return NormalizeExpressionText(new InlineParameterReferenceRewriter(replacements).Visit(expression)!.ToString());
    }
    private sealed class InlineParameterReferenceRewriter(IReadOnlyDictionary<string,string> replacements):CSharpSyntaxRewriter {
        private readonly IReadOnlyDictionary<string,string> replacements = replacements;

        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node) {
            if(!this.replacements.TryGetValue(node.Identifier.ValueText,out var replacement)
                ||node.Parent is MemberAccessExpressionSyntax { Name: var memberName }&&ReferenceEquals(memberName,node)
                ||node.Parent is MemberBindingExpressionSyntax { Name: var bindingName }&&ReferenceEquals(bindingName,node)
                ||node.Parent is NameColonSyntax
                ||node.Parent is NameEqualsSyntax) {
                return node;
            }
            return SyntaxFactory.ParenthesizedExpression(SyntaxFactory.ParseExpression(replacement)).WithTriviaFrom(node);
        }
    }
    /// <summary>
    /// ローカルヘルパーメソッドをインライン化できなかった場合の代替式を生成する。
    /// 静かなフォールバックを作らず、実行時に即例外を投げるラムダ式を返す。
    /// <c>void</c> メソッドは <c>Action</c>、戻り値あり は <c>Func&lt;TResult&gt;</c> のキャストで即呼び出しする。
    /// 置き換えは <see cref="ExpressionInlineFailures"/> に記録し、傍受メソッドを書き出すときにコンパイル時の診断にする
    /// (ビュー・関数の中なら FLINQ007 のエラーにして差し替えない。それ以外は FLINQ002 の警告)。
    /// </summary>
    /// <summary>拡張メソッドの呼び出しを、宣言した型の静的メソッドの呼び出し(<c>Set.JoinPairs(受け手, 引数…)</c>)として書く。名前付き実引数は記述順に評価する。</summary>
    private static string RenderPublicExtensionCall(IMethodSymbol method,IMethodSymbol extensionDefinition,InvocationExpressionSyntax invocation,MemberAccessExpressionSyntax extensionMemberAccess,
        SemanticModel semanticModel,INamedTypeSymbol containingType,List<string>? unsafeAccessorCollector,IReadOnlyDictionary<string,string>? replacementMap) {
        var receiver=RenderExpressionForGeneratedMethod(extensionMemberAccess.Expression,semanticModel,containingType,unsafeAccessorCollector,replacementMap);
        var arguments=invocation.ArgumentList.Arguments.Select(argument=>
            argument.NameColon?.ToString()+RenderArgumentForGeneratedMethod(argument,semanticModel,containingType,unsafeAccessorCollector,replacementMap));
        var explicitTypeArguments=InvocationHasExplicitTypeArguments(invocation)?RenderTypeArgumentList(method):string.Empty;
        var declaringType=extensionDefinition.ContainingType.ToDisplayString(完全修飾形式);
        return $"{declaringType}.{EscapeIdentifier(extensionDefinition.Name)}{explicitTypeArguments}({receiver}, {string.Join(", ",arguments)})";
    }

    private static string RenderInlineFailureInvocationExpression(IMethodSymbol method,InvocationExpressionSyntax invocation) {
        var marker = ExpressionInlineFailures.Add(method,invocation);
        var message = EscapeStringLiteral($"Local helper method '{method.Name}' could not be inlined. Forwarding is disabled.{marker}");
        return method.ReturnsVoid
            ? $"((global::System.Action)(()=>throw global::Seamless.Linq.GeneratedCodeHelpers.UnsupportedLinqExpansion(\"{method.Name}\",\"{message}\")))()"
            : $"((global::System.Func<{method.ReturnType.ToDisplayString(完全修飾形式)}>)(()=>throw global::Seamless.Linq.GeneratedCodeHelpers.UnsupportedLinqExpansion(\"{method.Name}\",\"{message}\")))()";
    }

    /// <summary>文字列リテラルに埋め込むために <c>\</c> と <c>"</c> をエスケープする。</summary>
    private static string EscapeStringLiteral(string text) =>
        text.Replace("\\","\\\\",StringComparison.Ordinal).Replace("\"","\\\"",StringComparison.Ordinal);
}
