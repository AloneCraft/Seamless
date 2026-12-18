using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Seamless.Execution;
using Seamless.Transactions;
using Seamless.Transactions.Collections;

namespace TransactionModes;

internal static class ChangeSetProbe {
    private readonly record struct Change(int Key, int? Value, byte[]? Payload = null) {
        internal bool Deleted => this.Value is null && this.Payload is null;
        internal byte[]? ToBytes() => this.Payload ?? (this.Value is int value ? BitConverter.GetBytes(value) : null);
        internal static Change FromBytes(int key, byte[]? bytes, bool binaryRows) =>
            binaryRows || bytes is null ? new(key, null, bytes) : new(key, BitConverter.ToInt32(bytes));
        internal bool Matches(Change other) => this.Key == other.Key && this.Value == other.Value
            && (this.Payload is null) == (other.Payload is null) && this.Payload.AsSpan().SequenceEqual(other.Payload);
    }
    private sealed record Configuration(string Name, bool Prototype, bool Variable, bool Grow, bool BinaryRows = false,
        int FileParts = 0) {
        internal int Files => 2 * Math.Max(1, this.FileParts);
    }
    private enum Workload { Commit, Abort, SavepointCommit, HotSavepointCommit }
    private sealed record Check(string Mode, int Files, long BeforeRestoreBytes, long AfterRestoreBytes, int Expansions,
        long StageReadBytes, long StageWrittenBytes, long RestoreReadBytes, long RestoreWrittenBytes,
        string? BeforeRestoreDigest, string? AfterRestoreDigest);
    private sealed record Sample(string Mode, string Workload, int Round, int Transactions,
        double StageUs, double RewindUs, double FinalizeUs, double TotalUs, long WalBytes,
        double OpenUs, double CleanupUs, long ReadBytes, long WrittenBytes);

    private interface IChanges : IDisposable {
        void Set(Change change);
        bool TryGet(int key, out Change change);
        IEnumerable<Change> Enumerate();
        IDisposable Save();
        void Restore(IDisposable point);
    }

    private sealed class RuntimeChanges(ExecutionScope scope) : IChanges {
        private readonly TransactionChangeSet<int, int> changes = new(scope, 1 << 20);
        public void Set(Change change) => this.changes.Set(change.Key, new(!change.Value.HasValue, change.Value.GetValueOrDefault()));
        public bool TryGet(int key, out Change change) {
            var found = this.changes.TryGetValue(key, out var entry);
            change = new(key, entry.Deleted ? null : entry.Record);
            return found;
        }
        public IEnumerable<Change> Enumerate() => this.changes.Enumerate()
            .Select(pair => new Change(pair.Key, pair.Value.Deleted ? null : pair.Value.Record));
        public IDisposable Save() => this.changes.CreateHistoryPoint();
        public void Restore(IDisposable point) => this.changes.RollbackToHistoryPoint((TransactionChangeSet<int, int>.HistoryPoint)point);
        public void Dispose() => this.changes.Dispose();
    }
    private sealed class RuntimeChangesBinary(ExecutionScope scope) : IChanges {
        private readonly TransactionChangeSet<int, byte[]> changes = new(scope, 1 << 20);
        public void Set(Change change) => this.changes.Set(change.Key, new(change.Deleted, change.Payload!));
        public bool TryGet(int key, out Change change) {
            var found = this.changes.TryGetValue(key, out var entry);
            change = new(key, null, entry.Deleted ? null : entry.Record);
            return found;
        }
        public IEnumerable<Change> Enumerate() => this.changes.Enumerate()
            .Select(pair => new Change(pair.Key, null, pair.Value.Deleted ? null : pair.Value.Record));
        public IDisposable Save() => this.changes.CreateHistoryPoint();
        public void Restore(IDisposable point) => this.changes.RollbackToHistoryPoint((TransactionChangeSet<int, byte[]>.HistoryPoint)point);
        public void Dispose() => this.changes.Dispose();
    }

    private sealed class PrototypeChanges : IChanges {
        private const int SlotSize = 16;
        private const int RecordSize = 24;
        private const int HeaderSize = 16;
        private readonly Configuration config;
        private readonly Stream data;
        private readonly Stream index;
        private int capacity;
        private int occupied;
        private long indexStart;
        internal int Expansions { get; private set; }
        private sealed class Point(PrototypeChanges owner, long end) : IDisposable {
            internal PrototypeChanges Owner { get; } = owner;
            internal long End { get; } = end;
            internal bool Released { get; private set; }
            public void Dispose() => this.Released = true;
        }
        private readonly record struct Slot(int Key, long Address);
        private readonly record struct Record(Change Change, long Previous);

