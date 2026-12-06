using System.Collections.Concurrent;
using System.Reflection;
using Seamless.Collections.Tsavorite;
using Tsavorite.core;
namespace Seamless.Database;

public abstract class DatabaseSchema {
    private readonly DatabaseContainer database;

    protected DatabaseSchema(DatabaseContainer database) {
        ArgumentNullException.ThrowIfNull(database);
        this.database=database;
        this.Name=NameOf(this.GetType());
    }

    /// <summary>スキーマの名前。<see cref="SqlNameAttribute"/> があればその名前、無ければ型名。スキーマは1段だけ。</summary>
    public string Name { get; }

    // 型ごとに一度だけ名前を読む(DatabaseNames が覚える)。2回目からはリフレクションを使わない。
    internal static string NameOf(Type schemaType)=>DatabaseNames.Of(schemaType);
    /// <summary>このスキーマを持つ DB。自動で宣言したビュー・関数の入口がスキーマから DB をたどるために公開する。</summary>
    public DatabaseContainer Database=>this.database;

    protected StoredTable<TRecord> Table<TRecord>([CallerMemberName] string name="")
        where TRecord:notnull=>
        this.database.GetTable<TRecord>($"{this.Name}.{name}");

    protected StoredTable<TKey,TRecord> Table<TKey,TRecord>(
        Func<TRecord,TKey> keySelector,
        [CallerMemberName] string name="")
        where TKey:struct
        where TRecord:struct=>this.database.GetTable(keySelector,$"{this.Name}.{name}");

    protected Relation<TRecord> Relation<TRecord>([CallerMemberName] string name="") where TRecord:notnull=>
        this.database.GetRelation<TRecord>($"{this.Name}.{name}");

    protected Relation<TKey,TRecord> Relation<TKey,TRecord>(Func<TRecord,TKey> keySelector,[CallerMemberName] string name="")
        where TKey:struct where TRecord:struct=>this.database.GetRelation(keySelector,$"{this.Name}.{name}");

    protected static void AssignRelation<TKey,TRecord>(Relation<TKey,TRecord> target,Relation<TKey,TRecord> value) where TKey:notnull=>
        target.Backing.Assign(RelationAdmission.Admit(value.Backing));

    protected MaterializedView<TKey,TRecord> MaterializedView<TKey,TRecord>(
        Func<TRecord,TKey> keySelector,
        [CallerMemberName] string name="")
        where TKey:struct
        where TRecord:struct=>this.database.GetMaterializedView(keySelector,$"{this.Name}.{name}");

    protected StoredProcedure<TResult> StoredProcedure<TResult>(
        Func<TResult> definition,
        [CallerMemberName] string name="")=>
        this.database.CreateStoredProcedure(definition,$"{this.Name}.{name}");
}
