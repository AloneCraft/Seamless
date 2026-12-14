using System.Security.Cryptography;
using System.Text.Json;
namespace Seamless.Management.Server;
internal sealed partial class SourceBuildArtifactStore{
    private static void ArchiveSymbols(string root,SourceBuildInspectionContext context,SourceProjectBuild build,IReadOnlyDictionary<string,byte[]> captured,CancellationToken cancellation){
        var directory=Path.Combine(root,".seamless","symbols",build.BundleHash);
        SourceWorkspace.CheckLinks(directory);
        Directory.CreateDirectory(directory);
        var sources=context.Binding.Files.OrderBy(file=>file.Path,StringComparer.Ordinal).Select((source,index)=>{
            var content=captured[Path.GetFullPath(source.FullPath)];
            var file="source-"+index.ToString("D3",System.Globalization.CultureInfo.InvariantCulture)+Path.GetExtension(source.Path);
            Save(file,content);
            return new{source.Path,File=file,Sha256=Convert.ToHexString(SHA256.HashData(content))};
        }).ToArray();
        Save("module.pdb",captured[Path.ChangeExtension(build.AssemblyPath,".pdb")]);
        // 最後に対応表を確定する。不完全な保管物は次の取り込みで照合して不足分を追加する。
        Save("symbols.json",JsonSerializer.SerializeToUtf8Bytes(new{
            build.DefinitionId,build.BundleHash,build.ModuleVersionId,build.AssemblySha256,build.PdbSha256,context.Binding.Configuration,Sources=sources
        },ManagementJson.Options));
        void Save(string name,byte[] bytes){
            cancellation.ThrowIfCancellationRequested();
            var path=Path.Combine(directory,name);
            SourceWorkspace.CheckLinks(path);
            if(File.Exists(path)){
                using var input=File.OpenRead(path);
                if(input.Length!=bytes.Length||!SHA256.HashData(input).AsSpan().SequenceEqual(SHA256.HashData(bytes))){
                    throw new ManagementException("BuildMismatch","保管済みのシンボルまたはソースが変更されています: "+path);
                }
                return;
            }
            var temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try{
                Write(temporary,bytes,cancellation);
                File.Move(temporary,path);
            }finally{if(File.Exists(temporary)){File.Delete(temporary);}}
        }
    }
}
