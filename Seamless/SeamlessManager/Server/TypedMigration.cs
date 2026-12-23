using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Seamless.Management.Server;

internal sealed class MigrationLoadContext(Assembly before,Assembly after,byte[]? code=null):AssemblyLoadContext(isCollectible:true){
    private Assembly? migration;
    protected override Assembly? Load(AssemblyName name){
        foreach(var assembly in new[]{before,after}){if(AssemblyName.ReferenceMatchesDefinition(assembly.GetName(),name)){return assembly;}}
        if(code is not null&&name.Name==CodeName(code)){
            using var image=new MemoryStream(code,false);
            return this.migration??=this.LoadFromStream(image);
        }
        var shared=AssemblyLoadContext.Default.Assemblies.FirstOrDefault(assembly=>AssemblyName.ReferenceMatchesDefinition(assembly.GetName(),name));
        if(shared is not null){return shared;}
        return AssemblyLoadContext.GetLoadContext(before)?.LoadFromAssemblyName(name);
    }
    private static string CodeName(byte[] image){
        using var stream=new MemoryStream(image,false);
        using var pe=new System.Reflection.PortableExecutable.PEReader(stream);
        var reader=System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
        return reader.GetString(reader.GetAssemblyDefinition().Name);
    }
}
