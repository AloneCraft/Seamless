namespace Seamless.Management;

/// <summary>管理領域のファイルを扱う。リンクを拒み、書き換えは一時ファイルから置き換える。</summary>
internal static class ManagedFiles{
    internal static void CheckLinks(string path){var full=Path.GetFullPath(path);FileSystemInfo? item=new FileInfo(full);if(Directory.Exists(full)){item=new DirectoryInfo(full);}while(item is not null){if(item.LinkTarget is not null||item.Exists&&(item.Attributes&FileAttributes.ReparsePoint)!=0){throw new IOException("同期対象にリンクは使用できません: "+item.FullName);}if(item is FileInfo file){item=file.Directory;}else{item=((DirectoryInfo)item).Parent;}}}
    internal static void Atomic(string path,string text){
        CheckLinks(path);
        var temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            using(var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                using(var writer=new StreamWriter(stream,leaveOpen:true)){writer.Write(text);}
                stream.Flush(flushToDisk:true);
            }
            File.Move(temporary,path,overwrite:true);
        }finally{
            if(File.Exists(temporary)){File.Delete(temporary);}
        }
    }
}
