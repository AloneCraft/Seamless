using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

public sealed partial class FLinqIncrementalGenerator {
    private const string SystemLinqEnumerableTypeName = "System.Linq.Enumerable";
    private const string SeamlessLinqEnumerableTypeName = "Seamless.Linq.Enumerable";
    private const string SystemMemoryExtensionsTypeName = "System.MemoryExtensions";

    // Span/ReadOnlySpan への暗黙変換により、T[] レシーバーでは System.Linq.Enumerable ではなく
    // System.MemoryExtensions のオーバーロードへ解決されることがある(例: array.SequenceEqual(array2))。
    // SequenceEqual/Contains は Fragment 側で候補登録済みのため、対象判定でも Enumerable 系と同格に扱う。
    // 比較子が null の Span 検索は ContainsSpan でプリミティブ型のベクトル化を維持する。
    private static bool IsSupportedLinqEnumerableMethod(IMethodSymbol method) {
        var definition = method.ReducedFrom??method;
        var containingType = definition.ContainingType.ToDisplayString();
        return containingType==SystemLinqEnumerableTypeName
            ||containingType==SeamlessLinqEnumerableTypeName
            ||((definition.Name=="SequenceEqual"||definition.Name=="Contains")&&containingType==SystemMemoryExtensionsTypeName);
    }

    private static bool IsSupportedLinqInvocation(InvocationExpressionSyntax invocation,SemanticModel semanticModel) {
        if(semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method) {
            return false;
        }

        var definition = method.ReducedFrom??method;
        var containingType = definition.ContainingType.ToDisplayString();
        return containingType==SystemLinqEnumerableTypeName
            ||containingType==SeamlessLinqEnumerableTypeName
            ||((definition.Name=="Contains"||definition.Name=="SequenceEqual")&&containingType==SystemMemoryExtensionsTypeName);
    }

    private static bool IsTsavoriteConcreteHashSetType(ITypeSymbol? type,out ITypeSymbol elementType) {
        if(TryMatchGenericNamedType(type,"Seamless.Collections.Tsavorite","HashSet`1",out var named)) {
            elementType=named.TypeArguments[0];
            return true;
        }

        elementType=null!;
        return false;
    }
    private static bool IsTransactionRowsType(ITypeSymbol? type,out ITypeSymbol elementType){
        if(TryMatchGenericNamedType(type,"Seamless.Transactions.Collections","TransactionRows`2",2,out var named)){elementType=named.TypeArguments[1];return true;}
        elementType=null!;return false;
    }
    private static bool IsTransactionCollectionType(ITypeSymbol? type)=>
        TryMatchGenericNamedType(type,"Seamless.Transactions.Collections","TransactionCollection`2",2,out _)
        ||TryMatchGenericNamedType(type,"Seamless.Transactions.Collections","ReadOnlyTransactionCollection`2",2,out _);
    private static bool IsDatabaseRowsType(ITypeSymbol? type)=>TryMatchGenericNamedType(type,"Seamless.Database","DatabaseRows`2",2,out _);
    private static bool IsDatabaseTableType(ITypeSymbol? type)=>TryMatchGenericNamedType(type,"Seamless.Database","StoredTable`2",2,out _);

    // [関係代入] 表のプロパティの型は基底の Table(式も表す型)。型だけでは保存された表か取引の表か分からない。
    private static bool IsBaseTableType(ITypeSymbol? type)=>type is INamedTypeSymbol named
        &&named.OriginalDefinition.ContainingNamespace.ToDisplayString()=="Seamless.Database"
        &&named.OriginalDefinition.MetadataName is "Table`2" or "Table`1";

