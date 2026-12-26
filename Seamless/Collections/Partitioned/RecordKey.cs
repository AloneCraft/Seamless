using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// 行のどの列がキーになっているか。型ごとに1回だけ調べる。
/// 行に書かずにキーから戻す列は、列そのものがキーに入っていると <see cref="KeyOrigin"/> で確かめられた列だけ。
/// 確かめられないキーでは全部の列を書き、値を入れて試すのは、列だけの更新を断るためにだけ使う。
/// </summary>
internal static class RecordKey<TKey,TRecord> where TRecord:IRecord<TKey>{
    private readonly record struct Part(int From,int To,int Length,bool IsReference);
    /// <summary>列そのものがキーのときの、行の中の場所。そうでなければ -1。行の全体がキーのときは 0。</summary>
    private static readonly int Whole=-1;
    private static readonly Part[] Parts=[];
    /// <summary>キーから戻せる列。</summary>
    private static readonly global::System.Collections.Generic.HashSet<int> InKey=[];
    private static readonly global::System.Collections.Generic.HashSet<FieldInfo> Breaks=[];
    private static readonly bool Unknown;
    internal static readonly RowLayout<TRecord>? Layout;
    static RecordKey(){
        var type=typeof(TRecord);
        if(type.IsValueType){
            var fields=type.GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic);
            var origin=KeyOrigin.Of(type,typeof(TKey));
            if(origin is FieldInfo direct){
                InKey.Add(direct.MetadataToken);
                Whole=Padding.OffsetOf(type,direct);
            }else if(origin is KeyOrigin.WholeRow){
                InKey.UnionWith(fields.Select(static field=>field.MetadataToken));
                Whole=0;
            }else if(origin is KeyOrigin.Made made){
                Parts=PartsOf(made);
            }else{
                try{
                    Probe(fields);
                }catch(Exception error) when(error is not OutOfMemoryException){
                    // キーの計算が、空の行では例外になった。どの列を使うか分からない
                    Breaks.Clear();
                    Unknown=true;
                }
            }
        }else{
        }
        Layout=RowLayout<TRecord>.Create(IsOmitted);
        // Equals を自分で書いた行の中と、行から参照しているクラスの中はそろえない。そろえたキーから戻すと列の値が変わるので、キーの列も書く
        static bool IsOmitted(FieldInfo field)=>InKey.Contains(field.MetadataToken)&&!(StoredValue<TKey>.HasSteps&&(!typeof(TKey).IsValueType||ValueSteps.HasOwnEquality(typeof(TRecord))));
    }
    /// <summary>この列を変えるとキーが変わり、しかも列そのものがキーに入っていると確かめられていない。</summary>
    internal static bool BreaksKey(FieldInfo field)=>Unknown||Breaks.Contains(field);
    /// <summary>行に書かなかった列を、キーから戻す。</summary>
    internal static void Restore(ref TKey key,ref TRecord row){
        ref var to=ref Unsafe.As<TRecord,byte>(ref row);
        if(Whole>=0){
            Unsafe.As<byte,TKey>(ref Unsafe.Add(ref to,Whole))=key;
        }else{
            ref var from=ref Unsafe.As<TKey,byte>(ref key);
            foreach(var part in Parts){
                if(part.IsReference){
                    Unsafe.As<byte,object?>(ref Unsafe.Add(ref to,part.To))=Unsafe.As<byte,object?>(ref Unsafe.Add(ref from,part.From));
                }else{
                    Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref to,part.To),ref Unsafe.Add(ref from,part.From),(uint)part.Length);
                }
            }
        }
    }
    private static Part[] PartsOf(KeyOrigin.Made made){
        var parts=new List<Part>();
        foreach(var (field,origin) in made.Fields){
            if(origin is FieldInfo column&&(column.FieldType==typeof(string)||column.FieldType==typeof(byte[])||!Padding.ContainsReferences(column.FieldType))){
                var size=0;
                if(column.FieldType.IsValueType){
                    size=Padding.SizeOf(column.FieldType);
                }else{
                }
                parts.Add(new(Padding.OffsetOf(typeof(TKey),field),Padding.OffsetOf(typeof(TRecord),column),size,size==0));
                InKey.Add(column.MetadataToken);
            }else{
            }
        }
        return parts.ToArray();
    }
    /// <summary>確かめるために値を入れる列。<paramref name="Size"/> が0なら参照型。<paramref name="IsFilled"/> が false の型は、確かめない。</summary>
    private readonly record struct Column(FieldInfo Field,int At,int Size,bool IsFilled,SampleValue[] Samples){
        internal static Column Of(FieldInfo field){
            var type=field.FieldType;
            var at=Padding.OffsetOf(typeof(TRecord),field);
            if(!type.IsValueType){
                return new(field,at,0,type==typeof(string)||type==typeof(byte[]),[]);
            }else if(Padding.ContainsReferences(type)){
                return new(field,at,Padding.SizeOf(type),false,[]);
            }else{
                return new(field,at,Padding.SizeOf(type),true,SampleValue.Of(type,field));
            }
        }
        internal bool HasFlag=>this.Samples.Any(static sample=>sample.IsFlag);
        /// <summary>列に目印の値を入れる。利用者の計算に渡すので、その型として正しい値だけを入れる。</summary>
        internal void Fill(ref TRecord row,byte mark,Random? flags){
            ref var place=ref Unsafe.Add(ref Unsafe.As<TRecord,byte>(ref row),this.At);
            if(this.Field.FieldType==typeof(string)){
                Unsafe.As<byte,object?>(ref place)=new string((char)mark,2);
            }else if(this.Field.FieldType==typeof(byte[])){
                Unsafe.As<byte,object?>(ref place)=new byte[]{mark};
            }else{
                MemoryMarshal.CreateSpan(ref place,this.Size).Fill(mark);
                foreach(var sample in this.Samples){
                    sample.Write(ref place,mark,flags);
                }
            }
        }
    }
    /// <summary>列を1つずつ変えて、キーが変わる列を集める。値を変えるのは、ほかの列の中身で変わり方が違うことがあるため。</summary>
    private static void Probe(FieldInfo[] fields){
        const int Usual=3;
        const int WithFlags=16;
        var columns=Array.ConvertAll(fields,Column.Of);
        // bool は2つの値しかなく、ほかの bool との組み合わせで偶然同じ値になりやすい。組み合わせを変えて、多く確かめる
        var turns=Usual;
        if(columns.Any(static column=>column.HasFlag)){
            turns=WithFlags;
        }else{
        }
        for(var target=0;target<columns.Length;target++){
            var random=new Random(1);
            for(var turn=0;turn<turns;turn++){
                var others=turn;
                Random? flags=null;
                if(turn>=Usual){
                    others=1+turn%2;
                    flags=random;
                }else{
                }
                var row=default(TRecord)!;
                for(var i=0;i<columns.Length;i++){
                    if(i!=target&&others!=0&&columns[i].IsFilled){
                        columns[i].Fill(ref row,(byte)(others*17+i%16),flags);
                    }else{
                    }
                }
                var before=row.Key;
                if(!columns[target].IsFilled){
                    break;
                }else{
                }
                columns[target].Fill(ref row,(byte)(101+others),null);
                if(!EqualityComparer<TKey>.Default.Equals(before,row.Key)){
                    Breaks.Add(columns[target].Field);
                    break;
                }else{
                }
            }
        }
    }
}
