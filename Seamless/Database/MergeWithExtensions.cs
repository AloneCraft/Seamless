using System.Reflection;
using System.Runtime.CompilerServices;
using Seamless.Collections.Persisted;
using Seamless.Collections.Tsavorite;
using Tsavorite.core;
using Seamless.Database;
using Seamless.Execution;
using Seamless.Transactions.Collections;

namespace Seamless.Linq;

public static class SetMergeWithExtensions {
    /// <summary>
    /// 複数入力と照合し、存在すれば更新、存在しなければ作成を一括実行する。
    /// 照合・追加・更新の判定は呼び出し開始時の状態で固定され、循環キー置換を許容し、呼出単位の原子性を保証する。
    /// </summary>
    public static (long Updated, long Changed, long Added) MergeRange<TKey, TRecord, TInner, TMatchKey>(
        [UnorderedEnumerable] this Table<TKey, TRecord> outer,
        IEnumerable<TInner> inner,
        Func<TRecord, TMatchKey> outerKeySelector,
        Func<TInner, TMatchKey> innerKeySelector,
        Func<TMatchKey, TInner, TRecord> create,
        Func<TRecord, TInner, TRecord> update)
        where TKey : struct
        where TRecord : struct
        where TMatchKey : notnull {
        ArgumentNullException.ThrowIfNull(outer);
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(outerKeySelector);
        ArgumentNullException.ThrowIfNull(innerKeySelector);
        ArgumentNullException.ThrowIfNull(create);
        ArgumentNullException.ThrowIfNull(update);
        // [暗黙の取引] db 側の表を取引の外で使うときは、照合から反映までを1つの暗黙の取引で行う。
        if(outer is StoredTable<TKey,TRecord> stored){
            if(stored.Database.TryWriteImplicitly(stored,collection=>MergeRangeCore(collection,inner,outerKeySelector,innerKeySelector,create,update),out var result)){return result;}
            if(stored.Database.TryGatewayVersionedCollection(stored,true,out var versioned)){
                return versioned.RunRowStatement(()=>MergeRangeCore(outer,inner,outerKeySelector,innerKeySelector,create,update));
            }
            return stored.Database.RunLegacyRowStatement(()=>MergeRangeCore(outer,inner,outerKeySelector,innerKeySelector,create,update));
        }
        if((object)outer is StoredTable<TRecord> fullRow){
            if(fullRow.Database.TryWriteImplicitly(fullRow,collection=>MergeRangeCore(collection,inner,outerKeySelector,innerKeySelector,create,update),out var result)){return result;}
            if(fullRow.Database.TryGatewayVersionedCollection(fullRow,true,out var versioned)){
                return versioned.RunRowStatement(()=>MergeRangeCore(outer,inner,outerKeySelector,innerKeySelector,create,update));
            }
            return fullRow.Database.RunLegacyRowStatement(()=>MergeRangeCore(outer,inner,outerKeySelector,innerKeySelector,create,update));
        }
        return MergeRangeCore(outer,inner,outerKeySelector,innerKeySelector,create,update);
    }

