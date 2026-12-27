using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Seamless.Management.Server;

internal enum GenerationArea{Other,Root,Data,Store,Wal}

internal static class ManagementPlacement{
    internal static GenerationArea ChildArea(GenerationArea parent,ReadOnlySpan<char> name)=>parent switch{
        GenerationArea.Root when name is "data"=>GenerationArea.Data,
        GenerationArea.Data when name is "store-v2"=>GenerationArea.Store,
        GenerationArea.Data when name is "wal-v2"=>GenerationArea.Wal,
        _=>GenerationArea.Other
    };

    internal static bool IsPreparedPlacement(GenerationArea area,ReadOnlySpan<char> name)=>
        area==GenerationArea.Store&&name is global::Seamless.Execution.Store.PreparedPlacementFileName;

    internal static bool IsMemfs(DriveInfo drive)=>drive.DriveFormat is{} format&&
        (format.Equals("MEMFS",StringComparison.OrdinalIgnoreCase)||format.Equals("WinFsp-MEMFS",StringComparison.OrdinalIgnoreCase));

    internal static string DirectoryPath(string path,bool allowShortcut=false,bool preferShortcut=false){
        string? target;
        var shortcut=OperatingSystem.IsWindows()?path+".lnk":null;
        if(shortcut is not null&&File.Exists(shortcut)){
            if(!allowShortcut){throw new IOException("この場所ではショートカットを使用できません。"+shortcut);}
            if(!preferShortcut&&(new DirectoryInfo(path).LinkTarget is not null||Path.Exists(path))){
                throw new IOException("配置が重複しています。"+path+" / "+shortcut);
            }
            SourceWorkspace.CheckLinks(shortcut);
            target=ReadShortcut(shortcut);
        }else{
            target=new DirectoryInfo(path).LinkTarget;
        }
        if(target is null){
            SourceWorkspace.CheckLinks(path);
            if(File.Exists(path)){throw new IOException("フォルダーを指定してください。"+path);}
            return path;
        }
        var resolved=Path.TrimEndingDirectorySeparator(Path.GetFullPath(target,Path.GetDirectoryName(path)!));
        SourceWorkspace.CheckLinks(resolved);
        if(!Directory.Exists(resolved)){throw new DirectoryNotFoundException("保存先に接続できません。"+path+" → "+resolved);}
        if(Overlaps(path,resolved)){throw new IOException("配置の内側または親を指すリンクは使用できません。"+path+" → "+resolved);}
        return resolved;
    }

    internal static string ReadShortcut(string path){
        if(!OperatingSystem.IsWindows()){throw new PlatformNotSupportedException();}
        var type=Type.GetTypeFromProgID("WScript.Shell",throwOnError:true)!;
        dynamic shell=Activator.CreateInstance(type)!;
        try{
            dynamic shortcut=shell.CreateShortcut(path);
            try{
                string target=shortcut.TargetPath;
                if(!Path.IsPathFullyQualified(target)||target.StartsWith(@"\\",StringComparison.Ordinal)||!string.IsNullOrEmpty((string)shortcut.Arguments)){
                    throw new IOException("ローカルフォルダーを指すショートカットを指定してください。"+path);
                }
                return target;
            }finally{Marshal.FinalReleaseComObject(shortcut);}
        }finally{Marshal.FinalReleaseComObject(shell);}
    }

    internal static void CreateShortcut(string path,string target){
        if(!OperatingSystem.IsWindows()){throw new PlatformNotSupportedException();}
        var type=Type.GetTypeFromProgID("WScript.Shell",throwOnError:true)!;
        dynamic shell=Activator.CreateInstance(type)!;
        try{
            dynamic shortcut=shell.CreateShortcut(path);
            try{
                shortcut.TargetPath=target;
                shortcut.Save();
            }finally{Marshal.FinalReleaseComObject(shortcut);}
        }finally{Marshal.FinalReleaseComObject(shell);}
    }

    internal static bool IsFlatGeneration(string relative)=>
        relative.Length==44&&relative.StartsWith("generations",StringComparison.Ordinal)&&relative[11] is '/' or '\\'&&
        Guid.TryParseExact(relative.AsSpan(12),"N",out _);

    internal static bool IsNamedGeneration(string relative,out string name,out string version)=>
        ManagementStore.TryNamedGeneration(relative,out name,out version)&&
        (TryVersionDirectory(version,out _)||IsPendingDirectory(version));

    internal static string GenerationPath(string root,string relative){
        if(IsFlatGeneration(relative)){return Path.Combine(root,"generations",relative[12..]);}
        if(!IsNamedGeneration(relative,out var name,out var version)){
            throw new InvalidDataException("世代の保存先が不正です。"+relative);
        }
        var path=Path.Combine(DirectoryPath(Path.Combine(root,"generations",name),allowShortcut:true),version);
        SourceWorkspace.CheckLinks(path);
        return path;
    }

