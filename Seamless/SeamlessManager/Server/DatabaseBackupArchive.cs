using System.Buffers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using SavedFormat=Seamless.Execution.SavedFormat;

namespace Seamless.Management.Server;

internal sealed record DatabaseBackupFile(string Path,long Size,string Sha256);
internal sealed record DatabaseBackupManifest(int Format,Guid Id,string DatabaseId,string Database,long PublishedVersion,
    long Position,DateTimeOffset SavedAt,DateTimeOffset CompletedAt,string ProductVersion,string OperatingSystem,
    string Architecture,int Dotnet,int SavedFormat,string ArtifactHash,DatabaseBackupFile[] Files);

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
        DatabaseBackupFile[] files;
        using(var digests=new FileDigests()){
            files=ListFiles(staging,cancellation)
                .Select(path=>digests.Digest(path,Path.GetRelativePath(staging,path).Replace(Path.DirectorySeparatorChar,'/'),null,cancellation))
                .OrderBy(static file=>file.Path,StringComparer.Ordinal).ToArray();
        }
        var manifest=new DatabaseBackupManifest(1,id,version.Definition.Id,version.Database,version.Version,position,savedAt,
            DateTimeOffset.UtcNow,ProductVersion,CurrentOperatingSystem,RuntimeInformation.ProcessArchitecture.ToString(),Environment.Version.Major,SavedFormat.CurrentNumber,version.ArtifactHash,files);
        ValidateManifest(manifest,cancellation);
        var bytes=JsonSerializer.SerializeToUtf8Bytes(manifest,ManagementJson.Options);
        WriteDurably(Path.Combine(staging,ManifestName),bytes);
        WriteDurably(Path.Combine(staging,SignatureName),signingKey.SignData(bytes,HashAlgorithmName.SHA256));
        using var publicKey=ECDsa.Create();
        publicKey.ImportSubjectPublicKeyInfo(signingKey.ExportSubjectPublicKeyInfo(),out _);
        return Verify(staging,publicKey,null,cancellation);
    }

    /// <summary>
    /// 署名とファイルの中身と、.NET の大きい版と、保存形式の番号を確かめる。Seamless の版、OS、CPU の違いでは止めない。
    /// 開いて復元するときは、<see cref="IsOtherEnvironment"/> なら、その前に見本を確かめる。
    /// </summary>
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
        if(manifest.Dotnet!=Environment.Version.Major){
            throw new NotSupportedException(SavedFormat.WrongDotnet("バックアップ",manifest.Dotnet));
        }else if(manifest.SavedFormat!=SavedFormat.CurrentNumber){
            throw new NotSupportedException($"このバックアップの保存形式は {manifest.SavedFormat} で、今の Seamless の保存形式は {SavedFormat.CurrentNumber} です。復元先は変更していません。復元するには、バックアップを作ったときの Seamless {manifest.ProductVersion} を使ってください。{SavedFormat.NoTool}");
        }else{
        }
        if(verifiedCopy is not null){
            if(ManagementPlacement.Overlaps(root,verifiedCopy)){throw new IOException("復元検証先はバックアップ元と別の場所を指定してください。");}
            SourceWorkspace.CheckLinks(verifiedCopy);
            if(Path.Exists(verifiedCopy)){throw new IOException("復元検証先には未使用のフォルダーを指定してください。");}
            cancellation.ThrowIfCancellationRequested();
            Directory.CreateDirectory(verifiedCopy);
        }
        using var digests=new FileDigests();
        foreach(var expected in manifest.Files){
            cancellation.ThrowIfCancellationRequested();
            var relative=expected.Path.Replace('/',Path.DirectorySeparatorChar);
            var source=Path.Combine(root,relative);
            SourceWorkspace.CheckLinks(source);
            string? target=null;
            if(verifiedCopy is not null){target=Path.Combine(verifiedCopy,relative);}
            if(digests.Digest(source,expected.Path,target,cancellation)!=expected){
                throw new InvalidDataException("ファイルがバックアップのマニフェストと一致しません。"+expected.Path);
            }
        }
        if(copyEnvelope&&verifiedCopy is not null){
            WriteDurably(Path.Combine(verifiedCopy,ManifestName),bytes);
            WriteDurably(Path.Combine(verifiedCopy,SignatureName),signature);
        }
        return manifest;
    }

    /// <summary>バックアップを作ったときと、Seamless の版、OS、CPU のどれかが違うか。</summary>
    internal static bool IsOtherEnvironment(DatabaseBackupManifest manifest)=>manifest.ProductVersion!=ProductVersion||IsOtherOperatingSystem(manifest)
        ||manifest.Architecture!=RuntimeInformation.ProcessArchitecture.ToString();
    internal static bool IsOtherOperatingSystem(DatabaseBackupManifest manifest)=>manifest.OperatingSystem!=CurrentOperatingSystem;
    /// <summary>違う版、OS、CPU のバックアップを復元できないときの文。</summary>
    internal static string DescribeOtherEnvironment(DatabaseBackupManifest manifest,string reason)=>
        $"別の環境で作ったバックアップなので、復元できません。{reason} 復元先の DB と登録は変更していません。バックアップを作ったとき: Seamless {manifest.ProductVersion}、{manifest.OperatingSystem}、{manifest.Architecture}。今: Seamless {ProductVersion}、{CurrentOperatingSystem}、{RuntimeInformation.ProcessArchitecture}。復元するには、バックアップを作ったときと同じ版の Seamless を、同じ OS と CPU で使ってください。";

    private static void ValidateManifest(DatabaseBackupManifest manifest,CancellationToken cancellation){
        cancellation.ThrowIfCancellationRequested();
        if(manifest.Format!=1||manifest.Id==Guid.Empty||string.IsNullOrWhiteSpace(manifest.DatabaseId)
            ||!ManagementPlacement.IsEntryName(manifest.Database)||manifest.PublishedVersion<1||manifest.Position<0
            ||manifest.SavedAt==default||manifest.CompletedAt<manifest.SavedAt||manifest.Dotnet<1||!IsHash(manifest.ArtifactHash)||manifest.Files is not{Length:>0}){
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

    // 1 回の走査内でのみ共有する。ファイルごとにハッシュを確定して初期化する。
    private sealed class FileDigests:IDisposable{
        private readonly IncrementalHash hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly byte[] buffer=ArrayPool<byte>.Shared.Rent(256*1024);

        internal DatabaseBackupFile Digest(string source,string relative,string? target,CancellationToken cancellation){
            using var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,1,FileOptions.SequentialScan);
            using var output=OpenCopy(target);
            long length=0;
            while(true){
                cancellation.ThrowIfCancellationRequested();
                var read=input.Read(this.buffer);
                if(read==0){break;}
                this.hash.AppendData(this.buffer,0,read);
                output?.Write(this.buffer,0,read);
                length+=read;
            }
            output?.Flush(flushToDisk:true);
            Span<byte> digest=stackalloc byte[SHA256.HashSizeInBytes];
            this.hash.GetHashAndReset(digest);
            return new(relative,length,Convert.ToHexString(digest));
        }

        public void Dispose(){
            ArrayPool<byte>.Shared.Return(this.buffer,clearArray:true);
            this.hash.Dispose();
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
