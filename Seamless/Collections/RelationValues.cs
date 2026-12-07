using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Seamless.Collections;

namespace Seamless.Database;

/// <summary>
/// Relation に入れる値の検査と、正規の形へのそろえ(Document/関係代数言語/RelationとManagerの設計.md の3)。
/// C# の等しさとバイト列の等しさが食い違う値を1つの形にそろえ、メモリの比べ方と保存・退避のバイト列の比べ方を一致させる。
/// NULL と NaN は Relation に入れられない。
/// </summary>
internal static class RelationValues<TRecord>{
    private delegate bool StructAdmitter(ref TRecord row);
    private delegate bool ClassAdmitter(TRecord row);

    // どちらも null なら、そろえる物も調べる物も無い型(int だけの行など)。
    private static readonly StructAdmitter? admitStruct;
    private static readonly ClassAdmitter? admitClass;

    static RelationValues(){
        var steps=RelationValueSteps.Plan(typeof(TRecord));
        if(steps.Count==0){return;}
        if(typeof(TRecord).IsValueType){admitStruct=RelationValueSteps.Emit<StructAdmitter>(typeof(TRecord).MakeByRefType(),steps);}
        else{admitClass=RelationValueSteps.Emit<ClassAdmitter>(typeof(TRecord),steps);}
    }

    /// <summary>入れる行。NULL・NaN があれば例外。値はそろえて返す。</summary>
    internal static TRecord Admit(TRecord row){
        if(TryAdmit(row,out var admitted)){return admitted;}
        throw new RelationValueException(typeof(TRecord),row);
    }

    /// <summary>突き合わせに使う行(差・共通部分の右辺)。NULL・NaN のある行は Relation に無いので false。</summary>
    internal static bool TryAdmit(TRecord row,out TRecord admitted){
        if(row is null){admitted=row;return false;}
        if(admitStruct is not null){
            admitted=row;
            return admitStruct(ref admitted);
        }
        if(admitClass is not null){
            // 利用者の物を書き換えないよう、写しをそろえる。
            admitted=(TRecord)RelationValueSteps.Clone(row);
            return admitClass(admitted);
        }
        admitted=row;
        return true;
    }

    internal static IEnumerable<TRecord> AdmitAll(IEnumerable<TRecord> rows){
        ArgumentNullException.ThrowIfNull(rows);
        if(admitStruct is null&&admitClass is null&&typeof(TRecord).IsValueType){return rows;}
        return Iterate(rows);
        static IEnumerable<TRecord> Iterate(IEnumerable<TRecord> rows){foreach(var row in rows){yield return Admit(row);}}
    }

    internal static IEnumerable<TRecord> MatchableOnly(IEnumerable<TRecord> rows){
        ArgumentNullException.ThrowIfNull(rows);
        if(admitStruct is null&&admitClass is null&&typeof(TRecord).IsValueType){return rows;}
        return Iterate(rows);
        static IEnumerable<TRecord> Iterate(IEnumerable<TRecord> rows){foreach(var row in rows){if(TryAdmit(row,out var admitted)){yield return admitted;}}}
    }
}

/// <summary>関係代入の右辺の式の木の葉(外から入る行)を包み、Relation に入る値をそろえる。</summary>
internal static class RelationAdmission{
    // 足す行・入れる行は検査してそろえる(NULL・NaN なら代入全体を取り消す)。差・共通部分の右辺は突き合わせにだけ使うので、
    // NULL・NaN を含む行(Relation に無い行)を外してそろえる。左端の表そのもの(Source)は Relation の中身なので、そろっている。
    internal static Table<TKey,TRecord> Admit<TKey,TRecord>(Table<TKey,TRecord> value) where TKey:notnull{
        ArgumentNullException.ThrowIfNull(value);
        if(value.Expression is null){return value;}
        return Table<TKey,TRecord>.FromExpression(Admit(value.Expression));
    }

    private static TableExpression<TKey,TRecord> Admit<TKey,TRecord>(TableExpression<TKey,TRecord> expression) where TKey:notnull=>expression switch{
        TableExpression<TKey,TRecord>.Source=>expression,
        TableExpression<TKey,TRecord>.Rows rows=>new TableExpression<TKey,TRecord>.Rows(RelationValues<TRecord>.AdmitAll(rows.Values)),
        TableExpression<TKey,TRecord>.Filter filter=>new TableExpression<TKey,TRecord>.Filter(Admit(filter.Input),filter.Predicate),
        TableExpression<TKey,TRecord>.Union union=>new TableExpression<TKey,TRecord>.Union(Admit(union.Left),RelationValues<TRecord>.AdmitAll(union.Right)),
        TableExpression<TKey,TRecord>.Except except=>new TableExpression<TKey,TRecord>.Except(Admit(except.Left),RelationValues<TRecord>.MatchableOnly(except.Right)),
        TableExpression<TKey,TRecord>.Intersect intersect=>new TableExpression<TKey,TRecord>.Intersect(Admit(intersect.Left),RelationValues<TRecord>.MatchableOnly(intersect.Right)),
        _=>throw new NotSupportedException("関係代入の式の形が分かりません: "+expression.GetType().Name)
    };
}

/// <summary>Relation に NULL・NaN を入れようとした。代入は取り消される。</summary>
internal sealed class RelationValueException(Type rowType,object? row)
    :InvalidOperationException($"Relation には NULL または NaN を含む行を入れられません。行の型: {rowType.Name}、行: {row}。代入は取り消しました。"){
    /// <summary>入れようとした行の型。</summary>
    public Type RowType{get;}=rowType;
}

