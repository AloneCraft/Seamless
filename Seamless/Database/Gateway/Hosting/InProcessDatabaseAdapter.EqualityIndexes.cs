using System.Reflection;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;

namespace Seamless.Database.Gateway.Hosting;

public sealed partial class InProcessDatabaseAdapter{
    private readonly Dictionary<(string Table,int Ordinal),SqlEqualityIndex> equalityIndexes=new();
    private StoredTable<EqualityKey,EqualityEntry>? equalityIndexStore;
    internal string? EqualityIndexStoreName=>this.equalityIndexStore?.Name;

    internal static string? EqualityIndexFormat(DatabaseCatalog catalog){
        var collations=catalog.Schemas.SelectMany(static schema=>schema.Tables)
            .SelectMany(table=>table.SecondaryIndexes.Select(index=>table.Columns.Single(column=>column.Name==index.Column)))
            .Where(static column=>column.Type.Kind==DatabaseTypeKind.String)
            .Select(column=>EffectiveCollation(column,catalog.DefaultCollation)).DistinctBy(static collation=>collation.Name,StringComparer.OrdinalIgnoreCase)
            .OrderBy(static collation=>collation.Name,StringComparer.OrdinalIgnoreCase)
            .Select(static collation=>collation.Name.ToUpperInvariant()+"="+collation.EqualitySortKeyVersion).ToArray();
        return collations.Length==0?null:"shared-v1;"+string.Join(";",collations);
    }

    private static SqlCollation EffectiveCollation(ColumnCatalog column,string? defaultCollation)=>
        SqlCollation.Get(column.Type.Collation??defaultCollation??"Latin1_General_BIN2");

    internal void ConfigureEqualityIndexes(DatabaseCatalog catalog){
        foreach(var schema in catalog.Schemas){
            foreach(var table in schema.Tables){
                if(table.SecondaryIndexes.Count==0){continue;}
                var binding=this.tables[new TableMetadata(schema.Name,table.Name,[]).IdentifierKey];
                var definitions=table.SecondaryIndexes.OrderBy(static index=>index.Name,StringComparer.Ordinal)
                    .Select(index=>table.Columns.Single(column=>column.Name==index.Column))
                    .Where(static column=>column.Type.Kind==DatabaseTypeKind.String).ToArray();
                if(definitions.Length==0){continue;}
                var stored=binding.GetTable(this.database);
                var method=stored.GetType().GetGenericTypeDefinition()==typeof(StoredTable<>)
                    ?nameof(RegisterFullRowEqualityIndexes):nameof(RegisterEqualityIndexes);
                typeof(InProcessDatabaseAdapter).GetMethod(method,BindingFlags.Static|BindingFlags.NonPublic)!
                    .MakeGenericMethod(stored.GetType().GetGenericArguments()).Invoke(null,[this,stored,binding,definitions,catalog.DefaultCollation]);
            }
        }
    }

    private static void RegisterEqualityIndexes<TKey,TRow>(InProcessDatabaseAdapter adapter,StoredTable<TKey,TRow> stored,TableBinding binding,
        ColumnCatalog[] definitions,string? defaultCollation) where TKey:struct where TRow:struct{
        var indexes=adapter.CreateEqualityIndexes<TKey,TRow>(stored,stored.RecordKey,stored.KeysEqual,binding,definitions,defaultCollation);
        stored.SeedEqualityIndexes=(snapshot,row)=>{
            foreach(var index in indexes){index.Seed(snapshot,row);}
        };
        stored.UpdateEqualityIndexes=(before,after)=>{
            foreach(var index in indexes){index.Update(before,after);}
        };
    }

    private static void RegisterFullRowEqualityIndexes<TRow>(InProcessDatabaseAdapter adapter,StoredTable<TRow> stored,TableBinding binding,
        ColumnCatalog[] definitions,string? defaultCollation) where TRow:struct{
        var indexes=adapter.CreateEqualityIndexes<TRow,TRow>(stored,static row=>row,EqualityComparer<TRow>.Default.Equals,binding,definitions,defaultCollation);
        stored.SeedEqualityIndexes=(snapshot,row)=>{
            foreach(var index in indexes){index.Seed(snapshot,row);}
        };
        stored.InsertEqualityIndexes=row=>{
            foreach(var index in indexes){index.Update(null,row);}
        };
        stored.RemoveEqualityIndexes=row=>{
            foreach(var index in indexes){index.Update(row,null);}
        };
    }

