using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Seamless.Database;

internal interface IRelationStorage{
    object BackingTable{get;}
}

/// <summary>集合式で表の内容を置き換える、関係代入用の行集合。</summary>
[CollectionBuilder(typeof(RelationBuilder),nameof(RelationBuilder.Create))]
public class Relation<TKey,TRecord>:IEnumerable<TRecord>,IRelationStorage where TKey:notnull{
    internal Relation(Table<TKey,TRecord> backing)=>this.Backing=backing;
    public Relation(IEnumerable<TRecord> rows):this(new Table<TKey,TRecord>(rows)){}

    internal Table<TKey,TRecord> Backing{get;}
    object IRelationStorage.BackingTable=>this.Backing;
    public int Count=>this.Backing.Count;
    public long LongCount=>this.Backing.LongCount;
    // 中身はそろえた値で持つ(RelationValues)。引く値もそろえてから引く。NULL・NaN を含む行は無い。
    public bool Contains(TRecord row)=>RelationValues<TRecord>.TryAdmit(row,out var admitted)&&this.Backing.Contains(admitted);
    public TRecord this[TKey key]=>this.Backing[RelationValues<TKey>.TryAdmit(key,out var admitted)?admitted:key];
    public Relation<TKey,TRecord> Where(Func<TRecord,bool> predicate)=>new(this.Backing.Where(predicate));
    public Relation<TKey,TRecord> Union(IEnumerable<TRecord> rows)=>new(this.Backing.Union(rows));
    public Relation<TKey,TRecord> Except(IEnumerable<TRecord> rows)=>new(this.Backing.Except(rows));
    public Relation<TKey,TRecord> Intersect(IEnumerable<TRecord> rows)=>new(this.Backing.Intersect(rows));
    public static Relation<TKey,TRecord> operator +(Relation<TKey,TRecord> relation,IEnumerable<TRecord> rows)=>relation.Union(rows);
    public static Relation<TKey,TRecord> operator -(Relation<TKey,TRecord> relation,IEnumerable<TRecord> rows)=>relation.Except(rows);
    public static Relation<TKey,TRecord> operator &(Relation<TKey,TRecord> relation,IEnumerable<TRecord> rows)=>relation.Intersect(rows);
    public IEnumerator<TRecord> GetEnumerator()=>this.Backing.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();
}

/// <summary>全列をキーとする関係代入用の行集合。</summary>
[CollectionBuilder(typeof(RelationBuilder),nameof(RelationBuilder.Create))]
public sealed class Relation<TRecord>:Relation<TRecord,TRecord> where TRecord:notnull{
    internal Relation(Table<TRecord,TRecord> backing):base(backing){}
    public Relation(IEnumerable<TRecord> rows):base(rows){}

    public new Relation<TRecord> Where(Func<TRecord,bool> predicate)=>new(this.Backing.Where(predicate));
    public new Relation<TRecord> Union(IEnumerable<TRecord> rows)=>new(this.Backing.Union(rows));
    public new Relation<TRecord> Except(IEnumerable<TRecord> rows)=>new(this.Backing.Except(rows));
    public new Relation<TRecord> Intersect(IEnumerable<TRecord> rows)=>new(this.Backing.Intersect(rows));
    public static Relation<TRecord> operator +(Relation<TRecord> relation,IEnumerable<TRecord> rows)=>relation.Union(rows);
    public static Relation<TRecord> operator -(Relation<TRecord> relation,IEnumerable<TRecord> rows)=>relation.Except(rows);
    public static Relation<TRecord> operator &(Relation<TRecord> relation,IEnumerable<TRecord> rows)=>relation.Intersect(rows);
}

public static class RelationBuilder{
    public static Relation<TKey,TRecord> Create<TKey,TRecord>(ReadOnlySpan<TRecord> rows) where TKey:notnull=>new(rows.ToArray());
    public static Relation<TRecord> Create<TRecord>(ReadOnlySpan<TRecord> rows) where TRecord:notnull=>new(rows.ToArray());
}