        internal PrototypeChanges(ExecutionScope scope, Configuration config) {
            this.config = config;
            this.capacity = config.Grow ? 256 : 2048;
            this.data = NewStream(scope, config.FileParts);
            this.index = NewStream(scope, config.FileParts);
            this.index.SetLength(this.capacity * SlotSize);
        }
        private static Stream NewStream(ExecutionScope scope, int parts) =>
            parts == 0 ? scope.CreateTemporaryFile() : new StripedTemporaryStream(scope, parts);
        internal int NonemptyFiles => ((StripedTemporaryStream)this.data).NonemptyFiles + ((StripedTemporaryStream)this.index).NonemptyFiles;
        internal string ContentDigest() {
            // 2つの論理ストリームを物理配置に依存しない順序で照合する。
            return Digest(this.data) + ":" + Digest(this.index);
        }
        private static string Digest(Stream stream) {
            var position = stream.Position;
            try {
                stream.Position = 0;
                return Convert.ToHexString(SHA256.HashData(stream));
            } finally {
                stream.Position = position;
            }
        }

        private int Find(int key, out Slot slot) {
            var mask = this.capacity - 1;
            var position = (int)(unchecked((uint)key * 2654435761u) & mask);
            for (var scanned = 0; scanned < this.capacity; scanned++) {
                slot = this.ReadSlot(position);
                if (slot.Address == 0 || slot.Key == key) { return position; }
                position = (position + 1) & mask;
            }
            throw new InvalidOperationException("Prototype hash capacity exhausted.");
        }

