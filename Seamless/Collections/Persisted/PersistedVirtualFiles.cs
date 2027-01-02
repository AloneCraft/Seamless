using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Collections.Concurrent;
namespace Seamless.Collections;
/// <summary>
/// ファイルを使わないメモリストア用の、メモリ上の仮想ファイル。
/// 長さの変更は <see cref="Resize"/>(実ファイルの SetLength と同じ。増えた部分は 0 で埋める)。
/// 置き場は GC が持つので、読んでいる間にほかのスレッドが長さを変えても破棄しても、読み終わるまで残る。数を数えて押さえるより速い。
/// </summary>
internal sealed class InMemoryFileBuffer:IDisposable {
    /// <summary>置き場の単位。byte の配列は約2GBまでなので、まとめて持つ。</summary>
    [InlineArray(8)]
    private struct Unit {
        private long first;
    }
    private sealed class Block(long length) {
        private readonly Unit[] units=new Unit[checked((length+Unsafe.SizeOf<Unit>()-1)/Unsafe.SizeOf<Unit>())];
        internal readonly long Length=length;
        internal ref byte Start => ref Unsafe.As<Unit,byte>(ref MemoryMarshal.GetArrayDataReference(this.units));
        internal PersistedView Open() => new(ref this.Start,this.Length);
    }
    private Block? block=new(0);
    public long Length => this.block?.Length??0;
    public void Resize(long newLength) {
        ArgumentOutOfRangeException.ThrowIfNegative(newLength);
        using var from=this.Open();
        if(newLength==this.Length) {
            return;
        }
        var resized=new Block(newLength);
        using var to=resized.Open();
        const int Most=1<<30;
        var kept=Math.Min(this.Length,newLength);
        for(var position=0L;position<kept;position+=Most) {
            _=from.TrySpan(position,(int)Math.Min(kept-position,Most),out var bytes);
            to.Write(position,bytes);
        }
        this.block=resized;
    }
    // 途中で替わっても、場所と長さの組を崩さないように、置き場は一度だけ読む
    public PersistedView Open() {
        var block=this.block;
        ObjectDisposedException.ThrowIf(block is null,this);
        return block.Open();
    }
    /// <summary>1か所だけ読み書きするときの場所。窓を作るより速い。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref byte At(long position,int count) {
        var block=this.block;
        ObjectDisposedException.ThrowIf(block is null,this);
        if(position<0||position>block.Length-count) {
            PersistedView.ThrowOutside();
        }
        return ref Unsafe.AddByteOffset(ref block.Start,(nint)position);
    }
    public void Dispose() => this.block=null;
}

/// <summary>メモリ上の仮想ファイルの <see cref="Stream"/>。位置・読み書き・長さの変更だけを持つ。ストリームを閉じても、仮想ファイルは削除するまで残る。</summary>
internal sealed class InMemoryFileStream(InMemoryFileBuffer buffer):Stream {
    private long position;
    public InMemoryFileBuffer Buffer => buffer;
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => true;
    public override long Length => buffer.Length;
    public override long Position {
        get => this.position;
        set {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            this.position=value;
        }
    }
    public override void Flush() { }
    public override void SetLength(long value) => buffer.Resize(value);
    public override long Seek(long offset,SeekOrigin origin) {
        long next;
        if(origin==SeekOrigin.Begin) {
            next=offset;
        } else if(origin==SeekOrigin.Current) {
            next=this.position+offset;
        } else {
            next=buffer.Length+offset;
        }
        this.Position=next;
        return next;
    }
    public override int Read(byte[] bytes,int offset,int count) => this.Read(bytes.AsSpan(offset,count));
    public override int Read(Span<byte> destination) {
        var available = Math.Max(0,buffer.Length-this.position);
        var count = (int)Math.Min(available,destination.Length);
        using var view=buffer.Open();
        view.Read(this.position,destination[..count]);
        this.position+=count;
        return count;
    }
    public override void Write(byte[] bytes,int offset,int count) => this.Write(bytes.AsSpan(offset,count));
    public override void Write(ReadOnlySpan<byte> source) {
        var end = checked(this.position+source.Length);
        if(end>buffer.Length) {
            buffer.Resize(end);
        }
        using var view=buffer.Open();
        view.Write(this.position,source);
        this.position=end;
    }
}

/// <summary>
/// メモリストアの Persisted が使う仮想ファイルの置き場。仮想パスは <see cref="Prefix"/> で始まり、実ファイルの代わりに名前で引く。
/// 開く・存在確認・移動・削除は実ファイルと同じ意味で、各コレクションの根(<see cref="CreateRoot"/>)の破棄でまとめて解放する。
/// </summary>
internal static class PersistedVirtualFiles {
    public const string Prefix = "memory-persisted\\";
    private static readonly ConcurrentDictionary<string,InMemoryFileBuffer> Files = new(StringComparer.Ordinal);
    public static string CreateRoot() => Prefix+Guid.NewGuid().ToString("N");
    public static bool IsVirtual(string path) => path.StartsWith(Prefix,StringComparison.Ordinal);
    public static bool Exists(string path) => Files.ContainsKey(path);
    public static long GetLength(string path) {
        if(Files.TryGetValue(path,out var buffer)) {
            return buffer.Length;
        }
        throw new FileNotFoundException("The in-memory file does not exist.",path);
    }
    public static InMemoryFileStream Open(string path,FileMode mode) {
        InMemoryFileBuffer? buffer;
        switch(mode) {
            case FileMode.CreateNew:
                buffer=new();
                if(!Files.TryAdd(path,buffer)) {
                    buffer.Dispose();
                    throw new IOException($"The in-memory file '{path}' already exists.");
                }
                break;
            case FileMode.Create:
            case FileMode.Truncate:
                buffer=Files.GetOrAdd(path,static _ => new());
                buffer.Resize(0);
                break;
            case FileMode.Open:
                if(!Files.TryGetValue(path,out buffer)) {
                    throw new FileNotFoundException("The in-memory file does not exist.",path);
                }
                break;
            default:
                buffer=Files.GetOrAdd(path,static _ => new());
                break;
        }
        return new(buffer);
    }
    /// <summary>名前を変える。移動先に仮想ファイルがあれば置き換える(置き換えた側のバッファは解放する。開いているストリームが無いときに呼ぶ)。</summary>
    public static void Move(string source,string destination) {
        if(!Files.TryRemove(source,out var buffer)) {
            throw new FileNotFoundException("The in-memory file does not exist.",source);
        }
        InMemoryFileBuffer? replaced = null;
        Files.AddOrUpdate(destination,buffer,(_,existing) => {
            replaced=existing;
            return buffer;
        });
        replaced?.Dispose();
    }
    public static void Delete(string path) {
        if(Files.TryRemove(path,out var buffer)) {
            buffer.Dispose();
        }
    }
    /// <summary>根の下の仮想ファイルをすべて解放する。</summary>
    public static void DeleteRoot(string root) {
        var prefix = root+"\\";
        foreach(var path in Files.Keys) {
            if(path.StartsWith(prefix,StringComparison.Ordinal)) {
                Delete(path);
            }
        }
    }
}
