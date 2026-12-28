using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
namespace Shared.Database.Generation;
internal sealed partial class DatabaseSchemaGeneration{
    private static AttributeData? StructLayoutOf(ISymbol symbol)=>symbol.GetAttributes().FirstOrDefault(static attribute=>
        attribute.AttributeClass?.ToDisplayString()=="System.Runtime.InteropServices.StructLayoutAttribute");
    // 行の型と列の型に、並びを .NET に任せる構造体(LayoutKind.Auto)が無いか調べる。並びが版で変わると、保存したバイトを読めなくなる。
    private static string? LayoutError(INamedTypeSymbol symbol,Compilation compilation){
        if(symbol.TypeKind!=TypeKind.Struct){return null;}
        if(IsAutoLayout(symbol,compilation)){
            return "LayoutKind.Auto cannot be used on a database record. The generated record and key types use LayoutKind.Sequential.";
        }
        foreach(var property in GetProperties(symbol)){
            if(ContainsAutoLayout(property.Type,compilation,new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default),0)){
                return "Column '"+property.Name+"' cannot be stored because its type is, or contains, a struct with automatic layout (a tuple or LayoutKind.Auto).";
            }
        }
        return null;
    }
    // 値として中に持つ構造体をたどる。参照型の先と配列の要素は見ない。
    private static bool ContainsAutoLayout(ITypeSymbol type,Compilation compilation,HashSet<ITypeSymbol>visited,int depth){
        if(depth>=32||type is not INamedTypeSymbol{TypeKind:TypeKind.Struct}named||!visited.Add(named)){return false;}
        // DateTime と DateTimeOffset は .NET が並びを任せているが、保存したデータは同じ .NET の大きい版でだけ開くので使える。
        if(named.SpecialType==SpecialType.System_DateTime||named.ToDisplayString()=="System.DateTimeOffset"){return false;}
        if(named.IsTupleType||IsAutoLayout(named,compilation)){return true;}
        var members=named.GetMembers().OfType<IFieldSymbol>().Where(static field=>!field.IsStatic).Select(static field=>field.Type)
            // 生成前の行の型には保存フィールドがまだないので、宣言した列もたどる。
            .Concat(GetProperties(named).Select(static property=>property.Type));
        return members.Any(member=>ContainsAutoLayout(member,compilation,visited,depth+1));
    }
    private static bool IsAutoLayout(INamedTypeSymbol type,Compilation compilation){
        if(!type.DeclaringSyntaxReferences.IsEmpty){
            return StructLayoutOf(type) is{ConstructorArguments:{Length:1}arguments}&&Convert.ToInt32(arguments[0].Value)==(int)System.Runtime.InteropServices.LayoutKind.Auto;
        }
        // 参照先の DLL の型は、StructLayout が属性として見えないので、型の定義の印を読む。
        if(compilation.GetMetadataReference(type.ContainingAssembly) is not PortableExecutableReference reference
            ||reference.GetMetadata() is not AssemblyMetadata assembly){return false;}
        var module=assembly.GetModules().FirstOrDefault(candidate=>candidate.Name==type.ContainingModule.MetadataName);
        if(module is null){return false;}
        var handle=(TypeDefinitionHandle)MetadataTokens.Handle(type.OriginalDefinition.MetadataToken);
        return (module.GetMetadataReader().GetTypeDefinition(handle).Attributes&TypeAttributes.LayoutMask)==TypeAttributes.AutoLayout;
    }
    private static void AppendSeparatedFields(StringBuilder builder,ImmutableArray<IPropertySymbol> properties,string indent){
        foreach(var references in new[]{true,false}){
            var fields=properties.Select((property,index)=>(Property:property,Index:index,Layout:Storage(property.Type,0,true)))
                .Where(field=>field.Layout.References==references)
                .OrderByDescending(static field=>field.Layout.Size).ThenBy(static field=>field.Index).ToArray();
            if(fields.Length==0){continue;}
            var group=references?"C":"S";
            builder.AppendLine($"{indent}[global::System.Runtime.InteropServices.StructLayout(global::System.Runtime.InteropServices.LayoutKind.Sequential)]");
            builder.AppendLine($"{indent}private struct {group}{{");
            foreach(var field in fields){builder.AppendLine($"{indent}    public {TypeName(field.Property.Type)} @{field.Property.Name};");}
            builder.AppendLine($"{indent}}}");
            builder.AppendLine($"{indent}private readonly {group} _{group};");
        }
    }
    // 配置順の候補を決めるためのサイズ。実際のABI・GC配置とサイズはCLRが決める。
    // 不明な型をunmanagedと推測せず、参照を含む値型も参照グループへ置く。
    private static (int Size,int Alignment,bool References) Storage(ITypeSymbol type,int depth,bool declaredProperties=false){
        if(type.IsReferenceType||type is IArrayTypeSymbol){return(8,8,true);}
        if(type is INamedTypeSymbol{TypeKind:TypeKind.Enum,EnumUnderlyingType:{} underlying}){return Storage(underlying,depth+1,declaredProperties);}
        switch(type.SpecialType){
            case SpecialType.System_Boolean:case SpecialType.System_Byte:case SpecialType.System_SByte:return(1,1,false);
            case SpecialType.System_Char:case SpecialType.System_Int16:case SpecialType.System_UInt16:return(2,2,false);
            case SpecialType.System_Int32:case SpecialType.System_UInt32:case SpecialType.System_Single:return(4,4,false);
            case SpecialType.System_Int64:case SpecialType.System_UInt64:case SpecialType.System_Double:case SpecialType.System_IntPtr:case SpecialType.System_UIntPtr:return(8,8,false);
            case SpecialType.System_Decimal:return(16,8,false);
            case SpecialType.System_DateTime:return(8,8,false);
        }
        // .NET の値型は、参照用の DLL(dotnet build)と実行用の DLL(実行時コンパイル)で、見える内部のフィールドが違う。
        // フィールドから大きさを求めると、同じソースでもビルドの方法で列の並びが変わるので、大きさを決めておく。
        if(type.ContainingNamespace is{Name:"System",ContainingNamespace.IsGlobalNamespace:true}){
            switch(type.Name){
                case "DateTimeOffset":return(16,8,false);
                case "TimeSpan":case "TimeOnly":return(8,8,false);
                case "DateOnly":return(4,4,false);
                case "Half":return(2,2,false);
                case "Guid":return(16,4,false);
                case "Int128":case "UInt128":return(16,8,false);
            }
        }
        if(depth>=16){return(8,8,declaredProperties||!type.IsUnmanagedType);}
        if(type is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T} nullable){
            var value=Storage(nullable.TypeArguments[0],depth+1,declaredProperties);
            return(Align(value.Size+value.Alignment,value.Alignment),value.Alignment,value.References);
        }
        var memberTypes=type.GetMembers().OfType<IFieldSymbol>().Where(static field=>!field.IsStatic).Select(static field=>field.Type);
        if(declaredProperties&&type is INamedTypeSymbol named){
            // 生成前の型には保存フィールドがまだない。partial宣言の列も参照の有無へ含める。
            memberTypes=memberTypes.Concat(GetProperties(named).Select(static property=>property.Type));
        }
        var members=memberTypes.Select(member=>Storage(member,depth+1,declaredProperties)).ToArray();
        if(members.Length==0){return(8,8,!type.IsUnmanagedType);}
        var size=0;var alignment=1;var references=false;
        foreach(var field in members){size=Align(size,field.Alignment)+field.Size;alignment=Math.Max(alignment,field.Alignment);references|=field.References;}
        return(Align(size,alignment),alignment,references);
    }
    private static int Align(int size,int alignment)=>(size+alignment-1)/alignment*alignment;
}
