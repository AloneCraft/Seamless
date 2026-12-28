using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

public sealed partial class FLinqIncrementalGenerator {

    /// <summary>
    /// インターセプト対象群を名前空間ごとにグループ化し、1 ソースファイル分の C# テキストを生成する。
    /// <br/>アルゴリズム:
    /// <list type="number">
    ///   <item><description><see cref="インターセプト名前空間取得"/> で元の名前空間を <c>Intercept.{originalNs}</c> に変換し、グループ化する。</description></item>
    ///   <item><description>各名前空間ブロック内に <c>using {originalNs};</c> を挿入して、生成コードで短い型名を使えるようにする。</description></item>
    ///   <item><description>同一名前空間内でさらに型ごとにグループ化し、<see cref="インターセプター型ソース構築"/> に委譲する。</description></item>
    /// </list>
    /// </summary>
    /// <summary>
    /// ドット区切り名前空間の 1 つ上の親名前空間を返す。最上位（ドット無し）なら空文字列。
    /// </summary>
    private static string 親名前空間取得(string 名前空間) {
        var i = 名前空間.LastIndexOf('.');
        return i<0 ? string.Empty : 名前空間.Substring(0,i);
    }

    internal static string インターセプターソース構築(ImmutableArray<Linq傍受対象型> targets,List<Diagnostic> diagnostics,out OptimizationTraceDocument[] traceDocuments,out ExecutionPlanDraft[] planDrafts) {
        var builder = new StringBuilder();
        var collectedTraceDocuments=new List<OptimizationTraceDocument>();
        var collectedPlans=new List<ExecutionPlanDraft>();
        builder.AppendLine("#nullable enable annotations");
        builder.AppendLine("#nullable disable warnings");
        // CS0162: First・Any などの早く抜ける終端をループ本体へ融合すると、本体が必ず抜けて for の増分などに届かなくなる。
        // 生成の形から必ず出るもので利用者が直せないため、未使用フィールド(CS0414・CS0649)と同じく生成ファイルでは止める。
        builder.AppendLine("#pragma warning disable CS0414, CS0649, CS0162");
        builder.AppendLine("using System.Linq;");


            foreach(var namespaceGroup in targets.GroupBy(static target => インターセプト名前空間取得(target.EnclosingType),
                        StringComparer.Ordinal)) {
                builder.AppendLine();
                builder.AppendLine($"namespace {namespaceGroup.Key} {{");
                var originalNamespace = namespaceGroup.Key.StartsWith("Intercept.",StringComparison.Ordinal)
                    ? namespaceGroup.Key.Substring("Intercept.".Length)
                    : string.Empty;
                if(!string.IsNullOrWhiteSpace(originalNamespace)) {
                    // 生成コードは Intercept.{originalNamespace} という別名前空間に置かれるため、
                    // 元のネスト名前空間スコープで暗黙に見えていた親名前空間のメンバー（拡張メソッド等）を
                    // 解決できるよう、元の名前空間とその全祖先を using として出力する。
                    // 生成側の名前空間が Intercept.Test... のように元の先頭セグメントを内包するため、
                    // 素の using だと相対解決で Intercept.Test... を指してしまう。global:: で明示する。
                    for(var ns = originalNamespace;!string.IsNullOrEmpty(ns);ns=親名前空間取得(ns)) {
                        builder.AppendLine($"    using global::{ns};");
                    }

                    builder.AppendLine();
                }
                foreach(var typeGroup in namespaceGroup.GroupBy(
                            static target => target.EnclosingType.ToDisplayString(完全修飾形式),StringComparer.Ordinal)) {
                    var typeTargets = typeGroup.ToImmutableArray();
                    var typeSource = インターセプター型ソース構築(typeTargets,diagnostics,collectedTraceDocuments,collectedPlans);
                    インデント付き追記(builder,typeSource,"    ");
                }
                builder.AppendLine("}");
            }
        traceDocuments=collectedTraceDocuments.ToArray();
        planDrafts=collectedPlans.ToArray();
        return 属性行を畳む(builder.ToString());
    }

    private const string MethodImpl属性接頭辞 = "[global::System.Runtime.CompilerServices.MethodImpl(";

