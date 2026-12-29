using System.Reflection;
using System.Globalization;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;

namespace Seamless.Database.Gateway.Hosting;

public sealed partial class InProcessDatabaseAdapter{
    private readonly Dictionary<(string Table,int Ordinal),SqlEqualityIndex> equalityIndexes=new();
    private readonly Dictionary<string,List<SqlCompositeEqualityIndex>> compositeEqualityIndexes=new(StringComparer.Ordinal);
    private StoredTable<EqualityKey,EqualityEntry>? equalityIndexStore;
    internal string? EqualityIndexStoreName=>this.equalityIndexStore?.Name;

    internal static string? EqualityIndexFormat(DatabaseCatalog catalog){
        var collations=catalog.Schemas.SelectMany(static schema=>schema.Tables)
            .SelectMany(table=>IndexDefinitions(table).SelectMany(static index=>index.Columns))
            .Where(static column=>column.Type.Kind==DatabaseTypeKind.String)
            .Select(column=>EffectiveCollation(column,catalog.DefaultCollation)).DistinctBy(static collation=>collation.Name,StringComparer.OrdinalIgnoreCase)
            .OrderBy(static collation=>collation.Name,StringComparer.OrdinalIgnoreCase)
            .Select(static collation=>collation.Name.ToUpperInvariant()+"="+collation.EqualitySortKeyVersion).ToArray();
        var definitions=catalog.Schemas.SelectMany(static schema=>schema.Tables).SelectMany(IndexDefinitions).ToArray();
        if(definitions.Length==0){return null;}
        var version=definitions.Any(static index=>!index.LegacyString)?"shared-v2;":"shared-v1;";
        return version+string.Join(";",collations);
    }

    private sealed record EqualityDefinition(string Name,ColumnCatalog[] Columns,bool IsUnique){
        internal bool LegacyString=>!this.IsUnique&&this.Columns is [{Type.Kind:DatabaseTypeKind.String}];
    }

    private static IEnumerable<EqualityDefinition> IndexDefinitions(TableCatalog table){
        var additional=table.AdditionalIndexes??[];
        foreach(var index in table.SecondaryIndexes){
            if(additional.Any(extra=>extra.Name==index.Name&&extra.Definition is not null)){continue;}
            var column=table.Columns.Single(column=>column.Name==index.Column);
            if(SupportsEqualityKey(column.Type)){yield return new(index.Name,[column],false);}
        }
        foreach(var index in additional){
            if(index.Definition is not {Kind:SqlAdditionalIndexKind.Nonclustered or SqlAdditionalIndexKind.Clustered,Keys.Length:>0} definition){continue;}
            var columns=definition.Keys.Select(key=>table.Columns.Single(column=>column.Name==key.Name)).ToArray();
            if(columns.All(static column=>SupportsEqualityKey(column.Type))){yield return new(index.Name,columns,definition.IsUnique);}
        }
    }

    private static bool SupportsEqualityKey(DatabaseType type)=>type.Kind is DatabaseTypeKind.String or DatabaseTypeKind.Boolean
        or DatabaseTypeKind.Byte or DatabaseTypeKind.Int16 or DatabaseTypeKind.Int32 or DatabaseTypeKind.Int64 or DatabaseTypeKind.Decimal
        or DatabaseTypeKind.Single or DatabaseTypeKind.Double or DatabaseTypeKind.Guid or DatabaseTypeKind.Date or DatabaseTypeKind.Time
        or DatabaseTypeKind.DateTime or DatabaseTypeKind.DateTimeOffset
        ||type.Kind==DatabaseTypeKind.Binary&&type.SqlTypeName is null or "binary" or "varbinary" or "timestamp" or "rowversion";

    private static SqlCollation EffectiveCollation(ColumnCatalog column,string? defaultCollation)=>
        SqlCollation.Get(column.Type.Collation??defaultCollation??"Latin1_General_BIN2");

    internal void ConfigureEqualityIndexes(DatabaseCatalog catalog){
        foreach(var schema in catalog.Schemas){
            foreach(var table in schema.Tables){
                var definitions=IndexDefinitions(table).OrderBy(static index=>index.Name,StringComparer.Ordinal).ToArray();
                if(definitions.Length==0){continue;}
                var binding=this.tables[new TableMetadata(schema.Name,table.Name,[]).IdentifierKey];
                ((IStoredTable)binding.GetTable(this.database)).Accept(new EqualityIndexRegistration(this,binding,definitions,catalog.DefaultCollation));
            }
        }
    }
    private sealed class EqualityIndexRegistration(InProcessDatabaseAdapter adapter,TableBinding binding,EqualityDefinition[] definitions,string? defaultCollation):IStoredTableVisitor<bool>{
        public bool Keyed<TKey,TRow>(StoredTable<TKey,TRow> table) where TKey:struct where TRow:struct{
            RegisterEqualityIndexes(adapter,table,binding,definitions,defaultCollation);
            return true;
        }
        public bool FullRow<TRow>(StoredTable<TRow> table) where TRow:struct{
            RegisterFullRowEqualityIndexes(adapter,table,binding,definitions,defaultCollation);
            return true;
        }
    }

