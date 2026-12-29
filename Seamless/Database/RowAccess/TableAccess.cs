using System.ComponentModel;

namespace Seamless.Database;

/// <summary>
/// 生成器が DB の表ごとに作る、型付きの入口。DLL を読んだ側は <see cref="DatabaseContainer.__TableAccess"/> から1つ選び、
/// <see cref="Accept{TResult}"/> へ型付きの処理を渡す。行の型を実行時に調べたり、値を object で運んだりしない。
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class TableAccess{
    private protected TableAccess(string path,RowFieldInfo[] columns,RowFieldInfo[] keyColumns){
        this.Path=path;
        this.Columns=columns;
        this.KeyColumns=keyColumns;
    }
    /// <summary>DB の入口からの経路(dbo.Items など)。</summary>
    public string Path{get;}
    public RowFieldInfo[] Columns{get;}
    public RowFieldInfo[] KeyColumns{get;}
    /// <summary>取引を通さない表か。</summary>
    public virtual bool IsDirectSet=>false;
    internal abstract TResult Accept<TResult>(DatabaseContainer database,ITableVisitor<TResult> visitor);
    private protected abstract object Open(DatabaseContainer database);

    /// <summary>宣言された表を開く処理。生成した入口があればそれを使い、プロパティをたどらない。</summary>
    internal static Func<DatabaseContainer,object> Opener(DatabaseContainer database,DatabaseTableDeclaration declaration)=>
        database.__TableAccess.FirstOrDefault(access=>access.Path==declaration.Path) is{} access?access.Open:declaration.GetTable;

    public static TableAccess Table<TKey,TRecord,TKeyIO,TRecordIO>(string path,Func<DatabaseContainer,Table<TKey,TRecord>> open)
        where TKey:struct where TRecord:struct where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord> =>
        new KeyedAccess<TKey,TRecord,TKeyIO,TRecordIO>(path,open);
    public static TableAccess Relation<TKey,TRecord,TKeyIO,TRecordIO>(string path,Func<DatabaseContainer,Relation<TKey,TRecord>> open)
        where TKey:struct where TRecord:struct where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord> =>
        new KeyedAccess<TKey,TRecord,TKeyIO,TRecordIO>(path,database=>open(database).Backing);
    public static TableAccess Table<TRecord,TRecordIO>(string path,Func<DatabaseContainer,Table<TRecord>> open)
        where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord> =>new KeylessAccess<TRecord,TRecordIO>(path,open);
    public static TableAccess Relation<TRecord,TRecordIO>(string path,Func<DatabaseContainer,Relation<TRecord>> open)
        where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord> =>new KeylessAccess<TRecord,TRecordIO>(path,database=>open(database).Backing);
    public static TableAccess Set<TKey,TRecord,TKeyIO,TRecordIO>(string path,Func<DatabaseContainer,Set<TKey,TRecord>> open)
        where TRecord:global::Seamless.Collections.IRecord<TKey> where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord> =>
        new KeyedSetAccess<TKey,TRecord,TKeyIO,TRecordIO>(path,open);
    public static TableAccess Set<TRecord,TRecordIO>(string path,Func<DatabaseContainer,Set<TRecord>> open)
        where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord> =>new KeylessSetAccess<TRecord,TRecordIO>(path,open);

    private sealed class KeyedAccess<TKey,TRecord,TKeyIO,TRecordIO>(string path,Func<DatabaseContainer,Table<TKey,TRecord>> open):TableAccess(path,TRecordIO.Columns,TKeyIO.Columns)
        where TKey:struct where TRecord:struct where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord>{
        internal override TResult Accept<TResult>(DatabaseContainer database,ITableVisitor<TResult> visitor)=>
            visitor.Table<TKey,TRecord,TKeyIO,TRecordIO>(this,(StoredTable<TKey,TRecord>)open(database));
        private protected override object Open(DatabaseContainer database)=>open(database);
    }
    private sealed class KeylessAccess<TRecord,TRecordIO>(string path,Func<DatabaseContainer,Table<TRecord,TRecord>> open):TableAccess(path,TRecordIO.Columns,TRecordIO.Columns)
        where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord>{
        internal override TResult Accept<TResult>(DatabaseContainer database,ITableVisitor<TResult> visitor)=>
            visitor.Table<TRecord,TRecordIO>(this,(StoredTable<TRecord>)open(database));
        private protected override object Open(DatabaseContainer database)=>open(database);
    }
    private sealed class KeyedSetAccess<TKey,TRecord,TKeyIO,TRecordIO>(string path,Func<DatabaseContainer,Set<TKey,TRecord>> open):TableAccess(path,TRecordIO.Columns,TKeyIO.Columns)
        where TRecord:global::Seamless.Collections.IRecord<TKey> where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord>{
        public override bool IsDirectSet=>true;
        internal override TResult Accept<TResult>(DatabaseContainer database,ITableVisitor<TResult> visitor)=>
            visitor.Set<TKey,TRecord,TKeyIO,TRecordIO>(this,open(database));
        private protected override object Open(DatabaseContainer database)=>open(database);
    }
    private sealed class KeylessSetAccess<TRecord,TRecordIO>(string path,Func<DatabaseContainer,Set<TRecord>> open):TableAccess(path,TRecordIO.Columns,TRecordIO.Columns)
        where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord>{
        public override bool IsDirectSet=>true;
        internal override TResult Accept<TResult>(DatabaseContainer database,ITableVisitor<TResult> visitor)=>
            visitor.Set<TRecord,TRecordIO>(this,open(database));
        private protected override object Open(DatabaseContainer database)=>open(database);
    }
}

/// <summary>表の種類ごとに、型の分かった表を受け取る処理。</summary>
internal interface ITableVisitor<TResult>{
    TResult Table<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,StoredTable<TKey,TRecord> table)
        where TKey:struct where TRecord:struct where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord>;
    TResult Table<TRecord,TRecordIO>(TableAccess access,StoredTable<TRecord> table)
        where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord>;
    TResult Set<TKey,TRecord,TKeyIO,TRecordIO>(TableAccess access,Set<TKey,TRecord> set)
        where TRecord:global::Seamless.Collections.IRecord<TKey> where TKeyIO:struct,IRowIO<TKey> where TRecordIO:struct,IRowIO<TRecord>;
    TResult Set<TRecord,TRecordIO>(TableAccess access,Set<TRecord> set)
        where TRecord:notnull where TRecordIO:struct,IRowIO<TRecord>;
}

public abstract partial class DatabaseContainer{
    /// <summary>生成器が作る、表ごとの型付きの入口。生成前は空。</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public virtual IReadOnlyList<TableAccess> __TableAccess=>[];
}
