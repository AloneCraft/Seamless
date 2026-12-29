using System.Buffers;
using System.Text.Json;
using Seamless.Database;

namespace Seamless.Management.Server;

// 生成した表の入口(TableAccess)へ渡す、型付きの処理。
internal sealed partial class NativeRuntime{
    /// <summary>行の列挙だけを使う処理の土台。</summary>
    private abstract class RowVisitor<TResult>:ITableVisitor<TResult>{
        protected abstract TResult Rows<TRecord,TRecordIO>(IEnumerable<TRecord> rows) where TRecordIO:struct,IRowIO<TRecord>;
        public TResult Table<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,StoredTable<TKey,TRecord> table)
            where TKey:struct where TRecord:struct where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord> =>this.Rows<TRecord,TRecordIO>(table);
        public TResult Table<TRecord,TRecordIO>(TableAccess access,StoredTable<TRecord> table) where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord> =>this.Rows<TRecord,TRecordIO>(table);
        public TResult Set<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,Set<TKey,TRecord> set)
            where TRecord:global::Seamless.Collections.IRecord<TKey> where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord> =>this.Rows<TRecord,TRecordIO>(set);
        public TResult Set<TRecord,TRecordIO>(TableAccess access,Set<TRecord> set) where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord> =>this.Rows<TRecord,TRecordIO>(set);
    }

    /// <summary>復元した表の先頭の行を読めるか確かめる。読んだ行の数(0 か 1)を返す。</summary>
    private sealed class FirstRows:RowVisitor<int>{
        internal static FirstRows Instance{get;}=new();
        protected override int Rows<TRecord,TRecordIO>(IEnumerable<TRecord> rows){foreach(var _ in rows){return 1;}return 0;}
    }

    /// <summary>取引を通さない表の行を、別の版の行の型でも読める形で出す。</summary>
    private sealed class SetRows:RowVisitor<IEnumerable<JsonElement>>{
        internal static SetRows Instance{get;}=new();
        protected override IEnumerable<JsonElement> Rows<TRecord,TRecordIO>(IEnumerable<TRecord> rows){
            var buffer=new ArrayBufferWriter<byte>();
            foreach(var row in rows){
                buffer.ResetWrittenCount();
                using(var writer=new Utf8JsonWriter(buffer)){TRecordIO.WriteStored(writer,row);}
                yield return RuntimeValueJson.Parse(buffer.WrittenSpan);
            }
        }
    }

    /// <summary>取引を通さない表の行を、新しい行の型へ読み直して足す。行の形が合わなければ止める(黙って欠けさせない)。</summary>
    private sealed class SetCopying(IEnumerable<JsonElement> rows,CancellationToken cancellation):ITableVisitor<int>{
        public int Table<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,StoredTable<TKey,TRecord> table)
            where TKey:struct where TRecord:struct where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord> =>throw new InvalidOperationException(access.Path);
        public int Table<TRecord,TRecordIO>(TableAccess access,StoredTable<TRecord> table) where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord> =>throw new InvalidOperationException(access.Path);
        public int Set<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,Set<TKey,TRecord> set)
            where TRecord:global::Seamless.Collections.IRecord<TKey> where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord>{
            var count=0;
            foreach(var row in this.Read<TRecord,TRecordIO>(access.Path)){
                if(!set.Add(row)){throw new ManagementException("Validation","取引を通さない表を写すときに主キーが重複しました: "+access.Path);}
                count++;
            }
            return count;
        }
        public int Set<TRecord,TRecordIO>(TableAccess access,Set<TRecord> set) where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord>{
            var count=0;
            foreach(var row in this.Read<TRecord,TRecordIO>(access.Path)){set.Add(row);count++;}
            return count;
        }
        private IEnumerable<TRecord> Read<TRecord,TRecordIO>(string path) where TRecordIO:struct,IRowIO<TRecord>{
            foreach(var row in rows){
                cancellation.ThrowIfCancellationRequested();
                TRecord record;
                try{record=TRecordIO.Read(row);}
                catch(Exception error)when(error is RowValueException or RowShapeException){
                    throw new ManagementException("Validation","取引を通さない表の行の形が新しい定義と合わないため、写せません: "+path+"（"+error.Message+"）");
                }
                yield return record;
            }
        }
    }

    /// <summary>取引で書く表へ行を足す。</summary>
    private sealed class RowInserting(JsonElement[] rows):TransactionalTableVisitor<int>{
        public override int Table<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,StoredTable<TKey,TRecord> table){table.InsertRange(this.Read<TRecord,TRecordIO>());return rows.Length;}
        public override int Table<TRecord,TRecordIO>(TableAccess access,StoredTable<TRecord> table){table.InsertRange(this.Read<TRecord,TRecordIO>());return rows.Length;}
        private TRecord[] Read<TRecord,TRecordIO>() where TRecordIO:struct,IRowIO<TRecord> =>Array.ConvertAll(rows,ReadValue<TRecord,TRecordIO>);
    }
    /// <summary>取引で書く表だけを扱う処理の土台。</summary>
    internal abstract class TransactionalTableVisitor<TResult>:ITableVisitor<TResult>{
        public abstract TResult Table<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,StoredTable<TKey,TRecord> table)
            where TKey:struct where TRecord:struct where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord>;
        public abstract TResult Table<TRecord,TRecordIO>(TableAccess access,StoredTable<TRecord> table) where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord>;
        TResult ITableVisitor<TResult>.Set<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,Set<TKey,TRecord> set)=>throw new InvalidOperationException(access.Path);
        TResult ITableVisitor<TResult>.Set<TRecord,TRecordIO>(TableAccess access,Set<TRecord> set)=>throw new InvalidOperationException(access.Path);
    }
    /// <summary>表を開き、保存先での名前を返す。</summary>
    internal sealed class TableNames:TransactionalTableVisitor<string>{
        internal static TableNames Instance{get;}=new();
        public override string Table<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,StoredTable<TKey,TRecord> table)=>table.Name;
        public override string Table<TRecord,TRecordIO>(TableAccess access,StoredTable<TRecord> table)=>table.Name;
    }
    private sealed class OnlineTables:TransactionalTableVisitor<IOnlineStoreTable?>{
        internal static OnlineTables Instance{get;}=new();
        public override IOnlineStoreTable? Table<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,StoredTable<TKey,TRecord> table)=>table as IOnlineStoreTable;
        public override IOnlineStoreTable? Table<TRecord,TRecordIO>(TableAccess access,StoredTable<TRecord> table)=>table as IOnlineStoreTable;
    }
}
