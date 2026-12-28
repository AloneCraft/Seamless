using System;
using System.Collections.Generic;
using Seamless.Collections;

namespace Seamless.Database;

/// <summary>
/// Relation に入れる値の検査と、正規の形へのそろえ(Document/関係代数言語/RelationとManagerの設計.md の3)。
/// 値は、ほかの保存先と同じ部品(StoredValue)でそろえる。
/// C# の等しさとバイト列の等しさが食い違う値を1つの形にそろえ、メモリの比べ方と保存・退避のバイト列の比べ方を一致させる。
/// NULL と NaN は Relation に入れられない。
/// </summary>
internal static class RelationValues<TRecord>{
    /// <summary>入れる行。NULL・NaN があれば例外。値はそろえて返す。</summary>
    internal static TRecord Admit(TRecord row){
        if(TryAdmit(row,out var admitted)){return admitted;}
        throw new RelationValueException(typeof(TRecord),row);
    }

    /// <summary>突き合わせに使う行(差・共通部分の右辺)。NULL・NaN のある行は Relation に無いので false。</summary>
    internal static bool TryAdmit(TRecord row,out TRecord admitted){
        if(StoredValue<TRecord>.HasNullOrNaN(row)){admitted=row;return false;}
        admitted=StoredValue<TRecord>.Normalize(row);
        return true;
    }

    internal static IEnumerable<TRecord> AdmitAll(IEnumerable<TRecord> rows){
        ArgumentNullException.ThrowIfNull(rows);
        if(StoredValue<TRecord>.IsPlain){return rows;}
        return Iterate(rows);
        static IEnumerable<TRecord> Iterate(IEnumerable<TRecord> rows){foreach(var row in rows){yield return Admit(row);}}
    }

    internal static IEnumerable<TRecord> MatchableOnly(IEnumerable<TRecord> rows){
        ArgumentNullException.ThrowIfNull(rows);
        if(StoredValue<TRecord>.IsPlain){return rows;}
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
