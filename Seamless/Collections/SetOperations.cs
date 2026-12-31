using System;
using System.Collections.Generic;
namespace Seamless.Collections;
/// <summary>集合どうしの演算の、どの保存先でも同じ部分。</summary>
internal static class SetOperations {
    public static void ExceptWith<TRecord>(ICollection<TRecord> target,ISet<TRecord> other) {
        ArgumentNullException.ThrowIfNull(other);
        foreach(var item in other)
            target.Remove(item);
    }

    public static void IntersectWith<TRecord>(ICollection<TRecord> target,ISet<TRecord> other) {
        ArgumentNullException.ThrowIfNull(other);
        var toRemove = new List<TRecord>();
        foreach(var item in target) {
            if(!other.Contains(item))
                toRemove.Add(item);
        }
        foreach(var item in toRemove)
            target.Remove(item);
    }

    public static bool IsSubsetOf<TRecord>(ISet<TRecord> target,ISet<TRecord> other) {
        ArgumentNullException.ThrowIfNull(other);
        if(target.GetLongCount()>other.GetLongCount())
            return false;
        foreach(var item in target) {
            if(!other.Contains(item))
                return false;
        }
        return true;
    }

    public static bool IsSupersetOf<TRecord>(ISet<TRecord> target,ISet<TRecord> other) {
        ArgumentNullException.ThrowIfNull(other);
        foreach(var item in other) {
            if(!target.Contains(item))
                return false;
        }
        return true;
    }

    public static bool IsProperSubsetOf<TRecord>(ISet<TRecord> target,ISet<TRecord> other) {
        ArgumentNullException.ThrowIfNull(other);
        return target.GetLongCount()<other.GetLongCount()&&IsSubsetOf(target,other);
    }

    public static bool IsProperSupersetOf<TRecord>(ISet<TRecord> target,ISet<TRecord> other) {
        ArgumentNullException.ThrowIfNull(other);
        return target.GetLongCount()>other.GetLongCount()&&IsSupersetOf(target,other);
    }

    public static bool Overlaps<TRecord>(ISet<TRecord> target,ISet<TRecord> other) {
        ArgumentNullException.ThrowIfNull(other);
        foreach(var item in other) {
            if(target.Contains(item))
                return true;
        }
        return false;
    }

    public static bool SetEquals<TRecord>(ISet<TRecord> target,ISet<TRecord> other) {
        ArgumentNullException.ThrowIfNull(other);
        return target.GetLongCount()==other.GetLongCount()&&IsSubsetOf(target,other);
    }

    public static void SymmetricExceptWith<TRecord>(ICollection<TRecord> target,ISet<TRecord> other) {
        ArgumentNullException.ThrowIfNull(other);
        var toAdd = new List<TRecord>();
        var toRemove = new List<TRecord>();
        foreach(var item in other) {
            if(target.Contains(item))
                toRemove.Add(item);
            else
                toAdd.Add(item);
        }
        foreach(var key in toRemove)
            target.Remove(key);
        foreach(var item in toAdd)
            target.Add(item);
    }

    public static void UnionWith<TRecord>(ICollection<TRecord> target,ISet<TRecord> other) {
        ArgumentNullException.ThrowIfNull(other);
        foreach(var item in other)
            target.Add(item);
    }
}