        private Slot ReadSlot(int position) {
            return this.ReadSlot(this.indexStart, position);
        }
        private Slot ReadSlot(long start, int position) {
            Span<byte> bytes = stackalloc byte[SlotSize];
            this.index.Position = start + (long)position * SlotSize;
            this.index.ReadExactly(bytes);
            return new(BinaryPrimitives.ReadInt32LittleEndian(bytes), BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]));
        }

        private void WriteSlot(int position, Slot slot) {
            Span<byte> bytes = stackalloc byte[SlotSize];
            bytes.Clear();
            BinaryPrimitives.WriteInt32LittleEndian(bytes, slot.Key);
            BinaryPrimitives.WriteInt64LittleEndian(bytes[8..], slot.Address);
            this.index.Position = this.indexStart + (long)position * SlotSize;
            this.index.Write(bytes);
        }

        private Record Read(long offset, out int size, bool readPayload = true) {
            if (this.config.Variable) {
                Span<byte> header = stackalloc byte[HeaderSize];
                this.data.Position = offset;
                this.data.ReadExactly(header);
                var key = BinaryPrimitives.ReadInt32LittleEndian(header);
                var length = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
                size = checked(HeaderSize + Math.Max(length, 0) + sizeof(int));
                if (length < -1 || size > this.data.Length - offset) {
                    throw new InvalidDataException("Invalid prototype record length.");
                }
                var previous = BinaryPrimitives.ReadInt64LittleEndian(header[8..]);
                if (!readPayload || length == -1) { return new(new(key, null), previous); }
                var payload = new byte[length];
                this.data.ReadExactly(payload);
                return new(Change.FromBytes(key, payload, this.config.BinaryRows), previous);
            }
            size = RecordSize;
            Span<byte> bytes = stackalloc byte[RecordSize];
            this.data.Position = offset;
            this.data.ReadExactly(bytes);
            int? value = bytes[8] == 0 ? null : BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]);
            return new(new(BinaryPrimitives.ReadInt32LittleEndian(bytes), value), BinaryPrimitives.ReadInt64LittleEndian(bytes[16..]));
        }

        public void Set(Change change) {
            var position = this.Find(change.Key, out var slot);
            if (slot.Address == 0 && this.config.Grow && this.occupied >= this.capacity / 2) {
                this.Grow();
                position = this.Find(change.Key, out slot);
            }
            var end = this.data.Length;
            if (this.config.Variable) { this.AppendVariable(change, end, slot.Address); }
            else { this.AppendFixed(change, end, slot.Address); }
            this.WriteSlot(position, new(change.Key, end + 1));
            if (slot.Address == 0) { this.occupied++; }
        }
        private void AppendFixed(Change change, long end, long previous) {
            Span<byte> bytes = stackalloc byte[RecordSize];
            bytes.Clear();
            BinaryPrimitives.WriteInt32LittleEndian(bytes, change.Key);
            BinaryPrimitives.WriteInt32LittleEndian(bytes[4..], change.Value.GetValueOrDefault());
            bytes[8] = change.Value.HasValue ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteInt64LittleEndian(bytes[16..], previous);
            this.data.Position = end;
            this.data.Write(bytes);
        }
        private void AppendVariable(Change change, long end, long previous) {
            var payload = change.ToBytes();
            Span<byte> header = stackalloc byte[HeaderSize];
            Span<byte> footer = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(header, change.Key);
            BinaryPrimitives.WriteInt32LittleEndian(header[4..], payload?.Length ?? -1);
            BinaryPrimitives.WriteInt64LittleEndian(header[8..], previous);
            BinaryPrimitives.WriteInt32LittleEndian(footer, checked(HeaderSize + (payload?.Length ?? 0) + footer.Length));
            this.data.Position = end;
            this.data.Write(header);
            if (payload is { Length: > 0 }) { this.data.Write(payload); }
            this.data.Write(footer);
        }
        private void Grow() {
            var oldStart = this.indexStart;
            var oldCapacity = this.capacity;
            var newCapacity = checked(oldCapacity * 2);
            var newStart = this.index.Length;
            this.index.SetLength(checked(newStart + (long)newCapacity * SlotSize));
            this.indexStart = newStart;
            this.capacity = newCapacity;
            try {
                for (var position = 0; position < oldCapacity; position++) {
                    var slot = this.ReadSlot(oldStart, position);
                    if (slot.Address == 0) { continue; }
                    var destination = this.Find(slot.Key, out _);
                    this.WriteSlot(destination, slot);
                }
                this.Expansions++;
            } catch {
                this.indexStart = oldStart;
                this.capacity = oldCapacity;
                this.index.SetLength(newStart);
                throw;
            }
        }

        public bool TryGet(int key, out Change change) {
            this.Find(key, out var slot);
            change = slot.Address == 0 ? default : this.Read(slot.Address - 1, out _).Change;
            return slot.Address != 0;
        }

        public IEnumerable<Change> Enumerate() {
            var end = this.data.Length;
            // 最初の出現位置を列挙し、索引が指す最新の値または削除を確定する。
            for (long offset = 0; offset < end;) {
                var record = this.Read(offset, out var size, readPayload: false);
                offset += size;
                if (record.Previous == 0) {
                    if (!this.TryGet(record.Change.Key, out var current)) { throw new InvalidDataException("Missing active key."); }
                    yield return current;
                }
            }
        }

        public IDisposable Save() => new Point(this, this.data.Length);
        public void Restore(IDisposable point) {
            if (point is not Point saved || saved.Owner != this || saved.Released || saved.End > this.data.Length) {
                throw new InvalidOperationException("Invalid prototype savepoint.");
            }
            var end = saved.End;
            for (var cursor = this.data.Length; cursor > end;) {
                var size = this.ReadLastSize(cursor);
                if (size <= 0 || size > cursor - end) { throw new InvalidDataException("Invalid prototype record trailer."); }
                cursor -= size;
                var record = this.Read(cursor, out var actual, readPayload: false);
                if (actual != size) { throw new InvalidDataException("Prototype record and trailer disagree."); }
                var position = this.Find(record.Change.Key, out _);
                if (record.Previous != 0) {
                    this.WriteSlot(position, new(record.Change.Key, record.Previous));
                } else {
                    this.RemoveSlot(position);
                    this.occupied--;
                }
            }
            this.data.SetLength(end);
        }
        private int ReadLastSize(long end) {
            if (!this.config.Variable) { return RecordSize; }
            Span<byte> footer = stackalloc byte[sizeof(int)];
            this.data.Position = end - footer.Length;
            this.data.ReadExactly(footer);
            return BinaryPrimitives.ReadInt32LittleEndian(footer);
        }

        private void RemoveSlot(int position) {
            this.WriteSlot(position, default);
            // 空きを作った先に衝突で移動したキーが残るので、連続した範囲を入れ直す。
            var mask = this.capacity - 1;
            var next = (position + 1) & mask;
            for (var slot = this.ReadSlot(next); slot.Address != 0; slot = this.ReadSlot(next)) {
                this.WriteSlot(next, default);
                var destination = this.Find(slot.Key, out _);
                this.WriteSlot(destination, slot);
                next = (next + 1) & mask;
            }
        }

        public void Dispose() {
            try { this.index.Dispose(); }
            finally { this.data.Dispose(); }
        }
    }

    internal static void Run(string root, string report, string? suite) {
        var basic = new Configuration[] { new("runtime-two-files", false, false, false), new("two-fixed-preallocated", true, false, false) };
        Configuration[] configurations = suite switch {
            null => basic,
            "matrix-int" or "matrix-io" => [.. basic, new("two-fixed-growing", true, false, true),
                new("two-variable-preallocated", true, true, false), new("two-variable-growing", true, true, true)],
            "matrix-bytes" => [new("runtime-two-files", false, true, false, true),
                new("two-variable-growing", true, true, true, true)],
            "file-layout" => [new("two-files", true, true, true, true, FileParts: 1),
                new("four-files", true, true, true, true, FileParts: 2)],
            _ => throw new ArgumentException("Expected matrix-int, matrix-bytes, matrix-io or file-layout.")
        };
        var checks = configurations.Select(config => VerifySemantics(root, config)).ToArray();
        if (suite == "file-layout" && (checks[0] with { Mode = checks[1].Mode, Files = checks[1].Files }) != checks[1]) {
            throw new InvalidDataException("The physical layouts did not produce the same logical streams and I/O.");
        }
        Console.WriteLine("Change-set correctness checks passed.");
        var samples = new List<Sample>();
        foreach (var workload in suite == "matrix-io" ? [] : Enum.GetValues<Workload>()) {
            foreach (var config in configurations) { Measure(root, workload, config, 0, 2); }
            var rounds = suite == "file-layout" ? 6 : 4;
            for (var round = 1; round <= rounds; round++) {
                foreach (var config in round % 2 == 1 ? configurations : configurations.Reverse()) {
                    samples.Add(Measure(root, workload, config, round, 6));
                }
            }
            Console.WriteLine($"{workload}: verified all configurations across {rounds} rounds.");
        }
        if (suite == "file-layout" && samples.GroupBy(sample => (sample.Workload, sample.Round))
            .Any(pair => pair.Select(sample => (sample.ReadBytes, sample.WrittenBytes, sample.WalBytes)).Distinct().Count() != 1)) {
            throw new InvalidDataException("Physical layout changed the I/O byte counts.");
        }
        File.WriteAllText(report, JsonSerializer.Serialize(new { suite, checks, samples }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static IChanges Open(ExecutionScope scope, Configuration config) {
        if (config.Prototype) { return new PrototypeChanges(scope, config); }
        return config.BinaryRows ? new RuntimeChangesBinary(scope) : new RuntimeChanges(scope);
    }
    private static string NewDirectory(string root) => Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
    private static FileInfo[] Files(string path) => new DirectoryInfo(path).GetFiles("*", SearchOption.AllDirectories)
        .Where(file => file.Name != "owner.lock" && file.Name != "owner.json").ToArray();

    private static Check VerifySemantics(string root, Configuration config) {
        var directory = NewDirectory(root);
        using var scope = new ExecutionScope(new() { TemporaryDirectory = directory });
        using (var changes = Open(scope, config)) {
            Change[] Rows(Change[] rows) => rows.Select(row => Input(row.Key, row.Value, config.BinaryRows)).ToArray();
            void Set(int key, int? value) => changes.Set(Input(key, value, config.BinaryRows));
            void Assert(Change[] rows) => AssertRows(changes, Rows(rows));
            Set(0, 10);
            Set(4096, null);
            using var outer = changes.Save();
            Set(0, null);
            Set(2048, 20); // 0, 2048, 4096 collide in the prototype.
            using (var inner = changes.Save()) {
                Set(2048, null);
                Set(4096, 90);
                Set(6144, 60);
                Assert([new(0, null), new(4096, 90), new(2048, null), new(6144, 60)]);
                changes.Restore(inner);
                Assert([new(0, null), new(4096, null), new(2048, 20)]);
                if (changes.TryGet(6144, out _)) { throw new InvalidDataException("Post-savepoint insertion remained."); }
            }
            changes.Restore(outer);
            Assert([new(0, 10), new(4096, null)]);
            if (changes.TryGet(2048, out _)) { throw new InvalidDataException("Post-savepoint insertion remained."); }
            Set(2048, 21);
            changes.Restore(outer);
            Assert([new(0, 10), new(4096, null)]);
            Set(8192, 80);
            Assert([new(0, 10), new(4096, null), new(8192, 80)]);
        }
        if (Files(directory).Length != 0) { throw new InvalidDataException("Change files remained after disposal."); }
        var initialReads = scope.Budget.TemporaryReadBytes;
        var initialWrites = scope.Budget.TemporaryWrittenBytes;
        using (var changes = Open(scope, config)) {
            using var initial = changes.Save();
            var expected = Enumerable.Range(0, 1024).Select(key => Input(key, key, config.BinaryRows)).ToArray();
            const int prefix = 96;
            foreach (var row in expected.AsSpan(0, prefix)) { changes.Set(row); }
            using var beforeGrowth = changes.Save();
            foreach (var row in expected.AsSpan(prefix)) { changes.Set(row); }
            using var point = changes.Save();
            for (var key = 0; key < 1024; key++) { changes.Set(new(key, null)); }
            var before = Files(directory);
            var beforeBytes = scope.Budget.TemporaryStorageBytes;
            var stageReads = scope.Budget.TemporaryReadBytes;
            var stageWrites = scope.Budget.TemporaryWrittenBytes;
            var layout = config.FileParts > 0 ? (PrototypeChanges)changes : null;
            if (layout is not null && layout.NonemptyFiles != config.Files) {
                throw new InvalidDataException("A physical file did not receive any of the fixture data.");
            }
            var beforeDigest = layout?.ContentDigest();
            var readsAtRestore = scope.Budget.TemporaryReadBytes;
            changes.Restore(point);
            var restoreReads = scope.Budget.TemporaryReadBytes - readsAtRestore;
            var restoreWrites = scope.Budget.TemporaryWrittenBytes - stageWrites;
            var after = Files(directory);
            var count = config.Files;
            if (before.Length != count || after.Length != count) {
                throw new InvalidDataException($"Unexpected file counts {before.Length} and {after.Length}.");
            }
            var afterBytes = scope.Budget.TemporaryStorageBytes;
            var afterDigest = layout?.ContentDigest();
            AssertRows(changes, expected);
            // 保存点をまたぐ拡張のあと、挿入を全部戻しても索引を再利用できることを確かめる。
            changes.Restore(beforeGrowth);
            AssertRows(changes, expected[..prefix]);
            if (changes.TryGet(1023, out _)) { throw new InvalidDataException("Post-growth key remained."); }
            changes.Restore(initial);
            if (changes.Enumerate().Any() || changes.TryGet(1023, out _)) { throw new InvalidDataException("Post-growth key remained."); }
            changes.Set(expected[0]);
            AssertRows(changes, [expected[0]]);
            var expansions = changes is PrototypeChanges prototype ? prototype.Expansions : 0;
            if (config.Grow && expansions != 3) { throw new InvalidDataException("Expected three expansions from 256 to 2,048 slots."); }
            return new(config.Name, count, beforeBytes, afterBytes, expansions,
                stageReads - initialReads, stageWrites - initialWrites, restoreReads, restoreWrites, beforeDigest, afterDigest);
        }
    }

    private static void AssertRows(IChanges changes, Change[] expected) {
        if (!RowsMatch(changes.Enumerate(), expected)
            || expected.Any(row => !changes.TryGet(row.Key, out var actual) || !row.Matches(actual))) {
            throw new InvalidDataException("The change set returned incorrect values, deletions or order.");
        }
    }

    private static bool RowsMatch(IEnumerable<Change> actual, Change[] expected) {
        using var iterator = actual.GetEnumerator();
        foreach (var row in expected) {
            if (!iterator.MoveNext() || !row.Matches(iterator.Current)) { return false; }
        }
        return !iterator.MoveNext();
    }
    private static Change Input(int key, int? value, bool binaryRows) {
        if (!binaryRows || value is null) { return new(key, value); }
        // 空の値も有効。その他は同じキーでも版が変わると長さ・内容が変わる。
        var length = key % 31 == 0 ? 0 : 4 + (key * 13 + value.Value * 17) % 257;
        var bytes = new byte[length];
        for (var index = 0; index < length; index++) { bytes[index] = (byte)(key + value.Value + index); }
        return new(key, null, bytes);
    }
    private static Sample Measure(string root, Workload workload, Configuration config, int round, int count) {
        var directory = NewDirectory(root);
        var walPath = Path.Combine(directory, "changes.wal");
        var temp = Path.Combine(directory, "temp");
        using var scope = new ExecutionScope(new() { TemporaryDirectory = temp });
        using var wal = new WalWriter(new FileWal(walPath), new());
        var published = Enumerable.Range(0, 1024).ToDictionary(key => key, key => new Change(key, -1));
        var commits = workload != Workload.Abort;
        var restore = workload is Workload.SavepointCommit or Workload.HotSavepointCommit;
        var keys = workload == Workload.HotSavepointCommit ? 32 : 1024;
        Change[] ExpectedRows(int request) => Enumerable.Range(0, keys)
            .Select(key => Input(key, key % 8 == 0 ? null : request, config.BinaryRows)).ToArray();
        Change DecodeEntry(WalEntry entry) => Decode(entry, config.BinaryRows);
        long stage = 0, rewind = 0, finalize = 0, open = 0, cleanup = 0;
        for (var request = 1; request <= count; request++) {
            var first = ExpectedRows(request);
            var second = restore ? Enumerable.Range(0, keys)
                .Select(key => Input(key, key % 8 == 0 ? request + 1 : null, config.BinaryRows)).ToArray() : [];
            var begin = Stopwatch.GetTimestamp();
            long beforeCleanup;
            using (var changes = Open(scope, config)) {
                open += Stopwatch.GetTimestamp() - begin;
                // 両方式で開始時に保存点を置き、現行のメモリ経路を除いて計測する。
                using var initial = changes.Save();
                for (var write = 0; write < 1024; write++) {
                    changes.Set(first[write % keys]);
                }
                if (restore) {
                    using var point = changes.Save();
                    for (var write = 0; write < 1024; write++) {
                        changes.Set(second[write % keys]);
                    }
                    var before = Stopwatch.GetTimestamp();
                    changes.Restore(point);
                    rewind += Stopwatch.GetTimestamp() - before;
                }
                stage += Stopwatch.GetTimestamp() - begin;
                begin = Stopwatch.GetTimestamp();
                if (commits) {
                    var entries = changes.Enumerate().Select(Encode).ToArray();
                    var receipt = wal.AppendAsync(new(Guid.NewGuid(), [0], entries, [])).AsTask().GetAwaiter().GetResult();
                    receipt.Durable.GetAwaiter().GetResult();
                    Apply(published, entries.Select(DecodeEntry));
                }
                beforeCleanup = Stopwatch.GetTimestamp();
            }
            var end = Stopwatch.GetTimestamp();
            cleanup += end - beforeCleanup;
            finalize += end - begin;
        }
        wal.Dispose();
        var expected = Enumerable.Range(0, 1024).ToDictionary(key => key, key => new Change(key, -1));
        if (commits) { Apply(expected, ExpectedRows(count)); }
        var frames = FileWal.Read(walPath).ToArray();
        if (frames.Length != (commits ? count : 0)
            || frames.Where((frame, request) => !RowsMatch(frame.Draft.Entries.Select(DecodeEntry), ExpectedRows(request + 1))).Any()
            || !RowsMatch(published.Values.OrderBy(row => row.Key), expected.Values.OrderBy(row => row.Key).ToArray())
            || (Directory.Exists(temp) && Files(temp).Length != 0)) {
            throw new InvalidDataException("Incorrect publication, persisted WAL or temporary file cleanup.");
        }
        double Microseconds(long ticks) => Stopwatch.GetElapsedTime(0, ticks).TotalMicroseconds / count;
        return new(config.Name, workload.ToString(), round, count, Microseconds(stage), Microseconds(rewind),
            Microseconds(finalize), Microseconds(stage + finalize), new FileInfo(walPath).Length, Microseconds(open),
            Microseconds(cleanup), scope.Budget.TemporaryReadBytes, scope.Budget.TemporaryWrittenBytes);
    }

    private static WalEntry Encode(Change row) => new(0, 1, row.Deleted ? WalMutation.Delete : WalMutation.Upsert,
        "change-set-probe-v1", BitConverter.GetBytes(row.Key), row.ToBytes());

    private static Change Decode(WalEntry entry, bool binaryRows) {
        if (entry.Mutation != (entry.Row is null ? WalMutation.Delete : WalMutation.Upsert)) {
            throw new InvalidDataException("WAL mutation and payload disagree.");
        }
        return Change.FromBytes(BitConverter.ToInt32(entry.Key), entry.Row, binaryRows);
    }

    private static void Apply(Dictionary<int, Change> rows, IEnumerable<Change> changes) {
        foreach (var change in changes) {
            if (change.Deleted) { rows.Remove(change.Key); }
            else { rows[change.Key] = change; }
        }
    }
}
