using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
namespace Seamless.Execution;
public sealed class TemporaryFile:Stream{
    private readonly ExecutionScope scope;
    private readonly string path;
    private readonly FileStream stream;
    private readonly ResourceReservation reservation;
    private readonly SequentialTemporaryFiles? reuse;
    private readonly string? reuseParent;
    private bool disposed;
    internal TemporaryFile(ExecutionScope scope,string path,SequentialTemporaryFiles? reuse=null,string? reuseParent=null,bool existing=false){
        this.scope=scope;this.path=path;this.reuse=reuse;this.reuseParent=reuseParent;
        this.reservation=scope.Budget.ReserveTemporaryStorage(0);
        try{this.stream=new(path,existing?FileMode.Open:FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,1,FileOptions.None);}
        catch{this.reservation.Dispose();throw;}
    }
    public override bool CanRead=>!this.disposed;
    public override bool CanWrite=>!this.disposed;
    public override bool CanSeek=>!this.disposed;
    public override long Length{get{this.Check();return this.stream.Length;}}
    public override long Position{get{this.Check();return this.stream.Position;}set{this.Check();this.stream.Position=value;}}
    private void Check(){ObjectDisposedException.ThrowIf(this.disposed,this);this.scope.ThrowIfUnavailable();}
    public override void Flush(){this.Check();using var cpu=CpuScheduler.SuspendForIo();this.stream.Flush();}
    public override long Seek(long offset,SeekOrigin origin){this.Check();return this.stream.Seek(offset,origin);}
    public override int Read(byte[] buffer,int offset,int count)=>this.Read(buffer.AsSpan(offset,count));
    public override int Read(Span<byte> buffer){
        this.Check();using var cpu=CpuScheduler.SuspendForIo();
        var bytes=this.stream.Read(buffer);
        this.scope.Budget.RecordTemporaryRead(bytes);
        return bytes;
    }
    public override void Write(byte[] buffer,int offset,int count)=>this.Write(buffer.AsSpan(offset,count));
    public override void Write(ReadOnlySpan<byte> buffer){
        this.Check();
        var previous=this.reservation.Bytes;
        this.reservation.Resize(Math.Max(previous,checked(this.stream.Position+buffer.Length)));
        try{using var cpu=CpuScheduler.SuspendForIo();this.stream.Write(buffer);this.scope.Budget.RecordTemporaryWrite(buffer.Length);}
        catch{this.reservation.Resize(this.stream.Length);throw;}
    }
    public override void SetLength(long value){
        this.Check();
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        var previous=this.reservation.Bytes;
        if(value>previous){this.reservation.Resize(value);}
        try{this.stream.SetLength(value);this.reservation.Resize(value);}
        catch{this.reservation.Resize(this.stream.Length);throw;}
    }
    internal Microsoft.Win32.SafeHandles.SafeFileHandle Handle=>this.stream.SafeFileHandle;
    /// <summary>
    /// メモリマップして使うために、ディスクの場所を先に取って伸ばす。伸ばした所の中身は0。
    /// 場所を取らずに使うと、ディスクが一杯のときに、例外にならずプログラムごと落ちる。
    /// </summary>
    /// <returns>ディスクの上限を超えるので伸ばせなければ false。</returns>
    internal bool TryAllocate(long bytes){
        this.Check();
        var from=this.stream.Length;
        if(!this.reservation.TryResize(bytes)){
            return false;
        }else{
        }
        try{
            using var cpu=CpuScheduler.SuspendForIo();
            var zeros=new byte[(int)Math.Min(bytes-from,1<<16)];
            this.stream.Position=from;
            for(var left=bytes-from;left>0;left-=zeros.Length){
                this.stream.Write(zeros.AsSpan(0,(int)Math.Min(zeros.Length,left)));
            }
            return true;
        }catch{
            this.reservation.Resize(this.stream.Length);
            throw;
        }
    }
    protected override void Dispose(bool disposing){
        if(!disposing||this.disposed){base.Dispose(disposing);return;}
        this.disposed=true;
        var kept=false;
        try{kept=this.reuse?.TryKeep(this.reuseParent!,this.path,this.stream)==true;}
        finally{
            try{
                if(!kept){
                    try{this.stream.Dispose();}
                    finally{File.Delete(this.path);}
                }
            }finally{this.reservation.Dispose();this.scope.Release(this);base.Dispose(disposing);}
        }
    }
}
