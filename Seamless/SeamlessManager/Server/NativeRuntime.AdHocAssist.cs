using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.Management.Server;
internal sealed partial class NativeRuntime{
    internal async Task<AdHocQueryAssistResult> AssistAdHocQueryAsync(AdHocQueryAssistRequest request,string id,CancellationToken cancellation){
        if(request.Code.Length>64*1024||request.Position<0||request.Position>request.Code.Length){
            throw new ManagementException("InvalidRequest","補完する文または位置が不正です。");
        }
        var gate=this.Gate("db:"+id);
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try{
            var version=this.RowEditingVersion(request.Database,request.ExpectedVersion,id);
            var database=this.Open(version);
            if(request.IsRelational){
                const string path="Query.rel";
                var files=version.Definition.Source.Files.Where(file=>file.Path!=path).Append(new(path,request.Code)).ToArray();
                var found=CompleteRelational(version.Definition,version.Definition.Source with{Files=files},path,request.Position,true,cancellation);
                return new(found.Start,found.Length,found.Items){UnavailableReason=found.UnavailableReason};
            }
            var entry=database.Assembly.GetType(version.Definition.EntryType,true)!;
            var reader=entry.GetNestedType("IReader",BindingFlags.Public)
                ??throw new ManagementException("Unsupported","型付きの読み取り口がありません。");
            var dependencies=new List<byte[]>{database.Compiled.AssemblyBytes};
            if(database.Compiled.ImportedBuild is{} imported){
                dependencies.AddRange(imported.Build.Dependencies.Where(item=>!item.Shared).Select(item=>imported.Bytes(item.Path)));
            }
            return this.compiler.AssistAdHoc(AdHocPrefix(entry,false),AdHocParameters(reader),request,dependencies,cancellation);
        }finally{gate.Release();}
    }
}
