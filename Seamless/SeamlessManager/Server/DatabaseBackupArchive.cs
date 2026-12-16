using System.Buffers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Seamless.Management.Server;

internal sealed record DatabaseBackupFile(string Path,long Size,string Sha256);
internal sealed record DatabaseBackupManifest(int Format,Guid Id,string DatabaseId,string Database,long PublishedVersion,
    long Position,DateTimeOffset SavedAt,DateTimeOffset CompletedAt,string ProductVersion,string OperatingSystem,
    string Architecture,string ArtifactHash,DatabaseBackupFile[] Files);

internal static class DatabaseBackupArchive{
    private const string ManifestName="manifest.json";
    private const string SignatureName="manifest.sig";
    private static readonly string ProductVersion=typeof(DatabaseBackupArchive).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
    private static string CurrentOperatingSystem{
        get{
            if(OperatingSystem.IsWindows()){return "Windows";}
            if(OperatingSystem.IsLinux()){return "Linux";}
            if(OperatingSystem.IsMacOS()){return "macOS";}
            throw new PlatformNotSupportedException("この OS のバックアップ形式は未対応です。");
        }
    }

    internal static DatabaseBackupManifest Seal(string staging,Guid id,DefinitionVersion version,long position,DateTimeOffset savedAt,
        ECDsa signingKey,CancellationToken cancellation){
        var files=ListFiles(staging,cancellation)
            .Select(path=>Digest(path,Path.GetRelativePath(staging,path).Replace(Path.DirectorySeparatorChar,'/'),null,cancellation))
            .OrderBy(static file=>file.Path,StringComparer.Ordinal).ToArray();
        var manifest=new DatabaseBackupManifest(1,id,version.Definition.Id,version.Database,version.Version,position,savedAt,
            DateTimeOffset.UtcNow,ProductVersion,CurrentOperatingSystem,RuntimeInformation.ProcessArchitecture.ToString(),version.ArtifactHash,files);
        ValidateManifest(manifest,cancellation);
        var bytes=JsonSerializer.SerializeToUtf8Bytes(manifest,ManagementJson.Options);
        WriteDurably(Path.Combine(staging,ManifestName),bytes);
        WriteDurably(Path.Combine(staging,SignatureName),signingKey.SignData(bytes,HashAlgorithmName.SHA256));
        using var publicKey=ECDsa.Create();
        publicKey.ImportSubjectPublicKeyInfo(signingKey.ExportSubjectPublicKeyInfo(),out _);
        return Verify(staging,publicKey,null,cancellation);
    }

    internal static DatabaseBackupManifest Verify(string root,ECDsa trustedKey,string? verifiedCopy,CancellationToken cancellation,
        bool copyEnvelope=false){
        cancellation.ThrowIfCancellationRequested();
        root=Path.GetFullPath(root);
        SourceWorkspace.CheckLinks(root);
        var manifestPath=Path.Combine(root,ManifestName);
        var signaturePath=Path.Combine(root,SignatureName);
        SourceWorkspace.CheckLinks(manifestPath);
        SourceWorkspace.CheckLinks(signaturePath);
        var signature=ReadBoundedFile(signaturePath,4096);
        var bytes=ReadBoundedFile(manifestPath,64*1024*1024);
        if(!trustedKey.VerifyData(bytes,signature,HashAlgorithmName.SHA256)){
            throw new InvalidDataException("信頼済みの公開鍵でバックアップの署名を確認できません。");
        }
        var manifest=JsonSerializer.Deserialize<DatabaseBackupManifest>(bytes,ManagementJson.Options)
            ??throw new InvalidDataException("バックアップのマニフェストを読み取れません。");
        ValidateManifest(manifest,cancellation);
        if(manifest.ProductVersion!=ProductVersion||manifest.OperatingSystem!=CurrentOperatingSystem
            ||manifest.Architecture!=RuntimeInformation.ProcessArchitecture.ToString()){
            throw new NotSupportedException("バックアップと復元先の Seamless バージョン、OS、CPU アーキテクチャが一致しません。");
        }
        if(verifiedCopy is not null){
            if(ManagementPlacement.Overlaps(root,verifiedCopy)){throw new IOException("復元検証先はバックアップ元と別の場所を指定してください。");}
            SourceWorkspace.CheckLinks(verifiedCopy);
            if(Path.Exists(verifiedCopy)){throw new IOException("復元検証先には未使用のフォルダーを指定してください。");}
            cancellation.ThrowIfCancellationRequested();
            Directory.CreateDirectory(verifiedCopy);
        }
        foreach(var expected in manifest.Files){
            cancellation.ThrowIfCancellationRequested();
            var relative=expected.Path.Replace('/',Path.DirectorySeparatorChar);
            var source=Path.Combine(root,relative);
            SourceWorkspace.CheckLinks(source);
            string? target=null;
            if(verifiedCopy is not null){target=Path.Combine(verifiedCopy,relative);}
            if(Digest(source,expected.Path,target,cancellation)!=expected){
                throw new InvalidDataException("ファイルがバックアップのマニフェストと一致しません。"+expected.Path);
            }
        }
        if(copyEnvelope&&verifiedCopy is not null){
            WriteDurably(Path.Combine(verifiedCopy,ManifestName),bytes);
            WriteDurably(Path.Combine(verifiedCopy,SignatureName),signature);
        }
        return manifest;
    }

