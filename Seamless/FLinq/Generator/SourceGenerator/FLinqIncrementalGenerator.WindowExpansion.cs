using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

// SelectWindow の展開。区画分け・並べ替え・同順位の検査は直接呼び出しと同じ実行時の処理を使い、
// 範囲の集計は呼び出し位置ごとの型へ書き写して、区画内の途中結果を順に伸ばすループにする。
public sealed partial class FLinqIncrementalGenerator {
    /// <summary>
    /// 展開できる形なら、生成コードの型を <paramref name="declarations"/> へ足して呼び出しの式を返す。
    /// できない形は false を返し、呼び出し側は公開メソッドの呼び出しのまま書く(意味は変わらない)。
    /// </summary>
    private static bool TryRenderWindowExpansion(IMethodSymbol method,IMethodSymbol extensionDefinition,InvocationExpressionSyntax invocation,MemberAccessExpressionSyntax access,
        SemanticModel semanticModel,INamedTypeSymbol containingType,List<string>? declarations,IReadOnlyDictionary<string,string>? replacementMap,out string rendered) {
        rendered=string.Empty;
        var arguments=invocation.ArgumentList.Arguments;
        if(declarations is null||method.ReducedFrom is null||arguments.Count!=3||arguments.Any(static argument=>argument.NameColon is not null)
            ||arguments[2].Expression is not ParenthesizedLambdaExpressionSyntax selector
            ||selector.Modifiers.Any(SyntaxKind.AsyncKeyword)||selector.ReturnType is not null
            ||selector.ParameterList.Parameters.Any(static parameter=>parameter.Type is not null)
            ||selector.ParameterList.Parameters.Count is not (2 or 3)
            ||method.TypeArguments.Length!=4||!IsWritableWindowType(method.TypeArguments[0])) {
            return false;
        }
        var elementType=method.TypeArguments[0];
        var frames=selector.ParameterList.Parameters.Skip(1)
            .Select(parameter=>semanticModel.GetDeclaredSymbol(parameter))
            .Where(static symbol=>symbol is not null&&symbol.Name!="_")
            .ToArray();
        // 呼び出しの置き換えは文字で探すので、範囲の引数と同じ名前が別の物を指すときは展開しない。
        var frameNames=new HashSet<string>(frames.Select(static symbol=>symbol!.Name),StringComparer.Ordinal);
        if(selector.Body.DescendantTokens().Any(token=>token.IsKind(SyntaxKind.IdentifierToken)&&frameNames.Contains(token.ValueText)
            &&(token.Parent is not IdentifierNameSyntax use||!frames.Any(frame=>SymbolEqualityComparer.Default.Equals(frame,semanticModel.GetSymbolInfo(use).Symbol))))) {
            return false;
        }
        var element=elementType.ToDisplayString(完全修飾形式);
        var aggregates=new List<WindowAggregate>();
        var replacements=replacementMap is null
            ?new Dictionary<string,string>(StringComparer.Ordinal)
            :replacementMap.ToDictionary(static pair=>pair.Key,static pair=>pair.Value,StringComparer.Ordinal);
        foreach(var identifier in selector.Body.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()) {
            var symbol=semanticModel.GetSymbolInfo(identifier).Symbol;
            if(symbol is null||!frames.Any(frame=>SymbolEqualityComparer.Default.Equals(frame,symbol))) {
                continue;
            }
            // 範囲の引数は、集計と順位の呼び出しの受け手としてだけ使える。
            if(identifier.Parent is not MemberAccessExpressionSyntax member||member.Expression!=identifier
                ||member.Parent is not InvocationExpressionSyntax call||call.Expression!=member
                ||semanticModel.GetSymbolInfo(call).Symbol is not IMethodSymbol target
                ||target.ContainingType.OriginalDefinition.ToDisplayString()!="Seamless.Linq.WindowContext<T>") {
                return false;
            }
            var callArguments=call.ArgumentList.Arguments;
            if(callArguments.Count==0) {
                if(target.Name is not ("Count" or "LongCount" or "Rank" or "RowNumber")) {
                    return false;
                }
                continue;
            }
            if(callArguments.Count!=1||callArguments[0].NameColon is not null
                ||!TryRenderWindowLambda(callArguments[0].Expression,semanticModel,containingType,out var parameter,out var body,out var valueType)) {
                return false;
            }
            var key=NormalizeGeneratedExpressionText(call.ToString());
            if(replacements.ContainsKey(key)) {
                continue;
            }
            var aggregate=new WindowAggregate(target.Name,parameter,body,valueType,aggregates.Count);
            aggregates.Add(aggregate);
            replacements.Add(key,NormalizeGeneratedExpressionText(identifier.ToString())+".Aggregate"+aggregate.Index+"()");
        }
        var declaration=RenderWindowContext(element,aggregates,out var factoryName);
        var source=RenderExpressionForGeneratedMethod(access.Expression,semanticModel,containingType,declarations,replacementMap);
        var window=RenderArgumentForGeneratedMethod(arguments[0],semanticModel,containingType,declarations,replacementMap);
        var frame=RenderArgumentForGeneratedMethod(arguments[1],semanticModel,containingType,declarations,replacementMap);
        var projection=RenderArgumentForGeneratedMethod(arguments[2],semanticModel,containingType,declarations,replacements);
        var entry=extensionDefinition.ContainingType.Name=="Set"?"SelectSet":"SelectSequence";
        if(!declarations.Contains(declaration)) {
            declarations.Add(declaration);
        }
        rendered=$"global::Seamless.Linq.WindowExpansion.{entry}({source}, {window}, {frame}, {projection}, {factoryName})";
        return true;
    }