    private StringEqualityIndex<TKey,TRow>[] CreateEqualityIndexes<TKey,TRow>(Table<TKey,TRow> source,Func<TRow,TKey> keyOf,
        Func<TKey,TKey,bool> keysEqual,TableBinding binding,ColumnCatalog[] definitions,string? defaultCollation)
        where TKey:struct where TRow:struct{
        var tableId=binding.Metadata.StableObjectId??throw new InvalidDataException("The equality index table has no persistent identity.");
        return definitions.Select((column,position)=>{
            var collation=EffectiveCollation(column,defaultCollation);
            var index=new StringEqualityIndex<TKey,TRow>(this,source,keyOf,keysEqual,binding,column.Ordinal,collation,tableId,position);
            // 同じ列に別名の宣言がある場合も、どの索引から得られる行も同じ。
            this.equalityIndexes.TryAdd((binding.Metadata.IdentifierKey,column.Ordinal),new(collation.Name,index.Read));
            return index;
        }).ToArray();
    }

    internal SqlEqualityIndex? FindEqualityIndex(string table,int ordinal)=>this.equalityIndexes.GetValueOrDefault((table,ordinal));

    // 照合キーのエントリから先頭の主キーを取得し、主キーで同じ値の行をたどる。
    // 主キーだけのエントリも同じストアに置き、表と一緒にWAL・チェックポイントへ記録する。
    private readonly record struct EqualityKey(int TableId,int Index,byte[]? SortKey,byte[]? RowKey){
        // WAL のキーと行は別々に復号されるため、各バイト列の内容で同一性を判定する。
        public bool Equals(EqualityKey other)=>this.TableId==other.TableId&&this.Index==other.Index&&
            SameBytes(this.SortKey,other.SortKey)&&SameBytes(this.RowKey,other.RowKey);
        public override int GetHashCode(){
            var hash=new HashCode();
            hash.Add(this.TableId);
            hash.Add(this.Index);
            hash.Add(this.SortKey?.Length??-1);
            hash.AddBytes(this.SortKey);
            hash.Add(this.RowKey?.Length??-1);
            hash.AddBytes(this.RowKey);
            return hash.ToHashCode();
        }
        private static bool SameBytes(byte[]? first,byte[]? second)=>first is null?second is null:second is not null&&first.AsSpan().SequenceEqual(second);
    }
    private readonly record struct EqualityEntry(EqualityKey Key,byte[]? Next);

    private StoredTable<EqualityKey,EqualityEntry> OpenEqualityIndexStore(){
        if(this.equalityIndexStore is{} existing){return existing;}
        // Tsavorite の固定メモリと復旧時の追加メモリを、DB 世代内の全副索引で一度だけ確保する。
        var store=this.database.GetTable<EqualityKey,EqualityEntry>(static row=>row.Key,"$eq-v1");
        store.GatewayKeyComparer=new CanonicalKeyComparer<EqualityKey>(this.database.ExecutionResources);
        this.equalityIndexStore=store;
        return store;
    }

    private sealed class StringEqualityIndex<TKey,TRow> where TKey:struct where TRow:struct{
        private readonly Table<TKey,TRow> source;
        private readonly Func<TRow,TKey> keyOf;
        private readonly Func<TKey,TKey,bool> keysEqual;
        private readonly StoredTable<EqualityKey,EqualityEntry> entries;
        private readonly global::Seamless.Execution.Codecs.IAdapter<TKey> primaryKeyCodec;
        private readonly TableBinding binding;
        private readonly int ordinal;
        private readonly SqlCollation collation;
        private readonly int tableId;
        private readonly int index;
        internal StringEqualityIndex(InProcessDatabaseAdapter adapter,Table<TKey,TRow> source,Func<TRow,TKey> keyOf,Func<TKey,TKey,bool> keysEqual,
            TableBinding binding,int ordinal,SqlCollation collation,int tableId,int index){
            this.source=source;this.binding=binding;this.ordinal=ordinal;this.collation=collation;
            this.keyOf=keyOf;this.keysEqual=keysEqual;
            this.tableId=tableId;this.index=index;
            this.entries=adapter.OpenEqualityIndexStore();
            this.primaryKeyCodec=adapter.database.ExecutionResources.Codecs.Get<TKey>();
        }

