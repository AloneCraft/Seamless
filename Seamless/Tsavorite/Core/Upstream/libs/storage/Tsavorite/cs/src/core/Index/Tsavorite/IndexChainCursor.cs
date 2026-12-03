using System;
using System.Runtime.InteropServices;
using System.Threading;
using static Tsavorite.core.LogAddress;

namespace Tsavorite.core
{
    public partial class TsavoriteKV<TStoreFunctions, TAllocator>
    {
        private readonly object indexEnumerationGate = new();
        private int indexEnumerationCount;
        private bool indexGrowthInProgress;
        private long indexedSnapshotEnd;

        /// <summary>Whether an indexed snapshot still needs the current log prefix.</summary>
        public bool IndexedSnapshotActive => Volatile.Read(ref indexedSnapshotEnd) != 0;

        /// <summary>Protect the current prefix while a quiesced SpanByte writer hands off to a snapshot reader.</summary>
        public IndexedSnapshotLease PinIndexedSnapshot()
        {
            if (typeof(TAllocator) != typeof(SpanByteAllocator<TStoreFunctions>) || UseReadCache)
                throw new NotSupportedException("Indexed snapshots require a SpanByte store without read cache.");
            var end = Log.TailAddress;
            if (Interlocked.CompareExchange(ref indexedSnapshotEnd, end, 0) != 0)
                throw new InvalidOperationException("An indexed snapshot is already active.");
            try
            {
                Log.ShiftReadOnlyAddress(end, wait: false);
                return new IndexedSnapshotLease(this, end);
            }
            catch
            {
                Volatile.Write(ref indexedSnapshotEnd, 0);
                throw;
            }
        }

        /// <summary>Owns the protection for records before its exclusive end address.</summary>
        public sealed class IndexedSnapshotLease : IDisposable
        {
            private TsavoriteKV<TStoreFunctions, TAllocator> owner;
            /// <summary>Exclusive end of the snapshot log prefix.</summary>
            public long EndAddress { get; }

            internal IndexedSnapshotLease(TsavoriteKV<TStoreFunctions, TAllocator> owner, long end)
            {
                this.owner = owner;
                EndAddress = end;
            }

            /// <summary>Release protection for superseded records.</summary>
            public void Dispose()
            {
                var store = Interlocked.Exchange(ref owner, null);
                if (store is not null)
                    Volatile.Write(ref store.indexedSnapshotEnd, 0);
            }
        }

        /// <summary>Open a reader for individual main-log records reached from the SpanByte index.</summary>
        public SpanByteScanIterator<TStoreFunctions, TAllocator> OpenIndexedRecordReader() => OpenIndexedRecordReader(null, 0);

        /// <summary>Open an indexed reader with a stable lane in its scan's page timeline.</summary>
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public SpanByteScanIterator<TStoreFunctions, TAllocator> OpenIndexedRecordReader(IndexedScanPageTimeline timeline, int lane)
        {
            if (typeof(TAllocator) != typeof(SpanByteAllocator<TStoreFunctions>) || UseReadCache)
                throw new NotSupportedException("Indexed record reads require a SpanByte store without read cache.");

            ArgumentOutOfRangeException.ThrowIfNegative(lane);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(lane, 2);
            var reader = new SpanByteScanIterator<TStoreFunctions, TAllocator>(this, hlogBase, hlogBase.BeginAddress, long.MaxValue, epoch,
                DiskScanBufferingMode.SinglePageBuffering, includeClosedRecords: true, logger: logger);
            try
            {
                if (timeline is not null)
                    reader.AttachIndexedTimeline(timeline, lane);
                return reader;
            }
            catch
            {
                reader.Dispose();
                throw;
            }
        }

        /// <summary>Enumerate the heads of the hash chains in a stable index generation.</summary>
        public IndexChainCursor OpenIndexChainCursor(long startBucket = 0, long endBucket = long.MaxValue)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(startBucket);
            ArgumentOutOfRangeException.ThrowIfLessThan(endBucket, startBucket);
            lock (indexEnumerationGate)
            {
                if (indexGrowthInProgress)
                    throw new InvalidOperationException("Cannot open an index cursor while the index is growing.");

                var cursor = new IndexChainCursor(this, resizeInfo.version, startBucket, endBucket);
                ++indexEnumerationCount;
                return cursor;
            }
        }