    private sealed class WindowAggregate(string name,string parameter,string body,ITypeSymbol valueType,int index) {
        internal string Name{get;}=name;
        internal string Parameter{get;}=parameter;
        internal string Body{get;}=body;
        internal ITypeSymbol ValueType{get;}=valueType;
        internal int Index{get;}=index;
    }

    // 生成する型の中へ名前で書ける型か。匿名型、型引数、生成コードから見えない型は書けない。
    private static bool IsWritableWindowType(ITypeSymbol type) {
        if(type is IArrayTypeSymbol array) {
            return IsWritableWindowType(array.ElementType);
        }
        if(type is not INamedTypeSymbol named||named.TypeKind==TypeKind.Error||named.IsAnonymousType||named.IsFileLocal) {
            return false;
        }
        if(named.IsTupleType) {
            return named.TupleElements.All(static element=>IsWritableWindowType(element.Type));
        }
        for(var current=named;current is not null;current=current.ContainingType) {
            if(!CanAccessFromGeneratedCode(current)||!current.TypeArguments.All(IsWritableWindowType)) {
                return false;
            }
        }
        return true;
    }

    // 集計の引数は、式だけのラムダで、何も捕まえていないものに限る(直接呼び出しが途中結果を控える条件と同じ)。
    private static bool TryRenderWindowLambda(ExpressionSyntax expression,SemanticModel semanticModel,INamedTypeSymbol containingType,
        out string parameter,out string body,out ITypeSymbol valueType) {
        parameter=body=string.Empty;
        valueType=null!;
        var syntax=expression switch{
            SimpleLambdaExpressionSyntax simple=>simple.Parameter,
            ParenthesizedLambdaExpressionSyntax{ParameterList.Parameters.Count:1} parenthesized=>parenthesized.ParameterList.Parameters[0],
            _=>null,
        };
        if(syntax is null||expression is not LambdaExpressionSyntax{ExpressionBody:{} value} lambda||lambda.Modifiers.Any(SyntaxKind.AsyncKeyword)
            ||semanticModel.GetSymbolInfo(lambda).Symbol is not IMethodSymbol function||!IsWritableWindowType(function.ReturnType)) {
            return false;
        }
        foreach(var node in value.DescendantNodesAndSelf()) {
            if(node is ThisExpressionSyntax or BaseExpressionSyntax) {
                return false;
            }
            if(node is not SimpleNameSyntax name||semanticModel.GetSymbolInfo(name).Symbol is not {} symbol) {
                continue;
            }
            if(symbol is ILocalSymbol or IParameterSymbol or IRangeVariableSymbol or IMethodSymbol{MethodKind:MethodKind.LocalFunction}) {
                if(!symbol.DeclaringSyntaxReferences.Any(reference=>reference.SyntaxTree==lambda.SyntaxTree&&lambda.Span.Contains(reference.Span))) {
                    return false;
                }
                continue;
            }
            var accessedThroughMember=name.Parent is MemberAccessExpressionSyntax outer&&outer.Name==name||name.Parent is MemberBindingExpressionSyntax||name.Parent is NameColonSyntax or NameEqualsSyntax;
            if(symbol is IFieldSymbol or IPropertySymbol or IMethodSymbol or IEventSymbol) {
                // 受け手なしのインスタンスメンバーは this を捕まえる。生成する型から見えないメンバーは書き写さない。
                if(!accessedThroughMember&&!symbol.IsStatic&&symbol is not IMethodSymbol{MethodKind:MethodKind.Constructor}||!CanAccessFromGeneratedCode(symbol)) {
                    return false;
                }
            }
        }
        parameter=syntax.Identifier.Text;
        valueType=function.ReturnType;
        body=RenderExpressionForGeneratedMethod(value,semanticModel,containingType);
        return true;
    }