    /// <summary>
    /// 基底の Table 型の元データを、表のプロパティを持つ型で振り分ける。取引の入口(TypedTransaction・SchemaView)の表は取引の表、
    /// コンテナ・スキーマの表は保存された表として、具体的な型への変換を付ける。表の式やローカル変数など、決められないものは元のまま(普通の列挙)。
    /// </summary>
    private static void ResolveDatabaseTableSource(ExpressionSyntax expression,SemanticModel model,ref ITypeSymbol? expressionType,ref string sourceExpression){
        var target=expression;
        while(target is ParenthesizedExpressionSyntax parenthesized){target=parenthesized.Expression;}
        // 表の型の演算を System.Linq へ下げたときは IEnumerable<T> への変換が挟まる(SetCallLowering)。
        if(target is CastExpressionSyntax cast){
            target=cast.Expression;
            while(target is ParenthesizedExpressionSyntax inner){target=inner.Expression;}
        }
        var tableType=model.GetTypeInfo(target).Type;
        if(!IsBaseTableType(tableType)||model.GetSymbolInfo(target).Symbol is not IPropertySymbol property){return;}
        var arguments=((INamedTypeSymbol)tableType!).TypeArguments;
        var key=arguments[0];var row=arguments.Length==2?arguments[1]:arguments[0];
        INamedTypeSymbol? resolved=null;
        if(IsTransactionEntryType(property.ContainingType)){
            resolved=model.Compilation.GetTypeByMetadataName("Seamless.Transactions.Collections.TransactionCollection`2")?.Construct(key,row);
        }else if(arguments.Length==2&&IsDatabaseOwnerType(property.ContainingType)){
            resolved=model.Compilation.GetTypeByMetadataName("Seamless.Database.StoredTable`2")?.Construct(key,row);
        }
        if(resolved is null){return;}
        expressionType=resolved;
        sourceExpression="(("+resolved.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)+")("+sourceExpression+"))";
    }

    /// <summary>
    /// 表の型を返すプロパティが、表そのものを返すか。取引の入口のプロパティはすべて表。
    /// コンテナのプロパティは、本体が DatabaseContainer の Table・Relation の呼び出しだけのもの。行を足す式を返すものは当たらない。
    /// </summary>
    internal static bool IsStoredTableProperty(IPropertySymbol property,Compilation compilation){
        if(IsTransactionEntryType(property.ContainingType)){
            return true;
        }else if(!IsDatabaseOwnerType(property.ContainingType)||GenerationPipeline.TableGetterInvocation(property.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax()) is not{} declaration){
            return false;
        }else{
            return compilation.GetSemanticModel(declaration.SyntaxTree).GetSymbolInfo(declaration).Symbol is IMethodSymbol{Name:"Table" or "Relation"} method&&method.ContainingType.ToDisplayString()=="Seamless.Database.DatabaseContainer";
        }
    }

    internal static bool IsTransactionEntryType(INamedTypeSymbol? type)=>type is not null
        &&(type.Name=="TypedTransaction"&&IsDatabaseOwnerType(type.ContainingType)
            ||type.Name.StartsWith("SchemaView",StringComparison.Ordinal)&&IsTransactionEntryType(type.ContainingType));

    private static bool IsDatabaseOwnerType(INamedTypeSymbol? type){
        for(var current=type;current is not null;current=current.BaseType){
            if(current.ContainingNamespace?.ToDisplayString()=="Seamless.Database"&&current.Name is "DatabaseContainer" or "DatabaseSchema"){return true;}
        }
        return false;
    }

    private static bool IsTsavoriteConcreteSetType(ITypeSymbol? type,out ITypeSymbol elementType) {
        if(TryMatchGenericNamedType(type,"Seamless.Collections.Tsavorite","Set`2",2,out var named)) {
            elementType=named.TypeArguments[1];
            return true;
        }

        elementType=null!;
        return false;
    }

    // マルチ用(並列区間の操作用オブジェクト)。HashSet`1 / Set`2 を継承しない別系統なので、別に判定する。
    private static bool IsTsavoriteParallelHashSetType(ITypeSymbol? type,out ITypeSymbol elementType) {
        if(TryMatchGenericNamedType(type,"Seamless.Collections.Tsavorite","ParallelHashSet`1",out var named)) {
            elementType=named.TypeArguments[0];
            return true;
        }

        elementType=null!;
        return false;
    }

    // 独自の保存先の集合。1人で使う HashSet<T>・Set<TKey,TRecord> は、錠の型引数を持つ型から派生している。
    private static bool IsPartitionedSetType(ITypeSymbol? type,out ITypeSymbol elementType) {
        if(TryMatchGenericNamedType(type,"Seamless.Collections.Partitioned","HashSet`2",2,out var whole)) {
            elementType=whole.TypeArguments[0];
            return true;
        }
        if(TryMatchGenericNamedType(type,"Seamless.Collections.Partitioned","Set`3",3,out var keyed)) {
            elementType=keyed.TypeArguments[1];
            return true;
        }

        elementType=null!;
        return false;
    }

    // DB の取引を通さない表(db.X、Seamless.Database.Set<TKey,TRecord>・Set<TRecord>)。中で並列区間とスレッドごとのマルチ用を使う。
    private static bool IsDatabaseDirectSetType(ITypeSymbol? type,out ITypeSymbol elementType) {
        if(TryMatchGenericNamedType(type,"Seamless.Database","Set`2",2,out var keyed)) {
            elementType=keyed.TypeArguments[1];
            return true;
        }
        if(TryMatchGenericNamedType(type,"Seamless.Database","Set`1",out var keyless)) {
            elementType=keyless.TypeArguments[0];
            return true;
        }

        elementType=null!;
        return false;
    }

    private static bool IsTsavoriteParallelSetType(ITypeSymbol? type,out ITypeSymbol elementType) {
        if(TryMatchGenericNamedType(type,"Seamless.Collections.Tsavorite","ParallelSet`2",2,out var named)) {
            elementType=named.TypeArguments[1];
            return true;
        }

        elementType=null!;
        return false;
    }

    private static bool IsPersistedConcreteSetType(ITypeSymbol? type,out ITypeSymbol elementType) {
        if(TryMatchGenericNamedType(type,"Seamless.Collections.Persisted","Set`1",out var named)) {
            elementType=named.TypeArguments[0];
            return true;
        }

        elementType=null!;
        return false;
    }

    private static bool IsPersistedConcreteListType(ITypeSymbol? type,out ITypeSymbol elementType) {
        if(TryMatchGenericNamedType(type,"Seamless.Collections","RandomAccessList`1",out var named)) {
            elementType=named.TypeArguments[0];
            return true;
        }

        elementType=null!;
        return false;
    }

    private static bool TryMatchGenericNamedType(
        ITypeSymbol? type,
        string namespaceName,
        string metadataName,
        out INamedTypeSymbol matched) =>
        TryMatchGenericNamedType(type,namespaceName,metadataName,1,out matched);

    private static bool TryMatchGenericNamedType(
        ITypeSymbol? type,
        string namespaceName,
        string metadataName,
        int typeArgumentCount,
        out INamedTypeSymbol matched) {
        for(var current = type as INamedTypeSymbol;current is not null;current=current.BaseType) {
            var definition = current.OriginalDefinition;
            if(definition.MetadataName==metadataName
                &&definition.ContainingNamespace.ToDisplayString()==namespaceName
                &&current.TypeArguments.Length==typeArgumentCount) {
                matched=current;
                return true;
            }
        }

        matched=null!;
        return false;
    }
}
