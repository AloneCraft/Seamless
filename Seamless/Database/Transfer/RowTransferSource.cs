using System.Buffers.Binary;
using System.IO.Pipes;
namespace Seamless.Database.Transfer;
/// <summary>書き出した物の読み方。フォルダーか、書き出す側のプログラムとのパイプ。</summary>
internal abstract class RowSource:IDisposable{
    internal abstract RowTransferManifest Manifest{get;}
    /// <summary>表1つを先頭から読む。同じ表を何度でも読める。1つを読み終えるまで、次を開かない。</summary>
    internal abstract RowFileReader Open(int index);
    /// <summary>つなぎ直して読み直せるか。ファイルは、読み直しても同じ物しか返らない。</summary>
    internal abstract bool CanReconnect{get;}
    /// <summary>途中で切れたときに、つなぎ直して同じ表を読めるようにする。</summary>
    internal abstract void Reconnect();
    /// <summary>全部を読み終えたことを伝え、書き出す側が正しく終わったことを確かめる。</summary>
    internal abstract void Finish();
    public abstract void Dispose();
}
internal sealed class RowFolder:RowSource{
    private readonly FileStream[] files;
    internal override RowTransferManifest Manifest{get;}
    /// <summary>書き出したものを開く。閉じるまで、行のファイルを変えられないようにする。</summary>
    internal RowFolder(string directory){
        this.Manifest=RowTransferManifest.Read(directory);
        var expected=this.Manifest.Tables.Select(static table=>table.File).Append(RowTransferManifest.FileName).Order(StringComparer.Ordinal);
        if(!Directory.EnumerateFileSystemEntries(directory).Select(static path=>Path.GetFileName(path)).Order(StringComparer.Ordinal).SequenceEqual(expected)){
            throw new InvalidDataException("書き出しのフォルダーのファイルが、目録と一致しません。");
        }else{
        }
        var opened=new List<FileStream>();
        try{
            foreach(var table in this.Manifest.Tables){
                opened.Add(new(Path.Combine(directory,table.File),FileMode.Open,FileAccess.Read,FileShare.Read));
            }
        }catch{
            foreach(var file in opened){
                file.Dispose();
            }
            throw;
        }
        this.files=[..opened];
    }
    internal override RowFileReader Open(int index){
        this.files[index].Position=0;
        return new(this.files[index],this.Manifest.Tables[index].Name,index,isFile:true);
    }
    internal override bool CanReconnect=>false;
    internal override void Reconnect()=>throw new NotSupportedException();
    internal override void Finish(){
    }
    public override void Dispose(){
        foreach(var file in this.files){
            file.Dispose();
        }
    }
}
/// <summary>書き出す側のプログラム1つとの接続。</summary>
/// <param name="Requests">読みたい表の番号を送る先。</param>
/// <param name="Rows">目録と行が届く元。</param>
/// <param name="WaitForExit">書き出す側が正しく終わるのを待つ。正しく終わらなければ例外。</param>
/// <param name="Close">書き出す側がまだ動いていれば止め、接続を閉じる。</param>
internal sealed record RowPipeConnection(Stream Requests,Stream Rows,Action WaitForExit,Action Close);
/// <summary>
/// 書き出す側のプログラムから、途中のファイルを作らずに読む。書き出す側は最初に、目録の長さ（4バイト）と目録を送る。
/// 受け取る側が表の番号（4バイト、0から）を送ると、その表を行のファイルと同じ形で返す。-1 を送ると終わる。
/// 受け取る側が番号を選ぶので、途中で切れた表だけを読み直せる。照合のときも、もう一度古い DB から読む。
/// </summary>
internal sealed class RowPipe:RowSource{
    private const int MaximumManifestBytes=256*1024*1024;
    private const int FinishRequest=-1;
    private readonly Func<RowPipeConnection> connect;
    private RowPipeConnection connection;
    internal override RowTransferManifest Manifest{get;}
    internal RowPipe(Func<RowPipeConnection> connect){
        this.connect=connect;
        (this.connection,this.Manifest)=Connect(connect);
    }
    private static (RowPipeConnection Connection,RowTransferManifest Manifest) Connect(Func<RowPipeConnection> connect){
        var connection=connect();
        try{
            var length=new byte[sizeof(int)];
            ReadExactly(connection.Rows,length);
            var count=BinaryPrimitives.ReadInt32LittleEndian(length);
            if(count is <=0 or >MaximumManifestBytes){
                throw new InvalidDataException("書き出す側から届いた目録の長さが正しくありません。");
            }else{
            }
            var bytes=new byte[count];
            ReadExactly(connection.Rows,bytes);
            return (connection,RowTransferManifest.Parse(bytes,"書き出す側のプログラム"));
        }catch{
            connection.Close();
            throw;
        }
    }
    private static void ReadExactly(Stream rows,byte[] buffer){
        if(rows.ReadAtLeast(buffer,buffer.Length,throwOnEndOfStream:false)!=buffer.Length){
            throw new InvalidDataException("書き出す側が、目録を送り終える前に終わりました。");
        }else{
        }
    }
    internal override RowFileReader Open(int index){
        try{
            this.Request(index);
        }catch(IOException){
            // 書き出す側が先に終わっている。行の読み取りで、途中で切れたと分かる
        }
        return new(this.connection.Rows,this.Manifest.Tables[index].Name,index,isFile:false);
    }
    internal override bool CanReconnect=>true;
    internal override void Reconnect(){
        this.connection.Close();
        var (connection,manifest)=Connect(this.connect);
        this.connection=connection;
        if(!this.Manifest.IsSameSource(manifest)){
            throw new InvalidDataException("書き出す側を起動し直したら、目録が前と違いました。");
        }else{
        }
    }
    internal override void Finish(){
        this.Request(FinishRequest);
        this.connection.WaitForExit();
    }
    private void Request(int index){
        Span<byte> bytes=stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes,index);
        this.connection.Requests.Write(bytes);
        this.connection.Requests.Flush();
    }
    public override void Dispose()=>this.connection.Close();
    /// <summary>同じプログラムの中で開いている DB を読む。書き出す側は別のスレッドで動く。</summary>
    internal static RowPipeConnection Connect(DatabaseContainer database,string receipt){
        var requests=new AnonymousPipeServerStream(PipeDirection.Out);
        var requested=new AnonymousPipeClientStream(PipeDirection.In,requests.ClientSafePipeHandle);
        var rows=new AnonymousPipeServerStream(PipeDirection.In);
        var written=new AnonymousPipeClientStream(PipeDirection.Out,rows.ClientSafePipeHandle);
        var server=Task.Run(()=>{
            using(requested)
            using(written){
                Serve(database,receipt,requested,written);
            }
        });
        return new(requests,rows,()=>server.GetAwaiter().GetResult(),()=>{
            requests.Dispose();
            rows.Dispose();
            try{
                server.Wait();
            }catch(AggregateException error) when(error.InnerException is IOException or NotSupportedException or InvalidDataException){
                // 受け取る側が先に閉じたか、書き出す側の誤りが、受け取る側に途中で切れたこととして伝わっている
            }
        });
    }
    /// <summary>書き出す側。頼まれた表を、終わりを頼まれるまで返す。受け取る側が先にいなくなれば、何もせずに終わる。</summary>
    internal static void Serve(DatabaseContainer database,string receipt,Stream requests,Stream output){
        var tables=RowTransferDeclaration.Read(database.GetType());
        var columns=RowTransfer.Describe(tables);
        using var read=database.BeginReadSession();
        var parts=RowTransfer.Open(database,tables);
        var manifest=RowTransfer.CreateManifest(database,receipt,[..tables.Select((table,index)=>
            new RowTransferTable(table.Name,table.Kind,RowTransferManifest.TableFile(index),columns[index],parts[index].Count))]).ToBytes();
        using var buffered=new BufferedStream(output,1<<16);
        Span<byte> number=stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(number,manifest.Length);
        buffered.Write(number);
        buffered.Write(manifest);
        buffered.Flush();
        while(true){
            var received=requests.ReadAtLeast(number,number.Length,throwOnEndOfStream:false);
            var index=BinaryPrimitives.ReadInt32LittleEndian(number);
            if(received==0||received==number.Length&&index==FinishRequest){
                return;
            }else if(received!=number.Length||index<0||index>=parts.Length){
                throw new InvalidDataException("受け取る側から届いた表の番号が正しくありません。");
            }else{
                var writer=new RowFileWriter(buffered,index);
                parts[index].Export(writer);
                writer.Complete();
            }
        }
    }
}
