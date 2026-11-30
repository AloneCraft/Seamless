using System.Reflection;
using System.Runtime.ExceptionServices;
using Seamless.Collections.Tsavorite;
using Seamless.Database.Rdbms;
using Tsavorite.core;

namespace Seamless.Database.Transfer;

/// <summary>
/// 取り込み元(SQL Server・CSV など)の行を、生成したコンテナへまとめて入れる。
/// 1つの取引に全部を入れると、変更の記録(WAL)の1回分の上限を超える(大きな DB は入らない)。そこで、
/// まだ公開していない新しい領域へ書き、全部の行を入れてから外部キーなどの関係をまとめて検査して公開する。
/// 途中で失敗したら公開しない(全部入るか、何も入らないか)。
/// </summary>
public static class GeneratedDatabaseLoader{
    /// <summary>
    /// 取り込み先の新しい DB の設定。表ごとの保存の大きさ(<paramref name="tableStorage"/>)と、
    /// 表を開く際に確保する索引、ログページと管理領域を含めて、DB のメモリ上限を決める。
    /// </summary>
    public static DatabaseContainerOptions Options(string directory,IReadOnlyList<GeneratedTableBinding> tables,IReadOnlyDictionary<string,DatabaseTableStorageOptions> tableStorage){
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);ArgumentNullException.ThrowIfNull(tables);ArgumentNullException.ThrowIfNull(tableStorage);
        return DatabaseContainerOptions.OnStorage(directory) with{
            // 公開前の領域へまとめて書くには、canonical の保存形式が要る(DatabaseContainer.BeginUnpublishedSnapshot)。
            RecordSerialization=DatabaseRecordSerialization.CanonicalV1,
            // 表の既定分と取引などの作業領域には余裕を残す。測った索引の大きさは行数に応じて増える。
            ManagedMemoryLimitBytes=MemoryLimit(tables.Count,tableStorage.Values),
            TableStorage=tableStorage,
        };
    }

    internal static long MemoryLimit(int tableCount,IEnumerable<DatabaseTableStorageOptions> tableStorage){
        const long perTableAllowance=16L<<20;
        const long sectorBytes=4096;
        var measured=tableStorage.Sum(static storage=>{
            var indexBytes=checked(storage.IndexSize*KVSettings.HashBucketSizeBytes);
            return TsavoriteMemoryAccounting.Required(indexBytes,TsavoriteMemoryAccounting.OverflowBytes(0,indexBytes),storage.MemorySize,storage.PageSize,sectorBytes,2);
        });
        return Math.Max(256L<<20,checked((64L<<20)+tableCount*perTableAllowance+measured));
    }

    /// <summary>
    /// 新しい(まだ何も書いていない)DB へ、<paramref name="tables"/> の表を取り込み元から入れ、公開する。表ごとの件数を返す。
    /// </summary>
    public static IReadOnlyDictionary<string,long> Load(DatabaseContainer database,IReadOnlyList<GeneratedTableBinding> tables,IDatabaseImportSource source,IProgress<GeneratedTableLoadProgress>? progress=null,CancellationToken cancellationToken=default){
        ArgumentNullException.ThrowIfNull(database);ArgumentNullException.ThrowIfNull(tables);ArgumentNullException.ThrowIfNull(source);
        var counts=new Dictionary<string,long>(StringComparer.Ordinal);
        using var snapshot=database.BeginUnpublishedSnapshot();
        foreach(var binding in tables){
            cancellationToken.ThrowIfCancellationRequested();
            var table=TableObject(database,binding.ObjectName);
            var types=table.GetType().GetGenericArguments();
            var load=table.GetType().IsGenericType&&table.GetType().GetGenericTypeDefinition()==typeof(StoredTable<>)
                ?nameof(LoadFullRowTable):nameof(LoadTable);
            var method=typeof(GeneratedDatabaseLoader).GetMethod(load,BindingFlags.Static|BindingFlags.NonPublic)!.MakeGenericMethod(types);
            try{
                counts[binding.ObjectName]=(long)method.Invoke(null,[table,binding.ObjectName,source,snapshot,progress,cancellationToken])!;
            }catch(TargetInvocationException error)when(error.InnerException is OperationCanceledException canceled){
                ExceptionDispatchInfo.Capture(canceled).Throw();
                throw;
            }catch(TargetInvocationException error)when(error.InnerException is not null){
                // どの表で失敗したかを、利用者が分かるように付ける。元の例外は中に残す。
                throw new InvalidOperationException($"表 '{binding.ObjectName}' の取り込みに失敗しました: {error.InnerException.Message}",error.InnerException);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        snapshot.Complete();
        return counts;
    }

    private static long LoadTable<TKey,TRow>(object table,string name,IDatabaseImportSource source,DatabaseContainer.UnpublishedSnapshotBuilder snapshot,IProgress<GeneratedTableLoadProgress>? progress,CancellationToken cancellationToken) where TKey:struct where TRow:struct{
        var typed=(Table<TKey,TRow>)table;
        return LoadRows<TRow>(name,source,progress,cancellationToken,row=>snapshot.Insert(typed,row));
    }

    private static long LoadFullRowTable<TRow>(object table,string name,IDatabaseImportSource source,DatabaseContainer.UnpublishedSnapshotBuilder snapshot,IProgress<GeneratedTableLoadProgress>? progress,CancellationToken cancellationToken) where TRow:notnull{
        var typed=(Table<TRow>)table;
        return LoadRows<TRow>(name,source,progress,cancellationToken,row=>snapshot.Insert(typed,row));
    }

    private static long LoadRows<TRow>(string name,IDatabaseImportSource source,IProgress<GeneratedTableLoadProgress>? progress,
        CancellationToken cancellationToken,Action<TRow> insert){
        long count=0;
        foreach(var row in source.ReadTable<TRow>(new(name))){
            cancellationToken.ThrowIfCancellationRequested();
            insert(row);count=checked(count+1);
            if(progress is not null&&count%10_000==0){progress.Report(new(name,count,false));}
        }
        progress?.Report(new(name,count,true));
        return count;
    }

    // 表の束縛の名前(「スキーマ.表」)をたどって、コンテナの表を得る。
    private static object TableObject(DatabaseContainer database,string path){
        object current=database;
        foreach(var segment in path.Split('.')){
            var property=current.GetType().GetProperty(segment,BindingFlags.Instance|BindingFlags.Public)??throw new MissingMemberException(current.GetType().FullName,segment);
            current=property.GetValue(current)??throw new InvalidDataException($"表 '{path}' をたどる途中の '{segment}' が null です。");
        }
        return current is IRelationStorage relation?relation.BackingTable:current;
    }
}

/// <summary>取り込みの進み具合。<paramref name="Completed"/> はその表を読み終えたか。</summary>
public sealed record GeneratedTableLoadProgress(string Table,long Rows,bool Completed);
