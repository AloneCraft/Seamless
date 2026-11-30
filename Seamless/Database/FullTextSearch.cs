using Seamless.Transactions.Collections;

namespace Seamless.Database;

/// <summary>正規化済みの単語の一致方法。</summary>
public enum FullTextMatch{Exact,Prefix}

/// <summary>表または選択済みの取引から全文索引を引く。</summary>
public static class FullTextSearch{
    /// <summary>索引に一致する主キーを一度ずつ返す。</summary>
    public static IEnumerable<TKey> SearchFullText<TKey,TRecord>(this Table<TKey,TRecord> table,string name,
        string? query,FullTextMatch match,CancellationToken cancellationToken=default) where TKey:struct where TRecord:struct{
        if(table is StoredTable<TKey,TRecord> source){return source.Database.ReadFullText(source,null,name,query,match,cancellationToken);}
        if(table is TransactionCollection<TKey,TRecord> collection){return Search(collection,name,query,match,cancellationToken);}
        throw new InvalidOperationException("Full-text search requires a declared stored table.");
    }

    /// <summary>読み取り取引の時点で一致する主キーを一度ずつ返す。</summary>
    public static IEnumerable<TKey> SearchFullText<TKey,TRecord>(this ReadOnlyTransactionCollection<TKey,TRecord> table,string name,
        string? query,FullTextMatch match,CancellationToken cancellationToken=default) where TKey:struct where TRecord:struct=>
        Search(table.Collection,name,query,match,cancellationToken);

    private static IEnumerable<TKey> Search<TKey,TRecord>(TransactionCollection<TKey,TRecord> collection,string name,
        string? query,FullTextMatch match,CancellationToken cancellationToken) where TKey:struct where TRecord:struct{
        if(collection.FullTextSource is StoredTable<TKey,TRecord> source){
            return source.Database.ReadFullText(source,collection,name,query,match,cancellationToken);
        }
        throw new InvalidOperationException("Full-text search requires a declared stored table.");
    }
}