    /// <summary>
    /// 単独行になっている MethodImpl 属性を、直後のメンバー宣言と同じ行へ畳む。
    /// <br/>C# は属性をメンバー宣言と同一行に置けるため、シンボル・IL・列挙ロジックは変わらず
    /// 行数だけが減る（生成コード全体の約 8%）。属性を出すテンプレートは 130 箇所以上あるので、
    /// 個別に直さず出力の一本道であるここ 1 箇所で正規化する。
    /// <br/>畳んだ行のインデントは「メンバー宣言側」に合わせる。次行が空行・別の属性・コメント・
    /// ファイル末尾のときは畳まない。
    /// </summary>
    private static string 属性行を畳む(string ソース) {
        if(ソース.IndexOf(MethodImpl属性接頭辞,StringComparison.Ordinal)<0) {
            return ソース;
        }

        // 改行は "\r\n" と "\n" が混在しうる（AppendLine と raw string リテラル）。
        // '\n' で分割すると各要素の末尾に '\r' が残るが、そのまま連結すれば元の改行が復元される。
        var 行一覧 = ソース.Split('\n');
        var ビルダー = new StringBuilder(ソース.Length);
        for(var 行番号 = 0;行番号<行一覧.Length;行番号++) {
            var 行 = 行一覧[行番号];
            if(属性単独行か(行)&&行番号+1<行一覧.Length&&メンバー宣言行か(行一覧[行番号+1])) {
                var 次行 = 行一覧[行番号+1];
                ビルダー.Append(先頭空白を取得(次行)).Append(行.Trim()).Append(' ').Append(次行.TrimStart());
                行番号++;
            } else {
                ビルダー.Append(行);
            }
            if(行番号<行一覧.Length-1) {
                ビルダー.Append('\n');
            }
        }
        return ビルダー.ToString();
    }

    private static bool 属性単独行か(string 行) {
        var 内容 = 行.Trim();
        return 内容.StartsWith(MethodImpl属性接頭辞,StringComparison.Ordinal)&&内容.EndsWith(")]",StringComparison.Ordinal);
    }

    private static bool メンバー宣言行か(string 行) {
        var 内容 = 行.Trim();
        if(内容.Length==0) {
            return false;
        }
        // 別の属性やコメントへは畳まない。属性が連続する場合は元の並びを保つ。
        return 内容[0]!='['&&!内容.StartsWith("//",StringComparison.Ordinal);
    }

