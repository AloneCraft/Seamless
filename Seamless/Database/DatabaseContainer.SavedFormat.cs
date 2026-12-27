using System.Reflection;
using Seamless.Collections;
using Seamless.Collections.Serializers;
using Seamless.Execution.Codecs;
using ExecutionStore=global::Seamless.Execution.Store;
namespace Seamless.Database;
// 設計：Document/refactoring-designs/20261226-版が変わったときのDBの移行.md の4章
public abstract partial class DatabaseContainer{
    /// <summary>保存先のファイルを変える前に、開いてよい版かを確かめる。</summary>
    private void CheckSavedStores(){
        if(this.Options.StorageMode!=DatabaseStorageMode.Storage){
            return;
        }else{
        }
        var root=this.ResolveStorageRoot();
        Dictionary<string,Type>? tables=null;
        foreach(var store in new[]{"store-v2","store-mvcc-v1",DirectSetDirectoryName}){
            ExecutionStore.CheckSaved(Path.Combine(root,store),name=>{
                tables??=DatabaseTableDeclaration.ReadAllStoredCollections(this.GetType()).ToDictionary(static table=>table.Path,static table=>table.Property.PropertyType,StringComparer.Ordinal);
                if(tables.TryGetValue(name,out var table)){
                    return DeclaredShape(table,this.Options.RecordSerialization,this.Options.TransactionHistory is not null);
                }else{
                    // 全文検索の索引のように宣言にない表は、開くときに確かめる
                    return null;
                }
            });
        }
    }
    /// <summary>
    /// 別の版、OS、CPU で作ったオンラインバックアップのデータを、開く前に見本で確かめる。形が違えば <see cref="InvalidDataException"/>。
    /// 戻り値は、見本では確かめられないものの説明。空でなければ、開いてはいけない。ファイルには触らない。
    /// </summary>
    /// <param name="database">バックアップの中の DLL から読んだ、DB の型。</param>
    /// <param name="root">バックアップの中の、DB のデータのフォルダー。</param>
    /// <param name="mark">管理サーバーがデータのフォルダーに置く、世代の印のファイルの名前。</param>
    /// <param name="otherOperatingSystem">保存したときと OS が違うか。</param>
    internal static List<string> CheckBackupSamples(Type database,string root,string mark,bool otherOperatingSystem){
        var unknown=new List<string>();
        // 見本があるのは store-v2 の中の表だけ。wal-v2 は、自分の形式の番号と、表と同じ書き方の印を、読むときに確かめる
        foreach(var path in Directory.EnumerateFileSystemEntries(root).Order(StringComparer.Ordinal)){
            var name=Path.GetFileName(path);
            if(name is not("store-v2" or "wal-v2")&&name!=mark){
                unknown.Add($"データのフォルダーの {name}");
            }else{
            }
        }
        var tables=DatabaseTableDeclaration.ReadAllStoredCollections(database).ToDictionary(static table=>table.Path,static table=>table.Property.PropertyType,StringComparer.Ordinal);
        var names=ExecutionStore.CheckSamples(Path.Combine(root,"store-v2"),name=>{
            if(tables.TryGetValue(name,out var table)){
                return DeclaredShape(table,DatabaseRecordSerialization.CanonicalV1,versioned:false);
            }else{
                return null;
            }
        });
        // 取引の保存点は行ではなく、自分の形式の番号を持つ。違う番号は開くときに止まる
        unknown.AddRange(names.Where(static name=>name!=SharedCheckpoint.ComponentName).Select(static name=>$"表 {name}"));
        foreach(var (name,table) in tables){
            foreach(var column in table.GetGenericArguments()[^1].GetProperties(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance)){
                if(column.IsDefined(typeof(ComputedColumnAttribute))){
                    unknown.Add($"計算して保存した列 {name}.{column.Name} の計算の結果");
                }else if(otherOperatingSystem&&column.IsDefined(typeof(CollationAttribute))){
                    unknown.Add($"列 {name}.{column.Name} の文字の並べ方");
                }else{
                }
            }
        }
        return unknown;
    }
    private static RowShape DeclaredShape(Type table,DatabaseRecordSerialization serialization,bool versioned){
        var definition=table.GetGenericTypeDefinition();
        var types=table.GetGenericArguments();
        if(definition==typeof(Set<,>)||definition==typeof(Set<>)){
            return (RowShape)typeof(RowShape).GetMethod(nameof(RowShape.Of),types.Length,BindingFlags.Static|BindingFlags.NonPublic,null,[],null)!.MakeGenericMethod(types).Invoke(null,BindingFlags.DoNotWrapExceptions,null,null,null)!;
        }else{
            return (RowShape)typeof(DatabaseContainer).GetMethod(nameof(TableShape),types.Length,BindingFlags.Static|BindingFlags.NonPublic,null,[typeof(DatabaseRecordSerialization),typeof(bool)],null)!.MakeGenericMethod(types).Invoke(null,BindingFlags.DoNotWrapExceptions,null,[serialization,versioned],null)!;
        }
    }
    private RowShape TableShape<TKey,TRecord>()=>TableShape<TKey,TRecord>(this.Options.RecordSerialization,this.Options.TransactionHistory is not null);
    private RowShape TableShape<TRecord>()=>TableShape<TRecord>(this.Options.RecordSerialization,this.Options.TransactionHistory is not null);
    private static RowShape TableShape<TKey,TRecord>(DatabaseRecordSerialization serialization,bool versioned)=>serialization switch{
        DatabaseRecordSerialization.CanonicalV1=>RowShape.With<TKey,SqlServer.Functions.SqlServerUdtBinary.StoreSerializer<TKey>,TRecord,SqlServer.Functions.SqlServerUdtBinary.StoreSerializer<TRecord>>(),
        DatabaseRecordSerialization.RecordGraphV1=>RowShape.With<TKey,RecordGraphSerializer<TKey>,TRecord,RecordGraphSerializer<TRecord>>(),
        _=>RowShape.Of<TKey,TRecord>()
    };
    /// <summary>キーのない表。版の履歴を持つ保存では、行の全体をキーとしても書く。</summary>
    private static RowShape TableShape<TRecord>(DatabaseRecordSerialization serialization,bool versioned){
        if(versioned){
            return TableShape<TRecord,TRecord>(serialization,versioned);
        }else{
            return serialization switch{
                DatabaseRecordSerialization.CanonicalV1=>RowShape.KeyWith<TRecord,SqlServer.Functions.SqlServerUdtBinary.StoreSerializer<TRecord>>(),
                DatabaseRecordSerialization.RecordGraphV1=>RowShape.KeyWith<TRecord,RecordGraphSerializer<TRecord>>(),
                _=>RowShape.Of<TRecord>()
            };
        }
    }
}
