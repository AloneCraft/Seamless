using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
namespace Seamless.Collections.Partitioned;
internal sealed unsafe partial class RowTable<TKey,TRow,TItem,TStrategy,TLock>{
    /// <summary>
    /// キーの行の、選んだ列だけを <paramref name="row"/> の値に変える。キーがなければ何もせずに false。
    /// 開いている列挙がこれから読む行では、変える列の前の値だけを残す。可変長の列は、前の中身を行の中に置いたまま、位置と長さを残す。
    /// </summary>
    internal bool Update(Usage u,TKey key,TRow row,ColumnSet<TRow> columns){
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        ArgumentNullException.ThrowIfNull(columns);
        if(columns.Layout!=TStrategy.Layout){
            throw new ArgumentException("The columns were created for another collection type.",nameof(columns));
        }else{
        }
        var bytes=BytesOf(ref key);
        var hash=HashOf(ref key,bytes);
        if(UsesRanges(u)){
            return this.ChangeByRange<NewRow>(u,Change.Update,ref key,hash,bytes,ref row,default,columns,false,out _);
        }else{
        }
        var p=this.partitions[hash&(PartitionCount-1)];
        if(!this.Find(u,p,hash,ref key,bytes,out var slot,out var address,out var at)){
            return false;
        }else{
        }
        this.OverwriteColumns(u,p,slot,hash,address,at,ref key,bytes,ref row,columns);
        return true;
    }
    /// <returns>新しい場所が要るのに、空いているメモリがなければ false。範囲の錠のときだけ起きる。</returns>
    private bool OverwriteColumns(Usage u,Partition p,int slot,ulong hash,long address,byte* at,ref TKey key,scoped ReadOnlySpan<byte> bytes,ref TRow row,ColumnSet<TRow> columns){
        if(TStrategy.Size!=0){
            if(this.CanOverwriteColumns(p,address,ref at,columns)){
                columns.Write(ref row,ref *(at+TStrategy.RowAt));
                return true;
            }else{
                // 前の値を残す間に、行がファイルへ移ったかもしれない
                var whole=TStrategy.Read(ref *this.Locate(u,p,address));
                var copied=this.AppendFixed(p,ref key,ref whole);
                if(TLock.Ranges!=0&&copied==0){
                    return false;
                }else{
                }
                columns.Write(ref row,ref *(p.Blocks[(int)(copied>>16)].Memory+(copied&0xFFFF)*8+TStrategy.RowAt));
                return this.Replace(u,p,slot,hash,address,copied,Round(TStrategy.Size));
            }
        }else{
            return this.UpdateBytes(u,p,slot,hash,address,at,bytes,ref row,columns);
        }
    }
    private bool UpdateBytes(Usage u,Partition p,int slot,ulong hash,long address,byte* at,scoped ReadOnlySpan<byte> key,ref TRow row,ColumnSet<TRow> columns){
        var layout=columns.Layout;
        var numbers=columns.Variables;
        Span<int> lengths=stackalloc int[64];
        if(numbers.Length>lengths.Length){
            lengths=new int[numbers.Length];
        }else{
        }
        ReadOnlySpan<byte> contents=default;
        if(numbers.Length!=0){
            contents=layout.EncodeVariables(ref row,numbers,lengths);
        }else{
        }
        var start=Header+key.Length;
        // 列挙がこの行の中身を元の場所で読むなら、前の中身を上書きしてはいけない。行を丸ごと残せば、上書きできる
        var reuse=this.cursors.Count==0||columns.KeepsWholeRow||!this.IsReadInPlace(p,address);
        var room=Capacity(at)-key.Length-RestLength(at);
        if(layout.TailBytes(ref *(at+start),numbers,lengths,reuse)<=room&&this.CanOverwriteColumns(p,address,ref at,columns)){
            columns.Write(ref row,ref *(at+start));
            RestLength(at)=layout.WriteVariables(ref *(at+start),RestLength(at),numbers,lengths,contents,reuse);
            return true;
        }else{
        }
        // 前の値を残す間に、行がファイルへ移ったかもしれない
        at=this.Locate(u,p,address);
        var size=SizeOf(at);
        var rest=layout.Rebuild(new(at+start,RestLength(at)),ref row,columns,lengths,contents);
        if(reuse&&rest.Length<=Capacity(at)-key.Length&&this.CanOverwriteColumns(p,address,ref at,columns)){
            // 前の更新で空いた場所を詰めれば入る
            rest.CopyTo(new Span<byte>(at+start,rest.Length));
            RestLength(at)=rest.Length;
            return true;
        }else{
            return this.Replace(u,p,slot,hash,address,this.AppendBytes(p,key,rest,checked(rest.Length+rest.Length/4)),size);
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private bool CanOverwriteColumns(Partition p,long address,ref byte* row,ColumnSet<TRow> columns){
        if(this.cursors.Count==0){
            return IsWritable(ref p.Blocks[(int)(address>>16)]);
        }else if(columns.KeepsWholeRow){
            return this.KeepOld(p,address,ref row,null);
        }else{
            return this.KeepOld(p,address,ref row,columns);
        }
    }
    /// <summary>開いている列挙が、この行の元の場所を読むか。いまの版で行を丸ごと残してあれば、読まない。</summary>
    private bool IsReadInPlace(Partition p,long address)=>this.WillBeRead(p,address)&&!this.IsKept(p,address,null);
    /// <summary>
    /// いまの版で、前の値をもう残してあるか。<paramref name="columns"/> が null なら行全体、そうでなければその列。
    /// </summary>
    private bool IsKept(Partition p,long address,ColumnSet<TRow>? columns){
        var old=OldOf(p,address);
        if(old is null||old.Until!=this.version){
            return false;
        }else{
        }
        Span<ulong> covered=stackalloc ulong[16];
        if(columns is null){
            covered=default;
        }else if(columns.MaskLength<=covered.Length){
            covered=covered[..columns.MaskLength];
        }else{
            covered=new ulong[columns.MaskLength];
        }
        for(;old is not null&&old.Until==this.version;old=old.Older){
            if(old.Columns is null){
                return true;
            }else if(columns is not null&&(old.Columns==columns||old.Columns.Cover(covered,columns))){
                return true;
            }else{
            }
        }
        return false;
    }
}
