using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;
using ScopedByteIndex=Seamless.Collections.Persisted.ScopedByteIndex;
using Seamless.Transactions;
using Seamless.Transactions.Collections;

namespace Seamless.Database;

public abstract partial class DatabaseContainer{
    private readonly Dictionary<(string Table,string Name),INativeFullTextIndex> fullTextIndexes=new();
    private readonly HashSet<string> fullTextStores=new(StringComparer.Ordinal);

    /// <summary>表の文字列列に、指定した言語解析を使うネイティブ全文索引を宣言する。</summary>
    protected Table<TKey,TRecord> WithFullTextIndex<TKey,TRecord>(Table<TKey,TRecord> table,string name,
        Expression<Func<TRecord,string?>> column,FullTextAnalysis analysis) where TKey:struct where TRecord:struct{
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if(this.Options.GatewayProfile is not null){throw new NotSupportedException("Native full-text indexes belong to standalone C# databases.");}
        var source=this.FullTextSourceTable(table);
        if(column.Body is not MemberExpression member||member.Expression!=column.Parameters[0]){
            throw new ArgumentException("Declare one string column of the stored row.",nameof(column));
        }

        var version=analysis.Version;
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        version=member.Member.Name+":"+version;
        lock(this.gate){
            if(this.fullTextIndexes.TryGetValue((source.Name,name),out var existing)){
                if(existing.AnalysisVersion!=version){throw new InvalidOperationException("The same full-text name has conflicting declarations.");}
                return table;
            }
            if(this.sharedReady){throw new InvalidOperationException("Declare the full-text index in the table getter before opening transactions.");}
            var keyType=StableFullTextTypeName(typeof(TKey));
            var storeName="$fulltext-v1-"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyType)))[..24];
            this.fullTextStores.Add(storeName);
            var entries=this.GetTable<FullTextEntryKey<TKey>,FullTextEntry<TKey>>(static row=>row.Key,storeName);
            this.sharedCoordinator!.EnableIndexBuildAdmission();
            this.fullTextIndexes.Add((source.Name,name),new NativeFullTextIndex<TKey,TRecord>(source,entries,name,column.Compile(),analysis,version));
        }
        return table;
    }

    /// <summary>既存行から全文索引を作り、確定時に完成した索引を公開する。</summary>
    public async ValueTask RebuildFullTextIndexAsync<TKey,TRecord>(Table<TKey,TRecord> table,string name,
        CancellationToken cancellationToken=default) where TKey:struct where TRecord:struct{
        this.EnsureAvailable();
        this.EnsureSharedReady();
        if(this.ambientTransaction.Value is not null||this.ambientReadSession.Value is not null){
            throw new InvalidOperationException("Finish the current transaction or read session before rebuilding the full-text index.");
        }
        var index=this.GetFullTextIndex(this.FullTextSourceTable(table),name);
        await using var scope=await this.sharedCoordinator!.BeginIndexBuildAsync(cancellationToken).ConfigureAwait(false);
        index.Rebuild(scope,cancellationToken);
        await scope.CommitAsync(ReadOnlyMemory<byte>.Empty,cancellationToken).ConfigureAwait(false);
    }

    /// <summary>現在の解析設定で利用できる索引が保存されているかを返す。</summary>
    public async ValueTask<bool> IsFullTextIndexCurrentAsync<TKey,TRecord>(Table<TKey,TRecord> table,string name,
        CancellationToken cancellationToken=default) where TKey:struct where TRecord:struct{
        var index=this.GetFullTextIndex(this.FullTextSourceTable(table),name);
        await using var scope=await this.BeginReadOnlyTransactionScopeAsync(cancellationToken).ConfigureAwait(false);
        return index.IsCurrent(scope);
    }

    internal IEnumerable<TKey> ReadFullText<TKey,TRecord>(StoredTable<TKey,TRecord> table,
        TransactionCollection<TKey,TRecord>? collection,string name,string? query,FullTextMatch match,CancellationToken cancellationToken)
        where TKey:struct where TRecord:struct{
        var index=this.GetFullTextIndex(table,name);
        if(collection is not null){
            foreach(var key in index.Search(collection.Scope,collection,query,match,cancellationToken)){yield return key;}
            yield break;
        }
        var scope=this.BeginReadOnlyTransactionScopeAsync(cancellationToken).AsTask().GetAwaiter().GetResult();
        try{
            foreach(var key in index.Search(scope,null,query,match,cancellationToken)){yield return key;}
        }finally{scope.DisposeAsync().AsTask().GetAwaiter().GetResult();}
    }

    private StoredTable<TKey,TRecord> FullTextSourceTable<TKey,TRecord>(Table<TKey,TRecord> table)
        where TKey:struct where TRecord:struct{
        if(table is StoredTable<TKey,TRecord> source&&ReferenceEquals(source.Database,this)){return source;}
        throw new InvalidOperationException("Use a declared stored table of this database.");
    }

    private NativeFullTextIndex<TKey,TRecord> GetFullTextIndex<TKey,TRecord>(StoredTable<TKey,TRecord> table,string name)
        where TKey:struct where TRecord:struct{
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock(this.gate){
            if(this.fullTextIndexes.TryGetValue((table.Name,name),out var index)){return (NativeFullTextIndex<TKey,TRecord>)index;}
        }
        throw new ArgumentException("Unknown full-text index on the table: "+name,nameof(name));
    }

    private void UpdateFullTextIndexes(TransactionScope scope){
        foreach(var index in this.fullTextIndexes.Values){
            if(scope.HasTablePlan&&!scope.CanWriteTable(this.ResolveParticipant(index.TableName))){continue;}
            try{index.Apply(scope,this.ambientTransaction.Value);}
            catch{
                if(this.ambientTransaction.Value is{} legacy){legacy.Aborted=true;}
                throw;
            }
        }
    }

    private static string StableFullTextTypeName(Type type){
        if(type.IsConstructedGenericType){
            return StableFullTextTypeName(type.GetGenericTypeDefinition())+"["+string.Join(",",type.GetGenericArguments().Select(StableFullTextTypeName))+"]";
        }
        return type.Assembly.GetName().Name+":"+type.FullName;
    }

    private interface INativeFullTextIndex{
        string AnalysisVersion{get;}
        string TableName{get;}
        string StoreName{get;}
        void Apply(TransactionScope scope,DatabaseTransactionState? legacy);
    }

    private sealed class NativeFullTextIndex<TKey,TRecord>(StoredTable<TKey,TRecord> source,
        StoredTable<FullTextEntryKey<TKey>,FullTextEntry<TKey>> store,string name,Func<TRecord,string?> selectText,
        FullTextAnalysis analysis,string version):INativeFullTextIndex where TKey:struct where TRecord:struct{
        public string AnalysisVersion=>version;
        public string TableName=>source.Name;
        public string StoreName=>store.Name;
        private FullTextEntryKey<TKey> Manifest=>new(source.Name,name,0,"",FullTextEntryKind.Manifest,default);

        private TransactionCollection<FullTextEntryKey<TKey>,FullTextEntry<TKey>> Entries(TransactionScope scope)=>
            source.Database.GetTransactionCollection(scope,store);
        private FullTextTrie<TKey> Trie(TransactionCollection<FullTextEntryKey<TKey>,FullTextEntry<TKey>> entries,long generation)=>
            new(entries,source.Name,name,generation);

        private HashSet<string> Analyze(string? text){
            var terms=new HashSet<string>(StringComparer.Ordinal);
            if(!string.IsNullOrEmpty(text)){
                foreach(var term in analysis.Analyze(text)){
                    if(!string.IsNullOrEmpty(term)){terms.Add(term);}
                }
            }
            return terms;
        }

        private bool TryUsableGeneration(TransactionCollection<FullTextEntryKey<TKey>,FullTextEntry<TKey>> entries,out long generation){
            if(entries.TryGetValue(this.Manifest,out var manifest)&&string.Equals(manifest.AnalysisVersion,version,StringComparison.Ordinal)){
                generation=manifest.PublishedGeneration;
                return true;
            }
            generation=0;
            return false;
        }

        internal bool IsCurrent(TransactionScope scope)=>this.TryUsableGeneration(this.Entries(scope),out _);

        internal void Rebuild(TransactionScope scope,CancellationToken cancellationToken){
            var entries=this.Entries(scope);
            entries.TryGetValue(this.Manifest,out var previous);
            var generation=checked(previous.PublishedGeneration+1);
            var trie=this.Trie(entries,generation);
            var rows=source.Database.GetTransactionCollection(scope,source);
            foreach(var row in rows){
                cancellationToken.ThrowIfCancellationRequested();
                var key=source.RecordKey(row);
                foreach(var term in this.Analyze(selectText(row))){trie.Add(term,key);}
            }
            if(previous.PublishedGeneration>0){this.Trie(entries,previous.PublishedGeneration).Clear(cancellationToken);}
            entries.SetStorageRow(this.Manifest,new(this.Manifest,null,0,null,null,generation,version));
        }

        public void Apply(TransactionScope scope,DatabaseTransactionState? legacy){
            var checkedGeneration=false;
            FullTextTrie<TKey>? trie=null;
            void Visit(TKey key,(bool Found,TRecord Row) before,(bool Found,TRecord Row) after){
                if(!checkedGeneration){
                    checkedGeneration=true;
                    var entries=this.Entries(scope);
                    if(this.TryUsableGeneration(entries,out var generation)){trie=this.Trie(entries,generation);}
                }
                if(trie is null){return;}
                string? oldText=null,newText=null;
                if(before.Found){oldText=selectText(before.Row);}
                if(after.Found){newText=selectText(after.Row);}
                if(string.Equals(oldText,newText,StringComparison.Ordinal)){return;}
                var oldTerms=this.Analyze(oldText);
                var newTerms=this.Analyze(newText);
                foreach(var term in oldTerms){if(!newTerms.Contains(term)){trie.Remove(term,key);}}
                foreach(var term in newTerms){if(!oldTerms.Contains(term)){trie.Add(term,key);}}
            }
            if(legacy is not null){
                if(legacy.Overlays.TryGetValue(source,out var overlay)){((TableTransactionOverlay<TKey,TRecord>)overlay).VisitFinalChanges(Visit);}
            }else{
                source.Database.GetTransactionCollection(scope,source).VisitFinalChanges(Visit);
            }
        }

        internal IEnumerable<TKey> Search(TransactionScope scope,TransactionCollection<TKey,TRecord>? collection,
            string? query,FullTextMatch match,CancellationToken cancellationToken){
            cancellationToken.ThrowIfCancellationRequested();
            if(match!=FullTextMatch.Exact&&match!=FullTextMatch.Prefix){throw new ArgumentOutOfRangeException(nameof(match));}
            var entries=this.Entries(scope);
            if(!this.TryUsableGeneration(entries,out var generation)){
                throw new InvalidOperationException("The full-text index needs to be built or rebuilt for the current analyzer.");
            }
            var terms=this.Analyze(query).ToArray();
            if(terms.Length==0){yield break;}

            using var execution=source.Database.ExecutionResources.CreateChild();
            ScopedByteIndex? changed=null;
            using var matches=new global::Seamless.Execution.QueryResultBuffer<TKey>(execution);
            if(!scope.IsReadOnly&&collection is not null){
                collection.VisitFinalChanges((key,_,after)=>{
                    cancellationToken.ThrowIfCancellationRequested();
                    changed??=new(execution);
                    using var encoded=execution.Encode(key);
                    changed.Set(encoded.Memory.Span,0);
                    if(!after.Found){return;}
                    var rowTerms=this.Analyze(selectText(after.Row));
                    if(match==FullTextMatch.Exact){
                        if(terms.All(rowTerms.Contains)){matches.Add(key);}
                    }else if(terms.All(term=>rowTerms.Any(word=>word.StartsWith(term,StringComparison.Ordinal)))){
                        matches.Add(key);
                    }
                });
            }

            foreach(var key in FullTextPostingQuery.Intersect(this.Trie(entries,generation),terms,match==FullTextMatch.Prefix,execution,cancellationToken)){
                if(changed is not null){
                    using var encoded=execution.Encode(key);
                    if(changed.TryGetValue(encoded.Memory.Span,out _)){continue;}
                }
                yield return key;
            }
            foreach(var key in matches.ToArray()){
                cancellationToken.ThrowIfCancellationRequested();
                yield return key;
            }
        }
    }
}