    private static (long Updated, long Changed, long Added) MergeRangeCore<TKey, TRecord, TInner, TMatchKey>(
        [UnorderedEnumerable] Table<TKey, TRecord> outer,IEnumerable<TInner> inner,Func<TRecord, TMatchKey> outerKeySelector,Func<TInner, TMatchKey> innerKeySelector,
        Func<TMatchKey, TInner, TRecord> create,Func<TRecord, TInner, TRecord> update)
        where TKey : struct where TRecord : struct where TMatchKey : notnull {

        using var resources=outer switch{
            TransactionCollection<TKey,TRecord> transactionSource=>transactionSource.CreateQueryScope(),
            StoredTable<TKey,TRecord> keyedSource=>keyedSource.Database.ExecutionResources.CreateChild(),
            _ when (object)outer is StoredTable<TRecord> fullRowSource=>fullRowSource.Database.ExecutionResources.CreateChild(),
            _=>null
        };
        var comparer=EqualityComparer<TKey>.Default;
        var usesBuiltInCodecs=resources is not null&&(!resources.Codecs.HasCustomCodecs||resources.Codecs.UsesRecordGraphSerialization);
        var roundTripsWithDefaultEquality=usesBuiltInCodecs&&MergeValueStorage<TKey>.UsesStableEquality&&resources!.Codecs.CanEncode<TKey>();
        using var keyResources=roundTripsWithDefaultEquality&&resources!.Budget.TemporaryStorageLimitBytes!=0
            ?resources.CreateChild():null;
        // 3つの集合がメモリを同時に保持する間も、計画とキーの復号に使える領域を残す。
        var retainedKeyBytes=keyResources is null?0:Math.Max(1,keyResources.Budget.AvailableMemoryBytes/12);
        using var startingKeys=keyResources is null?null:new BufferedKeys<TKey>(keyResources,comparer,retainedKeyBytes);
        using var replacedKeys=keyResources is null?null:new BufferedKeys<TKey>(keyResources,comparer,retainedKeyBytes);
        var untouchedOriginalKeys=keyResources is null?new global::System.Collections.Generic.HashSet<TKey>(comparer):null;

        // 1. 開始時可視状態のスナップショット取得
        // outer 内で同一 matchKey に同一レコードがある場合は重複除去、異なるレコードがある場合はエラー
        var canBufferMatchKey=usesBuiltInCodecs&&Nullable.GetUnderlyingType(typeof(TMatchKey)) is null&&MergeValueStorage<TMatchKey>.UsesStableEquality;
        var retainedMatchBytes=resources is null?0:Math.Max(256,resources.Budget.AvailableMemoryBytes/12);
        using var outerSnapshot=new MergeLookup<TMatchKey,(TKey Key,TRecord Row)>(resources,retainedMatchBytes,
            canBufferMatchKey&&MergeValueStorage<TKey>.UsesStableEquality&&MergeValueStorage<TRecord>.UsesStableEquality);

        foreach (var row in outer) {
            var mKey = outerKeySelector(row);
            var rowKey = outer.GetKey(row);
            if(startingKeys is null){untouchedOriginalKeys!.Add(rowKey);}
            else if(!startingKeys.Contains(rowKey)){startingKeys.Add(rowKey);}

            if (outerSnapshot.TryGetValue(mKey, out var existing)) {
                if (!EqualityComparer<TRecord>.Default.Equals(existing.Row, row)) {
                    throw new InvalidOperationException($"Duplicate matching key '{mKey}' with different records found in outer table.");
                }
            } else {
                outerSnapshot.Add(mKey,(rowKey,row));
            }
        }

        // 2. inner の重複除去
        // 同一 matchKey に同一レコードは重複除去、異なるレコードはエラー
        using var innerMap=new MergeLookup<TMatchKey,TInner>(resources,retainedMatchBytes,
            canBufferMatchKey&&MergeValueStorage<TInner>.UsesStableEquality);
        foreach (var item in inner) {
            var mKey = innerKeySelector(item);
            if (innerMap.TryGetValue(mKey, out var existingItem)) {
                if (!EqualityComparer<TInner>.Default.Equals(existingItem, item)) {
                    throw new InvalidOperationException($"Duplicate matching key '{mKey}' with different input records found in inner sequence.");
                }
            } else {
                innerMap.Add(mKey,item);
            }
        }

        // 3. 照合・計算・計画作成
        long updatedCount = 0;
        long changedCount = 0;
        long addedCount = 0;

        using var updateBuffer=resources is null?null:new ScopedBufferedSequence<(TKey OldKey,TKey NewKey,TRecord NewRecord)>(resources);
        using var insertBuffer=resources is null?null:new ScopedBufferedSequence<(TKey NewKey,TRecord NewRecord)>(resources);
        var localUpdates=resources is null?new List<(TKey OldKey,TKey NewKey,TRecord NewRecord)>():null;
        var localInserts=resources is null?new List<(TKey NewKey,TRecord NewRecord)>():null;
        // 往復で既定の等価性を維持できない型は符号化前のキーで検査する。
        var retainKeys=resources is not null&&!roundTripsWithDefaultEquality;
        var originalUpdateKeys=retainKeys?new List<TKey>():null;
        var originalInsertKeys=retainKeys?new List<TKey>():null;

        foreach (var (mKey, input) in innerMap.Entries()) {
            if (outerSnapshot.TryGetValue(mKey, out var match)) {
                var (oldKey,existingRecord)=match;
                var nextRecord = update(existingRecord, input);
                var newKey = outer.GetKey(nextRecord);

                updatedCount++;
                var isChanged = !EqualityComparer<TRecord>.Default.Equals(existingRecord, nextRecord);
                if (isChanged || !KeysEqual(outer,oldKey, newKey)) {
                    changedCount++;
                }

                if(updateBuffer is null){localUpdates!.Add((oldKey,newKey,nextRecord));}
                else{updateBuffer.Append((oldKey,newKey,nextRecord));}
                originalUpdateKeys?.Add(newKey);
                if(replacedKeys is null){untouchedOriginalKeys!.Remove(oldKey);}
                else{replacedKeys.Add(oldKey);}
            } else {
                var createdRecord = create(mKey, input);
                var newKey = outer.GetKey(createdRecord);

                addedCount++;
                if(insertBuffer is null){localInserts!.Add((newKey,createdRecord));}
                else{insertBuffer.Append((newKey,createdRecord));}
                originalInsertKeys?.Add(newKey);
            }
        }

        outerSnapshot.Dispose();
        innerMap.Dispose();
        updateBuffer?.Seal();
        insertBuffer?.Seal();
        IEnumerable<(TKey OldKey,TKey NewKey,TRecord NewRecord)> plannedUpdates=updateBuffer is null?localUpdates!:updateBuffer;
        IEnumerable<(TKey NewKey,TRecord NewRecord)> plannedAdds=insertBuffer is null?localInserts!:insertBuffer;

        // 4. 最終主キーの一意性検査（変更対象外の既存行 + 更新/追加後の新キー）
        using(var destinations=keyResources is null?null:new BufferedKeys<TKey>(keyResources,comparer,retainedKeyBytes)){
            foreach(var newKey in originalUpdateKeys as IEnumerable<TKey>??plannedUpdates.Select(static item=>item.NewKey)){
                if(!TryAddDestination(newKey)){
                    throw new InvalidOperationException($"Destination key conflict during MergeRange: key '{newKey}' already exists or is duplicated.");
                }
            }
            foreach(var newKey in originalInsertKeys as IEnumerable<TKey>??plannedAdds.Select(static item=>item.NewKey)){
                if(!TryAddDestination(newKey)){
                    throw new InvalidOperationException($"Destination key conflict during MergeRange: newly added key '{newKey}' already exists or is duplicated.");
                }
            }

            bool TryAddDestination(TKey key){
                if(destinations is null){return untouchedOriginalKeys!.Add(key);}
                if((startingKeys!.Contains(key)&&!replacedKeys!.Contains(key))||destinations.Contains(key)){return false;}
                destinations.Add(key);
                return true;
            }
        }
        startingKeys?.Dispose();
        replacedKeys?.Dispose();
        keyResources?.Dispose();

        if(outer is TransactionCollection<TKey,TRecord> transaction){
            transaction.ApplyMergeRange(updateBuffer!,insertBuffer!);
            return (updatedCount,changedCount,addedCount);
        }
        if(outer is StoredTable<TKey,TRecord> stored){
            if(stored.Database.TryGatewayVersionedCollection(stored,true,out var versioned)){stored.ApplyGatewayMergeRange(versioned,updateBuffer!,insertBuffer!);}
            else{stored.ApplyLegacyMergeRange(updateBuffer!,insertBuffer!);}
            return (updatedCount,changedCount,addedCount);
        }
        if((object)outer is StoredTable<TRecord> fullRow){
            var mergeResources=resources!;
            using var original=new ScopedBufferedSequence<TRecord>(mergeResources);
            using var updated=new ScopedBufferedSequence<TRecord>(mergeResources);
            using var inserted=new ScopedBufferedSequence<TRecord>(mergeResources);
            if(updatedCount!=0){
                var canSpill=mergeResources.Budget.TemporaryStorageLimitBytes!=0&&mergeResources.Codecs.CanEncode<TRecord>();
                // 計画を再列挙するための復号領域を残してから退避を始める。
                var retentionLimit=Math.Max(256,mergeResources.Budget.AvailableMemoryBytes/3);
                var retention=canSpill?mergeResources.Budget.CreateMemoryPool(retentionLimit):null;
                using var replacements=ScopedLookup<TRecord,TRecord>.Create(mergeResources,mergeResources.Codecs.GetEqualityComparer<TRecord>(),
                    allowSpill:canSpill,retentionPool:retention,maxRetention:retentionLimit);
                foreach(var (oldKey,_,row) in plannedUpdates){replacements.Add((TRecord)(object)oldKey,row);}
                updateBuffer!.Dispose();
                fullRow.UpdateRange(replacements.Groups().Select(static group=>group.Key),FindReplacement,(before,after)=>{
                    original.Append(before);
                    updated.Append(after);
                },notifyAfterWrite:false);

                TRecord FindReplacement(TRecord before)=>
                    (replacements.FindGroup(before,out _)??throw new InvalidOperationException("A merge source row has no replacement.")).Single();
            }
            if(addedCount!=0){fullRow.InsertRange(plannedAdds.Select(static item=>item.NewRecord),inserted.Append,notify:false);}
            insertBuffer!.Dispose();
            original.Seal();
            updated.Seal();
            inserted.Seal();
            fullRow.NotifyMergedRows(updated,original,inserted);
            return (updatedCount,changedCount,addedCount);
        }

        // 5. 原子的反映
        // 一時キー削除を先行して行うことで、循環キー置換（1 -> 2, 2 -> 1 等）を安全に実行
        foreach (var (oldKey, _, _) in plannedUpdates) {
            outer.Remove(oldKey);
        }

        foreach (var (_, newKey, newRecord) in plannedUpdates) {
            outer.SetStorageRow(newKey,newRecord);
        }

        foreach (var (newKey, newRecord) in plannedAdds) {
            outer.SetStorageRow(newKey,newRecord);
        }

        return (updatedCount, changedCount, addedCount);
    }