        /// <summary>Walks index slots in bucket order, including overflow buckets.</summary>
        public sealed class IndexChainCursor : IDisposable
        {
            private TsavoriteKV<TStoreFunctions, TAllocator> store;
            private readonly int version;
            private readonly long endBucket;
            private long bucket;
            private long overflow;
            private int slot;

            internal IndexChainCursor(TsavoriteKV<TStoreFunctions, TAllocator> store, int version, long startBucket, long endBucket)
            {
                this.store = store;
                this.version = version;
                bucket = startBucket;
                this.endBucket = Math.Min(endBucket, store.state[version].size);
            }

            /// <summary>Return the next populated index slot and the bucket that owns it.</summary>
            public bool MoveNext(out long bucketIndex, out ushort tag, out long address)
                => MoveNext(out bucketIndex, out tag, out address, null);

            /// <summary>Return the next populated slot, observing overflow bucket visits when a sampler is supplied.</summary>
            public unsafe bool MoveNext(out long bucketIndex, out ushort tag, out long address, IndexOverflowNumaSampler sampler)
            {
                var owner = store ?? throw new ObjectDisposedException(nameof(IndexChainCursor));
                var table = owner.state[version];
                while (bucket < endBucket)
                {
                    var current = overflow == 0
                        ? table.tableAligned + bucket
                        : (HashBucket*)owner.overflowBucketsAllocator.GetPhysicalAddress(overflow);
                    if (overflow != 0 && slot == 0)
                        sampler?.Observe((nuint)current);
                    while (slot < Constants.kOverflowBucketIndex)
                    {
                        var entry = new HashBucketEntry { word = Volatile.Read(ref current->bucket_entries[slot++]) };
                        if (entry.Tentative || entry.Address <= kTempInvalidAddress)
                            continue;

                        bucketIndex = bucket;
                        tag = entry.Tag;
                        address = entry.Address;
                        return true;
                    }

                    overflow = Volatile.Read(ref current->bucket_entries[Constants.kOverflowBucketIndex]) & kAddressBitMask;
                    slot = 0;
                    if (overflow == 0)
                        ++bucket;
                }

                bucketIndex = 0;
                tag = 0;
                address = 0;
                return false;
            }

            /// <summary>Read one possible successor in the current bucket without advancing the cursor.</summary>
            public unsafe bool TryPeekNextInBucket(out long address)
            {
                var owner = store ?? throw new ObjectDisposedException(nameof(IndexChainCursor));
                if (bucket >= endBucket)
                {
                    address = 0;
                    return false;
                }

                var block = overflow;
                var index = slot;
                var table = owner.state[version];
                do
                {
                    var current = block == 0
                        ? table.tableAligned + bucket
                        : (HashBucket*)owner.overflowBucketsAllocator.GetPhysicalAddress(block);
                    while (index < Constants.kOverflowBucketIndex)
                    {
                        var entry = new HashBucketEntry { word = Volatile.Read(ref current->bucket_entries[index++]) };
                        if (!entry.Tentative && entry.Address > kTempInvalidAddress)
                        {
                            address = entry.Address;
                            return true;
                        }
                    }
                    block = Volatile.Read(ref current->bucket_entries[Constants.kOverflowBucketIndex]) & kAddressBitMask;
                    index = 0;
                } while (block != 0);

                address = 0;
                return false;
            }

            /// <summary>Check ownership of a chain record, including chains shared by two buckets after a split.</summary>
            public bool Owns<TKey>(long bucketIndex, ushort tag, TKey key) where TKey : IKey, allows ref struct
            {
                var owner = store ?? throw new ObjectDisposedException(nameof(IndexChainCursor));
                var hash = owner.storeFunctions.GetKeyHashCode64(key);
                return (hash & owner.state[version].size_mask) == bucketIndex && HashBucketEntry.GetTag(hash) == tag;
            }

            /// <summary>Confirm a live record directly at its hash slot's head while the index generation is retained.</summary>
            public bool TryGetHeadRecord(ITsavoriteScanIterator record, out RecordMetadata metadata)
            {
                var owner = store ?? throw new ObjectDisposedException(nameof(IndexChainCursor));
                metadata = default;
                if (record is not SpanByteScanIterator<TStoreFunctions, TAllocator> scan || !scan.IsFrom(owner)
                    || scan.Info.Invalid || scan.Info.Tombstone || scan.DataHeader.HasExpiration)
                    return false;

                var entry = new HashEntryInfo(owner.storeFunctions.GetKeyHashCode64(record));
                if (!owner.FindTag(ref entry) || entry.IsReadCache || entry.Address != record.CurrentAddress)
                    return false;

                metadata = new RecordMetadata(entry.Address);
                return true;
            }

