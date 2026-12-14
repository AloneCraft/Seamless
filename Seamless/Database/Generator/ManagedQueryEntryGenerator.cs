using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
namespace Seamless.Database.Generator;

/// <summary>
/// Manager が管理する登録クエリの入口 <c>Seamless.Management.Generated.QueryEntry.Invoke</c> を作る。
/// プロジェクトの設定に印 <c>SeamlessManagedDatabase=true</c> と、入口の型 <c>SeamlessQueryEntryType</c>・メンバー <c>SeamlessQueryEntryMember</c> があるときだけ働く。
/// 11/15 の決定：SDK でのビルドの付け足しはプロジェクトの設定の印を DB 生成器が見て作る(Manager からのビルドと IDE のビルドで同じ DLL になる)。
/// 入口は、公開の static メソッド、または型付き読取口への公開の拡張プロパティ・拡張メソッド。
/// 設計：Document/refactoring-designs/20261115-Managerの設計と実装の照合.md の段階7。
/// </summary>
[Generator]
public sealed class ManagedQueryEntryGenerator:IIncrementalGenerator{
    public const string DiagnosticId="SEAMLESSMANAGED002";
    private static readonly DiagnosticDescriptor InvalidEntry=new(DiagnosticId,"登録クエリの入口が無いか一意でない",
        "登録クエリの入口 {0}.{1} は、公開 static メソッドまたは型付き読取口への公開拡張メンバーを1つだけ指定してください。","Seamless.Management",DiagnosticSeverity.Error,true);

    public void Initialize(IncrementalGeneratorInitializationContext context){
        var entry=context.AnalyzerConfigOptionsProvider.Select(static (provider,_)=>{
            var options=provider.GlobalOptions;
            if(!options.TryGetValue("build_property.SeamlessManagedDatabase",out var managed)||!string.Equals(managed?.Trim(),"true",StringComparison.OrdinalIgnoreCase)){return null;}
            options.TryGetValue("build_property.SeamlessQueryEntryType",out var type);options.TryGetValue("build_property.SeamlessQueryEntryMember",out var member);
            if(string.IsNullOrWhiteSpace(type)||string.IsNullOrWhiteSpace(member)){return null;}
            return new EntryName(type!.Trim(),member!.Trim());
        });
        context.RegisterSourceOutput(context.CompilationProvider.Combine(entry),static (production,input)=>{
            if(input.Right is not{} name){return;}
            if(FindEntry(input.Left,name.Type,name.Member) is not{} member){
                production.ReportDiagnostic(Diagnostic.Create(InvalidEntry,Location.None,name.Type,name.Member));return;
            }
            production.AddSource("ManagedQueryEntry.g.cs",SourceText.From(Bridge(name.Type,member),Encoding.UTF8));
        });
    }
    internal static ISymbol? FindEntry(Microsoft.CodeAnalysis.Compilation compilation,string entryType,string entryMember){
        var type=compilation.GetTypeByMetadataName(entryType);
        if(type is null){return null;}
        var ordinary=type.GetMembers(entryMember).OfType<IMethodSymbol>()
            .Where(method=>method.IsStatic&&!method.IsImplicitlyDeclared&&Callable(method)).Cast<ISymbol>();
        var extensions=type.GetTypeMembers().Where(block=>block.IsExtension&&block.Arity==0&&
            block.ExtensionParameter is{RefKind:RefKind.None,Type.TypeKind:TypeKind.Interface})
            .SelectMany(block=>block.GetMembers(entryMember)).Where(member=>!member.IsStatic&&member.DeclaredAccessibility==Accessibility.Public&&
                (member is IPropertySymbol{IsIndexer:false,GetMethod.DeclaredAccessibility:Accessibility.Public,SetMethod:null,RefKind:RefKind.None}||
                 member is IMethodSymbol{MethodKind:MethodKind.Ordinary,RefKind:RefKind.None} method&&Callable(method)));
        var matches=ordinary.Concat(extensions).Take(2).ToArray();
        if(matches.Length==1){return matches[0];}
        return null;
        static bool Callable(IMethodSymbol method)=>method.DeclaredAccessibility==Accessibility.Public&&!method.IsGenericMethod&&
            method.Parameters.All(parameter=>parameter.RefKind==RefKind.None);
    }
    internal static IMethodSymbol? AuditMethod(Microsoft.CodeAnalysis.Compilation compilation,ISymbol member){
        if(member.ContainingType?.IsExtension==true){
            return compilation.GetTypeByMetadataName("Seamless.Management.Generated.QueryEntry")?.GetMembers("Invoke").OfType<IMethodSymbol>().SingleOrDefault();
        }
        return member as IMethodSymbol;
    }

    // 内蔵のコンパイル(RuntimeCompiler)が足していた入口と同じ形。戻り値の無い入口は null を返す。
    internal static string Bridge(string entryType,ISymbol member){
        var method=member as IMethodSymbol;
        var parameters=method?.Parameters??global::System.Collections.Immutable.ImmutableArray<IParameterSymbol>.Empty;
        var signature=string.Join(",",parameters.Select(parameter=>parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)+" @"+parameter.Name));
        var arguments=string.Join(",",parameters.Select(parameter=>"@"+parameter.Name));
        var call="global::"+entryType+".@"+member.Name+"("+arguments+")";
        var imports="";
        if(member.ContainingType?.ExtensionParameter is{} receiver){
            var reader=receiver.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var context="クエリ実行";
            while(parameters.Any(parameter=>parameter.Name==context)){context+="_";}
            signature="global::Seamless.Management.Server.ManagementExecutionContext "+context+(signature.Length==0?"":","+signature);
            imports="using static global::"+entryType+";\n";
            call=context+".GetReader<"+reader+">().@"+member.Name;
            if(method is not null){call+="("+arguments+")";}
        }
        var resultType=(method?.ReturnType??((IPropertySymbol)member).Type).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var body="return "+call+";";
        if(method?.ReturnsVoid==true){resultType="object";body=call+";return null!;";}
        return "// <auto-generated/>\n"+imports+"namespace Seamless.Management.Generated{public static class QueryEntry{public static "+resultType+" Invoke("+signature+"){"+body+"}}}";
    }

    private sealed record EntryName(string Type,string Member);
}