internal static class RelationValueSteps{
    internal readonly record struct Step(FieldInfo[] Path,MethodInfo Action);

    private static readonly MethodInfo memberwiseClone=typeof(object).GetMethod("MemberwiseClone",BindingFlags.Instance|BindingFlags.NonPublic)!;
    internal static object Clone(object value)=>memberwiseClone.Invoke(value,null)!;

    internal static List<Step> Plan(Type type){
        var steps=new List<Step>();
        // 行そのものが string の Relation は、行が null でないかだけを見る(TryAdmit の先頭)。
        if(type==typeof(string)){return steps;}
        if(Leaf(type) is{} root){
            // 行そのものが葉の型(Relation<double> など)は、行の場所をそのまま渡す。
            steps.Add(new([],root));
            return steps;
        }
        Walk(type,[],steps,0);
        return steps;
    }

    private static void Walk(Type type,FieldInfo[] path,List<Step> steps,int depth){
        if(depth>32){throw new NotSupportedException("Relation の行型の入れ子が深すぎます: "+type.FullName);}
        foreach(var field in type.GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)){
            FieldInfo[] fieldPath=[..path,field];
            if(Leaf(field.FieldType) is{} action){steps.Add(new(fieldPath,action));continue;}
            if(field.FieldType.IsValueType&&!field.FieldType.IsPrimitive&&!field.FieldType.IsEnum&&!IsPlainSystemValue(field.FieldType)){
                Walk(field.FieldType,fieldPath,steps,depth+1);
            }
        }
    }

    // そろえ方を持つ型。戻り値は (ref 値)=>bool の手順。
    private static MethodInfo? Leaf(Type type){
        string? name=null;
        if(type==typeof(string)){name=nameof(String);}
        else if(type==typeof(double)){name=nameof(Double);}
        else if(type==typeof(float)){name=nameof(Single);}
        else if(type==typeof(Half)){name=nameof(Half);}
        else if(type==typeof(decimal)){name=nameof(Decimal);}
        else if(type==typeof(DateTime)){name=nameof(DateTime);}
        else if(type==typeof(DateTimeOffset)){name=nameof(DateTimeOffset);}
        if(name is null){return null;}
        return typeof(RelationValueSteps).GetMethod(name,BindingFlags.Static|BindingFlags.NonPublic)!;
    }

    // 中にそろえる物を持たない System の値の型。中の非公開のフィールドまで降りない。
    private static bool IsPlainSystemValue(Type type)=>type==typeof(Guid)||type==typeof(TimeSpan)||type==typeof(DateOnly)||type==typeof(TimeOnly)
        ||type==typeof(Int128)||type==typeof(UInt128)||type==typeof(char)||type==typeof(bool);

    internal static TDelegate Emit<TDelegate>(Type parameter,List<Step> steps) where TDelegate:Delegate{
        var method=new DynamicMethod("AdmitRelationRow",typeof(bool),[parameter],typeof(RelationValueSteps).Module,skipVisibility:true);
        var il=method.GetILGenerator();
        var reject=il.DefineLabel();
        foreach(var step in steps){
            il.Emit(OpCodes.Ldarg_0);
            foreach(var field in step.Path){il.Emit(OpCodes.Ldflda,field);}
            il.Emit(OpCodes.Call,step.Action);
            il.Emit(OpCodes.Brfalse,reject);
        }
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(reject);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        return (TDelegate)method.CreateDelegate(typeof(TDelegate));
    }

    private static bool String(ref string value)=>value is not null;

    // double・float・Half・decimal・DateTimeOffset は、実行基盤の既定の正規化(ScalarNormalization)と同じ形にそろえる
    // (-0 を 0 に、decimal は末尾の0を除く、DateTimeOffset は時差0へ)。どれも C# で等しい値を同じ1つの値に写す。

    private static bool Double(ref double value){
        if(double.IsNaN(value)){return false;}
        value=ScalarNormalization.Normalize(value);
        return true;
    }

    private static bool Single(ref float value){
        if(float.IsNaN(value)){return false;}
        value=ScalarNormalization.Normalize(value);
        return true;
    }

    private static bool Half(ref Half value){
        if(global::System.Half.IsNaN(value)){return false;}
        value=ScalarNormalization.Normalize(value);
        return true;
    }

    private static bool Decimal(ref decimal value){
        value=ScalarNormalization.Normalize(value);
        return true;
    }

    private static bool DateTimeOffset(ref DateTimeOffset value){
        value=ScalarNormalization.Normalize(value);
        return true;
    }

    // C# の DateTime の等しさは時刻(ティック)だけを見る。時刻を変えずに種類を UTC にそろえる(2026-12-06 利用者の決定)。
    // UTC と「指定なし」の値は ScalarNormalization と同じ結果になる。ScalarNormalization はローカル時刻を UTC へ換算するが、
    // 換算は時刻を変えるので、C# で等しい値が別の行に、違う値が1行になり、動かす機械の時差で結果が変わる。ここでは換算しない。
    private static bool DateTime(ref DateTime value){
        if(value.Kind!=DateTimeKind.Utc){value=global::System.DateTime.SpecifyKind(value,DateTimeKind.Utc);}
        return true;
    }
}
