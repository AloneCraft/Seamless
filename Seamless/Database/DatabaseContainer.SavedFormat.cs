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
                    return this.DeclaredShape(table);
                }else{
                    // 全文検索の索引のように宣言にない表は、開くときに確かめる
                    return null;
                }
            });
        }
    }
    private RowShape DeclaredShape(Type table){
        var definition=table.GetGenericTypeDefinition();
        var types=table.GetGenericArguments();
        if(definition==typeof(Set<,>)||definition==typeof(Set<>)){
            return (RowShape)typeof(RowShape).GetMethod(nameof(RowShape.Of),types.Length,BindingFlags.Static|BindingFlags.NonPublic,null,[],null)!.MakeGenericMethod(types).Invoke(null,BindingFlags.DoNotWrapExceptions,null,null,null)!;
        }else{
            return (RowShape)typeof(DatabaseContainer).GetMethod(nameof(TableShape),types.Length,BindingFlags.Instance|BindingFlags.NonPublic,null,[],null)!.MakeGenericMethod(types).Invoke(this,BindingFlags.DoNotWrapExceptions,null,null,null)!;
        }
    }
    private RowShape TableShape<TKey,TRecord>()=>this.Options.RecordSerialization switch{
        DatabaseRecordSerialization.CanonicalV1=>RowShape.With<TKey,SqlServer.Functions.SqlServerUdtBinary.StoreSerializer<TKey>,TRecord,SqlServer.Functions.SqlServerUdtBinary.StoreSerializer<TRecord>>(),
        DatabaseRecordSerialization.RecordGraphV1=>RowShape.With<TKey,RecordGraphSerializer<TKey>,TRecord,RecordGraphSerializer<TRecord>>(),
        _=>RowShape.Of<TKey,TRecord>()
    };
    /// <summary>キーのない表。版の履歴を持つ保存では、行の全体をキーとしても書く。</summary>
    private RowShape TableShape<TRecord>(){
        if(this.Options.TransactionHistory is not null){
            return this.TableShape<TRecord,TRecord>();
        }else{
            return this.Options.RecordSerialization switch{
                DatabaseRecordSerialization.CanonicalV1=>RowShape.KeyWith<TRecord,SqlServer.Functions.SqlServerUdtBinary.StoreSerializer<TRecord>>(),
                DatabaseRecordSerialization.RecordGraphV1=>RowShape.KeyWith<TRecord,RecordGraphSerializer<TRecord>>(),
                _=>RowShape.Of<TRecord>()
            };
        }
    }
}