            /// <summary>Sample at most 64 pages of the primary index while its generation is retained.
            /// Each sampled page yields its Windows NUMA node, or -1 when the page has no valid observation.</summary>
            public unsafe bool TrySamplePrimaryNuma(Span<int> nodes, out int sampled, out long totalPages)
            {
                if (nodes.Length is < 1 or > 64)
                    throw new ArgumentOutOfRangeException(nameof(nodes));
                var owner = store ?? throw new ObjectDisposedException(nameof(IndexChainCursor));
                sampled = 0;
                totalPages = 0;
                if (!IndexNumaProbe.CanSample())
                    return false;

                lock (owner.indexEnumerationGate)
                {
                    ObjectDisposedException.ThrowIf(!ReferenceEquals(store, owner), this);
                    var table = owner.state[version];
                    var address = (nuint)table.tableAligned;
                    var pageBytes = (nuint)Environment.SystemPageSize;
                    var offset = address % pageBytes;
                    var bytes = checked((nuint)table.size * (nuint)sizeof(HashBucket));
                    var pages = checked((long)((offset + bytes - 1) / pageBytes) + 1);
                    var count = (int)Math.Min(pages, nodes.Length);
                    var entries = stackalloc IndexNumaProbe.WorkingSetEntry[count];
                    for (var i = 0; i < count; ++i)
                    {
                        // The first probe is inside the allocation even for an unaligned bucket table.
                        var page = count == 1 ? 0 : i * (pages - 1) / (count - 1);
                        var probe = page == 0 ? address : checked(address - offset + (nuint)page * pageBytes);
                        entries[i] = new IndexNumaProbe.WorkingSetEntry { Address = probe, Flags = 0 };
                    }
                    if (!IndexNumaProbe.K32QueryWorkingSetEx(IndexNumaProbe.GetCurrentProcess(), entries,
                        (uint)(count * sizeof(IndexNumaProbe.WorkingSetEntry))))
                        return false;
                    for (var i = 0; i < count; ++i)
                    {
                        nodes[i] = IndexNumaProbe.Decode(entries[i].Flags);
                    }
                    sampled = count;
                    totalPages = pages;
                    return true;
                }
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                var owner = Interlocked.Exchange(ref store, null);
                if (owner is null)
                    return;

                lock (owner.indexEnumerationGate)
                    --owner.indexEnumerationCount;
            }
        }

    }

    /// <summary>Count at most 64 overflow-bucket visits across cursors in the same scan.</summary>
    public sealed class IndexOverflowNumaSampler
    {
        private readonly int[] counts = new int[65];
        private int remaining = 64;

        internal void Observe(nuint address)
        {
            if (Volatile.Read(ref remaining) <= 0 || Interlocked.Decrement(ref remaining) < 0)
                return;
            Interlocked.Increment(ref counts[IndexNumaProbe.Sample(address) + 1]);
        }

        /// <summary>Copy the counts for node IDs 0 through 63 after the cursors finish.
        /// Return the number of visits with no NUMA node observation.</summary>
        public int CopyNodeCounts(Span<int> nodes)
        {
            if (nodes.Length != 64)
                throw new ArgumentOutOfRangeException(nameof(nodes));
            counts.AsSpan(1).CopyTo(nodes);
            return counts[0];
        }
    }

    internal static class IndexNumaProbe
    {
        internal static bool CanSample() => OperatingSystem.IsWindows() && Environment.Is64BitProcess &&
            GetNumaHighestNodeNumber(out var highestNode) && highestNode <= 63;

        internal static int Decode(nuint flags) => (flags & 0x80000001u) == 1 ? (int)((flags >> 16) & 63u) : -1;

        internal static unsafe int Sample(nuint address)
        {
            if (!CanSample())
                return -1;
            var entry = new WorkingSetEntry { Address = address, Flags = 0 };
            return K32QueryWorkingSetEx(GetCurrentProcess(), &entry, (uint)sizeof(WorkingSetEntry)) ? Decode(entry.Flags) : -1;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct WorkingSetEntry { public nuint Address; public nuint Flags; }

        [DllImport("kernel32.dll")]
        internal static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetNumaHighestNodeNumber(out uint highestNode);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern unsafe bool K32QueryWorkingSetEx(IntPtr process, WorkingSetEntry* entries, uint bytes);
    }
}