    private static string 先頭空白を取得(string 行) {
        var 位置 = 0;
        while(位置<行.Length&&(行[位置]==' '||行[位置]=='\t')) {
            位置++;
        }
        return 行.Substring(0,位置);
    }
    /// <summary>
    /// 1 つの型に属するインターセプト対象群をまとめて <c>internal static class</c> ブロックへ出力する。
    /// <br/>アルゴリズム:
    /// <list type="number">
    ///   <item><description><see cref="型スタック取得"/> でネスト型の階層スタックを取得し、外側から順に <c>internal static class</c> を開く。</description></item>
    ///   <item><description>各ターゲットについて <see cref="ローカル傍受メソッド本体構築"/> を試みる。成功すれば <c>[InterceptsLocation]</c> 付きメソッドを出力する。</description></item>
    ///   <item><description>成功しても、本体にラムダの中の書き写せない式(例外の式)が残れば診断を出す。ビュー・関数の本体から取り込んだものは FLINQ007 にして差し替えを出さず、それ以外は FLINQ002 の警告にする。</description></item>
    ///   <item><description>本体構築に失敗した場合は Fragment 未対応か展開不能かを判別し、いずれも例外 throw を生成して FLINQ002 警告を発行する（静かなフォールバックは作らない）。</description></item>
    ///   <item><description>例外が発生した場合も同様に例外 throw コードを生成し、同一メソッドへの二重出力は <c>emittedMethodNames</c> で抑制する。</description></item>
    ///   <item><description>UnsafeAccessor 宣言はクラス直下に出力し、型スタックを逆順に閉じる。</description></item>
    /// </list>
    /// </summary>
    private static string インターセプター型ソース構築(ImmutableArray<Linq傍受対象型> targets,List<Diagnostic> diagnostics,List<OptimizationTraceDocument> traceDocuments,List<ExecutionPlanDraft> planDrafts) {
        var builder = new StringBuilder();
        var typeStack = 型スタック取得(targets[0].EnclosingType);
        var interceptorTypeName = string.Join("_",typeStack.Select(static type => SanitizeIdentifier(type.Name)));
        builder.AppendLine($"internal static partial class {interceptorTypeName} {{");

        var emittedMethodNames = new HashSet<string>(StringComparer.Ordinal);
        var emittedUnsafeAccessors = new HashSet<string>(StringComparer.Ordinal);
        foreach(var target in targets) {
            var hasRelationBatch=target.IsLocalMethodInterception&&target.Method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is{} declaration&&
                RelationalAssignmentLowering.ContainsBatch(declaration,target.SemanticModel.Compilation.GetSemanticModel(declaration.SyntaxTree));
            var declarationLocation=target.Method.Locations.FirstOrDefault()??target.Invocation.GetLocation();
            // [中間値] 匿名型を名前のある構造体へ置き換えると、null・参照の同一性・文字列表現・既定値の意味が変わる。
            // それを観測するメソッドは差し替えず、元の System.Linq の経路で動かし、理由を生成コードに残す。
            if(target.IsLocalMethodInterception&&target.OptimizeLinq
                &&!AnonymousTupleRegistry.IsSafeTarget(target,out var anonymousReason)){
                if(hasRelationBatch){diagnostics.Add(Diagnostic.Create(RelationalAssignmentLowering.InvalidBatch,declarationLocation,anonymousReason));}
                builder.AppendLine($"    // [中間値/元の経路] {target.Method.ToDisplayString()}: {anonymousReason}");
                continue;
            }
            var state=new GenerationState(target);
            state.EmittedUnsafeAccessors.UnionWith(emittedUnsafeAccessors);
            var pipeline=new GenerationPipeline(state);
            var fragmentBuilder=new LinqFragmentBuilder(pipeline);
            // [書き写せない式] ラムダの中の呼び出しを例外の式に置き換えた箇所を、この傍受メソッドの生成の間だけ記録する。
            var 書き写せない式=ExpressionInlineFailures.Begin();
            try {
                if(target.IsLocalMethodInterception) {
                    var ローカル静的メソッド群 = string.Empty;
                    var ローカル本体 = string.Empty;
                    var builtLocalMethodBody = target.OptimizeLinq
                        ? fragmentBuilder.TryBuild(target,out ローカル静的メソッド群,out ローカル本体,state.EmittedUnsafeAccessors)
                        : TryBuildCounterOnlyLocalMethodBody(state,target,out ローカル静的メソッド群,out ローカル本体,state.EmittedUnsafeAccessors);
                    if(hasRelationBatch&&!builtLocalMethodBody){
                        diagnostics.Add(Diagnostic.Create(RelationalAssignmentLowering.InvalidBatch,declarationLocation,"AssignRelations を含むメソッドの本体を生成できません。"));
                        continue;
                    }
                    if(builtLocalMethodBody) {
                        ローカル静的メソッド群=型パラメーター制約を付ける(ローカル静的メソッド群,target);
                        // [計測点] 目印付きの本体は計測版の組み立てにだけ渡す。通常版・実行計画・ハッシュは目印のない本体で作る。
                        var 目印付き本体 = ローカル本体;
                        ローカル本体=QueryProbeMarkers.Strip(ローカル本体);
                        var 目印付き補助処理=ローカル静的メソッド群;
                        ローカル静的メソッド群=QueryProbeMarkers.Strip(ローカル静的メソッド群);
                        // ビュー・関数の中で書き写せなかった呼び出しは、実行時へ回さずコンパイルエラーにする(差し替えも出さない。設計 I9)。
                        if(ビュー関数の書き写せない式を報告する(target,書き写せない式,ローカル静的メソッド群+"\n"+ローカル本体,diagnostics)){
                            continue;
                        }
                        if(非公開の型を報告する(target,ローカル静的メソッド群+"\n"+ローカル本体,diagnostics)){
                            continue;
                        }else{
                        }
                        var 書き出し開始=builder.Length;
                        if(!string.IsNullOrWhiteSpace(ローカル静的メソッド群)) {
                            インデント付き追記(builder,ローカル静的メソッド群,"    ");
                        }
                        // [注釈] 元のソースの位置・入力の識別・設定・方針を、生成した傍受メソッドの前に残す(Debug では計画も定数で持つ)。
                        GeneratedExecutionAnnotations.MethodPlan(builder,target,(state.Trace??new OptimizationTraceCollector(target.Method.ToDisplayString())).CreateDocument());
                        インターセプターXmlコメント追加(builder,target);
                        var planAttributes=new StringBuilder();
                        var previousPlanCount=planDrafts.Count;
                        ExecutionPlanWriter.Append(planAttributes,target,state,ローカル本体,目印付き本体,目印付き補助処理,planDrafts,out var profileBinding);
                        if(target.Configuration.EmitOptimizationStages){
                            WriteOptimizationStageMethods(builder,target,state,ローカル本体,目印付き本体,目印付き補助処理,planDrafts,previousPlanCount,profileBinding);
                        }
                        if(QueryProfileSource.Write(builder,target,state,ローカル本体,目印付き本体,planAttributes.ToString(),profileBinding,out var profileName)){
                            planDrafts[planDrafts.Count-1]=planDrafts[planDrafts.Count-1] with{ProfiledMethodName=profileName};
                            書き出した例外の式を警告する(builder,書き出し開始,target,diagnostics);
                            continue;
                        }
                        builder.Append(planAttributes);
                        builder.AppendLine("    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
                        builder.AppendLine($"    {target.InterceptsLocationAttributeText}");
                        var asyncModifier=target.Method.IsAsync?"async ":string.Empty;
                        builder.AppendLine($"    public static {asyncModifier}{target.ReturnTypeName} {target.MethodName}{target.MethodTypeParameterList}({target.InterceptorParameterList}){target.TypeParameterConstraintClause} {{");
                        if(QueryProfileSource.Available(target)){builder.AppendLine("        global::Seamless.Execution.QueryProfiler.Current?.Report(global::Seamless.Execution.QueryProfileDiagnostic.UnsupportedQueryShape);");}
                        インデント付き追記(builder,ローカル本体,"        ");
                        builder.AppendLine("    }");
                        builder.AppendLine();
                        書き出した例外の式を警告する(builder,書き出し開始,target,diagnostics);
                        continue;
                    }

                    // ビュー・関数を呼び出し側へ取り込めなかった。実行時へ回さずコンパイルエラーにする(差し替えも出さない)。
                    if(state.InlineFailures.Count>0){
                        var inlineLocation=target.Method.Locations.FirstOrDefault()??target.Invocation.GetLocation();
                        foreach(var failure in state.InlineFailures){
                            diagnostics.Add(Diagnostic.Create(ビュー関数展開失敗Descriptor,inlineLocation,target.Method.Name,failure.Site,failure.Member,failure.Reason));
                        }
                        continue;
                    }
                    // ビュー・関数を読むメソッドの本体を組み立てられなかった。取り込みに成功していても、実行時の例外の本体にせずコンパイルエラーにする(設計 I9)。
                    var unsupportedNames=GenerationPipeline.未対応Enumerableメソッド一覧取得(target);
                    var buildFailure=string.Empty;
                    if(unsupportedNames.Count>0){
                        buildFailure="対応していない演算があります: "+string.Join(", ",unsupportedNames)+"。";
                    }else if(state.FailureReason is{Length:>0} failureReason){
                        buildFailure="理由: "+failureReason+"。";
                    }
                    if(ビュー関数を読むメソッドの失敗を報告する(target,"メソッドの本体を組み立てられません。"+buildFailure,diagnostics)){
                        continue;
                    }
                    インターセプターXmlコメント追加(builder,target);
                    builder.AppendLine("    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
                    builder.AppendLine($"    {target.InterceptsLocationAttributeText}");
                    builder.AppendLine($"    public static {target.ReturnTypeName} {target.MethodName}{target.MethodTypeParameterList}({target.InterceptorParameterList}){target.TypeParameterConstraintClause} {{");
                    if(unsupportedNames is { Count:>0 } unsupportedMethods) {
                        var loc1 = target.Method.Locations.FirstOrDefault()??target.Invocation.GetLocation();
                        diagnostics.Add(Diagnostic.Create(展開失敗警告Descriptor,loc1,target.Method.Name));
                        インデント付き追記(builder,RenderUnsupportedLocalMethodBody(unsupportedMethods),"        ");
                    } else {
                        var loc2 = target.Method.Locations.FirstOrDefault()??target.Invocation.GetLocation();
                        diagnostics.Add(Diagnostic.Create(展開失敗警告Descriptor,loc2,target.Method.Name));
                        インデント付き追記(builder,RenderUninlineableLocalMethodBody(target, state.FailureReason),"        ");
                    }
                    builder.AppendLine("    }");
                    builder.AppendLine();
                }
            } catch(Exception ex) {
                if(hasRelationBatch){
                    diagnostics.Add(Diagnostic.Create(RelationalAssignmentLowering.InvalidBatch,declarationLocation,"AssignRelations を含むメソッドの生成中にエラーが発生しました。"));
                    continue;
                }
                if(emittedMethodNames.Contains(target.MethodName)) {
                    continue;
                }
                // 生成器の中の例外でも、ビュー・関数を読むメソッドなら実行時の例外の本体にせずコンパイルエラーにする(設計 I9)。
                if(target.IsLocalMethodInterception
                    &&ビュー関数を読むメソッドの失敗を報告する(target,"メソッドの本体の生成中にエラーが発生しました: "+ex.GetType().Name+" "+ex.Message,diagnostics)){
                    emittedMethodNames.Add(target.MethodName);
                    continue;
                }

                emittedMethodNames.Add(target.MethodName);
                var locEx = target.Method.Locations.FirstOrDefault()??target.Invocation.GetLocation();
                diagnostics.Add(Diagnostic.Create(展開失敗警告Descriptor,locEx,target.Method.Name));
                インターセプターXmlコメント追加(builder,target);
                // 生成器内部の例外は利用者へはメッセージだけを伝える。原因調査のため発生箇所を行コメントに残す。
                builder.AppendLine("    // FLinq展開中の例外: "+ex.GetType().FullName);
                foreach(var frame in (ex.StackTrace??string.Empty).Split('\n').Take(12)) {
                    builder.AppendLine("    //   "+frame.Trim().Replace("\r",string.Empty));
                }
                builder.AppendLine("    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
                builder.AppendLine($"    {target.InterceptsLocationAttributeText}");
                builder.AppendLine($"    public static {target.ReturnTypeName} {target.MethodName}{target.MethodTypeParameterList}({target.InterceptorParameterList}){target.TypeParameterConstraintClause} {{");
                インデント付き追記(builder,RenderUnsupportedDirectMethodBody(target,ex.Message),"        ");
                builder.AppendLine("    }");
                builder.AppendLine();
            }finally{
                書き写せない式.End();
                emittedUnsafeAccessors.UnionWith(state.EmittedUnsafeAccessors);
                if(state.Trace?.CreateDocument() is { } traceDocument){
                    traceDocuments.Add(traceDocument);
                }
            }
        }

        builder.AppendLine("}");
        return builder.ToString();
    }

    /// <summary>
    /// 元のメソッドの型引数を引き継いだ補助の型とメソッドに、元と同じ where を付ける。付けないと、T の演算や new T() を中へ書けない。
    /// </summary>
    private static string 型パラメーター制約を付ける(string code,Linq傍受対象型 target){
        if(target.TypeParameterConstraintClause.Length==0||!全型パラメーター取得(target.Method,out var typeParameters,out _)){
            return code;
        }else{
        }
        const string prefix="class __補助{\n";
        var root=SyntaxFactory.ParseCompilationUnit(prefix+code+"\n}",options:GeneratedExpressionParseOptions);
        var insertions=new List<(int Position,string Text)>();
        foreach(var member in root.DescendantNodes().OfType<MemberDeclarationSyntax>()){
            var (declared,clauses,end)=member switch{
                TypeDeclarationSyntax type=>(type.TypeParameterList,type.ConstraintClauses,type.OpenBraceToken),
                MethodDeclarationSyntax method=>(method.TypeParameterList,method.ConstraintClauses,method.Body?.OpenBraceToken??method.ExpressionBody?.ArrowToken??method.SemicolonToken),
                _=>(null,default,default),
            };
            // 引き継いだ型引数は、いつも先頭に元と同じ順で並ぶ。
            if(declared is null||!declared.Parameters.Take(typeParameters.Length).Select(static parameter=>parameter.Identifier.ValueText)
                .SequenceEqual(typeParameters.Select(static parameter=>parameter.Name))){
                continue;
            }else{
            }
            var missing=typeParameters.Where(parameter=>!clauses.Any(clause=>clause.Name.Identifier.ValueText==parameter.Name)).ToImmutableArray();
            var added=型パラメーター制約節生成(missing);
            if(added.Length>0){
                insertions.Add((end.SpanStart-prefix.Length,added+" "));
            }else{
            }
        }
        foreach(var (position,text) in insertions.OrderByDescending(static insertion=>insertion.Position)){
            code=code.Insert(position,text);
        }
        return code;
    }

    /// <summary>
    /// ネスト型の外側から内側への順序で型シンボルのリストを返す。
    /// <br/>例: <c>Outer.Inner</c> なら <c>[Outer, Inner]</c>。
    /// <br/><c>ContainingType</c> を辿りながらスタックに積み、最後に Reverse することで外→内の順にする。
    /// </summary>
    private static List<INamedTypeSymbol> 型スタック取得(INamedTypeSymbol type) {
        var stack = new List<INamedTypeSymbol>();
        for(INamedTypeSymbol? current = type;current is not null;current=current.ContainingType) {
            stack.Add(current);
        }
        stack.Reverse();
        return stack;
    }

    /// <summary>
    /// 元の型の名前空間を <c>Intercept.{originalNs}</c> へ変換する。
    /// グローバル名前空間の型は <c>Intercept</c> のみ。
    /// インターセプターを別名前空間に置くことで、元コードと名前が衝突しない。
    /// </summary>
    private static string インターセプト名前空間取得(INamedTypeSymbol type) {
        var originalNamespace = type.ContainingNamespace is { IsGlobalNamespace: false } ns
            ? ns.ToDisplayString()
            : string.Empty;
        return string.IsNullOrWhiteSpace(originalNamespace)
            ? "Intercept"
            : $"Intercept.{originalNamespace}";
    }

    /// <summary>
    /// ソースファイルのパスからインターセプター生成ファイルの HintName（<c>{FileName}.g.cs</c>）を返す。
    /// ファイル名が空の場合は <c>Unknown.g.cs</c> にフォールバックする。
    /// <see cref="SanitizeIdentifier"/> で C# 識別子として使えない文字を <c>_</c> に置換する。
    /// </summary>
    private static string インターセプターHintName取得(string sourcePath) {
        if(string.IsNullOrWhiteSpace(sourcePath)) {
            return "Unknown.g.cs";
        }
        //同名ファイルが別ディレクトリに存在しても hintName が衝突しないよう、フルパスから生成する
        return $"{SanitizeIdentifier(sourcePath)}.g.cs";
    }

    /// <summary>
    /// インターセプターメソッドの直前に XML doc コメントを追加する。
    /// 型が公開アクセス可能な場合は <c>&lt;see cref="Type"/&gt;</c> でクラスへのリンクを生成し、
    /// そうでない場合は <c>&lt;c&gt;</c> タグのみで完全修飾名を表示する。
    /// private メソッドへの <c>&lt;see cref&gt;</c> は Roslyn が解決できず CS1574 になるため、
    /// メソッド名は常に <c>&lt;c&gt;</c> タグで出力する。
    /// </summary>
    private static void インターセプターXmlコメント追加(StringBuilder builder,Linq傍受対象型 target) {
        var method = target.Method;
        var methodName = Xmlテキストエスケープ(method.Name);
        string content;
        if(型が公開アクセス可能か(method.ContainingType)) {
            var typeCref = Xml属性値エスケープ(method.ContainingType.ToDisplayString(cref形式));
            content=$"<c>{methodName}()</c> in <see cref=\"{typeCref}\"/>";
        } else {
            var fqn = Xmlテキストエスケープ(メソッドCref構築(method));
            content=$"<c>{fqn}</c>";
        }
        builder.AppendLine($"    /// <summary>Intercepts {content}.</summary>");
    }

    private static bool 型が公開アクセス可能か(INamedTypeSymbol type) {
        for(var t = type;t is not null;t=t.ContainingType) {
            if(t.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal)) {
                return false;
            }
        }
        return true;
    }

    private static string メソッドCref構築(IMethodSymbol method) {
        var containingType = method.ContainingType.ToDisplayString(cref形式);
        var parameters = string.Join(",",method.Parameters.Select(static parameter => parameter.Type.ToDisplayString(cref形式)));
        return $"{containingType}.{method.Name}({parameters})";
    }

    private static string Xml属性値エスケープ(string text) =>
        text
            .Replace("&","&amp;",StringComparison.Ordinal)
            .Replace("\"","&quot;",StringComparison.Ordinal)
            .Replace("<","&lt;",StringComparison.Ordinal)
            .Replace(">","&gt;",StringComparison.Ordinal);

    private static string Xmlテキストエスケープ(string text) =>
        text
            .Replace("&","&amp;",StringComparison.Ordinal)
            .Replace("<","&lt;",StringComparison.Ordinal)
            .Replace(">","&gt;",StringComparison.Ordinal);
    private const string 例外の式の呼び出し="global::Seamless.Linq.GeneratedCodeHelpers.UnsupportedLinqExpansion(";

    /// <summary>
    /// 傍受するメソッドがビュー・関数(DB の入口への拡張メンバー)を読んでいれば、組み立ての失敗を FLINQ007 として報告して true を返す。
    /// 呼び出し側は差し替えを出さない(元の呼び出しのまま組み立ては止まる)。読んでいなければ何もせず false(従来どおり FLINQ002)。
    /// </summary>
    private static bool ビュー関数を読むメソッドの失敗を報告する(Linq傍受対象型 target,string reason,List<Diagnostic> diagnostics) {
        if(target.Method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not MethodDeclarationSyntax declaration) {
            return false;
        }
        var model = target.SemanticModel.Compilation.GetSemanticModel(declaration.SyntaxTree);
        if(!MemberBodyInlining.TryFindDatabaseQueryMember(declaration,model,out var member,out var site)) {
            return false;
        }
        var callerLocation = target.Method.Locations.FirstOrDefault()??target.Invocation.GetLocation();
        diagnostics.Add(Diagnostic.Create(ビュー関数展開失敗Descriptor,callerLocation,(IEnumerable<Location>)new[]{site.GetLocation()},
            target.Method.Name,NormalizeExpressionText(site.ToString()),member.ToDisplayString(),reason));
        return true;
    }

    /// <summary>
    /// 最後に出力する本体に残った「書き写せない式」のうち、ビュー・関数(IReader への拡張メンバー)の本体から取り込んだものを FLINQ007 にする。
    /// 1つでも報告したら true を返す(呼び出し側は差し替えを出さない)。
    /// <br/>ビューの本体から取り込んだ呼び出しには、元のソースの位置の注釈(<see cref="PlanSourceLocation"/>)が付いている。
    /// その位置から元のソースの宣言をたどり、ビュー・関数かどうかを決める。注釈が無いものは呼び出し側のメソッドの式として扱う(FLINQ002)。
    /// </summary>
    private static bool ビュー関数の書き写せない式を報告する(Linq傍受対象型 target,ExpressionInlineFailures recorder,string generated,List<Diagnostic> diagnostics) {
        var reported = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var callerLocation = target.Method.Locations.FirstOrDefault()??target.Invocation.GetLocation();
        foreach(var failure in recorder.Records) {
            if(generated.IndexOf(failure.Marker,StringComparison.Ordinal)<0) {
                continue;
            }
            if(!TryFindDatabaseQueryBody(failure.Node,target.SemanticModel.Compilation,out var member,out var site)) {
                continue;
            }
            var siteText = NormalizeExpressionText(site.ToString());
            if(!seen.Add(member.ToDisplayString()+"|"+site.SyntaxTree.FilePath+"|"+site.SpanStart)) {
                continue;
            }
            diagnostics.Add(Diagnostic.Create(ビュー関数展開失敗Descriptor,callerLocation,(IEnumerable<Location>)new[]{site.GetLocation()},
                target.Method.Name,siteText,member.ToDisplayString(),
                $"ラムダの中の呼び出し '{failure.MethodName}' を生成コードへ書き写せません。実行時に別の動きへ切り替えません。"));
            reported=true;
        }
        return reported;
    }

    /// <summary>
    /// 書き写せなかった呼び出しが、ビュー・関数の本体から取り込んだものなら、そのメンバーと元のソースの式を返す。
    /// 呼び出し自身か、いちばん近い祖先の位置の注釈を使う。
    /// </summary>
    private static bool TryFindDatabaseQueryBody(SyntaxNode node,Compilation compilation,out ISymbol member,out SyntaxNode site) {
        member=null!;
        site=null!;
        foreach(var current in node.AncestorsAndSelf()) {
            if(!current.HasAnnotations(PlanSourceLocation.AnnotationKind)) {
                continue;
            }
            foreach(var location in PlanSourceLocation.Read(current)) {
                var tree = compilation.SyntaxTrees.FirstOrDefault(item=>string.Equals(item.FilePath,location.Path,StringComparison.Ordinal));
                if(tree is null) {
                    continue;
                }
                var root = tree.GetRoot();
                var span = new Microsoft.CodeAnalysis.Text.TextSpan(location.Start,location.Length);
                if(span.End>root.FullSpan.End) {
                    continue;
                }
                var original = root.FindNode(span,getInnermostNodeForTie:true);
                var declaration = original.AncestorsAndSelf().FirstOrDefault(static item=>item is PropertyDeclarationSyntax or MethodDeclarationSyntax);
                if(declaration is null
                    ||compilation.GetSemanticModel(tree).GetDeclaredSymbol(declaration) is not { } declared
                    ||!MemberBodyInlining.IsDatabaseQueryMember(declared)) {
                    return false;
                }
                member=declared;
                site=original;
                return true;
            }
            return false;
        }
        return false;
    }

    /// <summary>
    /// この傍受メソッドとして書き出した部分に例外の式が残っていれば、FLINQ002 の警告を1つ出す。
    /// ラムダの中の書き写しの失敗に限らず、終端の書き出し(PipelineTerminal の未対応の終端)なども含めて、例外の式を出すなら必ず診断を伴わせる。
    /// </summary>
    private static void 書き出した例外の式を警告する(StringBuilder builder,int start,Linq傍受対象型 target,List<Diagnostic> diagnostics) {
        if(builder.ToString(start,builder.Length-start).IndexOf(例外の式の呼び出し,StringComparison.Ordinal)<0) {
            return;
        }
        var location = target.Method.Locations.FirstOrDefault()??target.Invocation.GetLocation();
        diagnostics.Add(Diagnostic.Create(展開失敗警告Descriptor,location,target.Method.Name));
    }

    /// <summary>
    /// 生成コードに、生成コードからは見えない型の名前が残っていればエラーを出す。呼び出し側は差し替えを出さない。
    /// 非公開の型の名前を書けるのはその型を宣言した型の中だけなので、対象のメソッドを囲む型とその基底型の中だけを調べる。
    /// </summary>
    private static bool 非公開の型を報告する(Linq傍受対象型 target,string generated,List<Diagnostic> diagnostics) {
        var code=System.Text.RegularExpressions.Regex.Replace(generated,"//[^\n]*",string.Empty);
        for(var outer=target.Method.ContainingType;outer is not null;outer=outer.ContainingType){
            for(var declaring=outer;declaring is not null;declaring=declaring.BaseType){
                foreach(var nested in declaring.GetTypeMembers()){
                    if(IsVisibleFromGeneratedCode(nested)){
                        continue;
                    }else{
                    }
                    var name=nested.ToDisplayString(完全修飾形式.WithGenericsOptions(SymbolDisplayGenericsOptions.None));
                    if(System.Text.RegularExpressions.Regex.IsMatch(code,System.Text.RegularExpressions.Regex.Escape(name)+@"(?!\w)")){
                        var location=target.Method.Locations.FirstOrDefault()??target.Invocation.GetLocation();
                        diagnostics.Add(Diagnostic.Create(非公開の型Descriptor,location,target.Method.Name,nested.ToDisplayString()));
                        return true;
                    }else{
                    }
                }
            }
        }
        return false;
    }

    private static string RenderUnsupportedLocalMethodBody(IReadOnlyList<string> unsupportedMethods) {
        // Fragment クラスが存在しない Enumerable メソッドは、元実装へ黙って戻さず例外にする。
        // これにより「intercept 対象だったが未対応だった」ことを生成コードと実行時の両方で確認できる。
        var methodList = string.Join(", ",unsupportedMethods);
        return $"throw global::Seamless.Linq.GeneratedCodeHelpers.UnsupportedLinqExpansion(\"local method interception\",\"System.Linq.Enumerable methods without Fragment implementations: {methodList}.\");";
    }
    private static string RenderUninlineableLocalMethodBody(Linq傍受対象型 target, string? failureReason = null) {
        // Fragment クラス名は存在しても、source 形状や delegate 形状の都合で最終的に再構成できないことがある。
        // その場合も静かに元実装へ戻さず失敗を見える化する。
        var methodName = target.Method.ToDisplayString(完全修飾形式)
            .Replace("\\","\\\\",StringComparison.Ordinal)
            .Replace("\"","\\\"",StringComparison.Ordinal);
        return $"throw global::Seamless.Linq.GeneratedCodeHelpers.UnsupportedLinqExpansion(\"{methodName}\",\"{failureReason ?? "Forwarding is disabled for methods that contain System.Linq.Enumerable calls."}\");";
    }
    private static string RenderUnsupportedDirectMethodBody(Linq傍受対象型 target,string? detail = null) {
        var methodName = target.Method.ReducedFrom?.ToDisplayString(完全修飾形式)??target.Method.ToDisplayString(完全修飾形式);
        var message = $"Direct interception could not inline '{methodName}' inside '{target.ContainingMethodName}'.";
        if(!string.IsNullOrWhiteSpace(detail)) {
            message=$"{message} {detail}";
        }
        message=message
            .Replace("\\","\\\\",StringComparison.Ordinal)
            .Replace("\"","\\\"",StringComparison.Ordinal)
            .Replace("\r","\\r",StringComparison.Ordinal)
            .Replace("\n","\\n",StringComparison.Ordinal);
        return $"throw global::Seamless.Linq.GeneratedCodeHelpers.UnsupportedLinqExpansion(\"{target.Method.Name}\",\"{message}\");";
    }
}
