using System.Reflection;
using MemoryPack;
using Microsoft.CodeAnalysis;
using Seamless.Database.Rdbms;

namespace Seamless.Database;

/// <summary>XML の書き込みを検証するスキーマの定義。</summary>
public interface IXmlSchema{
    static abstract string Definition{get;}
}

/// <summary>指定したスキーマに従う XML の断片。</summary>
[MemoryPackable]
public readonly partial record struct SqlXmlContent<TSchema>(SqlXmlValue Value):ISchemaXmlValue where TSchema:struct,IXmlSchema{
    public static implicit operator SqlXmlValue(SqlXmlContent<TSchema> value)=>value.Value;
    public static implicit operator SqlXmlContent<TSchema>(SqlXmlValue value)=>new(value);
    public override string ToString()=>this.Value.ToString();
}

/// <summary>指定したスキーマに従う、ルート要素が一つの XML 文書。</summary>
[MemoryPackable]
public readonly partial record struct SqlXmlDocument<TSchema>(SqlXmlValue Value):ISchemaXmlValue where TSchema:struct,IXmlSchema{
    public static implicit operator SqlXmlValue(SqlXmlDocument<TSchema> value)=>value.Value;
    public static implicit operator SqlXmlDocument<TSchema>(SqlXmlValue value)=>new(value);
    public override string ToString()=>this.Value.ToString();
}

internal interface ISchemaXmlValue{
    SqlXmlValue Value{get;}
}

internal static class SchemaXml{
    private static readonly MethodInfo ReadDefinitionMethod=typeof(SchemaXml)
        .GetMethod(nameof(ReadDefinition),BindingFlags.NonPublic|BindingFlags.Static)!;

    internal static (Type Schema,bool IsDocument)? Binding(Type type){
        type=Nullable.GetUnderlyingType(type)??type;
        if(!type.IsGenericType){return null;}
        var generic=type.GetGenericTypeDefinition();
        if(generic==typeof(SqlXmlDocument<>)){return (type.GenericTypeArguments[0],true);}
        if(generic==typeof(SqlXmlContent<>)){return (type.GenericTypeArguments[0],false);}
        return null;
    }

    internal static (INamedTypeSymbol Schema,bool IsDocument)? Binding(ITypeSymbol type){
        if(type is INamedTypeSymbol nullable&&nullable.OriginalDefinition.SpecialType==SpecialType.System_Nullable_T){
            type=nullable.TypeArguments[0];
        }
        if(type is not INamedTypeSymbol{Arity:1} generic||generic.ContainingNamespace.ToDisplayString()!=typeof(SchemaXml).Namespace||
            generic.TypeArguments[0] is not INamedTypeSymbol schema){return null;}
        return generic.Name switch{
            nameof(SqlXmlDocument<>)=>(schema,true),
            nameof(SqlXmlContent<>)=>(schema,false),
            _=>null
        };
    }

    internal static string SchemaName(Type type)=>type.DeclaringType is{} schema?DatabaseNames.Of(schema):"dbo";

    internal static XmlSchemaCollectionCatalog[] ReadCollections(Assembly assembly,IEnumerable<Type>? usedSchemas=null)=>assembly.GetTypes()
        .Where(type=>type.IsValueType&&!type.ContainsGenericParameters&&typeof(IXmlSchema).IsAssignableFrom(type))
        .Concat(usedSchemas??[]).Distinct().Select(ReadCollection).Distinct().ToArray();

    internal static XmlSchemaCollectionCatalog ReadCollection(Type schema)=>new(SchemaName(schema),DatabaseNames.Of(schema),
        ReadDefinitionMethod.MakeGenericMethod(schema).CreateDelegate<Func<string>>()());

    internal static object Parse(Type type,string text)=>Activator.CreateInstance(type,[new SqlXmlValue(text)])!;

    private static string ReadDefinition<TSchema>() where TSchema:struct,IXmlSchema=>TSchema.Definition;
}