        private string? GetText(TRow? row)=>row is{} value?this.binding.ColumnGetters[this.ordinal](value) as string:null;
        private EqualityKey Head(byte[] key)=>new(this.tableId,this.index,key,null);
        private EqualityKey Node(byte[] key)=>new(this.tableId,this.index,null,key);
        private byte[] PrimaryKey(TRow row){
            var key=this.keyOf(row);
            var encoded=new byte[this.primaryKeyCodec.GetEncodedLength(key)];
            this.primaryKeyCodec.Encode(key,encoded);
            return encoded;
        }

        internal void Seed(DatabaseContainer.UnpublishedSnapshotBuilder snapshot,TRow row){
            if(this.GetText(row) is not{} text){return;}
            var head=this.Head(this.collation.GetEqualitySortKey(text));
            var primary=this.PrimaryKey(row);
            var node=this.Node(primary);
            this.CheckInsertKeys(head,node);
            snapshot.TryGetIndexEntry(this.entries,head,out var first);
            snapshot.SetIndexEntry(this.entries,new(node,first.Next));
            snapshot.SetIndexEntry(this.entries,new(head,primary));
        }

        internal void Update(TRow? before,TRow? after){
            var oldText=this.GetText(before);
            var newText=this.GetText(after);
            if(oldText is null&&newText is null){return;}
            var samePrimary=before is{} previous&&after is{} next&&this.keysEqual(this.keyOf(previous),this.keyOf(next));
            if(samePrimary&&string.Equals(oldText,newText,StringComparison.Ordinal)){return;}
            var oldKey=oldText is null?null:this.collation.GetEqualitySortKey(oldText);
            var newKey=newText is null?null:this.collation.GetEqualitySortKey(newText);
            if(samePrimary&&oldKey is not null&&newKey is not null&&oldKey.AsSpan().SequenceEqual(newKey)){return;}
            if(oldKey is not null){this.Remove(this.Head(oldKey),this.PrimaryKey(before!.Value));}
            if(newKey is not null){
                var head=this.Head(newKey);
                var primary=this.PrimaryKey(after!.Value);
                var node=this.Node(primary);
                this.CheckInsertKeys(head,node);
                this.entries.TryGetValue(head,out var first);
                this.entries.SetStorageRow(node,new(node,first.Next));
                this.entries.SetStorageRow(head,new(head,primary));
            }
        }

        private void CheckInsertKeys(EqualityKey head,EqualityKey node){
            this.entries.Database.CheckGatewayInlineKey(this.entries.Name,head);
            this.entries.Database.CheckGatewayInlineKey(this.entries.Name,node);
        }

        private void Remove(EqualityKey head,byte[] primary){
            var previous=head;
            var next=this.entries[head].Next;
            while(next is{} current){
                var node=this.Node(current);
                next=this.entries[node].Next;
                if(current.AsSpan().SequenceEqual(primary)){
                    if(previous.SortKey is not null&&next is null){this.entries.Remove(previous);}
                    else{this.entries.SetStorageRow(previous,new(previous,next));}
                    this.entries.Remove(node);
                    return;
                }
                previous=node;
            }
            throw new InvalidDataException("The equality index is missing the row being deleted.");
        }

        internal IEnumerable<object?[]> Read(string value,CancellationToken cancellationToken){
            if(!this.entries.TryGetValue(this.Head(this.collation.GetEqualitySortKey(value)),out var first)){yield break;}
            var next=first.Next;
            while(next is{} key){
                cancellationToken.ThrowIfCancellationRequested();
                if(!this.source.TryGetValue(this.primaryKeyCodec.Decode(key),out var row)){throw new InvalidDataException("The equality index refers to a missing row.");}
                yield return this.binding.ColumnGetters.Select(get=>NormalizeValue(get(row))).ToArray();
                next=this.entries[this.Node(key)].Next;
            }
        }
    }
}
