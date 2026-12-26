using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Win32.SafeHandles;
using Seamless.Execution;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// メモリの上限から溢れた塊の置き場。一時ファイルなので、閉じると消える。
/// 書いた塊は書き換えない。塊の行がすべて不要になったら、その場所を同じ大きさの別の塊に使う。
/// </summary>
internal sealed class SpillFile:IDisposable{
    private readonly ResourceReservation disk;
    private readonly string path;
    private readonly System.Collections.Generic.Dictionary<int,Stack<long>> free=[];
    private SafeFileHandle? handle;
    private long end;
    internal SpillFile(string directory,ResourceReservation disk){
        this.path=Path.Combine(directory,"spill-"+Guid.NewGuid().ToString("N")+".tmp");
        this.disk=disk;
    }
    internal unsafe long Write(byte* data,int used,int size){
        this.handle??=File.OpenHandle(this.path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,FileOptions.DeleteOnClose|FileOptions.RandomAccess);
        long at;
        if(this.free.TryGetValue(size,out var places)&&places.TryPop(out at)){
            try{
                RandomAccess.Write(this.handle,new ReadOnlySpan<byte>(data,used),at);
            }catch{
                places.Push(at);
                throw;
            }
            return at;
        }else{
            at=this.end;
            this.disk.Resize(checked(this.end+size));
            RandomAccess.Write(this.handle,new ReadOnlySpan<byte>(data,used),at);
            this.end+=size;
            return at;
        }
    }
    internal unsafe void Read(byte* to,int length,long at){
        var rest=new Span<byte>(to,length);
        while(!rest.IsEmpty){
            var read=RandomAccess.Read(this.handle!,rest,at);
            if(read==0){
                throw new EndOfStreamException("The spill file ends before the row it should hold.");
            }
            rest=rest[read..];
            at+=read;
        }
    }
    internal void Free(long at,int size){
        if(!this.free.TryGetValue(size,out var places)){
            places=new();
            this.free.Add(size,places);
        }else{
        }
        places.Push(at);
    }
    public void Dispose(){
        this.handle?.Dispose();
        this.disk.Dispose();
    }
}
