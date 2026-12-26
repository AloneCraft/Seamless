using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Seamless.Collections.Partitioned;
using Seamless.Database;
namespace Seamless.Collections;
/// <summary>値を1つだけ持つ行。<see cref="FieldSet{T}"/> が使う。</summary>
internal readonly record struct ValueRow<T>(T Key):IRecord<T>;
/// <summary>書き出した行の中の、キーの部分。長さ0は参照型で、<paramref name="At"/> はその番号。</summary>
internal readonly record struct KeyPart(int At,int Length);
/// <summary>キーの中の1つの列と、行の中の列の対応。</summary>
internal sealed class KeyColumn{
    /// <summary>キーの中の場所。</summary>
    private readonly int inKey;
    /// <summary>行の中の場所。</summary>
    internal int InRow{get;}
    /// <summary>長さ0は参照型。</summary>
    internal int Length{get;}
    private readonly ReferenceCodec? codec;
    private readonly ValueStep[] cleaning=[];
    internal KeyColumn(FieldLeaf key,FieldLeaf row){
        this.inKey=key.At;
        this.InRow=row.At;
        this.Length=key.Length;
        if(key.Length==0){
            this.codec=ReferenceCodec.Create(key.Type);
        }else{
            var steps=new ValueSteps();
            steps.Add(key.Type,key.Field,0);
            this.cleaning=steps.Cleaning;
        }
    }
    /// <summary>行の列が、キーの中にそのまま入っているか。</summary>
    internal bool IsCopied(ref byte key,ref byte row){
        if(this.codec is not null){
            var held=FieldMemory.Reference(ref key,this.inKey);
            var given=FieldMemory.Reference(ref row,this.InRow);
            return ReferenceEquals(held,given)||held is string text&&given is string other&&text==other;
        }else{
            ref var held=ref Unsafe.Add(ref key,this.inKey);
            ref var given=ref Unsafe.Add(ref row,this.InRow);
            if(RowBytes.Same(ref held,ref given,this.Length)){
                return true;
            }else if(this.cleaning.Length==0){
                return false;
            }else{
                // すき間は、写すときに変わることがある
                return this.Clean(ref held).AsSpan().SequenceEqual(this.Clean(ref given));
            }
        }
    }
    /// <summary>行の同じ場所を、キーの違う場所で使っているか。フィールドの重なりがキーの中も同じなら、値は食い違わない。</summary>
    internal bool Conflicts(KeyColumn other){
        // 参照型の長さは0なので、1と数える
        var overlaps=this.InRow<other.InRow+Math.Max(other.Length,1)&&other.InRow<this.InRow+Math.Max(this.Length,1);
        return overlaps&&this.InRow-this.inKey!=other.InRow-other.inKey;
    }
    private byte[] Clean(ref byte value){
        var bytes=MemoryMarshal.CreateReadOnlySpan(ref value,this.Length).ToArray();
        ValueStep.ApplyAll(this.cleaning,bytes,bytes.Length);
        return bytes;
    }
    internal void Copy(ref byte key,ref byte row){
        if(this.codec is not null){
            FieldMemory.Reference(ref row,this.InRow)=FieldMemory.Reference(ref key,this.inKey);
        }else{
            Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref row,this.InRow),ref Unsafe.Add(ref key,this.inKey),(uint)this.Length);
        }
    }
    internal bool HasNull(ref byte key)=>this.codec is not null&&(FieldMemory.Reference(ref key,this.inKey) is not {} value||this.codec.HasNull(value));
}
/// <summary>要素の型から決まること。型ごとに1回だけ調べる。使えない型なら、使うたびに例外を投げる。</summary>
internal static class FieldRows<TKey,T> where T:IRecord<TKey>{
    /// <summary>使えない理由。使える型では null。</summary>
    private static readonly string? Refusal;
    private static readonly FieldOperations<TKey,T>? Chosen;
    /// <summary>キーの列。キーの型に宣言した順。</summary>
    private static readonly KeyColumn[] Keys=[];
    /// <summary>キーがクラスで、行の列から組み立てている。</summary>
    private static readonly bool OpensKey;
    /// <summary>書き出した行の中で、比べる部分。比べる順。</summary>
    internal static readonly KeyPart[] Order=[];
    /// <summary>参照型を持つ行の書き方。</summary>
    internal static readonly ColumnLayout? Layout;
    static FieldRows(){
        Refusal=FieldTypes.Refusal(typeof(T))??FieldTypes.Refusal(typeof(TKey));
        if(Refusal is not null){
            return;
        }else{
        }
        var row=FieldLeaf.Open(typeof(T));
        var columns=FindKey(row,FieldLeaf.Of(typeof(TKey)),false);
        if(columns is null&&!typeof(TKey).IsValueType&&!typeof(TKey).IsArray&&typeof(TKey)!=typeof(string)){
            OpensKey=true;
            columns=FindKey(row,FieldLeaf.Open(typeof(TKey)),true);
        }else{
        }
        if(columns is null){
            Refusal=$"The key of {typeof(T)} is computed. A FieldSet needs a key whose fields are the fields of the row as they are.";
            return;
        }else{
            Keys=columns;
        }
        var isPlain=!RuntimeHelpers.IsReferenceOrContainsReferences<T>();
        if(!isPlain){
            Layout=ColumnLayout.OfContent(typeof(T));
        }else{
        }
        var order=new List<KeyPart>();
        foreach(var column in Keys){
            var part=new KeyPart(column.InRow,column.Length);
            if(Layout is not null){
                part=Layout.PartOf(column.InRow,column.Length);
            }else{
            }
            // 続いた列は、1回で比べても順番は同じ
            if(order.Count!=0&&part.Length!=0&&order[^1].Length!=0&&order[^1].At+order[^1].Length==part.At){
                order[^1]=order[^1] with{Length=order[^1].Length+part.Length};
            }else{
                order.Add(part);
            }
        }
        Order=order.ToArray();
        if(isPlain){
            Chosen=ChooseOrder<EvenPlaces<T>,PlainRow<T>>();
        }else if(typeof(T)==typeof(ValueRow<TKey>)&&!typeof(TKey).IsValueType){
            Chosen=new FieldOperations<TKey,T,ListedPlaces,ContentRow<TKey,T>,WholeOrder>();
        }else{
            Chosen=ChooseOrder<ListedPlaces,PackedRow<TKey,T>>();
        }
    }
    private static FieldOperations<TKey,T> ChooseOrder<TPlaces,TRow>() where TPlaces:struct,IRowPlaces where TRow:struct,IFieldRow<T>{
        if(Order is [{Length:0}]){
            return new FieldOperations<TKey,T,TPlaces,TRow,ContentOrder<TKey,T>>();
        }else if(Order is [{Length:1 or 2 or 4 or 8}]){
            return new FieldOperations<TKey,T,TPlaces,TRow,NumberOrder<TKey,T>>();
        }else{
            return new FieldOperations<TKey,T,TPlaces,TRow,ColumnsOrder<TKey,T>>();
        }
    }
    /// <summary>型に合わせて選んだ処理。</summary>
    internal static FieldOperations<TKey,T> Operations{
        [MethodImpl(MethodImplOptions.AggressiveInlining)]get{
            if(Chosen is null){
                Refuse();
            }else{
            }
            return Chosen!;
        }
    }
    [DoesNotReturn]private static void Refuse()=>throw new NotSupportedException(Refusal);
    /// <summary>行のキーが、行の列をそのまま使っているかを確かめる。行とキーの中の参照型は null にできない。</summary>
    internal static void Verify(ref T item){
        if(item is null){
            throw new ArgumentException("A row of a FieldSet cannot be null.",nameof(item));
        }else{
        }
        var key=item.Key;
        RefuseNull(ref key,nameof(item));
        ref var held=ref StartOfKey(ref key);
        ref var given=ref FieldMemory.Start(ref item);
        foreach(var column in Keys){
            if(!column.IsCopied(ref held,ref given)){
                throw new NotSupportedException($"The key of {typeof(T)} differs from the fields of the row. A FieldSet needs a key whose fields are the fields of the row as they are.");
            }else{
            }
        }
    }
    /// <summary>キーだけを入れた行。ほかの列は空のまま。</summary>
    internal static T FromKey(TKey key){
        RefuseNull(ref key,nameof(key));
        var row=FieldMemory.Empty<T>();
        ref var from=ref StartOfKey(ref key);
        ref var to=ref FieldMemory.Start(ref row);
        foreach(var column in Keys){
            column.Copy(ref from,ref to);
        }
        return row;
    }
    private static void RefuseNull(ref TKey key,string name){
        // null の Nullable は、1つの値として使える
        if(!typeof(TKey).IsValueType&&key is null){
            throw new ArgumentException("The key of a FieldSet cannot be null.",name);
        }else{
        }
        foreach(var column in Keys){
            if(column.HasNull(ref StartOfKey(ref key))){
                throw new ArgumentException("A string, an array, or an object in the key of a FieldSet cannot be null.",name);
            }else{
            }
        }
    }
    private static ref byte StartOfKey(ref TKey key){
        if(OpensKey){
            return ref FieldMemory.StartOf(key!);
        }else{
            return ref Unsafe.As<TKey,byte>(ref key);
        }
    }
    /// <summary>
    /// キーの列ごとに、行のどの列がそのまま入っているかを探す。行にでたらめな値を入れてキーを作り、いつも同じ値になる列を選ぶ。
    /// 計算で作る列や、行の1つの列をキーの2か所で使うキーでは null。
    /// </summary>
    private static KeyColumn[]? FindKey(List<FieldLeaf> row,List<FieldLeaf> key,bool opens){
        const int Enough=32;
        var random=new Random(1);
        var found=key.Select(part=>row.Where(leaf=>leaf.Type==part.Type&&leaf.Length==part.Length).Select(leaf=>new KeyColumn(part,leaf)).ToList()).ToArray();
        var samples=row.Select(static leaf=>leaf.Samples()).ToArray();
        var tried=0;
        for(var turn=0;turn<Enough*4&&tried<Enough*2;turn++){
            var value=FieldMemory.Empty<T>();
            for(var i=0;i<samples.Length;i++){
                // 値の範囲を確かめるキーでも試せるように、半分は小さい数にする
                row[i].Fill(ref FieldMemory.Start(ref value),samples[i],random,turn%2!=0);
            }
            TKey made;
            try{
                made=value.Key;
            }catch(Exception error) when(error is not OutOfMemoryException){
                // この値ではキーを作れない
                continue;
            }
            if(made is null&&!typeof(TKey).IsValueType){
                continue;
            }else{
            }
            tried++;
            foreach(var candidates in found){
                for(var i=candidates.Count-1;i>=0;i--){
                    var isCopied=false;
                    if(opens){
                        isCopied=candidates[i].IsCopied(ref FieldMemory.StartOf(made!),ref FieldMemory.Start(ref value));
                    }else{
                        isCopied=candidates[i].IsCopied(ref Unsafe.As<TKey,byte>(ref made),ref FieldMemory.Start(ref value));
                    }
                    if(isCopied){
                    }else{
                        candidates.RemoveAt(i);
                    }
                }
            }
        }
        if(tried<Enough||found.Any(static candidates=>candidates.Count==0)){
            return null;
        }else{
        }
        var columns=found.Select(static candidates=>candidates[0]).ToArray();
        for(var i=0;i<columns.Length;i++){
            for(var other=0;other<i;other++){
                if(columns[i].Conflicts(columns[other])){
                    return null;
                }else{
                }
            }
        }
        return columns;
    }
}
/// <summary>集合のバイトの先頭に、1バイトで置く形の番号。置き方を変えたら増やす。番号の違うバイトは読まない。</summary>
internal static class FieldFormat{
    internal const byte Number=1;
    internal const int Bytes=1;
    /// <summary>番号の後ろの、件数と行。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal static ReadOnlySpan<byte> Body(ReadOnlySpan<byte> set){
        if(set.IsEmpty){
            return default;
        }else{
            return set[Bytes..];
        }
    }
    /// <summary>番号だけを書いた、新しい入れ物。</summary>
    internal static byte[] Allocate(int bodyBytes){
        var set=GC.AllocateUninitializedArray<byte>(checked(Bytes+bodyBytes));
        set[0]=Number;
        return set;
    }
}
/// <summary>行を探し、足し、除く処理。要素の型ごとに1つ作る。</summary>
internal abstract class FieldOperations<TKey,T> where T:IRecord<TKey>{
    /// <summary>形の番号が違うバイトと、件数と長さが合わないバイトを断る。</summary>
    internal abstract void Check(ReadOnlySpan<byte> set);
    internal abstract byte[]? Create(ReadOnlySpan<T> items);
    internal abstract bool Contains(ReadOnlySpan<byte> set,T item);
    internal abstract bool ContainsKey(ReadOnlySpan<byte> set,TKey key);
    internal abstract bool TryGetValue(ReadOnlySpan<byte> set,TKey key,[MaybeNullWhen(false)]out T value);
    internal abstract byte[]? Add(byte[]? set,T item);
    internal abstract byte[]? Replace(byte[]? set,T item);
    internal abstract byte[]? Remove(byte[]? set,TKey key);
    internal abstract T Read(ReadOnlySpan<byte> set,int index);
}
/// <summary>
/// <typeparamref name="TPlaces"/> は行の置き方、<typeparamref name="TRow"/> は1行の書き方、<typeparamref name="TOrder"/> は並べ方。
/// 渡された値は、入口の <see cref="Encode"/> で1回だけ書き出してそろえる。探す処理と差し替える処理は、そろえた行のバイトを受け取り、集合の中の行はそろっているものとして扱う。
/// </summary>
internal sealed class FieldOperations<TKey,T,TPlaces,TRow,TOrder>:FieldOperations<TKey,T> where T:IRecord<TKey> where TPlaces:struct,IRowPlaces where TRow:struct,IFieldRow<T> where TOrder:struct,IRowOrder{
    private const int StackBytes=256;
    internal override void Check(ReadOnlySpan<byte> set){
        if(!set.IsEmpty&&set[0]!=FieldFormat.Number){
            throw new InvalidDataException($"The format number of a FieldSet is {set[0]}, but this version reads only {FieldFormat.Number}.");
        }else{
        }
        set=FieldFormat.Body(set);
        if(set.Length<4||Count(set)<=0||!TPlaces.Fits(set,Count(set))){
            throw new InvalidDataException("The bytes of a FieldSet are broken. The number of rows does not match the length.");
        }else{
        }
    }
    internal override byte[]? Create(ReadOnlySpan<T> items){
        if(items.IsEmpty){
            return null;
        }else{
        }
        var starts=new int[items.Length+1];
        for(var i=0;i<items.Length;i++){
            var item=items[i];
            FieldRows<TKey,T>.Verify(ref item);
            starts[i+1]=checked(starts[i]+TRow.Measure(ref item));
        }
        var rows=GC.AllocateUninitializedArray<byte>(starts[^1]);
        var order=new int[items.Length];
        for(var i=0;i<items.Length;i++){
            var item=items[i];
            var row=rows.AsSpan(starts[i]..starts[i+1]);
            TRow.Write(ref item,row);
            TRow.Normalize(row);
            order[i]=i;
        }
        order.AsSpan().Sort(new Written(rows,starts));
        // 重複を除いた行の番号を、前へ詰める
        var count=1;
        var length=starts[order[0]+1]-starts[order[0]];
        for(var i=1;i<order.Length;i++){
            ReadOnlySpan<byte> before=rows.AsSpan(starts[order[count-1]]..starts[order[count-1]+1]);
            ReadOnlySpan<byte> row=rows.AsSpan(starts[order[i]]..starts[order[i]+1]);
            if(TOrder.Compare(before,row)!=0){
                order[count]=order[i];
                count++;
                length+=row.Length;
            }else if(!before.SequenceEqual(row)){
                RefuseDuplicate(items[order[i]]);
            }else{
            }
        }
        var header=TPlaces.Header(count);
        var written=FieldFormat.Allocate(checked(header+length));
        var set=written.AsSpan(FieldFormat.Bytes);
        BinaryPrimitives.WriteInt32LittleEndian(set,count);
        var end=0;
        for(var i=0;i<count;i++){
            var row=rows.AsSpan(starts[order[i]]..starts[order[i]+1]);
            row.CopyTo(set[(header+end)..]);
            end+=row.Length;
            TPlaces.SetEnd(set,i,end);
        }
        return written;
    }
    [SkipLocalsInit]internal override bool Contains(ReadOnlySpan<byte> set,T item){
        FieldRows<TKey,T>.Verify(ref item);
        using var row=Encode(ref item,stackalloc byte[StackBytes]);
        Search(FieldFormat.Body(set),row.Bytes,out var same);
        return same;
    }
    [SkipLocalsInit]internal override bool ContainsKey(ReadOnlySpan<byte> set,TKey key){
        var item=FieldRows<TKey,T>.FromKey(key);
        using var row=Encode(ref item,stackalloc byte[StackBytes]);
        return Search(FieldFormat.Body(set),row.Bytes,out _)>=0;
    }
    [SkipLocalsInit]internal override bool TryGetValue(ReadOnlySpan<byte> set,TKey key,[MaybeNullWhen(false)]out T value){
        var item=FieldRows<TKey,T>.FromKey(key);
        using var row=Encode(ref item,stackalloc byte[StackBytes]);
        var at=Search(FieldFormat.Body(set),row.Bytes,out _);
        if(at>=0){
            value=this.Read(set,at);
            return true;
        }else{
            value=default;
            return false;
        }
    }
    [SkipLocalsInit]internal override byte[]? Add(byte[]? set,T item){
        FieldRows<TKey,T>.Verify(ref item);
        using var row=Encode(ref item,stackalloc byte[StackBytes]);
        var at=Search(FieldFormat.Body(set),row.Bytes,out var same);
        if(at<0){
            return Splice(FieldFormat.Body(set),~at,0,row.Bytes,1);
        }else if(same){
        }else{
            RefuseDuplicate(item);
        }
        return set;
    }
    [SkipLocalsInit]internal override byte[]? Replace(byte[]? set,T item){
        FieldRows<TKey,T>.Verify(ref item);
        using var row=Encode(ref item,stackalloc byte[StackBytes]);
        var at=Search(FieldFormat.Body(set),row.Bytes,out var same);
        if(at<0){
            throw new KeyNotFoundException($"The key '{item.Key}' was not found.");
        }else if(same){
            return set;
        }else{
            return Splice(FieldFormat.Body(set),at,1,row.Bytes,1);
        }
    }
    [SkipLocalsInit]internal override byte[]? Remove(byte[]? set,TKey key){
        var item=FieldRows<TKey,T>.FromKey(key);
        using var row=Encode(ref item,stackalloc byte[StackBytes]);
        var at=Search(FieldFormat.Body(set),row.Bytes,out _);
        if(at<0){
            return set;
        }else{
            return Splice(FieldFormat.Body(set),at,1,default,0);
        }
    }
    internal override T Read(ReadOnlySpan<byte> set,int index)=>TRow.Read(Row(FieldFormat.Body(set),index));
    private static void RefuseDuplicate(T item)=>throw new PrimaryKeyViolationException(item.Key!,$"An item with key '{item.Key}' has different values.");
    private static int Count(ReadOnlySpan<byte> set){
        if(set.IsEmpty){
            return 0;
        }else{
            return BinaryPrimitives.ReadInt32LittleEndian(set);
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static ReadOnlySpan<byte> Row(ReadOnlySpan<byte> set,int index){
        var rows=set[TPlaces.Header(Count(set))..];
        return rows[TPlaces.End(set,index-1)..TPlaces.End(set,index)];
    }
    /// <summary>外から渡された値を書き出し、そろえる。短ければ <paramref name="stack"/> に置く。</summary>
    private static EncodedRow Encode(scoped ref T item,Span<byte> stack){
        var row=new EncodedRow(stack,TRow.Measure(ref item));
        TRow.Write(ref item,row.Bytes);
        TRow.Normalize(row.Bytes);
        return row;
    }
    /// <summary><paramref name="set"/> は、形の番号を除いた集合。同じキーの行の番号。なければ、入る場所を反転した数。<paramref name="same"/> は、行の全体が同じか。<paramref name="row"/> はそろえた行。</summary>
    private static int Search(ReadOnlySpan<byte> set,ReadOnlySpan<byte> row,out bool same){
        var low=0;
        var high=Count(set)-1;
        while(low<=high){
            var middle=(low+high)>>>1;
            var other=Row(set,middle);
            var order=TOrder.Compare(other,row);
            if(order<0){
                low=middle+1;
            }else if(order>0){
                high=middle-1;
            }else{
                same=other.SequenceEqual(row);
                return middle;
            }
        }
        same=false;
        return ~low;
    }
    /// <summary><paramref name="set"/> は、形の番号を除いた集合。<paramref name="at"/> からの <paramref name="removed"/> 件（0か1）を、<paramref name="added"/> 件（0か1）のそろえた行に差し替える。前と後ろは、まとめて写す。</summary>
    private static byte[]? Splice(ReadOnlySpan<byte> set,int at,int removed,ReadOnlySpan<byte> row,int added){
        var before=Count(set);
        var count=before-removed+added;
        if(count==0){
            return null;
        }else{
        }
        var rows=ReadOnlySpan<byte>.Empty;
        if(before!=0){
            rows=set[TPlaces.Header(before)..];
        }else{
        }
        var start=TPlaces.End(set,at-1);
        var rest=TPlaces.End(set,at-1+removed);
        var header=TPlaces.Header(count);
        var written=FieldFormat.Allocate(checked(header+rows.Length-(rest-start)+row.Length));
        var result=written.AsSpan(FieldFormat.Bytes);
        BinaryPrimitives.WriteInt32LittleEndian(result,count);
        TPlaces.CopyEnds(set,result,at,at+removed,before,at+added,start+row.Length-rest);
        if(added!=0){
            TPlaces.SetEnd(result,at,start+row.Length);
        }else{
        }
        var to=result[header..];
        rows[..start].CopyTo(to);
        row.CopyTo(to[start..]);
        rows[rest..].CopyTo(to[(start+row.Length)..]);
        return written;
    }
    /// <summary>書き出した行を、番号で並べる。</summary>
    private sealed class Written(byte[] rows,int[] starts):IComparer<int>{
        public int Compare(int x,int y)=>TOrder.Compare(rows.AsSpan(starts[x]..starts[x+1]),rows.AsSpan(starts[y]..starts[y+1]));
    }
}
/// <summary>書き出した1行の置き場。長い行だけ、借りた配列に置く。</summary>
internal readonly ref struct EncodedRow{
    private readonly byte[]? rented;
    internal Span<byte> Bytes{get;}
    internal EncodedRow(Span<byte> stack,int size){
        if(size<=stack.Length){
            this.Bytes=stack[..size];
        }else{
            this.rented=ArrayPool<byte>.Shared.Rent(size);
            this.Bytes=this.rented.AsSpan(0,size);
        }
    }
    public void Dispose(){
        if(this.rented is not null){
            ArrayPool<byte>.Shared.Return(this.rented);
        }else{
        }
    }
}
/// <summary>集合の中の、行の置き方。場所は、行の部分の先頭から数える。</summary>
internal interface IRowPlaces{
    /// <summary>行の部分が始まる場所。</summary>
    static abstract int Header(int count);
    /// <summary>行の終わり。番号 -1 なら0。</summary>
    static abstract int End(ReadOnlySpan<byte> set,int index);
    static abstract void SetEnd(Span<byte> set,int index,int end);
    /// <summary>先頭の <paramref name="head"/> 件の終わりはそのまま、<paramref name="from"/> から <paramref name="count"/> までの終わりは <paramref name="shift"/> だけずらして <paramref name="to"/> へ写す。</summary>
    static abstract void CopyEnds(ReadOnlySpan<byte> set,Span<byte> result,int head,int from,int count,int to,int shift);
    /// <summary>件数と長さが合うか。行の数によらず、一定の時間で調べる。</summary>
    static abstract bool Fits(ReadOnlySpan<byte> set,int count);
}
/// <summary>長さが同じ行を続けて置く。場所は掛け算で分かる。</summary>
internal readonly struct EvenPlaces<T>:IRowPlaces{
    public static int Header(int count)=>4;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static int End(ReadOnlySpan<byte> set,int index)=>(index+1)*Unsafe.SizeOf<T>();
    public static void SetEnd(Span<byte> set,int index,int end){
    }
    public static void CopyEnds(ReadOnlySpan<byte> set,Span<byte> result,int head,int from,int count,int to,int shift){
    }
    public static bool Fits(ReadOnlySpan<byte> set,int count)=>set.Length==4+(long)count*Unsafe.SizeOf<T>();
}
/// <summary>長さが違う行を続けて置き、その前に、行ごとの終わりを並べる。</summary>
internal readonly struct ListedPlaces:IRowPlaces{
    public static int Header(int count)=>checked(4+count*4);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static int End(ReadOnlySpan<byte> set,int index){
        if(index<0){
            return 0;
        }else{
            return BinaryPrimitives.ReadInt32LittleEndian(set[(4+index*4)..]);
        }
    }
    public static void SetEnd(Span<byte> set,int index,int end)=>BinaryPrimitives.WriteInt32LittleEndian(set[(4+index*4)..],end);
    public static void CopyEnds(ReadOnlySpan<byte> set,Span<byte> result,int head,int from,int count,int to,int shift){
        if(head!=0){
            set.Slice(4,head*4).CopyTo(result[4..]);
        }else{
        }
        for(var i=from;i<count;i++){
            SetEnd(result,to+i-from,End(set,i)+shift);
        }
    }
    public static bool Fits(ReadOnlySpan<byte> set,int count)=>4+count*4L<=set.Length&&End(set,count-1)==set.Length-4-count*4;
}
/// <summary>1行の書き方。</summary>
internal interface IFieldRow<T>{
    /// <summary>書き出す長さ。直せない文字列は、ここで例外になる。</summary>
    static abstract int Measure(ref T row);
    /// <summary>値をそろえずに書く。</summary>
    static abstract void Write(ref T row,Span<byte> to);
    /// <summary>書き出した行の値をそろえる。外から渡された値にだけ使う。</summary>
    static abstract void Normalize(Span<byte> row);
    static abstract T Read(ReadOnlySpan<byte> row);
}
/// <summary>参照を含まない行。メモリの中と同じ並びで、列と列のすき間は0にする。</summary>
internal readonly struct PlainRow<T>:IFieldRow<T>{
    private static readonly ValueStep[] Cleaning=ValueSteps.Of(typeof(T)).Cleaning;
    private static readonly ValueStep[] Normalizing=ValueSteps.Of(typeof(T)).Normalizing;
    public static int Measure(ref T row)=>Unsafe.SizeOf<T>();
    public static void Write(ref T row,Span<byte> to){
        MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<T,byte>(ref row),Unsafe.SizeOf<T>()).CopyTo(to);
        ValueStep.ApplyAll(Cleaning,to,Unsafe.SizeOf<T>());
    }
    public static void Normalize(Span<byte> row)=>ValueStep.ApplyAll(Normalizing,row,Unsafe.SizeOf<T>());
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static T Read(ReadOnlySpan<byte> row)=>Unsafe.ReadUnaligned<T>(ref MemoryMarshal.GetReference(row[..Unsafe.SizeOf<T>()]));
}
/// <summary>参照型を持つ構造体か、クラスの行。</summary>
internal readonly struct PackedRow<TKey,T>:IFieldRow<T> where T:IRecord<TKey>{
    private static ColumnLayout Layout=>FieldRows<TKey,T>.Layout!;
    public static int Measure(ref T row)=>Layout.Measure(ref FieldMemory.Start(ref row));
    public static void Write(ref T row,Span<byte> to)=>Layout.Write(ref FieldMemory.Start(ref row),to);
    public static void Normalize(Span<byte> row)=>Layout.Normalize(row);
    public static T Read(ReadOnlySpan<byte> row){
        var value=FieldMemory.Empty<T>();
        Layout.Read(row,ref FieldMemory.Start(ref value));
        return value;
    }
}
/// <summary>値が参照型の <see cref="FieldSet{T}"/> の行。null はないので、長さを付けずに中身だけを置く。</summary>
internal readonly struct ContentRow<TKey,T>:IFieldRow<T> where T:IRecord<TKey>{
    private static readonly ReferenceCodec Codec=ReferenceCodec.Create(typeof(TKey));
    private static ref object? Value(ref T row)=>ref FieldMemory.Reference(ref Unsafe.As<T,byte>(ref row),0);
    public static int Measure(ref T row)=>Codec.Measure(Value(ref row)!);
    public static void Write(ref T row,Span<byte> to)=>Codec.Write(Value(ref row)!,to);
    public static void Normalize(Span<byte> row)=>Codec.Normalize(row);
    public static T Read(ReadOnlySpan<byte> row){
        var value=default(T)!;
        Value(ref value)=Codec.Read(row);
        return value;
    }
}
/// <summary>書き出した2つの行のキーを、バイト順で比べる。</summary>
internal interface IRowOrder{
    static abstract int Compare(ReadOnlySpan<byte> a,ReadOnlySpan<byte> b);
}
/// <summary>行の全体がキー。</summary>
internal readonly struct WholeOrder:IRowOrder{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static int Compare(ReadOnlySpan<byte> a,ReadOnlySpan<byte> b)=>a.SequenceCompareTo(b);
}
/// <summary>キーの部分が1、2、4、8バイトの1か所。桁を逆にした整数として比べると、バイト順になる。</summary>
internal readonly struct NumberOrder<TKey,T>:IRowOrder where T:IRecord<TKey>{
    private static readonly int At=FieldRows<TKey,T>.Order[0].At;
    private static readonly int Length=FieldRows<TKey,T>.Order[0].Length;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static int Compare(ReadOnlySpan<byte> a,ReadOnlySpan<byte> b)=>Number(a).CompareTo(Number(b));
    /// <summary>長さは型ごとに決まっているので、使わない側は機械語から消える。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static ulong Number(ReadOnlySpan<byte> row){
        if(Length==4){
            return BinaryPrimitives.ReadUInt32BigEndian(row[At..]);
        }else if(Length==8){
            return BinaryPrimitives.ReadUInt64BigEndian(row[At..]);
        }else if(Length==2){
            return BinaryPrimitives.ReadUInt16BigEndian(row[At..]);
        }else{
            return row[At];
        }
    }
}
/// <summary>キーが1つの参照型の列。</summary>
internal readonly struct ContentOrder<TKey,T>:IRowOrder where T:IRecord<TKey>{
    private static readonly int Number=FieldRows<TKey,T>.Order[0].At;
    public static int Compare(ReadOnlySpan<byte> a,ReadOnlySpan<byte> b)=>FieldRows<TKey,T>.Layout!.Content(a,Number).SequenceCompareTo(FieldRows<TKey,T>.Layout!.Content(b,Number));
}
/// <summary>キーの列を、キーの型に宣言した順に1つずつ比べる。</summary>
internal readonly struct ColumnsOrder<TKey,T>:IRowOrder where T:IRecord<TKey>{
    public static int Compare(ReadOnlySpan<byte> a,ReadOnlySpan<byte> b){
        foreach(var part in FieldRows<TKey,T>.Order){
            int order;
            if(part.Length==0){
                order=FieldRows<TKey,T>.Layout!.Content(a,part.At).SequenceCompareTo(FieldRows<TKey,T>.Layout!.Content(b,part.At));
            }else{
                order=a.Slice(part.At,part.Length).SequenceCompareTo(b.Slice(part.At,part.Length));
            }
            if(order!=0){
                return order;
            }else{
            }
        }
        return 0;
    }
}
