using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

[Flags]
internal enum LinqOptimizations {
    None = 0,
    Rewrite = 1,
    PipelineFusion = 2,
    PredicatePushdown = 4,
    ProjectionMerge = 8,
    All = Rewrite|PipelineFusion|PredicatePushdown|ProjectionMerge,
}

internal enum LinqConvergenceMode{
    Legacy,
    GlobalFixedPoint,
}
public sealed partial class FLinqIncrementalGenerator {
    private static readonly DiagnosticDescriptor 署名生成不能Descriptor = new(
        id: "FLINQ005",
        title: "generic interceptor署名を生成できません",
        messageFormat: "'{0}' のgeneric interceptor署名を合法に再現できません: {1}",
        category: "Tsavorite.Performance",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "外側から内側までの型パラメーターまたはwhere制約を生成コードから参照できないため、明示的に[LinqIntercept(false)]でopt-outしない限りビルドを禁止します.",
        customTags: new[] { WellKnownDiagnosticTags.NotConfigurable });

    internal static readonly SymbolDisplayFormat 完全修飾形式 = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Included,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers|SymbolDisplayMiscellaneousOptions.ExpandNullable
            |SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier
            |SymbolDisplayMiscellaneousOptions.UseSpecialTypes);
    internal static readonly SymbolDisplayFormat cref形式 = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers|SymbolDisplayMiscellaneousOptions.UseSpecialTypes);
    private static readonly ConditionalWeakTable<Compilation,System.Collections.Concurrent.ConcurrentDictionary<IMethodSymbol,ローカルメソッドLinq解析結果>> ローカルメソッドLinq解析キャッシュ = new();

    // LINQ インターセプト対象メソッドで展開に失敗し、生成コードが例外を throw する形になるとき発行する警告。
    // これにより「インターセプトはされたが展開できなかった」ことをコンパイル時に検出できる。
    // 警告が出ない = 全 LINQ 呼び出しがインライン展開されている ことを確認するために使う。
    // FLinq expansion rule:
    // - Intercepted System.Linq calls must be expanded by fragments or direct terminal code.
    // - Silent forwarding/fallback to System.Linq is forbidden for [LinqIntercept(true)] targets.
    // - When expansion is impossible, emit this warning and generate a runtime exception through
    //   GeneratedCodeHelpers.UnsupportedLinqExpansion.
    // 例外の式を出すなら必ずこの警告(ビュー・関数の中なら FLINQ007)を伴わせる。メソッド全体を展開できない場合だけでなく、
    // ラムダの中の呼び出しを書き写せない場合や、書き出した本体に例外の式が残る場合も含む(ExpressionInlineFailures)。
    private static readonly DiagnosticDescriptor 展開失敗警告Descriptor = new(
        id: "FLINQ002",
        title: "LINQ インターセプト展開失敗",
        messageFormat: "'{0}' の LINQ 呼び出しをインライン展開できませんでした。実行時に例外が発生します。未対応メソッドまたはデリゲートパターンが含まれている可能性があります。",
        category: "Tsavorite.Performance",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "対象メソッド内の LINQ 呼び出しをインライン展開できなかったため、生成されたインターセプターコードは実行時に例外を発生させます。Fragment 未実装のメソッド、または未対応のデリゲートパターンが含まれている可能性があります.");
    private static readonly DiagnosticDescriptor フォールバック警告Descriptor = new(
        id: "FLINQ004",
        title: "LINQ 最適化フォールバック",
        messageFormat: "'{0}' は {1} を含んでいるため、標準の System.Linq へ安全にフォールバックしました。ゼロアロケーション化するには展開リファクタリングメニュー等の使用を検討してください。",
        category: "Tsavorite.Performance",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "対象メソッドは yield return または await などの非インライン構文を含むため、FLinq のインラインゼロアロケーション最適化から除外され、素の System.Linq にフォールバックしました.");
    // 生成コードは元の型の外に置くので、private・protected・file の型の名前を書けない。生成コードのコンパイルエラーにせず、理由を示す。
    private static readonly DiagnosticDescriptor 非公開の型Descriptor = new(
        id: "FLINQ009",
        title: "非公開の型を使う LINQ は展開できません",
        messageFormat: "'{0}' の LINQ を展開した生成コードから、非公開の型 '{1}' を参照できません。型を internal にするか、メソッドに [LinqIntercept(false)] を付けてください。",
        category: "Tsavorite.Performance",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "生成コードは元の型の外に置くため、private・protected・file の型の名前を書けません.",
        customTags: new[] { WellKnownDiagnosticTags.NotConfigurable });
    // ビュー・関数(DB の IReader への拡張メンバー)を呼び出し側へ取り込めなかったときのエラー。展開せずに実行時へ回すことはしない(設計 I9)。
    // 本体を取り込めない場合と、取り込んだ本体のラムダの中の呼び出しを生成コードへ書き写せない場合の両方で出し、差し替えは出さない。
    private static readonly DiagnosticDescriptor ビュー関数展開失敗Descriptor = new(
        id: "FLINQ007",
        title: "ビュー・関数を呼び出し側へ展開できません",
        messageFormat: "'{0}' の中の '{1}'({2})を呼び出し側へ展開できません。{3}",
        category: "Tsavorite.Performance",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "ビューと関数は呼び出し側で展開します。展開できない呼び出しはコンパイルエラーになります.");
    private static readonly DiagnosticDescriptor RegistryConsistencyDescriptor = new(
        id: "FLINQ006",
        title: "FLinq Operator Registry 不整合",
        messageFormat: "{0}",
        category: "Tsavorite.Performance",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Generator内部のOperator Registryに重複、Priority、Factory型、Coverage、Capabilityの不整合があります.",
        customTags: new[] { WellKnownDiagnosticTags.NotConfigurable });
    internal sealed class ローカルメソッドLinq解析結果(bool hasEnumerableCall,ImmutableArray<string> unsupportedMethods,bool hasAnonymousTypeLinq) {
        public static readonly ローカルメソッドLinq解析結果 Empty = new(false,ImmutableArray<string>.Empty,false);
        public bool HasEnumerableCall { get; } = hasEnumerableCall;
        public ImmutableArray<string> UnsupportedMethods { get; } = unsupportedMethods;
        /// <summary>
        /// メソッド本体内の LINQ 呼び出しに匿名型が含まれる場合 true。
        /// 匿名型は生成メソッドの署名に出せないため完全なフラグメント最適化ができず、
        /// 該当 LINQ 呼び出しは IEnumerable&lt;T&gt; 汎用ヘルパーへ委譲する部分最適化になる。
        /// ValueTuple や struct record を使えば完全最適化が可能になるため、
        /// この値が true のとき、ValueTupleへの変換と外部利用の有無を確認する。
        /// </summary>
        public bool HasAnonymousTypeLinq { get; } = hasAnonymousTypeLinq;
    }
    internal sealed class Linq傍受対象型(string identifier,string containingMethodName,string interceptsLocationAttributeText,IMethodSymbol method,IMethodSymbol templateMethod,InvocationExpressionSyntax invocation,INamedTypeSymbol enclosingType,SemanticModel semanticModel,InterceptParameterSpec[] parameters,LinqGenerationConfiguration configuration,ローカルメソッドLinq解析結果? linqAnalysis = null,string? sourceElementTypeName = null,string[]? methodTypeParameterNames = null,string? typeParameterConstraintClause = null,bool isLocalMethodInterception = false,bool optimizeLinq = true,bool counterInstrumentation = false):IEquatable<Linq傍受対象型> {
        public bool Equals(Linq傍受対象型? other) {
            if(other is null) return false;
            if(ReferenceEquals(this,other)) return true;
            return string.Equals(this.InterceptsLocationAttributeText,other.InterceptsLocationAttributeText,StringComparison.Ordinal)
                &&this.OptimizeLinq==other.OptimizeLinq&&this.CounterInstrumentation==other.CounterInstrumentation
                &&this.Configuration==other.Configuration;
        }
        public override bool Equals(object? obj) => obj is Linq傍受対象型 other&&this.Equals(other);
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(this.InterceptsLocationAttributeText);
        private string Identifier { get; } = identifier;
        public string ContainingMethodName { get; } = containingMethodName;
        public string InterceptsLocationAttributeText { get; } = interceptsLocationAttributeText;
        public IMethodSymbol Method { get; } = method;
        internal IMethodSymbol? StandaloneView { get; init; }
        private IMethodSymbol TemplateMethod { get; } = templateMethod;
        public InvocationExpressionSyntax Invocation { get; } = invocation;
        public string SourcePath => this.Invocation.SyntaxTree.FilePath;
        public INamedTypeSymbol EnclosingType { get; } = enclosingType;
        public SemanticModel SemanticModel { get; } = semanticModel;
        private InterceptParameterSpec[] Parameters { get; } = parameters;
        public ローカルメソッドLinq解析結果 LinqAnalysis { get; } = linqAnalysis??ローカルメソッドLinq解析結果.Empty;
        private string? ExplicitSourceElementTypeName { get; } = sourceElementTypeName;
        // 含有型の型パラメータ＋メソッド自身の型パラメータ（全型パラメーター取得 の結果）。
        // 傍受メソッド本体の再構成中、補助 struct を <T> でパラメータ化するために
        // GenerationState 経由で対象単位の明示状態として参照される。
        public string[] MethodTypeParameters { get; } = methodTypeParameterNames??Array.Empty<string>();
        // 傍受メソッドに付ける where 制約節（例: " where T : notnull"）。含有型がジェネリックのとき使う。
        public string TypeParameterConstraintClause { get; } = typeParameterConstraintClause??string.Empty;
        public bool IsLocalMethodInterception { get; } = isLocalMethodInterception;
        public bool OptimizeLinq { get; } = optimizeLinq;
        public LinqGenerationConfiguration Configuration { get; } = configuration;
        public LinqOptimizations Optimizations => this.Configuration.Optimizations;
        public LinqConvergenceMode ConvergenceMode=>this.Configuration.ConvergenceMode;
        public bool EmitOptimizationTrace=>this.Configuration.EmitOptimizationTrace;
        public bool CounterInstrumentation { get; } = counterInstrumentation;
        private string SourceElementTypeName {
            get {
                if(!string.IsNullOrWhiteSpace(this.ExplicitSourceElementTypeName)) {
                    return this.ExplicitSourceElementTypeName!;
                }
                if(this.Method.TypeArguments.Length>0) {
                    return this.Method.TypeArguments[0].ToDisplayString(完全修飾形式);
                }
                var parameters = this.TemplateMethod.Parameters;
                if(parameters.Length==0
                    ||parameters[0].Type is not INamedTypeSymbol sourceType
                    ||sourceType.TypeArguments.Length!=1) {
                    throw new InvalidOperationException($"Could not determine source element type for '{this.TemplateMethod.ToDisplayString(完全修飾形式)}'.");
                }
                return sourceType.TypeArguments[0].ToDisplayString(完全修飾形式);
            }
        }
        public string ReturnTypeName => this.Method.ReturnsVoid ? "void" : this.Method.ReturnType.ToDisplayString(完全修飾形式);
        public string InterceptorParameterList {
            get {
                if(this.IsLocalMethodInterception) {
                    var parameters = new List<string>();
                    if(!this.Method.IsStatic) {
                        parameters.Add($"this {this.Method.ContainingType.ToDisplayString(完全修飾形式)} @this");
                    }
                    parameters.AddRange(this.Parameters.Select(static parameter => parameter.Declaration));
                    return string.Join(", ",parameters);
                }
                return $"this global::System.Collections.Generic.IEnumerable<{this.SourceElementTypeName}> source{this.MethodParameterList}";
            }
        }
        private string MethodParameterList => this.Parameters.Length==0
            ? string.Empty
            : ", "+string.Join(", ",this.Parameters.Select(static parameter => parameter.Declaration));
        public string MethodTypeParameterList => this.MethodTypeParameters.Length==0
            ? string.Empty
            : "<"+string.Join(", ",this.MethodTypeParameters)+">";
        public string MethodName => $"{(this.OptimizeLinq ? "OptimizedLinq" : "MeasuredLinq")}_{this.Identifier}";
    }
    internal sealed record Linq傍受探索結果(Linq傍受対象型? Target,Diagnostic? Diagnostic);
    internal sealed class InterceptParameterSpec(string name,string typeName,RefKind refKind = RefKind.None) {
        private string Name { get; } = name;
        private string TypeName { get; } = typeName;
        private RefKind RefKind { get; } = refKind;
        public string Declaration => $"{this.RefKindModifier}{this.TypeName} {this.Name}";
        private string RefKindModifier => this.RefKind switch {
            RefKind.Ref => "ref ",
            RefKind.Out => "out ",
            RefKind.In => "in ",
            _ => string.Empty,
        };
    }
    internal sealed class LambdaSpec(string returnTypeName,string[] parameterTypeNames,string[] parameterNames,string body) {
        public string ReturnTypeName { get; } = returnTypeName;
        public string[] ParameterTypeNames { get; } = parameterTypeNames;
        public string[] ParameterNames { get; } = parameterNames;
        public string Body { get; } = body;
    }
    internal sealed class LinqInterceptTargetComparer:IEqualityComparer<Linq傍受対象型> {
        public static readonly LinqInterceptTargetComparer Instance = new();
        public bool Equals(Linq傍受対象型? x,Linq傍受対象型? y) {
            if(ReferenceEquals(x,y)) {
                return true;
            }
            if(x is null||y is null) {
                return false;
            }
            return x.InterceptsLocationAttributeText==y.InterceptsLocationAttributeText;
        }
        public int GetHashCode(Linq傍受対象型 obj) {
            return StringComparer.Ordinal.GetHashCode(obj.InterceptsLocationAttributeText);
        }
    }
    internal sealed class PerFileInterceptGroup(string sourcePath,ImmutableArray<Linq傍受対象型> targets):IEquatable<PerFileInterceptGroup> {
        public string SourcePath { get; } = sourcePath;
        public ImmutableArray<Linq傍受対象型> Targets { get; } = targets;
        public bool Equals(PerFileInterceptGroup? other) {
            if(other is null) return false;
            if(ReferenceEquals(this,other)) return true;
            if(!string.Equals(this.SourcePath,other.SourcePath,StringComparison.Ordinal)) return false;
            if(this.Targets.Length!=other.Targets.Length) return false;
            for(var i = 0;i<this.Targets.Length;i++) {
                if(!this.Targets[i].Equals(other.Targets[i])) return false;
            }
            return true;
        }
        public override bool Equals(object? obj) => obj is PerFileInterceptGroup other&&this.Equals(other);
        public override int GetHashCode() {
            var hc = StringComparer.Ordinal.GetHashCode(this.SourcePath);
            foreach(var t in this.Targets) {
                hc=(hc*397)^t.GetHashCode();
            }
            return hc;
        }
    }

}
