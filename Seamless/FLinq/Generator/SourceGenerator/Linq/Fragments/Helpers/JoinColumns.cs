using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
namespace Seamless.FLinq.Generator;

/// <summary>
/// 結合の検索表に、相手の行の全部ではなく、結果を作る式が読む列だけをしまう。
/// 列の名前を付けた組にするので、式の「相手.列」は、そのままの文で組の要素を読む。
/// </summary>
internal sealed class JoinColumns{
    /// <summary>しまう値の型。</summary>
    internal string Type{get;}
    /// <summary>相手の行が参照型か。null の行から列を読むと、例外の出る時点が変わる。</summary>
    internal bool IsReference{get;}
    private readonly string[] members;
    private JoinColumns(string type,string[] members,bool isReference){
        this.Type=type;
        this.members=members;
        this.IsReference=isReference;
    }
    /// <summary>相手の行から、しまう値を作る式。</summary>
    internal string Read(string row){
        var values=this.members.Select(member=>$"{row}.{member}").ToList();
        while(values.Count<2){
            values.Add("false");
        }
        return $"({string.Join(",",values)})";
    }
    /// <returns>列を絞れないか、絞っても小さくならないときは null。</returns>
    internal static JoinColumns? Create(InvocationExpressionSyntax join,SemanticModel model){
        if(join.ArgumentList.Arguments[3].Expression is not LambdaExpressionSyntax{Body:ExpressionSyntax body} selector
            ||model.GetSymbolInfo(selector).Symbol is not IMethodSymbol{Parameters.Length:2} method
            ||EvaluationEffectAnalysis.HasWriteInQuery(join,model)
            ||model.GetOperation(body) is not {} operation){
            return null;
        }
        var row=method.Parameters[1];
        var used=new List<ISymbol>();
        foreach(var read in operation.DescendantsAndSelf().OfType<IParameterReferenceOperation>()){
            if(!SymbolEqualityComparer.Default.Equals(read.Parameter,row)){
                continue;
            }
            ISymbol? member=read.Parent switch{
                IPropertyReferenceOperation property when ReferenceEquals(property.Instance,read)&&EvaluationEffectAnalysis.IsAutoProperty(property.Property)=>property.Property,
                IFieldReferenceOperation field when ReferenceEquals(field.Instance,read)=>field.Field,
                _=>null,
            };
            // 列を書いたり、参照で渡したりする式は対象にしない
            if(member is null||!IsRead(read.Parent!)||!CanName(member)){
                return null;
            }
            if(!used.Contains(member,SymbolEqualityComparer.Default)){
                used.Add(member);
            }
        }
        if(row.Type is not INamedTypeSymbol type||used.Count>=StoredFields(type)){
            return null;
        }
        var fields=used.Select(static member=>$"{TypeOf(member).ToDisplayString(Format)} {member.Name}").ToList();
        // 要素が2つより少ない組は書けない
        while(fields.Count<2){
            fields.Add($"bool __unused{fields.Count}");
        }
        return new($"({string.Join(",",fields)})",[..used.Select(static member=>member.Name)],type.IsReferenceType);
    }
    private static readonly SymbolDisplayFormat Format=SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
    private static ITypeSymbol TypeOf(ISymbol member)=>member is IPropertySymbol property?property.Type:((IFieldSymbol)member).Type;
    private static bool IsRead(IOperation member)=>member.Parent switch{
        IAssignmentOperation assignment=>!ReferenceEquals(assignment.Target,member),
        IIncrementOrDecrementOperation or IAddressOfOperation=>false,
        IArgumentOperation argument=>argument.Parameter is {RefKind:RefKind.None},
        // 列が構造体なら、そのメソッドが自分を書き換えることがある
        IInvocationOperation invocation=>!ReferenceEquals(invocation.Instance,member)||TypeOf(member is IPropertyReferenceOperation property?property.Property:((IFieldReferenceOperation)member).Field).IsReferenceType
            ||invocation.TargetMethod.IsReadOnly||invocation.TargetMethod.ContainingType.IsReadOnly,
        _=>true,
    };
    private static bool CanName(ISymbol member){
        var type=TypeOf(member);
        // 大きさの決まった値か文字列だけにする。ほかの参照型は、行ごとしまうときと扱いを変えない
        return !member.IsStatic&&Microsoft.CodeAnalysis.CSharp.SyntaxFacts.IsValidIdentifier(member.Name)
            &&Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetKeywordKind(member.Name)==Microsoft.CodeAnalysis.CSharp.SyntaxKind.None
            &&!member.Name.StartsWith("Item",StringComparison.Ordinal)&&member.Name is not ("Rest" or "ToString" or "GetHashCode" or "Equals" or "CompareTo" or "Deconstruct")
            &&(type.SpecialType==SpecialType.System_String||type.IsUnmanagedType&&!type.IsRefLikeType&&type is INamedTypeSymbol named&&IsVisible(named));
    }
    private static bool IsVisible(INamedTypeSymbol type)=>!type.IsTupleType&&!type.IsAnonymousType
        &&type.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal
        &&(type.ContainingType is null||IsVisible(type.ContainingType))
        &&type.TypeArguments.All(static argument=>argument is INamedTypeSymbol named&&IsVisible(named));
    /// <summary>行が持つ列の数。別の組み立ての型で、中身が分からないときは 0。</summary>
    private static int StoredFields(INamedTypeSymbol type){
        if(type.IsTupleType){
            return type.TupleElements.Length;
        }
        var count=0;
        for(var current=type;current is not null&&current.SpecialType==SpecialType.None;current=current.BaseType){
            count+=current.GetMembers().OfType<IFieldSymbol>().Count(static field=>!field.IsStatic&&!field.IsConst);
        }
        return count;
    }
}
