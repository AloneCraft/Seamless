using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace Seamless.Collections;

/// <summary>Persisted のファイル形式を保ち、設定に応じてメモリマップまたは整列した直接 I/O を使う。</summary>
internal static class PersistedFile {
    public static void ValidateTuning(StorageTuning tuning) {
        if(tuning.BufferingMode==StorageBufferingMode.Unbuffered&&!OperatingSystem.IsWindows()) {
            throw new PlatformNotSupportedException("Unbuffered Persisted I/O is supported on Windows.");
        }
    }

    public static Stream Open(string path,StorageTuning tuning,FileMode mode=FileMode.OpenOrCreate,FileAccess access=FileAccess.ReadWrite,FileShare share=FileShare.Read) {
        if(PersistedVirtualFiles.IsVirtual(path)) {
            return PersistedVirtualFiles.Open(path,mode);
        }
        ValidateTuning(tuning);
        if(tuning.BufferingMode==StorageBufferingMode.Unbuffered) {
            return new NativeUnbufferedStream(path,mode,access,share,tuning);
        }
        return new FileStream(path,mode,access,share,tuning.ResolveBufferSize(),MemoryMappedListTuning.GetFileOptions(tuning));
    }

    public static void Dispose(Stream stream,PersistedFileAccessor accessor) {
        try {
            accessor.Flush();
        } finally {
            try {
                accessor.Dispose();
            } finally {
                stream.Dispose();
            }
        }
    }

    // 実ファイルと、メモリ上の仮想ファイル(メモリストア)で同じ操作を使えるようにする。
    public static bool Exists(string path) => PersistedVirtualFiles.IsVirtual(path) ? PersistedVirtualFiles.Exists(path) : File.Exists(path);
    public static long GetLength(string path) => PersistedVirtualFiles.IsVirtual(path) ? PersistedVirtualFiles.GetLength(path) : new FileInfo(path).Length;
    public static void Move(string source,string destination) {
        if(PersistedVirtualFiles.IsVirtual(source)) {
            PersistedVirtualFiles.Move(source,destination);
        } else {
            File.Move(source,destination,overwrite:true);
        }
    }
    public static void Delete(string path) {
        if(PersistedVirtualFiles.IsVirtual(path)) {
            PersistedVirtualFiles.Delete(path);
        } else {
            File.Delete(path);
        }
    }
    /// <summary>ファイルの置き場のフォルダを作る。仮想パスにはフォルダが無いので何もしない。</summary>
    public static void EnsureDirectory(string? directoryPath) {
        if(!string.IsNullOrEmpty(directoryPath)&&!PersistedVirtualFiles.IsVirtual(directoryPath)) {
            Directory.CreateDirectory(directoryPath);
        }
    }

    public static void FlushToDisk(Stream stream) {
        if(stream is InMemoryFileStream) {
            return;
        }
        if(stream is FileStream file) {
            file.Flush(flushToDisk:true);
        } else if(stream is NativeUnbufferedStream direct) {
            direct.Flush(flushToDisk:true);
        } else {
            throw new ArgumentException("Unknown persisted file backend.",nameof(stream));
        }
    }
}

/// <summary>
/// Buffered では既存のメモリマップを使い、Unbuffered では直接 I/O だけを使う。
/// 中身は、<see cref="Open"/> で押さえている間だけ読み書きする。押さえている間にほかのスレッドが閉じても、離すまで解放しない。
/// </summary>
internal sealed class PersistedFileAccessor:IDisposable {
    private readonly MemoryMappedFile? mappedFile;
    private readonly NativeUnbufferedStream? direct;
    private readonly InMemoryFileBuffer? memory;
    internal MemoryMappedViewAccessor? MappedAccessor { get; }

