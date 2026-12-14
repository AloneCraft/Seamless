using System;
using System.Collections.Immutable;
using System.Linq;
using System.Collections.Generic;
namespace Shared.Database.Generation;

/// <summary>型の分類(言語仕様6.6の表)。</summary>
internal enum RelationalTypeCategory{
    Bool,
    /// <summary><c>int</c>・<c>long</c>・<c>decimal</c>・<c>double</c>。</summary>
    Numeric,
    String,
    /// <summary>数値以外で順序のある型(<c>DateTime</c> など)。</summary>
    Ordered,
    /// <summary>上のどれでもない列の型。同じ型どうしの <c>==</c>・<c>!=</c> とキーにだけ使える。</summary>
    Other,
}

/// <summary>
/// `.rel` の式と列の型。<see cref="Name"/> は C# で書く型の名前(<c>int</c>、<c>System.DateTime</c> など)。
/// <see cref="NumericRank"/> は数値の型の広げる順(int=1、long=2、decimal=3、double=4)。数値でなければ0。
/// </summary>
internal sealed record RelationalType(string Name,RelationalTypeCategory Category,int NumericRank){
    public static readonly RelationalType Bool=new("bool",RelationalTypeCategory.Bool,0);
    public static readonly RelationalType Int=new("int",RelationalTypeCategory.Numeric,1);
    public static readonly RelationalType Long=new("long",RelationalTypeCategory.Numeric,2);
    public static readonly RelationalType Decimal=new("decimal",RelationalTypeCategory.Numeric,3);
    public static readonly RelationalType Double=new("double",RelationalTypeCategory.Numeric,4);
    public static readonly RelationalType String=new("string",RelationalTypeCategory.String,0);

    /// <summary>順序のある型(<c>DateTime</c>・<c>DateTimeOffset</c>・<c>DateOnly</c>・<c>TimeOnly</c>・<c>TimeSpan</c>)。</summary>
    public static RelationalType Ordered(string name)=>new(name,RelationalTypeCategory.Ordered,0);

    /// <summary>そのほかの型(<c>Guid</c>・<c>short</c>・列挙型など)。</summary>
    public static RelationalType Other(string name)=>new(name,RelationalTypeCategory.Other,0);

    public bool IsNumeric=>this.Category==RelationalTypeCategory.Numeric;

    /// <summary><c>min</c>・<c>max</c>・<c>&lt;</c> などに使える(数値か、順序のある型)。</summary>
    public bool IsOrdered=>this.Category==RelationalTypeCategory.Numeric||this.Category==RelationalTypeCategory.Ordered;

    /// <summary>`.rel` に書ける組み込みの型の名前(引数の型に使う)。</summary>
    public static bool TryGetKeyword(string name,out RelationalType type){
        switch(name){
            case "bool":
                type=Bool;
                return true;
            case "int":
                type=Int;
                return true;
            case "long":
                type=Long;
                return true;
            case "decimal":
                type=Decimal;
                return true;
            case "double":
                type=Double;
                return true;
            case "string":
                type=String;
                return true;
            default:
                type=Bool;
                return false;
        }
    }

    /// <summary>
    /// 2つの数値の型を C# と同じに広げた型(int → long → decimal、int・long → double)。
    /// <c>decimal</c> と <c>double</c> は混ぜられないので偽。
    /// </summary>
    public static bool TryWiden(RelationalType left,RelationalType right,out RelationalType result){
        result=left;
        if(!left.IsNumeric||!right.IsNumeric){
            return false;
        }
        var mixed=(left.NumericRank==3&&right.NumericRank==4)||(left.NumericRank==4&&right.NumericRank==3);
        if(mixed){
            return false;
        }
        if(right.NumericRank>left.NumericRank){
            result=right;
        }
        return true;
    }

    public override string ToString()=>this.Name;
}

/// <summary>列1つ(名前と型)。</summary>
internal sealed record RelationalColumn(string Name,RelationalType Type);

/// <summary>
/// 見出し(列の名前と型の並び)。名前は重ならない。並びは生成する C# の行型の並びに使う(言語仕様6.2)。
/// </summary>
internal sealed record RelationalHeading(ImmutableArray<RelationalColumn>Columns){
    // 入力ごとに、現在の見出しのうちその入力で修飾できる列名だけを持つ。自然結合のキーは両側に残る。
    internal ImmutableDictionary<string,ImmutableHashSet<string>> Inputs{get;init;}=ImmutableDictionary<string,ImmutableHashSet<string>>.Empty;
    internal RelationalHeading AsInput(string name)=>this with{
        Inputs=ImmutableDictionary<string,ImmutableHashSet<string>>.Empty.Add(name,this.Columns.Select(column=>column.Name).ToImmutableHashSet())
    };
    internal RelationalHeading SelectColumns(ImmutableArray<RelationalColumn> columns,IEnumerable<string> retained){
        var names=retained.ToImmutableHashSet();
        return new(columns){Inputs=this.Inputs.ToImmutableDictionary(pair=>pair.Key,pair=>pair.Value.Intersect(names))};
    }
    public int IndexOf(string name){
        for(var i=0;i<this.Columns.Length;i++){
            if(string.Equals(this.Columns[i].Name,name,StringComparison.Ordinal)){
                return i;
            }
        }
        return -1;
    }

    /// <summary>列の名前と型の集合が同じか(並びは見ない)。</summary>
    public bool SameSetAs(RelationalHeading other){
        if(this.Columns.Length!=other.Columns.Length){
            return false;
        }
        foreach(var column in this.Columns){
            var index=other.IndexOf(column.Name);
            if(index<0||other.Columns[index].Type!=column.Type){
                return false;
            }
        }
        return true;
    }

    public override string ToString()=>string.Join(", ",System.Linq.Enumerable.Select(this.Columns,column=>column.Name+": "+column.Type));
}
