using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// 行のどの列がキーになっているか。型ごとに1回だけ調べる。
/// キーが列そのものでなく計算で作られるときは、列を1つずつ変えて、キーのどこが変わるかを見る。
/// </summary>
internal static class RecordKey<TKey,TRecord> where TRecord:IRecord<TKey>{
    private readonly record struct Part(int From,int To,int Length,bool IsReference);
    /// <summary>列そのものがキーのときの、行の中の場所。そうでなければ -1。</summary>
    private static readonly int Whole=-1;
    private static readonly Part[] Parts=[];
    private static readonly global::System.Collections.Generic.HashSet<FieldInfo> InKey=[];
    private static readonly global::System.Collections.Generic.HashSet<FieldInfo> Breaks=[];
    private static readonly bool Unknown;
    internal static readonly RowLayout<TRecord>? Layout;
    static RecordKey(){
        var type=typeof(TRecord);
        if(type.IsValueType){
            var fields=type.GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic);
            if(KeyField(type,fields) is {} direct){
                InKey.Add(direct);
                Whole=Padding.OffsetOf(type,direct);
            }else{
                try{
                    Parts=Probe(fields);
                }catch(Exception error) when(error is not OutOfMemoryException){
                    // キーの計算が、空の行では例外になった。どの列がキーか分からない
                    InKey.Clear();
                    Breaks.Clear();
                    Unknown=true;
                }
            }
        }else{
        }
        Layout=RowLayout<TRecord>.Create(IsOmitted);
        // Equals を自分で書いた行の中と、行から参照しているクラスの中はそろえない。そろえたキーから戻すと列の値が変わるので、キーの列も書く
        static bool IsOmitted(FieldInfo field)=>InKey.Contains(field)&&!(StoredValue<TKey>.HasSteps&&(!typeof(TKey).IsValueType||ValueSteps.HasOwnEquality(typeof(TRecord))));
    }
    /// <summary>この列を変えるとキーが変わり、しかもキーの中の1か所にそのまま入っているのではない。</summary>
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
    /// <summary>Key が列そのものなら、その列。</summary>
    private static FieldInfo? KeyField(Type type,FieldInfo[] fields){
        var map=type.GetInterfaceMap(typeof(IRecord<TKey>));
        var getter=map.TargetMethods[Array.FindIndex(map.InterfaceMethods,static method=>method.Name=="get_Key")];
        if(getter.IsDefined(typeof(CompilerGeneratedAttribute),false)&&getter.Name.StartsWith("get_",StringComparison.Ordinal)){
            var name="<"+getter.Name[4..]+">k__BackingField";
            return fields.FirstOrDefault(field=>field.Name==name&&field.FieldType==typeof(TKey));
        }else{
            return null;
        }
    }
    /// <summary>確かめるために値を入れる列。<paramref name="Size"/> が0なら参照型。<paramref name="IsFilled"/> が false の型は、キーの列にならない。</summary>
    private readonly record struct Column(FieldInfo Field,int At,int Size,bool IsFilled,SampleValue[] Samples){
        internal static Column Of(FieldInfo field){
            var type=field.FieldType;
            var at=Padding.OffsetOf(typeof(TRecord),field);
            if(!type.IsValueType){
                return new(field,at,0,type==typeof(string)||type==typeof(byte[]),[]);
            }else if(Padding.ContainsReferences(type)){
                return new(field,at,Padding.SizeOf(type),false,[]);
            }else{
                return new(field,at,Padding.SizeOf(type),true,SampleValue.Of(type));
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
    private static Part[] Probe(FieldInfo[] fields){
        // キーの列。キーが1つの値なら、全体を1つの列と見る
        var leaves=new List<(Type Type,int At)>();
        if(typeof(TKey).IsValueType&&!typeof(TKey).IsPrimitive&&!typeof(TKey).IsEnum){
            foreach(var field in typeof(TKey).GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)){
                leaves.Add((field.FieldType,Padding.OffsetOf(typeof(TKey),field)));
            }
        }else{
        }
        const int Usual=3;
        const int WithFlags=16;
        var columns=Array.ConvertAll(fields,Column.Of);
        // bool は2つの値しかなく、ほかの bool との組み合わせで偶然同じ値になりやすい。組み合わせを変えて、多く確かめる
        var turns=Usual;
        if(columns.Any(static column=>column.HasFlag)){
            turns=WithFlags;
        }else{
        }
        var parts=new List<Part>();
        for(var target=0;target<columns.Length;target++){
            var (field,at,size,isFilled,_)=columns[target];
            var random=new Random(1);
            var changes=false;
            List<int>? places=null;
            // ほかの列が全部0のときだけ列と同じ値になる計算もあるので、ほかの列の中身を変えて何度か確かめる
            for(var turn=0;turn<turns;turn++){
                var others=turn;
                Random? flags=null;
                if(turn>=Usual){
                    if(changes&&places!.Count==0){
                        // 計算で使う列と決まった
                        break;
                    }else{
                    }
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
                if(!isFilled){
                    break;
                }else{
                }
                columns[target].Fill(ref row,(byte)(101+others),null);
                var after=row.Key;
                if(Same(ref before,ref after)){
                    // 変わらない値を持つ場所は、この列の置き場ではない
                    places=[];
                    continue;
                }else{
                }
                changes=true;
                var found=new List<int>();
                if(field.FieldType==typeof(TKey)&&Holds(ref after,0,ref row,at,size)){
                    found.Add(0);
                }else{
                    foreach(var leaf in leaves){
                        if(leaf.Type==field.FieldType&&Holds(ref after,leaf.At,ref row,at,size)&&OnlyLeaf(leaf.At,leaf.Type,ref before,after)){
                            found.Add(leaf.At);
                        }else{
                        }
                    }
                }
                if(places is null){
                    places=found;
                }else{
                    places=places.Intersect(found).ToList();
                }
            }
            if(!changes){
                continue;
            }else if(places!.Count!=0){
                parts.Add(new(places[0],at,size,size==0));
                InKey.Add(field);
            }else{
                Breaks.Add(field);
            }
        }
        return parts.ToArray();
        static bool Holds(ref TKey key,int from,ref TRecord row,int at,int size){
            ref var held=ref Unsafe.Add(ref Unsafe.As<TKey,byte>(ref key),from);
            ref var given=ref Unsafe.Add(ref Unsafe.As<TRecord,byte>(ref row),at);
            if(size==0){
                return ReferenceEquals(Unsafe.As<byte,object?>(ref held),Unsafe.As<byte,object?>(ref given));
            }else{
                return MemoryMarshal.CreateSpan(ref held,size).SequenceEqual(MemoryMarshal.CreateSpan(ref given,size));
            }
        }
        static bool Same(ref TKey a,ref TKey b)=>EqualityComparer<TKey>.Default.Equals(a,b);
        // この場所を元に戻したキーが、変える前のキーと同じか
        static bool OnlyLeaf(int at,Type type,ref TKey usual,TKey changed){
            ref var from=ref Unsafe.Add(ref Unsafe.As<TKey,byte>(ref usual),at);
            ref var to=ref Unsafe.Add(ref Unsafe.As<TKey,byte>(ref changed),at);
            if(type.IsValueType){
                Unsafe.CopyBlockUnaligned(ref to,ref from,(uint)Padding.SizeOf(type));
            }else{
                Unsafe.As<byte,object?>(ref to)=Unsafe.As<byte,object?>(ref from);
            }
            return Same(ref usual,ref changed);
        }
    }
}