    private static void ValidateManifest(DatabaseBackupManifest manifest,CancellationToken cancellation){
        cancellation.ThrowIfCancellationRequested();
        if(manifest.Format!=1||manifest.Id==Guid.Empty||string.IsNullOrWhiteSpace(manifest.DatabaseId)
            ||!ManagementPlacement.IsEntryName(manifest.Database)||manifest.PublishedVersion<1||manifest.Position<0
            ||manifest.SavedAt==default||manifest.CompletedAt<manifest.SavedAt||!IsHash(manifest.ArtifactHash)||manifest.Files is not{Length:>0}){
            throw new InvalidDataException("バックアップのマニフェストの項目が不正です。");
        }
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase){ManifestName,SignatureName};
        foreach(var item in manifest.Files){
            cancellation.ThrowIfCancellationRequested();
            if(item is null||item.Size<0||!IsHash(item.Sha256)||!IsRelativeName(item.Path)||!names.Add(item.Path)){
                throw new InvalidDataException("バックアップのファイル一覧が不正です。");
            }
        }
    }

    private static readonly SearchValues<char> InvalidFileNameChars=SearchValues.Create(Path.GetInvalidFileNameChars());
    private static readonly SearchValues<char> HexDigits=SearchValues.Create("0123456789abcdefABCDEF");

    private static bool IsRelativeName(string? name){
        if(string.IsNullOrEmpty(name)||name.Contains('\\')||name.Contains(':')){return false;}
        var path=name.AsSpan();
        foreach(var range in path.Split('/')){
            var part=path[range];
            if(part.IsEmpty||part[^1] is '.' or ' '||part.ContainsAny(InvalidFileNameChars)){return false;}
        }
        return true;
    }

    private static bool IsHash(string? value)=>value is{Length:64}&&!value.AsSpan().ContainsAnyExcept(HexDigits);

    private static IEnumerable<string> ListFiles(string directory,CancellationToken cancellation){
        cancellation.ThrowIfCancellationRequested();
        SourceWorkspace.CheckLinks(directory);
        foreach(var path in Directory.EnumerateFileSystemEntries(directory)){
            cancellation.ThrowIfCancellationRequested();
            SourceWorkspace.CheckLinks(path);
            if(Directory.Exists(path)){
                foreach(var child in ListFiles(path,cancellation)){yield return child;}
            }else{yield return path;}
        }
    }

    private static DatabaseBackupFile Digest(string source,string relative,string? target,CancellationToken cancellation){
        using var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,1,FileOptions.SequentialScan);
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var output=OpenCopy(target);
        var buffer=ArrayPool<byte>.Shared.Rent(256*1024);
        long length=0;
        try{
            while(true){
                cancellation.ThrowIfCancellationRequested();
                var read=input.Read(buffer);
                if(read==0){break;}
                hash.AppendData(buffer,0,read);
                output?.Write(buffer,0,read);
                length+=read;
            }
            output?.Flush(flushToDisk:true);
            return new(relative,length,Convert.ToHexString(hash.GetHashAndReset()));
        }finally{
            ArrayPool<byte>.Shared.Return(buffer,clearArray:true);
        }
    }

    private static FileStream? OpenCopy(string? target){
        if(target is null){return null;}
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        return new(target,FileMode.CreateNew,FileAccess.Write,FileShare.None);
    }

    internal static void WriteDurably(string path,byte[] content){
        using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        output.Write(content);
        output.Flush(flushToDisk:true);
    }

    private static byte[] ReadBoundedFile(string path,int limit){
        using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(input.Length<=0||input.Length>limit){throw new InvalidDataException("マニフェストまたは署名のサイズが不正です。");}
        var content=new byte[(int)input.Length];
        input.ReadExactly(content);
        return content;
    }

    internal static ECDsa ReadRecoveryKey(string path){
        SourceWorkspace.CheckLinks(path);
        var encoding=ReadBoundedFile(path,4096);
        var key=ECDsa.Create();
        try{
            key.ImportSubjectPublicKeyInfo(encoding,out var read);
            if(read!=encoding.Length){throw new InvalidDataException("復旧用の確認ファイルの形式が不正です。");}
            return key;
        }catch{
            key.Dispose();
            throw;
        }
    }
}