    // 範囲ごとの値を表す構造体を一つ作る。型と作り方の名前は中身から決めるので、同じ中身の宣言は一つにまとまる。
    private static string RenderWindowContext(string element,IReadOnlyList<WindowAggregate> aggregates,out string factoryName) {
        const string placeholder="__WindowName";
        var slot=$"global::Seamless.Linq.WindowSlot<{element}>";
        var members=new StringBuilder();
        var caches=new StringBuilder();
        foreach(var aggregate in aggregates) {
            AppendWindowAggregate(members,caches,element,aggregate);
        }
        var text=new StringBuilder();
        text.Append("private static __Context").Append(placeholder).Append(" __New").Append(placeholder).Append('(')
            .Append(slot).Append(" slot)=>new(slot);\n");
        text.Append("private readonly struct __Context").Append(placeholder).Append("{\n")
            .Append("    private readonly ").Append(slot).Append(" slot;\n")
            .Append("    public __Context").Append(placeholder).Append('(').Append(slot).Append(" slot){this.slot=slot;}\n")
            .Append("    public int Count()=>this.slot.End-this.slot.Start;\n")
            .Append("    public long LongCount()=>this.slot.End-this.slot.Start;\n")
            .Append("    public int Rank()=>this.slot.Rank;\n")
            .Append("    public int RowNumber()=>this.slot.RowNumber;\n");
        if(aggregates.Count>0) {
            text.Append("    private sealed class Prefixes{\n").Append(caches).Append("    }\n").Append(members);
        }
        text.Append('}');
        var content=text.ToString();
        var hash=14695981039346656037UL;
        foreach(var character in content) {
            hash=unchecked((hash^character)*1099511628211UL);
        }
        var suffix="Window_"+hash.ToString("x16",System.Globalization.CultureInfo.InvariantCulture);
        factoryName="__New"+suffix;
        return content.Replace(placeholder,suffix);
    }