    private sealed class MergeLookup<TMatchKey,TValue>:IDisposable where TMatchKey:notnull{
        private readonly ExecutionScope? resources;
        private readonly long retentionLimit;
        private ScopedLookup<TMatchKey,TValue>? storage;
        private global::System.Collections.Generic.Dictionary<TMatchKey,TValue>? memory;

        internal MergeLookup(ExecutionScope? resources,long retentionLimit,bool roundTrips){
            if(roundTrips&&resources is not null&&resources.Budget.TemporaryStorageLimitBytes!=0&&
                resources.Codecs.CanEncode<TMatchKey>()&&resources.Codecs.CanEncode<TValue>()){
                this.resources=resources;
                this.retentionLimit=retentionLimit;
            }else{
                this.memory=new();
            }
        }

        internal void Add(TMatchKey key,TValue value){
            if(this.memory is{} dictionary){
                dictionary[key]=value;
                return;
            }
            if(this.storage is null){
                var scope=this.resources!;
                var retention=scope.Budget.CreateMemoryPool(this.retentionLimit);
                this.storage=ScopedLookup<TMatchKey,TValue>.Create(scope,EqualityComparer<TMatchKey>.Default,retentionPool:retention,maxRetention:this.retentionLimit);
            }
            this.storage.Add(key,value);
        }

