using Seamless.Database;
using Seamless.Linq;
using System.Diagnostics;
using System.IO;
using Seamless.Execution;
using Seamless.Transactions;

namespace Test.Database.Compilation;

public sealed class TableOperationTests {
    private readonly record struct ItemKey(int Id);
    private readonly record struct ItemRecord(ItemKey Key, int Value, string Name);
    // 外部キーは子の行型の列に付け、参照先は行型で決まるので、表ごとに行型を分ける。
    private readonly record struct ParentRow([property: Key] int Id);
    private readonly record struct ChildRow([property: Key] int Id, [property: ForeignKey<ParentRow>(Name = "FK_Child_Parent")] int ParentId);
    private readonly record struct SelfRow([property: Key] int Id, [property: ForeignKey<SelfRow>(Name = "FK_OnlySelf")] int ParentId);
    private readonly record struct PayloadRow(int Key, byte[] Payload);

    private sealed class PayloadDatabase() : DatabaseContainer(DatabaseContainerOptions.InMemory with {
        RecordSerialization = DatabaseRecordSerialization.CanonicalV1
    }) {
        public Table<int, PayloadRow> Keyed => this.Table<int, PayloadRow>(static row => row.Key);
        public Table<PayloadRow> FullRow => this.Table<PayloadRow>();
        protected override void EnsureTransactionSchema() { _ = this.Keyed; _ = this.FullRow; }

        internal async Task<(byte[] Keyed, byte[] FullRow)> ReadPayloads(bool pointRead) {
            await using var scope = await this.BeginReadOnlyTransactionScopeAsync();
            var keyed = this.GetTransactionCollection(scope, this.Keyed);
            var fullRow = this.GetTransactionCollection(scope, this.FullRow);
            if (pointRead) {
                Assert.False(keyed.TryGetValue(-1, out _));
                Assert.True(keyed.TryGetValue(1, out var keyedRow));
                Assert.True(fullRow.TryGetValue(new PayloadRow(2, [21, 22]), out var fullRowValue));
                var payload = keyedRow.Payload[0];
                keyedRow.Payload[0] = 99;
                Assert.True(keyed.TryGetValue(1, out var repeated));
                Assert.Equal(payload, repeated.Payload[0]);
                Assert.NotSame(keyedRow.Payload, repeated.Payload);
                return (repeated.Payload, fullRowValue.Payload);
            }
            return (DatabaseAssertions.Single(keyed).Payload, DatabaseAssertions.Single(fullRow).Payload);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanonicalReadOnlyReadsReturnOwnedPayloads(bool pointRead) {
        using var db = new PayloadDatabase();
        db.Keyed.Insert(new(1, [11, 12]));
        db.FullRow.Insert(new(2, [21, 22]));
        var first = await db.ReadPayloads(pointRead);
        first.Keyed[0] = 99;
        first.FullRow[0] = 99;

        var next = await db.ReadPayloads(pointRead);
        Assert.Equal(new byte[] { 11, 12 }, next.Keyed);
        Assert.Equal(new byte[] { 21, 22 }, next.FullRow);
        Assert.NotSame(first.Keyed, next.Keyed);
        Assert.NotSame(first.FullRow, next.FullRow);

        Assert.True(db.Keyed.Update(1, row => row with { Payload = [31, 32] }));
        Assert.True(db.Keyed.Delete(1));
        db.Keyed.Insert(new(1, [41, 42]));
        Assert.Equal(new byte[] { 41, 42 }, (await db.ReadPayloads(pointRead)).Keyed);
    }

    private sealed class ForeignKeyDatabase() : DatabaseContainer(DatabaseContainerOptions.InMemory with {
        RecordSerialization = DatabaseRecordSerialization.RecordGraphV1
    }) {
        public Table<ItemKey, ParentRow> Parent => this.Table<ItemKey, ParentRow>(static row => new(row.Id));
        public Table<ItemKey, ChildRow> Child => this.Table<ItemKey, ChildRow>(static row => new(row.Id));
        public Table<ItemKey, SelfRow> OnlySelf => this.Table<ItemKey, SelfRow>(static row => new(row.Id));
        protected override void EnsureTransactionSchema() { _ = this.Parent; _ = this.Child; _ = this.OnlySelf; }
    }

    private sealed class TestDatabase(DatabaseContainerOptions options, bool captureInserts = false) : DatabaseContainer(options) {
        public Table<ItemKey, ItemRecord> Items => this.Table<ItemKey, ItemRecord>(static row => row.Key);
        internal List<int> InsertTriggerCounts { get; } = [];
        internal Action<IReadOnlyList<ItemRecord>>? ObserveInserted { get; set; }
        internal Action<RowChanges<ItemRecord>>? ObserveUpdated { get; set; }
        internal Action<RowChanges<ItemRecord>>? ObserveDeleted { get; set; }
        internal long TemporaryStorageBytes => this.ExecutionResources.Budget.TemporaryStorageBytes;
        internal async Task<ItemRecord[]> ReadItemsInTransaction() {
            await using var scope = await this.BeginReadOnlyTransactionScopeAsync();
            return this.GetTransactionCollection(scope, this.Items).OrderBy(row => row.Key.Id).ToArray();
        }
        protected override void EnsureTransactionSchema() => _ = this.Items;
        protected override Action<RowChanges<TRow>>? GetTableAfterInsert<TRow>(string tableName) =>
            captureInserts && tableName == nameof(Items) ? changes => {
                this.InsertTriggerCounts.Add(changes.Inserted.Count);
                this.ObserveInserted?.Invoke((IReadOnlyList<ItemRecord>)(object)changes.Inserted);
            } : null;
        protected override Action<RowChanges<TRow>>? GetTableAfterUpdate<TRow>(string tableName) =>
            tableName == nameof(Items) && this.ObserveUpdated is not null ? changes => this.ObserveUpdated((RowChanges<ItemRecord>)(object)changes) : null;
        protected override Action<RowChanges<TRow>>? GetTableAfterDelete<TRow>(string tableName) =>
            tableName == nameof(Items) && this.ObserveDeleted is not null ? changes => this.ObserveDeleted((RowChanges<ItemRecord>)(object)changes) : null;

        internal async Task TruncateTyped(bool commit) {
            var table = this.Items;
            await using var scope = await this.BeginTransactionScopeAsync();
            var rows = this.GetTransactionCollection(scope, table);
            rows.Truncate();
            DatabaseAssertions.Empty(rows);
            if (commit) { await scope.CommitAsync(); }
        }
    }

    private sealed class MergeKeyDatabase<TKey>(DatabaseContainerOptions options, Func<ItemRecord, TKey> keySelector) : DatabaseContainer(options)
        where TKey : struct {
        public Table<TKey, ItemRecord> Items => this.Table<TKey, ItemRecord>(keySelector);
        protected override void EnsureTransactionSchema() => _ = this.Items;
    }

    private readonly record struct MergeLookupRow(int Key, int Value);

    private sealed class MergeLookupDatabase(DatabaseContainerOptions options) : DatabaseContainer(options) {
        public Table<int, MergeLookupRow> Items => this.Table<int, MergeLookupRow>(static row => row.Key);
        protected override void EnsureTransactionSchema() => _ = this.Items;
    }

    [Fact]
    public async Task StoredTableDiskScanReturnsEachCurrentRowOnceAfterChanges() {
        var root = Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT") ?? Path.GetTempPath();
        var directory = Path.Combine(root, "table-log-scan-" + Guid.NewGuid().ToString("N"));
        var options = DatabaseContainerOptions.OnStorage(directory) with {
            RecordSerialization = DatabaseRecordSerialization.RecordGraphV1,
            IndexSize = 128, PageSize = 8192, MemorySize = 65536, SegmentSize = 1 << 20
        };
        var payload = new string('x', 1024);
        // ディスク上の行が4096行の列挙チャンクをまたぎ、次のチャンクで同じ位置から再開されるようにする。
        var initial = global::System.Linq.Enumerable.Range(1, 4608)
            .Select(id => new ItemRecord(new(id), id, payload)).ToArray();
        try {
            using var db = new TestDatabase(options);
            // 行数は維持し、初期投入の各取引をWALフレームの上限内に収める。
            foreach (var batch in initial.Chunk(512)) {
                Assert.Equal((long)batch.Length, db.Items.InsertRange(batch));
            }
            Assert.True(db.Items.Update(new(1), row => row with { Value = -1 }));
            Assert.True(db.Items.Delete(new(2)));
            Assert.True(db.Items.Delete(new(3)));
            db.Items.Insert(new(new(2), -2, payload));

            var expected = initial.Where(row => row.Key.Id != 3).ToArray();
            expected[0] = expected[0] with { Value = -1 };
            expected[1] = expected[1] with { Value = -2 };
            var observe = new AsyncLocal<bool> { Value = true };
            var logScans = 0;
            using var listener = new ActivityListener {
                ShouldListenTo = static source => source.Name == "Tsavorite.SequentialLogScan",
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = _ => { if (observe.Value) { logScans++; } }
            };
            ActivitySource.AddActivityListener(listener);
            Assert.Equal(expected, db.Items.OrderBy(row => row.Key.Id).ToArray());
            Assert.True(logScans > 0);
            logScans = 0;
            Assert.Equal(expected, await db.ReadItemsInTransaction());
            Assert.True(logScans > 0);
        } finally {
            if (Directory.Exists(directory)) { Directory.Delete(directory, true); }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpdateAndDelete_TransitionRowsAndSavepointsFollowTheStatement(bool legacyTransaction) {
        using var db = CreateDatabase();
        using var transaction = legacyTransaction ? db.BeginTransaction() : null;
        var first = new ItemRecord(new(1), 10, "first");
        var second = new ItemRecord(new(2), 20, "second");
        db.Items.InsertRange([first, second]);
        var updated = new List<(int[] Inserted, int[] Deleted)>();
        var deleted = new List<int[]>();
        IReadOnlyList<ItemRecord>? lastUpdate = null;
        db.ObserveUpdated = changes => {
            lastUpdate = changes.Deleted;
            updated.Add((ReadKeys(changes.Inserted), ReadKeys(changes.Deleted)));
        };
        db.ObserveDeleted = changes => {
            Assert.Empty(changes.Inserted);
            deleted.Add(ReadKeys(changes.Deleted));
        };

        Assert.Equal(2L, db.Items.UpdateRange([first.Key, second.Key, first.Key], row =>
            row.Key == first.Key ? row with { Key = new(3) } : row));
        Assert.Equal(new[] { 2, 3 }, Assert.Single(updated).Inserted);
        Assert.Equal(new[] { 1, 2 }, Assert.Single(updated).Deleted);
        Assert.Throws<ObjectDisposedException>(() => lastUpdate!.GetEnumerator().MoveNext());
        DatabaseAssertions.Throws<PrimaryKeyViolationException>(() => db.Items.Update(new(3),row => row with { Key = second.Key }));
        Assert.Single(updated);
        Assert.False(db.Items.Update(first.Key, _ => throw new InvalidOperationException("No row should be updated.")));
        Assert.Empty(updated[1].Inserted);
        Assert.Empty(updated[1].Deleted);

        Assert.Equal(1L, db.Items.DeleteRange([second.Key, second.Key, first.Key]));
        Assert.Equal(new[] { 2 }, Assert.Single(deleted));
        Assert.False(db.Items.Delete(first.Key));
        Assert.Empty(deleted[1]);
        db.ObserveDeleted = _ => throw new InvalidOperationException("reject the statement");
        DatabaseAssertions.Throws<InvalidOperationException>(() => db.Items.DeleteAll());
        Assert.Equal(3, DatabaseAssertions.Single(db.Items).Key.Id);
        db.Items.Truncate();
        DatabaseAssertions.Empty(db.Items);
        db.ObserveDeleted = changes => deleted.Add(ReadKeys(changes.Deleted));
        Assert.Equal(0L, db.Items.DeleteAll());
        Assert.Empty(deleted[2]);

        Assert.Equal(0L, db.Items.UpdateRange([first.Key], _ => throw new InvalidOperationException("No row should be updated.")));
        Assert.Equal(3, updated.Count);
        Assert.Empty(updated[2].Inserted);
        Assert.Empty(updated[2].Deleted);
        Assert.Equal(0L, db.Items.DeleteRange([first.Key]));
        Assert.Equal(4, deleted.Count);
        Assert.Empty(deleted[3]);
        transaction?.Commit();

        static int[] ReadKeys(IReadOnlyList<ItemRecord> rows) {
            var keys = rows.Select(row => row.Key.Id).Order().ToArray();
            Assert.Equal(keys, rows.Select(row => row.Key.Id).Order().ToArray());
            return keys;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InsertRange_TransitionRowsCanBeReadTwiceAndExpireAfterTheTrigger(bool legacyTransaction) {
        using var db = CreateDatabase(captureInserts: true);
        using var transaction = legacyTransaction ? db.BeginTransaction() : null;
        var rows = new[] { new ItemRecord(new(2), 20, "second"), new ItemRecord(new(1), 10, "first") };
        var expected = rows.OrderBy(static row => row.Key.Id).ToArray();
        IReadOnlyList<ItemRecord>? transition = null;
        db.ObserveInserted = inserted => {
            transition = inserted;
            Assert.Equal(expected, inserted.OrderBy(static row => row.Key.Id).ToArray());
            Assert.Equal(expected, inserted.OrderBy(static row => row.Key.Id).ToArray());
        };
        Assert.Equal(2L, db.Items.InsertRange(rows));
        Assert.Equal(new[] { 2 }, db.InsertTriggerCounts);
        Assert.Throws<ObjectDisposedException>(() => transition!.GetEnumerator().MoveNext());
        transaction?.Commit();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InsertRange_SpillsTransitionRowsAndRollsBackWhenTheTriggerRejects(bool legacyTransaction) {
        const int count = 144;
        const int payloadLength = 16 << 10;
        var root = Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT") ?? Path.GetTempPath();
        var directory = Path.Combine(root, "insert-transition-" + Guid.NewGuid().ToString("N"));
        var work = Path.Combine(directory, "work");
        var budget = new ResourceBudget(40 << 20, 96 << 20);
        var options = DatabaseContainerOptions.OnStorage(directory) with {
            RecordSerialization = DatabaseRecordSerialization.RecordGraphV1,
            PreparedTransactionWal = true,
            IndexSize = 128, PageSize = 1 << 16, MemorySize = 1 << 20, SegmentSize = 1 << 22,
            ManagedMemoryLimitBytes = budget.MemoryLimitBytes, TemporaryStorageLimitBytes = budget.TemporaryStorageLimitBytes,
            TransactionMemoryLimit = 1 << 20, TemporaryDirectory = work, ParentBudget = budget
        };
        try {
            using var db = new TestDatabase(options, captureInserts: true);
            DatabaseAssertions.Empty(db.Items);
            using var transaction = legacyTransaction ? db.BeginTransaction() : null;
            var rows = global::System.Linq.Enumerable.Range(1, count).Select(id =>
                new ItemRecord(new(id), id * 10, new string((char)('a' + id), payloadLength))).ToArray();
            IReadOnlyList<ItemRecord>? transition = null;
            string[] spillFiles = [];
            ResourceReservation? pressure = null;
            var reject = new InvalidOperationException("reject the statement");
            db.ObserveInserted = inserted => {
                transition = inserted;
                spillFiles = WorkFiles(work).Where(file => new FileInfo(file).Length >= (long)count * payloadLength * sizeof(char)).ToArray();
                Assert.NotEmpty(spillFiles);
                Assert.Equal(rows, inserted.OrderBy(row => row.Key.Id).ToArray());
                Assert.Equal(rows, inserted.OrderBy(row => row.Key.Id).ToArray());
                pressure!.Dispose();
                if (db.InsertTriggerCounts.Count == 1) { throw reject; }
            };

            var failure = DatabaseAssertions.Exception(() => Insert());
            Assert.True(ReferenceEquals(reject, failure), failure?.ToString());
            Assert.Equal(new[] { count }, db.InsertTriggerCounts);
            Assert.Throws<ObjectDisposedException>(() => transition!.GetEnumerator().MoveNext());
            Assert.Contains(spillFiles, file => !File.Exists(file));
            DatabaseAssertions.Empty(db.Items);

            Assert.Equal((long)count, Insert());
            Assert.Equal(new[] { count, count }, db.InsertTriggerCounts);
            Assert.Throws<ObjectDisposedException>(() => transition!.GetEnumerator().MoveNext());
            Assert.Contains(spillFiles, file => !File.Exists(file));
            transaction?.Commit();
            transaction?.Dispose();
            Assert.Empty(WorkFiles(work));
            Assert.Equal(rows, db.Items.OrderBy(row => row.Key.Id).ToArray());

            long Insert() {
                using var reservation = budget.ReserveMemory(budget.AvailableMemoryBytes - (4 << 20));
                pressure = reservation;
                return db.Items.InsertRange(rows.Reverse());
            }
        } finally {
            if (Directory.Exists(directory)) { Directory.Delete(directory, true); }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeleteRange_SpillsTransitionRowsAndRestoresRowsWhenTheTriggerRejects(bool legacyTransaction) {
        const int count = 144;
        const int payloadLength = 16 << 10;
        var root = Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT") ?? Path.GetTempPath();
        var directory = Path.Combine(root, "delete-transition-" + Guid.NewGuid().ToString("N"));
        var work = Path.Combine(directory, "work");
        var options = DatabaseContainerOptions.OnStorage(directory) with {
            RecordSerialization = DatabaseRecordSerialization.RecordGraphV1,
            IndexSize = 128, PageSize = 1 << 16, MemorySize = 1 << 20, SegmentSize = 1 << 22,
            ManagedMemoryLimitBytes = 12 << 20, TemporaryStorageLimitBytes = 64 << 20,
            TransactionMemoryLimit = 8 << 20, TemporaryDirectory = work
        };
        try {
            using var db = new TestDatabase(options);
            var rows = global::System.Linq.Enumerable.Range(1, count).Select(id =>
                new ItemRecord(new(id), id * 10, new string((char)('a' + id), payloadLength))).ToArray();
            foreach (var batch in rows.Chunk(24)) { db.Items.InsertRange(batch); }
            using var transaction = legacyTransaction ? db.BeginTransaction() : null;
            var keys = new[] { new ItemKey(0) }.Concat(rows.Reverse().Select(row => row.Key)).Append(rows[0].Key).ToArray();
            IReadOnlyList<ItemRecord>? deleted = null;
            var calls = 0;
            var reject = new InvalidOperationException("reject the statement");
            db.ObserveDeleted = changes => {
                calls++;
                deleted = changes.Deleted;
                Assert.Empty(changes.Inserted);
                Assert.Contains(WorkFiles(work), file => new FileInfo(file).Length >= (long)count * payloadLength);
                Assert.Equal(rows, deleted.OrderBy(row => row.Key.Id).ToArray());
                Assert.Equal(rows, deleted.OrderBy(row => row.Key.Id).ToArray());
                if (calls == 1) { throw reject; }
            };

            var failure = DatabaseAssertions.Exception(() => db.Items.DeleteRange(keys));
            Assert.True(ReferenceEquals(reject, failure), failure?.ToString());
            Assert.Equal(1, calls);
            Assert.Throws<ObjectDisposedException>(() => deleted!.GetEnumerator().MoveNext());
            Assert.Empty(WorkFiles(work));
            Assert.Equal(rows, db.Items.OrderBy(row => row.Key.Id).ToArray());

            Assert.Equal((long)count, db.Items.DeleteRange(keys));
            Assert.Equal(2, calls);
            Assert.Throws<ObjectDisposedException>(() => deleted!.GetEnumerator().MoveNext());
            Assert.Empty(WorkFiles(work));
            DatabaseAssertions.Empty(db.Items);
            transaction?.Commit();
        } finally {
            if (Directory.Exists(directory)) { Directory.Delete(directory, true); }
        }

    }

    private static IEnumerable<string> WorkFiles(string work) {
        if (!Directory.Exists(work)) { return []; }
        return Directory.EnumerateFiles(work, "*.tmp", SearchOption.AllDirectories);
    }

    [Theory]
    [InlineData(false, 144)]
    [InlineData(true, 144)]
    [InlineData(false, 512)]
    [InlineData(true, 512)]
    public void UpdateRange_SpillsBothTransitionSetsAndRestoresRowsWhenTheTriggerRejects(bool legacyTransaction, int count) {
        const int payloadLength = 16 << 10;
        var root = Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT") ?? Path.GetTempPath();
        var directory = Path.Combine(root, "update-transition-" + Guid.NewGuid().ToString("N"));
        var work = Path.Combine(directory, "work");
        var budget = new ResourceBudget((count == 512 ? 96 : 40) << 20, (count == 512 ? 256 : 96) << 20);
        var options = DatabaseContainerOptions.OnStorage(directory) with {
            RecordSerialization = DatabaseRecordSerialization.RecordGraphV1,
            PreparedTransactionWal = true,
            IndexSize = 128, PageSize = 1 << 16, MemorySize = 1 << 20, SegmentSize = 1 << 22,
            ManagedMemoryLimitBytes = budget.MemoryLimitBytes, TemporaryStorageLimitBytes = budget.TemporaryStorageLimitBytes,
            TransactionMemoryLimit = 1 << 20, TemporaryDirectory = work, ParentBudget = budget
        };
        try {
            using var db = new TestDatabase(options);
            var before = global::System.Linq.Enumerable.Range(1, count).Select(id =>
                new ItemRecord(new(id), id * 10, new string((char)('a' + id), payloadLength))).ToArray();
            foreach (var batch in before.Chunk(24)) { db.Items.InsertRange(batch); }
            using var transaction = legacyTransaction ? db.BeginTransaction() : null;
            var after = before.Select(row => row with { Value = -row.Value }).ToArray();
            var keys = before.Reverse().Select(row => row.Key).Append(before[0].Key).ToArray();
            var calls = 0;
            ResourceReservation? pressure = null;
            string? originalFile = null;
            string? updatedFile = null;
            IReadOnlyList<ItemRecord>? deleted = null;
            IReadOnlyList<ItemRecord>? inserted = null;
            IEnumerator<ItemRecord>? heldReader = null;
            var reject = new InvalidOperationException("reject the statement");
            db.ObserveUpdated = changes => {
                calls++;
                deleted = changes.Deleted;
                inserted = changes.Inserted;
                Assert.NotNull(originalFile);
                var files = LargeWorkFiles().ToArray();
                Assert.Contains(originalFile, files);
                updatedFile = Assert.Single(files, file => file != originalFile && Path.GetDirectoryName(file) == Path.GetDirectoryName(originalFile));
                Assert.Equal(before, deleted.OrderBy(row => row.Key.Id).ToArray());
                Assert.Equal(after, inserted.OrderBy(row => row.Key.Id).ToArray());
                Assert.Equal(before, deleted.OrderBy(row => row.Key.Id).ToArray());
                Assert.Equal(after, inserted.OrderBy(row => row.Key.Id).ToArray());
                heldReader = inserted.GetEnumerator();
                Assert.True(heldReader.MoveNext());
                pressure!.Dispose();
                if (calls == 1) { throw reject; }
            };

            var failure = DatabaseAssertions.Exception(() => Write());
            Assert.True(ReferenceEquals(reject, failure), failure?.ToString());
            Assert.Equal(1, calls);
            Assert.Throws<ObjectDisposedException>(() => deleted!.GetEnumerator().MoveNext());
            Assert.Throws<ObjectDisposedException>(() => inserted!.GetEnumerator().MoveNext());
            Assert.Throws<ObjectDisposedException>(() => heldReader!.Current);
            Assert.Throws<ObjectDisposedException>(() => heldReader!.MoveNext());
            Assert.False(File.Exists(originalFile));
            Assert.False(File.Exists(updatedFile));
            Assert.Equal(before, db.Items.OrderBy(row => row.Key.Id).ToArray());

            originalFile = null;
            Assert.Equal((long)count, Write());
            Assert.Equal(2, calls);
            Assert.Throws<ObjectDisposedException>(() => deleted!.GetEnumerator().MoveNext());
            Assert.Throws<ObjectDisposedException>(() => inserted!.GetEnumerator().MoveNext());
            Assert.Throws<ObjectDisposedException>(() => heldReader!.Current);
            Assert.Throws<ObjectDisposedException>(() => heldReader!.MoveNext());
            Assert.False(File.Exists(originalFile));
            Assert.False(File.Exists(updatedFile));
            transaction?.Commit();
            transaction?.Dispose();
            Assert.Empty(WorkFiles(work));
            Assert.Equal(after, db.Items.OrderBy(row => row.Key.Id).ToArray());

            long Write() {
                using var reservation = budget.ReserveMemory(budget.AvailableMemoryBytes - (4 << 20));
                pressure = reservation;
                return db.Items.UpdateRange(keys, Update);
            }

            ItemRecord Update(ItemRecord row) {
                originalFile ??= Assert.Single(LargeWorkFiles());
                return row with { Value = -row.Value };
            }
        } finally {
            if (Directory.Exists(directory)) { Directory.Delete(directory, true); }
        }

        IEnumerable<string> LargeWorkFiles() => WorkFiles(work).Where(file =>
            new FileInfo(file).Length >= (long)count * payloadLength * sizeof(char));
    }

    private sealed class UnkeyedDatabase() : DatabaseContainer(DatabaseContainerOptions.InMemory) {
        public Table<int> Items => this.Table<int>();
        protected override void EnsureTransactionSchema() => _ = this.Items;
    }

    private sealed class FullRowKeyDatabase(DatabaseContainerOptions options) : DatabaseContainer(options) {
        public Table<ItemRecord> Items => this.Table<ItemRecord>();
        protected override void EnsureTransactionSchema() => _ = this.Items;
    }

    [Fact]
    public void FullRowMergeRange_SpillsReplacementLookupAndReleasesFiles() {
        const int count = 512;
        var root = Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT") ?? Path.GetTempPath();
        var directory = Path.Combine(root, "full-row-merge-lookup-" + Guid.NewGuid().ToString("N"));
        var work = Path.Combine(directory, "work");
        var budget = new ResourceBudget(40 << 20, 96 << 20);
        var options = DatabaseContainerOptions.OnStorage(directory) with {
            RecordSerialization = DatabaseRecordSerialization.RecordGraphV1,
            PreparedTransactionWal = true,
            IndexSize = 128, PageSize = 1 << 16, MemorySize = 1 << 20, SegmentSize = 1 << 22,
            ManagedMemoryLimitBytes = budget.MemoryLimitBytes, TemporaryStorageLimitBytes = budget.TemporaryStorageLimitBytes,
            TransactionMemoryLimit = 1 << 20, TemporaryDirectory = work, ParentBudget = budget
        };
        var oldPayload = new string('a', 8);
        var newPayload = new string('b', oldPayload.Length + 4);
        var before = global::System.Linq.Enumerable.Range(1, count)
            .Select(id => new ItemRecord(new(id), id, oldPayload)).ToArray();
        var after = before.Select(row => row with { Value = -row.Value, Name = newPayload }).ToArray();
        // DiskLookup は各行にグループ側で36バイト、値側で12バイトのヘッダーを付ける。
        var groupLength = LookupFileLength(before, 36);
        var valueLength = LookupFileLength(after, 12);
        Assert.NotEqual(groupLength, valueLength);
        try {
            using var db = new FullRowKeyDatabase(options);
            var table = (StoredTable<ItemRecord>)db.Items;
            foreach (var batch in before.Chunk(128)) { table.InsertRange(batch); }
            using var transaction = db.BeginTransaction();
            string? groupFile = null;
            string? valueFile = null;
            using (var pressure = budget.ReserveMemory(budget.AvailableMemoryBytes - (384 << 10))) {
                table.GatewayCheckUpdate = (_, _) => {
                    if (groupFile is not null) { return; }
                    groupFile = Assert.Single(WorkFiles(work), file => new FileInfo(file).Length == groupLength);
                    valueFile = Assert.Single(WorkFiles(work), file => new FileInfo(file).Length == valueLength);
                    pressure.Dispose();
                };
                var counts = table.MergeRange(after.Reverse(), static row => row.Key.Id, static row => row.Key.Id,
                    static (_, _) => throw new InvalidOperationException("A merge source row should have matched."),
                    static (_, row) => row);
                Assert.Equal(((long)count, (long)count, 0L), counts);
            }
            table.GatewayCheckUpdate = null;
            Assert.NotNull(groupFile);
            Assert.NotNull(valueFile);
            Assert.False(File.Exists(groupFile));
            Assert.False(File.Exists(valueFile));
            transaction.Commit();
            transaction.Dispose();
            Assert.Empty(WorkFiles(work));
            Assert.Equal(after, table.OrderBy(row => row.Key.Id).ToArray());
        } finally {
            if (Directory.Exists(directory)) { Directory.Delete(directory, true); }
        }

        static long LookupFileLength(IEnumerable<ItemRecord> rows, int headerBytes) =>
            rows.Sum(row => (long)global::Seamless.Execution.Codecs.RecordGraphSerializer<ItemRecord>.GetEncodedLength(row) + headerBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FullRowKey_ExplicitSerializationPreservesRowsAcrossCheckpointAndReplay(bool graph) {
        var root = Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT") ?? Path.GetTempPath();
        var directory = Path.Combine(root, "full-row-key-" + Guid.NewGuid().ToString("N"));
        var options = DatabaseContainerOptions.OnStorage(directory) with {
            RecordSerialization = graph ? DatabaseRecordSerialization.RecordGraphV1 : DatabaseRecordSerialization.CanonicalV1,
            IndexSize = 128, PageSize = 4096, SegmentSize = 1 << 20, MemorySize = 1 << 20
        };
        var first = new ItemRecord(new(1), 10, "同じキー部分");
        var second = first with { Value = 20 };
        var replacement = first with { Name = "変更後" };
        var extra = first with { Name = "消去対象" };
        try {
            using (var db = new FullRowKeyDatabase(options)) {
                Assert.Equal(2L, db.Items.InsertRange([first, second]));
                var duplicate = DatabaseAssertions.Throws<PrimaryKeyViolationException>(() => db.Items.InsertRange([extra, second]));
                Assert.Equal(second, Assert.IsType<ItemRecord>(duplicate.Key));
                Assert.False(db.Items.Contains(extra));
                DatabaseAssertions.Throws<PrimaryKeyViolationException>(() => db.Items.Update(first, _ => second));
                Assert.True(db.Items.Contains(first));
                db.CheckpointTransactionsAsync().AsTask().GetAwaiter().GetResult();
            }
            using (var db = new FullRowKeyDatabase(options)) {
                Assert.True(db.Items.Contains(first));
                Assert.True(db.Items.Contains(second));
                using (db.BeginTransaction()) {
                    Assert.True(db.Items.Delete(second));
                }
                Assert.True(db.Items.Contains(second));
                Assert.True(db.Items.Update(first, _ => replacement));
                Assert.True(db.Items.Delete(second));
                db.DiscardOnDispose = true;
            }
            using (var db = new FullRowKeyDatabase(options)) {
                Assert.Equal(replacement, DatabaseAssertions.Single(db.Items));
                Assert.Equal(1L, db.Items.DeleteAll());
            }
            using (var db = new FullRowKeyDatabase(options)) {
                DatabaseAssertions.Empty(db.Items);
            }
            if (!graph) {
                using var mismatched = new FullRowKeyDatabase(options with { RecordSerialization = DatabaseRecordSerialization.Default });
                DatabaseAssertions.Throws<InvalidDataException>(() => mismatched.Items.Contains(first));
            }
        } finally {
            if (Directory.Exists(directory)) { Directory.Delete(directory, true); }
        }
    }

    private sealed class FullRowSeedSource(ItemRecord row) : IDatabaseImportSource {
        public IEnumerable<T> ReadTable<T>(global::Seamless.Database.System.Keys.DatabaseObject key) =>
            key.Name == nameof(FullRowKeyDatabase.Items) ? [(T)(object)row] : [];
    }

    [Fact]
    public async Task GatewayVersionedFullRowKeyPreservesCommitRollbackAndReplay() {
        var root = Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT") ?? Path.GetTempPath();
        var path = Path.Combine(root, "gateway-full-row-" + Guid.NewGuid().ToString("N"));
        var first = new ItemRecord(new(1), 10, "最初");
        var second = first with { Value = 20 };
        var updated = first with { Name = "更新後" };
        var inserted = new ItemRecord(new(2), 30, "追加");
        try {
            await Exercise(reopen: false);
            await Exercise(reopen: true);
        } finally {
            if (Directory.Exists(path)) { Directory.Delete(path, true); }
        }

        async Task Exercise(bool reopen) {
            using var resources = new ExecutionScope(new() {
                MemoryLimitBytes = 64 << 20, TemporaryStorageLimitBytes = 64 << 20, TemporaryDirectory = Path.Combine(path, "work")
            });
            var metadata = resources.Budget.CreateChild(2 << 20, 0);
            await using var journal = new PreparedTransactionJournal(Path.Combine(path, "wal"), new() {
                MaxFrameBytes = 4096, QueueBytes = 16384, SegmentBytes = 65536, CatalogIdentity = "full-row-gateway-tests-v1"
            }, resources.Budget);
            var options = new TransactionCoordinatorOptions {
                Concurrency = TransactionConcurrencyMode.Optimistic, ParentBudget = resources.Budget,
                History = new() {
                    MaxRetainedMemoryBytes = 1 << 20, MaxRetainedStorageBytes = 4 << 20, MaxMetadataBytes = 1 << 20,
                    MaintenanceReserveMemoryBytes = 64 << 10, MaintenanceReserveStorageBytes = 1 << 20,
                    MaintenanceWaitTimeout = TimeSpan.FromSeconds(5)
                }
            };
            using var group = new VersionedTransactionParticipantGroup(1, 0, "full-row-table", metadata);
            await using var owner = new TransactionCoordinator(null, null, journal, options);
            owner.Register(group);
            var generation = Guid.Parse("2345a50d-1421-42cb-a6ce-00ce02b02d3a");
            var ready = false;
            var profile = new GatewayDatabaseProfile(journal.WalId, group.Partition) { GenerationId = generation };
            var databaseOptions = DatabaseContainerOptions.OnStorage(Path.Combine(path, "db")) with {
                GatewayProfile = profile, TransactionConcurrency = options.Concurrency, TransactionHistory = options.History,
                RecordSerialization = DatabaseRecordSerialization.CanonicalV1, ParentBudget = resources.Budget,
                IndexSize = 16, PageSize = 4096, SegmentSize = 65536, MemorySize = 65536
            };
            string? seedHash = null;
            if (!reopen) {
                var seedOwner = new GatewayTransactionOwner(Guid.NewGuid(), 1);
                var seed = new GatewayVersionedSeed(profile, seedOwner);
                using var candidate = new FullRowKeyDatabase(databaseOptions with { GatewayVersionedSeed = seed });
                var counts = global::Seamless.Database.Transfer.GeneratedDatabaseLoader.Load(candidate,
                    [new(nameof(FullRowKeyDatabase.Items), "", nameof(FullRowKeyDatabase.Items), [])], new FullRowSeedSource(first));
                Assert.Equal(1L, counts[nameof(FullRowKeyDatabase.Items)]);
                seedHash = candidate.SealGatewayVersionedSeed(seedOwner).DataSha256;
            }
            using var binding = new GatewayVersionedBinding(owner, group, journal.WalId, generation, options, metadata, () => ready);
            using var db = new FullRowKeyDatabase(databaseOptions with { GatewayVersionedBinding = binding });
            try {
                owner.ConfigureMaintenance(() => journal.CheckpointAsync((_, lsn) => {
                    db.SaveGatewayVersionedCheckpoint(lsn, owner.GetDomainDiagnostics().PublishedVersion);
                    return ValueTask.CompletedTask;
                }));
                db.InitializeGatewayVersionedStorage(seedHash);
                var checkpoint = db.GatewayVersionedCheckpoint;
                owner.RecoverVersioned(checkpoint.Lsn, checkpoint.Version);
                ready = true;

                if (reopen) {
                    await using var scope = await owner.BeginReadOnlyAsync();
                    using var execution = db.EnterGatewayVersionedExecution(new(scope.Id, 1), scope);
                    Assert.Equal(new[] { updated, second, inserted }, db.Items.OrderBy(row => row.Value).ToArray());
                    Assert.Equal(updated, db.Items[updated]);
                    await scope.CommitAsync();
                    return;
                }

                await using (var scope = await owner.BeginAsync()) {
                    using var execution = db.EnterGatewayVersionedExecution(new(scope.Id, 1), scope);
                    Assert.True(db.Items.Contains(first));
                    Assert.Equal(1L, db.Items.InsertRange([second]));
                    DatabaseAssertions.Throws<PrimaryKeyViolationException>(() => db.Items.InsertRange([inserted, second]));
                    Assert.False(db.Items.Contains(inserted));
                    DatabaseAssertions.Throws<PrimaryKeyViolationException>(() => db.Items.Update(first, _ => second));
                    Assert.Equal(2L, db.Items.LongCount);
                    await scope.CommitAsync();
                }
                await owner.CheckpointVersionedAsync();
                await using (var scope = await owner.BeginAsync()) {
                    using var execution = db.EnterGatewayVersionedExecution(new(scope.Id, 1), scope);
                    Assert.True(db.Items.Delete(second));
                    var prepared = false;
                    ((IGatewayTruncatableTable)db.Items).TruncateGatewayRows(() => prepared = true);
                    Assert.True(prepared);
                    DatabaseAssertions.Empty(db.Items);
                }
                await using (var scope = await owner.BeginAsync()) {
                    using var execution = db.EnterGatewayVersionedExecution(new(scope.Id, 1), scope);
                    Assert.True(db.Items.Contains(second));
                    Assert.True(db.Items.Replace(first, updated));
                    var merge = db.Items.MergeRange([inserted], static row => row.Value, static row => row.Value,
                        static (_, row) => row, static (_, row) => row);
                    Assert.Equal((0L, 0L, 1L), merge);
                    await scope.CommitAsync();
                }
            } finally {
                binding.AllowDisposeForShutdown();
            }
        }
    }

    private static TestDatabase CreateDatabase(bool captureInserts = false) =>
        new(DatabaseContainerOptions.InMemory with {
            RecordSerialization = DatabaseRecordSerialization.RecordGraphV1
        }, captureInserts);

    private sealed class RelationDatabase() : DatabaseContainer(DatabaseContainerOptions.InMemory with {
        RecordSerialization = DatabaseRecordSerialization.RecordGraphV1
    }) {
        public Relation<ItemKey, ItemRecord> Items {
            get => this.Relation<ItemKey, ItemRecord>(static row => row.Key);
            set => AssignRelation(this.Items, value);
        }

        protected override void EnsureTransactionSchema() => _ = this.Items;
    }

    [Fact]
    public void RelationAssignment_AppliesSetExpressionsWithNoPublicRowMutation() {
        using var db = new RelationDatabase();
        var first = new ItemRecord(new(1), 10, "first");
        var second = first with { Key = new(2) };
        db.Items = [first];
        db.Items = db.Items.Union([first, second]);
        Assert.Equal(2L, db.Items.LongCount);
        var third = first with { Key = new(3) };
        DatabaseAssertions.Throws<PrimaryKeyViolationException>(() => db.Items = db.Items.Union([third, first with { Value = 11 }]));
        Assert.False(db.Items.Contains(third));
        Assert.Equal(first, db.Items[first.Key]);
        Assert.Equal(second, db.Items[second.Key]);
        db.Items = db.Items.Where(row => row.Key != second.Key);
        Assert.Equal(first, DatabaseAssertions.Single(db.Items));
        Assert.Null(db.Items.GetType().GetMethod("Insert"));
        Assert.Null(typeof(Table<ItemKey, ItemRecord>).GetMethod("Assign"));
        Assert.Null(typeof(Table<ItemKey, ItemRecord>).GetMethod("AssignRows"));
        foreach (var method in new[] { "Add", "AddRange", "Remove", "RemoveRange" }) {
            Assert.Null(typeof(Table<ItemKey, ItemRecord>).GetMethod(method));
            Assert.Null(typeof(StoredTable<int>).GetMethod(method));
            Assert.Null(typeof(StoredTable<ItemKey, ItemRecord>).GetMethod(method));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InsertRange_RollsBackDuplicateAndNotifiesOncePerSuccessfulCall(bool legacyTransaction) {
        using var db = CreateDatabase(captureInserts: true);
        using var transaction = legacyTransaction ? db.BeginTransaction() : null;
        var original = new ItemRecord(new(1), 10, "original");
        var next = new ItemRecord(new(2), 20, "next");

        db.Items.Insert(original);
        var conflict = DatabaseAssertions.Throws<PrimaryKeyViolationException>(() => db.Items.InsertRange([next, original]));
        Assert.Equal(original.Key, Assert.IsType<ItemKey>(conflict.Key));
        Assert.False(db.Items.ContainsKey(next.Key));
        Assert.Equal(original, db.Items[original.Key]);
        DatabaseAssertions.Throws<PrimaryKeyViolationException>(() => db.Items.InsertRange([next, next]));
        Assert.False(db.Items.ContainsKey(next.Key));
        Assert.Equal(new[] { 1 }, db.InsertTriggerCounts);

        Assert.Equal(0L, db.Items.InsertRange([]));
        Assert.Equal(1L, db.Items.InsertRange([next]));
        Assert.Equal(new[] { 1, 0, 1 }, db.InsertTriggerCounts);
        transaction?.Commit();
        Assert.Equal(next, db.Items[next.Key]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Insert_DuplicateKeyThrowsAndLeavesTheOriginalRow(bool legacyTransaction, bool captureInserts) {
        using var db = CreateDatabase(captureInserts);
        using var transaction = legacyTransaction ? db.BeginTransaction() : null;
        var original = new ItemRecord(new(1), 10, "original");
        db.Items.Insert(original);

        var same = DatabaseAssertions.Throws<PrimaryKeyViolationException>(() => db.Items.Insert(original));
        Assert.Equal(original.Key, Assert.IsType<ItemKey>(same.Key));
        var different = DatabaseAssertions.Throws<PrimaryKeyViolationException>(() => db.Items.Insert(original with { Value = 20 }));
        Assert.Equal(original.Key, Assert.IsType<ItemKey>(different.Key));
        Assert.Equal(original, DatabaseAssertions.Single(db.Items));
        if (captureInserts) {
            Assert.Equal(new[] { 1 }, db.InsertTriggerCounts);
        } else {
            Assert.Empty(db.InsertTriggerCounts);
        }
        transaction?.Commit();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Indexer_UpdatesByOldKeyAndDoesNotInsertWhenMissing(bool legacyTransaction) {
        using var db = CreateDatabase();
        using var transaction = legacyTransaction ? db.BeginTransaction() : null;
        var first = new ItemRecord(new(1), 10, "first");
        var second = new ItemRecord(new(2), 20, "second");
        var replacement = first with { Key = new(3) };

        db.Items.InsertRange([first, second]);
        db.Items[replacement.Key] = replacement;
        Assert.False(db.Items.ContainsKey(replacement.Key));
        var conflict = DatabaseAssertions.Throws<PrimaryKeyViolationException>(() => db.Items[first.Key] = second);
        Assert.Equal(second.Key, Assert.IsType<ItemKey>(conflict.Key));
        Assert.Equal(first, db.Items[first.Key]);
        db.Items[first.Key] = replacement;
        Assert.False(db.Items.ContainsKey(first.Key));
        Assert.Equal(replacement, db.Items[replacement.Key]);
        Assert.Equal(second, db.Items[second.Key]);

        transaction?.Commit();
    }

    [Theory]
    [InlineData(DatabaseRecordSerialization.Default, false)]
    [InlineData(DatabaseRecordSerialization.Default, true)]
    [InlineData(DatabaseRecordSerialization.CanonicalV1, false)]
    [InlineData(DatabaseRecordSerialization.CanonicalV1, true)]
    [InlineData(DatabaseRecordSerialization.RecordGraphV1, false)]
    [InlineData(DatabaseRecordSerialization.RecordGraphV1, true)]
    public void FullRowInsert_AllColumnsDefineUniquenessAndBatchDuplicatesRollBack(
        DatabaseRecordSerialization serialization, bool legacyTransaction) {
        using var db = new FullRowInsertDatabase(DatabaseContainerOptions.InMemory with { RecordSerialization = serialization });
        var original = new FullRowInsertRecord(1, 10, new string('x', 4));
        var equivalent = original with { Name = new string('x', 4) };
        var different = original with { Value = 20 };
        var pending = original with { Value = 30 };
        var followup = original with { Value = 40 };

        using (var transaction = legacyTransaction ? db.BeginTransaction() : null) {
            db.Items.Insert(original);
            var duplicate = DatabaseAssertions.Throws<PrimaryKeyViolationException>(() => db.Items.Insert(equivalent));
            Assert.Equal(original, Assert.IsType<FullRowInsertRecord>(duplicate.Key));

            db.Items.Insert(different);
            var existing = DatabaseAssertions.Throws<PrimaryKeyViolationException>(() => db.Items.InsertRange([pending, equivalent]));
            Assert.Equal(original, Assert.IsType<FullRowInsertRecord>(existing.Key));
            Assert.False(db.Items.Contains(pending));

            var withinBatch = DatabaseAssertions.Throws<PrimaryKeyViolationException>(() => db.Items.InsertRange([pending, pending]));
            Assert.Equal(pending, Assert.IsType<FullRowInsertRecord>(withinBatch.Key));
            Assert.Equal(new[] { original, different }, db.Items.OrderBy(row => row.Value).ToArray());

            Assert.Equal(1L, db.Items.InsertRange([followup]));
            transaction?.Commit();
        }

        Assert.Equal(new[] { original, different, followup }, db.Items.OrderBy(row => row.Value).ToArray());
    }

    [Theory]
    [InlineData(DatabaseRecordSerialization.Default, false)]
    [InlineData(DatabaseRecordSerialization.Default, true)]
    [InlineData(DatabaseRecordSerialization.CanonicalV1, false)]
    [InlineData(DatabaseRecordSerialization.CanonicalV1, true)]
    [InlineData(DatabaseRecordSerialization.RecordGraphV1, false)]
    [InlineData(DatabaseRecordSerialization.RecordGraphV1, true)]
    public void FullRowInsertRange_RejectsOversizedKeyBeforeCommitAndKeepsTheTransactionUsable(
        DatabaseRecordSerialization serialization, bool legacyTransaction) {
        var root = Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT") ?? Path.GetTempPath();
        var directory = Path.Combine(root, "full-row-large-key-" + Guid.NewGuid().ToString("N"));
        var options = DatabaseContainerOptions.OnStorage(directory) with {
            RecordSerialization = serialization,
            PreparedTransactionWal = true,
            IndexSize = 128, PageSize = 1 << 16, MemorySize = 1 << 20, SegmentSize = 1 << 22
        };
        var original = new FullRowInsertRecord(1, 10, "original");
        var pending = new FullRowInsertRecord(2, 20, "pending");
        // 全列キーの符号化結果は、どの保存形式でも Tsavorite のインライン上限を超える。
        var oversized = new FullRowInsertRecord(3, 30, new string('x', 16 << 10));
        var followup = new FullRowInsertRecord(4, 40, "followup");
        var expected = new[] { original, followup };

        try {
            using (var db = new FullRowInsertDatabase(options)) {
                var table = db.Items;
                using (var transaction = legacyTransaction ? db.BeginTransaction() : null) {
                    table.Insert(original);
                    DatabaseAssertions.Throws<InvalidOperationException>(() => { table.InsertRange([pending, oversized]); });
                    Assert.Equal(original, DatabaseAssertions.Single(table));
                    Assert.Equal(1L, table.InsertRange([followup]));
                    transaction?.Commit();
                }
                Assert.Equal(expected, table.OrderBy(row => row.Id).ToArray());
            }

            using var reopened = new FullRowInsertDatabase(options);
            Assert.Equal(expected, reopened.Items.OrderBy(row => row.Id).ToArray());
        } finally {
            if (Directory.Exists(directory)) { Directory.Delete(directory, true); }
        }
    }

    private sealed class FullRowInsertDatabase(DatabaseContainerOptions options) : DatabaseContainer(options) {
        public Table<FullRowInsertRecord> Items => this.Table<FullRowInsertRecord>();
        protected override void EnsureTransactionSchema() => _ = this.Items;
    }


    [Fact]
    public void FullRowStoredTableExposesTheReadOnlySetContract() {
        using var db = new UnkeyedDatabase();
        var table = db.Items;
        Assert.Equal(typeof(StoredTable<int>),table.GetType());
        var stored = (StoredTable<int>)table;
        Assert.DoesNotContain(typeof(System.Collections.Generic.ICollection<int>), stored.GetType().GetInterfaces());
        Assert.True(typeof(global::Seamless.Collections.ISet<int>).IsAssignableFrom(stored.GetType()));
        var rows = (global::Seamless.Collections.ISet<int>)stored;
        stored.Insert(32);
        stored.Insert(8);

        Assert.Equal(2, rows.Count);
        Assert.Equal((true, false), (rows.Contains(32), rows.Contains(15)));
        Assert.Equal(new[] { 8, 32 }, global::System.Linq.Enumerable.Order(rows));
    }

    [Fact]
    public void Indexer_UsesTheEntireOldRowAsTheKey() {
        using var db = new UnkeyedDatabase();
        db.Items.Insert(1);
        db.Items[2] = 3;
        Assert.Equal(1, DatabaseAssertions.Single(db.Items));
        db.Items[1] = 3;
        Assert.Equal(3, DatabaseAssertions.Single(db.Items));
    }

    [Fact]
    public void Update_KeyUnchanged_UpdatesRecordInPlace() {
        using var db = CreateDatabase();
        var key = new ItemKey(1);
        using(var tx = db.BeginTransaction()) {
            db.Items.Insert(new(key, 10, "initial"));
            tx.Commit();
        }

        using(var tx = db.BeginTransaction()) {
            db.Items.Update(key, static current => current with { Value = 20, Name = "updated" });
            tx.Commit();
        }

        Assert.Equal(20, db.Items[key].Value);
        Assert.Equal("updated", db.Items[key].Name);
    }

    [Fact]
    public void Update_KeyNotFound_ReturnsFalseWithoutInvokingUpdater() {
        using var db = CreateDatabase();
        var key = new ItemKey(999);

        using var tx = db.BeginTransaction();
        Assert.False(db.Items.Update(key, static _ => throw new InvalidOperationException("No update was expected.")));
    }

    [Fact]
    public void UpdateRange_SwapsKeysAndCountsEachExistingKeyOnce() {
        using var db = CreateDatabase();
        var first = new ItemRecord(new(10), 10, "first");
        var second = new ItemRecord(new(20), 20, "second");
        db.Items.InsertRange([first, second]);

        var calls = 0;
        var count = db.Items.UpdateRange([first.Key, first.Key, second.Key, new(99)], row => {
            calls++;
            return row with { Key = row.Key == first.Key ? second.Key : first.Key };
        });
        Assert.Equal(2L, count);
        Assert.Equal(2, calls);
        Assert.Equal(first with { Key = second.Key }, db.Items[second.Key]);
        Assert.Equal(second with { Key = first.Key }, db.Items[first.Key]);

        var conflict = DatabaseAssertions.Throws<PrimaryKeyViolationException>(
            () => db.Items.UpdateRange([first.Key], row => row with { Key = second.Key }));
        Assert.Equal(second.Key, Assert.IsType<ItemKey>(conflict.Key));
        Assert.Equal(second with { Key = first.Key }, db.Items[first.Key]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpdateRange_SpillsThePlanAndKeepsKeyChangesAtomic(bool legacyTransaction) {
        const int count = 512;
        var root = Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT") ?? Path.GetTempPath();
        var directory = Path.Combine(root, "update-spill-" + Guid.NewGuid().ToString("N"));
        var options = DatabaseContainerOptions.OnStorage(directory) with {
            RecordSerialization = DatabaseRecordSerialization.RecordGraphV1,
            PreparedTransactionWal = true,
            IndexSize = 128, PageSize = 1 << 16, MemorySize = 1 << 20, SegmentSize = 1 << 22,
            ManagedMemoryLimitBytes = 48 << 20, TemporaryStorageLimitBytes = 128 << 20, TransactionMemoryLimit = 128 << 10
        };
        try {
            using var db = new TestDatabase(options);
            var payload = new string('x', 16384);
            foreach (var batch in global::System.Linq.Enumerable.Range(1, count).Chunk(128)) {
                db.Items.InsertRange(batch.Select(id => new ItemRecord(new(id), id, payload)));
            }

            using var transaction = legacyTransaction ? db.BeginTransaction() : null;
            var storageBefore = db.TemporaryStorageBytes;
            var spilledBeforeAnyWrite = false;
            var keys = global::System.Linq.Enumerable.Range(1, count).Select(static id => new ItemKey(id));
            Assert.Equal((long)count, db.Items.UpdateRange(keys, row => {
                spilledBeforeAnyWrite |= db.TemporaryStorageBytes > storageBefore;
                return row with { Key = new(row.Key.Id % count + 1) };
            }));
            Assert.True(spilledBeforeAnyWrite);
            Assert.Equal(count, db.Items[new(1)].Value);

            var error = DatabaseAssertions.Throws<PrimaryKeyViolationException>(() => db.Items.UpdateRange([new(1), new(2)], row => row with { Key = new(1) }));
            Assert.Equal(new ItemKey(1), error.Key);
            Assert.Equal(count, db.Items[new(1)].Value);
            Assert.Equal(1, db.Items[new(2)].Value);
            transaction?.Commit();
        } finally {
            if (Directory.Exists(directory)) { Directory.Delete(directory, recursive: true); }
        }
    }

    [Fact]
    public void DeleteRange_AllowsKeysFromTheSameTableAndReturnsActualCount() {
        using var db = CreateDatabase();
        var first = new ItemRecord(new(10), 10, "first");
        var second = new ItemRecord(new(20), 20, "second");
        db.Items.InsertRange([first, second]);
        Assert.False(db.Items.Delete(new(99)));
        Assert.Equal(1L, db.Items.DeleteRange([first.Key, first.Key, new(99)]));
        Assert.Equal(1L, db.Items.DeleteRange(db.Items.Select(static row => row.Key)));
        Assert.Equal(0L, db.Items.DeleteAll());
        DatabaseAssertions.Empty(db.Items);
    }

    [Fact]
    public void Truncate_ParticipatesInTheTransactionForKeyedAndUnkeyedTables() {
        using var db = CreateDatabase();
        using var unkeyed = new UnkeyedDatabase();
        var row = new ItemRecord(new(1), 10, "initial");
        db.Items.Insert(row);
        unkeyed.Items.Insert(1);
        using (db.BeginTransaction()) {
            db.Items.Truncate();
            DatabaseAssertions.Empty(db.Items);
        }
        using (unkeyed.BeginTransaction()) {
            unkeyed.Items.Truncate();
            DatabaseAssertions.Empty(unkeyed.Items);
        }
        Assert.Equal(row, DatabaseAssertions.Single(db.Items));
        Assert.Equal(1, DatabaseAssertions.Single(unkeyed.Items));

        db.Items.Truncate();
        unkeyed.Items.Truncate();
        DatabaseAssertions.Empty(db.Items);
        DatabaseAssertions.Empty(unkeyed.Items);
        db.Items.Insert(row);
        Assert.Equal(row, DatabaseAssertions.Single(db.Items));
    }

    [Fact]
    public void Truncate_RejectsAnEmptyReferencingTableAndAllowsSelfReference() {
        using var db = new ForeignKeyDatabase();
        var row = new ParentRow(1);
        db.Parent.Insert(row);
        DatabaseAssertions.Empty(db.Child);
        var error = DatabaseAssertions.Throws<ForeignKeyViolationException>(() => db.Parent.Truncate());
        Assert.Equal("FK_Child_Parent", error.Constraint);
        Assert.Equal(row, DatabaseAssertions.Single(db.Parent));

        db.OnlySelf.Insert(new SelfRow(1, 1));
        db.OnlySelf.Truncate();
        DatabaseAssertions.Empty(db.OnlySelf);
    }

    [Fact]
    public async Task Truncate_CommitsOrRollsBackThroughTheTypedTransaction() {
        using var db = CreateDatabase();
        var row = new ItemRecord(new(1), 10, "initial");
        db.Items.Insert(row);
        await db.TruncateTyped(commit: false);
        Assert.Equal(row, DatabaseAssertions.Single(db.Items));
        await db.TruncateTyped(commit: true);
        DatabaseAssertions.Empty(db.Items);
    }

    [Fact]
    public void Update_KeyChanged_ReplacesKeyAtomically() {
        using var db = CreateDatabase();
        var oldKey = new ItemKey(1);
        var newKey = new ItemKey(2);
        using(var tx = db.BeginTransaction()) {
            db.Items.Insert(new(oldKey, 100, "moving"));
            tx.Commit();
        }

        using(var tx = db.BeginTransaction()) {
            db.Items.Update(oldKey, current => current with { Key = newKey, Value = 200 });
            tx.Commit();
        }

        Assert.False(db.Items.ContainsKey(oldKey));
        Assert.True(db.Items.ContainsKey(newKey));
        Assert.Equal(200, db.Items[newKey].Value);
        Assert.Equal(1, db.Items.Count);
    }

    [Fact]
    public void Update_KeyConflict_ThrowsAndPreservesOriginal() {
        using var db = CreateDatabase();
        var key1 = new ItemKey(1);
        var key2 = new ItemKey(2);
        using(var tx = db.BeginTransaction()) {
            db.Items.InsertRange([new(key1, 10, "first"), new(key2, 20, "second")]);
            tx.Commit();
        }

        using(var tx = db.BeginTransaction()) {
            DatabaseAssertions.Throws<PrimaryKeyViolationException>(() =>
                db.Items.Update(key1, current => current with { Key = key2 }));
            // コミットせずに抜ける（ロールバック）
        }

        Assert.True(db.Items.ContainsKey(key1));
        Assert.True(db.Items.ContainsKey(key2));
        Assert.Equal("first", db.Items[key1].Name);
        Assert.Equal("second", db.Items[key2].Name);
        Assert.Equal(2, db.Items.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Merge_MissingSearchKeyUsesTheKeyOfTheCreatedRow(bool legacyTransaction) {
        using var db = CreateDatabase(captureInserts: true);
        using var transaction = legacyTransaction ? db.BeginTransaction() : null;
        var searchKey = new ItemKey(1);
        var created = new ItemRecord(new(2), 10, "created");
        var createCalls = 0;

        Assert.Equal(MergeResult.Added, db.Items.Merge(searchKey, Create, UnexpectedUpdate));
        Assert.Equal(1, createCalls);
        Assert.False(db.Items.ContainsKey(searchKey));
        Assert.Equal(created, DatabaseAssertions.Single(db.Items));
        Assert.Equal(new[] { 1 }, db.InsertTriggerCounts);

        var duplicate = DatabaseAssertions.Throws<PrimaryKeyViolationException>(() => db.Items.Merge(searchKey, Create, UnexpectedUpdate));
        Assert.Equal(created.Key, Assert.IsType<ItemKey>(duplicate.Key));
        Assert.Equal(2, createCalls);
        Assert.False(db.Items.ContainsKey(searchKey));
        Assert.Equal(created, DatabaseAssertions.Single(db.Items));
        Assert.Equal(new[] { 1 }, db.InsertTriggerCounts);
        transaction?.Commit();

        ItemRecord Create(ItemKey key) {
            Assert.Equal(searchKey, key);
            createCalls++;
            return created with { Value = created.Value * createCalls };
        }

        static ItemRecord UnexpectedUpdate(ItemRecord _) => throw new InvalidOperationException("The search key does not exist.");
    }

    [Fact]
    public void Merge_ExistingKey_UpdatesWithUpdatedResult() {
        using var db = CreateDatabase();
        var key = new ItemKey(1);
        using(var tx = db.BeginTransaction()) {
            db.Items.Insert(new(key, 10, "initial"));
            tx.Commit();
        }

        MergeResult result;
        using(var tx = db.BeginTransaction()) {
            result = db.Items.Merge(key,
                static k => new(k, 0, "fallback"),
                static cur => cur with { Value = cur.Value + 5, Name = "merged" });
            tx.Commit();
        }

        Assert.Equal(MergeResult.Updated, result);
        Assert.Equal(15, db.Items[key].Value);
        Assert.Equal("merged", db.Items[key].Name);
    }

    [Fact]
    public void Contains_UsesFullRowAndDelete_UsesKey() {
        using var db = CreateDatabase();
        var key = new ItemKey(1);
        var exact = new ItemRecord(key, 10, "alpha");
        var different = new ItemRecord(key, 99, "beta");
        db.Items.Insert(exact);

        Assert.True(db.Items.ContainsKey(key));
        Assert.True(db.Items.Contains(exact));
        Assert.False(db.Items.Contains(different));
        Assert.True(db.Items.Delete(different.Key));
        Assert.False(db.Items.ContainsKey(key));
        DatabaseAssertions.Empty(db.Items);
    }

    private readonly record struct InputPayload(int MatchId, int NewVal, string Label);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MergeRange_NotifiesOncePerActionAndRollsBackTogether(bool legacyTransaction) {
        using var db = CreateDatabase(captureInserts: true);
        using var transaction = legacyTransaction ? db.BeginTransaction() : null;
        var original = new[] { new ItemRecord(new(1), 10, "first"), new ItemRecord(new(2), 20, "second") };
        db.Items.InsertRange(original);
        db.InsertTriggerCounts.Clear();
        var updates = 0;
        IReadOnlyList<ItemRecord>? oldRows = null;
        IReadOnlyList<ItemRecord>? updatedRows = null;
        IReadOnlyList<ItemRecord>? insertedRows = null;
        db.ObserveUpdated = changes => {
            updates++;
            Assert.Equal(new[] { 10, 20 }, changes.Deleted.Select(row => row.Value).Order());
            Assert.Equal(new[] { 11, 21 }, changes.Inserted.Select(row => row.Value).Order());
            Assert.Equal(new[] { 11, 21, 30, 40 }, db.Items.Select(row => row.Value).Order());
            oldRows = changes.Deleted;
            updatedRows = changes.Inserted;
        };
        db.ObserveInserted = rows => {
            Assert.Throws<ObjectDisposedException>(() => oldRows!.GetEnumerator().MoveNext());
            Assert.Throws<ObjectDisposedException>(() => updatedRows!.GetEnumerator().MoveNext());
            Assert.Equal(new[] { 30, 40 }, rows.Select(row => row.Value).Order());
            Assert.Equal(new[] { 30, 40 }, rows.Select(row => row.Value).Order());
            insertedRows = rows;
        };
        db.ObserveDeleted = _ => throw new InvalidOperationException("MERGE must not notify DELETE.");
        var counts = db.Items.MergeRange(new[] { 1, 2, 3, 4 }, row => row.Key.Id, id => id,
            (id, _) => new ItemRecord(new(id), id * 10, "new"),
            (row, id) => row with { Key = new(3 - id), Value = row.Value + 1 });
        Assert.Equal((2L, 2L, 2L), counts);
        Assert.Equal(1, updates);
        Assert.Equal(new[] { 2 }, db.InsertTriggerCounts);
        Assert.Throws<ObjectDisposedException>(() => oldRows!.GetEnumerator().MoveNext());
        Assert.Throws<ObjectDisposedException>(() => insertedRows!.GetEnumerator().MoveNext());

        db.ObserveUpdated = _ => updates++;
        db.ObserveInserted = _ => throw new ApplicationException("reject insert");
        DatabaseAssertions.Throws<ApplicationException>(() => db.Items.MergeRange(new[] { 1, 5 }, row => row.Key.Id, id => id,
            (id, _) => new ItemRecord(new(id), 50, "new"), (row, _) => row with { Value = -1 }));
        Assert.Equal(2, updates);
        Assert.Equal(new[] { 11, 21, 30, 40 }, db.Items.Select(row => row.Value).Order());
        transaction?.Commit();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MergeRange_SpillsEachTransitionSetAndRollsBackBothActions(bool legacyTransaction) {
        const int count = 144;
        var root = Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT") ?? Path.GetTempPath();
        var directory = Path.Combine(root, "merge-transition-" + Guid.NewGuid().ToString("N"));
        var work = Path.Combine(directory, "work");
        var budget = new ResourceBudget(48 << 20, 96 << 20);
        var options = DatabaseContainerOptions.OnStorage(directory) with {
            RecordSerialization = DatabaseRecordSerialization.RecordGraphV1,
            PreparedTransactionWal = true,
            IndexSize = 128, PageSize = 1 << 16, MemorySize = 1 << 20, SegmentSize = 1 << 22,
            ManagedMemoryLimitBytes = budget.MemoryLimitBytes, TemporaryStorageLimitBytes = budget.TemporaryStorageLimitBytes,
            TransactionMemoryLimit = 1 << 20, TemporaryDirectory = work, ParentBudget = budget
        };
        try {
            using var db = new TestDatabase(options, captureInserts: true);
            var previous = MakeRows(1, 16 << 10, 'a');
            var updated = MakeRows(1, 17 << 10, 'b');
            var added = MakeRows(count + 1, 18 << 10, 'c');
            foreach (var batch in previous.Chunk(24)) { db.Items.InsertRange(batch); }
            db.InsertTriggerCounts.Clear();
            using var transaction = legacyTransaction ? db.BeginTransaction() : null;
            var input = updated.Concat(added).Reverse().ToArray();
            var previousLength = SpillLength(previous);
            var updatedLength = SpillLength(updated);
            var addedLength = SpillLength(added);
            var insertPlanLength = added.Sum(row =>
                (long)global::Seamless.Execution.Codecs.RecordGraphSerializer<(ItemKey NewKey, ItemRecord NewRecord)>.GetEncodedLength((row.Key, row)) + sizeof(int));
            var updatePlanLength = updated.Skip(1).Sum(row =>
                (long)global::Seamless.Execution.Codecs.RecordGraphSerializer<(ItemKey OldKey, ItemKey NewKey, ItemRecord NewRecord)>.GetEncodedLength((row.Key, row.Key, row)) + sizeof(int));
            var updates = 0;
            var reject = new InvalidOperationException("reject the insert trigger");
            IReadOnlyList<ItemRecord>? deletedRows = null;
            IReadOnlyList<ItemRecord>? updatedRows = null;
            IReadOnlyList<ItemRecord>? insertedRows = null;
            string? previousFile = null;
            string? updatedFile = null;
            string? addedFile = null;
            ResourceReservation? pressure = null;
            db.ObserveUpdated = changes => {
                updates++;
                deletedRows = changes.Deleted;
                updatedRows = changes.Inserted;
                previousFile = FindSpill(previousLength);
                updatedFile = FindSpill(updatedLength);
                Assert.Equal(Path.GetDirectoryName(previousFile), Path.GetDirectoryName(updatedFile));
                Assert.Equal(previous, deletedRows.OrderBy(row => row.Key.Id).ToArray());
                Assert.Equal(updated, updatedRows.OrderBy(row => row.Key.Id).ToArray());
                Assert.Equal(previous, deletedRows.OrderBy(row => row.Key.Id).ToArray());
                Assert.Equal(updated, updatedRows.OrderBy(row => row.Key.Id).ToArray());
            };
            db.ObserveInserted = rows => {
                insertedRows = rows;
                Assert.Throws<ObjectDisposedException>(() => deletedRows!.GetEnumerator().MoveNext());
                Assert.Throws<ObjectDisposedException>(() => updatedRows!.GetEnumerator().MoveNext());
                Assert.False(File.Exists(previousFile));
                Assert.False(File.Exists(updatedFile));
                addedFile = FindSpill(addedLength);
                Assert.Equal(Path.GetDirectoryName(previousFile), Path.GetDirectoryName(addedFile));
                Assert.Equal(added, rows.OrderBy(row => row.Key.Id).ToArray());
                Assert.Equal(added, rows.OrderBy(row => row.Key.Id).ToArray());
                pressure!.Dispose();
                if (db.InsertTriggerCounts.Count == 1) { throw reject; }
            };
            db.ObserveDeleted = _ => throw new InvalidOperationException("MERGE must not notify DELETE.");

            var failure = DatabaseAssertions.Exception(() => Merge());
            Assert.True(ReferenceEquals(reject, failure), failure?.ToString());
            Assert.Equal(1, updates);
            Assert.Equal(new[] { count }, db.InsertTriggerCounts);
            Assert.Throws<ObjectDisposedException>(() => insertedRows!.GetEnumerator().MoveNext());
            Assert.False(File.Exists(addedFile));
            Assert.Equal(previous, db.Items.OrderBy(row => row.Key.Id).ToArray());

            Assert.Equal(((long)count, (long)count, (long)count), Merge());
            Assert.Equal(2, updates);
            Assert.Equal(new[] { count, count }, db.InsertTriggerCounts);
            Assert.Throws<ObjectDisposedException>(() => insertedRows!.GetEnumerator().MoveNext());
            Assert.False(File.Exists(addedFile));
            transaction?.Commit();
            transaction?.Dispose();
            Assert.Empty(WorkFiles(work));
            Assert.Equal(updated.Concat(added).ToArray(), db.Items.OrderBy(row => row.Key.Id).ToArray());

            (long Updated, long Changed, long Added) Merge() {
                using var reservation = budget.ReserveMemory(budget.AvailableMemoryBytes - (4 << 20));
                pressure = reservation;
                var firstUpdate = true;
                return db.Items.MergeRange(input, row => row.Key, row => row.Key,
                    static (_, row) => row, (_, row) => {
                        if (firstUpdate) {
                            // 入力は追加行が先なので、変更反映やトリガー通知より前に挿入計画の退避を検出できる。
                            FindSpill(insertPlanLength);
                            firstUpdate = false;
                        }
                        if (row.Key.Id == 1) { FindSpill(updatePlanLength); }
                        return row;
                    });
            }

            string FindSpill(long length) => Assert.Single(WorkFiles(work), file => new FileInfo(file).Length == length);
        } finally {
            if (Directory.Exists(directory)) { Directory.Delete(directory, true); }
        }

        static ItemRecord[] MakeRows(int start, int payloadLength, char payload) =>
            global::System.Linq.Enumerable.Range(start, count).Select(id =>
                new ItemRecord(new(id), id, new string(payload, payloadLength))).ToArray();

        static long SpillLength(ItemRecord[] rows) => rows.Sum(row =>
            (long)global::Seamless.Execution.Codecs.RecordGraphSerializer<ItemRecord>.GetEncodedLength(row) + sizeof(int));
    }

    [Fact]
    public void MergeRange_BasicAddAndUpdate_ReturnsExpectedCounts() {
        using var db = CreateDatabase();
        var key1 = new ItemKey(1);
        using (var tx = db.BeginTransaction()) {
            db.Items.Insert(new(key1, 10, "item1"));
            tx.Commit();
        }

        var inputs = new[] {
            new InputPayload(1, 15, "item1_mod"),
            new InputPayload(2, 20, "item2_new")
        };

        (long updated, long changed, long added) counts;
        using (var tx = db.BeginTransaction()) {
            counts = db.Items.MergeRange(
                inputs,
                static r => r.Key.Id,
                static i => i.MatchId,
                static (matchId, inp) => new(new ItemKey(matchId), inp.NewVal, inp.Label),
                static (cur, inp) => cur with { Value = inp.NewVal, Name = inp.Label });
            tx.Commit();
        }

        Assert.Equal((1L, 1L, 1L), counts);
        Assert.Equal(2, db.Items.Count);
        Assert.Equal(new ItemRecord(key1, 15, "item1_mod"), db.Items[key1]);
        Assert.Equal(new ItemRecord(new ItemKey(2), 20, "item2_new"), db.Items[new ItemKey(2)]);
    }

    [Fact]
    public void MergeRange_UnchangedUpdate_NotCountedAsChanged() {
        using var db = CreateDatabase();
        var key1 = new ItemKey(1);
        using (var tx = db.BeginTransaction()) {
            db.Items.Insert(new(key1, 10, "item1"));
            tx.Commit();
        }

        var inputs = new[] {
            new InputPayload(1, 10, "item1") // no changes
        };

        (long updated, long changed, long added) counts;
        using (var tx = db.BeginTransaction()) {
            counts = db.Items.MergeRange(
                inputs,
                static r => r.Key.Id,
                static i => i.MatchId,
                static (matchId, inp) => new(new ItemKey(matchId), inp.NewVal, inp.Label),
                static (cur, inp) => cur with { Value = inp.NewVal, Name = inp.Label });
            tx.Commit();
        }

        // Updated is 1, but Changed is 0
        Assert.Equal((1L, 0L, 0L), counts);
        Assert.Equal(new ItemRecord(key1, 10, "item1"), db.Items[key1]);
    }

    [Fact]
    public void MergeRange_DuplicateIdenticalInputs_DeduplicatedSuccessfully() {
        using var db = CreateDatabase();
        var key1 = new ItemKey(1);
        using (var tx = db.BeginTransaction()) {
            db.Items.Insert(new(key1, 10, "item1"));
            tx.Commit();
        }

        // 2 identical items for key 1
        var inputs = new[] {
            new InputPayload(1, 15, "item1_mod"),
            new InputPayload(1, 15, "item1_mod")
        };

        (long updated, long changed, long added) counts;
        using (var tx = db.BeginTransaction()) {
            counts = db.Items.MergeRange(
                inputs,
                static r => r.Key.Id,
                static i => i.MatchId,
                static (matchId, inp) => new(new ItemKey(matchId), inp.NewVal, inp.Label),
                static (cur, inp) => cur with { Value = inp.NewVal, Name = inp.Label });
            tx.Commit();
        }

        Assert.Equal((1L, 1L, 0L), counts);
        Assert.Equal(15, db.Items[key1].Value);
    }

    [Fact]
    public void MergeRange_DuplicateConflictingInputs_ThrowsInvalidOperationException() {
        using var db = CreateDatabase();
        var key1 = new ItemKey(1);
        using (var tx = db.BeginTransaction()) {
            db.Items.Insert(new(key1, 10, "item1"));
            tx.Commit();
        }

        // 2 conflicting items for matchId 1
        var inputs = new[] {
            new InputPayload(1, 15, "versionA"),
            new InputPayload(1, 20, "versionB")
        };

        using (var tx = db.BeginTransaction()) {
            DatabaseAssertions.Throws<InvalidOperationException>(() => {
                db.Items.MergeRange(
                    inputs,
                    static r => r.Key.Id,
                    static i => i.MatchId,
                    static (matchId, inp) => new(new ItemKey(matchId), inp.NewVal, inp.Label),
                    static (cur, inp) => cur with { Value = inp.NewVal, Name = inp.Label });
            });
        }
    }

    [Fact]
    public void MergeRange_CycleKeySwap_SucceedsAtomically() {
        using var db = CreateDatabase();
        var key1 = new ItemKey(1);
        var key2 = new ItemKey(2);
        using (var tx = db.BeginTransaction()) {
            db.Items.Insert(new(key1, 100, "first"));
            db.Items.Insert(new(key2, 200, "second"));
            tx.Commit();
        }

        // Swap primary keys: 1 -> 2, 2 -> 1
        var inputs = new[] {
            new InputPayload(1, 100, "swapped1to2"),
            new InputPayload(2, 200, "swapped2to1")
        };

        (long updated, long changed, long added) counts;
        using (var tx = db.BeginTransaction()) {
            counts = db.Items.MergeRange(
                inputs,
                static r => r.Key.Id,
                static i => i.MatchId,
                static (matchId, inp) => new(new ItemKey(matchId), inp.NewVal, inp.Label),
                static (cur, inp) => {
                    var newKey = cur.Key.Id == 1 ? new ItemKey(2) : new ItemKey(1);
                    return cur with { Key = newKey, Name = inp.Label };
                });
            tx.Commit();
        }

        Assert.Equal((2L, 2L, 0L), counts);
        Assert.Equal(2, db.Items.Count);
        // Key 1 now has record from original key 2
        Assert.Equal("swapped2to1", db.Items[key1].Name);
        Assert.Equal(200, db.Items[key1].Value);
        // Key 2 now has record from original key 1
        Assert.Equal("swapped1to2", db.Items[key2].Name);
        Assert.Equal(100, db.Items[key2].Value);
    }

    [Fact]
    public void MergeRange_CollisionOnAdd_ThrowsAndRollsBack() {
        using var db = CreateDatabase();
        var key1 = new ItemKey(1);
        using (var tx = db.BeginTransaction()) {
            db.Items.Insert(new(key1, 10, "item1"));
            tx.Commit();
        }

        // Input 2 attempts to create a record with key 1, colliding with existing untouched key 1
        var inputs = new[] {
            new InputPayload(2, 20, "item2_colliding")
        };

        using (var tx = db.BeginTransaction()) {
            DatabaseAssertions.Throws<InvalidOperationException>(() => {
                db.Items.MergeRange(
                    inputs,
                    static r => r.Key.Id,
                    static i => i.MatchId,
                    static (matchId, inp) => new(new ItemKey(1), inp.NewVal, inp.Label), // deliberate key collision
                    static (cur, inp) => cur);
            });
            // rollback without commit
        }

        // Verify state is untouched
        DatabaseAssertions.Single(db.Items);
        Assert.Equal(new ItemRecord(key1, 10, "item1"), db.Items[key1]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void MergeRange_SpilledDestinationKeysRejectCollisionsWithoutChangingRows(bool wrappedKey, bool collideWithExisting) {
        const int count = 768;
        var root = Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT") ?? Path.GetTempPath();
        var directory = Path.Combine(root, "merge-destination-keys-" + Guid.NewGuid().ToString("N"));
        var work = Path.Combine(directory, "work");
        var budget = new ResourceBudget(40 << 20, 96 << 20);
        var options = DatabaseContainerOptions.OnStorage(directory) with {
            RecordSerialization = DatabaseRecordSerialization.RecordGraphV1,
            PreparedTransactionWal = true,
            IndexSize = 128, PageSize = 1 << 16, MemorySize = 1 << 20, SegmentSize = 1 << 22,
            ManagedMemoryLimitBytes = budget.MemoryLimitBytes, TemporaryStorageLimitBytes = budget.TemporaryStorageLimitBytes,
            TransactionMemoryLimit = 1 << 20, TemporaryDirectory = work, ParentBudget = budget
        };
        try {
            if (wrappedKey) { Verify(static row => row.Key); }
            else { Verify(static row => row.Key.Id); }
        } finally {
            if (Directory.Exists(directory)) { Directory.Delete(directory, true); }
        }

        void Verify<TKey>(Func<ItemRecord, TKey> keySelector) where TKey : struct {
            using var db = new MergeKeyDatabase<TKey>(options, keySelector);
            var table = db.Items;
            var before = global::System.Linq.Enumerable.Range(1, count)
                .Select(id => new ItemRecord(new(id), id, "seed")).ToArray();
            foreach (var batch in before.Chunk(128)) { table.InsertRange(batch); }

            using (var transaction = db.BeginTransaction()) {
                var input = collideWithExisting ? new[] { 1, count + 1 } : new[] { count + 1, count + 2 };
                var destination = collideWithExisting ? 2 : count + 1;
                var storageBefore = budget.TemporaryStorageBytes;
                using (var pressure = budget.ReserveMemory(budget.AvailableMemoryBytes - (128 << 10))) {
                    var writtenBefore = budget.TemporaryWrittenBytes;
                    var error = DatabaseAssertions.Throws<InvalidOperationException>(() => {
                        table.MergeRange(input, static row => row.Key.Id, static id => id,
                            (id, _) => new ItemRecord(new(destination), id, "inserted"),
                            static (row, _) => row with { Value = -1 });
                    });
                    Assert.Contains("Destination key conflict during MergeRange", error.Message, StringComparison.Ordinal);
                    // 2件の変更計画だけでは既存キー全件分の書き込み量に達しない。
                    Assert.True(budget.TemporaryWrittenBytes - writtenBefore >= (count - 1L) * sizeof(int));
                    Assert.Equal(storageBefore, budget.TemporaryStorageBytes);
                }
                Assert.Equal(before, table.OrderBy(row => row.Key.Id).ToArray());
                transaction.Commit();
            }

            Assert.Equal(before, table.OrderBy(row => row.Key.Id).ToArray());
            Assert.Empty(WorkFiles(work));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MergeRange_SpilledLookupsValidateInputsBeforeCallbacksInFirstSeenOrder(bool conflictingDuplicate) {
        const int existingCount = 512;
        const int addedCount = 128;
        var root = Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT") ?? Path.GetTempPath();
        var directory = Path.Combine(root, "merge-match-lookups-" + Guid.NewGuid().ToString("N"));
        var work = Path.Combine(directory, "work");
        var budget = new ResourceBudget(40 << 20, 96 << 20);
        var options = DatabaseContainerOptions.OnStorage(directory) with {
            RecordSerialization = DatabaseRecordSerialization.RecordGraphV1,
            PreparedTransactionWal = true,
            IndexSize = 128, PageSize = 1 << 16, MemorySize = 1 << 20, SegmentSize = 1 << 22,
            ManagedMemoryLimitBytes = budget.MemoryLimitBytes, TemporaryStorageLimitBytes = budget.TemporaryStorageLimitBytes,
            TransactionMemoryLimit = 1 << 20, TemporaryDirectory = work, ParentBudget = budget
        };
        var before = global::System.Linq.Enumerable.Range(1, existingCount).Select(key => new MergeLookupRow(key, key)).ToArray();
        var input = global::System.Linq.Enumerable.Range(1, existingCount + addedCount)
            .OrderBy(key => key % 2).ThenByDescending(key => key).Select(key => new MergeLookupRow(key, -key)).ToArray();
        // 各照合行は DiskLookup の値用ヘッダーと、主キーを含む行の符号化結果を持つ。
        var outerValuesLength = before.Sum(row => 12L +
            global::Seamless.Execution.Codecs.RecordGraphSerializer<(int Key, MergeLookupRow Row)>.GetEncodedLength((row.Key, row)));
        var callbacks = new List<MergeLookupRow>();
        var inputComplete = false;

        try {
            using var db = new MergeLookupDatabase(options);
            var table = db.Items;
            foreach (var batch in before.Chunk(128)) { table.InsertRange(batch); }
            using (var transaction = db.BeginTransaction()) {
                using (var pressure = budget.ReserveMemory(budget.AvailableMemoryBytes - (256 << 10))) {
                    if (conflictingDuplicate) {
                        var error = DatabaseAssertions.Throws<InvalidOperationException>(() => { RunMerge(); });
                        Assert.Contains("different input records", error.Message, StringComparison.Ordinal);
                        Assert.Empty(callbacks);
                    } else {
                        Assert.Equal(((long)existingCount, (long)existingCount, (long)addedCount), RunMerge());
                        Assert.Equal(input, callbacks.ToArray());
                    }

                    (long Updated, long Changed, long Added) RunMerge() => table.MergeRange(ReadInput(),
                        static row => row.Key, static row => row.Key, (_, row) => RecordCallback(row), (_, row) => RecordCallback(row));

                    MergeLookupRow RecordCallback(MergeLookupRow row) {
                        Assert.True(inputComplete);
                        if (callbacks.Count == 0) { pressure.Dispose(); }
                        callbacks.Add(row);
                        return row;
                    }
                }
                transaction.Commit();
            }
            Assert.Equal(conflictingDuplicate ? before : input.OrderBy(row => row.Key).ToArray(), table.OrderBy(row => row.Key).ToArray());
            Assert.Empty(WorkFiles(work));
        } finally {
            if (Directory.Exists(directory)) { Directory.Delete(directory, true); }
        }

        IEnumerable<MergeLookupRow> ReadInput() {
            Assert.Contains(WorkFiles(work), file => new FileInfo(file).Length == outerValuesLength);
            var writtenBeforeInputs = budget.TemporaryWrittenBytes;
            foreach (var row in input) { yield return row; }
            // 入力列挙中は反映計画もコールバックもまだ動かない。
            Assert.True(budget.TemporaryWrittenBytes - writtenBeforeInputs >= input.LongLength * sizeof(int));
            yield return conflictingDuplicate ? input[0] with { Value = 0 } : input[0];
            inputComplete = true;
        }
    }
}

[global::MemoryPack.MemoryPackable]
internal readonly partial record struct FullRowInsertRecord(int Id, int Value, string Name);
