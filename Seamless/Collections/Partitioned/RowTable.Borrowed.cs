using System;
using System.Collections.Generic;
using Seamless.Collections.Iteration;
namespace Seamless.Collections.Partitioned;
/// <summary>読んだ場所のままの1行。列挙を次へ進めるまでの間だけ読める。</summary>
internal readonly unsafe struct BorrowedRow(byte* key,int keyLength,int restLength){
    private readonly byte* key=key;
    private readonly int keyLength=keyLength;
    private readonly int restLength=restLength;
    internal ReadOnlySpan<byte> Key=>new(this.key,this.keyLength);
    internal ReadOnlySpan<byte> Rest=>new(this.key+this.keyLength,this.restLength);
}
internal sealed unsafe partial class RowTable<TKey,TRow,TItem,TStrategy,TLock>{
    private readonly struct BorrowedReader:ICursorReader<BorrowedRow>{
        public void Read(byte* row,ref BorrowedRow to)=>to=new(row+Header,KeyLength(row),RestLength(row));
    }
    /// <summary>いちばん新しい前の行を使う列挙では、固定した場所が要るので、錠を共有する表だけで使う。</summary>
    internal void IterateBorrowed<TVisit>(ref TVisit visit) where TVisit:struct,IStrategy<TVisit,BorrowedRow>
        =>this.OpenCopy<BorrowedRow,BorrowedReader>(null,default).Drain(ref visit);
    internal IEnumerator<BorrowedRow> GetBorrowedEnumerator()=>this.OpenCopy<BorrowedRow,BorrowedReader>(null,default);
    internal IEnumerator<BorrowedRow>[] GetBorrowedParts(int count){
        count=Math.Min(count,PartitionCount);
        var parts=new CopyCursor<BorrowedRow,BorrowedReader>[count];
        for(var i=0;i<count;i++){
            parts[i]=new(this,null,default,PartitionCount*i/count,PartitionCount*(i+1)/count);
        }
        this.StartTogether<BorrowedRow,BorrowedReader>(parts);
        return parts;
    }
}
