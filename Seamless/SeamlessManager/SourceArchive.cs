using System.Security.Cryptography;
using System.Text.Json;

namespace Seamless.Management;

public sealed record DefinitionExport(Definition Definition,long BaseVersion,long DraftRevision);
/// <summary>C#・REL ファイルを編集してから取り込める交換形式。インポートは保存・実行・適用を行わない。</summary>
public static class SourceArchive{
    private const string Manifest="definition.seamless.json";

    private static string RelativePath(SourceFile file)=>
        file.Path.Replace('\\',Path.DirectorySeparatorChar).Replace('/',Path.DirectorySeparatorChar);

    public static void Export(string directory,DefinitionExport export){
        var source=export.Definition.Source;
        SourceEditor.Validate(source);
        directory=Path.GetFullPath(directory);
        if(Directory.Exists(directory)&&Directory.EnumerateFileSystemEntries(directory).Any()){
            throw new IOException("空の出力先を指定してください。");
        }
        foreach(var file in source.Files){
            if(SourceEditor.PathKey(file.Path).StartsWith(Manifest+"/",StringComparison.OrdinalIgnoreCase)){
                throw new ManagementException("InvalidRequest","定義ファイルの名前をフォルダーに使用できません。"+file.Path);
            }
        }
        foreach(var file in source.Files){
            var path=Path.Combine(directory,RelativePath(file));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path,file.Text);
        }
        File.WriteAllText(Path.Combine(directory,Manifest),JsonSerializer.Serialize(export,ManagementJson.Options));
    }
    public static DefinitionExport Import(string manifest){
        manifest=Path.GetFullPath(manifest);
        var directory=Path.GetDirectoryName(manifest)!;
        var export=JsonSerializer.Deserialize<DefinitionExport>(File.ReadAllText(manifest),ManagementJson.Options)
            ??throw new InvalidDataException("定義がありません。");
        var source=ReadSources(export.Definition.Source,Resolve);
        return export with{Definition=export.Definition with{Source=source}};

        string Resolve(SourceFile file){
            var path=Path.Combine(directory,RelativePath(file));
            FileSystemInfo? current=new FileInfo(path);
            while(current is not null&&current.FullName!=directory){
                if((current.Attributes&FileAttributes.ReparsePoint)!=0){
                    throw new InvalidDataException("ソースのリンクは明示的に解決してください。");
                }
                current=current is FileInfo info?info.Directory:((DirectoryInfo)current).Parent;
            }
            return path;
        }
    }

    internal static SourceSnapshot ReadSources(SourceSnapshot source,Func<SourceFile,string> resolve){
        SourceEditor.Validate(source);
        var remaining=SourceEditor.MaxCharacters;
        var files=new SourceFile[source.Files.Length];
        for(var i=0;i<files.Length;i++){
            var file=source.Files[i];
            files[i]=new(file.Path,ReadText(resolve(file),ref remaining,"InvalidRequest"));
        }
        return source with{Files=files};
    }

    internal static string ReadText(string path,ref int remaining,string errorCode,SHA256? hash=null){
        using var stream=File.OpenRead(path);
        // BOM 付き UTF-32 でも収まらないサイズだけ、デコード前に拒否する。
        if(stream.Length>4L*(remaining+1)){throw TooLarge();}
        // 変更検出には BOM を含む、実際に読み込んだバイト列を使う。
        using var hashed=hash is null?null:new CryptoStream(stream,hash,CryptoStreamMode.Read);
        using var reader=new StreamReader((Stream?)hashed??stream);
        var text=reader.ReadToEnd();
        if(text.Length>remaining){throw TooLarge();}
        remaining-=text.Length;
        return text;

        ManagementException TooLarge()=>new(errorCode,"ソースの合計容量が上限を超えています。"+path);
    }
}