    internal static bool IsEntryName(string? name)=>!string.IsNullOrEmpty(name)&&name!="."&&name!=".."&&
        !name.Equals("system",StringComparison.OrdinalIgnoreCase)&&!name.EndsWith(".lnk",StringComparison.OrdinalIgnoreCase)&&
        !name.EndsWith('.')&&!name.EndsWith(' ')&&!name.Any(c=>char.IsControl(c)||"<>:\"/\\|?*".Contains(c));

    internal static string VersionDirectory(long version)=>"v"+version.ToString("D6",global::System.Globalization.CultureInfo.InvariantCulture);

    private static bool IsSuffix(ReadOnlySpan<char> text)=>text.Length==32&&text.IndexOfAnyExcept("0123456789abcdef")<0;

    internal static bool IsPendingDirectory(string name)=>name.StartsWith(".pending-",StringComparison.Ordinal)&&IsSuffix(name.AsSpan(9));

    internal static bool TryVersionDirectory(string name,out long version){
        version=0;
        if(name.Length<7||name[0]!='v'){return false;}
        var digits=name.AsSpan(1);
        var separator=digits.IndexOf('-');
        if(separator>=0){
            if(!IsSuffix(digits[(separator+1)..])){return false;}
            digits=digits[..separator];
        }
        // D6 は6桁までゼロ埋めし、7桁以上には先頭のゼロを付けない。
        return digits.Length is >=6 and <=19&&(digits.Length==6||digits[0]!='0')&&
            digits.IndexOfAnyExceptInRange('0','9')<0&&long.TryParse(digits,global::System.Globalization.NumberStyles.None,
                global::System.Globalization.CultureInfo.InvariantCulture,out version)&&version>0;
    }

    internal const string PlacementIdentity=".seamless-generation";

    internal static void CheckData(string generation){
        var paths=DataPaths(generation);
        if(!Directory.Exists(paths[0].Path)){throw new DirectoryNotFoundException("公開世代のデータがありません。"+paths[0].Path);}
        var identityPath=Path.Combine(generation,PlacementIdentity);
        SourceWorkspace.CheckLinks(identityPath);
        var identity=File.Exists(identityPath)?File.ReadAllText(identityPath):null;
        foreach(var (role,logical,path) in paths){
            if(identity is null&&logical==path){continue;}
            var marker=Path.Combine(path,PlacementIdentity);
            SourceWorkspace.CheckLinks(marker);
            if(identity is null||!File.Exists(marker)||File.ReadAllText(marker)!=identity+"/"+role){
                throw new IOException("公開世代と保存先の識別情報が一致しません。"+logical+" → "+path);
            }
        }
    }

    internal static string? PublishedStorageIssue(string generation){
        var paths=DataPaths(generation);
        var wal=paths[2].Path;
        try{
            if(!Directory.EnumerateFiles(wal,"segment-*.wal").Any()){return "取引ログ (WAL) がありません。 "+wal;}
        }catch(DirectoryNotFoundException){return "取引ログ (WAL) の保存先がありません。 "+wal;}
        var metadata=Path.Combine(paths[1].Path,"store.json");
        SourceWorkspace.CheckLinks(metadata);
        try{
            using var file=new FileStream(metadata,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            if(file.Length>64L<<20){return "ストアの管理情報が診断の読み取り上限を超えています。 "+metadata;}
            using var json=System.Text.Json.JsonDocument.Parse(file);
            var root=json.RootElement;
            if(root.ValueKind!=System.Text.Json.JsonValueKind.Object||
                !root.TryGetProperty("Format",out var format)||format.ValueKind!=System.Text.Json.JsonValueKind.String||format.GetString()!=global::Seamless.Execution.Store.FormatName||
                !root.TryGetProperty("Checkpoints",out var checkpoints)||checkpoints.ValueKind!=System.Text.Json.JsonValueKind.Array){
                return "ストアの管理情報の形式が不正です。 "+metadata;
            }
        }catch(FileNotFoundException){return "ストアの管理情報がありません。 "+metadata;}
        catch(DirectoryNotFoundException){return "ストアの保存先がありません。 "+paths[1].Path;}
        catch(System.Text.Json.JsonException error){return "ストアの管理情報を解釈できません。 "+metadata+" "+error.Message;}
        return null;
    }

    internal static void SealData(string generation){
        var paths=DataPaths(generation);
        var identity=Guid.NewGuid().ToString("N");
        foreach(var (role,_,path) in paths){
            Directory.CreateDirectory(path);
            SourceWorkspace.Atomic(Path.Combine(path,PlacementIdentity),identity+"/"+role);
        }
        SourceWorkspace.Atomic(Path.Combine(generation,PlacementIdentity),identity);
    }

    private static (string Role,string Logical,string Path)[] DataPaths(string generation){
        var data=DirectoryPath(Path.Combine(generation,"data"));
        var store=DirectoryPath(Path.Combine(data,"store-v2"));
        var wal=DirectoryPath(Path.Combine(data,"wal-v2"));
        if(Overlaps(store,wal)||Overlaps(store,generation)&&store!=Path.Combine(generation,"data","store-v2")
            ||Overlaps(wal,generation)&&wal!=Path.Combine(generation,"data","wal-v2")){
            throw new IOException("データとWALには独立した保存先を指定してください。"+generation);
        }
        return [("data",Path.Combine(generation,"data"),data),("store-v2",Path.Combine(data,"store-v2"),store),("wal-v2",Path.Combine(data,"wal-v2"),wal)];
    }

    internal static bool OverlapsGeneration(string generation,string path)=>
        Overlaps(generation,path)||DataPaths(generation).Any(item=>Overlaps(item.Path,path));

    internal static bool Overlaps(string first,string second)=>Contains(first,second)||Contains(second,first);

    private static bool Contains(string parent,string child){
        var relative=Path.GetRelativePath(parent,child);
        return !Path.IsPathRooted(relative)&&relative!=".."&&!relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal);
    }

