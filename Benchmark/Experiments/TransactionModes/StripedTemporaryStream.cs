using Seamless.Execution;
namespace TransactionModes;
/// <summary>Maps 4 KiB logical blocks to one file or alternately to two files.</summary>
internal sealed class StripedTemporaryStream : Stream {
    private const int BlockSize = 4096;
    private readonly TemporaryFile[] parts;
    private long length;
    private long position;
    internal StripedTemporaryStream(ExecutionScope scope, int count) {
        if (count is not (1 or 2)) { throw new ArgumentOutOfRangeException(nameof(count)); }
        this.parts = new TemporaryFile[count];
        this.parts[0] = scope.CreateTemporaryFile();
        if (count == 2) {
            try { this.parts[1] = scope.CreateTemporaryFile(); }
            catch { this.parts[0].Dispose(); throw; }
        }
    }
    internal int NonemptyFiles => this.parts.Count(part => part.Length != 0);
    public override bool CanRead => this.parts[0].CanRead;
    public override bool CanSeek => this.parts[0].CanSeek;
    public override bool CanWrite => this.parts[0].CanWrite;
    public override long Length => this.length;
    public override long Position {
        get => this.position;
        set {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            this.position = value;
        }
    }
    public override long Seek(long offset, SeekOrigin origin) {
        var start = origin switch {
            SeekOrigin.Begin => 0L, SeekOrigin.Current => this.position, SeekOrigin.End => this.length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        this.Position = checked(start + offset);
        return this.position;
    }
    private TemporaryFile SeekPart(out int blockRemaining) {
        var block = this.position / BlockSize;
        var offset = (int)(this.position % BlockSize);
        blockRemaining = BlockSize - offset;
        var part = this.parts[block % this.parts.Length];
        part.Position = block / this.parts.Length * BlockSize + offset;
        return part;
    }
    public override int Read(byte[] buffer, int offset, int count) => this.Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer) {
        var remaining = this.length - this.position;
        if (remaining <= 0 || buffer.IsEmpty) { return 0; }
        var part = this.SeekPart(out var blockRemaining);
        var count = part.Read(buffer[..(int)Math.Min(remaining, Math.Min(buffer.Length, blockRemaining))]);
        this.position += count;
        return count;
    }
    public override void Write(byte[] buffer, int offset, int count) => this.Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> buffer) {
        if (buffer.IsEmpty) { return; }
        if (this.position > this.length) { this.SetLength(this.position); }
        while (!buffer.IsEmpty) {
            var part = this.SeekPart(out var blockRemaining);
            var count = Math.Min(buffer.Length, blockRemaining);
            part.Write(buffer[..count]);
            this.position += count;
            this.length = Math.Max(this.length, this.position);
            buffer = buffer[count..];
        }
    }
    private long PartLength(long total, int part) {
        var fullBlocks = total / BlockSize;
        var tailPart = fullBlocks % this.parts.Length;
        var bytes = (fullBlocks / this.parts.Length) * BlockSize;
        if (part < tailPart) { return bytes + BlockSize; }
        return part == tailPart ? bytes + total % BlockSize : bytes;
    }
    public override void SetLength(long value) {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        for (var part = 0; part < this.parts.Length; part++) {
            var size = this.PartLength(value, part);
            if (size != this.PartLength(this.length, part)) { this.parts[part].SetLength(size); }
        }
        this.length = value;
    }
    public override void Flush() {
        foreach (var part in this.parts) { part.Flush(); }
    }
    protected override void Dispose(bool disposing) {
        if (disposing) {
            try { this.parts[0].Dispose(); }
            finally { if (this.parts.Length == 2) { this.parts[1].Dispose(); } }
        }
        base.Dispose(disposing);
    }
}
