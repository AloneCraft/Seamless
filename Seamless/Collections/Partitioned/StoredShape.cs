using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Seamless.Collections.Serializers;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// 独自の保存先の、行の形の記録。表を保存して開き直すときに、形が同じかを <see cref="RowShape.Difference"/> で確かめるために使う。
/// 形を決められない型は、<see cref="SavedForm.PackedEncoding"/> と書く。その列だけが決められない行では、列の型の前に書く。
/// </summary>
internal static class StoredShape{
    internal static RowShape OfHashSet<T>()=>new(OfValue<T>(),null);
    internal static RowShape OfSet<TKey,TRecord>() where TRecord:IRecord<TKey> =>
        new(OfValue<TKey>(),OfRow<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>>(static (_,row)=>row.Key,static item=>item));
    internal static RowShape OfDictionary<TKey,TValue>()=>
        new(OfValue<TKey>(),OfRow<TKey,TValue,KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>>(static (number,_)=>(TKey)RowSamples.Create(typeof(TKey),number)!,static item=>item.Value));
    private static RowPart OfValue<T>()=>Create<T>(SavedForm<T>.Encoding,Columns<T>(),
        static number=>{
            var value=StoredValue<T>.Normalize((T)RowSamples.Create(typeof(T),number)!);
            var bytes=SavedForm<T>.EncodeKey(ref value).ToArray();
            return (bytes,RowSamples.Same(SavedForm<T>.Decode(bytes),value));
        },
        static bytes=>SavedForm<T>.Decode(bytes));
    private static RowPart OfRow<TKey,TRow,TItem,TStrategy>(Func<int,TRow,TKey> keyOf,Func<TItem,TRow> rowOf) where TStrategy:struct,IRowStrategy<TKey,TRow,TItem>{
        string encoding;
        RowColumn[] columns;
        if(TStrategy.Layout is {} layout&&RuntimeHelpers.IsReferenceOrContainsReferences<TRow>()){
            encoding=SavedForm.ContentEncoding;
            columns=layout.Describe();
        }else{
            encoding=SavedForm<TRow>.Encoding;
            columns=Columns<TRow>();
        }
        return Create<TRow>(encoding,columns,
            number=>{
                var row=StoredValue<TRow>.Normalize((TRow)RowSamples.Create(typeof(TRow),number)!);
                var key=StoredValue<TKey>.Normalize(keyOf(number,row));
                var bytes=Write<TKey,TRow,TItem,TStrategy>(key,row);
                return (bytes,RowSamples.Same(rowOf(Read<TKey,TRow,TItem,TStrategy>(bytes)),row));
            },
            bytes=>rowOf(Read<TKey,TRow,TItem,TStrategy>(bytes)));
    }
    /// <summary>長さの変わる行は、キーの長さ（4バイト）、キー、残りの部分の順に書く。残りの部分だけでは、キーから戻す列を読めない。</summary>
    private static byte[] Write<TKey,TRow,TItem,TStrategy>(TKey key,TRow row) where TStrategy:struct,IRowStrategy<TKey,TRow,TItem>{
        if(TStrategy.Size!=0){
            var bytes=new byte[TStrategy.Size];
            TStrategy.Write(ref bytes[0],ref key,ref row);
            return bytes;
        }else{
            var own=TStrategy.EncodeKey(ref key);
            var rest=TStrategy.EncodeRow(own,ref row);
            var bytes=new byte[4+own.Length+rest.Length];
            BinaryPrimitives.WriteInt32LittleEndian(bytes,own.Length);
            own.CopyTo(bytes.AsSpan(4));
            rest.CopyTo(bytes.AsSpan(4+own.Length));
            return bytes;
        }
    }
    private static TItem Read<TKey,TRow,TItem,TStrategy>(byte[] bytes) where TStrategy:struct,IRowStrategy<TKey,TRow,TItem>{
        if(TStrategy.Size==0){
            var key=BinaryPrimitives.ReadInt32LittleEndian(bytes);
            return TStrategy.DecodeItem(bytes.AsSpan(4,key),bytes.AsSpan(4+key));
        }else if(bytes.Length!=TStrategy.Size){
            throw new InvalidDataException($"{typeof(TRow)} の行の長さは {TStrategy.Size} バイトですが、{bytes.Length} バイトが渡されました。");
        }else{
            var item=default(TItem)!;
            TStrategy.ReadItem(ref bytes[0],ref item);
            return item;
        }
    }
    private static RowColumn[] Columns<T>(){
        if(SavedForm<T>.Encoding==SavedLayout.Encoding){
            return RowPart<T,SavedValue<T>>.Current.Columns;
        }else{
            return RowPart<T,Auto<T>>.Current.Columns;
        }
    }
    private static RowPart Create<T>(string encoding,RowColumn[] columns,Func<int,(byte[] Bytes,bool Reads)> write,Func<byte[],object?> read){
        var samples=Enumerable.Range(0,RowSamples.Count).Select(number=>{
            try{
                var (bytes,reads)=write(number);
                return new RowSample(Convert.ToHexString(bytes),reads);
            }catch(Exception){
                // 利用者の変換が受け付けない値は、「書き出せない」と記録する
                return new RowSample(null,false);
            }
        }).ToArray();
        return new(encoding,columns,RowSamples.ColumnNames(typeof(T)),samples){
            ReadsSame=(first,second)=>{
                try{
                    return RowSamples.Same(read(first),read(second));
                }catch(Exception){
                    return false;
                }
            }
        };
    }
}
