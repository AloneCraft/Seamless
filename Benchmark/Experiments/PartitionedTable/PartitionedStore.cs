using System.Numerics;
using System.Runtime.InteropServices;
using Seamless.Collections.Iteration;
namespace PartitionedTable;

internal sealed record StoreSettings{
    /// <summary>省略するとメモリだけの表になる。</summary>
    public string? Directory{get;init;}
    public int Partitions{get;init;}=64;
    /// <summary>保存済みの欄をメモリに残す量。キーと索引は常にメモリに置くので含めない。</summary>
    public long ColumnCacheBytes{get;init;}=1L<<30;
}
internal readonly record struct SaveResult(long Lsn,long WrittenBytes,TimeSpan Pause,TimeSpan Total,int MovedRows);
/// <summary>
/// 表1つ分の保存先。行は上書きせず、有効な版の範囲を持つ。保存は、書き終えたまとまりを新しいファイルへ書き、一覧を差し替えて確定する。
/// </summary>
internal sealed class PartitionedStore<TKey,TRow,TLayout>:IDisposable where TKey:unmanaged,IEquatable<TKey> where TLayout:struct,IRowLayout<TKey,TRow>{
    private readonly Partition<TKey,TRow,TLayout>[] partitions;
    private readonly int shift;
    private readonly string? directory;
    private readonly ColumnCache cache;
    private readonly FileStream? lease;
    private readonly Guid owner;
    private readonly Lock maintenance=new(),readersGate=new();
    private readonly SortedDictionary<long,int> readers=[];
    /// <summary>反映中は共有、保存の境目を切る一瞬だけ占有する。</summary>
    private readonly ReaderWriterLockSlim cut=new();
    private HashSet<DataFile> files=[];
    private long version,lsn,floor,previousPublished,savedVersion=-1,savedLsn=-1,nextFile=1;
    private Exception? fault;
    internal long RecoveredVersion{get;}
    internal long RecoveredLsn{get;}
    internal long Count{get{long total=0;foreach(var partition in this.partitions){total+=partition.LiveKeys;}return total;}}
    internal int PartitionCount=>this.partitions.Length;
    internal long CachedColumnBytes=>this.cache.Bytes;
    internal long IndexBytes=>this.partitions.Sum(static partition=>partition.IndexBytes);
    internal int ChunkCount=>this.partitions.Sum(static partition=>partition.Chunks.Length);
    internal long FileBytes{get{lock(this.maintenance){return this.files.Sum(static file=>file.Length);}}}
    internal PartitionedStore(StoreSettings settings){
        if(!BitOperations.IsPow2(settings.Partitions)||settings.Partitions is <2 or >4096){throw new ArgumentOutOfRangeException(nameof(settings),"Partitions must be a power of two from 2 to 4096.");}
        this.cache=new(settings.ColumnCacheBytes);this.directory=settings.Directory;this.owner=Guid.NewGuid();var count=settings.Partitions;Manifest? manifest=null;
        try{
            if(this.directory is{} path){
                System.IO.Directory.CreateDirectory(path);this.lease=new(Path.Combine(path,"table.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
                manifest=ManifestFile.Read(path);
                if(manifest is not null){
                    if(manifest.Layout!=Identity){throw new InvalidDataException("The saved row layout differs from the requested layout.");}
                    this.owner=manifest.Owner;count=manifest.Partitions;this.nextFile=manifest.NextFile;
                    foreach(var chunk in manifest.Chunks){this.files.Add(chunk.Stored.File);if(chunk.Stored.Dead is{} dead){this.files.Add(dead.File);}}
                    this.RemoveUnlisted(path);
                }else{
                    // 一覧がないのにデータファイルがあるときは、一覧を失った保存先かもしれないので消さずに止める。
                    if(System.IO.Directory.EnumerateFiles(path,"data-*.seg").Any()){throw new InvalidDataException("Data files exist without a table manifest.");}
                    ManifestFile.Write(path,new(this.owner,Identity,count,0,0,this.nextFile,[]));this.savedVersion=this.savedLsn=0;
                }
            }
            this.shift=64-BitOperations.Log2((uint)count);this.partitions=new Partition<TKey,TRow,TLayout>[count];for(var index=0;index<count;index++){this.partitions[index]=new(index);}
            if(manifest is not null){
                var groups=manifest.Chunks.GroupBy(static chunk=>chunk.Partition).ToArray();
                Parallel.ForEach(groups,group=>{
                    var partition=this.partitions[group.Key];partition.Expect(group.Sum(static chunk=>chunk.Rows-(chunk.Stored.Dead?.Count??0)));
                    foreach(var chunk in group){partition.Restore(chunk.Stored,chunk.Rows,this.cache,this.shift);}
                });
                this.RecoveredVersion=this.version=this.floor=this.previousPublished=this.savedVersion=manifest.Version;this.RecoveredLsn=this.lsn=this.savedLsn=manifest.Lsn;
            }
        }catch(Exception error){
            this.CloseFiles();if(error is AggregateException{InnerException:{} inner}){System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(inner).Throw();}throw;
        }
    }
    private static string Identity=>TLayout.Identity+"|"+typeof(TKey).FullName+"|"+string.Join(',',TLayout.Widths.ToArray());
    private void RemoveUnlisted(string path){
        var listed=this.files.Select(static file=>file.Name).ToHashSet(StringComparer.Ordinal);
        foreach(var file in System.IO.Directory.EnumerateFiles(path,"data-*.seg")){if(!listed.Contains(Path.GetFileName(file))){File.Delete(file);}}
        File.Delete(Path.Combine(path,ManifestFile.Name+".new"));
    }
    private Partition<TKey,TRow,TLayout> Of(ulong hash)=>this.partitions[hash>>this.shift];
    /// <summary>一つの確定の変更をまとめて反映する。版は公開順に渡され、読み手には公開後の版だけが見える。</summary>
    internal void Install(long version,long lsn,ReadOnlySpan<Mutation<TKey>> mutations){
        this.cut.EnterReadLock();
        try{
            foreach(ref readonly var mutation in mutations){var key=mutation.Key;var hash=KeyBytes.Hash(in key);this.Of(hash).Append(key,hash,mutation.Row,mutation.Deleted,version);}
            Raise(ref this.version,version);Raise(ref this.lsn,lsn);
        }finally{this.cut.ExitReadLock();}
    }
    private static void Raise(ref long target,long value){var current=Volatile.Read(ref target);while(value>current){var seen=Interlocked.CompareExchange(ref target,value,current);if(seen==current){return;}current=seen;}}
    /// <summary>この版を読む間、必要な古い行を残させる。すでに捨てた版なら false。</summary>
    internal bool TryOpenReader(long version){lock(this.readersGate){if(version<this.floor){return false;}Change(this.readers,version,1);return true;}}
    internal void CloseReader(long version){lock(this.readersGate){Change(this.readers,version,-1);}}
    private static void Change(SortedDictionary<long,int> readers,long version,int change){readers.TryGetValue(version,out var count);count+=change;if(count==0){readers.Remove(version);}else{readers[version]=count;}}
    internal bool TryGetValue(TKey key,long version,out TRow row){var hash=KeyBytes.Hash(in key);return this.Of(hash).TryRead(key,hash,version,out row);}
    /// <summary>行を順に渡す。一覧を区画ごとに一度だけ取るので、同時の追記や整理で行が抜けたり重なったりしない。</summary>
    internal bool Iterate<TStrategy>(ref TStrategy strategy,long version,int start=0,int step=1) where TStrategy:struct,IStrategy<TStrategy,TRow>{
        Span<byte> fixedPart=stackalloc byte[Partition<TKey,TRow,TLayout>.FixedBytes];
        for(var number=start;number<this.partitions.Length;number+=step){
            foreach(var chunk in this.partitions[number].Chunks){
                var count=Volatile.Read(ref chunk.Count);var all=chunk.AllVisible(version);var body=chunk.Body;
                // 欄の配列は、まとまりごとに一度だけ取り出す。途中でメモリから外されても、取り出した配列はそのまま読める。
                var columns=default(ColumnRows);if(body.Payload is ColumnPayload payload){columns=new(payload);}
                for(var row=0;row<count;row++){
                    if(!all&&(Volatile.Read(ref body.Begin[row])>version||Volatile.Read(ref body.End[row])<=version)){continue;}
                    TRow value;if(columns.IsEmpty){value=Partition<TKey,TRow,TLayout>.ReadRow(body,row);}else{value=Partition<TKey,TRow,TLayout>.ReadRow(in columns,row,fixedPart);}
                    if(!TStrategy.Invoke(ref strategy,value)){return false;}
                }
            }
        }
        return true;
    }
    /// <summary>1つの8バイト整数の欄だけを読んで合計する。書き終えたまとまりでは、ほかの欄を読まない。</summary>
    internal long Sum(int column,long version,int start=0,int step=1){
        var widths=TLayout.Widths;if(widths[column]!=8){throw new ArgumentException("The column must be an eight-byte integer.",nameof(column));}
        var offset=0;for(var index=0;index<column;index++){offset+=widths[index];}
        long sum=0;var stride=Partition<TKey,TRow,TLayout>.FixedBytes;
        for(var number=start;number<this.partitions.Length;number+=step){
            foreach(var chunk in this.partitions[number].Chunks){
                var count=Volatile.Read(ref chunk.Count);var all=chunk.AllVisible(version);var body=chunk.Body;
                if(body.Payload is ColumnPayload payload){
                    var values=MemoryMarshal.Cast<byte,long>(payload.Column(1+column).AsSpan());if(values.Length<count){throw new InvalidDataException("A column has an invalid length.");}
                    values=values[..count];
                    if(all){
                        var blocks=MemoryMarshal.Cast<long,Vector<long>>(values);var total=Vector<long>.Zero;foreach(var block in blocks){total+=block;}
                        sum+=Vector.Sum(total);foreach(var value in values[(blocks.Length*Vector<long>.Count)..]){sum+=value;}
                    }else{
                        for(var row=0;row<count;row++){if(Volatile.Read(ref body.Begin[row])<=version&&Volatile.Read(ref body.End[row])>version){sum+=values[row];}}
                    }
                }else{
                    var bytes=((OpenPayload)body.Payload).Fixed;
                    for(var row=0;row<count;row++){if(all||Volatile.Read(ref body.Begin[row])<=version&&Volatile.Read(ref body.End[row])>version){sum+=MemoryMarshal.Read<long>(bytes.AsSpan(row*stride+offset));}}
                }
            }
        }
        return sum;
    }
    /// <summary>
    /// 整理してから保存する。取引を止めるのは追記中のまとまりを閉じる間だけで、書き出し中も読み書きは続く。
    /// 戻り値の位置までの変更記録は、この表については不要になる。
    /// </summary>
    internal SaveResult Save(long published,Func<long> appliedLsn){
        lock(this.maintenance){
            if(this.fault is not null){throw new InvalidOperationException("The store stopped saving after a failure. Reopen it.",this.fault);}
            var watch=System.Diagnostics.Stopwatch.StartNew();long floor;
            lock(this.readersGate){
                // 公開済みの版で始まったばかりの取引が登録するまでの間を、一回分の保存だけ待つ。
                floor=this.previousPublished;foreach(var reader in this.readers.Keys){floor=Math.Min(floor,reader);break;}
                floor=Math.Max(floor,this.floor);this.floor=floor;this.previousPublished=Math.Max(this.previousPublished,published);
            }
            var moved=0;var removed=0;foreach(var partition in this.partitions){partition.CloseOpenIfMostlyDead();var result=partition.Compact(floor);moved+=result.Moved;removed+=result.Removed;}
            if(this.directory is null){return new(0,0,TimeSpan.Zero,watch.Elapsed,moved);}
            var applied=appliedLsn();var captured=new Chunk<TKey>[this.partitions.Length][];long version,lsn;
            this.cut.EnterWriteLock();var pause=System.Diagnostics.Stopwatch.GetTimestamp();TimeSpan paused;
            try{
                for(var index=0;index<captured.Length;index++){lock(this.partitions[index].Gate){this.partitions[index].CloseOpen();captured[index]=this.partitions[index].Chunks;}}
                version=this.version;lsn=Math.Max(this.lsn,applied);
            }finally{paused=System.Diagnostics.Stopwatch.GetElapsedTime(pause);this.cut.ExitWriteLock();}
            if(version==this.savedVersion&&lsn==this.savedLsn&&removed==0){return new(lsn,0,paused,watch.Elapsed,0);}
            var written=this.Write(captured,version,lsn);
            return new(lsn,written,paused,watch.Elapsed,moved);
        }
    }
    private long Write(Chunk<TKey>[][] captured,long version,long lsn){
        var used=new Dictionary<DataFile,long>();
        void Use(DataFile file,long bytes){used.TryGetValue(file,out var total);used[file]=total+bytes;}
        foreach(var chunks in captured){foreach(var chunk in chunks){if(chunk.Stored is{} stored){Use(stored.File,stored.Length);if(stored.Dead is{} dead){Use(dead.File,dead.Length);}}}}
        var path=Path.Combine(this.directory!,$"data-{this.nextFile:D10}.seg");DataFile? file=null;var entries=new List<ManifestChunk>();var added=new List<(Chunk<TKey> Chunk,StoredChunk Stored,bool Rewritten)>();
        DataFile Target(){file??=DataFile.Create(path,this.owner);return file;}
        // 半分以上が不要になったファイルは、残りを新しいファイルへ移して消す。
        bool Sparse(DataFile old)=>used[old]*2<old.Length;
        try{
            for(var number=0;number<captured.Length;number++){
                foreach(var chunk in captured[number]){
                    var stored=chunk.Stored;var rewritten=stored is null||Sparse(stored.File);
                    if(rewritten){stored=ChunkImage.Write(Target(),chunk.Count,this.partitions[number].ToColumns(chunk,this.cache));}
                    var dead=chunk.Stored?.Dead;
                    if(Volatile.Read(ref chunk.MinimumEnd)<=version){
                        var bits=new byte[(chunk.Count+7)/8];var count=0;var end=chunk.Body.End;
                        for(var row=0;row<chunk.Count;row++){if(Volatile.Read(ref end[row])<=version){bits[row>>3]|=(byte)(1<<(row&7));count++;}}
                        if(dead is null||dead.Count!=count||rewritten||Sparse(dead.File)){dead=new(Target(),Target().Append(bits),bits.Length,System.IO.Hashing.XxHash3.HashToUInt64(bits),count);}
                    }
                    stored=stored! with{Dead=dead};entries.Add(new(number,chunk.Count,stored));added.Add((chunk,stored,rewritten));
                }
            }
            ManifestFile.Step?.Invoke("data-written");file?.Seal();ManifestFile.Step?.Invoke("data-synced");
        }catch{file?.Close();File.Delete(path);throw;}
        try{ManifestFile.Write(this.directory!,new(this.owner,Identity,this.partitions.Length,version,lsn,this.nextFile+1,entries));}
        catch(Exception error){this.fault=error;throw;}
        this.nextFile++;this.savedVersion=version;this.savedLsn=lsn;
        foreach(var(chunk,stored,rewritten) in added){
            chunk.Stored=stored;if(rewritten){((ColumnPayload)chunk.Body.Payload).Attach(ChunkImage.Open(stored,chunk.Count,TLayout.Widths.Length+3));}
        }
        ManifestFile.Step?.Invoke("saved");
        var listed=new HashSet<DataFile>();foreach(var entry in entries){listed.Add(entry.Stored.File);if(entry.Stored.Dead is{} dead){listed.Add(dead.File);}}
        // 古いファイルを読んでいる読み手がいても、開いた口は最後の読み手が手放すまで残る。
        foreach(var old in this.files){if(!listed.Contains(old)){File.Delete(old.FullPath);}}
        this.files=listed;return file?.Length??0;
    }
    private void CloseFiles(){foreach(var file in this.files){file.Close();}this.files.Clear();this.lease?.Dispose();}
    public void Dispose(){lock(this.maintenance){this.CloseFiles();this.cut.Dispose();}}
}
