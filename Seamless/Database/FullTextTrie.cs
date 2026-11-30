using System.Text;

namespace Seamless.Database;

internal enum FullTextEntryKind:byte{Node,Posting,Manifest}

[global::MemoryPack.MemoryPackable]
internal readonly partial record struct FullTextEntryKey<TKey>(
    string Table,string Index,long Generation,string Term,FullTextEntryKind Kind,TKey RowKey) where TKey:struct;

[global::MemoryPack.MemoryPackable]
internal readonly partial record struct FullTextEntry<TKey>(
    FullTextEntryKey<TKey> Key,string? Children,long PostingCount,TKey? Previous,TKey? Next,
    long PublishedGeneration=0,string? AnalysisVersion=null) where TKey:struct;

/// <summary>取引内の索引表を使い、語のトライ木と転置索引を同じ版で読み書きする。</summary>
internal sealed class FullTextTrie<TKey>(
    Table<FullTextEntryKey<TKey>,FullTextEntry<TKey>> entries,string table,string index,long generation)
    where TKey:struct{
    private FullTextEntryKey<TKey> NodeKey(string term)=>new(table,index,generation,term,FullTextEntryKind.Node,default);
    private FullTextEntryKey<TKey> PostingKey(string term,TKey rowKey)=>new(table,index,generation,term,FullTextEntryKind.Posting,rowKey);

    internal void Add(string term,TKey rowKey){
        ArgumentException.ThrowIfNullOrEmpty(term);
        var postingKey=this.PostingKey(term,rowKey);
        if(entries.ContainsKey(postingKey)){return;}

        var parentKey=this.NodeKey("");
        if(!entries.TryGetValue(parentKey,out var node)){
            node=new(parentKey,"",0,null,null);
        }
        for(var length=0;length<term.Length;){
            var branch=Rune.GetRuneAt(term,length);
            length+=branch.Utf16SequenceLength;
            var child=branch.ToString();
            var childKey=this.NodeKey(term[..length]);
            var children=node.Children??throw BrokenIndex();
            if(children.Contains(child,StringComparison.Ordinal)){
                if(!entries.TryGetValue(childKey,out node)){throw BrokenIndex();}
                continue;
            }
            entries.SetStorageRow(node.Key,node with{Children=children+child});
            node=new(childKey,"",0,null,null);
        }

        if(node.Next is{} first){
            var firstKey=this.PostingKey(term,first);
            entries.SetStorageRow(firstKey,entries[firstKey] with{Previous=rowKey});
        }
        entries.SetStorageRow(postingKey,new(postingKey,null,0,null,node.Next));
        entries.SetStorageRow(node.Key,node with{Next=rowKey,PostingCount=checked(node.PostingCount+1)});
    }

    internal void Remove(string term,TKey rowKey){
        ArgumentException.ThrowIfNullOrEmpty(term);
        var postingKey=this.PostingKey(term,rowKey);
        if(!entries.TryGetValue(postingKey,out var posting)){throw BrokenIndex();}
        var nodeKey=this.NodeKey(term);
        var node=entries[nodeKey];
        if(node.PostingCount<=0){throw BrokenIndex();}

        if(posting.Previous is{} previous){
            var previousKey=this.PostingKey(term,previous);
            entries.SetStorageRow(previousKey,entries[previousKey] with{Next=posting.Next});
        }else{
            node=node with{Next=posting.Next};
        }
        if(posting.Next is{} next){
            var nextKey=this.PostingKey(term,next);
            entries.SetStorageRow(nextKey,entries[nextKey] with{Previous=posting.Previous});
        }
        entries.Remove(postingKey);
        node=node with{PostingCount=node.PostingCount-1};

        while(node.PostingCount==0&&node.Children is ""){
            entries.Remove(node.Key);
            if(node.Key.Term.Length==0){return;}
            var path=node.Key.Term;
            var branchLength=1;
            if(path.Length>=2&&char.IsSurrogatePair(path,path.Length-2)){branchLength=2;}
            node=entries[this.NodeKey(path[..^branchLength])];
            var children=node.Children??throw BrokenIndex();
            var position=children.IndexOf(path[^branchLength..],StringComparison.Ordinal);
            if(position<0){throw BrokenIndex();}
            node=node with{Children=children.Remove(position,branchLength)};
        }
        entries.SetStorageRow(node.Key,node);
    }

    internal IEnumerable<TKey> ReadPostings(string term,bool prefix,CancellationToken cancellationToken){
        cancellationToken.ThrowIfCancellationRequested();
        if(!entries.TryGetValue(this.NodeKey(term),out var node)){yield break;}
        if(!prefix){
            foreach(var key in this.ReadTerm(node,cancellationToken)){yield return key;}
            yield break;
        }

        // 兄弟枝を全件取り置かず、深さ分のノードだけを保持して葉までたどる。
        var traversal=new Stack<(FullTextEntry<TKey> Node,int Child)>();
        traversal.Push((node,0));
        while(traversal.TryPop(out var frame)){
            cancellationToken.ThrowIfCancellationRequested();
            if(frame.Child==0){
                foreach(var key in this.ReadTerm(frame.Node,cancellationToken)){yield return key;}
            }
            var children=frame.Node.Children??throw BrokenIndex();
            if(frame.Child>=children.Length){continue;}
            var branch=Rune.GetRuneAt(children,frame.Child);
            traversal.Push((frame.Node,frame.Child+branch.Utf16SequenceLength));
            var childKey=this.NodeKey(frame.Node.Key.Term+branch.ToString());
            if(!entries.TryGetValue(childKey,out var child)){throw BrokenIndex();}
            traversal.Push((child,0));
        }
    }

    private IEnumerable<TKey> ReadTerm(FullTextEntry<TKey> node,CancellationToken cancellationToken){
        var key=node.Next;
        for(var remaining=node.PostingCount;remaining>0;remaining--){
            cancellationToken.ThrowIfCancellationRequested();
            if(key is not{} rowKey||!entries.TryGetValue(this.PostingKey(node.Key.Term,rowKey),out var posting)){throw BrokenIndex();}
            yield return rowKey;
            key=posting.Next;
        }
        if(key is not null){throw BrokenIndex();}
    }

    internal void Clear(CancellationToken cancellationToken){
        // Remove は最後の転置エントリと共に空になった枝を取り除く。
        while(entries.TryGetValue(this.NodeKey(""),out var node)){
            cancellationToken.ThrowIfCancellationRequested();
            while(node.Next is null){
                if(node.Children is not{Length:>0} children){throw BrokenIndex();}
                var branch=Rune.GetRuneAt(children,0);
                node=entries[this.NodeKey(node.Key.Term+branch.ToString())];
            }
            this.Remove(node.Key.Term,node.Next.Value);
        }
    }

    private static InvalidDataException BrokenIndex()=>new("The full-text index contains an invalid node or posting.");
}

