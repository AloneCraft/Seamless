namespace QueryExecution;
/// <summary>クエリを呼ぶ所。生成器は、ここの呼び出しを展開したコードへ差し替える。</summary>
internal static class Calls{
    internal static object Reader(string query,Database.IReader read)=>query switch{
        "sum"=>Queries.Sum(read),
        "array"=>Queries.Array(read),
        "join"=>Queries.Join(read),
        "lookup"=>Queries.Lookup(read),
        "groups"=>Queries.Groups(read),
        "first"=>Queries.First(read),
        "distinct"=>Queries.Distinct(read),
        "view"=>Queries.View(read),
        _=>throw new ArgumentException(query)
    };
    internal static object Transaction(string query,Database.TypedTransaction read)=>query switch{
        "sum"=>TransactionQueries.Sum(read),
        "array"=>TransactionQueries.Array(read),
        "join"=>TransactionQueries.Join(read),
        "lookup"=>TransactionQueries.Lookup(read),
        "groups"=>TransactionQueries.Groups(read),
        "first"=>TransactionQueries.First(read),
        "distinct"=>TransactionQueries.Distinct(read),
        "view"=>TransactionQueries.View(read),
        _=>throw new ArgumentException(query)
    };
}
