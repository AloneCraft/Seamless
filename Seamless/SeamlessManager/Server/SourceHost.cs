using System.Diagnostics;
using System.Text;
using Seamless.Database.Transfer;
namespace Seamless.Management.Server;
/// <summary>
/// 古い依存 DLL で動く実行ファイルを、別のプロセスで動かす。全体の時間は制限せず、待っている間に進みがないときだけ止める。
/// 進みとみなすのは、出力が届くことか、プロセスが CPU を使うこと。大きい DB を開いている間は、出力がなくても CPU を使う。
/// </summary>
internal sealed class SourceHost:IDisposable{
    internal static readonly TimeSpan DefaultIdleLimit=TimeSpan.FromMinutes(3);
    /// <summary>止まったプロセスも、裏の仕事で少し CPU を使う。それより多く使ったときだけ進みとみなす。</summary>
    private static readonly TimeSpan WorkingCpu=TimeSpan.FromMilliseconds(100);
    private readonly Process process;
    private readonly Task<string> error;
    private readonly TimeSpan idleLimit;
    private readonly CancellationToken cancellation;
    private readonly CancellationTokenRegistration cancelling;
    private readonly Lock gate=new();
    private readonly Timer watch;
    private bool waiting;
    private bool stalled;
    private long progressed;
    private TimeSpan cpu;
    private bool disposed;
    private SourceHost(Process process,TimeSpan idleLimit,CancellationToken cancellation){
        this.process=process;
        this.idleLimit=idleLimit;
        this.cancellation=cancellation;
        this.error=process.StandardError.ReadToEndAsync(CancellationToken.None);
        this.progressed=Stopwatch.GetTimestamp();
        var interval=idleLimit/10;
        this.watch=new(_=>this.CheckProgress(),null,interval,interval);
        this.cancelling=cancellation.Register(this.Stop);
    }
    private static SourceHost Start(string executable,string[] arguments,TimeSpan idleLimit,CancellationToken cancellation){
        cancellation.ThrowIfCancellationRequested();
        var utf8=new UTF8Encoding(false);
        var process=new Process{StartInfo=new(executable,arguments){
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
            StandardOutputEncoding=utf8,StandardErrorEncoding=utf8,WorkingDirectory=Path.GetDirectoryName(executable)!
        }};
        try{
            if(!process.Start()){
                throw new IOException("旧ホストのプロセスを起動できません。");
            }else{
                return new(process,idleLimit,cancellation);
            }
        }catch{
            process.Dispose();
            throw;
        }
    }
    /// <summary>最後まで動かし、決めた1行を出して正しく終わることを確かめる。</summary>
    internal static void RequireOutput(string executable,string[] arguments,string expected,TimeSpan idleLimit,CancellationToken cancellation){
        if(ReadOutput(executable,arguments,idleLimit,cancellation)!=expected){
            throw new ManagementException("RecoveryRequired","旧ホストで公開版を検証できません。対象の版が一致しません。");
        }else{
        }
    }
    /// <summary>最後まで動かし、正しく終わったことを確かめて、標準出力の文字を返す。</summary>
    internal static string ReadOutput(string executable,string[] arguments,TimeSpan idleLimit,CancellationToken cancellation){
        using var host=Start(executable,arguments,idleLimit,cancellation);
        using var reader=new StreamReader(new Output(host),new UTF8Encoding(false));
        var output=reader.ReadToEnd().Trim();
        host.WaitForExit();
        return output;
    }
    /// <summary>行を書き出す命令を動かし、表の番号を送って行を受け取る接続にする。</summary>
    internal static RowPipeConnection Connect(string executable,string[] arguments,TimeSpan idleLimit,CancellationToken cancellation){
        var host=Start(executable,arguments,idleLimit,cancellation);
        return new(host.process.StandardInput.BaseStream,new BufferedStream(new Output(host),1<<16),host.WaitForExit,host.Dispose);
    }
    private void CheckProgress(){
        lock(this.gate){
            if(this.disposed){
                return;
            }else{
            }
            var used=this.ReadCpu();
            if(!this.waiting||used-this.cpu>=WorkingCpu){
                // 待っていない間は、こちらが前の行を入れている
                this.cpu=used;
                this.progressed=Stopwatch.GetTimestamp();
            }else if(Stopwatch.GetElapsedTime(this.progressed)>=this.idleLimit){
                this.stalled=true;
                this.Kill();
            }else{
            }
        }
    }
    private TimeSpan ReadCpu(){
        try{
            this.process.Refresh();
            return this.process.TotalProcessorTime;
        }catch(InvalidOperationException){
            // 終わっている。出力の終わりとして伝わる
            return this.cpu;
        }
    }
    private int Read(Span<byte> buffer){
        this.Wait(true);
        int count;
        try{
            count=this.process.StandardOutput.BaseStream.Read(buffer);
        }finally{
            this.Wait(false);
        }
        if(count==0&&buffer.Length!=0){
            this.WaitForExit();
        }else{
        }
        return count;
    }
    private void Wait(bool value){
        lock(this.gate){
            this.waiting=value;
            this.progressed=Stopwatch.GetTimestamp();
        }
    }
    /// <summary>終わるのを待つ。正しく終わらなければ、旧ホストが出した理由を付けて例外にする。</summary>
    private void WaitForExit(){
        this.Wait(true);
        try{
            this.process.StandardInput.Close();
        }catch(IOException){
            // 相手が先に終わっている
        }
        try{
            this.process.WaitForExit();
        }finally{
            this.Wait(false);
        }
        this.cancellation.ThrowIfCancellationRequested();
        if(this.stalled){
            throw new TimeoutException($"旧ホストが {this.idleLimit.TotalSeconds:0} 秒間進まなかったので、止めました。");
        }else if(this.process.ExitCode!=0){
            throw new IOException($"旧ホストが途中で終わりました（終了コード {this.process.ExitCode}）。{this.error.GetAwaiter().GetResult().Trim()}");
        }else{
        }
    }
    private void Stop(){
        lock(this.gate){
            if(!this.disposed){
                this.Kill();
            }else{
            }
        }
    }
    /// <summary>止めるのは、この部品が起動したプロセスと、その子だけ。</summary>
    private void Kill(){
        try{
            this.process.Kill(entireProcessTree:true);
        }catch(InvalidOperationException){
            // もう終わっている
        }
    }
    public void Dispose(){
        lock(this.gate){
            if(this.disposed){
                return;
            }else{
                this.disposed=true;
            }
            this.Kill();
        }
        this.cancelling.Dispose();
        this.watch.Dispose();
        this.process.WaitForExit();
        this.process.Dispose();
    }
    private sealed class Output(SourceHost host):Stream{
        public override int Read(Span<byte> buffer)=>host.Read(buffer);
        public override int Read(byte[] buffer,int offset,int count)=>host.Read(buffer.AsSpan(offset,count));
        public override bool CanRead=>true;
        public override bool CanSeek=>false;
        public override bool CanWrite=>false;
        public override long Length=>throw new NotSupportedException();
        public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override void Flush(){
        }
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    }
}