    internal static bool HasDatabaseEntry(string root,DefinitionVersion version){
        if(!ManagementStore.IsPublishedDatabasePath(version)){return false;}
        _=ManagementStore.TryNamedGeneration(version.StoragePath,out var name,out _);
        var path=Path.Combine(root,"generations",name);
        return Directory.Exists(path)||File.Exists(path)||new DirectoryInfo(path).LinkTarget is not null
            ||OperatingSystem.IsWindows()&&File.Exists(path+".lnk");
    }

    internal static void InheritData(string prior,string next,List<string>? allocated=null){
        CheckData(prior);
        var oldData=Path.Combine(prior,"data");
        var newData=Path.Combine(next,"data");
        var oldTarget=DirectoryPath(oldData);
        if(oldTarget!=oldData){CreateNextLink(oldTarget,newData,next,allocated);}
        var newTarget=DirectoryPath(newData);
        foreach(var name in new[]{"store-v2","wal-v2"}){
            var previous=Path.Combine(oldTarget,name);
            var target=DirectoryPath(previous);
            if(target!=previous){CreateNextLink(target,Path.Combine(newTarget,name),next,allocated);}
        }
    }

    private static void CreateNextLink(string previous,string link,string generation,List<string>? allocated){
        var destination=Path.Combine(Path.GetDirectoryName(previous)!,
            Path.GetFileName(previous)+"-"+Path.GetFileName(generation)+"-"+Guid.NewGuid().ToString("N"));
        SourceWorkspace.CheckLinks(destination);
        Directory.CreateDirectory(destination);
        allocated?.Add(destination);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        CreateDirectoryLink(link,destination);
    }

    internal static void CreateDirectoryLink(string link,string destination){
        if(Directory.Exists(link)||File.Exists(link)||new DirectoryInfo(link).LinkTarget is not null){
            throw new IOException("リンクの作成先は未使用の場所を指定してください。"+link);
        }
        if(!OperatingSystem.IsWindows()){
            Directory.CreateSymbolicLink(link,destination);
            return;
        }
        // 次世代の配置には、通常ユーザーでも作れるWindowsのジャンクションを使う。
        var substitute=Encoding.Unicode.GetBytes(@"\??\"+destination);
        var print=Encoding.Unicode.GetBytes(destination);
        var payload=new byte[checked(20+substitute.Length+print.Length)];
        BinaryPrimitives.WriteUInt32LittleEndian(payload,0xA0000003); // IO_REPARSE_TAG_MOUNT_POINT
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(4),checked((ushort)(payload.Length-8)));
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(10),checked((ushort)substitute.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(12),checked((ushort)(substitute.Length+2)));
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(14),checked((ushort)print.Length));
        substitute.CopyTo(payload,16);
        print.CopyTo(payload,18+substitute.Length);
        Directory.CreateDirectory(link);
        try{
            using var directory=CreateFile(link,0x40000000,0,IntPtr.Zero,3,0x02200000,IntPtr.Zero);
            if(directory.IsInvalid||!DeviceIoControl(directory,0x000900A4,payload,payload.Length,IntPtr.Zero,0,out _,IntPtr.Zero)){
                throw new IOException("ジャンクションを作成できません。"+link,new Win32Exception(Marshal.GetLastWin32Error()));
            }
        }catch{
            if(new DirectoryInfo(link).LinkTarget is null){Directory.Delete(link);}
            throw;
        }
    }

    [DllImport("kernel32.dll",EntryPoint="CreateFileW",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern SafeFileHandle CreateFile(string file,uint access,uint share,IntPtr security,uint creation,uint flags,IntPtr template);

    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle file,uint control,byte[] input,int inputSize,IntPtr output,int outputSize,out int returned,IntPtr overlapped);
}
