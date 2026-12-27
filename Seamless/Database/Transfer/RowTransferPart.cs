using System.Reflection;
using Seamless.Collections;
using Seamless.Database.Query;
namespace Seamless.Database.Transfer;
/// <summary>受け渡す表1つの宣言。行を読み書きする前に、種類と行の型を調べるために使う。</summary>
internal sealed record RowTransferDeclaration(string Name,RowTransferKind Kind,Type Row,DatabaseTableDeclaration? Property){
    /// <summary>
    /// DB が行を持つ物を全部、入れる順に並べる。取引で使う表、取引を通さない表、実行時に作った表の順で、それぞれの中は名前の順。
    /// 公開していないプロパティの表も含める。
    /// </summary>
    internal static RowTransferDeclaration[] Read(Type database){
        IEnumerable<RowTransferDeclaration> tables=DatabaseTableDeclaration.ReadAllStoredCollections(database).Select(static table=>
            new RowTransferDeclaration(table.Path,KindOf(table.Property.PropertyType),table.Property.PropertyType.GenericTypeArguments[^1],table));
        if(typeof(RuntimeSqlDatabaseContainer).IsAssignableFrom(database)){
            tables=[
                ..tables,
                new("~runtime-sql-v1.catalog",RowTransferKind.RuntimeCatalog,typeof(RuntimeCatalogRecord),null),
                new("~runtime-sql-v1.rows",RowTransferKind.RuntimeRows,typeof(RuntimeRowRecord),null)
            ];
        }else{
        }
        return [..tables.OrderBy(static table=>PhaseOf(table.Kind)).ThenBy(static table=>table.Name,StringComparer.Ordinal)];
    }
    private static RowTransferKind KindOf(Type table){
        var definition=table.GetGenericTypeDefinition();
        if(definition==typeof(Table<,>)||definition==typeof(Relation<,>)){
            return RowTransferKind.KeyedTable;
        }else if(definition==typeof(Table<>)||definition==typeof(Relation<>)){
            return RowTransferKind.Table;
        }else if(definition==typeof(Set<,>)){
            return RowTransferKind.KeyedSet;
        }else if(definition==typeof(Set<>)){
            return RowTransferKind.Set;
        }else{
            throw new NotSupportedException($"行を受け渡せない種類の表です。種類: {table}");
        }
    }
    private static int PhaseOf(RowTransferKind kind)=>kind switch{
        RowTransferKind.KeyedTable or RowTransferKind.Table=>0,
        RowTransferKind.KeyedSet or RowTransferKind.Set=>1,
        RowTransferKind.RuntimeCatalog=>2,
        RowTransferKind.RuntimeRows=>3,
        _=>throw new ArgumentOutOfRangeException(nameof(kind),kind,null)
    };
    /// <summary>まだ公開していない新しい DB に、1つの塊として入れる表か。ほかの表は、その塊を終えた後に入れる。</summary>
    internal bool IsSnapshot=>PhaseOf(this.Kind)==0;
    internal RowTransferPart Open(DatabaseContainer database){
        if(this.Property is null){
            var catalog=((RuntimeSqlDatabaseContainer)database).RuntimeSql;
            if(this.Kind==RowTransferKind.RuntimeCatalog){
                return new RuntimeCatalogPart(this.Name,catalog);
            }else{
                return new RuntimeRowsPart(this.Name,catalog);
            }
        }else{
        }
        var type=this.Kind switch{
            RowTransferKind.KeyedTable=>typeof(KeyedTablePart<,>),
            RowTransferKind.Table=>typeof(TablePart<>),
            RowTransferKind.KeyedSet=>typeof(KeyedSetPart<,>),
            RowTransferKind.Set=>typeof(SetPart<>),
            _=>throw new InvalidOperationException($"宣言のある表の種類ではありません: {this.Kind}")
        };
        var source=this.Property.GetTable(database);
        return (RowTransferPart)Activator.CreateInstance(type.MakeGenericType(this.Property.Property.PropertyType.GenericTypeArguments),
            BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public|BindingFlags.DoNotWrapExceptions,null,[this.Name,source],null)!;
    }
}
/// <summary>受け渡す表1つの、行の読み書きと照合。</summary>
internal abstract class RowTransferPart{
    /// <summary>宣言のプロパティが返した物。実行時に作った表では、DB の中の表を分けて数えるときに使わないので null。</summary>
    internal abstract object? Source{get;}
    internal abstract long Count{get;}
    internal abstract void Export(RowFileWriter writer);
    /// <param name="snapshot"><see cref="RowTransferDeclaration.IsSnapshot"/> の表だけが使う。</param>
    internal abstract void Import(RowFileReader reader,DatabaseContainer.UnpublishedSnapshotBuilder? snapshot,CancellationToken cancellation);
    /// <summary>途中まで入れた行を消し、最初から入れ直せるようにする。</summary>
    internal abstract void Clear(DatabaseContainer.UnpublishedSnapshotBuilder? snapshot);
    internal abstract void Verify(RowFileReader reader,CancellationToken cancellation);
}
internal abstract class RowTransferPart<TRecord>(string name):RowTransferPart{
    protected string Name=>name;
    protected abstract IEnumerable<TRecord> Rows{get;}
    protected abstract void Add(TRecord row,DatabaseContainer.UnpublishedSnapshotBuilder? snapshot);
    /// <summary>同じ行が DB にあるか。値は、書き出す形のバイトで比べる。</summary>
    protected abstract bool HasSame(TRecord row);
    internal override void Export(RowFileWriter writer){
        foreach(var row in this.Rows){
            var value=row;
            writer.Write(name,RowTransfer.Serializer<TRecord>.Serialize(ref value));
        }
        var count=this.Count;
        if(writer.Rows!=count){
            throw new InvalidDataException($"表 {name} の行数は {count} ですが、{writer.Rows} 行を読み出しました。");
        }else{
        }
    }
    internal override void Import(RowFileReader reader,DatabaseContainer.UnpublishedSnapshotBuilder? snapshot,CancellationToken cancellation){
        while(this.Read(reader,cancellation,out var row)){
            this.Add(row,snapshot);
        }
    }
    internal override void Verify(RowFileReader reader,CancellationToken cancellation){
        while(this.Read(reader,cancellation,out var row)){
            if(!this.HasSame(row)){
                throw new InvalidDataException($"表 {name} の {reader.Rows} 行目が、開き直した DB の行と一致しません。");
            }else{
            }
        }
        var count=this.Count;
        if(reader.Rows!=count){
            throw new InvalidDataException($"表 {name} の書き出した行数は {reader.Rows} ですが、開き直した DB の行数は {count} です。");
        }else{
        }
    }
    private protected bool Read(RowFileReader reader,CancellationToken cancellation,out TRecord row)=>Read(name,reader,cancellation,out row);
    internal static bool Read(string name,RowFileReader reader,CancellationToken cancellation,out TRecord row){
        cancellation.ThrowIfCancellationRequested();
        if(!reader.Read(out var bytes)){
            row=default!;
            return false;
        }else{
        }
        try{
            row=RowTransfer.Serializer<TRecord>.Deserialize(bytes);
            return true;
        }catch(Exception error) when(error is not OutOfMemoryException){
            // 壊れたバイトは、日時の範囲外など、型ごとに違う例外になる
            throw new InvalidDataException($"表 {name} の {reader.Rows} 行目を読めません。",error);
        }
    }
    protected static bool Same(TRecord actual,TRecord expected)=>
        RowTransfer.Serializer<TRecord>.Serialize(ref actual).SequenceEqual(RowTransfer.Serializer<TRecord>.Serialize(ref expected));
    protected DatabaseContainer.UnpublishedSnapshotBuilder Snapshot(DatabaseContainer.UnpublishedSnapshotBuilder? snapshot)=>
        snapshot??throw new InvalidOperationException($"表 {name} は、まだ公開していない新しい DB にだけ入れられます。");
}
internal sealed class KeyedTablePart<TKey,TRecord>(string name,StoredTable<TKey,TRecord> table):RowTransferPart<TRecord>(name) where TKey:struct where TRecord:struct{
    internal override object Source=>table;
    internal override long Count=>table.LongCount;
    protected override IEnumerable<TRecord> Rows=>table;
    protected override void Add(TRecord row,DatabaseContainer.UnpublishedSnapshotBuilder? snapshot)=>this.Snapshot(snapshot).Insert(table,row);
    internal override void Clear(DatabaseContainer.UnpublishedSnapshotBuilder? snapshot)=>this.Snapshot(snapshot).Clear(table);
    protected override bool HasSame(TRecord row){
        // 取り込むときに表が値をそろえるので、同じ形にして比べる
        var expected=StoredValue<TRecord>.Normalize(row);
        return table.TryGetValue(table.RecordKey(expected),out var actual)&&Same(actual,expected);
    }
}
internal sealed class TablePart<TRecord>(string name,StoredTable<TRecord> table):RowTransferPart<TRecord>(name) where TRecord:notnull{
    internal override object Source=>table;
    internal override long Count=>table.LongCount;
    protected override IEnumerable<TRecord> Rows=>table;
    protected override void Add(TRecord row,DatabaseContainer.UnpublishedSnapshotBuilder? snapshot)=>this.Snapshot(snapshot).Insert(table,row);
    internal override void Clear(DatabaseContainer.UnpublishedSnapshotBuilder? snapshot)=>this.Snapshot(snapshot).Clear(table);
    // 行の全体がキーなので、見つかれば値も同じ
    protected override bool HasSame(TRecord row)=>table.Contains(StoredValue<TRecord>.NormalizeStruct(row));
}
internal abstract class DirectSetPart<TRecord>(string name):RowTransferPart<TRecord>(name){
    private const int ClearBatch=4096;
    protected abstract bool TryAdd(TRecord row);
    protected abstract void Remove(TRecord row);
    protected override void Add(TRecord row,DatabaseContainer.UnpublishedSnapshotBuilder? snapshot){
        if(!this.TryAdd(row)){
            throw new InvalidDataException($"取引を通さない表 {this.Name} の行が重複しています。");
        }else{
        }
    }
    internal override void Clear(DatabaseContainer.UnpublishedSnapshotBuilder? snapshot){
        // 列挙している間は表が使用中になるので、少しずつ取り出してから消す
        while(this.Rows.Take(ClearBatch).ToArray() is {Length:>0} rows){
            foreach(var row in rows){
                this.Remove(row);
            }
        }
    }
}
internal sealed class KeyedSetPart<TKey,TRecord>(string name,Set<TKey,TRecord> set):DirectSetPart<TRecord>(name) where TRecord:IRecord<TKey>{
    internal override object Source=>set;
    internal override long Count=>set.LongCount;
    protected override IEnumerable<TRecord> Rows=>set;
    protected override bool TryAdd(TRecord row)=>set.Add(row);
    protected override void Remove(TRecord row)=>_=set.RemoveKey(row.Key);
    protected override bool HasSame(TRecord row)=>set.TryGetValue(row.Key,out var actual)&&Same(actual,row);
}
internal sealed class SetPart<TRecord>(string name,Set<TRecord> set):DirectSetPart<TRecord>(name) where TRecord:notnull{
    internal override object Source=>set;
    internal override long Count=>set.LongCount;
    protected override IEnumerable<TRecord> Rows=>set;
    protected override bool TryAdd(TRecord row)=>set.Add(row);
    protected override void Remove(TRecord row)=>_=set.Remove(row);
    protected override bool HasSame(TRecord row)=>set.Contains(row);
}
internal abstract class RuntimeSqlPart<TRecord>(string name):RowTransferPart<TRecord>(name){
    internal override object? Source=>null;
    // 1つの取引で入れるので、途中で失敗すれば何も残らない
    internal override void Clear(DatabaseContainer.UnpublishedSnapshotBuilder? snapshot){
    }
    protected override void Add(TRecord row,DatabaseContainer.UnpublishedSnapshotBuilder? snapshot)=>throw new NotSupportedException();
    protected IEnumerable<TRecord> ReadAll(RowFileReader reader,CancellationToken cancellation){
        while(this.Read(reader,cancellation,out var row)){
            yield return row;
        }
    }
}
/// <summary>実行時に作った表の定義。行型 DLL は、取り込む版で作り直すので渡さない。</summary>
internal sealed class RuntimeCatalogPart(string name,RuntimeSqlCatalog catalog):RuntimeSqlPart<RuntimeCatalogRecord>(name){
    private Dictionary<long,RuntimeCatalogRecord>? saved;
    internal override long Count=>this.Rows.LongCount();
    protected override IEnumerable<RuntimeCatalogRecord> Rows=>catalog.ReadPortableCatalog();
    internal override void Import(RowFileReader reader,DatabaseContainer.UnpublishedSnapshotBuilder? snapshot,CancellationToken cancellation)=>
        catalog.ImportPortableCatalog(this.ReadAll(reader,cancellation),cancellation);
    protected override bool HasSame(RuntimeCatalogRecord row){
        this.saved??=this.Rows.ToDictionary(static item=>item.Key.Id);
        return this.saved.TryGetValue(row.Key.Id,out var actual)&&Same(actual,row);
    }
}
internal sealed class RuntimeRowsPart(string name,RuntimeSqlCatalog catalog):RuntimeSqlPart<RuntimeRowRecord>(name){
    internal override long Count=>this.Rows.LongCount();
    protected override IEnumerable<RuntimeRowRecord> Rows=>catalog.ReadPortableRows();
    internal override void Import(RowFileReader reader,DatabaseContainer.UnpublishedSnapshotBuilder? snapshot,CancellationToken cancellation)=>
        catalog.ImportPortableRows(this.ReadAll(reader,cancellation),cancellation);
    protected override bool HasSame(RuntimeRowRecord row)=>catalog.TryReadPortableRow(row.Key,out var actual)&&Same(actual,row);
}
