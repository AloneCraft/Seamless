using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

/// <summary>
/// FuncFragment群から抽出したclosureの順序付き描画情報です。
/// キャプチャ、事前評価する変数、デリゲートの順で並べ、各種別で最初の同名要素を採用します。
/// </summary>
internal sealed class ClosureRenderPlan {
    private ClosureRenderPlan(
        ImmutableArray<(string Name,string TypeName)> captures,
        ImmutableArray<HoistedLocal> hoistedLocals,
        ImmutableArray<FuncFragment> delegates) {
        this.Captures=captures;
        this.HoistedLocals=hoistedLocals;
        this.Delegates=delegates;
    }

    internal ImmutableArray<(string Name,string TypeName)> Captures { get; }
    internal ImmutableArray<HoistedLocal> HoistedLocals { get; }
    internal ImmutableArray<FuncFragment> Delegates { get; }

    private static readonly ClosureRenderPlan Empty = new([],[],[]);

    internal static ClosureRenderPlan Create(params FuncFragment[] funcs) {
        ImmutableArray<(string Name,string TypeName)>.Builder? captures=null;
        ImmutableArray<HoistedLocal>.Builder? locals=null;
        ImmutableArray<FuncFragment>.Builder? delegates=null;
        HashSet<string>? captureNames=null,localNames=null,delegateNames=null;
        foreach(var func in funcs) {
            foreach(var capture in func.CapturedLocals) {
                Add(ref captures,ref captureNames,capture.Name,capture);
            }
            foreach(var local in func.HoistedLocals) {
                Add(ref locals,ref localNames,local.Name,local);
            }
            if(func.ClosureDelegateName is{} name) {
                Add(ref delegates,ref delegateNames,name,func);
            }
        }
        if(captures is null&&locals is null&&delegates is null){return Empty;}
        return new(captures?.ToImmutable()??[],locals?.ToImmutable()??[],delegates?.ToImmutable()??[]);

        static void Add<T>(ref ImmutableArray<T>.Builder? items,ref HashSet<string>? names,string name,T item) {
            if((names??=new(StringComparer.Ordinal)).Add(name)){
                (items??=ImmutableArray.CreateBuilder<T>(1)).Add(item);
            }
        }
    }

    internal IEnumerable<string> ArgumentExpressions() {
        foreach(var capture in this.Captures) {
            yield return capture.Name;
        }
        foreach(var hoistedLocal in this.HoistedLocals) {
            yield return hoistedLocal.RenderInitializer();
        }
        foreach(var func in this.Delegates) {
            yield return func.DelegateConstructorArg!;
        }
    }

    internal string MethodParameterSuffix() => this==Empty ? string.Empty : Suffix(this.ParameterDeclarations());
    internal string ArgumentsSuffix() => this==Empty ? string.Empty : Suffix(this.ArgumentExpressions());
    internal string ConstructorBodyArguments() => this==Empty ? string.Empty : Suffix(this.FieldNames("this."));
    internal string FactoryArguments() => this==Empty ? string.Empty : Suffix(this.FieldNames(""));

    private static string Suffix(IEnumerable<string> arguments) {
        var value=string.Join(", ",arguments);
        return value.Length==0 ? string.Empty : ", "+value;
    }

    private IEnumerable<string> FieldNames(string prefix) {
        foreach(var capture in this.Captures){yield return prefix+capture.Name;}
        foreach(var local in this.HoistedLocals){yield return prefix+local.Name;}
        foreach(var func in this.Delegates){yield return prefix+func.DelegateFieldName;}
    }

    internal string HoistedLocalDeclarations() => this.HoistedLocals.IsEmpty ? string.Empty :
        string.Join("\n",this.HoistedLocals.Select(static local =>
            $"{local.TypeName} {local.Name}={local.RenderInitializer()};"));

    internal string StaticDelegateLocalDeclarations() => this.Delegates.IsEmpty ? string.Empty :
        string.Join("\n",this.Delegates.Select(static func =>
            $"{func.DelegateTypeName} {func.DelegateFieldName}={func.DelegateConstructorArg};"));

    private IEnumerable<string> ParameterDeclarations() {
        foreach(var capture in this.Captures) {
            yield return $"{capture.TypeName} {capture.Name}";
        }
        foreach(var hoistedLocal in this.HoistedLocals) {
            yield return $"{hoistedLocal.TypeName} {hoistedLocal.Name}";
        }
        foreach(var func in this.Delegates) {
            yield return $"{func.DelegateTypeName} {func.DelegateFieldName}";
        }
    }
}
