using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.InteropServices;
namespace Seamless.Collections.Partitioned;
internal sealed unsafe partial class RowTable<TKey,TRow,TItem,TStrategy>{
    internal IEnumerator<TItem> GetEnumerator(){
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        return new Cursor(this);
    }
    /// <summary>
    /// 開いた時点の全件を1件ずつ返す。途中で表を変えてもよく、変えた結果は見えない。
    /// ファイルにある塊は、塊ごとに自分の置き場へ読む。
    /// </summary>
    private sealed class Cursor:IEnumerator<TItem>{
        private readonly RowTable<TKey,TRow,TItem,TStrategy> table;
        private readonly Partition[] partitions;
        /// <summary>開いた時点の版。</summary>
        internal long Snapshot{get;}
        /// <summary>開いた時点で書きかけだった塊と、その長さ。ここより後ろの行は、開いた後に足された。</summary>
        private readonly (int Block,int Used)[] ends=new (int,int)[PartitionCount];
        private byte[] buffer=[];
        private byte[] patched=[];
        private long charged;
        private int bufferedBlock;
        private int partition;
        private int block=1;
        private int offset;
        private bool closed;
        private TItem current=default!;
        internal Cursor(RowTable<TKey,TRow,TItem,TStrategy> table){
            this.table=table;
            this.partitions=table.partitions;
            for(var i=0;i<this.ends.Length;i++){
                var p=this.partitions[i];
                this.ends[i]=(p.Current,p.Blocks[p.Current].Used);
            }
            this.Snapshot=++table.version;
            table.cursors.Add(this);
        }
        public TItem Current=>this.current;
        object? IEnumerator.Current=>this.current;
        public bool MoveNext(){
            if(this.closed){
                return false;
            }else{
            }
            ObjectDisposedException.ThrowIf(this.table.IsDisposed,this.table);
            for(;this.partition<PartitionCount;this.NextPartition()){
                var p=this.partitions[this.partition];
                for(;this.block<p.Top;this.NextBlock()){
                    ref var block=ref p.Blocks[this.block];
                    if(block.Born>=this.Snapshot){
                        continue;
                    }else{
                    }
                    var used=block.Used;
                    if(this.ends[this.partition].Block==this.block){
                        used=this.ends[this.partition].Used;
                    }else{
                    }
                    if(this.offset>=used){
                        continue;
                    }else{
                    }
                    var data=block.Memory;
                    if(data==null){
                        data=this.Buffered(ref block);
                    }else{
                    }
                    while(this.offset<used){
                        var at=this.offset;
                        var row=data+at;
                        this.offset+=SizeOf(row);
                        if(!IsDead(ref block,at)&&this.Visible(p,(long)this.block<<16|(uint)at>>3,row)){
                            return true;
                        }else{
                        }
                    }
                }
            }
            this.Dispose();
            return false;
        }
        /// <summary>この行がまだ先にあるか。通り過ぎた行と、開いた後に足された行は false。</summary>
        internal bool WillRead(Partition p,int block,int offset){
            if(p.Number<this.partition||this.partitions[p.Number]!=p||p.Blocks[block].Born>=this.Snapshot){
                return false;
            }else if(this.ends[p.Number].Block==block&&offset>=this.ends[p.Number].Used){
                return false;
            }else if(p.Number>this.partition||block>this.block){
                return true;
            }else{
                return block==this.block&&offset>=this.offset;
            }
        }
        /// <summary>行が開いた時点で生きていたら、その時点の中身を取り出す。</summary>
        private bool Visible(Partition p,long address,byte* row){
            if(p.Olds is not null&&p.Olds.TryGetValue(address,out var old)&&old.Until>=this.Snapshot){
                this.current=this.Rebuild(old,row);
                return true;
            }else if(IsEnded(p,address)){
                return false;
            }else{
            }
            this.current=ReadItem(row);
            return true;
        }
        /// <summary>いまの行から始めて、残した前の値を新しい順に戻していき、開いた時点の行にする。</summary>
        private TItem Rebuild(Old? old,byte* row){
            byte[]? whole=null;
            var copied=false;
            for(;old is not null&&old.Until>=this.Snapshot;old=old.Older){
                if(old.Bytes is null){
                    // 索引から外れただけで、行は元の場所にある
                }else if(old.Columns is null){
                    whole=old.Bytes;
                    copied=false;
                }else{
                    if(!copied){
                        // 残した行はほかの列挙も読むので、写しに戻す
                        ReadOnlySpan<byte> from=whole;
                        if(whole is null){
                            from=new(row,SizeOf(row)-Unused(row));
                        }else{
                        }
                        if(this.patched.Length<from.Length){
                            this.patched=GC.AllocateUninitializedArray<byte>(from.Length,true);
                        }else{
                        }
                        from.CopyTo(this.patched);
                        copied=true;
                    }else{
                    }
                    var to=(byte*)Marshal.UnsafeAddrOfPinnedArrayElement(this.patched,0);
                    old.Columns.Restore(old.Bytes,to+RowStart(to));
                }
            }
            if(copied){
                return ReadItem((byte*)Marshal.UnsafeAddrOfPinnedArrayElement(this.patched,0));
            }else if(whole is not null){
                fixed(byte* bytes=whole){
                    return ReadItem(bytes);
                }
            }else{
                return ReadItem(row);
            }
        }
        private byte* Buffered(ref Block block){
            if(this.buffer.Length<block.Used){
                this.table.MakeRoom(block.Size-this.charged,0);
                this.table.memory.Resize(this.table.memory.Bytes+block.Size-this.charged);
                this.charged=block.Size;
                this.buffer=GC.AllocateUninitializedArray<byte>(block.Size,true);
                this.bufferedBlock=0;
            }else{
            }
            var data=(byte*)Marshal.UnsafeAddrOfPinnedArrayElement(this.buffer,0);
            if(this.bufferedBlock!=this.block){
                this.bufferedBlock=0;
                this.table.spill!.Read(data,block.Used,block.File);
                this.bufferedBlock=this.block;
            }else{
            }
            return data;
        }
        private void NextBlock(){
            this.block++;
            this.offset=0;
        }
        private void NextPartition(){
            this.partition++;
            this.block=1;
            this.offset=0;
            this.bufferedBlock=0;
        }
        void IEnumerator.Reset()=>throw new NotSupportedException();
        public void Dispose(){
            if(this.closed){
                return;
            }else{
            }
            this.closed=true;
            this.buffer=[];
            this.patched=[];
            if(!this.table.IsDisposed){
                this.table.memory.Resize(this.table.memory.Bytes-this.charged);
                this.table.Close(this);
            }else{
            }
        }
    }
}
