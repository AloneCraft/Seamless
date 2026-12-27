using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// 行のどの列がキーになっているか。型ごとに1回だけ調べる。
/// 行に書かずにキーから戻す列は、列そのものがキーに入っていると <see cref="KeyOrigin"/> で確かめられた列だけ。
/// 確かめられないキーでは全部の列を書き、列だけの更新を断る。値を入れて試しても、まれな値のときだけキーに使う列を見落とすため。
/// </summary>
internal static class RecordKey<TKey,TRecord> where TRecord:IRecord<TKey>{
    private readonly record struct Part(int From,int To,int Length,bool IsReference);
    /// <summary>列そのものがキーのときの、行の中の場所。そうでなければ -1。行の全体がキーのときは 0。</summary>
    private static readonly int Whole=-1;
    private static readonly Part[] Parts=[];
    /// <summary>キーから戻せる列。</summary>
    private static readonly global::System.Collections.Generic.HashSet<int> InKey=[];
    /// <summary>キーが列そのものだと確かめられない。どの列を変えるとキーが変わるか分からないので、列だけの更新はできない。</summary>
    internal static readonly bool IsComputed;
    internal static readonly RowLayout<TRecord>? Layout;
    /// <summary>変換して書き出した固定長の行の中で、キーがそのまま置いてある場所。なければ -1。</summary>
    internal static readonly int SavedAt=-1;
    /// <summary>変換して書き出した固定長の行から、キーの列だけを読む手順。キーが列を並べただけの構造体でなければ null。</summary>
    internal static readonly SavedPlan? SavedKey;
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
                IsComputed=true;
            }
        }else{
        }
        Layout=RowLayout<TRecord>.Create(IsOmitted);
        if(Layout is not null&&!RuntimeHelpers.IsReferenceOrContainsReferences<TRecord>()&&!RuntimeHelpers.IsReferenceOrContainsReferences<TKey>()&&!SavedForm<TRecord>.IsMemory){
            var origin=KeyOrigin.Of(type,typeof(TKey));
            if(origin is FieldInfo direct){
                SavedAt=Layout.PlaceOf(direct);
            }else if(origin is KeyOrigin.WholeRow){
                SavedAt=0;
            }else if(origin is KeyOrigin.Made made&&made.Fields.All(static pair=>pair.Origin is FieldInfo)){
                SavedKey=SavedPlan.Of(made.Fields.Select(static pair=>new PlacedColumn(pair.Field.FieldType,pair.Field,Padding.OffsetOf(typeof(TKey),pair.Field),Layout.PlaceOf((FieldInfo)pair.Origin))),0);
            }else{
            }
        }else{
        }
        // Equals を自分で書いた行の中と、行から参照しているクラスの中はそろえない。そろえたキーから戻すと列の値が変わるので、キーの列も書く
        static bool IsOmitted(FieldInfo field)=>InKey.Contains(field.MetadataToken)&&!(StoredValue<TKey>.HasSteps&&(!typeof(TKey).IsValueType||ValueSteps.HasOwnEquality(typeof(TRecord))));
    }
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
}