    private static void RegisterEqualityIndexes<TKey,TRow>(InProcessDatabaseAdapter adapter,StoredTable<TKey,TRow> stored,TableBinding binding,
        EqualityDefinition[] definitions,string? defaultCollation) where TKey:struct where TRow:struct{
        var indexes=adapter.CreateEqualityIndexes<TKey,TRow>(stored,stored.RecordKey,stored.KeysEqual,binding,definitions,defaultCollation);
        stored.SeedEqualityIndexes=(snapshot,row)=>{
            foreach(var index in indexes){index.Seed(snapshot,row);}
        };
        stored.UpdateEqualityIndexes=(before,after)=>{
            foreach(var index in indexes){index.Update(before,after);}
        };
    }

    private static void RegisterFullRowEqualityIndexes<TRow>(InProcessDatabaseAdapter adapter,StoredTable<TRow> stored,TableBinding binding,
        EqualityDefinition[] definitions,string? defaultCollation) where TRow:struct{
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

    private TupleEqualityIndex<TKey,TRow>[] CreateEqualityIndexes<TKey,TRow>(Table<TKey,TRow> source,Func<TRow,TKey> keyOf,
        Func<TKey,TKey,bool> keysEqual,TableBinding binding,EqualityDefinition[] definitions,string? defaultCollation)
        where TKey:struct where TRow:struct{
        var tableId=binding.Metadata.StableObjectId??throw new InvalidDataException("The equality index table has no persistent identity.");
        var identifier=binding.Metadata.IdentifierKey;
        var candidates=new List<SqlCompositeEqualityIndex>();
        this.compositeEqualityIndexes.Add(identifier,candidates);
        return definitions.Select((definition,position)=>{
            var collations=definition.Columns.Select(column=>column.Type.Kind==DatabaseTypeKind.String?EffectiveCollation(column,defaultCollation):null).ToArray();
            var index=new TupleEqualityIndex<TKey,TRow>(this,source,keyOf,keysEqual,binding,definition,collations,tableId,position);
            var ordinals=definition.Columns.Select(static column=>column.Ordinal).ToArray();
            if(definition.LegacyString){
                this.equalityIndexes.TryAdd((identifier,ordinals[0]),new(collations[0]!.Name,(value,token)=>index.Read([value],token)));
            }else{
                candidates.Add(new(ordinals,collations.Select(static collation=>collation?.Name).ToArray(),index.Read));
            }
            return index;
        }).ToArray();
    }

    internal SqlEqualityIndex? FindEqualityIndex(string table,int ordinal)=>this.equalityIndexes.GetValueOrDefault((table,ordinal));
    internal IReadOnlyList<SqlCompositeEqualityIndex> FindCompositeEqualityIndexes(string table)=>
        this.compositeEqualityIndexes.TryGetValue(table,out var indexes)?indexes:[];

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

    private sealed class TupleEqualityIndex<TKey,TRow> where TKey:struct where TRow:struct{
        private readonly Table<TKey,TRow> source;
        private readonly Func<TRow,TKey> keyOf;
        private readonly Func<TKey,TKey,bool> keysEqual;
        private readonly StoredTable<EqualityKey,EqualityEntry> entries;
        private readonly global::Seamless.Execution.Codecs.IAdapter<TKey> primaryKeyCodec;
        private readonly TableBinding binding;
        private readonly EqualityDefinition definition;
        private readonly SqlCollation?[] collations;
        private readonly int tableId;
        private readonly int index;
        internal TupleEqualityIndex(InProcessDatabaseAdapter adapter,Table<TKey,TRow> source,Func<TRow,TKey> keyOf,Func<TKey,TKey,bool> keysEqual,
            TableBinding binding,EqualityDefinition definition,SqlCollation?[] collations,int tableId,int index){
            this.source=source;this.binding=binding;this.definition=definition;this.collations=collations;
            this.keyOf=keyOf;this.keysEqual=keysEqual;
            this.tableId=tableId;this.index=index;
            this.entries=adapter.OpenEqualityIndexStore();
            this.primaryKeyCodec=adapter.database.ExecutionResources.Codecs.Get<TKey>();
        }

        private byte[]? GetKey(TRow? row)=>row is{} value?this.Encode(this.definition.Columns
            .Select(column=>NormalizeValue(this.binding.ColumnGetters[column.Ordinal](value))).ToArray()):null;

        private byte[]? Encode(object?[] values){
            if(this.definition.LegacyString){return values[0] is string text?this.collations[0]!.GetEqualitySortKey(text):null;}
            if(!this.definition.IsUnique&&values.Any(static value=>value is null)){return null;}
            using var bytes=new MemoryStream();
            using var writer=new BinaryWriter(bytes);
            for(var i=0;i<values.Length;i++){
                var value=values[i];
                writer.Write(value is not null);
                switch(value){
                    case null:break;
                    case string text:
                        var sortKey=this.collations[i]!.GetEqualitySortKey(text);
                        writer.Write(sortKey.Length);
                        writer.Write(sortKey);
                        break;
                    case Guid guid:writer.Write(guid.ToByteArray());break;
                    case bool bit:writer.Write(bit);break;
                    case byte[] binary:
                        var length=binary.Length;
                        // SqlBinary の比較は末尾のゼロを補って行う。
                        while(length>0&&binary[length-1]==0){length--;}
                        writer.Write(length);
                        writer.Write(binary,0,length);
                        break;
                    case DateOnly date:writer.Write(date.ToDateTime(TimeOnly.MinValue).Ticks);break;
                    case DateTime instant:writer.Write(instant.Ticks);break;
                    case DateTimeOffset offset:writer.Write(offset.UtcTicks);break;
                    case TimeOnly time:writer.Write(time.Ticks);break;
                    case TimeSpan span:writer.Write(span.Ticks);break;
                    case float or double:
                        var number=Convert.ToDouble(value,CultureInfo.InvariantCulture);
                        writer.Write(number==0?0d:double.IsNaN(number)?double.NaN:number);
                        break;
                    default:
                        writer.Write(Convert.ToDecimal(value,CultureInfo.InvariantCulture).ToString("G29",CultureInfo.InvariantCulture));
                        break;
                }
            }
            return bytes.ToArray();
        }
        private EqualityKey Head(byte[] key)=>new(this.tableId,this.index,key,null);
        private EqualityKey Node(byte[] key)=>new(this.tableId,this.index,null,key);
        private byte[] PrimaryKey(TRow row){
            var key=this.keyOf(row);
            var encoded=new byte[this.primaryKeyCodec.GetEncodedLength(key)];
            this.primaryKeyCodec.Encode(key,encoded);
            return encoded;
        }

        internal void Seed(DatabaseContainer.UnpublishedSnapshotBuilder snapshot,TRow row){
            if(this.GetKey(row) is not{} key){return;}
            var head=this.Head(key);
            var primary=this.PrimaryKey(row);
            var node=this.Node(primary);
            this.CheckInsertKeys(head,node);
            snapshot.TryGetIndexEntry(this.entries,head,out var first);
            this.VerifyUnique(first);
            snapshot.SetIndexEntry(this.entries,new(node,first.Next));
            snapshot.SetIndexEntry(this.entries,new(head,primary));
        }

        internal void Update(TRow? before,TRow? after){
            var oldKey=this.GetKey(before);
            var newKey=this.GetKey(after);
            if(oldKey is null&&newKey is null){return;}
            var samePrimary=before is{} previous&&after is{} next&&this.keysEqual(this.keyOf(previous),this.keyOf(next));
            if(samePrimary&&oldKey is not null&&newKey is not null&&oldKey.AsSpan().SequenceEqual(newKey)){return;}
            if(oldKey is not null){this.Remove(this.Head(oldKey),this.PrimaryKey(before!.Value));}
            if(newKey is not null){
                var head=this.Head(newKey);
                var primary=this.PrimaryKey(after!.Value);
                var node=this.Node(primary);
                this.CheckInsertKeys(head,node);
                this.entries.TryGetValue(head,out var first);
                this.VerifyUnique(first);
                this.entries.SetStorageRow(node,new(node,first.Next));
                this.entries.SetStorageRow(head,new(head,primary));
            }
        }

        private void VerifyUnique(EqualityEntry first){
            if(this.definition.IsUnique&&first.Next is not null){
                throw new SqlQueryException($"Duplicate key for index '{this.definition.Name}'.",2601);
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

        internal IEnumerable<object?[]> Read(object?[] values,CancellationToken cancellationToken){
            if(this.Encode(values) is not{} encoded||!this.entries.TryGetValue(this.Head(encoded),out var first)){yield break;}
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
