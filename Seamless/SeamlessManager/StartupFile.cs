using System.Diagnostics;
namespace Seamless.Management;
/// <summary>起動中の Server が場所を知らせるファイルの読み書き。</summary>
internal static class StartupFile{
    /// <summary>公開されたファイルを読む。まだ無ければ null。読んでいる間も、書き手が差し替えたり消したりできるように開く。</summary>
    internal static string? Read(string path){
        var clock=Stopwatch.StartNew();
        while(true){
            try{
                using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                using var reader=new StreamReader(stream);
                return reader.ReadToEnd();
            }catch(Exception error)when(error is FileNotFoundException or DirectoryNotFoundException){return null;}
            // Windows は、名前を付け替えている一瞬だけ開くことを断る。「無い」と答えると稼働中の Server を見落とすので、終わるまで待つ。
            catch(Exception error)when(error is IOException or UnauthorizedAccessException&&clock.Elapsed<TimeSpan.FromSeconds(2)){Thread.Sleep(1);}
        }
    }
    // 読み手はファイルの出現を起動完了とみなす。書き込みを閉じてから同じディレクトリ内で公開する。
    internal static void Publish(string path,string text,bool overwrite=false,CancellationToken cancellation=default){
        cancellation.ThrowIfCancellationRequested();
        var destination=Path.GetFullPath(path);
        var temporary=Path.Combine(Path.GetDirectoryName(destination)!,Path.GetRandomFileName());
        var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        try{
            using(stream){stream.Write(System.Text.Encoding.UTF8.GetBytes(text));}
            cancellation.ThrowIfCancellationRequested();
            // Windows の上書きつきの名前変更は、読み手が開いていると失敗する。先に消せば、読み手は古い内容を最後まで読める。
            if(overwrite){File.Delete(destination);}
            File.Move(temporary,destination);
        }catch{
            File.Delete(temporary);
            throw;
        }
    }
}