        internal bool TryGetValue(TMatchKey key,out TValue value){
            if(this.memory is{} dictionary){return dictionary.TryGetValue(key,out value!);}
            if(this.storage?.FindGroup(key,out _) is{} group){
                value=group.Single();
                return true;
            }
            value=default!;
            return false;
        }

        internal IEnumerable<KeyValuePair<TMatchKey,TValue>> Entries()=>this.memory is{} dictionary
            ?dictionary
            :this.storage?.Groups().Select(static group=>KeyValuePair.Create(group.Key,group.Single()))??[];

        public void Dispose(){
            this.storage?.Dispose();
            this.storage=null;
            this.memory=null;
        }
    }

    private static class MergeValueStorage<TValue>{
        internal static readonly bool UsesStableEquality=HasStableEquality(typeof(TValue));

        private static bool HasStableEquality(Type type){
            var underlying=Nullable.GetUnderlyingType(type);
            if(underlying is not null){return HasStableEquality(underlying);}
            if(type.IsEnum||type==typeof(Guid)||Type.GetTypeCode(type) is TypeCode.Boolean or TypeCode.Char or
                TypeCode.SByte or TypeCode.Byte or TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64){
                return true;
            }
            if(!type.IsValueType||type.IsExplicitLayout||type.IsDefined(typeof(InlineArrayAttribute),false)){return false;}
            var equatable=typeof(IEquatable<>).MakeGenericType(type);
            var equals=equatable.IsAssignableFrom(type)
                ?type.GetInterfaceMap(equatable).TargetMethods.Single()
                :type.GetMethod(nameof(object.Equals),[typeof(object)])!;
            var hashCode=type.GetMethod(nameof(object.GetHashCode),Type.EmptyTypes)!;
            return equals.IsDefined(typeof(CompilerGeneratedAttribute),false)&&hashCode.IsDefined(typeof(CompilerGeneratedAttribute),false)&&
                type.GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic).All(static field=>HasStableEquality(field.FieldType));
        }
    }

    private static bool KeysEqual<TKey,TRecord>(Table<TKey,TRecord> table,TKey first,TKey second) where TKey:struct where TRecord:struct=>
        table is StoredTable<TKey,TRecord> stored?stored.KeysEqual(first,second):EqualityComparer<TKey>.Default.Equals(first,second);
}