    public PersistedFileAccessor(Stream stream) {
        if(stream is InMemoryFileStream inMemory) {
            this.memory=inMemory.Buffer;
            return;
        }
        if(stream is NativeUnbufferedStream direct) {
            this.direct=direct;
            return;
        }
        if(stream is not FileStream file) {
            throw new ArgumentException("Unknown persisted file backend.",nameof(stream));
        }
        this.mappedFile=MemoryMappedFile.CreateFromFile(file,null,file.Length,MemoryMappedFileAccess.ReadWrite,HandleInheritability.None,leaveOpen:true);
        try {
            this.MappedAccessor=this.mappedFile.CreateViewAccessor(0,file.Length,MemoryMappedFileAccess.ReadWrite);
        } catch {
            this.mappedFile.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 続けて読み書きする間、中身を押さえる。1件ずつ押さえるより速い。
    /// 利用者の処理を呼ぶ前、ファイルを伸ばす前、閉じる前に離す。
    /// </summary>
    public PersistedView Open() {
        if(this.MappedAccessor is { } mapped) {
            return new(mapped.SafeMemoryMappedViewHandle,mapped.PointerOffset,mapped.Capacity);
        } else if(this.memory is { } memory) {
            return memory.Open();
        } else {
            return new(this.direct!);
        }
    }

    /// <summary>中身が GC の持つメモリにあるか。1件ずつ読んでも、押さえる費用がかからない。</summary>
    public bool InMemory => this.memory is not null;
    public long ReadInt64(long position) => this.Read<long>(position);
    public T Read<T>(long position) where T:unmanaged {
        if(this.memory is { } memory) {
            return Unsafe.ReadUnaligned<T>(ref memory.At(position,Unsafe.SizeOf<T>()));
        } else {
            using var view=this.Open();
            return view.Read<T>(position);
        }
    }
    public void Write<T>(long position,T value) where T:unmanaged {
        if(this.memory is { } memory) {
            Unsafe.WriteUnaligned(ref memory.At(position,Unsafe.SizeOf<T>()),value);
        } else {
            using var view=this.Open();
            view.Write(position,value);
        }
    }
    /// <summary>値を書いてから、増やした件数を書く。1回だけ押さえる。</summary>
    public void Write<T>(long position,ref T value,long countPosition,long count) where T:unmanaged {
        if(this.memory is not null) {
            this.Write(position,value);
            this.Write(countPosition,count);
        } else {
            using var view=this.Open();
            view.Write(position,value);
            view.Write(countPosition,count);
        }
    }

    public void Flush() {
        if(this.MappedAccessor is { } mapped) {
            mapped.Flush();
        } else if(this.memory is null) {
            this.direct!.Flush();
        }
    }

    public void Dispose() {
        this.MappedAccessor?.Dispose();
        this.mappedFile?.Dispose();
    }
}

/// <summary>
/// ファイルの中身を、離すまで解放されないように押さえた窓。直接 I/O では何も押さえず、呼ばれるたびに読み書きする。
/// 押さえている間にほかのスレッドが閉じると、メモリマップでは次の読み書きで <see cref="ObjectDisposedException"/> になる。もう渡した場所は、離すまで読める。
/// </summary>
internal readonly unsafe ref struct PersistedView:IDisposable {
    private readonly SafeBuffer? held;
    private readonly NativeUnbufferedStream? direct;
    private readonly ref byte start;
    private readonly long length;

    public PersistedView(SafeBuffer buffer,long offset,long length) {
        byte* pointer=null;
        // もう閉じていれば、ここで ObjectDisposedException になる
        buffer.AcquirePointer(ref pointer);
        this.held=buffer;
        this.start=ref pointer[offset];
        this.length=length;
    }
    /// <summary>GC が持つ中身。この窓が場所を指している間は解放されないので、数えて押さえない。</summary>
    public PersistedView(ref byte start,long length) {
        this.start=ref start;
        this.length=length;
    }
    public PersistedView(NativeUnbufferedStream direct) => this.direct=direct;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref byte At(long position,long count) {
        if(this.held is { IsClosed:true }) {
            ThrowClosed();
        } else if(position<0||position>this.length-count) {
            ThrowOutside();
        } else {
        }
        return ref Unsafe.AddByteOffset(ref this.start,(nint)position);
    }
    [DoesNotReturn]private static void ThrowClosed() => throw new ObjectDisposedException(nameof(PersistedFileAccessor));
    [DoesNotReturn]internal static void ThrowOutside() => throw new EndOfStreamException();

    /// <summary>メモリにある中身を、写さずに見る。離すまで読み書きできる。直接 I/O なら false。</summary>
    public bool TrySpan(long position,int count,out Span<byte> span) {
        if(this.direct is null) {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            span=MemoryMarshal.CreateSpan(ref this.At(position,count),count);
            return true;
        } else {
            span=default;
            return false;
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Read<T>(long position) where T:unmanaged {
        if(this.direct is null) {
            return Unsafe.ReadUnaligned<T>(ref this.At(position,sizeof(T)));
        } else {
            T value=default;
            this.Read(position,MemoryMarshal.AsBytes(new Span<T>(ref value)));
            return value;
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write<T>(long position,T value) where T:unmanaged {
        if(this.direct is null) {
            Unsafe.WriteUnaligned(ref this.At(position,sizeof(T)),value);
        } else {
            this.Write(position,MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in value)));
        }
    }
    public void Read(long position,Span<byte> to) {
        if(this.TrySpan(position,to.Length,out var from)) {
            from.CopyTo(to);
        } else if(this.direct!.ReadAt(position,to)!=to.Length) {
            throw new EndOfStreamException();
        } else {
        }
    }
    public void Write(long position,ReadOnlySpan<byte> from) {
        if(this.TrySpan(position,from.Length,out var to)) {
            from.CopyTo(to);
        } else {
            this.direct!.WriteAt(position,from);
        }
    }
    public void Dispose() => this.held?.ReleasePointer();
}

/// <summary>押さえたままの1件の中身。離すまで読める。</summary>
internal readonly ref struct PersistedRecord(PersistedView view,ReadOnlySpan<byte> bytes):IDisposable {
    private readonly PersistedView view=view;
    public ReadOnlySpan<byte> Bytes { get; }=bytes;
    public void Dispose() => this.view.Dispose();
}
