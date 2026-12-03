using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Seamless.Management.Server;

public sealed partial class ManagementStore{
    private sealed record DatabaseAssemblyLocation(string DefinitionId,long Version,string Sha256);

    private string AssemblyRoot(string entry,ArtifactManifest manifest){
        var name=entry;
        if(manifest.UseDatabaseIdForAssembly||name.Length is <1 or >64
            ||name.Any(character=>!char.IsAsciiLetterOrDigit(character)&&character!='_')
            ||name.ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL"
            ||name.Length==4&&(name.StartsWith("COM",StringComparison.OrdinalIgnoreCase)
                ||name.StartsWith("LPT",StringComparison.OrdinalIgnoreCase))&&char.IsAsciiDigit(name[3])){
            name="@"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.Definition.Id)));
        }
        var path=Path.Combine(this.Root,"generate",name);
        SourceWorkspace.CheckLinks(path);
        return path;
    }

    private static ArtifactManifest ReadDatabaseAssemblyManifest(string directory){
        var path=Path.Combine(directory,"manifest.json");
        SourceWorkspace.CheckLinks(path);
        using var input=File.OpenRead(path);
        if(input.Length>64L<<20){throw new InvalidDataException("公開世代の記録が大きすぎます。");}
        return JsonSerializer.Deserialize<ArtifactManifest>(input,ManagementJson.Options)
            ??throw new InvalidDataException("DB本体DLLの公開情報がありません。");
    }

    private static DatabaseAssemblyLocation? ReadDatabaseAssemblyLocation(string directory){
        var path=Path.Combine(directory,"Database.location");
        SourceWorkspace.CheckLinks(path);
        if(!File.Exists(path)){return null;}
        using var input=File.OpenRead(path);
        if(input.Length>4096){throw new InvalidDataException("DB本体DLLの配置記録が大きすぎます。");}
        var location=JsonSerializer.Deserialize<DatabaseAssemblyLocation>(input,ManagementJson.Options);
        if(location is not{DefinitionId.Length:>0,Version:>0,Sha256.Length:64}||!location.Sha256.All(char.IsAsciiHexDigit)){
            throw new InvalidDataException("DB本体DLLの配置記録が不正です。");
        }
        return location;
    }

    private static string DatabaseAssemblyHash(string path){
        SourceWorkspace.CheckLinks(path);
        using var image=File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(image));
    }

    private static DatabaseAssemblyLocation ExpectedDatabaseAssembly(ArtifactManifest manifest)=>
        new(manifest.Definition.Id,manifest.PublishedVersion??throw new InvalidDataException("DB本体DLLの公開版がありません。"),
            manifest.ImportedBuild?.AssemblySha256??manifest.Sha256);

    private string? PublishDatabaseAssembly(string entry,string generation){
        var manifest=ReadDatabaseAssemblyManifest(generation);
        if(!manifest.PublishDatabaseAssembly){return null;}
        var directory=this.AssemblyRoot(entry,manifest);
        var expected=ExpectedDatabaseAssembly(manifest);
        var current=Path.Combine(directory,"Database.dll");
        var registration=Path.Combine(directory,"Database.location");
        var previous=ReadDatabaseAssemblyLocation(directory);
        if(previous is not null&&previous.DefinitionId!=expected.DefinitionId
            &&this.Read<string>("retiredDatabase",previous.DefinitionId) is null){
            throw new InvalidDataException("公開先は別のDBの本体DLLを含みます。"+directory);
        }
        var sourceName=manifest.ImportedBuild is null?"module.dll"
            :Path.ChangeExtension(manifest.SourceFile,".dll")??"module.dll";
        if(Path.GetFileName(sourceName)!=sourceName){throw new InvalidDataException("公開元の本体DLL名が不正です。");}
        var source=Path.Combine(generation,sourceName);
        if(DatabaseAssemblyHash(source)!=expected.Sha256){throw new InvalidDataException("公開元の本体DLLがハッシュと一致しません。");}
        Directory.CreateDirectory(directory);
        var currentHash=File.Exists(current)?DatabaseAssemblyHash(current):null;
        if(currentHash is not null&&currentHash!=expected.Sha256&&currentHash!=previous?.Sha256){
            throw new InvalidDataException("公開先に由来を確認できない本体DLLがあります。"+current);
        }
        var temporary=Path.Combine(directory,".install-"+expected.Sha256);
        SourceWorkspace.CheckLinks(temporary);
        if(File.Exists(temporary)){File.Delete(temporary);}
        if(currentHash!=expected.Sha256){
            try{
                using(var input=File.OpenRead(source))
                using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                    input.CopyTo(output);
                    output.Flush(true);
                }
                File.Move(temporary,current,overwrite:true);
            }finally{if(File.Exists(temporary)){File.Delete(temporary);}}
        }
        if(DatabaseAssemblyHash(current)!=expected.Sha256){throw new InvalidDataException("DB直下の本体DLLがハッシュと一致しません。");}
        var pendingRegistration=Path.Combine(directory,".location-"+expected.Sha256);
        SourceWorkspace.CheckLinks(pendingRegistration);
        if(File.Exists(pendingRegistration)){File.Delete(pendingRegistration);}
        if(previous!=expected){
            using(var output=new FileStream(pendingRegistration,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                JsonSerializer.Serialize(output,expected,ManagementJson.Options);
                output.Flush(true);
            }
            File.Move(pendingRegistration,registration,overwrite:true);
        }
        return directory;
    }

    internal void CheckPublishedDatabaseAssembly(DefinitionVersion version,ArtifactManifest manifest){
        if(!manifest.PublishDatabaseAssembly||!TryNamedGeneration(version.StoragePath,out var entry,out _)){return;}
        lock(this.gate){
            if(this.Read<DefinitionVersion>("active",version.Definition.Id)?.StoragePath!=version.StoragePath){return;}
            var directory=this.AssemblyRoot(entry,manifest);
            var expected=ExpectedDatabaseAssembly(manifest);
            if(ReadDatabaseAssemblyLocation(directory)!=expected||DatabaseAssemblyHash(Path.Combine(directory,"Database.dll"))!=expected.Sha256){
                throw new InvalidDataException("DB直下の本体DLLの登録が公開版と一致しません。"+directory);
            }
        }
    }

    private void RetirePublishedDatabaseAssembly(string oldPath,string? preservedDirectory,string? backupDirectory=null){
        if(!TryNamedGeneration(oldPath,out var entry,out _)){return;}
        var generation=backupDirectory??ManagementPlacement.GenerationPath(this.Root,oldPath);
        var manifest=ReadDatabaseAssemblyManifest(generation);
        if(!manifest.PublishDatabaseAssembly){return;}
        var directory=this.AssemblyRoot(entry,manifest);
        if(string.Equals(directory,preservedDirectory,StringComparison.OrdinalIgnoreCase)){return;}
        var expected=ExpectedDatabaseAssembly(manifest);
        if(ReadDatabaseAssemblyLocation(directory)!=expected){return;}
        var current=Path.Combine(directory,"Database.dll");
        if(File.Exists(current)){
            if(DatabaseAssemblyHash(current)!=expected.Sha256){
                throw new InvalidDataException("廃止したDBの本体DLLを確認できません。"+directory);
            }
            File.Delete(current);
        }
        File.Delete(Path.Combine(directory,"Database.location"));
        if(!Directory.EnumerateFileSystemEntries(directory).Any()){Directory.Delete(directory);}
    }
}