    private static void AppendWindowAggregate(StringBuilder members,StringBuilder caches,string element,WindowAggregate aggregate) {
        var value=aggregate.ValueType.ToDisplayString(完全修飾形式);
        var nullableValue=aggregate.ValueType is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T};
        var number=(nullableValue?((INamedTypeSymbol)aggregate.ValueType).TypeArguments[0]:aggregate.ValueType).SpecialType;
        var canBeNull=nullableValue||aggregate.ValueType.IsReferenceType;
        var total=number switch{
            SpecialType.System_Single or SpecialType.System_Double=>"double",
            SpecialType.System_Decimal=>"decimal",
            SpecialType.System_Int32 when aggregate.Name!="Average"=>"int",
            _=>"long",
        };
        var selectorName=$"global::System.Func<{element},{value}>";
        var emptySource=$"global::System.Array.Empty<{element}>()";
        var length="(this.slot.End-this.slot.Start)";
        string state,step,result,empty=string.Empty;
        var returnType=value;
        switch(aggregate.Name) {
            case "Count":
                state=returnType="int";
                step="return Value(row)?checked(state+1):state;";
                result="state";
                break;
            case "LongCount":
                state=returnType="long";
                step="return Value(row)?checked(state+1):state;";
                result="state";
                break;
            case "Sum":
                state=total;
                step=nullableValue?"return Value(row) is {} value?checked(state+value):state;":"return checked(state+Value(row));";
                result=number==SpecialType.System_Single?"(float)state":"state";
                break;
            case "Average":
                returnType=number switch{SpecialType.System_Single=>"float",SpecialType.System_Decimal=>"decimal",_=>"double"};
                if(nullableValue) {
                    returnType+="?";
                }
                var count=nullableValue?"state.Count":length;
                var sum=nullableValue?"state.Sum":"state";
                var average=number switch{
                    SpecialType.System_Int32 or SpecialType.System_Int64=>$"(double){sum}/{count}",
                    SpecialType.System_Single=>$"(float)({sum}/{count})",
                    _=>$"{sum}/{count}",
                };
                if(nullableValue) {
                    state=$"({total} Sum,long Count)";
                    step="return Value(row) is {} value?(checked(state.Sum+value),state.Count+1):state;";
                    result=$"state.Count==0?default({returnType}):{average}";
                } else {
                    state=total;
                    step="return checked(state+Value(row));";
                    result=average;
                    empty=$"if({length}==0){{return global::System.Linq.Enumerable.Average({emptySource},({selectorName})Value);}}";
                }
                break;
            default:
                var compare=aggregate.Name=="Min"?"<0":">0";
                state=$"(bool Has,{value} Value)";
                step="var value=Value(row);"+(canBeNull?"if(value is null){return state;}":string.Empty)
                    +$"if(!state.Has||global::System.Collections.Generic.Comparer<{value}>.Default.Compare(value,state.Value){compare}){{return(true,value);}}return state;";
                result="state.Value";
                if(!canBeNull) {
                    empty=$"if({length}==0){{return global::System.Linq.Enumerable.{aggregate.Name}<{element},{value}>({emptySource},Value);}}";
                }
                break;
        }
        var index=aggregate.Index;
        caches.Append("        public readonly global::System.Collections.Generic.List<").Append(state).Append("> Prefix").Append(index)
            .Append("=new(){default};\n");
        members.Append("    public ").Append(returnType).Append(" Aggregate").Append(index).Append("(){\n")
            .Append("        static ").Append(value).Append(" Value(").Append(element).Append(' ').Append(aggregate.Parameter).Append(")=>").Append(aggregate.Body).Append(";\n")
            .Append("        static ").Append(state).Append(" Step(").Append(state).Append(" state,").Append(element).Append(" row){").Append(step).Append("}\n");
        if(empty.Length>0) {
            members.Append("        ").Append(empty).Append('\n');
        }
        members.Append("        ").Append(state).Append(" state;\n")
            .Append("        if(this.slot.Start==0){\n")
            .Append("            var prefixes=this.slot.Rows.Cache<Prefixes>();\n")
            .Append("            lock(prefixes){\n")
            .Append("                var list=prefixes.Prefix").Append(index).Append(";\n")
            .Append("                while(list.Count<=this.slot.End){list.Add(Step(list[list.Count-1],this.slot.Rows[list.Count-1]));}\n")
            .Append("                state=list[this.slot.End];\n")
            .Append("            }\n")
            .Append("        }else{\n")
            .Append("            state=default;\n")
            .Append("            for(var position=this.slot.Start;position<this.slot.End;position++){state=Step(state,this.slot.Rows[position]);}\n")
            .Append("        }\n")
            .Append("        return ").Append(result).Append(";\n")
            .Append("    }\n");
    }
}
