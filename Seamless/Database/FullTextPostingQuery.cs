using Seamless.Collections.Persisted;
using Seamless.Execution;

namespace Seamless.Database;

internal static class FullTextPostingQuery{
    // 同じ語に対する候補の和集合を保ちながら、検索語ごとに主キーの積集合を求める。
    internal static IEnumerable<TKey> Intersect<TKey>(FullTextTrie<TKey> trie,IReadOnlyList<string> terms,bool prefix,
        ExecutionScope execution,CancellationToken cancellationToken) where TKey:struct{
        cancellationToken.ThrowIfCancellationRequested();
        if(terms.Count==0){yield break;}
        if(terms.Count==1&&!prefix){
            foreach(var key in trie.ReadPostings(terms[0],false,cancellationToken)){yield return key;}
            yield break;
        }

        // 主キーは一時索引に退避できるため、候補をヒープ上に全件保持しない。
        using var levels=new ScopedByteIndex(execution);
        for(var termIndex=0;termIndex<terms.Count;termIndex++){
            var matched=false;
            foreach(var key in trie.ReadPostings(terms[termIndex],prefix,cancellationToken)){
                using(var encoded=execution.Encode(key)){
                    var bytes=encoded.Memory.Span;
                    if(levels.TryGetValue(bytes,out var level)){
                        if(level!=termIndex){continue;}
                    }else if(termIndex!=0){
                        continue;
                    }
                    levels.Set(bytes,termIndex+1L);
                }
                matched=true;
                if(termIndex==terms.Count-1){yield return key;}
            }
            if(!matched){yield break;}
        }
    }
}
