using Microsoft.CodeAnalysis;
using System.Reflection;

namespace Shared.Database.Generation;

/// <summary>戻り値の型が「行の集まり」かを決める。行の集まりを返すプロパティはビュー、メソッドは表を返す関数になる。</summary>
/// <remarks>
/// ソース(Roslyn)と実行時(リフレクション)で同じ答えになるよう、2つの読み方をここに並べて置く。片方だけを直さない。
/// <c>Seamless.Collections.ISet&lt;T&gt;</c> は <c>T</c> を問わず行の集まり。<c>IEnumerable&lt;T&gt;</c> は <c>T</c> が行の型のときだけ。
/// どちらも、その型そのもののときだけで、実装しているだけの型(<c>string</c>、<c>byte[]</c>、<c>List&lt;行&gt;</c>)は含めない。
/// </remarks>
internal static class DatabaseRowCollections{
    private const string SetNamespace="Seamless.Collections";

    /// <summary>行の型と、重なる行がありうるか。行の集まりでなければ null。</summary>
    internal static (ITypeSymbol Row,bool AllowsDuplicates)? Read(ITypeSymbol type){
        if(type is not INamedTypeSymbol{TypeArguments.Length:1} named){return null;}
        var row=named.TypeArguments[0];
        var definition=named.OriginalDefinition;
        if(definition.Name=="ISet"&&definition.ContainingNamespace.ToDisplayString()==SetNamespace){return (row,false);}
        if(definition.SpecialType==SpecialType.System_Collections_Generic_IEnumerable_T&&IsRow(row)){return (row,true);}
        return null;
    }

    /// <summary>行の型と、重なる行がありうるか。行の集まりでなければ null。</summary>
    internal static (Type Row,bool AllowsDuplicates)? Read(Type type){
        if(!type.IsConstructedGenericType||type.GenericTypeArguments.Length!=1){return null;}
        var row=type.GenericTypeArguments[0];
        var definition=type.GetGenericTypeDefinition();
        if(definition.FullName==SetNamespace+".ISet`1"){return (row,false);}
        if(definition==typeof(IEnumerable<>)&&IsRow(row)){return (row,true);}
        return null;
    }

    // 行の型は、読み取れる公開の列(プロパティかフィールド)を持つクラスか構造体。値を表す型は、公開のプロパティがあっても行ではない。
    private static bool IsRow(ITypeSymbol type){
        // 別の生成器がこれから作る行の型は、まだ解決できない。値の型は参照から必ず解決できるので、行として扱う。
        if(type.TypeKind==TypeKind.Error){return true;}
        if(type is not INamedTypeSymbol{TypeKind:TypeKind.Class or TypeKind.Struct} named){return false;}
        var space=named.ContainingNamespace.IsGlobalNamespace?"":named.ContainingNamespace.ToDisplayString();
        if(IsValue(space,named.MetadataName)){return false;}
        for(var current=named;current is not null;current=current.BaseType){
            if(current.GetMembers().Any(static member=>!member.IsStatic&&member.DeclaredAccessibility==Accessibility.Public&&
                member is IFieldSymbol or IPropertySymbol{Parameters.Length:0,GetMethod.DeclaredAccessibility:Accessibility.Public})){return true;}
        }
        return false;
    }

    private static bool IsRow(Type type){
        if(type.IsArray||type.IsPointer||type.IsInterface||type.IsEnum||type.IsGenericParameter||typeof(Delegate).IsAssignableFrom(type)){return false;}
        if(IsValue(type.Namespace??"",type.Name)){return false;}
        const BindingFlags members=BindingFlags.Public|BindingFlags.Instance;
        return type.GetFields(members).Length>0||
            type.GetProperties(members).Any(static property=>property.GetIndexParameters().Length==0&&property.GetMethod?.IsPublic==true);
    }

    // .NET の型(数値・文字列・日時・組・キーと値の対・コレクション)と、SQL の1つの値(固定長の文字列・XML を含む)を表す型。
    // 組の要素の名前は実行時に残らず、Item1 のような名前になるので、名前付きの列にならない。
    private static bool IsValue(string space,string name)=>space=="System"||space.StartsWith("System.",StringComparison.Ordinal)||
        space is "Microsoft.SqlServer.Types" or "Seamless.Database.SqlServer.Types"||
        space=="Seamless.Collections"&&name=="FixedText`1"||
        space=="Seamless.Database"&&name is "SqlXmlValue" or "SqlXmlContent`1" or "SqlXmlDocument`1";
}
